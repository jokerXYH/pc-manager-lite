using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows.Forms;

namespace PcManagerLite
{
    internal sealed class GlobalHosts
    {
        const string Marker = "# PcManagerLite.AdHosts.";
        const string Begin = "\r\n" + Marker + "begin ";
        const string End = Marker + "end\r\n";
        const int Limit = 3000;
        static readonly Encoding Bytes = Encoding.GetEncoding(28591);
        static readonly Regex Domain = new Regex(@"^(?=.{3,253}$)(?:[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?\.)+[a-z]{2,63}$");
        readonly string path;
        readonly string original;
        readonly string outside;
        readonly HashSet<string> occupied = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        internal readonly SortedSet<string> Current = new SortedSet<string>(StringComparer.Ordinal);
        internal static string SystemPath { get { return Path.Combine(Environment.SystemDirectory, @"drivers\etc\hosts"); } }
        internal const string Defaults = @"ad.doubleclick.net
adclick.g.doubleclick.net
googleads.g.doubleclick.net
pubads.g.doubleclick.net
securepubads.g.doubleclick.net
stats.g.doubleclick.net
pagead2.googlesyndication.com
pagead.googlesyndication.com
tpc.googlesyndication.com
adservice.google.com
www.googleadservices.com
ads.yahoo.com
ads.adthrive.com
ads.pubmatic.com
ib.adnxs.com
secure.adnxs.com
c.amazon-adsystem.com
aax.amazon-adsystem.com
cdn.taboola.com
widgets.outbrain.com
adserver.snapads.com
ads-api.twitter.com
ads.linkedin.com
ads.reddit.com
ads.youtube.com
mobads.baidu.com
mobads-logs.baidu.com
cpro.baidu.com
pos.baidu.com
eclick.baidu.com
adsclick.qq.com
adsmind.gdtimg.com
qzs.gdtimg.com
v.gdt.qq.com
mi.gdt.qq.com
p.gdt.qq.com
t.gdt.qq.com
c.gdt.qq.com
pgdt.gtimg.cn
pgdt.ugdtimg.com
ad.qq.com
adse.ximalaya.com
ad.xiaomi.com
api.ad.xiaomi.com
sdkconfig.ad.xiaomi.com
adash.m.taobao.com
adashx.m.taobao.com
atanx.alicdn.com
p.tanx.com
ope.tanx.com
ad.163.com
adimg.163.com
ad.sina.com.cn
d1.sina.com.cn
ad.video.weibocdn.com
ad.huajiao.com
ads.service.kugou.com
adstats.tencentmusic.com
ad.m.iqiyi.com
ad.api.3g.youku.com
ad.mobile.youku.com";
        static string Hash(string text)
        {
            using (var sha = SHA256.Create())
                return BitConverter.ToString(sha.ComputeHash(Bytes.GetBytes(text))).Replace("-", "");
        }
        static string Read(string file)
        {
            var info = new FileInfo(file);
            if (!info.Exists || info.Length > 8388608 || (info.Attributes & FileAttributes.ReparsePoint) != 0 ||
                (info.Directory.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new IOException("hosts 缺失、过大或为链接，未修改。");
            string text = Bytes.GetString(File.ReadAllBytes(file));
            if (text.IndexOf('\0') >= 0) throw new IOException("暂不支持此 hosts 编码。");
            return text;
        }
        internal GlobalHosts(string file)
        {
            path = file;
            original = outside = Read(path);
            int a = original.IndexOf(Begin, StringComparison.Ordinal);
            if (a >= 0)
            {
                int start = a + Begin.Length;
                int b = original.IndexOf(End, start, StringComparison.Ordinal);
                if (b < start + 66 || original.Substring(start + 64,2) != "\r\n") throw Damaged();
                string block = original.Substring(start + 66, b - start - 66);
                if (Hash(block) != original.Substring(start,64)) throw Damaged();
                foreach (string line in block.Split('\n'))
                    if (line.StartsWith("0.0.0.0 ",StringComparison.Ordinal)) Current.Add(line.Substring(8).Trim());
                if (Current.Count == 0 || Body(Current) != block) throw Damaged();
                outside = original.Remove(a,b + End.Length - a);
            }
            if (outside.Contains(Marker)) throw Damaged();
            foreach (string line in outside.Split('\n'))
            {
                string[] fields = line.Split('#')[0].Split(new char[]{' ','\t','\r'},StringSplitOptions.RemoveEmptyEntries);
                for (int i=1; i<fields.Length; i++) occupied.Add(fields[i].TrimEnd('.'));
            }
        }
        static Exception Damaged()
        {
            return new IOException("管家规则区被外部修改或不完整，已停止写入。请检查 hosts 中的 PcManagerLite.AdHosts 标记。");
        }
        static string Body(IEnumerable<string> domains)
        {
            var b = new StringBuilder();
            foreach (string name in domains)
                b.Append("0.0.0.0 ").Append(name).Append("\r\n:: ").Append(name).Append("\r\n");
            return b.ToString();
        }
        internal SortedSet<string> Preview(string text, string exceptions, out int skipped)
        {
            var result = new SortedSet<string>(StringComparer.Ordinal);
            var allow = new FilterRules();
            allow.Sites(exceptions,false);
            skipped = 0;
            foreach (string raw in text.Split('\n'))
            {
                string name = raw.Trim().ToLowerInvariant();
                if (name.Length==0 || name.StartsWith("#") || name.StartsWith("!")) continue;
                if (name.StartsWith("||") && name.EndsWith("^")) name=name.Substring(2,name.Length-3);
                if (!Domain.IsMatch(name) || name.EndsWith(".local") || name.EndsWith(".localhost") ||
                    name.EndsWith(".lan") || name.EndsWith(".internal") || name.EndsWith(".arpa"))
                    throw new FormatException("只允许完整的公网域名，每行一个。请检查 " + raw.Substring(0,Math.Min(raw.Length,60)));
                if (occupied.Contains(name) || allow.Bypass(name)) { skipped++; continue; }
                result.Add(name);
                if (result.Count > Limit) throw new FormatException("为控制系统解析开销，最多启用 3000 个精确域名。");
            }
            return result;
        }
        internal void Apply(SortedSet<string> domains)
        {
            string next = outside;
            if (domains.Count > 0)
            {
                string body = Body(domains);
                next += Begin + Hash(body) + "\r\n" + body + End;
            }
            if (next.Length>8388608) throw new IOException("hosts 内容过大，未修改。");
            if (Read(path)!=original) throw new IOException("hosts 已变化，请重新打开预览。");
            if (next==original) return;
            string temp = path + ".pcm-" + Guid.NewGuid().ToString("N");
            string backup = temp + ".bak";
            try
            {
                using (var f = new FileStream(temp,FileMode.CreateNew,FileAccess.Write,FileShare.None))
                {
                    byte[] data = Bytes.GetBytes(next);
                    f.Write(data,0,data.Length);
                    f.Flush(true);
                }
                if (Read(temp)!=next || Read(path)!=original) throw new IOException("写入前校验失败，请重新打开预览。");
                File.Replace(temp,path,backup);
                if (Read(backup)!=original || Read(path)!=next)
                    throw new IOException("检测到并发改动，请核对备份 " + backup);
                File.Delete(backup);
            }
            finally { if (File.Exists(temp)) File.Delete(temp); }
        }
    }

    internal sealed class GlobalHostsDialog : Form
    {
        readonly TextBox rules = new TextBox { Multiline=true, ScrollBars=ScrollBars.Vertical, Dock=DockStyle.Fill, WordWrap=false, MaxLength=500000 };
        readonly TextBox allow = new TextBox { Multiline=true, ScrollBars=ScrollBars.Vertical, Dock=DockStyle.Fill, WordWrap=false, MaxLength=500000 };
        readonly Label state = new Label { Dock=DockStyle.Fill, TextAlign=ContentAlignment.MiddleLeft };
        readonly Button remove = Ui.CreateButton("关闭并撤销",false);
        readonly Button apply = Ui.CreateButton("预览并启用",true);
        GlobalHosts hosts;
        internal GlobalHostsDialog()
        {
            Text="电脑管家 Lite  ·  全局广告拦截";
            Font=SystemFonts.MessageBoxFont;
            StartPosition=FormStartPosition.CenterParent;
            MinimumSize=new Size(690,490);
            ClientSize=new Size(760,540);
            var layout=new TableLayoutPanel { Dock=DockStyle.Fill, Padding=new Padding(18), ColumnCount=2, RowCount=6 };
            Controls.Add(layout);
            layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent,60));
            layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent,40));
            foreach (int h in new[]{35,56,28,0,52,46})
                layout.RowStyles.Add(new RowStyle(h==0?SizeType.Percent:SizeType.Absolute,h==0?100:h));
            layout.Controls.Add(state,0,0);
            layout.SetColumnSpan(state,2);
            var note=new Label { Dock=DockStyle.Fill,Text="通过 Windows hosts 按完整域名拦截，所有使用系统解析的应用均生效。重启后保留，退出管家仍有效。\n无需登录自启或启动代理。应用自带 DNS、远端代理解析和同域广告可能绕过。" };
            layout.Controls.Add(note,0,1);
            layout.SetColumnSpan(note,2);
            layout.Controls.Add(new Label {Text="待拦截域名 · 每行一个，不自动包含子域",Dock=DockStyle.Fill},0,2);
            layout.Controls.Add(new Label {Text="放行域名 · 包含其子域",Dock=DockStyle.Fill},1,2);
            layout.Controls.Add(rules,0,3);
            layout.Controls.Add(allow,1,3);
            var help=new Label {Dock=DockStyle.Fill,Text="仅改动管家标记区，已存在的域名自动跳过。不会修改代理、Clash、网卡或证书。\n放行列表初始读取代理过滤白名单。应用时将放行项从本次拦截列表移除。"};
            layout.Controls.Add(help,0,4);
            layout.SetColumnSpan(help,2);
            var buttons=new FlowLayoutPanel {Dock=DockStyle.Fill,WrapContents=false};
            layout.Controls.Add(buttons,0,5);
            layout.SetColumnSpan(buttons,2);
            var reset=Ui.CreateButton("载入推荐",false);
            var open=Ui.CreateButton("查看生效项",false);
            foreach (Button b in new[]{apply,remove,reset,open}) { b.Width=128; buttons.Controls.Add(b); }
            apply.Click+=delegate { Change(false); };
            remove.Click+=delegate { Change(true); };
            reset.Click+=delegate { rules.Lines=GlobalHosts.Defaults.Replace("\r","").Split('\n'); };
            open.Click+=delegate { if(hosts!=null) rules.Text=String.Join(Environment.NewLine,hosts.Current); };
            Load+=delegate { Reload(); };
        }
        void Reload()
        {
            try
            {
                hosts=new GlobalHosts(GlobalHosts.SystemPath);
                int count=hosts.Current.Count;
                state.Text=count==0?"未启用  ·  请先预览推荐列表":"已启用  ·  "+count+" 个域名  ·  重启后持续生效";
                rules.Text=count==0?GlobalHosts.Defaults.Replace("\r","").Replace("\n",Environment.NewLine):String.Join(Environment.NewLine,hosts.Current);
                allow.Text=FilterLoader.Read("white");
                remove.Enabled=count>0;
                apply.Text=count==0?"预览并启用":"预览并更新";
            }
            catch(Exception ex) { state.Text=ex.Message; apply.Enabled=remove.Enabled=false; }
        }
        void Change(bool off)
        {
            try
            {
                int skipped=0;
                var next=off?new SortedSet<string>():hosts.Preview(rules.Text,allow.Text,out skipped);
                if (!off && next.Count==0) throw new Exception("无可用域名。要关闭拦截，请点“关闭并撤销”。");
                var add=new SortedSet<string>(next); add.ExceptWith(hosts.Current);
                var del=new SortedSet<string>(hosts.Current); del.ExceptWith(next);
                if (add.Count+del.Count==0) { state.Text="没有变化，当前拦截 "+next.Count+" 个域名。跳过 "+skipped+" 条。"; return; }
                using(var preview=new Form { Text="确认更改 Windows hosts",ClientSize=new Size(568,398),StartPosition=FormStartPosition.CenterParent,MinimizeBox=false })
                {
                    var list=new TextBox {Dock=DockStyle.Fill,Multiline=true,ReadOnly=true,ScrollBars=ScrollBars.Vertical,WordWrap=false};
                    var text=new StringBuilder();
                    foreach(string d in add) text.AppendLine("+  "+d);
                    foreach(string d in del) text.AppendLine("-  "+d);
                    list.Text=text.ToString();
                    var ok=Ui.CreateButton(off?"确认撤销":"确认应用",true);
                    ok.Dock=DockStyle.Bottom;
                    ok.DialogResult=DialogResult.OK;
                    preview.Controls.Add(list);
                    preview.Controls.Add(new Label {Dock=DockStyle.Top,Height=48,Text="新增 "+add.Count+" 个，移除 "+del.Count+" 个，跳过 "+skipped+" 条。将对本机所有用户生效。\n请确认列表中没有代理节点或订阅域名。关闭此窗口可取消。"});
                    preview.Controls.Add(ok);
                    if(preview.ShowDialog(this)!=DialogResult.OK) return;
                }
                hosts.Apply(next);
                Reload();
                if(off && apply.Enabled) state.Text="已撤销管家规则，已有连接和应用 DNS 缓存可能稍后才更新。";
            }
            catch(Exception ex) { MessageBox.Show(this,ex.Message,Text,MessageBoxButtons.OK,MessageBoxIcon.Warning); }
        }
    }
}
