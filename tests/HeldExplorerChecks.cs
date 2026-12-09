using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Automation;
using System.Windows.Forms;

namespace TrackpadForceClick
{
    internal static partial class WarmChecks
    {
        internal static void RunHeldExplorer(bool rename = false)
        {
            SetProcessDPIAware();
            Application.EnableVisualStyles();
            uint foregroundPid;
            if (GetWindowThreadProcessId(Native.GetForegroundWindow(),out foregroundPid) != 0)
                using (var active=Process.GetProcessById((int)foregroundPid))
                    if (active.ProcessName=="LockApp" || active.ProcessName=="LogonUI")
                        throw new InvalidOperationException("Desktop locked; no fixture opened");
            using (var fixture = new FolderFixture())
            {
                fixture.Open(false, false);
                using (var test = new OrdinaryExplorer(fixture)) test.HoldOverItems(rename);
            }
        }

        private sealed partial class OrdinaryExplorer
        {
            [StructLayout(LayoutKind.Sequential)]
            private struct ThreadState
            {
                internal int size, flags;
                internal IntPtr active, focus, capture, menu, moveSize, caret;
                internal Native.Rect caretBounds;
            }
            [DllImport("user32.dll")] private static extern bool GetGUIThreadInfo(uint tid, ref ThreadState state);

