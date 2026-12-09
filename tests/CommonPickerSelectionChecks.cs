using System;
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

            Assert(PickerShellLocation.ResolveParsingName("shell:Desktop") == PickerShellLocation.DesktopNamespace,
                "The Desktop Shell identity must retain the aggregate view.");
            Assert(PickerShellLocation.ResolveParsingName("shell:::{F874310E-B6B7-47DC-BC84-B9E6B38F5903}") == null,
                "The virtual Home view is not a backing filesystem directory.");
            Assert(PickerShellLocation.ResolveParsingName("search-ms:query=report") == null,
                "Search identities must not be interpreted as direct folder children.");
            Assert(PickerShellLocation.ResolveParsingName("Desktop") == null,
                "An uncorroborated display caption must not be parsed as a native identity.");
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

                File.WriteAllText(settingsPath, "[LocalizedFileNames]\r\nAnother.ext=Custom caption\r\n", System.Text.Encoding.Unicode);
                var customized = CommonPickerSelection.FindUniqueItem(directory, Path.GetFileName(filePath), null, out issue);
                Assert(customized != null && String.Equals(customized.FilePath, filePath, StringComparison.OrdinalIgnoreCase),
                    "A directory with per-child localized captions must retain the full Shell fallback.");
            }
            finally
            {
                File.Delete(filePath);
                File.Delete(linkPath);
                File.Delete(settingsPath);
                if (Directory.Exists(sameCaptionFolder)) Directory.Delete(sameCaptionFolder);
                if (Directory.Exists(folderPath)) Directory.Delete(folderPath);
                Directory.Delete(directory);
            }
            return 29;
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
