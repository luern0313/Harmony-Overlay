namespace Harmony.Core;

internal enum KeyBaseline { Production, AcousticOnly }

internal sealed class RollingKey
{
    internal const int FirstHint = 4 * 12, FirstConfirmation = 8 * 12;

    private readonly Queue<KeyEvidenceFrame> _frames = new();
    private readonly int _memory;
    private KeyConfirmation _confirmation;
    private KeyConfirmation _acoustic;
    private readonly ChordKeyEvidence _chordContext = new();
    private readonly List<(MusicalKey Key, double Score)> _acousticRanking = new(24);
    private bool _useAcousticKey;
    private int _tick;
    private bool _hasModelEvidence;
    private KeyCadence _cadence;

    public MusicalKey? Candidate => _confirmation.Candidate;
    public MusicalKey? Alternate => _confirmation.Alternate;
    public MusicalKey? Confirmed => _useAcousticKey ? _acoustic.Confirmed : _confirmation.Confirmed;
    public int? Signature => _confirmation.Signature;
    internal Action<KeyEvidenceRanking?>? ObserveRanking { get; set; }
    internal Action<KeyInputEvidence?>? ObserveInput { get; set; }
    internal bool IncludeBassEvidence { get; set; } = true;
    internal KeyBaseline Baseline { get; init; } = KeyBaseline.Production;
    internal IKeyScoreProjection? ScoreProjection { get; init; }
    internal IKeyConfirmationPolicy? ConfirmationPolicy { get; init; }
    internal IKeyStateDecoder? StateDecoder { get; init; }

    internal RollingKey(int memory = 15 * 12)
    {
        if (memory < FirstConfirmation) throw new ArgumentOutOfRangeException(nameof(memory));
        _memory = memory;
    }

    public void Push(double[] chroma, ReadOnlySpan<double> bass, Chord? chord, double[]? chordFunctions = null,
        double[]? independent = null, double[]? alternateChroma = null, bool modelEvidence = false,
        ChordCandidate[]? modelChords = null)
    {
        if (independent is not null && (independent.Length != 24 ||
            Baseline == KeyBaseline.AcousticOnly && (ScoreProjection is not null || ConfirmationPolicy is not null || StateDecoder is not null)))
            throw new ArgumentException("Independent evidence needs 24 scores and a compatible scoring baseline.");
        if (alternateChroma is not null && (ScoreProjection?.AcceptsAlternateChroma != true ||
            alternateChroma.Length != 12 || Array.Exists(alternateChroma, value => !double.IsFinite(value) || value < 0)))
            throw new ArgumentException("Alternate chroma needs one declared finite pitch-class vector.");
        if (chordFunctions is not null && chordFunctions.Length != 24)
            throw new ArgumentException("Expected chord evidence for each of the 24 keys.");

        var from = _cadence.Track(chord);
        var recordedChords = modelChords is { Length: > 0 } ? (ChordCandidate[])modelChords.Clone() : null;
        if (_frames.Count == _memory) _frames.Dequeue();
        var evidence = new KeyEvidenceFrame((double[])chroma.Clone(), bass.ToArray(), chord, from, chordFunctions,
            alternateChroma is null ? null : (double[])alternateChroma.Clone(), recordedChords);
        _frames.Enqueue(evidence);
        _hasModelEvidence |= modelEvidence;
        ObserveInput?.Invoke(new(evidence.Chroma, evidence.Bass, evidence.Chord, independent)
            { ModelEvidence = _hasModelEvidence, ModelChords = recordedChords });
        if (++_tick % 6 != 0 || _frames.Count < FirstHint) return;

        if (KeyEvidenceProfile.Aggregate(_frames) is not { } profile)
        {
            ObserveRanking?.Invoke(null);
            return;
        }

        var assessment = KeyScoring.Score(_frames, profile, IncludeBassEvidence, independent,
            ObserveRanking is not null || ScoreProjection is not null);
        bool warmed = _frames.Count >= FirstConfirmation;
        bool useChords = Baseline == KeyBaseline.Production && _hasModelEvidence &&
            independent is null && _frames.Any(f => f.ModelChords is not null);
        if (useChords)
        {
            _acousticRanking.Clear();
            _acousticRanking.AddRange(assessment.Ranking);
            _acousticRanking.Sort((left, right) => right.Score.CompareTo(left.Score));
            _acoustic.Update(assessment with { Ranking = _acousticRanking }, warmed, null, modelEvidence: _hasModelEvidence);
            assessment = _chordContext.Apply(_frames, assessment);
        }
        if (ScoreProjection is { } projection) assessment = projection.Apply(_frames, profile, assessment, independent);
        assessment.Ranking.Sort((left, right) => right.Score.CompareTo(left.Score));
        if (ObserveRanking is { } observe && assessment.Terms is { } terms)
            observe(new(assessment.Ranking[0].Key, terms));
        _confirmation.Update(assessment, warmed, ConfirmationPolicy, StateDecoder, _hasModelEvidence);
        if (!useChords) { _acoustic = _confirmation; _chordContext.Reset(); }
        // A common pitch collection can corroborate the signature without resolving the
        // relative tonic. Keep the acoustic confirmation in that case or while the new path is blank.
        _useAcousticKey = useChords && _chordContext.PreferAcoustic(_acoustic.Confirmed, _confirmation.Confirmed);
    }

    public void Reset()
    {
        _frames.Clear();
        _hasModelEvidence = false;
        _confirmation = default;
        _acoustic = default;
        _chordContext.Reset();
        _useAcousticKey = false;
        ConfirmationPolicy?.Reset();
        StateDecoder?.Reset();
        _tick = 0;
        _cadence = default;
        ObserveRanking?.Invoke(null);
        ObserveInput?.Invoke(null);
    }
}

internal struct KeyCadence
{
    private int _run;
    private Chord? _priorStable, _trial;

    internal Chord? Track(Chord? chord)
    {
        if (chord != _trial) { _trial = chord; _run = 1; return null; }
        if (++_run != 3 || chord is not { } landing) return null;
        var from = _priorStable is { } prior && prior.Root != landing.Root ? prior : (Chord?)null;
        _priorStable = landing;
        return from;
    }
}
