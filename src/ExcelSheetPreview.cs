using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading;
using System.Windows;
using System.Windows.Media;
using System.Xml;
using Xml = TrackpadForceClick.OfficePreviewXml;

namespace TrackpadForceClick
{
    internal sealed class ExcelTextSpan
    {
        internal int Start, Length;
        internal string Family;
        internal Color? Ink;
        internal double Size;
        internal bool? Bold, Italic;
        internal bool Underline, Strike;
    }

    internal sealed class ExcelPreviewCell
    {
        internal string Value;
        internal int SharedIndex = -1, Style;
        internal bool Number;
        internal bool? Checked;
        internal List<ExcelTextSpan> Rich;
    }

    internal sealed class ExcelPreviewRange
    {
        internal int Top, Left, Bottom, Right;
    }

    internal sealed class ExcelWorksheetLayout
    {
        internal const int RowLimit = 60, ColumnLimit = 12;
        internal int FirstRow;
        internal readonly ExcelControls Controls = new ExcelControls();
        internal readonly OfficeFonts Fonts = new OfficeFonts();
        internal double DefaultColumn = 8.43, DefaultRow = 15;
        internal bool GridLines = true;
        internal readonly double?[] Columns = new double?[ColumnLimit], Rows = new double?[RowLimit];
        internal readonly int[] ColumnStyles = new int[ColumnLimit];
        internal readonly List<ExcelPreviewRange> Merges = new List<ExcelPreviewRange>();

        internal int? TrackRow(XmlReader reader, int row)
        {
            var height = reader.GetAttribute("ht");
            if (IsOn(reader.GetAttribute("hidden"))) Rows[row] = 0;
            else if (!string.IsNullOrEmpty(height)) Rows[row] = Xml.Clamp(Xml.Number(height, DefaultRow), 0, 300);
            string style = reader.GetAttribute("s");
            return string.IsNullOrEmpty(style) ? (int?)null : Math.Max(0, Xml.Integer(style));
        }

        internal void Read(XmlReader reader)
        {
            switch (reader.LocalName)
            {
                case "sheetView":
                    GridLines = !Xml.IsOff(reader.GetAttribute("showGridLines"));
                    break;
                case "sheetFormatPr":
                    DefaultColumn = Xml.Clamp(Xml.Number(reader.GetAttribute("defaultColWidth"), DefaultColumn), 0, 80);
                    DefaultRow = Xml.Clamp(Xml.Number(reader.GetAttribute("defaultRowHeight"), DefaultRow), 1, 300);
                    break;
                case "col":
                    int first = Math.Max(1, Xml.Integer(reader.GetAttribute("min"), 1)) - 1;
                    int last = Math.Min(ColumnLimit, Xml.Integer(reader.GetAttribute("max")));
                    double width = IsOn(reader.GetAttribute("hidden")) ? 0 :
                        Xml.Clamp(Xml.Number(reader.GetAttribute("width"), DefaultColumn), 0, 80);
                    int style = Math.Max(0, Xml.Integer(reader.GetAttribute("style")));
                    for (int column = first; column < last; column++)
                    {
                        Columns[column] = width;
                        ColumnStyles[column] = style;
                    }
                    break;
                case "mergeCell":
                    if (Merges.Count >= 120) break;
                    var address = reader.GetAttribute("ref");
                    if (string.IsNullOrEmpty(address) || address.Length > 24) break;
                    string[] ends = address.Split(':');
                    int row, col, bottom, right;
                    if (ends.Length == 2 && TryAddress(ends[0], out row, out col) && TryAddress(ends[1], out bottom, out right) &&
                        row <= bottom && col <= right && col < ColumnLimit && row < FirstRow + RowLimit && bottom >= FirstRow)
                        Merges.Add(new ExcelPreviewRange { Top = row, Left = col, Bottom = bottom, Right = right });
                    break;
            }
        }

        private static bool IsOn(string value) { return value == "1" || value == "true"; }

        internal static bool TryAddress(string text, out int row, out int col)
        {
            row = col = 0;
            int index = 0;
            while (index < text.Length && index < 3)
            {
                char c = char.ToUpperInvariant(text[index]);
                if (c < 'A' || c > 'Z') break;
                col = col * 26 + c - 'A' + 1;
                index++;
            }
            if (col < 1 || col > 16384 || index == text.Length ||
                !int.TryParse(text.Substring(index), NumberStyles.None, CultureInfo.InvariantCulture, out row) || row < 1 || row > 1048576)
                return false;
            row--;
            col--;
            return true;
        }
    }

    internal sealed class ExcelSheetPreview
    {
        private const double RowHeader = 38, ColumnHeader = 23;
        private static readonly SemaphoreSlim Renderer = new SemaphoreSlim(1, 1);
        private static readonly SemaphoreSlim NetworkRenderer = new SemaphoreSlim(1, 1);
        private readonly double[] rowEdges, columnEdges;
        private readonly ExcelPreviewRange[,] merges;
        internal readonly DrawingImage Drawing;
        internal readonly string[][] Values;

