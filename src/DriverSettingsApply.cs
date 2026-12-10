using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.IO.Pipes;
using System.Text;

namespace TrackpadForceClick
{
    internal sealed class DriverApplyResult
    {
        internal readonly bool Saved;
        internal readonly bool UsbReloaded, BluetoothReloaded;
        internal readonly bool UsbWritten, BluetoothWritten;
        internal readonly string Message;

        internal DriverApplyResult(bool saved, string message, bool usbReloaded = false, bool bluetoothReloaded = false,
            bool usbWritten = false, bool bluetoothWritten = false)
        {
            Saved = saved;
            Message = message;
            UsbReloaded = usbReloaded;
            BluetoothReloaded = bluetoothReloaded;
            UsbWritten = usbWritten;
            BluetoothWritten = bluetoothWritten;
        }
    }

    internal static class DriverSettingsApply
    {
        private const string ApplySwitch = "--apply-driver-settings";
        private const string BatterySwitch = "--read-driver-battery";
        private const byte Ready = 0x79;
        private const int MaxSettings = 9;
        private const int MaxResponse = 4096;
        private const int RecordSize = 5;

        private static string PipeName(string nonce) { return "TrackpadForceClick.DriverSettings." + nonce; }

        internal static DriverApplyResult Apply(IDictionary<DriverSetting, int> changes)
        {
            byte[] request = Encode(changes);
            if (request == null) return new DriverApplyResult(false, "驱动设置值无效，请检查后重试。");
            try
            {
                bool saved;
                byte[] message = Exchange(ApplySwitch, request, 26000, out saved);
                if (message.Length < 2 || message[0] > 15) throw new IOException("助手重载状态无效。");
                return new DriverApplyResult(saved, Encoding.UTF8.GetString(message, 1, message.Length - 1),
                    (message[0] & 1) != 0, (message[0] & 2) != 0, (message[0] & 4) != 0, (message[0] & 8) != 0);
            }
            catch (Win32Exception e)
            {
                return new DriverApplyResult(false, e.NativeErrorCode == 1223 ? "已取消驱动设置授权。" : "无法启动驱动设置助手。" + e.Message);
            }
            catch (Exception e) { return new DriverApplyResult(false, "无法确认驱动设置结果。" + e.Message); }
        }

        internal static DriverBattery ReadBattery(bool? preferredBluetooth)
        {
            try
            {
                bool available;
                byte mode = preferredBluetooth == null ? (byte)0 : preferredBluetooth.Value ? (byte)1 : (byte)2;
                byte[] response = Exchange(BatterySwitch, new[] { mode }, 8000, out available);
                if (response.Length < 2 || response[0] > 1 || (available && response[1] > 100))
                    throw new IOException("助手电量结果无效。");
                return new DriverBattery(available ? response[1] : -1, response[0] == 1,
                    Encoding.UTF8.GetString(response, 2, response.Length - 2));
            }
            catch (Win32Exception e)
            {
                return new DriverBattery(-1, preferredBluetooth != false,
                    e.NativeErrorCode == 1223 ? "已取消电量读取授权" : "无法启动电量读取助手。" + e.Message, true);
            }
            catch (Exception e) { return new DriverBattery(-1, preferredBluetooth != false, "无法读取电量。" + e.Message); }
        }

        private static byte[] Exchange(string command, byte[] request, int responseTimeout, out bool success)
        {
            string nonce = Guid.NewGuid().ToString("N");
            using (var server = ElevatedPipe.CreateServer(PipeName(nonce), true))
            {
                var pending = ElevatedPipe.WaitForConnection(server);
                using (var child = ElevatedPipe.Start(command, nonce))
                    ElevatedPipe.Accept(server, pending, child, Ready);
                if (!ElevatedPipe.Write(server, request, 1500)) throw new IOException("无法发送请求。");
                var header = new byte[3];
                if (!ElevatedPipe.ReadExact(server, header, responseTimeout)) throw new IOException("助手未返回结果。");
                int size = header[1] | header[2] << 8;
                if (header[0] > 1 || size == 0 || size > MaxResponse) throw new IOException("助手结果无效。");
                var message = new byte[size];
                if (!ElevatedPipe.ReadExact(server, message, 1500)) throw new IOException("助手结果不完整。");
                success = header[0] == 1;
                return message;
            }
        }

        internal static byte[] Encode(IDictionary<DriverSetting, int> changes)
        {
            if (changes == null || changes.Count < 1 || changes.Count > MaxSettings || !DriverSettingsStore.IsValidChanges(changes))
                return null;
            var data = new byte[1 + changes.Count * RecordSize];
            data[0] = (byte)changes.Count;
            int offset = 1;
            foreach (var change in changes)
            {
                data[offset] = (byte)change.Key;
                byte[] value = BitConverter.GetBytes(change.Value);
                Buffer.BlockCopy(value, 0, data, offset + 1, value.Length);
                offset += RecordSize;
            }
            return data;
        }

