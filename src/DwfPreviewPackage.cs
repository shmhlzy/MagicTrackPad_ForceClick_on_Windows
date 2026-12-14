using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Threading;
using System.Windows.Media.Imaging;
using System.Xml;
using PixelSize = System.Drawing.Size;

namespace TrackpadForceClick
{
    internal static class DwfPreviewPackage
    {
        private const int ManifestLimit = 2 * 1024 * 1024, SheetLimit = 512;

        internal static LocalPreviewContent Read(Stream file, string title, int requested, PixelSize limit, CancellationToken token)
        {
            long fileLength = file.Length;
            string header;
            using (var reader = new BinaryReader(file, Encoding.ASCII, true))
                header = Encoding.ASCII.GetString(reader.ReadBytes(14));
            bool dwf = header.StartsWith("(DWF V", StringComparison.Ordinal);
            bool prefixed = dwf && header.Length >= 14 && header[11] == ')' && header.Substring(12, 2) == "PK";
            if (dwf && !prefixed)
                return LocalPreviewCad.Details(title, fileLength, LocalPreviewIssue.DwfNoPreview);
            if (!prefixed && !header.StartsWith("PK", StringComparison.Ordinal))
                throw new InvalidDataException("无法识别 DWF 文件头");

            file.Position = 0;
            Stream zipStream = file;
            // Some publishers make the ZIP offsets relative to the DWF header.
            // The usual DWF 6 file stores offsets relative to the whole file.
            try { LocalPreviewContent.ValidateOfficeZip(zipStream, token); }
            catch (InvalidDataException)
            {
                if (!prefixed) throw;
                zipStream = new ZipView(file, 12);
                LocalPreviewContent.ValidateOfficeZip(zipStream, token);
            }

            using (var zip = new ZipArchive(zipStream, ZipArchiveMode.Read, true))
            {
                var entries = new Dictionary<string, ZipArchiveEntry>(StringComparer.OrdinalIgnoreCase);
                foreach (var entry in zip.Entries)
                {
                    string name = ArchivePath(entry.FullName);
                    if (name == null) continue;
                    if (entries.ContainsKey(name)) entries[name] = null;
                    else entries.Add(name, entry);
                }

                var budget = new PreviewXmlBudget(8 * 1024 * 1024);
                XmlDocument manifest = ReadXml(Find(entries, "manifest.xml"), budget, token);
                var sheets = manifest == null ? new XmlElement[0] :
                    manifest.SelectNodes("//*[local-name()='Section']").Cast<XmlElement>()
                        .Where(section => !Attribute(section, "type").EndsWith("Global", StringComparison.OrdinalIgnoreCase))
                        .ToArray();
                int pageCount = Math.Max(1, Math.Min(sheets.Length, SheetLimit));
                int page = Math.Max(0, Math.Min(requested, pageCount - 1));
                string sheetTitle = null;
                string footer = CadPreviewSheet.Format(sheets.Length);
                ZipArchiveEntry[] images;
                if (sheets.Length != 0)
                {
                    XmlElement section = sheets[page];
                    string name = Attribute(section, "name");
                    sheetTitle = Attribute(section, "title");
                    images = FindResources(section, entries, name);
                    ZipArchiveEntry descriptor = section.SelectNodes(".//*[local-name()='Resource']")
                        .Cast<XmlElement>().Where(resource => Attribute(resource, "role") == "descriptor")
                        .Select(resource => Find(entries, Attribute(resource, "href"), name)).FirstOrDefault(entry => entry != null);
                    if (descriptor == null && name.Length != 0) descriptor = Find(entries, name + "/descriptor.xml");
                    XmlDocument document = null;
                    try { document = ReadXml(descriptor, budget, token); }
                    catch (XmlException) { }
                    catch (InvalidDataException) { }
                    if (document != null)
                    {
                        if (images.Length == 0) images = FindResources(document.DocumentElement, entries, name);
                        var paper = document.SelectSingleNode("//*[local-name()='Paper']") as XmlElement;
                        if (paper != null)
                            footer = PaperFooter(paper, sheets.Length);
                    }
                }
                else
                {
                    // DWFx is an XPS package and can advertise an OPC thumbnail.
                    images = manifest == null ? new ZipArchiveEntry[0] : FindResources(manifest.DocumentElement, entries, null);
                    var relationships = ReadXml(Find(entries, "_rels/.rels"), budget, token);
                    var image = relationships == null ? null : relationships.DocumentElement.ChildNodes.OfType<XmlElement>()
                        .Where(relation => Attribute(relation, "type").EndsWith("/metadata/thumbnail", StringComparison.OrdinalIgnoreCase) &&
                            !String.Equals(Attribute(relation, "targetmode"), "External", StringComparison.OrdinalIgnoreCase))
                        .Select(relation => Find(entries, Attribute(relation, "target"))).FirstOrDefault(entry => entry != null);
                    if (images.Length == 0 && image != null) images = new[] { image };
                    footer = XpsFooter(relationships, entries, budget, token);
                }

                if (images.Length == 0)
                {
                    var empty = pageCount == 1 ? LocalPreviewCad.Details(title, fileLength, LocalPreviewIssue.DwfNoPreview) :
                        new LocalPreviewContent { Kind = LocalPreviewKind.Cad, Title = title, Text = "无内嵌预览图",
                            Issue = LocalPreviewIssue.DwfNoPreview, PageIndex = page, PageCount = pageCount, PageTitle = sheetTitle };
                    empty.CadFooter = footer;
                    return empty;
                }
                var imageBudget = new PreviewPartBudget(LocalPreviewCad.ImageByteLimit);
                foreach (var entry in images)
                {
                    token.ThrowIfCancellationRequested();
                    if (entry.Length <= 0 || entry.Length > LocalPreviewCad.ImageByteLimit) continue;
                    try
                    {
                        using (var bytes = imageBudget.ReadBytes(entry, LocalPreviewCad.ImageByteLimit, token))
                        {
                            BitmapSource bitmap = LocalPreviewCad.DecodeBitmap(bytes.ToArray(), limit);
                            if (bitmap != null)
                            {
                                var content = LocalPreviewCad.Page(title, bitmap, "内嵌预览图", page, pageCount, sheetTitle);
                                content.CadFooter = footer;
                                return content;
                            }
                        }
                    }
                    catch (InvalidDataException) { }
                }
                throw new InvalidDataException("无法读取 DWF 内嵌预览图");
            }
        }

