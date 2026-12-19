using System;
using System.Collections.Generic;
using System.Data.OleDb;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Automation;

namespace TrackpadForceClick
{
    // The same evidence is required for both directory and index candidates.
    internal sealed class PickerRowMetadata
    {
        private readonly string size, modified, created, folder;

        internal PickerRowMetadata(string size, string modified, string created = null, string folder = null)
        {
            this.size = size;
            this.modified = modified;
            this.created = created;
            this.folder = folder;
        }

        internal static PickerRowMetadata Read(AutomationElement row)
        {
            string size = ShellSelection.ColumnValue(row, "System.Size");
            string modified = ShellSelection.ColumnValue(row, "System.DateModified");
            string created = ShellSelection.ColumnValue(row, "System.DateCreated");
            string folder = ShellSelection.ColumnValue(row, "System.ItemFolderNameDisplay");
            if (string.IsNullOrWhiteSpace(size) && string.IsNullOrWhiteSpace(modified) &&
                string.IsNullOrWhiteSpace(created) && string.IsNullOrWhiteSpace(folder)) return null;
            return new PickerRowMetadata(size, modified, created, folder);
        }

        internal bool StillMatches(AutomationElement row)
        {
            return size == ShellSelection.ColumnValue(row, "System.Size") &&
                modified == ShellSelection.ColumnValue(row, "System.DateModified") &&
                created == ShellSelection.ColumnValue(row, "System.DateCreated") &&
                folder == ShellSelection.ColumnValue(row, "System.ItemFolderNameDisplay");
        }

        // An unreadable candidate cannot be discarded as a mismatch: it may
        // be the very row the user pressed. Never use it to prove uniqueness.
        internal bool? Matches(string path)
        {
            var file = PreviewFileAvailability.Read(path);
            if (!file.HasMetadata) return null;
            if (size != null)
            {
                if ((file.Attributes & FileAttributes.Directory) != 0) return false;
                string expected = CompactSize(size);
                // Two views can render the same length differently. Keep a
                // candidate if either representation matches the visible cell.
                if (expected != CompactSize(FormatSize(file.Length, false)) &&
                    expected != CompactSize(FormatSize(file.Length, true))) return false;
            }
            if ((modified != null && file.LastWriteTime == DateTime.MinValue) ||
                (created != null && file.CreationTime == DateTime.MinValue)) return null;
            if (modified != null && !SameMinute(modified, file.LastWriteTime)) return false;
            if (created != null && !SameMinute(created, file.CreationTime)) return false;
            if (folder != null)
            {
                string parent = Path.GetDirectoryName(path);
                if (parent == null) return null;
                if (string.Equals(folder, Path.GetFileName(parent), StringComparison.OrdinalIgnoreCase)) return true;
                string label = PickerShellLocation.DirectoryDisplayName(parent);
                if (string.IsNullOrEmpty(label)) return null;
                return string.Equals(folder, label, StringComparison.OrdinalIgnoreCase);
            }
            return size != null || modified != null || created != null;
        }

        private static bool SameMinute(string text, DateTime actual)
        {
            DateTime displayed;
            return CommonPickerSelection.TryParseCloudDate(text, out displayed) &&
                actual.Ticks / TimeSpan.TicksPerMinute == displayed.Ticks / TimeSpan.TicksPerMinute;
        }

        internal static string FormatSize(long length, bool wholeKilobytes)
        {
            var formatted = new StringBuilder(80);
            if (wholeKilobytes) StrFormatKBSize(length, formatted, formatted.Capacity);
            else StrFormatByteSize(length, formatted, formatted.Capacity);
            return formatted.ToString();
        }

        private static string CompactSize(string value)
        {
            var result = new StringBuilder();
            foreach (char c in value)
                if (!char.IsWhiteSpace(c) && char.GetUnicodeCategory(c) != UnicodeCategory.Format)
                    result.Append(char.ToUpperInvariant(c));
            return result.ToString();
        }

        [DllImport("shlwapi.dll", EntryPoint = "StrFormatByteSizeW", CharSet = CharSet.Unicode, ExactSpelling = true)]
        private static extern IntPtr StrFormatByteSize(long bytes, StringBuilder output, int length);
        [DllImport("shlwapi.dll", EntryPoint = "StrFormatKBSizeW", CharSet = CharSet.Unicode, ExactSpelling = true)]
        private static extern IntPtr StrFormatKBSize(long bytes, StringBuilder output, int length);
    }

    internal static class PickerSearchIndex
    {
        private const int CandidateLimit = 32, LookupWaitMs = 650;
        private static readonly SemaphoreSlim LookupSlot = new SemaphoreSlim(2, 2);

