using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;

namespace TrackpadForceClick
{
    // Explorer launches the same portable image at desktop privilege. Never pass a
    // file on the command line or let the child issue commands to the elevated tray.
    internal enum DesktopRead : byte { OfficePage, Peek }

    internal static class DesktopPreviewWorker
    {
        private const string Argument = "--preview-desktop";
        private const int ConnectMs = 4000, MaxRequest = 128 * 1024;
        private static readonly UTF8Encoding Utf8 = new UTF8Encoding(false, true);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GetNamedPipeClientProcessId(SafePipeHandle handle, out uint pid);
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GetNamedPipeServerProcessId(SafePipeHandle handle, out uint pid);

        private static string Name(string id) { return "TrackpadForceClick.Preview." + id; }

        internal static string Arguments(string id)
        {
            if (!StandalonePreview.ValidId(id)) throw new ArgumentException("无效的预览会话。");
            return Argument + " " + id + " " + StandalonePreview.CurrentSid() + " " +
                StandalonePreview.Pid.ToString(CultureInfo.InvariantCulture);
        }

        private static int Limit(DesktopRead kind)
        {
            switch (kind)
            {
                case DesktopRead.OfficePage: return 65 * 1024 * 1024;
                default: throw new InvalidDataException();
            }
        }

        internal static void WriteText(BinaryWriter writer, string text)
        {
            byte[] bytes = Utf8.GetBytes(text ?? string.Empty);
            writer.Write(bytes.Length);
            writer.Write(bytes);
        }

        internal static string ReadText(BinaryReader reader, int maxBytes)
        {
            int n = reader.ReadInt32();
            if (n < 0 || n > maxBytes || n > reader.BaseStream.Length - reader.BaseStream.Position)
                throw new InvalidDataException("预览文字长度无效。");
            return Utf8.GetString(reader.ReadBytes(n));
        }

        private static int Left(Stopwatch timer, int milliseconds)
        {
            int left = milliseconds - (int)timer.ElapsedMilliseconds;
            if (left <= 0) throw new TimeoutException();
            return left;
        }

        private static byte[] Receive(PipeStream pipe, int max, Stopwatch timer, int milliseconds)
        {
            var header = new byte[4];
            if (!PreviewPipe.ReadExact(pipe, header, Left(timer, milliseconds)))
            {
                Left(timer, milliseconds);
                throw new EndOfStreamException("预览进程已退出。");
            }
            int n = BitConverter.ToInt32(header, 0);
            if (n < 1 || n > max) throw new InvalidDataException("预览响应超出限制。");
            var bytes = new byte[n];
            if (!PreviewPipe.ReadExact(pipe, bytes, Left(timer, milliseconds)))
            {
                Left(timer, milliseconds);
                throw new EndOfStreamException("预览进程已退出。");
            }
            return bytes;
        }

        internal static void Send(PipeStream pipe, byte[] bytes, int milliseconds)
        {
            if (!PreviewPipe.Write(pipe, BitConverter.GetBytes(bytes.Length), milliseconds) ||
                !PreviewPipe.Write(pipe, bytes, milliseconds)) throw new IOException("预览进程通信中断。");
        }

        internal static NamedPipeClientStream Connect(Stopwatch timer, int timeout, CancellationToken token, out uint pid)
        {
            token.ThrowIfCancellationRequested();
            using (var pin = StandalonePreview.PinWorkerCopy())
            {
                string id = Guid.NewGuid().ToString("N");
                ShellSelection.OpenDesktopPreview(id);
                var pipe = new NamedPipeClientStream(".", Name(id), PipeDirection.InOut,
                    PipeOptions.Asynchronous, TokenImpersonationLevel.Anonymous);
                try
                {
                    while (!pipe.IsConnected)
                    {
                        token.ThrowIfCancellationRequested();
                        int left = Left(timer, Math.Min(timeout, ConnectMs));
                        try { pipe.Connect(Math.Min(left, 150)); }
                        catch (TimeoutException) { if (left <= 150) throw; }
                    }
                    if (!GetNamedPipeServerProcessId(pipe.SafePipeHandle, out pid) ||
                        !string.Equals(PreviewPipe.ProcessImage((int)pid), StandalonePreview.Executable,
                            StringComparison.OrdinalIgnoreCase)) throw new IOException("无法确认预览进程。");
                    return pipe;
                }
                catch { pipe.Dispose(); throw; }
            }
        }

