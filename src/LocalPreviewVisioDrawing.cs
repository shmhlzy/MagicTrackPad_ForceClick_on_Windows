using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Xml;
using PixelSize = System.Drawing.Size;

namespace TrackpadForceClick
{
    internal sealed class LocalPreviewVisioDrawing
    {
        private const int ShapeLimit = 2200, RowLimit = 28000, DepthLimit = 24, PixelLimit = 2048;
        private static readonly CultureInfo NumberCulture = CultureInfo.InvariantCulture;
        private static readonly Color[] Palette = {
            Colors.Black, Colors.White, Colors.Red, Colors.Lime, Colors.Blue, Colors.Yellow,
            Colors.Magenta, Colors.Cyan, Colors.Maroon, Colors.Green, Colors.Navy, Colors.Olive,
            Colors.Purple, Colors.Teal, Colors.Silver, Colors.Gray
        };
        private readonly Func<XmlElement, XmlElement> resolveMaster;
        private readonly Func<XmlElement, BitmapSource> readImage;
        private readonly CancellationToken token;
        private readonly double scale;
        private int shapesSeen, rowsSeen, textSeen;
        private bool painted, partial;

        private LocalPreviewVisioDrawing(Func<XmlElement, XmlElement> resolveMaster,
            Func<XmlElement, BitmapSource> readImage, CancellationToken token, double scale)
        {
            this.resolveMaster = resolveMaster;
            this.readImage = readImage;
            this.token = token;
            this.scale = scale;
        }

        internal static BitmapSource Render(XmlElement pageContents, double pageWidth, double pageHeight,
            Func<XmlElement, XmlElement> resolveMaster, Func<XmlElement, BitmapSource> readImage,
            PixelSize maxPixels, CancellationToken token, out bool partial)
        {
            token.ThrowIfCancellationRequested();
            partial = true;
            if (!ValidPageEdge(pageWidth) || !ValidPageEdge(pageHeight)) return null;
            int maxWidth = Math.Max(1, Math.Min(PixelLimit, maxPixels.Width));
            int maxHeight = Math.Max(1, Math.Min(PixelLimit, maxPixels.Height));
            double scale = Math.Min(maxWidth / pageWidth, maxHeight / pageHeight);
            int pixelsWide = Math.Max(1, Math.Min(maxWidth, (int)Math.Ceiling(pageWidth * scale)));
            int pixelsHigh = Math.Max(1, Math.Min(maxHeight, (int)Math.Ceiling(pageHeight * scale)));
            var renderer = new LocalPreviewVisioDrawing(resolveMaster, readImage, token, scale);
            var visual = new DrawingVisual();
            using (DrawingContext draw = visual.RenderOpen())
            {
                draw.DrawRectangle(Brushes.White, null, new Rect(0, 0, pixelsWide, pixelsHigh));
                draw.PushTransform(new MatrixTransform(scale, 0, 0, scale, 0, pageHeight * scale));
                var shapes = pageContents != null && pageContents.LocalName == "Shapes" ? pageContents : Child(pageContents, "Shapes");
                renderer.DrawShapes(draw, shapes, 0);
                draw.Pop();
            }
            partial = renderer.partial;
            if (renderer.shapesSeen > 0 && !renderer.painted && partial) return null;
            token.ThrowIfCancellationRequested();
            var bitmap = new RenderTargetBitmap(pixelsWide, pixelsHigh, 96, 96, PixelFormats.Pbgra32);
            bitmap.Render(visual);
            bitmap.Freeze();
            return bitmap;
        }

        private static bool ValidPageEdge(double value)
        {
            return value >= 0.001 && value <= 10000;
        }

        private void DrawShapes(DrawingContext draw, XmlElement shapes, int depth)
        {
            foreach (var shape in Children(shapes, "Shape"))
            {
                token.ThrowIfCancellationRequested();
                if (shapesSeen >= ShapeLimit || rowsSeen >= RowLimit || depth >= DepthLimit)
                {
                    partial = true;
                    return;
                }
                shapesSeen++;
                if (shape.GetAttribute("Del") != "1") DrawShape(draw, shape, depth);
            }
        }

