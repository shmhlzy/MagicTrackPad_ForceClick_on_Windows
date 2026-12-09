using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Forms;

namespace TrackpadForceClick
{
    // Peek continues to render its own live window. A short-lived opaque copy
    // of the background covers that window while a DWM thumbnail moves over it.
    internal sealed class PeekWindowTransition
    {
        private enum Phase { Idle, Layout, CoveredOpen, Opening, Handoff, Ready, ClosingFrame, CoveredClose, Closing, Retiring }
        private const int OpenLimitMs = 1600;
        private const int BackgroundLifetimeMs = 4200;
        private static readonly HashSet<PeekWindowTransition> pending = new HashSet<PeekWindowTransition>();

        private readonly Rectangle anchor, monitor;
        private readonly Func<IntPtr, bool> matches;
        private readonly Stopwatch phaseAge = new Stopwatch();
        private readonly Stopwatch openingAge = new Stopwatch();
        private readonly Stopwatch layoutAge = new Stopwatch();
        private readonly Stopwatch backgroundAge = new Stopwatch();
        private readonly Timer timer;
        private PeekWindowMask mask;
        private PeekBackdrop backdrop;
        private Bitmap background;
        private PeekWindowTransitionSurface surface;
        private Rectangle oldBounds, layout, finalBounds, backdropBounds;
        private IntPtr window;
        private int pid;
        private Phase phase;
        private bool sawNativeWindow, hideObserved;
        private Action closeNative;
        private Func<bool> nativeFinished;

        private PeekWindowTransition(Rectangle anchor, Rectangle monitor, Func<IntPtr, bool> matches)
        {
            this.anchor = anchor;
            this.monitor = monitor;
            this.matches = matches;
            timer = new Timer { Interval = 16 };
            timer.Tick += delegate { TryTransition(Observe); };
        }

        internal static PeekWindowTransition Create(Rectangle origin, Func<IntPtr, bool> matches)
        {
            if (origin.IsEmpty || !SystemParameters.ClientAreaAnimation) return null;
            Rectangle monitor = Screen.FromRectangle(origin).Bounds;
            Rectangle anchor = Rectangle.Intersect(origin, monitor);
            return anchor.Width > 0 && anchor.Height > 0 ? new PeekWindowTransition(anchor, monitor, matches) : null;
        }

        // Only a hidden, verified Peek HWND can be protected before the first
        // frame. If that opportunity was missed, leave its native display alone.
        internal bool PrepareHidden(IntPtr target, int processId)
        {
            if (phase != Phase.Idle || target == IntPtr.Zero || Native.IsWindowVisible(target)) return false;
            try
            {
                PeekWindowMirror.TryGetFrameBounds(target, out oldBounds);
                mask = PeekWindowMask.TryAcquire(target, processId);
                if (mask == null) return false;
                window = target;
                pid = processId;
                layout = Rectangle.Empty;
                sawNativeWindow = false;
                openingAge.Restart();
                Start(Phase.Layout);
                return true;
            }
            catch (Exception ex) { Debug.WriteLine(ex); Reset(); return false; }
        }

        internal void CancelOpen()
        {
            if (!IsClosing) Reset();
        }

        private bool IsClosing
        {
            get { return phase == Phase.ClosingFrame || phase == Phase.CoveredClose ||
                         phase == Phase.Closing || phase == Phase.Retiring; }
        }

        internal bool Close(IntPtr target, Action close, Func<bool> finished = null)
        {
            if (IsClosing) return true;
            if (phase == Phase.Layout || phase == Phase.CoveredOpen || (phase == Phase.Opening && surface == null))
            {
                closeNative = close;
                nativeFinished = finished;
                Retire();
                return true;
            }
            if (phase == Phase.Opening && surface != null && MatchesFinalBounds())
            {
                closeNative = close;
                nativeFinished = finished;
                StartShrink();
                return true;
            }
            if (phase != Phase.Ready || target != window || background == null ||
                backgroundAge.ElapsedMilliseconds > BackgroundLifetimeMs || !MatchesFinalBounds() || !IsUnobstructed(window, finalBounds))
            {
                Reset();
                return false;
            }

            try
            {
                // At full size the DWM copy and the native frame coincide.
                // Put the backdrop between them only after the copy has painted.
                surface = PeekWindowTransitionSurface.TryShow(window, anchor, finalBounds, false);
                if (surface == null) { Reset(); return false; }
                closeNative = close;
                nativeFinished = finished;
                Start(Phase.ClosingFrame);
                return true;
            }
            catch (Exception ex) { Debug.WriteLine(ex); Reset(); return false; }
        }

