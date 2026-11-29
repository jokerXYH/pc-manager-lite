using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Diagnostics.Eventing.Reader;
using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Xml;

namespace PcManagerLite
{
    internal sealed class SavedWifi
    {
        public Guid InterfaceId;
        public string Adapter;
        public string Name;

        public override string ToString()
        {
            return Name + "  ·  " + Adapter;
        }
    }

    internal static class WifiRepair
    {
        private const string WlanLog = "Microsoft-Windows-WLAN-AutoConfig/Operational";
        private const int ConnectedState = 1;
        private const int ListHeaderSize = 8;

        public static List<SavedWifi> ListProfiles()
        {
            List<SavedWifi> profiles = new List<SavedWifi>();
            IntPtr handle = Open();
            try
            {
                foreach (InterfaceInfo adapter in GetInterfaces(handle))
                {
                    Guid id = adapter.Id;
                    NetworkInterface network = FindAdapter(id);
                    string name = network == null ? adapter.Description : network.Name;
                    IntPtr list;
                    Check(WlanGetProfileList(handle, ref id, IntPtr.Zero, out list));
                    try
                    {
                        int count = Marshal.ReadInt32(list);
                        int itemSize = Marshal.SizeOf(typeof(ProfileInfo));
                        for (int i = 0; i < count; i++)
                        {
                            ProfileInfo profile = (ProfileInfo)Marshal.PtrToStructure(
                                IntPtr.Add(list, ListHeaderSize + i * itemSize), typeof(ProfileInfo));
                            profiles.Add(new SavedWifi { InterfaceId = id, Adapter = name, Name = profile.Name });
                        }
                    }
                    finally
                    {
                        WlanFreeMemory(list);
                    }
                }
            }
            finally
            {
                WlanCloseHandle(handle, IntPtr.Zero);
            }
            return profiles;
        }

        public static string Describe(SavedWifi profile)
        {
            List<WifiEvent> history = ReadEvents(profile.InterfaceId, 2400, DateTime.Now.AddDays(-14));
            int connected = 0;
            int failed = 0;
            int disconnected = 0;
            int driver = 0;
            StringBuilder recent = new StringBuilder();
            int shown = 0;
            foreach (WifiEvent item in history)
            {
                if (item.Profile != profile.Name)
                {
                    continue;
                }
                if (item.Id == 8001)
                {
                    connected++;
                    continue;
                }
                if (item.Id == 8002)
                {
                    failed++;
                }
                else
                {
                    disconnected++;
                    if (item.ReasonCode == "0")
                    {
                        driver++;
                    }
                }
                if (shown++ < 5)
                {
                    recent.AppendLine(String.Format("{0:MM-dd HH:mm:ss}  {1}", item.Time,
                        item.Reason.Length > 0 ? item.Reason : item.Id == 8002 ? "连接失败" : "连接断开"));
                }
            }
            if (connected + failed + disconnected == 0)
            {
                return "最近 14 天的可读事件中没有此 Wi-Fi 的连接记录。";
            }
            return String.Format("最近 14 天的可读事件：成功 {0} 次，连接失败 {1} 次，断开 {2} 次（驱动报告 {3} 次）。\r\n",
                connected, failed, disconnected, driver) + recent.ToString();
        }

        public static string Repair(SavedWifi profile, Action<string> progress)
        {
            bool driverDisconnected;
            string result = RepairOnce(profile, progress, out driverDisconnected);
            if (!driverDisconnected)
            {
                return result;
            }
            progress("Windows 记录到驱动断开，正在尝试重连一次…");
            return RepairOnce(profile, progress, out driverDisconnected);
        }

