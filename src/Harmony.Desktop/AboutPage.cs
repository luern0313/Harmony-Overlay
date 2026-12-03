using System.Reflection;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;

namespace Harmony.Desktop;

internal sealed class AboutPage : Grid
{
    internal const string AppName = "和弦窗";
    internal const double HeaderHeight = 39;
    internal const double BrandTop = 54;
    private const string Repository = "https://github.com/luern0313/Harmony-Overlay";
    private static readonly IBrush Muted = OverlayWindow.Brush("#596984");

    internal Panel TitleBar { get; } = new() { Background = Brushes.Transparent };
    internal OverlayIconButton BackButton { get; } = new(OverlayIcon.Back, "返回")
    {
        HorizontalAlignment = HorizontalAlignment.Left,
        Margin = new Thickness(10, 0)
    };

    internal ScrollViewer Body { get; }

    public AboutPage()
    {
        RowDefinitions = new() { new RowDefinition(HeaderHeight, GridUnitType.Pixel), new RowDefinition(1, GridUnitType.Star) };
        TitleBar.Children.Add(BackButton);
        Children.Add(TitleBar);

        Body = new ScrollViewer
        {
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Content = new StackPanel
            {
                Margin = new Thickness(22, 66, 22, 16),
                Spacing = 12,
                Children =
                {
                    new StackPanel
                    {
                        HorizontalAlignment = HorizontalAlignment.Center,
                        Spacing = 6,
                        Children =
                        {
                            new TextBlock
                            {
                                Text = VersionLabel(), HorizontalAlignment = HorizontalAlignment.Center,
                                Foreground = Muted, FontSize = 12
                            },
                            new TextBlock { Text = "作者  luern0313", HorizontalAlignment = HorizontalAlignment.Center },
                            Link("GitHub 仓库", Repository)
                        }
                    },
                    new Border { Background = OverlayWindow.Brush("#416C81A6"), Height = 1 },
                    Title("识别模型"),
                    ModelDetails("BTC-ISMIR19", "识别和弦（MIT许可证）",
                        Link("代码仓库", "https://github.com/jayg996/BTC-ISMIR19")),
                    ModelDetails("Beat This! Live Zero", "识别节拍和BPM（MIT许可证）",
                        Link("代码仓库", "https://github.com/CPJKU/beat_this_live"))
                }
            }
        };
        SetRow(Body, 1);
        Children.Add(Body);
    }

    private static TextBlock Title(string text) => new() { Text = text, FontWeight = FontWeight.SemiBold };

    private static HyperlinkButton Link(string label, string url) =>
        new() { Content = label, NavigateUri = new Uri(url), HorizontalAlignment = HorizontalAlignment.Left, Padding = new Thickness(0, 3) };

    private static StackPanel ModelDetails(string name, string description, params HyperlinkButton[] links)
    {
        var actions = new WrapPanel { ItemSpacing = 12 };
        foreach (var link in links) actions.Children.Add(link);
        return new StackPanel
        {
            Spacing = 4,
            Children =
            {
                Title(name),
                new TextBlock { Text = description, TextWrapping = TextWrapping.Wrap, Foreground = Muted, FontSize = 12 },
                actions
            }
        };
    }

    private static string VersionLabel()
    {
        var assembly = typeof(AboutPage).Assembly;
        string version = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
            ?? assembly.GetName().Version!.ToString(3);
        version = version.Split('+', 2)[0];
        if (Version.TryParse(version, out var numeric) && numeric is { Build: 0, Revision: < 0 })
            version = numeric.ToString(2);
        return $"v{version}";
    }
}
