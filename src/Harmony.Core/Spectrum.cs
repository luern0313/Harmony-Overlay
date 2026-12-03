namespace Harmony.Core;

internal sealed class Spectrum
{
    private static readonly ChordQuality[] Types =
    [
        ChordQuality.Major, ChordQuality.Minor, ChordQuality.Diminished, ChordQuality.Augmented,
        ChordQuality.Sus2, ChordQuality.Sus4, ChordQuality.Dominant7, ChordQuality.Major7,
        ChordQuality.Minor7, ChordQuality.Power
    ];

    private readonly int _size, _rate;
    private readonly int[] _order;
    private readonly double[] _real, _imag, _cos, _sin, _window, _magnitude;
    private readonly double[] _notes = new double[128];
    private readonly List<(double Midi, double Level)> _peaks = new(96);
    private readonly double[] _spectralRemainder = new double[128];
    private readonly double[] _bass = new double[12];
    private readonly double[] _sustained = new double[12];
    private readonly double[] _trackedBass = new double[12];
    private bool _haveSustained;
    private double _tuningX, _tuningY;
    public readonly double[] Chroma = new double[12];
    public readonly double[] KeyChroma = new double[12];
    public ReadOnlySpan<double> Bass => _bass;
    public bool HasTone { get; private set; }

    public Spectrum(int size, int rate)
    {
        _size = size; _rate = rate;
        _real = new double[size]; _imag = new double[size]; _window = new double[size];
        _order = new int[size]; _cos = new double[size / 2]; _sin = new double[size / 2];
        _magnitude = new double[size / 2 + 1];
        for (int i = 1; i < size; i++) _order[i] = (_order[i >> 1] >> 1) | ((i & 1) * (size >> 1));
        for (int i = 0; i < size; i++) _window[i] = .5 - .5 * Math.Cos(2 * Math.PI * i / (size - 1));
        for (int i = 0; i < size / 2; i++)
        {
            _cos[i] = Math.Cos(-2 * Math.PI * i / size);
            _sin[i] = Math.Sin(-2 * Math.PI * i / size);
        }
    }

    public double Analyze(float[] signal, int origin)
    {
        Array.Clear(Chroma); Array.Clear(KeyChroma); Array.Clear(_bass); Array.Clear(_notes);
        _peaks.Clear();
        HasTone = false;
        double power = 0;
        for (int i = 0; i < _size; i++)
        {
            double sample = signal[(origin + i) % _size];
            power += sample * sample;
            _real[_order[i]] = sample * _window[i];
            _imag[_order[i]] = 0;
        }
        double rms = Math.Sqrt(power / _size);
        if (rms < .0008) return rms;

        for (int length = 2; length <= _size; length *= 2)
        {
            int half = length / 2, step = _size / length;
            for (int first = 0; first < _size; first += length)
            {
                for (int j = 0, phase = 0; j < half; j++, phase += step)
                {
                    int a = first + j, b = a + half;
                    double r = _real[b] * _cos[phase] - _imag[b] * _sin[phase];
                    double i = _real[b] * _sin[phase] + _imag[b] * _cos[phase];
                    _real[b] = _real[a] - r; _imag[b] = _imag[a] - i;
                    _real[a] += r; _imag[a] += i;
                }
            }
        }

        int low = Math.Max(2, (int)Math.Ceiling(33d * _size / _rate));
        int high = Math.Min(_size / 2 - 1, (int)(3300d * _size / _rate));
        double max = 0;
        for (int i = low - 1; i <= high + 1; i++)
        {
            double mag = Math.Sqrt(_real[i] * _real[i] + _imag[i] * _imag[i]);
            _magnitude[i] = mag;
            if (i >= low && i <= high) max = Math.Max(max, mag);
        }
        if (max < rms * _size * .028) return rms;
        double votesX = 0, votesY = 0, votes = 0;
        for (int i = low; i <= high; i++)
        {
            double b = _magnitude[i], a = _magnitude[i - 1], c = _magnitude[i + 1];
            if (b < max * .037 || b <= a || b < c) continue;
            // Interpolate peaks on a log-magnitude scale. Midrange peaks vote for the recording tuning.
            double la = Math.Log(Math.Max(a, 1e-12)), lb = Math.Log(b), lc = Math.Log(Math.Max(c, 1e-12));
            double correction = .5 * (la - lc) / (la - 2 * lb + lc);
            double hz = (i + correction) * _rate / _size;
            double note = 69 + 12 * Math.Log2(hz / 440);
            double strength = b / max;
            _peaks.Add((note, strength));
            if (hz is >= 125 and <= 1800 && strength >= .13)
            {
                double w = strength * strength;
                (double sine, double cosine) = Math.SinCos(Math.Tau * (note - Math.Round(note)));
                votesX += cosine * w; votesY += sine * w; votes += w;
            }
        }
        if (votes > 0 && Math.Sqrt(votesX * votesX + votesY * votesY) >= .62 * votes)
        {
            _tuningX = .88 * _tuningX + .12 * votesX / votes;
            _tuningY = .88 * _tuningY + .12 * votesY / votes;
        }
        double detune = _tuningX * _tuningX + _tuningY * _tuningY > .045
            ? Math.Clamp(Math.Atan2(_tuningY, _tuningX) / Math.Tau, -.46, .46) : 0;
        foreach (var peak in _peaks)
        {
            double pitch = peak.Midi - detune;
            int midi = (int)Math.Round(pitch);
            double error = Math.Abs(pitch - midi);
            if (midi is < 24 or > 102 || error > .49) continue;
            // Close-but-wrong pitches are common in high partials, bends, and percussion.
            _notes[midi] = Math.Max(_notes[midi], peak.Level * (1 - 2.4 * error * error));
        }

        int lowest = -1;
        for (int note = 24; note <= 102; note++)
        {
            double value = _notes[note];
            double harmonic = .48 * _spectralRemainder[note - 12] + .30 * _spectralRemainder[note - 19] +
                .18 * _spectralRemainder[note - 24] + (note >= 28 ? .14 * _spectralRemainder[note - 28] : 0);
            if (note >= 55)
                harmonic += .11 * _spectralRemainder[note - 31] + .09 * _spectralRemainder[note - 34] +
                            .07 * _spectralRemainder[note - 36] + .08 * _spectralRemainder[note - 44];
            value = _spectralRemainder[note] = Math.Max(value * .08, value - harmonic);
            if (value < .012) continue;
            if (lowest < 0 && value >= .115) lowest = note;
            double energy = Math.Pow(value, .76);
            int pc = note % 12;
            Chroma[pc] += energy * (note < 43 ? .83 : note > 78 ? .44 : 1);
            KeyChroma[pc] += energy * (note < 43 ? .86 : note > 86 ? .29 : 1);
            if (lowest >= 0 && note <= lowest + 12 && note <= 65)
                _bass[pc] = Math.Max(_bass[pc], energy * (note == lowest ? 1 : .63));
        }
        double top = Chroma.Max();
        if (top <= 0) return rms;
        for (int pc = 0; pc < 12; pc++)
        {
            Chroma[pc] /= top;
            // Stop a single pluck or overtone deciding the label of a chord.
            _sustained[pc] = _haveSustained ? .59 * Chroma[pc] + .41 * _sustained[pc] : Chroma[pc];
            _trackedBass[pc] = _haveSustained ? .62 * _bass[pc] + .38 * _trackedBass[pc] : _bass[pc];
        }
        _haveSustained = true;
        double keyTotal = KeyChroma.Sum();
        if (keyTotal > 0)
            for (int pc = 0; pc < 12; pc++) KeyChroma[pc] /= keyTotal;
        HasTone = true;
        return rms;
    }

