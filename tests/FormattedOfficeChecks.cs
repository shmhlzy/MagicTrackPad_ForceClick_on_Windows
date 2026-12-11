using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Rectangle = System.Drawing.Rectangle;
using Screen = System.Windows.Forms.Screen;
using Size = System.Drawing.Size;

namespace TrackpadForceClick
{
    internal static partial class LocalPreviewChecks
    {
        private const string StyledWordMarker = "项目进度报告";
        private static readonly Color WordPictureColor = Color.FromRgb(219, 36, 137);
        private static readonly Color SheetHeaderColor = Color.FromRgb(32, 56, 100);

        internal static int RunFormattedOffice()
        {
            using (var files = new FormattedOfficeFiles())
            using (var stop = new CancellationTokenSource())
            {
                int callbacks = 0;
                LocalPreviewContent initial = null;
                var result = LocalPreviewContent.ReadOffice(files.Word, CancellationToken.None, new Size(900, 900), content => {
                    initial = content;
                    callbacks++;
                });
                Check(callbacks == 1 && initial != null && initial.Word == WordPreviewState.Preliminary &&
                    initial.PageImage != null && initial.PageImage.IsFrozen, "Word supplies a frozen formatted first page before the detailed pass");
                Check(result.Word == WordPreviewState.Paginated && result.PageImage != null && result.PageImage.IsFrozen &&
                    result.Text.Contains(StyledWordMarker), "Word keeps its text excerpt and publishes the detailed first page");
                Check(LocalPreviewContent.Read(files.Word, LocalPreviewKind.Details, CancellationToken.None, new Size(900, 900)).PageImage != null,
                    "the file-details entry preserves the requested formatted Office preview");
                Check(result.PageImage.PixelWidth > result.PageImage.PixelHeight &&
                    HasColor(result.PageImage, WordPictureColor) && !HasColor(initial.PageImage, WordPictureColor),
                    "Word uses saved landscape page geometry and upgrades the same content with an inline image");
                Check(HasColor(initial.PageImage, Color.FromRgb(192, 47, 30)) &&
                    HasColor(result.PageImage, Color.FromRgb(242, 213, 168)), "Word draws styled title text and a shaded table cell instead of a blank page");

                int canceledAfter = 0;
                bool didCancel = false;
                try
                {
                    LocalPreviewContent.ReadOffice(files.Word, stop.Token, new Size(900, 900), content => {
                        canceledAfter++;
                        stop.Cancel();
                    });
                }
                catch (OperationCanceledException) { didCancel = true; }
                Check(didCancel && canceledAfter == 1, "Cancellation after Word's preliminary page prevents a detailed result");

                var workbook = LocalPreviewContent.ReadOffice(files.Excel, CancellationToken.None, new Size(1000, 700));
                var sheet = workbook.Excel;
                Check(sheet != null && sheet.Drawing.IsFrozen && sheet.ColumnCount == 12 && sheet.RowCount == 60,
                    "Excel paints the bounded sheet into a reusable frozen drawing");
                Check(sheet.Values[1][0] == new DateTime(1904, 1, 2).ToString("d", CultureInfo.CurrentCulture) &&
                    sheet.Values[1][1] == .25.ToString("0%", CultureInfo.CurrentCulture),
                    "Excel applies the 1904 date system and the cell's percentage format");
                Check(sheet.Values[1][2] == 1234.5.ToString("\"USD \"#,##0.00", CultureInfo.CurrentCulture),
                    "Excel applies a workbook custom currency format");
                var culture = CultureInfo.CurrentCulture;
                Check(ExcelPreviewNumberFormat.Display("-1234.5", 164, "#,##0.00;(#,##0.00);\"-\";@", false) ==
                    (-1234.5).ToString("#,##0.00;(#,##0.00);\"-\"", culture), "Excel uses the numeric sections of a four-section format");
                Check(ExcelPreviewNumberFormat.Display("0.500001423611111", 165, "hh:mm:ss.000", false) ==
                    new DateTime(2000, 1, 1, 12, 0, 0, 123).ToString("HH:mm:ss.fff", culture), "Excel preserves milliseconds in a saved time format");
                var combined = sheet.Selection(0, 0, 0, 0);
                var firstCell = sheet.Selection(1, 0, 1, 0);
                var secondCell = sheet.Selection(1, 1, 1, 1);
                int row, column;
                Check(combined.Width > firstCell.Width && firstCell.Width > secondCell.Width &&
                    sheet.Hit(new System.Windows.Point(firstCell.Right + 5, combined.Top + 5), out row, out column) &&
                    row == 0 && column == 0 && !sheet.Visible(2, 1),
                    "Excel uses varied widths, merged-cell hit testing and hidden rows");
                Check(sheet.MoveSelection(0, 0, 0, 1, out row, out column) && row == 0 && column == 2 &&
                    sheet.MoveSelection(row, column, 0, -1, out row, out column) && row == 0 && column == 0,
                    "Excel keyboard selection crosses merged cells by their visible edges and copies from the anchor");
                var graphic = new DrawingVisual();
                using (DrawingContext context = graphic.RenderOpen())
                    context.DrawImage(sheet.Drawing, new Rect(sheet.Size));
                var painted = new RenderTargetBitmap((int)Math.Ceiling(sheet.Size.Width), (int)Math.Ceiling(sheet.Size.Height),
                    96, 96, PixelFormats.Pbgra32);
                painted.Render(graphic);
                var sample = new byte[4];
                painted.CopyPixels(new Int32Rect((int)combined.Left + 5, (int)combined.Top + 5, 1, 1), sample, 4, 0);
                Check(sample[2] == SheetHeaderColor.R && sample[1] == SheetHeaderColor.G && sample[0] == SheetHeaderColor.B,
                    "Excel paints workbook header fill in the displayed sheet");
                return 14;
            }
        }

