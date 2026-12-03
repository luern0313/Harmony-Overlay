using System.Text.Json;
using System.Text.Json.Nodes;
using Harmony.Core;
using Harmony.Runtime;

// Development-only counterfactual. The displayed chord stream is never changed.
internal static class KeyChordOracleCheck
{
    internal readonly record struct Substitution(Chord? Chord, string Kind);
    internal enum Projection
    {
        All, Root, Quality, Presence, ContextBass, CausalPath, ContextBassCausalPath, ScaleProfile, SignatureFirst, SignatureFirstOriginalEligibility,
        SignatureFirstAgreement, Rankings, Posterior, ConfirmationSupport,
        CompressedFrameChroma, AlternateFrameChroma, ContrastFrameChroma, SegmentedMemory, SegmentKeyMixture, SegmentSignatureMixture,
        ArchivedScoreDeltas
    }
    private sealed record Span(double Start, double End, Substitution Value);
    private sealed record CapturedInput(double AudioEnd, KeyInputEvidence? Input, ChordEvidence? Posterior, double? At);
    private sealed record PostedReply(long? Sequence, double Consumed, ChordRank[]? Candidates, bool PreparedCqt, int PitchViewCount, int TorchThreads);
    private sealed record SegmentUpdate(double Time, KeySegmentAudit? Audit);

    internal static Substitution Decode(string label, int root, int family)
    {
        if (label == "N") return new(null, "annotated_silence");
        if (root < 0) return new(null, "unavailable");
        string clean = label.Replace('♭', 'b').Replace('♯', '#').Split('/')[0];
        int extension = clean.IndexOf('(');
        if (extension > 0 && clean[extension - 1] != ':') clean = clean[..extension];
        if (LocalChordModel.Parse(clean)?.Chord is { } chord)
        {
            if (chord.Root != root) throw new InvalidDataException("Annotation spelling disagrees with its root.");
            return new(chord, "exact_family");
        }
        return family is 0 or 1
            ? new(new Chord(root, family == 0 ? ChordQuality.Major : ChordQuality.Minor), "triad_projection")
            : new(null, "unavailable");
    }

    private static JsonArray ArrayAt(JsonNode value, string key) =>
        value[key]?.AsArray() ?? throw new InvalidDataException($"Missing {key}.");

    internal static Chord? Project(Chord? observed, Substitution verified, Projection arm)
    {
        if (verified.Kind == "unavailable") return observed;
        return arm switch
        {
            Projection.All => verified.Chord,
            Projection.Presence => observed.HasValue == verified.Chord.HasValue ? observed : verified.Chord,
            Projection.Root when observed is { } a && verified.Chord is { } b => a with { Root = b.Root },
            Projection.Quality when observed is { } a && verified.Chord is { } b => a with { Quality = b.Quality },
            _ => observed,
        };
    }

