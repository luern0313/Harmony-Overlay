using System.Diagnostics;
using System.Threading.Channels;
using Harmony.Core;
using Harmony.Runtime;

internal static class HarmonyListenerCheck
{
    private const int Rate = 8000;
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(8);

    public static async Task RunAsync()
    {
        await ReplaceListenerAsync();
        await PauseResumeAndRestartAsync();
        await ResetChordsAndDeviceAsync();
        await DropOldestAsync(Rate / 20, expectReset: false);
        await DropOldestAsync(Rate / 4, expectReset: true);
        await DropOldestAsync(Rate / 20, expectReset: true, dropBoundary: true);
        Console.WriteLine("Shared listening runtime | pause, restart ownership, capture failure, measured gaps and backlog passed");
    }

    private static async Task ReplaceListenerAsync()
    {
        var oldSource = new Source(waitForRelease: true);
        var newSource = new Source();
        var worker = new FakeChords();
        using var driver = new Driver([oldSource, newSource], worker);
        var listener = driver.Listener;
        listener.Start();
        await oldSource.Started.Task.WaitAsync(Timeout);
        oldSource.Send(new float[Rate], driver.Clock);
        var oldSnapshot = await driver.NextAsync();
        listener.Pause();
        await oldSource.Cancelled.Task.WaitAsync(Timeout);
        listener.Start();
        if (newSource.Started.Task.IsCompleted)
            throw new Exception("A replacement must wait until the cancelled capture has closed.");
        oldSource.Send(new float[Rate], driver.Clock);
        var formerFailure = new IOException("stopped capture");
        oldSource.Finished.SetResult(formerFailure);
        await newSource.Started.Task.WaitAsync(Timeout);
        oldSnapshot();
        (await driver.NextAsync())();
        if (!listener.IsListening || driver.Latest != new ListeningUpdate(ListeningState.Waiting))
            throw new Exception("A cancelled capture cannot publish output or errors into its replacement.");

        newSource.Send(new float[6 * Rate], driver.Clock);
        (await driver.NextAsync())();
        if (driver.Latest.Frame is null || worker.Reply is not { Task.IsCompleted: false })
            throw new Exception("Expected a pending inference before stopping.");
        var failure = new IOException("device unavailable");
        newSource.Finished.SetResult(failure);
        (await driver.NextAsync())();
        if (listener.IsListening || driver.Latest != new ListeningUpdate(ListeningState.Unavailable, Failure: failure))
            throw new Exception("A capture failure must clear the last frame and stop the current listener.");
        listener.Dispose();
        await listener.Completion.WaitAsync(Timeout);
        if (!worker.Disposed)
            throw new Exception("Closing the listener must release its model worker even with an inference pending.");
    }

    private static async Task PauseResumeAndRestartAsync()
    {
        var source = new Source();
        var resumed = new Source();
        var restarted = new Source();
        var worker = new FakeChords();
        using var driver = new Driver([source, resumed, restarted], worker);
        var listener = driver.Listener;
        listener.Start();
        await source.Started.Task.WaitAsync(Timeout);
        source.Send(MajorCadence(), driver.Clock);
        (await driver.NextAsync())();
        worker.Reply!.SetResult(new(new ChordEvidence(new(0, ChordQuality.Major)), new(120, .2, .2, .5, 4)));
        source.Send(Tone(Rate / 6), driver.Clock);
        (await driver.NextAsync())();
        if (driver.Latest.Frame is not { Chord: not null, Key: not null, BeatsPerMinute: 120, Rhythm: not null } snapshot)
            throw new Exception("Expected a complete snapshot before pausing.");

        source.Send(Tone(Rate / 6), driver.Clock);
        var pendingSnapshot = await driver.NextAsync();
        listener.Pause();
        await source.Cancelled.Task.WaitAsync(Timeout);
        pendingSnapshot();
        driver.Advance(8);
        listener.ExpireStaleSnapshot();
        if (listener.IsListening || driver.Latest != new ListeningUpdate(ListeningState.Paused, snapshot))
            throw new Exception("A paused snapshot must survive both queued output and its old audio clock.");

        listener.Start();
        await resumed.Started.Task.WaitAsync(Timeout);
        (await driver.NextAsync())(); // The cancelled source's completion notification.
        resumed.Send([.01f], driver.Clock);
        (await driver.NextAsync())();
        if (!listener.IsListening || driver.Latest != new ListeningUpdate(ListeningState.Resuming, snapshot))
            throw new Exception("The warm-up frame of a resumed capture must preserve the frozen result.");
        resumed.Send(Tone(Rate), driver.Clock);
        (await driver.NextAsync())();
        if (driver.Latest is not { State: ListeningState.Active, Frame: { } fresh } || ReferenceEquals(fresh, snapshot))
            throw new Exception("The resumed capture must replace the frozen snapshot once it produces fresh analysis.");

        listener.Pause();
        listener.Restart();
        await restarted.Started.Task.WaitAsync(Timeout);
        (await driver.NextAsync())();
        if (!listener.IsListening || driver.Latest != new ListeningUpdate(ListeningState.Waiting))
            throw new Exception("Manual restart must discard a paused result and start listening again.");
        listener.Pause();
        await listener.Completion.WaitAsync(Timeout);
    }

