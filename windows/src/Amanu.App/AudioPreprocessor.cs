using System.IO;
using Amanu.Core.Processing;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace Amanu.App;

public static class AudioPreprocessor
{
    public sealed record ContextChunk(string Path, long OffsetMs, long StartMs, long EndMs, SilenceSkip.TimeMap? Map = null);

    /// <summary>Bound Parakeet's attention memory while retaining context on each side of a cut.</summary>
    /// <param name="keep">
    /// Block ranges to keep (<see cref="MeasureSpeechBlocks"/>), or null for all audio. A chunk
    /// is written without the audio outside them, with a <see cref="ContextChunk.Map"/> from
    /// its own time back to the track; a chunk with nothing to keep is not written.
    /// </param>
    public static IReadOnlyList<ContextChunk> SplitWithContext(string wave, string directory, int seconds, int contextSeconds,
        IReadOnlyList<(int From, int To)>? keep = null, IReadOnlyList<int>? cutBlocks = null)
    {
        if (seconds <= 0 || contextSeconds < 0) throw new ArgumentOutOfRangeException(nameof(seconds));
        using var reader = new WaveFileReader(wave);
        var format = reader.WaveFormat;
        var coreBytes = checked(format.AverageBytesPerSecond * seconds);
        var contextBytes = checked(format.AverageBytesPerSecond * contextSeconds);
        var buffer = new byte[checked(coreBytes + 2 * contextBytes)];
        var result = new List<ContextChunk>();
        var blockBytes = (long)format.AverageBytesPerSecond / 10;
        // Core spans: the fixed grid, or the pause cuts (each at most `seconds` long).
        var cores = new List<(long Start, long End)>();
        if (cutBlocks is { Count: > 0 })
        {
            long previous = 0;
            foreach (var block in cutBlocks)
            {
                var at = Math.Min(reader.Length, Math.Min(previous + coreBytes, (long)block * blockBytes));
                if (at <= previous) continue;
                cores.Add((previous, at));
                previous = at;
            }
            if (previous < reader.Length) cores.Add((previous, reader.Length));
        }
        else
            for (long at = 0; at < reader.Length; at += coreBytes) cores.Add((at, Math.Min(reader.Length, at + coreBytes)));
        foreach (var (start, end) in cores)
        {
            var from = Math.Max(0, start - contextBytes);
            var through = Math.Min(reader.Length, end + contextBytes);
            var path = Path.Combine(directory, $"context-{result.Count:0000}.wav");
            var bytesPerBlock = (long)format.AverageBytesPerSecond / 10;
            var offsetMs = from * 1000 / format.AverageBytesPerSecond;
            SilenceSkip.TimeMap? map = null;
            (long From, long Through)[] ranges = [(from, through)];
            if (keep is not null)
            {
                var local = keep
                    .Select(span => (From: Math.Max(from, span.From * bytesPerBlock), To: Math.Min(through, span.To * bytesPerBlock)))
                    .Where(span => span.To > span.From)
                    .ToArray();
                if (local.Length == 0) continue;
                if (!(local.Length == 1 && local[0].From == from && local[0].To == through))
                {
                    ranges = local.Select(span => (span.From, span.To)).ToArray();
                    map = new SilenceSkip.TimeMap(
                        ranges.Select(span => ((int)((span.From - from) / bytesPerBlock), (int)((span.Through - from + bytesPerBlock - 1) / bytesPerBlock))).ToArray(),
                        100);
                }
            }
            using (var writer = new WaveFileWriter(path, format))
            {
                foreach (var (rangeFrom, rangeThrough) in ranges)
                {
                    reader.Position = rangeFrom;
                    var remaining = rangeThrough - rangeFrom;
                    while (remaining > 0)
                    {
                        var read = reader.Read(buffer, 0, (int)Math.Min(buffer.Length, remaining));
                        if (read == 0) throw new EndOfStreamException("Audio ended before its declared length.");
                        writer.Write(buffer, 0, read);
                        remaining -= read;
                    }
                }
            }
            result.Add(new ContextChunk(path, offsetMs, start * 1000 / format.AverageBytesPerSecond,
                end * 1000 / format.AverageBytesPerSecond, map));
        }
        return result;
    }

    /// <summary>
    /// Roadmap step 6. Measures a 16-bit mono 16 kHz track and returns the block
    /// ranges (100 ms each) to keep, or null when nothing can be left out.
    /// </summary>
    public static IReadOnlyList<(int From, int To)>? MeasureSpeechBlocks(string wave)
    {
        var blocks = MeasureBlocks(wave);
        if (blocks is null) return null;
        var keep = SilenceSkip.KeepBlocks(blocks);
        return keep.Count == 1 && keep[0].From == 0 && keep[0].To >= blocks.Length ? null : keep;
    }

