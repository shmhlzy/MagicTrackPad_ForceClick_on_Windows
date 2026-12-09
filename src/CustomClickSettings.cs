using System;

namespace TrackpadForceClick
{
    public sealed class CustomClickSettings
    {
        internal const int MaxPressure = 253, MaxRise = 189, MaxStrength = 100;

        public int FirstStrength = 25;
        public int Threshold = 155;
        public int Rise = 80;
        public int SecondStrength = 60;

        internal CustomClickSettings Sanitize()
        {
            return new CustomClickSettings {
                FirstStrength = Bound(FirstStrength, MaxStrength), Threshold = Bound(Threshold, MaxPressure),
                Rise = Bound(Rise, MaxRise), SecondStrength = Bound(SecondStrength, MaxStrength)
            };
        }

        private static int Bound(int value, int maximum) { return Math.Max(1, Math.Min(maximum, value)); }

        internal bool SameValues(CustomClickSettings other)
        {
            return other != null && FirstStrength == other.FirstStrength && Threshold == other.Threshold &&
                Rise == other.Rise && SecondStrength == other.SecondStrength;
        }

        internal uint NativePress { get { return Haptics.EncodeStrength(FirstStrength); } }
        internal uint NativeRelease { get { return Haptics.EncodeReleaseStrength(FirstStrength); } }
        internal int DeepReleaseStrength { get { return Math.Max(1, SecondStrength / 2); } }

        internal bool Matches(DriverSettings saved)
        {
            return saved != null && unchecked((uint)saved.Get(DriverSetting.FeedbackClick)) == NativePress &&
                unchecked((uint)saved.Get(DriverSetting.FeedbackRelease)) == NativeRelease;
        }

        internal static bool IsNativePair(uint down, uint up)
        {
            for (int strength = 1; strength <= MaxStrength; strength++)
                if (Haptics.EncodeStrength(strength) == down && Haptics.EncodeReleaseStrength(strength) == up)
                    return true;
            return false;
        }
    }
}
