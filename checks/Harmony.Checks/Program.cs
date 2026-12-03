using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Threading.Channels;
using Harmony.Capture;
using Harmony.Core;
using NAudio.CoreAudioApi;
using NAudio.Wave;

if (args.FirstOrDefault() == "--verify-key-baselines")
{
    KeyBaselineParityCheck.Run(args[1..]);
    return;
}

if (args.FirstOrDefault() == "--verify-model-chord-replay")
{
    ChordDecoderParityCheck.Run(args[1..]);
    return;
}

if (args.FirstOrDefault() == "--key-chord-oracle")
{
    KeyChordOracleCheck.Run(args[1..]);
    return;
}

if (args.FirstOrDefault() == "--measure-pcm-windows")
{
    PcmWindowAllocations.Run();
    return;
}

if (args.FirstOrDefault() == "--check-split-transport")
{
    if (args.Length != 2) throw new ArgumentException("Provide the local Python interpreter.");
    await SplitTransportCheck.RunAsync(args[1]);
    return;
}

if (args.FirstOrDefault() == "--check-model-startup")
{
    await ChordWorkerPlanCheck.CheckPackagesAsync(args[1..]);
    return;
}

if (args.FirstOrDefault() == "--btc-worker")
{
    await ModelWorkerCheck.RunAsync(args[1..]);
    return;
}
if (args.FirstOrDefault() == "--overlay-replay")
{
    await OverlayReplayCheck.RunAsync(args[1..]);
    return;
}
if (args.FirstOrDefault() == "--overlay-package-replay")
{
    await OverlayReplayCheck.RunAsync(args[1..], package: true);
    return;
}

if (args.FirstOrDefault() == "--windows-process-replay")
{
    if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 20348))
        throw new PlatformNotSupportedException("Process loopback requires Windows build 20348 or later.");
    await WindowsProcessReplayCheck.RunAsync(args[1..]);
    return;
}
if (args.FirstOrDefault() == "--bass-trace")
{
    BassTraceCheck.Run(args[1..]);
    return;
}
if (args.FirstOrDefault() == "--key-features")
{
    KeyFeaturesCheck.Run(args[1..]);
    return;
}
if (args.FirstOrDefault() == "--stability-trace")
{
    ModelStabilityCheck.WriteTrace(args[1..]);
    return;
}

if (args.Contains("--windows-live") || args.Contains("--windows-isolated"))
{
    if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
    await TestLive(args.Contains("--windows-isolated"));
    return;
}

BoundedReplayGain.Check();
SampleRateCheck.Run();
KeyBaselineParityCheck.RunControls();

