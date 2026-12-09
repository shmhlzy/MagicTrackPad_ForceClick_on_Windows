using System;
using System.Collections.Generic;
using System.Globalization;
using System.Windows;
using System.Windows.Media;
using System.Xml;
using Xml = TrackpadForceClick.PowerPointPackage;

namespace TrackpadForceClick
{
    internal sealed partial class PowerPointDrawing
    {
        private Brush ShapeFill(XmlElement[] properties, XmlElement style)
        {
            foreach (XmlElement node in properties)
            {
                Brush fill;
                if (ReadFill(node, null, out fill)) return fill;
            }
            return ThemeFill(Xml.Child(style, "fillRef"));
        }

        private XmlElement ThemeStyle(string list, int index)
        {
            XmlElement styles = Xml.Child(Xml.Child(Xml.Child(theme, "themeElements"), "fmtScheme"), list);
            if (index <= 0 || styles == null) return null;
            foreach (XmlElement item in Xml.Children(styles))
                if (--index == 0) return item;
            return null;
        }

        private Brush ThemeFill(XmlElement reference)
        {
            int index = (int)Number(reference, "idx", 0);
            XmlElement node = index >= 1001 ? ThemeStyle("bgFillStyleLst", index - 1000) : ThemeStyle("fillStyleLst", index);
            Brush fill;
            ReadFillElement(node, ReadColor(reference, null), out fill);
            return fill;
        }

        private bool ReadFill(XmlElement properties, Color? placeholder, out Brush result)
        {
            foreach (XmlElement fill in Xml.Children(properties))
                if (ReadFillElement(fill, placeholder, out result)) return true;
            result = null;
            return false;
        }

        private bool ReadFillElement(XmlElement fill, Color? placeholder, out Brush result)
        {
            result = null;
            if (fill == null) return false;
            switch (fill.LocalName)
            {
                case "noFill":
                    return true;
                case "solidFill":
                    Color? color = ReadColor(fill, placeholder);
                    if (color.HasValue) result = new SolidColorBrush(color.Value);
                    else partial = true;
                    return true;
                case "gradFill":
                    var gradient = new LinearGradientBrush();
                    foreach (XmlElement point in Xml.Children(Xml.Child(fill, "gsLst"), "gs"))
                    {
                        Color? stop = ReadColor(point, placeholder);
                        if (stop.HasValue) gradient.GradientStops.Add(new GradientStop(stop.Value, Ratio(point, "pos", 0)));
                    }
                    XmlElement line = Xml.Child(fill, "lin");
                    if (line == null) partial = true; // Path gradients use a linear approximation.
                    double angle = Number(line, "ang", 0) / 60000 * Math.PI / 180;
                    double x = Math.Cos(angle) / 2, y = Math.Sin(angle) / 2;
                    gradient.StartPoint = new Point(0.5 - x, 0.5 - y);
                    gradient.EndPoint = new Point(0.5 + x, 0.5 + y);
                    if (gradient.GradientStops.Count != 0) result = gradient;
                    else partial = true;
                    return true;
                case "pattFill":
                    Color? foreground = ReadColor(Xml.Child(fill, "fgClr"), placeholder);
                    if (foreground.HasValue) result = new SolidColorBrush(foreground.Value);
                    partial = true;
                    return true;
                case "blipFill":
                    return true;
                default:
                    return false;
            }
        }

