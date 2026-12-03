namespace Harmony.Core;

internal interface IKeyConfirmationPolicy
{
    bool Confirm(MusicalKey? candidate, double contrast, bool switching);
    void Reset();
}

internal interface IKeyStateDecoder
{
    MusicalKey? Update(IReadOnlyList<(MusicalKey Key, double Score)> ranking, MusicalKey? candidate, MusicalKey? confirmed, bool warmed);
    void Reset();
}

internal struct KeyConfirmation
{
    private MusicalKey? _winner;
    private int _wins;
    private double _lastGap, _secondGap, _thirdGap;

    public MusicalKey? Candidate { get; private set; }
    public MusicalKey? Alternate { get; private set; }
    public MusicalKey? Confirmed { get; private set; }
    public int? Signature { get; private set; }

    internal void Update(KeyAssessment assessment, bool warmed, IKeyConfirmationPolicy? policy,
        IKeyStateDecoder? decoder = null, bool modelEvidence = false)
    {
        var ranking = assessment.Ranking;
        var best = ranking[0];
        var next = ranking[1];
        double contrast = best.Score - next.Score;
        Candidate = (assessment.OriginalEligibility ?? best.Score) >= .43 ? best.Key : null;
        Alternate = Candidate.HasValue && contrast < .145 ? next.Key : null;
        Signature = Candidate.HasValue ? GroupSignatures(ranking) : null;
        if (decoder is not null)
        {
            Confirmed = decoder.Update(ranking, Candidate, Confirmed, warmed);
            return;
        }
        if (_winner == Candidate) _wins++;
        else { _winner = Candidate; _wins = 1; }
        if (Confirmed is { } old && best.Key != old)
        {
            double oldScore = ranking.First(entry => entry.Key == old).Score;
            if (best.Score - oldScore > .16 && _wins >= 3)
                Confirmed = null;
        }

        if (assessment.Agreement is { } agreement && agreement.Key == best.Key)
            contrast = Math.Max(contrast, agreement.Gap);
        bool switching = Confirmed.HasValue;
        // Model replies can cross an analysis-frame boundary. Assess their lead over
        // the winning streak, while preserving a strong final observation on a key change.
        double lead = contrast;
        if (modelEvidence)
        {
            double mean = switching
                ? (contrast + _lastGap + _secondGap + _thirdGap) / 4
                : (contrast + _lastGap + _secondGap) / 3;
            lead = switching ? Math.Max(contrast, mean) : mean;
        }
        (_thirdGap, _secondGap, _lastGap) = (_secondGap, _lastGap, contrast);
        bool canConfirm = policy?.Confirm(Candidate, contrast, switching) ??
            (_wins >= (switching ? 4 : 3) && lead >= (switching ? .071 : .052));
        if (Candidate.HasValue && warmed && canConfirm) Confirmed = Candidate;
    }

    private static int? GroupSignatures(List<(MusicalKey Key, double Score)> ranking)
    {
        // Different modes may imply the same written accidentals. Combine their support rather than
        // displaying whichever mode happened to be marginally first.
        var weights = new SortedDictionary<int, double>();
        double total = 0;
        foreach (var candidate in ranking)
        {
            double w = Math.Exp(9 * (candidate.Score - ranking[0].Score));
            var signature = candidate.Key.Signature;
            weights[signature] = weights.GetValueOrDefault(signature) + w;
            total += w;
        }
        var best = weights.OrderByDescending(x => x.Value).Take(2).ToArray();
        return best[0].Value / total >= .41 && (best[0].Value - best[1].Value) / total >= .10 ? best[0].Key : null;
    }
}
