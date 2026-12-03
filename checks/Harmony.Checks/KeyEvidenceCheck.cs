using Harmony.Core;

internal static class KeyEvidenceCheck
{
    public static void Run()
    {
        CheckConfirmationSupport();
        CheckModelConfirmation();
        var baseline = new RollingKey();
        var instrumented = new RollingKey();
        var noBass = new RollingKey { IncludeBassEvidence = false };
        var shadow = new RollingKey(15 * 12);
        var compact = new RollingKey(8 * 12);
        var membership = new RollingKey { ScoreProjection = new KeyResearchProjection(KeyPitchExperiment.ScaleMembership) };
        var hierarchy = new RollingKey { ScoreProjection = new KeyResearchProjection(KeyPitchExperiment.SignatureAndTonic) };
        var preserved = new RollingKey { ScoreProjection = new KeyResearchProjection(KeyPitchExperiment.SignatureAndTonicOriginalEligibility) };
        var agree = new RollingKey { ScoreProjection = new KeyResearchProjection(KeyPitchExperiment.SignatureAndTonicAgreement) };
        var oneHot = new RollingKey();
        KeyEvidenceRanking? oneHotRank = null;
        oneHot.ObserveRanking = rank => oneHotRank = rank;
        KeyEvidenceRanking? uniformScale = null, factored = null, originalEligibility = null, agreeing = null;
        membership.ObserveRanking = rank => uniformScale = rank;
        hierarchy.ObserveRanking = rank => factored = rank;
        preserved.ObserveRanking = rank => originalEligibility = rank;
        agree.ObserveRanking = rank => agreeing = rank;
        instrumented.ObserveInput = frame =>
        {
            foreach (var copy in new[] { shadow, compact })
            {
                if (frame is null) copy.Reset();
                else copy.Push(frame.Chroma, frame.Bass, frame.Chord, modelEvidence: frame.ModelEvidence,
                    modelChords: frame.ModelChords);
            }
        };
        KeyEvidenceRanking? latest = null;
        KeyEvidenceRanking? withoutBass = null;
        noBass.ObserveRanking = rank => withoutBass = rank;
        bool sawCadence = false;
        instrumented.ObserveRanking = rank =>
        {
            latest = rank;
            if (rank is null) return;
            if (rank.Terms.Length != 24 || rank.Terms.Select(t => t.Key).Distinct().Count() != 24 ||
                rank.Terms.Single(t => t.Key == rank.Top).Total != rank.Terms.Max(t => t.Total))
                throw new Exception("Evidence snapshot must contain the actual top key and all 24 scores.");
            foreach (var item in rank.Terms)
            {
                if (item.Total != item.Chroma + item.Harmony + item.Bass)
                    throw new Exception("Evidence components no longer reproduce the production ranking.");
                if (item.Cadence > 0 && item.Key == new MusicalKey(0, false)) sawCadence = true;
            }
        };
        double[] chroma = [1.0, .03, .62, .04, .8, .51, .02, .84, .02, .48, .03, .62];
        double[] bass = [1.0, 0, 0, 0, 0, 0, 0, .2, 0, 0, 0, 0];
        Chord[] progression = [new(0, ChordQuality.Major), new(5, ChordQuality.Major), new(7, ChordQuality.Dominant7)];
        var cMinor = new Chord(0, ChordQuality.Minor);
        var average = KeyResearchProjection.ExpectedChordFunctions([new(progression[0], .50), new(cMinor, .30), new(null, .05)]);
        if (Math.Abs(average[0] - (.50 * .28 - .30 * .16)) > 1e-12 ||
            Math.Abs(average[1] - (.30 * .28 - .50 * .16)) > 1e-12)
            throw new Exception("Unknown and omitted mass must not become confidence in an observed chord.");
        for (int frame = 0; frame < 216; frame++)
        {
            var chord = progression[frame / 12 % progression.Length];
            baseline.Push(chroma, bass, chord);
            instrumented.Push(chroma, bass, chord);
            noBass.Push(chroma, bass, chord);
            membership.Push(chroma, bass, chord);
            hierarchy.Push(chroma, bass, chord);
            preserved.Push(chroma, bass, chord);
            agree.Push(chroma, bass, chord);
            oneHot.Push(chroma, bass, chord, KeyResearchProjection.ExpectedChordFunctions([new(chord, 1)]));
            if (baseline.Confirmed != instrumented.Confirmed || baseline.Candidate != instrumented.Candidate ||
                baseline.Alternate != instrumented.Alternate || baseline.Signature != instrumented.Signature)
                throw new Exception("Observing raw terms changed the production decision.");
            if (shadow.Confirmed != instrumented.Confirmed || shadow.Candidate != instrumented.Candidate || shadow.Signature != instrumented.Signature)
                throw new Exception("The same-evidence control disagrees with the default estimator.");
            if (oneHot.Confirmed != instrumented.Confirmed || oneHot.Candidate != instrumented.Candidate || oneHot.Signature != instrumented.Signature ||
                latest is { } l && oneHotRank is { } o && !l.Terms.SequenceEqual(o.Terms))
                throw new Exception("A one-hot posterior must leave harmonic, evidence, and cadence decisions identical.");
            if (latest is { } all && withoutBass is { } minus)
            {
                for (int i = 0; i < all.Terms.Length; i++)
                {
                    var a = all.Terms[i];
                    var b = minus.Terms[i];
                    if (b.Bass != 0 || b.Key != a.Key || b.Chroma != a.Chroma || b.Harmony != a.Harmony ||
                        b.Cadence != a.Cadence || b.Total != a.Chroma + a.Harmony)
                        throw new Exception("Disabling the bass vote must only remove its key evidence.");
                }
            }
            if (latest is { } full && uniformScale is { } present &&
                (Math.Abs(present.Terms[0].Chroma - present.Terms[19].Chroma) > 1e-12 ||
                 !present.Terms.Zip(full.Terms).All(pair => pair.First.Harmony == pair.Second.Harmony && pair.First.Bass == pair.Second.Bass)))
                throw new Exception("A scale-only profile must leave chord/bass votes intact and agree on relative modes.");
            if (latest is { } original && uniformScale is { } scale && factored is { } factor)
            {
                double origRelativeGap = original.Terms[0].Total - original.Terms[19].Total;
                double factoredGap = factor.Terms[0].Total - factor.Terms[19].Total;
                double groupedMass = Math.Exp(9 * factor.Terms[0].Total) + Math.Exp(9 * factor.Terms[19].Total);
                if (Math.Abs(origRelativeGap - factoredGap) > 1e-12 ||
                    Math.Abs(Math.Log(groupedMass) / 9 - scale.Terms[0].Chroma) > 1e-12)
                    throw new Exception("Signature probability must factor without changing relative-key ordering.");
            }
            if (preserved.Candidate.HasValue != instrumented.Candidate.HasValue ||
                factored is { } f && originalEligibility is { } r && (f.Top != r.Top || !f.Terms.SequenceEqual(r.Terms)))
                throw new Exception("Eligibility calibration must keep the original nomination gate and the factored ranking.");
            if (agree.Candidate != preserved.Candidate || agreeing is { } av && originalEligibility is { } vr &&
                (av.Top != vr.Top || !av.Terms.SequenceEqual(vr.Terms)))
                throw new Exception("Confirmation agreement must not change nomination or ranking.");
        }
        if (latest is null || !sawCadence) throw new Exception("No cadence observed for a known dominant-to-tonic pattern.");
        var independent = Enumerable.Range(-12, 24).Select(i => i * .003).ToArray();
        var originalTerms = latest.Terms;
        var expected = originalTerms.Select((t, i) => t with
            { Total = t.Total + independent[i], Independent = independent[i] }).ToArray();
        var reversed = new KeyAssessment(originalTerms.Reverse().Select(t => (t.Key, t.Total)).ToList(), originalTerms.ToArray(), null);
        var fused = KeyScoring.ApplyCue(reversed, independent);
        if (fused.OriginalEligibility != originalTerms.Max(t => t.Total) || fused.Terms is null ||
            !fused.Terms.SequenceEqual(expected) || !fused.Ranking.SequenceEqual(expected.Reverse().Select(t => (t.Key, t.Total))))
            throw new Exception("A cue must preserve the acoustic gate and target the same keys even after ranking order changes.");
        instrumented.Reset();
        if (latest is not null || shadow.Confirmed is not null || compact.Confirmed is not null)
            throw new Exception("A replay must discard evidence after a reset.");
        if (KeyChordOracleCheck.Decode("G:7/3", 7, 0).Chord != new Chord(7, ChordQuality.Dominant7) ||
            KeyChordOracleCheck.Decode("N", -1, -1).Kind != "annotated_silence" ||
            KeyChordOracleCheck.Decode("X", -1, -1).Kind != "unavailable" ||
            KeyChordOracleCheck.Decode("C:maj9", 0, 0).Kind != "triad_projection")
            throw new Exception("Reference chords must retain dominant resolution, explicit silence and unknowns.");
        var heard = new Chord(5, ChordQuality.Minor);
        var target = KeyChordOracleCheck.Decode("G:7/3", 7, 0);
        if (KeyChordOracleCheck.Project(heard, target, KeyChordOracleCheck.Projection.Root) != new Chord(7, ChordQuality.Minor) ||
            KeyChordOracleCheck.Project(heard, target, KeyChordOracleCheck.Projection.Quality) != new Chord(5, ChordQuality.Dominant7) ||
            KeyChordOracleCheck.Project(heard, target, KeyChordOracleCheck.Projection.Presence) != heard ||
            KeyChordOracleCheck.Project(null, target, KeyChordOracleCheck.Projection.Presence) != target.Chord ||
            KeyChordOracleCheck.Project(heard, KeyChordOracleCheck.Decode("X", -1, -1), KeyChordOracleCheck.Projection.All) != heard)
            throw new Exception("Chord source isolation must only change the requested root, quality or presence.");
        Console.WriteLine("Key evidence | score parity, bass isolation, cadence and reset passed");
    }

