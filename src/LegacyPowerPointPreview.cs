using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using B = TrackpadForceClick.LegacyBytes;
using X = TrackpadForceClick.OfficePreviewXml;
using PixelSize = System.Drawing.Size;

namespace TrackpadForceClick
{
    // MS-PPT and MS-ODRAW. Resolve the live document and slide via the edit
    // chain, then draw the first slide's passive OfficeArt and text.
    internal sealed class LegacyPowerPointPreview
    {
        private const int Document = 1000, DocumentAtom = 1001, Slide = 1006, SlideAtom = 1007, SlidePersist = 1011;
        private const int DrawingGroup = 1035, Drawing = 1036, ColorScheme = 2032, FontEntity = 4023;
        private const int TextHeader = 3999, TextChars = 4000, TextStyle = 4001, TextBytes = 4008, OutlineRef = 3998;
        private const int SlideList = 4080, UserEdit = 4085, CurrentUser = 4086, PersistDirectory = 6002;
        private const int BlipStore = 0xf001, Group = 0xf003, Shape = 0xf004, BlipEntry = 0xf007, GroupRect = 0xf009;
        private const int Sp = 0xf00a, Options = 0xf00b, Textbox = 0xf00d, ChildAnchor = 0xf00f, ClientAnchor = 0xf010;
        private const int TextLimit = 26000;
        private static readonly Encoding Ansi = Encoding.GetEncoding(1252);
        private static readonly CultureInfo Culture = CultureInfo.CurrentCulture;

        private struct Record
        {
            internal byte[] Data;
            internal int Type, Instance, Start, Length;
            internal int End { get { return Start + Length; } }
            internal bool Exists { get { return Data != null; } }
        }

        private sealed class TextBlock
        {
            internal string Value;
            internal int Kind, SourceLength;
            internal Record Style;
        }

        private sealed class TextRun
        {
            internal int Start, End, Font = -1, SymbolFont = -1, Size, Mask, Flags;
            internal Color? Ink;
        }

        private sealed class TextParagraph
        {
            internal int End, Align = -1, BulletFont = -1;
            internal bool Bullet;
            internal char Symbol = '•';
        }

        private sealed class ShapeStyle
        {
            internal Rect Bounds, GroupCoordinates;
            internal int Kind, Flags, ImageId, VerticalAnchor;
            internal double Angle, LineWidth = 1;
            internal bool? Filled, Lined;
            internal Color? Fill, Line;
            internal Record Text;
        }

        private sealed class PropertyCursor
        {
            private readonly Record record;
            internal int At;
            internal int Remaining { get { return record.End - At; } }
            internal PropertyCursor(Record record) { this.record = record; At = record.Start; }
            internal int U16() { Check(2); int result = B.U16(record.Data, At); At += 2; return result; }
            internal int I32() { Check(4); int result = B.I32(record.Data, At); At += 4; return result; }
            internal void Skip(int count) { Check(count); At += count; }
            private void Check(int count) { if (count < 0 || count > Remaining) throw new InvalidDataException(); }
        }

        private readonly CompoundPreviewStorage storage;
        private readonly CancellationToken token;
        private readonly byte[] data;
        private readonly Dictionary<int, int> directory = new Dictionary<int, int>();
        private readonly Dictionary<int, string> fonts = new Dictionary<int, string>();
        private readonly Dictionary<int, BitmapSource> pictures = new Dictionary<int, BitmapSource>();
        private readonly List<Record> blips = new List<Record>();
        private readonly HashSet<TextBlock> drawnText = new HashSet<TextBlock>();
        private Color[] scheme = { Colors.White, Colors.Black, Colors.Gray, Colors.Black,
            Colors.White, Colors.SteelBlue, Colors.DarkOrange, Colors.DarkGreen };
        private List<TextBlock> outline;
        private byte[] pictureStream;
        private bool pictureStreamRead;
        private int remainingShapes = 460, remainingText = TextLimit;
        private double width = 960, height = 720, fallbackY;
        private readonly StringBuilder text = new StringBuilder();

        private LegacyPowerPointPreview(CompoundPreviewStorage storage, CancellationToken token)
        {
            this.storage = storage;
            this.token = token;
            data = storage.Read("PowerPoint Document", 32 * 1024 * 1024, token);
        }

