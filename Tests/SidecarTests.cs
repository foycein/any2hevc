using System.Security.Cryptography;
using Any2Hevc.Subs;
using Xunit;
using Xunit.Abstractions;

namespace Any2Hevc.Tests;

/// <summary>
/// The subtitle files next to the videos (Bazarr's): which belong to which video, and deleting them for good only once their
/// subtitles are in the file and recorded, or at the next start by the video's stamp after a crash.
/// </summary>
public class SidecarTests
{
    readonly ITestOutputHelper _out;
    public SidecarTests(ITestOutputHelper o) => _out = o;

    internal const string Arabic = "1\n00:00:01,000 --> 00:00:02,000\nمرحبا يا صديقي\n\n2\n00:00:03,000 --> 00:00:04,500\nكيف حالك اليوم؟\n";
    const string English = "1\n00:00:01,000 --> 00:00:02,000\nHello, my friend\n\n2\n00:00:03,000 --> 00:00:04,500\nHow are you today?\n";

    static string Touch(string dir, string name, string text)
    {
        var p = Path.Combine(dir, name);
        Directory.CreateDirectory(Path.GetDirectoryName(p)!);
        File.WriteAllText(p, text);
        return p;
    }

    static string[] Seen(string video) => Library.Sidecars(video)
        .Select(s => $"{Path.GetFileName(s.Path)}: {s.Language}{(s.Forced ? " forced" : "")}{(s.HearingImpaired ? " hi" : "")}")
        .OrderBy(x => x, StringComparer.Ordinal).ToArray();

