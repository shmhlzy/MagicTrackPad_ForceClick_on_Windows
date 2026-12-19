using System;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Screen = System.Windows.Forms.Screen;
using Size = System.Drawing.Size;

namespace TrackpadForceClick
{
    internal static partial class LocalPreviewChecks
    {
        internal static int RunIssues()
        {
            using (var samples = new IssueSamples())
            {
                try
                {
                    LocalPreviewPdf.Read(samples.Password, 0, new Size(320, 250), CancellationToken.None);
                    Check(false, "protected PDF must require a password");
                }
                catch (LocalPreviewReadException e)
                {
                    Check(e.Issue == LocalPreviewIssue.PasswordRequired, "PDF worker transmits the password result");
                }
                Check(PreviewIssueEvidence.Inspect(samples.Damaged, CancellationToken.None) == LocalPreviewIssue.Damaged,
                    "a truncated PNG chunk is identifiable damage");
                var thumbnail = BitmapSource.Create(1, 1, 96, 96, PixelFormats.Bgra32, null,
                    new byte[] { 180, 40, 10, 255 }, 4);
                thumbnail.Freeze();
                var damaged = LocalPreviewContent.ReadFallbackDetails(samples.Damaged, CancellationToken.None,
                    thumbnail: thumbnail);
                Check(damaged.Issue == LocalPreviewIssue.Damaged && object.ReferenceEquals(damaged.Icon, thumbnail),
                    "fallback details preserve an available thumbnail");
                var unreadable = LocalPreviewContent.ReadFallbackDetails(samples.Unreadable, CancellationToken.None);
                Check(unreadable.Issue == LocalPreviewIssue.Unreadable && !PeekFallback.AllowsContent(unreadable.Issue),
                    "unrecognized input only offers the unreadable notice");
                Check(unreadable.Details.Any(row => row.Key == "大小" && row.Value.Contains("3 字节")) &&
                    unreadable.Details.Any(row => row.Key == "修改日期"), "read failures preserve file metadata");
                var office = LocalPreviewContent.Read(samples.EmbeddedOffice, LocalPreviewKind.Office, CancellationToken.None);
                Check(office.Issue == LocalPreviewIssue.Unreadable && office.Icon != null &&
                    office.Icon.PixelWidth == 240 && office.Icon.PixelHeight == 320,
                    "Office details preserve the embedded thumbnail when the document body cannot be read");
            }
            return 6;
        }

        internal static void CaptureIssues(string output)
        {
            Directory.CreateDirectory(output);
            using (var samples = new IssueSamples())
            {
                CaptureIssue(samples.Password, "需要密码", Path.Combine(output, "needs-password.png"));
                CaptureIssue(samples.Damaged, "文件损坏", Path.Combine(output, "file-damaged.png"));
                CaptureIssue(samples.Unreadable, "无法读取", Path.Combine(output, "cannot-read.png"));
            }
            Console.WriteLine("Captured and verified three local preview windows.");
        }

        internal static void CaptureWordThumbnail(string output)
        {
            Directory.CreateDirectory(output);
            using (var samples = new IssueSamples())
                CaptureIssue(samples.EmbeddedOffice, "无法读取", Path.Combine(output, "word-embedded-thumbnail.png"), true);
        }

