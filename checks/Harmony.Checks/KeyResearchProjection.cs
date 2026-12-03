using Harmony.Core;

internal enum KeyPitchExperiment
{
    ScaleMembership, SignatureAndTonic, SignatureAndTonicOriginalEligibility, SignatureAndTonicAgreement,
    CompressedFrameChroma, AlternateFrameChroma, ContrastFrameChroma
}

internal sealed class KeyResearchProjection(KeyPitchExperiment experiment) : IKeyScoreProjection
{
    private static readonly double[][] MembershipProfiles = [Membership(minor: false), Membership(minor: true)];

    public bool AcceptsAlternateChroma => experiment is KeyPitchExperiment.AlternateFrameChroma or KeyPitchExperiment.ContrastFrameChroma;

    public KeyAssessment Apply(IReadOnlyCollection<KeyEvidenceFrame> frames, KeyEvidenceProfile profile, KeyAssessment baseline,
        double[]? independent)
    {
        switch (experiment)
        {
            case KeyPitchExperiment.ScaleMembership:
                ReplacePitch(baseline, profile.Chroma, membership: true);
                return baseline;
            case KeyPitchExperiment.SignatureAndTonic:
            case KeyPitchExperiment.SignatureAndTonicOriginalEligibility:
            case KeyPitchExperiment.SignatureAndTonicAgreement:
                return FactorSignature(profile.Chroma, baseline);
        }

        var replacement = experiment switch
        {
            KeyPitchExperiment.CompressedFrameChroma => AggregatePitch(frames, compressed: true),
            KeyPitchExperiment.AlternateFrameChroma => AggregatePitch(frames, alternate: true),
            KeyPitchExperiment.ContrastFrameChroma => ContrastPitch(frames, profile.Chroma),
            _ => throw new ArgumentOutOfRangeException(nameof(experiment))
        };
        if (replacement is null) return baseline;

        double originalMaximum = baseline.Ranking.Aggregate(double.NegativeInfinity,
            (highest, row) => Math.Max(row.Score, highest));
        ReplacePitch(baseline, replacement);
        return baseline with { OriginalEligibility = originalMaximum };
    }

    private static void ReplacePitch(KeyAssessment assessment, double[] chroma, bool membership = false)
    {
        var terms = assessment.Terms!;
        for (int index = 0; index < terms.Length; index++)
        {
            var term = terms[index];
            double pitch = .83 * (membership ? MembershipScore(term.Key, chroma) : KeyScoring.PitchScore(term.Key, chroma));
            double total = pitch + term.Harmony + term.Bass;
            terms[index] = term with { Total = total, Chroma = pitch };
            assessment.Ranking[index] = (term.Key, total);
        }
    }

    private KeyAssessment FactorSignature(double[] profile, KeyAssessment baseline)
    {
        var ranking = baseline.Ranking;
        var terms = baseline.Terms!;
        double? eligibility = experiment == KeyPitchExperiment.SignatureAndTonic ? null : ranking.Max(row => row.Score);
        (MusicalKey Key, double Gap)? agreement = null;
        if (experiment == KeyPitchExperiment.SignatureAndTonicAgreement)
        {
            var original = ranking.MaxBy(row => row.Score);
            agreement = (original.Key, original.Score - ranking.Where(row => row.Key != original.Key).Max(row => row.Score));
        }

        var mass = ranking.GroupBy(row => row.Key.Signature).ToDictionary(group => group.Key, group =>
        {
            double top = group.Max(row => row.Score);
            return top + Math.Log(group.Sum(row => Math.Exp(9 * (row.Score - top)))) / 9;
        });
        for (int index = 0; index < ranking.Count; index++)
        {
            var (key, score) = ranking[index];
            double adjustment = .83 * MembershipScore(key, profile) - mass[key.Signature];
            ranking[index] = (key, score + adjustment);
            terms[index] = terms[index] with { Total = score + adjustment, Chroma = terms[index].Chroma + adjustment };
        }
        return baseline with { OriginalEligibility = eligibility, Agreement = agreement };
    }

