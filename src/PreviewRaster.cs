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

        // Use the installed WIC decoders for embedded rasters, including JPEG XR.
        // Do not route a disguised WMF or EMF through this bitmap path.
        internal static bool Embedded(Stream input)
        {
            if (!input.CanSeek || input.Length < 12) return false;
            long position = input.Position;
            try
            {
                input.Position = 0;
                var header = new byte[(int)Math.Min(input.Length, 44)];
                for (int i = 0; i < header.Length;)
                {
                    int read = input.Read(header, i, header.Length-i);
                    if (read == 0) return false;
                    i += read;
                }
                uint first = BitConverter.ToUInt32(header, 0);
                return first != 0 && first != 0x9ac6cdd7 && first != 0x00090001 && first != 0x00090002 &&
                    !(first == 1 && header.Length >= 44 && BitConverter.ToUInt32(header, 40) == 0x464d4520);
            }
            finally { input.Position = position; }
        }

        private static bool RasterSignature(byte[] data, int i)
        {
            return (data[i] == 0x89 && data[i + 1] == 'P' && data[i + 2] == 'N' && data[i + 3] == 'G' &&
                    data[i+4]==13 && data[i+5]==10 && data[i+6]==26 && data[i+7]==10) ||
                (data[i]=='B' && data[i+1]=='M') ||
                (data[i]=='I' && data[i+1]=='I' && data[i+2]==42 && data[i+3]==0) ||
                (data[i]=='M' && data[i+1]=='M' && data[i+2]==0 && data[i+3]==42) ||
                (data[i]==0 && data[i+1]==0 && data[i+2]==1 && data[i+3]==0 && (data[i+4]!=0 || data[i+5]!=0)) ||
                (data[i] == 0xff && data[i + 1] == 0xd8 && data[i + 2] == 0xff) ||
                (data[i] == 'G' && data[i + 1] == 'I' && data[i + 2] == 'F' && data[i + 3] == '8') ||
                (data[i] == 'R' && data[i + 1] == 'I' && data[i + 2] == 'F' && data[i + 3] == 'F' &&
                    data[i + 8] == 'W' && data[i + 9] == 'E' && data[i + 10] == 'B' && data[i + 11] == 'P');
        }
    }
}
