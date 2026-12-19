using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using ACadSharp.IO;
using PixelSize = System.Drawing.Size;

namespace TrackpadForceClick
{
    internal sealed class DwgRaster
    {
        internal BitmapSource Image;
        internal string Footer;
        internal LocalPreviewIssue Issue;
        internal bool Partial;
    }

    internal static class LocalPreviewDwg
    {
        private const string WorkerArgument = "--trackpad-dwg-raster";
        private const int Signature = 0x31475744, LongEdge = 1800, ShortEdge = 1200;
        internal const long MaxBytes = 128L * 1024 * 1024;
        private const int LocalTimeoutMs = 20000, FooterByteLimit = 512;
        private const int WorkerMemoryMiB=2048;
        private const string JobArgument="--wait-for-job";

        internal static DwgRaster Read(string path, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (!CanRender) return Failure(LocalPreviewIssue.DwgRenderRestricted);
            using (var runtime=new PreviewPins())
            {
                var missing = CheckRuntime(runtime);
                if (missing != null) return missing;
                return ReadWorker(path,token);
            }
        }

        internal static bool CanRender { get { return StandalonePreview.CanDrawDwg; } }

        private static DwgRaster ReadWorker(string path, CancellationToken token)
        {
            var start = new ProcessStartInfo(Assembly.GetEntryAssembly().Location) {
                Arguments = WorkerArgument + " " + Preview.QuoteItemPath(path) + " " + JobArgument,
                WorkingDirectory = Environment.SystemDirectory, RedirectStandardInput = true,
                UseShellExecute = false, RedirectStandardOutput = true,
                CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden
            };
            using (var deadline = CancellationTokenSource.CreateLinkedTokenSource(token))
            using (var worker = Process.Start(start))
            {
                if (worker == null) return Failure(LocalPreviewIssue.DwgRenderFailed);
                // The child waits on stdin, so untrusted DWG data is not parsed before the job is active.
                using (var job=StartLimitedJob(worker))
                using (PreviewNetwork.WatchProcess(worker))
                using (deadline.Token.Register(delegate { Stop(worker); }))
                {
                    deadline.CancelAfter(PreviewNetwork.IsReading ? 60000 : LocalTimeoutMs);
                    try
                    {
                        worker.StandardInput.BaseStream.WriteByte(1);
                        worker.StandardInput.Close();
                        DwgRaster raster;
                        using (var input = new BinaryReader(worker.StandardOutput.BaseStream))
                            raster = ReadResult(input);
                        if (!worker.WaitForExit(1000) || worker.ExitCode != 0) return Failure(LocalPreviewIssue.DwgRenderFailed);
                        token.ThrowIfCancellationRequested();
                        return raster;
                    }
                    catch (IOException ex)
                    {
                        Debug.WriteLine(ex);
                        token.ThrowIfCancellationRequested();
                        if (deadline.IsCancellationRequested)
                            return Failure(PreviewNetwork.IsReading ? LocalPreviewIssue.NetworkTimeout : LocalPreviewIssue.DwgRenderTimeout);
                        return Failure(LocalPreviewIssue.DwgRenderFailed);
                    }
                    catch (InvalidDataException ex)
                    {
                        Debug.WriteLine(ex);
                        token.ThrowIfCancellationRequested();
                        return Failure(LocalPreviewIssue.DwgRenderFailed);
                    }
                    finally { Stop(worker); }
                }
            }
        }

        private static IDisposable StartLimitedJob(Process worker)
        {
            try { return PreviewJob.Attach(worker,WorkerMemoryMiB,true); }
            catch { Stop(worker); throw; }
        }