        private static bool HasColor(BitmapSource source, Color expected)
        {
            var bitmap = new FormatConvertedBitmap(source, PixelFormats.Bgra32, null, 0);
            int stride = 4 * bitmap.PixelWidth;
            var pixels = new byte[stride * bitmap.PixelHeight];
            bitmap.CopyPixels(pixels, stride, 0);
            int matched = 0;
            for (int i = 0; i < pixels.Length; i += 4)
                if (Math.Abs(pixels[i] - expected.B) < 3 && Math.Abs(pixels[i + 1] - expected.G) < 3 &&
                    Math.Abs(pixels[i + 2] - expected.R) < 3 && ++matched >= 6) return true;
            return false;
        }

        internal static void FormattedOfficeWindowSmoke()
        {
            var area = Screen.PrimaryScreen.WorkingArea;
            var anchor = new Rectangle(area.Left + 44, area.Top + 49, 44, 35);
            using (var files = new FormattedOfficeFiles())
            {
                PeekImageWindow.Prepare();
                try
                {
                    for (int pass = 1; pass <= 3; pass++)
                    {
                        MeasureOfficeWindow(files.Excel, anchor, pass, false);
                        MeasureOfficeWindow(files.Word, anchor, pass, true);
                    }
                    var quick = Resolve(files.Word, anchor, null);
                    try
                    {
                        IntPtr handle = WaitForLocalWindow(quick);
                        quick.Close();
                        PumpUntil(() => !Native.IsWindowVisible(handle) && quick.WindowHandle == IntPtr.Zero, 1700, "release while Word is loading");
                        Check(quick.WindowHandle == IntPtr.Zero, "Closing a pending Word preview leaves no visible preview");
                    }
                    finally { quick.Close(); }
                }
                finally { PeekImageWindow.Shutdown(); }
            }
        }

