namespace Harmony.Core;

// Evidence from the chords actually heard, relative to each possible tonic.
// The long window uses the key estimator's existing memory. The six-second window
// caps a sustained voicing at a second so it cannot dominate the relative-mode decision.
internal sealed class ChordKeyEvidence
{
    private const int Families = 9;
    private const int Tokens = 12 * Families;
    private static readonly double[] Collection = BuildCollectionScores();
    private readonly double[,] _collections = new double[3, 12];
    private readonly double[] _rootMass = new double[12];
    private readonly double[] _recentRootMass = new double[12];
    private MusicalKey? _previousAcoustic;
    private (MusicalKey Acoustic, MusicalKey Proposed)? _landing;
    private int _seen, _write;

    internal void Reset()
    {
        _seen = _write = 0;
        Array.Clear(_rootMass);
        Array.Clear(_recentRootMass);
        _previousAcoustic = null;
        _landing = null;
    }

    internal bool PreferAcoustic(MusicalKey? acoustic, MusicalKey? proposed)
    {
        bool justConfirmed = acoustic != _previousAcoustic;
        _previousAcoustic = acoustic;
        if (_landing is { } pair && (acoustic != pair.Acoustic || proposed != pair.Proposed))
            _landing = null;
        if (acoustic is not { } old) return false;
        if (proposed is not { } next || old.Signature == next.Signature) return true;
        int interval = (next.Tonic - old.Tonic + 12) % 12;
        if (interval is not (5 or 7)) return false;
        double oldTonic = _rootMass[old.Tonic], newTonic = _rootMass[next.Tonic];
        double other = _rootMass.Sum() - oldTonic - newTonic;
        double recentOld = _recentRootMass[old.Tonic], recentNew = _recentRootMass[next.Tonic];
        double recentOther = _recentRootMass.Sum() - recentOld - recentNew;
        // An acoustically confirmed landing can also sound like the V of its neighbor.
        // Retain that landing for this pair, until the proposed tonic takes over in the audio.
        if (justConfirmed && Dominates(recentOld, recentNew, recentOther)) _landing = (old, next);
        bool proposedDominates = Dominates(newTonic, oldTonic, other);
        if (proposedDominates || Dominates(recentNew, recentOld, recentOther)) _landing = null;
        if (proposedDominates) return false;
        // Alternating I and IV (or V) supplies little evidence for a change of key.
        // Also retain a strongly audible tonic when the proposed neighboring tonic is scarce.
        return _landing.HasValue || other < Math.Min(oldTonic, newTonic) || Dominates(oldTonic, newTonic, other);
    }

    private static bool Dominates(double tonic, double rival, double other) =>
        tonic > rival + other && tonic > 4 * rival;

    internal KeyAssessment Apply(Queue<KeyEvidenceFrame> frames, KeyAssessment original)
    {
        if (frames.Count == 0) return original;
        Span<double> full = stackalloc double[Tokens], recent = stackalloc double[Tokens];
        Span<double> phrase = stackalloc double[24];
        Histogram(frames, frames.Count, frames.Count, full);
        Histogram(frames, Math.Min(72, frames.Count), 12, recent);
        PhraseSupport(frames, phrase);
        double mixture = MixtureSupport(full);
        for (int r = 0; r < 12; r++)
        {
            _rootMass[r] = _recentRootMass[r] = 0;
            for (int f = 0; f < Families; f++)
            {
                _rootMass[r] += full[r * Families + f];
                _recentRootMass[r] += recent[r * Families + f];
            }
        }

        Span<double> collection = stackalloc double[24], tonic = stackalloc double[24], popular = stackalloc double[24];
        collection.Clear();
        tonic.Clear();
        popular.Clear();
        for (int k = 0; k < 24; k++)
        {
            int mode = k % 2, center = k / 2;
            for (int token = 0; token < Tokens; token++)
            {
                if (full[token] == 0 && recent[token] == 0) continue;
                int degree = (token / Families - center + 12) % 12;
                int term = (mode * Families + token % Families) * 12 + degree;
                double qualityOdds = ChordKeyPrior.Quality[term];
                collection[k] += full[token] * Collection[term];
                tonic[k] += recent[token] * qualityOdds;
                popular[k] += full[token] * (.7 * qualityOdds + .3 * ChordKeyPrior.Root[mode * 12 + degree]);
            }
        }
        var ranking = original.Ranking;
        double eligibility = ranking.Max(x => x.Score);
        // Relative keys share the pitch collection. Normalize their conditional tonic
        // support within the pair so distinguishing the modes cannot double-count the signature.
        Span<double> neutral = stackalloc double[24];
        for (int major = 0; major < 24; major += 2)
        {
            int minor = 2 * ((major / 2 + 9) % 12) + 1;
            double group = .7 * LogMean(collection[major], collection[minor]);
            double ma = ranking[major].Score + group, mi = ranking[minor].Score + group;
            double withMajor = ma + .2 * tonic[major], withMinor = mi + .2 * tonic[minor];
            double normalizer = (LogMean(9 * withMajor, 9 * withMinor) - LogMean(9 * ma, 9 * mi)) / 9;
            neutral[major] = (1 - mixture) * (withMajor - normalizer) + mixture * (ranking[major].Score + .3 * popular[major]);
            neutral[minor] = (1 - mixture) * (withMinor - normalizer) + mixture * (ranking[minor].Score + .3 * popular[minor]);
        }
        int supported = PriorCollection();
        RememberCollection(neutral);
        for (int k = 0; k < 24; k++)
        {
            int signatureClass = (k / 2 + 3 * (k % 2)) % 12;
            double motion = signatureClass == supported ? .22 * phrase[k] : 0;
            ApplyScore(original, k, neutral[k], motion);
        }
        return original with { OriginalEligibility = original.OriginalEligibility ?? eligibility };
    }

