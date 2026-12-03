using Harmony.Core;

// Analysis only. This one shared PCM transformation precedes both the model and DSP.
internal sealed class BoundedReplayGain
{
    internal const double TargetRms = .025;
    internal const double MaximumGain = 32;
    private const double Headroom = .95;
    private const double ReleaseSeconds = .65;
    private double _power;
    private double _gain = 1;
    private int _rate;

    public int BoostedBlocks { get; private set; }
    public double PeakAppliedGain { get; private set; } = 1;

    public AudioBlock Push(AudioBlock block)
    {
        if (block.Discontinuity || block.SampleRate != _rate)
        {
            _power = 0;
            _gain = 1;
            _rate = block.SampleRate;
        }
        if (block.Samples.Length == 0) return block;
        double sum = 0, peak = 0;
        foreach (float sample in block.Samples)
        {
            if (!float.IsFinite(sample)) throw new InvalidDataException("Gain probe needs finite captured PCM.");
            sum += (double)sample*sample;
            peak = Math.Max(peak, Math.Abs(sample));
        }
        double power = sum / block.Samples.Length;
        double decay = Math.Exp(-block.Samples.Length / (ReleaseSeconds * _rate));
        _power = _power * decay + power * (1 - decay);
        // A newly loud packet immediately restores normal gain. Only boosts
        // ramp upward, with headroom derived from these already received samples.
        double observed = Math.Max(_power,power);
        double next = observed>1e-16 ? Math.Max(1,Math.Min(MaximumGain,Math.Min(TargetRms/Math.Sqrt(observed),Headroom/peak))) : 1;
        double start = Math.Min(_gain,next);
        _gain = next;
        if (next <= 1 || peak == 0) return block;
        BoostedBlocks++;
        PeakAppliedGain = Math.Max(PeakAppliedGain,next);
        var scaled = new float[block.Samples.Length];
        for (int i=0; i<scaled.Length; i++)
            scaled[i] = (float)(block.Samples[i] * (start+(next-start)*(i+1)/scaled.Length));
        return block with { Samples=scaled };
    }

    internal static void Check()
    {
        var gain = new BoundedReplayGain();
        var quiet = new AudioBlock(Enumerable.Repeat(.001f,4800).ToArray(),48000,1000,false,999);
        var adjusted = gain.Push(quiet);
        if (ReferenceEquals(adjusted.Samples,quiet.Samples) || adjusted.Samples[^1] <= quiet.Samples[^1] ||
            adjusted.Samples.Max()>.001*MaximumGain || adjusted.AudioEndTicks != quiet.AudioEndTicks || quiet.Samples[^1]!=.001f)
            throw new Exception("The gain probe must retain the captured input and timing, then boost it within its cap.");
        var loud = quiet with { Samples=Enumerable.Repeat(.9f,4800).ToArray() };
        if (!ReferenceEquals(gain.Push(loud),loud)) throw new Exception("The next loud packet must return to original amplitude immediately.");
        var silence = quiet with { Discontinuity=true,Samples=new float[4800] };
        if (!ReferenceEquals(gain.Push(silence),silence)) throw new Exception("A discontinuity and zeros must not produce sound.");
        if (!gain.Push(quiet).Samples.SequenceEqual(new BoundedReplayGain().Push(quiet).Samples))
            throw new Exception("Gain history cannot cross an audio discontinuity.");
    }
}
