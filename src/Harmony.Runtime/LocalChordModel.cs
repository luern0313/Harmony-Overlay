using System.Diagnostics;
using System.Text.Json;
using Harmony.Core;

namespace Harmony.Runtime;

internal interface IChordSampleWorker
{
    bool IsReady { get; }
    int InitialHistorySeconds => LocalChordModel.HistorySeconds;
    ChordRequest? TryStart(PcmWindow samples, int rate, int epoch, long sampleCursor);
}

internal sealed record ChordRequest(Task<ModelReading?> Complete, Task<ModelReading?>? EarlyChord = null, long SubmittedAt = 0);
internal sealed record ChordRank(string Label, double Score);
internal sealed record ChordDisplayRank(string Label, bool Decisive);
internal readonly record struct ChordTiming(long? Sequence, long AudioEnd, long Submitted, long Ready, long Consumed,
    ChordRank[]? Candidates, bool PreparedCqt = false, int PitchViewCount = 0, int TorchThreads = 0,
    ChordDisplayRank? Display = null)
{
    public static ChordTiming? From(long? sequence, long audioEnd, long submitted, long ready, long consumed,
        ChordRank[]? candidates = null, bool preparedCqt = false, int pitchViewCount = 0, int torchThreads = 0,
        ChordDisplayRank? display = null) =>
        audioEnd > 0 && submitted >= audioEnd && ready >= submitted && consumed >= ready
            ? new(sequence, audioEnd, submitted, ready, consumed, candidates, preparedCqt, pitchViewCount,
                  torchThreads, display) : null;
}

// The local worker is optional: published binaries also work without Python or model weights.
internal sealed class LocalChordModel : IChordSampleWorker, IDisposable
{
    private const string Protocol = "harmony-btc-v2";
    private const string SplitProtocol = "harmony-btc-split-v1";
    internal const int HistorySeconds = 6;
    private static readonly Dictionary<string, ChordQuality> Qualities = new(StringComparer.Ordinal)
    {
        ["maj"] = ChordQuality.Major, ["min"] = ChordQuality.Minor,
        ["dim"] = ChordQuality.Diminished, ["aug"] = ChordQuality.Augmented,
        ["maj6"] = ChordQuality.Major6, ["min6"] = ChordQuality.Minor6,
        ["7"] = ChordQuality.Dominant7, ["maj7"] = ChordQuality.Major7, ["min7"] = ChordQuality.Minor7,
        ["minmaj7"] = ChordQuality.MinorMajor7, ["dim7"] = ChordQuality.Diminished7,
        ["hdim7"] = ChordQuality.HalfDiminished7, ["sus2"] = ChordQuality.Sus2, ["sus4"] = ChordQuality.Sus4
    };
    private readonly LocalPcmWorker<ModelReading> _worker;
    private readonly bool _splitBeat;
    private readonly bool _traceTiming;

    private LocalChordModel(ChordWorkerPlan plan, bool traceTiming, Action<string>? diagnostic)
    {
        _splitBeat = plan.SplitReplies;
        _traceTiming = traceTiming;
        InitialHistorySeconds = plan.InitialHistorySeconds;
        _worker = new(plan.PythonExecutable, plan.Script, _splitBeat ? SplitProtocol : Protocol, TimeSpan.FromSeconds(2),
            line => DecodeReply(line, traceTiming, plan.RhythmDecoder), plan.Arguments, plan.Environment,
            _splitBeat ? line => DecodeRhythmTail(line, plan.RhythmDecoder) : null, diagnostic);
    }

    public static LocalChordModel? TryCreate()
    {
        string root = AppContext.BaseDirectory;
        string? userData = OperatingSystem.IsMacOS()
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Library", "Application Support", "HarmonyOverlay")
            : null;
        return TryCreate(FindConfiguration(root, userData), FindWorkerScript(root), diagnostic: ModelWorkerLog.Write);
    }

    internal static LocalChordModel? TryCreateFromDirectory(string root, bool traceTiming = false, Action<string>? diagnostic = null) =>
        TryCreate(FindConfiguration(root), FindWorkerScript(root),
            traceTiming: traceTiming, diagnostic: diagnostic);

    internal static string FindConfiguration(string root, string? userData = null)
    {
        const string filename = "harmony-model.json";
        if (userData is not null)
        {
            string userConfig = Path.Combine(userData, filename);
            if (File.Exists(userConfig)) return userConfig;
        }
        return Path.Combine(root, filename);
    }

