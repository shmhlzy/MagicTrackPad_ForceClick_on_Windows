using System;
using System.Collections.Generic;
using System.Globalization;
using System.Windows;
using System.Windows.Media;

namespace TrackpadForceClick
{
    // One bounded cache per preview. Document strings may only name a family, never a font URI.
    internal sealed class OfficeFonts : IDisposable
    {
        private readonly Dictionary<string, FontFamily> families =
            new Dictionary<string, FontFamily>(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> missing = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> restored = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        internal OfficeEmbeddedFonts Embedded;
        internal bool UnknownControl, UnsupportedFont;
        internal bool Substituted { get { return UnsupportedFont || missing.Count > restored.Count; } }
        internal void MarkRestored(string name) { if (missing.Contains(name)) restored.Add(name); }
        public void Dispose() { if (Embedded != null) Embedded.Dispose(); }
        internal bool HasWarnings { get { return UnknownControl || Substituted; } }
        internal string Summary(string summary)
        {
            if (Substituted) summary += " · 部分字体已替代";
            if (UnknownControl) summary += " · 部分控件请在原文件中核对";
            return summary;
        }

        internal static string SafeName(string name)
        {
            if (name == "Calibri" || name == "Microsoft YaHei UI" || name == "Segoe UI" ||
                name == "Segoe UI Symbol" || name == "Arial" || name == "Times New Roman" || IsSymbol(name)) return name;
            if (string.IsNullOrWhiteSpace(name) || name.Length > 96 ||
                name.IndexOfAny(new[] { '/', '\\', ':', '#', ',', '\0', '\n', '\r', '%' }) >= 0) return "";
            name = name.Trim().TrimStart('@');
            switch (name.ToUpperInvariant())
            {
                case "WINGDINGS": case "WINGDINGS 1": case "WINGDINGS-REGULAR": return "Wingdings";
                case "WINGDINGS2": case "WINGDINGS 2": case "WINGDINGS2-REGULAR": return "Wingdings 2";
                case "WINGDINGS3": case "WINGDINGS 3": case "WINGDINGS3-REGULAR": return "Wingdings 3";
                case "WEBDINGS": case "WEBDINGS-REGULAR": return "Webdings";
                case "SYMBOL": case "SYMBOLMT": return "Symbol";
                default: return name;
            }
        }

        internal static bool IsSymbol(string name)
        {
            return name == "Wingdings" || name == "Wingdings 2" || name == "Wingdings 3" ||
                name == "Webdings" || name == "Symbol";
        }

        internal static bool IsPrivate(char c) { return c >= '\uf000' && c <= '\uf0ff'; }

        internal static bool EastAsian(char c)
        {
            return (c >= '\u2e80' && c <= '\u9fff') || (c >= '\uac00' && c <= '\ud7af') ||
                (c >= '\uf900' && c <= '\ufaff') || (c >= '\uff01' && c <= '\uffef');
        }

        internal static bool TrySymbol(string hex, out char glyph)
        {
            glyph = '\0';
            ushort value;
            if (string.IsNullOrEmpty(hex) || hex.Length > 4 ||
                !ushort.TryParse(hex, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out value) ||
                char.IsControl((char)value) || char.IsSurrogate((char)value) || value >= 0xfffe) return false;
            glyph = (char)value;
            return true;
        }

        // Only substitute a symbol when the source explicitly associated it with this font.
        internal static string PlainSymbol(string family, char value)
        {
            family = SafeName(family);
            int code = IsPrivate(value) ? value - 0xf000 : value;
            if (family == "Wingdings 2")
            {
                switch (code)
                {
                    case 0x50: return "✓";
                    case 0x51: return "✗";
                    case 0x52: return "☑";
                    case 0x53: case 0x54: return "☒";
                    case 0x55: return "⊗";
                }
            }
            if (family == "Wingdings")
            {
                switch (code)
                {
                    case 0x6c: return "●";
                    case 0x6e: return "■";
                    case 0x6f: return "□";
                    case 0xfb: return "✗";
                    case 0xfc: return "✓";
                    case 0xfd: return "☒";
                    case 0xfe: return "☑";
                }
            }
            return IsPrivate(value) || (IsSymbol(family) && code < 256) ? "〔符号〕" : value.ToString();
        }

        internal FontFamily Family(string name)
        {
            string safe = SafeName(name);
            if (safe.Length == 0) { UnsupportedFont |= !string.IsNullOrEmpty(name); safe = "Calibri"; }
            FontFamily family;
            if (families.TryGetValue(safe, out family)) return family;
            if (families.Count >= 96) { UnsupportedFont = true; return SystemFonts.MessageFontFamily; }
            GlyphTypeface glyphs;
            try { if (!new Typeface(safe).TryGetGlyphTypeface(out glyphs)) missing.Add(safe); }
            catch (ArgumentException) { missing.Add(safe); }
            catch (System.IO.IOException) { missing.Add(safe); }
            catch (System.IO.FileFormatException) { missing.Add(safe); }
            family = OfficePreviewXml.Font(safe);
            families.Add(safe, family);
            return family;
        }

        internal bool Missing(string name)
        {
            string safe = SafeName(name);
            if (!families.ContainsKey(safe)) Family(safe);
            return safe.Length == 0 || missing.Contains(safe) || !families.ContainsKey(safe);
        }
    }
}
