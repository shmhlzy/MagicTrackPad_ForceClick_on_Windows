using System;
using System.Collections.Generic;

namespace TrackpadForceClick
{
    internal static class CustomClickChecks
    {
        internal static int Run()
        {
            var edited = new CustomClickSettings {
                FirstStrength = -10, Threshold = 999, Rise = 999, SecondStrength = 0
            };
            var bounded = edited.Sanitize();
            int count = Check(bounded.FirstStrength == 1 && bounded.Threshold == CustomClickSettings.MaxPressure &&
                bounded.Rise == CustomClickSettings.MaxRise && bounded.SecondStrength == 1 && bounded.DeepReleaseStrength == 1,
                "Custom press calibration is bounded before use.");
            count += Check(edited.Threshold == 999 && !bounded.SameValues(edited) && bounded.SameValues(bounded.Sanitize()) &&
                !bounded.SameValues(null), "Normalizing settings creates an independent copy for editing.");

            var settings = new CustomClickSettings { FirstStrength = 67, Threshold = 182, Rise = 93, SecondStrength = 75 };
            var profile = ClickProfile.Custom(settings);
            count += Check(profile.Index == 4 && profile.DisplayName == "自定义" && profile.Threshold == 182 && profile.Rise == 93 &&
                profile.PressureCeiling == 253 && profile.CustomSettings.SameValues(settings) && profile.CustomSettings != settings,
                "The custom profile snapshots selected pressure thresholds.");
            count += Check(profile.NativePress == Haptics.EncodeStrength(67) && profile.NativeRelease == Haptics.EncodeReleaseStrength(67) &&
                profile.DeepPress == Haptics.EncodeStrength(75) && profile.DeepRelease == Haptics.EncodeReleaseStrength(37),
                "The native and deep strengths are encoded independently and the return pulse uses half of the deep strength.");

            var writes = new Dictionary<DriverSetting, int> {
                { DriverSetting.FeedbackClick, (int)profile.NativePress }, { DriverSetting.FeedbackRelease, (int)profile.NativeRelease }
            };
            var driver = new DriverSettings(writes, false);
            count += Check(settings.Matches(driver) && !settings.Matches(null) &&
                ClickProfile.Match(profile.NativePress, profile.NativeRelease) == null,
                "Custom settings match exact saved waveforms without being mistaken for a standard preset.");
            count += Check(DriverSettingsStore.IsValidChanges(writes) && DriverSettingsApply.Encode(writes) != null,
                "The driver write and its elevated transport accept an exact bounded custom pair.");
            writes[DriverSetting.FeedbackRelease] = (int)Haptics.EncodeReleaseStrength(1);
            count += Check(!settings.Matches(driver) && !DriverSettingsStore.IsValidChanges(writes) && DriverSettingsApply.Encode(writes) == null,
                "A mismatched click and release cannot be persisted through the driver writer.");
            count += Check(!CustomClickSettings.IsNativePair(0, 0) && !CustomClickSettings.IsNativePair(0xffffff, 0xffffff) &&
                !CustomClickSettings.IsNativePair(settings.NativePress | 0x01000000u, settings.NativeRelease),
                "The custom whitelist excludes disabled, maximum preset and over-wide payloads.");

            for (int strength = 1; strength <= CustomClickSettings.MaxStrength; strength++)
                count += Check(CustomClickSettings.IsNativePair(Haptics.EncodeStrength(strength), Haptics.EncodeReleaseStrength(strength)),
                    "Every supported native strength has a whitelisted waveform pair.");
            return count + CheckPressureAndPersistence();
        }

        private static int CheckPressureAndPersistence()
        {
            var custom = new CustomClickSettings { FirstStrength = 42, Threshold = 160, Rise = 90, SecondStrength = 73 };
            var gesture = new Gesture();
            int count = Check(Update(gesture, custom, 100, true, 100) == GestureAction.Down, "Custom mode still starts at the native button.");
            count += Check(Update(gesture, custom, 189, true, 110) == GestureAction.None &&
                Update(gesture, custom, 190, true, 120) == GestureAction.Deep, "The full additional pressure is required above the native click.");
            gesture.Reset();
            count += Check(Update(gesture, custom, 180, true, 200) == GestureAction.Down &&
                Update(gesture, custom, 253, true, 210) == GestureAction.None &&
                Update(gesture, custom, 70, true, 220) == GestureAction.None &&
                Update(gesture, custom, 253, true, 230) == GestureAction.None,
                "A custom rise above the available range never clips or silently changes its original baseline.");
            count += Check(Update(gesture, custom, 50, false, 240) == GestureAction.Up &&
                Update(gesture, custom, 68, true, 250) == GestureAction.Down &&
                Update(gesture, custom, 159, true, 260) == GestureAction.None &&
                Update(gesture, custom, 160, true, 270) == GestureAction.Deep, "The next native click uses its own baseline and the absolute floor.");

            var serializer = new System.Xml.Serialization.XmlSerializer(typeof(Preferences));
            using (var output = new System.IO.StringWriter())
            {
                serializer.Serialize(output, new Preferences { KeepPreviewOpen = true, ClosePreviewOnFocusLoss = true,
                    CustomDraft = custom, BluetoothCustom = custom });
                using (var input = new System.IO.StringReader(output.ToString()))
                {
                    var saved = (Preferences)serializer.Deserialize(input);
                    count += Check(saved.KeepPreviewOpen && saved.ClosePreviewOnFocusLoss &&
                        saved.BluetoothCustom.SameValues(custom) && saved.CustomDraft.SameValues(custom) &&
                        saved.UsbCustom == null, "New settings persist custom values per transport and the preview option.");
                }
            }
            return count;
        }

        private static GestureAction Update(Gesture gesture, CustomClickSettings custom, int pressure, bool button, int tick)
        {
            var frame = new PadFrame { Device = new IntPtr(17), Id = 3, X = 100, Y = 100,
                Valid = true, Count = 1, Button = button, Pressure = pressure };
            return gesture.UpdateAt(frame, custom.Threshold, custom.Rise, 100, 100, tick, 253, true);
        }

        private static int Check(bool condition, string message)
        {
            if (!condition) throw new InvalidOperationException(message);
            return 1;
        }
    }
}
