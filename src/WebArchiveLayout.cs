using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using X = TrackpadForceClick.OfficePreviewXml;

namespace TrackpadForceClick
{
    // A bounded HTML reader for the static portion of the archive. WPF objects
    // are built from known tags and style values, with no browser or XAML input.
    internal sealed class WebArchiveLayout
    {
        private sealed class Node
        {
            internal string Tag, Text;
            internal readonly List<Node> Children = new List<Node>();
            internal readonly Dictionary<string, string> Attributes = new Dictionary<string, string>(StringComparer.Ordinal);

            internal string Attr(string name)
            {
                string value;
                return Attributes.TryGetValue(name, out value) ? value : string.Empty;
            }
        }

        private sealed class Rule
        {
            internal string Tag, Class, Id;
            internal Style Declarations;
        }

        private struct Style
        {
            internal Brush Foreground, Background;
            internal FontWeight? Weight;
            internal FontStyle? Slant;
            internal double? Size;
            internal FontFamily Font;
            internal TextDecorationCollection Decorations;
            internal TextAlignment? Alignment;

            internal void Merge(Style later)
            {
                Foreground = later.Foreground ?? Foreground;
                Background = later.Background ?? Background;
                Weight = later.Weight ?? Weight;
                Slant = later.Slant ?? Slant;
                Size = later.Size ?? Size;
                Font = later.Font ?? Font;
                Decorations = later.Decorations ?? Decorations;
                Alignment = later.Alignment ?? Alignment;
            }

            internal void Apply(TextElement item)
            {
                if (Foreground != null) item.Foreground = Foreground;
                if (Background != null) item.Background = Background;
                if (Weight.HasValue) item.FontWeight = Weight.Value;
                if (Slant.HasValue) item.FontStyle = Slant.Value;
                if (Size.HasValue) item.FontSize = Size.Value;
                if (Font != null) item.FontFamily = Font;
                var inline = item as Inline;
                if (inline != null && Decorations != null) inline.TextDecorations = Decorations;
                var block = item as Block;
                if (block != null && Alignment.HasValue) block.TextAlignment = Alignment.Value;
            }
        }

        private static readonly HashSet<string> Void = new HashSet<string>(new[] {
            "area", "base", "br", "col", "embed", "hr", "img", "input", "link", "meta", "param", "source", "track", "wbr"
        });
        private static readonly HashSet<string> Skip = new HashSet<string>(new[] {
            "script", "iframe", "object", "embed", "applet", "svg", "canvas", "video", "audio", "noscript", "template"
        });
        private static readonly HashSet<string> Blocks = new HashSet<string>(new[] {
            "p", "div", "section", "article", "main", "aside", "header", "footer", "nav", "figure", "figcaption",
            "h1", "h2", "h3", "h4", "h5", "h6", "blockquote", "pre", "table", "ul", "ol", "hr", "center"
        });
        private static readonly Regex Space = new Regex("[ \\r\\n\\t\\f]+");
        private static readonly Regex RuleSource = new Regex(@"([^{}]{1,256})\{([^{}]{1,2048})\}",
            RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(65));
        private static readonly Regex Selector = new Regex(@"^([a-zA-Z][\w-]*)?(?:\.([\w-]+)|#([\w-]+))?$", RegexOptions.CultureInvariant);
        private static readonly Regex CssComment = new Regex(@"/\*[\s\S]*?\*/",
            RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(65));
        private static readonly char[] ClassSeparators = { ' ', '\t', '\r', '\n', '\f' };
        private const int StyleSheetLimit = 12, StyleRuleLimit = 160, StyleDeclarationLimit = 32;
        private readonly WebArchive archive;
        private readonly CancellationToken token;
        private readonly List<Rule> rules = new List<Rule>();
        private int remainingText = 36000, remainingImages = 14, remainingCells = 128;
        private int remainingStyleSheets = StyleSheetLimit, remainingCss = 128 * 1024;

