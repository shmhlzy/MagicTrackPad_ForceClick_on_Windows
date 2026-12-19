using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Threading;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Xml;
using Size = System.Drawing.Size;

namespace TrackpadForceClick
{
    internal static class OfficeFormChecks
    {
        private const string WordNs = "http://schemas.openxmlformats.org/wordprocessingml/2006/main";
        private const string SheetNs = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
        private const string R = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";

        private static XmlElement Element(string raw)
        {
            var document = new XmlDocument { XmlResolver = null };
            document.LoadXml(raw);
            return document.DocumentElement;
        }

        private static LocalPreviewContent Read(string filename, Dictionary<string,string> parts)
        {
            string path = Path.Combine(AppDomain.CurrentDomain.BaseDirectory,Guid.NewGuid().ToString("N")+filename);
            try
            {
                using (var output = new FileStream(path,FileMode.CreateNew,FileAccess.Write,FileShare.None))
                using (var zip = new ZipArchive(output,ZipArchiveMode.Create))
                    foreach (var part in parts)
                        using (var writer = new StreamWriter(zip.CreateEntry(part.Key).Open(),new UTF8Encoding(false)))
                            writer.Write(part.Value);
                return LocalPreviewOffice.Read(path,CancellationToken.None,new Size(700,640));
            }
            finally { if (File.Exists(path)) File.Delete(path); }
        }

        private static LocalPreviewContent Word(string xml)
        {
            return Read(".docx",new Dictionary<string,string> {
                { "word/document.xml","<w:document xmlns:w='"+WordNs+"' xmlns:w14='http://schemas.microsoft.com/office/word/2010/wordml'>"+
                    "<w:body><w:p><w:r><w:t>Test </w:t></w:r>"+xml+"</w:p></w:body></w:document>" }
            });
        }

        private static byte[] Pixels(LocalPreviewContent content)
        {
            BitmapSource page=content.PageImage;
            if (page == null || !page.IsFrozen) throw new InvalidDataException("Expected frozen page.");
            int stride=(page.PixelWidth*page.Format.BitsPerPixel+7)/8;
            var bytes=new byte[page.PixelHeight*stride];
            page.CopyPixels(bytes,stride,0);
            return bytes;
        }

        private static LocalPreviewContent Sheet(bool controls)
        {
            string special = controls ? "<extLst><ext><x:xfComplement i='0'/></ext></extLst>" : "";
            string font = controls ? "Wingdings 2" : "Calibri";
            string rich = "<r><rPr><rFont val='"+font+"'/></rPr><t>R</t></r><r><t> Label</t></r>";
            return Read(".xlsx",new Dictionary<string,string> {
                {"xl/styles.xml","<styleSheet xmlns='"+SheetNs+"' xmlns:x='"+ExcelControls.FeatureNamespace+"'>"+
                    "<cellXfs><xf/><xf>"+special+"</xf></cellXfs></styleSheet>"},
                {"xl/sharedStrings.xml","<sst xmlns='"+SheetNs+"'><si>"+rich+"</si></sst>"},
                {"xl/featurePropertyBag/featurePropertyBag.xml",Bags()},
                {"xl/worksheets/sheet1.xml","<worksheet xmlns='"+SheetNs+"'><sheetData>"+
                    "<row r='1'><c r='A1' t='s'><v>0</v></c><c r='B1' t='inlineStr'><is>"+rich+"</is></c></row>"+
                    "<row r='2'><c r='A2' s='1' t='b'><v>1</v></c><c r='B2' s='1' t='b'><v>0</v></c>"+
                    "<c r='C2' t='b'><v>1</v></c></row></sheetData>"+
                    (controls ? "<dataValidations><dataValidation type='list' sqref='$B$3:B4'/></dataValidations>" : "")+
                    "</worksheet>"}
            });
        }

        private static LocalPreviewContent FloatingSheet(string source)
        {
            const string relationships = "http://schemas.openxmlformats.org/package/2006/relationships";
            return Read(".xlsx",new Dictionary<string,string> {
                {"xl/workbook.xml","<workbook xmlns='"+SheetNs+"' xmlns:r='"+R+"'><sheets><sheet name='Data' r:id='r1'/>"+
                    "<sheet name='Choices' r:id='r2'/></sheets></workbook>"},
                {"xl/_rels/workbook.xml.rels","<Relationships xmlns='"+relationships+"'><Relationship Id='r1' Type='"+R+
                    "/worksheet' Target='worksheets/first.xml'/><Relationship Id='r2' Type='"+R+"/worksheet' Target='worksheets/second.xml'/></Relationships>"},
                {"xl/worksheets/first.xml","<worksheet xmlns='"+SheetNs+"' xmlns:r='"+R+"'><sheetData/><legacyDrawing r:id='d'/></worksheet>"},
                {"xl/worksheets/_rels/first.xml.rels","<Relationships xmlns='"+relationships+"'><Relationship Id='d' Type='"+R+
                    "/vmlDrawing' Target='../drawings/form.vml'/></Relationships>"},
                {"xl/worksheets/second.xml","<worksheet xmlns='"+SheetNs+"'><sheetData><row r='2'><c r='A2' t='inlineStr'><is><t>Second</t></is></c></row></sheetData></worksheet>"},
                {"xl/drawings/form.vml","<xml xmlns:v='urn:schemas-microsoft-com:vml' xmlns:x='urn:schemas-microsoft-com:office:excel'>"+
                    "<v:shape id='_x0000_s1025'><x:ClientData ObjectType='Drop'><x:Anchor>0,0,0,0,2,0,1,0</x:Anchor>"+
                    "<x:Sel>2</x:Sel><x:FmlaRange>"+source+"</x:FmlaRange></x:ClientData></v:shape>"+
                    "<v:shape id='_x0000_s1026'><x:ClientData ObjectType='Checkbox'><x:Anchor>0,0,1,0,1,0,2,0</x:Anchor>"+
                    "<x:Checked>1</x:Checked></x:ClientData></v:shape></xml>"}
            });
        }