        private static string PaperFooter(XmlElement paper, int count)
        {
            double width, height;
            string unit = Attribute(paper, "units").ToLowerInvariant();
            double millimeters = unit == "in" || unit == "inch" || unit == "inches" ? 25.4 :
                unit == "mm" || unit == "millimeter" || unit == "millimeters" ? 1 : 0;
            if (millimeters == 0 || !double.TryParse(Attribute(paper, "width"), NumberStyles.Float,
                CultureInfo.InvariantCulture, out width) || !double.TryParse(Attribute(paper, "height"),
                NumberStyles.Float, CultureInfo.InvariantCulture, out height))
                return CadPreviewSheet.Format(count);
            return CadPreviewSheet.Format(count, width * millimeters, height * millimeters);
        }

        private static string XpsFooter(XmlDocument relationships, IDictionary<string, ZipArchiveEntry> entries,
            PreviewXmlBudget budget, CancellationToken token)
        {
            if (relationships == null) return null;
            var sequencePart = relationships.DocumentElement.ChildNodes.OfType<XmlElement>()
                .Where(relation => Attribute(relation, "type").EndsWith("/fixedrepresentation", StringComparison.OrdinalIgnoreCase) &&
                    !String.Equals(Attribute(relation, "targetmode"), "External", StringComparison.OrdinalIgnoreCase))
                .Select(relation => Find(entries, Attribute(relation, "target"))).FirstOrDefault(entry => entry != null);
            if (sequencePart == null) return null;
            try
            {
                var sequence = ReadXml(sequencePart, budget, token);
                int count = 0;
                double width = 0, height = 0;
                foreach (var reference in sequence.DocumentElement.ChildNodes.OfType<XmlElement>().Where(item => item.LocalName == "DocumentReference"))
                {
                    var documentPart = Find(entries, Attribute(reference, "Source"), ParentFolder(sequencePart));
                    var document = ReadXml(documentPart, budget, token);
                    if (document == null) return null;
                    foreach (var page in document.DocumentElement.ChildNodes.OfType<XmlElement>().Where(item => item.LocalName == "PageContent"))
                    {
                        if (++count != 1) continue;
                        if (!TryXpsSize(page, out width, out height))
                        {
                            var pagePart = Find(entries, Attribute(page, "Source"), ParentFolder(documentPart));
                            if (pagePart == null) continue;
                            using (var input = PreviewXmlBudget.OpenReader(pagePart.Open(), ManifestLimit))
                            {
                                if (input.MoveToContent() == XmlNodeType.Element && input.LocalName == "FixedPage")
                                    ParseXpsSize(input.GetAttribute("Width"), input.GetAttribute("Height"), out width, out height);
                            }
                        }
                    }
                }
                return CadPreviewSheet.Format(count, width * 25.4 / 96, height * 25.4 / 96);
            }
            catch (XmlException) { return null; }
            catch (InvalidDataException) { return null; }
        }

        private static string ParentFolder(ZipArchiveEntry entry)
        {
            string name = entry.FullName.Replace('\\', '/');
            int slash = name.LastIndexOf('/');
            return slash < 0 ? null : name.Substring(0, slash);
        }

        private static bool TryXpsSize(XmlElement page, out double width, out double height)
        {
            return ParseXpsSize(Attribute(page, "Width"), Attribute(page, "Height"), out width, out height);
        }

