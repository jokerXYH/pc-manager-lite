using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using Microsoft.Win32;

namespace PcManagerLite
{
    internal sealed class WifiApCandidate
    {
        public string Ssid;
        public string Bssid;
        public byte[] Mac;
        public int Signal;
        public int Rssi;
        public int Frequency;
        public int Phy;
        public string Band;
        public string Standard;
        public int GenRank;

        public override string ToString()
        {
            return Bssid + " · " + Signal + "% · " + Band;
        }
    }

    internal sealed class WifiApRepairResult
    {
        public bool Success;
        public string Ssid;
        public string Bssid;
        public int Signal;
        public int Tried;
        public string Detail;
        public readonly List<string> Lines = new List<string>();
    }

    // 极方这类“同一个 Wi-Fi 名称下有多台路由器”的场景：
    // Windows 只看信号强弱，可能连到信号很好但上不了网的旧 AP。
    // 这里逐个 BSSID 定向连接，必须同时通过 DHCP、网关和外网 443 才留下。
    internal static partial class WifiRepair
    {
        private const string ApStateRoot = @"Software\PcManagerLite\WifiAccessPoints";
        private static readonly TimeSpan ApBadDuration = TimeSpan.FromHours(24);

        internal static int CountAccessPoints(Guid interfaceId, string ssid)
        {
            IntPtr handle = Open();
            try
            {
                return ReadAccessPoints(handle, interfaceId, ssid, false).Count;
            }
            finally
            {
                WlanCloseHandle(handle, IntPtr.Zero);
            }
        }

        internal static WifiApRepairResult RepairAccessPoint(Guid interfaceId, string ssid, string profile,
            Action<string> progress)
        {
            WifiApRepairResult result = new WifiApRepairResult { Ssid = ssid };
            if (interfaceId == Guid.Empty || String.IsNullOrEmpty(ssid))
            {
                result.Detail = "没有可用的无线网卡或 Wi-Fi 名称。";
                return result;
            }

            string targetProfile = String.IsNullOrEmpty(profile) ? ssid : profile;
            IntPtr handle = Open();
            try
            {
                WlanSnapshot current = new WlanSnapshot();
                ReadConnection(handle, interfaceId, current);
                string original = current.Connected && String.Equals(current.Ssid, ssid, StringComparison.Ordinal)
                    ? current.Bssid : null;

                if (!String.IsNullOrEmpty(original))
                {
                    LeaseStatus lease = ReadLease(interfaceId);
                    if (lease.HasRoute && ProbeUplink(interfaceId, 3500))
                    {
                        MarkApGood(interfaceId, ssid, original);
                        result.Success = true;
                        result.Bssid = original;
                        result.Signal = current.Signal;
                        result.Detail = "当前热点已验证可上网，无需切换。";
                        result.Lines.Add("当前热点 " + original + " 已验证：IP " + lease.ValidAddress +
                            " · 网关 " + lease.Gateway + " · 外网已通。");
                        return result;
                    }
                    result.Lines.Add("当前热点 " + original + " 未通过上网验证，开始尝试同名热点。");
                }

                List<WifiApCandidate> aps = ReadAccessPoints(handle, interfaceId, ssid, true);
                if (aps.Count == 0)
                {
                    result.Detail = "附近没有扫到「" + ssid + "」，请靠近路由器后重试。";
                    return result;
                }

                string good = GetGoodAp(interfaceId, ssid);
                aps.Sort(delegate(WifiApCandidate a, WifiApCandidate b)
                {
                    bool goodA = String.Equals(a.Bssid, good, StringComparison.OrdinalIgnoreCase);
                    bool goodB = String.Equals(b.Bssid, good, StringComparison.OrdinalIgnoreCase);
                    if (goodA != goodB) return goodA ? -1 : 1;
                    bool badA = IsApBad(interfaceId, ssid, a.Bssid);
                    bool badB = IsApBad(interfaceId, ssid, b.Bssid);
                    if (badA != badB) return badA ? 1 : -1;
                    if (a.Signal != b.Signal) return b.Signal.CompareTo(a.Signal);
                    return b.GenRank.CompareTo(a.GenRank);
                });

                List<WifiApCandidate> available = new List<WifiApCandidate>();
                foreach (WifiApCandidate ap in aps)
                {
                    if (!IsApBad(interfaceId, ssid, ap.Bssid))
                    {
                        available.Add(ap);
                    }
                }
                if (available.Count == 0)
                {
                    available.AddRange(aps);
                    result.Lines.Add("同名热点都曾被标记为不稳定，本次全部重新验证。");
                }

                result.Lines.Add(String.Format("发现 {0} 个同名热点，本次验证 {1} 个。", aps.Count, available.Count));
                int index = 0;
                foreach (WifiApCandidate ap in available)
                {
                    index++;
                    result.Tried++;
                    if (progress != null)
                    {
                        progress(String.Format("正在验证 {0}/{1}：{2} · {3}% · {4}",
                            index, available.Count, ap.Bssid, ap.Signal, ap.Band));
                    }
                    string detail;
                    if (TryConnectBssid(handle, interfaceId, targetProfile, ap, 8, out detail))
                    {
                        MarkApGood(interfaceId, ssid, ap.Bssid);
                        result.Success = true;
                        result.Bssid = ap.Bssid;
                        result.Signal = ap.Signal;
                        result.Detail = "已锁定可用热点 " + ap.Bssid + "（" + detail + "）。";
                        result.Lines.Add("√ " + ap.Bssid + "：" + detail);
                        return result;
                    }
                    MarkApBad(interfaceId, ssid, ap.Bssid);
                    result.Lines.Add("× " + ap.Bssid + "：" + detail);
                    try
                    {
                        Guid id = interfaceId;
                        WlanDisconnect(handle, ref id, IntPtr.Zero);
                    }
                    catch
                    {
                    }
                    Thread.Sleep(700);
                }

                if (!String.IsNullOrEmpty(original))
                {
                    try
                    {
                        RequestConnectionToBssid(handle, interfaceId, targetProfile, ParseMac(original));
                    }
                    catch
                    {
                    }
                }
                result.Detail = "所有同名热点都没有通过「DHCP + 网关 + 外网」验证。";
                return result;
            }
            catch (Exception ex)
            {
                result.Detail = "热点验证失败：" + ex.Message;
                return result;
            }
            finally
            {
                WlanCloseHandle(handle, IntPtr.Zero);
            }
        }

