using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Xml;
using PixelSize = System.Drawing.Size;
using Xml = TrackpadForceClick.PowerPointPackage;

namespace TrackpadForceClick
{
    internal sealed partial class PowerPointDrawing
    {
        private const int PixelLimit = 2048;
        private const int ShapeLimit = 1200;
        private const int GroupDepthLimit = 20;
        private const int RenderBudgetMs = 1800;
        private readonly PowerPointPackage package;
        private readonly string slidePart, layoutPart, masterPart;
        private readonly XmlElement slide, layout, master, theme;
        private readonly Stopwatch elapsed = Stopwatch.StartNew();
        private readonly Dictionary<string, BitmapSource> images = new Dictionary<string, BitmapSource>(StringComparer.Ordinal);
        private int shapes;
        private bool painted, partial;

        private PowerPointDrawing(PowerPointPackage package, string slidePart, XmlElement slide)
        {
            this.package = package;
            this.slidePart = slidePart;
            this.slide = slide;
            bool layoutPreview = slide.LocalName == "sldLayout";
            layoutPart = slide.LocalName == "sld" ? package.Target(slidePart, "slideLayout") : null;
            masterPart = package.Target(layoutPreview ? slidePart : layoutPart, "slideMaster");
            layout = package.Read(layoutPart, optional: true);
            master = package.Read(masterPart, optional: true);
            theme = package.Read(package.Target(slide.LocalName == "sldMaster" ? slidePart : masterPart, "theme"), optional: true);
            partial = (layoutPart != null && layout == null) || (masterPart != null && master == null);
        }

        internal static BitmapSource Render(PowerPointPackage package, string slidePart, XmlElement slide,
            double width, double height, PixelSize maxPixels, out bool partial)
        {
            partial = false;
            if (!ValidEdge(width) || !ValidEdge(height)) return null;
            double scale = Math.Min(Math.Max(1, Math.Min(PixelLimit, maxPixels.Width)) / width,
                Math.Max(1, Math.Min(PixelLimit, maxPixels.Height)) / height);
            int pixelWidth = Math.Max(1, Math.Min(PixelLimit, (int)Math.Round(width * scale)));
            int pixelHeight = Math.Max(1, Math.Min(PixelLimit, (int)Math.Round(height * scale)));
            var renderer = new PowerPointDrawing(package, slidePart, slide);
            var visual = new DrawingVisual();
            var bounds = new Rect(0, 0, width, height);
            using (DrawingContext draw = visual.RenderOpen())
            {
                draw.PushTransform(new ScaleTransform(pixelWidth / width, pixelHeight / height));
                draw.PushClip(new RectangleGeometry(bounds));
                renderer.DrawBackground(draw, bounds);
                if (!Disabled(slide, "showMasterSp"))
                {
                    if (!Disabled(renderer.layout, "showMasterSp"))
                        renderer.DrawTree(draw, Xml.ShapeTree(renderer.master), renderer.masterPart, false, 0);
                    renderer.DrawTree(draw, Xml.ShapeTree(renderer.layout), renderer.layoutPart, false, 0);
                }
                renderer.DrawTree(draw, Xml.ShapeTree(slide), slidePart, true, 0);
                draw.Pop();
                draw.Pop();
            }
            partial = renderer.partial;
            if (!renderer.painted && renderer.partial) return null;
            package.Token.ThrowIfCancellationRequested();
            var bitmap = new RenderTargetBitmap(pixelWidth, pixelHeight, 96, 96, PixelFormats.Pbgra32);
            bitmap.Render(visual);
            bitmap.Freeze();
            return bitmap;
        }

