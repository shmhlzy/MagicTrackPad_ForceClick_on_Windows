using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32.SafeHandles;

namespace TrackpadForceClick
{
    internal enum WarmResult { Started, Busy, Unavailable, Retiring }
    internal enum PeekAppearance { Hidden, VisibleTarget, VisibleWithoutFocus, DifferentTitle, Exited, Unverified }

    // Observations on the WinForms thread. A successful SetEvent / Process.Start
    // does not imply that Peek actually presented the requested item.
    internal sealed class PreviewPresentation
    {
        private readonly string route;
        private readonly long dispatch;
        private long first = -1, since = -1, visibleTime;
        private bool sawDifferent, disappeared, hadFocus, observedFocusLoss;
        private PeekAppearance last = PeekAppearance.Hidden;
        internal PreviewPresentation(bool resident, long start) : this(resident ? "常驻 Peek" : "独立 Peek", start) { }
        internal PreviewPresentation(string route, long start) { this.route = route; dispatch = start; }
        internal bool Record(PeekAppearance next, long now)
        {
            if (next == last) return false;
            bool before = since >= 0;
            bool stillVisible = next == PeekAppearance.VisibleTarget || next == PeekAppearance.VisibleWithoutFocus;
            if (before && !stillVisible) { visibleTime += Math.Max(0,now-since); since = -1; }
            if (next == PeekAppearance.VisibleTarget) hadFocus = true;
            if (last == PeekAppearance.VisibleTarget && next == PeekAppearance.VisibleWithoutFocus) observedFocusLoss = true;
            last = next;
            if (stillVisible)
            {
                if (first < 0) first = now;
                if (since < 0) since = now;
                return true;
            }
            if (next == PeekAppearance.DifferentTitle) sawDifferent = true;
            bool firstDisappearance = first >= 0 && !disappeared && next != PeekAppearance.Unverified;
            if (firstDisappearance) disappeared = true;
            return before || firstDisappearance || next == PeekAppearance.Exited;
        }
        internal string Describe(long now)
        {
            if (since >= 0) return String.Format("{0}目标窗口可见（{1}），派发后 {2} ms 首次确认，已观察约 {3} ms。",
                route,last == PeekAppearance.VisibleTarget ? "位于前台" : "当前不在前台",first-dispatch,visibleTime+Math.Max(0,now-since));
            string focus = observedFocusLoss ? "曾观察到焦点移出预览窗口。" : hadFocus ? "" : "未观察到该预览取得前台。";
            if (last == PeekAppearance.Exited)
                return first >= 0 ? String.Format("{0}进程已退出，此前目标窗口可见约 {1} ms。{2}",route,visibleTime,focus)
                    : route+"进程已退出，未确认目标窗口显示。";
            if (first >= 0 && disappeared)
                return String.Format("{0}目标窗口已隐藏或切换，曾观察到约 {1} ms。{2}",route,visibleTime,focus);
            if (first >= 0) return route+"曾显示目标，当前窗口状态尚未确认。";
            return "已发出"+route+"请求，尚未确认目标窗口可见"+(sawDifferent ? "（观察到的标题未匹配）。" : "。");
        }
    }

    // Calls are confined to the WinForms thread. This event is the one set by the
    // PowerToys Peek keyboard module; its receiver resolves the foreground selection.
    internal sealed class WarmPeek
    {
        private const string ShowEvent = @"Local\ShowPeekEvent";
        private const string WindowClass = "WinUIDesktopWin32WindowClass";
        private const uint Show = 0x8002, Hide = 0x8003, NameChanged = 0x800c;
        private const int ShowTimeoutMs = 5000;
        private const int IdleProbeAfterMs = 15000;
        private static readonly Stopwatch uptime = Stopwatch.StartNew();
        private static int lastSignalPid;
        private static long lastSignalAt;
        private static IntPtr lastPreviewWindow;
        private static int lastPreviewPid;
        private static WarmPeek active;
        private static readonly object cacheLock = new object();
        private static SafeWaitHandle cachedProcess;
        private static int cachedPid, preparing;
        private static string cachedImage;
        private readonly string fileName, displayName;
        private readonly SafeWaitHandle process;
        private readonly Stopwatch age = Stopwatch.StartNew();
        private readonly System.Windows.Forms.Timer timer;
        private readonly Native.WinEvent onWindow;
        private IntPtr hook, nameHook;
        private bool released, closeRequested, finished, keptAfterRelease;
        private Action<string> notShown;
        private Action<PeekAppearance> observeAppearance;
        internal int ProcessId { get; private set; }
        internal IntPtr WindowHandle { get; private set; }
        internal bool Finished { get { return finished; } }

