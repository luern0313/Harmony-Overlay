using System.Diagnostics;
using System.Text.Json;
using Harmony.Core;
using NAudio.Wave;

if (args.Length is < 1 or > 2)
{
    Console.Error.WriteLine("Usage: Harmony.Benchmark manifest.json [result.json]");
    return 64;
}

var manifest = Path.GetFullPath(args[0]);
var options = new JsonSerializerOptions { PropertyNameCaseInsensitive = true, WriteIndented = true };
var entries = JsonSerializer.Deserialize<Clip[]>(File.ReadAllText(manifest), options) ?? throw new InvalidDataException("Empty manifest.");
if (entries.Length == 0) throw new InvalidDataException("No clips.");
var results = new Result[entries.Length];
Parallel.For(0, entries.Length, new ParallelOptions { MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount / 2, 1, 6) },
    i => results[i] = Measure(entries[i], Path.GetDirectoryName(manifest)!));

if (args.Length == 2) File.WriteAllText(args[1], JsonSerializer.Serialize(results, options));
foreach (var row in results)
{
    Console.WriteLine($"{row.Id,-22} {row.Group,-12} root {Rate(row.Root, row.ChordFrames),6}  maj/min {Rate(row.MajMin, row.MajMinFrames),6} " +
        $" exact {Rate(row.Exact, row.ExactFrames),6}  key {Rate(row.Keys, row.KeyFrames),6} sig {Rate(row.Signatures, row.KeyFrames),6} " +
        $" ({row.LastKey ?? "—"} / {row.ExpectedKey ?? "—"})");
}
foreach (var group in results.GroupBy(x => x.Group))
{
    var rows = group.ToArray();
    Console.WriteLine($"{group.Key,-22} {rows.Length,2} recordings | root {Rate(rows.Sum(r => r.Root), rows.Sum(r => r.ChordFrames))}" +
        $" | maj/min {Rate(rows.Sum(r => r.MajMin), rows.Sum(r => r.MajMinFrames))}" +
        $" | exact {Rate(rows.Sum(r => r.Exact), rows.Sum(r => r.ExactFrames))}" +
        $" | local key {Rate(rows.Sum(r => r.Keys), rows.Sum(r => r.KeyFrames))}" +
        $" | key coverage {Rate(rows.Sum(r => r.KeyCoverage), rows.Sum(r => r.KeyFrames))}" +
        $" | signature {Rate(rows.Sum(r => r.Signatures), rows.Sum(r => r.KeyFrames))}" +
        $" | final key {rows.Count(r => r.LastKey is not null && r.LastKey == r.ExpectedKey)}/{rows.Count(r => r.ExpectedKey is not null)}");
}
return 0;

static string Rate(int hits, int total) => total == 0 ? "—" : $"{(100d * hits / total):F1}%";

