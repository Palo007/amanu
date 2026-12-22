using System.Globalization;
using Amanu.Core.Configuration;
using static Amanu.Core.Localization.Localized;
using Color = System.Windows.Media.Color;

namespace Amanu.App;

/// <summary>
/// One look: whether its words are light or dark, the colour of the ground, and
/// the three glows mixed over it. Every theme is the same glass; only these differ.
/// </summary>
/// <param name="Accent">The colour of switches and selected things; null leaves the one chosen in Windows.</param>
internal sealed record Theme(string Id, bool Dark, Color Ground, Color First, Color Second, Color Third, Color? Accent = null)
{
    // The first glow is the strongest and the last the faintest; dark ground takes more colour than light.
    private static readonly byte[] DarkStrength = [0x8C, 0x5C, 0x40];
    private static readonly byte[] LightStrength = [0x66, 0x5C, 0x4D];
    private static readonly Color White = Color.FromRgb(255, 255, 255);
    private static readonly Color Ink = Color.FromRgb(0x1B, 0x1B, 0x1B);
    /// <summary>What the main words must keep against the brightest spot; the grey ones then stay above 4.5.</summary>
    internal const double Readable = 8;

    public static readonly Theme Daylight = Of("light", false, 0xF3F4FB, 0xB9AEFF, 0xA6E3F0, 0xFFC4D6);
    public static readonly Theme Aurora = Of("dark", true, 0x0F111A, 0x5B4BE0, 0x1C8CA8, 0xB0407A);

    public static readonly IReadOnlyList<Theme> Ready =
    [
        Daylight, Aurora,
        Of("dusk", true, 0x1A1020, 0x7E3AA6, 0xC45A3A, 0xD14B7B, 0xFFA27A),
        Of("ocean", true, 0x07141F, 0x1565C0, 0x0F9C9C, 0x2E4FD0, 0x5CC8F0),
        Of("forest", true, 0x0B1611, 0x1C7F54, 0x6F8C2A, 0x167A8A, 0x7FD6A0),
        Of("graphite", true, 0x131417, 0x566073, 0x3C4A5C, 0x6A5F70, 0xB8C2D6),
        Of("rose", false, 0xFCF2F4, 0xFFA9BE, 0xFFD0A8, 0xD9B8FF, 0xB02E5C),
        Of("mint", false, 0xEFF8F4, 0x9BE3C4, 0xA8DDF5, 0xE4EFA0, 0x0B7457),
    ];

    public IReadOnlyList<(Color Color, byte Strength)> Glows
    {
        get
        {
            var strength = Dark ? DarkStrength : LightStrength;
            return [(First, strength[0]), (Second, strength[1]), (Third, strength[2])];
        }
    }

    public static string NameOf(string id) => id switch
    {
        "auto" => T("Like Windows", "Как в Windows"),
        "light" => T("Daylight", "День"),
        "dark" => T("Aurora", "Сияние"),
        "dusk" => T("Dusk", "Сумерки"),
        "ocean" => T("Ocean", "Океан"),
        "forest" => T("Forest", "Лес"),
        "graphite" => T("Graphite", "Графит"),
        "rose" => T("Rose", "Роза"),
        "mint" => T("Mint", "Мята"),
        _ => T("My colors", "Мои цвета"),
    };

    public static Theme From(AppearanceSettings settings, bool systemIsDark) => settings.Theme switch
    {
        "custom" => Mix(settings),
        "auto" => systemIsDark ? Aurora : Daylight,
        var id => Ready.FirstOrDefault(theme => theme.Id == id) ?? (systemIsDark ? Aurora : Daylight),
    };

    /// <summary>
    /// A theme from the person's own three colours. A colour that would swallow the
    /// words over it is dimmed, or paled on a light ground, only as far as it must.
    /// </summary>
    public static Theme Mix(AppearanceSettings settings)
    {
        var dark = !settings.CustomLight;
        var chosen = Colors(settings);
        var middle = Blend(Blend(chosen[0], chosen[1], 0.5), chosen[2], 0.33);
        var ground = dark ? Blend(Color.FromRgb(0x0D, 0x0E, 0x13), middle, 0.07) : Blend(Color.FromRgb(0xFA, 0xFA, 0xFC), middle, 0.05);
        var strength = dark ? DarkStrength : LightStrength;
        var fitted = chosen.Select((colour, index) => Fit(colour, ground, strength[index], dark)).ToArray();
        return new Theme("custom", dark, ground, fitted[0], fitted[1], fitted[2], Visible(chosen[0], dark));
    }

