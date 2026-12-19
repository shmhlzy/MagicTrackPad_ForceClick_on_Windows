using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;
using System.Windows.Media;
using B = TrackpadForceClick.LegacyBytes;
using X = TrackpadForceClick.OfficePreviewXml;

namespace TrackpadForceClick
{
    // MS-XLS BIFF8. Formula records contain saved values alongside tokens.
    // The first worksheet uses only those saved values.
    internal sealed class LegacyExcelPreview
    {
        private const int Rows = ExcelWorksheetLayout.RowLimit, Columns = ExcelWorksheetLayout.ColumnLimit;
        private const int MaxCellText = 240;
        private const int Bof = 0x0809, Eof = 0x000a, Continue = 0x003c;
        private static readonly string[] Horizontal = { null, "left", "center", "right", "left", "justify", "center", "distributed" };
        private static readonly string[] Vertical = { "top", "center", "bottom", "justify", "distributed", null, null, null };

        private struct Record
        {
            internal int Type, Start, Length;
            internal int End { get { return Start + Length; } }
        }

        private sealed class Sheet
        {
            internal string Name;
            internal int Offset;
        }

        private readonly byte[] data;
        private readonly CancellationToken token;
        private readonly List<Sheet> sheets = new List<Sheet>();
        private readonly List<Record> strings = new List<Record>();
        private readonly List<Record> fontRecords = new List<Record>(), formats = new List<Record>();
        private readonly Dictionary<int, string> numbers = new Dictionary<int, string>();
        private readonly Color?[] colors = new Color?[64];
        private const int SharedSegmentLimit = 8192, FormulaSegmentLimit = 128;
        private bool date1904, limitedSharedStrings, limitedText;

        // Count visits, including repeated or overlapping BOUNDSHEET offsets, not just the input stream.
        internal sealed class RecordBudget
        {
            private int bytes=64*1024*1024, records=1000000;
            private readonly System.Diagnostics.Stopwatch time=System.Diagnostics.Stopwatch.StartNew();
            internal bool Take(int length)
            {
                if (length < 0 || length > bytes || records <= 0) return false;
                bytes -= length;
                return (--records & 1023) != 0 || time.ElapsedMilliseconds < 5000;
            }
        }

        private readonly RecordBudget scan = new RecordBudget();
        private sealed class SheetLimit : Exception { }
        private sealed class StringBudgetExceeded : Exception { }

        private LegacyExcelPreview(byte[] data, CancellationToken token)
        {
            this.data = data;
            this.token = token;
        }

        internal static LocalPreviewContent Read(string path, CompoundPreviewStorage storage, CancellationToken token)
        {
            const int streamLimit = 32 * 1024 * 1024;
            byte[] data = storage.Read("Workbook", streamLimit, token, true) ?? storage.Read("Book", streamLimit, token);
            var book = new LegacyExcelPreview(data, token);
            try { return book.ReadBook(path); }
            catch (SheetLimit)
            {
                return new LocalPreviewContent { Kind=LocalPreviewKind.Office, Title=Path.GetFileName(path),
                    Summary="Excel 97–2003 · 预览已达扫描上限", Text="工作表过多或结构过于复杂，请打开原文件查看。" };
            }
        }

