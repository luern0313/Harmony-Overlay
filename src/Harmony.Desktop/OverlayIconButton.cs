using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Templates;
using Avalonia.Data;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Styling;
using IconPath = Avalonia.Controls.Shapes.Path;

namespace Harmony.Desktop;

internal enum OverlayIcon { Reset, Play, Pause, Pin, About, Back, Close, Lock, Unlock }

internal sealed class OverlayIconButton : Button
{
    private static readonly ControlTheme ChromeTheme = CreateTheme();
    private static readonly IReadOnlyDictionary<OverlayIcon, Geometry> Glyphs = new Dictionary<OverlayIcon, Geometry>
    {
        [OverlayIcon.Reset] = Geometry.Parse("M4 11.5 C4.3 7.3 7.8 4 12 4 C16.4 4 20 7.6 20 12 C20 16.4 16.4 20 12 20 C9.6 20 7.5 19 6 17.3 M4 6.5 L4 11.5 L9 11.5"),
        [OverlayIcon.Play] = Geometry.Parse("M8 5 L19 12 L8 19 Z"),
        [OverlayIcon.Pause] = Geometry.Parse("M9 5.5 L9 18.5 M15 5.5 L15 18.5"),
        [OverlayIcon.Pin] = Geometry.Parse("M14.5 3 L21 9.5 L18 10.4 L14.7 13.7 L14.4 17.4 L6.6 9.6 L10.3 9.3 L13.6 6 Z M10.5 13.5 L4.5 19.5"),
        [OverlayIcon.About] = Geometry.Parse("M12 3 C7 3 3 7 3 12 C3 17 7 21 12 21 C17 21 21 17 21 12 C21 7 17 3 12 3 Z M12 11 L12 16 M12 8 L12 8.1"),
        [OverlayIcon.Back] = Geometry.Parse("M13 5 L6 12 L13 19 M6 12 L20 12"),
        [OverlayIcon.Close] = Geometry.Parse("M6.5 6.5 L17.5 17.5 M17.5 6.5 L6.5 17.5"),
        [OverlayIcon.Lock] = Geometry.Parse("M7.5 10 L7.5 7.6 C7.5 5 9.5 3.2 12 3.2 C14.5 3.2 16.5 5 16.5 7.6 L16.5 10 M12 14.5 L12 16.5 M7 10 L17 10 C18.1 10 19 10.9 19 12 L19 17.5 C19 18.6 18.1 19.5 17 19.5 L7 19.5 C5.9 19.5 5 18.6 5 17.5 L5 12 C5 10.9 5.9 10 7 10 Z"),
        [OverlayIcon.Unlock] = Geometry.Parse("M7.5 10 L7.5 7.6 C7.5 5 9.5 3.2 12 3.2 C14 3.2 15.6 4.4 16.2 6 M12 14.5 L12 16.5 M7 10 L17 10 C18.1 10 19 10.9 19 12 L19 17.5 C19 18.6 18.1 19.5 17 19.5 L7 19.5 C5.9 19.5 5 18.6 5 17.5 L5 12 C5 10.9 5.9 10 7 10 Z")
    };
    private readonly IconPath _glyph;
    private (OverlayIcon Icon, string Action, bool Selected)? _shown;

    public OverlayIconButton(OverlayIcon icon, string action, int size = 30)
    {
        // Use the base Button style key for its input and accessibility behavior.
        Theme = ChromeTheme;
        Width = Height = size;
        MinWidth = MinHeight = 0;
        VerticalAlignment = VerticalAlignment.Center;
        _glyph = new IconPath
        {
            Width = 24, Height = 24, Stretch = Stretch.None, StrokeThickness = 1.85,
            StrokeLineCap = PenLineCap.Round, StrokeJoin = PenLineJoin.Round,
            Stroke = OverlayWindow.Brush("#4F5D75"), IsHitTestVisible = false
        };
        Content = new Viewbox
        {
            Width = size < 28 ? 14 : 16, Height = size < 28 ? 14 : 16,
            Child = _glyph, IsHitTestVisible = false
        };
        ToolTip.SetPlacement(this, PlacementMode.Bottom);
        ToolTip.SetVerticalOffset(this, 5);
        UpdateIcon(icon, action);
    }

    public void UpdateIcon(OverlayIcon icon, string action, bool selected = false)
    {
        var state = (icon, action, selected);
        if (_shown == state) return;
        _shown = state;
        if (_glyph.Data != Glyphs[icon]) _glyph.Data = Glyphs[icon];
        _glyph.Stroke = selected ? SelectedInk : IdleInk;
        Classes.Set("selected", selected);
        if (AutomationProperties.GetName(this) == action) return;
        AutomationProperties.SetName(this, action);
        ToolTip.SetTip(this, new TextBlock
        {
            Text = action, TextWrapping = TextWrapping.NoWrap, TextTrimming = TextTrimming.None,
            Padding = new Thickness(0, 0, 5, 0)
        });
    }

    private static IBrush SelectedInk => OverlayWindow.ActionInk;
    private static readonly IBrush IdleInk = OverlayWindow.Brush("#4F5D75");

    private static ControlTheme CreateTheme()
    {
        var theme = new ControlTheme(typeof(Button));
        theme.Setters.Add(new Setter(BackgroundProperty, OverlayWindow.Brush("#0A62729C")));
        theme.Setters.Add(new Setter(BorderBrushProperty, Brushes.Transparent));
        theme.Setters.Add(new Setter(OpacityProperty, 1d));
        theme.Setters.Add(new Setter(TemplateProperty, new FuncControlTemplate<Button>((_, _) =>
        {
            var content = new ContentPresenter
            {
                HorizontalContentAlignment = HorizontalAlignment.Center,
                VerticalContentAlignment = VerticalAlignment.Center, IsHitTestVisible = false
            };
            content.Bind(ContentPresenter.ContentProperty, new TemplateBinding(ContentProperty));
            var chrome = new Border { CornerRadius = new CornerRadius(9), BorderThickness = new Thickness(1), Child = content };
            chrome.Bind(Border.BackgroundProperty, new TemplateBinding(BackgroundProperty));
            chrome.Bind(Border.BorderBrushProperty, new TemplateBinding(BorderBrushProperty));
            return chrome;
        })));
        Add(x => x.Nesting().Class("selected"), BackgroundProperty, "#E2EDFC");
        Add(x => x.Nesting().Class(":pointerover"), BackgroundProperty, "#E7EDF6");
        Add(x => x.Nesting().Class("selected").Class(":pointerover"), BackgroundProperty, "#D5E5FB");
        Add(x => x.Nesting().Class("close").Class(":pointerover"), BackgroundProperty, "#FBE5E7");
        Add(x => x.Nesting().Class(":pressed"), BackgroundProperty, "#D4DFEE");
        Add(x => x.Nesting().Class("close").Class(":pressed"), BackgroundProperty, "#F5CCD1");
        Add(x => x.Nesting().Class(":focus-visible"), BorderBrushProperty, "#7294C7");
        theme.Children.Add(new Style(x => x.Nesting().Class(":disabled"))
        {
            Setters = { new Setter(OpacityProperty, .38d) }
        });
        return theme;

        void Add(Func<Selector?, Selector> selector, AvaloniaProperty property, string color) =>
            theme.Children.Add(new Style(selector) { Setters = { new Setter(property, OverlayWindow.Brush(color)) } });
    }

    protected override Type StyleKeyOverride => typeof(Button);
}
