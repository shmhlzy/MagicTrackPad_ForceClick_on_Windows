using System;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Threading;
using Microsoft.Win32.SafeHandles;

namespace TrackpadForceClick
{
    internal sealed class Haptics : IDisposable
    {
        private const string BluetoothPath = @"\\.\AmtPtpHapticDeviceUm";
        private const string UsbPipe = "AmtPtpControlPanelUsbUmInterface";
        private const uint Actuate = 0x0022A008;
        private const int DriverMinimumGapMs = 20;
        // A detent that was blocked behind an unusually slow device operation
        // would feel disconnected from the pressure transition.
        private const int ReleaseDeadlineMs = 170;
        private readonly object gate = new object();
        private readonly Action<string> log;
        private readonly HapticBroker broker;
        private readonly Func<IntPtr,bool,bool> addressable;
        private readonly Func<int,bool,bool,Func<bool>,int> send;
        private readonly Func<uint,bool,bool,Func<bool>,int> sendWave;
        private readonly Stopwatch clock = Stopwatch.StartNew();
        private Request pendingPress, pendingRelease, currentPress;
        private bool working;
        private bool disposed;
        private long generation;

        private sealed class Request
        {
            public long Generation;
            public int Strength;
            public uint Waveform;
            public bool Bluetooth;
            public IntPtr Device;
            public Request Parent;
            public bool PairsRelease, Submitted, Succeeded, Paired;
            public long CreatedAt, SubmittedAt;
        }

        public Haptics(Action<string> log) : this(log, RawPadInput.IsSoleOnTransport, null) { }

        internal Haptics(Action<string> log, Func<IntPtr,bool,bool> addressable, Func<int,bool,bool,Func<bool>,int> send,
            Func<uint,bool,bool,Func<bool>,int> sendWave = null)
        {
            this.log = log ?? delegate { };
            broker = new HapticBroker(this.log);
            this.addressable = addressable;
            this.send = send ?? Send;
            this.sendWave = sendWave;
        }

        public static bool RunHelperIfRequested(string[] args) { return HapticBroker.RunHelperIfRequested(args); }
        public bool SessionAccessActive { get { return broker.Active; } }
        public void EnableSessionAccess() { broker.Enable(); }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern SafeFileHandle CreateFile(string name, uint access, uint share, IntPtr security,
            uint disposition, uint flags, IntPtr template);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool DeviceIoControl(SafeFileHandle handle, uint code, ref uint input, int inputSize,
            IntPtr output, int outputSize, out uint bytes, IntPtr overlapped);

        private static SafeFileHandle OpenBluetooth()
        {
            // SQOS_PRESENT + SECURITY_ANONYMOUS: do not offer an impersonation token.
            return CreateFile(BluetoothPath, 0x40000000, 3, IntPtr.Zero, 3, 0x00100000, IntPtr.Zero);
        }

        public static string Probe()
        {
            using (var handle = OpenBluetooth())
            {
                if (!handle.IsInvalid) return "蓝牙振动可用";
                int error = Marshal.GetLastWin32Error();
                if (error == 5) return "蓝牙振动需要授权";
                if (error == 2 || error == 3) return "未检测到蓝牙振动接口";
                return "蓝牙振动接口错误 " + error;
            }
        }

        // UI scale, not calibrated physical force. Values at 1, 25 and 50 match
        // light, medium and firm in v2.3/tools/haptic_test.py. Keep custom pulses
        // well below the driver's hardware stress limits.
        internal static uint EncodeStrength(int strength)
        {
            int s = Math.Max(1, Math.Min(100, strength));
            int main, tail;
            if (s <= 25)
            {
                main = Blend(0x15, 0x17, s - 1, 24);
                tail = Blend(4, 6, s - 1, 24);
            }
            else if (s <= 50)
            {
                main = Blend(0x17, 0x1e, s - 25, 25);
                tail = Blend(6, 8, s - 25, 25);
            }
            else
            {
                main = Blend(0x1e, 0x2a, s - 50, 50);
                tail = Blend(8, 10, s - 50, 50);
            }
            return (uint)(main | tail << 8 | tail << 16);
        }

        private static int Blend(int from, int to, int step, int range)
        {
            return from + ((to - from) * step + range / 2) / range;
        }

        // Apple click and release have separate presets in v2.3. Use the release
        // family for the extra detent. The physical button-up remains device-driven.
        internal static uint EncodeReleaseStrength(int strength)
        {
            if (strength <= 0) return 0;
            int s = Math.Min(100, strength);
            int main, tail;
            if (s <= 25)
            {
                main = Blend(0x10, 0x14, s - 1, 24);
                tail = 0;
            }
            else if (s <= 50)
            {
                main = Blend(0x14, 0x18, s - 25, 25);
                tail = Blend(0, 2, s - 25, 25);
            }
            else
            {
                main = Blend(0x18, 0x20, s - 50, 50);
                tail = Blend(2, 4, s - 50, 50);
            }
            return (uint)(main | tail << 8 | tail << 16);
        }

