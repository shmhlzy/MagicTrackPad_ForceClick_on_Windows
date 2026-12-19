using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Xml;
using PixelSize = System.Drawing.Size;
using Xml = TrackpadForceClick.OfficePreviewXml;

namespace TrackpadForceClick
{
    internal sealed class WordPreviewLayout
    {
        private sealed class LetterStyle
        {
            internal string Family = "Calibri", High, East, Complex;
            internal double Size = 44d / 3;
            internal Color Ink = Colors.Black;
            internal Color? Highlight;
            internal bool Bold, Italic, Underline, Strike;
            internal BaselineAlignment Baseline = BaselineAlignment.Baseline;

            internal LetterStyle Copy() { return (LetterStyle)MemberwiseClone(); }
        }

        private sealed class ParagraphStyle
        {
            internal readonly LetterStyle Letter = new LetterStyle();
            internal TextAlignment Alignment;
            internal FlowDirection Direction;
            internal double Before, After = 7, Left, Right, FirstLine, Line = double.NaN;
            internal bool Exact, KeepWithNext, KeepTogether, PageBreak;
        }

        private readonly OfficeFonts fonts;
        private WordFieldState field = new WordFieldState();
        private XmlElement numbering;
        private bool numberingLoaded;
        private readonly ZipArchive archive;
        private readonly string main;
        private readonly XmlDocument relationships;
        private readonly OfficePreviewTheme theme;
        private readonly CancellationToken token;
        private readonly bool detailed;
        private readonly Dictionary<string, XmlElement> styles = new Dictionary<string, XmlElement>(StringComparer.Ordinal);
        private readonly Dictionary<string, BitmapSource> pictures = new Dictionary<string, BitmapSource>(StringComparer.Ordinal);
        private readonly PreviewPartBudget artwork = new PreviewPartBudget(12 * 1024 * 1024);
        private readonly XmlElement defaultParagraph, defaultLetter;
        private string normal;
        private int remainingText, remainingRuns = 2400, remainingCells = 220;
        private bool endPage;
        internal bool Partial { get; private set; }

        internal WordPreviewLayout(ZipArchive archive, string main, XmlDocument relationships, XmlDocument styleDocument,
            OfficePreviewTheme theme, bool detailed, CancellationToken token, OfficeFonts fonts)
        {
            this.fonts = fonts;
            this.archive = archive;
            this.main = main;
            this.relationships = relationships;
            this.theme = theme;
            this.detailed = detailed;
            this.token = token;
            remainingText = detailed ? 22000 : 6500;
            XmlElement root = styleDocument == null ? null : styleDocument.DocumentElement;
            var defaults = Xml.Child(root, "docDefaults");
            defaultParagraph = Xml.Child(Xml.Child(defaults, "pPrDefault"), "pPr");
            defaultLetter = Xml.Child(Xml.Child(defaults, "rPrDefault"), "rPr");
            foreach (XmlElement style in Xml.Children(root, "style").Take(2048))
            {
                string id = Xml.Attribute(style, "styleId");
                if (id.Length == 0 || id.Length > 128) continue;
                styles[id] = style;
                string preferred = Xml.Attribute(style, "default");
                if ((preferred == "1" || preferred == "true") && Xml.Attribute(style, "type") == "paragraph") normal = id;
            }
        }

