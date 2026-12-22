using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Media;
using NAudio.Wave;
using Brush = System.Windows.Media.Brush;

namespace Amanu.App;

/// <summary>
/// The loudest sound on each side of the call since it was last asked. The
/// capture threads write it for every packet, so it takes no lock and reads one
/// sample in four, which is plenty for a picture of the level.
/// </summary>
internal sealed class SoundMeter
{
    private const double QuietDb = -54;
    private const double LoudDb = -6;
    private float microphone;
    private float call;

    public void Add(bool fromMicrophone, ReadOnlySpan<byte> data, WaveFormat format, bool silent)
    {
        if (silent) return;
        ref var side = ref fromMicrophone ? ref microphone : ref call;
        var peak = Peak(data, format);
        // Two writers never share a side; losing a race with the reader costs one frame of the picture.
        if (peak > Volatile.Read(ref side)) Volatile.Write(ref side, peak);
    }

    /// <summary>Both sides from 0 (quiet) to 1 (loud), and starts over.</summary>
    public (double Microphone, double Call) Take() =>
        (Scale(Interlocked.Exchange(ref microphone, 0)), Scale(Interlocked.Exchange(ref call, 0)));

    internal static float Peak(ReadOnlySpan<byte> data, WaveFormat format)
    {
        var peak = 0f;
        if (format.BitsPerSample == 16)
        {
            var samples = MemoryMarshal.Cast<byte, short>(data);
            for (var index = 0; index < samples.Length; index += 4) peak = Math.Max(peak, Math.Abs((int)samples[index]) / 32768f);
        }
        else if (format.BitsPerSample == 32 && format.Encoding != WaveFormatEncoding.Pcm)
        {
            var samples = MemoryMarshal.Cast<byte, float>(data);
            for (var index = 0; index < samples.Length; index += 4) peak = Math.Max(peak, MathF.Abs(samples[index]));
        }
        return peak;
    }

    internal static double Scale(float peak) =>
        peak <= 0 ? 0 : Math.Clamp((20 * Math.Log10(peak) - QuietDb) / (LoudDb - QuietDb), 0, 1);
}

/// <summary>
/// The last few seconds of sound as bars: this side's voice above the line, the
/// other side's below. A side that stays flat is one the recording is not
/// hearing, which is worth seeing before the meeting is over.
/// </summary>
internal sealed class SoundWave : FrameworkElement
{
    private const double Pitch = 6;
    private const double BarWidth = 3;
    private const int Capacity = 256;
    private readonly (double Up, double Down)[] bars = new (double, double)[Capacity];
    private int head;

    public static readonly DependencyProperty MeProperty = DependencyProperty.Register(nameof(Me), typeof(Brush), typeof(SoundWave),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));
    public static readonly DependencyProperty ThemProperty = DependencyProperty.Register(nameof(Them), typeof(Brush), typeof(SoundWave),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public SoundWave()
    {
        SetResourceReference(MeProperty, Look.Me);
        SetResourceReference(ThemProperty, Look.Them);
        IsHitTestVisible = false;
    }

    public Brush? Me { get => (Brush?)GetValue(MeProperty); set => SetValue(MeProperty, value); }
    public Brush? Them { get => (Brush?)GetValue(ThemProperty); set => SetValue(ThemProperty, value); }

    public void Push(double up, double down)
    {
        head = (head + 1) % Capacity;
        bars[head] = (up, down);
        InvalidateVisual();
    }

    /// <summary>Flat again. Asked every second while nothing records, so a flat picture is not drawn again.</summary>
    public void Clear()
    {
        if (!Array.Exists(bars, bar => bar != default)) return;
        Array.Clear(bars);
        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext drawing)
    {
        var middle = ActualHeight / 2;
        var reach = middle - 1;
        var count = Math.Min(Capacity, (int)(ActualWidth / Pitch));
        for (var index = 0; index < count; index++)
        {
            var (up, down) = bars[(head - index + Capacity) % Capacity];
            var left = ActualWidth - (index + 1) * Pitch;
            var top = Math.Max(1.5, up * reach);
            var bottom = Math.Max(1.5, down * reach);
            // The past fades towards the left edge.
            drawing.PushOpacity(1 - 0.75 * index / Math.Max(1, count));
            drawing.DrawRoundedRectangle(Me, null, new Rect(left, middle - top - 0.5, BarWidth, top), 1.5, 1.5);
            drawing.DrawRoundedRectangle(Them, null, new Rect(left, middle + 0.5, BarWidth, bottom), 1.5, 1.5);
            drawing.Pop();
        }
    }
}
