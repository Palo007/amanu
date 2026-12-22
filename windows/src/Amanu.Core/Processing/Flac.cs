using System.Buffers.Binary;
using System.Security.Cryptography;

namespace Amanu.Core.Processing;

/// <summary>
/// A FLAC writer for the one track Amanu keeps between passes: the echo-cleaned
/// mic, 16-bit mono. FLAC is lossless, so a later pass hears exactly the samples
/// this one heard, at about a quarter of the size of the WAV. Windows has no FLAC
/// encoder that NAudio can reach, and a dependency for one file format is more to
/// keep in step than the format itself: the writer uses only FLAC's fixed
/// predictors and Rice codes, which is what the reference encoder does at its
/// fastest setting. The files are ordinary FLAC that ffmpeg and soundfile read.
/// </summary>
public sealed class FlacWriter : IDisposable
{
    public const int BlockSize = 4096;
    private const int MaxPartitionOrder = 6;

    private readonly Stream stream;
    private readonly int sampleRate;
    private readonly short[] block = new short[BlockSize];
    private readonly int[] residual = new int[BlockSize];
    private readonly byte[] md5Buffer = new byte[BlockSize * 2];
    private readonly IncrementalHash md5 = IncrementalHash.CreateHash(HashAlgorithmName.MD5);
    private readonly FlacBits.Writer bits = new(BlockSize * 3);
    private int filled;
    private long total;
    private long frameIndex;
    private int minFrame = int.MaxValue;
    private int maxFrame;
    private bool closed;

    public FlacWriter(Stream stream, int sampleRate)
    {
        if (!stream.CanSeek) throw new ArgumentException("The FLAC writer patches its header at the end, so it needs a stream it can seek.", nameof(stream));
        if (sampleRate is <= 0 or >= 1 << 20) throw new ArgumentOutOfRangeException(nameof(sampleRate));
        this.stream = stream;
        this.sampleRate = sampleRate;
        stream.Write("fLaC"u8);
        WriteStreamInfo();
    }

    public void Write(ReadOnlySpan<short> samples)
    {
        while (!samples.IsEmpty)
        {
            var count = Math.Min(samples.Length, BlockSize - filled);
            samples[..count].CopyTo(block.AsSpan(filled));
            filled += count;
            samples = samples[count..];
            if (filled == BlockSize) Flush();
        }
    }

    /// <summary>Writes the last, shorter block and fills in the totals the header was waiting for.</summary>
    public void Dispose()
    {
        if (closed) return;
        closed = true;
        Flush();
        var end = stream.Position;
        stream.Position = 4;
        WriteStreamInfo();
        stream.Position = end;
        stream.Flush();
        md5.Dispose();
    }

    private void WriteStreamInfo()
    {
        var writer = new FlacBits.Writer(64);
        writer.Write(0x80, 8); // the last metadata block, of type STREAMINFO
        writer.Write(34, 24);
        writer.Write(BlockSize, 16);
        writer.Write(BlockSize, 16);
        writer.Write(closed && maxFrame > 0 ? (uint)minFrame : 0, 24);
        writer.Write((uint)maxFrame, 24);
        writer.Write((uint)sampleRate, 20);
        writer.Write(0, 3); // one channel
        writer.Write(15, 5); // 16 bits per sample
        writer.Write((uint)(total >> 32), 4);
        writer.Write((uint)total, 32);
        var header = writer.Bytes.ToArray();
        stream.Write(header);
        stream.Write(closed ? md5.GetCurrentHash() : new byte[16]);
    }

    private void Flush()
    {
        var n = filled;
        if (n == 0) return;
        for (var index = 0; index < n; index++) BinaryPrimitives.WriteInt16LittleEndian(md5Buffer.AsSpan(index * 2), block[index]);
        md5.AppendData(md5Buffer, 0, n * 2);

        bits.Reset();
        bits.Write(0xFFF8, 16); // sync code, fixed block size
        var sizeCode = n == BlockSize ? 12u : 7u; // 12 is 4096; 7 is "16 bits at the end of the header"
        bits.Write(sizeCode, 4);
        bits.Write(RateCode(sampleRate), 4);
        bits.Write(0, 4); // mono
        bits.Write(4, 3); // 16 bits per sample
        bits.Write(0, 1);
        WriteFrameNumber(frameIndex);
        if (sizeCode == 7) bits.Write((uint)(n - 1), 16);
        bits.Write(FlacBits.Crc8(bits.Bytes), 8);
        WriteSubframe(block.AsSpan(0, n));
        bits.AlignToByte();
        bits.Write(FlacBits.Crc16(bits.Bytes), 16);

        var frame = bits.Bytes;
        stream.Write(frame);
        minFrame = Math.Min(minFrame, frame.Length);
        maxFrame = Math.Max(maxFrame, frame.Length);
        total += n;
        frameIndex++;
        filled = 0;
    }

