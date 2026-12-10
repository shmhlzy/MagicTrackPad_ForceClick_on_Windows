using System;
using System.Collections.Generic;
using System.IO;
using Microsoft.Win32;

namespace TrackpadForceClick
{
    internal static class DriverChecks
    {
        private static int Expect(bool condition, string description)
        {
            if (!condition) throw new InvalidOperationException(description);
            return 1;
        }

        internal static int Run()
        {
            int checks = CheckSnapshot() + CheckValidation() + CheckRecords();
            Console.WriteLine("Driver settings: {0} configuration and protocol checks passed.", checks);
            return checks;
        }

        private static int CheckSnapshot()
        {
            var defaults = new DriverSettings(new Dictionary<DriverSetting, int>(), false);
            int checks = Expect(defaults.Values.Count == 0 && !defaults.ButtonDisabled,
                "An initialized snapshot can distinguish missing values from saved values.");
            checks += Expect(defaults.Get(DriverSetting.FeedbackClick) == 0x08081e &&
                defaults.Get(DriverSetting.FeedbackRelease) == 0x020218, "Both v2.3 drivers default to firm feedback.");
            checks += Expect(defaults.Get(DriverSetting.StopPressure) == -1 && defaults.Get(DriverSetting.StopSize) == -1,
                "The v2.3 driver defaults leave both pointer stop thresholds disabled.");
            checks += Expect(defaults.Get(DriverSetting.IgnoreButtonFinger) == 0 && defaults.Get(DriverSetting.IgnoreNearFingers) == 1 &&
                defaults.Get(DriverSetting.PalmRejection) == 0 && defaults.Get(DriverSetting.InvertMovement) == 0 &&
                defaults.Get(DriverSetting.AllowNonAdminAccess) == 0, "Driver defaults preserve the expected input and access flags.");

            var settings = new DriverSettings(new Dictionary<DriverSetting, int> {
                { DriverSetting.FeedbackClick, 0x000017 }, { DriverSetting.StopPressure, 0 }, { DriverSetting.PalmRejection, 1 }
            }, true);
            return checks + Expect(settings.ButtonDisabled && settings.Get(DriverSetting.FeedbackClick) == 0x000017 &&
                settings.Get(DriverSetting.StopPressure) == 0 && settings.Get(DriverSetting.PalmRejection) == 1 &&
                settings.Get(DriverSetting.IgnoreNearFingers) == 1, "Explicit source values replace defaults, including zero and the physical-button flag.");
        }

        private static int CheckValidation()
        {
            var changes = new Dictionary<DriverSetting, int>();
            int checks = Expect(!DriverSettingsStore.IsValidChanges(null) && !DriverSettingsStore.IsValidChanges(changes),
                "An apply requires edits.");
            checks += Expect(!Enum.IsDefined(typeof(DriverSetting), "ButtonDisabled"), "The physical-button field is read-only.");
            changes.Add((DriverSetting)0, 1);
            checks += Expect(!DriverSettingsStore.IsValidChanges(changes), "ID zero is outside the writable settings whitelist.");
            changes.Clear();
            changes.Add((DriverSetting)255, 1);
            checks += Expect(!DriverSettingsStore.IsValidChanges(changes), "Unrecognized IDs are rejected.");

            changes.Clear();
            changes.Add(DriverSetting.StopPressure, -1);
            changes.Add(DriverSetting.StopSize, 0);
            changes.Add(DriverSetting.IgnoreButtonFinger, 1);
            changes.Add(DriverSetting.IgnoreNearFingers, 0);
            changes.Add(DriverSetting.PalmRejection, 1);
            changes.Add(DriverSetting.InvertMovement, 0);
            changes.Add(DriverSetting.AllowNonAdminAccess, 1);
            checks += Expect(DriverSettingsStore.IsValidChanges(changes), "Valid thresholds and flags are accepted together.");
            changes[DriverSetting.StopPressure] = -2;
            checks += Expect(!DriverSettingsStore.IsValidChanges(changes), "The only negative threshold is the disabled sentinel.");
            changes[DriverSetting.StopPressure] = 3;
            changes[DriverSetting.AllowNonAdminAccess] = 2;
            checks += Expect(!DriverSettingsStore.IsValidChanges(changes), "Driver flags must be zero or one.");

            changes.Clear();
            changes.Add(DriverSetting.FeedbackClick, 0x08081e);
            checks += Expect(!DriverSettingsStore.IsValidChanges(changes), "A click preset requires the matching release value.");
            changes.Add(DriverSetting.FeedbackRelease, 0x000014);
            checks += Expect(!DriverSettingsStore.IsValidChanges(changes), "Mismatched press and release presets are rejected.");
            int[,] presets = { { 0x040415, 0x000010 }, { 0x000015, 0x000010 }, { 0x060617, 0x000014 },
                { 0x000017, 0x000014 }, { 0x08081e, 0x020218 }, { 0x00001e, 0x000018 }, { 0xffffff, 0xffffff } };
            for (int i = 0; i < presets.GetLength(0); i++)
            {
                changes[DriverSetting.FeedbackClick] = presets[i, 0];
                changes[DriverSetting.FeedbackRelease] = presets[i, 1];
                checks += Expect(DriverSettingsStore.IsValidChanges(changes), "A normal, silent or maximum preset pair is accepted.");
            }
            return checks;
        }

