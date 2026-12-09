using System;
using System.Threading;

namespace TrackpadForceClick
{
    internal static class ReleaseProbe
    {
        // Explicit, opt-in hardware check. No physical mouse events or firmware
        // settings are generated. A pad's native button release requires a finger.
        internal static void Run()
        {
            IntPtr device = RawPadInput.AnonymousSource();
            if (device == IntPtr.Zero || !RawPadInput.IsSoleOnTransport(device, true))
                throw new InvalidOperationException("Requires a uniquely detected Bluetooth A3120.");
            int sends = 0, releases = 0;
            using (var haptics = new Haptics(delegate(string msg) {
                Console.WriteLine(msg);
                if (msg.Contains("确认二段回落振动")) Interlocked.Increment(ref releases);
                else if (msg.Contains("确认二段振动")) Interlocked.Increment(ref sends);
            }))
            {
                haptics.FirePress(60,true,device);
                if (!haptics.WaitForIdle(5000) || sends != 1) throw new InvalidOperationException("No press acknowledgement");
                Thread.Sleep(350);
                haptics.FireRelease(25,true,device);
                if (!haptics.WaitForIdle(5000) || releases != 1) throw new InvalidOperationException("No release acknowledgement");
                haptics.Cancel();
            }
            Console.WriteLine("PASS: one press and one stage-exit command acknowledged by the connected BT driver.");
        }
    }
}
