using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Amanu.Core.Processing;
using NAudio.Wave;

namespace Amanu.App;

/// <summary>
/// The recognition engine in a child process that stays open for a whole track.
/// transcribe-cli loads its model again for every file, and a mic track is cut into
/// one file per speech region, so most of the time went into loading. This process
/// loads each model once. It is a process of its own because a native crash must not
/// take the recorder down; the caller then goes back to transcribe-cli.
/// </summary>
internal sealed class SpeechEngineWorker : IAsyncDisposable
{
    public const string Argument = "--speech-engine";
    private const string Prefix = "AmanuEngine:";
    private readonly Process process;
    private readonly Task errors;
    private readonly StringBuilder errorText = new();

    private sealed record Request(string Model, string Path, string? Language);
    private sealed record Reply(HeardPiece? Piece, string? Error = null);

    private SpeechEngineWorker(Process process)
    {
        this.process = process;
        errors = DrainErrorsAsync();
    }

    /// <summary>What the engine wrote about itself so far; it names the backend that really runs.</summary>
    public string Log { get { lock (errorText) return errorText.ToString(); } }

    /// <summary>Starts the process, or returns null where this installation has no Amanu.exe or library beside the CLI.</summary>
    public static SpeechEngineWorker? TryStart(string cli, string backend, string threads)
    {
        var runtime = Path.GetDirectoryName(cli)!;
        var executable = Path.Combine(Path.GetDirectoryName(runtime) ?? "", "Amanu.exe");
        if (!File.Exists(executable) || !File.Exists(Path.Combine(runtime, "transcribe.dll"))) return null;
        var utf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
        var start = new ProcessStartInfo(executable)
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardInputEncoding = utf8, StandardOutputEncoding = utf8, StandardErrorEncoding = utf8,
        };
        foreach (var argument in new[] { Argument, runtime, backend, threads }) start.ArgumentList.Add(argument);
        try
        {
            var process = Process.Start(start);
            if (process is null) return null;
            // The same priority as transcribe-cli: it yields to the user's apps, but does not starve.
            try { process.PriorityClass = ProcessPriorityClass.BelowNormal; }
            catch (Exception exception) when (exception is Win32Exception or InvalidOperationException) { }
            return new SpeechEngineWorker(process);
        }
        catch (Win32Exception) { return null; }
    }

    /// <summary>Hears one 16 kHz mono 16-bit file. Any failure is an IOException; the worker is then of no more use.</summary>
    public async Task<HeardPiece> HearAsync(string model, string wave, string? language, CancellationToken token)
    {
        try
        {
            await process.StandardInput.WriteLineAsync(JsonSerializer.Serialize(new Request(model, wave, language)).AsMemory(), token).ConfigureAwait(false);
            await process.StandardInput.FlushAsync(token).ConfigureAwait(false);
            while (true)
            {
                var line = await process.StandardOutput.ReadLineAsync(token).ConfigureAwait(false)
                    ?? throw new IOException("The speech engine exited unexpectedly.");
                if (!line.StartsWith(Prefix, StringComparison.Ordinal)) continue;
                var reply = JsonSerializer.Deserialize<Reply>(line[Prefix.Length..]);
                return reply?.Piece ?? throw new IOException(reply?.Error ?? "The speech engine gave no answer.");
            }
        }
        catch (Exception exception) when (exception is InvalidOperationException or JsonException)
        {
            throw new IOException(exception.Message, exception);
        }
    }

    private async Task DrainErrorsAsync()
    {
        while (await process.StandardError.ReadLineAsync().ConfigureAwait(false) is { } line)
            lock (errorText)
                if (errorText.Length < 20_000) errorText.AppendLine(line);
    }

    public async ValueTask DisposeAsync()
    {
        try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
        catch (Exception exception) when (exception is InvalidOperationException or Win32Exception) { }
        await process.WaitForExitAsync().ConfigureAwait(false);
        await errors.ConfigureAwait(false);
        process.Dispose();
    }

    /// <summary>The child's side: `Amanu.exe --speech-engine runtime backend threads`, one JSON request per line.</summary>
    public static int Main(string[] arguments)
    {
        using var output = new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false)) { AutoFlush = true };
        using var input = new StreamReader(Console.OpenStandardInput(), new UTF8Encoding(false));
        void Answer(Reply reply) => output.WriteLine(Prefix + JsonSerializer.Serialize(reply));
        var loaded = new Dictionary<string, SpeechEngineLibrary>(StringComparer.OrdinalIgnoreCase);
        try
        {
            while (input.ReadLine() is { } line)
            {
                var request = JsonSerializer.Deserialize<Request>(line) ?? throw new InvalidDataException("Empty request.");
                if (!loaded.TryGetValue(request.Model, out var engine))
                    loaded[request.Model] = engine = new SpeechEngineLibrary(arguments[1], request.Model, arguments[2], int.Parse(arguments[3], System.Globalization.CultureInfo.InvariantCulture));
                Answer(new Reply(engine.Hear(ReadSamples(request.Path), request.Language)));
            }
            return 0;
        }
        catch (Exception exception) { Answer(new Reply(null, exception.Message)); return 1; }
        finally { foreach (var engine in loaded.Values) engine.Dispose(); }
    }

    private static float[] ReadSamples(string path)
    {
        using var reader = new WaveFileReader(path);
        if (reader.WaveFormat is not { SampleRate: 16_000, Channels: 1, BitsPerSample: 16 })
            throw new InvalidDataException("The speech engine hears 16 kHz mono 16-bit files only.");
        var bytes = new byte[reader.Length];
        reader.ReadExactly(bytes);
        var pcm = MemoryMarshal.Cast<byte, short>(bytes);
        var samples = new float[pcm.Length];
        for (var index = 0; index < samples.Length; index++) samples[index] = pcm[index] / 32768f;
        return samples;
    }
}

