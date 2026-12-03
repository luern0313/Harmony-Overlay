namespace Harmony.Core;

public sealed record HarmonyFrame(Chord? Chord, MusicalKey? Key, MusicalKey? Candidate, MusicalKey? Alternate,
    Chord[] Recent, double Level, bool HasSignal, int? EstimatedSignature = null,
    int? BassPitchClass = null, int? BeatsPerMinute = null, RhythmPhase? Rhythm = null)
{
    public int? Signature => Key?.Signature ?? EstimatedSignature;
}

public sealed class HarmonyAnalyzer(bool stabilizeModelChords = true)
{
    internal const int SilenceResetSeconds = 3;
    private const int FramesPerSecond = 12;
    private readonly RollingKey _key = new();
    private readonly ChordTracker _chords = new();
    private readonly ModelChordStability _model = new();
    private readonly ModelChordStability _tonalModel = new();
    private readonly Queue<Chord> _recent = new();
    private Spectrum? _spectrum;
    private int _rate, _write, _filled, _hop;
    private float[] _samples = [];
    private Chord? _active;
    private Chord? _tonalChord;
    internal Chord? TonalChord => _tonalChord;
    private int _bassProposal = -1, _bassFrames;
    private int _quietFrames, _noToneFrames;
    internal long KeyResetSequence { get; private set; }

    internal HarmonyAnalyzer(bool stabilizeModelChords, IKeyScoreProjection projection)
        : this(stabilizeModelChords) => _key = new() { ScoreProjection = projection };

    internal Action<KeyEvidenceRanking?>? ObserveKeyRanking
    {
        get => _key.ObserveRanking;
        set => _key.ObserveRanking = value;
    }

    internal bool IncludeKeyBassEvidence
    {
        get => _key.IncludeBassEvidence;
        set => _key.IncludeBassEvidence = value;
    }

    internal Action<KeyInputEvidence?>? ObserveKeyInput
    {
        get => _key.ObserveInput;
        set => _key.ObserveInput = value;
    }

    internal Chord? PeekModelChord(ChordEvidence evidence) =>
        stabilizeModelChords ? _model.Peek(evidence, _active) : evidence.DisplayChord;

    public HarmonyFrame? Push(AudioBlock block, ChordEvidence? evidence = null)
    {
        block.ValidateSampleRate();
        if (block.Discontinuity || block.SampleRate != _rate)
        {
            Reset();
            _rate = block.SampleRate;
            int size = 1;
            while (size < _rate * .32) size *= 2;
            _samples = new float[size];
            _spectrum = new Spectrum(size, _rate);
        }
        HarmonyFrame? last = null;
        foreach (float sample in block.Samples)
        {
            _samples[_write] = float.IsFinite(sample) ? sample : 0;
            _write = (_write + 1) % _samples.Length;
            _filled = Math.Min(_filled + 1, _samples.Length);
            if (++_hop >= _rate / FramesPerSecond && _filled == _samples.Length)
            {
                _hop = 0;
                last = Analyze(evidence);
            }
        }
        return last;
    }

    public void Reset()
    {
        _rate = _write = _filled = _hop = 0;
        _quietFrames = _noToneFrames = 0;
        RestartChordHistory();
        ResetKey();
    }

    // A user can re-check the harmony of the current song without discarding its tonal context.
    public void RestartChordHistory()
    {
        _active = null;
        _tonalChord = null;
        _chords.Reset();
        _model.Reset();
        _tonalModel.Reset();
        _bassProposal = -1; _bassFrames = 0;
        _spectrum?.ClearSustain();
        _recent.Clear();
    }

    private void ResetKey()
    {
        _key.Reset();
        KeyResetSequence++;
    }

    private HarmonyFrame Analyze(ChordEvidence? evidence)
    {
        var s = _spectrum!;
        double level = s.Analyze(_samples, _write);
        bool signal = level >= .0008 && s.HasTone;
        if (signal)
        {
            _noToneFrames = 0;
            Chord? fallback = _chords.Push(s);
            Chord? guess;
            if (evidence is { } model)
            {
                guess = stabilizeModelChords ? _model.Choose(model, _active) : model.DisplayChord;
                // The key scorer is calibrated on the original read point and its history.
                // The recent display estimate can advance independently on the same inference.
                _tonalChord = stabilizeModelChords
                    ? _tonalModel.Choose(model with { Display = null }, _tonalChord) : model.Chord;
            }
            else
            {
                _model.Reset(); _tonalModel.Reset();
                _tonalChord = guess = fallback;
            }
            if (guess != _active)
            {
                _active = guess;
                if (guess is { } chord)
                {
                    if (_recent.Count == 5) _recent.Dequeue();
                    _recent.Enqueue(chord);
                }
            }
            _key.Push(s.KeyChroma, s.Bass, _tonalChord,
                modelEvidence: evidence is { Sequence: > 0 }, modelChords: evidence?.Scores);
            TrackBass(s.Bass);
        }
        else
        {
            _noToneFrames = Math.Min(_noToneFrames + 1, 4);
            if (_noToneFrames == 4)
            {
                _active = _tonalChord = null; _chords.Reset(); _model.Reset(); _tonalModel.Reset(); s.ClearSustain();
                _bassProposal = -1; _bassFrames = 0;
            }
        }
        // Percussion can have no reliable pitch while playback is still active.
        const int resetFrames = SilenceResetSeconds * FramesPerSecond;
        _quietFrames = level >= .0008 ? 0 : Math.Min(_quietFrames + 1, resetFrames + 1);
        if (_quietFrames == resetFrames) { ResetKey(); _recent.Clear(); }
        return new(_active, _key.Confirmed, _key.Candidate, _key.Alternate, _recent.ToArray(), level, signal,
            _key.Signature, signal && _bassFrames >= 3 && _bassProposal >= 0 ? _bassProposal : null);
    }

    private void TrackBass(ReadOnlySpan<double> bass)
    {
        int winner = -1;
        double best = 0, other = 0;
        for (int i = 0; i < bass.Length; i++)
        {
            if (bass[i] > best) { other = best; best = bass[i]; winner = i; }
            else if (bass[i] > other) other = bass[i];
        }
        if (best < .25 || best - other < .14) winner = -1;
        if (_bassProposal == winner) _bassFrames++;
        else { _bassProposal = winner; _bassFrames = 1; }
    }
}