    /// <summary>Mean square of each 100 ms block of a 16-bit mono 16 kHz track, or null for another format.</summary>
    public static double[]? MeasureBlocks(string wave)
    {
        var meter = new SpeechLevels.Meter();
        using (var reader = new WaveFileReader(wave))
        {
            if (reader.WaveFormat.Encoding != WaveFormatEncoding.Pcm || reader.WaveFormat.BitsPerSample != 16
                || reader.WaveFormat.Channels != 1 || reader.WaveFormat.SampleRate != SpeechLevels.SampleRate)
                return null;
            var bytes = new byte[SpeechLevels.BlockSamples * 20];
            var floats = new float[bytes.Length / 2];
            int read;
            while ((read = reader.Read(bytes, 0, bytes.Length)) > 0)
            {
                var count = read / 2;
                for (var index = 0; index < count; index++) floats[index] = BitConverter.ToInt16(bytes, index * 2) / 32768f;
                meter.Add(floats.AsSpan(0, count));
            }
        }
        return meter.Finish();
    }

    public static int DurationSeconds(string source)
    {
        try
        {
            using var reader = new AudioFileReader(source);
            return Math.Max(0, (int)Math.Round(reader.TotalTime.TotalSeconds));
        }
        catch (Exception exception) when (exception is IOException or InvalidDataException or FormatException or System.Runtime.InteropServices.COMException)
        {
            return 0;
        }
    }

    /// <summary>
    /// Whether a track delivered anything. A device that never produced a buffer
    /// leaves a WAV with a header and no samples; that side is silent, and the
    /// session goes on with the other one.
    /// </summary>
    public static bool HasSamples(string? path)
    {
        if (path is null || !File.Exists(path) || new FileInfo(path).Length <= 64) return false;
        try
        {
            using var reader = new WaveFileReader(path);
            return reader.Length > reader.WaveFormat.BlockAlign * 160;
        }
        catch (Exception exception) when (exception is IOException or InvalidDataException or FormatException)
        {
            // A track whose header was never finished — Amanu killed mid-recording —
            // still has its samples; the readers downstream repair what they can.
            return new FileInfo(path).Length > 1024;
        }
    }

    /// <summary>
    /// Makes a WAV whose writer never finished — Amanu killed or the power cut
    /// mid-meeting — say how long it really is, so the samples after the last
    /// header update are not lost to every reader.
    /// </summary>
    public static void RepairHeader(string path)
    {
        if (!File.Exists(path)) return;
        using var stream = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        using var reader = new BinaryReader(stream);
        using var writer = new BinaryWriter(stream);
        if (stream.Length < 44 || new string(reader.ReadChars(4)) != "RIFF") return;
        stream.Position = 12;
        var blockAlign = 1;
        while (stream.Position + 8 <= stream.Length)
        {
            var id = new string(reader.ReadChars(4));
            var sizePosition = stream.Position;
            var size = reader.ReadUInt32();
            if (id == "fmt " && size >= 14)
            {
                stream.Position = sizePosition + 4 + 12;
                blockAlign = Math.Max(1, (int)reader.ReadUInt16());
            }
            if (id == "data")
            {
                // Whole frames only: a write cut off mid-frame leaves a tail no reader wants.
                var remaining = Math.Min(uint.MaxValue - 8, stream.Length - (sizePosition + 4));
                var actual = (uint)(remaining - remaining % blockAlign);
                if (actual == size) return;
                stream.Position = sizePosition;
                writer.Write(actual);
                stream.Position = 4;
                writer.Write((uint)Math.Min(uint.MaxValue, stream.Length - 8));
                return;
            }
            stream.Position = sizePosition + 4 + size + (size % 2);
        }
    }

    public static void ConvertToMono16k(string source, string destination)
    {
        using var reader = new AudioFileReader(source);
        WaveFileWriter.CreateWaveFile16(destination, Mono16k(reader));
    }

    /// <summary>
    /// A short 16 kHz mono copy of a track to tell its language by: the whole track
    /// when it is short, else pieces of it spread over its speech (<see cref="SlovakRouting.SampleRanges"/>).
    /// Returns false when the track has no audio to sample.
    /// </summary>
    public static bool WriteLanguageSample(string source, string destination)
    {
        var wave = destination + ".full.wav";
        ConvertToMono16k(source, wave);
        try
        {
            var blocks = MeasureBlocks(wave);
            if (blocks is null || blocks.Length == 0) return false;
            var ranges = SlovakRouting.SampleRanges(SilenceSkip.KeepBlocks(blocks), blocks.Length);
            using var reader = new WaveFileReader(wave);
            using var writer = new WaveFileWriter(destination, reader.WaveFormat);
            var blockBytes = (long)SpeechLevels.BlockSamples * reader.WaveFormat.BlockAlign;
            var buffer = new byte[blockBytes * 50];
            foreach (var (from, to) in ranges)
            {
                reader.Position = from * blockBytes;
                var left = (to - from) * blockBytes;
                int read;
                while (left > 0 && (read = reader.Read(buffer, 0, (int)Math.Min(buffer.Length, left))) > 0)
                {
                    writer.Write(buffer, 0, read);
                    left -= read;
                }
            }
            return true;
        }
        finally
        {
            File.Delete(wave);
        }
    }

