using System.Net;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using Any2Hevc.Ai;
using Any2Hevc.Subs;
using Xunit;
using Xunit.Abstractions;

namespace Any2Hevc.Tests;

/// <summary>Needs a small GGUF model with its mmproj (ANY2HEVC_AI_MODEL=model.gguf;mmproj.gguf); downloads the llama.cpp runtime.</summary>
public sealed class AiFactAttribute : FactAttribute
{
    public AiFactAttribute()
    {
        if (Environment.GetEnvironmentVariable("ANY2HEVC_AI_MODEL") is not { Length: > 0 }) Skip = "set ANY2HEVC_AI_MODEL=model.gguf;mmproj.gguf";
    }
}

public class AiCatalogTests
{
    [Fact]
    public void PicksTheBiggestModelThatFits()
    {
        Assert.Equal("qwen3.8-27b", AiCatalog.ForVram(32).Id);
        Assert.Equal("qwen3.8-27b", AiCatalog.ForVram(24).Id);
        Assert.Equal("qwen3.5-9b", AiCatalog.ForVram(12).Id);
        Assert.Equal("qwen3.5-4b", AiCatalog.ForVram(6).Id);
        Assert.Equal("qwen3.5-4b", AiCatalog.ForVram(0).Id);
    }

    [Fact]
    public void RuntimesTryBestFirst()
    {
        var names = AiCatalog.Runtimes(nvidia: true).Select(r => r.Backend).ToList();
        if (OperatingSystem.IsWindows()) Assert.Equal(new[] { "cuda", "vulkan", "cpu" }, names);
        else Assert.Equal(new[] { "cpu" }, names);
        Assert.All(AiCatalog.Models, m => Assert.Equal(64, m.Sha256.Length));
    }
}

public class DownloadTests
{
    [Fact]
    public async Task ResumesAndChecksTheChecksum()
    {
        TestEnv.Init();
        var data = new byte[3_000_000];
        new Random(7).NextBytes(data);
        var sha = Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();
        int requests = 0;
        bool cut = true;
        using var server = new FakeRangeServer(data, () => { requests++; var c = cut; cut = false; return c; });
        var dir = TestEnv.NewDir("dl");
        var host = new AiHost(dir, _ => { });
        int changes = 0;
        host.Changed += () => changes++;
        var target = Path.Combine(dir, "model.gguf");
        await host.FetchAsync(server.Url + "/model.gguf", target, data.Length, sha, default);
        Assert.Equal(data, await File.ReadAllBytesAsync(target));
        // Speech-to-text downloads its tool this way while the AI is running: the AI must stay "ready".
        Assert.Equal(0, changes);
        Assert.Equal(AiState.Off, host.State);
        Assert.True(requests >= 2); // the first transfer was cut off and resumed
        Assert.Contains(server.Ranges, r => r > 0);

        // A damaged download is thrown away, never used.
        var bad = Path.Combine(dir, "bad.gguf");
        await Assert.ThrowsAnyAsync<IOException>(() => host.FetchAsync(server.Url + "/model.gguf", bad, data.Length, new string('0', 64), default));
        Assert.False(File.Exists(bad));
    }
}

/// <summary>Serves one file with HTTP range support; can cut the first transfer short.</summary>
sealed class FakeRangeServer : IDisposable
{
    readonly HttpListener _l = new();
    public string Url { get; }
    public List<long> Ranges { get; } = new();