        private WebArchiveLayout(WebArchive archive, CancellationToken token)
        {
            this.archive = archive;
            this.token = token;
        }

        internal static FlowDocument Create(WebArchive archive, CancellationToken token)
        {
            var layout = new WebArchiveLayout(archive, token);
            Node root = layout.Parse(archive.Html);
            Node body = Find(root, "body") ?? root;
            var flow = LocalPreviewRichDocument.CreateDocument(26);
            flow.FontFamily = X.Font("Segoe UI");
            flow.FontSize = 15;
            var section = new Section();
            layout.ApplyStyle(section, body);
            layout.AddBlocks(section.Blocks, body.Children);
            if (section.Blocks.Count != 0) flow.Blocks.Add(section);
            return flow;
        }

        private static Node Find(Node root, string tag)
        {
            if (root.Tag == tag) return root;
            foreach (Node child in root.Children)
            {
                Node match = Find(child, tag);
                if (match != null) return match;
            }
            return null;
        }

        private Node Parse(string html)
        {
            var root = new Node { Tag = "root" };
            var open = new List<Node> { root };
            int end = html.Length, nodes = 0, scanned = 0;
            for (int at = 0; at < end && nodes < 6500;)
            {
                if ((scanned++ & 63) == 0) token.ThrowIfCancellationRequested();
                int next = html.IndexOf('<', at, end - at);
                if (next != at)
                {
                    if (next < 0) next = end;
                    open[open.Count - 1].Children.Add(new Node { Text = WebUtility.HtmlDecode(html.Substring(at, Math.Min(36000, next - at))) });
                    at = next;
                    nodes++;
                    continue;
                }
                if (at + 4 <= end && string.CompareOrdinal(html, at, "<!--", 0, 4) == 0)
                {
                    int after = html.IndexOf("-->", at + 4, end - at - 4, StringComparison.Ordinal);
                    at = after < 0 ? end : after + 3;
                    continue;
                }
                int start = ++at;
                bool closing = start < end && html[start] == '/';
                if (closing) start++;
                int nameEnd = start;
                while (nameEnd < end && NameCharacter(html[nameEnd])) nameEnd++;
                if (nameEnd == start && (start >= end || (html[start] != '!' && html[start] != '?')))
                {
                    open[open.Count - 1].Children.Add(new Node { Text = "<" });
                    nodes++;
                    continue;
                }
                int close = FindTagEnd(html, nameEnd, end);
                if (close < 0) break;
                at = close + 1;
                if (nameEnd == start || nameEnd - start > 40) continue;
                string tag = html.Substring(start, nameEnd - start).ToLowerInvariant();
                if (closing) { Close(open, tag); continue; }
                if ((Skip.Contains(tag) || tag == "style" || tag == "title") && !Void.Contains(tag))
                {
                    nodes++;
                    if (html[close - 1] == '/') continue;
                    string marker = "</" + tag;
                    int stop = html.IndexOf(marker, at, end - at, StringComparison.OrdinalIgnoreCase);
                    if (stop < 0) break;
                    if (tag == "style" && TakeStyleSheet()) LoadRules(html, at, stop - at);
                    stop = html.IndexOf('>', stop, end - stop);
                    at = stop < 0 ? end : stop + 1;
                    continue;
                }
                if (Skip.Contains(tag)) continue;
                var element = new Node { Tag = tag };
                ReadAttributes(element, html, nameEnd, close);
                if (tag == "link" && element.Attr("rel").Equals("stylesheet", StringComparison.OrdinalIgnoreCase) && TakeStyleSheet())
                {
                    string css = archive.StyleSheet(element.Attr("href"));
                    if (css != null) LoadRules(css, 0, css.Length);
                }
                if (tag == "li" || tag == "tr" || tag == "p") CloseCurrent(open, tag);
                if (tag == "td" || tag == "th") CloseCurrent(open, "td", "th");
                open[open.Count - 1].Children.Add(element);
                nodes++;
                if (!Void.Contains(tag) && open.Count < 36 && html[close - 1] != '/') open.Add(element);
            }
            return root;
        }