        private static void MeasureOfficeWindow(string path, Rectangle anchor, int pass, bool word)
        {
            var clock = Stopwatch.StartNew();
            var session = Resolve(path, anchor, null);
            try
            {
                IntPtr handle = WaitForLocalWindow(session);
                long firstContent = -1;
                long detailed = -1;
                PumpUntil(delegate {
                    var root = Root(handle);
                    if (word)
                    {
                        var page = Find<Image>(root, image => image.Name == "WordPreviewPage" && image.IsVisible && image.Source != null);
                        if (page == null || !(page.Tag is WordPreviewState)) return false;
                        if (firstContent < 0) firstContent = clock.ElapsedMilliseconds;
                        if ((WordPreviewState)page.Tag == WordPreviewState.Preliminary) return false;
                        detailed = clock.ElapsedMilliseconds;
                        return true;
                    }
                    if (Find<ExcelSheetView>(root, sheet => sheet.IsVisible) == null) return false;
                    firstContent = clock.ElapsedMilliseconds;
                    return true;
                }, 6000, "styled Office content in the original preview window");
                Check(session.WindowHandle == handle && session.ProcessId == 0, "Office layout upgrades keep the original preview HWND");
                Console.WriteLine("{0} {1}: window={2} ms firstContent={3} ms detailed={4} ms",
                    word ? "Word" : "Excel", pass, session.FirstFrameMilliseconds, firstContent, detailed);
                session.Close();
                PumpUntil(() => !Native.IsWindowVisible(handle), 1700, "release closes formatted Office window");
            }
            finally { session.Close(); }
        }

        private sealed class FormattedOfficeFiles : IDisposable
        {
            private const string Relationship = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
            private const string PackageLink = "http://schemas.openxmlformats.org/package/2006/relationships";
            private readonly string root = Path.Combine(Path.GetTempPath(), "TrackpadForceClick-OfficeStyle-" + Guid.NewGuid().ToString("N"));
            internal readonly string Word, Excel;

            internal FormattedOfficeFiles()
            {
                Word = Path.Combine(root, "formatted.docx");
                Excel = Path.Combine(root, "formatted.xlsx");
                Directory.CreateDirectory(root);
                try { WriteWord(); WriteExcel(); }
                catch { Dispose(); throw; }
            }