        private void DrawShape(DrawingContext draw, XmlElement shape, int depth)
        {
            XmlElement master = resolveMaster == null ? null : resolveMaster(shape);
            var sheet = new Part(shape, master);
            double masterWidth = Num(Cell(master, "Width"), 0), masterHeight = Num(Cell(master, "Height"), 0);
            double width = Math.Abs(sheet.Value("Width", masterWidth)), height = Math.Abs(sheet.Value("Height", masterHeight));
            double masterScaleX = MasterScale(width, masterWidth);
            double masterScaleY = MasterScale(height, masterHeight);

            double beginX = sheet.Value("BeginX", double.NaN), beginY = sheet.Value("BeginY", double.NaN);
            double endX = sheet.Value("EndX", double.NaN), endY = sheet.Value("EndY", double.NaN);
            bool endpoints = Finite(beginX) && Finite(beginY) && Finite(endX) && Finite(endY);
            var geometry = Merge(shape, master, "Section", "Geometry", 1024);
            bool hasPosition = Finite(sheet.Value("PinX", double.NaN)) && Finite(sheet.Value("PinY", double.NaN));
            if (endpoints && (geometry.Count == 0 || (!hasPosition && sheet.Value("Angle", 0) == 0)))
            {
                Pen line = Stroke(sheet, false);
                IfVisibleLine(draw, line, sheet, new Point(beginX, -beginY), new Point(endX, -endY));
                if (geometry.Count > 0) partial = true;
                return;
            }

            double locX = sheet.RelativeValue("LocPinX", width / 2, masterScaleX);
            double locY = sheet.RelativeValue("LocPinY", height / 2, masterScaleY);
            double pinX = sheet.Value("PinX", locX), pinY = sheet.Value("PinY", locY);
            double angle = sheet.Value("Angle", 0);
            draw.PushTransform(new MatrixTransform(AtPin(pinX, -pinY, locX, -locY, angle,
                sheet.Value("FlipX", 0) != 0, sheet.Value("FlipY", 0) != 0)));
            try
            {
                bool hadContent = geometry.Count > 0;
                foreach (var section in geometry.Values)
                {
                    if (!section.Deleted) DrawGeometry(draw, sheet, section, width, height, masterScaleX, masterScaleY);
                }
                var foreign = Child(shape, "ForeignData") ?? Child(master, "ForeignData");
                if (foreign != null)
                {
                    hadContent = true;
                    DrawForeign(draw, sheet, foreign, width, height);
                }
                var localChildren = Child(shape, "Shapes");
                var masterChildren = Child(master, "Shapes");
                if (localChildren != null)
                {
                    hadContent = true;
                    DrawShapes(draw, localChildren, depth + 1);
                }
                else if (masterChildren != null)
                {
                    hadContent = true;
                    draw.PushTransform(new ScaleTransform(masterScaleX, masterScaleY));
                    try { DrawShapes(draw, masterChildren, depth + 1); }
                    finally { draw.Pop(); }
                }
                var text = Child(shape, "Text") ?? Child(master, "Text");
                if (text != null && sheet.Value("HideText", 0) == 0)
                    hadContent |= DrawText(draw, sheet, text, width, height, masterScaleX, masterScaleY);
                if (!hadContent && (width > 0 || height > 0 || shape.HasAttribute("Master"))) partial = true;
            }
            finally { draw.Pop(); }
        }

        private static Matrix AtPin(double pinX, double pinY, double locX, double locY,
            double angle, bool flipX, bool flipY)
        {
            var matrix = Matrix.Identity;
            matrix.Translate(-locX, -locY);
            if (flipX || flipY) matrix.Scale(flipX ? -1 : 1, flipY ? -1 : 1);
            if (angle != 0) matrix.Rotate(-angle * 180 / Math.PI);
            matrix.Translate(pinX, pinY);
            return matrix;
        }

        private double MasterScale(double size, double masterSize)
        {
            if (masterSize <= 0 || size <= 0) return 1;
            double ratio = size / masterSize;
            if (ratio >= .0001 && ratio <= 10000) return ratio;
            partial = true;
            return 1;
        }

