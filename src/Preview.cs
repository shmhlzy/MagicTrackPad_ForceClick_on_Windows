using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Windows.Forms;

namespace TrackpadForceClick
{
    internal static class Preview
    {
        private static readonly object CustomPeekPathLock = new object();
        private static string customPeekPath;
        private static int customPeekPathCheckedAt;
        private static bool hasCustomPeekPathResult, refreshingCustomPath;

        private static bool IsDesktopWindow(IntPtr window)
        {
            string cls = Native.ClassName(window);
            return cls == "Progman" || cls == "WorkerW";
        }

        // A press on a desktop icon can leave GetForegroundWindow null until the
        // user releases the button. Bind to the actual desktop list under the
        // pointer, independently of the foreground used by the Peek hotkey.
        internal static PreviewTarget CaptureDesktopAtPoint(IntPtr foregroundAtDown)
        {
            Point point;
            if (!Native.GetPhysicalCursorPos(out point)) return null;
            return DesktopSurfaceAt(point, foregroundAtDown);
        }

        internal static PreviewTarget DesktopSurfaceAt(Point point, IntPtr foregroundAtDown)
        {
            foreach (int key in new int[] { 0x10, 0x11, 0x12, 0x5B, 0x5C })
                if (Native.GetAsyncKeyState(key) < 0) return null;
            IntPtr foreground = Native.GetForegroundWindow();
            if (!AllowsDesktopForeground(foregroundAtDown, foreground, IsDesktopWindow(foreground))) return null;
            IntPtr hit = Native.WindowFromPhysicalPoint(point);
            IntPtr root = Native.GetAncestor(hit,2);
            return DesktopItemSurface(point, hit, root, foregroundAtDown);
        }

        private static PreviewTarget DesktopItemSurface(Point point, IntPtr hit, IntPtr root, IntPtr foregroundAtDown)
        {
            if (!IsDesktopWindow(root) || Native.ClassName(hit) != "SysListView32" ||
                Native.ClassName(Native.GetAncestor(hit,1)) != "SHELLDLL_DefView") return null;
            return new PreviewTarget { Foreground = root, Hit = hit, Point = point, Desktop = true,
                DesktopFromPointer = true, ForegroundAtDown = foregroundAtDown };
        }

        internal static bool AllowsDesktopForeground(IntPtr atDown, IntPtr now, bool nowDesktop)
        {
            return now == IntPtr.Zero || now == atDown || nowDesktop;
        }

        internal static bool CanShareDesktop(PreviewTarget source, PreviewTarget foreground)
        {
            return source != null && source.DesktopFromPointer && source.DesktopItemSelected &&
                foreground != null && foreground.Desktop && !foreground.DesktopFromPointer &&
                foreground.Hit == source.Hit && foreground.Point == source.Point;
        }

        internal static PreviewTarget CaptureExplorerAtPoint(IntPtr originRoot, IntPtr foregroundAtDown)
        {
            Point point;
            return Native.GetPhysicalCursorPos(out point) ? ExplorerSurfaceAt(point,originRoot,foregroundAtDown) : null;
        }

        internal static PreviewTarget ExplorerSurfaceAt(Point point, IntPtr originRoot, IntPtr foregroundAtDown)
        {
            string cls = Native.ClassName(originRoot);
            if (cls != "CabinetWClass" && cls != "ExploreWClass") return null;
            foreach (int key in new int[] { 0x10,0x11,0x12,0x5b,0x5c })
                if (Native.GetAsyncKeyState(key) < 0) return null;
            IntPtr foreground = Native.GetForegroundWindow();
            if (foreground != IntPtr.Zero && foreground != foregroundAtDown && foreground != originRoot) return null;
            IntPtr hit = Native.WindowFromPhysicalPoint(point);
            if (Native.GetAncestor(hit,2) != originRoot) return null;
            return ExplorerItemSurface(point, hit, originRoot, foregroundAtDown);
        }

        private static PreviewTarget ExplorerItemSurface(Point point, IntPtr hit, IntPtr root, IntPtr foregroundAtDown)
        {
            // Win11 tabs host separate shell views under the same CabinetWClass.
            // A navigation-tree or address-bar hit cannot identify a file-view item.
            for (IntPtr view=hit; view!=IntPtr.Zero && view!=root; view=Native.GetAncestor(view,1))
                if (Native.ClassName(view) == "SHELLDLL_DefView")
                    return new PreviewTarget { Foreground=root, ForegroundAtDown=foregroundAtDown,
                        Hit=hit, ShellView=view, ExplorerFromPointer=true, Point=point };
            return null;
        }

