using System;
using System.Diagnostics;
using System.IO;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows.Automation;

namespace TrackpadForceClick
{
    internal static partial class WarmChecks
    {
        [DllImport("user32.dll")] private static extern IntPtr SendMessageTimeout(IntPtr h,uint m,IntPtr w,IntPtr l,uint flags,uint timeout,out IntPtr result);
        private static void ActivateOwnCaption(IntPtr window)
        {
            if(Native.GetForegroundWindow()==window)return;
            IntPtr prior=Native.GetForegroundWindow();
            uint activePid;
            GetWindowThreadProcessId(prior,out activePid);
            if (prior!=IntPtr.Zero && activePid!=0) using (var active=Process.GetProcessById((int)activePid))
                if(active.ProcessName=="LockApp"||active.ProcessName=="LogonUI") throw new InvalidOperationException("Desktop locked");
            var work=System.Windows.Forms.Screen.FromHandle(window).WorkingArea;
            Native.SetWindowPos(window,new IntPtr(-1),work.Left+25,work.Top+35,
                Math.Min(1800,work.Width-50),Math.Min(1050,work.Height-70),0x10);
            SetForegroundWindow(window);
            if(Native.GetForegroundWindow()==window)return;
            Native.Rect b; Native.GetWindowRect(window,out b);
            for(int y=b.Top+10;y<b.Top+90;y+=6)
            for(int x=b.Left+100;x<b.Right-160;x+=50)
            {
                var point=new Point(x,y);
                if(Native.GetAncestor(Native.WindowFromPhysicalPoint(point),2)!=window)continue;
                IntPtr hit,l=new IntPtr((y<<16) | (x&0xffff));
                if(SendMessageTimeout(window,0x84,IntPtr.Zero,l,2,80,out hit)==IntPtr.Zero || hit.ToInt32()!=2)continue;
                if(!NoKeysDown())throw new InvalidOperationException("Mouse/modifier in use");
                Point previous; Native.GetPhysicalCursorPos(out previous);
                try
                {
                    if(!SetPhysicalCursorPos(x,y))throw new InvalidOperationException("Unable to target caption");
                    Point actual; Native.GetPhysicalCursorPos(out actual);
                    if(actual!=point || Native.GetAncestor(Native.WindowFromPhysicalPoint(point),2)!=window)
                        throw new InvalidOperationException("Caption obstructed");
                    mouse_event(2,0,0,0,UIntPtr.Zero); mouse_event(4,0,0,0,UIntPtr.Zero);
                    Wait(delegate{return Native.GetForegroundWindow()==window;},900,"Owned caption did not activate");
                }
                finally { Point actual; if(Native.GetPhysicalCursorPos(out actual)&&actual==point&&NoKeysDown())SetPhysicalCursorPos(previous.X,previous.Y); }
                return;
            }
            // Explorer's WinUI title bar can report HTCLIENT even on its drag area.
            // UIA focus on the owned window activates no shell item or command.
            if (NoKeysDown())
            {
                try { AutomationElement.FromHandle(window).SetFocus(); } catch (InvalidOperationException) { }
                var wait = Stopwatch.StartNew();
                while (wait.ElapsedMilliseconds < 350 && Native.GetForegroundWindow() != window)
                { System.Windows.Forms.Application.DoEvents(); System.Threading.Thread.Sleep(8); }
                if (Native.GetForegroundWindow() == window) return;
            }
            throw new InvalidOperationException("Could not activate the owned fixture without affecting another window");
        }

