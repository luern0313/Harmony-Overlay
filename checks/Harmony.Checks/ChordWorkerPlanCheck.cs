using System.Diagnostics;
using System.Text.Json;
using Harmony.Runtime;

internal static class ChordWorkerPlanCheck
{
    public static async Task CheckPackagesAsync(string[] directories)
    {
        if (directories.Length == 0) throw new ArgumentException("Pass one or more packaged model directories.");
        foreach (string directory in directories)
        {
            using var worker = LocalChordModel.TryCreateFromDirectory(Path.GetFullPath(directory)) ??
                throw new IOException($"Cannot open the packaged chord model: {directory}");
            var warmup = Stopwatch.StartNew();
            while (!worker.IsReady && warmup.Elapsed < TimeSpan.FromSeconds(75))
            {
                worker.ThrowIfConfigurationRejected();
                await Task.Delay(100);
            }
            worker.ThrowIfConfigurationRejected();
            if (!worker.IsReady) throw new IOException($"The packaged worker did not become ready: {directory}");
            const int rate = 22050;
            var samples = new float[worker.InitialHistorySeconds * rate];
            var request = worker.TryStart(new(samples, default), rate, 1, samples.Length) ??
                throw new IOException($"The packaged worker did not accept PCM: {directory}");
            if (request.EarlyChord is { } early && await early.WaitAsync(TimeSpan.FromSeconds(5)) is null)
                throw new IOException($"The packaged worker did not send the first half of a split reply: {directory}");
            if (await request.Complete.WaitAsync(TimeSpan.FromSeconds(5)) is null)
                throw new IOException($"The packaged worker did not complete its PCM reply: {directory}");
            Console.WriteLine($"Ready and replied: {Path.GetFileName(directory)} ({worker.InitialHistorySeconds}s, " +
                $"{(worker.UsesSplitReplies ? "split" : "combined")})");
        }
    }