    private static uint RateCode(int rate) => rate switch
    {
        8000 => 4, 16000 => 5, 22050 => 6, 24000 => 7, 32000 => 8, 44100 => 9, 48000 => 10, 96000 => 11,
        _ => 0, // read from STREAMINFO
    };

    /// <summary>FLAC numbers its frames with the UTF-8 scheme, stretched to 36 bits.</summary>
    private void WriteFrameNumber(long value)
    {
        if (value < 0x80)
        {
            bits.Write((uint)value, 8);
            return;
        }
        var length = value < 0x800 ? 2 : value < 0x10000 ? 3 : value < 0x200000 ? 4 : value < 0x4000000 ? 5 : value < 0x80000000 ? 6 : 7;
        var shift = (length - 1) * 6;
        bits.Write((uint)((0xFF00 >> length) & 0xFF) | (uint)(value >> shift), 8);
        for (shift -= 6; shift >= 0; shift -= 6) bits.Write(0x80 | (uint)((value >> shift) & 0x3F), 8);
    }

    private void WriteSubframe(ReadOnlySpan<short> samples)
    {
        var n = samples.Length;
        var constant = true;
        for (var index = 1; index < n && constant; index++) constant = samples[index] == samples[0];
        if (constant)
        {
            bits.Write(0, 8);
            bits.Write((ushort)samples[0], 16);
            return;
        }

        // The predictor with the smallest residual, judged by its sum: the Rice
        // coder spends bits close to in proportion to it.
        var maxOrder = Math.Min(4, n - 1);
        var order = 0;
        var best = long.MaxValue;
        for (var candidate = 0; candidate <= maxOrder; candidate++)
        {
            long sum = 0;
            for (var index = candidate; index < n; index++) sum += Math.Abs(Predict(samples, index, candidate));
            if (sum < best) (best, order) = (sum, candidate);
        }
        for (var index = order; index < n; index++) residual[index] = Predict(samples, index, order);

        var (partitionOrder, cost) = BestPartitions(n, order);
        if (cost + 16L * order >= 16L * n)
        {
            bits.Write(0x02, 8); // verbatim
            foreach (var sample in samples) bits.Write((ushort)sample, 16);
            return;
        }
        bits.Write((uint)(0x08 | order) << 1, 8); // fixed predictor of this order, no wasted bits
        for (var index = 0; index < order; index++) bits.Write((ushort)samples[index], 16);
        bits.Write(0, 2); // Rice codes with 4-bit parameters
        bits.Write((uint)partitionOrder, 4);
        var size = n >> partitionOrder;
        for (var partition = 0; partition < 1 << partitionOrder; partition++)
        {
            var start = partition == 0 ? order : partition * size;
            var end = (partition + 1) * size;
            var k = RiceParameter(start, end).K;
            bits.Write((uint)k, 4);
            for (var index = start; index < end; index++) bits.WriteRice(ZigZag(residual[index]), k);
        }
    }

    private static int Predict(ReadOnlySpan<short> x, int i, int order) => order switch
    {
        0 => x[i],
        1 => x[i] - x[i - 1],
        2 => x[i] - 2 * x[i - 1] + x[i - 2],
        3 => x[i] - 3 * x[i - 1] + 3 * x[i - 2] - x[i - 3],
        _ => x[i] - 4 * x[i - 1] + 6 * x[i - 2] - 4 * x[i - 3] + x[i - 4],
    };

    private static uint ZigZag(int value) => (uint)((value << 1) ^ (value >> 31));