            private void WriteWord()
            {
                const string wordNs = "http://schemas.openxmlformats.org/wordprocessingml/2006/main";
                const string drawing = "http://schemas.openxmlformats.org/drawingml/2006/main";
                string extras = "<Default Extension='png' ContentType='image/png'/>" +
                    "<Override PartName='/word/styles.xml' ContentType='application/vnd.openxmlformats-officedocument.wordprocessingml.styles+xml'/>";
                WritePackage(Word, "word/document.xml", "wordprocessingml.document.main", zip => {
                    WritePart(zip, "word/_rels/document.xml.rels", "<Relationships xmlns='" + PackageLink + "'>" +
                        "<Relationship Id='rStyle' Type='" + Relationship + "/styles' Target='styles.xml'/>" +
                        "<Relationship Id='rPicture' Type='" + Relationship + "/image' Target='media/sample.png'/></Relationships>");
                    WritePart(zip, "word/styles.xml", "<w:styles xmlns:w='" + wordNs + "'>" +
                        "<w:style w:type='paragraph' w:default='1' w:styleId='Normal'><w:rPr><w:sz w:val='22'/></w:rPr></w:style>" +
                        "<w:style w:type='paragraph' w:styleId='ReportTitle'><w:basedOn w:val='Normal'/>" +
                        "<w:pPr><w:jc w:val='center'/></w:pPr><w:rPr><w:b/><w:color w:val='C02F1E'/><w:sz w:val='48'/></w:rPr></w:style></w:styles>");
                    WritePart(zip, "word/document.xml", "<w:document xmlns:w='" + wordNs + "' xmlns:r='" + Relationship +
                        "' xmlns:a='" + drawing + "' xmlns:wp='http://schemas.openxmlformats.org/drawingml/2006/wordprocessingDrawing' " +
                        "xmlns:pic='http://schemas.openxmlformats.org/drawingml/2006/picture'><w:body>" +
                        "<w:p><w:pPr><w:pStyle w:val='ReportTitle'/></w:pPr><w:r><w:t>" + StyledWordMarker + "</w:t></w:r></w:p>" +
                        "<w:p><w:r><w:t>第一段带格式的正文。 </w:t></w:r><w:r><w:rPr><w:b/><w:i/></w:rPr><w:t>重点内容。</w:t></w:r></w:p>" +
                        "<w:tbl><w:tblPr><w:tblW w:type='dxa' w:w='7800'/><w:tblStyle w:val='TableGrid'/></w:tblPr>" +
                        "<w:tblGrid><w:gridCol w:w='3200'/><w:gridCol w:w='4600'/></w:tblGrid><w:tr>" +
                        "<w:tc><w:tcPr><w:shd w:fill='F2D5A8'/></w:tcPr><w:p><w:r><w:t>项目</w:t></w:r></w:p></w:tc>" +
                        "<w:tc><w:p><w:r><w:t>待验收</w:t></w:r></w:p></w:tc></w:tr></w:tbl>" +
                        "<w:p><w:r><w:drawing><wp:inline><wp:extent cx='1524000' cy='762000'/><wp:docPr id='1' name='示例图片'/>" +
                        "<a:graphic><a:graphicData uri='http://schemas.openxmlformats.org/drawingml/2006/picture'><pic:pic>" +
                        "<pic:nvPicPr><pic:cNvPr id='0' name='sample.png'/><pic:cNvPicPr/></pic:nvPicPr>" +
                        "<pic:blipFill><a:blip r:embed='rPicture'/><a:stretch><a:fillRect/></a:stretch></pic:blipFill>" +
                        "<pic:spPr><a:xfrm><a:off x='0' y='0'/><a:ext cx='1524000' cy='762000'/></a:xfrm><a:prstGeom prst='rect'><a:avLst/></a:prstGeom></pic:spPr>" +
                        "</pic:pic></a:graphicData></a:graphic></wp:inline></w:drawing></w:r></w:p>" +
                        "<w:p><w:r><w:br w:type='page'/></w:r></w:p><w:p><w:r><w:t>下一页的正文</w:t></w:r></w:p>" +
                        "<w:sectPr><w:pgSz w:w='15840' w:h='12240' w:orient='landscape'/><w:pgMar w:top='1350' w:bottom='1350' w:left='1250' w:right='1250'/></w:sectPr>" +
                        "</w:body></w:document>");
                    const int width = 30, height = 15;
                    var pixels = new byte[width * height * 4];
                    for (int i = 0; i < pixels.Length; i += 4)
                    { pixels[i] = WordPictureColor.B; pixels[i + 1] = WordPictureColor.G; pixels[i + 2] = WordPictureColor.R; pixels[i + 3] = 255; }
                    var image = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, pixels, width * 4);
                    var encoder = new PngBitmapEncoder();
                    encoder.Frames.Add(BitmapFrame.Create(image));
                    using (var bytes = new MemoryStream())
                    using (Stream stream = zip.CreateEntry("word/media/sample.png").Open())
                    {
                        encoder.Save(bytes);
                        bytes.Position = 0;
                        bytes.CopyTo(stream);
                    }
                }, extras);
            }