        private static void Close(List<Node> open, string tag)
        {
            for (int i = open.Count - 1; i > 0; i--)
                if (open[i].Tag == tag) { open.RemoveRange(i, open.Count - i); return; }
        }

        private static void CloseCurrent(List<Node> open, string tag, string alternative = null)
        {
            Node current = open[open.Count - 1];
            if (current.Tag == tag || (alternative != null && current.Tag == alternative)) open.RemoveAt(open.Count - 1);
        }

        private static int FindTagEnd(string text, int at, int end)
        {
            char quote = '\0';
            for (; at < end; at++)
            {
                char c = text[at];
                if (quote == '\0')
                {
                    if (c == '>') return at;
                    if (c == '\'' || c == '"') quote = c;
                }
                else if (c == quote) quote = '\0';
            }
            return -1;
        }

        private static void ReadAttributes(Node node, string text, int at, int end)
        {
            while (at < end && node.Attributes.Count < 32)
            {
                int start = at;
                while (at < end && NameCharacter(text[at])) at++;
                if (start == at) { at++; continue; }
                string key = text.Substring(start, at - start).ToLowerInvariant();
                while (at < end && char.IsWhiteSpace(text[at])) at++;
                if (at >= end || text[at] != '=') { node.Attributes[key] = string.Empty; continue; }
                at++;
                while (at < end && char.IsWhiteSpace(text[at])) at++;
                char quote = at < end && (text[at] == '\'' || text[at] == '"') ? text[at++] : '\0';
                start = at;
                while (at < end && (quote == '\0' ? !char.IsWhiteSpace(text[at]) : text[at] != quote)) at++;
                int limit = key == "src" && node.Tag == "img" ? 4 * 1024 * 1024 : 4096;
                if (at - start <= limit) node.Attributes[key] = WebUtility.HtmlDecode(text.Substring(start, at - start));
                if (quote != '\0' && at < end) at++;
            }
        }

        private static bool NameCharacter(char c)
        {
            return c == '-' || c == '_' || c == ':' || c >= 'a' && c <= 'z' || c >= 'A' && c <= 'Z' || c >= '0' && c <= '9';
        }

        private void AddBlocks(BlockCollection result, IEnumerable<Node> nodes)
        {
            Paragraph current = null;
            foreach (Node node in nodes)
            {
                token.ThrowIfCancellationRequested();
                if (remainingText <= 0) return;
                if (Hidden(node) || node.Tag == "head") continue;
                if (!Blocks.Contains(node.Tag ?? string.Empty))
                {
                    if (current == null && (node.Text == null || !string.IsNullOrWhiteSpace(node.Text)))
                        current = new Paragraph { Margin = new Thickness(0, 0, 0, 8) };
                    if (current != null) AddInline(current.Inlines, node, false);
                    continue;
                }
                Flush(result, ref current);
                if (node.Tag == "table") { AddTable(result, node); continue; }
                if (node.Tag == "ul" || node.Tag == "ol") { AddList(result, node); continue; }
                if (node.Children.Any(x => Blocks.Contains(x.Tag ?? string.Empty)))
                {
                    var section = new Section();
                    ApplyStyle(section, node);
                    AddBlocks(section.Blocks, node.Children);
                    if (section.Blocks.Count != 0) result.Add(section);
                    continue;
                }
                var paragraph = new Paragraph { Margin = new Thickness(0, 0, 0, 8) };
                if (node.Tag.Length == 2 && node.Tag[0] == 'h' && node.Tag[1] >= '1' && node.Tag[1] <= '6')
                {
                    paragraph.FontSize = Math.Max(16, 34 - (node.Tag[1] - '1') * 4);
                    paragraph.FontWeight = FontWeights.Bold;
                    paragraph.Margin = new Thickness(0, 11, 0, 8);
                }
                if (node.Tag == "pre") paragraph.FontFamily = X.Font("Consolas");
                if (node.Tag == "center") paragraph.TextAlignment = TextAlignment.Center;
                if (node.Tag == "blockquote") paragraph.Margin = new Thickness(22, 3, 0, 12);
                if (node.Tag == "hr")
                {
                    paragraph.BorderBrush = Brushes.LightGray;
                    paragraph.BorderThickness = new Thickness(0, 1, 0, 0);
                }
                ApplyStyle(paragraph, node);
                foreach (Node child in node.Children) AddInline(paragraph.Inlines, child, node.Tag == "pre");
                result.Add(paragraph);
            }
            Flush(result, ref current);
        }

