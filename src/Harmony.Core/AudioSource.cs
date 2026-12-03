namespace Harmony.Core;

// Mono, normalized float PCM. Samples are owned by the receiver after publication.
// ClockTicks use Stopwatch's monotonic clock. MissingSamplesBefore is set only when a source
// can measure a discontinuity within the current stream, including zero for a continuous clock.
public sealed record AudioBlock(float[] Samples, int SampleRate, long ClockTicks, bool Discontinuity = false,
    long? AudioEndTicks = null, int? MissingSamplesBefore = null)
{
    internal void ValidateSampleRate()
    {
        if (SampleRate is < 8000 or > 384000)
            throw new ArgumentOutOfRangeException(nameof(SampleRate), SampleRate, "Unsupported PCM sample rate.");
    }
}

public interface IAudioSource
{
    string Name { get; }
    Task RunAsync(Action<AudioBlock> receive, CancellationToken cancellationToken);
}