    /// <summary>
    /// A 16 kHz track cut into pieces of at most <paramref name="seconds"/>, as
    /// `chunk-0000.wav`, `chunk-0001.wav`… in <paramref name="directory"/>, each with
    /// where it starts and ends in the track.
    /// </summary>
    public static IReadOnlyList<(string Path, long StartMs, long EndMs)> Split(string wave, string directory, int seconds)
    {
        using var reader = new WaveFileReader(wave);
        var format = reader.WaveFormat;
        var bytesPerChunk = format.AverageBytesPerSecond * seconds / format.BlockAlign * format.BlockAlign;
        var buffer = new byte[bytesPerChunk];
        var pieces = new List<(string, long, long)>();
        long bytesBefore = 0;
        int read;
        while ((read = reader.Read(buffer, 0, buffer.Length)) > 0)
        {
            var path = Path.Combine(directory, $"chunk-{pieces.Count:0000}.wav");
            using (var writer = new WaveFileWriter(path, format)) writer.Write(buffer, 0, read);
            var start = bytesBefore * 1000 / format.AverageBytesPerSecond;
            bytesBefore += read;
            pieces.Add((path, start, bytesBefore * 1000 / format.AverageBytesPerSecond));
        }
        return pieces;
    }

    /// <summary>The pieces [From, To) of a 16 kHz mono 16-bit file, in 100 ms blocks, as files beside it.</summary>
    public static IEnumerable<(string Path, long StartMs, long EndMs)> SplitAt(string wave, IReadOnlyList<(int From, int To)> pieces)
    {
        using var reader = new WaveFileReader(wave);
        var blockBytes = (long)SpeechLevels.BlockSamples * reader.WaveFormat.BlockAlign;
        for (var index = 0; index < pieces.Count; index++)
        {
            var (from, to) = pieces[index];
            var bytes = new byte[Math.Min(reader.Length, to * blockBytes) - from * blockBytes];
            reader.Position = from * blockBytes;
            reader.ReadExactly(bytes);
            var path = $"{wave}.{index:000}.wav";
            using (var writer = new WaveFileWriter(path, reader.WaveFormat)) writer.Write(bytes, 0, bytes.Length);
            yield return (path, from * 100L, to * 100L);
        }
    }

    internal static ISampleProvider Mono16k(ISampleProvider samples)
    {
        if (samples.WaveFormat.Channels == 2)
            samples = new StereoToMonoSampleProvider(samples) { LeftVolume = 0.5f, RightVolume = 0.5f };
        else if (samples.WaveFormat.Channels > 2)
        {
            var mono = new MultiplexingSampleProvider([samples], 1);
            mono.ConnectInputToOutput(0, 0);
            samples = mono;
        }
        if (samples.WaveFormat.SampleRate != 16_000)
            samples = new WdlResamplingSampleProvider(samples, 16_000);
        return samples;
    }

    /// <summary>
    /// Mic on the left, the call on the right, each moved by its start offset so
    /// the two line up. Both sides of a stereo call track are kept — mixed to one
    /// channel, never the left alone — and a missing side is silence of the other
    /// side's length rather than a failure.
    /// </summary>
    public static void CreateAlignedStereo16k(
        string? microphone, string? system, int microphoneOffsetMs, int systemOffsetMs, string destination)
    {
        var micMono = destination + ".mic.wav";
        var systemMono = destination + ".system.wav";
        try
        {
            if (microphone is not null) ConvertToMono16k(microphone, micMono);
            if (system is not null) ConvertToMono16k(system, systemMono);
            using var micReader = microphone is null ? null : new AudioFileReader(micMono);
            using var systemReader = system is null ? null : new AudioFileReader(systemMono);
            var format = WaveFormat.CreateIeeeFloatWaveFormat(16_000, 1);
            var minimum = Math.Min(microphone is null ? systemOffsetMs : microphoneOffsetMs, system is null ? microphoneOffsetMs : systemOffsetMs);
            ISampleProvider Side(AudioFileReader? reader, int offset) => reader is null
                ? new SilenceProvider(format).ToSampleProvider().Take((micReader ?? systemReader)!.TotalTime)
                : new OffsetSampleProvider(reader) { DelayBy = TimeSpan.FromMilliseconds(Math.Max(0, offset - minimum)) };
            var stereo = new MultiplexingSampleProvider([Side(micReader, microphoneOffsetMs), Side(systemReader, systemOffsetMs)], 2);
            stereo.ConnectInputToOutput(0, 0);
            stereo.ConnectInputToOutput(1, 1);
            WaveFileWriter.CreateWaveFile16(destination, stereo);
        }
        finally
        {
            File.Delete(micMono);
            File.Delete(systemMono);
        }
    }

