using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Automation;
using System.Windows.Forms;

namespace TrackpadForceClick
{
    internal static partial class CommonPickerSmoke
    {
        internal static void RunSearch()
        {
            Application.EnableVisualStyles();
            string root = Path.Combine(Path.GetTempPath(), "TrackpadForceClick-picker-search-" + Guid.NewGuid().ToString("N"));
            string first = Path.Combine(root, "First folder"), second = Path.Combine(root, "Second folder");
            const string fileQuery = "TrackpadPickerSearchFile", folderQuery = "TrackpadPickerSearchFolder";
            string unique = Path.Combine(second, fileQuery + " A.txt");
            string duplicate = Path.Combine(first, fileQuery + " B.txt");
            string otherDuplicate = Path.Combine(second, Path.GetFileName(duplicate));
            string uniqueFolder = Path.Combine(second, folderQuery + " A");
            string duplicateFolder = Path.Combine(first, folderQuery + " B");
            string otherDuplicateFolder = Path.Combine(second, Path.GetFileName(duplicateFolder));
            Directory.CreateDirectory(uniqueFolder);
            Directory.CreateDirectory(duplicateFolder);
            Directory.CreateDirectory(otherDuplicateFolder);
            try
            {
                File.WriteAllText(unique, "The second folder's unique file.");
                File.WriteAllText(duplicate, "First candidate");
                File.WriteAllText(otherDuplicate, "Second candidate");
                foreach (string mode in new[] { "open", "save" })
                    CheckSearchDialog(mode, root, fileQuery, unique, duplicate);
                CheckSearchDialog("folder", root, folderQuery, uniqueFolder, duplicateFolder);
            }
            finally
            {
                File.Delete(unique);
                File.Delete(duplicate);
                File.Delete(otherDuplicate);
                Directory.Delete(uniqueFolder);
                Directory.Delete(duplicateFolder);
                Directory.Delete(otherDuplicateFolder);
                Directory.Delete(first);
                Directory.Delete(second);
                Directory.Delete(root);
            }
        }

        private static void CheckSearchDialog(string mode, string directory, string query, string unique, string duplicate)
        {
            string ready = directory + ".search-" + mode;
            string request = ready + ".group", response = ready + ".result", submit = ready + ".submit";
            string launch = "--common-picker-fixture search-" + mode + " " + Preview.QuoteItemPath(directory) + " " + Preview.QuoteItemPath(ready);
            using (var fixture = Process.Start(new ProcessStartInfo(Application.ExecutablePath, launch) { UseShellExecute = false }))
            {
                IntPtr dialog = IntPtr.Zero;
                try
                {
                    Wait(delegate {
                        long handle;
                        if (fixture.HasExited) throw new InvalidOperationException("The search fixture exited early.");
                        if (!File.Exists(ready) || !Int64.TryParse(File.ReadAllText(ready), out handle)) return false;
                        dialog = new IntPtr(handle);
                        return Native.IsWindowVisible(dialog) && Native.OwnedBy(dialog, fixture.Id);
                    }, 5000, "The search fixture did not show its dialog.");

                    var root = AutomationElement.FromHandle(dialog);
                    var search = root.FindFirst(TreeScope.Descendants, ById("SearchEditBox"));
                    Require(search != null, "The fixture search input is missing.");
                    var host = TreeWalker.RawViewWalker.GetParent(search);
                    IntPtr searchWindow = host == null ? IntPtr.Zero : new IntPtr(host.Current.NativeWindowHandle);
                    Require(searchWindow != IntPtr.Zero && Native.IsChild(dialog, searchWindow) && Native.OwnedBy(searchWindow, fixture.Id),
                        "The fixture search control does not have an owned native window.");
                    Native.SetForegroundWindow(dialog);
                    search.SetFocus();
                    ((ValuePattern)search.GetCurrentPattern(ValuePattern.Pattern)).SetValue(query);
                    Wait(() => Equals(ReadValue(search), query), 2000, "The fixture search input did not accept its query.");
                    File.WriteAllText(submit, searchWindow.ToInt64().ToString(System.Globalization.CultureInfo.InvariantCulture));

                    AutomationElement scope = null;
                    var expected = new AndCondition(itemType, new OrCondition(
                        new PropertyCondition(AutomationElement.NameProperty, Path.GetFileName(unique)),
                        new PropertyCondition(AutomationElement.NameProperty, Path.GetFileNameWithoutExtension(unique))));
                    Wait(delegate {
                        scope = root.FindFirst(TreeScope.Descendants, ById("listview"));
                        return scope != null && scope.FindFirst(TreeScope.Descendants, expected) != null;
                    }, 10000, "The " + mode + " picker did not publish the synthetic search result.");

                    foreach (bool grouped in new[] { false, true })
                    {
                        string state = grouped ? "grouped" : "ungrouped";
                        File.WriteAllText(request, state);
                        Wait(delegate { return ReadFixtureSignal(response) == state; }, 2500,
                            "The fixture could not set search grouping to " + state + ".");
                        AutomationElement row = null;
                        Wait(delegate {
                            scope = root.FindFirst(TreeScope.Descendants, ById("listview"));
                            row = scope == null ? null : scope.FindFirst(TreeScope.Descendants, expected);
                            return row != null && !row.Current.BoundingRectangle.IsEmpty && IsGroupedSearchRow(row) == grouped;
                        }, 3500, () => "The " + mode + " search result is missing in the " + state + " view. " +
                            (row == null ? "No matching row." : "Visible bounds: " + row.Current.BoundingRectangle +
                                ", grouped: " + IsGroupedSearchRow(row)));
                        VerifySearchResult(dialog, root, row, unique, SelectionIssue.None);
                        VerifySearchResult(dialog, root, FindRow(scope, duplicate), null, SelectionIssue.AmbiguousPickerItem);
                        Console.WriteLine("Verified {0} picker, {1} search results, exact nested path and ambiguous duplicates", mode, state);
                    }

                    if (mode == "open") VerifySearchPathColumn(dialog, root, request, response, directory, duplicate);
                }
                finally
                {
                    if (!fixture.HasExited && Native.IsWindowVisible(dialog) && Native.OwnedBy(dialog, fixture.Id))
                        Native.PostMessage(dialog, 0x0010, IntPtr.Zero, IntPtr.Zero);
                    if (!fixture.WaitForExit(1100)) fixture.Kill();
                    fixture.WaitForExit(2500);
                    File.Delete(ready);
                    File.Delete(request);
                    File.Delete(response);
                    File.Delete(submit);
                }
            }
        }

