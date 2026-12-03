using Harmony.Core;

internal sealed record KeySegmentOption(int TailFrames, int OlderTop, int RecentTop, double Gain);
internal sealed record KeySegmentAudit(int? SelectedTailFrames, KeySegmentOption[] Options, SegmentReadout Readout = SegmentReadout.BestTail);
internal enum SegmentReadout { BestTail, KeyMixture, SignatureMixture }

internal sealed class SegmentedKeyProjection(SegmentReadout readout = SegmentReadout.BestTail) : IKeyScoreProjection
{
    private const int Step = 12;
    private const double BoundaryCost = .071, Temperature = 9;

    internal KeySegmentAudit Last { get; private set; } = new(null, []);

    public KeyAssessment Apply(IReadOnlyCollection<KeyEvidenceFrame> frames, KeyEvidenceProfile profile,
        KeyAssessment baseline, double[]? independent)
    {
        const int minimum = RollingKey.FirstHint;
        if (frames.Count < 2 * minimum)
        {
            Last = new(null, [], readout);
            return baseline;
        }

        var history = frames.ToArray();
        var options = new List<KeySegmentOption>();
        var tails = readout == SegmentReadout.BestTail ? null : new List<(KeyAssessment Scores, double Gain)>();
        double bestGain = BoundaryCost;
        int? selectedFrames = null;
        KeyAssessment result = baseline;
        for (int recentCount = minimum; recentCount <= history.Length - minimum; recentCount += Step)
        {
            int olderCount = history.Length - recentCount;
            var older = Rank(history.AsSpan(0, olderCount));
            var recent = Rank(history.AsSpan(olderCount), observeTerms: true);
            if (older is not { } left || recent is not { } right) continue;
            double gain = Compare(left.Ranking, right.Ranking, (double)recentCount / history.Length,
                out int leftTop, out int rightTop);
            options.Add(new(recentCount, leftTop, rightTop, gain));
            if (gain > BoundaryCost) tails?.Add((right, gain));
            if (gain <= bestGain) continue;
            bestGain = gain;
            selectedFrames = recentCount;
            result = right with { OriginalEligibility = baseline.Ranking.Max(item => item.Score) };
        }
        Last = new(tails is null ? selectedFrames : null, [..options], readout);
        return tails is { Count: > 0 } ? Mix(baseline, tails, options.Count, readout == SegmentReadout.SignatureMixture) : result;
    }

    internal static KeyAssessment Mix(KeyAssessment baseline, IReadOnlyList<(KeyAssessment Scores, double Gain)> tails,
        int options, bool signatureOnly)
    {
        if (tails.Count == 0) return baseline;
        var stock = Probabilities(baseline.Ranking);
        var mixture = (double[])stock.Clone();
        foreach (var (scores, gain) in tails)
        {
            double weight = (Math.Exp(Temperature * (gain - BoundaryCost)) - 1) / options;
            var p = Probabilities(scores.Ranking);
            for (int index = 0; index < p.Length; index++)
                mixture[index] += p[index] * weight;
        }

        if (signatureOnly)
        {
            var stockGroups = SignatureMass(baseline.Ranking, stock);
            var mixedGroups = SignatureMass(baseline.Ranking, mixture);
            for (int index = 0; index < mixture.Length; index++)
            {
                int signature = Group(baseline.Ranking[index].Key);
                mixture[index] = stock[index] * (mixedGroups[signature] / stockGroups[signature]);
            }
        }

        var originalMaximum = baseline.Ranking.Max(item => item.Score);
        var highest = mixture.Max();
        for (int index = 0; index < mixture.Length; index++)
        {
            double score = originalMaximum + Math.Log(mixture[index] / highest) / Temperature;
            baseline.Ranking[index] = (baseline.Ranking[index].Key, score);
            var term = baseline.Terms![index];
            baseline.Terms[index] = term with { Total = score };
        }
        return baseline with { OriginalEligibility = baseline.OriginalEligibility ?? originalMaximum };
    }

    private static double[] Probabilities(List<(MusicalKey Key, double Score)> scores)
    {
        double maximum = scores.Max(item => item.Score);
        var weights = scores.Select(item => Math.Exp(Temperature * (item.Score - maximum))).ToArray();
        double total = weights.Sum();
        for (int index = 0; index < weights.Length; index++) weights[index] /= total;
        return weights;
    }

    private static double[] SignatureMass(List<(MusicalKey Key, double Score)> ranking, double[] weights)
    {
        var groups = new double[12];
        for (int index = 0; index < weights.Length; index++) groups[Group(ranking[index].Key)] += weights[index];
        return groups;
    }

    private static int Group(MusicalKey key) => (key.Tonic + (key.Minor ? 3 : 0)) % 12;

    private static KeyAssessment? Rank(ReadOnlySpan<KeyEvidenceFrame> span, bool observeTerms = false)
    {
        var frames = new Queue<KeyEvidenceFrame>(span.Length);
        Chord? lastStable = null, lastChord = null;
        int dwell = 0;
        foreach (var frame in span)
        {
            Chord? from = null;
            if (frame.Chord != lastChord) { lastChord = frame.Chord; dwell = 1; }
            else if (++dwell == 3 && frame.Chord is { } landing)
            {
                if (lastStable is { } stable && stable.Root != landing.Root) from = stable;
                lastStable = landing;
            }
            frames.Enqueue(frame with { From = from });
        }
        return KeyEvidenceProfile.Aggregate(frames) is { } profile
            ? KeyScoring.Score(frames, profile, includeBass: true, independent: null, observeTerms)
            : null;
    }

    internal static double Compare(IReadOnlyList<(MusicalKey Key, double Score)> older,
        IReadOnlyList<(MusicalKey Key, double Score)> recent, double recentShare, out int olderTop, out int recentTop)
    {
        olderTop = recentTop = 0;
        double peakShared = double.NegativeInfinity;
        double olderShare = 1 - recentShare;
        for (int index = 0; index < older.Count; index++)
        {
            if (older[index].Score > older[olderTop].Score) olderTop = index;
            if (recent[index].Score > recent[recentTop].Score) recentTop = index;
            double shared = olderShare * older[index].Score + recentShare * recent[index].Score;
            peakShared = Math.Max(peakShared, shared);
        }
        double split = olderShare * older[olderTop].Score + recentShare * recent[recentTop].Score;
        return split - peakShared;
    }
}