        private Pen ShapeLine(XmlElement[] properties, XmlElement style, bool connector, out XmlElement line)
        {
            XmlElement reference = Xml.Child(style, "lnRef");
            XmlElement template = ThemeStyle("lnStyleLst", (int)Number(reference, "idx", 0));
            line = First(properties, "ln") ?? template;
            Brush brush;
            Color? placeholder = ReadColor(reference, null);
            if (!ReadFill(line, placeholder, out brush) && !ReadFill(template, placeholder, out brush))
            {
                if (line == null && !connector) return null;
                brush = new SolidColorBrush(placeholder ?? Colors.Black);
            }
            if (brush == null) return null;
            double width = Dips(line, "w", Dips(template, "w", 1));
            var pen = new Pen(brush, Math.Max(0.35, Math.Min(width, 128)));
            var dash = Xml.Child(line, "prstDash") ?? Xml.Child(template, "prstDash");
            switch (Xml.Value(dash, "val"))
            {
                case "dash": case "sysDash": pen.DashStyle = DashStyles.Dash; break;
                case "lgDash": pen.DashStyle = new DashStyle(new[] { 8d, 3d }, 0); break;
                case "dot": case "sysDot": pen.DashStyle = DashStyles.Dot; break;
                case "dashDot": case "lgDashDot": case "sysDashDot": pen.DashStyle = DashStyles.DashDot; break;
                case "lgDashDotDot": case "sysDashDotDot": pen.DashStyle = DashStyles.DashDotDot; break;
            }
            if (Xml.Value(line, "cap") == "rnd") pen.StartLineCap = pen.EndLineCap = PenLineCap.Round;
            return pen;
        }

        private Color? ReadColor(XmlElement owner, Color? placeholder)
        {
            foreach (XmlElement node in Xml.Children(owner))
            {
                Color? value = RawColor(node, placeholder);
                if (value.HasValue) return ApplyColorModifiers(node, value.Value);
            }
            return null;
        }

        private Color? RawColor(XmlElement node, Color? placeholder)
        {
            string name = node.GetAttribute("val");
            switch (node.LocalName)
            {
                case "srgbClr":
                    return HexColor(name);
                case "sysClr":
                    return HexColor(node.GetAttribute("lastClr")) ?? (name == "window" ? Colors.White : Colors.Black);
                case "prstClr":
                    if (name.StartsWith("dk", StringComparison.Ordinal)) name = "Dark" + name.Substring(2);
                    if (name.StartsWith("lt", StringComparison.Ordinal)) name = "Light" + name.Substring(2);
                    if (name.StartsWith("med", StringComparison.Ordinal)) name = "Medium" + name.Substring(3);
                    try { return (Color)ColorConverter.ConvertFromString(name); }
                    catch (FormatException) { return null; }
                case "schemeClr":
                    if (name == "phClr") return placeholder;
                    return ThemeColor(name);
                default:
                    return null;
            }
        }

        private Color? ThemeColor(string name)
        {
            XmlElement map = Xml.Child(Xml.Child(slide, "clrMapOvr"), "overrideClrMapping") ??
                Xml.Child(Xml.Child(layout, "clrMapOvr"), "overrideClrMapping") ?? Xml.Child(master, "clrMap");
            string key = Xml.Value(map, name);
            if (key.Length == 0)
            {
                switch (name)
                {
                    case "bg1": key = "lt1"; break;
                    case "bg2": key = "lt2"; break;
                    case "tx1": key = "dk1"; break;
                    case "tx2": key = "dk2"; break;
                    default: key = name; break;
                }
            }
            var colors = Xml.Child(Xml.Child(theme, "themeElements"), "clrScheme");
            foreach (XmlElement item in Xml.Children(Xml.Child(colors, key)))
            {
                if (item.LocalName == "schemeClr") continue;
                Color? color = RawColor(item, null);
                if (color.HasValue) return ApplyColorModifiers(item, color.Value);
            }
            if (key == "lt1" || key == "lt2") return Colors.White;
            if (key == "dk1" || key == "dk2") return Colors.Black;
            return null;
        }

