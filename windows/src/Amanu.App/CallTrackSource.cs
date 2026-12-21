using System.Runtime.InteropServices;
using NAudio.Wave;

namespace Amanu.App;

/// <summary>
/// Chooses where the other side of the call comes from when "everything Windows plays" is
/// recorded and the call app is known. Windows gives that sound for one device only, the
/// default one, so a call app that plays on another device (headphones chosen in Slack, a
/// device plugged in later) leaves the track silent for the whole call. The call app's own
/// sound is therefore captured beside it, whatever device it plays on, and takes over once
/// it has sound while the device has none. It never switches back: the app's sound holds
/// the call from then on, wherever it plays.
/// </summary>
internal sealed class CallTrackSource
{
    /// <summary>Both streams carry the same call when it plays on the default device, a few packets apart.</summary>
    internal const long DeviceSilentMs = 500;

    /// <summary>This much sound from the app alone decides; it is also what the track loses at the switch.</summary>
    internal const long AppAloneMs = 300;

    private readonly Lock gate = new();
    private long? lastDeviceSound;
    private double appAlone;
    private bool useApp;

    public bool UsesApp { get { lock (gate) return useApp; } }

    /// <summary>The device went away: the app's own sound is what is left.</summary>
    public void DeviceLost() { lock (gate) useApp = true; }

    /// <summary>A packet of the default device came: true when it belongs in the track.</summary>
    public bool Device(bool sound, long atMs)
    {
        lock (gate)
        {
            if (sound) lastDeviceSound = atMs;
            return !useApp;
        }
    }

    /// <summary>A packet of the call app came: true when it belongs in the track.</summary>
    public bool App(bool sound, long atMs, double lengthMs)
    {
        lock (gate)
        {
            if (useApp || !sound) return useApp;
            if (lastDeviceSound is { } last && atMs - last <= DeviceSilentMs) appAlone = 0;
            else appAlone += lengthMs;
            return useApp = appAlone >= AppAloneMs;
        }
    }
}

/// <summary>
/// Says once per recording that the other side of a call has been silent for five minutes, so
/// that a call recorded without its voices is noticed while it runs and not in the transcript.
/// A few short sounds, such as Slack's own, do not count as the other side.
/// </summary>
internal sealed class SilentCallWatch
{
    internal const long BlockMs = 5 * 60 * 1000;
    internal const double EnoughSoundMs = 10_000;

    private readonly Lock gate = new();
    private long blockStart;
    private double sound;
    private bool said;

    public void Heard(double lengthMs) { lock (gate) sound += lengthMs; }

    /// <summary>Called with the recording's clock; true when the warning is due.</summary>
    public bool Due(long nowMs, bool paused)
    {
        lock (gate)
        {
            if (paused) { blockStart = nowMs; sound = 0; return false; }
            if (said || nowMs - blockStart < BlockMs) return false;
            said = sound < EnoughSoundMs;
            blockStart = nowMs;
            sound = 0;
            return said;
        }
    }
}

internal static class PacketLevel
{
    /// <summary>−60 dBFS: speech is well above it, an idle stream's dither is well below.</summary>
    private const float Threshold = 0.001f;

    public static bool HasSound(ReadOnlySpan<byte> data, WaveFormat format)
    {
        if (format.BitsPerSample == 16)
        {
            foreach (var sample in MemoryMarshal.Cast<byte, short>(data))
                if (Math.Abs((int)sample) > Threshold * 32768) return true;
            return false;
        }
        if (format.BitsPerSample != 32 || format.Encoding == WaveFormatEncoding.Pcm) return data.ContainsAnyExcept((byte)0);
        foreach (var sample in MemoryMarshal.Cast<byte, float>(data))
            if (MathF.Abs(sample) > Threshold) return true;
        return false;
    }

    public static double Milliseconds(int bytes, WaveFormat format) => bytes * 1000.0 / format.AverageBytesPerSecond;
}
