using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Automation;

namespace TrackpadForceClick
{
    internal enum SelectionIssue
    {
        None, ProviderPending, ViewPending, SelectionPending, ItemChanged,
        SearchAccessDenied, SearchPathUnavailable, SearchRowChanged, Editing, Blank, Multiple, NotFileSystem, Missing, CoveredItemPending, AmbiguousPickerItem, PickerLocationUnresolved,
        PickerSearchUnresolved, PickerSearchBudgetExceeded, NetworkUnavailable, NetworkTimeout, NetworkUnreadable, NetworkBusy
    }

    internal static class SelectionWakeRetry
    {
        internal const int TimeoutMs = 2500;
        internal static int Remaining(long used)
        {
            return used >= TimeoutMs ? 0 : TimeoutMs - (int)Math.Max(0, used);
        }
        private static readonly int[] waits = { 18, 28, 42, 65, 90, 105 };

        internal static int Delay(SelectionIssue issue, int attempts, long elapsedMs)
        {
            // A picker breadcrumb or the selected result status can lag a new row.
            bool waitingForCaption = (issue == SelectionIssue.PickerLocationUnresolved || issue == SelectionIssue.SearchPathUnavailable)
                && attempts <= 2 && elapsedMs < 250;
            if (issue != SelectionIssue.ProviderPending && issue != SelectionIssue.ViewPending &&
                issue != SelectionIssue.SelectionPending && issue != SelectionIssue.ItemChanged &&
                issue != SelectionIssue.CoveredItemPending && !waitingForCaption) return 0;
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
                case SelectionIssue.SearchAccessDenied: return "没有权限读取搜索窗口，请检查两个程序的运行权限是否一致";
                case SelectionIssue.SearchPathUnavailable: return "请显示名称和路径列，旧版可先选中一项并启用“状态栏显示选中内容”";
                case SelectionIssue.SearchRowChanged: return "搜索结果在定位时已变化，请重新预览";
                case SelectionIssue.Editing: return "正在编辑文本";
                case SelectionIssue.Blank: return "指针位于空白处或文件列表之外";
                case SelectionIssue.CoveredItemPending: return "尚未确认旧预览窗下的文件项";
                case SelectionIssue.Multiple: return "当前选中了多个项目";
                case SelectionIssue.NotFileSystem: return "当前选项不是文件系统项目";
                case SelectionIssue.PickerLocationUnresolved: return "无法确认选择器当前位置的文件路径";
                case SelectionIssue.PickerSearchUnresolved: return "无法核实搜索结果路径，请在“详细信息”中显示“文件夹”列";
                case SelectionIssue.PickerSearchBudgetExceeded: return "搜索范围较大，无法在本次预览内核实这条路径";
                case SelectionIssue.NetworkUnavailable: return "网络位置当前不可用";
                case SelectionIssue.NetworkTimeout: return "网络文件读取超时";
                case SelectionIssue.NetworkUnreadable: return "无法读取网络文件";
                case SelectionIssue.NetworkBusy: return "网络预览仍在等待先前的读取";
                case SelectionIssue.Missing: return "文件或文件夹当前不可访问";
                case SelectionIssue.AmbiguousPickerItem: return "无法区分同名项，请在“详细信息”中显示“文件夹”列";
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
        internal bool KeyboardSelection { get; set; }
        internal SearchSource Search;
        internal int SearchPid;
        internal string SearchPath, SearchImage;
        internal System.Windows.Rect SearchBounds = System.Windows.Rect.Empty;
        internal System.Windows.Rect PickerRowBounds = System.Windows.Rect.Empty;
        internal string PickerPreparedLocation;
        internal IntPtr HoverListRetainedWindow { get; set; }
        internal bool DesktopFromPointer, DesktopItemSelected;
        internal bool ExplorerFromPointer, ExplorerItemSelected, ExplorerSelectSent;
        internal bool UnchangedInlineRename;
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

        internal PreviewTarget Snapshot() { return (PreviewTarget)MemberwiseClone(); }
    }

    internal sealed class SelectionResult
    {
        internal readonly PreviewTarget Target;
        internal readonly string Path, Failure;
        internal readonly SelectionIssue Issue;

        internal SelectionResult(PreviewTarget target, string path, SelectionIssue issue, string failure)
        {
            Target = target;
            Path = path;
            Issue = issue;
            Failure = failure;
        }
    }

    // Shell and UI Automation queries share an STA. A slow shell extension must
    // never hold up physical button-up processing on the input thread.
    internal sealed class PreviewPreparation
    {
        internal delegate string SelectionReader(PreviewTarget target, AutomationElement cachedItem, out SelectionIssue issue);
        private static readonly SelectionWorker shellWorker = new SelectionWorker("TrackpadForceClick.Selection");
        private static readonly SelectionWorker searchWorker = new SelectionWorker("TrackpadForceClick.SearchSelection");
        private static readonly SelectionWorker pickerWorker = new SelectionWorker("TrackpadForceClick.PickerSelection");
        private readonly SelectionWorker worker;
        private readonly PreviewTarget start;
        private readonly SelectionReader readSelection;
        internal readonly Func<PreviewTarget,bool> SameSource;
        private System.Threading.Timer delay;
        private volatile bool canceled, resolving;
        private readonly CancellationTokenSource lifetime = new CancellationTokenSource();
        [ThreadStatic] private static CancellationToken current;
        internal static CancellationToken ActiveToken { get { return current; } }
        private AutomationElement item;
        private PreviewTarget prefetchedTarget;
        private Thread prefetchedOn;

