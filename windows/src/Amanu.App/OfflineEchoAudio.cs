using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Amanu.Core.Processing;
using NAudio.Wave;
using IODirectory = System.IO.Directory;

namespace Amanu.App;

/// <summary>
/// Two temporary, aligned 16 kHz mono tracks for recognition — an echo-cleaned
/// copy of the mic and the system audio unchanged — in a hidden folder of the
/// session whose name carries the processor revision and the sources, so a
/// provider answer cached for the raw tracks is never reused for cleaned ones.
/// The recording, and the archive made from it, are never touched.
/// </summary>
public static class OfflineEchoAudio
{
    public const string FolderPrefix = ".echo-";

    /// <summary>
    /// Where the speech gate stood open in the cleaned mic, for the models that hand recognition
    /// the speech regions. It sits beside mic.wav, so it follows the track into the kept folder.
    /// </summary>
    public const string GateFile = "mic.gate.json";

    public sealed record Result(string Directory, string Microphone, string System, int OffsetMs, long Frames, bool ModelRan)
    {
        /// <summary>Null when the model did not run (no playback in the whole recording).</summary>
        public DelayPrime? DelayPrime { get; init; }

        public string Timings { get; init; } = "";

        /// <summary>What the echo solver found, for the log; null when the model has no solver or there was no playback.</summary>
        public string? Solver { get; init; }

        /// <summary>The mic was cleaned by the echo solver, not by the model's stream.</summary>
        public bool Solved { get; init; }

        /// <summary>The derived audio goes; the provider caches beside it stay for a retry.</summary>
        public void RemoveAudio() => OfflineEchoAudio.RemoveAudio(Directory);

        public void Delete()
        {
            try { if (IODirectory.Exists(Directory)) IODirectory.Delete(Directory, recursive: true); }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
        }
    }