        private static void Flush(BlockCollection result, ref Paragraph current)
        {
            if (current != null && current.Inlines.Count != 0) result.Add(current);
            current = null;
        }

        private void AddInline(InlineCollection collection, Node node, bool preformatted)
        {
            token.ThrowIfCancellationRequested();
            if (remainingText <= 0 || Hidden(node)) return;
            if (node.Text != null)
            {
                AddText(collection, node.Text, preformatted);
                return;
            }
            if (node.Tag == "br") { collection.Add(new LineBreak()); return; }
            if (node.Tag == "img")
            {
                string address = node.Attr("src");
                byte[] raw = remainingImages-- > 0 && address.Length != 0 ? archive.Image(address) : null;
                var bmp = raw == null ? null : PreviewRaster.Read(raw, 0, raw.Length, 790);
                if (bmp != null)
                {
                    double width = X.Clamp(Pixels(node.Attr("width"), bmp.PixelWidth), 1, 750);
                    double height = X.Clamp(Pixels(node.Attr("height"), width * bmp.PixelHeight / bmp.PixelWidth), 1, 600);
                    collection.Add(new InlineUIContainer(new Image { Source = bmp, Width = width, Height = height, Stretch = Stretch.Uniform }));
                }
                else AddText(collection, node.Attr("alt"), preformatted);
                return;
            }
            var span = new Span();
            switch (node.Tag)
            {
                case "b": case "strong": span.FontWeight = FontWeights.Bold; break;
                case "i": case "em": span.FontStyle = FontStyles.Italic; break;
                case "u": case "ins": span.TextDecorations = TextDecorations.Underline; break;
                case "s": case "del": case "strike": span.TextDecorations = TextDecorations.Strikethrough; break;
                case "a": span.Foreground = Brushes.RoyalBlue; span.TextDecorations = TextDecorations.Underline; break;
                case "code": case "kbd": span.FontFamily = X.Font("Consolas"); break;
                case "sub": span.BaselineAlignment = BaselineAlignment.Subscript; break;
                case "sup": span.BaselineAlignment = BaselineAlignment.Superscript; break;
            }
            ApplyStyle(span, node);
            foreach (Node child in node.Children) AddInline(span.Inlines, child, preformatted);
            if (span.Inlines.Count != 0) collection.Add(span);
        }

        private void AddText(InlineCollection collection, string value, bool preformatted)
        {
            string text = value.Substring(0, Math.Min(value.Length, remainingText));
            remainingText -= text.Length;
            if (!preformatted) text = Space.Replace(text, " ");
            if (text.Length != 0) collection.Add(new Run(text.Replace("\0", string.Empty)));
        }

