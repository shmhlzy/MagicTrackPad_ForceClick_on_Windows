using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using PixelPoint = System.Drawing.Point;
using PixelRect = System.Drawing.Rectangle;
using PixelSize = System.Drawing.Size;

namespace TrackpadForceClick
{
    // A single composited surface spans both screen rectangles. The underlying
    // Explorer view holds focus throughout the physical press.
    internal sealed class PeekImageWindow
    {
        private const int ExStyle = -20;
        private const int Transparent = 0x20;
        private const int NoActivate = 0x08000000;
        private const int Disabled = 0x08000000;
        private const double ResumeStepMilliseconds = 1000.0 / 48;
        private const int WindowDpiChanged = 0x02e0;
        private const int WindowDisplayChanged = 0x007e;
        private const int WindowSettingChanged = 0x001a;
        private const int SetWorkArea = 0x002f;
        private static readonly Brush ImageBackground = SolidBrush(Color.FromRgb(32, 32, 32));
        private static readonly Brush PlaceholderBackground = SolidBrush(Color.FromArgb(176, 42, 45, 48));
        private static readonly Brush PreviewOutlineBrush = SolidBrush(Color.FromArgb(120, 120, 120, 120));
        private static PeekImageWindow active;
        private static PeekImageWindow retiring;
        private static PeekImageWindow prepared;
        private readonly HwndSource source;
        private readonly PixelRect surfaceBounds, anchor, destination;
        private readonly Grid card;
        private readonly Image previewImage;
        private readonly Border previewBackground;
        private readonly Border imageFrame, contentOutline;
        private readonly Grid imageHeader;
        private readonly TextBlock imageInformation;
        private LocalPreviewView contentView;
        private readonly Button closeButton;
        private readonly Button imagePeekButton;
        private Action peekAction;
        private string peekLabel, peekTip;
        private bool peekEnabled;
        private readonly ScaleTransform scale = new ScaleTransform();
        private readonly TranslateTransform translation = new TranslateTransform();
        private readonly Action onClosed;
        private bool passiveHover;
        private readonly double dipX, dipY;
        private System.Windows.Forms.Timer closeDeadline;
        private Rect from, to, visualBounds;
        private BitmapSource motionImage, pendingImage;
        private LocalPreviewContent pendingContent;
        private TimeSpan? lastFrame;
        private double elapsedMilliseconds;
        private double startOpacity;
        private int duration;
        private bool rendering, animationComplete, detailVisible, retained, closing, disposed;
        private int coveredHitTests;

        internal IntPtr Handle { get { return disposed ? IntPtr.Zero : source.Handle; } }
        internal PixelRect VisibleBounds { get; private set; }
        internal PixelRect DestinationBounds { get { return destination; } }
        internal PixelRect VisibleImageBounds
        {
            get
            {
                if (disposed || contentView != null || previewImage.Source == null ||
                    previewImage.ActualWidth <= 0 || previewImage.ActualHeight <= 0)
                    return PixelRect.Empty;
                Rect inner = previewImage.TransformToAncestor(card)
                    .TransformBounds(new Rect(new Point(0, 0), previewImage.RenderSize));
                double x = VisibleBounds.Width / card.Width;
                double y = VisibleBounds.Height / card.Height;
                return PixelRect.FromLTRB(
                    VisibleBounds.Left + (int)Math.Round(inner.Left * x),
                    VisibleBounds.Top + (int)Math.Round(inner.Top * y),
                    VisibleBounds.Left + (int)Math.Round(inner.Right * x),
                    VisibleBounds.Top + (int)Math.Round(inner.Bottom * y));
            }
        }
        internal long FirstFrameTimestamp { get; private set; }
        internal bool HasRendered { get { return FirstFrameTimestamp != 0; } }
        internal bool ClosedByUser { get; private set; }
        internal bool IsClosing { get { return closing || disposed; } }

