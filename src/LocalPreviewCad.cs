using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using PixelSize = System.Drawing.Size;

namespace TrackpadForceClick
{
    internal static class LocalPreviewCad
    {
        internal const int ImageByteLimit = 16 * 1024 * 1024;
        internal const int MaxPreviewEdge = 2048;
        private static readonly byte[] DwgPreviewStart = {
            0x1F, 0x25, 0x6D, 0x07, 0xD4, 0x36, 0x28, 0x28, 0x9D, 0x57, 0xCA, 0x3F, 0x9D, 0x44, 0x10, 0x2B
        };

        internal static bool IsDwg(string path)
        {
            string extension = Path.GetExtension(path);
            return string.Equals(extension, ".dwg", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(extension, ".dwt", StringComparison.OrdinalIgnoreCase);
        }

        internal static LocalPreviewContent Read(string path, int page, PixelSize limit, CancellationToken token,
            Action<LocalPreviewContent> firstFrame = null)
        {
            string title = Path.GetFileName(path);
            string extension = Path.GetExtension(path).ToLowerInvariant();
            if (IsDwg(path)) return ReadDwg(path, title, limit, token, firstFrame);
            return PreviewSta.Draw(token, ct => Draw(path, title, extension, page, limit, ct));
        }

        private static LocalPreviewContent Draw(string path, string title, string extension, int page, PixelSize limit, CancellationToken token)
        {
            using (var file = PreviewNetwork.OpenRead(path, FileShare.ReadWrite | FileShare.Delete))
            {
                token.ThrowIfCancellationRequested();
                switch (extension)
                {
                    case ".dxf":
                        bool partial;
                        string footer;
                        var drawing = DxfPreviewDrawing.Read(file, limit, token, out partial, out footer);
                        var content = drawing != null ? Page(title, drawing, partial ? "部分图元未显示" : null) :
                            Details(title, file.Length, LocalPreviewIssue.DxfNoGeometry);
                        content.CadFooter = footer;
                        return content;
                    case ".dwf":
                    case ".dwfx":
                        return DwfPreviewPackage.Read(file, title, page, limit, token);
                    default:
                        throw new ArgumentOutOfRangeException("path");
                }
            }
        }

        private static LocalPreviewContent ReadDwg(string path, string title, PixelSize limit, CancellationToken token,
            Action<LocalPreviewContent> firstFrame)
        {
            long length;
            PixelSize original = PixelSize.Empty;
            BitmapSource thumbnail = null;
            using (var file = PreviewNetwork.OpenRead(path, FileShare.ReadWrite | FileShare.Delete))
            {
                token.ThrowIfCancellationRequested();
                length = file.Length;
                try { thumbnail = ReadDwgThumbnail(file, limit, token, out original); }
                catch (InvalidDataException) { } // The drawing can still be readable when its thumbnail is damaged.
            }
            if (firstFrame != null && length <= LocalPreviewDwg.MaxBytes && LocalPreviewDwg.CanRender)
            {
                const string loading = "正在绘制高清预览…";
                firstFrame(thumbnail != null
                    ? Page(title, thumbnail, string.Format("内嵌缩略图 · {0} × {1} · {2}", original.Width, original.Height, loading))
                    : new LocalPreviewContent { Kind = LocalPreviewKind.Cad, Title = title, Text = loading, PageCount = 1 });
            }
            DwgRaster raster;
            try { raster = length > LocalPreviewDwg.MaxBytes ? new DwgRaster { Issue = LocalPreviewIssue.DwgTooLarge } : LocalPreviewDwg.Read(path, token); }
            catch (IOException) { raster = new DwgRaster { Issue = LocalPreviewIssue.DwgRenderFailed }; }
            catch (System.ComponentModel.Win32Exception) { raster = new DwgRaster { Issue = LocalPreviewIssue.DwgRenderFailed }; }
            token.ThrowIfCancellationRequested();
            var content = raster.Image != null
                ? Page(title, raster.Image, raster.Partial ? "部分图元未显示" : null)
                : thumbnail == null ? Details(title, length, raster.Issue)
                : Page(title, thumbnail, "仅显示内嵌缩略图 · " + DwgFailureReason(raster.Issue));
            content.CadFooter = raster.Footer;
            if (raster.Image == null) content.Issue = raster.Issue;
            return content;
        }

        internal static string DwgFailureReason(LocalPreviewIssue issue)
        {
            switch (issue)
            {
                case LocalPreviewIssue.DwgTooLarge: return "图纸超过 128 MiB";
                case LocalPreviewIssue.DwgRenderRestricted: return "普通权限无法读取图纸";
                case LocalPreviewIssue.DwgRuntimeMissing: return "CAD 组件缺失或校验失败";
                case LocalPreviewIssue.DwgRenderTimeout: return "高清重绘超时";
                case LocalPreviewIssue.NetworkTimeout: return "网络读取超时";
                case LocalPreviewIssue.NetworkUnavailable: return "网络位置不可用";
                case LocalPreviewIssue.NetworkUnreadable: return "网络文件无法读取";
                default: return "未能高清重绘";
            }
        }

        internal static LocalPreviewContent Page(string title, BitmapSource bitmap, string summary,
            int index = 0, int count = 1, string pageTitle = null)
        {
            return new LocalPreviewContent {
                Kind = LocalPreviewKind.Cad, Title = title, Summary = summary, PageImage = bitmap,
                MotionPageImage = PeekImagePreviewer.MakeMotionPreview(bitmap),
                PageIndex = index, PageCount = count, PageTitle = pageTitle
            };
        }

        internal static LocalPreviewContent Details(string title, long length, LocalPreviewIssue issue)
        {
            string type = Path.GetExtension(title).TrimStart('.').ToUpperInvariant() + " 图纸";
            return new LocalPreviewContent {
                Kind = LocalPreviewKind.Details, Title = title, Issue = issue, Details = new[] {
                    new KeyValuePair<string, string>("文件类型", type),
                    new KeyValuePair<string, string>("大小", LocalPreviewContent.FormatSize(length))
                }
            };
        }

        private sealed class Thumbnail
        {
            internal byte Format;
            internal uint Offset, Size;
        }

        private static BitmapSource ReadDwgThumbnail(Stream file, PixelSize limit, CancellationToken token, out PixelSize original)
        {
            original = PixelSize.Empty;
            var reader = new BinaryReader(file, Encoding.ASCII, true);
            using (reader)
            {
                string signature = Encoding.ASCII.GetString(reader.ReadBytes(6));
                int version;
                if (signature.Length != 6 || !signature.StartsWith("AC", StringComparison.Ordinal) ||
                    !Int32.TryParse(signature.Substring(2), out version))
                    throw new InvalidDataException("无法识别 DWG 文件头");
                if (version < 1012) return null;
                if (file.Length < 17) throw new InvalidDataException("DWG 文件头不完整");

                // Supported DWG headers point directly to the optional preview area.
                file.Position = 13;
                long start = reader.ReadUInt32();
                if (start == 0) return null;
                if (start < 17 || start > file.Length - 21)
                    throw new InvalidDataException("DWG 预览位置超出文件范围");
                file.Position = start;
                if (!reader.ReadBytes(16).SequenceEqual(DwgPreviewStart)) return null;

                long areaSize = reader.ReadUInt32();
                long areaStart = file.Position;
                if (areaSize == 0) return null;
                if (areaSize > file.Length - areaStart)
                    throw new InvalidDataException("DWG 预览区不完整");
                int count = reader.ReadByte();
                long payload = areaStart + 1 + 9L * count, end = areaStart + areaSize;
                if (payload > end) throw new InvalidDataException("DWG 缩略图目录不完整");
                var images = new List<Thumbnail>();
                for (int i = 0; i < count; i++)
                {
                    byte format = reader.ReadByte();
                    uint offset = reader.ReadUInt32(), size = reader.ReadUInt32();
                    if ((format == 2 || format == 3 || format == 6) && size != 0)
                        images.Add(new Thumbnail { Format = format, Offset = offset, Size = size });
                }
                if (images.Count == 0) return null;

                long remaining = ImageByteLimit;
                foreach (var image in images.OrderBy(item => item.Format == 6 ? 0 : item.Format == 2 ? 1 : 2))
                {
                    token.ThrowIfCancellationRequested();
                    if (image.Offset < payload || image.Offset > end || image.Size > end - image.Offset || image.Size > remaining)
                        continue;
                    file.Position = image.Offset;
                    byte[] bytes = reader.ReadBytes((int)image.Size);
                    remaining -= bytes.Length;
                    if (bytes.Length != image.Size) continue;
                    BitmapSource bitmap;
                    if (image.Format == 3)
                        bitmap = ReadMetafile(bytes, limit, out original);
                    else
                    {
                        if (image.Format == 2) bytes = WithBitmapHeader(bytes);
                        bitmap = DecodeBitmap(bytes, limit, out original);
                    }
                    if (bitmap != null) return bitmap;
                }
                throw new InvalidDataException("无法读取 DWG 缩略图");
            }
        }

        internal static byte[] WithBitmapHeader(byte[] data)
        {
            if (data.Length >= 14 && data[0] == 'B' && data[1] == 'M') return data;
            if (data.Length < 12) return null;
            uint header = BitConverter.ToUInt32(data, 0);
            if (header != 12 && (header < 40 || header > data.Length)) return null;
            int bits = BitConverter.ToUInt16(data, header == 12 ? 10 : 14);
            if (bits != 1 && bits != 4 && bits != 8 && bits != 16 && bits != 24 && bits != 32) return null;
            uint colors = header == 12 ? 0 : BitConverter.ToUInt32(data, 32);
            if (colors == 0 && bits <= 8) colors = (uint)(1 << bits);
            uint compression = header == 40 ? BitConverter.ToUInt32(data, 16) : 0;
            long masks = compression == 3 ? 12 : compression == 6 ? 16 : 0;
            long dataOffset = header + masks + (long)colors * (header == 12 ? 3 : 4);
            if (dataOffset >= data.Length) return null;
            using (var bitmap = new MemoryStream(data.Length + 14))
            using (var writer = new BinaryWriter(bitmap))
            {
                writer.Write((ushort)0x4D42);
                writer.Write(data.Length + 14);
                writer.Write(0);
                writer.Write((uint)(dataOffset + 14));
                writer.Write(data);
                return bitmap.ToArray();
            }
        }

        internal static BitmapSource DecodeBitmap(byte[] bytes, PixelSize limit)
        {
            PixelSize original;
            return DecodeBitmap(bytes, limit, out original);
        }

        private static BitmapSource DecodeBitmap(byte[] bytes, PixelSize limit, out PixelSize original)
        {
            original = PixelSize.Empty;
            if (bytes == null || bytes.Length == 0) return null;
            try
            {
                using (var data = new MemoryStream(bytes, false))
                {
                    if (!PreviewRaster.Embedded(data)) return null;
                    var decoder = BitmapDecoder.Create(data, BitmapCreateOptions.DelayCreation, BitmapCacheOption.OnDemand);
                    if (decoder.Frames.Count == 0) return null;
                    BitmapSource source = decoder.Frames[0];
                    var size = new PixelSize(source.PixelWidth, source.PixelHeight);
                    if (!PeekImagePreviewer.WithinDecodeBudget(size) || (long)size.Width * size.Height > 32000000) return null;
                    original = size;
                    PixelSize fitted = Fit(size.Width, size.Height, limit);
                    if (fitted != size)
                        source = new TransformedBitmap(source, new ScaleTransform(
                            (double)fitted.Width / size.Width, (double)fitted.Height / size.Height));
                    var loaded = new CachedBitmap(source, BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
                    loaded.Freeze();
                    return loaded;
                }
            }
            catch (IOException) { return null; }
            catch (NotSupportedException) { return null; }
            catch (ArgumentException) { return null; }
            catch (FormatException) { return null; }
            catch (System.Runtime.InteropServices.COMException) { return null; }
        }

        internal static PixelSize Fit(double width, double height, PixelSize limit)
        {
            int maxWidth = Math.Max(1, Math.Min(MaxPreviewEdge, limit.Width));
            int maxHeight = Math.Max(1, Math.Min(MaxPreviewEdge, limit.Height));
            double fit = Math.Min(1, Math.Min(maxWidth / width, maxHeight / height));
            return new PixelSize(Math.Max(1, (int)Math.Round(width * fit)), Math.Max(1, (int)Math.Round(height * fit)));
        }

        internal static BitmapSource ReadMetafile(byte[] bytes, PixelSize limit, out PixelSize original)
        {
            original = PixelSize.Empty;
            if (!CanReadMetafile(bytes)) return null;
            return RenderMetafile(bytes, limit, out original);
        }

        internal static BitmapSource RenderMetafile(byte[] bytes, PixelSize limit, out PixelSize original)
        {
            original = PixelSize.Empty;
            try
            {
                using (var data = new MemoryStream(bytes, false))
                using (var metafile = new System.Drawing.Imaging.Metafile(data))
                {
                    if (metafile.Width <= 0 || metafile.Height <= 0) return null;
                    original = new PixelSize(metafile.Width, metafile.Height);
                    var fit = Fit(metafile.Width, metafile.Height, limit);
                    using (var canvas = new System.Drawing.Bitmap(fit.Width, fit.Height))
                    using (var graphics = System.Drawing.Graphics.FromImage(canvas))
                    using (var raster = new MemoryStream())
                    {
                        graphics.Clear(System.Drawing.Color.White);
                        graphics.DrawImage(metafile, 0, 0, fit.Width, fit.Height);
                        canvas.Save(raster, System.Drawing.Imaging.ImageFormat.Png);
                        return DecodeBitmap(raster.ToArray(), limit);
                    }
                }
            }
            catch (ArgumentException) { return null; }
            catch (System.Runtime.InteropServices.ExternalException) { return null; }
            catch (OutOfMemoryException) { return null; }
            catch (OverflowException) { return null; }
        }

        internal static bool CanReadMetafile(byte[] bytes)
        {
            if (bytes == null || bytes.Length < 18) return false;
            int header = BitConverter.ToUInt32(bytes, 0) == 0x9AC6CDD7 ? 22 : 0;
            if (bytes.Length - header < 18 || BitConverter.ToUInt16(bytes, header + 2) != 9) return false;
            if (header!=0)
            {
                ushort check=0;
                for (int i=0;i<20;i+=2) check ^= BitConverter.ToUInt16(bytes,i);
                if (check!=BitConverter.ToUInt16(bytes,20)) return false;
            }
            int records=0;
            long end = header + 2L * BitConverter.ToUInt32(bytes, header + 6);
            if (end > bytes.Length || end < header + 24) return false;
            for (int position = header + 18; position <= end - 6;)
            {
                long length = 2L * BitConverter.ToUInt32(bytes, position);
                ushort function = BitConverter.ToUInt16(bytes, position + 4);
                if (++records > 40000 || length < 6 || length > end - position || function == 0x0626) return false;
                if (function == 0) return length==6 && position + length == end;
                position += (int)length;
            }
            return false;
        }
    }
}