        private static void VerifySearchPathColumn(IntPtr dialog, AutomationElement root, string request, string response,
            string directory, string path)
        {
            File.WriteAllText(request, "path-column");
            Wait(() => ReadFixtureSignal(response) == "path-column", 2500,
                "The fixture could not display the search result folder column.");
            AutomationElement match = null;
            string search = "search-ms:query=fixture&crumb=location:" + Uri.EscapeDataString(directory);
            Wait(delegate {
                var view = root.FindFirst(TreeScope.Descendants, ById("listview"));
                if (view == null) return false;
                string name = Path.GetFileName(path), stem = Path.GetFileNameWithoutExtension(path);
                var condition = new AndCondition(itemType, new OrCondition(
                    new PropertyCondition(AutomationElement.NameProperty, name), new PropertyCondition(AutomationElement.NameProperty, stem)));
                var rows = view.FindAll(TreeScope.Descendants, condition);
                foreach (AutomationElement row in rows)
                {
                    string folder = PickerSearchSelection.ResultDirectory(row);
                    if (folder == null) continue;
                    SelectionIssue issue;
                    var item = PickerSearchSelection.FindItem(search, folder, name, null, out issue);
                    if (item != null && String.Equals(item.FilePath, path, StringComparison.OrdinalIgnoreCase))
                    { match = row; break; }
                }
                return match != null;
            }, 3000, "The search result row did not expose its folder path.");
            VerifySearchResult(dialog, root, match, path, SelectionIssue.None);
            Console.WriteLine("Verified an exact path from the folder column for an otherwise ambiguous search result.");
        }

        private static string ReadFixtureSignal(string path)
        {
            try
            {
                using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                using (var reader = new StreamReader(stream)) return reader.ReadToEnd();
            }
            catch (IOException) { return null; }
        }

        private static bool IsGroupedSearchRow(AutomationElement row)
        {
            for (var parent = TreeWalker.RawViewWalker.GetParent(row); parent != null;
                parent = TreeWalker.RawViewWalker.GetParent(parent))
            {
                if (parent.Current.ControlType == ControlType.Group) return true;
                if (parent.Current.ControlType == ControlType.List) break;
            }
            return false;
        }