        private static string Bags()
        {
            return "<FeaturePropertyBags xmlns='"+ExcelControls.FeatureNamespace+"'><bag type='Other'/><bag type='Checkbox'/>"+
                "<bag type='XFControls'><bagId k='CellControl'>1</bagId></bag>"+
                "<bag type='XFComplement'><bagId k='XFControls'>2</bagId></bag>"+
                "<bag type='XFComplements' extRef='XFComplementsMapperExtRef'><a k='MappedFeaturePropertyBags'>"+
                "<bagId>3</bagId><bagId>0</bagId></a></bag></FeaturePropertyBags>";
        }

        private static IEnumerable<GlyphRunDrawing> Runs(DrawingGroup drawing)
        {
            foreach (Drawing child in drawing.Children)
            {
                if (child is GlyphRunDrawing) yield return (GlyphRunDrawing)child;
                if (child is DrawingGroup)
                    foreach (var run in Runs((DrawingGroup)child)) yield return run;
            }
        }

        private static LocalPreviewContent Slide(bool useSymbol)
        {
            string ns = "xmlns:p='http://schemas.openxmlformats.org/presentationml/2006/main' xmlns:a='http://schemas.openxmlformats.org/drawingml/2006/main' xmlns:r='"+R+"'";
            return Read(".pptx",new Dictionary<string,string> {
                {"ppt/presentation.xml","<p:presentation "+ns+"><p:sldIdLst><p:sldId id='256' r:id='rId1'/></p:sldIdLst></p:presentation>"},
                {"ppt/_rels/presentation.xml.rels","<Relationships xmlns='http://schemas.openxmlformats.org/package/2006/relationships'><Relationship Id='rId1' Type='"+R+"/slide' Target='slides/slide1.xml'/></Relationships>"},
                {"ppt/slides/slide1.xml","<p:sld "+ns+"><p:cSld><p:spTree><p:sp><p:spPr><a:xfrm><a:off x='0' y='0'/><a:ext cx='6000000' cy='1800000'/></a:xfrm></p:spPr>"+
                    "<p:txBody><a:bodyPr/><a:p><a:pPr>"+(useSymbol ? "<a:buFont typeface='Wingdings 2'/>" : "")+
                    "<a:buChar char='R'/></a:pPr><a:r><a:rPr sz='2500'><a:latin typeface='Calibri'/>"+
                    (useSymbol ? "<a:sym typeface='Wingdings 2'/>" : "")+
                    "</a:rPr><a:t>R</a:t></a:r></a:p></p:txBody></p:sp></p:spTree></p:cSld></p:sld>"}
            });
        }

