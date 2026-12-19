using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Media.Imaging;
using System.Xml;

namespace TrackpadForceClick
{
    internal static class LocalPreviewOffice
    {
        private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<ZipArchive, Dictionary<string, ZipArchiveEntry>> Parts =
            new System.Runtime.CompilerServices.ConditionalWeakTable<ZipArchive, Dictionary<string, ZipArchiveEntry>>();

        internal static ZipArchiveEntry Part(ZipArchive archive, string name)
        {
            var index = Parts.GetValue(archive, zip => {
                var entries = new Dictionary<string, ZipArchiveEntry>(StringComparer.OrdinalIgnoreCase);
                foreach (var entry in zip.Entries)
                    entries[entry.FullName] = entries.ContainsKey(entry.FullName) ? null : entry;
                return entries;
            });
            ZipArchiveEntry found;
            return name != null && index.TryGetValue(name, out found) ? found : null;
        }

        private enum OfficeFormat { Unsupported, Word, Excel, PowerPoint }
        private const int TextLength = 18000;
        private const int TextLines = 200;
        private const int SheetRows = ExcelWorksheetLayout.RowLimit;
        private const int SheetColumns = ExcelWorksheetLayout.ColumnLimit;
        private const int CellLength = 240;
        private const int MetadataLimit = 512 * 1024;
        private const int BodyLimit = 8 * 1024 * 1024;
        private const int ThumbnailLimit = 1024 * 1024;
        private const string Relationship = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
        private const string StrictRelationship = "http://purl.oclc.org/ooxml/officeDocument/relationships";

        internal static bool Supports(string extension) { return OfficeType(extension) != OfficeFormat.Unsupported; }
        internal static bool IsPowerPoint(string extension) { return OfficeType(extension) == OfficeFormat.PowerPoint; }

        internal static bool IsTemplate(string extension)
        {
            switch ((extension ?? string.Empty).ToLowerInvariant())
            {
                case ".dotx": case ".dotm": case ".xltx": case ".xltm": case ".potx": case ".potm": return true;
                default: return false;
            }
        }

        private static OfficeFormat OfficeType(string extension)
        {
            switch ((extension ?? string.Empty).ToLowerInvariant())
            {
                case ".docx": case ".docm": case ".dotx": case ".dotm": return OfficeFormat.Word;
                case ".xlsx": case ".xlsm": case ".xltx": case ".xltm": return OfficeFormat.Excel;
                case ".pptx": case ".pptm": case ".potx": case ".potm": case ".ppsx": case ".ppsm": return OfficeFormat.PowerPoint;
                default: return OfficeFormat.Unsupported;
            }
        }

        internal static LocalPreviewContent Read(string path, CancellationToken token,
            System.Drawing.Size? limit = null, Action<LocalPreviewContent> firstPage = null)
        {
            token.ThrowIfCancellationRequested();
            OfficeFormat family = OfficeType(Path.GetExtension(path));
            if (family == OfficeFormat.Excel) return ReadCore(path, token, limit, firstPage, family, null);
            LocalPreviewContent fallback = null;
            if (family == OfficeFormat.Word && firstPage != null)
            {
                var publish = firstPage;
                firstPage = page => {
                    if (page.Word == WordPreviewState.Preliminary && page.PageImage != null)
                        Interlocked.Exchange(ref fallback, LocalPreviewWord.TimeoutPage(page));
                    publish(page);
                };
            }
            try
            {
                var page = PreviewSta.Draw(token, ct => ReadCore(path, ct, limit, firstPage, family,
                    text => Interlocked.Exchange(ref fallback, text)), family == OfficeFormat.Word ? PreviewNetwork.ReadIdleMs : PreviewNetwork.TotalReadMs);
                if (page.NeedsDesktopFont && StandalonePreview.Elevated)
                {
                    // The in-process result already has usable text and a page in local fonts.
                    // Only replace the page after the entire ordinary response has been verified.
                    if (page.PageImage != null && firstPage != null) firstPage(page);
                    return DesktopPage(path, limit ?? new System.Drawing.Size(1600,1200), page, token);
                }
                return page;
            }
            catch (TimeoutException)
            {
                token.ThrowIfCancellationRequested();
                var saved = Volatile.Read(ref fallback);
                if (saved == null) throw;
                return saved;
            }
        }

