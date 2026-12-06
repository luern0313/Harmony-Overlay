using System.Globalization;
using System.Text.Json;

namespace Harmony.Runtime;

internal sealed record ChordWorkerPlan(string PythonExecutable, string Script, bool SplitReplies, int InitialHistorySeconds,
    string? RhythmDecoder, IReadOnlyList<string> Arguments, IReadOnlyDictionary<string, string> Environment)
{
    internal static ChordWorkerPlan? Load(string config, string script, bool beatEnabled, bool btcEnabled, bool splitBeat)
    {
        if (!File.Exists(config)) return null;
        if (!File.Exists(script)) throw new IOException("The chord worker script is missing.");
        var settings = JsonSerializer.Deserialize<Settings>(File.ReadAllText(config)) ??
            throw new IOException("The chord model configuration is empty.");
        btcEnabled &= !settings.RhythmOnly;
        if (string.IsNullOrWhiteSpace(settings.PythonExecutable) || !Path.IsPathFullyQualified(settings.PythonExecutable) ||
            !File.Exists(settings.PythonExecutable))
            throw new IOException("The chord model needs a valid absolute Python executable path.");
        if (btcEnabled && (string.IsNullOrWhiteSpace(settings.BtcDirectory) || !Path.IsPathFullyQualified(settings.BtcDirectory) ||
            !File.Exists(Path.Combine(settings.BtcDirectory, "test", "btc_model_large_voca.pt"))))
            throw new IOException("The BTC model directory or checkpoint is missing.");
        if (settings.RhythmDecoder is not (null or "beat-this-live"))
            throw new IOException("Use Beat This! Live for rhythm analysis.");

        string configDirectory = Path.GetDirectoryName(Path.GetFullPath(config))!;
        string? beatDirectory = beatEnabled && !string.IsNullOrWhiteSpace(settings.BeatDirectory)
            ? Path.GetFullPath(settings.BeatDirectory, configDirectory) : null;
        if (!Directory.Exists(beatDirectory)) beatDirectory = null;
        if (!btcEnabled && beatDirectory is null)
            throw new IOException("Rhythm-only mode needs a local rhythm model directory.");
        if (beatDirectory is not null && !File.Exists(Path.Combine(beatDirectory, "assets.json")))
            throw new IOException("The Beat This! Live asset manifest is missing.");

        bool splitReplies = btcEnabled && beatDirectory is not null && (splitBeat || settings.PublishChordsFirst);
        bool startRhythmEarly = settings.StartRhythmEarly && beatDirectory is not null && (splitReplies || !btcEnabled);
        string? rhythmDecoder = beatDirectory is not null ? "beat-this-live" : null;
        var arguments = new List<string> { settings.BtcDirectory ?? "" };
        if (beatDirectory is not null) arguments.Add(beatDirectory);
        if (!btcEnabled) arguments.Add("--rhythm-only");
        if (splitReplies) arguments.Add("--split-beat");
        if (btcEnabled && settings.PreparedCqt) arguments.Add("--prepared-cqt");
        if (btcEnabled && settings.ThreePitchViews) arguments.Add("--three-pitch-views");
        if (btcEnabled && settings.TorchThreads != 0)
            arguments.Add("--torch-threads=" + settings.TorchThreads.ToString(CultureInfo.InvariantCulture));
        if (rhythmDecoder is not null) arguments.Add("--rhythm-decoder=" + rhythmDecoder);
        if (startRhythmEarly) arguments.Add("--early-rhythm-start");
        if (beatDirectory is not null && settings.ResetRhythmOnSilence) arguments.Add("--rhythm-pause-reset");
        string? macCache = OperatingSystem.IsMacOS()
            ? Path.Combine(System.Environment.GetFolderPath(System.Environment.SpecialFolder.UserProfile), "Library", "Caches", "HarmonyOverlay", "numba")
            : null;
        var environment = CreateWorkerEnvironment(configDirectory, settings.CacheDirectory, macCache);
        return new(settings.PythonExecutable, Path.GetFullPath(script), splitReplies,
            startRhythmEarly ? 2 : LocalChordModel.HistorySeconds, rhythmDecoder, arguments, environment);
    }

    internal static IReadOnlyDictionary<string, string> CreateWorkerEnvironment(string configDirectory, string? cacheDirectory,
        string? macCache = null)
    {
        var environment = new Dictionary<string, string> { ["MPLBACKEND"] = "Agg" };
        string? cache = string.IsNullOrWhiteSpace(cacheDirectory) ? null : Path.GetFullPath(cacheDirectory, configDirectory);
        if (macCache is not null)
        {
            environment["PYTHONDONTWRITEBYTECODE"] = "1";
            if (cache is null || IsInsideAppBundle(cache)) cache = macCache;
        }
        if (cache is not null)
        {
            environment["NUMBA_CACHE_DIR"] = cache;
            environment["MPLCONFIGDIR"] = Path.Combine(cache, "mpl");
        }
        return environment;
    }

    private static bool IsInsideAppBundle(string path)
    {
        for (DirectoryInfo? dir = new(path); dir is not null; dir = dir.Parent)
            if (dir.Name.EndsWith(".app", StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    private sealed record Settings(string? PythonExecutable, string? BtcDirectory, string? CacheDirectory, string? BeatDirectory,
        bool PreparedCqt = false, bool ThreePitchViews = false, int TorchThreads = 0, string? RhythmDecoder = null,
        bool PublishChordsFirst = false, bool StartRhythmEarly = false, bool ResetRhythmOnSilence = false,
        bool RhythmOnly = false);
}
