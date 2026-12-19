using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Text;
using System.Threading;
using System.Windows.Media.Imaging;
using System.Xml;
using PixelSize = System.Drawing.Size;

namespace TrackpadForceClick
{
    internal static class LocalPreviewPowerPoint
    {
        private const int TextLimit = 18000;
        private const int HiddenSlideLimit = 32;

        internal static LocalPreviewContent Read(string path, PixelSize limit, Action<LocalPreviewContent> firstPage,
            CancellationToken token)
        {
            using (var file = PreviewNetwork.OpenRead(path, FileShare.ReadWrite | FileShare.Delete))
            {
                LocalPreviewContent.ValidateOfficeZip(file, token);
                using (var archive = new ZipArchive(file, ZipArchiveMode.Read))
                {
                    var package = new PowerPointPackage(archive, token);
                    using (package.Fonts)
                    {
                        string main = package.Target(string.Empty, "officeDocument") ?? "ppt/presentation.xml";
                        XmlElement presentation = package.Read(main);
                        package.Fonts.Embedded = new OfficeEmbeddedFonts(archive,main,package.RelationshipDocument(main),presentation,token);
                        string slide = FindFirstSlide(package, main, presentation);
                        XmlElement view = package.Read(slide);
                        string title = Path.GetFileName(path);
                        bool template = LocalPreviewOffice.IsTemplate(Path.GetExtension(path));
                        bool layoutOnly = view == null && template && presentation != null;
                        BitmapSource thumb = LocalPreviewOffice.ReadThumbnail(archive, package.RelationshipDocument(string.Empty), token);
                        if (layoutOnly)
                        {
                            string master = package.Target(main, "slideMaster");
                            slide = package.Target(master, "slideLayout") ?? master;
                            view = package.Read(slide, optional: true);
                            if (view == null && thumb != null)
                                return MakeContent(title, string.Empty, string.Empty, thumb, PowerPointPreviewState.Fallback, "PowerPoint · 模板缩略图");
                        }
                        if (view == null) throw new InvalidDataException("无法读取首张幻灯片。");
                        string text = ReadText(view, token);
                        string notes = ReadNotes(package, slide);
                        if (firstPage != null && (thumb != null || notes.Length != 0 || text.Length != 0))
                            firstPage(MakeContent(title, text, notes, thumb, PowerPointPreviewState.Loading, "正在渲染首页…"));

                        XmlElement size = PowerPointPackage.Child(presentation, "sldSz");
                        double width = PowerPointDrawing.Dips(size, "cx", 1280);
                        double height = PowerPointDrawing.Dips(size, "cy", 720);
                        bool partial;
                        BitmapSource rendered = PowerPointDrawing.Render(package, slide, view, width, height, limit, out partial);
                        token.ThrowIfCancellationRequested();
                        if (template && thumb != null && (rendered == null || LocalPreviewOffice.IsBlankPage(rendered, token)))
                            return MakeContent(title, text, notes, thumb, PowerPointPreviewState.Fallback, "PowerPoint · 模板内嵌预览");
                        if (rendered != null)
                        {
                            var content = MakeContent(title, text, notes, rendered,
                                partial ? PowerPointPreviewState.Partial : PowerPointPreviewState.Rendered,
                                package.Fonts.Summary(partial ? "PowerPoint · 部分首页元素或格式未显示" : layoutOnly ? "PowerPoint · 模板版式" : package.Fonts.HasWarnings ? "PowerPoint" : null));
                            content.NeedsDesktopFont = package.Fonts.Embedded.NeedsDesktop;
                            return content;
                        }
                        return MakeContent(title, text, notes, thumb, PowerPointPreviewState.Fallback,
                            thumb != null ? "PowerPoint · 首页缩略图" : "PowerPoint · 首页文字");
                    }
                }
            }
        }

        private static LocalPreviewContent MakeContent(string title, string text, string notes, BitmapSource page,
            PowerPointPreviewState state, string summary)
        {
            return new LocalPreviewContent {
                Kind = LocalPreviewKind.Office, Title = title, PowerPoint = state,
                Text = text, SpeakerNotes = notes, PageImage = page, Summary = summary
            };
        }

        private static string FindFirstSlide(PowerPointPackage package, string main, XmlElement presentation)
        {
            string first = null;
            int hidden = 0;
            foreach (var item in PowerPointPackage.Children(PowerPointPackage.Child(presentation, "sldIdLst"), "sldId"))
            {
                package.Token.ThrowIfCancellationRequested();
                string id = LocalPreviewOffice.GetRelationshipId(item);
                if (string.IsNullOrEmpty(id)) continue;
                string path = package.Target(main, "slide", id);
                if (path == null) continue;
                XmlElement page = package.Read(path);
                if (page == null) continue;
                if (first == null) first = path;
                string visible = page.GetAttribute("show");
                if (visible != "0" && visible != "false") return path;
                if (++hidden >= HiddenSlideLimit) break;
            }
            return first ?? "ppt/slides/slide1.xml";
        }

