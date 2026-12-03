using System.Diagnostics;
using Harmony.Core;
using Harmony.Desktop;
using Harmony.Runtime;

internal static class OverlayPresentationCheck
{
    public static void Run()
    {
        CheckRaisedMinorDegrees();
        CheckOutOfScaleChords();
        var chord = new Chord(7, ChordQuality.Major);
        if (HarmonyDisplay.For(chord, new MusicalKey(2, false)) is not { Main: "4", RomanDegree: "IV", Detail: "G" } ||
            HarmonyDisplay.For(new Chord(9, ChordQuality.Dominant7), new MusicalKey(2, false)) is not
                { Main: "5", RomanDegree: "V7", Detail: "A7" } ||
            HarmonyDisplay.For(chord, null) is not { Main: "G", RomanDegree: "" } ||
            HarmonyDisplay.For(null, new MusicalKey(2, false)).Main != "—")
            throw new Exception("Lead with a degree only when chord and confirmed key are available.");

        long baseTime = Stopwatch.Frequency * 10;
        // A reply arriving 160 ms after the packet must not shift this beat.
        var beat = ModelAudioWindow.PhaseFrom(new(120, .20, .20, .5, 4), baseTime, null) ??
            throw new Exception("Missing valid beat.");
        long afterReply = baseTime + (long)(.16 * Stopwatch.Frequency);
        if (beat.At(afterReply) is not { Strong: true } elapsed || Math.Abs(elapsed.Progress - .72) > .003)
            throw new Exception("The animation must keep elapsed phase during inference.");
        long next = baseTime + (long)(.31 * Stopwatch.Frequency);
        if (beat.At(next) is not { Strong: false, BeatIndex: 1 } tick || tick.Progress > .03 ||
            beat.At(baseTime + Stopwatch.Frequency * 4) is not null)
            throw new Exception("Predict the next beat on the audio clock and stop when the anchor is stale.");
        Console.WriteLine("Degree display, out-of-scale chords and beat phase | passed");
    }

    private static void CheckOutOfScaleChords()
    {
        var cMajor = new MusicalKey(0, false);
        var aMinor = new MusicalKey(9, true);
        var d7 = new Chord(2, ChordQuality.Dominant7);
        var hint = HarmonyDisplay.For(d7, cMajor);
        if (hint is not { Main: "2", RomanDegree: "II7", Detail: "D7", OutOfScaleHint: "D7 含 C 大调之外的 F♯。" } ||
            HarmonyDisplay.For(d7, new(7, false)).OutOfScaleHint is not null ||
            HarmonyDisplay.For(d7, null) is not { Main: "D7", OutOfScaleHint: null } ||
            HarmonyDisplay.For(null, cMajor).OutOfScaleHint is not null)
            throw new Exception("Show a spelled reason only when the chord is outside the displayed key.");

        if (Music.OutOfScale(new(5, ChordQuality.Minor), cMajor) is not { Notes: ["A♭"] } ||
            Music.OutOfScale(new(11, ChordQuality.Diminished7), cMajor) is not { Notes: ["A♭"] } ||
            Music.OutOfScale(new(7, ChordQuality.Major7), aMinor) is not { Scale: "A 自然小调", Notes: ["F♯"] } ||
            Music.OutOfScale(new(2, ChordQuality.Major7), aMinor) is not { Scale: "A 上行旋律小调", Notes: ["C♯"] })
            throw new Exception("Check full chord tones, spell altered notes and use a single minor scale at a time.");

        (int Root, ChordQuality Quality, bool Minor, bool Outside)[] cases =
        [
            (2, ChordQuality.Minor7, false, false), (2, ChordQuality.Dominant7, false, true),
            (5, ChordQuality.Minor, false, true), (0, ChordQuality.Major6, false, false),
            (0, ChordQuality.Major7, false, false), (0, ChordQuality.Diminished, false, true),
            (0, ChordQuality.Augmented, false, true), (0, ChordQuality.Sus2, false, false),
            (0, ChordQuality.Sus4, false, false), (0, ChordQuality.Power, false, false),
            (11, ChordQuality.HalfDiminished7, false, false), (11, ChordQuality.Diminished7, false, true),
            (7, ChordQuality.Dominant7, true, false), (0, ChordQuality.Minor6, true, false),
            (0, ChordQuality.MinorMajor7, true, false), (11, ChordQuality.Diminished7, true, false),
            (5, ChordQuality.Major7, true, true)
        ];
        foreach (var (root, quality, minor, outside) in cases)
        for (int tonic = 0; tonic < 12; tonic++)
            if ((Music.OutOfScale(new((root + tonic) % 12, quality), new(tonic, minor)) is not null) != outside)
                throw new Exception($"Out-of-scale membership must survive transposition: {root}, {quality}, {tonic}.");
    }

    private static void CheckRaisedMinorDegrees()
    {
        string[] thirds = ["E", "E♯", "F♯", "F♯♯", "G♯", "A", "A♯", "B", "B♯", "C♯", "D", "D♯"];
        string[] sixths = ["A", "A♯", "B", "B♯", "C♯", "D", "D♯", "E", "E♯", "F♯", "G", "G♯"];
        string[] sevenths = ["B", "B♯", "C♯", "C♯♯", "D♯", "E", "E♯", "F♯", "F♯♯", "G♯", "A", "A♯"];
        for (int tonic = 0; tonic < 12; tonic++)
        {
            var key = new MusicalKey(tonic, true);
            var leading = new Chord((tonic + 11) % 12, ChordQuality.Diminished);
            var shown = HarmonyDisplay.For(leading, key);
            if (shown.Detail != sevenths[tonic] + "dim" || shown.Main != "♯7" || shown.RomanDegree != "♯vii°")
                throw new Exception($"{key.Label}: expected raised seventh {sevenths[tonic]}dim, got {shown.Detail}.");
            if (Music.ChordLabel(new((tonic + 4) % 12, ChordQuality.Major), key) != thirds[tonic] ||
                Music.ChordLabel(new((tonic + 9) % 12, ChordQuality.Major), key) != sixths[tonic])
                throw new Exception($"{key.Label}: raised third and sixth must use the scale-degree letters.");
        }
    }
}
