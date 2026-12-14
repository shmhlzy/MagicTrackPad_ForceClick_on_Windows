using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Image = System.Windows.Controls.Image;
using PixelPoint = System.Drawing.Point;
using PixelSize = System.Drawing.Size;
using Screen = System.Windows.Forms.Screen;

namespace TrackpadForceClick
{
    internal static class PreviewDpiChecks
    {
        internal static int Run()
        {
            var workAreas = new[] {
                new Rectangle(0, 0, 1280, 680),
                new Rectangle(-1920, 0, 1920, 1040),
                new Rectangle(0, -1440, 2560, 1400),
                new Rectangle(1920, -2160, 3840, 2120),
                new Rectangle(-1080, -1920, 1080, 1880),
                new Rectangle(0, 0, 800, 560)
            };
            int[] scales = { 100, 125, 150, 175, 200, 225, 250, 300 };
            var pictures = new[] {
                new PixelSize(6000, 4000), new PixelSize(2160, 3840), new PixelSize(1920, 160),
                new PixelSize(144, 2800), new PixelSize(32, 32), new PixelSize(1, 16000)
            };
            LocalPreviewKind[] kinds = {
                LocalPreviewKind.Details, LocalPreviewKind.ShellItem, LocalPreviewKind.Text, LocalPreviewKind.Archive,
                LocalPreviewKind.Pdf, LocalPreviewKind.Office, LocalPreviewKind.Cad
            };
            int cases = 0;
            foreach (Rectangle area in workAreas)
            {
                foreach (int scale in scales)
                {
                    double dip = 100.0 / scale;
                    int chromeHeight = (int)Math.Ceiling((PreviewWindowLayout.ImageHeaderHeight +
                        PreviewWindowLayout.ImageFooterHeight + 2 * PreviewWindowLayout.ImageBorderThickness) / dip);
                    PixelSize limit = PeekImagePreviewer.DisplayLimit(area.Size);
                    foreach (PixelSize picture in pictures)
                    {
                        foreach (bool thumbnail in new[] { false, true })
                        {
                            PixelSize size = PreviewWindowLayout.ImageSize(picture, area.Size, dip, dip, thumbnail);
                            Rectangle placed = PreviewWindowLayout.Position(size, area);
                            string context = string.Format("image {0} in {1} at {2}%", picture, area, scale);
                            CheckCentered(placed, area, context);
                            Check(placed.Height > chromeHeight && placed.Height - chromeHeight <= limit.Height,
                                context + " leaves vertical room for the picture, title and footer");
                            Check(placed.Width * dip >= Math.Min(250, limit.Width * dip),
                                context + " reserves space for title, metadata and close control");
                            cases++;
                        }
                    }
                    foreach (LocalPreviewKind kind in kinds)
                    {
                        PixelSize size = PreviewWindowLayout.ContentSize(kind, area.Size, dip, dip);
                        Rectangle placed = PreviewWindowLayout.Position(size, area);
                        string context = string.Format("{0} in {1} at {2}%", kind, area, scale);
                        CheckCentered(placed, area, context);
                        Check(placed.Width * dip >= Math.Min(300, area.Width * dip) &&
                            placed.Height * dip >= Math.Min(240, area.Height * dip), context + " remains usable at high DPI");
                        cases++;
                    }
                }
            }
            return cases + CheckCadLayout();
        }

        private static int CheckCadLayout()
        {
            var areas = new[] { new PixelSize(1280, 680), new PixelSize(1920, 1040), new PixelSize(2560, 1400), new PixelSize(1280, 680) };
            double[] dips = { 1, 1, 0.4, 0.4 };
            var frames = new[] { MakeBitmap(1800, 1200), MakeBitmap(1200, 1800) };
            int cases = 0;
            for (int i = 0; i < areas.Length; i++)
            foreach (BitmapSource frame in frames)
            {
                PixelSize size = PreviewWindowLayout.ContentSize(LocalPreviewKind.Cad, areas[i], dips[i], dips[i]);
                var arranged = new System.Windows.Size(size.Width * dips[i], size.Height * dips[i]);
                var view = new LocalPreviewView("来自文件名的超长 CAD 图纸预览标题.dwg", null);
                var content = LocalPreviewCad.Page("高分辨率 CAD 图纸.dwg", frame, "部分图元未显示");
                content.CadFooter = "8 页 · 1189 × 841 mm";
                view.Display(content);
                view.Root.Measure(arranged);
                view.Root.Arrange(new Rect(arranged));
                view.Root.UpdateLayout();
                var image = FindNamed<Image>(view.Root, "PreviewPageImage");
                var footer = FindNamed<TextBlock>(view.Root, "PreviewFooter");
                Check(image != null && image.ActualWidth > 0 && image.ActualHeight > 0 &&
                    Math.Abs(image.ActualWidth / image.ActualHeight - (double)frame.PixelWidth / frame.PixelHeight) < 0.03,
                    "CAD preview fits a large raster with its original proportions at each simulated DPI");
                Check(footer != null && footer.Visibility == Visibility.Visible && footer.ActualHeight > 0 &&
                    footer.Text.Contains("8 页 · 1189 × 841 mm"),
                    "CAD page count and size remain visible at each simulated DPI");
                Rect available = new Rect(arranged);
                Rect picture = image.TransformToAncestor(view.Root).TransformBounds(new Rect(image.RenderSize));
                Rect metadata = footer.TransformToAncestor(view.Root).TransformBounds(new Rect(footer.RenderSize));
                available.Inflate(1, 1);
                Check(available.Contains(picture) && available.Contains(metadata) && picture.Bottom <= metadata.Top + 1,
                    "large CAD raster and footer remain within their arranged viewport");
                cases++;
            }
            return cases;
        }

