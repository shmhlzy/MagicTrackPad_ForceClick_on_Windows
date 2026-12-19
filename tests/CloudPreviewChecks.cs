using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Threading;
using System.Windows.Controls;
using Screen = System.Windows.Forms.Screen;

namespace TrackpadForceClick
{
    internal static partial class LocalPreviewChecks
    {
        internal static int RunCloudMetadata()
        {
            string executable = typeof(LocalPreviewChecks).Assembly.Location;
            PreviewFileAvailability file = PreviewFileAvailability.Read(executable);
            Check(file.State == CloudAvailability.Available && file.HasMetadata && file.Length == new FileInfo(executable).Length,
                "a real local file returns available and its actual metadata");
            Check(PreviewFileAvailability.Read(executable, FileAttributes.Archive).State == CloudAvailability.Available,
                "already known ordinary attributes are sufficient");
            Check(PreviewFileAvailability.Read(executable + ".missing").State == CloudAvailability.Unknown,
                "missing metadata cannot authorize body reads");

            var snapshot = new PreviewFileAvailability(CloudAvailability.CloudOnly, FileAttributes.Offline,
                16384, new DateTime(2026, 12, 1), true, true);
            // This path does not exist. The metadata presenter must be able to work with the snapshot alone.
            var details = LocalPreviewContent.ReadCloudDetails(executable + ".missing.pptx", snapshot, CancellationToken.None);
            Check(details.Kind == LocalPreviewKind.Details && details.Issue == LocalPreviewIssue.CloudOnly &&
                details.Icon != null && !PeekFallback.AllowsContent(details.Issue) && details.PageImage == null, "cloud-only details do not need a readable file");
            Check(details.Details.Any(row => row.Key == "大小" && row.Value == LocalPreviewContent.FormatSize(16384)) &&
                details.Details.Any(row => row.Key == "修改日期" && row.Value == snapshot.LastWriteTime.ToString("yyyy/MM/dd HH:mm:ss")),
                "file size and modification time come from the metadata snapshot");

            const FileAttributes recall = (FileAttributes)0x00400000;
            const uint cloudTag = 0x9000401a, symbolicLink = 0xa000000c;
            Check(PreviewFileAvailability.ClassifyEntry((FileAttributes)0x40000, 0, 0) == CloudAvailability.CloudOnly &&
                PreviewFileAvailability.ClassifyEntry(FileAttributes.ReparsePoint, symbolicLink, 0) == CloudAvailability.Unknown,
                "directory entry recall and symbolic links block body reads");
            Check(PreviewFileAvailability.SettingsMissing(2) && PreviewFileAvailability.SettingsMissing(18) &&
                !PreviewFileAvailability.SettingsMissing(5), "only missing folder settings are safe to ignore");
            Check(PreviewFileAvailability.Classify(FileAttributes.ReparsePoint, cloudTag, 0x09) == CloudAvailability.Available,
                "a fully cached cloud placeholder is readable");
            Check(PreviewFileAvailability.Classify(FileAttributes.ReparsePoint | recall, cloudTag, 0x39) == CloudAvailability.Incomplete &&
                PreviewFileAvailability.Classify(FileAttributes.ReparsePoint, symbolicLink, 0) == CloudAvailability.Available,
                "recall flags block reads without treating ordinary links as cloud-only");
            Check(PreviewFileAvailability.Classify(FileAttributes.ReparsePoint, cloudTag, 0x11) == CloudAvailability.Unknown,
                "provider verification by itself does not establish a missing download");
            FileAttributes taggedDirectory = FileAttributes.Directory | FileAttributes.ReparsePoint;
            var availableDirectory = new PreviewFileAvailability(CloudAvailability.Available, FileAttributes.Directory, 0, DateTime.MinValue, true);
            var availableCloud = new PreviewFileAvailability(CloudAvailability.Available, taggedDirectory, 0, DateTime.MinValue, true, true);
            var link = new PreviewFileAvailability(CloudAvailability.Available, taggedDirectory, 0, DateTime.MinValue, true);
            var onDemand = new PreviewFileAvailability(CloudAvailability.Incomplete, taggedDirectory | recall, 0, DateTime.MinValue, true, true);
            Check(PreviewFileAvailability.CanEnumerateDirectory(availableCloud) && !PreviewFileAvailability.CanEnumerateDirectory(onDemand),
                "the picker can list a local Cloud Files directory while content awaiting recall stays out of the scan");
            var visited = new List<string>();
            Check(!PickerSearchSelection.CanEnumeratePath(@"C:\Fixture\Mount\Child", path => {
                    visited.Add(path);
                    return path.EndsWith(@"\Mount", StringComparison.Ordinal) ? link : availableDirectory;
                }) && visited.SequenceEqual(new[] { @"C:\", @"C:\Fixture", @"C:\Fixture\Mount" }),
                "search verifies ancestors top down and never looks inside a directory redirection");
            bool exists;
            Check(PreviewFileAvailability.CanInspectFolderSettings(executable + ".missing.ini", out exists) && !exists,
                "a missing configuration file is different from an unavailable one");
            Check(!PreviewFileAvailability.CanInspectFolderSettings(Path.GetDirectoryName(executable), out exists) && exists,
                "a directory replacing folder configuration cannot be opened as an INI file");
            return 14;
        }

        internal static void CloudSmoke(string root)
        {
            var area = Screen.PrimaryScreen.WorkingArea;
            var anchor = new Rectangle(area.Left + 50, area.Top + 55, 48, 42);
            foreach (string name in new[] { "cloud-only.png", "cloud-only.pptx", "cloud-only.zip", "partial.pdf", "cloud-folder" })
                CheckCloudWindow(Path.Combine(root, name), anchor, name == "cloud-folder");

            string resident = Path.Combine(root, "resident.txt");
            PreviewFileAvailability snapshot = PreviewFileAvailability.Read(resident);
            Check(snapshot.State == CloudAvailability.Available,
                "the fully resident fixture is distinguishable from the unavailable fixtures");
            CheckSession(resident, anchor, rootView => Find<TextBox>(rootView,
                node => node.Text.Contains("TrackpadForceClick resident control")) != null,
                item: ShellPreviewItem.FromShellMetadata("resident.txt", resident, resident, false));
            Console.WriteLine("Cloud preview smoke passed: PNG, PPTX, ZIP, partial PDF, folder and fully resident text.");
        }

        private static void CheckCloudWindow(string path, Rectangle anchor, bool directory)
        {
            var snapshot = PreviewFileAvailability.Read(path);
            bool cloudOnly = Path.GetFileName(path).StartsWith("cloud-only.", StringComparison.Ordinal);
            Check((snapshot.IsCloudPlaceholder || directory) && (cloudOnly ? snapshot.State == CloudAvailability.CloudOnly :
                snapshot.State == CloudAvailability.Incomplete || (directory && snapshot.State == CloudAvailability.CloudOnly)),
                "cloud state detected for " + Path.GetFileName(path));
            string notice = snapshot.State == CloudAvailability.CloudOnly ? "文件仅存在于云端" : "文件内容尚未完整下载";
            var item = ShellPreviewItem.FromShellMetadata(Path.GetFileName(path), path, path, directory);
            int opening = 0;
            var session = Resolve(path, anchor, delegate { opening++; }, item,
                Path.Combine(Path.GetTempPath(), "unused-online-preview.exe"));
            try
            {
                IntPtr original = WaitForLocalWindow(session);
                PumpUntil(delegate { return Find<TextBlock>(Root(original), text =>
                    text.Name == "PreviewIssueText" && text.Text == notice && text.IsVisible) != null; },
                    4000, "show metadata notice for " + Path.GetFileName(path));
                Check(session.KeepAfterRelease(), "cloud details can be retained");
                var root = Root(original);
                Check(Find<System.Windows.Controls.Image>(root, image => image.Name == "PreviewDetailArtwork" && image.Source != null) != null &&
                    Find<TextBlock>(root, text => text.Text == "修改日期") != null, "show type art and file metadata without a content preview");
                if (!directory) Check(Find<TextBlock>(root, text => text.Text == LocalPreviewContent.FormatSize(snapshot.Length)) != null,
                    "show the logical file size without reading the content");
                var peek = Find<Button>(root, button => button.Name == "OpenInPeekButton");
                Check(peek != null && !peek.IsVisible && session.WindowHandle == original && opening == 1 && session.ProcessId == 0,
                    "a cloud file stays in one internal window with no Peek action");
                session.Close();
                PumpUntil(delegate { return !Native.IsWindowVisible(original); }, 1700, "cloud details close in place");
            }
            finally { session.Close(); }
        }
    }
}
