using Any2Hevc.Ai;
using Any2Hevc.Subs;
using Xunit;
using Xunit.Abstractions;

namespace Any2Hevc.Tests;

public sealed class WindowsTheoryAttribute : TheoryAttribute
{
    public WindowsTheoryAttribute()
    {
        if (!OperatingSystem.IsWindows()) Skip = "Windows only";
    }
}

/// <summary>Swaps Windows refuses: the original open in a player, a first move that fails, a read-only original.</summary>
[Collection("ffmpeg")]
public class SwapFixTests
{
    readonly ITestOutputHelper _out;
    public SwapFixTests(ITestOutputHelper o) { _out = o; TestEnv.Init(); }

    /// <summary>Opens the file the way VLC and other ffmpeg-based players do: read and write shared, delete not.</summary>
    static FileStream Watch(string path) => new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);

    static string[] Journals(string folder) => Directory.Exists(folder) ? Directory.GetFiles(folder) : Array.Empty<string>();

    [Fact]
    public async Task OriginalBeingWatched_TheSwapWaitsUntilItIsClosed()
    {
        var dir = TestEnv.NewDir("watched");
        var src = new MediaBuilder(dir).Seconds(5).Audio("aac", 2, "eng").Build("lib/Movie (2020)/Movie (2020).mkv");
        var s = TestEnv.FastSettings(Path.Combine(dir, "lib"));
        var job = new Job { Path = src, Root = s.Folders[0], Media = await MediaInfo.ProbeAsync(src, default) };
        FileStream? player = null;
        bool waited = false;
        var t = new Transcoder(s, EncoderKind.X265, _out.WriteLine, (text, _) =>
        {
            if (!text.StartsWith("Waiting until the original is closed")) return;
            waited = true;
            player?.Dispose(); // he stops watching while the swap waits
        }, text =>
        {
            if (player is null && text.StartsWith("Checked")) player = Watch(src); // he starts watching just before the swap
        });
        try
        {
            await t.ProcessAsync(job, default);
        }
        finally
        {
            player?.Dispose();
        }
        Assert.True(waited);
        Assert.Equal(JobState.Done, job.State);
        Assert.Equal("hevc", (await MediaInfo.ProbeAsync(src, default)).VideoCodec);
    }

    [Fact]
    public async Task SubtitlesOnly_OriginalBeingWatched_WaitsUntilItIsClosed()
    {
        using var fake = new FakeAi { Translate = t => "عربي " + t };
        var dir = TestEnv.NewDir("watched-subs");
        var src = new MediaBuilder(dir).Seconds(5).Audio("aac", 2, "eng").Srt("eng", events: 3).Build("lib/Movie (2020)/Movie (2020).mkv");
        var s = TestEnv.FastSettings(Path.Combine(dir, "lib"));
        // Converted while the AI wasn't ready (no Arabic yet); now it is.
        await new Transcoder(s, EncoderKind.X265, _out.WriteLine, (_, _) => { })
            .ProcessAsync(new Job { Path = src, Root = s.Folders[0], Media = await MediaInfo.ProbeAsync(src, default), OriginalLanguage = "eng" }, default);
        var job = new Job { Path = src, Root = s.Folders[0], Media = await MediaInfo.ProbeAsync(src, default), SubtitlesOnly = true, OriginalLanguage = "eng" };
        FileStream? player = null;
        bool waited = false;
        var t = new Transcoder(s, EncoderKind.X265, _out.WriteLine, (text, _) =>
        {
            if (player is null && text.StartsWith("Adding the subtitles")) player = Watch(src);
            else if (text.StartsWith("Waiting until the original is closed")) { waited = true; player?.Dispose(); }
        }) { SubTools = new SubtitleTools { Ai = new AiClient(fake.Url, "k"), Glossaries = new Glossaries(Path.Combine(dir, "g")) } };
        try
        {
            await t.ProcessAsync(job, default);
        }
        finally
        {
            player?.Dispose();
        }
        Assert.True(waited);
        Assert.Equal(JobState.Done, job.State);
        Assert.Equal(new[] { "eng", "ara" }, (await MediaInfo.ProbeAsync(src, default)).Subtitles.Select(x => x.Language));
    }

    [Fact]
    public async Task OpenForHours_NothingChanges_AndHeIsTold()
    {
        var dir = TestEnv.NewDir("open-for-hours");
        var lib = Path.Combine(dir, "lib");
        var src = new MediaBuilder(dir).Seconds(61).SmallVideo().Audio("aac", 2, "eng").Build("lib/Movie (2020)/Movie (2020).mkv");
        long size = new FileInfo(src).Length;
        using var engine = new Engine(TestEnv.FastSettings(lib), History.Load(Path.Combine(dir, "history.json"))) { LogPath = Path.Combine(dir, "log.txt") };
        engine.Logged += _out.WriteLine;
        var limit = Transcoder.OpenWaitLimit;
        Transcoder.OpenWaitLimit = TimeSpan.Zero; // a program that never lets go of it (a torrent client seeding it)
        try
        {
            await engine.ScanAsync();
            using (Watch(src)) await engine.RunAsync();
        }
        finally
        {
            Transcoder.OpenWaitLimit = limit;
        }
        var job = Assert.Single(engine.Jobs);
        Assert.Equal(JobState.Failed, job.State);
        Assert.Null(job.Outcome); // not the file's fault: converted again later
        Assert.Equal(size, new FileInfo(src).Length);
        Assert.Empty(Directory.GetFiles(lib, "*any2hevc-tmp*", SearchOption.AllDirectories));
        Assert.Contains(engine.NeedsYou, a => a.Text.Contains("open in another program"));
    }

    [WindowsTheory] // a rename succeeds on Linux while the file is open
    [InlineData("safety")]
    [InlineData("backup")]
    [InlineData("replace")]
    public async Task FirstMoveRefused_TheOriginalIsNotRecordedAsConverted(string mode)
    {
        var dir = TestEnv.NewDir("first-move-" + mode);
        var lib = Path.Combine(dir, "lib");
        // A new extension: the new file goes in place first, then the original goes.
        var original = new MediaBuilder(dir).Seconds(61).SmallVideo().Audio("aac", 2, "eng")
            .Build("lib/Show/Show - S01E01." + (mode == "replace" ? "mp4" : "mkv"));
        long size = new FileInfo(original).Length;
        var s = TestEnv.FastSettings(lib);
        if (mode == "backup")
        {
            s.Handling = OriginalHandling.MoveToBackup;
            s.BackupFolder = Path.Combine(dir, "backup");
        }
        var history = History.Load(Path.Combine(dir, "history.json"));
        using var engine = new Engine(s, history) { LogPath = Path.Combine(dir, "log.txt") };
        engine.Logged += _out.WriteLine;
        var temp = Tools.TempFor(original);
        File.WriteAllText(temp, "NEWFILE");
        var t = new Transcoder(s, EncoderKind.X265, _out.WriteLine, (_, _) => { }) { JournalFolder = engine.JournalFolder };
        var job = new Job { Path = original, Root = lib, UseSafetyNet = mode == "safety" };

        // A player opens it in the moment between the wait and the swap, so the first move fails
        // (for a new name, the new file is held: it goes first).
        using (Watch(mode == "replace" ? temp : original))
            Assert.ThrowsAny<IOException>(() => t.SwapIn(job, temp, Path.ChangeExtension(original, ".mkv"), size, 7));
        File.Delete(temp); // as the job's clean-up does
        var left = Journals(engine.JournalFolder);

        await engine.ScanAsync();
        Assert.Equal(JobState.Pending, Assert.Single(engine.Jobs).State); // still to convert, not "Done"
        Assert.NotEqual(Outcome.Done, history.Peek(original)?.Outcome);
        Assert.Equal((0, 0L), history.Savings());
        Assert.Equal(size, new FileInfo(original).Length);
        Assert.Empty(left); // nothing moved, so no swap was left to finish
    }

    [Theory]
    [InlineData(SwapJournal.Safety)]
    [InlineData(SwapJournal.Backup)]
    public void OrphanJournal_OriginalNeverMoved_IsNotRecordedAsConverted(string mode)
    {
        // Same name, the first move was refused: the untouched original in place, the new file gone, nothing aside.
        var root = TestEnv.NewDir("orphan-" + mode);
        var original = LibraryTests.Touch(root, "Show/Ep.mkv", "ORIGINAL");
        var j = new SwapJournal(mode, root, original, Path.Combine(root, "Show", "Ep.any2hevc-tmp-PC-abcdef.mkv"), original,
            Path.Combine(root, Transcoder.SafetyFolderName, "Show", "Ep.mkv"), 8, 7, DateTime.UtcNow);
        Assert.Equal(SwapJournal.Result.NothingToDo, j.Recover(_out.WriteLine, _ => Assert.Fail("recorded as converted")));
        Assert.Equal("ORIGINAL", File.ReadAllText(original));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ReadOnlyOriginal_IsReplaced(bool sameName)
    {
        var root = TestEnv.NewDir("readonly-" + sameName);
        var original = LibraryTests.Touch(root, sameName ? "Movie/Movie.mkv" : "Movie/Movie.mp4", "ORIGINAL");
        var final = Path.ChangeExtension(original, ".mkv");
        var temp = LibraryTests.Touch(root, "Movie/Movie.any2hevc-tmp-PC-abcdef.mkv", "NEWFILE");
        File.SetAttributes(original, FileAttributes.ReadOnly); // copied off a disc, or ticked "Read-only" to protect it
        var t = new Transcoder(TestEnv.FastSettings(root), EncoderKind.X265, _out.WriteLine, (_, _) => { }) { JournalFolder = Path.Combine(root, "swaps") };
        try
        {
            t.SwapIn(new Job { Path = original, Root = root }, temp, final, 8, 7);
            Assert.Equal("NEWFILE", File.ReadAllText(final));
            Assert.Equal(sameName, File.Exists(original)); // a new name: the old file is gone too
        }
        finally
        {
            if (File.Exists(original)) File.SetAttributes(original, FileAttributes.Normal);
        }
    }

    [Fact]
    public async Task JournalCutOffWhileBeingWritten_IsRemoved_AGarbledOneIsKept()
    {
        var dir = TestEnv.NewDir("blank-journal");
        var lib = Directory.CreateDirectory(Path.Combine(dir, "lib")).FullName;
        using var engine = new Engine(TestEnv.FastSettings(lib), History.Load(Path.Combine(dir, "h.json"))) { LogPath = Path.Combine(dir, "log.txt") };
        Directory.CreateDirectory(engine.JournalFolder);
        // A crash or power cut while it was being written: nothing had moved yet (that waits until it's on disk).
        var empty = Path.Combine(engine.JournalFolder, "20260101000000-a.json");
        File.WriteAllBytes(empty, Array.Empty<byte>());
        var zeros = Path.Combine(engine.JournalFolder, "20260101000000-b.json");
        File.WriteAllBytes(zeros, new byte[300]); // its length made it to disk, its data didn't
        var garbled = Path.Combine(engine.JournalFolder, "20260101000000-c.json");
        File.WriteAllText(garbled, "{\"Mode\":\"safety\",\"Root\":");
        await engine.ScanAsync();
        Assert.Equal(new[] { garbled }, Journals(engine.JournalFolder)); // that one could be anything: kept for a look
    }
}
