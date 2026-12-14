using System;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Automation;
using System.Windows.Forms;
using Microsoft.Win32;

namespace TrackpadForceClick
{
    internal static partial class CommonPickerSmoke
    {
        private const string InitialFileName = "unchanged-fixture-name.txt";
        private static readonly Condition itemType = new OrCondition(
            new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.ListItem),
            new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.DataItem));

        internal static void Run()
        {
            Require(Native.GetForegroundWindow() != IntPtr.Zero, "An interactive desktop is required.");
            Application.EnableVisualStyles();
            string root = Path.Combine(Path.GetTempPath(), "TrackpadForceClick-picker-" + Guid.NewGuid().ToString("N"));
            string folder = Path.Combine(root, "项目 文件夹");
            string file = Path.Combine(root, "预览 样例.txt");
            Directory.CreateDirectory(folder);
            File.WriteAllText(file, "Disposable file. The picker itself never opens or saves this file.");
            try
            {
                foreach (string mode in new[] { "open", "save", "folder" })
                {
                    string ready = root + "." + mode;
                    try { CheckDialog(mode, root, ready, folder, file); }
                    finally { File.Delete(ready); }
                }
            }
            finally
            {
                File.Delete(file);
                Directory.Delete(folder);
                Directory.Delete(root);
            }
        }

        internal static void RunShortcuts()
        {
            Require(Native.GetForegroundWindow() != IntPtr.Zero, "An interactive desktop is required.");
            Application.EnableVisualStyles();
            string directory = Path.Combine(Path.GetTempPath(), "TrackpadForceClick-picker-shortcuts-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(directory);
            string ready = Path.Combine(directory, "fixture-ready");
            try
            {
                var launch = new ProcessStartInfo(typeof(Checks).Assembly.Location,
                    "--common-picker-fixture open " + Preview.QuoteItemPath(directory) + " " + Preview.QuoteItemPath(ready));
                launch.UseShellExecute = false;
                using (var fixture = Process.Start(launch))
                {
                    Point original, placed = Point.Empty;
                    bool moved = false;
                    Native.GetPhysicalCursorPos(out original);
                    try
                    {
                        IntPtr dialog = IntPtr.Zero;
                        Wait(delegate {
                            long hwnd;
                            if (fixture.HasExited) throw new InvalidOperationException("The shortcut test dialog exited.");
                            if (!long.TryParse(ReadFixtureSignal(ready), out hwnd)) return false;
                            dialog = new IntPtr(hwnd);
                            return Native.IsWindowVisible(dialog) && Native.OwnedBy(dialog, fixture.Id);
                        }, 5000, "The shortcut test dialog did not become visible.");
                        Native.SetForegroundWindow(dialog);
                        Wait(delegate { return Native.GetForegroundWindow() == dialog; }, 1500,
                            "The shortcut test dialog cannot use the foreground.");

                        var root = AutomationElement.FromHandle(dialog);
                        var tree = root.FindFirst(TreeScope.Descendants,
                            new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Tree));
                        Require(tree != null, "The test dialog does not have a navigation tree.");
                        WaitForPickerFocus(dialog);
                        Console.WriteLine("Navigation tree class: {0} ({1})", tree.Current.ClassName, tree.Current.AutomationId);
                        var folders = new[] {
                            new ShortcutFolder("Desktop", "桌面", "B4BFCC3A-DB2C-424C-B029-7FE99A87C641"),
                            new ShortcutFolder("Downloads", "下载", "374DE290-123F-4565-9164-39C4925E467B"),
                            new ShortcutFolder("Documents", "文档", "FDD39AD0-238F-46AF-ADB4-6C85480369C7"),
                            new ShortcutFolder("Pictures", "图片", "33E28130-4E1E-4676-835A-98395C3BC3BB"),
                            new ShortcutFolder("Music", "音乐", "4BD8D571-6D19-48D3-BE97-422220080E43"),
                            new ShortcutFolder("Videos", "视频", "18989B1D-99B5-455B-841C-AB7C74E4DDFC"),
                            new ShortcutFolder("OneDrive Personal", "OneDrive 个人", null)
                        };
                        int verified = 0;
                        foreach (var folder in folders)
                        {
                            var path = folder.Id.HasValue ? ReadKnownFolderPath(folder.Id.Value) : ReadPersonalOneDriveRoot();
                            if (String.IsNullOrEmpty(path) || !Directory.Exists(path))
                            {
                                Console.WriteLine("{0}: this profile does not expose the known-folder directory.", folder.English);
                                continue;
                            }
                            var navigationItems = tree.FindAll(TreeScope.Descendants,
                                new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.TreeItem));
                            AutomationElement entry = null;
                            foreach (AutomationElement item in navigationItems)
                            {
                                var caption = item.Current.Name ?? String.Empty;
                                if (folder.MatchesPin(caption)) { entry = item; break; }
                                // The native provider can omit the pinned decoration.
                                // A second plain Desktop matches the pinned entry below Home.
                                if (folder.MatchesLabel(caption)) entry = item;
                            }
                            if (entry == null)
                            {
                                Console.WriteLine("{0}: the built-in pin is absent from this fixture.", folder.English);
                                continue;
                            }
                            var select = (SelectionItemPattern)entry.GetCurrentPattern(SelectionItemPattern.Pattern);
                            select.Select();
                            Wait(delegate {
                                var address = root.FindFirst(TreeScope.Descendants, new AndCondition(
                                    new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.ToolBar), ById("1001")));
                                return address != null && folder.MatchesAlias(address.Current.Name);
                            }, 3000, "The " + folder.English + " pin was not navigated as a Shell alias.");
                            WaitForPickerFocus(dialog);
                            var view = root.FindFirst(TreeScope.Descendants, ById("listview"));
                            var list = view == null ? null : view.FindFirst(TreeScope.Descendants,
                                new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.List));
                            if (list == null) throw new InvalidOperationException("No view for " + folder.English);
                            var candidates = Directory.EnumerateFileSystemEntries(path).Take(4096).ToArray();
                            bool matched = false;
                            foreach (AutomationElement row in list.FindAll(TreeScope.Descendants, itemType))
                            {
                                if (row.Current.IsOffscreen || row.Current.BoundingRectangle.IsEmpty) continue;
                                string name = row.Current.Name;
                                var paths = candidates.Where(p => String.Equals(Path.GetFileName(p), name, StringComparison.OrdinalIgnoreCase) ||
                                    String.Equals(Path.GetFileNameWithoutExtension(p), name, StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
                                if (paths.Length != 1) continue;
                                Point point;
                                try { point=FindPoint(dialog, row, delegate(AutomationElement hit) { return IsWithin(hit, row); }); }
                                catch (InvalidOperationException) { continue; }
                                MovePointer(dialog, point);
                                placed = point;
                                moved = true;
                                var origin = ExplorerActivation.CaptureDown();
                                var target = origin == null ? null : origin.CaptureTarget();
                                var issue = SelectionIssue.Blank;
                                string resolved = target == null ? null : ShellSelection.Read(target, null, out issue);
                                Require(String.Equals(resolved, paths[0], StringComparison.OrdinalIgnoreCase),
                                    "Incorrect " + folder.English + " Quick access result (" + issue + ").");
                                Console.WriteLine("{0}: pinned root selected, filesystem item resolved.", folder.English);
                                matched = true;
                                verified++;
                                break;
                            }
                            if (!matched) Console.WriteLine("{0}: no visible unique filesystem test item.", folder.English);
                        }
                        Require(verified > 0, "No pinned root contained a visible filesystem test item.");
                    }
                    finally
                    {
                        Point current;
                        if (moved && Native.GetPhysicalCursorPos(out current) && current == placed && SafeToMove())
                            SetPhysicalCursorPos(original.X, original.Y);
                        if (!fixture.HasExited) fixture.Kill();
                        fixture.WaitForExit(2500);
                    }
                }
            }
            finally
            {
                File.Delete(ready);
                Directory.Delete(directory);
            }
        }

        private sealed class ShortcutFolder
        {
            internal readonly string English, Chinese;
            internal readonly Guid? Id;

            internal ShortcutFolder(string english, string chinese, string id)
            {
                English = english;
                Chinese = chinese;
                Id = id == null ? (Guid?)null : new Guid(id);
            }

            internal bool MatchesPin(string caption)
            {
                if (!Id.HasValue) return MatchesLabel(caption);
                return (caption.Contains("(已固定)") || caption.IndexOf("(pinned)", StringComparison.OrdinalIgnoreCase) >= 0) &&
                    (caption.Contains(Chinese) || caption.IndexOf(English, StringComparison.OrdinalIgnoreCase) >= 0);
            }

            internal bool MatchesLabel(string text)
            {
                string label = (text ?? String.Empty).Trim(' ', '\u200E', '\u200F');
                if (!Id.HasValue)
                    return label.EndsWith(" - 个人", StringComparison.Ordinal) ||
                        label.EndsWith(" - Personal", StringComparison.OrdinalIgnoreCase);
                return String.Equals(label, Chinese, StringComparison.Ordinal) ||
                    String.Equals(label, English, StringComparison.OrdinalIgnoreCase);
            }

            internal bool MatchesAlias(string caption)
            {
                int colon = (caption ?? String.Empty).IndexOfAny(new[] { ':', '\uFF1A' });
                return colon >= 0 && MatchesLabel(caption.Substring(colon + 1));
            }
        }

        private static string ReadKnownFolderPath(Guid id)
        {
            IntPtr buffer;
            int result = SHGetKnownFolderPath(ref id, 0x4000, IntPtr.Zero, out buffer);
            try { return result == 0 && buffer != IntPtr.Zero ? Marshal.PtrToStringUni(buffer) : null; }
            finally { if (buffer != IntPtr.Zero) Marshal.FreeCoTaskMem(buffer); }
        }

        private static string ReadPersonalOneDriveRoot()
        {
            using (var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\OneDrive\Accounts\Personal"))
                return key == null ? null : key.GetValue("UserFolder") as string;
        }

        internal static void RunLatency(bool requireSuccess = true)
        {
            Require(Native.GetForegroundWindow() != IntPtr.Zero, "An interactive desktop is required.");
            Application.EnableVisualStyles();
            PeekImageWindow.Prepare();
            string directory = Path.Combine(Path.GetTempPath(), "TrackpadForceClick-picker-latency-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(directory);
            string folder = Path.Combine(directory, "000 preview folder");
            string file = Path.Combine(directory, "001 preview file.txt");
            var fillers = new System.Collections.Generic.List<string>();
            try
            {
                Directory.CreateDirectory(folder);
                File.WriteAllText(file, "Picker latency fixture.");
                foreach (int size in new[] { 0, 3200 })
                {
                    for (int i = 0; i < size; i++)
                    {
                        string filler = Path.Combine(directory, "unused item " + i.ToString("D4", CultureInfo.InvariantCulture) + ".txt");
                        File.WriteAllText(filler, "Disposable fixture.");
                        fillers.Add(filler);
                    }
                    foreach (string mode in new[] { "open", "folder" })
                    {
                        string ready = directory + "." + mode;
                        Point? offset;
                        try { offset = CheckDialog(mode, directory, ready, folder, file, size, requireSuccess); }
                        finally { File.Delete(ready); }
                        try { CheckDialog(mode, directory, ready, folder, file, size, requireSuccess, offset); }
                        finally { File.Delete(ready); }
                    }
                }
            }
            finally
            {
                foreach (string filler in fillers) File.Delete(filler);
                File.Delete(file);
                if (Directory.Exists(folder)) Directory.Delete(folder);
                Directory.Delete(directory);
                PeekImageWindow.Shutdown();
            }
        }

        private static Point? CheckDialog(string mode, string directory, string ready, string folder, string file,
            int? fillerCount = null, bool requireSuccess = false, Point? knownRowOffset = null)
        {
            Point original, placed = Point.Empty;
            bool moved = false;
            Native.GetPhysicalCursorPos(out original);
            var launch = new ProcessStartInfo(typeof(Checks).Assembly.Location,
                "--common-picker-fixture " + mode + " " + Preview.QuoteItemPath(directory) + " " + Preview.QuoteItemPath(ready));
            launch.UseShellExecute = false;
            using (var fixture = Process.Start(launch))
            {
                try
                {
                    IntPtr dialog = IntPtr.Zero;
                    Wait(delegate {
                        long handle;
                        if (fixture.HasExited) throw new InvalidOperationException("The picker fixture exited before showing its dialog.");
                        if (!long.TryParse(ReadFixtureSignal(ready), out handle)) return false;
                        dialog = new IntPtr(handle);
                        return Native.IsWindowVisible(dialog) && Native.OwnedBy(dialog, fixture.Id);
                    }, 5000, "The " + mode + " picker did not become visible.");
                    Native.SetForegroundWindow(dialog);
                    Wait(delegate { return Native.GetForegroundWindow() == dialog; }, 1500,
                        "The picker cannot use the foreground. No pointer movement was attempted.");
                    var foregroundTime = Stopwatch.StartNew();
                    if (fillerCount.HasValue)
                    {
                        // The old executable lacks picker prewarming and uses the
                        // same timing harness through the baseline build.
                        var warmPicker = typeof(Preview).GetMethod("WarmPickerDialog",
                            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
                        if (warmPicker != null) warmPicker.Invoke(null, new object[] { dialog });
                    }
                    if (knownRowOffset.HasValue)
                    {
                        // Calibration came from a separate dialog of the same mode.
                        // Use no UI Automation in this newly opened picker before down.
                        Native.Rect outer;
                        Require(GetWindowRect(dialog, out outer), "Could not locate the cold picker.");
                        Point point = new Point(outer.Left + knownRowOffset.Value.X, outer.Top + knownRowOffset.Value.Y);
                        Wait(delegate { return Native.GetAncestor(Native.WindowFromPhysicalPoint(point), 2) == dialog; },
                            1000, "The early picker row position is obscured.");
                        MovePointer(dialog, point);
                        moved = true;
                        placed = point;
                        bool found = MeasurePreview(mode, "startup", fillerCount.Value, mode == "folder" ? folder : file,
                            foregroundTime.ElapsedMilliseconds);
                        Require(!requireSuccess || found, "The picker failed the first press before any UI Automation lookup.");
                        return null;
                    }

                    var root = AutomationElement.FromHandle(dialog);
                    var view = root.FindFirst(TreeScope.Descendants, ById("listview"));
                    Require(view != null, "The actual Windows Shell folder view is missing.");
                    var list = view.FindFirst(TreeScope.Descendants,
                        new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.List));
                    Require(list != null, "The picker does not expose an items list.");
                    if (fillerCount.HasValue)
                    {
                        string path = mode == "folder" ? folder : file;
                        var row = FindRow(list, path);
                        Point point = FindPoint(dialog, row, delegate(AutomationElement hit) { return IsWithin(hit, row); });
                        MovePointer(dialog, point);
                        placed = point;
                        moved = true;
                        bool first = MeasurePreview(mode, "first", fillerCount.Value, path, foregroundTime.ElapsedMilliseconds);
                        bool again = MeasurePreview(mode, "repeat", fillerCount.Value, path, foregroundTime.ElapsedMilliseconds);
                        Require(!requireSuccess || (first && again), "An early or repeated press failed in the " + mode + " picker.");
                        Native.Rect outer;
                        Require(GetWindowRect(dialog, out outer), "Could not calibrate the picker row position.");
                        return new Point(point.X - outer.Left, point.Y - outer.Top);
                    }
                    WaitForPickerFocus(dialog);
                    Point blank = CheckNegativeAreas(dialog, root, list);
                    MovePointer(dialog, blank);
                    placed = blank;
                    moved = true;
                    var blankOrigin = ExplorerActivation.CaptureDown();
                    var blankTarget = blankOrigin == null ? null : blankOrigin.CaptureTarget();
                    if (blankTarget != null)
                        Require(ShellSelection.Read(blankTarget) == null, "The picker produced a path for an empty part of the list.");
                    foreach (string path in mode == "folder" ? new[] { folder } : new[] { folder, file })
                    {
                        var row = FindRow(list, path);
                        Point point = FindPoint(dialog, row, delegate(AutomationElement hit) { return IsWithin(hit, row); });
                        MovePointer(dialog, point);
                        placed = point;
                        VerifyPreview(mode, dialog, root, row, path, point);
                    }
                }
                finally
                {
                    Point current;
                    if (moved && Native.GetPhysicalCursorPos(out current) && current == placed && SafeToMove())
                        SetPhysicalCursorPos(original.X, original.Y);
                    if (!fixture.HasExited) fixture.Kill();
                    fixture.WaitForExit(2500);
                }
            }
            return null;
        }

        private static bool MeasurePreview(string mode, string press, int fillerCount, string path, long afterForeground)
        {
            var origin = ExplorerActivation.CaptureDown();
            var prep = origin == null ? null : Preview.Prepare(origin.CaptureTarget());
            // Let first-stage preparation run while the finger builds pressure.
            Thread.Sleep(65);
            var pressClock = Stopwatch.StartNew();
            var target = origin == null ? null : origin.CaptureTarget();
            while (target == null && origin != null && origin.StillWaitingForActivation((int)pressClock.ElapsedMilliseconds))
            {
                Application.DoEvents();
                Thread.Sleep(15);
                target = origin.CaptureTarget();
            }
            if (target == null)
            {
                if (prep != null) prep.Cancel();
                Console.WriteLine("{0} {1} ({2} extra files) capture missed. Foreground to down {3} ms.",
                    mode, press, fillerCount, afterForeground);
                return false;
            }
            string status = null;
            var preview = Preview.TryOpen(target, prep, delegate(string text) { status = text; }, null);
            IntPtr window = IntPtr.Zero;
            try
            {
                Wait(delegate { return preview.FirstFrameMilliseconds >= 0 || preview.IsClosed; }, 3500,
                    "Timed out waiting for the measured preview.");
                window = preview.WindowHandle;
                bool correct = preview.FirstFrameMilliseconds >= 0 && SameFixturePath(PreviewedFile(preview), path);
                Console.WriteLine("{0} {1} ({2} extra files): {3}. Foreground to down {4} ms, deep to sample {5} ms, " +
                    "selection {6} ms, dispatch {7} ms, first frame {8} ms, attempts {9}. {10}", mode, press, fillerCount,
                    correct ? "PASS" : "MISS", afterForeground, pressClock.ElapsedMilliseconds, preview.SelectionMilliseconds,
                    preview.DispatchMilliseconds, preview.FirstFrameMilliseconds, preview.SelectionAttempts, status ?? "");
                return correct;
            }
            finally
            {
                preview.Close();
                if (prep != null) prep.Cancel();
                if (window != IntPtr.Zero)
                    Wait(delegate { return !Native.IsWindowVisible(window); }, 2500, "The measured preview remained open.");
            }
        }

        private static Point CheckNegativeAreas(IntPtr dialog, AutomationElement root, AutomationElement list)
        {
            var search = root.FindFirst(TreeScope.Descendants, ById("SearchEditBox"));
            Require(search != null, "Expected the picker search box.");
            Point searchPoint = FindPoint(dialog, search, delegate(AutomationElement hit) { return IsWithin(hit, search); });
            Require(Preview.CommonPickerSurfaceAt(searchPoint, dialog, dialog) == null, "The picker captured its search box.");

            var confirmHandle = GetDlgItem(dialog, 1);
            Native.Rect confirmRect;
            if (confirmHandle != IntPtr.Zero && GetWindowRect(confirmHandle, out confirmRect))
            {
                Point at = new Point((confirmRect.Left + confirmRect.Right) / 2, (confirmRect.Top + confirmRect.Bottom) / 2);
                Require(Native.GetAncestor(Native.WindowFromPhysicalPoint(at), 2) == dialog,
                    "The fixture confirm control is obscured.");
                Require(Preview.CommonPickerSurfaceAt(at, dialog, dialog) == null, "The picker captured its confirm control.");
            }
            var nameField = NameField(root);
            if (nameField != null)
            {
                Point at = FindPoint(dialog, nameField, delegate(AutomationElement hit) { return IsWithin(hit, nameField); });
                Require(Preview.CommonPickerSurfaceAt(at, dialog, dialog) == null, "The picker captured its filename field.");
            }
            return FindPoint(dialog, list, delegate(AutomationElement hit) { return Automation.Compare(hit, list); });
        }

        private static void MovePointer(IntPtr dialog, Point point)
        {
            Require(SafeToMove() && Native.GetForegroundWindow() == dialog &&
                Native.GetAncestor(Native.WindowFromPhysicalPoint(point), 2) == dialog,
                "Input became active or the fixture point is obscured.");
            Require(SetPhysicalCursorPos(point.X, point.Y), "Could not position the pointer over the fixture control.");
        }

        private static AutomationElement FindRow(AutomationElement list, string path, bool scrollToFind = false)
        {
            string leaf = Path.GetFileName(path);
            var name = new OrCondition(new PropertyCondition(AutomationElement.NameProperty, leaf),
                new PropertyCondition(AutomationElement.NameProperty, Path.GetFileNameWithoutExtension(leaf)));
            AutomationElement row = null;
            Wait(delegate {
                row = list.FindFirst(TreeScope.Descendants, new AndCondition(itemType, name));
                if (scrollToFind)
                {
                    object pattern;
                    if (row == null && list.TryGetCurrentPattern(ScrollPattern.Pattern, out pattern))
                    {
                        var scroll = (ScrollPattern)pattern;
                        if (scroll.Current.VerticallyScrollable && scroll.Current.VerticalScrollPercent < 100)
                            scroll.ScrollVertical(ScrollAmount.LargeIncrement);
                    }
                    if (row != null && row.Current.IsOffscreen && row.TryGetCurrentPattern(ScrollItemPattern.Pattern, out pattern))
                        ((ScrollItemPattern)pattern).ScrollIntoView();
                }
                return row != null && !row.Current.BoundingRectangle.IsEmpty;
            }, 2500, "The fixture row was not exposed: " + leaf);
            return row;
        }

        private static Point FindPoint(IntPtr dialog, AutomationElement element, Func<AutomationElement,bool> matches)
        {
            var bounds = element.Current.BoundingRectangle;
            System.Windows.Point clickable;
            if (element.TryGetClickablePoint(out clickable))
            {
                var at = new Point((int)clickable.X, (int)clickable.Y);
                if (PointMatches(dialog, at, matches)) return at;
            }
            foreach (double y in new[] { 0.5, 0.75, 0.9, 0.25 })
            foreach (double x in new[] { 0.04, 0.12, 0.3, 0.5, 0.75, 0.92 })
            {
                var at = new Point((int)(bounds.Left + bounds.Width * x), (int)(bounds.Top + bounds.Height * y));
                if (PointMatches(dialog, at, matches)) return at;
            }
            throw new InvalidOperationException("No unobscured point found for a fixture control: " + element.Current.Name);
        }

        private static bool PointMatches(IntPtr dialog, Point at, Func<AutomationElement,bool> matches)
        {
            if (Native.GetAncestor(Native.WindowFromPhysicalPoint(at), 2) != dialog) return false;
            var hit = AutomationElement.FromPoint(new System.Windows.Point(at.X, at.Y));
            return hit != null && matches(hit);
        }

        private static bool IsWithin(AutomationElement hit, AutomationElement parent)
        {
            for (int depth = 0; hit != null && depth < 8; depth++, hit = TreeWalker.RawViewWalker.GetParent(hit))
                if (Automation.Compare(hit, parent)) return true;
            return false;
        }

        private static void VerifyPreview(string mode, IntPtr dialog, AutomationElement root, AutomationElement row,
            string path, Point point)
        {
            Point cursor;
            Require(Native.GetPhysicalCursorPos(out cursor) && cursor == point && SafeToMove() &&
                Native.GetForegroundWindow() == dialog, "The foreground or pointer changed before opening the fixture preview.");
            var origin = ExplorerActivation.CaptureDown();
            var target = origin == null ? null : origin.CaptureTarget();
            Require(target != null && target.CommonPicker && target.Foreground == dialog,
                "The ordinary physical capture route missed the " + mode + " picker row. HWND chain: " + WindowChain(point));
            AutomationElement focus = AutomationElement.FocusedElement;
            IntPtr focusedWindow = FocusedWindow();
            var nameField = NameField(root);
            Require(mode == "folder" || nameField != null, "The picker did not expose its initial filename field.");
            object before = ReadValue(nameField), selected = row.GetCurrentPropertyValue(SelectionItemPattern.IsSelectedProperty, true);
            string status = null;
            int opened = 0;
            IntPtr window = IntPtr.Zero;
            var prep = Preview.Prepare(target);
            var session = Preview.TryOpen(target, prep, delegate(string text) { status = text; }, delegate { opened++; });
            Require(session != null, "The picker preview request was not created.");
            bool closePicker = mode == "folder";
            try
            {
                Wait(delegate { return session.WindowHandle != IntPtr.Zero && Native.IsWindowVisible(session.WindowHandle); },
                    4500, delegate { return "No preview for " + mode + " " + Path.GetFileName(path) + ". Status: " + status +
                        ". HWND chain: " + WindowChain(point); });
                window = session.WindowHandle;
                Require(opened == 1 && SameFixturePath(PreviewedFile(session), path),
                    "The preview resolved a different file or dispatched more than once.");
                var afterFocus = AutomationElement.FocusedElement;
                bool focusUnchanged = focus == null ? afterFocus == null : afterFocus != null && Automation.Compare(focus, afterFocus);
                IntPtr afterWindow = FocusedWindow();
                Require(Native.GetForegroundWindow() == dialog && focusedWindow == afterWindow && focusUnchanged,
                    "The " + mode + " preview changed focus. Foreground is " + Native.ClassName(Native.GetForegroundWindow()) +
                    "; native focus " + focusedWindow + " / " + Native.ClassName(focusedWindow) + " -> " +
                    afterWindow + " / " + Native.ClassName(afterWindow) + "; UIA " + DescribeFocus(focus) + " -> " + DescribeFocus(afterFocus));
                Require(object.Equals(before, ReadValue(nameField)) &&
                    object.Equals(selected, row.GetCurrentPropertyValue(SelectionItemPattern.IsSelectedProperty, true)),
                    "The preview changed a picker field or selected a row.");
                if (closePicker)
                {
                    Require(session.KeepAfterRelease(), "The picker preview could not be kept after release.");
                    Wait(delegate { return session.RetainedLocalWindowHandle == window && Native.IsWindowVisible(window); },
                        2500, "The preview was not retained over the picker.");
                    Require(Native.GetForegroundWindow() == dialog && Native.PostMessage(dialog, 0x0010, IntPtr.Zero, IntPtr.Zero),
                        "Could not cancel the owned fixture picker.");
                    Wait(delegate { return session.IsClosed && !Native.IsWindowVisible(dialog); },
                        2500, "Closing the picker failed to close its retained preview.");
                }
            }
            finally { session.Close(); if (prep != null) prep.Cancel(); }
            Wait(delegate { return !Native.IsWindowVisible(window); }, 2500, "Closing the press left the picker preview visible.");
            if (!closePicker)
                Require(Native.IsWindowVisible(dialog) && Native.GetForegroundWindow() == dialog,
                    "The preview closed the picker or left another window active.");
            Console.WriteLine("Verified {0} / {1}, selection and focus preserved, {2}", mode, Directory.Exists(path) ? "folder" : "file",
                closePicker ? "retained preview closed automatically with picker" : "preview closed on release");
        }

        private static string PreviewedFile(PreviewSession session)
        {
            // Selection runs on a snapshot. The session, rather than the press
            // target held by this fixture, owns the path returned by the worker.
            var field = typeof(PreviewSession).GetField("selectedFile",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
            return (string)field.GetValue(session);
        }

        private static string WindowChain(Point point)
        {
            var chain = new StringBuilder();
            for (IntPtr window = Native.WindowFromPhysicalPoint(point); window != IntPtr.Zero; window = Native.GetAncestor(window, 1))
            {
                if (chain.Length != 0) chain.Append(" -> ");
                chain.Append(Native.ClassName(window));
            }
            return chain.ToString();
        }

        private static void WaitForPickerFocus(IntPtr dialog)
        {
            var clock = Stopwatch.StartNew();
            IntPtr previous = IntPtr.Zero;
            long stableSince = 0;
            Wait(delegate {
                IntPtr actual = FocusedWindow();
                if (previous != actual || actual == IntPtr.Zero || Native.GetForegroundWindow() != dialog)
                    stableSince = clock.ElapsedMilliseconds;
                previous = actual;
                return clock.ElapsedMilliseconds - stableSince >= 250;
            }, 2200, "The system picker did not settle its native keyboard focus.");
        }

        private static string DescribeFocus(AutomationElement element)
        {
            if (element == null) return "missing";
            try { return element.Current.ControlType.ProgrammaticName + "/" + element.Current.AutomationId; }
            catch (ElementNotAvailableException) { return "unavailable"; }
        }

        private static IntPtr FocusedWindow()
        {
            var info = new GuiThreadInfo { Size = Marshal.SizeOf(typeof(GuiThreadInfo)) };
            return GetGUIThreadInfo(0, ref info) ? info.Focus : IntPtr.Zero;
        }

        private static object ReadValue(AutomationElement control)
        {
            return control == null ? null : control.GetCurrentPropertyValue(ValuePattern.ValueProperty, true);
        }

        private static AutomationElement NameField(AutomationElement root)
        {
            var nameField = root.FindFirst(TreeScope.Descendants, new AndCondition(
                new OrCondition(ById("1148"), ById("1152")),
                new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Edit)));
            return nameField ?? root.FindFirst(TreeScope.Descendants,
                new PropertyCondition(ValuePattern.ValueProperty, InitialFileName));
        }

        private static Condition ById(string id) { return new PropertyCondition(AutomationElement.AutomationIdProperty, id); }

        private static bool SafeToMove()
        {
            foreach (int key in new[] { 0x01, 0x02, 0x04, 0x10, 0x11, 0x12, 0x5B, 0x5C })
                if (Native.GetAsyncKeyState(key) < 0) return false;
            return true;
        }

        private static void Wait(Func<bool> ready, int timeout, string message)
        {
            Wait(ready, timeout, delegate { return message; });
        }

        private static void Wait(Func<bool> ready, int timeout, Func<string> message)
        {
            var watch = Stopwatch.StartNew();
            do
            {
                Application.DoEvents();
                if (ready()) return;
                Thread.Sleep(15);
            } while (watch.ElapsedMilliseconds < timeout);
            throw new InvalidOperationException(message());
        }

        private static void Require(bool condition, string message)
        {
            if (!condition) throw new InvalidOperationException(message);
        }

        internal static void ShowFixture(string mode, string directory, string ready)
        {
            Application.EnableVisualStyles();
            using (var owner = new Form { Text = "TrackpadForceClick picker test host", ShowInTaskbar = true,
                StartPosition = FormStartPosition.CenterScreen, ClientSize = new Size(320, 120) })
            using (var publish = new System.Windows.Forms.Timer { Interval = 50 })
            using (var deadline = new System.Windows.Forms.Timer { Interval = 35000 })
            {
                deadline.Tick += delegate { Environment.Exit(3); };
                publish.Tick += delegate {
                    IntPtr dialog = GetLastActivePopup(owner.Handle);
                    if (dialog == owner.Handle || !Native.IsWindowVisible(dialog) || Native.ClassName(dialog) != "#32770") return;
                    File.WriteAllText(ready, dialog.ToInt64().ToString(CultureInfo.InvariantCulture));
                    publish.Stop();
                };
                owner.Shown += delegate { owner.BeginInvoke((Action)delegate {
                    deadline.Start();
                    publish.Start();
                    bool search = mode.StartsWith("search-", StringComparison.Ordinal);
                    bool restore = mode.StartsWith("restore-", StringComparison.Ordinal);
                    string kind = search || restore ? mode.Substring(mode.IndexOf('-') + 1) : mode;
                    ShowDialog(kind, directory, owner.Handle, search ? ready : null, restore);
                    owner.Close();
                }); };
                Application.Run(owner);
            }
        }

        private static void ShowDialog(string mode, string directory, IntPtr owner, string searchControl = null, bool restore = false)
        {
            bool save = mode == "save";
            bool folders = mode == "folder";
            if (!save && !folders && mode != "open") throw new ArgumentException("Unexpected picker fixture mode", "mode");
            var dialogClass = new Guid(save ? "C0B4E2F3-BA21-4773-8DBA-335EC946EB8B" : "DC1C5A9C-E88A-4DDE-A5A1-60F82A20AEF7");
            var dialog = (IFileDialog)Activator.CreateInstance(Type.GetTypeFromCLSID(dialogClass));
            IShellItem folder = null;
            try
            {
                if (searchControl != null || restore)
                {
                    Guid fixtureId = Guid.NewGuid();
                    dialog.SetClientGuid(ref fixtureId);
                }
                uint options;
                dialog.GetOptions(out options);
                dialog.SetOptions(options | 0x40 | (folders ? 0x20u : 0));
                var iid = typeof(IShellItem).GUID;
                Marshal.ThrowExceptionForHR(SHCreateItemFromParsingName(directory, IntPtr.Zero, ref iid, out folder));
                dialog.SetFolder(folder);
                dialog.SetTitle("TrackpadForceClick picker " + mode);
                if (!folders) dialog.SetFileName(InitialFileName);
                using (var timer = CreateSearchGroupingTimer(dialog, searchControl))
                {
                    if (timer != null) timer.Start();
                    int result = dialog.Show(owner);
                    if (result != unchecked((int)0x800704C7)) Marshal.ThrowExceptionForHR(result);
                }
            }
            finally
            {
                if (folder != null) Marshal.ReleaseComObject(folder);
                Marshal.ReleaseComObject(dialog);
            }
        }

        [DllImport("user32.dll")] private static extern bool SetPhysicalCursorPos(int x, int y);
        [DllImport("user32.dll")] private static extern IntPtr GetLastActivePopup(IntPtr owner);
        [DllImport("user32.dll")] private static extern IntPtr GetDlgItem(IntPtr dialog, int id);
        [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr window, out Native.Rect bounds);
        [DllImport("user32.dll")] private static extern bool GetGUIThreadInfo(uint threadId, ref GuiThreadInfo info);
        [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
        private static extern int SHCreateItemFromParsingName(string path, IntPtr context, ref Guid iid, out IShellItem item);
        [DllImport("shell32.dll")]
        private static extern int SHGetKnownFolderPath(ref Guid id, uint flags, IntPtr token, out IntPtr path);

        [StructLayout(LayoutKind.Sequential)]
        private struct GuiThreadInfo
        {
            internal int Size, Flags;
            internal IntPtr Active, Focus, Capture, MenuOwner, MoveSize, Caret;
            internal Native.Rect CaretBounds;
        }

        [ComImport, Guid("43826D1E-E718-42EE-BC55-A1E261C37BFE"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IShellItem
        {
            void BindToHandler(); void GetParent();
            void GetDisplayName(uint format, [MarshalAs(UnmanagedType.LPWStr)] out string name);
        }

        [ComImport, Guid("42F85136-DB7E-439C-85F1-E4075D135FC8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IFileDialog
        {
            [PreserveSig] int Show(IntPtr owner);
            void SetFileTypes(uint count, IntPtr types);
            void SetFileTypeIndex(uint index);
            void GetFileTypeIndex(out uint index);
            void Advise(IntPtr sink, out uint cookie);
            void Unadvise(uint cookie);
            void SetOptions(uint options);
            void GetOptions(out uint options);
            void SetDefaultFolder(IShellItem folder);
            void SetFolder(IShellItem folder);
            void GetFolder(out IShellItem folder);
            void GetCurrentSelection(out IShellItem selected);
            void SetFileName([MarshalAs(UnmanagedType.LPWStr)] string name);
            void GetFileName(out IntPtr name);
            void SetTitle([MarshalAs(UnmanagedType.LPWStr)] string title);
            void SetOkButtonLabel(); void SetFileNameLabel(); void GetResult(); void AddPlace(); void SetDefaultExtension(); void Close();
            void SetClientGuid(ref Guid id);
        }
    }
}
