using Harmony.Core;

// Observation only: a provisional chord never advances the analyzer or becomes a desktop frame.
internal sealed class ChordPublicationProbe(HarmonyAnalyzer analyzer)
{
    private HarmonyFrame? _previous;
    private bool _wasModeled;
    private double _previousAt;
    private long _sequence;
    private Pending? _pending;
    private readonly List<Trial> _attempts = [];
    private readonly Dictionary<string, int> _counts = new();

    public void Push(AudioBlock block, double at, ChordEvidence? evidence, HarmonyFrame? frame, bool modeled)
    {
        if (block.Discontinuity)
        {
            Resolve("discontinuity", at, null, false);
            _previous = null;
            _sequence = 0;
        }
        if (frame is not null)
        {
            if (_pending is { } waiting)
                Resolve("next-frame", at, frame, modeled && evidence?.Sequence == waiting.Sequence);
            _previous = frame;
            _previousAt = at;
            _wasModeled = modeled;
        }
        if (evidence is not { Sequence: > 0 } proposal || proposal.Sequence <= _sequence) return;
        _sequence = proposal.Sequence;
        if (frame is not null) { Add("sameBlockAsFrame"); return; }
        if (_pending is not null) Resolve("superseded", at, null, false);
        if (proposal.Chord is null) { Add("blank"); return; }
        if (_previous is not { HasSignal: true, Chord: not null } recent || !_wasModeled || at - _previousAt > .12)
        { Add("noFreshModeledFrame"); return; }
        if (recent.Key != recent.Candidate || recent.Alternate.HasValue)
        { Add("uncertainKey"); return; }
        if (!HasPcm(block.Samples)) { Add("quietPcm"); return; }
        if (analyzer.PeekModelChord(proposal) is not { } projected || projected == recent.Chord)
        { Add("sameConfirmedChord"); return; }
        _pending = new(proposal.Sequence, at, _previousAt, projected, recent.Key, recent.Signature);
        Add("proposed");
    }

    private static bool HasPcm(ReadOnlySpan<float> samples)
    {
        if (samples.IsEmpty) return false;
        double power = 0;
        foreach (double sample in samples)
        {
            if (!double.IsFinite(sample)) return false;
            power += sample * sample;
        }
        // Same numeric RMS floor as Spectrum, checked on this PCM packet only.
        return power >= samples.Length * .0008 * .0008;
    }

    private void Add(string reason) => _counts[reason] = _counts.GetValueOrDefault(reason) + 1;

    private void Resolve(string outcome, double? at, HarmonyFrame? result, bool sameEvidence)
    {
        if (_pending is not { } p) return;
        _attempts.Add(new(p.Sequence, p.At, p.PreviousAt, p.Choice.Label, p.Choice.Root, p.Key?.Tonic, p.Key?.Minor,
            p.Signature, outcome, at, sameEvidence, result?.Chord?.Label,
            result is not null && result.Key == p.Key && result.Signature == p.Signature));
        _pending = null;
    }

    public Report Finish()
    {
        Resolve("window-ended", null, null, false);
        return new(_counts, _attempts);
    }

    private sealed record Pending(long Sequence, double At, double PreviousAt, Chord Choice, MusicalKey? Key, int? Signature);
    internal sealed record Trial(long Sequence, double Time, double PreviousTime, string Label, int Root, int? KeyTonic,
        bool? KeyMinor, int? Signature, string Outcome, double? Until, bool SameEvidence, string? NormalLabel, bool SameKey);
    internal sealed record Report(Dictionary<string, int> Counts, List<Trial> Attempts);
}
