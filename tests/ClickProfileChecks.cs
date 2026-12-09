using System;
using System.Collections.Generic;

namespace TrackpadForceClick
{
    internal static class ClickProfileChecks
    {
        private static readonly IntPtr Pad = new IntPtr(128);
        private const uint UnlistedWaveform = 0x123456;

        internal static int Run()
        {
            int checks = CheckPresets() + CheckPressureTrigger() + CheckWaveDelivery();
            Console.WriteLine("Click profiles: {0} preset, trigger and waveform checks passed.", checks);
            return checks;
        }

        private static int CheckPresets()
        {
            var nativePress = new uint[] { 0x040415, 0x060617, 0x08081e, 0xffffff };
            var nativeRelease = new uint[] { 0x000010, 0x000014, 0x020218, 0xffffff };
            var deepPress = new uint[] { 0x06061c, 0x080821, 0x0a0a27, 0x4020ff };
            var deepRelease = new uint[] { 0x000014, 0x010117, 0x02021a, 0x4020ff };
            var threshold = new[] { 148, 155, 164, 180 };
            var rise = new[] { 70, 80, 92, 110 };
            int checks = 0;

            for (int index = 0; index < threshold.Length; index++)
            {
                int variants = index == threshold.Length - 1 ? 1 : 2;
                for (int quietIndex = 0; quietIndex < variants; quietIndex++)
                {
                    bool quiet = quietIndex == 1;
                    uint mask = quiet ? 0x0000ffu : 0xffffffu;
                    var preset = ClickProfile.Preset(index, quiet);
                    checks += Check(preset.Index == index && preset.Quiet == quiet && !string.IsNullOrEmpty(preset.DisplayName),
                        "Preset identity remains available to the settings UI.");
                    checks += Check(preset.NativePress == (nativePress[index] & mask) && preset.NativeRelease == (nativeRelease[index] & mask),
                        "First-stage feedback matches the original driver.");
                    checks += Check(preset.DeepPress == (deepPress[index] & mask) && preset.DeepRelease == (deepRelease[index] & mask),
                        "Second-stage feedback follows the same preset and quiet setting.");
                    checks += Check(preset.Threshold == threshold[index] && preset.Rise == rise[index] && preset.PressureCeiling == 253,
                        "Quiet feedback retains the selected pressure thresholds and hardware ceiling.");
                    var matched = ClickProfile.Match(preset.NativePress, preset.NativeRelease);
                    checks += Check(matched != null && matched.Index == index && matched.Quiet == quiet,
                        "The saved native waveform pair identifies the linked stage-two preset.");
                    checks += Check(ClickProfile.IsStageTwoWave(preset.DeepPress, false) && ClickProfile.IsStageTwoWave(preset.DeepRelease, true),
                        "The gesture and return waveforms are on the correct actuator allowlists.");
                }
            }
            checks += Check(!ClickProfile.Preset(3, true).Quiet, "Maximum feedback does not switch to a quiet waveform.");
            checks += Check(ClickProfile.Match(nativePress[0], nativeRelease[1]) == null,
                "An unfamiliar native waveform pair does not silently select a linked preset.");
            checks += Check(!ClickProfile.IsStageTwoWave(0xffffff, false) && !ClickProfile.IsStageTwoWave(0xffffff, true),
                "The native maximum is separate from the driver's one-shot limit.");
            return checks;
        }

