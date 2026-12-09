using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;

namespace TrackpadForceClick
{
    internal static class PreviewCloseButtonStyle
    {
        private const string Surface = "CloseSurface";
        private const string Glyph = "CloseGlyph";
        private static readonly Brush Hover = CreateBrush(196, 43, 28);
        private static readonly Brush Pressed = CreateBrush(164, 38, 44);
        private static readonly Geometry Cross = CreateGlyph();
        [ThreadStatic] private static ControlTemplate regularTemplate;
        [ThreadStatic] private static ControlTemplate highContrastTemplate;

        internal static void Apply(Button button)
        {
            if (SystemParameters.HighContrast)
                button.Template = highContrastTemplate ?? (highContrastTemplate = CreateTemplate(true));
            else
                button.Template = regularTemplate ?? (regularTemplate = CreateTemplate(false));
            button.FocusVisualStyle = null;
            button.ToolTip = "关闭预览";
        }

        private static ControlTemplate CreateTemplate(bool highContrast)
        {
            var surface = new FrameworkElementFactory(typeof(Border), Surface);
            surface.SetValue(Border.BackgroundProperty, Brushes.Transparent);
            surface.SetValue(Border.CornerRadiusProperty, new CornerRadius(6));
            surface.SetValue(Border.BorderThicknessProperty, new Thickness(1));
            surface.SetValue(Border.SnapsToDevicePixelsProperty, true);

            var glyph = new FrameworkElementFactory(typeof(Path), Glyph);
            glyph.SetValue(Path.DataProperty, Cross);
            glyph.SetValue(Path.WidthProperty, 12d);
            glyph.SetValue(Path.HeightProperty, 12d);
            glyph.SetValue(Path.HorizontalAlignmentProperty, HorizontalAlignment.Center);
            glyph.SetValue(Path.VerticalAlignmentProperty, VerticalAlignment.Center);
            glyph.SetValue(Path.StretchProperty, Stretch.Uniform);
            glyph.SetValue(Path.StrokeThicknessProperty, 1.5d);
            glyph.SetValue(Path.StrokeStartLineCapProperty, PenLineCap.Round);
            glyph.SetValue(Path.StrokeEndLineCapProperty, PenLineCap.Round);
            glyph.SetValue(Path.IsHitTestVisibleProperty, false);
            glyph.SetResourceReference(Path.StrokeProperty, SystemColors.ControlTextBrushKey);
            surface.AppendChild(glyph);

            var template = new ControlTemplate(typeof(Button)) { VisualTree = surface };
            object activeText = highContrast ? (object)new DynamicResourceExtension(SystemColors.HighlightTextBrushKey) : Brushes.White;
            object activeBackground = new DynamicResourceExtension(SystemColors.HighlightBrushKey);
            template.Triggers.Add(PaintState(Button.IsMouseOverProperty, highContrast ? activeBackground : Hover, activeText));
            template.Triggers.Add(PaintState(Button.IsPressedProperty, highContrast ? activeBackground : Pressed, activeText));
            var focus = new Trigger { Property = Button.IsKeyboardFocusedProperty, Value = true };
            focus.Setters.Add(new Setter(Border.BorderBrushProperty,
                new DynamicResourceExtension(highContrast ? SystemColors.ControlTextBrushKey : SystemColors.HotTrackBrushKey), Surface));
            template.Triggers.Add(focus);
            return template;
        }

        private static Trigger PaintState(DependencyProperty property, object background, object stroke)
        {
            var state = new Trigger { Property = property, Value = true };
            state.Setters.Add(new Setter(Border.BackgroundProperty, background, Surface));
            state.Setters.Add(new Setter(Path.StrokeProperty, stroke, Glyph));
            return state;
        }

        private static Geometry CreateGlyph()
        {
            Geometry glyph = Geometry.Parse("M 1,1 L 10,10 M 10,1 L 1,10");
            glyph.Freeze();
            return glyph;
        }

        private static Brush CreateBrush(byte red, byte green, byte blue)
        {
            var brush = new SolidColorBrush(Color.FromRgb(red, green, blue));
            brush.Freeze();
            return brush;
        }
    }
}