    /// <param name="model">The model the backend runs; it names the work folder, so two models never share one. Null is the default model.</param>
    public static Result Prepare(SessionAudio audio, Func<int?, IEchoCancellationBackend> backendFactory, CancellationToken cancellationToken, LocalVqeModel? model = null)
    {
        if (!audio.BothSides) throw new InvalidOperationException("Echo cancellation needs both the mic and the system track.");
        var work = WorkDirectory(audio, model);
        var info = IODirectory.CreateDirectory(work);
        info.Attributes |= FileAttributes.Hidden;
        RemoveAudio(work);
        var completed = false;
        try
        {
            var clock = System.Diagnostics.Stopwatch.StartNew();
            var marks = new List<string>();
            var native = TimeSpan.Zero;
            void Mark(string name) { marks.Add($"{name} {clock.Elapsed.TotalSeconds:0.0}s"); clock.Restart(); }
            var micSource = Path.Combine(work, ".decoded-mic.wav");
            var systemSource = Path.Combine(work, ".decoded-system.wav");
            Decode(audio.Microphone!, micSource, cancellationToken);
            Decode(audio.System!, systemSource, cancellationToken);
            Mark("decode");

            // One timeline from the earlier track's start, as the archive and the
            // engines already do; both outputs then carry that start as their offset.
            var start = Math.Min(audio.MicrophoneOffsetMs, audio.SystemOffsetMs);
            var micLead = (long)(audio.MicrophoneOffsetMs - start) * EchoCanceller.SampleRate / 1000;
            var systemLead = (long)(audio.SystemOffsetMs - start) * EchoCanceller.SampleRate / 1000;
            long frames;
            using (var mic = new WaveFileReader(micSource))
            using (var system = new WaveFileReader(systemSource))
                frames = Math.Max(micLead + mic.SampleCount, systemLead + system.SampleCount);

            bool active;
            using (var reference = new WaveSource(systemSource))
                active = OfflineEcho.HasReferenceActivity(new DelayedSampleSource(reference, systemLead), cancellationToken);

            Mark("scan");
            var result = new Result(work, Path.Combine(work, "mic.wav"), Path.Combine(work, "system.wav"), start, frames, active);
            float[]? cleaned = null;
            if (active && model?.Solver is { } solver)
            {
                // The solver reads both tracks from their files a piece at a time: the whole of two hours
                // as floats is 460 MB for each of them.
                using var micTrack = new FileTrack(micSource, micLead, (int)frames);
                using var systemTrack = new FileTrack(systemSource, systemLead, (int)frames);
                var solved = OfflineEchoSolver.Solve(micTrack, systemTrack, solver.SuppressorFloor, cancellationToken);
                // A recording that joins many devices has no one echo path to solve: cleaned
                // stays null, and the model's stream (plain Sonora) runs below.
                if (!solved.ManyPaths) cleaned = solved.Cleaned;
                result = result with { Solver = Describe(solved), Solved = cleaned is not null };
                Mark("solve");
            }
            var streaming = active && cleaned is null;
            var workers = streaming ? Workers(frames) : 0;
            var cancellers = new List<EchoCanceller>();
            try
            {
                if (streaming)
                    for (var index = 0; index < workers; index++)
                        cancellers.Add(new EchoCanceller(backendFactory(workers > 1 ? 1 : ModelThreads())));
                if (streaming)
                {
                    cleaned = new float[frames];
                    // Each block: own model state, warmed up on the audio before it; the prime scans the whole aligned signal.
                    result = result with
                    {
                        DelayPrime = OfflineEcho.RunParallel(
                            () => new LeadSource(micSource, micLead), () => new LeadSource(systemSource, systemLead), frames,
                            cancellers, WarmupSeconds() * EchoCanceller.SampleRate, cleaned, cancellationToken),
                    };
                    foreach (var canceller in cancellers) native += canceller.NativeTime;
                }
                Mark("model");
                if (cleaned is not null && model?.Solver is { SpeechGate: true })
                {
                    if (SpeechGate.ModelPath() is { } gateModel)
                    {
                        var open = SpeechGate.Apply(cleaned, gateModel, out var openRuns, cancellationToken: cancellationToken);
                        // The gate's decisions go beside the mic so that recognition cuts the track at them.
                        if (model.Solver.CutRegions)
                            SpeechRegions.Gate.From(openRuns, frames).Save(Path.Combine(work, GateFile));
                        Mark(string.Create(System.Globalization.CultureInfo.InvariantCulture, $"speech gate open {open:P0},"));
                    }
                    else marks.Add($"speech gate left out: no {SpeechGate.ModelName}");
                }
                using (var mic = new WaveSource(micSource))
                using (var reference = new WaveSource(systemSource))
                using (var micOut = new WaveFileWriter(result.Microphone, WaveFormat.CreateIeeeFloatWaveFormat(EchoCanceller.SampleRate, 1)))
                using (var systemOut = new WaveFileWriter(result.System, WaveFormat.CreateIeeeFloatWaveFormat(EchoCanceller.SampleRate, 1)))
                {
                    var position = 0L;
                    OfflineEcho.Run(new DelayedSampleSource(mic, micLead), new DelayedSampleSource(reference, systemLead), frames, null,
                        samples =>
                        {
                            // The mic copy is exact when the model did not run; else the cleaned block.
                            if (cleaned is null) micOut.Write(MemoryMarshal.AsBytes(samples));
                            else micOut.Write(MemoryMarshal.AsBytes(cleaned.AsSpan((int)position, samples.Length)));
                            position += samples.Length;
                        },
                        samples => systemOut.Write(MemoryMarshal.AsBytes(samples)),
                        cancellationToken);
                }
            }
            finally { foreach (var canceller in cancellers) canceller.Dispose(); }
            Mark("write");
            marks.Add($"workers {Math.Max(1, workers)}, native total {native.TotalSeconds:0.0}s");
            result = result with { Timings = string.Join(", ", marks) };
            foreach (var path in new[] { result.Microphone, result.System })
            {
                using var check = new WaveFileReader(path);
                if (check.SampleCount != frames)
                    throw new EchoCancellationException($"echo-cancelled audio came out {check.SampleCount} samples long, not {frames}");
            }
            File.Delete(micSource);
            File.Delete(systemSource);
            completed = true;
            return result;
        }
        finally
        {
            if (!completed) RemoveAudio(work);
        }
    }