        private void AddTable(BlockCollection target, Node node)
        {
            var table = new Table { CellSpacing = 0, Margin = new Thickness(0, 0, 0, 10) };
            var rows = new TableRowGroup();
            table.RowGroups.Add(rows);
            var tr = node.Children.SelectMany(x => x.Tag == "thead" || x.Tag == "tbody" || x.Tag == "tfoot"
                ? x.Children : Enumerable.Repeat(x, 1)).Where(x => x.Tag == "tr").Take(40);
            foreach (Node rowNode in tr)
            {
                var row = new TableRow();
                ApplyStyle(row, rowNode);
                foreach (Node element in rowNode.Children.Where(x => x.Tag == "td" || x.Tag == "th").Take(10))
                {
                    if (remainingCells <= 0 || remainingText <= 0) break;
                    remainingCells--;
                    var cell = new TableCell { Padding = new Thickness(5), BorderBrush = Brushes.LightGray, BorderThickness = new Thickness(.5),
                        ColumnSpan = Math.Max(1, Math.Min(10, X.Integer(element.Attr("colspan"), 1))) };
                    if (element.Tag == "th") { cell.FontWeight = FontWeights.Bold; cell.Background = Brushes.WhiteSmoke; }
                    ApplyStyle(cell, element);
                    AddBlocks(cell.Blocks, element.Children);
                    row.Cells.Add(cell);
                }
                if (row.Cells.Count != 0) rows.Rows.Add(row);
            }
            if (rows.Rows.Count != 0) { ApplyStyle(table, node); target.Add(table); }
        }

        private void AddList(BlockCollection target, Node node)
        {
            var list = new List { MarkerStyle = node.Tag == "ol" ? TextMarkerStyle.Decimal : TextMarkerStyle.Disc };
            foreach (Node child in node.Children.Where(x => x.Tag == "li").Take(60))
            {
                var item = new ListItem();
                ApplyStyle(item, child);
                AddBlocks(item.Blocks, child.Children);
                if (item.Blocks.Count != 0) list.ListItems.Add(item);
            }
            if (list.ListItems.Count != 0) { ApplyStyle(list, node); target.Add(list); }
        }

        private bool TakeStyleSheet()
        {
            token.ThrowIfCancellationRequested();
            if (remainingStyleSheets == 0 || remainingCss == 0 || rules.Count == StyleRuleLimit) return false;
            remainingStyleSheets--;
            return true;
        }

        private void LoadRules(string css, int start, int length)
        {
            length = Math.Min(length, Math.Min(remainingCss, 32768));
            if (length == 0) return;
            remainingCss -= length;
            try
            {
                css = CssComment.Replace(css.Substring(start, length), string.Empty);
                foreach (Match pair in RuleSource.Matches(css))
                {
                    token.ThrowIfCancellationRequested();
                    if (rules.Count == StyleRuleLimit) return;
                    Style declarations = ParseDeclarations(pair.Groups[2].Value);
                    foreach (string selector in pair.Groups[1].Value.Split(','))
                    {
                        if (rules.Count == StyleRuleLimit) return;
                        Match match = Selector.Match(selector.Trim());
                        if (!match.Success || match.Length == 0) continue;
                        rules.Add(new Rule { Tag = match.Groups[1].Value.ToLowerInvariant(), Class = match.Groups[2].Value,
                            Id = match.Groups[3].Value, Declarations = declarations });
                    }
                }
            }
            catch (RegexMatchTimeoutException) { /* The body can be drawn without the rest of this stylesheet. */ }
        }

        private static bool Hidden(Node node)
        {
            return node.Tag != null && (node.Attributes.ContainsKey("hidden") || node.Attr("style").IndexOf("display:none", StringComparison.OrdinalIgnoreCase) >= 0 ||
                node.Attr("style").IndexOf("display: none", StringComparison.OrdinalIgnoreCase) >= 0);
        }

        private void ApplyStyle(TextElement item, Node node)
        {
            token.ThrowIfCancellationRequested();
            string classList = node.Attr("class");
            var classes = classList.Length == 0 ? null : new HashSet<string>(
                classList.Split(ClassSeparators, StringSplitOptions.RemoveEmptyEntries), StringComparer.Ordinal);
            string id = node.Attr("id");
            var style = new Style();
            foreach (Rule rule in rules)
                if ((rule.Tag.Length == 0 || rule.Tag == node.Tag) &&
                    (rule.Class.Length == 0 || (classes != null && classes.Contains(rule.Class))) &&
                    (rule.Id.Length == 0 || rule.Id == id)) style.Merge(rule.Declarations);
            style.Merge(ParseDeclarations(node.Attr("style")));
            if (node.Tag == "font")
            {
                Color? color = CssColor(node.Attr("color"));
                if (color.HasValue) style.Foreground = X.Brush(color.Value);
                if (node.Attr("face").Length != 0) style.Font = X.Font(node.Attr("face"));
            }
            style.Apply(item);
        }

