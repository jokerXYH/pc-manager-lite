using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using Titanium.Web.Proxy;
using Titanium.Web.Proxy.Models;
using Titanium.Web.Proxy.EventArguments;

namespace PcManagerLite
{
    internal static class FilterLoader
    {
        internal static readonly string Dir = Path.Combine(AppPaths.DataDirectory, "AdFilter");
        internal static string FileAt(string name) { return Path.Combine(Dir, name); }
        internal static Assembly Resolve(object sender, ResolveEventArgs args)
        {
            string name = new AssemblyName(args.Name).Name;
            using (Stream s = typeof(FilterLoader).Assembly.GetManifestResourceStream("filter." + name + ".dll"))
            {
                if (s == null) return null;
                using (var r = new BinaryReader(s)) return Assembly.Load(r.ReadBytes((int)s.Length));
            }
        }
        internal static void Save(string name, string data)
        {
            Directory.CreateDirectory(Dir);
            string path = FileAt(name), tmp = path + ".tmp";
            File.WriteAllText(tmp, data, new UTF8Encoding(false));
            if (File.Exists(path)) File.Replace(tmp, path, null);
            else File.Move(tmp, path);
        }
        internal static string Read(string name)
        {
            string path = FileAt(name);
            return File.Exists(path) ? File.ReadAllText(path) : "";
        }
        internal static void RemoveSessionCertificate()
        {
            try
            {
                string id = Read("trusted");
                if (id.Length == 40)
                {
                    var store = new X509Store(StoreName.Root,StoreLocation.CurrentUser);
                    store.Open(OpenFlags.ReadWrite);
                    try
                    {
                        foreach (var cert in store.Certificates.Find(X509FindType.FindByThumbprint,id,false))
                            if (cert.Subject.Contains("PcManagerLite Session")) store.Remove(cert);
                    }
                    finally { store.Close(); }
                    File.Delete(FileAt("trusted"));
                }
            }
            catch(Exception ex) { MessageBox.Show("请检查管家临时证书。" + ex.Message); }
        }
    }