    public FakeRangeServer(byte[] data, Func<bool> cutThisOne)
    {
        Url = $"http://localhost:{20000 + Random.Shared.Next(20000)}";
        _l.Prefixes.Add(Url + "/");
        _l.Start();
        _ = Task.Run(async () =>
        {
            while (_l.IsListening)
            {
                HttpListenerContext c;
                try { c = await _l.GetContextAsync(); } catch { return; }
                long from = 0;
                var range = c.Request.Headers["Range"];
                if (range is not null && range.StartsWith("bytes=")) from = long.Parse(range[6..].Split('-')[0]);
                lock (Ranges) Ranges.Add(from);
                c.Response.StatusCode = from > 0 ? 206 : 200;
                c.Response.ContentLength64 = data.Length - from;
                bool cut = cutThisOne();
                try
                {
                    await c.Response.OutputStream.WriteAsync(data.AsMemory((int)from, cut ? (data.Length - (int)from) / 3 : data.Length - (int)from));
                    if (cut) { c.Response.Abort(); continue; }
                    c.Response.Close();
                }
                catch { }
            }
        });
    }

    public void Dispose() { try { _l.Stop(); } catch { } }
}

[Collection("ffmpeg")]
public class AiLiveTests : IAsyncLifetime
{
    readonly ITestOutputHelper _out;
    AiHost? _host;
    public AiLiveTests(ITestOutputHelper output) { _out = output; TestEnv.Init(); }

    public async Task InitializeAsync()
    {
        if (Environment.GetEnvironmentVariable("ANY2HEVC_AI_MODEL") is not { Length: > 0 } spec) return;
        var parts = spec.Split(';');
        _host = new AiHost(Path.Combine(Path.GetTempPath(), "any2hevc-ai-test"), l => _out.WriteLine(l));
        await _host.StartAsync(testModel: (parts[0], parts[1]));
    }

    public async Task DisposeAsync()
    {
        if (_host is not null) await _host.StopAsync();
    }

    static byte[] Frame(string lavfi)
    {
        var dir = TestEnv.NewDir("frame");
        var jpg = Path.Combine(dir, "f.jpg");
        MediaBuilder.Run(new[] { "-y", "-f", "lavfi", "-i", lavfi, "-frames:v", "1", jpg });
        return File.ReadAllBytes(jpg);
    }

    [AiFact]
    public async Task StartsWithTheApp_StopsWithIt()
    {
        Assert.Equal(AiState.Ready, _host!.State);
        Assert.True(await _host.Client!.HealthyAsync(default));
        var client = _host.Client;
        await _host.StopAsync();
        Assert.Equal(AiState.Off, _host.State);
        Assert.False(await client.HealthyAsync(default));
        await _host.StartAsync(testModel: (Environment.GetEnvironmentVariable("ANY2HEVC_AI_MODEL")!.Split(';')[0],
            Environment.GetEnvironmentVariable("ANY2HEVC_AI_MODEL")!.Split(';')[1]));
        Assert.Equal(AiState.Ready, _host.State);
    }

    [AiFact]
    public async Task EngineCrash_IsRestarted_WithItsRoomKeptMeanwhile()
    {
        // Encodes waiting for room took the crashed engine's memory in the seconds before it loaded again.
        var until = DateTime.UtcNow + TimeSpan.FromMinutes(3);
        _host!.Engine!.Kill();
        while (Interlocked.Read(ref Tools.ReservedVramMib) == 0 && DateTime.UtcNow < until - TimeSpan.FromSeconds(170)) await Task.Delay(10);
        Assert.Equal(AiHost.FootprintMib(_host.Model!, _host.Backend), Interlocked.Read(ref Tools.ReservedVramMib));
        while (_host.State != AiState.Ready && DateTime.UtcNow < until) await Task.Delay(100);
        Assert.Equal(AiState.Ready, _host.State);
        Assert.Equal("test", _host.Model!.Id); // the same model again
        Assert.True(await _host.Client!.HealthyAsync(default));
        Assert.Equal(0, Interlocked.Read(ref Tools.ReservedVramMib)); // given back once loaded
    }

    [AiFact]
    public async Task JsonAnswersFollowTheSchema()
    {
        // The 0.8B stand-in once wrote a "why" past the 600-token answer, cutting the JSON off: the schema bounds it.
        var a = await _host!.Client!.AskJsonAsync("Answer briefly.", "Is the sky blue on a clear day?",
            AiClient.Obj(("answer", AiClient.Bool()), ("why", new JsonObject { ["type"] = "string", ["maxLength"] = 300 })), default);
        Assert.NotNull(a["answer"]);
        Assert.InRange(a["why"]!.GetValue<string>().Length, 1, 300);
    }