        private static void CaptureIssue(string path, string expected, string output, bool checkEmbeddedThumbnail = false)
        {
            Rectangle workArea = Screen.PrimaryScreen.WorkingArea;
            var anchor = new Rectangle(workArea.Left + 56, workArea.Top + 64, 48, 48);
            int opened = 0;
            var session = Resolve(path, anchor, delegate { opened++; });
            try
            {
                IntPtr handle = WaitForLocalWindow(session);
                var canvas = (Canvas)Root(handle);
                var card = (Grid)canvas.Children[0];
                var scale = (ScaleTransform)((TransformGroup)card.RenderTransform).Children[0];
                Border banner = null;
                PumpUntil(delegate
                {
                    banner = Find<Border>(card, x => x.Name == "PreviewIssueNotice");
                    var label = banner == null ? null : banner.Child as TextBlock;
                    return label != null && label.Text == expected && label.IsVisible && banner.ActualWidth > 0 &&
                        Math.Abs(scale.ScaleX - 1) < 0.0001 && Math.Abs(scale.ScaleY - 1) < 0.0001;
                }, 12000, "issue rendered on the expanded window for " + path);
                Check(opened == 1 && session.WindowHandle == handle && session.ProcessId == 0, "issue reuses the local HWND");
                Check(session.KeepAfterRelease(), "issue may stay open after release");
                var close = Find<Button>(card, x => x.Name == "PreviewCloseButton");
                var artwork = Find<System.Windows.Controls.Image>(card, x => x.Name == "PreviewDetailArtwork");
                var rows = Find<Grid>(card, x => x.Name == "PreviewDetailProperties");
                var type = Find<TextBlock>(rows, x => x.Text == "文件类型");
                Check(close != null && close.IsVisible && artwork != null && artwork.Source != null,
                    "pinned notice has its close button and artwork");
                Check(rows != null && rows.Children[0] == banner && type != null && Grid.GetRow(type) == 1 &&
                    Find<TextBlock>(rows, x => x.Text == "大小") != null &&
                    Find<TextBlock>(rows, x => x.Text == "修改日期") != null, "notice sits above file metadata");
                Check(Find<TextBox>(card, x => x.IsVisible) == null && Find<PasswordBox>(card, x => x.IsVisible) == null &&
                    Find<Button>(card, x => x.IsVisible && x.Name != "PreviewCloseButton") == null,
                    "notice leaves no password input or native Peek action");

                if (checkEmbeddedThumbnail)
                {
                    var embedded = (BitmapSource)artwork.Source;
                    Check(embedded.PixelWidth == 240 && embedded.PixelHeight == 320, "preview displays the document's thumbnail");
                }
                var marker = banner.PointToScreen(new System.Windows.Point(banner.ActualWidth - 10, banner.ActualHeight / 2));
                var background = ((SolidColorBrush)banner.Background).Color;
                var thumbnailCenter = artwork.PointToScreen(new System.Windows.Point(artwork.ActualWidth / 2, artwork.ActualHeight / 2));
                SaveDesktopCapture(handle, card, output, delegate(Bitmap capture, Rectangle bounds)
                {
                    var pixel = CapturePixel(capture, bounds, marker);
                    Check(Math.Abs(pixel.R - background.R) <= 4 && Math.Abs(pixel.G - background.G) <= 4 &&
                        Math.Abs(pixel.B - background.B) <= 4, "screen capture contains the actual notice color");
                    if (checkEmbeddedThumbnail)
                        Check(CapturePixel(capture, bounds, thumbnailCenter).ToArgb() == IssueSamples.ThumbnailBand.ToArgb(),
                            "screen capture contains the embedded thumbnail's blue table band");
                });
                session.Close();
                PumpUntil(delegate { return !Native.IsWindowVisible(handle); }, 1700, "issue window closes in place");
            }
            finally { session.Close(); }
        }

        private static void SaveDesktopCapture(IntPtr handle, Grid card, string output, Action<Bitmap, Rectangle> verify)
        {
            var topLeft = card.PointToScreen(new System.Windows.Point(0, 0));
            var bottomRight = card.PointToScreen(new System.Windows.Point(card.ActualWidth, card.ActualHeight));
            var bounds = Rectangle.FromLTRB((int)Math.Round(topLeft.X), (int)Math.Round(topLeft.Y),
                (int)Math.Round(bottomRight.X), (int)Math.Round(bottomRight.Y));
            using (var neutral = new Bitmap(bounds.Width, bounds.Height))
            {
                using (var graphics = Graphics.FromImage(neutral)) graphics.Clear(System.Drawing.Color.FromArgb(232, 236, 241));
                using (var backdrop = PeekBackdrop.Show(bounds, neutral, handle))
                {
                    Check(backdrop != null, "capture backdrop is visible under the real preview");
                    var wait = Stopwatch.StartNew();
                    PumpUntil(delegate { return wait.ElapsedMilliseconds >= 180; }, 1000, "capture desktop frame");
                    PeekBackdrop.Flush();
                    using (Bitmap capture = PeekBackdrop.Capture(bounds))
                    {
                        Check(capture != null, "screen pixels copied");
                        verify(capture, bounds);
                        capture.Save(output, ImageFormat.Png);
                    }
                }
            }
            Console.WriteLine(output);
        }

        private static System.Drawing.Color CapturePixel(Bitmap capture, Rectangle bounds, System.Windows.Point screen)
        {
            return capture.GetPixel((int)Math.Round(screen.X) - bounds.Left, (int)Math.Round(screen.Y) - bounds.Top);
        }