        private void Start(Phase next)
        {
            phase = next;
            phaseAge.Restart();
            pending.Add(this);
            timer.Interval = next == Phase.Ready ? 130 : 16;
            timer.Start();
        }

        private void TryTransition(Action transition)
        {
            try { transition(); }
            catch (Exception ex) { Debug.WriteLine(ex); Recover(); }
        }

        private void Observe()
        {
            switch (phase)
            {
                case Phase.Layout: ObserveLayout(); break;
                case Phase.CoveredOpen: OpenBehindCover(); break;
                case Phase.Opening: ObserveOpening(); break;
                case Phase.Handoff:
                    if (phaseAge.ElapsedMilliseconds >= 24)
                    {
                        DropSurface();
                        Start(Phase.Ready);
                    }
                    break;
                case Phase.Ready:
                    if (backgroundAge.ElapsedMilliseconds > BackgroundLifetimeMs || !MatchesFinalBounds()) Reset();
                    break;
                case Phase.ClosingFrame:
                    if (!MatchesFinalBounds()) { FinishClose(); break; }
                    if (phaseAge.ElapsedMilliseconds < 36) break;
                    backdrop = PeekBackdrop.Show(backdropBounds, background, surface.Handle);
                    if (backdrop == null) { FinishClose(); break; }
                    Start(Phase.CoveredClose);
                    break;
                case Phase.CoveredClose:
                    if (!MatchesFinalBounds()) { FinishClose(); break; }
                    if (phaseAge.ElapsedMilliseconds >= 16) StartShrink();
                    break;
                case Phase.Closing:
                    if (!MatchesFinalBounds() || phaseAge.ElapsedMilliseconds >= 440) FinishClose();
                    break;
                case Phase.Retiring: ObserveRetirement(); break;
            }
        }

        private void ObserveLayout()
        {
            if (mask == null || !mask.IsApplied || openingAge.ElapsedMilliseconds >= OpenLimitMs)
            {
                Reset();
                return;
            }
            sawNativeWindow |= Native.IsWindowVisible(window);
            Rectangle bounds;
            uint cloaked;
            if (!matches(window) ||
                (DwmGetWindowAttribute(window, 14, out cloaked, sizeof(uint)) == 0 && cloaked != 0) ||
                !PeekWindowMirror.TryGetFrameBounds(window, out bounds) || !monitor.Contains(bounds))
                return;
            if (bounds != layout)
            {
                layout = bounds;
                layoutAge.Restart();
            }
            if (layoutAge.ElapsedMilliseconds < (bounds == oldBounds ? 165 : 65)) return;

            finalBounds = bounds;
            int padding = Math.Max(12, (int)GetDpiForWindow(window) / 8);
            backdropBounds = Rectangle.Intersect(monitor, Rectangle.Inflate(bounds, padding, padding));
            background = PeekBackdrop.Capture(backdropBounds);
            if (background == null) { Reset(); return; }
            backdrop = PeekBackdrop.Show(backdropBounds, background);
            if (backdrop == null) { Reset(); return; }
            backgroundAge.Restart();
            Start(Phase.CoveredOpen);
        }

        private void OpenBehindCover()
        {
            if (!MatchesFinalBounds())
            {
                DropBackdrop();
                ForgetBackground();
                if (mask == null || !mask.IsApplied) { Reset(); return; }
                layout = Rectangle.Empty;
                Start(Phase.Layout);
                return;
            }
            if (phaseAge.ElapsedMilliseconds < 24) return;
            mask.Dispose();
            Start(Phase.Opening);
        }

        private void ObserveOpening()
        {
            if (!MatchesFinalBounds() || phaseAge.ElapsedMilliseconds >= 620) { Reset(); return; }
            if (surface != null || phaseAge.ElapsedMilliseconds < 38 || (mask != null && mask.IsApplied)) return;
            mask = null;
            surface = PeekWindowTransitionSurface.TryShow(window, anchor, finalBounds, true);
            if (surface == null || !surface.AnimateTo(finalBounds, false, delegate { TryTransition(Reveal); })) Reset();
        }

        private void Reveal()
        {
            if (phase != Phase.Opening) return;
            if (!MatchesFinalBounds()) { Reset(); return; }
            // The mirror is already at the exact native rectangle. Remove the
            // cover first so the very same live contents are under that mirror.
            DropBackdrop();
            Start(Phase.Handoff);
        }

