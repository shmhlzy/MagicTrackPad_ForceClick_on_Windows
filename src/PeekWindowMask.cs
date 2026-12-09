using System;
using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;

namespace TrackpadForceClick
{
    // The caller selects a verified Peek window before masking it. An empty
    // region suppresses drawing without taking away WS_VISIBLE or moving it.
    internal sealed class PeekWindowMask : IDisposable
    {
        private const int NoRegion = 0, EmptyRegion = 1;
        private const int MaximumLeaseMilliseconds = 4000;
        private const string GuardArgument = "--peek-window-mask-guard";
        private const string MarkerPrefix = "TrackpadForceClick.PeekMask.";
        private static readonly IntPtr MarkerValue = new IntPtr(1);
        private readonly uint processId, threadId;
        private readonly string marker, nonce;
        private bool disposed;

        internal IntPtr Window { get; private set; }
        internal bool IsApplied { get { return OwnsMarker() && RegionType(Window) == EmptyRegion; } }

        private PeekWindowMask(IntPtr window, uint processId, uint threadId, string nonce)
        {
            Window = window;
            this.processId = processId;
            this.threadId = threadId;
            this.nonce = nonce;
            marker = MarkerPrefix + nonce;
        }

        internal static PeekWindowMask TryAcquire(IntPtr window, int processId)
        {
            uint owner;
            uint thread = GetWindowThreadProcessId(window, out owner);
            if (window == IntPtr.Zero || processId <= 0 || thread == 0 || owner != (uint)processId ||
                RegionType(window) != NoRegion || !Responsive(window)) return null;

            IntPtr region = CreateRectRgn(0, 0, 0, 0);
            if (region == IntPtr.Zero) return null;
            var acquired = new PeekWindowMask(window, owner, thread, Guid.NewGuid().ToString("N"));
            bool applied = false;
            try
            {
                // A separate helper can safely recover only a default region.
                // Leave a window with its own shape or existing suppression alone.
                if (!acquired.MatchesWindow() || !SetProp(window, acquired.marker, MarkerValue) ||
                    !acquired.StartGuard() || !acquired.OwnsMarker() || RegionType(window) != NoRegion ||
                    SetWindowRgn(window, region, Native.IsWindowVisible(window)) == 0)
                    return null;

                // On success the system takes ownership of the supplied region.
                region = IntPtr.Zero;
                applied = acquired.IsApplied;
                return applied ? acquired : null;
            }
            finally
            {
                if (region != IntPtr.Zero) DeleteObject(region);
                if (!applied) acquired.Dispose();
            }
        }

        private bool StartGuard()
        {
            try
            {
                int owner;
                using (var current = Process.GetCurrentProcess()) owner = current.Id;
                string arguments = string.Format(CultureInfo.InvariantCulture, "{0} {1} {2} {3} {4} {5}",
                    GuardArgument, owner, processId, threadId, Window.ToInt64(), nonce);
                using (var helper = Process.Start(new ProcessStartInfo(Assembly.GetEntryAssembly().Location, arguments)
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    WindowStyle = ProcessWindowStyle.Hidden
                }))
                    return helper != null;
            }
            catch (Exception ex) { Debug.WriteLine(ex.Message); return false; }
        }

        internal static bool RunGuardIfRequested(string[] args)
        {
            if (args.Length == 0 || args[0] != GuardArgument) return false;
            uint owner, process, thread;
            long window;
            Guid identifier;
            if (args.Length != 6 || !uint.TryParse(args[1], out owner) || owner == 0 ||
                !uint.TryParse(args[2], out process) || process == 0 ||
                !uint.TryParse(args[3], out thread) || thread == 0 ||
                !long.TryParse(args[4], out window) || window == 0 ||
                !Guid.TryParseExact(args[5], "N", out identifier)) return true;

            try { new PeekWindowMask(new IntPtr(window), process, thread, identifier.ToString("N")).WatchOwner(owner); }
            catch (Exception ex) { Debug.WriteLine(ex.Message); }
            return true;
        }

