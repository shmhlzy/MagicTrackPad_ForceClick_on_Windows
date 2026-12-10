using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Runtime.ExceptionServices;
using System.Text;
using System.Threading;
using System.Windows;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using PixelSize = System.Drawing.Size;

namespace TrackpadForceClick
{
    internal static class LocalPreviewRichDocument
    {
        private const int FileLimit = 12 * 1024 * 1024;
        private static readonly Encoding ByteEncoding = Encoding.GetEncoding(28591);
        private static readonly SemaphoreSlim Renderer = new SemaphoreSlim(1, 1);

        internal static LocalPreviewContent Read(string path, PixelSize? limit, CancellationToken token)
        {
            byte[] data = ReadFile(path, token);
            string extension = Path.GetExtension(path).ToLowerInvariant();
            if (extension == ".rtf")
                return ReadRtf(path, data, LocalPreviewKind.RichDocument, limit, token);
            bool html = extension == ".htm" || extension == ".html";
            var archive = html ? WebArchive.ReadHtml(path, data, token) : WebArchive.Read(data, token);
            return Render(path, LocalPreviewKind.RichDocument, html ? "HTML · 格式化节选" : "网页存档 · 格式化节选", 844, 1470, limit,
                () => WebArchiveLayout.Create(archive, token), token);
        }

        internal static bool IsRtf(byte[] data)
        {
            return data.Length >= 5 && data[0] == '{' && data[1] == '\\' &&
                data[2] == 'r' && data[3] == 't' && data[4] == 'f';
        }

        internal static LocalPreviewContent ReadRtf(string path, byte[] data, LocalPreviewKind kind, PixelSize? limit, CancellationToken token)
        {
            bool omitted;
            byte[] passive = PassiveRtf(data, token, out omitted);
            string summary = omitted ? "RTF · 首页（部分对象已省略）" : "RTF · 首页";
            return Render(path, kind, summary, 816, 1056, limit, delegate {
                var flow = CreateDocument(72);
                using (var stream = new MemoryStream(passive, false))
                    new TextRange(flow.ContentStart, flow.ContentEnd).Load(stream, DataFormats.Rtf);
                NormalizeRtfLayout(flow);
                return flow;
            }, token);
        }

        private static void NormalizeRtfLayout(DependencyObject node)
        {
            var element = node as TextElement;
            if (element != null)
            {
                string font = element.FontFamily.Source;
                if (font.Length > 160 || font.IndexOfAny(new[] { '/', '\\', ':', '#', '\0' }) >= 0)
                    element.FontFamily = OfficePreviewXml.Font("Times New Roman");
                if (element.FontSize > 120) element.FontSize = 120;
            }
            foreach (object child in LogicalTreeHelper.GetChildren(node))
            {
                var content = child as DependencyObject;
                if (content != null) NormalizeRtfLayout(content);
            }
        }

        internal static byte[] ReadFile(string path, CancellationToken token, int limit = FileLimit)
        {
            using (var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete))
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
        private static byte[] PassiveRtf(byte[] data, CancellationToken token, out bool omitted)
        {
            if (!IsRtf(data)) throw new InvalidDataException("RTF 文档头无效。");
            string source = ByteEncoding.GetString(data);
            var text = new StringBuilder(Math.Min(source.Length, 65536));
            var groups = new Stack<RtfGroup>();
            omitted = false;
            int groupCount = 0, nextCheck = 0;
            for (int i = 0; i < source.Length;)
            {
                if (i >= nextCheck) { token.ThrowIfCancellationRequested(); nextCheck = i + 4096; }
                int start = i;
                char c = source[i++];
                if (c == '{')
                {
                    if (groups.Count >= 96 || ++groupCount > 32000)
                        throw new InvalidDataException("RTF 文档结构超出预览上限。");
                    groups.Push(new RtfGroup { Start = text.Length });
                }
                else if (c == '}')
                {
                    if (groups.Count == 0) throw new InvalidDataException("RTF 文档分组无效。");
                    RtfGroup group = groups.Pop();
                    if (group.Omit)
                    {
                        text.Length = group.Start;
                        continue;
                    }
                    if (groups.Count == 0) { text.Append(c); return ByteEncoding.GetBytes(text.ToString()); }
                }
                else if (c == '\\' && i < source.Length)
                {
                    if (!AsciiLetter(source[i])) i++;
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
                    }
                }
                text.Append(source, start, i - start);
            }
            throw new InvalidDataException("RTF 文档分组未结束。");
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
            double width, double height, PixelSize? limit, Func<FlowDocument> create, CancellationToken token)
        {
            Renderer.Wait(token);
            try
            {
                LocalPreviewContent content = null;
                ExceptionDispatchInfo failure = null;
                var worker = new Thread(delegate() {
                    try
                    {
                        token.ThrowIfCancellationRequested();
                        FlowDocument flow = create();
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
                            string text = new TextRange(flow.ContentStart, flow.ContentEnd).Text.Trim();
                            result.Text = text.Length <= 16000 ? text : text.Substring(0, 16000);
                            using (DocumentPage page = paginator.GetPage(0))
                            {
                                if (page != DocumentPage.Missing && page.Visual != null)
                                    result.PageImage = PaintPage(page.Visual, width, height, limit, token);
                            }
                        }
                        if (kind == LocalPreviewKind.Office && result.PageImage != null)
                            result.Word = WordPreviewState.Partial;
                        content = result;
                    }
                    catch (Exception ex) { failure = ExceptionDispatchInfo.Capture(ex); }
                    finally { Dispatcher.CurrentDispatcher.InvokeShutdown(); }
                }) { IsBackground = true, Name = "TrackpadForceClick.FormattedDocumentPage" };
                worker.SetApartmentState(ApartmentState.STA);
                worker.Start();
                worker.Join();
                if (failure != null) failure.Throw();
                token.ThrowIfCancellationRequested();
                return content;
            }
            finally { Renderer.Release(); }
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
