using System;
using System.ComponentModel;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace TrackpadForceClick
{
    // Temporarily holds the desktop pixels behind a verified Peek window.
    // This surface never activates, receives input, or saves the pixels.
    internal sealed class PeekBackdrop : NativeWindow, IDisposable
    {
        private const int MaximumPixels = 12000000;
        private const uint CopyCompositedPixels = 0x00CC0020 | 0x40000000; // SRCCOPY | CAPTUREBLT
        private const uint LayerOpaque = 0x00000004;
        private const uint ShowNoActivate = 0x0040 | 0x0010 | 0x0200;

        private PeekBackdrop(Rectangle bounds)
        {
            CreateHandle(new CreateParams {
                Caption = "TrackpadForceClick Peek Backdrop",
                Style = unchecked((int)0x80000000), // WS_POPUP
                ExStyle = 0x08000000 | 0x00080000 | 0x80 | 0x20 | 0x08, // NOACTIVATE | LAYERED | TOOLWINDOW | TRANSPARENT | TOPMOST
                X = bounds.Left,
                Y = bounds.Top,
                Width = bounds.Width,
                Height = bounds.Height
            });
        }

        // Returns an owned in-memory bitmap of just the requested physical
        // rectangle. The caller must dispose it after using it.
        internal static Bitmap Capture(Rectangle bounds)
        {
            if (!CanDraw(bounds)) return null;
            IntPtr screen = GetDC(IntPtr.Zero);
            if (screen == IntPtr.Zero) return null;
            Bitmap snapshot = null;
            bool captured = false;
            try
            {
                snapshot = new Bitmap(bounds.Width, bounds.Height, PixelFormat.Format24bppRgb);
                using (var graphics = Graphics.FromImage(snapshot))
                {
                    IntPtr target = graphics.GetHdc();
                    try
                    {
                        captured = BitBlt(target, 0, 0, bounds.Width, bounds.Height,
                            screen, bounds.Left, bounds.Top, CopyCompositedPixels);
                    }
                    finally { graphics.ReleaseHdc(target); }
                }
                return captured ? snapshot : null;
            }
            finally
            {
                if (!captured && snapshot != null) snapshot.Dispose();
                ReleaseDC(IntPtr.Zero, screen);
            }
        }

        // The compositor copies the supplied bitmap before this returns. The
        // caller keeps ownership and may dispose the bitmap immediately.
        internal static PeekBackdrop Show(Rectangle bounds, Bitmap snapshot, IntPtr below = default(IntPtr))
        {
            if (snapshot == null || !CanDraw(bounds) || snapshot.Size != bounds.Size) return null;
            PeekBackdrop backdrop = null;
            bool shown = false;
            try
            {
                backdrop = new PeekBackdrop(bounds);
                IntPtr order = below == IntPtr.Zero ? new IntPtr(-1) : below;
                shown = backdrop.Upload(bounds, snapshot) &&
                    Native.SetWindowPos(backdrop.Handle, order, bounds.Left, bounds.Top,
                        bounds.Width, bounds.Height, ShowNoActivate);
                if (!shown) return null;
                Flush();
                return backdrop;
            }
            catch (Win32Exception) { return null; }
            catch (ExternalException) { return null; }
            finally
            {
                if (!shown && backdrop != null) backdrop.Dispose();
            }
        }

        private static bool CanDraw(Rectangle bounds)
        {
            return bounds.Width > 0 && bounds.Height > 0 && (long)bounds.Width * bounds.Height <= MaximumPixels;
        }

        private bool Upload(Rectangle bounds, Bitmap snapshot)
        {
            IntPtr memory = CreateCompatibleDC(IntPtr.Zero);
            if (memory == IntPtr.Zero) return false;
            IntPtr image = IntPtr.Zero;
            IntPtr previous = IntPtr.Zero;
            try
            {
                image = snapshot.GetHbitmap();
                previous = SelectObject(memory, image);
                if (previous == IntPtr.Zero || previous == new IntPtr(-1)) return false;
                Point position = bounds.Location, origin = Point.Empty;
                Size dimensions = bounds.Size;
                return UpdateLayeredWindow(Handle, IntPtr.Zero, ref position, ref dimensions,
                    memory, ref origin, 0, IntPtr.Zero, LayerOpaque);
            }
            finally
            {
                if (previous != IntPtr.Zero && previous != new IntPtr(-1)) SelectObject(memory, previous);
                if (image != IntPtr.Zero) DeleteObject(image);
                DeleteDC(memory);
            }
        }

        protected override void WndProc(ref Message message)
        {
            if (message.Msg == 0x0084) { message.Result = new IntPtr(-1); return; } // WM_NCHITTEST
            if (message.Msg == 0x0021) { message.Result = new IntPtr(3); return; } // WM_MOUSEACTIVATE
            base.WndProc(ref message);
        }

        internal static void Flush() { DwmFlush(); }

        public void Dispose()
        {
            if (Handle != IntPtr.Zero) DestroyHandle();
        }

        [DllImport("user32.dll")] private static extern IntPtr GetDC(IntPtr window);
        [DllImport("user32.dll")] private static extern int ReleaseDC(IntPtr window, IntPtr dc);
        [DllImport("gdi32.dll")] private static extern IntPtr CreateCompatibleDC(IntPtr dc);
        [DllImport("gdi32.dll")] private static extern bool DeleteDC(IntPtr dc);
        [DllImport("gdi32.dll")] private static extern IntPtr SelectObject(IntPtr dc, IntPtr handle);
        [DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr handle);
        [DllImport("gdi32.dll")] private static extern bool BitBlt(IntPtr destination, int x, int y, int width, int height,
            IntPtr source, int sourceX, int sourceY, uint operation);
        [DllImport("user32.dll")] private static extern bool UpdateLayeredWindow(IntPtr window, IntPtr destination,
            ref Point position, ref Size size, IntPtr source, ref Point origin, uint key, IntPtr blend, uint flags);
        [DllImport("dwmapi.dll")] private static extern int DwmFlush();
    }
}
