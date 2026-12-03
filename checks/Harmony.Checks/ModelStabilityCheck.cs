using System.Text.Json;
using Harmony.Core;
using Harmony.Runtime;

internal static class ModelStabilityCheck
{
    public static void Run()
    {
        CheckIndependentReadouts();
        var unknown = LocalChordModel.DecodeTimedReply("""{"Candidates":[{"Label":"X","Score":0.8},{"Label":"G:maj","Score":0.2}]}""");
        if (unknown.Chord is not null || unknown.AvailableAt <= 0 || unknown.PreparedCqt ||
            unknown.RawCandidates is not [{ Label: "X" }, { Label: "G:maj" }])
            throw new Exception("The timing observer must retain the raw rank even when the display parser cannot use its winner.");
        const string preparedReply = """{"Candidates":[{"Label":"G:maj","Score":0.8}],"PreparedCqt":true,"PitchViewCount":3,"TorchThreads":2}""";
        if (LocalChordModel.DecodeTimedReply(preparedReply) is not { PreparedCqt: true, PitchViewCount: 3, TorchThreads: 2 } ||
            LocalChordModel.DecodeReply(preparedReply) is not { PreparedCqt: false, PitchViewCount: 0, TorchThreads: 0 })
            throw new Exception("The CQT mode marker belongs only to the timing observer.");
        var stabilize = new ModelChordStability();
        var c = new Chord(0, ChordQuality.Major);
        var c7 = new Chord(0, ChordQuality.Major7);
        var am = new Chord(9, ChordQuality.Minor);
        var uncertain7 = new ChordEvidence(c7, 1, [new(c7, .48), new(c, .35)]);
        var first = new ModelChordStability();
        if (first.Peek(uncertain7, c) != c || first.Peek(uncertain7, c) != c ||
            first.Choose(uncertain7 with { Sequence = 2 }, c) != c || first.Choose(uncertain7 with { Sequence = 3 }, c) != c7)
            throw new Exception("Shadow presentation must not consume a model response or advance confirmation.");
        if (stabilize.Choose(uncertain7, c) != c || stabilize.Choose(uncertain7, c) != c ||
            stabilize.Choose(uncertain7 with { Sequence = 2 }, c) != c7)
            throw new Exception("Rendering the same inference must not advance the decoration confirmation.");
        if (stabilize.Choose(new(am, 3, [new(am, .45), new(c7, .35)]), c7) != am)
            throw new Exception("A new root must not wait for decoration hysteresis.");
        if (stabilize.Choose(new(c7, 4, [new(c7, .88), new(am, .08)]), am) != c7 ||
            stabilize.Choose(new(c, 5, [new(c, .84), new(c7, .09)]), c7) != c)
            throw new Exception("Decisive chord changes should not be delayed.");

        var guarded = new ModelChordStability(protectUncertainRoots: true);
        var gm = new Chord(7, ChordQuality.Minor);
        var gm7 = new Chord(7, ChordQuality.Minor7);
        var nearTie = new ChordEvidence(gm7, 1, [new(gm7, .46), new(c, .40)]);
        if (guarded.Choose(nearTie, c) != c || guarded.Choose(nearTie, c) != c ||
            guarded.Choose(new(gm, 2, [new(gm, .45), new(c, .40)]), c) != gm)
            throw new Exception("Only independent rank replies with the same new basic chord should confirm a weak root change.");
        if (guarded.Choose(new(c, 3, [new(c, .85), new(gm, .10)]), gm) != c ||
            guarded.Choose(new(am, 4, [new(am, .42), new(gm, .38)]), c) != am)
            throw new Exception("Decisive or unopposed root changes should remain immediate.");

        var engine = new HarmonyAnalyzer();
        const int rate = 48000;
        int[] notes = [40, 60, 64, 67]; // E2 under a C major triad.
        double[] phaseSteps = notes.Select(n => 2 * Math.PI * 440 * Math.Pow(2, (n - 69) / 12d) / rate).ToArray();
        HarmonyFrame? frame = null;
        for (int start = 0; start < rate; start += 1200)
        {
            var pcm = new float[1200];
            for (int i = 0; i < pcm.Length; i++)
                pcm[i] = (float)phaseSteps.Select((p, n) => Math.Sin(p * (i + start)) * (n == 0 ? .18 : .06)).Sum();
            frame = engine.Push(new(pcm, rate, 0), new ChordEvidence(c)) ?? frame;
        }
        if (frame is not { BassPitchClass: 4 } || frame.Chord != c)
            throw new Exception($"Bass should be E without replacing the C root. Actual: {frame?.BassPitchClass}, {frame?.Chord}");
        var shadow = new ChordPublicationProbe(engine);
        var key = new MusicalKey(0, false);
        var current = frame with { Key = key, Candidate = key, Alternate = null };
        var sounding = new AudioBlock([.05f, -.05f], rate, 0);
        shadow.Push(sounding, 1, new(c, 1), current, true);
        shadow.Push(sounding with { Samples = [0f, 0f] }, 1.02, new(am, 2), null, false);
        shadow.Push(sounding, 1.04, new(am, 3), null, false);
        shadow.Push(sounding, 1.08, new(am, 3), current with { Chord = am, Key = new MusicalKey(9, true) }, true);
        var observation = shadow.Finish();
        if (observation.Counts.GetValueOrDefault("quietPcm") != 1 ||
            observation.Attempts is not [{ Time: 1.04, Until: 1.08, SameEvidence: true, SameKey: false }])
            throw new Exception("Shadow evidence must skip quiet blocks and record a changed key as a disagreement.");
        var restart = new ChordPublicationProbe(engine);
        restart.Push(sounding, 2, new(c, 1), current, true);
        restart.Push(sounding, 2.03, new(am, 2), null, false);
        restart.Push(sounding with { Discontinuity = true }, 2.04, null, null, false);
        restart.Push(sounding, 2.05, new(am, 2), null, false);
        if (restart.Finish().Attempts is not [{ Time: 2.03, Until: 2.04, Outcome: "discontinuity", SameEvidence: false }])
            throw new Exception("A dropped stream must retire its pending preview and require a new modeled frame.");
        Console.WriteLine("Model stability and separate bass | passed");
    }