        internal static LocalPreviewContent Read(string path, CompoundPreviewStorage storage, PixelSize? limit, CancellationToken token)
        {
            byte[] current = storage.Read("Current User", 65536, token);
            Record user = At(current, 0, current.Length);
            if (user.Type != CurrentUser || user.Length < 12) throw new InvalidDataException("PowerPoint 当前编辑记录无效。");
            int signature = B.I32(current, user.Start + 4);
            if (signature == unchecked((int)0xf3d1c4df)) throw LocalPreviewLegacyOffice.Password();
            if (signature != unchecked((int)0xe391c05f)) throw new InvalidDataException("PowerPoint 二进制版本超出预览范围。");
            var reader = new LegacyPowerPointPreview(storage, token);
            return reader.ReadFirst(path, B.I32(current, user.Start + 8), limit ?? new PixelSize(1600, 1200));
        }

        private LocalPreviewContent ReadFirst(string path, int newestEdit, PixelSize limit)
        {
            int rootId = ReadDirectory(newestEdit);
            Record doc = Persisted(rootId);
            if (doc.Type != Document) throw new InvalidDataException("PowerPoint 当前文档记录无效。");
            Record size = Child(doc, DocumentAtom);
            if (size.Length >= 8)
            {
                width = X.Clamp(B.I32(data, size.Start) / 6d, 96, 5400);
                height = X.Clamp(B.I32(data, size.Start + 4) / 6d, 96, 5400);
            }
            Record list = Child(doc, SlideList, 0);
            var content = new LocalPreviewContent {
                Kind = LocalPreviewKind.Office, Title = Path.GetFileName(path),
                PowerPoint = PowerPointPreviewState.Partial, Summary = "PowerPoint 97–2003 · 首张幻灯片（部分元素简化）"
            };
            Record first = Child(list, SlidePersist);
            if (first.Length < 16)
            {
                content.Summary = "PowerPoint 97–2003 · 没有幻灯片";
                return content;
            }
            Record slide = Persisted(B.I32(data, first.Start));
            if (slide.Type != Slide) throw new InvalidDataException("PowerPoint 首张幻灯片记录无效。");
            outline = TextGroups(Records(data, first.End, list.End), true);
            Record atom = Child(slide, SlideAtom);
            Record master = atom.Length >= 22 ? FindMaster(doc, B.I32(data, atom.Start + 12)) : new Record();
            int slideFlags = atom.Length >= 22 ? B.U16(data, atom.Start + 20) : 0;
            Record colors = Child((slideFlags & 2) != 0 && master.Exists ? master : slide, ColorScheme);
            if (colors.Length < 32) colors = Child(master, ColorScheme);
            if (colors.Length >= 32)
                for (int i = 0; i < scheme.Length; i++) scheme[i] = Rgb(B.I32(data, colors.Start + 4 * i));
            ReadAssets(doc);
            Color paper = Background((slideFlags & 4) != 0 && master.Exists ? master : slide);
            content.PageImage = Paint(slide, paper, limit);
            content.Text = text.ToString().Trim();
            return content;
        }

        private int ReadDirectory(int position)
        {
            int document = -1;
            for (int edits = 0; edits < 256; edits++)
            {
                token.ThrowIfCancellationRequested();
                Record edit = At(data, position, data.Length);
                if (edit.Type != UserEdit || edit.Length < 28) break;
                int offset = edit.Start;
                if (edits == 0)
                {
                    document = B.I32(data, offset + 16);
                    if (edit.Length >= 32 && B.I32(data, offset + 28) != 0) throw LocalPreviewLegacyOffice.Password();
                }
                Record persist = At(data, B.I32(data, offset + 12), data.Length);
                if (persist.Type != PersistDirectory) throw new InvalidDataException("PowerPoint 保存对象目录无效。");
                for (int at = persist.Start; at <= persist.End - 4;)
                {
                    int entry = B.I32(data, at);
                    int id = entry & 0xfffff, count = (int)((uint)entry >> 20);
                    at += 4;
                    if (count <= 0 || count > (persist.End - at) / 4 || directory.Count > 48000)
                        throw new InvalidDataException("PowerPoint 保存对象条目无效。");
                    for (int i = 0; i < count; i++, at += 4)
                        if (!directory.ContainsKey(id + i)) directory.Add(id + i, B.I32(data, at));
                }
                int previous = B.I32(data, offset + 8);
                if (previous == 0 || previous >= position) break;
                position = previous;
            }
            return document;
        }