        private static int CheckRecords()
        {
            var changes = new Dictionary<DriverSetting, int> {
                { DriverSetting.StopSize, -1 }, { DriverSetting.FeedbackClick, 0x00001e },
                { DriverSetting.FeedbackRelease, 0x000018 }, { DriverSetting.PalmRejection, 1 }
            };
            byte[] encoded = DriverSettingsApply.Encode(changes);
            int checks = Expect(encoded != null && encoded.Length == 21 && encoded[0] == 4,
                "The helper request carries the record count and one five-byte record for each edit.");
            var records = new byte[encoded.Length - 1];
            Buffer.BlockCopy(encoded, 1, records, 0, records.Length);
            var decoded = DriverSettingsApply.Decode(records);
            checks += Expect(decoded != null && decoded.Count == changes.Count, "The helper decodes all of the requested edits.");
            foreach (var edit in changes)
            {
                int value;
                checks += Expect(decoded.TryGetValue(edit.Key, out value) && value == edit.Value, "Helper round-trip preserves " + edit.Key + ".");
            }

            checks += Expect(DriverSettingsApply.Decode(null) == null && DriverSettingsApply.Decode(new byte[0]) == null &&
                DriverSettingsApply.Decode(new byte[4]) == null && DriverSettingsApply.Decode(new byte[50]) == null,
                "Invalid record sizes and empty requests are rejected by the helper.");
            byte palm = (byte)DriverSetting.PalmRejection;
            checks += Expect(DriverSettingsApply.Decode(new byte[] { palm, 1, 0, 0, 0, palm, 0, 0, 0, 0 }) == null,
                "Duplicate IDs cannot overwrite earlier records in a helper request.");
            checks += Expect(DriverSettingsApply.Decode(new byte[] { 255, 1, 0, 0, 0 }) == null &&
                DriverSettingsApply.Decode(new byte[] { 0, 1, 0, 0, 0 }) == null,
                "The helper refuses unrecognized and read-only updates.");
            checks += Expect(DriverSettingsApply.Decode(new byte[] { palm, 2, 0, 0, 0 }) == null,
                "The helper rejects an out-of-range value even when the record shape is valid.");
            changes.Remove(DriverSetting.FeedbackRelease);
            return checks + Expect(DriverSettingsApply.Encode(changes) == null, "The parent refuses an incomplete feedback preset pair.");
        }

        internal static void Probe()
        {
            var snapshot = DriverSettingsStore.Read();
            PrintSettings("USB", snapshot.Usb);
            PrintSettings("Bluetooth", snapshot.Bluetooth);
            if (!string.IsNullOrEmpty(snapshot.Error)) Console.WriteLine(snapshot.Error);

            var battery = DriverDevice.ReadBattery(null);
            if (battery.Percent >= 0)
                Console.WriteLine("{0} battery: {1}% ({2})", battery.Bluetooth ? "Bluetooth" : "USB", battery.Percent, battery.Detail);
            else Console.WriteLine("Battery unavailable ({0})", battery.Detail);
        }

