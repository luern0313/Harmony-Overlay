using System.Diagnostics;
using Harmony.Core;
using Harmony.Runtime;

internal static class SplitRhythmCheck
{
    public static void Run()
    {
        const int rate = 8000;
        long at = 10 * Stopwatch.Frequency;
        long now = at;
        var worker = new SplitWorker(() => now);
        var timing = new List<ChordTiming>();
        var window = new ModelAudioWindow(worker, timing.Add, timestamp: () => now);
        var chord = new Chord(0, ChordQuality.Major);
        var chordPart = new ModelReading(new(chord), null);
        var rhythmPart = new ModelReading(null, new(120, .20, .20, .5, 4));
        window.Push(new(new float[rate * 6], rate, at));
        if (worker.Requests.Count != 1) throw new Exception("Expected first split request.");
        var first = worker.Requests[0];
        now = at + Stopwatch.Frequency / 4;
        first.Early.SetResult(chordPart with { AvailableAt = now });
        var early = window.Push(new(new float[rate / 4], rate, now));
        if (early?.Chord != chord || window.RhythmAt(at).Phase is not null || worker.Requests.Count != 1)
            throw new Exception("Early chord must be available while its rhythm reply is still pending.");
        if (timing.Count != 1 || timing[0].Sequence != early?.Sequence || timing[0].AudioEnd != at ||
            ChordTiming.From(1, 100, 99, 110, 120) is not null)
            throw new Exception("A timing sample must identify the causal early chord and use chronological clocks.");
        first.End.SetResult(rhythmPart);
        now = at + Stopwatch.Frequency / 2;
        var both = window.Push(new(new float[1], rate, now));
        long expected = at - (long)(.2 * Stopwatch.Frequency);
        if (both?.Sequence != early?.Sequence ||
            window.RhythmAt(now).Phase?.BeatTime != expected || worker.Requests.Count != 2)
            throw new Exception("Late rhythm must retain the request's audio time and not publish the chord twice.");

        worker.Requests[1].End.SetResult(null);
        now = at + 5 * Stopwatch.Frequency / 4;
        window.Push(new(new float[rate / 4], rate, now));
        if (window.RhythmAt(at + 5 * Stopwatch.Frequency / 4) is not { Reading.Bpm: 120, Phase.BeatTime: var held } ||
            held != expected || window.RhythmAt(at + 2 * Stopwatch.Frequency).Phase is not null ||
            window.RhythmAt(at + 3 * Stopwatch.Frequency).Reading is not null)
            throw new Exception("One missed result must not erase or extend the old rhythm clock.");

        var stale = worker.Requests[2];
        now = at + 2 * Stopwatch.Frequency;
        if (window.Push(new(new float[1], rate, now, Discontinuity: true)) is not null ||
            window.RhythmAt(now).Reading is not null)
            throw new Exception("Input discontinuity must clear both channels immediately.");
        stale.Early.SetResult(chordPart);
        stale.End.SetResult(rhythmPart);
        if (window.Push(new(new float[1], rate, at + Stopwatch.Frequency * 2)) is not null ||
            window.RhythmAt(at + 2 * Stopwatch.Frequency).Reading is not null)
            throw new Exception("Discard both sides of a late reply from a previous input.");

        now = at + Stopwatch.Frequency * 3;
        window.Push(new(new float[rate * 6], rate, now));
        var forget = worker.Requests[3];
        window.ForgetChord();
        forget.Early.SetResult(chordPart);
        forget.End.SetResult(rhythmPart);
        now += Stopwatch.Frequency / 2;
        if (window.Push(new(new float[1], rate, now)) is not null || window.RhythmAt(now).Phase is null)
            throw new Exception("Rechecking chords must suppress the old chord and preserve its rhythm.");

        now = at;
        var pausedWorker = new SplitWorker(() => now);
        var pausedWindow = new ModelAudioWindow(pausedWorker, timestamp: () => now);
        pausedWindow.Push(new(new float[rate * 6], rate, at));
        pausedWorker.Requests[0].Early.SetResult(chordPart);
        pausedWorker.Requests[0].End.SetResult(rhythmPart);
        now = at + Stopwatch.Frequency / 4;
        var priorChord = pausedWindow.Push(new(new float[rate / 4], rate, now));
        if (pausedWindow.RhythmAt(at).Reading?.Bpm != 120 || priorChord?.Chord != chord)
            throw new Exception("Expected an active chord and rhythm before the pause.");
        pausedWorker.Requests[1].End.SetResult(LocalChordModel.DecodeRhythmTail("""{"Kind":"rhythm","Rhythm":null,"ResetRhythm":true}"""));
        now = at + Stopwatch.Frequency / 2;
        var afterPause = pausedWindow.Push(new(new float[rate / 4], rate, now));
        if (pausedWindow.RhythmAt(at + Stopwatch.Frequency / 2) != (null, null) ||
            afterPause?.Sequence != priorChord?.Sequence)
            throw new Exception("A rhythm reset must clear BPM and phase without clearing the chord lane.");
        pausedWorker.Requests[2].End.SetResult(rhythmPart);
        now = at + 3 * Stopwatch.Frequency / 4;
        pausedWindow.Push(new(new float[1], rate, now));
        if (pausedWindow.RhythmAt(at + 3 * Stopwatch.Frequency / 4).Phase?.BeatTime != at + Stopwatch.Frequency / 2 - (long)(.20 * Stopwatch.Frequency))
            throw new Exception("The first rhythm after a pause must use the new request's anchor.");
        Console.WriteLine("Split rhythm | early chord, original clock, brief misses and resets passed");
    }

    private sealed class SplitWorker(Func<long> clock) : IChordSampleWorker
    {
        public bool IsReady => true;
        public List<(TaskCompletionSource<ModelReading?> Early, TaskCompletionSource<ModelReading?> End)> Requests { get; } = [];

        public ChordRequest TryStart(PcmWindow samples, int rate, int epoch, long sampleCursor)
        {
            var early = new TaskCompletionSource<ModelReading?>();
            var end = new TaskCompletionSource<ModelReading?>();
            Requests.Add((early, end));
            return new(end.Task, early.Task, clock());
        }
    }
}
