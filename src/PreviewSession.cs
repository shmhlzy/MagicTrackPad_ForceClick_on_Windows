using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using System.Windows.Media.Imaging;

namespace TrackpadForceClick
{
    internal sealed class PreviewSession
    {
        private const int ThumbnailHeadStartMs = 35;
        private const int HoverPeekTimeoutMs = 8000;
        private static readonly SemaphoreSlim ImageDecoders = new SemaphoreSlim(2);
        private static readonly SemaphoreSlim ThumbnailReaders = new SemaphoreSlim(2);
        private static readonly SemaphoreSlim ImageInformationReaders = new SemaphoreSlim(2);
        private static readonly SemaphoreSlim ContentReaders = new SemaphoreSlim(2);
        private static readonly SemaphoreSlim DwgPreviewReaders = new SemaphoreSlim(1);
        private static readonly SemaphoreSlim AvailabilityReaders = new SemaphoreSlim(4);
        private static readonly SemaphoreSlim NetworkAvailabilityReaders = new SemaphoreSlim(2);
        private static readonly SemaphoreSlim NetworkContentReaders = new SemaphoreSlim(2);
        private static readonly SemaphoreSlim NetworkImageReaders = new SemaphoreSlim(2);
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
        private bool remotePreview;
        private PreviewFileAvailability networkSnapshot;
        private PreviewFileAvailability imageSnapshot;
        private LocalPreviewIssue imageIssue;
        private Size oversizedImageSize;
        private bool embeddedImageOnly;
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
        private SynchronizationContext selectionUi;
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
            // the current UI dispatcher or a per-thread WinForms context.
            // selection callbacks start/stop window timers on that thread.
            selectionUi = CaptureUiContext();
            if (target != null && (target.CommonPicker || target.Search != SearchSource.None)) WatchSourceWindow();
            RequestSelection();
        }

