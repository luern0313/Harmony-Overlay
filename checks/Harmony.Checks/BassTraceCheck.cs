using System.Text.Json;
using Harmony.Core;
using NAudio.Wave;

// Analyze the existing DSP feature on exactly the same audio as BTC. This does
// not apply a root prior or change what the application displays.
internal static class BassTraceCheck
{
    public static void Run(string[] args)
    {
        if (args.Length != 2) throw new ArgumentException("Provide corpus manifest and trace output.");
        using var doc = JsonDocument.Parse(File.ReadAllText(args[0]));
        if (doc.RootElement.GetProperty("role").GetString() != "development")
            throw new InvalidDataException("Exploratory feature extraction is limited to development.");
        var result = new List<object>();
        foreach (var item in doc.RootElement.GetProperty("tracks").EnumerateArray())
        {
            string audioPath = item.TryGetProperty("nativeAudio", out var native) ? native.GetString()! : item.GetProperty("audio").GetString()!;
            using var reader = new WaveFileReader(audioPath);
            var audio = reader.ToSampleProvider();
            int rate = audio.WaveFormat.SampleRate, channels = audio.WaveFormat.Channels, block = rate / 100;
            var buffer = new float[block * channels];
            var dsp = new HarmonyAnalyzer();
            var frames = new List<object>();
            int? previous = null;
            int consumed = 0;
            while (audio.Read(buffer) is int read && read >= channels)
            {
                var mono = new float[read / channels];
                for (int i = 0, j = 0; i < mono.Length; i++, j += channels)
                    mono[i] = channels == 1 ? buffer[j] : (buffer[j] + buffer[j + 1]) / 2;
                consumed += mono.Length;
                if (dsp.Push(new(mono, rate, 0)) is not { } frame || frame.BassPitchClass == previous) continue;
                previous = frame.BassPitchClass;
                frames.Add(new { Seconds = consumed / (double)rate, Pitch = previous });
            }
            result.Add(new { Id = item.GetProperty("id").GetString(), Frames = frames });
        }
        File.WriteAllText(args[1], JsonSerializer.Serialize(result));
    }
}
