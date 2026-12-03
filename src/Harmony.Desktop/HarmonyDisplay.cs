using Harmony.Core;

namespace Harmony.Desktop;

internal readonly record struct HarmonyDisplay(string Caption, string Main, string Detail, string RomanDegree = "",
    string? OutOfScaleHint = null)
{
    public static HarmonyDisplay For(Chord? chord, MusicalKey? confirmed)
    {
        if (chord is not { } current) return new("当前和弦", "—", "");
        var name = Music.ChordLabel(current, confirmed);
        if (confirmed is not { } key) return new("当前和弦", name, "");
        string? hint = null;
        if (Music.OutOfScale(current, key) is { } outside)
        {
            string notes = string.Join("、", outside.Notes);
            hint = key.Minor
                ? $"{name} 超出 {key.Label} 的常用音阶。相对最接近的 {outside.Scale}，调外音为 {notes}。"
                : $"{name} 含 {outside.Scale}之外的 {notes}。";
        }
        return new("当前级数", key.NumberDegree(current), name, key.Degree(current), hint);
    }
}