    private static void ApplyScore(KeyAssessment a, int index, double neutral, double motion)
    {
        var (key, old) = a.Ranking[index];
        double score = neutral + motion;
        a.Ranking[index] = (key, score);
        if (a.Terms is { } terms)
            terms[index] = terms[index] with { Total = score, Harmony = terms[index].Harmony + score - old,
                Cadence = terms[index].Cadence + motion };
    }

    private static double LogMean(double a, double b)
    {
        double peak = Math.Max(a, b);
        return peak + Math.Log((Math.Exp(a - peak) + Math.Exp(b - peak)) * .5);
    }

    private int PriorCollection()
    {
        if (_seen < 3) return -1;
        int top = -1;
        double first = 0, second = 0;
        for (int k = 0; k < 12; k++)
        {
            double weight = _collections[0, k] + _collections[1, k] + _collections[2, k];
            if (weight > first) { second = first; first = weight; top = k; }
            else second = Math.Max(second, weight);
        }
        return first >= 3 * .41 && first - second >= 3 * .10 ? top : -1;
    }

    private void RememberCollection(ReadOnlySpan<double> scores)
    {
        // A cadence can name a tonic in a previously supported collection.
        // Keep the pre-cadence probabilities so a cadence cannot corroborate itself.
        double peak = double.NegativeInfinity, total = 0;
        foreach (double s in scores) peak = Math.Max(peak, s);
        for (int pc = 0; pc < 12; pc++)
        {
            int major = 2 * pc, minor = 2 * ((pc + 9) % 12) + 1;
            double mass = Math.Exp(9 * (scores[major] - peak)) + Math.Exp(9 * (scores[minor] - peak));
            _collections[_write, pc] = mass;
            total += mass;
        }
        for (int pc = 0; pc < 12; pc++) _collections[_write, pc] /= total;
        _write = (_write + 1) % 3;
        _seen = Math.Min(_seen + 1, 3);
    }

    private static int Token(Chord? chord)
    {
        if (chord is not { Root: >= 0 and < 12 } c) return -1;
        int family = c.Quality switch
        {
            ChordQuality.Major or ChordQuality.Major6 => 0,
            ChordQuality.Minor or ChordQuality.Minor6 or ChordQuality.MinorMajor7 => 1,
            ChordQuality.Dominant7 => 2, ChordQuality.Major7 => 3, ChordQuality.Minor7 => 4,
            ChordQuality.Diminished or ChordQuality.Diminished7 or ChordQuality.HalfDiminished7 => 5,
            ChordQuality.Augmented => 6, ChordQuality.Sus2 or ChordQuality.Sus4 => 7,
            ChordQuality.Power => 8, _ => -1
        };
        return family < 0 ? -1 : c.Root * Families + family;
    }

    private static void Histogram(Queue<KeyEvidenceFrame> frames, int length, int cap, Span<double> hist)
    {
        hist.Clear();
        Span<double> posterior = stackalloc double[Tokens];
        posterior.Clear();
        int skip = frames.Count - length, position = 0, runStart = 0, previous = -1;
        double total = 0;
        foreach (var frame in frames)
        {
            if (skip-- > 0) continue;
            int token = Token(frame.Chord);
            if (position > runStart && token != previous)
            {
                total += FoldRun(hist, posterior, previous, runStart, position - runStart, length, cap);
                posterior.Clear();
                runStart = position;
            }
            if (frame.ModelChords is { } scores)
            {
                double mass = 0;
                foreach (var c in scores)
                    if (double.IsFinite(c.Probability)) mass += Math.Clamp(c.Probability, 0, 1);
                // Leave missing top-k mass neutral. Normalize malformed overfull input.
                double normalizer = mass > 1.000001 ? mass : 1;
                foreach (var c in scores)
                {
                    int alternate = Token(c.Chord);
                    if (alternate >= 0 && double.IsFinite(c.Probability))
                        posterior[alternate] += Math.Clamp(c.Probability, 0, 1) / normalizer;
                }
            }
            else if (token >= 0) posterior[token]++;
            previous = token;
            position++;
        }
        total += FoldRun(hist, posterior, previous, runStart, position - runStart, length, cap);
        for (int i = 0; i < hist.Length; i++) hist[i] /= total;
    }