        internal BitmapSource Draw(WordPreviewDocument input, PixelSize limit)
        {
            token.ThrowIfCancellationRequested();
            if (input.Blocks.Count == 0) return null;
            var paper = Xml.Child(input.Section, "pgSz");
            double width = Xml.Clamp(Twips(paper, "w", 816), 250, 2200);
            double height = Xml.Clamp(Twips(paper, "h", 1056), 250, 2600);
            var margin = Xml.Child(input.Section, "pgMar");
            var padding = new Thickness(
                Xml.Clamp(Twips(margin, "left", 96), 0, width * .43),
                Xml.Clamp(Twips(margin, "top", 96), 0, height * .43),
                Xml.Clamp(Twips(margin, "right", 96), 0, width * .43),
                Xml.Clamp(Twips(margin, "bottom", 96), 0, height * .43));
            double contentWidth = width - padding.Left - padding.Right;
            var columns = Xml.Child(input.Section, "cols");
            int count = Math.Max(1, Math.Min(3, Xml.Integer(Xml.Attribute(columns, "num"), 1)));
            double gap = count > 1 ? Xml.Clamp(Twips(columns, "space", 28), 0, contentWidth / 5) : 0;
            double columnWidth = Math.Max(24, (contentWidth - gap * (count - 1)) / count);
            if (Xml.Child(input.Section, "pgBorders") != null || Xml.Child(input.Section, "docGrid") != null && count > 1)
                Partial = true;

            var flow = new FlowDocument {
                FontFamily = Xml.Font("Calibri"), FontSize = 44d / 3, Foreground = Brushes.Black,
                PageWidth = width, PageHeight = height, PagePadding = padding, ColumnWidth = columnWidth,
                ColumnGap = gap, IsColumnWidthFlexible = false, Background = Brushes.White
            };
            foreach (var element in input.Blocks)
            {
                token.ThrowIfCancellationRequested();
                AddBlock(flow.Blocks, element, columnWidth, 0);
                if (endPage || remainingText <= 0 || remainingRuns <= 0) break;
            }
            if (flow.Blocks.Count == 0) return null;

            var paginator = ((IDocumentPaginatorSource)flow).DocumentPaginator;
            var dynamicPaginator = paginator as DynamicDocumentPaginator;
            if (dynamicPaginator != null) dynamicPaginator.IsBackgroundPaginationEnabled = false;
            paginator.PageSize = new Size(width, height);
            token.ThrowIfCancellationRequested();
            using (DocumentPage page = paginator.GetPage(0))
            {
                if (page == DocumentPage.Missing || page.Visual == null) return null;
                double scale = Math.Min(2048 / Math.Max(width, height), Math.Min(
                    Math.Max(1, limit.Width) / width, Math.Max(1, limit.Height) / height));
                int pixelsWide = Math.Max(1, (int)Math.Round(width * scale));
                int pixelsHigh = Math.Max(1, (int)Math.Round(height * scale));
                var surface = new DrawingVisual();
                using (DrawingContext draw = surface.RenderOpen())
                {
                    draw.PushTransform(new ScaleTransform(pixelsWide / width, pixelsHigh / height));
                    var pageBounds = new Rect(0, 0, width, height);
                    draw.DrawRectangle(Brushes.White, null, pageBounds);
                    var pageBrush = new VisualBrush(page.Visual) { Stretch = Stretch.Fill,
                        ViewboxUnits = BrushMappingMode.Absolute, Viewbox = pageBounds, AutoLayoutContent = false };
                    draw.DrawRectangle(pageBrush, null, pageBounds);
                    if (detailed)
                    {
                        PaintMargin(draw, input.Section, "header", padding.Left, Xml.Clamp(Twips(margin, "header", 42), 0, padding.Top), contentWidth);
                        PaintMargin(draw, input.Section, "footer", padding.Left,
                            height - Xml.Clamp(Twips(margin, "footer", 42), 0, padding.Bottom) - 18, contentWidth);
                    }
                    draw.Pop();
                }
                token.ThrowIfCancellationRequested();
                var bitmap = new RenderTargetBitmap(pixelsWide, pixelsHigh, 96, 96, PixelFormats.Pbgra32);
                bitmap.Render(surface);
                bitmap.Freeze();
                return bitmap;
            }
        }

        private void AddBlock(BlockCollection target, XmlElement element, double width, int depth)
        {
            if (endPage || remainingText <= 0 || remainingRuns <= 0) return;
            if (depth > 6) { Partial = true; return; }
            switch (element.LocalName)
            {
                case "p":
                    target.Add(ParagraphFor(element, width));
                    break;
                case "tbl":
                    var table = TableFor(element, width, depth);
                    if (table != null) target.Add(table);
                    break;
                case "sdt":
                    var value = WordPreviewForms.Content(element);
                    if (value != null)
                    {
                        var paragraph = new Paragraph();
                        var face = new LetterStyle();
                        ApplyLetter(face, defaultLetter);
                        WriteControl(paragraph.Inlines, value, face);
                        target.Add(paragraph);
                        break;
                    }
                    goto case "customXml";
                case "customXml":
                    var children = element.LocalName == "sdt" ? Xml.Child(element, "sdtContent") : element;
                    foreach (var block in Xml.Children(children)) AddBlock(target, block, width, depth + 1);
                    break;
                case "altChunk":
                    Partial = true;
                    break;
            }
        }