        internal static T Read<T>(DesktopRead kind, string path, int timeout, CancellationToken token,
            Func<BinaryReader,T> decode, int width = 0, int height = 0)
        {
            token.ThrowIfCancellationRequested();
            var timer = Stopwatch.StartNew();
            try
            {
                uint pid;
                using (var pipe = Connect(timer, timeout, token, out pid))
                using (var worker = Process.GetProcessById((int)pid))
                using (PreviewNetwork.WatchProcess(worker))
                using (token.Register(pipe.Dispose))
                {
                    using (var data = new MemoryStream())
                    using (var output = new BinaryWriter(data))
                    {
                        output.Write((byte)kind);
                        output.Write(width);
                        output.Write(height);
                        WriteText(output, path);
                        if (data.Length > MaxRequest) throw new InvalidDataException();
                        Send(pipe, data.ToArray(), Left(timer, timeout));
                    }
                    var reply = Receive(pipe, Limit(kind), timer, timeout);
                    token.ThrowIfCancellationRequested();
                    using (var reader = new BinaryReader(new MemoryStream(reply, false)))
                    {
                        var issue = (LocalPreviewIssue)reader.ReadByte();
                        if (issue == LocalPreviewIssue.PasswordRequired)
                            throw new LocalPreviewReadException(issue, "压缩包目录需要密码。");
                        if (issue == LocalPreviewIssue.Unreadable)
                            throw new UnauthorizedAccessException("普通权限进程无法读取此文件。");
                        if (issue != LocalPreviewIssue.None) throw new IOException("普通权限预览未完成。");
                        var result = decode(reader);
                        if (reader.BaseStream.Position != reply.Length) throw new InvalidDataException();
                        return result;
                    }
                }
            }
            catch (Exception ex)
            {
                token.ThrowIfCancellationRequested();
                if (ex is OperationCanceledException || ex is TimeoutException || ex is UnauthorizedAccessException ||
                    ex is LocalPreviewReadException || ex is IOException || ex is OutOfMemoryException) throw;
                throw new IOException("无法通过 Windows 桌面完成预览。", ex);
            }
        }

        internal static bool RunIfRequested(string[] args)
        {
            if (args.Length == 0 || args[0] != Argument) return false;
            Environment.ExitCode = 2;
            int parent;
            if (args.Length != 4 || StandalonePreview.Elevated ||
                !StandalonePreview.ValidId(args[1]) || args[2] != StandalonePreview.CurrentSid() ||
                !int.TryParse(args[3], out parent) || parent <= 0) return true;
            try
            {
                using (var self = Process.GetCurrentProcess())
                using (var job = PreviewJob.Attach(self, 2048, false))
                using (var watchdog = new Timer(_ => StopSelf(), null, 65000, Timeout.Infinite))
                using (var pipe = PreviewPipe.CreateServer(Name(args[1])))
                {
                    uint actual;
                    if (!PreviewPipe.WaitForConnection(pipe).Wait(ConnectMs) ||
                        !GetNamedPipeClientProcessId(pipe.SafePipeHandle, out actual) || actual != parent) return true;
                    byte[] request = Receive(pipe, MaxRequest, Stopwatch.StartNew(), ConnectMs);
                    if (request[0] == (byte)DesktopRead.Peek)
                    {
                        DesktopPeek.Serve(pipe, request, watchdog);
                        Environment.ExitCode = 0;
                        return true;
                    }
                    // A closed client cancels even a native parser that ignores cancellation.
                    var closed = pipe.ReadAsync(new byte[1], 0, 1);
                    int finished = 0;
                    closed.ContinueWith(t => {
                        if (t.IsFaulted) t.Exception.Handle(error => true);
                        if (Volatile.Read(ref finished) == 0) StopSelf();
                    }, TaskScheduler.Default);
                    try
                    {
                        byte[] reply;
                        try { reply = Run(request); }
                        catch (LocalPreviewReadException ex) { reply = new byte[] { (byte)ex.Issue }; }
                        catch (UnauthorizedAccessException) { reply = new byte[] { (byte)LocalPreviewIssue.Unreadable }; }
                        catch (Exception ex) { Debug.WriteLine(ex); reply = new byte[] { (byte)LocalPreviewIssue.Damaged }; }
                        Send(pipe, reply, ConnectMs);
                        Environment.ExitCode = 0;
                    }
                    finally { Interlocked.Exchange(ref finished, 1); }
                }
            }
            catch (Exception ex) { Debug.WriteLine(ex); }
            return true;
        }

        private static void StopSelf()
        {
            try { using (var self = Process.GetCurrentProcess()) self.Kill(); }
            catch (Win32Exception) { }
        }

        private static byte[] Run(byte[] request)
        {
            using (var reader = new BinaryReader(new MemoryStream(request, false)))
            using (var data = new MemoryStream())
            using (var writer = new BinaryWriter(data))
            {
                var kind = (DesktopRead)reader.ReadByte();
                int width = reader.ReadInt32(), height = reader.ReadInt32();
                string path = ReadText(reader, MaxRequest);
                if (reader.BaseStream.Position != request.Length) throw new InvalidDataException();
                if (!Path.IsPathRooted(path) || !string.Equals(Path.GetFullPath(path), path, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException();
                writer.Write((byte)LocalPreviewIssue.None);
                switch (kind)
                {
                    case DesktopRead.OfficePage:
                        LocalPreviewOffice.WriteDesktopPage(path, width, height, writer);
                        break;
                    default: throw new InvalidDataException();
                }
                if (data.Length > Limit(kind)) throw new InvalidDataException();
                return data.ToArray();
            }
        }
    }
}