        private LocalPreviewContent ReadBook(string path)
        {
            int at = 0;
            Record bof = ReadRecord(ref at);
            if (!IsBof(bof, 5)) throw new InvalidDataException("此 Excel 二进制版本超出 BIFF8 预览范围。");
            bool inStrings = false;
            while (at < data.Length)
            {
                token.ThrowIfCancellationRequested();
                Record record = ReadRecord(ref at);
                if (record.Type == Eof) break;
                if (inStrings && record.Type == Continue)
                {
                    if (record.Length != 0)
                    {
                        if (strings.Count < SharedSegmentLimit) strings.Add(record);
                        else limitedSharedStrings = true;
                    }
                    continue;
                }
                inStrings = record.Type == 0x00fc && strings.Count == 0;
                int start = record.Start;
                switch (record.Type)
                {
                    case 0x002f: throw LocalPreviewLegacyOffice.Password();
                    case 0x00fc: if (inStrings) strings.Add(record); break;
                    case 0x0085:
                        if (record.Length >= 8 && (data[start + 4] & 3) == 0 && data[start + 5] == 0 && sheets.Count < 256)
                            sheets.Add(new Sheet { Offset = B.I32(data, start), Name = ShortString(record, 6) });
                        break;
                    case 0x0022: date1904 = record.Length >= 2 && B.U16(data, start) == 1; break;
                    case 0x0031:
                        if (fontRecords.Count == 4) fontRecords.Add(new Record());
                        if (fontRecords.Count < 4096) fontRecords.Add(record);
                        break;
                    case 0x00e0:
                        if (formats.Count < 4096) formats.Add(record);
                        break;
                    case 0x041e:
                        if (record.Length >= 5 && numbers.Count < 4096)
                            numbers[B.U16(data, start)] = ReadBiffString(new List<Record> { record }, 2);
                        break;
                    case 0x0092: ReadPalette(record); break;
                }
            }
            var examinedSheets = new HashSet<int>();
            foreach (Sheet sheet in sheets)
            {
                if (!examinedSheets.Add(sheet.Offset)) continue;
                var content = ReadSheet(path, sheet);
                if (content != null) return content;
            }
            return new LocalPreviewContent { Title = Path.GetFileName(path), Kind = LocalPreviewKind.Office,
                Summary = "Excel 97–2003 · 没有可见工作表" };
        }

        private Record ReadRecord(ref int at)
        {
            B.Require(data, at, 4);
            int length = B.U16(data, at + 2);
            if (!scan.Take(length+4)) throw new SheetLimit();
            var record = new Record { Type = B.U16(data, at), Start = at + 4, Length = length };
            B.Require(data, record.Start, length);
            at = record.End;
            return record;
        }

        private bool IsBof(Record record, int type)
        {
            return record.Type == Bof && record.Length >= 4 &&
                B.U16(data, record.Start) == 0x0600 && B.U16(data, record.Start + 2) == type;
        }

