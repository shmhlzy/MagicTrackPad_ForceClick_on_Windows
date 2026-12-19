using System;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Threading;
using System.Threading.Tasks;

namespace TrackpadForceClick
{
    // An elevated session observes the viewer. Only the ordinary process that
    // started the private Peek instance can close it, using its original handle.
    internal sealed class DesktopPeek : IDisposable
    {
        private readonly CancellationTokenSource stop = new CancellationTokenSource();
        private readonly ManualResetEventSlim confirmed = new ManualResetEventSlim();
        private readonly Task<Process> launch;
        private volatile bool ready;
        private NamedPipeClientStream channel;

        internal DesktopPeek(string file, string expectedExe, PreviewFileAvailability snapshot)
        {
            if (!PeekFallback.EligibleFile(file, snapshot)) throw new IOException("预览文件已不可用。");
            launch = Task.Run(() => Open(file, expectedExe, snapshot, stop.Token));
        }

        internal bool NeedsConfirmation { get { return ready && !confirmed.IsSet; } }
        internal void Confirm() { confirmed.Set(); }
        internal bool Completed { get { return launch.IsCompleted; } }
        internal Process Viewer { get { return launch.GetAwaiter().GetResult(); } }

        private Process Open(string file, string expectedExe, PreviewFileAvailability snapshot, CancellationToken token)
        {
            uint workerId;
            var pipe = DesktopPreviewWorker.Connect(Stopwatch.StartNew(), 4000, token, out workerId);
            try
            {
                using (token.Register(pipe.Dispose))
                {
                    using (var data = new MemoryStream())
                    using (var writer = new BinaryWriter(data))
                    {
                        writer.Write((byte)DesktopRead.Peek);
                        DesktopPreviewWorker.WriteText(writer, file);
                        DesktopPreviewWorker.WriteText(writer, expectedExe);
                        writer.Write((int)snapshot.Attributes);
                        writer.Write(snapshot.Length);
                        writer.Write(snapshot.CreationTime.Ticks);
                        writer.Write(snapshot.LastWriteTime.Ticks);
                        if (data.Length > 128 * 1024) throw new InvalidDataException();
                        DesktopPreviewWorker.Send(pipe, data.ToArray(), 1500);
                    }
                    var reply = new byte[1];
                    if (!PreviewPipe.ReadExact(pipe, reply, 4000) || reply[0] != 1)
                        throw new IOException("普通权限助手无法确认文件或 Peek 的位置。");
                    // The UI checks that the original source is still active before dispatch.
                    ready = true;
                    if (!confirmed.Wait(2000, token) || !PreviewPipe.Write(pipe, reply, 1000))
                        throw new TimeoutException();
                    var identity = new byte[12];
                    if (!PreviewPipe.ReadExact(pipe, identity, 4000)) throw new IOException("Peek 未启动。");
                    token.ThrowIfCancellationRequested();
                    var viewer = Process.GetProcessById(BitConverter.ToInt32(identity, 0));
                    try
                    {
                        // Hold the process handle for the observation lifetime. A recycled
                        // PID or an unrelated GUI must not count as a successful handoff.
                        IntPtr handle = viewer.Handle;
                        using (var current = Process.GetCurrentProcess())
                            if (viewer.SessionId != current.SessionId ||
                                !string.Equals(PreviewPipe.ProcessImage(viewer.Id), expectedExe, StringComparison.OrdinalIgnoreCase) ||
                                viewer.StartTime.ToUniversalTime().Ticks != BitConverter.ToInt64(identity, 4) || viewer.HasExited)
                                throw new IOException("无法确认 Peek 窗口所属的进程。");
                        channel = pipe;
                        return viewer;
                    }
                    catch { viewer.Dispose(); throw; }
                }
            }
            catch { pipe.Dispose(); throw; }
        }

        public void Dispose()
        {
            stop.Cancel();
            launch.ContinueWith(done => {
                if (channel != null) channel.Dispose();
                if (done.Status == TaskStatus.RanToCompletion) done.Result.Dispose();
                if (done.IsFaulted) done.Exception.Handle(error => true);
                confirmed.Dispose();
                stop.Dispose();
            }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }

        // Called only inside the same-account, non-elevated desktop worker.
        internal static void Serve(NamedPipeServerStream pipe, byte[] request, Timer watchdog)
        {
            if (StandalonePreview.Elevated) return;
            string path, expected;
            PreviewFileAvailability before;
            using (var reader = new BinaryReader(new MemoryStream(request, false)))
            {
                if (reader.ReadByte() != (byte)DesktopRead.Peek) return;
                path = DesktopPreviewWorker.ReadText(reader, 100000);
                expected = DesktopPreviewWorker.ReadText(reader, 100000);
                var attributes = (FileAttributes)reader.ReadInt32();
                long length = reader.ReadInt64();
                var created = new DateTime(reader.ReadInt64(), DateTimeKind.Utc);
                var modified = new DateTime(reader.ReadInt64(), DateTimeKind.Utc);
                if (reader.BaseStream.Position != request.Length) return;
                before = new PreviewFileAvailability(CloudAvailability.Available, attributes, length, modified, true,
                    creationTime: created);
            }
            // Never run a caller-supplied executable. Discover the local installation
            // independently, and fail if this desktop resolves it differently.
            string exe = Preview.MachinePeekPath();
            if (string.IsNullOrEmpty(exe) || !string.Equals(exe, expected, StringComparison.OrdinalIgnoreCase) ||
                !PeekFallback.EligibleFile(path, before) || !Path.IsPathRooted(path) ||
                !string.Equals(Path.GetFullPath(path), path, StringComparison.OrdinalIgnoreCase)) return;
            var confirm = new byte[1];
            if (!PreviewPipe.Write(pipe, new byte[] { 1 }, 1000) ||
                !PreviewPipe.ReadExact(pipe, confirm, 3000) || confirm[0] != 1) return;
            var now = PreviewFileAvailability.Read(path, remote: PreviewNetwork.IsRemote(path));
            if (!PeekFallback.EligibleFile(path, now) || !PeekFallback.SameItem(before, now)) return;

            var disconnect = pipe.ReadAsync(new byte[1], 0, 1);
            disconnect.ContinueWith(t => t.Exception.Handle(error => true), CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
            if (disconnect.IsCompleted) return;
            var child = Process.Start(new ProcessStartInfo(exe, Preview.QuoteItemPath(path)) {
                UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName(exe)
            });
            if (child == null) return;
            try
            {
                var identity = new byte[12];
                Buffer.BlockCopy(BitConverter.GetBytes(child.Id), 0, identity, 0, 4);
                Buffer.BlockCopy(BitConverter.GetBytes(child.StartTime.ToUniversalTime().Ticks), 0, identity, 4, 8);
                if (!PreviewPipe.Write(pipe, identity, 1500)) return;
                // A retained window may stay open indefinitely. A closed client,
                // even if the tray crashed, releases only this private instance.
                watchdog.Change(Timeout.Infinite, Timeout.Infinite);
                while (!disconnect.IsCompleted && !child.WaitForExit(100)) { }
            }
            finally { PreviewSession.ClosePrivateViewer(child, IntPtr.Zero, true); }
        }
    }
}
