using System.Diagnostics;
using Harmony.Core;

namespace Harmony.Runtime;

// Audio from a stopped listener may finish arriving on its worker thread.
// Keeping its receipt time here prevents it from refreshing a new listener.
internal sealed class ListeningEpoch : IDisposable
{
    private const double SnapshotFreshnessSeconds = 1.35;
    private readonly CancellationTokenSource _stop = new();
    private long _lastAudio;
    private int _chordRevision;
    private bool _disposed;

    public CancellationToken Token => _stop.Token;
    public long LastAudio => Interlocked.Read(ref _lastAudio);
    public int ChordRevision => Volatile.Read(ref _chordRevision);
    public void Received(long clock) => Interlocked.Exchange(ref _lastAudio, clock);
    public void RestartChords() => Interlocked.Increment(ref _chordRevision);

    public void Cancel()
    {
        lock (_stop)
            if (!_disposed) _stop.Cancel();
    }

    public void Dispose()
    {
        lock (_stop)
        {
            if (_disposed) return;
            _disposed = true;
            _stop.Dispose();
        }
    }

    public static bool Fresh(long received, long now) =>
        Within(received, now, SnapshotFreshnessSeconds);

    public static bool HasRecentAudio(long received, long now) =>
        Within(received, now, HarmonyAnalyzer.SilenceResetSeconds);

    private static bool Within(long received, long now, double seconds) =>
        received > 0 && now >= received && Stopwatch.GetElapsedTime(received, now).TotalSeconds < seconds;

    public static bool CanPublish(ListeningEpoch? current, ListeningEpoch owner, int observedRestart, int currentRestart,
        long packetReceived, long now) =>
        ReferenceEquals(current, owner) && observedRestart == currentRestart && Fresh(packetReceived, now);
}
