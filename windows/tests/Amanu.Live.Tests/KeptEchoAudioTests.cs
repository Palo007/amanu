using System.Text.Json;
using Amanu.App;
using Amanu.Core.Configuration;
using Amanu.Core.Processing;
using NAudio.Wave;
using Xunit;

namespace Amanu.Live.Tests;

public sealed class KeptEchoAudioTests
{
    private sealed class PassBackend : IEchoCancellationBackend
    {
        public int SampleRate => 16_000;
        public int HopSize => 256;
        public void Process(ReadOnlySpan<float> microphone, ReadOnlySpan<float> reference, Span<float> output) => microphone.CopyTo(output);
        public void Dispose() { }
    }

    private static string Tone(string path, double seconds, double hz)
    {
        using var writer = new WaveFileWriter(path, new WaveFormat(16_000, 16, 1));
        var samples = new short[(int)(seconds * 16_000)];
        for (var i = 0; i < samples.Length; i++) samples[i] = (short)(8000 * Math.Sin(2 * Math.PI * hz * i / 16_000));
        writer.WriteSamples(samples, 0, samples.Length);
        return path;
    }

    private static float[] Samples(string path)
    {
        using var reader = new WaveFileReader(path);
        var provider = reader.ToSampleProvider();
        var samples = new float[reader.SampleCount];
        var read = 0;
        while (read < samples.Length)
        {
            var count = provider.Read(samples.AsSpan(read));
            if (count == 0) break;
            read += count;
        }
        return samples;
    }

    private sealed record Kept(string Directory, SessionAudio Audio, OfflineEchoAudio.Result Prepared, EchoCancellationRecord Echo, float[] Mic, float[] System);

    private static Kept KeepOne()
    {
        var directory = System.IO.Directory.CreateTempSubdirectory("amanu-kept").FullName;
        var audio = new SessionAudio(directory, "t", Tone(Path.Combine(directory, "mic.wav"), 1.2, 300),
            Tone(Path.Combine(directory, "system.wav"), 1.0, 440), null, 20, 0);
        var prepared = OfflineEchoAudio.Prepare(audio, _ => new PassBackend(), CancellationToken.None);
        var echo = new EchoCancellationRecord(LocalVqeAssets.Default.ProcessorVersion,
            prepared.ModelRan ? LocalVqeAssets.Default.Sha256 : null, EchoCanceller.SampleRate, prepared.Frames, Mode: "sonora");
        OfflineEchoAudio.Keep(prepared, directory, echo, CancellationToken.None);
        // The pass goes on with its own copy; the kept folder is for the next one.
        Assert.True(File.Exists(prepared.Microphone));
        return new Kept(directory, audio, prepared, echo, Samples(prepared.Microphone), Samples(prepared.System));
    }

    private static string KeptFolder(Kept kept) => Path.Combine(kept.Directory, OfflineEchoAudio.KeptFolder);

    [Fact]
    public void Only_the_mic_is_kept_and_a_later_pass_gets_both_tracks_back()
    {
        var kept = KeepOne();
        try
        {
            var files = System.IO.Directory.GetFiles(KeptFolder(kept)).Select(path => Path.GetFileName(path)!).Order().ToArray();
            Assert.Equal(["kept.json", OfflineEchoAudio.KeptMicrophone], files);

            kept.Prepared.Delete();
            var found = OfflineEchoAudio.TryReuse(kept.Directory, kept.Audio);
            Assert.NotNull(found);
            var reused = found.Value.Audio;
            Assert.Equal(kept.Prepared.OffsetMs, reused.OffsetMs);
            Assert.Equal(kept.Prepared.Frames, reused.Frames);
            Assert.Equal(kept.Echo, found.Value.Echo);
            Assert.NotEqual(KeptFolder(kept), reused.Directory);

            // The mic comes back as the 16-bit copy of what the pass heard, the call track exactly.
            var mic = Samples(reused.Microphone);
            Assert.Equal(kept.Mic.Length, mic.Length);
            for (var index = 0; index < mic.Length; index++) Assert.True(Math.Abs(kept.Mic[index] - mic[index]) <= 1f / 32768, $"mic sample {index}");
            Assert.Equal(kept.System, Samples(reused.System));

            // The reused copy is the pass's to clean up; the kept FLAC stays.
            reused.Delete();
            Assert.True(File.Exists(Path.Combine(KeptFolder(kept), OfflineEchoAudio.KeptMicrophone)));
        }
        finally { System.IO.Directory.Delete(kept.Directory, recursive: true); }
    }

