using System.Text.Json;
using Harmony.Core;
using Harmony.Runtime;

internal static class PcmWindowAllocations
{
    private const int Rate = 48000, BlocksPerSecond = 50, MeasuredSeconds = 40;

    internal static void Run()
    {
        var chordWorker = new ChordWorker();
        var chord = new ModelAudioWindow(chordWorker);
        var block = new AudioBlock(Enumerable.Repeat(.05f, Rate / BlocksPerSecond).ToArray(), Rate, 0);
        var measurements = new[]
        {
            Measure("chord", 8, 160, block, input => chord.Push(input), () => chordWorker.Requests)
        };
        Console.WriteLine(JsonSerializer.Serialize(measurements));
    }

    private static Measurement Measure(string lane, int warmupSeconds, int expectedRequests, AudioBlock block,
        Action<AudioBlock> push, Func<int> requests)
    {
        for (int index = 0; index < warmupSeconds * BlocksPerSecond; index++) push(block);
        int previousRequests = requests();
        int previousGen2 = GC.CollectionCount(2);
        long previousBytes = GC.GetAllocatedBytesForCurrentThread();
        for (int index = 0; index < MeasuredSeconds * BlocksPerSecond; index++) push(block);
        long bytes = GC.GetAllocatedBytesForCurrentThread() - previousBytes;
        int gen2 = GC.CollectionCount(2) - previousGen2;
        int submitted = requests() - previousRequests;
        if (submitted != expectedRequests)
            throw new InvalidOperationException($"Expected {expectedRequests} {lane} requests, observed {submitted}.");
        return new(lane, Rate, MeasuredSeconds, submitted, bytes, bytes / (double)MeasuredSeconds, gen2);
    }

    private sealed record Measurement(string Lane, int SampleRate, int AudioSeconds, int Requests,
        long AllocatedBytes, double AllocatedBytesPerAudioSecond, int Gen2Collections);

    private sealed class ChordWorker : IChordSampleWorker
    {
        private static readonly ChordRequest Response = new(Task.FromResult<ModelReading?>(new(new(new Chord(0, ChordQuality.Major)), null)));
        public int Requests { get; private set; }
        public bool IsReady => true;

        public ChordRequest TryStart(PcmWindow samples, int rate, int epoch, long sampleCursor)
        {
            Requests++;
            return Response;
        }
    }
}
