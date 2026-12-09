using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;

namespace TrackpadForceClick
{
    internal sealed class PadFrame
    {
        public IntPtr Device;
        public bool Bluetooth, Button, Valid;
        public int Count, Id, Pressure, X, Y;
        internal int ReportedSlots, LiftedSlotMask;
        public PadFrame Next;
    }

    // The signed v2.3 driver uses the same packed MT2 report over Bluetooth and USB.
    // See AmtPtpHidFilter/include/HidMiniport.h and AmtPtpDeviceUsbUm/include/Hid.h.
    internal static class RawPadInput
    {
        private const int ReportBytes = 112;
        private const int SlotBytes = 21;
        private const uint InputCommand = 0x10000003;
        private const uint DeviceNameCommand = 0x20000007;
        private const uint DeviceInfoCommand = 0x2000000b;
        private const uint HidDevice = 2;
        private static readonly uint HeaderBytes = (uint)(8 + 2 * IntPtr.Size);
        // Used only on the message-pump thread.
        private static byte[] buffer = new byte[2048];
        private static readonly Dictionary<IntPtr, Identity> identities = new Dictionary<IntPtr, Identity>();
        private static bool anonymousCached;
        private static IntPtr anonymousDevice;
        private static int anonymousTick;

        private sealed class Identity
        {
            public bool Bluetooth, A3120;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct Registration
        {
            public ushort UsagePage, Usage;
            public uint Flags;
            public IntPtr Target;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct DeviceEntry
        {
            public IntPtr Handle;
            public uint Type;
        }

        [StructLayout(LayoutKind.Explicit, Size = 32)]
        private struct DeviceInfo
        {
            [FieldOffset(0)] public uint Size;
            [FieldOffset(4)] public uint Type;
            [FieldOffset(8)] public uint Vendor;
            [FieldOffset(12)] public uint Product;
            [FieldOffset(20)] public ushort UsagePage;
            [FieldOffset(22)] public ushort Usage;
        }

        [StructLayout(LayoutKind.Explicit, Size = 64)]
        private struct HidCaps
        {
            [FieldOffset(0)] public ushort Usage;
            [FieldOffset(2)] public ushort UsagePage;
            [FieldOffset(4)] public ushort InputBytes;
            [FieldOffset(46)] public ushort InputButtons;
            [FieldOffset(48)] public ushort InputValues;
        }

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool RegisterRawInputDevices(Registration[] devices, uint count, uint structureSize);
        [DllImport("user32.dll", SetLastError = true)]
        private static extern uint GetRawInputDeviceList([Out] DeviceEntry[] devices, ref uint count, uint structureSize);
        [DllImport("user32.dll", SetLastError = true)]
        private static extern uint GetRawInputData(IntPtr handle, uint command, [Out] byte[] data, ref uint size, uint headerSize);
        [DllImport("user32.dll", EntryPoint = "GetRawInputDeviceInfoW", SetLastError = true)]
        private static extern uint GetInfo(IntPtr device, uint command, ref DeviceInfo info, ref uint size);
        [DllImport("user32.dll", EntryPoint = "GetRawInputDeviceInfoW", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern uint GetName(IntPtr device, uint command, StringBuilder name, ref uint chars);
        [DllImport("user32.dll", EntryPoint = "GetRawInputDeviceInfoW", SetLastError = true)]
        private static extern uint GetPreparsed(IntPtr device, uint command, [Out] byte[] data, ref uint bytes);
        [DllImport("hid.dll")]
        private static extern int HidP_GetCaps(byte[] data, out HidCaps caps);
        [DllImport("hid.dll")]
        private static extern int HidP_GetValueCaps(int type, [Out] byte[] records, ref ushort count, byte[] data);
        [DllImport("hid.dll")]
        private static extern int HidP_GetButtonCaps(int type, [Out] byte[] records, ref ushort count, byte[] data);

        public static void Register(IntPtr window)
        {
            var devices = new[] { new Registration {
                UsagePage = 0x0d, Usage = 0x05, Flags = 0x100 | 0x2000, Target = window
            } }; // RIDEV_INPUTSINK + RIDEV_DEVNOTIFY; ordinary pointer input stays enabled.
            if (!RegisterRawInputDevices(devices, 1, (uint)Marshal.SizeOf(typeof(Registration))))
                throw new Win32Exception(Marshal.GetLastWin32Error());
            lock (identities) { identities.Clear(); anonymousCached = false; }
        }

        public static void Forget(IntPtr device)
        {
            lock (identities) { identities.Remove(device); anonymousCached = false; }
        }

        private static Identity Identify(IntPtr device)
        {
            lock (identities) return FindIdentity(device);
        }

        private static Identity FindIdentity(IntPtr device)
        {
            Identity previous;
            if (identities.TryGetValue(device, out previous)) return previous;
            uint size = (uint)Marshal.SizeOf(typeof(DeviceInfo));
            var info = new DeviceInfo { Size = size };
            if (GetInfo(device, DeviceInfoCommand, ref info, ref size) == uint.MaxValue) return null;
            Identity result = null;
            if (info.Type == HidDevice && info.UsagePage == 0x0d && info.Usage == 5)
            {
                uint chars = 0;
                if (GetName(device, DeviceNameCommand, null, ref chars) == uint.MaxValue || chars == 0 || chars > 32768) return null;
                var name = new StringBuilder((int)chars + 1);
                if (GetName(device, DeviceNameCommand, name, ref chars) == uint.MaxValue) return null;
                var path = name.ToString().ToUpperInvariant();
                bool bluetooth = path.Contains("VID&0001004C_") || path.Contains("00001124-0000-1000-8000-00805F9B34FB") || info.Vendor == 0x004c;
                bool apple = info.Vendor == 0x05ac || info.Vendor == 0x004c || path.Contains("VID_05AC&") || path.Contains("VID&0001004C_");
                bool a3120 = info.Product == 0x0324 || path.Contains("PID&0324") || path.Contains("PID_0324");
                bool otherMt2 = info.Product == 0x0265 || path.Contains("PID&0265") || path.Contains("PID_0265");
                if (apple && (a3120 || otherMt2))
                    result = new Identity { A3120 = a3120, Bluetooth = bluetooth };
            }
            // On resume, a newly enumerated collection can briefly have incomplete IDs.
            // Don't remember "not our device" for the whole lifetime of that handle.
            if (result != null || (info.Vendor != 0 && info.Product != 0 && info.UsagePage != 0 && info.Usage != 0))
                identities[device] = result;
            return result;
        }

        private static DeviceEntry[] ListDevices()
        {
            uint itemSize = (uint)Marshal.SizeOf(typeof(DeviceEntry));
            for (int attempt = 0; attempt < 3; ++attempt)
            {
                uint count = 0;
                if (GetRawInputDeviceList(null, ref count, itemSize) == uint.MaxValue || count > 16384) return null;
                if (count == 0) return new DeviceEntry[0];
                var devices = new DeviceEntry[count];
                uint filled = GetRawInputDeviceList(devices, ref count, itemSize);
                if (filled == uint.MaxValue) continue; // Hotplug may have changed the required size.
                if (devices.Length != filled) Array.Resize(ref devices, (int)filled);
                return devices;
            }
            return null;
        }

        private static int CountDevices(bool? bluetooth, IntPtr requiredDevice)
        {
            var devices = ListDevices();
            if (devices == null) return -1;
            int matching = 0;
            bool includesRequired = requiredDevice == IntPtr.Zero;
            foreach (var entry in devices)
            {
                if (entry.Type != HidDevice) continue;
                var id = Identify(entry.Handle);
                if (id == null || (bluetooth.HasValue ? id.Bluetooth != bluetooth.Value : !id.A3120)) continue;
                ++matching;
                if (entry.Handle == requiredDevice) includesRequired = true;
            }
            return includesRequired ? matching : 0;
        }

        internal struct AnonymousMatch
        {
            private IntPtr only;
            private bool ambiguous;
            public void Observe(IntPtr device, bool canSupplyReport, bool confirmedA3120)
            {
                if (!canSupplyReport) return;
                if (!confirmedA3120 || device == IntPtr.Zero || only != IntPtr.Zero) ambiguous = true;
                else only = device;
            }
            public IntPtr Result { get { return ambiguous ? IntPtr.Zero : only; } }
        }

        // RAWINPUTHEADER.hDevice may be null for precision touchpads. Never infer the
        // source from report length alone: compare every PTP collection's descriptor.
        internal static IntPtr AnonymousSource()
        {
            lock (identities)
            {
                int now = Environment.TickCount;
                // Failed enumeration while Bluetooth is reconnecting is not a stable
                // identity. Retry on a subsequent report within the same physical press.
                uint cacheMs = anonymousDevice == IntPtr.Zero ? 50u : 2000u;
                if (anonymousCached && unchecked((uint)(now - anonymousTick)) < cacheMs) return anonymousDevice;
                var match = new AnonymousMatch();
                var devices = ListDevices();
                if (devices != null) foreach (var entry in devices)
                {
                    if (entry.Type != HidDevice) continue;
                    uint size = (uint)Marshal.SizeOf(typeof(DeviceInfo));
                    var info = new DeviceInfo { Size = size };
                    if (GetInfo(entry.Handle, DeviceInfoCommand, ref info, ref size) == uint.MaxValue)
                    {
                        match.Observe(entry.Handle, true, false);
                        break;
                    }
                    if (info.UsagePage != 13 || info.Usage != 5) continue;
                    InspectAnonymousCandidate(entry.Handle, ref match);
                }
                anonymousDevice = match.Result;
                anonymousTick = now;
                anonymousCached = true;
                return anonymousDevice;
            }
        }

        private static void InspectAnonymousCandidate(IntPtr device, ref AnonymousMatch match)
        {
            const uint preparsed = 0x20000005;
            uint bytes = 0;
            bool possible = true, confirmed = false;
            try
            {
                if (GetPreparsed(device, preparsed, null, ref bytes) == uint.MaxValue || bytes == 0 || bytes > 1048576) return;
                var data = new byte[bytes];
                if (GetPreparsed(device, preparsed, data, ref bytes) == uint.MaxValue) return;
                HidCaps caps;
                if (HidP_GetCaps(data, out caps) < 0 || caps.UsagePage != 13 || caps.Usage != 5 || caps.InputBytes == 0) return;
                if (caps.InputBytes < ReportBytes) { possible = false; return; }
                // Inspect input records for report ID 5 even on other vendors: an
                // unrelated touchpad with a colliding report must block anonymous use.
                int pressure = 0, contactIds = 0, buttons = 0, force = 0;
                bool hasReport = false;
                for (int group = 0; group < 2; ++group)
                {
                    bool isButton = group == 1;
                    ushort count = isButton ? caps.InputButtons : caps.InputValues;
                    if (count == 0) continue;
                    if (count > 4096) return;
                    // HIDP_VALUE_CAPS and HIDP_BUTTON_CAPS are both 72 bytes. Their
                    // page, report ID, range flag and usage union have shared offsets.
                    var records = new byte[count * 72];
                    int status = isButton ? HidP_GetButtonCaps(0, records, ref count, data) : HidP_GetValueCaps(0, records, ref count, data);
                    if (status < 0 || count > records.Length / 72) return;
                    for (int i = 0; i < count; ++i)
                    {
                        int at = i * 72;
                        if (records[at + 2] != 5) continue;
                        hasReport = true;
                        int page = BitConverter.ToUInt16(records, at);
                        int first = BitConverter.ToUInt16(records, at + 56);
                        int last = records[at + 12] == 0 ? first : BitConverter.ToUInt16(records, at + 58);
                        if (isButton && page == 9 && first <= 1 && last >= 1) ++buttons;
                        if (isButton) continue;
                        int bits = BitConverter.ToUInt16(records, at + 18);
                        if (page == 13 && first == 0x30 && bits == 16) ++pressure;
                        if (page == 13 && first == 0x51 && bits == 32) ++contactIds;
                        if (page == 0x20 && first == 0x494 && bits == 16) ++force;
                    }
                }
                possible = hasReport;
                var id = FindIdentity(device);
                confirmed = id != null && id.A3120 && caps.InputBytes == ReportBytes &&
                    pressure == 5 && contactIds == 5 && buttons == 1 && force == 1;
            }
            finally { match.Observe(device, possible, confirmed); }
        }

        public static int AttachedCount() { return CountDevices(null, IntPtr.Zero); }

        internal static bool? TransportOf(IntPtr device)
        {
            var identity = Identify(device);
            return identity == null || !identity.A3120 ? (bool?)null : identity.Bluetooth;
        }

        // v2.3 exposes a shared actuator per transport; include Lightning MT2 as well as A3120.
        public static bool IsSoleOnTransport(IntPtr device, bool bluetooth) { return CountDevices(bluetooth, device) == 1; }

        public static PadFrame Read(IntPtr raw)
        {
            uint size = (uint)buffer.Length;
            uint used = GetRawInputData(raw, InputCommand, buffer, ref size, HeaderBytes);
            if (used == uint.MaxValue)
            {
                if (Marshal.GetLastWin32Error() != 122) return null;
                size = 0;
                if (GetRawInputData(raw, InputCommand, null, ref size, HeaderBytes) == uint.MaxValue || size <= buffer.Length || size > 262144) return null;
                buffer = new byte[size];
                used = GetRawInputData(raw, InputCommand, buffer, ref size, HeaderBytes);
            }
            int hidOffset = (int)HeaderBytes;
            if (used == uint.MaxValue || used < HeaderBytes + 8 || used > buffer.Length || BitConverter.ToUInt32(buffer, 0) != HidDevice) return null;
            var device = IntPtr.Size == 8 ? new IntPtr(BitConverter.ToInt64(buffer, 8)) : new IntPtr(BitConverter.ToInt32(buffer, 8));
            if (BitConverter.ToUInt32(buffer, hidOffset) != ReportBytes) return null;
            uint count = BitConverter.ToUInt32(buffer, hidOffset + 4);
            int offset = hidOffset + 8;
            if (count == 0 || count > (used - (uint)offset) / ReportBytes) return null;
            if (device == IntPtr.Zero)
            {
                if (buffer[offset] != 5) return null;
                device = AnonymousSource();
                if (device == IntPtr.Zero) return null;
            }
            var id = Identify(device);
            if (id == null || !id.A3120) return null;
            PadFrame head = null, tail = null;
            for (int i = 0; i < count; ++i, offset += ReportBytes)
            {
                var frame = Parse(buffer, offset, device, id.Bluetooth);
                if (frame == null) continue;
                if (head == null) head = frame;
                else tail.Next = frame;
                tail = frame;
            }
            return head;
        }

        internal static PadFrame Parse(byte[] bytes, int offset, IntPtr device, bool bluetooth)
        {
            if (bytes == null || offset < 0 || offset > bytes.Length - ReportBytes || bytes[offset] != 5) return null;
            var frame = new PadFrame { Device = device, Bluetooth = bluetooth, Button = (bytes[offset + 111] & 1) != 0 };
            int reported = frame.ReportedSlots = bytes[offset + 108];
            if (reported > 5) return frame;
            for (int i = 0; i < reported; ++i)
            {
                int slot = offset + 1 + i * SlotBytes;
                byte flags = bytes[slot];
                if ((flags & 2) == 0)
                {
                    // The v2.3 driver copies the Apple type-5 contact's 4-bit slot ID.
                    // A finger's final report can still include that slot with TipSwitch clear.
                    int liftedId = BitConverter.ToInt32(bytes, slot + 1);
                    if ((uint)liftedId < 16) frame.LiftedSlotMask |= 1 << liftedId;
                    continue;
                }
                ++frame.Count;
                if (frame.Count != 1) continue;
                frame.Id = BitConverter.ToInt32(bytes, slot + 1);
                frame.X = BitConverter.ToUInt16(bytes, slot + 5);
                frame.Y = BitConverter.ToUInt16(bytes, slot + 7);
                frame.Pressure = BitConverter.ToUInt16(bytes, slot + 13);
                frame.Valid = (flags & 1) != 0 && bytes[slot + 19] != 6 && frame.Pressure <= 255;
            }
            frame.Valid = frame.Valid && frame.Count == 1;
            return frame;
        }
    }

    internal enum GestureAction { None, Down, Deep, DeepRelease, Up, Cancelled }

    internal sealed class Gesture
    {
        private enum Phase { Idle, AwaitingContact, Tracking, Deep, ReturnedToFirstStage, Blocked }
        private const int MaxReleaseHysteresis = 12; // Native 0..255 pressure units.
        private const uint ContactGraceMs = 120;
        private const int MinClippedRise = 6;
        private Phase phase;
        private int finger, startX, startY, startPressure, pointerX, pointerY, releasePressure;
        private int firstButtonTick, pendingSlotMask;
        private bool keepHeldContact, missingHeldContact;
        private int missingSince;
        public IntPtr Device { get; private set; }
        internal bool IsDeep { get { return phase == Phase.Deep; } }

        public void Reset(IntPtr heldDevice = default(IntPtr))
        {
            Device = heldDevice;
            phase = heldDevice == IntPtr.Zero ? Phase.Idle : Phase.Blocked;
            keepHeldContact = missingHeldContact = false;
        }

        internal void HoldThroughContactGap() { keepHeldContact = phase == Phase.Deep || phase == Phase.ReturnedToFirstStage; }
        internal bool WaitingForHeldContact { get { return missingHeldContact; } }
        internal bool ExpireHeldContact(int tick)
        {
            if (!missingHeldContact || unchecked((uint)(tick - missingSince)) < ContactGraceMs) return false;
            missingHeldContact = false;
            phase = Phase.Blocked;
            return true;
        }

        public GestureAction Update(PadFrame frame, int pressureThreshold, int pressureRise, int cursorX, int cursorY,
            int pressureCeiling = byte.MaxValue, bool requireFullRise = false)
        {
            return UpdateAt(frame, pressureThreshold, pressureRise, cursorX, cursorY, Environment.TickCount, pressureCeiling, requireFullRise);
        }

        internal GestureAction UpdateAt(PadFrame frame, int pressureThreshold, int pressureRise, int cursorX, int cursorY, int tick,
            int pressureCeiling = byte.MaxValue, bool requireFullRise = false)
        {
            if (phase != Phase.Idle && frame.Device != Device) return GestureAction.None;
            if (!frame.Button)
            {
                bool announced = phase == Phase.Tracking || phase == Phase.Deep || phase == Phase.ReturnedToFirstStage;
                bool sameContact = frame.Valid && frame.Count == 1 && frame.Id == finger;
                bool lifted = frame.Count == 0 && (frame.ReportedSlots == 0 ||
                    (frame.ReportedSlots <= 5 && (uint)finger < 16 && (frame.LiftedSlotMask & (1 << finger)) != 0));
                Reset();
                if (!announced) return GestureAction.None;
                // A single input frame can cross both thresholds. The hardware already
                // produces the physical release click; never replay a missing 2->1 frame.
                return sameContact || lifted ? GestureAction.Up : GestureAction.Cancelled;
            }
            if (phase == Phase.Blocked) return GestureAction.None;
            if (phase == Phase.Idle)
            {
                Device = frame.Device;
                firstButtonTick = tick;
                pointerX = cursorX;
                pointerY = cursorY;
                pendingSlotMask = 0;
                phase = Phase.AwaitingContact;
            }
            if (phase == Phase.AwaitingContact)
            {
                // The surface-button bit and TipSwitch are independent. Accept a brief
                // empty lead-in, but don't re-arm after a palm, multitouch, or movement.
                if (unchecked((uint)(tick - firstButtonTick)) > ContactGraceMs ||
                    Math.Abs(cursorX - pointerX) > 4 || Math.Abs(cursorY - pointerY) > 4)
                { phase = Phase.Blocked; return GestureAction.None; }
                if (frame.Count == 0 && frame.ReportedSlots <= 1)
                {
                    if (pendingSlotMask != 0 && frame.LiftedSlotMask != 0 && pendingSlotMask != frame.LiftedSlotMask)
                        phase = Phase.Blocked;
                    pendingSlotMask |= frame.LiftedSlotMask;
                    return GestureAction.None;
                }
                if (!frame.Valid || frame.Count != 1 || (pendingSlotMask != 0 &&
                    ((uint)frame.Id >= 16 || (pendingSlotMask & (1 << frame.Id)) == 0)))
                { phase = Phase.Blocked; return GestureAction.None; }
                phase = Phase.Tracking;
                finger = frame.Id;
                startX = frame.X;
                startY = frame.Y;
                startPressure = frame.Pressure;
                return GestureAction.Down;
            }
            // An accepted second stage follows the physical button. A brief gap
            // can recover on the same finger, without synthesizing a release.
            if (keepHeldContact && frame.Count == 0 && (frame.ReportedSlots == 0 ||
                (frame.ReportedSlots == 1 && (uint)finger < 16 && frame.LiftedSlotMask == (1 << finger))))
            {
                if (!missingHeldContact) { missingHeldContact = true; missingSince = tick; }
                return ExpireHeldContact(tick) ? GestureAction.Cancelled : GestureAction.None;
            }
            if (ExpireHeldContact(tick)) return GestureAction.Cancelled;
            missingHeldContact = false;
            if (!frame.Valid || frame.Count != 1 || frame.Id != finger)
            {
                phase = Phase.Blocked;
                return GestureAction.Cancelled;
            }
            if (phase == Phase.Deep)
            {
                if (frame.Pressure > releasePressure) return GestureAction.None;
                phase = Phase.ReturnedToFirstStage;
                return GestureAction.DeepRelease;
            }
            if (phase == Phase.ReturnedToFirstStage) return GestureAction.None;
            if (Math.Abs(frame.X - startX) > 200 || Math.Abs(frame.Y - startY) > 200 ||
                Math.Abs(cursorX - pointerX) > 4 || Math.Abs(cursorY - pointerY) > 4)
            {
                phase = Phase.Blocked;
                return GestureAction.Cancelled;
            }
            int rise = Math.Max(1, pressureRise);
            // A custom minimum is measured from the original physical click.
            if (requireFullRise && startPressure + rise > pressureCeiling) return GestureAction.None;
            if (startPressure + rise > pressureCeiling &&
                pressureCeiling - startPressure < Math.Min(MinClippedRise,rise))
            {
                // Starting at the sensor ceiling provides no evidence of continuing
                // force. Only re-anchor once easing leaves room for a full new rise.
                if (frame.Pressure <= pressureCeiling - rise) startPressure = frame.Pressure;
                return GestureAction.None;
            }
            int trigger = Math.Max(pressureThreshold, Math.Min(pressureCeiling, startPressure + rise));
            if (frame.Pressure < trigger) return GestureAction.None;
            // Freeze the exit threshold for this press. Keep a dead band even when
            // the pressure samples dither, but leave room above the original down force.
            int hysteresis = Math.Min(MaxReleaseHysteresis, Math.Max(1, (trigger - startPressure) / 2));
            releasePressure = trigger - hysteresis;
            phase = Phase.Deep;
            return GestureAction.Deep;
        }
    }
}
