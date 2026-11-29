using Any2Hevc.Ai;
using Xunit;
using Xunit.Abstractions;

namespace Any2Hevc.Tests;

/// <summary>The whole engine on a small library: scan, junk, queue, history, rescan, safety net.</summary>
[Collection("ffmpeg")]
public class EngineTests
{
    readonly ITestOutputHelper _out;
    public EngineTests(ITestOutputHelper output)
    {
        _out = output;
        TestEnv.Init();
    }

    internal sealed class FakeMetadata : IMetadataProvider
    {
        public readonly List<(string Old, string New)> Changed = new();
        public Task<string?> OriginalLanguageAsync(string path, CancellationToken ct) =>
            Task.FromResult<string?>(path.Contains("Anime") ? "jpn" : "eng");
        public Task FileChangedAsync(string oldPath, string newPath, CancellationToken ct)
        {
            lock (Changed) Changed.Add((oldPath, newPath));
            return Task.CompletedTask;
        }
    }

    /// <summary>Sonarr and Radarr answering after the app's time limit, and the AI's guess of the language too.</summary>
    sealed class TimingOut : IMetadataProvider, IAdvisor
    {
        static Task<T> Late<T>() => Task.FromException<T>(new TaskCanceledException("The request was canceled due to the configured HttpClient.Timeout of 30 seconds elapsing."));
        public Task<string?> OriginalLanguageAsync(string path, CancellationToken ct) => Late<string?>();
        public Task FileChangedAsync(string oldPath, string newPath, CancellationToken ct) => Late<bool>();
        public bool Ready => true;
        public Task<ContentTune?> TuneAsync(IReadOnlyList<byte[]> frames, MediaInfo m, CancellationToken ct) => Task.FromResult<ContentTune?>(null);
        public Task<VisualVerdict?> VisualCheckAsync(IReadOnlyList<byte[]> pairs, CancellationToken ct) => Task.FromResult<VisualVerdict?>(null);
        public Task<FailureFix?> AdviseAsync(string error, MediaInfo m, string file, string logTail, CancellationToken ct) => Task.FromResult<FailureFix?>(null);
        public Task<(string Language, double Confidence)?> GuessOriginalLanguageAsync(string file, IEnumerable<string> audioTracks, CancellationToken ct) =>
            Late<(string, double)?>();
    }

    [Fact]
    public async Task ALookupThatTimesOut_IsNotAStop()
    {
        // A lookup past its own time limit threw what a stop throws: the file went back in the queue as "Stopped" and was
        // taken again at once (its film copied from the NAS again), for as long as the server stayed slow.
        var dir = TestEnv.NewDir("engine-timeout");
        var lib = Path.Combine(dir, "lib");
        new MediaBuilder(dir).Seconds(61).SmallVideo().Audio("aac", 2, "eng").Build("lib/Movie/Movie.mkv");
        var slow = new TimingOut();
        var log = new List<string>();
        using var engine = new Engine(TestEnv.FastSettings(lib), History.Load(Path.Combine(dir, "h.json"))) { Metadata = slow, LogPath = Path.Combine(dir, "log.txt") };
        engine.Logged += l => { lock (log) log.Add(l); _out.WriteLine(l); };
        await engine.ScanAsync();
        await engine.RunAsync().WaitAsync(TimeSpan.FromMinutes(3));
        Assert.Equal(JobState.Done, engine.Jobs.Single().State);
        lock (log) Assert.Contains(log, l => l.Contains("original language lookup failed"));

        // Anything else that times out on its own (here the AI's guess between two languages): not a stop either, and
        // not the file's fault.
        engine.Advisor = slow;
        new MediaBuilder(dir).Seconds(61).SmallVideo().Audio("aac", 2, "eng").Audio("aac", 2, "fre").Build("lib/Show/Show - S01E01.mkv");
        await engine.ScanAsync();
        await engine.RunAsync().WaitAsync(TimeSpan.FromMinutes(3));
        var show = engine.Jobs.Single(j => j.Path.Contains("Show"));
        Assert.Equal(JobState.Failed, show.State);
        Assert.Null(show.Outcome); // a re-check queues it again
        Assert.StartsWith("Timed out", show.Status);
        lock (log) Assert.DoesNotContain(log, l => l.Contains("stopped"));
    }