        private LocalPreviewContent ReadSheet(string path, Sheet sheet)
        {
            int at = sheet.Offset;
            if (!IsBof(ReadRecord(ref at), 0x0010)) return null;
            var layout = new ExcelWorksheetLayout();
            var cells = new ExcelPreviewCell[Rows][];
            ExcelPreviewCell textFormula = null;
            var neededStrings = new HashSet<int>();
            int lastRow = 0, nested = 0, lastColumn = 0;
            bool hasOrigin = false;
            while (at < data.Length)
            {
                token.ThrowIfCancellationRequested();
                Record record = ReadRecord(ref at);
                if (record.Type == Bof) { nested++; continue; }
                if (record.Type == Eof)
                {
                    if (nested == 0) break;
                    nested--;
                    continue;
                }
                if (nested > 0) continue;
                int start = record.Start;
                if (record.Type == 0x0207 && textFormula != null && record.Length >= 3)
                {
                    var parts = new List<Record> { record };
                    bool limited = false;
                    while (B.Fits(data, at, 4) && B.U16(data, at) == Continue)
                    {
                        token.ThrowIfCancellationRequested();
                        Record next = ReadRecord(ref at);
                        if (next.Length == 0) continue;
                        if (parts.Count < FormulaSegmentLimit) parts.Add(next);
                        else limited = true;
                    }
                    try { textFormula.Value = new StringCursor(data, parts, 0, limited).Read(true); }
                    catch (StringBudgetExceeded) { limitedText = true; }
                    textFormula = null;
                    continue;
                }
                if (record.Type == 0x0081 && record.Length >= 2 && (B.U16(data, start) & 0x0010) != 0) return null;
                if (record.Type == 0x0200 && record.Length >= 12 && !hasOrigin)
                {
                    layout.FirstRow = Math.Max(0, Math.Min(65535, B.I32(data, start)));
                    hasOrigin = true;
                    continue;
                }
                if (record.Type == 0x0208 && record.Length >= 16)
                {
                    int row = B.U16(data, start);
                    if (!hasOrigin) { layout.FirstRow = row; hasOrigin = true; }
                    row -= layout.FirstRow;
                    if (row >= 0 && row < Rows)
                    {
                        int height = B.U16(data, start + 6);
                        if ((B.U16(data, start + 12) & 0x20) != 0) layout.Rows[row] = 0;
                        else if ((height & 0x8000) == 0) layout.Rows[row] = Math.Min(260, height / 20d);
                    }
                    continue;
                }
                if (!IsCell(record.Type))
                {
                    ReadLayout(record, layout);
                    continue;
                }
                if (record.Length < 6) continue;
                textFormula = null;
                int absoluteRow = B.U16(data, start), column = B.U16(data, start + 2);
                if (!hasOrigin) { layout.FirstRow = absoluteRow; hasOrigin = true; }
                int r = absoluteRow - layout.FirstRow;
                if (r < 0 || r >= Rows || column >= Columns) continue;
                if (cells[r] == null) cells[r] = new ExcelPreviewCell[Columns];
                int through = column;
                if (record.Type == 0x00bd || record.Type == 0x00be)
                    through = ReadMultiple(record, cells[r], column, record.Type == 0x00bd);
                else
                {
                    ExcelPreviewCell cell = ReadCell(record, neededStrings, out textFormula);
                    if (cell == null) continue;
                    cells[r][column] = cell;
                }
                lastRow = Math.Max(lastRow, r);
                lastColumn = Math.Max(lastColumn, through);
            }
            foreach (ExcelPreviewRange merge in layout.Merges)
            {
                if (merge.Top < layout.FirstRow || merge.Top >= layout.FirstRow + Rows || merge.Left >= Columns) continue;
                lastRow = Math.Max(lastRow, Math.Min(Rows - 1, merge.Bottom - layout.FirstRow));
                lastColumn = Math.Max(lastColumn, Math.Min(Columns - 1, merge.Right));
            }
            var values = new string[lastRow + 1][];
            var style = new ExcelPreviewStyles(ReadFormats(), numbers, date1904);
            var shared = ReadShared(neededStrings);
            for (int r = 0; r < values.Length; r++)
            {
                values[r] = new string[lastColumn + 1];
                for (int c = 0; c < values[r].Length; c++)
                {
                    var cell = cells[r] == null ? null : cells[r][c];
                    if (cell == null) continue;
                    ExcelPreviewCell rich;
                    if (cell.SharedIndex >= 0 && shared.TryGetValue(cell.SharedIndex,out rich))
                    {
                        cell.Value = rich.Value;
                        cell.Rich = rich.Rich;
                    }
                    values[r][c] = cell.Number ? style.FormatNumber(cell.Value, cell.Style) : cell.Value;
                }
            }
            return new LocalPreviewContent {
                Kind = LocalPreviewKind.Office, Title = Path.GetFileName(path), Table = values,
                Excel = ExcelSheetPreview.Draw(cells, values, layout, style, token),
                Summary = "Excel 97–2003 · " + (string.IsNullOrEmpty(sheet.Name) ? "首张工作表" : sheet.Name) +
                    " · 最多 60 行、12 列" + (limitedText ? " · 部分文本超出预览范围" : string.Empty)
            };
        }

        private static bool IsCell(int type)
        {
            switch (type)
            {
                case 0x0006: case 0x00bd: case 0x00be: case 0x00fd: case 0x0201: case 0x0203:
                case 0x0204: case 0x0205: case 0x027e: case 0x00d6: return true;
                default: return false;
            }
        }

