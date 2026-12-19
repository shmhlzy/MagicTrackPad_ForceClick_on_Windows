using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32;

namespace TrackpadForceClick
{
    internal static class PreviewNetwork
    {
        internal const int LookupWaitMs = 1400, MetadataWaitMs = 2500, ReadIdleMs = 15000, TotalReadMs = 90000;
        private static readonly AsyncLocal<ReadActivity> currentRead = new AsyncLocal<ReadActivity>();

        internal static bool IsReading { get { return currentRead.Value != null; } }

        internal static bool IsNetworkIssue(LocalPreviewIssue issue)
        {
            return issue >= LocalPreviewIssue.NetworkUnavailable && issue <= LocalPreviewIssue.NetworkBusy;
        }

        internal static bool IsRemote(string path)
        {
            if (string.IsNullOrEmpty(path)) return false;
            if (path.IndexOf('/')>=0) path=path.Replace('/','\\');
            if (path.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase) ||
                path.StartsWith(@"\\.\UNC\", StringComparison.OrdinalIgnoreCase) ||
                path.StartsWith(@"\\?\GLOBALROOT\Device\Mup\",StringComparison.OrdinalIgnoreCase) ||
                path.StartsWith(@"\\?\GLOBALROOT\Device\LanmanRedirector\",StringComparison.OrdinalIgnoreCase)) return true;
            if (path.StartsWith(@"\\?\", StringComparison.Ordinal) && path.Length >= 7 && path[5] == ':') path = path.Substring(4);
            if (path.StartsWith(@"\\", StringComparison.Ordinal))
                return !path.StartsWith(@"\\?\", StringComparison.Ordinal) && !path.StartsWith(@"\\.\", StringComparison.Ordinal);
            if (path.Length < 3 || path[1] != ':' || path[2] != '\\') return false;
            uint kind = GetDriveType(path.Substring(0, 3));
            if (kind == 4) return true;
            if (kind != 0 && kind != 1) return false;
            // A remembered but disconnected mapping can have no drive root.
            try
            {
                using (var key = Registry.CurrentUser.OpenSubKey(@"Network\" + char.ToUpperInvariant(path[0])))
                {
                    string remote = key == null ? null : key.GetValue("RemotePath") as string;
                    return remote != null && remote.StartsWith(@"\\", StringComparison.Ordinal);
                }
            }
            catch (UnauthorizedAccessException) { return false; }
            catch (System.Security.SecurityException) { return false; }
        }

        internal static string UniversalPath(string path)
        {
            if (string.IsNullOrEmpty(path) || path.Length < 3 || path[1] != ':' || !IsRemote(path)) return path;
            var remote = new StringBuilder(512);
            int size = remote.Capacity;
            int result = WNetGetConnection(path.Substring(0, 2), remote, ref size);
            if (result == 234 && size > remote.Capacity && size <= 32768)
            {
                remote = new StringBuilder(size);
                result = WNetGetConnection(path.Substring(0, 2), remote, ref size);
            }
            if (result != 0) return path;
            return CommonPickerSelection.CanonicalPath(remote.ToString().TrimEnd('\\') + path.Substring(2).Replace('/','\\')) ?? path;
        }

        internal static LocalPreviewIssue Issue(int error)
        {
            switch (error)
            {
                case 121: case 1460:
                    return LocalPreviewIssue.NetworkTimeout;
                case 51: case 53: case 54: case 55: case 58: case 59: case 64: case 67:
                case 1201: case 1203: case 1222: case 1231: case 1232: case 1236: case 2250: case 4350:
                    return LocalPreviewIssue.NetworkUnavailable;
                default:
                    return LocalPreviewIssue.NetworkUnreadable;
            }
        }

        internal static LocalPreviewIssue Issue(Exception error)
        {
            var preview = error as LocalPreviewReadException;
            if (preview != null && preview.Issue != LocalPreviewIssue.Unreadable) return preview.Issue;
            if (error is TimeoutException) return LocalPreviewIssue.NetworkTimeout;
            var native = error as Win32Exception;
            return Issue(native != null ? native.NativeErrorCode : error.HResult & 0xffff);
        }

        // Keep a timed-out call's slot until the provider actually returns. A new
        // remote request cannot create an unbounded number of blocked threads.
        internal static async Task<T> ReadAsync<T>(SemaphoreSlim slots, Func<CancellationToken, T> read,
            CancellationToken token, int idleMs = ReadIdleMs, bool sta = false, int totalMs = TotalReadMs)
        {
            token.ThrowIfCancellationRequested();
            if (!slots.Wait(0))
                throw new LocalPreviewReadException(LocalPreviewIssue.NetworkBusy, "网络预览仍在等待先前的读取");
            var elapsed = totalMs >= 0 ? Stopwatch.StartNew() : null;
            var source = CancellationTokenSource.CreateLinkedTokenSource(token);
            CancellationToken workerToken = source.Token;
            var activity = new ReadActivity { Token=workerToken };
            var completion = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
            Action run = delegate {
                try { completion.TrySetResult(Invoke(read, workerToken, activity, slots)); }
                catch (OperationCanceledException) { completion.TrySetCanceled(); }
                catch (Exception ex) { completion.TrySetException(ex); }
            };
            try
            {
                if (sta)
                {
                    var thread = new Thread(delegate() { run(); }) { IsBackground = true, Name = "TrackpadForceClick.NetworkPicker" };
                    thread.SetApartmentState(ApartmentState.STA);
                    thread.Start();
                }
                else StartWorker(run);
            }
            catch
            {
                slots.Release();
                source.Dispose();
                throw;
            }

            try
            {
                while (!completion.Task.IsCompleted)
                {
                    int remaining = idleMs - activity.IdleMilliseconds;
                    if (elapsed != null) remaining = Math.Min(remaining, totalMs - (int)elapsed.ElapsedMilliseconds);
                    if (remaining <= 0) throw new TimeoutException("网络文件读取超时");
                    using (var delay = CancellationTokenSource.CreateLinkedTokenSource(token))
                    {
                        try { await Task.WhenAny(completion.Task, Task.Delay(remaining, delay.Token)).ConfigureAwait(false); }
                        finally { delay.Cancel(); }
                    }
                    token.ThrowIfCancellationRequested();
                }
                return await completion.Task.ConfigureAwait(false);
            }
            finally
            {
                if (!completion.Task.IsCompleted) source.Cancel();
                DisposeWhenFinished(completion.Task, source);
            }
        }

        private static void StartWorker(Action run) { Task.Run(run); }

        private static T Invoke<T>(Func<CancellationToken, T> read, CancellationToken token, ReadActivity activity, SemaphoreSlim slots)
        {
            var prior = currentRead.Value;
            currentRead.Value = activity;
            try { token.ThrowIfCancellationRequested(); return read(token); }
            finally { currentRead.Value = prior; slots.Release(); }
        }

        private static void DisposeWhenFinished(Task task, CancellationTokenSource source)
        {
            task.ContinueWith(done => {
                if (done.IsFaulted) done.Exception.Handle(error => true);
                source.Dispose();
            }, TaskScheduler.Default);
        }

        internal static void Progress()
        {
            var activity = currentRead.Value;
            if (activity != null) activity.Touch();
        }

        internal static IDisposable WatchProcess(Process process)
        {
            var activity = currentRead.Value;
            if (activity == null) return null;
            long previous = 0;
            return new ProcessMonitor(new Timer(delegate {
                try
                {
                    IoCounters counters;
                    if (process.HasExited || !GetProcessIoCounters(process.Handle, out counters)) return;
                    long bytes = (long)counters.ReadTransferCount;
                    if (Interlocked.Exchange(ref previous, bytes) < bytes) activity.Touch();
                }
                catch (InvalidOperationException) { }
                catch (Win32Exception) { }
            }, null, 250, 250));
        }

        private sealed class ProcessMonitor : IDisposable
        {
            private readonly Timer timer;
            internal ProcessMonitor(Timer timer) { this.timer = timer; }
            public void Dispose()
            {
                using (var drained = new ManualResetEvent(false))
                    if (timer.Dispose(drained)) drained.WaitOne();
            }
        }

        internal static FileStream OpenRead(string path, FileShare share)
        {
            var activity = currentRead.Value;
            if (activity == null) return new FileStream(path, FileMode.Open, FileAccess.Read, share);
            return new TrackingStream(path, share, activity);
        }

        internal static void CheckSelectionCancellation()
        {
            PreviewPreparation.ActiveToken.ThrowIfCancellationRequested();
            var activity = currentRead.Value;
            if (activity!=null) activity.Token.ThrowIfCancellationRequested();
        }

        private sealed class ReadActivity
        {
            internal CancellationToken Token;
            private long last = Stopwatch.GetTimestamp();
            internal void Touch() { Interlocked.Exchange(ref last, Stopwatch.GetTimestamp()); }
            internal int IdleMilliseconds
            {
                get { return (int)Math.Max(0, (Stopwatch.GetTimestamp() - Interlocked.Read(ref last)) * 1000 / Stopwatch.Frequency); }
            }
        }

        private sealed class TrackingStream : FileStream
        {
            private readonly ReadActivity activity;
            internal TrackingStream(string path, FileShare share, ReadActivity activity)
                : base(path, FileMode.Open, FileAccess.Read, share)
            { this.activity = activity; activity.Touch(); }

            public override int Read(byte[] buffer, int offset, int count)
            {
                int read = base.Read(buffer, offset, count);
                if (read > 0) activity.Touch();
                return read;
            }

            public override int ReadByte()
            {
                int read = base.ReadByte();
                if (read >= 0) activity.Touch();
                return read;
            }
        }

        [DllImport("kernel32.dll", EntryPoint = "GetDriveTypeW", CharSet = CharSet.Unicode, ExactSpelling = true)]
        private static extern uint GetDriveType(string root);

        [DllImport("mpr.dll", EntryPoint = "WNetGetConnectionW", CharSet = CharSet.Unicode, ExactSpelling = true)]
        private static extern int WNetGetConnection(string device, StringBuilder remote, ref int size);

        [StructLayout(LayoutKind.Sequential)]
        private struct IoCounters
        {
            internal ulong ReadOperationCount, WriteOperationCount, OtherOperationCount;
            internal ulong ReadTransferCount, WriteTransferCount, OtherTransferCount;
        }

        [DllImport("kernel32.dll", ExactSpelling = true)]
        private static extern bool GetProcessIoCounters(IntPtr process, out IoCounters counters);
    }
}