    public static void Run(string[] args)
    {
        KeyBaseline? chosenBaseline = null;
        if (args.LastOrDefault()?.StartsWith("--baseline=", StringComparison.Ordinal) == true)
        {
            chosenBaseline = args[^1] switch
            {
                "--baseline=production" => KeyBaseline.Production,
                "--baseline=acoustic" => KeyBaseline.AcousticOnly,
                _ => throw new ArgumentException("Choose --baseline=production or --baseline=acoustic.")
            };
            args = args[..^1];
        }
        if (args.Length is < 4 or > 6)
            throw new ArgumentException("Supply manifest, input trace, projected trace, audit output and optional projection.");
        var arm = args.Length == 4 ? Projection.All : args[4] switch
        {
            "root" => Projection.Root,
            "quality" => Projection.Quality,
            "presence" => Projection.Presence,
            "scale-profile" => Projection.ScaleProfile,
            "signature-first" => Projection.SignatureFirst,
            "signature-first-original-eligibility" => Projection.SignatureFirstOriginalEligibility,
            "signature-first-agreement" => Projection.SignatureFirstAgreement,
            "rankings" => Projection.Rankings,
            "posterior" => Projection.Posterior,
            "confirmation-support" => Projection.ConfirmationSupport,
            "context-bass" => Projection.ContextBass,
            "causal-path" => Projection.CausalPath,
            "context-bass-causal-path" => Projection.ContextBassCausalPath,
            "segmented-memory" => Projection.SegmentedMemory,
            "segment-key-mixture" => Projection.SegmentKeyMixture,
            "segment-signature-mixture" => Projection.SegmentSignatureMixture,
            "compressed-frame-chroma" => Projection.CompressedFrameChroma,
            "alternate-frame-chroma" => Projection.AlternateFrameChroma,
            "contrast-frame-chroma" => Projection.ContrastFrameChroma,
            "archived-score-deltas" => Projection.ArchivedScoreDeltas,
            _ => throw new ArgumentException("Unrecognized tape projection."),
        };
        bool useDeltas = arm == Projection.ArchivedScoreDeltas;
        if (useDeltas != (args.Length == 6))
            throw new ArgumentException("This projection needs the corresponding causal input tape.");
        bool bassTrial = arm is Projection.ContextBass or Projection.ContextBassCausalPath;
        bool pathTrial = arm is Projection.CausalPath or Projection.ContextBassCausalPath;
        bool segmentTrial = arm is Projection.SegmentedMemory or Projection.SegmentKeyMixture or Projection.SegmentSignatureMixture;
        bool unchangedChords = useDeltas || bassTrial || pathTrial || segmentTrial || arm is Projection.Rankings or Projection.ScaleProfile or Projection.SignatureFirst or
            Projection.SignatureFirstOriginalEligibility or Projection.SignatureFirstAgreement or Projection.Posterior or
            Projection.ConfirmationSupport or Projection.CompressedFrameChroma or Projection.AlternateFrameChroma or
            Projection.ContrastFrameChroma;
        // Keep the published research arms reproducible when replaying older tapes.
        bool historicalAcoustic = unchangedChords && arm is not
            (Projection.Rankings or Projection.Posterior or Projection.ArchivedScoreDeltas);
        var experimentBaseline = chosenBaseline ?? (historicalAcoustic ? KeyBaseline.AcousticOnly : KeyBaseline.Production);
        if (arm == Projection.Rankings && experimentBaseline != KeyBaseline.Production)
            throw new ArgumentException("The rankings export reproduces the recorded production baseline.");
        Console.WriteLine($"Key experiment {arm} on {experimentBaseline} baseline");
        var manifest = JsonNode.Parse(File.ReadAllText(args[0]))!;
        var role = manifest["role"]?.GetValue<string>();
        var version = manifest["version"]?.GetValue<string>();
        bool development = role == "development" && (useDeltas ? version is "harmony-suite-v1" or "harmony-modulation-v2" or
            "harmony-key-evidence-dev-v1" or "harmony-key-transition-dev-v1" :
            version == "harmony-modulation-v2" || unchangedChords && version == "harmony-suite-v1");
        bool validation = arm == Projection.SignatureFirstAgreement &&
            ((version == "harmony-key-profile-holdout-v1" && role == "sealed") ||
             (version == "harmony-key-profile-regression-v1" && role == "regression"));
        if (!development && !validation)
            throw new ArgumentException("The tape probe is limited to designated development cohorts.");
        KeyScoreDeltaTape? deltas = useDeltas ? new(args[5], args[0], args[1]) : null;
        var tracks = ArrayAt(manifest, "tracks").ToDictionary(t => t!["id"]!.GetValue<string>(), t => t!);
        var capture = JsonNode.Parse(File.ReadAllText(args[1]))!.AsArray();
        if (capture.Count != tracks.Count || !capture.Select(t => t!["Id"]!.GetValue<string>()).ToHashSet().SetEquals(tracks.Keys))
            throw new InvalidDataException("The oracle needs the full development trace.");
        var coverage = new Dictionary<string, Dictionary<string, int>>();
        foreach (var record in capture)
        {
            string id = record!["Id"]!.GetValue<string>();
            var track = tracks[id];
            var shaField = track["nativeAudio"] is null ? "audioSha256" : "nativeSha256";
            if (!string.Equals(record["AudioSha256"]?.GetValue<string>(), track[shaField]!.GetValue<string>(), StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"Audio mismatch: {id}.");
            var count = coverage[id] = new Dictionary<string, int>();
            var expected = ArrayAt(track, "windows");
            var recorded = ArrayAt(record, "Regions");
            if (expected.Count != recorded.Count) throw new InvalidDataException("Window count changed.");
            Span[] reference = unchangedChords ? [] :
                ArrayAt(track, "chords").Select(c => new Span(c!["start"]!.GetValue<double>(), c["end"]!.GetValue<double>(),
                    Decode(c["label"]!.GetValue<string>(), c["root"]!.GetValue<int>(), c["family"]!.GetValue<int>()))).ToArray();
            for (int i = 0; i < recorded.Count; i++)
            {
                var region = recorded[i]!.AsObject();
                var bounds = expected[i]!;
                if (region["Start"]!.GetValue<double>() != bounds["start"]!.GetValue<double>() ||
                    region["End"]!.GetValue<double>() != bounds["end"]!.GetValue<double>() ||
                    region["Preroll"]!.GetValue<double>() != (bounds["preroll"]?.GetValue<double>() ?? 6))
                    throw new InvalidDataException("Replay bounds changed.");
                var inputs = ArrayAt(region, "KeyInputs").Deserialize<CapturedInput[]>()!;
                if (inputs.Length == 0 || inputs.Zip(inputs.Skip(1)).Any(p => p.First.AudioEnd > p.Second.AudioEnd))
                    throw new InvalidDataException("Unordered or missing key input tape.");
                double windowStart = bounds["start"]!.GetValue<double>();
                var deltaWindow = deltas?.Open(id, windowStart, bounds["end"]!.GetValue<double>());
                Dictionary<long, PostedReply>? replies = null;
                if (arm == Projection.Posterior)
                {
                    var taken = ArrayAt(region, "ChordTimings").Deserialize<PostedReply[]>()!;
                    if (region["ChordRequestPeriod"]?.GetValue<double>() != .25 || taken.Length == 0 ||
                        taken.Any(r => !r.PreparedCqt || r.PitchViewCount != 3))
                        throw new InvalidDataException("Posterior replay requires the verified three-view capture at 4 Hz.");
                    replies = taken.Where(r => r.Sequence.HasValue).ToDictionary(r => r.Sequence!.Value, r => r);
                }
                int inputIndex = 0, refIndex = 0;
                var baseline = new RollingKey();
                var segment = arm switch
                {
                    Projection.SegmentedMemory => new SegmentedKeyProjection(),
                    Projection.SegmentKeyMixture => new SegmentedKeyProjection(SegmentReadout.KeyMixture),
                    Projection.SegmentSignatureMixture => new SegmentedKeyProjection(SegmentReadout.SignatureMixture),
                    _ => null
                };
                List<SegmentUpdate>? segments = segmentTrial ? [] : null;
                var oracle = arm == Projection.Rankings ? null : new RollingKey
                {
                    Baseline = experimentBaseline,
                    ConfirmationPolicy = arm == Projection.ConfirmationSupport ? new KeyConfirmationSupport() : null,
                    StateDecoder = pathTrial ? new CausalKeyPath() : null,
                    ScoreProjection = arm switch
                    {
                        Projection.ContextBass or Projection.ContextBassCausalPath => new ContextBassProjection(),
                        Projection.SegmentedMemory or Projection.SegmentKeyMixture or Projection.SegmentSignatureMixture => segment,
                        Projection.ScaleProfile => new KeyResearchProjection(KeyPitchExperiment.ScaleMembership),
                        Projection.SignatureFirst => new KeyResearchProjection(KeyPitchExperiment.SignatureAndTonic),
                        Projection.SignatureFirstOriginalEligibility => new KeyResearchProjection(KeyPitchExperiment.SignatureAndTonicOriginalEligibility),
                        Projection.SignatureFirstAgreement => new KeyResearchProjection(KeyPitchExperiment.SignatureAndTonicAgreement),
                        Projection.CompressedFrameChroma => new KeyResearchProjection(KeyPitchExperiment.CompressedFrameChroma),
                        Projection.AlternateFrameChroma => new KeyResearchProjection(KeyPitchExperiment.AlternateFrameChroma),
                        Projection.ContrastFrameChroma => new KeyResearchProjection(KeyPitchExperiment.ContrastFrameChroma),
                        _ => null
                    }
                };
                bool observeProjection = bassTrial || pathTrial || segmentTrial ||
                    arm is Projection.Posterior or Projection.CompressedFrameChroma or Projection.AlternateFrameChroma or
                        Projection.ContrastFrameChroma;
                List<OverlayReplayCheck.KeyRankUpdate>? ranks = oracle is null || observeProjection ? [] : null;
                List<OverlayReplayCheck.KeyRankUpdate>? projectedRanks = observeProjection ? [] : null;
                KeyEvidenceRanking? latestRanking = null, recordedRanking = null;
                KeyEvidenceRanking? latestProjectedRanking = null, recordedProjectedRanking = null;
                if (ranks is not null || useDeltas) baseline.ObserveRanking = ranking => latestRanking = ranking;
                if (projectedRanks is not null) oracle!.ObserveRanking = ranking => latestProjectedRanking = ranking;
                foreach (var cell in ArrayAt(region, "Frames"))
                {
                    var frame = cell!.AsObject();
                    double time = frame["Time"]!.GetValue<double>();
                    int passed = frame["KeyInputsThrough"]!.GetValue<int>();
                    if (passed < inputIndex || passed > inputs.Length) throw new InvalidDataException("Frame read beyond its causal input tape.");
                    if (passed > 0 && inputs[passed - 1].AudioEnd > frame["Time"]!.GetValue<double>() + .05)
                        throw new InvalidDataException("An input index points beyond the audio already received.");
                    while (inputIndex < passed)
                    {
                        var current = inputs[inputIndex++];
                        if (current.Input is not { } data)
                        {
                            baseline.Reset();
                            oracle?.Reset();
                            continue;
                        }
                        var precedingRank = latestRanking;
                        baseline.Push(data.Chroma, data.Bass, data.Chord,
                            modelEvidence: data.ModelEvidence, modelChords: data.ModelChords);
                        if (oracle is null) continue;
                        while (refIndex < reference.Length && reference[refIndex].End <= current.AudioEnd) refIndex++;
                        var substitute = refIndex < reference.Length && reference[refIndex].Start <= current.AudioEnd
                            ? reference[refIndex].Value : new(null, "unavailable");
                        bool substituteChord = !unchangedChords;
                        var kind = substituteChord ? substitute.Kind : "unchanged_chord_input";
                        count[kind] = count.GetValueOrDefault(kind) + 1;
                        var projected = substituteChord ? Project(data.Chord, substitute, arm) : data.Chord;
                        if (projected != data.Chord) count["observations_changed"] = count.GetValueOrDefault("observations_changed") + 1;
                        ChordCandidate[]? hypotheses = null;
                        if (replies is not null && current.Posterior is { } posterior)
                        {
                            if (current.At is not double seen || !double.IsFinite(seen) ||
                                seen > frame["Time"]!.GetValue<double>() + 1e-7 ||
                                !replies.TryGetValue(posterior.Sequence, out var reply) || reply.Consumed > seen ||
                                reply.Candidates is null ||
                                posterior.Scores is not { Length: > 0 } rank || rank.Length != reply.Candidates.Length ||
                                !rank.SequenceEqual(reply.Candidates.Select(c => new ChordCandidate(LocalChordModel.Parse(c.Label)?.Chord, c.Score))))
                                throw new InvalidDataException($"A key input does not match a consumed candidate list: {id}.");
                            hypotheses = rank;
                            count["posterior_input_ticks"] = count.GetValueOrDefault("posterior_input_ticks") + 1;
                        }
                        double[]? independent = null;
                        if (deltaWindow is not null)
                        {
                            if (data.Independent is not null)
                                throw new InvalidDataException("The score tape requires original rankings without another key source.");
                            independent = deltaWindow.At(inputIndex, current.AudioEnd, time, latestRanking,
                                !ReferenceEquals(precedingRank, latestRanking));
                        }
                        if (data.AlternateChroma is not null)
                        {
                            if (arm is not (Projection.AlternateFrameChroma or Projection.ContrastFrameChroma))
                                throw new InvalidDataException("Only the labelled chroma projection may read the alternate vector.");
                            count["alternate_pitch_ticks"] = count.GetValueOrDefault("alternate_pitch_ticks") + 1;
                        }
                        var chordFunctions = hypotheses is null ? null : KeyResearchProjection.ExpectedChordFunctions(hypotheses);
                        oracle.Push(data.Chroma, data.Bass, projected, chordFunctions, independent,
                            alternateChroma: data.AlternateChroma, modelEvidence: data.ModelEvidence,
                            modelChords: data.ModelChords);
                    }
                    if (frame["KeyTonic"]?.GetValue<int>() != baseline.Confirmed?.Tonic ||
                        frame["KeyMinor"]?.GetValue<bool>() != baseline.Confirmed?.Minor ||
                        frame["CandidateTonic"]?.GetValue<int>() != baseline.Candidate?.Tonic ||
                        frame["CandidateMinor"]?.GetValue<bool>() != baseline.Candidate?.Minor ||
                        frame["Signature"]?.GetValue<int>() != (baseline.Confirmed?.Signature ?? baseline.Signature))
                        throw new InvalidDataException($"Input tape does not reproduce displayed key and signature: {id}/{frame["Time"]}.");
                    if (oracle is not null)
                    {
                        frame["KeyTonic"] = oracle.Confirmed?.Tonic;
                        frame["KeyMinor"] = oracle.Confirmed?.Minor;
                        frame["CandidateTonic"] = oracle.Candidate?.Tonic;
                        frame["CandidateMinor"] = oracle.Candidate?.Minor;
                        frame["Signature"] = oracle.Confirmed?.Signature ?? oracle.Signature;
                    }
                    else
                    {
                        count["exact_frames"] = count.GetValueOrDefault("exact_frames") + 1;
                    }
                    if (ranks is not null && (ranks.Count == 0 || !ReferenceEquals(recordedRanking, latestRanking)))
                    {
                        recordedRanking = latestRanking;
                        ranks.Add(OverlayReplayCheck.ToKeyRankUpdate(time, latestRanking));
                    }
                    if (projectedRanks is not null && (projectedRanks.Count == 0 || !ReferenceEquals(recordedProjectedRanking, latestProjectedRanking)))
                    {
                        recordedProjectedRanking = latestProjectedRanking;
                        projectedRanks.Add(OverlayReplayCheck.ToKeyRankUpdate(time, latestProjectedRanking));
                        segments?.Add(new(time, latestProjectedRanking is null ? null : segment!.Last));
                    }
                    frame.Remove("KeyInputsThrough");
                }
                if (ranks is not null) region["KeyRanks"] = JsonSerializer.SerializeToNode(ranks);
                if (projectedRanks is not null)
                    region[segmentTrial ? "SegmentedKeyRanks" :
                        bassTrial || pathTrial ? "JointTrialKeyRanks" : "PosteriorKeyRanks"] =
                        JsonSerializer.SerializeToNode(projectedRanks);
                if (segments is not null) region["KeySegmentAudit"] = JsonSerializer.SerializeToNode(segments);
                if (deltaWindow is not null)
                {
                    deltaWindow.Complete();
                    count["score_delta_updates"] = count.GetValueOrDefault("score_delta_updates") + deltaWindow.Applied;
                }
                region.Remove("KeyInputs");
            }
        }
        deltas?.Complete();
        if (useDeltas && !coverage.Values.Any(row => row.GetValueOrDefault("score_delta_updates") > 0))
            throw new InvalidDataException("The replay consumed no fitted score updates.");
        if (arm == Projection.Posterior && coverage.Values.Any(row => row.GetValueOrDefault("posterior_input_ticks") < 60))
            throw new InvalidDataException("Not enough proven posterior-bearing inputs on every recording.");
        File.WriteAllText(args[2], capture.ToJsonString());
        File.WriteAllText(args[3], JsonSerializer.Serialize(coverage));
        Console.WriteLine($"Key tape {arm} | full baseline parity, causal input and projection coverage passed");
    }
}
