using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using Amanu.Core.Configuration;
using Microsoft.Win32;
using Application = System.Windows.Application;
using Brush = System.Windows.Media.Brush;
using Button = System.Windows.Controls.Button;
using Color = System.Windows.Media.Color;
using Point = System.Windows.Point;
using SystemColors = System.Windows.SystemColors;

namespace Amanu.App;

/// <summary>
/// The glass look every window shares: a soft coloured background, and cards of
/// translucent glass with a lit upper edge over it. The colours live in the
/// application's resources, so a window follows a change between light and dark
/// while it is open, the way the Fluent controls beside them do.
/// </summary>
/// <remarks>
/// The glass is drawn rather than asked of Windows: the blurred system
/// backdrops exist only on Windows 11, and this app also runs on Windows 10.
/// </remarks>
internal static class Look
{
    public const string Aurora = "AuroraBrush";
    public const string Glass = "GlassFillBrush";
    public const string GlassHover = "GlassHoverBrush";
    public const string GlassEdge = "GlassEdgeBrush";
    public const string CaptionGlass = "CaptionGlassBrush";
    public const string Me = "VoiceMeBrush";
    public const string Them = "VoiceThemBrush";

    /// <summary>False when Windows is set to show no animations.</summary>
    public static bool Moves => SystemParameters.ClientAreaAnimation;

    private static AppearanceSettings chosen = new();
    private static string? applied;

    /// <summary>Follows the setting, and Windows where the setting or high contrast leaves it to Windows.</summary>
    public static void Start(Application app, AmanuRuntime runtime)
    {
        Show(app, runtime.Settings.Appearance);
        runtime.SettingsChanged += (_, _) => app.Dispatcher.InvokeAsync(() => Show(app, runtime.Settings.Appearance));
        SystemEvents.UserPreferenceChanged += (_, args) =>
        {
            if (args.Category is UserPreferenceCategory.General or UserPreferenceCategory.Color or UserPreferenceCategory.Accessibility
                or UserPreferenceCategory.VisualStyle)
                app.Dispatcher.InvokeAsync(() => Show(app, chosen));
        };
    }

    /// <summary>Puts a look on every window, open ones included; settings that change nothing about it cost nothing.</summary>
    public static void Show(Application app, AppearanceSettings appearance)
    {
        chosen = appearance;
        var contrast = SystemParameters.HighContrast;
        var dark = SystemIsDark();
        var theme = Theme.From(appearance, dark);
        var key = $"{contrast}|{dark}|{appearance.Theme}|{theme}";
        if (applied == key) return;
        applied = key;
#pragma warning disable WPF0001 // The Fluent theme is marked for evaluation in .NET 10; it is the Windows 11 look for WPF.
        var mode = contrast || appearance.Theme == "auto" ? ThemeMode.System : theme.Dark ? ThemeMode.Dark : ThemeMode.Light;
        if (app.ThemeMode != mode) app.ThemeMode = mode;
#pragma warning restore WPF0001
        foreach (var name in AccentKeys) app.Resources.Remove(name);
        foreach (var (name, brush) in contrast ? Contrast() : Palette(theme)) app.Resources[name] = brush;
    }

    /// <summary>Puts the shared background behind a window's content.</summary>
    public static void Dress(Window window) => window.SetResourceReference(System.Windows.Controls.Control.BackgroundProperty, Aurora);

    /// <summary>A round or pill button that shows one glyph and says its name to a screen reader and in its tooltip.</summary>
    public static Button Icon(string glyph, string name, Action onClick, string style = "IconButton")
    {
        var button = new Button { Content = glyph, ToolTip = name };
        button.SetResourceReference(FrameworkElement.StyleProperty, style);
        System.Windows.Automation.AutomationProperties.SetName(button, name);
        button.Click += (_, _) => onClick();
        return button;
    }

