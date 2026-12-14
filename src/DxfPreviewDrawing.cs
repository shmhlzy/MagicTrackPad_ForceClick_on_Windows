using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using PixelSize = System.Drawing.Size;

namespace TrackpadForceClick
{
    internal sealed class DxfPreviewDrawing
    {
        private const int DrawingLimit = 60000, BlockDepthLimit = 24, VertexLimit = 24000;
        private const double Epsilon = 1e-10;
        private readonly DxfPreviewDocument document;
        private readonly CancellationToken token;
        private readonly List<Graphic> graphics = new List<Graphic>();
        private readonly HashSet<string> activeBlocks = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private Rect bounds = Rect.Empty;
        private int visits;
        private bool partial;

        private struct Graphic
        {
            internal Geometry Shape;
            internal Geometry Clip;
            internal string Layer;
            internal Color Color;
            internal bool Filled;
        }

        private struct Vertex
        {
            internal Point Point;
            internal double Bulge;
        }

        private DxfPreviewDrawing(DxfPreviewDocument document, CancellationToken token)
        {
            this.document = document;
            this.token = token;
        }

        internal static BitmapSource Read(Stream input, PixelSize limit, CancellationToken token, out bool partial,
            out string footer, bool orientLimit = false)
        {
            return Read(DxfPreviewDocument.Read(input, token), limit, token, out partial, out footer, orientLimit);
        }

        internal static BitmapSource Read(DxfPreviewDocument document, PixelSize limit, CancellationToken token,
            out bool partial, out string footer, bool orientLimit)
        {
            var drawing = new DxfPreviewDrawing(document, token);
            var model = drawing.document.Entities.Where(entity => entity.Integer(67) != 1 &&
                (string.IsNullOrEmpty(entity.Text(410)) || entity.Text(410).Equals("Model", StringComparison.OrdinalIgnoreCase))).ToList();
            footer = null;
            int sheets = document.Sheets.Count;
            string pages = sheets == 0 ? "" : " · " + sheets + " 页";
            if (document.SavedView != null && model.Count != 0)
            {
                var scene = drawing.Model(model);
                var view = document.SavedView;
                var saved = scene.Render(limit, orientLimit, view.Frame, view.Projection, true);
                if (HasContent(saved, token))
                {
                    footer = "保存视图" + pages;
                    partial = scene.partial;
                    return saved;
                }
            }
            if (sheets != 0)
            {
                var byName = drawing.document.Entities.ToLookup(e => e.Text(410), StringComparer.OrdinalIgnoreCase);
                var byOwner = drawing.document.Entities.ToLookup(e => e.Text(330), StringComparer.OrdinalIgnoreCase);
                var blocks = drawing.document.Blocks.Values.ToLookup(b => b.Handle, StringComparer.OrdinalIgnoreCase);
                foreach (var sheet in drawing.document.Sheets.OrderBy(s => s.Order))
                {
                    token.ThrowIfCancellationRequested();
                    if (drawing.visits >= DrawingLimit) { drawing.partial = true; break; }
                    var paper = byName[sheet.Name];
                    if (!string.IsNullOrEmpty(sheet.BlockHandle))
                    {
                        var owned = byOwner[sheet.BlockHandle];
                        if (owned.Any()) paper = paper.Union(owned);
                        else if (!paper.Any())
                        {
                            var block = blocks[sheet.BlockHandle].FirstOrDefault();
                            if (block != null) paper = block.Entities;
                        }
                    }
                    drawing.VisitSheet(paper, model);
                    if (drawing.graphics.Count == 0) continue;
                    footer = sheet.Footer(drawing.document.Sheets.Count);
                    break;
                }
            }
            else if (model.Count == 0 && drawing.document.Entities.Count != 0)
            {
                string layout = drawing.document.Entities[0].Text(410);
                var paper = drawing.document.Entities.Where(entity => String.Equals(entity.Text(410), layout,
                    StringComparison.OrdinalIgnoreCase));
                drawing.VisitSheet(paper, model);
            }
            if (drawing.graphics.Count == 0 && model.Count != 0)
            {
                var scene = drawing.Model(model);
                scene.partial |= drawing.partial;
                drawing = scene;
                if (sheets != 0) footer = "模型空间" + pages;
                if (scene.graphics.Count >= CadModelView.MinimumCluster && scene.visits < DrawingLimit)
                {
                    Rect main = CadModelView.MainBounds(scene.graphics.Select(g => g.Shape.Bounds).ToArray(), token);
                    if (!main.IsEmpty)
                    {
                        var focused = scene.Render(limit, orientLimit, main, Matrix.Identity, false);
                        if (HasContent(focused, token))
                        {
                            footer = "主体范围" + pages;
                            partial = scene.partial;
                            return focused;
                        }
                    }
                }
            }
            partial = drawing.partial;
            return drawing.Render(limit, orientLimit, drawing.bounds, Matrix.Identity, false);
        }

