namespace Harmony.Core;

public readonly record struct ChordCandidate(Chord? Chord, double Probability);

// Sequence identifies a completed inference, not a UI update or a DSP frame.
public readonly record struct ChordEvidence(Chord? Chord, long Sequence = 0, ChordCandidate[]? Scores = null)
{
    internal ChordReadout? Display { get; init; }
    internal Chord? DisplayChord => Display is { } view ? view.Chord : Chord;
}

internal readonly record struct ChordReadout(Chord? Chord, bool Decisive);

internal sealed class ModelChordStability(bool protectUncertainRoots = false)
{
    private long _lastSequence = -1;
    private Chord? _held, _pending, _advanced;
    private int _hits;
    private (int Root, int Family)? _pendingShape;
    private int _shapeHits;

    // Only value fields are copied; the shadow never commits a second confirmation.
    internal Chord? Peek(ChordEvidence prediction, Chord? visible) =>
        ((ModelChordStability)MemberwiseClone()).Choose(prediction, visible);

    public Chord? Choose(ChordEvidence prediction, Chord? visible)
    {
        if (prediction.Scores is not { Length: > 0 } scores || prediction.Sequence <= 0)
            return prediction.DisplayChord;
        if (_lastSequence == prediction.Sequence) return _held;
        _lastSequence = prediction.Sequence;
        Chord? incoming = prediction.DisplayChord;
        var lastAdvanced = _advanced;
        _advanced = prediction.Display.HasValue && incoming?.Root != prediction.Chord?.Root ? incoming : null;
        if (_pending == incoming) _hits++;
        else { _pending = incoming; _hits = 1; }
        if (protectUncertainRoots)
        {
            (int Root, int Family)? shape = incoming is { } going ? (going.Root, Family(going.Quality)) : null;
            if (shape == _pendingShape) _shapeHits++;
            else { _pendingShape = shape; _shapeHits = 1; }
        }

        Chord? previous = visible;
        if (previous == incoming || previous is not { } prior)
            return _held = incoming;

        double confidence = scores[0].Probability;
        double runnerUp = scores.Length > 1 ? scores[1].Probability : 0;
        bool decisive = prediction.Display?.Decisive ?? (confidence >= .58 && confidence - runnerUp >= .25);
        if (incoming is not { } next)
            return _held = decisive || _hits >= 2 ? null : previous;
        int family = Family(prior.Quality);
        if (protectUncertainRoots && prior.Root != next.Root && !decisive && _shapeHits < 2 &&
            family != 0 && Family(next.Quality) != 0 &&
            scores.Take(3).Any(c => c.Chord is { } option && option.Root == prior.Root && Family(option.Quality) == family))
            return _held = previous;
        bool weakDecorationChange = prior.Root == next.Root && family != 0 && family == Family(next.Quality) && !decisive;
        // A recent read can advance a basic chord by one reply. When the calibrated
        // read catches up it supplies the extension it would have shown at onset.
        bool calibratedCatchup = prediction.Display is null && lastAdvanced is { } early &&
            early.Root == next.Root && Family(early.Quality) == family;
        return _held = weakDecorationChange && !calibratedCatchup && _hits < 2 ? previous : incoming;
    }

    public void Reset()
    {
        _lastSequence = -1;
        _held = _pending = _advanced = null;
        _hits = 0;
        _pendingShape = null;
        _shapeHits = 0;
    }

    private static int Family(ChordQuality quality) => quality switch
    {
        ChordQuality.Major or ChordQuality.Major6 or ChordQuality.Major7 or ChordQuality.Dominant7 => 1,
        ChordQuality.Minor or ChordQuality.Minor6 or ChordQuality.Minor7 or ChordQuality.MinorMajor7 => 2,
        _ => 0
    };
}
