using System;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace TrackpadForceClick
{
    internal sealed class ExcelSheetView : FrameworkElement
    {
        private static readonly Brush SelectionFill = OfficePreviewXml.Brush(Color.FromArgb(32, 0, 112, 86));
        private static readonly Pen SelectionBorder = CreateSelectionBorder();
        private readonly ExcelSheetPreview sheet;
        private int firstRow = -1, firstColumn, lastRow, lastColumn;

        private ExcelSheetView(ExcelSheetPreview sheet)
        {
            this.sheet = sheet;
            Focusable = true;
            AutomationProperties.SetName(this, "带格式工作表预览");
            CommandBindings.Add(new CommandBinding(ApplicationCommands.Copy, Copy, (_, e) => e.CanExecute = firstRow >= 0));
        }

        internal static ScrollViewer Show(ExcelSheetPreview sheet)
        {
            return new ScrollViewer {
                Content = new ExcelSheetView(sheet),
                HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                Background = Brushes.White
            };
        }

        protected override Size MeasureOverride(Size availableSize) { return sheet.Size; }

        protected override void OnRender(DrawingContext drawing)
        {
            drawing.DrawImage(sheet.Drawing, new Rect(sheet.Size));
            if (firstRow < 0) return;
            var box = sheet.Selection(firstRow, firstColumn, lastRow, lastColumn);
            drawing.DrawRectangle(SelectionFill, SelectionBorder, box);
        }

        private static Pen CreateSelectionBorder()
        {
            var pen = new Pen(OfficePreviewXml.Brush(Color.FromRgb(0, 112, 86)), 1.5);
            pen.Freeze();
            return pen;
        }

        protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
        {
            if (!SelectAt(e.GetPosition(this), (Keyboard.Modifiers & ModifierKeys.Shift) == 0)) return;
            Focus();
            CaptureMouse();
            e.Handled = true;
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            if (IsMouseCaptured && e.LeftButton == MouseButtonState.Pressed) SelectAt(e.GetPosition(this), false);
        }

        protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
        {
            if (IsMouseCaptured) { ReleaseMouseCapture(); e.Handled = true; }
        }

        private bool SelectAt(Point position, bool reset)
        {
            int row, column;
            if (!sheet.Hit(position, out row, out column)) return false;
            UpdateSelection(row, column, reset);
            return true;
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            if (firstRow < 0) { base.OnKeyDown(e); return; }
            int dr = 0, dc = 0;
            switch (e.Key)
            {
                case Key.Up: dr = -1; break;
                case Key.Down: dr = 1; break;
                case Key.Left: dc = -1; break;
                case Key.Right: dc = 1; break;
                default: base.OnKeyDown(e); return;
            }
            int row, column;
            if (sheet.MoveSelection(lastRow, lastColumn, dr, dc, out row, out column))
            {
                UpdateSelection(row, column, (Keyboard.Modifiers & ModifierKeys.Shift) == 0);
                BringIntoView(sheet.Selection(row, column, row, column));
            }
            e.Handled = true;
        }

        private void UpdateSelection(int row, int column, bool reset)
        {
            if (UpdateNeeded(row, column, reset))
            {
                if (firstRow < 0 || reset) { firstRow = row; firstColumn = column; }
                lastRow = row; lastColumn = column;
                InvalidateVisual();
            }
        }

        private bool UpdateNeeded(int row, int column, bool reset)
        {
            return firstRow < 0 || row != lastRow || column != lastColumn ||
                reset && (row != firstRow || column != firstColumn);
        }

        private void Copy(object sender, ExecutedRoutedEventArgs e)
        {
            if (firstRow < 0) return;
            int top = Math.Min(firstRow, lastRow), bottom = Math.Max(firstRow, lastRow);
            int left = Math.Min(firstColumn, lastColumn), right = Math.Max(firstColumn, lastColumn);
            var text = new StringBuilder();
            for (int row = top; row <= bottom; row++)
            {
                if (row != top) text.AppendLine();
                for (int col = left; col <= right; col++)
                {
                    if (col != left) text.Append('\t');
                    text.Append(sheet.Values[row][col]);
                }
            }
            if (text.Length == 0) return;
            try { Clipboard.SetText(text.ToString()); }
            catch (ExternalException) { }
        }
    }
}