        private WarmPeek(string path, string shellName, int pid, SafeWaitHandle liveProcess)
        {
            string leaf = String.IsNullOrEmpty(path) ? null : Path.GetFileName(path.TrimEnd(Path.DirectorySeparatorChar,Path.AltDirectorySeparatorChar));
            fileName = string.IsNullOrEmpty(leaf) ? path : leaf;
            displayName = shellName;
            ProcessId = pid;
            process = liveProcess;
            timer = new System.Windows.Forms.Timer { Interval = 15 };
            timer.Tick += delegate { Observe(); };
            onWindow = OnWindow;
        }

        // The caller has validated a single selected filesystem item at target.
        internal static WarmResult TryOpen(PreviewTarget target, string expectedPath, string peekExe, out WarmPeek session)
        {
            string reason;
            return TryOpen(target,expectedPath,peekExe,out session,out reason);
        }

        internal static WarmResult TryOpen(PreviewTarget target, string expectedPath, string peekExe, out WarmPeek session,
            out string reason, bool waitForPrevious = false, Action<IntPtr,int> prepareHidden = null)
        {
            session = null;
            reason = null;
            if (!StandalonePreview.CanUsePeek || target == null || string.IsNullOrEmpty(peekExe) ||
                (string.IsNullOrEmpty(expectedPath) && (target.ResolvedItem == null || !target.ResolvedItem.NativeOnly)))
                return WarmResult.Unavailable;
            // Peek's hotkey deliberately rejects focused editors. An unchanged
            // name has been validated by the shell reader and has an exact path.
            if (target.ExplorerFromPointer && Native.HasTextInputFocus(target.Foreground))
            {
                reason = target.UnchangedInlineRename ? "已确认仍为原文件名，使用确切路径打开预览" :
                    "Peek 的原生快捷键会跳过当前焦点，使用已确认的项目路径";
                return WarmResult.Unavailable;
            }
            if (active != null) active.Observe();
            if (active != null)
            {
                IntPtr visible = active.VisibleMain();
                return PriorRequest(active.released, visible != IntPtr.Zero,
                    active.closeRequested && visible == active.WindowHandle, out reason, waitForPrevious);
            }
            int pid;
            SafeWaitHandle live = FindResident(peekExe, out pid);
            if (live == null) return WarmResult.Unavailable;
            var candidate = new WarmPeek(expectedPath, target.SelectedDisplayName, pid, live);
            try
            {
                // Ignore hidden WinUI infrastructure and never toggle an already
                // visible resident preview (including a minimized one).
                IntPtr previousHidden;
                IntPtr existing = candidate.FindMainWindows(out previousHidden);
                if (existing != IntPtr.Zero) return ExistingWindow(existing,out reason);
                IntPtr dispatchForeground = target.Foreground;
                if (target.DesktopFromPointer)
                {
                    var actual = Preview.Capture();
                    if (!Preview.CanShareDesktop(target,actual))
                    {
                        reason = "已确认指针下的桌面项目，按实际路径预览";
                        return WarmResult.Unavailable;
                    }
                    dispatchForeground = actual.Foreground;
                }
                if (target.ExplorerFromPointer)
                {
                    var actual = Preview.Capture();
                    if (!Preview.CanShareExplorer(target,actual))
                    {
                        reason = target.ExplorerItemSelected ? "项目已选中，资源管理器尚未取得前台" : "已定位指针下的项目，资源管理器尚未完成选中";
                        return WarmResult.Unavailable;
                    }
                    dispatchForeground = actual.Foreground;
                }
                if (target.AmbiguousDisplayName) return WarmResult.Unavailable;
                // A resident executable may still be alive with a suspended or hung GUI.
                // Probe the hidden message loop after idle *before* sending an event;
                // never send another toggle to test whether a posted request was handled.
                if (previousHidden != IntPtr.Zero && (pid != lastSignalPid || uptime.ElapsedMilliseconds - lastSignalAt >= IdleProbeAfterMs) &&
                    !Responsive(previousHidden))
                {
                    reason = "常驻 Peek 的窗口线程暂未响应";
                    return WarmResult.Unavailable;
                }
                using (var signal = OpenEvent(0x0002, false, ShowEvent)) // EVENT_MODIFY_STATE
                {
                    if (signal.IsInvalid) return WarmResult.Unavailable;
                    candidate.hook = Native.SetWinEventHook(Show, Hide, IntPtr.Zero, candidate.onWindow, (uint)pid, 0, 0);
                    existing = candidate.VisibleMain();
                    if (existing != IntPtr.Zero) return ExistingWindow(existing,out reason);
                    if (WaitForSingleObject(live,0) != 258)
                    {
                        reason = "常驻 Peek 已退出";
                        return WarmResult.Unavailable;
                    }
                    // Peek samples the foreground asynchronously. Recheck it as
                    // late as possible; never send a global toggle on a mismatch.
                    IntPtr now = Native.GetForegroundWindow();
                    if (now != dispatchForeground)
                    {
                        bool fromPointer = target.DesktopFromPointer || target.ExplorerFromPointer;
                        bool sameHit = fromPointer && ShellSelection.SameSource(target);
                        string cls = target.DesktopFromPointer ? Native.ClassName(now) : null;
                        return ChangedForeground(target,now,cls == "Progman" || cls == "WorkerW",sameHit,out reason);
                    }
                    if (prepareHidden != null)
                    {
                        IntPtr known = lastPreviewPid == pid && candidate.IsMain(lastPreviewWindow) &&
                            !Native.IsWindowVisible(lastPreviewWindow) ? lastPreviewWindow : previousHidden;
                        if (known != IntPtr.Zero) prepareHidden(known, pid);
                    }
                    existing = candidate.VisibleMain();
                    if (existing != IntPtr.Zero) return ExistingWindow(existing, out reason);
                    if (Native.GetForegroundWindow() != dispatchForeground)
                    {
                        reason = "预览前焦点已移出文件列表";
                        return WarmResult.Unavailable;
                    }
                    if (!SetEvent(signal)) return WarmResult.Unavailable;
                }
                lastSignalPid = pid; lastSignalAt = uptime.ElapsedMilliseconds;
                active = candidate;
                session = candidate;
                candidate.timer.Start();
                return WarmResult.Started;
            }
            catch (UnauthorizedAccessException) { return WarmResult.Unavailable; }
            catch (IOException) { return WarmResult.Unavailable; }
            finally { if (session == null) candidate.Finish(); }
        }

