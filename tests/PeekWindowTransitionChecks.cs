using System;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;

namespace TrackpadForceClick
{
    internal static class PeekWindowTransitionChecks
    {
        private const int ShowStaleMessage = 0x8020;
        private const int ResizeMessage = 0x8021;
        private const int HideMessage = 0x8022;
        private const int ExitMessage = 0x8023;
        private const int DefaultRegion = 0;
        private const int EmptyRegion = 1;
        private static readonly Color OldContent = Color.FromArgb(235, 38, 73);
        private static readonly Color NewContent = Color.FromArgb(37, 216, 94);
        private static readonly Color DesktopFixture = Color.FromArgb(23, 78, 149);

        private sealed class Fixture : Form
        {
            internal Fixture()
            {
                FormBorderStyle = FormBorderStyle.None;
                ShowInTaskbar = false;
                AutoScaleMode = AutoScaleMode.None;
                StartPosition = FormStartPosition.Manual;
                Text = "TrackpadForceClick transition test fixture";
                BackColor = OldContent;
            }

            protected override CreateParams CreateParams
            {
                get
                {
                    CreateParams result = base.CreateParams;
                    result.ExStyle |= 0x08000000 | 0x80; // WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW
                    return result;
                }
            }

            internal void Place(Rectangle bounds, bool show)
            {
                uint flags = 0x0010; // SWP_NOACTIVATE
                if (show) flags |= 0x0040; // SWP_SHOWWINDOW
                Check(Native.SetWindowPos(Handle, new IntPtr(-1), bounds.X, bounds.Y, bounds.Width, bounds.Height, flags),
                    "position the synthetic Peek window without taking focus");
            }

            protected override void WndProc(ref Message message)
            {
                if (message.Msg == ShowStaleMessage)
                {
                    BackColor = OldContent;
                    Place(OldBounds(), true);
                }
                else if (message.Msg == ResizeMessage)
                {
                    BackColor = NewContent;
                    Place(NewBounds(), true);
                }
                else if (message.Msg == HideMessage)
                {
                    ShowWindow(Handle, 0);
                    Place(OldBounds(), false);
                }
                else if (message.Msg == ExitMessage) Application.ExitThread();
                else base.WndProc(ref message);
            }
        }

        internal static void RunFixture()
        {
            using (var fixture = new Fixture())
            {
                fixture.Place(OldBounds(), false);
                Console.WriteLine("TRANSITION-FIXTURE-HWND " + fixture.Handle.ToInt64().ToString(CultureInfo.InvariantCulture));
                Console.Out.Flush();
                Application.Run();
            }
        }

        internal static void Smoke()
        {
            if (!System.Windows.SystemParameters.ClientAreaAnimation)
            {
                Console.WriteLine("Peek window transition smoke skipped because Windows animations are disabled.");
                return;
            }
            var start = new ProcessStartInfo(Application.ExecutablePath, "--peek-transition-fixture") {
                UseShellExecute = false, RedirectStandardOutput = true, CreateNoWindow = true
            };
            using (var child = new Process { StartInfo = start })
            {
                long handle = 0;
                child.OutputDataReceived += delegate(object sender, DataReceivedEventArgs args) {
                    const string prefix = "TRANSITION-FIXTURE-HWND ";
                    string line = args.Data;
                    long value;
                    if (line != null && line.StartsWith(prefix, StringComparison.Ordinal) &&
                        long.TryParse(line.Substring(prefix.Length), NumberStyles.Integer, CultureInfo.InvariantCulture, out value))
                        Interlocked.Exchange(ref handle, value);
                };
                Check(child.Start(), "start an isolated native-window fixture process");
                child.BeginOutputReadLine();
                IntPtr window = IntPtr.Zero;
                IntPtr foreground = Native.GetForegroundWindow();
                try
                {
                    PumpUntil(delegate { return Interlocked.Read(ref handle) != 0 || child.HasExited; }, 5000,
                        "wait for the fixture window handle");
                    window = new IntPtr(Interlocked.Read(ref handle));
                    Check(window != IntPtr.Zero && Native.OwnedBy(window, child.Id) && !Native.IsWindowVisible(window),
                        "fixture is an owned, initially hidden external window");
                    CheckOldSizeThenHandoff(window, child.Id);
                    CheckEarlyRelease(window, child.Id);
                    IntPtr finalForeground = Native.GetForegroundWindow();
                    using (var self = Process.GetCurrentProcess())
                        Check(finalForeground == foreground ||
                            (!Native.OwnedBy(finalForeground, child.Id) && !Native.OwnedBy(finalForeground, self.Id)),
                            "neither the transition nor the native fixture acquires focus");
                }
                finally
                {
                    PeekWindowTransition.Shutdown();
                    if (window != IntPtr.Zero && !child.HasExited && Native.OwnedBy(window, child.Id))
                        Native.PostMessage(window, ExitMessage, IntPtr.Zero, IntPtr.Zero);
                    if (!child.WaitForExit(2000)) { child.Kill(); child.WaitForExit(); }
                }
            }
            Console.WriteLine("Peek window transition smoke passed: no stale-size pixels, final native handoff, settled and early-release shrink, mask cleanup, and focus preservation.");
        }