        private const int DesktopSide = 4096;

        internal static LocalPreviewContent DesktopPage(string path, System.Drawing.Size size,
            LocalPreviewContent original, CancellationToken token)
        {
            try
            {
                return DesktopPreviewWorker.Read(DesktopRead.OfficePage, path, PreviewNetwork.IsReading ? 15000 : 6000, token, reader => {
                    WordPreviewState word = (WordPreviewState)reader.ReadByte();
                    PowerPointPreviewState slide = (PowerPointPreviewState)reader.ReadByte();
                    if (IsPowerPoint(Path.GetExtension(path)) ?
                        (word != WordPreviewState.None || (slide != PowerPointPreviewState.Rendered && slide != PowerPointPreviewState.Partial)) :
                        (slide != PowerPointPreviewState.None || (word != WordPreviewState.Paginated && word != WordPreviewState.Partial)))
                        throw new InvalidDataException();
                    string summary = DesktopPreviewWorker.ReadText(reader, 4096);
                    int w = reader.ReadInt32(), h = reader.ReadInt32();
                    if (w < 1 || w > DesktopSide || h < 1 || h > DesktopSide ||
                        reader.BaseStream.Length - reader.BaseStream.Position != w * h * 4) throw new InvalidDataException();
                    var bitmap = BitmapSource.Create(w,h,96,96,System.Windows.Media.PixelFormats.Bgra32,
                        null,reader.ReadBytes(w*h*4),w*4);
                    bitmap.Freeze();
                    return new LocalPreviewContent { Kind = LocalPreviewKind.Office, Title = original.Title,
                        Text = original.Text, SpeakerNotes = original.SpeakerNotes, Word = word, PowerPoint = slide,
                        Summary = string.IsNullOrEmpty(summary) ? null : summary, PageImage = bitmap };
                }, Math.Max(1, Math.Min(DesktopSide, size.Width)), Math.Max(1, Math.Min(DesktopSide, size.Height)));
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                token.ThrowIfCancellationRequested();
                Debug.WriteLine(ex);
                return original;
            }
        }

        internal static void WriteDesktopPage(string path, int width, int height, BinaryWriter writer)
        {
            var family = OfficeType(Path.GetExtension(path));
            if ((family != OfficeFormat.Word && family != OfficeFormat.PowerPoint) ||
                width < 1 || width > DesktopSide || height < 1 || height > DesktopSide) throw new InvalidDataException();
            var page = Read(path, CancellationToken.None, new System.Drawing.Size(width,height));
            BitmapSource image = page.PageImage;
            if (image == null || image.PixelWidth > DesktopSide || image.PixelHeight > DesktopSide)
                throw new InvalidDataException();
            if (image.Format != System.Windows.Media.PixelFormats.Bgra32)
                image = new FormatConvertedBitmap(image,System.Windows.Media.PixelFormats.Bgra32,null,0);
            writer.Write((byte)page.Word);
            writer.Write((byte)page.PowerPoint);
            DesktopPreviewWorker.WriteText(writer, page.Summary);
            writer.Write(image.PixelWidth);
            writer.Write(image.PixelHeight);
            var pixels = new byte[image.PixelWidth * image.PixelHeight * 4];
            image.CopyPixels(pixels,image.PixelWidth * 4,0);
            writer.Write(pixels);
        }