    internal sealed class FilterRules
    {
        internal bool Privacy;
        readonly HashSet<string> excluded=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        internal void Exclude(string text)
        {
            foreach(string app in Lines(text))
            {
                if(app.IndexOfAny(Path.GetInvalidFileNameChars())>=0) throw new FormatException("请输入进程名，例如 chrome.exe");
                excluded.Add(Path.GetFileNameWithoutExtension(app.EndsWith(".exe",StringComparison.OrdinalIgnoreCase)?app:app+".exe"));
            }
        }
        internal bool SkipApp(Lazy<int> id)
        {
            if(excluded.Count==0) return false;
            try { using(var p=System.Diagnostics.Process.GetProcessById(id.Value)) return excluded.Contains(p.ProcessName); }
            catch { return true; }
        }
        internal static Uri Clean(Uri u)
        {
            if(u.Query.Length==0) return u;
            var parts=new List<string>();
            bool changed=false;
            foreach(string part in u.Query.Substring(1).Split('&'))
            {
                if(Regex.IsMatch(part,@"^(utm_(source|medium|campaign|content|term|id)|gclid|fbclid|msclkid|dclid|mc_cid|mc_eid)=",RegexOptions.IgnoreCase)) changed=true;
                else parts.Add(part);
            }
            return changed ? new Uri(u.GetLeftPart(UriPartial.Path)+(parts.Count>0?"?"+String.Join("&",parts):"")) : u;
        }
        readonly HashSet<string> deny = new HashSet<string>(), allow = new HashSet<string>(), tls = new HashSet<string>();
        readonly Dictionary<string,List<string>> unhide = new Dictionary<string,List<string>>();
        readonly Dictionary<string,List<string>> css = new Dictionary<string,List<string>>();
        readonly Dictionary<string,List<string>> paths = new Dictionary<string,List<string>>();
        internal int Count, Skipped;
        internal const string Basic = "||doubleclick.net^\n||googlesyndication.com^\n||googleadservices.com^\n||adservice.google.com^\n||ads.yahoo.com^\n||adnxs.com^\n||cpro.baidu.com^\n||pos.baidu.com^\n||union.baidu.com^\n||gdt.qq.com^\n||ad.qq.com^\n||tanx.com^\n||alimama.cn^\n||adsrvr.org^\n||zergnet.com^\n||taboola.com^\n||outbrain.com^\n||amazon-adsystem.com^\n##.adsbygoogle\n##.ad-banner\n##.advertisement\n##.ad-container";
        static readonly Regex Domain = new Regex(@"^(?=.{3,253}$)(?:[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?\.)+[a-z]{2,63}$",RegexOptions.Compiled);
        internal static IEnumerable<string> Lines(string text)
        {
            using(var reader = new StringReader(text))
            {
                string line;
                while((line=reader.ReadLine())!=null)
                {
                    line=line.Trim();
                    if(line.Length>0 && line[0]!='!' && line[0]!='[') yield return line;
                }
            }
        }
        static void Add(Dictionary<string,List<string>> table,string host,string value)
        {
            List<string> list;
            if(!table.TryGetValue(host,out list)) table[host]=list=new List<string>();
            list.Add(value);
        }
        internal void Load(string data,bool custom)
        {
            foreach(string raw in Lines(data))
            {
                string s=raw;
                if(s.StartsWith("# ") || s=="#") continue;
                if(s.StartsWith("0.0.0.0 ") || s.StartsWith("127.0.0.1 ")) s=s.Substring(s.IndexOf(' ')).Trim();
                int i=s.IndexOf("#@#",StringComparison.Ordinal);
                bool undo=i>=0;
                if(!undo) i=s.IndexOf("##",StringComparison.Ordinal);
                if(i>=0)
                {
                    string[] domains=s.Substring(0,i).ToLowerInvariant().Split(',');
                    string selector=s.Substring(i+(undo?3:2)).Trim();
                    bool valid=domains.Length<=100 && selector.Length<=240 &&
                        Regex.IsMatch(selector,@"^[A-Za-z0-9_#.>*+~\[\]=""' ^$|-]+$") &&
                        selector.IndexOfAny(new[]{'.','#','['})>=0;
                    foreach(string d in domains) if(i!=0 && !Domain.IsMatch(d)) valid=false;
                    if(valid)
                    {
                        foreach(string d in domains) Add(undo?unhide:css,d,selector);
                        Count++; continue;
                    }
                }
                bool exception=s.StartsWith("@@||");
                if(exception) s=s.Substring(4);
                else if(s.StartsWith("||")) s=s.Substring(2);
                int slash=s.IndexOf('/');
                string host=(slash<0 ? s.TrimEnd('^') : s.Substring(0,slash)).ToLowerInvariant();
                if(!Domain.IsMatch(host) || (slash>=0 && (exception || s.IndexOfAny(new[]{'$','*','^','|','#'})>=0)))
                {
                    if(custom) throw new FormatException("不支持的规则：" + raw.Substring(0,Math.Min(raw.Length,80)));
                    Skipped++; continue;
                }
                if(slash>=0) Add(paths,host,s.Substring(slash));
                else (exception?allow:deny).Add(host);
                Count++;
            }
        }
        internal void Sites(string data,bool decrypt)
        {
            foreach(string s in Lines(data))
            {
                string host=s.ToLowerInvariant();
                if(!Domain.IsMatch(host)) throw new FormatException("请输入完整域名：" + host);
                (decrypt?tls:allow).Add(host);
            }
        }
        static IEnumerable<string> Parents(string host)
        {
            host=host.TrimEnd('.').ToLowerInvariant();
            while(host.Length>0)
            {
                yield return host;
                int dot=host.IndexOf('.');
                if(dot<0) break;
                host=host.Substring(dot+1);
            }
        }
        internal bool Bypass(string host)
        {
            foreach(string h in Parents(host)) if(allow.Contains(h)) return true;
            return false;
        }
        internal bool Inspect(string host) { return tls.Contains(host.ToLowerInvariant()) && !Bypass(host); }
        internal bool Block(string host,string path)
        {
            if(Bypass(host)) return false;
            foreach(string h in Parents(host))
            {
                if(deny.Contains(h)) return true;
                List<string> list;
                if(path!=null && paths.TryGetValue(h,out list))
                    foreach(string p in list) if(path.StartsWith(p,StringComparison.OrdinalIgnoreCase)) return true;
            }
            return false;
        }
        internal string Styles(string host)
        {
            if(Bypass(host)) return "";
            var sb=new StringBuilder();
            var excluded=new HashSet<string>();
            var parents=new List<string>(Parents(host)) { "" };
            foreach(string h in parents)
            {
                List<string> list;
                if(unhide.TryGetValue(h,out list)) excluded.UnionWith(list);
            }
            foreach(string h in parents)
            {
                List<string> list;
                if(css.TryGetValue(h,out list)) foreach(string s in list)
                {
                    if(sb.Length>262144) break;
                    if(excluded.Add(s)) sb.Append(s).Append("{display:none!important}");
                }
            }
            return sb.ToString();
        }
    }

