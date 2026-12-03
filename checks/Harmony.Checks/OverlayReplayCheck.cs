using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Harmony.Core;
using Harmony.Runtime;
using NAudio.Wave;

// Reuse the two production components, without the OS mixer or an audible playback stream.
internal static class OverlayReplayCheck
{
    public static async Task RunAsync(string[] args, bool package = false)
    {
        int required = package ? 3 : 4;
        if (args.Length < required || (package && args.Length != required))
            throw new ArgumentException(package ? "Provide package directory, manifest and trace output." :
                "Provide chord config, chord worker, manifest and trace output.");
        string manifestPath = Path.GetFullPath(args[required - 2]);
        string outputPath = args[required - 1];
        string? packageDirectory = package ? Path.GetFullPath(args[0]) : null;
        var flags = args.Skip(required).Where(s => s.StartsWith("--", StringComparison.Ordinal)).ToHashSet(StringComparer.Ordinal);
        const string ContextBassTrialFlag = "--key-context-bass";
        if (flags.Except(new[] { "--dsp-only", "--no-btc", "--no-beat", "--no-chord-stability", "--independent-beat", "--observe-key-terms", "--observe-key-contexts", "--record-key-inputs", "--trace-chord-timing", "--chord-8hz", "--split-beat", "--cold-worker", "--no-key-bass", "--audit-key-bass", "--probe-chord-publication", "--record-key-posteriors", ContextBassTrialFlag }).Any())
            throw new ArgumentException("Unrecognized replay feature flag.");
        bool dspOnly = flags.Contains("--dsp-only");
        bool btc = !dspOnly && !flags.Contains("--no-btc");
        bool stabilize = !flags.Contains("--no-chord-stability");
        bool beat = !flags.Contains("--no-beat");
        bool separateBeat = flags.Contains("--independent-beat");
        bool splitBeat = flags.Contains("--split-beat");
        bool coldWorker = flags.Contains("--cold-worker");
        bool observeKey = flags.Contains("--observe-key-terms");
        bool observeContexts = flags.Contains("--observe-key-contexts");
        bool recordInputs = flags.Contains("--record-key-inputs");
        bool traceTiming = package || flags.Contains("--trace-chord-timing");
        bool fastCadence = flags.Contains("--chord-8hz");
        bool keyBass = !flags.Contains("--no-key-bass");
        bool auditKeyBass = flags.Contains("--audit-key-bass");
        bool probePublication = flags.Contains("--probe-chord-publication");
        bool recordPosteriors = flags.Contains("--record-key-posteriors");
        if ((separateBeat || splitBeat) && (!btc || !beat) || separateBeat && splitBeat)
            throw new ArgumentException("Choose one decoupled schedule with both BTC and beat tracking enabled.");
        args = args.Take(required).Concat(args.Skip(required).Where(s => !s.StartsWith("--", StringComparison.Ordinal))).ToArray();
        using var manifest = JsonDocument.Parse(File.ReadAllText(manifestPath));
        bool suite = manifest.RootElement.ValueKind == JsonValueKind.Object;
        string? role = suite && manifest.RootElement.TryGetProperty("role", out var roleField) ? roleField.GetString() : null;
        string? version = suite && manifest.RootElement.TryGetProperty("version", out var versionField) ? versionField.GetString() : null;
        bool contextBassTrial = flags.Contains(ContextBassTrialFlag);
        if (contextBassTrial && (package || role != "development" || version is not ("harmony-suite-v1" or "harmony-modulation-v2") ||
            args.Length != required || !flags.SetEquals(["--trace-chord-timing", ContextBassTrialFlag])))
            throw new ArgumentException("Contextual bass is restricted to the standard development replay without other research options.");
        bool finalTape = recordInputs && !observeKey && !observeContexts && !auditKeyBass &&
            ((version == "harmony-key-profile-holdout-v1" && role == "sealed") ||
             (version == "harmony-key-profile-regression-v1" && role == "regression"));
        if ((observeKey || observeContexts || recordInputs) && role != "development" && !finalTape)
            throw new ArgumentException("Recording is restricted to development or the designated profile validation tape.");
        bool pitchValidation = role == "sealed" && version == "harmony-pitch-view-validation-v1";
        bool sealedBaseline = role == "sealed" && version is
            "harmony-bpsd-piano-v1" or "harmony-pop-remaining-modulation-v7" or "harmony-jazzsamba-tonal-head-v1" or
            "harmony-pop-fresh-stable-v8" or "harmony-pop-remaining-stable-v10" or "harmony-jazzsamba-heads-v1" or
            "harmony-musicnet-quartet-pilot-v1" or "harmony-pop-fresh-single-v9" or
            "harmony-mirex-cc-demo-v1" or "harmony-asap-written-signature-v1";
        bool publicationStress = role == "regression" && version == "harmony-chord-publication-stress-v1";
        bool rhythmValidation = role == "holdout" && version == "harmony-desktop-rhythm-v1";
        if (traceTiming && (!btc || (role != "development" && !pitchValidation &&
                !sealedBaseline && !rhythmValidation && !(publicationStress && probePublication))))
            throw new ArgumentException("Chord timing needs development data or the locked pitch-view validation.");
        if (rhythmValidation && (package || args.Length != required || !flags.SetEquals(["--trace-chord-timing"])))
            throw new ArgumentException("Rhythm holdout requires the complete, coupled desktop replay with timing.");
        if (sealedBaseline && traceTiming && (package || args.Length != required || !flags.SetEquals(["--trace-chord-timing"])))
            throw new ArgumentException("The sealed recordings require the baseline replay with timing.");
        if (pitchValidation && traceTiming && (fastCadence || !beat || separateBeat || splitBeat || !stabilize || !keyBass))
            throw new ArgumentException("The independent validation must keep its locked capture and decode path.");
        if (fastCadence && (!traceTiming || !beat || separateBeat || splitBeat || !stabilize))
            throw new ArgumentException("Change cadence only on the otherwise unchanged, instrumented coupled path.");
        if (probePublication && (!(role == "development" && version == "harmony-suite-v1" || publicationStress) || !traceTiming || !beat ||
            separateBeat || splitBeat || fastCadence || !stabilize || !keyBass || observeKey || observeContexts || recordInputs || auditKeyBass || recordPosteriors))
            throw new ArgumentException("Probe publication only on the original development cohort and unchanged 4 Hz analyzer.");
        if (recordPosteriors && (!recordInputs || !traceTiming || role != "development" ||
            (version != "harmony-suite-v1" && version != "harmony-modulation-v2") || !beat || separateBeat || splitBeat ||
            fastCadence || !stabilize || !keyBass || observeKey || observeContexts || auditKeyBass || probePublication))
            throw new ArgumentException("Posterior tape needs an unchanged 4 Hz baseline and timing on the fixed development cohorts.");
        if (recordInputs && !keyBass) throw new ArgumentException("Record the whole input of the default key estimator only.");
        string? workerScript = package ? null : Path.GetFullPath(args[1]);
        using var worker = dspOnly ? null : packageDirectory is not null
            ? LocalChordModel.TryCreateFromDirectory(packageDirectory, traceTiming)
            : LocalChordModel.TryCreate(args[0], workerScript!, beat && !separateBeat, btc, splitBeat, traceTiming);
        if (!dspOnly && worker is null &&
            (packageDirectory is null || File.Exists(Path.Combine(packageDirectory, "harmony-model.json"))))
            throw new InvalidOperationException("The model configuration could not be opened.");
        using var beatWorker = !separateBeat ? null : LocalChordModel.TryCreate(args[0], workerScript!, beatEnabled: true, btcEnabled: false) ??
            throw new InvalidOperationException("The independent beat configuration could not be opened.");
        int next = required;
        int? limitOption = null;
        if (next < args.Length && int.TryParse(args[next], out int value))
        {
            limitOption = value;
            next++;
        }
        if (args.Length != next) throw new ArgumentException("Unexpected replay arguments.");
        var warmup = Stopwatch.StartNew();
        if (coldWorker)
        {
            if (worker is null || beatWorker is not null)
                throw new ArgumentException("Cold replay requires one coupled worker.");
        }
        else
        {
            while ((worker is { IsReady: false } || beatWorker is { IsReady: false }) &&
                   warmup.Elapsed < TimeSpan.FromSeconds(70))
            {
                worker?.ThrowIfConfigurationRejected();
                beatWorker?.ThrowIfConfigurationRejected();
                await Task.Delay(100);
            }
            worker?.ThrowIfConfigurationRejected();
            beatWorker?.ThrowIfConfigurationRejected();
            if (worker is { IsReady: false }) throw new InvalidOperationException("BTC worker did not become ready.");
            if (beatWorker is { IsReady: false }) throw new InvalidOperationException("Independent beat worker did not become ready.");
        }
        string workerModes = package ? $"packageWorker={worker is not null}, " :
            $"BTC={worker is not null && btc}, stability={worker is not null && btc && stabilize}, " +
            $"beat={worker is not null && beat}, independentBeat={separateBeat}, ";
        Console.WriteLine((coldWorker ? "PCM starts during worker startup; " : $"Ready {warmup.Elapsed.TotalSeconds:F2} s; ") +
            workerModes + $"splitBeat={worker?.UsesSplitReplies == true}, keyBass={keyBass}");

        string root = Path.GetDirectoryName(manifestPath)!;
        var traces = new List<TrackTrace>();
        var recordings = (suite ? manifest.RootElement.GetProperty("tracks") : manifest.RootElement).EnumerateArray()
            .Where(x => suite || x.GetProperty("group").GetString() == "pop-rwc").ToArray();
        int limit = limitOption ?? recordings.Length;
        if (limit is < 1 || limit > recordings.Length) throw new ArgumentOutOfRangeException(nameof(args));
        if (coldWorker && limit != 1) throw new ArgumentException("Only the first recording starts with a cold process.");
        foreach (var item in recordings.Take(limit))
        {
            string id = item.GetProperty("id").GetString()!;
            string normalized = Path.Combine(root, item.GetProperty(suite ? "audio" : "wav").GetString()!);
            string guessed = Path.Combine(root, "source", id + ".wav");
            bool useNative = item.TryGetProperty("nativeAudio", out var stereo);
            string playback = useNative ? Path.Combine(root, stereo.GetString()!) : !suite && File.Exists(guessed) ? guessed : normalized;
            string? audioHash = null;
            if (suite && item.TryGetProperty(useNative ? "nativeSha256" : "audioSha256", out var expectedHash))
            {
                using var source = File.OpenRead(playback);
                audioHash = Convert.ToHexStringLower(SHA256.HashData(source));
                if (!string.Equals(audioHash, expectedHash.GetString(), StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException($"Replay input changed: {id}.");
            }
            if ((observeKey || auditKeyBass || observeContexts || recordInputs || probePublication) && audioHash is null)
                throw new InvalidDataException($"Missing audio fingerprint: {id}.");
            var regions = new List<RegionTrace>();
            using var monoFile = new WaveFileReader(normalized);
            double middle = Math.Round(monoFile.TotalTime.TotalSeconds / 2);
            var windows = suite ? item.GetProperty("windows").EnumerateArray()
                .Select(w => (Start: w.GetProperty("start").GetDouble(), End: w.GetProperty("end").GetDouble(),
                    Preroll: w.TryGetProperty("preroll", out var p) ? p.GetDouble() : 6d)).ToArray()
                : [(12d, 32d, 6d), (middle, middle + 20, 6d)];
            if (coldWorker && (windows.Length != 1 || windows[0].Preroll != 0))
                throw new ArgumentException("Cold replay needs one window without signal pre-roll.");
            foreach (var (start, end, preroll) in windows)
            {
                Console.WriteLine($"{id}: {start:F2}–{end:F2} s (with {preroll:F2} s signal pre-roll)");
                var region = await ReplayAsync(playback, start, end, preroll,
                    worker, stabilize, beatWorker, observeKey, keyBass, auditKeyBass, observeContexts, recordInputs, traceTiming,
                    fastCadence, probePublication, recordPosteriors, coldWorker, contextBassTrial);
                regions.Add(region);
                Console.WriteLine($"{id}: {region.Frames.Count} output frames, {region.Frames.Count(x => x.Modeled)} from BTC");
            }
            traces.Add(new(id, regions, audioHash));
            File.WriteAllText(outputPath, JsonSerializer.Serialize(traces));
        }
        if (traces.Count != limit || traces.SelectMany(x => x.Regions).Any(x => x.Frames.Count < (x.End - x.Start) * 10))
            throw new InvalidOperationException("Incomplete replay.");
    }

    private static async Task<RegionTrace> ReplayAsync(string file, double start, double end, double preroll,
        LocalChordModel? worker, bool stabilize, LocalChordModel? beatWorker,
        bool observeKey, bool keyBass, bool auditKeyBass, bool observeContexts, bool recordInputs, bool traceTiming, bool fastCadence,
        bool probePublication, bool recordPosteriors, bool coldWorker, bool contextBassTrial)
    {
        using var reader = new WaveFileReader(file);
        int rate = reader.WaveFormat.SampleRate, channels = reader.WaveFormat.Channels;
        var audio = reader.ToSampleProvider();
        long lengthInFrames = reader.Length / reader.WaveFormat.BlockAlign;
        long firstSample = (long)Math.Round((start - preroll) * rate);
        reader.Position = firstSample * reader.WaveFormat.BlockAlign;
        int blockSize = rate / 50;
        var buffer = new float[blockSize * channels];
        List<KeyRankUpdate>? updates = observeKey ? [] : null;
        List<KeyInputUpdate>? inputs = recordInputs ? [] : null;
        KeyEvidenceRanking? latestRanking = null, lastRecordedRanking = null;
        int bassTerms = 0, nonzeroBassTerms = 0;
        var contextBass = contextBassTrial ? new ContextBassProjection() : null;
        HarmonyAnalyzer? experimentalAnalyzer = contextBass is not null ? new(stabilize, contextBass) :
            observeKey || auditKeyBass || observeContexts || recordInputs || !keyBass || probePublication
            ? new(stabilize) { IncludeKeyBassEvidence = keyBass } : null;
        if ((observeKey || auditKeyBass) && experimentalAnalyzer is not null)
            experimentalAnalyzer.ObserveKeyRanking = value =>
            {
                if (observeKey) latestRanking = value;
                if (!auditKeyBass || value is null) return;
                bassTerms += value.Terms.Length;
                nonzeroBassTerms += value.Terms.Count(t => t.Bass != 0);
            };
        int[] contexts = [8, 11, 15];
        var shadows = observeContexts ? contexts.Select(s => new RollingKey(s * 12) { IncludeBassEvidence = keyBass }).ToArray() : null;
        double audioEnd = firstSample / (double)rate;
        long origin = 0;
        double Coordinate(long ticks) => start - preroll + Stopwatch.GetElapsedTime(origin, ticks).TotalSeconds;
        ChordEvidence? modelEvidence = null;
        if ((shadows is not null || inputs is not null) && experimentalAnalyzer is not null)
            experimentalAnalyzer.ObserveKeyInput = frame =>
            {
                ChordEvidence? posterior = recordPosteriors && frame is not null &&
                    modelEvidence is { Sequence: > 0, Scores.Length: > 0 } evidence ? evidence : null;
                if (inputs is not null)
                {
                    // The analyzer resets before it reads the starting block, not at that block's end.
                    double inputTime = inputs.Count == 0 && frame is null ? firstSample / (double)rate : audioEnd;
                    inputs.Add(new(inputTime, frame, posterior, posterior.HasValue ? Coordinate(Stopwatch.GetTimestamp()) : null));
                }
                if (shadows is null) return;
                foreach (var shadow in shadows)
                {
                    if (frame is null) shadow.Reset();
                    else shadow.Push(frame.Chroma, frame.Bass, frame.Chord, modelEvidence: frame.ModelEvidence,
                        modelChords: frame.ModelChords);
                }
            };
        List<ChordTiming>? timings = traceTiming ? [] : null;
        var publication = probePublication ? new ChordPublicationProbe(experimentalAnalyzer!) : null;
        var harmony = new HarmonySession(worker, stabilize, beatWorker, experimentalAnalyzer,
            timings is null ? null : timings.Add, fastCadence,
            publication is null && !recordPosteriors ? null : evidence => modelEvidence = evidence);
        long count = 0, stop = (long)((preroll + end - start) * rate);
        if (firstSample + stop > lengthInFrames) throw new InvalidDataException("Track is shorter than the benchmark region.");
        var trace = new List<OutputFrame>();
        origin = Stopwatch.GetTimestamp();
        double? workerReady = null;
        while (count < stop && audio.Read(buffer) is int read && read >= channels)
        {
            var mono = new float[read / channels];
            for (int i = 0, j = 0; i < mono.Length; i++, j += channels)
                mono[i] = channels == 1 ? buffer[j] : (buffer[j] + buffer[j + 1]) * .5f;
            count += mono.Length;
            double samplesNow = count / (double)rate;
            audioEnd = (firstSample + count) / (double)rate;
            TimeSpan until = TimeSpan.FromSeconds(samplesNow) - Stopwatch.GetElapsedTime(origin);
            if (until > TimeSpan.Zero) await Task.Delay(until);
            var block = new AudioBlock(mono, rate, Stopwatch.GetTimestamp());
            var frame = harmony.Push(block);
            if (coldWorker && workerReady is null) worker?.ThrowIfConfigurationRejected();
            if (coldWorker && workerReady is null && worker?.IsReady == true)
                workerReady = Stopwatch.GetElapsedTime(origin).TotalSeconds;
            if (samplesNow < preroll || (frame is null && publication is null)) continue;
            double observedAt = Coordinate(Stopwatch.GetTimestamp());
            publication?.Push(block, observedAt, modelEvidence, frame, harmony.UsedChordModel);
            if (frame is null) continue;
            double? beatAt = frame.Rhythm is { } rhythm ? Coordinate(rhythm.BeatTime) : null;
            if (updates is not null && (updates.Count == 0 || !ReferenceEquals(lastRecordedRanking, latestRanking)))
            {
                lastRecordedRanking = latestRanking;
                updates.Add(ToKeyRankUpdate(observedAt, latestRanking));
            }
            KeyContextFrame[]? contextsAtFrame = null;
            if (shadows is not null)
            {
                var normal = shadows[^1];
                if (normal.Candidate != frame.Candidate || normal.Confirmed != frame.Key ||
                    (normal.Confirmed?.Signature ?? normal.Signature) != frame.Signature)
                    throw new InvalidDataException("The identical-context control does not reproduce the active key estimator.");
                contextsAtFrame = shadows.Select((s, i) => new KeyContextFrame(contexts[i], s.Confirmed?.Tonic,
                    s.Confirmed?.Minor, s.Candidate?.Tonic, s.Candidate?.Minor, s.Confirmed?.Signature ?? s.Signature)).ToArray();
            }
            trace.Add(new(observedAt, frame.Chord?.Label ?? "N", frame.Chord?.Root ?? -1,
                harmony.UsedChordModel, frame.BeatsPerMinute,
                frame.Key?.Tonic, frame.Key?.Minor, frame.Candidate?.Tonic, frame.Candidate?.Minor, frame.Signature,
                false, beatAt, frame.Rhythm?.Period, contextsAtFrame, inputs?.Count,
                harmony.MatchingChordTimingSequence,
                frame.Rhythm?.DownbeatTime is { } down ? Coordinate(down) : null, frame.Rhythm?.BeatsPerBar,
                traceTiming && harmony.TonalChord != frame.Chord ? harmony.TonalChord?.Label ?? "N" : null));
        }
        if (coldWorker)
        {
            if (workerReady is null) throw new InvalidOperationException("Worker did not become ready during cold replay.");
            Console.WriteLine($"Worker ready {workerReady:F3} s after the PCM clock started.");
        }
        return new(start, end, preroll, rate, channels, trace, updates,
            auditKeyBass ? new(bassTerms, nonzeroBassTerms) : null, inputs,
            timings?.Select(t => new ChordTimingRow(t.Sequence, Coordinate(t.AudioEnd), Coordinate(t.Submitted),
                Coordinate(t.Ready), Coordinate(t.Consumed), t.Candidates, t.PreparedCqt, t.PitchViewCount,
                t.TorchThreads, t.Display)).ToArray(),
            traceTiming ? (fastCadence ? .125 : .25) : null, publication?.Finish(),
            contextBass is null ? null : new(contextBass.AdjustedAssessments, contextBass.MinimumScale));
    }

    private sealed record TrackTrace(string Id, List<RegionTrace> Regions,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? AudioSha256);
    private sealed record RegionTrace(double Start, double End, double Preroll, int SampleRate, int Channels,
        List<OutputFrame> Frames,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] List<KeyRankUpdate>? KeyRanks,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] BassAudit? KeyBassAudit,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] List<KeyInputUpdate>? KeyInputs,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ChordTimingRow[]? ChordTimings,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double? ChordRequestPeriod,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ChordPublicationProbe.Report? ChordPublication,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ContextBassAudit? ContextBass);
    private sealed record ContextBassAudit(int AdjustedAssessments, double MinimumScale);
    private sealed record ChordTimingRow(long? Sequence, double AudioEnd, double Submitted, double Ready, double Consumed,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ChordRank[]? Candidates,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool PreparedCqt,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] int PitchViewCount,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] int TorchThreads,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ChordDisplayRank? Display = null);
    private sealed record BassAudit(int TotalTerms, int NonzeroTerms);
    internal static KeyRankUpdate ToKeyRankUpdate(double time, KeyEvidenceRanking? snapshot) => new(time,
        snapshot is null ? null : new(snapshot.Top.Tonic * 2 + (snapshot.Top.Minor ? 1 : 0),
            snapshot.Terms.Select(t => new RawKeyTerms(t.Total, t.Chroma, t.Bass, t.Harmony, t.Cadence, t.Independent)).ToArray()));
    internal sealed record KeyRankUpdate(double Time, RawKeyRanking? Ranking);
    private sealed record KeyInputUpdate(double AudioEnd, KeyInputEvidence? Input,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ChordEvidence? Posterior,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double? At);
    internal sealed record RawKeyRanking(int Top, RawKeyTerms[] Terms);
    internal sealed record RawKeyTerms(double Total, double Chroma, double Bass, double Harmony, double Cadence,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] double Independent);
    private sealed record OutputFrame(double Time, string Label, int Root, bool Modeled, int? Bpm,
        int? KeyTonic, bool? KeyMinor, int? CandidateTonic, bool? CandidateMinor, int? Signature, bool KeyModeled,
        double? BeatTime, [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double? BeatPeriod,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] KeyContextFrame[]? KeyContexts,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? KeyInputsThrough,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] long? ChordTimingSequence,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double? DownbeatTime,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? BeatsPerBar,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? TonalChord = null);
    private sealed record KeyContextFrame(int Seconds, int? KeyTonic, bool? KeyMinor,
        int? CandidateTonic, bool? CandidateMinor, int? Signature);
}
