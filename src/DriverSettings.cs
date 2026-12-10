using System;
using System.Collections.Generic;
using System.IO;
using System.Security;
using Microsoft.Win32;

namespace TrackpadForceClick
{
    internal enum DriverSetting : byte
    {
        FeedbackClick = 1,
        FeedbackRelease,
        StopPressure,
        StopSize,
        IgnoreButtonFinger,
        IgnoreNearFingers,
        PalmRejection,
        InvertMovement,
        AllowNonAdminAccess
    }

    internal sealed class DriverSettings
    {
        internal readonly Dictionary<DriverSetting, int> Values;
        internal readonly bool ButtonDisabled;

        internal DriverSettings(Dictionary<DriverSetting, int> values, bool buttonDisabled)
        {
            Values = values;
            ButtonDisabled = buttonDisabled;
        }

        internal int Get(DriverSetting setting)
        {
            int value;
            if (Values.TryGetValue(setting, out value)) return value;

            // v2.3 USB and Bluetooth driver defaults used when a DWORD is absent.
            switch (setting)
            {
                case DriverSetting.FeedbackClick: return 0x08081e;
                case DriverSetting.FeedbackRelease: return 0x020218;
                case DriverSetting.StopPressure:
                case DriverSetting.StopSize: return -1;
                case DriverSetting.IgnoreNearFingers: return 1;
                case DriverSetting.IgnoreButtonFinger:
                case DriverSetting.PalmRejection:
                case DriverSetting.InvertMovement:
                case DriverSetting.AllowNonAdminAccess: return 0;
                default: throw new ArgumentOutOfRangeException("setting");
            }
        }
    }

    internal sealed class DriverSettingsSnapshot
    {
        internal readonly DriverSettings Usb;
        internal readonly DriverSettings Bluetooth;
        internal readonly string Error;

        internal DriverSettingsSnapshot(DriverSettings usb, DriverSettings bluetooth, string error)
        {
            Usb = usb;
            Bluetooth = bluetooth;
            Error = error;
        }
    }

    internal static class DriverSettingsStore
    {
        private const string UsbService = @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\WUDF\Services\AmtPtpDeviceUsbUm";
        private const string BluetoothService = @"SYSTEM\CurrentControlSet\Services\AmtPtpHidFilter";
        private const string Parameters = "Parameters";
        private static readonly DriverSetting[] Settings = (DriverSetting[])Enum.GetValues(typeof(DriverSetting));

        internal static DriverSettingsSnapshot Read()
        {
            var errors = new List<string>();
            try
            {
                using (var machine = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64))
                {
                    var usb = ReadService(machine, UsbService, "USB", errors);
                    var bluetooth = ReadService(machine, BluetoothService, "蓝牙", errors);
                    return new DriverSettingsSnapshot(usb, bluetooth, string.Join("；", errors));
                }
            }
            catch (Exception ex)
            {
                if (!RegistryError(ex)) throw;
                return new DriverSettingsSnapshot(null, null, "读取驱动设置失败：" + ex.Message);
            }
        }

        internal static bool IsValidChanges(IDictionary<DriverSetting, int> changes)
        {
            if (changes == null || changes.Count == 0) return false;
            foreach (var change in changes)
            {
                switch (change.Key)
                {
                    case DriverSetting.FeedbackClick:
                    case DriverSetting.FeedbackRelease:
                        break;
                    case DriverSetting.StopPressure:
                    case DriverSetting.StopSize:
                        if (change.Value < -1) return false;
                        break;
                    case DriverSetting.IgnoreButtonFinger:
                    case DriverSetting.IgnoreNearFingers:
                    case DriverSetting.PalmRejection:
                    case DriverSetting.InvertMovement:
                    case DriverSetting.AllowNonAdminAccess:
                        if (change.Value != 0 && change.Value != 1) return false;
                        break;
                    default:
                        return false;
                }
            }

            int click, release;
            bool hasClick = changes.TryGetValue(DriverSetting.FeedbackClick, out click);
            bool hasRelease = changes.TryGetValue(DriverSetting.FeedbackRelease, out release);
            return !hasClick && !hasRelease || hasClick && hasRelease && IsFeedbackPreset(click, release);
        }

        internal static bool Write(IDictionary<DriverSetting, int> changes, out bool usbWritten,
            out bool bluetoothWritten, out string error)
        {
            usbWritten = bluetoothWritten = false;
            var pending = changes == null ? null : new Dictionary<DriverSetting, int>(changes);
            if (!IsValidChanges(pending))
            {
                error = "驱动设置超出支持范围，或缺少配套的按下与松开反馈值。";
                return false;
            }

            var errors = new List<string>();
            try
            {
                using (var machine = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64))
                    WriteServices(machine, UsbService, BluetoothService, pending, errors, out usbWritten, out bluetoothWritten);
            }
            catch (Exception ex)
            {
                if (!RegistryError(ex)) throw;
                errors.Add("写入驱动设置失败：" + ex.Message);
            }