    /// <summary>
    /// The system track as <see cref="Prepare"/> will write it to system.wav, made
    /// without the mic: the same decode, with the same lead of silence. Echo removal
    /// does not change this track, so recognition can start on it while the mic is
    /// cleaned. Only the tail (silence up to the longer track) is left out.
    /// </summary>
    public static void PrepareSystemOnly(SessionAudio audio, string destination, CancellationToken cancellationToken) =>
        WriteSystem(audio, destination, null, cancellationToken);

    /// <summary>
    /// The aligned system track, cut or padded with silence to <paramref name="frames"/>
    /// when that is given, which is what <see cref="Prepare"/> writes.
    /// </summary>
    private static void WriteSystem(SessionAudio audio, string destination, long? frames, CancellationToken cancellationToken)
    {
        if (!audio.BothSides) throw new InvalidOperationException("Needs both the mic and the system track.");
        var start = Math.Min(audio.MicrophoneOffsetMs, audio.SystemOffsetMs);
        var lead = (long)(audio.SystemOffsetMs - start) * EchoCanceller.SampleRate / 1000;
        using var reader = new AudioFileReader(audio.System!);
        var samples = AudioPreprocessor.Mono16k(reader);
        using var writer = new WaveFileWriter(destination, WaveFormat.CreateIeeeFloatWaveFormat(EchoCanceller.SampleRate, 1));
        var buffer = new float[OfflineEcho.WindowSamples];
        var left = frames ?? long.MaxValue;
        void Silence(long count)
        {
            for (var remaining = count; remaining > 0;)
            {
                var part = (int)Math.Min(remaining, buffer.Length);
                writer.Write(MemoryMarshal.AsBytes(new ReadOnlySpan<float>(new float[part])));
                remaining -= part;
            }
        }
        var silence = Math.Min(lead, left);
        Silence(silence);
        left -= silence;
        int read;
        while (left > 0 && (read = samples.Read(buffer.AsSpan())) > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var count = (int)Math.Min(read, left);
            writer.Write(MemoryMarshal.AsBytes(buffer.AsSpan(0, count)));
            left -= count;
        }
        if (frames is not null) Silence(left);
    }