        private static void CheckOldSizeThenHandoff(IntPtr window, int pid)
        {
            Rectangle stale = OldBounds(), final = NewBounds();
            var pointOutsideFinal = new Point(stale.Right - 30, stale.Bottom - 30);
            var finalCenter = new Point(final.Left + final.Width / 2, final.Top + final.Height / 2);
            var transition = CreateTransition(window, pid);
            Rectangle sampleBounds = Rectangle.Union(stale, new Rectangle(stale.Left - 44, stale.Top, 38, 40));
            using (var backdrop = new Fixture { BackColor = DesktopFixture })
            using (var sampler = new DesktopSampler(sampleBounds))
            {
                backdrop.Place(sampleBounds, true);
                PumpUntil(delegate { return PixelIs(finalCenter, DesktopFixture); }, 1100, "lay down a known test backdrop");
                CheckPixelsThroughHandoff(window, pid, transition, stale, final, pointOutsideFinal, finalCenter, sampler);
            }
        }

        private static void CheckPixelsThroughHandoff(IntPtr window, int pid, PeekWindowTransition transition,
            Rectangle stale, Rectangle final, Point pointOutsideFinal, Point finalCenter, DesktopSampler sampler)
        {
            transition.PrepareHidden(window, pid);
            Check(Region(window) == EmptyRegion, "apply the pre-show mask before any stale pixels can be composed");

            Send(window, ShowStaleMessage);
            PumpUntil(delegate { return Native.IsWindowVisible(window); }, 1200, "the fixture enters its old visible size");
            PumpFor(60);
            Check(Region(window) == EmptyRegion && FrameIs(window, stale),
                "the old geometry remains available for tracking while clipped");
            Check(!PixelIs(pointOutsideFinal, OldContent), "the stale area never shows old fixture pixels");

            Send(window, ResizeMessage);
            PumpUntil(delegate { return FrameIs(window, final); }, 1200, "the fixture lays out the replacement content");
            Check(Region(window) == EmptyRegion, "resizing the native window does not remove the pre-show mask");
            var opening = new MotionSamples(final);
            var lateEdge = new Point(final.Right - 12, finalCenter.Y);
            PumpUntil(delegate {
                Rectangle painted = sampler.FindColor(NewContent);
                opening.Add(painted);
                Check(!sampler.Matches(pointOutsideFinal, OldContent), "no pre-open stale layout pixels are exposed");
                if (opening.IsIntermediate(painted))
                    Check(sampler.Matches(lateEdge, DesktopFixture), "outside the growing frame the desktop stays in view");
                return Region(window) == DefaultRegion && PixelIs(finalCenter, NewContent) && opening.ObservedFinal;
            }, 2300, "handoff exposes the real replacement window at its final size");
            Check(opening.IntermediateSizes >= 2, "opening enlarges native preview pixels through intermediate sizes");
            Check(!opening.Duplicate && !opening.Reappeared, "opening has a single continuous preview");
            Check(Native.IsWindowVisible(window) && FrameIs(window, final) && !PixelIs(pointOutsideFinal, OldContent),
                "release the mask at the final bounds without exposing the old-size area");

            PumpFor(90); // allow the final, live-window handoff surface to disappear
            var closing = new MotionSamples(final);
            closing.Add(sampler.FindColor(NewContent));
            Check(closing.ObservedFinal, "the outgoing native frame is visibly settled");
            int closeCalls = 0;
            Check(transition.Close(window, delegate {
                closeCalls++;
                Send(window, HideMessage);
            }), "start the shrink of a fully visible native preview");
            PumpUntil(delegate {
                Rectangle painted = sampler.FindColor(NewContent);
                closing.Add(painted);
                if (closing.IsIntermediate(painted))
                    Check(sampler.Matches(lateEdge, DesktopFixture), "outside the shrinking frame the desktop stays in view");
                return closeCalls == 1 && !Native.IsWindowVisible(window) &&
                    Region(window) == DefaultRegion && painted.IsEmpty;
            }, 1200,
                "wait for a completed shrink and native close");
            Check(closing.IntermediateSizes >= 2, "closing contracts native preview pixels through intermediate sizes");
            Check(!closing.Duplicate && !closing.Reappeared, "closing has no second full preview or disappearing and reappearing frame");
            Check(closeCalls == 1 && FrameIs(window, stale), "settled close runs once and returns Peek to its hidden state");
        }

