using System;
using System.Drawing;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows.Automation;
using System.Windows.Forms;

namespace TrackpadForceClick
{
    internal static class ShellSelection
    {
        internal static bool SameSource(PreviewTarget target)
        {
            if (target.HoverPosition != null)
            {
                Point? point = target.HoverPosition();
                if (!point.HasValue || !Preview.HoverSurfaceContains(target, point.Value)) return false;
                if (!target.HoverBounds.IsEmpty) return target.HoverBounds.Contains(point.Value.X, point.Value.Y);
                return Math.Abs(point.Value.X - target.Point.X) <= SystemInformation.DragSize.Width &&
                    Math.Abs(point.Value.Y - target.Point.Y) <= SystemInformation.DragSize.Height;
            }
            Point physicalPoint;
            bool covered = target.CoveringRetainedWindow != IntPtr.Zero;
            PreviewTarget current = covered
                ? (Native.GetPhysicalCursorPos(out physicalPoint)
                    ? Preview.CaptureBehindRetainedPreview(physicalPoint, target.CoveringRetainedWindow, target.ForegroundAtDown) : null)
                : target.Search != SearchSource.None ? SearchResultSelection.Capture(target.Foreground, target.ForegroundAtDown) :
                  target.DesktopFromPointer ? Preview.CaptureDesktopAtPoint(target.ForegroundAtDown) :
                    target.CommonPicker ? Preview.CapturePickerAtPoint(target.Foreground, target.ForegroundAtDown) :
                    target.ExplorerFromPointer ? Preview.CaptureExplorerAtPoint(target.Foreground,target.ForegroundAtDown) : Preview.Capture();
            if (target.Search != SearchSource.None && (current == null || current.Search != target.Search || current.SearchPid != target.SearchPid ||
                current.ShellView != target.ShellView || (!target.SearchBounds.IsEmpty && !target.SearchBounds.Contains(current.Point.X, current.Point.Y))))
                return false;
            if (target.CommonPicker && (current == null || !current.CommonPicker || current.ShellView != target.ShellView ||
                (!target.PickerRowBounds.IsEmpty && !target.PickerRowBounds.Contains(current.Point.X, current.Point.Y))))
                return false;
            bool same = current != null && current.Foreground == target.Foreground &&
                (current.Hit == target.Hit || (target.ShellView != IntPtr.Zero && Native.IsWindowVisible(target.ShellView) &&
                    (current.Hit == target.ShellView || Native.IsChild(target.ShellView,current.Hit)))) &&
                Math.Abs(current.Point.X-target.Point.X) <= SystemInformation.DragSize.Width &&
                Math.Abs(current.Point.Y-target.Point.Y) <= SystemInformation.DragSize.Height;
            if (same) target.Hit = current.Hit;
            return same;
        }

        [ThreadStatic] private static object shellWindows;
        [ThreadStatic] private static object lastBrowser;

        // A stale shell proxy may return a failed HRESULT without throwing.
        // Dispose it on its owning STA before retrying the same live click.
        internal static void ResetCache()
        {
            var view = lastBrowser; var shell = shellWindows;
            lastBrowser = shellWindows = null;
            try { Release(view); } catch (InvalidComObjectException) { }
            try { Release(shell); } catch (InvalidComObjectException) { }
        }

        private static CacheRequest HitProperties()
        {
            var request = new CacheRequest { TreeFilter = Automation.RawViewCondition };
            request.Add(AutomationElement.ControlTypeProperty);
            request.Add(AutomationElement.AutomationIdProperty);
            request.Add(AutomationElement.BoundingRectangleProperty);
            request.Add(AutomationElement.IsOffscreenProperty);
            request.Add(AutomationElement.NameProperty);
            request.Add(AutomationElement.ProcessIdProperty);
            request.Add(SelectionItemPattern.IsSelectedProperty);
            return request;
        }

        private static AutomationElement FindItem(PreviewTarget target, out SelectionIssue issue)
        {
            AutomationElement editor;
            var row = FindItem(target,out issue,out editor);
            if (editor == null) return row;
            issue = SelectionIssue.Editing;
            return null;
        }

        private static AutomationElement FindItem(PreviewTarget target, out SelectionIssue issue, out AutomationElement editor)
        {
            editor = null;
            target.HitImageBounds = target.HitNameCellBounds = System.Windows.Rect.Empty;
            target.CoveredSelectionFallback = false;
            bool coveredGesture = target.CoveringRetainedWindow != IntPtr.Zero;
            if (coveredGesture &&
                Native.GetAncestor(Native.WindowFromPhysicalPoint(target.Point), 2) == target.CoveringRetainedWindow)
                return FindCoveredItem(target, out issue);
            var request = HitProperties();
            AutomationElement element;
            using (request.Activate())
                element = AutomationElement.FromPoint(new System.Windows.Point(target.Point.X,target.Point.Y));
            // Providers may still report our overlay during a layered-window style change.
            if (coveredGesture && (element == null || !Native.OwnedBy(target.Foreground, element.Cached.ProcessId)))
                return FindCoveredItem(target, out issue);
            issue = element == null ? SelectionIssue.ProviderPending : SelectionIssue.Blank;
            for (int i = 0; element != null && i < 18; i++,element=TreeWalker.RawViewWalker.GetParent(element, request))
            {
                var hit = element.Cached;
                ControlType type = hit.ControlType;
                if (type == ControlType.Edit)
                {
                    if (editor != null) { issue = SelectionIssue.Editing; return null; }
                    editor = element;
                    issue = SelectionIssue.Editing;
                }
                if (type == ControlType.ListItem || type == ControlType.DataItem) { issue = SelectionIssue.None; return element; }
                if (hit.IsOffscreen) continue;
                // Keep any actual image or Name cell already on the hit path.
                // An image absent from this path uses the verified row's geometry.
                if (type == ControlType.Image && target.HitImageBounds.IsEmpty)
                    target.HitImageBounds = hit.BoundingRectangle;
                if (hit.AutomationId == "System.ItemNameDisplay")
                    target.HitNameCellBounds = hit.BoundingRectangle;
            }
            if (coveredGesture && editor == null)
                return FindCoveredItem(target, out issue);
            return null;
        }