        private DxfPreviewDrawing modelDrawing;

        private DxfPreviewDrawing Model(List<DxfRecord> model)
        {
            if (modelDrawing == null)
            {
                modelDrawing = new DxfPreviewDrawing(document, token);
                modelDrawing.Visit(model, Matrix.Identity, "0", Colors.Black);
            }
            return modelDrawing;
        }

        private void VisitSheet(IEnumerable<DxfRecord> paper, List<DxfRecord> model)
        {
            foreach (DxfRecord item in paper)
            {
                token.ThrowIfCancellationRequested();
                if (item.Type != "VIEWPORT")
                {
                    Visit(new[] { item }, Matrix.Identity, "0", Colors.Black);
                    continue;
                }
                if (++visits > DrawingLimit) { partial = true; return; }
                if (item.Integer(69) == 1 || item.Integer(68, 1) == 0 || item.Integer(60) != 0) continue;
                Matrix placement;
                Rect clip;
                if (!TryViewport(item, out placement, out clip)) { partial = true; continue; }
                var source = Model(model);
                partial |= source.partial;
                var clipping = new RectangleGeometry(clip);
                clipping.Freeze();
                var frozenLayers = new HashSet<string>(item.Groups.Where(group => group.Code == 331)
                    .Select(group => group.Value.Trim()), StringComparer.OrdinalIgnoreCase);
                foreach (Graphic graphic in source.graphics)
                {
                    token.ThrowIfCancellationRequested();
                    if (++visits > DrawingLimit) { partial = true; return; }
                    DxfRecord layer;
                    if (frozenLayers.Count != 0 && document.Layers.TryGetValue(graphic.Layer, out layer) &&
                        frozenLayers.Contains(layer.Text(5).Trim())) continue;
                    var extent = graphic.Shape.Bounds;
                    extent.Transform(placement);
                    extent.Intersect(clip);
                    if (extent.IsEmpty) continue;
                    Geometry shape = graphic.Shape.Clone();
                    shape.Transform = new MatrixTransform(Combined(shape.Transform.Value, placement));
                    shape.Freeze();
                    bounds.Union(extent);
                    graphics.Add(new Graphic { Shape = shape, Color = graphic.Color, Filled = graphic.Filled,
                        Layer = graphic.Layer, Clip = clipping });
                }
            }
        }

        private static bool TryViewport(DxfRecord viewport, out Matrix placement, out Rect clip)
        {
            placement = Matrix.Identity;
            clip = Rect.Empty;
            double width = viewport.Number(40), height = viewport.Number(41), viewHeight = viewport.Number(45);
            // A parallel top view has a planar transform and rectangular clipping.
            if (width <= Epsilon || height <= Epsilon || viewHeight <= Epsilon ||
                Math.Abs(viewport.Number(16)) > Epsilon || Math.Abs(viewport.Number(26)) > Epsilon ||
                viewport.Number(36, 1) <= 0 || (viewport.Integer(90) & (1 | 2 | 4 | 65536)) != 0)
                return false;
            Point center = viewport.Point(10), target = viewport.Point(17), viewCenter = viewport.Point(12);
            placement.Translate(-target.X, -target.Y);
            placement.Rotate(-viewport.Number(51));
            placement.Translate(-viewCenter.X, -viewCenter.Y);
            placement.Scale(height / viewHeight, height / viewHeight);
            placement.Translate(center.X, center.Y);
            if (!Finite(placement.OffsetX) || !Finite(placement.OffsetY) ||
                !Finite(placement.M11) || !Finite(placement.M12) || !Finite(placement.M21) || !Finite(placement.M22))
                return false;
            clip = new Rect(center.X - width / 2, center.Y - height / 2, width, height);
            return true;
        }

