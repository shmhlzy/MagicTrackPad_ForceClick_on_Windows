using System;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Point = System.Drawing.Point;
using Screen = System.Windows.Forms.Screen;
using Size = System.Drawing.Size;

namespace TrackpadForceClick
{
    internal static partial class LocalPreviewChecks
    {
        private const string Marker = "phase,电压";
        private const string WordMarker = "单窗口 Word 样本文本";
        private const string SlideMarker = "首张 PowerPoint 幻灯片";
        private static readonly ShellPreviewItem RecycleBin = ShellPreviewItem.FromShellMetadata(
            "回收站", null, "::{645FF040-5081-101B-9F08-00AA002F954E}", null);

        internal static int Run()
        {
            using (var files = new Fixtures())
            {
                string folder = files.Folder;
                var folderInfo = LocalPreviewContent.Read(folder, Kind(folder), CancellationToken.None);
                Check(folderInfo.Kind == LocalPreviewKind.Details &&
                    folderInfo.Details.Any(x => x.Key == "包含" && x.Value.Contains("1 个文件")), "folder file count");
                Check(folderInfo.Details.Any(x => x.Key == "大小" && x.Value.Contains("5 字节")), "folder size");
                Check(Kind(files.Link) == LocalPreviewKind.Details &&
                    LocalPreviewContent.Read(files.Link, LocalPreviewKind.Details, CancellationToken.None)
                        .Details.Any(x => x.Value.Contains("快捷方式")), "shortcut details");
                Check(Kind(files.Executable) == LocalPreviewKind.Details &&
                    LocalPreviewContent.Read(files.Executable, LocalPreviewKind.Details, CancellationToken.None)
                        .Details.Any(x => x.Value == "应用程序"), "executable details");
                Check(Kind(files.Text) == LocalPreviewKind.Text &&
                    LocalPreviewContent.Read(files.Text, LocalPreviewKind.Text, CancellationToken.None)
                        .Text.StartsWith(Marker, StringComparison.Ordinal), "UTF-8 text with Chinese characters");
                var archive = LocalPreviewContent.Read(files.Zip, Kind(files.Zip), CancellationToken.None);
                Check(archive.Kind == LocalPreviewKind.Archive && archive.Entries.Length == 1 &&
                    archive.Entries[0].IsFolder && archive.Entries[0].Children[0].Name == "readme.txt",
                    "ZIP member directory tree");
                Check(archive.Entries[0].Children[0].Length == 4 && !string.IsNullOrEmpty(archive.Summary),
                    "ZIP sizes");
                var general = LocalPreviewContent.Read(files.Binary, Kind(files.Binary), CancellationToken.None);
                Check(general.Kind == LocalPreviewKind.Details && general.Details.Any(x => x.Value == "9 字节") &&
                    !general.Details.Any(x => x.Value == "快捷方式"), "ordinary unrecognized file information");
                var unreadableDoc = LocalPreviewContent.Read(files.LegacyWord, Kind(files.LegacyWord), CancellationToken.None);
                Check(Kind(files.LegacyWord) == LocalPreviewKind.Office && unreadableDoc.Kind == LocalPreviewKind.Details &&
                    unreadableDoc.Issue == LocalPreviewIssue.Unreadable, "a non-Office file with a DOC extension falls back to details");
                var seven = LocalPreviewContent.Read(files.SevenZip, Kind(files.SevenZip), CancellationToken.None);
                Check(seven.Kind == LocalPreviewKind.Archive && seven.Entries.Length == 1 && seven.Entries[0].IsFolder &&
                    seven.Entries[0].Children[0].Name == "readme.txt" && seven.Entries[0].Children[0].Length == 4,
                    "real 7z nested entry and unpacked size");
                var recycled = LocalPreviewRecycleBin.ReadShellItem(RecycleBin, CancellationToken.None);
                Check(LocalPreviewContent.Classify(string.Empty, RecycleBin) == LocalPreviewKind.ShellItem &&
                    LocalPreviewRecycleBin.IsItem(RecycleBin) && recycled.Details.Any(x => x.Key == "包含"),
                    "Shell-only Recycle Bin gets read-only aggregate information");
                LocalPreviewContent initialWord = null;
                var timedWord = LocalPreviewOffice.Read(files.Word, CancellationToken.None, new Size(640,480), page => {
                    initialWord = page;
                    Thread.Sleep(5200); // Hold the actual renderer beyond its five-second local deadline.
                });
                Check(initialWord != null && initialWord.Word == WordPreviewState.Preliminary &&
                    timedWord.Word == WordPreviewState.Partial && timedWord.Summary.Contains("超时") &&
                    timedWord.PageImage != null && timedWord.PageImage == initialWord.PageImage, "timeout retains the rendered Word page");
                var word = LocalPreviewContent.Read(files.Word, Kind(files.Word), CancellationToken.None);
                Check(word.Kind == LocalPreviewKind.Office && word.Text.Contains(WordMarker),
                    "Word body from an Open XML package");
                var book = LocalPreviewContent.Read(files.Workbook, Kind(files.Workbook), CancellationToken.None);
                Check(book.Kind == LocalPreviewKind.Office && book.Table.Length == 2 &&
                    book.Table[0][0] == "预算" && string.IsNullOrEmpty(book.Table[0][1]) &&
                    book.Table[0][2] == "状态" && book.Table[1][0] == "12.5",
                    "Excel related worksheet, shared string, inline string and sparse cells");
                var presentation = LocalPreviewContent.Read(files.Slides, Kind(files.Slides), CancellationToken.None);
                Check(presentation.Kind == LocalPreviewKind.Office && presentation.Text.Contains(SlideMarker),
                    "PowerPoint follows the presentation relationship to the first slide");
                var rotated = PeekImagePreviewer.DecodeThumbnail(files.RawPreviewOnly, 200);
                Check(rotated != null && rotated.PixelHeight > rotated.PixelWidth, "RAW inherits outer IFD0 orientation");
                string canon = Path.ChangeExtension(files.RawPreviewOnly, ".cr3");
                try
                {
                    WriteCr3Preview(canon, File.ReadAllBytes(files.RawPreviewOnly));
                    var cr3 = PeekImagePreviewer.DecodeThumbnail(canon, 200);
                    Check(cr3 != null && cr3.PixelHeight > cr3.PixelWidth, "CR3 inherits CMT1 orientation");
                }
                finally { File.Delete(canon); }
                var raw = PeekImagePreviewer.Decode(files.RawImage, new Size(200, 200));
                Check(PeekImagePreviewer.IsRaw(files.RawImage) && raw != null && raw.IsFrozen && BitmapIs(raw, true),
                    "DNG embedded preview is decoded as image pixels");
                Check(PeekImagePreviewer.IsRaw("DSC_0001.ARW") && PeekImagePreviewer.IsRaw("DSC_0001.NEF"),
                    "Sony ARW and Nikon NEF follow the raw image route");
                Check(PeekImagePreviewer.ReadFileInformation(files.RawImage).Contains("6000 × 4000") &&
                    PeekImagePreviewer.ReadFileInformation(files.RawPreviewOnly).Contains("原图尺寸未知"),
                    "RAW original dimensions are separate from the small embedded JPEG dimensions");
                using (var cancellation = new CancellationTokenSource())
                {
                    cancellation.Cancel();
                    bool canceled = false;
                    try { LocalPreviewContent.Read(files.Zip, LocalPreviewKind.Archive, cancellation.Token); }
                    catch (OperationCanceledException) { canceled = true; }
                    Check(canceled, "release cancellation before ZIP read");
                }
                return 21;
            }
        }

