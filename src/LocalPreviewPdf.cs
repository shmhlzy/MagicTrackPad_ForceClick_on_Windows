using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Windows.Data.Pdf;
using Windows.Storage.Streams;

namespace TrackpadForceClick
{
    internal static class LocalPreviewPdf
    {
        private const string WorkerArgument = "--trackpad-pdf-raster";
        private const int RasterSignature = 0x31504654;
        private const int WrongPassword = unchecked((int)0x8007052B);
        private const int MaximumPageEdge = 1600;
        private const int RenderTimeoutMs = 12000;
        private const int MaximumStructureProbeBytes = 4 * 1024 * 1024;

        // The WinRT PDF renderer and WPF compositor can conflict during driver
        // shutdown. Decode in a short-lived child that never creates a window.
        internal static LocalPreviewContent Read(string path, int pageIndex, Size maxPixels, CancellationToken cancellation)
        {
            cancellation.ThrowIfCancellationRequested();
            var bounds = new Size(Limit(maxPixels.Width), Limit(maxPixels.Height));
            PdfRaster raster;
            var startup = new ProcessStartInfo(Assembly.GetEntryAssembly().Location) {
                Arguments = String.Format(CultureInfo.InvariantCulture, "{0} {1} {2} {3} {4}",
                    WorkerArgument, pageIndex, bounds.Width, bounds.Height, Preview.QuoteItemPath(path)),
                UseShellExecute = false, WorkingDirectory = Environment.SystemDirectory,
                RedirectStandardOutput = true,
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden
            };
            using (var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation))
            using (var worker = Process.Start(startup))
            {
                if (worker == null) throw new IOException("无法启动 PDF 预览。");
                using (PreviewNetwork.WatchProcess(worker))
                using (deadline.Token.Register(delegate { StopWorker(worker); }))
                {
                    deadline.CancelAfter(PreviewNetwork.IsReading ? PreviewNetwork.TotalReadMs : RenderTimeoutMs);
                    try
                    {
                        using (var input = new BinaryReader(worker.StandardOutput.BaseStream))
                            raster = ReadRaster(input, bounds);
                        if (!worker.WaitForExit(750) || worker.ExitCode != 0)
                            throw new IOException("PDF 预览进程未正常结束。");
                        cancellation.ThrowIfCancellationRequested();
                    }
                    catch (Exception ex)
                    {
                        cancellation.ThrowIfCancellationRequested();
                        if (deadline.IsCancellationRequested) throw new TimeoutException("PDF 预览超时。", ex);
                        throw;
                    }
                    finally { StopWorker(worker); }
                }
            }

            var image = BitmapSource.Create(raster.Size.Width, raster.Size.Height, 96, 96,
                PixelFormats.Bgra32, null, raster.Pixels, raster.Size.Width * 4);
            image.Freeze();
            var motion = raster.PageIndex == 0 ? PeekImagePreviewer.MakeMotionPreview(image) : null;
            cancellation.ThrowIfCancellationRequested();
            return new LocalPreviewContent {
                Kind = LocalPreviewKind.Pdf,
                Title = Path.GetFileName(path),
                PageImage = image,
                MotionPageImage = motion,
                PageIndex = raster.PageIndex,
                PageCount = raster.PageCount
            };
        }

        internal static bool RunWorkerIfRequested(string[] args)
        {
            if (args.Length == 0 || args[0] != WorkerArgument) return false;
            int pageIndex, width, height;
            if (args.Length != 5 || !int.TryParse(args[1], out pageIndex) ||
                !int.TryParse(args[2], out width) || !int.TryParse(args[3], out height)) return true;

            PdfRaster raster = null;
            LocalPreviewIssue issue = LocalPreviewIssue.Unreadable;
            try
            {
                var size = new Size(Limit(width), Limit(height));
                raster = Task.Run(delegate { return RenderPage(args[4], pageIndex, size); }).GetAwaiter().GetResult();
            }
            catch (LocalPreviewReadException ex) { issue = ex.Issue; Debug.WriteLine(ex); }
            catch (Exception ex)
            {
                Debug.WriteLine(ex);
                if (PreviewNetwork.IsRemote(args[4])) issue = PreviewNetwork.Issue(ex);
            }
            try
            {
                using (var output = new BinaryWriter(Console.OpenStandardOutput()))
                {
                    output.Write(RasterSignature);
                    output.Write(raster != null);
                    if (raster != null)
                    {
                        output.Write(raster.PageIndex);
                        output.Write(raster.PageCount);
                        output.Write(raster.Size.Width);
                        output.Write(raster.Size.Height);
                        output.Write(raster.Pixels);
                    }
                    else output.Write((byte)issue);
                }
            }
            catch (IOException) { }
            return true;
        }

        private static PdfRaster ReadRaster(BinaryReader input, Size bounds)
        {
            if (input.ReadInt32() != RasterSignature)
                throw new InvalidDataException("无法读取 PDF 页面。");
            if (!input.ReadBoolean())
            {
                var issue = (LocalPreviewIssue)input.ReadByte();
                if (issue != LocalPreviewIssue.PasswordRequired && issue != LocalPreviewIssue.Damaged && !PreviewNetwork.IsNetworkIssue(issue))
                    issue = LocalPreviewIssue.Unreadable;
                throw new LocalPreviewReadException(issue, "无法读取 PDF 页面。");
            }
            int index = input.ReadInt32(), count = input.ReadInt32();
            int width = input.ReadInt32(), height = input.ReadInt32();
            if (index < 0 || index >= count || width < 1 || width > bounds.Width || height < 1 || height > bounds.Height)
                throw new InvalidDataException("PDF 页面数据无效。");
            int length = width * height * 4;
            byte[] pixels = input.ReadBytes(length);
            if (pixels.Length != length) throw new EndOfStreamException("PDF 页面图像不完整。");
            return new PdfRaster { PageIndex = index, PageCount = count, Size = new Size(width, height), Pixels = pixels };
        }

