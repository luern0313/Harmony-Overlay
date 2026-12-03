using System.Security.Cryptography;
using System.Text.Json;
using Harmony.Core;

// A development-only readout on the exact input ordinal which produced a stock ranking.
internal sealed class KeyScoreDeltaTape
{
    private readonly Dictionary<(string Id, double Start, double End), Point[]> _regions;

    public KeyScoreDeltaTape(string path, string manifest, string trace)
    {
        var tape = JsonSerializer.Deserialize<Tape>(File.ReadAllText(path)) ?? throw new InvalidDataException("Missing key score tape.");
        if (tape.ManifestSha256 != Hash(manifest) || tape.InputTraceSha256 != Hash(trace))
            throw new InvalidDataException("The key score tape belongs to another manifest or input capture.");
        _regions = tape.Regions.ToDictionary(r => (r.Id, r.Start, r.End), r => r.Points);
    }

    public Window Open(string id, double start, double end)
    {
        if (!_regions.Remove((id, start, end), out var points))
            throw new InvalidDataException("Missing or duplicate key score window.");
        return new(points);
    }

    public void Complete()
    {
        if (_regions.Count != 0) throw new InvalidDataException("Unplayed key score windows remain.");
    }

    private static string Hash(string path)
    {
        using var file = File.OpenRead(path);
        return Convert.ToHexStringLower(SHA256.HashData(file));
    }

    internal sealed class Window
    {
        private readonly Point[] _points;
        private int _next;
        public int Applied => _next;

        internal Window(Point[] points)
        {
            if (points.Any(p => p.Through < 1 || !double.IsFinite(p.Ready + p.FrameTime) || p.Ready > p.FrameTime ||
                                p.Stock.Length != 24 || p.Delta.Length != 24 ||
                                p.Stock.Concat(p.Delta).Any(value => !double.IsFinite(value))) ||
                points.Zip(points.Skip(1)).Any(pair => pair.First.Through >= pair.Second.Through || pair.First.FrameTime >= pair.Second.FrameTime))
                throw new InvalidDataException("Invalid sequence, timing or score delta in the key window.");
            _points = points;
        }

        public double[]? At(int through, double audioEnd, double frameTime, KeyEvidenceRanking? ranking, bool freshlyRanked)
        {
            if (_next == _points.Length || _points[_next].Through > through) return null;
            var point = _points[_next];
            if (point.Through != through || point.Ready > audioEnd + 1e-9 || Math.Abs(point.FrameTime - frameTime) > 1e-9 ||
                !freshlyRanked || ranking is null || ranking.Terms.Where((term, index) => Math.Abs(term.Total - point.Stock[index]) > 2e-9).Any())
                throw new InvalidDataException("A score delta did not match its original causal rank update.");
            _next++;
            return point.Delta;
        }

        public void Complete()
        {
            if (_next != _points.Length) throw new InvalidDataException("Unconsumed key score updates remain.");
        }
    }

    internal sealed record Point(int Through, double Ready, double FrameTime, double[] Stock, double[] Delta);
    private sealed record Region(string Id, double Start, double End, Point[] Points);
    private sealed record Tape(string ManifestSha256, string InputTraceSha256, Region[] Regions);
}
