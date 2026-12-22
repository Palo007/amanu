using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Amanu.Core.Processing;
using NAudio.Wave;
using static Amanu.Core.Localization.Localized;

namespace Amanu.App;

/// <summary>
/// The audio of one session as the engines see it. A track that is missing or
/// never delivered a sample is null — a silent side, not a failure of the whole
/// session, as long as some other track has audio.
/// </summary>
public sealed record SessionAudio(
    string Directory,
    string Title,
    string? Microphone,
    string? System,
    string? Single,
    int MicrophoneOffsetMs,
    int SystemOffsetMs)
{
    /// <summary>
    /// Where a paid service's answer is kept (<see cref="ProviderCache"/>). It is the session's own
    /// folder even after echo removal has pointed <see cref="Directory"/> at a temporary copy: that
    /// copy is deleted when the pass ends, and a cache kept in it would make a failed pass send all
    /// the audio again. A `with` that changes Directory leaves this as it was.
    /// </summary>
    public string CacheDirectory { get; init; } = Directory;

    public bool HasAudio => Microphone is not null || System is not null || Single is not null;
    public bool BothSides => Microphone is not null && System is not null;

    /// <summary>The one file there is, with the side it belongs to ("" when it is an import).</summary>
    public (string Path, string Side, int OffsetMs) Only =>
        Single is not null ? (Single, "", 0)
        : Microphone is not null ? (Microphone, SpeakerLabels.Me, MicrophoneOffsetMs)
        : System is not null ? (System, SpeakerLabels.Them, SystemOffsetMs)
        : throw new ProcessingFailure(FailureKind.Recording, T("The session has no audio.", "В записи нет звука."));
}

public interface ITranscriptionEngine
{
    string Name { get; }
    Task<TranscriptDocument> TranscribeAsync(SessionAudio audio, CancellationToken cancellationToken);
}

/// <summary>What was sent to a paid service, kept beside the session so a crash after the upload does not pay twice.</summary>
internal static class ProviderCache
{
    public static string? PathFor(string? directory, string provider, params string[] parts)
    {
        if (directory is null) return null;
        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\u001F', parts))))[..16];
        return System.IO.Path.Combine(directory, $".cache-{provider}-{hash}.json");
    }

    /// <summary>Every cache in a session, for a re-transcription to throw away: a corrected language must not return the old text.</summary>
    public static void Clear(string directory)
    {
        if (!System.IO.Directory.Exists(directory)) return;
        foreach (var file in System.IO.Directory.EnumerateFiles(directory, ".cache-*.json")) File.Delete(file);
        File.Delete(System.IO.Path.Combine(directory, ".assemblyai-job.json"));
    }

    public static string KeyDigest(string key) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(key)))[..16];
}

internal static class Http
{
    public static async Task<HttpResponseMessage> SendAsync(
        HttpClient client, Func<HttpRequestMessage> request, string service, CancellationToken cancellationToken)
    {
        HttpResponseMessage response;
        try
        {
            using var message = request();
            response = await client.SendAsync(message, cancellationToken).ConfigureAwait(false);
        }
        catch (HttpRequestException exception)
        {
            throw ProcessingFailure.FromHttp(service, null, exception.Message);
        }
        catch (TaskCanceledException exception) when (!cancellationToken.IsCancellationRequested)
        {
            throw new ProcessingFailure(FailureKind.Transient, T($"{service} timed out", $"{service} не ответил вовремя"), exception);
        }
        if (response.IsSuccessStatusCode) return response;
        var detail = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        var status = (int)response.StatusCode;
        response.Dispose();
        throw ProcessingFailure.FromHttp(service, status, detail);
    }
}

/// <summary>transcribe.cpp on this computer, one call per track: mic is "me", the call is "them".</summary>
public sealed class LocalTranscriptionEngine(ModelManager models, string model, string? languagePin) : ITranscriptionEngine
{
    /// <summary>The macOS GigaAMEngine's chunk.</summary>
    private const int GigaAmChunkSeconds = 20;

    public string Name => model;

    /// <summary>
    /// CPU threads for each transcribe-cli run. AMANU_ASR_THREADS overrides it,
    /// so the measure script can try other counts without a new build.
    /// </summary>
    public static int Threads { get; } = ThreadCount(Environment.GetEnvironmentVariable("AMANU_ASR_THREADS"), Environment.ProcessorCount);

    public static int ThreadCount(string? setting, int processors) =>
        int.TryParse(setting, out var value) && value > 0
            ? Math.Min(value, processors)
            : Math.Max(1, processors);

    /// <summary>
    /// Set after a Vulkan run fails (no GPU, no driver, no Vulkan loader, no
    /// VC++ runtime for the GPU module). Then all later runs in this app use the CPU.
    /// </summary>
    private static volatile bool vulkanFailed;

    /// <summary>
    /// The transcribe-cli backend: "vulkan" when the runtime has the GPU module
    /// (ggml-vulkan.dll), else "cpu". AMANU_ASR_BACKEND=cpu or =vulkan overrides it.
    /// After one failed Vulkan run it is always "cpu".
    /// </summary>
    public static string Backend(string? setting, bool vulkanModulePresent, bool failed)
    {
        if (failed) return "cpu";
        if (string.Equals(setting?.Trim(), "cpu", StringComparison.OrdinalIgnoreCase)) return "cpu";
        if (string.Equals(setting?.Trim(), "vulkan", StringComparison.OrdinalIgnoreCase)) return "vulkan";
        return vulkanModulePresent ? "vulkan" : "cpu";
    }

    private static string BackendFor(string cli) => Backend(
        Environment.GetEnvironmentVariable("AMANU_ASR_BACKEND"),
        File.Exists(Path.Combine(Path.GetDirectoryName(cli) ?? "", "ggml-vulkan.dll")),
        vulkanFailed);

