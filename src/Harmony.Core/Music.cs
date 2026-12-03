namespace Harmony.Core;

public enum ChordQuality
{
    Major, Minor, Diminished, Augmented, Sus2, Sus4, Dominant7, Major7, Minor7, Power,
    Major6, Minor6, MinorMajor7, Diminished7, HalfDiminished7
}

public readonly record struct Chord(int Root, ChordQuality Quality)
{
    public string Label => Music.Name(Root) + Music.Suffix(Quality);
}

public readonly record struct MusicalKey(int Tonic, bool Minor)
{
    public string Label => Music.Spell(Tonic, Signature < 0) + (Minor ? " 小调" : " 大调");
    public int Signature => Music.Signatures[(Tonic + (Minor ? 3 : 0)) % 12];
    public string Degree(Chord chord) => Music.Degree(this, chord);
    public string NumberDegree(Chord chord) => Music.Degree(this, chord, numeric: true);
    public string[] DiatonicChords => Music.Diatonic(this);
}

internal readonly record struct ChordTone(int Semitones, int LetterSteps);

public static class Music
{
    // Canonical spelling with fewest accidentals. At the six-accidental tie, use F sharp.
    internal static readonly int[] Signatures = [0, -5, 2, -3, 4, -1, 6, 1, -4, 3, -2, 5];
    private static readonly string[] SharpNames = ["C","C♯","D","D♯","E","F","F♯","G","G♯","A","A♯","B"];
    private static readonly string[] FlatNames = ["C","D♭","D","E♭","E","F","G♭","G","A♭","A","B♭","B"];
    private static readonly string[] Sharps = ["F♯","C♯","G♯","D♯","A♯","E♯","B♯"];
    private static readonly string[] Flats = ["B♭","E♭","A♭","D♭","G♭","C♭","F♭"];
    private static readonly string[] DegreeNames = ["I","♭II","II","♭III","III","IV","♯IV","V","♭VI","VI","♭VII","VII"];
    private static readonly string[] DegreeNumbers = ["1","♭2","2","♭3","3","4","♯4","5","♭6","6","♭7","7"];
    private static readonly string[] Letters = ["C","D","E","F","G","A","B"];
    private static readonly int[] Natural = [0, 2, 4, 5, 7, 9, 11];
    private static readonly int[] Major = [0,2,4,5,7,9,11];
    private static readonly int[] Minor = [0,2,3,5,7,8,10];
    private static readonly (string Name, int Mask)[] MajorScales = [("大调", PitchMask(Major))];
    private static readonly (string Name, int Mask)[] MinorScales =
    [
        ("自然小调", PitchMask(Minor)),
        ("和声小调", PitchMask([0, 2, 3, 5, 7, 8, 11])),
        ("上行旋律小调", PitchMask([0, 2, 3, 5, 7, 9, 11]))
    ];
    private static readonly string[] Roman = ["I","II","III","IV","V","VI","VII"];
    private static readonly ChordQuality[] MajorQualities = [ChordQuality.Major,ChordQuality.Minor,ChordQuality.Minor,ChordQuality.Major,ChordQuality.Major,ChordQuality.Minor,ChordQuality.Diminished];
    private static readonly ChordQuality[] MinorQualities = [ChordQuality.Minor,ChordQuality.Diminished,ChordQuality.Major,ChordQuality.Minor,ChordQuality.Minor,ChordQuality.Major,ChordQuality.Major];
    // Indexed by ChordQuality. Letter steps distinguish enharmonic spellings, such as a diminished seventh and a major sixth.
    private static readonly ChordTone[][] ToneSets =
    [
        [new(0, 0), new(4, 2), new(7, 4)],             // Major
        [new(0, 0), new(3, 2), new(7, 4)],             // Minor
        [new(0, 0), new(3, 2), new(6, 4)],             // Diminished
        [new(0, 0), new(4, 2), new(8, 4)],             // Augmented
        [new(0, 0), new(2, 1), new(7, 4)],             // Sus2
        [new(0, 0), new(5, 3), new(7, 4)],             // Sus4
        [new(0, 0), new(4, 2), new(7, 4), new(10, 6)], // Dominant7
        [new(0, 0), new(4, 2), new(7, 4), new(11, 6)], // Major7
        [new(0, 0), new(3, 2), new(7, 4), new(10, 6)], // Minor7
        [new(0, 0), new(7, 4)],                        // Power
        [new(0, 0), new(4, 2), new(7, 4), new(9, 5)],  // Major6
        [new(0, 0), new(3, 2), new(7, 4), new(9, 5)],  // Minor6
        [new(0, 0), new(3, 2), new(7, 4), new(11, 6)], // MinorMajor7
        [new(0, 0), new(3, 2), new(6, 4), new(9, 6)],  // Diminished7
        [new(0, 0), new(3, 2), new(6, 4), new(10, 6)]  // HalfDiminished7
    ];

    public static string Name(int pc) => Spell(pc, pc is 3 or 8 or 10);
    internal static string Spell(int pc, bool flats) => (flats ? FlatNames : SharpNames)[pc];
    public static IEnumerable<string> SignatureAccidentals(int signedCount) =>
        (signedCount > 0 ? Sharps : Flats).Take(Math.Abs(signedCount));
    public static string KeySignature(int signedCount) => signedCount == 0 ? "无升降号" :
        $"{Math.Abs(signedCount)} 个{(signedCount > 0 ? "升" : "降")}号（{string.Join("、", SignatureAccidentals(signedCount))}）";

    internal static ReadOnlySpan<ChordTone> ChordTones(ChordQuality quality) => ToneSets[(int)quality];

