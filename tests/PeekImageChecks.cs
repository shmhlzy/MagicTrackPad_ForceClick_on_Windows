using System;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Threading;
using System.Windows.Automation;
using System.Windows.Forms;
using System.Windows.Interop;
using System.Windows.Media.Imaging;
using VisualTreeHelper = System.Windows.Media.VisualTreeHelper;

namespace TrackpadForceClick
{
    internal static class PeekImageChecks
    {
        private const int FixtureWidth = 960;
        private const int FixtureHeight = 720;

        internal static int Run()
        {
            string file = WriteFixture();
            try
            {
                var image = PeekImagePreviewer.Decode(file, new Size(180, 180));
                Check(image != null && image.IsFrozen, "decoded PNG can cross from the decode worker to the UI thread");
                Check(image.PixelWidth <= 180 && image.PixelHeight <= 180 && image.PixelWidth > 0 && image.PixelHeight > 0,
                    "decode honors the physical pixel limit");
                Check(Math.Abs(image.PixelWidth * 3 - image.PixelHeight * 4) <= 4, "image keeps its aspect ratio");
                string metadata = PeekImagePreviewer.ReadFileInformation(file);
                Check(metadata.Contains("960 × 720") && metadata.Contains(LocalPreviewContent.FormatSize(new FileInfo(file).Length)),
                    "information uses the original pixel size and actual file bytes");
                using (File.Open(file, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) { }
                File.WriteAllText(file, "Invalid PNG fixture");
                Check(PeekImagePreviewer.Decode(file, new Size(180, 180)) == null, "a corrupt image does not produce pixels");
                string damaged = PeekImagePreviewer.ReadFileInformation(file);
                Check(!damaged.Contains("960 × 720") && damaged.Contains(LocalPreviewContent.FormatSize(new FileInfo(file).Length)),
                    "unknown dimensions leave the valid file size available");
                return 7;
            }
            finally { File.Delete(file); }
        }

        internal static void Smoke()
        {
            string file = WriteFixture();
            try
            {
                Rectangle monitor = Screen.PrimaryScreen.WorkingArea;
                var area = new Rectangle(monitor.Right - Math.Min(500, monitor.Width), monitor.Bottom - Math.Min(390, monitor.Height),
                    Math.Min(500, monitor.Width), Math.Min(390, monitor.Height));
                var anchor = new Rectangle(area.Left + 26, area.Top + 30, 40, 30);
                var image = PeekImagePreviewer.Decode(file, area.Size);
                Check(image != null, "the smoke fixture can be decoded");
                bool animations = System.Windows.SystemParameters.ClientAreaAnimation;
                foreach (bool earlyRelease in animations ? new[] { false, true } : new[] { false })
                {
                    int closed = 0;
                    IntPtr foreground = Native.GetForegroundWindow();
                    var view = PeekImageWindow.Show(image, anchor, area, delegate { closed++; });
                    Check(view != null, "the image transition window can open");
                    try
                    {
                        IntPtr hwnd = view.Handle;
                        Check(hwnd != IntPtr.Zero && Native.IsWindowVisible(hwnd), "a real top-level window is visible");
                        if (animations) Check(IsNear(view.VisibleBounds, anchor), "the first rectangle matches the file thumbnail");
                        Check(Native.GetForegroundWindow() == foreground, "opening the preview leaves focus in the original window");

                        Rectangle previous = anchor;
                        int frames = 0;
                        PumpUntil(delegate {
                            Rectangle frame = view.VisibleBounds;
                            if (frame != previous) { frames++; previous = frame; }
                            return earlyRelease ? frame.Width >= 75 : frame.Width >= 175;
                        }, 1500, "opening reaches an expanded rectangle");
                        if (!earlyRelease) PumpFor(350);
                        Check(frames >= 1, "the animation visits an expanded rectangle");
                        Rectangle releasedAt = view.VisibleBounds;
                        Check(area.Contains(releasedAt) && !IsNear(releasedAt, anchor), "the expanded preview stays within the monitor area");
                        if (!earlyRelease)
                        {
                            Check(releasedAt.Width > 2 * anchor.Width, "a held preview remains expanded");
                            PumpUntil(delegate { return IsFixturePainted(view.VisibleImageBounds); }, 600,
                                "the desktop compositor paints the expected pixels in the expanded preview");
                            view.SetImageInformation("960 × 720 像素 · 1 KB");
                            PumpUntil(delegate { return InformationText(hwnd) == "960 × 720 像素 · 1 KB"; }, 700,
                                "the framed image presents the updated metadata footer");
                            Check(view.Handle == hwnd && view.VisibleBounds == releasedAt,
                                "the footer update does not move or recreate the window");
                        }
                        view.Close();
                        Check(IsNear(view.VisibleBounds, releasedAt), "release starts from the currently displayed rectangle");

                        Rectangle closest = releasedAt;
                        bool sawIntermediateCloseFrame = false;
                        PumpUntil(delegate {
                            Rectangle frame = view.VisibleBounds;
                            if (frame.Width >= anchor.Width && frame.Width < closest.Width) closest = frame;
                            if (frame.Width < releasedAt.Width && frame.Width > anchor.Width) sawIntermediateCloseFrame = true;
                            return closed != 0;
                        }, 1500, "release finishes the reverse animation");
                        if (animations)
                            Check(sawIntermediateCloseFrame && IsNear(closest, anchor, 12), "closing draws an intermediate frame before returning to the thumbnail");
                        Check(closed == 1 && !Native.IsWindowVisible(hwnd), "the transition window is hidden and disposed after release");
                    }
                    finally { view.Dismiss(); }
                }

                CheckSession(file, anchor);
                CheckRetainedImageHeader(image, anchor, area);
                CheckProgressiveSession(file, anchor, area, image, false);
                CheckProgressiveSession(file, anchor, area, image, true);
                CheckSlowThumbnail(file, anchor, area, image);
                CheckColdImage(file, anchor, area, image);
                if (animations) CheckStalledOpening(anchor, area, image);
                Console.WriteLine("Progressive image smoke passed: thumbnail first, same-window refinement, release cancellation, and clear image independent of a slow thumbnail.");
                Console.WriteLine(animations
                    ? "Image Peek smoke passed: desktop paint, full expansion, early reversal, physical-release session dispatch, and no focus change."
                    : "Image Peek smoke passed with Windows animations disabled: desktop paint, window lifecycle, physical-release session dispatch, and no focus change.");
            }
            finally { File.Delete(file); }
        }

        private static void CheckSession(string file, Rectangle anchor)
        {
            var target = new PreviewTarget { Point = new Point(anchor.X + anchor.Width / 2, anchor.Y + anchor.Height / 2),
                ImageAnchor = anchor, ResolvedItem = ShellPreviewItem.FromNames(Path.GetFileName(file), file, file) };
            var prepared = new PreviewPreparation(target, false, delegate(PreviewTarget t, AutomationElement e, out SelectionIssue issue) {
                issue = SelectionIssue.None;
                return file;
            }, delegate { return true; });
            var gesture = new Gesture();
            var press = new PadFrame { Device = new IntPtr(1), Count = 1, Valid = true, Button = true, Id = 1,
                ReportedSlots = 1, Pressure = 70 };
            Check(gesture.UpdateAt(press, 160, 18, target.Point.X, target.Point.Y, 0) == GestureAction.Down, "press begins a physical click");
            press.Pressure = 175;
            Check(gesture.UpdateAt(press, 160, 18, target.Point.X, target.Point.Y, 50) == GestureAction.Deep, "stage two requests preview");
            int opened = 0;
            var session = PreviewSession.Resolve(target, prepared, null, null, delegate { opened++; });
            try
            {
                PumpUntil(delegate { return opened != 0 && session.WindowHandle != IntPtr.Zero; }, 2500, "image selection dispatches a preview without launching external Peek");
                IntPtr window = session.WindowHandle;
                Check(opened == 1 && Native.OwnedBy(window, Process.GetCurrentProcess().Id), "the session uses the in-process image route");
                PumpUntil(delegate {
                    string footer = InformationText(window);
                    return footer.Contains("960 × 720") && footer.Contains(LocalPreviewContent.FormatSize(new FileInfo(file).Length));
                }, 2000, "the normal image session populates its own footer with original dimensions and file size");
                var title = WindowElement<System.Windows.Controls.TextBlock>(window, "PreviewImageTitle");
                Check(title != null && title.Text == Path.GetFileName(file), "image title includes the actual filename and extension");
                press.Pressure = 0;
                press.Button = false;
                Check(gesture.UpdateAt(press, 160, 18, target.Point.X, target.Point.Y, 650) == GestureAction.Up, "physical release requests preview close");
                session.Close();
                PumpUntil(delegate { return !Native.IsWindowVisible(window); }, 1500, "physical release tears down the session window");
            }
            finally { session.Close(); }
        }

        private static void CheckRetainedImageHeader(BitmapSource image, Rectangle anchor, Rectangle area)
        {
            const string filename = "保留预览 文件名.jpg";
            var view = PeekImageWindow.Show(image, anchor, area, null, title: filename);
            try
            {
                IntPtr window = view.Handle;
                PumpUntil(delegate { return view.VisibleBounds == view.DestinationBounds; }, 1500, "the framed image expands");
                var title = WindowElement<System.Windows.Controls.TextBlock>(window, "PreviewImageTitle");
                var close = WindowElement<System.Windows.Controls.Button>(window, "PreviewCloseButton");
                Check(title != null && title.Text == filename && close != null && !close.IsVisible,
                    "filename appears in the header and the close control is hidden while held");
                Rectangle settled = view.VisibleBounds;
                Check(view.KeepAfterRelease(), "the image can be retained after release");
                PumpUntil(delegate { return close.IsVisible && close.ActualHeight > 0; }, 700, "retaining exposes the close button");
                var titlePoint = title.PointToScreen(new System.Windows.Point(0, 0));
                var closePoint = close.PointToScreen(new System.Windows.Point(0, 0));
                Check(closePoint.X > titlePoint.X && Math.Abs(closePoint.Y - titlePoint.Y) < close.ActualHeight * 3 &&
                    view.Handle == window && view.VisibleBounds == settled, "the close button is in the title row and retains the same bounds");
                close.RaiseEvent(new System.Windows.RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
                PumpUntil(delegate { return !Native.IsWindowVisible(window); }, 1500, "the retained preview closes through its title button");
            }
            finally { view.Dismiss(); }
        }

        private static void CheckProgressiveSession(string file, Rectangle anchor, Rectangle area, BitmapSource clearImage,
            bool releaseBeforeRefining)
        {
            var thumbnail = MakeThumbnail();
            using (var finishDecode = new ManualResetEventSlim())
            using (var decoded = new ManualResetEventSlim())
            {
                int opened = 0;
                var session = StartProgressiveSession(file, anchor, area, delegate { return thumbnail; }, delegate {
                    if (!finishDecode.Wait(3500)) return null;
                    decoded.Set();
                    return clearImage;
                }, delegate { opened++; });
                try
                {
                    PumpUntil(delegate { return session.WindowHandle != IntPtr.Zero; }, 1500,
                        "the preview opens before the clear image can return");
                    IntPtr window = session.WindowHandle;
                    PumpUntil(delegate { return IsPreviewCenterPainted(area, Color.Magenta); }, 1500,
                        "the real desktop compositor shows the thumbnail while the clear image is blocked");
                    Check(opened == 1 && !decoded.IsSet, "the thumbnail opens the session without the clear decode");
                    if (releaseBeforeRefining)
                    {
                        session.Close();
                        finishDecode.Set();
                        PumpUntil(delegate { return decoded.IsSet && !Native.IsWindowVisible(window); }, 1500,
                            "release dismisses the thumbnail even when the clear result arrives");
                        PumpFor(100);
                        Check(session.WindowHandle == IntPtr.Zero && opened == 1, "a late clear image cannot reopen the released session");
                    }
                    else
                    {
                        Native.Rect before;
                        Check(Native.GetWindowRect(window, out before), "the thumbnail has a real screen rectangle");
                        finishDecode.Set();
                        PumpUntil(delegate { return IsPreviewCenterPainted(area, Color.DarkSlateBlue); }, 1500,
                            "the clear image reaches the desktop");
                        Native.Rect after;
                        Check(session.WindowHandle == window && opened == 1 && Native.GetWindowRect(window, out after)
                            && before.Left == after.Left && before.Top == after.Top && before.Right == after.Right && before.Bottom == after.Bottom,
                            "refinement preserves the same preview window and its bounds");
                    }
                }
                finally
                {
                    finishDecode.Set();
                    CloseProgressiveTest(session);
                }
            }
        }

        private static void CheckSlowThumbnail(string file, Rectangle anchor, Rectangle area, BitmapSource clearImage)
        {
            var thumbnail = MakeThumbnail();
            using (var finishLookup = new ManualResetEventSlim())
            using (var lookedUp = new ManualResetEventSlim())
            {
                int opened = 0;
                var session = StartProgressiveSession(file, anchor, area, delegate {
                    if (!finishLookup.Wait(3500)) return null;
                    lookedUp.Set();
                    return thumbnail;
                }, delegate { return clearImage; }, delegate { opened++; });
                try
                {
                    PumpUntil(delegate { return session.WindowHandle != IntPtr.Zero && IsPreviewCenterPainted(area, Color.DarkSlateBlue); },
                        1500, "a slow thumbnail lookup does not delay presentation of the clear image");
                    IntPtr window = session.WindowHandle;
                    Check(opened == 1 && !lookedUp.IsSet, "the clear image opens before the thumbnail lookup completes");
                    finishLookup.Set();
                    PumpUntil(delegate { return lookedUp.IsSet; }, 1000, "the thumbnail lookup returns");
                    PumpFor(100);
                    Check(session.WindowHandle == window && opened == 1 && IsPreviewCenterPainted(area, Color.DarkSlateBlue),
                        "a late thumbnail does not replace a clear picture");
                }
                finally
                {
                    finishLookup.Set();
                    CloseProgressiveTest(session);
                }
            }
        }

        private static void CheckColdImage(string file, Rectangle anchor, Rectangle area, BitmapSource clearImage)
        {
            using (var finishReads = new ManualResetEventSlim())
            using (var thumbnailDone = new ManualResetEventSlim())
            using (var decodeDone = new ManualResetEventSlim())
            {
                int opened = 0;
                var session = StartProgressiveSession(file, anchor, area, delegate {
                    finishReads.Wait(3500);
                    thumbnailDone.Set();
                    return null;
                }, delegate {
                    if (!finishReads.Wait(3500)) return null;
                    decodeDone.Set();
                    return clearImage;
                }, delegate { opened++; });
                try
                {
                    PumpUntil(delegate { return session.WindowHandle != IntPtr.Zero; }, 1200,
                        "cold preview opens while both image reads are blocked");
                    IntPtr window = session.WindowHandle;
                    Check(opened == 1 && !thumbnailDone.IsSet && !decodeDone.IsSet,
                        "the neutral preview card opens before either bitmap is ready");
                    Check(!IsPreviewCenterPainted(area, Color.DarkSlateBlue), "no clear pixels are present before decode");
                    finishReads.Set();
                    PumpUntil(delegate { return thumbnailDone.IsSet && decodeDone.IsSet && IsPreviewCenterPainted(area, Color.DarkSlateBlue); },
                        2000, "the cold preview is refined when the clear image arrives");
                    Check(session.WindowHandle == window && opened == 1, "the cold preview refines without reopening");
                }
                finally
                {
                    finishReads.Set();
                    CloseProgressiveTest(session);
                }
            }
        }

        private static void CheckStalledOpening(Rectangle anchor, Rectangle area, BitmapSource clearImage)
        {
            var view = PeekImageWindow.Show(MakeThumbnail(), anchor, area, null, true);
            try
            {
                int finalWidth = view.DestinationBounds.Width;
                PumpUntil(delegate { return view.HasRendered; }, 1000, "the opening animation has submitted its first frame");
                Rectangle before = view.VisibleBounds;
                Check(before.Width < finalWidth / 2, "the opening still starts near the thumbnail");

                Thread.Sleep(300);
                view.UpgradeImage(clearImage);
                PumpUntil(delegate { return view.VisibleBounds.Width > before.Width; }, 1000,
                    "the animation resumes after a long pause in rendering");
                Check(view.VisibleBounds.Width < finalWidth * 3 / 4, "a long frame cannot consume the rest of the zoom");
                Check(!IsPreviewCenterPainted(area, Color.DarkSlateBlue), "a ready clear bitmap does not skip or interrupt the zoom");

                PumpUntil(delegate { return view.VisibleBounds.Width == finalWidth && IsPreviewCenterPainted(area, Color.DarkSlateBlue); },
                    1800, "the clear bitmap appears after the zoom reaches its final size");
            }
            finally { view.Dismiss(); }
        }

        private static PreviewSession StartProgressiveSession(string file, Rectangle anchor, Rectangle area,
            Func<BitmapSource> readThumbnail, Func<BitmapSource> decodeImage, Action onOpening)
        {
            var target = new PreviewTarget { Point = new Point(anchor.X + anchor.Width / 2, anchor.Y + anchor.Height / 2),
                ImageAnchor = anchor };
            var prepared = new PreviewPreparation(target, false, delegate(PreviewTarget t, AutomationElement e, out SelectionIssue issue) {
                issue = SelectionIssue.None;
                return file;
            }, delegate { return true; });
            var session = new PreviewSession(null, null, onOpening);
            session.StartSelection(target, prepared, delegate {
                session.QueueImagePreview(anchor, area, readThumbnail, decodeImage);
            });
            return session;
        }

        private static void CloseProgressiveTest(PreviewSession session)
        {
            IntPtr window = session.WindowHandle;
            session.Close();
            if (window != IntPtr.Zero)
                PumpUntil(delegate { return !Native.IsWindowVisible(window); }, 1500, "the progressive preview closes");
        }

        private static BitmapSource MakeThumbnail()
        {
            const int width = 40, height = 30, stride = width * 4;
            var pixels = new byte[height * stride];
            for (int i = 0; i < pixels.Length; i += 4)
            {
                pixels[i] = Color.Magenta.B;
                pixels[i + 1] = Color.Magenta.G;
                pixels[i + 2] = Color.Magenta.R;
                pixels[i + 3] = Color.Magenta.A;
            }
            var thumbnail = BitmapSource.Create(width, height, 96, 96,
                System.Windows.Media.PixelFormats.Bgra32, null, pixels, stride);
            thumbnail.Freeze();
            return thumbnail;
        }

        private static bool IsPreviewCenterPainted(Rectangle area, Color expected)
        {
            using (var pixel = new Bitmap(1, 1))
            using (var capture = Graphics.FromImage(pixel))
                return MatchPixel(capture, pixel, area, FixtureWidth / 2, FixtureHeight / 2, expected);
        }

        private static string InformationText(IntPtr window)
        {
            var information = WindowElement<System.Windows.Controls.TextBlock>(window, "PreviewImageInformation");
            return information == null ? string.Empty : information.Text;
        }

        private static T WindowElement<T>(IntPtr window, string name) where T : System.Windows.FrameworkElement
        {
            var source = HwndSource.FromHwnd(window);
            return source == null ? null : FindNamedElement<T>(source.RootVisual, name);
        }

        private static T FindNamedElement<T>(System.Windows.DependencyObject visual, string name) where T : System.Windows.FrameworkElement
        {
            if (visual == null) return null;
            var element = visual as T;
            if (element != null && element.Name == name) return element;
            for (int i = 0; i < VisualTreeHelper.GetChildrenCount(visual); i++)
            {
                T found = FindNamedElement<T>(VisualTreeHelper.GetChild(visual, i), name);
                if (found != null) return found;
            }
            return null;
        }

        private static bool IsNear(Rectangle actual, Rectangle expected, int tolerance = 2)
        {
            return Math.Abs(actual.Left - expected.Left) <= tolerance && Math.Abs(actual.Top - expected.Top) <= tolerance &&
                Math.Abs(actual.Right - expected.Right) <= tolerance && Math.Abs(actual.Bottom - expected.Bottom) <= tolerance;
        }

        private static bool IsFixturePainted(Rectangle bounds)
        {
            using (var pixel = new Bitmap(1, 1))
            using (var capture = Graphics.FromImage(pixel))
            {
                return MatchPixel(capture, pixel, bounds, 200, 140, Color.Gold) &&
                       MatchPixel(capture, pixel, bounds, 480, 360, Color.DarkSlateBlue) &&
                       MatchPixel(capture, pixel, bounds, 670, 470, Color.Turquoise);
            }
        }

        private static bool MatchPixel(Graphics capture, Bitmap pixel, Rectangle bounds, int fixtureX, int fixtureY, Color expected)
        {
            int x = bounds.Left + bounds.Width * fixtureX / FixtureWidth;
            int y = bounds.Top + bounds.Height * fixtureY / FixtureHeight;
            capture.CopyFromScreen(x, y, 0, 0, pixel.Size);
            Color actual = pixel.GetPixel(0, 0);
            return Math.Abs(actual.R - expected.R) <= 20 && Math.Abs(actual.G - expected.G) <= 20 && Math.Abs(actual.B - expected.B) <= 20;
        }

        private static void PumpUntil(Func<bool> ready, int timeoutMs, string expectation)
        {
            var wait = Stopwatch.StartNew();
            while (!ready() && wait.ElapsedMilliseconds < timeoutMs)
            {
                Application.DoEvents();
                Thread.Sleep(4);
            }
            Check(ready(), expectation);
        }

        private static void PumpFor(int durationMs)
        {
            var wait = Stopwatch.StartNew();
            while (wait.ElapsedMilliseconds < durationMs)
            {
                Application.DoEvents();
                Thread.Sleep(4);
            }
        }

        private static string WriteFixture()
        {
            string path = Path.Combine(Path.GetTempPath(), "TrackpadForceClick-image-" + Guid.NewGuid().ToString("N") + ".png");
            using (var image = new Bitmap(FixtureWidth, FixtureHeight))
            using (var canvas = Graphics.FromImage(image))
            {
                canvas.Clear(Color.DarkSlateBlue);
                canvas.FillRectangle(Brushes.Gold, 40, 40, 333, 211);
                canvas.FillEllipse(Brushes.Turquoise, 530, 340, 280, 260);
                image.Save(path, ImageFormat.Png);
            }
            return path;
        }

        private static void Check(bool passed, string expectation)
        {
            if (!passed) throw new InvalidOperationException("Image Peek: " + expectation);
        }
    }
}