    internal static class FilterHost
    {
        static ProxyServer server;
        static volatile UdpClient dns;
        static volatile TcpListener tcp;
        static int pending;
        static readonly Queue<string> hits=new Queue<string>();
        internal static int Total;
        internal static volatile FilterRules Active;
        internal static string Mode="";
        static readonly Task Done=Task.FromResult(0);
        static void Hit(string type,string host)
        {
            lock(hits)
            {
                Total++;
                if(hits.Count>=100) hits.Dequeue();
                hits.Enqueue(DateTime.Now.ToString("HH:mm:ss")+"    "+type+"    "+host);
            }
        }
        internal static string[] Recent() { lock(hits) return hits.ToArray(); }
        internal static void Clear() { lock(hits) { hits.Clear(); Total=0; } }
        internal static void Stop()
        {
            if(server==null && dns==null) return;
            FilterLoader.RemoveSessionCertificate();
            Active=null;
            var t=tcp; tcp=null;
            if(t!=null) t.Stop();
            var d=dns; dns=null;
            if(d!=null) d.Close();
            var p=server; server=null;
            if(p!=null) { try { if(p.ProxyRunning) p.Stop(); } finally { p.Dispose(); } }
            Mode="";
            AdGuardTray.Update();
        }
        internal static void Start(FilterRules rules,bool https,string upstream)
        {
            if(Active!=null) throw new InvalidOperationException("过滤已启动");
            if(File.Exists(FilterLoader.FileAt("trusted")))
                throw new InvalidOperationException("上次临时证书未移除，请重启管家。");
            try
            {
                var proxy=server=new ProxyServer("PcManagerLite Session","PcManagerLite Session",false,false,false);
                proxy.ReuseSocket=false;
                proxy.ForwardToUpstreamGateway=false;
                if(!proxy.CertificateManager.CreateRootCertificate(false)) throw new Exception("会话证书生成失败");
                var ep=new ExplicitProxyEndPoint(IPAddress.Loopback,18783,https);
                ep.BeforeTunnelConnectRequest+=(sender,e)=>{
                    if(rules.SkipApp(e.HttpClient.ProcessId)) { e.DecryptSsl=false; return Done; }
                    string h=e.HttpClient.Request.RequestUri.Host;
                    e.DecryptSsl=https && rules.Inspect(h);
                    if(rules.Block(h,null)) { e.DenyConnect=true; Hit("HTTPS",h); }
                    return Done;
                };
                proxy.BeforeRequest+=(sender,e)=>{
                    if(rules.SkipApp(e.HttpClient.ProcessId)) return Done;
                    Uri u=e.HttpClient.Request.RequestUri;
                    if(rules.Block(u.Host,u.PathAndQuery))
                    {
                        e.GenericResponse("",HttpStatusCode.NoContent);
                        Hit("请求",u.Host);
                    }
                    else if(rules.Privacy && !rules.Bypass(u.Host) && e.HttpClient.Request.Method=="GET")
                    {
                        Uri clean=FilterRules.Clean(u);
                        if(!Object.ReferenceEquals(clean,u))
                        {
                            e.HttpClient.Request.RequestUri=clean;
                            Hit("去追踪参数",u.Host);
                        }
                    }
                    return Done;
                };
                proxy.BeforeResponse+=async (sender,e)=>{
                    if(rules.SkipApp(e.HttpClient.ProcessId)) return;
                    var resp=e.HttpClient.Response;
                    var req=e.HttpClient.Request;
                    Uri u=req.RequestUri;
                    if(resp.StatusCode!=200 || req.Method!="GET" || resp.ContentType==null ||
                       !resp.ContentType.StartsWith("text/html",StringComparison.OrdinalIgnoreCase) ||
                       resp.ContentLength>4194304 || resp.Headers.HeaderExists("Content-Security-Policy") ||
                       resp.Headers.HeaderExists("Content-Disposition")) return;
                    string css=rules.Styles(u.Host);
                    if(css.Length==0) return;
                    byte[] body=await e.GetResponseBody();
                    if(body.Length>4194304) return;
                    int i=Encoding.ASCII.GetString(body).IndexOf("</head>",StringComparison.OrdinalIgnoreCase);
                    if(i<0) return;
                    byte[] style=Encoding.ASCII.GetBytes("<style>"+css+"</style>");
                    var buf=new byte[body.Length+style.Length];
                    Buffer.BlockCopy(body,0,buf,0,i);
                    style.CopyTo(buf,i);
                    Buffer.BlockCopy(body,i,buf,i+style.Length,body.Length-i);
                    resp.Headers.RemoveHeader("ETag");
                    resp.Headers.RemoveHeader("Content-MD5");
                    e.SetResponseBody(buf);
                    Hit("注入样式",u.Host);
                };
                proxy.AddEndPoint(ep);
                proxy.Start(false);
                if(upstream.Length>0)
                {
                    IPAddress ip;
                    if(!IPAddress.TryParse(upstream,out ip) || ip.AddressFamily!=AddressFamily.InterNetwork ||
                       IPAddress.IsLoopback(ip) || ip.Equals(IPAddress.Any)) throw new Exception("请指定非本机的上游 DNS IPv4 地址");
                    dns=new UdpClient(new IPEndPoint(IPAddress.Loopback,18553));
                    var tcpListener=tcp=new TcpListener(IPAddress.Loopback,18553);
                    tcpListener.Start(32);
                    Task.Factory.StartNew(()=>AcceptDns(tcpListener,new IPEndPoint(ip,53),rules),TaskCreationOptions.LongRunning);
                    var listener=dns;
                    Task.Factory.StartNew(()=>Listen(listener,new IPEndPoint(ip,53),rules),TaskCreationOptions.LongRunning);
                }
                if(https)
                {
                    var cert=new X509Certificate2(proxy.CertificateManager.RootCertificate.RawData);
                    FilterLoader.Save("trusted",cert.Thumbprint);
                    var store=new X509Store(StoreName.Root,StoreLocation.CurrentUser);
                    store.Open(OpenFlags.ReadWrite);
                    try { store.Add(cert); } finally { store.Close(); }
                }
                Mode="仅本机 127.0.0.1:18783"+(https?" + HTTPS":"")+(dns!=null?" + DNS":"");
                Active=rules;
                AdGuardTray.Update();
            }
            catch { Stop(); throw; }
        }
        internal static string Query(byte[] q)
        {
            if(q.Length<17 || (q[2]&248)!=0 || q[4]!=0 || q[5]!=1) return null;
            int i=12;
            var labels=new List<string>();
            while(i<q.Length && q[i]!=0)
            {
                int n=q[i++];
                if(n>63 || i+n>q.Length || i+n>266) return null;
                labels.Add(Encoding.ASCII.GetString(q,i,n));
                i+=n;
            }
            if(i+5>q.Length) return null;
            string h=String.Join(".",labels);
            return Regex.IsMatch(h,@"^[a-zA-Z0-9._-]*$") ? h : null;
        }
        static void Listen(UdpClient listener,IPEndPoint remote,FilterRules rules)
        {
            while(listener==dns)
            {
                try
                {
                    IPEndPoint source=null;
                    byte[] packet=listener.Receive(ref source);
                    var msg=new UdpReceiveResult(packet,source);
                    if(Interlocked.Increment(ref pending)>96) { Interlocked.Decrement(ref pending); continue; }
                    Answer(listener,msg,remote,rules);
                }
                catch(ObjectDisposedException) { break; }
                catch(SocketException) { if(listener==dns) Thread.Sleep(100); }
            }
        }
        static byte[] Blocked(byte[] packet,FilterRules rules)
        {
            string host=Query(packet);
            if(host==null || !rules.Block(host,null)) return null;
            int end=12;
            while(packet[end]!=0) end+=packet[end]+1;
            byte[] result=new byte[end+5];
            Buffer.BlockCopy(packet,0,result,0,result.Length);
            result[2]=(byte)(128|(packet[2]&1)); result[3]=131;
            Array.Clear(result,6,6);
            Hit("DNS",host);
            return result;
        }
        static void Answer(UdpClient listener,UdpReceiveResult msg,IPEndPoint remote,FilterRules rules)
        {
            ThreadPool.QueueUserWorkItem(delegate {
                try
                {
                    byte[] q=msg.Buffer;
                    if(Query(q)==null) return;
                    byte[] result=Blocked(q,rules);
                    if(result==null) using(var client=new UdpClient())
                    {
                        client.Client.ReceiveTimeout=3500;
                        client.Connect(remote);
                        client.Send(q,q.Length);
                        IPEndPoint source=null;
                        result=client.Receive(ref source);
                        if(result.Length<12 || result[0]!=q[0] || result[1]!=q[1] || (result[2]&128)==0) return;
                    }
                    if(listener==dns) listener.Send(result,result.Length,msg.RemoteEndPoint);
                }
                catch(SocketException) {}
                catch(ObjectDisposedException) {}
                finally { Interlocked.Decrement(ref pending); }
            });
        }
        static byte[] ReadPacket(NetworkStream stream)
        {
            int high=stream.ReadByte(),low=stream.ReadByte();
            int size=high*256+low;
            if(high<0 || low<0 || size<12) throw new IOException();
            var data=new byte[size];
            for(int i=0;i<size;)
            {
                int n=stream.Read(data,i,size-i);
                if(n==0) throw new IOException();
                i+=n;
            }
            return data;
        }
        static void WritePacket(NetworkStream stream,byte[] data)
        {
            stream.WriteByte((byte)(data.Length>>8));
            stream.WriteByte((byte)data.Length);
            stream.Write(data,0,data.Length);
        }
        static void AcceptDns(TcpListener listener,IPEndPoint remote,FilterRules rules)
        {
            while(listener==tcp)
            {
                try
                {
                    var client=listener.AcceptTcpClient();
                    if(Interlocked.Increment(ref pending)>96) { Interlocked.Decrement(ref pending); client.Close(); continue; }
                    ThreadPool.QueueUserWorkItem(delegate {
                        try
                        {
                            using(client)
                            {
                                client.ReceiveTimeout=client.SendTimeout=3500;
                                var stream=client.GetStream();
                                var query=ReadPacket(stream);
                                if(Query(query)==null) return;
                                var answer=Blocked(query,rules);
                                if(answer==null) using(var upstream=new TcpClient())
                                {
                                    upstream.ReceiveTimeout=upstream.SendTimeout=3500;
                                    if(!upstream.ConnectAsync(remote.Address,remote.Port).Wait(3500)) return;
                                    WritePacket(upstream.GetStream(),query);
                                    answer=ReadPacket(upstream.GetStream());
                                    if(answer[0]!=query[0] || answer[1]!=query[1] || (answer[2]&128)==0) return;
                                }
                                if(listener==tcp) WritePacket(stream,answer);
                            }
                        }
                        catch(IOException) {}
                        catch(AggregateException) {}
                        catch(SocketException) {}
                        catch(ObjectDisposedException) {}
                        finally { Interlocked.Decrement(ref pending); }
                    });
                }
                catch(SocketException) { if(listener==tcp) Thread.Sleep(100); }
                catch(ObjectDisposedException) { break; }
                catch(InvalidOperationException) { break; }
            }
        }
    }