        internal static WarmResult ChangedForeground(PreviewTarget target, IntPtr current, bool currentDesktop,
            bool sameHit, out string reason)
        {
            // A physical click can leave Explorer with NULL foreground, even
            // after the selection was valid. The independently verified path
            // can still be opened privately while this press remains held.
            if (sameHit && (target.DesktopFromPointer || target.ExplorerFromPointer) &&
                (current == IntPtr.Zero || current == target.ForegroundAtDown ||
                 (target.DesktopFromPointer && currentDesktop)))
            {
                reason = "前台发生变化，已核对原来按住的项目";
                return WarmResult.Unavailable;
            }
            reason = "预览前焦点已移出文件列表";
            return WarmResult.Busy;
        }

        // A still-pending, already released request must retain its observer so it can
        // close its own late window. A new press can use a separate explicit-path preview.
        internal static WarmResult PriorRequest(bool released, bool hasVisibleWindow, bool closingOwn, out string reason,
            bool waitForPrevious = false)
        {
            if (released && (!hasVisibleWindow || closingOwn))
            {
                reason = "上一次常驻预览仍在收尾";
                return waitForPrevious ? WarmResult.Retiring : WarmResult.Unavailable;
            }
            reason = "正在显示或打开另一项预览";
            return WarmResult.Busy;
        }