    /// <summary>
    /// Which side each diarized voice was on, from where its words were loudest:
    /// the mic channel or the call channel of the aligned stereo file.
    /// </summary>
    public static IReadOnlyDictionary<string, string> SideByEnergy(string alignedStereo, IReadOnlyList<TranscriptSegment> segments)
    {
        const int frameMs = 100;
        var left = new List<double>();
        var right = new List<double>();
        using (var reader = new AudioFileReader(alignedStereo))
        {
            ISampleProvider samples = reader;
            var frame = reader.WaveFormat.SampleRate * reader.WaveFormat.Channels * frameMs / 1000;
            var buffer = new float[frame];
            int read;
            while ((read = samples.Read(buffer.AsSpan(0, frame))) > 0)
            {
                double l = 0, r = 0;
                for (var index = 0; index + 1 < read; index += 2)
                {
                    l += buffer[index] * buffer[index];
                    r += buffer[index + 1] * buffer[index + 1];
                }
                left.Add(l);
                right.Add(r);
            }
        }
        var totals = new Dictionary<string, (double Mic, double Call)>();
        foreach (var segment in segments)
        {
            var from = (int)Math.Clamp(segment.StartMs / frameMs, 0, left.Count);
            var to = (int)Math.Clamp(segment.EndMs / frameMs + 1, from, left.Count);
            double mic = 0, call = 0;
            for (var index = from; index < to; index++)
            {
                mic += left[index];
                call += right[index];
            }
            var key = segment.Speaker ?? "";
            var current = totals.GetValueOrDefault(key);
            totals[key] = (current.Mic + mic, current.Call + call);
        }
        return totals.ToDictionary(pair => pair.Key,
            pair => pair.Value.Mic > pair.Value.Call ? SpeakerLabels.Me : SpeakerLabels.Them);
    }

    /// <summary>A stereo file's two channels as two mono WAVs.</summary>
    public static void SplitStereo(string source, string left, string right)
    {
        foreach (var (channel, destination) in new[] { (0, left), (1, right) })
        {
            using var reader = new AudioFileReader(source);
            var mono = new MultiplexingSampleProvider([reader], 1);
            mono.ConnectInputToOutput(Math.Min(channel, reader.WaveFormat.Channels - 1), 0);
            WaveFileWriter.CreateWaveFile16(destination, mono);
        }
    }

    public static IReadOnlyList<(string Path, double OffsetSeconds)> SplitWav(string source, string directory, int minutes = 10)
    {
        Directory.CreateDirectory(directory);
        using var reader = new WaveFileReader(source);
        var bytesPerChunk = (long)reader.WaveFormat.AverageBytesPerSecond * minutes * 60;
        bytesPerChunk -= bytesPerChunk % reader.WaveFormat.BlockAlign;
        var parts = new List<(string, double)>();
        var buffer = new byte[reader.WaveFormat.AverageBytesPerSecond];
        var index = 0;
        while (reader.Position < reader.Length)
        {
            var path = Path.Combine(directory, $"part-{index:000}.wav");
            var offset = (double)reader.Position / reader.WaveFormat.AverageBytesPerSecond;
            using var writer = new WaveFileWriter(path, reader.WaveFormat);
            long written = 0;
            while (written < bytesPerChunk)
            {
                var wanted = (int)Math.Min(buffer.Length, bytesPerChunk - written);
                var read = reader.Read(buffer, 0, wanted);
                if (read == 0) break;
                writer.Write(buffer, 0, read);
                written += read;
            }
            parts.Add((path, offset));
            index++;
        }
        return parts;
    }

    /// <summary>
    /// AAC at 48 kHz: Windows' own AAC encoder takes only 44.1 and 48 kHz input,
    /// and refuses the 16 kHz the transcription files are made at.
    /// </summary>
    public static void EncodeAac(string wavePath, string destination)
    {
        using var reader = new WaveFileReader(wavePath);
        var resampled = new WdlResamplingSampleProvider(reader.ToSampleProvider(), 48_000);
        MediaFoundationEncoder.EncodeToAac(new SampleToWaveProvider16(resampled), destination, 128_000);
    }
}