        private static AutomationElement FindCoveredItem(PreviewTarget target, out SelectionIssue issue)
        {
            issue = SelectionIssue.CoveredItemPending;
            // A global UI Automation hit finds our preview. Search inside the verified shell
            // view instead, and accept only a unique visible row at the physical point.
            IntPtr view = target.Desktop ? target.Hit : target.ShellView;
            if (view == IntPtr.Zero) return null;
            var root = AutomationElement.FromHandle(view);
            if (root == null) { issue = SelectionIssue.ProviderPending; return null; }
            var request = HitProperties();
            var rows = BoundedAutomation.Matches(root, new AndCondition(
                new PropertyCondition(AutomationElement.IsOffscreenProperty, false),
                new OrCondition(new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.ListItem),
                    new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.DataItem))),request,512);
            if (rows == null) { issue=SelectionIssue.ProviderPending; return null; }
            var point = new System.Windows.Point(target.Point.X, target.Point.Y);
            AutomationElement match = null;
            foreach (AutomationElement row in rows)
            {
                if (!row.Cached.BoundingRectangle.Contains(point)) continue;
                if (match != null) { issue = SelectionIssue.ItemChanged; return null; }
                match = row;
            }
            if (match != null) { issue = SelectionIssue.None; return match; }
            if (target.CommonPicker) return null;
            var selectedAtPoint = FindSelectedCoveredItem(root, point, request, target.Foreground);
            if (selectedAtPoint == null) return null;
            target.CoveredSelectionFallback = true;
            issue = SelectionIssue.None;
            return selectedAtPoint;
        }

        private static AutomationElement FindSelectedCoveredItem(AutomationElement root, System.Windows.Point point,
            CacheRequest request, IntPtr explorer)
        {
            var selectionContainer = root;
            object selection;
            try
            {
                if (!selectionContainer.TryGetCurrentPattern(SelectionPattern.Pattern, out selection))
                {
                    selectionContainer = root.FindFirst(TreeScope.Descendants,
                        new PropertyCondition(AutomationElement.IsSelectionPatternAvailableProperty, true));
                    if (selectionContainer == null || !selectionContainer.TryGetCurrentPattern(SelectionPattern.Pattern, out selection))
                        return null;
                }
                AutomationElement[] selected = ((SelectionPattern)selection).Current.GetSelection();
                if (selected == null || selected.Length != 1) return null;
                var rowAtPoint = selected[0].GetUpdatedCache(request);
                var hit = rowAtPoint.Cached;
                if (hit.IsOffscreen || !hit.BoundingRectangle.Contains(point) ||
                    (hit.ControlType != ControlType.ListItem && hit.ControlType != ControlType.DataItem) ||
                    !Native.OwnedBy(explorer, hit.ProcessId)) return null;
                return rowAtPoint;
            }
            catch (InvalidOperationException) { return null; }
            catch (NotSupportedException) { return null; }
        }

        internal static AutomationElement Preload(PreviewTarget target)
        {
            if (target.CoveringRetainedWindow != IntPtr.Zero || !SameSource(target)) return null;
            SelectionIssue issue;
            if (target.CommonPicker)
            {
                target.PickerPreparedLocation = CommonPickerSelection.WarmLocation(target);
                if (target.PickerPreparedLocation == null) return null;
                AutomationElement editor;
                return FindItem(target, out issue, out editor);
            }
            var item = FindItem(target,out issue);
            // Resolve COM proxies but never fetch the file or open a preview on an ordinary click.
            if (item != null) LocateBrowser(target);
            return item;
        }

        private static bool IsSelected(AutomationElement item)
        {
            if (item == null) return false;
            object selected = item.GetCurrentPropertyValue(SelectionItemPattern.IsSelectedProperty,true);
            return selected is bool && (bool)selected;
        }

        private static AutomationElement RefreshCachedItem(PreviewTarget target, AutomationElement item, bool requireSelection = true)
        {
            if (item == null) return null;
            try
            {
                var refreshed = item.GetUpdatedCache(HitProperties());
                var hit = refreshed.Cached;
                if (hit.IsOffscreen || !hit.BoundingRectangle.Contains(target.Point.X, target.Point.Y)) return null;
                if (requireSelection)
                {
                    object selected = refreshed.GetCachedPropertyValue(SelectionItemPattern.IsSelectedProperty, true);
                    if (!(selected is bool && (bool)selected)) return null;
                }
                else if (!String.Equals(hit.Name, item.Cached.Name, StringComparison.Ordinal)) return null;
                if (hit.BoundingRectangle != item.Cached.BoundingRectangle)
                    target.HitImageBounds = target.HitNameCellBounds = System.Windows.Rect.Empty;
                return refreshed;
            }
            catch (ElementNotAvailableException) { return null; }
            catch (COMException) { return null; }
            catch (InvalidOperationException) { return null; }
        }

        internal static string Read(PreviewTarget target) { SelectionIssue issue; return Read(target, null, out issue); }

        internal static string Read(PreviewTarget target, AutomationElement cachedItem, out SelectionIssue issue)
        {
            issue = SelectionIssue.None;
            if (target.Search != SearchSource.None) return SearchResultSelection.Read(target, out issue);
            if (target.DesktopFromPointer) return ReadDesktopHit(target,out issue);
            if (target.ExplorerFromPointer) return ReadExplorerHit(target,cachedItem,out issue);
            if (target.CommonPicker) return ReadPickerHit(target, cachedItem, out issue);
            AutomationElement focus = AutomationElement.FocusedElement;
            if (focus != null && focus.Current.ControlType == ControlType.Edit &&
                Native.OwnedBy(target.Foreground,focus.Current.ProcessId))
            { issue = SelectionIssue.Editing; return null; }
            cachedItem = RefreshCachedItem(target,cachedItem);
            if (cachedItem == null)
            {
                cachedItem = FindItem(target,out issue);
                if (cachedItem == null) return null;
                if (!IsSelected(cachedItem)) { issue = SelectionIssue.SelectionPending; return null; }
            }
            var browser = LocateBrowser(target);
            if (browser == null) { ResetCache(); issue = SelectionIssue.ViewPending; return null; }
            string path = ReadSelectedItem(browser, target, out issue);
            if (path == null) return null;
            // During activation the UIA selection and ShellWindows.Document can
            // briefly refer to different items even when both report a single selection.
            string hitName = cachedItem.Cached.Name;
            if (!SelectionWakeRetry.ItemNamesAgree(hitName,target.SelectedDisplayName,path))
            { issue = SelectionIssue.ItemChanged; return null; }
            SetImageAnchor(target, cachedItem.Cached.BoundingRectangle);
            return path;
        }

        private static string ReadPickerHit(PreviewTarget target, AutomationElement cachedItem, out SelectionIssue issue)
        {
            issue = SelectionIssue.None;
            if (Native.HasTextInputFocus(target.Foreground, target.ShellView))
            { issue = SelectionIssue.Editing; return null; }
            var row = RefreshCachedItem(target, cachedItem, requireSelection: false);
            if (row == null)
            {
                target.PickerPreparedLocation = null;
                AutomationElement editor;
                row = FindItem(target, out issue, out editor);
            }
            if (row == null)
            {
                // A newly opened view can initially expose only its container.
                // This retries on the same dialog/point for the current hold only.
                if (issue == SelectionIssue.Blank) issue = SelectionIssue.ProviderPending;
                return null;
            }
            var bounds = row.Cached.BoundingRectangle;
            if (row.Cached.IsOffscreen || !bounds.Contains(target.Point.X, target.Point.Y))
            { issue = SelectionIssue.ProviderPending; return null; }
            string file = CommonPickerSelection.Read(target, row, null, out issue);
            if (file != null)
            {
                target.PickerRowBounds = bounds;
                SetImageAnchor(target, bounds);
            }
            return file;
        }

        // Explorer can publish the physical button before the UIA selection,
        // and its selection can still describe the item from the previous click.
        // Bind to the visible tab and row under the finger independently of this.
        private static string ReadExplorerHit(PreviewTarget target, AutomationElement cached, out SelectionIssue issue)
        {
            issue = SelectionIssue.None;
            target.ExplorerItemSelected = false;
            target.UnchangedInlineRename = false;
            bool foreground = Native.GetForegroundWindow() == target.Foreground;
            // Explorer's virtual item can expose an Edit node long after the
            // real rename box has lost focus. Its existence alone cannot block
            // a press; Peek itself checks the native focused HWND and caret.
            bool editing = foreground && Native.HasTextInputFocus(target.Foreground, target.ShellView);
            if (editing && target.HoverPosition != null) { issue = SelectionIssue.Editing; return null; }
            var focus = editing ? AutomationElement.FocusedElement : null;
            AutomationElement inlineEditor = null;
            var hit = !editing && target.CoveringRetainedWindow == IntPtr.Zero ? RefreshCachedItem(target,cached) : null;
            if (hit == null) hit = FindItem(target,out issue,out inlineEditor);
            if (hit == null) return null;
            if (editing && (focus == null || inlineEditor == null || !Automation.Compare(focus,inlineEditor)))
            { issue = SelectionIssue.Editing; return null; }
            if (!editing) inlineEditor = null;
            var pt = new System.Windows.Point(target.Point.X,target.Point.Y);
            var row = hit.Cached;
            if (row.IsOffscreen || !row.BoundingRectangle.Contains(pt))
            { issue = SelectionIssue.ProviderPending; return null; }
            var browser = LocateBrowser(target);
            if (browser == null) { ResetCache(); issue = SelectionIssue.ViewPending; return null; }

            string rowName = row.Name;
            string label = rowName;
            bool hover = target.HoverPosition != null;
            object doc = null, items = null, selected = null;
            try
            {
                doc = Get(browser,"Document");
                if (doc == null) { issue = SelectionIssue.ViewPending; return null; }
                int count = 0;
                bool selectedBeforeRead = inlineEditor == null && IsSelected(hit);
                if (!hover || selectedBeforeRead)
                {
                    items = Call(doc,"SelectedItems");
                    if (items == null && !hover) { issue = SelectionIssue.ViewPending; return null; }
                    if (items != null) count = Convert.ToInt32(Get(items,"Count"));
                    if (count > 1 && !hover) { issue = SelectionIssue.Multiple; return null; }
                    selected = count == 1 ? Call(items,"Item",0) : null;
                }
                string selectedName = selected == null ? null : Get(selected,"Name") as string;
                string selectedId = selected == null ? null : Get(selected,"Path") as string;
                if (selectedBeforeRead && !ExplorerNameMatches(label,selectedName,selectedId))
                    label = NameColumn(hit) ?? rowName;

                // Grouped results can number UIA rows differently from IFolderView.
                // Read the single native selection while the exact hit row is selected.
                // A selection already in place is valid, including across repeat presses.
                if (ConfirmsExplorerHit(count, selectedBeforeRead, selectedBeforeRead && IsSelected(hit),
                    label, selectedName, selectedId))
                {
                    var match = ShellPreviewItem.FromFolderItem(selected);
                    if (match != null && ContainsHit(browser,target))
                    {
                        target.ExplorerItemSelected = true;
                        return BindWithImageAnchor(target, match, row.BoundingRectangle);
                    }
                }

                // A virtual folder can contain several rows with the same display
                // name. For a press, resolve such a row via its own selection.
                string folderPath = ExplorerFolderPath(doc);
                bool physicalFolder = IsExplorerFileSystemFolder(folderPath);
                bool canMapIndex = physicalFolder && !HasGroupAncestor(hit);
                int index;
                bool numericIndex = Int32.TryParse(row.AutomationId,System.Globalization.NumberStyles.None,
                    System.Globalization.CultureInfo.InvariantCulture,out index) && index >= 0;
                var pointed = canMapIndex && numericIndex ? ViewHitPath.FromViewIndex(browser,target,index,rowName) : null;
                if (pointed == null && !ExplorerNameMatches(rowName,selectedName,selectedId))
                {
                    label = NameColumn(hit) ?? rowName;
                    if (canMapIndex && numericIndex && label != rowName)
                        pointed = ViewHitPath.FromViewIndex(browser,target,index,label);
                }

                // ParseName is relative to this tab's folder. It does not walk a large
                // directory or guess a file type from its extension. An ambiguous
                // hidden-extension name falls through to selecting the exact UIA row.
                if (pointed != null && hover && (pointed.NativeOnly || pointed.NeedsPrivatePreview(target))) pointed = null;
                if (pointed == null && physicalFolder) pointed = ParseExplorerItem(doc,label,target,folderPath);
                if (target.CoveredSelectionFallback)
                {
                    issue = SelectionIssue.SelectionPending; return null;
                }
                if (hover)
                {
                    if (pointed == null) { issue = SelectionIssue.ProviderPending; return null; }
                    return BindWithImageAnchor(target, pointed, row.BoundingRectangle);
                }
                if (inlineEditor != null)
                {
                    // Name clicks can leave Explorer's in-place rename editor
                    // active. Preview only the already-selected, independently
                    // identified row, and only if shifting focus cannot rename it.
                    var selectedItem = ShellPreviewItem.FromFolderItem(selected);
                    if (pointed == null || selectedItem == null || !MatchesIdentity(pointed,selectedId) ||
                        !CanPreviewUnchangedRename(ReadEditText(inlineEditor),selectedItem))
                    { issue = SelectionIssue.Editing; return null; }
                    target.UnchangedInlineRename = true;
                    target.ExplorerItemSelected = true;
                    return BindWithImageAnchor(target, selectedItem, row.BoundingRectangle);
                }
                if (pointed != null && MatchesIdentity(pointed,selectedId))
                {
                    target.ExplorerItemSelected = true;
                    return BindWithImageAnchor(target, pointed, row.BoundingRectangle);
                }

                // Only a recognized deep press may complete an ordinary selection.
                // SelectionItem.Select never invokes Open (including for EXEs).
                if (!target.ExplorerSelectSent && foreground && target.MaySelectExplorerItem != null &&
                    target.MaySelectExplorerItem() && SameSource(target))
                {
                    object pattern;
                    if (hit.TryGetCurrentPattern(SelectionItemPattern.Pattern,out pattern))
                    {
                        target.ExplorerSelectSent = true;
                        if (!target.MaySelectExplorerItem() || Native.GetForegroundWindow()!=target.Foreground)
                        { issue = SelectionIssue.ViewPending; return null; }
                        try { ((SelectionItemPattern)pattern).Select(); }
                        catch (InvalidOperationException) { }
                        string newId = DesktopSelectedIdentity(browser,out count);
                        if (count > 1) { issue=SelectionIssue.Multiple; return null; }
                        if (pointed != null && count == 1 && MatchesIdentity(pointed,newId))
                        {
                            target.ExplorerItemSelected = true;
                            return BindWithImageAnchor(target, pointed, row.BoundingRectangle);
                        }
                    }
                }
                if (pointed != null)
                    return BindWithImageAnchor(target, pointed, row.BoundingRectangle);
                issue = SelectionIssue.SelectionPending;
                return null;
            }
            finally { Release(selected); Release(items); Release(doc); }
        }

        private static bool HasGroupAncestor(AutomationElement row)
        {
            var walker = TreeWalker.RawViewWalker;
            var item = walker.GetParent(row);
            for (int depth = 0; item != null && depth < 18; depth++, item = walker.GetParent(item))
            {
                ControlType type = item.Current.ControlType;
                if (type == ControlType.Group) return true;
                if (type == ControlType.List || type == ControlType.DataGrid || type == ControlType.Window) break;
            }
            return false;
        }

        private static string BindWithImageAnchor(PreviewTarget target, ShellPreviewItem item, System.Windows.Rect bounds)
        {
            string file = ShellPreviewItem.Bind(target, item);
            if (target.HoverPosition != null) target.HoverBounds = bounds;
            SetImageAnchor(target, bounds);
            return file;
        }

        private static void SetImageAnchor(PreviewTarget target, System.Windows.Rect bounds)
        {
            target.ImageAnchor = PeekImageAnchor.FromHit(bounds, target.HitImageBounds, target.HitNameCellBounds, target.Hit);
        }

        internal static bool CanPreviewUnchangedRename(string editText, ShellPreviewItem item)
        {
            // Explorer edits the shown display name. Ordinal comparison also
            // protects intended case-only renames.
            return item != null && !item.NativeOnly && !string.IsNullOrEmpty(editText) &&
                string.Equals(editText,item.DisplayName,StringComparison.Ordinal);
        }

        private static string ReadEditText(AutomationElement editor)
        {
            object pattern;
            if (editor.TryGetCurrentPattern(ValuePattern.Pattern,out pattern))
                return ((ValuePattern)pattern).Current.Value;
            if (editor.TryGetCurrentPattern(TextPattern.Pattern,out pattern))
                return ((TextPattern)pattern).DocumentRange.GetText(32768);
            return null;
        }

        internal static bool ExplorerNameMatches(string name, string display, string identity)
        {
            if (string.IsNullOrEmpty(name)) return false;
            if (string.Equals(name,display,StringComparison.OrdinalIgnoreCase)) return true;
            return !string.IsNullOrEmpty(identity) &&
                string.Equals(name,Path.GetFileName(identity),StringComparison.OrdinalIgnoreCase);
        }

        internal static bool ConfirmsExplorerHit(int count, bool selectedBefore, bool selectedAfter,
            string hitName, string selectedName, string identity)
        {
            return count == 1 && selectedBefore && selectedAfter && !string.IsNullOrEmpty(identity) &&
                ExplorerNameMatches(hitName,selectedName,identity);
        }

        internal static string NameColumn(AutomationElement item)
        {
            return ColumnValue(item, "System.ItemNameDisplay");
        }

        internal static string ColumnValue(AutomationElement item, string property)
        {
            var cell = item.FindFirst(TreeScope.Descendants,new PropertyCondition(
                AutomationElement.AutomationIdProperty,property));
            if (cell == null) return null;
            // The cell's Name can be the localized column caption ("名称").
            // Only use the value or displayed text from that named column.
            object valuePattern;
            if (cell.TryGetCurrentPattern(ValuePattern.Pattern,out valuePattern))
            {
                string value = ((ValuePattern)valuePattern).Current.Value;
                return string.IsNullOrWhiteSpace(value) ? null : value;
            }
            if (cell.Current.ControlType == ControlType.Text) return cell.Current.Name;
            var text = cell.FindFirst(TreeScope.Descendants,new PropertyCondition(
                AutomationElement.ControlTypeProperty,ControlType.Text));
            return text == null ? null : text.Current.Name;
        }

        internal static string ExplorerFolderPath(object document)
        {
            object folder = null, self = null;
            try
            {
                folder = Get(document,"Folder");
                self = folder == null ? null : Get(folder,"Self");
                return self == null ? null : Get(self,"Path") as string;
            }
            catch (COMException) { return null; }
            catch (MissingMemberException) { return null; }
            catch (TargetInvocationException ex)
            {
                if (ex.InnerException is COMException || ex.InnerException is MissingMemberException) return null;
                throw;
            }
            finally { Release(self); Release(folder); }
        }

        internal static bool IsExplorerFileSystemFolder(string path)
        {
            return !string.IsNullOrEmpty(path) &&
                ((path.Length >= 3 && path[1] == ':' && (path[2] == '\\' || path[2] == '/')) ||
                 path.StartsWith(@"\\",StringComparison.Ordinal));
        }

        private static ShellPreviewItem ParseExplorerItem(object document,string name,PreviewTarget target,string folderPath)
        {
            if (document == null || string.IsNullOrWhiteSpace(name) || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
                name == "." || name == "..") return null;
            object folder = null, parsed = null;
            try
            {
                folder = Get(document,"Folder");
                if (folder == null) return null;
                parsed = Call(folder,"ParseName",name);
                if (parsed == null) return null;
                var item = ShellPreviewItem.FromFolderItem(parsed);
                if (item == null || !ExplorerNameMatches(name,item.DisplayName,item.NativeIdentity)) return null;
                // A search/library view may contain identically named items from
                // different directories. In such views use the actual selected row.
                if (item.NativeOnly) return null;
                string actualParent=Path.GetDirectoryName(item.FilePath);
                if (string.IsNullOrEmpty(folderPath) || string.IsNullOrEmpty(actualParent) ||
                    !string.Equals(folderPath.TrimEnd('\\','/'),actualParent.TrimEnd('\\','/'),StringComparison.OrdinalIgnoreCase)) return null;
                if (item.NeedsPrivatePreview(target)) return null;
                return item;
            }
            catch (COMException) { return null; }
            catch (TargetInvocationException e) { if (e.InnerException is COMException) return null; throw; }
            finally { Release(parsed); Release(folder); }
        }

        // For the desktop, the physical hit remains meaningful while Explorer's
        // foreground and SelectedItems() may still refer to an earlier click.
        private static string ReadDesktopHit(PreviewTarget target, out SelectionIssue issue)
        {
            target.DesktopItemSelected = false;
            var hitItem = FindItem(target,out issue);
            if (hitItem == null) return null;
            var row = hitItem.Cached;
            string hitName = row.Name;
            if (string.IsNullOrEmpty(hitName) || row.IsOffscreen ||
                !row.BoundingRectangle.Contains(new System.Windows.Point(target.Point.X,target.Point.Y)))
            { issue = SelectionIssue.ProviderPending; return null; }
            if (Native.ClassName(target.Hit) != "SysListView32") { issue = SelectionIssue.Blank; return null; }
            var browser = LocateBrowser(target);
            if (browser == null) { ResetCache(); issue = SelectionIssue.ViewPending; return null; }
            if (target.HoverPosition != null)
            {
                var hovered = ViewHitPath.FromListItem(browser,target,hitName) ?? UniqueDesktopItem(browser,hitName,null);
                if (hovered == null) { issue = SelectionIssue.ProviderPending; return null; }
                return BindWithImageAnchor(target, hovered, row.BoundingRectangle);
            }
            // Reading the OLD selection is only an identity check. Never stat an
            // unrelated stale path (it may be on a sleeping network volume).
            int selectionCount;
            string selected = DesktopSelectedIdentity(browser,out selectionCount);
            if (selectionCount < 0) { issue = SelectionIssue.ViewPending; return null; }
            if (selectionCount > 1) { issue = SelectionIssue.Multiple; return null; }
            ShellPreviewItem actual = ViewHitPath.FromListItem(browser,target,hitName) ?? UniqueDesktopItem(browser,hitName,null);
            if (actual == null) { issue = SelectionIssue.ItemChanged; return null; }
            target.DesktopItemSelected = selectionCount == 1 && IsSelected(hitItem) && MatchesIdentity(actual,selected);
            if (target.CoveredSelectionFallback && !target.DesktopItemSelected)
            { issue = SelectionIssue.SelectionPending; return null; }
            if (actual.NativeOnly && !target.DesktopItemSelected && !target.DesktopSelectSent && target.MaySelectDesktopItem != null &&
                target.MaySelectDesktopItem() && SameDesktopIdentity(actual,target.RequestedDesktopItem))
            {
                // Resolve the corresponding shell FolderItem on this STA.
                // Selecting an icon does not invoke its default verb.
                UniqueDesktopItem(browser,hitName,target);
            }
            issue = SelectionIssue.None;
            return BindWithImageAnchor(target, actual, row.BoundingRectangle);
        }

        private static string DesktopSelectedIdentity(object browser, out int count)
        {
            object doc=null, items=null, selected=null;
            count=-1;
            try
            {
                doc=Get(browser,"Document");
                if (doc == null) return null;
                items=Call(doc,"SelectedItems");
                if(items==null) return null;
                count=Convert.ToInt32(Get(items,"Count"));
                if(count!=1) return null;
                selected=Call(items,"Item",0);
                return selected==null ? null : Get(selected,"Path") as string;
            }
            finally { Release(selected); Release(items); Release(doc); }
        }
        internal static bool MatchesIdentity(ShellPreviewItem item, string identity)
        {
            return item!=null && !string.IsNullOrEmpty(identity) &&
                (string.Equals(item.FilePath,identity,StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(item.NativeIdentity,identity,StringComparison.OrdinalIgnoreCase));
        }
        internal static bool SameDesktopIdentity(ShellPreviewItem left, ShellPreviewItem right)
        {
            if (left==null || right==null || left.NativeOnly!=right.NativeOnly) return false;
            string a=left.FilePath ?? left.NativeIdentity, b=right.FilePath ?? right.NativeIdentity;
            return !string.IsNullOrEmpty(a) && string.Equals(a,b,StringComparison.OrdinalIgnoreCase);
        }

        // Some accessibility providers expose a child object rather than the
        // standard one-based list index. Resolve only a unique display name in
        // the actual shell desktop namespace (including public desktop items).
        private static ShellPreviewItem UniqueDesktopItem(object browser, string name, PreviewTarget select)
        {
            object doc=null, folder=null, items=null, match=null;
            try
            {
                doc=Get(browser,"Document");
                if (doc == null) return null;
                folder=Get(doc,"Folder");
                if (folder == null) return null;
                items=Call(folder,"Items");
                if (items == null) return null;
                int count=Convert.ToInt32(Get(items,"Count"));
                for(int i=0;i<count;i++)
                {
                    object item=Call(items,"Item",i);
                    try
                    {
                        if(item==null || !string.Equals(Get(item,"Name") as string,name,StringComparison.OrdinalIgnoreCase)) continue;
                        if(select!=null && !SameDesktopIdentity(ShellPreviewItem.FromFolderItem(item),select.RequestedDesktopItem)) continue;
                        if(match!=null) return null;
                        match=item; item=null;
                    }
                    finally { Release(item); }
                }
                var resolved=ShellPreviewItem.FromFolderItem(match);
                if (select!=null && !select.DesktopSelectSent && SameDesktopIdentity(resolved,select.RequestedDesktopItem) &&
                    select.MaySelectDesktopItem() && SameSource(select))
                {
                    var current=Preview.Capture();
                    if (current!=null && current.Desktop && current.Hit==select.Hit && current.Point==select.Point &&
                        select.MaySelectDesktopItem())
                    {
                        select.DesktopSelectSent=true;
                        Call(doc,"SelectItem",match,1|4|16);
                    }
                }
                return resolved;
            }
            finally { Release(match); Release(items); Release(folder); Release(doc); }
        }

        private static object LocateBrowser(PreviewTarget target)
        {
            if (lastBrowser != null)
            {
                try { if (ContainsHit(lastBrowser,target)) return lastBrowser; }
                catch (COMException) { }
                Release(lastBrowser);
                lastBrowser = null;
            }
            if (shellWindows == null)
                shellWindows = Activator.CreateInstance(Type.GetTypeFromCLSID(new Guid("9BA05972-F6A8-11CF-A442-00A0C90A8F39")));
            var shell = (IShellWindows)shellWindows;
            if (target.Desktop)
            {
                object loc = 0, root = null, desktop; // CSIDL_DESKTOP, VT_EMPTY
                int hwnd;
                if (shell.FindWindowSW(ref loc,ref root,8,out hwnd,1,out desktop) != 0 || desktop == null) return null;
                try { if (ContainsHit(desktop,target)) { lastBrowser = desktop; desktop = null; } }
                finally { Release(desktop); }
                return lastBrowser;
            }
            int count;
            if (shell.Count(out count) != 0) return null;
            for (int i = 0; i < count; i++)
            {
                object browser;
                if (shell.Item(i,out browser) != 0 || browser == null) continue;
                try
                {
                    if (ContainsHit(browser,target)) { lastBrowser = browser; browser = null; return lastBrowser; }
                }
                catch (COMException) { /* A tab may have just closed. */ }
                finally { Release(browser); }
            }
            return null;
        }

        private static bool ContainsHit(object browser, PreviewTarget target)
        {
            var provider = browser as IServiceProviderNative;
            if (provider == null) return false;
            Guid service = new Guid("4C96BE40-915C-11CF-99D3-00AA004AE837"), iid = typeof(IShellBrowser).GUID;
            IShellBrowser sb;
            if (provider.QueryService(ref service,ref iid,out sb) != 0 || sb == null) return false;
            IShellView view = null;
            try
            {
                if (sb.QueryActiveShellView(out view) != 0 || view == null) return false;
                IntPtr hwnd;
                if (view.GetWindow(out hwnd) != 0 || !Native.IsWindowVisible(hwnd) ||
                    (target.ExplorerFromPointer && target.ShellView != IntPtr.Zero && target.ShellView != hwnd) ||
                    (hwnd != target.Hit && !Native.IsChild(hwnd,target.Hit))) return false;
                target.ShellView = hwnd;
                return true;
            }
            finally { Release(view); Release(sb); }
        }

        private static string ReadFile(object browser, PreviewTarget target)
        {
            SelectionIssue issue;
            return ReadSelectedItem(browser,target,out issue);
        }

        private static string ReadSelectedItem(object browser, PreviewTarget target, out SelectionIssue issue)
        {
            issue = SelectionIssue.None;
            if (browser == null) { issue = SelectionIssue.ViewPending; return null; }
            object document = null, items = null, item = null;
            try
            {
                document = Get(browser,"Document");
                if (document == null) { issue = SelectionIssue.ViewPending; return null; }
                items = Call(document,"SelectedItems");
                if (items == null) { issue = SelectionIssue.ViewPending; return null; }
                int count = Convert.ToInt32(Get(items,"Count"));
                if (count != 1) { issue = count == 0 ? SelectionIssue.SelectionPending : SelectionIssue.Multiple; return null; }
                item = Call(items,"Item",0);
                if (item == null) { issue = SelectionIssue.SelectionPending; return null; }
                var selected = ShellPreviewItem.FromFolderItem(item);
                if (selected == null) { issue = SelectionIssue.ProviderPending; return null; }
                return ShellPreviewItem.Bind(target,selected);
            }
            finally { Release(item); Release(items); Release(document); }
        }

        internal static bool TryGetItemKind(string path, out bool directory)
        {
            FileAttributes attributes;
            bool found = TryGetItemAttributes(path, out attributes);
            directory = found && (attributes & FileAttributes.Directory) != 0;
            return found;
        }

        internal static bool TryGetItemAttributes(string path, out FileAttributes attributes)
        {
            attributes = 0;
            if (string.IsNullOrEmpty(path)) return false;
            try
            {
                string root = Path.GetPathRoot(path);
                if (string.IsNullOrEmpty(root) || root.Length < 3) return false;
                attributes = File.GetAttributes(path);
                return true;
            }
            catch (IOException) { return false; }
            catch (UnauthorizedAccessException) { return false; }
            catch (ArgumentException) { return false; }
            catch (NotSupportedException) { return false; }
            catch (System.Security.SecurityException) { return false; }
        }

        internal static bool MayHaveAmbiguousName(string path, string displayName, bool directory)
        {
            if (string.IsNullOrEmpty(displayName)) return false;
            if (directory) path = path.TrimEnd(Path.DirectorySeparatorChar,Path.AltDirectorySeparatorChar);
            if (string.IsNullOrEmpty(Path.GetDirectoryName(path))) return false;
            return string.Equals(directory ? Path.GetFileName(path) : Path.GetFileNameWithoutExtension(path),
                displayName,StringComparison.OrdinalIgnoreCase);
        }

        internal static bool HasAmbiguousDisplayName(string path, string displayName, bool directory)
        {
            if (!MayHaveAmbiguousName(path,displayName,directory)) return false;
            if (directory) path = path.TrimEnd(Path.DirectorySeparatorChar,Path.AltDirectorySeparatorChar);
            string folder = Path.GetDirectoryName(path);
            try
            {
                // An extensionless item and a sibling with a different hidden
                // extension can both be labeled "report". Use a private preview
                // when a short display name cannot distinguish those files.
                if (string.IsNullOrEmpty(folder)) return true;
                string bare = Path.Combine(folder,displayName);
                if (!string.Equals(path, bare, StringComparison.OrdinalIgnoreCase) &&
                    (File.Exists(bare) || Directory.Exists(bare))) return true;
                foreach (string sibling in Directory.EnumerateFiles(folder, displayName + ".*"))
                {
                    if (!string.Equals(sibling, path, StringComparison.OrdinalIgnoreCase) &&
                        string.Equals(Path.GetFileNameWithoutExtension(sibling),displayName,StringComparison.OrdinalIgnoreCase))
                        return true;
                }
                return false;
            }
            catch (IOException) { return true; }
            catch (UnauthorizedAccessException) { return true; }
            catch (ArgumentException) { return true; }
        }
        private static object Get(object o,string member) { return o.GetType().InvokeMember(member,BindingFlags.GetProperty,null,o,null); }
        private static object Call(object o,string method,params object[] args) { return o.GetType().InvokeMember(method,BindingFlags.InvokeMethod,null,o,args); }
        private static void Release(object o) { if (o != null && Marshal.IsComObject(o)) Marshal.ReleaseComObject(o); }

        private static class ViewHitPath
        {
            // SysListView32's MSAA child IDs are one plus the native list index.
            // Resolve that index through this very IShellView, never through
            // filesystem enumeration order or the selection of another window.
            internal static ShellPreviewItem FromListItem(object browser, PreviewTarget target, string hitName)
            {
                IHitAccessible accessible=null;
                try
                {
                    object child; IntPtr list;
                    if (AccessibleObjectFromPoint(target.Point,out accessible,out child)!=0 || accessible==null ||
                        !(child is int) || (int)child<=0 || WindowFromAccessibleObject(accessible,out list)!=0 ||
                        list!=target.Hit) return null;
                    return FromViewIndex(browser,target,(int)child-1,hitName);
                } finally { Release(accessible); }
            }

            // Explorer's DirectUI ItemsView exposes a numeric AutomationId. Treat
            // it only as a candidate in this exact Shell view. Verify its native
            // display name before using the child PIDL to obtain the item identity.
            internal static ShellPreviewItem FromViewIndex(object browser, PreviewTarget target, int index, string hitName)
            {
                IntPtr relative=IntPtr.Zero;
                IShellBrowser shellBrowser=null;
                IShellView view=null;
                IShellFolder folder=null;
                IShellItem item=null;
                try
                {
                    var provider=browser as IServiceProviderNative;
                    Guid service=new Guid("4C96BE40-915C-11CF-99D3-00AA004AE837"), browserId=typeof(IShellBrowser).GUID;
                    if (provider==null || provider.QueryService(ref service,ref browserId,out shellBrowser)!=0 || shellBrowser==null ||
                        shellBrowser.QueryActiveShellView(out view)!=0 || view==null) return null;
                    IntPtr viewHandle;
                    if (view.GetWindow(out viewHandle)!=0 || viewHandle!=target.ShellView || !Native.IsWindowVisible(viewHandle) ||
                        (viewHandle!=target.Hit && !Native.IsChild(viewHandle,target.Hit))) return null;
                    var folderView=view as IFolderView;
                    Guid folderId=typeof(IShellFolder).GUID, itemId=typeof(IShellItem).GUID;
                    if (folderView==null || folderView.GetFolder(ref folderId,out folder)!=0 || folder==null ||
                        folderView.Item(index,out relative)!=0 || relative==IntPtr.Zero ||
                        SHCreateItemWithParent(IntPtr.Zero,folder,relative,ref itemId,out item)!=0 || item==null) return null;
                    string name=ReadName(item,0);
                    if (!string.Equals(name,hitName,StringComparison.OrdinalIgnoreCase)) return null;
                    string path = ReadName(item,0x80058000); // SIGDN_FILESYSPATH
                    bool? directory = null;
                    if (!String.IsNullOrEmpty(path))
                    {
                        const uint folderFlag = 0x20000000, streamFlag = 0x00400000;
                        uint attributes;
                        if (item.GetAttributes(folderFlag|streamFlag,out attributes)>=0)
                            directory=(attributes & folderFlag)!=0 && (attributes & streamFlag)==0;
                    }
                    return ShellPreviewItem.FromShellMetadata(name,path,ReadName(item,0x80028000),directory);
                }
                catch(COMException) { return null; }
                finally
                {
                    Release(item); if(relative!=IntPtr.Zero) Marshal.FreeCoTaskMem(relative);
                    Release(folder); Release(view); Release(shellBrowser);
                }
            }
            private static string ReadName(IShellItem item,uint kind)
            {
                IntPtr str=IntPtr.Zero;
                try { return item.GetDisplayName(kind,out str)==0 && str!=IntPtr.Zero ? Marshal.PtrToStringUni(str) : null; }
                finally { if(str!=IntPtr.Zero) Marshal.FreeCoTaskMem(str); }
            }
            [ComImport,Guid("618736E0-3C3D-11CF-810C-00AA00389B71"),InterfaceType(ComInterfaceType.InterfaceIsDual)]
            private interface IHitAccessible {}
            [ComImport,Guid("000214E6-0000-0000-C000-000000000046"),InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
            private interface IShellFolder {}
            [ComImport,Guid("CDE725B0-CCC9-4519-917E-325D72FAB4CE"),InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
            private interface IFolderView
            {
                void GetCurrentViewMode(); void SetCurrentViewMode();
                [PreserveSig] int GetFolder(ref Guid iid,[MarshalAs(UnmanagedType.Interface)] out IShellFolder folder);
                [PreserveSig] int Item(int index,out IntPtr pidl);
            }
            [ComImport,Guid("43826D1E-E718-42EE-BC55-A1E261C37BFE"),InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
            private interface IShellItem
            {
                void BindToHandler(); void GetParent();
                [PreserveSig] int GetDisplayName(uint kind,out IntPtr name);
                [PreserveSig] int GetAttributes(uint mask,out uint attributes);
            }
            [DllImport("oleacc.dll")]
            private static extern int AccessibleObjectFromPoint(Point pt,[MarshalAs(UnmanagedType.Interface)] out IHitAccessible a,[MarshalAs(UnmanagedType.Struct)] out object child);
            [DllImport("oleacc.dll")]
            private static extern int WindowFromAccessibleObject([MarshalAs(UnmanagedType.Interface)] IHitAccessible a,out IntPtr hwnd);
            [DllImport("shell32.dll")]
            private static extern int SHCreateItemWithParent(IntPtr parentPidl, [MarshalAs(UnmanagedType.Interface)] IShellFolder folder,
                IntPtr child,ref Guid iid,[MarshalAs(UnmanagedType.Interface)] out IShellItem item);
        }

        [ComImport,Guid("85CB6900-4D95-11CF-960C-0080C7F4EE85"),InterfaceType(ComInterfaceType.InterfaceIsDual)]
        private interface IShellWindows
        {
            [PreserveSig] int Count(out int n);
            [PreserveSig] int Item([MarshalAs(UnmanagedType.Struct)] object index,[MarshalAs(UnmanagedType.IDispatch)] out object browser);
            void NewEnum(); void Register(); void RegisterPending(); void Revoke(); void OnNavigate(); void OnActivated();
            [PreserveSig] int FindWindowSW([In,MarshalAs(UnmanagedType.Struct)] ref object location,[In,MarshalAs(UnmanagedType.Struct)] ref object root,
                int windowClass,out int hwnd,int flags,[MarshalAs(UnmanagedType.IDispatch)] out object browser);
        }

        [ComImport,Guid("6D5140C1-7436-11CE-8034-00AA006009FA"),InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IServiceProviderNative { [PreserveSig] int QueryService(ref Guid service, ref Guid iid, [MarshalAs(UnmanagedType.Interface)] out IShellBrowser browser); }

        // Explorer's out-of-process IShellView proxy supports its own IID. Some
        // shell views do not offer QueryInterface(IOleWindow) despite inheriting it.
        [ComImport,Guid("000214E3-0000-0000-C000-000000000046"),InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IShellView
        {
            [PreserveSig] int GetWindow(out IntPtr hwnd);
            void ContextSensitiveHelp(); void TranslateAccelerator(); void EnableModeless();
            void UIActivate(); void Refresh(); void CreateViewWindow(); void DestroyViewWindow();
            void GetCurrentInfo(); void AddPropertySheetPages(); void SaveViewState(); void SelectItem();
            [PreserveSig] int GetItemObject(uint item,ref Guid iid,[MarshalAs(UnmanagedType.IDispatch)] out object view);
        }

        internal static void OpenDesktopPreview(string session)
        {
            OpenDesktopHelper(DesktopPreviewWorker.Arguments(session), 0);
        }

        internal static void OpenMetafileWorker(string session)
        {
            OpenDesktopHelper(MetafilePreviewWorker.Arguments(session),0);
        }

        private static void OpenDesktopHelper(string args,int show)
        {
            var windows=(IShellWindows)Activator.CreateInstance(Type.GetTypeFromCLSID(new Guid("9BA05972-F6A8-11CF-A442-00A0C90A8F39")));
            object location=0,root=null,desktop=null,folder=null,application=null;
            IShellBrowser browser=null;
            IShellView view=null;
            try
            {
                int hwnd;
                Guid service=new Guid("4C96BE40-915C-11CF-99D3-00AA004AE837"), iid=typeof(IShellBrowser).GUID;
                // GetItemObject returns the desktop automation object as IDispatch.
                Guid shellFolderView=new Guid("00020400-0000-0000-C000-000000000046");
                int hr=windows.FindWindowSW(ref location,ref root,8,out hwnd,1,out desktop);
                if(hr!=0 || desktop==null) throw new COMException("无法定位 Windows 桌面。",hr);
                hr=((IServiceProviderNative)desktop).QueryService(ref service,ref iid,out browser);
                if(hr!=0 || browser==null) throw new COMException("无法取得桌面浏览器。",hr);
                hr=browser.QueryActiveShellView(out view);
                if(hr!=0 || view==null) throw new COMException("无法取得桌面视图。",hr);
                hr=view.GetItemObject(0,ref shellFolderView,out folder);
                if(hr!=0 || folder==null) throw new COMException("无法取得资源管理器的桌面对象。",hr);
                application=((dynamic)folder).Application;
                ((dynamic)application).ShellExecute(StandalonePreview.Executable,args,Environment.SystemDirectory,"open",show);
            }
            finally
            {
                Release(application); Release(folder); Release(view); Release(browser); Release(desktop); Release(windows);
            }
        }

        [ComImport,Guid("000214E2-0000-0000-C000-000000000046"),InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IShellBrowser
        {
            void GetWindow(); void ContextSensitiveHelp(); void InsertMenusSB(); void SetMenuSB(); void RemoveMenusSB();
            void SetStatusTextSB(); void EnableModelessSB(); void TranslateAcceleratorSB(); void BrowseObject();
            void GetViewStateStream(); void GetControlWindow(); void SendControlMsg();
            [PreserveSig] int QueryActiveShellView([MarshalAs(UnmanagedType.Interface)] out IShellView view);
        }
    }
}