        private static Color? HexColor(string value)
        {
            uint rgb;
            return value.Length == 6 && uint.TryParse(value, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out rgb)
                ? (Color?)Color.FromRgb((byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb) : null;
        }

        private static Color ApplyColorModifiers(XmlElement node, Color value)
        {
            double red = value.R / 255d, green = value.G / 255d, blue = value.B / 255d, alpha = value.A / 255d;
            foreach (XmlElement item in Xml.Children(node))
            {
                double ratio = Ratio(item, "val", 1);
                switch (item.LocalName)
                {
                    case "alpha": alpha = ratio; break;
                    case "alphaMod": alpha *= ratio; break;
                    case "shade":
                    case "lumMod":
                        red *= ratio; green *= ratio; blue *= ratio; break;
                    case "tint":
                        red = red * ratio + 1 - ratio;
                        green = green * ratio + 1 - ratio;
                        blue = blue * ratio + 1 - ratio; break;
                    case "lumOff":
                        red += ratio; green += ratio; blue += ratio; break;
                }
            }
            return Color.FromArgb(Channel(alpha), Channel(red), Channel(green), Channel(blue));
        }

        private static byte Channel(double value) { return (byte)Math.Round(Math.Max(0, Math.Min(1, value)) * 255); }
        private static double Ratio(XmlElement element, string name, double fallback)
        {
            string raw = Xml.Value(element, name);
            double percent;
            if (raw.EndsWith("%", StringComparison.Ordinal) &&
                double.TryParse(raw.Substring(0, raw.Length - 1), NumberStyles.Float, CultureInfo.InvariantCulture, out percent) &&
                !double.IsNaN(percent))
                return Math.Max(0, Math.Min(1, percent / 100));
            return Math.Max(0, Math.Min(1, Number(element, name, fallback * 100000) / 100000));
        }

        private Geometry MakeGeometry(XmlElement preset, XmlElement custom, Rect box, bool connector)
        {
            if (custom != null) return CustomGeometry(custom, box);
            switch (Xml.Value(preset, "prst"))
            {
                case "":
                    if (connector) return new LineGeometry(box.TopLeft, box.BottomRight);
                    return new RectangleGeometry(box);
                case "rect": return new RectangleGeometry(box);
                case "line": case "straightConnector1": return new LineGeometry(box.TopLeft, box.BottomRight);
                case "bentConnector2":
                    return Polygon(box, false, 0, 0, 1, 0, 1, 1);
                case "bentConnector3":
                    return Polygon(box, false, 0, 0, 0.5, 0, 0.5, 1, 1, 1);
                case "ellipse": return new EllipseGeometry(box);
                case "roundRect":
                    double radius = Math.Min(box.Width, box.Height) * Adjustment(preset, "adj", 0.16667, 0.5);
                    return new RectangleGeometry(box, radius, radius);
                case "triangle": return Polygon(box, true, 0.5, 0, 1, 1, 0, 1);
                case "rtTriangle": return Polygon(box, true, 0, 0, 1, 1, 0, 1);
                case "diamond": return Polygon(box, true, 0.5, 0, 1, 0.5, 0.5, 1, 0, 0.5);
                case "parallelogram": return Polygon(box, true, 0.25, 0, 1, 0, 0.75, 1, 0, 1);
                case "hexagon": return Polygon(box, true, 0.25, 0, 0.75, 0, 1, 0.5, 0.75, 1, 0.25, 1, 0, 0.5);
                case "chevron": return Polygon(box, true, 0, 0, 0.67, 0, 1, 0.5, 0.67, 1, 0, 1, 0.33, 0.5);
                case "upArrow": return BlockArrow(box, preset, 0);
                case "rightArrow": return BlockArrow(box, preset, 1);
                case "downArrow": return BlockArrow(box, preset, 2);
                case "leftArrow": return BlockArrow(box, preset, 3);
                default:
                    partial = true;
                    return null;
            }
        }

        private static double Adjustment(XmlElement geometry, string key, double fallback, double maximum)
        {
            foreach (XmlElement guide in Xml.Children(Xml.Child(geometry, "avLst"), "gd"))
            {
                if (guide.GetAttribute("name") != key) continue;
                string formula = guide.GetAttribute("fmla");
                double value;
                if (formula.StartsWith("val ", StringComparison.Ordinal) &&
                    double.TryParse(formula.Substring(4), NumberStyles.Float, CultureInfo.InvariantCulture, out value) &&
                    !double.IsNaN(value))
                    return Math.Max(0, Math.Min(maximum, value / 100000));
            }
            return fallback;
        }

        private static Geometry BlockArrow(Rect box, XmlElement preset, int quarterTurns)
        {
            double inset = (1 - Adjustment(preset, "adj1", 0.5, 1)) / 2;
            bool sideways = quarterTurns % 2 != 0;
            double length = sideways ? box.Width : box.Height;
            double head = Math.Min(1, Math.Min(box.Width, box.Height) / length * Adjustment(preset, "adj2", 0.5, 4));
            double[] points = { 0.5, 0, 1, head, 1 - inset, head, 1 - inset, 1, inset, 1, inset, head, 0, head };
            for (int i = 0; i < points.Length; i += 2)
            {
                double x = points[i], y = points[i + 1];
                switch (quarterTurns)
                {
                    case 1: points[i] = 1 - y; points[i + 1] = x; break;
                    case 2: points[i] = 1 - x; points[i + 1] = 1 - y; break;
                    case 3: points[i] = y; points[i + 1] = 1 - x; break;
                }
            }
            return Polygon(box, true, points);
        }

        private static Geometry Polygon(Rect box, bool closed, params double[] pairs)
        {
            var path = new StreamGeometry();
            using (var context = path.Open())
            {
                context.BeginFigure(new Point(box.X + pairs[0] * box.Width, box.Y + pairs[1] * box.Height), closed, closed);
                for (int i = 2; i < pairs.Length; i += 2)
                    context.LineTo(new Point(box.X + pairs[i] * box.Width, box.Y + pairs[i + 1] * box.Height), true, false);
            }
            return path;
        }

        private Geometry CustomGeometry(XmlElement custom, Rect box)
        {
            var group = new GeometryGroup { FillRule = FillRule.Nonzero };
            int nodes = 0;
            foreach (XmlElement path in Xml.Children(Xml.Child(custom, "pathLst"), "path"))
            {
                double width = Math.Max(1, Number(path, "w", box.Width * 9525));
                double height = Math.Max(1, Number(path, "h", box.Height * 9525));
                var figure = new PathFigure();
                var pieces = new PathGeometry();
                foreach (XmlElement command in Xml.Children(path))
                {
                    if (++nodes > 8192) { partial = true; return group; }
                    var points = new List<Point>(3);
                    foreach (XmlElement point in Xml.Children(command, "pt"))
                        points.Add(new Point(Number(point, "x", 0) * box.Width / width, Number(point, "y", 0) * box.Height / height));
                    switch (command.LocalName)
                    {
                        case "moveTo":
                            if (figure.Segments.Count != 0) { pieces.Figures.Add(figure); figure = new PathFigure(); }
                            if (points.Count == 1) figure.StartPoint = points[0];
                            figure.IsFilled = path.GetAttribute("fill") != "none";
                            break;
                        case "lnTo":
                            if (points.Count == 1) figure.Segments.Add(new LineSegment(points[0], true));
                            break;
                        case "quadBezTo":
                            if (points.Count == 2) figure.Segments.Add(new QuadraticBezierSegment(points[0], points[1], true));
                            break;
                        case "cubicBezTo":
                            if (points.Count == 3) figure.Segments.Add(new BezierSegment(points[0], points[1], points[2], true));
                            break;
                        case "close": figure.IsClosed = true; break;
                        default: partial = true; break;
                    }
                }
                if (figure.Segments.Count != 0) pieces.Figures.Add(figure);
                if (pieces.Figures.Count != 0) group.Children.Add(pieces);
            }
            if (group.Children.Count != 0) return group;
            partial = true;
            return null;
        }

        private static void DrawArrow(DrawingContext draw, Pen pen, XmlElement cap, Point start, Point end)
        {
            string type = Xml.Value(cap, "type");
            if (type.Length == 0 || type == "none") return;
            Vector direction = end - start;
            if (direction.Length < 0.1) return;
            direction.Normalize();
            Vector normal = new Vector(-direction.Y, direction.X);
            double length = Math.Max(4, pen.Thickness * 4);
            double width = length / 2;
            Point basePoint = end - direction * length;
            var head = new StreamGeometry();
            using (var context = head.Open())
            {
                context.BeginFigure(end, type != "arrow", type != "arrow");
                context.LineTo(basePoint + normal * width, true, false);
                if (type == "arrow")
                {
                    context.BeginFigure(end, false, false);
                    context.LineTo(basePoint - normal * width, true, false);
                }
                else context.LineTo(basePoint - normal * width, true, false);
            }
            draw.DrawGeometry(type == "arrow" ? null : pen.Brush, type == "arrow" ? new Pen(pen.Brush, pen.Thickness) : null, head);
        }
    }
}
