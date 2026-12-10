using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Media.Imaging;

namespace TrackpadForceClick
{
    internal static class PreviewRaster
    {
        internal static BitmapSource Read(byte[] data, int start, int length, int maxSide)
        {
            if (data == null || start < 0 || length < 12 || length > 4 * 1024 * 1024 ||
                start > data.Length - length || !RasterSignature(data, start)) return null;
            try
            {
                using (var input = new MemoryStream(data, start, length, false))
                {
                    var decoder = BitmapDecoder.Create(input, BitmapCreateOptions.DelayCreation, BitmapCacheOption.None);
                    if (decoder.Frames.Count == 0) return null;
                    var frame = decoder.Frames[0];
                    int width = frame.PixelWidth, height = frame.PixelHeight;
                    if (width <= 0 || height <= 0 || (long)width * height > 12000000) return null;
                    input.Position = 0;
                    var bitmap = new BitmapImage();
                    bitmap.BeginInit();
                    bitmap.StreamSource = input;
                    bitmap.CacheOption = BitmapCacheOption.OnLoad;
                    if (width >= height && width > maxSide) bitmap.DecodePixelWidth = maxSide;
                    if (height > width && height > maxSide) bitmap.DecodePixelHeight = maxSide;
                    bitmap.EndInit();
                    bitmap.Freeze();
                    return bitmap;
                }
            }
            catch (IOException) { return null; }
            catch (FormatException) { return null; }
            catch (NotSupportedException) { return null; }
            catch (ArgumentException) { return null; }
            catch (COMException) { return null; }
            catch (InvalidOperationException) { return null; }
        }

        private static bool RasterSignature(byte[] data, int i)
        {
            return (data[i] == 0x89 && data[i + 1] == 'P' && data[i + 2] == 'N' && data[i + 3] == 'G') ||
                (data[i] == 0xff && data[i + 1] == 0xd8 && data[i + 2] == 0xff) ||
                (data[i] == 'G' && data[i + 1] == 'I' && data[i + 2] == 'F' && data[i + 3] == '8') ||
                (data[i] == 'R' && data[i + 1] == 'I' && data[i + 2] == 'F' && data[i + 3] == 'F' &&
                    data[i + 8] == 'W' && data[i + 9] == 'E' && data[i + 10] == 'B' && data[i + 11] == 'P');
        }
    }
}
