using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;
using System.Windows;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using PixelSize = System.Drawing.Size;

namespace TrackpadForceClick
{
    internal static class LocalPreviewRichDocument
    {
        private const int FileLimit = 12 * 1024 * 1024;
        private const int RtfOutputLimit = 512 * 1024, RtfBreakLimit = 512, RtfOutputGroupLimit = 4096;
        private static readonly Encoding ByteEncoding = Encoding.GetEncoding(28591);
        private static readonly SemaphoreSlim Renderer = new SemaphoreSlim(1, 1);
        private static readonly SemaphoreSlim NetworkRenderer = new SemaphoreSlim(1, 1);

        internal static LocalPreviewContent Read(string path, PixelSize? limit, CancellationToken token)
        {
            byte[] data = ReadFile(path, token);
            string extension = Path.GetExtension(path).ToLowerInvariant();
            if (extension == ".rtf")
                return ReadRtf(path, data, LocalPreviewKind.RichDocument, limit, token);
            bool html = extension == ".htm" || extension == ".html";
            var archive = html ? WebArchive.ReadHtml(path, data, token) : WebArchive.Read(data, token);
            return Render(path, LocalPreviewKind.RichDocument, html ? "HTML · 格式化节选" : "网页存档 · 格式化节选", 844, 1470, limit,
                workerToken => WebArchiveLayout.Create(archive, workerToken), token);
        }

        internal static bool IsRtf(byte[] data)
        {
            return data.Length >= 5 && data[0] == '{' && data[1] == '\\' &&
                data[2] == 'r' && data[3] == 't' && data[4] == 'f';
        }

        internal static LocalPreviewContent ReadRtf(string path, byte[] data, LocalPreviewKind kind, PixelSize? limit, CancellationToken token)
        {
            bool omitted, truncated;
            byte[] passive = PassiveRtf(data, token, out omitted, out truncated);
            string summary = truncated ? "RTF · 首页（已截取文本与布局）" : omitted ? "RTF · 首页（部分对象已省略）" : "RTF · 首页";
            return Render(path, kind, summary, 816, 1056, limit, delegate(CancellationToken workerToken) {
                var flow = CreateDocument(72);
                using (var stream = new MemoryStream(passive, false))
                    new TextRange(flow.ContentStart, flow.ContentEnd).Load(stream, DataFormats.Rtf);
                NormalizeRtfLayout(flow, workerToken);
                return flow;
            }, token);
        }

        private static void NormalizeRtfLayout(DependencyObject node, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            var element = node as TextElement;
            if (element != null)
            {
                string font = element.FontFamily == null ? null : element.FontFamily.Source;
                if (string.IsNullOrWhiteSpace(font) || font.Length > 160 || font.IndexOfAny(new[] { '/', '\\', ':', '#', '\0' }) >= 0)
                    element.FontFamily = OfficePreviewXml.Font("Times New Roman");
                if (element.FontSize > 120) element.FontSize = 120;
            }
            foreach (object child in LogicalTreeHelper.GetChildren(node))
            {
                var content = child as DependencyObject;
                if (content != null) NormalizeRtfLayout(content, token);
            }
        }

        internal static byte[] ReadFile(string path, CancellationToken token, int limit = FileLimit)
        {
            using (var file = PreviewNetwork.OpenRead(path, FileShare.ReadWrite | FileShare.Delete))
            {
                if (file.Length > limit) throw new InvalidDataException("格式化预览超出读取上限。");
                var data = new byte[(int)file.Length];
                for (int offset = 0; offset < data.Length; )
                {
                    token.ThrowIfCancellationRequested();
                    int count = file.Read(data, offset, Math.Min(data.Length - offset, 65536));
                    if (count == 0) throw new EndOfStreamException();
                    offset += count;
                }
                return data;
            }
        }

        private struct RtfGroup
        {
            internal int Start;
            internal bool Omit;
        }