        internal PreviewPreparation(PreviewTarget target, bool prefetch)
            : this(target,prefetch,ShellSelection.Read,ShellSelection.SameSource) { }

        internal PreviewPreparation(PreviewTarget target, bool prefetch, SelectionReader reader, Func<PreviewTarget,bool> sameSource)
        {
            start = target == null ? null : target.Snapshot();
            worker = target != null && target.Search != SearchSource.None ? searchWorker :
                target != null && target.CommonPicker ? pickerWorker : shellWorker;
            readSelection = reader;
            SameSource = sameSource;
            if (prefetch)
            {
                delay = new System.Threading.Timer(delegate {
                    if (!canceled && !resolving) worker.Enqueue(delegate {
                        if (canceled || resolving) return;
                        prefetchedTarget = start.Snapshot();
                        if (start.Search != SearchSource.None)
                        {
                            SelectionIssue ignored;
                            SearchResultSelection.Read(prefetchedTarget, out ignored);
                        }
                        else item = ShellSelection.Preload(prefetchedTarget);
                        prefetchedOn = Thread.CurrentThread;
                    }, false);
                }, null, start.CommonPicker || start.Search != SearchSource.None ? 0 : 45, Timeout.Infinite);
            }
        }

        internal static void WarmPicker(PreviewTarget target)
        {
            pickerWorker.Enqueue(delegate {
                if (Native.GetForegroundWindow() == target.Foreground)
                    CommonPickerSelection.WarmLocation(target);
            }, false);
        }

        // A slow picker folder lookup must not stall desktop or Explorer previews.
        private sealed class SelectionWorker
        {
            private readonly object gate = new object();
            private readonly AutoResetEvent wake = new AutoResetEvent(false);
            private readonly string name;
            private Thread thread;
            private int retired;
            private long started;
            private Action pendingWarm, pendingRead;

            internal SelectionWorker(string name) { this.name = name; }

            internal void Enqueue(Action action, bool deep)
            {
                lock (gate)
                {
                    // Keep a hard ceiling even if a provider never returns.
                    bool replace = deep && retired < 2 && started != 0 &&
                        (Stopwatch.GetTimestamp() - started) * 1000 / Stopwatch.Frequency >= SelectionWakeRetry.TimeoutMs;
                    if (thread == null || replace)
                    {
                        if (replace) retired++;
                        started = 0;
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
                Thread self = Thread.CurrentThread;
                while (true)
                {
                    Action action;
                    lock (gate)
                    {
                        if (thread != self) { retired--; break; }
                        action = pendingRead ?? pendingWarm;
                        if (pendingRead != null) pendingRead = null; else pendingWarm = null;
                        started = action == null ? 0 : Stopwatch.GetTimestamp();
                    }
                    if (action == null) { wake.WaitOne(); continue; }
                    try { action(); } catch (Exception e) { Debug.WriteLine(e); }
                }
                CommonPickerSelection.ResetCache();
                ShellSelection.ResetCache();
            }
        }

        internal void Resolve(PreviewTarget target, Action<SelectionResult> done)
        {
            PreviewTarget snapshot = target.Snapshot();
            resolving = true;
            StopDelay();
            worker.Enqueue(delegate {
                if (canceled) return;
                string path = null, failure = null;
                SelectionIssue issue = SelectionIssue.None;
                try
                {
                    bool same = snapshot.Foreground == start.Foreground && snapshot.Point == start.Point &&
                                (snapshot.CommonPicker ? snapshot.ShellView == start.ShellView : snapshot.Hit == start.Hit);
                    if (snapshot.Search != SearchSource.None && snapshot.SearchPath == null && start.Search == snapshot.Search &&
                        start.SearchPid == snapshot.SearchPid && snapshot.ShellView == start.ShellView &&
                        string.Equals(start.SearchImage, snapshot.SearchImage, StringComparison.OrdinalIgnoreCase) &&
                        prefetchedOn == Thread.CurrentThread && prefetchedTarget != null)
                        snapshot.SearchPath = prefetchedTarget.SearchPath;
                    bool usePrefetched = same && prefetchedOn == Thread.CurrentThread && item != null;
                    snapshot.PickerPreparedLocation = usePrefetched ? prefetchedTarget.PickerPreparedLocation : null;
                    if (usePrefetched)
                    {
                        snapshot.HitImageBounds = prefetchedTarget.HitImageBounds;
                        snapshot.HitNameCellBounds = prefetchedTarget.HitNameCellBounds;
                    }
                    var previous = current;
                    current = lifetime.Token;
                    try
                    {
                        current.ThrowIfCancellationRequested();
                        path = readSelection(snapshot, usePrefetched ? item : null, out issue);
                    }
                    finally { current = previous; }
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
                if (!canceled) done(new SelectionResult(snapshot, path, issue, failure));
            }, true);
        }

        private void StopDelay()
        {
            var timer = Interlocked.Exchange(ref delay,null);
            if (timer != null) timer.Dispose();
        }

        internal void Cancel() { canceled = true; StopDelay(); lifetime.Cancel(); }
    }
}
