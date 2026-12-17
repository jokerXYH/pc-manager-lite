using System;
using System.IO;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

namespace PcManagerLite
{
    internal static class AdGuardTray
    {
        const string Key=@"Software\Microsoft\Windows\CurrentVersion\Run";
        const string Name="PcManagerLiteFilter";
        const string Signal=@"Local\PcManagerLite.Filter.Show";
        static NotifyIcon icon;
        static ContextMenuStrip menu;
        static EventWaitHandle signal;
        static RegisteredWaitHandle registered;
        static Form host;
        static FilterDialog dialog;
        static bool quitting;
        static string Exe { get { return FilterLoader.FileAt("PcManagerFilter.exe"); } }
        internal static bool Enabled
        {
            get
            {
                using(var k=Registry.CurrentUser.OpenSubKey(Key))
                    return k!=null && String.Equals(k.GetValue(Name) as string,"\""+Exe+"\" --guard",StringComparison.OrdinalIgnoreCase) && File.Exists(Exe);
            }
        }
        internal static void SetEnabled(bool enabled)
        {
            if(!enabled && !Enabled) return;
            if(enabled)
            {
#if !FILTER_GUARD
                Directory.CreateDirectory(FilterLoader.Dir);
                using(var s=typeof(AdGuardTray).Assembly.GetManifestResourceStream("PcManagerFilter.exe"))
                {
                    string tmp=FilterLoader.FileAt(Guid.NewGuid().ToString("N")+".tmp");
                    try
                    {
                        using(var file=new FileStream(tmp,FileMode.CreateNew,FileAccess.Write)) s.CopyTo(file);
                        if(File.Exists(Exe)) File.Replace(tmp,Exe,null);
                        else File.Move(tmp,Exe);
                    }
                    finally { if(File.Exists(tmp)) File.Delete(tmp); }
                }
#endif
            }
            using(var k=Registry.CurrentUser.CreateSubKey(Key))
            {
                if(enabled) k.SetValue(Name,"\""+Exe+"\" --guard");
                else k.DeleteValue(Name,false);
            }
        }
        internal static bool Attach(Form owner)
        {
            bool created;
            signal=new EventWaitHandle(false,EventResetMode.AutoReset,Signal,out created);
            if(!created) { signal.Dispose(); signal=null; return false; }
            host=owner;
            IntPtr handle=host.Handle;
            registered=ThreadPool.RegisterWaitForSingleObject(signal,delegate {
                try { host.BeginInvoke((Action)Show); } catch(InvalidOperationException) {}
            },null,Timeout.Infinite,false);
            FilterLoader.RemoveSessionCertificate();
            Application.ApplicationExit+=delegate {
                quitting=true;
                registered.Unregister(null);
                signal.Dispose();
                if(icon!=null) { icon.Visible=false; icon.Dispose(); menu.Dispose(); }
                FilterHost.Stop();
            };
#if !FILTER_GUARD
            host.FormClosing+=delegate(object sender,FormClosingEventArgs args) {
                if(!quitting && args.CloseReason==CloseReason.UserClosing && FilterHost.Active!=null)
                {
                    args.Cancel=true;
                    host.Hide();
                    icon.ShowBalloonTip(2500,"广告过滤仍在运行","从托盘打开管家或退出守护。",ToolTipIcon.Info);
                }
            };
#endif
            return true;
        }
        internal static void Open(Form owner)
        {
            if(host==null && !Attach(owner))
            {
                using(var other=EventWaitHandle.OpenExisting(Signal)) other.Set();
                return;
            }
            Show();
        }
        static void Show()
        {
            if(dialog!=null) { dialog.Activate(); return; }
            using(var window=new FilterDialog())
            {
                dialog=window;
                try { if(host.Visible) window.ShowDialog(host); else window.ShowDialog(); }
                finally { dialog=null; }
            }
        }
        internal static void Update()
        {
            if(host==null || quitting) return;
            if(icon==null)
            {
                menu=new ContextMenuStrip();
                menu.Items.Add("广告过滤设置",null,delegate { Show(); });
                var pause=menu.Items.Add("暂停守护",null,delegate {
                    if(FilterHost.Active==null) Resume();
                    else FilterHost.Stop();
                });
                menu.Opening+=delegate { pause.Enabled=dialog==null; pause.Text=FilterHost.Active==null?"恢复守护":"暂停守护"; };
#if !FILTER_GUARD
                menu.Items.Add("打开电脑管家",null,delegate { host.Show(); host.WindowState=FormWindowState.Normal; host.Activate(); });
#endif
                menu.Items.Add("退出本次守护",null,delegate {
                    if(dialog!=null) { dialog.Close(); if(!dialog.IsDisposed && dialog.Visible) return; }
                    quitting=true;
                    Application.Exit();
                });
                icon=new NotifyIcon { Icon=System.Drawing.Icon.ExtractAssociatedIcon(Application.ExecutablePath),ContextMenuStrip=menu };
                icon.DoubleClick+=delegate { Show(); };
            }
            icon.Text=FilterHost.Active==null?"电脑管家 Lite · 守护已暂停":"电脑管家 Lite · 本地过滤中";
            icon.Visible=true;
        }
        static void Resume()
        {
            try
            {
                var rules=FilterDialog.SavedRules();
                FilterHost.Start(rules,false,FilterLoader.Read("dns").Trim());
            }
            catch(Exception ex)
            {
                Update();
                icon.ShowBalloonTip(5000,"守护未启动，点击托盘检查设置",ex.GetBaseException().Message,ToolTipIcon.Warning);
            }
        }
#if FILTER_GUARD
        [STAThread]
        static void Main(string[] args)
        {
            AppDomain.CurrentDomain.AssemblyResolve+=FilterLoader.Resolve;
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            using(var owner=new Form { ShowInTaskbar=false })
            {
                if(!Attach(owner)) return;
                Resume();
                Application.Run(new ApplicationContext());
            }
        }
#endif
    }
#if FILTER_GUARD
    internal static class AppPaths
    {
        internal static string DataDirectory { get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"PcManagerLite"); } }
    }
    internal static class Ui
    {
        internal static Button CreateButton(string text,bool primary)
        {
            return new Button { Text=text,Width=106,Height=30,UseVisualStyleBackColor=true };
        }
    }
#endif
}
