using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows.Media;
using System.Xml;
using Xml = TrackpadForceClick.OfficePreviewXml;

namespace TrackpadForceClick
{
    internal sealed class ExcelPreviewFont
    {
        internal string Name = "Calibri";
        internal double Size = 44d / 3;
        internal Color Color = Colors.Black;
        internal bool Bold, Italic, Underline, Strike;
    }

    internal struct ExcelPreviewEdge
    {
        internal Color Color;
        internal double Width;
        internal bool Dashed;
    }

    internal sealed class ExcelPreviewStyle
    {
        internal ExcelPreviewFont Font = new ExcelPreviewFont();
        internal Color? Fill;
        internal ExcelPreviewEdge[] Borders;
        internal int NumberFormat, Indent;
        internal string Horizontal, Vertical;
        internal bool Wrap, CheckBox, UnsupportedControl;
    }

    internal sealed class ExcelPreviewStyles
    {
        private static readonly string[] Indexed = {
            "000000","FFFFFF","FF0000","00FF00","0000FF","FFFF00","FF00FF","00FFFF","000000","FFFFFF","FF0000","00FF00",
            "0000FF","FFFF00","FF00FF","00FFFF","800000","008000","000080","808000","800080","008080","C0C0C0","808080",
            "9999FF","993366","FFFFCC","CCFFFF","660066","FF8080","0066CC","CCCCFF","000080","FF00FF","FFFF00","00FFFF",
            "800080","800000","008080","0000FF","00CCFF","CCFFFF","CCFFCC","FFFF99","99CCFF","FF99CC","CC99FF","FFCC99",
            "3366FF","33CCCC","99CC00","FFCC00","FF9900","FF6600","666699","969696","003366","339966","003300","333300",
            "993300","993366","333399","333333"
        };
        private readonly ExcelPreviewStyle defaultStyle = new ExcelPreviewStyle();
        private readonly ExcelPreviewStyle[] cellFormats;
        private readonly Dictionary<int, string> customNumbers = new Dictionary<int, string>();
        private readonly OfficePreviewTheme theme;
        private readonly Color?[] palette;
        private readonly bool date1904;

        internal ExcelPreviewStyles(XmlDocument source, OfficePreviewTheme theme, bool date1904, XmlDocument features = null)
        {
            this.theme = theme;
            this.date1904 = date1904;
            XmlElement root = source == null ? null : source.DocumentElement;
            palette = Xml.Children(Xml.Child(Xml.Child(root, "colors"), "indexedColors"), "rgbColor").Take(64)
                .Select(node => Xml.Rgb(Xml.Attribute(node, "rgb"))).ToArray();
            ExcelPreviewFont[] fonts = Xml.Children(Xml.Child(root, "fonts"), "font").Take(4096).Select(ReadFont).ToArray();
            Color?[] fills = Xml.Children(Xml.Child(root, "fills"), "fill").Take(4096).Select(ReadFill).ToArray();
            ExcelPreviewEdge[][] borders = Xml.Children(Xml.Child(root, "borders"), "border").Take(4096).Select(ReadBorders).ToArray();
            XmlElement[] inherited = Xml.Children(Xml.Child(root, "cellStyleXfs"), "xf").Take(4096).ToArray();
            var checkboxes = ExcelControls.CheckboxIds(features);
            cellFormats = Xml.Children(Xml.Child(root, "cellXfs"), "xf").Take(4096).Select(node => {
                XmlElement parent = At(inherited, Xml.Integer(Xml.Attribute(node, "xfId"), -1));
                var alignment = Xml.Child(node, "alignment");
                if (alignment == null || Xml.IsOff(Xml.Attribute(node, "applyAlignment"))) alignment = Xml.Child(parent, "alignment");
                var complement = Xml.Children(Xml.Child(node,"extLst"),"ext")
                    .Select(e => Xml.Child(e,"xfComplement")).FirstOrDefault(c => c != null && c.NamespaceURI == ExcelControls.FeatureNamespace);
                bool check = complement != null && checkboxes.Contains(Xml.Integer(Xml.Attribute(complement,"i"),-1));
                return new ExcelPreviewStyle {
                    CheckBox = check, UnsupportedControl = complement != null && !check,
                    Font = At(fonts, StyleId(node, parent, "fontId", "applyFont")) ?? defaultStyle.Font,
                    Fill = At(fills, StyleId(node, parent, "fillId", "applyFill")),
                    Borders = At(borders, StyleId(node, parent, "borderId", "applyBorder")),
                    NumberFormat = StyleId(node, parent, "numFmtId", "applyNumberFormat"),
                    Horizontal = Xml.Attribute(alignment, "horizontal"),
                    Vertical = Xml.Attribute(alignment, "vertical"),
                    Wrap = Xml.Attribute(alignment, "wrapText") == "1" || Xml.Attribute(alignment, "wrapText") == "true",
                    Indent = Math.Max(0, Math.Min(15, Xml.Integer(Xml.Attribute(alignment, "indent"))))
                };
            }).ToArray();
            foreach (XmlElement number in Xml.Children(Xml.Child(root, "numFmts"), "numFmt").Take(4096))
            {
                int id = Xml.Integer(Xml.Attribute(number, "numFmtId"), -1);
                if (id >= 0) customNumbers[id] = Xml.Attribute(number, "formatCode");
            }
        }

