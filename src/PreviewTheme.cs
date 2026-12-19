using System;
using System.ComponentModel;
using System.Windows.Data;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace TrackpadForceClick
{
    // These brushes belong to the preview UI dispatcher. Updating them also
    // repaints a retained view without rereading its file or resetting its page.
    internal static class PreviewTheme
    {
        [ThreadStatic] private static Palette current;
        private static Palette Colors { get { return current ?? (current=new Palette()); } }
        internal static Brush Body { get { return Colors.Body; } }
        internal static Brush Text { get { return Colors.Text; } }
        internal static Brush Header { get { return Colors.Header; } }
        internal static Brush Line { get { return Colors.Line; } }
        internal static Brush Edge { get { return Colors.Edge; } }
        internal static void Refresh() { if(current!=null)current.Refresh(); }

        // A brush put in a WPF ResourceDictionary can be frozen by the
        // framework. Bind its color so resources stay live for retained views.
        private sealed class Palette : INotifyPropertyChanged
        {
            internal readonly SolidColorBrush Body,Text,Header,Line,Edge,Hover,Accent;
            private bool dark;
            public event PropertyChangedEventHandler PropertyChanged;
            public Color BodyColor { get { return dark ? Color.FromRgb(40,42,47):SystemColors.WindowColor; } }
            public Color TextColor { get { return dark ? Color.FromRgb(241,244,249):SystemColors.WindowTextColor; } }
            public Color HeaderColor { get { return dark ? Color.FromRgb(50,53,60):SystemColors.ControlColor; } }
            public Color LineColor { get { return dark ? Color.FromRgb(59,63,70):SystemColors.ControlLightColor; } }
            public Color EdgeColor { get { return dark ? Color.FromRgb(88,93,105):SystemColors.ControlDarkColor; } }
            public Color HoverColor { get { return dark ? Color.FromRgb(69,79,93):Color.FromRgb(226,239,251); } }
            public Color AccentColor { get { return dark ? Color.FromRgb(101,199,255):SystemColors.HotTrackColor; } }
            internal Palette()
            {
                Refresh();
                Body=Bind("BodyColor");Text=Bind("TextColor");Header=Bind("HeaderColor");Line=Bind("LineColor");
                Edge=Bind("EdgeColor");Hover=Bind("HoverColor");Accent=Bind("AccentColor");
            }
            private SolidColorBrush Bind(string property)
            {
                var brush=new SolidColorBrush();
                BindingOperations.SetBinding(brush,SolidColorBrush.ColorProperty,
                    new Binding(property){ Source=this,Mode=BindingMode.OneWay });
                return brush;
            }
            internal void Refresh()
            {
                dark=SystemDark() && !SystemParameters.HighContrast;
                var changed=PropertyChanged;
                if(changed!=null)changed(this,new PropertyChangedEventArgs(string.Empty));
            }
        }

        private static bool SystemDark()
        {
            try
            {
                using(var key=Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize"))
                {
                    object value=key==null?null:key.GetValue("AppsUseLightTheme");
                    return value is int && (int)value==0;
                }
            }
            catch (UnauthorizedAccessException) { return false; }
            catch (System.Security.SecurityException) { return false; }
            catch (System.IO.IOException) { return false; }
        }

        internal static void Install(FrameworkElement card)
        {
            if(SystemParameters.HighContrast)return;
            Refresh();
            var r=card.Resources;
            r[SystemColors.ControlTextBrushKey]=Text;
            r[SystemColors.WindowTextBrushKey]=Text;
            r[SystemColors.WindowBrushKey]=Body;
            r[SystemColors.ControlBrushKey]=Header;
            r[SystemColors.ControlLightBrushKey]=Line;
            r[SystemColors.ControlDarkBrushKey]=Edge;
            r[SystemColors.HotTrackBrushKey]=Colors.Accent;
            r[SystemColors.ControlLightLightBrushKey]=Colors.Hover;
            r[SystemColors.InactiveSelectionHighlightBrushKey]=Colors.Hover;
            r[SystemColors.InactiveSelectionHighlightTextBrushKey]=Text;
        }

        internal static void StyleButton(Button button)
        {
            if(SystemParameters.HighContrast)return;
            Refresh();
            button.Foreground=Text;
            button.Background=Body;
            button.BorderBrush=Edge;
            var border=new FrameworkElementFactory(typeof(Border),"ButtonSurface");
            border.SetValue(Border.BackgroundProperty,new TemplateBindingExtension(Control.BackgroundProperty));
            border.SetValue(Border.BorderBrushProperty,new TemplateBindingExtension(Control.BorderBrushProperty));
            border.SetValue(Border.BorderThicknessProperty,new Thickness(1));
            border.SetValue(Border.CornerRadiusProperty,new CornerRadius(4));
            border.SetValue(Border.PaddingProperty,new TemplateBindingExtension(Control.PaddingProperty));
            var presenter=new FrameworkElementFactory(typeof(ContentPresenter));
            presenter.SetValue(FrameworkElement.HorizontalAlignmentProperty,HorizontalAlignment.Center);
            presenter.SetValue(FrameworkElement.VerticalAlignmentProperty,VerticalAlignment.Center);
            border.AppendChild(presenter);
            var template=new ControlTemplate(typeof(Button)){ VisualTree=border };
            var hover=new Trigger { Property=Button.IsMouseOverProperty,Value=true };
            hover.Setters.Add(new Setter(Border.BackgroundProperty,
                new DynamicResourceExtension(SystemColors.ControlLightLightBrushKey),"ButtonSurface"));
            template.Triggers.Add(hover);
            var focus=new Trigger { Property=Button.IsKeyboardFocusedProperty,Value=true };
            focus.Setters.Add(new Setter(Border.BorderBrushProperty,
                new DynamicResourceExtension(SystemColors.HotTrackBrushKey),"ButtonSurface"));
            template.Triggers.Add(focus);
            var disabled=new Trigger { Property=Button.IsEnabledProperty,Value=false };
            disabled.Setters.Add(new Setter(UIElement.OpacityProperty,.62,"ButtonSurface"));
            template.Triggers.Add(disabled);
            button.Template=template;
        }
    }
}