foreach (int rate in new[] { 44100, 48000 })
foreach (int tonic in new[] { 0, 2, 3 })
{
    var engine = new HarmonyAnalyzer();
    var chords = MajorPhrase(tonic);
    var raw = Render(chords, rate, .85, .19);
    var transitions = new List<(Chord Chord, double Time)>();
    HarmonyFrame? last = null;
    foreach (var (start, chunk) in Chunks(raw, rate))
    {
        var frame = engine.Push(new(chunk, rate, start));
        if (frame is null) continue;
        if (frame.Chord is { } chord && (transitions.Count == 0 || transitions[^1].Chord != chord))
            transitions.Add((chord, (start + chunk.Length) / (double)rate));
        last = frame;
    }
    var expected = chords[..4];
    if (!HasRun(transitions.Select(t => t.Chord), expected))
        throw new Exception($"Expected progression {string.Join(" ", expected.Select(c => c.Label))}, found {string.Join(" ", transitions.Select(c => c.Chord.Label))}.");
    if (last?.Key != new MusicalKey(tonic, false))
        throw new Exception($"Key of {tonic} not confirmed at {rate} Hz; candidate {last?.Candidate}, alternate {last?.Alternate}, confirmed {last?.Key}.");
    var degrees = expected.Select(last.Key.Value.Degree).ToArray();
    if (!degrees.SequenceEqual(new[] { "IV", "V", "iii", "vi" }) ||
        !expected.Select(last.Key.Value.NumberDegree).SequenceEqual(new[] { "4", "5", "3", "6" }))
        throw new Exception("Degrees changed during transposition.");
    var delays = expected.Select((c, i) => transitions.First(t => t.Chord == c).Time - i * .85).ToArray();
    if (delays.Any(d => d < 0 || d > .8)) throw new Exception("Synthetic chord transition outside latency window.");
    engine.RestartChordHistory();
    var afterRestart = engine.Push(new(raw.AsSpan(raw.Length - rate / 8, rate / 8).ToArray(), rate, raw.Length));
    if (afterRestart is null || afterRestart.Key != last.Key || afterRestart.Recent.Length > 1)
        throw new Exception("Rechecking chords must keep the estimated key and discard the previous chord history.");
    var percussion = new float[rate * 4];
    for (int sample = 0; sample < percussion.Length; sample += rate / 8)
        percussion[sample] = .8f;
    long beforeQuiet = engine.KeyResetSequence;
    HarmonyFrame? unpitched = null;
    foreach (var (start, chunk) in Chunks(percussion, rate))
        unpitched = engine.Push(new(chunk, rate, start)) ?? unpitched;
    if (unpitched is not { Chord: null, HasSignal: false, Level: > .0008 } ||
        unpitched.Key != last.Key || engine.KeyResetSequence != beforeQuiet)
        throw new Exception("Unpitched percussion must stop the chord without being counted as silence.");
    HarmonyFrame? silent = null;
    foreach (var (start, chunk) in Chunks(new float[rate * 2], rate))
        silent = engine.Push(new(chunk, rate, start)) ?? silent;
    if (silent is not { Chord: null, HasSignal: false } || silent.Key != last.Key || engine.KeyResetSequence != beforeQuiet)
        throw new Exception("A short pause must hide the chord without resetting the key.");
    foreach (var (start, chunk) in Chunks(new float[rate * 2], rate))
        silent = engine.Push(new(chunk, rate, start)) ?? silent;
    if (silent is not { Chord: null, Key: null, Recent.Length: 0, HasSignal: false } ||
        engine.KeyResetSequence != beforeQuiet + 1)
        throw new Exception("Sustained silence must clear the context exactly once.");
    Console.WriteLine($"{rate} Hz | {last.Key.Value.Label} | {string.Join(" ", expected.Select(c => Music.ChordLabel(c, last.Key)))} | {string.Join(" ", degrees)} | max delay {delays.Max():F2}s");
}

var minor = new MusicalKey(11, true);
if (minor.Signature != new MusicalKey(2, false).Signature || minor.Degree(new(11, ChordQuality.Minor)) != "i" ||
    !new MusicalKey(6, false).DiatonicChords.Contains("E♯dim"))
    throw new Exception("Relative key or enharmonic spelling failed.");
var minorEngine = new HarmonyAnalyzer();
var minorPhrase = Enumerable.Repeat(new[] { new Chord(11, ChordQuality.Minor), new(4, ChordQuality.Minor),
    new(6, ChordQuality.Dominant7), new(11, ChordQuality.Minor), new(7, ChordQuality.Major), new(6, ChordQuality.Dominant7) }, 3)
    .SelectMany(x => x).ToArray();
HarmonyFrame? minorResult = null;
foreach (var (start, chunk) in Chunks(Render(minorPhrase, 48000, .85, .19), 48000))
    minorResult = minorEngine.Push(new(chunk, 48000, start)) ?? minorResult;
if (minorResult?.Key != minor)
    throw new Exception($"Expected B minor; actual {minorResult?.Key}, candidate {minorResult?.Candidate}.");
Console.WriteLine($"Minor cadence | {minorResult.Key.Value.Label} | {Music.KeySignature(minor.Signature)}");

// A third-less fifth must not be reported as a major or minor chord.
var fifth = new Chord(7, ChordQuality.Power);
HarmonyFrame? powerResult = null;
var powerEngine = new HarmonyAnalyzer();
foreach (var (start, chunk) in Chunks(Render([fifth], 44100, 1.3, .19), 44100))
    powerResult = powerEngine.Push(new(chunk, 44100, start)) ?? powerResult;
if (powerResult?.Chord != fifth || powerResult.Key is not null)
    throw new Exception($"A single fifth should give G5 without a key, found {powerResult?.Chord} / {powerResult?.Key}.");

