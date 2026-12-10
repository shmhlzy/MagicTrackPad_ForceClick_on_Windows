using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Xml = TrackpadForceClick.PowerPointPackage;

namespace TrackpadForceClick
{
    internal sealed partial class PowerPointDrawing
    {
        private const int SingleImageLimit = 24 * 1024 * 1024;
        private readonly PreviewPartBudget imageParts = new PreviewPartBudget(48 * 1024 * 1024);
        private const string DrawingRelationship = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
        private const string StrictDrawingRelationship = "http://purl.oclc.org/ooxml/officeDocument/relationships";

        private bool DrawPicture(DrawingContext draw, System.Xml.XmlElement fill, string part, Rect bounds)
        {
            if (fill == null) return false;
            var blip = Xml.Child(fill, "blip");
            string id = blip == null ? null : blip.GetAttribute("embed", DrawingRelationship);
            if (string.IsNullOrEmpty(id) && blip != null) id = blip.GetAttribute("embed", StrictDrawingRelationship);
            string target = string.IsNullOrEmpty(id) ? null : package.Target(part, "image", id);
            BitmapSource source = ReadImage(target);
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

        private BitmapSource ReadImage(string part)
        {
            if (part == null) return null;
            BitmapSource source;
            if (images.TryGetValue(part, out source)) return source;
            var entry = package.Entry(part);
            if (entry == null || entry.Length < 1) return null;
            string format = Path.GetExtension(part).ToLowerInvariant();
            // Leave unsupported vector pictures to the presentation's saved thumbnail.
            if (format == ".emf" || format == ".wmf" || format == ".emz" || format == ".wmz") return null;
            source = null;
            try
            {
                using (var stream = imageParts.ReadBytes(entry, SingleImageLimit, package.Token))
                    source = DecodeBitmap(stream);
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