    private static string FindWorkerScript(string root)
    {
        if (OperatingSystem.IsMacOS())
        {
            string resourceScript = Path.GetFullPath(Path.Combine(root, "..", "Resources", "models", "chord_worker.py"));
            if (File.Exists(resourceScript)) return resourceScript;
        }
        return Path.Combine(root, "models", "chord_worker.py");
    }

    internal static LocalChordModel? TryCreate(string config, string script, bool beatEnabled = true, bool btcEnabled = true,
        bool splitBeat = false, bool traceTiming = false, Action<string>? diagnostic = null)
    {
        try
        {
            var plan = ChordWorkerPlan.Load(config, script, beatEnabled, btcEnabled, splitBeat);
            return plan is null ? null : new(plan, traceTiming, diagnostic);
        }
        catch (Exception error) when (error is JsonException or IOException or ArgumentException or UnauthorizedAccessException)
        {
            string message = $"Chord model disabled: {error.Message}";
            Trace.WriteLine(message);
            diagnostic?.Invoke(message);
            return null;
        }
    }

    internal void ThrowIfConfigurationRejected()
    {
        if (_worker.ConfigurationError is { } error)
            throw new InvalidOperationException($"Chord worker configuration rejected: {error}");
    }

    public bool IsReady => _worker.IsReady;
    public int InitialHistorySeconds { get; }
    internal bool UsesSplitReplies => _splitBeat;

    public ChordRequest? TryStart(PcmWindow samples, int rate, int epoch, long sampleCursor)
    {
        TaskCompletionSource<ModelReading?>? early = _splitBeat ? new(TaskCreationOptions.RunContinuationsAsynchronously) : null;
        long submitted = _traceTiming ? Stopwatch.GetTimestamp() : 0;
        var complete = _worker.TryStart(samples, rate, epoch, sampleCursor, early);
        return complete is null ? null : new(complete, early?.Task, submitted);
    }

    internal static ModelReading DecodeTimedReply(string line) => DecodeReply(line, true);

    internal static ModelReading DecodeRhythmTail(string line) => DecodeRhythmTail(line, null);

    private static ModelReading DecodeRhythmTail(string line, string? expectedRhythmDecoder)
    {
        var part = JsonSerializer.Deserialize<WorkerRhythmTail>(line);
        if (part?.Kind != "rhythm") throw new IOException("Expected the rhythm response for the active audio window.");
        if (expectedRhythmDecoder is not null && part.RhythmDecoder != expectedRhythmDecoder)
            throw new IOException("Rhythm response does not match the configured decoder.");
        return new(null, part.Rhythm is { Bpm: >= 45 and <= 240 } reading ? reading : null, ResetRhythm: part.ResetRhythm);
    }

    internal static ModelReading DecodeReply(string line) => DecodeReply(line, false);

    private static ModelReading DecodeReply(string line, bool observe, string? expectedRhythmDecoder = null)
    {
        var response = JsonSerializer.Deserialize<WorkerResponse>(line);
        if (response?.Candidates is not { Length: > 0 } labels)
            throw new IOException("Chord worker returned no candidates.");
        if (expectedRhythmDecoder is not null && response.RhythmDecoder != expectedRhythmDecoder)
            throw new IOException("Worker is not running the configured rhythm decoder.");
        ChordEvidence? chord = Parse(labels[0].Label);
        if (chord is { } predicted)
        {
            // Keep runner-up scores (including unknown) for the confidence margin.
            var scores = labels.Select(c => new ChordCandidate(Parse(c.Label)?.Chord,
                double.IsFinite(c.Score) ? Math.Clamp(c.Score, 0, 1) : 0)).ToArray();
            ChordReadout? display = null;
            if (response.Display is { } alternate)
            {
                if (Parse(alternate.Label) is not { } parsed)
                    throw new IOException("Unsupported optional display reading.");
                display = new(parsed.Chord, alternate.Decisive);
            }
            chord = predicted with { Scores = scores, Display = display };
        }
        var rhythm = response.Rhythm is { Bpm: >= 45 and <= 240 } r ? r : null;
        return new(chord, rhythm, observe ? Stopwatch.GetTimestamp() : 0, observe ? labels : null,
            observe && response.PreparedCqt, observe ? response.PitchViewCount : 0, observe ? response.TorchThreads : 0,
            response.ResetRhythm, observe ? response.Display : null);
    }

