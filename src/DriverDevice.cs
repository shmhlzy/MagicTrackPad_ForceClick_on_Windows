using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;

namespace TrackpadForceClick
{
    internal sealed class DriverBattery
    {
        internal readonly int Percent;
        internal readonly bool Bluetooth;
        internal readonly string Detail;
        internal readonly bool NeedsAuthorization;

        internal DriverBattery(int percent, bool bluetooth, string detail, bool needsAuthorization = false)
        {
            Percent = percent;
            Bluetooth = bluetooth;
            Detail = detail;
            NeedsAuthorization = needsAuthorization;
        }
    }

    internal static class DriverDevice
    {
        // v2.3 control endpoints. The Bluetooth haptic-only endpoint cannot read
        // battery or reload settings, even when regular applications may use it.
        private const string BluetoothControl = @"\\.\AmtPtpControlDeviceUm";
        private const string UsbControl = "AmtPtpControlPanelUsbUmInterface";
        private const uint BluetoothReload = 0x00222000;
        private const uint BluetoothBattery = 0x00222004;
        private const byte UsbReload = 0;
        private const byte UsbBattery = 1;
        private const int AccessDenied = 5, NotReady = 21, GeneralFailure = 31, NotSupported = 50, BrokenPipe = 109;
        private const int NotConnected = 1167, TimedOut = 1460, InvalidDeviceState = 5023;
        private const uint DeviceListFlags = 0x00000101; // Present devices of the HID enumerator.
        private const uint Started = 0x00000008, ConfigBufferSmall = 0x1a, PropertyTypeByte = 3;
        private const string BluetoothIdPrefix = @"HID\{00001124-0000-1000-8000-00805F9B34FB}_VID&0001004C_PID&";

        [StructLayout(LayoutKind.Sequential)]
        private struct DevicePropertyKey
        {
            public Guid Format;
            public uint Id;
        }

        private static readonly DevicePropertyKey BatteryLife = new DevicePropertyKey
        {
            Format = new Guid("49cd1f76-5626-4b17-a4e8-18b4aa1a2213"), Id = 10
        };