        private void DrawGeometry(DrawingContext draw, Part shape, Part geometry, double width, double height,
            double masterScaleX, double masterScaleY)
        {
            if (geometry.Value("NoShow", 0) != 0) return;
            Pen pen = Stroke(shape, geometry.Value("NoLine", 0) != 0);
            Brush fill = Fill(shape, geometry.Value("NoFill", 0) != 0);
            if (pen == null && fill == null) return;
            var rows = Merge(geometry.Local, geometry.Master, "Row", null, RowLimit - rowsSeen);
            var path = new StreamGeometry();
            Point cursor = new Point();
            Point? arrowStart = null, second = null, previous = null, arrowEnd = null;
            bool began = false, hasSegments = false, completeFigure = true;
            using (StreamGeometryContext context = path.Open())
            {
                foreach (var row in rows.Values)
                {
                    token.ThrowIfCancellationRequested();
                    if (row.Deleted) continue;
                    if (rowsSeen >= RowLimit) { partial = true; completeFigure = false; break; }
                    rowsSeen++;
                    string type = row.Attribute("T");
                    bool relative = type.StartsWith("Rel", StringComparison.Ordinal);
                    double xScale = relative ? width : masterScaleX;
                    double yScale = relative ? height : masterScaleY;
                    Point point = GeometryPoint(row, "X", "Y", relative, xScale, yScale);
                    if (!Finite(point.X) || !Finite(point.Y)) { partial = true; began = false; completeFigure = false; continue; }
                    switch (type)
                    {
                        case "MoveTo": case "RelMoveTo":
                            context.BeginFigure(point, fill != null, false);
                            began = true;
                            break;
                        case "Ellipse":
                            DrawEllipse(draw, fill, pen, row, point, xScale, yScale);
                            began = false;
                            break;
                        case "LineTo": case "RelLineTo": case "PolylineTo":
                        case "RelCubBezTo": case "RelQuadBezTo":
                        case "ArcTo": case "EllipticalArcTo": case "RelEllipticalArcTo":
                            if (!began) { partial = true; completeFigure = false; break; }
                            var firstEdgeEnd = point;
                            var lastEdgeStart = cursor;
                            if (type == "PolylineTo")
                            {
                                List<Point> vertices = ReadPolyline(row, width, height, masterScaleX, masterScaleY);
                                if (vertices == null) { partial = true; began = false; completeFigure = false; break; }
                                if (vertices.Count > 0)
                                {
                                    firstEdgeEnd = vertices[0];
                                    lastEdgeStart = vertices[vertices.Count - 1];
                                    context.PolyLineTo(vertices, true, true);
                                }
                                context.LineTo(point, true, true);
                            }
                            else if (type == "ArcTo")
                            {
                                double bow = row.RelativeValue("A", 0, Math.Min(masterScaleX, masterScaleY));
                                Vector v = point - cursor;
                                if (Math.Abs(bow) < 0.0000001 || v.Length < 0.0000001)
                                    context.LineTo(point, true, true);
                                else
                                {
                                    Point control = cursor + v / 2 + new Vector(v.Y, -v.X) * (bow / v.Length);
                                    if (!AddArc(context, cursor, control, point, 0, 1))
                                    { partial = true; began = false; completeFigure = false; break; }
                                }
                            }
                            else if (type == "EllipticalArcTo" || type == "RelEllipticalArcTo")
                            {
                                Point control = GeometryPoint(row, "A", "B", relative, xScale, yScale);
                                if (!AddArc(context, cursor, control, point, row.Value("C", 0), row.Value("D", 1)))
                                { partial = true; began = false; completeFigure = false; break; }
                            }
                            else if (type == "RelCubBezTo" || type == "RelQuadBezTo")
                            {
                                Point control = GeometryPoint(row, "A", "B", relative, xScale, yScale);
                                if (!Finite(control.X) || !Finite(control.Y))
                                { partial = true; began = false; completeFigure = false; break; }
                                if (type == "RelCubBezTo")
                                {
                                    Point next = GeometryPoint(row, "C", "D", relative, xScale, yScale);
                                    if (!Finite(next.X) || !Finite(next.Y))
                                    { partial = true; began = false; completeFigure = false; break; }
                                    context.BezierTo(control, next, point, true, true);
                                    lastEdgeStart = next;
                                }
                                else
                                {
                                    context.QuadraticBezierTo(control, point, true, true);
                                    lastEdgeStart = control;
                                }
                                firstEdgeEnd = control;
                            }
                            else context.LineTo(point, true, true);
                            if (!second.HasValue) { arrowStart = cursor; second = firstEdgeEnd; }
                            previous = lastEdgeStart;
                            arrowEnd = point;
                            hasSegments = true;
                            break;
                        default:
                            partial = true;
                            began = false;
                            completeFigure = false;
                            break;
                    }
                    cursor = point;
                }
            }
            if (!hasSegments) return;
            draw.DrawGeometry(completeFigure ? fill : null, pen, path);
            if (pen != null && completeFigure && arrowStart.HasValue)
            {
                Arrow(draw, pen, shape.Value("BeginArrow", 0), arrowStart.Value, second.Value);
                Arrow(draw, pen, shape.Value("EndArrow", 0), arrowEnd.Value, previous.Value);
            }
            painted = true;
        }