        private void DrawBackground(DrawingContext draw, Rect bounds)
        {
            draw.DrawRectangle(Brushes.White, null, bounds);
            XmlElement background = Xml.Child(Xml.Child(slide, "cSld"), "bg");
            string part = slidePart;
            if (background == null)
            {
                background = Xml.Child(Xml.Child(layout, "cSld"), "bg");
                part = layoutPart;
            }
            if (background == null)
            {
                background = Xml.Child(Xml.Child(master, "cSld"), "bg");
                part = masterPart;
            }
            XmlElement properties = Xml.Child(background, "bgPr");
            XmlElement reference = Xml.Child(background, "bgRef");
            if (properties != null)
            {
                if (DrawPicture(draw, Xml.Child(properties, "blipFill"), part, bounds)) return;
                Brush backgroundFill;
                if (ReadFill(properties, null, out backgroundFill) && backgroundFill != null)
                    draw.DrawRectangle(backgroundFill, null, bounds);
            }
            else if (reference != null)
            {
                Brush fill = ThemeFill(reference);
                if (fill != null) draw.DrawRectangle(fill, null, bounds);
            }
        }

        private void DrawTree(DrawingContext draw, XmlElement tree, string part, bool inherit, int depth)
        {
            foreach (XmlElement item in Xml.Children(tree))
            {
                package.Token.ThrowIfCancellationRequested();
                if (++shapes > ShapeLimit || depth >= GroupDepthLimit ||
                    elapsed.ElapsedMilliseconds >= (PreviewNetwork.IsReading ? 30000 : RenderBudgetMs))
                {
                    partial = true;
                    return;
                }
                if (item.LocalName == "nvGrpSpPr" || item.LocalName == "grpSpPr" || item.LocalName == "extLst") continue;
                if (Enabled(Xml.Descendant(NonVisual(item), "cNvPr"), "hidden")) continue;
                XmlElement placeholder = Placeholder(item);
                if (!inherit && placeholder != null) continue;
                DrawShape(draw, item, part, placeholder, depth);
            }
        }

        private void DrawShape(DrawingContext draw, XmlElement shape, string part, XmlElement placeholder, int depth)
        {
            bool group = shape.LocalName == "grpSp";
            bool connector = shape.LocalName == "cxnSp";
            XmlElement inheritedLayout = FindPlaceholder(layout, placeholder, true);
            XmlElement inheritedMaster = FindPlaceholder(master, Placeholder(inheritedLayout) ?? placeholder, false);
            XmlElement properties = Xml.Child(shape, group ? "grpSpPr" : "spPr");
            XmlElement layoutProperties = Xml.Child(inheritedLayout, "spPr");
            XmlElement masterProperties = Xml.Child(inheritedMaster, "spPr");
            XmlElement position = Xml.Child(properties, "xfrm") ?? Xml.Child(shape, "xfrm") ??
                Xml.Child(layoutProperties, "xfrm") ?? Xml.Child(masterProperties, "xfrm");
            XmlElement offset = Xml.Child(position, "off"), extent = Xml.Child(position, "ext");
            double width = Dips(extent, "cx", -1), height = Dips(extent, "cy", -1);
            if (width < 0 || height < 0 || width > 32768 || height > 32768)
            {
                partial = true;
                return;
            }
            double x = Dips(offset, "x", 0), y = Dips(offset, "y", 0);
            double rotation = Number(position, "rot", 0) / 60000;
            Matrix transform = Matrix.Identity;
            transform.Translate(-width / 2, -height / 2);
            transform.Scale(Enabled(position, "flipH") ? -1 : 1, Enabled(position, "flipV") ? -1 : 1);
            transform.Rotate(rotation % 360);
            transform.Translate(x + width / 2, y + height / 2);
            draw.PushTransform(new MatrixTransform(transform));
            var bounds = new Rect(0, 0, Math.Max(0.01, width), Math.Max(0.01, height));
            try
            {
                if (group)
                {
                    XmlElement childExtent = Xml.Child(position, "chExt"), childOffset = Xml.Child(position, "chOff");
                    double sx = width / Math.Max(0.01, Dips(childExtent, "cx", width));
                    double sy = height / Math.Max(0.01, Dips(childExtent, "cy", height));
                    draw.PushTransform(new MatrixTransform(sx, 0, 0, sy,
                        -Dips(childOffset, "x", 0) * sx, -Dips(childOffset, "y", 0) * sy));
                    try { DrawTree(draw, shape, part, false, depth + 1); }
                    finally { draw.Pop(); }
                    return;
                }
                if (shape.LocalName == "pic")
                {
                    if (!DrawPicture(draw, Xml.Child(shape, "blipFill"), part, bounds)) partial = true;
                    return;
                }
                if (shape.LocalName != "sp" && !connector)
                {
                    partial = true;
                    return;
                }

                var effective = new[] { properties, layoutProperties, masterProperties };
                XmlElement geometry = First(effective, "prstGeom");
                XmlElement custom = First(effective, "custGeom");
                XmlElement style = Xml.Child(shape, "style") ?? Xml.Child(inheritedLayout, "style") ?? Xml.Child(inheritedMaster, "style");
                bool pictureFill = DrawPicture(draw, First(effective, "blipFill"), part, bounds);
                Brush fill = pictureFill || connector ? null : ShapeFill(effective, style);
                XmlElement line;
                Pen pen = ShapeLine(effective, style, connector, out line);
                if (fill != null || pen != null)
                {
                    Geometry path = MakeGeometry(geometry, custom, bounds, connector);
                    if (path != null)
                    {
                        draw.DrawGeometry(fill, pen, path);
                        painted = true;
                    }
                    if (pen != null && (connector || Xml.Value(geometry, "prst") == "line"))
                    {
                        DrawArrow(draw, pen, Xml.Child(line, "headEnd"), new Point(width, height), new Point());
                        DrawArrow(draw, pen, Xml.Child(line, "tailEnd"), new Point(), new Point(width, height));
                    }
                }
                if (Xml.Child(properties, "effectLst") != null || Xml.Child(properties, "sp3d") != null) partial = true;
                DrawText(draw, shape, inheritedLayout, inheritedMaster, placeholder, style, bounds);
            }
            finally { draw.Pop(); }
        }

