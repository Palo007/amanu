using System.IO;
using System.Text.Json;
using System.Windows;

namespace Amanu.App;

/// <summary>
/// Where the caption bar stands and how it looks, kept in captions.json beside
/// the config. It is the state of one window on one computer, changed by dragging
/// it, so it is not a setting in config.json.
/// </summary>
internal sealed record CaptionLayout
{
    public const double DefaultWidth = 820;
    public const double MinWidth = 420;
    public const double MaxWidth = 1600;
    public const double MinFont = 14;
    public const double MaxFont = 34;
    /// <summary>The gap between the bar and the taskbar.</summary>
    public const double Gap = 12;

    /// <summary>The middle and the bottom edge of the bar on the desktop; null until it is moved, which means bottom centre.</summary>
    public double? Center { get; init; }
    public double? Bottom { get; init; }
    public double Width { get; init; } = DefaultWidth;
    public double FontSize { get; init; } = 19;
    public bool Expanded { get; init; }
    /// <summary>Keeps the bar out of screen sharing and screenshots: a caption is for the person reading it.</summary>
    public bool Private { get; init; } = true;

    /// <summary>
    /// The bar's place now. A bar left on a screen that has since been unplugged
    /// comes back to the bottom centre of the main one.
    /// </summary>
    public (double Center, double Bottom, double Width) Place(Rect workArea, Rect desktop)
    {
        var width = Math.Clamp(Width, MinWidth, Math.Max(MinWidth, Math.Min(MaxWidth, workArea.Width - 2 * Gap)));
        if (Center is { } center && Bottom is { } bottom
            && center >= desktop.Left + 40 && center <= desktop.Right - 40
            && bottom >= desktop.Top + 60 && bottom <= desktop.Bottom)
            return (center, bottom, width);
        return (workArea.Left + workArea.Width / 2, workArea.Bottom - Gap, width);
    }

    public static CaptionLayout Load(string path)
    {
        try
        {
            var read = JsonSerializer.Deserialize<CaptionLayout>(File.ReadAllText(path)) ?? new();
            return read with { FontSize = Math.Clamp(read.FontSize, MinFont, MaxFont) };
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
        {
            return new();
        }
    }

    public void Save(string path)
    {
        // Losing where a window stood is not worth a message in the middle of a meeting.
        try { File.WriteAllText(path, JsonSerializer.Serialize(this)); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
    }
}