        private void WatchOwner(uint ownerId)
        {
            IntPtr owner = OpenProcess(0x00100000, false, ownerId); // SYNCHRONIZE
            bool absent = owner == IntPtr.Zero && Marshal.GetLastWin32Error() == 87; // ERROR_INVALID_PARAMETER
            var age = Stopwatch.StartNew();
            try
            {
                while (!absent && OwnsMarker() && age.ElapsedMilliseconds < MaximumLeaseMilliseconds)
                {
                    if (owner == IntPtr.Zero) Thread.Sleep(40);
                    else if (WaitForSingleObject(owner, 40) != 258) break;
                }
                for (int retry = 0; retry < 12 && !TryRestore(); retry++) Thread.Sleep(85);
            }
            finally { if (owner != IntPtr.Zero) CloseHandle(owner); }
        }

        private bool OwnsMarker() { return MatchesWindow() && GetProp(Window, marker) == MarkerValue; }

        private bool MatchesWindow()
        {
            uint owner;
            return GetWindowThreadProcessId(Window, out owner) == threadId && owner == processId;
        }

        private static int RegionType(IntPtr window)
        {
            Native.Rect ignored;
            return GetWindowRgnBox(window, out ignored);
        }

        private static bool Responsive(IntPtr window)
        {
            IntPtr ignored;
            // SetWindowRgn can send window-position messages synchronously.
            return SendMessageTimeout(window, 0, IntPtr.Zero, IntPtr.Zero, 0x23, 24, out ignored) != IntPtr.Zero;
        }

        public void Dispose()
        {
            if (disposed) return;
            disposed = true;
            TryRestore(); // The helper also restores on a timed-out reply or on owner exit.
        }

        private bool TryRestore()
        {
            if (!OwnsMarker()) return true;
            using (var gate = new Mutex(false, @"Local\" + marker))
            {
                try { if (!gate.WaitOne(24)) return false; }
                catch (AbandonedMutexException) { } // The owner can exit mid-restore.
                try
                {
                    if (!OwnsMarker()) return true;
                    // The window's latest region wins if its owner reshaped it.
                    if (RegionType(Window) == EmptyRegion)
                    {
                        if (!Responsive(Window)) return false;
                        if (!OwnsMarker()) return true;
                        if (RegionType(Window) == EmptyRegion &&
                            SetWindowRgn(Window, IntPtr.Zero, Native.IsWindowVisible(Window)) == 0)
                            return false;
                    }
                    RemoveProp(Window, marker);
                    return true;
                }
                finally { gate.ReleaseMutex(); }
            }
        }

        [DllImport("user32.dll")]
        private static extern uint GetWindowThreadProcessId(IntPtr window, out uint processId);
        [DllImport("user32.dll")]
        private static extern int GetWindowRgnBox(IntPtr window, out Native.Rect bounds);
        [DllImport("user32.dll")]
        private static extern int SetWindowRgn(IntPtr window, IntPtr region, [MarshalAs(UnmanagedType.Bool)] bool redraw);
        [DllImport("user32.dll", EntryPoint = "SendMessageTimeoutW")]
        private static extern IntPtr SendMessageTimeout(IntPtr window, uint message, IntPtr wParam, IntPtr lParam,
            uint flags, uint timeout, out IntPtr result);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool SetProp(IntPtr window, string name, IntPtr value);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr GetProp(IntPtr window, string name);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr RemoveProp(IntPtr window, string name);
        [DllImport("gdi32.dll")]
        private static extern IntPtr CreateRectRgn(int left, int top, int right, int bottom);
        [DllImport("gdi32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool DeleteObject(IntPtr value);
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr OpenProcess(uint access, [MarshalAs(UnmanagedType.Bool)] bool inherit, uint processId);
        [DllImport("kernel32.dll")]
        private static extern uint WaitForSingleObject(IntPtr handle, uint timeout);
        [DllImport("kernel32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool CloseHandle(IntPtr handle);
    }
}