    internal static ChordEvidence? Parse(string? label)
    {
        if (label == "N") return new ChordEvidence(null);
        if (string.IsNullOrWhiteSpace(label)) return null;
        int root = label[0] switch { 'C' => 0, 'D' => 2, 'E' => 4, 'F' => 5, 'G' => 7, 'A' => 9, 'B' => 11, _ => -1 };
        if (root < 0) return null; // BTC's X is unknown, not no-chord.
        int i = 1;
        if (i < label.Length && label[i] is '#' or 'b') root = (root + (label[i++] == '#' ? 1 : 11)) % 12;
        string quality = i == label.Length ? "maj" : label[i] == ':' ? label[(i + 1)..] : "";
        return Qualities.TryGetValue(quality, out ChordQuality kind) ? new ChordEvidence(new(root, kind)) : null;
    }

    public void Dispose() => _worker.Dispose();

    private sealed record WorkerResponse(ChordRank[] Candidates, RhythmReading? Rhythm,
        bool PreparedCqt = false, int PitchViewCount = 0, int TorchThreads = 0,
        string? RhythmDecoder = null, bool ResetRhythm = false, ChordDisplayRank? Display = null);
    private sealed record WorkerRhythmTail(string Kind, RhythmReading? Rhythm, string? RhythmDecoder = null, bool ResetRhythm = false);
}

internal sealed record RhythmReading(int Bpm, double SecondsSinceBeat, double? SecondsSinceDownbeat,
    double? PeriodSeconds = null, int? BeatsPerBar = null);
internal sealed record ModelReading(ChordEvidence? Chord, RhythmReading? Rhythm,
    long AvailableAt = 0, ChordRank[]? RawCandidates = null, bool PreparedCqt = false, int PitchViewCount = 0, int TorchThreads = 0,
    bool ResetRhythm = false, ChordDisplayRank? Display = null);