var tuningEngine = new HarmonyAnalyzer();
var tuningPhrase = MajorPhrase(2);
HarmonyFrame? tuningResult = null;
int correctDetuned = 0;
foreach (var (start, chunk) in Chunks(Render(tuningPhrase, 48000, .85, .19, cents: -33), 48000))
{
    if (tuningEngine.Push(new(chunk, 48000, start)) is not { } candidate) continue;
    tuningResult = candidate;
    double now = (start + chunk.Length) / 48000d;
    int index = Math.Min(tuningPhrase.Length - 1, (int)(now / .85));
    if (now % .85 > .48 && candidate.Chord == tuningPhrase[index]) correctDetuned++;
}
if (tuningResult?.Key != new MusicalKey(2, false) || correctDetuned < 55)
    throw new Exception($"Detuned performance not recognized: {tuningResult?.Key}, {correctDetuned} stable frames.");
Console.WriteLine($"Fifth-only chord and −33¢ tuning | {powerResult.Chord.Value.Label}, {tuningResult.Key.Value.Label}");

var noiseEngine = new HarmonyAnalyzer();
var random = new Random(42);
foreach (var (start, chunk) in Chunks(Enumerable.Range(0, 48000 * 3)
    .Select(_ => (float)(random.NextDouble() - .5) * .13f).ToArray(), 48000))
{
    if (noiseEngine.Push(new(chunk, 48000, start))?.Chord is { } invented)
        throw new Exception($"Broadband noise should not produce a chord: {invented}.");
}
Console.WriteLine("Broadband noise | no chords");
ModelStabilityCheck.Run();
OverlayPresentationCheck.Run();
KeyEvidenceCheck.Run();
ChordKeyEvidenceCheck.Run();
KeyJointTrialCheck.Run();
SplitRhythmCheck.Run();
ListeningEpochCheck.Run();
await HarmonyListenerCheck.RunAsync();
ChordCadenceCheck.Run();
ChordFreshnessCheck.Run();
ChordWorkerPlanCheck.Run();

static Chord[] MajorPhrase(int tonic) => Enumerable.Repeat(new[]
{
    new Chord((tonic + 5) % 12, ChordQuality.Major), new Chord((tonic + 7) % 12, ChordQuality.Major),
    new Chord((tonic + 4) % 12, ChordQuality.Minor), new Chord((tonic + 9) % 12, ChordQuality.Minor),
    new Chord((tonic + 7) % 12, ChordQuality.Dominant7), new Chord(tonic, ChordQuality.Major),
    new Chord(tonic, ChordQuality.Major)
}, 3).SelectMany(x => x).ToArray();

static bool HasRun(IEnumerable<Chord> observed, Chord[] expected)
{
    var values = observed.ToArray();
    for (int i = 0; i <= values.Length - expected.Length; i++)
        if (values.AsSpan(i, expected.Length).SequenceEqual(expected)) return true;
    return false;
}

static IEnumerable<(int, float[])> Chunks(float[] raw, int rate)
{
    int block = rate / 40;
    for (int start = 0; start < raw.Length; start += block)
        yield return (start, raw.AsSpan(start, Math.Min(block, raw.Length - start)).ToArray());
}

static float[] Render(Chord[] chords, int rate, double seconds, double volume, double cents = 0)
{
    int length = (int)(rate * seconds);
    var output = new float[length * chords.Length];
    for (int chordIndex = 0; chordIndex < chords.Length; chordIndex++)
    {
        Chord chord = chords[chordIndex];
        var notes = new List<int> { 43 + (chord.Root + 5) % 12, 60 + chord.Root, 67 + chord.Root };
        if (chord.Quality != ChordQuality.Power)
            notes.Insert(2, 60 + chord.Root + (chord.Quality == ChordQuality.Minor ? 3 : 4));
        if (chord.Quality == ChordQuality.Dominant7) notes.Add(70 + chord.Root);
        var steps = notes.Select(n => 2 * Math.PI * (440 * Math.Pow(2, (n - 69 + cents / 100) / 12.0)) / rate).ToArray();
        for (int i = 0; i < length; i++)
        {
            double envelope = Math.Min(1, Math.Min(i, length - 1 - i) / (rate * .018));
            double sum = 0;
            for (int n = 0; n < steps.Length; n++)
            {
                double phase = i * steps[n] + n * .35;
                sum += (Math.Sin(phase) + .19 * Math.Sin(2 * phase) + .09 * Math.Sin(3 * phase)) * (n == 0 ? 1.05 : .9);
            }
            output[chordIndex * length + i] = (float)(sum * volume * envelope / steps.Length);
        }
    }
    return output;
}