        private void Visit(IEnumerable<DxfRecord> entities, Matrix transform, string parentLayer, Color inherited)
        {
            foreach (var entity in entities)
            {
                token.ThrowIfCancellationRequested();
                if (++visits > DrawingLimit) { partial = true; return; }
                if (entity.Integer(60) != 0) continue;
                string layerName = entity.Text(8).Trim();
                if (layerName.Length == 0 || layerName == "0") layerName = parentLayer;
                DxfRecord layer;
                document.Layers.TryGetValue(layerName, out layer);
                if (layer != null && (layer.Integer(62, 7) < 0 || (layer.Integer(70) & 1) != 0)) continue;
                Color color = EntityColor(entity, layer, inherited);
                if (!IsPlanar(entity) && entity.Type != "LINE" && entity.Type != "3DFACE") { partial = true; continue; }

                Geometry shape;
                bool filled = false;
                switch (entity.Type)
                {
                    case "LINE": shape = new LineGeometry(entity.Point(10), entity.Point(11)); break;
                    case "CIRCLE":
                        double radius = entity.Number(40);
                        if (radius <= 0) { partial = true; continue; }
                        shape = new EllipseGeometry(entity.Point(10), radius, radius);
                        break;
                    case "ARC": shape = CircularArc(entity); break;
                    case "ELLIPSE": shape = EllipticArc(entity); break;
                    case "LWPOLYLINE": shape = Polyline(ReadVertices(entity), (entity.Integer(70) & 1) != 0); break;
                    case "POLYLINE":
                        if ((entity.Integer(70) & (16 | 64)) != 0 || entity.Vertices.Count > VertexLimit)
                        { partial = true; continue; }
                        shape = Polyline(entity.Vertices.Select(record => new Vertex { Point = record.Point(10), Bulge = record.Number(42) }).ToArray(),
                            (entity.Integer(70) & 1) != 0);
                        break;
                    case "SPLINE": shape = Spline(entity); break;
                    case "3DFACE": shape = Polygon(entity, false); break;
                    case "SOLID":
                    case "TRACE": shape = Polygon(entity, true); filled = true; break;
                    case "WIPEOUT":
                        shape = Wipeout(entity);
                        color = Colors.White;
                        filled = true;
                        break;
                    case "TEXT":
                    case "MTEXT":
                    case "ATTRIB":
                        shape = TextOutline(entity);
                        filled = true;
                        if (shape == null) continue;
                        break;
                    case "INSERT": Insert(entity, transform, layerName, color); continue;
                    case "DIMENSION":
                        DrawBlock(entity.Text(2), transform, layerName, color);
                        continue;
                    case "VIEWPORT":
                    case "ATTDEF":
                    case "SEQEND":
                        continue;
                    default:
                        partial = true;
                        continue;
                }
                if (shape == null) { partial = true; continue; }
                if (!transform.IsIdentity)
                    shape.Transform = new MatrixTransform(Combined(shape.Transform.Value, transform));
                Rect extent = shape.Bounds;
                if (extent.IsEmpty || !Finite(extent.Left) || !Finite(extent.Right) ||
                    !Finite(extent.Top) || !Finite(extent.Bottom))
                { partial = true; continue; }
                shape.Freeze();
                bounds.Union(extent);
                graphics.Add(new Graphic { Shape = shape, Color = color, Filled = filled, Layer = layerName });
            }
        }

