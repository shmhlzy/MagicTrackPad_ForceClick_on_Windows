using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Windows.Automation;

namespace TrackpadForceClick
{
    internal static class PickerSearchSelection
    {
        private const string SearchPrefix = "search-ms:";
        private const string ScopePrefix = "crumb=location:";
        private const string EncodedScopePrefix = "crumb=location%3a";
        private const int DirectoryLimit = 1024;

        internal static bool IsSearchLocation(string location)
        {
            return location != null && location.StartsWith(SearchPrefix, StringComparison.OrdinalIgnoreCase);
        }

        internal static string ResultDirectory(AutomationElement row)
        {
            // A visible column can supply the parent for the hit row in any group.
            return CommonPickerSelection.CanonicalPath(ShellSelection.ColumnValue(row, "System.ItemFolderPathDisplay")) ??
                NarrowResultDirectory(ShellSelection.ColumnValue(row, "System.ItemFolderPathDisplayNarrow"));
        }

        internal static string NarrowResultDirectory(string display)
        {
            string path = CommonPickerSelection.CanonicalPath(display);
            if (path != null || string.IsNullOrEmpty(display) || display[display.Length - 1] != ')') return path;
            for (int at = display.IndexOf(" (", StringComparison.Ordinal); at > 0;
                at = display.IndexOf(" (", at + 2, StringComparison.Ordinal))
            {
                string leaf = display.Substring(0, at);
                if (leaf.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || leaf.EndsWith(".", StringComparison.Ordinal) ||
                    leaf.EndsWith(" ", StringComparison.Ordinal)) return null;
                string parent = CommonPickerSelection.CanonicalPath(display.Substring(at + 2, display.Length - at - 3));
                if (parent != null) return CommonPickerSelection.CanonicalPath(Path.Combine(parent, leaf));
            }
            return null;
        }

        internal static string SearchScope(string location, out bool recursive)
        {
            recursive = true;
            if (!IsSearchLocation(location)) return null;
            string scope = null;
            foreach (string parameter in location.Substring(SearchPrefix.Length).Split('&'))
            {
                int prefix = parameter.StartsWith(ScopePrefix, StringComparison.OrdinalIgnoreCase) ? ScopePrefix.Length :
                    parameter.StartsWith(EncodedScopePrefix, StringComparison.OrdinalIgnoreCase) ? EncodedScopePrefix.Length : 0;
                if (prefix == 0) continue;
                if (scope != null) return null;
                string[] parts = parameter.Substring(prefix).Split(',');
                if (parts.Length > 3 || (parts.Length > 1 && parts[1].Length != 0 &&
                    !String.Equals(parts[1], "include", StringComparison.OrdinalIgnoreCase))) return null;
                if (parts.Length == 3)
                {
                    recursive = !String.Equals(parts[2], "nonrecursive", StringComparison.OrdinalIgnoreCase);
                    if (recursive && !String.Equals(parts[2], "recursive", StringComparison.OrdinalIgnoreCase)) return null;
                }
                string name = Uri.UnescapeDataString(parts[0]);
                scope = CommonPickerSelection.CanonicalPath(name) ??
                    CommonPickerSelection.CanonicalPath(PickerShellLocation.ResolveParsingName(name));
                if (scope == null) return null;
            }
            return scope;
        }

        internal static ShellPreviewItem FindItem(string location, string resultDirectory, string rowName, string nameColumn,
            out SelectionIssue issue)
        {
            issue = SelectionIssue.PickerSearchUnresolved;
            if (!IsSearchLocation(location) || (String.IsNullOrEmpty(rowName) && String.IsNullOrEmpty(nameColumn))) return null;
            bool recursive;
            string scope = SearchScope(location, out recursive);
            if (resultDirectory != null)
            {
                if (scope != null && !String.Equals(resultDirectory, scope, StringComparison.OrdinalIgnoreCase) &&
                    (!recursive || !resultDirectory.StartsWith(scope.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase)))
                    return null;
                return CommonPickerSelection.FindUniqueItem(resultDirectory, rowName, nameColumn, out issue);
            }

            // Windows' default search view may omit the directory. Accept only a
            // unique Shell match after examining a complete, bounded local scope.
            if (scope == null || scope.StartsWith("\\\\", StringComparison.Ordinal)) return null;
            try
            {
                DriveType drive = new DriveInfo(Path.GetPathRoot(scope)).DriveType;
                if (drive != DriveType.Fixed && drive != DriveType.Removable && drive != DriveType.Ram) return null;
                return FindInScope(scope, recursive, rowName, nameColumn, out issue);
            }
            catch (IOException) { return null; }
            catch (UnauthorizedAccessException) { return null; }
            catch (System.Security.SecurityException) { return null; }
        }

        private static ShellPreviewItem FindInScope(string scope, bool recursive, string rowName, string nameColumn,
            out SelectionIssue issue)
        {
            issue = SelectionIssue.PickerSearchUnresolved;
            var elapsed = Stopwatch.StartNew();
            if (!CanEnumeratePath(scope, path => elapsed.ElapsedMilliseconds < CommonPickerSelection.EnumerationBudgetMs
                ? PreviewFileAvailability.Read(path) : PreviewFileAvailability.Indeterminate)) return null;
            var pending = new Stack<string>();
            pending.Push(scope);
            ShellPreviewItem result = null;
            int seen = 1;
            while (pending.Count != 0)
            {
                string directory = pending.Pop();
                if (elapsed.ElapsedMilliseconds >= CommonPickerSelection.EnumerationBudgetMs ||
                    (directory != scope && !PreviewFileAvailability.CanEnumerateDirectory(PreviewFileAvailability.Read(directory)))) return null;
                SelectionIssue childIssue;
                var item = CommonPickerSelection.FindUniqueItem(directory, rowName, nameColumn, out childIssue, elapsed);
                if (childIssue == SelectionIssue.AmbiguousPickerItem || (item != null && result != null))
                {
                    issue = SelectionIssue.AmbiguousPickerItem;
                    return null;
                }
                if (item != null) result = item;
                else if (childIssue != SelectionIssue.Missing) return null;
                if (!recursive) continue;

                foreach (string child in Directory.EnumerateDirectories(directory))
                {
                    if (seen >= DirectoryLimit || elapsed.ElapsedMilliseconds >= CommonPickerSelection.EnumerationBudgetMs)
                        return null;
                    pending.Push(child);
                    seen++;
                }
            }
            if (elapsed.ElapsedMilliseconds >= CommonPickerSelection.EnumerationBudgetMs) return null;
            issue = result == null ? SelectionIssue.Missing : SelectionIssue.None;
            return result;
        }

        internal static bool CanEnumeratePath(string directory, Func<string, PreviewFileAvailability> inspect)
        {
            var ancestors = new Stack<string>();
            for (string current = directory; current != null; current = Path.GetDirectoryName(current)) ancestors.Push(current);
            while (ancestors.Count != 0)
                if (!PreviewFileAvailability.CanEnumerateDirectory(inspect(ancestors.Pop()))) return false;
            return true;
        }
    }
}