        private static LocalPreviewContent ReadCore(string path, CancellationToken token, System.Drawing.Size? limit,
            Action<LocalPreviewContent> firstPage, OfficeFormat family, Action<LocalPreviewContent> saveFallback)
        {
            if (family == OfficeFormat.PowerPoint)
                return LocalPreviewPowerPoint.Read(path, limit ?? new System.Drawing.Size(1600, 1200), firstPage, token);
            var content = new LocalPreviewContent {
                Kind = LocalPreviewKind.Office, Title = Path.GetFileName(path)
            };
            using (var file = PreviewNetwork.OpenRead(path, FileShare.ReadWrite | FileShare.Delete))
            {
                LocalPreviewContent.ValidateOfficeZip(file, token);
                using (var archive = new ZipArchive(file, ZipArchiveMode.Read))
                {
                    var relationships = ReadMetadata(archive, "_rels/.rels", token);
                    string main = FindTarget(relationships, string.Empty, null, "officeDocument");
                    bool truncated;
                    switch (family)
                    {
                        case OfficeFormat.Word:
                            string document = main ?? "word/document.xml";
                            content.Text = ReadWordParagraphs(archive, document, token, out truncated);
                            content.Summary = "Word · 正文节选";
                            if (!string.IsNullOrWhiteSpace(content.Text)) saveFallback(new LocalPreviewContent {
                                Kind = content.Kind, Text = content.Text, Title = content.Title, Summary = content.Summary });
                            if (limit.HasValue || firstPage != null)
                                content = LocalPreviewWord.Render(archive, document, content,
                                    limit ?? new System.Drawing.Size(1600, 1200), firstPage, token);
                            break;
                        case OfficeFormat.Excel:
                            truncated = ReadWorkbook(content, archive, main ?? "xl/workbook.xml", limit.HasValue || firstPage != null, token);
                            break;
                        default:
                            throw new InvalidDataException("无法识别 Office 文件类型。");
                    }
                    if (string.IsNullOrWhiteSpace(content.Text) && content.Table == null)
                    {
                        bool template = IsTemplate(Path.GetExtension(path));
                        if (content.PageImage == null || (template && IsBlankPage(content.PageImage, token)))
                        {
                            content.PageImage = ReadThumbnail(archive, relationships, token);
                            if (content.PageImage != null)
                            {
                                content.Word = WordPreviewState.None;
                                content.Summary = family + (template ? " · 模板内嵌预览" : " · 文档缩略图");
                            }
                            else if (template && !truncated)
                            {
                                content.Summary = family + " · 空白模板";
                                content.Text = "模板中没有可显示的示例内容";
                            }
                        }
                        if (truncated) content.Text = "文档正文超出预览读取上限。";
                    }
                }
            }
            token.ThrowIfCancellationRequested();
            return content;
        }

        // A style-only template can render a white page even though its saved
        // cover illustrates the available design. Preserve any drawn content.
        internal static bool IsBlankPage(BitmapSource page, CancellationToken token)
        {
            if (page.Format != System.Windows.Media.PixelFormats.Pbgra32) return false;
            var line = new byte[page.PixelWidth * 4];
            for (int y = 0; y < page.PixelHeight; y++)
            {
                token.ThrowIfCancellationRequested();
                page.CopyPixels(new System.Windows.Int32Rect(0, y, page.PixelWidth, 1), line, line.Length, 0);
                for (int i = 0; i < line.Length; i += 4)
                    if (line[i + 3] > 0 && (line[i] < line[i + 3] || line[i + 1] < line[i + 3] || line[i + 2] < line[i + 3])) return false;
            }
            return true;
        }

        private static bool ReadWorkbook(LocalPreviewContent content, ZipArchive archive, string workbook, bool draw, CancellationToken token)
        {
            XmlDocument book = ReadMetadata(archive, workbook, token);
            XmlDocument links = ReadMetadata(archive, RelationshipsPath(workbook), token);
            string sheet = null, name = null;
            if (book != null)
            {
                foreach (XmlElement entry in book.GetElementsByTagName("sheet", "*"))
                {
                    token.ThrowIfCancellationRequested();
                    if (entry.GetAttribute("state").EndsWith("hidden", StringComparison.OrdinalIgnoreCase)) continue;
                    string id = GetRelationshipId(entry);
                    if (string.IsNullOrEmpty(id)) continue;
                    sheet = FindTarget(links, workbook, id, "worksheet");
                    if (sheet == null) continue;
                    name = entry.GetAttribute("name");
                    break;
                }
            }
            if (sheet == null && links == null) sheet = "xl/worksheets/sheet1.xml";
            content.Summary = "Excel · " + (string.IsNullOrEmpty(name) ? "首张工作表" : name) +
                " · 最多 60 行、12 列";
            if (sheet == null) return false;
            string strings = FindTarget(links, workbook, null, "sharedStrings") ?? "xl/sharedStrings.xml";
            string stylePart = FindTarget(links, workbook, null, "styles") ?? "xl/styles.xml";
            var settings = OfficePreviewXml.Child(book == null ? null : book.DocumentElement, "workbookPr");
            string date1904 = OfficePreviewXml.Attribute(settings, "date1904");
            string features = FindTarget(links, workbook, null, "FeaturePropertyBag") ?? "xl/featurePropertyBag/featurePropertyBag.xml";
            var style = new ExcelPreviewStyles(ReadOptionalMetadata(archive, stylePart, token),
                ReadTheme(archive, workbook, links, token), date1904 == "1" || date1904 == "true",
                ReadOptionalMetadata(archive,features,token));
            var layout = new ExcelWorksheetLayout();
            layout.Controls.SheetName = name;
            layout.Controls.Book = book;
            layout.Controls.BookLinks = links;
            layout.Controls.BookPart = workbook;
            ExcelPreviewCell[][] cells;
            bool truncated;
            content.Table = ReadWorksheet(archive, sheet, strings, style, layout, out cells, out truncated, token);
            if (!draw || content.Table == null) return truncated;
            content.Excel = ExcelSheetPreview.Draw(cells, content.Table, layout, style, token);
            if (content.Excel != null) content.Summary = layout.Fonts.Summary(content.Summary);
            else if (layout.Controls.Any) content.Summary += " · 控件请在原文件中核对";
            return truncated;
        }

