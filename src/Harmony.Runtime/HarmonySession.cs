using System.Diagnostics;
using Harmony.Core;

namespace Harmony.Runtime;

// Single ownership of the emitted harmony view for both desktop and real-time replay.
internal sealed class HarmonySession(IChordSampleWorker? chords,
    bool stabilizeModelChords = true, IChordSampleWorker? independentRhythm = null, HarmonyAnalyzer? analyzer = null,
    Action<ChordTiming>? observeChordTiming = null, bool fastChordCadence = false,
    Action<ChordEvidence?>? observeModelEvidence = null, Func<long>? timestamp = null)
{
    private readonly Func<long> _timestamp = timestamp ?? Stopwatch.GetTimestamp;
    private readonly HarmonyAnalyzer _analyzer = analyzer ?? new(stabilizeModelChords);
    private readonly ModelAudioWindow? _chordWindow = chords is null ? null : new(chords, observeChordTiming, fastChordCadence, timestamp);
    private readonly ModelAudioWindow? _rhythmWindow = independentRhythm is null ? null : new(independentRhythm, timestamp: timestamp);

    public bool UsedChordModel { get; private set; }
    internal Chord? TonalChord => _analyzer.TonalChord;
    internal long? MatchingChordTimingSequence { get; private set; }

    public void RestartChords()
    {
        _analyzer.RestartChordHistory();
        _chordWindow?.ForgetChord();
    }

    public HarmonyFrame? Push(AudioBlock input)
    {
        input.ValidateSampleRate();
        var chord = _chordWindow?.Push(input);
        observeModelEvidence?.Invoke(chord);
        _rhythmWindow?.Push(input);
        var frame = _analyzer.Push(input, chord);
        if (frame is null) return null;
        UsedChordModel = frame.HasSignal && chord.HasValue;
        if (observeChordTiming is not null)
            MatchingChordTimingSequence = UsedChordModel && chord is { } evidence && evidence.DisplayChord == frame.Chord
                ? evidence.Sequence : null;
        var rhythm = (_rhythmWindow ?? _chordWindow)?.RhythmAt(_timestamp());
        return frame with { BeatsPerMinute = rhythm?.Reading?.Bpm, Rhythm = rhythm?.Phase };
    }
}