        private Record FindMaster(Record doc, int id)
        {
            foreach (Record entry in Children(Child(doc, SlideList, 1)))
            {
                if (entry.Type == SlidePersist && entry.Length >= 16 && B.I32(data, entry.Start + 12) == id)
                    return Persisted(B.I32(data, entry.Start));
            }
            return new Record();
        }

        private Record Persisted(int id)
        {
            int position;
            return directory.TryGetValue(id, out position) ? At(data, position, data.Length) : new Record();
        }

        private void ReadAssets(Record doc)
        {
            Record store = Child(Child(Child(doc, DrawingGroup), 0xf000), BlipStore);
            foreach (Record entry in Children(store))
                if (blips.Count < 4096 && entry.Type == BlipEntry) blips.Add(entry);
            Record collection = Child(Child(doc, 1010), 2005);
            foreach (Record entry in Children(collection))
            {
                if (entry.Type != FontEntity || entry.Length < 64 || fonts.Count >= 256) continue;
                string value = Encoding.Unicode.GetString(data, entry.Start, 64).Split('\0')[0];
                fonts[entry.Instance] = value;
            }
        }

        private Color Background(Record slide)
        {
            Record dg = Child(Child(slide, Drawing), 0xf002);
            foreach (Record entry in Children(dg))
            {
                if (entry.Type != Shape) continue;
                var shape = Describe(entry);
                if ((shape.Flags & 0x400) != 0 && shape.Filled != false && shape.Fill.HasValue)
                    return shape.Fill.Value;
            }
            return scheme[0];
        }

        private BitmapSource Paint(Record slide, Color paper, PixelSize limit)
        {
            double scale = Math.Min(1.55, Math.Min(Math.Max(240, limit.Width) / width, Math.Max(240, limit.Height) / height));
            int w = Math.Max(1, (int)Math.Round(width * scale)), h = Math.Max(1, (int)Math.Round(height * scale));
            var visual = new DrawingVisual();
            fallbackY = height * .1;
            using (DrawingContext draw = visual.RenderOpen())
            {
                var page = new Rect(0, 0, width, height);
                draw.PushTransform(new ScaleTransform(w / width, h / height));
                draw.PushClip(new RectangleGeometry(page));
                draw.DrawRectangle(X.Brush(paper), null, page);
                Record container = Child(Child(slide, Drawing), 0xf002);
                DrawShapes(draw, container, Matrix.Identity, 0);
                foreach (TextBlock block in outline)
                    if (!drawnText.Contains(block)) PaintUnplaced(draw, block);
                draw.Pop();
                draw.Pop();
            }
            token.ThrowIfCancellationRequested();
            var bitmap = new RenderTargetBitmap(w, h, 96, 96, PixelFormats.Pbgra32);
            bitmap.Render(visual);
            bitmap.Freeze();
            return bitmap;
        }

        private void DrawShapes(DrawingContext draw, Record container, Matrix matrix, int depth)
        {
            if (remainingShapes <= 0 || depth > 12) return;
            if (container.Type == Group)
            {
                ShapeStyle group = Describe(Child(container, Shape));
                if (!group.Bounds.IsEmpty && !group.GroupCoordinates.IsEmpty && group.GroupCoordinates.Width > 0 && group.GroupCoordinates.Height > 0)
                {
                    Rect local = group.GroupCoordinates, destination = group.Bounds;
                    double x = destination.Width / local.Width, y = destination.Height / local.Height;
                    var transform = new Matrix(x, 0, 0, y, destination.X - local.X * x, destination.Y - local.Y * y);
                    transform.Append(matrix);
                    matrix = transform;
                }
            }
            foreach (Record record in Children(container))
            {
                token.ThrowIfCancellationRequested();
                if (remainingShapes-- <= 0) return;
                if (record.Type == Group) { DrawShapes(draw, record, matrix, depth + 1); continue; }
                if (record.Type != Shape) continue;
                ShapeStyle shape = Describe(record);
                if ((shape.Flags & 0x40d) != 0) continue;
                if (!shape.Bounds.IsEmpty)
                {
                    Point first = matrix.Transform(shape.Bounds.TopLeft), last = matrix.Transform(shape.Bounds.BottomRight);
                    if (!(Math.Abs(first.X) <= 40000 && Math.Abs(first.Y) <= 40000 &&
                          Math.Abs(last.X) <= 40000 && Math.Abs(last.Y) <= 40000)) continue;
                    shape.Bounds = new Rect(first, last);
                }
                PaintShape(draw, shape);
            }
        }

