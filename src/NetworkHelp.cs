using System;
using System.Collections.Generic;
using System.Text;

namespace PcManagerLite
{
    internal enum NetworkIssue
    {
        General,
        Wifi,
        Ethernet,
        IpAddress,
        Gateway,
        Dns,
        LocalProxy,
        ProxySettings,
        ProxyAuthentication,
        Vpn,
        Portal,
        Certificate,
        Http,
        Unstable,
        AppOnly,
        Reset
    }

    internal sealed class NetworkHelpCase
    {
        public readonly NetworkIssue Issue;
        public readonly string Title;
        public readonly string Symptom;
        public readonly string[] Steps;
        public readonly string Reference;
        public readonly NetworkAction Action;
        private readonly string _searchTitle;
        private readonly string[] _searchKeys;

        public NetworkHelpCase(NetworkIssue issue, string title, string symptom, string keys,
            NetworkAction action, string reference, params string[] steps)
        {
            Issue = issue;
            Title = title;
            Symptom = symptom;
            Action = action;
            Reference = reference;
            Steps = steps;
            _searchTitle = Normalize(title);
            _searchKeys = Array.ConvertAll(keys.Split('|'), Normalize);
        }

        public override string ToString()
        {
            return Title;
        }

        public int Match(string query)
        {
            if (query.Length == 0) return 1;
            if (_searchTitle == query) return 1000;
            if (_searchTitle.Contains(query)) return 100;
            int score = 0;
            foreach (string key in _searchKeys)
            {
                if (key == query) return 90;
                if (key.Contains(query)) score = Math.Max(score, 65);
                if (key.Length >= 2 && query.Contains(key)) score = Math.Max(score, Math.Min(60, key.Length + 15));
            }
            return score;
        }

        public static string Normalize(string text)
        {
            StringBuilder result = new StringBuilder();
            foreach (char character in text ?? String.Empty)
            {
                if (Char.IsLetterOrDigit(character))
                {
                    result.Append(Char.ToLowerInvariant(character));
                }
            }
            return result.ToString();
        }
    }

    internal static class NetworkHelp
    {
        private const string MicrosoftWifi = "https://support.microsoft.com/en-us/windows/experience/connectivity-networking/fix-wi-fi-connection-issues-in-windows";
        private const string MicrosoftEthernet = "https://support.microsoft.com/en-au/windows/experience/connectivity-networking/fix-ethernet-connection-problems-in-windows";
        private const string MicrosoftIp = "https://learn.microsoft.com/en-us/windows-server/troubleshoot/troubleshoot-dhcp-issue";
        private const string MicrosoftDns = "https://learn.microsoft.com/en-us/windows-server/networking/dns/troubleshoot/troubleshoot-dns-client";
        private const string MicrosoftProxy = "https://support.microsoft.com/en-us/windows/experience/connectivity-networking/use-a-proxy-server-in-windows";
        private const string MicrosoftVpn = "https://support.microsoft.com/en-us/windows/experience/connectivity-networking/connect-to-a-vpn-in-windows";
        private const string ChromeHelp = "https://support.google.com/chrome/answer/95669?co=GENIE.Platform%3DDesktop&hl=en";
        private const string HttpSpec = "https://www.rfc-editor.org/rfc/rfc9110.html";