        internal static int Run()
        {
            int total=0;
            Action<bool,string> check = (ok,label) => {
                if (!ok) throw new InvalidDataException("Office symbols: "+label);
                total++;
            };
            char glyph;
            check(!OfficeFonts.TrySymbol("D800",out glyph) && !OfficeFonts.TrySymbol("xx",out glyph),"invalid symbol");
            check(OfficeFonts.SafeName("file:///other.ttf#Font")=="" && OfficeFonts.SafeName(@"\\server\font")=="","no font paths");
            check(OfficeFonts.SafeName("Wingdings2")=="Wingdings 2","font aliases");
            check(OfficeFonts.PlainSymbol("Calibri",'R')=="R","preserve ordinary letters");
            check(OfficeFonts.PlainSymbol("Wingdings 2",'\uf052')=="☑","plain checkbox fallback");
            var empty=Pixels(Word(""));
            foreach(var family in new[] {"Wingdings","Wingdings 2","Wingdings 3","Webdings","Symbol"})
            {
                var symbol=Word("<w:r><w:sym w:font='"+family+"' w:char='F052'/></w:r>");
                check(!Pixels(symbol).SequenceEqual(empty),family+" was not dropped");
                GlyphTypeface type;
                if (new Typeface(family).TryGetGlyphTypeface(out type))
                    check(Pixels(symbol).SequenceEqual(Pixels(Word("<w:r><w:rPr><w:rFonts w:ascii='"+family+"'/></w:rPr><w:t>R</w:t></w:r>"))),
                        family+" private and ordinary code points agree");
            }
            string box="<w:sdt><w:sdtPr><w14:checkbox><w14:checked w14:val='1'/></w14:checkbox></w:sdtPr>"+
                "<w:sdtContent><w:r><w:t>☐</w:t></w:r></w:sdtContent></w:sdt>";
            var marked=Word(box);
            var unmarked=Word(box.Replace("val='1'","val='0'"));
            check(marked.Text.Contains("☒") && !marked.Text.Contains("☐"),"excerpt follows checked property");
            check(!Pixels(marked).SequenceEqual(Pixels(unmarked)),"checkbox states differ");
            check(Pixels(marked).SequenceEqual(Pixels(Word(box.Replace("☐","☒")))),"ignore stale display character");
            var custom=Word(box.Replace("</w14:checkbox>","<w14:checkedState w14:font='Wingdings 2' w14:val='F052'/></w14:checkbox>"));
            check(custom.Text.Contains("☑"),"custom checkbox font");
            var drop=Word("<w:sdt><w:sdtPr><w:dropDownList w:lastValue='2'><w:listItem w:value='2' w:displayText='Second'/>"+
                "</w:dropDownList></w:sdtPr><w:sdtContent><w:r><w:t>First</w:t></w:r></w:sdtContent></w:sdt>");
            check(drop.Text.Contains("Second") && !drop.Text.Contains("First"),"dropdown uses value to select label");
            string legacy="<w:r><w:fldChar w:fldCharType='begin'><w:ffData>{0}</w:ffData></w:fldChar></w:r>"+
                "<w:r><w:fldChar w:fldCharType='separate'/></w:r><w:r><w:t>Stale</w:t></w:r>"+
                "<w:r><w:fldChar w:fldCharType='end'/></w:r><w:r><w:t>After</w:t></w:r>";
            var field=Word(string.Format(legacy,"<w:checkBox><w:default w:val='0'/><w:checked w:val='1'/></w:checkBox>"));
            check(field.Text.Contains("☑") && field.Text.Contains("After") && !field.Text.Contains("Stale"),"legacy field result");
            string items="<w:ddList><w:result w:val='1'/><w:listEntry w:val='A'/><w:listEntry w:val='B'/></w:ddList>";
            check(Word(string.Format(legacy,items)).Text.Contains("B ▾"),"legacy choice index");
            check(Word(string.Format(legacy,items.Replace("val='1'","val='8'"))).Summary.Contains("核对"),"invalid choice warning");
            var excel=Sheet(true).Excel;
            check(excel!=null && excel.RowCount==4 && excel.Drawing.IsFrozen,"validation includes blank cells");
            check(excel.Values[1].SequenceEqual(new[]{"TRUE","FALSE","TRUE"}),"original cell values retained");
            var visible=Runs((DrawingGroup)excel.Drawing.Drawing).ToList();
            check(visible.Count(r => r.GlyphRun.Characters!=null && new string(r.GlyphRun.Characters.ToArray())=="TRUE")==1,
                "styled booleans only");
            check(ExcelControls.CheckboxIds(Element(Bags()).OwnerDocument).SetEquals(new[]{0}),"feature bag indirection");
            check(ExcelControls.CheckboxIds(Element(Bags().Replace("CellControl","Foreign")).OwnerDocument).Count==0,"no guessing");
            GlyphTypeface wing;
            if (new Typeface("Wingdings 2").TryGetGlyphTypeface(out wing))
            {
                check(visible.Count(r=>r.GlyphRun.GlyphTypeface.Symbol)==2,"Excel inline and shared rich runs");
                check(!Pixels(Slide(true)).SequenceEqual(Pixels(Slide(false))),"presentation symbol and bullet");
            }
            var floating = FloatingSheet("Choices!$A$1:$A$2");
            check(floating.Excel != null && !floating.Summary.Contains("核对") &&
                Runs((DrawingGroup)floating.Excel.Drawing.Drawing).Any(r => r.GlyphRun.Characters != null &&
                new string(r.GlyphRun.Characters.ToArray())=="Second"),"one-based cross-sheet dropdown selection");
            var blocked = FloatingSheet("[External.xlsx]Choices!$A$1:$A$2");
            check(blocked.Excel != null && blocked.Summary.Contains("核对"),"external references never resolved");
            var malformed = Word("<w:r><w:sym w:font='Wingdings' w:char='d800'/></w:r>");
            check(malformed.Word == WordPreviewState.Partial && malformed.PageImage != null,"malformed symbol is nonfatal");
            var unknown = Word("<w:r><w:rPr><w:rFonts w:ascii='FontNotPresent_52851'/></w:rPr><w:t>Example</w:t></w:r>");
            check(unknown.PageImage != null && unknown.Summary.Contains("字体已替代"), "unavailable font warning");
            byte[] result;
            check(!OfficeEmbeddedFonts.Prepare(new byte[100],"invalid",false,out result),"reject corrupt font key");
            check(!OfficeEmbeddedFonts.Prepare(new byte[100],"",true,out result),"reject invalid font tables");
            Console.WriteLine("Office symbols and form controls: {0} checks passed.",total);
            return total;
        }
    }
}