    /// <summary>The person's three colours, or Aurora's where they chose none or wrote something that is not one.</summary>
    public static Color[] Colors(AppearanceSettings settings)
    {
        Color[] fallback = [Aurora.First, Aurora.Second, Aurora.Third];
        return [.. fallback.Select((colour, index) => settings.Colors.Count > index && TryParse(settings.Colors[index]) is { } own ? own : colour)];
    }

    private static Color Fit(Color colour, Color ground, byte strength, bool dark)
    {
        var words = dark ? White : Ink;
        for (var step = 0; step < 40; step++)
        {
            var spot = Blend(ground, colour, strength / 255.0);
            // The glass over the glow lightens it a little more.
            if (Contrast(words, dark ? Blend(spot, White, 0.07) : spot) >= Readable) break;
            colour = Blend(colour, dark ? Color.FromRgb(0, 0, 0) : White, 0.08);
        }
        return colour;
    }

    /// <summary>The first colour as an accent: bright enough on dark glass, deep enough on light.</summary>
    private static Color Visible(Color colour, bool dark)
    {
        for (var step = 0; step < 40 && Contrast(colour, dark ? Color.FromRgb(0x1C, 0x1E, 0x28) : White) < 5; step++)
            colour = Blend(colour, dark ? White : Color.FromRgb(0, 0, 0), 0.08);
        return colour;
    }

    public static Color? TryParse(string? text)
    {
        var digits = text?.Trim().TrimStart('#') ?? "";
        return digits.Length == 6 && uint.TryParse(digits, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var rgb) ? Rgb(rgb) : null;
    }

    public static string Hex(Color colour) => $"#{colour.R:X2}{colour.G:X2}{colour.B:X2}";

    public static Color Blend(Color under, Color over, double share) => Color.FromRgb(
        (byte)Math.Round(under.R + (over.R - under.R) * share),
        (byte)Math.Round(under.G + (over.G - under.G) * share),
        (byte)Math.Round(under.B + (over.B - under.B) * share));

    /// <summary>WCAG's contrast ratio, from 1 to 21.</summary>
    public static double Contrast(Color one, Color other)
    {
        var (a, b) = (Light(one), Light(other));
        return (Math.Max(a, b) + 0.05) / (Math.Min(a, b) + 0.05);
    }

    private static double Light(Color colour)
    {
        static double Linear(byte part) => part / 255.0 is var share && share <= 0.03928 ? share / 12.92 : Math.Pow((share + 0.055) / 1.055, 2.4);
        return 0.2126 * Linear(colour.R) + 0.7152 * Linear(colour.G) + 0.0722 * Linear(colour.B);
    }

    /// <summary>Hue in degrees, saturation and value from 0 to 1.</summary>
    public static (double Hue, double Saturation, double Value) ToHsv(Color colour)
    {
        double r = colour.R / 255.0, g = colour.G / 255.0, b = colour.B / 255.0;
        var top = Math.Max(r, Math.Max(g, b));
        var span = top - Math.Min(r, Math.Min(g, b));
        var hue = span == 0 ? 0 : top == r ? 60 * ((g - b) / span) : top == g ? 60 * ((b - r) / span + 2) : 60 * ((r - g) / span + 4);
        return ((hue + 360) % 360, top == 0 ? 0 : span / top, top);
    }

    public static Color FromHsv(double hue, double saturation, double value)
    {
        double Part(double shift)
        {
            var place = (shift + hue / 60) % 6;
            return value * (1 - saturation * Math.Clamp(Math.Min(place, 4 - place), 0, 1));
        }
        return Color.FromRgb((byte)Math.Round(255 * Part(5)), (byte)Math.Round(255 * Part(3)), (byte)Math.Round(255 * Part(1)));
    }

    private static Theme Of(string id, bool dark, uint ground, uint first, uint second, uint third, uint? accent = null) =>
        new(id, dark, Rgb(ground), Rgb(first), Rgb(second), Rgb(third), accent is { } own ? Rgb(own) : null);

    private static Color Rgb(uint rgb) => Color.FromRgb((byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb);
}