        private ShapeStyle Describe(Record record)
        {
            var style = new ShapeStyle { Bounds = Rect.Empty, GroupCoordinates = Rect.Empty };
            Record sp = Child(record, Sp);
            if (sp.Length >= 8) { style.Kind = sp.Instance; style.Flags = B.I32(data, sp.Start + 4); }
            Record anchor = Child(record, ClientAnchor);
            if (anchor.Length == 8)
                style.Bounds = Bounds((short)B.U16(data, anchor.Start + 2), (short)B.U16(data, anchor.Start),
                    (short)B.U16(data, anchor.Start + 4), (short)B.U16(data, anchor.Start + 6));
            else if (anchor.Length == 16)
                style.Bounds = Bounds(B.I32(data, anchor.Start + 4), B.I32(data, anchor.Start),
                    B.I32(data, anchor.Start + 8), B.I32(data, anchor.Start + 12));
            else if (!anchor.Exists)
            {
                Record child = Child(record, ChildAnchor);
                if (child.Length == 16) style.Bounds = WideBounds(child);
            }
            Record local = Child(record, GroupRect);
            if (local.Length == 16) style.GroupCoordinates = WideBounds(local);
            style.Text = Child(record, Textbox);
            Record opt = Child(record, Options);
            for (int i = 0; i < Math.Min(opt.Instance, opt.Length / 6); i++)
            {
                int at = opt.Start + i * 6;
                int key = B.U16(data, at);
                if ((key & 0x8000) != 0) continue;
                int value = B.I32(data, at + 2);
                switch (key & 0x3fff)
                {
                    case 4: style.Angle = value / 65536d; break;
                    case 135: style.VerticalAnchor = value; break;
                    case 260: style.ImageId = value; break;
                    case 385: style.Fill = ShapeColor(value); break;
                    case 447: if ((value & 0x00100000) != 0) style.Filled = (value & 0x10) != 0; break;
                    case 448: style.Line = ShapeColor(value); break;
                    case 459: style.LineWidth = X.Clamp(value / 9525d, .35, 24); break;
                    case 511: if ((value & 0x00080000) != 0) style.Lined = (value & 8) != 0; break;
                }
            }
            return style;
        }

        private Rect WideBounds(Record record)
        {
            return Bounds(B.I32(data, record.Start), B.I32(data, record.Start + 4), B.I32(data, record.Start + 8), B.I32(data, record.Start + 12));
        }

        private static Rect Bounds(int left, int top, int right, int bottom)
        {
            return new Rect(new Point(left / 6d, top / 6d), new Point(right / 6d, bottom / 6d));
        }

        private void PaintShape(DrawingContext draw, ShapeStyle shape)
        {
            List<TextBlock> blocks = null;
            if (shape.Text.Exists)
            {
                Record reference = Child(shape.Text, OutlineRef);
                if (reference.Length == 4)
                {
                    int index = B.I32(data, reference.Start);
                    if (index >= 0 && index < outline.Count) blocks = new List<TextBlock> { outline[index] };
                }
                if (blocks == null) blocks = TextGroups(Children(shape.Text), false);
            }
            Rect box = shape.Bounds;
            if (box.IsEmpty)
            {
                if (blocks != null) foreach (TextBlock block in blocks) PaintUnplaced(draw, block);
                return;
            }
            if (shape.Angle != 0) draw.PushTransform(new RotateTransform(shape.Angle % 360, box.Left + box.Width / 2, box.Top + box.Height / 2));
            if (shape.ImageId != 0)
            {
                BitmapSource image = Image(shape.ImageId);
                if (image != null) draw.DrawImage(image, box);
            }
            Brush fill = null;
            if (shape.Filled != false && shape.Fill.HasValue) fill = X.Brush(shape.Fill.Value);
            Pen line = null;
            if (shape.Lined != false && (shape.Line.HasValue || shape.Kind == 20 || shape.Lined == true))
                line = new Pen(X.Brush(shape.Line ?? scheme[1]), shape.LineWidth);
            if (fill != null || line != null)
            {
                if (shape.Kind == 20)
                {
                    if (line != null) draw.DrawLine(line, box.TopLeft, box.BottomRight);
                }
                else if (shape.Kind == 3) draw.DrawEllipse(fill, line,
                    new Point(box.X + box.Width / 2, box.Y + box.Height / 2), box.Width / 2, box.Height / 2);
                else if (shape.Kind == 2) draw.DrawRoundedRectangle(fill, line, box, box.Height / 7, box.Height / 7);
                else if (shape.ImageId == 0) draw.DrawRectangle(fill, line, box);
            }
            if (blocks != null && box.Width >= 6 && box.Height >= 6)
                foreach (TextBlock block in blocks) PaintText(draw, box, block, shape.VerticalAnchor);
            if (shape.Angle != 0) draw.Pop();
        }

