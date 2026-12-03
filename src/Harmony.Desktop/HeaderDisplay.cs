using Harmony.Runtime;

namespace Harmony.Desktop;

internal readonly record struct HeaderDisplay(ListeningState State, int? Bpm, bool HasPulse, string? Failure)
{
    public static HeaderDisplay For(ListeningUpdate update) =>
        new(update.State, update.Frame?.BeatsPerMinute, update.Frame?.Rhythm is not null, update.Failure?.Message);

    public bool ShowBrand => !HasPulse && Bpm is null && State is not (ListeningState.Paused or ListeningState.Unavailable);
    public string Text => State switch
    {
        ListeningState.Unavailable => "采集不可用",
        ListeningState.Paused => Bpm is int bpm ? $"已暂停 · {bpm} BPM" : "已暂停",
        _ => Bpm is int bpm ? $"{bpm} BPM" : ""
    };
    public string Help => State switch
    {
        ListeningState.Unavailable => Failure ?? "采集不可用",
        ListeningState.Paused => "已暂停",
        ListeningState.Active => "正在分析系统音频",
        ListeningState.Resuming => "继续识别",
        _ => "等待电脑播放音乐"
    };
}
