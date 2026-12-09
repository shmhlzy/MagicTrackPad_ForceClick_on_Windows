using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Automation;
using System.Windows.Forms;

namespace TrackpadForceClick
{
    internal static class DesktopPressChecks
    {
        private static int tests;
        private static void Check(bool ok,string message)
        {
            if(!ok) throw new InvalidOperationException("Desktop first press: "+message);
            ++tests;
        }

        // Reduced key frames of the user's 17:11:05 physical press. The monitor
        // observed a single valid finger and zero cursor displacement throughout.
        private static PadFrame Frame(int p,bool down)
        {
            return new PadFrame { Device=new IntPtr(4),Button=down,Count=1,Id=2,Valid=true,
                Pressure=p,X=1000,Y=900,Bluetooth=true,ReportedSlots=1 };
        }

        internal static int Run()
        {
            tests=0;
            IntPtr desktop=new IntPtr(51),list=new IntPtr(52),original=new IntPtr(61),foreign=new IntPtr(71);
            var point=new Point(408,231);
            var source=new PreviewTarget {Foreground=desktop,Hit=list,Desktop=true,DesktopFromPointer=true,
                Point=point,ForegroundAtDown=original};
            var normal=new PreviewTarget {Foreground=desktop,Hit=list,Desktop=true,Point=point};
            var origin=new ExplorerActivation(desktop,true,original,point);
            var gesture=new Gesture();
            Check(gesture.UpdateAt(Frame(64,true),160,18,point.X,point.Y,0)==GestureAction.Down,"first observed down");
            Check(gesture.UpdateAt(Frame(70,true),160,18,point.X,point.Y,11)==GestureAction.None,"foreground becomes NULL");
            Check(gesture.UpdateAt(Frame(164,true),160,18,point.X,point.Y,236)==GestureAction.Deep,"first physical deep");
            IntPtr seenForeground=IntPtr.Zero;
            var resolved=origin.CaptureTarget(delegate { return null; },delegate(IntPtr prior){seenForeground=prior;return source;});
            Check(resolved==source && seenForeground==original,"physical desktop resolves immediately despite foreground=NULL");
            Check(origin.CaptureTarget(delegate { return normal; },delegate(IntPtr prior){return source;})==source,
                "retain the physical desktop view even if foreground drops only after deep detection");
            Check(Preview.AllowsDesktopForeground(original,IntPtr.Zero,false),"activation gap is valid");
            Check(Preview.AllowsDesktopForeground(original,original,false),"original foreground is allowed");
            Check(!Preview.AllowsDesktopForeground(original,foreign,false),"unrelated focus transfer cancels");
            Check(!Preview.CanShareDesktop(source,null),"no shared toggle with NULL foreground");
            Check(!Preview.CanShareDesktop(source,new PreviewTarget {Foreground=foreign,Hit=list,Point=point}),"do not toggle a foreign foreground");
            Check(!Preview.CanShareDesktop(source,normal),"an unselected or stale selection cannot use resident");
            source.DesktopItemSelected=true;
            Check(Preview.CanShareDesktop(source,normal),"verified item on actual foreground desktop can use resident");
            Check(!Preview.CanShareDesktop(source,new PreviewTarget {Desktop=true,Hit=new IntPtr(988),Point=point}),"wrong hit window");
            Check(!Preview.CanShareDesktop(source,new PreviewTarget {Desktop=true,Hit=list,Point=new Point(420,231)}),"wrong hit item position");
            Check(gesture.UpdateAt(Frame(253,true),160,18,point.X,point.Y,500)==GestureAction.None,"first deep remains held past 360 ms");
            Check(gesture.UpdateAt(Frame(141,true),160,18,point.X,point.Y,1237)==GestureAction.DeepRelease,"actual easing threshold");
            Check(gesture.UpdateAt(Frame(36,false),160,18,point.X,point.Y,1316)==GestureAction.Up,"actual physical release");
            origin=new ExplorerActivation(desktop,true,desktop,point);
            int fallback=0;
            var second=origin.CaptureTarget(delegate{return normal;},delegate(IntPtr p){fallback++;return source;});
            Check(second==source && fallback==1 && Preview.CanShareDesktop(second,normal),
                "a verified foreground desktop still uses the resident Peek after physical capture");
            fallback=0;
            var other=new ExplorerActivation(foreign,false,foreign,point);
            Check(other.CaptureTarget(delegate{return null;},delegate(IntPtr p){fallback++;return source;})==null && fallback==0,
                "Explorer press cannot claim an unrelated desktop item");
            source.Point=new Point(point.X+20,point.Y);
            Check(origin.CaptureTarget(delegate{return null;},delegate(IntPtr p){return source;})==null,"moved cursor cannot claim desktop");
            var hit=ShellPreviewItem.FromNames("same",typeof(DesktopPressChecks).Assembly.Location,null);
            var stale=ShellPreviewItem.FromNames("same",typeof(Int32).Assembly.Location,null);
            var virtualA=ShellPreviewItem.FromNames("same",null,"::{645FF040-5081-101B-9F08-00AA002F954E}");
            var virtualB=ShellPreviewItem.FromNames("same",null,"::{20D04FE0-3AEA-1069-A2D8-08002B30309D}");
            Check(!ShellSelection.SameDesktopIdentity(hit,stale),"equal displayed file names from different roots never prove identity");
            Check(ShellSelection.SameDesktopIdentity(virtualA,virtualA) && !ShellSelection.SameDesktopIdentity(virtualA,virtualB),
                "virtual items need the same shell identity even when their display names agree");
            Check(!ShellSelection.SameDesktopIdentity(hit,virtualA),"a filesystem item and virtual shell item cannot be confused");
            Check(!ShellSelection.SameDesktopIdentity(ShellPreviewItem.FromNames("same",null,null),ShellPreviewItem.FromNames("same",null,null)),
                "an unverified native display name cannot authorize a selection");
            source.Point=point;
            Check(ShellPreviewItem.Bind(source,virtualA)==String.Empty && !Preview.CanShareDesktop(source,null),
                "a virtual icon has no private file path or shared activation while foreground is NULL");
            Check(ShellPreviewItem.Bind(source,hit)==hit.FilePath && !Preview.CanShareDesktop(source,null),
                "a confirmed physical file is usable by explicit path while foreground remains NULL");
            CheckCanceledResolution(source,hit);
            return tests;
        }