        internal static void RunShellItems(int pid, bool controlPanelOnly = false)
        {
            SetProcessDPIAware();
            WarmPeek.Prepare(Preview.PeekPath());
            using (var runner=Process.GetProcessById(pid))
            using (var fixture=new FolderFixture())
            {
                if(runner.ProcessName!="PowerToys.Peek.UI") throw new ArgumentException("Expected resident Peek");
                fixture.Open(false,false);
                string original=Path.GetDirectoryName(fixture.FilePath);
                dynamic desktop = null;
                dynamic shell = Activator.CreateInstance(Type.GetTypeFromProgID("Shell.Application"));
                string desktopIdentity = shell.NameSpace(0).Self.Path;
                try
                {
                    // Open only the namespace parent in our newly created Explorer.
                    // Selecting these icons never invokes their Open verb.
                    fixture.Browser.Navigate("shell:Desktop");
                    Wait(delegate {
                        try {
                            dynamic folder=fixture.Browser.Document.Folder;
                            foreach(dynamic it in folder.Items())
                                if(string.Equals((string)it.Path,"::{645FF040-5081-101B-9F08-00AA002F954E}",StringComparison.OrdinalIgnoreCase))
                                {desktop=folder; return true;}
                        } catch(COMException) { }
                        return false;
                    },4000,"Recycle Bin icon is not enumerated in our Desktop-namespace view");
                    desktopIdentity=desktop.Self.Path;
                    string panelIdentity = "::{26EE0668-A00A-44D7-9371-BEB064C98683}";
                    foreach (string identity in controlPanelOnly ? new[] { panelIdentity } :
                        new[] { "::{645FF040-5081-101B-9F08-00AA002F954E}", panelIdentity })
                    {
                        ProtectOtherPreviews();
                        if (!string.Equals((string)fixture.Browser.Document.Folder.Self.Path,desktopIdentity,StringComparison.OrdinalIgnoreCase))
                            throw new InvalidOperationException("The owned Explorer view has changed");
                        object candidate=null;
                        foreach(dynamic it in desktop.Items())
                            if(string.Equals((string)it.Path,identity,StringComparison.OrdinalIgnoreCase)) { candidate=it; break; }
                        var shellItem=ShellPreviewItem.FromFolderItem(candidate);
                        if(shellItem==null || !shellItem.NativeOnly)throw new InvalidOperationException("Expected a real virtual item: "+identity);
                        string label=shellItem.DisplayName;
                        ActivateOwnCaption(fixture.Hwnd);
                        fixture.Focus(candidate,label);
                        var origin=ExplorerActivation.CaptureDown();
                        var target=origin==null ? null : origin.CaptureTarget();
                        if (target==null || !target.ExplorerFromPointer || target.Foreground!=fixture.Hwnd || ShellSelection.Read(target)!="" ||
                            target.ResolvedItem==null || !target.ResolvedItem.NativeOnly ||
                            !string.Equals(target.ResolvedItem.NativeIdentity,identity,StringComparison.OrdinalIgnoreCase))
                            throw new InvalidOperationException("Could not verify exact selected native identity");
                        int callbacks=0;
                        var session=Preview.TryOpen(target,Console.WriteLine,delegate { ++callbacks; });
                        if(session==null)throw new InvalidOperationException("Shell item preview request rejected");
                        try
                        {
                            IntPtr hwnd=IntPtr.Zero;
                            Wait(delegate {hwnd=VisiblePeek(pid);return hwnd!=IntPtr.Zero && WarmPeek.TitleMatches(Title(hwnd),label); },
                                5000,"Resident did not display "+label);
                            if(!session.UsedResident || session.ProcessId!=pid || callbacks!=1)throw new InvalidOperationException("Bad preview ownership");
                            // Verify loaded content, not just a changed title. Do not log
                            // Recycle Bin contents or the user's item counts/file sizes.
                            bool hasInfo=false;
                            Wait(delegate {
                                var root=AutomationElement.FromHandle(hwnd);
                                foreach(AutomationElement node in root.FindAll(TreeScope.Descendants,Condition.TrueCondition))
                                {
                                    string name=node.Current.Name ?? "";
                                    if(name.Contains("文件类型") || name.Contains("项目类型") || name.Contains("系统文件夹") ||
                                        name.IndexOf("Item type",StringComparison.OrdinalIgnoreCase)>=0 ||
                                        name.IndexOf("File type",StringComparison.OrdinalIgnoreCase)>=0)
                                    {hasInfo=true; return true;}
                                }
                                return false;
                            },3600,"Shell item title appeared but preview information not verified: "+label);
                            Console.WriteLine("Verified resident preview: {0}, information visible={1}, PID={2}",label,hasInfo,pid);
                        }
                        finally {session.Close();}
                        Wait(delegate{return VisiblePeek(pid)==IntPtr.Zero;},1600,"Release did not hide the owned shell preview");
                    }
                }
                finally
                {
                    if(string.Equals((string)fixture.Browser.Document.Folder.Self.Path,desktopIdentity,StringComparison.OrdinalIgnoreCase))
                    {
                        fixture.Browser.Navigate(original);
                        Wait(delegate{return string.Equals((string)fixture.Browser.Document.Folder.Self.Path,original,StringComparison.OrdinalIgnoreCase);},
                            1800,"Could not restore the disposable Explorer fixture");
                    }
                }
                if(runner.HasExited)throw new InvalidOperationException("Resident exited");
            }
        }
    }
}