        private static bool ParseXpsSize(string x, string y, out double width, out double height)
        {
            bool validX = double.TryParse(x, NumberStyles.Float, CultureInfo.InvariantCulture, out width);
            bool validY = double.TryParse(y, NumberStyles.Float, CultureInfo.InvariantCulture, out height);
            return validX && validY && width > 0 && height > 0;
        }

        private static XmlDocument ReadXml(ZipArchiveEntry entry, PreviewXmlBudget budget, CancellationToken token)
        {
            return entry == null ? null : budget.Read(entry, ManifestLimit, token);
        }

        private static ZipArchiveEntry[] FindResources(XmlElement element, IDictionary<string, ZipArchiveEntry> entries, string folder)
        {
            return element.SelectNodes(".//*[local-name()='Resource' or local-name()='ImageResource']").Cast<XmlElement>()
                .Select(resource => new { Role = Attribute(resource, "role"), Href = Attribute(resource, "href") })
                .Where(resource => String.Equals(resource.Role, "preview", StringComparison.OrdinalIgnoreCase) ||
                    String.Equals(resource.Role, "thumbnail", StringComparison.OrdinalIgnoreCase))
                .OrderBy(resource => String.Equals(resource.Role, "preview", StringComparison.OrdinalIgnoreCase) ? 0 : 1)
                .Select(resource => Find(entries, resource.Href, folder)).Where(entry => entry != null).Distinct().ToArray();
        }

        private static string Attribute(XmlElement element, string name)
        {
            foreach (XmlAttribute attribute in element.Attributes)
                if (String.Equals(attribute.LocalName, name, StringComparison.OrdinalIgnoreCase)) return attribute.Value;
            return string.Empty;
        }

        private static ZipArchiveEntry Find(IDictionary<string, ZipArchiveEntry> entries, string path, string folder = null)
        {
            if (string.IsNullOrEmpty(path)) return null;
            string name = ArchivePath(path, true);
            ZipArchiveEntry entry;
            if (name != null && entries.TryGetValue(name, out entry) && entry != null) return entry;
            if (!string.IsNullOrEmpty(folder) && !path.StartsWith("/", StringComparison.Ordinal))
            {
                name = ArchivePath(folder + "/" + path, true);
                if (name != null && entries.TryGetValue(name, out entry) && entry != null) return entry;
            }
            if (path.IndexOf('%') >= 0)
            {
                string decoded = Uri.UnescapeDataString(path);
                if (!string.IsNullOrEmpty(folder) && !decoded.StartsWith("/", StringComparison.Ordinal) && !decoded.StartsWith("\\", StringComparison.Ordinal))
                {
                    name = ArchivePath(folder + "/" + decoded, true);
                    if (name != null && entries.TryGetValue(name, out entry)) return entry;
                }
                name = ArchivePath(decoded, true);
                if (name != null && entries.TryGetValue(name, out entry)) return entry;
            }
            return null;
        }

        private static string ArchivePath(string value, bool reference = false)
        {
            if (string.IsNullOrEmpty(value) || value.Length > 1024 || value.IndexOf(':') >= 0) return null;
            string path = value.Replace('\\', '/');
            if (path.StartsWith("//", StringComparison.Ordinal)) return null;
            path = path.TrimStart('/');
            var segments = new List<string>();
            foreach (string part in path.Split('/'))
            {
                if (part.Length == 0) return null;
                if (part == "." || part == "..")
                {
                    if (!reference) return null;
                    if (part == ".") continue;
                    if (segments.Count == 0) return null;
                    segments.RemoveAt(segments.Count - 1);
                }
                else segments.Add(part);
            }
            return string.Join("/", segments);
        }

        private sealed class ZipView : Stream
        {
            private readonly Stream file;
            private readonly long origin;

            internal ZipView(Stream file, long origin)
            {
                this.file = file;
                this.origin = origin;
                file.Position = origin;
            }

            public override bool CanRead { get { return true; } }
            public override bool CanSeek { get { return true; } }
            public override bool CanWrite { get { return false; } }
            public override long Length { get { return file.Length - origin; } }
            public override long Position
            {
                get { return file.Position - origin; }
                set
                {
                    if (value < 0 || value > Length) throw new IOException("ZIP 读取位置超出文件范围");
                    file.Position = origin + value;
                }
            }
            public override int Read(byte[] buffer, int offset, int count) { return file.Read(buffer, offset, count); }
            public override long Seek(long offset, SeekOrigin start)
            {
                Position = (start == SeekOrigin.Begin ? 0 : start == SeekOrigin.Current ? Position : Length) + offset;
                return Position;
            }
            public override void Flush() { }
            public override void SetLength(long value) { throw new NotSupportedException(); }
            public override void Write(byte[] buffer, int offset, int count) { throw new NotSupportedException(); }
        }
    }
}
