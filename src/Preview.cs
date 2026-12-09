using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Automation;
using System.Windows.Forms;
using System.Windows.Media.Imaging;

namespace TrackpadForceClick
{
    internal enum SelectionIssue
    {
        None, ProviderPending, ViewPending, SelectionPending, ItemChanged,
        Editing, Blank, Multiple, NotFileSystem, Missing, CoveredItemPending, AmbiguousPickerItem, PickerLocationUnresolved
    }

    internal static class SelectionWakeRetry
    {
        internal const int TimeoutMs = 2500;
        private static readonly int[] waits = { 18, 28, 42, 65, 90, 105 };

        internal static int Delay(SelectionIssue issue, int attempts, long elapsedMs)
        {
            if (issue != SelectionIssue.ProviderPending && issue != SelectionIssue.ViewPending &&
                issue != SelectionIssue.SelectionPending && issue != SelectionIssue.ItemChanged &&
                issue != SelectionIssue.CoveredItemPending) return 0;
            if (attempts < 1 || attempts > waits.Length) return 0;
            int wait = waits[attempts-1];
            return elapsedMs + wait < TimeoutMs ? wait : 0;
        }

        internal static string Describe(SelectionIssue issue)
        {
            switch (issue)
            {
                case SelectionIssue.ProviderPending: return "Windows 尚未返回可用的文件项目";
                case SelectionIssue.ViewPending: return "尚未定位到当前文件视图";
                case SelectionIssue.SelectionPending: return "指针下的项目尚未成为当前选项";
                case SelectionIssue.ItemChanged: return "指针命中项与资源管理器选项尚未一致";
                case SelectionIssue.Editing: return "正在编辑文本";
                case SelectionIssue.Blank: return "指针位于空白处或文件列表之外";
                case SelectionIssue.CoveredItemPending: return "尚未确认旧预览窗下的文件项";
                case SelectionIssue.Multiple: return "当前选中了多个项目";
                case SelectionIssue.NotFileSystem: return "当前选项不是文件系统项目";
                case SelectionIssue.PickerLocationUnresolved: return "无法确认选择器当前位置的文件路径";
                case SelectionIssue.Missing: return "文件或文件夹当前不可访问";
                case SelectionIssue.AmbiguousPickerItem: return "无法唯一确认选择器中的文件或文件夹";
                default: return "未取得当前选项";
            }
        }

        internal static bool ItemNamesAgree(string hitName, string shellName, string path)
        {
            return string.IsNullOrEmpty(hitName) || string.IsNullOrEmpty(shellName) ||
                string.Equals(hitName,shellName,StringComparison.OrdinalIgnoreCase) ||
                string.Equals(hitName,Path.GetFileName(path),StringComparison.OrdinalIgnoreCase);
        }
    }
    internal sealed class PreviewTarget
    {
        internal IntPtr Foreground;
        internal IntPtr Hit;
        internal IntPtr ShellView;
        internal Point Point;
        internal Rectangle ImageAnchor;
        internal System.Windows.Rect HitImageBounds, HitNameCellBounds;
        internal Func<Point?> HoverPosition;
        internal System.Windows.Rect HoverBounds = System.Windows.Rect.Empty;
        internal bool Desktop;
        internal bool CommonPicker;
        internal System.Windows.Rect PickerRowBounds = System.Windows.Rect.Empty;
        internal string PickerPreparedDirectory;
        internal bool DesktopFromPointer, DesktopItemSelected;
        internal bool ExplorerFromPointer, ExplorerItemSelected, ExplorerSelectSent;
        internal bool UnchangedInlineRename;
        internal string ExplorerSelectionBeforeRequest;
        internal Func<bool> MaySelectExplorerItem;
        internal IntPtr ForegroundAtDown;
        internal IntPtr CoveringRetainedWindow;
        internal bool CoveredSelectionFallback;
        internal Func<bool> MaySelectDesktopItem;
        internal ShellPreviewItem RequestedDesktopItem;
        internal bool DesktopSelectSent;
        internal string SelectedDisplayName;
        internal ShellPreviewItem ResolvedItem;
        internal bool AmbiguousDisplayName;
        internal ShellPreviewItem CaptionProbeItem;
    }

    // Shell and UI Automation queries share an STA. A slow shell extension must
    // never hold up physical button-up processing on the input thread.
    internal sealed class PreviewPreparation
    {
        internal delegate string SelectionReader(PreviewTarget target, AutomationElement cachedItem, out SelectionIssue issue);
        private static readonly SelectionWorker shellWorker = new SelectionWorker("TrackpadForceClick.Selection");
        private static readonly SelectionWorker pickerWorker = new SelectionWorker("TrackpadForceClick.PickerSelection");
        private readonly SelectionWorker worker;
        private readonly PreviewTarget start;
        private readonly SelectionReader readSelection;
        internal readonly Func<PreviewTarget,bool> SameSource;
        private System.Threading.Timer delay;
        private volatile bool canceled, resolving;
        private AutomationElement item;  // only accessed by the selection STA

        internal PreviewPreparation(PreviewTarget target, bool prefetch)
            : this(target,prefetch,ShellSelection.Read,ShellSelection.SameSource) { }

        internal PreviewPreparation(PreviewTarget target, bool prefetch, SelectionReader reader, Func<PreviewTarget,bool> sameSource)
        {
            start = target;
            worker = target != null && target.CommonPicker ? pickerWorker : shellWorker;
            readSelection = reader;
            SameSource = sameSource;
            if (prefetch)
            {
                delay = new System.Threading.Timer(delegate {
                    if (!canceled && !resolving) worker.Enqueue(delegate {
                        if (!canceled && !resolving) item = ShellSelection.Preload(start);
                    }, false);
                }, null, start.CommonPicker ? 0 : 45, Timeout.Infinite);
            }
        }

        internal static void WarmPicker(PreviewTarget target)
        {
            pickerWorker.Enqueue(delegate {
                if (Native.GetForegroundWindow() == target.Foreground)
                    CommonPickerSelection.WarmDirectory(target);
            }, false);
        }

        // A slow picker folder lookup must not stall desktop or Explorer previews.
        private sealed class SelectionWorker
        {
            private readonly object gate = new object();
            private readonly AutoResetEvent wake = new AutoResetEvent(false);
            private readonly string name;
            private Thread thread;
            private Action pendingWarm, pendingRead;

            internal SelectionWorker(string name) { this.name = name; }

            internal void Enqueue(Action action, bool deep)
            {
                lock (gate)
                {
                    if (thread == null)
                    {
                        thread = new Thread(Run) { IsBackground = true, Name = name };
                        thread.SetApartmentState(ApartmentState.STA);
                        thread.Start();
                    }
                    // Only the most recent still-held press can produce a preview.
                    if (deep) pendingRead = action; else pendingWarm = action;
                    wake.Set();
                }
            }

            private void Run()
            {
                while (true)
                {
                    Action action;
                    lock (gate)
                    {
                        action = pendingRead ?? pendingWarm;
                        if (pendingRead != null) pendingRead = null; else pendingWarm = null;
                    }
                    if (action == null) { wake.WaitOne(); continue; }
                    try { action(); } catch (Exception e) { Debug.WriteLine(e); }
                }
            }
        }

        internal void Resolve(PreviewTarget target, Action<string,SelectionIssue,string> done)
        {
            resolving = true;
            StopDelay();
            worker.Enqueue(delegate {
                if (canceled) return;
                string path = null, failure = null;
                SelectionIssue issue = SelectionIssue.None;
                try
                {
                    bool same = target.Foreground == start.Foreground && target.Point == start.Point &&
                                (target.CommonPicker ? target.ShellView == start.ShellView : target.Hit == start.Hit);
                    target.PickerPreparedDirectory = same && item != null ? start.PickerPreparedDirectory : null;
                    if (same && item != null)
                    {
                        target.HitImageBounds = start.HitImageBounds;
                        target.HitNameCellBounds = start.HitNameCellBounds;
                    }
                    path = readSelection(target, same ? item : null, out issue);
                    if (issue != SelectionIssue.None) item = null;
                }
                catch (ElementNotAvailableException) { item = null; issue = SelectionIssue.ProviderPending; }
                catch (TimeoutException) { item = null; issue = SelectionIssue.ProviderPending; }
                catch (InvalidComObjectException) { item = null; ShellSelection.ResetCache(); issue = SelectionIssue.ProviderPending; }
                catch (COMException) { item = null; ShellSelection.ResetCache(); issue = SelectionIssue.ProviderPending; }
                catch (TargetInvocationException e)
                {
                    if (e.InnerException is COMException)
                    { item = null; ShellSelection.ResetCache(); issue = SelectionIssue.ProviderPending; }
                    else failure = "读取所选项目失败：" + e.GetBaseException().Message;
                }
                catch (Exception e) { failure = "无法读取文件列表项目：" + e.Message; }
                if (!canceled) done(path,issue,failure);
            }, true);
        }

        private void StopDelay()
        {
            var timer = Interlocked.Exchange(ref delay,null);
            if (timer != null) timer.Dispose();
        }

        internal void Cancel() { canceled = true; StopDelay(); }
    }

    internal static class Preview
    {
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
            if (type == CommonDialogClass && (foreground == root || foreground == coveringWindow))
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
            return PreviewSession.Resolve(target, null, null, status, onOpening, beforeOpening);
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

        internal static string PeekPath()
        {
            // A tray started with administrator privileges must not launch
            // optional preview executables from a per-user installation.
#if SURFACE_PEN_PEEK
            bool machineInstallOnly = false;
#else
            bool machineInstallOnly = LoginStartup.IsAdministrator;
#endif
            var folders = machineInstallOnly ? new[] { Environment.SpecialFolder.ProgramFiles } :
                new[] { Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolder.ProgramFiles };
            foreach (var folder in folders)
            {
                string root = Path.Combine(Environment.GetFolderPath(folder), "PowerToys");
                foreach (string dir in new[] { Path.Combine(root, "WinUI3Apps"), root })
                {
                    string path = Path.Combine(dir, "PowerToys.Peek.UI.exe");
                    if (File.Exists(path)) return path;
                }
            }
            if (machineInstallOnly) return null;
            // PowerToys also permits a custom installation directory.
            foreach (Process p in Process.GetProcessesByName("PowerToys"))
            {
                using (p)
                {
                    try
                    {
                        string path = Path.Combine(Path.GetDirectoryName(p.MainModule.FileName), "WinUI3Apps", "PowerToys.Peek.UI.exe");
                        if (File.Exists(path)) return path;
                    }
                    catch (System.ComponentModel.Win32Exception) { }
                    catch (InvalidOperationException) { }
                }
            }
            return null;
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
            return PreviewSession.Resolve(target, prepared, target.CommonPicker ? null : PeekPath(), status, onOpening, beforeOpening);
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
            int trailing = 0;
            for (int i = path.Length-1; i >= 0 && path[i] == '\\'; i--) trailing++;
            return "\"" + path + new string('\\',trailing) + "\"";
        }
    }

    internal sealed class PreviewSession
    {
        private const int ThumbnailHeadStartMs = 35;
        private const int HoverPeekTimeoutMs = 8000;
        private static readonly SemaphoreSlim ImageDecoders = new SemaphoreSlim(2);
        private static readonly SemaphoreSlim ThumbnailReaders = new SemaphoreSlim(2);
        private static readonly SemaphoreSlim ImageInformationReaders = new SemaphoreSlim(2);
        private static readonly SemaphoreSlim ContentReaders = new SemaphoreSlim(2);
        private static readonly SemaphoreSlim AvailabilityReaders = new SemaphoreSlim(4);
        private static readonly SemaphoreSlim UncAvailabilityReaders = new SemaphoreSlim(2);
        private const int AvailabilityTimeoutMs = 500;
        private readonly string exe;
        private readonly Action<string> status;
        private readonly Action onOpening;
        private Action beforeOpening;
        private readonly System.Windows.Forms.Timer timer;
        private System.Windows.Forms.Timer coveredHitDeadline;
        private PeekImageWindow coveredHitWindow;
        private PreviewTarget target;
        private volatile bool closed;
        private string selectedFile;
        private PreviewPreparation preparation;
        private WarmPeek warm;
        private PeekImageWindow imagePreview;
        private LocalPreviewKind localKind;
        private LocalPreviewIssue contentIssue;
        private bool imageFallbackToDetails;
        private BitmapSource previewArtwork;
        private PreviewFileAvailability detailsOnly;
        private CancellationTokenSource availabilityRead;
        private CancellationTokenSource contentRead;
        private Size contentLimit;
        private long contentReadyAt = -1;
        private Rectangle imageAnchor, imageArea;
        private bool thumbnailPending, imagePending, placeholderPending, openingReported;
        private volatile bool thumbnailReady;
        private volatile bool clearImageReady;
        private CancellationTokenSource imageCancellation;
        private CancellationTokenSource imageInformationRead;
        private string imageInformation;
        private long imageThumbnailAt = -1, imageClearAt = -1;
        private Process process;
        private readonly long startedTimestamp = Stopwatch.GetTimestamp();
        private readonly Stopwatch elapsed = Stopwatch.StartNew();
        private int processId;
        private WindowsFormsSynchronizationContext selectionUi;
        private Action<string> dispatchSelection;
        private PreviewPresentation presentation;
        private System.Windows.Rect displayedHoverBounds = System.Windows.Rect.Empty;
        private string endSnapshot, cliLeaf, cliDisplay, undeliveredReason;
        private IntPtr presentationHook;
        private Native.WinEvent presentationHandler;
        private const uint ForegroundChanged = 0x0003;
        private const uint ObjectDestroyed = 0x8001, ObjectHidden = 0x8003;
        private IntPtr pickerWindowHook;
        private Native.WinEvent pickerWindowHandler;
        private const int ReleaseSettleMilliseconds = 200;
        private const int ReleasePointerTolerance = 12;
        private IntPtr foregroundHook, focusedPreview, foregroundAtRetention;
        private Native.WinEvent foregroundHandler;
        private RetainedPreviewMouseHook retainedMouseHook;
        private bool dismissRetainedOnFocusLoss;
        private bool settlingPhysicalRelease;
        private int dismissalWatchStartedAt;
        private Point? openingPressPoint, releasePoint;
        private int dismissalWatchVersion;
        private bool waitingToRetry;
        private bool keptAfterRelease;
        private bool keptAfterHover;
        private Action<bool> hoverDismissed;
        private string hoverPeekExe, hoverPeekStatus;
        private PreviewSession hoverPeek;
        private long hoverPeekStarted;
        private bool hoverPeekVisible;
        private long residentReplacementStarted = -1;
        private bool desktopActivationAttempted;
        private long desktopPromotionStarted = -1;
        private ShellPreviewItem explorerPromotionItem;
        private long explorerPromotionStarted = -1;
        private bool explorerActivationAttempted;
        private SelectionIssue previousIssue;
        private IntPtr windowHandle;
        internal int ProcessId
        {
            get { return hoverPeekVisible && hoverPeek != null ? hoverPeek.ProcessId : (warm == null ? processId : warm.ProcessId); }
        }
        internal IntPtr WindowHandle
        {
            get
            {
                if (imagePreview != null) return imagePreview.Handle;
                if (hoverPeekVisible && hoverPeek != null) return hoverPeek.WindowHandle;
                return warm == null ? windowHandle : warm.WindowHandle;
            }
        }
        internal bool UsedResident { get; private set; }
        internal long SelectionMilliseconds { get; private set; }
        internal long DispatchMilliseconds { get; private set; }
        internal long FirstFrameMilliseconds
        {
            get
            {
                return imagePreview != null && imagePreview.HasRendered
                    ? (imagePreview.FirstFrameTimestamp - startedTimestamp) * 1000 / Stopwatch.Frequency : -1;
            }
        }
        internal int SelectionAttempts { get; private set; }
        internal bool IsClosed { get { return closed; } }
        internal bool AwaitingRetainedPresentation { get; private set; }
        private bool pendingRetainedFocusLoss;
        internal IntPtr RetainedLocalWindowHandle
        {
            get
            {
                return !closed && keptAfterRelease && !keptAfterHover && imagePreview != null && !imagePreview.IsClosing
                    ? imagePreview.Handle : IntPtr.Zero;
            }
        }
        internal System.Windows.Rect HoverItemBounds { get { return displayedHoverBounds; } }