            internal void HoldOverItems(bool rename)
            {
                Directory.CreateDirectory(folder);
                File.WriteAllText(text, "Only the disposable preview fixture contains this text.");
                var screen = Screen.AllScreens[Screen.AllScreens.Length-1].WorkingArea;
                Native.SetWindowPos(f.Hwnd, new IntPtr(-1), screen.Left+25,screen.Top+35,
                    Math.Min(1500,screen.Width-50),Math.Min(950,screen.Height-70),0x10);
                dynamic doc = f.Browser.Document;
                doc.CurrentViewMode=4;
                Wait(delegate{return (int)doc.CurrentViewMode==4;},1800,"Details view unavailable");
                foreach (var path in new[]{folder,text})
                {
                    ProtectOtherPreviews();
                    SelectOld();
                    ActivateOwnCaption(f.Hwnd);
                    AutomationElement row;
                    Point point=PlaceOn(path,out row);
                    if(Native.GetForegroundWindow()!=f.Hwnd && NoKeysDown())
                    {
                        ActivateOwnCaption(f.Hwnd);
                        point=PlaceOn(path,out row);
                    }
                    if(!NoKeysDown() || Native.GetForegroundWindow()!=f.Hwnd ||
                        Native.GetAncestor(Native.WindowFromPhysicalPoint(point),2)!=f.Hwnd ||
                        !ForegroundSourceIsStale()) throw new InvalidOperationException(String.Format(
                            "Test guard: keysUp={0}, foreground={1}, ourHit={2}, unchangedSelection={3}",
                            NoKeysDown(),Native.GetForegroundWindow()==f.Hwnd,
                            Native.GetAncestor(Native.WindowFromPhysicalPoint(point),2)==f.Hwnd,ForegroundSourceIsStale()));
                    if (rename)
                    {
                        doc.SelectItem(doc.Folder.ParseName(Path.GetFileName(path)),1|4|8|16);
                        row.SetFocus();
                        if(Native.GetForegroundWindow()!=f.Hwnd || !NoKeysDown())
                            throw new InvalidOperationException("Owned list not active before rename test.");
                        Key(113,false); Key(113,true);
                        AutomationElement edit=null;
                        Wait(delegate {
                            edit=AutomationElement.FocusedElement;
                            return edit!=null && edit.Current.ControlType==ControlType.Edit &&
                                Native.OwnedBy(f.Hwnd,edit.Current.ProcessId) && Native.GetForegroundWindow()==f.Hwnd;
                        },1600,"Disposable row's inline editor did not open.");
                        var bounds=edit.Current.BoundingRectangle;
                        point=new Point((int)(bounds.Left+bounds.Width/2),(int)(bounds.Top+bounds.Height/2));
                        if(Native.GetAncestor(Native.WindowFromPhysicalPoint(point),2)!=f.Hwnd ||
                            !SetPhysicalCursorPos(point.X,point.Y))
                            throw new InvalidOperationException("Disposable editor is obscured.");
                        placed=point; moved=true;
                    }
                    // Ensure this native left-down can only target the test item.
                    var origin=ExplorerActivation.CaptureDown();
                    if(origin==null)throw new InvalidOperationException("Owned click origin is missing");
                    PreviewSession session=null;
                    PreviewPreparation prep=null;
                    var clock=Stopwatch.StartNew();
                    var state=new ThreadState{size=Marshal.SizeOf(typeof(ThreadState))};
                    uint pid; uint viewThread=GetWindowThreadProcessId(f.Hwnd,out pid);
                    int callbacks=0, held=0, appeared=-1, hidden=-1;
                    // Never leave the desktop button held, even if an OS provider blocks.
                    Action release=delegate { if(Interlocked.Exchange(ref held,0)!=0) mouse_event(4,0,0,0,UIntPtr.Zero); };
                    using(var safety=new System.Threading.Timer(delegate {release();},null,Timeout.Infinite,Timeout.Infinite))
                    {
                        try
                        {
                            Interlocked.Exchange(ref held,1);
                            safety.Change(5200,Timeout.Infinite);
                            mouse_event(2,0,0,0,UIntPtr.Zero);
                            var downTarget=origin.CaptureTarget();
                            prep=Preview.Prepare(downTarget);
                            while(clock.ElapsedMilliseconds<100){Application.DoEvents();Thread.Sleep(4);}
                            var target=origin.CaptureTarget();
                            if(target==null)
                            {
                                Point actual; Native.GetPhysicalCursorPos(out actual);
                                IntPtr hwnd=Native.WindowFromPhysicalPoint(actual);
                                Console.WriteLine("Held capture: delta={0},{1} parentClass={2} rootClass={3} fgClass={4} sameWindow={5} oldCapture={6} newCapture={7}",
                                    actual.X-point.X,actual.Y-point.Y,Native.ClassName(hwnd),Native.ClassName(Native.GetAncestor(hwnd,2)),
                                    Native.ClassName(Native.GetForegroundWindow()),Native.GetAncestor(hwnd,2)==f.Hwnd,
                                    Preview.Capture()!=null,Preview.CaptureExplorerAtPoint(f.Hwnd,f.Hwnd)!=null);
                                throw new InvalidOperationException("Held explorer item was not captured.");
                            }
                            session=Preview.TryOpen(target,prep,Console.WriteLine,delegate{callbacks++;});
                            if(session==null)throw new InvalidOperationException("Held request was not created");
                            string expected=path==folder?Path.GetFileName(path):Path.GetFileNameWithoutExtension(path);
                            IntPtr shown=IntPtr.Zero; bool verified=false; int lastPrint=-1;
                            while(clock.ElapsedMilliseconds<1900 && Volatile.Read(ref held)!=0)
                            {
                                Application.DoEvents();
                                int now=(int)clock.ElapsedMilliseconds;
                                IntPtr visible=session.ProcessId<=0?IntPtr.Zero:VisiblePeek(session.ProcessId);
                                if(visible!=IntPtr.Zero)
                                {
                                    if(appeared<0){appeared=now; shown=visible;}
                                    if(Title(visible).IndexOf(expected,StringComparison.OrdinalIgnoreCase)>=0)verified=true;
                                }
                                else if(appeared>=0 && hidden<0)hidden=now;
                                if(now/300!=lastPrint)
                                {
                                    lastPrint=now/300; GetGUIThreadInfo(viewThread,ref state);
                                    Console.WriteLine("Held +{0}ms: capture={1} fg={2} attempts={3} dispatches={4} visible={5}",
                                        now,Native.ClassName(state.capture),Native.ClassName(Native.GetForegroundWindow()),
                                        session.SelectionAttempts,callbacks,visible!=IntPtr.Zero);
                                }
                                Thread.Sleep(5);
                            }
                            int up=(int)clock.ElapsedMilliseconds;
                            release();
                            if(!verified && hidden<0)
                            {
                                var after=Stopwatch.StartNew();
                                while(after.ElapsedMilliseconds<550)
                                {
                                    Application.DoEvents();
                                    if(session.ProcessId>0 && VisiblePeek(session.ProcessId)!=IntPtr.Zero)
                                    { Console.WriteLine("Preview first observed after mouse-up (+{0} ms)",after.ElapsedMilliseconds); break; }
                                    Thread.Sleep(5);
                                }
                            }
                            Console.WriteLine("Real held {0}: opened={1} hidden={2} physical up={3} selection={4} dispatch={5} callbacks={6} titleMatched={7}",
                                path==folder?"folder":"text",appeared,hidden,up,session.SelectionMilliseconds,session.DispatchMilliseconds,callbacks,verified);
                            if(!verified || hidden>=0 || shown==IntPtr.Zero) throw new InvalidOperationException("The correct preview did not remain visible while the actual button was held.");
                        }
                        finally
                        {
                            release();
                            int ownPreview = session==null ? 0 : session.ProcessId;
                            if(session!=null)session.Close();
                            if(prep!=null)prep.Cancel();
                            if(ownPreview>0) Wait(delegate{return VisiblePeek(ownPreview)==IntPtr.Zero;},2300,
                                "Released test Peek remained visible.");
                            if(rename && Native.GetForegroundWindow()==f.Hwnd &&
                                AutomationElement.FocusedElement.Current.ControlType==ControlType.Edit && NoKeysDown())
                            { Key(27,false); Key(27,true); }
                        }
                    }
                }
            }
        }
    }
}
