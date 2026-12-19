using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Windows.Automation;

namespace TrackpadForceClick
{
    internal static class PickerSearchSelection
    {
        private const string SearchPrefix = "search-ms:";
        private const string ScopePrefix = "crumb=location:";
        private const string EncodedScopePrefix = "crumb=location%3a";
        private const string ThisPc = "::{20D04FE0-3AEA-1069-A2D8-08002B30309D}";
        private const int DirectoryLimit = 4096;
        private const int SearchScopeLimit = 32;

        private sealed class ScopeFolder
        {
            internal readonly string Path;
            internal readonly bool Recursive, Excluded;

            internal ScopeFolder(string path, bool recursive, bool excluded)
            { Path = path; Recursive = recursive; Excluded = excluded; }
        }

        internal static bool IsSearchLocation(string location)
        {
            return location != null && location.StartsWith(SearchPrefix, StringComparison.OrdinalIgnoreCase);
        }

        internal static string ResultDirectory(AutomationElement row)
        {
            // A visible column can supply the parent for the hit row in any group.
            string parent = CommonPickerSelection.CanonicalPath(ShellSelection.ColumnValue(row, "System.ItemFolderPathDisplay")) ??
                NarrowResultDirectory(ShellSelection.ColumnValue(row, "System.ItemFolderPathDisplayNarrow"));
            if (parent != null) return parent;
            // "Name (C:\Parent)" may omit the extension, so only take the
            // parent and let Shell verify the actual name in that directory.
            string item = NarrowResultDirectory(ShellSelection.ColumnValue(row, "System.ItemPathDisplayNarrow"));
            return item == null ? null : Path.GetDirectoryName(item);
        }

        internal static string ResultPath(AutomationElement row, string parent)
        {
            string path = CommonPickerSelection.CanonicalPath(ShellSelection.ColumnValue(row, "System.ParsingPath")) ??
                CommonPickerSelection.CanonicalPath(ShellSelection.ColumnValue(row, "System.ItemPathDisplay"));
            if (path != null || parent == null) return path;
            string name = ShellSelection.ColumnValue(row, "System.FileName");
            if (string.IsNullOrEmpty(name) || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
                name.EndsWith(".", StringComparison.Ordinal) || name.EndsWith(" ", StringComparison.Ordinal)) return null;
            return CommonPickerSelection.CanonicalPath(Path.Combine(parent, name));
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
            ScopeFolder[] scopes = ReadScopes(location);
            if (scopes == null || scopes.Length != 1 || scopes[0].Excluded || scopes[0].Path == ThisPc) return null;
            recursive = scopes[0].Recursive;
            return scopes[0].Path;
        }

