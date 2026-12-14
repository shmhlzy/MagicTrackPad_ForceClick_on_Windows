using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Storage = TrackpadForceClick.CompoundPreviewStorage;

namespace TrackpadForceClick
{
    internal static class AddedPreviewChecks
    {
        private static readonly CancellationToken Token = CancellationToken.None;

        internal static int Run()
        {
            string root = Path.Combine(Path.GetTempPath(), "forceclick-formatted-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);
            try
            {
                CheckRichDocuments(root);
                CheckLegacyWord(root);
                CheckLegacyExcel(root);
                CheckLegacySlides(root);
                CheckLegacyVisioTemplate(root);
                CheckFormattingBudgets(root);
                CheckRenderCancellation();
                return 37;
            }
            finally { Directory.Delete(root, true); }
        }

        private static void CheckRichDocuments(string root)
        {
            const string red = "#bc241c";
            var bitmap = BitmapSource.Create(16, 16, 96, 96, PixelFormats.Bgr32, null, SolidPixels(16, 16), 64);
            var png = new PngBitmapEncoder();
            png.Frames.Add(BitmapFrame.Create(bitmap));
            byte[] image;
            using (var stream = new MemoryStream())
            {
                png.Save(stream);
                image = stream.ToArray();
            }
            string rtf = Path.Combine(root, "sample.rtf");
            File.WriteAllText(rtf, @"{\rtf1\ansi{\colortbl;\red188\green36\blue28;}\cf1\fs46\b Styled memo\par" +
                @"{\object\objemb{\*\objdata 0000}{\result OMIT_OBJECT}}}", Encoding.ASCII);
            var rich = Read(rtf);
            Require(rich.Kind == LocalPreviewKind.RichDocument && rich.Text.Contains("Styled memo") &&
                !rich.Text.Contains("OMIT_OBJECT"), "RTF uses the normal detailed path and omits embedded objects");
            Require(HasColor(rich.PageImage, 188, 36, 28), "RTF page retains character color");

            string assets = Path.Combine(root, "saved_files");
            Directory.CreateDirectory(assets);
            File.WriteAllBytes(Path.Combine(assets, "figure.png"), image);
            File.WriteAllText(Path.Combine(assets, "page.css"), "h1 { color: " + red + "; }");
            string html = "<html><head><meta charset='utf-8'><link rel='stylesheet' href='saved_files/page.css'>" +
                "<script>OMIT_SCRIPT</script></head><body><h1>保存网页</h1><p><img src='saved_files/figure.png' width='40' alt='MISSING_PICTURE'>" +
                "<img src='../outside.png' alt='OUTSIDE_NOT_READ'></p><table><tr><td>Cell</td></tr></table></body></html>";
            foreach (string ext in new[] { ".html", ".htm" })
            {
                string path = Path.Combine(root, "saved" + ext);
                File.WriteAllText(path, html, new UTF8Encoding(false));
                LocalPreviewContent saved = Read(path);
                Require(saved.Kind == LocalPreviewKind.RichDocument && saved.Text.Contains("保存网页") && saved.Text.Contains("Cell") &&
                    !saved.Text.Contains("OMIT_SCRIPT") && !saved.Text.Contains("MISSING_PICTURE") && saved.Text.Contains("OUTSIDE_NOT_READ"),
                    "saved HTML uses static text, tables and companion files");
                Require(HasColor(saved.PageImage, 188, 36, 28) && HasColor(saved.PageImage, 31, 151, 106),
                    "saved HTML paints its linked CSS and local picture");
            }

            string boundary = "\r\n--snapshot\r\n";
            string data = "MIME-Version: 1.0\r\nContent-Type: multipart/related;\r\n boundary=\"snapshot\"; start=\"<page>\"\r\n" +
                boundary + "Content-Type: text/html\r\n\r\nIgnored alternative" +
                boundary + "Content-Type: text/html; charset=utf-8\r\nContent-ID: <page>\r\n" +
                "Content-Transfer-Encoding: quoted-printable\r\n\r\n<h1 style=3D'color:" + red + "'>=E7=BD=91=E9=A1=B5</h1>" +
                "<p>Saved archive <img src=3D'cid:picture' width=3D'45'></p><p>Footer</p>" +
                boundary + "Content-ID: <picture>\r\nContent-Type: image/png\r\nContent-Transfer-Encoding: base64\r\n\r\n" +
                Convert.ToBase64String(image) + "\r\n--snapshot--\r\n";
            foreach (string ext in new[] { ".mht", ".mhtml" })
            {
                string path = Path.Combine(root, "archive" + ext);
                File.WriteAllText(path, data, Encoding.ASCII);
                LocalPreviewContent archive = Read(path);
                Require(archive.Text.Contains("网页") && archive.Text.Contains("Saved archive") && !archive.Text.Contains("Ignored alternative"),
                    "web archive chooses the declared HTML body and decodes quoted-printable text");
                Require(HasColor(archive.PageImage, 188, 36, 28) && HasColor(archive.PageImage, 31, 151, 106),
                    "web archive paints its markup and archive-internal raster");
            }
        }

        private static void CheckLegacyWord(string root)
        {
            const string marker = "Word binary 格式";
            byte[] word = new byte[1600];
            int textAt = 1024;
            Put(word, 0, (ushort)0xa5ec);
            Put(word, 2, (ushort)0x00c1);
            Put(word, 32, (ushort)14);
            Put(word, 62, (ushort)22);
            Put(word, 76, marker.Length + 1);
            Put(word, 152, (ushort)93);
            var clx = WithWriter(w => {
                w.Write((byte)2); w.Write(16); w.Write(0); w.Write(marker.Length + 1);
                w.Write((short)0); w.Write(textAt); w.Write((short)0);
            });
            Put(word, 154 + 33 * 8 + 4, clx.Length);
            byte[] text = Encoding.Unicode.GetBytes(marker + "\rExtra outside the main story");
            Buffer.BlockCopy(text, 0, word, textAt, text.Length);
            string path = Path.Combine(root, "sample.doc");
            WriteStorage(path, new[] { "WordDocument", "0Table" }, new[] { word, clx });
            LocalPreviewContent content = Read(path);
            Require(content.Kind == LocalPreviewKind.Office && content.Text == marker && content.PageImage.IsFrozen,
                "real CFB stream path and UTF-16 Word piece table bound the main story");
            string template = Path.ChangeExtension(path, ".dot");
            File.Copy(path, template);
            Require(Read(template).Text == marker, "Word template reads the document stream");
            Put(word, 10, (ushort)0x0100);
            string locked = Path.Combine(root, "protected.doc");
            WriteStorage(locked, new[] { "WordDocument", "0Table" }, new[] { word, clx });
            Require(Read(locked).Issue == LocalPreviewIssue.PasswordRequired, "binary Word keeps the separate password result");
        }

        private static void CheckLegacyExcel(string root)
        {
            byte[] bofBook = Biff(0x0809, w => { w.Write((short)0x600); w.Write((short)5); });
            byte[] bofSheet = Biff(0x0809, w => { w.Write((short)0x600); w.Write((short)0x10); });
            byte[] eof = Biff(0x000a, null);
            byte[] sst = Biff(0x00fc, w => { w.Write(1); w.Write(1); w.Write((short)2); w.Write((byte)1); w.Write((ushort)'甲'); });
            byte[] next = Biff(0x003c, w => { w.Write((byte)1); w.Write((ushort)'乙'); });
            byte[] padding = Biff(0x003c, null);
            byte[] xf = Biff(0x00e0, w => { w.Write((short)0); w.Write((short)10); w.Write(new byte[10]); w.Write(1 << 26); w.Write((short)8); });
            byte[] palette = Biff(0x0092, w => { w.Write((short)1); w.Write(new byte[] { 31, 151, 106, 0 }); });
            byte[] hidden = BoundSheet(0, 1);
            int sheetAt = bofBook.Length + sst.Length + padding.Length + next.Length + BoundSheet(0, 0).Length +
                hidden.Length + xf.Length + palette.Length + eof.Length;
            byte[] row = Biff(0x00fd, w => { w.Write((short)0); w.Write((short)0); w.Write((short)0); w.Write(0); });
            byte[] formula = Biff(0x0006, w => { w.Write((short)1); w.Write((short)0); w.Write((short)0); w.Write(.375); });
            byte[] data = Join(bofBook, xf, palette, hidden, BoundSheet(sheetAt, 0), sst, padding, next, eof, bofSheet, row, formula, eof);
            string path = Path.Combine(root, "sample.xls");
            WriteStorage(path, new[] { "Workbook" }, new[] { data });
            LocalPreviewContent result = Read(path);
            Require(result.Excel != null && result.Excel.Drawing.IsFrozen && result.Table[0][0] == "甲乙",
                "BIFF8 ignores hidden sheets and follows a Unicode SST continuation");
            string template = Path.ChangeExtension(path, ".xlt");
            File.Copy(path, template);
            Require(Read(template).Table[0][0] == "甲乙", "Excel template renders the first visible worksheet");
            Require(result.Table[1][0].Contains("37.50%") || result.Table[1][0].Contains("37,50%"),
                "BIFF8 previews a cached formula result using its saved percentage format");
            var draw = new DrawingVisual();
            using (var dc = draw.RenderOpen()) dc.DrawImage(result.Excel.Drawing, new System.Windows.Rect(result.Excel.Size));
            var sheet = new RenderTargetBitmap((int)result.Excel.Size.Width, (int)result.Excel.Size.Height, 96, 96, PixelFormats.Pbgra32);
            sheet.Render(draw);
            Require(HasColor(sheet, 31, 151, 106), "BIFF8 renders the cell's indexed palette fill");
            string locked = Path.Combine(root, "protected.xls");
            WriteStorage(locked, new[] { "Workbook" }, new[] { Join(bofBook, Biff(0x002f, w => w.Write((short)0)), eof) });
            Require(Read(locked).Issue == LocalPreviewIssue.PasswordRequired, "BIFF8 encryption marker reaches the existing password display");
        }

        private static byte[] BoundSheet(int offset, byte hidden)
        {
            return Biff(0x0085, w => { w.Write(offset); w.Write(hidden); w.Write((byte)0); w.Write((byte)1); w.Write((byte)0); w.Write((byte)'A'); });
        }

        private static void CheckLegacySlides(string root)
        {
            byte[] list = Ppt(4080, 15, Join(
                Ppt(1011, 0, WithWriter(w => { w.Write(3); w.Write(0); w.Write(1); w.Write(258); })),
                Ppt(3999, 0, BitConverter.GetBytes(0)), Ppt(4000, 0, Encoding.Unicode.GetBytes("First slide")),
                Ppt(1011, 0, WithWriter(w => { w.Write(2); w.Write(0); w.Write(1); w.Write(257); })),
                Ppt(3999, 0, BitConverter.GetBytes(0)), Ppt(4000, 0, Encoding.Unicode.GetBytes("Later slide"))));
            byte[] doc = Ppt(1000, 15, Join(Ppt(1001, 1, Join(BitConverter.GetBytes(5760), BitConverter.GetBytes(4320))), list));
            byte[] later = Ppt(1006, 15, new byte[0]);
            byte[] shape = Ppt(0xf004, 15, Join(
                Ppt(0xf00a, 0x12, new byte[8]),
                Ppt(0xf00b, 0x13, WithWriter(w => { w.Write((ushort)385); w.Write(31 | 151 << 8 | 106 << 16); })),
                Ppt(0xf010, 0, WithWriter(w => { w.Write(120); w.Write(1200); w.Write(2400); w.Write(720); })),
                Ppt(0xf00d, 15, Ppt(3998, 0, BitConverter.GetBytes(0)))));
            byte[] first = Ppt(1006, 15, Join(Ppt(2032, 0, new byte[32]), Ppt(1036, 15, Ppt(0xf002, 15, Join(shape, shape)))));
            int persistAt = doc.Length + later.Length + first.Length;
            byte[] directory = Ppt(6002, 0, WithWriter(w => { w.Write(1 | 3 << 20); w.Write(0); w.Write(doc.Length); w.Write(doc.Length + later.Length); }));
            int editAt = persistAt + directory.Length;
            byte[] edit = Ppt(4085, 0, WithWriter(w => { w.Write(0L); w.Write(0); w.Write(persistAt); w.Write(1); w.Write(4); w.Write(0); }));
            byte[] caller = Ppt(4086, 0, WithWriter(w => { w.Write(20); w.Write(0xe391c05fU); w.Write(editAt); }));
            byte[] document = Join(doc, later, first, directory, edit);
            foreach (string ext in new[] { ".ppt", ".pps", ".pot" })
            {
                string path = Path.Combine(root, "sample" + ext);
                WriteStorage(path, new[] { "Current User", "PowerPoint Document" }, new[] { caller, document });
                LocalPreviewContent result = Read(path);
                Require(result.PowerPoint == PowerPointPreviewState.Partial && result.PageImage.IsFrozen,
                    "binary presentation and show produce a static slide image");
                Require(result.Text.Trim() == "First slide", "binary slide order uses the saved list and each outline is read only once");
                var pixels = new byte[4];
                var slide = new FormatConvertedBitmap(result.PageImage, PixelFormats.Bgra32, null, 0);
                slide.CopyPixels(new System.Windows.Int32Rect(slide.PixelWidth / 3, slide.PixelHeight / 10, 1, 1), pixels, 4, 0);
                Require(pixels[0] == 106 && pixels[1] == 151 && pixels[2] == 31,
                    "wide slide anchors read the top and left coordinates in the documented order");
            }
            byte[] encrypted = Ppt(4086, 0, WithWriter(w => { w.Write(20); w.Write(0xf3d1c4dfU); w.Write(editAt); }));
            string locked = Path.Combine(root, "protected.ppt");
            WriteStorage(locked, new[] { "Current User", "PowerPoint Document" }, new[] { encrypted, document });
            Require(Read(locked).Issue == LocalPreviewIssue.PasswordRequired, "binary PowerPoint keeps the separate password result");
            Require(LocalPreviewContent.Classify("sample.vsd", null) == LocalPreviewKind.Visio,
                "legacy Visio supports stored thumbnails");
        }

        private static void CheckLegacyVisioTemplate(string root)
        {
            string template = Path.Combine(root, "saved.vst");
            byte[] summary = WithWriter(w => {
                w.Write((ushort)0xfffe); w.Write(new byte[22]); w.Write(1);
                w.Write(new Guid("F29F85E0-4FF9-1068-AB91-08002B27B3D9").ToByteArray());
                w.Write(48);
                w.Write(76); w.Write(1); w.Write(17); w.Write(16);
                w.Write(0x47); w.Write(52); w.Write(-1); w.Write(8);
                w.Write(40); w.Write(1); w.Write(1); w.Write((ushort)1); w.Write((ushort)24);
                w.Write(new byte[24]); w.Write(SolidPixels(1, 1));
            });
            WriteStorage(template, new[] { "\u0005SummaryInformation" }, new[] { summary });
            var preview = Read(template);
            Require(preview.Kind == LocalPreviewKind.Visio && HasColor(preview.PageImage, 31, 151, 106),
                "legacy Visio template reads the saved compound DIB preview");
            foreach (string ext in new[] { ".vsd", ".vss" })
            {
                string copy = Path.ChangeExtension(template, ext);
                File.Copy(template, copy);
                Require(HasColor(Read(copy).PageImage, 31, 151, 106), "legacy Visio thumbnail " + ext);
            }
        }

        private static void CheckFormattingBudgets(string root)
        {
            Require(OfficePreviewXml.NamedColor(" RoyalBlue ") == Colors.RoyalBlue &&
                OfficePreviewXml.NamedColor("ContextColor") == null && OfficePreviewXml.NamedColor("not a color") == null,
                "preview colors accept only local named values");

            var rtf = new StringBuilder(@"{\rtf1\ansi{\b ");
            for (int i = 0; i < 520; i++) rtf.Append(@"A line of text\par ");
            rtf.Append("End of the document}}");
            bool objectsOmitted, truncated;
            byte[] bytes = LocalPreviewRichDocument.PassiveRtf(Encoding.ASCII.GetBytes(rtf.ToString()), Token, out objectsOmitted, out truncated);
            string retained = Encoding.ASCII.GetString(bytes);
            Require(truncated && !objectsOmitted && retained.EndsWith("}}", StringComparison.Ordinal) && !retained.Contains("End of the document"),
                "RTF section budget closes the retained prefix without inventing damaged content");

            string path = Path.Combine(root, "stylesheet-budget.html");
            var html = new StringBuilder("<html><head><style>p { color: royalblue; }</style>");
            for (int i = 1; i < 12; i++) html.Append("<style>/* empty stylesheet */</style>");
            html.Append("<style>p {color: red; }</style></head><body><svg/><p>Still readable</p></body></html>");
            var archive = WebArchive.ReadHtml(path, Encoding.UTF8.GetBytes(html.ToString()), Token);
            var flow = WebArchiveLayout.Create(archive, Token);
            var section = (System.Windows.Documents.Section)flow.Blocks.FirstBlock;
            var paragraph = (System.Windows.Documents.Paragraph)section.Blocks.FirstBlock;
            Require(((SolidColorBrush)paragraph.Foreground).Color == Colors.RoyalBlue,
                "empty stylesheets count towards the budget and the selected local style still applies");
            Require(new System.Windows.Documents.TextRange(flow.ContentStart, flow.ContentEnd).Text.Contains("Still readable"),
                "a self-closing excluded element cannot drop the following text");
        }

        private static void CheckRenderCancellation()
        {
            using (var slot = new SemaphoreSlim(1, 1))
            using (var entered = new ManualResetEventSlim())
            using (var finish = new ManualResetEventSlim())
            using (var stop = new CancellationTokenSource())
            {
                var waiting = Task.Run(() => {
                    try
                    {
                        PreviewSta.Render(slot, "Preview renderer test", stop.Token, workerToken => {
                            entered.Set();
                            finish.Wait(3000);
                            return 1;
                        });
                        return false;
                    }
                    catch (OperationCanceledException) { return true; }
                });
                bool canceled;
                try
                {
                    Require(entered.Wait(2000), "the synthetic render acquired its slot");
                    stop.Cancel();
                    canceled = waiting.Wait(1800) && waiting.Result && slot.CurrentCount == 0;
                }
                finally
                {
                    finish.Set();
                    Require(slot.Wait(3000), "the synthetic worker released its slot after exiting");
                    slot.Release();
                }
                Require(canceled, "canceling the preview unblocks its caller without starting concurrent rendering in a busy slot");
            }
        }

        private static LocalPreviewContent Read(string path)
        {
            return LocalPreviewContent.Read(path, LocalPreviewContent.Classify(path, null), Token, new System.Drawing.Size(1000, 1000));
        }

        private static byte[] SolidPixels(int width, int height)
        {
            var pixels = new byte[width * height * 4];
            for (int i = 0; i < pixels.Length; i += 4)
            {
                pixels[i] = 106; pixels[i + 1] = 151; pixels[i + 2] = 31; pixels[i + 3] = 255;
            }
            return pixels;
        }

        private static bool HasColor(BitmapSource input, byte red, byte green, byte blue)
        {
            if (input == null) return false;
            var bmp = new FormatConvertedBitmap(input, PixelFormats.Bgra32, null, 0);
            int stride = bmp.PixelWidth * 4;
            var pixels = new byte[stride * bmp.PixelHeight];
            bmp.CopyPixels(pixels, stride, 0);
            for (int i = 0; i < pixels.Length; i += 4)
                if (pixels[i] == blue && pixels[i + 1] == green && pixels[i + 2] == red) return true;
            return false;
        }

        private static void Require(bool condition, string name)
        {
            if (!condition) throw new InvalidOperationException(name);
        }

        private static byte[] Biff(int type, Action<BinaryWriter> value)
        {
            byte[] bytes = WithWriter(value);
            return Join(BitConverter.GetBytes((ushort)type), BitConverter.GetBytes((ushort)bytes.Length), bytes);
        }

        private static byte[] Ppt(int type, ushort flags, byte[] value)
        {
            return Join(BitConverter.GetBytes(flags), BitConverter.GetBytes((ushort)type), BitConverter.GetBytes(value.Length), value);
        }

        private static byte[] WithWriter(Action<BinaryWriter> write)
        {
            using (var stream = new MemoryStream())
            using (var writer = new BinaryWriter(stream))
            {
                if (write != null) write(writer);
                return stream.ToArray();
            }
        }

        private static byte[] Join(params byte[][] parts)
        {
            return WithWriter(w => { foreach (byte[] part in parts) w.Write(part); });
        }

        private static void Put(byte[] data, int at, ushort value) { Buffer.BlockCopy(BitConverter.GetBytes(value), 0, data, at, 2); }
        private static void Put(byte[] data, int at, int value) { Buffer.BlockCopy(BitConverter.GetBytes(value), 0, data, at, 4); }

        private static void WriteStorage(string path, string[] names, byte[][] values)
        {
            Storage.IOfficeStorage storage;
            int apartment = Storage.CoInitializeEx(IntPtr.Zero, 2);
            Marshal.ThrowExceptionForHR(apartment);
            try
            {
                Marshal.ThrowExceptionForHR(StgCreateDocfile(path, 0x1012, 0, out storage));
                try
                {
                    for (int i = 0; i < names.Length; i++)
                    {
                        IStream stream;
                        Marshal.ThrowExceptionForHR(storage.CreateStream(names[i], 0x1012, 0, 0, out stream));
                        try { stream.Write(values[i], values[i].Length, IntPtr.Zero); }
                        finally { Marshal.ReleaseComObject(stream); }
                    }
                }
                finally { Marshal.ReleaseComObject(storage); }
            }
            finally { Storage.CoUninitialize(); }
        }

        [DllImport("ole32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
        private static extern int StgCreateDocfile(string path, uint mode, uint reserved, out Storage.IOfficeStorage storage);
    }
}
