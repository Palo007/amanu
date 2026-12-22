using System.IO;
using System.Windows;
using Amanu.App;
using NAudio.Wave;
using Xunit;

namespace Amanu.Live.Tests;

public sealed class CaptionLayoutTests
{
    private static readonly Rect WorkArea = new(0, 0, 1920, 1040);
    private static readonly Rect Desktop = new(0, 0, 3840, 1080);

    [Fact]
    public void An_unmoved_bar_stands_at_the_bottom_centre_above_the_taskbar()
    {
        var (center, bottom, width) = new CaptionLayout().Place(WorkArea, Desktop);
        Assert.Equal(960, center);
        Assert.Equal(1040 - CaptionLayout.Gap, bottom);
        Assert.Equal(CaptionLayout.DefaultWidth, width);
    }

    [Fact]
    public void A_moved_bar_stays_where_it_was_put_until_that_screen_is_gone()
    {
        var moved = new CaptionLayout { Center = 2900, Bottom = 700 };
        Assert.Equal((2900, 700), (moved.Place(WorkArea, Desktop).Center, moved.Place(WorkArea, Desktop).Bottom));
        var alone = moved.Place(WorkArea, new Rect(0, 0, 1920, 1080));
        Assert.Equal((960, 1040 - CaptionLayout.Gap), (alone.Center, alone.Bottom));
    }

    [Fact]
    public void The_bar_is_never_wider_than_the_screen()
    {
        var width = new CaptionLayout { Width = 5000 }.Place(new Rect(0, 0, 1024, 700), new Rect(0, 0, 1024, 768)).Width;
        Assert.Equal(1024 - 2 * CaptionLayout.Gap, width);
    }

    [Fact]
    public void A_layout_survives_saving_and_a_broken_file_means_the_defaults()
    {
        var path = Path.Combine(Path.GetTempPath(), $"amanu-captions-{Guid.NewGuid():N}.json");
        try
        {
            Assert.Equal(new CaptionLayout(), CaptionLayout.Load(path));
            var layout = new CaptionLayout { Center = 500, Bottom = 600, Width = 700, FontSize = 25, Expanded = true, Private = false };
            layout.Save(path);
            Assert.Equal(layout, CaptionLayout.Load(path));
            File.WriteAllText(path, "{ not json");
            Assert.Equal(new CaptionLayout(), CaptionLayout.Load(path));
            File.WriteAllText(path, """{ "FontSize": 900 }""");
            Assert.Equal(CaptionLayout.MaxFont, CaptionLayout.Load(path).FontSize);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void Captions_are_kept_out_of_screen_sharing_unless_asked() => Assert.True(new CaptionLayout().Private);
}

public sealed class SoundMeterTests
{
    [Fact]
    public void Each_side_keeps_its_own_loudest_sound_until_it_is_read()
    {
        var meter = new SoundMeter();
        meter.Add(true, Floats(0.5f), WaveFormat.CreateIeeeFloatWaveFormat(48_000, 1), silent: false);
        meter.Add(true, Floats(0.01f), WaveFormat.CreateIeeeFloatWaveFormat(48_000, 1), silent: false);
        var (microphone, call) = meter.Take();
        Assert.Equal(1, microphone, 2); // −6 dBFS is the top of the picture.
        Assert.Equal(0, call);
        Assert.Equal((0d, 0d), meter.Take());
    }

    [Fact]
    public void Sixteen_bit_sound_is_measured_like_float_and_a_silent_packet_is_ignored()
    {
        var format = new WaveFormat(48_000, 16, 1);
        var bytes = new byte[8];
        BitConverter.TryWriteBytes(bytes, (short)-3277); // About −20 dBFS.
        Assert.Equal(0.1, SoundMeter.Peak(bytes, format), 3);
        var meter = new SoundMeter();
        meter.Add(false, bytes, format, silent: true);
        Assert.Equal(0, meter.Take().Call);
    }

    private static byte[] Floats(float value) => [.. Enumerable.Repeat(value, 16).SelectMany(BitConverter.GetBytes)];
}