        private static string ReadWordParagraphs(ZipArchive archive, string path, CancellationToken token, out bool truncated)
        {
            truncated = false;
            ZipArchiveEntry entry = path == null ? null : Part(archive, path);
            if (entry == null) return null;
            var text = new StringBuilder();
            int lines = 0, hiddenControl = -1;
            var field = new WordFieldState();
            var controlBudget = new PreviewXmlBudget(BodyLimit, 32000);
            string family = "";
            truncated = ReadPrefix(entry, token, reader => {
                while (text.Length < TextLength && lines < TextLines && reader.Read())
                {
                    token.ThrowIfCancellationRequested();
                    string uri = reader.NamespaceURI;
                    if (uri.IndexOf("/wordprocessingml/", StringComparison.Ordinal) < 0) continue;
                    string name = reader.LocalName;
                    if (hiddenControl >= 0)
                    {
                        if (reader.NodeType == XmlNodeType.EndElement && reader.Depth == hiddenControl && name == "sdt")
                            hiddenControl = -1;
                        continue;
                    }
                    if (reader.NodeType == XmlNodeType.Element)
                    {
                        if (name == "r") family = "";
                        if (name == "p" && field.Hidden) field = new WordFieldState();
                        if (name == "fldChar" || name == "sdtPr")
                        {
                            int parentDepth = reader.Depth - 1;
                            XmlElement part;
                            try { part = controlBudget.ReadElement(reader, token); }
                            catch (InvalidDataException) { text.Append("〔控件待核对〕"); break; }
                            var control = name == "fldChar" ? field.Visit(part) :
                                field.Hidden ? null : WordPreviewForms.ContentProperties(part, null, true);
                            if (control != null)
                            {
                                text.Append(control.Plain);
                                if (name == "sdtPr") hiddenControl = parentDepth;
                            }
                            continue;
                        }
                        if (field.Hidden) continue;
                        if (name == "rFonts")
                            family = OfficeFonts.SafeName(reader.GetAttribute("ascii",uri) ?? reader.GetAttribute("hAnsi",uri));
                        else if (name == "sym")
                        {
                            char glyph;
                            if (OfficeFonts.TrySymbol(reader.GetAttribute("char",uri),out glyph))
                                text.Append(OfficeFonts.PlainSymbol(reader.GetAttribute("font",uri),glyph));
                        }
                        else if (name == "t" && OfficeFonts.IsSymbol(family))
                        {
                            var value = new StringBuilder();
                            AppendValue(reader, value, TextLength - text.Length);
                            foreach (char ch in value.ToString())
                            {
                                if (text.Length >= TextLength) break;
                                text.Append(char.IsWhiteSpace(ch) ? ch.ToString() : OfficeFonts.PlainSymbol(family,ch));
                            }
                        }
                        else if (name == "t") AppendValue(reader, text, TextLength);
                        else if (name == "tab") text.Append('\t');
                        else if (name == "br" || name == "cr") { text.AppendLine(); lines++; }
                    }
                    else if (reader.NodeType == XmlNodeType.EndElement && name == "p" && text.Length != 0)
                    {
                        text.AppendLine();
                        lines++;
                    }
                }
            });
            if (text.Length > TextLength) text.Length = TextLength;
            return text.ToString().TrimEnd('\r', '\n');
        }

