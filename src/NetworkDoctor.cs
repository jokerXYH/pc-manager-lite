using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Management;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.ServiceProcess;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;
using Microsoft.Win32;

namespace PcManagerLite
{
    // ============================================================
    // 网络医生：把“网卡 → Wi-Fi → IP → 路由器 → DNS → 互联网 → 代理/VPN/时间/hosts”
    // 串成一条诊断链，每一项给出白话结论和对应的一键修复动作。
    // Wi-Fi 多 AP 漫游/握手超时（极方类问题）复用 WifiRepair 的稳定性分析与兼容优化。
    // ============================================================

    internal enum CheckState
    {
        Waiting,
        Running,
        Ok,
        Info,
        Warning,
        Problem,
        Skipped
    }

    internal enum FixAction
    {
        None,
        TurnOnWifi,
        EnableAdapter,
        StartServices,
        ConnectWifi,
        WifiAp,
        RenewIp,
        SyncTime,
        UsePublicDns,
        FlushCaches,
        WifiCompat,
        OpenPortal,
        UseDhcp,
        OpenProxySettings,
        OpenWifiSettings,
        OpenHostsFile,
        OpenDeviceManager,
        ResetStack
    }

    internal sealed class NetworkCheck
    {
        public string Key;
        public string Title;
        public CheckState State;
        public string Detail;
        public FixAction Fix;
        public string FixLabel;

        public NetworkCheck(string key, string title)
        {
            Key = key;
            Title = title;
            State = CheckState.Waiting;
            Detail = "等待检测";
        }

        public bool NeedsAttention
        {
            get { return State == CheckState.Problem || State == CheckState.Warning; }
        }

        public void Set(CheckState state, string detail)
        {
            Set(state, detail, FixAction.None, null);
        }

        public void Set(CheckState state, string detail, FixAction fix, string label)
        {
            State = state;
            Detail = detail;
            Fix = fix;
            FixLabel = label;
        }

        public NetworkCheck Clone()
        {
            NetworkCheck copy = new NetworkCheck(Key, Title);
            copy.State = State;
            copy.Detail = Detail;
            copy.Fix = Fix;
            copy.FixLabel = FixLabel;
            return copy;
        }
    }

    internal sealed class NetworkDoctorReport
    {
        public readonly List<NetworkCheck> Checks = new List<NetworkCheck>();
        public readonly List<string> DisabledAdapters = new List<string>();
        public readonly List<string> StoppedServices = new List<string>();
        public readonly StringBuilder Log = new StringBuilder();
        public bool Diagnosed;
        public bool Online;
        public bool NeedsPortalLogin;
        public string Headline = "还没有诊断";
        public string Advice = "点击「开始诊断」，自动检查网卡、Wi-Fi、IP、DNS、代理等常见断网原因。";
        public string ConnectionText = "正在读取网络…";
        public string AdapterName;
        public string AdapterId;
        public bool AdapterIsWifi;
        public bool AdapterDhcp;
        public string LocalIp;
        public string Gateway;
        public string DnsServers;
        public bool HasWifi;
        public Guid WifiId;
        public string WifiProfile;
        public string WifiSsid;
        public string WifiBssid;
        public int WifiBssCount;
        public int WifiSignal = -1;
        public string WifiStandard;
        public string ConnectCandidate;
        public string Recommended5G;
        public Uri StaleProxy;
        public string Tunnel;
        public double InternetLatencyMs = -1;

        public NetworkCheck Find(string key)
        {
            foreach (NetworkCheck check in Checks)
            {
                if (check.Key == key)
                {
                    return check;
                }
            }
            return null;
        }

        public int Count(CheckState state)
        {
            int count = 0;
            foreach (NetworkCheck check in Checks)
            {
                if (check.State == state)
                {
                    count++;
                }
            }
            return count;
        }
    }

    internal sealed class NetworkFixResult
    {
        public bool Success;
        public bool RestartRequired;
        public string Summary;
        public readonly List<string> Lines = new List<string>();
    }

    internal sealed class NetworkRepairSession
    {
        public NetworkDoctorReport Before;
        public NetworkDoctorReport After;
        public readonly List<NetworkFixResult> Fixes = new List<NetworkFixResult>();
        public readonly List<string> Lines = new List<string>();
        public bool Success;
        public string Headline;
        public string Advice;
    }

    internal sealed class ProxyInspection
    {
        public bool Enabled;
        public bool UsesPac;
        public string Server;
        public bool SystemPathOk;
        public Uri StaleLocal;
    }

    internal sealed class WlanSnapshot
    {
        public bool ServiceAvailable = true;
        public bool HasInterface;
        public Guid InterfaceId;
        public string AdapterName;
        public string Description;
        public bool Connected;
        public string Profile;
        public string Ssid;
        public string Bssid;
        public int Signal = -1;
        public string Standard;
        public int RxMbps;
        public bool SoftwareRadioOff;
        public bool HardwareRadioOff;
        public string Candidate;
        public int VisibleCount;
    }

    internal static partial class NetworkDiagnostics
    {
        // 读取 Windows 代理开关并实测系统代理路径；只在“直连可用 + 本机代理端口已关”时标记为失效代理。
        internal static ProxyInspection InspectProxy(bool directOk)
        {
            ProxyInspection result = new ProxyInspection();
            int flags;
            if (ReadProxyFlags(out flags))
            {
                result.Enabled = (flags & ManualProxyFlag) != 0;
                result.UsesPac = (flags & AutoConfigFlag) != 0;
            }
            try
            {
                using (RegistryKey settings = Registry.CurrentUser.OpenSubKey(InternetSettings))
                {
                    if (settings != null)
                    {
                        result.Server = settings.GetValue("ProxyServer") as string;
                    }
                }
            }
            catch
            {
            }
            if (!result.Enabled && !result.UsesPac)
            {
                return result;
            }
            result.SystemPathOk = ProbeHttps(WebRequest.GetSystemWebProxy());
            if (!result.SystemPathOk && directOk && result.Enabled && !result.UsesPac)
            {
                Uri manual = ReadManualLocalProxy();
                if (manual != null && IsProxyPortClosed(manual))
                {
                    result.StaleLocal = manual;
                }
            }
            return result;
        }
    }

    internal static partial class WifiRepair
    {
        private const int OpcodeRadioState = 4;
        private const int OpcodeCurrentConnection = 7;
        private const int ServiceNotActive = 1062;

        internal static WlanSnapshot ReadWlanSnapshot(bool findCandidate)
        {
            WlanSnapshot snapshot = new WlanSnapshot();
            IntPtr handle;
            try
            {
                handle = Open();
            }
            catch (Win32Exception ex)
            {
                snapshot.ServiceAvailable = ex.NativeErrorCode != ServiceNotActive;
                return snapshot;
            }
            catch
            {
                return snapshot;
            }
            try
            {
                List<InterfaceInfo> interfaces = GetInterfaces(handle);
                if (interfaces.Count == 0)
                {
                    return snapshot;
                }
                InterfaceInfo pick = interfaces[0];
                foreach (InterfaceInfo info in interfaces)
                {
                    if (info.State == ConnectedState)
                    {
                        pick = info;
                        break;
                    }
                }
                snapshot.HasInterface = true;
                snapshot.InterfaceId = pick.Id;
                NetworkInterface nic = FindAdapter(pick.Id);
                snapshot.AdapterName = nic != null ? nic.Name : pick.Description;
                snapshot.Description = pick.Description;
                Guid id = pick.Id;
                ReadRadio(handle, id, snapshot);
                if (pick.State == ConnectedState)
                {
                    ReadConnection(handle, id, snapshot);
                }
                if (!snapshot.Connected && findCandidate && !snapshot.SoftwareRadioOff && !snapshot.HardwareRadioOff)
                {
                    FindCandidate(handle, id, snapshot);
                }
            }
            catch (Exception ex)
            {
                FileLogger.Write("读取 WLAN 状态失败: " + ex.Message);
            }
            finally
            {
                WlanCloseHandle(handle, IntPtr.Zero);
            }
            return snapshot;
        }

        private static void ReadRadio(IntPtr handle, Guid id, WlanSnapshot snapshot)
        {
            int size;
            int type;
            IntPtr data;
            if (WlanQueryInterface(handle, ref id, OpcodeRadioState, IntPtr.Zero, out size, out data, out type) != 0 ||
                data == IntPtr.Zero)
            {
                return;
            }
            try
            {
                int phys = Math.Min(Marshal.ReadInt32(data), 64);
                if (phys <= 0)
                {
                    return;
                }
                bool allHardOff = true;
                bool allSoftOff = true;
                for (int i = 0; i < phys; i++)
                {
                    int offset = 4 + i * 12;
                    int soft = Marshal.ReadInt32(data, offset + 4);
                    int hard = Marshal.ReadInt32(data, offset + 8);
                    allSoftOff &= soft == 2;
                    allHardOff &= hard == 2;
                }
                snapshot.HardwareRadioOff = allHardOff;
                snapshot.SoftwareRadioOff = !allHardOff && allSoftOff;
            }
            finally
            {
                WlanFreeMemory(data);
            }
        }

        private static void ReadConnection(IntPtr handle, Guid id, WlanSnapshot snapshot)
        {
            int size;
            int type;
            IntPtr data;
            if (WlanQueryInterface(handle, ref id, OpcodeCurrentConnection, IntPtr.Zero, out size, out data, out type) != 0 ||
                data == IntPtr.Zero)
            {
                return;
            }
            try
            {
                if (size < 588 || Marshal.ReadInt32(data, 0) != ConnectedState)
                {
                    return;
                }
                snapshot.Connected = true;
                snapshot.Profile = Marshal.PtrToStringUni(IntPtr.Add(data, 8));
                int ssidLength = Marshal.ReadInt32(data, 520);
                if (ssidLength > 0 && ssidLength <= 32)
                {
                    byte[] raw = new byte[ssidLength];
                    Marshal.Copy(IntPtr.Add(data, 524), raw, 0, ssidLength);
                    snapshot.Ssid = Encoding.UTF8.GetString(raw).TrimEnd('\0');
                }
                if (size >= 566)
                {
                    byte[] bssid = new byte[6];
                    Marshal.Copy(IntPtr.Add(data, 560), bssid, 0, bssid.Length);
                    snapshot.Bssid = FormatMac(bssid);
                }
                snapshot.Standard = PhyName(Marshal.ReadInt32(data, 568));
                snapshot.Signal = Marshal.ReadInt32(data, 576);
                snapshot.RxMbps = Marshal.ReadInt32(data, 580) / 1000;
            }
            finally
            {
                WlanFreeMemory(data);
            }
        }

        private static string PhyName(int phy)
        {
            switch (phy)
            {
                case 4: return "802.11a";
                case 5: return "802.11b";
                case 6: return "802.11g";
                case 7: return "Wi-Fi 4";
                case 8: return "Wi-Fi 5";
                case 10: return "Wi-Fi 6";
                case 11: return "Wi-Fi 7";
                default: return null;
            }
        }