[SupportedOSPlatform("windows")]
static async Task TestLive(bool isolated)
{
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(17));
    var packets = Channel.CreateUnbounded<AudioBlock>();
    Task capture = Task.Run(async () =>
    {
        Exception? error = null;
        try
        {
            if (isolated && OperatingSystem.IsWindowsVersionAtLeast(10, 0, 20348))
                await CaptureFixtureProcess(p => packets.Writer.TryWrite(p), timeout.Token);
            else if (isolated)
                throw new PlatformNotSupportedException("Process loopback requires Windows build 20348 or later.");
            else
                await SystemAudio.Create().RunAsync(p => packets.Writer.TryWrite(p), timeout.Token);
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested) { }
        catch (Exception problem) { error = problem; }
        finally { packets.Writer.TryComplete(error); }
    });
    await Task.Delay(550, timeout.Token);
    if (capture.IsCompleted) await packets.Reader.Completion;
    var phrase = MajorPhrase(2);
    var synthesized = Render(phrase[..14], 48000, .72, .13);
    await using var playback = new WasapiPlayerBuilder().WithLatency(60).Build();
    playback.Init(new PlaybackSamples(synthesized).ToWaveProvider());
    playback.Play();

    int count = 0;
    double peak = 0;
    bool matched = false, haveKey = false;
    var engine = new HarmonyAnalyzer();
    var heard = new List<Chord>();
    try
    {
        await foreach (var packet in packets.Reader.ReadAllAsync(timeout.Token))
        {
            count += packet.Samples.Length;
            if (engine.Push(packet) is not { } frame) continue;
            peak = Math.Max(peak, frame.Level);
            if (frame.Chord is { } chord && (heard.Count == 0 || heard[^1] != chord)) heard.Add(chord);
            matched = HasRun(heard, phrase[..4]);
            haveKey |= frame.Key == new MusicalKey(2, false);
            if (matched && haveKey) break;
        }
    }
    catch (OperationCanceledException) when (timeout.IsCancellationRequested) { }
    finally
    {
        playback.Stop();
        await timeout.CancelAsync();
        await capture;
    }
    Console.WriteLine($"WASAPI actual playback → {(isolated ? "test-process" : "default-device")} loopback: {count} samples; peak RMS {peak:F4}; {string.Join(" ", heard.Select(c => c.Label))}; D major confirmed: {haveKey}");
    if (!matched || !haveKey)
        throw new Exception("Loopback did not recover all expected live results. If music from another application is playing, pause it before the check.");
}

[SupportedOSPlatform("windows10.0.20348")]
static async Task CaptureFixtureProcess(Action<AudioBlock> receive, CancellationToken token)
{
    // The default-device check remains available. Isolating the fixture prevents unrelated playback
    // on the user's desktop from being graded against the synthetic score.
    if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 20348)) throw new PlatformNotSupportedException();
    var format = WaveFormat.CreateIeeeFloatWaveFormat(48000, 2);
    await using var recorder = await new WasapiRecorderBuilder()
        .WithProcessLoopback((uint)Environment.ProcessId, ProcessLoopbackMode.IncludeTargetProcessTree)
        .WithFormat(format).BuildAsync();
    bool first = true;
    await foreach (var block in recorder.CaptureAsync(token))
    {
        var floats = MemoryMarshal.Cast<byte, float>(block.Data.Span);
        var mono = new float[floats.Length / 2];
        for (int i = 0; i < mono.Length; i++) mono[i] = (floats[2 * i] + floats[2 * i + 1]) * .5f;
        if (mono.Length == 0) continue;
        receive(new(mono, format.SampleRate, Stopwatch.GetTimestamp(), first));
        first = false;
    }
}

file sealed class PlaybackSamples(float[] samples) : ISampleProvider
{
    private int _offset;
    public WaveFormat WaveFormat { get; } = WaveFormat.CreateIeeeFloatWaveFormat(48000, 2);
    public int Read(Span<float> buffer)
    {
        int frames = Math.Min(buffer.Length / 2, samples.Length - _offset);
        for (int i = 0, offset = 0; i < frames; i++)
        {
            float value = samples[_offset++];
            buffer[offset++] = value;
            buffer[offset++] = value;
        }
        return frames * 2;
    }
}