    [Fact]
    public void Sidecars_AreTheVideosOwn_WithTheirLanguageAndKind()
    {
        var dir = TestEnv.NewDir("sidecars");
        var plain = Touch(dir, "Monsters, Inc. (2001).mkv", "a video");
        var bluray = Touch(dir, "Monsters, Inc. (2001) Bluray-1080p.mkv", "another copy");
        foreach (var tail in new[] { ".en.srt", ".ar.forced.srt", ".Arabic.srt", ".en.hi.srt", ".hi.srt", ".forced.srt", ".English.sdh.ass", ".srt",
                                     ".Directors Cut.srt", ".en.txt" })
            Touch(dir, "Monsters, Inc. (2001)" + tail, English);
        Touch(dir, "Monsters, Inc. (2001) Bluray-1080p.en.srt", English);
        Touch(dir, "Monsters, Inc. (2001) Bluray-1080p.ara.ssa", English);

        Assert.Equal(new[]
        {
            "Monsters, Inc. (2001).Arabic.srt: ara",
            "Monsters, Inc. (2001).English.sdh.ass: eng hi",
            "Monsters, Inc. (2001).ar.forced.srt: ara forced",
            "Monsters, Inc. (2001).en.hi.srt: eng hi",
            "Monsters, Inc. (2001).en.srt: eng",
            "Monsters, Inc. (2001).forced.srt: und forced",
            "Monsters, Inc. (2001).hi.srt: und hi", // hearing-impaired with no language: not Hindi
            "Monsters, Inc. (2001).srt: und",
        }.OrderBy(x => x, StringComparer.Ordinal), Seen(plain)); // "Directors Cut" is no language: not its subtitles
        Assert.Equal(new[] { "Monsters, Inc. (2001) Bluray-1080p.ara.ssa: ara", "Monsters, Inc. (2001) Bluray-1080p.en.srt: eng" }, Seen(bluray));

        // How it looked when found, and its text's hash: deleted only as it was, recognised when downloaded again.
        var en = Library.Sidecars(plain).Single(s => s.Path.EndsWith(".en.srt"));
        Assert.Equal(FileStamp.Of(en.Path), en.Stamp);
        Assert.Equal(Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(en.Path))), en.Hash);
    }

    [Fact]
    public void Sidecars_GoToTheVideoWithTheLongestName()
    {
        // A director's cut next to the film: "Movie (2020).Cut.srt" is the cut's (read as the film's, "Cut" passed for a
        // three-letter language code).
        var dir = TestEnv.NewDir("sidecars-longest");
        var film = Touch(dir, "Movie (2020).mkv", "a video");
        var cut = Touch(dir, "Movie (2020).Cut.mkv", "a video");
        Touch(dir, "Movie (2020).Cut.srt", English);
        Touch(dir, "Movie (2020).Cut.en.srt", English);
        Touch(dir, "Movie (2020).en.srt", English);
        var ep = Touch(dir, "Show.S01E01.mkv", "a video");
        var part2 = Touch(dir, "Show.S01E01.Part2.mkv", "a video");
        Touch(dir, "Show.S01E01.Part2.srt", English);
        Touch(dir, "Show.S01E01.en.srt", English);
        Touch(dir, "Show.S01E02.en.srt", English); // the next episode's, its video not here (yet)

        Assert.Equal(new[] { "Movie (2020).en.srt: eng" }, Seen(film));
        Assert.Equal(new[] { "Movie (2020).Cut.en.srt: eng", "Movie (2020).Cut.srt: und" }, Seen(cut));
        Assert.Equal(new[] { "Show.S01E01.en.srt: eng" }, Seen(ep));
        Assert.Equal(new[] { "Show.S01E01.Part2.srt: und" }, Seen(part2));
        Assert.Empty(Library.Sidecars(Path.Combine(dir, "gone", "Show.S01E03.mkv"))); // a folder it can't read: none
    }

    [LibraryFixTests.WindowsFact]
    public void Sidecars_BeingWritten_AreNotOffered()
    {
        // Bazarr writing one (open with no sharing): not read, so neither used nor deleted, and the others still offered.
        var dir = TestEnv.NewDir("sidecars-locked");
        var video = Touch(dir, "Movie (2020).mkv", "a video");
        var ar = Touch(dir, "Movie (2020).ar.srt", Arabic);
        Touch(dir, "Movie (2020).en.srt", English);
        using (new FileStream(ar, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            Assert.Equal(new[] { "Movie (2020).en.srt: eng" }, Seen(video));
    }

    /// <summary>A film we converted, with Bazarr's two subtitle files next to it, and the job whose subtitles used them.</summary>
    static (Job Job, string Video, string Journals) Film(string name)
    {
        var dir = TestEnv.NewDir(name);
        var lib = Path.Combine(dir, "lib");
        var video = Touch(lib, "Movie (2020)/Movie (2020).mkv", "the converted film");
        Touch(lib, "Movie (2020)/Movie (2020).ar.srt", Arabic);
        Touch(lib, "Movie (2020)/Movie (2020).en.srt", English);
        var job = new Job { Path = video, Root = lib, SubtitlesComplete = true, Sidecars = Library.Sidecars(video).ToList() };
        Assert.Equal(2, job.Sidecars.Count);
        return (job, video, Path.Combine(dir, "swaps"));
    }

    static string Used(Job job, string language) => job.Sidecars!.Single(s => s.Language == language).Path;

    /// <summary>The transcoder's swap: the journal first, then the new file in the video's place (a rename keeps its stamp).</summary>
    static (FileStamp Before, FileStamp After) SwapIn(Job job, string journals)
    {
        var before = FileStamp.Of(job.Path);
        var temp = job.Path + ".any2hevc-tmp.mkv";
        File.WriteAllText(temp, "the film with its subtitles inside, a little bigger");
        var after = FileStamp.Of(temp);
        SidecarJournal.Write(job, journals, job.Path, before, after);
        File.Move(temp, job.Path, overwrite: true);
        job.State = JobState.Done;
        Assert.Equal(after, FileStamp.Of(job.Path));
        return (before, after);
    }

    static string[] JournalFiles(string journals) =>
        Directory.Exists(Path.Combine(journals, "subs")) ? Directory.GetFiles(Path.Combine(journals, "subs")) : Array.Empty<string>();

    static History NewHistory(string journals) => History.Load(Path.Combine(Path.GetDirectoryName(journals)!, "history.json"));

    [Fact]
    public void Finish_DeletesTheUsedFiles_OnlyOnceTheJobIsRecorded()
    {
        var (job, _, journals) = Film("sidecar-finish");
        SwapIn(job, journals);
        var journal = Assert.Single(JournalFiles(journals));
        Assert.Empty(SwapJournal.ReadAll(journals)); // a subfolder: older builds' swap recovery never reads it
        Assert.All(job.Sidecars!, s => Assert.True(File.Exists(s.Path))); // in the new file, but not recorded yet

        var log = new List<string>();
        SidecarJournal.Finish(job, log.Add);
        Assert.All(job.Sidecars!, s => Assert.False(File.Exists(s.Path)));
        Assert.False(File.Exists(journal));
        Assert.Equal(2, log.Count(l => l.Contains("deleted")));
    }

    [Fact]
    public void Finish_KeepsAFileThatChangedSinceItWasRead()
    {
        var (job, _, journals) = Film("sidecar-changed");
        SwapIn(job, journals);
        var ar = Used(job, "ara");
        File.WriteAllText(ar, Arabic + "\n3\n00:00:05,000 --> 00:00:06,000\nسطر جديد\n"); // Bazarr downloaded it again meanwhile

        SidecarJournal.Finish(job, _out.WriteLine);
        Assert.True(File.Exists(ar));
        Assert.False(File.Exists(Used(job, "eng")));
        Assert.Empty(JournalFiles(journals));
    }

    [LibraryFixTests.WindowsFact]
    public void Finish_ClearsReadOnly_AndKeepsItsJournalWhileADeleteFails()
    {
        var (job, _, journals) = Film("sidecar-locked");
        var (ar, en) = (Used(job, "ara"), Used(job, "eng"));
        File.SetAttributes(ar, FileAttributes.ReadOnly); // Windows won't delete it as it is
        SwapIn(job, journals);
        using (new FileStream(en, FileMode.Open, FileAccess.Read, FileShare.Read)) // a player has it open
            SidecarJournal.Finish(job, _out.WriteLine);
        Assert.False(File.Exists(ar));
        Assert.True(File.Exists(en));
        Assert.Single(JournalFiles(journals)); // tried again at the next start

        SidecarJournal.RecoverAll(journals, NewHistory(journals), _out.WriteLine);
        Assert.False(File.Exists(en));
        Assert.Empty(JournalFiles(journals));
    }

    [Fact]
    public void NothingIsWritten_ForSubtitlesNotComplete_OrBesideAnMp4()
    {
        var (job, video, journals) = Film("sidecar-not-written");
        var stamp = FileStamp.Of(video);
        var after = new FileStamp(stamp.Length + 1, DateTime.UtcNow);
        job.SubtitlesComplete = false; // not sure of them: tried again at the next sweep, its files kept meanwhile
        SidecarJournal.Write(job, journals, video, stamp, after);
        job.SubtitlesComplete = true;
        SidecarJournal.Write(job, journals, Path.ChangeExtension(video, ".mp4"), stamp, after); // made subtitles don't go into one
        SidecarJournal.Write(job, null, video, stamp, after); // no journal folder (a transcoder called on its own)
        Assert.Empty(JournalFiles(journals));

        job.State = JobState.Done;
        SidecarJournal.Finish(job, _out.WriteLine);
        Assert.All(job.Sidecars!, s => Assert.True(File.Exists(s.Path)));
    }

    [Fact]
    public void AMoveThatFailed_OrAJobNotDone_DeletesNothing()
    {
        var (job, video, journals) = Film("sidecar-drop");
        SidecarJournal.Write(job, journals, video, FileStamp.Of(video), new FileStamp(1, DateTime.UtcNow));
        SidecarJournal.Drop(job); // the move failed: nothing went in
        Assert.Empty(JournalFiles(journals));
        job.State = JobState.Done;
        SidecarJournal.Finish(job, _out.WriteLine);
        Assert.All(job.Sidecars!, s => Assert.True(File.Exists(s.Path)));

        // Moved, then not done: the next start decides by the video's stamp.
        SwapIn(job, journals);
        job.State = JobState.Failed;
        SidecarJournal.Finish(job, _out.WriteLine);
        Assert.All(job.Sidecars!, s => Assert.True(File.Exists(s.Path)));
        Assert.Single(JournalFiles(journals));
    }

    [Fact]
    public void Recovery_AfterTheMove_DeletesThem_AndRecordsTheFileAsChecked()
    {
        // A crash after the new file went in, before its record (the record is still the old file's): at the start its files
        // go, and its record becomes the new file's, checked, to be read again at the scan.
        var (job, video, journals) = Film("sidecar-recover-after");
        var history = NewHistory(journals);
        history.Put(video, new FileRecord { Outcome = Outcome.Done, Media = new MediaInfo(), MissingSubs = new() { "ara" },
            Sidecars = new() { new SidecarSeen("Movie (2020).ar.srt", "SEEN-BEFORE") } });
        var (_, after) = SwapIn(job, journals);

        SidecarJournal.RecoverAll(journals, history, _out.WriteLine);
        Assert.All(job.Sidecars!, s => Assert.False(File.Exists(s.Path)));
        Assert.Empty(JournalFiles(journals));
        var rec = NewHistory(journals).Get(video, new FileInfo(video)); // saved, and the new file's
        Assert.NotNull(rec);
        Assert.Null(rec.Media);
        Assert.Equal(after.Length, rec.NewSize);
        Assert.Equal(FileRecord.CheckVersion, rec.SubtitlesChecked);
        Assert.Null(rec.MissingSubs);
        Assert.Equal(new[] { "SEEN-BEFORE" }.Concat(job.Sidecars!.Select(s => s.Hash)), rec.Sidecars!.Select(s => s.Hash));
    }

    [Fact]
    public void Recovery_AfterTheMove_MakesTheOriginalsRecordTheNewFiles()
    {
        // The original's own record (read, never converted): its new file replaced it in place, a move that writes no swap
        // journal to record it, so this is the only record the new file gets before the scan.
        var (job, video, journals) = Film("sidecar-recover-unconverted");
        var history = NewHistory(journals);
        history.Put(video, new FileRecord { Media = new MediaInfo(), New = true });
        var (before, after) = SwapIn(job, journals);

        SidecarJournal.RecoverAll(journals, history, _out.WriteLine);
        Assert.All(job.Sidecars!, s => Assert.False(File.Exists(s.Path))); // in the new file: they go
        var rec = NewHistory(journals).Get(video, new FileInfo(video)); // saved, and the new file's
        Assert.True(rec is { Outcome: Outcome.Done, Media: null, New: false, SubtitlesChecked: FileRecord.CheckVersion });
        Assert.Equal<(long?, long?)>((before.Length, after.Length), (rec!.OriginalSize, rec.NewSize));
    }

    [Fact]
    public void Recovery_AfterTheRecord_DeletesThem_AndMarksTheRecord()
    {
        var (job, video, journals) = Film("sidecar-recover-recorded");
        var history = NewHistory(journals);
        var (_, after) = SwapIn(job, journals);
        var ar = job.Sidecars!.Single(s => s.Language == "ara");
        history.Put(video, new FileRecord { Outcome = Outcome.Done, Media = new MediaInfo { Size = after.Length },
            Sidecars = new() { new SidecarSeen(Path.GetFileName(ar.Path), ar.Hash) } }, after); // the same text seen before: listed once

        SidecarJournal.RecoverAll(journals, history, _out.WriteLine);
        Assert.All(job.Sidecars!, s => Assert.False(File.Exists(s.Path)));
        Assert.Empty(JournalFiles(journals));
        var rec = history.Get(video, new FileInfo(video))!;
        Assert.Equal(after.Length, rec.Media!.Size); // the new file's already: kept as it is
        Assert.Equal(FileRecord.CheckVersion, rec.SubtitlesChecked);
        Assert.Equal(job.Sidecars!.Select(s => s.Hash).Order(), rec.Sidecars!.Select(s => s.Hash).Order());
    }

    [Fact]
    public void Recovery_BeforeTheMove_KeepsThem()
    {
        var (job, video, journals) = Film("sidecar-recover-before");
        var history = NewHistory(journals);
        history.Put(video, new FileRecord { Outcome = Outcome.Done });
        var before = FileStamp.Of(video);
        SidecarJournal.Write(job, journals, video, before, new FileStamp(before.Length + 9, DateTime.UtcNow)); // then a crash
        var log = new List<string>();

        SidecarJournal.RecoverAll(journals, history, log.Add);
        Assert.All(job.Sidecars!, s => Assert.True(File.Exists(s.Path)));
        Assert.Empty(JournalFiles(journals));
        Assert.Equal(0, history.Peek(video)!.SubtitlesChecked);
        Assert.Empty(log);
    }

    [Fact]
    public void Recovery_OfAVideoReplacedSince_KeepsThem()
    {
        var (job, video, journals) = Film("sidecar-recover-replaced");
        SwapIn(job, journals);
        File.WriteAllText(video, "Radarr's upgrade: another file altogether"); // before the next start
        var log = new List<string>();

        SidecarJournal.RecoverAll(journals, NewHistory(journals), log.Add);
        Assert.All(job.Sidecars!, s => Assert.True(File.Exists(s.Path)));
        Assert.Empty(JournalFiles(journals));
        Assert.Contains(log, l => l.Contains("replaced"));
    }

    [Fact]
    public void Recovery_WhileTheLibraryIsAway_KeepsTheJournalForNextTime()
    {
        var (job, _, journals) = Film("sidecar-recover-away");
        SwapIn(job, journals);
        var away = job.Root + "-away";
        Directory.Move(job.Root, away); // the NAS is off at the start
        SidecarJournal.RecoverAll(journals, NewHistory(journals), _out.WriteLine);
        Assert.Single(JournalFiles(journals));

        Directory.Move(away, job.Root);
        SidecarJournal.RecoverAll(journals, NewHistory(journals), _out.WriteLine);
        Assert.All(job.Sidecars!, s => Assert.False(File.Exists(s.Path)));
        Assert.Empty(JournalFiles(journals));
    }

    [Fact]
    public void Recovery_OfAJournalCutOffAsItWasWritten_KeepsTheFiles()
    {
        // Written and flushed before the move: cut off, nothing moved.
        var (job, _, journals) = Film("sidecar-recover-cut");
        Directory.CreateDirectory(Path.Combine(journals, "subs"));
        File.WriteAllText(Path.Combine(journals, "subs", "20261125000000-cut.json"), "{\"Root\":\"D:\\\\li");
        SidecarJournal.RecoverAll(journals, NewHistory(journals), _out.WriteLine);
        Assert.All(job.Sidecars!, s => Assert.True(File.Exists(s.Path)));
        Assert.Empty(JournalFiles(journals));
    }

    [Fact]
    public void Recovery_OfAJournalItCantSettle_DoesntStopTheStart()
    {
        // Damaged (a name no path can have): kept and said, and the journals after it still settle.
        var (job, _, journals) = Film("sidecar-recover-bad");
        Directory.CreateDirectory(Path.Combine(journals, "subs"));
        var bad = Path.Combine(journals, "subs", "20261125000000-bad.json");
        File.WriteAllText(bad, System.Text.Json.JsonSerializer.Serialize(new { job.Root, Video = job.Path + "\0", Sidecars = job.Sidecars }));
        SwapIn(job, journals);
        var log = new List<string>();

        SidecarJournal.RecoverAll(journals, NewHistory(journals), log.Add);
        Assert.Contains(log, l => l.StartsWith("Could not finish the subtitle files"));
        Assert.Equal(bad, Assert.Single(JournalFiles(journals)));
        Assert.All(job.Sidecars!, s => Assert.False(File.Exists(s.Path)));
    }

    [Fact]
    public void Recovery_WithNothingToFinish_LeavesTheHistoryAlone()
    {
        // Every start: his history is 13.8 MB, written again for nothing once the folder exists.
        var (_, _, journals) = Film("sidecar-recover-none");
        Directory.CreateDirectory(Path.Combine(journals, "subs"));
        SidecarJournal.RecoverAll(journals, NewHistory(journals), _out.WriteLine);
        Assert.False(File.Exists(Path.Combine(Path.GetDirectoryName(journals)!, "history.json")));
    }

    [Fact]
    public void Recovery_OfAConversionToANewName_GoesByTheNewFile()
    {
        // An MP4 that becomes MKV: before its move there's no MKV yet, so nothing moved and its files stay; after it, they go.
        var dir = TestEnv.NewDir("sidecar-new-name");
        var lib = Path.Combine(dir, "lib");
        var mp4 = Touch(lib, "Movie (2020)/Movie (2020).mp4", "the original");
        var bazarr = Touch(lib, "Movie (2020)/Movie (2020).ar.srt", Arabic);
        var mkv = Path.ChangeExtension(mp4, ".mkv");
        var job = new Job { Path = mp4, Root = lib, SubtitlesComplete = true, Sidecars = Library.Sidecars(mp4).ToList(), State = JobState.Done };
        var journals = Path.Combine(dir, "swaps");
        var temp = mkv + ".any2hevc-tmp.mkv";
        File.WriteAllText(temp, "the new file, its Arabic inside");
        var log = new List<string>();

        SidecarJournal.Write(job, journals, mkv, default, FileStamp.Of(temp));
        SidecarJournal.RecoverAll(journals, NewHistory(journals), log.Add); // a crash before the move
        Assert.True(File.Exists(bazarr));
        Assert.Empty(JournalFiles(journals));
        Assert.Empty(log);

        SidecarJournal.Write(job, journals, mkv, default, FileStamp.Of(temp));
        File.Move(temp, mkv);
        File.Delete(mp4);
        SidecarJournal.RecoverAll(journals, NewHistory(journals), log.Add); // a crash after it
        Assert.False(File.Exists(bazarr));
        Assert.Empty(JournalFiles(journals));
    }

    [Fact]
    public void DeleteKnown_DeletesTheSameTextAgain_OnceTheFileIsCheckedComplete()
    {
        // Bazarr downloads one it had again, word for word: recognised by its text, deleted with no copy of the video.
        var (job, video, _) = Film("sidecar-known");
        var ar = job.Sidecars!.Single(s => s.Language == "ara");
        File.Delete(ar.Path);
        var again = Touch(Path.GetDirectoryName(video)!, "Movie (2020).ara.srt", Arabic); // under another name this time
        var at = FileStamp.Of(video);
        var rec = new FileRecord { Size = at.Length, ModifiedUtc = at.ModifiedUtc, Outcome = Outcome.Done, SubtitlesChecked = FileRecord.CheckVersion,
            Sidecars = new() { new SidecarSeen("Movie (2020).ar.srt", ar.Hash) } };

        Assert.Equal(1, SidecarJournal.DeleteKnown(video, rec, _out.WriteLine));
        Assert.False(File.Exists(again));
        Assert.True(File.Exists(Used(job, "eng"))); // its text was never used
    }

    [Fact]
    public void DeleteKnown_KeepsThem_UnlessTheRecordIsOfTheCheckedFileAsItIsNow()
    {
        var (job, video, _) = Film("sidecar-known-not");
        var ar = job.Sidecars!.Single(s => s.Language == "ara");
        FileRecord Rec(int checkedAt, FileStamp at) => new() { Size = at.Length, ModifiedUtc = at.ModifiedUtc, Outcome = Outcome.Done,
            SubtitlesChecked = checkedAt, Sidecars = new() { new SidecarSeen("Movie (2020).ar.srt", ar.Hash) } };
        var now = FileStamp.Of(video);
        Assert.Equal(0, SidecarJournal.DeleteKnown(video, Rec(0, now), _out.WriteLine)); // not checked (or at an older check)
        Assert.Equal(0, SidecarJournal.DeleteKnown(video, Rec(FileRecord.CheckVersion, new FileStamp(now.Length + 1, now.ModifiedUtc)), _out.WriteLine)); // replaced since
        Assert.True(File.Exists(ar.Path));

        var mp4 = Touch(Path.GetDirectoryName(video)!, "Clip.mp4", "an MP4 kept as MP4");
        var its = Touch(Path.GetDirectoryName(video)!, "Clip.ar.srt", Arabic);
        Assert.Equal(0, SidecarJournal.DeleteKnown(mp4, Rec(FileRecord.CheckVersion, FileStamp.Of(mp4)), _out.WriteLine));
        Assert.True(File.Exists(its));
    }
}

/// <summary>The transcoder and the verifier around the subtitle files: what goes into the file, and when they may go.</summary>
[Collection("ffmpeg")] // Staging's switch is shared by the whole process
public class SidecarJobTests
{
    readonly ITestOutputHelper _out;
    public SidecarJobTests(ITestOutputHelper o) { _out = o; TestEnv.Init(); }

    static MediaBuilder Hevc(string dir) => new MediaBuilder(dir).Seconds(6)
        .Video("testsrc2=s=320x240:r=25", "libx265", "-pix_fmt", "yuv420p10le", "-preset", "ultrafast", "-x265-params", "log-level=error");

    /// <summary>A film we converted before, with Bazarr's Arabic subtitle file next to it.</summary>
    static string Converted(string dir, bool arabicInside = false, string ext = ".mkv")
    {
        var b = Hevc(dir).Audio("aac", 2, "eng").Srt("eng", ext == ".mkv" ? "English" : "");
        if (arabicInside) b.Srt("ara", "Arabic");
        var film = b.Meta(MediaInfo.OurTag, $"x265 24, rules {Transcoder.RulesVersion}, v2.0.0").Build("lib/Movie (2020)/Movie (2020)" + ext);
        File.WriteAllText(Path.ChangeExtension(film, ".ar.srt"), SidecarTests.Arabic);
        return film;
    }

    static Job SweepJob(string film, AppSettings s, MediaInfo m) =>
        new() { Path = film, Root = s.Folders[0], Media = m, OriginalLanguage = "eng", SubtitlesOnly = true, Sweep = true, MayUseAi = true };

    /// <summary>The workshop's answer: the planned tracks, then <paramref name="made"/>; the subtitle files next to the video used.</summary>
    static SubtitleResult Result(Job job, TrackPlan plan, bool complete, params SubOut[] made)
    {
        var r = new SubtitleResult { Complete = complete, Note = complete ? null : "not sure of the Arabic" };
        r.Tracks.AddRange(plan.Subtitles.Select(SubOut.From).Concat(made));
        r.Sidecars.AddRange(Library.Sidecars(job.Path));
        return r;
    }

    static SubOut MadeArabic(string file) => new(null, file, "ara", SubtitleRole.Full, false, "Arabic", false, false);

    Transcoder T(AppSettings s, string journals, List<string> progress) =>
        new(s, EncoderKind.X265, _out.WriteLine, (text, _) => { lock (progress) progress.Add(text); }) { JournalFolder = journals };

    static string[] JournalFiles(string journals) =>
        Directory.Exists(Path.Combine(journals, "subs")) ? Directory.GetFiles(Path.Combine(journals, "subs")) : Array.Empty<string>();

    static async Task<string> Text(string file, int track) =>
        (await Tools.RunAsync(Tools.FFmpeg!, new[] { "-v", "error", "-i", file, "-map", $"0:s:{track}", "-c:s", "srt", "-f", "srt", "-" }, default)).StdOut;

    [Fact]
    public async Task ASweepJobThatAddsATrack_DeletesTheSubtitleFile_OnlyOnceRecorded()
    {
        var dir = TestEnv.NewDir("sidecar-sweep");
        var film = Converted(dir);
        var bazarr = Path.ChangeExtension(film, ".ar.srt");
        var s = TestEnv.FastSettings(Path.Combine(dir, "lib"));
        var journals = Path.Combine(dir, "swaps");
        var made = Path.Combine(dir, "made-ara.srt"); // its lines, checked (in the workshop's own folder)
        File.Copy(bazarr, made);
        Transcoder.TestSubtitles.Value = (job, plan) => Result(job, plan, complete: true, MadeArabic(made));
        var job = SweepJob(film, s, await MediaInfo.ProbeAsync(film, default));
        await T(s, journals, new()).ProcessAsync(job, default);

        Assert.Equal(JobState.Done, job.State);
        Assert.Equal(new[] { "eng", "ara" }, (await MediaInfo.ProbeAsync(film, default)).Subtitles.Select(x => x.Language));
        Assert.Contains("كيف حالك اليوم؟", await Text(film, 1));
        Assert.True(job.SubtitlesComplete);
        Assert.Equal(bazarr, Assert.Single(job.Sidecars!).Path);
        // In the file, not recorded yet: it stays until the engine has recorded the job.
        Assert.True(File.Exists(bazarr));
        Assert.Single(JournalFiles(journals));

        SidecarJournal.Finish(job, _out.WriteLine);
        Assert.False(File.Exists(bazarr));
        Assert.Empty(JournalFiles(journals));
    }

    [Fact]
    public async Task ASweepJobWithNothingToChange_IsNeitherRemuxedNorCopiedBack_AndDeletesWhatItJudged()
    {
        // People's Arabic is in the file already, better than Bazarr's: nothing goes in, and Bazarr's file goes.
        var dir = TestEnv.NewDir("sidecar-judged");
        var film = Converted(dir, arabicInside: true);
        var bazarr = Path.ChangeExtension(film, ".ar.srt");
        var s = TestEnv.FastSettings(Path.Combine(dir, "lib"));
        var journals = Path.Combine(dir, "swaps");
        var stamp = FileStamp.Of(film);
        var progress = new List<string>();
        Transcoder.TestSubtitles.Value = (job, plan) => Result(job, plan, complete: true);
        var job = SweepJob(film, s, await MediaInfo.ProbeAsync(film, default));
        Staging.Always = true; // on the NAS: a change would be copied back
        try { await T(s, journals, progress).ProcessAsync(job, default); }
        finally { Staging.Always = false; }

        Assert.Equal(JobState.Done, job.State);
        Assert.DoesNotContain(progress, p => p.StartsWith("Adding the subtitles") || p.StartsWith("Copying the new file back"));
        Assert.Equal(stamp, FileStamp.Of(film));
        Assert.Equal(stamp, job.SwappedIn); // recorded as the file it judged
        Assert.True(job.SubtitlesComplete);
        Assert.True(File.Exists(bazarr)); // until it's recorded
        SidecarJournal.Finish(job, _out.WriteLine);
        Assert.False(File.Exists(bazarr));
        Assert.Empty(JournalFiles(journals));

        // Not sure of its subtitles: nothing goes, and why is said.
        File.WriteAllText(bazarr, SidecarTests.Arabic);
        Transcoder.TestSubtitles.Value = (j, plan) => Result(j, plan, complete: false);
        job = SweepJob(film, s, await MediaInfo.ProbeAsync(film, default));
        await T(s, journals, progress).ProcessAsync(job, default);
        Assert.Equal(JobState.Done, job.State);
        Assert.False(job.SubtitlesComplete);
        Assert.Equal("not sure of the Arabic", job.SubtitlesNote);
        SidecarJournal.Finish(job, _out.WriteLine);
        Assert.True(File.Exists(bazarr));
        Assert.Empty(JournalFiles(journals));
    }

    [Fact]
    public async Task ATrackRenamed_IsWrittenIntoTheFile()
    {
        // A job whose tracks were all copied ended early, so a track given a new name kept its old one.
        var dir = TestEnv.NewDir("sidecar-title");
        var film = Converted(dir, arabicInside: true);
        var s = TestEnv.FastSettings(Path.Combine(dir, "lib"));
        var progress = new List<string>();
        Transcoder.TestSubtitles.Value = (job, plan) =>
        {
            var r = Result(job, plan, complete: true);
            int ar = r.Tracks.FindIndex(t => t.Language == "ara");
            r.Tracks[ar] = r.Tracks[ar] with { Title = "Arabic (AI)" };
            return r;
        };
        var job = SweepJob(film, s, await MediaInfo.ProbeAsync(film, default));
        await T(s, Path.Combine(dir, "swaps"), progress).ProcessAsync(job, default);

        Assert.Equal(JobState.Done, job.State);
        Assert.Contains(progress, p => p.StartsWith("Adding the subtitles"));
        Assert.Equal(new[] { "English", "Arabic (AI)" }, (await MediaInfo.ProbeAsync(film, default)).Subtitles.Select(x => x.Title));
    }

    [Fact]
    public async Task AMadeTrackWhoseTextIsntItsFiles_FailsTheJob_AndDeletesNothing()
    {
        // Bazarr's file goes on the strength of the check: the right number of lines at the right times, other words, passed.
        var dir = TestEnv.NewDir("sidecar-text");
        var film = Converted(dir);
        var bazarr = Path.ChangeExtension(film, ".ar.srt");
        var s = TestEnv.FastSettings(Path.Combine(dir, "lib"));
        var journals = Path.Combine(dir, "swaps");
        var made = Path.Combine(dir, "made-ara.srt");
        File.Copy(bazarr, made);
        Transcoder.TestSubtitles.Value = (job, plan) => Result(job, plan, complete: true, MadeArabic(made));
        var job = SweepJob(film, s, await MediaInfo.ProbeAsync(film, default));
        var stamp = FileStamp.Of(film);
        var t = new Transcoder(s, EncoderKind.X265, _out.WriteLine, (text, _) =>
        {
            // Muxed by now: the same lines at the same times, one word other.
            if (text.StartsWith("Checking the new file")) File.WriteAllText(made, SidecarTests.Arabic.Replace("صديقي", "عدوي"));
        }) { JournalFolder = journals };

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => t.ProcessAsync(job, default));
        Assert.Contains("text isn't its file's", ex.Message);
        Assert.Equal(stamp, FileStamp.Of(film)); // the file as it was
        Assert.Empty(JournalFiles(journals));
        SidecarJournal.Finish(job, _out.WriteLine); // as the engine does once it has recorded the failure
        Assert.True(File.Exists(bazarr));
    }

    [Fact]
    public async Task ATryWhoseWorkshopFailed_DeletesNothingAnEarlierTryUsed()
    {
        // The same job tried again (after the AI's advice): its first try's subtitle files, made into a track that never went
        // in, would have been deleted at the second try's end.
        var dir = TestEnv.NewDir("sidecar-retry");
        var film = Converted(dir);
        var bazarr = Path.ChangeExtension(film, ".ar.srt");
        var s = TestEnv.FastSettings(Path.Combine(dir, "lib"));
        var journals = Path.Combine(dir, "swaps");
        var made = Path.Combine(dir, "made-ara.srt");
        File.Copy(bazarr, made);
        Transcoder.TestSubtitles.Value = (job, plan) => Result(job, plan, complete: true, MadeArabic(made));
        var job = SweepJob(film, s, await MediaInfo.ProbeAsync(film, default));
        var t = new Transcoder(s, EncoderKind.X265, _out.WriteLine, (text, _) =>
        {
            if (text.StartsWith("Checking the new file")) File.WriteAllText(made, SidecarTests.Arabic.Replace("صديقي", "عدوي"));
        }) { JournalFolder = journals };
        await Assert.ThrowsAsync<InvalidOperationException>(() => t.ProcessAsync(job, default));

        Transcoder.TestSubtitles.Value = (_, _) => throw new InvalidOperationException("the AI went away");
        job.State = JobState.Working;
        await t.ProcessAsync(job, default); // its tracks as they are: nothing to change
        Assert.Equal(JobState.Done, job.State);
        Assert.False(job.SubtitlesComplete);
        Assert.Equal("the AI went away", job.SubtitlesNote);
        SidecarJournal.Finish(job, _out.WriteLine);
        Assert.True(File.Exists(bazarr));
        Assert.Empty(JournalFiles(journals));
    }

    [Fact]
    public async Task MadeTracks_PassTheTextCheck_StyledOrNot_AndFailItWithOneWordOther()
    {
        // A styled track's lines come back through ffmpeg as they went in (a sign over the dialogue, a comment, commas, a line
        // break, Arabic): read any other way, every anime's check would fail.
        const string styled = "[Script Info]\nScriptType: v4.00+\nPlayResX: 320\nPlayResY: 240\n\n[V4+ Styles]\n" +
            "Format: Name, Fontname, Fontsize, PrimaryColour, SecondaryColour, OutlineColour, BackColour, Bold, Italic, Underline, StrikeOut, ScaleX, ScaleY, Spacing, Angle, BorderStyle, Outline, Shadow, Alignment, MarginL, MarginR, MarginV, Encoding\n" +
            "Style: Default,Arial,20,&H00FFFFFF,&H000000FF,&H00000000,&H00000000,0,0,0,0,100,100,0,0,1,2,0,2,10,10,10,1\n" +
            "Style: Sign,Arial,16,&H0000FFFF,&H000000FF,&H00000000,&H00000000,1,0,0,0,100,100,0,0,1,1,0,8,10,10,10,1\n\n" +
            "[Events]\nFormat: Layer, Start, End, Style, Name, MarginL, MarginR, MarginV, Effect, Text\n" +
            "Dialogue: 0,0:00:01.00,0:00:04.00,Sign,,0,0,0,,{\\pos(160,30)}مطعم\n" +
            "Dialogue: 0,0:00:01.00,0:00:02.00,Default,Haru,0,0,0,,مرحبا, يا صديقي\n" +
            "Comment: 0,0:00:02.00,0:00:03.00,Default,,0,0,0,,a note for the typesetter\n" +
            "Dialogue: 1,0:00:02.50,0:00:03.50,Default,,0,0,0,,{\\i1}كيف حالك؟{\\i0}\\Nسطر ثان\n" +
            "Dialogue: 0,0:00:04.20,0:00:05.00,Default,,0,0,0,,One, two, three\n";
        var dir = TestEnv.NewDir("sidecar-text-styled");
        var src = Hevc(dir).Audio("aac", 2, "jpn").Ass("eng", events: 4).Build("lib/Source.mkv");
        var s = TestEnv.FastSettings(Path.Combine(dir, "lib"));
        var job = new Job { Path = src, Root = s.Folders[0], Media = await MediaInfo.ProbeAsync(src, default), OriginalLanguage = "jpn", KeepVideo = true };
        job.Plan = TrackPlanner.Plan(job.Media, "jpn", s.Rules);
        var ass = Path.Combine(dir, "made.ass");
        File.WriteAllText(ass, styled);
        var srt = Path.Combine(dir, "made.srt");
        File.WriteAllText(srt, SidecarTests.Arabic);
        job.Subs = new List<SubOut> { SubOut.From(Assert.Single(job.Plan.Subtitles)), MadeArabic(ass), MadeArabic(srt) with { Title = "Arabic (AI)" } };
        var output = Path.Combine(dir, "out.mkv");
        MediaBuilder.Run(new[] { "-y" }.Concat(new Transcoder(s, EncoderKind.X265, _ => { }, (_, _) => { }).EncodeArgs(job, 24, false, output, false).Skip(5)));
        var v = new Verifier(s, EncoderKind.X265, _out.WriteLine, (_, _) => { });
        await v.VerifyAsync(job, output, null, 320, 240, default, remuxOnly: true);

        File.WriteAllText(ass, styled.Replace("يا صديقي", "يا عدوي"));
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => v.VerifyAsync(job, output, null, 320, 240, default, remuxOnly: true));
        Assert.Contains("Subtitle track 2's text", ex.Message);
    }

    [Fact]
    public async Task AConversionToAnOutputFolder_NeverDeletesTheSubtitleFiles()
    {
        // The original stays as it is there, and so do the files next to it.
        var dir = TestEnv.NewDir("sidecar-output-folder");
        var src = new MediaBuilder(dir).Seconds(6).SmallVideo().Audio("aac", 2, "eng").Srt("eng").Build("lib/Movie (2020)/Movie (2020).mkv");
        var bazarr = Path.ChangeExtension(src, ".ar.srt");
        File.WriteAllText(bazarr, SidecarTests.Arabic);
        var made = Path.Combine(dir, "made-ara.srt");
        File.Copy(bazarr, made);
        var s = TestEnv.FastSettings(Path.Combine(dir, "lib"));
        s.Handling = OriginalHandling.WriteToOutputFolder;
        s.OutputFolder = Path.Combine(dir, "out");
        var journals = Path.Combine(dir, "swaps");
        Transcoder.TestSubtitles.Value = (job, plan) => Result(job, plan, complete: true, MadeArabic(made));
        var job = new Job { Path = src, Root = s.Folders[0], Media = await MediaInfo.ProbeAsync(src, default), OriginalLanguage = "eng" };
        await T(s, journals, new()).ProcessAsync(job, default);

        Assert.Equal(JobState.Done, job.State);
        Assert.True(job.SubtitlesComplete);
        Assert.Null(job.Sidecars); // not even recorded as used, so nothing deletes them later
        SidecarJournal.Finish(job, _out.WriteLine);
        Assert.True(File.Exists(bazarr));
        Assert.Empty(JournalFiles(journals));
    }

    [Fact]
    public async Task AnMp4sSubtitleFiles_AreNeverDeleted()
    {
        // The subtitles made here don't go into an MP4 (kept as MP4 by his choice): the files next to it stay. Its text tracks
        // can't be remuxed into it as SRT either, so a planned title it lacks doesn't send it to a remux that would fail.
        var dir = TestEnv.NewDir("sidecar-mp4");
        var film = Converted(dir, ext: ".mp4");
        var bazarr = Path.ChangeExtension(film, ".ar.srt");
        var s = TestEnv.FastSettings(Path.Combine(dir, "lib"));
        s.KeepMp4 = true;
        var journals = Path.Combine(dir, "swaps");
        var stamp = FileStamp.Of(film);
        Transcoder.TestSubtitles.Value = (job, plan) => Result(job, plan, complete: true);
        var job = SweepJob(film, s, await MediaInfo.ProbeAsync(film, default));
        Assert.NotEqual("English", Assert.Single(job.Media!.Subtitles).Title);
        await T(s, journals, new()).ProcessAsync(job, default);

        Assert.Equal(JobState.Done, job.State);
        Assert.Equal(stamp, FileStamp.Of(film));
        SidecarJournal.Finish(job, _out.WriteLine);
        Assert.True(File.Exists(bazarr));
        Assert.Empty(JournalFiles(journals));
    }

    [Fact]
    public async Task AConversion_DeletesItsSubtitleFiles_OnceTheEngineHasRecordedIt()
    {
        // An MP4 that becomes MKV, with Bazarr's Arabic next to it: put in, recorded, then deleted.
        var dir = TestEnv.NewDir("sidecar-engine");
        var lib = Path.Combine(dir, "lib");
        // Over a minute long: shorter files are skipped as clips.
        var src = new MediaBuilder(dir).Seconds(61).SmallVideo().Audio("aac", 2, "eng").Srt("eng").Build("lib/Movie (2020)/Movie (2020).mp4");
        var bazarr = Path.ChangeExtension(src, ".ar.srt");
        File.WriteAllText(bazarr, SidecarTests.Arabic);
        var made = Path.Combine(dir, "made-ara.srt");
        File.Copy(bazarr, made);
        Transcoder.TestSubtitles.Value = (job, plan) => Result(job, plan, complete: true, MadeArabic(made));
        var history = History.Load(Path.Combine(dir, "history.json"));
        var hash = OpenSubtitles.Hash(src);
        using var engine = new Engine(TestEnv.FastSettings(lib), history) { LogPath = Path.Combine(dir, "log.txt") };
        engine.Logged += l => _out.WriteLine(l);
        await engine.ScanAsync();
        await engine.RunAsync().WaitAsync(TimeSpan.FromMinutes(3));

        Assert.Equal(JobState.Done, engine.Jobs.Single().State);
        var mkv = Path.ChangeExtension(src, ".mkv");
        Assert.Equal(new[] { "eng", "ara" }, (await MediaInfo.ProbeAsync(mkv, default)).Subtitles.Select(x => x.Language));
        Assert.Equal(Outcome.Done, history.Get(mkv, new FileInfo(mkv))?.Outcome);
        // The original's hash, for the sweep's exact-match lookups later: the new file's never matches.
        Assert.Equal(hash, history.Get(mkv, new FileInfo(mkv))?.OsHash);
        Assert.False(File.Exists(bazarr));
        Assert.Empty(JournalFiles(engine.JournalFolder));
    }
}
