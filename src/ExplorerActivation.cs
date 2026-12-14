using System;
using System.Drawing;

namespace TrackpadForceClick
{
    // The click can reach Raw Input before the shell surface becomes the foreground
    // window. Keep the original surface and a short, cancellable retry window.
    internal sealed class ExplorerActivation
    {
        internal const int MaxWaitMs = 360;
        private readonly IntPtr root, foregroundAtDown, viewAtDown, coveringRetainedWindow;
        private readonly bool desktop, picker;
        internal readonly SearchSource Search;
        private readonly Point point;
        internal bool IsDesktopSurface { get { return desktop; } }
        internal bool IsPickerSurface { get { return picker; } }
        internal int WaitLimitMs { get { return picker ? 600 : MaxWaitMs; } }

        internal ExplorerActivation(IntPtr root, bool desktop, IntPtr foreground, Point point,
            IntPtr view = default(IntPtr), IntPtr coveringRetainedWindow = default(IntPtr), bool picker = false,
            SearchSource search = SearchSource.None)
        {
            this.root = root; this.desktop = desktop; foregroundAtDown = foreground; this.point = point; viewAtDown = view;
            this.coveringRetainedWindow = coveringRetainedWindow;
            this.picker = picker;
            Search = search;
        }

        internal static ExplorerActivation CaptureDown(IntPtr retainedWindow = default(IntPtr))
        {
            Point at;
            if (!Native.GetPhysicalCursorPos(out at)) return null;
            IntPtr hit = Native.WindowFromPhysicalPoint(at);
            IntPtr root = Native.GetAncestor(hit, 2);
            IntPtr foreground = Native.GetForegroundWindow();
            if (retainedWindow != IntPtr.Zero && root == retainedWindow)
            {
                var covered = Preview.CaptureBehindRetainedPreview(at, retainedWindow, foreground);
                return covered == null ? null : new ExplorerActivation(covered.Foreground, covered.Desktop,
                    foreground, at, covered.ShellView, retainedWindow, covered.CommonPicker, covered.Search);
            }
            string type = Native.ClassName(root);
            var search = IsDesktop(type) || type == "CabinetWClass" || type == "ExploreWClass" ? null :
                SearchResultSelection.Surface(at, hit, root, foreground);
            if (search != null) return new ExplorerActivation(root, false, foreground, at, hit, retainedWindow, search: search.Search);
            if (type == Preview.CommonDialogClass)
            {
                var target = Preview.CommonPickerItemSurface(at, hit, root, foreground);
                if (target == null && !Preview.MayAwaitCommonPickerView(at, hit, root)) return null;
                return new ExplorerActivation(root, false, foreground, at,
                    target == null ? IntPtr.Zero : target.ShellView, retainedWindow, picker: true);
            }
            bool desktop = IsDesktop(type);
            if (!desktop && type != "CabinetWClass" && type != "ExploreWClass") return null;
            IntPtr view = IntPtr.Zero;
            if (!desktop)
                for (IntPtr h = hit; h != root && h != IntPtr.Zero; h = Native.GetAncestor(h,1))
                    if (Native.ClassName(h) == "SHELLDLL_DefView") { view = h; break; }
            return new ExplorerActivation(root, desktop, foreground, at, view, retainedWindow);
        }

        private static bool IsDesktop(string type) { return type == "Progman" || type == "WorkerW"; }
        private bool AtOrigin(Point at) { return Math.Abs(at.X - point.X) <= 4 && Math.Abs(at.Y - point.Y) <= 4; }
        private bool MatchesRoot(IntPtr value, bool isDesktop) { return value == root || (desktop && isDesktop); }

        internal bool Accept(PreviewTarget candidate)
        {
            return candidate != null && candidate.Search == Search && candidate.CommonPicker == picker && AtOrigin(candidate.Point) &&
                MatchesRoot(candidate.Foreground,candidate.Desktop) &&
                (viewAtDown == IntPtr.Zero || (candidate.ShellView != IntPtr.Zero ? candidate.ShellView == viewAtDown :
                 candidate.Hit == viewAtDown || Native.IsChild(viewAtDown,candidate.Hit)));
        }

        internal PreviewTarget CaptureTarget()
        {
            if (coveringRetainedWindow != IntPtr.Zero)
            {
                Point at;
                if (!Native.GetPhysicalCursorPos(out at) || !AtOrigin(at)) return null;
                if (PeekImageWindow.RetainedWindowCovers(coveringRetainedWindow, at))
                {
                    var covered = Preview.CaptureBehindRetainedPreview(at, coveringRetainedWindow, foregroundAtDown);
                    if (Accept(covered)) return covered;
                }
            }
            if (Search != SearchSource.None)
            {
                var candidate = SearchResultSelection.Capture(root, foregroundAtDown);
                return Accept(candidate) ? candidate : null;
            }
            return CaptureTarget(Preview.Capture, Preview.CaptureDesktopAtPoint,
                picker ? (Func<IntPtr,IntPtr,PreviewTarget>)Preview.CapturePickerAtPoint : Preview.CaptureExplorerAtPoint);
        }

        internal PreviewTarget CaptureTarget(Func<PreviewTarget> foregroundCapture, Func<IntPtr,PreviewTarget> desktopCapture,
            Func<IntPtr,IntPtr,PreviewTarget> explorerCapture = null)
        {
            // On the first continuous click on a desktop icon, Windows can keep
            // GetForegroundWindow() at NULL until *after* the physical button-up,
            // or drop it while the shell selection is being read asynchronously.
            if (desktop)
            {
                var physical = desktopCapture(foregroundAtDown);
                if (Accept(physical)) return physical;
            }
            else if (explorerCapture != null)
            {
                // Selection and foreground activation can both lag the physical
                // down in a file view, including for an already active Explorer.
                var physical = explorerCapture(root,foregroundAtDown);
                if (Accept(physical)) return physical;
            }
            var target = foregroundCapture();
            return Accept(target) ? target : null;
        }

        internal bool CanWait(int elapsed, Point at, IntPtr hitRoot, bool hitDesktop, IntPtr foreground, bool foregroundDesktop)
        {
            return elapsed >= 0 && elapsed < WaitLimitMs && AtOrigin(at) && MatchesRoot(hitRoot,hitDesktop) &&
                (foreground == IntPtr.Zero || foreground == foregroundAtDown || MatchesRoot(foreground,foregroundDesktop));
        }

        internal bool StillWaitingForActivation(int elapsed)
        {
            Point at;
            if (!Native.GetPhysicalCursorPos(out at)) return false;
            IntPtr hit = Native.GetAncestor(Native.WindowFromPhysicalPoint(at), 2);
            IntPtr foreground = Native.GetForegroundWindow();
            if (coveringRetainedWindow != IntPtr.Zero && hit == coveringRetainedWindow && elapsed >= 0 &&
                elapsed < WaitLimitMs && AtOrigin(at))
                return Accept(Preview.CaptureBehindRetainedPreview(at, coveringRetainedWindow, foregroundAtDown));
            return CanWait(elapsed,at,hit,IsDesktop(Native.ClassName(hit)),foreground,IsDesktop(Native.ClassName(foreground)));
        }
    }
}