    private (int Order, long Bits) BestPartitions(int n, int order)
    {
        var bestOrder = 0;
        var bestBits = long.MaxValue;
        for (var p = 0; p <= MaxPartitionOrder; p++)
        {
            if (n % (1 << p) != 0 || (n >> p) <= order) break;
            var size = n >> p;
            long cost = 0;
            for (var partition = 0; partition < 1 << p; partition++)
                cost += 4 + RiceParameter(partition == 0 ? order : partition * size, (partition + 1) * size).Bits;
            if (cost < bestBits) (bestBits, bestOrder) = (cost, p);
        }
        return (bestOrder, bestBits);
    }

    /// <summary>The Rice parameter for a run of residuals, with the bits it would take (estimated from their sum).</summary>
    private (int K, long Bits) RiceParameter(int start, int end)
    {
        long sum = 0;
        for (var index = start; index < end; index++) sum += ZigZag(residual[index]);
        long count = end - start;
        var bestK = 0;
        var bestBits = long.MaxValue;
        for (var k = 0; k <= 14; k++)
        {
            var cost = count * (k + 1) + (sum >> k);
            if (cost < bestBits) (bestBits, bestK) = (cost, k);
        }
        return (bestK, bestBits);
    }
}

/// <summary>
/// Reads the FLAC that <see cref="FlacWriter"/> writes: one 16-bit channel and
/// fixed predictors. Every frame's CRC is checked, so a damaged file is an
/// <see cref="InvalidDataException"/> rather than wrong audio.
/// </summary>
public static class FlacReader
{
    public sealed record Info(int SampleRate, long TotalSamples);

    public static Info ReadInfo(string path)
    {
        using var stream = File.OpenRead(path);
        return ReadHeader(new FlacBits.Reader(stream));
    }

