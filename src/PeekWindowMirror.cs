using System;
using System.Drawing;
using System.Runtime.InteropServices;

namespace TrackpadForceClick
{
    // Draws a composition-only thumbnail into our own overlay. The caller
    // retains ownership and lifetime control of both HWNDs.
    internal sealed class PeekWindowMirror : IDisposable
    {
        private const uint ExtendedFrameBounds = 9;
        private const uint DestinationRect = 0x01;
        private const uint SourceRect = 0x02;
        private const uint Opacity = 0x04;
        private const uint Visibility = 0x08;

        private readonly Rectangle destinationSurface;
        private readonly Rectangle sourceCrop;
        private IntPtr thumbnail;

        private PeekWindowMirror(IntPtr thumbnail, Rectangle destinationSurface, Rectangle sourceCrop)
        {
            this.thumbnail = thumbnail;
            this.destinationSurface = destinationSurface;
            this.sourceCrop = sourceCrop;
        }

        internal static PeekWindowMirror TryCreate(IntPtr destination, IntPtr source, Rectangle destinationSurfaceBounds)
        {
            if (destination == IntPtr.Zero || source == IntPtr.Zero || destination == source ||
                destinationSurfaceBounds.Width < 1 || destinationSurfaceBounds.Height < 1)
                return null;

            IntPtr thumbnail;
            if (DwmRegisterThumbnail(destination, source, out thumbnail) < 0 || thumbnail == IntPtr.Zero)
                return null;
            return new PeekWindowMirror(thumbnail, destinationSurfaceBounds, VisibleSourceCrop(source, thumbnail));
        }

        internal bool SetBounds(Rectangle physicalScreenRect, byte opacity = 255)
        {
            if (thumbnail == IntPtr.Zero || physicalScreenRect.Width < 1 || physicalScreenRect.Height < 1 ||
                !destinationSurface.Contains(physicalScreenRect)) return false;

            physicalScreenRect.Offset(-destinationSurface.Left, -destinationSurface.Top);
            var properties = new ThumbnailProperties {
                Flags = DestinationRect | Opacity | Visibility,
                Destination = new PixelRect(physicalScreenRect),
                Opacity = opacity,
                Visible = opacity == 0 ? 0 : 1
            };
            if (!sourceCrop.IsEmpty)
            {
                properties.Flags |= SourceRect;
                properties.Source = new PixelRect(sourceCrop);
            }
            return DwmUpdateThumbnailProperties(thumbnail, ref properties) >= 0;
        }

        internal static bool TryGetFrameBounds(IntPtr window, out Rectangle bounds)
        {
            bounds = Rectangle.Empty;
            PixelRect frame;
            if (window == IntPtr.Zero ||
                DwmGetWindowAttribute(window, ExtendedFrameBounds, out frame, Marshal.SizeOf(typeof(PixelRect))) < 0 ||
                frame.Right <= frame.Left || frame.Bottom <= frame.Top) return false;
            bounds = frame.ToRectangle();
            return true;
        }

        private static Rectangle VisibleSourceCrop(IntPtr source, IntPtr thumbnail)
        {
            PixelRect window;
            PixelSize size;
            Rectangle frame;
            if (!TryGetFrameBounds(source, out frame) || !GetWindowRect(source, out window) ||
                DwmQueryThumbnailSourceSize(thumbnail, out size) < 0) return Rectangle.Empty;

            // Some windows' thumbnails already use the visible frame. Crop
            // invisible resize margins only if the compositor reports that it
            // is using the whole HWND rectangle.
            Rectangle full = window.ToRectangle();
            if (full == frame || full.Width != size.Width || full.Height != size.Height || !full.Contains(frame))
                return Rectangle.Empty;
            frame.Offset(-full.Left, -full.Top);
            return frame;
        }

        public void Dispose()
        {
            IntPtr handle = thumbnail;
            thumbnail = IntPtr.Zero;
            if (handle != IntPtr.Zero) DwmUnregisterThumbnail(handle);
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct PixelRect
        {
            internal int Left, Top, Right, Bottom;

            internal PixelRect(Rectangle rectangle)
            {
                Left = rectangle.Left;
                Top = rectangle.Top;
                Right = rectangle.Right;
                Bottom = rectangle.Bottom;
            }

            internal Rectangle ToRectangle() { return Rectangle.FromLTRB(Left, Top, Right, Bottom); }
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct PixelSize
        {
            internal int Width, Height;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct ThumbnailProperties
        {
            internal uint Flags;
            internal PixelRect Destination, Source;
            internal byte Opacity;
            internal int Visible, SourceClientAreaOnly;
        }

        [DllImport("dwmapi.dll")]
        private static extern int DwmRegisterThumbnail(IntPtr destination, IntPtr source, out IntPtr thumbnail);
        [DllImport("dwmapi.dll")]
        private static extern int DwmUnregisterThumbnail(IntPtr thumbnail);
        [DllImport("dwmapi.dll")]
        private static extern int DwmQueryThumbnailSourceSize(IntPtr thumbnail, out PixelSize sourceSize);
        [DllImport("dwmapi.dll")]
        private static extern int DwmUpdateThumbnailProperties(IntPtr thumbnail, ref ThumbnailProperties properties);
        [DllImport("dwmapi.dll")]
        private static extern int DwmGetWindowAttribute(IntPtr window, uint attribute, out PixelRect value, int size);
        [DllImport("user32.dll")]
        private static extern bool GetWindowRect(IntPtr window, out PixelRect rectangle);
    }
}
