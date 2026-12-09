using System;

namespace TrackpadForceClick
{
    internal static class ReleaseChecks
    {
        private static readonly IntPtr Pad = new IntPtr(41);
        private const int Finger = 3;

        // Populate the same report offsets as the signed v2.3 Bluetooth driver.
        private static PadFrame Sample(int pressure, bool button, int slots = 1, int flags = 3, int id = Finger)
        {
            var bytes = new byte[112];
            bytes[0] = 5;
            bytes[1] = (byte)flags;
            bytes[2] = (byte)id;
            bytes[14] = (byte)pressure;
            if (slots > 1)
            {
                bytes[22] = 3;
                bytes[23] = 7;
                bytes[35] = (byte)pressure;
            }
            bytes[108] = (byte)slots;
            bytes[111] = (byte)(button ? 1 : 0);
            return RawPadInput.Parse(bytes, 0, Pad, true);
        }

        private static int Check(Gesture g, PadFrame sample, GestureAction action,
            string reason, int threshold = 160, int rise = 18)
        {
            var result = g.Update(sample, threshold, rise, 100, 100);
            if (result != action)
                throw new InvalidOperationException(reason + ": " + result + " (expected " + action + ")");
            return 1;
        }

        private static Gesture StartDeep()
        {
            var g = new Gesture();
            Check(g, Sample(94,true), GestureAction.Down, "arm physical press");
            Check(g, Sample(165,true), GestureAction.Deep, "cross deep threshold");
            if (!g.IsDeep) throw new InvalidOperationException("Deep stage not latched");
            return g;
        }

        private static int CheckWake(Gesture g, PadFrame sample, int tick, GestureAction expected, string context, int pointerX = 100)
        {
            var actual = g.UpdateAt(sample, 160, 18, pointerX, 100, tick);
            if (actual != expected) throw new InvalidOperationException(context + ": " + actual + " (expected " + expected + ")");
            return 1;
        }

        private static int WakeTransitions()
        {
            int checks = 0;
            var g = new Gesture();
            checks += CheckWake(g, Sample(0,true,0), 100, GestureAction.None, "first wake report has only the physical button");
            checks += CheckWake(g, Sample(112,true), 150, GestureAction.Down, "confident contact arrives in time");
            checks += CheckWake(g, Sample(180,true), 160, GestureAction.Deep, "deep on first press after late contact");

            g.Reset();
            checks += CheckWake(g, Sample(0,true,0), 200, GestureAction.None, "no contact yet");
            checks += CheckWake(g, Sample(112,true), 321, GestureAction.None, "late arrival cannot arm an old held button");
            checks += CheckWake(g, Sample(255,true), 323, GestureAction.None, "expired hold stays blocked");
            checks += CheckWake(g, Sample(0,false,0), 325, GestureAction.None, "no announced cycle to close");

            g.Reset();
            checks += CheckWake(g, Sample(0,true,1,0,Finger), int.MaxValue-5, GestureAction.None, "known tip-off slot");
            checks += CheckWake(g, Sample(100,true), int.MinValue+16, GestureAction.Down, "same slot survives host tick overflow");
            g.Reset();
            checks += CheckWake(g, Sample(0,true,1,0,9), 400, GestureAction.None, "inactive other slot");
            checks += CheckWake(g, Sample(155,true), 430, GestureAction.None, "never substitute a different finger");
            checks += CheckWake(g, Sample(255,true), 450, GestureAction.None, "changed finger stays blocked");
            g.Reset();
            checks += CheckWake(g, Sample(0,true,0), 10, GestureAction.None, "no tip before movement");
            checks += CheckWake(g, Sample(100,true), 15, GestureAction.None, "moving on first report cannot become stationary deep press",110);
            g.Reset();
            checks += CheckWake(g, Sample(0,true,2,3), 10, GestureAction.None, "multitouch at startup");
            checks += CheckWake(g, Sample(100,true), 15, GestureAction.None, "never recover multi-touch as one finger");
            g.Reset();
            checks += CheckWake(g, Sample(250,true,1,2), 10, GestureAction.None, "low-confidence startup");
            checks += CheckWake(g, Sample(250,true), 15, GestureAction.None, "palm rejection remains latched");

            g.Reset();
            checks += CheckWake(g, Sample(242,true), 110, GestureAction.Down, "first force report arrives near 255");
            checks += CheckWake(g, Sample(242,true), 730, GestureAction.None, "long high press alone never triggers");
            checks += CheckWake(g, Sample(250,true), 760, GestureAction.None, "still below clipped trigger");
            checks += CheckWake(g, Sample(255,true), 780, GestureAction.Deep, "recover measured rise ending at sensor ceiling");
            g.Reset();
            checks += CheckWake(g, Sample(254,true), 110, GestureAction.Down, "nearly saturated first sample");
            checks += CheckWake(g, Sample(255,true), 115, GestureAction.None, "one-count noise is not continuing force");
            checks += CheckWake(g, Sample(251,true), 140, GestureAction.None, "narrow fluctuation cannot re-arm");
            checks += CheckWake(g, Sample(255,true), 145, GestureAction.None, "still lacks evidence");
            checks += CheckWake(g, Sample(234,true), 180, GestureAction.None, "device shows genuine easing");
            checks += CheckWake(g, Sample(251,true), 205, GestureAction.None, "must regain the full configured rise");
            checks += CheckWake(g, Sample(252,true), 225, GestureAction.Deep, "recognize new full rise while still pressed");
            g.Reset();
            checks += CheckWake(g, Sample(255,true), 100, GestureAction.Down, "already at maximum");
            checks += CheckWake(g, Sample(255,true), 5200, GestureAction.None, "maximum value alone cannot distinguish a second stage");
            return checks;
        }