            if (!usbWritten && !bluetoothWritten && errors.Count == 0)
                errors.Add("未找到已注册的妙控板 USB 或蓝牙驱动。");
            error = string.Join("；", errors);
            return errors.Count == 0;
        }

        private static DriverSettings ReadService(RegistryKey machine, string path, string label, List<string> errors)
        {
            try
            {
                using (var service = machine.OpenSubKey(path))
                {
                    if (service == null) return null;
                    var values = new Dictionary<DriverSetting, int>();
                    using (var key = service.OpenSubKey(Parameters))
                    {
                        if (key == null) return new DriverSettings(values, false);
                        foreach (var setting in Settings)
                        {
                            var value = ReadDword(key, setting.ToString(), label, errors);
                            if (value.HasValue) values.Add(setting, value.Value);
                        }
                        return new DriverSettings(values, ReadDword(key, "ButtonDisabled", label, errors).GetValueOrDefault() != 0);
                    }
                }
            }
            catch (Exception ex)
            {
                if (!RegistryError(ex)) throw;
                errors.Add("读取" + label + "驱动设置失败：" + ex.Message);
                return null;
            }
        }

        private static int? ReadDword(RegistryKey key, string name, string label, List<string> errors)
        {
            var value = key.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
            if (value is int) return (int)value;
            if (value != null) errors.Add(label + "设置 " + name + " 的注册表类型无效。");
            return null;
        }

        internal static void WriteServices(RegistryKey machine, string usbPath, string bluetoothPath,
            IDictionary<DriverSetting, int> changes, List<string> errors, out bool usbWritten, out bool bluetoothWritten)
        {
            usbWritten = bluetoothWritten = false;
            var undo = new Stack<Action>();
            RegistryKey usb = null, bluetooth = null;
            string label = "USB";
            try
            {
                usb = OpenParameters(machine, usbPath);
                label = "蓝牙";
                bluetooth = OpenParameters(machine, bluetoothPath);
                label = "USB";
                WriteValues(usb, changes, undo);
                label = "蓝牙";
                WriteValues(bluetooth, changes, undo);
                usbWritten = usb != null;
                bluetoothWritten = bluetooth != null;
            }
            catch (Exception ex)
            {
                if (!RegistryError(ex)) throw;
                errors.Add("写入" + label + "驱动设置失败：" + ex.Message);
                while (undo.Count != 0)
                {
                    try { undo.Pop()(); }
                    catch (Exception rollback)
                    {
                        if (!RegistryError(rollback)) throw;
                        errors.Add("驱动设置恢复失败：" + rollback.Message);
                    }
                }
            }
            finally
            {
                if (bluetooth != null) bluetooth.Dispose();
                if (usb != null) usb.Dispose();
            }
        }

        private static RegistryKey OpenParameters(RegistryKey machine, string path)
        {
            if (path == null) return null;
            using (var service = machine.OpenSubKey(path, true))
                return service == null ? null : service.OpenSubKey(Parameters, true) ?? service.CreateSubKey(Parameters);
        }

        private static void WriteValues(RegistryKey key, IDictionary<DriverSetting, int> changes, Stack<Action> undo)
        {
            if (key == null) return;
            foreach (var change in changes)
            {
                string name = change.Key.ToString();
                var before = key.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
                if (before is int && (int)before == change.Value) continue;
                var kind = before == null ? RegistryValueKind.None : key.GetValueKind(name);
                key.SetValue(name, change.Value, RegistryValueKind.DWord);
                undo.Push(delegate
                {
                    if (!object.Equals(key.GetValue(name), change.Value)) return;
                    if (before == null) key.DeleteValue(name, false);
                    else key.SetValue(name, before, kind);
                });
                if (!object.Equals(key.GetValue(name), change.Value))
                    throw new IOException("无法确认 " + name + " 的保存值。");
            }
        }

        private static bool IsFeedbackPreset(int click, int release)
        {
            uint press = unchecked((uint)click);
            uint up = unchecked((uint)release);
            return ClickProfile.Match(press, up) != null || CustomClickSettings.IsNativePair(press, up);
        }

        private static bool RegistryError(Exception error)
        {
            return error is IOException || error is SecurityException || error is UnauthorizedAccessException;
        }
    }
}