        private static WarmResult ExistingWindow(IntPtr hwnd, out string reason)
        {
            // WS_VISIBLE can remain set on another virtual desktop. Leave such a preview
            // untouched and use a private window. A cloaked window still on this desktop
            // may be in the middle of opening; do not toggle it or launch a competing one.
            uint cloaked;
            if (DwmGetWindowAttribute(hwnd,14,out cloaked,sizeof(uint)) == 0 && cloaked != 0 && OnOtherDesktop(hwnd))
            {
                reason = "另一虚拟桌面已有常驻预览";
                return WarmResult.Unavailable;
            }
            Native.Rect bounds;
            if (!IsIconic(hwnd) && Native.GetWindowRect(hwnd,out bounds) &&
                bounds.Right > bounds.Left && bounds.Bottom > bounds.Top && !OnConnectedMonitor(bounds))
            {
                reason = "常驻预览位于当前显示器范围外";
                return WarmResult.Unavailable;
            }
            reason = "已保留现有的 Peek 窗口";
            return WarmResult.Busy;
        }

        internal static bool Responsive(IntPtr hwnd)
        {
            IntPtr ignored;
            return SendMessageTimeout(hwnd,0,IntPtr.Zero,IntPtr.Zero,0x0001 | 0x0002 | 0x0020,32,out ignored) != IntPtr.Zero;
        }

        internal static bool OnConnectedMonitor(Native.Rect bounds)
        {
            return MonitorFromRect(ref bounds,0) != IntPtr.Zero;
        }

        private static bool OnOtherDesktop(IntPtr hwnd)
        {
            object manager = null;
            try
            {
                manager = Activator.CreateInstance(Type.GetTypeFromCLSID(new Guid("AA509086-5CA9-4C25-8F95-589D3C07B48A")));
                bool here;
                return manager != null && ((IVirtualDesktopManager)manager).IsWindowOnCurrentVirtualDesktop(hwnd,out here) == 0 && !here;
            }
            catch (COMException) { return false; }
            catch (InvalidCastException) { return false; }
            finally { if (manager != null && Marshal.IsComObject(manager)) Marshal.ReleaseComObject(manager); }
        }