    internal sealed class FilterDialog : Form
    {
        readonly TabControl tabs=new TabControl { Dock=DockStyle.Fill };
        readonly Label status=new Label { Dock=DockStyle.Fill, TextAlign=System.Drawing.ContentAlignment.MiddleLeft };
        readonly CheckBox https=new CheckBox {Text="指定站点 HTTPS 内容过滤",AutoSize=true};
        readonly CheckBox startup=new CheckBox { Text="登录自启守护",AutoSize=true };
        readonly CheckBox refresh=new CheckBox {Text="启动过滤时更新超过 7 天的订阅",AutoSize=true};
        readonly CheckBox privacy=new CheckBox {Text="去追踪参数",AutoSize=true};
        readonly CheckBox basic=new CheckBox {Text="基础规则",AutoSize=true};
        readonly CheckBox subscriptions=new CheckBox {Text="订阅规则",AutoSize=true};
        readonly TextBox dns=new TextBox {Width=140};
        readonly TextBox probe=new TextBox {Width=315};
        readonly TextBox custom,white,sites,urls,log,apps;
        readonly Button toggle=Ui.CreateButton("启动过滤",true);
        readonly Button update=Ui.CreateButton("更新订阅",false);
        readonly Button save=Ui.CreateButton("保存",false);
        readonly System.Windows.Forms.Timer timer=new System.Windows.Forms.Timer { Interval=800 };
        bool busy;
        TextBox Page(string name,string hint,string value)
        {
            var p=new TabPage(name){ Padding=new Padding(12),BackColor=System.Drawing.Color.White };
            var box=new TextBox { Multiline=true,Dock=DockStyle.Fill,AcceptsReturn=true,ScrollBars=ScrollBars.Vertical,
                MaxLength=1000000,Text=value.Replace("\r","").Replace("\n","\r\n") };
            p.Controls.Add(box);
            p.Controls.Add(new Label { Text=hint,Dock=DockStyle.Top,Height=48 });
            tabs.TabPages.Add(p);
            return box;
        }
        FlowLayoutPanel Row(Control host,params Control[] items)
        {
            var row=new FlowLayoutPanel { Dock=DockStyle.Fill,WrapContents=false };
            foreach(var item in items) { item.Margin=new Padding(4,6,8,2); row.Controls.Add(item); }
            host.Controls.Add(row);
            return row;
        }
        public FilterDialog()
        {
            Text="电脑管家 Lite  ·  广告过滤";
            StartPosition=FormStartPosition.CenterParent;
            Font=System.Drawing.SystemFonts.MessageBoxFont;
            MinimumSize=new System.Drawing.Size(810,570);
            ClientSize=new System.Drawing.Size(854,594);
            var layout=new TableLayoutPanel { Dock=DockStyle.Fill,ColumnCount=1,RowCount=7,Padding=new Padding(16) };
            Controls.Add(layout);
            foreach(int h in new[]{36,34,58,0,44,44,54}) layout.RowStyles.Add(new RowStyle(h==0?SizeType.Percent:SizeType.Absolute,h==0?100:h));
            layout.Controls.Add(status);
            string flags=FilterLoader.Read("flags");
            startup.Checked=AdGuardTray.Enabled;
            refresh.Checked=flags.Contains("R");
            privacy.Checked=flags.Contains("T");
            basic.Checked=!flags.Contains("B");
            subscriptions.Checked=flags.Contains("S");
            https.Checked=flags.Contains("H");
            dns.Text=FilterLoader.Read("dns");
            Row(layout,basic,subscriptions,https,privacy);
            Row(layout,new Label {Text="上游 DNS（可空）",AutoSize=true},dns,new Label {AutoSize=true,Text="填写后监听 127.0.0.1:18553（TCP/UDP），不改网卡。代理端口 18783。\n勾选登录自启后点击保存。托盘可暂停或退出，自动启动不解密 HTTPS。"});
            layout.Controls.Add(tabs);
            custom=Page("自定义规则","每行一条，可填域名、||example.org/ads/、@@||example.org^ 或 example.org##.ad-banner。\n域名含子域，路径按前缀匹配。支持类、ID、属性、组合选择器和 #@# 例外。",FilterLoader.Read("rules"));
            white=Page("放行域名","每行一个完整域名，包含其子域。放行优先于拦截，也跳过网页修改。",FilterLoader.Read("white"));
            sites=Page("HTTPS 站点","每行一个精确主机名，不含子域。仅在开启 HTTPS 内容过滤后解密这些站点。\n请勿添加银行、支付、登录等敏感站点。其他 HTTPS 连接仅判断域名。",FilterLoader.Read("sites"));
            apps=Page("排除应用","每行一个进程名，例如 chrome.exe。代理跳过这些程序，DNS 无法区分进程。\n去追踪参数仅处理可见 GET 请求中的 utm_source、fbclid 等常见参数。",FilterLoader.Read("apps"));
            urls=Page("订阅来源","每行一个 HTTPS 规则地址，点击更新后替换本地缓存。仅解析支持的文本规则，不运行远程脚本。\n预填基础、中文、隐私保护三项，可自行删改。",File.Exists(FilterLoader.FileAt("urls"))?FilterLoader.Read("urls"):
                "https://filters.adtidy.org/extension/chromium/filters/2.txt\nhttps://filters.adtidy.org/extension/chromium/filters/224.txt\nhttps://filters.adtidy.org/extension/chromium/filters/3.txt");
            log=Page("过滤记录","最近 100 次命中与样式注入，仅保存在内存。样式注入不代表页面一定有广告。","");
            log.ReadOnly=true;
            var check=Ui.CreateButton("检查规则",false);
            var clear=Ui.CreateButton("清空记录",false);
            Row(layout,probe,check,clear);
            Row(layout,toggle,save,update,refresh,startup);
            var result=new Label {Dock=DockStyle.Fill, Text="仅处理主动连接 127.0.0.1:18783 的应用，不修改系统代理、Clash 或网卡 DNS。"};
            layout.Controls.Add(result);
            check.Click+=delegate { Run(delegate {
                Uri u=new Uri(probe.Text.Contains("://")?probe.Text:"https://"+probe.Text);
                var r=BuildRules();
                result.Text=r.Bypass(u.Host)?"白名单放行":r.Block(u.Host,null)?"域名拦截":
                    (u.Scheme=="https" && (!https.Checked || !r.Inspect(u.Host)))?"域名放行，未启用该站内容过滤":
                    r.Block(u.Host,u.PathAndQuery)?"路径拦截":"请求放行"+(r.Styles(u.Host).Length>0?"，有候选隐藏样式":"");
            }); };
            clear.Click+=delegate { FilterHost.Clear(); RefreshStats(); };
            save.Click+=delegate { Run(delegate { var r=BuildRules(); SaveSettings(); result.Text="已保存，可用 "+r.Count+" 条，跳过 "+r.Skipped+" 条。"; }); };
            toggle.Click+=async delegate {
                if(FilterHost.Active==null && subscriptions.Checked && refresh.Checked &&
                    File.GetLastWriteTimeUtc(FilterLoader.FileAt("cache"))<DateTime.UtcNow.AddDays(-7))
                {
                    if(!await UpdateLists(result)) return;
                }
                Run(delegate {
                if(FilterHost.Active!=null) { FilterHost.Stop(); result.Text="已停止。"; }
                else
                {
                    var r=BuildRules();
                    if(https.Checked && String.IsNullOrWhiteSpace(sites.Text)) throw new Exception("请先填写 HTTPS 站点。");
                    if(https.Checked && MessageBox.Show(this,
                       (https.Checked?"将信任临时根证书并解密指定站点的 HTTPS 内容，停止时移除。请勿使用敏感站点。\n":"")+
                       "若管家异常退出，请重新打开管家移除临时证书。继续吗？","启动过滤",MessageBoxButtons.YesNo,MessageBoxIcon.Warning,MessageBoxDefaultButton.Button2)!=DialogResult.Yes) return;
                    SaveSettings();
                    FilterHost.Start(r,https.Checked,dns.Text.Trim());
                    result.Text="仅处理显式接入的流量，不会接管系统或 Clash。停止后可修改规则。";
                }
                RefreshStats();
            }); };
            update.Click+=async delegate { await UpdateLists(result); };
            startup.CheckedChanged+=delegate {
                if (FilterHost.Active==null) { result.Text="点击保存或启动过滤以应用自启设置。自动守护不解密 HTTPS。"; return; }
                Run(delegate { AdGuardTray.SetEnabled(startup.Checked); result.Text=AdGuardTray.Enabled?"已启用登录自启守护。":"已关闭登录自启守护。"; });
            };
            timer.Tick+=delegate { RefreshStats(); };
            FormClosing+=delegate(object sender,FormClosingEventArgs e) { if(busy && e.CloseReason==CloseReason.UserClosing) e.Cancel=true; };
            FormClosed+=delegate { timer.Dispose(); };
            timer.Start(); RefreshStats();
        }
        async Task<bool> UpdateLists(Label result)
        {
                busy=true; RefreshStats(); result.Text="正在下载并校验规则…";
                string sources=urls.Text;
                try
                {
                    string summary=await Task.Run(()=>Download(sources));
                    subscriptions.Checked=true;
                    result.Text=summary+"。点击保存或启动生效。";
                    return true;
                }
                catch(Exception ex) { result.Text="更新失败，保留原缓存。可取消自动更新使用旧规则。"+ex.GetBaseException().Message; return false; }
                finally { busy=false; RefreshStats(); }
        }
        void Run(Action action)
        {
            try { UseWaitCursor=true; action(); }
            catch(Exception ex) { MessageBox.Show(this,ex.GetBaseException().Message,"广告过滤"); }
            finally { UseWaitCursor=false; }
        }
        void RefreshStats()
        {
            var r=FilterHost.Active;
            status.Text=r==null?"广告过滤已停止":FilterHost.Mode+"    "+r.Count+" 条规则    跳过 "+r.Skipped+" 条    命中与样式注入 "+FilterHost.Total+" 次";
            toggle.Text=r==null?"启动过滤":"停止过滤";
            toggle.Enabled=!busy;
            foreach(Control c in new Control[]{basic,https,subscriptions,dns,save,update,custom,white,sites,urls,privacy,apps,refresh}) c.Enabled=r==null && !busy;
            string lines=String.Join(Environment.NewLine,FilterHost.Recent());
            if(log.Text!=lines) { log.Text=lines; log.SelectionStart=lines.Length; log.ScrollToCaret(); }
        }
        FilterRules BuildRules()
        {
            return Parse(basic.Checked,subscriptions.Checked,custom.Text,white.Text,sites.Text,apps.Text,privacy.Checked);
        }
        internal static FilterRules SavedRules()
        {
            string flags=FilterLoader.Read("flags");
            return Parse(!flags.Contains("B"),flags.Contains("S"),FilterLoader.Read("rules"),FilterLoader.Read("white"),
                         FilterLoader.Read("sites"),FilterLoader.Read("apps"),flags.Contains("T"));
        }
        static FilterRules Parse(bool basicOn,bool subsOn,string customText,string whiteText,string sitesText,string appsText,bool privacyOn)
        {
            var r=new FilterRules();
            if(basicOn) r.Load(FilterRules.Basic,true);
            if(subsOn)
            {
                if(!File.Exists(FilterLoader.FileAt("cache"))) throw new Exception("请先更新订阅。");
                r.Load(FilterLoader.Read("cache"),false);
            }
            r.Load(customText,true);
            r.Sites(whiteText,false);
            r.Sites(sitesText,true);
            r.Exclude(appsText);
            r.Privacy=privacyOn;
            return r;
        }
        void SaveSettings()
        {
            FilterLoader.Save("apps",apps.Text);
            FilterLoader.Save("flags",(refresh.Checked?"R":"")+(privacy.Checked?"T":"")+(basic.Checked?"":"B")+(subscriptions.Checked?"S":"")+(https.Checked?"H":""));
            FilterLoader.Save("rules",custom.Text);
            FilterLoader.Save("white",white.Text);
            FilterLoader.Save("sites",sites.Text);
            FilterLoader.Save("urls",urls.Text);
            FilterLoader.Save("dns",dns.Text.Trim());
            AdGuardTray.SetEnabled(startup.Checked);
        }
        static string Download(string sources)
        {
            var data=new StringBuilder();
            var r=new FilterRules();
            foreach(string url in FilterRules.Lines(sources))
            {
                Uri u=new Uri(url);
                if(u.Scheme!="https" || u.UserInfo!="") throw new Exception("仅支持 HTTPS 地址");
                var req=(HttpWebRequest)WebRequest.Create(u);
                req.Timeout=req.ReadWriteTimeout=30000;
                req.AutomaticDecompression=DecompressionMethods.GZip|DecompressionMethods.Deflate;
                using(var resp=(HttpWebResponse)req.GetResponse())
                using(var reader=new StreamReader(resp.GetResponseStream()))
                {
                    if(resp.ResponseUri.Scheme!="https") throw new Exception("订阅重定向不安全");
                    int start=data.Length, count=r.Count;
                    var buf=new char[16384];
                    int n;
                    while((n=reader.Read(buf,0,buf.Length))>0)
                    {
                        if(data.Length+n>48000000) throw new Exception("订阅过大");
                        data.Append(buf,0,n);
                    }
                    r.Load(data.ToString(start,data.Length-start),false);
                    if(count==r.Count) throw new Exception("没有可用规则："+u.Host);
                    data.AppendLine();
                }
            }
            if(r.Count==0) throw new Exception("请填写订阅地址");
            FilterLoader.Save("cache",data.ToString());
            return "已更新 "+r.Count+" 条，跳过 "+r.Skipped+" 条";
        }
    }
}
