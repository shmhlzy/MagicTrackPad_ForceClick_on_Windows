using System;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
using System.Windows.Media;
using System.Xml;

namespace TrackpadForceClick
{
    internal static class OfficePreviewXml
    {
        internal static XmlElement Child(XmlNode parent, string name)
        {
            if (parent == null) return null;
            foreach (XmlNode node in parent.ChildNodes)
                if (node.NodeType == XmlNodeType.Element && node.LocalName == name) return (XmlElement)node;
            return null;
        }

        internal static IEnumerable<XmlElement> Children(XmlNode parent, string name = null)
        {
            if (parent == null) yield break;
            foreach (XmlNode node in parent.ChildNodes)
                if (node.NodeType == XmlNodeType.Element && (name == null || node.LocalName == name))
                    yield return (XmlElement)node;
        }

        internal static string Attribute(XmlElement element, string name)
        {
            if (element != null)
                foreach (XmlAttribute attribute in element.Attributes)
                    if (attribute.LocalName == name && attribute.Prefix != "xmlns") return attribute.Value;
            return string.Empty;
        }

        internal static bool IsOff(string value) { return value == "0" || value == "false" || value == "off"; }

        internal static int Integer(string value, int fallback = 0)
        {
            int parsed;
            return int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out parsed) ? parsed : fallback;
        }