    private static void CheckIndependentReadouts()
    {
        const string packet = """{"Candidates":[{"Label":"N","Score":0.6},{"Label":"D:min","Score":0.3}],"Display":{"Label":"D:min","Decisive":false}}""";
        var d = new Chord(2, ChordQuality.Minor);
        var c = new Chord(0, ChordQuality.Major);
        var g = new Chord(7, ChordQuality.Major);
        var g7 = new Chord(7, ChordQuality.Dominant7);
        var atOnset = new ChordEvidence(c, 1, [new(c, .5), new(g, .35)]) { Display = new(g, false) };
        var catchup = new ModelChordStability();
        if (catchup.Choose(atOnset, c) != g ||
            catchup.Choose(new(g7, 2, [new(g7, .54), new(g, .42)]), g) != g7 ||
            catchup.Choose(new(g, 3, [new(g, .52), new(g7, .46)]), g7) != g7)
            throw new Exception("Accept the calibrated onset extension once, then resume decoration hysteresis.");
        var reply = LocalChordModel.DecodeTimedReply(packet);
        if (reply.Chord is not { Chord: null } reading || reading.DisplayChord != d ||
            reading.Scores is not [{ Chord: null }, { Chord: not null }] || reply.Display?.Label != "D:min")
            throw new Exception("A rescued display must retain the model's no-chord evidence for key tracking.");
        var stock = new HarmonyAnalyzer();
        var enhanced = new HarmonyAnalyzer();
        int different = 0, confirmed = 0;
        const int rate = 12000, block = 240;
        int[] roots = [0, 5, 7, 0];
        int[] intervals = [0, 4, 7];
        for (int start = 0; start < 19 * rate; start += block)
        {
            int root = roots[(start / rate) % roots.Length];
            var chord = new Chord(root, ChordQuality.Major);
            var evidence = new ChordEvidence(chord, 1 + start / (rate / 4), [new(chord, .75), new(null, .25)]);
            var display = evidence with { Display = start < 9 * rate ? new ChordReadout(d, false) : new ChordReadout(null, true) };
            float[] pcm = new float[block];
            if (start < 15 * rate)
                for (int i = 0; i < block; i++)
                    foreach (int interval in intervals)
                        pcm[i] += (float)(.08 * Math.Sin(2 * Math.PI * (start + i) / rate *
                            440 * Math.Pow(2, (48 + root + interval - 69) / 12d)));
            var input = new AudioBlock(pcm, rate, start);
            // Exercise one temporary worker miss and the native silence clear.
            bool available = start < 13 * rate || start >= 14 * rate;
            var a = stock.Push(input, available ? evidence : null);
            var b = enhanced.Push(input, available ? display : null);
            if ((a is null) != (b is null)) throw new Exception("Analysis clock moved.");
            if (a is null || b is null) continue;
            if (a.Chord != enhanced.TonalChord || a.Key != b.Key || a.Candidate != b.Candidate ||
                a.Alternate != b.Alternate || a.Signature != b.Signature)
                throw new Exception("A displayed chord leaked into the key evidence.");
            if (a.Key.HasValue) confirmed++;
            if (b.Chord != a.Chord) different++;
            if (start > 18.8 * rate && (b.Chord.HasValue || b.Key.HasValue))
                throw new Exception("A previous display survived digital silence.");
        }
        if (different < 50 || confirmed == 0)
            throw new Exception("The fixture did not exercise distinct readouts and confirmed keys.");
        enhanced.RestartChordHistory();
        if (enhanced.TonalChord is not null) throw new Exception("Chord restart left old context.");
    }

    public static void WriteTrace(string[] args)
    {
        if (args.Length != 2) throw new ArgumentException("Provide input and output JSON paths.");
        using var doc = JsonDocument.Parse(File.ReadAllText(args[0]));
        var result = new List<object>();
        foreach (var clip in doc.RootElement.EnumerateArray())
        {
            var regions = new List<object>();
            foreach (var region in clip.GetProperty("Regions").EnumerateArray())
            {
                var decoder = new ModelChordStability();
                Chord? visible = null;
                var observed = new List<object>();
                long sequence = 0;
                foreach (var entry in region.GetProperty("Events").EnumerateArray())
                {
                    var scores = entry.GetProperty("Candidates").EnumerateArray().Select(row => (
                        Label: row.GetProperty("Label").GetString(), Probability: row.GetProperty("Score").GetDouble())).ToArray();
                    if (LocalChordModel.Parse(scores[0].Label) is { } evidence)
                    {
                        var candidates = scores.Select(c => new ChordCandidate(LocalChordModel.Parse(c.Label)?.Chord, c.Probability)).ToArray();
                        visible = decoder.Choose(evidence with { Sequence = ++sequence, Scores = candidates }, visible);
                    }
                    else { decoder.Reset(); visible = null; }
                    observed.Add(new object[] { entry.GetProperty("Time").GetDouble(), visible?.Label ?? "N", entry.GetProperty("Cost").GetDouble() });
                }
                regions.Add(new object[] { region.GetProperty("Start").GetDouble(), region.GetProperty("End").GetDouble(), observed });
            }
            result.Add(new { Id = clip.GetProperty("Id").GetString(), Timeline = regions });
        }
        File.WriteAllText(args[1], JsonSerializer.Serialize(result));
    }
}
