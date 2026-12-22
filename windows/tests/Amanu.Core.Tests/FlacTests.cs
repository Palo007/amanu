using Amanu.Core.Processing;
using Xunit;

namespace Amanu.Core.Tests;

public sealed class FlacTests
{
    private static short[] Signal(int length, int seed)
    {
        var random = new Random(seed);
        var samples = new short[length];
        for (var index = 0; index < length; index++)
        {
            // Speech-like: a few tones, noise, a loud burst at full scale, and a stretch of silence.
            var value = 6000 * Math.Sin(index * 0.03) + 2500 * Math.Sin(index * 0.41) + random.Next(-300, 300);
            if (index % 20000 is > 5000 and < 5200) value = random.Next(short.MinValue, short.MaxValue + 1);
            if (index % 20000 is > 9000 and < 13000) value = 0;
            samples[index] = (short)Math.Clamp(value, short.MinValue, short.MaxValue);
        }
        return samples;
    }

    private static short[] RoundTrip(short[] samples, out long size)
    {
        var path = Path.GetTempFileName();
        try
        {
            using (var file = new FileStream(path, FileMode.Create, FileAccess.ReadWrite))
            using (var writer = new FlacWriter(file, 16_000))
            {
                // Odd pieces, so blocks are filled across calls.
                for (var start = 0; start < samples.Length; start += 1000)
                    writer.Write(samples.AsSpan(start, Math.Min(1000, samples.Length - start)));
            }
            size = new FileInfo(path).Length;
            var info = FlacReader.ReadInfo(path);
            Assert.Equal(16_000, info.SampleRate);
            Assert.Equal(samples.Length, info.TotalSamples);
            var decoded = new List<short>();
            Assert.Equal(samples.Length, FlacReader.Read(path, piece => decoded.AddRange(piece.ToArray())));
            return decoded.ToArray();
        }
        finally { File.Delete(path); }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(3)]
    [InlineData(4096)]
    [InlineData(4097)]
    [InlineData(70_001)]
    public void Every_sample_comes_back_exactly(int length)
    {
        var samples = Signal(length, length);
        Assert.Equal(samples, RoundTrip(samples, out _));
    }

    [Fact]
    public void Extremes_and_steps_survive_the_predictors()
    {
        var samples = new short[9000];
        for (var index = 0; index < samples.Length; index++)
            samples[index] = (index / 7 % 2 == 0) ? short.MaxValue : short.MinValue;
        Assert.Equal(samples, RoundTrip(samples, out _));
    }

    [Fact]
    public void Smooth_audio_is_much_smaller_than_the_wav()
    {
        var samples = new short[160_000];
        for (var index = 0; index < samples.Length; index++) samples[index] = (short)(8000 * Math.Sin(index * 0.05));
        RoundTrip(samples, out var size);
        Assert.True(size < samples.Length * 2 / 3, $"{size} bytes");
    }
}