    /// <summary>Hands every sample to <paramref name="sink"/> in order and returns how many there were.</summary>
    public static long Read(string path, Action<ReadOnlySpan<short>> sink, CancellationToken cancellationToken = default)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16);
        var reader = new FlacBits.Reader(stream);
        var info = ReadHeader(reader);
        var samples = new int[65536];
        var output = new short[65536];
        long done = 0;
        while (done < info.TotalSamples)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var n = ReadFrame(reader, samples);
            if (done + n > info.TotalSamples) throw new InvalidDataException("The FLAC file has more samples than its header says.");
            for (var index = 0; index < n; index++) output[index] = (short)samples[index];
            sink(output.AsSpan(0, n));
            done += n;
        }
        return done;
    }

    private static Info ReadHeader(FlacBits.Reader reader)
    {
        if (reader.Read(32) != 0x664C6143) throw new InvalidDataException("Not a FLAC file.");
        Info? info = null;
        while (true)
        {
            var last = reader.Read(1) == 1;
            var type = reader.Read(7);
            var length = (int)reader.Read(24);
            if (type == 0)
            {
                reader.Read(32); // block sizes
                reader.Read(24);
                reader.Read(24);
                var rate = (int)reader.Read(20);
                var channels = (int)reader.Read(3) + 1;
                var depth = (int)reader.Read(5) + 1;
                var total = ((long)reader.Read(4) << 32) | reader.Read(32);
                for (var index = 0; index < 16; index++) reader.Read(8);
                if (channels != 1 || depth != 16) throw new InvalidDataException($"Only 16-bit mono FLAC is read here, not {channels} channels of {depth} bits.");
                info = new Info(rate, total);
                for (var index = 34; index < length; index++) reader.Read(8);
            }
            else for (var index = 0; index < length; index++) reader.Read(8);
            if (last) break;
        }
        return info ?? throw new InvalidDataException("The FLAC file has no STREAMINFO block.");
    }

    private static int ReadFrame(FlacBits.Reader reader, int[] samples)
    {
        reader.StartFrame();
        if (reader.Read(15) != 0x7FFC) throw new InvalidDataException("Lost the FLAC frame sync.");
        reader.Read(1); // blocking strategy: either is read the same way here
        var sizeCode = reader.Read(4);
        var rateCode = reader.Read(4);
        if (reader.Read(4) != 0) throw new InvalidDataException("Only mono FLAC is read here.");
        var depthCode = reader.Read(3);
        if (depthCode is not (0 or 4)) throw new InvalidDataException("Only 16-bit FLAC is read here.");
        reader.Read(1);
        // The frame number: as many continuation bytes as the first byte has leading ones, less one.
        var first = reader.Read(8);
        var ones = 0;
        for (var mask = 0x80u; (first & mask) != 0 && mask > 1; mask >>= 1) ones++;
        for (var index = 1; index < ones; index++) reader.Read(8);
        var n = sizeCode switch
        {
            1 => 192,
            >= 2 and <= 5 => 576 << (int)(sizeCode - 2),
            6 => (int)reader.Read(8) + 1,
            7 => (int)reader.Read(16) + 1,
            >= 8 => 256 << (int)(sizeCode - 8),
            _ => throw new InvalidDataException("Reserved FLAC block size."),
        };
        if (n > samples.Length) throw new InvalidDataException("A FLAC block is larger than this reader allows.");
        if (rateCode == 12) reader.Read(8);
        else if (rateCode is 13 or 14) reader.Read(16);
        var crc8 = reader.Crc8;
        if (reader.Read(8) != crc8) throw new InvalidDataException("A FLAC frame header failed its CRC.");

        ReadSubframe(reader, samples.AsSpan(0, n));
        reader.AlignToByte();
        var crc16 = reader.Crc16;
        if (reader.Read(16) != crc16) throw new InvalidDataException("A FLAC frame failed its CRC.");
        return n;
    }

    private static void ReadSubframe(FlacBits.Reader reader, Span<int> output)
    {
        if (reader.Read(1) != 0) throw new InvalidDataException("A FLAC subframe has a bad padding bit.");
        var type = (int)reader.Read(6);
        var wasted = 0;
        if (reader.Read(1) == 1) wasted = (int)reader.ReadUnary() + 1;
        var depth = 16 - wasted;
        var n = output.Length;
        if (type == 0)
        {
            var value = reader.ReadSigned(depth);
            output.Fill(value);
        }
        else if (type == 1)
        {
            for (var index = 0; index < n; index++) output[index] = reader.ReadSigned(depth);
        }
        else if (type is >= 8 and <= 12)
        {
            var order = type - 8;
            if (order > n) throw new InvalidDataException("A FLAC predictor is longer than its block.");
            for (var index = 0; index < order; index++) output[index] = reader.ReadSigned(depth);
            ReadResidual(reader, output, order);
            for (var i = order; i < n; i++)
                output[i] += order switch
                {
                    0 => 0,
                    1 => output[i - 1],
                    2 => 2 * output[i - 1] - output[i - 2],
                    3 => 3 * output[i - 1] - 3 * output[i - 2] + output[i - 3],
                    _ => 4 * output[i - 1] - 6 * output[i - 2] + 4 * output[i - 3] - output[i - 4],
                };
        }
        else throw new InvalidDataException($"FLAC subframe type {type} is not read here.");
        if (wasted > 0) for (var index = 0; index < n; index++) output[index] <<= wasted;
    }

    private static void ReadResidual(FlacBits.Reader reader, Span<int> output, int order)
    {
        var method = reader.Read(2);
        if (method > 1) throw new InvalidDataException("Reserved FLAC residual coding.");
        var parameterBits = method == 0 ? 4 : 5;
        var escape = (1u << parameterBits) - 1;
        var partitionOrder = (int)reader.Read(4);
        var n = output.Length;
        var size = n >> partitionOrder;
        if (size << partitionOrder != n || size < order) throw new InvalidDataException("FLAC residual partitions do not fit the block.");
        for (var partition = 0; partition < 1 << partitionOrder; partition++)
        {
            var start = partition == 0 ? order : partition * size;
            var end = (partition + 1) * size;
            var k = reader.Read(parameterBits);
            if (k == escape)
            {
                var raw = (int)reader.Read(5);
                for (var index = start; index < end; index++) output[index] = raw == 0 ? 0 : reader.ReadSigned(raw);
                continue;
            }
            for (var index = start; index < end; index++)
            {
                var value = (reader.ReadUnary() << (int)k) | reader.Read((int)k);
                output[index] = (int)(value >> 1) ^ -(int)(value & 1);
            }
        }
    }
}

internal static class FlacBits
{
    private static readonly byte[] Crc8Table = BuildCrc8();
    private static readonly ushort[] Crc16Table = BuildCrc16();

    public static uint Crc8(ReadOnlySpan<byte> data)
    {
        byte crc = 0;
        foreach (var value in data) crc = Crc8Table[crc ^ value];
        return crc;
    }