        private static ScopeFolder[] ReadScopes(string location)
        {
            if (!IsSearchLocation(location)) return null;
            var scopes = new List<ScopeFolder>();
            foreach (string parameter in location.Substring(SearchPrefix.Length).Split('&'))
            {
                int prefix = parameter.StartsWith(ScopePrefix, StringComparison.OrdinalIgnoreCase) ? ScopePrefix.Length :
                    parameter.StartsWith(EncodedScopePrefix, StringComparison.OrdinalIgnoreCase) ? EncodedScopePrefix.Length : 0;
                if (prefix == 0) continue;
                if (scopes.Count >= SearchScopeLimit) return null;
                string[] parts = parameter.Substring(prefix).Split(',');
                bool excluded = parts.Length > 1 && String.Equals(parts[1], "exclude", StringComparison.OrdinalIgnoreCase);
                if (parts.Length > 3 || (parts.Length > 1 && parts[1].Length != 0 && !excluded &&
                    !String.Equals(parts[1], "include", StringComparison.OrdinalIgnoreCase))) return null;
                bool recursive = true;
                if (parts.Length == 3)
                {
                    recursive = !String.Equals(parts[2], "nonrecursive", StringComparison.OrdinalIgnoreCase);
                    if (recursive && !String.Equals(parts[2], "recursive", StringComparison.OrdinalIgnoreCase)) return null;
                }
                string name;
                try { name = Uri.UnescapeDataString(parts[0]); }
                catch (UriFormatException) { return null; }
                if (string.Equals(name, ThisPc, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(name, "shell:" + ThisPc, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(name, "shell:MyComputerFolder", StringComparison.OrdinalIgnoreCase))
                {
                    if (excluded || !recursive) return null;
                    scopes.Add(new ScopeFolder(ThisPc, true, false));
                    continue;
                }
                string scope = CommonPickerSelection.CanonicalPath(name) ??
                    CommonPickerSelection.CanonicalPath(PickerShellLocation.ResolveParsingName(name));
                if (scope == null) return null;
                scopes.Add(new ScopeFolder(scope, recursive, excluded));
            }
            return scopes.ToArray();
        }

        internal static ShellPreviewItem FindItem(string location, string resultDirectory, string rowName, string nameColumn,
            out SelectionIssue issue, string resultPath = null, PickerRowMetadata metadata = null)
        {
            issue = SelectionIssue.PickerSearchUnresolved;
            if (!IsSearchLocation(location) || (String.IsNullOrEmpty(rowName) && String.IsNullOrEmpty(nameColumn))) return null;
            ScopeFolder[] scopes = ReadScopes(location);
            bool computer = scopes != null && scopes.Any(scope => scope.Path == ThisPc);
            ScopeFolder[] included = scopes == null ? new ScopeFolder[0] : scopes.Where(scope => !scope.Excluded && scope.Path != ThisPc).ToArray();
            ScopeFolder[] excluded = scopes == null ? new ScopeFolder[0] : scopes.Where(scope => scope.Excluded).ToArray();
            if (resultDirectory != null || resultPath != null)
            {
                if (PreviewNetwork.IsRemote(resultDirectory) || PreviewNetwork.IsRemote(resultPath))
                {
                    return CommonPickerSelection.ReadNetworkItem(token => {
                        token.ThrowIfCancellationRequested();
                        SelectionIssue result;
                        var item = FindKnownResult(included, excluded, resultDirectory, resultPath, rowName, nameColumn, out result);
                        return Tuple.Create(item, result);
                    }, out issue);
                }
                return FindKnownResult(included, excluded, resultDirectory, resultPath, rowName, nameColumn, out issue);
            }

            // A content row under This PC can expose only name and size. There
            // is no physical search root to walk. Ask the index for candidates.
            if (computer && included.Length == 0)
                return PickerSearchIndex.Find(rowName, nameColumn, metadata,
                    parent => IsLocalScope(parent) && !excluded.Any(scope => Within(parent, scope)), out issue);

            if (included.Length == 1 && PreviewNetwork.IsRemote(included[0].Path))
            {
                // One known network scope can explain a cached result from a
                // disconnected share without enumerating its descendants.
                return CommonPickerSelection.ReadNetworkItem(token => {
                        token.ThrowIfCancellationRequested();
                    var snapshot = PreviewFileAvailability.Read(included[0].Path, remote: true);
                    var result = snapshot.Issue == LocalPreviewIssue.None ? SelectionIssue.PickerSearchUnresolved :
                        CommonPickerSelection.NetworkSelectionIssue(snapshot.Issue);
                    return Tuple.Create<ShellPreviewItem, SelectionIssue>(null, result);
                }, out issue);
            }
            try
            {
                if (included.Length == 0 || included.Any(scope => !IsLocalScope(scope.Path)) || excluded.Any(scope => !scope.Recursive))
                    return null;
                var local = FindInScopes(included, excluded, rowName, nameColumn, metadata, out issue);
                if (local != null || metadata == null || issue == SelectionIssue.AmbiguousPickerItem ||
                    issue == SelectionIssue.Missing) return local;
                SelectionIssue indexIssue;
                var indexed = PickerSearchIndex.Find(rowName, nameColumn, metadata,
                    parent => IsLocalScope(parent) && included.Any(scope => Within(parent, scope)) &&
                        !excluded.Any(scope => Within(parent, scope)), out indexIssue, included.Select(scope => scope.Path).ToArray());
                if (indexed != null || indexIssue == SelectionIssue.AmbiguousPickerItem) issue = indexIssue;
                return indexed;
            }
            catch (IOException) { return null; }
            catch (UnauthorizedAccessException) { return null; }
            catch (System.Security.SecurityException) { return null; }
        }

        private static ShellPreviewItem FindKnownResult(ScopeFolder[] included, ScopeFolder[] excluded, string directory,
            string path, string rowName, string nameColumn, out SelectionIssue issue)
        {
            issue = SelectionIssue.PickerSearchUnresolved;
            var elapsed = Stopwatch.StartNew();
            // A displayed path can contain localized names at any depth, even
            // inside a drive-wide or virtual search with no physical root.
            if (!PreviewNetwork.IsReading)
            {
                string original = directory;
                if (directory != null && !Directory.Exists(directory))
                {
                    directory = ResolveFromDrive(directory, elapsed);
                    if (directory == null) return null;
                }
                if (path != null)
                {
                    string parent = Path.GetDirectoryName(path);
                    if (parent == null) return null;
                    if (original != null && string.Equals(parent, original, StringComparison.OrdinalIgnoreCase))
                        parent = directory;
                    else if (!Directory.Exists(parent))
                        parent = ResolveFromDrive(parent, elapsed);
                    if (parent == null) return null;
                    path = Path.Combine(parent, Path.GetFileName(path));
                }
            }
            if (path != null)
            {
                string parent = Path.GetDirectoryName(path);
                if (parent != null && (included.Length == 0 || included.Any(scope => Within(parent, scope))) &&
                    !excluded.Any(scope => Within(parent, scope)) && (directory == null || Within(parent, new ScopeFolder(directory, false, false))))
                    return CommonPickerSelection.FindExactItem(path, rowName, nameColumn, out issue);
            }
            if (directory == null) return null;
            if (included.Length != 0 && !included.Any(scope => Within(directory, scope)))
            {
                string localized = null;
                foreach (ScopeFolder scope in included)
                {
                    string resolved = ResolveLocalizedDirectory(scope.Path, scope.Recursive, directory, elapsed);
                    if (resolved == null) continue;
                    if (localized != null && !String.Equals(localized, resolved, StringComparison.OrdinalIgnoreCase)) return null;
                    localized = resolved;
                }
                if (localized == null) return null;
                directory = localized;
            }
            if (excluded.Any(scope => Within(directory, scope))) return null;
            return CommonPickerSelection.FindUniqueItem(directory, rowName, nameColumn, out issue, elapsed);
        }

        private static string ResolveFromDrive(string display, Stopwatch elapsed)
        {
            if (!IsLocalScope(display)) return null;
            return ResolveLocalizedDirectory(Path.GetPathRoot(display), true, display, elapsed);
        }

        private static bool Within(string path, ScopeFolder scope)
        {
            return IsInScope(path, scope.Path, scope.Recursive) ||
                (PreviewNetwork.IsReading && IsInScope(PreviewNetwork.UniversalPath(path),
                    PreviewNetwork.UniversalPath(scope.Path), scope.Recursive));
        }

        private static bool IsInScope(string path, string scope, bool recursive)
        {
            return String.Equals(path, scope, StringComparison.OrdinalIgnoreCase) ||
                (recursive && path.StartsWith(scope.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase));
        }

        private static bool IsLocalScope(string scope)
        {
            if (scope == null || PreviewNetwork.IsRemote(scope)) return false;
            try
            {
                DriveType drive = new DriveInfo(Path.GetPathRoot(scope)).DriveType;
                return drive == DriveType.Fixed || drive == DriveType.Removable || drive == DriveType.Ram;
            }
            catch (ArgumentException) { return false; }
            catch (IOException) { return false; }
            catch (UnauthorizedAccessException) { return false; }
            catch (NotSupportedException) { return false; }
            catch (System.Security.SecurityException) { return false; }
        }

        private static string ResolveLocalizedDirectory(string scope, bool recursive, string display, Stopwatch elapsed)
        {
            try
            {
                if (!IsLocalScope(scope) || !CanEnumeratePath(scope, path => elapsed.ElapsedMilliseconds < CommonPickerSelection.EnumerationBudgetMs
                    ? PreviewFileAvailability.Read(path) : PreviewFileAvailability.Indeterminate)) return null;
                string displayScope = CommonPickerSelection.CanonicalPath(PickerShellLocation.DirectoryDisplayPath(scope));
                if (displayScope == null || !IsInScope(display, displayScope, recursive))
                    displayScope = LocalizedDirectoryPath(scope, elapsed);
                if (displayScope == null || !IsInScope(display, displayScope, recursive)) return null;
                if (String.Equals(display, displayScope, StringComparison.OrdinalIgnoreCase)) return scope;

                // Match each localized child against the Shell entries in its proven parent.
                string parent = scope;
                foreach (string component in display.Substring(displayScope.TrimEnd('\\').Length + 1).Split('\\'))
                {
                    SelectionIssue issue;
                    var child = CommonPickerSelection.FindUniqueItem(parent, component, null, out issue, elapsed);
                    if (child == null || !child.Directory || !PreviewFileAvailability.CanEnumerateDirectory(PreviewFileAvailability.Read(child.FilePath)))
                        return null;
                    parent = child.FilePath;
                }
                return parent;
            }
            catch (IOException) { return null; }
            catch (UnauthorizedAccessException) { return null; }
            catch (System.Security.SecurityException) { return null; }
            catch (System.Runtime.InteropServices.COMException) { return null; }
        }

        private static string LocalizedDirectoryPath(string directory, Stopwatch elapsed)
        {
            // The Folder column can localize the ancestors as well as the final folder.
            string current = Path.GetPathRoot(directory);
            string display = current;
            foreach (string segment in directory.Substring(current.Length).Split(new[] { '\\' }, StringSplitOptions.RemoveEmptyEntries))
            {
                if (elapsed.ElapsedMilliseconds >= CommonPickerSelection.EnumerationBudgetMs) return null;
                current = Path.Combine(current, segment);
                string label = PickerShellLocation.DirectoryDisplayName(current);
                if (String.IsNullOrEmpty(label) || label.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) return null;
                display = Path.Combine(display, label);
            }
            return CommonPickerSelection.CanonicalPath(display);
        }

        private static ShellPreviewItem FindInScopes(ScopeFolder[] included, ScopeFolder[] excluded, string rowName,
            string nameColumn, PickerRowMetadata metadata, out SelectionIssue issue)
        {
            issue = SelectionIssue.PickerSearchUnresolved;
            var elapsed = Stopwatch.StartNew();
            int remaining = DirectoryLimit;
            ShellPreviewItem match = null;
            // Scan each configured root at most once. An overlapping recursive root
            // can prove the same hits without another enumeration of its children.
            var roots = included.GroupBy(scope => scope.Path, StringComparer.OrdinalIgnoreCase)
                .Select(group => group.OrderByDescending(scope => scope.Recursive).First()).ToArray();
            foreach (ScopeFolder root in roots)
            {
                if (excluded.Any(scope => Within(root.Path, scope)) || roots.Any(parent => parent != root &&
                    parent.Recursive && Within(root.Path, parent))) continue;
                var item = FindInScope(root.Path, root.Recursive, excluded, rowName, nameColumn, metadata, elapsed, ref remaining, out issue);
                if (issue != SelectionIssue.Missing && issue != SelectionIssue.None) return null;
                if (item == null) continue;
                if (match != null)
                {
                    issue = SelectionIssue.AmbiguousPickerItem;
                    return null;
                }
                match = item;
            }
            issue = match != null ? SelectionIssue.None : SelectionIssue.Missing;
            return match;
        }

        private static ShellPreviewItem FindInScope(string scope, bool recursive, ScopeFolder[] excluded, string rowName,
            string nameColumn, PickerRowMetadata metadata, Stopwatch elapsed, ref int remaining, out SelectionIssue issue)
        {
            issue = SelectionIssue.PickerSearchUnresolved;
            if (remaining-- <= 0)
            {
                issue = SelectionIssue.PickerSearchBudgetExceeded;
                return null;
            }
            if (!CanEnumeratePath(scope, path => elapsed.ElapsedMilliseconds < CommonPickerSelection.EnumerationBudgetMs
                ? PreviewFileAvailability.Read(path) : PreviewFileAvailability.Indeterminate))
            {
                if (elapsed.ElapsedMilliseconds >= CommonPickerSelection.EnumerationBudgetMs) issue = SelectionIssue.PickerSearchBudgetExceeded;
                return null;
            }
            var pending = new Stack<string>();
            var children = recursive ? new List<string>() : null;
            pending.Push(scope);
            ShellPreviewItem result = null;
            while (pending.Count != 0)
            {
                string directory = pending.Pop();
                if (elapsed.ElapsedMilliseconds >= CommonPickerSelection.EnumerationBudgetMs)
                {
                    issue = SelectionIssue.PickerSearchBudgetExceeded;
                    return null;
                }
                if (directory != scope && !PreviewFileAvailability.CanEnumerateDirectory(PreviewFileAvailability.Read(directory))) return null;
                if (children != null) children.Clear();
                SelectionIssue childIssue;
                var item = CommonPickerSelection.FindUniqueItem(directory, rowName, nameColumn, out childIssue,
                    elapsed, children, remaining, metadata);
                if (childIssue == SelectionIssue.PickerSearchBudgetExceeded || elapsed.ElapsedMilliseconds >= CommonPickerSelection.EnumerationBudgetMs)
                {
                    issue = SelectionIssue.PickerSearchBudgetExceeded;
                    return null;
                }
                if (childIssue == SelectionIssue.AmbiguousPickerItem || (item != null && result != null))
                {
                    issue = SelectionIssue.AmbiguousPickerItem;
                    return null;
                }
                if (item != null) result = item;
                else if (childIssue != SelectionIssue.Missing) return null;
                if (children == null) continue;
                foreach (string child in children)
                    if (!excluded.Any(s => Within(child, s))) { pending.Push(child); remaining--; }
            }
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
