using System.Diagnostics;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Harmony.Capture;
using Harmony.Core;
using Harmony.Runtime;

namespace Harmony.Desktop;

internal sealed class OverlayWindow : Window
{
    private static readonly IBrush Text = Brush("#1B2741");
    private static readonly IBrush Muted = Brush("#596984");
    private static readonly IBrush Rule = Brush("#416C81A6");
    internal static readonly IBrush ActionInk = Brush("#325B9E");
    private static readonly IBrush RecentFill = Brush("#70FFFFFF");
    private static readonly IBrush LatestFill = Brush("#E1EDFC");
    private readonly TextBlock _status = Label("", 11, Muted, 16);
    private readonly BeatPulse _beatPulse = new() { Width = 95, Height = 24, IsVisible = false, IsHitTestVisible = false };
    private readonly TextBlock _harmonyCaption = Caption("当前和弦");
    private readonly Run _chordValue = new() { BaselineAlignment = BaselineAlignment.Baseline };
    private readonly Run _romanDegree = new() { FontSize = 22, BaselineAlignment = BaselineAlignment.Baseline };
    private readonly TextBlock _degree = Label("", 12, ActionInk, 17, FontWeight.SemiBold);
    private readonly Border _outOfScale = new()
    {
        IsVisible = false, Background = Brush("#FFF0D7"), CornerRadius = new(4), Padding = new(5, 0),
        VerticalAlignment = VerticalAlignment.Center,
        Child = Label("调外", 11, Brush("#7B4916"), 15, FontWeight.SemiBold)
    };
    private readonly TextBlock _keyCaption = Caption("调性");
    private readonly TextBlock _key = MainValue();
    private readonly TextBlock _alternate = Label("", 12, Muted, 17);
    private readonly TextBlock _signatureCount = Label("", 12, ActionInk, 17, FontWeight.SemiBold);
    private readonly TextBlock _signatureNotes = Label("", 12, Muted, 17);
    private readonly TextBlock _diatonic = Label("", 12, Muted, 18);
    private readonly OverlayIconButton _start = new(OverlayIcon.Pause, "暂停");
    private readonly OverlayIconButton _reset = new(OverlayIcon.Reset, "重置识别");
    private readonly OverlayIconButton _lock = new(OverlayIcon.Lock, "锁定调性", 24);
    private readonly HistoryCell[] _history = Enumerable.Range(0, 5).Select(_ => new HistoryCell()).ToArray();
    private readonly DispatcherTimer _watch = new() { Interval = TimeSpan.FromMilliseconds(45) };
    private readonly HarmonyListener _listener;
    private readonly OverlayPages _pages;
    private HarmonyFrame? _frame;
    private bool _frameFrozen;
    private MusicalKey? _locked;
    private (Chord? Chord, MusicalKey? Key)? _shownHarmony;
    private (MusicalKey? Key, MusicalKey? Candidate, MusicalKey? Alternate, int? Signature, bool Listening, bool Locked)? _shownKey;
    private HeaderDisplay? _shownHeader;
    private long _pulseStart;

    public OverlayWindow()
    {
        Title = "和弦悬浮窗";
        Width = 420; Height = 227;
        SizeToContent = SizeToContent.Manual;
        CanResize = false; Topmost = true; ShowActivated = false;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        WindowDecorations = Avalonia.Controls.WindowDecorations.None;
        Background = Brushes.Transparent;
        TransparencyLevelHint = [WindowTransparencyLevel.Transparent];
        TransparencyBackgroundFallback = Brush("#F7FAFE");
        Content = Compose(out _pages);
        _listener = new(SystemAudio.Create, LocalChordModel.TryCreate(),
            action => Dispatcher.UIThread.Post(action), ShowListeningUpdate,
            reportAudio: message => ModelWorkerLog.Write($"audio: {message}"));
        _watch.Tick += (_, _) =>
        {
            if (_pulseStart != 0)
            {
                double phase = Stopwatch.GetElapsedTime(_pulseStart).TotalSeconds * Math.Tau / 1.8;
                _key.Opacity = _alternate.Opacity = .82 + .18 * Math.Cos(phase);
            }
            _listener.ExpireStaleSnapshot();
        };
        _start.Click += (_, _) =>
        {
            if (_listener.IsListening) _listener.Pause();
            else _listener.Start();
        };
        _reset.Click += (_, _) =>
        {
            _locked = null;
            _listener.Restart();
        };
        _lock.Click += (_, _) =>
        {
            _locked = _locked.HasValue ? null : _frame?.Key ?? _frame?.Candidate;
            ShowResult();
        };
        Opened += (_, _) => { _watch.Start(); _listener.Start(); };
        Closed += (_, _) => { _watch.Stop(); _listener.Dispose(); };
        ShowResult();
    }

