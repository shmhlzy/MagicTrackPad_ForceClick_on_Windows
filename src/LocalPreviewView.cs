using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace TrackpadForceClick
{
    // All presenters are ordinary WPF visuals inside the scaled preview card.
    internal sealed class LocalPreviewView
    {
        private readonly TextBlock title, footer;
        private readonly Border body, footerPanel;
        private readonly Button peekButton;
        private readonly Action<int> pageRequested;
        private Action peekAction;
        private LocalPreviewKind displayedKind;
        private Grid paged;
        private Border pageToolbar;
        private Border pageViewport;
        private ScrollViewer pageScroll;
        private Image pageImage;
        private TextBlock pageNumber;
        private Button previousPage, nextPage;
        private int pageIndex, pageCount;
        private string pageTitle, cadFooter;
        private bool waitingForPage;
        private PowerPointPage previewSlide;
        private WordPage previewWord;

        internal Grid Root { get; private set; }

        internal LocalPreviewView(string initialTitle, Action<int> pageRequested)
        {
            this.pageRequested = pageRequested;
            Root = new Grid { Background = PreviewTheme.Body, UseLayoutRounding = true };
            Root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            Root.RowDefinitions.Add(new RowDefinition());
            Root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

            title = new TextBlock {
                Text = initialTitle ?? string.Empty,
                FontSize = 14,
                FontWeight = FontWeights.SemiBold,
                Foreground = PreviewTheme.Text,
                TextTrimming = TextTrimming.CharacterEllipsis,
                VerticalAlignment = VerticalAlignment.Center
            };
            var header = new Border {
                Background = PreviewTheme.Header,
                BorderBrush = PreviewTheme.Line,
                BorderThickness = new Thickness(0, 0, 0, 1),
                Padding = new Thickness(13, 9, 38, 9),
                Child = title
            };
            body = new Border { Child = Message("正在加载预览…") };
            footer = new TextBlock {
                Name = "PreviewFooter",
                Foreground = PreviewTheme.Text,
                FontSize = 12,
                VerticalAlignment = VerticalAlignment.Center,
                TextWrapping = TextWrapping.Wrap
            };
            peekButton = CreatePeekButton(delegate { if (peekAction != null) peekAction(); });
            var footerItems = new DockPanel();
            DockPanel.SetDock(peekButton, Dock.Right);
            footerItems.Children.Add(peekButton);
            footerItems.Children.Add(footer);
            footerPanel = new Border {
                Background = PreviewTheme.Header,
                BorderBrush = PreviewTheme.Line,
                BorderThickness = new Thickness(0, 1, 0, 0),
                Padding = new Thickness(12, 7, 12, 7),
                Child = footerItems,
                Visibility = Visibility.Collapsed
            };
            Root.Children.Add(header);
            Grid.SetRow(body, 1);
            Root.Children.Add(body);
            Grid.SetRow(footerPanel, 2);
            Root.Children.Add(footerPanel);
        }

        internal void Display(LocalPreviewContent content, BitmapSource pageFrame = null)
        {
            if (!string.IsNullOrEmpty(content.Title)) title.Text = content.Title;
            cadFooter = content.CadFooter;
            bool usesPages = LocalPreviewContent.IsPaged(content.Kind);
            if (pageFrame == null) waitingForPage = false;
            if (!waitingForPage || !usesPages || content.PageIndex != pageIndex)
                DisplayFooter(priorSummary = content.Summary);
            if (!usesPages || content.Kind != displayedKind) ResetPagedView();
            if (content.PowerPoint == PowerPointPreviewState.None) previewSlide = null;
            if (content.Kind != displayedKind || content.PageImage == null ||
                (content.Kind != LocalPreviewKind.RichDocument && content.Word == WordPreviewState.None)) ResetWordPage();
            displayedKind = content.Kind;
            switch (content.Kind)
            {
                case LocalPreviewKind.Details: body.Child = ShowDetails(content); break;
                case LocalPreviewKind.Text: body.Child = ShowText(content.Text); break;
                case LocalPreviewKind.Archive: body.Child = ShowArchive(content.Entries); break;
                case LocalPreviewKind.Pdf:
                case LocalPreviewKind.Visio:
                case LocalPreviewKind.Cad: ShowPage(content, pageFrame); break;
                case LocalPreviewKind.RichDocument:
                    body.Child = content.PageImage == null ? ShowOffice(content) : ShowDocumentPage(content);
                    break;
                case LocalPreviewKind.Office:
                    if (content.PowerPoint != PowerPointPreviewState.None)
                    {
                        if (previewSlide == null) previewSlide = new PowerPointPage();
                        previewSlide.Display(content);
                        body.Child = previewSlide.Root;
                    }
                    else if (content.Word != WordPreviewState.None && content.PageImage != null)
                        body.Child = ShowDocumentPage(content);
                    else body.Child = ShowOffice(content);
                    break;
                default: body.Child = Message("无法显示预览"); break;
            }
        }

        private FrameworkElement ShowDocumentPage(LocalPreviewContent content)
        {
            if (previewWord == null) previewWord = new WordPage(content.Kind == LocalPreviewKind.RichDocument);
            previewWord.Display(content);
            return previewWord.Root;
        }

        internal void ShowError(string message)
        {
            if (string.IsNullOrEmpty(message)) message = "无法加载预览";
            if (paged != null)
            {
                waitingForPage = false;
                UpdatePageButtons();
                DisplayFooter(message);
                return;
            }
            previewSlide = null;
            ResetWordPage();
            body.Child = Message(message);
            DisplayFooter(null);
        }

        internal void Clear()
        {
            ResetPagedView();
            previewSlide = null;
            ResetWordPage();
            body.Child = null;
            SetPeekAction(null);
            cadFooter = null;
            DisplayFooter(null);
        }

        private void ResetWordPage()
        {
            if (previewWord == null) return;
            previewWord.Clear();
            previewWord = null;
        }

        internal void SetPeekAction(Action action, string label = null, bool enabled = true, string tip = null)
        {
            peekAction = action;
            ConfigurePeekButton(peekButton, action != null, label, enabled, tip);
            UpdateFooterVisibility();
        }

        internal static Button CreatePeekButton(Action onClick)
        {
            var button = new Button { Name = "OpenInPeekButton", Padding = new Thickness(7, 3, 7, 3),
                Margin = new Thickness(8, 0, 0, 0), Visibility = Visibility.Collapsed };
            PreviewTheme.StyleButton(button);
            button.Click += delegate { onClick(); };
            return button;
        }

        internal static void ConfigurePeekButton(Button button, bool visible, string label, bool enabled, string tip)
        {
            button.Content = !enabled && visible ? "正在打开 Peek…" : (label ?? "用 PowerToys Peek 预览");
            button.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
            button.IsEnabled = enabled;
            button.ToolTip = tip;
            AutomationProperties.SetHelpText(button, tip ?? string.Empty);
        }

        private void DisplayFooter(string text)
        {
            footer.Text = string.IsNullOrEmpty(cadFooter) ? text ?? string.Empty :
                string.IsNullOrEmpty(text) ? cadFooter : cadFooter + " · " + text;
            UpdateFooterVisibility();
        }

        private void UpdateFooterVisibility()
        {
            footerPanel.Visibility = peekAction != null || !string.IsNullOrWhiteSpace(footer.Text)
                ? Visibility.Visible : Visibility.Collapsed;
        }

        private static TextBlock Message(string text)
        {
            return new TextBlock {
                Text = text,
                Margin = new Thickness(20),
                Foreground = PreviewTheme.Text,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                TextWrapping = TextWrapping.Wrap
            };
        }

        private static FrameworkElement ShowDetails(LocalPreviewContent content)
        {
            var details = new Grid { Margin = new Thickness(18), VerticalAlignment = VerticalAlignment.Center };
            Image artwork = null;
            if (content.Icon != null)
            {
                details.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                details.ColumnDefinitions.Add(new ColumnDefinition());
                details.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                details.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                artwork = new Image {
                    Name = "PreviewDetailArtwork",
                    Source = content.Icon,
                    Width = 144, Height = 144,
                    VerticalAlignment = VerticalAlignment.Center,
                    Stretch = Stretch.Uniform
                };
                RenderOptions.SetBitmapScalingMode(artwork, BitmapScalingMode.HighQuality);
                details.Children.Add(artwork);
            }
            var rows = new Grid { Name = "PreviewDetailProperties" };
            rows.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            rows.ColumnDefinitions.Add(new ColumnDefinition());
            if (content.Issue != LocalPreviewIssue.None)
            {
                rows.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                FrameworkElement notice = CreateIssueNotice(content.Issue);
                Grid.SetColumnSpan(notice, 2);
                rows.Children.Add(notice);
            }
            foreach (var entry in content.Details ?? new KeyValuePair<string, string>[0])
            {
                int row = rows.RowDefinitions.Count;
                rows.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                var label = new TextBlock {
                    Text = entry.Key,
                    Foreground = PreviewTheme.Text,
                    FontWeight = FontWeights.SemiBold,
                    Margin = new Thickness(0, 4, 14, 4)
                };
                var value = new TextBlock {
                    Text = entry.Value,
                    Foreground = PreviewTheme.Text,
                    TextWrapping = TextWrapping.Wrap,
                    Margin = new Thickness(0, 4, 0, 4)
                };
                Grid.SetRow(label, row);
                Grid.SetRow(value, row);
                Grid.SetColumn(value, 1);
                rows.Children.Add(label);
                rows.Children.Add(value);
            }
            details.Children.Add(rows);
            var scroll = new ScrollViewer {
                Name = "PreviewDetailsScroll",
                Content = details,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto
            };
            if (artwork != null)
            {
                Action arrange = delegate { ArrangeDetails(scroll, artwork, rows); };
                scroll.Loaded += delegate { arrange(); };
                scroll.SizeChanged += delegate { arrange(); };
            }
            return scroll;
        }

        private static FrameworkElement CreateIssueNotice(LocalPreviewIssue issue)
        {
            string label;
            Color background, foreground;
            switch (issue)
            {
                case LocalPreviewIssue.PasswordRequired:
                    label = "需要密码";
                    background = Color.FromRgb(255, 242, 204);
                    foreground = Color.FromRgb(111, 65, 9);
                    break;
                case LocalPreviewIssue.Damaged:
                    label = "文件损坏";
                    background = Color.FromRgb(255, 231, 232);
                    foreground = Color.FromRgb(135, 33, 44);
                    break;
                case LocalPreviewIssue.CloudOnly:
                case LocalPreviewIssue.CloudIncomplete:
                    label = issue == LocalPreviewIssue.CloudOnly ? "文件仅存在于云端" : "文件内容尚未完整下载";
                    background = Color.FromRgb(222, 240, 252);
                    foreground = Color.FromRgb(28, 84, 123);
                    break;
                case LocalPreviewIssue.NetworkUnavailable:
                    label = "网络位置当前不可用";
                    background = Color.FromRgb(231, 238, 248);
                    foreground = Color.FromRgb(39, 64, 105);
                    break;
                case LocalPreviewIssue.NetworkTimeout:
                    label = "网络文件读取超时";
                    background = Color.FromRgb(231, 238, 248);
                    foreground = Color.FromRgb(39, 64, 105);
                    break;
                case LocalPreviewIssue.NetworkUnreadable:
                    label = "无法读取网络文件";
                    background = Color.FromRgb(231, 238, 248);
                    foreground = Color.FromRgb(39, 64, 105);
                    break;
                case LocalPreviewIssue.NetworkBusy:
                    label = "网络预览仍在等待先前的读取";
                    background = Color.FromRgb(231, 238, 248);
                    foreground = Color.FromRgb(39, 64, 105);
                    break;
                case LocalPreviewIssue.DwgNoThumbnail:
                case LocalPreviewIssue.VisioNoPreview:
                case LocalPreviewIssue.DwfNoPreview:
                case LocalPreviewIssue.DxfNoGeometry:
                    label = issue == LocalPreviewIssue.DwgNoThumbnail ? "无缩略图预览" :
                        issue == LocalPreviewIssue.DxfNoGeometry ? "无可预览的二维图形" : "无内嵌预览图";
                    background = Color.FromRgb(231, 238, 248);
                    foreground = Color.FromRgb(39, 64, 105);
                    break;
                case LocalPreviewIssue.ImageFileTooLarge:
                case LocalPreviewIssue.ImageTooManyPixels:
                    label = "图片过大";
                    background = Color.FromRgb(255, 242, 204);
                    foreground = Color.FromRgb(111, 65, 9);
                    break;
                case LocalPreviewIssue.DwgTooLarge:
                case LocalPreviewIssue.DwgRenderFailed:
                case LocalPreviewIssue.DwgRenderTimeout:
                case LocalPreviewIssue.DwgRenderRestricted:
                case LocalPreviewIssue.DwgRuntimeMissing:
                    label = issue == LocalPreviewIssue.DwgTooLarge ? "图纸超过 128 MiB" :
                        issue == LocalPreviewIssue.DwgRenderRestricted ? "普通权限无法读取图纸" :
                        issue == LocalPreviewIssue.DwgRuntimeMissing ? "CAD 组件缺失或校验失败" :
                        issue == LocalPreviewIssue.DwgRenderTimeout ? "DWG 高清预览超时" : "无法生成 DWG 高清预览";
                    background = Color.FromRgb(231, 238, 248);
                    foreground = Color.FromRgb(39, 64, 105);
                    break;
                default:
                    label = "无法读取";
                    background = Color.FromRgb(231, 238, 248);
                    foreground = Color.FromRgb(39, 64, 105);
                    break;
            }
            Brush text = SystemParameters.HighContrast ? SystemColors.HighlightTextBrush : FrozenBrush(foreground);
            return new Border {
                Name = "PreviewIssueNotice",
                Background = SystemParameters.HighContrast ? SystemColors.HighlightBrush : FrozenBrush(background),
                BorderBrush = text,
                BorderThickness = new Thickness(3, 0, 0, 0),
                CornerRadius = new CornerRadius(4),
                Padding = new Thickness(11, 7, 11, 7),
                Margin = new Thickness(0, 0, 0, 12),
                Child = new TextBlock {
                    Name = "PreviewIssueText",
                    Text = label, FontWeight = FontWeights.Bold, FontSize = 16,
                    Foreground = text, TextWrapping = TextWrapping.Wrap
                }
            };
        }

        private static Brush FrozenBrush(Color color)
        {
            var brush = new SolidColorBrush(color);
            brush.Freeze();
            return brush;
        }

        private static void ArrangeDetails(ScrollViewer scroll, Image artwork, Grid rows)
        {
            if (scroll.ActualWidth <= 0 || scroll.ActualHeight <= 0) return;
            // The card is laid out in DIPs before its transform animates. A
            // narrow viewport can scroll the rows below an unchanged image.
            double width = Math.Max(1, scroll.ActualWidth - 36 - SystemParameters.VerticalScrollBarWidth);
            double height = Math.Max(1, scroll.ActualHeight - 36);
            bool stacked = width < 390;
            double extent = stacked
                ? Math.Min(172, Math.Min(width * .58, Math.Max(78, height * .60)))
                : Math.Min(196, Math.Min(width * .43, Math.Max(64, height - 6)));
            artwork.Width = artwork.Height = Math.Floor(Math.Max(1, extent));
            artwork.Margin = stacked ? new Thickness(0, 0, 0, 14) : new Thickness(0, 0, 22, 0);
            artwork.HorizontalAlignment = stacked ? HorizontalAlignment.Center : HorizontalAlignment.Left;
            Grid.SetColumnSpan(artwork, stacked ? 2 : 1);
            Grid.SetColumnSpan(rows, stacked ? 2 : 1);
            Grid.SetColumn(rows, stacked ? 0 : 1);
            Grid.SetRow(rows, stacked ? 1 : 0);
        }

        private static FrameworkElement ShowText(string text)
        {
            if (string.IsNullOrEmpty(text)) return Message("文件没有文本内容");
            var editor = new TextBox {
                Text = text,
                FontFamily = new FontFamily("Consolas, Microsoft YaHei UI"),
                FontSize = 13,
                IsReadOnly = true,
                AcceptsReturn = true,
                TextWrapping = TextWrapping.NoWrap,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                Background = PreviewTheme.Body,
                Foreground = PreviewTheme.Text,
                BorderThickness = new Thickness(0),
                Padding = new Thickness(12, 8, 12, 8)
            };
            AutomationProperties.SetName(editor, "文件文本");
            return editor;
        }

        private static FrameworkElement ShowArchive(LocalArchiveItem[] entries)
        {
            if (entries == null || entries.Length == 0) return Message("压缩包没有可显示的条目");
            var label = new FrameworkElementFactory(typeof(TextBlock));
            label.SetBinding(TextBlock.TextProperty, new Binding("Caption"));
            label.SetValue(FrameworkElement.MarginProperty, new Thickness(3, 2, 4, 2));
            var template = new HierarchicalDataTemplate(typeof(ArchiveRow)) {
                ItemsSource = new Binding("Children"),
                VisualTree = label
            };
            var tree = new TreeView {
                ItemsSource = WrapEntries(entries),
                ItemTemplate = template,
                Background = PreviewTheme.Body,
                Foreground = PreviewTheme.Text,
                BorderThickness = new Thickness(0),
                Padding = new Thickness(8, 6, 8, 6)
            };
            VirtualizingStackPanel.SetIsVirtualizing(tree, true);
            VirtualizingStackPanel.SetVirtualizationMode(tree, VirtualizationMode.Recycling);
            ScrollViewer.SetCanContentScroll(tree, true);
            ScrollViewer.SetHorizontalScrollBarVisibility(tree, ScrollBarVisibility.Auto);
            AutomationProperties.SetName(tree, "压缩包目录");
            return tree;
        }

        private static FrameworkElement ShowOffice(LocalPreviewContent content)
        {
            if (content.Excel != null) return ExcelSheetView.Show(content.Excel);
            if (content.Table != null && content.Table.Length != 0)
            {
                var table = new DataGrid {
                    ItemsSource = content.Table, AutoGenerateColumns = false, IsReadOnly = true,
                    CanUserAddRows = false, CanUserDeleteRows = false, CanUserSortColumns = false,
                    CanUserReorderColumns = false, EnableRowVirtualization = true, EnableColumnVirtualization = true,
                    HeadersVisibility = DataGridHeadersVisibility.Column, SelectionUnit = DataGridSelectionUnit.CellOrRowHeader,
                    Background = PreviewTheme.Body, Foreground = PreviewTheme.Text,
                    RowBackground = PreviewTheme.Body, AlternatingRowBackground = PreviewTheme.Header,
                    BorderThickness = new Thickness(0)
                };
                var headerStyle=new Style(typeof(System.Windows.Controls.Primitives.DataGridColumnHeader));
                headerStyle.Setters.Add(new Setter(Control.ForegroundProperty,
                    new DynamicResourceExtension(SystemColors.ControlTextBrushKey)));
                headerStyle.Setters.Add(new Setter(Control.BackgroundProperty,
                    new DynamicResourceExtension(SystemColors.ControlBrushKey)));
                table.ColumnHeaderStyle=headerStyle;
                int count = content.Table.Max(row => row.Length);
                for (int i = 0; i < count; i++)
                    table.Columns.Add(new DataGridTextColumn {
                        Header = ColumnName(i), Binding = new Binding("[" + i + "]"), Width = new DataGridLength(120)
                    });
                AutomationProperties.SetName(table, "工作表预览");
                return table;
            }

            if (content.PageImage == null)
                return string.IsNullOrWhiteSpace(content.Text) ? Message("文档没有可显示的正文") : ShowText(content.Text);

            var illustration = new Image { Name = "OfficePreviewArtwork", Source = content.PageImage, Stretch = Stretch.Uniform, Margin = new Thickness(10) };
            AutomationProperties.SetName(illustration, "文档缩略图");
            if (string.IsNullOrWhiteSpace(content.Text)) return illustration;
            var both = new Grid();
            both.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            both.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            both.Children.Add(illustration);
            FrameworkElement text = ShowText(content.Text);
            Grid.SetRow(text, 1);
            both.Children.Add(text);
            return both;
        }

        private sealed class WordPage
        {
            private readonly Image page = new Image { Name = "WordPreviewPage", Stretch = Stretch.Uniform,
                HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(12) };
            private readonly MenuItem copy = new MenuItem { Header = "复制正文节选" };
            private string text;
            internal readonly ScrollViewer Root = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, Focusable = true,
                Background = PreviewTheme.Header };

            internal WordPage(bool richDocument)
            {
                if (richDocument) page.Name = "RichDocumentPreviewPage";
                Root.Content = page;
                AutomationProperties.SetName(page, richDocument ? "格式化文档预览" : "Word 首页排版预览");
                Root.SizeChanged += delegate { ResizePage(); };
                copy.Click += delegate { CopyText(); };
                var contextMenu = new ContextMenu();
                contextMenu.Items.Add(copy);
                Root.ContextMenu = contextMenu;
                Root.CommandBindings.Add(new CommandBinding(ApplicationCommands.Copy, delegate { CopyText(); },
                    (_, e) => e.CanExecute = !string.IsNullOrEmpty(text)));
            }

            internal void Display(LocalPreviewContent content)
            {
                page.Source = content.PageImage;
                page.Tag = content.Word;
                text = content.Text;
                copy.IsEnabled = !string.IsNullOrEmpty(text);
                ResizePage();
            }

            private void ResizePage()
            {
                double width = Root.ActualWidth - page.Margin.Left - page.Margin.Right - SystemParameters.VerticalScrollBarWidth;
                if (width > 0) page.Width = Math.Min(960, width);
            }

            internal void Clear()
            {
                page.Source = null;
                text = null;
                copy.IsEnabled = false;
            }

            private void CopyText()
            {
                if (string.IsNullOrEmpty(text)) return;
                try { Clipboard.SetText(text); }
                catch (System.Runtime.InteropServices.ExternalException) { }
            }
        }

        private sealed class PowerPointPage
        {
            private readonly Border canvas = new Border { Background = PreviewTheme.Line, Padding = new Thickness(12) };
            private readonly Image image = new Image {
                Name = "PowerPointSlideArtwork", Stretch = Stretch.Uniform,
                HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center
            };
            private readonly Border notesPanel = new Border {
                BorderBrush = PreviewTheme.Line, BorderThickness = new Thickness(0, 1, 0, 0),
                Padding = new Thickness(14, 7, 14, 7), Visibility = Visibility.Collapsed, MaxHeight = 174
            };
            private readonly TextBox notes = new TextBox {
                Name = "PowerPointSpeakerNotes", IsReadOnly = true, TextWrapping = TextWrapping.Wrap,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto, BorderThickness = new Thickness(0),
                Background = PreviewTheme.Body, Foreground = PreviewTheme.Text, Padding = new Thickness(0)
            };
            private string fallback;
            internal readonly Grid Root = new Grid { Name = "PowerPointPage" };

            internal PowerPointPage()
            {
                AutomationProperties.SetName(image, "首张幻灯片");
                AutomationProperties.SetName(notes, "演讲者备注");
                Root.RowDefinitions.Add(new RowDefinition());
                Root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                Root.Children.Add(canvas);
                var label = new TextBlock {
                    Text = "演讲者备注", FontWeight = FontWeights.SemiBold, Foreground = PreviewTheme.Text,
                    Margin = new Thickness(0, 0, 0, 4)
                };
                var panel = new DockPanel();
                DockPanel.SetDock(label, Dock.Top);
                panel.Children.Add(label);
                panel.Children.Add(notes);
                notesPanel.Child = panel;
                Grid.SetRow(notesPanel, 1);
                Root.Children.Add(notesPanel);
                Root.SizeChanged += delegate { notesPanel.MaxHeight = Math.Min(174, Root.ActualHeight / 3); };
            }

            internal void Display(LocalPreviewContent content)
            {
                Root.Tag = content.PowerPoint;
                string currentNotes = content.SpeakerNotes ?? string.Empty;
                if (notes.Text != currentNotes) notes.Text = currentNotes;
                notesPanel.Visibility = string.IsNullOrWhiteSpace(currentNotes) ? Visibility.Collapsed : Visibility.Visible;
                if (content.PageImage != null)
                {
                    image.Source = content.PageImage;
                    image.Tag = content.PowerPoint;
                    if (canvas.Child != image) canvas.Child = image;
                    return;
                }
                image.Source = null;
                string text = string.IsNullOrWhiteSpace(content.Text) ? string.Empty : content.Text;
                if (canvas.Child == image || canvas.Child == null || fallback != text)
                    canvas.Child = text.Length == 0 ? Message("此页没有可显示的内容") : ShowText(text);
                fallback = text;
            }
        }

        private static string ColumnName(int index)
        {
            string name = string.Empty;
            for (int column = index + 1; column > 0; column = (column - 1) / 26)
                name = (char)('A' + (column - 1) % 26) + name;
            return name;
        }

        private static ArchiveRow[] WrapEntries(LocalArchiveItem[] entries)
        {
            return entries == null ? new ArchiveRow[0] : entries.Select(entry => new ArchiveRow(entry)).ToArray();
        }

        private sealed class ArchiveRow
        {
            private readonly LocalArchiveItem entry;
            private ArchiveRow[] children;

            internal ArchiveRow(LocalArchiveItem entry) { this.entry = entry; }

            public string Caption
            {
                get
                {
                    return entry.IsFolder ? entry.Name + "/" :
                        entry.Name + "    " + LocalPreviewContent.FormatSize(entry.Length);
                }
            }

            public IEnumerable<ArchiveRow> Children
            {
                get { return entry.IsFolder ? children ?? (children = WrapEntries(entry.Children)) : null; }
            }
        }

        private void ShowPage(LocalPreviewContent content, BitmapSource frame)
        {
            bool diagram = content.Kind != LocalPreviewKind.Pdf;
            frame = frame ?? content.PageImage;
            if (frame == null && !diagram)
            {
                ShowError("无法显示 PDF 页面");
                return;
            }
            bool firstPage = paged == null;
            if (firstPage) CreatePagedView(content.Kind);
            pageImage.Source = frame;
            if (diagram)
                pageViewport.Child = frame != null ? (FrameworkElement)pageImage :
                    content.Kind == LocalPreviewKind.Cad ? Message(content.Text ?? "此页没有可预览的图形") :
                        string.IsNullOrWhiteSpace(content.Text) ? Message("此页没有可预览的图形或文字") : ShowText(content.Text);
            pageCount = Math.Max(1, content.PageCount);
            pageToolbar.Visibility = content.Kind == LocalPreviewKind.Cad && pageCount == 1
                ? Visibility.Collapsed : Visibility.Visible;
            pageTitle = content.PageTitle;
            int index = Math.Max(0, Math.Min(content.PageIndex, pageCount - 1));
            if (firstPage || index != pageIndex)
            {
                if (pageScroll != null) pageScroll.ScrollToTop();
                waitingForPage = false;
            }
            pageIndex = index;
            UpdatePageButtons();
        }

        private void CreatePagedView(LocalPreviewKind kind)
        {
            bool diagram = kind != LocalPreviewKind.Pdf;
            paged = new Grid();
            paged.RowDefinitions.Add(new RowDefinition());
            paged.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            pageImage = new Image {
                Name = "PreviewPageImage",
                Stretch = Stretch.Uniform,
                VerticalAlignment = diagram ? VerticalAlignment.Center : VerticalAlignment.Top,
                HorizontalAlignment = HorizontalAlignment.Center
            };
            AutomationProperties.SetName(pageImage, kind == LocalPreviewKind.Cad ? "CAD 图纸" :
                kind == LocalPreviewKind.Visio ? "Visio 图纸" : "PDF 页面");
            pageViewport = new Border();
            if (diagram)
            {
                pageViewport.Background = PreviewTheme.Line;
                pageViewport.Padding = new Thickness(12);
                pageViewport.Child = pageImage;
            }
            else
            {
                pageScroll = new ScrollViewer {
                    Content = pageImage,
                    Padding = new Thickness(5),
                    Background = PreviewTheme.Line,
                    VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                    HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
                };
                pageScroll.SizeChanged += delegate {
                    if (pageScroll != null)
                        pageImage.Width = Math.Max(1, pageScroll.ActualWidth - SystemParameters.VerticalScrollBarWidth - 10);
                };
                pageViewport.Child = pageScroll;
            }
            previousPage = new Button { Content = "上一页", Padding = new Thickness(7, 3, 7, 3) };
            nextPage = new Button { Content = "下一页", Padding = new Thickness(7, 3, 7, 3) };
            PreviewTheme.StyleButton(previousPage);
            PreviewTheme.StyleButton(nextPage);
            AutomationProperties.SetName(previousPage, "上一页");
            AutomationProperties.SetName(nextPage, "下一页");
            previousPage.Click += delegate { RequestPage(pageIndex - 1); };
            nextPage.Click += delegate { RequestPage(pageIndex + 1); };
            pageNumber = new TextBlock {
                Name = "PreviewPageNumber",
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(9, 0, 9, 0),
                Foreground = PreviewTheme.Text,
                TextTrimming = TextTrimming.CharacterEllipsis
            };
            var navigation = new StackPanel {
                Orientation = Orientation.Horizontal,
                Margin = new Thickness(0, 5, 0, 5),
                HorizontalAlignment = HorizontalAlignment.Center
            };
            navigation.Children.Add(previousPage);
            navigation.Children.Add(pageNumber);
            navigation.Children.Add(nextPage);
            var toolbar = pageToolbar = new Border { Background = PreviewTheme.Header, Child = navigation };
            toolbar.SizeChanged += delegate {
                if (pageNumber != null)
                    pageNumber.MaxWidth = Math.Max(48, toolbar.ActualWidth - previousPage.ActualWidth - nextPage.ActualWidth - 22);
            };
            Grid.SetRow(toolbar, 1);
            paged.Children.Add(pageViewport);
            paged.Children.Add(toolbar);
            body.Child = paged;
        }

        private string priorSummary;
        internal void CancelPageWait()
        {
            if (!waitingForPage) return;
            waitingForPage = false;
            DisplayFooter(priorSummary);
            UpdatePageButtons();
        }

        private void RequestPage(int page)
        {
            if (waitingForPage || pageRequested == null || page < 0 || page >= pageCount) return;
            waitingForPage = true;
            UpdatePageButtons();
            DisplayFooter(string.Format("正在加载第 {0} 页…", page + 1));
            pageRequested(page);
        }

        private void UpdatePageButtons()
        {
            string position = string.Format("{0} / {1}", pageIndex + 1, pageCount);
            pageNumber.Text = string.IsNullOrWhiteSpace(pageTitle) ? position : position + "  ·  " + pageTitle;
            pageNumber.ToolTip = pageTitle;
            previousPage.IsEnabled = !waitingForPage && pageRequested != null && pageIndex > 0;
            nextPage.IsEnabled = !waitingForPage && pageRequested != null && pageIndex + 1 < pageCount;
        }

        private void ResetPagedView()
        {
            if (pageImage != null) pageImage.Source = null;
            paged = null;
            pageViewport = null;
            pageToolbar = null;
            pageScroll = null;
            pageImage = null;
            pageNumber = null;
            previousPage = nextPage = null;
            pageTitle = null;
            waitingForPage = false;
        }
    }
}