        internal static int RunLargeOffice()
        {
            string root = Path.Combine(Path.GetTempPath(), "TrackpadForceClick-LargeOffice-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);
            string document = Path.Combine(root, "large.docx");
            string workbook = Path.Combine(root, "large.xlsx");
            try
            {
                WriteLargeOffice(document, workbook);
                var word = LocalPreviewContent.ReadOffice(document, CancellationToken.None, new Size(860, 700));
                Check(word.Kind == LocalPreviewKind.Office && !string.IsNullOrEmpty(word.Text) &&
                    word.Text.StartsWith(WordMarker, StringComparison.Ordinal) &&
                    word.Text.Length <= 18000 && word.PageImage != null, "Word paginates the leading excerpt when document.xml exceeds the byte budget");
                var excel = LocalPreviewContent.ReadOffice(workbook, CancellationToken.None, new Size(860, 700));
                Check(excel.Kind == LocalPreviewKind.Office && excel.Table != null && excel.Table.Length == 60 && excel.Excel != null,
                    "Excel renders the first 60 rows when the worksheet exceeds the byte budget");
                Check(excel.Table[0].SequenceEqual(new[] { "先读到的值", "…", "行内值" }),
                    "The shared strings budget preserves resolved and inline cells when a later index is beyond the budget");
                return 3;
            }
            finally
            {
                File.Delete(document);
                File.Delete(workbook);
                Directory.Delete(root);
            }
        }

        internal static void Smoke(bool checkForeground = false)
        {
            using (var files = new Fixtures())
            {
                var area = Screen.PrimaryScreen.WorkingArea;
                var anchor = new Rectangle(area.Left + 36, area.Top + 48, 44, 32);
                CheckSession(files.Folder, anchor, root => Find<TextBlock>(root, x => x.Text.Contains("1 个文件")) != null);
                CheckSession(files.Link, anchor, root => Find<TextBlock>(root, x => x.Text.Contains("快捷方式")) != null);
                CheckSession(files.Executable, anchor, root => Find<TextBlock>(root, x => x.Text == "应用程序") != null);
                CheckSession(files.Text, anchor, root => Find<TextBox>(root, x => x.Text.Contains(Marker) && x.IsReadOnly) != null);
                CheckSession(files.Zip, anchor, root => Find<TreeView>(root, x => x.Items.Count == 1) != null);
                CheckSession(files.SevenZip, anchor, root => Find<TreeView>(root, x => x.Items.Count == 1) != null);
                CheckSession(files.Binary, Rectangle.Empty, root => Find<TextBlock>(root, x => x.Text == "9 字节") != null);
                CheckSession(files.RawImage, anchor, root => ImageIs(root, true) &&
                    Find<TextBlock>(root, x => x.Name == "PreviewImageInformation" && x.Text.Contains("6000 × 4000")) != null);
                CheckSession(files.RawFallback, anchor, root => Find<TextBlock>(root,
                    x => x.Name == "PreviewIssueText" && x.Text == "无法读取") != null);
                CheckSession(string.Empty, anchor, root => Find<TextBlock>(root, x => x.Text == "包含") != null, RecycleBin);
                CheckPeekAction(files.Word, anchor, root => Find<System.Windows.Controls.Image>(root,
                    x => x.Name == "WordPreviewPage" && x.Source != null) != null);
                CheckPeekAction(files.Media, anchor, root => Find<TextBlock>(root, x => x.Text == "9 字节") != null);
                CheckPeekAction(files.Media, anchor, root => Find<TextBlock>(root, x => x.Text == "9 字节") != null, hasPeek: false);
                CheckSession(files.Workbook, anchor, root => Find<ExcelSheetView>(root, sheet => sheet.IsVisible) != null);
                CheckSession(files.Slides, anchor, root => Find<TextBox>(root, x => x.Text.Contains(SlideMarker)) != null);
                CheckSession(files.Html, anchor, root => Find<System.Windows.Controls.Image>(root,
                    x => x.Name == "RichDocumentPreviewPage" && x.Source != null) != null);
                CheckSession(files.Rtf, anchor, root => Find<System.Windows.Controls.Image>(root,
                    x => x.Name == "RichDocumentPreviewPage" && x.Source != null) != null);
                CheckPdfSession(files.Pdf, anchor);
                CheckSession(files.InvalidPdf, anchor, root => Find<TextBlock>(root,
                    x => x.Name == "PreviewIssueText" && x.Text == "无法读取") != null);
                CheckEarlyClose(files.Text, anchor, area);
                if (checkForeground) CheckFocusLoss(files.Text, anchor, area);
            }
            Console.WriteLine("Local preview smoke passed: one HWND for 7z, generic files, RAW fallback, Recycle Bin, Office, HTML, RTF and PDF.");
        }

        private static void CheckSession(string path, Rectangle anchor, Func<DependencyObject, bool> ready,
            ShellPreviewItem item = null, string peekExe = null)
        {
            int opened = 0;
            var session = Resolve(path, anchor, delegate { opened++; }, item, peekExe);
            try
            {
                IntPtr handle = WaitForLocalWindow(session);
                PumpUntil(delegate { return ready(Root(handle)); }, 4000, "content rendered for " + Path.GetExtension(path));
                Check(session.WindowHandle == handle && opened == 1, "loading keeps the preview HWND");
                session.Close();
                PumpUntil(delegate { return !Native.IsWindowVisible(handle); }, 1700, "release closes the local preview");
            }
            finally { session.Close(); }
        }

        private static void CheckPdfSession(string path, Rectangle anchor)
        {
            int opened = 0;
            var session = Resolve(path, anchor, delegate { opened++; });
            try
            {
                IntPtr handle = WaitForLocalWindow(session);
                PumpUntil(delegate { return ImageIs(Root(handle), true); }, 5500, "PDF page one rendered in red");
                Check(session.KeepAfterRelease(), "PDF can stay open for interaction");
                var next = Find<Button>(Root(handle), x => string.Equals(x.Content as string, "下一页", StringComparison.Ordinal));
                Check(next != null && next.IsEnabled, "multi-page PDF has an enabled next button");
                next.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
                PumpUntil(delegate { return ImageIs(Root(handle), false); }, 5500, "PDF next page rendered in blue");
                Check(session.WindowHandle == handle && opened == 1, "page switch keeps the preview HWND");
                session.Close();
                PumpUntil(delegate { return !Native.IsWindowVisible(handle); }, 1700, "PDF preview closes");
            }
            finally { session.Close(); }
        }

        private static void CheckPeekAction(string path, Rectangle anchor, Func<DependencyObject, bool> contentReady, bool hasPeek = true)
        {
            string peekExe = hasPeek ? Path.Combine(Path.GetTempPath(), "unused-preview-command.exe") : null;
            var session = Resolve(path, anchor, null, peekExe: peekExe);
            try
            {
                IntPtr handle = WaitForLocalWindow(session);
                PumpUntil(delegate { return contentReady(Root(handle)); }, 4000, "content loads while held");
                var fallback = Find<Button>(Root(handle), x => x.Name == "OpenInPeekButton");
                Check(fallback != null && !fallback.IsVisible, "the Peek action stays hidden in the held preview");
                Check(session.KeepAfterRelease(), "preview can stay open after release");
                if (hasPeek)
                    PumpUntil(delegate { return fallback.IsVisible; }, 1000, "retaining reveals the Peek action");
                else Check(!fallback.IsVisible, "an unavailable Peek installation stays hidden after release");
                Check(session.WindowHandle == handle, "retaining keeps the same window");
                session.Close();
                PumpUntil(delegate { return !Native.IsWindowVisible(handle); }, 1700, "retained preview closes normally");
            }
            finally { session.Close(); }
        }

        private static void CheckFocusLoss(string path, Rectangle anchor, Rectangle area)
        {
            IntPtr previous = Native.GetForegroundWindow();
            using (var other = new System.Windows.Forms.Form { Text = "Preview focus test", ShowInTaskbar = false, TopMost = true,
                StartPosition = System.Windows.Forms.FormStartPosition.Manual,
                Bounds = new Rectangle(area.Right - 190, area.Top + 50, 150, 90) })
            {
                other.Show();
                try
                {
                    other.Activate();
                    if (Native.GetForegroundWindow() != other.Handle) Native.SetForegroundWindow(other.Handle);
                    if (Native.GetForegroundWindow() != other.Handle)
                        Check(ClickOwnedFixture(other.Handle), "activate the unobstructed original test window");
                    SetTestForeground(other.Handle, "original test window");
                    var session = Resolve(path, anchor, null);
                    try
                    {
                        IntPtr handle = WaitForLocalWindow(session);
                        Check(Native.GetForegroundWindow() == other.Handle, "held previews leave the original window focused");
                        session.SetCloseOnFocusLoss(true);
                        Check(session.KeepAfterRelease(), "retain with focus-loss closing off");
                        Check(Native.GetForegroundWindow() == other.Handle, "default retention leaves the foreground unchanged");
                        SetTestForeground(handle, "retained preview with option off");
                        SetTestForeground(other.Handle, "original window with option off");
                        PumpFocusEvents(160);
                        Check(Native.IsWindowVisible(handle), "losing focus leaves the window open when the setting is off");

                        session.SetCloseOnFocusLoss(true);
                        PumpFocusEvents(100);
                        Check(Native.GetForegroundWindow() == other.Handle && Native.IsWindowVisible(handle),
                            "enabling the setting on an unfocused preview neither takes focus nor closes it immediately");
                        SetTestForeground(handle, "retained preview after enabling the option");
                        SetTestForeground(other.Handle, "original window after enabling the option");
                        PumpUntil(delegate { return !Native.IsWindowVisible(handle); }, 1700,
                            "a retained preview closes after it loses foreground focus");
                    }
                    finally { session.Close(); }

                    var clickedOutside = Resolve(path, anchor, null);
                    try
                    {
                        IntPtr handle = WaitForLocalWindow(clickedOutside);
                        Check(clickedOutside.KeepAfterRelease(), "retain without requesting foreground activation");
                        clickedOutside.SetCloseOnFocusLoss(true);
                        Check(Native.GetForegroundWindow() == other.Handle, "the preview did not take focus from the original window");
                        Check(ClickOwnedFixture(other.Handle), "send the outside click to the original test window");
                        Check(Native.GetForegroundWindow() == other.Handle, "the outside click leaves the same source window in front");
                        PumpUntil(delegate { return !Native.IsWindowVisible(handle); }, 1700,
                            "an outside click on the unchanged foreground closes an unfocused retained preview");
                    }
                    finally { clickedOutside.Close(); }

                    var switchedBeforeActivation = Resolve(path, anchor, null);
                    try
                    {
                        IntPtr handle = WaitForLocalWindow(switchedBeforeActivation);
                        Check(switchedBeforeActivation.KeepAfterRelease(), "retain with the original window still foreground");
                        switchedBeforeActivation.SetCloseOnFocusLoss(true);
                        using (var unrelated = new System.Windows.Forms.Form { Text = "Other focus test", ShowInTaskbar = false })
                        {
                            unrelated.Show();
                            SetTestForeground(unrelated.Handle, "a different window when the preview never took focus");
                            PumpUntil(delegate { return !Native.IsWindowVisible(handle); }, 1700,
                                "switching away from the original foreground closes an unfocused retained preview");
                        }
                        SetTestForeground(other.Handle, "return to the original test window");
                    }
                    finally { switchedBeforeActivation.Close(); }

                    CheckEdgeRelease(path, other);

                    var optedIn = Resolve(path, anchor, null);
                    try
                    {
                        IntPtr handle = WaitForLocalWindow(optedIn);
                        Check(Native.GetForegroundWindow() == other.Handle, "the original window stays focused while holding");
                        Check(optedIn.KeepAfterRelease(true), "focus-loss closing can be enabled on release");
                        var cover = WaitForExpandedCard(handle);
                        PumpFocusEvents(400);
                        var center = cover.PointToScreen(new System.Windows.Point(cover.ActualWidth / 2, cover.ActualHeight / 2));
                        Check(ClickOwnedFixture(handle, new Point((int)center.X, (int)center.Y)), "send a click inside the retained preview");
                        Check(Native.IsWindowVisible(handle), "clicking inside the preview keeps it open");
                        PumpUntil(delegate { return Native.GetForegroundWindow() == handle; }, 1700,
                            "clicking inside the retained preview activates it");
                        SetTestForeground(other.Handle, "original window after opted-in release");
                        PumpUntil(delegate { return !Native.IsWindowVisible(handle); }, 1700,
                            "switching back to the original foreground closes the opted-in preview");
                    }
                    finally { optedIn.Close(); }
                    Console.WriteLine("Retained window focus-loss checks passed for opt-in and default behavior.");
                }
                finally
                {
                    other.Close();
                    if (previous != IntPtr.Zero) Native.SetForegroundWindow(previous);
                }
            }
        }

        private static void CheckEdgeRelease(string path, System.Windows.Forms.Form originalWindow)
        {
            // The opening pointer is kept near the monitor edge, outside the centered card.
            var opening = originalWindow.PointToScreen(new Point(originalWindow.ClientSize.Width - 12, 12));
            var edgeAnchor = new Rectangle(opening.X - 1, opening.Y - 1, 20, 20);
            PreviewSession session = null;
            IntPtr window = IntPtr.Zero;
            try
            {
                Check(ClickOwnedFixture(originalWindow.Handle, opening, beforeButtonUp: delegate {
                    session = Resolve(path, edgeAnchor, null);
                    window = WaitForLocalWindow(session);
                    var card = WaitForExpandedCard(window);
                    var topLeft = card.PointToScreen(new System.Windows.Point());
                    var bottomRight = card.PointToScreen(new System.Windows.Point(card.ActualWidth, card.ActualHeight));
                    Check(!new Rect(topLeft, bottomRight).Contains(opening.X, opening.Y),
                        "the opening pointer is outside the fully expanded preview");
                    Check(session.KeepAfterRelease(true), "retain the edge preview with focus-loss closing enabled");
                }, afterButtonUp: delegate {
                    PumpFocusEvents(25);
                    Check(ClickOwnedFixture(originalWindow.Handle, opening),
                        "send a same-position pointer click immediately after release");
                }), "simulate the opening click and release on the owned edge fixture");
                PumpFocusEvents(400);
                Check(Native.IsWindowVisible(window) && Native.GetForegroundWindow() == originalWindow.Handle,
                    "releasing at the edge keeps the preview open and leaves the original foreground alone");
                Check(ClickOwnedFixture(originalWindow.Handle, opening), "send a later outside click at the same point");
                PumpUntil(delegate { return !Native.IsWindowVisible(window); }, 1700,
                    "a genuine later click still closes the retained preview");
            }
            finally { if (session != null) session.Close(); }
        }

        private static Grid WaitForExpandedCard(IntPtr handle)
        {
            var card = (Grid)((Canvas)Root(handle)).Children[0];
            var scale = ((TransformGroup)card.RenderTransform).Children.OfType<ScaleTransform>().Single();
            PumpUntil(delegate { return card.ActualWidth > 0 && scale.ScaleX >= 0.999 && scale.ScaleY >= 0.999; }, 1700,
                "finish expanding the preview card");
            return card;
        }

        private static bool ClickOwnedFixture(IntPtr handle, Point? hitPoint = null,
            Action beforeButtonUp = null, Action afterButtonUp = null)
        {
            Point original;
            Native.Rect bounds;
            if (!Native.GetPhysicalCursorPos(out original) || !Native.GetWindowRect(handle, out bounds)) return false;
            var point = hitPoint ?? new Point((bounds.Left + bounds.Right) / 2, (bounds.Top + bounds.Bottom) / 2);
            if (Native.GetAncestor(Native.WindowFromPhysicalPoint(point), 2) != handle ||
                System.Windows.Forms.Control.MouseButtons != System.Windows.Forms.MouseButtons.None ||
                System.Windows.Forms.Control.ModifierKeys != System.Windows.Forms.Keys.None ||
                !SetPhysicalCursorPos(point.X, point.Y)) return false;
            try
            {
                Point current;
                if (Native.GetPhysicalCursorPos(out current) && current == point &&
                    Native.GetAncestor(Native.WindowFromPhysicalPoint(current), 2) == handle)
                {
                    mouse_event(2, 0, 0, 0, UIntPtr.Zero);
                    try
                    {
                        if (beforeButtonUp != null)
                        {
                            PumpFocusEvents(25);
                            beforeButtonUp();
                        }
                    }
                    finally { mouse_event(4, 0, 0, 0, UIntPtr.Zero); }
                    if (afterButtonUp != null) afterButtonUp();
                    PumpFocusEvents(100);
                    return true;
                }
                return false;
            }
            finally
            {
                Point current;
                if (Native.GetPhysicalCursorPos(out current) && current == point) SetPhysicalCursorPos(original.X, original.Y);
            }
        }

        [DllImport("user32.dll")] private static extern bool SetPhysicalCursorPos(int x, int y);
        [DllImport("user32.dll")] private static extern void mouse_event(uint flags, int dx, int dy, uint data, UIntPtr extraInfo);

        private static void SetTestForeground(IntPtr handle, string purpose)
        {
            Native.SetForegroundWindow(handle);
            PumpUntil(delegate { return Native.GetForegroundWindow() == handle; }, 1500, "set foreground to " + purpose);
            PumpFocusEvents(60);
        }

        private static void PumpFocusEvents(int milliseconds)
        {
            var elapsed = Stopwatch.StartNew();
            PumpUntil(delegate { return elapsed.ElapsedMilliseconds >= milliseconds; }, milliseconds + 600, "pump foreground events");
        }

        private static void CheckEarlyClose(string file, Rectangle anchor, Rectangle area)
        {
            if (!SystemParameters.ClientAreaAnimation) return;
            var view = PeekImageWindow.ShowContent(anchor, area, "测试预览", LocalPreviewKind.Text, null, null);
            try
            {
                IntPtr handle = view.Handle;
                PumpUntil(delegate { return view.VisibleBounds.Width > anchor.Width + 12; }, 2000, "preview expands");
                Rectangle before = view.VisibleBounds;
                view.Close();
                view.SetContent(LocalPreviewContent.Read(file, LocalPreviewKind.Text, CancellationToken.None));
                Check(view.Handle == handle && view.VisibleBounds == before, "early release reverses from the current frame");
                PumpUntil(delegate { return view.Handle == IntPtr.Zero; }, 1700, "quick release cleans up the same HWND");
                Check(!Native.IsWindowVisible(handle), "late content cannot reopen a retired preview");
            }
            finally { view.Dismiss(); }
        }

        private static IntPtr WaitForLocalWindow(PreviewSession session)
        {
            PumpUntil(delegate { return session.WindowHandle != IntPtr.Zero; }, 3000, "normal session starts without PowerToys");
            IntPtr window = session.WindowHandle;
            using (var self = Process.GetCurrentProcess())
                Check(Native.OwnedBy(window, self.Id) && session.ProcessId == 0, "local preview belongs to this process");
            return window;
        }

        private static PreviewSession Resolve(string path, Rectangle anchor, Action opened,
            ShellPreviewItem item = null, string peekExe = null, Action beforeOpening = null)
        {
            var target = new PreviewTarget {
                Point = anchor.IsEmpty ? new Point(Screen.PrimaryScreen.Bounds.Left + 15, Screen.PrimaryScreen.Bounds.Top + 15) :
                    new Point(anchor.Left + 1, anchor.Top + 1),
                ImageAnchor = anchor,
                ResolvedItem = item ?? ShellPreviewItem.FromNames(Path.GetFileName(path), path, path)
            };
            var preparation = new PreviewPreparation(target, false,
                delegate(PreviewTarget click, AutomationElement element, out SelectionIssue issue) {
                    issue = SelectionIssue.None;
                    return path;
                }, delegate { return true; });
            return PreviewSession.Resolve(target, preparation, peekExe, null, opened, beforeOpening);
        }

        private static DependencyObject Root(IntPtr handle)
        {
            HwndSource source = HwndSource.FromHwnd(handle);
            return source == null ? null : source.RootVisual;
        }

        private static T Find<T>(DependencyObject root, Func<T, bool> matches) where T : DependencyObject
        {
            if (root == null) return null;
            T typed = root as T;
            if (typed != null && matches(typed)) return typed;
            for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
            {
                T match = Find(VisualTreeHelper.GetChild(root, i), matches);
                if (match != null) return match;
            }
            return null;
        }

        private static bool ImageIs(DependencyObject root, bool red)
        {
            var image = Find<System.Windows.Controls.Image>(root, x => x.Source is BitmapSource);
            return image != null && BitmapIs((BitmapSource)image.Source, red);
        }

        private static bool BitmapIs(BitmapSource source, bool red)
        {
            var bitmap = new FormatConvertedBitmap(source, PixelFormats.Bgra32, null, 0);
            var pixel = new byte[4];
            bitmap.CopyPixels(new Int32Rect(bitmap.PixelWidth / 2, bitmap.PixelHeight / 2, 1, 1), pixel, 4, 0);
            return red ? pixel[2] > 210 && pixel[0] < 40 : pixel[0] > 210 && pixel[2] < 40;
        }

        private static LocalPreviewKind Kind(string path)
        {
            return LocalPreviewContent.Classify(path, ShellPreviewItem.FromNames(Path.GetFileName(path), path, path));
        }

        private static void Check(bool result, string purpose)
        {
            if (!result) throw new InvalidOperationException("Local preview: " + purpose);
        }

        private static void PumpUntil(Func<bool> ready, int timeout, string purpose)
        {
            var elapsed = Stopwatch.StartNew();
            while (elapsed.ElapsedMilliseconds < timeout)
            {
                System.Windows.Forms.Application.DoEvents();
                if (ready()) return;
                Thread.Sleep(5);
            }
            throw new TimeoutException("Local preview: " + purpose);
        }

        private sealed class Fixtures : IDisposable
        {
            private readonly string root = Path.Combine(Path.GetTempPath(), "trackpad-local-" + Guid.NewGuid().ToString("N"));
            internal readonly string Folder, Link, Executable, Text, Zip, Pdf, InvalidPdf, SevenZip, Binary, Media, RawImage, RawPreviewOnly, RawFallback;
            internal readonly string Word, Workbook, Slides, LegacyWord, Html, Rtf;
            private readonly string member;

            internal Fixtures()
            {
                Directory.CreateDirectory(root);
                Folder = Path.Combine(root, "sample.folder");
                Directory.CreateDirectory(Folder);
                member = Path.Combine(Folder, "test.txt");
                Link = Path.Combine(root, "sample.url");
                Executable = Path.Combine(root, "sample.exe");
                Text = Path.Combine(root, "sample.csv");
                Zip = Path.Combine(root, "sample.zip");
                Pdf = Path.Combine(root, "sample.pdf");
                InvalidPdf = Path.Combine(root, "unreadable.pdf");
                SevenZip = Path.Combine(root, "sample.7z");
                Binary = Path.Combine(root, "unknown-file");
                Media = Path.Combine(root, "sample.mp4");
                RawImage = Path.Combine(root, "embedded-camera-preview.dng");
                RawPreviewOnly = Path.Combine(root, "camera-preview-without-original-size.dng");
                RawFallback = Path.Combine(root, "missing-camera-codec.dng");
                Word = Path.Combine(root, "sample.docx");
                Workbook = Path.Combine(root, "sample.xlsx");
                Slides = Path.Combine(root, "sample.pptx");
                LegacyWord = Path.Combine(root, "legacy.doc");
                Html = Path.Combine(root, "saved.html");
                Rtf = Path.Combine(root, "memo.rtf");
                try
                {
                    File.WriteAllBytes(member, new byte[5]);
                    File.WriteAllText(Link, "[InternetShortcut]\r\nURL=https://example.invalid/\r\n", Encoding.ASCII);
                    File.Copy(typeof(Fixtures).Assembly.Location, Executable);
                    File.WriteAllText(Text, Marker + "\nA,1.0\n", new UTF8Encoding(true));
                    using (var stream = File.Create(Zip))
                    using (var zip = new ZipArchive(stream, ZipArchiveMode.Create))
                    using (var entry = zip.CreateEntry("nested/readme.txt").Open())
                        entry.Write(new byte[4], 0, 4);
                    WritePdf(Pdf);
                    File.WriteAllBytes(InvalidPdf, new byte[16]);
                    // Small actual 7z file with folder/readme.txt (four unpacked bytes).
                    File.WriteAllBytes(SevenZip, Convert.FromBase64String(
                        "N3q8ryccAARt/d7sbwAAAAAAAAAhAAAAAAAAADtl6w4BAANEQVRBAAAAgTMHrg/OP8PniCoxHVtcPWSisXH9Sa5g9W1+lCqID2xDxbyz5I9KliIPtJQb/UF9FFgj7wmBIs2J/23tBmzKRdw3uD79lswMeuDWYd2NIne/yAdY2Ca3P6v3bEeGb+whxOKfKYAXBggBCWcABwsBAAEjAwEBBV0AEAAADICGCgEZ5Q0jAAA="));
                    File.WriteAllBytes(Binary, new byte[9]);
                    File.WriteAllBytes(Media, new byte[9]);
                    WriteRawPreview(RawImage, true);
                    WriteRawPreview(RawPreviewOnly, false);
                    File.WriteAllBytes(RawFallback, new byte[24]);
                    File.WriteAllBytes(LegacyWord, new byte[16]);
                    File.WriteAllText(Html, "<html><body><h1>Saved page</h1><p>Formatted preview</p></body></html>", Encoding.UTF8);
                    File.WriteAllText(Rtf, @"{\rtf1\ansi\fs38\b Formatted memo}", Encoding.ASCII);
                    WriteOffice(Word, Workbook, Slides);
                }
                catch { Dispose(); throw; }
            }

            public void Dispose()
            {
                foreach (string file in new[] { member, Link, Executable, Text, Zip, Pdf, InvalidPdf, SevenZip, Binary, Media, RawImage, RawPreviewOnly, RawFallback,
                    Word, Workbook, Slides, LegacyWord, Html, Rtf })
                    if (File.Exists(file)) File.Delete(file);
                if (Directory.Exists(Folder)) Directory.Delete(Folder);
                if (Directory.Exists(root)) Directory.Delete(root);
            }
        }

        private static void WriteCr3Preview(string path, byte[] tiff)
        {
            // Reuse the orientation-only fixture. Its embedded JPEG starts at byte 50.
            int jpeg = tiff.Length - 50;
            using (var writer = new BinaryWriter(File.Create(path)))
            {
                Action<int> big = n => writer.Write(System.Net.IPAddress.HostToNetworkOrder(n));
                big(16); big(0x66747970); big(0x63727820); big(0);
                big(40 + tiff.Length); big(0x6d6f6f76);
                big(32 + tiff.Length); big(0x75756964);
                writer.Write(new byte[] { 0x85, 0xc0, 0xb6, 0x87, 0x82, 0x0f, 0x11, 0xe0, 0x81, 0x11, 0xf4, 0xce, 0x46, 0x2b, 0x6a, 0x48 });
                big(8 + tiff.Length); big(0x434d5431); writer.Write(tiff);
                big(56 + jpeg); big(0x75756964);
                writer.Write(new byte[] { 0xea, 0xf4, 0x2b, 0x5e, 0x1c, 0x98, 0x4b, 0x88, 0xb9, 0xfb, 0xb7, 0xdc, 0x40, 0x6e, 0x4d, 0x16 });
                writer.Write(new byte[8]); big(24 + jpeg); big(0x50525657);
                writer.Write(new byte[12]); big(jpeg); writer.Write(tiff, 50, jpeg);
            }
        }

        private static void WriteRawPreview(string file, bool includeOriginalSize, uint width = 6000, uint height = 4000)
        {
            byte[] jpeg;
            using (var image = new Bitmap(48, 32))
            using (var graphics = Graphics.FromImage(image))
            using (var buffer = new MemoryStream())
            {
                graphics.Clear(System.Drawing.Color.Red);
                image.Save(buffer, System.Drawing.Imaging.ImageFormat.Jpeg);
                jpeg = buffer.ToArray();
            }
            // Little-endian TIFF directory naming an embedded JPEG preview.
            using (var writer = new BinaryWriter(File.Create(file)))
            {
                writer.Write((ushort)0x4949);
                writer.Write((ushort)42);
                writer.Write(8u);
                writer.Write((ushort)(includeOriginalSize ? 2 : 3));
                if (!includeOriginalSize) WriteTiffEntry(writer, 274, 6);
                WriteTiffEntry(writer, 513, includeOriginalSize ? 80u : 50u);
                WriteTiffEntry(writer, 514, (uint)jpeg.Length);
                writer.Write(includeOriginalSize ? 38u : 0u);
                if (includeOriginalSize)
                {
                    // A separate CFA image directory describes the RAW raster.
                    writer.Write((ushort)3);
                    WriteTiffEntry(writer, 256, width);
                    WriteTiffEntry(writer, 257, height);
                    WriteTiffEntry(writer, 262, 32803);
                    writer.Write(0u);
                }
                writer.Write(jpeg);
            }
        }

        private static void WriteTiffEntry(BinaryWriter writer, ushort tag, uint value)
        {
            writer.Write(tag);
            writer.Write((ushort)4);
            writer.Write(1u);
            writer.Write(value);
        }

        private static void WriteOffice(string word, string workbook, string slides)
        {
            const string rs = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
            const string pack = "http://schemas.openxmlformats.org/package/2006/relationships";
            string relations = "<Relationships xmlns='" + pack + "'>";
            const string wordNs = "http://schemas.openxmlformats.org/wordprocessingml/2006/main";
            const string sheetNs = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
            const string slideNs = "http://schemas.openxmlformats.org/presentationml/2006/main";
            const string drawNs = "http://schemas.openxmlformats.org/drawingml/2006/main";
            WritePackage(word, "word/document.xml", "wordprocessingml.document.main", new[] {
                "word/document.xml", "<w:document xmlns:w='" + wordNs + "'><w:body><w:p><w:r><w:t>" +
                    WordMarker + "</w:t></w:r></w:p></w:body></w:document>"
            });
            WritePackage(workbook, "xl/workbook.xml", "spreadsheetml.sheet.main", new[] {
                "xl/workbook.xml", "<workbook xmlns='" + sheetNs + "' xmlns:r='" + rs +
                    "'><sheets><sheet name='预算表' sheetId='1' r:id='rId7'/></sheets></workbook>",
                "xl/_rels/workbook.xml.rels", relations + "<Relationship Id='rId7' Type='" + rs +
                    "/worksheet' Target='worksheets/sheet4.xml'/><Relationship Id='rId8' Type='" + rs +
                    "/sharedStrings' Target='sharedStrings.xml'/></Relationships>",
                "XL/SharedStrings.xml", "<sst xmlns='" + sheetNs + "' count='1' uniqueCount='1'><si><t>预</t><rPh><t>yu</t></rPh><t>算</t></si></sst>",
                "xl/worksheets/sheet4.xml", "<worksheet xmlns='" + sheetNs + "'><sheetData><row r='1'>" +
                    "<c r='A1' t='s'><v>0</v></c><c r='C1' t='inlineStr'><is><t>状</t><rPh><t>zhuang</t></rPh><t>态</t></is></c></row>" +
                    "<row r='2'><c r='A2'><v>12.5</v></c></row></sheetData></worksheet>"
            });
            WritePackage(slides, "ppt/presentation.xml", "presentationml.presentation.main", new[] {
                "ppt/presentation.xml", "<p:presentation xmlns:p='" + slideNs + "' xmlns:r='" + rs +
                    "'><p:sldIdLst><p:sldId id='256' r:id='rId4'/></p:sldIdLst></p:presentation>",
                "ppt/_rels/presentation.xml.rels", relations + "<Relationship Id='rId4' Type='" + rs +
                    "/slide' Target='slides/slide5.xml'/></Relationships>",
                "ppt/slides/slide5.xml", "<p:sld xmlns:p='" + slideNs + "' xmlns:a='" + drawNs +
                    "'><p:cSld><p:spTree><p:sp><p:txBody><a:p><a:r><a:t>" + SlideMarker +
                    "</a:t></a:r></a:p></p:txBody></p:sp></p:spTree></p:cSld></p:sld>"
            });
        }

        private static void WriteLargeOffice(string document, string workbook)
        {
            const string sheetNs = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
            const string documentNs = "http://schemas.openxmlformats.org/wordprocessingml/2006/main";
            const string relationshipNs = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
            const int longItems = 520;
            const int sheetPreviewRows = 60;
            string longText = new string('x', 16384);
            WritePackage(document, "word/document.xml", "wordprocessingml.document.main", zip => {
                using (var text = new StreamWriter(zip.CreateEntry("word/document.xml").Open()))
                {
                    text.Write("<w:document xmlns:w='" + documentNs + "'><w:body><w:p><w:r><w:t>" +
                        WordMarker + "</w:t></w:r></w:p>");
                    for (int i = 0; i < longItems; i++)
                        text.Write("<w:p><w:r><w:t>" + longText + "</w:t></w:r></w:p>");
                    text.Write("</w:body></w:document>");
                }
            });
            WritePackage(workbook, "xl/workbook.xml", "spreadsheetml.sheet.main", zip => {
                WritePart(zip, "xl/workbook.xml", "<workbook xmlns='" + sheetNs + "' xmlns:r='" + relationshipNs +
                    "'><sheets><sheet name='Large' sheetId='1' r:id='rId1'/></sheets></workbook>");
                WritePart(zip, "xl/_rels/workbook.xml.rels",
                    "<Relationships xmlns='http://schemas.openxmlformats.org/package/2006/relationships'>" +
                    "<Relationship Id='rId1' Type='" + relationshipNs + "/worksheet' Target='worksheets/sheet1.xml'/>" +
                    "<Relationship Id='rId2' Type='" + relationshipNs + "/sharedStrings' Target='sharedStrings.xml'/></Relationships>");
                using (var text = new StreamWriter(zip.CreateEntry("xl/worksheets/sheet1.xml").Open()))
                {
                    text.Write("<worksheet xmlns='" + sheetNs + "'><sheetData><row r='1'>" +
                        "<c r='A1' t='s'><v>0</v></c><c r='B1' t='s'><v>" + (longItems + 1) + "</v></c>" +
                        "<c r='C1' t='inlineStr'><is><t>行内值</t></is></c></row>");
                    for (int row = 2; row <= sheetPreviewRows + longItems; row++)
                    {
                        string index = row.ToString(CultureInfo.InvariantCulture);
                        text.Write("<row r='" + index + "'><c r='A" + index + "' t='inlineStr'><is><t>");
                        text.Write(row <= sheetPreviewRows ? "短单元格" : longText);
                        text.Write("</t></is></c></row>");
                    }
                    text.Write("</sheetData></worksheet>");
                }
                using (var text = new StreamWriter(zip.CreateEntry("xl/sharedStrings.xml").Open()))
                {
                    text.Write("<sst xmlns='" + sheetNs + "'><si><t>先读到的值</t></si>");
                    for (int i = 0; i < longItems; i++)
                        text.Write("<si><t>" + i + " " + longText + "</t></si>");
                    text.Write("<si><t>预算之后的值</t></si></sst>");
                }
            }, "<Override PartName='/xl/worksheets/sheet1.xml' ContentType='application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml'/>" +
               "<Override PartName='/xl/sharedStrings.xml' ContentType='application/vnd.openxmlformats-officedocument.spreadsheetml.sharedStrings+xml'/>");
        }

        private static void WritePackage(string file, string main, string type, string[] parts)
        {
            WritePackage(file, main, type, zip => {
                for (int i = 0; i < parts.Length; i += 2) WritePart(zip, parts[i], parts[i + 1]);
            });
        }

        private static void WritePackage(string file, string main, string type, Action<ZipArchive> writeParts, string extraContentTypes = "")
        {
            using (var stream = File.Create(file))
            using (var zip = new ZipArchive(stream, ZipArchiveMode.Create))
            {
                WritePart(zip, "[Content_Types].xml", "<Types xmlns='http://schemas.openxmlformats.org/package/2006/content-types'>" +
                    "<Default Extension='rels' ContentType='application/vnd.openxmlformats-package.relationships+xml'/>" +
                    "<Default Extension='xml' ContentType='application/xml'/><Override PartName='/" + main +
                    "' ContentType='application/vnd.openxmlformats-officedocument." + type + "+xml'/>" + extraContentTypes + "</Types>");
                WritePart(zip, "_rels/.rels", "<Relationships xmlns='http://schemas.openxmlformats.org/package/2006/relationships'>" +
                    "<Relationship Id='rId1' Type='http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument' Target='" +
                    main + "'/></Relationships>");
                writeParts(zip);
            }
        }

        private static void WritePart(ZipArchive zip, string name, string text)
        {
            using (var writer = new StreamWriter(zip.CreateEntry(name).Open(), new UTF8Encoding(false))) writer.Write(text);
        }

        private static void WritePdf(string file)
        {
            string red = "1 0 0 rg 0 0 180 120 re f\n";
            string blue = "0 0 1 rg 0 0 180 120 re f\n";
            string[] objects = {
                "<< /Type /Catalog /Pages 2 0 R >>",
                "<< /Type /Pages /Kids [3 0 R 4 0 R] /Count 2 >>",
                "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 180 120] /Resources << >> /Contents 5 0 R >>",
                "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 180 120] /Resources << >> /Contents 6 0 R >>",
                "<< /Length " + red.Length + " >>\nstream\n" + red + "endstream",
                "<< /Length " + blue.Length + " >>\nstream\n" + blue + "endstream"
            };
            var pdf = new StringBuilder("%PDF-1.4\n");
            var offsets = new int[objects.Length];
            for (int i = 0; i < objects.Length; i++)
            {
                offsets[i] = pdf.Length;
                pdf.Append(i + 1).Append(" 0 obj\n").Append(objects[i]).Append("\nendobj\n");
            }
            int xref = pdf.Length;
            pdf.Append("xref\n0 ").Append(objects.Length + 1).Append("\n0000000000 65535 f \n");
            foreach (int offset in offsets)
                pdf.Append(offset.ToString("D10", CultureInfo.InvariantCulture)).Append(" 00000 n \n");
            pdf.Append("trailer\n<< /Size ").Append(objects.Length + 1).Append(" /Root 1 0 R >>\nstartxref\n")
                .Append(xref).Append("\n%%EOF\n");
            File.WriteAllText(file, pdf.ToString(), Encoding.ASCII);
        }
    }
}