        internal bool HoverContains(Point point)
        {
            return !closed && target != null && target.HoverPosition != null &&
                HoverItemContains(point) && Preview.HoverSurfaceContains(target, point);
        }

        internal bool HoverItemContains(Point point) { return !closed && displayedHoverBounds.Contains(point.X, point.Y); }

        internal bool ContainsInteractionPoint(Point point)
        {
            if (closed || !keptAfterHover || WindowHandle == IntPtr.Zero) return false;
            IntPtr hit = Native.GetAncestor(Native.WindowFromPhysicalPoint(point), 2);
            return hit == WindowHandle || (hoverPeekVisible && Native.OwnedBy(hit, ProcessId));
        }

        internal PreviewSession(string exe, Action<string> status, Action onOpening)
        {
            this.exe = exe;
            this.status = status;
            this.onOpening = onOpening;
            timer = new System.Windows.Forms.Timer { Interval = 30 };
            timer.Tick += Tick;
        }

        internal static PreviewSession Resolve(PreviewTarget target, PreviewPreparation prepared, string exe, Action<string> status,
            Action onOpening, Action beforeOpening = null)
        {
            var session = new PreviewSession(exe, status, onOpening);
            session.beforeOpening = beforeOpening;
            session.StartSelection(target,prepared,session.OpenResolved);
            return session;
        }

        internal void StartSelection(PreviewTarget selectionTarget, PreviewPreparation prepared, Action<string> dispatch)
        {
            target = selectionTarget;
            if (target != null && target.ExplorerFromPointer && target.HoverPosition == null)
                target.MaySelectExplorerItem = delegate { return !closed; };
            preparation = prepared ?? new PreviewPreparation(target,false);
            dispatchSelection = dispatch;
            // A generic SynchronizationContext posts to the thread pool. Capture
            // WinForms' marshaling control on the caller's UI thread explicitly:
            // selection callbacks start/stop window timers on that thread.
            selectionUi = new WindowsFormsSynchronizationContext();
            if (target != null && target.CommonPicker) WatchPickerWindow();
            RequestSelection();
        }

        private void WatchPickerWindow()
        {
            uint processId;
            uint thread = Native.GetWindowThreadProcessId(target.Foreground, out processId);
            if (thread == 0) return;
            pickerWindowHandler = delegate(IntPtr hook, uint kind, IntPtr window, int obj, int child, uint eventThread, uint time) {
                if (obj == 0 && child == 0 && (kind == ObjectDestroyed || kind == ObjectHidden) &&
                    (window == target.Foreground || window == target.ShellView)) Close();
            };
            pickerWindowHook = Native.SetWinEventHook(ObjectDestroyed, ObjectHidden, IntPtr.Zero,
                pickerWindowHandler, processId, thread, 0);
        }

        private void RequestSelection()
        {
            waitingToRetry = false;
            SelectionAttempts++;
            BeginCoveredHitTest();
            timer.Interval = (int)Math.Max(1, SelectionWakeRetry.TimeoutMs - elapsed.ElapsedMilliseconds);
            timer.Start();
            preparation.Resolve(target,delegate(string file,SelectionIssue issue,string error) {
                if (!closed)
                    selectionUi.Post(delegate { Resolved(file,issue,error); },null);
            });
        }

        private void BeginCoveredHitTest()
        {
            EndCoveredHitTest();
            if (target == null || target.HoverPosition != null) return;
            coveredHitWindow = PeekImageWindow.BeginCoveredHitTest(target.CoveringRetainedWindow, target.Point);
            if (coveredHitWindow == null) return;
            // Let Windows hit-test through the layered preview only for a recognized
            // deep press. A stalled shell provider must not keep the preview inactive.
            var deadline = new System.Windows.Forms.Timer { Interval = 250 };
            coveredHitDeadline = deadline;
            deadline.Tick += delegate { if (coveredHitDeadline == deadline) EndCoveredHitTest(); };
            deadline.Start();
        }

        private void EndCoveredHitTest()
        {
            if (coveredHitDeadline != null) { coveredHitDeadline.Dispose(); coveredHitDeadline = null; }
            if (coveredHitWindow != null) { coveredHitWindow.EndCoveredHitTest(); coveredHitWindow = null; }
        }

        private void Resolved(string file, SelectionIssue issue, string error)
        {
            EndCoveredHitTest();
            if (closed) return;
            timer.Stop();
            SelectionMilliseconds = elapsed.ElapsedMilliseconds;
            if (error != null) { Reject("读取文件列表项目发生错误"); return; }
            if (SelectionMilliseconds >= SelectionWakeRetry.TimeoutMs)
            {
                Reject(target.HoverPosition != null ? "读取悬停项目超时" : "读取所选项目超时");
                return;
            }
            if (!preparation.SameSource(target))
            {
                if (Preview.PickerTemporarilyWithoutForeground(target))
                {
                    target.ResolvedItem = null;
                    target.PickerRowBounds = System.Windows.Rect.Empty;
                    file = null;
                    issue = SelectionIssue.ViewPending;
                }
                else
                {
                    Reject(target.HoverPosition != null ? "文件列表或笔尖位置已改变" : "前台窗口、文件列表或指针位置已改变");
                    return;
                }
            }
            if (file == null)
            {
                int delay = SelectionWakeRetry.Delay(issue,SelectionAttempts,SelectionMilliseconds);
                if (delay > 0)
                {
                    previousIssue = issue;
                    waitingToRetry = true; timer.Interval = delay; timer.Start(); return;
                }
                Reject(SelectionWakeRetry.Describe(issue)); return;
            }
            if (target.HoverPosition != null) displayedHoverBounds = target.HoverBounds;
            dispatchSelection(file);
        }

        private void OpenResolved(string file)
        {
            selectedFile = file;
            ShellPreviewItem item = target.ResolvedItem;
            if (item != null && item.NativeOnly && BeginLocalPreview(file)) return;
            bool hover = target.HoverPosition != null;
            if (!hover && target.DesktopFromPointer && PrepareDesktopDispatch()) return;
            if (!hover && target.ExplorerFromPointer && PrepareExplorerDispatch()) return;
            if (!string.IsNullOrEmpty(file))
            {
                CheckAvailability(file, item == null ? null : item.KnownFileAttributes, delegate(PreviewFileAvailability snapshot) {
                    if (!preparation.SameSource(target)) { Reject("文件列表或指针位置已改变"); return; }
                    if (snapshot.State == CloudAvailability.Available) OpenReadable(file);
                    else if (!BeginLocalPreview(file, availability: snapshot)) Reject("无法显示文件属性");
                });
                return;
            }
            OpenReadable(file);
        }

        private void OpenReadable(string file)
        {
            if (BeginImagePreview(file) || BeginLocalPreview(file)) return;
            if (target.HoverPosition != null) Reject("无法显示此项目的预览");
            else OpenPowerToysPreview();
        }