        private ExcelPreviewCell ReadCell(Record record, HashSet<int> neededStrings, out ExcelPreviewCell textFormula)
        {
            textFormula = null;
            int start = record.Start;
            var cell = new ExcelPreviewCell { Style = B.U16(data, start + 4) };
            switch (record.Type)
            {
                case 0x0201: break;
                case 0x00fd:
                    if (record.Length < 10) return null;
                    cell.SharedIndex = B.I32(data, start + 6);
                    if (cell.SharedIndex >= 0) neededStrings.Add(cell.SharedIndex);
                    break;
                case 0x0204: case 0x00d6:
                    if (record.Length >= 9) cell.Value = ReadBiffString(new List<Record> { record }, 6);
                    break;
                case 0x0203:
                    if (record.Length < 14) return null;
                    SetNumber(cell, B.F64(data, start + 6));
                    break;
                case 0x027e:
                    if (record.Length < 10) return null;
                    SetNumber(cell, Rk(B.I32(data, start + 6)));
                    break;
                case 0x0205:
                    if (record.Length < 8) return null;
                    cell.Value = data[start + 7] == 0 ? Boolean(data[start + 6]) : Error(data[start + 6]);
                    break;
                case 0x0006:
                    if (record.Length < 14) return null;
                    if (B.U16(data, start + 12) != 0xffff) SetNumber(cell, B.F64(data, start + 6));
                    else
                    {
                        switch (data[start + 6])
                        {
                            case 0: textFormula = cell; break;
                            case 1: cell.Value = Boolean(data[start + 8]); break;
                            case 2: cell.Value = Error(data[start + 8]); break;
                        }
                    }
                    break;
            }
            return cell;
        }

        private int ReadMultiple(Record record, ExcelPreviewCell[] row, int column, bool numeric)
        {
            int stride = numeric ? 6 : 2;
            int count = Math.Min(Columns - column, (record.Length - 6) / stride);
            for (int i = 0; i < count; i++)
            {
                int at = record.Start + 4 + i * stride;
                var cell = new ExcelPreviewCell { Style = B.U16(data, at) };
                if (numeric) SetNumber(cell, Rk(B.I32(data, at + 2)));
                row[column + i] = cell;
            }
            return column + Math.Max(0, count - 1);
        }

        private void ReadLayout(Record record, ExcelWorksheetLayout layout)
        {
            int start = record.Start;
            switch (record.Type)
            {
                case 0x0055:
                    if (record.Length >= 2) layout.DefaultColumn = X.Clamp(B.U16(data, start), 1, 150);
                    break;
                case 0x0099:
                    if (record.Length >= 2) layout.DefaultColumn = X.Clamp(B.U16(data, start) / 256d, 1, 150);
                    break;
                case 0x0225:
                    if (record.Length >= 4) layout.DefaultRow = X.Clamp(B.U16(data, start + 2) / 20d, 1, 260);
                    break;
                case 0x007d:
                    if (record.Length < 10) return;
                    int last = Math.Min(Columns - 1, B.U16(data, start + 2));
                    double width = (B.U16(data, start + 8) & 1) != 0 ? 0 : B.U16(data, start + 4) / 256d;
                    for (int col = B.U16(data, start); col <= last; col++) layout.Columns[col] = width;
                    break;
                case 0x023e:
                    if (record.Length >= 2) layout.GridLines = (B.U16(data, start) & 2) != 0;
                    break;
                case 0x00e5:
                    if (record.Length < 2) return;
                    int count = Math.Min(B.U16(data, start), (record.Length - 2) / 8);
                    for (int i = 0; i < count && layout.Merges.Count < 240; i++)
                    {
                        int at = start + 2 + i * 8;
                        int top = B.U16(data, at), left = B.U16(data, at + 4);
                        if (top < layout.FirstRow || top >= layout.FirstRow + Rows || left >= Columns) continue;
                        layout.Merges.Add(new ExcelPreviewRange { Top = top, Bottom = B.U16(data, at + 2),
                            Left = left, Right = B.U16(data, at + 6) });
                    }
                    break;
            }
        }

        private ExcelPreviewFont[] runFonts;