        private void WatchSourceWindow()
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
            int attempt = SelectionAttempts;
            preparation.Resolve(target,delegate(SelectionResult result) {
                if (!closed)
                    selectionUi.Post(delegate {
                        if (!closed && preparation != null && attempt == SelectionAttempts) Resolved(result);
                    }, null);
            });
        }

        [ThreadStatic] private static WindowsFormsSynchronizationContext fallbackContext;
        private static SynchronizationContext CaptureUiContext()
        {
            var current = SynchronizationContext.Current;
            if (current is WindowsFormsSynchronizationContext || current is System.Windows.Threading.DispatcherSynchronizationContext) return current;
            return fallbackContext ?? (fallbackContext = new WindowsFormsSynchronizationContext());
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

        private void Resolved(SelectionResult result)
        {
            EndCoveredHitTest();
            timer.Stop();
            SelectionMilliseconds = elapsed.ElapsedMilliseconds;
            if (result.Failure != null) { Reject("读取文件列表项目发生错误"); return; }
            target = result.Target;
            string file = result.Path;
            SelectionIssue issue = result.Issue;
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
                LocalPreviewIssue networkIssue;
                switch (issue)
                {
                    case SelectionIssue.NetworkUnavailable: networkIssue = LocalPreviewIssue.NetworkUnavailable; break;
                    case SelectionIssue.NetworkTimeout: networkIssue = LocalPreviewIssue.NetworkTimeout; break;
                    case SelectionIssue.NetworkUnreadable: networkIssue = LocalPreviewIssue.NetworkUnreadable; break;
                    case SelectionIssue.NetworkBusy: networkIssue = LocalPreviewIssue.NetworkBusy; break;
                    default: networkIssue = LocalPreviewIssue.None; break;
                }
                if (networkIssue != LocalPreviewIssue.None)
                {
                    target.SelectedDisplayName = "网络文件预览";
                    Report(SelectionWakeRetry.Describe(issue));
                    if (!BeginLocalPreview(string.Empty, availability: PreviewFileAvailability.Indeterminate.WithIssue(networkIssue)))
                        Reject(SelectionWakeRetry.Describe(issue));
                    return;
                }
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
            remotePreview = PreviewNetwork.IsRemote(file);
            ShellPreviewItem item = target.ResolvedItem;
            if (item != null && item.NativeOnly && BeginLocalPreview(file)) return;
            bool hover = target.HoverPosition != null;
            if (!hover && target.DesktopFromPointer && PrepareDesktopDispatch()) return;
            if (!hover && target.ExplorerFromPointer && PrepareExplorerDispatch()) return;
            if (!string.IsNullOrEmpty(file))
            {
                CheckAvailability(file, delegate(PreviewFileAvailability snapshot) {
                    if (!preparation.SameSource(target)) { Reject("文件列表或指针位置已改变"); return; }
                    if (target.Search != SearchSource.None) ConfirmSearchRow(file, snapshot);
                    else OpenCheckedFile(file, snapshot);
                });
                return;
            }
            OpenReadable(file);
        }

        // A network stat may outlive several changes of query, sort or selection.
        // Re-read the same list on its worker before opening the file body.
        private void ConfirmSearchRow(string file, PreviewFileAvailability snapshot)
        {
            timer.Interval = SelectionWakeRetry.TimeoutMs;
            timer.Start();
            preparation.Resolve(target, delegate(SelectionResult result) {
                if (closed) return;
                selectionUi.Post(delegate {
                    if (closed || preparation == null) return;
                    timer.Stop();
                    if (result.Issue == SelectionIssue.SearchAccessDenied)
                    { Reject(SelectionWakeRetry.Describe(result.Issue)); return; }
                    if (result.Issue != SelectionIssue.None || !string.Equals(result.Path, file, StringComparison.Ordinal) ||
                        !preparation.SameSource(result.Target))
                    { Reject(SelectionWakeRetry.Describe(SelectionIssue.SearchRowChanged)); return; }
                    target = result.Target;
                    target.ResolvedItem = ShellPreviewItem.FromShellMetadata(target.SelectedDisplayName, file, file,
                        (snapshot.Attributes & FileAttributes.Directory) != 0);
                    OpenCheckedFile(file, snapshot);
                }, null);
            });
        }

        private void OpenCheckedFile(string file, PreviewFileAvailability snapshot)
        {
            if (remotePreview) networkSnapshot = snapshot;
            if (snapshot.State == CloudAvailability.Available && (snapshot.Attributes & FileAttributes.Directory) == 0 &&
                PeekImagePreviewer.Supports(file))
            {
                imageSnapshot = snapshot;
                // Skip the shell cache, metadata reader and decoder for an oversized regular file.
                if (snapshot.Length > PeekImagePreviewer.MaxFileBytes && !PeekImagePreviewer.IsRaw(file))
                    snapshot = snapshot.WithIssue(LocalPreviewIssue.ImageFileTooLarge);
            }
            if (snapshot.State == CloudAvailability.Available) OpenReadable(file);
            else if (!BeginLocalPreview(file, availability: snapshot)) Reject("无法显示文件属性");
        }

        private void OpenReadable(string file)
        {
            if (BeginImagePreview(file) || BeginLocalPreview(file)) return;
            if (target.HoverPosition != null) Reject("无法显示此项目的预览");
            else OpenPowerToysPreview();
        }

        private void CheckAvailability(string file, Action<PreviewFileAvailability> completed)
        {
            if (remotePreview)
            {
                var request = new CancellationTokenSource();
                availabilityRead = request;
                var remoteProbe = PreviewNetwork.ReadAsync(NetworkAvailabilityReaders,
                    unused => PreviewFileAvailability.Read(file, remote: true), request.Token, PreviewNetwork.MetadataWaitMs);
                FinishAvailability(remoteProbe, request, completed, true);
                return;
            }
            SemaphoreSlim readers = AvailabilityReaders;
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
                    PreviewFileAvailability.ReadLocalTarget(file); }
                catch (Exception ex) { Debug.WriteLine(ex); return PreviewFileAvailability.Indeterminate; }
                finally { readers.Release(); }
            });
            FinishAvailability(probe, read, completed);
        }

        private async void FinishAvailability(Task<PreviewFileAvailability> probe, CancellationTokenSource read,
            Action<PreviewFileAvailability> completed, bool remote = false)
        {
            PreviewFileAvailability snapshot = PreviewFileAvailability.Indeterminate;
            try
            {
                if (remote || await Task.WhenAny(probe, Task.Delay(AvailabilityTimeoutMs, read.Token)).ConfigureAwait(false) == probe)
                    snapshot = await probe.ConfigureAwait(false);
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                Debug.WriteLine(ex);
                if (remote) snapshot = snapshot.WithIssue(PreviewNetwork.Issue(ex));
            }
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
            catch (InvalidOperationException) { DisposeRead(read); }
        }

        private void CancelAvailabilityRead()
        {
            var pending = availabilityRead;
            availabilityRead = null;
            CancelRead(pending);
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
            if (detailsOnly != null || availabilityRead != null)
            {
                if (imagePreview != null) imagePreview.CancelPageWait();
                return;
            }
            CheckAvailability(selectedFile, delegate(PreviewFileAvailability snapshot) {
                if (remotePreview) networkSnapshot = snapshot;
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
            bool remote = remotePreview;
            PreviewFileAvailability known = networkSnapshot ?? PreviewFileAvailability.Indeterminate;
            BitmapSource thumbnail = previewArtwork;
            bool dwg = kind == LocalPreviewKind.Cad && LocalPreviewCad.IsDwg(file);
            LocalPreviewContent embedded = null;
            Action<LocalPreviewContent> showInitial = delegate(LocalPreviewContent initial) {
                if (dwg && initial.PageImage != null) Interlocked.Exchange(ref embedded, initial);
                try
                {
                    selectionUi.Post(delegate {
                        if (contentRead == read && !closed && imagePreview != null) imagePreview.SetContent(initial);
                    }, null);
                }
                catch (InvalidOperationException) { }
            };
            Func<CancellationToken, LocalPreviewContent> parse = delegate(CancellationToken workerToken) {
                if (imageFailure) return LocalPreviewContent.ReadFallbackDetails(file, workerToken, thumbnail: thumbnail);
                if (kind == LocalPreviewKind.Pdf) return LocalPreviewPdf.Read(file, page, limit, workerToken);
                if (kind == LocalPreviewKind.Visio) return LocalPreviewVisio.Read(file, page, limit, workerToken);
                if (kind == LocalPreviewKind.Cad) return LocalPreviewCad.Read(file, page, limit, workerToken, showInitial);
                if (kind == LocalPreviewKind.ShellItem) return LocalPreviewRecycleBin.ReadShellItem(item, workerToken);
                if (kind != LocalPreviewKind.Office) return LocalPreviewContent.Read(file, kind, workerToken, limit);
                return LocalPreviewContent.ReadOffice(file, workerToken, limit, showInitial);
            };
            Task.Run(async delegate {
                LocalPreviewContent content = null;
                try
                {
                    if (metadataOnly != null)
                        content = LocalPreviewContent.ReadCloudDetails(file, metadataOnly, token, oversizedImageSize);
                    else if (remote)
                    {
                        try
                        {
                            content = await ReadNetworkContent(parse, token, dwg).ConfigureAwait(false);
                        }
                        catch (OperationCanceledException) { throw; }
                        catch (Exception ex)
                        {
                            Debug.WriteLine(ex);
                            var saved = Volatile.Read(ref embedded);
                            if (saved == null) content = LocalPreviewContent.ReadCloudDetails(file, known.WithIssue(PreviewNetwork.Issue(ex)), token);
                            else
                            {
                                var issue = PreviewNetwork.Issue(ex);
                                content = LocalPreviewCad.Page(saved.Title, saved.PageImage,
                                    "仅显示内嵌缩略图 · " + LocalPreviewCad.DwgFailureReason(issue));
                                content.Issue = issue;
                            }
                        }
                    }
                    else
                    {
                        var readerPool = dwg ? DwgPreviewReaders : ContentReaders;
                        await readerPool.WaitAsync(token).ConfigureAwait(false);
                        try { token.ThrowIfCancellationRequested(); content = parse(token); }
                        catch (OperationCanceledException) { throw; }
                        catch (Exception ex)
                        {
                            Debug.WriteLine(ex);
                            if (!imageFailure && kind != LocalPreviewKind.ShellItem && !string.IsNullOrEmpty(file))
                            {
                                var failure = ex as LocalPreviewReadException;
                                content = LocalPreviewContent.ReadFallbackDetails(file, token,
                                    failure == null ? LocalPreviewIssue.Unreadable : failure.Issue, thumbnail);
                            }
                            else throw;
                        }
                        finally { readerPool.Release(); }
                    }
                }
                catch (OperationCanceledException) { }
                catch (Exception ex) { Debug.WriteLine(ex); }
                try { selectionUi.Post(delegate { CompleteContentRead(read, content); }, null); }
                catch (InvalidOperationException ex) { Debug.WriteLine(ex); DisposeRead(read); }
            });
        }

        internal static Task<LocalPreviewContent> ReadNetworkContent(Func<CancellationToken, LocalPreviewContent> parse, CancellationToken token, bool dwg = false)
        {
            return PreviewNetwork.ReadAsync(NetworkContentReaders, parse, token, totalMs: dwg ? 60000 : Timeout.Infinite);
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
            CheckAvailability(selectedFile, delegate(PreviewFileAvailability snapshot) {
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
            if (imagePreview == null || imagePreview.IsClosing)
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
            CancelRead(pending);
        }

        private bool BeginImagePreview(string file)
        {
            Rectangle anchor, area;
            if ((target.ResolvedItem != null && target.ResolvedItem.Directory) ||
                !PeekImagePreviewer.Supports(file) || !GetPreviewArea(out anchor, out area)) return false;
            int thumbnailSize = Math.Max(32, Math.Min(256, Math.Max(anchor.Width, anchor.Height)));
            Func<BitmapSource> thumbnail = delegate {
                var cached = PeekCachedThumbnail.Read(file, thumbnailSize);
                if (cached != null || closed || clearImageReady) return cached;
                return PeekImagePreviewer.DecodeThumbnail(file, thumbnailSize);
            };
            bool largeRaw = imageSnapshot != null && imageSnapshot.Length > PeekImagePreviewer.MaxFileBytes;
            QueueDecodedImage(anchor, area, remotePreview || largeRaw ? null : thumbnail,
                token => PeekImagePreviewer.DecodePreview(file, PeekImagePreviewer.DisplayLimit(area.Size), token));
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
                    if (remotePreview)
                        information = await PreviewNetwork.ReadAsync(NetworkAvailabilityReaders,
                            unused => PeekImagePreviewer.ReadFileInformation(file), token, PreviewNetwork.MetadataWaitMs).ConfigureAwait(false);
                    else
                    {
                        await ImageInformationReaders.WaitAsync(token).ConfigureAwait(false);
                        try
                        {
                            token.ThrowIfCancellationRequested();
                            information = PeekImagePreviewer.ReadFileInformation(file);
                        }
                        finally { ImageInformationReaders.Release(); }
                    }
                }
                catch (OperationCanceledException) { }
                catch (Exception ex) { Debug.WriteLine(ex); }
                try { selectionUi.Post(delegate { CompleteImageInformation(read, information); }, null); }
                catch (InvalidOperationException ex) { Debug.WriteLine(ex); DisposeRead(read); }
            });
        }

        private void CompleteImageInformation(CancellationTokenSource read, string information)
        {
            bool current = imageInformationRead == read;
            if (current) imageInformationRead = null;
            read.Dispose();
            if (!current || closed || localKind != LocalPreviewKind.None) return;
            imageInformation = string.IsNullOrEmpty(information) ? "图片信息不可用" : information;
            if (imagePreview != null) imagePreview.SetImageInformation(ImageCaption());
        }

        private string ImageCaption()
        {
            string info = imageInformation ?? "正在读取图片信息…";
            return embeddedImageOnly ? "仅显示内嵌图 · " + info : info;
        }

        private void CancelImageInformation()
        {
            var pending = imageInformationRead;
            imageInformationRead = null;
            CancelRead(pending);
        }

        private static void CancelRead(CancellationTokenSource read)
        {
            if (read == null) return;
            lock (read)
                try { read.Cancel(); }
                catch (ObjectDisposedException) { }
        }

        private static void DisposeRead(CancellationTokenSource read)
        {
            lock (read) read.Dispose();
        }

        internal void QueueImagePreview(Rectangle anchor, Rectangle area,
            Func<BitmapSource> readThumbnail, Func<BitmapSource> decodeImage)
        {
            QueueDecodedImage(anchor, area, readThumbnail, token => new ImageDecodeResult(decodeImage()));
        }

        private void QueueDecodedImage(Rectangle anchor, Rectangle area, Func<BitmapSource> readThumbnail,
            Func<CancellationToken, ImageDecodeResult> decodeImage)
        {
            imageIssue = LocalPreviewIssue.None;
            embeddedImageOnly = false;
            oversizedImageSize = Size.Empty;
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
            thumbnailPending = readThumbnail != null && ThumbnailReaders.Wait(0);
            if (thumbnailPending)
            {
                thumbnailPending = ThreadPool.QueueUserWorkItem(delegate {
                    ReadImage(ThumbnailReaders, unused => new ImageDecodeResult(readThumbnail()), null);
                });
                if (!thumbnailPending) ThumbnailReaders.Release();
            }

            // A rapid new press may overlap a previous decode already underway.
            // Queue the clear image so an available thumbnail still gets upgraded.
            imagePending = true;
            CancelRead(imageCancellation);
            var clearRead = new CancellationTokenSource();
            imageCancellation = clearRead;
            CancellationToken token = clearRead.Token;
            if (remotePreview)
            {
                ReadNetworkImage(decodeImage, clearRead, token);
                return;
            }
            ImageDecoders.WaitAsync(token).ContinueWith(wait => {
                if (wait.Status == TaskStatus.RanToCompletion) ReadImage(ImageDecoders, decodeImage, clearRead);
                else
                {
                    if (wait.IsFaulted) Debug.WriteLine(wait.Exception);
                    PostImageReady(default(ImageDecodeResult), null, clearRead);
                }
            }, TaskScheduler.Default);
        }

        private async void ReadNetworkImage(Func<CancellationToken, ImageDecodeResult> decode, CancellationTokenSource read, CancellationToken token)
        {
            ImageDecodeResult result = default(ImageDecodeResult);
            string file = selectedFile;
            try
            {
                result = await PreviewNetwork.ReadAsync(NetworkImageReaders, workerToken => {
                    var decoded = decode(workerToken);
                    if (decoded.Image != null || decoded.Issue != LocalPreviewIssue.None) return decoded;
                    workerToken.ThrowIfCancellationRequested();
                    var snapshot = PreviewFileAvailability.Read(file, remote: true);
                    return new ImageDecodeResult(null, snapshot.Issue == LocalPreviewIssue.None ?
                        LocalPreviewIssue.NetworkUnreadable : snapshot.Issue);
                }, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) { result = new ImageDecodeResult(null, PreviewNetwork.Issue(ex)); }
            BitmapSource motion = null;
            if (result.Image != null && !closed && !thumbnailReady && !token.IsCancellationRequested)
                motion = OpeningImage(result.Image);
            PostImageReady(result, motion, read);
        }

        internal static BitmapSource OpeningImage(BitmapSource image)
        {
            try { return PeekImagePreviewer.MakeMotionPreview(image) ?? image; }
            catch (Exception ex) { Debug.WriteLine(ex); return image; }
        }

        private void ReadImage(SemaphoreSlim slot, Func<CancellationToken, ImageDecodeResult> read, CancellationTokenSource clearRead)
        {
            var result = default(ImageDecodeResult);
            BitmapSource motion = null;
            try
            {
                if (!closed && (clearRead == null || !clearRead.IsCancellationRequested))
                    result = read(clearRead == null ? CancellationToken.None : clearRead.Token);
                if (clearRead != null && result.Image != null && !closed && !thumbnailReady)
                    motion = OpeningImage(result.Image);
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) { Debug.WriteLine(ex); }
            finally { slot.Release(); }
            PostImageReady(result, motion, clearRead);
        }

        private void PostImageReady(ImageDecodeResult result, BitmapSource motion, CancellationTokenSource clearRead)
        {
            if (closed && clearRead == null) return;
            try
            {
                selectionUi.Post(delegate {
                    if (clearRead != null)
                    {
                        DisposeRead(clearRead);
                        if (imageCancellation != clearRead) return;
                        imageCancellation = null;
                        imageIssue = result.Issue;
                        oversizedImageSize = result.SourceSize;
                        embeddedImageOnly = result.EmbeddedOnly;
                        if (embeddedImageOnly && imagePreview != null) imagePreview.SetImageInformation(ImageCaption());
                        if (imageIssue != LocalPreviewIssue.None) thumbnailPending = false;
                    }
                    else if (imageIssue != LocalPreviewIssue.None) return;
                    OnImageReady(result.Image, motion, clearRead != null);
                }, null);
            }
            catch (InvalidOperationException ex)
            {
                Debug.WriteLine(ex);
                if (clearRead != null) DisposeRead(clearRead);
            }
        }

        private void OnImageReady(BitmapSource image, BitmapSource motion, bool clear)
        {
            if (closed) return;
            if (hoverPeekVisible) return;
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
                        Report(embeddedImageOnly ? "仅显示内嵌图" : "清晰图已就绪");
                    }
                }
            }
            if (!closed && !thumbnailPending && !imagePending &&
                (!thumbnailReady || (!clearImageReady && !string.IsNullOrEmpty(selectedFile))))
            {
                CancelImageInformation();
                placeholderPending = false;
                if (hoverPeek == null) timer.Stop();
                if (imageIssue != LocalPreviewIssue.None)
                {
                    var snapshot = (imageSnapshot ?? networkSnapshot ?? PreviewFileAvailability.Indeterminate).WithIssue(imageIssue);
                    if (imagePreview != null) ShowMetadataOnly(snapshot);
                    else if (!BeginLocalPreview(selectedFile, availability: snapshot)) Reject("无法显示图片预览");
                    return;
                }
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
                    thumbnail, ImageCaption(), title, target.HoverPosition != null);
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
            if (target != null && (target.CommonPicker || target.Search != SearchSource.None)) { Reject("无法显示此项目的预览"); return; }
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
                warm.OnFinished = Close;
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
                    (!target.ExplorerFromPointer && !target.DesktopFromPointer && !target.CommonPicker && target.Search == SearchSource.None &&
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
            var context = selectionUi ?? CaptureUiContext();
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
            previewArtwork = null;
            EndCoveredHitTest();
            AwaitingRetainedPresentation = false;
            StopWatchingForeground();
            hoverDismissed = null;
            if (preparation != null) preparation.Cancel();
            var pendingImage = imageCancellation;
            imageCancellation = null;
            CancelRead(pendingImage);
            CancelAvailabilityRead();
            CancelImageInformation();
            CancelContentRead();
            if (hoverPeek != null) { hoverPeek.Close(); hoverPeek = null; }
            if (imagePreview != null) { imagePreview.Close(); imagePreview = null; }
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
}
