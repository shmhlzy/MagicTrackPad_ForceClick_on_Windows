using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;
using System.Windows;
using System.Windows.Documents;
using System.Windows.Media;
using B = TrackpadForceClick.LegacyBytes;
using X = TrackpadForceClick.OfficePreviewXml;
using PixelSize = System.Drawing.Size;

namespace TrackpadForceClick
{
    // MS-DOC. FCs identify bytes on disk. CPs identify logical characters,
    // which can be split across ANSI and Unicode pieces in a fast-saved file.
    internal sealed class LegacyWordPreview
    {
        private const int TextLimit = 18000;
        private static readonly Encoding CompressedText = Encoding.GetEncoding(1252);
        private static readonly Color[] Ink = { Colors.Black, Colors.Black, Colors.Blue, Colors.Cyan, Colors.Green,
            Colors.Magenta, Colors.Red, Colors.Yellow, Colors.White, Colors.DarkBlue, Colors.DarkCyan,
            Colors.DarkGreen, Colors.DarkMagenta, Colors.DarkRed, Colors.Olive, Colors.DarkGray, Colors.LightGray };
        private static readonly int[] OperandSizes = { 1, 1, 2, 4, 2, 2, 0, 3 };

        private struct Slice
        {
            internal byte[] Source;
            internal int Start, Length;
            internal int End { get { return Start + Length; } }
        }

        private struct Piece
        {
            internal int Offset, Count;
            internal bool Compressed;
        }

        private sealed class FormatRange
        {
            internal int Start, End, Style;
            internal Slice Format;
        }

        private struct Property
        {
            internal int Code, Value;
        }

        private sealed class Style
        {
            internal int Parent;
            internal Slice Paragraph, Character;
        }

        private readonly byte[] word, table;
        private readonly int fibOffsets, offsetCount, mainLength;
        private readonly CancellationToken token;
        private readonly List<Piece> pieces = new List<Piece>();
        private readonly List<string> fonts = new List<string>();
        private readonly List<Style> styles = new List<Style>();
        private readonly List<FormatRange> letters, paragraphs;
        private double width = 816, height = 1056, left = 96, top = 96, right = 96, bottom = 96;

        private LegacyWordPreview(byte[] word, byte[] table, CancellationToken token)
        {
            this.word = word;
            this.table = table;
            this.token = token;
            int longs = 34 + B.U16(word, 32) * 2;
            int count = B.U16(word, longs);
            if (count < 4) throw new InvalidDataException("Word FIB 缺少正文长度。");
            mainLength = B.I32(word, longs + 14);
            if (mainLength < 0) throw new InvalidDataException("Word 正文长度无效。");
            fibOffsets = longs + 2 + count * 4;
            offsetCount = B.U16(word, fibOffsets);
            fibOffsets += 2;
            ReadPieces();
            ReadFontTable();
            ReadStyles();
            letters = ReadFormatting(12, false);
            paragraphs = ReadFormatting(13, true);
            ReadPaper();
        }

        internal static LocalPreviewContent Read(string path, CompoundPreviewStorage storage, PixelSize? limit, CancellationToken token)
        {
            byte[] word = storage.Read("WordDocument", 32 * 1024 * 1024, token);
            if (B.U16(word, 0) != 0xa5ec || B.U16(word, 2) < 0x00c1)
                throw new InvalidDataException("此 Word 二进制版本超出内置预览范围。");
            int flags = B.U16(word, 10);
            if ((flags & 0x0100) != 0) throw LocalPreviewLegacyOffice.Password();
            byte[] table = storage.Read((flags & 0x0200) == 0 ? "0Table" : "1Table", 16 * 1024 * 1024, token);
            var doc = new LegacyWordPreview(word, table, token);
            return LocalPreviewRichDocument.Render(path, LocalPreviewKind.Office, "Word 97–2003 · 首页（部分版式简化）",
                doc.width, doc.height, limit, workerToken => doc.BuildPage(workerToken), token);
        }

