using System;
using System.Globalization;
using System.IO;
using System.Threading;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using PixelSize = System.Drawing.Size;
using B = TrackpadForceClick.LegacyBytes;

namespace TrackpadForceClick
{
    internal static class VisioTemplatePreview
    {
        internal static LocalPreviewContent Cover(string path, BitmapSource image, string title, int count)
        {
            return new LocalPreviewContent {
                Kind = LocalPreviewKind.Visio, Title = Path.GetFileName(path), PageTitle = title,
                PageCount = count, PageImage = image, Summary = "Visio · 模板内嵌预览"
            };
        }

        // Empty templates may consist entirely of reusable masters. Render
        // only the visible gallery page, never the entire stencil at once.
        internal static LocalPreviewContent Gallery(string path, int requested, PixelSize limit, int count,
            Func<int, string> label, Func<int, PixelSize, BitmapSource> render, CancellationToken token)
        {
            const int columns = 4, rows = 3, perPage = columns * rows;
            int pages = (count + perPage - 1) / perPage;
            int page = Math.Max(0, Math.Min(pages - 1, requested));
            int first = page * perPage, last = Math.Min(first + perPage, count);
            var canvas = new DrawingVisual();
            var font = new Typeface("Microsoft YaHei UI");
            int width = Math.Min(1600, Math.Max(400, limit.Width));
            int height = Math.Min(1000, Math.Max(300, limit.Height));
            double scale = Math.Min(width / 960.0, height / 600.0);
            var target = new PixelSize((int)(210 * scale), (int)(146 * scale));
            var rule = new Pen(Brushes.LightGray, 1);
            using (var dc = canvas.RenderOpen())
            {
                dc.PushTransform(new ScaleTransform(scale, scale));
                dc.DrawRectangle(Brushes.White, null, new Rect(0, 0, 960, 600));
                for (int i = first; i < last; i++)
                {
                    token.ThrowIfCancellationRequested();
                    double x = (i - first) % columns * 240, y = (i - first) / columns * 200;
                    dc.DrawRectangle(null, rule, new Rect(x + 4, y + 4, 232, 192));
                    BitmapSource picture = null;
                    try { picture = render(i, target); }
                    catch (InvalidDataException) { }
                    catch (System.Xml.XmlException) { }
                    if (picture != null)
                    {
                        double fit = Math.Min(210d / picture.PixelWidth, 146d / picture.PixelHeight);
                        double w = picture.PixelWidth * fit, h = picture.PixelHeight * fit;
                        dc.DrawImage(picture, new Rect(x + (240 - w) / 2, y + 85 - h / 2, w, h));
                    }
                    var text = new FormattedText(label(i), CultureInfo.CurrentCulture, FlowDirection.LeftToRight,
                        font, 15, Brushes.Black, 1) {
                        TextAlignment = TextAlignment.Center, MaxTextWidth = 212, MaxLineCount = 1,
                        Trimming = TextTrimming.CharacterEllipsis
                    };
                    dc.DrawText(text, new Point(x + 14, y + 165));
                }
                dc.Pop();
            }
            var image = new RenderTargetBitmap((int)Math.Ceiling(960 * scale), (int)Math.Ceiling(600 * scale), 96, 96, PixelFormats.Pbgra32);
            image.Render(canvas);
            image.Freeze();
            return new LocalPreviewContent {
                Kind = LocalPreviewKind.Visio, Title = Path.GetFileName(path), PageTitle = "母版形状",
                PageCount = pages, PageIndex = page, PageImage = image,
                Summary = string.Format("Visio · 第 {0}–{1} 个形状，共 {2} 个", first + 1, last, count)
            };
        }