        private static bool IsPlanar(DxfRecord record)
        {
            return Math.Abs(record.Number(210)) < Epsilon && Math.Abs(record.Number(220)) < Epsilon && record.Number(230, 1) > 0;
        }

        private void Insert(DxfRecord record, Matrix outer, string layer, Color color)
        {
            string name = record.Text(2);
            DxfBlock block;
            if (!document.Blocks.TryGetValue(name, out block)) { partial = true; return; }
            if (block.Entities.Count == 0) return;
            int columns = Math.Max(1, record.Integer(70, 1)), rows = Math.Max(1, record.Integer(71, 1));
            if ((long)columns * rows > DrawingLimit) { partial = true; return; }
            Point origin = record.Point(10);
            Matrix basis = Matrix.Identity;
            basis.Translate(-block.BasePoint.X, -block.BasePoint.Y);
            basis.Scale(record.Number(41, 1), record.Number(42, 1));
            for (int row = 0; row < rows && visits < DrawingLimit; row++)
            for (int col = 0; col < columns && visits < DrawingLimit; col++)
            {
                token.ThrowIfCancellationRequested();
                Matrix placement = basis;
                placement.Translate(col * record.Number(44), row * record.Number(45));
                placement.Rotate(record.Number(50));
                placement.Translate(origin.X, origin.Y);
                placement.Append(outer);
                DrawBlock(name, placement, layer, color);
            }
        }

        private void DrawBlock(string name, Matrix placement, string layer, Color color)
        {
            token.ThrowIfCancellationRequested();
            if (++visits > DrawingLimit) { partial = true; return; }
            // Blocks can reference other blocks, including broken circular references.
            DxfBlock block;
            if (!document.Blocks.TryGetValue(name, out block) || activeBlocks.Count >= BlockDepthLimit ||
                !Finite(placement.M11) || !Finite(placement.M12) || !Finite(placement.M21) ||
                !Finite(placement.M22) || !Finite(placement.OffsetX) || !Finite(placement.OffsetY) || !activeBlocks.Add(name))
            { partial = true; return; }
            try { Visit(block.Entities, placement, layer, color); }
            finally { activeBlocks.Remove(name); }
        }

        private static Matrix Combined(Matrix inner, Matrix outer)
        {
            inner.Append(outer);
            return inner;
        }

        private static Geometry CircularArc(DxfRecord record)
        {
            Point center = record.Point(10);
            double radius = record.Number(40), angle = record.Number(50), end = record.Number(51);
            if (radius <= 0) return null;
            double sweep = PositiveAngle(end - angle, 360);
            if (sweep < Epsilon) return Math.Abs(end - angle) < Epsilon ? null : new EllipseGeometry(center, radius, radius);
            Point startPoint = Polar(center, radius, angle), endPoint = Polar(center, radius, angle + sweep);
            var figure = new PathFigure { StartPoint = startPoint, IsFilled = false };
            figure.Segments.Add(new ArcSegment(endPoint, new Size(radius, radius), 0, sweep > 180, SweepDirection.Clockwise, true));
            return new PathGeometry(new[] { figure });
        }

        private static Point Polar(Point center, double radius, double degrees)
        {
            double radians = degrees * Math.PI / 180;
            return new Point(center.X + radius * Math.Cos(radians), center.Y + radius * Math.Sin(radians));
        }

        private static double PositiveAngle(double angle, double period) { return (angle % period + period) % period; }

        private static Geometry EllipticArc(DxfRecord record)
        {
            Point origin = record.Point(10), majorPoint = record.Point(11);
            var major = new Vector(majorPoint.X, majorPoint.Y);
            double ratio = record.Number(40);
            if (major.Length < Epsilon || ratio <= 0) return null;
            var minor = new Vector(-major.Y * ratio, major.X * ratio);
            double from = record.Number(41), to = record.Number(42, Math.PI * 2);
            double sweep = PositiveAngle(to - from, Math.PI * 2);
            if (sweep < Epsilon) sweep = Math.PI * 2;
            var points = new Point[97];
            for (int i = 0; i < points.Length; i++)
            {
                double parameter = from + sweep * i / (points.Length - 1);
                points[i] = origin + major * Math.Cos(parameter) + minor * Math.Sin(parameter);
            }
            return PathOfPoints(points, false, false);
        }