        private static string ReadNotes(PowerPointPackage package, string slide)
        {
            string path = package.Target(slide, "notesSlide");
            XmlElement page = package.Read(path, optional: true);
            XmlElement tree = PowerPointPackage.ShapeTree(page);
            var text = new StringBuilder();
            foreach (var shape in PowerPointPackage.Children(tree, "sp"))
            {
                package.Token.ThrowIfCancellationRequested();
                XmlElement placeholder = PowerPointPackage.Descendant(PowerPointPackage.Child(shape, "nvSpPr"), "ph");
                if (placeholder == null || placeholder.GetAttribute("type") != "body") continue;
                string body = ReadText(PowerPointPackage.Child(shape, "txBody"), package.Token);
                if (body.Length == 0) continue;
                if (text.Length != 0) text.AppendLine();
                text.Append(body, 0, Math.Min(body.Length, Math.Max(0, TextLimit - text.Length)));
                if (text.Length >= TextLimit) break;
            }
            return text.ToString().Trim();
        }

        private static string ReadText(XmlElement root, CancellationToken token)
        {
            if (root == null) return string.Empty;
            var output = new StringBuilder();
            foreach (XmlElement paragraph in root.GetElementsByTagName("p", "*"))
            {
                token.ThrowIfCancellationRequested();
                if (paragraph.NamespaceURI.IndexOf("/drawingml/", StringComparison.Ordinal) < 0) continue;
                if (output.Length != 0) output.AppendLine();
                foreach (XmlNode node in paragraph.ChildNodes)
                {
                    var run = node as XmlElement;
                    if (run == null) continue;
                    if (run.LocalName == "br") output.AppendLine();
                    XmlElement text = PowerPointPackage.Child(run, "t");
                    if (text != null) output.Append(text.InnerText, 0, Math.Min(text.InnerText.Length, Math.Max(0, TextLimit - output.Length)));
                    if (output.Length >= TextLimit) return output.ToString().TrimEnd();
                }
            }
            return output.ToString().Trim();
        }
    }

    internal sealed class PowerPointPackage
    {
        private const int XmlLimit = 4 * 1024 * 1024;
        private readonly ZipArchive archive;
        private readonly Dictionary<string, XmlElement> parts = new Dictionary<string, XmlElement>(StringComparer.Ordinal);
        private readonly PreviewXmlBudget xmlBudget = new PreviewXmlBudget(16 * 1024 * 1024);
        internal readonly CancellationToken Token;

        internal readonly OfficeFonts Fonts = new OfficeFonts();

        internal PowerPointPackage(ZipArchive archive, CancellationToken token) { this.archive = archive; Token = token; }

        internal ZipArchiveEntry Entry(string part)
        {
            return part == null ? null : LocalPreviewOffice.Part(archive, part);
        }

        internal XmlElement Read(string part, bool optional = false)
        {
            Token.ThrowIfCancellationRequested();
            if (part == null) return null;
            XmlElement root;
            if (parts.TryGetValue(part, out root)) return root;
            ZipArchiveEntry entry = Entry(part);
            if (entry == null) return null;
            try
            {
                root = xmlBudget.Read(entry, XmlLimit, Token).DocumentElement;
                parts[part] = root;
                return root;
            }
            catch (InvalidDataException) { if (!optional) throw; }
            catch (IOException) { if (!optional) throw; }
            catch (XmlException) { if (!optional) throw; }
            parts[part] = null;
            return null;
        }

        internal XmlDocument RelationshipDocument(string part)
        {
            XmlElement root = Read(LocalPreviewOffice.RelationshipsPath(part), optional: true);
            return root == null ? null : root.OwnerDocument;
        }

        internal string Target(string parent, string role, string id = null)
        {
            if (parent == null) return null;
            var links = Read(LocalPreviewOffice.RelationshipsPath(parent), optional: true);
            foreach (XmlElement item in Children(links, "Relationship"))
            {
                if ((id != null && !string.Equals(item.GetAttribute("Id"), id, StringComparison.Ordinal)) ||
                    !item.GetAttribute("Type").EndsWith("/" + role, StringComparison.Ordinal) ||
                    string.Equals(item.GetAttribute("TargetMode"), "External", StringComparison.OrdinalIgnoreCase))
                    continue;
                return LocalPreviewOffice.ResolvePart(parent, item.GetAttribute("Target"));
            }
            return null;
        }

        internal static XmlElement Child(XmlElement container, string name)
        {
            if (container == null) return null;
            foreach (XmlNode node in container.ChildNodes)
                if (node.LocalName == name && node is XmlElement) return (XmlElement)node;
            return null;
        }

        internal static IEnumerable<XmlElement> Children(XmlElement container, string name = null)
        {
            if (container == null) yield break;
            foreach (XmlNode node in container.ChildNodes)
                if (node is XmlElement && (name == null || node.LocalName == name)) yield return (XmlElement)node;
        }

        internal static XmlElement Descendant(XmlElement container, string name)
        {
            return container == null ? null : container.GetElementsByTagName(name, "*").Item(0) as XmlElement;
        }

        internal static XmlElement ShapeTree(XmlElement root) { return Child(Child(root, "cSld"), "spTree"); }

        internal static string Value(XmlElement node, string attribute)
        {
            return node == null ? string.Empty : node.GetAttribute(attribute);
        }
    }
}