        internal const string CommonDialogClass = "#32770";
        private const string PickerContainerClass = "DUIViewWndClassName";

        internal static PreviewTarget CommonPickerItemSurface(Point point, IntPtr hit, IntPtr dialog, IntPtr foregroundAtDown)
        {
            if (Native.ClassName(dialog) != CommonDialogClass) return null;
            IntPtr view = PickerViewAncestor(hit, dialog);
            if (view == IntPtr.Zero)
            {
                // Native hit testing can return a containing control while the
                // new item view is becoming available. Never cross a sibling control.
                view = Native.VisibleExplorerViewAt(dialog, point);
                if (view == IntPtr.Zero || (hit != dialog && !Native.IsChild(hit, view)) ||
                    PickerViewAncestor(view, dialog) != view) return null;
                hit = view;
            }
            return new PreviewTarget { Foreground = dialog, ForegroundAtDown = foregroundAtDown,
                Hit = hit, ShellView = view, CommonPicker = true, Point = point };
        }

        private static IntPtr PickerViewAncestor(IntPtr hit, IntPtr dialog)
        {
            IntPtr shellView = IntPtr.Zero;
            for (IntPtr window = hit; window != IntPtr.Zero && window != dialog; window = Native.GetAncestor(window, 1))
            {
                string type = Native.ClassName(window);
                if (type == "SHELLDLL_DefView" && Native.IsWindowVisible(window)) shellView = window;
                if (type == PickerContainerClass && shellView != IntPtr.Zero && Native.IsChild(dialog, window))
                    return shellView;
            }
            return IntPtr.Zero;
        }

        internal static bool MayAwaitCommonPickerView(Point point, IntPtr hit, IntPtr dialog)
        {
            // Only a hit on an ancestor of the right-hand pane can be provisional.
            // Input controls remain ineligible even when the file list is starting.
            IntPtr picker = Native.SingleVisibleChild(dialog, PickerContainerClass, point);
            return picker != IntPtr.Zero && (hit == picker || hit == dialog || Native.IsChild(hit, picker));
        }

        internal static void WarmPickerDialog(IntPtr dialog)
        {
            if (Native.ClassName(dialog) != CommonDialogClass) return;
            IntPtr view = Native.SingleVisibleChild(dialog, "SHELLDLL_DefView", null);
            if (view != IntPtr.Zero && PickerViewAncestor(view, dialog) == view)
                PreviewPreparation.WarmPicker(new PreviewTarget { Foreground = dialog, ShellView = view, CommonPicker = true });
        }

        internal static PreviewTarget CapturePickerAtPoint(IntPtr dialog, IntPtr foregroundAtDown)
        {
            Point point;
            return Native.GetPhysicalCursorPos(out point) ? CommonPickerSurfaceAt(point, dialog, foregroundAtDown) : null;
        }

        internal static PreviewTarget CommonPickerSurfaceAt(Point point, IntPtr dialog, IntPtr foregroundAtDown)
        {
            if (Native.GetForegroundWindow() != dialog || !Native.IsWindowVisible(dialog)) return null;
            foreach (int key in new[] { 0x10, 0x11, 0x12, 0x5b, 0x5c })
                if (Native.GetAsyncKeyState(key) < 0) return null;
            IntPtr hit = Native.WindowFromPhysicalPoint(point);
            return CommonPickerItemSurface(point, hit, dialog, foregroundAtDown);
        }

        internal static bool PickerTemporarilyWithoutForeground(PreviewTarget target)
        {
            if (target == null || !target.CommonPicker || target.CoveringRetainedWindow != IntPtr.Zero ||
                Native.GetForegroundWindow() != IntPtr.Zero) return false;
            Point point;
            if (!Native.GetPhysicalCursorPos(out point) || Math.Abs(point.X-target.Point.X) > 4 ||
                Math.Abs(point.Y-target.Point.Y) > 4) return false;
            var pending = CommonPickerItemSurface(point, Native.WindowFromPhysicalPoint(point),
                target.Foreground, target.ForegroundAtDown);
            return pending != null && pending.ShellView == target.ShellView;
        }