    private static double FoldRun(Span<double> hist, ReadOnlySpan<double> posterior, int token,
        int start, int run, int length, int cap)
    {
        double weight = Math.Min(run, cap) * (.48 + .93 * (start + .5 * run) / length);
        if (token >= 0) hist[token] += .75 * weight;
        double each = .25 * weight / run;
        for (int t = 0; t < hist.Length; t++) hist[t] += each * posterior[t];
        return weight;
    }

    private static double MixtureSupport(ReadOnlySpan<double> hist)
    {
        Span<double> major = stackalloc double[12];
        for (int r = 0; r < 12; r++)
            major[r] = hist[r * Families] + hist[r * Families + 2] + hist[r * Families + 3];
        double support = 0;
        for (int r = 0; r < 12; r++)
        {
            double below = major[(r + 10) % 12], above = major[(r + 2) % 12];
            // A dominant seventh alongside a neighboring major root, or three major
            // roots a whole tone apart, weakens a literal diatonic interpretation.
            double blues = Math.Min(hist[r * Families + 2], Math.Max(below, above));
            double wholeTones = Math.Min(major[r], Math.Min(below, major[(r + 8) % 12]));
            support = Math.Max(support, Math.Max(blues, wholeTones));
        }
        return Math.Min(1, 24 * support);
    }

    private struct Run
    {
        public int Root, Third, First, Last, Hits;
        public bool Dominant, MajorSeventh;
    }

    private static void PhraseSupport(Queue<KeyEvidenceFrame> frames, Span<double> votes)
    {
        votes.Clear();
        int length = Math.Min(96, frames.Count), skip = frames.Count - length;
        Span<Run> runs = stackalloc Run[96];
        int count = 0, time = -1;
        foreach (var frame in frames)
        {
            if (skip-- > 0) continue;
            time++;
            int token = Token(frame.Chord);
            if (token < 0) continue;
            int root = token / Families, family = token % Families;
            int third = family switch { 0 or 2 or 3 => 0, 1 or 4 => 1, 5 => 2, _ => 3 };
            if (count == 0 || runs[count - 1].Root != root || runs[count - 1].Third != third)
                runs[count++] = new Run { Root = root, Third = third, First = time };
            ref Run here = ref runs[count - 1];
            here.Hits++;
            here.Last = time;
            here.Dominant |= family == 2;
            here.MajorSeventh |= family == 3;
        }
        Run previous = default, earlier = default;
        for (int i = 0; i < count; i++)
        {
            Run current = runs[i];
            if (current.Hits < 2) continue;
            if (previous.Hits > 0 && current.First - previous.Last <= 6 && (current.Root - previous.Root + 12) % 12 == 5)
            {
                double age = Math.Pow(.5, (length - 1 - current.Last) / 24d);
                if (previous.Third is 1 or 2 && current.Third == 0 && (current.Dominant || !current.MajorSeventh))
                {
                    int tonic = (current.Root + 5) % 12;
                    votes[tonic * 2 + (previous.Third == 2 ? 1 : 0)] += current.Dominant ? age : .5 * age;
                }
                if (earlier.Hits > 0 && earlier.Third is 1 or 2 && previous.Third == 0 && current.Third <= 1 &&
                    (previous.Root - earlier.Root + 12) % 12 == 5)
                    votes[current.Root * 2 + current.Third] += age;
            }
            earlier = previous;
            previous = current;
        }
        for (int k = 0; k < votes.Length; k++) votes[k] = Math.Min(1, votes[k]);
    }

    private static double[] BuildCollectionScores()
    {
        int[][] families = [[0,4,7], [0,3,7], [0,4,7,10], [0,4,7,11], [0,3,7,10],
                            [0,3,6], [0,4,8], [0,5,7], [0,7]];
        var table = new double[2 * Families * 12];
        for (int mode = 0; mode < 2; mode++)
        for (int family = 0; family < Families; family++)
        {
            int offset = (mode * Families + family) * 12;
            double total = 0;
            for (int r = 0; r < 12; r++)
            {
                int outside = families[family].Count(n => !KeyScoring.InScale((r + n) % 12, mode == 1));
                if (mode == 1 && ((r == 7 && family is 0 or 2) || (r == 11 && family == 5))) outside = 0;
                double value = Math.Pow(.16, outside);
                if (r == 0 && (mode == 0 ? family is 0 or 3 : family is 1 or 4)) value *= 2;
                if (r == 7 && family is 0 or 2) value *= 1.5;
                table[offset + r] = value;
                total += value;
            }
            for (int r = 0; r < 12; r++)
                table[offset + r] = Math.Log(.15 + .85 * 12 * table[offset + r] / total);
        }
        return table;
    }
}

