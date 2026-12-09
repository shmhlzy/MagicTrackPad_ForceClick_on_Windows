using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;

namespace TrackpadForceClick
{
    internal static class ResidentWakeChecks
    {
        // A real message-only window on another GUI thread exercises the idle probe
        // without opening any on-screen window or sending a toggle to PowerToys.
        private sealed class Receiver : NativeWindow
        {
            internal const int Pause = 0x8001, Stop = 0x8002;
            internal readonly ManualResetEventSlim Ready = new ManualResetEventSlim();
            internal readonly ManualResetEventSlim Paused = new ManualResetEventSlim();
            internal readonly ManualResetEventSlim Resume = new ManualResetEventSlim();

            internal void Run()
            {
                CreateHandle(new CreateParams { Caption = "TrackpadPeek readiness test", Parent = new IntPtr(-3) });
                Ready.Set();
                Application.Run();
                DestroyHandle();
            }

            protected override void WndProc(ref Message m)
            {
                if (m.Msg == Pause)
                {
                    // Managed STA waits can pump sent window messages. This native
                    // wait intentionally stops dispatch to simulate a stalled GUI.
                    Paused.Set();
                    WaitForSingleObject(Resume.WaitHandle.SafeWaitHandle,5000);
                    return;
                }
                if (m.Msg == Stop) { Application.ExitThread(); return; }
                base.WndProc(ref m);
            }
        }

        [DllImport("user32.dll")] private static extern bool PostMessage(IntPtr window,int message,IntPtr w,IntPtr l);
        [DllImport("kernel32.dll")] private static extern uint WaitForSingleObject(Microsoft.Win32.SafeHandles.SafeWaitHandle h,uint timeout);

        internal static int Run()
        {
            string reason;
            var oldApp = new IntPtr(45);
            var explorer = new PreviewTarget { ExplorerFromPointer = true, ForegroundAtDown = oldApp };
            var desktop = new PreviewTarget { DesktopFromPointer = true, ForegroundAtDown = oldApp };
            if (WarmPeek.ChangedForeground(explorer,IntPtr.Zero,false,true,out reason) != WarmResult.Unavailable ||
                WarmPeek.ChangedForeground(explorer,oldApp,false,true,out reason) != WarmResult.Unavailable ||
                WarmPeek.ChangedForeground(explorer,new IntPtr(46),false,true,out reason) != WarmResult.Busy ||
                WarmPeek.ChangedForeground(explorer,IntPtr.Zero,false,false,out reason) != WarmResult.Busy ||
                WarmPeek.ChangedForeground(desktop,new IntPtr(47),true,true,out reason) != WarmResult.Unavailable ||
                WarmPeek.ChangedForeground(new PreviewTarget(),IntPtr.Zero,false,true,out reason) != WarmResult.Busy)
                throw new Exception("A foreground change must preserve only the independently confirmed pointer target.");
            if (WarmPeek.PriorRequest(false,false,false,out reason) != WarmResult.Busy ||
                WarmPeek.PriorRequest(false,true,false,out reason) != WarmResult.Busy ||
                WarmPeek.PriorRequest(true,true,false,out reason) != WarmResult.Busy ||
                WarmPeek.PriorRequest(true,false,false,out reason) != WarmResult.Unavailable ||
                WarmPeek.PriorRequest(true,true,true,out reason) != WarmResult.Unavailable)
                throw new Exception("Pending resident request did not protect its lease and unrelated open previews.");
            var display = Screen.PrimaryScreen.Bounds;
            if (!WarmPeek.OnConnectedMonitor(new Native.Rect { Left=display.Left,Top=display.Top,Right=display.Left+32,Bottom=display.Top+32 }) ||
                WarmPeek.OnConnectedMonitor(new Native.Rect { Left=1000000,Top=1000000,Right=1000032,Bottom=1000032 }))
                throw new Exception("Could not distinguish a disconnected monitor position.");

            var receiver = new Receiver();
            var thread = new Thread(receiver.Run) { IsBackground = true };
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
            try
            {
                if (!receiver.Ready.Wait(2000) || !WarmPeek.Responsive(receiver.Handle))
                    throw new Exception("Responsive window rejected by idle probe.");
                PostMessage(receiver.Handle,Receiver.Pause,IntPtr.Zero,IntPtr.Zero);
                if (!receiver.Paused.Wait(1500)) throw new TimeoutException("Temporary test window did not pause.");
                var clock = Stopwatch.StartNew();
                bool responded = WarmPeek.Responsive(receiver.Handle);
                if (responded || clock.ElapsedMilliseconds > 1100)
                    throw new Exception("Unresponsive receiver probe: result=" + responded + ", ms=" + clock.ElapsedMilliseconds);
                receiver.Resume.Set();
                if (!SpinWait.SpinUntil(delegate { return WarmPeek.Responsive(receiver.Handle); },1500))
                    throw new Exception("Recovered window rejected by idle probe.");
            }
            finally
            {
                receiver.Resume.Set();
                if (receiver.Handle != IntPtr.Zero) PostMessage(receiver.Handle,Receiver.Stop,IntPtr.Zero,IntPtr.Zero);
                if (thread.Join(2000)) { receiver.Ready.Dispose(); receiver.Paused.Dispose(); receiver.Resume.Dispose(); }
            }
            return 16;
        }
    }
}