        internal static PreviewTarget CaptureBehindRetainedPreview(Point point, IntPtr coveringWindow, IntPtr foregroundAtDown)
        {
            if (coveringWindow == IntPtr.Zero) return null;
            foreach (int key in new[] { 0x10, 0x11, 0x12, 0x5b, 0x5c })
                if (Native.GetAsyncKeyState(key) < 0) return null;
            IntPtr hit = Native.WindowFromPhysicalPoint(point);
            IntPtr root = Native.GetAncestor(hit, 2);
            if (root == coveringWindow)
            {
                root = Native.TopLevelBelowAt(coveringWindow, point);
                hit = Native.DescendantAt(root, point);
            }
            string type = Native.ClassName(root);
            bool desktop = type == "WorkerW" || type == "Progman";
            IntPtr foreground = Native.GetForegroundWindow();
            if (foreground != IntPtr.Zero && foreground != foregroundAtDown && foreground != coveringWindow &&
                foreground != root && !(desktop && IsDesktopWindow(foreground))) return null;
            PreviewTarget target = desktop ? DesktopItemSurface(point, hit, root, foregroundAtDown) :
                type == "CabinetWClass" || type == "ExploreWClass" ? ExplorerItemSurface(point, hit, root, foregroundAtDown) : null;
            if (target == null && (foreground == root || foreground == coveringWindow))
                target = SearchResultSelection.Surface(point, hit, root, foregroundAtDown);
            if (target == null && type == CommonDialogClass && (foreground == root || foreground == coveringWindow))
                target = CommonPickerItemSurface(point, hit, root, foregroundAtDown);
            if (target == null && (type == "CabinetWClass" || type == "ExploreWClass"))
            {
                IntPtr view = Native.VisibleExplorerViewAt(root, point);
                if (view != IntPtr.Zero)
                    target = new PreviewTarget { Foreground = root, ForegroundAtDown = foregroundAtDown, Hit = view,
                        ShellView = view, ExplorerFromPointer = true, Point = point };
            }
            if (target != null) target.CoveringRetainedWindow = coveringWindow;
            return target;
        }

        internal static PreviewSession OpenHover(Point point, Func<Point?> currentPosition, Action<string> status,
            Action onOpening, Action beforeOpening = null)
        {
            if (currentPosition == null) throw new ArgumentNullException("currentPosition");
            IntPtr hit = Native.WindowFromPhysicalPoint(point);
            IntPtr root = Native.GetAncestor(hit, 2);
            string cls = Native.ClassName(root);
            PreviewTarget target = cls == "CabinetWClass" || cls == "ExploreWClass"
                ? ExplorerItemSurface(point, hit, root, IntPtr.Zero)
                : DesktopItemSurface(point, hit, root, IntPtr.Zero);
            if (target == null) return null;
            target.HoverPosition = currentPosition;
            return PreviewSession.Resolve(target, null, PeekFallback.Executable(target), status, onOpening, beforeOpening);
        }

        internal static bool HoverSurfaceContains(PreviewTarget target, Point point)
        {
            IntPtr hit = Native.WindowFromPhysicalPoint(point);
            if (Native.GetAncestor(hit, 2) != target.Foreground) return false;
            if (target.Desktop) return hit == target.Hit;
            return target.ShellView != IntPtr.Zero && Native.IsWindowVisible(target.ShellView) &&
                (hit == target.ShellView || Native.IsChild(target.ShellView, hit));
        }

        internal static bool CanShareExplorer(PreviewTarget source, PreviewTarget foreground)
        {
            return source != null && source.ExplorerFromPointer && source.ExplorerItemSelected &&
                foreground != null && foreground.Foreground == source.Foreground && !foreground.Desktop &&
                source.ShellView != IntPtr.Zero &&
                (source.ShellView == foreground.Hit || Native.IsChild(source.ShellView,foreground.Hit)) &&
                Math.Abs(source.Point.X-foreground.Point.X) <= 4 && Math.Abs(source.Point.Y-foreground.Point.Y) <= 4;
        }

        internal static PreviewTarget Capture()
        {
            IntPtr foreground = Native.GetForegroundWindow();
            string cls = Native.ClassName(foreground);
            bool desktop = cls == "Progman" || cls == "WorkerW";
            if (!desktop && cls != "CabinetWClass" && cls != "ExploreWClass") return null;
            foreach (int key in new int[] { 0x10, 0x11, 0x12, 0x5B, 0x5C })
                if (Native.GetAsyncKeyState(key) < 0) return null;
            Point point;
            if (!Native.GetPhysicalCursorPos(out point)) return null;
            IntPtr hit = Native.WindowFromPhysicalPoint(point);
            IntPtr root = Native.GetAncestor(hit, 2);
            string rootClass = Native.ClassName(root);
            if (root != foreground && !(desktop && (rootClass == "WorkerW" || rootClass == "Progman"))) return null;
            return new PreviewTarget { Foreground = foreground, Hit = hit, Point = point, Desktop = desktop };
        }

        internal static string MachinePeekPath() { return FindPeekPath(true); }