        private ExcelPreviewStyle[] ReadFormats()
        {
            var fonts = runFonts = new ExcelPreviewFont[fontRecords.Count];
            for (int i = 0; i < fonts.Length; i++)
            {
                Record record = fontRecords[i];
                if (record.Length < 16) continue;
                int at = record.Start, flags = B.U16(data, at + 2);
                string name = ShortString(record, 14);
                fonts[i] = new ExcelPreviewFont {
                    Name = name, Size = X.Clamp(B.U16(data, at) / 15d, 6, 96),
                    Bold = B.U16(data, at + 6) >= 600,
                    Italic = (flags & 2) != 0, Strike = (flags & 8) != 0, Underline = data[at + 10] != 0,
                    Color = ColorAt(B.U16(data, at + 4)) ?? Colors.Black
                };
            }
            var styles = new ExcelPreviewStyle[formats.Count];
            for (int i = 0; i < styles.Length; i++)
            {
                token.ThrowIfCancellationRequested();
                Record record = formats[i];
                if (record.Length < 20) continue;
                int at = record.Start, font = B.U16(data, at), align = data[at + 6];
                uint border = unchecked((uint)B.I32(data, at + 10)), fill = unchecked((uint)B.I32(data, at + 14));
                styles[i] = new ExcelPreviewStyle {
                    Font = font < fonts.Length && fonts[font] != null ? fonts[font] : new ExcelPreviewFont(),
                    NumberFormat = B.U16(data, at + 2), Horizontal = Horizontal[align & 7], Vertical = Vertical[(align >> 4) & 7],
                    Wrap = (align & 8) != 0, Indent = data[at + 8] & 15,
                    Fill = (fill >> 26) == 1 ? ColorAt(B.U16(data, at + 18) & 127) : null,
                    Borders = new[] { Edge(border & 15, border >> 16), Edge((border >> 8) & 15, fill),
                        Edge((border >> 4) & 15, border >> 23), Edge((border >> 12) & 15, fill >> 7) }
                };
            }
            return styles;
        }

        private ExcelPreviewEdge Edge(uint style, uint palette)
        {
            return new ExcelPreviewEdge {
                Width = style == 0 ? 0 : style == 5 || style == 6 ? 3 : style == 2 || style == 8 || style == 10 || style == 12 ? 2 : 1,
                Color = ColorAt((int)(palette & 127)) ?? Colors.Black,
                Dashed = style == 3 || style == 4 || style >= 7
            };
        }

        private void ReadPalette(Record record)
        {
            if (record.Length < 2) return;
            int at = record.Start + 2;
            int count = Math.Min(56, Math.Min(B.U16(data, record.Start), (record.Length - 2) / 4));
            for (int i = 0; i < count; i++, at += 4) colors[i + 8] = Color.FromRgb(data[at], data[at + 1], data[at + 2]);
        }

        private Color? ColorAt(int index)
        {
            if (index == 64) return Colors.Black;
            if (index == 65) return Colors.White;
            return index >= 0 && index < colors.Length ? colors[index] ?? ExcelPreviewStyles.DefaultIndexedColor(index) : null;
        }

        private string ShortString(Record record, int offset)
        {
            int at = record.Start + offset;
            int count = data[at++], stride = (data[at++] & 1) == 0 ? 1 : 2;
            if (count * stride > record.End - at) return string.Empty;
            if (stride == 2) return Encoding.Unicode.GetString(data, at, count * 2);
            return Encoding.GetEncoding(28591).GetString(data, at, count);
        }

        private Dictionary<int, ExcelPreviewCell> ReadShared(HashSet<int> needed)
        {
            var map = new Dictionary<int, ExcelPreviewCell>();
            if (needed.Count == 0 || strings.Count == 0 || strings[0].Length < 8) return map;
            int count = Math.Min(B.I32(data, strings[0].Start + 4), 500000);
            var cursor = new StringCursor(data, strings, 8, limitedSharedStrings);
            for (int i = 0; i < count && needed.Count != 0; i++)
            {
                if ((i & 63) == 0) token.ThrowIfCancellationRequested();
                bool keep = needed.Remove(i);
                string value;
                var result = keep ? new ExcelPreviewCell() : null;
                try { value = cursor.Read(keep,result,runFonts); }
                catch (StringBudgetExceeded) { limitedText = true; break; }
                if (keep) { result.Value=value; map.Add(i, result); }
            }
            return map;
        }

        private string ReadBiffString(List<Record> spans, int offset) { return new StringCursor(data, spans, offset).Read(true); }

        private sealed class StringCursor
        {
            private readonly byte[] data;
            private readonly List<Record> spans;
            private readonly bool limited;
            private int segment, at;

            internal StringCursor(byte[] data, List<Record> spans, int offset, bool limited = false)
            {
                this.data = data;
                this.spans = spans;
                this.limited = limited;
                at = spans[0].Start + offset;
            }