    private static void CheckConfirmationSupport()
    {
        var support = new KeyConfirmationSupport();
        var c = new MusicalKey(0, false);
        var g = new MusicalKey(7, false);
        for (int i = 1; i <= 4; i++)
        {
            support.Observe(c, .071);
            if (support.CanConfirm(switching: true) != (i == 4))
                throw new Exception("Constant legacy-margin support must reach confirmation at its legacy dwell.");
        }
        support.Observe(g, .01);
        for (int i = 0; i < 80; i++) support.Observe(g, .01);
        if (support.CanConfirm(switching: false))
            throw new Exception("Weak correlated evidence or a new nomination must not keep past confidence.");
        for (int i = 1; i <= 3; i++)
        {
            support.Reset();
            for (int n = 0; n < i; n++) support.Observe(c, .052);
            if (support.CanConfirm(switching: false) != (i == 3))
                throw new Exception("Initial confirmation uses the original three-step dwell at its calibrated margin.");
        }
        support.Observe(null, 1);
        if (support.CanConfirm(switching: false)) throw new Exception("No candidate may retain accumulated confirmation support.");
    }

    private static void CheckModelConfirmation()
    {
        var c = new MusicalKey(0, false);
        var g = new MusicalKey(7, false);
        static KeyAssessment Rank(MusicalKey winner, MusicalKey runner, double gap) =>
            new([(winner, .8), (runner, .8 - gap)], null, null);

        var modeled = new KeyConfirmation();
        var dsp = new KeyConfirmation();
        foreach (double gap in new[] { .08, .08, .03 })
        {
            modeled.Update(Rank(c, g, gap), true, null, modelEvidence: true);
            dsp.Update(Rank(c, g, gap), true, null);
        }
        if (modeled.Confirmed != c || dsp.Confirmed is not null)
            throw new Exception("Only model-backed confirmation uses the whole winning streak.");
        foreach (double gap in new[] { .02, .02, .02, .09 })
            modeled.Update(Rank(g, c, gap), true, null, modelEvidence: true);
        if (modeled.Confirmed != g) throw new Exception("A strong last observation must still confirm a real switch.");
        foreach (double gap in new[] { .09, .09, .09, .04 })
            modeled.Update(Rank(c, g, gap), true, null, modelEvidence: true);
        if (modeled.Confirmed != c) throw new Exception("A weaker final reading must not discard sustained key support.");

        var tracker = new RollingKey();
        List<bool?> recorded = [];
        tracker.ObserveInput = input => recorded.Add(input?.ModelEvidence);
        double[] tones = new double[12];
        tracker.Push(tones, tones, null, modelEvidence: true);
        tracker.Push(tones, tones, null);
        tracker.Reset();
        tracker.Push(tones, tones, null);
        if (!recorded.SequenceEqual(new bool?[] { true, true, null, false }))
            throw new Exception("Model context must survive a missing reply and end with the key epoch.");
    }
}
