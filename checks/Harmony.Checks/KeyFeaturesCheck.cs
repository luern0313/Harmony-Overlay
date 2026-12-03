using System.Text.Json;
using Harmony.Core;
using NAudio.Wave;

// Tap the production spectral features without exposing reference labels to the detector.
internal static class KeyFeaturesCheck
{
    public static void Run(string[] args)
    {
        if (args.Length != 2) throw new ArgumentException("Provide key probe manifest and trace output.");
        using var doc = JsonDocument.Parse(File.ReadAllText(args[0]));
        if (doc.RootElement.GetProperty("role").GetString() != "development" ||
            doc.RootElement.GetProperty("version").GetString() != "harmony-key-start-v1")
            throw new InvalidDataException("This probe only processes the development key windows.");
        var output = new List<object>();
        foreach (var track in doc.RootElement.GetProperty("tracks").EnumerateArray())
        {
            string path = track.TryGetProperty("nativeAudio", out var native) ? native.GetString()! :
                track.GetProperty("audio").GetString()!;
            using var reader = new WaveFileReader(path);
            var audio = reader.ToSampleProvider();
            int rate = audio.WaveFormat.SampleRate, channels = audio.WaveFormat.Channels;
            int block = rate / 100, size = 1;
            while (size < rate * .32) size *= 2;
            var input = new float[block * channels];
            var ring = new float[size];
            var spectrum = new Spectrum(size, rate);
            var frames = new List<object>();
            int offset = 0, hop = 0, consumed = 0;
            while (consumed < rate * 64 && audio.Read(input) is int read && read >= channels)
            {
                for (int i = 0; i + channels <= read; i += channels)
                {
                    ring[offset] = channels == 1 ? input[i] : (input[i] + input[i+1]) / 2;
                    if (++offset == size) offset = 0;
                    consumed++;
                    if (++hop < rate / 12 || consumed < size) continue;
                    hop = 0;
                    double level = spectrum.Analyze(ring, offset);
                    if (level < .0008 || !spectrum.HasTone) continue;
                    frames.Add(new { Seconds = consumed / (double)rate, Chroma = (double[])spectrum.KeyChroma.Clone() });
                }
            }
            output.Add(new { Id = track.GetProperty("id").GetString(), Frames = frames });
        }
        File.WriteAllText(args[1], JsonSerializer.Serialize(output));
    }
}