    public static readonly int ChordCount = 12 * Types.Length;
    public static Chord? Decode(int index) => index >= ChordCount ? null : new(index / Types.Length, Types[index % Types.Length]);
    public static int RootOf(int index) => index < ChordCount ? index / Types.Length : -1;
    public void ClearSustain() => _haveSustained = false;

    public void ScoreChords(Span<double> scores)
    {
        scores.Fill(.27);
        var tones = _sustained;
        int strong = tones.Count(x => x >= .19);
        if (!HasTone || strong < 2) { scores[ChordCount] = 1.15; return; }
        double norm = Math.Sqrt(tones.Sum(x => x * x));
        scores[ChordCount] = strong == 2 ? .66 : .59;
        for (int root = 0; root < 12; root++)
        for (int t = 0; t < Types.Length; t++)
        {
            var type = Types[t];
            var offsets = Music.ChordTones(type);
            double sum = 0, weightNorm = 0;
            double tonic = tones[root], color = tones[(root + offsets[1].Semitones) % 12];
            if (tonic < .085 || color < .12) continue;
            bool power = type is ChordQuality.Power, seventh = offsets.Length == 4;
            if (power && (tones[(root + 3) % 12] > .20 || tones[(root + 4) % 12] > .20 ||
                          tonic < .22 || color < .24)) continue;
            if (seventh && (tones[(root + offsets[3].Semitones) % 12] < .29 || Chroma[(root + offsets[3].Semitones) % 12] < .22)) continue;
            for (int i = 0; i < offsets.Length; i++)
            {
                double weight = i switch { 0 => 1.0, 1 => .94, 2 => .77, _ => .77 };
                sum += weight * tones[(root + offsets[i].Semitones) % 12];
                weightNorm += weight * weight;
            }
            double score = sum / (norm * Math.Sqrt(weightNorm)) + .19 * _trackedBass[root] + .043 * tonic;
            score -= type switch
            {
                ChordQuality.Power => .091, ChordQuality.Sus2 or ChordQuality.Sus4 => .095,
                ChordQuality.Diminished or ChordQuality.Augmented => .062,
                ChordQuality.Dominant7 or ChordQuality.Major7 or ChordQuality.Minor7 => .050, _ => 0
            };
            scores[root * Types.Length + t] = score;
        }
    }
}
