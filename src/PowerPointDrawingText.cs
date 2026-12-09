using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using System.Windows;
using System.Windows.Media;
using System.Xml;
using Xml = TrackpadForceClick.PowerPointPackage;

namespace TrackpadForceClick
{
    internal sealed partial class PowerPointDrawing
    {
        private const int TextBoxLimit = 10000;
        private sealed class TextRun
        {
            internal int Start, Length;
            internal XmlElement Properties;
        }

        private sealed class Paragraph
        {
            internal FormattedText Text;
            internal double Left, Top, Advance;
            internal double HorizontalScale = 1;
            internal int Characters;
        }

        private void DrawText(DrawingContext draw, XmlElement shape, XmlElement layoutShape, XmlElement masterShape,
            XmlElement placeholder, XmlElement style, Rect box)
        {
            XmlElement body = Xml.Child(shape, "txBody");
            if (body == null) return;
            var layoutBody = Xml.Child(layoutShape, "txBody");
            var masterBody = Xml.Child(masterShape, "txBody");
            var bodyFormats = new[] { Xml.Child(body, "bodyPr"), Xml.Child(layoutBody, "bodyPr"), Xml.Child(masterBody, "bodyPr") };
            string direction = Property(bodyFormats, "vert");
            bool rotate = direction == "vert" || direction == "vert270";
            Rect area = rotate ? new Rect(0, 0, box.Height, box.Width) : box;
            if (direction == "eaVert" || direction == "wordArtVert" || direction == "mongolianVert") partial = true;
            double left = Inset(bodyFormats, "lIns", 9.6), right = Inset(bodyFormats, "rIns", 9.6);
            double top = Inset(bodyFormats, "tIns", 4.8), bottom = Inset(bodyFormats, "bIns", 4.8);
            if (area.Width <= left + right || area.Height <= top + bottom) return;

            XmlElement fontReference = Xml.Child(style, "fontRef");
            Color ink = ReadColor(fontReference, null) ?? ThemeColor("tx1") ?? Colors.Black;
            XmlElement masterStyles = Xml.Child(master, "txStyles");
            string role = PlaceholderType(placeholder);
            XmlElement title = Xml.Child(masterStyles, placeholder == null ? "otherStyle" : role == "title" ? "titleStyle" : "bodyStyle");
            double scale = Ratio(First(bodyFormats, "normAutofit"), "fontScale", 1);
            bool noWrap = Property(bodyFormats, "wrap") == "none";
            bool autoFit = First(bodyFormats, "spAutoFit") != null;
            var paragraphs = new List<Paragraph>();
            double totalHeight = 0;
            int remaining = TextBoxLimit;
            foreach (XmlElement source in Xml.Children(body, "p"))
            {
                package.Token.ThrowIfCancellationRequested();
                if (paragraphs.Count >= 128 || remaining < 1) { partial = true; break; }
                XmlElement format = Xml.Child(source, "pPr");
                int level = (int)Math.Max(0, Math.Min(8, Number(format, "lvl", 0)));
                string levelName = "lvl" + (level + 1).ToString(CultureInfo.InvariantCulture) + "pPr";
                var paragraphFormats = new[] { format, ListLevel(body, levelName),
                    ListLevel(layoutBody, levelName), SampleParagraph(layoutBody, level), ListLevel(masterBody, levelName),
                    SampleParagraph(masterBody, level), Xml.Child(title, levelName) };
                var properties = new List<XmlElement>();
                foreach (XmlElement inherited in paragraphFormats) properties.Add(Xml.Child(inherited, "defRPr"));
                var display = MakeParagraph(source, paragraphFormats, properties, fontReference, ink, scale,
                    area.Width - left - right, remaining, noWrap, autoFit);
                paragraphs.Add(display);
                totalHeight += display.Advance;
                remaining -= display.Characters + 1;
            }
            if (paragraphs.Count == 0) return;

            double textHeight = area.Height - top - bottom;
            string alignment = Property(bodyFormats, "anchor");
            string verticalOverflow = Property(bodyFormats, "vertOverflow");
            bool clipVertically = verticalOverflow == "clip" || verticalOverflow == "ellipsis";
            bool clipHorizontally = Property(bodyFormats, "horzOverflow") != "overflow";
            double spare = textHeight - totalHeight;
            if (clipVertically) spare = Math.Max(0, spare);
            double y = top + (alignment == "ctr" ? spare / 2 : alignment == "b" ? spare : 0);
            if (rotate)
            {
                Matrix matrix = Matrix.Identity;
                matrix.Rotate(direction == "vert" ? 90 : -90);
                matrix.Translate(direction == "vert" ? box.Width : 0, direction == "vert" ? 0 : box.Height);
                draw.PushTransform(new MatrixTransform(matrix));
            }
            bool clipped = clipVertically || clipHorizontally;
            if (clipped)
                draw.PushClip(new RectangleGeometry(new Rect(clipHorizontally ? left : -32768,
                    clipVertically ? top : -32768, clipHorizontally ? area.Width - left - right : 65536,
                    clipVertically ? textHeight : 65536)));
            try
            {
                foreach (Paragraph paragraph in paragraphs)
                {
                    if (clipVertically && y >= area.Height - bottom) break;
                    if (paragraph.Text != null)
                    {
                        var position = new Point(left + paragraph.Left, y + paragraph.Top);
                        if (paragraph.HorizontalScale < 1)
                        {
                            draw.PushTransform(new ScaleTransform(paragraph.HorizontalScale, 1, position.X, position.Y));
                            draw.DrawText(paragraph.Text, position);
                            draw.Pop();
                        }
                        else draw.DrawText(paragraph.Text, position);
                        painted = true;
                    }
                    y += paragraph.Advance;
                }
            }
            finally
            {
                if (clipped) draw.Pop();
                if (rotate) draw.Pop();
            }
        }

