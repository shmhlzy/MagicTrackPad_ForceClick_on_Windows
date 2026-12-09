using System;

namespace TrackpadForceClick
{
    internal sealed class ClickProfile
    {
        private static readonly ClickProfile[] Standard = {
            new ClickProfile(0, "轻", false, 148, 70, 253, 0x040415, 0x000010, 0x06061c, 0x000014),
            new ClickProfile(1, "中", false, 155, 80, 253, 0x060617, 0x000014, 0x080821, 0x010117),
            new ClickProfile(2, "重", false, 164, 92, 253, 0x08081e, 0x020218, 0x0a0a27, 0x02021a),
            // 0x4020ff is the v2.3 one-shot limit, independent of the native preset.
            new ClickProfile(3, "最大反馈", false, 180, 110, 253, 0xffffff, 0xffffff, 0x4020ff, 0x4020ff)
        };
        private static readonly ClickProfile[] QuietProfiles = {
            AsQuiet(Standard[0]), AsQuiet(Standard[1]), AsQuiet(Standard[2])
        };

        internal readonly int Index, Threshold, Rise, PressureCeiling;
        internal readonly uint NativePress, NativeRelease, DeepPress, DeepRelease;
        internal readonly string DisplayName;
        internal readonly bool Quiet;
        internal readonly CustomClickSettings CustomSettings;

        private ClickProfile(int index, string name, bool quiet, int threshold, int rise, int pressureCeiling,
            uint nativePress, uint nativeRelease, uint deepPress, uint deepRelease, CustomClickSettings customSettings = null)
        {
            Index = index; DisplayName = name; Quiet = quiet;
            Threshold = threshold; Rise = rise; PressureCeiling = pressureCeiling;
            NativePress = nativePress; NativeRelease = nativeRelease;
            DeepPress = deepPress; DeepRelease = deepRelease;
            CustomSettings = customSettings;
        }

        private static ClickProfile AsQuiet(ClickProfile profile)
        {
            return new ClickProfile(profile.Index, profile.DisplayName, true, profile.Threshold, profile.Rise, profile.PressureCeiling,
                profile.NativePress & 0xff, profile.NativeRelease & 0xff, profile.DeepPress & 0xff, profile.DeepRelease & 0xff);
        }

        internal static ClickProfile Preset(int index, bool quiet)
        {
            if ((uint)index >= Standard.Length) throw new ArgumentOutOfRangeException("index");
            return quiet && index < QuietProfiles.Length ? QuietProfiles[index] : Standard[index];
        }

        internal static ClickProfile Match(uint down, uint up)
        {
            foreach (var profile in Standard) if (profile.NativePress == down && profile.NativeRelease == up) return profile;
            foreach (var profile in QuietProfiles) if (profile.NativePress == down && profile.NativeRelease == up) return profile;
            return null;
        }

        internal static ClickProfile Fallback(Preferences settings)
        {
            return new ClickProfile(-1, "保留的深按校准", false, settings.Threshold, settings.Rise, byte.MaxValue,
                0, 0, Haptics.EncodeStrength(settings.Strength), Haptics.EncodeReleaseStrength(settings.ReleaseStrength));
        }

        internal static ClickProfile Custom(CustomClickSettings settings)
        {
            var bounded = settings.Sanitize();
            return new ClickProfile(4, "自定义", false, bounded.Threshold, bounded.Rise, CustomClickSettings.MaxPressure,
                bounded.NativePress, bounded.NativeRelease, Haptics.EncodeStrength(bounded.SecondStrength),
                Haptics.EncodeReleaseStrength(bounded.DeepReleaseStrength), bounded);
        }

        internal static bool IsStageTwoWave(uint waveform, bool release)
        {
            foreach (var profile in Standard) if ((release ? profile.DeepRelease : profile.DeepPress) == waveform) return true;
            foreach (var profile in QuietProfiles) if ((release ? profile.DeepRelease : profile.DeepPress) == waveform) return true;
            return false;
        }
    }
}