        private bool MatchesFinalBounds()
        {
            Rectangle bounds;
            return matches(window) && PeekWindowMirror.TryGetFrameBounds(window, out bounds) && bounds == finalBounds;
        }

        private void StartShrink()
        {
            Start(Phase.Closing);
            if (!surface.AnimateTo(anchor, true, delegate { TryTransition(FinishClose); })) FinishClose();
        }

        private void FinishClose()
        {
            if (!IsClosing || phase == Phase.Retiring) return;
            Retire();
        }

        private void Retire()
        {
            if (mask != null && !mask.IsApplied) mask = null;
            // Keep the actual Peek behind the background until the last shrink
            // frame. Clip its outgoing window before WM_CLOSE to suppress DWM's
            // own stationary closing ghost. If that fails, leave the cover up.
            if (mask == null && backdrop != null && MatchesFinalBounds())
                mask = PeekWindowMask.TryAcquire(window, pid);
            DropSurface();
            sawNativeWindow |= Native.IsWindowVisible(window);
            hideObserved = false;
            Start(Phase.Retiring);
            SendNativeClose();
        }

        private void ObserveRetirement()
        {
            bool visible = Native.IsWindowVisible(window);
            sawNativeWindow |= visible;
            bool retired = (nativeFinished != null && nativeFinished()) || (sawNativeWindow && !visible);
            if (retired && (mask != null || backdrop == null)) { Reset(); return; }
            if (retired && !hideObserved)
            {
                hideObserved = true;
                phaseAge.Restart();
            }
            if ((hideObserved && phaseAge.ElapsedMilliseconds >= 175) ||
                phaseAge.ElapsedMilliseconds >= (sawNativeWindow ? 850 : 2200)) Reset();
        }

        private void SendNativeClose()
        {
            var close = closeNative;
            closeNative = null;
            if (close != null) close();
        }

        private void Recover()
        {
            try { if (IsClosing) SendNativeClose(); }
            finally { Reset(); }
        }

        private void Reset()
        {
            // Reveal the genuine native window before removing a cover which
            // might be the only current foreground picture.
            if (mask != null) { mask.Dispose(); mask = null; }
            DropBackdrop();
            DropSurface();
            ForgetBackground();
            closeNative = null;
            nativeFinished = null;
            phase = Phase.Idle;
            timer.Stop();
            pending.Remove(this);
        }

        private void DropSurface()
        {
            if (surface == null) return;
            surface.Dismiss();
            surface = null;
        }

        private void DropBackdrop()
        {
            if (backdrop == null) return;
            backdrop.Dispose();
            backdrop = null;
        }

        private void ForgetBackground()
        {
            if (background == null) return;
            background.Dispose();
            background = null;
        }

        private static bool IsUnobstructed(IntPtr window, Rectangle bounds)
        {
            var center = new System.Drawing.Point(bounds.Left + bounds.Width / 2, bounds.Top + bounds.Height / 2);
            if (Native.GetAncestor(Native.WindowFromPhysicalPoint(center), 2) != window) return false;
            IntPtr above = window;
            int visited = 0;
            while ((above = GetWindow(above, 3)) != IntPtr.Zero) // GW_HWNDPREV
            {
                if (++visited > 256) return false;
                if (!Native.IsWindowVisible(above) || IsIconic(above)) continue;
                uint cloaked;
                if (DwmGetWindowAttribute(above, 14, out cloaked, sizeof(uint)) == 0 && cloaked != 0) continue;
                Rectangle overlay;
                if (PeekWindowMirror.TryGetFrameBounds(above, out overlay) && overlay.IntersectsWith(bounds)) return false;
            }
            return true;
        }

        internal static bool FinishPreviousClose()
        {
            bool found = false;
            foreach (var transition in new List<PeekWindowTransition>(pending))
            {
                if (!transition.IsClosing) continue;
                found = true;
                if (transition.phase != Phase.Retiring) transition.TryTransition(transition.FinishClose);
            }
            return found;
        }

        internal static void Shutdown()
        {
            foreach (var transition in new List<PeekWindowTransition>(pending))
                transition.Recover();
        }

        [DllImport("user32.dll")] private static extern IntPtr GetWindow(IntPtr window, uint command);
        [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr window);
        [DllImport("user32.dll")] private static extern uint GetDpiForWindow(IntPtr window);
        [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(IntPtr window, uint attribute, out uint value, int size);
    }
}