        private Paragraph MakeParagraph(XmlElement source, XmlElement[] paragraphFormats, List<XmlElement> defaults,
            XmlElement fontReference, Color ink, double scale, double width, int limit, bool noWrap, bool autoFit)
        {
            var builder = new StringBuilder();
            var spans = new List<TextRun>();
            XmlElement bullet = First(paragraphFormats, "buChar");
            if (bullet != null && First(paragraphFormats, "buNone") == null)
            {
                string glyph = bullet.GetAttribute("char");
                if (!string.IsNullOrEmpty(glyph)) builder.Append(glyph).Append(' ');
            }
            foreach (XmlElement run in Xml.Children(source))
            {
                if (builder.Length >= limit) { partial = true; break; }
                if (run.LocalName == "br")
                {
                    spans.Add(new TextRun { Start = builder.Length, Length = 1, Properties = Xml.Child(run, "rPr") });
                    builder.Append('\n');
                    continue;
                }
                XmlElement text = Xml.Child(run, "t");
                if (text == null) continue;
                string value = text.InnerText;
                int count = Math.Min(Math.Max(0, limit - builder.Length), value.Length);
                if (count == 0) continue;
                spans.Add(new TextRun { Start = builder.Length, Length = count, Properties = Xml.Child(run, "rPr") });
                builder.Append(value, 0, count);
                if (builder.Length >= limit) { partial = true; break; }
            }
            string textValue = builder.ToString();
            double before = PointSpacing(First(paragraphFormats, "spcBef"));
            double after = PointSpacing(First(paragraphFormats, "spcAft"));
            double margin = Math.Min(width - 1, Math.Max(0, Number(paragraphFormats, "marL", 0) / 9525));
            double marginRight = Math.Max(0, Number(paragraphFormats, "marR", 0) / 9525);
            string word = Property(paragraphFormats, "algn");
            bool rtl = Property(paragraphFormats, "rtl") == "1";
            double size = FontSize(defaults, scale);
            if (textValue.Length == 0)
                return new Paragraph { Left = margin, Top = before, Advance = size * 1.18 + before + after };
            var textBlock = new FormattedText(textValue, CultureInfo.CurrentUICulture,
                rtl ? FlowDirection.RightToLeft : FlowDirection.LeftToRight, Face(defaults, fontReference, textValue), size,
                new SolidColorBrush(TextColor(defaults, ink)), 1.0);
            switch (word)
            {
                case "ctr": textBlock.TextAlignment = TextAlignment.Center; break;
                case "r": textBlock.TextAlignment = TextAlignment.Right; break;
                case "just": case "dist": textBlock.TextAlignment = TextAlignment.Justify; break;
            }
            XmlElement spacing = First(paragraphFormats, "lnSpc");
            double lineHeight = PointSpacing(spacing);
            if (lineHeight > 0) textBlock.LineHeight = lineHeight;
            foreach (TextRun span in spans)
            {
                var runFormats = new List<XmlElement> { span.Properties };
                runFormats.AddRange(defaults);
                string segment = textValue.Substring(span.Start, span.Length);
                Typeface face = Face(runFormats, fontReference, segment);
                textBlock.SetFontFamily(face.FontFamily, span.Start, span.Length);
                textBlock.SetFontStyle(face.Style, span.Start, span.Length);
                textBlock.SetFontWeight(face.Weight, span.Start, span.Length);
                textBlock.SetFontSize(FontSize(runFormats, scale), span.Start, span.Length);
                textBlock.SetForegroundBrush(new SolidColorBrush(TextColor(runFormats, ink)), span.Start, span.Length);
                string underline = Property(runFormats, "u");
                if (underline.Length != 0 && underline != "none")
                    textBlock.SetTextDecorations(TextDecorations.Underline, span.Start, span.Length);
            }
            double available = Math.Max(1, width - margin - marginRight);
            double maxWidth = available;
            double horizontalScale = 1;
            if (noWrap || (autoFit && textValue.IndexOf('\n') < 0))
            {
                double measured = textBlock.WidthIncludingTrailingWhitespace;
                if (measured > available && (noWrap || measured <= available * 1.12))
                {
                    maxWidth = Math.Min(32768, measured + 0.25);
                    if (!noWrap) horizontalScale = available / maxWidth;
                    else if (word == "ctr") margin -= (maxWidth - available) / 2;
                    else if (word == "r") margin -= maxWidth - available;
                }
            }
            textBlock.MaxTextWidth = maxWidth;
            return new Paragraph {
                Text = textBlock, Left = margin, Top = before, Advance = textBlock.Height + before + after,
                Characters = textValue.Length, HorizontalScale = horizontalScale
            };
        }