        private Paragraph ParagraphFor(XmlElement element, double width)
        {
            var properties = Xml.Child(element, "pPr");
            string style = Xml.Attribute(Xml.Child(properties, "pStyle"), "val");
            var look = new ParagraphStyle();
            ApplyLetter(look.Letter, defaultLetter);
            ApplyParagraph(look, defaultParagraph);
            if (style.Length == 0) style = normal;
            var parents = StyleChain(style);
            if (parents.Count == 0 && !string.IsNullOrEmpty(style) && style.StartsWith("Heading", StringComparison.OrdinalIgnoreCase))
            {
                look.Letter.Bold = true;
                look.Letter.Size = style == "Heading1" ? 24 : 20;
            }
            foreach (var inherited in parents)
            {
                ApplyParagraph(look, Xml.Child(inherited, "pPr"));
                ApplyLetter(look.Letter, Xml.Child(inherited, "rPr"));
            }
            ApplyParagraph(look, properties);
            ApplyLetter(look.Letter, Xml.Child(properties, "rPr"));
            var paragraph = new Paragraph {
                FontFamily = fonts.Family(look.Letter.Family), FontSize = look.Letter.Size, Foreground = Xml.Brush(look.Letter.Ink),
                FontWeight = look.Letter.Bold ? FontWeights.Bold : FontWeights.Normal,
                FontStyle = look.Letter.Italic ? FontStyles.Italic : FontStyles.Normal,
                Margin = new Thickness(Math.Min(width / 3, look.Left), look.Before, Math.Min(width / 3, look.Right), look.After),
                TextIndent = look.FirstLine, TextAlignment = look.Alignment, FlowDirection = look.Direction,
                KeepWithNext = look.KeepWithNext, KeepTogether = look.KeepTogether, BreakPageBefore = look.PageBreak
            };
            if (!double.IsNaN(look.Line))
            {
                paragraph.LineHeight = look.Line;
                paragraph.LineStackingStrategy = look.Exact ? LineStackingStrategy.BlockLineHeight : LineStackingStrategy.MaxHeight;
            }
            if (Xml.Child(properties, "numPr") != null)
            {
                if (!AddBullet(paragraph.Inlines, Xml.Child(properties, "numPr"), look.Letter))
                {
                    paragraph.Inlines.Add(new Run("•\t"));
                    Partial = true;
                }
            }
            field = new WordFieldState();
            AddInlines(paragraph.Inlines, element, look.Letter, width, 0);
            if (field.Hidden) fonts.UnknownControl = true;
            return paragraph;
        }

        private void AddInlines(InlineCollection target, XmlElement parent, LetterStyle inherited, double width, int depth)
        {
            if (depth > 8) { Partial = true; return; }
            foreach (XmlElement node in Xml.Children(parent))
            {
                if (endPage || remainingText <= 0 || remainingRuns <= 0) break;
                token.ThrowIfCancellationRequested();
                switch (node.LocalName)
                {
                    case "r":
                        AddRun(target, node, inherited, width);
                        break;
                    case "hyperlink":
                    case "ins":
                    case "fldSimple":
                    case "smartTag":
                        AddInlines(target, node, inherited, width, depth + 1);
                        break;
                    case "sdt":
                        if (field.Hidden) break;
                        var control = WordPreviewForms.Content(node);
                        if (control == null) AddInlines(target, Xml.Child(node, "sdtContent"), inherited, width, depth + 1);
                        else
                        {
                            var face = inherited.Copy();
                            ApplyLetter(face, Xml.Child(Xml.Child(Xml.Child(node, "sdtContent"), "r"), "rPr"));
                            WriteControl(target, control, face);
                        }
                        break;
                }
            }
        }

        private void AddRun(InlineCollection target, XmlElement element, LetterStyle inherited, double width)
        {
            remainingRuns--;
            var direct = Xml.Child(element, "rPr");
            var face = inherited.Copy();
            foreach (var style in StyleChain(Xml.Attribute(Xml.Child(direct, "rStyle"), "val")))
                ApplyLetter(face, Xml.Child(style, "rPr"));
            ApplyLetter(face, direct);
            foreach (XmlElement node in Xml.Children(element))
            {
                if (endPage || remainingText <= 0) break;
                if (field.Hidden && node.LocalName != "fldChar") continue;
                switch (node.LocalName)
                {
                    case "fldChar":
                        var value = field.Visit(node);
                        if (value != null) WriteControl(target, value, face);
                        break;
                    case "sym":
                        char symbol;
                        if (OfficeFonts.TrySymbol(Xml.Attribute(node, "char"), out symbol))
                            DrawSymbol(target, symbol, Xml.Attribute(node, "font"), face);
                        else { Partial = true; NormalRun(target, "〔符号〕", face, "Segoe UI"); }
                        break;
                    case "t":
                    case "delText":
                        if (node.LocalName == "t") TextRun(target, node.InnerText, face);
                        break;
                    case "tab":
                        TextRun(target, "\t", face);
                        break;
                    case "noBreakHyphen":
                        TextRun(target, "\u2011", face);
                        break;
                    case "br":
                        string type = Xml.Attribute(node, "type");
                        if (type == "page") { endPage = true; break; }
                        if (type == "column") Partial = true;
                        target.Add(new LineBreak());
                        break;
                    case "cr":
                        target.Add(new LineBreak());
                        break;
                    case "drawing":
                        if (detailed)
                        {
                            var image = InlinePicture(node, width);
                            if (image != null) target.Add(new InlineUIContainer(image) { BaselineAlignment = BaselineAlignment.Bottom });
                            else Partial = true;
                        }
                        break;
                    case "control":
                        fonts.UnknownControl = true;
                        NormalRun(target, "〔控件待核对〕", face, "Microsoft YaHei UI");
                        break;
                    case "pict":
                    case "object":
                        if (node.GetElementsByTagName("control", "*").Count != 0)
                        {
                            fonts.UnknownControl = true;
                            NormalRun(target, "〔控件待核对〕",face,"Microsoft YaHei UI");
                        }
                        Partial = true;
                        break;
                    case "footnoteReference":
                    case "endnoteReference":
                        Partial = true;
                        break;
                }
            }
        }