        private static int CheckPressureTrigger()
        {
            int checks = 0;
            for (int index = 0; index < 4; index++)
            {
                var profile = ClickProfile.Preset(index, false);
                var gesture = new Gesture();
                checks += Check(Update(gesture, profile, 50, 100) == GestureAction.Down, "The physical button enters stage one.");
                checks += Check(Update(gesture, profile, profile.Threshold - 1, 110) == GestureAction.None,
                    "Stage two waits for the preset's floor.");
                checks += Check(Update(gesture, profile, profile.Threshold, 120) == GestureAction.Deep,
                    "A light first-stage baseline reaches stage two at the floor.");
                checks += Check(Update(gesture, profile, profile.Threshold - 1, 130) == GestureAction.None,
                    "Hysteresis avoids a second pulse from small pressure changes.");

                gesture.Reset();
                int higherBaseline = profile.Threshold - profile.Rise + 20;
                int higherTrigger = higherBaseline + profile.Rise;
                checks += Check(Update(gesture, profile, higherBaseline, 200) == GestureAction.Down, "Capture a stronger physical click.");
                checks += Check(Update(gesture, profile, higherTrigger - 1, 210) == GestureAction.None,
                    "The trigger also requires the configured pressure rise.");
                checks += Check(Update(gesture, profile, higherTrigger, 220) == GestureAction.Deep,
                    "A stronger initial press raises the trigger by the expected amount.");
            }

            var firm = ClickProfile.Preset(2, false);
            var saturated = new Gesture();
            checks += Check(Update(saturated, firm, firm.PressureCeiling - 3, 100) == GestureAction.Down,
                "A nearly saturated sample can still be a physical click.");
            checks += Check(Update(saturated, firm, firm.PressureCeiling, 110) == GestureAction.None,
                "A small rise immediately below the measured ceiling does not trigger.");
            int eased = firm.PressureCeiling - firm.Rise - 4;
            checks += Check(Update(saturated, firm, eased, 120) == GestureAction.None,
                "Easing first restores room for a complete additional press.");
            checks += Check(Update(saturated, firm, eased + firm.Rise - 1, 130) == GestureAction.None,
                "The new baseline still needs the full preset rise.");
            checks += Check(Update(saturated, firm, eased + firm.Rise, 140) == GestureAction.Deep,
                "Additional pressure after genuine easing triggers stage two.");

            saturated.Reset();
            checks += Check(Update(saturated, firm, firm.PressureCeiling - 30, 200) == GestureAction.Down,
                "A firm initial hold leaves some reliable sensor range.");
            checks += Check(Update(saturated, firm, firm.PressureCeiling - 1, 210) == GestureAction.None,
                "A clipped trigger waits for the measured ceiling.");
            checks += Check(Update(saturated, firm, firm.PressureCeiling, 220) == GestureAction.Deep,
                "A clearly measurable additional press can reach the calibrated ceiling.");
            return checks;
        }

        private static GestureAction Update(Gesture gesture, ClickProfile profile, int pressure, int tick)
        {
            var frame = new PadFrame
            {
                Device = Pad, Count = 1, Id = 3, Valid = true, Button = true, Pressure = pressure, X = 100, Y = 100
            };
            return gesture.UpdateAt(frame, profile.Threshold, profile.Rise, 100, 100, tick, profile.PressureCeiling);
        }

        private static int CheckWaveDelivery()
        {
            var delivered = new List<string>();
            var quiet = ClickProfile.Preset(1, true);
            var maximum = ClickProfile.Preset(3, false);
            int checks = 0;

            using (var haptics = new Haptics(null, delegate(IntPtr device, bool bluetooth) { return device == Pad && bluetooth; },
                delegate { throw new InvalidOperationException("An exact waveform reached the legacy strength sender."); },
                delegate(uint waveform, bool bluetooth, bool release, Func<bool> permit)
                {
                    if (!permit()) return 995;
                    lock (delivered) delivered.Add((release ? "R" : "P") + waveform.ToString("X6"));
                    return 0;
                }))
            {
                haptics.FireWave(0, true, Pad);
                haptics.FirePressWave(UnlistedWaveform, true, Pad);
                haptics.FirePressWave(0x1000000, true, Pad);
                haptics.FireReleaseWave(quiet.DeepRelease, true, Pad);
                checks += CheckDelivery(haptics, delivered, "", "Reject zero, over-wide and unlisted press waveforms without arming a return pulse.");

                haptics.FireWave(quiet.DeepPress, true, Pad);
                haptics.FireReleaseWave(quiet.DeepRelease, true, Pad);
                checks += CheckDelivery(haptics, delivered, "P000021", "A quiet settings test uses its exact waveform and does not arm a return pulse.");

                haptics.FirePressWave(quiet.DeepPress, true, Pad);
                haptics.FireReleaseWave(0, true, Pad);
                haptics.FireReleaseWave(UnlistedWaveform, true, Pad);
                haptics.FireReleaseWave(quiet.DeepRelease, false, Pad);
                haptics.FireReleaseWave(quiet.DeepRelease, true, Pad);
                haptics.FireReleaseWave(quiet.DeepRelease, true, Pad);
                checks += CheckDelivery(haptics, delivered, "P000021,P000021,R000017",
                    "A gesture sends exactly one quiet return waveform and rejects mismatches.");

                haptics.FirePressWave(maximum.DeepPress, true, Pad);
                haptics.FireReleaseWave(maximum.DeepRelease, true, Pad);
                checks += CheckDelivery(haptics, delivered, "P000021,P000021,R000017,P4020FF,R4020FF",
                    "Maximum entry and return both reach the driver's one-shot cap.");
            }
            return checks;
        }

        private static int CheckDelivery(Haptics haptics, List<string> delivered, string expected, string message)
        {
            if (!haptics.WaitForIdle(2500)) throw new TimeoutException("Waveform worker did not go idle.");
            lock (delivered)
            {
                string actual = string.Join(",", delivered.ToArray());
                return Check(actual == expected, message + " Saw " + actual + ", expected " + expected + ".");
            }
        }

        private static int Check(bool condition, string message)
        {
            if (!condition) throw new InvalidOperationException(message);
            return 1;
        }
    }
}
