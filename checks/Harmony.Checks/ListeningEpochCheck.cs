using System.Diagnostics;
using Harmony.Runtime;

internal static class ListeningEpochCheck
{
    public static void Run()
    {
        using var stopped = new ListeningEpoch();
        using var current = new ListeningEpoch();
        long at = 20 * Stopwatch.Frequency;
        long afterSilence = at + 2 * Stopwatch.Frequency;
        stopped.Received(at);
        current.Received(afterSilence);
        stopped.Received(afterSilence + 1); // simulated late callback from the old listener
        if (current.LastAudio != afterSilence ||
            ListeningEpoch.CanPublish(current, stopped, 0, 0, afterSilence + 1, afterSilence + 2))
            throw new Exception("A stopped listener must not refresh or publish to its replacement.");

        if (ListeningEpoch.CanPublish(current, current, 0, 0, at, afterSilence) ||
            ListeningEpoch.CanPublish(current, current, 0, 1, afterSilence, afterSilence + 2) ||
            !ListeningEpoch.CanPublish(current, current, 1, 1, afterSilence, afterSilence + 2))
            throw new Exception("Freshness and chord reset must apply to the snapshot's own receipt time.");

        long almost = at + (long)(1.34 * Stopwatch.Frequency);
        long expired = at + (long)(1.36 * Stopwatch.Frequency);
        if (!ListeningEpoch.Fresh(at, almost) || ListeningEpoch.Fresh(at, expired) || ListeningEpoch.Fresh(at + 1, at) ||
            !ListeningEpoch.HasRecentAudio(at, afterSilence) || ListeningEpoch.HasRecentAudio(at, at + 3 * Stopwatch.Frequency))
            throw new Exception("Keep context through brief pauses without accepting snapshots that are too old.");
        Console.WriteLine("Listening epoch | reject stale snapshots and hold context through short pauses passed");
    }
}
