using Harmony.Core;

internal sealed class ContextBassProjection : IKeyScoreProjection
{
    public int AdjustedAssessments { get; private set; }
    public double MinimumScale { get; private set; } = 1;

    public KeyAssessment Apply(IReadOnlyCollection<KeyEvidenceFrame> frames, KeyEvidenceProfile profile, KeyAssessment baseline,
        double[]? independent)
    {
        double reliability = Similarity(frames);
        if (reliability == 1) return baseline;
        AdjustedAssessments++;
        MinimumScale = Math.Min(MinimumScale, reliability);
        var terms = baseline.Terms!;
        double eligibility = baseline.OriginalEligibility ?? baseline.Ranking.Max(row => row.Score);
        for (int index = 0; index < terms.Length; index++)
        {
            var term = terms[index];
            double bass = term.Bass * reliability;
            double total = term.Chroma + term.Harmony + bass;
            terms[index] = term with { Total = total, Bass = bass };
            baseline.Ranking[index] = (term.Key, total);
        }
        return baseline with { OriginalEligibility = eligibility };
    }

    internal static double Similarity(IReadOnlyCollection<KeyEvidenceFrame> frames)
    {
        const int band = RollingKey.FirstHint;
        if (frames.Count < band * 2) return 1;
        var previous = new double[12];
        var recent = new double[12];
        int index = 0;
        foreach (var frame in frames.Skip(frames.Count - band * 2))
        {
            var sum = index++ < band ? previous : recent;
            for (int pitch = 0; pitch < sum.Length; pitch++) sum[pitch] += frame.Chroma[pitch];
        }
        var reference = KeyEvidenceProfile.Normalize(previous);
        var sounding = KeyEvidenceProfile.Normalize(recent);
        if (reference.All(value => value == 0) || sounding.All(value => value == 0)) return 1;
        double cosine = 0;
        for (int pitch = 0; pitch < 12; pitch++) cosine += reference[pitch] * sounding[pitch];
        return Math.Clamp(cosine, 0, 1);
    }
}

internal sealed class CausalKeyPath : IKeyStateDecoder
{
    private const double Retention = .75, SwitchCost = .16, InitialContrast = .052;
    private readonly double[] _paths = new double[24];

    public MusicalKey? Update(IReadOnlyList<(MusicalKey Key, double Score)> ranking,
        MusicalKey? candidate, MusicalKey? confirmed, bool warmed)
    {
        if (candidate is null)
        {
            for (int index = 0; index < _paths.Length; index++) _paths[index] *= Retention;
            return confirmed;
        }

        double peak = double.NegativeInfinity;
        MusicalKey lead = ranking[0].Key;
        foreach (var (key, pitchEvidence) in ranking)
        {
            int index = key.Tonic * 2 + (key.Minor ? 1 : 0);
            double value = pitchEvidence + Math.Max(Retention * _paths[index], -SwitchCost);
            _paths[index] = value;
            if (value > peak) { peak = value; lead = key; }
        }
        for (int index = 0; index < _paths.Length; index++) _paths[index] -= peak;
        if (!warmed || candidate != lead ||
            (confirmed is null && ranking[0].Score - ranking[1].Score < InitialContrast))
            return confirmed;
        return lead;
    }

    public void Reset() => Array.Clear(_paths);
}

internal static class KeyJointTrialCheck
{
    internal static void Run()
    {
        double[] before = [1, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0];
        double[] after = [0, 1, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0];
        var old = new KeyEvidenceFrame(before, before, null, null, null, null);
        var next = old with { Chroma = after };
        var steady = Enumerable.Repeat(old, 2 * RollingKey.FirstHint).ToArray();
        var crossing = steady.Take(RollingKey.FirstHint).Concat(Enumerable.Repeat(next, RollingKey.FirstHint)).ToArray();
        if (Math.Abs(ContextBassProjection.Similarity(steady) - 1) > 1e-12 ||
            ContextBassProjection.Similarity(crossing) != 0 ||
            ContextBassProjection.Similarity(crossing[..^1]) != 1)
            throw new Exception("Bass reliability must respond only to received, complete chroma bands.");

        var start = new MusicalKey(0, false);
        var challenge = new MusicalKey(7, false);
        var decoder = new CausalKeyPath();
        var home = Ranking(start, challenge, .25);
        var away = Ranking(challenge, start, .08);
        if (decoder.Update(home, start, null, warmed: false) is not null ||
            decoder.Update(home, start, null, warmed: true) != start ||
            decoder.Update(away, challenge, start, warmed: true) != start ||
            decoder.Update(away, challenge, start, warmed: true) != challenge ||
            decoder.Update(home, null, challenge, warmed: true) != challenge)
            throw new Exception("Key paths must respect warm-up, reject a lone weak challenger and accept sustained evidence.");
        decoder.Reset();
        if (decoder.Update(away, challenge, null, warmed: true) != challenge)
            throw new Exception("Key paths must not carry the previous listening epoch.");

        List<(MusicalKey Key, double Score)> previousBand = [(start, .71), (challenge, .17)];
        List<(MusicalKey Key, double Score)> nextBand = [(start, .17), (challenge, .71)];
        if (SegmentedKeyProjection.Compare(previousBand, previousBand, .5, out _, out _) != 0 ||
            Math.Abs(SegmentedKeyProjection.Compare(previousBand, nextBand, .5, out int left, out int right) - .27) > 1e-12 ||
            left != 0 || right != 1)
            throw new Exception("Segmentation must compare the same evidence under one and two keys.");

        var relative = new MusicalKey(9, true);
        var prior = Assessment(start, relative, .15);
        var tail = Assessment(challenge, new MusicalKey(4, true), .15);
        var bank = new (KeyAssessment Scores, double Gain)[] { (tail, .25) };
        var projected = SegmentedKeyProjection.Mix(prior, bank, 1, signatureOnly: true);
        var repeated = SegmentedKeyProjection.Mix(Assessment(start, relative, .15), [bank[0], bank[0]], 2, signatureOnly: true);
        if (Math.Abs(projected.Ranking[0].Score - projected.Ranking[19].Score - .15) > 1e-12 ||
            !projected.Ranking.Zip(repeated.Ranking).All(pair => Math.Abs(pair.First.Score - pair.Second.Score) < 1e-12))
            throw new Exception("A signature mixture cannot reorder relative modes or count duplicate contexts twice.");
    }

    private static KeyAssessment Assessment(MusicalKey winner, MusicalKey alternative, double margin)
    {
        var ranking = Ranking(winner, alternative, margin).OrderBy(row => row.Key.Tonic * 2 + (row.Key.Minor ? 1 : 0)).ToList();
        var terms = ranking.Select(row => new KeyEvidenceTerms(row.Key, row.Score, row.Score, 0, 0, 0)).ToArray();
        return new(ranking, terms, null);
    }

    private static List<(MusicalKey Key, double Score)> Ranking(MusicalKey winner, MusicalKey alternative, double margin)
    {
        var result = new List<(MusicalKey Key, double Score)> { (winner, .60), (alternative, .60 - margin) };
        for (int tonic = 0; tonic < 12; tonic++)
        for (int mode = 0; mode < 2; mode++)
        {
            var key = new MusicalKey(tonic, mode == 1);
            if (key != winner && key != alternative) result.Add((key, 0));
        }
        return result;
    }
}