        // Keep RichTextBox's converter on the text and styles path. Embedded
        // objects, drawing destinations and binary pictures are omitted as groups.
        internal static byte[] PassiveRtf(byte[] data, CancellationToken token, out bool omitted, out bool truncated)
        {
            if (!IsRtf(data)) throw new InvalidDataException("RTF 文档头无效。");
            string source = ByteEncoding.GetString(data);
            var text = new StringBuilder(Math.Min(source.Length, 65536));
            var groups = new Stack<RtfGroup>();
            omitted = truncated = false;
            int groupCount = 0, retainedGroups = 0, breaks = 0, nextCheck = 0;
            for (int i = 0; i < source.Length;)
            {
                if (i >= nextCheck) { token.ThrowIfCancellationRequested(); nextCheck = i + 4096; }
                int start = i;
                char c = source[i++];
                if (c == '{')
                {
                    if (groups.Count >= 96 || ++groupCount > 32000)
                        throw new InvalidDataException("RTF 文档结构超出预览上限。");
                    bool skip = groups.Count != 0 && groups.Peek().Omit;
                    if (!skip && (text.Length >= RtfOutputLimit || retainedGroups == RtfOutputGroupLimit))
                    {
                        truncated = true;
                        return FinishRtf(text, groups.Count);
                    }
                    groups.Push(new RtfGroup { Start = text.Length, Omit = skip });
                    if (!skip) { retainedGroups++; text.Append(c); }
                    continue;
                }
                if (c == '}')
                {
                    if (groups.Count == 0) throw new InvalidDataException("RTF 文档分组无效。");
                    RtfGroup group = groups.Pop();
                    if (!group.Omit) text.Append(c);
                    if (groups.Count == 0) return FinishRtf(text, 0);
                    continue;
                }
                bool layoutBreak = false;
                if (c == '\\' && i < source.Length)
                {
                    if (!AsciiLetter(source[i]))
                    {
                        char symbol = source[i++];
                        if (symbol == '\'' && i <= source.Length - 2 && HexDigit(source[i]) && HexDigit(source[i + 1])) i += 2;
                    }
                    else
                    {
                        int wordStart = i;
                        while (i < source.Length && AsciiLetter(source[i])) i++;
                        int wordLength = i - wordStart;
                        int numberStart = i;
                        if (i < source.Length && source[i] == '-') i++;
                        while (i < source.Length && source[i] >= '0' && source[i] <= '9') i++;
                        int numberLength = i - numberStart;
                        if (i < source.Length && source[i] == ' ') i++;
                        string word = wordLength <= 16 ? source.Substring(wordStart, wordLength).ToLowerInvariant() : string.Empty;
                        if (word == "object" || word == "objdata" || word == "pict" || word == "shp" ||
                            word == "shppict" || word == "nonshppict" || word == "do" || word == "bin")
                        {
                            if (groups.Count <= 1) throw new InvalidDataException("RTF 对象分组无效。");
                            RtfGroup group = groups.Pop();
                            if (!group.Omit) text.Length = group.Start;
                            group.Omit = true;
                            groups.Push(group);
                            omitted = true;
                        }
                        if (word == "bin")
                        {
                            int length;
                            if (numberLength > 10 || !int.TryParse(source.Substring(numberStart, numberLength),
                                NumberStyles.None, CultureInfo.InvariantCulture, out length) || length > source.Length - i)
                                throw new InvalidDataException("RTF 二进制字段长度无效。");
                            i += length;
                        }
                        layoutBreak = word == "par" || word == "line" || word == "row" || word == "nestrow" ||
                            word == "cell" || word == "nestcell" || word == "page" || word == "sect";
                    }
                }
                if (groups.Peek().Omit) continue;
                if (i - start > RtfOutputLimit - text.Length || (layoutBreak && ++breaks > RtfBreakLimit))
                {
                    truncated = true;
                    return FinishRtf(text, groups.Count);
                }
                text.Append(source, start, i - start);
            }
            throw new InvalidDataException("RTF 文档分组未结束。");
        }

