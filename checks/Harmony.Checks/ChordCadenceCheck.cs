using Harmony.Core;
using Harmony.Runtime;

internal static class ChordCadenceCheck
{
    public static void Run()
    {
        foreach (bool fast in new[] { false, true })
        {
            var worker = new Fake();
            var window = new ModelAudioWindow(worker, fastCadence: fast);
            window.Push(new(new float[48000], 8000, 1));
            if (worker.Requests != 1) throw new Exception("Both rates must keep the six-second warmup.");
            worker.Pending!.SetResult(new(new(new Chord(0, ChordQuality.Major)), null));
            window.Push(new(new float[1000], 8000, 2));
            if (worker.Requests != (fast ? 2 : 1)) throw new Exception("The request hop did not match its configured cadence.");
            window.Push(new(new float[1000], 8000, 3));
            if (worker.Requests != 2) throw new Exception("A busy worker must never queue audio.");
            window.Push(new(new float[8000], 8000, 4));
            if (worker.Requests != 2) throw new Exception("Backpressure is unchanged at both rates.");
        }
        var early = new Fake(LocalChordModel.HistorySeconds / 3);
        var opening = new ModelAudioWindow(early);
        opening.Push(new(Enumerable.Repeat(.1f, 15999).ToArray(), 8000, 0));
        if (early.Requests != 0) throw new Exception("Short rhythm input must start with two seconds of received audio.");
        opening.Push(new([.2f], 8000, 0));
        if (early.LastWindow is not { Length: 16000 } prefix || prefix[0] != .1f || prefix[^1] != .2f)
            throw new Exception("The starting request must contain real PCM in its original order.");
        var marker = new Chord(0, ChordQuality.Major);
        early.Pending!.SetResult(new(new(marker), null));
        var leaked = opening.Push(new(Enumerable.Repeat(.3f, 32001).ToArray(), 8000, 0));
        if (leaked is not null || early.LastWindow is not { Length: 48000 } full || full[15998] != .2f || full[^1] != .3f)
            throw new Exception("A short request cannot publish a chord, and the full window must carry the latest six seconds.");
        early.Pending!.SetResult(new(new(marker), null));
        if (opening.Push(new([.4f], 8000, 0))?.Chord != marker)
            throw new Exception("A full window must publish its chord after rhythm startup.");
        opening.Push(new(new float[1000], 8000, 0, Discontinuity: true));
        if (early.Requests != 2 || opening.Push(new(new float[15000], 8000, 0)) is not null || early.Requests != 3 || early.LastWindow!.Length != 16000)
            throw new Exception("A discontinuity must return to a fresh two-second prefix.");
        Console.WriteLine("Chord cadence | 4/8 Hz shared warmup, request hop and backpressure passed");
    }

    private sealed class Fake(int initialSeconds = LocalChordModel.HistorySeconds) : IChordSampleWorker
    {
        public bool IsReady => true;
        public int InitialHistorySeconds => initialSeconds;
        public int Requests { get; private set; }
        public TaskCompletionSource<ModelReading?>? Pending { get; private set; }
        public float[]? LastWindow { get; private set; }

        public ChordRequest TryStart(PcmWindow samples, int rate, int epoch, long sampleCursor)
        {
            Requests++;
            LastWindow = [..samples.First, ..samples.Second];
            Pending = new();
            return new(Pending.Task);
        }
    }
}