        private void PaintUnplaced(DrawingContext draw, TextBlock block)
        {
            if (drawnText.Contains(block) || string.IsNullOrWhiteSpace(block.Value) || fallbackY >= height * .93) return;
            double available = Math.Max(8, height * .96 - fallbackY);
            double max = Math.Min(available, height * .42);
            double size = PaintText(draw, new Rect(width * .08, fallbackY, width * .84, max), block, 0);
            fallbackY += Math.Max(18, size + height * .025);
        }

        private double PaintText(DrawingContext draw, Rect box, TextBlock block, int anchor)
        {
            if (!drawnText.Add(block) || string.IsNullOrWhiteSpace(block.Value)) return 0;
            int characterCount = Math.Min(block.Value.Length, TextLimit - text.Length - Environment.NewLine.Length);
            if (characterCount <= 0) return 0;
            if (characterCount < block.Value.Length && char.IsHighSurrogate(block.Value[characterCount - 1])) characterCount--;
            if (characterCount == 0) return 0;
            text.AppendLine(block.Value.Substring(0, characterCount).Replace('\r', '\n').Replace('\v', '\n'));
            var paragraphs = new List<TextParagraph>();
            var runs = new List<TextRun>();
            ReadTextStyles(block, paragraphs, runs);
            bool title = block.Kind == 0 || block.Kind == 5;
            double defaultSize = X.Clamp(height / (title ? 13 : 23), 12, 56);
            var lines = new List<FormattedText>();
            double total = 0;
            int start = 0, paragraphIndex = 0;
            while (start < characterCount && total < box.Height && lines.Count < 80)
            {
                token.ThrowIfCancellationRequested();
                int end = block.Value.IndexOf('\r', start, characterCount - start);
                if (end < 0) end = characterCount;
                while (paragraphIndex < paragraphs.Count && paragraphs[paragraphIndex].End <= start) paragraphIndex++;
                TextParagraph style = paragraphIndex < paragraphs.Count ? paragraphs[paragraphIndex] : null;
                string prefix = style != null && style.Bullet ? style.Symbol + "  " : string.Empty;
                string value = prefix + block.Value.Substring(start, end - start).Replace('\v', '\n');
                if (value.Length == 0) value = " ";
                var line = new FormattedText(value, Culture, FlowDirection.LeftToRight,
                    new Typeface(X.Font("Arial"), FontStyles.Normal, title ? FontWeights.Bold : FontWeights.Normal, FontStretches.Normal),
                    defaultSize, X.Brush(scheme[1]), 1);
                string bulletFont;
                if (prefix.Length != 0 && fonts.TryGetValue(style.BulletFont, out bulletFont))
                    line.SetFontFamily(X.Font(bulletFont),0,1);
                line.MaxTextWidth = Math.Max(1, box.Width - 12);
                line.TextAlignment = style != null && style.Align == 1 || (style == null || style.Align < 0) && (block.Kind == 5 || block.Kind == 6)
                    ? TextAlignment.Center : style != null && style.Align == 2 ? TextAlignment.Right : TextAlignment.Left;
                foreach (TextRun run in runs)
                {
                    int from = Math.Max(run.Start, start), to = Math.Min(run.End, end);
                    if (to <= from) continue;
                    int offset = from - start + prefix.Length, length = to - from;
                    string font;
                    if (run.Size > 0) line.SetFontSize(X.Clamp(run.Size * 4d / 3, 5, 180), offset, length);
                    if (fonts.TryGetValue(run.Font, out font)) line.SetFontFamily(X.Font(font), offset, length);
                    if (fonts.TryGetValue(run.SymbolFont, out font))
                    {
                        var family = X.Font(font);
                        for (int z=offset; z<offset+length; ++z)
                            if (OfficeFonts.IsPrivate(value[z]) || (length == 1 && value[z] <= 255))
                                line.SetFontFamily(family,z,1);
                    }
                    if (run.Ink.HasValue) line.SetForegroundBrush(X.Brush(run.Ink.Value), offset, length);
                    if ((run.Mask & 1) != 0) line.SetFontWeight((run.Flags & 1) != 0 ? FontWeights.Bold : FontWeights.Normal, offset, length);
                    if ((run.Mask & 2) != 0) line.SetFontStyle((run.Flags & 2) != 0 ? FontStyles.Italic : FontStyles.Normal, offset, length);
                    if ((run.Mask & 4) != 0 && (run.Flags & 4) != 0) line.SetTextDecorations(TextDecorations.Underline, offset, length);
                }
                lines.Add(line);
                total += line.Height;
                start = end + 1;
            }
            double spare = Math.Max(0, box.Height - total);
            double y = box.Y + (anchor == 1 || anchor == 4 ? spare / 2 : anchor == 2 || anchor == 5 ? spare : 2);
            draw.PushClip(new RectangleGeometry(box));
            foreach (FormattedText line in lines)
            {
                draw.DrawText(line, new Point(box.X + 6, y));
                y += line.Height;
            }
            draw.Pop();
            return total;
        }

