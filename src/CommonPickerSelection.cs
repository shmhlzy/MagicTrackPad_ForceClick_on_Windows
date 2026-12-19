using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Automation;

namespace TrackpadForceClick
{
    internal static class CommonPickerSelection
    {
        private const uint NormalDisplayName = 0, FileSystemPath = 0x80058000;
        internal const int EnumerationBudgetMs = 850;
        private static readonly System.Threading.SemaphoreSlim NetworkLookups = new System.Threading.SemaphoreSlim(2);
        private const uint CaptionCacheMs = 1500;
        private static readonly Guid EnumItemsHandler = new Guid("94f60519-2850-4924-aa5a-d15e84868039");
        private static readonly char[] AddressSeparators = { ':', '\uFF1A' };
        private static readonly char[] AddressSpacing = { ' ', '\t', '\u00A0', '\u200E', '\u200F', '\u202F' };
        private static readonly Condition DirectoryControls = new OrCondition(
            new AndCondition(new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.ToolBar),
                new PropertyCondition(AutomationElement.AutomationIdProperty, "1001")),
            new AndCondition(new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Edit),
                new PropertyCondition(AutomationElement.AutomationIdProperty, "SearchEditBox")));
        private static readonly Condition SelectedNavigationItems = new AndCondition(
            new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.TreeItem),
            new PropertyCondition(SelectionItemPattern.IsSelectedProperty, true));
        private static readonly Condition PickerNavigationTree = new AndCondition(
            new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Tree),
            new PropertyCondition(AutomationElement.AutomationIdProperty, "100"));
        private static readonly Condition VisibleCloudRows = new AndCondition(
            new PropertyCondition(AutomationElement.IsOffscreenProperty, false),
            new OrCondition(new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.ListItem),
                new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.DataItem)));
        private static readonly Condition CloudStatusColumn =
            new PropertyCondition(AutomationElement.AutomationIdProperty, "System.StorageProviderUIStatus");
        private static readonly Condition ModifiedColumn =
            new PropertyCondition(AutomationElement.AutomationIdProperty, "System.DateModified");
        [ThreadStatic] private static PickerControls currentPicker;
        internal static void ResetCache() { currentPicker = null; }

        private sealed class PickerControls
        {
            internal readonly IntPtr Dialog, View;
            internal readonly uint ProcessId;
            internal readonly AutomationElement Address, Search, ShellView;
            internal AutomationElement Navigation;
            internal int[] CaptionRuntimeId;
            internal PickerCaptionSource CaptionSource;
            internal string LastCaption, CaptionLocation;
            internal int CaptionTick;

            internal PickerControls(PreviewTarget target, uint processId, AutomationElement address, AutomationElement search)
            {
                Dialog = target.Foreground;
                View = target.ShellView;
                ProcessId = processId;
                Address = address;
                Search = search;
                ShellView = View == IntPtr.Zero ? null : AutomationElement.FromHandle(View);
            }
        }

        // Call from the picker STA while the user is applying pressure.
        internal static string WarmLocation(PreviewTarget target)
        {
            try
            {
                SelectionIssue ignored;
                bool fresh;
                PickerControls controls = GetControls(target, out fresh, allowWideSearch: false);
                return ReadLocation(controls, fresh, out ignored);
            }
            catch (ElementNotAvailableException) { currentPicker = null; }
            catch (InvalidOperationException) { currentPicker = null; }
            catch (COMException) { currentPicker = null; }
            return null;
        }

        // Runs on PreviewPreparation's picker STA after the second pressure stage.
        internal static string Read(PreviewTarget target, AutomationElement hit, string nameColumn, out SelectionIssue issue)
        {
            issue = SelectionIssue.ViewPending;
            if (hit == null) return null;
            try
            {
                string rowName = hit.Cached.Name;
                bool fresh;
                PickerControls controls = GetControls(target, out fresh);
                string location = ReadLocation(controls, fresh, out issue);
                if (location == null) return null;
                if (target.PickerPreparedLocation != null &&
                    !String.Equals(target.PickerPreparedLocation, location, StringComparison.Ordinal))
                { issue = SelectionIssue.ItemChanged; return null; }
                if (!IsSameRow(target, controls, hit, rowName, true)) { issue = SelectionIssue.ItemChanged; return null; }

                bool search = PickerSearchSelection.IsSearchLocation(location);
                if (nameColumn == null && (search || String.IsNullOrEmpty(rowName)))
                    nameColumn = ShellSelection.NameColumn(hit);
                string resultDirectory = search ? PickerSearchSelection.ResultDirectory(hit) : null;
                string resultPath = search ? PickerSearchSelection.ResultPath(hit, resultDirectory) : null;
                var metadata = search && resultDirectory == null && resultPath == null ? PickerRowMetadata.Read(hit) : null;
                ShellPreviewItem item = search ? PickerSearchSelection.FindItem(location, resultDirectory, rowName, nameColumn, out issue, resultPath, metadata) :
                    FindUniqueItem(location, rowName, nameColumn, out issue);
                if (!search && nameColumn == null && (issue == SelectionIssue.Missing ||
                    (item != null && !String.Equals(rowName, item.DisplayName, StringComparison.OrdinalIgnoreCase))))
                {
                    nameColumn = ShellSelection.NameColumn(hit);
                    if (!String.IsNullOrEmpty(nameColumn) && !String.Equals(rowName, nameColumn, StringComparison.Ordinal))
                        item = FindUniqueItem(location, rowName, nameColumn, out issue);
                }
                if (item == null) return null;
                // Navigation, a changed search, or a sort can occur while Shell resolves the path.
                SelectionIssue locationIssue;
                if (!String.Equals(location, ReadLocation(controls, false, out locationIssue), StringComparison.Ordinal) ||
                    !IsSameRow(target, controls, hit, rowName, false) ||
                    (search && !String.Equals(resultDirectory, PickerSearchSelection.ResultDirectory(hit), StringComparison.OrdinalIgnoreCase)) ||
                    (search && !String.Equals(resultPath, PickerSearchSelection.ResultPath(hit, resultDirectory), StringComparison.OrdinalIgnoreCase)) ||
                    (metadata != null && !metadata.StillMatches(hit)) ||
                    (!String.IsNullOrEmpty(nameColumn) && !String.Equals(nameColumn, rowName, StringComparison.Ordinal) &&
                     !String.Equals(nameColumn, ShellSelection.NameColumn(hit), StringComparison.Ordinal)))
                { issue = SelectionIssue.ItemChanged; return null; }

                target.ResolvedItem = item;
                target.SelectedDisplayName = item.DisplayName;
                return item.FilePath;
            }
            catch (ElementNotAvailableException) { currentPicker = null; issue = SelectionIssue.ViewPending; return null; }
            catch (InvalidOperationException) { currentPicker = null; issue = SelectionIssue.ViewPending; return null; }
            catch (COMException) { currentPicker = null; issue = SelectionIssue.ViewPending; return null; }
        }

        private static bool IsSameRow(PreviewTarget target, PickerControls controls, AutomationElement hit, string name, bool checkParent)
        {
            if (!Native.OwnedBy(target.Foreground, (int)controls.ProcessId) || !Native.OwnedBy(target.ShellView, (int)controls.ProcessId) ||
                !Native.IsWindowVisible(target.Foreground) || !Native.IsWindowVisible(target.ShellView) ||
                Native.GetAncestor(target.ShellView, 2) != target.Foreground) return false;
            var row = hit.Cached;
            if (!checkParent)
            {
                var request = new CacheRequest();
                request.Add(AutomationElement.NameProperty);
                request.Add(AutomationElement.IsOffscreenProperty);
                request.Add(AutomationElement.ControlTypeProperty);
                request.Add(AutomationElement.BoundingRectangleProperty);
                request.Add(AutomationElement.ProcessIdProperty);
                row = hit.GetUpdatedCache(request).Cached;
            }
            if (!String.Equals(row.Name, name, StringComparison.Ordinal) ||
                (row.ControlType != ControlType.ListItem && row.ControlType != ControlType.DataItem) ||
                (!target.KeyboardSelection && (row.IsOffscreen || !row.BoundingRectangle.Contains(target.Point.X, target.Point.Y))) ||
                controls.ProcessId != (uint)row.ProcessId) return false;

            if (!checkParent) return true;
            if (controls.ShellView == null) return false;
            var parent = TreeWalker.RawViewWalker.GetParent(hit);
            for (int depth = 0; parent != null && depth < 18; depth++, parent = TreeWalker.RawViewWalker.GetParent(parent))
                if (Automation.Compare(parent, controls.ShellView)) return true;
            return false;
        }

        private static PickerControls GetControls(PreviewTarget target, out bool fresh, bool allowWideSearch = true)
        {
            fresh = false;
            uint processId;
            if (Native.GetWindowThreadProcessId(target.Foreground, out processId) == 0 ||
                Native.ClassName(target.Foreground) != Preview.CommonDialogClass ||
                !Native.OwnedBy(target.ShellView, (int)processId) ||
                Native.GetAncestor(target.ShellView, 2) != target.Foreground) return null;
            var old = currentPicker;
            if (old != null && old.Dialog == target.Foreground && old.View == target.ShellView && old.ProcessId == processId)
                return old;
            AutomationElement address = null, search = null;
            IntPtr bands = FindPickerBands(target.Foreground);
            if (bands != IntPtr.Zero)
                LocateControls(bands, processId, out address, out search);
            if (allowWideSearch && (address == null || search == null))
                LocateControls(target.Foreground, processId, out address, out search);
            if (address == null) return null;
            var picker = new PickerControls(target, processId, address, search);
            // A partial initial tree may gain the search box after the address appears.
            if (search != null) currentPicker = picker;
            fresh = true;
            return picker;
        }

        private static IntPtr FindPickerBands(IntPtr dialog)
        {
            // Standard dialogs keep the address and search controls in a rebar outside
            // the results view. Avoid walking the file rows to find those controls.
            IntPtr match = IntPtr.Zero;
            EnumChildWindows(dialog, delegate(IntPtr child, IntPtr state) {
                if (!Native.IsWindowVisible(child) || Native.ClassName(child) != "Breadcrumb Parent") return true;
                for (IntPtr ancestor = Native.GetAncestor(child, 1); ancestor != IntPtr.Zero && ancestor != dialog;
                    ancestor = Native.GetAncestor(ancestor, 1))
                {
                    if (Native.ClassName(ancestor) != "ReBarWindow32") continue;
                    if (match != IntPtr.Zero && match != ancestor)
                    {
                        match = IntPtr.Zero;
                        return false;
                    }
                    match = ancestor;
                    break;
                }
                return true;
            }, IntPtr.Zero);
            return match;
        }

        private static void LocateControls(IntPtr scope, uint processId, out AutomationElement address, out AutomationElement search)
        {
            address = search = null;
            var root = AutomationElement.FromHandle(scope);
            if (root == null) return;
            var request = new CacheRequest();
            request.Add(AutomationElement.ControlTypeProperty);
            request.Add(AutomationElement.IsOffscreenProperty);
            request.Add(AutomationElement.ProcessIdProperty);
            request.Add(AutomationElement.NameProperty);
            request.Add(ValuePattern.ValueProperty);
            var controls = BoundedAutomation.Matches(root, DirectoryControls, request, 64);
            if (controls == null) return;
            foreach (AutomationElement control in controls)
            {
                var info = control.Cached;
                if (info.IsOffscreen || processId != (uint)info.ProcessId) continue;
                if (info.ControlType == ControlType.Edit)
                {
                    if (search != null) { address = search = null; return; }
                    search = control;
                    continue;
                }
                if (address != null) { address = search = null; return; }
                address = control;
            }
        }

        private static string ReadLocation(PickerControls controls, bool fresh, out SelectionIssue issue)
        {
            issue = SelectionIssue.ViewPending;
            if (controls == null) return null;
            var address = controls.Address.Cached;
            if (!fresh)
            {
                var addressProperties = new CacheRequest();
                addressProperties.Add(AutomationElement.NameProperty);
                addressProperties.Add(AutomationElement.IsOffscreenProperty);
                address = controls.Address.GetUpdatedCache(addressProperties).Cached;
            }
            if (address.IsOffscreen || String.IsNullOrWhiteSpace(address.Name))
            {
                currentPicker = null;
                return null;
            }
            string identity = AddressIdentity(address.Name);
            if (PickerSearchSelection.IsSearchLocation(identity))
            {
                issue = SelectionIssue.None;
                return identity;
            }
            if (controls.Search != null)
            {
                object search = fresh ? controls.Search.GetCachedPropertyValue(ValuePattern.ValueProperty, true) :
                    controls.Search.GetCurrentPropertyValue(ValuePattern.ValueProperty, true);
                // Wait for the search address before interpreting a row as a folder child.
                if (!String.IsNullOrWhiteSpace(search as string)) return null;
            }
            string path = CanonicalPath(identity);
            if (path == null)
            {
                if (String.IsNullOrWhiteSpace(identity)) return null;
                path = PickerShellLocation.ResolveParsingName(identity);
                if (path == null) path = ResolveFolderCaption(controls, identity);
                if (path == null) { issue = SelectionIssue.PickerLocationUnresolved; return null; }
            }
            issue = SelectionIssue.None;
            return path;
        }

        private static AutomationElement NavigationSelection(PickerControls controls)
        {
            if (controls.Navigation == null)
            {
                IntPtr treeHandle = Native.SingleVisibleChild(controls.Dialog, "SysTreeView32", null);
                if (treeHandle != IntPtr.Zero) controls.Navigation = AutomationElement.FromHandle(treeHandle);
                if (controls.Navigation == null)
                {
                    var dialog = AutomationElement.FromHandle(controls.Dialog);
                    if (dialog != null) controls.Navigation = dialog.FindFirst(TreeScope.Descendants, PickerNavigationTree);
                }
            }
            return controls.Navigation == null ? null : SelectedNavigationItem(controls.Navigation);
        }

        private static string ResolveFolderCaption(PickerControls controls, string caption)
        {
            // Restoring a picker can leave the navigation tree on Home or an
            // unrelated sync root. Only the current address band identifies the view.
            PickerCaptionSource source = PickerCaptionSource.Navigation;
            var evidence = NavigationSelection(controls);
            if (evidence == null || !MatchesNavigationCaption(evidence, controls.ProcessId, caption))
            {
                evidence = RestoredFolderBreadcrumb(controls, caption, out source);
                if (evidence == null) return null;
            }
            int[] runtimeId = evidence.GetRuntimeId();
            // Recheck the live evidence before and after resolving the hit row.
            // Cache only the Shell lookup, scoped to this dialog, view and source.
            if (controls.CaptionLocation != null && controls.CaptionSource == source &&
                String.Equals(caption, controls.LastCaption, StringComparison.Ordinal) &&
                unchecked((uint)(Environment.TickCount - controls.CaptionTick)) < CaptionCacheMs &&
                runtimeId != null && Automation.Compare(runtimeId, controls.CaptionRuntimeId)) return controls.CaptionLocation;

            string location = PickerShellLocation.ResolveCaption(caption, source);
            if (location == null && source != PickerCaptionSource.DesktopRoot &&
                controls.Search != null && caption.IndexOf(" - ", StringComparison.Ordinal) > 0)
            {
                var observations = ReadCloudRows(controls.ShellView);
                if (observations != null && observations.Count >= 2)
                    location = PickerShellLocation.ResolveOneDriveFromRows(caption, observations);
            }
            if (location != null && runtimeId != null && runtimeId.Length != 0)
            {
                controls.LastCaption = caption;
                controls.CaptionLocation = location;
                controls.CaptionSource = source;
                controls.CaptionRuntimeId = runtimeId;
                controls.CaptionTick = Environment.TickCount;
            }
            return location;
        }

        private static AutomationElement RestoredFolderBreadcrumb(PickerControls controls, string caption,
            out PickerCaptionSource source)
        {
            source = PickerCaptionSource.FolderBreadcrumb;
            if (controls.Search == null || !SearchScopeMatches(controls.Search.Current.HelpText, caption)) return null;

            var request = new CacheRequest();
            request.Add(AutomationElement.NameProperty);
            request.Add(AutomationElement.AutomationIdProperty);
            request.Add(AutomationElement.IsOffscreenProperty);
            request.Add(AutomationElement.ProcessIdProperty);
            AutomationElementCollection crumbs;
            using (request.Activate()) crumbs = controls.Address.FindAll(TreeScope.Children, Condition.TrueCondition);

            // The first toolbar button is the location menu. The Shell Desktop
            // itself has only that menu. A physical known folder has one more
            // button. A nested or collapsed path must not match by its leaf alone.
            if (crumbs.Count != 1 && crumbs.Count != 2) return null;
            var root = crumbs[0].Cached;
            if (root.AutomationId != "Item 1280" || root.IsOffscreen || (uint)root.ProcessId != controls.ProcessId) return null;
            if (crumbs.Count == 1)
            {
                source = PickerCaptionSource.DesktopRoot;
                return crumbs[0];
            }
            var leaf = crumbs[1].Cached;
            if (leaf.AutomationId != "Item 1281" || leaf.IsOffscreen || (uint)leaf.ProcessId != controls.ProcessId ||
                !MatchesNavigationCaption(caption, leaf.Name)) return null;
            return crumbs[1];
        }

        internal static bool SearchScopeMatches(string hint, string caption)
        {
            if (string.IsNullOrWhiteSpace(hint) || string.IsNullOrWhiteSpace(caption)) return false;
            int start = hint.LastIndexOf(caption, StringComparison.OrdinalIgnoreCase);
            if (start < 0) return false;
            int end = start + caption.Length;
            return (start == 0 || !char.IsLetterOrDigit(hint[start - 1])) &&
                (end == hint.Length || !char.IsLetterOrDigit(hint[end]));
        }

        private static AutomationElement SelectedNavigationItem(AutomationElement tree)
        {
            object pattern;
            if (tree.TryGetCurrentPattern(SelectionPattern.Pattern, out pattern))
            {
                var selected = ((SelectionPattern)pattern).Current.GetSelection();
                if (selected.Length != 0)
                    return selected.Length == 1 ? selected[0] : null;
            }
            var rows = BoundedAutomation.Matches(tree, SelectedNavigationItems, new CacheRequest(), 2);
            return rows!=null && rows.Count == 1 ? rows[0] : null;
        }

        private static bool MatchesNavigationCaption(AutomationElement selected, uint processId, string caption)
        {
            var info = selected.Current;
            if (info.ControlType != ControlType.TreeItem || (uint)info.ProcessId != processId) return false;
            if (MatchesNavigationCaption(caption, info.Name)) return true;
            string value = selected.GetCurrentPropertyValue(ValuePattern.ValueProperty, true) as string;
            return MatchesNavigationCaption(caption, value);
        }

        private static bool MatchesNavigationCaption(string caption, string name)
        {
            return name != null && String.Equals(name.Trim(AddressSpacing), caption, StringComparison.OrdinalIgnoreCase);
        }

        private static IList<PickerCloudEntry> ReadCloudRows(AutomationElement view)
        {
            if (view == null) return null;
            var header = view.FindFirst(TreeScope.Descendants,
                new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Header));
            if (header == null || header.FindFirst(TreeScope.Descendants, CloudStatusColumn) == null ||
                header.FindFirst(TreeScope.Descendants, ModifiedColumn) == null) return null;

            var request = new CacheRequest();
            request.Add(AutomationElement.NameProperty);
            var rows = BoundedAutomation.Matches(view, VisibleCloudRows, request, 512);
            if (rows == null) return null;
            var observations = new List<PickerCloudEntry>();
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var modifiedRequest = new CacheRequest();
            modifiedRequest.Add(ValuePattern.ValueProperty);
            foreach (AutomationElement row in rows)
            {
                string name = row.Cached.Name;
                if (String.IsNullOrWhiteSpace(name) || names.Contains(name)) continue;
                AutomationElement cell;
                using (modifiedRequest.Activate()) cell = row.FindFirst(TreeScope.Descendants, ModifiedColumn);
                if (cell == null) continue;
                string displayed = cell.GetCachedPropertyValue(ValuePattern.ValueProperty, true) as string;
                DateTime modified;
                if (!TryParseCloudDate(displayed, out modified)) continue;
                names.Add(name);
                observations.Add(new PickerCloudEntry(name, modified));
                if (observations.Count == 4) break;
            }
            return observations;
        }

        internal static bool TryParseCloudDate(string displayed, out DateTime modified)
        {
            modified = default(DateTime);
            if (String.IsNullOrWhiteSpace(displayed)) return false;
            // Windows may insert direction markers in the displayed date.
            var clean = new StringBuilder(displayed.Length);
            foreach (char c in displayed)
                if (Char.GetUnicodeCategory(c) != UnicodeCategory.Format) clean.Append(c);
            return DateTime.TryParse(clean.ToString(), CultureInfo.CurrentCulture,
                DateTimeStyles.AllowWhiteSpaces | DateTimeStyles.NoCurrentDateDefault, out modified) && modified.Year >= 1601;
        }

        internal static string ParseAddress(string accessibleName)
        {
            return CanonicalPath(AddressIdentity(accessibleName));
        }

        private static string AddressIdentity(string accessibleName)
        {
            if (String.IsNullOrEmpty(accessibleName)) return null;
            string path = accessibleName.TrimStart(AddressSpacing);
            if (!HasAbsoluteRoot(path) && !path.StartsWith("shell:", StringComparison.OrdinalIgnoreCase) &&
                !path.StartsWith("::{", StringComparison.Ordinal) && !PickerSearchSelection.IsSearchLocation(path))
            {
                // The system address toolbar prefixes the path with a localized label.
                int colon = path.IndexOfAny(AddressSeparators);
                if (colon <= 0 || path.Substring(0, colon).IndexOfAny(new[] { '\\', '/' }) >= 0) return null;
                path = path.Substring(colon + 1).TrimStart(AddressSpacing);
            }
            return path;
        }

        private static bool HasAbsoluteRoot(string path)
        {
            if (path.Length < 3) return false;
            char drive = Char.ToUpperInvariant(path[0]);
            if (drive >= 'A' && drive <= 'Z' && path[1] == ':' && path[2] == '\\') return true;
            if (!path.StartsWith("\\\\", StringComparison.Ordinal)) return false;
            int serverEnd = path.IndexOf('\\', 2);
            return serverEnd > 2 && serverEnd + 1 < path.Length && path[serverEnd + 1] != '\\' &&
                path[2] != '.' && path[2] != '?';
        }

        internal static string CanonicalPath(string path)
        {
            if (String.IsNullOrEmpty(path) || !HasAbsoluteRoot(path) || path.IndexOfAny(Path.GetInvalidPathChars()) >= 0 ||
                path.IndexOfAny(new[] { '/', '*', '?' }) >= 0 || path.IndexOf(':', path[1] == ':' ? 2 : 0) >= 0)
                return null;
            try
            {
                string fullPath = Path.GetFullPath(path);
                string trimmed = fullPath.TrimEnd('\\');
                if (!String.Equals(path.TrimEnd('\\'), trimmed, StringComparison.OrdinalIgnoreCase)) return null;
                return trimmed.Length < Path.GetPathRoot(fullPath).Length ? Path.GetPathRoot(fullPath) : trimmed;
            }
            catch (ArgumentException) { return null; }
            catch (NotSupportedException) { return null; }
            catch (PathTooLongException) { return null; }
        }

        internal static ShellPreviewItem FindUniqueItem(string directory, string rowName, string nameColumn,
            out SelectionIssue issue, Stopwatch searchElapsed = null, List<string> children = null, int childLimit = 0,
            PickerRowMetadata metadata = null)
        {
            if (!PreviewNetwork.IsReading && PreviewNetwork.IsRemote(directory))
                return ReadNetworkItem(token => {
                    token.ThrowIfCancellationRequested();
                    SelectionIssue result;
                    var item = FindInDirectory(directory, rowName, nameColumn, out result, searchElapsed, children, childLimit, metadata);
                    return Tuple.Create(item, result);
                }, out issue);
            return FindInDirectory(directory, rowName, nameColumn, out issue, searchElapsed, children, childLimit, metadata);
        }

        internal static ShellPreviewItem ReadNetworkItem(Func<System.Threading.CancellationToken, Tuple<ShellPreviewItem, SelectionIssue>> read, out SelectionIssue issue)
        {
            try
            {
                var result = PreviewNetwork.ReadAsync(NetworkLookups, read, PreviewPreparation.ActiveToken,
                    PreviewNetwork.LookupWaitMs, sta: true, totalMs: PreviewNetwork.LookupWaitMs).GetAwaiter().GetResult();
                issue = result.Item2;
                return result.Item1;
            }
            catch (Exception ex)
            {
                issue = NetworkSelectionIssue(PreviewNetwork.Issue(ex));
                return null;
            }
        }

        internal static SelectionIssue NetworkSelectionIssue(LocalPreviewIssue issue)
        {
            switch (issue)
            {
                case LocalPreviewIssue.NetworkUnavailable: return SelectionIssue.NetworkUnavailable;
                case LocalPreviewIssue.NetworkTimeout: return SelectionIssue.NetworkTimeout;
                case LocalPreviewIssue.NetworkBusy: return SelectionIssue.NetworkBusy;
                default: return SelectionIssue.NetworkUnreadable;
            }
        }

        internal static ShellPreviewItem FindExactItem(string path, string rowName, string nameColumn, out SelectionIssue issue)
        {
            issue = SelectionIssue.PickerSearchUnresolved;
            path = CanonicalPath(path);
            if (path == null) return null;
            IShellItem child = null;
            try
            {
                Guid itemId = typeof(IShellItem).GUID;
                if (SHCreateItemFromParsingName(path, IntPtr.Zero, ref itemId, out child) < 0 || child == null)
                {
                    if (PreviewNetwork.IsReading)
                        issue = NetworkSelectionIssue(PreviewFileAvailability.Read(path, remote: true).Issue);
                    return null;
                }
                string display = ReadName(child, NormalDisplayName);
                string physical = CanonicalPath(ReadName(child, FileSystemPath));
                if (physical == null || !PathsMatch(path, physical) ||
                    (!MatchesEitherName(display, rowName, nameColumn) && !MatchesEitherName(Path.GetFileName(physical), rowName, nameColumn)))
                    return null;
                return Materialize(display, physical, out issue);
            }
            finally { Release(child); }
        }

        private static ShellPreviewItem FindInDirectory(string directory, string rowName, string nameColumn,
            out SelectionIssue issue, Stopwatch searchElapsed, List<string> children, int childLimit, PickerRowMetadata metadata)
        {
            if (String.Equals(directory, PickerShellLocation.DesktopNamespace, StringComparison.Ordinal))
                return PickerShellLocation.FindNamespaceItem(directory, rowName, nameColumn, out issue);
            issue = SelectionIssue.NotFileSystem;
            directory = CanonicalPath(directory);
            if (directory == null || (String.IsNullOrEmpty(rowName) && String.IsNullOrEmpty(nameColumn))) return null;
            ShellPreviewItem item;
            if (TryFindInFileSystem(directory, rowName, nameColumn, out item, out issue, searchElapsed, children, childLimit, metadata))
                return item;

            item = FindInCustomizedFolder(directory, rowName, nameColumn, out issue, searchElapsed, metadata);
            if (children == null || (item == null && issue != SelectionIssue.Missing)) return item;

            // Shell's customized view can hide physical subdirectories. Use the
            // filesystem list when the fast pass did not finish its enumeration.
            children.Clear();
            var elapsed = searchElapsed ?? Stopwatch.StartNew();
            foreach (string child in Directory.EnumerateDirectories(directory))
            {
                PreviewNetwork.CheckSelectionCancellation();
                if (children.Count >= childLimit || elapsed.ElapsedMilliseconds >= EnumerationBudgetMs)
                {
                    issue = SelectionIssue.PickerSearchBudgetExceeded;
                    return null;
                }
                children.Add(child);
            }
            return item;
        }

        private static bool TryFindInFileSystem(string directory, string rowName, string nameColumn,
            out ShellPreviewItem item, out SelectionIssue issue, Stopwatch searchElapsed, List<string> children, int childLimit,
            PickerRowMetadata metadata)
        {
            item = null;
            issue = SelectionIssue.ViewPending;
            string foundPath = null, foundName = null;
            var elapsed = searchElapsed ?? Stopwatch.StartNew();
            try
            {
                string settings = Path.Combine(directory, "desktop.ini");
                bool hasSettings;
                int settingsError;
                if (!PreviewFileAvailability.CanInspectFolderSettings(settings, out hasSettings, out settingsError))
                {
                    issue = PreviewNetwork.IsReading && settingsError != 0
                        ? NetworkSelectionIssue(PreviewNetwork.Issue(settingsError))
                        : SelectionIssue.PickerLocationUnresolved;
                    return true;
                }
                if (hasSettings && HasCustomizedItemNames(settings)) return false;
                // DirectoryInfo uses the attributes returned by the file enumeration.
                // Ask Shell to resolve names only for entries that could match the UIA caption.
                foreach (FileSystemInfo entry in new DirectoryInfo(directory).EnumerateFileSystemInfos())
                {
                    PreviewNetwork.CheckSelectionCancellation();
                    if (elapsed.ElapsedMilliseconds >= EnumerationBudgetMs)
                    {
                        if (PreviewNetwork.IsReading) issue = SelectionIssue.NetworkTimeout;
                        return true;
                    }
                    if (children != null && entry is DirectoryInfo)
                    {
                        if (children.Count >= childLimit)
                        {
                            issue = SelectionIssue.PickerSearchBudgetExceeded;
                            return true;
                        }
                        children.Add(entry.FullName);
                    }
                    bool literalMatch = MatchesEitherName(entry.Name, rowName, nameColumn);
                    if (!literalMatch && !MatchesEitherName(Path.GetFileNameWithoutExtension(entry.Name), rowName, nameColumn) &&
                        !CanHaveLocalizedDisplayName(entry)) continue;
                    IShellItem child = null;
                    try
                    {
                        Guid itemId = typeof(IShellItem).GUID;
                        if (SHCreateItemFromParsingName(entry.FullName, IntPtr.Zero, ref itemId, out child) < 0 || child == null)
                            return false;
                        string display = ReadName(child, NormalDisplayName);
                        if (display == null) return false;
                        if (!literalMatch && !MatchesEitherName(display, rowName, nameColumn)) continue;
                        string path = CanonicalPath(ReadName(child, FileSystemPath));
                        if (path == null || !PathsMatch(directory, Path.GetDirectoryName(path)) ||
                            !String.Equals(entry.Name, Path.GetFileName(path), StringComparison.Ordinal)) return false;
                        bool? agrees = metadata == null ? true : metadata.Matches(path);
                        if (!agrees.HasValue) { issue = SelectionIssue.AmbiguousPickerItem; return true; }
                        if (!agrees.Value) continue;
                        if (foundPath != null && !String.Equals(foundPath, path, StringComparison.Ordinal))
                        { issue = SelectionIssue.AmbiguousPickerItem; return true; }
                        foundName = display;
                        foundPath = path;
                    }
                    finally { Release(child); }
                }
                item = Materialize(foundName, foundPath, out issue);
                return true;
            }
            catch (UnauthorizedAccessException)
            { issue = PreviewNetwork.IsReading ? SelectionIssue.NetworkUnreadable : SelectionIssue.NotFileSystem; return true; }
            catch (IOException ex)
            { if (PreviewNetwork.IsReading) issue = NetworkSelectionIssue(PreviewNetwork.Issue(ex)); return true; }
        }

        private static bool HasCustomizedItemNames(string settingsPath)
        {
            // A parent's LocalizedFileNames can give any child an unrelated caption.
            // LocalizedResourceName in that same file applies only to the parent itself.
            var buffer = new StringBuilder(8);
            return GetPrivateProfileSection("LocalizedFileNames", buffer, buffer.Capacity, settingsPath) != 0 ||
                GetPrivateProfileString(".ShellClassInfo", "CLSID", "", buffer, buffer.Capacity, settingsPath) != 0 ||
                GetPrivateProfileString(".ShellClassInfo", "CLSID2", "", buffer, buffer.Capacity, settingsPath) != 0;
        }

        private static bool CanHaveLocalizedDisplayName(FileSystemInfo entry)
        {
            FileAttributes attributes = entry.Attributes;
            if ((attributes & FileAttributes.System) != 0 || (attributes & FileAttributes.ReparsePoint) != 0 ||
                ((attributes & FileAttributes.Directory) != 0 && (attributes & FileAttributes.ReadOnly) != 0)) return true;
            string extension = entry.Extension;
            return String.Equals(extension, ".library-ms", StringComparison.OrdinalIgnoreCase) ||
                String.Equals(extension, ".search-ms", StringComparison.OrdinalIgnoreCase) ||
                String.Equals(extension, ".searchconnector-ms", StringComparison.OrdinalIgnoreCase);
        }

        private static ShellPreviewItem FindInCustomizedFolder(string directory, string rowName, string nameColumn,
            out SelectionIssue issue, Stopwatch searchElapsed, PickerRowMetadata metadata)
        {
            issue = SelectionIssue.ViewPending;
            // Revert to the Shell namespace when any child can have an arbitrary custom name.
            IShellItem folder = null;
            IEnumShellItems children = null;
            string foundPath = null, foundName = null;
            var elapsed = searchElapsed ?? Stopwatch.StartNew();
            try
            {
                if (!Directory.Exists(directory)) return null;
                Guid itemId = typeof(IShellItem).GUID;
                if (SHCreateItemFromParsingName(directory, IntPtr.Zero, ref itemId, out folder) < 0 || folder == null ||
                    !PathsMatch(directory, ReadName(folder, FileSystemPath))) return null;
                Guid handler = EnumItemsHandler, enumeratorId = typeof(IEnumShellItems).GUID;
                if (folder.BindToHandler(IntPtr.Zero, ref handler, ref enumeratorId, out children) < 0 || children == null)
                    return null;

                while (elapsed.ElapsedMilliseconds < EnumerationBudgetMs)
                {
                    PreviewNetwork.CheckSelectionCancellation();
                    IShellItem child = null;
                    try
                    {
                        uint count;
                        int result = children.Next(1, out child, out count);
                        if (result == 1 && count == 0) break;
                        if (result != 0 || count != 1 || child == null) return null;
                        string display = ReadName(child, NormalDisplayName);
                        if (display == null) return null;
                        string path = ReadName(child, FileSystemPath);
                        if (!MatchesEitherName(display, rowName, nameColumn) &&
                            (String.IsNullOrEmpty(path) || !MatchesEitherName(Path.GetFileName(path), rowName, nameColumn)))
                            continue;

                        path = CanonicalPath(path);
                        if (path == null || !PathsMatch(directory, Path.GetDirectoryName(path))) return null;
                        bool? agrees = metadata == null ? true : metadata.Matches(path);
                        if (!agrees.HasValue) { issue = SelectionIssue.AmbiguousPickerItem; return null; }
                        if (!agrees.Value) continue;
                        if (foundPath != null && !String.Equals(foundPath, path, StringComparison.Ordinal))
                        { issue = SelectionIssue.AmbiguousPickerItem; return null; }
                        foundName = display;
                        foundPath = path;
                    }
                    finally { Release(child); }
                }
                if (elapsed.ElapsedMilliseconds >= EnumerationBudgetMs) return null;
                return Materialize(foundName, foundPath, out issue);
            }
            finally
            {
                Release(children);
                Release(folder);
            }
        }

        private static ShellPreviewItem Materialize(string name, string path, out SelectionIssue issue)
        {
            issue = SelectionIssue.Missing;
            if (path == null) return null;
            var item = ShellPreviewItem.FromNames(name, path, path);
            if (item == null || item.NativeOnly)
            {
                if (PreviewNetwork.IsReading)
                    issue = NetworkSelectionIssue(PreviewFileAvailability.Read(path, remote: true).Issue);
                return null;
            }
            issue = SelectionIssue.None;
            return item;
        }

        private static bool MatchesEitherName(string candidate, string rowName, string columnName)
        {
            return !String.IsNullOrEmpty(candidate) && (String.Equals(candidate, rowName, StringComparison.OrdinalIgnoreCase) ||
                String.Equals(candidate, columnName, StringComparison.OrdinalIgnoreCase));
        }

        private static bool PathsMatch(string expected, string actual)
        {
            string path = CanonicalPath(actual);
            return String.Equals(expected, path, StringComparison.OrdinalIgnoreCase) ||
                (PreviewNetwork.IsReading && path != null && String.Equals(PreviewNetwork.UniversalPath(expected),
                    PreviewNetwork.UniversalPath(path), StringComparison.OrdinalIgnoreCase));
        }

        private static string ReadName(IShellItem item, uint kind)
        {
            IntPtr name = IntPtr.Zero;
            try { return item.GetDisplayName(kind, out name) == 0 && name != IntPtr.Zero ? Marshal.PtrToStringUni(name) : null; }
            finally { if (name != IntPtr.Zero) Marshal.FreeCoTaskMem(name); }
        }

        private static void Release(object value)
        {
            if (value != null) Marshal.ReleaseComObject(value);
        }

        [ComImport, Guid("43826D1E-E718-42EE-BC55-A1E261C37BFE"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IShellItem
        {
            [PreserveSig] int BindToHandler(IntPtr context, ref Guid handler, ref Guid iid,
                [MarshalAs(UnmanagedType.Interface)] out IEnumShellItems enumerator);
            void GetParent();
            [PreserveSig] int GetDisplayName(uint type, out IntPtr name);
        }

        [ComImport, Guid("70629033-E363-4A28-A567-0DB78006E6D7"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IEnumShellItems
        {
            [PreserveSig] int Next(uint requested, [MarshalAs(UnmanagedType.Interface)] out IShellItem item, out uint read);
        }

        [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
        private static extern int SHCreateItemFromParsingName(string path, IntPtr bindContext, ref Guid itemId,
            [MarshalAs(UnmanagedType.Interface)] out IShellItem item);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
        private static extern uint GetPrivateProfileSection(string section, StringBuilder buffer, int capacity, string path);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
        private static extern uint GetPrivateProfileString(string section, string key, string fallback,
            StringBuilder buffer, int capacity, string path);
        private delegate bool ChildWindowVisitor(IntPtr window, IntPtr context);
        [DllImport("user32.dll")]
        private static extern bool EnumChildWindows(IntPtr parent, ChildWindowVisitor visitor, IntPtr context);
    }
}