        private bool AddBullet(InlineCollection target, XmlElement num, LetterStyle style)
        {
            if (!numberingLoaded)
            {
                numberingLoaded = true;
                string path = LocalPreviewOffice.FindTarget(relationships, main, null, "numbering") ?? "word/numbering.xml";
                var doc = LocalPreviewOffice.ReadOptionalMetadata(archive, path, token);
                numbering = doc == null ? null : doc.DocumentElement;
            }
            if (numbering == null) return false;
            string id = Xml.Attribute(Xml.Child(num,"numId"),"val");
            string level = Xml.Attribute(Xml.Child(num,"ilvl"),"val");
            if (level.Length == 0) level = "0";
            var instance = Xml.Children(numbering,"num").Take(512).FirstOrDefault(n => Xml.Attribute(n,"numId") == id);
            string abstractId = Xml.Attribute(Xml.Child(instance,"abstractNumId"),"val");
            var def = Xml.Children(numbering,"abstractNum").Take(512).FirstOrDefault(n => Xml.Attribute(n,"abstractNumId") == abstractId);
            var lvl = Xml.Children(def,"lvl").FirstOrDefault(n => Xml.Attribute(n,"ilvl") == level);
            if (Xml.Attribute(Xml.Child(lvl,"numFmt"),"val") != "bullet") return false;
            string text = Xml.Attribute(Xml.Child(lvl,"lvlText"),"val");
            if (text.Length != 1) return false;
            var face = style.Copy();
            ApplyLetter(face,Xml.Child(lvl,"rPr"));
            DrawSymbol(target, text[0], face.Family, face);
            NormalRun(target,"\t",style,style.Family);
            return true;
        }

        private void WriteControl(InlineCollection target, WordControlValue value, LetterStyle face)
        {
            fonts.UnknownControl |= value.Uncertain;
            if (value.Font != null && value.Text.Length == 1) DrawSymbol(target,value.Text[0],value.Font,face);
            else
            {
                string family = value.Uncertain || OfficeFonts.IsSymbol(face.Family) ? "Microsoft YaHei UI" : face.Family;
                NormalRun(target,value.Text,face,family);
            }
            if (value.List) NormalRun(target," ▾",face,"Segoe UI Symbol");
        }

        private void DrawSymbol(InlineCollection target, char symbol, string family, LetterStyle face)
        {
            family = OfficeFonts.SafeName(family);
            NormalRun(target,symbol.ToString(),face,family);
        }

        private static string FamilyFor(LetterStyle face, char ch)
        {
            if (OfficeFonts.IsPrivate(ch))
            {
                if (OfficeFonts.IsSymbol(face.Family)) return face.Family;
                if (OfficeFonts.IsSymbol(face.High)) return face.High;
                if (OfficeFonts.IsSymbol(face.East)) return face.East;
            }
            if (ch < 128 || (ch < 256 && OfficeFonts.IsSymbol(face.Family))) return face.Family;
            if (face.East != null && OfficeFonts.EastAsian(ch)) return face.East;
            if (face.Complex != null && ch >= 0x0590 && ch <= 0x08ff) return face.Complex;
            return face.High ?? face.Family;
        }

        private void TextRun(InlineCollection target, string value, LetterStyle face)
        {
            if (value.Length == 0) return;
            string family = FamilyFor(face,value[0]);
            int start = 0;
            for (int i=1;i<value.Length && remainingText>0;++i)
            {
                string next = FamilyFor(face,value[i]);
                if (next == family) continue;
                NormalRun(target,value.Substring(start,i-start),face,family);
                if (--remainingRuns <= 0) { Partial = true; return; }
                family = next; start = i;
            }
            NormalRun(target,start == 0 ? value : value.Substring(start),face,family);
        }