        private static void FindCandidate(IntPtr handle, Guid id, WlanSnapshot snapshot)
        {
            try
            {
                if (WlanScan(handle, ref id, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero) == 0)
                {
                    Thread.Sleep(3500);
                }
            }
            catch
            {
            }

            List<string> order = new List<string>();
            try
            {
                foreach (SavedWifi saved in ListProfiles())
                {
                    if (saved.InterfaceId == id)
                    {
                        order.Add(saved.Name);
                    }
                }
            }
            catch
            {
            }

            IntPtr list = IntPtr.Zero;
            try
            {
                if (WlanGetAvailableNetworkList(handle, ref id, 0, IntPtr.Zero, out list) != 0 || list == IntPtr.Zero)
                {
                    return;
                }
                int count = Marshal.ReadInt32(list);
                const int itemSize = 628;
                HashSet<string> ssids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                int bestRank = Int32.MaxValue;
                int bestSignal = -1;
                for (int i = 0; i < count; i++)
                {
                    IntPtr item = IntPtr.Add(list, ListHeaderSize + i * itemSize);
                    int ssidLength = Marshal.ReadInt32(item, 512);
                    if (ssidLength > 0 && ssidLength <= 32)
                    {
                        byte[] raw = new byte[ssidLength];
                        Marshal.Copy(IntPtr.Add(item, 516), raw, 0, ssidLength);
                        ssids.Add(Encoding.UTF8.GetString(raw).TrimEnd('\0'));
                    }
                    string profile = Marshal.PtrToStringUni(item);
                    bool connectable = Marshal.ReadInt32(item, 556) != 0;
                    int signal = Marshal.ReadInt32(item, 604);
                    if (String.IsNullOrEmpty(profile) || !connectable || signal < 15 || !IsSafeProfileName(profile))
                    {
                        continue;
                    }
                    int rank = order.IndexOf(profile);
                    if (rank < 0)
                    {
                        rank = 999;
                    }
                    if (rank < bestRank || (rank == bestRank && signal > bestSignal))
                    {
                        bestRank = rank;
                        bestSignal = signal;
                        snapshot.Candidate = profile;
                    }
                }
                snapshot.VisibleCount = ssids.Count;
            }
            catch
            {
            }
            finally
            {
                if (list != IntPtr.Zero)
                {
                    WlanFreeMemory(list);
                }
            }
        }

        internal static bool SetRadioOn(Guid interfaceId)
        {
            IntPtr handle = Open();
            IntPtr data;
            int size;
            int type;
            Guid id = interfaceId;
            List<int> phys = new List<int>();
            try
            {
                if (WlanQueryInterface(handle, ref id, OpcodeRadioState, IntPtr.Zero, out size, out data, out type) == 0 &&
                    data != IntPtr.Zero)
                {
                    try
                    {
                        int count = Math.Min(Marshal.ReadInt32(data), 64);
                        for (int i = 0; i < count; i++)
                        {
                            phys.Add(Marshal.ReadInt32(data, 4 + i * 12));
                        }
                    }
                    finally
                    {
                        WlanFreeMemory(data);
                    }
                }
                if (phys.Count == 0)
                {
                    phys.Add(0);
                }
                bool ok = false;
                IntPtr buffer = Marshal.AllocHGlobal(12);
                try
                {
                    foreach (int phy in phys)
                    {
                        Marshal.WriteInt32(buffer, 0, phy);
                        Marshal.WriteInt32(buffer, 4, 1);
                        Marshal.WriteInt32(buffer, 8, 1);
                        ok |= WlanSetInterface(handle, ref id, OpcodeRadioState, 12, buffer, IntPtr.Zero) == 0;
                    }
                }
                finally
                {
                    Marshal.FreeHGlobal(buffer);
                }
                return ok;
            }
            finally
            {
                WlanCloseHandle(handle, IntPtr.Zero);
            }
        }

        internal static bool ConnectProfileAndWait(Guid interfaceId, string profile, int seconds)
        {
            if (!IsSafeProfileName(profile))
            {
                return false;
            }
            IntPtr handle = Open();
            try
            {
                RequestConnection(handle, interfaceId, profile);
                Stopwatch timer = Stopwatch.StartNew();
                while (timer.Elapsed.TotalSeconds < seconds)
                {
                    Thread.Sleep(500);
                    WlanSnapshot state = new WlanSnapshot();
                    ReadConnection(handle, interfaceId, state);
                    if (state.Connected && state.Profile == profile)
                    {
                        WaitForRoute(interfaceId, Math.Max(4, seconds - (int)timer.Elapsed.TotalSeconds));
                        return true;
                    }
                }
                return false;
            }
            finally
            {
                WlanCloseHandle(handle, IntPtr.Zero);
            }
        }

        internal static bool ReconnectProfile(Guid interfaceId, string profile, int seconds)
        {
            if (!IsSafeProfileName(profile))
            {
                return false;
            }
            IntPtr handle = Open();
            try
            {
                Guid id = interfaceId;
                WlanDisconnect(handle, ref id, IntPtr.Zero);
            }
            finally
            {
                WlanCloseHandle(handle, IntPtr.Zero);
            }
            Thread.Sleep(1500);
            return ConnectProfileAndWait(interfaceId, profile, seconds);
        }

        internal static bool WaitForRoute(Guid interfaceId, int seconds)
        {
            Stopwatch timer = Stopwatch.StartNew();
            do
            {
                if (ReadLease(interfaceId).HasRoute)
                {
                    return true;
                }
                Thread.Sleep(500);
            }
            while (timer.Elapsed.TotalSeconds < seconds);
            return false;
        }

        internal static bool RestartAdapter(Guid interfaceId)
        {
            return RestartWirelessAdapter(interfaceId);
        }

        internal static string DetectTunnel(string physicalAdapterName)
        {
            return FindActiveTunnelAdapter(physicalAdapterName);
        }

        [DllImport("wlanapi.dll")]
        private static extern uint WlanQueryInterface(IntPtr handle, ref Guid adapter, int opCode, IntPtr reserved,
            out int dataSize, out IntPtr data, out int valueType);

        [DllImport("wlanapi.dll")]
        private static extern uint WlanSetInterface(IntPtr handle, ref Guid adapter, int opCode, int dataSize,
            IntPtr data, IntPtr reserved);

        [DllImport("wlanapi.dll")]
        private static extern uint WlanScan(IntPtr handle, ref Guid adapter, IntPtr ssid, IntPtr ie, IntPtr reserved);
    }

    internal static class NetworkDoctor
    {
        private static readonly string[][] CheckDefinitions =
        {
            new[] { "adapter", "网卡状态" },
            new[] { "services", "网络服务" },
            new[] { "wifi", "Wi-Fi 连接" },
            new[] { "stability", "Wi-Fi 稳定性" },
            new[] { "ip", "IP 地址" },
            new[] { "gateway", "路由器连通" },
            new[] { "dns", "DNS 域名解析" },
            new[] { "internet", "互联网访问" },
            new[] { "proxy", "系统代理" },
            new[] { "vpn", "VPN / 加速器" },
            new[] { "time", "系统时间" },
            new[] { "hosts", "hosts 文件" }
        };

        private static readonly FixAction[] AutoFixOrder =
        {
            FixAction.TurnOnWifi,
            FixAction.EnableAdapter,
            FixAction.StartServices,
            FixAction.ConnectWifi,
            FixAction.RenewIp,
            FixAction.SyncTime,
            FixAction.UsePublicDns,
            FixAction.FlushCaches,
            FixAction.WifiCompat,
            FixAction.WifiAp,
            FixAction.OpenPortal
        };

        // 代理/VPN 只报告，不自动改。避免把用户正在使用的梯子或加速器误关掉。
        private static readonly FixAction[] ReportedOnly =
        {
            FixAction.OpenProxySettings
        };

        private static readonly string[] PublicDns = { "223.5.5.5", "119.29.29.29" };

        private static readonly string[] VirtualKeywords =
        {
            "virtual", "vmware", "virtualbox", "hyper-v", "vethernet", "loopback", "bluetooth", "wintun",
            "wireguard", "tap-windows", "tap-", "meta", "clash", "mihomo", "sing-box", "zerotier", "tailscale",
            "npcap", "docker", "wsl", "openvpn", "vpn", "tunnel", "pangp", "sangfor", "easyconnect", "leigod",
            "radmin", "hamachi", "teredo", "isatap", "6to4"
        };

        private static string DnsBackupFile
        {
            get { return Path.Combine(AppPaths.DataDirectory, "dns-backup.json"); }
        }

        // ---------------------------------------------------------------- 基础

        public static NetworkDoctorReport CreateEmpty()
        {
            NetworkDoctorReport report = new NetworkDoctorReport();
            foreach (string[] definition in CheckDefinitions)
            {
                report.Checks.Add(new NetworkCheck(definition[0], definition[1]));
            }
            return report;
        }

        public static bool IsVirtualAdapter(NetworkInterface adapter)
        {
            if (adapter == null)
            {
                return true;
            }
            if (adapter.NetworkInterfaceType == NetworkInterfaceType.Loopback ||
                adapter.NetworkInterfaceType == NetworkInterfaceType.Tunnel)
            {
                return true;
            }
            string text = ((adapter.Name ?? String.Empty) + " " + (adapter.Description ?? String.Empty)).ToLowerInvariant();
            foreach (string keyword in VirtualKeywords)
            {
                if (text.IndexOf(keyword, StringComparison.Ordinal) >= 0)
                {
                    return true;
                }
            }
            return false;
        }

        private static bool IsPhysicalKind(NetworkInterface adapter)
        {
            switch (adapter.NetworkInterfaceType)
            {
                case NetworkInterfaceType.Wireless80211:
                case NetworkInterfaceType.Ethernet:
                case NetworkInterfaceType.GigabitEthernet:
                case NetworkInterfaceType.FastEthernetT:
                case NetworkInterfaceType.FastEthernetFx:
                case NetworkInterfaceType.Ethernet3Megabit:
                case NetworkInterfaceType.Ppp:
                    return true;
                default:
                    return false;
            }
        }

        // 选出真正承载上网流量的物理网卡：跳过 Clash/VPN/虚拟机等虚拟网卡，优先有默认网关的。
        public static NetworkInterface SelectPrimaryAdapter()
        {
            NetworkInterface best = null;
            int bestScore = -1;
            try
            {
                foreach (NetworkInterface adapter in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (adapter.OperationalStatus != OperationalStatus.Up || !IsPhysicalKind(adapter) ||
                        IsVirtualAdapter(adapter))
                    {
                        continue;
                    }
                    int score = HasIPv4Gateway(adapter) ? 100 : 0;
                    if (adapter.NetworkInterfaceType == NetworkInterfaceType.Ppp)
                    {
                        score += 30;
                    }
                    else if (adapter.NetworkInterfaceType != NetworkInterfaceType.Wireless80211)
                    {
                        score += 20;
                    }
                    else
                    {
                        score += 10;
                    }
                    if (score > bestScore)
                    {
                        best = adapter;
                        bestScore = score;
                    }
                }
            }
            catch
            {
            }
            return best;
        }

        private static bool HasIPv4Gateway(NetworkInterface adapter)
        {
            return Ipv4Gateway(adapter) != null;
        }

        private static string Ipv4Gateway(NetworkInterface adapter)
        {
            try
            {
                foreach (GatewayIPAddressInformation gateway in adapter.GetIPProperties().GatewayAddresses)
                {
                    if (gateway.Address.AddressFamily == AddressFamily.InterNetwork &&
                        !gateway.Address.Equals(IPAddress.Any))
                    {
                        return gateway.Address.ToString();
                    }
                }
            }
            catch
            {
            }
            return null;
        }

        private static NetworkInterface FindById(string id)
        {
            if (String.IsNullOrEmpty(id))
            {
                return null;
            }
            try
            {
                foreach (NetworkInterface adapter in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (String.Equals(adapter.Id, id, StringComparison.OrdinalIgnoreCase))
                    {
                        return adapter;
                    }
                }
            }
            catch
            {
            }
            return null;
        }

        private static bool HasWirelessHardware()
        {
            try
            {
                foreach (NetworkInterface adapter in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (adapter.NetworkInterfaceType == NetworkInterfaceType.Wireless80211 && !IsVirtualAdapter(adapter))
                    {
                        return true;
                    }
                }
            }
            catch
            {
            }
            return false;
        }

