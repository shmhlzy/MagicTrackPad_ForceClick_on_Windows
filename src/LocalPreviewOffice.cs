using System;
using System.Collections.Generic;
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
                return PreviewSta.Draw(token, ct => ReadCore(path, ct, limit, firstPage, family,
                    text => Interlocked.Exchange(ref fallback, text)), family == OfficeFormat.Word ? PreviewNetwork.ReadIdleMs : Timeout.Infinite);
            }
            catch (TimeoutException)
            {
                token.ThrowIfCancellationRequested();
                var saved = Volatile.Read(ref fallback);
                if (saved == null) throw;
                return saved;
            }
        }

        private static LocalPreviewContent ReadCore(string path, CancellationToken token, System.Drawing.Size? limit,
            Action<LocalPreviewContent> firstPage, OfficeFormat family, Action<LocalPreviewContent> saveFallback)
        {
            if (family == OfficeFormat.PowerPoint)
                return LocalPreviewPowerPoint.Read(path, limit ?? new System.Drawing.Size(1600, 1200), firstPage, token);
            var content = new LocalPreviewContent {
                Kind = LocalPreviewKind.Office, Title = Path.GetFileName(path), OfferPeek = true
            };
            using (var file = PreviewNetwork.OpenRead(path, FileShare.ReadWrite | FileShare.Delete))
            {
                LocalPreviewContent.ValidateOfficeZip(file, token);
                using (var archive = new ZipArchive(file, ZipArchiveMode.Read))
                {
                    var relationships = ReadMetadata(archive, "_rels/.rels", token);
                    string main = FindTarget(relationships, string.Empty, null, "officeDocument");
                    switch (family)
                    {
                        case OfficeFormat.Word:
                            string document = main ?? "word/document.xml";
                            content.Text = ReadWordParagraphs(archive, document, token);
                            content.Summary = "Word · 正文节选";
                            if (!string.IsNullOrWhiteSpace(content.Text)) saveFallback(new LocalPreviewContent {
                                Kind = content.Kind, Text = content.Text, Title = content.Title, Summary = content.Summary, OfferPeek = true });
                            if (limit.HasValue || firstPage != null)
                                content = LocalPreviewWord.Render(archive, document, content,
                                    limit ?? new System.Drawing.Size(1600, 1200), firstPage, token);
                            break;
                        case OfficeFormat.Excel:
                            ReadWorkbook(content, archive, main ?? "xl/workbook.xml", limit.HasValue || firstPage != null, token);
                            break;
                        default:
                            throw new InvalidDataException("无法识别 Office 文件类型。");
                    }
                    bool template = IsTemplate(Path.GetExtension(path));
                    if (string.IsNullOrWhiteSpace(content.Text) && content.Table == null &&
                        (content.PageImage == null || (template && IsBlankPage(content.PageImage, token))))
                    {
                        content.PageImage = ReadThumbnail(archive, relationships, token);
                        if (content.PageImage != null)
                        {
                            content.Word = WordPreviewState.None;
                            content.Summary = family + (template ? " · 模板内嵌预览" : " · 文档缩略图");
                        }
                        else if (template)
                        {
                            content.Summary = family + " · 空白模板";
                            content.Text = "模板中没有可显示的示例内容";
                        }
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

        private static void ReadWorkbook(LocalPreviewContent content, ZipArchive archive, string workbook, bool draw, CancellationToken token)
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
            if (sheet == null) return;
            string strings = FindTarget(links, workbook, null, "sharedStrings") ?? "xl/sharedStrings.xml";
            string stylePart = FindTarget(links, workbook, null, "styles") ?? "xl/styles.xml";
            var settings = OfficePreviewXml.Child(book == null ? null : book.DocumentElement, "workbookPr");
            string date1904 = OfficePreviewXml.Attribute(settings, "date1904");
            var style = new ExcelPreviewStyles(ReadOptionalMetadata(archive, stylePart, token),
                ReadTheme(archive, workbook, links, token), date1904 == "1" || date1904 == "true");
            var layout = new ExcelWorksheetLayout();
            ExcelPreviewCell[][] cells;
            content.Table = ReadWorksheet(archive, sheet, strings, style, layout, out cells, token);
            if (!draw || content.Table == null) return;
            content.Excel = ExcelSheetPreview.Draw(cells, content.Table, layout, style, token);
        }

        private static string ReadWordParagraphs(ZipArchive archive, string path, CancellationToken token)
        {
            ZipArchiveEntry entry = path == null ? null : LocalPreviewOffice.Part(archive, path);
            if (entry == null) return null;
            var text = new StringBuilder();
            int lines = 0;
            ReadPrefix(entry, token, reader => {
                while (text.Length < TextLength && lines < TextLines && reader.Read())
                {
                    token.ThrowIfCancellationRequested();
                    string uri = reader.NamespaceURI;
                    if (uri.IndexOf("/wordprocessingml/", StringComparison.Ordinal) < 0) continue;
                    string name = reader.LocalName;
                    if (reader.NodeType == XmlNodeType.Element)
                    {
                        if (name == "t") AppendValue(reader, text, TextLength);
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
            return text.ToString().TrimEnd('\r', '\n');
        }

        private static string[][] ReadWorksheet(ZipArchive archive, string path, string stringsPath, ExcelPreviewStyles styles,
            ExcelWorksheetLayout layout, out ExcelPreviewCell[][] result, CancellationToken token)
        {
            result = new ExcelPreviewCell[SheetRows][];
            ZipArchiveEntry sheet = LocalPreviewOffice.Part(archive, path);
            if (sheet == null) return null;
            int columns = 0, rowCount = 0, nextRow = 0;
            var rows = result;
            var shared = new HashSet<int>();
            bool inspectTail = sheet.Length <= 512 * 1024;
            ReadPrefix(sheet, token, reader => {
                while (reader.Read())
                {
                    token.ThrowIfCancellationRequested();
                    if (reader.NodeType != XmlNodeType.Element) continue;
                    if (reader.LocalName != "row") { layout.Read(reader); continue; }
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
                            var cell = ReadCell(row, rowStyle ?? layout.ColumnStyles[col], token);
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
            if (rowCount == 0 || columns == 0) return null;
            foreach (ExcelPreviewRange merge in layout.Merges)
            {
                rowCount = Math.Min(SheetRows, Math.Max(rowCount, merge.Bottom - layout.FirstRow + 1));
                columns = Math.Min(SheetColumns, Math.Max(columns, merge.Right + 1));
            }
            var strings = ReadSharedStrings(LocalPreviewOffice.Part(archive, stringsPath), shared, token);
            var table = new string[rowCount][];
            for (int row = 0; row < table.Length; row++)
            {
                table[row] = new string[columns];
                for (int col = 0; col < columns; col++)
                {
                    ExcelPreviewCell cell = rows[row] == null ? null : rows[row][col];
                    string value;
                    table[row][col] = cell == null ? string.Empty : cell.Number ? styles.FormatNumber(cell.Value, cell.Style) :
                        cell.SharedIndex < 0 ? cell.Value :
                        strings.TryGetValue(cell.SharedIndex, out value) ? value : "…";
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

        private static ExcelPreviewCell ReadCell(XmlReader reader, int rowStyle, CancellationToken token)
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
            if (type == "b") text = text == "1" ? "TRUE" : text == "0" ? "FALSE" : text;
            if (text.Length == 0 && formula.Length != 0) text = "=" + formula;
            return new ExcelPreviewCell { Value = text, Style = style, Number =
                (string.IsNullOrEmpty(type) || type == "n") && text.Length > 0 && text[0] != '=' };
        }

        private static Dictionary<int, string> ReadSharedStrings(ZipArchiveEntry entry, HashSet<int> needed, CancellationToken token)
        {
            var values = new Dictionary<int, string>();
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
                            var text = new StringBuilder();
                            using (XmlReader item = reader.ReadSubtree())
                            {
                                while (text.Length < CellLength && item.Read())
                                {
                                    token.ThrowIfCancellationRequested();
                                    if (item.NodeType == XmlNodeType.Element && item.LocalName == "rPh") { using (item.ReadSubtree()) { } continue; }
                                    if (item.NodeType == XmlNodeType.Element && item.LocalName == "t")
                                        AppendValue(item, text, CellLength);
                                }
                            }
                            values.Add(index, text.ToString());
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

        private static void AppendValue(XmlReader node, StringBuilder buffer, int maximum)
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

        internal static void ReadPrefix(ZipArchiveEntry entry, CancellationToken token, Action<XmlReader> read, int limit = BodyLimit)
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