        public void Fire(int strength, bool bluetooth) { Fire(strength, bluetooth, IntPtr.Zero); }
        public void Fire(int strength, bool bluetooth, IntPtr device) { EnqueuePress(strength, 0, bluetooth, device, false); }
        public void FirePress(int strength, bool bluetooth, IntPtr device) { EnqueuePress(strength, 0, bluetooth, device, true); }

        internal static bool IsValidStageTwoWave(uint waveform, bool release)
        {
            return waveform > 0 && waveform <= 0xffffff && ClickProfile.IsStageTwoWave(waveform, release);
        }

        internal void FireWave(uint waveform, bool bluetooth, IntPtr device)
        {
            if (IsValidStageTwoWave(waveform, false)) EnqueuePress(0, waveform, bluetooth, device, false);
        }

        internal void FirePressWave(uint waveform, bool bluetooth, IntPtr device)
        {
            if (IsValidStageTwoWave(waveform, false)) EnqueuePress(0, waveform, bluetooth, device, true);
        }

        private void EnqueuePress(int strength, uint waveform, bool bluetooth, IntPtr device, bool gesture)
        {
            lock (gate)
            {
                if (disposed) return;
                pendingPress = new Request
                {
                    Generation = ++generation, Strength = Math.Max(1, Math.Min(100, strength)), Waveform = waveform,
                    Bluetooth = bluetooth, Device = device, PairsRelease = gesture
                };
                pendingRelease = null;
                currentPress = gesture ? pendingPress : null;
                Schedule();
            }
        }

        public void FireRelease(int strength, bool bluetooth, IntPtr device)
        {
            if (strength > 0) EnqueueRelease(strength, 0, bluetooth, device);
        }

        internal void FireReleaseWave(uint waveform, bool bluetooth, IntPtr device)
        {
            if (IsValidStageTwoWave(waveform, true)) EnqueueRelease(0, waveform, bluetooth, device);
        }

        private void EnqueueRelease(int strength, uint waveform, bool bluetooth, IntPtr device)
        {
            lock (gate)
            {
                var press = currentPress;
                if (disposed || press == null || press.Paired || (press.Waveform == 0) != (waveform == 0) ||
                    press.Bluetooth != bluetooth || press.Device != device) return;
                press.Paired = true;
                pendingRelease = new Request
                {
                    Generation = generation, Strength = Math.Min(100, strength), Waveform = waveform,
                    Bluetooth = bluetooth, Device = device, Parent = press, CreatedAt = clock.ElapsedMilliseconds
                };
                Schedule();
            }
        }

        private void Schedule()
        {
            Monitor.PulseAll(gate);
            if (working) return;
            working = true;
            ThreadPool.QueueUserWorkItem(Work);
        }

        public void Cancel()
        {
            lock (gate)
            {
                ++generation; pendingPress = pendingRelease = currentPress = null;
                Monitor.PulseAll(gate);
            }
        }

        private bool Current(Request request)
        {
            lock (gate) { return !disposed && generation == request.Generation; }
        }

        private bool PermitSubmission(Request request)
        {
            lock (gate)
            {
                if (disposed || generation != request.Generation) return false;
                if (request.Parent != null && clock.ElapsedMilliseconds - request.CreatedAt > ReleaseDeadlineMs) return false;
                request.Submitted = true;
                request.SubmittedAt = clock.ElapsedMilliseconds;
                return true;
            }
        }

        internal bool WaitForIdle(int timeout)
        {
            long until = clock.ElapsedMilliseconds + timeout;
            lock (gate)
            {
                while (working)
                {
                    long left = until - clock.ElapsedMilliseconds;
                    if (left <= 0) return false;
                    Monitor.Wait(gate, (int)left);
                }
                return true;
            }
        }

