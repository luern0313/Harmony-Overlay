namespace Harmony.Runtime;

internal readonly ref struct PcmWindow(ReadOnlySpan<float> first, ReadOnlySpan<float> second)
{
    public ReadOnlySpan<float> First { get; } = first;
    public ReadOnlySpan<float> Second { get; } = second;
    public int Length => First.Length + Second.Length;

    public static PcmWindow FromRing(float[] ring, int write, int count)
    {
        int start = (write + ring.Length - count) % ring.Length;
        int firstCount = Math.Min(ring.Length - start, count);
        return new(ring.AsSpan(start, firstCount), ring.AsSpan(0, count - firstCount));
    }
}