        internal static ShellPreviewItem Find(string rowName, string nameColumn, PickerRowMetadata metadata,
            Func<string, bool> inScope, out SelectionIssue issue, string[] folders = null)
        {
            issue = SelectionIssue.PickerSearchUnresolved;
            string name = string.IsNullOrWhiteSpace(nameColumn) ? rowName : nameColumn;
            if (metadata == null || string.IsNullOrWhiteSpace(name) || name.Length > 255 ||
                name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || !LookupSlot.Wait(0)) return null;

            // The Windows Search provider can take longer than the command
            // timeout to open. Keep its slot until that operation really exits.
            var caller = PreviewPreparation.ActiveToken;
            var deadline = Stopwatch.StartNew();
            var lookup = Task.Run(delegate {
                try { return Lookup(name, folders, caller, deadline); }
                catch (Exception ex) { Debug.WriteLine(ex); return null; }
                finally { LookupSlot.Release(); }
            });
            if (!lookup.Wait(LookupWaitMs,caller) || lookup.Result == null) return null;
            return Confirm(lookup.Result, rowName, nameColumn, metadata, inScope, out issue);
        }

        private static List<string> Lookup(string name, string[] folders, CancellationToken caller, Stopwatch deadline)
        {
            // Windows Search SQL string literals escape a quote by doubling it.
            // No expression or query text from search-ms is included in the SQL.
            string quoted = "'" + name.Replace("'", "''") + "'";
            var results = new List<string>();
            using (var connection = new OleDbConnection("Provider=Search.CollatorDSO.1;Extended Properties=\"Application=Windows\";"))
            using (var command = connection.CreateCommand())
            {
                if(caller.IsCancellationRequested || deadline.ElapsedMilliseconds>=LookupWaitMs) return null;
                connection.Open();
                if(caller.IsCancellationRequested || deadline.ElapsedMilliseconds>=LookupWaitMs) return null;
                command.CommandTimeout = 1;
                command.CommandText = "SELECT TOP " + (CandidateLimit + 1).ToString(CultureInfo.InvariantCulture) +
                    " System.ItemUrl FROM SYSTEMINDEX WHERE (System.FileName = " + quoted +
                    " OR System.ItemNameDisplay = " + quoted + ")";
                if (folders != null && folders.Length != 0)
                {
                    var scopes = Array.ConvertAll(folders, folder => "SCOPE = 'file:" +
                        folder.Replace('\\', '/').Replace("'", "''") + "'");
                    command.CommandText += " AND (" + string.Join(" OR ", scopes) + ")";
                }
                using (var rows = command.ExecuteReader())
                {
                    int rowsRead = 0;
                    while (rows.Read())
                    {
                        // TOP applies before filtering. Even a non-file row
                        // can hide another candidate beyond the result limit.
                        if (caller.IsCancellationRequested || deadline.ElapsedMilliseconds>=LookupWaitMs || ++rowsRead > CandidateLimit) return null;
                        string url = rows.GetValue(0) as string;
                        if (string.IsNullOrEmpty(url)) return null;
                        if (!url.StartsWith("file:", StringComparison.OrdinalIgnoreCase)) continue;
                        // The index returns file:C:/... with literal file-name
                        // characters. Do not reinterpret a literal %23 as '#'.
                        string path = url.Substring(5);
                        if (path.StartsWith("///", StringComparison.Ordinal)) path = path.Substring(3);
                        string canonical = CommonPickerSelection.CanonicalPath(path.Replace('/', '\\'));
                        if (canonical == null) return null;
                        results.Add(canonical);
                    }
                }
            }
            return results;
        }

        internal static ShellPreviewItem Confirm(IEnumerable<string> paths, string rowName, string nameColumn,
            PickerRowMetadata metadata, Func<string, bool> inScope, out SelectionIssue issue)
        {
            issue = SelectionIssue.PickerSearchUnresolved;
            var clock = Stopwatch.StartNew();
            ShellPreviewItem match = null;
            foreach (string path in paths)
            {
                string parent = Path.GetDirectoryName(path);
                if (parent == null || !inScope(parent)) continue;
                if (!PickerSearchSelection.CanEnumeratePath(parent, directory =>
                    clock.ElapsedMilliseconds < CommonPickerSelection.EnumerationBudgetMs
                        ? PreviewFileAvailability.Read(directory) : PreviewFileAvailability.Indeterminate)) return null;
                bool? agrees = metadata.Matches(path);
                if (!agrees.HasValue) return null;
                if (!agrees.Value) continue;
                SelectionIssue ignored;
                var item = CommonPickerSelection.FindExactItem(path, rowName, nameColumn, out ignored);
                if (item == null) return null;
                if (match != null && !string.Equals(match.FilePath, item.FilePath, StringComparison.Ordinal))
                {
                    issue = SelectionIssue.AmbiguousPickerItem;
                    return null;
                }
                match = item;
            }
            if (clock.ElapsedMilliseconds >= CommonPickerSelection.EnumerationBudgetMs) return null;
            if (match != null) issue = SelectionIssue.None;
            return match;
        }

    }
}