    public static (string Scale, string[] Notes)? OutOfScale(Chord chord, MusicalKey key)
    {
        int root = (chord.Root - key.Tonic + 12) % 12;
        var tones = ChordTones(chord.Quality);
        int chordMask = 0;
        foreach (var tone in tones) chordMask |= 1 << ((root + tone.Semitones) % 12);

        var scales = key.Minor ? MinorScales : MajorScales;
        var nearest = scales[0];
        int outside = chordMask & ~nearest.Mask;
        foreach (var scale in scales.AsSpan(1))
        {
            int missing = chordMask & ~scale.Mask;
            if (System.Numerics.BitOperations.PopCount((uint)missing) >= System.Numerics.BitOperations.PopCount((uint)outside)) continue;
            nearest = scale;
            outside = missing;
        }
        if (outside == 0) return null;

        int rootLetter = Array.IndexOf(Letters, ChordRootName(chord, key)[..1]);
        var notes = new List<string>();
        foreach (var tone in tones)
        {
            if ((outside & (1 << ((root + tone.Semitones) % 12))) == 0) continue;
            notes.Add(SpellLetter((rootLetter + tone.LetterSteps) % 7, (chord.Root + tone.Semitones) % 12));
        }
        return ($"{Spell(key.Tonic, key.Signature < 0)} {nearest.Name}", notes.ToArray());
    }

    private static int PitchMask(ReadOnlySpan<int> pitches)
    {
        int mask = 0;
        foreach (var pitch in pitches) mask |= 1 << pitch;
        return mask;
    }

    public static string ChordLabel(Chord chord, MusicalKey? key) => ChordRootName(chord, key) + Suffix(chord.Quality);

    private static string ChordRootName(Chord chord, MusicalKey? key)
    {
        if (key is not { } k) return Name(chord.Root);
        int interval = (chord.Root - k.Tonic + 12) % 12;
        int tone = Array.IndexOf(k.Minor ? Minor : Major, interval);
        if (tone < 0 && k.Minor) tone = RaisedMinorDegree(interval);
        return tone >= 0
            ? SpellDegree(k, tone, chord.Root)
            : Spell(chord.Root, k.Signature <= 0);
    }

    internal static string Suffix(ChordQuality quality) => quality switch
    {
        ChordQuality.Minor => "m", ChordQuality.Diminished => "dim", ChordQuality.Augmented => "aug",
        ChordQuality.Sus2 => "sus2", ChordQuality.Sus4 => "sus4", ChordQuality.Dominant7 => "7",
        ChordQuality.Major7 => "maj7", ChordQuality.Minor7 => "m7", ChordQuality.Power => "5",
        ChordQuality.Major6 => "6", ChordQuality.Minor6 => "m6", ChordQuality.MinorMajor7 => "mMaj7",
        ChordQuality.Diminished7 => "dim7", ChordQuality.HalfDiminished7 => "m7♭5", _ => ""
    };

    internal static string Degree(MusicalKey key, Chord chord, bool numeric = false)
    {
        int interval = (chord.Root - key.Tonic + 12) % 12;
        int index = Array.IndexOf(key.Minor ? Minor : Major, interval);
        if (index >= 0 && numeric) return (index + 1).ToString(System.Globalization.CultureInfo.InvariantCulture);
        string raised = key.Minor && RaisedMinorDegree(interval) >= 0 ? "♯" : "";
        string degree = index >= 0 ? Roman[index] : raised + (numeric ? DegreeNumbers : DegreeNames)[interval];
        if (numeric) return degree;
        if (chord.Quality is ChordQuality.Power) return degree + "(5)";
        if (chord.Quality is ChordQuality.Minor or ChordQuality.Diminished or ChordQuality.Minor7
            or ChordQuality.Minor6 or ChordQuality.MinorMajor7 or ChordQuality.Diminished7 or ChordQuality.HalfDiminished7)
            degree = degree.ToLowerInvariant();
        return degree + (chord.Quality switch
        {
            ChordQuality.Diminished => "°", ChordQuality.Augmented => "+",
            ChordQuality.Major7 => "maj7", ChordQuality.Dominant7 or ChordQuality.Minor7 => "7",
            ChordQuality.Major6 or ChordQuality.Minor6 => "6", ChordQuality.MinorMajor7 => "maj7",
            ChordQuality.Diminished7 => "°7", ChordQuality.HalfDiminished7 => "ø7",
            ChordQuality.Sus2 => "sus2", ChordQuality.Sus4 => "sus4", _ => ""
        });
    }

    internal static string[] Diatonic(MusicalKey key) =>
        Enumerable.Range(0, 7).Select(n => DiatonicRoot(key, n) + Suffix((key.Minor ? MinorQualities : MajorQualities)[n])).ToArray();

    private static int RaisedMinorDegree(int interval) => interval switch { 4 => 2, 9 => 5, 11 => 6, _ => -1 };

    private static string DiatonicRoot(MusicalKey key, int degree) =>
        SpellDegree(key, degree, (key.Tonic + (key.Minor ? Minor : Major)[degree]) % 12);

    private static string SpellDegree(MusicalKey key, int degree, int pitch)
    {
        int start = Array.IndexOf(Letters, Spell(key.Tonic, key.Signature < 0)[..1]);
        return SpellLetter((start + degree) % 7, pitch);
    }

    private static string SpellLetter(int letter, int pitch)
    {
        int accidental = (pitch - Natural[letter] + 18) % 12 - 6;
        return Letters[letter] + (accidental < 0 ? new string('♭', -accidental) : new string('♯', accidental));
    }
}
