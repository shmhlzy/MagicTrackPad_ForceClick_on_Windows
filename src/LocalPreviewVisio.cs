using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Media.Imaging;
using System.Xml;
using Size = System.Drawing.Size;

namespace TrackpadForceClick
{
    internal static class LocalPreviewVisio
    {
        private const string VisioNamespace = "http://schemas.microsoft.com/office/visio/2012/main";
        private const string WebDrawingNamespace = "http://schemas.microsoft.com/office/visio/2011/1/core";
        private const string PackageRelationshipsNamespace = "http://schemas.openxmlformats.org/package/2006/relationships";
        private const string VisioRelationshipsNamespace = "http://schemas.microsoft.com/visio/2010/relationships/";
        private const int IndexLimit = 1024 * 1024;
        private const int PageLimit = 8 * 1024 * 1024;
        private const int ImageLimit = 8 * 1024 * 1024;
        private const int MasterLimit = 48;
        private const int LabelLimit = 16000;

        internal static bool SupportsLegacy(string extension)
        {
            return string.Equals(extension, ".vst", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(extension, ".vsd", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(extension, ".vss", StringComparison.OrdinalIgnoreCase);
        }

        internal static bool SupportsPackage(string extension)
        {
            switch ((extension ?? string.Empty).ToLowerInvariant())
            {
                case ".vsdx": case ".vsdm": case ".vstx": case ".vstm":
                case ".vssx": case ".vssm": return true;
                default: return false;
            }
        }

        internal static LocalPreviewContent Read(string path, int pageIndex, Size maxPixels, CancellationToken token)
        {
            return PreviewSta.Draw(token, ct => Draw(path, pageIndex, maxPixels, ct));
        }

        private static LocalPreviewContent Draw(string path, int pageIndex, Size maxPixels, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            string extension = Path.GetExtension(path).ToLowerInvariant();
            if (SupportsLegacy(extension)) return VisioTemplatePreview.ReadLegacy(path, maxPixels, token);
            bool stencil = extension == ".vssx" || extension == ".vssm";
            bool template = extension == ".vstx" || extension == ".vstm";
            using (var file = PreviewNetwork.OpenRead(path, FileShare.ReadWrite | FileShare.Delete))
            {
                LocalPreviewContent.ValidateOfficeZip(file, token);
                using (var archive = new ZipArchive(file, ZipArchiveMode.Read))
                {
                    var package = new DrawingPackage(archive, token);
                    string documentPart = package.Target(string.Empty, null, VisioRelationshipsNamespace + "document");
                    if (documentPart == null || LocalPreviewOffice.Part(archive, documentPart) == null)
                        throw new InvalidDataException("找不到 Visio 绘图文档。");
                    string pagesPart = package.Target(documentPart, null, VisioRelationshipsNamespace + "pages");
                    List<Page> pages = package.ReadPages(pagesPart);
                    package.SetMasterIndex(package.Target(documentPart, null, VisioRelationshipsNamespace + "masters"));
                    if (stencil || (template && pages.Count == 0))
                        return package.TemplatePreview(path, pageIndex, maxPixels, stencil);
                    if (pages.Count == 0) throw new InvalidDataException("找不到 Visio 绘图页。");

                    if (template) pages = pages.OrderBy(item => item.Background).ToList();
                    int requested = pageIndex;
                    pageIndex = Math.Max(0, Math.Min(pageIndex, pages.Count - 1));
                    Page page = pages[pageIndex];
                    XmlElement drawing = package.ReadPart(page.Part, PageLimit, "PageContents");
                    if (drawing == null) throw new InvalidDataException("无法读取 Visio 绘图页。");
                    bool blank = Child(Child(drawing, "Shapes"), "Shape") == null && !page.HasBackground;

                    if (template && pageIndex == 0 && Child(Child(drawing, "Shapes"), "Shape") == null)
                    {
                        if (pages.Count == 1) return package.TemplatePreview(path, requested, maxPixels, false);
                        var cover = package.ReadThumbnail();
                        if (cover != null)
                            return VisioTemplatePreview.Cover(path, cover, page.Title, pages.Count);
                    }
                    bool partial;
                    BitmapSource image = LocalPreviewVisioDrawing.Render(drawing, page.Width, page.Height, package.ResolveMaster,
                        package.ReadPicture, maxPixels, token, out partial);
                    string labels = package.ReadLabels(drawing);
                    bool thumbnail = false;
                    if (image == null && !blank && pageIndex == 0)
                    {
                        image = package.ReadThumbnail();
                        thumbnail = image != null;
                    }
                    if (image == null && labels.Length == 0 && !blank)
                        throw new InvalidDataException("此绘图页没有可读取的预览内容。");
                    token.ThrowIfCancellationRequested();
                    return new LocalPreviewContent {
                        Kind = LocalPreviewKind.Visio,
                        Title = Path.GetFileName(path),
                        PageTitle = page.Title ?? string.Format(CultureInfo.CurrentCulture, "第 {0} 页", pageIndex + 1),
                        PageIndex = pageIndex,
                        PageCount = pages.Count,
                        PageImage = image,
                        MotionPageImage = pageIndex == 0 && image != null && !thumbnail ? PeekImagePreviewer.MakeMotionPreview(image) : null,
                        Text = labels,
                        Summary = blank ? "Visio · 空白页" : thumbnail ? "Visio · 内嵌缩略图" : image == null ? "Visio · 页面文字" :
                            partial || page.HasBackground ? "Visio · 部分图形或格式未显示" : null,
                    };
                }
            }
        }

        private sealed class Page
        {
            internal string Part, Title;
            internal double Width, Height;
            internal bool HasBackground, Background;
        }

        private sealed class PartRelationship
        {
            internal string Type, Target;
        }

        private sealed class MasterPart
        {
            internal XmlElement RootShape;
            internal readonly Dictionary<string, XmlElement> Shapes = new Dictionary<string, XmlElement>(StringComparer.Ordinal);
        }

        private sealed class DrawingPackage
        {
            private readonly ZipArchive archive;
            private readonly CancellationToken token;
            private readonly Dictionary<string, Dictionary<string, PartRelationship>> relationships =
                new Dictionary<string, Dictionary<string, PartRelationship>>(StringComparer.Ordinal);
            private readonly Dictionary<string, string> masterParts = new Dictionary<string, string>(StringComparer.Ordinal);
            private readonly List<Page> masterPages = new List<Page>();
            private readonly Dictionary<string, MasterPart> masters = new Dictionary<string, MasterPart>(StringComparer.Ordinal);
            private readonly Dictionary<XmlDocument, string> sourcePart = new Dictionary<XmlDocument, string>();
            private readonly Dictionary<string, BitmapSource> pictures = new Dictionary<string, BitmapSource>(StringComparer.Ordinal);
            private readonly PreviewXmlBudget xmlBudget = new PreviewXmlBudget(24 * 1024 * 1024);
            private readonly PreviewPartBudget imageParts = new PreviewPartBudget(32 * 1024 * 1024);
            private int pictureBudget = 12 * 1024 * 1024;

            internal DrawingPackage(ZipArchive archive, CancellationToken token)
            {
                this.archive = archive;
                this.token = token;
            }

            internal List<Page> ReadPages(string part)
            {
                var output = new List<Page>();
                XmlElement pages = ReadPart(part, IndexLimit, "Pages");
                if (pages == null) return output;
                foreach (XmlElement page in Children(pages, "Page"))
                {
                    token.ThrowIfCancellationRequested();
                    string id = RelId(page);
                    if (string.IsNullOrEmpty(id)) continue;
                    string target = Target(part, id, VisioRelationshipsNamespace + "page");
                    if (target == null || LocalPreviewOffice.Part(archive, target) == null) continue;
                    string title = page.GetAttribute("Name").Trim();
                    if (title.Length == 0) title = page.GetAttribute("NameU").Trim();
                    if (title.Length > 200) title = title.Substring(0, 200);
                    XmlElement sheet = Child(page, "PageSheet");
                    output.Add(new Page {
                        Part = target,
                        Title = title.Length > 0 ? title : null,
                        Width = Dimension(sheet, "PageWidth", 8.5),
                        Height = Dimension(sheet, "PageHeight", 11),
                        HasBackground = page.HasAttribute("BackPage"),
                        Background = page.GetAttribute("Background") == "1"
                    });
                }
                return output;
            }

            internal void SetMasterIndex(string part)
            {
                if (part == null) return;
                try
                {
                    foreach (XmlElement item in Children(ReadPart(part, IndexLimit, "Masters"), "Master"))
                    {
                        token.ThrowIfCancellationRequested();
                        string id = item.GetAttribute("ID"), rel = RelId(item);
                        if (id.Length == 0 || string.IsNullOrEmpty(rel)) continue;
                        string target = Target(part, rel, VisioRelationshipsNamespace + "master");
                        if (target == null || masterParts.ContainsKey(id)) continue;
                        masterParts.Add(id, target);
                        if (item.GetAttribute("Hidden") == "1" || LocalPreviewOffice.Part(archive, target) == null) continue;
                        var sheet = Child(item, "PageSheet");
                        string label = item.GetAttribute("Name");
                        if (label.Length == 0) label = item.GetAttribute("NameU");
                        masterPages.Add(new Page {
                            Part = target, Title = label.Length > 100 ? label.Substring(0, 100) : label,
                            Width = Dimension(sheet, "PageWidth", 4), Height = Dimension(sheet, "PageHeight", 4)
                        });
                    }
                }
                catch (InvalidDataException) { }
                catch (IOException) { }
                catch (XmlException) { }
            }

            internal LocalPreviewContent TemplatePreview(string path, int requested, Size pixels, bool stencil)
            {
                string name = null, description = null;
                try
                {
                    XmlElement core = ReadXml("docProps/core.xml", IndexLimit);
                    if (core != null)
                    {
                        XmlElement title = core.GetElementsByTagName("title", "*").Item(0) as XmlElement;
                        XmlElement details = core.GetElementsByTagName("description", "*").Item(0) as XmlElement;
                        if (title != null) name = title.InnerText.Trim();
                        if (details != null) description = details.InnerText.Trim();
                    }
                }
                catch (InvalidDataException) { }
                catch (XmlException) { }
                if (string.IsNullOrEmpty(name)) name = Path.GetFileNameWithoutExtension(path);
                if (name.Length > 160) name = name.Substring(0, 160);
                if (!stencil || masterPages.Count == 0)
                {
                    var cover = ReadThumbnail();
                    if (cover != null) return VisioTemplatePreview.Cover(path, cover, name, 1);
                }
                if (masterPages.Count == 0)
                {
                    if (description != null && description.Length > 1600) description = description.Substring(0, 1600);
                    return new LocalPreviewContent {
                        Kind = LocalPreviewKind.Visio, Title = Path.GetFileName(path), PageCount = 1, PageTitle = name,
                        Text = string.IsNullOrWhiteSpace(description) ? name : name + Environment.NewLine + description,
                        Summary = vectorUnavailable ? "Visio · 无法绘制内嵌图，已保留模板信息" : "Visio · 空白模板"
                    };
                }

                return VisioTemplatePreview.Gallery(path, requested, pixels, masterPages.Count,
                    index => masterPages[index].Title, delegate(int index, Size limit) {
                        var page = masterPages[index];
                        XmlElement contents = ReadPart(page.Part, PageLimit, "MasterContents");
                        if (contents == null) return null;
                        bool partial;
                        return LocalPreviewVisioDrawing.Render(contents, page.Width, page.Height, ResolveMaster,
                            ReadPicture, limit, token, out partial);
                    }, token);
            }

            internal XmlElement ResolveMaster(XmlElement shape)
            {
                string masterId = shape.GetAttribute("Master"), shapeId = shape.GetAttribute("MasterShape");
                if (masterId.Length == 0 && shapeId.Length > 0)
                {
                    for (XmlElement ancestor = shape.ParentNode as XmlElement; ancestor != null;
                        ancestor = ancestor.ParentNode as XmlElement)
                    {
                        if (ancestor.LocalName != "Shape") continue;
                        masterId = ancestor.GetAttribute("Master");
                        if (masterId.Length > 0) break;
                    }
                }

                string part;
                if (!masterParts.TryGetValue(masterId, out part)) return null;
                MasterPart master;
                if (!masters.TryGetValue(part, out master))
                {
                    if (masters.Count >= MasterLimit) return null;
                    master = ReadMaster(part);
                    masters.Add(part, master);
                }
                if (master == null) return null;
                if (shapeId.Length == 0) return master.RootShape;
                XmlElement result;
                return master.Shapes.TryGetValue(shapeId, out result) ? result : null;
            }

            private MasterPart ReadMaster(string part)
            {
                try
                {
                    XmlElement shapes = Child(ReadPart(part, PageLimit, "MasterContents"), "Shapes");
                    if (shapes == null) return null;
                    var master = new MasterPart();
                    master.RootShape = Child(shapes, "Shape");
                    foreach (XmlElement item in Shapes(shapes))
                    {
                        token.ThrowIfCancellationRequested();
                        string id = item.GetAttribute("ID");
                        if (id.Length > 0 && !master.Shapes.ContainsKey(id)) master.Shapes.Add(id, item);
                    }
                    return master;
                }
                catch (InvalidDataException) { }
                catch (IOException) { }
                catch (XmlException) { }
                return null;
            }

            internal string ReadLabels(XmlElement page)
            {
                var result = new StringBuilder();
                foreach (XmlElement shape in Shapes(Child(page, "Shapes")))
                {
                    token.ThrowIfCancellationRequested();
                    XmlElement text = Child(shape, "Text");
                    if (text == null) text = Child(ResolveMaster(shape), "Text");
                    if (text == null) continue;
                    string value = text.InnerText.Trim();
                    if (value.Length == 0) continue;
                    if (result.Length != 0)
                    {
                        if (LabelLimit - result.Length <= Environment.NewLine.Length) break;
                        result.AppendLine();
                    }
                    result.Append(value, 0, Math.Min(value.Length, LabelLimit - result.Length));
                    if (result.Length >= LabelLimit) break;
                }
                return result.ToString();
            }

            internal BitmapSource ReadPicture(XmlElement foreignData)
            {
                string part, id = RelId(foreignData);
                if (string.IsNullOrEmpty(id) || !sourcePart.TryGetValue(foreignData.OwnerDocument, out part)) return null;
                try
                {
                    string target = Target(part, id, "http://schemas.openxmlformats.org/officeDocument/2006/relationships/image") ??
                        Target(part, id, VisioRelationshipsNamespace + "image");
                    return ReadBitmap(target);
                }
                catch (InvalidDataException) { }
                catch (IOException) { }
                catch (XmlException) { }
                return null;
            }

            private bool vectorUnavailable;

            internal BitmapSource ReadThumbnail()
            {
                string part = Target(string.Empty, null, "http://schemas.openxmlformats.org/package/2006/relationships/metadata/thumbnail");
                // Prefer the declared vector cover over an incidental small bitmap.
                if (part != null && Path.GetExtension(part).Equals(".emf", StringComparison.OrdinalIgnoreCase))
                {
                    vectorUnavailable = true;
                    var entry = LocalPreviewOffice.Part(archive, part);
                    if (entry != null && entry.Length > 0 && entry.Length <= ImageLimit)
                    {
                        try
                        {
                            using (var data = imageParts.ReadBytes(entry, ImageLimit, token))
                            {
                                var result = VisioTemplatePreview.ReadEmf(data.ToArray(), new Size(1280, 1280),token);
                                if (result != null) return result;
                            }
                        }
                        catch (IOException) { }
                        catch (InvalidDataException) { }
                    }
                }
                return ReadBitmap(part) ?? ReadBitmap("docProps/thumbnail.png") ??
                    ReadBitmap("docProps/thumbnail.jpeg") ?? ReadBitmap("docProps/thumbnail.jpg");
            }

            private BitmapSource ReadBitmap(string part)
            {
                if (part == null) return null;
                BitmapSource result;
                if (pictures.TryGetValue(part, out result)) return result;
                ZipArchiveEntry entry = LocalPreviewOffice.Part(archive, part);
                if (entry == null || entry.Length < 1 || entry.Length > ImageLimit || pictures.Count >= 32) return null;
                switch (Path.GetExtension(part).ToLowerInvariant())
                {
                    case ".png": case ".jpg": case ".jpeg": case ".gif": case ".bmp": case ".tif": case ".tiff": break;
                    default: return null;
                }
                try
                {
                    using (var bytes = imageParts.ReadBytes(entry, ImageLimit, token))
                    {
                        if (!PreviewRaster.Embedded(bytes)) return null;
                        var decoder = BitmapDecoder.Create(bytes, BitmapCreateOptions.DelayCreation, BitmapCacheOption.None);
                        if (decoder.Frames.Count == 0) return null;
                        BitmapFrame frame = decoder.Frames[0];
                        int width = frame.PixelWidth, height = frame.PixelHeight;
                        if (width <= 0 || height <= 0 || (long)width * height > 24000000) return null;
                        double scale = Math.Min(1, 1280.0 / Math.Max(width, height));
                        int previewWidth = Math.Max(1, (int)Math.Round(width * scale));
                        int previewHeight = Math.Max(1, (int)Math.Round(height * scale));
                        if (previewWidth * previewHeight * 4 > pictureBudget) return null;

                        bytes.Position = 0;
                        var bitmap = new BitmapImage();
                        bitmap.BeginInit();
                        bitmap.StreamSource = bytes;
                        bitmap.CacheOption = BitmapCacheOption.OnLoad;
                        bitmap.DecodePixelWidth = previewWidth;
                        bitmap.DecodePixelHeight = previewHeight;
                        bitmap.EndInit();
                        bitmap.Freeze();
                        pictureBudget -= previewWidth * previewHeight * 4;
                        result = bitmap;
                    }
                }
                catch (IOException) { }
                catch (InvalidDataException) { }
                catch (FormatException) { }
                catch (NotSupportedException) { }
                catch (ArgumentException) { }
                catch (COMException) { }
                pictures.Add(part, result);
                return result;
            }

            internal XmlElement ReadPart(string part, int limit, string expectedRoot)
            {
                XmlElement root = ReadXml(part, limit);
                if (root == null || root.LocalName != expectedRoot ||
                    (root.NamespaceURI != VisioNamespace && root.NamespaceURI != WebDrawingNamespace)) return null;
                return root;
            }

            private XmlElement ReadXml(string part, int limit)
            {
                if (string.IsNullOrEmpty(part)) return null;
                ZipArchiveEntry entry = LocalPreviewOffice.Part(archive, part);
                if (entry == null) return null;
                XmlDocument document = xmlBudget.Read(entry, limit, token, "Text");
                sourcePart[document] = part;
                return document.DocumentElement;
            }

            internal string Target(string source, string id, string type)
            {
                Dictionary<string, PartRelationship> links;
                if (!relationships.TryGetValue(source, out links))
                {
                    links = new Dictionary<string, PartRelationship>(StringComparer.Ordinal);
                    XmlElement root = ReadXml(LocalPreviewOffice.RelationshipsPath(source), IndexLimit);
                    if (root != null && root.LocalName == "Relationships" && root.NamespaceURI == PackageRelationshipsNamespace)
                    {
                        foreach (XmlElement element in Children(root, "Relationship"))
                        {
                            token.ThrowIfCancellationRequested();
                            if (string.Equals(element.GetAttribute("TargetMode"), "External", StringComparison.OrdinalIgnoreCase)) continue;
                            string identity = element.GetAttribute("Id");
                            if (identity.Length == 0 || links.ContainsKey(identity)) continue;
                            string target = LocalPreviewOffice.ResolvePart(source, element.GetAttribute("Target"));
                            if (target != null) links.Add(identity, new PartRelationship {
                                Type = element.GetAttribute("Type"), Target = target
                            });
                        }
                    }
                    relationships.Add(source, links);
                }
                if (id != null)
                {
                    PartRelationship link;
                    return links.TryGetValue(id, out link) && link.Type == type ? link.Target : null;
                }
                foreach (PartRelationship link in links.Values)
                    if (link.Type == type) return link.Target;
                return null;
            }
        }

        private static string RelId(XmlElement element)
        {
            XmlElement link = Child(element, "Rel");
            return LocalPreviewOffice.GetRelationshipId(link ?? element);
        }

        private static double Dimension(XmlElement sheet, string name, double fallback)
        {
            foreach (XmlElement cell in Children(sheet, "Cell"))
            {
                double value;
                if (cell.GetAttribute("N") == name && double.TryParse(cell.GetAttribute("V"),
                    NumberStyles.Float, CultureInfo.InvariantCulture, out value) && value > 0 && value <= 10000)
                    return value;
            }
            return fallback;
        }

        private static IEnumerable<XmlElement> Shapes(XmlElement scope)
        {
            foreach (XmlElement child in Children(scope, "Shape"))
            {
                yield return child;
                foreach (XmlElement nested in Shapes(Child(child, "Shapes"))) yield return nested;
            }
        }

        private static XmlElement Child(XmlElement parent, string name)
        {
            foreach (XmlElement child in Children(parent, name)) return child;
            return null;
        }

        private static IEnumerable<XmlElement> Children(XmlElement parent, string name)
        {
            if (parent == null) yield break;
            for (XmlNode node = parent.FirstChild; node != null; node = node.NextSibling)
            {
                XmlElement item = node as XmlElement;
                if (item != null && item.LocalName == name && item.NamespaceURI == parent.NamespaceURI) yield return item;
            }
        }
    }
}
