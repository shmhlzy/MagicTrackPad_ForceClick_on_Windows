using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Threading;
using System.Windows;
using System.Windows.Media;
using System.Xml;
using X = TrackpadForceClick.OfficePreviewXml;

namespace TrackpadForceClick
{
    // Static representations only. No macro, OLE activation, formula evaluation or external workbooks.
    internal sealed class ExcelControls
    {
        internal const string FeatureNamespace = "http://schemas.microsoft.com/office/spreadsheetml/2022/featurepropertybag";
        private const int MaxObjects = 64;
        private readonly List<ExcelPreviewRange> lists = new List<ExcelPreviewRange>();
        private readonly List<XmlElement> objects = new List<XmlElement>();
        private readonly Dictionary<string, Shape> shapes = new Dictionary<string, Shape>();
        private readonly PreviewXmlBudget budget = new PreviewXmlBudget(2*1024*1024, 36000);
        private string drawing;
        private bool uncertain;
        internal string SheetName, BookPart;
        internal XmlDocument Book, BookLinks;
        internal bool Any { get { return lists.Count != 0 || shapes.Count != 0 || uncertain; } }

        // xfComplement.i indexes the mapper, not the table of feature bags.
        internal static HashSet<int> CheckboxIds(XmlDocument doc)
        {
            var ids = new HashSet<int>();
            if (doc == null || doc.DocumentElement == null || doc.DocumentElement.NamespaceURI != FeatureNamespace) return ids;
            var bags = X.Children(doc.DocumentElement,"bag").Take(4096).ToArray();
            var map = bags.FirstOrDefault(b => b.GetAttribute("type") == "XFComplements" &&
                b.GetAttribute("extRef") == "XFComplementsMapperExtRef");
            var array = X.Children(map,"a").FirstOrDefault(a => a.GetAttribute("k") == "MappedFeaturePropertyBags");
            var controls = new HashSet<int>();
            var complements = new HashSet<int>();
            for (int i=0; i<bags.Length; ++i)
            {
                if (bags[i].GetAttribute("type") != "XFControls") continue;
                int id = Ref(bags[i],"CellControl");
                if (id >= 0 && id < bags.Length && bags[id].GetAttribute("type") == "Checkbox") controls.Add(i);
            }
            for (int i=0; i<bags.Length; ++i)
                if (bags[i].GetAttribute("type") == "XFComplement" && controls.Contains(Ref(bags[i],"XFControls")))
                    complements.Add(i);
            int index = 0;
            foreach (var key in X.Children(array,"bagId").Take(4096))
            {
                if (complements.Contains(X.Integer(key.InnerText,-1))) ids.Add(index);
                ++index;
            }
            return ids;
        }

        private static int Ref(XmlElement owner, string key)
        {
            var value = X.Children(owner,"bagId").FirstOrDefault(n => n.GetAttribute("k") == key);
            return value == null ? -1 : X.Integer(value.InnerText,-1);
        }

        private static string Text(XmlElement root, string key)
        {
            var child = X.Child(root,key);
            return child == null ? "" : child.InnerText.Trim();
        }

        internal void Read(XmlReader reader, CancellationToken token)
        {
            string name = reader.LocalName;
            if (name == "oleObject") { uncertain = true; return; }
            if (name == "legacyDrawing")
            {
                drawing = reader.GetAttribute("r:id") ?? reader.GetAttribute("id","http://schemas.openxmlformats.org/officeDocument/2006/relationships") ??
                    reader.GetAttribute("id","http://purl.oclc.org/ooxml/officeDocument/relationships");
                return;
            }
            if (name != "dataValidation" && name != "control") return;
            if (name == "dataValidation")
            {
                if (reader.GetAttribute("type") != "list" || reader.GetAttribute("showDropDown") == "1" ||
                    reader.GetAttribute("showDropDown") == "true") return;
                string address = reader.GetAttribute("sqref");
                if (address != null) { AddList(address); return; }
            }
            if (objects.Count >= MaxObjects || lists.Count >= 512) { uncertain = true; return; }
            try
            {
                var element = budget.ReadElement(reader, token);
                if (name == "dataValidation") AddList(Text(element,"sqref"));
                else objects.Add(element);
            }
            catch (InvalidDataException) { uncertain = true; }
        }

        private void AddList(string refs)
        {
            if (refs.Length > 8192 || lists.Count >= 512) { uncertain = true; return; }
            foreach (var area in refs.Split((char[])null,StringSplitOptions.RemoveEmptyEntries))
            {
                ExcelPreviewRange range;
                if (lists.Count >= 512) break;
                if (Range(area,out range) && range.Left < ExcelWorksheetLayout.ColumnLimit) lists.Add(range);
            }
        }