        private Slice Offset(int index)
        {
            if (index >= offsetCount) return new Slice();
            int offset = B.I32(word, fibOffsets + 8 * index);
            int length = B.I32(word, fibOffsets + 8 * index + 4);
            if (length == 0) return new Slice();
            B.Require(table, offset, length);
            return new Slice { Source = table, Start = offset, Length = length };
        }

        private void ReadPieces()
        {
            if (mainLength == 0) return;
            Slice clx = Offset(33);
            int at = clx.Start;
            while (at < clx.End && table[at] == 1)
            {
                token.ThrowIfCancellationRequested();
                at += 3 + B.U16(table, at + 1);
            }
            if (at > clx.End - 5 || table[at] != 2) throw new InvalidDataException("Word 正文片段表无效。");
            int length = B.I32(table, at + 1);
            at += 5;
            if (length < 4 || length > clx.End - at || (length - 4) % 12 != 0)
                throw new InvalidDataException("Word 正文片段表长度无效。");
            int count = (length - 4) / 12, remaining = Math.Min(mainLength, TextLimit);
            int pcd = at + (count + 1) * 4;
            for (int i = 0; i < count && remaining > 0 && pieces.Count < 384; i++)
            {
                token.ThrowIfCancellationRequested();
                int start = B.I32(table, at + i * 4), end = B.I32(table, at + (i + 1) * 4);
                if (start < 0 || end < start) throw new InvalidDataException("Word 正文片段顺序无效。");
                if (start >= mainLength) break;
                int take = Math.Min(remaining, Math.Min(mainLength, end) - start);
                if (take == 0) continue;
                int compressedOffset = B.I32(table, pcd + 8 * i + 2);
                bool compressed = (compressedOffset & 0x40000000) != 0;
                int offset = (compressedOffset & 0x3fffffff) / (compressed ? 2 : 1);
                B.Require(word, offset, take * (compressed ? 1 : 2));
                pieces.Add(new Piece { Offset = offset, Count = take, Compressed = compressed });
                remaining -= take;
            }
        }

        private void ReadFontTable()
        {
            Slice data = Offset(15);
            if (data.Length < 4) return;
            int count = B.U16(table, data.Start), at = data.Start + 4;
            for (int index = 0; index < Math.Min(count, 256) && at < data.End; index++)
            {
                int end = at + table[at] + 1;
                if (end > data.End) break;
                int name = at + 40, stop = name;
                while (stop + 2 <= end && B.U16(table, stop) != 0) stop += 2;
                fonts.Add(stop > name ? Encoding.Unicode.GetString(table, name, stop - name) : null);
                at = end;
            }
        }

        private void ReadStyles()
        {
            Slice data = Offset(1);
            if (data.Length < 10) return;
            int fixedSize = B.U16(table, data.Start + 4);
            int count = B.U16(table, data.Start + 2);
            int at = data.Start + 2 + B.U16(table, data.Start);
            if (fixedSize < 10) return;
            for (int i = 0; i < Math.Min(count, 1536) && at + 2 <= data.End; i++)
            {
                int size = B.U16(table, at);
                at += 2;
                if (size > data.End - at) break;
                styles.Add(ReadStyle(at, size, fixedSize));
                at += size;
            }
        }

        private Style ReadStyle(int start, int size, int fixedSize)
        {
            if (size < fixedSize + 4) return null;
            int flags = B.U16(table, start + 2), styleType = flags & 15;
            int parts = B.U16(table, start + 4) & 15;
            if (styleType != 1 && styleType != 2) return null;
            int name = start + fixedSize;
            int at = name + 4 + B.U16(table, name) * 2;
            int stop = start + size;
            var style = new Style { Parent = flags >> 4 };
            for (int i = 0; i < parts && at + 2 <= stop; i++)
            {
                int length = B.U16(table, at);
                at += 2;
                if (length > stop - at) break;
                if (styleType == 1 && i == 0 && length >= 2)
                    style.Paragraph = new Slice { Source = table, Start = at + 2, Length = length - 2 };
                else if ((styleType == 1 && i == 1) || (styleType == 2 && i == 0))
                    style.Character = new Slice { Source = table, Start = at, Length = length };
                at += (length + 1) & ~1;
            }
            return style;
        }