        internal static bool ValidateEmf(byte[] data, out bool extended)
        {
            extended = false;
            if (data == null || data.Length < 88 || B.I32(data, 0) != 1 || B.I32(data, 4) < 88 ||
                B.I32(data, 40) != 0x464D4520 || B.I32(data, 48) != data.Length) return false;
            int records = B.I32(data, 52), offset = 0;
            if (records < 2 || records > 40000) return false;
            for (int i = 0; i < records; i++)
            {
                if (!B.Fits(data, offset, 8)) return false;
                int type = B.I32(data, offset), size = B.I32(data, offset + 4);
                if (size < 8 || size % 4 != 0 || !B.Fits(data, offset, size) ||
                    type < 1 || type > 122 || (type==1 && i!=0) ||
                    type == 105 || type == 106 || type == 110 ||
                    (type == 14) != (i == records - 1)) return false;
                if (type==70 || type==102 || type==103)
                {
                    extended=true;
                    if (type==70 && (size<12 || !B.Fits(data,offset+12,B.I32(data,offset+8)) ||
                        B.I32(data,offset+8)>size-12))return false;
                }
                offset += size;
            }
            return offset == data.Length;
        }

        internal static BitmapSource ReadEmf(byte[] data, PixelSize limit, CancellationToken token)
        {
            bool extended;
            if (!ValidateEmf(data,out extended)) return null;
            token.ThrowIfCancellationRequested();
            if (extended) return MetafilePreviewWorker.Render(data,limit,token);
            PixelSize original;
            return LocalPreviewCad.RenderMetafile(data, limit, out original);
        }

        internal static LocalPreviewContent ReadLegacy(string path, PixelSize limit, CancellationToken token)
        {
            // The compound template can supply a saved clipboard image in
            // SummaryInformation. Never instantiate its Visio or VBA objects.
            using (var storage = new CompoundPreviewStorage(path))
            {
                byte[] summary = storage.Read("\u0005SummaryInformation", 8 * 1024 * 1024, token, optional: true);
                var image = LegacyThumbnail(summary, limit,token);
                if (image == null)
                    throw new LocalPreviewReadException(LocalPreviewIssue.VisioNoPreview, "旧版 Visio 文件没有可读取的预览图");
                string extension = Path.GetExtension(path).ToLowerInvariant();
                var result = Cover(path, image, extension == ".vst" ? "模板" : extension == ".vss" ? "模具" : "绘图", 1);
                result.Summary = "Visio · " + result.PageTitle + "内嵌预览";
                return result;
            }
        }

        private static BitmapSource LegacyThumbnail(byte[] summary, PixelSize limit,CancellationToken token)
        {
            if (!B.Fits(summary, 0, 48) || B.U16(summary, 0) != 0xfffe || B.I32(summary, 24) < 1) return null;
            int section = B.I32(summary, 44);
            if (!B.Fits(summary, section, 8)) return null;
            int length = B.I32(summary, section), count = B.I32(summary, section + 4);
            if (!B.Fits(summary, section, length) || count < 1 || count > 1024 || 8 + count * 8 > length) return null;
            for (int i = 0; i < count; i++)
            {
                int entry = section + 8 + i * 8;
                if (B.I32(summary, entry) != 17) continue; // PIDSI_THUMBNAIL
                int relative = B.I32(summary, entry + 4);
                if (relative < 8 + count * 8 || relative > length - 16) return null;
                int value = section + relative;
                if (B.I32(summary, value) != 0x47 || B.I32(summary, value + 8) != -1) return null;
                int size = B.I32(summary, value + 4), format = B.I32(summary, value + 12);
                if (size <= 8 || size > length - relative - 8) return null;
                var bytes = new byte[size - 8];
                Buffer.BlockCopy(summary, value + 16, bytes, 0, bytes.Length);
                if (format == 14) return ReadEmf(bytes, limit,token);
                if (format == 8) return LocalPreviewCad.DecodeBitmap(LocalPreviewCad.WithBitmapHeader(bytes), limit);
                if (format == 3 && bytes.Length > 8)
                {
                    PixelSize original;
                    var wmf = new byte[bytes.Length - 8];
                    Buffer.BlockCopy(bytes, 8, wmf, 0, wmf.Length);
                    return LocalPreviewCad.ReadMetafile(wmf, limit, out original);
                }
            }
            return null;
        }
    }
}