        private void CheckAvailability(string file, FileAttributes? knownAttributes, Action<PreviewFileAvailability> completed)
        {
            PreviewFileAvailability known = PreviewFileAvailability.FromKnownAttributes(knownAttributes);
            if (known != null)
            {
                completed(known);
                return;
            }
            bool unc = file.StartsWith(@"\\", StringComparison.Ordinal) &&
                (!file.StartsWith(@"\\?\", StringComparison.Ordinal) || file.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase));
            SemaphoreSlim readers = unc ? UncAvailabilityReaders : AvailabilityReaders;
            if (!readers.Wait(0))
            {
                completed(PreviewFileAvailability.Indeterminate);
                return;
            }
            var read = new CancellationTokenSource();
            availabilityRead = read;
            CancellationToken token = read.Token;
            var probe = Task.Run(delegate {
                try { return token.IsCancellationRequested ? PreviewFileAvailability.Indeterminate :
                    PreviewFileAvailability.Read(file, knownAttributes); }
                catch (Exception ex) { Debug.WriteLine(ex); return PreviewFileAvailability.Indeterminate; }
                finally { readers.Release(); }
            });
            FinishAvailability(probe, read, completed);
        }

        private async void FinishAvailability(Task<PreviewFileAvailability> probe, CancellationTokenSource read,
            Action<PreviewFileAvailability> completed)
        {
            // A slow filesystem query keeps its worker slot until it returns.
            // A timeout must never start a reader on an unconfirmed file.
            Task timeout = Task.Delay(AvailabilityTimeoutMs, read.Token);
            PreviewFileAvailability snapshot = await Task.WhenAny(probe, timeout).ConfigureAwait(false) == probe
                ? await probe.ConfigureAwait(false) : PreviewFileAvailability.Indeterminate;
            try
            {
                selectionUi.Post(delegate {
                    bool current = availabilityRead == read;
                    if (current) availabilityRead = null;
                    read.Cancel();
                    read.Dispose();
                    if (current && !closed) completed(snapshot);
                }, null);
            }
            catch (InvalidOperationException) { read.Dispose(); }
        }

        private void CancelAvailabilityRead()
        {
            var pending = availabilityRead;
            availabilityRead = null;
            if (pending != null) pending.Cancel();
        }

        private string PreviewTitle(string file)
        {
            string title = target.SelectedDisplayName;
            if (string.IsNullOrEmpty(title) && target.ResolvedItem != null)
                title = target.ResolvedItem.DisplayName;
            if (string.IsNullOrEmpty(title) && !string.IsNullOrEmpty(file))
                title = Path.GetFileName(file.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
            return !string.IsNullOrEmpty(title) ? title : (string.IsNullOrEmpty(file) ? "文件预览" : file);
        }

        private bool GetPreviewArea(out Rectangle anchor, out Rectangle area)
        {
            Rectangle item = target.ImageAnchor;
            Screen screen = item.IsEmpty ? Screen.FromPoint(target.Point) : Screen.FromRectangle(item);
            if (item.IsEmpty && screen.Bounds.Contains(target.Point))
                item = new Rectangle(target.Point.X - 14, target.Point.Y - 14, 28, 28);
            anchor = Rectangle.Intersect(screen.Bounds, item);
            area = screen.WorkingArea;
            return anchor.Width > 0 && anchor.Height > 0;
        }

        private bool BeginLocalPreview(string file, bool failedImage = false, PreviewFileAvailability availability = null)
        {
            LocalPreviewKind kind = failedImage || availability != null ? LocalPreviewKind.Details :
                LocalPreviewContent.Classify(file, target.ResolvedItem);
            Rectangle anchor, area;
            if (kind == LocalPreviewKind.None || !GetPreviewArea(out anchor, out area)) return false;
            string title = PreviewTitle(file);
            try
            {
                imagePreview = PeekImageWindow.ShowContent(anchor, area, title, kind, LocalPreviewDismissed,
                    RequestLocalPage, target.HoverPosition != null);
            }
            catch (Exception ex) { Debug.WriteLine(ex); return false; }
            ReplaceRetainedPreview();

            localKind = kind;
            detailsOnly = availability;
            imageFallbackToDetails = failedImage;
            contentLimit = PeekImagePreviewer.DisplayLimit(area.Size);
            DispatchMilliseconds = elapsed.ElapsedMilliseconds;
            presentation = new PreviewPresentation("内置文件预览", DispatchMilliseconds);
            timer.Interval = 30;
            timer.Start();
            NotifyOpening();
            LoadLocalContent(0);
            return true;
        }

        private void RequestLocalPage(int page)
        {
            if (detailsOnly != null || availabilityRead != null) return;
            CheckAvailability(selectedFile, null, delegate(PreviewFileAvailability snapshot) {
                if (snapshot.State == CloudAvailability.Available) LoadLocalContent(page);
                else ShowMetadataOnly(snapshot);
            });
        }

        private void ShowMetadataOnly(PreviewFileAvailability snapshot)
        {
            if (imagePreview == null || imagePreview.IsClosing) return;
            detailsOnly = snapshot;
            localKind = LocalPreviewKind.Details;
            imagePreview.SetPeekAction(null);
            imagePreview.UseContent(PreviewTitle(selectedFile));
            LoadLocalContent(0);
        }

        private void LoadLocalContent(int page)
        {
            if (closed || imagePreview == null || imagePreview.Handle == IntPtr.Zero) return;
            CancelContentRead();
            var read = new CancellationTokenSource();
            contentRead = read;
            CancellationToken token = read.Token;
            string file = selectedFile;
            ShellPreviewItem item = target.ResolvedItem;
            LocalPreviewKind kind = localKind;
            Size limit = contentLimit;
            bool imageFailure = imageFallbackToDetails;
            PreviewFileAvailability metadataOnly = detailsOnly;
            BitmapSource thumbnail = previewArtwork;
            Task.Run(async delegate {
                LocalPreviewContent content = null;
                try
                {
                    await ContentReaders.WaitAsync(token).ConfigureAwait(false);
                    try
                    {
                        token.ThrowIfCancellationRequested();
                        try
                        {
                            if (metadataOnly != null)
                                content = LocalPreviewContent.ReadCloudDetails(file, metadataOnly, token);
                            else if (imageFailure)
                                content = LocalPreviewContent.ReadFallbackDetails(file, token, thumbnail: thumbnail);
                            else if (kind == LocalPreviewKind.Pdf) content = LocalPreviewPdf.Read(file, page, limit, token);
                            else if (kind == LocalPreviewKind.Visio) content = LocalPreviewVisio.Read(file, page, limit, token);
                            else if (kind == LocalPreviewKind.ShellItem) content = LocalPreviewRecycleBin.ReadShellItem(item, token);
                            else if (kind == LocalPreviewKind.Office && LocalPreviewOffice.IsPowerPoint(Path.GetExtension(file)))
                                content = LocalPreviewContent.ReadOffice(file, token, limit, delegate(LocalPreviewContent initial) {
                                    selectionUi.Post(delegate {
                                        if (contentRead == read && !closed && imagePreview != null) imagePreview.SetContent(initial);
                                    }, null);
                                });
                            else content = LocalPreviewContent.Read(file, kind, token);
                        }
                        catch (OperationCanceledException) { throw; }
                        catch (Exception ex)
                        {
                            Debug.WriteLine(ex);
                            if (metadataOnly == null && !imageFailure && kind != LocalPreviewKind.ShellItem && !string.IsNullOrEmpty(file))
                            {
                                var failure = ex as LocalPreviewReadException;
                                content = LocalPreviewContent.ReadFallbackDetails(file, token,
                                    failure == null ? LocalPreviewIssue.Unreadable : failure.Issue, thumbnail);
                            }
                            else throw;
                        }
                    }
                    finally { ContentReaders.Release(); }
                }
                catch (OperationCanceledException) { }
                catch (Exception ex) { Debug.WriteLine(ex); }
                try { selectionUi.Post(delegate { CompleteContentRead(read, content); }, null); }
                catch (InvalidOperationException ex) { Debug.WriteLine(ex); }
            });
        }

        private void CompleteContentRead(CancellationTokenSource read, LocalPreviewContent content)
        {
            bool current = contentRead == read;
            if (current) contentRead = null;
            read.Dispose();
            if (!current || closed || imagePreview == null || imagePreview.Handle == IntPtr.Zero) return;
            if (content == null)
                content = new LocalPreviewContent { Kind = LocalPreviewKind.Details,
                    Issue = LocalPreviewIssue.Unreadable, Title = PreviewTitle(selectedFile), Icon = previewArtwork };
            if (contentReadyAt < 0) contentReadyAt = elapsed.ElapsedMilliseconds;
            if (LocalPreviewContent.IsPaged(content.Kind)) previewArtwork = content.MotionPageImage ?? content.PageImage;
            contentIssue = content.Issue;
            if (contentIssue != LocalPreviewIssue.None) imagePreview.SetPeekAction(null);
            else if (keptAfterHover) UpdateHoverPeekButton();
            else imagePreview.SetPeekAction(content.OfferPeek &&
                !string.IsNullOrEmpty(selectedFile) && !string.IsNullOrEmpty(exe) ? (Action)OpenContentInPeek : null);
            imagePreview.SetContent(content);
        }

        private void OpenContentInPeek()
        {
            if (closed || !keptAfterRelease || contentIssue != LocalPreviewIssue.None || imagePreview == null || imagePreview.IsClosing ||
                string.IsNullOrEmpty(selectedFile) || string.IsNullOrEmpty(exe) ||
                (target.ResolvedItem != null && target.ResolvedItem.NativeOnly)) return;
            CheckPeekHandoff(delegate {
                var local = imagePreview;
                imagePreview = null;
                focusedPreview = IntPtr.Zero;
                local.Dismiss();
                if (dismissRetainedOnFocusLoss)
                    foregroundAtRetention = WindowFamily(Native.GetForegroundWindow());
                // The button explicitly opens the file already resolved for this preview.
                Launch(null, true);
            });
        }

        private void CheckPeekHandoff(Action open)
        {
            if (availabilityRead != null || detailsOnly != null) return;
            CheckAvailability(selectedFile, null, delegate(PreviewFileAvailability snapshot) {
                if (imagePreview == null || imagePreview.IsClosing) return;
                if (snapshot.State == CloudAvailability.Available) open();
                else ShowMetadataOnly(snapshot);
            });
        }

        private void UpdateHoverPeekButton()
        {
            if (imagePreview == null) return;
            imagePreview.SetPeekAction(hoverPeekExe == null || detailsOnly != null || contentIssue != LocalPreviewIssue.None ?
                null : (Action)OpenHoverInPeek,
                hoverPeekStatus == null ? "用 PowerToys Peek 预览" : "重试 PowerToys Peek", hoverPeek == null, hoverPeekStatus);
        }

        private void OpenHoverInPeek()
        {
            if (closed || contentIssue != LocalPreviewIssue.None || !keptAfterHover || imagePreview == null || imagePreview.Handle == IntPtr.Zero ||
                hoverPeek != null || hoverPeekExe == null || target.ResolvedItem == null || target.ResolvedItem.NativeOnly)
                return;
            CheckPeekHandoff(LaunchHoverPeek);
        }

        private void LaunchHoverPeek()
        {
            var native = OpenKnownFile(target.ResolvedItem.FilePath, hoverPeekExe, null);
            if (native.IsClosed)
            {
                ReportHoverPeekFailure(native.undeliveredReason);
                return;
            }
            native.cliDisplay = target.ResolvedItem.DisplayName;
            hoverPeek = native;
            hoverPeekStarted = elapsed.ElapsedMilliseconds;
            hoverPeekStatus = null;
            UpdateHoverPeekButton();
            timer.Interval = 30;
            timer.Start();
            Report("正在打开 PowerToys Peek…");
        }

        private void ObserveHoverPeek()
        {
            IntPtr window = hoverPeek.WindowHandle;
            if (hoverPeekVisible)
            {
                if (hoverPeek.IsClosed || !Native.IsWindowVisible(window)) EndRetainedHover(true);
                return;
            }
            if (imagePreview.IsClosing)
            {
                hoverPeek.Close();
                hoverPeek = null;
                timer.Stop();
                return;
            }

            PeekAppearance appearance = hoverPeek.IsClosed ? PeekAppearance.Exited :
                WarmPeek.InspectPresentation(window, hoverPeek.ProcessId, hoverPeek.cliLeaf, hoverPeek.cliDisplay);
            if (appearance == PeekAppearance.VisibleTarget || appearance == PeekAppearance.VisibleWithoutFocus)
            {
                hoverPeekVisible = true;
                var local = imagePreview;
                imagePreview = null;
                local.Dismiss();
                timer.Interval = 100;
                ObserveRetainedFocus(false);
                Report("已打开 PowerToys Peek 预览");
                return;
            }
            if (appearance != PeekAppearance.Exited && elapsed.ElapsedMilliseconds - hoverPeekStarted < HoverPeekTimeoutMs)
                return;
            string failure = hoverPeek.undeliveredReason;
            hoverPeek.Close();
            hoverPeek = null;
            timer.Stop();
            ReportHoverPeekFailure(failure);
        }

        private void ReportHoverPeekFailure(string reason)
        {
            hoverPeekStatus = string.IsNullOrEmpty(reason) ? "PowerToys Peek 未显示此项目，仍可使用当前预览。" : reason;
            UpdateHoverPeekButton();
            Report(hoverPeekStatus);
        }

        private void CancelContentRead()
        {
            var pending = contentRead;
            contentRead = null;
            if (pending != null) pending.Cancel();
        }

        private bool BeginImagePreview(string file)
        {
            Rectangle anchor, area;
            if ((target.ResolvedItem != null && target.ResolvedItem.Directory) ||
                !PeekImagePreviewer.Supports(file) || !GetPreviewArea(out anchor, out area)) return false;
            int thumbnailSize = Math.Max(32, Math.Min(256, Math.Max(anchor.Width, anchor.Height)));
            QueueImagePreview(anchor, area, delegate {
                var cached = PeekCachedThumbnail.Read(file, thumbnailSize);
                if (cached != null || closed || clearImageReady) return cached;
                return PeekImagePreviewer.DecodeThumbnail(file, thumbnailSize);
            }, delegate { return PeekImagePreviewer.Decode(file, PeekImagePreviewer.DisplayLimit(area.Size)); });
            QueueImageInformation(file);
            return true;
        }

        private void QueueImageInformation(string file)
        {
            var read = new CancellationTokenSource();
            imageInformationRead = read;
            CancellationToken token = read.Token;
            Task.Run(async delegate {
                string information = null;
                try
                {
                    await ImageInformationReaders.WaitAsync(token).ConfigureAwait(false);
                    try
                    {
                        token.ThrowIfCancellationRequested();
                        information = PeekImagePreviewer.ReadFileInformation(file);
                    }
                    finally { ImageInformationReaders.Release(); }
                }
                catch (OperationCanceledException) { }
                catch (Exception ex) { Debug.WriteLine(ex); }
                try { selectionUi.Post(delegate { CompleteImageInformation(read, information); }, null); }
                catch (InvalidOperationException ex) { Debug.WriteLine(ex); }
            });
        }

        private void CompleteImageInformation(CancellationTokenSource read, string information)
        {
            bool current = imageInformationRead == read;
            if (current) imageInformationRead = null;
            read.Dispose();
            if (!current || closed || localKind != LocalPreviewKind.None) return;
            imageInformation = string.IsNullOrEmpty(information) ? "图片信息不可用" : information;
            if (imagePreview != null) imagePreview.SetImageInformation(imageInformation);
        }

        private void CancelImageInformation()
        {
            var pending = imageInformationRead;
            imageInformationRead = null;
            if (pending != null) pending.Cancel();
        }

        internal void QueueImagePreview(Rectangle anchor, Rectangle area,
            Func<BitmapSource> readThumbnail, Func<BitmapSource> decodeImage)
        {
            // Start both reads independently. A cache miss must not add a disk
            // round trip to the clear image's decode path.
            imageAnchor = anchor;
            imageArea = area;
            imageThumbnailAt = imageClearAt = -1;
            thumbnailReady = false;
            clearImageReady = false;
            placeholderPending = true;
            // Give the already-cached bitmap one short chance to supply the
            // opening frame. Beyond that, start the motion with the preview card.
            timer.Interval = ThumbnailHeadStartMs;
            timer.Start();
            thumbnailPending = ThumbnailReaders.Wait(0);
            if (thumbnailPending)
            {
                thumbnailPending = ThreadPool.QueueUserWorkItem(delegate {
                    ReadImage(ThumbnailReaders, readThumbnail, false);
                });
                if (!thumbnailPending) ThumbnailReaders.Release();
            }

            // A rapid new press may overlap a previous decode already underway.
            // Queue the clear image so an available thumbnail still gets upgraded.
            imagePending = true;
            imageCancellation = new CancellationTokenSource();
            ImageDecoders.WaitAsync(imageCancellation.Token).ContinueWith(wait => {
                if (wait.IsCanceled) return;
                ReadImage(ImageDecoders, decodeImage, true);
            }, TaskScheduler.Default);
        }

        private void ReadImage(SemaphoreSlim slot, Func<BitmapSource> read, bool clear)
        {
            BitmapSource image = null, motion = null;
            try
            {
                if (!closed) image = read();
                if (clear && image != null && !closed && !thumbnailReady)
                    motion = PeekImagePreviewer.MakeMotionPreview(image);
            }
            catch (Exception ex) { Debug.WriteLine(ex); }
            finally { slot.Release(); }
            if (!closed)
            {
                try { selectionUi.Post(delegate { OnImageReady(image, motion, clear); }, null); }
                catch (InvalidOperationException ex) { Debug.WriteLine(ex); }
            }
        }

        private void OnImageReady(BitmapSource image, BitmapSource motion, bool clear)
        {
            if (closed) return;
            if (hoverPeekVisible)
            {
                if (clear && imageCancellation != null)
                {
                    imageCancellation.Dispose();
                    imageCancellation = null;
                }
                return;
            }
            if (!clear)
            {
                thumbnailPending = false;
                if (image != null && !clearImageReady)
                {
                    previewArtwork = image;
                    imageThumbnailAt = elapsed.ElapsedMilliseconds;
                    if (imagePreview != null) imagePreview.SetThumbnail(image);
                    else ShowImagePreview(image);
                    thumbnailReady = imagePreview != null;
                }
            }
            else
            {
                imagePending = false;
                imageCancellation.Dispose();
                imageCancellation = null;
                clearImageReady = image != null;
                if (image != null)
                {
                    previewArtwork = null;
                    imageClearAt = elapsed.ElapsedMilliseconds;
                    if (imagePreview == null) ShowImagePreview(motion, !ReferenceEquals(image, motion));
                    else if (!thumbnailReady && motion != null) imagePreview.SetThumbnail(motion);
                    if (imagePreview != null && imagePreview.Handle != IntPtr.Zero)
                    {
                        thumbnailReady = true;
                        imagePreview.UpgradeImage(image);
                        Report("清晰图已就绪");
                    }
                }
            }
            if (!closed && !thumbnailPending && !imagePending &&
                (!thumbnailReady || (!clearImageReady && !string.IsNullOrEmpty(selectedFile))))
            {
                CancelImageInformation();
                placeholderPending = false;
                if (hoverPeek == null) timer.Stop();
                if (!string.IsNullOrEmpty(selectedFile))
                {
                    if (imagePreview != null)
                    {
                        localKind = LocalPreviewKind.Details;
                        imageFallbackToDetails = true;
                        imagePreview.UseContent(PreviewTitle(selectedFile));
                        LoadLocalContent(0);
                        return;
                    }
                    if (!keptAfterRelease && BeginLocalPreview(selectedFile, true)) return;
                }
                if (keptAfterRelease || target.HoverPosition != null) Reject("图片无法读取");
                else OpenPowerToysPreview();
            }
        }

        private void ShowImagePreview(BitmapSource image, bool thumbnail = true)
        {
            placeholderPending = false;
            timer.Stop();
            if (!keptAfterHover && !preparation.SameSource(target))
            {
                Reject(target.HoverPosition != null ? "图片加载期间，笔尖离开了当前项目" :
                    "图片加载期间，按下位置所在的文件视图已改变");
                return;
            }
            try
            {
                string title = string.IsNullOrEmpty(selectedFile) ? "图片预览" : Path.GetFileName(selectedFile);
                imagePreview = PeekImageWindow.Show(image, imageAnchor, imageArea, LocalPreviewDismissed,
                    thumbnail, imageInformation ?? "正在读取图片信息…", title, target.HoverPosition != null);
            }
            catch (Exception ex)
            {
                Debug.WriteLine(ex);
                return;
            }
            ReplaceRetainedPreview();
            DispatchMilliseconds = elapsed.ElapsedMilliseconds;
            presentation = new PreviewPresentation("内置图片预览", DispatchMilliseconds);
            timer.Interval = 30;
            timer.Start();
            NotifyOpening();
            Report((image == null ? "正在准备图片预览" : "已打开图片动效预览") + RetrySummary());
        }

        private void LocalPreviewDismissed()
        {
            CancelAvailabilityRead();
            CancelImageInformation();
            CancelContentRead();
            if (hoverPeekVisible) return;
            Present(PeekAppearance.Hidden);
            if (closed || imagePreview == null) return;
            if (keptAfterHover) EndRetainedHover(imagePreview.ClosedByUser);
            else if (keptAfterRelease) Close();
        }

        private void EndRetainedHover(bool manual)
        {
            var dismissed = hoverDismissed;
            Close();
            if (dismissed != null) dismissed(manual);
        }

        private void NotifyOpening()
        {
            if (openingReported) return;
            openingReported = true;
            if (AwaitingRetainedPresentation)
            {
                AwaitingRetainedPresentation = false;
                if (!KeepAfterRelease(pendingRetainedFocusLoss)) { Close(); return; }
            }
            if (onOpening != null) onOpening();
        }

        private void ReplaceRetainedPreview()
        {
            if (beforeOpening != null)
            {
                var replace = beforeOpening;
                beforeOpening = null;
                replace();
                residentReplacementStarted = elapsed.ElapsedMilliseconds;
            }
        }

        private void OpenPowerToysPreview()
        {
            if (target != null && target.CommonPicker) { Reject("无法显示此项目的预览"); return; }
            if (string.IsNullOrEmpty(exe)) { Reject("此项目需要 PowerToys Peek"); return; }
            ReplaceRetainedPreview();
            PeekImageWindow.CloseActive();
            if (residentReplacementStarted < 0) residentReplacementStarted = elapsed.ElapsedMilliseconds;
            WarmResult result;
            string reason;
            bool waitForResident = elapsed.ElapsedMilliseconds - residentReplacementStarted < 250;
            try { result = WarmPeek.TryOpen(target, selectedFile, exe, out warm, out reason, waitForResident); }
            catch (Exception e) { Reject("常驻 Peek 调用失败，错误码 0x" + e.HResult.ToString("X8")); return; }
            if (result == WarmResult.Busy) { Reject(reason); return; }
            if (result == WarmResult.Retiring)
            {
                waitingToRetry = true;
                timer.Interval = 28;
                timer.Start();
                return;
            }
            if (result == WarmResult.Started)
            {
                UsedResident = true;
                DispatchMilliseconds = elapsed.ElapsedMilliseconds;
                presentation = new PreviewPresentation(true,DispatchMilliseconds);
                warm.WatchPresentation(Report, delegate(PeekAppearance state) {
                    Present(state);
                    ObserveRetainedFocus(false);
                });
                NotifyOpening();
                Report("已发出常驻 Peek 请求" + RetrySummary());
                return;
            }
            Launch(reason);
        }

        private bool PrepareExplorerDispatch()
        {
            var item = target.ResolvedItem;
            if (item == null || (explorerPromotionItem != null && !ShellSelection.SameDesktopIdentity(item,explorerPromotionItem)))
            { Reject("指针下的资源管理器项目已改变"); return true; }
            IntPtr foreground = Native.GetForegroundWindow();
            bool mayActivate = foreground == IntPtr.Zero || (item.NativeOnly && foreground == target.ForegroundAtDown &&
                foreground != target.Foreground);
            if (!explorerActivationAttempted && mayActivate && (target.ExplorerItemSelected || item.NativeOnly) &&
                preparation.SameSource(target))
            {
                explorerActivationAttempted = true;
                Native.SetForegroundWindow(target.Foreground);
            }
            if (!item.NativeOnly || Preview.CanShareExplorer(target,Preview.Capture())) return false;
            if (!preparation.SameSource(target))
            { Reject("系统项目的文件视图已改变"); return true; }
            if (explorerPromotionStarted < 0)
            { explorerPromotionStarted = elapsed.ElapsedMilliseconds; explorerPromotionItem = item; }
            if (elapsed.ElapsedMilliseconds - explorerPromotionStarted >= 280 || elapsed.ElapsedMilliseconds >= SelectionWakeRetry.TimeoutMs)
            { Reject("Windows 尚未激活或选中此系统项目"); return true; }
            waitingToRetry = true; timer.Interval = 25; timer.Start(); return true;
        }

        // Return true when this call has been deferred or rejected. Shell-only
        // objects require a verified foreground selection for the native event.
        private bool PrepareDesktopDispatch()
        {
            var item = target.ResolvedItem;
            if (item == null) { Reject("桌面命中项尚未确认"); return true; }
            if (target.RequestedDesktopItem != null && !ShellSelection.SameDesktopIdentity(item,target.RequestedDesktopItem))
            { Reject("桌面指针命中项已改变"); return true; }
            IntPtr fore = Native.GetForegroundWindow();
            if (fore == IntPtr.Zero && !desktopActivationAttempted && (item.NativeOnly || target.DesktopItemSelected) &&
                preparation.SameSource(target))
            {
                desktopActivationAttempted = true;
                Native.SetForegroundWindow(target.Foreground);
            }
            var current = Preview.Capture();
            if (Preview.CanShareDesktop(target,current) || !item.NativeOnly) return false;
            fore = Native.GetForegroundWindow();
            if (!preparation.SameSource(target) || (fore != IntPtr.Zero && (current == null || !current.Desktop)))
            { Reject("桌面虚拟项目需要已激活的桌面才能预览"); return true; }
            if (desktopPromotionStarted < 0) desktopPromotionStarted = elapsed.ElapsedMilliseconds;
            if (elapsed.ElapsedMilliseconds-desktopPromotionStarted > 280 || elapsed.ElapsedMilliseconds >= SelectionWakeRetry.TimeoutMs)
            { Reject("桌面尚未完成激活或项目选择"); return true; }
            target.RequestedDesktopItem = item;
            target.MaySelectDesktopItem = delegate { return !closed; };
            waitingToRetry = true; timer.Interval = 25; timer.Start();
            return true;
        }

        internal static PreviewSession OpenKnownFile(string file, string exe, Action<string> status)
        {
            var session = new PreviewSession(exe, status, null);
            session.selectedFile = file;
            session.Launch(null);
            return session;
        }

        private void Tick(object sender, EventArgs args)
        {
            if (closed) return;
            if (hoverPeek != null)
            {
                ObserveHoverPeek();
                return;
            }
            if (imagePreview != null)
            {
                if (imagePreview.Handle == IntPtr.Zero) timer.Stop();
                else if (imagePreview.HasRendered)
                {
                    Present(PeekAppearance.VisibleWithoutFocus);
                    timer.Stop();
                }
                return;
            }
            if (placeholderPending)
            {
                ShowImagePreview(null);
                return;
            }
            if (waitingToRetry)
            {
                timer.Stop();
                if (elapsed.ElapsedMilliseconds >= SelectionWakeRetry.TimeoutMs ||
                    (!preparation.SameSource(target) && !Preview.PickerTemporarilyWithoutForeground(target)))
                { Reject(elapsed.ElapsedMilliseconds >= SelectionWakeRetry.TimeoutMs ? "等待选区超时" : "等待选区时窗口或指针已改变"); return; }
                RequestSelection(); return;
            }
            if (process == null)
            {
                Reject("读取所选项目超时");
                return;
            }
            if (process.HasExited)
            {
                Present(PeekAppearance.Exited);
                if (process.ExitCode != 0) Report("Peek 已退出，代码 " + process.ExitCode);
                Close();
                return;
            }
            if (WindowHandle == IntPtr.Zero)
            {
                process.Refresh();
                IntPtr window = process.MainWindowHandle;
                Present(WarmPeek.InspectPresentation(window,ProcessId,cliLeaf,cliDisplay));
                if (window == IntPtr.Zero || !Native.IsWindowVisible(window) || !Native.OwnedBy(window, ProcessId)) return;
                windowHandle = window;
                timer.Interval = keptAfterRelease ? 250 : 100;
                ObserveRetainedFocus(false);
            }
            else Present(WarmPeek.InspectPresentation(WindowHandle,ProcessId,cliLeaf,cliDisplay));
        }

        private void Launch(string fallbackReason, bool useResolvedFile = false)
        {
            if (String.IsNullOrEmpty(selectedFile) || (target != null && target.ResolvedItem != null && target.ResolvedItem.NativeOnly))
            {
                Reject("此系统项目需要常驻 Peek 读取当前选区。" + fallbackReason); return;
            }
            if (!useResolvedFile && target != null && !preparation.SameSource(target))
            {
                Reject("项目或前台已改变"); return;
            }
            try
            {
                process = Process.Start(new ProcessStartInfo(exe, Preview.QuoteItemPath(selectedFile)) {
                    UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName(exe)
                });
                if (process == null) throw new InvalidOperationException("没有新建 Peek 进程");
                processId = process.Id;
                DispatchMilliseconds = elapsed.ElapsedMilliseconds;
                presentation = new PreviewPresentation(false,DispatchMilliseconds);
                cliLeaf = Path.GetFileName(selectedFile.TrimEnd(Path.DirectorySeparatorChar,Path.AltDirectorySeparatorChar));
                cliDisplay = target == null ? null : target.SelectedDisplayName;
                presentationHandler = OnPrivateWindow;
                presentationHook = Native.SetWinEventHook(0x8002, 0x8003,
                    IntPtr.Zero,presentationHandler,(uint)processId,0,0);
                // Keep the process handle open so later cleanup can only affect this launch.
                IntPtr privateHandle = process.Handle;
                timer.Interval = 30; timer.Start();
                NotifyOpening();
                Report((string.IsNullOrEmpty(fallbackReason) ? "已启动独立 Peek 预览" : fallbackReason + "，已启动独立预览") + RetrySummary());
            }
            catch (Exception e) { Reject("启动 Peek 失败，错误码 0x" + e.HResult.ToString("X8")); }
        }

        private void Report(string message) { if (status != null) status(message); }

        private void Reject(string reason)
        {
            undeliveredReason = reason;
            Report(reason); Close();
        }

        private void OnPrivateWindow(IntPtr hook,uint evt,IntPtr hwnd,int obj,int child,uint tid,uint time)
        {
            if (closed || obj != 0 || child != 0 || !WarmPeek.IsPeekWindow(hwnd, processId)) return;
            if (windowHandle != IntPtr.Zero && windowHandle != hwnd) return;
            Present(WarmPeek.InspectPresentation(hwnd,processId,cliLeaf,cliDisplay));
        }

        private void Present(PeekAppearance state)
        {
            long now = elapsed.ElapsedMilliseconds;
            if (!closed && presentation != null && presentation.Record(state,now)) Report(presentation.Describe(now));
        }

        internal string DescribeAtEnd()
        {
            if (endSnapshot != null) return endSnapshot;
            if (presentation == null)
            {
                string reason = undeliveredReason;
                if (string.IsNullOrEmpty(reason))
                    reason = thumbnailPending || imagePending ? "松手时图片首帧尚未就绪" :
                        previousIssue != SelectionIssue.None ? SelectionWakeRetry.Describe(previousIssue) :
                        SelectionAttempts > 0 ? "按压结束前尚未完成命中或选区确认" : "尚未开始选区确认";
                return String.Format("尚未向 Peek 派发预览请求。选区检查 {0} 次，经过 {1} ms。{2}",
                    SelectionAttempts, elapsed.ElapsedMilliseconds, reason);
            }
            PeekAppearance? observed = null;
            try
            {
                if (imagePreview != null)
                    observed = imagePreview.Handle != IntPtr.Zero && imagePreview.HasRendered
                        ? PeekAppearance.VisibleWithoutFocus : PeekAppearance.Hidden;
                else if (warm != null) observed = warm.SamplePresentation();
                else if (process != null)
                {
                    if (process.HasExited) observed = PeekAppearance.Exited;
                    else
                    {
                        IntPtr sample = windowHandle;
                        if (sample == IntPtr.Zero) { process.Refresh(); sample = process.MainWindowHandle; }
                        observed = WarmPeek.InspectPresentation(sample,processId,cliLeaf,cliDisplay);
                    }
                }
            }
            catch (InvalidOperationException) { observed = PeekAppearance.Unverified; }
            catch (System.ComponentModel.Win32Exception) { observed = PeekAppearance.Unverified; }
            long now = elapsed.ElapsedMilliseconds;
            if (observed.HasValue) presentation.Record(observed.Value,now);
            string summary = presentation.Describe(now);
            if (imagePreview == null) return summary;
            long firstFrame = FirstFrameMilliseconds;
            if (localKind != LocalPreviewKind.None)
                return summary + string.Format(" 选项确认 {0} ms，窗口首帧 {1}，内容就绪 {2}。",
                    SelectionMilliseconds, DescribeImageTime(firstFrame), DescribeImageTime(contentReadyAt));
            return summary + string.Format(" 选项确认 {0} ms，窗口首帧 {1}，缩略图就绪 {2}，清晰图就绪 {3}。",
                SelectionMilliseconds, DescribeImageTime(firstFrame), DescribeImageTime(imageThumbnailAt), DescribeImageTime(imageClearAt));
        }

        private static string DescribeImageTime(long milliseconds)
        {
            return milliseconds >= 0 ? milliseconds + " ms" : "未就绪";
        }

        private string RetrySummary()
        {
            return previousIssue == SelectionIssue.None ? string.Empty : string.Format("（{0}，第 {1} 次检查就绪）",
                SelectionWakeRetry.Describe(previousIssue),SelectionAttempts);
        }

        internal bool KeepAfterRelease(bool closeOnFocusLoss = false)
        {
            // The physical release ends selection. Only a request that has been
            // sent to Peek can continue and show its own window afterwards.
            if (closed) return false;
            if (presentation == null)
            {
                if (target == null || preparation == null || target.HoverPosition != null ||
                    (!target.ExplorerFromPointer && !target.DesktopFromPointer && !target.CommonPicker &&
                    target.ResolvedItem == null)) return false;
                AwaitingRetainedPresentation = true;
                pendingRetainedFocusLoss = closeOnFocusLoss;
                return true;
            }
            if (imagePreview != null)
            {
                if (!imagePreview.KeepAfterRelease()) return false;
            }
            else if (warm != null)
            {
                if (!warm.KeepAfterRelease()) return false;
            }
            else
            {
                if (process == null) return false;
                try { if (process.HasExited) return false; }
                catch (InvalidOperationException) { return false; }
                catch (System.ComponentModel.Win32Exception) { return false; }
                if (windowHandle != IntPtr.Zero) timer.Interval = 250;
            }
            Retain();
            SetCloseOnFocusLoss(closeOnFocusLoss, justReleased: true);
            return true;
        }

        internal void SetCloseOnFocusLoss(bool enabled)
        {
            if (AwaitingRetainedPresentation) pendingRetainedFocusLoss = enabled;
            SetCloseOnFocusLoss(enabled, justReleased: false);
        }

        private void SetCloseOnFocusLoss(bool enabled, bool justReleased)
        {
            if (closed || !keptAfterRelease) return;
            if (!enabled)
            {
                StopWatchingForeground();
                return;
            }
            if (dismissRetainedOnFocusLoss) return;
            dismissRetainedOnFocusLoss = true;
            dismissalWatchStartedAt = Environment.TickCount;
            settlingPhysicalRelease = justReleased;
            if (justReleased)
            {
                openingPressPoint = target == null ? (Point?)null : target.Point;
                Point cursor;
                if (Native.GetPhysicalCursorPos(out cursor)) releasePoint = cursor;
            }
            foregroundAtRetention = WindowFamily(Native.GetForegroundWindow());
            foregroundHandler = delegate(IntPtr hook, uint kind, IntPtr foreground, int obj, int child, uint thread, uint time) {
                ObserveRetainedFocus(true, foreground, unchecked((int)time));
            };
            foregroundHook = Native.SetWinEventHook(ForegroundChanged, ForegroundChanged,
                IntPtr.Zero, foregroundHandler, 0, 0, 0);
            if (keptAfterHover)
            {
                ObserveRetainedFocus(false);
                return;
            }
            var context = selectionUi ?? new WindowsFormsSynchronizationContext();
            int watch = dismissalWatchVersion;
            retainedMouseHook = new RetainedPreviewMouseHook(delegate(Point point, int inputTick) {
                if (IsOpeningPress(point, inputTick)) return;
                IntPtr expectedWindow = WindowHandle;
                if (expectedWindow == IntPtr.Zero) return;
                context.Post(delegate {
                    if (watch == dismissalWatchVersion) CloseOnOutsidePress(expectedWindow, point);
                }, null);
            });
            ObserveRetainedFocus(false);
        }

        private IntPtr RetainedWindowForDismissal()
        {
            if (closed || !dismissRetainedOnFocusLoss || !keptAfterRelease) return IntPtr.Zero;
            // Switching to native Peek may temporarily move focus before its window is verified.
            if (keptAfterHover && hoverPeek != null)
                return hoverPeekVisible && !hoverPeek.closed && Native.IsWindowVisible(hoverPeek.WindowHandle)
                    ? hoverPeek.WindowHandle : IntPtr.Zero;
            IntPtr preview = WindowHandle;
            if (preview == IntPtr.Zero) return IntPtr.Zero;
            if (imagePreview != null) return imagePreview.IsClosing ? IntPtr.Zero : preview;
            if (warm != null ? !warm.OwnsShownTarget(preview) :
                !WarmPeek.OwnsShownTarget(preview, processId, cliLeaf, cliDisplay))
            {
                focusedPreview = IntPtr.Zero;
                if (warm != null && warm.Finished) StopWatchingForeground();
                return IntPtr.Zero;
            }
            return preview;
        }

        private static IntPtr WindowFamily(IntPtr window)
        {
            if (window == IntPtr.Zero) return IntPtr.Zero;
            IntPtr owner = Native.GetAncestor(window, 3); // GA_ROOTOWNER
            return owner == IntPtr.Zero ? window : owner;
        }

        private void ObserveRetainedFocus(bool closeIfLost, IntPtr eventWindow = default(IntPtr), int inputTick = 0)
        {
            IntPtr preview = RetainedWindowForDismissal();
            if (preview == IntPtr.Zero) return;
            int age = unchecked(inputTick - dismissalWatchStartedAt);
            if (closeIfLost && age < 0) return;
            IntPtr family = WindowFamily(preview);
            IntPtr foreground = WindowFamily(Native.GetForegroundWindow());
            if (foreground == IntPtr.Zero || (closeIfLost && WindowFamily(eventWindow) != foreground)) return;
            if (keptAfterHover)
            {
                // A passive preview does not take focus. Arm dismissal only after the user activates it.
                if (foreground == family) focusedPreview = preview;
                else if (closeIfLost && focusedPreview == preview) EndRetainedHover(false);
                return;
            }
            if (closeIfLost && settlingPhysicalRelease && age < ReleaseSettleMilliseconds)
            {
                // The shell can finish activating the opening click after physical button-up.
                if (foreground != family) foregroundAtRetention = foreground;
                return;
            }
            if (foreground == family) focusedPreview = preview;
            else if (closeIfLost && settlingPhysicalRelease && age < 2 * ReleaseSettleMilliseconds &&
                focusedPreview != preview && IsOpeningWindow(foreground))
                foregroundAtRetention = foreground;
            else if (closeIfLost && (focusedPreview == preview ||
                (foregroundAtRetention != IntPtr.Zero && foreground != foregroundAtRetention)))
                Close();
            else if (foregroundAtRetention == IntPtr.Zero) foregroundAtRetention = foreground;
        }

        private bool IsOpeningPress(Point point, int inputTick)
        {
            int age = unchecked(inputTick - dismissalWatchStartedAt);
            // A click replay from the opening gesture can arrive after button-up at its original point.
            return age < 0 || (settlingPhysicalRelease && age < ReleaseSettleMilliseconds &&
                (NearPoint(openingPressPoint, point) || NearPoint(releasePoint, point)));
        }

        private static bool NearPoint(Point? reference, Point point)
        {
            return reference.HasValue && Math.Abs(reference.Value.X - point.X) <= ReleasePointerTolerance &&
                Math.Abs(reference.Value.Y - point.Y) <= ReleasePointerTolerance;
        }

        private bool IsOpeningWindow(IntPtr foreground)
        {
            if (target == null) return false;
            if (foreground == WindowFamily(target.Foreground)) return true;
            if (!target.Desktop) return false;
            string type = Native.ClassName(foreground);
            return type == "Progman" || type == "WorkerW";
        }

        private void CloseOnOutsidePress(IntPtr expectedWindow, Point point)
        {
            IntPtr window = RetainedWindowForDismissal();
            if (window == IntPtr.Zero || window != expectedWindow) return;
            if (imagePreview != null && imagePreview.VisibleBounds.Contains(point)) return;
            IntPtr hit = WindowFamily(Native.WindowFromPhysicalPoint(point));
            if (hit != IntPtr.Zero && hit != WindowFamily(window)) Close();
        }

        private void StopWatchingForeground()
        {
            dismissRetainedOnFocusLoss = false;
            dismissalWatchVersion++;
            if (retainedMouseHook != null) retainedMouseHook.Dispose();
            retainedMouseHook = null;
            if (foregroundHook != IntPtr.Zero) Native.UnhookWinEvent(foregroundHook);
            foregroundHook = IntPtr.Zero;
            foregroundHandler = null;
            focusedPreview = IntPtr.Zero;
            foregroundAtRetention = IntPtr.Zero;
            settlingPhysicalRelease = false;
            openingPressPoint = releasePoint = null;
        }

        internal bool TryKeepAfterHover(Action<bool> onDismissed)
        {
            if (closed || target == null || target.HoverPosition == null || imagePreview == null ||
                !imagePreview.KeepAfterHover()) return false;
            keptAfterHover = true;
            hoverDismissed = onDismissed;
            target.HoverPosition = null;
            Retain();
            if (target.ResolvedItem != null && !target.ResolvedItem.NativeOnly)
            {
                hoverPeekExe = Preview.PeekPath();
                UpdateHoverPeekButton();
            }
            return true;
        }

        private void Retain()
        {
            keptAfterRelease = true;
            endSnapshot = DescribeAtEnd();
            if (preparation != null) { preparation.Cancel(); preparation = null; }
        }

        internal void Close()
        {
            if (closed) return;
            endSnapshot = DescribeAtEnd();
            closed = true;
            EndCoveredHitTest();
            AwaitingRetainedPresentation = false;
            StopWatchingForeground();
            hoverDismissed = null;
            if (preparation != null) preparation.Cancel();
            if (imageCancellation != null) imageCancellation.Cancel();
            CancelAvailabilityRead();
            CancelImageInformation();
            CancelContentRead();
            if (hoverPeek != null) { hoverPeek.Close(); hoverPeek = null; }
            if (imagePreview != null) imagePreview.Close();
            timer.Stop(); timer.Dispose();
            if (presentationHook != IntPtr.Zero) { Native.UnhookWinEvent(presentationHook); presentationHook = IntPtr.Zero; }
            if (pickerWindowHook != IntPtr.Zero) { Native.UnhookWinEvent(pickerWindowHook); pickerWindowHook = IntPtr.Zero; }
            pickerWindowHandler = null;
            CloseNative();
        }

        private void CloseNative()
        {
            if (warm != null) warm.Close();
            Process own = process;
            process = null;
            if (own == null) return;
            try
            {
                if (own.HasExited) { own.Dispose(); return; }
                own.Refresh();
                IntPtr hwnd = Native.OwnedBy(windowHandle, processId) ? windowHandle : own.MainWindowHandle;
                if (hwnd == IntPtr.Zero || !Native.OwnedBy(hwnd, processId) || !Native.PostMessage(hwnd, 0x0010, IntPtr.Zero, IntPtr.Zero))
                {
                    // Released before WinUI created its window. This short-lived CLI instance
                    // belongs exclusively to this press; stop it before it can surface later.
                    own.Kill(); own.Dispose(); return;
                }
                ThreadPool.QueueUserWorkItem(delegate
                {
                    try { if (!own.WaitForExit(1400)) own.Kill(); }
                    catch (InvalidOperationException) { }
                    catch (System.ComponentModel.Win32Exception) { }
                    finally { own.Dispose(); }
                });
            }
            catch (InvalidOperationException) { own.Dispose(); }
            catch (System.ComponentModel.Win32Exception) { own.Dispose(); }
        }
    }

    internal static class ShellSelection
    {
        internal static bool SameSource(PreviewTarget target)
        {
            if (target.HoverPosition != null)
            {
                Point? point = target.HoverPosition();
                if (!point.HasValue || !Preview.HoverSurfaceContains(target, point.Value)) return false;
                if (!target.HoverBounds.IsEmpty) return target.HoverBounds.Contains(point.Value.X, point.Value.Y);
                return Math.Abs(point.Value.X - target.Point.X) <= SystemInformation.DragSize.Width &&
                    Math.Abs(point.Value.Y - target.Point.Y) <= SystemInformation.DragSize.Height;
            }
            Point physicalPoint;
            bool covered = target.CoveringRetainedWindow != IntPtr.Zero;
            PreviewTarget current = covered
                ? (Native.GetPhysicalCursorPos(out physicalPoint)
                    ? Preview.CaptureBehindRetainedPreview(physicalPoint, target.CoveringRetainedWindow, target.ForegroundAtDown) : null)
                : target.DesktopFromPointer ? Preview.CaptureDesktopAtPoint(target.ForegroundAtDown) :
                    target.CommonPicker ? Preview.CapturePickerAtPoint(target.Foreground, target.ForegroundAtDown) :
                    target.ExplorerFromPointer ? Preview.CaptureExplorerAtPoint(target.Foreground,target.ForegroundAtDown) : Preview.Capture();
            if (target.CommonPicker && (current == null || !current.CommonPicker || current.ShellView != target.ShellView ||
                (!target.PickerRowBounds.IsEmpty && !target.PickerRowBounds.Contains(current.Point.X, current.Point.Y))))
                return false;
            bool same = current != null && current.Foreground == target.Foreground &&
                (current.Hit == target.Hit || (target.ShellView != IntPtr.Zero && Native.IsWindowVisible(target.ShellView) &&
                    (current.Hit == target.ShellView || Native.IsChild(target.ShellView,current.Hit)))) &&
                Math.Abs(current.Point.X-target.Point.X) <= SystemInformation.DragSize.Width &&
                Math.Abs(current.Point.Y-target.Point.Y) <= SystemInformation.DragSize.Height;
            if (same) target.Hit = current.Hit;
            return same;
        }

        [ThreadStatic] private static object shellWindows;
        [ThreadStatic] private static object lastBrowser;

        // A stale shell proxy may return a failed HRESULT without throwing.
        // Dispose it on its owning STA before retrying the same live click.
        internal static void ResetCache()
        {
            var view = lastBrowser; var shell = shellWindows;
            lastBrowser = shellWindows = null;
            try { Release(view); } catch (InvalidComObjectException) { }
            try { Release(shell); } catch (InvalidComObjectException) { }
        }

        private static CacheRequest HitProperties()
        {
            var request = new CacheRequest { TreeFilter = Automation.RawViewCondition };
            request.Add(AutomationElement.ControlTypeProperty);
            request.Add(AutomationElement.AutomationIdProperty);
            request.Add(AutomationElement.BoundingRectangleProperty);
            request.Add(AutomationElement.IsOffscreenProperty);
            request.Add(AutomationElement.NameProperty);
            request.Add(AutomationElement.ProcessIdProperty);
            request.Add(SelectionItemPattern.IsSelectedProperty);
            return request;
        }

        private static AutomationElement FindItem(PreviewTarget target, out SelectionIssue issue)
        {
            AutomationElement editor;
            var row = FindItem(target,out issue,out editor);
            if (editor == null) return row;
            issue = SelectionIssue.Editing;
            return null;
        }

        private static AutomationElement FindItem(PreviewTarget target, out SelectionIssue issue, out AutomationElement editor)
        {
            editor = null;
            target.HitImageBounds = target.HitNameCellBounds = System.Windows.Rect.Empty;
            target.CoveredSelectionFallback = false;
            bool coveredGesture = target.CoveringRetainedWindow != IntPtr.Zero;
            if (coveredGesture &&
                Native.GetAncestor(Native.WindowFromPhysicalPoint(target.Point), 2) == target.CoveringRetainedWindow)
                return FindCoveredItem(target, out issue);
            var request = HitProperties();
            AutomationElement element;
            using (request.Activate())
                element = AutomationElement.FromPoint(new System.Windows.Point(target.Point.X,target.Point.Y));
            // Providers may still report our overlay during a layered-window style change.
            if (coveredGesture && (element == null || !Native.OwnedBy(target.Foreground, element.Cached.ProcessId)))
                return FindCoveredItem(target, out issue);
            issue = element == null ? SelectionIssue.ProviderPending : SelectionIssue.Blank;
            for (int i = 0; element != null && i < 18; i++,element=TreeWalker.RawViewWalker.GetParent(element, request))
            {
                var hit = element.Cached;
                ControlType type = hit.ControlType;
                if (type == ControlType.Edit)
                {
                    if (editor != null) { issue = SelectionIssue.Editing; return null; }
                    editor = element;
                    issue = SelectionIssue.Editing;
                }
                if (type == ControlType.ListItem || type == ControlType.DataItem) { issue = SelectionIssue.None; return element; }
                if (hit.IsOffscreen) continue;
                // Keep any actual image or Name cell already on the hit path.
                // An image absent from this path uses the verified row's geometry.
                if (type == ControlType.Image && target.HitImageBounds.IsEmpty)
                    target.HitImageBounds = hit.BoundingRectangle;
                if (hit.AutomationId == "System.ItemNameDisplay")
                    target.HitNameCellBounds = hit.BoundingRectangle;
            }
            if (coveredGesture && editor == null)
                return FindCoveredItem(target, out issue);
            return null;
        }

        private static AutomationElement FindCoveredItem(PreviewTarget target, out SelectionIssue issue)
        {
            issue = SelectionIssue.CoveredItemPending;
            // A global UI Automation hit finds our preview. Search inside the verified shell
            // view instead, and accept only a unique visible row at the physical point.
            IntPtr view = target.Desktop ? target.Hit : target.ShellView;
            if (view == IntPtr.Zero) return null;
            var root = AutomationElement.FromHandle(view);
            if (root == null) { issue = SelectionIssue.ProviderPending; return null; }
            var request = HitProperties();
            AutomationElementCollection rows;
            using (request.Activate())
                rows = root.FindAll(TreeScope.Descendants, new AndCondition(
                    new PropertyCondition(AutomationElement.IsOffscreenProperty, false),
                    new OrCondition(new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.ListItem),
                        new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.DataItem))));
            var point = new System.Windows.Point(target.Point.X, target.Point.Y);
            AutomationElement match = null;
            foreach (AutomationElement row in rows)
            {
                if (!row.Cached.BoundingRectangle.Contains(point)) continue;
                if (match != null) { issue = SelectionIssue.ItemChanged; return null; }
                match = row;
            }
            if (match != null) { issue = SelectionIssue.None; return match; }
            if (target.CommonPicker) return null;
            var selectedAtPoint = FindSelectedCoveredItem(root, point, request, target.Foreground);
            if (selectedAtPoint == null) return null;
            target.CoveredSelectionFallback = true;
            issue = SelectionIssue.None;
            return selectedAtPoint;
        }

        private static AutomationElement FindSelectedCoveredItem(AutomationElement root, System.Windows.Point point,
            CacheRequest request, IntPtr explorer)
        {
            var selectionContainer = root;
            object selection;
            try
            {
                if (!selectionContainer.TryGetCurrentPattern(SelectionPattern.Pattern, out selection))
                {
                    selectionContainer = root.FindFirst(TreeScope.Descendants,
                        new PropertyCondition(AutomationElement.IsSelectionPatternAvailableProperty, true));
                    if (selectionContainer == null || !selectionContainer.TryGetCurrentPattern(SelectionPattern.Pattern, out selection))
                        return null;
                }
                AutomationElement[] selected = ((SelectionPattern)selection).Current.GetSelection();
                if (selected == null || selected.Length != 1) return null;
                var rowAtPoint = selected[0].GetUpdatedCache(request);
                var hit = rowAtPoint.Cached;
                if (hit.IsOffscreen || !hit.BoundingRectangle.Contains(point) ||
                    (hit.ControlType != ControlType.ListItem && hit.ControlType != ControlType.DataItem) ||
                    !Native.OwnedBy(explorer, hit.ProcessId)) return null;
                return rowAtPoint;
            }
            catch (InvalidOperationException) { return null; }
            catch (NotSupportedException) { return null; }
        }

        internal static AutomationElement Preload(PreviewTarget target)
        {
            if (target.CoveringRetainedWindow != IntPtr.Zero || !SameSource(target)) return null;
            SelectionIssue issue;
            if (target.CommonPicker)
            {
                target.PickerPreparedDirectory = CommonPickerSelection.WarmDirectory(target);
                if (target.PickerPreparedDirectory == null) return null;
                AutomationElement editor;
                return FindItem(target, out issue, out editor);
            }
            var item = FindItem(target,out issue);
            // Resolve COM proxies but never fetch the file or open a preview on an ordinary click.
            if (item != null) LocateBrowser(target);
            return item;
        }

        private static bool IsSelected(AutomationElement item)
        {
            if (item == null) return false;
            object selected = item.GetCurrentPropertyValue(SelectionItemPattern.IsSelectedProperty,true);
            return selected is bool && (bool)selected;
        }

        private static AutomationElement RefreshCachedItem(PreviewTarget target, AutomationElement item, bool requireSelection = true)
        {
            if (item == null) return null;
            try
            {
                var refreshed = item.GetUpdatedCache(HitProperties());
                var hit = refreshed.Cached;
                if (hit.IsOffscreen || !hit.BoundingRectangle.Contains(target.Point.X, target.Point.Y)) return null;
                if (requireSelection)
                {
                    object selected = refreshed.GetCachedPropertyValue(SelectionItemPattern.IsSelectedProperty, true);
                    if (!(selected is bool && (bool)selected)) return null;
                }
                else if (!String.Equals(hit.Name, item.Cached.Name, StringComparison.Ordinal)) return null;
                if (hit.BoundingRectangle != item.Cached.BoundingRectangle)
                    target.HitImageBounds = target.HitNameCellBounds = System.Windows.Rect.Empty;
                return refreshed;
            }
            catch (ElementNotAvailableException) { return null; }
            catch (COMException) { return null; }
            catch (InvalidOperationException) { return null; }
        }

        internal static string Read(PreviewTarget target) { SelectionIssue issue; return Read(target, null, out issue); }

        internal static string Read(PreviewTarget target, AutomationElement cachedItem, out SelectionIssue issue)
        {
            issue = SelectionIssue.None;
            if (target.DesktopFromPointer) return ReadDesktopHit(target,out issue);
            if (target.ExplorerFromPointer) return ReadExplorerHit(target,cachedItem,out issue);
            if (target.CommonPicker) return ReadPickerHit(target, cachedItem, out issue);
            AutomationElement focus = AutomationElement.FocusedElement;
            if (focus != null && focus.Current.ControlType == ControlType.Edit &&
                Native.OwnedBy(target.Foreground,focus.Current.ProcessId))
            { issue = SelectionIssue.Editing; return null; }
            cachedItem = RefreshCachedItem(target,cachedItem);
            if (cachedItem == null)
            {
                cachedItem = FindItem(target,out issue);
                if (cachedItem == null) return null;
                if (!IsSelected(cachedItem)) { issue = SelectionIssue.SelectionPending; return null; }
            }
            var browser = LocateBrowser(target);
            if (browser == null) { ResetCache(); issue = SelectionIssue.ViewPending; return null; }
            string path = ReadSelectedItem(browser, target, out issue);
            if (path == null) return null;
            // During activation the UIA selection and ShellWindows.Document can
            // briefly refer to different items even when both report a single selection.
            string hitName = cachedItem.Cached.Name;
            if (!SelectionWakeRetry.ItemNamesAgree(hitName,target.SelectedDisplayName,path))
            { issue = SelectionIssue.ItemChanged; return null; }
            SetImageAnchor(target, cachedItem.Cached.BoundingRectangle);
            return path;
        }

        private static string ReadPickerHit(PreviewTarget target, AutomationElement cachedItem, out SelectionIssue issue)
        {
            issue = SelectionIssue.None;
            if (Native.HasTextInputFocus(target.Foreground, target.ShellView))
            { issue = SelectionIssue.Editing; return null; }
            var row = RefreshCachedItem(target, cachedItem, requireSelection: false);
            if (row == null)
            {
                target.PickerPreparedDirectory = null;
                AutomationElement editor;
                row = FindItem(target, out issue, out editor);
            }
            if (row == null)
            {
                // A newly opened view can initially expose only its container.
                // This retries on the same dialog/point for the current hold only.
                if (issue == SelectionIssue.Blank) issue = SelectionIssue.ProviderPending;
                return null;
            }
            var bounds = row.Cached.BoundingRectangle;
            if (row.Cached.IsOffscreen || !bounds.Contains(target.Point.X, target.Point.Y))
            { issue = SelectionIssue.ProviderPending; return null; }
            string file = CommonPickerSelection.Read(target, row, null, out issue);
            if (file != null)
            {
                target.PickerRowBounds = bounds;
                SetImageAnchor(target, bounds);
            }
            return file;
        }

        // Explorer can publish the physical button before the UIA selection,
        // and its selection can still describe the item from the previous click.
        // Bind to the visible tab and row under the finger independently of this.
        private static string ReadExplorerHit(PreviewTarget target, AutomationElement cached, out SelectionIssue issue)
        {
            issue = SelectionIssue.None;
            target.ExplorerItemSelected = false;
            target.UnchangedInlineRename = false;
            bool foreground = Native.GetForegroundWindow() == target.Foreground;
            // Explorer's virtual item can expose an Edit node long after the
            // real rename box has lost focus. Its existence alone cannot block
            // a press; Peek itself checks the native focused HWND and caret.
            bool editing = foreground && Native.HasTextInputFocus(target.Foreground);
            if (editing && target.HoverPosition != null) { issue = SelectionIssue.Editing; return null; }
            var focus = editing ? AutomationElement.FocusedElement : null;
            AutomationElement inlineEditor = null;
            var hit = !editing && target.CoveringRetainedWindow == IntPtr.Zero ? RefreshCachedItem(target,cached) : null;
            if (hit == null) hit = FindItem(target,out issue,out inlineEditor);
            if (hit == null) return null;
            if (editing && (focus == null || inlineEditor == null || !Automation.Compare(focus,inlineEditor)))
            { issue = SelectionIssue.Editing; return null; }
            if (!editing) inlineEditor = null;
            var pt = new System.Windows.Point(target.Point.X,target.Point.Y);
            var row = hit.Cached;
            if (row.IsOffscreen || !row.BoundingRectangle.Contains(pt))
            { issue = SelectionIssue.ProviderPending; return null; }
            var browser = LocateBrowser(target);
            if (browser == null) { ResetCache(); issue = SelectionIssue.ViewPending; return null; }

            string rowName = row.Name;
            string label = rowName;
            object doc = null, items = null, selected = null;
            try
            {
                doc = Get(browser,"Document");
                if (doc == null) { issue = SelectionIssue.ViewPending; return null; }
                int count = 0;
                if (target.HoverPosition == null)
                {
                    items = Call(doc,"SelectedItems");
                    if (items == null) { issue = SelectionIssue.ViewPending; return null; }
                    count = Convert.ToInt32(Get(items,"Count"));
                    if (count > 1) { issue = SelectionIssue.Multiple; return null; }
                    selected = count == 1 ? Call(items,"Item",0) : null;
                }
                string selectedName = selected == null ? null : Get(selected,"Name") as string;
                string selectedId = selected == null ? null : Get(selected,"Path") as string;
                int index;
                bool numericIndex = Int32.TryParse(row.AutomationId,System.Globalization.NumberStyles.None,
                    System.Globalization.CultureInfo.InvariantCulture,out index) && index >= 0;
                var pointed = numericIndex ? ViewHitPath.FromViewIndex(browser,target,index,rowName) : null;
                if (pointed == null && !ExplorerNameMatches(rowName,selectedName,selectedId))
                {
                    label = NameColumn(hit) ?? rowName;
                    if (numericIndex && label != rowName) pointed = ViewHitPath.FromViewIndex(browser,target,index,label);
                }
                if (pointed == null && target.ExplorerSelectSent && IsSelected(hit) &&
                    inlineEditor == null &&
                    ConfirmedExplorerSelectionChange(target.ExplorerSelectionBeforeRequest,selectedId,label,selectedName))
                {
                    var match = ShellPreviewItem.FromFolderItem(selected);
                    if (match != null)
                    {
                        target.ExplorerItemSelected = true;
                        return BindWithImageAnchor(target, match, row.BoundingRectangle);
                    }
                }

                // ParseName is relative to this tab's folder. It does not walk a large
                // directory or guess a file type from its extension. An ambiguous
                // hidden-extension name falls through to selecting the exact UIA row.
                if (pointed == null) pointed = ParseExplorerItem(doc,label,target);
                if (target.CoveredSelectionFallback)
                {
                    var confirmed = ShellPreviewItem.FromFolderItem(selected);
                    if (confirmed == null || string.IsNullOrEmpty(selectedId) || !IsSelected(hit) ||
                        !ExplorerNameMatches(label, selectedName, selectedId) ||
                        (pointed != null && !MatchesIdentity(pointed, selectedId)))
                    { issue = SelectionIssue.SelectionPending; return null; }
                    target.ExplorerItemSelected = true;
                    return BindWithImageAnchor(target, confirmed, row.BoundingRectangle);
                }
                if (target.HoverPosition != null)
                {
                    if (pointed == null) { issue = SelectionIssue.ProviderPending; return null; }
                    return BindWithImageAnchor(target, pointed, row.BoundingRectangle);
                }
                if (inlineEditor != null)
                {
                    // Name clicks can leave Explorer's in-place rename editor
                    // active. Preview only the already-selected, independently
                    // identified row, and only if shifting focus cannot rename it.
                    var selectedItem = ShellPreviewItem.FromFolderItem(selected);
                    if (pointed == null || selectedItem == null || !MatchesIdentity(pointed,selectedId) ||
                        !CanPreviewUnchangedRename(ReadEditText(inlineEditor),selectedItem))
                    { issue = SelectionIssue.Editing; return null; }
                    target.UnchangedInlineRename = true;
                    target.ExplorerItemSelected = true;
                    return BindWithImageAnchor(target, selectedItem, row.BoundingRectangle);
                }
                if (pointed != null && MatchesIdentity(pointed,selectedId))
                {
                    target.ExplorerItemSelected = true;
                    return BindWithImageAnchor(target, pointed, row.BoundingRectangle);
                }

                // Only a recognized deep press may complete an ordinary selection.
                // SelectionItem.Select never invokes Open (including for EXEs).
                if (!target.ExplorerSelectSent && foreground && target.MaySelectExplorerItem != null &&
                    target.MaySelectExplorerItem() && SameSource(target))
                {
                    object pattern;
                    if (hit.TryGetCurrentPattern(SelectionItemPattern.Pattern,out pattern))
                    {
                        target.ExplorerSelectSent = true;
                        target.ExplorerSelectionBeforeRequest = selectedId;
                        if (!target.MaySelectExplorerItem() || Native.GetForegroundWindow()!=target.Foreground)
                        { issue = SelectionIssue.ViewPending; return null; }
                        try { ((SelectionItemPattern)pattern).Select(); }
                        catch (InvalidOperationException) { }
                        string newId = DesktopSelectedIdentity(browser,out count);
                        if (count > 1) { issue=SelectionIssue.Multiple; return null; }
                        if (pointed != null && count == 1 && MatchesIdentity(pointed,newId))
                        {
                            target.ExplorerItemSelected = true;
                            return BindWithImageAnchor(target, pointed, row.BoundingRectangle);
                        }
                    }
                }
                if (pointed != null)
                    return BindWithImageAnchor(target, pointed, row.BoundingRectangle);
                issue = SelectionIssue.SelectionPending;
                return null;
            }
            finally { Release(selected); Release(items); Release(doc); }
        }

        private static string BindWithImageAnchor(PreviewTarget target, ShellPreviewItem item, System.Windows.Rect bounds)
        {
            string file = ShellPreviewItem.Bind(target, item);
            if (target.HoverPosition != null) target.HoverBounds = bounds;
            SetImageAnchor(target, bounds);
            return file;
        }

        private static void SetImageAnchor(PreviewTarget target, System.Windows.Rect bounds)
        {
            target.ImageAnchor = PeekImageAnchor.FromHit(bounds, target.HitImageBounds, target.HitNameCellBounds, target.Hit);
        }

        internal static bool CanPreviewUnchangedRename(string editText, ShellPreviewItem item)
        {
            // Explorer edits the shown display name. Ordinal comparison also
            // protects intended case-only renames.
            return item != null && !item.NativeOnly && !string.IsNullOrEmpty(editText) &&
                string.Equals(editText,item.DisplayName,StringComparison.Ordinal);
        }

        private static string ReadEditText(AutomationElement editor)
        {
            object pattern;
            if (editor.TryGetCurrentPattern(ValuePattern.Pattern,out pattern))
                return ((ValuePattern)pattern).Current.Value;
            if (editor.TryGetCurrentPattern(TextPattern.Pattern,out pattern))
                return ((TextPattern)pattern).DocumentRange.GetText(32768);
            return null;
        }

        internal static bool ExplorerNameMatches(string name, string display, string identity)
        {
            if (string.IsNullOrEmpty(name)) return false;
            if (string.Equals(name,display,StringComparison.OrdinalIgnoreCase)) return true;
            return !string.IsNullOrEmpty(identity) &&
                string.Equals(name,Path.GetFileName(identity),StringComparison.OrdinalIgnoreCase);
        }

        internal static bool ConfirmedExplorerSelectionChange(string oldIdentity,string newIdentity,string hitName,string selectedName)
        {
            return !string.IsNullOrEmpty(newIdentity) && !string.Equals(oldIdentity,newIdentity,StringComparison.OrdinalIgnoreCase) &&
                ExplorerNameMatches(hitName,selectedName,newIdentity);
        }

        internal static string NameColumn(AutomationElement item)
        {
            var cell = item.FindFirst(TreeScope.Descendants,new PropertyCondition(
                AutomationElement.AutomationIdProperty,"System.ItemNameDisplay"));
            if (cell == null) return null;
            // The cell's Name can be the localized column caption ("名称").
            // Only use a value or displayed text from inside that named column.
            object valuePattern;
            if (cell.TryGetCurrentPattern(ValuePattern.Pattern,out valuePattern))
            {
                string value = ((ValuePattern)valuePattern).Current.Value;
                if (!string.IsNullOrWhiteSpace(value)) return value;
            }
            var text = cell.FindFirst(TreeScope.Descendants,new PropertyCondition(
                AutomationElement.ControlTypeProperty,ControlType.Text));
            return text == null ? null : text.Current.Name;
        }

        private static ShellPreviewItem ParseExplorerItem(object document,string name,PreviewTarget target)
        {
            if (string.IsNullOrWhiteSpace(name) || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
                name == "." || name == "..") return null;
            object folder = null, parsed = null, self = null;
            try
            {
                folder = Get(document,"Folder");
                parsed = Call(folder,"ParseName",name);
                if (parsed == null) return null;
                var item = ShellPreviewItem.FromFolderItem(parsed);
                if (item == null || !ExplorerNameMatches(name,item.DisplayName,item.NativeIdentity)) return null;
                // A search/library view may contain identically named items from
                // different directories. In such views use the actual selected row.
                if (item.NativeOnly) return null;
                self=Get(folder,"Self");
                string parent=Get(self,"Path") as string;
                string actualParent=Path.GetDirectoryName(item.FilePath);
                if (string.IsNullOrEmpty(parent) || string.IsNullOrEmpty(actualParent) ||
                    !string.Equals(parent.TrimEnd('\\','/'),actualParent.TrimEnd('\\','/'),StringComparison.OrdinalIgnoreCase)) return null;
                if (item.NeedsPrivatePreview(target)) return null;
                return item;
            }
            catch (COMException) { return null; }
            catch (TargetInvocationException e) { if (e.InnerException is COMException) return null; throw; }
            finally { Release(self); Release(parsed); Release(folder); }
        }

        // For the desktop, the physical hit remains meaningful while Explorer's
        // foreground and SelectedItems() may still refer to an earlier click.
        private static string ReadDesktopHit(PreviewTarget target, out SelectionIssue issue)
        {
            target.DesktopItemSelected = false;
            var hitItem = FindItem(target,out issue);
            if (hitItem == null) return null;
            var row = hitItem.Cached;
            string hitName = row.Name;
            if (string.IsNullOrEmpty(hitName) || row.IsOffscreen ||
                !row.BoundingRectangle.Contains(new System.Windows.Point(target.Point.X,target.Point.Y)))
            { issue = SelectionIssue.ProviderPending; return null; }
            if (Native.ClassName(target.Hit) != "SysListView32") { issue = SelectionIssue.Blank; return null; }
            var browser = LocateBrowser(target);
            if (browser == null) { ResetCache(); issue = SelectionIssue.ViewPending; return null; }
            if (target.HoverPosition != null)
            {
                var hovered = ViewHitPath.FromListItem(browser,target,hitName) ?? UniqueDesktopItem(browser,hitName,null);
                if (hovered == null) { issue = SelectionIssue.ProviderPending; return null; }
                return BindWithImageAnchor(target, hovered, row.BoundingRectangle);
            }
            // Reading the OLD selection is only an identity check. Never stat an
            // unrelated stale path (it may be on a sleeping network volume).
            int selectionCount;
            string selected = DesktopSelectedIdentity(browser,out selectionCount);
            if (selectionCount > 1) { issue = SelectionIssue.Multiple; return null; }
            ShellPreviewItem actual = ViewHitPath.FromListItem(browser,target,hitName) ?? UniqueDesktopItem(browser,hitName,null);
            if (actual == null) { issue = SelectionIssue.ItemChanged; return null; }
            target.DesktopItemSelected = selectionCount == 1 && IsSelected(hitItem) && MatchesIdentity(actual,selected);
            if (target.CoveredSelectionFallback && !target.DesktopItemSelected)
            { issue = SelectionIssue.SelectionPending; return null; }
            if (actual.NativeOnly && !target.DesktopItemSelected && !target.DesktopSelectSent && target.MaySelectDesktopItem != null &&
                target.MaySelectDesktopItem() && SameDesktopIdentity(actual,target.RequestedDesktopItem))
            {
                // Resolve the corresponding shell FolderItem on this STA.
                // Selecting an icon does not invoke its default verb.
                UniqueDesktopItem(browser,hitName,target);
            }
            issue = SelectionIssue.None;
            return BindWithImageAnchor(target, actual, row.BoundingRectangle);
        }

        private static string DesktopSelectedIdentity(object browser, out int count)
        {
            object doc=null, items=null, selected=null;
            count=0;
            try
            {
                doc=Get(browser,"Document"); items=Call(doc,"SelectedItems");
                if(items==null) return null;
                count=Convert.ToInt32(Get(items,"Count"));
                if(count!=1) return null;
                selected=Call(items,"Item",0);
                return selected==null ? null : Get(selected,"Path") as string;
            }
            finally { Release(selected); Release(items); Release(doc); }
        }
        internal static bool MatchesIdentity(ShellPreviewItem item, string identity)
        {
            return item!=null && !string.IsNullOrEmpty(identity) &&
                (string.Equals(item.FilePath,identity,StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(item.NativeIdentity,identity,StringComparison.OrdinalIgnoreCase));
        }
        internal static bool SameDesktopIdentity(ShellPreviewItem left, ShellPreviewItem right)
        {
            if (left==null || right==null || left.NativeOnly!=right.NativeOnly) return false;
            string a=left.FilePath ?? left.NativeIdentity, b=right.FilePath ?? right.NativeIdentity;
            return !string.IsNullOrEmpty(a) && string.Equals(a,b,StringComparison.OrdinalIgnoreCase);
        }

        // Some accessibility providers expose a child object rather than the
        // standard one-based list index. Resolve only a unique display name in
        // the actual shell desktop namespace (including public desktop items).
        private static ShellPreviewItem UniqueDesktopItem(object browser, string name, PreviewTarget select)
        {
            object doc=null, folder=null, items=null, match=null;
            try
            {
                doc=Get(browser,"Document"); folder=Get(doc,"Folder"); items=Call(folder,"Items");
                int count=Convert.ToInt32(Get(items,"Count"));
                for(int i=0;i<count;i++)
                {
                    object item=Call(items,"Item",i);
                    try
                    {
                        if(item==null || !string.Equals(Get(item,"Name") as string,name,StringComparison.OrdinalIgnoreCase)) continue;
                        if(select!=null && !SameDesktopIdentity(ShellPreviewItem.FromFolderItem(item),select.RequestedDesktopItem)) continue;
                        if(match!=null) return null;
                        match=item; item=null;
                    }
                    finally { Release(item); }
                }
                var resolved=ShellPreviewItem.FromFolderItem(match);
                if (select!=null && !select.DesktopSelectSent && SameDesktopIdentity(resolved,select.RequestedDesktopItem) &&
                    select.MaySelectDesktopItem() && SameSource(select))
                {
                    var current=Preview.Capture();
                    if (current!=null && current.Desktop && current.Hit==select.Hit && current.Point==select.Point &&
                        select.MaySelectDesktopItem())
                    {
                        select.DesktopSelectSent=true;
                        Call(doc,"SelectItem",match,1|4|16);
                    }
                }
                return resolved;
            }
            finally { Release(match); Release(items); Release(folder); Release(doc); }
        }

        private static object LocateBrowser(PreviewTarget target)
        {
            if (lastBrowser != null)
            {
                try { if (ContainsHit(lastBrowser,target)) return lastBrowser; }
                catch (COMException) { }
                Release(lastBrowser);
                lastBrowser = null;
            }
            if (shellWindows == null)
                shellWindows = Activator.CreateInstance(Type.GetTypeFromCLSID(new Guid("9BA05972-F6A8-11CF-A442-00A0C90A8F39")));
            var shell = (IShellWindows)shellWindows;
            if (target.Desktop)
            {
                object loc = 0, root = null, desktop; // CSIDL_DESKTOP, VT_EMPTY
                int hwnd;
                if (shell.FindWindowSW(ref loc,ref root,8,out hwnd,1,out desktop) != 0 || desktop == null) return null;
                try { if (ContainsHit(desktop,target)) { lastBrowser = desktop; desktop = null; } }
                finally { Release(desktop); }
                return lastBrowser;
            }
            int count;
            if (shell.Count(out count) != 0) return null;
            for (int i = 0; i < count; i++)
            {
                object browser;
                if (shell.Item(i,out browser) != 0 || browser == null) continue;
                try
                {
                    if (ContainsHit(browser,target)) { lastBrowser = browser; browser = null; return lastBrowser; }
                }
                catch (COMException) { /* A tab may have just closed. */ }
                finally { Release(browser); }
            }
            return null;
        }

        private static bool ContainsHit(object browser, PreviewTarget target)
        {
            var provider = browser as IServiceProviderNative;
            if (provider == null) return false;
            Guid service = new Guid("4C96BE40-915C-11CF-99D3-00AA004AE837"), iid = typeof(IShellBrowser).GUID;
            IShellBrowser sb;
            if (provider.QueryService(ref service,ref iid,out sb) != 0 || sb == null) return false;
            IShellView view = null;
            try
            {
                if (sb.QueryActiveShellView(out view) != 0 || view == null) return false;
                IntPtr hwnd;
                if (view.GetWindow(out hwnd) != 0 || !Native.IsWindowVisible(hwnd) ||
                    (target.ExplorerFromPointer && target.ShellView != IntPtr.Zero && target.ShellView != hwnd) ||
                    (hwnd != target.Hit && !Native.IsChild(hwnd,target.Hit))) return false;
                target.ShellView = hwnd;
                return true;
            }
            finally { Release(view); Release(sb); }
        }

        private static string ReadFile(object browser, PreviewTarget target)
        {
            SelectionIssue issue;
            return ReadSelectedItem(browser,target,out issue);
        }

        private static string ReadSelectedItem(object browser, PreviewTarget target, out SelectionIssue issue)
        {
            issue = SelectionIssue.None;
            if (browser == null) { issue = SelectionIssue.ViewPending; return null; }
            object document = null, items = null, item = null;
            try
            {
                document = Get(browser,"Document");
                if (document == null) { issue = SelectionIssue.ViewPending; return null; }
                items = Call(document,"SelectedItems");
                if (items == null) { issue = SelectionIssue.ViewPending; return null; }
                int count = Convert.ToInt32(Get(items,"Count"));
                if (count != 1) { issue = count == 0 ? SelectionIssue.SelectionPending : SelectionIssue.Multiple; return null; }
                item = Call(items,"Item",0);
                if (item == null) { issue = SelectionIssue.SelectionPending; return null; }
                var selected = ShellPreviewItem.FromFolderItem(item);
                if (selected == null) { issue = SelectionIssue.ProviderPending; return null; }
                return ShellPreviewItem.Bind(target,selected);
            }
            finally { Release(item); Release(items); Release(document); }
        }

        internal static bool TryGetItemKind(string path, out bool directory)
        {
            FileAttributes attributes;
            bool found = TryGetItemAttributes(path, out attributes);
            directory = found && (attributes & FileAttributes.Directory) != 0;
            return found;
        }

        internal static bool TryGetItemAttributes(string path, out FileAttributes attributes)
        {
            attributes = 0;
            if (string.IsNullOrEmpty(path)) return false;
            try
            {
                string root = Path.GetPathRoot(path);
                if (string.IsNullOrEmpty(root) || root.Length < 3) return false;
                attributes = File.GetAttributes(path);
                return true;
            }
            catch (IOException) { return false; }
            catch (UnauthorizedAccessException) { return false; }
            catch (ArgumentException) { return false; }
            catch (NotSupportedException) { return false; }
            catch (System.Security.SecurityException) { return false; }
        }

        internal static bool MayHaveAmbiguousName(string path, string displayName, bool directory)
        {
            if (string.IsNullOrEmpty(displayName)) return false;
            if (directory) path = path.TrimEnd(Path.DirectorySeparatorChar,Path.AltDirectorySeparatorChar);
            if (string.IsNullOrEmpty(Path.GetDirectoryName(path))) return false;
            return string.Equals(directory ? Path.GetFileName(path) : Path.GetFileNameWithoutExtension(path),
                displayName,StringComparison.OrdinalIgnoreCase);
        }

        internal static bool HasAmbiguousDisplayName(string path, string displayName, bool directory)
        {
            if (!MayHaveAmbiguousName(path,displayName,directory)) return false;
            if (directory) path = path.TrimEnd(Path.DirectorySeparatorChar,Path.AltDirectorySeparatorChar);
            string folder = Path.GetDirectoryName(path);
            try
            {
                // An extensionless item and a sibling with a different hidden
                // extension can both be labeled "report". Use a private preview
                // when a short display name cannot distinguish those files.
                if (string.IsNullOrEmpty(folder)) return true;
                string bare = Path.Combine(folder,displayName);
                if (!string.Equals(path, bare, StringComparison.OrdinalIgnoreCase) &&
                    (File.Exists(bare) || Directory.Exists(bare))) return true;
                foreach (string sibling in Directory.EnumerateFiles(folder, displayName + ".*"))
                {
                    if (!string.Equals(sibling, path, StringComparison.OrdinalIgnoreCase) &&
                        string.Equals(Path.GetFileNameWithoutExtension(sibling),displayName,StringComparison.OrdinalIgnoreCase))
                        return true;
                }
                return false;
            }
            catch (IOException) { return true; }
            catch (UnauthorizedAccessException) { return true; }
            catch (ArgumentException) { return true; }
        }
        private static object Get(object o,string member) { return o.GetType().InvokeMember(member,BindingFlags.GetProperty,null,o,null); }
        private static object Call(object o,string method,params object[] args) { return o.GetType().InvokeMember(method,BindingFlags.InvokeMethod,null,o,args); }
        private static void Release(object o) { if (o != null && Marshal.IsComObject(o)) Marshal.ReleaseComObject(o); }

        private static class ViewHitPath
        {
            // SysListView32's MSAA child IDs are one plus the native list index.
            // Resolve that index through this very IShellView, never through
            // filesystem enumeration order or the selection of another window.
            internal static ShellPreviewItem FromListItem(object browser, PreviewTarget target, string hitName)
            {
                IHitAccessible accessible=null;
                try
                {
                    object child; IntPtr list;
                    if (AccessibleObjectFromPoint(target.Point,out accessible,out child)!=0 || accessible==null ||
                        !(child is int) || (int)child<=0 || WindowFromAccessibleObject(accessible,out list)!=0 ||
                        list!=target.Hit) return null;
                    return FromViewIndex(browser,target,(int)child-1,hitName);
                } finally { Release(accessible); }
            }

            // Explorer's DirectUI ItemsView exposes a numeric AutomationId. Treat
            // it only as a candidate in this exact Shell view. Verify its native
            // display name before using the child PIDL to obtain the item identity.
            internal static ShellPreviewItem FromViewIndex(object browser, PreviewTarget target, int index, string hitName)
            {
                IntPtr relative=IntPtr.Zero;
                IShellBrowser shellBrowser=null;
                IShellView view=null;
                IShellFolder folder=null;
                IShellItem item=null;
                try
                {
                    var provider=browser as IServiceProviderNative;
                    Guid service=new Guid("4C96BE40-915C-11CF-99D3-00AA004AE837"), browserId=typeof(IShellBrowser).GUID;
                    if (provider==null || provider.QueryService(ref service,ref browserId,out shellBrowser)!=0 || shellBrowser==null ||
                        shellBrowser.QueryActiveShellView(out view)!=0 || view==null) return null;
                    IntPtr viewHandle;
                    if (view.GetWindow(out viewHandle)!=0 || viewHandle!=target.ShellView || !Native.IsWindowVisible(viewHandle) ||
                        (viewHandle!=target.Hit && !Native.IsChild(viewHandle,target.Hit))) return null;
                    var folderView=view as IFolderView;
                    Guid folderId=typeof(IShellFolder).GUID, itemId=typeof(IShellItem).GUID;
                    if (folderView==null || folderView.GetFolder(ref folderId,out folder)!=0 || folder==null ||
                        folderView.Item(index,out relative)!=0 || relative==IntPtr.Zero ||
                        SHCreateItemWithParent(IntPtr.Zero,folder,relative,ref itemId,out item)!=0 || item==null) return null;
                    string name=ReadName(item,0);
                    if (!string.Equals(name,hitName,StringComparison.OrdinalIgnoreCase)) return null;
                    string path = ReadName(item,0x80058000); // SIGDN_FILESYSPATH
                    bool? directory = null;
                    if (!String.IsNullOrEmpty(path))
                    {
                        const uint folderFlag = 0x20000000, streamFlag = 0x00400000;
                        uint attributes;
                        if (item.GetAttributes(folderFlag|streamFlag,out attributes)>=0)
                            directory=(attributes & folderFlag)!=0 && (attributes & streamFlag)==0;
                    }
                    return ShellPreviewItem.FromShellMetadata(name,path,ReadName(item,0x80028000),directory);
                }
                catch(COMException) { return null; }
                finally
                {
                    Release(item); if(relative!=IntPtr.Zero) Marshal.FreeCoTaskMem(relative);
                    Release(folder); Release(view); Release(shellBrowser);
                }
            }
            private static string ReadName(IShellItem item,uint kind)
            {
                IntPtr str=IntPtr.Zero;
                try { return item.GetDisplayName(kind,out str)==0 && str!=IntPtr.Zero ? Marshal.PtrToStringUni(str) : null; }
                finally { if(str!=IntPtr.Zero) Marshal.FreeCoTaskMem(str); }
            }
            [ComImport,Guid("618736E0-3C3D-11CF-810C-00AA00389B71"),InterfaceType(ComInterfaceType.InterfaceIsDual)]
            private interface IHitAccessible {}
            [ComImport,Guid("000214E6-0000-0000-C000-000000000046"),InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
            private interface IShellFolder {}
            [ComImport,Guid("CDE725B0-CCC9-4519-917E-325D72FAB4CE"),InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
            private interface IFolderView
            {
                void GetCurrentViewMode(); void SetCurrentViewMode();
                [PreserveSig] int GetFolder(ref Guid iid,[MarshalAs(UnmanagedType.Interface)] out IShellFolder folder);
                [PreserveSig] int Item(int index,out IntPtr pidl);
            }
            [ComImport,Guid("43826D1E-E718-42EE-BC55-A1E261C37BFE"),InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
            private interface IShellItem
            {
                void BindToHandler(); void GetParent();
                [PreserveSig] int GetDisplayName(uint kind,out IntPtr name);
                [PreserveSig] int GetAttributes(uint mask,out uint attributes);
            }
            [DllImport("oleacc.dll")]
            private static extern int AccessibleObjectFromPoint(Point pt,[MarshalAs(UnmanagedType.Interface)] out IHitAccessible a,[MarshalAs(UnmanagedType.Struct)] out object child);
            [DllImport("oleacc.dll")]
            private static extern int WindowFromAccessibleObject([MarshalAs(UnmanagedType.Interface)] IHitAccessible a,out IntPtr hwnd);
            [DllImport("shell32.dll")]
            private static extern int SHCreateItemWithParent(IntPtr parentPidl, [MarshalAs(UnmanagedType.Interface)] IShellFolder folder,
                IntPtr child,ref Guid iid,[MarshalAs(UnmanagedType.Interface)] out IShellItem item);
        }

        [ComImport,Guid("85CB6900-4D95-11CF-960C-0080C7F4EE85"),InterfaceType(ComInterfaceType.InterfaceIsDual)]
        private interface IShellWindows
        {
            [PreserveSig] int Count(out int n);
            [PreserveSig] int Item([MarshalAs(UnmanagedType.Struct)] object index,[MarshalAs(UnmanagedType.IDispatch)] out object browser);
            void NewEnum(); void Register(); void RegisterPending(); void Revoke(); void OnNavigate(); void OnActivated();
            [PreserveSig] int FindWindowSW([In,MarshalAs(UnmanagedType.Struct)] ref object location,[In,MarshalAs(UnmanagedType.Struct)] ref object root,
                int windowClass,out int hwnd,int flags,[MarshalAs(UnmanagedType.IDispatch)] out object browser);
        }

        [ComImport,Guid("6D5140C1-7436-11CE-8034-00AA006009FA"),InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IServiceProviderNative { [PreserveSig] int QueryService(ref Guid service, ref Guid iid, [MarshalAs(UnmanagedType.Interface)] out IShellBrowser browser); }

        // Explorer's out-of-process IShellView proxy supports its own IID. Some
        // shell views do not offer QueryInterface(IOleWindow) despite inheriting it.
        [ComImport,Guid("000214E3-0000-0000-C000-000000000046"),InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IShellView { [PreserveSig] int GetWindow(out IntPtr hwnd); }

        [ComImport,Guid("000214E2-0000-0000-C000-000000000046"),InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IShellBrowser
        {
            void GetWindow(); void ContextSensitiveHelp(); void InsertMenusSB(); void SetMenuSB(); void RemoveMenusSB();
            void SetStatusTextSB(); void EnableModelessSB(); void TranslateAcceleratorSB(); void BrowseObject();
            void GetViewStateStream(); void GetControlWindow(); void SendControlMsg();
            [PreserveSig] int QueryActiveShellView([MarshalAs(UnmanagedType.Interface)] out IShellView view);
        }
    }

    internal static class Native
    {
        [StructLayout(LayoutKind.Sequential)]
        private struct GuiThreadInfo
        {
            internal uint Size, Flags;
            internal IntPtr Active, Focus, Capture, Menu, MoveSize, Caret;
            internal Rect CaretBounds;
        }

        [DllImport("user32.dll")] private static extern bool GetGUIThreadInfo(uint thread,ref GuiThreadInfo info);

        internal static bool HasTextInputFocus(IntPtr root, IntPtr within = default(IntPtr))
        {
            // Match Peek's native focus/caret gate. Explorer's logical UIA
            // editor does not always correspond to a focused Win32 Edit.
            var info = new GuiThreadInfo { Size=(uint)Marshal.SizeOf(typeof(GuiThreadInfo)) };
            if (!GetGUIThreadInfo(0,ref info) || info.Active!=root || info.Focus==IntPtr.Zero)
                return false;
            if (within != IntPtr.Zero && info.Focus != within && !IsChild(within, info.Focus)) return false;
            return IsTextFocusClass(ClassName(info.Focus),(info.Flags & 1)!=0);
        }

        internal static bool IsTextFocusClass(string cls,bool caretBlinking)
        {
            return caretBlinking || (!string.IsNullOrEmpty(cls) &&
                (cls.IndexOf("Edit",StringComparison.OrdinalIgnoreCase)>=0 ||
                 cls.IndexOf("Input",StringComparison.OrdinalIgnoreCase)>=0));
        }
        [StructLayout(LayoutKind.Sequential)] internal struct Rect { internal int Left,Top,Right,Bottom; }
        internal delegate void WinEvent(IntPtr hook,uint evt,IntPtr hwnd,int obj,int child,uint tid,uint time);
        [DllImport("user32.dll")] internal static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll")] internal static extern bool SetForegroundWindow(IntPtr window);
        [DllImport("user32.dll")] internal static extern bool GetPhysicalCursorPos(out Point point);
        [DllImport("user32.dll")] internal static extern IntPtr WindowFromPhysicalPoint(Point point);
        [DllImport("user32.dll")] internal static extern IntPtr GetAncestor(IntPtr hwnd,uint flags);
        [DllImport("user32.dll")] private static extern IntPtr GetWindow(IntPtr hwnd,uint command);
        [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr hwnd);
        [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")] private static extern IntPtr GetWindowLongPtr(IntPtr hwnd,int index);
        [DllImport("user32.dll")] private static extern bool ScreenToClient(IntPtr hwnd,ref Point point);
        [DllImport("user32.dll")] private static extern IntPtr ChildWindowFromPointEx(IntPtr hwnd,Point point,uint flags);
        private delegate bool ChildWindowVisitor(IntPtr window, IntPtr state);
        [DllImport("user32.dll")] private static extern bool EnumChildWindows(IntPtr parent,ChildWindowVisitor callback,IntPtr state);
        [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(IntPtr hwnd,int attribute,out int value,int size);

        internal static IntPtr TopLevelBelowAt(IntPtr covering, Point point)
        {
            const int extendedStyle = -20;
            const long transparentLayered = 0x00080020;
            IntPtr window = GetWindow(covering, 2); // GW_HWNDNEXT
            for (int i = 0; window != IntPtr.Zero && i < 256; i++, window = GetWindow(window, 2))
            {
                if (!IsWindowVisible(window) || IsIconic(window) ||
                    (GetWindowLongPtr(window, extendedStyle).ToInt64() & transparentLayered) == transparentLayered) continue;
                Rect rect;
                if (!GetWindowRect(window, out rect) || point.X < rect.Left || point.X >= rect.Right ||
                    point.Y < rect.Top || point.Y >= rect.Bottom) continue;
                int cloaked;
                if (DwmGetWindowAttribute(window, 14, out cloaked, sizeof(int)) == 0 && cloaked != 0) continue;
                // Never search behind another visible application's window.
                return window;
            }
            return IntPtr.Zero;
        }

        internal static IntPtr DescendantAt(IntPtr root, Point screenPoint)
        {
            IntPtr child = root;
            for (int depth = 0; child != IntPtr.Zero && depth < 16; depth++)
            {
                Point local = screenPoint;
                if (!ScreenToClient(child, ref local)) break;
                IntPtr next = ChildWindowFromPointEx(child, local, 7); // Skip invisible, disabled and transparent children.
                if (next == IntPtr.Zero || next == child) break;
                child = next;
            }
            return child;
        }

        internal static IntPtr VisibleExplorerViewAt(IntPtr root, Point point)
        {
            return SingleVisibleChild(root, "SHELLDLL_DefView", point);
        }

        internal static IntPtr SingleVisibleChild(IntPtr root, string type, Point? point)
        {
            IntPtr match = IntPtr.Zero;
            EnumChildWindows(root, delegate(IntPtr child, IntPtr state) {
                if (!IsWindowVisible(child) || ClassName(child) != type) return true;
                Rect bounds;
                if (point.HasValue && (!GetWindowRect(child, out bounds) ||
                    point.Value.X < bounds.Left || point.Value.X >= bounds.Right ||
                    point.Value.Y < bounds.Top || point.Value.Y >= bounds.Bottom)) return true;
                if (match == IntPtr.Zero) { match = child; return true; }
                match = IntPtr.Zero;
                return false;
            }, IntPtr.Zero);
            return match;
        }
        [DllImport("user32.dll")] internal static extern short GetAsyncKeyState(int key);
        [DllImport("user32.dll")] internal static extern bool IsChild(IntPtr parent,IntPtr child);
        [DllImport("user32.dll")] internal static extern bool IsWindowVisible(IntPtr hwnd);
        [DllImport("user32.dll")] internal static extern bool GetWindowRect(IntPtr hwnd,out Rect rect);
        [DllImport("user32.dll", SetLastError = true)] internal static extern bool SetWindowPos(IntPtr hwnd,IntPtr after,int x,int y,int w,int h,uint flags);
        [DllImport("user32.dll")] internal static extern IntPtr SetWinEventHook(uint min,uint max,IntPtr module,WinEvent callback,uint pid,uint thread,uint flags);
        [DllImport("user32.dll")] internal static extern bool UnhookWinEvent(IntPtr hook);
        [DllImport("user32.dll")] internal static extern bool PostMessage(IntPtr hwnd,uint msg,IntPtr w,IntPtr l);
        [DllImport("user32.dll")] internal static extern uint GetWindowThreadProcessId(IntPtr hwnd,out uint pid);
        [DllImport("user32.dll",CharSet=CharSet.Unicode)] private static extern int GetClassName(IntPtr hwnd,StringBuilder text,int capacity);
        internal static bool OwnedBy(IntPtr hwnd,int processId) { uint pid; return GetWindowThreadProcessId(hwnd,out pid) != 0 && pid == processId; }
        internal static string ClassName(IntPtr hwnd) { var s = new StringBuilder(96); GetClassName(hwnd,s,s.Capacity); return s.ToString(); }
    }
}
