using System;
using System.Collections.Generic;
using System.Threading;

namespace TrackpadForceClick
{
    internal static class ReleaseHapticChecks
    {
        private static readonly IntPtr Pad = new IntPtr(219);

        private sealed class Fixture : IDisposable
        {
            internal readonly Haptics H;
            internal readonly ManualResetEventSlim PressEntered = new ManualResetEventSlim();
            internal readonly ManualResetEventSlim ReleaseEntered = new ManualResetEventSlim();
            internal readonly ManualResetEventSlim AllowPress = new ManualResetEventSlim(true);
            internal readonly ManualResetEventSlim AllowRelease = new ManualResetEventSlim(true);
            private readonly List<string> delivered = new List<string>();
            internal bool FailPress;
            internal Fixture()
            {
                H = new Haptics(null, delegate(IntPtr d, bool b) { return b && d == Pad; }, Send);
            }
            private int Send(int strength, bool bluetooth, bool release, Func<bool> permit)
            {
                if (release)
                {
                    ReleaseEntered.Set();
                    if (!AllowRelease.Wait(2000)) return 1460;
                }
                else
                {
                    PressEntered.Set();
                    if (!AllowPress.Wait(2000)) return 1460;
                }
                if (!permit()) return 995;
                lock (delivered) delivered.Add((release ? "R" : "P") + strength);
                return !release && FailPress ? 5 : 0;
            }
            internal void Expect(string expected)
            {
                if (!H.WaitForIdle(2500)) throw new TimeoutException("Haptic worker did not go idle.");
                lock (delivered)
                {
                    string actual = string.Join(",",delivered.ToArray());
                    if (actual != expected) throw new Exception("Expected " + expected + " but got " + actual);
                }
            }
            public void Dispose()
            {
                AllowRelease.Set(); AllowPress.Set();
                H.Dispose(); H.WaitForIdle(2500);
                PressEntered.Dispose(); ReleaseEntered.Dispose(); AllowPress.Dispose(); AllowRelease.Dispose();
            }
        }

        internal static int Run()
        {
            if (Haptics.EncodeReleaseStrength(0) != 0 || Haptics.EncodeReleaseStrength(1) != 0x000010 ||
                Haptics.EncodeReleaseStrength(25) != 0x000014 || Haptics.EncodeReleaseStrength(50) != 0x020218 ||
                Haptics.EncodeReleaseStrength(100) != 0x040420)
                throw new Exception("Unexpected release waveform.");
            using (var f = new Fixture())
            {
                // Keep a release paired with its press even when it arrives before the driver's reply.
                f.AllowPress.Reset(); f.H.FirePress(60,true,Pad);
                if (!f.PressEntered.Wait(1500)) throw new TimeoutException("Press not picked up.");
                f.H.FireRelease(25,true,Pad); f.H.FireRelease(25,true,Pad);
                f.AllowPress.Set(); f.Expect("P60,R25");
            }
            using (var f = new Fixture())
            {
                f.FailPress = true;
                f.H.FirePress(60,true,Pad); f.H.FireRelease(25,true,Pad);
                f.Expect("P60");
            }
            using (var f = new Fixture())
            {
                f.H.FireRelease(25,true,Pad);
                f.Expect("");
                f.H.Fire(60,true,Pad); f.H.FireRelease(25,true,Pad);
                f.Expect("P60"); // Settings test vibration does not arm the release.
                f.H.FirePress(60,true,Pad); f.H.FireRelease(0,true,Pad);
                f.H.FireRelease(25,false,Pad); f.H.FireRelease(25,true,new IntPtr(17));
                f.Expect("P60,P60");
            }
            using (var f = new Fixture())
            {
                f.AllowPress.Reset(); f.H.FirePress(60,true,Pad);
                if (!f.PressEntered.Wait(1500)) throw new TimeoutException("Press not picked up.");
                f.H.FireRelease(25,true,Pad); f.H.Cancel(); f.AllowPress.Set();
                f.Expect("");
            }
            using (var f = new Fixture())
            {
                f.AllowRelease.Reset(); f.H.FirePress(60,true,Pad); f.H.FireRelease(25,true,Pad);
                if (!f.ReleaseEntered.Wait(1500)) throw new TimeoutException("Release not picked up.");
                f.H.Cancel(); f.H.FirePress(61,true,Pad); f.AllowRelease.Set();
                f.Expect("P60,P61"); // Physical up / next press cancels not-yet-submitted output.
            }
            using (var f = new Fixture())
            {
                f.H.FirePress(60,true,Pad); f.Expect("P60");
                f.H.Cancel(); f.H.FireRelease(25,true,Pad); f.Expect("P60");
            }
            using (var f = new Fixture())
            {
                f.AllowRelease.Reset(); f.H.FirePress(60,true,Pad); f.H.FireRelease(25,true,Pad);
                if (!f.ReleaseEntered.Wait(1500)) throw new TimeoutException("Release not picked up.");
                Thread.Sleep(210); f.AllowRelease.Set(); f.Expect("P60");
            }
            Console.WriteLine("Release haptics: waveform presets and 7 queue/cancellation scenarios passed.");
            return 8;
        }
    }
}