        private void NormalRun(InlineCollection target, string value, LetterStyle face, string family)
        {
            if (value.Length == 0) return;
            if (value.Length > remainingText) value = value.Substring(0, remainingText);
            remainingText -= value.Length;
            var selected = fonts.Family(family);
            if (fonts.Missing(family))
            {
                double baseline=0;
                DrawingImage image = !detailed || fonts.Embedded == null ? null :
                    fonts.Embedded.Draw(family,value,face.Size,face.Bold,face.Italic,Xml.Brush(face.Ink),out baseline);
                if (image != null)
                {
                    var visual = new Image { Source=image, Width=image.Width, Height=image.Height };
                    TextBlock.SetBaselineOffset(visual,baseline);
                    target.Add(new InlineUIContainer(visual) { BaselineAlignment = BaselineAlignment.Baseline });
                    fonts.MarkRestored(family);
                    return;
                }
                if (detailed) fonts.UnsupportedFont = true;
                if (OfficeFonts.IsSymbol(family) || value.Any(OfficeFonts.IsPrivate))
                {
                    var substitute = new StringBuilder();
                    foreach (char c in value)
                        substitute.Append(char.IsWhiteSpace(c) ? c.ToString() : OfficeFonts.PlainSymbol(family,c));
                    value = substitute.ToString();
                    selected = fonts.Family("Segoe UI Symbol");
                }
            }
            var run = new Run(value) {
                FontFamily = selected, FontSize = face.Size, Foreground = Xml.Brush(face.Ink),
                FontWeight = face.Bold ? FontWeights.Bold : FontWeights.Normal,
                FontStyle = face.Italic ? FontStyles.Italic : FontStyles.Normal, BaselineAlignment = face.Baseline
            };
            if (face.Highlight.HasValue) run.Background = Xml.Brush(face.Highlight.Value);
            if (face.Underline || face.Strike)
            {
                var marks = new TextDecorationCollection();
                if (face.Underline) foreach (TextDecoration mark in TextDecorations.Underline) marks.Add(mark);
                if (face.Strike) foreach (TextDecoration mark in TextDecorations.Strikethrough) marks.Add(mark);
                run.TextDecorations = marks;
            }
            target.Add(run);
        }

        private List<XmlElement> StyleChain(string id)
        {
            var chain = new List<XmlElement>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            XmlElement style;
            while (!string.IsNullOrEmpty(id) && chain.Count < 16 && seen.Add(id) && styles.TryGetValue(id, out style))
            {
                chain.Add(style);
                id = Xml.Attribute(Xml.Child(style, "basedOn"), "val");
            }
            chain.Reverse();
            return chain;
        }

        private string Family(XmlElement font, string attribute, string themeKey)
        {
            string explicitName = OfficeFonts.SafeName(Xml.Attribute(font, attribute));
            string key = Xml.Attribute(font,themeKey);
            if (OfficeFonts.IsSymbol(explicitName) || key.Length == 0) return explicitName;
            return OfficeFonts.SafeName(theme.Font(key));
        }

        private void ApplyLetter(LetterStyle face, XmlElement properties)
        {
            if (properties == null) return;
            XmlElement font = Xml.Child(properties, "rFonts");
            if (font != null)
            {
                string latin = Family(font, "ascii", "asciiTheme");
                string high = Family(font, "hAnsi", "hAnsiTheme");
                string east = Family(font, "eastAsia", "eastAsiaTheme");
                string complex = Family(font, "cs", "cstheme");
                if (latin.Length != 0 || high.Length != 0)
                    face.Family = latin.Length == 0 ? high : latin;
                if (high.Length != 0) face.High = high;
                else if (latin.Length != 0) face.High = latin;
                if (east.Length != 0)
                {
                    face.East = east;
                    if (latin.Length == 0 && high.Length == 0 && OfficeFonts.IsSymbol(east))
                        face.Family = face.High = east;
                }
                if (complex.Length != 0) face.Complex = complex;
            }
            face.Size = Xml.Clamp(Xml.Number(Xml.Attribute(Xml.Child(properties, "sz"), "val"), face.Size * 1.5) * 2 / 3, 5, 110);
            face.Bold = Flag(properties, "b", face.Bold);
            face.Italic = Flag(properties, "i", face.Italic);
            face.Strike = Flag(properties, "strike", face.Strike);
            var under = Xml.Child(properties, "u");
            if (under != null) face.Underline = Xml.Attribute(under, "val") != "none" && !Xml.IsOff(Xml.Attribute(under, "val"));
            face.Ink = Ink(Xml.Child(properties, "color"), "val") ?? face.Ink;
            var shading = Ink(Xml.Child(properties, "shd"), "fill");
            string highlight = Xml.Attribute(Xml.Child(properties, "highlight"), "val");
            face.Highlight = Highlight(highlight) ?? shading ?? face.Highlight;
            string baseline = Xml.Attribute(Xml.Child(properties, "vertAlign"), "val");
            if (baseline == "superscript") face.Baseline = BaselineAlignment.Superscript;
            if (baseline == "subscript") face.Baseline = BaselineAlignment.Subscript;
            if (baseline == "baseline") face.Baseline = BaselineAlignment.Baseline;
        }

