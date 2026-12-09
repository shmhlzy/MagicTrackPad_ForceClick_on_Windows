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
        private enum OfficeFormat { Unsupported, Word, Excel, PowerPoint }
        private const int TextLength = 18000;
        private const int TextLines = 200;
        private const int SheetRows = 60;
        private const int SheetColumns = 12;
        private const int CellLength = 240;
        private const int MetadataLimit = 512 * 1024;
        private const int BodyLimit = 8 * 1024 * 1024;
        private const int ThumbnailLimit = 1024 * 1024;
        private const string Relationship = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
        private const string StrictRelationship = "http://purl.oclc.org/ooxml/officeDocument/relationships";

        internal static bool Supports(string extension) { return OfficeType(extension) != OfficeFormat.Unsupported; }
        internal static bool IsPowerPoint(string extension) { return OfficeType(extension) == OfficeFormat.PowerPoint; }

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
            if (family == OfficeFormat.PowerPoint)
                return LocalPreviewPowerPoint.Read(path, limit ?? new System.Drawing.Size(1600, 1200), firstPage, token);
            var content = new LocalPreviewContent {
                Kind = LocalPreviewKind.Office, Title = Path.GetFileName(path), OfferPeek = true
            };
            using (var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            {
                LocalPreviewContent.ValidateOfficeZip(file, token);
                using (var archive = new ZipArchive(file, ZipArchiveMode.Read))
                {
                    var relationships = ReadMetadata(archive, "_rels/.rels", token);
                    string main = FindTarget(relationships, string.Empty, null, "officeDocument");
                    switch (family)
                    {
                        case OfficeFormat.Word:
                            content.Text = ReadWordParagraphs(archive, main ?? "word/document.xml", token);
                            content.Summary = "Word · 正文节选";
                            break;
                        case OfficeFormat.Excel:
                            ReadWorkbook(content, archive, main ?? "xl/workbook.xml", token);
                            break;
                        default:
                            throw new InvalidDataException("无法识别 Office 文件类型。");
                    }
                    if (string.IsNullOrWhiteSpace(content.Text) && content.Table == null)
                    {
                        content.PageImage = ReadThumbnail(archive, relationships, token);
                        if (content.PageImage != null) content.Summary = family + " · 文档缩略图";
                    }
                }
            }
            token.ThrowIfCancellationRequested();
            return content;
        }

        private static void ReadWorkbook(LocalPreviewContent content, ZipArchive archive, string workbook, CancellationToken token)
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
            content.Table = ReadWorksheet(archive, sheet, strings, token);
        }

        private static string ReadWordParagraphs(ZipArchive archive, string path, CancellationToken token)
        {
            ZipArchiveEntry entry = path == null ? null : archive.GetEntry(path);
            if (entry == null) return null;
            var text = new StringBuilder();
            int lines = 0;
            using (XmlReader reader = OpenXml(entry, BodyLimit))
            {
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
            }
            return text.ToString().TrimEnd('\r', '\n');
        }

        private sealed class Cell
        {
            internal string Value;
            internal int SharedIndex = -1;
        }

        private static string[][] ReadWorksheet(ZipArchive archive, string path, string stringsPath, CancellationToken token)
        {
            ZipArchiveEntry sheet = archive.GetEntry(path);
            if (sheet == null) return null;
            int columns = 0;
            var rows = new List<Cell[]>();
            var shared = new HashSet<int>();
            using (XmlReader reader = OpenXml(sheet, BodyLimit))
            {
                while (rows.Count < SheetRows && reader.Read())
                {
                    token.ThrowIfCancellationRequested();
                    if (reader.NodeType != XmlNodeType.Element || reader.LocalName != "row") continue;
                    var cells = new Cell[SheetColumns];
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
                            var cell = ReadCell(row, token);
                            cells[col] = cell;
                            columns = Math.Max(columns, col + 1);
                            if (cell.SharedIndex >= 0) shared.Add(cell.SharedIndex);
                        }
                    }
                    rows.Add(cells);
                }
            }
            if (rows.Count == 0 || columns == 0) return null;
            var strings = ReadSharedStrings(archive.GetEntry(stringsPath), shared, token);
            var table = new string[rows.Count][];
            for (int row = 0; row < table.Length; row++)
            {
                table[row] = new string[columns];
                for (int col = 0; col < columns; col++)
                {
                    Cell cell = rows[row][col];
                    string value;
                    table[row][col] = cell == null ? string.Empty : cell.SharedIndex < 0 ? cell.Value :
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

        private static Cell ReadCell(XmlReader reader, CancellationToken token)
        {
            string type = reader.GetAttribute("t");
            var value = new StringBuilder();
            var formula = new StringBuilder();
            using (XmlReader cell = reader.ReadSubtree())
            {
                while (cell.Read())
                {
                    token.ThrowIfCancellationRequested();
                    if (cell.NodeType != XmlNodeType.Element) continue;
                    if (cell.LocalName == "v" || (type == "inlineStr" && cell.LocalName == "t"))
                        AppendValue(cell, value, CellLength);
                    else if (cell.LocalName == "f") AppendValue(cell, formula, CellLength - 1);
                }
            }
            string text = value.ToString();
            int index;
            if (type == "s" && int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out index))
                return new Cell { SharedIndex = index, Value = text };
            if (type == "b") text = text == "1" ? "TRUE" : text == "0" ? "FALSE" : text;
            if (text.Length == 0 && formula.Length != 0) text = "=" + formula;
            return new Cell { Value = text };
        }

        private static Dictionary<int, string> ReadSharedStrings(ZipArchiveEntry entry, HashSet<int> needed, CancellationToken token)
        {
            var values = new Dictionary<int, string>();
            if (entry == null || needed.Count == 0) return values;
            using (XmlReader reader = OpenXml(entry, BodyLimit))
            {
                try
                {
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
                                    if (item.NodeType == XmlNodeType.Element && item.LocalName == "t")
                                        AppendValue(item, text, CellLength);
                                }
                            }
                            values.Add(index, text.ToString());
                        }
                        index++;
                    }
                }
                catch (XmlException) { /* Preserve resolved cells when the shared table exceeds its read limit. */ }
            }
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

        internal static XmlReader OpenXml(ZipArchiveEntry entry, int limit)
        {
            Stream input = entry.Open();
            try
            {
                return XmlReader.Create(input, new XmlReaderSettings {
                    DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = limit,
                    CloseInput = true
                });
            }
            catch { input.Dispose(); throw; }
        }

        private static XmlDocument ReadMetadata(ZipArchive archive, string part, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            ZipArchiveEntry entry = archive.GetEntry(part);
            if (entry == null) return null;
            if (entry.Length > MetadataLimit) throw new InvalidDataException("Office 索引超出预览大小限制。");
            using (XmlReader reader = OpenXml(entry, MetadataLimit))
            {
                var document = new XmlDocument { XmlResolver = null };
                document.Load(reader);
                return document;
            }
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

        private static string FindTarget(XmlDocument links, string from, string id, string role)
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
                using (var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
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
            ZipArchiveEntry entry = related == null ? null : archive.GetEntry(related);
            entry = entry ?? archive.GetEntry("docProps/thumbnail.jpeg") ?? archive.GetEntry("docProps/thumbnail.jpg") ??
                archive.GetEntry("docProps/thumbnail.png");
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