        private static Vertex[] ReadVertices(DxfRecord record, int xCode = 10)
        {
            var vertices = new List<Vertex>();
            var vertex = new Vertex();
            bool hasX = false;
            foreach (var group in record.Groups)
            {
                double value = DxfRecord.ParseNumber(group.Value);
                if (group.Code == xCode)
                {
                    if (hasX) vertices.Add(vertex);
                    if (vertices.Count >= VertexLimit) return new Vertex[0];
                    vertex = new Vertex { Point = new Point(value, 0) };
                    hasX = true;
                }
                else if (hasX && group.Code == xCode + 10) vertex.Point.Y = value;
                else if (hasX && xCode == 10 && group.Code == 42) vertex.Bulge = value;
            }
            if (hasX) vertices.Add(vertex);
            return vertices.ToArray();
        }

        private static Geometry Polyline(Vertex[] vertices, bool closed)
        {
            if (vertices.Length < 2) return null;
            var path = new StreamGeometry();
            using (var draw = path.Open())
            {
                draw.BeginFigure(vertices[0].Point, false, false);
                for (int i = 1; i < vertices.Length; i++) BulgeSegment(draw, vertices[i - 1], vertices[i].Point);
                if (closed) BulgeSegment(draw, vertices[vertices.Length - 1], vertices[0].Point);
            }
            return path;
        }

        private static void BulgeSegment(StreamGeometryContext draw, Vertex origin, Point end)
        {
            double bulge = origin.Bulge, length = (end - origin.Point).Length;
            if (Math.Abs(bulge) < Epsilon || length < Epsilon)
            {
                draw.LineTo(end, true, false);
                return;
            }
            double radius = length * (1 + bulge * bulge) / (4 * Math.Abs(bulge));
            if (!Finite(radius)) { draw.LineTo(end, true, false); return; }
            draw.ArcTo(end, new Size(radius, radius), 0, Math.Abs(bulge) > 1,
                bulge > 0 ? SweepDirection.Clockwise : SweepDirection.Counterclockwise, true, false);
        }

        private static Geometry Polygon(DxfRecord record, bool filled)
        {
            return PathOfPoints(filled ? new[] { record.Point(10), record.Point(11), record.Point(13), record.Point(12) } :
                new[] { record.Point(10), record.Point(11), record.Point(12), record.Point(13) }, true, filled);
        }

        private static Geometry Wipeout(DxfRecord record)
        {
            double width = record.Number(13, 1), height = record.Number(23, 1);
            if (width <= 0 || height <= 0 || record.Integer(290) != 0) return null;
            var points = ReadVertices(record, 14).Select(vertex => vertex.Point).ToArray();
            if (points.Length == 0 || record.Integer(280, 1) == 0)
                points = new[] { new Point(-0.5, -0.5), new Point(width - 0.5, height - 0.5) };
            if (points.Length == 2)
            {
                Point first = points[0], last = points[1];
                points = new[] { first, new Point(last.X, first.Y), last, new Point(first.X, last.Y) };
            }
            if (points.Length < 3) return null;
            Point origin = record.Point(10);
            var u = (Vector)record.Point(11);
            var v = (Vector)record.Point(12);
            for (int i = 0; i < points.Length; i++)
                points[i] = origin + u * (points[i].X + 0.5) + v * (height - points[i].Y - 0.5);
            return PathOfPoints(points, true, true);
        }

