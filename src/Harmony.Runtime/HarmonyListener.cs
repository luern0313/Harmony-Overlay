using System.Diagnostics;
using System.Threading.Channels;
using Harmony.Core;

namespace Harmony.Runtime;

internal enum ListeningState { Waiting, Active, Paused, Resuming, Unavailable }

internal readonly record struct ListeningUpdate(ListeningState State, HarmonyFrame? Frame = null, Exception? Failure = null);

internal sealed class HarmonyListener(Func<IAudioSource> createSource, IChordSampleWorker? chords,
    Action<Action> postToOwner, Action<ListeningUpdate> present, Func<long>? timestamp = null,
    Action<string>? reportAudio = null) : IDisposable
{
    private readonly Func<long> _timestamp = timestamp ?? Stopwatch.GetTimestamp;
    private ListeningEpoch? _owner;
    private Task _completion = Task.CompletedTask;
    private ListeningUpdate _latest = new(ListeningState.Paused);
    private bool _disposed;

    public bool IsListening => _owner is not null;
    internal Task Completion => _completion;

    public void Start()
    {
        if (_disposed || IsListening) return;
        Begin(_latest.Frame);
    }

    public void Pause()
    {
        if (_disposed || !IsListening) return;
        Detach();
        Publish(new(ListeningState.Paused, _latest.Frame));
    }

    public void Restart()
    {
        if (_disposed) return;
        Detach();
        Begin(null);
    }

    private void Begin(HarmonyFrame? frozenFrame)
    {
        var owner = new ListeningEpoch();
        _owner = owner;
        var previous = _completion;
        _completion = Task.Run(() => ListenAsync(owner, previous));
        Publish(frozenFrame is null ? new(ListeningState.Waiting) : new(ListeningState.Resuming, frozenFrame));
    }

    public void RestartChords()
    {
        if (_owner is not { } owner)
        {
            Start();
            return;
        }
        owner.RestartChords();
        if (_latest.Frame is { } frame)
            Publish(_latest with { Frame = frame with { Chord = null, Recent = [] } });
    }

    public void ExpireStaleSnapshot()
    {
        if (_latest.Frame is not null && _owner is { LastAudio: > 0 } owner &&
            !ListeningEpoch.HasRecentAudio(owner.LastAudio, _timestamp()))
        {
            Publish(new(ListeningState.Waiting));
            reportAudio?.Invoke($"Cleared results after capture stopped delivering audio for {HarmonyAnalyzer.SilenceResetSeconds} seconds.");
        }
    }

    private async Task ListenAsync(ListeningEpoch owner, Task previous)
    {
        var token = owner.Token;
        Exception? failure = null;
        try
        {
            await previous.ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            var packets = Channel.CreateBounded<CapturedPacket>(new BoundedChannelOptions(24)
            {
                FullMode = BoundedChannelFullMode.DropOldest, SingleReader = true, SingleWriter = true
            });
            var capture = Task.Run(() => CaptureAsync(packets.Writer, owner, token));
            try
            {
                var session = new HarmonySession(chords, timestamp: _timestamp);
                int appliedRevision = 0;
                long stream = 0, nextSample = 0, previousReceipt = 0;
                bool hasAnalysis = false;
                await foreach (var (capturedStream, firstSample, packet) in packets.Reader.ReadAllAsync(token).ConfigureAwait(false))
                {
                    token.ThrowIfCancellationRequested();
                    bool sourceChanged = capturedStream != stream;
                    bool capturePaused = previousReceipt != 0 && !ListeningEpoch.HasRecentAudio(previousReceipt, packet.ClockTicks);
                    long missing = sourceChanged ? 0 : firstSample - nextSample;
                    // Bridge up to one 4 Hz model hop. The sample clock advances without adding pitch evidence.
                    bool reset = sourceChanged || capturePaused || missing > packet.SampleRate / 4;
                    if (reset && hasAnalysis && reportAudio is not null)
                    {
                        string reason = sourceChanged ? "capture stream boundary or an unmeasured gap" : capturePaused
                            ? $"capture pause of {HarmonyAnalyzer.SilenceResetSeconds} seconds or more" : $"{missing} missing samples at {packet.SampleRate} Hz";
                        reportAudio($"Restarted analysis: {reason}.");
                    }
                    stream = capturedStream;
                    nextSample = firstSample + packet.Samples.Length;
                    previousReceipt = packet.ClockTicks;
                    int revision = owner.ChordRevision;
                    if (revision != appliedRevision)
                    {
                        session.RestartChords();
                        appliedRevision = revision;
                    }
                    var input = packet;
                    if (!reset && missing > 0)
                    {
                        var samples = new float[packet.Samples.Length + (int)missing];
                        packet.Samples.CopyTo(samples.AsSpan((int)missing));
                        input = packet with { Samples = samples };
                    }
                    if (input.Discontinuity != reset || input.MissingSamplesBefore.HasValue)
                        input = input with { Discontinuity = reset, MissingSamplesBefore = null };
                    var frame = session.Push(input);
                    hasAnalysis = frame is not null || hasAnalysis && !reset;
                    if (frame is not null || input.Discontinuity)
                        postToOwner(() => PublishSnapshot(owner, revision, packet.ClockTicks, frame));
                }
            }
            finally
            {
                owner.Cancel();
                await capture.ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error) { failure = error; }
        finally
        {
            owner.Dispose();
            postToOwner(() => Complete(owner, failure));
        }
    }

    private async Task CaptureAsync(ChannelWriter<CapturedPacket> writer, ListeningEpoch owner, CancellationToken token)
    {
        try
        {
            token.ThrowIfCancellationRequested();
            long stream = 0, nextSample = 0;
            int rate = 0;
            await createSource().RunAsync(packet =>
            {
                if (token.IsCancellationRequested) return;
                if (packet.ClockTicks <= 0) packet = packet with { ClockTicks = _timestamp() };
                if (packet.SampleRate != rate || packet.Discontinuity && packet.MissingSamplesBefore is not >= 0)
                {
                    rate = packet.SampleRate;
                    stream++;
                    nextSample = 0;
                }
                else if (packet.MissingSamplesBefore is int missing && missing > 0)
                    nextSample += missing;
                owner.Received(packet.ClockTicks);
                writer.TryWrite(new(stream, nextSample, packet));
                nextSample += packet.Samples.Length;
            }, token).ConfigureAwait(false);
            writer.TryComplete();
        }
        catch (Exception error) { writer.TryComplete(error); }
    }

    private void PublishSnapshot(ListeningEpoch owner, int revision, long received, HarmonyFrame? frame)
    {
        if (!ListeningEpoch.CanPublish(_owner, owner, revision, owner.ChordRevision, received, _timestamp())) return;
        if (frame is null && _latest.State == ListeningState.Resuming) return;
        bool active = frame?.HasSignal == true || frame?.BeatsPerMinute is not null;
        Publish(new(active ? ListeningState.Active : ListeningState.Waiting, frame));
    }

    private readonly record struct CapturedPacket(long Stream, long FirstSample, AudioBlock Block);

    private void Complete(ListeningEpoch owner, Exception? failure)
    {
        if (!ReferenceEquals(_owner, owner)) return;
        _owner = null;
        Publish(failure is null ? new(ListeningState.Paused) : new(ListeningState.Unavailable, Failure: failure));
    }

    private void Publish(ListeningUpdate update)
    {
        _latest = update;
        present(update);
    }

    private void Detach()
    {
        var owner = _owner;
        _owner = null;
        owner?.Cancel();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Detach();
        (chords as IDisposable)?.Dispose();
    }
}