        private static string[][] ReadWorksheet(ZipArchive archive, string path, string stringsPath, ExcelPreviewStyles styles,
            ExcelWorksheetLayout layout, out ExcelPreviewCell[][] result, out bool truncated, CancellationToken token)
        {
            result = new ExcelPreviewCell[SheetRows][];
            truncated = false;
            ZipArchiveEntry sheet = Part(archive, path);
            if (sheet == null) return null;
            int columns = 0, rowCount = 0, nextRow = 0;
            var rows = result;
            var shared = new HashSet<int>();
            var richBudget = new PreviewXmlBudget(BodyLimit, 64000);
            bool inspectTail = sheet.Length <= 512 * 1024;
            truncated = ReadPrefix(sheet, token, reader => {
                while (reader.Read())
                {
                    token.ThrowIfCancellationRequested();
                    if (reader.NodeType != XmlNodeType.Element) continue;
                    if (reader.LocalName != "row")
                    {
                        layout.Read(reader);
                        layout.Controls.Read(reader,token);
                        continue;
                    }
                    int rowNumber = Math.Max(1, OfficePreviewXml.Integer(reader.GetAttribute("r"), nextRow + 1));
                    int absolute = Math.Min(1048575, Math.Max(nextRow, rowNumber - 1));
                    if (rowCount == 0 && absolute >= SheetRows) layout.FirstRow = absolute;
                    nextRow = absolute + 1;
                    int index = absolute - layout.FirstRow;
                    if (index >= SheetRows) { if (!inspectTail) break; continue; }
                    var cells = new ExcelPreviewCell[SheetColumns];
                    int? rowStyle = layout.TrackRow(reader, index);
                    int next = 0;
                    using (XmlReader row = reader.ReadSubtree())
                    {
                        while (row.Read())
                        {
                            token.ThrowIfCancellationRequested();
                            if (row.NodeType != XmlNodeType.Element || row.LocalName != "c") continue;
                            int col = ColumnIndex(row.GetAttribute("r"), next);
                            next = col + 1;
                            if (col >= SheetColumns) continue;
                            var cell = ReadCell(row, rowStyle ?? layout.ColumnStyles[col], styles, richBudget, token);
                            cells[col] = cell;
                            columns = Math.Max(columns, col + 1);
                            if (cell.SharedIndex >= 0) shared.Add(cell.SharedIndex);
                        }
                    }
                    rows[index] = cells;
                    rowCount = Math.Max(rowCount, index + 1);
                    if (rowCount == SheetRows && !inspectTail) break;
                }
            });
            layout.Controls.Load(archive,path,layout,token,ref rowCount,ref columns);
            if (rowCount == 0 || columns == 0) return null;
            foreach (ExcelPreviewRange merge in layout.Merges)
            {
                rowCount = Math.Min(SheetRows, Math.Max(rowCount, merge.Bottom - layout.FirstRow + 1));
                columns = Math.Min(SheetColumns, Math.Max(columns, merge.Right + 1));
            }
            layout.Controls.ReadListSources(archive,path,layout.FirstRow,rowCount,columns,shared,token);
            var strings = ReadSharedStrings(LocalPreviewOffice.Part(archive, stringsPath), shared, styles, richBudget, token);
            layout.Controls.ResolveLabels(strings);
            var table = new string[rowCount][];
            for (int row = 0; row < table.Length; row++)
            {
                table[row] = new string[columns];
                for (int col = 0; col < columns; col++)
                {
                    ExcelPreviewCell cell = rows[row] == null ? null : rows[row][col];
                    ExcelPreviewCell sharedText;
                    if (cell != null && cell.SharedIndex >= 0 && strings.TryGetValue(cell.SharedIndex, out sharedText))
                    {
                        cell.Value = sharedText.Value;
                        cell.Rich = sharedText.Rich;
                        cell.SharedIndex = -1;
                    }
                    table[row][col] = cell == null ? string.Empty : cell.Number ? styles.FormatNumber(cell.Value, cell.Style) :
                        cell.SharedIndex < 0 ? cell.Value : "…";
                }
            }
            return table;
        }

