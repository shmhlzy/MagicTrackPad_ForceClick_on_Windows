using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.IO.Compression;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Controls;
using System.Windows.Media.Imaging;

namespace TrackpadForceClick
{
    internal static partial class LocalPreviewChecks
    {
        internal static int RunNetwork()
        {
            Check(PickerRowMetadata.FormatSize(9L << 29, false) != PickerRowMetadata.FormatSize(1L << 29, false),
                "StrFormatByteSizeW preserves the high bytes above 4 GiB");
            var dispatcher = PreviewSta.Draw(CancellationToken.None, ct => System.Windows.Threading.Dispatcher.CurrentDispatcher);
            Check(dispatcher.HasShutdownFinished, "drawing STA shuts down its dispatcher before returning");
            Check(PreviewNetwork.IsRemote(@"\\test.invalid\share\sample.pptx") &&
                PreviewNetwork.IsRemote(@"\\?\UNC\test.invalid\share\sample.pdf") &&
                !PreviewNetwork.IsRemote(@"\\.\pipe\preview"), "network paths exclude Windows device names");
            Check(PreviewNetwork.Issue(53) == LocalPreviewIssue.NetworkUnavailable &&
                PreviewNetwork.Issue(121) == LocalPreviewIssue.NetworkTimeout &&
                PreviewNetwork.Issue(5) == LocalPreviewIssue.NetworkUnreadable,
                "SMB unavailability, a timeout and access denied are distinct");

            using (var slots = new SemaphoreSlim(1))
            using (var started = new ManualResetEventSlim(false))
            using (var finish = new ManualResetEventSlim(false))
            {
                var pending = PreviewNetwork.ReadAsync(slots, token => {
                    started.Set();
                    finish.Wait();
                    return true;
                }, CancellationToken.None, 250);
                try
                {
                    Check(started.Wait(1500), "the blocking fixture started");
                    try { pending.GetAwaiter().GetResult(); throw new InvalidOperationException("Network read must time out when it makes no progress"); }
                    catch (TimeoutException) { }
                    Check(slots.CurrentCount == 0, "the blocked worker keeps its slot after timing out");
                    try
                    {
                        PreviewNetwork.ReadAsync(slots, token => true, CancellationToken.None).GetAwaiter().GetResult();
                        throw new InvalidOperationException("a saturated network queue must decline new work");
                    }
                    catch (LocalPreviewReadException ex)
                    { Check(ex.Issue == LocalPreviewIssue.NetworkBusy, "network pool saturation has a visible issue"); }
                }
                finally { finish.Set(); }
                Check(SpinWait.SpinUntil(() => slots.CurrentCount == 1, 1500), "a released network worker restores capacity");
            }

            using (var slots = new SemaphoreSlim(1))
            using (var fixtures = new Fixtures())
            {
                var watch = Stopwatch.StartNew();
                int read = PreviewNetwork.ReadAsync(slots, token => {
                    int count = 0;
                    using (var file = PreviewNetwork.OpenRead(fixtures.Text, FileShare.Read))
                    {
                        for (int i = 0; i < 14; i++)
                        {
                            token.ThrowIfCancellationRequested();
                            Thread.Sleep(60);
                            file.Position = 0;
                            if (file.ReadByte() >= 0) count++;
                        }
                    }
                    return count;
                }, CancellationToken.None, 600).GetAwaiter().GetResult();
                Check(read == 14 && watch.ElapsedMilliseconds > 600, "progress keeps a slow read alive past the idle budget");
            }
            using (var limit = new SemaphoreSlim(1, 1))
            {
                try
                {
                    PreviewNetwork.ReadAsync(limit, ct => {
                        for (int i = 0; i < 150 && !ct.IsCancellationRequested; i++) { PreviewNetwork.Progress(); Thread.Sleep(10); }
                        return false;
                    }, CancellationToken.None, totalMs: 80).GetAwaiter().GetResult();
                    throw new InvalidOperationException("Network deadline was ignored");
                }
                catch (TimeoutException) { Check(limit.Wait(2000), "total timeout cancels a reader even while it reports progress"); }
            }
            return 10;
        }

        internal static void WriteNetworkFixtures(string directory)
        {
            Directory.CreateDirectory(directory);
            using (var fixtures = new Fixtures())
            {
                File.Copy(fixtures.Text, Path.Combine(directory, "sample.csv"));
                File.Copy(fixtures.Pdf, Path.Combine(directory, "sample.pdf"));
                string slides = Path.Combine(directory, "large.pptx");
                string source = NewPowerPointFixture();
                try { File.Copy(source, slides); }
                finally { File.Delete(source); }
                using (var file = File.Open(slides, FileMode.Open, FileAccess.ReadWrite))
                using (var zip = new ZipArchive(file, ZipArchiveMode.Update))
                using (var padding = zip.CreateEntry("ppt/media/fixture-padding.bin", CompressionLevel.NoCompression).Open())
                {
                    byte[] data = new byte[1024 * 1024];
                    var random = new Random(240);
                    for (int i = 0; i < 50; i++)
                    {
                        random.NextBytes(data);
                        padding.Write(data, 0, data.Length);
                    }
                }
            }
        }

