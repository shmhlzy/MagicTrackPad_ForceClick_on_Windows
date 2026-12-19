using System;
using System.Drawing;

namespace TrackpadForceClick
{
    internal static class PreviewWindowLayout
    {
        internal const double ImageHeaderHeight = 34;
        internal const double ImageFooterHeight = 27;
        internal const double ImageBorderThickness = 1;
        private const double ImageMinimumWidth = 250;

        internal static Rectangle Position(Size size, Rectangle workArea)
        {
            int width = Math.Max(1, Math.Min(size.Width, workArea.Width));
            int height = Math.Max(1, Math.Min(size.Height, workArea.Height));
            return new Rectangle(workArea.Left + (workArea.Width - width) / 2,
                workArea.Top + (workArea.Height - height) / 2, width, height);
        }

        internal static Size ImageSize(Size image, Size workArea, double dipX, double dipY, bool thumbnail)
        {
            image = Positive(image);
            workArea = Positive(workArea);
            dipX = ValidScale(dipX);
            dipY = ValidScale(dipY);
            int frameWidth = Math.Min(Math.Max(0, workArea.Width - 1),
                ToPixels(2 * ImageBorderThickness, dipX));
            int frameHeight = Math.Min(Math.Max(0, workArea.Height - 1),
                ToPixels(ImageHeaderHeight + ImageFooterHeight + 2 * ImageBorderThickness, dipY));
            Size displayLimit = PeekImagePreviewer.DisplayLimit(workArea);
            var imageLimit = new Size(Math.Min(displayLimit.Width, Math.Max(1, workArea.Width - frameWidth)),
                Math.Min(displayLimit.Height, Math.Max(1, workArea.Height - frameHeight)));

            double scale = Math.Max(1, Math.Min(480 / (dipX * image.Width), 360 / (dipY * image.Height)));
            var requested = new Size((int)Math.Ceiling(image.Width * scale), (int)Math.Ceiling(image.Height * scale));
            Size fitted = thumbnail ? FitThumbnail(image, imageLimit) : PeekImagePreviewer.Fit(requested, Size.Empty, imageLimit);
            int minimumWidth = Math.Min(imageLimit.Width, ToPixels(ImageMinimumWidth, dipX));
            return new Size(Math.Max(fitted.Width, minimumWidth) + frameWidth, fitted.Height + frameHeight);
        }

        internal static Size FitThumbnail(Size image, Size bounds)
        {
            image = Positive(image);
            bounds = Positive(bounds);
            double scale = Math.Min((double)bounds.Width / image.Width, (double)bounds.Height / image.Height);
            return new Size(Math.Max(1, (int)Math.Round(image.Width * scale)), Math.Max(1, (int)Math.Round(image.Height * scale)));
        }

        internal static Size ContentSize(LocalPreviewKind kind, Size workArea, double dipX, double dipY)
        {
            switch (kind)
            {
                case LocalPreviewKind.Details:
                case LocalPreviewKind.ShellItem:
                    return new Size(ContentExtent(workArea.Width, dipX, 68, 300, 760),
                        ContentExtent(workArea.Height, dipY, 60, 240, 480));
                case LocalPreviewKind.Pdf:
                    return new Size(ContentExtent(workArea.Width, dipX, 77, 300, 960),
                        ContentExtent(workArea.Height, dipY, 88, 240, 900));
                default:
                    return new Size(ContentExtent(workArea.Width, dipX, 84, 300, 1040),
                        ContentExtent(workArea.Height, dipY, 81, 240, 740));
            }
        }

        private static int ContentExtent(int workArea, double dipsPerPixel, int percent, double minimum, double maximum)
        {
            int preferred = (int)((long)workArea * percent / 100);
            return Math.Max(1, Math.Min(workArea,
                Math.Min(ToPixels(maximum, dipsPerPixel), Math.Max(ToPixels(minimum, dipsPerPixel), preferred))));
        }

        private static Size Positive(Size size) { return new Size(Math.Max(1,size.Width),Math.Max(1,size.Height)); }
        private static double ValidScale(double dip)
        {
            return dip > 0 && !double.IsInfinity(dip) ? dip : 1;
        }

        private static int ToPixels(double dips, double dipsPerPixel)
        {
            return (int)Math.Ceiling(dips / ValidScale(dipsPerPixel));
        }
    }
}
