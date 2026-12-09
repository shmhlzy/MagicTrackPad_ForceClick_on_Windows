using System;
using System.Drawing;
using System.Runtime.InteropServices;
using UiaRect = System.Windows.Rect;

namespace TrackpadForceClick
{
    internal static class PeekImageAnchor
    {
        internal static Rectangle FromHit(UiaRect itemBounds, UiaRect imageBounds,
            UiaRect nameCellBounds, IntPtr sourceWindow)
        {
            Rectangle bounds = ToScreenRectangle(itemBounds);
            if (bounds.IsEmpty) return Rectangle.Empty;
            Rectangle image = Rectangle.Intersect(bounds, ToScreenRectangle(imageBounds));
            if (image.Width >= 8 && image.Height >= 8) return image;

            Rectangle nameCell = Rectangle.Intersect(bounds, ToScreenRectangle(nameCellBounds));
            uint dpi = sourceWindow == IntPtr.Zero ? 0 : GetDpiForWindow(sourceWindow);
            double scale = dpi == 0 ? 1.0 : dpi / 96.0;
            bool smallIcon = bounds.Height <= 28 * scale;
            if (smallIcon && nameCell.Width >= 8 && nameCell.Height >= 8) bounds = nameCell;
            return Estimate(bounds, scale, smallIcon);
        }

        // Explorer's item rectangle may include the label, columns and selection
        // padding. When its provider omits the image, use the folder view geometry.
        private static Rectangle Estimate(Rectangle bounds, double scale, bool smallIcon)
        {
            int inset = Math.Max(1, (int)Math.Round(4 * scale));
            bool besideLabel = smallIcon || bounds.Width >= 3L * bounds.Height;
            int available = Math.Min(bounds.Width, bounds.Height);
            if (!besideLabel) available = Math.Max(inset, Math.Min(bounds.Width - 2 * inset,
                bounds.Height - (int)Math.Round(18 * scale)));
            int preferred = smallIcon ? (int)Math.Round(16 * scale) : available;
            int size = Math.Min(Math.Min(bounds.Width, bounds.Height), Math.Max(1, Math.Min(available, preferred)));
            int x = besideLabel ? Math.Min(inset, bounds.Width - size) : (bounds.Width - size) / 2;
            int y = besideLabel ? (bounds.Height - size) / 2 : Math.Min(inset, bounds.Height - size);
            return new Rectangle(bounds.Left + x, bounds.Top + y, size, size);
        }

        private static Rectangle ToScreenRectangle(UiaRect bounds)
        {
            if (bounds.IsEmpty || bounds.Width < 1 || bounds.Height < 1 ||
                bounds.Left < Int32.MinValue || bounds.Top < Int32.MinValue ||
                bounds.Right > Int32.MaxValue || bounds.Bottom > Int32.MaxValue ||
                bounds.Width > Int32.MaxValue - 2 || bounds.Height > Int32.MaxValue - 2 ||
                Double.IsNaN(bounds.X + bounds.Y + bounds.Width + bounds.Height)) return Rectangle.Empty;

            return Rectangle.FromLTRB((int)Math.Floor(bounds.Left), (int)Math.Floor(bounds.Top),
                (int)Math.Ceiling(bounds.Right), (int)Math.Ceiling(bounds.Bottom));
        }

        [DllImport("user32.dll")]
        private static extern uint GetDpiForWindow(IntPtr window);
    }
}