        private static Geometry PathOfPoints(Point[] points, bool closed, bool filled)
        {
            if (points.Length < 2) return null;
            var path = new StreamGeometry();
            using (var draw = path.Open())
            {
                draw.BeginFigure(points[0], filled, closed);
                for (int i = 1; i < points.Length; i++) draw.LineTo(points[i], true, false);
            }
            return path;
        }

        private Geometry Spline(DxfRecord record)
        {
            var points = ReadVertices(record).Select(vertex => vertex.Point).ToArray();
            int degree = record.Integer(71);
            var knots = record.Groups.Where(group => group.Code == 40).Select(group => DxfRecord.ParseNumber(group.Value)).ToArray();
            var weights = record.Groups.Where(group => group.Code == 41).Select(group => DxfRecord.ParseNumber(group.Value)).ToArray();
            if (degree < 1 || degree > 8 || points.Length <= degree || points.Length > 1024 ||
                knots.Length != points.Length + degree + 1 || (weights.Length != 0 && weights.Length != points.Length) ||
                weights.Any(value => value <= 0)) return null;
            for (int i = 1; i < knots.Length; i++) if (knots[i] < knots[i - 1]) return null;
            var curve = new List<Point>();
            int samples = Math.Max(1, Math.Min(16, 800 / (points.Length - degree)));
            var x = new double[degree + 1];
            var y = new double[degree + 1];
            var w = new double[degree + 1];
            for (int span = degree; span < points.Length; span++)
            {
                token.ThrowIfCancellationRequested();
                if (knots[span] == knots[span + 1]) continue;
                for (int step = 0; step <= samples; step++)
                {
                    double u = knots[span] + (knots[span + 1] - knots[span]) * step / samples;
                    for (int k = 0; k <= degree; k++)
                    {
                        int index = span - degree + k;
                        w[k] = weights.Length == 0 ? 1 : weights[index];
                        x[k] = points[index].X * w[k];
                        y[k] = points[index].Y * w[k];
                    }
                    for (int level = 1; level <= degree; level++)
                    for (int k = degree; k >= level; k--)
                    {
                        int index = span - degree + k;
                        double width = knots[index + degree + 1 - level] - knots[index];
                        double weight = width == 0 ? 0 : (u - knots[index]) / width;
                        x[k] = Mix(x[k - 1], x[k], weight);
                        y[k] = Mix(y[k - 1], y[k], weight);
                        w[k] = Mix(w[k - 1], w[k], weight);
                    }
                    if (w[degree] > 0) curve.Add(new Point(x[degree] / w[degree], y[degree] / w[degree]));
                }
            }
            return PathOfPoints(curve.ToArray(), (record.Integer(70) & 1) != 0, false);
        }

        private static double Mix(double first, double second, double weight)
        {
            return first * (1 - weight) + second * weight;
        }