            internal string Read(bool keep, ExcelPreviewCell target = null, ExcelPreviewFont[] fonts = null)
            {
                int count = NextByte() | NextByte() << 8;
                int flags = NextByte();
                int runs = (flags & 8) == 0 ? 0 : NextByte() | NextByte() << 8;
                int phonetic = (flags & 4) == 0 ? 0 : NextByte() | NextByte() << 8 | NextByte() << 16 | NextByte() << 24;
                var output = keep ? new StringBuilder(Math.Min(count, MaxCellText)) : null;
                bool wide = (flags & 1) != 0;
                while (count > 0)
                {
                    if (at == spans[segment].End)
                    {
                        NextSegment();
                        wide = (NextByte() & 1) != 0;
                    }
                    int stride = wide ? 2 : 1;
                    int available = Math.Min(count, (spans[segment].End - at) / stride);
                    if (available == 0) throw new InvalidDataException("Excel 字符串在无效的位置继续。");
                    if (output != null && output.Length < MaxCellText)
                    {
                        int take = Math.Min(available, MaxCellText - output.Length);
                        for (int i = 0; i < take; i++)
                        {
                            int start = at + i * stride;
                            output.Append((char)(data[start] | (wide ? data[start + 1] << 8 : 0)));
                        }
                    }
                    at += available * stride;
                    count -= available;
                }
                if (phonetic < 0 || phonetic > data.Length) throw new InvalidDataException("Excel 字符串扩展长度无效。");
                if (runs > 0 && target != null && fonts != null && output != null)
                {
                    var spansOut = new List<ExcelTextSpan>();
                    int take = Math.Min(runs, 48), prior = -1;
                    for (int i=0; i<take; ++i)
                    {
                        int start = NextByte() | NextByte()<<8;
                        int id = NextByte() | NextByte()<<8;
                        if (start <= prior || start >= output.Length) continue;
                        prior = start;
                        if (spansOut.Count > 0)
                        {
                            var previous = spansOut[spansOut.Count-1];
                            previous.Length = start - previous.Start;
                        }
                        if (id >= fonts.Length || fonts[id] == null) continue;
                        var font = fonts[id];
                        spansOut.Add(new ExcelTextSpan { Start=start, Length=output.Length-start, Family=font.Name,
                            Size=font.Size, Bold=font.Bold, Italic=font.Italic, Underline=font.Underline,
                            Strike=font.Strike, Ink=font.Color });
                    }
                    runs -= take;
                    target.Rich = spansOut;
                }
                Skip(runs * 4 + phonetic);
                return output == null ? null : output.ToString();
            }

            private void Skip(int bytes)
            {
                while (bytes > 0)
                {
                    if (at == spans[segment].End) NextSegment();
                    int count = Math.Min(bytes, spans[segment].End - at);
                    at += count;
                    bytes -= count;
                }
            }

            private int NextByte()
            {
                while (at >= spans[segment].End) NextSegment();
                return data[at++];
            }

            private void NextSegment()
            {
                if (++segment >= spans.Count)
                {
                    if (limited) throw new StringBudgetExceeded();
                    throw new InvalidDataException("Excel 字符串表不完整。");
                }
                at = spans[segment].Start;
            }
        }

        private static void SetNumber(ExcelPreviewCell cell, double number)
        {
            cell.Number = !double.IsNaN(number) && !double.IsInfinity(number);
            if (cell.Number) cell.Value = number.ToString("G15", CultureInfo.InvariantCulture);
        }

        private static double Rk(int number)
        {
            double value = (number & 2) != 0 ? number >> 2 : BitConverter.Int64BitsToDouble((long)(number & ~3) << 32);
            return (number & 1) != 0 ? value / 100 : value;
        }

        private static string Boolean(int value) { return value == 0 ? "FALSE" : "TRUE"; }

        private static string Error(int value)
        {
            switch (value)
            {
                case 0x00: return "#NULL!";
                case 0x07: return "#DIV/0!";
                case 0x0f: return "#VALUE!";
                case 0x17: return "#REF!";
                case 0x1d: return "#NAME?";
                case 0x24: return "#NUM!";
                case 0x2a: return "#N/A";
                default: return "#ERROR!";
            }
        }
    }
}