        internal ExcelPreviewStyles(ExcelPreviewStyle[] formats, Dictionary<int, string> numbers, bool date1904)
        {
            cellFormats = formats;
            customNumbers = numbers;
            this.date1904 = date1904;
        }

        internal static Color? DefaultIndexedColor(int index)
        {
            return index >= 0 && index < Indexed.Length ? Xml.Rgb(Indexed[index]) : null;
        }

        internal ExcelPreviewStyle At(int index) { return At(cellFormats, index) ?? defaultStyle; }

        internal string FormatNumber(string value, int style)
        {
            int id = At(style).NumberFormat;
            if (id == 0) return value;
            string format;
            customNumbers.TryGetValue(id, out format);
            return ExcelPreviewNumberFormat.Display(value, id, format, date1904);
        }

        private static T At<T>(T[] values, int index) { return index >= 0 && index < values.Length ? values[index] : default(T); }

        private static int StyleId(XmlElement node, XmlElement parent, string attribute, string use)
        {
            string value = Xml.Attribute(node, attribute);
            if (value.Length == 0 || Xml.IsOff(Xml.Attribute(node, use))) value = Xml.Attribute(parent, attribute);
            return Xml.Integer(value);
        }

        internal ExcelTextSpan RichStyle(XmlElement properties)
        {
            string name = Xml.Attribute(Xml.Child(properties,"rFont"),"val");
            if (name.Length == 0) name = Xml.Attribute(Xml.Child(properties,"name"),"val");
            string scheme = Xml.Attribute(Xml.Child(properties,"scheme"),"val");
            if (name.Length == 0 && (scheme == "major" || scheme == "minor")) name = theme.Font(scheme);
            double size = Xml.Number(Xml.Attribute(Xml.Child(properties,"sz"),"val"),0);
            return new ExcelTextSpan {
                Family = name, Size = size > 0 ? Xml.Clamp(size,5,72)*4/3 : 0,
                Ink = ReadColor(Xml.Child(properties,"color")),
                Bold = Xml.Child(properties,"b") == null ? (bool?)null : On(properties,"b"),
                Italic = Xml.Child(properties,"i") == null ? (bool?)null : On(properties,"i"),
                Underline = On(properties,"u") && Xml.Attribute(Xml.Child(properties,"u"),"val") != "none",
                Strike = On(properties,"strike")
            };
        }

        private ExcelPreviewFont ReadFont(XmlElement source)
        {
            string name = Xml.Attribute(Xml.Child(source, "name"), "val");
            string scheme = Xml.Attribute(Xml.Child(source, "scheme"), "val");
            if ((scheme == "major" || scheme == "minor") && !OfficeFonts.IsSymbol(OfficeFonts.SafeName(name)))
                name = theme.Font(scheme);
            var font = new ExcelPreviewFont {
                Name = name.Length == 0 ? "Calibri" : name,
                Size = Xml.Clamp(Xml.Number(Xml.Attribute(Xml.Child(source, "sz"), "val"), 11), 5, 72) * 4 / 3,
                Color = ReadColor(Xml.Child(source, "color")) ?? Colors.Black,
                Bold = On(source, "b"), Italic = On(source, "i"),
                Underline = On(source, "u") && Xml.Attribute(Xml.Child(source, "u"), "val") != "none", Strike = On(source, "strike")
            };
            return font;
        }

        private static bool On(XmlElement parent, string name)
        {
            XmlElement node = Xml.Child(parent, name);
            return node != null && !Xml.IsOff(Xml.Attribute(node, "val"));
        }

        private Color? ReadFill(XmlElement source)
        {
            var pattern = Xml.Child(source, "patternFill");
            return Xml.Attribute(pattern, "patternType") == "solid" ? ReadColor(Xml.Child(pattern, "fgColor")) : null;
        }

        private ExcelPreviewEdge[] ReadBorders(XmlElement source)
        {
            return new[] { Edge(source, "left"), Edge(source, "top"), Edge(source, "right"), Edge(source, "bottom") };
        }

        private ExcelPreviewEdge Edge(XmlElement source, string side)
        {
            var edge = Xml.Child(source, side);
            string style = Xml.Attribute(edge, "style");
            if (style.Length == 0 || style == "none") return new ExcelPreviewEdge();
            return new ExcelPreviewEdge {
                Color = ReadColor(Xml.Child(edge, "color")) ?? Colors.Black,
                Width = style == "thick" || style == "double" ? 2.5 : style.StartsWith("medium", StringComparison.Ordinal) ? 1.5 : 1,
                Dashed = style.IndexOf("dash", StringComparison.OrdinalIgnoreCase) >= 0 || style.IndexOf("dot", StringComparison.OrdinalIgnoreCase) >= 0
            };
        }

        private Color? ReadColor(XmlElement node)
        {
            if (node == null) return null;
            Color? color = Xml.Rgb(Xml.Attribute(node, "rgb"));
            if (!color.HasValue) color = theme.ColorAt(Xml.Integer(Xml.Attribute(node, "theme"), -1));
            if (!color.HasValue)
            {
                int index = Xml.Integer(Xml.Attribute(node, "indexed"), -1);
                color = At(palette, index);
                if (!color.HasValue && index >= 0 && index < Indexed.Length) color = Xml.Rgb(Indexed[index]);
            }
            return color.HasValue ? OfficePreviewTheme.Tint(color.Value, Xml.Number(Xml.Attribute(node, "tint"), 0)) : (Color?)null;
        }
    }
}