        private static Geometry TextOutline(DxfRecord record)
        {
            var raw = new StringBuilder();
            bool multiline = record.Type == "MTEXT";
            if (multiline)
                foreach (DxfGroup group in record.Groups)
                {
                    if (group.Code != 3 || raw.Length >= 4096) continue;
                    raw.Append(group.Value, 0, Math.Min(group.Value.Length, 4096 - raw.Length));
                }
            string tail = record.Text(1);
            raw.Append(tail, 0, Math.Min(tail.Length, 4096 - raw.Length));
            string value = raw.ToString().Replace("%%d", "°").Replace("%%p", "±").Replace("%%c", "⌀");
            if (multiline)
            {
                value = Regex.Replace(value, @"\\[AaCcFfHhQqTtWw][^;\\]*;|\\[LlOoKk]|[{}]", string.Empty);
                value = value.Replace(@"\P", "\n").Replace(@"\N", "\n").Replace(@"\~", " ").TrimEnd('\n');
            }
            value = Regex.Replace(value, @"\\U\+([a-fA-F0-9]{4})", match =>
                ((char)Int32.Parse(match.Groups[1].Value, NumberStyles.HexNumber, CultureInfo.InvariantCulture)).ToString());
            double height = record.Number(40);
            if (height < Epsilon || height > 1e7 || string.IsNullOrWhiteSpace(value)) return null;
            var text = new FormattedText(value, CultureInfo.CurrentCulture, FlowDirection.LeftToRight,
                new Typeface("Microsoft YaHei UI"), 12, Brushes.Black, 1.0);
            Geometry outline = text.BuildGeometry(new Point());
            if (outline.IsEmpty()) return null;
            if (outline.IsFrozen) outline = outline.Clone();
            Point origin = record.Point(10);
            double alignment = 0, baseline = text.Baseline;
            if (multiline)
            {
                int attachment = Math.Max(1, Math.Min(9, record.Integer(71, 1))) - 1;
                alignment = (attachment % 3) / 2d;
                baseline = text.Height * (attachment / 3) / 2;
            }
            else
            {
                int horizontal = record.Integer(72), vertical = record.Integer(73);
                if (horizontal != 0 || vertical != 0) origin = record.Point(11);
                alignment = horizontal == 1 || horizontal == 4 ? 0.5 : horizontal == 2 ? 1 : 0;
                if (vertical == 2) baseline /= 2;
                if (vertical == 3) baseline = 0;
            }
            double angle = record.Number(50);
            if (multiline && record.Text(11).Length != 0)
                angle = Math.Atan2(record.Number(21), record.Number(11)) * 180 / Math.PI;
            var matrix = Matrix.Identity;
            matrix.Translate(-alignment * text.Width, -baseline);
            matrix.Scale(height / 12, -height / 12);
            matrix.Rotate(angle);
            matrix.Translate(origin.X, origin.Y);
            outline.Transform = new MatrixTransform(matrix);
            return outline;
        }

        // A frame can intersect entity bounds while containing no actual pixels
        // (for example, the empty middle of a large rectangle).
        private static bool HasContent(BitmapSource bitmap, CancellationToken token)
        {
            if (bitmap == null) return false;
            int w = bitmap.PixelWidth, h = bitmap.PixelHeight;
            var row = new int[w];
            int xMin = w, xMax = -1, yMin = h;
            for (int y = 0; y < h; y++)
            {
                token.ThrowIfCancellationRequested();
                bitmap.CopyPixels(new Int32Rect(0, y, w, 1), row, w * 4, 0);
                for (int x = 0; x < w; x++)
                {
                    if ((row[x] & 0x00ffffff) == 0x00ffffff) continue;
                    xMin = Math.Min(xMin, x); xMax = Math.Max(xMax, x); yMin = Math.Min(yMin, y);
                    if (xMax - xMin >= w * 0.05 || y - yMin >= h * 0.05) return true;
                }
            }
            return false;
        }

