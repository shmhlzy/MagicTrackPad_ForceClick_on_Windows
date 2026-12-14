using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;

namespace TrackpadForceClick
{
    internal static class CommonPickerSelectionChecks
    {
        internal static int Run()
        {
            CheckAddress(@"地址: E:\实际目录\文件", @"E:\实际目录\文件");
            CheckAddress(@"Address: C:\", @"C:\");
            CheckAddress("Adresse：\u00A0C:\\Fixture Folder", @"C:\Fixture Folder");
            CheckAddress(@"\\server\share\folder", @"\\server\share\folder");
            CheckAddress(@"Address: \server\share\folder", null);
            CheckAddress(@"地址: 此电脑", null);
            CheckAddress(@"Address: MTP USB Device\Internal Storage", null);
            CheckAddress(@"Address: search-ms:query=x&crumb=location:C:\fixtures", null);
            CheckAddress(@"Address: C:relative", null);
            CheckAddress(@"Address: C:\fixtures\test:stream", null);
            CheckAddress(@"Address: C:\fixtures\..\different", null);
            CheckAddress(@"Address: \\?\C:\fixtures", null);

            Assert(PickerShellLocation.AddressMatches("Documents", false, "Documents") &&
                !PickerShellLocation.AddressMatches("Documents", true, "Documents"),
                "Only personal Documents can match the shared English address alias.");
            // On a localized system neither personal caption may be in English.
            string documents = PickerShellLocation.ResolveCaption("Documents");
            string shared = PickerShellLocation.ResolveParsingName("shell:Common Documents");
            Assert(documents == null || !string.Equals(documents, shared, StringComparison.OrdinalIgnoreCase),
                "Documents must not resolve to the public folder through its address alias.");
            Assert(PickerShellLocation.ResolveParsingName("shell:Desktop") == PickerShellLocation.DesktopNamespace,
                "The Desktop Shell identity must retain the aggregate view.");
            Assert(PickerShellLocation.ResolveParsingName("shell:::{F874310E-B6B7-47DC-BC84-B9E6B38F5903}") == null,
                "The virtual Home view is not a backing filesystem directory.");
            Assert(PickerShellLocation.ResolveParsingName("search-ms:query=report") == null,
                "Search identities must not be interpreted as direct folder children.");
            Assert(PickerShellLocation.ResolveParsingName("Desktop") == null,
                "An uncorroborated display caption must not be parsed as a native identity.");
            Assert(CommonPickerSelection.SearchScopeMatches(" 在 桌面 中搜索", "桌面") &&
                CommonPickerSelection.SearchScopeMatches("Search Documents", "Documents"),
                "Search scope hints can corroborate a localized folder at the start or end of the hint.");
            Assert(!CommonPickerSelection.SearchScopeMatches("在 旧桌面 中搜索", "桌面") &&
                !CommonPickerSelection.SearchScopeMatches("Search Documents2", "Documents") &&
                !CommonPickerSelection.SearchScopeMatches(null, "Desktop"),
                "An absent or different scope must not confirm a restored location.");
            var displayTime = new DateTime(2026, 8, 17, 14, 39, 0);
            DateTime actualTime;
            Assert(CommonPickerSelection.TryParseCloudDate("\u200e" + displayTime.ToString("g", CultureInfo.CurrentCulture), out actualTime) &&
                actualTime == displayTime, "The Windows cell date must retain local time after removing direction markers.");
            Assert(!CommonPickerSelection.TryParseCloudDate("14:39", out actualTime),
                "A time without a date cannot corroborate the backing item.");
            var datedRows = new[] {
                new PickerCloudEntry("First Item", displayTime),
                new PickerCloudEntry("Second Item", displayTime.AddMinutes(1))
            };
            Assert(PickerShellLocation.MatchesCloudEntries(datedRows, name => name == "First Item" ?
                displayTime.AddSeconds(15) : displayTime.AddMinutes(1).AddSeconds(11)),
                "Two named observations can corroborate the same minute-level file metadata.");
            Assert(!PickerShellLocation.MatchesCloudEntries(datedRows, name => displayTime),
                "A same-name child with a different modification minute must reject the candidate root.");
            var repeatedRows = new[] { datedRows[0], new PickerCloudEntry("first item", displayTime) };
            Assert(!PickerShellLocation.MatchesCloudEntries(repeatedRows, name => displayTime),
                "Duplicate accessible entries cannot count as two cloud observations.");

            string directory = Path.Combine(Path.GetTempPath(), "TrackpadPickerChecks-" + Guid.NewGuid().ToString("N"));
            string filePath = Path.Combine(directory, "Trackpad Picker Fixture.txt");
            string folderPath = Path.Combine(directory, "Trackpad Picker Folder");
            string linkPath = Path.Combine(directory, "Trackpad Picker Collision.lnk");
            string sameCaptionFolder = Path.Combine(directory, "Trackpad Picker Collision");
            string settingsPath = Path.Combine(directory, "desktop.ini");
            string searchPath = Path.Combine(folderPath, "Trackpad Picker Search Result.txt");
            string duplicatePath = Path.Combine(directory, Path.GetFileName(searchPath));
            Directory.CreateDirectory(directory);
            try
            {
                File.WriteAllText(filePath, "Synthetic picker fixture");
                Directory.CreateDirectory(folderPath);
                SelectionIssue issue;
                var file = CommonPickerSelection.FindUniqueItem(directory, Path.GetFileName(filePath), null, out issue);
                Assert(file != null && String.Equals(file.FilePath, filePath, StringComparison.OrdinalIgnoreCase) &&
                    !file.Directory && issue == SelectionIssue.None,
                    "The resolver must return the exact native file even when caption extension settings vary.");
                var folder = CommonPickerSelection.FindUniqueItem(directory, Path.GetFileName(folderPath), null, out issue);
                Assert(folder != null && String.Equals(folder.FilePath, folderPath, StringComparison.OrdinalIgnoreCase) &&
                    folder.Directory && issue == SelectionIssue.None,
                    "The resolver must return the exact native directory.");
                var ambiguous = CommonPickerSelection.FindUniqueItem(directory, Path.GetFileName(filePath),
                    Path.GetFileName(folderPath), out issue);
                Assert(ambiguous == null && issue == SelectionIssue.AmbiguousPickerItem,
                    "Conflicting row and Name-column captions cannot choose between two entries.");
                var missing = CommonPickerSelection.FindUniqueItem(directory, "missing.txt", null, out issue);
                Assert(missing == null && issue == SelectionIssue.Missing,
                    "The resolver must reject an item it cannot verify in the current directory.");
                var virtualMatch = CommonPickerSelection.FindUniqueItem("shell:Downloads", Path.GetFileName(filePath), null, out issue);
                Assert(virtualMatch == null && issue == SelectionIssue.NotFileSystem,
                    "Shell namespace aliases cannot stand in for a physical directory.");

                var children = new List<string>();
                var searchedFile = CommonPickerSelection.FindUniqueItem(directory, Path.GetFileName(filePath), null,
                    out issue, Stopwatch.StartNew(), children, 1);
                Assert(searchedFile != null && issue == SelectionIssue.None && children.Count == 1 &&
                    String.Equals(children[0], folderPath, StringComparison.OrdinalIgnoreCase),
                    "A search collects the actual subdirectories during its item lookup.");
                children.Clear();
                searchedFile = CommonPickerSelection.FindUniqueItem(directory, Path.GetFileName(filePath), null,
                    out issue, Stopwatch.StartNew(), children, 0);
                Assert(searchedFile == null && issue == SelectionIssue.PickerSearchBudgetExceeded && children.Count == 0,
                    "An incomplete subtree cannot justify using an apparent match.");

                File.WriteAllText(linkPath, "");
                var shortcut = CommonPickerSelection.FindUniqueItem(directory, Path.GetFileName(linkPath), null, out issue);
                Assert(shortcut != null && String.Equals(shortcut.FilePath, linkPath, StringComparison.OrdinalIgnoreCase),
                    "A file whose extension is often hidden must still have its exact path.");
                Directory.CreateDirectory(sameCaptionFolder);
                string caption = Path.GetFileName(sameCaptionFolder);
                var collision = CommonPickerSelection.FindUniqueItem(directory, caption, null, out issue);
                bool hiddenExtension = String.Equals(shortcut.DisplayName, caption, StringComparison.OrdinalIgnoreCase);
                Assert(hiddenExtension ? collision == null && issue == SelectionIssue.AmbiguousPickerItem :
                    collision != null && String.Equals(collision.FilePath, sameCaptionFolder, StringComparison.OrdinalIgnoreCase),
                    "A hidden extension must not make a file indistinguishable from a folder.");

                File.WriteAllText(searchPath, "Nested search fixture");
                string scopeUri = "search-ms:query=trackpad&crumb=location:" + Uri.EscapeDataString(directory);
                string encodedParent = @"C:\Fixtures, More & Space";
                bool recursive;
                Assert(PickerSearchSelection.SearchScope("search-ms:displayname=Results&crumb=location:" +
                    Uri.EscapeDataString(encodedParent) + ",include,recursive", out recursive) == encodedParent && recursive,
                    "Search scope decodes its folder without treating an escaped comma or ampersand as syntax.");
                Assert(PickerSearchSelection.SearchScope(scopeUri + ",include,nonrecursive", out recursive) == directory && !recursive,
                    "An explicitly nonrecursive scope must not look in descendant folders.");
                Assert(PickerSearchSelection.SearchScope(scopeUri.Replace("crumb=location:", "crumb=location%3A"), out recursive) == directory,
                    "Windows can escape the separator of a location crumb.");
                Assert(PickerSearchSelection.NarrowResultDirectory(@"Reports (2026) (C:\Parent (work))") == @"C:\Parent (work)\Reports (2026)" &&
                    PickerSearchSelection.NarrowResultDirectory("Reports (relative)") == null,
                    "a compact location must contain an absolute parent and a valid child name");
                Assert(PickerSearchSelection.SearchScope(scopeUri + "&crumb=location:" + Uri.EscapeDataString(folderPath), out recursive) == null &&
                    PickerSearchSelection.SearchScope(scopeUri + ",exclude,recursive", out recursive) == null,
                    "The single-root parser does not report an include for multiple roots or an exclusion alone.");
                Assert(PickerSearchSelection.SearchScope("search-ms:query=" + Uri.EscapeDataString("&crumb=location:" + directory), out recursive) == null,
                    "A path inside the query text provides no independent search scope.");

                string resultName = Path.GetFileName(searchPath);
                var result = PickerSearchSelection.FindItem(scopeUri, null, resultName, null, out issue);
                Assert(result != null && String.Equals(result.FilePath, searchPath, StringComparison.OrdinalIgnoreCase) && issue == SelectionIssue.None,
                    "A unique nested search result has its own path even if the picker exposes no location column. Status: " + issue);
                result = PickerSearchSelection.FindItem(scopeUri + ",,nonrecursive", null, resultName, null, out issue);
                Assert(result == null && issue == SelectionIssue.Missing, "A nested item outside the verified search scope must be excluded.");
                File.WriteAllText(duplicatePath, "Same name in a different folder");
                result = PickerSearchSelection.FindItem(scopeUri, null, resultName, null, out issue);
                Assert(result == null && issue == SelectionIssue.AmbiguousPickerItem,
                    "Two same-name results with no row location must be treated as ambiguous.");
                result = PickerSearchSelection.FindItem(scopeUri, folderPath, resultName, null, out issue);
                Assert(result != null && String.Equals(result.FilePath, searchPath, StringComparison.OrdinalIgnoreCase) && issue == SelectionIssue.None,
                    "The actual row folder makes a result with a duplicate name unambiguous.");
                result = PickerSearchSelection.FindItem(scopeUri + ",,nonrecursive", folderPath, resultName, null, out issue);
                Assert(result == null && issue == SelectionIssue.PickerSearchUnresolved,
                    "A row location conflicting with the active scope must be rejected.");

                const string computer = "search-ms:query=test&crumb=location:::{20D04FE0-3AEA-1069-A2D8-08002B30309D}";
                Assert(PickerSearchSelection.FindItem(computer, null, resultName, null, out issue) == null &&
                    issue == SelectionIssue.PickerSearchUnresolved, "This PC cannot confirm a file by name alone.");
                DateTime modified = new DateTime(2026, 10, 18, 11, 28, 0);
                File.SetLastWriteTime(searchPath, modified);
                File.SetLastWriteTime(duplicatePath, modified.AddMinutes(-1));
                var evidence = new PickerRowMetadata(null, modified.ToString("g", CultureInfo.CurrentCulture));
                string[] hits = { duplicatePath, searchPath };
                result = PickerSearchSelection.FindItem(scopeUri, null, resultName, null, out issue, metadata: evidence);
                Assert(result != null && string.Equals(result.FilePath, searchPath, StringComparison.OrdinalIgnoreCase),
                    "A later match by modification time wins even when another directory yielded the name first.");
                var earlier = new PickerRowMetadata(null, modified.AddMinutes(-1).ToString("g", CultureInfo.CurrentCulture));
                result = PickerSearchSelection.FindItem(scopeUri, null, resultName, null, out issue, metadata: earlier);
                Assert(result != null && string.Equals(result.FilePath, duplicatePath, StringComparison.OrdinalIgnoreCase),
                    "The other row must resolve to its own file. Status: " + issue);
                result = PickerSearchIndex.Confirm(hits, resultName, null, evidence, parent => true, out issue);
                Assert(result != null && string.Equals(result.FilePath, searchPath, StringComparison.OrdinalIgnoreCase),
                    "A matching modified date corroborates one exact result.");
                File.SetLastWriteTime(duplicatePath, modified.AddSeconds(42));
                Assert(PickerSearchSelection.FindItem(scopeUri, null, resultName, null, out issue, metadata: evidence) == null &&
                    issue == SelectionIssue.AmbiguousPickerItem, "Different seconds are indistinguishable when only minutes are shown.");
                var rounded = new PickerRowMetadata(PickerRowMetadata.FormatSize(1, true), null);
                Assert(PickerSearchSelection.FindItem(scopeUri, null, resultName, null, out issue, metadata: rounded) == null &&
                    issue == SelectionIssue.AmbiguousPickerItem, "Two small files that round up to 1 KB remain ambiguous.");
                File.SetCreationTime(searchPath, modified.AddHours(-2));
                File.SetCreationTime(duplicatePath, modified.AddHours(-1));
                var created = new PickerRowMetadata(null, null, modified.AddHours(-2).ToString("g", CultureInfo.CurrentCulture));
                result = PickerSearchSelection.FindItem(scopeUri, null, resultName, null, out issue, metadata: created);
                Assert(result != null && string.Equals(result.FilePath, searchPath, StringComparison.OrdinalIgnoreCase),
                    "Creation time can distinguish a copy with the same modified time.");
                var leaf = new PickerRowMetadata(null, null, folder: Path.GetFileName(folderPath));
                result = PickerSearchSelection.FindItem(scopeUri, null, resultName, null, out issue, metadata: leaf);
                Assert(result != null && string.Equals(result.FilePath, searchPath, StringComparison.OrdinalIgnoreCase),
                    "A parent folder caption resolves only inside the active search.");
                result = PickerSearchIndex.Confirm(hits, resultName, null, leaf, parent => true, out issue);
                Assert(result != null && string.Equals(result.FilePath, searchPath, StringComparison.OrdinalIgnoreCase),
                    "Index candidates use the same parent-folder test.");
                var contradiction = new PickerRowMetadata(null, modified.AddMinutes(-1).ToString("g", CultureInfo.CurrentCulture),
                    folder: Path.GetFileName(folderPath));
                Assert(PickerSearchSelection.FindItem(scopeUri, null, resultName, null, out issue, metadata: contradiction) == null,
                    "A matching parent caption cannot override a conflicting modified time.");
                Assert(PickerSearchIndex.Confirm(hits, resultName, null, evidence, parent => true, out issue) == null &&
                    issue == SelectionIssue.AmbiguousPickerItem, "Equal name and displayed minute must not select an arbitrary file.");
                Assert(PickerSearchIndex.Confirm(hits, resultName, null, evidence, parent => parent == folderPath, out issue) != null &&
                    issue == SelectionIssue.None, "An out-of-scope candidate is ineligible.");
                Assert(PickerSearchIndex.Confirm(new[] { searchPath, Path.Combine(directory, "stale", resultName) },
                    resultName, null, evidence, parent => true, out issue) == null,
                    "An unverified stale candidate must not make the other file appear unique.");

                string twoRoots = scopeUri + ",,nonrecursive&crumb=location:" + Uri.EscapeDataString(folderPath);
                result = PickerSearchSelection.FindItem(twoRoots, null, resultName, null, out issue, metadata: created);
                Assert(result != null && string.Equals(result.FilePath, searchPath, StringComparison.OrdinalIgnoreCase),
                    "Apply the same checks across separate roots.");
                result = PickerSearchSelection.FindItem(twoRoots, null, resultName, null, out issue);
                Assert(result == null && issue == SelectionIssue.AmbiguousPickerItem,
                    "A search over two roots must still reject identical result captions.");
                result = PickerSearchSelection.FindItem(twoRoots, folderPath, resultName, null, out issue, searchPath);
                Assert(result != null && String.Equals(result.FilePath, searchPath, StringComparison.OrdinalIgnoreCase) && issue == SelectionIssue.None,
                    "An exact verified row path disambiguates a multi-root search. Status: " + issue);
                string excludedDuplicate = Path.Combine(sameCaptionFolder, resultName);
                string withoutDuplicateBranch = scopeUri + "&crumb=location:" +
                    Uri.EscapeDataString(sameCaptionFolder) + ",exclude,recursive";
                File.Move(duplicatePath, excludedDuplicate);
                try
                {
                    result = PickerSearchSelection.FindItem(withoutDuplicateBranch, null, resultName, null, out issue);
                    Assert(result != null && String.Equals(result.FilePath, searchPath, StringComparison.OrdinalIgnoreCase),
                        "An excluded branch cannot make a result in the included scope ambiguous.");
                    result = PickerSearchSelection.FindItem(withoutDuplicateBranch, sameCaptionFolder, resultName, null,
                        out issue, excludedDuplicate);
                    Assert(result == null && issue == SelectionIssue.PickerSearchUnresolved,
                        "An exact row path outside the active scopes is refused.");
                }
                finally { File.Move(excludedDuplicate, duplicatePath); }

                File.WriteAllText(settingsPath, "[LocalizedFileNames]\r\nAnother.ext=Custom caption\r\n", System.Text.Encoding.Unicode);
                result = PickerSearchSelection.FindItem(scopeUri, null, resultName, null, out issue, metadata: created);
                Assert(result != null && string.Equals(result.FilePath, searchPath, StringComparison.OrdinalIgnoreCase),
                    "A custom folder cannot bypass the candidate checks.");
                var customized = CommonPickerSelection.FindUniqueItem(directory, Path.GetFileName(filePath), null, out issue);
                Assert(customized != null && String.Equals(customized.FilePath, filePath, StringComparison.OrdinalIgnoreCase),
                    "A directory with per-child localized captions must retain the full Shell fallback.");
                children.Clear();
                customized = CommonPickerSelection.FindUniqueItem(directory, Path.GetFileName(filePath), null,
                    out issue, Stopwatch.StartNew(), children, 2);
                Assert(customized != null && issue == SelectionIssue.None && children.Count == 2,
                    "The customized Shell lookup still collects physical children with their own names.");
            }
            finally
            {
                File.Delete(searchPath);
                File.Delete(duplicatePath);
                File.Delete(filePath);
                File.Delete(linkPath);
                File.Delete(settingsPath);
                if (Directory.Exists(sameCaptionFolder)) Directory.Delete(sameCaptionFolder);
                if (Directory.Exists(folderPath)) Directory.Delete(folderPath);
                Directory.Delete(directory);
            }
            return 66;
        }

        private static void CheckAddress(string text, string expected)
        {
            Assert(String.Equals(CommonPickerSelection.ParseAddress(text), expected, StringComparison.Ordinal),
                "Unexpected picker directory resolution for '" + text + "'.");
        }

        private static void Assert(bool result, string failure)
        {
            if (!result) throw new InvalidOperationException(failure);
        }
    }
}