        private ExcelSheetPreview(double[] rows, double[] columns, ExcelPreviewRange[,] merges, DrawingImage drawing, string[][] values)
        {
            rowEdges = rows; columnEdges = columns; this.merges = merges;
            Drawing = drawing; Values = values;
        }

        internal int RowCount { get { return rowEdges.Length - 1; } }
        internal int ColumnCount { get { return columnEdges.Length - 1; } }
        internal Size Size { get { return new Size(columnEdges[ColumnCount], rowEdges[RowCount]); } }

        internal static ExcelSheetPreview Draw(ExcelPreviewCell[][] rows, string[][] values, ExcelWorksheetLayout layout,
            ExcelPreviewStyles styles, CancellationToken token)
        {
            try
            {
                return PreviewSta.Render(PreviewNetwork.IsReading ? NetworkRenderer : Renderer, "TrackpadForceClick.ExcelSheet", token,
                    workerToken => DrawSheet(rows, values, layout, styles, workerToken));
            }
            catch (TimeoutException) { return null; }
            catch (ArgumentException ex) { System.Diagnostics.Debug.WriteLine(ex); return null; }
            catch (InvalidOperationException ex) { System.Diagnostics.Debug.WriteLine(ex); return null; }
            catch (System.Runtime.InteropServices.COMException ex) { System.Diagnostics.Debug.WriteLine(ex); return null; }
        }

        private static ExcelSheetPreview DrawSheet(ExcelPreviewCell[][] rows, string[][] values, ExcelWorksheetLayout layout,
            ExcelPreviewStyles styles, CancellationToken token)
        {
            int rowCount = values.Length, colCount = values[0].Length;
            double digit = 0;
            var normal = styles.At(0).Font;
            var typeface = new Typeface(layout.Fonts.Family(normal.Name), FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);
            for (int i = 0; i < 10; i++)
                digit = Math.Max(digit, new FormattedText(i.ToString(CultureInfo.InvariantCulture), CultureInfo.CurrentCulture,
                    FlowDirection.LeftToRight, typeface, normal.Size, Brushes.Black, 1).Width);
            digit = Xml.Clamp(Math.Round(digit), 4, 24);
            var x = new double[colCount + 1];
            var y = new double[rowCount + 1];
            x[0] = RowHeader;
            y[0] = ColumnHeader;
            for (int col = 0; col < colCount; col++)
            {
                double width = layout.Columns[col] ?? layout.DefaultColumn;
                x[col + 1] = x[col] + (width <= 0 ? 0 : Math.Min(500, Math.Round(width * digit) + 5));
            }
            for (int row = 0; row < rowCount; row++)
                y[row + 1] = y[row] + Math.Round((layout.Rows[row] ?? layout.DefaultRow) * 4 / 3);

            if (x[colCount] <= RowHeader || y[rowCount] <= ColumnHeader) return null;
            var masters = new ExcelPreviewRange[rowCount, colCount];
            foreach (ExcelPreviewRange merge in layout.Merges)
            {
                int top = merge.Top - layout.FirstRow, bottom = Math.Min(rowCount - 1, merge.Bottom - layout.FirstRow);
                int right = Math.Min(colCount - 1, merge.Right);
                if (top < 0 || top > bottom || merge.Left > right) continue;
                var region = new ExcelPreviewRange { Top = top, Left = merge.Left, Bottom = bottom, Right = right };
                bool overlaps = false;
                for (int row = top; row <= bottom && !overlaps; row++)
                    for (int col = region.Left; col <= right && !overlaps; col++) overlaps = masters[row, col] != null;
                if (overlaps) continue;
                for (int row = top; row <= bottom; row++)
                    for (int col = region.Left; col <= right; col++) masters[row, col] = region;
            }

            var sheet = new DrawingGroup();
            var grid = new Pen(Xml.Brush(Color.FromRgb(218, 223, 229)), 1);
            grid.Freeze();
            var header = Xml.Brush(Color.FromRgb(243, 245, 247));
            var headerInk = Xml.Brush(Color.FromRgb(71, 83, 96));
            var fonts = new Dictionary<ExcelPreviewFont, Typeface>();
            using (DrawingContext draw = sheet.Open())
            {
                draw.DrawRectangle(Brushes.White, null, new Rect(0, 0, x[colCount], y[rowCount]));
                draw.DrawRectangle(header, grid, new Rect(0, 0, RowHeader, ColumnHeader));
                for (int col = 0; col < colCount; col++)
                {
                    if (x[col + 1] == x[col]) continue;
                    var bounds = new Rect(x[col], 0, x[col + 1] - x[col], ColumnHeader);
                    PaintHeader(draw, ((char)('A' + col)).ToString(), bounds, header, headerInk, grid);
                }
                for (int row = 0; row < rowCount; row++)
                {
                    token.ThrowIfCancellationRequested();
                    if (y[row + 1] > y[row]) PaintHeader(draw, (layout.FirstRow + row + 1).ToString(CultureInfo.InvariantCulture),
                        new Rect(0, y[row], RowHeader, y[row + 1] - y[row]), header, headerInk, grid);
                    for (int col = 0; col < colCount; col++)
                    {
                        ExcelPreviewRange region = masters[row, col];
                        if (region != null && (region.Top != row || region.Left != col)) continue;
                        var box = Bounds(x, y, row, col, region == null ? row : region.Bottom, region == null ? col : region.Right);
                        if (box.Width < 1 || box.Height < 1) continue;
                        ExcelPreviewCell cell = rows[row] == null ? null : rows[row][col];
                        var style = styles.At(cell == null ? layout.ColumnStyles[col] : cell.Style);
                        PaintCell(draw, box, values[row][col], cell, style, layout.GridLines ? grid : null, fonts,
                            layout.Fonts,layout.Controls.HasList(row + layout.FirstRow,col));
                    }
                }
                layout.Controls.Draw(draw,x,y,layout.FirstRow,values,layout.Fonts);
            }
            sheet.Freeze();
            var image = new DrawingImage(sheet);
            image.Freeze();
            return new ExcelSheetPreview(y, x, masters, image, values);
        }

