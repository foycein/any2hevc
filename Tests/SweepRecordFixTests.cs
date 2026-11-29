using Any2Hevc.Ai;
using Any2Hevc.Subs;
using Xunit;

namespace Any2Hevc.Tests;

/// <summary>
/// What the history keeps of a file's subtitles and conversion, and what the sweep and the owed queue take from it: the
/// subtitle files a run may record as seen (only those let a later press delete one again), converted files the history
/// lost, an interrupted job's record, and output-folder mode. The engine's own code on one thread, its work faked.
/// </summary>
[Collection("ffmpeg")] // Staging's gates and the settings file are the whole process's
public class SweepRecordFixTests
{
    public SweepRecordFixTests() => TestEnv.Init();

    const string Arabic = "1\n00:00:01,000 --> 00:00:02,000\nمرحبا يا صديقي\n\n2\n00:00:03,000 --> 00:00:04,500\nكيف حالك اليوم؟\n";

    sealed class FakeAi : IAdvisor
    {
        public bool Ready => true;
        public Task<ContentTune?> TuneAsync(IReadOnlyList<byte[]> frames, MediaInfo m, CancellationToken ct) => Task.FromResult<ContentTune?>(null);
        public Task<VisualVerdict?> VisualCheckAsync(IReadOnlyList<byte[]> pairs, CancellationToken ct) => Task.FromResult<VisualVerdict?>(null);
        public Task<FailureFix?> AdviseAsync(string error, MediaInfo m, string file, string logTail, CancellationToken ct) => Task.FromResult<FailureFix?>(null);
        public Task<(string Language, double Confidence)?> GuessOriginalLanguageAsync(string file, IEnumerable<string> audioTracks, CancellationToken ct) =>
            Task.FromResult<(string, double)?>(null);
    }

    /// <summary>The window's thread: the engine's own code runs only there, as in the app.</summary>
    sealed class OneThread : SynchronizationContext
    {
        readonly System.Collections.Concurrent.BlockingCollection<(SendOrPostCallback Call, object? State)> _queue = new();
        Exception? _error;

        OneThread() => new Thread(() =>
        {
            SetSynchronizationContext(this);
            foreach (var (call, state) in _queue.GetConsumingEnumerable())
                try { call(state); } catch (Exception ex) { _error ??= ex; }
        }) { IsBackground = true }.Start();

        public override void Post(SendOrPostCallback d, object? state)
        {
            try { _queue.Add((d, state)); } catch (InvalidOperationException) { } // ended: a late log line
        }

        public override void Send(SendOrPostCallback d, object? state) => throw new NotSupportedException();
        public override SynchronizationContext CreateCopy() => this;

        public static async Task Run(Func<Task> body)
        {
            var thread = new OneThread();
            var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            thread.Post(async _ =>
            {
                try { await body(); done.SetResult(); }
                catch (Exception ex) { done.SetException(ex); }
            }, null);
            try { await done.Task.WaitAsync(TimeSpan.FromMinutes(2)); }
            finally { thread._queue.CompleteAdding(); }
            if (thread._error is { } e) throw new InvalidOperationException("thrown on the window's thread", e);
        }
    }

    static MediaInfo Ours(long size) => new()
    {
        ProbeVersion = MediaInfo.CurrentProbeVersion, Size = size, Duration = 3600, VideoDuration = 3600, VideoCodec = "hevc",
        Width = 1920, Height = 1080, EncodedByUs = true, RulesVersion = Transcoder.RulesVersion,
    };

    static MediaInfo Download(long size) => new()
    {
        ProbeVersion = MediaInfo.CurrentProbeVersion, Size = size, Duration = 3600, VideoDuration = 3600, VideoCodec = "h264",
        Width = 1920, Height = 1080, Audio = new() { new AudioTrack { Index = 1, Codec = "aac", Channels = 2, Language = "eng" } },
    };

