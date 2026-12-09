using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Windows.Forms;

namespace TrackpadForceClick
{
    internal static class KeepPreviewChecks
    {
        private static void Check(bool passed, string message)
        {
            if (!passed) throw new InvalidOperationException("Retained Peek: " + message);
        }

        internal static int Run()
        {
            var unissued = new PreviewSession(null, null, null);
            Check(!unissued.KeepAfterRelease(), "pointer up cannot retain a session without a request");
            unissued.Close();
            Check(!unissued.KeepAfterRelease(), "a closed session cannot be retained");

            string reason;
            Check(WarmPeek.PriorRequest(true, true, true, out reason, true) == WarmResult.Retiring,
                "replacement can wait for its own resident window to close");
            Check(WarmPeek.PriorRequest(true, false, false, out reason, true) == WarmResult.Retiring,
                "replacement can wait for a canceled request that is not yet visible");
            Check(WarmPeek.PriorRequest(true, true, false, out reason, true) == WarmResult.Busy,
                "a different visible resident window still blocks a replacement");
            Check(WarmPeek.PriorRequest(false, true, false, out reason, true) == WarmResult.Busy,
                "an unrelated or unreleased preview is not considered retired");
            return 6;
        }

        // Optional smoke test for the exact-path route. Only the private process
        // created here is observed or closed. The user's resident Peek is untouched.
        internal static void PrivateSmoke(string peekExe)
        {
            if (string.IsNullOrWhiteSpace(peekExe) || !File.Exists(peekExe))
                throw new FileNotFoundException("Pass the path of PowerToys.Peek.UI.exe to the retained Peek smoke test.");
            string leaf = "TrackpadForceClick-owned-" + Guid.NewGuid().ToString("N") + ".txt";
            string path = Path.Combine(Path.GetTempPath(), leaf);
            File.WriteAllText(path, "Trackpad ForceClick retained preview smoke test");
            PreviewSession session = null;
            try
            {
                session = Preview.OpenFileForTest(path, peekExe, Console.WriteLine);
                int pid = session.ProcessId;
                Check(pid > 0 && session.KeepAfterRelease(), "a dispatched private preview can be kept before its window appears");
                using (var owner = Process.GetProcessById(pid))
                {
                    var watch = Stopwatch.StartNew();
                    IntPtr window = IntPtr.Zero;
                    while (watch.ElapsedMilliseconds < 18000 && !owner.HasExited)
                    {
                        Application.DoEvents();
                        window = session.WindowHandle;
                        var state = WarmPeek.InspectPresentation(window, pid, leaf, Path.GetFileNameWithoutExtension(leaf));
                        if (state == PeekAppearance.VisibleTarget || state == PeekAppearance.VisibleWithoutFocus) break;
                        window = IntPtr.Zero;
                        Thread.Sleep(10);
                    }
                    Check(window != IntPtr.Zero && Native.OwnedBy(window, pid), "the same private window appears after being retained");
                    watch.Restart();
                    while (watch.ElapsedMilliseconds < 550 && !owner.HasExited)
                    { Application.DoEvents(); Thread.Sleep(10); }
                    Check(!owner.HasExited && Native.IsWindowVisible(window) && Native.OwnedBy(window, pid),
                        "the retained preview stays visible past button release");
                    Check(Native.PostMessage(window, 0x0010, IntPtr.Zero, IntPtr.Zero), "the owned window accepts manual close");
                    watch.Restart();
                    while (!owner.HasExited && watch.ElapsedMilliseconds < 4500)
                    { Application.DoEvents(); Thread.Sleep(10); }
                    Check(owner.HasExited && !session.KeepAfterRelease(), "a manually closed preview cannot be retained again");
                }
                Console.WriteLine("Retained Peek private-process smoke passed.");
            }
            finally
            {
                if (session != null) session.Close();
                try { File.Delete(path); } catch (IOException) { }
            }
        }
    }
}
