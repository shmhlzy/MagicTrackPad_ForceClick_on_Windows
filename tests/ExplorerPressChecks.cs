using System;
using System.Drawing;

namespace TrackpadForceClick
{
    internal static class ExplorerPressChecks
    {
        internal static int Run()
        {
            int checks = 0;
            // Observed A3120 traces: 67 -> 176 with no foreground, and 80 -> 173
            // with Explorer active but the item under the finger not selected.
            foreach (bool foregroundReady in new[] { false, true })
            {
                var g = new Gesture();
                var root = new IntPtr(97); var view = new IntPtr(98); var pt = new Point(24,32);
                var atDown = foregroundReady ? root : IntPtr.Zero;
                var origin = new ExplorerActivation(root,false,atDown,pt,view);
                var f = new PadFrame {Device=new IntPtr(1),Count=1,Valid=true,Button=true,
                    Id=7,ReportedSlots=1,Pressure=foregroundReady?80:67};
                Check(g.UpdateAt(f,160,18,pt.X,pt.Y,0)==GestureAction.Down,ref checks);
                f.Pressure = foregroundReady ? 173 : 176;
                Check(g.UpdateAt(f,160,18,pt.X,pt.Y,foregroundReady?44:55)==GestureAction.Deep,ref checks);
                var physical = new PreviewTarget {ExplorerFromPointer=true,Foreground=root,
                    ForegroundAtDown=atDown,ShellView=view,Hit=view,Point=pt,ExplorerItemSelected=!foregroundReady};
                var current = foregroundReady ? new PreviewTarget {Foreground=root,Hit=view,Point=pt} : null;
                var target=origin.CaptureTarget(delegate{return current;},delegate{throw new InvalidOperationException("Explorer press cannot use the desktop");},
                    delegate(IntPtr r,IntPtr before){Check(r==root && before==atDown,ref checks);return physical;});
                Check(target==physical,ref checks);
                Check(!origin.Accept(new PreviewTarget {Foreground=root,Point=pt,Hit=new IntPtr(99),ShellView=new IntPtr(99)}),ref checks);
                Check(!Preview.CanShareExplorer(target,current),ref checks);
                target.ExplorerItemSelected=true;
                Check(Preview.CanShareExplorer(target,new PreviewTarget {Foreground=root,Hit=view,Point=pt}),ref checks);
                Check(!Preview.CanShareExplorer(target,new PreviewTarget {Foreground=new IntPtr(22),Hit=view,Point=pt}),ref checks);
                f.Button=false;
                Check(g.UpdateAt(f,160,18,pt.X,pt.Y,1011)==GestureAction.Up,ref checks);
            }
            return checks;
        }
        private static void Check(bool ok,ref int checks)
        {
            if(!ok)throw new InvalidOperationException("Explorer first-press replay failed at check "+checks);
            checks++;
        }
    }
}