        private static List<WifiApCandidate> ReadAccessPoints(IntPtr handle, Guid interfaceId, string ssid, bool scan)
        {
            if (scan)
            {
                try
                {
                    Guid scanId = interfaceId;
                    if (WlanScan(handle, ref scanId, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero) == 0)
                    {
                        Thread.Sleep(3500);
                    }
                }
                catch
                {
                }
            }

            IntPtr list = IntPtr.Zero;
            try
            {
                Guid id = interfaceId;
                uint error = WlanGetNetworkBssList(handle, ref id, IntPtr.Zero, 1, false, IntPtr.Zero, out list);
                if (error != 0)
                {
                    if (error == 5)
                    {
                        throw new InvalidOperationException("Windows 拒绝读取热点列表，请打开「位置服务」后重试。");
                    }
                    throw new Win32Exception(unchecked((int)error));
                }

                int total = Marshal.ReadInt32(list);
                int count = Marshal.ReadInt32(list, 4);
                int size = Marshal.SizeOf(typeof(BssEntry));
                if (total < 8 || count < 0 || count > (total - 8) / size)
                {
                    return new List<WifiApCandidate>();
                }

                Dictionary<string, WifiApCandidate> result =
                    new Dictionary<string, WifiApCandidate>(StringComparer.OrdinalIgnoreCase);
                for (int i = 0; i < count; i++)
                {
                    IntPtr pointer = IntPtr.Add(list, 8 + i * size);
                    BssEntry entry = (BssEntry)Marshal.PtrToStructure(pointer, typeof(BssEntry));
                    if (entry.Type != 1)
                    {
                        continue;
                    }
                    string name = DecodeSsid(entry.Ssid);
                    if (!String.Equals(name, ssid, StringComparison.Ordinal))
                    {
                        continue;
                    }
                    string bssid = FormatMac(entry.Mac);
                    if (String.IsNullOrEmpty(bssid))
                    {
                        continue;
                    }

                    WifiApCandidate ap = new WifiApCandidate
                    {
                        Ssid = name,
                        Bssid = bssid,
                        Mac = entry.Mac,
                        Signal = (int)Math.Min(100u, entry.Signal),
                        Rssi = entry.Rssi,
                        Frequency = entry.Frequency,
                        Phy = entry.Phy,
                        Band = GetBand(entry.Frequency),
                        Standard = GetStandard(entry.Phy, entry.Frequency),
                        GenRank = GetGenRank(entry.Phy)
                    };
                    WifiApCandidate existing;
                    if (!result.TryGetValue(bssid, out existing) || ap.Signal > existing.Signal)
                    {
                        result[bssid] = ap;
                    }
                }
                return new List<WifiApCandidate>(result.Values);
            }
            finally
            {
                if (list != IntPtr.Zero)
                {
                    WlanFreeMemory(list);
                }
            }
        }

