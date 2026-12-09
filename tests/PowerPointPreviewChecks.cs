using System;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.IO.Compression;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Imaging;
using Screen = System.Windows.Forms.Screen;
using Size = System.Drawing.Size;

namespace TrackpadForceClick
{
    internal static partial class LocalPreviewChecks
    {
        private const string SpeakerMarker = "演讲者备注测试";
        private const string PreviewMarker = "第一张可见幻灯片";
        private const string PresentationNs = "http://schemas.openxmlformats.org/presentationml/2006/main";
        private const string DrawingNs = "http://schemas.openxmlformats.org/drawingml/2006/main";
        private const string RelationNs = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
        private const string LinksStart = "<Relationships xmlns='http://schemas.openxmlformats.org/package/2006/relationships'>";

        internal static int RunPowerPoint()
        {
            string sample = NewPowerPointFixture();
            try
            {
                LocalPreviewContent initial = null;
                var result = LocalPreviewContent.ReadOffice(sample, CancellationToken.None, new Size(640, 360),
                    value => initial = value);
                Check(result.PowerPoint == PowerPointPreviewState.Rendered && result.PageImage != null &&
                    result.PageImage.PixelWidth == 640 && BitmapIs(result.PageImage, true), "PowerPoint renders its first visible slide at preview resolution");
                Check(result.Text == PreviewMarker && result.SpeakerNotes == SpeakerMarker,
                    "PowerPoint follows the selected slide's notes relationship and skips non-body placeholders");
                Check(initial != null && initial.PowerPoint == PowerPointPreviewState.Loading &&
                    initial.PageImage.PixelWidth == 48 && BitmapIs(initial.PageImage, false) &&
                    initial.SpeakerNotes == SpeakerMarker, "PowerPoint publishes the embedded thumbnail and notes before upgrading");
                return 3;
            }
            finally { File.Delete(sample); }
        }

        internal static void PowerPointWindowSmoke()
        {
            string path = NewPowerPointFixture();
            try { BenchmarkPowerPoint(path, null, 1, requireNotes: true); }
            finally { File.Delete(path); }
        }

        internal static void BenchmarkPowerPoint(string file, string capture, int iterations = 3, bool requireNotes = false)
        {
            string path = Path.GetFullPath(file);
            var area = Screen.PrimaryScreen.WorkingArea;
            var anchor = new Rectangle(area.Left + 55, area.Top + 58, 44, 35);
            PeekImageWindow.Prepare();
            try
            {
                for (int iteration = 1; iteration <= iterations; iteration++)
                {
                    var item = ShellPreviewItem.FromShellMetadata(Path.GetFileName(path), path, path, false);
                    var elapsed = Stopwatch.StartNew();
                    var session = Resolve(path, anchor, null, item: item);
                    try
                    {
                        IntPtr handle = WaitForLocalWindow(session);
                        int preliminary = -1, notesAt = -1, thumbAt = -1;
                        PowerPointPreviewState stage = PowerPointPreviewState.None;
                        BitmapSource bitmap = null;
                        PumpUntil(delegate
                        {
                            var root = Root(handle);
                            var page = Find<Grid>(root, grid => grid.Name == "PowerPointPage" && grid.IsVisible && grid.ActualWidth > 0);
                            var image = Find<System.Windows.Controls.Image>(page, view => view.Name == "PowerPointSlideArtwork" && view.IsVisible);
                            var notes = Find<TextBox>(page, control => control.Name == "PowerPointSpeakerNotes" && control.IsVisible);
                            if (notesAt < 0 && notes != null && !string.IsNullOrWhiteSpace(notes.Text))
                                notesAt = (int)elapsed.ElapsedMilliseconds;
                            if (page == null || !(page.Tag is PowerPointPreviewState)) return false;
                            stage = (PowerPointPreviewState)page.Tag;
                            if (stage == PowerPointPreviewState.Loading)
                            {
                                if (preliminary < 0) preliminary = (int)elapsed.ElapsedMilliseconds;
                                if (thumbAt < 0 && image != null && image.Source != null) thumbAt = (int)elapsed.ElapsedMilliseconds;
                                return false;
                            }
                            bitmap = image == null ? null : image.Source as BitmapSource;
                            return stage != PowerPointPreviewState.None;
                        }, 6000, "PowerPoint homepage through the actual preview window");
                        long ready = elapsed.ElapsedMilliseconds;
                        Check(stage == PowerPointPreviewState.Rendered || stage == PowerPointPreviewState.Partial,
                            "PowerPoint uses a rendered page during the benchmark");
                        Check(bitmap != null && session.WindowHandle == handle && session.ProcessId == 0,
                            "The cover is rendered in the same in-process preview window");
                        if (requireNotes)
                        {
                            var notes = Find<TextBox>(Root(handle), control => control.Name == "PowerPointSpeakerNotes" && control.IsVisible);
                            Check(notes != null && notes.Text == SpeakerMarker, "the notes panel contains the first visible slide's speaker notes");
                        }
                        Console.WriteLine("Pass {0}: firstFrame={1} ms, preliminary={2} ms, thumbnail={3} ms, notes={4} ms, " +
                            "clear={5} ms, render={6}, {7}x{8}", iteration, session.FirstFrameMilliseconds, preliminary, thumbAt,
                            notesAt, ready, stage, bitmap.PixelWidth, bitmap.PixelHeight);
                        if (capture != null && iteration == 1)
                        {
                            using (var stream = File.Create(capture))
                            {
                                var encoder = new PngBitmapEncoder();
                                encoder.Frames.Add(BitmapFrame.Create(bitmap));
                                encoder.Save(stream);
                            }
                        }
                        session.Close();
                        PumpUntil(delegate { return !Native.IsWindowVisible(handle); }, 1700, "PowerPoint preview closes");
                    }
                    finally { session.Close(); }
                }
            }
            finally { PeekImageWindow.Shutdown(); }
        }