        private static XmlElement NonVisual(XmlElement shape)
        {
            foreach (XmlElement child in Xml.Children(shape))
                if (child.LocalName.StartsWith("nv", StringComparison.Ordinal)) return child;
            return null;
        }

        private static XmlElement Placeholder(XmlElement shape) { return Xml.Descendant(Xml.Child(NonVisual(shape), "nvPr"), "ph"); }

        private static XmlElement FindPlaceholder(XmlElement page, XmlElement match, bool preferIndex)
        {
            if (match == null) return null;
            string type = PlaceholderType(match), index = match.GetAttribute("idx");
            XmlElement fallback = null;
            foreach (XmlElement shape in Xml.Children(Xml.ShapeTree(page), "sp"))
            {
                XmlElement candidate = Placeholder(shape);
                if (candidate == null) continue;
                string candidateType = PlaceholderType(candidate);
                if (preferIndex && index.Length != 0 && candidate.GetAttribute("idx") == index) return shape;
                if (candidateType == type) fallback = shape;
            }
            return fallback;
        }

        private static string PlaceholderType(XmlElement placeholder)
        {
            switch (Xml.Value(placeholder, "type"))
            {
                case "ctrTitle": return "title";
                case "subTitle": case "body": case "obj": case "": return "body";
                default: return placeholder.GetAttribute("type");
            }
        }

        private static XmlElement First(IEnumerable<XmlElement> nodes, string name)
        {
            foreach (XmlElement node in nodes)
            {
                XmlElement value = Xml.Child(node, name);
                if (value != null) return value;
            }
            return null;
        }

        private static bool ValidEdge(double size) { return size >= 1 && size <= 32768; }
        internal static double Dips(XmlElement source, string name, double fallback)
        {
            return Number(source, name, fallback * 9525) / 9525;
        }

        private static double Number(XmlElement source, string name, double fallback)
        {
            double value;
            return double.TryParse(Xml.Value(source, name), NumberStyles.Float, CultureInfo.InvariantCulture, out value) &&
                !double.IsNaN(value) && !double.IsInfinity(value) && Math.Abs(value) < 10000000000d ? value : fallback;
        }

        private static bool Enabled(XmlElement source, string name)
        {
            string value = Xml.Value(source, name);
            return value == "1" || value == "true";
        }

        private static bool Disabled(XmlElement source, string name)
        {
            string value = Xml.Value(source, name);
            return value == "0" || value == "false";
        }
    }
}