    [Fact]
    public async Task ScanCleanEncodeRescan()
    {
        var dir = TestEnv.NewDir("engine");
        var lib = Path.Combine(dir, "lib");
        // Over a minute long: shorter files are skipped as clips.
        var movie = new MediaBuilder(dir).Seconds(61).SmallVideo().Audio("aac", 2, "eng").Audio("aac", 2, "fre", "French")
            .Build("lib/Movie (2020)/Movie (2020).mp4");
        var anime = new MediaBuilder(dir).Seconds(61).SmallVideo().Audio("aac", 2, "jpn").Audio("aac", 2, "eng", "English")
            .Ass("eng").Font().Build("lib/Anime/Season 01/Anime - S01E01.mkv");
        var sample = new MediaBuilder(dir).Seconds(3).SmallVideo().Build("lib/Movie (2020)/Sample/movie-sample.mkv");
        File.WriteAllText(Path.Combine(lib, "Movie (2020)", "RARBG.txt"), "junk");
        File.WriteAllText(Path.Combine(lib, "Movie (2020)", "poster.jpg"), "art");
        File.WriteAllText(Path.Combine(lib, "Movie (2020)", "Movie (2020).any2hevc-tmp.mkv"), "half-written");

        var s = TestEnv.FastSettings(lib);
        s.SafetyNetFiles = 1;
        var history = History.Load(Path.Combine(dir, "history.json"));
        var meta = new FakeMetadata();
        using var engine = new Engine(s, history) { Metadata = meta, LogPath = Path.Combine(dir, "log.txt"), Version = "9.9.9" };
        engine.Logged += l => _out.WriteLine(l);

        await engine.ScanAsync();
        Assert.False(File.Exists(Path.Combine(lib, "Movie (2020)", "RARBG.txt")));
        Assert.True(File.Exists(sample)); // no big film next to it (test files are tiny): not taken for a sample
        Assert.False(File.Exists(Path.Combine(lib, "Movie (2020)", "Movie (2020).any2hevc-tmp.mkv")));
        Assert.True(File.Exists(Path.Combine(lib, "Movie (2020)", "poster.jpg")));
        Assert.Equal(2, engine.Jobs.Count(j => j.State == JobState.Pending));

        await engine.RunAsync();
        Assert.All(engine.Jobs.Where(j => j.Path != sample), j => Assert.Equal(JobState.Done, j.State));
        Assert.Equal(JobState.Skipped, engine.Jobs.Single(j => j.Path == sample).State); // a 3-second clip
        Assert.False(s.QueueWasRunning);
        Assert.Equal(2, meta.Changed.Count);

        // The anime keeps Japanese audio only; the movie keeps English only and became MKV.
        var a = await MediaInfo.ProbeAsync(anime, default);
        Assert.Equal("jpn", Assert.Single(a.Audio).Language);
        var mkv = Path.ChangeExtension(movie, ".mkv");
        Assert.False(File.Exists(movie) && engine.Jobs.All(j => j.SafetyPath is null)); // deleted or in the safety net
        Assert.Equal("eng", Assert.Single((await MediaInfo.ProbeAsync(mkv, default)).Audio).Language);

        // Exactly one original (the first file done) is in the safety net.
        var kept = history.Safety(dueOnly: false, DateTime.UtcNow);
        Assert.Single(kept);
        Assert.True(File.Exists(kept[0].Record.SafetyPath));

        var totals = engine.GetTotals();
        Assert.Equal(2, totals.Done);
        Assert.Equal(0, totals.Pending);
        Assert.Contains(engine.SavingsByDay(), d => d.Day == DateTime.Today);

        // Rescan: nothing to do, everything recognised as done.
        await engine.ScanAsync();
        Assert.Equal(3, engine.Jobs.Count);
        Assert.All(engine.Jobs.Where(j => j.Path != sample), j => Assert.Equal(JobState.Done, j.State));

        // A fresh history (another PC) still recognises our files by their tag.
        using var other = new Engine(TestEnv.FastSettings(lib), History.Load(Path.Combine(dir, "other.json"))) { LogPath = Path.Combine(dir, "log2.txt") };
        await other.ScanAsync();
        Assert.All(other.Jobs.Where(j => j.Path != sample), j => Assert.Equal("Already re-encoded", j.Status));

        // Three days later the safety net empties itself.
        Assert.Equal(1, SafetyNet.PurgeDue(history, s, _ => { }, DateTime.UtcNow.AddDays(4)));
        Assert.False(Directory.Exists(Path.Combine(lib, Transcoder.SafetyFolderName)));
    }

