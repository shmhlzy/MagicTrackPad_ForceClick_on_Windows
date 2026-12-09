using System;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media.Imaging;

namespace TrackpadForceClick
{
    internal static class PeekCachedThumbnail
    {
        private const uint BiggerSizeOk = 0x00000001;
        private const uint ThumbnailOnly = 0x00000008;
        private const uint InCacheOnly = 0x00000010;
        private const int ChangedApartment = unchecked((int)0x80010106);

        // The cache can make a disk read. Call from the decode worker, never the
        // thread that handles pressure changes, drawing and physical release.
        internal static BitmapSource Read(string path, int pixelSize)
        {
            if (string.IsNullOrEmpty(path) || pixelSize <= 0) return null;
            int coinit = CoInitializeEx(IntPtr.Zero,
                Thread.CurrentThread.GetApartmentState() == ApartmentState.STA ? 2u : 0u);
            if (coinit < 0 && coinit != ChangedApartment) return null;

            IShellItemImageFactory factory = null;
            IntPtr bitmap = IntPtr.Zero;
            try
            {
                var iid = typeof(IShellItemImageFactory).GUID;
                if (SHCreateItemFromParsingName(path, IntPtr.Zero, ref iid, out factory) < 0 || factory == null)
                    return null;
                int size = Math.Min(256, pixelSize);
                if (factory.GetImage(new PixelSize { Width = size, Height = size },
                        ThumbnailOnly | InCacheOnly | BiggerSizeOk, out bitmap) < 0 || bitmap == IntPtr.Zero)
                    return null;
                var thumbnail = Imaging.CreateBitmapSourceFromHBitmap(bitmap, IntPtr.Zero,
                    Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
                thumbnail.Freeze();
                return thumbnail;
            }
            catch (COMException) { return null; }
            catch (ArgumentException) { return null; }
            finally
            {
                if (bitmap != IntPtr.Zero) DeleteObject(bitmap);
                if (factory != null) Marshal.ReleaseComObject(factory);
                if (coinit >= 0) CoUninitialize();
            }
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct PixelSize
        {
            internal int Width, Height;
        }

        [ComImport, Guid("bcc18b79-ba16-442f-80c4-8a59c30c463b"),
            InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IShellItemImageFactory
        {
            [PreserveSig]
            int GetImage(PixelSize size, uint flags, out IntPtr bitmap);
        }

        [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
        private static extern int SHCreateItemFromParsingName(string path, IntPtr bindContext, ref Guid iid,
            [MarshalAs(UnmanagedType.Interface)] out IShellItemImageFactory factory);

        [DllImport("gdi32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool DeleteObject(IntPtr bitmap);

        [DllImport("ole32.dll")]
        private static extern int CoInitializeEx(IntPtr reserved, uint apartment);

        [DllImport("ole32.dll")]
        private static extern void CoUninitialize();
    }
}