        private List<FormatRange> ReadFormatting(int fibIndex, bool paragraph)
        {
            var result = new List<FormatRange>();
            if (pieces.Count == 0) return result;
            Slice bte = Offset(fibIndex);
            if (bte.Length < 4 || (bte.Length - 4) % 8 != 0) return result;
            int count = (bte.Length - 4) / 8, indexes = bte.Start + (count + 1) * 4;
            int first = int.MaxValue, last = 0;
            foreach (Piece piece in pieces)
            {
                first = Math.Min(first, piece.Offset);
                last = Math.Max(last, piece.Offset + piece.Count * (piece.Compressed ? 1 : 2));
            }
            for (int i = 0; i < count && result.Count < 16000; i++)
            {
                if ((i & 63) == 0) token.ThrowIfCancellationRequested();
                int from = B.I32(table, bte.Start + i * 4), to = B.I32(table, bte.Start + i * 4 + 4);
                if (from >= last || to <= first) continue;
                int page = (B.I32(table, indexes + i * 4) & 0x003fffff) * 512;
                if (B.Fits(word, page, 512)) ReadFkp(result, page, paragraph, first, last);
            }
            result.Sort((one, two) => one.Start.CompareTo(two.Start));
            return result;
        }

        private void ReadFkp(List<FormatRange> result, int page, bool paragraph, int first, int last)
        {
            int end = page + 511, count = word[end], stride = paragraph ? 13 : 1;
            int descriptors = page + (count + 1) * 4;
            if (descriptors + count * stride > end) return;
            for (int i = 0; i < count; i++)
            {
                int start = B.I32(word, page + i * 4), stop = B.I32(word, page + (i + 1) * 4);
                if (start >= last || stop <= first || start >= stop) continue;
                var range = new FormatRange { Start = start, End = stop };
                int offset = word[descriptors + i * stride];
                if (offset != 0)
                {
                    int at = page + offset * 2, length = word[at++];
                    if (paragraph) length = length == 0 ? word[at++] * 2 : length * 2 - 1;
                    if (length <= end - at && (!paragraph || length >= 2))
                    {
                        range.Style = paragraph ? B.U16(word, at) : 0;
                        range.Format = new Slice { Source = word, Start = at + (paragraph ? 2 : 0), Length = length - (paragraph ? 2 : 0) };
                    }
                }
                result.Add(range);
            }
        }

        private void ReadPaper()
        {
            Slice data = Offset(6);
            if (data.Length < 20 || (data.Length - 4) % 16 != 0) return;
            int count = (data.Length - 4) / 16;
            int sepx = B.I32(table, data.Start + (count + 1) * 4 + 2);
            if (!B.Fits(word, sepx, 2)) return;
            int length = B.U16(word, sepx);
            if (!B.Fits(word, sepx + 2, length)) return;
            foreach (Property property in Properties(new Slice { Source = word, Start = sepx + 2, Length = length }))
            {
                double value = (short)property.Value / 15d;
                switch (property.Code)
                {
                    case 0xb01f: width = X.Clamp(value, 380, 1850); break;
                    case 0xb020: height = X.Clamp(value, 400, 2100); break;
                    case 0xb021: left = Math.Abs(value); break;
                    case 0xb022: right = Math.Abs(value); break;
                    case 0x9023: top = Math.Abs(value); break;
                    case 0x9024: bottom = Math.Abs(value); break;
                }
            }
        }