        private static int ColumnIndex(string address, int next)
        {
            if (string.IsNullOrEmpty(address)) return next;
            int column = 0;
            foreach (char raw in address)
            {
                char c = char.ToUpperInvariant(raw);
                if (c < 'A' || c > 'Z') break;
                column = column * 26 + c - 'A' + 1;
                if (column > SheetColumns) return SheetColumns;
            }
            return column == 0 ? next : column - 1;
        }

        private static ExcelPreviewCell ReadCell(XmlReader reader, int rowStyle, ExcelPreviewStyles styles,
            PreviewXmlBudget budget, CancellationToken token)
        {
            string type = reader.GetAttribute("t");
            int style = Math.Max(0, OfficePreviewXml.Integer(reader.GetAttribute("s"), rowStyle));
            var value = new StringBuilder();
            var formula = new StringBuilder();
            using (XmlReader cell = reader.ReadSubtree())
            {
                while (cell.Read())
                {
                    token.ThrowIfCancellationRequested();
                    if (cell.NodeType != XmlNodeType.Element) continue;
                    if (type == "inlineStr" && cell.LocalName == "is")
                        return RichString(cell, style, styles, budget, token);
                    if (cell.LocalName == "rPh") { using (cell.ReadSubtree()) { } continue; }
                    if (cell.LocalName == "v" || (type == "inlineStr" && cell.LocalName == "t"))
                        AppendValue(cell, value, CellLength);
                    else if (cell.LocalName == "f") AppendValue(cell, formula, CellLength - 1);
                }
            }
            string text = value.ToString();
            int index;
            if (type == "s" && int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out index))
                return new ExcelPreviewCell { SharedIndex = index, Value = text, Style = style };
            if (type == "b" && (text == "1" || text == "0" || text == "true" || text == "false"))
            {
                bool on = text == "1" || text == "true";
                return new ExcelPreviewCell { Style = style, Value = on ? "TRUE" : "FALSE", Checked = on };
            }
            if (text.Length == 0 && formula.Length != 0) text = "=" + formula;
            return new ExcelPreviewCell { Value = text, Style = style, Number =
                (string.IsNullOrEmpty(type) || type == "n") && text.Length > 0 && text[0] != '=' };
        }

        private static ExcelPreviewCell RichString(XmlReader source, int style, ExcelPreviewStyles styles,
            PreviewXmlBudget budget, CancellationToken token)
        {
            var cell = new ExcelPreviewCell { Style = style };
            var text = new StringBuilder();
            ExcelTextSpan current = null;
            using (var item = source.ReadSubtree())
            {
                while (text.Length < CellLength && item.Read())
                {
                    token.ThrowIfCancellationRequested();
                    if (item.NodeType != XmlNodeType.Element) continue;
                    if (item.LocalName == "rPh") { using (item.ReadSubtree()) { } continue; }
                    if (item.LocalName == "r") current = null;
                    if (item.LocalName == "rPr" && (cell.Rich == null || cell.Rich.Count < 48))
                    {
                        try { current = styles.RichStyle(budget.ReadElement(item,token)); }
                        catch (InvalidDataException) { current = null; }
                    }
                    if (item.LocalName != "t" || item.NodeType != XmlNodeType.Element) continue;
                    int offset = text.Length;
                    AppendValue(item,text,CellLength);
                    if (current != null && text.Length > offset)
                    {
                        current.Start = offset;
                        current.Length = text.Length-offset;
                        if (cell.Rich == null) cell.Rich = new List<ExcelTextSpan>();
                        cell.Rich.Add(current);
                    }
                    current = null;
                }
            }
            cell.Value = text.ToString();
            return cell;
        }

