using System;
using System.Drawing;
using System.IO;
using System.Threading;
using System.Windows.Automation;
using System.Windows.Forms;

namespace TrackpadForceClick
{
    internal static partial class WarmChecks
    {
        internal static void RunCoveredExplorerPreview()
        {
            using (var fixture = new FolderFixture())
            {
                fixture.Open(false, false);
                var foregroundScreen = Screen.FromHandle(Native.GetForegroundWindow());
                var testScreen = foregroundScreen;
                foreach (var screen in Screen.AllScreens)
                    if (!screen.Bounds.IntersectsWith(foregroundScreen.Bounds)) { testScreen = screen; break; }
                Rectangle work = testScreen.WorkingArea;
                Native.SetWindowPos(fixture.Hwnd, new IntPtr(-1), work.Left + work.Width / 3,
                    work.Top + work.Height / 3, Math.Min(1000, work.Width * 2 / 3),
                    Math.Min(700, work.Height * 2 / 3), 0x0010);
                Point original;
                if (!Native.GetPhysicalCursorPos(out original)) throw new InvalidOperationException("The mouse position is unavailable.");
                Point last = original;
                try
                {
                    foreach (int mode in new[] { 4, 1 }) // Details, Icons
                    {
                        fixture.Browser.Document.CurrentViewMode = mode;
                        Wait(delegate { return (int)fixture.Browser.Document.CurrentViewMode == mode; }, 2500,
                            "Explorer did not change its view.");
                        var row = SelectFixtureRow(fixture);
                        Point point = Point.Empty;
                        Wait(delegate { return TryFixturePoint(fixture, row, mode == 4, out point); }, 4500,
                            "No unobstructed part of the selected row was available on the owned Explorer.");
                        VerifyCoveredFixture(fixture, work, point, false, ref last);
                        Console.WriteLine("Covered selected file in {0} view: exact shell hit and successful replacement.", mode == 4 ? "Details" : "Icons");
                        if (mode == 4)
                            VerifyCoveredCancellation(fixture, work, point, ref last);
                    }

                    fixture.Browser.Document.CurrentViewMode = 4;
                    Wait(delegate { return (int)fixture.Browser.Document.CurrentViewMode == 4; }, 2500,
                        "Explorer did not return to Details.");
                    var selectedRow = SelectFixtureRow(fixture);
                    VerifyCoveredFixture(fixture, work, BlankPoint(fixture, selectedRow), true, ref last);
                    Console.WriteLine("Covered blank area: the selected file was not opened, and the old window stayed interactive.");
                }
                finally
                {
                    Point current;
                    if (Native.GetPhysicalCursorPos(out current) && current == last) SetPhysicalCursorPos(original.X, original.Y);
                }
            }
        }