    private static double[] AggregatePitch(IReadOnlyCollection<KeyEvidenceFrame> frames, bool compressed = false,
        bool alternate = false)
    {
        var chroma = new double[12];
        int index = 0;
        foreach (var frame in frames)
        {
            double weight = KeyEvidenceProfile.Weight(index++, frames.Count);
            if (compressed) AddCompressedFrame(frame.Chroma, chroma, weight);
            else
            {
                double[] supplied = alternate ? frame.AlternateChroma ?? frame.Chroma : frame.Chroma;
                for (int pitch = 0; pitch < 12; pitch++) chroma[pitch] += weight * supplied[pitch];
            }
        }
        return KeyEvidenceProfile.Normalize(chroma);
    }

    private static void AddCompressedFrame(double[] energy, double[] total, double weight)
    {
        // Preserve each frame's contribution before dampening the few
        // highest components. Zero evidence still contributes exactly zero.
        Span<double> compressed = stackalloc double[12];
        double originalMass = 0, compressedMass = 0;
        for (int i = 0; i < 12; i++)
        {
            originalMass += energy[i];
            compressedMass += compressed[i] = Math.Sqrt(energy[i]);
        }
        if (compressedMass <= 0) return;
        double scale = weight * originalMass / compressedMass;
        for (int i = 0; i < 12; i++) total[i] += scale * compressed[i];
    }

    private static double[]? ContrastPitch(IReadOnlyCollection<KeyEvidenceFrame> frames, double[] profile)
    {
        if (frames.Count < RollingKey.FirstConfirmation) return null;
        var older = new double[12];
        var newer = new double[12];
        int index = 0;
        foreach (var frame in frames.Skip(frames.Count - RollingKey.FirstConfirmation))
        {
            if (frame.AlternateChroma is not { } alternate) return null;
            var block = index++ < RollingKey.FirstHint ? older : newer;
            for (int pitch = 0; pitch < 12; pitch++) block[pitch] += alternate[pitch];
        }
        var oldProfile = KeyEvidenceProfile.Normalize(older);
        var newProfile = KeyEvidenceProfile.Normalize(newer);
        double fraction = (double)RollingKey.FirstHint / frames.Count;
        for (int pitch = 0; pitch < 12; pitch++)
            newProfile[pitch] = profile[pitch] + (newProfile[pitch] - oldProfile[pitch]) * fraction;
        return newProfile;
    }

    private static double[] Membership(bool minor) =>
        KeyEvidenceProfile.Normalize(Enumerable.Range(0, 12).Select(pitch => KeyScoring.InScale(pitch, minor) ? 1d : 0d).ToArray());

    private static double MembershipScore(MusicalKey key, double[] chroma)
    {
        var template = MembershipProfiles[key.Minor ? 1 : 0];
        double score = 0;
        for (int pitch = 0; pitch < 12; pitch++) score += template[pitch] * chroma[(key.Tonic + pitch) % 12];
        return score;
    }

    // The original voicing-independent harmonic function, averaged over
    // observed hypotheses. Truncated probability and N/X carry no vote.
    internal static double[] ExpectedChordFunctions(ChordCandidate[] hypotheses)
    {
        var result = new double[24];
        double mass = 0;
        if (hypotheses.Length == 0) throw new ArgumentException("Expected a nonempty posterior.");
        foreach (var item in hypotheses)
        {
            if (!double.IsFinite(item.Probability) || item.Probability is < 0 or > 1)
                throw new ArgumentException("Invalid posterior probability.");
            mass += item.Probability;
            if (item.Chord is not { } c) continue;
            if (c.Root is < 0 or > 11) throw new ArgumentException("Invalid chord root in posterior.");
            int family = KeyScoring.Mode(c.Quality);
            for (int tonic = 0; tonic < 12; tonic++)
            for (int mode = 0; mode < 2; mode++)
                result[tonic * 2 + mode] += item.Probability * KeyScoring.Function(mode, (c.Root - tonic + 12) % 12, family, c.Quality);
        }
        if (mass > 1.00001) throw new ArgumentException("Posterior probability exceeds one.");
        return result;
    }
}