        private BitmapSource Render(PixelSize limit, bool orientLimit, Rect frame, Matrix projection, bool exact)
        {
            if (graphics.Count == 0 || frame.IsEmpty) return null;
            if (orientLimit && frame.Height > frame.Width)
                limit = new PixelSize(limit.Height, limit.Width);
            int maxWidth = Math.Max(1, Math.Min(LocalPreviewCad.MaxPreviewEdge, limit.Width));
            int maxHeight = Math.Max(1, Math.Min(LocalPreviewCad.MaxPreviewEdge, limit.Height));
            double padding = Math.Min(14, Math.Min(maxWidth, maxHeight) / 5d);
            double drawingWidth = Math.Max(Epsilon, frame.Width), drawingHeight = Math.Max(Epsilon, frame.Height);
            // Only fitted views get extra margins. The saved view already includes them.
            double inset = exact || orientLimit ? 0 : padding;
            double scale = Math.Min((maxWidth - 2 * inset) / drawingWidth, (maxHeight - 2 * inset) / drawingHeight);
            if (orientLimit && !exact) scale /= 1.04;
            double marginX = orientLimit && !exact ? drawingWidth * scale * 0.02 : inset;
            double marginY = orientLimit && !exact ? drawingHeight * scale * 0.02 : inset;
            int width = Math.Max(1, Math.Min(maxWidth, (int)Math.Ceiling(frame.Width * scale + 2 * marginX)));
            int height = Math.Max(1, Math.Min(maxHeight, (int)Math.Ceiling(frame.Height * scale + 2 * marginY)));
            var visual = new DrawingVisual();
            var pens = new Dictionary<Color, Pen>();
            using (var draw = visual.RenderOpen())
            {
                draw.DrawRectangle(Brushes.White, null, new Rect(0, 0, width, height));
                projection.Append(new Matrix(scale, 0, 0, -scale,
                    marginX - frame.Left * scale, marginY + frame.Bottom * scale));
                draw.PushTransform(new MatrixTransform(projection));
                foreach (Graphic graphic in graphics)
                {
                    token.ThrowIfCancellationRequested();
                    Rect extent = graphic.Shape.Bounds;
                    extent.Transform(projection);
                    if (extent.Right < -1 || extent.Left > width + 1 || extent.Bottom < -1 || extent.Top > height + 1) continue;
                    Pen pen;
                    if (!pens.TryGetValue(graphic.Color, out pen))
                    {
                        pen = new Pen(new SolidColorBrush(graphic.Color), 1.15 / scale);
                        pen.Freeze();
                        pens.Add(graphic.Color, pen);
                    }
                    if (graphic.Clip != null) draw.PushClip(graphic.Clip);
                    draw.DrawGeometry(graphic.Filled ? pen.Brush : null, graphic.Filled ? null : pen, graphic.Shape);
                    if (graphic.Clip != null) draw.Pop();
                }
                draw.Pop();
            }
            var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
            bitmap.Render(visual);
            bitmap.Freeze();
            return bitmap;
        }

        private static Color EntityColor(DxfRecord entity, DxfRecord layer, Color inherited)
        {
            int rgb = entity.Integer(420, -1);
            if (rgb >= 0) return Rgb(rgb);
            int index = entity.Integer(62, 256);
            if (index == 0) return inherited;
            if (index == 256)
            {
                if (layer == null) return Colors.Black;
                rgb = layer.Integer(420, -1);
                if (rgb >= 0) return Rgb(rgb);
                index = layer.Integer(62, 7);
            }
            return IndexedColor(index);
        }

        private static Color Rgb(int rgb) { return Color.FromRgb((byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb); }

        private static readonly Color[] FirstColors = {
            Colors.Black, Colors.Red, Colors.Goldenrod, Colors.Green, Colors.DarkCyan, Colors.Blue, Colors.Magenta,
            Colors.Black, Colors.DimGray, Colors.DarkGray
        };
        private static readonly int[] ShadeLevels = { 235, 165, 127, 76, 38 };

        private static Color IndexedColor(int index)
        {
            if (index >= 0 && index < FirstColors.Length) return FirstColors[index];
            if (index >= 250 && index <= 255)
            {
                byte gray = (byte)(51 + (index - 250) * 34);
                return Color.FromRgb(gray, gray, gray);
            }
            if (index < 10 || index > 249) return Colors.Black;
            int hue = (index - 10) / 10, level = (index - 10) % 10;
            int high = ShadeLevels[level / 2], low = level % 2 == 0 ? 0 : high / 2;
            int rising = low + (high - low) * (hue % 4) / 4;
            int falling = high + low - rising;
            switch (hue / 4)
            {
                case 0: return Color.FromRgb((byte)high, (byte)rising, (byte)low);
                case 1: return Color.FromRgb((byte)falling, (byte)high, (byte)low);
                case 2: return Color.FromRgb((byte)low, (byte)high, (byte)rising);
                case 3: return Color.FromRgb((byte)low, (byte)falling, (byte)high);
                case 4: return Color.FromRgb((byte)rising, (byte)low, (byte)high);
                default: return Color.FromRgb((byte)high, (byte)low, (byte)falling);
            }
        }

        private static bool Finite(double number) { return !double.IsNaN(number) && !double.IsInfinity(number) && Math.Abs(number) < 1e14; }
    }
}
