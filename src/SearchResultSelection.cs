using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Automation;
using UiaRect = System.Windows.Rect;

namespace TrackpadForceClick
{
    internal enum SearchSource { None, Everything }

    // Search results belong to a particular window. A second SDK query can have
    // a different filter, order or database, even if the visible text is identical.
    internal static class SearchResultSelection
    {
        private const StringComparison IgnoreCase = StringComparison.OrdinalIgnoreCase;

        internal static bool IsList(string type)
        {
            return type.Equals("SysListView32", IgnoreCase) || type.Equals("EVERYTHING_LISTVIEW", IgnoreCase);
        }

        internal static SearchSource Identify(string executable, string windowClass)
        {
            if (string.IsNullOrEmpty(executable) || !executable.EndsWith(".exe", IgnoreCase)) return SearchSource.None;
            string name = Path.GetFileNameWithoutExtension(executable);
            if ((name.Equals("Everything", IgnoreCase) || name.Equals("Everything64", IgnoreCase) ||
                name.Equals("Everything32", IgnoreCase)) && (windowClass.Equals("EVERYTHING", IgnoreCase) ||
                windowClass.StartsWith("EVERYTHING_(", IgnoreCase))) return SearchSource.Everything;
            return SearchSource.None;
        }

        internal static PreviewTarget Surface(Point point, IntPtr hit, IntPtr root, IntPtr foregroundAtDown)
        {
            // Only a list itself can initiate a press. Header, editor and
            // search-box HWNDs are never promoted to the list underneath.
            if (hit == IntPtr.Zero || root == IntPtr.Zero || !IsList(Native.ClassName(hit)) ||
                Native.GetAncestor(hit, 2) != root || !Native.IsWindowVisible(hit)) return null;
            uint pid;
            if (Native.GetWindowThreadProcessId(root, out pid) == 0 || !Native.OwnedBy(hit, (int)pid)) return null;
            SearchSource source = Identify(ElevatedPipe.ProcessImage((int)pid), Native.ClassName(root));
            if (source == SearchSource.None) return null;
            return new PreviewTarget { Search = source, SearchPid = (int)pid, ShellView = hit, Hit = hit,
                Foreground = root, ForegroundAtDown = foregroundAtDown, Point = point };
        }

        internal static PreviewTarget Capture(IntPtr root, IntPtr atDown)
        {
            Point point;
            if (Native.GetForegroundWindow() != root || !Native.GetPhysicalCursorPos(out point)) return null;
            foreach (int key in new[] { 0x10, 0x11, 0x12, 0x5b, 0x5c })
                if (Native.GetAsyncKeyState(key) < 0) return null;
            return Surface(point, Native.WindowFromPhysicalPoint(point), root, atDown);
        }

        internal static bool AtPoint(UiaRect list, UiaRect row, Point point)
        {
            return !row.IsEmpty && row.Width > 0 && row.Height > 0 && list.Contains(point.X, point.Y) &&
                row.Contains(point.X, point.Y) && point.X < row.Right && point.Y < row.Bottom;
        }

        private static bool ValidLeaf(string name)
        {
            if (string.IsNullOrEmpty(name) || name.Length > 255 || name.EndsWith(".", StringComparison.Ordinal) ||
                name.EndsWith(" ", StringComparison.Ordinal) || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) return false;
            string device = name.Split('.')[0].TrimEnd().ToUpperInvariant();
            return device != "CON" && device != "NUL" && device != "PRN" && device != "AUX" &&
                device != "CONIN$" && device != "CONOUT$" && !(device.Length == 4 &&
                (device.StartsWith("COM", StringComparison.Ordinal) || device.StartsWith("LPT", StringComparison.Ordinal)) &&
                "0123456789¹²³".IndexOf(device[3]) >= 0);
        }

        internal static string CheckedFullPath(string value, string expectedName)
        {
            if (string.IsNullOrEmpty(value) || value.Length >= 32767 || value.IndexOf('\u2026') >= 0) return null;
            string path = CommonPickerSelection.CanonicalPath(value);
            if (path == null) return null;
            string leaf = Path.GetFileName(path);
            if (!ValidLeaf(leaf) || (!string.Equals(leaf,expectedName,StringComparison.Ordinal) &&
                !string.Equals(path,expectedName,StringComparison.Ordinal))) return null;
            return path;
        }