        [DllImport("cfgmgr32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
        private static extern uint CM_Get_Device_ID_List_SizeW(out uint length, string enumerator, uint flags);

        [DllImport("cfgmgr32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
        private static extern uint CM_Get_Device_ID_ListW(string enumerator, IntPtr buffer, uint length, uint flags);

        [DllImport("cfgmgr32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
        private static extern uint CM_Locate_DevNodeW(out uint node, string deviceId, uint flags);

        [DllImport("cfgmgr32.dll", ExactSpelling = true)]
        private static extern uint CM_Get_DevNode_Status(out uint status, out uint problem, uint node, uint flags);

        [DllImport("cfgmgr32.dll", ExactSpelling = true)]
        private static extern uint CM_Get_DevNode_PropertyW(uint node, ref DevicePropertyKey key, out uint type,
            [Out] byte[] buffer, ref uint length, uint flags);

        [DllImport("kernel32.dll", SetLastError = true, ExactSpelling = true, CharSet = CharSet.Unicode)]
        private static extern SafeFileHandle CreateFileW(string name, uint access, uint share, IntPtr security,
            uint disposition, uint flags, IntPtr template);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool DeviceIoControl(SafeFileHandle handle, uint command, IntPtr input, uint inputLength,
            [Out] byte[] output, uint outputLength, out uint returned, IntPtr overlapped);

        internal static DriverBattery ReadBattery(bool? preferredBluetooth)
        {
            bool bluetoothFirst = preferredBluetooth != false;
            DriverBattery first = bluetoothFirst ? ReadBluetoothBattery() : ReadUsbBattery();
            if (first.Percent >= 0) return first;
            DriverBattery second = bluetoothFirst ? ReadUsbBattery() : ReadBluetoothBattery();
            if (second.Percent >= 0) return second;
            return new DriverBattery(-1, bluetoothFirst, first.Detail + "；" + second.Detail,
                first.NeedsAuthorization || second.NeedsAuthorization);
        }

        internal static bool? DetectTransport()
        {
            bool bluetooth = RawPadInput.IsSoleOnTransport(IntPtr.Zero, true);
            bool usb = RawPadInput.IsSoleOnTransport(IntPtr.Zero, false);
            return bluetooth == usb ? (bool?)null : bluetooth;
        }

        internal static string Reload(bool bluetooth, out bool acknowledged)
        {
            acknowledged = false;
            if (bluetooth)
            {
                var devices = GetStartedBluetoothTrackpads();
                if (devices == null || devices.Count > 1) return "蓝牙设备无法唯一确认，重连后读取已保存设置";
                if (devices.Count == 0) return "蓝牙未连接，连接后读取已保存设置";
                int result = RequestBluetooth(BluetoothReload, null);
                // The Bluetooth control code does not report the firmware result.
                acknowledged = result == 0;
                return acknowledged ? "已通知蓝牙驱动重载" : FormatFailure("蓝牙", result, "重载");
            }

            if (!RawPadInput.IsSoleOnTransport(IntPtr.Zero, false))
                return "未检测到唯一的 USB 妙控板，重连后读取已保存设置";
            int ignored;
            int usbResult = RequestUsb(UsbReload, out ignored);
            acknowledged = usbResult == 0;
            return acknowledged ? "USB 驱动已确认重载" : FormatFailure("USB", usbResult, "重载");
        }

        private static DriverBattery ReadBluetoothBattery()
        {
            var devices = GetStartedBluetoothTrackpads();
            if (devices == null || devices.Count > 1)
                return new DriverBattery(-1, true, "蓝牙设备无法唯一确认");
            if (devices.Count == 0) return new DriverBattery(-1, true, "蓝牙未连接");

            var key = BatteryLife;
            var reading = new byte[1];
            uint length = 1, type;
            if (CM_Get_DevNode_PropertyW(devices[0], ref key, out type, reading, ref length, 0) == 0 &&
                type == PropertyTypeByte && length == 1 && reading[0] <= 100)
                return new DriverBattery(reading[0], true, "Windows 最近收到的蓝牙电量");

            var response = new byte[4];
            int result = RequestBluetooth(BluetoothBattery, response);
            if (result == 0)
            {
                uint percent = BitConverter.ToUInt32(response, 0);
                if (percent <= 100) return new DriverBattery((int)percent, true, "蓝牙驱动最近记录的电量");
                result = NotReady;
            }
            if (result == AccessDenied)
                return new DriverBattery(-1, true, "Windows 尚未收到蓝牙电量", true);
            return new DriverBattery(-1, true, FormatFailure("蓝牙", result, "读取电量"));
        }

        private static DriverBattery ReadUsbBattery()
        {
            if (!RawPadInput.IsSoleOnTransport(IntPtr.Zero, false))
                return new DriverBattery(-1, false, "未检测到唯一的 USB 妙控板");
            int percent;
            int result = RequestUsb(UsbBattery, out percent);
            if (result == 0 && percent <= 100) return new DriverBattery(percent, false, "USB 驱动读取的电量");
            return new DriverBattery(-1, false, FormatFailure("USB", result == 0 ? NotReady : result, "读取电量"), result == AccessDenied);
        }

        private static List<uint> GetStartedBluetoothTrackpads()
        {
            for (int attempt = 0; attempt < 3; ++attempt)
            {
                uint length;
                uint result = CM_Get_Device_ID_List_SizeW(out length, "HID", DeviceListFlags);
                if (result == ConfigBufferSmall) continue;
                if (result != 0 || length > 262144) return null;
                var devices = new List<uint>();
                if (length <= 1) return devices;
                IntPtr buffer = Marshal.AllocHGlobal(checked((int)length * 2));
                try
                {
                    result = CM_Get_Device_ID_ListW("HID", buffer, length, DeviceListFlags);
                    if (result == ConfigBufferSmall) continue;
                    if (result != 0) return null;
                    string ids = Marshal.PtrToStringUni(buffer, (int)length);
                    int end = ids.IndexOf("\0\0", StringComparison.Ordinal);
                    if (end >= 0) ids = ids.Substring(0, end);
                    foreach (string id in ids.Split('\0'))
                    {
                        if (!id.StartsWith(BluetoothIdPrefix + @"0324&Col01\", StringComparison.OrdinalIgnoreCase) &&
                            !id.StartsWith(BluetoothIdPrefix + @"0265&Col01\", StringComparison.OrdinalIgnoreCase)) continue;
                        uint node, status, problem;
                        if (CM_Locate_DevNodeW(out node, id, 0) == 0 &&
                            CM_Get_DevNode_Status(out status, out problem, node, 0) == 0 && (status & Started) != 0)
                            devices.Add(node);
                    }
                    return devices;
                }
                finally { Marshal.FreeHGlobal(buffer); }
            }
            return null;
        }

        private static int RequestBluetooth(uint command, byte[] output)
        {
            // SECURITY_SQOS_PRESENT with SECURITY_ANONYMOUS, as in the haptic client.
            using (var handle = CreateFileW(BluetoothControl, 0xc0000000, 3, IntPtr.Zero, 3, 0x00100000, IntPtr.Zero))
            {
                if (handle.IsInvalid) return Marshal.GetLastWin32Error();
                uint length = output == null ? 0u : (uint)output.Length;
                uint returned;
                if (!DeviceIoControl(handle, command, IntPtr.Zero, 0, output, length, out returned, IntPtr.Zero))
                    return Marshal.GetLastWin32Error();
                return returned == length ? 0 : NotReady;
            }
        }

        private static int RequestUsb(byte command, out int value)
        {
            value = 0;
            try
            {
                using (var pipe = new NamedPipeClientStream(".", UsbControl, PipeDirection.InOut,
                    PipeOptions.Asynchronous, TokenImpersonationLevel.Anonymous))
                {
                    pipe.Connect(300);
                    Task<byte[]> exchange = ExchangeUsb(pipe, command);
                    if (Task.WhenAny(exchange, Task.Delay(command == UsbReload ? 5500 : 2000)).GetAwaiter().GetResult() != exchange)
                    {
                        // Disposing the pipe cancels pending I/O. Observe its eventual failure.
                        exchange.ContinueWith(task => task.Exception.Handle(error => true), TaskContinuationOptions.OnlyOnFaulted);
                        return TimedOut;
                    }
                    byte[] response = exchange.GetAwaiter().GetResult();
                    if (response == null) return BrokenPipe;
                    if (response[0] == 0xfe) return NotSupported;
                    if (response[0] != 0) return GeneralFailure;
                    value = response[1];
                    return 0;
                }
            }
            catch (UnauthorizedAccessException) { return AccessDenied; }
            catch (TimeoutException) { return TimedOut; }
            catch (IOException ex) { return ex.HResult & 0xffff; }
        }

        private static async Task<byte[]> ExchangeUsb(NamedPipeClientStream pipe, byte command)
        {
            await pipe.WriteAsync(new[] { command }, 0, 1).ConfigureAwait(false);
            var response = new byte[2];
            int offset = 0;
            while (offset < response.Length)
            {
                int read = await pipe.ReadAsync(response, offset, response.Length - offset).ConfigureAwait(false);
                if (read == 0) return null;
                offset += read;
            }
            return response;
        }

        private static string FormatFailure(string transport, int error, string action)
        {
            if (error == 2 || error == 3 || error == InvalidDeviceState || error == NotConnected)
                return transport + " 驱动接口尚未连接";
            if (error == NotReady) return transport + " 驱动暂未提供结果";
            if (error == AccessDenied) return transport + " " + action + "需要管理员权限";
            if (error == NotSupported) return transport + " 驱动不支持此" + action + "请求";
            if (error == TimedOut) return transport + " " + action + "超时";
            return string.Format("{0} {1}失败（{2}）", transport, action, error);
        }
    }
}