    [AiFact]
    public async Task AdvisorFeaturesAnswerInShape()
    {
        var adv = new Advisor(_host!, l => _out.WriteLine(l));
        Assert.True(adv.Ready);
        var m = new MediaInfo { Width = 1920, Height = 1080, VideoCodec = "h264", Audio = { new AudioTrack { Codec = "aac", Channels = 2, Language = "jpn" } } };

        var tune = await adv.TuneAsync(new[] { Frame("testsrc2=s=448x252"), Frame("mandelbrot=s=448x252") }, m, default);
        Assert.NotNull(tune);
        Assert.Contains(tune!.Kind, new[] { "animation", "live_action", "grainy_film", "sports", "screen_recording", "old_video" });
        _out.WriteLine($"tune: {tune}");

        var look = await adv.VisualCheckAsync(new[] { Frame("testsrc2=s=448x252,split[a][b];[a][b]hstack") }, default);
        Assert.NotNull(look);
        Assert.Contains(look!.Severity, new[] { "none", "minor", "major" });
        _out.WriteLine($"look: {look}");

        var fix = await adv.AdviseAsync("GPU decoding failed: hwaccel initialisation returned error", m, "Movie.mkv", "Encode failed", default);
        Assert.NotNull(fix);
        Assert.Contains(fix!.Fix, Advisor.Fixes);
        _out.WriteLine($"fix: {fix}");

        var lang = await adv.GuessOriginalLanguageAsync("Anime/Spirited Away (2001)/Spirited Away (2001).mkv",
            new[] { "1. eng: truehd 6ch, default", "2. jpn: aac 2ch" }, default);
        _out.WriteLine($"lang: {lang}");
    }

    [AiFact]
    public async Task ChatUsesToolsOnTheEngine()
    {
        var dir = TestEnv.NewDir("chat");
        var s = TestEnv.FastSettings(Path.Combine(dir, "lib"));
        using var engine = new Engine(s, History.Load(Path.Combine(dir, "h.json"))) { LogPath = Path.Combine(dir, "log.txt") };
        engine.Jobs.Add(new Job { Path = Path.Combine(dir, "lib", "Big Movie (2020).mkv"), Root = Path.Combine(dir, "lib"), State = JobState.Pending,
            Media = new MediaInfo { Size = 50L << 30 } });
        var chat = new ChatSession(engine, () => _host!.Client);
        // The tools themselves, directly:
        Assert.Contains("files: 1", await chat.RunToolAsync("overview", new JsonObject()));
        Assert.Contains("Big Movie", await chat.RunToolAsync("biggest_files", new JsonObject { ["count"] = 5, ["waiting_only"] = true }));
        Assert.Contains("skipped 1", await chat.RunToolAsync("skip_files", new JsonObject { ["query"] = "big movie" }));
        Assert.Equal(JobState.Skipped, engine.Jobs[0].State);
        // And through the model (a tiny test model may or may not call a tool; it must answer either way).
        var answer = await chat.SendAsync("How many files are in my library?", default);
        Assert.False(string.IsNullOrWhiteSpace(answer));
        _out.WriteLine("chat: " + answer);
    }
}

/// <summary>Speech-to-text tests run where the app has already downloaded whisper (on Windows).</summary>
public sealed class SpeechFactAttribute : FactAttribute
{
    public static readonly string AiDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "any2hevc", "ai");

    public SpeechFactAttribute()
    {
        if (!OperatingSystem.IsWindows() || !File.Exists(Path.Combine(AiDir, "speech", "ggml-large-v3-turbo.bin")))
            Skip = "speech-to-text isn't downloaded on this PC (the app gets it the first time it's needed)";
    }
}

