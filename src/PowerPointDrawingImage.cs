using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Gdi = System.Drawing;
using GdiImaging = System.Drawing.Imaging;
using Xml = TrackpadForceClick.PowerPointPackage;

namespace TrackpadForceClick
{
    internal sealed partial class PowerPointDrawing
    {
        private const int SingleImageLimit = 24 * 1024 * 1024;
        private const int TotalImageLimit = 48 * 1024 * 1024;
        private const string DrawingRelationship = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
        private const string StrictDrawingRelationship = "http://purl.oclc.org/ooxml/officeDocument/relationships";

        private bool DrawPicture(DrawingContext draw, System.Xml.XmlElement fill, string part, Rect bounds)
        {
            if (fill == null) return false;
            var blip = Xml.Child(fill, "blip");
            string id = blip == null ? null : blip.GetAttribute("embed", DrawingRelationship);
            if (string.IsNullOrEmpty(id) && blip != null) id = blip.GetAttribute("embed", StrictDrawingRelationship);
            string target = string.IsNullOrEmpty(id) ? null : package.Target(part, "image", id);
            BitmapSource source = ReadImage(target, bounds);
            if (source == null) { partial = true; return false; }
            var src = Xml.Child(fill, "srcRect");
            int x = (int)Math.Round(source.PixelWidth * Ratio(src, "l", 0));
            int y = (int)Math.Round(source.PixelHeight * Ratio(src, "t", 0));
            int width = source.PixelWidth - x - (int)Math.Round(source.PixelWidth * Ratio(src, "r", 0));
            int height = source.PixelHeight - y - (int)Math.Round(source.PixelHeight * Ratio(src, "b", 0));
            if (width < 1 || height < 1) { partial = true; return false; }
            if (x != 0 || y != 0 || width != source.PixelWidth || height != source.PixelHeight)
                source = new CroppedBitmap(source, new Int32Rect(x, y, width, height));
            if (Xml.Child(fill, "tile") != null) partial = true;
            var stretch = Xml.Child(Xml.Child(fill, "stretch"), "fillRect");
            double left = bounds.Width * Ratio(stretch, "l", 0), right = bounds.Width * Ratio(stretch, "r", 0);
            double top = bounds.Height * Ratio(stretch, "t", 0), bottom = bounds.Height * Ratio(stretch, "b", 0);
            if (left + right >= bounds.Width || top + bottom >= bounds.Height) return false;
            var destination = new Rect(bounds.X + left, bounds.Y + top, bounds.Width - left - right, bounds.Height - top - bottom);
            draw.DrawImage(source, destination);
            painted = true;
            return true;
        }

        private BitmapSource ReadImage(string part, Rect bounds)
        {
            if (part == null) return null;
            BitmapSource source;
            if (images.TryGetValue(part, out source)) return source;
            var entry = package.Entry(part);
            if (entry == null || entry.Length < 1 || entry.Length > SingleImageLimit || entry.Length > TotalImageLimit - imageBytes)
                return null;
            imageBytes += (int)entry.Length;
            byte[] data = new byte[(int)entry.Length];
            source = null;
            try
            {
                using (Stream file = entry.Open())
                {
                    int offset = 0;
                    while (offset < data.Length)
                    {
                        package.Token.ThrowIfCancellationRequested();
                        int count = file.Read(data, offset, Math.Min(16384, data.Length - offset));
                        if (count == 0) return null;
                        offset += count;
                    }
                }
                using (var stream = new MemoryStream(data, false))
                {
                    string format = Path.GetExtension(part).ToLowerInvariant();
                    source = format == ".emf" || format == ".wmf"
                        ? DrawMetafile(stream, bounds) : DecodeBitmap(stream);
                }
            }
            catch (IOException) { }
            catch (InvalidDataException) { }
            catch (FormatException) { }
            catch (ArgumentException) { }
            catch (NotSupportedException) { }
            catch (ExternalException) { }
            images[part] = source;
            return source;
        }

        private BitmapSource DrawMetafile(Stream stream, Rect bounds)
        {
            package.Token.ThrowIfCancellationRequested();
            double scale = Math.Min(pixelScale, PixelLimit / Math.Max(bounds.Width, bounds.Height));
            int width = Math.Max(1, (int)Math.Round(bounds.Width * scale));
            int height = Math.Max(1, (int)Math.Round(bounds.Height * scale));
            using (var source = new GdiImaging.Metafile(stream))
            using (var raster = new Gdi.Bitmap(width, height, GdiImaging.PixelFormat.Format32bppPArgb))
            {
                using (var graphics = Gdi.Graphics.FromImage(raster))
                {
                    graphics.Clear(Gdi.Color.Transparent);
                    graphics.PageUnit = Gdi.GraphicsUnit.Pixel;
                    graphics.DrawImage(source, new Gdi.Rectangle(0, 0, width, height));
                }
                int stride = width * 4;
                var bytes = new byte[stride * height];
                GdiImaging.BitmapData pixels = raster.LockBits(new Gdi.Rectangle(0, 0, width, height),
                    GdiImaging.ImageLockMode.ReadOnly, GdiImaging.PixelFormat.Format32bppPArgb);
                try
                {
                    for (int row = 0; row < height; row++)
                        Marshal.Copy(IntPtr.Add(pixels.Scan0, row * pixels.Stride), bytes, row * stride, stride);
                }
                finally { raster.UnlockBits(pixels); }
                var view = BitmapSource.Create(width, height, 96, 96, PixelFormats.Pbgra32, null, bytes, stride);
                view.Freeze();
                return view;
            }
        }

        private static BitmapSource DecodeBitmap(MemoryStream stream)
        {
            var decoder = BitmapDecoder.Create(stream, BitmapCreateOptions.DelayCreation, BitmapCacheOption.None);
            if (decoder.Frames.Count == 0) return null;
            var frame = decoder.Frames[0];
            if (frame.PixelWidth < 1 || frame.PixelHeight < 1 || (long)frame.PixelWidth * frame.PixelHeight > 96000000)
                return null;
            int length = Math.Max(frame.PixelWidth, frame.PixelHeight);
            stream.Position = 0;
            var image = new BitmapImage();
            image.BeginInit();
            image.StreamSource = stream;
            image.CacheOption = BitmapCacheOption.OnLoad;
            if (length > PixelLimit)
                image.DecodePixelWidth = Math.Max(1, (int)((long)frame.PixelWidth * PixelLimit / length));
            image.EndInit();
            image.Freeze();
            return image;
        }
    }
}