        private static Dictionary<int, ExcelPreviewCell> ReadSharedStrings(ZipArchiveEntry entry, HashSet<int> needed,
            ExcelPreviewStyles styles, PreviewXmlBudget budget, CancellationToken token)
        {
            var values = new Dictionary<int, ExcelPreviewCell>();
            if (entry == null || needed.Count == 0) return values;
            try
            {
                ReadPrefix(entry, token, reader => {
                    int index = 0;
                    while (needed.Count != 0 && reader.Read())
                    {
                        token.ThrowIfCancellationRequested();
                        if (reader.NodeType != XmlNodeType.Element || reader.LocalName != "si") continue;
                        if (needed.Remove(index))
                        {
                            values.Add(index, RichString(reader,0,styles,budget,token));
                        }
                        index++;
                    }
                });
            }
            // The optional shared table can fail after some cells have already been resolved.
            catch (XmlException) { }
            catch (InvalidDataException) { }
            return values;
        }

        internal static void AppendValue(XmlReader node, StringBuilder buffer, int maximum)
        {
            using (XmlReader value = node.ReadSubtree())
            {
                char[] chunk = new char[256];
                while (buffer.Length < maximum && value.Read())
                {
                    if (value.NodeType != XmlNodeType.Text && value.NodeType != XmlNodeType.CDATA &&
                        value.NodeType != XmlNodeType.SignificantWhitespace && value.NodeType != XmlNodeType.Whitespace) continue;
                    int bytes;
                    while (buffer.Length < maximum &&
                        (bytes = value.ReadValueChunk(chunk, 0, Math.Min(chunk.Length, maximum - buffer.Length))) > 0)
                        buffer.Append(chunk, 0, bytes);
                }
            }
        }

        internal static bool ReadPrefix(ZipArchiveEntry entry, CancellationToken token, Action<XmlReader> read, int limit = BodyLimit)
        {
            token.ThrowIfCancellationRequested();
            var budget = new PreviewPartBudget(limit);
            try
            {
                // A large part can still have a complete preview near the beginning.
                using (XmlReader reader = PreviewXmlBudget.OpenReader(budget.OpenStream(entry.Open(), limit, token), limit))
                    read(reader);
            }
            catch (InvalidDataException) { if (!budget.LimitExceeded) throw; }
            catch (XmlException) { if (!budget.LimitExceeded) throw; }
            return budget.LimitExceeded;
        }

        private static XmlDocument ReadMetadata(ZipArchive archive, string part, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            ZipArchiveEntry entry = LocalPreviewOffice.Part(archive, part);
            if (entry == null) return null;
            return new PreviewXmlBudget(MetadataLimit).Read(entry, MetadataLimit, token);
        }

        internal static XmlDocument ReadOptionalMetadata(ZipArchive archive, string part, CancellationToken token)
        {
            if (part == null) return null;
            try { return ReadMetadata(archive, part, token); }
            catch (IOException) { return null; }
            catch (InvalidDataException) { return null; }
            catch (XmlException) { return null; }
        }

        internal static OfficePreviewTheme ReadTheme(ZipArchive archive, string owner, XmlDocument relationships, CancellationToken token)
        {
            var target = FindTarget(relationships, owner, null, "theme");
            return new OfficePreviewTheme(ReadOptionalMetadata(archive, target, token));
        }

        internal static string RelationshipsPath(string part)
        {
            int slash = part.LastIndexOf('/') + 1;
            return part.Substring(0, slash) + "_rels/" + part.Substring(slash) + ".rels";
        }

        internal static string GetRelationshipId(XmlElement item)
        {
            string id = item.GetAttribute("id", Relationship);
            return string.IsNullOrEmpty(id) ? item.GetAttribute("id", StrictRelationship) : id;
        }

        internal static string FindTarget(XmlDocument links, string from, string id, string role)
        {
            if (links == null) return null;
            foreach (XmlElement item in links.GetElementsByTagName("Relationship", "*"))
            {
                if ((id != null && item.GetAttribute("Id") != id) ||
                    !item.GetAttribute("Type").EndsWith("/" + role, StringComparison.Ordinal) ||
                    string.Equals(item.GetAttribute("TargetMode"), "External", StringComparison.OrdinalIgnoreCase))
                    continue;
                string target = ResolvePart(from, item.GetAttribute("Target"));
                if (target != null) return target;
            }
            return null;
        }