        private sealed class IssueSamples : IDisposable
        {
            // One-page synthetic PDF with an open password. The app receives no password.
            private const string PasswordPdf = "JVBERi0xLjQKJeLjz9MKMSAwIG9iago8PCAvVHlwZSAvQ2F0YWxvZyAvUGFnZXMgMiAwIFIgPj4KZW5kb2JqCjIgMCBvYmoKPDwgL1R5cGUgL1BhZ2VzIC9Db3VudCAxIC9LaWRzIFszIDAgUl0gPj4KZW5kb2JqCjMgMCBvYmoKPDwgL1R5cGUgL1BhZ2UgL1BhcmVudCAyIDAgUiAvTWVkaWFCb3ggWzAgMCA4MCA2MF0gL0NvbnRlbnRzIDQgMCBSID4+CmVuZG9iago0IDAgb2JqCjw8IC9MZW5ndGggMjQgPj4Kc3RyZWFtCgNRK+euYzudSnl83mAeBpfBb9vo3lyqBQplbmRzdHJlYW0KZW5kb2JqCjUgMCBvYmoKPDwgL0ZpbHRlciAvU3RhbmRhcmQgL1YgMSAvUiAyIC9PIDxhNWQ3ZWYyMmMzZDM4ZmU2Nzc5MDYwZmU0YTQ3ZGZmMTdmZmQzNTE2ZmI0YTIyODg1Nzc5MmQyOGNkNWNkMTBjPiAvVSA8NzE1MGQxN2I1YTUzYjFhNTYzMTkwMjIzM2ZlYmQ1MDYxMjQ3NTU5ZjFmZWJlYWQ2ZTIxMzMyMjI0N2U0YjRiZj4gL1AgLTQgPj4KZW5kb2JqCnhyZWYKMCA2CjAwMDAwMDAwMDAgNjU1MzUgZiAKMDAwMDAwMDAxNSAwMDAwMCBuIAowMDAwMDAwMDY0IDAwMDAwIG4gCjAwMDAwMDAxMjEgMDAwMDAgbiAKMDAwMDAwMDIwNiAwMDAwMCBuIAowMDAwMDAwMjgwIDAwMDAwIG4gCnRyYWlsZXIKPDwgL1NpemUgNiAvUm9vdCAxIDAgUiAvRW5jcnlwdCA1IDAgUiAvSUQgWzw2NDVmMjk2N2YwYmNhZWI3YjZhZjcwZDE2NmY1OTBjMj48NjQ1ZjI5NjdmMGJjYWViN2I2YWY3MGQxNjZmNTkwYzI+XSA+PgpzdGFydHhyZWYKNDc1CiUlRU9GCg==";
            private readonly string root = Path.Combine(Path.GetTempPath(), "trackpad-preview-issues-" + Guid.NewGuid().ToString("N"));
            internal readonly string Password, Damaged, Unreadable, EmbeddedOffice;
            internal static readonly System.Drawing.Color ThumbnailBand = System.Drawing.Color.FromArgb(204, 225, 250);

            internal IssueSamples()
            {
                Directory.CreateDirectory(root);
                Password = Path.Combine(root, "加密文档.pdf");
                Damaged = Path.Combine(root, "截断的图片.png");
                Unreadable = Path.Combine(root, "读取失败样本.txt");
                EmbeddedOffice = Path.Combine(root, "带内嵌缩略图的文档.docx");
                try
                {
                    File.WriteAllBytes(Password, Convert.FromBase64String(PasswordPdf));
                    using (var bitmap = new Bitmap(48, 32))
                    using (var stream = new MemoryStream())
                    {
                        bitmap.Save(stream, ImageFormat.Png);
                        byte[] bytes = stream.ToArray();
                        // Keep the PNG signature and the start of its real IHDR chunk.
                        File.WriteAllBytes(Damaged, bytes.Take(24).ToArray());
                    }
                    File.WriteAllBytes(Unreadable, new byte[] { 0x61, 0, 0x62 });
                    using (var file = File.Create(EmbeddedOffice))
                    using (var archive = new ZipArchive(file, ZipArchiveMode.Create))
                    {
                        var xml = Encoding.UTF8.GetBytes("<document><body");
                        using (var main = archive.CreateEntry("word/document.xml").Open()) main.Write(xml, 0, xml.Length);
                        using (var entry = archive.CreateEntry("docProps/thumbnail.png").Open()) WriteThumbnail(entry);
                    }
                }
                catch { Dispose(); throw; }
            }

            private static void WriteThumbnail(Stream output)
            {
                using (var paper = new Bitmap(240, 320))
                using (var drawing = Graphics.FromImage(paper))
                using (var titleFont = new Font("Microsoft YaHei UI", 17, System.Drawing.FontStyle.Bold, GraphicsUnit.Pixel))
                using (var textFont = new Font("Microsoft YaHei UI", 11, System.Drawing.FontStyle.Regular, GraphicsUnit.Pixel))
                using (var ink = new SolidBrush(System.Drawing.Color.FromArgb(37, 69, 103)))
                using (var tableBand = new SolidBrush(ThumbnailBand))
                using (var grid = new System.Drawing.Pen(System.Drawing.Color.FromArgb(153, 181, 212)))
                {
                    drawing.Clear(System.Drawing.Color.White);
                    drawing.DrawRectangle(grid, 0, 0, 239, 319);
                    drawing.FillRectangle(ink, 24, 24, 32, 4);
                    drawing.DrawString("设备维护记录", titleFont, ink, 24, 42);
                    drawing.DrawString("例行检查  /  维护组", textFont, ink, 24, 79);
                    drawing.FillRectangle(tableBand, 24, 132, 192, 49);
                    drawing.DrawString("检查项目             状态", textFont, ink, 28, 139);
                    for (int row = 0; row <= 4; row++) drawing.DrawLine(grid, 24, 132 + row * 32, 215, 132 + row * 32);
                    drawing.DrawLine(grid, 24, 132, 24, 260);
                    drawing.DrawLine(grid, 215, 132, 215, 260);
                    drawing.DrawString("接线                 正常", textFont, ink, 28, 184);
                    drawing.DrawString("外观                 正常", textFont, ink, 28, 218);
                    paper.Save(output, ImageFormat.Png);
                }
            }

            public void Dispose()
            {
                foreach (string path in new[] { Password, Damaged, Unreadable, EmbeddedOffice })
                    File.Delete(path);
                Directory.Delete(root);
            }
        }
    }
}