        // Read columns by header and in their current display order. A hidden
        // Path column must never turn a size, date or unrelated string into a path.
        internal static string FromColumns(string rowName, IList<string> headers, IList<string> cells)
        {
            if (string.IsNullOrEmpty(rowName) || headers.Count != cells.Count) return null;
            string parent = null, full = null, name = null;
            for (int i = 0; i < headers.Count; i++)
            {
                switch ((headers[i] ?? "").Trim().ToUpperInvariant())
                {
                    case "NAME": case "FILE NAME": case "FILENAME": case "名称": case "文件名":
                    case "名稱": case "檔名": case "文件名称": case "檔案名稱":
                        if (name != null) return null;
                        name = cells[i]; break;
                    case "PATH": case "FOLDER PATH": case "DIRECTORY": case "路径": case "路徑":
                    case "所在路径": case "目录": case "文件夹路径": case "資料夾路徑":
                        if (parent != null) return null;
                        parent = cells[i]; break;
                    case "FULL PATH": case "FULL PATH AND NAME": case "完整路径": case "完整路徑":
                    case "全路径": case "完整文件名":
                        if (full != null) return null;
                        full = cells[i]; break;
                }
            }
            if (name == null) name = rowName;
            if (!string.Equals(rowName,name,StringComparison.Ordinal) &&
                !string.Equals(rowName,full,StringComparison.Ordinal)) return null;
            if (full != null && CheckedFullPath(full,name) == null) return null;
            if (parent == null) return CheckedFullPath(full ?? name, name);
            string directory = CommonPickerSelection.CanonicalPath(parent);
            if (directory == null || !ValidLeaf(name)) return null;
            string candidate = CheckedFullPath(directory.TrimEnd('\\') + "\\" + name, name);
            return full == null || string.Equals(candidate,full,StringComparison.Ordinal) ? candidate : null;
        }

        private static List<string> Children(AutomationElement parent, out UiaRect firstCell)
        {
            firstCell = UiaRect.Empty;
            var walker = TreeWalker.RawViewWalker;
            var values = new List<string>();
            for (var cell = walker.GetFirstChild(parent); cell != null; cell = walker.GetNextSibling(cell))
            {
                if (values.Count == 64) return null;
                if (values.Count == 0) firstCell = cell.Current.BoundingRectangle;
                values.Add(cell.Current.Name);
            }
            return values;
        }

        private static string DirectPath(PreviewTarget target, AutomationElement row, string name)
        {
            string absolute = CheckedFullPath(name, name);
            if (absolute != null) return absolute;
            IntPtr header = FindWindowEx(target.ShellView, IntPtr.Zero, "SysHeader32", null);
            if (header != IntPtr.Zero && Native.OwnedBy(header, target.SearchPid) && Native.IsWindowVisible(header))
            {
                UiaRect ignored;
                var cells = Children(row, out target.HitNameCellBounds);
                if (cells == null) return null;
                if (cells.Count != 0)
                {
                    var titles = Children(AutomationElement.FromHandle(header), out ignored);
                    if (titles == null || cells.Count != titles.Count) return null;
                    var path = FromColumns(name, titles, cells);
                    if (path != null) return path;
                    // Never override conflicting visible path evidence with the focus window.
                    foreach (string text in cells)
                        if (CommonPickerSelection.CanonicalPath(text) != null) return null;
                }
            }
            string statusPath = StatusPath(target, name);
            if (statusPath != null) return statusPath;
            // Everything 1.5 also exposes the focused path when Path is hidden.
            // Accept it only for the focused, singly selected row of this window.
            if (!row.Current.HasKeyboardFocus) return null;
            IntPtr focus = FindWindowEx(target.Foreground, IntPtr.Zero, "EVERYTHING_RESULT_LIST_FOCUS", null);
            if (focus == IntPtr.Zero || !Native.OwnedBy(focus,target.SearchPid)) return null;
            var buffer = new StringBuilder(32768);
            IntPtr length;
            if (GetText(focus, 0x000D, new IntPtr(buffer.Capacity), buffer, 0x22, 80, out length) == IntPtr.Zero ||
                length.ToInt64() <= 0 || length.ToInt64() >= buffer.Capacity - 1) return null;
            return CheckedFullPath(buffer.ToString(),name);
        }

