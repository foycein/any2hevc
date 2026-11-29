using Any2Hevc.Ai;
using Xunit;
using Xunit.Abstractions;

namespace Any2Hevc.Tests;

/// <summary>Every way a library file could be lost that the safety review found, each one shown not to happen.</summary>
[Collection("ffmpeg")]
public class DataSafetyTests
{
    readonly ITestOutputHelper _out;
    public DataSafetyTests(ITestOutputHelper o) { _out = o; TestEnv.Init(); }

    static string Touch(string root, string rel, string content = "x") => LibraryTests.Touch(root, rel, content);

    // ---------- the file is replaced while it's being converted ----------

    [Fact]
    public async Task ReplacedDuringConversion_TheNewDownloadIsKept()
    {
        var dir = TestEnv.NewDir("replaced");
        var src = new MediaBuilder(dir).Seconds(5).Audio("aac", 2, "eng").Build("lib/Movie (2020)/Movie (2020).mkv");
        var s = TestEnv.FastSettings(Path.Combine(dir, "lib"));
        var job = new Job { Path = src, Root = s.Folders[0], Media = await MediaInfo.ProbeAsync(src, default) };
        bool replaced = false;
        var t = new Transcoder(s, EncoderKind.X265, _out.WriteLine, (_, _) => { }, text =>
        {
            // Radarr (in Docker on the NAS, so Windows' file locks don't stop it) imports an upgrade just after the
            // new file passed its checks, a moment before the swap.
            if (!replaced && text.StartsWith("Checked"))
            {
                replaced = true;
                File.WriteAllText(src + ".new", new string('u', 12345));
                File.Move(src + ".new", src, overwrite: true);
            }
        });
        await Assert.ThrowsAsync<FileChangedException>(() => t.ProcessAsync(job, default));
        Assert.True(replaced);
        Assert.Equal(12345, new FileInfo(src).Length); // the upgrade, untouched
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(src)!, "*any2hevc-tmp*"));
    }

    [Fact]
    public async Task NewNameTaken_WhileConverting_NothingIsOverwritten()
    {
        var dir = TestEnv.NewDir("taken");
        var src = new MediaBuilder(dir).Seconds(5).Audio("aac", 2, "eng").Build("lib/Movie (2020)/Movie (2020).mp4");
        var mkv = Path.ChangeExtension(src, ".mkv");
        var s = TestEnv.FastSettings(Path.Combine(dir, "lib"));
        var job = new Job { Path = src, Root = s.Folders[0], Media = await MediaInfo.ProbeAsync(src, default) };
        var t = new Transcoder(s, EncoderKind.X265, _out.WriteLine, (text, _) =>
        {
            if (text.StartsWith("Checking the new file") && !File.Exists(mkv)) File.WriteAllText(mkv, "radarr's new release");
        });
        await Assert.ThrowsAsync<IOException>(() => t.ProcessAsync(job, default));
        Assert.Equal("radarr's new release", File.ReadAllText(mkv));
        Assert.True(File.Exists(src));
    }

    [Fact]
    public void FileStamp_SeesReplacementAndDisappearance()
    {
        var dir = TestEnv.NewDir("stamp");
        var f = Touch(dir, "a.mkv", "one");
        var stamp = FileStamp.Of(f);
        stamp.Check(f);
        File.WriteAllText(f, "two!");
        Assert.Throws<FileChangedException>(() => stamp.Check(f));
        File.Delete(f);
        Assert.Throws<FileChangedException>(() => stamp.Check(f));
    }

    // ---------- interrupted swaps ----------

    static (string Root, string Original, string Temp, string Aside) SwapFiles(string name, bool sameName, string mode)
    {
        var root = TestEnv.NewDir(name);
        var original = Touch(root, sameName ? "Movie/Movie.mkv" : "Movie/Movie.mp4", "ORIGINAL");
        var temp = Touch(root, "Movie/Movie.any2hevc-tmp-PC-abcdef.mkv", "NEWFILE");
        var aside = mode == SwapJournal.Replace ? null! : Path.Combine(root, Transcoder.SafetyFolderName, "Movie", Path.GetFileName(original));
        return (root, original, temp, aside);
    }

    static SwapJournal Journal(string mode, (string Root, string Original, string Temp, string Aside) f, bool sameName) =>
        new(mode, f.Root, f.Original, f.Temp, sameName ? f.Original : Path.ChangeExtension(f.Original, ".mkv"),
            mode == SwapJournal.Replace ? null : f.Aside, 8, 7, DateTime.UtcNow);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void SafetySwap_CutBetweenTheMoves_PutsTheOriginalBack(bool sameName)
    {
        var f = SwapFiles("cut" + sameName, sameName, SwapJournal.Safety);
        Directory.CreateDirectory(Path.GetDirectoryName(f.Aside)!);
        File.Move(f.Original, f.Aside); // step 1 done, then the power went
        var j = Journal(SwapJournal.Safety, f, sameName);
        Assert.Equal(SwapJournal.Result.RolledBack, j.Recover(_out.WriteLine, _ => Assert.Fail("not finished")));
        Assert.Equal("ORIGINAL", File.ReadAllText(f.Original));
        Assert.False(File.Exists(f.Temp));
        Assert.False(File.Exists(f.Aside));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void SafetySwap_CutBetweenTheMoves_WithTheNewFileGone_StillPutsTheOriginalBack(bool sameName)
    {
        var f = SwapFiles("gone" + sameName, sameName, SwapJournal.Safety);
        Directory.CreateDirectory(Path.GetDirectoryName(f.Aside)!);
        File.Move(f.Original, f.Aside); // step 1 done; the second move hit a network error and the job cleared its new file away
        File.Delete(f.Temp);
        var j = Journal(SwapJournal.Safety, f, sameName);
        Assert.Equal(SwapJournal.Result.RolledBack, j.Recover(_out.WriteLine, _ => Assert.Fail("not finished")));
        Assert.Equal("ORIGINAL", File.ReadAllText(f.Original));
        Assert.False(File.Exists(f.Aside));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void SafetySwap_CutAfterTheMoves_IsRecordedAsDone(bool sameName)
    {
        var f = SwapFiles("after" + sameName, sameName, SwapJournal.Safety);
        Directory.CreateDirectory(Path.GetDirectoryName(f.Aside)!);
        File.Move(f.Original, f.Aside);
        var j = Journal(SwapJournal.Safety, f, sameName);
        File.Move(f.Temp, j.Final);
        SwapJournal? recorded = null;
        Assert.Equal(SwapJournal.Result.Finished, j.Recover(_out.WriteLine, x => recorded = x));
        Assert.NotNull(recorded);
        Assert.Equal("NEWFILE", File.ReadAllText(j.Final));
        Assert.Equal("ORIGINAL", File.ReadAllText(f.Aside)); // kept in the safety net, as intended
    }

    [Fact]
    public void Replace_CutBeforeTheOriginalWasDeleted_FinishesTheSwap()
    {
        var f = SwapFiles("replace", false, SwapJournal.Replace);
        var j = Journal(SwapJournal.Replace, f, false);
        File.Move(f.Temp, j.Final);
        Assert.Equal(SwapJournal.Result.Finished, j.Recover(_out.WriteLine, _ => { }));
        Assert.False(File.Exists(f.Original));
        Assert.Equal("NEWFILE", File.ReadAllText(j.Final));
    }

    [Fact]
    public void Replace_WhoseNewFileNeverGotItsPlace_IsDropped_NotAskedAboutAtEveryStart()
    {
        var f = SwapFiles("replace-never", false, SwapJournal.Replace);
        var j = Journal(SwapJournal.Replace, f, false);
        File.Delete(f.Temp); // the first move hit a network error, then the job cleared its new file away
        Assert.Equal(SwapJournal.Result.NothingToDo, j.Recover(_out.WriteLine, _ => Assert.Fail("not finished")));
        Assert.Equal("ORIGINAL", File.ReadAllText(f.Original));
        Assert.False(File.Exists(j.Final));
    }

    [Fact]
    public void Replace_SomethingElseAtTheNewName_IsLeftForTheUser()
    {
        var f = SwapFiles("replace-other", false, SwapJournal.Replace);
        var j = Journal(SwapJournal.Replace, f, false);
        File.Delete(f.Temp);
        File.WriteAllText(j.Final, "a different, bigger file");
        Assert.Equal(SwapJournal.Result.NeedsYou, j.Recover(_out.WriteLine, _ => { }));
        Assert.True(File.Exists(f.Original));
        Assert.True(File.Exists(j.Final));
    }

    [Fact]
    public void SwapNotStarted_JustDropsTheTemp()
    {
        var f = SwapFiles("notstarted", true, SwapJournal.Safety);
        var j = Journal(SwapJournal.Safety, f, true);
        Assert.Equal(SwapJournal.Result.NothingToDo, j.Recover(_out.WriteLine, _ => { }));
        Assert.Equal("ORIGINAL", File.ReadAllText(f.Original));
        Assert.False(File.Exists(f.Temp));
    }

    [Fact]
    public void NasOffline_JournalWaits()
    {
        var f = SwapFiles("offline", true, SwapJournal.Safety);
        var j = Journal(SwapJournal.Safety, f, true) with { Root = Path.Combine(f.Root, "not-mounted"), Original = Path.Combine(f.Root, "not-mounted", "Movie", "Movie.mkv") };
        Assert.Equal(SwapJournal.Result.Unreachable, j.Recover(_out.WriteLine, _ => { }));
    }

    [Fact]
    public async Task Scan_FinishesOrUndoesInterruptedSwaps_BeforeCleaning()
    {
        var dir = TestEnv.NewDir("scan-recover");
        var lib = Path.Combine(dir, "lib");
        var s = TestEnv.FastSettings(lib);
        var history = History.Load(Path.Combine(dir, "history.json"));
        using var engine = new Engine(s, history) { LogPath = Path.Combine(dir, "log.txt") };

        // Cut between the moves: the original sits in the safety net and the temp has no original next to it.
        var original = Touch(lib, "Movie/Movie.mkv", "ORIGINAL");
        var temp = Touch(lib, "Movie/Movie.any2hevc-tmp-PC-abcdef.mkv", "NEWFILE");
        var aside = Path.Combine(lib, Transcoder.SafetyFolderName, "Movie", "Movie.mkv");
        Directory.CreateDirectory(Path.GetDirectoryName(aside)!);
        File.Move(original, aside);
        new SwapJournal(SwapJournal.Safety, lib, original, temp, original, aside, 8, 7, DateTime.UtcNow).Write(engine.JournalFolder);

        // Cut after: new file in place, nothing recorded yet.
        var o2 = Touch(lib, "Show/Ep.mp4", "ORIGINAL2");
        var t2 = Path.Combine(lib, "Show", "Ep.mkv");
        var a2 = Path.Combine(lib, Transcoder.SafetyFolderName, "Show", "Ep.mp4");
        Directory.CreateDirectory(Path.GetDirectoryName(a2)!);
        File.Move(o2, a2);
        File.WriteAllText(t2, "NEW2");
        new SwapJournal(SwapJournal.Safety, lib, o2, t2 + ".gone", t2, a2, 9, 4, DateTime.UtcNow).Write(engine.JournalFolder);

        await engine.ScanAsync();
        Assert.Equal("ORIGINAL", File.ReadAllText(original));
        Assert.False(File.Exists(temp));
        Assert.Equal("NEW2", File.ReadAllText(t2));
        Assert.True(File.Exists(a2));
        var rec = history.Peek(t2);
        Assert.Equal(a2, rec?.SafetyPath);
        Assert.True(rec!.SafetyUntilUtc > DateTime.UtcNow);
        Assert.Empty(Directory.GetFiles(engine.JournalFolder));
    }

    [Fact]
    public async Task SafetySwap_LeavesNoJournalBehind()
    {
        var dir = TestEnv.NewDir("journal");
        var lib = Path.Combine(dir, "lib");
        new MediaBuilder(dir).Seconds(61).SmallVideo().Audio("aac", 2, "eng").Build("lib/Movie (2020)/Movie (2020).mp4");
        var s = TestEnv.FastSettings(lib);
        s.SafetyNetFiles = 5;
        var history = History.Load(Path.Combine(dir, "history.json"));
        using var engine = new Engine(s, history) { LogPath = Path.Combine(dir, "log.txt"), Version = "1.2.3" };
        await engine.ScanAsync();
        await engine.RunAsync();
        Assert.Equal(JobState.Done, Assert.Single(engine.Jobs).State);
        Assert.Empty(Directory.Exists(engine.JournalFolder) ? Directory.GetFiles(engine.JournalFolder) : Array.Empty<string>());
        var rec = history.Peek(Path.Combine(lib, "Movie (2020)", "Movie (2020).mkv"));
        Assert.True(File.Exists(rec!.SafetyPath));
    }

    // ---------- the file changed after the scan ----------

    [Fact]
    public async Task ChangedSinceTheScan_IsReadAgainBeforeConverting()
    {
        var dir = TestEnv.NewDir("rescan");
        var lib = Path.Combine(dir, "lib");
        var file = new MediaBuilder(dir).Seconds(61).SmallVideo().Audio("aac", 2, "eng").Audio("aac", 2, "fre").Build("lib/M/M.mkv");
        var s = TestEnv.FastSettings(lib);
        var history = History.Load(Path.Combine(dir, "history.json"));
        using var engine = new Engine(s, history) { LogPath = Path.Combine(dir, "log.txt") };
        engine.Logged += _out.WriteLine;
        await engine.ScanAsync();
        // Replaced with a release that has one audio track (different stream layout), before the queue reaches it.
        var other = new MediaBuilder(TestEnv.NewDir("rescan2")).Seconds(62).SmallVideo().Audio("aac", 2, "eng").Build("x/M.mkv");
        File.Move(other, file, overwrite: true);
        await engine.RunAsync();
        Assert.Equal(JobState.Done, Assert.Single(engine.Jobs).State);
        var o = await MediaInfo.ProbeAsync(file, default);
        Assert.Single(o.Audio);
        Assert.InRange(o.Duration, 61.5, 62.5); // it's the new one that was converted
    }

    // ---------- reading the original fails part way ----------

    [Theory]
    [InlineData("[in#0/matroska @ 0x55] Error during demuxing: Input/output error", true)]
    [InlineData("[matroska,webm @ 0x1] Read error at pos. 123 (I/O error)", true)]
    [InlineData("[h264 @ 0x1] error while decoding MB 12 34, bytestream -5", false)]
    [InlineData("[hevc @ 0x2] Could not find ref with POC 12", false)]
    public void ReadErrorsAreTold_FromDamagedFrames(string line, bool readError) =>
        Assert.Equal(readError, Transcoder.ReadError("frame=1\n" + line + "\n") is not null);

    [Fact]
    public async Task CutOffOutput_FailsTheCheck()
    {
        var dir = TestEnv.NewDir("cutoff");
        var lib = Path.Combine(dir, "lib");
        var src = new MediaBuilder(dir).Seconds(30).Audio("aac", 2, "eng").Build("lib/Movie/Movie.mkv");
        var s = TestEnv.FastSettings(lib);
        s.Handling = OriginalHandling.WriteToOutputFolder;
        s.OutputFolder = Path.Combine(dir, "out");
        var job = new Job { Path = src, Root = lib, Media = await MediaInfo.ProbeAsync(src, default) };
        Assert.True(job.Media.VideoDuration > 29);
        await new Transcoder(s, EncoderKind.X265, _out.WriteLine, (_, _) => { }).ProcessAsync(job, default);
        var output = Path.Combine(s.OutputFolder, "lib", "Movie", "Movie.mkv");
        Assert.True(File.Exists(output));
        // 1.5 seconds missing at the end: within the old 2-second allowance, not within the new one.
        var cut = Path.Combine(dir, "cut.mkv");
        MediaBuilder.Run(new[] { "-y", "-i", output, "-t", "28.5", "-map", "0", "-c", "copy", cut });
        var v = new Verifier(s, EncoderKind.X265, _out.WriteLine, (_, _) => { });
        var ex = await Assert.ThrowsAnyAsync<InvalidOperationException>(() => v.VerifyAsync(job, cut, null, job.Media.Width, job.Media.Height, default));
        Assert.Contains("long", ex.Message);
    }

    [Theory]
    [InlineData(true)]  // the whole-file score reads the original
    [InlineData(false)] // without it, copying out the original's subtitles does
    public async Task OriginalUnreadablePartWay_InTheCheck_IsADriveProblem(bool fullCheck)
    {
        if (!OperatingSystem.IsWindows()) return; // a locked range fails other programs' reads only on Windows
        var dir = TestEnv.NewDir("check-cutoff");
        var lib = Path.Combine(dir, "lib");
        var src = new MediaBuilder(dir).Seconds(30).Audio("aac", 2, "eng").Srt("eng").Build("lib/Movie/Movie.mkv");
        var s = TestEnv.FastSettings(lib);
        s.Handling = OriginalHandling.WriteToOutputFolder;
        s.OutputFolder = Path.Combine(dir, "out");
        s.FullFileCheck = fullCheck;
        var job = new Job { Path = src, Root = lib, Media = await MediaInfo.ProbeAsync(src, default) };
        await new Transcoder(s, EncoderKind.X265, _out.WriteLine, (_, _) => { }).ProcessAsync(job, default);
        var output = Path.Combine(s.OutputFolder, "lib", "Movie", "Movie.mkv");
        // The NAS stops answering part way through the original: ffmpeg takes that for its end, and exits fine.
        using var held = new FileStream(src, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        held.Lock(held.Length / 2, held.Length / 4);
        var v = new Verifier(s, EncoderKind.X265, _out.WriteLine, (_, _) => { });
        var ex = await Assert.ThrowsAnyAsync<InvalidOperationException>(() => v.VerifyAsync(job, output, null, job.Media.Width, job.Media.Height, default));
        _out.WriteLine(ex.Message);
        Assert.True(Engine.DriveFailed(ex, job), ex.Message); // tried again once it's back, not failed for good
    }

    [Fact]
    public async Task FrameCountsAreRead_WhenTrustworthy()
    {
        var dir = TestEnv.NewDir("frames");
        var mp4 = new MediaBuilder(dir).Seconds(4).Audio("aac", 2, "eng").Build("a.mp4");
        var m = await MediaInfo.ProbeAsync(mp4, default);
        Assert.InRange(m.VideoFrames, 99, 101); // 4 s at 25 fps
        Assert.InRange(m.VideoDuration, 3.9, 4.1);
        var mkv = new MediaBuilder(dir).Seconds(4).Audio("aac", 2, "eng").Build("b.mkv");
        Assert.InRange((await MediaInfo.ProbeAsync(mkv, default)).VideoDuration, 3.9, 4.1); // from the DURATION tag
    }

    // ---------- the AI's language guess ----------

    sealed class GuessingAdvisor(string language) : IAdvisor
    {
        public bool Ready => true;
        /// <summary>Shown as the AI's wake would be, while the guess waits for it.</summary>
        public string? Waiting;
        public Task<ContentTune?> TuneAsync(IReadOnlyList<byte[]> frames, MediaInfo m, CancellationToken ct) => Task.FromResult<ContentTune?>(null);
        public Task<VisualVerdict?> VisualCheckAsync(IReadOnlyList<byte[]> pairs, CancellationToken ct) => Task.FromResult<VisualVerdict?>(null);
        public Task<FailureFix?> AdviseAsync(string error, MediaInfo m, string file, string logTail, CancellationToken ct) => Task.FromResult<FailureFix?>(null);
        public Task<(string Language, double Confidence)?> GuessOriginalLanguageAsync(string file, IEnumerable<string> audioTracks, CancellationToken ct)
        {
            if (Waiting is not null) AiHost.Waiting?.Invoke(Waiting);
            return Task.FromResult<(string, double)?>((language, 0.95));
        }
    }

    [Fact]
    public async Task AiLanguageGuess_WaitingForTheAiToWake_IsShownOnTheFile()
    {
        // The guess wakes the sleeping AI, which can wait for room on the graphics card: before, the file said "Starting…".
        var dir = TestEnv.NewDir("guess-wait");
        var lib = Path.Combine(dir, "lib");
        new MediaBuilder(dir).Seconds(61).SmallVideo().Audio("aac", 2, "eng").Audio("aac", 2, "fre").Build("lib/Some Film/Some Film.mkv");
        var history = History.Load(Path.Combine(dir, "history.json"));
        var ai = new GuessingAdvisor("eng") { Waiting = "Waiting for the AI: it wakes once the graphics card has room…" };
        using var engine = new Engine(TestEnv.FastSettings(lib), history) { LogPath = Path.Combine(dir, "log.txt"), Advisor = ai };
        var shown = new List<string>();
        engine.Progress += (_, text, _) => { lock (shown) shown.Add(text); };
        await engine.ScanAsync();
        history.Peek(Path.Combine(lib, "Some Film", "Some Film.mkv"))!.New = true; // a new file: the AI guesses its language
        await engine.RunAsync();
        Assert.Equal(JobState.Done, Assert.Single(engine.Jobs).State);
        Assert.Contains(ai.Waiting, shown);
    }

    [Theory]
    [InlineData("fre", 2)] // contradicts the file's main (first, default) track: nothing is dropped on a guess
    [InlineData("eng", 1)] // agrees with it: the dub goes
    public async Task AiLanguageGuess_OnlyDropsTracksWhenTheFileAgrees(string guess, int audioLeft)
    {
        var dir = TestEnv.NewDir("guess-" + guess);
        var lib = Path.Combine(dir, "lib");
        var file = new MediaBuilder(dir).Seconds(61).SmallVideo().Audio("aac", 2, "eng").Audio("aac", 2, "fre").Build("lib/Some Film/Some Film.mkv");
        var s = TestEnv.FastSettings(lib);
        var history = History.Load(Path.Combine(dir, "history.json"));
        using var engine = new Engine(s, history) { LogPath = Path.Combine(dir, "log.txt"), Advisor = new GuessingAdvisor(guess) };
        engine.Logged += _out.WriteLine;
        await engine.ScanAsync();
        history.Peek(file)!.New = true; // a new file: the AI guesses its language
        await engine.RunAsync();
        Assert.Equal(JobState.Done, Assert.Single(engine.Jobs).State);
        Assert.Equal(audioLeft, (await MediaInfo.ProbeAsync(file, default)).Audio.Count);
    }

    // ---------- the safety net's own deletions ----------

    [Fact]
    public void Purge_WrongClock_NothingGoes_AndDaysStartLater()
    {
        var dir = TestEnv.NewDir("clock");
        var lib = Path.Combine(dir, "lib");
        var copy = Touch(lib, $"{Transcoder.SafetyFolderName}/M/M.mkv");
        var h = History.Load(Path.Combine(dir, "h.json"));
        var s = new AppSettings { Folders = { lib }, SafetyNetDays = 3 };
        var wrong = new DateTime(2003, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        h.Put(Touch(lib, "M/M.mkv"), new FileRecord { SafetyPath = copy, SafetyUntilUtc = SafetyNet.Until(wrong, s) });
        Assert.Equal(DateTime.MaxValue, h.Peek(Path.Combine(lib, "M", "M.mkv"))!.SafetyUntilUtc);
        Assert.Equal(0, SafetyNet.PurgeDue(h, s, _out.WriteLine, wrong));
        var now = DateTime.UtcNow;
        Assert.Equal(0, SafetyNet.PurgeDue(h, s, _out.WriteLine, now)); // stamped now: three days from today
        Assert.True(File.Exists(copy));
        Assert.InRange(h.Peek(Path.Combine(lib, "M", "M.mkv"))!.SafetyUntilUtc!.Value, now.AddDays(2.9), now.AddDays(3.1));
        Assert.Equal(1, SafetyNet.PurgeDue(h, s, _out.WriteLine, now.AddDays(4)));
        Assert.False(File.Exists(copy));
    }

    [Fact]
    public void Purge_NeverDeletesOutsideASafetyFolder()
    {
        var dir = TestEnv.NewDir("purge-outside");
        var lib = Path.Combine(dir, "lib");
        var real = Touch(lib, "M/M.mkv");
        var h = History.Load(Path.Combine(dir, "h.json"));
        h.Put(real, new FileRecord { SafetyPath = real, SafetyUntilUtc = DateTime.UtcNow.AddDays(-1) });
        SafetyNet.PurgeDue(h, new AppSettings { Folders = { lib } }, _out.WriteLine, DateTime.UtcNow);
        Assert.True(File.Exists(real));
    }

    [Fact]
    public void ReplacedFile_KeepsItsSafetyCopyOnRecord()
    {
        var dir = TestEnv.NewDir("carry");
        var f = Touch(dir, "M.mkv", "v1");
        var h = History.Load(Path.Combine(dir, "h.json"));
        h.Put(f, new FileRecord { SafetyPath = "/x/.any2hevc-safety/M.mkv", SafetyUntilUtc = DateTime.UtcNow.AddDays(2) });
        File.WriteAllText(f, "version two");
        Assert.Null(h.Get(f, new FileInfo(f)));
        h.Put(f, new FileRecord());
        Assert.Equal("/x/.any2hevc-safety/M.mkv", h.Peek(f)!.SafetyPath); // still purged when due, never orphaned
    }

    [Fact]
    public void Revert_CanRestoreFromTheSafetyNet()
    {
        var dir = TestEnv.NewDir("revert-safety");
        var lib = Path.Combine(dir, "lib");
        var converted = Touch(lib, "M/M.mkv", "HEVC");
        var copy = Touch(lib, $"{Transcoder.SafetyFolderName}/M/M.mp4", "ORIGINAL!");
        var h = History.Load(Path.Combine(dir, "h.json"));
        h.Put(converted, new FileRecord
        {
            Outcome = Outcome.Done, OriginalSize = 9, NewSize = 4, OriginalPath = Path.Combine(lib, "M", "M.mp4"),
            SafetyPath = copy, SafetyUntilUtc = DateTime.UtcNow.AddDays(2),
        });
        var plan = Revert.Prepare(h, new AppSettings { Folders = { lib } });
        var item = Assert.Single(plan.Items);
        Assert.True(item.FromSafetyNet);
        Revert.Run(item, "");
        Assert.Equal("ORIGINAL!", File.ReadAllText(Path.Combine(lib, "M", "M.mp4")));
        Assert.False(File.Exists(converted));
        Assert.Empty(Revert.Prepare(h, new AppSettings { Folders = { lib } }, forDelete: true).Items.Where(i => i.FromSafetyNet));
    }
}

public class ChildProcessTests
{
    [Fact]
    public void Stop_ReturnsOnlyOnceTheyAreGone()
    {
        TestEnv.Init();
        // A tool that would run for ever, started the way the app starts its tools.
        var p = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(Tools.FFmpeg!, "-v error -f lavfi -i testsrc2=s=640x360 -f null -")
            { UseShellExecute = false, CreateNoWindow = true })!;
        Thread.Sleep(500);
        ChildProcesses.Stop(new[] { p });
        // The app closes right after this: nothing may still be running (or holding graphics memory) by then.
        Assert.True(p.HasExited);
    }

    [Fact]
    public async Task ToolThatRunsAway_IsHeldToItsCap_TheAiIsNot()
    {
        if (!OperatingSystem.IsWindows()) return;
        // In his run one ffmpeg took 122 GB, and every check beside it failed for lack of memory. Asked for 20 GB at once
        // (committed, never touched), a tool is refused; the same ask outside the cap (as the AI runs) is granted.
        var ps = Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe");
        var ask = "Add-Type -Name K -Namespace W -MemberDefinition '[DllImport(\"kernel32.dll\")] public static extern IntPtr VirtualAlloc(IntPtr a, UIntPtr s, uint t, uint p);'; " +
                  "if ([W.K]::VirtualAlloc([IntPtr]::Zero, [UIntPtr][uint64]20GB, 0x3000, 4) -eq [IntPtr]::Zero) { exit 3 } else { exit 0 }";
        var args = new List<string> { "-NoProfile", "-NonInteractive", "-EncodedCommand", Convert.ToBase64String(System.Text.Encoding.Unicode.GetBytes(ask)) };
        Assert.True(20L << 30 > JobObject.ToolMemoryLimit);
        Assert.Equal(3, (await Tools.RunOnceAsync(ps, args, default, false, null)).ExitCode);
        var psi = new System.Diagnostics.ProcessStartInfo(ps) { UseShellExecute = false, CreateNoWindow = true };
        args.ForEach(psi.ArgumentList.Add);
        using var ai = System.Diagnostics.Process.Start(psi)!;
        ChildProcesses.Track(ai); // as AiHost does
        ai.WaitForExit();
        Assert.Equal(0, ai.ExitCode);
    }
}