    public static uint Crc16(ReadOnlySpan<byte> data)
    {
        ushort crc = 0;
        foreach (var value in data) crc = (ushort)((crc << 8) ^ Crc16Table[(crc >> 8) ^ value]);
        return crc;
    }

    private static byte[] BuildCrc8()
    {
        var table = new byte[256];
        for (var index = 0; index < 256; index++)
        {
            var crc = index;
            for (var bit = 0; bit < 8; bit++) crc = (crc & 0x80) != 0 ? (crc << 1) ^ 0x07 : crc << 1;
            table[index] = (byte)crc;
        }
        return table;
    }

    private static ushort[] BuildCrc16()
    {
        var table = new ushort[256];
        for (var index = 0; index < 256; index++)
        {
            var crc = index << 8;
            for (var bit = 0; bit < 8; bit++) crc = (crc & 0x8000) != 0 ? (crc << 1) ^ 0x8005 : crc << 1;
            table[index] = (ushort)crc;
        }
        return table;
    }

    /// <summary>Bits written most significant first, into one buffer that a frame reuses.</summary>
    public sealed class Writer(int capacity)
    {
        private byte[] buffer = new byte[capacity];
        private int length;
        private ulong pending;
        private int pendingBits;

        public ReadOnlySpan<byte> Bytes => buffer.AsSpan(0, length);

        public void Reset() => (length, pending, pendingBits) = (0, 0, 0);

        public void Write(uint value, int count)
        {
            if (count == 0) return;
            pending = (pending << count) | (value & (uint)((1UL << count) - 1));
            pendingBits += count;
            while (pendingBits >= 8)
            {
                pendingBits -= 8;
                if (length == buffer.Length) Array.Resize(ref buffer, buffer.Length * 2);
                buffer[length++] = (byte)(pending >> pendingBits);
            }
            pending &= (1UL << pendingBits) - 1;
        }

        public void WriteRice(uint value, int k)
        {
            for (var quotient = value >> k; quotient > 0;)
            {
                var zeros = (int)Math.Min(quotient, 24u);
                Write(0, zeros);
                quotient -= (uint)zeros;
            }
            Write(1, 1);
            Write(value, k);
        }

        public void AlignToByte()
        {
            if (pendingBits > 0) Write(0, 8 - pendingBits);
        }
    }

    /// <summary>
    /// Reads bits most significant first, a byte only when it is needed, so the
    /// CRCs cover exactly the bytes of the frame read so far.
    /// </summary>
    public sealed class Reader(Stream stream)
    {
        private ulong pending;
        private int pendingBits;
        private byte crc8;
        private ushort crc16;

        public uint Crc8 => crc8;
        public uint Crc16 => crc16;

        public void StartFrame() => (crc8, crc16) = (0, 0);

        private void Fill()
        {
            var value = stream.ReadByte();
            if (value < 0) throw new InvalidDataException("The FLAC file ends early.");
            crc8 = Crc8Table[crc8 ^ value];
            crc16 = (ushort)((crc16 << 8) ^ Crc16Table[(crc16 >> 8) ^ value]);
            pending = (pending << 8) | (uint)value;
            pendingBits += 8;
        }

        public uint Read(int count)
        {
            if (count == 0) return 0;
            while (pendingBits < count) Fill();
            pendingBits -= count;
            var value = (uint)(pending >> pendingBits) & (uint)((1UL << count) - 1);
            pending &= (1UL << pendingBits) - 1;
            return value;
        }

        public int ReadSigned(int count)
        {
            var value = Read(count);
            return (int)(value << (32 - count)) >> (32 - count);
        }

        public uint ReadUnary()
        {
            uint zeros = 0;
            while (true)
            {
                if (pendingBits == 0) Fill();
                if (pending == 0)
                {
                    zeros += (uint)pendingBits;
                    pendingBits = 0;
                    continue;
                }
                var top = 63 - System.Numerics.BitOperations.LeadingZeroCount(pending);
                zeros += (uint)(pendingBits - 1 - top);
                pendingBits = top;
                pending &= (1UL << top) - 1;
                return zeros;
            }
        }

        public void AlignToByte()
        {
            pendingBits -= pendingBits % 8;
            pending &= (1UL << pendingBits) - 1;
        }
    }
}
