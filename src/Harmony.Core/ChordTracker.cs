namespace Harmony.Core;

// A causal sequence decoder. Short changes in voicing must outweigh the cost of changing the label.
internal sealed class ChordTracker
{
    private static readonly int NoChord = Spectrum.ChordCount;
    private readonly double[] _paths = new double[NoChord + 1];
    private readonly double[] _observations = new double[NoChord + 1];
    private int _present = NoChord;
    private int _stable = NoChord, _pending = NoChord, _pendingFrames;

    public Chord? Push(Spectrum spectrum)
    {
        spectrum.ScoreChords(_observations);
        int winner = _present;
        double best = double.NegativeInfinity;
        for (int i = 0; i < _paths.Length; i++)
        {
            // The previous best path is normalized to zero. Allow all transitions but favor continuity.
            double cost = i == NoChord ? .26 : Spectrum.RootOf(i) == Spectrum.RootOf(_present) ? .13 : .23;
            double continuation = Math.Max(_paths[i] * .80, -cost);
            double value = _paths[i] = _observations[i] + continuation;
            if (value > best)
            {
                best = value;
                winner = i;
            }
        }
        for (int i = 0; i < _paths.Length; i++) _paths[i] -= best;
        _present = winner;
        if (winner != _pending) { _pending = winner; _pendingFrames = 1; }
        else if (_pendingFrames < 3) _pendingFrames++;
        if (_pendingFrames >= 2) _stable = winner;
        return Spectrum.Decode(_stable);
    }

    public void Reset()
    {
        Array.Clear(_paths);
        _present = _stable = _pending = NoChord;
        _pendingFrames = 0;
    }
}
