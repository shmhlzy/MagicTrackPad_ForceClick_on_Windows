using System;
using System.IO;

namespace TrackpadForceClick
{
    internal static class GlobalFeedbackChecks
    {
        private static readonly IntPtr Pad = new IntPtr(81);

        private static int Check(bool condition, string description)
        {
            if (!condition) throw new InvalidOperationException(description);
            return 1;
        }

        private static int CheckRoute(Preferences settings, bool recognisesDeep,
            bool outsidePreview, bool previewOpening, string mode)
        {
            int checks = Check(settings.ReceivesDeepPresses == recognisesDeep, mode + " detection");
            checks += Check(settings.PlaysSecondStage(false) == outsidePreview, mode + " feedback at the pressure threshold");
            checks += Check(settings.PlaysSecondStage(true) == previewOpening, mode + " feedback when a preview opens");
            return checks;
        }

        private static int CheckSettings()
        {
            var defaults = new Preferences();
            int checks = Check(defaults.Enabled && defaults.GlobalHaptics && defaults.PreviewEnabled,
                "Both features and the master switch are on by default");
            checks += CheckRoute(defaults, true, true, false, "Global feedback and preview");
            checks += CheckRoute(new Preferences { PreviewEnabled = false }, true, true, false, "Global feedback only");
            checks += CheckRoute(new Preferences { GlobalHaptics = false }, true, false, true, "Preview only");
            checks += CheckRoute(new Preferences { GlobalHaptics = false, PreviewEnabled = false }, false, false, false, "Both features off");
            checks += CheckRoute(new Preferences { Enabled = false }, false, false, false, "Master switch off");

            var old = new Preferences { Threshold = 187, Rise = 23, Strength = 71, ReleaseStrength = 0, Enabled = false };
            var settings = Preferences.ImportCalibration(old);
            checks += Check(!object.ReferenceEquals(settings, old), "Legacy calibration is imported into independent settings");
            checks += Check(settings.Threshold == 187 && settings.Rise == 23 && settings.Strength == 71 &&
                settings.ReleaseStrength == 0, "Import all four calibrated values including disabled release feedback");
            checks += Check(settings.Enabled && settings.GlobalHaptics && settings.PreviewEnabled,
                "Legacy enable switch does not change new tool defaults");
            checks += CheckSavedInterlock();
            return checks;
        }

        private static int CheckSavedInterlock()
        {
            string path = Path.GetTempFileName();
            try
            {
                File.WriteAllText(path, "<Preferences><Enabled>false</Enabled><GlobalHaptics>true</GlobalHaptics>" +
                    "<PreviewEnabled>true</PreviewEnabled><Threshold>175</Threshold></Preferences>");
                var disabled = Preferences.ReadFile(path);
                int checks = Check(disabled != null && !disabled.Enabled && !disabled.GlobalHaptics && !disabled.PreviewEnabled &&
                    disabled.Threshold == 175, "Old saved disabled master clears both sub-options and keeps the calibration");

                File.WriteAllText(path, "<Preferences><Enabled>true</Enabled><GlobalHaptics>false</GlobalHaptics>" +
                    "<PreviewEnabled>true</PreviewEnabled></Preferences>");
                var active = Preferences.ReadFile(path);
                return checks + Check(active != null && active.Enabled && !active.GlobalHaptics && active.PreviewEnabled,
                    "Saved preview-only mode keeps its selected options");
            }
            finally { File.Delete(path); }
        }

        private static int Step(Gesture gesture, int time, int pressure, int dx, int dy, bool button,
            GestureAction expected)
        {
            var frame = new PadFrame { Device = Pad, Bluetooth = true, Count = 1, ReportedSlots = 1,
                Valid = true, Id = 8, Pressure = pressure, X = 500 + dx, Y = 200 + dy, Button = button };
            var action = gesture.UpdateAt(frame, 160, 18, 500, 200, time);
            return Check(action == expected, string.Format("Pressure {0} at {1} ms gave {2}, expected {3}",
                pressure, time, action, expected));
        }

        private static int CheckPressureTransitions()
        {
            var gesture = new Gesture();
            int checks = Step(gesture, 100, 63, 0, 0, true, GestureAction.Down);
            checks += Step(gesture, 170, 95, 1, 1, true, GestureAction.None);
            checks += Step(gesture, 224, 29, 2, 2, false, GestureAction.Up);

            // Selected samples from the same finger over Chrome content in the 09:12:38 trace.
            checks += Step(gesture, 1482, 66, 0, 0, true, GestureAction.Down);
            checks += Step(gesture, 1617, 159, 5, -1, true, GestureAction.None);
            checks += Step(gesture, 1629, 163, 4, -1, true, GestureAction.Deep);
            gesture.HoldThroughContactGap();
            checks += Step(gesture, 1775, 206, 8, -8, true, GestureAction.None);
            checks += Step(gesture, 1978, 156, 3, -32, true, GestureAction.None);
            checks += Step(gesture, 1989, 146, 2, -34, true, GestureAction.DeepRelease);
            checks += Step(gesture, 2057, 45, -7, -49, true, GestureAction.None);
            checks += Step(gesture, 2068, 32, -9, -49, false, GestureAction.Up);

            // A short gap while held is compatible with global feedback without a preview.
            checks += Step(gesture, 2200, 70, 0, 0, true, GestureAction.Down);
            checks += Step(gesture, 2330, 165, 2, -1, true, GestureAction.Deep);
            gesture.HoldThroughContactGap();
            var gap = new PadFrame { Device = Pad, Bluetooth = true, Button = true };
            checks += Check(gesture.UpdateAt(gap, 160, 18, 500, 200, 2340) == GestureAction.None &&
                gesture.WaitingForHeldContact, "Missing contact while the button is held is not a stage transition");
            checks += Step(gesture, 2380, 145, 3, -2, true, GestureAction.DeepRelease);
            checks += Check(!gesture.WaitingForHeldContact, "Same finger recovered after the gap");
            checks += Step(gesture, 2410, 31, 3, -2, false, GestureAction.Up);

            checks += Step(gesture, 2500, 70, 0, 0, true, GestureAction.Down);
            gesture.Reset(Pad);
            checks += Step(gesture, 2510, 200, 0, 0, true, GestureAction.None);
            checks += Step(gesture, 2520, 30, 0, 0, false, GestureAction.None);
            checks += Step(gesture, 2530, 70, 0, 0, true, GestureAction.Down);
            checks += Step(gesture, 2540, 175, 0, 0, true, GestureAction.Deep);
            return checks;
        }

        internal static int Run()
        {
            int checks = CheckSettings() + CheckPressureTransitions();
            Console.WriteLine("Global pressure feedback: " + checks + " settings and transition checks passed.");
            return checks;
        }
    }
}
