namespace Harmony.Core;

internal sealed record KeyInputEvidence(double[] Chroma, double[] Bass, Chord? Chord,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    double[]? Independent = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    double[]? AlternateChroma = null)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool ModelEvidence { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public ChordCandidate[]? ModelChords { get; init; }
}

internal readonly record struct KeyEvidenceFrame(double[] Chroma, double[] Bass, Chord? Chord, Chord? From,
    double[]? ChordFunctions, double[]? AlternateChroma, ChordCandidate[]? ModelChords = null);

internal readonly record struct KeyEvidenceProfile(double[] Chroma, double[] Bass, double WeightTotal)
{
    internal static KeyEvidenceProfile? Aggregate(Queue<KeyEvidenceFrame> frames)
    {
        var chroma = new double[12];
        var bass = new double[12];
        double total = 0;
        int index = 0;
        foreach (var frame in frames)
        {
            double weight = Weight(index++, frames.Count);
            total += weight;
            for (int pitch = 0; pitch < 12; pitch++)
            {
                chroma[pitch] += weight * frame.Chroma[pitch];
                bass[pitch] += weight * frame.Bass[pitch];
            }
        }
        double strongest = chroma.Max();
        return chroma.Count(value => value >= strongest * .15) < 5 ? null :
            new(Normalize(chroma), Normalize(bass), total);
    }

    internal static double Weight(int index, int count) => .48 + .93 * index / Math.Max(1, count - 1);

    internal static double[] Normalize(double[] data)
    {
        double mean = data.Average();
        double norm = Math.Sqrt(data.Sum(value => (value - mean) * (value - mean)));
        return norm <= 1e-12 ? new double[12] : data.Select(value => (value - mean) / norm).ToArray();
    }
}