        private static bool TryConnectBssid(IntPtr handle, Guid id, string profile, WifiApCandidate ap,
            int seconds, out string detail)
        {
            detail = "";
            WlanSnapshot current = new WlanSnapshot();
            ReadConnection(handle, id, current);
            if (!(current.Connected && String.Equals(current.Bssid, ap.Bssid, StringComparison.OrdinalIgnoreCase)))
            {
                if (current.Connected)
                {
                    Guid disconnectId = id;
                    WlanDisconnect(handle, ref disconnectId, IntPtr.Zero);
                    Thread.Sleep(700);
                }
                RequestConnectionToBssid(handle, id, profile, ap.Mac);
            }

            Stopwatch timer = Stopwatch.StartNew();
            bool associated = false;
            while (timer.Elapsed.TotalSeconds < seconds)
            {
                WlanSnapshot now = new WlanSnapshot();
                ReadConnection(handle, id, now);
                if (now.Connected && String.Equals(now.Bssid, ap.Bssid, StringComparison.OrdinalIgnoreCase))
                {
                    associated = true;
                    break;
                }
                Thread.Sleep(300);
            }
            if (!associated)
            {
                detail = "关联超时";
                return false;
            }

            LeaseStatus lease = WaitForLease(id, 12);
            if (!lease.HasRoute)
            {
                detail = "已关联，但没有取得 IP 或默认网关";
                return false;
            }
            if (!ProbeUplink(id, 4500))
            {
                detail = "IP " + lease.ValidAddress + "，网关 " + lease.Gateway + "，但外网 443 连接失败";
                return false;
            }
            detail = "IP " + lease.ValidAddress + " · 网关 " + lease.Gateway + " · 外网已通";
            return true;
        }

        private static LeaseStatus WaitForLease(Guid id, int seconds)
        {
            Stopwatch timer = Stopwatch.StartNew();
            LeaseStatus lease = ReadLease(id);
            while (!lease.HasRoute && timer.Elapsed.TotalSeconds < seconds)
            {
                Thread.Sleep(500);
                lease = ReadLease(id);
            }
            return lease;
        }

        // 绑定到这张 Wi-Fi 网卡发 TCP，避免 Clash/VPN 的 TUN 把检测流量接走。
        private static bool ProbeUplink(Guid id, int timeoutMs)
        {
            NetworkInterface adapter = FindAdapter(id);
            if (adapter == null || adapter.OperationalStatus != OperationalStatus.Up)
            {
                return false;
            }

            IPAddress source = null;
            int index = -1;
            try
            {
                foreach (UnicastIPAddressInformation item in adapter.GetIPProperties().UnicastAddresses)
                {
                    if (item.Address.AddressFamily != AddressFamily.InterNetwork)
                    {
                        continue;
                    }
                    byte[] bytes = item.Address.GetAddressBytes();
                    if (bytes[0] == 169 && bytes[1] == 254)
                    {
                        continue;
                    }
                    source = item.Address;
                    break;
                }
                IPv4InterfaceProperties v4 = adapter.GetIPProperties().GetIPv4Properties();
                if (v4 != null)
                {
                    index = v4.Index;
                }
            }
            catch
            {
                return false;
            }
            if (source == null || index < 0)
            {
                return false;
            }

            string[] targets = { "223.5.5.5", "119.29.29.29" };
            foreach (string target in targets)
            {
                Socket socket = null;
                try
                {
                    socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
                    socket.SetSocketOption(SocketOptionLevel.IP, (SocketOptionName)31, IPAddress.HostToNetworkOrder(index));
                    socket.Bind(new IPEndPoint(source, 0));
                    IAsyncResult pending = socket.BeginConnect(IPAddress.Parse(target), 443, null, null);
                    if (pending.AsyncWaitHandle.WaitOne(timeoutMs, false))
                    {
                        socket.EndConnect(pending);
                        return true;
                    }
                }
                catch
                {
                }
                finally
                {
                    if (socket != null)
                    {
                        socket.Close();
                    }
                }
            }
            return false;
        }