/// <summary>
/// transcribe.cpp 0.1.3 from `local-runtime`, called as a library. It runs only in the child
/// process: `live-runtime` holds another version of the same DLL with other struct layouts.
/// </summary>
internal sealed unsafe class SpeechEngineLibrary : IDisposable
{
    private const int TokenTimestamps = 4;
    private static bool initialized;
    private IntPtr model;
    private IntPtr session;

    public SpeechEngineLibrary(string runtime, string modelPath, string backend, int threads)
    {
        if (!initialized)
        {
            NativeLibrary.SetDllImportResolver(typeof(SpeechEngineLibrary).Assembly, (name, assembly, _) =>
                name == Native.Library ? NativeLibrary.Load(Path.Combine(runtime, "transcribe.dll"),
                    assembly, DllImportSearchPath.UseDllDirectoryForDependencies) : IntPtr.Zero);
            // A size that differs means another engine version: reading its answers would give garbage.
            CheckSize(0, sizeof(LoadParams));
            CheckSize(1, sizeof(SessionParams));
            CheckSize(2, sizeof(RunParams));
            CheckSize(7, sizeof(Word));
            CheckSize(8, sizeof(Token));
            Check(Native.transcribe_init_backends(runtime));
            initialized = true;
        }
        try
        {
            var load = new LoadParams(); Native.transcribe_model_load_params_init(ref load);
            load.backend = backend == "vulkan" ? 3 : 1;
            Check(Native.transcribe_model_load_file(modelPath, ref load, out model));
            var parameters = new SessionParams(); Native.transcribe_session_params_init(ref parameters);
            parameters.n_threads = Math.Max(1, threads);
            Check(Native.transcribe_session_init(model, ref parameters, out session));
        }
        catch { Dispose(); throw; }
    }

