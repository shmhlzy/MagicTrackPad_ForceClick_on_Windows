using System;
using System.Collections.Generic;

namespace TrackpadForceClick
{
    internal sealed class RecentDeepPressHistory
    {
        private const int Capacity = 8;
        private readonly Queue<string> entries = new Queue<string>();
        private bool enabled, recordingPress;
        private int downTick, deepTick;
        private DateTime recognizedAt;

        internal RecentDeepPressHistory(bool enabled) { this.enabled = enabled; }

        internal bool Enabled
        {
            get { return enabled; }
            set
            {
                enabled = value;
                if (enabled) return;
                entries.Clear();
                CancelPending();
            }
        }

        internal int Count { get { return entries.Count; } }
        internal bool HasPending { get { return recognizedAt != DateTime.MinValue; } }

        internal void Begin(int tick)
        {
            CancelPending();
            if (!enabled) return;
            recordingPress = true;
            downTick = tick;
        }

        internal void Recognize(int tick)
        {
            if (!recordingPress) return;
            deepTick = tick;
            recognizedAt = DateTime.Now;
        }

        internal void Complete(int tick, string location, int peak, string endReason, string summary)
        {
            if (HasPending)
            {
                uint toDeep = unchecked((uint)(deepTick - downTick));
                uint duration = unchecked((uint)(tick - deepTick));
                if (entries.Count == Capacity) entries.Dequeue();
                entries.Enqueue(string.Format("{0:HH:mm:ss}  {1}，压力峰值 {2}。按下后 {3} ms 识别深按。{4}（重按后 {5} ms）。{6}",
                    recognizedAt, location, peak, toDeep, endReason, duration, summary));
            }
            CancelPending();
        }

        internal void CancelPending()
        {
            recordingPress = false;
            downTick = deepTick = 0;
            recognizedAt = DateTime.MinValue;
        }

        internal string[] ToArray() { return entries.ToArray(); }
    }
}