        private static Color? Highlight(string name)
        {
            switch (name)
            {
                case "yellow": return Colors.Yellow;
                case "green": return Colors.Lime;
                case "cyan": return Colors.Cyan;
                case "magenta": return Colors.Magenta;
                case "blue": return Colors.Blue;
                case "red": return Colors.Red;
                case "lightGray": return Colors.LightGray;
                case "darkGray": return Colors.DarkGray;
                default: return null;
            }
        }

        private Color? Ink(XmlElement element, string attribute)
        {
            string themeKey = Xml.Attribute(element, attribute == "fill" ? "themeFill" : "themeColor");
            var color = theme.ColorNamed(themeKey) ?? Xml.Rgb(Xml.Attribute(element, attribute));
            if (!color.HasValue) return null;
            string tint = Xml.Attribute(element, attribute == "fill" ? "themeFillTint" : "themeTint");
            string shade = Xml.Attribute(element, attribute == "fill" ? "themeFillShade" : "themeShade");
            byte amount;
            if (byte.TryParse(tint, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out amount))
                return OfficePreviewTheme.Tint(color.Value, 1 - amount / 255d);
            if (byte.TryParse(shade, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out amount))
                return OfficePreviewTheme.Tint(color.Value, amount / 255d - 1);
            return color;
        }

        private static bool Flag(XmlElement parent, string name, bool fallback)
        {
            var flag = Xml.Child(parent, name);
            return flag == null ? fallback : !Xml.IsOff(Xml.Attribute(flag, "val"));
        }

        private static void ApplyParagraph(ParagraphStyle look, XmlElement properties)
        {
            if (properties == null) return;
            string alignment = Xml.Attribute(Xml.Child(properties, "jc"), "val");
            if (alignment.Length > 0)
                look.Alignment = alignment == "center" ? TextAlignment.Center :
                    alignment == "right" || alignment == "end" ? TextAlignment.Right :
                    alignment == "both" || alignment == "distribute" ? TextAlignment.Justify : TextAlignment.Left;
            var spacing = Xml.Child(properties, "spacing");
            look.Before = Xml.Clamp(Twips(spacing, "before", look.Before), 0, 160);
            look.After = Xml.Clamp(Twips(spacing, "after", look.After), 0, 160);
            string line = Xml.Attribute(spacing, "line");
            if (line.Length > 0)
            {
                string mode = Xml.Attribute(spacing, "lineRule");
                look.Exact = mode == "exact";
                look.Line = Xml.Clamp(mode == "exact" || mode == "atLeast" ? Xml.Number(line, 240) / 15 :
                    look.Letter.Size * 1.2 * Xml.Number(line, 240) / 240, 5, 160);
            }
            var indent = Xml.Child(properties, "ind");
            look.Left = Xml.Clamp(Twips(indent, "start", Twips(indent, "left", look.Left)), 0, 500);
            look.Right = Xml.Clamp(Twips(indent, "end", Twips(indent, "right", look.Right)), 0, 500);
            string hanging = Xml.Attribute(indent, "hanging");
            look.FirstLine = Xml.Clamp(hanging.Length > 0 ? -Xml.Number(hanging, 0) / 15 :
                Twips(indent, "firstLine", look.FirstLine), -180, 180);
            look.KeepWithNext = Flag(properties, "keepNext", look.KeepWithNext);
            look.KeepTogether = Flag(properties, "keepLines", look.KeepTogether);
            look.PageBreak = Flag(properties, "pageBreakBefore", look.PageBreak);
            look.Direction = Flag(properties, "bidi", look.Direction == FlowDirection.RightToLeft)
                ? FlowDirection.RightToLeft : FlowDirection.LeftToRight;
        }

        private static double Twips(XmlElement element, string name, double fallback)
        { return Xml.Number(Xml.Attribute(element, name), fallback * 15) / 15; }

        private static IEnumerable<XmlElement> TableItems(XmlElement parent, string kind)
        {
            foreach (var node in Xml.Children(parent))
            {
                if (node.LocalName == kind) yield return node;
                if (node.LocalName != "sdt" && node.LocalName != "customXml") continue;
                foreach (var item in Xml.Children(node.LocalName == "sdt" ? Xml.Child(node,"sdtContent") : node,kind))
                    yield return item;
            }
        }