    private static async Task ResetChordsAndDeviceAsync()
    {
        var source = new Source();
        var chords = new FakeChords();
        using var driver = new Driver([source], chords);
        var listener = driver.Listener;
        listener.Start();
        await source.Started.Task.WaitAsync(Timeout);
        source.Send(MajorCadence(), driver.Clock);
        (await driver.NextAsync())();
        var expectedChord = new Chord(0, ChordQuality.Major);
        chords.Reply!.SetResult(new(new ChordEvidence(expectedChord), new(120, .2, .2, .5, 4)));
        source.Send(Tone(2 * Rate / 12), driver.Clock);
        (await driver.NextAsync())();
        if (driver.Latest.Frame is not { Key: { } key, BeatsPerMinute: 120, Chord: { } chord } || chord != expectedChord)
            throw new Exception("Expected a modeled chord, confirmed key and beat before reset.");

        source.Send(Tone(2 * Rate / 12), driver.Clock, discontinuity: true, missingSamples: Rate / 20);
        (await driver.NextAsync())();
        if (driver.Latest.Frame is not { BeatsPerMinute: 120 } bridged || bridged.Key != key || bridged.Chord != expectedChord)
            throw new Exception("A measured 50 ms capture gap must preserve the chord, key and beat.");

        source.Send(Tone(2 * Rate / 12), driver.Clock);
        var staleRevision = await driver.NextAsync();
        listener.RestartChords();
        staleRevision();
        if (driver.Latest.Frame is not { Chord: null, Recent.Length: 0, BeatsPerMinute: 120 } reset || reset.Key != key)
            throw new Exception("Rechecking chords must preserve key/BPM and reject pre-reset snapshots.");

        source.Send(Tone(2 * Rate / 12), driver.Clock);
        (await driver.NextAsync())();
        driver.Advance(2);
        listener.ExpireStaleSnapshot();
        if (driver.Latest.Frame is null)
            throw new Exception("A brief capture pause must keep the current context.");
        driver.Advance(1.1);
        listener.ExpireStaleSnapshot();
        if (!listener.IsListening || driver.Latest != new ListeningUpdate(ListeningState.Waiting))
            throw new Exception("A capture timeout must clear the visible result without stopping capture.");

        source.Send(Tone(Rate), driver.Clock);
        (await driver.NextAsync())();
        if (driver.Latest.Frame is null)
            throw new Exception("Capture should recover after a gap.");
        source.Send([.01f], driver.Clock, discontinuity: true);
        (await driver.NextAsync())();
        if (driver.Latest != new ListeningUpdate(ListeningState.Waiting))
            throw new Exception("A device discontinuity must clear the previous analysis while warming up again.");
        listener.Pause();
        await listener.Completion.WaitAsync(Timeout);
    }

