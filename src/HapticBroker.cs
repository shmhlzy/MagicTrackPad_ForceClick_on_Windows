using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Pipes;
using System.Threading;

namespace TrackpadForceClick
{
    // The normal-user process owns the pipe and the window. The UAC helper can
    // only request bounded press/release pulses; it never opens a file path
    // or launches a process on behalf of the client.
    internal sealed class HapticBroker : IDisposable
    {
        private const string Switch = "--haptic-session";
        private const byte Ready = 0x71;
        private const int CommandBase = 0xa0;
        private const int UsbFlag = 1;
        private const int ReleaseFlag = 2;
        private const int WaveFlag = 4;
        private const int TestFlag = 8;
        private readonly object gate = new object();
        private readonly Action<string> log;
        private NamedPipeServerStream pipe;
        private bool ready, starting, disposed;

        internal HapticBroker(Action<string> log) { this.log = log; }
        internal bool Active { get { lock (gate) { return ready && !disposed; } } }

        private static string PipeName(string nonce) { return "TrackpadForceClick.Haptic." + nonce; }

        internal void Enable()
        {
            lock (gate)
            {
                if (disposed || ready || starting) return;
                starting = true;
            }
            ThreadPool.QueueUserWorkItem(StartHelper);
        }

        private void StartHelper(object unused)
        {
            NamedPipeServerStream created = null;
            bool keep = false;
            string message;
            try
            {
                string nonce = Guid.NewGuid().ToString("N");
                created = ElevatedPipe.CreateServer(PipeName(nonce));
                lock (gate)
                {
                    if (disposed) return;
                    pipe = created;
                }

                IAsyncResult connect = created.BeginWaitForConnection(null, null);
                using (Process child = ElevatedPipe.Start(Switch, nonce))
                    ElevatedPipe.Accept(created, connect, child, Ready);
                lock (gate)
                {
                    if (disposed) return;
                    ready = true;
                    keep = true;
                }
                message = "本次会话的振动助手已连接。";
            }
            catch (System.ComponentModel.Win32Exception ex)
            {
                message = ex.NativeErrorCode == 1223 ? "已取消本次振动授权。" : "无法启动振动助手：" + ex.Message;
            }
            catch (Exception ex) { message = "无法建立振动会话：" + ex.Message; }
            finally
            {
                lock (gate)
                {
                    starting = false;
                    if (!keep && object.ReferenceEquals(pipe, created)) { ready = false; pipe = null; }
                }
                if (!keep && created != null) created.Dispose();
            }
            lock (gate) { if (disposed) return; }
            log(message);
        }

        // The Haptics worker serializes callers; UI thread never waits on a pulse.
        internal int Fire(int strength, bool bluetooth, bool release, Func<bool> permit)
        {
            return SendCommand(new[] { Command(bluetooth, release, 0), (byte)strength }, permit);
        }

        internal int FireWave(uint waveform, bool bluetooth, bool release, bool pairsRelease, Func<bool> permit)
        {
            if (!Haptics.IsValidStageTwoWave(waveform, release)) return 87;
            int flags = WaveFlag | (!release && !pairsRelease ? TestFlag : 0);
            byte[] command = { Command(bluetooth, release, flags), (byte)waveform, (byte)(waveform >> 8), (byte)(waveform >> 16) };
            return SendCommand(command, permit);
        }

        private static byte Command(bool bluetooth, bool release, int flags)
        {
            return (byte)(CommandBase | (bluetooth ? 0 : UsbFlag) | (release ? ReleaseFlag : 0) | flags);
        }

        private int SendCommand(byte[] command, Func<bool> permit)
        {
            NamedPipeServerStream current;
            lock (gate) { if (!ready || disposed) return 5; current = pipe; }
            try
            {
                if (!permit()) return 995;
                if (!ElevatedPipe.Write(current, command, 500)) throw new IOException("写入超时");
                var result = new byte[2];
                if (!ElevatedPipe.ReadExact(current, result, 4500)) throw new IOException("振动助手未响应。");
                return result[0] | result[1] << 8;
            }
            catch (Exception)
            {
                lock (gate) { if (object.ReferenceEquals(current, pipe)) { pipe = null; ready = false; } }
                current.Dispose();
                return 109;
            }
        }

        internal static bool RunHelperIfRequested(string[] args)
        {
            if (args == null || args.Length == 0 || args[0] != Switch) return false;
            int parent;
            Guid nonce;
            if (args.Length != 3 || !int.TryParse(args[1], NumberStyles.None, CultureInfo.InvariantCulture, out parent)
                || parent <= 0 || !Guid.TryParseExact(args[2], "N", out nonce)) return true;
            try { ServeParent(parent, nonce); }
            catch (Exception) { /* No UI in the privileged helper; disconnection ends the session. */ }
            return true;
        }

        private static void ServeParent(int parent, Guid nonce)
        {
            using (var connection = ElevatedPipe.ConnectToParent(PipeName(nonce.ToString("N")), parent))
            {
                if (connection == null) return;
                connection.WriteByte(Ready);
                var clock = Stopwatch.StartNew();
                long lastPress = -1000;
                int releaseAllowed = -1;
                while (true)
                {
                    int flags = connection.ReadByte() - CommandBase;
                    if (flags < 0 || flags > (UsbFlag | ReleaseFlag | WaveFlag | TestFlag)) break;
                    bool release = (flags & ReleaseFlag) != 0;
                    bool exactWave = (flags & WaveFlag) != 0;
                    bool test = (flags & TestFlag) != 0;
                    bool bluetooth = (flags & UsbFlag) == 0;
                    if (test && (!exactWave || release)) break;
                    var payload = new byte[exactWave ? 3 : 1];
                    if (!ElevatedPipe.ReadExact(connection, payload, 3000)) break;
                    uint value = exactWave ? (uint)(payload[0] | payload[1] << 8 | payload[2] << 16) : payload[0];
                    if (exactWave ? !Haptics.IsValidStageTwoWave(value, release) : value < 1 || value > 100) break;

                    int result;
                    bool allowed = release ? flags == releaseAllowed : clock.ElapsedMilliseconds - lastPress >= 100;
                    releaseAllowed = -1;
                    if (!allowed) result = 170;
                    else if (!RawPadInput.IsSoleOnTransport(IntPtr.Zero, bluetooth)) result = 1167;
                    else
                    {
                        if (!release) lastPress = clock.ElapsedMilliseconds;
                        result = exactWave
                            ? Haptics.PulseWave(value, bluetooth, release, delegate { return true; })
                            : Haptics.PulseStage((int)value, bluetooth, release, delegate { return true; });
                        if (!release && !test && result == 0) releaseAllowed = flags | ReleaseFlag;
                    }
                    byte[] response = { (byte)result, (byte)(result >> 8) };
                    connection.Write(response, 0, response.Length);
                }
            }
        }

        public void Dispose()
        {
            NamedPipeServerStream current;
            lock (gate) { disposed = true; ready = false; current = pipe; pipe = null; }
            if (current != null) current.Dispose();
        }
    }
}