        private static void VerifySearchResult(IntPtr dialog, AutomationElement root, AutomationElement row,
            string expected, SelectionIssue expectedIssue)
        {
            object scroll;
            if (row.Current.IsOffscreen && row.TryGetCurrentPattern(ScrollItemPattern.Pattern, out scroll))
                ((ScrollItemPattern)scroll).ScrollIntoView();
            var cache = new CacheRequest();
            cache.Add(AutomationElement.NameProperty);
            cache.Add(AutomationElement.BoundingRectangleProperty);
            cache.Add(AutomationElement.IsOffscreenProperty);
            var bounds = System.Windows.Rect.Empty;
            AutomationElement cached = null;
            var clock = Stopwatch.StartNew();
            long stableSince = 0;
            Wait(delegate {
                cached = row.GetUpdatedCache(cache);
                var current = cached.Cached.BoundingRectangle;
                if (current != bounds || cached.Cached.IsOffscreen || current.IsEmpty) stableSince = clock.ElapsedMilliseconds;
                bounds = current;
                return clock.ElapsedMilliseconds - stableSince >= 120;
            }, 2500, "The fixture search row did not settle in its visible viewport.");
            IntPtr view = Native.SingleVisibleChild(dialog, "SHELLDLL_DefView", null);
            Require(view != IntPtr.Zero && !bounds.IsEmpty, "The synthetic result does not have a visible Shell row.");
            var target = new PreviewTarget { Foreground = dialog, ForegroundAtDown = dialog, ShellView = view, Hit = view,
                CommonPicker = true, Point = new Point((int)(bounds.Left + bounds.Width / 2), (int)(bounds.Top + bounds.Height / 2)) };
            target.PickerPreparedLocation = CommonPickerSelection.WarmLocation(target);
            Require(PickerSearchSelection.IsSearchLocation(target.PickerPreparedLocation), "The fixture is not in a confirmed search location.");
            var nameField = NameField(root);
            object fileName = ReadValue(nameField);
            object selected = row.GetCurrentPropertyValue(SelectionItemPattern.IsSelectedProperty, true);
            SelectionIssue issue;
            string actual = ShellSelection.Read(target, cached, out issue);
            Require(String.Equals(actual, expected, StringComparison.OrdinalIgnoreCase) && issue == expectedIssue,
                "Unexpected result from the live search row: " + issue + ".");
            if (expected != null) VerifySearchPreview(target, cached, expected);
            Require(Object.Equals(fileName, ReadValue(nameField)) &&
                Object.Equals(selected, row.GetCurrentPropertyValue(SelectionItemPattern.IsSelectedProperty, true)),
                "Search preview changed the dialog selection or file name.");
        }

        private static void VerifySearchPreview(PreviewTarget target, AutomationElement row, string expected)
        {
            // The fixture supplies the real held row without moving the physical mouse.
            var preparation = new PreviewPreparation(target, false,
                delegate(PreviewTarget snapshot, AutomationElement ignored, out SelectionIssue issue) {
                    string file = ShellSelection.Read(snapshot, row, out issue);
                    Require(String.Equals(file, expected, StringComparison.OrdinalIgnoreCase), "The preview dispatched a different search result.");
                    return file;
                }, snapshot => Native.IsWindowVisible(snapshot.Foreground) && Native.IsWindowVisible(snapshot.ShellView));
            string status = null;
            int openings = 0;
            var session = Preview.TryOpen(target, preparation, text => status = text, () => openings++);
            Require(session != null, "The preview did not create a session for the confirmed result.");
            IntPtr window = IntPtr.Zero;
            try
            {
                Wait(delegate {
                    window = session.WindowHandle;
                    return openings == 1 && window != IntPtr.Zero && Native.IsWindowVisible(window);
                }, 4000, () => "The search result did not show its preview. " + status);
            }
            finally { session.Close(); }
            Wait(() => !Native.IsWindowVisible(window), 2500, "The search preview did not close after release.");
        }