        private Table TableFor(XmlElement element, double width, int depth)
        {
            if (remainingCells <= 0) { Partial = true; return null; }
            var input = TableItems(element, "tr").Take(detailed ? 32 : 6).ToList();
            if (input.Count == 0) return null;
            var grid = Xml.Children(Xml.Child(element, "tblGrid"), "gridCol").Take(16)
                .Select(column => Xml.Clamp(Twips(column, "w", 60), 10, 4000)).ToList();
            if (grid.Count == 0) grid.AddRange(Enumerable.Repeat(1d, Math.Min(16, input.Max(row =>
                TableItems(row, "tc").Sum(cell => ColumnSpan(cell))))));
            if (grid.Count == 0) return null;
            var properties = Xml.Child(element, "tblPr");
            var preferred = Xml.Child(properties, "tblW");
            double requested = Xml.Attribute(preferred, "type") == "dxa" ? Twips(preferred, "w", width) :
                Xml.Attribute(preferred, "type") == "pct" ? width * Xml.Number(Xml.Attribute(preferred, "w"), 5000) / 5000 :
                grid.Sum() <= 16 ? width : grid.Sum();
            double fit = Xml.Clamp(requested, Math.Min(100, width), width);
            double total = grid.Sum();
            var rows = new TableRowGroup();
            var table = new Table { CellSpacing = 0, Margin = new Thickness(0, 3, 0, 7) };
            foreach (double item in grid) table.Columns.Add(new TableColumn { Width = new GridLength(fit * item / total) });
            table.RowGroups.Add(rows);
            var tableBorders = Xml.Child(properties, "tblBorders");
            bool drawBorders = tableBorders != null || Xml.Attribute(Xml.Child(properties, "tblStyle"), "val") == "TableGrid";
            var border = Xml.Brush(Color.FromRgb(134, 143, 153));
            var previous = new TableCell[grid.Count];
            foreach (XmlElement inputRow in input)
            {
                token.ThrowIfCancellationRequested();
                if (remainingCells <= 0 || endPage) { Partial = true; break; }
                var row = new TableRow();
                var current = new TableCell[grid.Count];
                int column = 0;
                foreach (XmlElement source in TableItems(inputRow, "tc"))
                {
                    if (--remainingCells < 0 || column >= grid.Count) { Partial = true; break; }
                    int span = Math.Min(grid.Count - column, ColumnSpan(source));
                    var cellPr = Xml.Child(source, "tcPr");
                    var merge = Xml.Child(cellPr, "vMerge");
                    if (merge != null && Xml.Attribute(merge, "val") != "restart" &&
                        previous[column] != null && previous[column].ColumnSpan == span)
                    {
                        current[column] = previous[column];
                        current[column].RowSpan++;
                        column += span;
                        continue;
                    }
                    var cell = new TableCell { ColumnSpan = span, Padding = new Thickness(5, 2, 5, 2) };
                    var fill = Ink(Xml.Child(cellPr, "shd"), "fill");
                    if (fill.HasValue) cell.Background = Xml.Brush(fill.Value);
                    if (drawBorders || Xml.Child(cellPr, "tcBorders") != null)
                    {
                        cell.BorderBrush = border;
                        cell.BorderThickness = new Thickness(column == 0 ? .75 : 0, rows.Rows.Count == 0 ? .75 : 0, .75, .75);
                    }
                    double cellWidth = Math.Max(20, grid.Skip(column).Take(span).Sum() * fit / total - 10);
                    var outer = source.ParentNode.ParentNode as XmlElement;
                    var control = outer != null && outer.LocalName == "sdt" ? WordPreviewForms.Content(outer) : null;
                    if (control == null)
                    {
                        foreach (XmlElement block in Xml.Children(source))
                            AddBlock(cell.Blocks, block, cellWidth, depth + 1);
                    }
                    else
                    {
                        var paragraph = new Paragraph();
                        WriteControl(paragraph.Inlines,control,new LetterStyle());
                        cell.Blocks.Add(paragraph);
                    }
                    if (cell.Blocks.Count == 0) cell.Blocks.Add(new Paragraph { Margin = new Thickness(0) });
                    if (merge != null && Xml.Attribute(merge, "val") == "restart") current[column] = cell;
                    row.Cells.Add(cell);
                    column += span;
                }
                rows.Rows.Add(row);
                previous = current;
            }
            return rows.Rows.Count == 0 ? null : table;
        }

        private static int ColumnSpan(XmlElement cell)
        {
            return Math.Max(1, Math.Min(16, Xml.Integer(Xml.Attribute(Xml.Child(Xml.Child(cell, "tcPr"), "gridSpan"), "val"), 1)));
        }

