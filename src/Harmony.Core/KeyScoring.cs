namespace Harmony.Core;

internal sealed record KeyEvidenceRanking(MusicalKey Top, KeyEvidenceTerms[] Terms);
internal readonly record struct KeyEvidenceTerms(MusicalKey Key, double Total, double Chroma,
    double Bass, double Harmony, double Cadence, double Independent = 0);

internal readonly record struct KeyAssessment(List<(MusicalKey Key, double Score)> Ranking, KeyEvidenceTerms[]? Terms,
    double? OriginalEligibility, (MusicalKey Key, double Gap)? Agreement = null);

internal interface IKeyScoreProjection
{
    bool AcceptsAlternateChroma => false;
    KeyAssessment Apply(IReadOnlyCollection<KeyEvidenceFrame> frames, KeyEvidenceProfile profile, KeyAssessment baseline,
        double[]? independent);
}

internal static class KeyScoring
{
    // Krumhansl–Kessler profiles. Harmonic context helps disambiguate the related major/minor modes.
    private static readonly double[][] Profiles =
    [
        KeyEvidenceProfile.Normalize([6.35,2.23,3.48,2.33,4.38,4.09,2.52,5.19,2.39,3.66,2.29,2.88]),
        KeyEvidenceProfile.Normalize([6.33,2.68,3.52,5.38,2.60,3.53,2.54,4.75,3.98,2.69,3.34,3.17])
    ];
    private static readonly int[] MajorDegrees = [0, 2, 4, 5, 7, 9, 11];
    private static readonly int[] MinorDegrees = [0, 2, 3, 5, 7, 8, 10];

    internal static KeyAssessment Score(Queue<KeyEvidenceFrame> frames, KeyEvidenceProfile profile,
        bool includeBass, double[]? independent, bool observeTerms)
    {
        var ranking = new List<(MusicalKey Key, double Score)>(24);
        var terms = observeTerms ? new KeyEvidenceTerms[24] : null;
        for (int tonic = 0; tonic < 12; tonic++)
        for (int mode = 0; mode < 2; mode++)
        {
            var key = new MusicalKey(tonic, mode == 1);
            int keyIndex = tonic * 2 + mode;
            var (function, cadence) = HarmonicSupport(frames, key, keyIndex, terms is not null);
            double chroma = .83 * PitchScore(key, profile.Chroma);
            double harmony = function / profile.WeightTotal;
            double bass = includeBass ? .066 * profile.Bass[tonic] : 0;
            double total = chroma + harmony + bass;
            ranking.Add((key, total));
            if (terms is not null)
                terms[keyIndex] = new(key, total, chroma, bass, harmony, cadence / profile.WeightTotal);
        }
        var baseline = new KeyAssessment(ranking, terms, null);
        return independent is null ? baseline : ApplyCue(baseline, independent);
    }

    // Apply a complete class-ordered cue to the existing assessment and retain its acoustic gate.
    internal static KeyAssessment ApplyCue(KeyAssessment assessment, ReadOnlySpan<double> independent)
    {
        double originalMaximum = double.NegativeInfinity;
        var ranking = assessment.Ranking;
        var terms = assessment.Terms;
        for (int i = 0; i < ranking.Count; i++)
        {
            var (key, score) = ranking[i];
            originalMaximum = Math.Max(score, originalMaximum);
            int classIndex = key.Tonic * 2 + (key.Minor ? 1 : 0);
            double cue = independent[classIndex];
            double adjusted = score + cue;
            ranking[i] = (key, adjusted);
            if (terms is not null)
                terms[classIndex] = terms[classIndex] with { Total = adjusted, Independent = cue };
        }
        return assessment with { OriginalEligibility = originalMaximum };
    }

    internal static double PitchScore(MusicalKey key, double[] chroma)
    {
        var template = Profiles[key.Minor ? 1 : 0];
        double score = 0;
        for (int pitch = 0; pitch < 12; pitch++) score += template[pitch] * chroma[(key.Tonic + pitch) % 12];
        return score;
    }

    private static (double Function, double Cadence) HarmonicSupport(Queue<KeyEvidenceFrame> frames,
        MusicalKey key, int keyIndex, bool observeCadence)
    {
        double function = 0, cadence = 0;
        int index = 0, mode = key.Minor ? 1 : 0;
        foreach (var frame in frames)
        {
            double weight = KeyEvidenceProfile.Weight(index++, frames.Count);
            if (frame.ChordFunctions is { } expected) function += weight * expected[keyIndex];
            if (frame.Chord is not { } chord) continue;
            int degree = (chord.Root - key.Tonic + 12) % 12;
            int family = Mode(chord.Quality);
            if (frame.ChordFunctions is null)
                function += weight * Function(mode, degree, family, chord.Quality);
            if (degree != 0 || frame.From is not { } prior || (prior.Root - key.Tonic + 12) % 12 != 7) continue;
            if (family != mode && chord.Quality is not ChordQuality.Power) continue;
            double resolution = Mode(prior.Quality) == 0
                ? weight * (prior.Quality == ChordQuality.Dominant7 ? 10.0 : 7.6)
                : prior.Quality == ChordQuality.Power ? weight * 5.6 : 0;
            function += resolution;
            if (observeCadence) cadence += resolution;
        }
        return (function, cadence);
    }

    internal static bool InScale(int pitch, bool minor) =>
        Array.IndexOf(minor ? MinorDegrees : MajorDegrees, pitch) >= 0;

    internal static int Mode(ChordQuality quality) => quality switch
    {
        ChordQuality.Major or ChordQuality.Major7 or ChordQuality.Dominant7 or ChordQuality.Major6 => 0,
        ChordQuality.Minor or ChordQuality.Minor7 or ChordQuality.Minor6 or ChordQuality.MinorMajor7 => 1,
        _ => -1
    };

    internal static double Function(int mode, int degree, int chordMode, ChordQuality quality)
    {
        if (degree == 0)
            return chordMode == mode ? .28 : quality == ChordQuality.Power ? .21 : chordMode < 0 ? .04 : -.16;
        if (degree == 7)
            return quality == ChordQuality.Dominant7 ? .15 : chordMode == 0 ? .086 : .023;
        if (degree == 5)
            return chordMode == mode || quality == ChordQuality.Power ? .073 : -.032;
        bool inside = InScale(degree, mode == 1);
        if (mode == 1 && degree == 11 && quality is ChordQuality.Diminished or ChordQuality.Diminished7) return .07;
        if (!inside) return -.12;
        if (chordMode < 0) return .034;
        int expected = (mode, degree) switch
        {
            (0, 2 or 4 or 9) => 1, (0, 11) => -1, (1, 2) => -1, _ => 0
        };
        return chordMode == expected ? .045 : -.041;
    }
}