        private static string RepairOnce(SavedWifi profile, Action<string> progress, out bool driverDisconnected)
        {
            driverDisconnected = false;
            DateTime started = DateTime.Now;
            IntPtr handle = Open();
            try
            {
                if (!IsConnected(handle, profile))
                {
                    progress("正在用 Windows 已保存的配置连接…");
                    Guid id = profile.InterfaceId;
                    ConnectionParameters parameters = new ConnectionParameters { Profile = profile.Name, BssType = 3 };
                    DateTime requested = DateTime.Now;
                    Check(WlanConnect(handle, ref id, ref parameters, IntPtr.Zero));
                    Stopwatch timer = Stopwatch.StartNew();
                    while (timer.ElapsedMilliseconds < 20000 && !IsConnected(handle, profile))
                    {
                        WifiEvent recent = ReadEvents(id, 24, requested).Find(
                            delegate(WifiEvent item) { return item.Profile == profile.Name; });
                        if (recent != null && recent.Id == 8002)
                        {
                            return "Windows 未能连上此 Wi-Fi。" +
                                (recent.Reason.Length == 0 ? "请检查路由器和保存的配置。" : "\r\n" + recent.Reason);
                        }
                        Thread.Sleep(500);
                    }
                    if (!IsConnected(handle, profile))
                    {
                        WifiEvent last = LatestForProfile(profile, requested);
                        if (last != null && last.Id == 8003)
                        {
                            return LostConnection(last, out driverDisconnected);
                        }
                        return "未能确认已连上此 Wi-Fi。请检查网络是否在附近，或在 Windows 设置里重新连接。";
                    }
                }

                progress("Wi-Fi 已连接，正在检查此网卡的 IP 和网关…");
                bool ready = WaitForAddress(handle, profile, 7);
                if (!ready && !IsConnected(handle, profile))
                {
                    return LostConnection(LatestForProfile(profile, started), out driverDisconnected);
                }
                NetworkInterface adapter = FindAdapter(profile.InterfaceId);
                if (!ready && adapter != null)
                {
                    IPv4InterfaceProperties ipv4 = adapter.GetIPProperties().GetIPv4Properties();
                    if (ipv4 != null && ipv4.IsDhcpEnabled && CanRenew(adapter.Name))
                    {
                        progress("尚未取得可用地址，正在为此 Wi-Fi 网卡续租 DHCP…");
                        ProcessRunner.Run(Path.Combine(Environment.SystemDirectory, "ipconfig.exe"),
                            "/renew \"" + adapter.Name + "\"", 12000);
                        ready = WaitForAddress(handle, profile, 5);
                    }
                }
                if (!ready)
                {
                    return !IsConnected(handle, profile)
                        ? LostConnection(LatestForProfile(profile, started), out driverDisconnected) :
                        "Wi-Fi 已连接，但此网卡仍缺少可用 IP 或默认网关。请检查路由器的 DHCP 或此网卡的静态地址。";
                }

                progress("已取得 IP 和网关，观察连接是否立即断开…");
                Stopwatch stability = Stopwatch.StartNew();
                while (stability.ElapsedMilliseconds < 3500)
                {
                    if (!IsConnected(handle, profile))
                    {
                        return LostConnection(LatestForProfile(profile, started), out driverDisconnected);
                    }
                    Thread.Sleep(500);
                }
                return HasAddress(FindAdapter(profile.InterfaceId))
                    ? "Wi-Fi 已连接，取得 IP 和默认网关，短时复查通过。若网页仍无法打开，请运行网络检测。"
                    : "Wi-Fi 已连接，但复查时 IP 或默认网关丢失。请检查路由器的 DHCP。";
            }
            finally
            {
                WlanCloseHandle(handle, IntPtr.Zero);
            }
        }

        private static WifiEvent LatestForProfile(SavedWifi profile, DateTime since)
        {
            return ReadEvents(profile.InterfaceId, 24, since).Find(
                delegate(WifiEvent item) { return item.Profile == profile.Name; });
        }

        private static string LostConnection(WifiEvent last, out bool driverDisconnected)
        {
            driverDisconnected = last != null && last.Id == 8003 && last.ReasonCode == "0";
            return "Wi-Fi 连接后再次断开。" + (last != null && last.Id == 8003 && last.Reason.Length > 0
                ? "\r\nWindows 记录：" + last.Reason : String.Empty);
        }

        private static bool WaitForAddress(IntPtr handle, SavedWifi profile, int seconds)
        {
            Stopwatch timer = Stopwatch.StartNew();
            do
            {
                if (!IsConnected(handle, profile))
                {
                    return false;
                }
                if (HasAddress(FindAdapter(profile.InterfaceId)))
                {
                    return true;
                }
                Thread.Sleep(500);
            }
            while (timer.Elapsed.TotalSeconds < seconds);
            return false;
        }

        internal static bool CanRenew(string adapter)
        {
            if (String.IsNullOrWhiteSpace(adapter) || adapter[0] == '/' || adapter[0] == '-' ||
                adapter.IndexOfAny(new char[] { '"', '*', '?', '\\', '\r', '\n', '\0' }) >= 0)
            {
                return false;
            }
            return true;
        }

        private static bool HasAddress(NetworkInterface adapter)
        {
            if (adapter == null || adapter.OperationalStatus != OperationalStatus.Up)
            {
                return false;
            }
            IPInterfaceProperties properties = adapter.GetIPProperties();
            foreach (UnicastIPAddressInformation address in properties.UnicastAddresses)
            {
                IPAddress ip = address.Address;
                bool ipv4 = ip.AddressFamily == AddressFamily.InterNetwork;
                byte[] bytes = ip.GetAddressBytes();
                if (IPAddress.IsLoopback(ip) || ip.Equals(IPAddress.Any) || ip.Equals(IPAddress.IPv6Any) ||
                    ip.IsIPv6LinkLocal || (ipv4 && bytes[0] == 169 && bytes[1] == 254))
                {
                    continue;
                }
                foreach (GatewayIPAddressInformation gateway in properties.GatewayAddresses)
                {
                    if (gateway.Address.AddressFamily == ip.AddressFamily &&
                        !gateway.Address.Equals(IPAddress.Any) && !gateway.Address.Equals(IPAddress.IPv6Any))
                    {
                        return true;
                    }
                }
            }
            return false;
        }

        private static NetworkInterface FindAdapter(Guid id)
        {
            foreach (NetworkInterface adapter in NetworkInterface.GetAllNetworkInterfaces())
            {
                Guid adapterId;
                if (Guid.TryParse(adapter.Id, out adapterId) && adapterId == id)
                {
                    return adapter;
                }
            }
            return null;
        }

