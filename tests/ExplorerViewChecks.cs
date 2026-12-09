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
        // Tests ordinary filesystem Explorer views with an intentionally stale selection.
        // No mouse click is sent to a file. Each test creates and removes its own items.
        internal static void RunExplorerViews(bool expectLegacyRefusal)
        {
            SetProcessDPIAware();
            Application.EnableVisualStyles();
            using (var fixture = new FolderFixture())
            {
                fixture.Open(false,false);
                using (var test = new OrdinaryExplorer(fixture))
                    test.Run(expectLegacyRefusal);
            }
        }

        private sealed partial class OrdinaryExplorer : IDisposable
        {
            private readonly FolderFixture f;
            private readonly string folder, text, image, exe;
            private readonly Form other = new Form();
            private readonly Point originalPoint;
            private Point placed;
            private bool moved;

            internal OrdinaryExplorer(FolderFixture fixture)
            {
                f = fixture;
                string dir = Path.GetDirectoryName(f.FilePath);
                string id = Guid.NewGuid().ToString("N").Substring(0,10);
                folder = Path.Combine(dir,"项目版本 2.3_" + id);
                text = Path.Combine(dir,"测试说明_" + id + ".txt");
                image = Path.Combine(dir,"测试图片_" + id + ".png");
                exe = Path.Combine(dir,"测试工具_" + id + ".exe");
                Native.GetPhysicalCursorPos(out originalPoint);
                other.Text = "Trackpad Peek Explorer verification";
                other.ShowInTaskbar = false;
                other.StartPosition = FormStartPosition.Manual;
                other.FormBorderStyle = FormBorderStyle.FixedToolWindow;
                other.ClientSize = new Size(180,80);
            }

            internal void Run(bool baseline)
            {
                Directory.CreateDirectory(folder);
                File.WriteAllText(text,"Trackpad Peek preview verification.");
                using (var bitmap = new Bitmap(32,32))
                {
                    using (var g = Graphics.FromImage(bitmap)) g.Clear(Color.SteelBlue);
                    bitmap.Save(image,System.Drawing.Imaging.ImageFormat.Png);
                }
                File.Copy(typeof(Checks).Assembly.Location,exe);
                var screens = Screen.AllScreens;
                var work = screens[screens.Length-1].WorkingArea;
                int width = Math.Min(1300,work.Width-60), height = Math.Min(850,work.Height-50);
                Native.SetWindowPos(f.Hwnd,new IntPtr(-1),work.Left+25,work.Top+25,width,height,0x10);
                other.Location = new Point(work.Right - Math.Min(work.Width,300),work.Bottom - Math.Min(work.Height,200));
                dynamic doc = f.Browser.Document;
                foreach (int mode in new[] {4,1}) // FVM_DETAILS, FVM_ICON
                {
                    doc.CurrentViewMode = mode;
                    Wait(delegate { return (int)doc.CurrentViewMode == mode; },1800,"Explorer did not change view");
                    int caseIndex=0;
                    foreach (var path in new[] {image,folder,text,exe})
                    {
                        Wait(delegate {
                            foreach (var p in Process.GetProcessesByName("PowerToys.Peek.UI"))
                                using(p) if(VisiblePeek(p.Id)!=IntPtr.Zero) return false;
                            return true;
                        },3500,"An unrelated Peek preview remains visible; it was not touched.");
                        SelectOld();
                        if (!other.Visible) other.Show();
                        ActivateOwnedForm();
                        bool requireOther = ((caseIndex++ + (mode==4?0:1)) % 2) == 0;
                        if (!requireOther)
                        {
                            SetForegroundWindow(f.Hwnd);
                            Wait(delegate{return Native.GetForegroundWindow()==f.Hwnd;},900,"Cannot activate test Explorer");
                        }
                        AutomationElement item;
                        Point point = PlaceOn(path,out item);
                        bool pointerOnTest = Native.GetAncestor(Native.WindowFromPhysicalPoint(point),2)==f.Hwnd;
                        bool correctForeground = Native.GetForegroundWindow()==(requireOther?other.Handle:f.Hwnd);
                        if (!correctForeground || !pointerOnTest || !ForegroundSourceIsStale() || !NoKeysDown())
                            throw new InvalidOperationException("Test Explorer foreground or stale selection lost; no dispatch.");
                        var uiSelected = item.GetCurrentPropertyValue(SelectionItemPattern.IsSelectedProperty,true);
                        if (!object.Equals(false,uiSelected)) throw new InvalidOperationException("Expected a genuine unselected UIA list item");
                        var targetOrigin = ExplorerActivation.CaptureDown();
                        if (targetOrigin==null) throw new InvalidOperationException("The original press did not hit our Explorer root");
                        var target = targetOrigin.CaptureTarget();
                        string kind = path==folder ? "folder" : Path.GetExtension(path);
                        Console.WriteLine("Explorer {0} {1}: foreground={7}; clicked item selected={2}; previous selection retained; HWND={3}; UIA={4}, Name={5}, ID={6}",
                            mode==4?"Details":"Icons",kind,uiSelected,Native.ClassName(Native.WindowFromPhysicalPoint(point)),
                            item.Current.ControlType.ProgrammaticName,item.Current.Name,item.Current.AutomationId,requireOther?"other fixture":"Explorer");
                        var nameCell=item.FindFirst(TreeScope.Descendants,new PropertyCondition(AutomationElement.AutomationIdProperty,"System.ItemNameDisplay"));
                        Console.WriteLine("Name column: "+(nameCell==null?"(absent)":nameCell.Current.Name));
                        if (baseline)
                        {
                            if (requireOther ? target!=null : target==null || ShellSelection.Read(target)!=null)
                                throw new InvalidOperationException("Old version did not reproduce the expected foreground / unselected gate");
                            Console.WriteLine("Confirmed v1.2.1 rejected the actual item before opening Peek.");
                            continue;
                        }
                        VerifyTarget(target,path,point);
                    }
                }
            }

            private void ActivateOwnedForm()
            {
                if (Native.GetForegroundWindow()==other.Handle) return;
                other.Activate();
                SetForegroundWindow(other.Handle);
                if (Native.GetForegroundWindow()==other.Handle) return;
                // Only activate our blank form while the pointer still hits its own HWND.
                other.TopMost=true;
                Point point = other.PointToScreen(new Point(other.ClientSize.Width/2,other.ClientSize.Height/2));
                if (!NoKeysDown() || Native.GetAncestor(Native.WindowFromPhysicalPoint(point),2)!=other.Handle ||
                    !SetPhysicalCursorPos(point.X,point.Y)) throw new InvalidOperationException("Cannot activate test form safely");
                placed=point; moved=true;
                Point at; Native.GetPhysicalCursorPos(out at);
                if (at!=point || Native.GetAncestor(Native.WindowFromPhysicalPoint(at),2)!=other.Handle ||
                    !NoKeysDown()) throw new InvalidOperationException("Test form became obscured");
                mouse_event(2,0,0,0,UIntPtr.Zero); mouse_event(4,0,0,0,UIntPtr.Zero);
                Wait(delegate{return Native.GetForegroundWindow()==other.Handle;},900,"Could not activate owned test form");
                other.TopMost=false;
            }

            private void SelectOld()
            {
                dynamic doc=f.Browser.Document;
                doc.SelectItem(doc.Folder.ParseName(Path.GetFileName(f.FilePath)),1|4|8|16);
                Wait(ForegroundSourceIsStale,1200,"Could not set a different shell selection");
            }

            private bool ForegroundSourceIsStale()
            {
                dynamic items=f.Browser.Document.SelectedItems();
                return (int)items.Count==1 && String.Equals((string)items.Item(0).Path,f.FilePath,StringComparison.OrdinalIgnoreCase);
            }

            private Point PlaceOn(string path,out AutomationElement hit)
            {
                AutomationElement root=AutomationElement.FromHandle(f.Hwnd), row=null;
                var leaf=Path.GetFileName(path); var stem=Path.GetFileNameWithoutExtension(path);
                var named = new OrCondition(new PropertyCondition(AutomationElement.NameProperty,leaf),
                    new PropertyCondition(AutomationElement.NameProperty,stem));
                var rows = new OrCondition(new PropertyCondition(AutomationElement.ControlTypeProperty,ControlType.ListItem),
                    new PropertyCondition(AutomationElement.ControlTypeProperty,ControlType.DataItem));
                Wait(delegate {
                    row=root.FindFirst(TreeScope.Descendants,new AndCondition(rows,named));
                    return row!=null && !row.Current.BoundingRectangle.IsEmpty;
                },3000,"Temporary item's UIA row unavailable: "+leaf);
                object scroll;
                if(row.TryGetCurrentPattern(ScrollItemPattern.Pattern,out scroll)) ((ScrollItemPattern)scroll).ScrollIntoView();
                System.Windows.Rect bounds=System.Windows.Rect.Empty;
                for (int placement=0;placement<3;placement++)
                {
                  if(placement>0)
                  {
                    var screens=Screen.AllScreens;
                    var area=screens[(placement-1)%screens.Length].WorkingArea;
                    int w=Math.Min(area.Width-60,1600), h=Math.Min(area.Height-50,950);
                    Native.SetWindowPos(f.Hwnd,new IntPtr(-1),area.Right-w-25,area.Bottom-h-25,w,h,0x10);
                    Thread.Sleep(120);
                  }
                  bounds=System.Windows.Rect.Intersect(root.Current.BoundingRectangle,row.Current.BoundingRectangle);
                  if(bounds.IsEmpty)continue;
                  for (int jY=0;jY<3;jY++)
                  for (int i=0; i<30; ++i)
                  {
                    var p=new Point((int)(bounds.Left+bounds.Width*(i+0.5)/30),(int)(bounds.Top+bounds.Height*(new double[]{0.5,0.22,0.78})[jY]));
                    if (Native.GetAncestor(Native.WindowFromPhysicalPoint(p),2)!=f.Hwnd) continue;
                    var e=AutomationElement.FromPoint(new System.Windows.Point(p.X,p.Y));
                    bool same=false;
                    for (int j=0; !same && j<8 && e!=null; ++j) {
                        same=Automation.Compare(row,e);
                        if (!same)e=TreeWalker.RawViewWalker.GetParent(e);
                    }
                    if (!same) continue;
                    if (!NoKeysDown() || !SetPhysicalCursorPos(p.X,p.Y)) throw new InvalidOperationException("Input active or pointer cannot be positioned");
                    Point verify; Native.GetPhysicalCursorPos(out verify);
                    if (verify!=p)throw new InvalidOperationException("Pointer moved during test");
                    placed=p; moved=true; hit=row;return p;
                  }
                }
                throw new InvalidOperationException("No exposed part of temporary shell item, root="+root.Current.BoundingRectangle+", row="+bounds);
            }

            private void VerifyTarget(PreviewTarget target,string path,Point point)
            {
                if (target==null) throw new InvalidOperationException("Valid unselected Explorer target still rejected");
                var prep=Preview.Prepare(target);
                var gesture=new Gesture();
                var frame=new PadFrame {Device=new IntPtr(47),Id=1,Valid=true,Count=1,Button=true,Bluetooth=true,Pressure=72};
                if (gesture.Update(frame,160,18,point.X,point.Y)!=GestureAction.Down)throw new InvalidOperationException("Down not seen");
                frame.Pressure=187;
                if (gesture.Update(frame,160,18,point.X,point.Y)!=GestureAction.Deep)throw new InvalidOperationException("Deep not seen");
                int dispatched=0;
                var clock=Stopwatch.StartNew();
                var session=Preview.TryOpen(target,prep,Console.WriteLine,delegate{++dispatched;});
                if (session==null)throw new InvalidOperationException("Explorer press did not create a session");
                IntPtr opened=IntPtr.Zero;
                int previewPid=0;
                try {
                    Wait(delegate{
                        uint cloak;
                        return session.WindowHandle!=IntPtr.Zero && Native.IsWindowVisible(session.WindowHandle) &&
                            (DwmGetWindowAttribute(session.WindowHandle,14,out cloak,4)!=0 || cloak==0);
                    },6500,"No visible preview for " + Path.GetFileName(path));
                    opened=session.WindowHandle; previewPid=session.ProcessId;
                    long visible=clock.ElapsedMilliseconds;
                    if (dispatched!=1) throw new InvalidOperationException("Unexpected dispatch count");
                    string identity=path==folder?Path.GetFileName(path):Path.GetFileNameWithoutExtension(path);
                    Wait(delegate{return OwnFileShown(session.WindowHandle,identity);},1700,"Wrong preview item");
                    if(path==folder) Wait(delegate{return FolderMetadata(session.WindowHandle)!=null;},1800,"No actual folder metadata");
                    Console.WriteLine("Verified requested {0} in {1} ms (native resident={2})",path==folder?"folder":Path.GetExtension(path),visible,session.UsedResident);
                    frame.Button=false;
                    if(gesture.Update(frame,160,18,point.X,point.Y)!=GestureAction.Up)throw new InvalidOperationException("Up not seen");
                }
                finally { session.Close(); }
                Wait(delegate{return !Native.IsWindowVisible(opened) && VisiblePeek(previewPid)==IntPtr.Zero;},2600,"Gesture release left preview visible");
            }

            public void Dispose()
            {
                other.Dispose();
                Point now; Native.GetPhysicalCursorPos(out now);
                if (moved && now==placed && NoKeysDown()) SetPhysicalCursorPos(originalPoint.X,originalPoint.Y);
                if(File.Exists(text)) File.Delete(text);
                if(File.Exists(exe)) File.Delete(exe);
                if(File.Exists(image)) File.Delete(image);
                if(Directory.Exists(folder) && Directory.GetFileSystemEntries(folder).Length==0) Directory.Delete(folder);
            }
        }
    }
}