        private bool Range(string reference, out ExcelPreviewRange range)
        {
            range = new ExcelPreviewRange();
            if (string.IsNullOrWhiteSpace(reference) || reference.Length > 256) return false;
            int bang = reference.LastIndexOf('!');
            if (bang >= 0)
            {
                string sheet = reference.Substring(0,bang).Trim('\'').Replace("''","'");
                if (!string.Equals(sheet,SheetName,StringComparison.OrdinalIgnoreCase)) return false;
                reference = reference.Substring(bang+1);
            }
            string[] pair = reference.Replace("$","").Split(':');
            return pair.Length <= 2 &&
                ExcelWorksheetLayout.TryAddress(pair[0],out range.Top,out range.Left) &&
                ExcelWorksheetLayout.TryAddress(pair[pair.Length-1],out range.Bottom,out range.Right) &&
                range.Bottom >= range.Top && range.Right >= range.Left;
        }

        internal bool HasList(int row, int col)
        {
            foreach (var r in lists)
                if (row>=r.Top && row<=r.Bottom && col>=r.Left && col<=r.Right) return true;
            return false;
        }

        private sealed class Shape
        {
            internal bool List;
            internal int[] Anchor;
            internal string Caption, Source, Linked, Value;
            internal int Selection = -1, Check = -1, Shared = -1;
        }

        internal void Load(ZipArchive archive, string path, ExcelWorksheetLayout layout, CancellationToken token,
            ref int rows, ref int columns)
        {
            if (drawing != null || objects.Count > 0)
            {
                var rels = LocalPreviewOffice.ReadOptionalMetadata(archive,LocalPreviewOffice.RelationshipsPath(path),token);
                if (drawing != null)
                {
                    var part = LocalPreviewOffice.FindTarget(rels,path,drawing,"vmlDrawing");
                    var xml = ControlPart(archive,part,token);
                    if (xml != null)
                        foreach (XmlElement shape in xml.GetElementsByTagName("shape","*"))
                        {
                            if (shapes.Count >= MaxObjects) { uncertain = true; break; }
                            token.ThrowIfCancellationRequested();
                            ReadShape(shape);
                        }
                }
                foreach (var item in objects)
                {
                    var part = LocalPreviewOffice.FindTarget(rels,path,LocalPreviewOffice.GetRelationshipId(item),"ctrlProp");
                    var xml = ControlPart(archive,part,token);
                    if (xml != null) ReadProperties(item,xml.DocumentElement);
                    else if (!shapes.ContainsKey(X.Attribute(item,"shapeId"))) uncertain = true;
                }
            }
            int first = layout.FirstRow;
            foreach (var shape in shapes.Values)
            {
                var a = shape.Anchor;
                if (a == null || a[0] >= ExcelWorksheetLayout.ColumnLimit || a[2] < first ||
                    a[2] >= first+ExcelWorksheetLayout.RowLimit) continue;
                rows = Math.Max(rows, Math.Min(ExcelWorksheetLayout.RowLimit,a[6]-first+1));
                columns = Math.Max(columns, Math.Min(ExcelWorksheetLayout.ColumnLimit,a[4]+1));
            }
            foreach (var list in lists)
            {
                if (list.Top < first || list.Top >= first+ExcelWorksheetLayout.RowLimit) continue;
                // Whole-column validation must not turn a small sheet into sixty empty rows.
                if (list.Bottom < first+ExcelWorksheetLayout.RowLimit) rows = Math.Max(rows,list.Bottom-first+1);
                columns = Math.Max(columns, Math.Min(ExcelWorksheetLayout.ColumnLimit,list.Right+1));
            }
            layout.Fonts.UnknownControl |= uncertain;
        }

        private XmlDocument ControlPart(ZipArchive archive, string path, CancellationToken token)
        {
            var entry = LocalPreviewOffice.Part(archive,path);
            if (entry == null) return null;
            try { return budget.Read(entry,1024*1024,token); }
            catch (InvalidDataException) { uncertain = true; }
            catch (IOException) { uncertain = true; }
            catch (XmlException) { uncertain = true; }
            return null;
        }

        private static int State(string value)
        {
            switch (value.ToLowerInvariant())
            {
                case "1": case "checked": case "true": return 1;
                case "0": case "unchecked": case "false": return 0;
                case "2": case "mixed": return 2;
                default: return -1;
            }
        }

        private static bool Valid(int[] a)
        {
            if (a.Length != 8 || a.Any(v => v < 0 || v > 1048576)) return false;
            return a[4] >= a[0] && a[6] >= a[2];
        }

