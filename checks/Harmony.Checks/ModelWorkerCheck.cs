using System.Diagnostics;
using System.Text.Json;
using Harmony.Core;
using Harmony.Runtime;
using NAudio.Wave;

internal static class ModelWorkerCheck
{
    public static async Task RunAsync(string[] args)
    {
        bool requireDiscontinuity = args.Length == 5 && args[4] == "--require-reset-and-recovery";
        bool requireRecovery = requireDiscontinuity || args.Length == 5 && args[4] == "--require-recovery";
        if (args.Length != 4 && !requireRecovery) throw new ArgumentException("Provide config, worker script, manifest and a song ID.");
        int readyCount = 0;
        long restartedAt = 0;
        void TrackWorker(string line)
        {
            Console.WriteLine(line);
            if (line.Contains(": ready (pid ", StringComparison.Ordinal) && Interlocked.Increment(ref readyCount) > 1)
                Interlocked.Exchange(ref restartedAt, Stopwatch.GetTimestamp());
        }
        using var worker = LocalChordModel.TryCreate(args[0], Path.GetFullPath(args[1]), diagnostic: requireRecovery ? TrackWorker : null) ??
            throw new Exception("Could not start configured worker.");
        var deadline = Stopwatch.StartNew();
        while (!worker.IsReady && deadline.Elapsed.TotalSeconds < 65)
        {
            worker.ThrowIfConfigurationRejected();
            await Task.Delay(100);
        }
        worker.ThrowIfConfigurationRejected();
        if (!worker.IsReady) throw new Exception("Worker did not report ready.");
        Console.WriteLine($"Resident Python worker ready in {deadline.Elapsed.TotalSeconds:F2}s.");

        using var document = JsonDocument.Parse(File.ReadAllText(args[2]));
        var item = document.RootElement.EnumerateArray().Single(x => x.GetProperty("id").GetString() == args[3]);
        string path = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(args[2]))!, item.GetProperty("wav").GetString()!);
        // The harness can optionally point to the original stereo WAV for native sample rate testing.
        string stereo = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(args[2]))!, "source", args[3] + ".wav");
        using var reader = new WaveFileReader(File.Exists(stereo) ? stereo : path);
        var audio = reader.ToSampleProvider();
        int rate = audio.WaveFormat.SampleRate, channels = audio.WaveFormat.Channels;
        int block = rate / 50;
        var buffer = new float[block * channels];
        var input = new ModelAudioWindow(worker);
        var analyzer = new HarmonyAnalyzer();
        var clock = Stopwatch.StartNew();
        using var config = JsonDocument.Parse(File.ReadAllText(args[0]));
        bool rhythmEnabled = config.RootElement.TryGetProperty("BeatDirectory", out var beatPath) && beatPath.ValueKind == JsonValueKind.String;
        int fed = 0, predictions = 0, correct = 0, gradable = 0, rhythmFrames = 0, beforeRecovery = 0, afterRecovery = 0, afterDiscontinuity = 0;
        long resetAt = 0;
        double? firstPhaseTime = null, firstChordTime = null, postResetPhaseTime = null;
        var tempos = new List<int>();
        Chord? last = null;
        var heard = new List<string>();
        var reference = item.GetProperty("chords").EnumerateArray().Select(x => (
            Start: x.GetProperty("start").GetDouble(), End: x.GetProperty("end").GetDouble(),
            Root: x.GetProperty("root").GetInt32(), Mode: x.GetProperty("family").GetInt32())).ToArray();
        while (fed / (double)rate < (requireDiscontinuity ? 52 : requireRecovery ? 42 : 32) && audio.Read(buffer) is int read && read >= channels)
        {
            var mono = new float[read / channels];
            for (int i = 0, j = 0; i < mono.Length; i++, j += channels)
                mono[i] = channels == 1 ? buffer[j] : (buffer[j] + buffer[j + 1]) * .5f;
            fed += mono.Length;
            double now = fed / (double)rate;
            var wait = TimeSpan.FromSeconds(now) - clock.Elapsed;
            if (wait > TimeSpan.Zero) await Task.Delay(wait);
            long clockTicks = Stopwatch.GetTimestamp();
            bool reset = requireDiscontinuity && resetAt == 0 && now >= 32;
            if (reset)
            {
                if (input.RhythmAt(clockTicks).Phase is null)
                    throw new Exception("Need a live phase immediately before testing input discontinuity.");
                resetAt = clockTicks;
            }
            var packet = new AudioBlock(mono, rate, clockTicks, Discontinuity: reset);
            var model = input.Push(packet);
            var frame = analyzer.Push(packet, model);
            if (model is { Scores.Length: > 1 } && frame is not null)
            {
                predictions++;
                firstChordTime ??= now;
            }
            var rhythm = input.RhythmAt(Stopwatch.GetTimestamp());
            if (reset && (rhythm.Reading is not null || rhythm.Phase is not null))
                throw new Exception("A pre-discontinuity rhythm escaped on the new input epoch.");
            if (rhythm.Reading is { } beat && frame is not null)
            {
                rhythmFrames++;
                tempos.Add(beat.Bpm);
                if (requireRecovery && rhythm.Phase is { } phase)
                {
                    firstPhaseTime ??= now;
                    if (Volatile.Read(ref readyCount) == 1) beforeRecovery++;
                    long restart = Interlocked.Read(ref restartedAt);
                    if (restart != 0 && phase.BeatTime >= restart && resetAt == 0) afterRecovery++;
                    if (resetAt != 0 && phase.BeatTime >= resetAt)
                    {
                        afterDiscontinuity++;
                        postResetPhaseTime ??= Stopwatch.GetElapsedTime(resetAt).TotalSeconds;
                    }
                }
            }
            if (frame?.Chord is { } chord && frame.Chord != last)
            {
                heard.Add($"{now:F2}s={chord.Label}");
                last = frame.Chord;
            }
            if (frame is null || now < 8) continue;
            var expected = reference.FirstOrDefault(x => x.Start <= now && x.End > now);
            if (expected.End == 0 || expected.Mode < 0) continue;
            gradable++;
            if (frame.Chord is { } detected && detected.Root == expected.Root && Family(detected.Quality) == expected.Mode)
                correct++;
        }
        Console.WriteLine($"{args[3]} {rate} Hz {channels}ch → C# PCM → Python BTC → UI analyzer");
        Console.WriteLine($"External decision frames: {predictions}; covered score {correct}/{gradable}");
        if (rhythmEnabled)
        {
            tempos.Sort();
            if (rhythmFrames < 100 || args[3] == "RWC_P012" && Math.Abs(tempos[tempos.Count / 2] - 120) > 4)
                throw new Exception("Rhythm tracker did not provide the expected steady tempo.");
            Console.WriteLine($"Rhythm decision frames: {rhythmFrames}; median {tempos[tempos.Count / 2]} BPM.");
        }
        Console.WriteLine(string.Join(" ", heard.Take(22)));
        if (predictions < 180 || gradable == 0 || !worker.IsReady)
            throw new Exception("Worker did not provide sufficient live decisions.");
        if (requireRecovery)
        {
            if (beforeRecovery < 12 || afterRecovery < 45 || Volatile.Read(ref readyCount) != 2)
                throw new Exception("Fresh beat anchors did not return after a single process restart.");
            Console.WriteLine($"Beat phase frames before and after process recovery: {beforeRecovery}, {afterRecovery}.");
        }
        if (requireDiscontinuity)
        {
            if (resetAt == 0 || afterDiscontinuity < 45)
                throw new Exception("Fresh beat anchors did not return after the input epoch changed.");
            Console.WriteLine($"Beat phase frames after input discontinuity: {afterDiscontinuity}.");
            Console.WriteLine($"First beat phase {firstPhaseTime:F3} s, first BTC chord {firstChordTime:F3} s, phase after discontinuity {postResetPhaseTime:F3} s.");
        }
    }

    private static int Family(ChordQuality quality) => quality switch
    {
        ChordQuality.Major or ChordQuality.Major6 or ChordQuality.Dominant7 or ChordQuality.Major7 => 0,
        ChordQuality.Minor or ChordQuality.Minor6 or ChordQuality.Minor7 or ChordQuality.MinorMajor7 => 1,
        _ => -1
    };
}
