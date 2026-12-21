using System.Runtime.InteropServices;
using Amanu.App;
using NAudio.Wave;
using Xunit;

namespace Amanu.Live.Tests;

public sealed class CallTrackSourceTests
{
    [Fact]
    public void A_call_on_the_default_device_stays_with_the_device()
    {
        var source = new CallTrackSource();
        for (var at = 0L; at < 60_000; at += 10)
        {
            // The same speech in both streams, the device's 30 ms late, with pauses.
            var talking = at % 3000 < 2000;
            Assert.False(source.App(talking && at >= 30, at, 10));
            Assert.True(source.Device(talking, at));
        }
        Assert.False(source.UsesApp);
    }

    [Fact]
    public void A_call_on_another_device_is_taken_from_the_app_and_stays_there()
    {
        // Slack's own sound plays on the default device now and then; the voices do not.
        var source = new CallTrackSource();
        Assert.True(source.Device(true, 0));
        var taken = 0;
        for (var at = 1000L; at < 3000; at += 10)
            if (source.App(true, at, 10)) taken++;
        Assert.InRange(taken, 165, 175);      // all but the first 300 ms of two seconds
        Assert.False(source.Device(true, 3000));
        Assert.True(source.App(false, 3010, 10));
    }

    [Fact]
    public void A_device_that_goes_away_leaves_the_app()
    {
        var source = new CallTrackSource();
        Assert.True(source.Device(true, 0));
        source.DeviceLost();
        Assert.True(source.App(true, 10, 10));
    }

    [Fact]
    public void Five_minutes_with_only_short_sounds_warn_once()
    {
        var watch = new SilentCallWatch();
        watch.Heard(3000);
        Assert.False(watch.Due(SilentCallWatch.BlockMs - 1, false));
        Assert.True(watch.Due(SilentCallWatch.BlockMs, false));
        Assert.False(watch.Due(SilentCallWatch.BlockMs * 3, false));
    }

    [Fact]
    public void A_call_with_voices_and_a_pause_do_not_warn()
    {
        var watch = new SilentCallWatch();
        watch.Heard(60_000);
        Assert.False(watch.Due(SilentCallWatch.BlockMs, false));
        Assert.False(watch.Due(SilentCallWatch.BlockMs * 2, true));
        Assert.False(watch.Due(SilentCallWatch.BlockMs * 3 - 1, false));
    }

    [Fact]
    public void Dither_is_no_sound_and_speech_is()
    {
        var format = WaveFormat.CreateIeeeFloatWaveFormat(48_000, 2);
        Assert.False(PacketLevel.HasSound(MemoryMarshal.AsBytes<float>(new[] { 0f, 0.00005f, -0.0001f }), format));
        Assert.True(PacketLevel.HasSound(MemoryMarshal.AsBytes<float>(new[] { 0f, -0.02f }), format));
        Assert.True(PacketLevel.HasSound(MemoryMarshal.AsBytes<short>(new short[] { 0, 500 }), new WaveFormat(48_000, 16, 2)));
        Assert.Equal(10, PacketLevel.Milliseconds(480 * 8, format), 3);
    }
}