    private static async Task DropOldestAsync(int packetSamples, bool expectReset, bool dropBoundary = false)
    {
        var source = new Source();
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        int blockNextRequest = 0;
        var chords = new FakeChords(() =>
        {
            if (Volatile.Read(ref blockNextRequest) == 0) return;
            entered.Set();
            if (!release.Wait(Timeout)) throw new TimeoutException("Test did not release the consumer.");
        });
        using var driver = new Driver([source], chords);
        var listener = driver.Listener;
        listener.Start();
        await source.Started.Task.WaitAsync(Timeout);
        source.Send(MajorCadence(), driver.Clock);
        (await driver.NextAsync())();
        chords.Reply!.SetResult(new(new ChordEvidence(new(0, ChordQuality.Major)), new(120, .2, .2, .5, 4)));
        source.Send(Tone(2 * Rate / 12), driver.Clock);
        (await driver.NextAsync())();
        if (driver.Latest.Frame is not { Key: { } key, BeatsPerMinute: 120 })
            throw new Exception("Expected a key and a beat before dropping blocks.");
        Volatile.Write(ref blockNextRequest, 1);
        source.Send(Tone(Rate / 2), driver.Clock);
        try
        {
            if (!entered.Wait(Timeout)) throw new TimeoutException("Test never blocked the consumer.");
            for (int index = 0; index < 26; index++)
                source.Send(Tone(packetSamples), driver.Clock, discontinuity: dropBoundary && index == 0);
        }
        finally { release.Set(); }

        (await driver.NextAsync())(); // The frame computed before processing the dropped-block boundary.
        (await driver.NextAsync())();
        if (expectReset ? driver.Latest != new ListeningUpdate(ListeningState.Waiting) :
            driver.Latest.Frame is not { BeatsPerMinute: 120 } recovered || recovered.Key != key)
            throw new Exception("Short queue loss must retain the key, while long loss and dropped stream boundaries must clear it.");
        listener.Pause();
        await listener.Completion.WaitAsync(Timeout);
    }

    private static float[] MajorCadence()
    {
        var subdominant = Tone(2 * Rate, semitones: 5);
        var dominant = Tone(2 * Rate, semitones: 7);
        var tonic = Tone(2 * Rate);
        return [..subdominant, ..dominant, ..tonic, ..subdominant, ..dominant, ..tonic];
    }

    private static float[] Tone(int count, int semitones = 0)
    {
        double phaseStep = Math.Tau * Math.Pow(2, semitones / 12d) / Rate;
        return Enumerable.Range(0, count).Select(index =>
            (float)(.1 * (Math.Sin(130.81 * index * phaseStep) +
                         Math.Sin(164.81 * index * phaseStep) + Math.Sin(196.00 * index * phaseStep)))).ToArray();
    }

    private sealed class Driver : IDisposable
    {
        private readonly Channel<Action> _dispatch = Channel.CreateUnbounded<Action>();
        private long _clock = Stopwatch.GetTimestamp();
        public HarmonyListener Listener { get; }
        public ListeningUpdate Latest { get; private set; }
        public long Clock => Interlocked.Read(ref _clock);

        public Driver(Source[] sources, FakeChords? chords = null)
        {
            int pending = 0;
            Listener = new(() => sources[pending++], chords,
                action => _dispatch.Writer.TryWrite(action), update => Latest = update, () => Clock);
        }

        public void Advance(double seconds) => Interlocked.Add(ref _clock, (long)(seconds * Stopwatch.Frequency));
        public Task<Action> NextAsync() => _dispatch.Reader.ReadAsync().AsTask().WaitAsync(Timeout);
        public void Dispose() => Listener.Dispose();
    }

    private sealed class Source(bool waitForRelease = false) : IAudioSource
    {
        public string Name => "test source";
        public TaskCompletionSource<Action<AudioBlock>> Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Cancelled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<Exception?> Finished { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task RunAsync(Action<AudioBlock> receive, CancellationToken cancellationToken)
        {
            using var registration = cancellationToken.Register(() =>
            {
                Cancelled.TrySetResult();
                if (!waitForRelease) Finished.TrySetResult(null);
            });
            Started.SetResult(receive);
            if (await Finished.Task is { } failure) throw failure;
        }

        public void Send(float[] samples, long clock, bool discontinuity = false, int? missingSamples = null) =>
            Started.Task.Result(new(samples, Rate, clock, discontinuity, MissingSamplesBefore: missingSamples));
    }

    private sealed class FakeChords(Action? onReady = null) : IChordSampleWorker, IDisposable
    {
        public TaskCompletionSource<ModelReading?>? Reply { get; private set; }
        public bool Disposed { get; private set; }
        public bool IsReady { get { onReady?.Invoke(); return true; } }

        public ChordRequest TryStart(PcmWindow samples, int rate, int epoch, long sampleCursor)
        {
            Reply = new();
            return new(Reply.Task);
        }

        public void Dispose() => Disposed = true;
    }

}
