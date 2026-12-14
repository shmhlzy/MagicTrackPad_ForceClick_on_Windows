using System;
using System.Threading;
using System.Windows;
using System.Windows.Media;

namespace TrackpadForceClick
{
    // A saved top view is expressed in display coordinates. Keep its exact
    // rectangle, including the intentional space between the frame and edges.
    internal sealed class CadModelView
    {
        internal const int MinimumCluster = 32;
        internal readonly Rect Frame;
        internal readonly Matrix Projection;

        private CadModelView(Rect frame, Matrix projection)
        {
            Frame = frame;
            Projection = projection;
        }

        private static bool Valid(double value)
        {
            return !double.IsNaN(value) && Math.Abs(value) <= 1e12;
        }

        // The same direction vector may be stored at any positive scale.
        internal static bool IsTopView(double dx, double dy, double dz)
        {
            return Valid(dx) && Valid(dy) && Valid(dz) && dz > 0 &&
                Math.Abs(dx) <= dz * 1e-9 && Math.Abs(dy) <= dz * 1e-9;
        }

        internal static CadModelView Create(double x, double y, double height, double aspect,
            double targetX, double targetY, double dx, double dy, double dz, double twistDegrees, int mode)
        {
            // A perspective, clipped or oblique view needs a 3D projection.
            if (!Valid(x) || !Valid(y) || !Valid(height) || !Valid(aspect) || !Valid(height * aspect) ||
                !Valid(targetX) || !Valid(targetY) || !Valid(twistDegrees) ||
                !IsTopView(dx, dy, dz) || (mode & 7) != 0 ||
                height < 1e-6 || aspect < 0.05 || aspect > 20) return null;

            // ACadSharp supplies this placeholder for drawings with no authored view.
            if (x == 0 && y == 0 && targetX == 0 && targetY == 0 &&
                height == 10 && aspect == 1 && twistDegrees == 0) return null;

            var projection = Matrix.Identity;
            projection.Translate(-targetX, -targetY);
            projection.Rotate(-twistDegrees);
            double width = height * aspect;
            var frame = new Rect(x - width / 2, y - height / 2, width, height);
            if (frame.Left >= frame.Right || frame.Top >= frame.Bottom) return null;
            return new CadModelView(frame, projection);
        }

        internal static CadModelView FromTable(DxfRecord record)
        {
            if (record == null) return null;
            return Create(record.Number(12, double.NaN), record.Number(22, double.NaN),
                record.Number(45, record.Number(40, double.NaN)), record.Number(41, double.NaN),
                record.Number(17), record.Number(27), record.Number(16), record.Number(26), record.Number(36, 1),
                record.Number(51), record.Integer(71));
        }

        // Only shorten a model-space overview if a few small objects are
        // separated by a large empty gap. Never discard a second sizeable sheet.
        internal static Rect MainBounds(Rect[] shapes, CancellationToken token)
        {
            int n = shapes.Length;
            if (n < MinimumCluster) return Rect.Empty;
            int budget = Math.Min(8, Math.Max(1, n / 50));
            var xs = new double[n];
            var ys = new double[n];
            for (int i = 0; i < n; i++)
            {
                xs[i] = shapes[i].Left + shapes[i].Width / 2;
                ys[i] = shapes[i].Top + shapes[i].Height / 2;
            }
            token.ThrowIfCancellationRequested();
            Array.Sort(xs);
            Array.Sort(ys);
            double span = Math.Max(xs[n - 1 - budget] - xs[budget], ys[n - 1 - budget] - ys[budget]);
            if (span < 1e-6) return Rect.Empty;
            var nearby = new Rect(new Point(xs[budget], ys[budget]), new Point(xs[n - 1 - budget], ys[n - 1 - budget]));
            nearby.Inflate(span, span);
            Rect main = Rect.Empty;
            int outside = 0;
            foreach (Rect shape in shapes)
            {
                token.ThrowIfCancellationRequested();
                if (nearby.IntersectsWith(shape)) main.Union(shape);
                else if (++outside > budget) return Rect.Empty;
            }
            if (outside == 0 || main.IsEmpty) return Rect.Empty;
            double size = Math.Max(main.Width, main.Height);
            var keep = main;
            keep.Inflate(2 * size, 2 * size);
            foreach (Rect shape in shapes)
            {
                if (nearby.IntersectsWith(shape)) continue;
                if (keep.IntersectsWith(shape) || Math.Max(shape.Width, shape.Height) > size * 0.2) return Rect.Empty;
            }
            return main;
        }
    }
}