        private void ReadShape(XmlElement shape)
        {
            var data = X.Child(shape,"ClientData");
            string type = X.Attribute(data,"ObjectType").ToLowerInvariant();
            if (type != "checkbox" && type != "drop" && type != "dropdown") return;
            string key = X.Attribute(shape,"id");
            if (key.StartsWith("_x0000_s",StringComparison.Ordinal)) key = key.Substring(8);
            if (key.Length == 0) key = "shape"+shapes.Count;
            string anchor = Text(data,"Anchor");
            if (anchor.Length > 128) { uncertain = true; return; }
            var coords = anchor.Split(',').Select(s => X.Integer(s.Trim(),-1)).ToArray();
            if (!Valid(coords)) { uncertain = true; return; }
            shapes[key] = new Shape {
                Anchor = coords, Caption = Text(shape,"textbox"), List = type != "checkbox",
                Check = X.Child(data,"Checked") == null && string.IsNullOrEmpty(Text(data,"FmlaLink")) ?
                    0 : State(Text(data,"Checked")), Selection = X.Integer(Text(data,"Sel"),-1),
                Source = Text(data,"FmlaRange"), Linked = Text(data,"FmlaLink")
            };
        }

        private void ReadProperties(XmlElement item, XmlElement props)
        {
            string type = X.Attribute(props,"objectType").ToLowerInvariant();
            if (type != "checkbox" && type != "drop" && type != "dropdown") { uncertain = true; return; }
            string key = X.Attribute(item,"shapeId");
            Shape shape;
            if (!shapes.TryGetValue(key,out shape)) shape = new Shape();
            var anchor = X.Child(X.Child(item,"controlPr"),"anchor");
            var from = X.Child(anchor,"from");
            var to = X.Child(anchor,"to");
            if (from != null && to != null)
            {
                int[] coords = new int[8];
                int index=0;
                foreach (var node in new[]{from,to})
                {
                    coords[index++] = X.Integer(Text(node,"col"),-1);
                    coords[index++] = X.Integer(Text(node,"colOff"))/9525;
                    coords[index++] = X.Integer(Text(node,"row"),-1);
                    coords[index++] = X.Integer(Text(node,"rowOff"))/9525;
                }
                if (Valid(coords)) shape.Anchor = coords;
            }
            if (shape.Anchor == null) { uncertain=true; return; }
            shape.List = type != "checkbox";
            if (props.HasAttribute("checked")) shape.Check = State(props.GetAttribute("checked"));
            else if (!shape.List && !shapes.ContainsKey(key) && !props.HasAttribute("fmlaLink")) shape.Check = 0;
            if (props.HasAttribute("sel")) shape.Selection = X.Integer(props.GetAttribute("sel"),-1);
            if (props.HasAttribute("fmlaRange")) shape.Source = props.GetAttribute("fmlaRange");
            if (props.HasAttribute("fmlaLink")) shape.Linked = props.GetAttribute("fmlaLink");
            var items = X.Child(props,"itemLst");
            if (shape.List && items != null && shape.Selection > 0 && shape.Selection <= 4096)
            {
                var itemAt = X.Children(items,"item").Skip(shape.Selection-1).FirstOrDefault();
                if (itemAt != null) shape.Value = X.Attribute(itemAt,"val");
            }
            shapes[key] = shape;
        }