[Collection("ffmpeg")]
public class SpeechLiveTests
{
    readonly ITestOutputHelper _out;
    public SpeechLiveTests(ITestOutputHelper o) { _out = o; TestEnv.Init(); }

    [SpeechFact]
    public async Task OnlySpeechBecomesSubtitles()
    {
        var dir = TestEnv.NewDir("speech");
        var ai = SpeechFactAttribute.AiDir;
        var speech = new Speech(ai, new AiHost(ai, _out.WriteLine), _out.WriteLine);
        bool nvidia = Directory.Exists(Path.Combine(ai, "speech", $"{Speech.Tag}-cuda"));

        // A tone and nothing else: whisper on its own writes "Thank you." here.
        var tone = Path.Combine(dir, "tone.mka");
        MediaBuilder.Run(new[] { "-y", "-f", "lavfi", "-i", "sine=frequency=700:duration=40", "-c:a", "flac", tone });
        var none = (await speech.TranscribeAsync(tone, 0, "eng", dir, nvidia, default))?.Doc;
        Assert.True(none is null || none.Events.Count == 0, "invented: " + string.Join(" | ", none?.Events.Select(e => e.Text) ?? Array.Empty<string>()));

        // On the card it takes 2.4 GB, so it waits for room there like the encodes (it used to go anyway).
        if (nvidia && await Tools.FreeVramMibAsync(default) is not null)
        {
            Interlocked.Exchange(ref Tools.ReservedVramMib, 1_000_000); // no room
            try
            {
                var waiting = speech.TranscribeAsync(tone, 0, "eng", dir, nvidia, default);
                await Task.Delay(4000);
                Assert.False(waiting.IsCompleted);
                Interlocked.Exchange(ref Tools.ReservedVramMib, 0);
                await waiting.WaitAsync(TimeSpan.FromMinutes(2));
            }
            finally { Interlocked.Exchange(ref Tools.ReservedVramMib, 0); }
        }

        // Real speech (Windows' own voice) after four seconds of tone.
        var wav = Path.Combine(dir, "voice.wav");
        var tts = await Tools.RunAsync("powershell", new[] { "-NoProfile", "-Command",
            $"Add-Type -AssemblyName System.Speech; $s = New-Object System.Speech.Synthesis.SpeechSynthesizer; $s.SetOutputToWaveFile('{wav}'); " +
            "$s.Speak('The night train leaves at midnight. If we miss it, we lose the map forever.'); $s.Dispose()" }, default);
        Assert.True(File.Exists(wav), tts.Tail());
        var talk = Path.Combine(dir, "talk.mka");
        MediaBuilder.Run(new[] { "-y", "-f", "lavfi", "-i", "sine=frequency=700:sample_rate=48000:duration=4", "-i", wav,
            "-filter_complex", "[1:a]aresample=48000,aformat=channel_layouts=mono[v];[0:a][v]concat=n=2:v=0:a=1", "-c:a", "flac", talk });
        var heard = (await speech.TranscribeAsync(talk, 0, "eng", dir, nvidia, default))?.Doc;
        Assert.NotNull(heard);
        var text = string.Join(" ", heard!.Events.Select(e => e.Text));
        _out.WriteLine(text);
        Assert.Contains("night train", text, StringComparison.OrdinalIgnoreCase);
        Assert.True(heard.Events[0].Start.TotalSeconds >= 3, $"starts at {heard.Events[0].Start}, not where the voice does");

        // An untagged track: whisper is told to work out the language (it assumes English otherwise) and says what it heard.
        var untagged = await speech.TranscribeAsync(talk, 0, "und", dir, nvidia, default);
        Assert.Equal(Languages.English, untagged?.Language);
        Assert.Contains("night train", string.Join(" ", untagged!.Value.Doc.Events.Select(e => e.Text)), StringComparison.OrdinalIgnoreCase);
    }
}
