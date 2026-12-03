using Avalonia;
using Avalonia.Animation;
using Avalonia.Animation.Easings;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;

namespace Harmony.Desktop;

internal sealed class OverlayPages : Grid
{
    private const double HeaderX = 16, HeaderY = 7.5, AboutScale = 1.75;
    private static readonly TimeSpan Duration = TimeSpan.FromMilliseconds(240);
    private readonly CrossFade _fade = new(Duration);
    private readonly TranslateTransform _position = new(HeaderX, HeaderY);
    private readonly ScaleTransform _scale = new(1, 1);
    private readonly TranslateTransform _scrollOffset = new();
    private readonly RectangleGeometry _aboutClip = new();
    private readonly Canvas _brandLayer;
    private readonly Control _analysis;
    private readonly AboutPage _about;
    private readonly Control _brand;
    private readonly OverlayIconButton _aboutButton;
    private bool _headerBrand = true, _aboutShown, _transitioning;

    public OverlayPages(Control analysis, AboutPage about, Control brand, OverlayIconButton aboutButton)
    {
        _analysis = analysis;
        _about = about;
        _brand = brand;
        _aboutButton = aboutButton;

        ClipToBounds = true;
        _about.IsVisible = false;
        _scale.Transitions = [Move(ScaleTransform.ScaleXProperty), Move(ScaleTransform.ScaleYProperty)];
        _position.Transitions = [Move(TranslateTransform.XProperty), Move(TranslateTransform.YProperty)];
        _brand.RenderTransformOrigin = RelativePoint.TopLeft;
        _brand.RenderTransform = new TransformGroup { Children = { _scale, _position, _scrollOffset } };
        _brandLayer = new Canvas { IsHitTestVisible = false, Children = { _brand } };
        _brandLayer.SizeChanged += (_, e) =>
            _aboutClip.Rect = new Rect(0, AboutPage.HeaderHeight, e.NewSize.Width, Math.Max(0, e.NewSize.Height - AboutPage.HeaderHeight));
        Children.Add(_analysis);
        Children.Add(_about);
        Children.Add(_brandLayer);

        _about.Body.ScrollChanged += (_, _) =>
        {
            if (_aboutShown && !_transitioning) _scrollOffset.Y = -_about.Body.Offset.Y;
        };

        _aboutButton.Click += async (_, _) => await NavigateAsync(about: true);
        _about.BackButton.Click += async (_, _) => await NavigateAsync(about: false);
        KeyDown += async (_, e) =>
        {
            if (e.Key != Key.Escape || !_aboutShown) return;
            e.Handled = true;
            await NavigateAsync(about: false);
        };
    }

    public void ShowHeaderBrand(bool visible)
    {
        _headerBrand = visible;
        UpdateBrandVisibility();
    }

    private async Task NavigateAsync(bool about)
    {
        if (_transitioning || _aboutShown == about) return;
        _transitioning = true;
        _aboutShown = about;
        UpdateBrandVisibility();

        var outgoing = about ? _analysis : _about;
        var incoming = about ? _about : _analysis;
        outgoing.IsHitTestVisible = incoming.IsHitTestVisible = false;
        _brand.Measure(Size.Infinity);
        double scale = about ? AboutScale : 1;
        _scale.ScaleX = _scale.ScaleY = scale;
        _position.X = about ? (Bounds.Width - _brand.DesiredSize.Width * scale) / 2 : HeaderX;
        _position.Y = about ? AboutPage.BrandTop : HeaderY;

        if (about)
        {
            _about.Body.Offset = default;
        }
        else
        {
            _brandLayer.Clip = null;
            _scrollOffset.Transitions = [Move(TranslateTransform.YProperty)];
            _scrollOffset.Y = 0;
        }

        try
        {
            await _fade.Start(outgoing, incoming, CancellationToken.None);
        }
        finally
        {
            outgoing.IsVisible = false;
            incoming.IsVisible = true;
            incoming.IsHitTestVisible = true;
            _brandLayer.Clip = about ? _aboutClip : null;
            _scrollOffset.Transitions = null;
            _scrollOffset.Y = about ? -_about.Body.Offset.Y : 0;
            _transitioning = false;
            UpdateBrandVisibility();
        }

        if (TopLevel.GetTopLevel(this) is not null)
            (about ? _about.BackButton : _aboutButton).Focus();
    }

    private void UpdateBrandVisibility() => _brand.IsVisible = _headerBrand || _aboutShown || _transitioning;

    private static DoubleTransition Move(AvaloniaProperty property) =>
        new() { Property = property, Duration = Duration, Easing = new CubicEaseInOut() };
}