        internal static PeekImageWindow Show(BitmapSource image, PixelRect anchor, PixelRect workArea,
            Action onClosed, bool thumbnail = false, string imageInformation = null, string title = null,
            bool passiveHover = false)
        {
            MakeRoomForReplacement();
            var next = new PeekImageWindow(image, anchor, workArea, onClosed, thumbnail,
                title: title, initialImageInformation: imageInformation, passiveHover: passiveHover);
            return ReplaceActive(next);
        }

        internal static PeekImageWindow ShowContent(PixelRect anchor, PixelRect workArea, string title,
            LocalPreviewKind kind, Action onClosed, Action<int> pageRequested, bool passiveHover = false)
        {
            MakeRoomForReplacement();
            var next = new PeekImageWindow(null, anchor, workArea, onClosed, false, false, title, kind, pageRequested,
                passiveHover: passiveHover);
            return ReplaceActive(next);
        }

        private static void MakeRoomForReplacement()
        {
            // One outgoing animation can overlap the current preview. A third
            // request may interrupt the oldest animation, never the current view.
            if (active != null && retiring != null) retiring.Dismiss();
        }

        private static PeekImageWindow ReplaceActive(PeekImageWindow next)
        {
            // The new source was shown at the top of the topmost group. Only
            // start retiring the previous view once that creation has succeeded.
            var previous = active;
            active = next;
            if (previous != null)
            {
                retiring = previous;
                previous.Close();
            }
            return next;
        }

        internal static void CloseActive()
        {
            if (active != null) active.Close();
        }

        internal static void DismissActive()
        {
            var current = active;
            var outgoing = retiring;
            if (current != null) current.Dismiss();
            if (outgoing != null) outgoing.Dismiss();
        }

        internal static void Prepare()
        {
            if (prepared != null) return;
            try
            {
                var image = BitmapSource.Create(1, 1, 96, 96, PixelFormats.Bgra32, null, new byte[4], 4);
                var bounds = new PixelRect(0, 0, 1, 1);
                // Keep the tiny, never-shown source alive so there is still
                // a WPF presentation source between preview gestures.
                prepared = new PeekImageWindow(image, bounds, bounds, null, false, true);
            }
            catch (Exception ex) { Debug.WriteLine(ex); }
        }

        internal static void Shutdown()
        {
            DismissActive();
            if (prepared == null) return;
            prepared.Dismiss();
            prepared = null;
        }