        private void Work(object unused)
        {
            while (true)
            {
                Request request;
                lock (gate)
                {
                    if (disposed || (pendingPress == null && pendingRelease == null))
                    {
                        working = false; Monitor.PulseAll(gate); return;
                    }
                    if (pendingPress != null) { request = pendingPress; pendingPress = null; }
                    else
                    {
                        request = pendingRelease;
                        // The driver serializes actuations with a 20 ms minimum.
                        // Wait on the cancellable side of the driver boundary.
                        if (request.Parent.Succeeded)
                        {
                            long gap = DriverMinimumGapMs - (clock.ElapsedMilliseconds - request.Parent.SubmittedAt);
                            if (gap > 0) { Monitor.Wait(gate,(int)gap); continue; }
                        }
                        pendingRelease = null;
                        if (!request.Parent.Succeeded || clock.ElapsedMilliseconds - request.CreatedAt > ReleaseDeadlineMs) continue;
                    }
                }
                int error = 0;
                try
                {
                    if (!addressable(request.Device, request.Bluetooth))
                    {
                        if (Current(request)) log("当前连接上无法唯一确定妙控板，已跳过振动。");
                        continue;
                    }
                    if (!Current(request)) continue;
                    error = Submit(request);
                }
                catch (Exception ex)
                {
                    if (Current(request)) log("振动失败：" + ex.Message);
                    continue;
                }
                request.Succeeded = request.Submitted && error == 0;
                if (Current(request) && error != 995)
                {
                    if (request.Succeeded) log((request.Bluetooth ? "蓝牙" : "USB") + (request.Parent == null ? "驱动已确认二段振动指令。" : "驱动已确认二段回落振动指令。"));
                    else if (error == 5) log("振动权限不足，请在设置窗口点“授权本次振动…”。");
                    else log("振动未完成（" + error + "）。");
                }
            }
        }

        private int Submit(Request request)
        {
            bool release = request.Parent != null;
            Func<bool> permit = delegate { return PermitSubmission(request); };
            if (request.Waveform == 0) return send(request.Strength, request.Bluetooth, release, permit);
            if (sendWave != null) return sendWave(request.Waveform, request.Bluetooth, release, permit);
            if (broker.Active) return broker.FireWave(request.Waveform, request.Bluetooth, release, request.PairsRelease, permit);
            return PulseWave(request.Waveform, request.Bluetooth, release, permit);
        }

        private int Send(int strength, bool bluetooth, bool release, Func<bool> permit)
        {
            if (broker.Active) return broker.Fire(strength,bluetooth,release,permit);
            return PulseStage(strength,bluetooth,release,permit);
        }

        internal static int Pulse(int strength, bool bluetooth, Func<bool> stillCurrent)
        {
            return PulseStage(strength,bluetooth,false,stillCurrent);
        }

        internal static int PulseStage(int strength, bool bluetooth, bool release, Func<bool> stillCurrent)
        {
            uint value = release ? EncodeReleaseStrength(strength) : EncodeStrength(strength);
            if (value == 0) return 995;
            return PulseEncoded(value, bluetooth, stillCurrent);
        }

        internal static int PulseWave(uint waveform, bool bluetooth, bool release, Func<bool> stillCurrent)
        {
            if (!IsValidStageTwoWave(waveform, release)) return 87;
            return PulseEncoded(waveform, bluetooth, stillCurrent);
        }

        private static int PulseEncoded(uint value, bool bluetooth, Func<bool> stillCurrent)
        {
            if (bluetooth)
            {
                using (var handle = OpenBluetooth())
                {
                    if (handle.IsInvalid) return Marshal.GetLastWin32Error();
                    if (!stillCurrent()) return 995;
                    uint done;
                    return DeviceIoControl(handle, Actuate, ref value, 4, IntPtr.Zero, 0, out done, IntPtr.Zero)
                        ? 0 : Marshal.GetLastWin32Error();
                }
            }
            try
            {
                using (var pipe = new NamedPipeClientStream(".", UsbPipe, PipeDirection.InOut,
                    PipeOptions.Asynchronous, TokenImpersonationLevel.Anonymous))
                {
                    pipe.Connect(120);
                    if (!stillCurrent()) return 995;
                    byte[] command = { 2, (byte)value, (byte)(value >> 8), (byte)(value >> 16) };
                    IAsyncResult write = pipe.BeginWrite(command, 0, command.Length, null, null);
                    if (!WaitIo(write, 300)) return 1460;
                    pipe.EndWrite(write);
                    byte[] reply = new byte[2];
                    int offset = 0;
                    while (offset < reply.Length)
                    {
                        IAsyncResult read = pipe.BeginRead(reply, offset, reply.Length - offset, null, null);
                        if (!WaitIo(read, 1500)) return 1460;
                        int n = pipe.EndRead(read);
                        if (n == 0) return 109;
                        offset += n;
                    }
                    return reply[0] == 0 ? 0 : 31;
                }
            }
            catch (UnauthorizedAccessException) { return 5; }
            catch (TimeoutException) { return 1460; }
            catch (IOException ex) { return ex.HResult & 0xffff; }
        }

        internal static bool WaitIo(IAsyncResult result, int timeoutMs)
        {
            if (result.IsCompleted) return true;
            // The async operation owns this wait handle until EndRead/EndWrite.
            return result.AsyncWaitHandle.WaitOne(timeoutMs);
        }

        public void Dispose()
        {
            lock (gate) { disposed = true; ++generation; pendingPress = pendingRelease = currentPress = null; Monitor.PulseAll(gate); }
            broker.Dispose();
        }
    }
}