    [Fact]
    public void Wavs_kept_by_an_earlier_version_are_reused_and_turned_into_flac()
    {
        var kept = KeepOne();
        try
        {
            var folder = KeptFolder(kept);
            File.Delete(Path.Combine(folder, OfflineEchoAudio.KeptMicrophone));
            using (var writer = new WaveFileWriter(Path.Combine(folder, "mic.wav"), new WaveFormat(16_000, 16, 1)))
                foreach (var sample in kept.Mic) writer.WriteSample(sample);
            File.Copy(kept.Prepared.System, Path.Combine(folder, "system.wav"));
            kept.Prepared.Delete();

            var found = OfflineEchoAudio.TryReuse(kept.Directory, kept.Audio);
            Assert.NotNull(found);
            Assert.Equal(kept.Mic.Length, Samples(found.Value.Audio.Microphone).Length);
            Assert.True(File.Exists(Path.Combine(folder, OfflineEchoAudio.KeptMicrophone)));
            Assert.False(File.Exists(Path.Combine(folder, "mic.wav")));
            Assert.False(File.Exists(Path.Combine(folder, "system.wav")));
            found.Value.Audio.Delete();
            Assert.NotNull(OfflineEchoAudio.TryReuse(kept.Directory, kept.Audio));
        }
        finally { System.IO.Directory.Delete(kept.Directory, recursive: true); }
    }

    [Fact]
    public void A_damaged_flac_is_not_reused()
    {
        var kept = KeepOne();
        try
        {
            var flac = Path.Combine(KeptFolder(kept), OfflineEchoAudio.KeptMicrophone);
            var bytes = File.ReadAllBytes(flac);
            bytes[bytes.Length / 2] ^= 0x55;
            File.WriteAllBytes(flac, bytes);
            Assert.Null(OfflineEchoAudio.TryReuse(kept.Directory, kept.Audio));
        }
        finally { System.IO.Directory.Delete(kept.Directory, recursive: true); }
    }

    [Fact]
    public void A_retranscription_keeps_the_audio_but_drops_provider_answers_unless_told_not_to()
    {
        var kept = KeepOne();
        try
        {
            var cache = Path.Combine(KeptFolder(kept), ".cache-test-0.json");
            File.WriteAllText(cache, "{}");
            OfflineEchoAudio.Clear(kept.Directory, keepCleaned: true);
            Assert.False(File.Exists(cache));
            Assert.False(System.IO.Directory.Exists(kept.Prepared.Directory));
            Assert.NotNull(OfflineEchoAudio.TryReuse(kept.Directory, kept.Audio));

            OfflineEchoAudio.Clear(kept.Directory, keepCleaned: false);
            Assert.False(System.IO.Directory.Exists(KeptFolder(kept)));
            Assert.Null(OfflineEchoAudio.TryReuse(kept.Directory, kept.Audio));
        }
        finally { System.IO.Directory.Delete(kept.Directory, recursive: true); }
    }

    [Fact]
    public void Audio_kept_by_another_echo_remover_revision_is_not_reused()
    {
        var kept = KeepOne();
        try
        {
            var manifest = Path.Combine(KeptFolder(kept), "kept.json");
            File.WriteAllText(manifest, File.ReadAllText(manifest).Replace(LocalVqeAssets.Default.ProcessorVersion, "older-revision"));
            Assert.Null(OfflineEchoAudio.TryReuse(kept.Directory, kept.Audio));
        }
        finally { System.IO.Directory.Delete(kept.Directory, recursive: true); }
    }

    [Fact]
    public void Audio_kept_by_the_other_echo_model_is_not_reused()
    {
        var kept = KeepOne();
        try
        {
            Assert.NotNull(OfflineEchoAudio.TryReuse(kept.Directory, kept.Audio, LocalVqeAssets.Default));
            Assert.Null(OfflineEchoAudio.TryReuse(kept.Directory, kept.Audio, LocalVqeAssets.Fast));
        }
        finally { System.IO.Directory.Delete(kept.Directory, recursive: true); }
    }

    [Fact]
    public void Keeping_is_on_by_default()
    {
        Assert.True(new AppSettings().KeepEchoCleanedAudio);
        Assert.False(JsonSerializer.Deserialize<AppSettings>("""{"keep_echo_cleaned_audio": false}""")!.KeepEchoCleanedAudio);
    }
}