        private PeekImageWindow(BitmapSource image, PixelRect origin, PixelRect workArea,
            Action onClosed, bool thumbnail, bool prepare = false, string title = null,
            LocalPreviewKind kind = LocalPreviewKind.None, Action<int> pageRequested = null,
            string initialImageInformation = null, bool passiveHover = false)
        {
            this.onClosed = onClosed;
            this.passiveHover = passiveHover;
            motionImage = thumbnail ? image : null;
            detailVisible = !thumbnail && image != null;
            var imageSize = image != null ? new PixelSize(image.PixelWidth, image.PixelHeight) :
                PlaceholderSize(origin.Size);
            thumbnail |= image == null;
            bool picture = kind == LocalPreviewKind.None;
            anchor = !picture ? origin :
                PreviewWindowLayout.Position(thumbnail ? PreviewWindowLayout.FitThumbnail(imageSize, origin.Size) :
                    PeekImagePreviewer.Fit(imageSize, PixelSize.Empty, origin.Size), origin);

            var settings = new HwndSourceParameters(picture ?
                "TrackpadForceClick Image Preview" : "TrackpadForceClick File Preview") {
                // A disabled popup is also skipped when checking the window under the pen.
                WindowStyle = unchecked((int)0x80000000) | (passiveHover ? Disabled : 0), // WS_POPUP | WS_DISABLED
                ExtendedWindowStyle = NoActivate | Transparent | 0x80, // WS_EX_TOOLWINDOW
                UsesPerPixelOpacity = true,
                PositionX = anchor.X,
                PositionY = anchor.Y,
                Width = Math.Max(1, anchor.Width),
                Height = Math.Max(1, anchor.Height)
            };
            source = new HwndSource(settings);
            try
            {
                // HwndSource is positioned first so its DIP transform is for
                // this monitor even when the primary display has another DPI.
                Matrix toDip = source.CompositionTarget.TransformFromDevice;
                dipX = toDip.M11;
                dipY = toDip.M22;
                destination = PreviewWindowLayout.Position(picture ?
                    PreviewWindowLayout.ImageSize(imageSize, workArea.Size, dipX, dipY, thumbnail) :
                    PreviewWindowLayout.ContentSize(kind, workArea.Size, dipX, dipY), workArea);
                surfaceBounds = PixelRect.Union(anchor, destination);
                var canvas = new Canvas();
                var transforms = new TransformGroup();
                transforms.Children.Add(scale);
                transforms.Children.Add(translation);
                card = new Grid {
                    Width = destination.Width * dipX,
                    Height = destination.Height * dipY,
                    RenderTransform = transforms
                };
                var cardBounds = new Rect(0, 0, card.Width, card.Height);
                var clip = new RectangleGeometry(cardBounds, 8, 8);
                clip.Freeze();
                card.Clip = clip;
                PreviewTheme.Install(card);
                previewImage = new Image { Source = image, Stretch = Stretch.Uniform };
                previewBackground = new Border {
                    Background = image == null ? PlaceholderBackground : ImageBackground,
                    Child = previewImage
                };
                contentOutline = new Border {
                    BorderBrush = PreviewOutlineBrush,
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(8),
                    IsHitTestVisible = false
                };
                closeButton = new Button {
                    Name = "PreviewCloseButton",
                    Content = "×",
                    Width = 30, Height = 24,
                    HorizontalAlignment = HorizontalAlignment.Right,
                    VerticalAlignment = VerticalAlignment.Center,
                    Visibility = Visibility.Collapsed
                };
                PreviewCloseButtonStyle.Apply(closeButton);
                System.Windows.Automation.AutomationProperties.SetName(closeButton, "关闭预览");
                closeButton.Click += delegate { CloseFromUser(); };
                if (picture)
                {
                    var fileName = new TextBlock {
                        Name = "PreviewImageTitle",
                        Text = title ?? string.Empty,
                        ToolTip = title,
                        FontSize = 14,
                        FontWeight = FontWeights.SemiBold,
                        Foreground = PreviewTheme.Text,
                        TextTrimming = TextTrimming.CharacterEllipsis,
                        VerticalAlignment = VerticalAlignment.Center
                    };
                    imageHeader = new Grid();
                    imageHeader.ColumnDefinitions.Add(new ColumnDefinition());
                    imageHeader.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(36) });
                    imageHeader.Children.Add(fileName);
                    Grid.SetColumn(closeButton, 1);
                    imageHeader.Children.Add(closeButton);
                    var heading = new Border {
                        Child = imageHeader,
                        Background = PreviewTheme.Header,
                        BorderBrush = PreviewTheme.Line,
                        BorderThickness = new Thickness(0, 0, 0, 1),
                        Padding = new Thickness(10, 0, 4, 0),
                        SnapsToDevicePixels = true
                    };
                    imageInformation = new TextBlock {
                        Name = "PreviewImageInformation",
                        Text = initialImageInformation ?? string.Empty,
                        FontSize = 12,
                        Foreground = PreviewTheme.Text,
                        TextTrimming = TextTrimming.CharacterEllipsis,
                        VerticalAlignment = VerticalAlignment.Center
                    };
                    imagePeekButton = LocalPreviewView.CreatePeekButton(delegate {
                        if (retained && !closing && peekAction != null) peekAction();
                    });
                    var footerItems = new DockPanel();
                    DockPanel.SetDock(imagePeekButton, Dock.Right);
                    footerItems.Children.Add(imagePeekButton);
                    footerItems.Children.Add(imageInformation);
                    var footer = new Border {
                        Child = footerItems,
                        Background = PreviewTheme.Header,
                        BorderBrush = PreviewTheme.Edge,
                        BorderThickness = new Thickness(0, 1, 0, 0),
                        Padding = new Thickness(10, 0, 10, 0),
                        SnapsToDevicePixels = true
                    };
                    var imageLayout = new Grid();
                    imageLayout.RowDefinitions.Add(new RowDefinition { Height = new GridLength(PreviewWindowLayout.ImageHeaderHeight) });
                    imageLayout.RowDefinitions.Add(new RowDefinition());
                    imageLayout.RowDefinitions.Add(new RowDefinition { Height = new GridLength(PreviewWindowLayout.ImageFooterHeight) });
                    imageLayout.Children.Add(heading);
                    Grid.SetRow(previewBackground, 1);
                    imageLayout.Children.Add(previewBackground);
                    Grid.SetRow(footer, 2);
                    imageLayout.Children.Add(footer);
                    imageFrame = new Border {
                        Child = imageLayout,
                        BorderBrush = PreviewTheme.Edge,
                        BorderThickness = new Thickness(PreviewWindowLayout.ImageBorderThickness),
                        CornerRadius = new CornerRadius(8),
                        SnapsToDevicePixels = true
                    };
                    card.Children.Add(imageFrame);
                }
                else
                {
                    contentView = new LocalPreviewView(title, pageRequested);
                    card.Children.Add(contentView.Root);
                    card.Children.Add(contentOutline);
                    AddContentCloseButton();
                }
                card.PreviewKeyDown += delegate(object sender, KeyEventArgs args) {
                    if (args.Key != Key.Escape) return;
                    args.Handled = true;
                    CloseFromUser();
                };
                canvas.Children.Add(card);
                source.RootVisual = canvas;
                UpdateVisual(SystemParameters.ClientAreaAnimation ? anchor : destination, 1);
                if (prepare)
                {
                    canvas.UpdateLayout();
                    return;
                }
                source.AddHook(OnMessage);
                if (!Native.SetWindowPos(source.Handle, new IntPtr(-1), surfaceBounds.X, surfaceBounds.Y,
                        surfaceBounds.Width, surfaceBounds.Height, 0x0010 | 0x0040)) // SWP_NOACTIVATE | SWP_SHOWWINDOW
                    throw new Win32Exception(Marshal.GetLastWin32Error());
                AnimateTo(destination, 180);
            }
            catch
            {
                source.Dispose();
                throw;
            }
        }

        private static PixelSize PlaceholderSize(PixelSize origin)
        {
            // An almost-square Shell icon cell does not imply a square image.
            double aspect = (double)origin.Width / Math.Max(1, origin.Height);
            return aspect >= 1.12 || aspect <= 0.89 ? origin : new PixelSize(4, 3);
        }

        private static Brush SolidBrush(Color color)
        {
            var brush = new SolidColorBrush(color);
            brush.Freeze();
            return brush;
        }

        internal void SetThumbnail(BitmapSource image)
        {
            if (disposed || closing || detailVisible || image == null) return;
            motionImage = image;
            previewBackground.Background = ImageBackground;
            previewImage.Source = image;
        }

        internal void UpgradeImage(BitmapSource image)
        {
            if (disposed || closing || image == null) return;
            pendingImage = image;
            // Upload the larger texture only after a frame at the final size
            // has been submitted; the smaller image remains safe to animate.
            if (!rendering) StartRendering();
        }

        internal void SetImageInformation(string text)
        {
            if (disposed || closing || contentView != null || imageInformation == null) return;
            imageInformation.Text = text ?? string.Empty;
        }

        internal void CancelPageWait() { if (contentView != null) contentView.CancelPageWait(); }

        internal void SetContent(LocalPreviewContent content)
        {
            if (contentView == null || disposed || closing || content == null) return;
            bool smallText = content.Kind == LocalPreviewKind.Text &&
                (content.Text == null || content.Text.Length <= 4096);
            bool smallArchive = content.Kind == LocalPreviewKind.Archive &&
                (content.Entries == null || content.Entries.Length <= 48);
            bool cadStatus = content.Kind == LocalPreviewKind.Cad && content.PageImage == null;
            if (animationComplete || content.Kind == LocalPreviewKind.Details || smallText || smallArchive || cadStatus ||
                content.PowerPoint == PowerPointPreviewState.Loading)
            {
                pendingContent = null;
                contentView.Display(content);
                return;
            }
            if (LocalPreviewContent.IsPaged(content.Kind) && content.MotionPageImage != null)
                contentView.Display(content, content.MotionPageImage);
            // Defer expensive layout or a full-resolution page texture until the
            // current expansion finishes. The card and viewport stay put.
            pendingContent = content;
            if (!rendering) StartRendering();
        }

        internal void UseContent(string title)
        {
            if (contentView != null || disposed || closing) return;
            pendingImage = motionImage = null;
            previewImage.Source = null;
            peekAction = null;
            contentView = new LocalPreviewView(title, null);
            imageHeader.Children.Remove(closeButton);
            card.Children.Remove(imageFrame);
            card.Children.Insert(0, contentView.Root);
            card.Children.Insert(1, contentOutline);
            AddContentCloseButton();
            if (animationComplete) EnableInput();
        }

        private void AddContentCloseButton()
        {
            Grid.SetColumn(closeButton, 0);
            closeButton.Margin = new Thickness(5);
            closeButton.VerticalAlignment = VerticalAlignment.Top;
            card.Children.Add(closeButton);
        }

        internal void SetPeekAction(Action action, string label = null, bool enabled = true, string tip = null)
        {
            if (disposed || closing) return;
            peekAction = action;
            peekLabel = label;
            peekEnabled = enabled;
            peekTip = tip;
            UpdatePeekAction();
        }

        private void UpdatePeekAction()
        {
            Action action = retained ? peekAction : null;
            if (contentView != null) contentView.SetPeekAction(action, peekLabel, peekEnabled, peekTip);
            else if (imagePeekButton != null)
                LocalPreviewView.ConfigurePeekButton(imagePeekButton, action != null, peekLabel, peekEnabled, peekTip);
        }

        internal void SetContentError(string message)
        {
            if (contentView == null || disposed || closing) return;
            pendingContent = null;
            contentView.ShowError(message);
        }

        internal bool KeepAfterRelease()
        {
            if (passiveHover || disposed || closing) return false;
            retained = true;
            if (contentView == null || animationComplete) EnableInput();
            closeButton.Visibility = Visibility.Visible;
            UpdatePeekAction();
            return true;
        }

        internal bool KeepAfterHover()
        {
            if (!passiveHover || disposed || closing) return false;
            passiveHover = false;
            EnableWindow(source.Handle, true);
            return KeepAfterRelease();
        }

        internal static PeekImageWindow BeginCoveredHitTest(IntPtr coveringWindow, PixelPoint point)
        {
            if (!RetainedWindowCovers(coveringWindow, point)) return null;
            var window = active;
            window.coveredHitTests++;
            int style = (int)GetWindowLongPtr(coveringWindow, ExStyle);
            SetWindowLongPtr(coveringWindow, ExStyle, new IntPtr(style | Transparent));
            return window;
        }

        internal static bool RetainedWindowCovers(IntPtr window, PixelPoint point)
        {
            return window != IntPtr.Zero && active != null && active.Handle == window &&
                active.retained && !active.IsClosing && active.VisibleBounds.Contains(point);
        }

        internal static bool CanPreviewBehind(IntPtr window, PixelPoint point)
        {
            if (!RetainedWindowCovers(window, point)) return false;
            Grid card = active.card;
            var hit = card.InputHitTest(card.PointFromScreen(new Point(point.X, point.Y))) as DependencyObject;
            for (; hit != null && hit != card; hit = hit is Visual ? VisualTreeHelper.GetParent(hit) : LogicalTreeHelper.GetParent(hit))
            {
                // A slow approach to a preview control should leave it available for the pen tap.
                if (hit is ButtonBase || hit is ScrollBar) return false;
            }
            return true;
        }

        internal void EndCoveredHitTest()
        {
            if (coveredHitTests == 0) return;
            coveredHitTests--;
            if (coveredHitTests == 0 && !IsClosing && (contentView == null || animationComplete)) EnableInput();
        }

        private void EnableInput()
        {
            if (passiveHover) return;
            int style = (int)GetWindowLongPtr(source.Handle, ExStyle);
            int disabled = retained ? NoActivate | Transparent : Transparent;
            int next = style & ~disabled;
            if (coveredHitTests != 0) next |= Transparent;
            SetWindowLongPtr(source.Handle, ExStyle, new IntPtr(next));
        }

        private void CloseFromUser()
        {
            if (disposed || closing) return;
            ClosedByUser = true;
            Close();
        }

        internal void Close()
        {
            if (disposed || closing) return;
            closing = true;
            pendingImage = null;
            pendingContent = null;
            closeButton.Visibility = Visibility.Collapsed;
            int style = (int)GetWindowLongPtr(source.Handle, ExStyle);
            SetWindowLongPtr(source.Handle, ExStyle, new IntPtr(style | NoActivate | Transparent));
            EnableWindow(source.Handle, false);
            if (VisibleBounds == anchor || !SystemParameters.ClientAreaAnimation) { Dismiss(); return; }
            if (detailVisible && motionImage != null) previewImage.Source = motionImage;
            // A fast release reverses from the last drawn rectangle.
            double travel = Math.Max((double)Math.Abs(VisibleBounds.Width - anchor.Width) /
                                     Math.Max(1, Math.Abs(destination.Width - anchor.Width)),
                                     (double)Math.Abs(VisibleBounds.Height - anchor.Height) /
                                     Math.Max(1, Math.Abs(destination.Height - anchor.Height)));
            int milliseconds = (int)Math.Max(65, 155 * Math.Min(1, travel));
            AnimateTo(anchor, milliseconds);
            // Rendering can pause while the display is asleep.
            closeDeadline = new System.Windows.Forms.Timer { Interval = milliseconds + 150 };
            closeDeadline.Tick += delegate { Dismiss(); };
            closeDeadline.Start();
        }

        private void AnimateTo(PixelRect target, int milliseconds)
        {
            from = visualBounds;
            to = new Rect(target.X,target.Y,target.Width,target.Height);
            startOpacity = card.Opacity;
            duration = SystemParameters.ClientAreaAnimation ? milliseconds : 0;
            animationComplete = false;
            elapsedMilliseconds = 0;
            lastFrame = null;
            StartRendering();
        }

        private void StartRendering()
        {
            if (rendering) return;
            rendering = true;
            CompositionTarget.Rendering += RenderFrame;
        }

        private void RenderFrame(object sender, EventArgs args)
        {
            TimeSpan frameTime = ((RenderingEventArgs)args).RenderingTime;
            if (lastFrame.HasValue)
            {
                double delta = (frameTime - lastFrame.Value).TotalMilliseconds;
                if (delta == 0) return;
                elapsedMilliseconds += FrameStep(delta);
            }
            lastFrame = frameTime;
            if (!HasRendered) FirstFrameTimestamp = Stopwatch.GetTimestamp();
            if (animationComplete)
            {
                if (pendingImage != null)
                {
                    previewImage.Source = pendingImage;
                    previewBackground.Background = ImageBackground;
                    pendingImage = null;
                    detailVisible = true;
                }
                if (pendingContent != null)
                {
                    var content = pendingContent;
                    pendingContent = null;
                    contentView.Display(content);
                }
                StopRendering();
                return;
            }
            double time = duration == 0 ? 1 : Math.Min(1, elapsedMilliseconds / duration);
            double progress = time * time * (3 - 2 * time);
            double opacity = closing ? startOpacity * Math.Min(1, (1 - time) * 3) : 1;
            UpdateVisual(Interpolate(from,to,progress),opacity);
            if (time < 1) return;
            animationComplete = true;
            if (closing) Dismiss();
            else
            {
                if (contentView != null) EnableInput();
                if (pendingImage == null && pendingContent == null) StopRendering();
            }
        }

        // Count real frame time at 15/24/30/60 Hz. Protect the first resumed frame
        // after a long pause without throttling every frame on slower displays.
        internal static double FrameStep(double delta)
        {
            if (!(delta>0))return 0;
            return delta>80 ? ResumeStepMilliseconds : delta;
        }

        internal static Rect Interpolate(Rect start,Rect end,double progress)
        {
            if(progress<=0)return start;
            if(progress>=1)return end;
            return new Rect(start.X+(end.X-start.X)*progress,start.Y+(end.Y-start.Y)*progress,
                start.Width+(end.Width-start.Width)*progress,start.Height+(end.Height-start.Height)*progress);
        }

        private void UpdateVisual(PixelRect bounds, double opacity)
        {
            UpdateVisual(new Rect(bounds.X,bounds.Y,bounds.Width,bounds.Height),opacity);
        }

        private void UpdateVisual(Rect bounds, double opacity)
        {
            visualBounds=bounds;
            // Native hit testing uses pixels; WPF keeps its fractional transform even on reversal.
            VisibleBounds = PixelRect.FromLTRB((int)Math.Round(bounds.Left),(int)Math.Round(bounds.Top),
                (int)Math.Round(bounds.Right),(int)Math.Round(bounds.Bottom));
            scale.ScaleX = bounds.Width / destination.Width;
            scale.ScaleY = bounds.Height / destination.Height;
            translation.X = (bounds.X - surfaceBounds.X) * dipX;
            translation.Y = (bounds.Y - surfaceBounds.Y) * dipY;
            card.Opacity = opacity;
        }

        private void StopRendering()
        {
            if (!rendering) return;
            rendering = false;
            CompositionTarget.Rendering -= RenderFrame;
        }

        internal void Dismiss()
        {
            if (disposed) return;
            disposed = true;
            StopRendering();
            if (closeDeadline != null) { closeDeadline.Dispose(); closeDeadline = null; }
            if (active == this) active = null;
            if (retiring == this) retiring = null;
            pendingImage = motionImage = null;
            pendingContent = null;
            peekAction = null;
            previewImage.Source = null;
            if (contentView != null) contentView.Clear();
            source.Dispose();
            if (onClosed != null) onClosed();
        }

        private IntPtr OnMessage(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
        {
            if (message == 0x0010) // WM_CLOSE
            {
                handled = true;
                CloseFromUser();
            }
            else if (message == WindowDisplayChanged || (message == WindowSettingChanged && wParam.ToInt64() == SetWorkArea) ||
                (message == WindowDpiChanged && IsNewDpi(wParam)))
            {
                // The press describes one fixed monitor layout. Let the next
                // preview acquire fresh bounds and a fresh DPI transform.
                source.Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Send, new Action(Dismiss));
            }
            return IntPtr.Zero;
        }

        private bool IsNewDpi(IntPtr value)
        {
            long parameter = value.ToInt64();
            return (parameter & 0xffff) != Math.Round(96 / dipX) ||
                ((parameter >> 16) & 0xffff) != Math.Round(96 / dipY);
        }

        [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
        private static extern IntPtr GetWindowLongPtr(IntPtr hwnd, int index);
        [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
        private static extern IntPtr SetWindowLongPtr(IntPtr hwnd, int index, IntPtr value);
        [DllImport("user32.dll")]
        private static extern bool EnableWindow(IntPtr hwnd, bool enable);
    }
}