    /// <summary>
    /// The session's hidden folder for this processor and these exact sources.
    /// A changed track, offset or processor revision is a different folder.
    /// </summary>
    public static string WorkDirectory(SessionAudio audio, LocalVqeModel? model = null)
    {
        model ??= LocalVqeAssets.Default;
        var sources = string.Join('\n', new[] { (audio.Microphone!, audio.MicrophoneOffsetMs), (audio.System!, audio.SystemOffsetMs) }.Select(source =>
        {
            var file = new FileInfo(source.Item1);
            return $"{file.FullName}|{file.Length}|{file.LastWriteTimeUtc.Ticks}|{source.Item2}";
        }));
        var identity = $"{model.ProcessorVersion}\n{model.Sha256}\n{sources}";
        var digest = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(identity)));
        return Path.Combine(audio.Directory, $"{FolderPrefix}{digest[..20]}");
    }

    /// <summary>
    /// Every echo folder of a session, for a re-transcription to throw away with
    /// the other caches. With <paramref name="keepCleaned"/>, the kept audio stays
    /// and only the provider answers beside it go: a corrected language must not
    /// return the old text, but the cleaned mic does not depend on it.
    /// </summary>
    public static void Clear(string sessionDirectory, bool keepCleaned = false)
    {
        if (!IODirectory.Exists(sessionDirectory)) return;
        foreach (var folder in IODirectory.EnumerateDirectories(sessionDirectory, FolderPrefix + "*"))
        {
            if (keepCleaned && Path.GetFileName(folder) == KeptFolder)
            {
                ProviderCache.Clear(folder);
                continue;
            }
            try { IODirectory.Delete(folder, recursive: true); }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
        }
    }

    /// <summary>
    /// The session's one folder of echo-cleaned audio kept between passes. It is
    /// named for the session, not for its sources: after the first pass the raw
    /// tracks become audio.m4a, and the halves split back out of it are new files
    /// each time, so a name made from the sources would never be found again.
    /// </summary>
    public const string KeptFolder = FolderPrefix + "kept";

    private const string KeptManifest = "kept.json";

    /// <summary>The cleaned mic in the kept folder.</summary>
    public const string KeptMicrophone = "mic.flac";

    // What earlier versions kept: the mic and the call track as 16-bit WAV, four
    // times the size. Reused as they are, and turned into the FLAC on the way.
    private const string LegacyMicrophone = "mic.wav";
    private const string LegacySystem = "system.wav";

    private sealed record KeptManifestData(int OffsetMs, long Frames, bool ModelRan, EchoCancellationRecord Echo);

    /// <summary>
    /// Keeps a pass's cleaned mic in <see cref="KeptFolder"/> as 16-bit FLAC:
    /// lossless, so a later pass hears exactly what this one heard, at about a
    /// quarter of the size of the WAV. The call track is not kept, because echo
    /// removal does not change it and <see cref="TryReuse"/> makes it again from
    /// the recording. The pass goes on with its own folder, which it cleans up as usual.
    /// </summary>
    public static void Keep(Result prepared, string sessionDirectory, EchoCancellationRecord echo, CancellationToken cancellationToken)
    {
        var kept = Path.Combine(sessionDirectory, KeptFolder);
        var partial = kept + ".partial";
        if (IODirectory.Exists(partial)) IODirectory.Delete(partial, recursive: true);
        var info = IODirectory.CreateDirectory(partial);
        info.Attributes |= FileAttributes.Hidden;
        try
        {
            ToFlac(prepared.Microphone, Path.Combine(partial, KeptMicrophone), cancellationToken);
            var gate = Path.Combine(prepared.Directory, GateFile);
            if (File.Exists(gate)) File.Copy(gate, Path.Combine(partial, GateFile));
            File.WriteAllText(Path.Combine(partial, KeptManifest),
                JsonSerializer.Serialize(new KeptManifestData(prepared.OffsetMs, prepared.Frames, prepared.ModelRan, echo)));
            if (IODirectory.Exists(kept)) IODirectory.Delete(kept, recursive: true);
            IODirectory.Move(partial, kept);
        }
        catch
        {
            try { IODirectory.Delete(partial, recursive: true); }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
            throw;
        }
    }

    /// <summary>
    /// The audio an earlier pass kept, made ready to hear in the pass's own work
    /// folder: the mic decoded from the kept FLAC, the call track made again from
    /// the recording at the same alignment. Null when there is none, when it is
    /// damaged, or when it was made by another LocalVQE revision or model — those
    /// would clean the mic differently.
    /// </summary>
    public static (Result Audio, EchoCancellationRecord Echo)? TryReuse(string sessionDirectory, SessionAudio audio, LocalVqeModel? model = null, CancellationToken cancellationToken = default)
    {
        model ??= LocalVqeAssets.Default;
        if (!audio.BothSides) return null;
        var kept = Path.Combine(sessionDirectory, KeptFolder);
        string? work = null;
        var completed = false;
        try
        {
            var manifest = Path.Combine(kept, KeptManifest);
            if (!File.Exists(manifest)) return null;
            var data = JsonSerializer.Deserialize<KeptManifestData>(File.ReadAllText(manifest));
            if (data is null || data.Echo.Processor != model.ProcessorVersion) return null;
            if (data.ModelRan && data.Echo.ModelSha256 != model.Sha256) return null;

            var flac = Path.Combine(kept, KeptMicrophone);
            var legacy = Path.Combine(kept, LegacyMicrophone);
            var fromFlac = File.Exists(flac);
            if (fromFlac)
            {
                if (FlacReader.ReadInfo(flac).TotalSamples != data.Frames) return null;
            }
            else if (File.Exists(legacy))
            {
                using var check = new WaveFileReader(legacy);
                if (check.SampleCount != data.Frames) return null;
            }
            else return null;

            work = WorkDirectory(audio, model);
            IODirectory.CreateDirectory(work).Attributes |= FileAttributes.Hidden;
            RemoveAudio(work);
            var result = new Result(work, Path.Combine(work, "mic.wav"), Path.Combine(work, "system.wav"), data.OffsetMs, data.Frames, data.ModelRan);
            if (fromFlac) FromFlac(flac, result.Microphone, cancellationToken);
            else File.Copy(legacy, result.Microphone);
            WriteSystem(audio, result.System, data.Frames, cancellationToken);
            using (var check = new WaveFileReader(result.Microphone))
                if (check.SampleCount != data.Frames) return null;
            var gate = Path.Combine(kept, GateFile);
            if (File.Exists(gate)) File.Copy(gate, Path.Combine(work, GateFile), overwrite: true);
            if (!fromFlac)
            {
                // An older pass's WAVs: the same mic as FLAC, and the call track is not needed.
                ToFlac(legacy, flac + ".partial", cancellationToken);
                File.Move(flac + ".partial", flac, overwrite: true);
                File.Delete(legacy);
                File.Delete(Path.Combine(kept, LegacySystem));
            }
            completed = true;
            return (result, data.Echo);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException or FormatException or InvalidDataException)
        {
            return null;
        }
        finally
        {
            if (!completed && work is not null) RemoveAudio(work);
        }
    }

    /// <summary>A WAV of any sample format to 16-bit FLAC, rounded as a 16-bit WAV would be.</summary>
    private static void ToFlac(string source, string destination, CancellationToken cancellationToken)
    {
        using var reader = new WaveFileReader(source);
        var samples = reader.ToSampleProvider();
        using var file = new FileStream(destination, FileMode.Create, FileAccess.ReadWrite, FileShare.None, 1 << 16);
        using (var writer = new FlacWriter(file, reader.WaveFormat.SampleRate))
        {
            var buffer = new float[OfflineEcho.WindowSamples];
            var pcm = new short[buffer.Length];
            int read;
            while ((read = samples.Read(buffer.AsSpan())) > 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                for (var index = 0; index < read; index++)
                    pcm[index] = (short)Math.Round(Math.Clamp(buffer[index], -1f, 1f) * short.MaxValue);
                writer.Write(pcm.AsSpan(0, read));
            }
        }
    }

    /// <summary>The kept FLAC back to the float WAV recognition and the level stage read.</summary>
    private static void FromFlac(string source, string destination, CancellationToken cancellationToken)
    {
        var rate = FlacReader.ReadInfo(source).SampleRate;
        using var writer = new WaveFileWriter(destination, WaveFormat.CreateIeeeFloatWaveFormat(rate, 1));
        var buffer = new float[65536];
        FlacReader.Read(source, samples =>
        {
            // The same scale NAudio reads a 16-bit WAV at, so the reused mic matches the one kept as WAV before.
            for (var index = 0; index < samples.Length; index++) buffer[index] = samples[index] / 32768f;
            writer.Write(MemoryMarshal.AsBytes(buffer.AsSpan(0, samples.Length)));
        }, cancellationToken);
    }

    private static void RemoveAudio(string work)
    {
        foreach (var name in new[] { "mic.wav", "system.wav", GateFile, ".decoded-mic.wav", ".decoded-system.wav" })
        {
            try { File.Delete(Path.Combine(work, name)); }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
        }
    }

    /// <summary>Any track Amanu reads, as 16 kHz mono float — a stereo call track mixed, as everywhere else.</summary>
    private static void Decode(string source, string destination, CancellationToken cancellationToken)
    {
        using var reader = new AudioFileReader(source);
        var samples = AudioPreprocessor.Mono16k(reader);
        using var writer = new WaveFileWriter(destination, WaveFormat.CreateIeeeFloatWaveFormat(EchoCanceller.SampleRate, 1));
        var buffer = new float[OfflineEcho.WindowSamples];
        int read;
        while ((read = samples.Read(buffer.AsSpan())) > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            writer.Write(MemoryMarshal.AsBytes(buffer.AsSpan(0, read)));
        }
    }

    private static int WarmupSeconds() =>
        int.TryParse(Environment.GetEnvironmentVariable("AMANU_ECHO_WARMUP_S"), out var forced) && forced >= 0 ? forced : OfflineEcho.DefaultWarmupSeconds;

    /// <summary>
    /// Compute threads for one model stream; the library default unless AMANU_ECHO_THREADS says otherwise.
    /// The per-hop graph is tiny, so threads gain little (1: 141 s, 2: 120, 4: 109-117, 8: 114, 16: 172 on
    /// 16 logical cores; default 115-127). Output is bit-identical for every count.
    /// </summary>
    private static int? ModelThreads()
    {
        var forced = Environment.GetEnvironmentVariable("AMANU_ECHO_THREADS");
        if (int.TryParse(forced, out var count)) return count > 0 ? count : null;
        return null;
    }

    /// <summary>
    /// Blocks processed at once. 1 (default) keeps the stream exact. More blocks are faster
    /// (8 blocks: 3x) but the model state has a memory of minutes, so a block starting
    /// mid-file gives slightly different audio than one stream, whatever the warm-up.
    /// Opt in with AMANU_ECHO_WORKERS.
    /// </summary>
    public static int Workers(long frames)
    {
        _ = frames;
        return int.TryParse(Environment.GetEnvironmentVariable("AMANU_ECHO_WORKERS"), out var forced) && forced > 0 ? forced : 1;
    }

    private static string Describe(OfflineEchoSolver.Result solved)
    {
        if (solved.ManyPaths) return "many echo paths";
        if (solved.Sections.Count == 0) return "no echo found, mic kept exact";
        var parts = solved.Sections.Select(section => string.Create(System.Globalization.CultureInfo.InvariantCulture,
            $"delay {section.Lag:0} samples, drift {section.Slope / OfflineEchoSolver.SampleRate * 1e6:0.0} ppm"));
        return $"{solved.Sections.Count} echo path{(solved.Sections.Count == 1 ? "" : "s")}: {string.Join("; ", parts)}";
    }

    /// <summary>
    /// One decoded track on the recording's timeline for the echo solver: <paramref name="lead"/> samples of
    /// silence, then the wave file, then silence up to <paramref name="length"/>. Reads may come from many
    /// threads at once.
    /// </summary>
    private sealed class FileTrack(string path, long lead, int length) : OfflineEchoSolver.ITrack, IDisposable
    {
        private readonly WaveFileReader reader = new(path);

        public int Length { get; } = length;

        public void Read(long start, Span<float> destination)
        {
            destination.Clear();
            var first = Math.Max(start, lead);
            var last = Math.Min(Math.Min(start + destination.Length, lead + reader.SampleCount), Length);
            if (last <= first) return;
            var bytes = MemoryMarshal.AsBytes(destination.Slice((int)(first - start), (int)(last - first)));
            lock (reader)
            {
                reader.Position = (first - lead) * sizeof(float);
                for (var done = 0; done < bytes.Length;)
                {
                    var read = reader.Read(bytes[done..]);
                    if (read == 0) break;
                    done += read;
                }
            }
        }

        public void Dispose() => reader.Dispose();
    }

    /// <summary>A track on the shared timeline: a wave file read after <paramref name="lead"/> samples of silence.</summary>
    private sealed class LeadSource : IMonoSampleSource, IDisposable
    {
        private readonly WaveSource wave;
        private readonly DelayedSampleSource delayed;

        public LeadSource(string path, long lead) { wave = new WaveSource(path); delayed = new DelayedSampleSource(wave, lead); }

        public int Read(Span<float> buffer) => delayed.Read(buffer);

        public void Dispose() => wave.Dispose();
    }

    private sealed class WaveSource(string path) : IMonoSampleSource, IDisposable
    {
        private readonly WaveFileReader reader = new(path);
        private ISampleProvider? samples;

        public int Read(Span<float> buffer) => (samples ??= reader.ToSampleProvider()).Read(buffer);

        public void Dispose() => reader.Dispose();
    }
}