    /// <summary>A file in a folder of its own: its bytes don't matter (its record says what it is), its work is faked.</summary>
    static string Fake(string lib, string file, int kb)
    {
        var path = Path.Combine(lib, Path.GetFileNameWithoutExtension(file), file);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, Enumerable.Repeat((byte)7, kb << 10).ToArray());
        return path;
    }

    static string Converted(History h, string lib, string name, int kb, int checkedAt = 0)
    {
        var path = Fake(lib, name + ".mkv", kb);
        long size = new FileInfo(path).Length;
        h.Put(path, new FileRecord
        {
            Media = Ours(size), Outcome = Outcome.Done, Note = "Converted", OriginalSize = 2 * size, NewSize = size,
            FinishedUtc = DateTime.UtcNow, Seconds = 100, SubtitlesInPlace = true, SubtitlesChecked = checkedAt,
        });
        return path;
    }

    /// <summary>A real video of ours (HEVC with our tag, today's rules), made off the window's thread: the builder blocks on
    /// ffmpeg, whose end would be posted to that thread.</summary>
    static Task<string> OurClip(string dir, string name) => Task.Run(() =>
        new MediaBuilder(dir).Seconds(2).Video("testsrc2=s=192x108:r=25", "libx265", "-preset", "ultrafast", "-x265-params", "log-level=error")
            .Audio("aac", 2, "eng").Meta(MediaInfo.OurTag, $"CQ 24, rules {Transcoder.RulesVersion}").Build($"clips/{name}-{Guid.NewGuid():N}.mkv"));

    /// <summary>A copy of <paramref name="clip"/> in a library folder of its own.</summary>
    static string Place(string clip, string lib, string name)
    {
        var to = Path.Combine(lib, name, name + ".mkv");
        Directory.CreateDirectory(Path.GetDirectoryName(to)!);
        File.Copy(clip, to);
        return to;
    }

    static string Name(Job job) => Path.GetFileNameWithoutExtension(job.Path);

    /// <summary>A job's work as the transcoder ends it (nothing encoded): its subtitles complete as <paramref name="complete"/>
    /// says (by default: with its AI), <paramref name="ran"/> told first.</summary>
    static Func<Transcoder, Job, CancellationToken, Task> Work(Func<Job, bool>? complete = null, Action<Job>? ran = null) => (_, job, _) =>
    {
        ran?.Invoke(job);
        if (!job.SubtitlesOnly) job.NewMedia = Ours(job.Media!.Size);
        job.SubtitlesComplete = complete?.Invoke(job) ?? job.MayUseAi;
        if (!job.SubtitlesComplete) job.SubtitlesNote = "its Arabic isn't sure yet";
        (job.NewPath, job.State, job.Outcome, job.Status) = (job.Path, JobState.Done, Outcome.Done, "Done");
        return Task.CompletedTask;
    };

    static Engine NewEngine(string dir, AppSettings s, History h, Func<Transcoder, Job, CancellationToken, Task> work,
        Func<string, IReadOnlyList<Sidecar>>? sidecars = null) => new(s, h)
    {
        LogPath = Path.Combine(dir, "log.txt"), // outside the library, where the scan deletes .txt files as junk
        ResolveEncoder = _ => Task.FromResult<EncoderKind?>(EncoderKind.X265),
        JobWork = work,
        SweepRoom = () => true,
        SweepWait = TimeSpan.FromMilliseconds(50),
        FindSidecars = sidecars ?? (_ => Array.Empty<Sidecar>()),
        Advisor = new FakeAi(),
    };

    static (string Dir, string Lib, History H, AppSettings S) NewLibrary(string name)
    {
        var dir = TestEnv.NewDir(name);
        var lib = Path.Combine(dir, "lib");
        Directory.CreateDirectory(lib);
        return (dir, lib, History.Load(Path.Combine(dir, "h.json")), TestEnv.FastSettings(lib));
    }

    static string LogOf(Engine e) => File.Exists(e.LogPath) ? File.ReadAllText(e.LogPath) : "";

    [Theory]
    [InlineData(false)] // a new file's subtitles, owed since its AI couldn't answer at its conversion
    [InlineData(true)]  // its subtitles put back in place (no AI)
    public Task AnUnsureRun_OfACheckedFile_DoesntArmTheDeletionOfASubtitleFileItSaw(bool late) => OneThread.Run(async () =>
    {
        // Such a run keeps the file's earlier check. Recorded with that check, the subtitle file it saw but couldn't vouch for
        // counted as "seen before": the next press deleted it for good, and never looked at the file again.
        var (dir, lib, h, s) = NewLibrary("records-unsure");
        var film = Converted(h, lib, "Film", 100, FileRecord.CheckVersion);
        h.Peek(film)!.New = !late;
        var srt = Path.ChangeExtension(film, ".en.srt");
        File.WriteAllText(srt, "1\n00:00:01,000 --> 00:00:02,000\nBazarr's line\n");
        var work = Work(complete: _ => false);
        using var engine = NewEngine(dir, s, h, (t, job, ct) =>
        {
            job.Sidecars = Library.Sidecars(job.Path).ToList(); // judged, not sure of
            return work(t, job, ct);
        }, sidecars: Library.Sidecars);
        await engine.ScanAsync(); // an owed file is queued at its end
        var row = engine.Jobs.Single();
        if (late) (row.SubtitlesOnly, row.SubtitlesLate, row.State) = (true, true, JobState.Pending); // as the scan queues one whose blocks sit late
        Assert.True(row is { State: JobState.Pending, SubtitlesOnly: true, Sweep: false });
        await engine.RunAsync();

        Assert.Equal(1, engine.QueueSweep()); // its subtitle file is new to the sweep: judged at the next press
        Assert.True(File.Exists(srt), "deleted with no complete run having used it");
        Assert.True(h.Peek(film) is { Outcome: Outcome.Done, SubtitlesChecked: FileRecord.CheckVersion, Sidecars: null });
    });

    /// <summary>
    /// The app stopped right after a job's new file took the video's place, before its record: its subtitles were complete,
    /// Bazarr's Arabic next to it folded in (the journal written before the move lists it). The new file is a real one of ours;
    /// the record at the video is <paramref name="record"/>'s, at the old file's stamp.
    /// </summary>
    static async Task<(string Video, string Srt, FileStamp Before, FileStamp After)> CutOffAfterTheMove(string dir, string lib, History h,
        Engine engine, Func<long, FileRecord> record)
    {
        var video = Fake(lib, "Film.mkv", 300);
        var srt = Path.ChangeExtension(video, ".ar.srt");
        File.WriteAllText(srt, Arabic);
        var before = FileStamp.Of(video);
        h.Put(video, record(before.Length));
        var clip = await OurClip(dir, "Film");
        var after = FileStamp.Of(clip);
        var job = new Job { Path = video, Root = lib, SubtitlesComplete = true, Sidecars = Library.Sidecars(video).ToList() };
        Assert.Single(job.Sidecars);
        SidecarJournal.Write(job, engine.JournalFolder, video, before, after);
        File.Move(clip, video, overwrite: true);
        Assert.Equal(after, FileStamp.Of(video));
        return (video, srt, before, after);
    }

    [Fact]
    public Task AnOwedJobCutOffAfterItsMove_IsRecordedChecked_AndNoLongerOwed() => OneThread.Run(async () =>
    {
        // A new file converted while its AI couldn't answer, then its subtitles made complete. The start recorded it checked
        // but still owed, so the complete file went back to the AI at once, with a copy from the NAS, for nothing.
        var (dir, lib, h, s) = NewLibrary("records-owed-cut");
        using var engine = NewEngine(dir, s, h, Work(), sidecars: Library.Sidecars);
        var (video, srt, _, after) = await CutOffAfterTheMove(dir, lib, h, engine, size => new FileRecord
        {
            Media = Ours(size), Outcome = Outcome.Done, Note = "Converted", OriginalSize = 2 * size, NewSize = size, SubtitlesInPlace = true, New = true,
        });
        await engine.ScanAsync(); // finishes the interrupted job first, then reads the library

        Assert.False(File.Exists(srt)); // in the new file
        Assert.DoesNotContain(engine.Jobs, j => j.State == JobState.Pending); // not queued again as owed
        Assert.True(h.Peek(video) is { Outcome: Outcome.Done, SubtitlesChecked: FileRecord.CheckVersion, New: false });
        Assert.Equal(after.Length, h.Peek(video)!.NewSize);
        Assert.Equal(0, engine.QueueOwed());
        Assert.Equal(0, engine.QueueSweep());
    });

    [Fact]
    public Task AConversionInPlaceCutOffAfterItsMove_IsRecordedAsTheNewFile_Checked() => OneThread.Run(async () =>
    {
        // Replaced in place with no safety copy, which writes no swap journal: only the subtitle files' journal knows the new
        // file went in. The original's record was left as it was, so the start read the new file as a stranger: its
        // savings lost, and its subtitles, checked a moment before, swept again (a copy from the NAS and the AI, for nothing).
        var (dir, lib, h, s) = NewLibrary("records-in-place-cut");
        using var engine = NewEngine(dir, s, h, Work(), sidecars: Library.Sidecars);
        var (video, srt, before, after) = await CutOffAfterTheMove(dir, lib, h, engine, size => new FileRecord { Media = Download(size), New = true });
        await engine.ScanAsync();

        Assert.False(File.Exists(srt));
        Assert.True(engine.Jobs.Single() is { State: JobState.Done, Outcome: Outcome.Done });
        Assert.Equal(0, engine.QueueSweep()); // checked: not swept again
        var rec = h.Peek(video)!;
        Assert.True(rec is { Outcome: Outcome.Done, SubtitlesChecked: FileRecord.CheckVersion, New: false, Media.EncodedByUs: true });
        Assert.Equal<(long?, long?)>((before.Length, after.Length), (rec.OriginalSize, rec.NewSize)); // its savings kept
        Assert.Equal(0, engine.QueueOwed());
    });

    [Fact]
    public Task TheSweep_TakesOurFilesTheHistoryDoesntHaveAsConverted() => OneThread.Run(async () =>
    {
        // Ours at today's rules, read with no record of their conversion: Radarr renamed one (no record at its new name), the
        // app stopped between another's move and its record (only its original's record, at the original's stamp), and
        // watch mode found a third. They were "Already re-encoded" and no press ever took them: no Arabic, Bazarr's files
        // next to them never folded in.
        var (dir, lib, h, s) = NewLibrary("records-lost");
        var clip = await OurClip(dir, "Ours");
        var renamed = Place(clip, lib, "Renamed");
        var lost = Place(clip, lib, "Lost");
        h.Put(lost, new FileRecord { Media = Download(1) }, new FileStamp(1, DateTime.UtcNow.AddDays(-1))); // a backlog file (a new one: below)
        Converted(h, lib, "Recorded", 100);
        var taken = new List<string>();
        using var engine = NewEngine(dir, s, h, Work(ran: j => { lock (taken) taken.Add(Name(j)); }));
        await engine.ScanAsync();

        foreach (var f in new[] { renamed, lost })
        {
            Assert.True(engine.Jobs.Single(j => j.Path == f) is { State: JobState.Done, Outcome: Outcome.Done, Status: "Already re-encoded" }, f);
            Assert.True(h.Peek(f) is { Outcome: Outcome.Done, New: false, SubtitlesChecked: 0 } r && r.NewSize == r.Size, f);
        }
        Assert.Equal(1, h.Peek(lost)!.OriginalSize); // its original's size, from that original's record
        Assert.Equal(3, engine.QueueSweep());
        Assert.All(engine.Jobs, j => Assert.True(j is { State: JobState.Pending, Sweep: true, SubtitlesOnly: true }, Name(j)));
        await engine.RunAsync();
        Assert.Equal(new[] { "Lost", "Recorded", "Renamed" }, taken.Order());
        Assert.All(new[] { renamed, lost }, f => Assert.True(h.Peek(f) is { Outcome: Outcome.Done, SubtitlesChecked: FileRecord.CheckVersion }, f));

        var arrived = Place(clip, lib, "Arrived"); // watch mode's
        await engine.AddArrivalAsync(arrived);
        Assert.True(engine.Jobs.Single(j => j.Path == arrived) is { State: JobState.Done, Status: "Already re-encoded" });
        Assert.Equal(1, engine.QueueSweep());
        Assert.True(engine.Jobs.Single(j => j.Path == arrived) is { State: JobState.Pending, Sweep: true });
    });

    /// <summary>A source output-folder mode converted, with the record that mode writes: the untouched source's own size and
    /// time, with its copy's probe and numbers (<paramref name="isNew"/>: its AI couldn't answer at its conversion).</summary>
    static string UntouchedSource(History h, string lib, string name, bool isNew = false)
    {
        var src = Fake(lib, name + ".mkv", 300);
        h.Put(src, new FileRecord
        {
            Media = Ours(100 << 10), Outcome = Outcome.Done, Note = "Saved 67%", OriginalSize = 300 << 10, NewSize = 100 << 10,
            OriginalPath = src, SubtitlesInPlace = true, New = isNew,
        });
        return src;
    }

    [Fact]
    public Task InAnOutputFolder_TheUntouchedOriginals_AreNeitherSweptNorOwed() => OneThread.Run(async () =>
    {
        // Their records carry the copies' probes (ours) at the originals' own stamps: picked as converted files, each job only
        // read its file again, wrote the whole history and said it changed since the scan, at every press and every start.
        var (dir, lib, h, s) = NewLibrary("records-output");
        s.Handling = OriginalHandling.WriteToOutputFolder;
        s.OutputFolder = Path.Combine(dir, "out");
        foreach (var name in new[] { "Owed", "Done" }) UntouchedSource(h, lib, name, isNew: name == "Owed");
        // Files of ours in the library itself are from another mode: this one leaves the library as it is, so their subtitles
        // aren't made in place, whether converted in this history or not (then not even recorded as converted).
        Converted(h, lib, "Before", 100);
        var left = Place(await OurClip(dir, "Left"), lib, "Left");
        int ran = 0;
        using var engine = NewEngine(dir, s, h, Work(ran: _ => Interlocked.Increment(ref ran)));
        await engine.ScanAsync();
        Assert.DoesNotContain(engine.Jobs, j => j.State == JobState.Pending);
        Assert.Equal(0, engine.QueueOwed());
        Assert.Equal(0, engine.QueueSweep());
        Assert.True(engine.Jobs.Single(j => j.Path == left) is { State: JobState.Skipped, Status: "Already re-encoded" });
        Assert.Null(h.Peek(left)!.Outcome);

        await engine.StartSubtitleSweepAsync();
        Assert.Equal(0, ran);
        Assert.DoesNotContain("changed since the scan", LogOf(engine));
        Assert.All(engine.Jobs.Where(j => j.Path != left), j => Assert.Equal(JobState.Done, j.State));
    });

    [Theory]
    [InlineData(OriginalHandling.Delete)]
    [InlineData(OriginalHandling.MoveToBackup)]
    public Task AfterLeavingOutputFolderMode_ItsRecordsOfTheUntouchedSources_AreNeitherSweptNorOwed(OriginalHandling mode) => OneThread.Run(async () =>
    {
        // That mode's records stay when he leaves it. Picked as converted files again, each job only read its file again, wrote
        // the whole history and said it changed since the scan, at every press and every start, with no end.
        var (dir, lib, h, s) = NewLibrary("records-left-output");
        (s.Handling, s.BackupFolder) = (mode, Path.Combine(dir, "backup"));
        foreach (var name in new[] { "Owed", "Done" }) UntouchedSource(h, lib, name, isNew: name == "Owed");
        int ran = 0;
        using var engine = NewEngine(dir, s, h, Work(ran: _ => Interlocked.Increment(ref ran)));
        await engine.ScanAsync();
        Assert.DoesNotContain(engine.Jobs, j => j.State == JobState.Pending);
        Assert.Equal(0, engine.QueueOwed());
        Assert.Equal(0, engine.QueueSweep());

        await engine.StartSubtitleSweepAsync();
        Assert.Equal(0, ran);
        Assert.DoesNotContain("changed since the scan", LogOf(engine));
    });

    /// <summary>An MKV in the library whose subtitle blocks are written long after their time (its font held them back in a
    /// remux, as in a sloppy release), made off the window's thread: the builder blocks on ffmpeg.</summary>
    static Task<string> LateSubtitles(string dir, string lib) => Task.Run(() =>
    {
        var clip = new MediaBuilder(dir).Seconds(61).SmallVideo().Audio("aac", 2, "eng").Ass("eng", events: 6).Font().Build($"clips/late-{Guid.NewGuid():N}.mkv");
        var late = Path.Combine(lib, "Film", "Film.mkv");
        Directory.CreateDirectory(Path.GetDirectoryName(late)!);
        MediaBuilder.Run(new[] { "-y", "-i", clip, "-i", clip, "-map", "0:v", "-map", "0:a", "-map", "1:s", "-map", "0:t", "-map_metadata", "0", "-c", "copy", late });
        Assert.True(MkvLayout.SubtitlesBehind(late) > MkvLayout.MaxBehind);
        return late;
    });

    [Fact]
    public Task InAnOutputFolder_AnOldRecordsUntouchedSource_IsntQueuedToPutItsSubtitlesInPlace() => OneThread.Run(async () =>
    {
        // A record from before the place was checked: the scan read the untouched source's own layout as its copy's, queued a
        // repair of its "late" subtitles, and the job only read the file again and ended, at every start and every scan.
        var (dir, lib, h, s) = NewLibrary("records-output-place");
        (s.Handling, s.OutputFolder) = (OriginalHandling.WriteToOutputFolder, Path.Combine(dir, "out"));
        var source = await LateSubtitles(dir, lib);
        h.Put(source, new FileRecord
        {
            Media = Ours(100 << 10), Outcome = Outcome.Done, Note = "Saved 67%", OriginalSize = new FileInfo(source).Length, NewSize = 100 << 10,
            OriginalPath = source, // SubtitlesInPlace: not looked at yet
        });
        using var engine = NewEngine(dir, s, h, Work());
        await engine.ScanAsync();
        Assert.True(engine.Jobs.Single() is { State: JobState.Done, SubtitlesOnly: false, SubtitlesLate: false });
        Assert.DoesNotContain("after their time", LogOf(engine));
    });

    [Fact]
    public Task AConversionCutOffAfterItsMove_WithNoJournal_KeepsItsOriginalsNumbers_AndItsSubtitlesOwed() => OneThread.Run(async () =>
    {
        // Replaced in place with no safety copy, and no subtitle file next to it went in: no journal at all. Read at the start
        // with no record of its own, a new file whose AI couldn't answer was owed nothing (its subtitles waited for a press,
        // or forever), and its savings were lost.
        var (dir, lib, h, s) = NewLibrary("records-cut-no-journal");
        var video = Fake(lib, "Film.mkv", 300);
        var before = FileStamp.Of(video);
        h.Put(video, new FileRecord { Media = Download(before.Length), New = true });
        File.Move(await OurClip(dir, "Film"), video, overwrite: true);
        var after = FileStamp.Of(video);
        using var engine = NewEngine(dir, s, h, Work());
        await engine.ScanAsync();

        var rec = h.Peek(video)!;
        Assert.True(rec is { Outcome: Outcome.Done, New: true, SubtitlesChecked: 0, Media.EncodedByUs: true });
        Assert.Equal<(long?, long?)>((before.Length, after.Length), (rec.OriginalSize, rec.NewSize)); // its savings kept
        Assert.True(engine.Jobs.Single() is { State: JobState.Pending, SubtitlesOnly: true, Sweep: false }); // owed: queued at once
        await engine.RunAsync();
        Assert.True(h.Peek(video) is { Outcome: Outcome.Done, New: false, SubtitlesChecked: FileRecord.CheckVersion });
    });

    [Fact]
    public Task QueueAgain_OfOneOfOursThatCantBeRedone_RecordsItConvertedAtItsOwnSize() => OneThread.Run(async () =>
    {
        // From older rules, failed, queued again with "Redo old encodes" off: recorded as converted. That was decided on a blank
        // record, so the row said 0 B (100% saved) and finished in year 1, and the history kept no conversion for it.
        var (dir, lib, h, s) = NewLibrary("records-retry");
        var old = Fake(lib, "Old.mkv", 300);
        long size = new FileInfo(old).Length;
        var media = Ours(size);
        media.RulesVersion--;
        h.Put(old, new FileRecord { Media = media, Outcome = Outcome.Failed, Note = "Its check failed" });
        using var engine = NewEngine(dir, s, h, Work());
        await engine.ScanAsync();
        var row = engine.Jobs.Single();
        Assert.Equal(JobState.Failed, row.State);

        s.RedoOldEncodes = false;
        engine.Retry(new[] { row });
        Assert.True(row is { State: JobState.Done, Status: "Already re-encoded (older rules)" });
        Assert.Equal(size, row.NewSize);
        Assert.Equal(new FileInfo(old).LastWriteTime, row.Finished);
        Assert.True(h.Peek(old) is { Outcome: Outcome.Done } r && r.NewSize == size && r.Size == size);
    });

    [Fact]
    public Task AFileFoundOursAtItsTurn_IsntCountedAsConvertedByTheRun() => OneThread.Run(async () =>
    {
        // Converted by another PC on the same library after the scan: read again at its turn and recorded as converted, it was
        // counted as this run's own (the tray's "converted", and without Sonarr/Radarr a rescan of every Plex library).
        var (dir, lib, h, s) = NewLibrary("records-ours-at-turn");
        var film = Fake(lib, "Film.mkv", 300);
        h.Put(film, new FileRecord { Media = Download(new FileInfo(film).Length) });
        int ran = 0;
        using var engine = NewEngine(dir, s, h, Work(ran: _ => Interlocked.Increment(ref ran)));
        int? encoded = null;
        engine.QueueEnded += (e, _, _) => encoded = e;
        await engine.ScanAsync();
        Assert.Equal(JobState.Pending, engine.Jobs.Single().State);

        File.Move(await OurClip(dir, "Film"), film, overwrite: true);
        await engine.RunAsync();
        Assert.Equal(0, ran);
        Assert.True(engine.Jobs.Single() is { State: JobState.Done, Status: "Already re-encoded" });
        Assert.Equal(0, encoded);
    });
}