    public static void Run()
    {
        string root = Directory.CreateTempSubdirectory("harmony-config-check-").FullName;
        string python = Path.Combine(root, "host.exe"), script = Path.Combine(root, "worker.py");
        string config = Path.Combine(root, "harmony-model.json"), checkpoint = Path.Combine(root, "test", "btc_model_large_voca.pt");
        string beatDirectory = Path.Combine(root, "rhythm"), assets = Path.Combine(beatDirectory, "assets.json");
        try
        {
            CheckMacConfiguration(root);
            Directory.CreateDirectory(Path.GetDirectoryName(checkpoint)!);
            Directory.CreateDirectory(beatDirectory);
            foreach (string file in new[] { python, script, checkpoint, assets }) File.WriteAllText(file, "");

            void Save(object settings) => File.WriteAllText(config, JsonSerializer.Serialize(settings));
            ChordWorkerPlan Plan(bool beat = true, bool btc = true, bool split = false) =>
                ChordWorkerPlan.Load(config, script, beat, btc, split) ?? throw new Exception("Expected a local worker plan.");

            Save(new { PythonExecutable = python, BtcDirectory = root, BeatDirectory = "rhythm", CacheDirectory = "cache" });
            var ordinary = Plan();
            if (!ordinary.Arguments.SequenceEqual([root, beatDirectory, "--rhythm-decoder=beat-this-live"]) || ordinary.SplitReplies ||
                ordinary.InitialHistorySeconds != 6 || ordinary.Environment["NUMBA_CACHE_DIR"] != Path.Combine(root, "cache") ||
                !Plan(beat: false).Arguments.SequenceEqual([root]) ||
                !Plan(split: true).Arguments.SequenceEqual([root, beatDirectory, "--split-beat", "--rhythm-decoder=beat-this-live"]))
                throw new Exception("Relative paths and replay overrides did not resolve to the expected launch.");

            Save(new { PythonExecutable = python, BeatDirectory = "rhythm" });
            if (!Plan(btc: false).Arguments.SequenceEqual(["", beatDirectory, "--rhythm-only", "--rhythm-decoder=beat-this-live"]))
                throw new Exception("Rhythm-only mode must not require a BTC checkpoint.");

            Save(new { PythonExecutable = python, BeatDirectory = "rhythm", RhythmOnly = true,
                RhythmDecoder = "beat-this-live", StartRhythmEarly = true, ResetRhythmOnSilence = true });
            var standaloneBeat = Plan();
            if (standaloneBeat.SplitReplies || standaloneBeat.InitialHistorySeconds != 2 ||
                !standaloneBeat.Arguments.SequenceEqual(["", beatDirectory, "--rhythm-only", "--rhythm-decoder=beat-this-live",
                    "--early-rhythm-start", "--rhythm-pause-reset"]))
                throw new Exception("The standalone desktop rhythm profile must start without a chord checkpoint.");

            Save(new { PythonExecutable = python, BtcDirectory = root, BeatDirectory = beatDirectory, PreparedCqt = true,
                ThreePitchViews = true, TorchThreads = 2, RhythmDecoder = "beat-this-live", PublishChordsFirst = true,
                StartRhythmEarly = true, ResetRhythmOnSilence = true });
            var lowLatency = Plan();
            if (!lowLatency.SplitReplies || lowLatency.InitialHistorySeconds != 2 || lowLatency.RhythmDecoder != "beat-this-live" ||
                !lowLatency.Arguments.SequenceEqual([root, beatDirectory, "--split-beat", "--prepared-cqt",
                    "--three-pitch-views", "--torch-threads=2", "--rhythm-decoder=beat-this-live",
                    "--early-rhythm-start", "--rhythm-pause-reset"]))
                throw new Exception("The Beat This! Live profile changed its wire contract.");

            File.Delete(assets);
            try
            {
                Plan();
                throw new Exception("The host accepted a missing rhythm asset manifest.");
            }
            catch (IOException error) when (error.Message.Contains("asset manifest")) { }
        }
        finally
        {
            foreach (string file in new[] { assets, checkpoint, config, script, python }) File.Delete(file);
            Directory.Delete(beatDirectory);
            Directory.Delete(Path.GetDirectoryName(checkpoint)!);
            Directory.Delete(root);
        }
        Console.WriteLine("Worker launch plan | chord and rhythm routes, relative paths and profile assets passed");
    }

    private static void CheckMacConfiguration(string root)
    {
        string app = Path.Combine(root, "HarmonyOverlay.app", "Contents", "MacOS");
        string userData = Path.Combine(root, "user-data");
        string userConfig = Path.Combine(userData, "harmony-model.json");
        string userCache = Path.Combine(root, "user-cache");
        string customCache = Path.Combine(root, "custom-cache");

        Directory.CreateDirectory(userData);
        try
        {
            if (LocalChordModel.FindConfiguration(app, userData) != Path.Combine(app, "harmony-model.json"))
                throw new Exception("A legacy packaged config must remain readable.");
            File.WriteAllText(userConfig, "{}");
            if (LocalChordModel.FindConfiguration(app, userData) != userConfig)
                throw new Exception("macOS must prefer the per-user configuration.");

            foreach (string? configured in new string?[] { null, "cache" })
            {
                var environment = ChordWorkerPlan.CreateWorkerEnvironment(app, configured, userCache);
                if (environment["NUMBA_CACHE_DIR"] != userCache ||
                    environment["MPLCONFIGDIR"] != Path.Combine(userCache, "mpl") ||
                    environment["PYTHONDONTWRITEBYTECODE"] != "1")
                    throw new Exception("macOS worker caches must stay outside the signed app bundle.");
            }
            if (ChordWorkerPlan.CreateWorkerEnvironment(app, customCache, userCache)["NUMBA_CACHE_DIR"] != customCache)
                throw new Exception("A custom cache outside the bundle must remain supported.");
        }
        finally
        {
            File.Delete(userConfig);
            Directory.Delete(userData);
        }
    }
}