        private List<TextBlock> TextGroups(IEnumerable<Record> records, bool stopAtSlide)
        {
            var blocks = new List<TextBlock>();
            TextBlock current = null;
            foreach (Record entry in records)
            {
                token.ThrowIfCancellationRequested();
                if (stopAtSlide && entry.Type == SlidePersist) break;
                if (entry.Type == TextHeader && entry.Length == 4 && blocks.Count < 160)
                {
                    current = new TextBlock { Kind = B.I32(data, entry.Start) };
                    blocks.Add(current);
                }
                else if (current != null && (entry.Type == TextChars || entry.Type == TextBytes) && remainingText > 0)
                {
                    bool wide = entry.Type == TextChars;
                    current.SourceLength = wide ? entry.Length / 2 : entry.Length;
                    int count = Math.Min(Math.Min(6000, remainingText), current.SourceLength);
                    current.Value = (wide ? Encoding.Unicode : Ansi).GetString(data, entry.Start, count * (wide ? 2 : 1)).TrimEnd('\0');
                    remainingText -= count;
                }
                else if (current != null && entry.Type == TextStyle) current.Style = entry;
            }
            return blocks;
        }

        private void ReadTextStyles(TextBlock block, List<TextParagraph> paragraphs, List<TextRun> runs)
        {
            if (!block.Style.Exists) return;
            var cursor = new PropertyCursor(block.Style);
            int cap = block.SourceLength + 1;
            try
            {
                int end = 0;
                while (end < cap && cursor.Remaining >= 10 && paragraphs.Count < 160)
                {
                    int count = cursor.I32();
                    if (count <= 0 || count > cap - end) return;
                    end += count;
                    cursor.Skip(2); // indentation level
                    int mask = cursor.I32();
                    var paragraph = new TextParagraph { End = end };
                    if ((mask & 15) != 0) paragraph.Bullet = (cursor.U16() & 1) != 0;
                    if ((mask & 0x80) != 0)
                    {
                        char symbol = (char)cursor.U16();
                        if (symbol >= 32 && !char.IsSurrogate(symbol)) paragraph.Symbol = symbol;
                    }
                    if ((mask & 0x10) != 0) paragraph.BulletFont = cursor.U16();
                    if ((mask & 0x40) != 0) cursor.Skip(2);
                    if ((mask & 0x20) != 0) cursor.Skip(4);
                    if ((mask & 0x800) != 0) paragraph.Align = cursor.U16();
                    int shorts = mask & (0x1000 | 0x2000 | 0x4000 | 0x100 | 0x400 | 0x8000);
                    while (shorts != 0) { cursor.Skip(2); shorts &= shorts - 1; }
                    if ((mask & 0x100000) != 0) cursor.Skip(cursor.U16() * 4);
                    if ((mask & 0x10000) != 0) cursor.Skip(2);
                    if ((mask & 0x0e0000) != 0) cursor.Skip(2);
                    if ((mask & 0x200000) != 0) cursor.Skip(2);
                    paragraphs.Add(paragraph);
                }
                if (end < cap) return;
                int start = 0;
                while (start < cap && cursor.Remaining >= 8 && runs.Count < 260)
                {
                    int count = cursor.I32(), mask = cursor.I32();
                    if (count <= 0 || count > cap - start) return;
                    var run = new TextRun { Start = start, End = start + count, Mask = mask };
                    if ((mask & 0xffff) != 0) run.Flags = cursor.U16();
                    if ((mask & 0x10000) != 0) run.Font = cursor.U16();
                    if ((mask & 0x200000) != 0) cursor.Skip(2);
                    if ((mask & 0x400000) != 0) cursor.Skip(2);
                    if ((mask & 0x800000) != 0) run.SymbolFont = cursor.U16();
                    if ((mask & 0x20000) != 0) run.Size = cursor.U16();
                    if ((mask & 0x40000) != 0) run.Ink = TextColor(cursor.I32());
                    if ((mask & 0x80000) != 0) cursor.Skip(2);
                    runs.Add(run);
                    start += count;
                }
            }
            catch (InvalidDataException) { /* A styled prefix can still be drawn. */ }
        }

