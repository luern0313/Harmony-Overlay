using Harmony.Core;

internal static class ChordKeyEvidenceCheck
{
    private static KeyAssessment Original(int transpose)
    {
        var ranking = new List<(MusicalKey Key, double Score)>();
        for (int root = 0; root < 12; root++)
        for (int mode = 0; mode < 2; mode++)
            ranking.Add((new(root, mode == 1), .8 - .017 * ((root - transpose + 12) % 12) - .013 * mode));
        return new(ranking, null, null);
    }

    private static Queue<KeyEvidenceFrame> Sequence(int shift, params (int Root, ChordQuality Quality, int Frames)[] spans)
    {
        var frames = new Queue<KeyEvidenceFrame>();
        foreach (var (root, quality, count) in spans)
        {
            var chord = new Chord((root + shift) % 12, quality);
            ChordCandidate[] ranks = [new(chord, .65), new(new Chord((chord.Root + 7) % 12, ChordQuality.Major), .2), new(null, .1)];
            for (int i = 0; i < count; i++)
                frames.Enqueue(new(new double[12], new double[12], chord, null, null, null, ranks));
        }
        return frames;
    }

    public static void Run()
    {
        double[]? baseline = null;
        for (int shift = 0; shift < 12; shift++)
        {
            var cue = new ChordKeyEvidence();
            var frames = Sequence(shift, (0, ChordQuality.Major, 60), (2, ChordQuality.Minor7, 18),
                (7, ChordQuality.Dominant7, 21), (0, ChordQuality.Major, 12));
            var first = cue.Apply(frames, Original(shift));
            var current = first;
            for (int i = 0; i < 4; i++) current = cue.Apply(frames, Original(shift));
            if (current.OriginalEligibility != .8) throw new Exception("New harmonic evidence must preserve the original signal gate.");
            var scores = current.Ranking.Select(x => x.Score).ToArray();
            if (baseline is null) baseline = scores;
            for (int k = 0; k < 24; k++)
                if (Math.Abs(baseline[k] - scores[(k + 2 * shift) % 24]) > 1e-12)
                    throw new Exception("Harmonic evidence depends on the absolute pitch spelling.");
            cue.Reset();
            if (!first.Ranking.SequenceEqual(cue.Apply(frames, Original(shift)).Ranking))
                throw new Exception("Reset leaked a previous phrase or collection.");
        }
        var context = new ChordKeyEvidence();
        context.Apply(Sequence(0, (0, ChordQuality.Dominant7, 45), (5, ChordQuality.Major, 44)), Original(0));
        if (!context.PreferAcoustic(new(0, false), new(5, false)))
            throw new Exception("Two neighboring chords alone must not overturn an established key.");
        context.Apply(Sequence(0, (0, ChordQuality.Dominant7, 7), (5, ChordQuality.Major, 90)), Original(0));
        if (context.PreferAcoustic(new(0, false), new(5, false)))
            throw new Exception("A clearly established new tonic must be able to take over.");
        context.Reset();
        context.Apply(Sequence(0, (1, ChordQuality.Major, 80), (5, ChordQuality.Major, 10),
            (4, ChordQuality.Major, 15), (2, ChordQuality.Minor, 5), (0, ChordQuality.Major, 70)), Original(0));
        if (!context.PreferAcoustic(new(0, false), new(5, false)))
            throw new Exception("Retain a newly confirmed acoustic tonic which dominates the recent observations.");
        context.Apply(Sequence(0, (2, ChordQuality.Minor, 96)), Original(0));
        if (!context.PreferAcoustic(new(0, false), new(5, false)))
            throw new Exception("A temporary third chord cannot erase a recognized landing.");
        context.PreferAcoustic(null, new(5, false));
        if (context.PreferAcoustic(new(0, false), new(5, false)))
            throw new Exception("A later disagreement cannot inherit the landing of a previous confirmation.");
        Console.WriteLine("Chord-conditioned key evidence | 12 transpositions, eligibility, reset and neighboring tonics passed");
    }
}

