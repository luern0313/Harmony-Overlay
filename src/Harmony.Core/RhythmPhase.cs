using System.Diagnostics;

namespace Harmony.Core;

// BeatTime is in the same monotonic clock as AudioBlock. Inference receipt
// time never becomes the beat origin.
public readonly record struct RhythmPhase(double Period, long BeatTime, long? DownbeatTime, int? BeatsPerBar)
{
    public (double Progress, bool Strong, int BeatIndex)? At(long now)
    {
        if (!(Period is >= .24 and <= 1.35) || BeatTime <= 0) return null;
        double elapsed = Stopwatch.GetElapsedTime(BeatTime, now).TotalSeconds;
        if (elapsed < -.03 || elapsed > 2.8 * Period + .15) return null;
        double position = Math.Max(0, elapsed / Period);
        int completed = (int)Math.Floor(position);
        int index = -1;
        bool strong = false;
        if (DownbeatTime is { } down && down <= BeatTime)
        {
            int offset = (int)Math.Round(Stopwatch.GetElapsedTime(down, BeatTime).TotalSeconds / Period);
            if (BeatsPerBar is int length && length is >= 2 and <= 8)
            {
                index = (offset + completed) % length;
                strong = index == 0;
            }
            else
                strong = completed == 0 && offset == 0;
        }
        return (position - completed, strong, index);
    }
}