        private static Point GeometryPoint(Part row, string nameX, string nameY, bool relative,
            double xScale, double yScale)
        {
            double x = relative ? row.Value(nameX, double.NaN) * xScale : row.RelativeValue(nameX, double.NaN, xScale);
            double y = relative ? row.Value(nameY, double.NaN) * yScale : row.RelativeValue(nameY, double.NaN, yScale);
            return new Point(x, -y);
        }

        private List<Point> ReadPolyline(Part row, double width, double height, double masterScaleX, double masterScaleY)
        {
            string local = PolylineValue(Cell(row.Local, "A"));
            bool inherited = local.Length == 0;
            string formula = inherited ? PolylineValue(Cell(row.Master, "A")) : local;
            const string prefix = "POLYLINE(";
            if (formula.Length < prefix.Length + 4 || formula.Length > 49152 ||
                !formula.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) || !formula.EndsWith(")", StringComparison.Ordinal))
                return null;
            string[] parameters = formula.Substring(prefix.Length, formula.Length - prefix.Length - 1).Split(',');
            if ((parameters.Length & 1) != 0 || parameters.Length < 2) return null;
            int count = (parameters.Length - 2) / 2;
            if (count > 4096 || count > RowLimit - rowsSeen) return null;
            double xType = Parse(parameters[0], double.NaN), yType = Parse(parameters[1], double.NaN);
            if ((xType != 0 && xType != 1) || (yType != 0 && yType != 1)) return null;
            double sx = xType == 0 ? width : inherited ? masterScaleX : 1;
            double sy = yType == 0 ? height : inherited ? masterScaleY : 1;
            var result = new List<Point>(count);
            for (int i = 2; i < parameters.Length; i += 2)
            {
                token.ThrowIfCancellationRequested();
                double x = Parse(parameters[i], double.NaN) * sx;
                double y = Parse(parameters[i + 1], double.NaN) * sy;
                if (!Finite(x) || !Finite(y)) return null;
                result.Add(new Point(x, -y));
            }
            rowsSeen += count;
            return result;
        }

        private static string PolylineValue(XmlElement cell)
        {
            if (cell == null) return string.Empty;
            string value = cell.GetAttribute("V").Trim();
            return value.Length == 0 ? cell.GetAttribute("F").Trim() : value;
        }

        private void DrawEllipse(DrawingContext draw, Brush fill, Pen pen, Part row, Point center, double sx, double sy)
        {
            Point primary = GeometryPoint(row, "A", "B", false, sx, sy);
            Point lateral = GeometryPoint(row, "C", "D", false, sx, sy);
            Vector a = primary - center, b = lateral - center;
            if (!Finite(a.Length) || !Finite(b.Length) || a.Length <= 0 || b.Length <= 0 || Math.Abs(a * b) > a.Length * b.Length * .02)
            { partial = true; return; }
            draw.PushTransform(new RotateTransform(Math.Atan2(a.Y, a.X) * 180 / Math.PI, center.X, center.Y));
            draw.DrawEllipse(fill, pen, center, a.Length, b.Length);
            draw.Pop();
            painted = true;
        }

