using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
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
        private static readonly SemaphoreSlim Renderer = new SemaphoreSlim(1, 1);

        internal static LocalPreviewContent Render(ZipArchive archive, string part, LocalPreviewContent fallback, PixelSize pixels,
            Action<LocalPreviewContent> firstPage, CancellationToken token)
        {
            ZipArchiveEntry entry = archive.GetEntry(part);
            if (entry == null) return fallback;
            Renderer.Wait(token);
            try
            {
                LocalPreviewContent output = fallback;
                OperationCanceledException stopped = null;
                var layoutThread = new Thread(delegate() {
                    LocalPreviewContent preliminary = null;
                    try
                    {
                        XmlDocument links = LocalPreviewOffice.ReadOptionalMetadata(archive, LocalPreviewOffice.RelationshipsPath(part), token);
                        string stylesPath = LocalPreviewOffice.FindTarget(links, part, null, "styles") ?? "word/styles.xml";
                        XmlDocument styles = LocalPreviewOffice.ReadOptionalMetadata(archive, stylesPath, token);
                        var theme = LocalPreviewOffice.ReadTheme(archive, part, links, token);
                        if (firstPage != null)
                        {
                            try
                            {
                                var quick = ReadDocument(entry, false, token);
                                var quickLayout = new WordPreviewLayout(archive, part, links, styles, theme, false, token);
                                BitmapSource image = quickLayout.Draw(quick, pixels);
                                if (image != null)
                                {
                                    preliminary = WithPage(fallback, image, WordPreviewState.Preliminary);
                                    token.ThrowIfCancellationRequested();
                                    firstPage(preliminary);
                                }
                            }
                            catch (OperationCanceledException) { throw; }
                            catch (Exception ex) { Debug.WriteLine(ex); }
                        }
                        token.ThrowIfCancellationRequested();
                        var document = ReadDocument(entry, true, token);
                        var layout = new WordPreviewLayout(archive, part, links, styles, theme, true, token);
                        BitmapSource page = layout.Draw(document, pixels);
                        if (page != null)
                            output = WithPage(fallback, page, document.Partial || layout.Partial
                                ? WordPreviewState.Partial : WordPreviewState.Paginated);
                    }
                    catch (OperationCanceledException ex) { stopped = ex; }
                    catch (Exception ex) { Debug.WriteLine(ex); }
                    finally { Dispatcher.CurrentDispatcher.InvokeShutdown(); }
                    if (output == fallback && preliminary != null)
                        output = WithPage(fallback, preliminary.PageImage, WordPreviewState.Partial);
                }) { IsBackground = true, Name = "TrackpadForceClick.WordPage" };
                layoutThread.SetApartmentState(ApartmentState.STA);
                layoutThread.Start();
                layoutThread.Join();
                if (stopped != null) ExceptionDispatchInfo.Capture(stopped).Throw();
                token.ThrowIfCancellationRequested();
                return output;
            }
            finally { Renderer.Release(); }
        }

        private static LocalPreviewContent WithPage(LocalPreviewContent original, BitmapSource image, WordPreviewState state)
        {
            string summary = state == WordPreviewState.Preliminary ? "Word · 正在完善首页排版…" :
                state == WordPreviewState.Partial ? "Word · 首页排版（部分元素简化）" : "Word · 首页排版";
            return new LocalPreviewContent {
                Kind = original.Kind, Title = original.Title, Text = original.Text, OfferPeek = original.OfferPeek,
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
                LocalPreviewOffice.ReadPrefix(entry, token, reader => {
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