        private static IEnumerable<Property> Properties(Slice slice)
        {
            byte[] source = slice.Source;
            for (int at = slice.Start; at + 2 < slice.End;)
            {
                int code = B.U16(source, at);
                at += 2;
                int size = OperandSizes[code >> 13];
                if (size == 0)
                {
                    // Table-definition operands have a two-byte size.
                    if (code == 0xd606 || code == 0xd608)
                    {
                        if (at + 2 > slice.End) yield break;
                        size = B.U16(source, at) - 1;
                        at += 2;
                    }
                    else size = source[at++];
                }
                if (size < 0 || size > slice.End - at) yield break;
                int value = 0;
                for (int i = 0; i < Math.Min(size, 4); i++) value |= source[at + i] << (i * 8);
                yield return new Property { Code = code, Value = value };
                at += size;
            }
        }

        private FlowDocument BuildPage(CancellationToken renderToken)
        {
            var flow = LocalPreviewRichDocument.CreateDocument(96);
            flow.PagePadding = new Thickness(Math.Min(left, width * .42), Math.Min(top, height * .42),
                Math.Min(right, width * .42), Math.Min(bottom, height * .42));
            if (fonts.Count != 0) flow.FontFamily = X.Font(fonts[0]);
            Paragraph current = null;
            var fields = new Stack<bool>();
            int hiddenFields = 0, runCount = 0;
            foreach (Piece piece in pieces)
            {
                renderToken.ThrowIfCancellationRequested();
                int stride = piece.Compressed ? 1 : 2;
                string value = (piece.Compressed ? CompressedText : Encoding.Unicode).GetString(word, piece.Offset, piece.Count * stride);
                for (int i = 0; i < value.Length && flow.Blocks.Count < 140 && runCount < 2200;)
                {
                    if ((i & 255) == 0) renderToken.ThrowIfCancellationRequested();
                    int fc = piece.Offset + i * stride;
                    if (current == null)
                    {
                        current = new Paragraph { Margin = new Thickness(0, 0, 0, 8) };
                        FormatRange paragraph = FindRange(paragraphs, fc);
                        ApplyStyle(current, paragraph == null ? 0 : paragraph.Style, 0);
                        if (paragraph != null) ApplyParagraph(current, paragraph.Format);
                        if (flow.Blocks.Count > 0 && current.BreakPageBefore) return flow;
                        flow.Blocks.Add(current);
                    }
                    char ch = value[i];
                    if (ch == '\r') { current = null; i++; continue; }
                    if (ch == '\f' && hiddenFields == 0) return flow;
                    if (ch == 19) { fields.Push(true); hiddenFields++; i++; continue; }
                    if ((ch == 20 || ch == 21) && fields.Count != 0)
                    {
                        if (fields.Pop()) hiddenFields--;
                        if (ch == 20) fields.Push(false);
                        i++;
                        continue;
                    }
                    if (hiddenFields != 0) { i++; continue; }
                    if (ch == '\v') { current.Inlines.Add(new LineBreak()); i++; continue; }
                    if (ch == '\t' || ch == '\a') { current.Inlines.Add(new Run("\t")); i++; continue; }
                    if (ch < ' ') { i++; continue; }
                    FormatRange format = FindRange(letters, fc);
                    int cap = format == null ? value.Length : Math.Min(value.Length, i + Math.Max(1, (format.End - fc) / stride));
                    if (format == null) cap = Math.Min(cap, i + 1 + 2048);
                    int end = i + 1;
                    while (end < cap && value[end] >= ' ' && (format != null || FindRange(letters, piece.Offset + end * stride) == null)) end++;
                    var run = new Run(value.Substring(i, end - i)) { FontWeight = current.FontWeight, FontStyle = current.FontStyle };
                    if (format != null) ApplyCharacter(run, format.Format, 0);
                    current.Inlines.Add(run);
                    runCount++;
                    i = end;
                }
            }
            return flow;
        }

        private static FormatRange FindRange(List<FormatRange> ranges, int offset)
        {
            int low = 0, high = ranges.Count - 1;
            while (low <= high)
            {
                int middle = low + (high - low) / 2;
                FormatRange range = ranges[middle];
                if (offset < range.Start) high = middle - 1;
                else if (offset >= range.End) low = middle + 1;
                else return range;
            }
            return null;
        }

