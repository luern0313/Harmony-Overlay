using System.Diagnostics;
using Harmony.Core;
using Harmony.Runtime;

internal static class ChordFreshnessCheck
{
    private const int Rate = 8000;
    private static readonly Chord Label = new(0, ChordQuality.Major);

    public static void Run()
    {
        long now = Tick(100);
        var worker = new Worker(() => now);
        var timings = new List<ChordTiming>();
        var window = new ModelAudioWindow(worker, timings.Add, timestamp: () => now);
        long audioEnd = Tick(0);
        window.Push(new(new float[Rate * 6], Rate, now, AudioEndTicks: audioEnd));
        now = Tick(900);
        worker.Finish(new(new(Label), new(120, .2, .2, .5, 4)));
        if (window.Push(new([.1f], Rate, now)) is not null)
            throw new Exception("A freshly consumed reply must not revive a chord from a stale audio window.");
        if (timings.Single() is not { Sequence: null } rejected || rejected.AudioEnd != audioEnd || rejected.Consumed != now)
            throw new Exception("An expired reply must remain diagnosable without a published chord sequence.");
        if (window.RhythmAt(now) is not { Reading.Bpm: 120, Phase.BeatTime: var beat } ||
            beat != audioEnd - (long)(.2 * Stopwatch.Frequency))
            throw new Exception("The chord age gate must not discard an independently usable beat anchor.");

        VerifyHeldExpiry();
        VerifyEarlyReply();
        Console.WriteLine("Chord freshness | audio-clock expiry, stale split replies and independent rhythm passed");
    }

    private static void VerifyHeldExpiry()
    {
        long now = Tick(0);
        var worker = new Worker(() => now);
        var window = new ModelAudioWindow(worker, timestamp: () => now);
        window.Push(new(new float[Rate * 6], Rate, now, AudioEndTicks: 0));
        now = Tick(700);
        worker.Finish(new(new(Label), null));
        var fresh = window.Push(new([.1f], Rate, now));
        if (fresh?.Chord != Label)
            throw new Exception("A reply within the source-age budget should be accepted when only the receipt clock is available.");
        now = Tick(800);
        if (window.Push(new([.1f], Rate, now))?.Sequence != fresh?.Sequence)
            throw new Exception("The chord should remain valid at the age boundary.");
        now = Tick(801);
        if (window.Push(new([.1f], Rate, now)) is not null)
            throw new Exception("Holding a reply must expire from audio end, not from its acceptance time.");
    }

    private static void VerifyEarlyReply()
    {
        long now = Tick(0);
        var worker = new Worker(() => now, split: true);
        var window = new ModelAudioWindow(worker, timestamp: () => now);
        window.Push(new(new float[Rate * 6], Rate, now));
        now = Tick(900);
        worker.FinishEarly(new(new(Label), null));
        if (window.Push(new([.1f], Rate, now)) is not null)
            throw new Exception("A split early reply must meet the same audio-age limit as a combined reply.");
        worker.Finish(new(null, new(120, .2, .2, .5, 4)));
        now = Tick(950);
        if (window.Push(new(new float[Rate / 4], Rate, now)) is not null ||
            window.RhythmAt(now).Phase?.BeatTime != Tick(-200))
            throw new Exception("A late but usable rhythm tail must not publish its expired chord or move the beat anchor.");
        now = Tick(1050);
        worker.FinishEarly(new(new(Label), null));
        if (window.Push(new([.1f], Rate, now))?.Chord != Label)
            throw new Exception("The next fresh early chord should recover without waiting for its rhythm tail.");
    }

    private static long Tick(int milliseconds) => (10_000L + milliseconds) * Stopwatch.Frequency / 1000;

    private sealed class Worker(Func<long> clock, bool split = false) : IChordSampleWorker
    {
        private TaskCompletionSource<ModelReading?>? _pending;
        private TaskCompletionSource<ModelReading?>? _early;
        public bool IsReady => true;

        public ChordRequest TryStart(PcmWindow samples, int rate, int epoch, long sampleCursor)
        {
            _pending = new();
            _early = split ? new() : null;
            return new(_pending.Task, _early?.Task, clock());
        }

        public void Finish(ModelReading reading) => _pending!.SetResult(reading with { AvailableAt = clock() });
        public void FinishEarly(ModelReading reading) => _early!.SetResult(reading with { AvailableAt = clock() });
    }
}