        internal static string PeekPath()
        {
            if (!StandalonePreview.CanUsePeek) return null;
            return FindPeekPath(StandalonePreview.Elevated);
        }

        private static string FindPeekPath(bool machineInstallOnly)
        {
            var folders = machineInstallOnly ? new[] { Environment.SpecialFolder.ProgramFiles } :
                new[] { Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolder.ProgramFiles };
            foreach (var folder in folders)
            {
                string directory = Environment.GetFolderPath(folder);
                if (string.IsNullOrEmpty(directory)) continue;
                string root = Path.Combine(directory, "PowerToys");
                foreach (string dir in new[] { Path.Combine(root, "WinUI3Apps"), root })
                {
                    string path = Path.Combine(dir, "PowerToys.Peek.UI.exe");
                    if (File.Exists(path)) return path;
                }
            }
            if (machineInstallOnly) return null;
            lock (CustomPeekPathLock)
            {
                if (hasCustomPeekPathResult && unchecked((uint)(Environment.TickCount - customPeekPathCheckedAt)) < 3000)
                    return customPeekPath;
                if (!hasCustomPeekPathResult)
                {
                    // Preserve first-use discovery for nonstandard installations. Refresh off the UI thread thereafter.
                    customPeekPath = FindCustomPeekPath();
                    customPeekPathCheckedAt = Environment.TickCount;
                    hasCustomPeekPathResult = true;
                }
                else if (!refreshingCustomPath)
                {
                    refreshingCustomPath = true;
                    System.Threading.ThreadPool.QueueUserWorkItem(delegate {
                        string path = null;
                        try { path = FindCustomPeekPath(); }
                        catch (Exception ex) { Debug.WriteLine(ex); }
                        lock (CustomPeekPathLock)
                        {
                            customPeekPath = path;
                            customPeekPathCheckedAt = Environment.TickCount;
                            hasCustomPeekPathResult = true;
                            refreshingCustomPath = false;
                        }
                    });
                }
                return customPeekPath;
            }
        }

        private static string FindCustomPeekPath()
        {
            int session;
            using (var current=Process.GetCurrentProcess()) session=current.SessionId;
            Process[] processes = Process.GetProcessesByName("PowerToys");
            try
            {
                foreach (Process p in processes)
                {
                    try
                    {
                        if (p.SessionId!=session) continue;
                        var module=p.MainModule;
                        if (module==null || string.IsNullOrEmpty(module.FileName)) continue;
                        string directory=Path.GetDirectoryName(module.FileName);
                        if (string.IsNullOrEmpty(directory)) continue;
                        string path = Path.Combine(directory, "WinUI3Apps", "PowerToys.Peek.UI.exe");
                        if (File.Exists(path)) return path;
                    }
                    catch (System.ComponentModel.Win32Exception) { }
                    catch (InvalidOperationException) { }
                }
                return null;
            }
            finally { foreach (Process p in processes) p.Dispose(); }
        }

        internal static PreviewPreparation Prepare(PreviewTarget target)
        {
            return target == null ? null : new PreviewPreparation(target,true);
        }

        internal static PreviewSession TryOpen(PreviewTarget target, Action<string> status, Action onOpening)
        {
            return TryOpen(target,null,status,onOpening);
        }

        internal static PreviewSession TryOpen(PreviewTarget target, PreviewPreparation prepared, Action<string> status,
            Action onOpening, Action beforeOpening = null)
        {
            if (target == null) return null;
            return PreviewSession.Resolve(target, prepared, PeekFallback.Executable(target), status, onOpening, beforeOpening);
        }

        internal static PreviewSession OpenFileForTest(string absolutePath, string peekExe, Action<string> status)
        {
            bool directory;
            if (!ShellSelection.TryGetItemKind(absolutePath,out directory)) throw new FileNotFoundException("预览项目不存在", absolutePath);
            return PreviewSession.OpenKnownFile(absolutePath, peekExe, status);
        }

        // Windows consumes pairs of trailing backslashes before the closing quote
        // in an argv entry. Drive roots and share roots must survive verbatim.
        internal static string QuoteItemPath(string path)
        {
            if (string.IsNullOrEmpty(path)) throw new ArgumentException("需要有效的预览路径。", "path");
            foreach (char c in path)
                if (c == '"' || c < ' ') throw new ArgumentException("预览路径包含无效字符。", "path");
            int trailing = 0;
            for (int i = path.Length-1; i >= 0 && path[i] == '\\'; i--) trailing++;
            return "\"" + path + new string('\\',trailing) + "\"";
        }
    }
}
