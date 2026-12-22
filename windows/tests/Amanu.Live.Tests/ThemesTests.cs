using System.Windows.Media;
using System.Windows.Media.Imaging;
using Amanu.App;
using Amanu.Core.Configuration;
using Xunit;

namespace Amanu.Live.Tests;

public sealed class ThemesTests
{
    public static TheoryData<string, bool, string[]> Looks()
    {
        var looks = new TheoryData<string, bool, string[]>();
        foreach (var theme in Theme.Ready) looks.Add(theme.Id, false, []);
        // The worst a person can mix: words must stay readable on all of it.
        foreach (var light in new[] { false, true })
            foreach (var colours in new[] { new[] { "#FFFF00", "#FFFFFF", "#00FF00" }, ["#000000", "#0000FF", "#FF0000"], ["#FFFFFF", "#FFFFFF", "#FFFFFF"], ["#000000", "#000000", "#000000"] })
                looks.Add("custom", light, colours);
        return looks;
    }

    [Theory, MemberData(nameof(Looks))]
    public void Words_can_be_read_on_every_spot_of_every_background(string id, bool light, string[] colours)
    {
        var theme = Theme.From(new AppearanceSettings { Theme = id, Colors = [.. colours], CustomLight = light }, systemIsDark: true);
        var picture = (BitmapSource)Look.Paint(theme, 64).ImageSource;
        var pixels = new byte[64 * 64 * 4];
        picture.CopyPixels(pixels, 64 * 4, 0);
        var words = theme.Dark ? Colors.White : Color.FromRgb(0x1B, 0x1B, 0x1B);
        for (var index = 0; index < pixels.Length; index += 4)
        {
            var spot = Color.FromRgb(pixels[index + 2], pixels[index + 1], pixels[index]);
            var glass = Theme.Blend(spot, Colors.White, theme.Dark ? 0.07 : 0.65);
            Assert.True(Theme.Contrast(words, theme.Dark ? glass : spot) >= 7, $"{id} {string.Join(",", colours)}: {Theme.Hex(spot)}");
        }
        if (theme.Accent is { } accent) Assert.True(Theme.Contrast(accent, theme.Dark ? Theme.Blend(theme.Ground, Colors.White, 0.07) : Colors.White) >= 4.5, $"{id} accent");
    }

    [Fact]
    public void Every_theme_in_the_settings_has_a_look_and_a_name()
    {
        Assert.Equal(AppearanceSettings.Themes.Except(["auto", "custom"]), Theme.Ready.Select(theme => theme.Id));
        Assert.Equal(AppearanceSettings.Themes.Count, AppearanceSettings.Themes.Select(Theme.NameOf).Distinct().Count());
    }

    [Fact]
    public void Automatic_follows_windows_and_a_chosen_theme_does_not()
    {
        Assert.Same(Theme.Aurora, Theme.From(new AppearanceSettings(), systemIsDark: true));
        Assert.Same(Theme.Daylight, Theme.From(new AppearanceSettings(), systemIsDark: false));
        Assert.Equal("dusk", Theme.From(new AppearanceSettings { Theme = "dusk" }, systemIsDark: false).Id);
    }

    [Fact]
    public void Colors_that_are_not_colors_fall_back_one_by_one()
    {
        var colours = Theme.Colors(new AppearanceSettings { Colors = ["#102030", "blue-ish"] });
        Assert.Equal([Color.FromRgb(0x10, 0x20, 0x30), Theme.Aurora.Second, Theme.Aurora.Third], colours);
    }

    [Theory]
    [InlineData("""{"appearance":{"theme":"dusk","colors":null}}""")]
    [InlineData("""{"appearance":{"theme":"custom","colors":null}}""")]
    [InlineData("""{"appearance":{"theme":"no-such","colors":[]}}""")]
    [InlineData("""{"appearance":{"theme":"custom","colors":[null,"#12"]}}""")]
    [InlineData("""{"appearance":null}""")]
    public void A_damaged_settings_file_still_gives_a_look(string text)
    {
        var folder = Directory.CreateTempSubdirectory("amanu-themes-").FullName;
        try
        {
            var path = Path.Combine(folder, "config.json");
            File.WriteAllText(path, text);
            Assert.NotNull(Theme.From(new AppSettingsStore(path, folder).Load().Settings.Appearance, systemIsDark: true));
        }
        finally { Directory.Delete(folder, true); }
    }

    [Theory]
    [InlineData("#FF0000"), InlineData("#12A5C3"), InlineData("#808080"), InlineData("#000000"), InlineData("#7E3AA6")]
    public void A_color_survives_the_sliders(string code)
    {
        var (hue, saturation, value) = Theme.ToHsv(Theme.TryParse(code)!.Value);
        Assert.Equal(code, Theme.Hex(Theme.FromHsv(hue, saturation, value)));
    }
}