        // The pre-1.4 owner-drawn list exposes the name and selection but no
        // subitems. Its first status pane can expose the selected absolute path.
        private static string StatusPath(PreviewTarget target, string name)
        {
            IntPtr bar = FindWindowEx(target.Foreground, IntPtr.Zero, "msctls_statusbar32", null);
            if (bar == IntPtr.Zero || !Native.OwnedBy(bar,target.SearchPid) || !Native.IsWindowVisible(bar)) return null;
            var pane = TreeWalker.RawViewWalker.GetFirstChild(AutomationElement.FromHandle(bar));
            if (pane == null || pane.Current.IsOffscreen) return null;
            return CheckedFullPath(pane.Current.Name, name);
        }

        internal static string Read(PreviewTarget target, out SelectionIssue issue)
        {
            issue = SelectionIssue.ViewPending;
            if (target.Search == SearchSource.None || !Native.OwnedBy(target.Foreground,target.SearchPid) ||
                !Native.OwnedBy(target.ShellView,target.SearchPid) || !Native.IsWindowVisible(target.ShellView) ||
                Native.GetAncestor(target.ShellView,2) != target.Foreground) return null;
            if (Native.HasTextInputFocus(target.Foreground,target.ShellView))
            { issue = SelectionIssue.Editing; return null; }

            var list = AutomationElement.FromHandle(target.ShellView);
            object pattern;
            if (list == null || list.Current.ProcessId != target.SearchPid ||
                !list.TryGetCurrentPattern(SelectionPattern.Pattern,out pattern)) return null;
            // Avoid materializing thousands of selected rows in a native list.
            if (Native.ClassName(target.ShellView).Equals("SysListView32",IgnoreCase))
            {
                IntPtr count;
                if (ListMessage(target.ShellView,0x1032,IntPtr.Zero,IntPtr.Zero,0x22,80,out count) == IntPtr.Zero) return null;
                if (count.ToInt64() > 1) { issue = SelectionIssue.Multiple; return null; }
            }
            var selected = ((SelectionPattern)pattern).Current.GetSelection();
            if (selected.Length != 1)
            { issue = selected.Length > 1 ? SelectionIssue.Multiple : SelectionIssue.SelectionPending; return null; }
            var row = selected[0];
            var current = row.Current;
            var bounds = current.BoundingRectangle;
            if (current.ProcessId != target.SearchPid || current.IsOffscreen ||
                (current.ControlType != ControlType.DataItem && current.ControlType != ControlType.ListItem) ||
                !AtPoint(list.Current.BoundingRectangle, bounds, target.Point))
            { issue = SelectionIssue.SelectionPending; return null; }

            string name = current.Name;
            string path = DirectPath(target,row,name);
            if (path == null) { issue = SelectionIssue.SearchPathUnavailable; return null; }
            if (target.SearchPath != null && !string.Equals(path,target.SearchPath,StringComparison.Ordinal))
            { issue = SelectionIssue.SearchRowChanged; return null; }
            if (row.Current.Name != name || !AtPoint(list.Current.BoundingRectangle,row.Current.BoundingRectangle,target.Point))
            { issue = SelectionIssue.SearchRowChanged; return null; }

            target.SearchBounds = bounds;
            target.SearchPath = path;
            target.SelectedDisplayName = Path.GetFileName(path);
            target.ImageAnchor = PeekImageAnchor.FromHit(bounds,UiaRect.Empty,target.HitNameCellBounds,target.ShellView);
            issue = SelectionIssue.None;
            return path;
        }

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr FindWindowEx(IntPtr parent, IntPtr after, string type, string title);
        [DllImport("user32.dll", EntryPoint = "SendMessageTimeoutW", CharSet = CharSet.Unicode)]
        private static extern IntPtr GetText(IntPtr window, int message, IntPtr size, StringBuilder text,
            uint flags, uint timeout, out IntPtr result);
        [DllImport("user32.dll", EntryPoint = "SendMessageTimeoutW")]
        private static extern IntPtr ListMessage(IntPtr window, int message, IntPtr w, IntPtr l,
            uint flags, uint timeout, out IntPtr result);
    }
}