        private static Style ParseDeclarations(string text)
        {
            var style = new Style();
            int next = 0;
            for (int count = 0; next < text.Length && count < StyleDeclarationLimit; count++)
            {
                int start = next;
                int end = text.IndexOf(';', start);
                if (end < 0) end = text.Length;
                next = end + 1;
                int colon = text.IndexOf(':', start, end - start);
                if (colon < 0) continue;
                string value = text.Substring(colon + 1, end - colon - 1).Trim().ToLowerInvariant();
                int important = value.IndexOf("!important", StringComparison.Ordinal);
                if (important >= 0) value = value.Substring(0, important).TrimEnd();
                switch (text.Substring(start, colon - start).Trim().ToLowerInvariant())
                {
                    case "color":
                        Color? ink = CssColor(value);
                        if (ink.HasValue) style.Foreground = X.Brush(ink.Value);
                        break;
                    case "background": case "background-color":
                        Color? fill = CssColor(value);
                        if (fill.HasValue) style.Background = X.Brush(fill.Value);
                        break;
                    case "font-weight":
                        style.Weight = value == "bold" || value == "bolder" || X.Integer(value) >= 600 ? FontWeights.Bold : FontWeights.Normal;
                        break;
                    case "font-style": style.Slant = value == "italic" || value == "oblique" ? FontStyles.Italic : FontStyles.Normal; break;
                    case "font-size":
                        double pixels = Pixels(value, double.NaN);
                        if (!double.IsNaN(pixels)) style.Size = X.Clamp(pixels, 7, 92);
                        break;
                    case "font-family": style.Font = X.Font(value.Trim('\'', '"')); break;
                    case "text-decoration":
                        if (value.Contains("underline")) style.Decorations = TextDecorations.Underline;
                        if (value.Contains("line-through")) style.Decorations = TextDecorations.Strikethrough;
                        break;
                    case "text-align":
                        TextAlignment alignment;
                        if (Enum.TryParse(value, true, out alignment) && Enum.IsDefined(typeof(TextAlignment), alignment))
                            style.Alignment = alignment;
                        break;
                }
            }
            return style;
        }

        private static double Pixels(string value, double fallback)
        {
            if (value.EndsWith("px", StringComparison.Ordinal)) return X.Number(value.Substring(0, value.Length - 2), fallback);
            if (value.EndsWith("pt", StringComparison.Ordinal)) return X.Number(value.Substring(0, value.Length - 2), fallback * .75) * 4 / 3;
            return X.Number(value, fallback);
        }

        private static Color? CssColor(string value)
        {
            if (value.Length == 0 || value.Length > 32) return null;
            if (value[0] == '#')
            {
                if (value.Length == 4) value = "#" + new string(value[1], 2) + new string(value[2], 2) + new string(value[3], 2);
                return value.Length == 7 ? X.Rgb(value.Substring(1)) : null;
            }
            if (value.StartsWith("rgb(", StringComparison.Ordinal) && value.EndsWith(")", StringComparison.Ordinal))
            {
                string[] channels = value.Substring(4, value.Length - 5).Split(',');
                byte red, green, blue;
                if (channels.Length == 3 && byte.TryParse(channels[0], out red) &&
                    byte.TryParse(channels[1], out green) && byte.TryParse(channels[2], out blue)) return Color.FromRgb(red, green, blue);
                return null;
            }
            return X.NamedColor(value);
        }
    }
}