    [Fact]
    public async Task UnavailableGpuEncoder_GoesToNeedsYou()
    {
        var dir = TestEnv.NewDir("noenc");
        var lib = Path.Combine(dir, "lib");
        new MediaBuilder(dir).Seconds(61).SmallVideo().Build("lib/A.mkv");
        var s = TestEnv.FastSettings(lib);
        // A GPU encoder this PC can't run (a Ryzen's built-in Radeon makes AMF work, for one).
        EncoderKind? missing = null;
        foreach (var k in new[] { EncoderKind.Qsv, EncoderKind.Amf, EncoderKind.Nvenc })
            if (!await Encoders.WorksAsync(k)) { missing = k; break; }
        if (missing is null) return; // every GPU encoder works here: nothing to test
        s.Encoder = missing.Value;
        using var engine = new Engine(s, History.Load(Path.Combine(dir, "h.json"))) { LogPath = Path.Combine(dir, "log.txt") };
        await engine.ScanAsync();
        await engine.RunAsync(unattended: true);
        Assert.False(engine.Running);
        Assert.Contains(engine.NeedsYou, n => n.Key == "setup");
        Assert.Equal(JobState.Pending, Assert.Single(engine.Jobs).State);
    }

    [Fact]
    public async Task Amf_EncodesWithoutPreanalysis_WhereTheChipRefusesIt()
    {
        // The Radeon graphics of a Ryzen 7 9800X3D encode HEVC 10-bit but refuse AMF's pre-analysis ("Init() failed with
        // error 4"): the encoder test passed without it, and every encode, which asked for it, failed.
        if (!await Tools.EncoderWorksAsync("hevc_amf")) return; // no AMD encoder here
        var dir = TestEnv.NewDir("amf");
        var clip = new MediaBuilder(dir).Seconds(2).Build("a.mkv"); // 320x240: AMF refuses 192x108
        var m = await MediaInfo.ProbeAsync(clip, default);
        Assert.True(await Encoders.WorksAsync(EncoderKind.Amf));
        var args = Encoders.VideoArgs(EncoderKind.Amf, 26, TestEnv.FastSettings(dir), m);
        Assert.Equal(await Tools.EncoderWorksAsync("hevc_amf", new[] { "-preanalysis", "true" }), args.Contains("-preanalysis:v:0"));
        var r = await Tools.RunAsync(Tools.FFmpeg!, new[] { "-hide_banner", "-nostdin", "-y", "-loglevel", "error", "-i", clip, "-map", "0:v:0" }
            .Concat(args).Append(Path.Combine(dir, "out.mkv")), default);
        Assert.True(r.ExitCode == 0, r.Tail());
    }

    [Fact]
    public async Task MissingFolder_GoesToNeedsYou()
    {
        var s = TestEnv.FastSettings("/nonexistent/library");
        var dir = TestEnv.NewDir("nofolder");
        using var engine = new Engine(s, History.Load(Path.Combine(dir, "h.json"))) { LogPath = Path.Combine(dir, "log.txt") };
        await engine.ScanAsync();
        Assert.Contains(engine.NeedsYou, n => n.Key.StartsWith("unreachable:"));
    }
}