            private void WriteExcel()
            {
                const string sheetNs = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
                string extras = "<Override PartName='/xl/worksheets/sheet1.xml' ContentType='application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml'/>" +
                    "<Override PartName='/xl/styles.xml' ContentType='application/vnd.openxmlformats-officedocument.spreadsheetml.styles+xml'/>";
                WritePackage(Excel, "xl/workbook.xml", "spreadsheetml.sheet.main", zip => {
                    WritePart(zip, "xl/workbook.xml", "<workbook xmlns='" + sheetNs + "' xmlns:r='" + Relationship +
                        "'><workbookPr date1904='1'/><sheets><sheet name='预算' sheetId='1' r:id='rSheet'/></sheets></workbook>");
                    WritePart(zip, "xl/_rels/workbook.xml.rels", "<Relationships xmlns='" + PackageLink + "'>" +
                        "<Relationship Id='rSheet' Type='" + Relationship + "/worksheet' Target='worksheets/sheet1.xml'/>" +
                        "<Relationship Id='rStyle' Type='" + Relationship + "/styles' Target='styles.xml'/></Relationships>");
                    WritePart(zip, "xl/styles.xml", "<styleSheet xmlns='" + sheetNs + "'>" +
                        "<numFmts count='1'><numFmt numFmtId='164' formatCode='&quot;USD &quot;#,##0.00'/></numFmts>" +
                        "<fonts count='2'><font><sz val='11'/><name val='Calibri'/></font><font><b/><sz val='13'/><color rgb='FFFFFFFF'/><name val='Calibri'/></font></fonts>" +
                        "<fills count='3'><fill><patternFill patternType='none'/></fill><fill><patternFill patternType='gray125'/></fill>" +
                        "<fill><patternFill patternType='solid'><fgColor rgb='FF203864'/></patternFill></fill></fills>" +
                        "<borders count='1'><border><left/><right/><top/><bottom/><diagonal/></border></borders>" +
                        "<cellStyleXfs count='1'><xf numFmtId='0' fontId='0' fillId='0' borderId='0'/></cellStyleXfs>" +
                        "<cellXfs count='5'><xf numFmtId='0' fontId='0' fillId='0' borderId='0' xfId='0'/>" +
                        "<xf numFmtId='0' fontId='1' fillId='2' borderId='0' xfId='0' applyFont='1' applyFill='1' applyAlignment='1'><alignment horizontal='center'/></xf>" +
                        "<xf numFmtId='14' xfId='0' applyNumberFormat='1'/><xf numFmtId='9' xfId='0' applyNumberFormat='1'/>" +
                        "<xf numFmtId='164' xfId='0' applyNumberFormat='1'/></cellXfs></styleSheet>");
                    var sheet = new System.Text.StringBuilder("<worksheet xmlns='" + sheetNs + "'><sheetViews><sheetView workbookViewId='0'/></sheetViews>" +
                        "<cols><col min='1' max='1' width='26' customWidth='1'/><col min='2' max='2' width='12' customWidth='1'/>" +
                        "<col min='3' max='3' width='19' customWidth='1'/></cols><sheetData>" +
                        "<row r='1' ht='29' customHeight='1'><c r='A1' s='1' t='inlineStr'><is><t>项目预算</t></is></c></row>" +
                        "<row r='2'><c r='A2' s='2'><v>1</v></c><c r='B2' s='3'><v>0.25</v></c><c r='C2' s='4'><v>1234.5</v></c></row>" +
                        "<row r='3' hidden='1'><c r='A3'><v>99</v></c></row><row r='4'><c r='A4' t='inlineStr'><is><t>已确认</t></is></c></row>");
                    for (int row = 5; row <= 240; row++)
                    {
                        sheet.AppendFormat(CultureInfo.InvariantCulture, "<row r='{0}'>", row);
                        for (int column = 0; column < 12; column++)
                            sheet.AppendFormat(CultureInfo.InvariantCulture, "<c r='{0}{1}' s='4'><v>{2}.25</v></c>",
                                (char)('A' + column), row, row * (column + 1));
                        sheet.Append("</row>");
                    }
                    sheet.Append("</sheetData><mergeCells count='1'><mergeCell ref='A1:B1'/></mergeCells></worksheet>");
                    WritePart(zip, "xl/worksheets/sheet1.xml", sheet.ToString());
                }, extras);
            }

            public void Dispose()
            {
                File.Delete(Word);
                File.Delete(Excel);
                Directory.Delete(root);
            }
        }
    }
}