        private static Rect Bounds(double[] x, double[] y, int r, int c, int bottom, int right)
        {
            return new Rect(x[c], y[r], x[right + 1] - x[c], y[bottom + 1] - y[r]);
        }

        private static void PaintHeader(DrawingContext draw, string value, Rect bounds, Brush paper, Brush ink, Pen grid)
        {
            var face = new Typeface("Segoe UI");
            var text = new FormattedText(value, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, face, 11.5, ink, 1) {
                MaxTextWidth = Math.Max(1, bounds.Width), TextAlignment = TextAlignment.Center, MaxLineCount = 1
            };
            draw.DrawRectangle(paper, grid, bounds);
            draw.PushClip(new RectangleGeometry(bounds));
            draw.DrawText(text, new Point(bounds.X, bounds.Y + (bounds.Height - text.Height) / 2));
            draw.Pop();
        }

        private static void PaintCell(DrawingContext draw, Rect box, string value, ExcelPreviewCell cell, ExcelPreviewStyle style,
            Pen grid, Dictionary<ExcelPreviewFont, Typeface> fonts, OfficeFonts families, bool dropdown)
        {
            if (style.Fill.HasValue) draw.DrawRectangle(Xml.Brush(style.Fill.Value), null, box);
            if (grid != null && !style.Fill.HasValue)
            {
                draw.DrawLine(grid, box.BottomLeft, box.BottomRight);
                draw.DrawLine(grid, box.TopRight, box.BottomRight);
            }
            if (style.Borders != null)
            {
                PaintEdge(draw, style.Borders[0], box.TopLeft, box.BottomLeft);
                PaintEdge(draw, style.Borders[1], box.TopLeft, box.TopRight);
                PaintEdge(draw, style.Borders[2], box.TopRight, box.BottomRight);
                PaintEdge(draw, style.Borders[3], box.BottomLeft, box.BottomRight);
            }
            bool numeric = cell != null && cell.Number;
            if (style.UnsupportedControl) families.UnknownControl = true;
            if (style.CheckBox && cell != null && cell.Checked.HasValue)
            {
                ExcelControls.DrawCheck(draw,box,cell.Checked.Value ? 1 : 0);
                return;
            }
            if (style.CheckBox)
            {
                families.UnknownControl = true;
                if (string.IsNullOrEmpty(value))
                {
                    ExcelControls.DrawCheck(draw,box,-1);
                    return;
                }
            }
            if (dropdown && box.Width > 15) box.Width -= ExcelControls.DrawArrow(draw,box);
            if (string.IsNullOrEmpty(value)) return;
            var font = style.Font;
            Typeface face;
            if (!fonts.TryGetValue(font, out face))
            {
                face = new Typeface(families.Family(font.Name), font.Italic ? FontStyles.Italic : FontStyles.Normal,
                    font.Bold ? FontWeights.Bold : FontWeights.Normal, FontStretches.Normal);
                fonts[font] = face;
            }
            double padding = 3 + style.Indent * font.Size / 2;
            string horizontal = style.Horizontal;
            var alignment = horizontal == "center" || horizontal == "centerContinuous" ? TextAlignment.Center :
                horizontal == "right" || (string.IsNullOrEmpty(horizontal) || horizontal == "general") && numeric
                    ? TextAlignment.Right : TextAlignment.Left;
            var text = new FormattedText(value, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight,
                face, font.Size, Xml.Brush(font.Color), 1) {
                MaxTextWidth = Math.Max(1, box.Width - padding - 3), MaxLineCount = style.Wrap ? 16 : 1,
                TextAlignment = alignment, Trimming = style.Wrap ? TextTrimming.WordEllipsis : TextTrimming.CharacterEllipsis
            };
            if (font.Underline || font.Strike)
            {
                var marks = new TextDecorationCollection();
                if (font.Underline) foreach (TextDecoration mark in TextDecorations.Underline) marks.Add(mark);
                if (font.Strike) foreach (TextDecoration mark in TextDecorations.Strikethrough) marks.Add(mark);
                text.SetTextDecorations(marks);
            }
            if (cell != null && cell.Rich != null)
            {
                foreach (var span in cell.Rich)
                {
                    int start = span.Start, length = Math.Min(span.Length,value.Length-start);
                    if (length <= 0) continue;
                    if (!string.IsNullOrEmpty(span.Family)) text.SetFontFamily(families.Family(span.Family),start,length);
                    if (span.Size > 0) text.SetFontSize(span.Size,start,length);
                    if (span.Ink.HasValue) text.SetForegroundBrush(Xml.Brush(span.Ink.Value),start,length);
                    if (span.Bold.HasValue) text.SetFontWeight(span.Bold.Value ? FontWeights.Bold : FontWeights.Normal,start,length);
                    if (span.Italic.HasValue) text.SetFontStyle(span.Italic.Value ? FontStyles.Italic : FontStyles.Normal,start,length);
                    if (span.Underline) text.SetTextDecorations(TextDecorations.Underline,start,length);
                    if (span.Strike) text.SetTextDecorations(TextDecorations.Strikethrough,start,length);
                }
            }
            double free = Math.Max(0, box.Height - text.Height - 2);
            double top = style.Vertical == "top" ? 1 : style.Vertical == "center" ? free / 2 + 1 : free + 1;
            draw.PushClip(new RectangleGeometry(box));
            draw.DrawText(text, new Point(box.X + (alignment == TextAlignment.Right ? 3 : padding), box.Y + top));
            draw.Pop();
        }

