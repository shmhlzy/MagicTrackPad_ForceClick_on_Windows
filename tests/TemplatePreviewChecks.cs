using System;
using System.Drawing;
using System.IO;
using System.IO.Compression;
using System.Threading;
using System.Windows.Controls;
using Image = System.Windows.Controls.Image;

namespace TrackpadForceClick
{
    internal static partial class LocalPreviewChecks
    {
        internal static int RunTemplates()
        {
            using (var files = new Fixtures())
            {
                foreach (string ext in new[] { ".dotx", ".dotm" })
                {
                    var word = ReadTemplateCopy(files.Word, ext);
                    Check(word.Kind == LocalPreviewKind.Office && word.Text.Contains(WordMarker) && word.PageImage != null,
                        "Word template renders text and page layout for " + ext);
                }
                foreach (string ext in new[] { ".xltx", ".xltm" })
                {
                    var book = ReadTemplateCopy(files.Workbook, ext);
                    Check(book.Excel != null && book.Excel.Drawing.IsFrozen && book.Table[0][0] == "预算",
                        "Excel template renders the visible worksheet for " + ext);
                }
                foreach (string ext in new[] { ".potx", ".potm" })
                {
                    var slide = ReadTemplateCopy(files.Slides, ext);
                    Check(slide.Text.Contains(SlideMarker) && slide.PowerPoint != PowerPointPreviewState.None,
                        "PowerPoint template renders its first slide for " + ext);
                }
            }

            string drawing = TemporaryVisioPath();
            try
            {
                WriteVisioFixture(drawing);
                foreach (string ext in new[] { ".vstx", ".vstm", ".vsdm" })
                {
                    var diagram = ReadTemplateCopy(drawing, ext);
                    Check(diagram.Kind == LocalPreviewKind.Visio && diagram.PageCount == 2 &&
                        HasDiagram(diagram.PageImage), "Visio renders the template diagram for " + ext);
                }
            }
            finally { File.Delete(drawing); }

            string layout = Path.ChangeExtension(TemporaryVisioPath(), ".potx");
            try
            {
                using (var file = File.Create(layout))
                using (var package = new ZipArchive(file, ZipArchiveMode.Create))
                {
                    WriteVisioPart(package, "ppt/presentation.xml", "<p:presentation xmlns:p='" + PresentationNs + "'/>");
                    WriteVisioPart(package, "ppt/_rels/presentation.xml.rels", LinksStart +
                        LinkXml("rId1", "slideMaster", "slideMasters/slideMaster1.xml") + "</Relationships>");
                    WriteVisioPart(package, "ppt/slideMasters/slideMaster1.xml",
                        "<p:sldMaster xmlns:p='" + PresentationNs + "' xmlns:a='" + DrawingNs + "'><p:cSld><p:spTree><p:sp>" +
                        ParagraphXml("模板母版") + "</p:sp></p:spTree></p:cSld></p:sldMaster>");
                }
                var content = LocalPreviewContent.Read(layout, Kind(layout), CancellationToken.None);
                Check(content.Kind == LocalPreviewKind.Office && content.Text.Contains("模板母版"),
                    "a template without slides can preview its saved master");
            }
            finally { File.Delete(layout); }
            return 10;
        }

        private static LocalPreviewContent ReadTemplateCopy(string source, string extension)
        {
            string copy = Path.ChangeExtension(source, extension);
            File.Copy(source, copy);
            try { return LocalPreviewContent.Read(copy, Kind(copy), CancellationToken.None, new Size(800, 600)); }
            finally { File.Delete(copy); }
        }

        internal static void RunTemplateWindow(string path)
        {
            var area = System.Windows.Forms.Screen.PrimaryScreen.WorkingArea;
            var anchor = new Rectangle(area.Left + 100, area.Top + 135, 48, 48);
            var kind = Kind(path);
            Check(kind == LocalPreviewKind.Visio || kind == LocalPreviewKind.Office, "template classification");
            int openings = 0;
            var session = Resolve(path, anchor, () => openings++);
            try
            {
                var handle = WaitForLocalWindow(session);
                PumpUntil(() => {
                    var root = Root(handle);
                    if (Find<ExcelSheetView>(root, sheet => sheet.IsVisible) != null) return true;
                    return Find<Image>(root, picture => picture.IsVisible && picture.Source != null &&
                        (picture.Name == "PreviewPageImage" || picture.Name == "WordPreviewPage" ||
                         picture.Name == "PowerPointSlideArtwork" || picture.Name == "OfficePreviewArtwork")) != null;
                }, 7000, "an actual template renders in the detailed preview");
                var next = Find<Button>(Root(handle), b => (b.Content as string) == "下一页");
                if (next != null && next.IsEnabled)
                {
                    Check(session.KeepAfterRelease(), "template can be retained");
                    next.RaiseEvent(new System.Windows.RoutedEventArgs(Button.ClickEvent));
                    PumpUntil(() => Find<TextBlock>(Root(handle), label => label.Name == "PreviewPageNumber" &&
                        label.Text.StartsWith("2 /", StringComparison.Ordinal)) != null, 7000, "the second template page");
                }
                Check(session.WindowHandle == handle && openings == 1, "template preview uses one window");
                Console.WriteLine("Verified {0} preview and available page navigation.", Path.GetExtension(path));
            }
            finally { session.Close(); }
        }
    }
}