        private static Timer CreateSearchGroupingTimer(IFileDialog dialog, string control)
        {
            if (control == null) return null;
            string last = null;
            bool submitted = false;
            var timer = new Timer { Interval = 60 };
            timer.Tick += delegate {
                if (!submitted)
                {
                    long handle;
                    if (!Int64.TryParse(ReadFixtureSignal(control + ".submit"), out handle)) return;
                    IntPtr input = new IntPtr(handle);
                    IntPtr owner = Native.GetAncestor(input, 2);
                    if (!Native.OwnedBy(input, Process.GetCurrentProcess().Id) || Native.ClassName(owner) != Preview.CommonDialogClass) return;
                    // Activate the search control on the test dialog's own GUI thread.
                    SetFocus(input);
                    submitted = Native.PostMessage(input, 0x0100, new IntPtr(13), new IntPtr(0x1c0001)) &&
                        Native.PostMessage(input, 0x0101, new IntPtr(13), new IntPtr(unchecked((int)0xc01c0001)));
                }
                string requested = ReadFixtureSignal(control + ".group");
                bool pathColumn = requested == "path-column";
                if (requested == last || (!pathColumn && requested != "grouped" && requested != "ungrouped")) return;
                Guid service = new Guid("CDE725B0-CCC9-4519-917E-325D72FAB4CE"); // SID_SFolderView
                Guid type = typeof(IFixtureFolderView).GUID;
                var provider = dialog as IFixtureServiceProvider;
                IFixtureFolderView view;
                if (provider == null || provider.QueryService(ref service, ref type, out view) != 0 || view == null) return;
                try
                {
                    var key = new FixturePropertyKey();
                    if (requested == "grouped")
                    {
                        key.Format = new Guid("B725F130-47EF-101A-A5F1-02608C9EEBAC");
                        key.Id = 10; // System.ItemNameDisplay
                    }
                    const uint noGrouping = 0x100000;
                    if (view.SetCurrentFolderFlags(noGrouping, requested == "grouped" ? 0 : noGrouping) < 0 ||
                        view.SetGroupBy(ref key, true) < 0) return;
                    if (pathColumn)
                    {
                        var columns = view as IFixtureColumnManager;
                        if (columns == null || view.SetCurrentViewMode(4) < 0 || columns.SetColumns(new[] {
                            new FixturePropertyKey { Format = new Guid("B725F130-47EF-101A-A5F1-02608C9EEBAC"), Id = 10 },
                            new FixturePropertyKey { Format = new Guid("DABD30ED-0043-4789-A7F8-D013A4736622"), Id = 100 }
                        }, 2) < 0) return;
                    }
                    last = requested;
                    File.WriteAllText(control + ".result", requested);
                }
                finally { Marshal.ReleaseComObject(view); }
            };
            return timer;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct FixturePropertyKey { internal Guid Format; internal uint Id; }

        [DllImport("user32.dll")]
        private static extern IntPtr SetFocus(IntPtr window);

        [ComImport, Guid("6D5140C1-7436-11CE-8034-00AA006009FA"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IFixtureServiceProvider
        {
            [PreserveSig] int QueryService(ref Guid service, ref Guid type, [MarshalAs(UnmanagedType.Interface)] out IFixtureFolderView view);
        }

        [ComImport, Guid("1AF3A467-214F-4298-908E-06B03E0B39F9"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IFixtureFolderView
        {
            void GetCurrentViewMode();
            [PreserveSig] int SetCurrentViewMode(uint mode);
            void GetFolder(); void Item(); void ItemCount();
            void Items(); void GetSelectionMarkedItem(); void GetFocusedItem(); void GetItemPosition(); void GetSpacing();
            void GetDefaultSpacing(); void GetAutoArrange(); void SelectItem(); void SelectAndPositionItems();
            [PreserveSig] int SetGroupBy(ref FixturePropertyKey key, [MarshalAs(UnmanagedType.Bool)] bool ascending);
            void GetGroupBy(); void SetViewProperty(); void GetViewProperty(); void SetTileViewProperties();
            void SetExtendedTileViewProperties(); void SetText();
            [PreserveSig] int SetCurrentFolderFlags(uint mask, uint flags);
        }

        [ComImport, Guid("D8EC27BB-3F3B-4042-B10A-4ACFD924D453"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IFixtureColumnManager
        {
            void SetColumnInfo(); void GetColumnInfo(); void GetColumnCount(); void GetColumns();
            [PreserveSig] int SetColumns([MarshalAs(UnmanagedType.LPArray, SizeParamIndex = 1)] FixturePropertyKey[] columns, uint count);
        }
    }
}