        private static void CheckCanceledResolution(PreviewTarget target,ShellPreviewItem verified)
        {
            int invoked=0;
            using(var entered=new ManualResetEvent(false))
            using(var allow=new ManualResetEvent(false))
            using(var finished=new ManualResetEvent(false))
            {
                var prep=new PreviewPreparation(target,false,
                    delegate(PreviewTarget t,AutomationElement unused,out SelectionIssue issue) {
                        entered.Set(); allow.WaitOne(1600);
                        issue=SelectionIssue.None;
                        string path=ShellPreviewItem.Bind(t,verified); finished.Set();return path;
                    },delegate {return true;});
                var session=new PreviewSession(null,null,null);
                try {
                    session.StartSelection(target,prep,delegate{invoked++;});
                    Wait(delegate{return entered.WaitOne(0);},1500,"Desktop resolution did not start.");
                    session.Close();allow.Set();
                    Wait(delegate{return finished.WaitOne(0);},1500,"Desktop resolution did not finish.");
                    Application.DoEvents();
                    Check(invoked==0,"late desktop hit after physical release cannot launch a preview");
                }
                finally{allow.Set();session.Close();}
            }
        }

        private delegate bool EnumProc(IntPtr hwnd,IntPtr param);
        [DllImport("user32.dll")] private static extern bool EnumWindows(EnumProc f,IntPtr p);
        [DllImport("user32.dll",CharSet=CharSet.Unicode)] private static extern IntPtr FindWindowEx(IntPtr parent,IntPtr after,string cls,string title);
        [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hwnd,out int pid);
        [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(IntPtr h,int a,out uint v,int size);
        [DllImport("shell32.dll",CharSet=CharSet.Unicode)] private static extern void SHChangeNotify(int change,uint flags,string path,IntPtr unused);

        private static bool ExistingVisiblePeek()
        {
            var pids=new HashSet<int>();
            foreach(var p in Process.GetProcessesByName("PowerToys.Peek.UI"))using(p)pids.Add(p.Id);
            bool visible=false;
            EnumWindows(delegate(IntPtr h,IntPtr _){
                int pid; uint cloaked;
                GetWindowThreadProcessId(h,out pid);
                if(pids.Contains(pid) && Native.IsWindowVisible(h) && Native.ClassName(h)=="WinUIDesktopWin32WindowClass" &&
                    (DwmGetWindowAttribute(h,14,out cloaked,4)!=0 || cloaked==0))visible=true;
                return !visible;
            },IntPtr.Zero);
            return visible;
        }

        private static IntPtr DesktopList()
        {
            IntPtr match=IntPtr.Zero;
            EnumWindows(delegate(IntPtr h,IntPtr _){
                string cls=Native.ClassName(h); if (cls!="WorkerW" && cls!="Progman") return true;
                var view=FindWindowEx(h,IntPtr.Zero,"SHELLDLL_DefView",null);
                if(view!=IntPtr.Zero)match=FindWindowEx(view,IntPtr.Zero,"SysListView32",null);
                return match==IntPtr.Zero;
            },IntPtr.Zero);
            return match;
        }

        private static void Wait(Func<bool> ready,int ms,string why)
        {
            var clock=Stopwatch.StartNew();
            while(!ready()){
                if(clock.ElapsedMilliseconds>ms)throw new TimeoutException(why);
                Application.DoEvents(); Thread.Sleep(18);
            }
        }

        // Uses a coordinate argument only. It never moves the real pointer, changes
        // the selection, activates Explorer, or prints names of any non-fixture items.
        private static string PathAtIcon(AutomationElement item,IntPtr current,out bool unselected)
        {
            unselected=false;
            var r=item.Current.BoundingRectangle; if(r.IsEmpty||r.Width<2||r.Height<2)return null;
            for(int iy=1;iy<=4;iy++)for(int ix=1;ix<=4;ix++){
                var at=new Point((int)(r.Left+r.Width*ix/5),(int)(r.Top+r.Height*iy/5));
                var target=Preview.DesktopSurfaceAt(at,current);
                if(target==null)continue;
                SelectionIssue issue;
                string read=ShellSelection.Read(target,null,out issue);
                if(!String.IsNullOrEmpty(read) && String.Equals(item.Current.Name,target.SelectedDisplayName,StringComparison.OrdinalIgnoreCase)){
                    unselected=!target.DesktopItemSelected; return read;
                }
            }
            return null;
        }

        internal static void Probe()
        {
            if(ExistingVisiblePeek())throw new InvalidOperationException("A user Peek is visible; left untouched.");
            string dir=Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
            string stem="TrackpadPeek-test-"+Guid.NewGuid().ToString("N");
            string path=Path.Combine(dir,stem+".txt");
            var list=DesktopList();
            if(list==IntPtr.Zero)throw new InvalidOperationException("No shell desktop view");
            using(var create=new FileStream(path,FileMode.CreateNew,FileAccess.Write,FileShare.Read))
            using(var writer=new StreamWriter(create))writer.WriteLine("Trackpad Peek desktop first-press verification.");
            try {
                SHChangeNotify(2,0x0005,path,IntPtr.Zero);
                var root=AutomationElement.FromHandle(list);
                var cond=new OrCondition(new PropertyCondition(AutomationElement.NameProperty,stem),
                    new PropertyCondition(AutomationElement.NameProperty,Path.GetFileName(path)));
                AutomationElement item=null;
                Wait(delegate{item=root.FindFirst(TreeScope.Descendants,cond);return item!=null;},6500,"Temporary desktop item was not published.");
                object sel=item.GetCurrentPropertyValue(SelectionItemPattern.IsSelectedProperty,true);
                if(!(sel is bool)|| (bool)sel)throw new InvalidOperationException("The controlled new item was not independently verified as unselected");
                IntPtr other=Native.GetForegroundWindow();
                bool unselected;
                string resolved=PathAtIcon(item,other,out unselected);
                if(String.Equals(path,resolved,StringComparison.OrdinalIgnoreCase) && unselected) {
                    Console.WriteLine("Shell hit: matched the exact unselected temporary desktop item without foreground or pointer changes.");
                } else {
                    if(resolved!=null)throw new InvalidOperationException("Desktop hit returned wrong selection.");
                    bool verified=false;
                    var elements=root.FindAll(TreeScope.Children,new PropertyCondition(
                        AutomationElement.ControlTypeProperty,ControlType.ListItem));
                    foreach(AutomationElement candidate in elements){
                        if(candidate.Current.IsOffscreen || Object.Equals(candidate.GetCurrentPropertyValue(SelectionItemPattern.IsSelectedProperty,true),true))continue;
                        var candidatePath=PathAtIcon(candidate,Native.GetForegroundWindow(),out unselected);
                        if(unselected && !String.IsNullOrEmpty(candidatePath) && (File.Exists(candidatePath)||Directory.Exists(candidatePath))){
                            verified=true; break;
                        }
                    }
                    Console.WriteLine(verified
                        ? "Fixture was covered. Separately verified the production UIA/Shell hit resolver on an unselected exposed icon, without selecting or opening it."
                        : "Fixture covered and no unselected icon could be verified at a visible point. Actual UIA hit lookup remains unverified for this run.");
                    // Explicitly supply only our controlled file to the visible part.
                    resolved=path;
                }
                if(ExistingVisiblePeek())throw new InvalidOperationException("An existing user preview appeared; skipped launch");
                var session=Preview.OpenFileForTest(resolved,Preview.PeekPath(),Console.WriteLine);
                try {
                    Wait(delegate{return session.WindowHandle!=IntPtr.Zero && Native.IsWindowVisible(session.WindowHandle);},15000,"Private preview did not become visible.");
                    var hwnd=session.WindowHandle;
                    if(!Native.OwnedBy(hwnd,session.ProcessId))throw new InvalidOperationException("Preview identity mismatch");
                    var win=AutomationElement.FromHandle(hwnd);
                    Wait(delegate{return win.Current.Name.IndexOf(stem,StringComparison.OrdinalIgnoreCase)>=0 ||
                        win.FindFirst(TreeScope.Descendants,cond)!=null;},2400,"Private preview did not identify the test file.");
                    using(var own=Process.GetProcessById(session.ProcessId)){
                        var keepHandle=own.Handle;
                        session.Close(); Wait(delegate{return own.HasExited;},6000,"The controlled preview did not close");
                    }
                    Console.WriteLine("Explicit-path Peek displayed the verified fixture and closed only its own PID.");
                } finally{session.Close();}
            } finally{
                File.Delete(path);SHChangeNotify(4,0x0005,path,IntPtr.Zero);
            }
        }
    }
}