    public static Border Card(UIElement content, Thickness padding)
    {
        var card = new Border { Child = content, Padding = padding };
        card.SetResourceReference(FrameworkElement.StyleProperty, "GlassCard");
        return card;
    }

    public static void Fade(UIElement element, double to, int milliseconds = 180)
    {
        if (!Moves)
        {
            element.BeginAnimation(UIElement.OpacityProperty, null);
            element.Opacity = to;
            return;
        }
        element.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(to, TimeSpan.FromMilliseconds(milliseconds))
        {
            EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut },
        });
    }

    public static bool SystemIsDark()
    {
        using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
        return key?.GetValue("AppsUseLightTheme") is 0;
    }

    /// <summary>The Fluent controls' accent, which a theme with a colour of its own takes over and the others leave to Windows.</summary>
    private static readonly string[] AccentKeys =
    [
        "AccentFillColorDefaultBrush", "AccentFillColorSecondaryBrush", "AccentFillColorTertiaryBrush", "TextOnAccentFillColorPrimaryBrush",
        "AccentButtonBackground", "AccentButtonBackgroundPointerOver", "AccentButtonBackgroundPressed",
        "AccentButtonForeground", "AccentButtonForegroundPointerOver", "AccentButtonForegroundPressed",
        "ProgressBarForeground", "AccentTextFillColorPrimaryBrush",
    ];

    private static IEnumerable<(string Key, Brush Brush)> Palette(Theme theme)
    {
        var dark = theme.Dark;
        yield return (Aurora, Paint(theme));
        yield return (Glass, Solid(dark ? 0x12FFFFFFu : 0xA6FFFFFFu));
        yield return (GlassHover, Solid(dark ? 0x22FFFFFFu : 0xE0FFFFFFu));
        yield return (GlassEdge, Down(dark ? 0x40FFFFFFu : 0xFFFFFFFFu, dark ? 0x12FFFFFFu : 0x24303860u));
        yield return (Me, Solid(dark ? 0xFF5AD7E8u : 0xFF0B7F92u));
        yield return (Them, Solid(dark ? 0xFFB3A7FFu : 0xFF5E4BD6u));
        yield return (CaptionGlass, Captions(theme));
        // The cards of the settings and setup windows are Fluent's; giving them
        // the same glass is what makes those windows belong with this one.
        yield return ("CardBackgroundFillColorDefaultBrush", Solid(dark ? 0x12FFFFFFu : 0xA6FFFFFFu));
        yield return ("CardBackgroundFillColorSecondaryBrush", Solid(dark ? 0x1CFFFFFFu : 0xD0FFFFFFu));
        yield return ("CardStrokeColorDefaultBrush", Down(dark ? 0x38FFFFFFu : 0xFFFFFFFFu, dark ? 0x10FFFFFFu : 0x24303860u));
        if (theme.Accent is not { } accent) yield break;
        var words = Solid(Theme.Contrast(accent, Colors.White) >= 4.5 ? 0xFFFFFFFFu : 0xFF101014u);
        foreach (var key in AccentKeys)
            yield return (key, key.Contains("TextOn") || key.Contains("ButtonForeground") ? words
                : key.EndsWith("PointerOver") || key.Contains("Secondary") ? Solid(accent, 0xE6)
                : key.EndsWith("Pressed") || key.Contains("Tertiary") ? Solid(accent, 0xCC)
                : Solid(accent, 0xFF));
    }

    /// <summary>The caption bar stays dark whatever the theme, and takes a breath of its colour.</summary>
    private static LinearGradientBrush Captions(Theme theme)
    {
        var tint = theme.Dark ? theme.First : Color.FromRgb(0x3A, 0x40, 0x60);
        var top = Theme.Blend(Color.FromRgb(0x1A, 0x1C, 0x28), tint, 0.14);
        var bottom = Theme.Blend(Color.FromRgb(0x0E, 0x10, 0x18), tint, 0.05);
        var brush = new LinearGradientBrush(Color.FromArgb(0xDB, top.R, top.G, top.B), Color.FromArgb(0xEB, bottom.R, bottom.G, bottom.B), 90);
        brush.Freeze();
        return brush;
    }

    /// <summary>With high contrast on, the look gives way to the colours the person chose.</summary>
    private static IEnumerable<(string Key, Brush Brush)> Contrast() =>
    [
        (Aurora, SystemColors.WindowBrush), (Glass, SystemColors.WindowBrush), (GlassHover, SystemColors.ControlBrush),
        (GlassEdge, SystemColors.WindowTextBrush), (CaptionGlass, System.Windows.Media.Brushes.Black),
        (Me, SystemColors.WindowTextBrush), (Them, SystemColors.HotTrackBrush),
        ("CardBackgroundFillColorDefaultBrush", SystemColors.WindowBrush),
        ("CardBackgroundFillColorSecondaryBrush", SystemColors.ControlBrush),
        ("CardStrokeColorDefaultBrush", SystemColors.WindowTextBrush),
    ];

    public static SolidColorBrush Solid(uint argb)
    {
        var brush = new SolidColorBrush(From(argb));
        brush.Freeze();
        return brush;
    }

    private static SolidColorBrush Solid(Color colour, byte alpha)
    {
        var brush = new SolidColorBrush(Color.FromArgb(alpha, colour.R, colour.G, colour.B));
        brush.Freeze();
        return brush;
    }

    public static LinearGradientBrush Down(uint top, uint bottom) => Gradient(top, bottom, new Point(0, 1));

    private static LinearGradientBrush Gradient(uint from, uint to, Point end)
    {
        var brush = new LinearGradientBrush(From(from), From(to), new Point(0, 0), end);
        brush.Freeze();
        return brush;
    }

    private static Color From(uint argb) => Color.FromArgb((byte)(argb >> 24), (byte)(argb >> 16), (byte)(argb >> 8), (byte)argb);

    /// <summary>Where the three glows stand: top left, right, and under the bottom edge.</summary>
    private static readonly (double X, double Y, double Radius)[] Places = [(0.05, 0.0, 0.85), (1.0, 0.25, 0.75), (0.75, 1.05, 0.7)];

    /// <summary>
    /// The background, painted once into a small picture that is stretched over the
    /// window. Drawn live, its three gradients are worked out again for every frame
    /// in which anything over them moves: twice the processor time of a plain
    /// colour, measured, where the picture costs the same as one.
    /// </summary>
    public static ImageBrush Paint(Theme theme, int side = 512)
    {
        var square = new RectangleGeometry(new Rect(0, 0, 1, 1));
        var layers = new DrawingGroup();
        layers.Children.Add(new GeometryDrawing(Solid(theme.Ground, 0xFF), null, square));
        foreach (var (glow, place) in theme.Glows.Zip(Places))
        {
            var (colour, strength) = glow;
            var centre = new Point(place.X, place.Y);
            var light = new RadialGradientBrush(Color.FromArgb(strength, colour.R, colour.G, colour.B), Color.FromArgb(0, colour.R, colour.G, colour.B))
            {
                Center = centre, GradientOrigin = centre, RadiusX = place.Radius, RadiusY = place.Radius,
            };
            layers.Children.Add(new GeometryDrawing(light, null, square));
        }
        var painting = new DrawingVisual();
        using (var canvas = painting.RenderOpen())
        {
            canvas.PushTransform(new ScaleTransform(side, side));
            canvas.DrawDrawing(layers);
        }
        var picture = new System.Windows.Media.Imaging.RenderTargetBitmap(side, side, 96, 96, PixelFormats.Pbgra32);
        picture.Render(painting);
        picture.Freeze();
        var brush = new ImageBrush(picture) { Stretch = Stretch.Fill };
        brush.Freeze();
        return brush;
    }
}
