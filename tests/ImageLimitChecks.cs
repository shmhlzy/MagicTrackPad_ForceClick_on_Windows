using System;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Threading;
using System.Windows.Controls;
using System.Windows.Media.Imaging;
using Screen = System.Windows.Forms.Screen;

namespace TrackpadForceClick
{
    internal static partial class LocalPreviewChecks
    {
        internal static int RunImageLimits()
        {
            int n = 0;
            Action<bool,string> test = (ok, message) => { Check(ok,message); n++; };
            var path = Path.Combine(Path.GetTempPath(), "preview-" + Guid.NewGuid().ToString("N") + ".dng");
            var size = new Size(180,180);
            try
            {
                test(PeekImagePreviewer.FormatImageBytes(100000000).StartsWith("100 MB"), "decimal image size units");
                WriteRawPreview(path,true,16001,16000);
                var fallback = PeekImagePreviewer.DecodePreview(path,size,CancellationToken.None);
                test(fallback.EmbeddedOnly && fallback.Image != null && fallback.Image.IsFrozen &&
                    fallback.Issue == LocalPreviewIssue.None, "a high-pixel-count raw uses only its embedded JPEG");
                WriteRawPreview(path,true);
                using (var f = File.OpenWrite(path)) f.SetLength(PeekImagePreviewer.MaxFileBytes + 1);
                var largeRaw = PeekImagePreviewer.DecodePreview(path,size,CancellationToken.None);
                test(largeRaw.EmbeddedOnly && largeRaw.Image != null && BitmapIs(largeRaw.Image,true),
                    "an oversized raw can show its small embedded JPEG");
                using (var f = File.OpenWrite(path))
                {
                    // The TIFF JPEG length field is at offset 30. A large declaration is rejected.
                    f.Position = 30;
                    f.Write(BitConverter.GetBytes(24*1024*1024+1),0,4);
                }
                var refused = PeekImagePreviewer.DecodePreview(path,size,CancellationToken.None);
                test(refused.Image == null && refused.Issue == LocalPreviewIssue.ImageFileTooLarge,
                    "an oversized raw without a safe JPEG retains the file-size reason");
                string image = Path.ChangeExtension(path,".jpg");
                using (var jpg = File.Create(image)) jpg.SetLength(PeekImagePreviewer.MaxFileBytes + 1);
                try
                {
                    test(PeekImagePreviewer.DecodePreview(image,size,CancellationToken.None).Issue == LocalPreviewIssue.ImageFileTooLarge &&
                        PeekImagePreviewer.DecodeThumbnail(image,100) == null, "file length checked before decoding");
                    using (var slots = new SemaphoreSlim(1))
                    {
                        var remote = PreviewNetwork.ReadAsync(slots, ct => PeekImagePreviewer.DecodePreview(image,size,ct),
                            CancellationToken.None).GetAwaiter().GetResult();
                        test(remote.Issue == LocalPreviewIssue.ImageFileTooLarge, "network decode preserves size errors");
                    }
                    File.WriteAllBytes(image,new byte[]{ 1,2,3 });
                    var broken = PeekImagePreviewer.DecodePreview(image,size,CancellationToken.None);
                    test(broken.Issue == LocalPreviewIssue.None && broken.Image == null, "ordinary decode failure is not a size refusal");
                }
                finally { File.Delete(image); }

                var snapshot = PreviewFileAvailability.Read(path).WithIssue(LocalPreviewIssue.ImageTooManyPixels);
                var details = LocalPreviewContent.ReadCloudDetails(path,snapshot,CancellationToken.None,new Size(16001,16000));
                test(details.Issue == LocalPreviewIssue.ImageTooManyPixels && !PeekFallback.AllowsContent(details.Issue) &&
                    details.Details.Any(pair=>pair.Value.Contains("16001 × 16000")) &&
                    details.Details.Any(pair=>pair.Value.Contains("2.56 亿")), "details explain the specific limit without re-opening the body");
            }
            finally { File.Delete(path); }
            return n;
        }

        // Use actual large rasters outside the regular CI tests. The caller provides
        // 151/200/256 MP JPEGs, a 200 MP PNG, over-limit JPEG and PNG, and a padded JPEG.
        internal static void ImageLimitSmoke(string samples)
        {
            var area = Screen.PrimaryScreen.WorkingArea;
            var anchor = new Rectangle(area.Left + 80, area.Top + 80, 60, 50);
            foreach (var file in new[] { "camera.jpg", "phone.jpg", "edge.jpg", "compressed.png" })
            {
                string path = Path.Combine(samples,file);
                CheckSession(path,anchor, root => Find<System.Windows.Controls.Image>(root, item => {
                    var bitmap = item.Source as BitmapSource;
                    return bitmap != null && bitmap.PixelWidth > 300;
                }) != null && Find<TextBlock>(root, t => t.Name == "PreviewImageInformation" && t.Text.Contains("像素")) != null);
                Console.WriteLine("Full preview passed: " + file);
            }
            foreach (var file in new[] { "excess.jpg", "oversize.png", "bytes.jpg" })
            {
                string reason = file=="bytes.jpg" ? "100 MB" : "2.56 亿";
                CheckSession(Path.Combine(samples,file),anchor,root =>
                    Find<TextBlock>(root,t=>t.Name=="PreviewIssueText" && t.Text=="图片过大")!=null &&
                    Find<TextBlock>(root,t=>t.Text.Contains(reason))!=null);
                Console.WriteLine("Size notice passed: " + file);
            }
            var raw = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".dng");
            try
            {
                WriteRawPreview(raw,true);
                using (var f = File.OpenWrite(raw)) f.SetLength(PeekImagePreviewer.MaxFileBytes + 1);
                CheckSession(raw,anchor, root => ImageIs(root,true) &&
                    Find<TextBlock>(root,t=>t.Name=="PreviewImageInformation" && t.Text.Contains("仅显示内嵌图") &&
                        t.Text.Contains("6000 × 4000"))!=null);
                File.WriteAllBytes(raw,new byte[24]);
                using (var f = File.OpenWrite(raw)) f.SetLength(PeekImagePreviewer.MaxFileBytes + 1);
                CheckSession(raw,anchor,root=> Find<TextBlock>(root,t=>t.Name=="PreviewIssueText" && t.Text=="图片过大")!=null);
                Console.WriteLine("RAW preview and refusal passed.");
            }
            finally { File.Delete(raw); }
        }
    }
}