        internal static void Smoke()
        {
            const string filename = "来自文件名的超长图片预览标题 01 02 03 04 05 06 07 08 09 10.jpg";
            const string information = "960 × 640 像素 · 4.92 MB (5,158,912 字节)";
            BitmapSource raster = MakeBitmap(96, 64);
            BitmapSource artwork = MakeBitmap(256, 256);
            foreach (Screen screen in Screen.AllScreens)
            {
                Rectangle area = screen.WorkingArea;
                int iconWidth = Math.Min(48, area.Width);
                int iconHeight = Math.Min(36, area.Height);
                var edge = new Rectangle(area.Right - iconWidth, area.Top, iconWidth, iconHeight);
                IntPtr foreground = Native.GetForegroundWindow();
                var image = PeekImageWindow.Show(raster, edge, area, null, true, information, filename);
                uint dpi;
                try
                {
                    dpi = CheckWindow(image, screen, edge);
                    var title = FindNamed<TextBlock>(image.Handle, "PreviewImageTitle");
                    var footer = FindNamed<TextBlock>(image.Handle, "PreviewImageInformation");
                    var close = FindNamed<Button>(image.Handle, "PreviewCloseButton");
                    Check(title != null && title.Text == filename && footer != null && footer.Text == information,
                        "the correct file name and metadata are displayed");
                    Check(close != null && !close.IsVisible, "close is hidden while the gesture is held");
                    Check(image.KeepAfterRelease(), "keep-on-release succeeds");
                    PumpUntil(delegate { return close.IsVisible && close.ActualWidth > 0; }, "show the retained close button");
                    Rectangle titleBounds = ToScreen(title);
                    Rectangle footerBounds = ToScreen(footer);
                    Rectangle closeBounds = ToScreen(close);
                    Rectangle picture = image.VisibleImageBounds;
                    Rectangle frame = image.DestinationBounds;
                    Check(!picture.IsEmpty && Inside(frame, titleBounds) && Inside(frame, footerBounds) &&
                        Inside(frame, closeBounds) && Inside(frame, picture), "title, picture, footer and close button stay on screen");
                    Check(titleBounds.Bottom <= picture.Top + 1 && footerBounds.Top >= picture.Bottom - 1 &&
                        closeBounds.Top < picture.Top && titleBounds.Right <= closeBounds.Left + 1,
                        "retained close sits on the title row without covering the file name or image");
                    Check(Math.Abs((double)picture.Width / picture.Height - 1.5) < 0.05, "picture aspect ratio survives the DPI conversion");
                    Check(Native.GetForegroundWindow() == foreground, "showing or retaining a picture does not activate it");
                    IntPtr handle = image.Handle;
                    close.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    PumpUntil(delegate { return !Native.IsWindowVisible(handle); }, "clicking the retained close button closes the picture");
                }
                finally { image.Dismiss(); }

                var start = new Rectangle(area.Left, area.Bottom - iconHeight, iconWidth, iconHeight);
                var details = PeekImageWindow.ShowContent(start, area, "文件夹预览", LocalPreviewKind.Details, null, null);
                try
                {
                    details.SetContent(new LocalPreviewContent {
                        Kind = LocalPreviewKind.Details, Title = "文件夹预览", Icon = artwork,
                        Details = new[] {
                            new KeyValuePair<string, string>("文件类型", "文件夹"),
                            new KeyValuePair<string, string>("大小", "9.01 GB (9,674,121,906 字节)"),
                            new KeyValuePair<string, string>("包含", "226 个文件，0 个文件夹")
                        }
                    });
                    Check(CheckWindow(details, screen, start) == dpi, "image and detail windows agree on their monitor DPI");
                    var thumbnail = FindNamed<Image>(details.Handle, "PreviewDetailArtwork");
                    Check(thumbnail != null && thumbnail.Source == artwork, "detail preview displays its own artwork");
                    double frameWidth = details.DestinationBounds.Width * 96.0 / dpi;
                    double frameHeight = details.DestinationBounds.Height * 96.0 / dpi;
                    double minimumArtwork = Math.Min(128, Math.Min(frameWidth * 0.35, (frameHeight - 70) * 0.48));
                    Check(thumbnail.ActualWidth >= minimumArtwork && thumbnail.ActualHeight >= minimumArtwork,
                        "details give the artwork room to grow beyond the old small icon");
                    Check(Inside(details.DestinationBounds, ToScreen(thumbnail)), "detail artwork remains within its work area");
                    Check(Native.GetForegroundWindow() == foreground, "showing a detail preview does not activate it");
                }
                finally { details.Dismiss(); }

                var cad = PeekImageWindow.ShowContent(start, area, "CAD 图纸", LocalPreviewKind.Cad, null, null);
                try
                {
                    var content = LocalPreviewCad.Page("CAD 图纸", MakeBitmap(1800, 1200), null);
                    content.CadFooter = "2 页 · 1189 × 841 mm";
                    cad.SetContent(content);
                    Check(CheckWindow(cad, screen, start) == dpi, "CAD uses the physical work area of the active display");
                    var picture = FindNamed<Image>(cad.Handle, "PreviewPageImage");
                    var footer = FindNamed<TextBlock>(cad.Handle, "PreviewFooter");
                    Check(picture != null && footer != null && footer.IsVisible &&
                        Inside(cad.DestinationBounds, ToScreen(picture)) && Inside(cad.DestinationBounds, ToScreen(footer)),
                        "CAD image and layout metadata fit the connected display");
                    Check(Native.GetForegroundWindow() == foreground, "showing a CAD preview does not activate it");
                }
                finally { cad.Dismiss(); }

                CheckCompactDetails(screen, dpi, artwork);
                Console.WriteLine("Connected display preview passed: {0}, bounds {1}, work area {2}, DPI {3} ({4}%).",
                    screen.DeviceName, screen.Bounds, area, dpi, Math.Round(dpi * 100.0 / 96));
            }
        }