        private Image InlinePicture(XmlElement source, double available)
        {
            token.ThrowIfCancellationRequested();
            if (source.GetElementsByTagName("anchor", "*").Count > 0) Partial = true;
            var blip = source.GetElementsByTagName("blip", "*").Item(0) as XmlElement;
            string id = Xml.Attribute(blip, "embed");
            if (id.Length == 0 || pictures.Count >= 16) return null;
            string target = LocalPreviewOffice.FindTarget(relationships, main, id, "image");
            if (target == null) return null;
            var entry = LocalPreviewOffice.Part(archive, target);
            if (entry == null) return null;
            string extension = Path.GetExtension(target).ToLowerInvariant();
            if (extension != ".png" && extension != ".jpg" && extension != ".jpeg" && extension != ".gif" &&
                extension != ".bmp" && extension != ".tif" && extension != ".tiff") return null;
            BitmapSource image;
            if (!pictures.TryGetValue(target, out image))
            {
                image = DecodePicture(entry);
                pictures.Add(target, image);
            }
            if (image == null) return null;
            var extent = source.GetElementsByTagName("extent", "*").Item(0) as XmlElement;
            double w = Math.Max(4, Xml.Number(Xml.Attribute(extent, "cx"), image.PixelWidth * 9525d) / 9525);
            double h = Math.Max(4, Xml.Number(Xml.Attribute(extent, "cy"), image.PixelHeight * 9525d) / 9525);
            double scale = Math.Min(1, Math.Min(available / w, 1100d / h));
            return new Image { Source = image, Width = w * scale, Height = h * scale, Stretch = Stretch.Uniform };
        }

        private BitmapSource DecodePicture(ZipArchiveEntry entry)
        {
            try
            {
                using (var bytes = artwork.ReadBytes(entry, 5 * 1024 * 1024, token))
                {
                    if (!PreviewRaster.Embedded(bytes)) return null;
                    var decoder = BitmapDecoder.Create(bytes, BitmapCreateOptions.DelayCreation, BitmapCacheOption.None);
                    if (decoder.Frames.Count == 0) return null;
                    var frame = decoder.Frames[0];
                    if (frame.PixelWidth < 1 || frame.PixelHeight < 1 || (long)frame.PixelWidth * frame.PixelHeight > 24000000) return null;
                    bytes.Position = 0;
                    var image = new BitmapImage();
                    image.BeginInit();
                    image.CacheOption = BitmapCacheOption.OnLoad;
                    image.StreamSource = bytes;
                    if (frame.PixelWidth >= frame.PixelHeight && frame.PixelWidth > 1500) image.DecodePixelWidth = 1500;
                    else if (frame.PixelHeight > 1500) image.DecodePixelHeight = 1500;
                    image.EndInit();
                    image.Freeze();
                    return image;
                }
            }
            catch (IOException) { return null; }
            catch (InvalidDataException) { return null; }
            catch (ArgumentException) { return null; }
            catch (FormatException) { return null; }
            catch (NotSupportedException) { return null; }
            catch (InvalidOperationException) { return null; }
            catch (System.Runtime.InteropServices.COMException) { return null; }
        }

        private void PaintMargin(DrawingContext draw, XmlElement section, string type, double x, double y, double width)
        {
            bool first = Flag(section, "titlePg", false);
            var references = Xml.Children(section, type + "Reference");
            var chosen = references.FirstOrDefault(item => Xml.Attribute(item, "type") == (first ? "first" : "default"));
            if (chosen == null) return;
            string id = LocalPreviewOffice.GetRelationshipId(chosen);
            if (id.Length == 0) return;
            string target = LocalPreviewOffice.FindTarget(relationships, main, id, type);
            XmlDocument margin = LocalPreviewOffice.ReadOptionalMetadata(archive, target, token);
            if (margin == null) return;
            var text = new StringBuilder();
            foreach (XmlElement part in margin.GetElementsByTagName("t", "*"))
            {
                int take = Math.Min(part.InnerText.Length, 320 - text.Length);
                text.Append(part.InnerText, 0, take);
                if (text.Length >= 320) break;
            }
            if (text.Length == 0) return;
            var alignment = TextAlignment.Left;
            var firstParagraph = Xml.Child(margin.DocumentElement, "p");
            string position = Xml.Attribute(Xml.Child(Xml.Child(firstParagraph, "pPr"), "jc"), "val");
            if (position == "center") alignment = TextAlignment.Center;
            if (position == "right") alignment = TextAlignment.Right;
            var rendered = new FormattedText(text.ToString(), CultureInfo.CurrentUICulture, FlowDirection.LeftToRight,
                new Typeface(Xml.Font("Calibri"), FontStyles.Normal, FontWeights.Normal, FontStretches.Normal), 11,
                Brushes.DimGray, 1) { MaxLineCount = 1, MaxTextWidth = width, TextAlignment = alignment };
            draw.DrawText(rendered, new Point(x, y));
        }

    }
}