        internal static Dictionary<DriverSetting, int> Decode(byte[] records)
        {
            if (records == null || records.Length == 0 || records.Length > MaxSettings * RecordSize || records.Length % RecordSize != 0)
                return null;
            var changes = new Dictionary<DriverSetting, int>();
            for (int offset = 0; offset < records.Length; offset += RecordSize)
            {
                var key = (DriverSetting)records[offset];
                if (changes.ContainsKey(key)) return null;
                changes.Add(key, BitConverter.ToInt32(records, offset + 1));
            }
            return DriverSettingsStore.IsValidChanges(changes) ? changes : null;
        }

        internal static bool RunHelperIfRequested(string[] args)
        {
            if (args.Length == 0 || (args[0] != ApplySwitch && args[0] != BatterySwitch)) return false;
            int parent;
            Guid nonce;
            if (args.Length != 3 || !int.TryParse(args[1], NumberStyles.None, CultureInfo.InvariantCulture, out parent)
                || parent <= 0 || !Guid.TryParseExact(args[2], "N", out nonce)) return true;
            try
            {
                using (var client = ElevatedPipe.ConnectToParent(PipeName(nonce.ToString("N")), parent))
                {
                    if (client == null || !ElevatedPipe.Write(client, new[] { Ready }, 1500)) return true;
                    var first = new byte[1];
                    if (!ElevatedPipe.ReadExact(client, first, 3000)) return true;
                    if (args[0] == BatterySwitch)
                    {
                        if (first[0] <= 2) SendBattery(client, first[0]);
                        return true;
                    }
                    if (first[0] == 0 || first[0] > MaxSettings) return true;
                    var records = new byte[first[0] * RecordSize];
                    if (!ElevatedPipe.ReadExact(client, records, 3000)) return true;
                    var changes = Decode(records);
                    var result = changes == null ? new DriverApplyResult(false, "驱动设置值无效。") : WriteAndReload(changes);
                    byte[] text = Encoding.UTF8.GetBytes(result.Message);
                    if (text.Length >= MaxResponse) text = Encoding.UTF8.GetBytes("请重新读取驱动设置以查看当前状态。");
                    byte flags = (byte)((result.UsbReloaded ? 1 : 0) | (result.BluetoothReloaded ? 2 : 0) |
                        (result.UsbWritten ? 4 : 0) | (result.BluetoothWritten ? 8 : 0));
                    var message = new byte[text.Length + 1];
                    message[0] = flags;
                    Buffer.BlockCopy(text, 0, message, 1, text.Length);
                    Reply(client, result.Saved, message);
                }
            }
            catch (Exception) { }
            return true;
        }

        private static DriverApplyResult WriteAndReload(Dictionary<DriverSetting, int> changes)
        {
            bool usb, bluetooth;
            string error;
            bool saved = DriverSettingsStore.Write(changes, out usb, out bluetooth, out error);
            var message = new List<string>();
            bool usbReloaded = false, bluetoothReloaded = false;
            if (saved) message.Add("已保存驱动设置。");
            else message.Add(string.IsNullOrEmpty(error) ? "部分或全部驱动设置未能保存。" : error);
            if (bluetooth) message.Add(Reload(true, out bluetoothReloaded));
            if (usb) message.Add(Reload(false, out usbReloaded));
            if (changes.ContainsKey(DriverSetting.FeedbackClick) && ((usb && !usbReloaded) || (bluetooth && !bluetoothReloaded)))
                message.Add("未确认重载的连接会在妙控板重连后切换两段档位。");
            if ((usb || bluetooth) && changes.ContainsKey(DriverSetting.AllowNonAdminAccess))
                message.Add("重新连接妙控板以应用新的访问权限。");
            return new DriverApplyResult(saved, string.Join(Environment.NewLine, message), usbReloaded, bluetoothReloaded, usb, bluetooth);
        }

        private static string Reload(bool bluetooth, out bool acknowledged)
        {
            try { return DriverDevice.Reload(bluetooth, out acknowledged); }
            catch (Exception)
            {
                acknowledged = false;
                return (bluetooth ? "蓝牙" : "USB") + "重载失败。重新连接后会读取已保存的设置。";
            }
        }

        private static void SendBattery(PipeStream client, byte mode)
        {
            var battery = DriverDevice.ReadBattery(mode == 0 ? (bool?)null : mode == 1);
            byte[] detail = Encoding.UTF8.GetBytes(battery.Detail ?? "");
            if (detail.Length > MaxResponse - 2) detail = Encoding.UTF8.GetBytes("电量读取的详细信息过长。");
            var message = new byte[detail.Length + 2];
            message[0] = battery.Bluetooth ? (byte)1 : (byte)0;
            message[1] = battery.Percent < 0 ? byte.MaxValue : (byte)battery.Percent;
            Buffer.BlockCopy(detail, 0, message, 2, detail.Length);
            Reply(client, battery.Percent >= 0, message);
        }

        private static void Reply(PipeStream client, bool successful, byte[] data)
        {
            if (data.Length == 0 || data.Length > MaxResponse) throw new IOException("助手结果大小无效。");
            var response = new byte[3 + data.Length];
            response[0] = successful ? (byte)1 : (byte)0;
            response[1] = (byte)(data.Length & 0xff);
            response[2] = (byte)(data.Length >> 8);
            Buffer.BlockCopy(data, 0, response, 3, data.Length);
            ElevatedPipe.Write(client, response, 1500);
        }
    }
}