        [ComImport, Guid("A5CD92FF-29BE-454C-8D04-D82879FB3F1B"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IVirtualDesktopManager
        {
            [PreserveSig] int IsWindowOnCurrentVirtualDesktop(IntPtr hwnd,[MarshalAs(UnmanagedType.Bool)] out bool onDesktop);
        }

        internal Action OnFinished;

        internal void WatchPresentation(Action<string> notify, Action<PeekAppearance> appearance)
        { notShown = notify; observeAppearance = appearance; }

        private void Publish(PeekAppearance state)
        {
            if (!finished && !released && observeAppearance != null) observeAppearance(state);
        }

        // Do not treat a minimized or DWM-cloaked WinUI host as visible.
        internal static PeekAppearance InspectPresentation(IntPtr h,int pid,string leaf,string display)
        {
            if (h == IntPtr.Zero || !Native.OwnedBy(h,pid) || Native.ClassName(h) != WindowClass ||
                !Native.IsWindowVisible(h) || IsIconic(h)) return PeekAppearance.Hidden;
            uint cloaked;
            if (DwmGetWindowAttribute(h,14,out cloaked,sizeof(uint)) != 0) return PeekAppearance.Unverified;
            if (cloaked != 0) return PeekAppearance.Hidden;
            Native.Rect bounds;
            if (!Native.GetWindowRect(h,out bounds)) return PeekAppearance.Unverified;
            if (bounds.Right <= bounds.Left || bounds.Bottom <= bounds.Top || !OnConnectedMonitor(bounds))
                return PeekAppearance.Hidden;
            var title = new StringBuilder(1024);
            GetWindowText(h,title,title.Capacity);
            if (title.Length == 0) return PeekAppearance.Unverified;
            string caption = title.ToString();
            if (!TitleMatches(caption,leaf) && !TitleMatches(caption,display)) return PeekAppearance.DifferentTitle;
            return Native.OwnedBy(Native.GetForegroundWindow(),pid)
                ? PeekAppearance.VisibleTarget : PeekAppearance.VisibleWithoutFocus;
        }

        // Passive boundary sample; never toggles or closes a window.
        internal PeekAppearance? SamplePresentation()
        {
            if (finished) return null;
            if (WaitForSingleObject(process,0) != 258) return PeekAppearance.Exited;
            IntPtr h = WindowHandle != IntPtr.Zero ? WindowHandle : VisibleMain();
            return InspectPresentation(h,ProcessId,fileName,displayName);
        }

        private void FinishUnshown(string reason)
        {
            var notify = !released && WindowHandle == IntPtr.Zero ? notShown : null;
            Finish();
            if (notify != null) notify(reason);
        }

        internal bool KeepAfterRelease()
        {
            if (finished || released) return false;
            Observe();
            if (finished) return false;
            if (!keptAfterRelease)
                nameHook = Native.SetWinEventHook(NameChanged, NameChanged, IntPtr.Zero, onWindow, (uint)ProcessId, 0, 0);
            keptAfterRelease = true;
            if (WindowHandle != IntPtr.Zero) timer.Interval = 180;
            return true;
        }

        internal void Close()
        {
            if (finished) return;
            released = true;
            // A release can precede the window by a few frames. Keep observing the
            // outstanding request; a second SetEvent here could open another window.
            Observe();
        }

        private void OnWindow(IntPtr h, uint kind, IntPtr window, int obj, int child, uint tid, uint time)
        {
            if (finished || obj != 0 || child != 0 || window == IntPtr.Zero) return;
            if (kind == NameChanged && WindowHandle == window && !MatchesFile(window))
            {
                Publish(PeekAppearance.DifferentTitle);
                Finish();
                return;
            }
            if (kind == Hide && WindowHandle == window)
            {
                var current = InspectPresentation(window,ProcessId,fileName,displayName);
                // The resident reuses this HWND. If it was already shown again,
                // neither claim it disappeared now nor later close the new preview.
                Publish(current == PeekAppearance.VisibleTarget || current == PeekAppearance.VisibleWithoutFocus
                    ? PeekAppearance.Unverified : current);
                Finish();
                return;
            }
            if (kind == Show && IsMain(window) && Native.IsWindowVisible(window)) Observe(window);
        }

        private bool IsMain(IntPtr window)
        {
            return IsPeekWindow(window, ProcessId);
        }

        internal static bool IsPeekWindow(IntPtr window, int pid)
        {
            return window != IntPtr.Zero && pid > 0 && Native.OwnedBy(window, pid) && Native.ClassName(window) == WindowClass;
        }

        internal bool OwnsShownTarget(IntPtr window)
        {
            return !finished && IsMain(window) && Native.IsWindowVisible(window) && MatchesFile(window);
        }

        internal static bool OwnsShownTarget(IntPtr window, int pid, string leaf, string display)
        {
            return IsPeekWindow(window, pid) && Native.IsWindowVisible(window) && MatchesFile(window, leaf, display);
        }

        private IntPtr VisibleMain()
        {
            IntPtr hidden;
            return FindMainWindows(out hidden);
        }

        private IntPtr FindMainWindows(out IntPtr hidden)
        {
            return FindMainWindows(ProcessId, out hidden);
        }

        internal static IntPtr FindHiddenPeekWindow(int pid)
        {
            IntPtr hidden;
            return FindMainWindows(pid, out hidden) == IntPtr.Zero ? hidden : IntPtr.Zero;
        }

        private static IntPtr FindMainWindows(int pid, out IntPtr hidden)
        {
            IntPtr found = IntPtr.Zero;
            IntPtr invisible = IntPtr.Zero;
            int invisibleCount = 0;
            EnumWindows(delegate(IntPtr h, IntPtr ignored)
            {
                if (IsPeekWindow(h, pid))
                {
                    if (Native.IsWindowVisible(h)) { found = h; return false; }
                    invisibleCount++;
                    if (invisible == IntPtr.Zero) invisible = h;
                }
                return true;
            }, IntPtr.Zero);
            hidden = invisibleCount == 1 ? invisible : IntPtr.Zero;
            return found;
        }

        private void Observe() { Observe(IntPtr.Zero); }

        private void Observe(IntPtr shownWindow)
        {
            if (finished) return;
            if (WaitForSingleObject(process, 0) != 258) { Publish(PeekAppearance.Exited); FinishUnshown("常驻 Peek 进程已经退出"); return; }
            if (WindowHandle == IntPtr.Zero)
            {
                IntPtr h = shownWindow != IntPtr.Zero ? shownWindow : VisibleMain();
                if (h == IntPtr.Zero || !MatchesFile(h))
                {
                    Publish(InspectPresentation(h,ProcessId,fileName,displayName));
                    if (age.ElapsedMilliseconds > ShowTimeoutMs) FinishUnshown("已通知常驻 Peek，5 秒内未确认对应的预览窗口");
                    return;
                }
                WindowHandle = h;
                lastPreviewWindow = h;
                lastPreviewPid = ProcessId;
                timer.Interval = keptAfterRelease ? 180 : 45;
            }
            Publish(InspectPresentation(WindowHandle,ProcessId,fileName,displayName));
            if (!Native.IsWindowVisible(WindowHandle) || !IsMain(WindowHandle) || !MatchesFile(WindowHandle))
            { Finish(); return; }
            if (released && !closeRequested)
            {
                // Peek.UI's AppWindow_Closing cancels termination and runs Uninitialize.
                // _exitAfterClose is set only for a CLI file-path launch. This is why
                // we verify the runner mode, PID, HWND and displayed file before posting.
                closeRequested = true;
                Native.PostMessage(WindowHandle, 0x0010, IntPtr.Zero, IntPtr.Zero);
                age.Restart();
            }
            else if (closeRequested && age.ElapsedMilliseconds > 1000) Finish();
        }

        private bool MatchesFile(IntPtr h)
        {
            return MatchesFile(h, fileName, displayName);
        }

        private static bool MatchesFile(IntPtr h, string leaf, string display)
        {
            var title = new StringBuilder(1024);
            GetWindowText(h, title, title.Capacity);
            string value = title.ToString();
            return TitleMatches(value, leaf) || TitleMatches(value, display);
        }

        internal static bool TitleMatches(string title, string name)
        {
            if (string.IsNullOrEmpty(title) || string.IsNullOrEmpty(name)) return false;
            if (string.Equals(title, name, StringComparison.OrdinalIgnoreCase)) return true;
            foreach (string delimiter in new[] { " - ", " – ", " — " })
            {
                int last = title.LastIndexOf(delimiter, StringComparison.Ordinal);
                if (last < 0) continue;
                if (last == name.Length && title.StartsWith(name, StringComparison.OrdinalIgnoreCase)) return true;
                int first = title.IndexOf(delimiter, StringComparison.Ordinal);
                if (title.Length - first - delimiter.Length == name.Length &&
                    title.EndsWith(name, StringComparison.OrdinalIgnoreCase)) return true;
            }
            return false;
        }

        private void Finish()
        {
            if (finished) return;
            finished = true;
            if (active == this) active = null;
            timer.Stop(); timer.Dispose();
            if (hook != IntPtr.Zero) Native.UnhookWinEvent(hook);
            if (nameHook != IntPtr.Zero) Native.UnhookWinEvent(nameHook);
            process.Dispose();
            var callback = OnFinished;
            OnFinished = null;
            if (callback != null) callback();
        }

        private static SafeWaitHandle FindResident(string exe, out int pid)
        {
            lock (cacheLock)
            {
                if (cachedProcess != null)
                {
                    if (string.Equals(exe, cachedImage, StringComparison.OrdinalIgnoreCase) &&
                        WaitForSingleObject(cachedProcess, 0) == 258)
                    {
                        var copy = Duplicate(cachedProcess);
                        if (copy != null) { pid = cachedPid; return copy; }
                    }
                    cachedProcess.Dispose();
                    cachedProcess = null;
                }
            }
            SafeWaitHandle result = ScanResident(exe, out pid);
            if (result != null)
            {
                lock (cacheLock)
                {
                    if (cachedProcess != null) cachedProcess.Dispose();
                    cachedProcess = Duplicate(result);
                    cachedImage = exe;
                    cachedPid = pid;
                }
            }
            return result;
        }

        internal static void Prepare(string peekExe)
        {
            if (string.IsNullOrEmpty(peekExe) || Interlocked.Exchange(ref preparing, 1) != 0) return;
            ThreadPool.QueueUserWorkItem(delegate
            {
                try
                {
                    int pid;
                    using (var copy = FindResident(peekExe, out pid)) { }
                }
                finally { Interlocked.Exchange(ref preparing, 0); }
            });
        }

        private static SafeWaitHandle Duplicate(SafeWaitHandle process)
        {
            SafeWaitHandle result;
            IntPtr self = GetCurrentProcess();
            return DuplicateHandle(self, process, self, out result, 0, false, 2) ? result : null;
        }

        private static SafeWaitHandle ScanResident(string exe, out int pid)
        {
            pid = 0;
            Process[] processes = Process.GetProcessesByName("PowerToys.Peek.UI");
            SafeWaitHandle resident = null;
            try
            {
                int mySession;
                using (var self = Process.GetCurrentProcess()) mySession = self.SessionId;
                foreach (var item in processes)
                {
                    try
                    {
                        if (item.SessionId != mySession) continue;
                        int candidate = item.Id;
                        var handle = OpenProcess(0x1000 | 0x100000, false, candidate); // query-limited + synchronize
                        bool keep = false;
                        try
                        {
                            var image = new StringBuilder(32768);
                            int length = image.Capacity;
                            if (handle.IsInvalid || WaitForSingleObject(handle, 0) != 258 ||
                                !QueryFullProcessImageName(handle, 0, image, ref length) ||
                                !string.Equals(image.ToString(), exe, StringComparison.OrdinalIgnoreCase) ||
                                !IsRunnerCommandLine(CommandLine(handle))) continue;
                            // Closing a higher-integrity Peek by window message can fail.
                            int ownLevel, peekLevel;
                            using (var self = new SafeWaitHandle(GetCurrentProcess(), false))
                            {
                                if (!TryIntegrityLevel(self, out ownLevel) || !TryIntegrityLevel(handle, out peekLevel) ||
                                    ownLevel < peekLevel) continue;
                            }
                            if (resident != null && WaitForSingleObject(resident, 0) == 258)
                            { resident.Dispose(); pid = 0; return null; }
                            if (resident != null) resident.Dispose();
                            keep = true; resident = handle; pid = candidate;
                        }
                        finally { if (!keep) handle.Dispose(); }
                    }
                    catch (System.ComponentModel.Win32Exception) { }
                    catch (InvalidOperationException) { }
                }
                return resident;
            }
            catch (System.ComponentModel.Win32Exception) { if (resident != null) resident.Dispose(); return null; }
            catch (InvalidOperationException) { if (resident != null) resident.Dispose(); return null; }
            finally { foreach (var item in processes) item.Dispose(); }
        }

        internal static bool IsRunnerCommandLine(string command)
        {
            if (string.IsNullOrEmpty(command)) return false;
            int count;
            IntPtr argv = CommandLineToArgvW(command, out count);
            if (argv == IntPtr.Zero) return false;
            try
            {
                if (count != 3 || Marshal.PtrToStringUni(Marshal.ReadIntPtr(argv, IntPtr.Size)) != "--runner-pid") return false;
                int runner;
                string number = Marshal.PtrToStringUni(Marshal.ReadIntPtr(argv, 2 * IntPtr.Size));
                return int.TryParse(number, NumberStyles.None, CultureInfo.InvariantCulture, out runner) && runner > 0;
            }
            finally { LocalFree(argv); }
        }

        private static bool TryIntegrityLevel(SafeWaitHandle process, out int level)
        {
            level = 0;
            SafeWaitHandle token;
            if (!OpenProcessToken(process, 8, out token)) return false;
            using (token)
            {
                int bytes;
                GetTokenInformation(token, 25, IntPtr.Zero, 0, out bytes);
                if (bytes <= 0 || bytes > 4096) return false;
                IntPtr data = Marshal.AllocHGlobal(bytes);
                try
                {
                    if (!GetTokenInformation(token, 25, data, bytes, out bytes)) return false;
                    IntPtr sid = Marshal.ReadIntPtr(data);
                    if (sid == IntPtr.Zero) return false;
                    IntPtr countPointer = GetSidSubAuthorityCount(sid);
                    if (countPointer == IntPtr.Zero) return false;
                    byte count = Marshal.ReadByte(countPointer);
                    if (count == 0) return false;
                    IntPtr sub = GetSidSubAuthority(sid,(uint)(count-1));
                    if (sub == IntPtr.Zero) return false;
                    level = Marshal.ReadInt32(sub);
                    return true;
                }
                finally { Marshal.FreeHGlobal(data); }
            }
        }

        // ProcessCommandLineInformation returns a counted UNICODE_STRING in the
        // caller's own buffer. This avoids a WMI query in the latency-sensitive path.
        private static string CommandLine(SafeWaitHandle process)
        {
            int needed;
            NtQueryInformationProcess(process, 60, IntPtr.Zero, 0, out needed);
            if (needed < 2 * IntPtr.Size || needed > 131072) return null;
            IntPtr mem = Marshal.AllocHGlobal(needed);
            try
            {
                int returned;
                if (NtQueryInformationProcess(process, 60, mem, needed, out returned) < 0) return null;
                int bytes = (ushort)Marshal.ReadInt16(mem);
                IntPtr chars = Marshal.ReadIntPtr(mem, IntPtr.Size);
                long offset = chars.ToInt64() - mem.ToInt64();
                if (bytes == 0 || (bytes & 1) != 0 || offset < 0 || offset > needed - bytes) return null;
                return Marshal.PtrToStringUni(chars, bytes / 2);
            }
            finally { Marshal.FreeHGlobal(mem); }
        }

        private delegate bool WindowEnum(IntPtr window, IntPtr data);
        [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(IntPtr hwnd, uint attribute, out uint value, int bytes);
        [DllImport("user32.dll")] private static extern IntPtr MonitorFromRect(ref Native.Rect rect,uint flags);
        [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr hwnd);
        [DllImport("user32.dll", EntryPoint="SendMessageTimeoutW")] private static extern IntPtr SendMessageTimeout(IntPtr hwnd, uint msg, IntPtr w, IntPtr l, uint flags, uint timeout, out IntPtr result);
        [DllImport("user32.dll")] private static extern bool EnumWindows(WindowEnum callback, IntPtr data);
        [DllImport("user32.dll", CharSet=CharSet.Unicode)] private static extern int GetWindowText(IntPtr h, StringBuilder b, int length);
        [DllImport("kernel32.dll", CharSet=CharSet.Unicode)] private static extern SafeWaitHandle OpenEvent(uint access, bool inherit, string name);
        [DllImport("kernel32.dll")] private static extern bool SetEvent(SafeWaitHandle evt);
        [DllImport("kernel32.dll")] private static extern SafeWaitHandle OpenProcess(uint access, bool inherit, int pid);
        [DllImport("kernel32.dll")] private static extern IntPtr GetCurrentProcess();
        [DllImport("kernel32.dll")] private static extern bool DuplicateHandle(IntPtr from, SafeWaitHandle src,
            IntPtr to, out SafeWaitHandle dest, uint access, bool inherit, uint options);
        [DllImport("advapi32.dll")] private static extern bool OpenProcessToken(SafeWaitHandle process, uint access, out SafeWaitHandle token);
        [DllImport("advapi32.dll")] private static extern bool GetTokenInformation(SafeWaitHandle token, int infoClass, IntPtr buffer, int size, out int needed);
        [DllImport("advapi32.dll")] private static extern IntPtr GetSidSubAuthorityCount(IntPtr sid);
        [DllImport("advapi32.dll")] private static extern IntPtr GetSidSubAuthority(IntPtr sid, uint index);
        [DllImport("kernel32.dll")] private static extern uint WaitForSingleObject(SafeWaitHandle handle, uint timeout);
        [DllImport("kernel32.dll", CharSet=CharSet.Unicode)] private static extern bool QueryFullProcessImageName(SafeWaitHandle h, uint flags, StringBuilder b, ref int length);
        [DllImport("ntdll.dll")] private static extern int NtQueryInformationProcess(SafeWaitHandle h, int infoClass, IntPtr buffer, int capacity, out int size);
        [DllImport("shell32.dll", CharSet=CharSet.Unicode)] private static extern IntPtr CommandLineToArgvW(string command, out int count);
        [DllImport("kernel32.dll")] private static extern IntPtr LocalFree(IntPtr memory);
    }
}