    private Control Compose(out OverlayPages pages)
    {
        var header = new Grid
        {
            ColumnDefinitions = new("*,Auto"), Background = Brushes.Transparent, ClipToBounds = true
        };
        _status.IsHitTestVisible = false;
        var rhythmStatus = new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 7, Margin = new(16, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center, IsHitTestVisible = false
        };
        using var icon = AssetLoader.Open(new Uri("avares://HarmonyOverlay/Assets/logo-keyboard.png"));
        var brand = new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 5,
            Children =
            {
                new Image { Source = new Bitmap(icon), Width = 24, Height = 24 },
                Label(AboutPage.AppName, 13, Text, 18, FontWeight.SemiBold)
            }
        };
        rhythmStatus.Children.Add(_beatPulse);
        rhythmStatus.Children.Add(_status);
        header.Children.Add(rhythmStatus);
        EnableTitleBarDrag(header);
        var actions = new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 4, Margin = new(0, 0, 10, 0), VerticalAlignment = VerticalAlignment.Center
        };
        var pin = new OverlayIconButton(OverlayIcon.Pin, "取消置顶");
        pin.UpdateIcon(OverlayIcon.Pin, "取消置顶", true);
        pin.Click += (_, _) =>
        {
            Topmost = !Topmost;
            pin.UpdateIcon(OverlayIcon.Pin, Topmost ? "取消置顶" : "置顶", Topmost);
        };
        var close = new OverlayIconButton(OverlayIcon.Close, "关闭");
        close.Classes.Add("close");
        close.Click += (_, _) => Close();
        actions.Children.Add(_reset);
        actions.Children.Add(_start);
        actions.Children.Add(pin);
        var about = new OverlayIconButton(OverlayIcon.About, "关于");
        actions.Children.Add(about);
        actions.Children.Add(close);
        Place(header, actions, column: 1);

        // Fixed tracks keep font fallback, scale changes, and long chord names inside their own cells.
        var results = new Grid
        {
            ColumnDefinitions = new("*,1,*"), Margin = new(15, 0), ClipToBounds = true
        };
        var chordPanel = new Grid
        {
            RowDefinitions = new("17,49,18,18"), Margin = new(3, 4, 11, 0),
            VerticalAlignment = VerticalAlignment.Top
        };
        chordPanel.Children.Add(_harmonyCaption);
        var chordLine = MainValue();
        chordLine.Text = null;
        chordLine.Inlines = new InlineCollection { _chordValue, _romanDegree };
        Place(chordPanel, chordLine, row: 1);
        var chordDetail = new Grid
        {
            ColumnDefinitions = new("*,Auto"), ColumnSpacing = 6, HorizontalAlignment = HorizontalAlignment.Left
        };
        chordDetail.Children.Add(_degree);
        Place(chordDetail, _outOfScale, column: 1);
        ToolTip.SetPlacement(_outOfScale, PlacementMode.Bottom);
        ToolTip.SetVerticalOffset(_outOfScale, 5);
        Place(chordPanel, chordDetail, row: 2);
        results.Children.Add(chordPanel);
        Place(results, new Border { Background = Rule, Margin = new(0, 17) }, column: 1);

        var keyPanel = new Grid
        {
            RowDefinitions = new("17,49,18,18"), ColumnDefinitions = new("*,26"), ColumnSpacing = 4,
            Margin = new(15, 4, 0, 0), VerticalAlignment = VerticalAlignment.Top
        };
        keyPanel.Children.Add(_keyCaption);
        Place(keyPanel, _key, row: 1);
        Place(keyPanel, _lock, row: 1, column: 1);
        var signature = new Grid { ColumnDefinitions = new("Auto,*"), ColumnSpacing = 6, ClipToBounds = true };
        signature.Children.Add(_signatureCount);
        Place(signature, _signatureNotes, column: 1);
        Grid.SetColumnSpan(signature, 2);
        Place(keyPanel, signature, row: 2);
        Grid.SetColumnSpan(_alternate, 2);
        Place(keyPanel, _alternate, row: 3);
        Place(results, keyPanel, column: 2);

        var timeline = new Grid
        {
            ColumnDefinitions = new("*,*,*,*,*"), ColumnSpacing = 5,
            Margin = new(14, 0), VerticalAlignment = VerticalAlignment.Center, Height = 34, ClipToBounds = true
        };
        for (int i = 0; i < _history.Length; i++) Place(timeline, _history[i].View, column: i);
        var footer = new Grid
        {
            ColumnDefinitions = new("Auto,*"), ColumnSpacing = 9, Margin = new(17, 0), ClipToBounds = true
        };
        footer.Children.Add(Caption("调内和弦"));
        Place(footer, _diatonic, column: 1);

        var root = new Grid { RowDefinitions = new("39,1,110,43,1,31"), ClipToBounds = true };
        root.Children.Add(header);
        Place(root, new Border { Background = Rule }, row: 1);
        Place(root, results, row: 2);
        Place(root, timeline, row: 3);
        Place(root, new Border { Background = Rule, Margin = new(14, 0) }, row: 4);
        Place(root, footer, row: 5);
        var aboutPage = new AboutPage();
        EnableTitleBarDrag(aboutPage.TitleBar);
        pages = new OverlayPages(root, aboutPage, brand, about);
        return new Border
        {
            Background = Brush("#EAF8FBFF"), BorderBrush = Brush("#B8C1CEE1"),
            BorderThickness = new(1), CornerRadius = new(16), Child = pages
        };
    }

    private void EnableTitleBarDrag(Control titleBar)
    {
        titleBar.AddHandler(PointerPressedEvent, (_, e) =>
        {
            if (e.GetCurrentPoint(titleBar).Properties.PointerUpdateKind != PointerUpdateKind.LeftButtonPressed) return;
            if (e.Source is Visual target &&
                (target is Button || target.GetVisualAncestors().TakeWhile(parent => parent != titleBar).Any(parent => parent is Button)))
                return;
            BeginMoveDrag(e);
            e.Handled = true;
        }, RoutingStrategies.Tunnel);
    }

    private void ShowListeningUpdate(ListeningUpdate update)
    {
        _frame = update.Frame;
        _frameFrozen = update.State is ListeningState.Paused or ListeningState.Resuming;
        bool listening = _listener.IsListening;
        _start.UpdateIcon(listening ? OverlayIcon.Pause : OverlayIcon.Play,
            listening ? "暂停" : update.State == ListeningState.Paused ? "继续" : "开始", !listening);
        ShowResult();
        _beatPulse.SetRhythm(_frame?.Rhythm, _frameFrozen);
        ShowHeader(HeaderDisplay.For(update));
    }

    private void ShowResult()
    {
        var displayKey = _locked ?? _frame?.Key;
        ShowHarmony(_frame?.Chord, displayKey);
        ShowKey(displayKey);
        var recent = _frame?.Recent;
        for (int i = 0; i < _history.Length; i++)
            _history[i].Show(recent is not null && i < recent.Length ? recent[i] : null, displayKey, i + 1 == recent?.Length);
    }

    private void ShowHarmony(Chord? chord, MusicalKey? displayKey)
    {
        var state = (chord, displayKey);
        if (_shownHarmony == state) return;
        _shownHarmony = state;
        var shown = HarmonyDisplay.For(chord, displayKey);
        _harmonyCaption.Text = shown.Caption;
        _chordValue.Text = shown.Main;
        _romanDegree.Text = shown.RomanDegree.Length == 0 ? "" : $" · {shown.RomanDegree}";
        _degree.Text = shown.Detail;
        _outOfScale.IsVisible = shown.OutOfScaleHint is not null;
        AutomationProperties.SetHelpText(_outOfScale, shown.OutOfScaleHint);
        ToolTip.SetTip(_outOfScale, shown.OutOfScaleHint is { } hint ? new TextBlock
        {
            Text = hint, TextWrapping = TextWrapping.Wrap, TextTrimming = TextTrimming.None,
            MaxWidth = 250, Padding = new Thickness(0, 0, 5, 0)
        } : null);
    }

    private void ShowKey(MusicalKey? displayKey)
    {
        var candidate = displayKey.HasValue ? null : _frame?.Candidate;
        var alternate = displayKey.HasValue ? null : _frame?.Alternate;
        var signature = displayKey?.Signature ?? _frame?.Signature;
        bool listening = _listener.IsListening && !_frameFrozen, locked = _locked.HasValue;
        var state = (displayKey, candidate, alternate, signature, listening, locked);
        var previous = _shownKey;
        if (previous == state) return;
        _shownKey = state;
        _keyCaption.Text = candidate.HasValue ? "候选调" : "调性";
        _key.Text = (displayKey ?? candidate)?.Label ?? (listening ? "听辨中…" : "—");
        _alternate.Text = alternate is { } next ? $"或 {next.Label}" : "";
        if (listening && !displayKey.HasValue)
        {
            if (_pulseStart == 0) _pulseStart = Stopwatch.GetTimestamp();
        }
        else if (_pulseStart != 0)
        {
            _pulseStart = 0;
            _key.Opacity = _alternate.Opacity = 1;
        }
        if (previous is null || previous.Value.Signature != signature)
        {
            _signatureCount.Text = signature switch
            {
                null => "", 0 => "无升降号",
                > 0 => $"{signature} 个升号", _ => $"{Math.Abs(signature.Value)} 个降号"
            };
            _signatureNotes.Text = signature.HasValue ? string.Join(" ", Music.SignatureAccidentals(signature.Value)) : "";
        }
        if (previous is null || previous.Value.Key != displayKey)
            _diatonic.Text = displayKey is { } key ? string.Join("  ·  ", key.DiatonicChords) : "—";
        _lock.UpdateIcon(locked ? OverlayIcon.Unlock : OverlayIcon.Lock, locked ? "解除调性锁定" : "锁定调性", locked);
        _lock.IsEnabled = displayKey.HasValue || candidate.HasValue;
    }

    private void ShowHeader(HeaderDisplay header)
    {
        if (_shownHeader == header) return;
        _shownHeader = header;
        _status.Text = header.Text;
        _pages.ShowHeaderBrand(header.ShowBrand);
        _beatPulse.IsVisible = header.HasPulse;
        if (_status.Parent is Control dragRegion)
        {
            AutomationProperties.SetHelpText(dragRegion, header.Help);
            var tip = header.Failure;
            if (!Equals(ToolTip.GetTip(dragRegion), tip)) ToolTip.SetTip(dragRegion, tip);
        }
    }

    internal static IBrush Brush(string value) => new SolidColorBrush(Color.Parse(value));
    private static TextBlock Caption(string text) => Label(text, 11, Muted, 15, FontWeight.SemiBold);
    // Keep native font metrics for descenders (such as the j in maj7). The grid, not the text, reserves height.
    private static TextBlock MainValue() => Label("—", 32, Text, double.NaN, FontWeight.SemiBold);
    private static TextBlock Label(string text, double size, IBrush foreground, double lineHeight, FontWeight weight = FontWeight.Normal) =>
        new()
        {
            Text = text, FontSize = size, Foreground = foreground, FontWeight = weight, LineHeight = lineHeight,
            VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.NoWrap,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
    private static void Place(Grid grid, Control control, int row = 0, int column = 0)
    {
        Grid.SetRow(control, row);
        Grid.SetColumn(control, column);
        grid.Children.Add(control);
    }

    private sealed class HistoryCell
    {
        private readonly TextBlock _name = Label("", 12, Text, 14, FontWeight.SemiBold);
        private readonly TextBlock _number = Label("", 10, ActionInk, 12, FontWeight.SemiBold);
        private (Chord Chord, MusicalKey? Key, bool Latest)? _shown;
        public Border View { get; }

        public HistoryCell()
        {
            _name.TextAlignment = _number.TextAlignment = TextAlignment.Center;
            var labels = new Grid { RowDefinitions = new("15,12"), VerticalAlignment = VerticalAlignment.Center, ClipToBounds = true };
            labels.Children.Add(_name);
            Place(labels, _number, row: 1);
            View = new Border { Child = labels, CornerRadius = new(8), Padding = new(3, 0), IsVisible = false };
            AutomationProperties.SetName(View, "最近和弦");
        }

        public void Show(Chord? chord, MusicalKey? key, bool latest)
        {
            if (chord is not { } c)
            {
                if (_shown is not null) View.IsVisible = false;
                _shown = null;
                return;
            }
            var state = (c, key, latest);
            if (_shown == state) return;
            _shown = state;
            View.IsVisible = true;
            View.Background = latest ? LatestFill : RecentFill;
            _name.Text = Music.ChordLabel(c, key);
            _number.Text = key is { } k ? k.NumberDegree(c) : "";
        }
    }
}