        private static void CheckCompactDetails(Screen screen, uint dpi, BitmapSource artwork)
        {
            Rectangle area = screen.WorkingArea;
            var compact = new Rectangle(area.Left, area.Top,
                Math.Min(area.Width, (int)Math.Ceiling(330 * dpi / 96.0)),
                Math.Min(area.Height, (int)Math.Ceiling(210 * dpi / 96.0)));
            var origin = new Rectangle(compact.Left, compact.Top, 30, 30);
            var view = PeekImageWindow.ShowContent(origin, compact, "窄窗口文件预览", LocalPreviewKind.Details, null, null);
            try
            {
                var rows = new KeyValuePair<string, string>[10];
                for (int i = 0; i < rows.Length; i++)
                    rows[i] = new KeyValuePair<string, string>("文件属性", "用于验证窄窗口滚动的文件属性");
                view.SetContent(new LocalPreviewContent { Kind = LocalPreviewKind.Details, Icon = artwork, Details = rows });
                CheckWindow(view, screen, origin, compact);
                var thumbnail = FindNamed<Image>(view.Handle, "PreviewDetailArtwork");
                var properties = FindNamed<Grid>(view.Handle, "PreviewDetailProperties");
                var scroll = FindNamed<ScrollViewer>(view.Handle, "PreviewDetailsScroll");
                Check(thumbnail != null && properties != null && scroll != null &&
                    Grid.GetRow(thumbnail) < Grid.GetRow(properties), "a narrow detail window places artwork above the attributes");
                PumpUntil(delegate { return scroll.ScrollableHeight > 0; }, "narrow file properties remain accessible by scrolling");
                scroll.ScrollToBottom();
                PumpUntil(delegate { return scroll.VerticalOffset > 0; }, "scroll to the remaining file properties");
            }
            finally { view.Dismiss(); }
        }