        private static bool AddArc(StreamGeometryContext context, Point start, Point control, Point end,
            double rotation, double ratio)
        {
            if (!Finite(control.X) || !Finite(control.Y) || ratio <= 0 || ratio > 1000) return false;
            var axes = Matrix.Identity;
            axes.Rotate(rotation * 180 / Math.PI);
            axes.Scale(1, ratio);
            Vector t = axes.Transform(control - start), e = axes.Transform(end - start);
            double cross = Vector.CrossProduct(t, e);
            if (Math.Abs(cross) < 0.00000001) return false;
            var center = new Vector((t.LengthSquared * e.Y - e.LengthSquared * t.Y) / (2 * cross),
                (e.LengthSquared * t.X - t.LengthSquared * e.X) / (2 * cross));
            double radius = center.Length;
            if (!Finite(radius) || !Finite(radius / ratio) || radius <= 0) return false;
            double startAngle = Math.Atan2(-center.Y, -center.X);
            double endAngle = Math.Atan2(e.Y - center.Y, e.X - center.X);
            double sweep = ((cross > 0 ? endAngle - startAngle : startAngle - endAngle) + 2 * Math.PI) % (2 * Math.PI);
            context.ArcTo(end, new Size(radius, radius / ratio), -rotation * 180 / Math.PI,
                sweep > Math.PI, cross > 0 ? SweepDirection.Clockwise : SweepDirection.Counterclockwise, true, true);
            return true;
        }

        private Pen Stroke(Part shape, bool noLine)
        {
            double pattern = shape.Value("LinePattern", 1);
            if (noLine || pattern == 0 || shape.Value("HideLine", 0) != 0) return null;
            double thickness = shape.Value("LineWeight", 0.01);
            if (thickness <= 0) thickness = 0.75 / scale;
            var pen = new Pen(BrushFor(shape.Raw("LineColor"), Colors.Black, shape.Value("LineColorTrans", 0)), thickness);
            if (pattern == 2) pen.DashStyle = DashStyles.Dash;
            else if (pattern == 3) pen.DashStyle = DashStyles.Dot;
            else if (pattern == 4) pen.DashStyle = DashStyles.DashDot;
            else if (pattern != 1) partial = true;
            return pen;
        }

        private Brush Fill(Part shape, bool noFill)
        {
            double pattern = shape.Value("FillPattern", 1);
            if (noFill || pattern == 0 || shape.Value("HideFill", 0) != 0) return null;
            if (pattern != 1 || shape.Value("FillGradientEnabled", 0) != 0) partial = true;
            string color = shape.Raw("FillForegnd");
            // A themed master can omit its foreground while the instance saves
            // the actual background color and white label/outline.
            if ((color.Length == 0 || color == "Themed") && shape.Raw("FillBkgnd").Length != 0)
            {
                partial = true;
                return BrushFor(shape.Raw("FillBkgnd"), Colors.White, shape.Value("FillBkgndTrans", 0));
            }
            return BrushFor(color, Colors.White, shape.Value("FillForegndTrans", 0));
        }