        private static bool HasAnyPhysicalAdapter()
        {
            try
            {
                foreach (NetworkInterface adapter in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (IsPhysicalKind(adapter) && !IsVirtualAdapter(adapter))
                    {
                        return true;
                    }
                }
            }
            catch
            {
            }
            return false;
        }

        private static List<string> FindDisabledPhysicalAdapters()
        {
            List<string> names = new List<string>();
            try
            {
                using (ManagementObjectSearcher searcher = new ManagementObjectSearcher(
                    "SELECT NetConnectionID, Name, PNPDeviceID, NetEnabled, PhysicalAdapter FROM Win32_NetworkAdapter WHERE PhysicalAdapter = TRUE"))
                using (ManagementObjectCollection results = searcher.Get())
                {
                    foreach (ManagementObject item in results)
                    {
                        using (item)
                        {
                            string connection = item["NetConnectionID"] as string;
                            string name = (item["Name"] as string) ?? String.Empty;
                            string pnp = (item["PNPDeviceID"] as string) ?? String.Empty;
                            object enabled = item["NetEnabled"];
                            if (String.IsNullOrEmpty(connection) || enabled == null || (bool)enabled)
                            {
                                continue;
                            }
                            if (pnp.StartsWith("ROOT\\", StringComparison.OrdinalIgnoreCase) ||
                                pnp.StartsWith("SWD\\", StringComparison.OrdinalIgnoreCase))
                            {
                                continue;
                            }
                            string lower = (connection + " " + name).ToLowerInvariant();
                            bool isVirtual = false;
                            foreach (string keyword in VirtualKeywords)
                            {
                                if (lower.IndexOf(keyword, StringComparison.Ordinal) >= 0)
                                {
                                    isVirtual = true;
                                    break;
                                }
                            }
                            if (!isVirtual && WifiRepair.CanRenew(connection))
                            {
                                names.Add(connection);
                            }
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                FileLogger.Write("读取已禁用网卡失败: " + ex.Message);
            }
            return names;
        }

        // 供页面顶部快速展示当前连接，不做任何网络探测。
        public static string ReadConnectionText()
        {
            NetworkInterface primary = SelectPrimaryAdapter();
            if (primary == null)
            {
                return "当前没有连接任何网络";
            }
            string ip = FirstIPv4(primary) ?? "未获取 IP";
            if (primary.NetworkInterfaceType == NetworkInterfaceType.Wireless80211)
            {
                WlanSnapshot wlan = WifiRepair.ReadWlanSnapshot(false);
                if (wlan.Connected)
                {
                    return String.Format("Wi-Fi「{0}」 · 信号 {1}% · {2}", wlan.Ssid ?? wlan.Profile, wlan.Signal, ip);
                }
                return "Wi-Fi · " + primary.Name + " · " + ip;
            }
            if (primary.NetworkInterfaceType == NetworkInterfaceType.Ppp)
            {
                return "宽带拨号 · " + primary.Name + " · " + ip;
            }
            return "有线网络 · " + primary.Name + " · " + ip;
        }

        private static string FirstIPv4(NetworkInterface adapter)
        {
            try
            {
                foreach (UnicastIPAddressInformation address in adapter.GetIPProperties().UnicastAddresses)
                {
                    if (address.Address.AddressFamily == AddressFamily.InterNetwork)
                    {
                        return address.Address.ToString();
                    }
                }
            }
            catch
            {
            }
            return null;
        }

        // ---------------------------------------------------------------- 诊断

        public static NetworkDoctorReport Diagnose(Action<string> status, Action<NetworkCheck> update)
        {
            NetworkDoctorReport report = CreateEmpty();
            report.Diagnosed = true;
            report.Log.AppendFormat("==== 网络诊断 {0:yyyy-MM-dd HH:mm:ss} ====\r\n", DateTime.Now);
            Action<string> say = delegate(string text)
            {
                if (status != null)
                {
                    status(text);
                }
            };
            Action<NetworkCheck> begin = delegate(NetworkCheck check)
            {
                check.Set(CheckState.Running, "正在检查…");
                if (update != null)
                {
                    update(check.Clone());
                }
            };
            Action<NetworkCheck> done = delegate(NetworkCheck check)
            {
                report.Log.AppendFormat("[{0}] {1}：{2}\r\n", StateText(check.State), check.Title, check.Detail);
                if (update != null)
                {
                    update(check.Clone());
                }
            };

            // 1. 网卡
            NetworkCheck adapterCheck = report.Find("adapter");
            begin(adapterCheck);
            say("正在检查网卡…");
            NetworkInterface primary = SelectPrimaryAdapter();
            bool wiredOnline = primary != null && primary.NetworkInterfaceType != NetworkInterfaceType.Wireless80211 &&
                HasIPv4Gateway(primary);
            bool wirelessHardware = HasWirelessHardware();
            report.DisabledAdapters.AddRange(FindDisabledPhysicalAdapters());
            if (primary != null)
            {
                report.AdapterName = primary.Name;
                report.AdapterId = primary.Id;
                report.AdapterIsWifi = primary.NetworkInterfaceType == NetworkInterfaceType.Wireless80211;
                string speed = primary.Speed > 0 ? " · " + FormatSpeed(primary.Speed) : String.Empty;
                adapterCheck.Set(CheckState.Ok, primary.Name + " · " + primary.Description + speed);
            }
            else if (report.DisabledAdapters.Count > 0)
            {
                adapterCheck.Set(CheckState.Problem,
                    "网卡「" + String.Join("」「", report.DisabledAdapters.ToArray()) + "」被禁用了，所以连不上网",
                    FixAction.EnableAdapter, "启用网卡");
            }
            else if (!HasAnyPhysicalAdapter())
            {
                adapterCheck.Set(CheckState.Problem, "没有找到可用的网卡，可能是网卡驱动丢失或损坏",
                    FixAction.OpenDeviceManager, "设备管理器");
            }
            else
            {
                adapterCheck.Set(CheckState.Warning, wirelessHardware
                    ? "网卡正常，但还没有连上任何网络"
                    : "网卡正常，但没有连上网络。请检查网线是否插好、路由器是否通电");
            }
            done(adapterCheck);

            // 2. 网络服务
            NetworkCheck serviceCheck = report.Find("services");
            begin(serviceCheck);
            say("正在检查网络服务…");
            WlanSnapshot wlan = WifiRepair.ReadWlanSnapshot(!wiredOnline && (primary == null || !HasIPv4Gateway(primary)));
            bool hasWifi = wlan.HasInterface || wirelessHardware || !wlan.ServiceAvailable;
            // NlaSvc 是手动/按需服务，停止不代表断网，不纳入故障判定。
            string[] services = hasWifi
                ? new[] { "Dhcp", "Dnscache", "WlanSvc" }
                : new[] { "Dhcp", "Dnscache" };
            List<string> stoppedNames = new List<string>();
            foreach (string service in services)
            {
                try
                {
                    using (ServiceController controller = new ServiceController(service))
                    {
                        if (controller.Status != ServiceControllerStatus.Running)
                        {
                            report.StoppedServices.Add(service);
                            stoppedNames.Add(ServiceDisplay(service));
                        }
                    }
                }
                catch
                {
                }
            }
            if (report.StoppedServices.Count > 0)
            {
                serviceCheck.Set(CheckState.Problem, String.Join("、", stoppedNames.ToArray()) + " 没有运行",
                    FixAction.StartServices, "启动服务");
            }
            else
            {
                serviceCheck.Set(CheckState.Ok, hasWifi
                    ? "DHCP、DNS、WLAN 等网络服务运行正常"
                    : "DHCP、DNS 等网络服务运行正常");
            }
            done(serviceCheck);

            // 3. Wi-Fi 连接
            NetworkCheck wifiCheck = report.Find("wifi");
            begin(wifiCheck);
            report.HasWifi = wlan.HasInterface;
            report.WifiId = wlan.InterfaceId;
            report.WifiProfile = wlan.Profile;
            report.WifiSsid = wlan.Ssid;
            report.WifiBssid = wlan.Bssid;
            report.WifiSignal = wlan.Signal;
            report.WifiStandard = wlan.Standard;
            if (wlan.HasInterface && !String.IsNullOrEmpty(wlan.Ssid))
            {
                try
                {
                    report.WifiBssCount = WifiRepair.CountAccessPoints(wlan.InterfaceId, wlan.Ssid);
                }
                catch (Exception ex)
                {
                    FileLogger.Write("读取同名热点数量失败: " + ex.Message);
                }
            }
            report.ConnectCandidate = wlan.Candidate;
            if (!hasWifi)
            {
                wifiCheck.Set(CheckState.Skipped, "本机没有无线网卡，正在使用有线网络");
            }
            else if (!wlan.ServiceAvailable)
            {
                wifiCheck.Set(CheckState.Problem, "WLAN 服务没有运行，电脑搜不到 Wi-Fi", FixAction.StartServices, "启动服务");
            }
            else if (!wlan.HasInterface)
            {
                wifiCheck.Set(wiredOnline ? CheckState.Info : CheckState.Problem,
                    wiredOnline ? "无线网卡未启用（正在使用有线网络）" : "无线网卡未就绪，可能被禁用或驱动异常",
                    wiredOnline ? FixAction.None : FixAction.OpenDeviceManager, wiredOnline ? null : "设备管理器");
            }
            else if (wlan.HardwareRadioOff)
            {
                wifiCheck.Set(wiredOnline ? CheckState.Info : CheckState.Problem,
                    "无线网卡的硬件开关是关的。请按键盘上的飞行模式键（常见 Fn+F2 / F12）或拨动侧面开关",
                    FixAction.OpenWifiSettings, "Wi-Fi 设置");
            }
            else if (wlan.SoftwareRadioOff)
            {
                if (wiredOnline)
                {
                    wifiCheck.Set(CheckState.Info, "Wi-Fi 已关闭（正在使用有线网络）");
                }
                else
                {
                    wifiCheck.Set(CheckState.Problem, "Wi-Fi 开关是关的，或者开了飞行模式", FixAction.TurnOnWifi, "打开 Wi-Fi");
                }
            }
            else if (wlan.Connected)
            {
                string name = wlan.Ssid ?? wlan.Profile;
                StringBuilder text = new StringBuilder();
                text.AppendFormat("已连接「{0}」 · 信号 {1}%（{2}）", name, wlan.Signal, SignalWord(wlan.Signal));
                if (!String.IsNullOrEmpty(wlan.Standard))
                {
                    text.Append(" · " + wlan.Standard);
                }
                if (wlan.RxMbps > 0)
                {
                    text.AppendFormat(" · {0} Mbps", wlan.RxMbps);
                }
                if (!String.IsNullOrEmpty(wlan.Bssid))
                {
                    text.Append(" · 热点 " + wlan.Bssid);
                }
                if (report.WifiBssCount > 1 && !String.IsNullOrEmpty(wlan.Ssid))
                {
                    text.AppendFormat(" · 同名热点 {0} 个", report.WifiBssCount);
                }
                if (wlan.Signal >= 0 && wlan.Signal < 35)
                {
                    text.Append("。信号太弱，靠近路由器或减少墙体遮挡会更稳定");
                    wifiCheck.Set(CheckState.Warning, text.ToString());
                }
                else
                {
                    wifiCheck.Set(CheckState.Ok, text.ToString());
                }
            }
            else if (wiredOnline)
            {
                wifiCheck.Set(CheckState.Info, "没有连接 Wi-Fi（正在使用有线网络）");
            }
            else if (!String.IsNullOrEmpty(wlan.Candidate))
            {
                wifiCheck.Set(CheckState.Problem, "没有连接 Wi-Fi，附近有保存过密码的「" + wlan.Candidate + "」",
                    FixAction.ConnectWifi, "自动连接");
            }
            else if (wlan.VisibleCount > 0)
            {
                wifiCheck.Set(CheckState.Problem, String.Format("没有连接 Wi-Fi。附近有 {0} 个网络，但都没保存过密码", wlan.VisibleCount),
                    FixAction.OpenWifiSettings, "选择网络");
            }
            else
            {
                wifiCheck.Set(CheckState.Problem, "搜索不到任何 Wi-Fi，请确认路由器已开机，或靠近一点再试",
                    FixAction.OpenWifiSettings, "Wi-Fi 设置");
            }
            done(wifiCheck);

            // 4. Wi-Fi 稳定性：后台读取事件日志与网卡参数，与后续网络探测并行。
            NetworkCheck stabilityCheck = report.Find("stability");
            begin(stabilityCheck);
            WifiStabilityAnalysis analysis = null;
            WifiAdapterCompatibilityReport compat = null;
            Thread stabilityWorker = null;
            string stabilityProfile = wlan.Profile ?? wlan.Candidate;
            if (wlan.HasInterface && !String.IsNullOrEmpty(stabilityProfile))
            {
                SavedWifi saved = new SavedWifi { InterfaceId = wlan.InterfaceId, Adapter = wlan.AdapterName, Name = stabilityProfile };
                stabilityWorker = new Thread(delegate()
                {
                    try
                    {
                        analysis = WifiRepair.AnalyzeStability(saved);
                        compat = WifiRepair.InspectAdapterCompatibility(saved.InterfaceId);
                    }
                    catch (Exception ex)
                    {
                        FileLogger.Write("Wi-Fi 稳定性分析失败: " + ex.Message);
                    }
                });
                stabilityWorker.IsBackground = true;
                stabilityWorker.Start();
            }

            // 5. IP 地址
            NetworkCheck ipCheck = report.Find("ip");
            begin(ipCheck);
            say("正在检查 IP 地址…");
            string gateway = null;
            List<string> dnsServers = new List<string>();
            if (primary == null)
            {
                ipCheck.Set(CheckState.Skipped, "还没有连上网络，暂时无法检查");
            }
            else
            {
                IPInterfaceProperties properties = primary.GetIPProperties();
                bool dhcp = false;
                try
                {
                    IPv4InterfaceProperties v4 = properties.GetIPv4Properties();
                    dhcp = v4 != null && v4.IsDhcpEnabled;
                }
                catch
                {
                }
                report.AdapterDhcp = dhcp;
                string address = null;
                bool apipa = false;
                bool duplicate = false;
                foreach (UnicastIPAddressInformation item in properties.UnicastAddresses)
                {
                    if (item.Address.AddressFamily != AddressFamily.InterNetwork)
                    {
                        continue;
                    }
                    byte[] bytes = item.Address.GetAddressBytes();
                    if (bytes[0] == 169 && bytes[1] == 254)
                    {
                        apipa = true;
                        continue;
                    }
                    if (item.DuplicateAddressDetectionState == DuplicateAddressDetectionState.Duplicate)
                    {
                        duplicate = true;
                        continue;
                    }
                    if (address == null)
                    {
                        address = item.Address.ToString();
                    }
                }
                gateway = Ipv4Gateway(primary);
                foreach (IPAddress dns in properties.DnsAddresses)
                {
                    if (dns.AddressFamily == AddressFamily.InterNetwork)
                    {
                        dnsServers.Add(dns.ToString());
                    }
                }
                report.LocalIp = address;
                report.Gateway = gateway;
                report.DnsServers = dnsServers.Count > 0 ? String.Join(", ", dnsServers.ToArray()) : null;
                if (duplicate && address == null)
                {
                    ipCheck.Set(CheckState.Problem, "IP 地址和局域网里的其他设备冲突了",
                        dhcp ? FixAction.RenewIp : FixAction.UseDhcp, dhcp ? "重新获取" : "改为自动");
                }
                else if (address == null)
                {
                    ipCheck.Set(CheckState.Problem, apipa
                        ? "路由器没有分配 IP 地址（只拿到 169.254 临时地址）"
                        : "没有获取到 IP 地址", FixAction.RenewIp, "重新获取");
                }
                else if (gateway == null)
                {
                    if (dhcp)
                    {
                        ipCheck.Set(CheckState.Problem, address + " · 缺少默认网关，数据出不去", FixAction.RenewIp, "重新获取");
                    }
                    else
                    {
                        ipCheck.Set(CheckState.Problem, address + " · 手动设置的 IP 没有填网关", FixAction.UseDhcp, "改为自动");
                    }
                }
                else
                {
                    ipCheck.Set(CheckState.Ok, String.Format("{0} · 网关 {1} · {2}", address, gateway, dhcp ? "自动获取" : "手动设置"));
                }
            }
            done(ipCheck);

            // 6. 路由器（先测，后面结合互联网结果定性）
            NetworkCheck gatewayCheck = report.Find("gateway");
            begin(gatewayCheck);
            say("正在测试到路由器的连接…");
            PingStats gatewayPing = Ping(gateway, 4, 900);

            // 7. DNS
            NetworkCheck dnsCheck = report.Find("dns");
            begin(dnsCheck);
            say("正在测试域名解析…");
            string[] domains = { "www.baidu.com", "www.qq.com", "www.microsoft.com" };
            int resolved = ResolveCount(domains, 3000);
            PingStats publicPing = Ping("223.5.5.5", 4, 1000);
            bool publicDnsReachable = publicPing.Received > 0 || TcpReachable("223.5.5.5", 53, 2000);

            // 8. 互联网
            NetworkCheck internetCheck = report.Find("internet");
            begin(internetCheck);
            say("正在测试能否上网…");
            DateTime? serverUtc = null;
            ProbeResult portal = Probe("http://www.msftconnecttest.com/connecttest.txt", false, 5000);
            if (portal.ServerUtc.HasValue)
            {
                serverUtc = portal.ServerUtc;
            }
            bool portalRedirect = portal.Responded &&
                ((portal.Status >= 300 && portal.Status < 400) || portal.Status == 511 ||
                 (portal.Status == 200 && portal.Body.IndexOf("Microsoft Connect Test", StringComparison.Ordinal) < 0));
            bool httpOk = portal.Responded && portal.Status == 200 &&
                portal.Body.IndexOf("Microsoft Connect Test", StringComparison.Ordinal) >= 0;
            ProbeResult https = Probe("https://www.baidu.com/", true, 6000);
            if (!https.Ok)
            {
                ProbeResult second = Probe("https://www.microsoft.com/", true, 6000);
                if (second.Ok || (!https.Responded && second.Responded))
                {
                    https = second;
                }
            }
            if (https.ServerUtc.HasValue)
            {
                serverUtc = https.ServerUtc;
            }
            bool tlsError = https.Error == WebExceptionStatus.TrustFailure || https.Error == WebExceptionStatus.SecureChannelFailure;
            report.Online = https.Ok;
            report.NeedsPortalLogin = !https.Ok && portalRedirect;
            report.InternetLatencyMs = publicPing.Received > 0 ? publicPing.AverageMs : -1;
            report.Tunnel = WifiRepair.DetectTunnel(primary == null ? null : primary.Name);

            if (https.Ok)
            {
                if (publicPing.Received > 0 && (publicPing.LossPercent >= 25 || publicPing.AverageMs >= 200))
                {
                    internetCheck.Set(CheckState.Warning, String.Format(
                        "能上网，但网络很卡：延迟 {0:0} ms，丢包 {1:0}%", publicPing.AverageMs, publicPing.LossPercent));
                }
                else
                {
                    internetCheck.Set(CheckState.Ok, publicPing.Received > 0
                        ? String.Format("可以正常上网 · 延迟 {0:0} ms", publicPing.AverageMs)
                        : "可以正常上网");
                }
            }
            else if (portalRedirect)
            {
                internetCheck.Set(CheckState.Problem, "这个网络需要先在网页上登录认证（校园网、酒店、商场 Wi-Fi 常见）",
                    FixAction.OpenPortal, "去登录");
            }
            else if (tlsError && httpOk)
            {
                internetCheck.Set(CheckState.Problem, "网站的安全证书校验失败，常见原因是电脑时间不对，或被安全软件拦截",
                    FixAction.SyncTime, "校准时间");
            }
            else if (primary == null)
            {
                internetCheck.Set(CheckState.Problem, "电脑没有连接任何网络");
            }
            else if (resolved == 0 && publicPing.Received > 0)
            {
                internetCheck.Set(CheckState.Problem, "外网是通的，但域名解析失败，所以网页打不开", FixAction.UsePublicDns, "换公共 DNS");
            }
            else
            {
                internetCheck.Set(CheckState.Problem, "无法访问互联网", FixAction.FlushCaches, "常规修复");
            }

            // 7 定性
            string dnsLabel = report.DnsServers == null ? String.Empty : "（DNS " + report.DnsServers + "）";
            bool customDns = HasDnsBackup();
            if (primary == null)
            {
                dnsCheck.Set(CheckState.Skipped, "还没有连上网络，暂时无法检查");
            }
            else if (resolved == domains.Length)
            {
                dnsCheck.Set(CheckState.Ok, "域名解析正常" + dnsLabel + (customDns ? " · 已使用公共 DNS" : String.Empty));
            }
            else if (resolved > 0)
            {
                dnsCheck.Set(CheckState.Warning, String.Format("部分网站解析失败（{0}/{1}）{2}", resolved, domains.Length, dnsLabel),
                    FixAction.FlushCaches, "清理缓存");
            }
            else if (publicDnsReachable && !customDns)
            {
                dnsCheck.Set(CheckState.Problem, "当前 DNS 服务器不工作" + dnsLabel + "，换成公共 DNS 就能解决",
                    FixAction.UsePublicDns, "换公共 DNS");
            }
            else if (gateway == null)
            {
                dnsCheck.Set(CheckState.Skipped, "没有网关，暂时无法检查");
            }
            else
            {
                dnsCheck.Set(CheckState.Problem, "无法解析域名" + dnsLabel, FixAction.FlushCaches, "清理缓存");
            }
            done(dnsCheck);

            // 6 定性
            if (gateway == null)
            {
                gatewayCheck.Set(CheckState.Skipped, "没有网关地址，暂时无法检查");
            }
            else if (gatewayPing.Received == 0)
            {
                if (https.Ok || publicPing.Received > 0)
                {
                    gatewayCheck.Set(CheckState.Info, "路由器不回应 Ping（这是正常设置，不影响上网）");
                }
                else
                {
                    gatewayCheck.Set(CheckState.Problem, "连不上路由器（" + gateway + " 无响应）",
                        FixAction.RenewIp, "重新连接");
                }
            }
            else if (gatewayPing.LossPercent >= 25 || gatewayPing.AverageMs >= 80)
            {
                gatewayCheck.Set(CheckState.Warning, String.Format(
                    "到路由器的连接不稳定：延迟 {0:0} ms，丢包 {1:0}%（多为信号干扰或距离太远）",
                    gatewayPing.AverageMs, gatewayPing.LossPercent));
            }
            else
            {
                gatewayCheck.Set(CheckState.Ok, String.Format("延迟 {0:0} ms，无丢包", gatewayPing.AverageMs));
            }
            done(gatewayCheck);
            done(internetCheck);

            // 9. 代理
            NetworkCheck proxyCheck = report.Find("proxy");
            begin(proxyCheck);
            say("正在检查系统代理…");
            bool directOk = https.Ok;
            ProxyInspection proxy = null;
            try
            {
                proxy = NetworkDiagnostics.InspectProxy(directOk);
            }
            catch (Exception ex)
            {
                FileLogger.Write("检查系统代理失败: " + ex.Message);
            }
            if (proxy == null)
            {
                proxyCheck.Set(CheckState.Skipped, "无法读取代理设置");
            }
            else if (!proxy.Enabled && !proxy.UsesPac)
            {
                proxyCheck.Set(CheckState.Ok, "没有开启系统代理");
            }
            else if (proxy.StaleLocal != null)
            {
                report.StaleProxy = proxy.StaleLocal;
                proxyCheck.Set(CheckState.Info, "代理软件已经退出，但系统代理（" + proxy.StaleLocal.Authority +
                    "）还开着。按你的要求，代理相关只报告、不自动改。");
            }
            else if (proxy.SystemPathOk)
            {
                proxyCheck.Set(CheckState.Info, (proxy.UsesPac ? "使用自动代理脚本" : "代理 " + proxy.Server) + "，工作正常");
            }
            else if (directOk)
            {
                proxyCheck.Set(CheckState.Warning, "系统代理" + (proxy.UsesPac ? "脚本" : "（" + proxy.Server + "）") +
                    "连不通，浏览器可能打不开网页", FixAction.OpenProxySettings, "代理设置");
            }
            else
            {
                proxyCheck.Set(CheckState.Info, "已开启系统代理" + (proxy.UsesPac ? "脚本" : "（" + proxy.Server + "）") +
                    "，网络恢复后再确认是否正常");
            }
            done(proxyCheck);

            // 10. VPN / 加速器
            NetworkCheck vpnCheck = report.Find("vpn");
            begin(vpnCheck);
            if (String.IsNullOrEmpty(report.Tunnel))
            {
                vpnCheck.Set(CheckState.Ok, "没有发现 VPN、加速器或代理软件的虚拟网卡");
            }
            else if (https.Ok)
            {
                vpnCheck.Set(CheckState.Info, "「" + report.Tunnel + "」虚拟网卡正在接管流量（Clash/VPN/加速器），目前工作正常");
            }
            else
            {
                vpnCheck.Set(CheckState.Warning, "「" + report.Tunnel + "」虚拟网卡接管了网络，断网可能和它有关。请先退出 VPN/加速器再试");
            }
            done(vpnCheck);

            // 11. 系统时间
            NetworkCheck timeCheck = report.Find("time");
            begin(timeCheck);
            if (!serverUtc.HasValue)
            {
                timeCheck.Set(CheckState.Skipped, "联网后才能核对时间");
            }
            else
            {
                double skew = (DateTime.UtcNow - serverUtc.Value).TotalMinutes;
                if (Math.Abs(skew) >= 3)
                {
                    timeCheck.Set(CheckState.Problem, String.Format("电脑时间{0}了约 {1}，会导致网页提示证书错误",
                        skew > 0 ? "快" : "慢", FormatMinutes(Math.Abs(skew))), FixAction.SyncTime, "校准时间");
                }
                else
                {
                    timeCheck.Set(CheckState.Ok, "电脑时间准确");
                }
            }
            done(timeCheck);

            // 12. hosts
            NetworkCheck hostsCheck = report.Find("hosts");
            begin(hostsCheck);
            InspectHosts(hostsCheck);
            done(hostsCheck);

            // 4 定性（等待后台线程）
            if (stabilityWorker != null)
            {
                say("正在分析 Wi-Fi 掉线记录…");
                stabilityWorker.Join(20000);
            }
            EvaluateStability(stabilityCheck, wlan, analysis, compat, report);
            done(stabilityCheck);

            Summarize(report, primary, wlan);
            report.Log.AppendLine("结论：" + report.Headline + "。" + report.Advice);
            FileLogger.Write(report.Log.ToString());
            return report;
        }

        // 一键修复：诊断 -> 按计划修复 -> 复检。UI 只需要调用这一个方法。
        public static NetworkRepairSession RepairAll(Action<string> status, Action<NetworkCheck> update)
        {
            NetworkRepairSession session = new NetworkRepairSession();
            session.Before = Diagnose(status, update);
            session.Headline = session.Before.Headline;
            session.Advice = session.Before.Advice;

            if (session.Before.Online &&
                session.Before.Count(CheckState.Problem) == 0 &&
                session.Before.Count(CheckState.Warning) == 0)
            {
                session.Success = true;
                session.Headline = "网络正常，不需要修复";
                session.Advice = "当前网络已验证可以上网，没有发现需要处理的问题。";
                return session;
            }

            List<FixAction> plan = PlanAutoFixes(session.Before);
            if (plan.Count == 0)
            {
                session.Success = session.Before.Online && session.Before.Count(CheckState.Problem) == 0;
                session.Headline = session.Success ? "网络可用，没有可自动修复的问题" : "没有找到可自动修复的问题";
                return session;
            }

            bool triedAccessPointRepair = plan.Contains(FixAction.WifiAp);
            int index = 0;
            foreach (FixAction action in plan)
            {
                index++;
                string label = DescribeFix(action, session.Before);
                if (status != null)
                {
                    status(String.Format("正在修复（{0}/{1}）：{2}", index, plan.Count, label));
                }
                NetworkFixResult result = RunFix(action, session.Before, status);
                session.Fixes.Add(result);
                session.Lines.AddRange(result.Lines);
                if (result.RestartRequired)
                {
                    session.Lines.Add("部分修复需要重启电脑后生效。");
                }
            }

            if (status != null)
            {
                status("正在复检网络…");
            }
            session.After = Diagnose(status, update);

            // 兼容优化/重连后可能又落回坏热点，再定向选一次。
            if (!triedAccessPointRepair && !session.After.Online && session.After.HasWifi &&
                !String.IsNullOrEmpty(session.After.WifiProfile))
            {
                if (status != null)
                {
                    status("复检仍未上网，正在再次核对同名热点…");
                }
                NetworkFixResult second = RunFix(FixAction.WifiAp, session.After, status);
                session.Fixes.Add(second);
                session.Lines.AddRange(second.Lines);
                session.After = Diagnose(status, update);
            }

            int problems = session.After.Count(CheckState.Problem);
            int warnings = session.After.Count(CheckState.Warning);
            session.Success = session.After.Online && problems == 0;
            if (session.Success && warnings == 0)
            {
                session.Headline = session.Before.Online ? "修复完成，网络已优化" : "修复完成，网络已恢复";
                session.Advice = BuildRepairAdvice(session);
            }
            else if (session.After.Online)
            {
                session.Headline = String.Format("网络已能上网，还有 {0} 项建议", warnings);
                session.Advice = session.After.Advice;
            }
            else
            {
                session.Headline = problems > 0
                    ? String.Format("已尝试修复，仍有 {0} 个问题导致无法上网", problems)
                    : "已尝试修复，但仍未上网";
                session.Advice = session.After.Advice;
            }
            return session;
        }

        private static string BuildRepairAdvice(NetworkRepairSession session)
        {
            int succeeded = 0;
            foreach (NetworkFixResult result in session.Fixes)
            {
                if (result.Success)
                {
                    succeeded++;
                }
            }
            StringBuilder text = new StringBuilder();
            text.AppendFormat("已执行 {0} 项修复，复检通过。", session.Fixes.Count);
            if (succeeded < session.Fixes.Count)
            {
                text.AppendFormat("其中 {0} 项未成功，详见下方记录。", session.Fixes.Count - succeeded);
            }
            if (session.After != null && session.After.InternetLatencyMs >= 0)
            {
                text.AppendFormat("当前上网延迟 {0:0} ms。", session.After.InternetLatencyMs);
            }
            return text.ToString();
        }

        private static void EvaluateStability(NetworkCheck check, WlanSnapshot wlan, WifiStabilityAnalysis analysis,
            WifiAdapterCompatibilityReport compat, NetworkDoctorReport report)
        {
            if (!wlan.HasInterface)
            {
                check.Set(CheckState.Skipped, "没有无线网卡，无需检查");
                return;
            }
            if (String.IsNullOrEmpty(wlan.Profile ?? wlan.Candidate) || analysis == null)
            {
                check.Set(CheckState.Skipped, "连上 Wi-Fi 后可分析掉线记录");
                return;
            }
            report.Recommended5G = analysis.Recommended5GProfile;
            List<string> parts = new List<string>();
            if (analysis.HandshakeTimeoutCount > 0)
            {
                parts.Add("握手超时 " + analysis.HandshakeTimeoutCount + " 次");
            }
            if (analysis.RoamBurstCount >= 2)
            {
                parts.Add("漫游断流 " + analysis.RoamBurstCount + " 次");
            }
            if (analysis.LimitedRecoveryCount > 0)
            {
                parts.Add("受限断网 " + analysis.LimitedRecoveryCount + " 次");
            }
            if (analysis.DriverDisconnectCount >= 2)
            {
                parts.Add("驱动断开 " + analysis.DriverDisconnectCount + " 次");
            }
            if (analysis.HasMixedPhy)
            {
                parts.Add("多代路由器混用");
            }
            if (report.WifiBssCount > 1)
            {
                parts.Add("同名热点 " + report.WifiBssCount + " 个");
            }
            string history = parts.Count > 0 ? "近 14 天" + String.Join("、", parts.ToArray()) : null;
            string prefer = String.IsNullOrEmpty(analysis.Recommended5GProfile)
                ? String.Empty
                : "，建议改连「" + analysis.Recommended5GProfile + "」";
            bool pending = compat != null && compat.Found && compat.PendingCount > 0;
            if (analysis.HasCompatibilityRisk && pending)
            {
                check.Set(CheckState.Warning, (history ?? "检测到 Wi-Fi 掉线风险") +
                    String.Format("。网卡有 {0} 项兼容参数可优化{1}", compat.PendingCount, prefer),
                    FixAction.WifiCompat, "兼容优化");
            }
            else if (analysis.HasCompatibilityRisk)
            {
                check.Set(CheckState.Info, (history ?? "曾出现掉线") + "（网卡参数已优化）" + prefer);
            }
            else if (analysis.DisconnectedCount >= 6)
            {
                check.Set(CheckState.Info, String.Format("近 14 天断开 {0} 次，多数是正常的切换或休眠", analysis.DisconnectedCount));
            }
            else
            {
                check.Set(CheckState.Ok, "近 14 天连接稳定，没有频繁掉线");
            }
        }

        private static void Summarize(NetworkDoctorReport report, NetworkInterface primary, WlanSnapshot wlan)
        {
            if (primary == null)
            {
                report.ConnectionText = "当前没有连接任何网络";
            }
            else if (report.AdapterIsWifi && wlan.Connected)
            {
                report.ConnectionText = String.Format("Wi-Fi「{0}」 · 信号 {1}% · {2}", wlan.Ssid ?? wlan.Profile,
                    wlan.Signal, report.LocalIp ?? "未获取 IP");
            }
            else
            {
                string kind = primary.NetworkInterfaceType == NetworkInterfaceType.Ppp ? "宽带拨号" :
                    report.AdapterIsWifi ? "Wi-Fi" : "有线网络";
                report.ConnectionText = kind + " · " + primary.Name + " · " + (report.LocalIp ?? "未获取 IP");
            }

            int problems = report.Count(CheckState.Problem);
            int warnings = report.Count(CheckState.Warning);
            NetworkCheck first = null;
            foreach (NetworkCheck check in report.Checks)
            {
                if (check.State == CheckState.Problem)
                {
                    first = check;
                    break;
                }
            }
            if (first == null)
            {
                foreach (NetworkCheck check in report.Checks)
                {
                    if (check.State == CheckState.Warning)
                    {
                        first = check;
                        break;
                    }
                }
            }

            if (report.NeedsPortalLogin)
            {
                report.Headline = "需要先登录网页认证";
                report.Advice = "点击「一键修复」会打开登录页，登录后就能上网。";
            }
            else if (report.Online && problems == 0 && warnings == 0)
            {
                report.Headline = "网络一切正常";
                report.Advice = report.InternetLatencyMs >= 0
                    ? String.Format("12 项检查全部通过，上网延迟 {0:0} ms。", report.InternetLatencyMs)
                    : "12 项检查全部通过。";
            }
            else if (report.Online)
            {
                report.Headline = String.Format("能上网，但有 {0} 项可以改善", problems + warnings);
                report.Advice = first == null ? String.Empty : first.Title + "：" + first.Detail;
            }
            else
            {
                report.Headline = problems > 0 ? String.Format("发现 {0} 个问题，导致无法上网", problems) : "暂时无法上网";
                report.Advice = first == null ? "没有找到明确原因，可以试试「一键修复」做常规修复。" : first.Title + "：" + first.Detail;
            }
        }

        private static void InspectHosts(NetworkCheck check)
        {
            string path = Path.Combine(Environment.SystemDirectory, @"drivers\etc\hosts");
            try
            {
                if (!File.Exists(path))
                {
                    check.Set(CheckState.Ok, "未被修改");
                    return;
                }
                string[] watched = { "baidu.com", "qq.com", "microsoft.com", "msftconnecttest.com", "bing.com",
                    "windowsupdate.com", "taobao.com", "163.com", "aliyun.com", "apple.com" };
                int active = 0;
                List<string> blocked = new List<string>();
                foreach (string raw in File.ReadAllLines(path))
                {
                    string line = raw;
                    int hash = line.IndexOf('#');
                    if (hash >= 0)
                    {
                        line = line.Substring(0, hash);
                    }
                    string[] parts = line.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
                    if (parts.Length < 2)
                    {
                        continue;
                    }
                    active++;
                    for (int i = 1; i < parts.Length; i++)
                    {
                        string host = parts[i].ToLowerInvariant();
                        foreach (string domain in watched)
                        {
                            if ((host == domain || host.EndsWith("." + domain)) && !blocked.Contains(host))
                            {
                                blocked.Add(host);
                            }
                        }
                    }
                }
                if (blocked.Count > 0)
                {
                    check.Set(CheckState.Warning, String.Format("hosts 文件改写了 {0} 个常用网站（如 {1}），可能导致打不开",
                        blocked.Count, blocked[0]), FixAction.OpenHostsFile, "查看");
                }
                else if (active > 0)
                {
                    check.Set(CheckState.Info, String.Format("有 {0} 条自定义记录，没有涉及常用网站", active));
                }
                else
                {
                    check.Set(CheckState.Ok, "未被修改");
                }
            }
            catch (Exception ex)
            {
                check.Set(CheckState.Skipped, "无法读取 hosts 文件：" + ex.Message);
            }
        }

        // ---------------------------------------------------------------- 修复计划

        public static bool IsAutoFix(FixAction action)
        {
            return Array.IndexOf(AutoFixOrder, action) >= 0;
        }

        public static bool IsExternal(FixAction action)
        {
            return action == FixAction.OpenPortal || action == FixAction.OpenProxySettings ||
                action == FixAction.OpenWifiSettings || action == FixAction.OpenHostsFile ||
                action == FixAction.OpenDeviceManager;
        }

        public static List<FixAction> PlanAutoFixes(NetworkDoctorReport report)
        {
            List<FixAction> plan = new List<FixAction>();
            if (report == null || !report.Diagnosed)
            {
                return plan;
            }
            foreach (FixAction action in AutoFixOrder)
            {
                if (Array.IndexOf(ReportedOnly, action) >= 0)
                {
                    continue;
                }
                foreach (NetworkCheck check in report.Checks)
                {
                    if (check.NeedsAttention && check.Fix == action && !plan.Contains(action))
                    {
                        plan.Add(action);
                    }
                }
            }
            // 连着 Wi-Fi 但上不了网：优先换到同名热点里真正能上网的那台。
            if (!report.Online && report.HasWifi && !String.IsNullOrEmpty(report.WifiProfile) &&
                !plan.Contains(FixAction.WifiAp))
            {
                // 放在最后：先完成续租/兼容优化，再定向锁定真正能上网的那台 AP。
                int portal = plan.IndexOf(FixAction.OpenPortal);
                plan.Insert(portal >= 0 ? portal : plan.Count, FixAction.WifiAp);
            }
            // 原因不明但确实上不了网：做一次常规修复（清缓存 + 重新获取 IP）。
            if (!report.Online && !report.NeedsPortalLogin && !String.IsNullOrEmpty(report.AdapterName))
            {
                if (!plan.Contains(FixAction.FlushCaches))
                {
                    plan.Add(FixAction.FlushCaches);
                }
                if (!plan.Contains(FixAction.RenewIp) && !plan.Contains(FixAction.ConnectWifi))
                {
                    plan.Insert(Math.Min(plan.Count, plan.IndexOf(FixAction.FlushCaches)), FixAction.RenewIp);
                }
            }
            if (plan.Contains(FixAction.OpenPortal))
            {
                plan.Remove(FixAction.OpenPortal);
                plan.Add(FixAction.OpenPortal);
            }
            return plan;
        }

        public static string DescribeFix(FixAction action, NetworkDoctorReport report)
        {
            switch (action)
            {
                case FixAction.TurnOnWifi: return "打开 Wi-Fi 开关";
                case FixAction.EnableAdapter: return "重新启用被禁用的网卡";
                case FixAction.StartServices: return "启动没有运行的网络服务";
                case FixAction.ConnectWifi:
                    return "连接附近保存过的 Wi-Fi「" + (report == null ? String.Empty : report.ConnectCandidate) + "」";
                case FixAction.WifiAp:
                    return "逐个验证同名 Wi-Fi 热点，避开能连上但上不了网的坏热点";
                case FixAction.RenewIp: return "重新获取 IP 地址（网络会断开几秒）";
                case FixAction.SyncTime: return "校准电脑时间";
                case FixAction.UsePublicDns: return "把 DNS 换成公共 DNS 223.5.5.5 / 119.29.29.29（可一键恢复）";
                case FixAction.FlushCaches: return "清理 DNS 和网络缓存";
                case FixAction.WifiCompat: return "优化无线网卡兼容参数，减少掉线（Wi-Fi 会断开 3~5 秒，可一键还原）";
                case FixAction.OpenPortal: return "打开网页认证登录页";
                case FixAction.UseDhcp: return "把 IP 和 DNS 改为自动获取";
                case FixAction.ResetStack: return "重置 Winsock 和 TCP/IP 协议栈（完成后需要重启电脑）";
                case FixAction.OpenProxySettings: return "打开 Windows 代理设置";
                case FixAction.OpenWifiSettings: return "打开 Windows Wi-Fi 设置";
                case FixAction.OpenHostsFile: return "打开 hosts 文件所在位置";
                case FixAction.OpenDeviceManager: return "打开设备管理器";
                default: return action.ToString();
            }
        }

        public static void OpenExternal(FixAction action)
        {
            try
            {
                switch (action)
                {
                    case FixAction.OpenPortal:
                        Process.Start("http://www.msftconnecttest.com/redirect");
                        break;
                    case FixAction.OpenProxySettings:
                        Process.Start("ms-settings:network-proxy");
                        break;
                    case FixAction.OpenWifiSettings:
                        Process.Start("ms-settings:network-wifi");
                        break;
                    case FixAction.OpenHostsFile:
                        Process.Start("explorer.exe", "/select,\"" + Path.Combine(Environment.SystemDirectory, @"drivers\etc\hosts") + "\"");
                        break;
                    case FixAction.OpenDeviceManager:
                        Process.Start("devmgmt.msc");
                        break;
                }
            }
            catch (Exception ex)
            {
                FileLogger.Write("打开系统设置失败: " + ex.Message);
            }
        }

        // ---------------------------------------------------------------- 修复执行

        private static bool ProtectTunnel(NetworkFixResult result)
        {
            foreach (var process in System.Diagnostics.Process.GetProcesses())
            {
                using (process)
                {
                    try
                    {
                        string name = process.ProcessName.ToLowerInvariant();
                        if (name.Contains("clash") || name.Contains("mihomo"))
                        {
                            result.Lines.Add("检测到 Clash 或 Mihomo，跳过 DNS、DHCP 和协议栈更改。");
                            return true;
                        }
                    }
                    catch (InvalidOperationException) { }
                }
            }
            return false;
        }

        public static NetworkFixResult RunFix(FixAction action, NetworkDoctorReport report, Action<string> status)
        {
            NetworkFixResult result = new NetworkFixResult();
            if ((action == FixAction.UsePublicDns || action == FixAction.UseDhcp ||
                action == FixAction.ResetStack || action == FixAction.RenewIp) && ProtectTunnel(result))
                return result;
            Action<string> say = delegate(string text)
            {
                if (status != null)
                {
                    status(text);
                }
            };
            try
            {
                switch (action)
                {
                    case FixAction.TurnOnWifi:
                        say("正在打开 Wi-Fi…");
                        result.Success = WifiRepair.SetRadioOn(report.WifiId);
                        result.Lines.Add(result.Success ? "已打开 Wi-Fi 开关。" : "无法通过程序打开 Wi-Fi，请在任务栏网络面板中手动打开。");
                        if (result.Success)
                        {
                            say("Wi-Fi 已打开，正在等待自动连接…");
                            result.Lines.Add(WifiRepair.WaitForRoute(report.WifiId, 12)
                                ? "Windows 已自动连上 Wi-Fi。" : "Wi-Fi 已打开，暂未自动连接。");
                        }
                        break;
                    case FixAction.EnableAdapter:
                        say("正在启用网卡…");
                        result.Success = true;
                        foreach (string name in report.DisabledAdapters)
                        {
                            bool ok = RunTool(result, "netsh.exe", "interface set interface name=\"" + name + "\" admin=enabled",
                                "已启用网卡「" + name + "」。", "启用网卡「" + name + "」失败");
                            result.Success &= ok;
                        }
                        Thread.Sleep(6000);
                        break;
                    case FixAction.StartServices:
                        result.Success = StartServices(report.StoppedServices.Count > 0
                            ? report.StoppedServices
                            : new List<string> { "WlanSvc" }, result, say);
                        break;
                    case FixAction.ConnectWifi:
                        say("正在连接「" + report.ConnectCandidate + "」…");
                        result.Success = WifiRepair.ConnectProfileAndWait(report.WifiId, report.ConnectCandidate, 20);
                        result.Lines.Add(result.Success
                            ? "已连接「" + report.ConnectCandidate + "」。"
                            : "连接「" + report.ConnectCandidate + "」没有成功，可在「更多工具 → 指定 Wi-Fi 修复」里查看原因。");
                        break;
                    case FixAction.WifiAp:
                        say("正在逐个验证「" + (String.IsNullOrEmpty(report.WifiSsid) ? report.WifiProfile : report.WifiSsid) + "」的同名热点…");
                        WifiApRepairResult apRepair = WifiRepair.RepairAccessPoint(report.WifiId,
                            String.IsNullOrEmpty(report.WifiSsid) ? report.WifiProfile : report.WifiSsid,
                            report.WifiProfile, say);
                        result.Success = apRepair.Success;
                        result.Lines.AddRange(apRepair.Lines);
                        break;
                    case FixAction.RenewIp:
                        result.Success = RenewIp(report, result, say);
                        break;
                    case FixAction.SyncTime:
                        result.Success = SyncTime(result, say);
                        break;
                    case FixAction.UsePublicDns:
                        result.Success = UsePublicDns(report, result, say);
                        break;
                    case FixAction.FlushCaches:
                        say("正在清理 DNS 和网络缓存…");
                        result.Success = FlushCaches(result);
                        break;
                    case FixAction.WifiCompat:
                        WifiAdapterApplyResult compat = WifiRepair.ApplyAdapterCompatibility(report.WifiId,
                            report.Recommended5G, report.WifiProfile, say);
                        result.Success = compat.Success;
                        result.Lines.AddRange(compat.Lines);
                        break;
                    case FixAction.UseDhcp:
                        result.Success = UseDhcp(report, result, say);
                        break;
                    case FixAction.ResetStack:
                        say("正在重置网络协议栈…");
                        RepairResult reset = NetworkDiagnostics.AdvancedRepair();
                        result.Success = reset.Success;
                        result.RestartRequired = reset.RestartRequired;
                        result.Lines.AddRange(reset.Lines);
                        break;
                    default:
                        if (IsExternal(action))
                        {
                            OpenExternal(action);
                            result.Success = true;
                            result.Lines.Add("已" + DescribeFix(action, report) + "。");
                        }
                        break;
                }
            }
            catch (Exception ex)
            {
                result.Success = false;
                result.Lines.Add(DescribeFix(action, report) + "失败：" + ex.Message);
                FileLogger.Write("网络修复动作 " + action + " 失败: " + ex);
            }
            result.Summary = (result.Success ? "✓ " : "✗ ") + DescribeFix(action, report);
            FileLogger.Write("网络修复 " + action + ":\r\n" + String.Join("\r\n", result.Lines.ToArray()));
            return result;
        }

        public static NetworkFixResult RestartAdapter(Action<string> status)
        {
            NetworkFixResult result = new NetworkFixResult();
            NetworkInterface primary = SelectPrimaryAdapter();
            Guid id;
            if (primary == null)
            {
                WlanSnapshot wlan = WifiRepair.ReadWlanSnapshot(false);
                if (!wlan.HasInterface)
                {
                    result.Lines.Add("没有找到正在使用的网卡。");
                    return result;
                }
                id = wlan.InterfaceId;
            }
            else if (!Guid.TryParse(primary.Id, out id))
            {
                result.Lines.Add("无法识别网卡标识。");
                return result;
            }
            if (status != null)
            {
                status("正在重启网卡（网络会断开几秒）…");
            }
            result.Success = WifiRepair.RestartAdapter(id);
            result.Lines.Add(result.Success ? "已重启网卡。" : "网卡重启失败，可在 Windows 设置中关闭再打开网络。");
            if (result.Success)
            {
                Thread.Sleep(2500);
                result.Lines.Add(WifiRepair.WaitForRoute(id, 15) ? "网卡已恢复连接。" : "网卡已重启，正在等待重新连接。");
            }
            FileLogger.Write("重启网卡:\r\n" + String.Join("\r\n", result.Lines.ToArray()));
            return result;
        }

        private static bool RunTool(NetworkFixResult result, string tool, string arguments, string okText, string failText)
        {
            ProcessRunResult run = ProcessRunner.Run(Path.Combine(Environment.SystemDirectory, tool), arguments, 20000);
            bool ok = !run.TimedOut && run.ExitCode == 0;
            if (ok)
            {
                if (!String.IsNullOrEmpty(okText))
                {
                    result.Lines.Add(okText);
                }
            }
            else
            {
                string detail = run.TimedOut ? "超时" : run.Combined.Trim();
                if (detail.Length > 120)
                {
                    detail = detail.Substring(0, 120) + "…";
                }
                result.Lines.Add(failText + (detail.Length > 0 ? "：" + detail : "。"));
            }
            return ok;
        }

        public static bool FlushCaches(NetworkFixResult result)
        {
            bool dns = RunTool(result, "ipconfig.exe", "/flushdns", "已清理 DNS 缓存。", "清理 DNS 缓存失败");
            bool arp = RunTool(result, "netsh.exe", "interface ip delete arpcache", "已清理 ARP 缓存。", "清理 ARP 缓存失败");
            RunTool(result, "netsh.exe", "interface ip delete destinationcache", "已清理路由缓存。", "清理路由缓存失败");
            return dns && arp;
        }

        private static bool StartServices(List<string> names, NetworkFixResult result, Action<string> say)
        {
            bool all = true;
            foreach (string name in names)
            {
                say("正在启动 " + ServiceDisplay(name) + "…");
                try
                {
                    using (ServiceController controller = new ServiceController(name))
                    {
                        if (controller.Status == ServiceControllerStatus.Running)
                        {
                            continue;
                        }
                        if (controller.StartType == ServiceStartMode.Disabled)
                        {
                            RunTool(result, "sc.exe", "config " + name + " start= auto",
                                ServiceDisplay(name) + " 已改为自动启动。", ServiceDisplay(name) + " 启动类型修改失败");
                        }
                        controller.Start();
                        controller.WaitForStatus(ServiceControllerStatus.Running, TimeSpan.FromSeconds(15));
                        result.Lines.Add("已启动 " + ServiceDisplay(name) + "。");
                    }
                }
                catch (Exception ex)
                {
                    all = false;
                    result.Lines.Add("启动 " + ServiceDisplay(name) + " 失败：" + ex.Message);
                }
            }
            if (names.Contains("WlanSvc"))
            {
                Thread.Sleep(5000);
            }
            return all;
        }

        private static bool RenewIp(NetworkDoctorReport report, NetworkFixResult result, Action<string> say)
        {
            string name = report.AdapterName;
            if (String.IsNullOrEmpty(name) && report.HasWifi)
            {
                NetworkInterface wifi = FindById(report.WifiId.ToString("B"));
                name = wifi == null ? null : wifi.Name;
            }
            if (String.IsNullOrEmpty(name) || !WifiRepair.CanRenew(name))
            {
                result.Lines.Add("无法确定要修复的网卡。");
                return false;
            }
            say("正在向路由器重新申请 IP 地址…");
            ProcessRunResult run = ProcessRunner.Run(Path.Combine(Environment.SystemDirectory, "ipconfig.exe"),
                "/renew \"" + name + "\"", 25000);
            result.Lines.Add(run.TimedOut ? "重新获取 IP 超时。" :
                run.ExitCode == 0 ? "已重新获取 IP 地址。" : "重新获取 IP 未完成（退出码 " + run.ExitCode + "）。");
            NetworkInterface adapter = FindById(report.AdapterId);
            string gateway = adapter == null ? null : Ipv4Gateway(adapter);
            bool healthy = gateway != null && Ping(gateway, 2, 900).Received > 0;
            if (!healthy && report.HasWifi && !String.IsNullOrEmpty(report.WifiProfile))
            {
                say("正在重新连接 Wi-Fi「" + report.WifiProfile + "」…");
                bool reconnected = WifiRepair.ReconnectProfile(report.WifiId, report.WifiProfile, 20);
                result.Lines.Add(reconnected ? "已重新连接 Wi-Fi。" : "重新连接 Wi-Fi 没有成功。");
                adapter = FindById(report.AdapterId);
                gateway = adapter == null ? null : Ipv4Gateway(adapter);
            }
            return gateway != null;
        }

        private static bool SyncTime(NetworkFixResult result, Action<string> say)
        {
            say("正在校准电脑时间…");
            try
            {
                using (ServiceController controller = new ServiceController("W32Time"))
                {
                    if (controller.StartType == ServiceStartMode.Disabled)
                    {
                        RunTool(result, "sc.exe", "config W32Time start= demand", null, "时间服务启动类型修改失败");
                    }
                    if (controller.Status != ServiceControllerStatus.Running)
                    {
                        controller.Start();
                        controller.WaitForStatus(ServiceControllerStatus.Running, TimeSpan.FromSeconds(10));
                    }
                }
            }
            catch (Exception ex)
            {
                result.Lines.Add("启动 Windows 时间服务失败：" + ex.Message);
            }
            RunTool(result, "w32tm.exe", "/resync /force", "已向时间服务器同步。", "时间服务器同步失败");
            DateTime? server = ReadServerUtc();
            if (!server.HasValue)
            {
                result.Lines.Add("暂时无法获取网络时间，请联网后再校准。");
                return false;
            }
            double skew = (DateTime.UtcNow - server.Value).TotalMinutes;
            if (Math.Abs(skew) < 2)
            {
                result.Lines.Add("电脑时间已准确。");
                return true;
            }
            // 时间服务器被屏蔽（校园网/公司网常见）时，直接按网站返回的标准时间校准。
            SystemTime time = new SystemTime(server.Value);
            if (SetSystemTime(ref time))
            {
                result.Lines.Add("已按网络标准时间校准电脑时钟。");
                return true;
            }
            result.Lines.Add("校准时间失败，请在「设置 → 时间和语言」中点击「立即同步」。");
            return false;
        }

        private static DateTime? ReadServerUtc()
        {
            ProbeResult http = Probe("http://www.msftconnecttest.com/connecttest.txt", false, 5000);
            if (http.ServerUtc.HasValue)
            {
                return http.ServerUtc;
            }
            ProbeResult https = Probe("https://www.baidu.com/", true, 5000);
            return https.ServerUtc;
        }

        public static bool HasDnsBackup()
        {
            return File.Exists(DnsBackupFile);
        }

        private static bool UsePublicDns(NetworkDoctorReport report, NetworkFixResult result, Action<string> say)
        {
            NetworkInterface adapter = FindById(report.AdapterId) ?? SelectPrimaryAdapter();
            if (adapter == null || !WifiRepair.CanRenew(adapter.Name))
            {
                result.Lines.Add("无法确定要修改 DNS 的网卡。");
                return false;
            }
            say("正在切换为公共 DNS…");
            if (!HasDnsBackup())
            {
                DnsBackup backup = new DnsBackup
                {
                    AdapterId = adapter.Id,
                    AdapterName = adapter.Name,
                    SavedAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
                    Servers = ReadStaticDns(adapter.Id)
                };
                backup.WasDhcp = backup.Servers.Count == 0;
                Directory.CreateDirectory(AppPaths.DataDirectory);
                File.WriteAllText(DnsBackupFile, new JavaScriptSerializer().Serialize(backup), Encoding.UTF8);
                result.Lines.Add(backup.WasDhcp ? "已备份原设置（自动获取 DNS）。" :
                    "已备份原 DNS：" + String.Join(", ", backup.Servers.ToArray()) + "。");
            }
            bool ok = RunTool(result, "netsh.exe", "interface ipv4 set dnsservers name=\"" + adapter.Name +
                "\" source=static address=" + PublicDns[0] + " register=primary validate=no",
                "首选 DNS 已设为 " + PublicDns[0] + "。", "设置首选 DNS 失败");
            if (ok)
            {
                RunTool(result, "netsh.exe", "interface ipv4 add dnsservers name=\"" + adapter.Name +
                    "\" address=" + PublicDns[1] + " index=2 validate=no",
                    "备用 DNS 已设为 " + PublicDns[1] + "。", "设置备用 DNS 失败");
            }
            RunTool(result, "ipconfig.exe", "/flushdns", null, "清理 DNS 缓存失败");
            if (ok)
            {
                result.Lines.Add("可在「更多工具 → 恢复原来的 DNS」随时还原。");
            }
            return ok;
        }

        public static NetworkFixResult RestoreDns()
        {
            NetworkFixResult result = new NetworkFixResult();
            if (ProtectTunnel(result)) return result;
            if (!HasDnsBackup())
            {
                result.Lines.Add("没有找到 DNS 备份，当前 DNS 未被本工具修改。");
                return result;
            }
            try
            {
                DnsBackup backup = new JavaScriptSerializer().Deserialize<DnsBackup>(File.ReadAllText(DnsBackupFile, Encoding.UTF8));
                NetworkInterface adapter = FindById(backup.AdapterId);
                string name = adapter != null ? adapter.Name : backup.AdapterName;
                if (String.IsNullOrEmpty(name) || !WifiRepair.CanRenew(name))
                {
                    result.Lines.Add("找不到原来的网卡，无法恢复 DNS。");
                    return result;
                }
                if (backup.WasDhcp || backup.Servers == null || backup.Servers.Count == 0)
                {
                    result.Success = RunTool(result, "netsh.exe", "interface ipv4 set dnsservers name=\"" + name + "\" source=dhcp",
                        "DNS 已恢复为自动获取。", "恢复自动 DNS 失败");
                }
                else
                {
                    result.Success = true;
                    for (int i = 0; i < backup.Servers.Count; i++)
                    {
                        IPAddress parsed;
                        if (!IPAddress.TryParse(backup.Servers[i], out parsed))
                        {
                            continue;
                        }
                        string args = i == 0
                            ? "interface ipv4 set dnsservers name=\"" + name + "\" source=static address=" + parsed + " register=primary validate=no"
                            : "interface ipv4 add dnsservers name=\"" + name + "\" address=" + parsed + " index=" + (i + 1) + " validate=no";
                        result.Success &= RunTool(result, "netsh.exe", args, null, "恢复 DNS " + parsed + " 失败");
                    }
                    if (result.Success)
                    {
                        result.Lines.Add("已恢复原 DNS：" + String.Join(", ", backup.Servers.ToArray()) + "。");
                    }
                }
                RunTool(result, "ipconfig.exe", "/flushdns", null, "清理 DNS 缓存失败");
                if (result.Success)
                {
                    File.Delete(DnsBackupFile);
                }
            }
            catch (Exception ex)
            {
                result.Lines.Add("恢复 DNS 失败：" + ex.Message);
            }
            FileLogger.Write("恢复 DNS:\r\n" + String.Join("\r\n", result.Lines.ToArray()));
            return result;
        }

        private static List<string> ReadStaticDns(string adapterId)
        {
            List<string> servers = new List<string>();
            try
            {
                using (RegistryKey key = Registry.LocalMachine.OpenSubKey(
                    @"SYSTEM\CurrentControlSet\Services\Tcpip\Parameters\Interfaces\" + adapterId))
                {
                    string value = key == null ? null : key.GetValue("NameServer") as string;
                    if (!String.IsNullOrWhiteSpace(value))
                    {
                        foreach (string part in value.Split(new[] { ',', ' ', ';' }, StringSplitOptions.RemoveEmptyEntries))
                        {
                            IPAddress parsed;
                            if (IPAddress.TryParse(part, out parsed))
                            {
                                servers.Add(parsed.ToString());
                            }
                        }
                    }
                }
            }
            catch
            {
            }
            return servers;
        }

        private static bool UseDhcp(NetworkDoctorReport report, NetworkFixResult result, Action<string> say)
        {
            NetworkInterface adapter = FindById(report.AdapterId);
            if (adapter == null || !WifiRepair.CanRenew(adapter.Name))
            {
                result.Lines.Add("无法确定要修改的网卡。");
                return false;
            }
            say("正在把 IP 改为自动获取…");
            result.Lines.Add("原手动 IP：" + (report.LocalIp ?? "无") + "，网关：" + (report.Gateway ?? "无") + "（已记入日志）。");
            bool ip = RunTool(result, "netsh.exe", "interface ipv4 set address name=\"" + adapter.Name + "\" source=dhcp",
                "IP 已改为自动获取。", "修改 IP 获取方式失败");
            RunTool(result, "netsh.exe", "interface ipv4 set dnsservers name=\"" + adapter.Name + "\" source=dhcp",
                "DNS 已改为自动获取。", "修改 DNS 获取方式失败");
            if (ip)
            {
                Guid id;
                if (Guid.TryParse(adapter.Id, out id))
                {
                    WifiRepair.WaitForRoute(id, 12);
                }
            }
            return ip;
        }

        // ---------------------------------------------------------------- 探测工具

        private sealed class PingStats
        {
            public int Sent;
            public int Received;
            public double AverageMs;

            public double LossPercent
            {
                get { return Sent == 0 ? 0 : (Sent - Received) * 100.0 / Sent; }
            }
        }

        private static PingStats Ping(string address, int count, int timeout)
        {
            PingStats stats = new PingStats();
            if (String.IsNullOrEmpty(address))
            {
                return stats;
            }
            double total = 0;
            try
            {
                using (System.Net.NetworkInformation.Ping ping = new System.Net.NetworkInformation.Ping())
                {
                    for (int i = 0; i < count; i++)
                    {
                        stats.Sent++;
                        try
                        {
                            PingReply reply = ping.Send(address, timeout);
                            if (reply != null && reply.Status == IPStatus.Success)
                            {
                                stats.Received++;
                                total += reply.RoundtripTime;
                            }
                        }
                        catch
                        {
                        }
                        if (i < count - 1)
                        {
                            Thread.Sleep(120);
                        }
                    }
                }
            }
            catch
            {
            }
            stats.AverageMs = stats.Received > 0 ? total / stats.Received : 0;
            return stats;
        }

        private static bool TcpReachable(string host, int port, int timeout)
        {
            try
            {
                using (TcpClient client = new TcpClient())
                {
                    IAsyncResult pending = client.BeginConnect(host, port, null, null);
                    using (WaitHandle wait = pending.AsyncWaitHandle)
                    {
                        if (!wait.WaitOne(timeout))
                        {
                            return false;
                        }
                        client.EndConnect(pending);
                        return true;
                    }
                }
            }
            catch
            {
                return false;
            }
        }

        private static int ResolveCount(string[] hosts, int timeout)
        {
            List<IAsyncResult> pending = new List<IAsyncResult>();
            foreach (string host in hosts)
            {
                try
                {
                    pending.Add(Dns.BeginGetHostAddresses(host, null, null));
                }
                catch
                {
                    pending.Add(null);
                }
            }
            Stopwatch timer = Stopwatch.StartNew();
            int count = 0;
            foreach (IAsyncResult item in pending)
            {
                if (item == null)
                {
                    continue;
                }
                int remaining = Math.Max(0, timeout - (int)timer.ElapsedMilliseconds);
                try
                {
                    if (item.AsyncWaitHandle.WaitOne(remaining) && Dns.EndGetHostAddresses(item).Length > 0)
                    {
                        count++;
                    }
                }
                catch
                {
                }
            }
            return count;
        }

        private sealed class ProbeResult
        {
            public bool Responded;
            public bool Ok;
            public int Status;
            public string Body = String.Empty;
            public DateTime? ServerUtc;
            public WebExceptionStatus Error = WebExceptionStatus.Success;
        }

        private static ProbeResult Probe(string url, bool head, int timeout)
        {
            ProbeResult result = new ProbeResult();
            try
            {
                ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
                HttpWebRequest request = (HttpWebRequest)WebRequest.Create(url);
                request.Proxy = null;
                request.Method = head ? "HEAD" : "GET";
                request.UserAgent = "Mozilla/5.0 PcManagerLite";
                request.AllowAutoRedirect = false;
                request.KeepAlive = false;
                request.Timeout = timeout;
                request.ReadWriteTimeout = timeout;
                using (HttpWebResponse response = (HttpWebResponse)request.GetResponse())
                {
                    ReadResponse(response, head, result);
                }
            }
            catch (WebException ex)
            {
                result.Error = ex.Status;
                HttpWebResponse response = ex.Response as HttpWebResponse;
                if (response != null)
                {
                    using (response)
                    {
                        ReadResponse(response, head, result);
                    }
                }
            }
            catch
            {
                result.Error = WebExceptionStatus.UnknownError;
            }
            return result;
        }

        private static void ReadResponse(HttpWebResponse response, bool head, ProbeResult result)
        {
            result.Responded = true;
            result.Status = (int)response.StatusCode;
            result.Ok = result.Status >= 200 && result.Status < 500 && result.Status != 511;
            string date = response.Headers["Date"];
            DateTime parsed;
            if (!String.IsNullOrEmpty(date) && DateTime.TryParse(date, System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal, out parsed))
            {
                result.ServerUtc = parsed;
            }
            if (!head)
            {
                try
                {
                    using (Stream stream = response.GetResponseStream())
                    using (StreamReader reader = new StreamReader(stream, Encoding.UTF8))
                    {
                        char[] buffer = new char[4096];
                        int read = reader.Read(buffer, 0, buffer.Length);
                        result.Body = read > 0 ? new string(buffer, 0, read) : String.Empty;
                    }
                }
                catch
                {
                }
            }
        }

        // ---------------------------------------------------------------- 文本

        public static string StateText(CheckState state)
        {
            switch (state)
            {
                case CheckState.Ok: return "正常";
                case CheckState.Info: return "提示";
                case CheckState.Warning: return "注意";
                case CheckState.Problem: return "问题";
                case CheckState.Skipped: return "跳过";
                case CheckState.Running: return "检查中";
                default: return "等待";
            }
        }

        private static string ServiceDisplay(string name)
        {
            switch (name)
            {
                case "Dhcp": return "DHCP 客户端";
                case "Dnscache": return "DNS 客户端";
                case "NlaSvc": return "网络位置感知";
                case "WlanSvc": return "WLAN 服务";
                case "W32Time": return "时间服务";
                default: return name;
            }
        }

        private static string SignalWord(int signal)
        {
            if (signal >= 75)
            {
                return "很好";
            }
            if (signal >= 50)
            {
                return "良好";
            }
            if (signal >= 35)
            {
                return "一般";
            }
            return "很弱";
        }

        private static string FormatSpeed(long bitsPerSecond)
        {
            if (bitsPerSecond >= 1000000000L)
            {
                return (bitsPerSecond / 1000000000.0).ToString("0.#") + " Gbps";
            }
            return (bitsPerSecond / 1000000L) + " Mbps";
        }

        private static string FormatMinutes(double minutes)
        {
            if (minutes >= 60 * 24)
            {
                return (minutes / 60 / 24).ToString("0.#") + " 天";
            }
            if (minutes >= 60)
            {
                return (minutes / 60).ToString("0.#") + " 小时";
            }
            return minutes.ToString("0") + " 分钟";
        }

        private sealed class DnsBackup
        {
            public string AdapterId { get; set; }
            public string AdapterName { get; set; }
            public bool WasDhcp { get; set; }
            public List<string> Servers { get; set; }
            public string SavedAt { get; set; }

            public DnsBackup()
            {
                Servers = new List<string>();
            }
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct SystemTime
        {
            public ushort Year;
            public ushort Month;
            public ushort DayOfWeek;
            public ushort Day;
            public ushort Hour;
            public ushort Minute;
            public ushort Second;
            public ushort Milliseconds;

            public SystemTime(DateTime utc)
            {
                Year = (ushort)utc.Year;
                Month = (ushort)utc.Month;
                DayOfWeek = (ushort)utc.DayOfWeek;
                Day = (ushort)utc.Day;
                Hour = (ushort)utc.Hour;
                Minute = (ushort)utc.Minute;
                Second = (ushort)utc.Second;
                Milliseconds = (ushort)utc.Millisecond;
            }
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool SetSystemTime(ref SystemTime time);
    }
}
