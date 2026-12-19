using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Threading;
using System.Windows.Media.Imaging;
using System.Xml;
using PixelSize = System.Drawing.Size;
using Xml = TrackpadForceClick.OfficePreviewXml;

namespace TrackpadForceClick
{
    internal sealed class WordPreviewDocument
    {
        internal readonly List<XmlElement> Blocks = new List<XmlElement>();
        internal XmlElement Section;
        internal bool Partial;
    }

    internal static class LocalPreviewWord
    {
        internal static LocalPreviewContent Render(ZipArchive archive, string part, LocalPreviewContent fallback, PixelSize pixels,
            Action<LocalPreviewContent> firstPage, CancellationToken token)
        {
            ZipArchiveEntry entry = LocalPreviewOffice.Part(archive, part);
            if (entry == null) return fallback;
            // The caller owns both the archive and the STA rendering budget.
            LocalPreviewContent output = fallback;
            LocalPreviewContent preliminary = null;
            try
            {
                XmlDocument links = LocalPreviewOffice.ReadOptionalMetadata(archive, LocalPreviewOffice.RelationshipsPath(part), token);
                string stylesPath = LocalPreviewOffice.FindTarget(links, part, null, "styles") ?? "word/styles.xml";
                XmlDocument styles = LocalPreviewOffice.ReadOptionalMetadata(archive, stylesPath, token);
                var theme = LocalPreviewOffice.ReadTheme(archive, part, links, token);
                using (var fonts = new OfficeFonts())
                {
                    fonts.Embedded = new OfficeEmbeddedFonts(archive,part,links,null,token);
                    if (firstPage != null)
                    {
                        try
                        {
                            var quick = ReadDocument(entry, false, token);
                            var quickLayout = new WordPreviewLayout(archive, part, links, styles, theme, false, token, fonts);
                            BitmapSource image = quickLayout.Draw(quick, pixels);
                            if (image != null)
                            {
                                preliminary = WithPage(fallback, image, WordPreviewState.Preliminary);
                                token.ThrowIfCancellationRequested();
                                preliminary.Summary = fonts.Summary(preliminary.Summary);
                                firstPage(preliminary);
                            }
                        }
                        catch (OperationCanceledException) { throw; }
                        catch (Exception ex) { Debug.WriteLine(ex); }
                    }
                    token.ThrowIfCancellationRequested();
                    var document = ReadDocument(entry, true, token);
                    var layout = new WordPreviewLayout(archive, part, links, styles, theme, true, token, fonts);
                    BitmapSource page = layout.Draw(document, pixels);
                    if (page != null)
                        output = WithPage(fallback, page, document.Partial || layout.Partial
                            ? WordPreviewState.Partial : WordPreviewState.Paginated);
                    if (output != fallback) output.Summary = fonts.Summary(output.Summary);
                    output.NeedsDesktopFont = fonts.Embedded.NeedsDesktop;
                }
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex) { Debug.WriteLine(ex); }
            if (output == fallback && preliminary != null)
                output = WithPage(fallback, preliminary.PageImage, WordPreviewState.Partial);
            return output;
        }

        internal static LocalPreviewContent TimeoutPage(LocalPreviewContent page)
        {
            var result = WithPage(page, page.PageImage, WordPreviewState.Partial);
            result.Summary = "Word · 详细排版超时，保留首页预览";
            return result;
        }

        private static LocalPreviewContent WithPage(LocalPreviewContent original, BitmapSource image, WordPreviewState state)
        {
            string summary = state == WordPreviewState.Preliminary ? "Word · 正在完善首页排版…" :
                state == WordPreviewState.Partial ? "Word · 首页排版（部分元素简化）" : "Word · 首页排版";
            return new LocalPreviewContent {
                Kind = original.Kind, Title = original.Title, Text = original.Text,
                Word = state, PageImage = image, Summary = summary
            };
        }

        private static WordPreviewDocument ReadDocument(ZipArchiveEntry entry, bool detailed, CancellationToken token)
        {
            int bytes = detailed ? 8 * 1024 * 1024 : 512 * 1024;
            int blockLimit = detailed ? 96 : 28;
            var budget = new PreviewXmlBudget(bytes, detailed ? 42000 : 12000);
            var result = new WordPreviewDocument();
            bool inspectSection = detailed && entry.Length <= 1024 * 1024;
            try
            {
                result.Partial = LocalPreviewOffice.ReadPrefix(entry, token, reader => {
                    int bodyDepth = -1;
                    while (reader.Read())
                    {
                        token.ThrowIfCancellationRequested();
                        if (reader.NodeType != XmlNodeType.Element ||
                            reader.NamespaceURI.IndexOf("/wordprocessingml/", StringComparison.Ordinal) < 0) continue;
                        if (reader.LocalName == "body") { bodyDepth = reader.Depth; continue; }
                        if (bodyDepth < 0 || reader.Depth != bodyDepth + 1) continue;

                        string name = reader.LocalName;
                        if (name == "sectPr")
                        {
                            if (result.Section == null) result.Section = budget.ReadElement(reader, token);
                            break;
                        }
                        if (name != "p" && name != "tbl" && name != "sdt" && name != "customXml" && name != "altChunk") continue;
                        if (result.Blocks.Count >= blockLimit)
                        {
                            if (!inspectSection) break;
                            continue;
                        }
                        var block = budget.ReadElement(reader, token);
                        if (block == null) continue;
                        result.Blocks.Add(block);
                        if (result.Section == null) result.Section = Xml.Child(Xml.Child(block, "pPr"), "sectPr");
                    }
                }, bytes);
            }
            catch (InvalidDataException) { result.Partial = true; }
            catch (XmlException) { result.Partial = true; }
            return result;
        }
    }
}