// One audio cursor per listening session. Old worker answers are ignored after an input discontinuity.
internal sealed class ModelAudioWindow(IChordSampleWorker worker, Action<ChordTiming>? observeTiming = null,
    bool fastCadence = false, Func<long>? timestamp = null)
{
    private const double ChordAudioAgeSeconds = .8;
    private const double RhythmHoldSeconds = 2.5;
    private readonly Func<long> _timestamp = timestamp ?? Stopwatch.GetTimestamp;
    private float[] _ring = [];
    private static int _epochPool;
    private int _rate, _write, _filled, _since, _epoch, _requestEpoch;
    private long _sampleCursor, _sequence, _chordVersion, _requestChordVersion;
    private ChordRequest? _pending;
    private bool _earlyConsumed, _requestHasChord;
    private ChordEvidence? _latest;
    private RhythmReading? _rhythm;
    private RhythmPhase? _phase;
    private long _chordAudioEnd, _rhythmAudioEnd;
    private long _requestAudioEnd;

    public (RhythmReading? Reading, RhythmPhase? Phase) RhythmAt(long now)
    {
        if (_rhythmAudioEnd == 0 || Stopwatch.GetElapsedTime(_rhythmAudioEnd, now).TotalSeconds > RhythmHoldSeconds)
            return (null, null);
        return (_rhythm, _phase?.At(now) is not null ? _phase : null);
    }

    private static bool IsChordFresh(long audioEnd, long now) =>
        audioEnd > 0 && Stopwatch.GetElapsedTime(audioEnd, now).TotalSeconds is >= -.10 and <= ChordAudioAgeSeconds;

    public void ForgetChord()
    {
        _chordVersion++;
        ClearChord();
    }

    private void ClearChord()
    {
        _latest = null;
        _chordAudioEnd = 0;
    }

    private void ClearRhythm()
    {
        _rhythm = null;
        _phase = null;
        _rhythmAudioEnd = 0;
    }

    private void AcceptChord(ModelReading? reading, ChordRequest request)
    {
        if (_chordVersion != _requestChordVersion) return;
        long consumed = _timestamp();
        bool fresh = IsChordFresh(_requestAudioEnd, consumed);
        if (fresh)
        {
            if (reading?.Chord is { } result)
            {
                _latest = result with { Sequence = ++_sequence };
                _chordAudioEnd = _requestAudioEnd;
            }
            else ClearChord();
        }
        if (observeTiming is not null && ChordTiming.From(fresh ? _latest?.Sequence : null, _requestAudioEnd,
            request.SubmittedAt, reading?.AvailableAt ?? 0, consumed, reading?.RawCandidates,
            reading?.PreparedCqt ?? false, reading?.PitchViewCount ?? 0, reading?.TorchThreads ?? 0,
            reading?.Display) is { } timing)
            observeTiming(timing);
    }

    public ChordEvidence? Push(AudioBlock block)
    {
        if (block.Discontinuity || block.SampleRate != _rate)
        {
            if (_rate != block.SampleRate)
            {
                _rate = block.SampleRate;
                _ring = new float[_rate * LocalChordModel.HistorySeconds];
            }
            _write = _filled = _since = 0;
            _epoch = Interlocked.Increment(ref _epochPool);
            _sampleCursor = 0;
            ClearChord();
            ClearRhythm();
        }
        if (_rate <= 0) return null;
        foreach (float sample in block.Samples)
        {
            _ring[_write] = float.IsFinite(sample) ? sample : 0;
            if (++_write == _ring.Length) _write = 0;
        }
        _filled = Math.Min(_ring.Length, _filled + block.Samples.Length);
        _sampleCursor += block.Samples.Length;
        _since = Math.Min(_rate, _since + block.Samples.Length);
        if (_pending is { } request)
        {
            // Read final status first. A finishing task may then be consumed on
            // the next PCM block, but it cannot cause a just-arriving early chord to be lost.
            bool complete = request.Complete.IsCompleted;
            if (!_earlyConsumed && request.EarlyChord is { IsCompletedSuccessfully: true } early)
            {
                _earlyConsumed = true;
                if (_requestHasChord && _requestEpoch == _epoch) AcceptChord(early.Result, request);
            }
            if (complete)
            {
                if (_requestEpoch == _epoch && request.Complete.IsCompletedSuccessfully)
                {
                    var reading = request.Complete.Result;
                    if (_requestHasChord && request.EarlyChord is null) AcceptChord(reading, request);
                    if (reading?.ResetRhythm == true) ClearRhythm();
                    // A missing rhythm reply can be a confidence miss. Keep the last
                    // accepted audio anchor; a miss must never extend its lifetime.
                    if (reading?.Rhythm is { } rhythm && PhaseFrom(rhythm, _requestAudioEnd, _phase) is { } phase)
                    {
                        _rhythm = rhythm;
                        _phase = phase;
                        _rhythmAudioEnd = _requestAudioEnd;
                    }
                }
                _pending = null;
            }
        }
        int hop = _rate / (fastCadence ? 8 : 4);
        if (_pending is null && _filled >= _rate * worker.InitialHistorySeconds && _since >= hop && worker.IsReady)
        {
            var window = PcmWindow.FromRing(_ring, _write, _filled);
            _pending = worker.TryStart(window, _rate, _epoch, _sampleCursor);
            if (_pending is not null)
            {
                _earlyConsumed = false;
                _requestHasChord = window.Length == _ring.Length;
                _since %= hop;
                _requestEpoch = _epoch;
                _requestChordVersion = _chordVersion;
                _requestAudioEnd = block.AudioEndTicks is long audioEnd && audioEnd > 0
                    ? audioEnd : block.ClockTicks > 0 ? block.ClockTicks : _timestamp();
            }
        }
        if (_latest.HasValue && !IsChordFresh(_chordAudioEnd, _timestamp())) ClearChord();
        return _latest;
    }

    internal static RhythmPhase? PhaseFrom(RhythmReading? reading, long audioEnd, RhythmPhase? prior)
    {
        if (reading is not { Bpm: >= 45 and <= 240, SecondsSinceBeat: >= 0 and <= 1.8 } r || audioEnd <= 0)
            return null;
        long beat = audioEnd - (long)(r.SecondsSinceBeat * Stopwatch.Frequency);
        if (prior is { } existing && Math.Abs(Stopwatch.GetElapsedTime(existing.BeatTime, beat).TotalSeconds) < .045)
            beat = existing.BeatTime;
        long? down = r.SecondsSinceDownbeat is >= 0 and <= 20
            ? audioEnd - (long)(r.SecondsSinceDownbeat.Value * Stopwatch.Frequency) : null;
        double period = r.PeriodSeconds is >= .24 and <= 1.35 ? r.PeriodSeconds.Value : 60d / r.Bpm;
        return new(period, beat, down, r.BeatsPerBar);
    }
}