        private static void PaintEdge(DrawingContext draw, ExcelPreviewEdge edge, Point start, Point end)
        {
            if (edge.Width <= 0) return;
            var pen = new Pen(Xml.Brush(edge.Color), edge.Width);
            if (edge.Dashed) pen.DashStyle = DashStyles.Dash;
            pen.Freeze();
            draw.DrawLine(pen, start, end);
        }

        internal bool Hit(Point position, out int row, out int column)
        {
            row = Index(rowEdges, position.Y);
            column = Index(columnEdges, position.X);
            if (row < 0 || column < 0) return false;
            ToMergeAnchor(ref row, ref column);
            return true;
        }

        internal bool MoveSelection(int row, int column, int dr, int dc, out int nextRow, out int nextColumn)
        {
            var merge = merges[row, column];
            nextRow = merge != null && dr > 0 ? merge.Bottom : row;
            nextColumn = merge != null && dc > 0 ? merge.Right : column;
            for (nextRow += dr, nextColumn += dc; nextRow >= 0 && nextColumn >= 0 &&
                nextRow < RowCount && nextColumn < ColumnCount; nextRow += dr, nextColumn += dc)
            {
                if (!Visible(nextRow, nextColumn)) continue;
                ToMergeAnchor(ref nextRow, ref nextColumn);
                return true;
            }
            return false;
        }

        private void ToMergeAnchor(ref int row, ref int column)
        {
            var merge = merges[row, column];
            if (merge != null) { row = merge.Top; column = merge.Left; }
        }

        internal Rect Selection(int firstRow, int firstColumn, int lastRow, int lastColumn)
        {
            var first = merges[firstRow, firstColumn];
            var last = merges[lastRow, lastColumn];
            int top = Math.Min(firstRow, lastRow), left = Math.Min(firstColumn, lastColumn);
            int bottom = Math.Max(first == null ? firstRow : first.Bottom, last == null ? lastRow : last.Bottom);
            int right = Math.Max(first == null ? firstColumn : first.Right, last == null ? lastColumn : last.Right);
            return Bounds(columnEdges, rowEdges, top, left, bottom, right);
        }

        internal bool Visible(int row, int column)
        {
            return rowEdges[row + 1] > rowEdges[row] && columnEdges[column + 1] > columnEdges[column];
        }

        private static int Index(double[] edges, double target)
        {
            for (int i = 0; i < edges.Length - 1; i++)
                if (target >= edges[i] && target < edges[i + 1]) return i;
            return -1;
        }
    }
}