        internal static double Number(string value, double fallback)
        {
            double parsed;
            return double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out parsed) &&
                !double.IsNaN(parsed) && !double.IsInfinity(parsed) ? parsed : fallback;
        }

        internal static double Clamp(double value, double minimum, double maximum)
        {
            return Math.Max(minimum, Math.Min(maximum, value));
        }

        internal static Color? Rgb(string value)
        {
            uint number;
            if ((value.Length != 6 && value.Length != 8) ||
                !uint.TryParse(value, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out number)) return null;
            return Color.FromRgb((byte)(number >> 16), (byte)(number >> 8), (byte)number);
        }

        internal static Color? NamedColor(string value)
        {
            if (string.IsNullOrWhiteSpace(value) || value.Length > 32) return null;
            Color color;
            return NamedColors.Values.TryGetValue(value.Trim(), out color) ? color : (Color?)null;
        }

        private static class NamedColors
        {
            internal static readonly Dictionary<string, Color> Values = Load();

            private static Dictionary<string, Color> Load()
            {
                var colors = new Dictionary<string, Color>(StringComparer.OrdinalIgnoreCase);
                foreach (PropertyInfo property in typeof(Colors).GetProperties(BindingFlags.Public | BindingFlags.Static))
                    if (property.PropertyType == typeof(Color)) colors.Add(property.Name, (Color)property.GetValue(null, null));
                return colors;
            }
        }

        internal static SolidColorBrush Brush(Color color)
        {
            var brush = new SolidColorBrush(color);
            brush.Freeze();
            return brush;
        }

        internal static FontFamily Font(string name)
        {
            name = OfficeFonts.SafeName(name);
            if (name.Length == 0)
                return new FontFamily("Calibri, Microsoft YaHei UI, Segoe UI");
            return new FontFamily(name + ", Microsoft YaHei UI, Segoe UI");
        }
    }

    internal sealed class OfficePreviewTheme
    {
        private static readonly string[] Keys = { "lt1", "dk1", "lt2", "dk2", "accent1", "accent2", "accent3", "accent4",
            "accent5", "accent6", "hlink", "folHlink" };
        private static readonly string[] Defaults = { "FFFFFF", "000000", "E7E6E6", "44546A", "4472C4", "ED7D31", "A5A5A5",
            "FFC000", "5B9BD5", "70AD47", "0563C1", "954F72" };
        private readonly Color[] colors = new Color[Keys.Length];
        private readonly string majorFont, minorFont, majorEast, minorEast;

        internal OfficePreviewTheme(XmlDocument document)
        {
            var elements = OfficePreviewXml.Child(document == null ? null : document.DocumentElement, "themeElements");
            var scheme = OfficePreviewXml.Child(elements, "clrScheme");
            for (int i = 0; i < Keys.Length; i++)
            {
                XmlElement color = OfficePreviewXml.Child(scheme, Keys[i]);
                string rgb = OfficePreviewXml.Attribute(OfficePreviewXml.Child(color, "srgbClr"), "val");
                if (rgb.Length == 0) rgb = OfficePreviewXml.Attribute(OfficePreviewXml.Child(color, "sysClr"), "lastClr");
                colors[i] = OfficePreviewXml.Rgb(rgb) ?? OfficePreviewXml.Rgb(Defaults[i]).Value;
            }
            var fontScheme = OfficePreviewXml.Child(elements, "fontScheme");
            majorFont = FontName(fontScheme, "majorFont", "Cambria");
            minorFont = FontName(fontScheme, "minorFont", "Calibri");
            majorEast = EastName(fontScheme, "majorFont");
            minorEast = EastName(fontScheme, "minorFont");
        }

        private static string FontName(XmlNode scheme, string entry, string fallback)
        {
            var name = OfficePreviewXml.Attribute(OfficePreviewXml.Child(OfficePreviewXml.Child(scheme, entry), "latin"), "typeface");
            return name.Length == 0 ? fallback : name;
        }

        private static string EastName(XmlElement scheme, string name)
        {
            var table = OfficePreviewXml.Child(scheme, name);
            string family = OfficePreviewXml.Attribute(OfficePreviewXml.Child(table, "ea"), "typeface");
            if (family.Length > 0) return family;
            string language = CultureInfo.CurrentUICulture.Name;
            string script = language.StartsWith("ja") ? "Jpan" : language.StartsWith("ko") ? "Hang" :
                language == "zh-TW" || language == "zh-HK" ? "Hant" : "Hans";
            foreach (var font in OfficePreviewXml.Children(table, "font"))
                if (OfficePreviewXml.Attribute(font, "script") == script) return OfficePreviewXml.Attribute(font, "typeface");
            return "Microsoft YaHei UI";
        }

        internal string Font(string key)
        {
            bool major = key.StartsWith("major", StringComparison.OrdinalIgnoreCase);
            if (key.EndsWith("EastAsia", StringComparison.OrdinalIgnoreCase)) return major ? majorEast : minorEast;
            return major ? majorFont : minorFont;
        }

        internal Color? ColorAt(int index) { return index >= 0 && index < colors.Length ? colors[index] : (Color?)null; }

        internal Color? ColorNamed(string key)
        {
            switch (key)
            {
                case "background1": key = "lt1"; break;
                case "background2": key = "lt2"; break;
                case "text1": key = "dk1"; break;
                case "text2": key = "dk2"; break;
                case "hyperlink": key = "hlink"; break;
                case "followedHyperlink": key = "folHlink"; break;
            }
            return ColorAt(Array.IndexOf(Keys, key));
        }

        internal static Color Tint(Color color, double tint)
        {
            tint = OfficePreviewXml.Clamp(tint, -1, 1);
            if (tint == 0) return color;
            double r = color.R / 255d, g = color.G / 255d, b = color.B / 255d;
            double min = Math.Min(r, Math.Min(g, b)), max = Math.Max(r, Math.Max(g, b));
            double light = (min + max) / 2;
            double target = tint < 0 ? light * (1 + tint) : light + (1 - light) * tint;
            if (max == min) return Color.FromRgb(Byte(target), Byte(target), Byte(target));
            double amplitude = Math.Min(target, 1 - target) / Math.Min(light, 1 - light);
            return Color.FromRgb(Byte(target + (r - light) * amplitude), Byte(target + (g - light) * amplitude),
                Byte(target + (b - light) * amplitude));
        }

        private static byte Byte(double value) { return (byte)Math.Round(255 * OfficePreviewXml.Clamp(value, 0, 1)); }
    }
}