        private void ApplyStyle(TextElement element, int index, int depth)
        {
            if (depth >= 12 || index < 0 || index >= styles.Count || styles[index] == null) return;
            Style style = styles[index];
            if (style.Parent != index) ApplyStyle(element, style.Parent, depth + 1);
            var paragraph = element as Paragraph;
            if (paragraph != null) ApplyParagraph(paragraph, style.Paragraph);
            ApplyCharacter(element, style.Character, depth + 1);
        }

        private static void ApplyParagraph(Paragraph paragraph, Slice slice)
        {
            Thickness margin = paragraph.Margin;
            foreach (Property property in Properties(slice))
            {
                int value = property.Value;
                double twips = X.Clamp((short)value / 15d, 0, 260);
                switch (property.Code)
                {
                    case 0x2403: case 0x2461:
                        if (value < 4) paragraph.TextAlignment = new[] { TextAlignment.Left, TextAlignment.Center, TextAlignment.Right, TextAlignment.Justify }[value];
                        break;
                    case 0x2407: paragraph.BreakPageBefore = value == 1; break;
                    case 0x840e: case 0x845e: margin.Right = twips; break;
                    case 0x840f: case 0x845d: margin.Left = twips; break;
                    case 0x8411: case 0x8460: paragraph.TextIndent = X.Clamp((short)value / 15d, -160, 260); break;
                    case 0xa413: margin.Top = twips; break;
                    case 0xa414: margin.Bottom = twips; break;
                }
            }
            paragraph.Margin = margin;
        }

        private void ApplyCharacter(TextElement element, Slice slice, int depth)
        {
            foreach (Property property in Properties(slice))
            {
                int value = property.Value;
                var inline = element as Inline;
                switch (property.Code)
                {
                    case 0x6a09: // sprmCSymbol: font-table index followed by a symbol code
                        var run = element as Run;
                        int index = value & 0xffff;
                        char symbol = (char)((uint)value >> 16);
                        if (run != null && index < fonts.Count && !string.IsNullOrEmpty(fonts[index]) &&
                            !char.IsControl(symbol) && !char.IsSurrogate(symbol))
                        {
                            run.FontFamily = X.Font(fonts[index]);
                            run.Text = new string(symbol, run.Text.Length);
                        }
                        break;
                    case 0x4a30: if (depth == 0) ApplyStyle(element, value, 1); break;
                    case 0x0835: element.FontWeight = Toggle(value, element.FontWeight == FontWeights.Bold) ? FontWeights.Bold : FontWeights.Normal; break;
                    case 0x0836: element.FontStyle = Toggle(value, element.FontStyle == FontStyles.Italic) ? FontStyles.Italic : FontStyles.Normal; break;
                    case 0x0837:
                        if (inline != null && value == 1) inline.TextDecorations = TextDecorations.Strikethrough;
                        break;
                    case 0x2a3e:
                        if (inline != null && value != 0) inline.TextDecorations = TextDecorations.Underline;
                        break;
                    case 0x2a42:
                        if (value < Ink.Length) element.Foreground = X.Brush(Ink[value]);
                        break;
                    case 0x6870:
                        if ((value & unchecked((int)0xff000000)) == 0)
                            element.Foreground = X.Brush(Color.FromRgb((byte)value, (byte)(value >> 8), (byte)(value >> 16)));
                        break;
                    case 0x4a43:
                        if (value > 0) element.FontSize = X.Clamp(value * 2d / 3, 6, 120);
                        break;
                    case 0x4a4f:
                        if (value < fonts.Count && fonts[value] != null) element.FontFamily = X.Font(fonts[value]);
                        break;
                }
            }
        }

        private static bool Toggle(int value, bool current)
        {
            return value == 1 || (value == 0x80 && current) || (value == 0x81 && !current);
        }
    }
}
