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

    internal sealed class WifiRepairReport
    {
        public string Title;
        public string Link = "尚未确认";
        public string Address = "等待无线连接";
        public string Internet = "等待 IP 和网关";
        public string Action;
        public string Details;
        public string Recovery;
        public bool KeepConnection;
        public bool InternetVerified;
    }

    internal static class WifiRepair
    {
        private const string WlanLog = "Microsoft-Windows-WLAN-AutoConfig/Operational";
        private const int ConnectedState = 1;
        private const int ListHeaderSize = 8;
        private const string NetworkUnavailable = "163851";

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

        public static WifiRepairReport Repair(SavedWifi profile, Action<string> progress)
        {
            WifiRepairReport report = new WifiRepairReport();
            IntPtr handle = Open();
            try
            {
                string previous = CurrentProfile(handle, profile.InterfaceId);
                bool switchRequested = false;
                try
                {
                    RunRepair(handle, profile, progress, report, ref switchRequested);
                }
                catch (Exception ex)
                {
                    report.KeepConnection = false;
                    report.InternetVerified = false;
                    report.Title = "检测未完成";
                    report.Action = ex.Message;
                }
                finally
                {
                    if (!report.KeepConnection && switchRequested &&
                        !String.IsNullOrWhiteSpace(previous) && previous != profile.Name)
                    {
                        progress("正在恢复修复前的 Wi-Fi…");
                        report.Recovery = RestorePrevious(handle, profile, previous);
                    }
                }
                return report;
            }
            finally
            {
                WlanCloseHandle(handle, IntPtr.Zero);
            }
        }

        private static void RunRepair(IntPtr handle, SavedWifi profile, Action<string> progress,
            WifiRepairReport report, ref bool switchRequested)
        {
            DateTime started = DateTime.Now;
            bool retried = false;
            if (!IsConnected(handle, profile))
            {
                progress("正在连接所选 Wi-Fi · 1/3");
                WifiEvent failure = ConnectAndWait(handle, profile, ref switchRequested);
                if (CanRetryConnection(failure))
                {
                    retried = true;
                    progress("Windows 暂未连上目标，正在重试一次…");
                    Thread.Sleep(2200);
                    failure = ConnectAndWait(handle, profile, ref switchRequested);
                }
                if (!IsConnected(handle, profile))
                {
                    report.Link = failure != null && failure.Reason.Length > 0 ? failure.Reason : "等待连接超时";
                    report.Title = failure != null && failure.ReasonCode == NetworkUnavailable
                        ? "当前找不到这个 Wi-Fi" : "没有连上这个 Wi-Fi";
                    report.Action = failure != null && failure.ReasonCode == NetworkUnavailable
                        ? "把电脑靠近路由器，再用手机确认它是否能搜索到同名 Wi-Fi。"
                        : "根据上面的 Windows 原因检查无线信号、路由器和已保存的连接配置。";
                    return;
                }
            }

            report.Link = "已连上所选 Wi-Fi";
            LeaseStatus lease = AcquireAddress(handle, profile, progress, report);
            if (!lease.HasRoute && !retried)
            {
                lease = RetryAfterAddressFailure(handle, profile, lease, started, progress, report, ref switchRequested);
            }
            if (!IsConnected(handle, profile))
            {
                ReportLinkDrop(handle, profile, report, started);
                return;
            }
            if (!lease.HasRoute)
            {
                report.Title = lease.Dhcp && String.IsNullOrEmpty(lease.ValidAddress)
                    ? "未取得 DHCP 地址" : "IP 或网关未就绪";
                report.Address = !String.IsNullOrEmpty(lease.ValidAddress) ? lease.ValidAddress + " · 缺少默认网关" :
                    String.IsNullOrEmpty(lease.AutomaticAddress) ? "无可用 IP / 默认网关" :
                    lease.AutomaticAddress + " · Windows 临时地址";
                report.Action = lease.Dhcp
                    ? "同一 Wi-Fi 有多台设备缺地址时，请让管理员查 DHCP 地址池余量，以及出问题的接入点到 DHCP 的桥接或中继。"
                    : "此网卡使用手动 IP 配置。请让网络管理员核对 IP、子网掩码和默认网关。";
                return;
            }

            report.Address = lease.ValidAddress + " · 网关 " + lease.Gateway;
            if (lease.DhcpServer != null)
            {
                AppendDetail(report, "DHCP 服务器 " + lease.DhcpServer + "。");
            }
            progress("正在验证这张 Wi-Fi 的 HTTPS 访问 · 3/3");
            CheckInternet(lease, report);
            if (!IsConnected(handle, profile))
            {
                ReportLinkDrop(handle, profile, report, started);
                return;
            }
            if (report.KeepConnection)
            {
                if (report.InternetVerified)
                {
                    progress("HTTPS 已通过，正在观察短时掉线…");
                }
                Stopwatch observe = Stopwatch.StartNew();
                do
                {
                    if (!IsConnected(handle, profile))
                    {
                        ReportLinkDrop(handle, profile, report, started);
                        return;
                    }
                    if (!ReadLease(profile.InterfaceId).HasRoute)
                    {
                        report.KeepConnection = false;
                        report.InternetVerified = false;
                        report.Title = "复查时丢失 IP 或网关";
                        report.Address = "地址或默认网关已失效";
                        report.Internet = "连接状态已变化";
                        report.Action = "请检查路由器的 DHCP 和无线连接稳定性。";
                        return;
                    }
                    if (!report.InternetVerified || observe.Elapsed.TotalSeconds >= 8)
                    {
                        break;
                    }
                    Thread.Sleep(600);
                }
                while (true);
            }
        }

        private static LeaseStatus AcquireAddress(IntPtr handle, SavedWifi profile, Action<string> progress,
            WifiRepairReport report)
        {
            progress("正在等待 IP 和默认网关 · 2/3");
            LeaseStatus lease = WaitForAddress(handle, profile, 10);
            if (lease.HasRoute || !IsConnected(handle, profile))
            {
                return lease;
            }
            lease = ReadLease(profile.InterfaceId);
            if (lease.HasRoute || !lease.Dhcp || !CanRenew(lease.Adapter))
            {
                return lease;
            }
            progress("尚无可用地址，正在为这张 Wi-Fi 网卡续租 DHCP…");
            ProcessRunResult renew = ProcessRunner.Run(Path.Combine(Environment.SystemDirectory, "ipconfig.exe"),
                "/renew \"" + lease.Adapter + "\"", 16000);
            AppendDetail(report, renew.TimedOut ? "DHCP 续租超时。" :
                renew.ExitCode == 0 ? "已尝试 DHCP 续租。" : "DHCP 续租未完成，退出码 " + renew.ExitCode + "。");
            return WaitForAddress(handle, profile, 5);
        }

        private static LeaseStatus RetryAfterAddressFailure(IntPtr handle, SavedWifi profile, LeaseStatus lease,
            DateTime started, Action<string> progress, WifiRepairReport report, ref bool switchRequested)
        {
            Guid id = profile.InterfaceId;
            string current = CurrentProfile(handle, id);
            if (current == profile.Name)
            {
                lease = ReadLease(id);
                if (!NeedsFreshLease(lease) || !IsConnected(handle, profile))
                {
                    return lease;
                }
                progress("续租后仍无有效地址，正在重新连接这张 Wi-Fi…");
                uint error = WlanDisconnect(handle, ref id, IntPtr.Zero);
                if (error != 0)
                {
                    AppendDetail(report, "重新连接未开始，Windows 错误 " + error + "。");
                    return ReadLease(id);
                }
                Stopwatch detach = Stopwatch.StartNew();
                while (detach.ElapsedMilliseconds < 2400 && IsConnected(handle, profile))
                {
                    Thread.Sleep(200);
                }
                if (IsConnected(handle, profile))
                {
                    AppendDetail(report, "Windows 未完成断开，已停止重复连接。");
                    return ReadLease(id);
                }
            }
            else if (current != null || !CanRetryConnection(LatestForProfile(profile, started)))
            {
                return lease;
            }
            else
            {
                progress("申请地址时目标 Wi-Fi 断开，正在尝试恢复…");
            }

            Thread.Sleep(900);
            current = CurrentProfile(handle, id);
            if (current != null && current != profile.Name)
            {
                return lease;
            }
            if (current == null)
            {
                WifiEvent failure = ConnectAndWait(handle, profile, ref switchRequested);
                if (!IsConnected(handle, profile))
                {
                    AppendDetail(report, failure != null && failure.Reason.Length > 0
                        ? "重新连接失败：" + failure.Reason : "重新连接未完成。");
                    return lease;
                }
            }

            progress("已重新连接，正在等 Windows 获取新租约…");
            lease = WaitForAddress(handle, profile, 12);
            AppendDetail(report, lease.HasRoute ? "重新连接后已取得 IP 和网关。" :
                "重新连接后仍未取得可用地址或网关。");
            return lease;
        }

        private static bool NeedsFreshLease(LeaseStatus lease)
        {
            return lease.Dhcp && !lease.HasRoute && String.IsNullOrEmpty(lease.ValidAddress);
        }

        private static void AppendDetail(WifiRepairReport report, string message)
        {
            report.Details = String.IsNullOrEmpty(report.Details) ? message : report.Details + " " + message;
        }

        private static WifiEvent ConnectAndWait(IntPtr handle, SavedWifi profile, ref bool switchRequested)
        {
            DateTime requested = DateTime.Now;
            RequestConnection(handle, profile.InterfaceId, profile.Name);
            switchRequested = true;
            Stopwatch timer = Stopwatch.StartNew();
            WifiEvent recent = null;
            while (timer.Elapsed.TotalSeconds < 17)
            {
                if (IsConnected(handle, profile))
                {
                    return null;
                }
                recent = LatestForProfile(profile, requested);
                if (recent != null && recent.Id == 8002)
                {
                    return recent;
                }
                Thread.Sleep(400);
            }
            return recent;
        }

        private static bool CanRetryConnection(WifiEvent failure)
        {
            return failure != null &&
                ((failure.Id == 8002 && failure.ReasonCode == NetworkUnavailable) ||
                 (failure.Id == 8003 && failure.ReasonCode == "0"));
        }

        private static void RequestConnection(IntPtr handle, Guid id, string profile)
        {
            ConnectionParameters parameters = new ConnectionParameters { Profile = profile, BssType = 3 };
            Check(WlanConnect(handle, ref id, ref parameters, IntPtr.Zero));
        }

        private static string RestorePrevious(IntPtr handle, SavedWifi target, string previous)
        {
            try
            {
                string current = CurrentProfile(handle, target.InterfaceId);
                if (current != null && current != target.Name && current != previous)
                {
                    return "系统已切换到其他 Wi-Fi，当前连接已保留。";
                }
                if (current != previous)
                {
                    RequestConnection(handle, target.InterfaceId, previous);
                }
                Stopwatch timer = Stopwatch.StartNew();
                while (timer.Elapsed.TotalSeconds < 10)
                {
                    current = CurrentProfile(handle, target.InterfaceId);
                    if (current == previous && ReadLease(target.InterfaceId).HasRoute)
                    {
                        return "已切回原 Wi-Fi，并取得 IP 和网关。";
                    }
                    if (current != null && current != target.Name && current != previous)
                    {
                        return "系统已切换到其他 Wi-Fi，当前连接已保留。";
                    }
                    Thread.Sleep(400);
                }
                if (current == previous)
                {
                    return "已切回原 Wi-Fi，IP 或网关还未就绪。";
                }
            }
            catch (Exception ex)
            {
                return "切回原 Wi-Fi 失败：" + ex.Message;
            }
            return "未能确认切回原 Wi-Fi，请在 Windows Wi-Fi 列表中核对。";
        }

        private static WifiEvent LatestForProfile(SavedWifi profile, DateTime since)
        {
            return ReadEvents(profile.InterfaceId, 24, since).Find(
                delegate(WifiEvent item) { return item.Profile == profile.Name; });
        }

        private static void ReportLinkDrop(IntPtr handle, SavedWifi profile, WifiRepairReport report, DateTime started)
        {
            WifiEvent last = LatestForProfile(profile, started);
            report.KeepConnection = false;
            report.InternetVerified = false;
            report.Title = "目标 Wi-Fi 在检测过程中断开";
            report.Link = last != null && (last.Id == 8003 || last.Id == 8002) && last.Reason.Length > 0
                ? last.Reason : "目标连接已中断";
            report.Address = "连接已断开";
            report.Internet = "检测中断";
            report.Action = "请在路由器附近再试一次，并查看连接记录中的断开原因。";
            string current = CurrentProfile(handle, profile.InterfaceId);
            if (current != null && current != profile.Name)
            {
                report.Action = "Windows 已切到另一张 Wi-Fi。请重新选择并检测目标网络。";
            }
        }

        private static LeaseStatus WaitForAddress(IntPtr handle, SavedWifi profile, int seconds)
        {
            Stopwatch timer = Stopwatch.StartNew();
            LeaseStatus lease = new LeaseStatus();
            do
            {
                if (!IsConnected(handle, profile))
                {
                    return lease;
                }
                lease = ReadLease(profile.InterfaceId);
                if (lease.HasRoute)
                {
                    return lease;
                }
                Thread.Sleep(400);
            }
            while (timer.Elapsed.TotalSeconds < seconds);
            return lease;
        }

        internal static bool CanRenew(string adapter)
        {
            return !String.IsNullOrWhiteSpace(adapter) && adapter[0] != '/' && adapter[0] != '-' &&
                adapter.IndexOfAny(new char[] { '"', '*', '?', '\\', '\r', '\n', '\0' }) < 0;
        }

        private static LeaseStatus ReadLease(Guid id)
        {
            LeaseStatus lease = new LeaseStatus();
            NetworkInterface adapter = FindAdapter(id);
            if (adapter == null || adapter.OperationalStatus != OperationalStatus.Up)
            {
                return lease;
            }
            lease.Adapter = adapter.Name;
            IPInterfaceProperties properties = adapter.GetIPProperties();
            IPv4InterfaceProperties ipv4 = properties.GetIPv4Properties();
            lease.Dhcp = ipv4 != null && ipv4.IsDhcpEnabled;
            if (lease.Dhcp)
            {
                foreach (IPAddress server in properties.DhcpServerAddresses)
                {
                    if (server.AddressFamily == AddressFamily.InterNetwork &&
                        !server.Equals(IPAddress.Any) && !server.Equals(IPAddress.Broadcast))
                    {
                        lease.DhcpServer = server;
                        break;
                    }
                }
            }
            foreach (UnicastIPAddressInformation address in properties.UnicastAddresses)
            {
                IPAddress ip = address.Address;
                bool isV4 = ip.AddressFamily == AddressFamily.InterNetwork;
                byte[] bytes = ip.GetAddressBytes();
                if (isV4 && bytes[0] == 169 && bytes[1] == 254)
                {
                    lease.AutomaticAddress = ip.ToString();
                    continue;
                }
                if (IPAddress.IsLoopback(ip) || ip.Equals(IPAddress.Any) || ip.Equals(IPAddress.IPv6Any) ||
                    ip.IsIPv6LinkLocal || address.DuplicateAddressDetectionState == DuplicateAddressDetectionState.Tentative ||
                    address.DuplicateAddressDetectionState == DuplicateAddressDetectionState.Duplicate)
                {
                    continue;
                }
                if (lease.ValidAddress == null)
                {
                    lease.ValidAddress = ip.ToString();
                }
                foreach (GatewayIPAddressInformation gateway in properties.GatewayAddresses)
                {
                    if (gateway.Address.AddressFamily != ip.AddressFamily ||
                        gateway.Address.Equals(IPAddress.Any) || gateway.Address.Equals(IPAddress.IPv6Any))
                    {
                        continue;
                    }
                    if (isV4 || !lease.HasRoute)
                    {
                        lease.ValidAddress = ip.ToString();
                        lease.Gateway = gateway.Address.ToString();
                        lease.ProbeAddress = ip;
                    }
                    break;
                }
            }
            return lease;
        }

        private static void CheckInternet(LeaseStatus lease, WifiRepairReport report)
        {
            string curl = Path.Combine(Environment.SystemDirectory, "curl.exe");
            if (!File.Exists(curl))
            {
                report.KeepConnection = true;
                report.Title = "已获取 IP 和网关";
                report.Internet = "当前 Windows 缺少直连检测工具";
                report.Action = "可在浏览器验证，或返回网络修复页检查 HTTPS。";
                return;
            }

            string options = "--disable --noproxy \"*\" --silent --connect-timeout 3 --max-time 5 --interface \"" +
                lease.ProbeAddress + "\"" +
                (lease.ProbeAddress.AddressFamily == AddressFamily.InterNetwork ? " -4" : " -6");
            int dnsFailures = 0;
            foreach (string url in new string[] { "https://jokerx.top/", "https://www.microsoft.com/" })
            {
                ProcessRunResult run = ProcessRunner.Run(curl, options +
                    " --head --output NUL --write-out \"%{http_code}\" " + url, 6000);
                int status;
                if (run.ExitCode == 0 && Int32.TryParse(run.Output.ToString().Trim(), out status) &&
                    status >= 200 && status <= 599 && status != 511)
                {
                    report.KeepConnection = true;
                    report.InternetVerified = true;
                    report.Title = "Wi-Fi 已通过互联网检测";
                    report.Internet = "此 Wi-Fi 的 HTTPS 直连可用";
                    report.Action = "如果只有某个应用无法上网，可返回网络修复页检查 Windows 代理。";
                    return;
                }
                if (run.ExitCode == 6)
                {
                    dnsFailures++;
                }
            }

            ProcessRunResult portal = ProcessRunner.Run(curl, options +
                " --max-filesize 4096 --write-out \"\\n%{http_code}\" http://www.msftconnecttest.com/connecttest.txt", 6000);
            string response = portal.Output.ToString().TrimEnd();
            int split = response.LastIndexOf('\n');
            int httpStatus = 0;
            Int32.TryParse(response.Substring(split + 1).Trim(), out httpStatus);
            bool mayNeedLogin = portal.ExitCode == 0 &&
                ((httpStatus >= 300 && httpStatus < 400) || httpStatus == 511 ||
                 (httpStatus == 200 && split >= 0 &&
                  response.Substring(0, split).IndexOf("<html", StringComparison.OrdinalIgnoreCase) >= 0));
            if (mayNeedLogin)
            {
                report.KeepConnection = true;
                report.Title = "Wi-Fi 可能需要网页认证";
                report.Internet = "连通性检查被重定向或返回了网页";
                report.Action = "请打开 Windows 的网络登录提示，完成认证后再测。";
            }
            else
            {
                report.Title = dnsFailures == 2 ? "已取得 IP，但域名解析失败" : "已取得 IP，但 HTTPS 未通过";
                report.Internet = dnsFailures == 2 ? "两个检测站点的域名均未解析" : "两个检测站点均未建立 HTTPS";
                report.Action = "请确认同一 Wi-Fi 的其他设备是否能打开网页，再检查路由器的外网或 DNS。";
            }
        }

        private sealed class LeaseStatus
        {
            public string Adapter;
            public bool Dhcp;
            public string AutomaticAddress;
            public string ValidAddress;
            public string Gateway;
            public IPAddress ProbeAddress;
            public IPAddress DhcpServer;
            public bool HasRoute { get { return ProbeAddress != null; } }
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
            return CurrentProfile(handle, profile.InterfaceId) == profile.Name;
        }

        private static string CurrentProfile(IntPtr handle, Guid id)
        {
            foreach (InterfaceInfo adapter in GetInterfaces(handle))
            {
                if (adapter.Id != id || adapter.State != ConnectedState)
                {
                    continue;
                }
                List<WifiEvent> recent = ReadEvents(adapter.Id, 48, DateTime.MinValue);
                WifiEvent last = recent.Find(delegate(WifiEvent item) { return item.Id != 8002; });
                return last != null && last.Id == 8001 && !String.IsNullOrEmpty(last.Profile)
                    ? last.Profile : null;
            }
            return null;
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
        private static extern uint WlanDisconnect(IntPtr handle, ref Guid adapter, IntPtr reserved);

        [DllImport("wlanapi.dll")]
        private static extern void WlanFreeMemory(IntPtr buffer);
    }
}