        private static byte[] FinishRtf(StringBuilder text, int openGroups)
        {
            text.Append('}', openGroups);
            return ByteEncoding.GetBytes(text.ToString());
        }

        private static bool HexDigit(char c)
        {
            return (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F');
        }

        private static bool AsciiLetter(char c)
        {
            return (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z');
        }

        internal static FlowDocument CreateDocument(double padding)
        {
            return new FlowDocument {
                FontFamily = OfficePreviewXml.Font("Times New Roman"), FontSize = 16,
                Foreground = Brushes.Black, Background = Brushes.White, PagePadding = new Thickness(padding),
                ColumnGap = 0, IsColumnWidthFlexible = false
            };
        }

        internal static LocalPreviewContent Render(string path, LocalPreviewKind kind, string summary,
            double width, double height, PixelSize? limit, Func<CancellationToken, FlowDocument> create, CancellationToken token)
        {
            try
            {
                return PreviewSta.Render(PreviewNetwork.IsReading ? NetworkRenderer : Renderer,
                    "TrackpadForceClick.FormattedDocumentPage", token, workerToken => {
                    FlowDocument flow = create(workerToken);
                    flow.PageWidth = width;
                    flow.PageHeight = height;
                    flow.ColumnWidth = width - flow.PagePadding.Left - flow.PagePadding.Right;
                    var paginator = ((IDocumentPaginatorSource)flow).DocumentPaginator;
                    var dynamicPaginator = paginator as DynamicDocumentPaginator;
                    if (dynamicPaginator != null) dynamicPaginator.IsBackgroundPaginationEnabled = false;
                    paginator.PageSize = new Size(width, height);
                    var result = new LocalPreviewContent { Kind = kind, Title = Path.GetFileName(path), Summary = summary };
                    if (flow.Blocks.Count != 0)
                    {
                        workerToken.ThrowIfCancellationRequested();
                        string text = new TextRange(flow.ContentStart, flow.ContentEnd).Text.Trim();
                        result.Text = text.Length <= 16000 ? text : text.Substring(0, 16000);
                        using (DocumentPage page = paginator.GetPage(0))
                        {
                            if (page != DocumentPage.Missing && page.Visual != null)
                                result.PageImage = PaintPage(page.Visual, width, height, limit, workerToken);
                        }
                    }
                    if (kind == LocalPreviewKind.Office && result.PageImage != null) result.Word = WordPreviewState.Partial;
                    return result;
                });
            }
            catch (TimeoutException)
            {
                return new LocalPreviewContent { Kind = kind, Title = Path.GetFileName(path), Summary = "格式化排版超出预览时间上限" };
            }
        }

        private static BitmapSource PaintPage(Visual page, double width, double height, PixelSize? limit, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            double pixelLimit = limit.HasValue && limit.Value.Width > 0 ? Math.Max(720, limit.Value.Width) : 950;
            double scale = Math.Min(2400 / height, Math.Min(1.35, pixelLimit / width));
            int w = Math.Max(1, (int)Math.Round(width * scale));
            int h = Math.Max(1, (int)Math.Round(height * scale));
            var visual = new DrawingVisual();
            using (DrawingContext draw = visual.RenderOpen())
            {
                var bounds = new Rect(0, 0, w, h);
                draw.DrawRectangle(Brushes.White, null, bounds);
                draw.DrawRectangle(new VisualBrush(page) { Stretch = Stretch.Fill, AutoLayoutContent = false,
                    ViewboxUnits = BrushMappingMode.Absolute, Viewbox = new Rect(0, 0, width, height) }, null, bounds);
            }
            var image = new RenderTargetBitmap(w, h, 96, 96, PixelFormats.Pbgra32);
            image.Render(visual);
            image.Freeze();
            return image;
        }
    }
}