        internal static bool RunWorkerIfRequested(string[] args)
        {
            if (args.Length == 0 || args[0] != WorkerArgument) return false;
            bool waitForJob=args.Length==3 && args[2]==JobArgument;
            if (args.Length != 2 && !waitForJob) return true;
            var raster = Failure(LocalPreviewIssue.DwgRenderFailed);
            try
            {
                if (!CanRender) raster.Issue = LocalPreviewIssue.DwgRenderRestricted;
                else
                {
                    if (waitForJob && !PreviewJob.ReadStart(Console.OpenStandardInput())) return true;
                    using(var self=Process.GetCurrentProcess())
                    using(var ownJob=waitForJob ? null : PreviewJob.Attach(self,WorkerMemoryMiB,false))
                    using(var runtime=new PreviewPins())
                    {
                        var missing = CheckRuntime(runtime);
                        if (missing != null) raster = missing;
                        else Render(args[1], raster);
                    }
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine(ex);
                raster.Issue = WorkerFailure(ex, PreviewNetwork.IsRemote(args[1]));
            }
            try
            {
                using (var output = new BinaryWriter(Console.OpenStandardOutput()))
                    WriteResult(output, raster);
            }
            catch (IOException) { }
            return true;
        }

        internal static LocalPreviewIssue WorkerFailure(Exception error, bool remote)
        {
            if (!remote) return LocalPreviewIssue.DwgRenderFailed;
            var issue = PreviewNetwork.Issue(error);
            if (issue == LocalPreviewIssue.NetworkUnavailable || issue == LocalPreviewIssue.NetworkTimeout) return issue;

            // An ordinary parser error has no Win32 file I/O status.
            bool fileError = error is UnauthorizedAccessException || error is LocalPreviewReadException ||
                (error is IOException && ((uint)error.HResult >> 16) == 0x8007);
            return fileError && issue == LocalPreviewIssue.NetworkUnreadable ? issue : LocalPreviewIssue.DwgRenderFailed;
        }

        internal static DwgRaster CheckRuntime()
        {
            using(var pins=new PreviewPins())return CheckRuntime(pins);
        }

        private static DwgRaster CheckRuntime(PreviewPins pins)
        {
            string name=StandalonePreview.InvalidCadLibrary(StandalonePreview.Root,pins);
            return name==null ? null : new DwgRaster {
                Issue=LocalPreviewIssue.DwgRuntimeMissing, Footer="CAD 组件缺失或校验失败 "+name+"，请重新解压完整的便携包"
            };
        }

        // Run the CAD parser only in the disposable worker process.
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void Render(string path, DwgRaster result)
        {
            CancellationToken token = CancellationToken.None;
            using (var file = PreviewNetwork.OpenRead(path, FileShare.ReadWrite | FileShare.Delete))
            using (var converted = new DxfBuffer())
            {
                if (file.Length > MaxBytes) { result.Issue = LocalPreviewIssue.DwgTooLarge; return; }
                var doc = DwgReader.Read(file);
                // Read before conversion: the writer can omit TILEMODE, view mode and twist.
                CadModelView saved = null;
                if (doc.Header.ShowModelSpace)
                {
                    var active = doc.VPorts.Where(v => string.Equals(v.Name, "*ACTIVE", StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
                    if (active.Length == 1)
                    {
                        var v = active[0];
                        saved = CadModelView.Create(v.Center.X, v.Center.Y, v.ViewHeight, v.AspectRatio,
                            v.Target.X, v.Target.Y, v.Direction.X, v.Direction.Y, v.Direction.Z,
                            v.TwistAngle * 180 / Math.PI, (int)v.ViewMode);
                    }
                }
                var sheets = doc.Layouts.Where(layout => layout.IsPaperSpace).OrderBy(layout => layout.TabOrder).ToArray();
                if (sheets.Length != 0)
                {
                    var first = sheets[0];
                    double width = first.PaperWidth, height = first.PaperHeight;
                    if (((int)first.PaperRotation & 1) != 0) { double old = width; width = height; height = old; }
                    result.Footer = CadPreviewSheet.Format(sheets.Length, width, height);
                }
                DxfWriter.Write(converted, doc);
                ArraySegment<byte> bytes;
                if (!converted.TryGetBuffer(out bytes)) throw new IOException("无法读取 DWG 图元");
                using (var dxf = new MemoryStream(bytes.Array, bytes.Offset, bytes.Count, false))
                {
                    string footer;
                    var document = DxfPreviewDocument.Read(dxf, token);
                    document.SavedView = saved;
                    result.Image = DxfPreviewDrawing.Read(document, new PixelSize(LongEdge, ShortEdge), token,
                        out result.Partial, out footer, orientLimit: true);
                    if (!string.IsNullOrEmpty(footer)) result.Footer = footer;
                    result.Issue = result.Image == null ? LocalPreviewIssue.DxfNoGeometry : LocalPreviewIssue.None;
                }
            }
        }

        private static DwgRaster ReadResult(BinaryReader input)
        {
            if (input.ReadInt32() != Signature) throw new InvalidDataException("DWG 预览响应无效");
            var result = Failure((LocalPreviewIssue)input.ReadByte());
            if (!Enum.IsDefined(typeof(LocalPreviewIssue), result.Issue)) throw new InvalidDataException("无效的 CAD 状态");
            result.Partial = input.ReadBoolean();
            int footerLength = input.ReadUInt16();
            if (footerLength > FooterByteLimit) throw new InvalidDataException("DWG 版面信息超出限制");
            if (footerLength != 0) result.Footer = Encoding.UTF8.GetString(ReadBytes(input, footerLength));
            if (result.Issue != LocalPreviewIssue.None) return result;
            int width = input.ReadInt32(), height = input.ReadInt32();
            if (width < 1 || height < 1 || Math.Max(width, height) > LongEdge || Math.Min(width, height) > ShortEdge)
                throw new InvalidDataException("DWG 预览图像超出尺寸限制");
            result.Image = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32,
                null, ReadBytes(input, width * height * 4), width * 4);
            result.Image.Freeze();
            return result;
        }

        private static byte[] ReadBytes(BinaryReader input, int count)
        {
            byte[] bytes = input.ReadBytes(count);
            if (bytes.Length != count) throw new EndOfStreamException("DWG 预览响应不完整");
            return bytes;
        }

        private static void WriteResult(BinaryWriter output, DwgRaster result)
        {
            output.Write(Signature);
            output.Write((byte)result.Issue);
            output.Write(result.Partial);
            byte[] footer = Encoding.UTF8.GetBytes(result.Footer ?? string.Empty);
            if (footer.Length > FooterByteLimit) footer = new byte[0];
            output.Write((ushort)footer.Length);
            output.Write(footer);
            if (result.Image == null) return;
            var image = result.Image.Format == PixelFormats.Bgra32 ? result.Image :
                new FormatConvertedBitmap(result.Image, PixelFormats.Bgra32, null, 0);
            int stride = image.PixelWidth * 4;
            byte[] pixels = new byte[stride * image.PixelHeight];
            image.CopyPixels(pixels, stride, 0);
            output.Write(image.PixelWidth);
            output.Write(image.PixelHeight);
            output.Write(pixels);
        }

        private static DwgRaster Failure(LocalPreviewIssue issue) { return new DwgRaster { Issue = issue }; }

        private static void Stop(Process process)
        {
            try { if (!process.HasExited) process.Kill(); }
            catch (InvalidOperationException) { }
            catch (Win32Exception) { }
        }

        private sealed class DxfBuffer : MemoryStream
        {
            public override void Write(byte[] buffer, int offset, int count)
            {
                CheckLength(Position + count);
                base.Write(buffer, offset, count);
            }

            public override void WriteByte(byte value)
            {
                CheckLength(Position + 1);
                base.WriteByte(value);
            }

            public override void SetLength(long value)
            {
                CheckLength(value);
                base.SetLength(value);
            }

            private static void CheckLength(long length)
            {
                if (length > DxfPreviewDocument.FileLimit) throw new InvalidDataException("DWG 图元超出预览大小上限");
            }
        }
    }
}
