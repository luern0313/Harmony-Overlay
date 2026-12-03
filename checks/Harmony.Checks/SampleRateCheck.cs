using Harmony.Core;
using Harmony.Runtime;

internal static class SampleRateCheck
{
    private static void Reject(Action push)
    {
        try { push(); }
        catch (ArgumentOutOfRangeException e) when (e.ParamName == nameof(AudioBlock.SampleRate)) { return; }
        throw new Exception("Invalid PCM rate accepted");
    }

    public static void Run()
    {
        var actual = new HarmonyAnalyzer();
        var control = new HarmonyAnalyzer();
        var observed = 0;
        var session = new HarmonySession(null, analyzer: actual, observeModelEvidence: _ => observed++);
        void BadBlocks()
        {
            int count = observed;
            long resets = actual.KeyResetSequence;
            foreach (int rate in new[] {0, 4000, 4000, 384001, -1})
            {
                var bad = new AudioBlock([.1f], rate, 0, Discontinuity: true);
                Reject(() => actual.Push(bad));
                Reject(() => session.Push(bad));
            }
            if (observed != count || actual.KeyResetSequence != resets)
                throw new Exception("Rejected PCM affected a session observer or reset recognition");
        }
        BadBlocks();
        const int hz = 12000, hop = 1000;
        bool confirmed = false;
        for (int n = 0; n < 220; n++)
        {
            int root = new[] {0, 5, 7, 0}[(n / 12) % 4];
            var pcm = new float[hop];
            foreach (int tone in new[] {48+root,52+root,55+root})
            {
                double omega = 2*Math.PI*440*Math.Pow(2,(tone-69)/12d)/hz;
                for (int i=0; i<hop; i++) pcm[i]+=(float)(.11*Math.Sin(omega*(n*hop+i)));
            }
            if (n==160) BadBlocks();
            var input = new AudioBlock(pcm,hz,n);
            var a = session.Push(input);
            var b = control.Push(input);
            if ((a is null) != (b is null) || a is not null &&
                (a with { Recent=b!.Recent } != b || !a.Recent.SequenceEqual(b.Recent)))
                throw new Exception($"Rejected PCM changed the next valid output at {n}");
            confirmed |= a?.Key is not null;
        }
        if (!confirmed) throw new Exception("Fixture never established a key");
        foreach (int hzLimit in new[]{8000,384000}) actual.Push(new([],hzLimit,0));
        Console.WriteLine("PCM rates | repeated rejection, cold and warm state, session observers and inclusive limits passed");
    }
}