        internal static int Run()
        {
            int checks = 0;
            var g = StartDeep();
            checks += Check(g, Sample(159,true), GestureAction.None, "do not release immediately below entry");
            checks += Check(g, Sample(170,true), GestureAction.None, "do not repeat deep down");
            checks += Check(g, Sample(149,true), GestureAction.None, "stay deep inside hysteresis");
            checks += Check(g, Sample(148,true), GestureAction.DeepRelease, "confirmed exit with physical button held");
            if (g.IsDeep || g.Device != Pad) throw new InvalidOperationException("Keep original pad latched during held preview");
            ++checks;
            checks += Check(g, Sample(146,true), GestureAction.None, "only one exit pulse");
            checks += Check(g, Sample(201,true), GestureAction.None, "do not re-arm in this physical click");
            checks += Check(g, Sample(91,false), GestureAction.Up, "physical release ends preview after exit");
            checks += Check(g, Sample(0,false,0), GestureAction.None, "no duplicate release");

            g = StartDeep();
            checks += Check(g, Sample(0,false,0), GestureAction.Up, "fast lift without intermediate force sample");
            g = StartDeep();
            checks += Check(g, Sample(0,false,1,1), GestureAction.Up, "TipSwitch clears on original slot");
            g = StartDeep();
            checks += Check(g, Sample(96,false), GestureAction.Up, "button releases with finger touching");
            g = StartDeep();
            checks += Check(g, Sample(0,false,1,1,8), GestureAction.Cancelled, "unrelated lifted slot");
            g = StartDeep();
            checks += Check(g, Sample(0,false,2), GestureAction.Cancelled, "two fingers at physical release");
            g = StartDeep();
            checks += Check(g, Sample(90,true,2), GestureAction.Cancelled, "second finger during descent");
            checks += Check(g, Sample(90,true), GestureAction.None, "cancel remains latched");
            checks += Check(g, Sample(0,false,0), GestureAction.None, "no release after cancellation");
            g = StartDeep();
            checks += Check(g, Sample(90,false,1,3,9), GestureAction.Cancelled, "finger changed on same release report");
            g = StartDeep();
            checks += Check(g, Sample(0,false,6), GestureAction.Cancelled, "malformed contact count on physical up");
            g = StartDeep();
            checks += Check(g, Sample(100,true,1,2), GestureAction.Cancelled, "low-confidence descent");

            g = StartDeep(); g.HoldThroughContactGap();
            if (g.UpdateAt(Sample(0,true,0),160,18,100,100,1000)!=GestureAction.None || !g.WaitingForHeldContact)
                throw new InvalidOperationException("A single empty contact frame closed a held preview");
            if (g.UpdateAt(Sample(170,true),160,18,100,100,1030)!=GestureAction.None || g.WaitingForHeldContact || !g.IsDeep)
                throw new InvalidOperationException("Same held finger did not resume its preview");
            checks += 2;
            checks += Check(g,Sample(90,false),GestureAction.Up,"real button-up after touch dropout still closes");
            g = StartDeep(); g.HoldThroughContactGap();
            g.UpdateAt(Sample(0,true,1,1),160,18,100,100,1000);
            if (g.ExpireHeldContact(1119) || !g.ExpireHeldContact(1120) || g.IsDeep)
                throw new InvalidOperationException("An unresolved contact gap did not expire");
            ++checks;
            g = StartDeep(); g.HoldThroughContactGap();
            g.UpdateAt(Sample(0,true,0),160,18,100,100,1000);
            checks += Check(g,Sample(0,false,0),GestureAction.Up,"physical up wins immediately during contact gap");
            g = StartDeep(); g.HoldThroughContactGap();
            g.UpdateAt(Sample(0,true,0),160,18,100,100,1000);
            if(g.UpdateAt(Sample(183,true,1,3,9),160,18,100,100,1020)!=GestureAction.Cancelled)
                throw new InvalidOperationException("A different finger claimed the preview during contact grace");
            ++checks;

            g = StartDeep();
            var other = Sample(30,true); other.Device = new IntPtr(42);
            checks += Check(g, other, GestureAction.None, "foreign pad cannot release deep force");
            g.Reset();
            checks += Check(g, Sample(0,false,0), GestureAction.None, "disconnect/reset never synthesizes exit");

            g = new Gesture();
            checks += Check(g, Sample(180,true), GestureAction.Down, "down starts above configured threshold");
            checks += Check(g, Sample(198,true), GestureAction.Deep, "higher entry uses initial force + rise");
            checks += Check(g, Sample(190,true), GestureAction.None, "effective entry hysteresis survives preference changes", 255, 80);
            checks += Check(g, Sample(189,true), GestureAction.DeepRelease, "exit computed from actual higher entry", 255, 80);
            checks += Check(g, Sample(180,false), GestureAction.Up, "complete second physical cycle");
            checks += Check(g, Sample(75,true), GestureAction.Down, "light press begins");
            checks += Check(g, Sample(40,true), GestureAction.None, "no release feedback for light press");
            checks += Check(g, Sample(0,false,0), GestureAction.Up, "ordinary light click release");
            return checks + WakeTransitions();
        }
    }
}