        internal static void RunNetworkSmoke(string directory, string state, string alternate = null)
        {
            Check(PreviewNetwork.IsRemote(directory), "the fixture uses a Windows SMB path or mapped drive");
            var area = System.Windows.Forms.Screen.PrimaryScreen.WorkingArea;
            var anchor = new Rectangle(area.Left + 150, area.Top + 150, 48, 48);
            string path = Path.Combine(directory, "sample.csv");
            if (state != "online")
            {
                Check(state == "unavailable" || state == "missing", "known network test state");
                // Explorer may still have a row and its original filesystem identity.
                var cached = ShellPreviewItem.FromShellMetadata("sample.csv", path, path, false);
                string notice = state == "unavailable" ? "网络位置当前不可用" : "无法读取网络文件";
                CheckSession(path, anchor, root => Find<TextBlock>(root, text => text.Text == notice) != null, cached);
                if (state == "unavailable")
                {
                    SelectionIssue unavailable;
                    string location = "search-ms:query=sample&crumb=location:" + Uri.EscapeDataString(directory);
                    Check(PickerSearchSelection.FindItem(location, null, "sample.csv", null, out unavailable) == null &&
                        unavailable == SelectionIssue.NetworkUnavailable, "a cached name-only network search reports the failed share");
                }
                Console.WriteLine("SMB {0} preview showed the expected notice.", state);
                return;
            }

            SelectionIssue issue;
            var item = CommonPickerSelection.FindUniqueItem(directory, "sample.csv", "sample.csv", out issue);
            Check(item != null && issue == SelectionIssue.None, "picker resolves a real file in the SMB directory (" + issue + ")");
            CommonPickerSmoke.RunNetworkDialog(path);
            if (alternate != null)
            {
                string search = "search-ms:query=sample&crumb=location:" + Uri.EscapeDataString(directory);
                item = PickerSearchSelection.FindItem(search, alternate, "sample.csv", null, out issue, Path.Combine(alternate, "sample.csv"));
                Check(item != null && issue == SelectionIssue.None, "search reconciles real UNC and mapped paths (" + issue + ")");
                Check(PickerSearchSelection.FindItem(search, null, "sample.csv", null, out issue) == null &&
                    issue == SelectionIssue.PickerSearchUnresolved, "a connected share is not recursively scanned for a name-only result");
            }
            CheckSession(path, anchor, root => Find<TextBox>(root, text => text.Text.Contains(Marker)) != null);
            CheckPdfSession(Path.Combine(directory, "sample.pdf"), anchor);
            string slides = Path.Combine(directory, "large.pptx");
            Check(new FileInfo(slides).Length >= 50000000, "the real SMB PowerPoint fixture exceeds 50 MB");
            CheckSession(slides, anchor, root => Find<System.Windows.Controls.Image>(root, image =>
                image.Name == "PowerPointSlideArtwork" && BitmapIs(image.Source as BitmapSource, true)) != null);
            Console.WriteLine("SMB online preview passed in a native picker and for text, two PDF pages and a rendered 50 MiB PowerPoint.");
        }

        internal static void RunNetworkIsolationSmoke()
        {
            using (var fixtures = new Fixtures())
            using (var started = new CountdownEvent(2))
            using (var release = new ManualResetEventSlim(false))
            {
                Func<CancellationToken, LocalPreviewContent> stalled = token => {
                    started.Signal();
                    release.Wait();
                    return null;
                };
                Task<LocalPreviewContent> first = PreviewSession.ReadNetworkContent(stalled, CancellationToken.None);
                Task<LocalPreviewContent> second = PreviewSession.ReadNetworkContent(stalled, CancellationToken.None);
                try
                {
                    Check(started.Wait(2000), "both network content slots are occupied");
                    var area = System.Windows.Forms.Screen.PrimaryScreen.WorkingArea;
                    var anchor = new Rectangle(area.Left + 150, area.Top + 150, 48, 48);
                    CheckSession(fixtures.Text, anchor, root => Find<TextBox>(root, text => text.Text.Contains(Marker)) != null);
                    Check(!first.IsCompleted && !second.IsCompleted, "the local preview loads while both network reads are blocked");
                }
                finally { release.Set(); Task.WaitAll(first, second); }
            }
            Console.WriteLine("Local preview rendered with both remote content slots deliberately blocked.");
        }

        internal static void ReadSlowNetworkFixture(string path)
        {
            Check(PreviewNetwork.IsRemote(path), "the throttled reader uses an actual SMB path");
            long bytes = 0;
            var elapsed = Stopwatch.StartNew();
            PreviewSession.ReadNetworkContent(token => {
                using (var file = PreviewNetwork.OpenRead(path, FileShare.Read))
                {
                    byte[] buffer = new byte[1024 * 1024];
                    int read;
                    while ((read = file.Read(buffer, 0, buffer.Length)) != 0)
                    {
                        token.ThrowIfCancellationRequested();
                        bytes += read;
                        Thread.Sleep(330);
                    }
                }
                return null;
            }, CancellationToken.None).GetAwaiter().GetResult();
            Check(bytes >= 50000000 && elapsed.ElapsedMilliseconds > PreviewNetwork.ReadIdleMs,
                "a progressing 50 MB SMB read outlives the inactivity deadline");
            Console.WriteLine("Paced SMB read completed: {0} bytes in {1:F1} seconds.", bytes, elapsed.Elapsed.TotalSeconds);
        }
    }
}