        private sealed class MotionSamples
        {
            private readonly Rectangle final;
            private bool hasSeenContent, sampledGap;
            private int lastWidth;
            internal int IntermediateSizes;
            internal bool Duplicate, Reappeared, ObservedFinal;

            internal MotionSamples(Rectangle final) { this.final = final; }

            internal bool IsIntermediate(Rectangle painted)
            {
                return !painted.IsEmpty && painted.Left < final.Left - 4 && painted.Width < final.Width - 5;
            }

            internal void Add(Rectangle painted)
            {
                if (painted.IsEmpty)
                {
                    sampledGap |= hasSeenContent;
                    return;
                }
                Reappeared |= sampledGap;
                hasSeenContent = true;
                ObservedFinal |= painted.Left >= final.Left - 3 && painted.Right >= final.Right - 4;
                if (painted.Left >= final.Left - 4) return;
                Duplicate |= painted.Right >= final.Right - 4;
                if (IsIntermediate(painted) && painted.Width != lastWidth)
                {
                    lastWidth = painted.Width;
                    IntermediateSizes++;
                }
            }
        }

        // Capture the composed desktop including layered WPF overlays. Use one
        // crop per sample so widely separated pixels refer to the same frame.
        private sealed class DesktopSampler : IDisposable
        {
            private readonly Rectangle bounds;
            private readonly Bitmap frame;
            private readonly Graphics target;
            private readonly IntPtr desktop;
            private readonly byte[] row;

            internal DesktopSampler(Rectangle bounds)
            {
                this.bounds = bounds;
                frame = new Bitmap(bounds.Width, bounds.Height, PixelFormat.Format32bppRgb);
                target = Graphics.FromImage(frame);
                desktop = GetDC(IntPtr.Zero);
                row = new byte[bounds.Width * 4];
            }

            internal Rectangle FindColor(Color expected)
            {
                IntPtr output = target.GetHdc();
                try
                {
                    Check(desktop != IntPtr.Zero &&
                        BitBlt(output, 0, 0, bounds.Width, bounds.Height, desktop, bounds.X, bounds.Y, 0x40CC0020),
                        "capture composed fixture pixels");
                }
                finally { target.ReleaseHdc(output); }

                int left = bounds.Width, right = -1, top = bounds.Height, bottom = -1;
                BitmapData data = frame.LockBits(new Rectangle(Point.Empty, bounds.Size), ImageLockMode.ReadOnly,
                    PixelFormat.Format32bppRgb);
                try
                {
                    for (int y = 0; y < bounds.Height; y += 2)
                    {
                        Marshal.Copy(IntPtr.Add(data.Scan0, y * data.Stride), row, 0, row.Length);
                        for (int x = 0; x < bounds.Width; x += 2)
                        {
                            int offset = x * 4;
                            if (Math.Abs(row[offset] - expected.B) >= 6 || Math.Abs(row[offset + 1] - expected.G) >= 6 ||
                                Math.Abs(row[offset + 2] - expected.R) >= 6) continue;
                            left = Math.Min(left, x);
                            right = Math.Max(right, x);
                            top = Math.Min(top, y);
                            bottom = Math.Max(bottom, y);
                        }
                    }
                }
                finally { frame.UnlockBits(data); }
                return right < 0 ? Rectangle.Empty :
                    Rectangle.FromLTRB(bounds.X + left, bounds.Y + top, bounds.X + right + 2, bounds.Y + bottom + 2);
            }

            internal bool Matches(Point pixel, Color expected)
            {
                Color actual = frame.GetPixel(pixel.X - bounds.X, pixel.Y - bounds.Y);
                return Math.Abs(actual.R - expected.R) < 6 && Math.Abs(actual.G - expected.G) < 6 &&
                    Math.Abs(actual.B - expected.B) < 6;
            }

