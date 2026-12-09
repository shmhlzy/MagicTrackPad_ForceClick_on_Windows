using System;
using System.Drawing;
using System.Linq;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using Screen = System.Windows.Forms.Screen;

namespace TrackpadForceClick
{
    internal static partial class LocalPreviewChecks
    {
        internal static void ReplacementSmoke()
        {
            using (var files = new Fixtures())
            {
                Rectangle area = Screen.PrimaryScreen.WorkingArea;
                var first = new Rectangle(area.Left + 36, area.Top + 48, 44, 32);
                var next = new Rectangle(area.Right - 80, area.Bottom - 64, 44, 32);
                CheckRetainedReplacement(files, first, next);
                CheckRapidReplacement(first, next, area);
            }
            Console.WriteLine("Retained preview replacement passed: blank target, text-to-image, image-to-text and rapid requests.");
        }

        private static void CheckRetainedReplacement(Fixtures files, Rectangle first, Rectangle next)
        {
            var previous = Resolve(files.Text, first, null);
            PreviewSession image = null, successor = null;
            try
            {
                IntPtr previousWindow = WaitForLocalWindow(previous);
                PumpUntil(delegate { return TextFixtureVisible(previousWindow); }, 3500, "old text preview loaded");
                WaitForExpandedCard(previousWindow);
                Check(previous.KeepAfterRelease(), "retain the old preview without focus-loss closing");
                CheckRejectedReplacement(previous, previousWindow);

                int returned = 0;
                image = Resolve(files.RawImage, next, null, beforeOpening: delegate { returned++; previous.Close(); });
                Check(image.KeepAfterRelease() && image.AwaitingRetainedPresentation && Native.IsWindowVisible(previousWindow),
                    "early release keeps both the pending request and the still-visible old preview");
                IntPtr imageWindow = WaitForLocalWindow(image);
                Check(returned == 1 && previous.IsClosed, "the accepted request closes the old session once");
                CheckReplacementMotion(previousWindow, imageWindow);
                PumpUntil(delegate { return ImageIs(Root(imageWindow), true); }, 3500, "incoming image preview displays its own file");
                WaitForExpandedCard(imageWindow);
                Check(!image.AwaitingRetainedPresentation && image.RetainedLocalWindowHandle == imageWindow,
                    "the incoming image is retained once it opens");

                successor = Resolve(files.Text, first, null, beforeOpening: image.Close);
                IntPtr textWindow = WaitForLocalWindow(successor);
                CheckReplacementMotion(imageWindow, textWindow);
                PumpUntil(delegate { return TextFixtureVisible(textWindow); }, 3500, "reverse handoff loads the replacement text");
            }
            finally
            {
                if (successor != null) successor.Close();
                if (image != null) image.Close();
                previous.Close();
                PeekImageWindow.DismissActive();
            }
        }

        private static bool TextFixtureVisible(IntPtr window)
        {
            return Find<TextBox>(Root(window), box => box.Text.Contains(Marker)) != null;
        }

        private static void CheckRejectedReplacement(PreviewSession retained, IntPtr currentWindow)
        {
            var target = new PreviewTarget();
            var preparation = new PreviewPreparation(target, false,
                delegate(PreviewTarget click, AutomationElement element, out SelectionIssue issue) {
                    issue = SelectionIssue.Blank;
                    return null;
                }, delegate { return true; });
            var rejected = PreviewSession.Resolve(target, preparation, null, null, null, retained.Close);
            try
            {
                PumpUntil(delegate { return rejected.IsClosed; }, 1700, "a blank candidate does not open");
                Check(!retained.IsClosed && Native.IsWindowVisible(currentWindow),
                    "an unresolved new target leaves the retained window open");
            }
            finally { rejected.Close(); }
        }

        private static void CheckReplacementMotion(IntPtr previous, IntPtr next)
        {
            Check(previous != next && Native.IsWindowVisible(next), "the incoming preview has its own visible HWND");
            if (SystemParameters.ClientAreaAnimation)
            {
                Check(Native.IsWindowVisible(previous), "starting the incoming preview does not hide the closing window");
                PumpUntil(delegate {
                    Grid oldCard = ReplacementCard(previous);
                    Grid newCard = ReplacementCard(next);
                    return oldCard != null && newCard != null && oldCard.Opacity > 0 && newCard.Opacity > 0 &&
                        CardScale(oldCard) < 0.98 && CardScale(newCard) > 0.05 && CardScale(newCard) < 0.98;
                }, 1700, "old preview visibly shrinks as the incoming preview grows");
            }
            PumpUntil(delegate { return !Native.IsWindowVisible(previous) && Root(previous) == null; }, 1700,
                "the retiring preview disposes");
            Check(Native.IsWindowVisible(next), "retirement does not dispose the incoming window");
        }

        private static Grid ReplacementCard(IntPtr window)
        {
            var canvas = Root(window) as Canvas;
            return canvas == null || canvas.Children.Count == 0 ? null : canvas.Children[0] as Grid;
        }

        private static double CardScale(Grid card)
        {
            return ((TransformGroup)card.RenderTransform).Children.OfType<ScaleTransform>().Single().ScaleX;
        }

        private static void CheckRapidReplacement(Rectangle first, Rectangle next, Rectangle area)
        {
            var oldest = PeekImageWindow.ShowContent(first, area, "第一个", LocalPreviewKind.Text, null, null);
            PeekImageWindow current = null, newest = null;
            try
            {
                IntPtr oldestWindow = oldest.Handle;
                WaitForExpandedCard(oldestWindow);
                Check(oldest.KeepAfterRelease(), "retain the first window in a rapid sequence");
                oldest.Close();
                current = PeekImageWindow.ShowContent(next, area, "第二个", LocalPreviewKind.Text, null, null);
                IntPtr currentWindow = current.Handle;
                if (SystemParameters.ClientAreaAnimation)
                {
                    Check(Native.IsWindowVisible(oldestWindow), "the first outgoing window remains visible when the second begins");
                    PumpUntil(delegate { return current.VisibleBounds.Width >= next.Width + 4; }, 1700,
                        "the second window begins expanding");
                }
                newest = PeekImageWindow.ShowContent(first, area, "第三个", LocalPreviewKind.Text, null, null);
                Check(oldest.Handle == IntPtr.Zero && !Native.IsWindowVisible(oldestWindow),
                    "a rapid third request retires the oldest surface immediately");
                Check(current.IsClosing && Native.IsWindowVisible(newest.Handle), "the newest replaces the second window");
                PumpUntil(delegate { return current.Handle == IntPtr.Zero && !Native.IsWindowVisible(currentWindow); }, 1700,
                    "the second outgoing window cannot leak");
                Check(newest.Handle != IntPtr.Zero && Native.IsWindowVisible(newest.Handle),
                    "the newest surface is still visible after both earlier windows retire");
            }
            finally
            {
                if (newest != null) newest.Dismiss();
                if (current != null) current.Dismiss();
                oldest.Dismiss();
            }
        }
    }
}