        internal static void WriteFixture()
        {
            string fixturePath = @"Software\TrackpadForceClick.Test." + Guid.NewGuid().ToString("N");
            using (var user = RegistryKey.OpenBaseKey(RegistryHive.CurrentUser, RegistryView.Registry64))
            {
                try
                {
                    using (var fixture = user.CreateSubKey(fixturePath))
                    {
                        using (var parameters = fixture.CreateSubKey(@"MockDriver\Parameters"))
                        {
                            parameters.SetValue("ButtonDisabled", 1, RegistryValueKind.DWord);
                            parameters.SetValue("FeedbackClick", 0x123456, RegistryValueKind.DWord);
                            parameters.SetValue("FeedbackRelease", 0x1234, RegistryValueKind.DWord);
                            parameters.SetValue("OtherSetting", "custom", RegistryValueKind.String);
                        }
                        var changes = new Dictionary<DriverSetting, int> {
                            { DriverSetting.InvertMovement, 1 }, { DriverSetting.StopPressure, -1 }, { DriverSetting.StopSize, 7 }
                        };
                        var errors = new List<string>();
                        bool usb, bluetooth;
                        DriverSettingsStore.WriteServices(fixture, "MockDriver", "MissingDriver", changes, errors, out usb, out bluetooth);
                        Expect(usb && !bluetooth && errors.Count == 0,
                            "Driver writer applies settings when only one transport is registered.");
                        using (fixture.CreateSubKey("MockBluetooth")) { }
                        DriverSettingsStore.WriteServices(fixture, "MockDriver", "MockBluetooth", changes, errors, out usb, out bluetooth);
                        Expect(usb && bluetooth && errors.Count == 0, "Both registered services commit the same changes.");
                        using (var parameters = fixture.OpenSubKey(@"MockBluetooth\Parameters"))
                            Expect(object.Equals(parameters.GetValue("StopSize"), 7), "The other transport stores the same setting.");
                        using (var parameters = fixture.OpenSubKey(@"MockDriver\Parameters"))
                        {
                            foreach (var change in changes)
                                Expect(object.Equals(parameters.GetValue(change.Key.ToString()), change.Value) &&
                                    parameters.GetValueKind(change.Key.ToString()) == RegistryValueKind.DWord,
                                    "Edited values are saved as DWORDs.");
                            Expect(object.Equals(parameters.GetValue("ButtonDisabled"), 1) &&
                                object.Equals(parameters.GetValue("FeedbackClick"), 0x123456) &&
                                object.Equals(parameters.GetValue("FeedbackRelease"), 0x1234) &&
                                object.Equals(parameters.GetValue("OtherSetting"), "custom"), "Unedited and custom values are preserved.");
                        }
                        Expect(Array.IndexOf(fixture.GetSubKeyNames(), "MissingDriver") < 0,
                            "No missing service is created.");
                        var interrupted = new InterruptedWrites {
                            { DriverSetting.StopSize, 8 }, { DriverSetting.AllowNonAdminAccess, 1 }
                        };
                        DriverSettingsStore.WriteServices(fixture, "MockDriver", "MockBluetooth", interrupted, errors, out usb, out bluetooth);
                        using (var parameters = fixture.OpenSubKey(@"MockDriver\Parameters"))
                            Expect(!usb && !bluetooth && errors.Count == 1 &&
                                object.Equals(parameters.GetValue("StopSize"), 7) && parameters.GetValue("AllowNonAdminAccess") == null,
                                "An error on the second transport restores old values and removes newly written values on the first.");
                    }
                }
                finally { user.DeleteSubKeyTree(fixturePath, false); }
            }
            Console.WriteLine("Driver settings registry fixture passed. No active driver configuration was used.");
        }

        private sealed class InterruptedWrites : Dictionary<DriverSetting, int>, IEnumerable<KeyValuePair<DriverSetting, int>>
        {
            private int passes;

            IEnumerator<KeyValuePair<DriverSetting, int>> IEnumerable<KeyValuePair<DriverSetting, int>>.GetEnumerator()
            {
                if (++passes == 2) throw new IOException("Simulated second transport write failure.");
                return GetEnumerator();
            }
        }

        private static void PrintSettings(string label, DriverSettings settings)
        {
            if (settings == null) { Console.WriteLine("{0} driver settings unavailable.", label); return; }
            Console.WriteLine("{0} driver settings (ButtonDisabled={1})", label, settings.ButtonDisabled);
            foreach (DriverSetting setting in Enum.GetValues(typeof(DriverSetting)))
            {
                int value = settings.Get(setting);
                string print = setting == DriverSetting.FeedbackClick || setting == DriverSetting.FeedbackRelease
                    ? "0x" + value.ToString("x6") : value.ToString();
                Console.WriteLine("  {0}={1}{2}", setting, print, settings.Values.ContainsKey(setting) ? "" : " (driver default)");
            }
        }
    }
}
