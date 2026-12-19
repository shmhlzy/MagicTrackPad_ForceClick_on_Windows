using System;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Text;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace TrackpadForceClick
{
    internal static partial class LocalPreviewChecks
    {
        internal static int RunCad()
        {
            using (var files = new CadFixtures())
            {
                LocalPreviewContent initial = null;
                var invalid = ReadCad(files.Dwg, firstFrame: frame => initial = frame);
                Check(LocalPreviewContent.Classify(files.Dwg, null) == LocalPreviewKind.Cad && initial != null && BitmapIs(initial.PageImage, true),
                    "DWG decodes an embedded DIB preview");
                Check(initial.Summary.Contains("48 × 30") && initial.Summary.Contains("正在绘制高清预览"),
                    "the embedded image shows the original dimensions while the DWG worker runs");
                ReadCad(files.PngDwg, firstFrame: frame => initial = frame);
                Check(BitmapIs(initial.PageImage, false), "DWG decodes an embedded PNG preview");
                Check(invalid.Kind == LocalPreviewKind.Cad && BitmapIs(invalid.PageImage, true) && invalid.Issue == LocalPreviewIssue.DwgRenderFailed,
                    "DWG render failure keeps the embedded image");
                var landscape = ReadCad(files.ClearDwg, firstFrame: frame => initial = frame);
                Check(initial.PageImage == null && initial.Text.Contains("正在绘制高清预览"),
                    "DWG without an embedded image publishes a loading state");
                Check(HasCadLines(landscape.PageImage) && landscape.PageImage.PixelWidth == 1800 &&
                    Math.Abs((double)landscape.PageImage.PixelHeight / landscape.PageImage.PixelWidth - 0.5) < 0.01,
                    "the worker paints thumbnail-free DWG geometry at the landscape limit");
                var portrait = ReadCad(files.PortraitDwg);
                Check(HasCadLines(portrait.PageImage) && portrait.PageImage.PixelWidth == 1200 &&
                    Math.Abs((double)portrait.PageImage.PixelHeight / portrait.PageImage.PixelWidth - 1.25) < 0.01,
                    "the short edge controls portrait resolution without changing proportions");

                var dxf = ReadCad(files.Dxf);
                Check(dxf.Kind == LocalPreviewKind.Cad && HasCadLines(dxf.PageImage),
                    "DXF draws actual lines, circles, bulge polylines and transformed block geometry");
                Check(dxf.Summary == null, "supported DXF records produce no partial-preview notice");
                Check(HasCadLines(ReadCad(files.BinaryDxf).PageImage), "binary DXF uses the same geometry renderer");
                Check(ReadCad(files.EmptyDxf).Issue == LocalPreviewIssue.DxfNoGeometry, "an empty valid DXF has its own status");
                var cad = new ACadSharp.CadDocument(ACadSharp.ACadVersion.AC1032);
                cad.Entities.Add(new ACadSharp.Entities.Line(new CSMath.XYZ(0, 0, 0), new CSMath.XYZ(100, 50, 0)));
                ACadSharp.IO.DxfWriter.Write(files.BinaryDxf, cad, true);
                Check(HasCadLines(ReadCad(files.BinaryDxf).PageImage), "binary DXF written independently by ACadSharp");
                var paper = ReadCad(files.PaperDxf);
                Check(paper.CadFooter == "2 页 · 841 × 1189 mm" && paper.PageCount == 1 && HasRedMidline(paper.PageImage, 0.5),
                    "DXF keeps the first layout, projects its model viewport, and displays the declared paper size and count");
                File.WriteAllText(files.PaperDxf, File.ReadAllText(files.PaperDxf).Replace("410\nFIRST", "410\nHIDDEN"));
                Check(ReadCad(files.PaperDxf).CadFooter == "2 页 · 420 × 297 mm", "empty first layout uses the next drawing");
                var empty = new StringBuilder("  \n0\nSECTION\n2\nBLOCKS\n0\nBLOCK\n2\nB\n0\nENDBLK\n0\nENDSEC\n0\nSECTION\n2\nENTITIES\n");
                for (int i = 0; i < 1000; i++) empty.Append("0\nINSERT\n2\nB\n70\n240\n71\n240\n");
                File.WriteAllText(files.EmptyDxf, empty.Append("0\nENDSEC\n0\nEOF\n").ToString());
                Check(ReadCad(files.EmptyDxf).Issue == LocalPreviewIssue.DxfNoGeometry, "empty INSERT arrays skip expansion");
                using (var giant = File.OpenWrite(files.PngDwg)) giant.SetLength(LocalPreviewDwg.MaxBytes + 1);
                var limited = ReadCad(files.PngDwg);
                Check(limited.Issue == LocalPreviewIssue.DwgTooLarge && BitmapIs(limited.PageImage, false), "large DWG retains thumbnail");
                var masked = ReadCad(files.MaskedDxf).PageImage;
                Check(HasRedMidline(masked, 0.25) && !HasRedMidline(masked, 0.5),
                    "a DXF wipeout covers earlier linework in its clipping boundary");

                var opening = PreviewSession.OpeningImage(portrait.PageImage);
                Check(opening.IsFrozen && Math.Abs((double)opening.PixelHeight / opening.PixelWidth - 1.25) < .01,
                    "fast network image uses a portrait opening frame");
                var first = ReadCad(files.Dwf);
                var view = new LocalPreviewView("DWF", page => { });
                view.Display(first);
                var next = Find<System.Windows.Controls.Button>(view.Root, b => (b.Content as string) == "下一页");
                next.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
                Check(!next.IsEnabled, "disable repeat requests until page is ready");
                view.Display(first);
                Check(next.IsEnabled, "a page clamped back to the same index clears the wait");
                next.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
                view.CancelPageWait();
                Check(next.IsEnabled, "a rejected request restores navigation");
                var second = ReadCad(files.Dwf, 1);
                Check(first.PageCount == 2 && first.PageTitle == "First sheet" && BitmapIs(first.PageImage, true),
                    "DWF picks a sheet preview ahead of its thumbnail");
                Check(first.CadFooter == "2 页 · 914.4 × 609.6 mm", "DWF uses its selected sheet's physical paper size");
                Check(second.PageIndex == 1 && second.PageTitle == "Second sheet" && BitmapIs(second.PageImage, false),
                    "DWF retains the second sheet in a header-prefixed package");
                Check(second.CadFooter == "2 页 · 841 × 594 mm", "DWF updates the paper size when stepping to another sheet");
                var dwfx = ReadCad(files.Dwfx);
                Check(BitmapIs(dwfx.PageImage, false) && dwfx.CadFooter == "2 页 · 254 × 203.2 mm",
                    "DWFx uses the thumbnail relationship and the declared XPS page dimensions");
                Check(ReadCad(files.EmptyDwf).Issue == LocalPreviewIssue.DwfNoPreview, "DWF without a preview has a distinct status");
            }
            return 27;
        }

        internal static void RunCadSmoke(string samples)
        {
            var area = System.Windows.Forms.Screen.PrimaryScreen.WorkingArea;
            var anchor = new Rectangle(area.Left + 140, area.Top + 130, 64, 56);
            using (var files = new CadFixtures())
            {
                CheckSession(files.EmptyDwg, anchor, root => Find<TextBlock>(root, text => text.Text == "无法生成 DWG 高清预览") != null &&
                    Find<TextBlock>(root, text => text.Text == "大小") != null);
                CheckDwgUpgrade(files.ClearDwg, anchor, false);
                CheckSession(files.Dxf, anchor, root => Find<System.Windows.Controls.Image>(root, image =>
                    image.Name == "PreviewPageImage" && HasCadLines(image.Source as BitmapSource)) != null);
                string realDwg = Path.Combine(samples, "blocks-and-tables.dwg");
                string realDwf = Path.Combine(samples, "blocks-and-tables.dwf");
                string realDxf = Path.Combine(samples, "drawing.dxf");
                CheckDwgUpgrade(realDwg, anchor, true);
                CheckSession(realDxf, anchor, root => Find<System.Windows.Controls.Image>(root, image =>
                    image.Name == "PreviewPageImage" && HasCadLines(image.Source as BitmapSource)) != null);
                string newDwg = Path.Combine(samples, "example_2018.dwg");
                if (File.Exists(newDwg))
                    CheckSession(newDwg, anchor, root => Find<System.Windows.Controls.Image>(root, image =>
                        image.Name == "PreviewPageImage" && image.Source != null) != null);
                string binaryDxf = Path.Combine(samples, "binary-2018.dxf");
                if (File.Exists(binaryDxf))
                    CheckSession(binaryDxf, anchor, root => Find<System.Windows.Controls.Image>(root, image =>
                        image.Name == "PreviewPageImage" && HasCadLines(image.Source as BitmapSource)) != null);
                CheckCadSheetSwitch(realDwf, anchor);
            }
            Console.WriteLine("CAD smoke passed: staged DWG previews, fallback details, live DXF geometry and two DWF sheets.");
        }

        internal static void RunDwgCancellationSmoke(string path)
        {
            using (var cancel = new CancellationTokenSource())
            {
                var elapsed = System.Diagnostics.Stopwatch.StartNew();
                cancel.CancelAfter(300);
                try { LocalPreviewDwg.Read(path, cancel.Token); }
                catch (OperationCanceledException)
                {
                    Check(elapsed.ElapsedMilliseconds < 2000, "cancelling the DWG preview promptly releases the worker");
                    Console.WriteLine("DWG worker cancellation passed ({0} ms).", elapsed.ElapsedMilliseconds);
                    return;
                }
                throw new InvalidOperationException("Expected cancellation while reading the large DWG fixture.");
            }
        }

        private static void CheckDwgUpgrade(string path, Rectangle anchor, bool embedded)
        {
            int opened = 0;
            var session = Resolve(path, anchor, () => opened++);
            try
            {
                IntPtr handle = WaitForLocalWindow(session);
                PumpUntil(() => {
                    var root = Root(handle);
                    if (Find<TextBlock>(root, text => text.Text.Contains("正在绘制高清预览")) == null) return false;
                    var picture = Find<System.Windows.Controls.Image>(root, image => image.Name == "PreviewPageImage");
                    return embedded == (picture != null && picture.Source != null);
                }, 4000, "DWG embedded thumbnail or loading state");
                PumpUntil(() => Find<System.Windows.Controls.Image>(Root(handle), image => {
                    var bitmap = image.Source as BitmapSource;
                    return image.Name == "PreviewPageImage" && bitmap != null &&
                        Math.Max(bitmap.PixelWidth, bitmap.PixelHeight) > 1200;
                }) != null, 10000, "DWG high resolution replacement");
                Check(opened == 1 && session.WindowHandle == handle, "DWG upgrade keeps its original preview window");
            }
            finally { session.Close(); }
        }

        private static LocalPreviewContent ReadCad(string path, int page = 0, Action<LocalPreviewContent> firstFrame = null)
        {
            return LocalPreviewCad.Read(path, page, new System.Drawing.Size(640, 420), CancellationToken.None, firstFrame);
        }

        private static bool HasCadLines(BitmapSource bitmap)
        {
            if (bitmap == null || bitmap.PixelWidth < 32 || bitmap.PixelHeight < 32) return false;
            var bgra = new FormatConvertedBitmap(bitmap, PixelFormats.Bgra32, null, 0);
            int stride = bgra.PixelWidth * 4;
            byte[] pixels = new byte[stride * bgra.PixelHeight];
            bgra.CopyPixels(pixels, stride, 0);
            int ink = 0, white = 0;
            for (int i = 0; i < pixels.Length; i += 4)
            {
                if (pixels[i] < 180 || pixels[i + 1] < 180 || pixels[i + 2] < 180) ink++;
                if (pixels[i] >= 250 && pixels[i + 1] >= 250 && pixels[i + 2] >= 250) white++;
            }
            return ink >= 40 && white >= 40;
        }

        private static bool HasRedMidline(BitmapSource bitmap, double x)
        {
            if (bitmap == null) return false;
            var bgra = new FormatConvertedBitmap(bitmap, PixelFormats.Bgra32, null, 0);
            byte[] strip = new byte[24];
            bgra.CopyPixels(new Int32Rect((int)(bitmap.PixelWidth * x), bitmap.PixelHeight / 2 - 3, 1, 6), strip, 4, 0);
            for (int i = 0; i < strip.Length; i += 4)
                if (strip[i + 2] > 180 && strip[i + 1] < 120 && strip[i] < 120) return true;
            return false;
        }

        private static void CheckCadSheetSwitch(string path, Rectangle anchor)
        {
            var session = Resolve(path, anchor, null);
            try
            {
                IntPtr handle = WaitForLocalWindow(session);
                PumpUntil(() => Find<TextBlock>(Root(handle), label =>
                    label.Name == "PreviewPageNumber" && label.Text.StartsWith("1 / 2", StringComparison.Ordinal)) != null,
                    5000, "first real DWF sheet");
                var next = Find<System.Windows.Controls.Button>(Root(handle), button =>
                    (button.Content as string) == "下一页");
                Check(next != null && next.IsEnabled && session.KeepAfterRelease(), "DWF sheets can be paged after release");
                next.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
                PumpUntil(() => Find<TextBlock>(Root(handle), label =>
                    label.Name == "PreviewPageNumber" && label.Text.StartsWith("2 / 2", StringComparison.Ordinal)) != null,
                    5000, "second real DWF sheet");
            }
            finally { session.Close(); }
        }

        private sealed class CadFixtures : IDisposable
        {
            private readonly string root = Path.Combine(Path.GetTempPath(), "trackpad-cad-" + Guid.NewGuid().ToString("N"));
            internal readonly string Dwg, PngDwg, EmptyDwg, ClearDwg, PortraitDwg, Dxf, BinaryDxf, EmptyDxf, MaskedDxf,
                PaperDxf, Dwf, Dwfx, EmptyDwf;
            private const string Geometry =
                "0\nSECTION\n2\nHEADER\n9\n$ACADVER\n1\nAC1032\n0\nENDSEC\n" +
                "0\nSECTION\n2\nBLOCKS\n0\nBLOCK\n2\nPART\n10\n5\n20\n5\n" +
                "0\nLINE\n10\n5\n20\n5\n11\n24\n21\n14\n62\n1\n0\nENDBLK\n0\nENDSEC\n" +
                "0\nSECTION\n2\nENTITIES\n0\nCIRCLE\n10\n8\n20\n8\n40\n7\n" +
                "0\nARC\n10\n18\n20\n38\n40\n10\n50\n0\n51\n120\n" +
                "0\nLWPOLYLINE\n70\n1\n90\n4\n10\n0\n20\n0\n42\n0.35\n10\n42\n20\n0\n10\n42\n20\n30\n10\n0\n20\n30\n" +
                "0\nINSERT\n2\nPART\n10\n35\n20\n27\n41\n0.7\n42\n0.7\n50\n45\n" +
                "0\nTEXT\n10\n12\n20\n12\n40\n4\n1\n中文 图纸\n0\nENDSEC\n0\nEOF\n";

            internal CadFixtures()
            {
                Directory.CreateDirectory(root);
                Dwg = FileAt("bitmap.dwg"); PngDwg = FileAt("png.dwg"); EmptyDwg = FileAt("empty.dwg");
                ClearDwg = FileAt("landscape.dwg"); PortraitDwg = FileAt("portrait.dwg");
                Dxf = FileAt("geometry.dxf"); BinaryDxf = FileAt("binary.dxf"); EmptyDxf = FileAt("empty.dxf");
                MaskedDxf = FileAt("masked.dxf"); PaperDxf = FileAt("paper-layout.dxf");
                Dwf = FileAt("sheets.dwf"); Dwfx = FileAt("thumbnail.dwfx"); EmptyDwf = FileAt("empty.dwf");
                try
                {
                    byte[] red = ImageBytes(System.Drawing.Color.Red, System.Drawing.Imaging.ImageFormat.Png);
                    byte[] blue = ImageBytes(System.Drawing.Color.Blue, System.Drawing.Imaging.ImageFormat.Png);
                    byte[] dib = ImageBytes(System.Drawing.Color.Red, System.Drawing.Imaging.ImageFormat.Bmp);
                    byte[] payload = new byte[dib.Length - 14];
                    Buffer.BlockCopy(dib, 14, payload, 0, payload.Length);
                    WriteDwg(Dwg, 2, payload);
                    WriteDwg(PngDwg, 6, blue);
                    WriteDwg(EmptyDwg, 0, null);
                    WriteDrawing(ClearDwg, 200, 100);
                    WriteDrawing(PortraitDwg, 120, 150);
                    File.WriteAllText(Dxf, Geometry, new UTF8Encoding(false));
                    WriteBinaryDxf(BinaryDxf);
                    File.WriteAllText(EmptyDxf, "0\nSECTION\n2\nENTITIES\n0\nENDSEC\n0\nEOF\n");
                    File.WriteAllText(MaskedDxf, "0\nSECTION\n2\nENTITIES\n" +
                        "0\nLINE\n10\n0\n20\n10\n11\n100\n21\n10\n62\n1\n" +
                        "0\nWIPEOUT\n10\n40\n20\n0\n11\n20\n21\n0\n12\n0\n22\n20\n13\n1\n23\n1\n280\n0\n" +
                        "0\nENDSEC\n0\nEOF\n");
                    File.WriteAllText(PaperDxf, "0\nSECTION\n2\nENTITIES\n" +
                        "0\nLINE\n10\n-100\n20\n0\n11\n100\n21\n0\n62\n1\n" +
                        "0\nVIEWPORT\n410\nFIRST\n67\n1\n69\n2\n68\n1\n10\n100\n20\n60\n40\n160\n41\n80\n45\n100\n" +
                        "0\nLINE\n410\nSECOND\n67\n1\n10\n0\n20\n0\n11\n20\n21\n50\n62\n3\n0\nENDSEC\n" +
                        "0\nSECTION\n2\nOBJECTS\n0\nLAYOUT\n100\nAcDbPlotSettings\n44\n420\n45\n297\n100\nAcDbLayout\n1\nSECOND\n71\n2\n" +
                        "0\nLAYOUT\n100\nAcDbPlotSettings\n44\n841\n45\n1189\n100\nAcDbLayout\n1\nFIRST\n71\n1\n0\nENDSEC\n0\nEOF\n");
                    WriteDwf(Dwf, red, blue);
                    WriteDwf(EmptyDwf, null, null);
                    using (var file = File.Create(Dwfx))
                    using (var archive = new ZipArchive(file, ZipArchiveMode.Create))
                    {
                        WriteText(archive, "_rels/.rels", "<Relationships xmlns='http://schemas.openxmlformats.org/package/2006/relationships'>" +
                            "<Relationship Id='T' Type='http://schemas.openxmlformats.org/package/2006/relationships/metadata/thumbnail'" +
                            " Target='/a/preview.png'/><Relationship Id='D' Type='http://schemas.microsoft.com/xps/2005/06/fixedrepresentation'" +
                            " Target='/a/sequence.fdseq'/></Relationships>");
                        WriteText(archive, "a/sequence.fdseq", "<FixedDocumentSequence><DocumentReference Source='./folder/../layout%20A.fdoc'/></FixedDocumentSequence>");
                        WriteText(archive, "a/layout A.fdoc", "<FixedDocument><PageContent Width='960' Height='768'/>" +
                            "<PageContent Width='960' Height='768'/></FixedDocument>");
                        WriteBytes(archive, "a/preview.png", blue);
                    }
                }
                catch { Dispose(); throw; }
            }

            private string FileAt(string name) { return Path.Combine(root, name); }

            private static void WriteDrawing(string path, double width, double height)
            {
                var doc = new ACadSharp.CadDocument(ACadSharp.ACadVersion.AC1032);
                doc.Entities.Add(new ACadSharp.Entities.Line(new CSMath.XYZ(0, 0, 0), new CSMath.XYZ(width, height, 0)));
                doc.Entities.Add(new ACadSharp.Entities.Line(new CSMath.XYZ(0, height, 0), new CSMath.XYZ(width, 0, 0)));
                ACadSharp.IO.DwgWriter.Write(path, doc);
            }

            private static byte[] ImageBytes(System.Drawing.Color fill, System.Drawing.Imaging.ImageFormat format)
            {
                using (var bitmap = new Bitmap(48, 30))
                using (var painter = Graphics.FromImage(bitmap))
                using (var data = new MemoryStream())
                {
                    painter.Clear(fill);
                    bitmap.Save(data, format);
                    return data.ToArray();
                }
            }

            private static void WriteDwg(string path, byte type, byte[] bytes)
            {
                using (var file = File.Create(path))
                using (var write = new BinaryWriter(file))
                {
                    write.Write(Encoding.ASCII.GetBytes("AC1032"));
                    write.Write(new byte[7]);
                    write.Write(bytes == null ? 0 : 32);
                    write.Write(new byte[15]);
                    if (bytes == null) return;
                    write.Write(new byte[] { 0x1F, 0x25, 0x6D, 0x07, 0xD4, 0x36, 0x28, 0x28,
                        0x9D, 0x57, 0xCA, 0x3F, 0x9D, 0x44, 0x10, 0x2B });
                    write.Write(10 + bytes.Length);
                    write.Write((byte)1);
                    write.Write(type);
                    write.Write(62);
                    write.Write(bytes.Length);
                    write.Write(bytes);
                }
            }

            private static void WriteBinaryDxf(string path)
            {
                using (var file = File.Create(path))
                using (var writer = new BinaryWriter(file))
                {
                    writer.Write(Encoding.ASCII.GetBytes("AutoCAD Binary DXF\r\n\u001a\0"));
                    string[] values = Geometry.TrimEnd('\n').Split('\n');
                    for (int i = 0; i < values.Length; i += 2)
                    {
                        var code = ushort.Parse(values[i], CultureInfo.InvariantCulture);
                        string value = values[i + 1];
                        if (code == 62)
                        {
                            writer.Write((ushort)280); writer.Write((short)1);
                            writer.Write((ushort)281); writer.Write((short)0);
                        }
                        writer.Write(code);
                        if (code == 62 || code == 70) writer.Write(short.Parse(value, CultureInfo.InvariantCulture));
                        else if (code == 90) writer.Write(int.Parse(value, CultureInfo.InvariantCulture));
                        else if (code >= 10 && code < 60) writer.Write(double.Parse(value, CultureInfo.InvariantCulture));
                        else { writer.Write(Encoding.UTF8.GetBytes(value)); writer.Write((byte)0); }
                    }
                }
            }

            private static void WriteDwf(string path, byte[] red, byte[] blue)
            {
                // Build a ZIP with offsets relative to the data following the DWF header.
                using (var container = new MemoryStream())
                {
                    using (var zip = new ZipArchive(container, ZipArchiveMode.Create, true))
                    {
                        string manifest = red == null ? "<Manifest><Sections><Section title='Drawing'>" +
                            "<Resource role='2d streaming graphics' href='page.w2d'/></Section></Sections></Manifest>" :
                            "<dwf:Manifest xmlns:dwf='DWF-Manifest:6.0'><dwf:Sections><dwf:Section dwf:name='ePlot-a' dwf:title='First sheet'>" +
                            "<dwf:Resource dwf:role='thumbnail' dwf:href='blue.png'/><dwf:Resource dwf:role='preview' dwf:href='red.png'/>" +
                            "<dwf:Resource dwf:role='descriptor' dwf:href='descriptor.xml'/>" +
                            "</dwf:Section><dwf:Section dwf:name='ePlot-b' dwf:title='Second sheet'>" +
                            "<dwf:Resource dwf:role='thumbnail' dwf:href='blue.png'/><dwf:Resource dwf:role='descriptor' dwf:href='descriptor.xml'/>" +
                            "</dwf:Section></dwf:Sections></dwf:Manifest>";
                        WriteText(zip, "manifest.xml", manifest);
                        if (red != null)
                        {
                            WriteBytes(zip, "ePlot-a/red.png", red);
                            WriteBytes(zip, "blue.png", blue);
                            WriteText(zip, "ePlot-a/descriptor.xml", "<Page><Paper units='in' width='36' height='24'/></Page>");
                            WriteText(zip, "ePlot-b/descriptor.xml", "<Page><Paper units='mm' width='841' height='594'/></Page>");
                        }
                    }
                    using (var file = File.Create(path))
                    {
                        var header = Encoding.ASCII.GetBytes("(DWF V06.00)");
                        file.Write(header, 0, header.Length);
                        container.Position = 0;
                        container.CopyTo(file);
                    }
                }
            }

            private static void WriteText(ZipArchive archive, string name, string value)
            {
                WriteBytes(archive, name, Encoding.UTF8.GetBytes(value));
            }

            private static void WriteBytes(ZipArchive archive, string name, byte[] value)
            {
                using (var stream = archive.CreateEntry(name).Open()) stream.Write(value, 0, value.Length);
            }

            public void Dispose()
            {
                foreach (string path in Directory.GetFiles(root)) File.Delete(path);
                Directory.Delete(root);
            }
        }
    }
}