        private static uint CheckWindow(PeekImageWindow view, Screen screen, Rectangle anchor, Rectangle? expectedArea = null)
        {
            PumpUntil(delegate { return view.HasRendered && view.VisibleBounds == view.DestinationBounds; },
                "settle the preview on its target display");
            CheckCentered(view.DestinationBounds, expectedArea ?? screen.WorkingArea, "runtime preview");
            IntPtr hwnd = view.Handle;
            var point = new PixelPoint(anchor.Left + anchor.Width / 2, anchor.Top + anchor.Height / 2);
            Check(MonitorFromWindow(hwnd, 2) == MonitorFromPoint(point, 2), "the preview belongs to the monitor under the original icon");
            Native.Rect nativeBounds;
            Check(Native.GetWindowRect(hwnd, out nativeBounds), "the preview publishes a physical HWND rectangle");
            Rectangle actual = Rectangle.FromLTRB(nativeBounds.Left, nativeBounds.Top, nativeBounds.Right, nativeBounds.Bottom);
            Check(Inside(screen.Bounds, actual) && actual.Contains(view.DestinationBounds),
                "the actual HWND covers the visual card without crossing monitors");
            uint dpi = GetDpiForWindow(hwnd);
            var source = HwndSource.FromHwnd(hwnd);
            Check(dpi > 0 && source != null &&
                Math.Abs(source.CompositionTarget.TransformFromDevice.M11 - 96.0 / dpi) < 0.01 &&
                Math.Abs(source.CompositionTarget.TransformFromDevice.M22 - 96.0 / dpi) < 0.01,
                "WPF and User32 agree on the physical pixels to DIP conversion");
            return dpi;
        }

        private static BitmapSource MakeBitmap(int width, int height)
        {
            byte[] data = new byte[width * height * 4];
            for (int i = 0; i < data.Length; i += 4)
            {
                data[i] = 42;
                data[i + 1] = 120;
                data[i + 2] = 216;
                data[i + 3] = 255;
            }
            BitmapSource bitmap = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, data, width * 4);
            bitmap.Freeze();
            return bitmap;
        }

        private static T FindNamed<T>(IntPtr hwnd, string name) where T : FrameworkElement
        {
            var source = HwndSource.FromHwnd(hwnd);
            return source == null ? null : FindNamed<T>(source.RootVisual, name);
        }

        private static T FindNamed<T>(DependencyObject node, string name) where T : FrameworkElement
        {
            if (node == null) return null;
            T element = node as T;
            if (element != null && element.Name == name) return element;
            for (int i = 0; i < VisualTreeHelper.GetChildrenCount(node); i++)
            {
                T child = FindNamed<T>(VisualTreeHelper.GetChild(node, i), name);
                if (child != null) return child;
            }
            return null;
        }

        private static Rectangle ToScreen(FrameworkElement element)
        {
            var first = element.PointToScreen(new System.Windows.Point(0, 0));
            var last = element.PointToScreen(new System.Windows.Point(element.ActualWidth, element.ActualHeight));
            return Rectangle.FromLTRB((int)Math.Round(first.X), (int)Math.Round(first.Y),
                (int)Math.Round(last.X), (int)Math.Round(last.Y));
        }

        private static bool Inside(Rectangle area, Rectangle part)
        {
            area.Inflate(1, 1); // Device-pixel rounding at fractional DPI.
            return part.Width > 0 && part.Height > 0 && area.Contains(part);
        }

        private static void CheckCentered(Rectangle placed, Rectangle available, string context)
        {
            Check(placed.Width > 0 && placed.Height > 0 && available.Contains(placed),
                context + " fits its work area");
            Check(Math.Abs((placed.Left - available.Left) - (available.Right - placed.Right)) <= 1 &&
                Math.Abs((placed.Top - available.Top) - (available.Bottom - placed.Bottom)) <= 1,
                context + " is centered in physical screen coordinates");
        }

        private static void PumpUntil(Func<bool> condition, string purpose)
        {
            var wait = Stopwatch.StartNew();
            while (wait.ElapsedMilliseconds < 2000)
            {
                System.Windows.Forms.Application.DoEvents();
                if (condition()) return;
                Thread.Sleep(6);
            }
            Check(false, purpose);
        }

        private static void Check(bool condition, string purpose)
        {
            if (!condition) throw new InvalidOperationException("Preview DPI: " + purpose);
        }

        [DllImport("user32.dll")] private static extern uint GetDpiForWindow(IntPtr hwnd);
        [DllImport("user32.dll")] private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint flags);
        [DllImport("user32.dll")] private static extern IntPtr MonitorFromPoint(PixelPoint point, uint flags);
    }
}