        private BitmapSource Image(int id)
        {
            BitmapSource output;
            if (id < 1 || id > blips.Count) return null;
            if (pictures.TryGetValue(id, out output)) return output;
            if (pictures.Count >= 18) return null;
            Record entry = blips[id - 1];
            if (entry.Length >= 36)
            {
                Record raster = At(data, entry.Start + 36 + data[entry.Start + 33], entry.End);
                if (!raster.Exists)
                {
                    if (!pictureStreamRead)
                    {
                        pictureStreamRead = true;
                        pictureStream = storage.Read("Pictures", 32 * 1024 * 1024, token, true);
                    }
                    if (pictureStream != null) raster = At(pictureStream, B.I32(data, entry.Start + 28), pictureStream.Length);
                }
                if (raster.Type == 0xf01d || raster.Type == 0xf01e || raster.Type == 0xf02a)
                {
                    output = PreviewRaster.Read(raster.Data, raster.Start + 17, raster.Length - 17, 1200) ??
                        PreviewRaster.Read(raster.Data, raster.Start + 33, raster.Length - 33, 1200);
                }
            }
            pictures.Add(id, output);
            return output;
        }

        private Color? ShapeColor(int value)
        {
            if ((value & 0x08000000) != 0) return Scheme(value & 255);
            return (value & unchecked((int)0xff000000)) == 0 ? Rgb(value) : (Color?)null;
        }

        private Color? TextColor(int value)
        {
            int index = (int)((uint)value >> 24);
            return index == 0xfe ? Rgb(value) : Scheme(index);
        }

        private Color? Scheme(int index) { return index >= 0 && index < scheme.Length ? scheme[index] : (Color?)null; }

        private static Color Rgb(int value) { return Color.FromRgb((byte)value, (byte)(value >> 8), (byte)(value >> 16)); }

        private static Record Child(Record parent, int type, int instance = -1)
        {
            foreach (Record child in Children(parent))
                if (child.Type == type && (instance < 0 || child.Instance == instance)) return child;
            return new Record();
        }

        private static IEnumerable<Record> Children(Record record) { return Records(record.Data, record.Start, record.End); }

        private static IEnumerable<Record> Records(byte[] data, int start, int end)
        {
            for (int at = start, count = 0; count < 24000 && at <= end - 8; count++)
            {
                Record child = At(data, at, end);
                if (!child.Exists) yield break;
                yield return child;
                at = child.End;
            }
        }

        private static Record At(byte[] data, int at, int end)
        {
            if (at < 0 || at > end - 8 || !B.Fits(data, at, 8)) return new Record();
            int length = B.I32(data, at + 4);
            if (length < 0 || length > end - at - 8) return new Record();
            return new Record {
                Data = data, Start = at + 8, Length = length, Type = B.U16(data, at + 2), Instance = B.U16(data, at) >> 4
            };
        }
    }
}