        private static string NewPowerPointFixture()
        {
            string path = Path.Combine(Path.GetTempPath(), "trackpad-ppt-" + Guid.NewGuid().ToString("N") + ".pptx");
            string presentation = "<p:presentation xmlns:p='" + PresentationNs + "' xmlns:r='" + RelationNs +
                "'><p:sldIdLst><p:sldId id='256' r:id='rId1'/><p:sldId id='257' r:id='rId9'/>" +
                "</p:sldIdLst><p:sldSz cx='12192000' cy='6858000'/></p:presentation>";
            string xml = " xmlns:p='" + PresentationNs + "' xmlns:a='" + DrawingNs + "'";
            string frame = "<p:spPr><a:xfrm><a:off x='0' y='0'/><a:ext cx='12192000' cy='6858000'/></a:xfrm>" +
                "<a:prstGeom prst='rect'/><a:solidFill><a:srgbClr val='FF0000'/></a:solidFill></p:spPr>";
            string visible = "<p:sld" + xml + "><p:cSld><p:spTree><p:sp>" + frame + ParagraphXml(PreviewMarker) + "</p:sp></p:spTree></p:cSld></p:sld>";
            string hidden = "<p:sld" + xml + " show='0'><p:cSld><p:spTree><p:sp>" + ParagraphXml("隐藏") + "</p:sp></p:spTree></p:cSld></p:sld>";
            string notes = "<p:notes" + xml + "><p:cSld><p:spTree>" + NoteShape("sldNum", "99") +
                NoteShape("body", SpeakerMarker) + "</p:spTree></p:cSld></p:notes>";
            WritePackage(path, "ppt/presentation.xml", "presentationml.presentation.main", new[] {
                "ppt/presentation.xml", presentation,
                "ppt/_rels/presentation.xml.rels", LinksStart + LinkXml("rId1", "slide", "slides/slide1.xml") +
                    LinkXml("rId9", "slide", "slides/slide9.xml") + "</Relationships>",
                "ppt/slides/slide1.xml", hidden,
                "ppt/slides/slide9.xml", visible,
                "ppt/slides/_rels/slide9.xml.rels", LinksStart + LinkXml("rId7", "notesSlide", "../notesSlides/notesSlide17.xml") + "</Relationships>",
                "ppt/notesSlides/notesSlide17.xml", notes
            });
            using (var file = File.Open(path, FileMode.Open, FileAccess.ReadWrite))
            using (var archive = new ZipArchive(file, ZipArchiveMode.Update))
            using (var thumbnail = new Bitmap(48, 27))
            using (var canvas = Graphics.FromImage(thumbnail))
            using (var bytes = new MemoryStream())
            {
                canvas.Clear(System.Drawing.Color.Blue);
                thumbnail.Save(bytes, ImageFormat.Png);
                bytes.Position = 0;
                using (Stream view = archive.CreateEntry("docProps/thumbnail.png").Open()) bytes.CopyTo(view);
            }
            return path;
        }

        private static string LinkXml(string id, string role, string target)
        {
            return "<Relationship Id='" + id + "' Type='" + RelationNs + "/" + role + "' Target='" + target + "'/>";
        }

        private static string ParagraphXml(string text)
        {
            return "<p:txBody><a:bodyPr/><a:p><a:r><a:t>" + text + "</a:t></a:r></a:p></p:txBody>";
        }

        private static string NoteShape(string type, string text)
        {
            return "<p:sp><p:nvSpPr><p:nvPr><p:ph type='" + type + "'/></p:nvPr></p:nvSpPr>" + ParagraphXml(text) + "</p:sp>";
        }
    }
}
