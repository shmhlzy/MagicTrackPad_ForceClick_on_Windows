using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Automation;
using System.Windows.Forms;

namespace TrackpadForceClick
{
    // Interactive only. The fixture protects pre-existing Explorer and Peek windows.
    internal static partial class WarmChecks
    {
        private delegate bool WindowVisitor(IntPtr hwnd, IntPtr param);
        [DllImport("user32.dll")] private static extern bool EnumWindows(WindowVisitor callback, IntPtr param);
        [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint pid);
        [DllImport("user32.dll")] private static extern void keybd_event(byte key, byte scan, uint flags, UIntPtr extra);
        [DllImport("user32.dll")] private static extern void mouse_event(uint flags, uint x, uint y, uint data, UIntPtr extra);
        [DllImport("user32.dll")] private static extern bool SetPhysicalCursorPos(int x, int y);
        [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr hwnd);
        [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(IntPtr hwnd, int attribute, out uint value, int size);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowText(IntPtr hwnd, StringBuilder text, int length);

        private static IntPtr VisiblePeek(int pid)
        {
            IntPtr window = IntPtr.Zero;
            EnumWindows(delegate(IntPtr hwnd, IntPtr param) {
                uint actual, cloaked;
                GetWindowThreadProcessId(hwnd, out actual);
                if (actual != pid || !Native.IsWindowVisible(hwnd) || Native.ClassName(hwnd) != "WinUIDesktopWin32WindowClass") return true;
                if (DwmGetWindowAttribute(hwnd, 14, out cloaked, 4) == 0 && cloaked != 0) return true;
                window = hwnd;
                return false;
            }, IntPtr.Zero);
            return window;
        }

        private static void ProtectOtherPreviews()
        {
            foreach (var p in Process.GetProcessesByName("PowerToys.Peek.UI"))
                using (p) if (VisiblePeek(p.Id) != IntPtr.Zero) throw new InvalidOperationException("A preview is already visible. Leaving it untouched.");
        }

        private static void Wait(Func<bool> condition, int timeout, string reason)
        {
            var watch = Stopwatch.StartNew();
            do { Application.DoEvents(); if (condition()) return; Thread.Sleep(5); } while (watch.ElapsedMilliseconds < timeout);
            throw new TimeoutException(reason);
        }

        private static string Title(IntPtr hwnd)
        {
            var s = new StringBuilder(1024); GetWindowText(hwnd, s, s.Capacity); return s.ToString();
        }

        private static bool NoKeysDown()
        {
            foreach (int key in new [] { 1,2,4,16,17,18,91,92 }) if (Native.GetAsyncKeyState(key)<0) return false;
            return true;
        }

        // Use a GUID file name and require that exact visible preview before sending Escape.
        private static bool OwnFileShown(IntPtr window, string stem)
        {
            if (Title(window).IndexOf(stem, StringComparison.OrdinalIgnoreCase)>=0) return true;
            var root=AutomationElement.FromHandle(window);
            foreach (AutomationElement item in root.FindAll(TreeScope.Descendants,Condition.TrueCondition))
                if ((item.Current.Name??"").IndexOf(stem,StringComparison.OrdinalIgnoreCase)>=0) return true;
            return false;
        }

        private sealed class FolderFixture : IDisposable
        {
            private readonly string dir = Path.Combine(Path.GetTempPath(), "trackpad-peek-check-"+Guid.NewGuid().ToString("N"));
            private readonly HashSet<IntPtr> prior = new HashSet<IntPtr>();
            private Point previous, placed;
            private bool moved;
            private IntPtr originalForeground;
            private uint originalForegroundPid;
            internal bool IsFolder;
            private string memberFile;
            internal string FilePath, Stem;
            internal IntPtr Hwnd;
            internal dynamic Browser;

            internal void Open(bool selectFolder = false, bool focusFixture = true)
            {
                ProtectOtherPreviews();
                Wait(NoKeysDown,3500,"Mouse or modifier remains down; no test window opened.");
                originalForeground=Native.GetForegroundWindow();
                GetWindowThreadProcessId(originalForeground,out originalForegroundPid);
                Directory.CreateDirectory(dir);
                Stem="peekbench_"+Guid.NewGuid().ToString("N").Substring(0,12);
                IsFolder=selectFolder;
                FilePath=Path.Combine(dir,selectFolder ? Stem : Stem+".txt");
                if (selectFolder)
                {
                    Directory.CreateDirectory(FilePath);
                    memberFile = Path.Combine(FilePath,"fixture.txt");
                    File.WriteAllText(memberFile,Stem);
                }
                else File.WriteAllText(FilePath,Stem+"\r\nTrackpad Peek benchmark.");
                dynamic shell=Activator.CreateInstance(Type.GetTypeFromProgID("Shell.Application"));
                foreach (dynamic browser in shell.Windows()) prior.Add(new IntPtr((int)browser.HWND));
                Process.Start(new ProcessStartInfo("explorer.exe","/n,/select,\""+FilePath+"\""){UseShellExecute=true}).Dispose();
                Wait(delegate {
                    foreach (dynamic browser in shell.Windows())
                    {
                        IntPtr h=new IntPtr((int)browser.HWND);
                        if(prior.Contains(h)) continue;
                        try {
                            if(!string.Equals((string)browser.Document.Folder.Self.Path,dir,StringComparison.OrdinalIgnoreCase)) continue;
                            Hwnd=h; Browser=browser;
                            if ((int)browser.Document.SelectedItems().Count == 1 &&
                                string.Equals((string)browser.Document.SelectedItems().Item(0).Path,FilePath,StringComparison.OrdinalIgnoreCase)) return true;
                            var item=browser.Document.Folder.ParseName(Path.GetFileName(FilePath));
                            browser.Document.SelectItem(item,1|4|8|16);
                        } catch(COMException) { }
                    }
                    return false;
                },6500,"Could not find a new Explorer window selecting the unique fixture.");
                if (focusFixture) Focus();
            }

            internal void Focus(object shellItem = null, string shellDisplayName = null)
            {
                // Move only our new window to a compact predictable position.
                // Existing floating tools often occupy the middle of the primary display.
                var screen=Screen.FromHandle(originalForeground);
                foreach (var candidate in Screen.AllScreens)
                    if (!candidate.Bounds.IntersectsWith(screen.Bounds)) { screen=candidate; break; }
                var work=screen.WorkingArea;
                Native.SetWindowPos(Hwnd,new IntPtr(-1),work.Left+25,work.Top+35,
                    Math.Min(1800,work.Width-50),Math.Min(1050,work.Height-70),0x10);
                Thread.Sleep(150);
                dynamic doc=Browser.Document;
                dynamic intended=shellItem ?? doc.Folder.ParseName(Path.GetFileName(FilePath));
                doc.SelectItem(intended,1|4|8|16);
                AutomationElement root=AutomationElement.FromHandle(Hwnd), item=null;
                Wait(delegate {
                    foreach(AutomationElement q in root.FindAll(TreeScope.Descendants,new OrCondition(
                        new PropertyCondition(AutomationElement.ControlTypeProperty,ControlType.ListItem),
                        new PropertyCondition(AutomationElement.ControlTypeProperty,ControlType.DataItem))))
                        if (shellItem == null ? (q.Current.Name??"").StartsWith(Stem,StringComparison.OrdinalIgnoreCase) :
                            string.Equals(q.Current.Name,shellDisplayName,StringComparison.OrdinalIgnoreCase) &&
                            object.Equals(q.GetCurrentPropertyValue(SelectionItemPattern.IsSelectedProperty,true),true))
                        {item=q;return true;}
                    return false;
                },2000,"Selected file UI Automation item missing");
                if(Native.GetForegroundWindow()!=Hwnd)
                {
                    uint active;
                    GetWindowThreadProcessId(Native.GetForegroundWindow(),out active);
                    using(var foregroundProcess=Process.GetProcessById((int)active)){
                        Console.WriteLine("Foreground before fixture activation: "+foregroundProcess.ProcessName);
                        if(foregroundProcess.ProcessName=="LockApp" || foregroundProcess.ProcessName=="LogonUI") throw new InvalidOperationException("Desktop is locked.");
                    }
                    SetForegroundWindow(Hwnd);
                    if(Native.GetForegroundWindow()!=Hwnd)
                        Native.SetWindowPos(Hwnd,new IntPtr(-1),0,0,0,0,0x13);
                    try {item.SetFocus();}catch(InvalidOperationException){}
                }
                System.Windows.Point point;
                if(!item.TryGetClickablePoint(out point))
                {
                    var r=item.Current.BoundingRectangle; point=new System.Windows.Point(r.X+r.Width/2,r.Y+r.Height/2);
                }
                var p=new Point((int)point.X,(int)point.Y);
                // Explorer's Details view often gives the entire row as its clickable
                // rectangle. Use an exposed part of that same UIA item when a floating
                // tool covers its center.
                var row=System.Windows.Rect.Intersect(item.Current.BoundingRectangle,root.Current.BoundingRectangle);
                if(!row.IsEmpty)
                {
                    for(int i=0;i<24;i++) {
                        var alternative=new Point((int)(row.Left+row.Width*(i+0.5)/24),(int)(row.Top+row.Height/2));
                        if(Native.GetAncestor(Native.WindowFromPhysicalPoint(alternative),2)!=Hwnd)continue;
                        var e=AutomationElement.FromPoint(new System.Windows.Point(alternative.X,alternative.Y));
                        bool onItem=false;
                        for(int j=0;e!=null&&j<6;j++,e=TreeWalker.RawViewWalker.GetParent(e))
                            if((e.Current.ControlType==ControlType.ListItem || e.Current.ControlType==ControlType.DataItem) &&
                                (e.Current.Name??"").StartsWith(Stem,StringComparison.OrdinalIgnoreCase)){onItem=true;break;}
                        if(onItem){p=alternative;break;}
                    }
                }
                IntPtr hitRoot=Native.GetAncestor(Native.WindowFromPhysicalPoint(p),2);
                if(hitRoot!=Hwnd || !NoKeysDown()) {
                    Native.Rect bounds;Native.GetWindowRect(Hwnd,out bounds);
                    uint other;GetWindowThreadProcessId(hitRoot,out other);
                    throw new InvalidOperationException(string.Format("Temporary item at ({0},{1}) obstructed by {2} PID {3}, keys up={4}; own window bounds={5},{6},{7},{8}, UIA root={9}, row={10}.",
                        p.X,p.Y,Native.ClassName(hitRoot),other,NoKeysDown(),bounds.Left,bounds.Top,bounds.Right,bounds.Bottom,root.Current.BoundingRectangle,item.Current.BoundingRectangle));
                }
                if(!moved) Native.GetPhysicalCursorPos(out previous);
                if(!SetPhysicalCursorPos(p.X,p.Y)) throw new InvalidOperationException("Cannot target test file.");
                moved=true; placed=p;
                if(Native.GetForegroundWindow()!=Hwnd)
                {
                    if (shellItem != null) throw new InvalidOperationException("A system item may not be clicked to activate a test window.");
                    Point verify;
                    if(!Native.GetPhysicalCursorPos(out verify) || verify!=p || Native.GetAncestor(Native.WindowFromPhysicalPoint(verify),2)!=Hwnd || !NoKeysDown())
                        throw new InvalidOperationException("Cannot activate the fixture without clicking another window.");
                    mouse_event(2,0,0,0,UIntPtr.Zero); mouse_event(4,0,0,0,UIntPtr.Zero);
                    Wait(delegate{return Native.GetForegroundWindow()==Hwnd;},900,"Temporary window did not activate after clicking its own exposed file.");
                }
                Native.SetWindowPos(Hwnd,new IntPtr(-2),0,0,0,0,0x13);
                PreviewTarget target=Preview.Capture();
                if(target==null || target.Foreground!=Hwnd) throw new InvalidOperationException("Foreground/point left our Explorer.");
            }

            public void Dispose()
            {
                Point p;
                if(moved && Native.GetPhysicalCursorPos(out p) && p==placed && NoKeysDown()) SetPhysicalCursorPos(previous.X,previous.Y);
                if(Browser!=null && !prior.Contains(Hwnd))
                {
                    try
                    {
                        if(string.Equals((string)Browser.Document.Folder.Self.Path,dir,StringComparison.OrdinalIgnoreCase))
                        {
                            if (Native.GetForegroundWindow()==Hwnd && Native.IsWindowVisible(originalForeground) &&
                                Native.OwnedBy(originalForeground,(int)originalForegroundPid) && NoKeysDown())
                                SetForegroundWindow(originalForeground);
                            Browser.Quit();
                        }
                    }
                    catch(COMException) { }
                }
                if (IsFolder)
                {
                    if (memberFile!=null && File.Exists(memberFile)) File.Delete(memberFile);
                    if (FilePath!=null && Directory.Exists(FilePath) && Directory.GetFileSystemEntries(FilePath).Length==0) Directory.Delete(FilePath);
                }
                else if(FilePath!=null && File.Exists(FilePath)) File.Delete(FilePath);
                if(Directory.Exists(dir) && Directory.GetFileSystemEntries(dir).Length==0) Directory.Delete(dir);
            }
        }

        private static void Key(byte key, bool up) { keybd_event(key,0,up?2u:0u,UIntPtr.Zero); }

        private static void ExistingKeyboard(FolderFixture fixture,int pid,bool testBusy)
        {
            fixture.Focus();
            ProtectOtherPreviews();
            PreviewTarget beforeKeyboard=Preview.Capture();
            var watch=Stopwatch.StartNew();
            Key(17,false); Key(32,false); Key(32,true); Key(17,true);
            IntPtr window=IntPtr.Zero;
            Wait(delegate { window=VisiblePeek(pid);return window!=IntPtr.Zero; },3200,"No resident preview appeared after the configured Ctrl+Space.");
            long visible=watch.ElapsedMilliseconds;
            Wait(delegate {return OwnFileShown(window,fixture.Stem);},1800,"Resident preview did not show our test file.");
            Console.WriteLine("Keyboard Ctrl+Space -> visible {0} ms; file verified {1} ms; runner PID {2}",visible,watch.ElapsedMilliseconds,pid);
            try {
                if(testBusy)
                {
                    // A manually opened preview is never a target for gesture-session cleanup.
                    var overlapping=Preview.TryOpen(beforeKeyboard,Console.WriteLine,null);
                    var wait=Stopwatch.StartNew();
                    while(wait.ElapsedMilliseconds<180){Application.DoEvents();Thread.Sleep(5);}
                    if(overlapping!=null) overlapping.Close();
                    if(VisiblePeek(pid)!=window) throw new InvalidOperationException("Existing manual preview was lost");
                }
            }
            finally {
                if(Native.GetForegroundWindow()!=window || !NoKeysDown()) throw new InvalidOperationException("Focus changed; no global Escape sent.");
                Key(27,false); Key(27,true);
                Wait(delegate{return VisiblePeek(pid)==IntPtr.Zero;},2000,"Our keyboard preview did not hide.");
            }
        }

        private enum ReleaseAt { Visible, BeforeDispatch, AfterDispatch }

        private static string FolderMetadata(IntPtr window)
        {
            // Examine only the verified fixture preview's descendant elements. Keep
            // the target name check separate from its content to catch file-only views.
            var root = AutomationElement.FromHandle(window);
            foreach (AutomationElement node in root.FindAll(TreeScope.Descendants,Condition.TrueCondition))
            {
                string name = node.Current.Name ?? "";
                if (name.IndexOf("文件夹",StringComparison.Ordinal)>=0 ||
                    name.IndexOf("folder",StringComparison.OrdinalIgnoreCase)>=0 ||
                    name.IndexOf("修改日期",StringComparison.Ordinal)>=0 ||
                    name.IndexOf("Date modified",StringComparison.OrdinalIgnoreCase)>=0)
                    return name;
            }
            return null;
        }

        private static void Gesture(FolderFixture fixture,int pid,ReleaseAt releaseAt)
        {
            fixture.Focus();
            ProtectOtherPreviews();
            var target=Preview.Capture();
            if(target==null || target.Foreground!=fixture.Hwnd) throw new InvalidOperationException("Fixture lost focus before gesture.");
            var preparation=Preview.Prepare(target);
            var thumbTime=Stopwatch.StartNew();
            while(thumbTime.ElapsedMilliseconds<115){Application.DoEvents();Thread.Sleep(4);}
            if(!ShellSelection.SameSource(target) || !string.Equals(ShellSelection.Read(target),fixture.FilePath,StringComparison.OrdinalIgnoreCase)){
                Point actual;Native.GetPhysicalCursorPos(out actual);
                Console.WriteLine("Fixture validation: fore={0}/{1} hit={2} delta={3},{4} focusType={5} selectedCount={6}",
                    Native.ClassName(Native.GetForegroundWindow()),Native.GetForegroundWindow()==target.Foreground,
                    Native.ClassName(Native.WindowFromPhysicalPoint(actual)),actual.X-target.Point.X,actual.Y-target.Point.Y,
                    AutomationElement.FocusedElement.Current.ControlType.ProgrammaticName,(int)fixture.Browser.Document.SelectedItems().Count);
                var ptElement=AutomationElement.FromPoint(new System.Windows.Point(actual.X,actual.Y));
                for(int i=0;i<6 && ptElement!=null;i++,ptElement=TreeWalker.RawViewWalker.GetParent(ptElement)){
                    var selected=ptElement.GetCurrentPropertyValue(SelectionItemPattern.IsSelectedProperty,true);
                    Console.WriteLine("UIA {0}: {1}, name matches fixture={2}, selected={3}",i,ptElement.Current.ControlType.ProgrammaticName,
                        (ptElement.Current.Name??"").StartsWith(fixture.Stem,StringComparison.OrdinalIgnoreCase),selected is bool?selected.ToString():"unset");
                }
                var src=typeof(ShellSelection);var flags=System.Reflection.BindingFlags.NonPublic|System.Reflection.BindingFlags.Static;
                var browser=src.GetMethod("LocateBrowser",flags).Invoke(null,new object[]{target});
                Console.WriteLine("Shell browser located={0}, shell-to-file matched={1}, hit HWND stable={2}",browser!=null,
                    browser!=null && string.Equals((string)src.GetMethod("ReadFile",flags).Invoke(null,new object[]{browser,target}),fixture.FilePath,StringComparison.OrdinalIgnoreCase),
                    Native.WindowFromPhysicalPoint(actual)==target.Hit);
                throw new InvalidOperationException("Preflight could not confirm the selected temporary file.");
            }
            var watch=Stopwatch.StartNew(); long opened=-1;
            var session=Preview.TryOpen(target,preparation,Console.WriteLine,delegate{opened=watch.ElapsedMilliseconds;});
            if(session==null)throw new InvalidOperationException("Gesture gate rejected the known fixture");
            try
            {
                if(releaseAt==ReleaseAt.AfterDispatch)
                {
                    Wait(delegate{return opened>=0;},1300,"No resident signal for release-before-show check");
                    if(!session.UsedResident || session.ProcessId!=pid)throw new InvalidOperationException("Release-after-dispatch needs the resident Peek.");
                    Console.WriteLine("Releasing immediately after confirmed resident dispatch (visible at release: {0})",VisiblePeek(pid)!=IntPtr.Zero);
                }
                else if(releaseAt==ReleaseAt.Visible)
                {
                    IntPtr win=IntPtr.Zero;
                    try{ Wait(delegate{win=VisiblePeek(pid);return win!=IntPtr.Zero;},3500,"Warm preview did not appear in the existing runner"); }
                    catch {
                        Console.WriteLine("Resolved={0} ms; dispatched={1} ms; source foreground match={2}; fixture matches current selected path={3}; returned runner PID={4}",
                            session.SelectionMilliseconds,session.DispatchMilliseconds,ShellSelection.SameSource(target),
                            string.Equals(ShellSelection.Read(target),fixture.FilePath,StringComparison.OrdinalIgnoreCase),session.ProcessId);
                        EnumWindows(delegate(IntPtr h,IntPtr ignored){if(Native.OwnedBy(h,pid)&&Native.ClassName(h)=="WinUIDesktopWin32WindowClass"){
                            uint cloaked;DwmGetWindowAttribute(h,14,out cloaked,4);Console.WriteLine("runner window visible={0} cloak={1}",Native.IsWindowVisible(h),cloaked);} return true;},IntPtr.Zero);
                        throw;
                    }
                    long shown=watch.ElapsedMilliseconds;
                    Wait(delegate{return OwnFileShown(win,fixture.Stem);},2000,"Wrong gesture preview target");
                    if(!session.UsedResident || session.ProcessId!=pid)throw new InvalidOperationException("Session did not use the verified resident.");
                    if(fixture.IsFolder)
                    {
                        string metadata = null;
                        Wait(delegate { metadata=FolderMetadata(win); return metadata!=null; },2500,"Folder metadata did not appear in the resident preview.");
                        Console.WriteLine("Folder preview: title={0}, metadata={1}",Title(win),metadata);
                    }
                    Console.WriteLine("Gesture -> selection {0} ms, dispatch {1} ms, callback {2} ms, visible {3} ms, verified {4} ms; runner PID {5}",
                        session.SelectionMilliseconds,session.DispatchMilliseconds,opened,shown,watch.ElapsedMilliseconds,pid);
                }
            }
            finally { session.Close(); }
            var after=Stopwatch.StartNew();
            Wait(delegate{return VisiblePeek(pid)==IntPtr.Zero;},2200,"Gesture release left a visible runner preview");
            if(releaseAt==ReleaseAt.BeforeDispatch){
                while(after.ElapsedMilliseconds<600) {
                    Application.DoEvents(); if(VisiblePeek(pid)!=IntPtr.Zero) throw new InvalidOperationException("Late preview after immediate release");
                    Thread.Sleep(10);
                }
            }
            if(releaseAt==ReleaseAt.AfterDispatch){
                // A dispatched signal can render after release. Give Peek and its deferred
                // close callback time to complete, and reject any lingering window.
                bool wasVisible=false; long lastVisible=-1;
                while(after.ElapsedMilliseconds<1500)
                {
                    Application.DoEvents();
                    if(VisiblePeek(pid)!=IntPtr.Zero) {wasVisible=true;lastVisible=after.ElapsedMilliseconds;}
                    Thread.Sleep(5);
                }
                if(VisiblePeek(pid)!=IntPtr.Zero)throw new InvalidOperationException("Late runner preview remained open after release.");
                Console.WriteLine("Release after signal passed; last visible sample {0} ms",wasVisible?lastVisible:-1);
            }
            using(var runner=Process.GetProcessById(pid)) if(runner.HasExited) throw new InvalidOperationException("Runner exited on release.");
            if(releaseAt==ReleaseAt.BeforeDispatch)Console.WriteLine("Immediate release passed; resident preserved");
            else if(releaseAt==ReleaseAt.Visible)Console.WriteLine("Release hid preview in "+after.ElapsedMilliseconds+" ms; resident preserved");
        }

        internal static void Run(int pid, bool includeGestures)
        {
            SetProcessDPIAware();
            WarmPeek.Prepare(Preview.PeekPath());
            using(var process=Process.GetProcessById(pid))
                if(!string.Equals(process.ProcessName,"PowerToys.Peek.UI",StringComparison.OrdinalIgnoreCase))throw new InvalidOperationException("Not a Peek runner PID.");
            using(var fixture=new FolderFixture())
            {
                fixture.Open();
                if(includeGestures)
                {
                    Gesture(fixture,pid,ReleaseAt.Visible);
                    Gesture(fixture,pid,ReleaseAt.BeforeDispatch);
                    Gesture(fixture,pid,ReleaseAt.AfterDispatch);
                }
                ExistingKeyboard(fixture,pid,includeGestures);
            }
        }
        internal static void RunFolder(int pid)
        {
            SetProcessDPIAware();
            WarmPeek.Prepare(Preview.PeekPath());
            using(var process=Process.GetProcessById(pid))
                if(process.ProcessName!="PowerToys.Peek.UI") throw new InvalidOperationException("Expected a Peek runner PID.");
            using(var fixture=new FolderFixture())
            {
                fixture.Open(true);
                Gesture(fixture,pid,ReleaseAt.Visible);
            }
        }

        private static void LateSelection(FolderFixture fixture, int pid, bool releaseEarly)
        {
            ProtectOtherPreviews();
            fixture.Focus();
            var target=Preview.Capture();
            if(target==null || target.Foreground!=fixture.Hwnd) throw new InvalidOperationException("Fixture does not own the hit item");
            var prep=Preview.Prepare(target);
            var prefetch=Stopwatch.StartNew();
            while(prefetch.ElapsedMilliseconds<100){Application.DoEvents();Thread.Sleep(5);}
            dynamic view=fixture.Browser.Document;
            dynamic item=view.Folder.ParseName(Path.GetFileName(fixture.FilePath));
            view.SelectItem(item,0); // SVSI_DESELECT, leaving the hit item at the same coordinates
            Wait(delegate{return (int)view.SelectedItems().Count==0;},900,"Could not clear selection in the temporary Explorer view");
            int preflightDone=0;
            SelectionIssue firstIssue=SelectionIssue.None;
            var preflight=Stopwatch.StartNew();
            prep.Resolve(target,delegate(string observed,SelectionIssue issue,string err){
                firstIssue=issue; Interlocked.Exchange(ref preflightDone,1);
            });
            Wait(delegate{return Volatile.Read(ref preflightDone)!=0;},2800,"Selection STA did not finish empty-selection preflight");
            Console.WriteLine("Empty-selection preflight: {0}, {1}ms; foreground/point unchanged={2}",firstIssue,preflight.ElapsedMilliseconds,ShellSelection.SameSource(target));
            if(firstIssue!=SelectionIssue.SelectionPending)throw new InvalidOperationException("Expected a selected-item pending state");
            int callbacks=0;
            var watch=Stopwatch.StartNew();
            var session=Preview.TryOpen(target,prep,Console.WriteLine,delegate{++callbacks;});
            if(session==null)throw new InvalidOperationException("Missing preview session");
            try
            {
                Wait(delegate{return watch.ElapsedMilliseconds>=100;},550,"Capture timing stalled");
                Console.WriteLine("Deep +{0}ms: attempts={1}, last result={2}ms, callbacks={3}",watch.ElapsedMilliseconds,session.SelectionAttempts,session.SelectionMilliseconds,callbacks);
                if(callbacks!=0 || VisiblePeek(pid)!=IntPtr.Zero || !ShellSelection.SameSource(target) ||
                    (int)view.SelectedItems().Count!=0 || !NoKeysDown())
                    throw new InvalidOperationException("Unexpected activation or input before the fixture selection was restored");
                if(releaseEarly)session.Close();
                long selected=watch.ElapsedMilliseconds;
                view.SelectItem(item,1|4|8|16);
                if(releaseEarly)
                {
                    var timeout=Stopwatch.StartNew();
                    while(timeout.ElapsedMilliseconds<650)
                    {
                        Application.DoEvents();
                        if(VisiblePeek(pid)!=IntPtr.Zero || callbacks!=0)
                            throw new InvalidOperationException("Late selection produced a preview after release");
                        Thread.Sleep(6);
                    }
                    Console.WriteLine("Early release after {0} unsuccessful attempts, selected at {1} ms; zero callbacks and no late window",session.SelectionAttempts,selected);
                }
                else
                {
                    IntPtr window=IntPtr.Zero;
                    Wait(delegate { window=VisiblePeek(pid);return window!=IntPtr.Zero; },2500,
                        "Delayed selection failed to show a preview for the original hold");
                    long visible=watch.ElapsedMilliseconds;
                    Wait(delegate{return OwnFileShown(window,fixture.Stem);},1500,"Resident did not display the selected temporary file");
                    if(!session.UsedResident || session.ProcessId!=pid || callbacks!=1)
                        throw new InvalidOperationException("Expected exactly one callback and one resident preview");
                    if(session.SelectionAttempts<2)throw new InvalidOperationException("No retry was observed");
                    Console.WriteLine("Selected at {0} ms, attempts {1}, dispatch {2} ms, visible {3} ms, verified target and exactly one callback; PID {4}",
                        selected,session.SelectionAttempts,session.DispatchMilliseconds,visible,pid);
                }
            }
            finally { session.Close(); }
            Wait(delegate{return VisiblePeek(pid)==IntPtr.Zero;},1700,"Test preview failed to hide");
        }

        internal static void RunWake(int pid)
        {
            SetProcessDPIAware();
            if(!(SynchronizationContext.Current is WindowsFormsSynchronizationContext))
                SynchronizationContext.SetSynchronizationContext(new WindowsFormsSynchronizationContext());
            WarmPeek.Prepare(Preview.PeekPath());
            using(var runner=Process.GetProcessById(pid))
            using(var fixture=new FolderFixture())
            {
                if(runner.ProcessName!="PowerToys.Peek.UI")throw new InvalidOperationException("Expected a Peek runner PID");
                fixture.Open();
                LateSelection(fixture,pid,true);
                LateSelection(fixture,pid,false);
                if(runner.HasExited)throw new InvalidOperationException("Runner exited");
            }
        }
        [DllImport("user32.dll")] private static extern bool SetProcessDPIAware();
    }
}