        internal static string ResolvePart(string from, string target)
        {
            if (string.IsNullOrEmpty(target) || target.Length > 2048) return null;
            target = Uri.UnescapeDataString(target);
            if (target.IndexOfAny(new[] { '\\', ':', '?', '#', '\0' }) >= 0 || target.StartsWith("//", StringComparison.Ordinal))
                return null;
            string path = target.StartsWith("/", StringComparison.Ordinal) ? target.Substring(1) :
                from.Substring(0, from.LastIndexOf('/') + 1) + target;
            var segments = new List<string>();
            foreach (string segment in path.Split('/'))
            {
                if (segment == "..")
                {
                    if (segments.Count == 0) return null;
                    segments.RemoveAt(segments.Count - 1);
                }
                else if (segment.Length != 0 && segment != ".") segments.Add(segment);
            }
            return segments.Count == 0 ? null : string.Join("/", segments);
        }

        internal static BitmapSource ReadEmbeddedThumbnail(string path, CancellationToken token)
        {
            try
            {
                using (var file = PreviewNetwork.OpenRead(path, FileShare.ReadWrite | FileShare.Delete))
                {
                    LocalPreviewContent.ValidateOfficeZip(file, token);
                    using (var archive = new ZipArchive(file, ZipArchiveMode.Read))
                    {
                        XmlDocument links = null;
                        try { links = ReadMetadata(archive, "_rels/.rels", token); }
                        catch (IOException) { }
                        catch (InvalidDataException) { }
                        catch (XmlException) { }
                        return ReadThumbnail(archive, links, token);
                    }
                }
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            catch (InvalidDataException) { }
            return null;
        }

        internal static BitmapSource ReadThumbnail(ZipArchive archive, XmlDocument links, CancellationToken token)
        {
            string related = FindTarget(links, string.Empty, null, "thumbnail");
            ZipArchiveEntry entry = related == null ? null : LocalPreviewOffice.Part(archive, related);
            entry = entry ?? LocalPreviewOffice.Part(archive, "docProps/thumbnail.jpeg") ?? LocalPreviewOffice.Part(archive, "docProps/thumbnail.jpg") ??
                LocalPreviewOffice.Part(archive, "docProps/thumbnail.png");
            if (entry == null || entry.Length <= 0 || entry.Length > ThumbnailLimit) return null;
            string ext = Path.GetExtension(entry.Name).ToLowerInvariant();
            if (ext != ".jpeg" && ext != ".jpg" && ext != ".png" && ext != ".bmp") return null;
            try
            {
                using (var bytes = new MemoryStream((int)entry.Length))
                using (Stream input = entry.Open())
                {
                    byte[] buffer = new byte[8192];
                    while (bytes.Length <= ThumbnailLimit)
                    {
                        token.ThrowIfCancellationRequested();
                        int count = input.Read(buffer, 0, buffer.Length);
                        if (count == 0) break;
                        bytes.Write(buffer, 0, count);
                    }
                    if (bytes.Length > ThumbnailLimit) return null;
                    bytes.Position = 0;
                    if (!PreviewRaster.Embedded(bytes)) return null;
                    var decoder = BitmapDecoder.Create(bytes, BitmapCreateOptions.DelayCreation, BitmapCacheOption.None);
                    if (decoder.Frames.Count == 0) return null;
                    BitmapFrame frame = decoder.Frames[0];
                    int width = frame.PixelWidth, height = frame.PixelHeight;
                    if (width <= 0 || height <= 0 || (long)width * height > 16000000) return null;
                    double scale = Math.Min(1, Math.Min(480.0 / width, 480.0 / height));
                    bytes.Position = 0;
                    var bitmap = new BitmapImage();
                    bitmap.BeginInit();
                    bitmap.StreamSource = bytes;
                    bitmap.CacheOption = BitmapCacheOption.OnLoad;
                    bitmap.DecodePixelWidth = Math.Max(1, (int)Math.Round(width * scale));
                    bitmap.DecodePixelHeight = Math.Max(1, (int)Math.Round(height * scale));
                    bitmap.EndInit();
                    bitmap.Freeze();
                    return bitmap;
                }
            }
            catch (IOException) { return null; }
            catch (FormatException) { return null; }
            catch (NotSupportedException) { return null; }
            catch (ArgumentException) { return null; }
            catch (COMException) { return null; }
        }
    }
}