        private static AutomationElement SelectFixtureRow(FolderFixture fixture)
        {
            string leaf = Path.GetFileName(fixture.FilePath), name = Path.GetFileNameWithoutExtension(leaf);
            dynamic doc = fixture.Browser.Document;
            doc.SelectItem(doc.Folder.ParseName(leaf), 1 | 4 | 8 | 16);
            AutomationElement row = null;
            Wait(delegate {
                var explorer = AutomationElement.FromHandle(fixture.Hwnd);
                row = explorer.FindFirst(TreeScope.Descendants, new AndCondition(
                    new OrCondition(new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.ListItem),
                        new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.DataItem)),
                    new OrCondition(new PropertyCondition(AutomationElement.NameProperty, name),
                        new PropertyCondition(AutomationElement.NameProperty, leaf))));
                return row != null && !row.Current.BoundingRectangle.IsEmpty &&
                    object.Equals(true, row.GetCurrentPropertyValue(SelectionItemPattern.IsSelectedProperty, true));
            }, 4000, "The selected row was not available in the owned Explorer.");
            return row;
        }

        private static bool TryFixturePoint(FolderFixture fixture, AutomationElement row, bool details, out Point found)
        {
            found = Point.Empty;
            var bounds = row.Current.BoundingRectangle;
            if (details)
            {
                // Explorer can report the name as clickable even when the gesture is on a detail cell.
                foreach (double fraction in new[] { 0.82, 0.65, 0.5 })
                {
                    var point = new Point((int)(bounds.Left + bounds.Width * fraction), (int)(bounds.Top + bounds.Height / 2));
                    var target = Preview.ExplorerSurfaceAt(point, fixture.Hwnd, Native.GetForegroundWindow());
                    if (target != null && string.Equals(ShellSelection.Read(target), fixture.FilePath, StringComparison.OrdinalIgnoreCase))
                    { found = point; return true; }
                }
            }
            System.Windows.Point clickable;
            if (row.TryGetClickablePoint(out clickable))
            {
                var point = new Point((int)clickable.X, (int)clickable.Y);
                if (Native.GetAncestor(Native.WindowFromPhysicalPoint(point), 2) == fixture.Hwnd)
                { found = point; return true; }
            }
            foreach (double fraction in new[] { 0.2, 0.4, 0.6, 0.8 })
            {
                var point = new Point((int)(bounds.Left + bounds.Width * fraction), (int)(bounds.Top + bounds.Height / 2));
                if (Native.GetAncestor(Native.WindowFromPhysicalPoint(point), 2) == fixture.Hwnd)
                { found = point; return true; }
            }
            return false;
        }

        private static Point BlankPoint(FolderFixture fixture, AutomationElement row)
        {
            var bounds = row.Current.BoundingRectangle;
            for (int dy = 80; dy <= 310; dy += 20)
            {
                var point = new Point((int)(bounds.Left + Math.Min(bounds.Width / 2, 40)), (int)bounds.Bottom + dy);
                var target = Preview.ExplorerSurfaceAt(point, fixture.Hwnd, Native.GetForegroundWindow());
                SelectionIssue issue;
                if (target != null && ShellSelection.Read(target, null, out issue) == null &&
                    (issue == SelectionIssue.Blank || issue == SelectionIssue.ProviderPending)) return point;
            }
            throw new InvalidOperationException("No empty point in the owned file list could be verified.");
        }

        private static PeekImageWindow CoverFixturePoint(FolderFixture fixture, Rectangle work, Point point, ref Point last)
        {
            Wait(delegate { return NoKeysDown() && Native.GetAncestor(Native.WindowFromPhysicalPoint(point), 2) == fixture.Hwnd; },
                3500, "The input was busy or an unrelated window covered the owned Explorer point.");
            if (!SetPhysicalCursorPos(point.X, point.Y))
                throw new InvalidOperationException("Windows did not move the cursor to the owned Explorer point.");
            last = point;
            var old = PeekImageWindow.ShowContent(new Rectangle(work.Left + 35, work.Top + 35, 40, 35), work,
                "Original retained view", LocalPreviewKind.Text, null, null);
            if (!old.KeepAfterRelease()) { old.Dismiss(); throw new InvalidOperationException("Could not retain the first preview."); }
            return old;
        }

        private static PreviewTarget CoveredTarget(PeekImageWindow old, FolderFixture fixture, Point point)
        {
            Wait(delegate { return Native.GetAncestor(Native.WindowFromPhysicalPoint(point), 2) == old.Handle; },
                1800, "The retained view did not cover the test point.");
            var origin = ExplorerActivation.CaptureDown(old.Handle);
            var target = origin == null ? null : origin.CaptureTarget();
            if (target == null || target.Foreground != fixture.Hwnd || target.CoveringRetainedWindow != old.Handle)
                throw new InvalidOperationException("The tracked shell view under the retained preview could not be verified.");
            return target;
        }

        private static void VerifyCoveredFixture(FolderFixture fixture, Rectangle work, Point point, bool blank, ref Point last)
        {
            // An empty part of the list may be rejected even before selection. Start
            // that case with the file view independently verified before covering it.
            var blankView = blank ? Preview.ExplorerSurfaceAt(point, fixture.Hwnd, Native.GetForegroundWindow()) : null;
            if (blank && blankView == null) throw new InvalidOperationException("The blank fixture is outside the owned file list.");
            var old = CoverFixturePoint(fixture, work, point, ref last);
            PreviewSession next = null;
            try
            {
                IntPtr oldWindow = old.Handle;
                var target = blank ? blankView : CoveredTarget(old, fixture, point);
                if (blank)
                {
                    Wait(delegate { return Native.GetAncestor(Native.WindowFromPhysicalPoint(point), 2) == oldWindow; },
                        1800, "The retained view did not cover the blank list point.");
                    target.CoveringRetainedWindow = oldWindow;
                }
                bool sawExactUnderlyingHit = false;
                bool resolvedBlank = false;
                var prep = new PreviewPreparation(target, false,
                    delegate(PreviewTarget click, AutomationElement cached, out SelectionIssue issue) {
                        if (Native.IsWindowVisible(oldWindow) &&
                            Native.GetAncestor(Native.WindowFromPhysicalPoint(click.Point), 2) == fixture.Hwnd)
                            Volatile.Write(ref sawExactUnderlyingHit, true);
                        string path = ShellSelection.Read(click, cached, out issue);
                        if (blank && path != null) Volatile.Write(ref resolvedBlank, true);
                        return path;
                    }, ShellSelection.SameSource);
                next = PreviewSession.Resolve(target, prep, null, null, null, old.Close);
                if (blank)
                {
                    Wait(delegate { return next.IsClosed || next.WindowHandle != IntPtr.Zero; }, 4200,
                        "The covered blank-point request did not complete.");
                    if (Volatile.Read(ref resolvedBlank) || !next.IsClosed || !Native.IsWindowVisible(oldWindow) ||
                        Native.GetAncestor(Native.WindowFromPhysicalPoint(point), 2) != oldWindow)
                        throw new InvalidOperationException("A covered empty point must not open the selected file or block the retained window's input.");
                }
                else
                {
                    Wait(delegate { return next.IsClosed || next.WindowHandle != IntPtr.Zero; },
                        4200, "The new document's preview did not open.");
                    if (next.IsClosed || next.WindowHandle == oldWindow ||
                        !string.Equals(target.ResolvedItem == null ? null : target.ResolvedItem.FilePath, fixture.FilePath,
                            StringComparison.OrdinalIgnoreCase))
                        throw new InvalidOperationException("The covered point did not resolve the correct file.");
                    Wait(delegate { return !Native.IsWindowVisible(oldWindow); }, 1700, "The old window did not finish closing.");
                    if (!Native.IsWindowVisible(next.WindowHandle))
                        throw new InvalidOperationException("The new preview closed with the outgoing one.");
                }
                if (!Volatile.Read(ref sawExactUnderlyingHit))
                    throw new InvalidOperationException("The background file probe never saw the actual Explorer window while the old preview was visible.");
            }
            finally
            {
                if (next != null) next.Close();
                old.Dismiss();
                PeekImageWindow.DismissActive();
            }
        }

        private static void VerifyCoveredCancellation(FolderFixture fixture, Rectangle work, Point point, ref Point last)
        {
            var old = CoverFixturePoint(fixture, work, point, ref last);
            PreviewSession next = null;
            using (var reading = new ManualResetEvent(false))
            using (var resume = new ManualResetEvent(false))
            using (var done = new ManualResetEvent(false))
            {
                try
                {
                    var target = CoveredTarget(old, fixture, point);
                    bool wasUncovered = false;
                    var prep = new PreviewPreparation(target, false,
                        delegate(PreviewTarget click, AutomationElement cached, out SelectionIssue issue) {
                            wasUncovered = Native.GetAncestor(Native.WindowFromPhysicalPoint(point), 2) == fixture.Hwnd;
                            reading.Set();
                            resume.WaitOne(2000);
                            issue = SelectionIssue.ProviderPending;
                            done.Set();
                            return null;
                        }, ShellSelection.SameSource);
                    next = PreviewSession.Resolve(target, prep, null, null, null, old.Close);
                    Wait(delegate { return reading.WaitOne(0); }, 1500, "The controlled selection provider was not reached.");
                    if (!wasUncovered) throw new InvalidOperationException("The controlled probe did not reach the underlying Explorer.");
                    next.Close();
                    if (!Native.IsWindowVisible(old.Handle) || Native.GetAncestor(Native.WindowFromPhysicalPoint(point), 2) != old.Handle)
                        throw new InvalidOperationException("Cancelling a covered probe did not restore the old window's input.");
                }
                finally
                {
                    if (next != null) next.Close();
                    resume.Set();
                    if (reading.WaitOne(0)) done.WaitOne(2000);
                    old.Dismiss();
                    PeekImageWindow.DismissActive();
                }
            }
            Console.WriteLine("Cancelled covered probe: the old preview stayed visible and regained its hit testing.");
        }
    }
}
