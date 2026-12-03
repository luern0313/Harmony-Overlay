using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.VisualTree;
using Harmony.Core;

namespace Harmony.Desktop;

// A small drum-like ripple plus a row of pads; every frame is sampled from
// the audio clock. A slow inference reply never restarts an animation.
internal sealed class BeatPulse : Control
{
    private static readonly IBrush Surface = OverlayWindow.Brush("#EEF3FA");
    private static readonly IBrush Edge = OverlayWindow.Brush("#C7D6E9");
    private static readonly IBrush Idle = OverlayWindow.Brush("#CCD8EC");
    private static readonly IBrush Blue = OverlayWindow.Brush("#315D9F");
    private static readonly IBrush Accent = OverlayWindow.Brush("#205579");
    private static readonly IBrush Teal = OverlayWindow.Brush("#5CAEA7");
    private RhythmPhase? _rhythm;
    private long? _frozenAt;
    private bool _queued;

    public void SetRhythm(RhythmPhase? rhythm, bool frozen)
    {
        if (_rhythm == rhythm && _frozenAt.HasValue == frozen) return;
        _rhythm = rhythm;
        _frozenAt = frozen ? _frozenAt ?? Stopwatch.GetTimestamp() : null;
        InvalidateVisual();
        RequestFrame();
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        RequestFrame();
    }

    private void RequestFrame()
    {
        if (_queued || _frozenAt.HasValue || _rhythm?.At(Stopwatch.GetTimestamp()) is null ||
            TopLevel.GetTopLevel(this) is not { } top)
            return;
        _queued = true;
        top.RequestAnimationFrame(_ =>
        {
            _queued = false;
            InvalidateVisual();
            RequestFrame();
        });
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        if (_rhythm?.At(_frozenAt ?? Stopwatch.GetTimestamp()) is not { } beat || Bounds.Width < 70) return;
        double h = Bounds.Height, w = Bounds.Width;
        var body = new Rect(.5, .5, w - 1, h - 1);
        context.DrawRectangle(Surface, new Pen(Edge, 1), body, h / 2, h / 2);
        var center = new Point(13, h / 2);
        double release = Math.Min(1, beat.Progress * 2.6);
        var ink = beat.Strong ? Accent : Blue;
        if (release < 1)
        {
            using var opacity = context.PushOpacity((1 - release) * (beat.Strong ? .74 : .48));
            double radius = 3.5 + release * (beat.Strong ? 7 : 5.8);
            context.DrawEllipse(null, new Pen(Teal, 1.3), center, radius, radius);
        }
        double core = 2.4 + (1 - release) * (beat.Strong ? 3 : 1.7);
        context.DrawEllipse(ink, null, center, core, core);
        if (_rhythm.Value.BeatsPerBar is int pads and >= 2 and <= 8)
        {
            double step = (w - 34) / pads;
            for (int i = 0; i < pads; i++)
            {
                double height = beat.BeatIndex == i ? 8 + 6 * (1 - release) : i == 0 && beat.BeatIndex >= 0 ? 8 : 5;
                var rect = new Rect(26 + i * step, (h - height) / 2 - 1, Math.Max(2, step - 4), height);
                context.DrawRectangle(beat.BeatIndex == i ? ink : Idle, null, rect, 2, 2);
            }
        }
        else
            context.DrawRectangle(Idle, null, new Rect(26, h / 2 - 2, w - 35, 4), 2, 2);
        double x = 26 + beat.Progress * (w - 34);
        context.DrawEllipse(Teal, null, new Point(x, h - 5), 1.65, 1.65);
    }
}