        private Brush BrushFor(string value, Color fallback, double transparency)
        {
            int index;
            uint rgb;
            Color color = fallback;
            if (value.Length == 7 && value[0] == '#' && uint.TryParse(value.Substring(1), NumberStyles.HexNumber, NumberCulture, out rgb))
                color = Color.FromRgb((byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb);
            else if (int.TryParse(value, NumberStyles.None, NumberCulture, out index) && index < Palette.Length)
                color = Palette[index];
            else if (value.Length != 0) partial = true;
            return new SolidColorBrush(color) { Opacity = Math.Max(0, Math.Min(1, 1 - transparency)) };
        }

        private void IfVisibleLine(DrawingContext draw, Pen pen, Part shape, Point start, Point end)
        {
            if (pen == null) return;
            draw.DrawLine(pen, start, end);
            Arrow(draw, pen, shape.Value("BeginArrow", 0), start, end);
            Arrow(draw, pen, shape.Value("EndArrow", 0), end, start);
            painted = true;
        }

        private void Arrow(DrawingContext draw, Pen pen, double type, Point tip, Point from)
        {
            if (type == 0) return;
            Vector facing = tip - from;
            if (facing.Length < .000001) return;
            facing.Normalize();
            double length = Math.Max(pen.Thickness * 5, 5 / scale);
            Point center = tip - facing * length;
            Vector across = new Vector(facing.Y, -facing.X) * length * .33;
            if (type != 1 && type != 2 && type != 4 && type != 13) partial = true;
            var arrow = new StreamGeometry();
            using (var drawing = arrow.Open())
            {
                bool open = type == 1 || type == 2;
                drawing.BeginFigure(center + across, !open, !open);
                drawing.LineTo(tip, true, true);
                drawing.LineTo(center - across, true, true);
            }
            draw.DrawGeometry(pen.Brush, new Pen(pen.Brush, pen.Thickness), arrow);
        }

        private void DrawForeign(DrawingContext draw, Part shape, XmlElement foreign, double width, double height)
        {
            BitmapSource bitmap = readImage == null ? null : readImage(foreign);
            double w = shape.Value("ImgWidth", width), h = shape.Value("ImgHeight", height);
            if (bitmap == null || w <= 0 || h <= 0) { partial = true; return; }
            draw.DrawImage(bitmap, new Rect(shape.Value("ImgOffsetX", 0), -shape.Value("ImgOffsetY", 0) - h, w, h));
            painted = true;
        }

        private bool DrawText(DrawingContext draw, Part sheet, XmlElement text, double width, double height,
            double sx, double sy)
        {
            string value = text.InnerText.TrimEnd('\r', '\n');
            if (string.IsNullOrWhiteSpace(value)) return false;
            int count = Math.Min(1000, Math.Min(value.Length, Math.Max(0, 18000 - textSeen)));
            if (count < value.Length)
            {
                partial = true;
                if (count == 0) return false;
                value = value.Substring(0, count) + "…";
            }
            textSeen += count;
            Part character = Row(sheet, "Character"), paragraph = Row(sheet, "Paragraph");
            double fontSize = Math.Max(.018, Math.Min(2, character.Value("Size", 11.0 / 72)));
            int style = (int)character.Value("Style", 0);
            var face = new Typeface(new FontFamily("Segoe UI"), (style & 2) != 0 ? FontStyles.Italic : FontStyles.Normal,
                (style & 1) != 0 ? FontWeights.Bold : FontWeights.Normal, FontStretches.Normal);
            Brush fg = BrushFor(character.Raw("Color"), Colors.Black, character.Value("ColorTrans", 0));
            double textWidth = Math.Max(.2, sheet.RelativeValue("TxtWidth", width, sx));
            double textHeight = Math.Max(fontSize * 1.2, sheet.RelativeValue("TxtHeight", height, sy));
            double locX = sheet.RelativeValue("TxtLocPinX", textWidth / 2, sx);
            double locY = sheet.RelativeValue("TxtLocPinY", textHeight / 2, sy);
            double pinX = sheet.RelativeValue("TxtPinX", width / 2, sx);
            double pinY = sheet.RelativeValue("TxtPinY", height / 2, sy);
            double left = Math.Max(0, sheet.Value("LeftMargin", 0)), right = Math.Max(0, sheet.Value("RightMargin", 0));
            double top = Math.Max(0, sheet.Value("TopMargin", 0)), bottom = Math.Max(0, sheet.Value("BottomMargin", 0));
            double horiz = paragraph.Value("HorzAlign", 1);
            double vert = sheet.Value("VerticalAlign", 1);
            var formatted = new FormattedText(value, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, face, fontSize, fg, 1);
            if ((style & 4) != 0) formatted.SetTextDecorations(TextDecorations.Underline);
            formatted.MaxTextWidth = Math.Max(.025, textWidth - left - right);
            formatted.TextAlignment = horiz == 0 ? TextAlignment.Left :
                horiz == 2 ? TextAlignment.Right : horiz == 3 ? TextAlignment.Justify : TextAlignment.Center;
            double spare = textHeight - top - bottom - formatted.Height;
            double y = -textHeight + top + (vert == 0 ? 0 : vert == 2 ? spare : spare / 2);
            draw.PushTransform(new MatrixTransform(AtPin(pinX, -pinY, locX, -locY, sheet.Value("TxtAngle", 0), false, false)));
            draw.DrawText(formatted, new Point(left, y));
            draw.Pop();
            painted = true;
            return true;
        }

        private static Part Row(Part shape, string sectionName)
        {
            return new Part(Child(Section(shape.Local, sectionName), "Row"), Child(Section(shape.Master, sectionName), "Row"));
        }

        private static XmlElement Section(XmlElement node, string name)
        {
            foreach (var section in Children(node, "Section"))
                if (section.GetAttribute("N") == name) return section;
            return null;
        }

        private SortedDictionary<int, Part> Merge(XmlElement local, XmlElement master, string tag, string name, int limit)
        {
            var result = new SortedDictionary<int, Part>();
            Collect(result, master, tag, name, limit, false);
            Collect(result, local, tag, name, limit, true);
            return result;
        }

        private void Collect(SortedDictionary<int, Part> target, XmlElement node, string tag, string name, int limit, bool local)
        {
            int offset = 0;
            foreach (var item in Children(node, tag))
            {
                token.ThrowIfCancellationRequested();
                if (name != null && name != item.GetAttribute("N")) continue;
                int index;
                if (!int.TryParse(item.GetAttribute("IX"), NumberStyles.None, NumberCulture, out index)) index = offset;
                offset++;
                Part existing;
                if (!target.TryGetValue(index, out existing) && target.Count >= limit) { partial = true; return; }
                target[index] = local ? new Part(item, existing.Master) : new Part(null, item);
            }
        }

        private static bool Finite(double value)
        {
            return value >= -100000 && value <= 100000;
        }

        private static double Num(XmlElement cell, double fallback)
        {
            return cell == null ? fallback : Parse(cell.GetAttribute("V"), fallback);
        }

        private static double Parse(string value, double fallback)
        {
            double result;
            return double.TryParse(value, NumberStyles.Float, NumberCulture, out result) && Finite(result) ? result : fallback;
        }

        private static XmlElement Child(XmlElement node, string tag)
        {
            foreach (var element in Children(node, tag)) return element;
            return null;
        }

        private static XmlElement Cell(XmlElement node, string name)
        {
            foreach (var cell in Children(node, "Cell"))
                if (cell.GetAttribute("N") == name) return cell;
            return null;
        }

        private static IEnumerable<XmlElement> Children(XmlElement node, string tag)
        {
            for (XmlNode child = node == null ? null : node.FirstChild; child != null; child = child.NextSibling)
            {
                var element = child as XmlElement;
                if (element != null && element.LocalName == tag) yield return element;
            }
        }

        private struct Part
        {
            internal readonly XmlElement Local, Master;
            internal Part(XmlElement local, XmlElement master) { Local = local; Master = master; }
            internal bool Deleted { get { return (Local ?? Master).GetAttribute("Del") == "1"; } }
            internal string Attribute(string name)
            {
                string value = Local == null ? string.Empty : Local.GetAttribute(name);
                return value.Length == 0 && Master != null ? Master.GetAttribute(name) : value;
            }
            internal string Raw(string name)
            {
                XmlElement local = Cell(Local, name), master = Cell(Master, name);
                string value = local == null ? string.Empty : local.GetAttribute("V");
                return value.Length == 0 && master != null ? master.GetAttribute("V") : value;
            }
            internal double Value(string name, double fallback) { return Parse(Raw(name), fallback); }
            internal double RelativeValue(string name, double fallback, double inheritedScale)
            {
                double local = Num(Cell(Local, name), double.NaN);
                if (Finite(local)) return local;
                double master = Num(Cell(Master, name), double.NaN) * inheritedScale;
                return Finite(master) ? master : fallback;
            }
        }
    }
}
