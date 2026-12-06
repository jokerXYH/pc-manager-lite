using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Diagnostics.Eventing.Reader;
using System.IO;
using System.Management;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;
using System.Xml;
using Microsoft.Win32;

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
        public bool SuggestCompatibilityFix;
        public string Recommended5GProfile;
    }

    internal sealed class WifiStabilityAnalysis
    {
        public string ProfileName;
        public int ConnectedCount;
        public int FailedCount;
        public int DisconnectedCount;
        public int DriverDisconnectCount;
        public int HandshakeTimeoutCount;
        public int RoamBurstCount;
        public int LimitedRecoveryCount;
        public int UnavailableCount;
        public string Recommended5GProfile;
        public readonly List<string> PhyTypes = new List<string>();
        public readonly List<string> Findings = new List<string>();
        public readonly List<string> RecentEvents = new List<string>();

        public bool HasMixedPhy
        {
            get { return PhyTypes.Count > 1; }
        }

        public bool HasCompatibilityRisk
        {
            get
            {
                return HasMixedPhy ||
                    HandshakeTimeoutCount > 0 ||
                    RoamBurstCount >= 2 ||
                    DriverDisconnectCount >= 2 ||
                    LimitedRecoveryCount > 0;
            }
        }
    }

    internal sealed class WifiAdapterTuningItem
    {
        public string RegistryKeyword;
        public string DisplayName;
        public string CurrentValue;
        public string CurrentDisplay;
        public string TargetValue;
        public string TargetDisplay;
        public string Reason;

        public bool NeedsChange
        {
            get
            {
                return !String.Equals(CurrentValue, TargetValue, StringComparison.OrdinalIgnoreCase);
            }
        }
    }

    internal sealed class WifiAdapterCompatibilityReport
    {
        public bool Found;
        public Guid InterfaceId;
        public string AdapterName;
        public string InterfaceDescription;
        public bool HasBackup;
        public string Error;
        public readonly List<WifiAdapterTuningItem> Items = new List<WifiAdapterTuningItem>();

        public int PendingCount
        {
            get
            {
                int count = 0;
                foreach (WifiAdapterTuningItem item in Items)
                {
                    if (item.NeedsChange)
                    {
                        count++;
                    }
                }
                return count;
            }
        }
    }

    internal sealed class WifiAdapterApplyResult
    {
        public bool Success;
        public bool Restored;
        public int ChangedCount;
        public bool AdapterRestarted;
        public bool Reconnected;
        public string Summary;
        public readonly List<string> Lines = new List<string>();
    }

    internal static partial class WifiRepair
    {
        private const string WlanLog = "Microsoft-Windows-WLAN-AutoConfig/Operational";
        private const string SystemLog = "System";
        private const int ConnectedState = 1;
        private const int ListHeaderSize = 8;
        private const string NetworkUnavailable = "163851";
        private const string KeyExchangeTimeoutDec = "294917";
        private const string KeyExchangeTimeoutHex = "0x48005";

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

        public static WifiStabilityAnalysis AnalyzeStability(SavedWifi profile)
        {
            WifiStabilityAnalysis analysis = new WifiStabilityAnalysis();
            if (profile == null)
            {
                return analysis;
            }
            analysis.ProfileName = profile.Name;
            DateTime since = DateTime.Now.AddDays(-14);
            List<WifiEvent> history = ReadStabilityEvents(profile.InterfaceId, 3000, since);
            DateTime? lastSecurityStop = null;
            foreach (WifiEvent item in history)
            {
                bool matches = String.Equals(item.Profile, profile.Name, StringComparison.Ordinal) ||
                    String.Equals(item.Ssid, profile.Name, StringComparison.Ordinal);
                if (!matches)
                {
                    continue;
                }
                if (item.Id == 8001)
                {
                    analysis.ConnectedCount++;
                    if (!String.IsNullOrWhiteSpace(item.PhyType) &&
                        !ContainsIgnoreCase(analysis.PhyTypes, item.PhyType))
                    {
                        analysis.PhyTypes.Add(item.PhyType);
                    }
                    continue;
                }
                if (item.Id == 11004)
                {
                    if (lastSecurityStop.HasValue)
                    {
                        double gap = Math.Abs((lastSecurityStop.Value - item.Time).TotalSeconds);
                        if (gap >= 1 && gap <= 20)
                        {
                            analysis.RoamBurstCount++;
                        }
                    }
                    lastSecurityStop = item.Time;
                    continue;
                }
                if (item.Id == 11006)
                {
                    if (IsHandshakeTimeout(item))
                    {
                        analysis.HandshakeTimeoutCount++;
                    }
                    if (analysis.RecentEvents.Count < 6)
                    {
                        analysis.RecentEvents.Add(String.Format("{0:MM-dd HH:mm:ss}  密钥握手失败：{1}",
                            item.Time, item.Reason.Length > 0 ? item.Reason : "动态密钥交换超时"));
                    }
                    continue;
                }
                if (item.Id == 8002)
                {
                    analysis.FailedCount++;
                    if (IsHandshakeTimeout(item))
                    {
                        analysis.HandshakeTimeoutCount++;
                    }
                    if (item.ReasonCode == NetworkUnavailable ||
                        item.Reason.IndexOf("不可用", StringComparison.Ordinal) >= 0 ||
                        item.Reason.IndexOf("无可见", StringComparison.Ordinal) >= 0)
                    {
                        analysis.UnavailableCount++;
                    }
                }
                else if (item.Id == 8003)
                {
                    analysis.DisconnectedCount++;
                    if (item.ReasonCode == "0" || item.Reason.IndexOf("驱动程序", StringComparison.Ordinal) >= 0)
                    {
                        analysis.DriverDisconnectCount++;
                    }
                }
                if (analysis.RecentEvents.Count < 6)
                {
                    analysis.RecentEvents.Add(String.Format("{0:MM-dd HH:mm:ss}  {1}", item.Time,
                        item.Reason.Length > 0 ? item.Reason : item.Id == 8002 ? "连接失败" : "连接断开"));
                }
            }

            analysis.LimitedRecoveryCount = CountLimitedConnectivityRecoveries(since);
            analysis.Recommended5GProfile = FindPreferred5GSibling(profile);

            if (analysis.HasMixedPhy)
            {
                analysis.Findings.Add("检测到同一 Wi-Fi 下存在多代际 AP 混布（" +
                    String.Join(" / ", analysis.PhyTypes.ToArray()) + "），容易触发乒乓漫游和短时断流。");
            }
            if (analysis.RoamBurstCount >= 2)
            {
                analysis.Findings.Add(String.Format("14 天内出现 {0} 次短间隔（≤20 秒）连续漫游/密钥重协商。",
                    analysis.RoamBurstCount));
            }
            if (analysis.HandshakeTimeoutCount > 0)
            {
                analysis.Findings.Add(String.Format("出现 {0} 次动态密钥交换超时（四次握手失败），常见于 WPA2/WPA3 混合模式或企业 AP 兼容冲突。",
                    analysis.HandshakeTimeoutCount));
            }
            if (analysis.LimitedRecoveryCount > 0)
            {
                analysis.Findings.Add(String.Format("系统日志记录到 {0} 次「受限连接自动恢复（Event 4003）」，说明曾出现连着 Wi-Fi 但断流并被自动踢断。",
                    analysis.LimitedRecoveryCount));
            }
            if (analysis.DriverDisconnectCount >= 2)
            {
                analysis.Findings.Add(String.Format("无线驱动主动断开 {0} 次，建议调低漫游主动性并关闭易冲突卸载项。",
                    analysis.DriverDisconnectCount));
            }
            if (analysis.UnavailableCount > 0)
            {
                analysis.Findings.Add(String.Format("出现 {0} 次接入点暂时不可用或不可见，网络侧可能存在过载或同频干扰。",
                    analysis.UnavailableCount));
            }
            if (!String.IsNullOrEmpty(analysis.Recommended5GProfile))
            {
                analysis.Findings.Add("检测到同名 5GHz 配置「" + analysis.Recommended5GProfile +
                    "」，多 AP 环境下通常比 2.4G/混频名称更稳定，建议设为首选。");
            }

            return analysis;
        }

        public static string Describe(SavedWifi profile)
        {
            WifiStabilityAnalysis analysis = AnalyzeStability(profile);
            WifiAdapterCompatibilityReport compat = InspectAdapterCompatibility(profile == null ? (Guid?)null : profile.InterfaceId);
            StringBuilder text = new StringBuilder();
            if (analysis.ConnectedCount + analysis.FailedCount + analysis.DisconnectedCount +
                analysis.HandshakeTimeoutCount + analysis.RoamBurstCount == 0)
            {
                text.AppendLine("最近 14 天的可读事件中没有此 Wi-Fi 的连接记录。");
            }
            else
            {
                text.AppendFormat("最近 14 天统计：成功 {0} 次，连接失败 {1} 次，断开 {2} 次（驱动断开 {3} 次）。\r\n",
                    analysis.ConnectedCount, analysis.FailedCount, analysis.DisconnectedCount, analysis.DriverDisconnectCount);
                if (analysis.PhyTypes.Count > 0)
                {
                    text.AppendLine("历史协商制式：" + String.Join(" / ", analysis.PhyTypes.ToArray()));
                }
            }

            if (analysis.Findings.Count > 0)
            {
                text.AppendLine();
                text.AppendLine("稳定性与适配诊断：");
                foreach (string finding in analysis.Findings)
                {
                    text.AppendLine("· " + finding);
                }
            }

            if (compat.Found)
            {
                text.AppendLine();
                text.AppendFormat("无线网卡（{0}）：", compat.InterfaceDescription ?? compat.AdapterName);
                if (compat.PendingCount > 0)
                {
                    text.AppendFormat("有 {0} 项多 AP / 握手兼容性参数可优化（点「无线兼容优化」一键应用，可随时还原）。\r\n",
                        compat.PendingCount);
                    foreach (WifiAdapterTuningItem item in compat.Items)
                    {
                        if (item.NeedsChange)
                        {
                            text.AppendFormat("· {0}：{1} → 建议 {2}\r\n",
                                item.DisplayName, item.CurrentDisplay, item.TargetDisplay);
                        }
                    }
                }
                else
                {
                    text.AppendLine("多 AP 与握手兼容性参数已优化。");
                }
            }

            if (analysis.RecentEvents.Count > 0)
            {
                text.AppendLine();
                text.AppendLine("近期异常记录：");
                foreach (string line in analysis.RecentEvents)
                {
                    text.AppendLine(line);
                }
            }
            return text.ToString().TrimEnd();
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
                    bool handshakeFail = IsHandshakeTimeout(failure);
                    report.Title = failure != null && failure.ReasonCode == NetworkUnavailable
                        ? "当前找不到这个 Wi-Fi"
                        : handshakeFail ? "Wi-Fi 密钥握手超时" : "没有连上这个 Wi-Fi";
                    report.Action = failure != null && failure.ReasonCode == NetworkUnavailable
                        ? "把电脑靠近路由器，再用手机确认它是否能搜索到同名 Wi-Fi。"
                        : handshakeFail
                            ? "多见于多 AP / WPA2-WPA3 混合模式或密钥卸载冲突。建议点击「无线兼容优化」后重试，必要时改连 5GHz 专用名称。"
                            : "根据上面的 Windows 原因检查无线信号、路由器和已保存的连接配置。";
                    AttachStabilityHints(profile, report, handshakeFail);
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
            AttachStabilityHints(profile, report, false);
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
                ((failure.Id == 8002 && (failure.ReasonCode == NetworkUnavailable || IsHandshakeTimeout(failure))) ||
                 (failure.Id == 8003 && failure.ReasonCode == "0"));
        }

        private static bool IsHandshakeTimeout(WifiEvent failure)
        {
            if (failure == null)
            {
                return false;
            }
            return String.Equals(failure.ReasonCode, KeyExchangeTimeoutDec, StringComparison.OrdinalIgnoreCase) ||
                String.Equals(failure.ReasonCode, KeyExchangeTimeoutHex, StringComparison.OrdinalIgnoreCase) ||
                (!String.IsNullOrEmpty(failure.Reason) &&
                 (failure.Reason.IndexOf("动态密钥交换", StringComparison.Ordinal) >= 0 ||
                  failure.Reason.IndexOf("4-way", StringComparison.OrdinalIgnoreCase) >= 0 ||
                  failure.Reason.IndexOf("key exchange", StringComparison.OrdinalIgnoreCase) >= 0));
        }

        private static void AttachStabilityHints(SavedWifi profile, WifiRepairReport report, bool forceSuggestCompat)
        {
            try
            {
                WifiStabilityAnalysis analysis = AnalyzeStability(profile);
                WifiAdapterCompatibilityReport compat = InspectAdapterCompatibility(profile.InterfaceId);
                report.Recommended5GProfile = analysis.Recommended5GProfile;
                if (forceSuggestCompat || (analysis.HasCompatibilityRisk && compat.Found && compat.PendingCount > 0))
                {
                    report.SuggestCompatibilityFix = compat.Found && compat.PendingCount > 0;
                }
                List<string> notes = new List<string>();
                if (analysis.HasMixedPhy)
                {
                    notes.Add("历史日志发现多代际 AP 混布（" + String.Join("/", analysis.PhyTypes.ToArray()) + "）");
                }
                if (analysis.HandshakeTimeoutCount > 0)
                {
                    notes.Add("14 天内发生 " + analysis.HandshakeTimeoutCount + " 次密钥握手超时");
                }
                if (analysis.RoamBurstCount >= 2)
                {
                    notes.Add("存在 " + analysis.RoamBurstCount + " 次高频漫游重协商");
                }
                if (analysis.LimitedRecoveryCount > 0)
                {
                    notes.Add("发生 " + analysis.LimitedRecoveryCount + " 次受限连接自动断网");
                }
                if (notes.Count > 0)
                {
                    AppendDetail(report, "稳定性排查：" + String.Join("，", notes.ToArray()) + "。");
                }
                if (compat.Found && compat.PendingCount > 0 && (forceSuggestCompat || analysis.HasCompatibilityRisk))
                {
                    AppendDetail(report, String.Format("本机无线网卡有 {0} 项兼容参数可优化，建议点击「无线兼容优化」。",
                        compat.PendingCount));
                }
                if (!String.IsNullOrEmpty(analysis.Recommended5GProfile) && analysis.HasCompatibilityRisk)
                {
                    AppendDetail(report, "建议优先连接同名 5GHz 配置「" + analysis.Recommended5GProfile + "」。");
                }
            }
            catch (Exception ex)
            {
                FileLogger.Write("附加无线稳定性排查提示失败: " + ex.Message);
            }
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
            AttachStabilityHints(profile, report, true);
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
                    if (!isV4 && lease.IPv6ProbeAddress == null)
                    {
                        lease.IPv6ProbeAddress = ip;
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

            string[] sites = { "https://jokerx.top/", "https://www.baidu.com/", "https://www.microsoft.com/" };
            string[] names = { "中转站", "百度", "微软" };
            IPAddress alternative = lease.ProbeAddress.AddressFamily == AddressFamily.InterNetwork
                ? lease.IPv6ProbeAddress : null;
            IPAddress[] addresses = { lease.ProbeAddress, alternative };
            List<string> failures = new List<string>();
            int dnsFailures = 0;
            int localFailures = 0;
            bool tlsError = false;
            bool needsLogin = false;
            Stopwatch budget = Stopwatch.StartNew();
            foreach (IPAddress address in addresses)
            {
                if (address == null)
                {
                    continue;
                }
                string family = address.AddressFamily == AddressFamily.InterNetwork ? "IPv4" : "IPv6";
                for (int i = 0; i < sites.Length && budget.Elapsed.TotalSeconds < 18; i++)
                {
                    ProcessRunResult run = RunBoundWebProbe(curl, address, sites[i], true);
                    int status;
                    Int32.TryParse(run.Output.ToString().Trim(), out status);
                    if (run.ExitCode == 0 && !run.TimedOut && status >= 200 && status <= 599 && status != 511)
                    {
                        report.KeepConnection = true;
                        report.InternetVerified = true;
                        report.Title = "Wi-Fi 已通过互联网检测";
                        report.Internet = family + " HTTPS 直连通过 · " + names[i];
                        report.Action = "如果只有某个应用无法上网，可返回网络修复页检查 Windows 代理。";
                        AddWebsiteFailures(report, failures);
                        return;
                    }
                    if (run.ExitCode == 6)
                    {
                        dnsFailures++;
                    }
                    if (!run.TimedOut && IsLocalProbeFailure(run.ExitCode))
                    {
                        localFailures++;
                    }
                    tlsError |= run.ExitCode == 35 || run.ExitCode == 51 || run.ExitCode == 60 || run.ExitCode == 77;
                    needsLogin |= run.ExitCode == 0 && !run.TimedOut && status == 511;
                    failures.Add(names[i] + " " + family + " " + DescribeProbeFailure(run, status));
                }
            }
            AddWebsiteFailures(report, failures);

            IPAddress primary = lease.ProbeAddress;
            string connectivityHost = primary.AddressFamily == AddressFamily.InterNetwork
                ? "www.msftconnecttest.com" : "ipv6.msftconnecttest.com";
            ProcessRunResult portal = RunBoundWebProbe(curl, primary, "http://" + connectivityHost + "/connecttest.txt", false);
            string response = portal.Output.ToString().TrimEnd();
            int split = response.LastIndexOf('\n');
            int httpStatus;
            Int32.TryParse(response.Substring(split + 1).Trim(), out httpStatus);
            string body = split >= 0 ? response.Substring(0, split).Trim() : String.Empty;
            bool httpPassed = portal.ExitCode == 0 && !portal.TimedOut && httpStatus == 200 &&
                body == "Microsoft Connect Test";
            bool redirected = portal.ExitCode == 0 && !portal.TimedOut &&
                ((httpStatus >= 300 && httpStatus < 400) || httpStatus == 511 ||
                 (httpStatus == 200 && body.IndexOf("<html", StringComparison.OrdinalIgnoreCase) >= 0));

            if (needsLogin || redirected)
            {
                report.KeepConnection = true;
                report.Title = "Wi-Fi 可能需要网页认证";
                report.Internet = "连通性检查被重定向或返回了登录页";
                report.Action = "请打开 Windows 的网络登录提示，完成认证后再测。";
                return;
            }
            if (httpPassed)
            {
                report.KeepConnection = true;
                report.Title = "HTTP 可达，HTTPS 未确认";
                report.Internet = "HTTP 检查通过 · HTTPS 检查未通过";
                report.Action = tlsError ? "请核对电脑日期和时间。单位代理或证书由网络管理员核对。" :
                    "请用浏览器打开平时使用的 HTTPS 网站。若浏览器能打开，可检查是否正在使用代理。";
                return;
            }
            if (localFailures == failures.Count)
            {
                report.KeepConnection = true;
                report.Title = "直连检测工具未能执行";
                report.Internet = "无法从此地址完成探测";
                report.Action = "请用浏览器核对是否可访问 HTTPS，保留当前网络供检查。";
                return;
            }

            bool dnsFailed = dnsFailures == failures.Count;
            string tunAdapter = FindActiveTunnelAdapter(lease.Adapter);
            if (!String.IsNullOrEmpty(tunAdapter) && PingGatewayOnce(lease.Gateway))
            {
                bool systemWebOk = ProbeUnboundHttps(curl);
                report.KeepConnection = true;
                report.InternetVerified = systemWebOk;
                report.Title = systemWebOk ? "Wi-Fi 已连接（当前由虚拟网卡接管流量）" : "Wi-Fi 与网关可达（检测到虚拟网卡接管路由）";
                report.Internet = systemWebOk
                    ? "网关可达 · 当前通过「" + tunAdapter + "」正常上网"
                    : "网关可达 · 「" + tunAdapter + "」接管了 DNS/路由，物理网卡直连探测超时";
                report.Action = "当前开启了代理/VPN 虚拟网卡（" + tunAdapter + "），会拦截或改写 DNS/默认路由导致直连探测超时。如需验证纯 Wi-Fi 直连，请先暂时关闭 TUN 模式再测。";
                return;
            }
            report.Title = dnsFailed ? "测试站点域名均未解析" :
                tlsError ? "HTTPS 未确认 · 有 TLS 或证书错误" : "HTTPS 直连未确认";
            report.Internet = dnsFailed ? "DNS 解析失败" : "检测站点未通过 HTTPS 验证";
            report.Action = dnsFailed ? "和同一 Wi-Fi 上能上网的电脑对比 DNS 服务器。" :
                tlsError ? "请核对电脑日期和时间。单位代理或证书由网络管理员核对。" :
                "请和同一 Wi-Fi 上能上网的电脑用浏览器打开同一个 HTTPS 网站，对比结果。";
        }

        private static string FindActiveTunnelAdapter(string physicalAdapterName)
        {
            try
            {
                foreach (NetworkInterface ni in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (ni.OperationalStatus != OperationalStatus.Up ||
                        ni.NetworkInterfaceType == NetworkInterfaceType.Loopback ||
                        String.Equals(ni.Name, physicalAdapterName, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }
                    string combined = ((ni.Name ?? String.Empty) + " " + (ni.Description ?? String.Empty)).ToLowerInvariant();
                    bool looksLikeTun = ni.NetworkInterfaceType == NetworkInterfaceType.Tunnel ||
                        combined.IndexOf("meta", StringComparison.Ordinal) >= 0 ||
                        combined.IndexOf("clash", StringComparison.Ordinal) >= 0 ||
                        combined.IndexOf("wintun", StringComparison.Ordinal) >= 0 ||
                        combined.IndexOf("tunnel", StringComparison.Ordinal) >= 0 ||
                        combined.IndexOf("wireguard", StringComparison.Ordinal) >= 0 ||
                        combined.IndexOf("sing-box", StringComparison.Ordinal) >= 0 ||
                        combined.IndexOf("mihomo", StringComparison.Ordinal) >= 0 ||
                        combined.IndexOf("tap-windows", StringComparison.Ordinal) >= 0;
                    if (!looksLikeTun)
                    {
                        IPInterfaceProperties props = ni.GetIPProperties();
                        foreach (UnicastIPAddressInformation addr in props.UnicastAddresses)
                        {
                            if (addr.Address.AddressFamily == AddressFamily.InterNetwork)
                            {
                                byte[] b = addr.Address.GetAddressBytes();
                                if (b.Length == 4 && b[0] == 198 && b[1] == 18)
                                {
                                    looksLikeTun = true;
                                    break;
                                }
                            }
                        }
                    }
                    if (looksLikeTun)
                    {
                        return String.IsNullOrEmpty(ni.Name) ? ni.Description : ni.Name;
                    }
                }
            }
            catch
            {
            }
            return null;
        }

        private static bool PingGatewayOnce(string gateway)
        {
            if (String.IsNullOrWhiteSpace(gateway))
            {
                return false;
            }
            try
            {
                using (Ping ping = new Ping())
                {
                    PingReply reply = ping.Send(gateway, 1200);
                    return reply != null && reply.Status == IPStatus.Success;
                }
            }
            catch
            {
                return false;
            }
        }

        private static bool ProbeUnboundHttps(string curl)
        {
            string[] sites = { "https://www.baidu.com/", "https://www.microsoft.com/" };
            foreach (string url in sites)
            {
                ProcessRunResult run = ProcessRunner.Run(curl,
                    "--disable --silent --connect-timeout 3 --max-time 5 --head --output NUL --write-out \"%{http_code}\" " + url,
                    6000);
                int status;
                Int32.TryParse(run.Output.ToString().Trim(), out status);
                if (run.ExitCode == 0 && !run.TimedOut && status >= 200 && status <= 599 && status != 511)
                {
                    return true;
                }
            }
            return false;
        }

        private static ProcessRunResult RunBoundWebProbe(string curl, IPAddress address, string url, bool headersOnly)
        {
            string options = "--disable --noproxy \"*\" --silent --connect-timeout 3 --max-time 5 --interface \"" +
                address + "\"" + (address.AddressFamily == AddressFamily.InterNetwork ? " -4 " : " -6 ");
            string request = headersOnly ? "--head --output NUL --write-out \"%{http_code}\" " :
                "--max-filesize 4096 --write-out \"\\n%{http_code}\" ";
            return ProcessRunner.Run(curl, options + request + url, 6000);
        }

        private static bool IsLocalProbeFailure(int exitCode)
        {
            return exitCode == -1 || exitCode == 1 || exitCode == 2 || exitCode == 4 || exitCode == 45;
        }

        private static string DescribeProbeFailure(ProcessRunResult run, int status)
        {
            if (run.TimedOut || run.ExitCode == 28)
            {
                return "超时";
            }
            switch (run.ExitCode)
            {
                case 0: return status == 511 ? "需认证" : "响应异常";
                case 6: return "DNS 解析失败";
                case 7: return "连接失败";
                case 35: return "TLS 握手失败";
                case 51:
                case 60:
                case 77: return "证书验证失败";
                case 45: return "网卡绑定失败";
                default: return "错误 " + run.ExitCode;
            }
        }

        private static void AddWebsiteFailures(WifiRepairReport report, List<string> failures)
        {
            if (failures.Count > 0)
            {
                AppendDetail(report, String.Join("；", failures.ToArray()) + "。");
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
            public IPAddress IPv6ProbeAddress;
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
                            Ssid = Field(xml, ns, "SSID"),
                            PhyType = Field(xml, ns, "PHYType"),
                            Reason = Field(xml, ns, record.Id == 8002 ? "FailureReason" : "Reason"),
                            ReasonCode = Field(xml, ns, "ReasonCode")
                        });
                    }
                }
            }
            return found;
        }

        private static List<WifiEvent> ReadStabilityEvents(Guid adapter, int limit, DateTime since)
        {
            List<WifiEvent> found = new List<WifiEvent>();
            try
            {
                EventLogQuery query = new EventLogQuery(WlanLog, PathType.LogName,
                    "*[System[EventID=8001 or EventID=8002 or EventID=8003 or EventID=11004 or EventID=11006]]");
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
                            string guidText = Field(xml, ns, "InterfaceGuid");
                            if (String.IsNullOrEmpty(guidText))
                            {
                                guidText = Field(xml, ns, "DeviceGuid");
                            }
                            Guid id;
                            if (!Guid.TryParse(guidText, out id) || id != adapter)
                            {
                                continue;
                            }
                            string reason;
                            if (record.Id == 8002)
                            {
                                reason = Field(xml, ns, "FailureReason");
                            }
                            else if (record.Id == 11006)
                            {
                                reason = Field(xml, ns, "ReasonText");
                            }
                            else if (record.Id == 11004)
                            {
                                reason = Field(xml, ns, "SecurityHint");
                            }
                            else
                            {
                                reason = Field(xml, ns, "Reason");
                            }
                            found.Add(new WifiEvent
                            {
                                Id = record.Id,
                                Time = record.TimeCreated.Value,
                                Profile = Field(xml, ns, "ProfileName"),
                                Ssid = Field(xml, ns, "SSID"),
                                PhyType = Field(xml, ns, "PHYType"),
                                Reason = reason,
                                ReasonCode = Field(xml, ns, "ReasonCode")
                            });
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                FileLogger.Write("读取无线稳定性事件失败: " + ex.Message);
            }
            return found;
        }

        private static int CountLimitedConnectivityRecoveries(DateTime since)
        {
            int count = 0;
            try
            {
                EventLogQuery query = new EventLogQuery(SystemLog, PathType.LogName,
                    "*[System[Provider[@Name='Microsoft-Windows-WLAN-AutoConfig'] and EventID=4003]]");
                query.ReverseDirection = true;
                using (EventLogReader reader = new EventLogReader(query))
                {
                    for (int i = 0; i < 100; i++)
                    {
                        using (EventRecord record = reader.ReadEvent())
                        {
                            if (record == null || !record.TimeCreated.HasValue || record.TimeCreated.Value < since)
                            {
                                break;
                            }
                            count++;
                        }
                    }
                }
            }
            catch
            {
            }
            return count;
        }

        private static string FindPreferred5GSibling(SavedWifi profile)
        {
            if (profile == null || String.IsNullOrWhiteSpace(profile.Name))
            {
                return null;
            }
            string upper = profile.Name.ToUpperInvariant();
            if (upper.EndsWith("5G") || upper.EndsWith("5GHZ"))
            {
                return null;
            }
            try
            {
                HashSet<string> visibleSsids = GetVisibleSsids(profile.InterfaceId);
                if (visibleSsids.Count == 0)
                {
                    // 无法确认当前环境实时扫描结果时，不盲目推荐历史保存过的其他地点 -5G 配置
                    return null;
                }
                List<SavedWifi> all = ListProfiles();
                string[] suffixes = { "-5G", "_5G", " 5G", "-5g", "_5g", " 5g", "5G" };
                foreach (SavedWifi candidate in all)
                {
                    if (candidate.InterfaceId != profile.InterfaceId)
                    {
                        continue;
                    }
                    foreach (string suffix in suffixes)
                    {
                        if (String.Equals(candidate.Name, profile.Name + suffix, StringComparison.OrdinalIgnoreCase) &&
                            visibleSsids.Contains(candidate.Name))
                        {
                            return candidate.Name;
                        }
                    }
                }
            }
            catch
            {
            }
            return null;
        }

        private static HashSet<string> GetVisibleSsids(Guid interfaceId)
        {
            HashSet<string> ssids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            IntPtr handle = IntPtr.Zero;
            IntPtr list = IntPtr.Zero;
            try
            {
                handle = Open();
                Guid id = interfaceId;
                uint err = WlanGetAvailableNetworkList(handle, ref id, 0, IntPtr.Zero, out list);
                if (err != 0 || list == IntPtr.Zero)
                {
                    return ssids;
                }
                int count = Marshal.ReadInt32(list);
                const int itemSize = 628;
                for (int i = 0; i < count; i++)
                {
                    IntPtr itemPtr = IntPtr.Add(list, ListHeaderSize + i * itemSize);
                    int ssidLen = Marshal.ReadInt32(itemPtr, 512);
                    if (ssidLen > 0 && ssidLen <= 32)
                    {
                        byte[] raw = new byte[ssidLen];
                        Marshal.Copy(IntPtr.Add(itemPtr, 516), raw, 0, ssidLen);
                        string ssid = Encoding.UTF8.GetString(raw).TrimEnd('\0');
                        if (!String.IsNullOrWhiteSpace(ssid))
                        {
                            ssids.Add(ssid);
                        }
                    }
                }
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
                if (handle != IntPtr.Zero)
                {
                    WlanCloseHandle(handle, IntPtr.Zero);
                }
            }
            return ssids;
        }

        public static string BuildQuickStabilitySummary()
        {
            try
            {
                WifiAdapterCompatibilityReport compat = InspectAdapterCompatibility(null);
                if (!compat.Found)
                {
                    return null;
                }
                int limited = CountLimitedConnectivityRecoveries(DateTime.Now.AddDays(-14));
                List<WifiEvent> recent = ReadStabilityEvents(compat.InterfaceId, 1200, DateTime.Now.AddDays(-14));
                int handshakes = 0;
                int driverDrops = 0;
                foreach (WifiEvent item in recent)
                {
                    if (item.Id == 11006 && IsHandshakeTimeout(item))
                    {
                        handshakes++;
                    }
                    else if (item.Id == 8003 && (item.ReasonCode == "0" || item.Reason.IndexOf("驱动程序", StringComparison.Ordinal) >= 0))
                    {
                        driverDrops++;
                    }
                }
                List<string> notes = new List<string>();
                if (limited > 0)
                {
                    notes.Add("14 天内发生 " + limited + " 次受限连接自动断网");
                }
                if (handshakes > 0)
                {
                    notes.Add(handshakes + " 次无线密钥握手超时");
                }
                if (driverDrops >= 2)
                {
                    notes.Add(driverDrops + " 次无线驱动断开");
                }
                if (compat.PendingCount > 0)
                {
                    notes.Add("无线网卡有 " + compat.PendingCount + " 项多 AP/握手兼容参数待优化");
                }
                if (notes.Count == 0)
                {
                    return null;
                }
                return "无线稳定性提示（" + compat.AdapterName + "）：" + String.Join("，", notes.ToArray()) +
                    "。可使用「无线兼容优化」降低多 AP 乒乓漫游和握手冲突。";
            }
            catch
            {
                return null;
            }
        }

        public static WifiAdapterCompatibilityReport InspectAdapterCompatibility(Guid? preferredInterfaceId)
        {
            WifiAdapterCompatibilityReport report = new WifiAdapterCompatibilityReport();
            try
            {
                Guid id;
                string adapterName;
                string description;
                if (!ResolveWirelessAdapter(preferredInterfaceId, out id, out adapterName, out description))
                {
                    report.Error = "未检测到可用的无线网卡。";
                    return report;
                }
                report.Found = true;
                report.InterfaceId = id;
                report.AdapterName = adapterName;
                report.InterfaceDescription = description;
                report.HasBackup = HasAdapterBackup(id);

                string prefix = id.ToString("B") + "::";
                ManagementScope scope = new ManagementScope(@"\\.\root\StandardCimv2");
                scope.Connect();
                SelectQuery query = new SelectQuery("SELECT InstanceID, RegistryKeyword, DisplayName, DisplayValue, RegistryValue, ValidDisplayValues, ValidRegistryValues FROM MSFT_NetAdapterAdvancedPropertySettingData");
                Dictionary<string, ManagementObject> byKeyword = new Dictionary<string, ManagementObject>(StringComparer.OrdinalIgnoreCase);
                List<ManagementObject> owned = new List<ManagementObject>();
                try
                {
                    using (ManagementObjectSearcher searcher = new ManagementObjectSearcher(scope, query))
                    using (ManagementObjectCollection results = searcher.Get())
                    {
                        foreach (ManagementObject mo in results)
                        {
                            string instanceId = mo["InstanceID"] as string;
                            string keyword = mo["RegistryKeyword"] as string;
                            if (String.IsNullOrEmpty(instanceId) || String.IsNullOrEmpty(keyword) ||
                                !instanceId.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                            {
                                mo.Dispose();
                                continue;
                            }
                            owned.Add(mo);
                            if (!byKeyword.ContainsKey(keyword))
                            {
                                byKeyword[keyword] = mo;
                            }
                        }
                    }

                    EvaluateRoamingProperty(byKeyword, report.Items);
                    EvaluatePreferredBandProperty(byKeyword, report.Items);
                    EvaluateMimoProperty(byKeyword, report.Items);
                    EvaluateDisableFlag(byKeyword, "*PMWiFiRekeyOffload",
                        "避免网卡卸载 GTK 密钥重协商引发四次握手超时或断开", report.Items);
                    EvaluateDisableFlag(byKeyword, "*PMARPOffload",
                        "避免 ARP 探活卸载异常触发 Windows 受限连接断流", report.Items);
                    EvaluateDisableFlag(byKeyword, "*PMNSOffload",
                        "避免 IPv6 邻居发现卸载干扰链路保活", report.Items);
                }
                finally
                {
                    foreach (ManagementObject mo in owned)
                    {
                        try { mo.Dispose(); }
                        catch { }
                    }
                }
            }
            catch (Exception ex)
            {
                report.Error = "读取无线网卡高级参数失败：" + ex.Message;
                FileLogger.Write("读取无线网卡高级参数失败: " + ex);
            }
            return report;
        }

        public static WifiAdapterApplyResult ApplyAdapterCompatibility(
            Guid? preferredInterfaceId,
            string prefer5GProfile,
            string fallbackProfile,
            Action<string> progress)
        {
            WifiAdapterApplyResult result = new WifiAdapterApplyResult();
            WifiAdapterCompatibilityReport report = InspectAdapterCompatibility(preferredInterfaceId);
            if (!report.Found)
            {
                result.Summary = String.IsNullOrEmpty(report.Error) ? "未检测到无线网卡。" : report.Error;
                result.Lines.Add(result.Summary);
                return result;
            }

            List<WifiAdapterTuningItem> pending = new List<WifiAdapterTuningItem>();
            foreach (WifiAdapterTuningItem item in report.Items)
            {
                if (item.NeedsChange)
                {
                    pending.Add(item);
                }
            }

            Dictionary<string, AdapterBackupEntry> allBackups = LoadBackupStore();
            string guidKey = report.InterfaceId.ToString("B").ToUpperInvariant();
            AdapterBackupEntry backup;
            if (!allBackups.TryGetValue(guidKey, out backup) || backup == null)
            {
                backup = new AdapterBackupEntry
                {
                    InterfaceId = guidKey,
                    AdapterName = report.AdapterName,
                    InterfaceDescription = report.InterfaceDescription,
                    SavedAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss")
                };
            }

            bool backupDirty = false;
            if (pending.Count > 0)
            {
                if (progress != null)
                {
                    progress("正在备份并优化无线网卡兼容参数…");
                }
                List<KeyValuePair<string, string>> batch = new List<KeyValuePair<string, string>>();
                foreach (WifiAdapterTuningItem target in pending)
                {
                    batch.Add(new KeyValuePair<string, string>(target.RegistryKeyword, target.TargetValue));
                }
                Dictionary<string, string> errors = WriteAdapterPropertiesBatch(report.InterfaceId, batch);
                foreach (WifiAdapterTuningItem target in pending)
                {
                    string err;
                    if (errors.TryGetValue(target.RegistryKeyword, out err) && !String.IsNullOrEmpty(err))
                    {
                        result.Lines.Add(String.Format("修改 {0} 失败：{1}", target.DisplayName, err));
                    }
                    else
                    {
                        if (!backup.OriginalValues.ContainsKey(target.RegistryKeyword))
                        {
                            backup.OriginalValues[target.RegistryKeyword] = target.CurrentValue;
                            backup.OriginalDisplay[target.RegistryKeyword] = target.CurrentDisplay;
                            backup.DisplayNames[target.RegistryKeyword] = target.DisplayName;
                            backupDirty = true;
                        }
                        result.ChangedCount++;
                        result.Lines.Add(String.Format("已优化 {0}：{1} → {2}",
                            target.DisplayName, target.CurrentDisplay, target.TargetDisplay));
                    }
                }
                if (backupDirty && result.ChangedCount > 0)
                {
                    allBackups[guidKey] = backup;
                    SaveBackupStore(allBackups);
                    result.Lines.Add("已自动备份原网卡参数，可随时一键还原。");
                }
            }
            else
            {
                result.Lines.Add("无线网卡兼容参数已处于推荐状态，无需重复修改。");
            }

            if (!String.IsNullOrWhiteSpace(prefer5GProfile) &&
                IsSafeProfileName(prefer5GProfile) &&
                CanRenew(report.AdapterName))
            {
                if (progress != null)
                {
                    progress("正在提升 5GHz Wi-Fi 自动连接优先级…");
                }
                string netsh = Path.Combine(Environment.SystemDirectory, "netsh.exe");
                ProcessRunResult p1 = ProcessRunner.Run(netsh,
                    "wlan set profileorder name=\"" + prefer5GProfile + "\" interface=\"" + report.AdapterName + "\" priority=1",
                    8000);
                if (!p1.TimedOut && p1.ExitCode == 0)
                {
                    result.Lines.Add("已将「" + prefer5GProfile + "」设为自动连接第 1 优先级。");
                    if (!String.IsNullOrWhiteSpace(fallbackProfile) &&
                        !String.Equals(fallbackProfile, prefer5GProfile, StringComparison.Ordinal) &&
                        IsSafeProfileName(fallbackProfile))
                    {
                        ProcessRunResult p2 = ProcessRunner.Run(netsh,
                            "wlan set profileorder name=\"" + fallbackProfile + "\" interface=\"" + report.AdapterName + "\" priority=2",
                            8000);
                        if (!p2.TimedOut && p2.ExitCode == 0)
                        {
                            result.Lines.Add("已将「" + fallbackProfile + "」设为第 2 备选优先级。");
                        }
                    }
                }
            }

            if (result.ChangedCount > 0)
            {
                if (progress != null)
                {
                    progress("正在重启无线网卡使参数生效（约 5 秒）…");
                }
                result.AdapterRestarted = RestartWirelessAdapter(report.InterfaceId);
                result.Lines.Add(result.AdapterRestarted
                    ? "已重启无线网卡，新参数已生效。"
                    : "网卡未能自动重启，请在 Windows 开关一次 Wi-Fi 使新参数生效。");
                result.Reconnected = WaitForWirelessRecovery(report.InterfaceId, 12);
                if (result.Reconnected)
                {
                    result.Lines.Add("无线连接与 IP/网关已自动恢复。");
                }
            }

            if (progress != null)
            {
                progress("正在刷新 DNS 和 ARP 缓存…");
            }
            FlushNetworkCaches(result.Lines);

            result.Success = pending.Count == 0 || result.ChangedCount > 0;
            result.Summary = result.ChangedCount > 0
                ? String.Format("已完成 {0} 项无线兼容优化{1}", result.ChangedCount,
                    result.Reconnected ? "，网络已恢复" : "，请确认 Wi-Fi 已重连")
                : "网卡兼容参数已就绪，并已刷新 DNS/ARP 缓存";
            FileLogger.Write("无线兼容优化:\r\n" + String.Join("\r\n", result.Lines.ToArray()));
            return result;
        }

        public static WifiAdapterApplyResult RestoreAdapterCompatibility(
            Guid? preferredInterfaceId,
            Action<string> progress)
        {
            WifiAdapterApplyResult result = new WifiAdapterApplyResult { Restored = true };
            WifiAdapterCompatibilityReport report = InspectAdapterCompatibility(preferredInterfaceId);
            if (!report.Found)
            {
                result.Summary = String.IsNullOrEmpty(report.Error) ? "未检测到无线网卡。" : report.Error;
                result.Lines.Add(result.Summary);
                return result;
            }

            Dictionary<string, AdapterBackupEntry> allBackups = LoadBackupStore();
            string guidKey = report.InterfaceId.ToString("B").ToUpperInvariant();
            AdapterBackupEntry backup;
            if (!allBackups.TryGetValue(guidKey, out backup) || backup == null || backup.OriginalValues.Count == 0)
            {
                result.Summary = "未找到此无线网卡的参数备份记录。";
                result.Lines.Add(result.Summary);
                return result;
            }

            if (progress != null)
            {
                progress("正在恢复无线网卡优化前的原参数…");
            }
            List<KeyValuePair<string, string>> batch = new List<KeyValuePair<string, string>>();
            foreach (KeyValuePair<string, string> kv in backup.OriginalValues)
            {
                batch.Add(kv);
            }
            Dictionary<string, string> errors = WriteAdapterPropertiesBatch(report.InterfaceId, batch);
            int failed = 0;
            foreach (KeyValuePair<string, string> kv in batch)
            {
                string label;
                if (!backup.DisplayNames.TryGetValue(kv.Key, out label) || String.IsNullOrEmpty(label))
                {
                    label = kv.Key;
                }
                string originalDisplay;
                if (!backup.OriginalDisplay.TryGetValue(kv.Key, out originalDisplay) || String.IsNullOrEmpty(originalDisplay))
                {
                    originalDisplay = kv.Value;
                }
                string err;
                if (errors.TryGetValue(kv.Key, out err) && !String.IsNullOrEmpty(err))
                {
                    failed++;
                    result.Lines.Add(String.Format("恢复 {0} 失败：{1}", label, err));
                }
                else
                {
                    result.ChangedCount++;
                    result.Lines.Add(String.Format("已恢复 {0} → {1}", label, originalDisplay));
                }
            }

            if (result.ChangedCount > 0)
            {
                if (progress != null)
                {
                    progress("正在重启无线网卡使原参数生效…");
                }
                result.AdapterRestarted = RestartWirelessAdapter(report.InterfaceId);
                result.Reconnected = WaitForWirelessRecovery(report.InterfaceId, 12);
                FlushNetworkCaches(result.Lines);
            }
            if (failed == 0 && result.ChangedCount > 0)
            {
                allBackups.Remove(guidKey);
                SaveBackupStore(allBackups);
            }
            result.Success = result.ChangedCount > 0 && failed == 0;
            result.Summary = result.Success
                ? String.Format("已恢复 {0} 项无线网卡原参数", result.ChangedCount)
                : "部分原参数恢复未完成，请查看记录。";
            FileLogger.Write("恢复无线网卡原参数:\r\n" + String.Join("\r\n", result.Lines.ToArray()));
            return result;
        }

        private static bool ResolveWirelessAdapter(
            Guid? preferredInterfaceId,
            out Guid id,
            out string adapterName,
            out string description)
        {
            id = Guid.Empty;
            adapterName = null;
            description = null;
            try
            {
                IntPtr handle = Open();
                try
                {
                    List<InterfaceInfo> interfaces = GetInterfaces(handle);
                    foreach (InterfaceInfo info in interfaces)
                    {
                        if (preferredInterfaceId.HasValue && info.Id != preferredInterfaceId.Value)
                        {
                            continue;
                        }
                        NetworkInterface nic = FindAdapter(info.Id);
                        id = info.Id;
                        adapterName = nic != null ? nic.Name : info.Description;
                        description = nic != null ? nic.Description : info.Description;
                        return true;
                    }
                }
                finally
                {
                    WlanCloseHandle(handle, IntPtr.Zero);
                }
            }
            catch
            {
            }

            foreach (NetworkInterface nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.NetworkInterfaceType != NetworkInterfaceType.Wireless80211)
                {
                    continue;
                }
                Guid parsed;
                if (!Guid.TryParse(nic.Id, out parsed))
                {
                    continue;
                }
                if (preferredInterfaceId.HasValue && parsed != preferredInterfaceId.Value)
                {
                    continue;
                }
                id = parsed;
                adapterName = nic.Name;
                description = nic.Description;
                return true;
            }
            return false;
        }

        private static void EvaluateRoamingProperty(
            Dictionary<string, ManagementObject> byKeyword,
            List<WifiAdapterTuningItem> items)
        {
            string[] candidates = { "RoamAggressiveness", "RoamingAggressiveness", "RoamSensitivityLevel" };
            ManagementObject mo = FindFirst(byKeyword, candidates);
            if (mo == null)
            {
                return;
            }
            string[] validValues = ReadStringArray(mo["ValidRegistryValues"]);
            string[] validDisplays = ReadStringArray(mo["ValidDisplayValues"]);
            if (validValues.Length < 2)
            {
                return;
            }
            int targetIndex = -1;
            string keyword = mo["RegistryKeyword"] as string;
            if (String.Equals(keyword, "RoamAggressiveness", StringComparison.OrdinalIgnoreCase))
            {
                targetIndex = IndexOfIgnoreCase(validValues, "1");
            }
            if (targetIndex < 0)
            {
                targetIndex = FindDisplayIndex(validDisplays, new string[] { "中低", "medium-low", "medium low", "低", "low" }, new string[] { "最高", "highest", "禁用", "disabled" });
            }
            if (targetIndex < 0 && validValues.Length >= 2)
            {
                targetIndex = 1;
            }
            if (targetIndex < 0 || targetIndex >= validValues.Length)
            {
                return;
            }
            AddTuningItem(mo, validValues[targetIndex],
                targetIndex < validDisplays.Length ? validDisplays[targetIndex] : validValues[targetIndex],
                "降低多 AP 混布环境下的乒乓漫游与短时断流", items);
        }

        private static void EvaluatePreferredBandProperty(
            Dictionary<string, ManagementObject> byKeyword,
            List<WifiAdapterTuningItem> items)
        {
            string[] candidates = { "RoamingPreferredBandType", "PreferredBand" };
            ManagementObject mo = FindFirst(byKeyword, candidates);
            if (mo == null)
            {
                return;
            }
            string[] validValues = ReadStringArray(mo["ValidRegistryValues"]);
            string[] validDisplays = ReadStringArray(mo["ValidDisplayValues"]);
            int targetIndex = FindDisplayIndex(validDisplays, new string[] { "5ghz", "5 ghz", "5g" }, new string[] { "2.4", "6g", "6 ghz" });
            if (targetIndex < 0 || targetIndex >= validValues.Length)
            {
                return;
            }
            AddTuningItem(mo, validValues[targetIndex], validDisplays[targetIndex],
                "优先驻留干扰更少的 5GHz 频段，减少双频间来回跳变", items);
        }

        private static void EvaluateMimoProperty(
            Dictionary<string, ManagementObject> byKeyword,
            List<WifiAdapterTuningItem> items)
        {
            ManagementObject mo;
            if (!byKeyword.TryGetValue("MIMOPowerSaveMode", out mo) || mo == null)
            {
                return;
            }
            string[] validValues = ReadStringArray(mo["ValidRegistryValues"]);
            string[] validDisplays = ReadStringArray(mo["ValidDisplayValues"]);
            int targetIndex = FindDisplayIndex(validDisplays, new string[] { "无 smps", "no smps" }, null);
            if (targetIndex < 0)
            {
                targetIndex = IndexOfIgnoreCase(validValues, "3");
            }
            if (targetIndex < 0 || targetIndex >= validValues.Length)
            {
                return;
            }
            AddTuningItem(mo, validValues[targetIndex],
                targetIndex < validDisplays.Length ? validDisplays[targetIndex] : validValues[targetIndex],
                "避免 MIMO 节能模式与部分企业级/华为 AP 配合时出现丢包断流", items);
        }

        private static void EvaluateDisableFlag(
            Dictionary<string, ManagementObject> byKeyword,
            string keyword,
            string reason,
            List<WifiAdapterTuningItem> items)
        {
            ManagementObject mo;
            if (!byKeyword.TryGetValue(keyword, out mo) || mo == null)
            {
                return;
            }
            string[] validValues = ReadStringArray(mo["ValidRegistryValues"]);
            string[] validDisplays = ReadStringArray(mo["ValidDisplayValues"]);
            int targetIndex = IndexOfIgnoreCase(validValues, "0");
            if (targetIndex < 0)
            {
                targetIndex = FindDisplayIndex(validDisplays, new string[] { "已禁用", "禁用", "disabled" }, null);
            }
            if (targetIndex < 0 || targetIndex >= validValues.Length)
            {
                return;
            }
            AddTuningItem(mo, validValues[targetIndex],
                targetIndex < validDisplays.Length ? validDisplays[targetIndex] : "已禁用",
                reason, items);
        }

        private static void AddTuningItem(
            ManagementObject mo,
            string targetValue,
            string targetDisplay,
            string reason,
            List<WifiAdapterTuningItem> items)
        {
            string[] currentArr = ReadStringArray(mo["RegistryValue"]);
            string currentValue = currentArr.Length > 0 ? currentArr[0] : String.Empty;
            string displayName = (mo["DisplayName"] as string) ?? (mo["RegistryKeyword"] as string);
            string currentDisplay = (mo["DisplayValue"] as string) ?? currentValue;
            items.Add(new WifiAdapterTuningItem
            {
                RegistryKeyword = mo["RegistryKeyword"] as string,
                DisplayName = displayName,
                CurrentValue = currentValue,
                CurrentDisplay = currentDisplay,
                TargetValue = targetValue,
                TargetDisplay = targetDisplay,
                Reason = reason
            });
        }

        private static Dictionary<string, string> WriteAdapterPropertiesBatch(
            Guid interfaceId,
            List<KeyValuePair<string, string>> items)
        {
            Dictionary<string, string> errors = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (items == null || items.Count == 0)
            {
                return errors;
            }

            // 优先使用系统官方 NetAdapter CIM Cmdlet（单次 PowerShell 批处理，避免 WMI v1 Put 的 AlreadyExists 冲突）
            HashSet<string> succeeded = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            try
            {
                string powershell = Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe");
                if (File.Exists(powershell))
                {
                    StringBuilder script = new StringBuilder();
                    script.AppendLine("[Console]::OutputEncoding = [System.Text.Encoding]::UTF8");
                    script.AppendLine("$ErrorActionPreference = 'Stop'");
                    script.AppendFormat("$guid = '{0}'\r\n", interfaceId.ToString("B"));
                    script.AppendLine("$nic = Get-NetAdapter | Where-Object { $_.InterfaceGuid -ieq $guid } | Select-Object -First 1");
                    script.AppendLine("if ($null -eq $nic) { Write-Output 'FATAL|未找到目标无线网卡'; exit 2 }");
                    foreach (KeyValuePair<string, string> kv in items)
                    {
                        string k = EscapePsSingle(kv.Key);
                        string v = EscapePsSingle(kv.Value);
                        script.AppendFormat(
                            "try {{ Set-NetAdapterAdvancedProperty -Name $nic.Name -RegistryKeyword '{0}' -RegistryValue '{1}' -NoRestart -ErrorAction Stop; Write-Output ('OK|' + '{0}') }} catch {{ Write-Output ('ERR|' + '{0}|' + $_.Exception.Message) }}\r\n",
                            k, v);
                    }
                    string encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(script.ToString()));
                    ProcessRunResult run = ProcessRunner.Run(powershell,
                        "-NoProfile -NonInteractive -ExecutionPolicy Bypass -EncodedCommand " + encoded,
                        20000, Encoding.UTF8);
                    string[] lines = run.Output.ToString().Split(new char[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
                    foreach (string line in lines)
                    {
                        if (line.StartsWith("OK|", StringComparison.Ordinal))
                        {
                            succeeded.Add(line.Substring(3).Trim());
                        }
                        else if (line.StartsWith("ERR|", StringComparison.Ordinal))
                        {
                            string rest = line.Substring(4);
                            int sep = rest.IndexOf('|');
                            if (sep > 0)
                            {
                                errors[rest.Substring(0, sep).Trim()] = rest.Substring(sep + 1).Trim();
                            }
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                FileLogger.Write("批量调用 Set-NetAdapterAdvancedProperty 异常: " + ex.Message);
            }

            // 对未通过 Cmdlet 写入的项，自动兜底直写网卡驱动注册表项（保留原值类型 REG_SZ/REG_DWORD）
            List<KeyValuePair<string, string>> remaining = new List<KeyValuePair<string, string>>();
            foreach (KeyValuePair<string, string> kv in items)
            {
                if (!succeeded.Contains(kv.Key))
                {
                    remaining.Add(kv);
                }
            }
            if (remaining.Count > 0)
            {
                WriteAdapterPropertiesRegistryFallback(interfaceId, remaining, errors);
            }
            return errors;
        }

        private static void WriteAdapterPropertiesRegistryFallback(
            Guid interfaceId,
            List<KeyValuePair<string, string>> items,
            Dictionary<string, string> errors)
        {
            const string classPath = @"SYSTEM\CurrentControlSet\Control\Class\{4d36e972-e325-11ce-bfc1-08002be10318}";
            string targetGuid = interfaceId.ToString("B");
            try
            {
                using (RegistryKey classKey = Registry.LocalMachine.OpenSubKey(classPath, false))
                {
                    if (classKey == null)
                    {
                        foreach (KeyValuePair<string, string> kv in items)
                        {
                            if (!errors.ContainsKey(kv.Key))
                            {
                                errors[kv.Key] = "无法打开网络适配器注册表分支";
                            }
                        }
                        return;
                    }
                    foreach (string subName in classKey.GetSubKeyNames())
                    {
                        string subPath = classPath + "\\" + subName;
                        try
                        {
                            using (RegistryKey sub = Registry.LocalMachine.OpenSubKey(subPath, false))
                            {
                                string cfgId = sub == null ? null : sub.GetValue("NetCfgInstanceId") as string;
                                if (!String.Equals(cfgId, targetGuid, StringComparison.OrdinalIgnoreCase))
                                {
                                    continue;
                                }
                            }
                            using (RegistryKey writable = Registry.LocalMachine.OpenSubKey(subPath, true))
                            {
                                if (writable == null)
                                {
                                    foreach (KeyValuePair<string, string> kv in items)
                                    {
                                        errors[kv.Key] = "需要管理员权限写入网卡注册表";
                                    }
                                    return;
                                }
                                foreach (KeyValuePair<string, string> kv in items)
                                {
                                    try
                                    {
                                        RegistryValueKind kind = RegistryValueKind.String;
                                        try
                                        {
                                            if (writable.GetValue(kv.Key) != null)
                                            {
                                                kind = writable.GetValueKind(kv.Key);
                                            }
                                        }
                                        catch
                                        {
                                        }
                                        int dwordVal;
                                        if (kind == RegistryValueKind.DWord && Int32.TryParse(kv.Value, out dwordVal))
                                        {
                                            writable.SetValue(kv.Key, dwordVal, RegistryValueKind.DWord);
                                        }
                                        else
                                        {
                                            writable.SetValue(kv.Key, kv.Value, RegistryValueKind.String);
                                        }
                                        errors.Remove(kv.Key);
                                    }
                                    catch (Exception ex)
                                    {
                                        errors[kv.Key] = ex.Message;
                                    }
                                }
                                return;
                            }
                        }
                        catch
                        {
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                foreach (KeyValuePair<string, string> kv in items)
                {
                    if (!errors.ContainsKey(kv.Key))
                    {
                        errors[kv.Key] = ex.Message;
                    }
                }
            }
        }

        private static string EscapePsSingle(string text)
        {
            return (text ?? String.Empty).Replace("'", "''");
        }

        private static bool RestartWirelessAdapter(Guid interfaceId)
        {
            try
            {
                string guidText = interfaceId.ToString("B");
                ManagementScope scope = new ManagementScope(@"\\.\root\StandardCimv2");
                scope.Connect();
                SelectQuery query = new SelectQuery("SELECT * FROM MSFT_NetAdapter");
                using (ManagementObjectSearcher searcher = new ManagementObjectSearcher(scope, query))
                using (ManagementObjectCollection results = searcher.Get())
                {
                    foreach (ManagementObject mo in results)
                    {
                        using (mo)
                        {
                            string adapterGuid = (mo["InterfaceGuid"] as string) ?? (mo["DeviceID"] as string);
                            if (String.Equals(adapterGuid, guidText, StringComparison.OrdinalIgnoreCase))
                            {
                                mo.InvokeMethod("Restart", null);
                                return true;
                            }
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                FileLogger.Write("重启无线网卡失败: " + ex.Message);
            }
            try
            {
                string powershell = Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe");
                if (File.Exists(powershell))
                {
                    string script = String.Format(
                        "$nic = Get-NetAdapter | Where-Object {{ $_.InterfaceGuid -ieq '{0}' }} | Select-Object -First 1; if ($null -ne $nic) {{ Restart-NetAdapter -Name $nic.Name -Confirm:$false -ErrorAction Stop }}",
                        interfaceId.ToString("B"));
                    string encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(script));
                    ProcessRunResult run = ProcessRunner.Run(powershell,
                        "-NoProfile -NonInteractive -ExecutionPolicy Bypass -EncodedCommand " + encoded,
                        15000);
                    return !run.TimedOut && run.ExitCode == 0;
                }
            }
            catch (Exception ex)
            {
                FileLogger.Write("PowerShell 重启无线网卡失败: " + ex.Message);
            }
            return false;
        }

        private static bool WaitForWirelessRecovery(Guid interfaceId, int seconds)
        {
            Thread.Sleep(2500);
            Stopwatch watch = Stopwatch.StartNew();
            while (watch.Elapsed.TotalSeconds < seconds)
            {
                LeaseStatus lease = ReadLease(interfaceId);
                if (lease.HasRoute)
                {
                    return true;
                }
                Thread.Sleep(500);
            }
            return false;
        }

        private static void FlushNetworkCaches(List<string> lines)
        {
            string ipconfig = Path.Combine(Environment.SystemDirectory, "ipconfig.exe");
            string netsh = Path.Combine(Environment.SystemDirectory, "netsh.exe");
            ProcessRunResult dns = ProcessRunner.Run(ipconfig, "/flushdns", 8000);
            lines.Add(!dns.TimedOut && dns.ExitCode == 0 ? "已刷新 DNS 解析缓存。" : "刷新 DNS 缓存未完成。");
            ProcessRunResult arp = ProcessRunner.Run(netsh, "interface ip delete arpcache", 8000);
            lines.Add(!arp.TimedOut && arp.ExitCode == 0 ? "已清理 ARP 邻居缓存。" : "清理 ARP 缓存未完成。");
        }

        private static bool IsSafeProfileName(string name)
        {
            if (String.IsNullOrWhiteSpace(name))
            {
                return false;
            }
            for (int i = 0; i < name.Length; i++)
            {
                char ch = name[i];
                if (ch == '"' || ch == '\r' || ch == '\n' || ch == '\0' || Char.IsControl(ch))
                {
                    return false;
                }
            }
            return true;
        }

        private static ManagementObject FindFirst(Dictionary<string, ManagementObject> map, string[] keys)
        {
            foreach (string key in keys)
            {
                ManagementObject mo;
                if (map.TryGetValue(key, out mo) && mo != null)
                {
                    return mo;
                }
            }
            return null;
        }

        private static string[] ReadStringArray(object raw)
        {
            if (raw == null)
            {
                return new string[0];
            }
            string[] direct = raw as string[];
            if (direct != null)
            {
                return direct;
            }
            Array array = raw as Array;
            if (array != null)
            {
                string[] result = new string[array.Length];
                for (int i = 0; i < array.Length; i++)
                {
                    object item = array.GetValue(i);
                    result[i] = item == null ? String.Empty : item.ToString();
                }
                return result;
            }
            return new string[] { raw.ToString() };
        }

        private static int IndexOfIgnoreCase(string[] values, string target)
        {
            for (int i = 0; i < values.Length; i++)
            {
                if (String.Equals(values[i], target, StringComparison.OrdinalIgnoreCase))
                {
                    return i;
                }
            }
            return -1;
        }

        private static int FindDisplayIndex(string[] displays, string[] includes, string[] excludes)
        {
            for (int i = 0; i < displays.Length; i++)
            {
                string text = (displays[i] ?? String.Empty).ToLowerInvariant();
                bool excluded = false;
                if (excludes != null)
                {
                    foreach (string ex in excludes)
                    {
                        if (text.IndexOf(ex, StringComparison.OrdinalIgnoreCase) >= 0)
                        {
                            excluded = true;
                            break;
                        }
                    }
                }
                if (excluded)
                {
                    continue;
                }
                foreach (string inc in includes)
                {
                    if (text.IndexOf(inc, StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        return i;
                    }
                }
            }
            return -1;
        }

        private static bool ContainsIgnoreCase(List<string> list, string value)
        {
            foreach (string item in list)
            {
                if (String.Equals(item, value, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
            return false;
        }

        private static bool HasAdapterBackup(Guid interfaceId)
        {
            Dictionary<string, AdapterBackupEntry> store = LoadBackupStore();
            AdapterBackupEntry entry;
            return store.TryGetValue(interfaceId.ToString("B").ToUpperInvariant(), out entry) &&
                entry != null && entry.OriginalValues.Count > 0;
        }

        private static Dictionary<string, AdapterBackupEntry> LoadBackupStore()
        {
            Dictionary<string, AdapterBackupEntry> result = new Dictionary<string, AdapterBackupEntry>(StringComparer.OrdinalIgnoreCase);
            try
            {
                if (!File.Exists(AppPaths.WifiAdapterBackupFile))
                {
                    return result;
                }
                string json = File.ReadAllText(AppPaths.WifiAdapterBackupFile, Encoding.UTF8);
                JavaScriptSerializer serializer = new JavaScriptSerializer();
                Dictionary<string, AdapterBackupEntry> loaded = serializer.Deserialize<Dictionary<string, AdapterBackupEntry>>(json);
                if (loaded != null)
                {
                    foreach (KeyValuePair<string, AdapterBackupEntry> kv in loaded)
                    {
                        if (kv.Value != null)
                        {
                            if (kv.Value.OriginalValues == null)
                            {
                                kv.Value.OriginalValues = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                            }
                            if (kv.Value.OriginalDisplay == null)
                            {
                                kv.Value.OriginalDisplay = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                            }
                            if (kv.Value.DisplayNames == null)
                            {
                                kv.Value.DisplayNames = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                            }
                            result[kv.Key] = kv.Value;
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                FileLogger.Write("读取无线网卡参数备份失败: " + ex.Message);
            }
            return result;
        }

        private static void SaveBackupStore(Dictionary<string, AdapterBackupEntry> store)
        {
            try
            {
                if (!Directory.Exists(AppPaths.DataDirectory))
                {
                    Directory.CreateDirectory(AppPaths.DataDirectory);
                }
                JavaScriptSerializer serializer = new JavaScriptSerializer();
                string json = serializer.Serialize(store);
                File.WriteAllText(AppPaths.WifiAdapterBackupFile, json, new UTF8Encoding(false));
            }
            catch (Exception ex)
            {
                FileLogger.Write("保存无线网卡参数备份失败: " + ex.Message);
            }
        }

        private sealed class AdapterBackupEntry
        {
            public string InterfaceId { get; set; }
            public string AdapterName { get; set; }
            public string InterfaceDescription { get; set; }
            public string SavedAt { get; set; }
            public Dictionary<string, string> OriginalValues { get; set; }
            public Dictionary<string, string> OriginalDisplay { get; set; }
            public Dictionary<string, string> DisplayNames { get; set; }

            public AdapterBackupEntry()
            {
                OriginalValues = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                OriginalDisplay = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                DisplayNames = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            }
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
            public string Ssid;
            public string PhyType;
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

        [DllImport("wlanapi.dll")]
        private static extern uint WlanGetAvailableNetworkList(IntPtr handle, ref Guid adapter, uint flags,
            IntPtr reserved, out IntPtr list);

        [DllImport("wlanapi.dll", ExactSpelling = true)]
        private static extern uint WlanConnect(IntPtr handle, ref Guid adapter, ref ConnectionParameters parameters,
            IntPtr reserved);

        [DllImport("wlanapi.dll")]
        private static extern uint WlanDisconnect(IntPtr handle, ref Guid adapter, IntPtr reserved);

        [DllImport("wlanapi.dll")]
        private static extern void WlanFreeMemory(IntPtr buffer);
    }
}