        private static void StopWorker(Process worker)
        {
            try { if (!worker.HasExited) worker.Kill(); }
            catch (InvalidOperationException) { }
            catch (Win32Exception) { }
        }

        private sealed class PdfRaster
        {
            internal int PageIndex, PageCount;
            internal Size Size;
            internal byte[] Pixels;
        }

        private static PdfRaster RenderPage(string path, int pageIndex, Size bounds)
        {
            using (var file = PreviewNetwork.OpenRead(path, FileShare.ReadWrite | FileShare.Delete))
            using (var input = file.AsRandomAccessStream())
            {
                PdfDocument document;
                try { document = PdfDocument.LoadFromStreamAsync(input).AsTask().GetAwaiter().GetResult(); }
                catch (Exception ex)
                {
                    if (ex.HResult == WrongPassword)
                        throw new LocalPreviewReadException(LocalPreviewIssue.PasswordRequired, "PDF 需要打开密码。");
                    if (HasIncompleteStructure(file))
                        throw new LocalPreviewReadException(LocalPreviewIssue.Damaged, "PDF 文件缺少结束标记。");
                    throw;
                }
                int pageCount = checked((int)document.PageCount);
                if (pageCount == 0) throw new InvalidDataException("PDF 没有可预览的页面。");
                pageIndex = Math.Max(0, Math.Min(pageIndex, pageCount - 1));

                using (var page = document.GetPage((uint)pageIndex))
                using (var raster = new InMemoryRandomAccessStream())
                {
                    Size size = FitPage(page.Size.Width, page.Size.Height, bounds);
                    var options = new PdfPageRenderOptions {
                        DestinationWidth = (uint)size.Width,
                        DestinationHeight = (uint)size.Height,
                        BitmapEncoderId = Windows.Graphics.Imaging.BitmapEncoder.BmpEncoderId
                    };
                    page.RenderToStreamAsync(raster, options).AsTask().GetAwaiter().GetResult();
                    raster.Seek(0);
                    using (var encoded = raster.AsStreamForRead())
                    {
                        // The PDF renderer's destination dimensions are in DIPs.
                        // Limit what WPF stores to the physical viewport size.
                        return CopyPagePixels(encoded, size, pageIndex, pageCount);
                    }
                }
            }
        }

        private static bool HasIncompleteStructure(FileStream file)
        {
            // Native load failures alone can also mean an I/O error or an
            // unsupported feature. Require a recognizable PDF header and an
            // exhaustive bounded check before asserting structural damage.
            try
            {
                long length = file.Length;
                if (length < 8 || length > MaximumStructureProbeBytes) return false;
                file.Position = 0;
                foreach (char value in "%PDF-")
                    if (file.ReadByte() != value) return false;
                int major = file.ReadByte();
                if ((major != '1' && major != '2') || file.ReadByte() != '.') return false;
                int minor = file.ReadByte();
                if (minor < '0' || minor > '9') return false;

                const string marker = "%%EOF";
                var buffer = new byte[4096];
                int matched = 0;
                while (file.Position < length)
                {
                    int count = file.Read(buffer, 0, (int)Math.Min(buffer.Length, length - file.Position));
                    if (count == 0) return false;
                    for (int i = 0; i < count; i++)
                    {
                        if (buffer[i] == marker[matched]) matched++;
                        else matched = buffer[i] == '%' ? (matched == 2 ? 2 : 1) : 0;
                        if (matched == marker.Length) return false;
                    }
                }
                return file.Length == length;
            }
            catch (IOException) { return false; }
            catch (UnauthorizedAccessException) { return false; }
        }

        private static PdfRaster CopyPagePixels(Stream encoded, Size size, int index, int count)
        {
            var decoded = new BitmapImage();
            decoded.BeginInit();
            decoded.StreamSource = encoded;
            decoded.CacheOption = BitmapCacheOption.OnLoad;
            decoded.DecodePixelWidth = size.Width;
            decoded.DecodePixelHeight = size.Height;
            decoded.EndInit();

            BitmapSource source = decoded.Format == PixelFormats.Bgra32 ? (BitmapSource)decoded :
                new FormatConvertedBitmap(decoded, PixelFormats.Bgra32, null, 0);
            int stride = source.PixelWidth * 4;
            byte[] pixels = new byte[stride * source.PixelHeight];
            source.CopyPixels(pixels, stride, 0);
            return new PdfRaster {
                PageIndex = index, PageCount = count,
                Size = new Size(source.PixelWidth, source.PixelHeight), Pixels = pixels
            };
        }

        private static Size FitPage(double width, double height, Size maxPixels)
        {
            if (double.IsNaN(width) || double.IsNaN(height) || double.IsInfinity(width) ||
                double.IsInfinity(height) || width <= 0 || height <= 0)
                throw new InvalidDataException("PDF 页面尺寸无效。");

            int maxWidth = maxPixels.Width, maxHeight = maxPixels.Height;
            double scale = Math.Min(maxWidth / width, maxHeight / height);
            return new Size(Math.Max(1, Math.Min(maxWidth, (int)Math.Ceiling(width * scale))),
                Math.Max(1, Math.Min(maxHeight, (int)Math.Ceiling(height * scale))));
        }

        private static int Limit(int value) { return Math.Max(1, Math.Min(value, MaximumPageEdge)); }
    }
}