    /// <summary>
    /// Runs transcribe-cli with the chosen backend. A failed Vulkan run is run
    /// again on the CPU, and the CPU is used from then on.
    /// </summary>
    private static async Task<string> RunAsrAsync(string cli, List<string> arguments, TrackTiming timing, CancellationToken cancellationToken)
    {
        var backend = BackendFor(cli);
        if (!timing.Backend.EndsWith("(vulkan failed)", StringComparison.Ordinal)) timing.Backend = backend;
        void Record(string error) { lock (timing.Used) timing.Used.Add(UsedBackend(error) ?? "unknown"); }
        try
        {
            return await RunCliAsync(cli, ["--backend", backend, .. arguments], cancellationToken, Record).ConfigureAwait(false);
        }
        catch (ProcessingFailure) when (backend == "vulkan" && !cancellationToken.IsCancellationRequested)
        {
            vulkanFailed = true;
            timing.Backend = "cpu (vulkan failed)";
            return await RunCliAsync(cli, ["--backend", "cpu", .. arguments], cancellationToken, Record).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// One track's way to the engine: a process that keeps the model loaded
    /// (<see cref="SpeechEngineWorker"/>), and transcribe-cli for the rest of the track
    /// once that process has failed. The CLI knows how to leave a broken GPU for the CPU.
    /// </summary>
    private sealed class Ears(string cli, string threads, string? languagePin, TrackTiming timing) : IAsyncDisposable
    {
        private SpeechEngineWorker? worker;
        private bool cliOnly = Environment.GetEnvironmentVariable("AMANU_ASR_WORKER") == "0";

        public async Task<HeardPiece> HearAsync(string modelPath, string wave, CancellationToken cancellationToken)
        {
            timing.Runs++;
            if (!cliOnly)
            {
                var backend = BackendFor(cli);
                worker ??= SpeechEngineWorker.TryStart(cli, backend, threads);
                if (worker is not null)
                {
                    try
                    {
                        var heard = await worker.HearAsync(modelPath, wave, languagePin, cancellationToken).ConfigureAwait(false);
                        timing.Backend = backend + ", one load";
                        lock (timing.Used) timing.Used.Add(UsedBackend(worker.Log) ?? "unknown");
                        return heard;
                    }
                    catch (IOException) when (!cancellationToken.IsCancellationRequested) { }
                    await worker.DisposeAsync().ConfigureAwait(false);
                    worker = null;
                }
                cliOnly = true;
            }
            var arguments = new List<string> { "-m", modelPath, "--threads", threads, "-q", "--timestamps", "word" };
            if (!string.IsNullOrWhiteSpace(languagePin)) arguments.AddRange(["--language", languagePin]);
            arguments.Add(wave);
            var answer = await RunAsrAsync(cli, arguments, timing, cancellationToken).ConfigureAwait(false);
            return new HeardPiece(LocalCliWords.FullText(answer), LocalCliWords.Parse(answer), null);
        }

        public async ValueTask DisposeAsync()
        {
            if (worker is not null) await worker.DisposeAsync().ConfigureAwait(false);
        }
    }

    /// <summary>
    /// The second model, loaded when a piece first needs it and shared by the tracks: each model
    /// takes about 750 MB, and two tracks with two models each would be too much for a small computer.
    /// </summary>
    private sealed class SecondEar(string model, string modelPath, Ears ears) : IAsyncDisposable
    {
        private readonly SemaphoreSlim turn = new(1, 1);

        public string Model => model;

        public async Task<HeardPiece> HearAsync(string wave, CancellationToken cancellationToken)
        {
            await turn.WaitAsync(cancellationToken).ConfigureAwait(false);
            try { return await ears.HearAsync(modelPath, wave, cancellationToken).ConfigureAwait(false); }
            finally { turn.Release(); }
        }

        public async ValueTask DisposeAsync()
        {
            await ears.DisposeAsync().ConfigureAwait(false);
            turn.Dispose();
        }
    }

    private SecondEar? OpenSecond(int threads) => SecondModel is { } second && models.CliPath is { } cli
        ? new SecondEar(second, models.ModelPath(second),
            new Ears(cli, threads.ToString(System.Globalization.CultureInfo.InvariantCulture), languagePin, new TrackTiming()))
        : null;

    /// <summary>
    /// The backend that really ran, from transcribe-cli's stderr line
    /// "parakeet: using vulkan backend: Vulkan0" or "using cpu backend (strict)":
    /// "vulkan Vulkan0" or "cpu". Null when the CLI did not say.
    /// </summary>
    public static string? UsedBackend(string? stderr)
    {
        if (string.IsNullOrEmpty(stderr)) return null;
        var matches = System.Text.RegularExpressions.Regex.Matches(stderr, @"using (\w+) backend(?:: (\S+))?");
        if (matches.Count == 0) return null;
        var last = matches[^1];
        return last.Groups[2].Success ? $"{last.Groups[1].Value} {last.Groups[2].Value}" : last.Groups[1].Value;
    }

    /// <summary>The backends that ran a track's runs, for the log: "vulkan Vulkan0", or "unknown".</summary>
    public static string RanOn(IEnumerable<string> used) =>
        used.Any() ? string.Join(" + ", used.Order(StringComparer.Ordinal)) : "unknown";

    /// <summary>Told each track's time: ("asr.me", wall time, detail).</summary>
    public Action<string, TimeSpan, string>? Timing { get; set; }

    /// <summary>
    /// Told how much of recognition is done, 0 to 1, across all tracks. Only
    /// Parakeet reports it, one step per 60-second piece; other models run as
    /// one call and say nothing until they finish. A track that live speech
    /// preempts starts again, so the share can go back.
    /// </summary>
    public Action<double>? Progress { get; set; }

    private sealed class TrackTiming
    {
        /// <summary>Told this track's share done, 0 to 1, after each piece.</summary>
        public Action<double>? Progress;
        public TimeSpan Convert;
        public int Runs;
        public string Backend = "cpu";
        /// <summary>What transcribe-cli said it really ran on, one entry per kind.</summary>
        public readonly HashSet<string> Used = new(StringComparer.Ordinal);
        public double AudioSeconds;
        /// <summary>Chunks heard again in pieces, and pieces where the second model's answer was kept.</summary>
        public int Reheard, SecondKept;
    }

    /// <summary>
    /// Threads for each of <paramref name="tracks"/> runs at the same time: an even share, at least one.
    /// A track alone gets half, about one thread per processor core: on 16 threads the same six
    /// minutes took 89 and 100 s, on 8 they took 27 and 49 s (Ryzen 7 5800H, December 2026).
    /// </summary>
    public static int ShareThreads(int threads, int tracks) => Math.Max(1, threads / Math.Max(2, tracks));

    /// <summary>
    /// The call track's segments, when they were made while the mic was being
    /// echo-cleaned (roadmap-speed step 3). Used instead of running that track
    /// again; the caller sets them only for the same audio and offset.
    /// </summary>
    public IReadOnlyList<TranscriptSegment>? PrecomputedSystem { get; set; }

    /// <summary>
    /// The other of Parakeet Slovak and Parakeet Ultra, for a meeting that may mix the two
    /// languages, or null (<see cref="MixedLanguage.SecondModel"/>). The caller sets it.
    /// </summary>
    public string? SecondModel { get; set; }

    /// <summary>One track on its own, under the caller's CPU gate lease.</summary>
    public async Task<IReadOnlyList<TranscriptSegment>> TranscribeTrackAsync(
        string source, string side, int offsetMs, int threads, CancellationToken cancellationToken)
    {
        await using var second = OpenSecond(threads);
        return await TranscribeFileCoreAsync(source, side, offsetMs, threads, second, new TrackTiming(), cancellationToken).ConfigureAwait(false);
    }

    public async Task<TranscriptDocument> TranscribeAsync(SessionAudio audio, CancellationToken cancellationToken)
    {
        (string Source, string Side, int OffsetMs)[] tracks = audio.BothSides
            ? [(audio.Microphone!, SpeakerLabels.Me, audio.MicrophoneOffsetMs), (audio.System!, SpeakerLabels.Them, audio.SystemOffsetMs)]
            : [audio.Only];
        var parts = await TranscribeTracksAsync(tracks, cancellationToken).ConfigureAwait(false);
        // Mic first, then the call, as before: equal start times keep the same order.
        var segments = parts.SelectMany(part => part).OrderBy(segment => segment.StartMs).ToArray();
        return new TranscriptDocument(model, model, DateTimeOffset.UtcNow, SpeakerLabels.Assign(segments));
    }

    /// <summary>
    /// Runs every track at the same time, with an even share of the threads.
    /// One CPU gate lease covers all tracks, so live preemption cancels all of them.
    /// A finished track keeps its result; only unfinished tracks run again.
    /// </summary>
    private async Task<IReadOnlyList<TranscriptSegment>[]> TranscribeTracksAsync(
        (string Source, string Side, int OffsetMs)[] tracks, CancellationToken cancellationToken)
    {
        var results = new IReadOnlyList<TranscriptSegment>?[tracks.Length];
        if (PrecomputedSystem is not null && tracks.Length == 2)
            results[1] = PrecomputedSystem;
        var wall = Stopwatch.StartNew();
        var preempted = 0;
        // Each track's share done; the average is the whole of recognition.
        var done = new double[tracks.Length];
        for (var index = 0; index < tracks.Length; index++)
            if (results[index] is not null) done[index] = 1;
        void Report(int index, double share)
        {
            double average;
            lock (done)
            {
                done[index] = share;
                average = done.Average();
            }
            Progress?.Invoke(average);
        }
        while (true)
        {
            using var cpu = await models.CpuTranscription.EnterBatchAsync(cancellationToken).ConfigureAwait(false);
            var pending = Enumerable.Range(0, tracks.Length).Where(index => results[index] is null).ToArray();
            // A track left alone still gets only its share: a single run on all threads was slower than half.
            var threads = ShareThreads(Threads, PrecomputedSystem is null ? pending.Length : tracks.Length);
            // A failed track stops the others; the failure is reported, not their cancellation.
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(cpu.Token);
            await using var second = OpenSecond(threads);
            var runs = pending.Select(async index =>
            {
                var (source, side, offsetMs) = tracks[index];
                var timing = new TrackTiming { Progress = share => Report(index, share) };
                try
                {
                    results[index] = await TranscribeFileCoreAsync(source, side, offsetMs, threads, second, timing, stop.Token).ConfigureAwait(false);
                    Report(index, 1);
                }
                catch
                {
                    try { stop.Cancel(); } catch (ObjectDisposedException) { }
                    throw;
                }
                Timing?.Invoke($"asr.{side}", wall.Elapsed, string.Create(System.Globalization.CultureInfo.InvariantCulture,
                    $"convert {timing.Convert.TotalSeconds:0.0} s, {timing.Runs} runs, {threads} threads, preempted {preempted}, backend {timing.Backend}, ran on {RanOn(timing.Used)}, audio sent {timing.AudioSeconds:0.0} s, heard again {timing.Reheard}, second model kept {timing.SecondKept}"));
            }).ToArray();
            var all = Task.WhenAll(runs);
            try
            {
                await all.ConfigureAwait(false);
                return results!;
            }
            catch when (!cancellationToken.IsCancellationRequested && cpu.Token.IsCancellationRequested)
            {
                // Live preempted this pass. Wait and retry without spending a
                // processing attempt or changing the saved recording.
                preempted++;
            }
            catch when (all.Exception?.InnerExceptions.FirstOrDefault(exception => exception is not OperationCanceledException) is { } failure)
            {
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
                throw;
            }
        }
    }

    private async Task<IReadOnlyList<TranscriptSegment>> TranscribeFileCoreAsync(
        string source, string side, int offsetMs, int threads, SecondEar? second, TrackTiming timing, CancellationToken cancellationToken)
    {
        var threadArgument = threads.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var cli = models.CliPath ?? throw new ProcessingFailure(FailureKind.Environmental,
            T("The local transcription runtime is missing from this installation.", "В этой установке нет локального движка расшифровки."));
        var modelPath = models.ModelPath(model);
        if (!File.Exists(modelPath))
            throw new ProcessingFailure(FailureKind.Environmental, T($"{EngineResolver.DisplayName(model)} isn't downloaded.", $"{EngineResolver.DisplayName(model)} не скачана."));
        var temp = Path.Combine(Path.GetTempPath(), "Amanu", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temp);
        try
        {
            var wave = Path.Combine(temp, "input.wav");
            var convert = Stopwatch.StartNew();
            AudioPreprocessor.ConvertToMono16k(source, wave);
            timing.Convert = convert.Elapsed;
            cancellationToken.ThrowIfCancellationRequested();
            if (ModelCatalog.IsParakeet(model))
            {
                await using var ears = new Ears(cli, threadArgument, languagePin, timing);
                // The solve-gate-cut echo model leaves the gate's decisions beside the cleaned mic:
                // the engine then hears my speech regions, each on its own, instead of 60 s chunks.
                if (side == SpeakerLabels.Me && PlanSpeechRegions(source, wave) is { } cut)
                    return await TranscribeRegionsAsync(ears, modelPath, cut, temp, side, offsetMs, timing, cancellationToken).ConfigureAwait(false);
                // Step 6: long noise-only stretches are left out of each chunk; chunk times map back below.
                IReadOnlyList<(int From, int To)>? keep = null;
                IReadOnlyList<int>? cuts = null;
                var skipSilence = !string.Equals(Environment.GetEnvironmentVariable("AMANU_SKIP_SILENCE"), "0", StringComparison.Ordinal);
                // Off by default: it did not keep the quiet speaker at 0.0 % WER (docs/roadmap-speed.md, "Pause cuts").
                var pauseCuts = string.Equals(Environment.GetEnvironmentVariable("AMANU_PAUSE_CUTS"), "1", StringComparison.Ordinal);
                if (skipSilence || pauseCuts)
                {
                    try
                    {
                        var blocks = AudioPreprocessor.MeasureBlocks(wave);
                        if (blocks is not null)
                        {
                            if (skipSilence)
                            {
                                var spans = SilenceSkip.KeepBlocks(blocks);
                                keep = spans.Count == 1 && spans[0].From == 0 && spans[0].To >= blocks.Length ? null : spans;
                            }
                            // Roadmap "pause cuts": cut at a pause between 40 s and 60 s, not inside a word.
                            if (pauseCuts) cuts = PauseCuts.Boundaries(blocks, 600, 400);
                        }
                    }
                    catch (Exception exception) when (exception is IOException or InvalidDataException or FormatException) { keep = null; cuts = null; }
                }
                var chunks = AudioPreprocessor.SplitWithContext(wave, temp, 60, 1, keep, cuts);
                timing.AudioSeconds = chunks.Sum(chunk => new FileInfo(chunk.Path).Length / 32000.0);
                var words = new List<TimedWord>();
                var fallback = new List<TranscriptSegment>();
                var finished = 0;
                foreach (var chunk in chunks)
                {
                    if (finished > 0) timing.Progress?.Invoke((double)finished / chunks.Count);
                    finished++;
                    cancellationToken.ThrowIfCancellationRequested();
                    var heard = await HearMixedAsync(ears, second, modelPath, chunk.Path, timing, cancellationToken).ConfigureAwait(false);
                    words.AddRange(heard.Words.Select(word => word with
                    {
                        StartMs = (chunk.Map?.ToOriginal(word.StartMs) ?? word.StartMs) + chunk.OffsetMs,
                        EndMs = (chunk.Map?.ToOriginal(word.EndMs) ?? word.EndMs) + chunk.OffsetMs,
                    }).Where(word => (word.StartMs + word.EndMs) / 2 >= chunk.StartMs
                        && (word.StartMs + word.EndMs) / 2 < chunk.EndMs));
                    if (heard is { Words.Count: 0, Text.Length: > 0 })
                        fallback.Add(new TranscriptSegment(chunk.StartMs + offsetMs, chunk.EndMs + offsetMs, heard.Text, SpeakerLabels.Raw(side, "")));
                }
                return LocalCliWords.Segments(words.OrderBy(word => word.StartMs).ToArray()).Select(item => item with
                {
                    StartMs = item.StartMs + offsetMs,
                    EndMs = item.EndMs + offsetMs,
                    Speaker = SpeakerLabels.Raw(side, ""),
                }).Concat(fallback).OrderBy(segment => segment.StartMs).ToArray();
            }
            // GigaAM hears twenty seconds at a time; Whisper finds its own segments.
            IReadOnlyList<(string Path, long StartMs, long EndMs)> pieces = model == "gigaam"
                ? AudioPreprocessor.Split(wave, temp, GigaAmChunkSeconds)
                : [(wave, 0L, 0L)];
            var arguments = new List<string> { "-m", modelPath, "--threads", threadArgument };
            var batch = Path.Combine(temp, "batch.txt");
            await File.WriteAllLinesAsync(batch, pieces.Select(piece => piece.Path), cancellationToken).ConfigureAwait(false);
            arguments.AddRange(["--batch", batch, "--batch-jsonl", "--timestamps", "auto"]);
            if (!string.IsNullOrWhiteSpace(languagePin)) arguments.AddRange(["--language", languagePin]);
            timing.Runs++;
            var output = await RunAsrAsync(cli, arguments, timing, cancellationToken).ConfigureAwait(false);
            if (model == "gigaam")
            {
                // One segment per piece, as on the Mac: the piece's span, its text.
                var byFile = LocalCliResultParser.ParseAll(output)
                    .GroupBy(item => item.File, StringComparer.OrdinalIgnoreCase)
                    .ToDictionary(group => group.Key, group => group.Last().Text, StringComparer.OrdinalIgnoreCase);
                var answered = pieces.Count(piece => byFile.ContainsKey(Path.GetFileName(piece.Path)));
                if (answered < pieces.Count)
                    throw new ProcessingFailure(FailureKind.Recording, T(
                        $"Local transcription answered for {answered} of {pieces.Count} pieces.",
                        $"Локальная расшифровка ответила на {answered} из {pieces.Count} кусков."));
                return pieces
                    .Select(piece => (piece, text: byFile.GetValueOrDefault(Path.GetFileName(piece.Path), "").Trim()))
                    .Where(item => item.text.Length > 0)
                    .Select(item => new TranscriptSegment(item.piece.StartMs + offsetMs, item.piece.EndMs + offsetMs, item.text, SpeakerLabels.Raw(side, "")))
                    .ToArray();
            }
            var result = LocalCliResultParser.Parse(output);
            if (result.Segments.Count > 0)
                return result.Segments.Select(item => item with
                {
                    StartMs = item.StartMs + offsetMs,
                    EndMs = item.EndMs + offsetMs,
                    Speaker = SpeakerLabels.Raw(side, item.Speaker ?? ""),
                }).ToArray();
            return string.IsNullOrWhiteSpace(result.Text)
                ? []
                : [new TranscriptSegment(offsetMs, offsetMs, result.Text, SpeakerLabels.Raw(side, ""))];
        }
        finally
        {
            if (Directory.Exists(temp)) Directory.Delete(temp, recursive: true);
        }
    }

    /// <summary>
    /// Hears one chunk, and hears it again in pieces when the engine skipped speech or was unsure
    /// (<see cref="MixedLanguage"/>). The times of the words are those of the chunk.
    /// </summary>
    private async Task<HeardPiece> HearMixedAsync(Ears ears, SecondEar? second, string modelPath, string chunk, TrackTiming timing, CancellationToken cancellationToken)
    {
        var whole = await ears.HearAsync(modelPath, chunk, cancellationToken).ConfigureAwait(false);
        // transcribe-cli prints no sureness, so without the worker a chunk is heard once, as before.
        if (second is null || whole.Sureness is null) return whole;
        var blocks = AudioPreprocessor.MeasureBlocks(chunk);
        if (blocks is null || !MixedLanguage.HearAgain(blocks, whole)) return whole;
        timing.Reheard++;
        var words = new List<TimedWord>();
        var texts = new List<string>();
        var kept = 0;
        foreach (var (path, startMs, _) in AudioPreprocessor.SplitAt(chunk, MixedLanguage.Pieces(blocks)))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var piece = await ears.HearAsync(modelPath, path, cancellationToken).ConfigureAwait(false);
            if (piece.Sureness < MixedLanguage.Sure)
            {
                var other = await second.HearAsync(path, cancellationToken).ConfigureAwait(false);
                if (MixedLanguage.PrefersSecond(piece, other, second.Model)) { piece = other; kept++; }
            }
            File.Delete(path);
            // The worker failed part of the way: the answer for the whole chunk is the one to trust.
            if (piece.Sureness is null) return whole;
            words.AddRange(piece.Words.Select(word => word with { StartMs = word.StartMs + startMs, EndMs = word.EndMs + startMs }));
            texts.Add(piece.Text);
        }
        timing.SecondKept += kept;
        return new HeardPiece(string.Join(' ', texts), words, whole.Sureness);
    }

    /// <summary>The cleaned mic's samples and the regions the gate's decisions cut them into.</summary>
    private sealed record RegionPlan(float[] Audio, IReadOnlyList<SpeechRegions.Region> Open, IReadOnlyList<SpeechRegions.Region> Regions);

    /// <summary>
    /// The regions of <paramref name="wave"/> (the 16 kHz copy of <paramref name="source"/>) when
    /// the echo stage left a gate file beside the source and it fits this track; null otherwise,
    /// also when the gate found no speech, and then the track goes the usual way.
    /// </summary>
    private static RegionPlan? PlanSpeechRegions(string source, string wave)
    {
        var gateFile = Path.Combine(Path.GetDirectoryName(source) ?? "", OfflineEchoAudio.GateFile);
        if (!File.Exists(gateFile)) return null;
        try
        {
            using var reader = new WaveFileReader(wave);
            if (reader.WaveFormat.SampleRate != SpeechRegions.SampleRate || reader.WaveFormat.Channels != 1) return null;
            if (SpeechRegions.Gate.TryLoad(gateFile, reader.SampleCount) is not { } gate || gate.Open.Length == 0) return null;
            var audio = new float[reader.SampleCount];
            var samples = reader.ToSampleProvider();
            for (var read = 0; read < audio.Length;)
            {
                var count = samples.Read(audio.AsSpan(read));
                if (count == 0) return null;
                read += count;
            }
            var regions = SpeechRegions.Plan(gate.Runs, audio.Length, audio);
            return regions.Count == 0 ? null : new RegionPlan(audio, gate.Runs, regions);
        }
        catch (Exception exception) when (exception is IOException or InvalidDataException or FormatException) { return null; }
    }

    /// <summary>
    /// One engine run per region, each on a file scaled to the speech level, with the words
    /// moved to where the region lies in the call. transcribe-cli's --batch form would load the
    /// model once too, but it leaves out word times (see <see cref="LocalCliWords"/>), and the
    /// segments, the calls' minutes and the speaker order downstream need them.
    /// </summary>
    private async Task<IReadOnlyList<TranscriptSegment>> TranscribeRegionsAsync(
        Ears ears, string modelPath, RegionPlan plan, string temp, string side, int offsetMs,
        TrackTiming timing, CancellationToken cancellationToken)
    {
        timing.AudioSeconds = plan.Regions.Sum(region => region.Length / (double)SpeechRegions.SampleRate);
        var words = new List<TimedWord>();
        var fallback = new List<TranscriptSegment>();
        var format = new WaveFormat(SpeechRegions.SampleRate, 16, 1);
        for (var index = 0; index < plan.Regions.Count; index++)
        {
            if (index > 0) timing.Progress?.Invoke((double)index / plan.Regions.Count);
            cancellationToken.ThrowIfCancellationRequested();
            var region = plan.Regions[index];
            var path = Path.Combine(temp, $"region-{index:0000}.wav");
            var gain = SpeechRegions.Gain(plan.Audio, region, plan.Open);
            using (var writer = new WaveFileWriter(path, format))
            {
                var block = new short[SpeechRegions.SampleRate];
                for (var position = region.Start; position < region.End;)
                {
                    var count = (int)Math.Min(block.Length, region.End - position);
                    for (var i = 0; i < count; i++)
                        block[i] = (short)Math.Round(Math.Clamp(plan.Audio[position + i] * gain, -1f, 1f) * short.MaxValue);
                    writer.WriteSamples(block, 0, count);
                    position += count;
                }
            }
            var heard = await ears.HearAsync(modelPath, path, cancellationToken).ConfigureAwait(false);
            words.AddRange(heard.Words.Select(word => word with
            {
                StartMs = SpeechRegions.ToTrackMs(region, word.StartMs),
                EndMs = SpeechRegions.ToTrackMs(region, word.EndMs),
            }));
            if (heard is { Words.Count: 0, Text.Length: > 0 })
                fallback.Add(new TranscriptSegment(SpeechRegions.ToTrackMs(region, 0) + offsetMs,
                    region.End * 1000 / SpeechRegions.SampleRate + offsetMs, heard.Text, SpeakerLabels.Raw(side, "")));
            File.Delete(path);
        }
        return LocalCliWords.Segments(words.OrderBy(word => word.StartMs).ToArray()).Select(item => item with
        {
            StartMs = item.StartMs + offsetMs,
            EndMs = item.EndMs + offsetMs,
            Speaker = SpeakerLabels.Raw(side, ""),
        }).Concat(fallback).OrderBy(segment => segment.StartMs).ToArray();
    }

    private static async Task<string> RunCliAsync(string cli, IEnumerable<string> arguments, CancellationToken cancellationToken, Action<string>? stderr = null)
    {
        var start = new ProcessStartInfo(cli)
        {
            UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true,
            CreateNoWindow = true, StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        using var process = Process.Start(start) ?? throw new ProcessingFailure(FailureKind.Environmental,
            T("Could not launch local transcription.", "Не удалось запустить локальную расшифровку."));
        // Batch work only (live speech has its own worker). BelowNormal still
        // yields to the user's apps, but Idle starved ASR on a busy computer.
        try { process.PriorityClass = ProcessPriorityClass.BelowNormal; }
        catch (InvalidOperationException) { }
        using var registration = cancellationToken.Register(() => { try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { } });
        var outputTask = process.StandardOutput.ReadToEndAsync(cancellationToken);
        var errorTask = process.StandardError.ReadToEndAsync(cancellationToken);
        try { await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false); }
        catch (OperationCanceledException) { await process.WaitForExitAsync().ConfigureAwait(false); throw; }
        var output = await outputTask.ConfigureAwait(false);
        var error = await errorTask.ConfigureAwait(false);
        if (process.ExitCode != 0)
            throw new ProcessingFailure(process.ExitCode < 0 ? FailureKind.Environmental : FailureKind.Recording,
                T("Local transcription failed: ", "Локальная расшифровка не удалась: ") + $"({process.ExitCode}) " + error.Trim());
        stderr?.Invoke(error);
        return output;
    }
}

/// <summary>
/// AssemblyAI over aligned two-channel audio: mic on channel 1, the call on
/// channel 2, each diarized on its own. Detection is narrowed to the expected
/// languages rather than pinned, because a pin on the wrong language returns
/// fluent phonetic garbage instead of failing.
/// </summary>
public sealed class AssemblyAiTranscriptionEngine(
    HttpClient httpClient,
    string apiKey,
    IReadOnlyList<string> expectedLanguages,
    string? speechModel,
    bool cache = true,
    IReadOnlyList<string>? keyTerms = null) : ITranscriptionEngine
{
    private const string Service = "AssemblyAI";

    public string Name => "assemblyai";

    private string Model => speechModel ?? "universal";

    public async Task<TranscriptDocument> TranscribeAsync(SessionAudio audio, CancellationToken cancellationToken)
    {
        var temporary = Path.Combine(audio.Directory, ".assemblyai-input.wav");
        try
        {
            string source;
            string side;
            if (audio.BothSides)
            {
                AudioPreprocessor.CreateAlignedStereo16k(
                    audio.Microphone!, audio.System!, audio.MicrophoneOffsetMs, audio.SystemOffsetMs, temporary);
                source = temporary;
                side = "*";
            }
            else
            {
                var only = audio.Only;
                AudioPreprocessor.ConvertToMono16k(only.Path, temporary);
                source = temporary;
                side = only.Side;
            }
            var multichannel = side == "*";
            var shift = audio.BothSides ? Math.Min(audio.MicrophoneOffsetMs, audio.SystemOffsetMs) : audio.Only.OffsetMs;
            var cachePath = cache
                ? ProviderCache.PathFor(audio.CacheDirectory, "assemblyai", "code-switching-v1", Model, string.Join('+', expectedLanguages),
                    multichannel ? "multichannel" : "mono", side, new FileInfo(source).Length.ToString(), CustomWords.Digest(keyTerms))
                : null;

            JsonElement result;
            if (cachePath is not null && File.Exists(cachePath))
                result = JsonDocument.Parse(await File.ReadAllTextAsync(cachePath, cancellationToken).ConfigureAwait(false)).RootElement.Clone();
            else
            {
                var id = await ResumableJobAsync(audio.CacheDirectory, cachePath)
                         ?? await SubmitAsync(source, multichannel, audio.CacheDirectory, cachePath, cancellationToken).ConfigureAwait(false);
                try
                {
                    result = await PollAsync(id, cancellationToken).ConfigureAwait(false);
                }
                catch (ProcessingFailure failure) when (failure.Kind == FailureKind.Recording)
                {
                    // A job that errored or is gone is not resumed: the next attempt submits afresh.
                    File.Delete(Path.Combine(audio.CacheDirectory, ".assemblyai-job.json"));
                    throw;
                }
                if (cachePath is not null)
                    await AtomicFiles.WriteTextAsync(cachePath, result.GetRawText(), cancellationToken).ConfigureAwait(false);
                File.Delete(Path.Combine(audio.CacheDirectory, ".assemblyai-job.json"));
            }
            var segments = Segments(result, side);
            if (shift != 0)
                segments = segments.Select(segment => segment with { StartMs = segment.StartMs + shift, EndMs = segment.EndMs + shift }).ToArray();
            return new TranscriptDocument("assemblyai", Model, DateTimeOffset.UtcNow, SpeakerLabels.Assign(segments));
        }
        finally
        {
            File.Delete(temporary);
        }
    }

    /// <summary>
    /// A job submitted before a crash, polled rather than uploaded and paid for
    /// again — but only with the key that submitted it and for the same request:
    /// another key cannot read it, and a different request is a different job.
    /// </summary>
    private Task<string?> ResumableJobAsync(string directory, string? cachePath)
    {
        var path = Path.Combine(directory, ".assemblyai-job.json");
        if (cachePath is null || !File.Exists(path)) return Task.FromResult<string?>(null);
        try
        {
            using var job = JsonDocument.Parse(File.ReadAllText(path));
            var root = job.RootElement;
            return Task.FromResult(
                root.GetProperty("key").GetString() == ProviderCache.KeyDigest(apiKey) && root.GetProperty("cache").GetString() == Path.GetFileName(cachePath)
                    ? root.GetProperty("id").GetString()
                    : null);
        }
        catch (Exception exception) when (exception is JsonException or KeyNotFoundException or InvalidOperationException)
        {
            return Task.FromResult<string?>(null);
        }
    }

    private async Task<string> SubmitAsync(string source, bool multichannel, string directory, string? cachePath, CancellationToken cancellationToken)
    {
        using var upload = await Http.SendAsync(httpClient, () =>
        {
            var request = new HttpRequestMessage(HttpMethod.Post, "https://api.assemblyai.com/v2/upload");
            request.Headers.TryAddWithoutValidation("authorization", apiKey);
            request.Content = new StreamContent(File.OpenRead(source));
            return request;
        }, Service, cancellationToken).ConfigureAwait(false);
        var uploadUrl = (await upload.Content.ReadFromJsonAsync<JsonElement>(cancellationToken).ConfigureAwait(false))
            .GetProperty("upload_url").GetString();

        var body = RequestBody(uploadUrl!, multichannel, expectedLanguages, speechModel, keyTerms);

        using var created = await Http.SendAsync(httpClient, () =>
        {
            var request = new HttpRequestMessage(HttpMethod.Post, "https://api.assemblyai.com/v2/transcript");
            request.Headers.TryAddWithoutValidation("authorization", apiKey);
            request.Content = JsonContent.Create(body);
            return request;
        }, Service, cancellationToken).ConfigureAwait(false);
        var id = (await created.Content.ReadFromJsonAsync<JsonElement>(cancellationToken).ConfigureAwait(false)).GetProperty("id").GetString()!;
        if (cachePath is not null)
            await AtomicFiles.WriteJsonAsync(Path.Combine(directory, ".assemblyai-job.json"),
                new { id, key = ProviderCache.KeyDigest(apiKey), cache = Path.GetFileName(cachePath) }, cancellationToken).ConfigureAwait(false);
        return id;
    }

    internal static Dictionary<string, object?> RequestBody(string audioUrl, bool multichannel,
        IReadOnlyList<string> expectedLanguages, string? speechModel, IReadOnlyList<string>? keyTerms = null)
    {
        // Universal-2 requires code switching explicitly even on automatic
        // language selection. Keep one request and the existing channel layout.
        var detection = new Dictionary<string, object?> { ["code_switching"] = true };
        if (expectedLanguages.Count > 0)
        {
            detection["expected_languages"] = expectedLanguages;
            detection["fallback_language"] = expectedLanguages[0];
        }
        var body = new Dictionary<string, object?>
        {
            ["audio_url"] = audioUrl,
            ["speaker_labels"] = true,
            ["punctuate"] = true,
            ["format_text"] = true,
            ["language_detection"] = true,
            ["language_detection_options"] = detection,
        };
        if (multichannel) body["multichannel"] = true;
        if (speechModel is not null) body["speech_model"] = speechModel;
        // The user's word list; up to 200 phrases of six words fit every model.
        if (keyTerms is { Count: > 0 }) body["keyterms_prompt"] = keyTerms.Take(200).ToArray();
        return body;
    }

    /// <summary>
    /// A poll is a free GET against a job already paid for, so a failed one is sat
    /// out rather than given up on. A job the service no longer has is dropped, so
    /// the next attempt submits afresh.
    /// </summary>
    private async Task<JsonElement> PollAsync(string id, CancellationToken cancellationToken)
    {
        var failures = 0;
        while (true)
        {
            await Task.Delay(TimeSpan.FromSeconds(3), cancellationToken).ConfigureAwait(false);
            JsonElement result;
            try
            {
                using var response = await Http.SendAsync(httpClient, () =>
                {
                    var request = new HttpRequestMessage(HttpMethod.Get, $"https://api.assemblyai.com/v2/transcript/{id}");
                    request.Headers.TryAddWithoutValidation("authorization", apiKey);
                    return request;
                }, Service, cancellationToken).ConfigureAwait(false);
                result = await response.Content.ReadFromJsonAsync<JsonElement>(cancellationToken).ConfigureAwait(false);
                failures = 0;
            }
            // Sat out: the network dropping or the service busy. Not a refused key,
            // which no amount of waiting fixes.
            catch (ProcessingFailure failure) when ((failure.Kind == FailureKind.Transient || failure.Unreachable) && ++failures < 60)
            {
                await Task.Delay(TimeSpan.FromSeconds(Math.Min(60, 5 * failures)), cancellationToken).ConfigureAwait(false);
                continue;
            }
            var status = result.GetProperty("status").GetString();
            if (status == "completed") return result;
            if (status == "error")
                throw new ProcessingFailure(FailureKind.Recording, "AssemblyAI: " + result.GetProperty("error").GetString());
        }
    }

    private static IReadOnlyList<TranscriptSegment> Segments(JsonElement root, string side)
    {
        if (!root.TryGetProperty("utterances", out var utterances) || utterances.ValueKind != JsonValueKind.Array)
        {
            var text = ReadString(root, "text");
            return string.IsNullOrWhiteSpace(text) ? [] : [new TranscriptSegment(0, 0, text, SpeakerLabels.Raw(side == "*" ? "" : side, ""))];
        }
        return utterances.EnumerateArray().Select(item =>
        {
            var speaker = ReadString(item, "speaker") ?? "";
            var channel = ReadString(item, "channel") ?? (speaker.Length > 0 && char.IsDigit(speaker[0]) ? speaker[..1] : null);
            var voice = speaker.TrimStart('0', '1', '2', '3', '4', '5', '6', '7', '8', '9');
            var itemSide = side != "*" ? side : channel == "1" ? SpeakerLabels.Me : channel == "2" ? SpeakerLabels.Them : "";
            return new TranscriptSegment(ReadLong(item, "start"), ReadLong(item, "end"), ReadString(item, "text") ?? "",
                SpeakerLabels.Raw(itemSide, voice));
        }).Where(item => !string.IsNullOrWhiteSpace(item.Text)).ToArray();
    }

    private static string? ReadString(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString()
        : element.TryGetProperty(name, out value) && value.ValueKind == JsonValueKind.Number ? value.GetRawText() : null;

    private static long ReadLong(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.TryGetInt64(out var result) ? result : 0;
}

/// <summary>
/// OpenAI's diarizing model over one mixed-down file, cut into ten-minute pieces.
/// Its speakers are mapped back onto me and them by comparing each voice's
/// energy in the two tracks, since the mix itself cannot say who was where.
/// </summary>
public sealed class OpenAiTranscriptionEngine(
    HttpClient httpClient,
    string apiKey,
    string model,
    string? languagePin,
    bool cache = true) : ITranscriptionEngine
{
    private const string Service = "OpenAI";

    public string Name => "openai";

    public async Task<TranscriptDocument> TranscribeAsync(SessionAudio audio, CancellationToken cancellationToken)
    {
        var temp = Path.Combine(Path.GetTempPath(), "Amanu", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temp);
        try
        {
            var mixed = Path.Combine(temp, "mixed.wav");
            string? stereo = null;
            var offset = 0;
            string side = "";
            if (audio.BothSides)
            {
                stereo = Path.Combine(temp, "stereo.wav");
                AudioPreprocessor.CreateAlignedStereo16k(
                    audio.Microphone!, audio.System!, audio.MicrophoneOffsetMs, audio.SystemOffsetMs, stereo);
                AudioPreprocessor.ConvertToMono16k(stereo, mixed);
                offset = Math.Min(audio.MicrophoneOffsetMs, audio.SystemOffsetMs);
            }
            else
            {
                var only = audio.Only;
                AudioPreprocessor.ConvertToMono16k(only.Path, mixed);
                side = only.Side;
                offset = only.OffsetMs;
            }

            var parts = AudioPreprocessor.SplitWav(mixed, Path.Combine(temp, "parts"));
            var all = new List<TranscriptSegment>();
            for (var index = 0; index < parts.Count; index++)
            {
                var part = parts[index];
                var cachePath = cache
                    ? ProviderCache.PathFor(audio.CacheDirectory, "openai", model, languagePin ?? "detect", $"{index}/{parts.Count}",
                        new FileInfo(part.Path).Length.ToString())
                    : null;
                string json;
                if (cachePath is not null && File.Exists(cachePath)) json = await File.ReadAllTextAsync(cachePath, cancellationToken).ConfigureAwait(false);
                else
                {
                    json = await TranscribePartAsync(part.Path, cancellationToken).ConfigureAwait(false);
                    if (cachePath is not null) await AtomicFiles.WriteTextAsync(cachePath, json, cancellationToken).ConfigureAwait(false);
                }
                // Voices are named per request, so "A" in one piece is not "A" in the next.
                all.AddRange(Parse(json, part.OffsetSeconds).Select(segment => segment with { Speaker = $"{index}:{segment.Speaker}" }));
            }

            var sides = stereo is null
                ? all.Select(segment => segment.Speaker!).Distinct().ToDictionary(label => label, _ => side)
                : AudioPreprocessor.SideByEnergy(stereo, all);
            var labelled = all.Select(segment => segment with
            {
                StartMs = segment.StartMs + offset,
                EndMs = segment.EndMs + offset,
                Speaker = SpeakerLabels.Raw(sides.GetValueOrDefault(segment.Speaker!, ""), segment.Speaker),
            }).ToArray();
            return new TranscriptDocument("openai", model, DateTimeOffset.UtcNow, SpeakerLabels.Assign(labelled));
        }
        finally
        {
            if (Directory.Exists(temp)) Directory.Delete(temp, recursive: true);
        }
    }

    private async Task<string> TranscribePartAsync(string path, CancellationToken cancellationToken)
    {
        using var response = await Http.SendAsync(httpClient, () =>
        {
            var request = new HttpRequestMessage(HttpMethod.Post, "https://api.openai.com/v1/audio/transcriptions");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
            var content = new MultipartFormDataContent
            {
                { new StringContent(model), "model" },
                { new StringContent("diarized_json"), "response_format" },
                { new StringContent("auto"), "chunking_strategy" },
            };
            if (languagePin is not null) content.Add(new StringContent(languagePin), "language");
            var file = new StreamContent(File.OpenRead(path));
            file.Headers.ContentType = new MediaTypeHeaderValue("audio/wav");
            content.Add(file, "file", Path.GetFileName(path));
            request.Content = content;
            return request;
        }, Service, cancellationToken).ConfigureAwait(false);
        return await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
    }

    private static IReadOnlyList<TranscriptSegment> Parse(string json, double offsetSeconds)
    {
        using var document = JsonDocument.Parse(json);
        if (!document.RootElement.TryGetProperty("segments", out var segments)) return [];
        return segments.EnumerateArray().Select(item => new TranscriptSegment(
            (long)((ReadDouble(item, "start") + offsetSeconds) * 1000),
            (long)((ReadDouble(item, "end") + offsetSeconds) * 1000),
            item.TryGetProperty("text", out var text) ? text.GetString() ?? "" : "",
            item.TryGetProperty("speaker", out var speaker) ? speaker.GetString() ?? "" : ""))
            .Where(segment => !string.IsNullOrWhiteSpace(segment.Text)).ToArray();
    }

    private static double ReadDouble(JsonElement item, string name) =>
        item.TryGetProperty(name, out var value) && value.TryGetDouble(out var result) ? result : 0;
}

/// <summary>ElevenLabs Scribe, each track on its own: the track says the side, diarization the voice.</summary>
public sealed class ElevenLabsTranscriptionEngine(HttpClient httpClient, string apiKey, bool cache = true, IReadOnlyList<string>? keyTerms = null) : ITranscriptionEngine
{
    private const string Service = "ElevenLabs";
    private const string Model = "scribe_v2";

    public string Name => "elevenlabs";

    public async Task<TranscriptDocument> TranscribeAsync(SessionAudio audio, CancellationToken cancellationToken)
    {
        var tracks = audio.BothSides
            ? new[] { (audio.Microphone!, SpeakerLabels.Me, audio.MicrophoneOffsetMs), (audio.System!, SpeakerLabels.Them, audio.SystemOffsetMs) }
            : [audio.Only];
        var all = new List<TranscriptSegment>();
        foreach (var (path, side, offset) in tracks)
        {
            var temp = Path.Combine(audio.Directory, $".elevenlabs-{side}.wav");
            try
            {
                AudioPreprocessor.ConvertToMono16k(path, temp);
                var cachePath = cache ? ProviderCache.PathFor(audio.CacheDirectory, "elevenlabs", Model, side, new FileInfo(temp).Length.ToString(), CustomWords.Digest(keyTerms)) : null;
                string json;
                if (cachePath is not null && File.Exists(cachePath)) json = await File.ReadAllTextAsync(cachePath, cancellationToken).ConfigureAwait(false);
                else
                {
                    using var response = await Http.SendAsync(httpClient, () =>
                    {
                        var request = new HttpRequestMessage(HttpMethod.Post, "https://api.elevenlabs.io/v1/speech-to-text");
                        request.Headers.TryAddWithoutValidation("xi-api-key", apiKey);
                        var content = new MultipartFormDataContent
                        {
                            { new StringContent(Model), "model_id" },
                            { new StringContent("word"), "timestamps_granularity" },
                            { new StringContent("false"), "tag_audio_events" },
                            { new StringContent("true"), "diarize" },
                        };
                        // Up to 100 terms: more would bill a 20 s minimum per request (and +20 % in all).
                        foreach (var term in keyTerms?.Take(100) ?? [])
                            content.Add(new StringContent(term), "keyterms");
                        var file = new StreamContent(File.OpenRead(temp));
                        file.Headers.ContentType = new MediaTypeHeaderValue("audio/wav");
                        content.Add(file, "file", "audio.wav");
                        request.Content = content;
                        return request;
                    }, Service, cancellationToken).ConfigureAwait(false);
                    json = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                    if (cachePath is not null) await AtomicFiles.WriteTextAsync(cachePath, json, cancellationToken).ConfigureAwait(false);
                }
                all.AddRange(Turns(json, side, offset));
            }
            finally
            {
                File.Delete(temp);
            }
        }
        return new TranscriptDocument("elevenlabs", Model, DateTimeOffset.UtcNow,
            SpeakerLabels.Assign(all.OrderBy(segment => segment.StartMs).ToArray()));
    }

    /// <summary>Words joined into turns: one voice, no gap longer than a second and a half.</summary>
    private static IEnumerable<TranscriptSegment> Turns(string json, string side, int offsetMs)
    {
        using var document = JsonDocument.Parse(json);
        var turns = new List<(double Start, double End, StringBuilder Text, string Voice)>();
        string? lastVoice = null;
        if (document.RootElement.TryGetProperty("words", out var words))
        {
            foreach (var word in words.EnumerateArray())
            {
                var type = word.TryGetProperty("type", out var t) ? t.GetString() : "word";
                var text = word.TryGetProperty("text", out var w) ? w.GetString() ?? "" : "";
                var voice = word.TryGetProperty("speaker_id", out var s) && s.ValueKind == JsonValueKind.String ? s.GetString()! : lastVoice ?? "";
                if (type == "spacing")
                {
                    if (turns.Count > 0 && turns[^1].Voice == voice) turns[^1].Text.Append(text);
                    continue;
                }
                if (type != "word") continue;
                var start = word.GetProperty("start").GetDouble();
                var end = word.GetProperty("end").GetDouble();
                lastVoice = voice;
                if (turns.Count > 0 && turns[^1].Voice == voice && start - turns[^1].End <= 1.5)
                {
                    turns[^1].Text.Append(text);
                    turns[^1] = turns[^1] with { End = Math.Max(turns[^1].End, end) };
                }
                else turns.Add((start, end, new StringBuilder(text), voice));
            }
        }
        foreach (var turn in turns)
        {
            var text = turn.Text.ToString().Trim();
            if (text.Length > 0)
                yield return new TranscriptSegment((long)(turn.Start * 1000) + offsetMs, (long)(turn.End * 1000) + offsetMs, text,
                    SpeakerLabels.Raw(side, turn.Voice));
        }
    }
}

/// <summary>
/// Gemini, each track on its own, five minutes at a time: the track says the side, the model's
/// speaker letters say the voice. It is a language model, not a recognizer, so a piece it is
/// handed is short enough for it to keep timestamps straight, and it is off unless asked for.
/// </summary>
public sealed class GeminiTranscriptionEngine(
    HttpClient httpClient, IReadOnlyList<string> apiKeys, IReadOnlyList<string> expectedLanguages, bool cache = true,
    IReadOnlyList<string>? keyTerms = null, IReadOnlyList<TimeSpan>? backoff = null, IReadOnlyList<string>? models = null) : ITranscriptionEngine
{
    private const string Service = "Gemini";

    private readonly GeminiKeyRing keys = new(apiKeys);

    /// <summary>The models in the order they are asked (the Gemini models setting).</summary>
    private readonly IReadOnlyList<string> order = GeminiTranscript.ModelOrder(models);
    private const int PieceSeconds = 300;

    /// <summary>How far recognition is, 0 to 1, after each piece of either track.</summary>
    public Action<double>? Progress { get; set; }

    /// <summary>
    /// What the engine is doing now: a line for the session's log, in English like the rest of it,
    /// and the same news for the status line in the reader's language.
    /// </summary>
    public Action<string, string>? Note { get; set; }

    /// <summary>
    /// The longest one request may take. The shared client allows 30 minutes, made for long uploads.
    /// In step 6 of the roadmap a five-minute piece took 26 to 372 seconds on the free key, so a request
    /// still open after seven minutes is taken as stuck, and the next model is asked instead.
    /// </summary>
    public TimeSpan RequestTimeout { get; set; } = TimeSpan.FromMinutes(7);

    /// <summary>The status <see cref="SendAsync"/> gives a request that ran out of <see cref="RequestTimeout"/>.</summary>
    private const int TimedOut = 408;

    /// <summary>What a busy service is given before the next try: three tries, then the fallback model once.</summary>
    private static readonly TimeSpan[] DefaultBackoff = [TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(15), TimeSpan.FromSeconds(45)];

    public string Name => "gemini";

    public async Task<TranscriptDocument> TranscribeAsync(SessionAudio audio, CancellationToken cancellationToken)
    {
        var tracks = audio.BothSides
            ? new[] { (audio.Microphone!, SpeakerLabels.Me, audio.MicrophoneOffsetMs), (audio.System!, SpeakerLabels.Them, audio.SystemOffsetMs) }
            : [audio.Only];
        var prompt = GeminiTranscript.Prompt(expectedLanguages, keyTerms);
        var all = new List<TranscriptSegment>();
        // Once a model has used up its tries, the rest of the session starts with the next one:
        // asking a model that has just given up, for every remaining piece, would add minutes for nothing.
        var firstUsable = 0;
        // The latest model in the order that answered any piece, and the name it gave.
        var weakest = -1;
        string? weakestAnswer = null;
        for (var trackIndex = 0; trackIndex < tracks.Length; trackIndex++)
        {
            var (path, side, offset) = tracks[trackIndex];
            var work = Path.Combine(audio.Directory, $".gemini-{side}");
            try
            {
                Directory.CreateDirectory(work);
                var wave = Path.Combine(work, "track.wav");
                AudioPreprocessor.ConvertToMono16k(path, wave);
                var pieces = AudioPreprocessor.SplitWithContext(wave, work, PieceSeconds, 1, null, null);
                for (var index = 0; index < pieces.Count; index++)
                {
                    var piece = pieces[index];
                    var where = $"{side} piece {index + 1} of {pieces.Count}";
                    var whereShown = T($"{side} piece {index + 1} of {pieces.Count}", $"{side}: часть {index + 1} из {pieces.Count}");
                    cancellationToken.ThrowIfCancellationRequested();
                    var length = new FileInfo(piece.Path).Length.ToString();
                    var number = index.ToString();
                    string? CachePath(string model) => cache
                        ? ProviderCache.PathFor(audio.CacheDirectory, "gemini", model, side, number, length, CustomWords.Digest(keyTerms))
                        : null;
                    string? body = null;
                    var asked = 0;
                    for (var m = 0; m < order.Count; m++)
                    {
                        if (CachePath(order[m]) is { } cached && File.Exists(cached))
                        {
                            body = await File.ReadAllTextAsync(cached, cancellationToken).ConfigureAwait(false);
                            asked = m;
                            Note?.Invoke($"gemini {where}: kept answer from {order[m]} reused",
                                T($"Gemini: {whereShown}, answer kept from an earlier pass", $"Gemini: {whereShown}, ответ из прошлой попытки"));
                            break;
                        }
                    }
                    if (body is null)
                    {
                        var wavBytes = await File.ReadAllBytesAsync(piece.Path, cancellationToken).ConfigureAwait(false);
                        (body, asked) = await AskAsync(GeminiTranscript.RequestBody(prompt, wavBytes), firstUsable, where, whereShown, cancellationToken).ConfigureAwait(false);
                        firstUsable = asked;
                        if (CachePath(order[asked]) is { } cachePath) await AtomicFiles.WriteTextAsync(cachePath, body, cancellationToken).ConfigureAwait(false);
                    }
                    Progress?.Invoke((trackIndex + (index + 1.0) / pieces.Count) / tracks.Length);
                    var (text, version) = GeminiTranscript.ReadResponse(body);
                    if (asked > weakest)
                    {
                        weakest = asked;
                        weakestAnswer = string.IsNullOrWhiteSpace(version) ? order[asked] : version;
                    }
                    all.AddRange(GeminiTranscript.Segments(text, side, piece.OffsetMs, piece.StartMs, piece.EndMs)
                        .Select(segment => segment with { StartMs = segment.StartMs + offset, EndMs = segment.EndMs + offset }));
                }
            }
            finally
            {
                if (Directory.Exists(work)) Directory.Delete(work, recursive: true);
            }
        }
        // One model name has to describe the whole transcript. The latest model in the order that answered
        // any piece is the one named: it is the one asked last, and the reader should know it was used.
        return new TranscriptDocument("gemini", weakestAnswer ?? order[0], DateTimeOffset.UtcNow,
            SpeakerLabels.Assign(all.OrderBy(segment => segment.StartMs).ToArray()));
    }

    /// <summary>
    /// The body of a successful answer and the place in the order of the model that gave it. The first
    /// model is tried again after each back-off delay; every later one is asked once, since it is only
    /// reached when the one before it has given up.
    /// </summary>
    private async Task<(string Body, int Model)> AskAsync(string requestBody, int start, string where, string whereShown, CancellationToken cancellationToken)
    {
        var delays = backoff ?? DefaultBackoff;
        ProcessingFailure? busy = null;
        for (var m = start; m < order.Count; m++)
        {
            var model = order[m];
            for (var attempt = 0; ; attempt++)
            {
                Note?.Invoke($"gemini {where}: asking {model}" + (attempt > 0 ? $" (try {attempt + 1})" : ""),
                    T($"Gemini: {whereShown}, asking {model}…", $"Gemini: {whereShown}, спрашиваю {model}…"));
                var watch = Stopwatch.StartNew();
                var status = 0;
                var (body, failure) = await keys.SendAsync(async key =>
                {
                    var answer = await SendAsync(model, key, requestBody, cancellationToken).ConfigureAwait(false);
                    status = answer.Status;
                    return answer;
                }).ConfigureAwait(false);
                var took = $"{watch.Elapsed.TotalSeconds:0} s";
                if (body is not null)
                {
                    Note?.Invoke($"gemini {where}: {model} answered in {took}",
                        T($"Gemini: {whereShown} done by {model} in {took}", $"Gemini: {whereShown} готова, {model}, {took}"));
                    return (body, m);
                }
                busy = failure;
                var next = m + 1 < order.Count ? order[m + 1] : null;
                // A stuck model is not asked again: three more tries would cost minutes each.
                var retry = m == 0 && status != TimedOut && attempt < delays.Count;
                var reason = status == TimedOut ? $"no answer after {took}" : $"busy (HTTP {status}) after {took}";
                var reasonShown = status == TimedOut ? T($"no answer after {took}", $"нет ответа за {took}") : T($"busy (HTTP {status})", $"занята (HTTP {status})");
                var then = retry ? $"trying again in {delays[attempt].TotalSeconds:0} s" : next is null ? "no model left" : $"trying {next}";
                var thenShown = retry ? T($"trying again in {delays[attempt].TotalSeconds:0} s", $"повтор через {delays[attempt].TotalSeconds:0} с")
                    : next is null ? T("no model left", "моделей больше нет") : T($"trying {next}", $"пробую {next}");
                Note?.Invoke($"gemini {where}: {model} {reason}; {then}", T($"Gemini: {model} {reasonShown}; {thenShown}", $"Gemini: {model} {reasonShown}; {thenShown}"));
                if (!retry) break;
                await Task.Delay(delays[attempt], cancellationToken).ConfigureAwait(false);
            }
        }
        throw busy!;
    }

    /// <summary>One request: the body, or the failure and status when 429, 500 or 503 says the service is busy; any other failure is thrown.</summary>
    private async Task<(string? Body, ProcessingFailure? Busy, int Status)> SendAsync(string model, string apiKey, string requestBody, CancellationToken cancellationToken)
    {
        HttpResponseMessage response;
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(RequestTimeout);
        try
        {
            using var message = new HttpRequestMessage(HttpMethod.Post, $"https://generativelanguage.googleapis.com/v1beta/models/{model}:generateContent");
            // The key goes in a header: a URL ends up in logs and in exception messages.
            message.Headers.TryAddWithoutValidation("x-goog-api-key", apiKey);
            message.Content = new StringContent(requestBody, Encoding.UTF8, "application/json");
            response = await httpClient.SendAsync(message, limit.Token).ConfigureAwait(false);
        }
        catch (HttpRequestException exception)
        {
            throw ProcessingFailure.FromHttp(Service, null, exception.Message);
        }
        catch (OperationCanceledException exception) when (!cancellationToken.IsCancellationRequested)
        {
            // A stuck request counts as a busy model, so the next model in the order is asked.
            return (null, new ProcessingFailure(FailureKind.Transient, T($"{Service} timed out", $"{Service} не ответил вовремя"), exception), TimedOut);
        }
        using (response)
        {
            string text;
            try { text = await response.Content.ReadAsStringAsync(limit.Token).ConfigureAwait(false); }
            catch (OperationCanceledException exception) when (!cancellationToken.IsCancellationRequested)
            {
                return (null, new ProcessingFailure(FailureKind.Transient, T($"{Service} timed out", $"{Service} не ответил вовремя"), exception), TimedOut);
            }
            if (response.IsSuccessStatusCode) return (text, null, 200);
            var status = (int)response.StatusCode;
            var failure = ProcessingFailure.FromHttp(Service, status, text);
            if (status is 429 or 500 or 503) return (null, failure, status);
            throw failure;
        }
    }
}