        private static XmlElement ListLevel(XmlElement body, string level) { return Xml.Child(Xml.Child(body, "lstStyle"), level); }

        private static XmlElement SampleParagraph(XmlElement body, int level)
        {
            foreach (XmlElement paragraph in Xml.Children(body, "p"))
            {
                XmlElement props = Xml.Child(paragraph, "pPr");
                if (props != null && (int)Number(props, "lvl", 0) == level) return props;
            }
            return null;
        }

        private static double Inset(IEnumerable<XmlElement> formats, string name, double fallback)
        {
            return Math.Max(0, Number(formats, name, fallback * 9525) / 9525);
        }

        private static double PointSpacing(XmlElement container)
        {
            return Math.Max(0, Math.Min(240, Number(Xml.Child(container, "spcPts"), "val", 0) / 75));
        }

        private static double Number(IEnumerable<XmlElement> formats, string name, double fallback)
        {
            foreach (XmlElement item in formats)
                if (item != null && item.HasAttribute(name)) return Number(item, name, fallback);
            return fallback;
        }

        private static string Property(IEnumerable<XmlElement> formats, string name)
        {
            foreach (XmlElement item in formats)
                if (item != null && item.HasAttribute(name)) return item.GetAttribute(name);
            return string.Empty;
        }

        private static double FontSize(IEnumerable<XmlElement> formats, double scale)
        {
            return Math.Max(4, Math.Min(600, Number(formats, "sz", 1800) / 75 * Math.Max(0.1, scale)));
        }

        private Color TextColor(IEnumerable<XmlElement> formats, Color fallback)
        {
            Brush fill;
            foreach (XmlElement item in formats)
                if (ReadFill(item, fallback, out fill))
                {
                    var solid = fill as SolidColorBrush;
                    return solid == null ? fallback : solid.Color;
                }
            return fallback;
        }

        private Typeface Face(IEnumerable<XmlElement> formats, XmlElement fontReference, string text)
        {
            bool eastAsian = false;
            foreach (char value in text)
                if (value >= 0x2e80 && value <= 0xfeff) { eastAsian = true; break; }
            string name = Xml.Value(First(formats, eastAsian ? "ea" : "latin"), "typeface");
            if (name.Length == 0) name = Xml.Value(First(formats, "latin"), "typeface");
            if (name.Length == 0 || name.StartsWith("+", StringComparison.Ordinal))
            {
                bool major = name.StartsWith("+mj-", StringComparison.Ordinal) ||
                    (name.Length == 0 && Xml.Value(fontReference, "idx") == "major");
                var scheme = Xml.Child(Xml.Child(theme, "themeElements"), "fontScheme");
                var table = Xml.Child(scheme, major ? "majorFont" : "minorFont");
                name = Xml.Value(Xml.Child(table, eastAsian ? "ea" : "latin"), "typeface");
                if (name.Length == 0 && eastAsian)
                {
                    string script = CultureInfo.CurrentUICulture.Name.StartsWith("ja", StringComparison.Ordinal) ? "Jpan" :
                        CultureInfo.CurrentUICulture.Name.StartsWith("zh-TW", StringComparison.Ordinal) ? "Hant" : "Hans";
                    foreach (XmlElement item in Xml.Children(table, "font"))
                        if (item.GetAttribute("script") == script) { name = item.GetAttribute("typeface"); break; }
                }
                if (name.Length == 0) name = Xml.Value(Xml.Child(table, "latin"), "typeface");
            }
            string fallback = eastAsian ? "Microsoft YaHei UI" : "Segoe UI";
            bool localFamilyName = name.Length > 0 && name.Length <= 128 &&
                name.IndexOfAny(new[] { '\\', '/', ':', '#', ',', '\0' }) < 0;
            FontFamily family = new FontFamily(localFamilyName ? name + ", " + fallback : fallback);
            string bold = Property(formats, "b"), italic = Property(formats, "i");
            return new Typeface(family, italic == "1" || italic == "true" ? FontStyles.Italic : FontStyles.Normal,
                bold == "1" || bold == "true" ? FontWeights.Bold : FontWeights.Normal, FontStretches.Normal);
        }
    }
}
