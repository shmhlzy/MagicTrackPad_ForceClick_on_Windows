using System;
using System.Diagnostics;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using PixelRect = System.Drawing.Rectangle;
using Timer = System.Windows.Forms.Timer;

namespace TrackpadForceClick
{
    // The only visible pixels in this HWND come from the live DWM thumbnail.
    // The state machine owns the source and restores it around the handoff.
    internal sealed class PeekWindowTransitionSurface
    {
        private const double MaxFrameMilliseconds = 1000.0 / 48;
        private const int OpeningMilliseconds = 170, ClosingMilliseconds = 150;
        private const uint ShowNoActivate = 0x0040 | 0x0010;
        private static readonly IntPtr Topmost = new IntPtr(-1);

        private readonly PixelRect viewport;
        private readonly HwndSource host;
        private PeekWindowMirror mirror;
        private Timer deadline;
        private PixelRect from, to;
        private TimeSpan? lastFrame;
        private double elapsedMilliseconds;
        private int duration;
        private bool rendering, settled;
        private Action reached;

        internal PixelRect VisibleBounds { get; private set; }
        internal bool IsDisposed { get; private set; }
        internal IntPtr Handle { get { return IsDisposed ? IntPtr.Zero : host.Handle; } }

        private PeekWindowTransitionSurface(PixelRect viewport)
        {
            this.viewport = viewport;
            host = new HwndSource(new HwndSourceParameters("TrackpadForceClick Peek Transition") {
                WindowStyle = unchecked((int)0x80000000), // WS_POPUP
                ExtendedWindowStyle = 0x08000000 | 0x0080 | 0x0020, // NOACTIVATE | TOOLWINDOW | TRANSPARENT
                UsesPerPixelOpacity = true,
                PositionX = viewport.X,
                PositionY = viewport.Y,
                Width = viewport.Width,
                Height = viewport.Height
            });
            try { host.RootVisual = new Canvas { Background = Brushes.Transparent, IsHitTestVisible = false }; }
            catch { host.Dispose(); throw; }
        }

        internal static PeekWindowTransitionSurface TryShow(IntPtr source, PixelRect anchor, PixelRect target, bool opening)
        {
            if (source == IntPtr.Zero || anchor.Width < 1 || anchor.Height < 1 ||
                target.Width < 1 || target.Height < 1) return null;

            var viewport = PixelRect.Union(anchor, target);
            PeekWindowTransitionSurface surface = null;
            try
            {
                surface = new PeekWindowTransitionSurface(viewport);
                surface.mirror = PeekWindowMirror.TryCreate(surface.host.Handle, source, viewport);
                if (surface.mirror == null || !surface.Draw(opening ? anchor : target) ||
                    !Native.SetWindowPos(surface.host.Handle, Topmost, viewport.X, viewport.Y,
                        viewport.Width, viewport.Height, ShowNoActivate))
                {
                    surface.Dismiss();
                    return null;
                }
                return surface;
            }
            catch (Exception ex)
            {
                Debug.WriteLine(ex);
                if (surface != null) surface.Dismiss();
                return null;
            }
        }

        internal bool AnimateTo(PixelRect bounds, bool closing, Action reached)
        {
            if (IsDisposed || bounds.Width < 1 || bounds.Height < 1 || !viewport.Contains(bounds)) return false;
            from = VisibleBounds;
            to = bounds;
            this.reached = reached;
            lastFrame = null;
            elapsedMilliseconds = 0;
            duration = closing ? ClosingMilliseconds : OpeningMilliseconds;
            settled = from == to;
            StopDeadline();
            deadline = new Timer { Interval = duration + 200 };
            deadline.Tick += delegate { Complete(Draw(to)); };
            deadline.Start();
            if (!rendering)
            {
                rendering = true;
                CompositionTarget.Rendering += RenderFrame;
            }
            return true;
        }

        internal void Dismiss()
        {
            if (IsDisposed) return;
            IsDisposed = true;
            reached = null;
            StopRendering();
            StopDeadline();
            if (mirror != null) mirror.Dispose();
            mirror = null;
            host.Dispose();
        }

        private void RenderFrame(object sender, EventArgs args)
        {
            TimeSpan now = ((RenderingEventArgs)args).RenderingTime;
            if (now == lastFrame) return;
            if (lastFrame.HasValue && now > lastFrame.Value)
                elapsedMilliseconds += Math.Min((now - lastFrame.Value).TotalMilliseconds, MaxFrameMilliseconds);
            lastFrame = now;
            if (settled)
            {
                Complete(true);
                return;
            }

            double time = Math.Min(1, elapsedMilliseconds / duration);
            double progress = time * time * (3 - 2 * time);
            var current = PixelRect.FromLTRB(
                Interpolate(from.Left, to.Left, progress), Interpolate(from.Top, to.Top, progress),
                Interpolate(from.Right, to.Right, progress), Interpolate(from.Bottom, to.Bottom, progress));
            if (!Draw(current))
            {
                Complete(false);
                return;
            }
            settled = time >= 1;
        }

        private bool Draw(PixelRect bounds)
        {
            if (mirror == null || !mirror.SetBounds(bounds)) return false;
            VisibleBounds = bounds;
            return true;
        }

        private void Complete(bool drawn)
        {
            if (IsDisposed) return;
            StopRendering();
            StopDeadline();
            Action notify = reached;
            reached = null;
            if (!drawn) Dismiss();
            if (notify != null) notify();
        }

        private void StopRendering()
        {
            if (!rendering) return;
            rendering = false;
            CompositionTarget.Rendering -= RenderFrame;
        }

        private void StopDeadline()
        {
            if (deadline == null) return;
            deadline.Dispose();
            deadline = null;
        }

        private static int Interpolate(int start, int end, double progress)
        {
            return (int)Math.Round(start + (end - start) * progress);
        }
    }
}