            public void Dispose()
            {
                if (desktop != IntPtr.Zero) ReleaseDC(IntPtr.Zero, desktop);
                target.Dispose();
                frame.Dispose();
            }
        }

        private static void CheckEarlyRelease(IntPtr window, int pid)
        {
            var transition = CreateTransition(window, pid);
            transition.PrepareHidden(window, pid);
            Check(Region(window) == EmptyRegion, "second gesture owns the pre-show mask");
            Send(window, ShowStaleMessage);
            PumpUntil(delegate { return Native.IsWindowVisible(window); }, 1200, "second native preview starts under the mask");
            int closeCalls = 0;
            Check(transition.Close(window, delegate {
                closeCalls++;
                Send(window, HideMessage);
            }), "early physical release reverses the pending opening");
            PumpUntil(delegate { return closeCalls == 1 && !Native.IsWindowVisible(window) && Region(window) == DefaultRegion; },
                1800, "early release closes exactly once and restores the window region");
        }

        private static PeekWindowTransition CreateTransition(IntPtr window, int pid)
        {
            Rectangle stale = OldBounds();
            var anchor = new Rectangle(stale.Left - 42, stale.Top + 12, 28, 28);
            var transition = PeekWindowTransition.Create(anchor, delegate(IntPtr candidate) {
                return candidate == window && Native.OwnedBy(candidate, pid) && Native.IsWindowVisible(candidate);
            });
            Check(transition != null, "create a native transition on this monitor");
            return transition;
        }

        private static Rectangle OldBounds()
        {
            Rectangle area = Screen.PrimaryScreen.WorkingArea;
            int width = Math.Min(450, area.Width / 2);
            int height = Math.Min(280, area.Height / 2);
            return new Rectangle(area.Right - width - 25, area.Bottom - height - 28, width, height);
        }

        private static Rectangle NewBounds()
        {
            Rectangle stale = OldBounds();
            return new Rectangle(stale.Left + 30, stale.Top + 24, 160, 104);
        }

        private static bool FrameIs(IntPtr window, Rectangle expected)
        {
            Native.Rect actual;
            return Native.GetWindowRect(window, out actual) && actual.Left == expected.Left &&
                actual.Top == expected.Top && actual.Right == expected.Right && actual.Bottom == expected.Bottom;
        }

        private static bool PixelIs(Point point, Color expected)
        {
            using (var sample = new Bitmap(1, 1))
            using (Graphics graphics = Graphics.FromImage(sample))
            {
                graphics.CopyFromScreen(point, Point.Empty, sample.Size);
                Color pixel = sample.GetPixel(0, 0);
                return Math.Abs(pixel.R - expected.R) < 5 && Math.Abs(pixel.G - expected.G) < 5 &&
                    Math.Abs(pixel.B - expected.B) < 5;
            }
        }

        private static void Send(IntPtr window, uint message)
        {
            Check(Native.PostMessage(window, message, IntPtr.Zero, IntPtr.Zero), "send a command to the fixture");
        }

        private static void PumpUntil(Func<bool> condition, int timeout, string message)
        {
            var elapsed = Stopwatch.StartNew();
            while (elapsed.ElapsedMilliseconds < timeout)
            {
                Application.DoEvents();
                if (condition()) return;
                Thread.Sleep(4);
            }
            Check(condition(), message);
        }

        private static void PumpFor(int milliseconds)
        {
            var elapsed = Stopwatch.StartNew();
            while (elapsed.ElapsedMilliseconds < milliseconds) { Application.DoEvents(); Thread.Sleep(4); }
        }

        private static int Region(IntPtr window)
        {
            Native.Rect ignored;
            return GetWindowRgnBox(window, out ignored);
        }

        private static void Check(bool result, string message)
        {
            if (!result) throw new InvalidOperationException("Native Peek transition: " + message);
        }

        [DllImport("user32.dll")]
        private static extern int GetWindowRgnBox(IntPtr window, out Native.Rect bounds);

        [DllImport("user32.dll")]
        private static extern bool ShowWindow(IntPtr window, int command);

        [DllImport("user32.dll")]
        private static extern IntPtr GetDC(IntPtr window);

        [DllImport("user32.dll")]
        private static extern int ReleaseDC(IntPtr window, IntPtr dc);

        [DllImport("gdi32.dll")]
        private static extern bool BitBlt(IntPtr destination, int x, int y, int width, int height,
            IntPtr source, int sourceX, int sourceY, uint operation);
    }
}