        private static readonly NetworkHelpCase[] Cases =
        {
            new NetworkHelpCase(NetworkIssue.General, "连上 Wi-Fi，但上不了网",
                "电脑显示已连接，多个网站和软件都打不开。先判断是这台电脑的问题，还是整个网络的问题。",
                "连上wifi|连接了wifi|有wifi没网|已连接无互联网|所有网页都打不开|手机有网电脑没网|全家断网|无互联网|上不了网|断网",
                NetworkAction.RunCheck, MicrosoftWifi,
                "让手机连接同一个 Wi-Fi，暂时用 Wi-Fi 测试一个平时能打开的网站。",
                "手机也打不开时，检查路由器和光猫的状态。家用设备可以按说明重启，等指示灯恢复再试。",
                "只有电脑打不开时，运行网络检测。按结果继续检查代理、DNS 或网络登录。"),
            new NetworkHelpCase(NetworkIssue.Wifi, "找不到 Wi-Fi 或连不上",
                "Wi-Fi 列表里没有网络，或选择网络后始终连不上。",
                "找不到wifi|连不上wifi|wifi消失|wlan|飞行模式|网卡驱动|密码错误|未连接|err_internet_disconnected",
                NetworkAction.NetworkSettings, MicrosoftWifi,
                "在任务栏点网络图标，确认 Wi-Fi 已打开、飞行模式已关闭。",
                "走近路由器并重新连接。知道正确密码时，可以在「管理已知网络」中忘记该网络后重新输入密码。",
                "仍找不到任何 Wi-Fi 时，先重启电脑。适配器仍缺失时，让电脑厂商或管理员协助检查驱动。"),
            new NetworkHelpCase(NetworkIssue.Ethernet, "插了网线却显示未连接",
                "以太网显示网线没插好，或者网线连上后电脑仍无网络。",
                "网线|以太网|有线|网口|ethernet|媒体已断开|网卡灯不亮",
                NetworkAction.EthernetSettings, MicrosoftEthernet,
                "把两头网线拔下再插紧。连接路由器时，请使用标有 LAN 的口。",
                "试一条确认可用的网线、另一个 LAN 口，或用另一台电脑测试同一条线。",
                "链路恢复后运行网络检测。多台设备都断网时，检查路由器或联系宽带运营商。"),
            new NetworkHelpCase(NetworkIssue.IpAddress, "没有 IP 地址，或显示 169.254",
                "电脑连上了网卡，但没拿到正常的上网地址。169.254 开头的 IPv4 地址常见于自动分配地址失败。",
                "169.254|apipa|dhcp|获取ip失败|没有ip地址|本地链路地址|ip地址冲突|ip配置失败",
                NetworkAction.NetworkSettings, MicrosoftIp,
                "先断开再连 Wi-Fi，或拔插网线，等一会儿让路由器重新分配地址。",
                "家用常见设置是自动获取 IP。查看路由器的 DHCP，也就是自动发地址功能，是否正常。",
                "公司或校园网若要求固定 IP，请让管理员核对地址、掩码和网关，再运行检测。"),
            new NetworkHelpCase(NetworkIssue.Gateway, "没有默认网关，或到不了路由器",
                "默认网关通常是电脑通往外网的第一站。以太网或 Wi-Fi 正常连接后仍没有网关时，可先检查本机配置。",
                "默认网关|无网关|网关无回复|到不了路由器|路由|gateway|静态ip",
                NetworkAction.NetworkSettings, MicrosoftWifi,
                "重连当前网络，确认连的是自己的路由器或正确的 Wi-Fi。",
                "家用网络一般使用自动地址设置。若以前手动填过 IP，先核对网关是否与路由器一致。",
                "使用 VPN 时还要检查 VPN 的路由。若网关只是不回 Ping，但网页正常，先按实际网页结果判断。"),
            new NetworkHelpCase(NetworkIssue.Dns, "网址解析失败或 DNS 超时",
                "DNS 负责把网址换成服务器地址。公网 IP 有回复而多个域名解析失败时，优先检查 DNS。",
                "dns|域名解析|网址解析|dns服务器未响应|dns_probe_finished_nxdomain|err_name_not_resolved|nslookup",
                NetworkAction.RefreshCache, MicrosoftDns,
                "确认多个熟悉的网址都打不开，排除单个网址拼错或站点失效。",
                "点击刷新网络缓存。程序会清理本机的查询缓存，然后重新检测。",
                "仍失败时检查当前网络分配的 DNS。公司内网或 VPN 的专用 DNS 由管理员协助核对。"),
            new NetworkHelpCase(NetworkIssue.LocalProxy, "关了代理软件，网页随即打不开",
                "Windows 还把浏览器请求交给本机代理。代理软件退出后，原来的接收端口可能已经关闭。",
                "本机代理|代理软件关闭|代理关闭后断网|关了代理|127.0.0.1|localhost|err_proxy_connection_failed|代理端口|tun",
                NetworkAction.PauseProxy, MicrosoftProxy,
                "仍要使用代理时，打开原来的代理软件，看它是否已连接，再运行检测。",
                "如果想直接联网，等检测确认本机手动代理端口已关闭、直连可用，再选择暂停失效代理。",
                "代理软件恢复后可用「恢复原代理」还原。在单位管理的电脑上请向管理员核对配置。"),
            new NetworkHelpCase(NetworkIssue.ProxySettings, "直连正常，Windows 代理路径失败",
                "只有采用 Windows 设置的路径打不开网页。可能是代理地址、自动配置脚本或代理服务有问题。",
                "系统代理|windows代理|代理服务器无响应|代理地址|手动代理|pac|wpad|自动配置|直连正常|err_tunnel_connection_failed",
                NetworkAction.ProxySettings, MicrosoftProxy,
                "打开 Windows 代理设置，查看是否启用了「使用设置脚本」或「使用代理服务器」。",
                "核对地址和端口。代理由公司配置时，把报错交给管理员或代理服务提供方。",
                "有些软件自带代理设置。若只有该软件不通，也要检查它的网络设置。"),
            new NetworkHelpCase(NetworkIssue.ProxyAuthentication, "代理要求登录或报 HTTP 407",
                "HTTP 407 表示代理需要认证，常见于代理登录过期或凭据不符合要求。",
                "407|proxy authentication required|代理认证|代理登录|代理需要密码",
                NetworkAction.ProxySettings, HttpSpec + "#status.407",
                "在原来的代理软件中检查登录状态，按提示重新登录后再检测。",
                "使用单位代理时，请管理员确认账号和认证方式，或检查设备是否已接入要求的 VPN。",
                "只在确认是自己的代理服务时输入凭据，避免在陌生的弹窗上提交账号。"),
            new NetworkHelpCase(NetworkIssue.Vpn, "连上 VPN 后断网，或打不开内网",
                "VPN 会改变部分访问路径。办公站点打不开、外网正常或仅 VPN 路径可用时，从 VPN 连接状态查起。",
                "vpn|公司内网|校园vpn|连接vpn后断网|直连异常|vpn后打不开|只在公司网络可用",
                NetworkAction.VpnSettings, MicrosoftVpn,
                "确认已连对 VPN，看客户端是否要求登录或续期。",
                "如果只有内网打不开，核对该地址是否必须通过 VPN。把报错和检测记录交给管理员。",
                "如果只有连接个人 VPN 时外网断开，可在允许时断开做对比，再恢复需要的连接。"),
            new NetworkHelpCase(NetworkIssue.Portal, "酒店、校园或公共 Wi-Fi 要登录",
                "Wi-Fi 显示连接，打开网页会跳到登录、验证码或同意使用条款的页面。",
                "酒店|机场|公共wifi|校园网|认证页|上网认证|captive portal|需要登录网络|connect to network",
                NetworkAction.RunCheck, ChromeHelp,
                "点击任务栏中「需要操作」或「登录此网络」的提示，打开该网络的登录页。",
                "没有提示时，打开浏览器尝试普通网页。确认跳转页属于该网络，再按页面要求登录。",
                "登录完成后重新检测。遇到证书警告时先核对网络名称和登录页。"),
            new NetworkHelpCase(NetworkIssue.Certificate, "证书警告或提示电脑时间不对",
                "网站显示连接不是私密连接，或浏览器报 ERR_CERT_DATE_INVALID、证书校验失败。",
                "tls|ssl|证书|certificate|时钟|日期不对|err_cert_date_invalid|err_cert_authority_invalid|连接不是私密连接",
                NetworkAction.DateTimeSettings, ChromeHelp,
                "打开日期和时间设置，检查当前日期、时区和时间是否准确。",
                "只有一个网站报错时记录网址和错误，等网站维护方处理。",
                "多个网站都报错时核对是否在公共登录网或单位代理后面。让网络管理员检查证书配置。"),
            new NetworkHelpCase(NetworkIssue.Http, "网页提示 403、404 或 5xx",
                "HTTP 状态码表示请求收到了响应。403 常见于访问受限，404 表示该路径找不到，5xx 多与服务器或中转有关。",
                "http错误|403|404|500|502|503|504|bad gateway|service unavailable|单个网站打不开",
                NetworkAction.None, HttpSpec + "#status.codes",
                "打开另两个常用网站对比。只有一个站点报错时，先核对网址和账号权限。",
                "出现 502、503 或 504 时，可稍后再试，并把状态码交给站点或代理的维护方。",
                "很多站点都报错时运行检测，对比 Windows 路径和直连。"),
            new NetworkHelpCase(NetworkIssue.Unstable, "网络慢、频繁掉线或 Ping 丢包",
                "视频卡、游戏延迟跳动或 Wi-Fi 时好时坏。Ping 是抽样，部分设备会限制 Ping 回复。",
                "网速慢|延迟|掉线|频繁断网|丢包|抖动|ping|信号弱|网卡间歇",
                NetworkAction.RunCheck, MicrosoftWifi,
                "靠近路由器，暂停大文件下载，再试同一个应用。",
                "用网线或另一台设备作对比。只有 Wi-Fi 不稳定时优先排查信号、距离和干扰。",
                "运行检测保存几次结果。网页可用时，再结合实际卡顿判断 Ping 丢包是否有影响。"),
            new NetworkHelpCase(NetworkIssue.AppOnly, "只有一个软件或浏览器不能联网",
                "同一台电脑里其他软件正常，检测也通过，故障更可能出在这个软件的设置或服务。",
                "只有一个软件|只有一个浏览器|微信正常网页打不开|浏览器打不开|app联网失败|只在chrome|软件代理|防火墙提示",
                NetworkAction.None, ChromeHelp,
                "用另一个浏览器打开同一网址，或在出问题的浏览器中用无痕窗口对比。",
                "检查这个软件的代理、VPN、扩展和登录状态。最近改过哪项，就先核对那一项。",
                "如果多款软件都失败，再返回网络页重新检测。"),
            new NetworkHelpCase(NetworkIssue.Reset, "前面的办法都试了，考虑网络重置",
                "电脑重连、代理核对和缓存刷新都没有帮助，且其他设备可以正常上网时，再考虑重置这台电脑的网络协议栈。",
                "网络重置|高级修复|winsock|tcp/ip|更新后断网|网卡驱动|什么都试了",
                NetworkAction.AdvancedReset, MicrosoftEthernet,
                "先保存正在进行的工作，记下固定 IP、DNS 和 VPN 等需要恢复的设置。",
                "单位电脑或正在远程操作时，先联系管理员安排可重新连接的时段。",
                "确认范围后可执行高级网络重置。重启后再检测，必要时恢复原来的专用配置。")
        };

        public static List<NetworkHelpCase> Search(string query)
        {
            string normalized = NetworkHelpCase.Normalize(query);
            List<NetworkHelpCase> matches = new List<NetworkHelpCase>();
            foreach (NetworkHelpCase item in Cases)
            {
                if (item.Match(normalized) > 0)
                {
                    matches.Add(item);
                }
            }
            if (normalized.Length != 0)
            {
                matches.Sort(delegate(NetworkHelpCase left, NetworkHelpCase right)
                {
                    int score = right.Match(normalized).CompareTo(left.Match(normalized));
                    return score != 0 ? score : left.Issue.CompareTo(right.Issue);
                });
            }
            return matches;
        }

        public static NetworkAction ResolveAction(NetworkHelpCase item, NetworkReport report)
        {
            if (item == null) return NetworkAction.None;
            if (item.Action == NetworkAction.PauseProxy &&
                (report == null || report.NextAction != NetworkAction.PauseProxy || report.StaleLocalProxy == null))
            {
                return NetworkAction.RunCheck;
            }
            return item.Action;
        }
    }
}