static Result Measure(Clip clip, string baseDir)
{
    using var reader = new WaveFileReader(Path.Combine(baseDir, clip.Wav));
    var samples = reader.ToSampleProvider();
    int rate = samples.WaveFormat.SampleRate, channels = samples.WaveFormat.Channels;
    int chunkSize = rate / 120;
    float[] buffer = new float[chunkSize * channels];
    var analyzer = new HarmonyAnalyzer();
    long sampleCount = 0;
    int chIndex = 0, keyIndex = 0, chFrames = 0, root = 0, simple = 0, simpleFrames = 0, exact = 0, exactFrames = 0;
    int keyFrames = 0, keys = 0, coverage = 0, signatures = 0, missingChords = 0;
    MusicalKey? lastKey = null, lastCandidate = null;
    var mistakes = new Dictionary<string, int>();
    var traces = new List<Trace>();
    var keysSeen = new List<Trace>();
    string? observedBefore = null, keyBefore = null;
    double firstCorrectKey = -1;
    var watch = Stopwatch.StartNew();
    while (samples.Read(buffer) is int read && read >= channels)
    {
        int length = read / channels;
        var mono = new float[length];
        for (int i = 0, offset = 0; i < length; i++, offset += channels)
            mono[i] = channels < 2 ? buffer[offset] : (buffer[offset] + buffer[offset + 1]) * .5f;
        sampleCount += length;
        double seconds = (double)sampleCount / rate;
        if (analyzer.Push(new(mono, rate, 0)) is not { } frame) continue;
        lastKey = frame.Key;
        lastCandidate = frame.Candidate;
        string seen = frame.Chord?.Label ?? "N";
        if (seen != observedBefore)
        {
            traces.Add(new(seconds, seen));
            observedBefore = seen;
        }
        string nowKey = frame.Key?.Label ?? "N";
        if (nowKey != keyBefore)
        {
            keysSeen.Add(new(seconds, nowKey));
            keyBefore = nowKey;
        }
        // Prediction is scored at output time. We do not shift by the FFT window or offer future audio.
        while (chIndex < clip.Chords.Length && clip.Chords[chIndex].End <= seconds) chIndex++;
        if (chIndex < clip.Chords.Length && clip.Chords[chIndex] is { Root: >= 0 } label && label.Start <= seconds)
        {
            chFrames++;
            if (frame.Chord is null) missingChords++;
            if (frame.Chord is { } chord && chord.Root == label.Root) root++;
            else
            {
                string mismatch = $"{label.Label} → {seen}";
                mistakes[mismatch] = mistakes.GetValueOrDefault(mismatch) + 1;
            }
            if (label.Family >= 0)
            {
                simpleFrames++;
                if (frame.Chord is { } got && got.Root == label.Root && Family(got.Quality) == label.Family) simple++;
            }
            if (label.Quality >= 0)
            {
                exactFrames++;
                if (frame.Chord is { } got && got.Root == label.Root && (int)got.Quality == label.Quality) exact++;
            }
        }
        while (keyIndex < clip.Keys.Length && clip.Keys[keyIndex].End <= seconds) keyIndex++;
        if (keyIndex < clip.Keys.Length && clip.Keys[keyIndex] is { Root: >= 0 } known && known.Start <= seconds)
        {
            var expected = new MusicalKey(known.Root, known.Minor);
            if (frame.Key == expected && firstCorrectKey < 0) firstCorrectKey = seconds;
            if (seconds >= 8)
            {
                keyFrames++;
                if (frame.Key.HasValue) coverage++;
                if (frame.Key == expected) keys++;
                if (frame.Signature == expected.Signature) signatures++;
            }
        }
    }
    var finalRef = clip.Keys.LastOrDefault(x => x.Root >= 0 && x.Start < (double)sampleCount / rate - .5);
    // Use the last emitted result during annotated music, rather than file-end padding after the performance.
    var lastTime = Math.Max(0, Math.Min((double)sampleCount / rate - .25, finalRef?.End - .45 ?? (double)sampleCount / rate));
    var lastKeyText = keysSeen.LastOrDefault(k => k.Seconds <= lastTime)?.Label ?? lastKey?.Label;
    return new(clip.Id, clip.Group, (double)sampleCount / rate, watch.Elapsed.TotalSeconds, chFrames, root, simpleFrames, simple,
        exactFrames, exact, missingChords, keyFrames, keys, coverage, signatures, firstCorrectKey,
        lastKeyText == "N" ? null : lastKeyText, lastCandidate?.Label, finalRef is { } endKey ? new MusicalKey(endKey.Root, endKey.Minor).Label : null,
        mistakes.OrderByDescending(x => x.Value).Take(8).ToDictionary(), traces, keysSeen);
}

static int Family(ChordQuality quality) => quality switch
{
    ChordQuality.Major or ChordQuality.Dominant7 or ChordQuality.Major7 => 0,
    ChordQuality.Minor or ChordQuality.Minor7 => 1,
    _ => -1
};

sealed record Clip(string Id, string Group, string Wav, ChordLabel[] Chords, KeyLabel[] Keys);
sealed record ChordLabel(double Start, double End, int Root, int Family, int Quality, string Label);
sealed record KeyLabel(double Start, double End, int Root, bool Minor);
sealed record Trace(double Seconds, string Label);
sealed record Result(string Id, string Group, double Duration, double CpuSeconds, int ChordFrames, int Root, int MajMinFrames, int MajMin,
    int ExactFrames, int Exact, int MissingChords, int KeyFrames, int Keys, int KeyCoverage, int Signatures, double FirstCorrectKey,
    string? LastKey, string? LastCandidate, string? ExpectedKey, Dictionary<string, int> Mistakes, List<Trace> ChordChanges, List<Trace> KeyChanges);