        // Resolve only the selected label, never evaluate a workbook formula or fetch another file.
        internal void ReadListSources(ZipArchive archive, string current, int first, int rows, int columns,
            HashSet<int> shared, CancellationToken token)
        {
            if (shapes.Count==0) return;
            var targets = new Dictionary<string, Dictionary<long,List<Shape>>>(StringComparer.OrdinalIgnoreCase);
            foreach (var shape in shapes.Values)
            {
                if (!shape.List || shape.Selection <= 0 || shape.Selection > 1048576 ||
                    !string.IsNullOrEmpty(shape.Value) || string.IsNullOrEmpty(shape.Source) || shape.Source.Length > 256) continue;
                string part = current, range = shape.Source.TrimStart('=');
                int bang = range.LastIndexOf('!');
                if (bang >= 0)
                {
                    string sourceSheet=range.Substring(0,bang).Trim('\'').Replace("''","'");
                    range = range.Substring(bang+1);
                    if (!string.Equals(sourceSheet,SheetName,StringComparison.OrdinalIgnoreCase))
                    {
                        if (Book == null || sourceSheet.IndexOfAny(new[]{'[',']',':','/','\\'}) >= 0) continue;
                        var sheets = X.Child(Book.DocumentElement,"sheets");
                        var match = X.Children(sheets,"sheet").Take(512).FirstOrDefault(sh =>
                            string.Equals(sh.GetAttribute("name"),sourceSheet,StringComparison.OrdinalIgnoreCase));
                        if (match == null) continue;
                        part = LocalPreviewOffice.FindTarget(BookLinks,BookPart,LocalPreviewOffice.GetRelationshipId(match),"worksheet");
                        if (part == null) continue;
                    }
                }
                ExcelPreviewRange r;
                if (!Range(range,out r) || (r.Top != r.Bottom && r.Left != r.Right)) continue;
                int row = r.Top + (r.Top == r.Bottom ? 0 : shape.Selection-1);
                int col = r.Left + (r.Top == r.Bottom ? shape.Selection-1 : 0);
                if (row > r.Bottom || col > r.Right ||
                    (part == current && row >= first && row-first < rows && col < columns)) continue;
                Dictionary<long,List<Shape>> wanted;
                if (!targets.TryGetValue(part,out wanted))
                {
                    if (targets.Count >= 3) continue;
                    targets.Add(part,wanted = new Dictionary<long,List<Shape>>());
                }
                long key = (long)row*16384+col;
                List<Shape> readers;
                if (!wanted.TryGetValue(key,out readers)) wanted.Add(key,readers=new List<Shape>());
                readers.Add(shape);
            }
            foreach (var request in targets)
            {
                var entry = LocalPreviewOffice.Part(archive,request.Key);
                if (entry == null) continue;
                try
                {
                    LocalPreviewOffice.ReadPrefix(entry,token,reader => {
                        while (request.Value.Count != 0 && reader.Read())
                        {
                            if (reader.NodeType != XmlNodeType.Element || reader.LocalName != "c") continue;
                            token.ThrowIfCancellationRequested();
                            int row,col;
                            var address = reader.GetAttribute("r");
                            if (string.IsNullOrEmpty(address) || !ExcelWorksheetLayout.TryAddress(address,out row,out col)) continue;
                            long id = (long)row*16384+col;
                            List<Shape> consumers;
                            if (!request.Value.TryGetValue(id,out consumers)) continue;
                            string type = reader.GetAttribute("t");
                            var text = new System.Text.StringBuilder();
                            using (var cell=reader.ReadSubtree())
                            {
                                while (text.Length<240 && cell.Read())
                                    if (cell.NodeType == XmlNodeType.Element &&
                                        (cell.LocalName=="v" || (type=="inlineStr" && cell.LocalName=="t")))
                                        LocalPreviewOffice.AppendValue(cell,text,240);
                            }
                            foreach (var shape in consumers)
                            {
                                if (type=="s")
                                {
                                    shape.Shared=X.Integer(text.ToString(),-1);
                                    if (shape.Shared>=0) shared.Add(shape.Shared);
                                }
                                else if (text.Length>0 && type!="e") shape.Value=text.ToString();
                            }
                            request.Value.Remove(id);
                        }
                    },512*1024);
                }
                catch (InvalidDataException) { uncertain=true; }
                catch (XmlException) { uncertain=true; }
                catch (IOException) { uncertain=true; }
            }
        }

        internal void ResolveLabels(Dictionary<int,ExcelPreviewCell> strings)
        {
            foreach(var shape in shapes.Values)
            {
                ExcelPreviewCell label;
                if (shape.Shared>=0 && strings.TryGetValue(shape.Shared,out label)) shape.Value=label.Value;
            }
        }

        private string Lookup(string[][] values, int first, string address, int index)
        {
            ExcelPreviewRange r;
            if (index <= 0 || index > 1048576 || !Range(address,out r)) return null;
            int row = r.Top + (r.Top == r.Bottom ? 0 : index-1);
            int col = r.Left + (r.Top == r.Bottom ? index-1 : 0);
            if (row > r.Bottom || col > r.Right || row < first || row-first >= values.Length ||
                col >= values[0].Length || (r.Top != r.Bottom && r.Left != r.Right)) return null;
            return values[row-first][col];
        }

