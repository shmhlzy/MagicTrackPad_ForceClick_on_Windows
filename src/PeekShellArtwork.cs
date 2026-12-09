using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace TrackpadForceClick
{
    internal static class PeekShellArtwork
    {
        private const uint Pidl = 0x08;
        private const uint UseFileAttributes = 0x10;
        private const uint AddOverlays = 0x20;
        private const uint OverlayIndex = 0x40;
        private const uint Icon = 0x100;
        private const uint TypeName = 0x400;
        private const uint LinkOverlay = 0x8000;
        private const int JumboImageList = 4;
        private const int ChangedApartment = unchecked((int)0x80010106);
        private const int LargePixels = 256;

        // The caller already has a worker for file properties. Ask for cached
        // artwork rather than starting a thumbnail provider against the file.
        internal static BitmapSource ReadFile(string path, FileAttributes attributes, bool includeTypeName, out string typeName)
        {
            typeName = null;
            string extension = Path.GetExtension(path);
            bool shortcut = string.Equals(extension, ".lnk", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(extension, ".url", StringComparison.OrdinalIgnoreCase);
            bool local = CanReadArt(path, attributes);
            bool preferEmbedded = local && string.Equals(Path.GetFileName(path), "TrackpadForceClick.exe", StringComparison.OrdinalIgnoreCase);
            BitmapSource thumbnail = local && !preferEmbedded ? ReadCachedArtwork(path) : null;
            if (thumbnail != null && !includeTypeName) return TrimTransparentMargins(thumbnail);

            int initialized = InitializeCom();
            if (initialized < 0 && initialized != ChangedApartment) return thumbnail;
            try
            {
                // The system's cached image may still hold a small icon for an older build.
                if (preferEmbedded) thumbnail = ReadEmbeddedIcon(path) ?? ReadCachedArtwork(path);
                if (thumbnail == null && shortcut && local) thumbnail = ReadMemoryIcon(path);
                if (thumbnail != null && !includeTypeName) return TrimTransparentMargins(thumbnail);
                // Asking by attributes can use the association's icon without
                // resolving a shortcut target or recalling a cloud file.
                uint flags = (!local || shortcut ? UseFileAttributes : 0) |
                    (includeTypeName ? TypeName : 0);
                if (thumbnail == null) flags |= Icon | AddOverlays | OverlayIndex | (shortcut ? LinkOverlay : 0);
                return ReadShellFileInfo(path, IntPtr.Zero, (uint)attributes, flags, thumbnail, out typeName);
            }
            catch (COMException) { return TrimTransparentMargins(thumbnail); }
            catch (ArgumentException) { return TrimTransparentMargins(thumbnail); }
            finally { if (initialized >= 0) CoUninitialize(); }
        }

        private static BitmapSource ReadCachedArtwork(string path)
        {
            return PeekCachedThumbnail.Read(path, LargePixels) ?? PeekCachedThumbnail.Read(path, 96);
        }

        private static BitmapSource ReadEmbeddedIcon(string path)
        {
            IntPtr icon = IntPtr.Zero;
            try
            {
                return SHDefExtractIconW(path, 0, 0, out icon, IntPtr.Zero, LargePixels) == 0 && icon != IntPtr.Zero
                    ? FromIcon(icon) : null;
            }
            finally { if (icon != IntPtr.Zero) DestroyIcon(icon); }
        }

        // The namespace caller owns the PIDL and has already initialized COM.
        internal static BitmapSource ReadShellItem(IntPtr pidl, out string typeName)
        {
            return ReadShellFileInfo(null, pidl, 0, Pidl | Icon | OverlayIndex | TypeName, null, out typeName);
        }

        internal static BitmapSource ReadGenericFileIcon()
        {
            return FromIcon(System.Drawing.SystemIcons.Application.Handle);
        }

        internal static BitmapSource ReadAssociatedType(string extension, bool directory, out string typeName)
        {
            typeName = null;
            int initialized = InitializeCom();
            if (initialized < 0 && initialized != ChangedApartment) return null;
            try
            {
                // Request artwork for a synthetic name so the Shell never sees the placeholder path.
                uint attributes = (uint)(directory ? FileAttributes.Directory : FileAttributes.Normal);
                return ReadShellFileInfo(directory ? "folder" : "file" + extension, IntPtr.Zero,
                    attributes, UseFileAttributes | Icon | TypeName, null, out typeName);
            }
            catch (COMException) { return null; }
            catch (ArgumentException) { return null; }
            finally { if (initialized >= 0) CoUninitialize(); }
        }

        private static bool CanReadArt(string path, FileAttributes attributes)
        {
            // Offline, recall-on-open and recall-on-data-access placeholders.
            const uint recallFlags = 0x00001000 | 0x00040000 | 0x00400000;
            if (((uint)attributes & recallFlags) != 0 || path.StartsWith(@"\\", StringComparison.Ordinal)) return false;
            string root = Path.GetPathRoot(path);
            return !string.IsNullOrEmpty(root) && GetDriveType(root) != 4;
        }

        private static BitmapSource ReadShellFileInfo(string path, IntPtr pidl, uint attributes, uint flags,
            BitmapSource thumbnail, out string typeName)
        {
            typeName = null;
            ShellFileInfo info = default(ShellFileInfo);
            try
            {
                uint size = (uint)Marshal.SizeOf(typeof(ShellFileInfo));
                IntPtr result = pidl == IntPtr.Zero
                    ? GetFileInfoByPath(path, attributes, out info, size, flags)
                    : GetFileInfoByPidl(pidl, attributes, out info, size, flags);
                if (result != IntPtr.Zero)
                {
                    typeName = info.TypeName;
                    if (thumbnail == null && info.Icon != IntPtr.Zero)
                        thumbnail = ReadJumboIcon(info.IconIndex) ?? FromIcon(info.Icon);
                }
                return TrimTransparentMargins(thumbnail);
            }
            finally { if (info.Icon != IntPtr.Zero) DestroyIcon(info.Icon); }
        }

        private static BitmapSource ReadJumboIcon(int indexWithOverlay)
        {
            var id = typeof(IShellImageList).GUID;
            IShellImageList images = null;
            IntPtr icon = IntPtr.Zero;
            try
            {
                if (SHGetImageList(JumboImageList, ref id, out images) < 0 || images == null) return null;
                int overlay = (indexWithOverlay >> 24) & 0x0f;
                uint style = 1 | ((uint)overlay << 8); // ILD_TRANSPARENT and INDEXTOOVERLAYMASK
                if (images.GetIcon(indexWithOverlay & 0x00ffffff, style, out icon) < 0 || icon == IntPtr.Zero)
                    return null;
                return FromIcon(icon);
            }
            catch (COMException) { return null; }
            finally
            {
                if (icon != IntPtr.Zero) DestroyIcon(icon);
                if (images != null) Marshal.ReleaseComObject(images);
            }
        }

        private static BitmapSource ReadMemoryIcon(string path)
        {
            var id = typeof(IShellItemImageFactory).GUID;
            IShellItemImageFactory factory = null;
            IntPtr bitmap = IntPtr.Zero;
            try
            {
                if (SHCreateItemFromParsingName(path, IntPtr.Zero, ref id, out factory) < 0 || factory == null)
                    return null;
                const uint iconFromMemory = 0x01 | 0x02 | 0x04; // BIGGERSIZEOK | MEMORYONLY | ICONONLY
                var size = new PixelSize { Width = LargePixels, Height = LargePixels };
                if (factory.GetImage(size, iconFromMemory, out bitmap) < 0 || bitmap == IntPtr.Zero)
                    return null;
                var source = Imaging.CreateBitmapSourceFromHBitmap(bitmap, IntPtr.Zero, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
                source.Freeze();
                return source;
            }
            finally
            {
                if (bitmap != IntPtr.Zero) DeleteObject(bitmap);
                if (factory != null) Marshal.ReleaseComObject(factory);
            }
        }

        private static BitmapSource FromIcon(IntPtr icon)
        {
            var source = Imaging.CreateBitmapSourceFromHIcon(icon, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
            source.Freeze();
            return source;
        }

        private static BitmapSource TrimTransparentMargins(BitmapSource source)
        {
            if (source == null) return null;
            // Some registrations only have small art. The system image list
            // centers it in a transparent image, so show the art itself.
            var pixels = new FormatConvertedBitmap(source, PixelFormats.Bgra32, null, 0);
            int width = pixels.PixelWidth, height = pixels.PixelHeight;
            if (width <= 0 || height <= 0 || width > 1024 || height > 1024) return source;
            int stride = width * 4;
            var bytes = new byte[stride * height];
            pixels.CopyPixels(bytes, stride, 0);
            int left = width, top = height, right = -1, bottom = -1;
            for (int y = 0; y < height; y++)
            {
                for (int x = 0; x < width; x++)
                {
                    if (bytes[y * stride + x * 4 + 3] == 0) continue;
                    left = Math.Min(left, x);
                    right = Math.Max(right, x);
                    top = Math.Min(top, y);
                    bottom = Math.Max(bottom, y);
                }
            }
            if (right < left || bottom < top ||
                (left == 0 && right == width - 1 && top == 0 && bottom == height - 1)) return source;
            var result = new CroppedBitmap(source, new Int32Rect(left, top, right - left + 1, bottom - top + 1));
            result.Freeze();
            return result;
        }

        private static int InitializeCom()
        {
            return CoInitializeEx(IntPtr.Zero, Thread.CurrentThread.GetApartmentState() == ApartmentState.STA ? 2u : 0u);
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct ShellFileInfo
        {
            internal IntPtr Icon;
            internal int IconIndex;
            internal uint Attributes;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] internal string DisplayName;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 80)] internal string TypeName;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct PixelSize
        {
            internal int Width, Height;
        }

        [ComImport, Guid("46EB5926-582E-4017-9FDF-E8998DAA0950"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IShellImageList
        {
            [PreserveSig] int Add(IntPtr image, IntPtr mask, out int index);
            [PreserveSig] int ReplaceIcon(int index, IntPtr icon, out int replacement);
            [PreserveSig] int SetOverlayImage(int image, int overlay);
            [PreserveSig] int Replace(int index, IntPtr image, IntPtr mask);
            [PreserveSig] int AddMasked(IntPtr image, uint mask, out int index);
            [PreserveSig] int Draw(IntPtr parameters);
            [PreserveSig] int Remove(int index);
            [PreserveSig] int GetIcon(int index, uint style, out IntPtr icon);
        }

        [ComImport, Guid("BCC18B79-BA16-442F-80C4-8A59C30C463B"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IShellItemImageFactory
        {
            [PreserveSig] int GetImage(PixelSize size, uint flags, out IntPtr bitmap);
        }

        [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, EntryPoint = "SHGetFileInfoW")]
        private static extern IntPtr GetFileInfoByPath(string path, uint attributes, out ShellFileInfo info, uint size, uint flags);
        [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, EntryPoint = "SHGetFileInfoW")]
        private static extern IntPtr GetFileInfoByPidl(IntPtr pidl, uint attributes, out ShellFileInfo info, uint size, uint flags);
        [DllImport("shell32.dll")]
        private static extern int SHGetImageList(int list, ref Guid iid, [MarshalAs(UnmanagedType.Interface)] out IShellImageList images);
        [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
        private static extern int SHDefExtractIconW(string file, int index, uint flags, out IntPtr large, IntPtr small, uint size);
        [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
        private static extern int SHCreateItemFromParsingName(string path, IntPtr bindContext, ref Guid iid,
            [MarshalAs(UnmanagedType.Interface)] out IShellItemImageFactory factory);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
        private static extern uint GetDriveType(string root);
        [DllImport("user32.dll")] private static extern bool DestroyIcon(IntPtr icon);
        [DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr bitmap);
        [DllImport("ole32.dll")] private static extern int CoInitializeEx(IntPtr reserved, uint apartment);
        [DllImport("ole32.dll")] private static extern void CoUninitialize();
    }
}