        private static bool IsConnected(IntPtr handle, SavedWifi profile)
        {
            foreach (InterfaceInfo adapter in GetInterfaces(handle))
            {
                if (adapter.Id != profile.InterfaceId || adapter.State != ConnectedState)
                {
                    continue;
                }
                List<WifiEvent> recent = ReadEvents(adapter.Id, 48, DateTime.MinValue);
                WifiEvent last = recent.Find(delegate(WifiEvent item) { return item.Id != 8002; });
                return last != null && last.Id == 8001 && last.Profile == profile.Name;
            }
            return false;
        }

        private static List<WifiEvent> ReadEvents(Guid adapter, int limit, DateTime since)
        {
            List<WifiEvent> found = new List<WifiEvent>();
            EventLogQuery query = new EventLogQuery(WlanLog, PathType.LogName,
                "*[System[EventID=8001 or EventID=8002 or EventID=8003]]");
            query.ReverseDirection = true;
            using (EventLogReader reader = new EventLogReader(query))
            {
                for (int i = 0; i < limit; i++)
                {
                    using (EventRecord record = reader.ReadEvent())
                    {
                        if (record == null || !record.TimeCreated.HasValue || record.TimeCreated.Value < since)
                        {
                            break;
                        }
                        XmlDocument xml = new XmlDocument { XmlResolver = null };
                        xml.LoadXml(record.ToXml());
                        XmlNamespaceManager ns = new XmlNamespaceManager(xml.NameTable);
                        ns.AddNamespace("e", "http://schemas.microsoft.com/win/2004/08/events/event");
                        Guid id;
                        if (!Guid.TryParse(Field(xml, ns, "InterfaceGuid"), out id) || id != adapter)
                        {
                            continue;
                        }
                        found.Add(new WifiEvent
                        {
                            Id = record.Id,
                            Time = record.TimeCreated.Value,
                            Profile = Field(xml, ns, "ProfileName"),
                            Reason = Field(xml, ns, record.Id == 8002 ? "FailureReason" : "Reason"),
                            ReasonCode = Field(xml, ns, "ReasonCode")
                        });
                    }
                }
            }
            return found;
        }

        private static string Field(XmlDocument xml, XmlNamespaceManager ns, string name)
        {
            XmlNode node = xml.SelectSingleNode("/e:Event/e:EventData/e:Data[@Name='" + name + "']", ns);
            return node == null ? String.Empty : node.InnerText;
        }

        private sealed class WifiEvent
        {
            public int Id;
            public DateTime Time;
            public string Profile;
            public string Reason;
            public string ReasonCode;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct InterfaceInfo
        {
            public Guid Id;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)]
            public string Description;
            public int State;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct ProfileInfo
        {
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)]
            public string Name;
            public uint Flags;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct ConnectionParameters
        {
            public int Mode;
            public string Profile;
            public IntPtr Ssid;
            public IntPtr BssidList;
            public int BssType;
            public uint Flags;
        }

        private static IntPtr Open()
        {
            int version;
            IntPtr handle;
            Check(WlanOpenHandle(2, IntPtr.Zero, out version, out handle));
            return handle;
        }

        private static List<InterfaceInfo> GetInterfaces(IntPtr handle)
        {
            IntPtr list;
            Check(WlanEnumInterfaces(handle, IntPtr.Zero, out list));
            try
            {
                List<InterfaceInfo> adapters = new List<InterfaceInfo>();
                int count = Marshal.ReadInt32(list);
                int itemSize = Marshal.SizeOf(typeof(InterfaceInfo));
                for (int i = 0; i < count; i++)
                {
                    adapters.Add((InterfaceInfo)Marshal.PtrToStructure(
                        IntPtr.Add(list, ListHeaderSize + i * itemSize), typeof(InterfaceInfo)));
                }
                return adapters;
            }
            finally
            {
                WlanFreeMemory(list);
            }
        }

        private static void Check(uint error)
        {
            if (error != 0)
            {
                throw new Win32Exception(unchecked((int)error));
            }
        }

        [DllImport("wlanapi.dll")]
        private static extern uint WlanOpenHandle(int version, IntPtr reserved, out int negotiated, out IntPtr handle);

        [DllImport("wlanapi.dll")]
        private static extern uint WlanCloseHandle(IntPtr handle, IntPtr reserved);

        [DllImport("wlanapi.dll")]
        private static extern uint WlanEnumInterfaces(IntPtr handle, IntPtr reserved, out IntPtr list);

        [DllImport("wlanapi.dll")]
        private static extern uint WlanGetProfileList(IntPtr handle, ref Guid adapter, IntPtr reserved, out IntPtr list);

        [DllImport("wlanapi.dll", ExactSpelling = true)]
        private static extern uint WlanConnect(IntPtr handle, ref Guid adapter, ref ConnectionParameters parameters,
            IntPtr reserved);

        [DllImport("wlanapi.dll")]
        private static extern void WlanFreeMemory(IntPtr buffer);
    }
}