        internal void Draw(DrawingContext dc, double[] x, double[] y, int first, string[][] values, OfficeFonts fonts)
        {
            fonts.UnknownControl |= uncertain;
            foreach (var shape in shapes.Values)
            {
                int[] a = shape.Anchor;
                if (a[0]>=x.Length-1 || a[2]<first || a[2]-first>=y.Length-1) continue;
                double left=x[a[0]]+a[1], top=y[a[2]-first]+a[3];
                double right=Math.Min(x.Last(),x[Math.Min(x.Length-1,a[4])]+a[5]);
                double bottom=Math.Min(y.Last(),y[Math.Min(y.Length-1,a[6]-first)]+a[7]);
                if (right-left < 8 || bottom-top < 6) { fonts.UnknownControl = true; continue; }
                var box = new Rect(left,top,right-left,bottom-top);
                string linked = Lookup(values,first,shape.Linked,1);
                string label;
                // Suppress fragments of a cell value visible just around a nearly cell-sized control.
                // The actual value remains available to selection and copy.
                if (a[0] == a[4] && a[2] == a[6])
                {
                    double w=x[a[0]+1]-x[a[0]], h=y[a[2]-first+1]-y[a[2]-first];
                    if (w>3 && h>3 && box.Width>=w*.64 && box.Height>=h*.52 &&
                        a[1]<=w*.15 && a[3]<=h*.25)
                        dc.DrawRectangle(Brushes.White,null,new Rect(x[a[0]]+1,y[a[2]-first]+1,w-2,h-2));
                }
                dc.PushClip(new RectangleGeometry(box));
                dc.DrawRectangle(Brushes.White,null,box);
                if (shape.List)
                {
                    int selected = shape.Selection >= 0 ? shape.Selection : X.Integer(linked,-1);
                    label = selected == 0 ? "" : shape.Value ?? Lookup(values,first,shape.Source,selected);
                    if (label == null) { label = "选项待核对"; fonts.UnknownControl = true; }
                    dc.DrawRectangle(null,new Pen(Brushes.SlateGray,1),box);
                    box.Width -= DrawArrow(dc,box);
                }
                else
                {
                    int state = shape.Check == -1 ? State(linked ?? "") : shape.Check;
                    if (state < 0) fonts.UnknownControl=true;
                    double width = Math.Min(22,box.Width);
                    DrawCheck(dc, new Rect(left,top,width,box.Height),state);
                    box.X += width; box.Width -= width;
                    label = shape.Caption;
                }
                if (!string.IsNullOrEmpty(label) && box.Width > 6)
                {
                    var ft = new FormattedText(label.Substring(0,Math.Min(240,label.Length)),CultureInfo.CurrentCulture,
                        FlowDirection.LeftToRight,new Typeface("Microsoft YaHei UI"),Math.Min(14,box.Height*.72),Brushes.Black,1)
                        { MaxTextWidth = Math.Max(1,box.Width-5), MaxLineCount = 1, Trimming = TextTrimming.CharacterEllipsis };
                    dc.DrawText(ft,new Point(box.Left+3,box.Top+Math.Max(0,(box.Height-ft.Height)/2)));
                }
                dc.Pop();
            }
        }

        internal static void DrawCheck(DrawingContext dc, Rect box, int state)
        {
            double size = Math.Min(17,Math.Min(box.Height-3,box.Width-3));
            if (size < 4) return;
            double x = Math.Round(box.X+(box.Width-size)/2)+.5, y = Math.Round(box.Y+(box.Height-size)/2)+.5;
            var accent = X.Brush(Color.FromRgb(20,115,82));
            dc.DrawRoundedRectangle(state > 0 ? accent : Brushes.White,new Pen(state > 0 ? accent : Brushes.SlateGray,1.25),
                new Rect(x,y,size,size),2.2,2.2);
            var pen = new Pen(Brushes.White,Math.Max(1.4,size*.13)) { StartLineCap=PenLineCap.Round,EndLineCap=PenLineCap.Round };
            if (state == 1)
            {
                var mid = new Point(x+size*.42,y+size*.72);
                dc.DrawLine(pen,new Point(x+size*.2,y+size*.49),mid);
                dc.DrawLine(pen,mid,new Point(x+size*.81,y+size*.28));
            }
            else if (state == 2) dc.DrawLine(pen,new Point(x+size*.2,y+size*.5),new Point(x+size*.8,y+size*.5));
            else if (state < 0)
                dc.DrawText(new FormattedText("?", CultureInfo.InvariantCulture,FlowDirection.LeftToRight,
                    new Typeface("Segoe UI"),size*.8,Brushes.DarkOrange,1),new Point(x+size*.3,y));
        }

        internal static double DrawArrow(DrawingContext dc, Rect box)
        {
            double width = Math.Min(20,Math.Min(box.Height,box.Width*.45));
            double x = box.Right-width/2, y=box.Top+box.Height/2;
            var line = new Pen(Brushes.SlateGray,1.5);
            double h = Math.Min(4,width*.23);
            dc.DrawLine(line,new Point(x-h,y-h*.45),new Point(x,y+h*.55));
            dc.DrawLine(line,new Point(x,y+h*.55),new Point(x+h,y-h*.45));
            return width;
        }
    }
}