    public HeardPiece Hear(float[] samples, string? language)
    {
        var run = new RunParams(); Native.transcribe_run_params_init(ref run);
        run.timestamps = TokenTimestamps;
        run.language = string.IsNullOrWhiteSpace(language) ? IntPtr.Zero : Marshal.StringToCoTaskMemUTF8(language);
        try { fixed (float* pcm = samples) Check(Native.transcribe_run(session, pcm, samples.Length, ref run)); }
        finally { Marshal.FreeCoTaskMem(run.language); }

        var words = new List<TimedWord>();
        for (var index = 0; index < Native.transcribe_n_words(session); index++)
        {
            var word = new Word { size = (ulong)sizeof(Word) };
            Check(Native.transcribe_get_word(session, index, ref word));
            var text = Marshal.PtrToStringUTF8(word.text)?.Trim();
            if (!string.IsNullOrEmpty(text)) words.Add(new TimedWord(word.t0_ms, word.t1_ms, text));
        }
        var tokens = Native.transcribe_n_tokens(session);
        double sureness = 0;
        for (var index = 0; index < tokens; index++)
        {
            var token = new Token { size = (ulong)sizeof(Token) };
            Check(Native.transcribe_get_token(session, index, ref token));
            sureness += token.p;
        }
        return new HeardPiece((Marshal.PtrToStringUTF8(Native.transcribe_full_text(session)) ?? "").Trim(), words, tokens == 0 ? 0 : sureness / tokens);
    }

    public void Dispose()
    {
        if (session != IntPtr.Zero) { Native.transcribe_session_free(session); session = IntPtr.Zero; }
        if (model != IntPtr.Zero) { Native.transcribe_model_free(model); model = IntPtr.Zero; }
    }

    private static void CheckSize(int id, int expected)
    {
        if (Native.transcribe_abi_struct_size(id) != (nuint)expected)
            throw new InvalidDataException($"Speech engine ABI mismatch (struct {id}).");
    }

    private static void Check(int status)
    {
        if (status != 0) throw new InvalidDataException("Speech engine: " + Marshal.PtrToStringUTF8(Native.transcribe_status_string(status)));
    }

    [StructLayout(LayoutKind.Sequential)] private struct LoadParams { public ulong size; public int backend, gpu_device; }
    [StructLayout(LayoutKind.Sequential)] private struct SessionParams { public ulong size; public int n_threads, kv_type, n_ctx; }
    [StructLayout(LayoutKind.Sequential)] private struct RunParams
    {
        public ulong size; public int task, timestamps, pnc, itn;
        public IntPtr language, target_language; public byte keep_special_tags; public IntPtr family; public int spec_k_drafts;
    }
    [StructLayout(LayoutKind.Sequential)] private struct Word
    {
        public ulong size; public long t0_ms, t1_ms; public int seg_index, first_token, n_tokens; public IntPtr text;
    }
    [StructLayout(LayoutKind.Sequential)] private struct Token
    {
        public ulong size; public int id; public float p; public long t0_ms, t1_ms; public int seg_index, word_index; public IntPtr text;
    }

    private static class Native
    {
        public const string Library = "amanu-local-transcribe";
        [DllImport(Library)] public static extern IntPtr transcribe_status_string(int status);
        [DllImport(Library)] public static extern nuint transcribe_abi_struct_size(int id);
        [DllImport(Library)] public static extern int transcribe_init_backends([MarshalAs(UnmanagedType.LPUTF8Str)] string directory);
        [DllImport(Library)] public static extern void transcribe_model_load_params_init(ref LoadParams parameters);
        [DllImport(Library)] public static extern int transcribe_model_load_file([MarshalAs(UnmanagedType.LPUTF8Str)] string path, ref LoadParams parameters, out IntPtr model);
        [DllImport(Library)] public static extern void transcribe_model_free(IntPtr model);
        [DllImport(Library)] public static extern void transcribe_session_params_init(ref SessionParams parameters);
        [DllImport(Library)] public static extern int transcribe_session_init(IntPtr model, ref SessionParams parameters, out IntPtr session);
        [DllImport(Library)] public static extern void transcribe_session_free(IntPtr session);
        [DllImport(Library)] public static extern void transcribe_run_params_init(ref RunParams parameters);
        [DllImport(Library)] public static extern int transcribe_run(IntPtr session, float* pcm, int count, ref RunParams parameters);
        [DllImport(Library)] public static extern int transcribe_n_words(IntPtr session);
        [DllImport(Library)] public static extern int transcribe_n_tokens(IntPtr session);
        [DllImport(Library)] public static extern int transcribe_get_word(IntPtr session, int index, ref Word word);
        [DllImport(Library)] public static extern int transcribe_get_token(IntPtr session, int index, ref Token token);
        [DllImport(Library)] public static extern IntPtr transcribe_full_text(IntPtr session);
    }
}