        private static void RequestConnectionToBssid(IntPtr handle, Guid id, string profile, byte[] mac)
        {
            if (mac == null || mac.Length != 6)
            {
                throw new ArgumentException("热点地址无效。");
            }

            int size = Marshal.SizeOf(typeof(BssidList));
            IntPtr buffer = Marshal.AllocHGlobal(size);
            try
            {
                BssidList target = new BssidList
                {
                    ObjectType = 0x80,
                    Revision = 1,
                    Size = (ushort)size,
                    Count = 1,
                    Total = 1,
                    Mac = mac
                };
                Marshal.StructureToPtr(target, buffer, false);
                ConnectionParameters parameters = new ConnectionParameters
                {
                    Mode = 0,
                    Profile = profile,
                    Ssid = IntPtr.Zero,
                    BssidList = buffer,
                    BssType = 1,
                    Flags = 0
                };
                Check(WlanConnect(handle, ref id, ref parameters, IntPtr.Zero));
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }

        private static byte[] ParseMac(string bssid)
        {
            if (String.IsNullOrEmpty(bssid))
            {
                return null;
            }
            string[] parts = bssid.Split(':');
            if (parts.Length != 6)
            {
                return null;
            }
            byte[] bytes = new byte[6];
            for (int i = 0; i < parts.Length; i++)
            {
                byte value;
                if (!Byte.TryParse(parts[i], System.Globalization.NumberStyles.HexNumber,
                    System.Globalization.CultureInfo.InvariantCulture, out value))
                {
                    return null;
                }
                bytes[i] = value;
            }
            return bytes;
        }

        private static string FormatMac(byte[] bytes)
        {
            if (bytes == null || bytes.Length < 6)
            {
                return null;
            }
            StringBuilder text = new StringBuilder(17);
            for (int i = 0; i < 6; i++)
            {
                if (i > 0)
                {
                    text.Append(':');
                }
                text.Append(bytes[i].ToString("X2"));
            }
            return text.ToString();
        }

        private static string DecodeSsid(Dot11Ssid ssid)
        {
            if (ssid.Bytes == null || ssid.Length == 0 || ssid.Length > 32)
            {
                return null;
            }
            try
            {
                return Encoding.UTF8.GetString(ssid.Bytes, 0, (int)ssid.Length);
            }
            catch
            {
                return Encoding.Default.GetString(ssid.Bytes, 0, (int)ssid.Length);
            }
        }

        private static string GetBand(int frequency)
        {
            if (frequency >= 2400000 && frequency <= 2500000) return "2.4 GHz";
            if (frequency >= 4900000 && frequency < 5925000) return "5 GHz";
            if (frequency >= 5925000 && frequency <= 7125000) return "6 GHz";
            return frequency > 0 ? (frequency / 1000) + " MHz" : "未知";
        }

        private static string GetStandard(int phy, int frequency)
        {
            switch (phy)
            {
                case 11: return "Wi-Fi 7";
                case 10: return frequency >= 5925000 ? "Wi-Fi 6E" : "Wi-Fi 6";
                case 8: return "Wi-Fi 5";
                case 7: return "Wi-Fi 4";
                case 6: return "802.11g";
                case 5: return "802.11b";
                case 4: return "802.11a";
                default: return "未知";
            }
        }

        private static int GetGenRank(int phy)
        {
            switch (phy)
            {
                case 11: return 7;
                case 10: return 6;
                case 8: return 5;
                case 7: return 4;
                default: return 0;
            }
        }

        // ---------------------------------------------------------------- 热点记忆

        private static string ApKeyPath(Guid id, string ssid)
        {
            return ApStateRoot + "\\" + id.ToString("N") + "\\" + EscapeSsid(ssid);
        }

        private static string EscapeSsid(string ssid)
        {
            if (String.IsNullOrEmpty(ssid))
            {
                return "EMPTY";
            }
            StringBuilder text = new StringBuilder(ssid.Length * 4);
            foreach (char character in ssid)
            {
                text.Append(((int)character).ToString("X4"));
            }
            return text.ToString();
        }

        private static bool IsApBad(Guid id, string ssid, string bssid)
        {
            try
            {
                using (RegistryKey key = Registry.CurrentUser.OpenSubKey(ApKeyPath(id, ssid), false))
                {
                    if (key == null)
                    {
                        return false;
                    }
                    object stored = key.GetValue(bssid, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
                    if (!(stored is long))
                    {
                        return false;
                    }
                    long ticks = (long)stored;
                    if (ticks > DateTime.UtcNow.Ticks)
                    {
                        return true;
                    }
                    key.DeleteValue(bssid, false);
                }
            }
            catch
            {
            }
            return false;
        }

        private static void MarkApBad(Guid id, string ssid, string bssid)
        {
            try
            {
                using (RegistryKey key = Registry.CurrentUser.CreateSubKey(ApKeyPath(id, ssid)))
                {
                    if (key != null)
                    {
                        key.SetValue(bssid, DateTime.UtcNow.Add(ApBadDuration).Ticks, RegistryValueKind.QWord);
                    }
                }
            }
            catch
            {
            }
        }

        private static void MarkApGood(Guid id, string ssid, string bssid)
        {
            try
            {
                using (RegistryKey key = Registry.CurrentUser.CreateSubKey(ApKeyPath(id, ssid)))
                {
                    if (key != null)
                    {
                        key.SetValue("GoodBssid", bssid, RegistryValueKind.String);
                        key.DeleteValue(bssid, false);
                    }
                }
            }
            catch
            {
            }
        }

        private static string GetGoodAp(Guid id, string ssid)
        {
            try
            {
                using (RegistryKey key = Registry.CurrentUser.OpenSubKey(ApKeyPath(id, ssid), false))
                {
                    return key == null ? null : key.GetValue("GoodBssid", null,
                        RegistryValueOptions.DoNotExpandEnvironmentNames) as string;
                }
            }
            catch
            {
                return null;
            }
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct Dot11Ssid
        {
            public uint Length;
            [MarshalAs(UnmanagedType.ByValArray, SizeConst = 32)]
            public byte[] Bytes;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct BssEntry
        {
            public Dot11Ssid Ssid;
            public uint PhyId;
            [MarshalAs(UnmanagedType.ByValArray, SizeConst = 6)]
            public byte[] Mac;
            public int Type;
            public int Phy;
            public int Rssi;
            public uint Signal;
            public byte InRegDomain;
            public ushort BeaconPeriod;
            public ulong Timestamp;
            public ulong HostTimestamp;
            public ushort Capabilities;
            public int Frequency;
            public uint RateLength;
            [MarshalAs(UnmanagedType.ByValArray, SizeConst = 126)]
            public ushort[] RateSet;
            public int IeOffset;
            public int IeSize;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct BssidList
        {
            public byte ObjectType;
            public byte Revision;
            public ushort Size;
            public uint Count;
            public uint Total;
            [MarshalAs(UnmanagedType.ByValArray, SizeConst = 6)]
            public byte[] Mac;
        }

        [DllImport("wlanapi.dll")]
        private static extern uint WlanGetNetworkBssList(IntPtr handle, ref Guid adapter, IntPtr ssid,
            int bssType, bool securityEnabled, IntPtr reserved, out IntPtr list);
    }
}
