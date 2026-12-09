using System;
using System.Diagnostics;
using System.Threading;
using System.Windows.Forms;

namespace TrackpadForceClick
{
    internal static partial class WarmChecks
    {
        internal static void RunKeepResident(int pid)
        {
            SetProcessDPIAware();
            ProtectOtherPreviews();
            using (var runner = Process.GetProcessById(pid))
            using (var fixture = new FolderFixture())
            {
                if (!string.Equals(runner.ProcessName, "PowerToys.Peek.UI", StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("Expected a Peek runner PID.");
                foreach (var process in Process.GetProcessesByName("PowerToys.Peek.UI"))
                    using (process)
                        if (process.Id != pid && process.SessionId == runner.SessionId)
                            throw new InvalidOperationException("Another Peek process is running in the fixture session.");

                WarmPeek.Prepare(Preview.PeekPath());
                fixture.Open();
                ProtectOtherPreviews();
                var target = Preview.Capture();
                if (target == null || target.Foreground != fixture.Hwnd || !ShellSelection.SameSource(target) ||
                    !string.Equals(ShellSelection.Read(target), fixture.FilePath, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("The temporary fixture was not the verified selection.");

                bool dispatched = false;
                var session = Preview.TryOpen(target, Console.WriteLine, delegate { dispatched = true; });
                if (session == null) throw new InvalidOperationException("The fixture preview request was rejected.");
                try
                {
                    Wait(delegate { return dispatched; }, 3800, "The fixture did not reach Peek.");
                    if (!session.UsedResident || session.ProcessId != pid)
                        throw new InvalidOperationException("The fixture did not use the expected resident process.");
                    IntPtr window = IntPtr.Zero;
                    Wait(delegate { window = VisiblePeek(pid); return window != IntPtr.Zero && OwnFileShown(window, fixture.Stem); },
                        4500, "The resident Peek window did not show the fixture.");
                    if (!session.KeepAfterRelease()) throw new InvalidOperationException("The visible resident could not be retained.");
                    var clock = Stopwatch.StartNew();
                    while (clock.ElapsedMilliseconds < 550)
                    {
                        Application.DoEvents();
                        if (runner.HasExited || VisiblePeek(pid) != window)
                            throw new InvalidOperationException("The owned resident preview disappeared after being retained.");
                        Thread.Sleep(10);
                    }
                    if (!OwnFileShown(window, fixture.Stem))
                        throw new InvalidOperationException("The resident stopped showing the retained fixture.");
                }
                finally { session.Close(); }

                Wait(delegate { return VisiblePeek(pid) == IntPtr.Zero; }, 2400, "Closing the owned session left its preview visible.");
                if (runner.HasExited) throw new InvalidOperationException("Closing the retained window exited the resident process.");
                Console.WriteLine("Retained Peek resident smoke passed.");
            }
        }
    }
}
