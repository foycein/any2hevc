using System.Collections.Concurrent;
using Any2Hevc.Ai;
using Xunit;

namespace Any2Hevc.Tests;

/// <summary>
/// Which files are new (FileRecord.New) and when they run: found new at the start, the library reached by another path, a
/// folder added while converting or empty at its first read, files a first read couldn't read, an original put back by a
/// revert, and new files whose subtitles the AI still owes while the Subtitles button's sweep is on. Each job's work is faked,
/// the engine's own code on one thread as on the app's window.
/// </summary>
[Collection("ffmpeg")] // Staging's gates and the settings file are the whole process's
public class NewFileFixTests
{
    public NewFileFixTests() => TestEnv.Init();

    /// <summary>An AI that answers at once, or can't for now (a failed wake).</summary>
    sealed class FakeAi : IAdvisor
    {
        public volatile bool Awake = true;
        public bool Ready => Awake;
        public Task<ContentTune?> TuneAsync(IReadOnlyList<byte[]> frames, MediaInfo m, CancellationToken ct) => Task.FromResult<ContentTune?>(null);
        public Task<VisualVerdict?> VisualCheckAsync(IReadOnlyList<byte[]> pairs, CancellationToken ct) => Task.FromResult<VisualVerdict?>(null);
        public Task<FailureFix?> AdviseAsync(string error, MediaInfo m, string file, string logTail, CancellationToken ct) => Task.FromResult<FailureFix?>(null);
        public Task<(string Language, double Confidence)?> GuessOriginalLanguageAsync(string file, IEnumerable<string> audioTracks, CancellationToken ct) =>
            Task.FromResult<(string, double)?>(null);
    }

    /// <summary>The window's thread: the engine's own code runs only there, as in the app.</summary>
    sealed class OneThread : SynchronizationContext
    {
        readonly BlockingCollection<(SendOrPostCallback Call, object? State)> _queue = new();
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

    static string Fake(string lib, string name, int kb)
    {
        var path = Path.Combine(lib, name, name + ".mkv");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, Enumerable.Repeat((byte)7, kb << 10).ToArray());
        return path;
    }

    /// <summary>A download still to convert, recorded by an earlier read.</summary>
    static string ToConvert(History h, string lib, string name, int kb)
    {
        var path = Fake(lib, name, kb);
        h.Put(path, new FileRecord
        {
            Media = new() { ProbeVersion = MediaInfo.CurrentProbeVersion, Size = new FileInfo(path).Length, Duration = 3600, VideoDuration = 3600, VideoCodec = "h264", Width = 1920, Height = 1080 },
        });
        return path;
    }

    /// <summary>A file converted before, its subtitles not checked yet.</summary>
    static string Converted(History h, string lib, string name, int kb)
    {
        var path = Fake(lib, name, kb);
        long size = new FileInfo(path).Length;
        h.Put(path, new FileRecord { Media = Ours(size), Outcome = Outcome.Done, Note = "Converted", OriginalSize = 2 * size, NewSize = size, SubtitlesInPlace = true });
        return path;
    }

    /// <summary>A real video the probe reads (a minute or more: one to convert). Made off the window's thread.</summary>
    static Task<string> Clip(string dir, string lib, string name, double seconds = 8) => Task.Run(() =>
    {
        var clip = new MediaBuilder(dir).Seconds(seconds).SmallVideo().Audio("aac", 2, "eng").Build($"clips/{Guid.NewGuid():N}.mkv");
        var to = Path.Combine(lib, name, name + ".mkv");
        Directory.CreateDirectory(Path.GetDirectoryName(to)!);
        File.Move(clip, to, overwrite: true);
        return to;
    });

    /// <summary>What a job's work was given at its start.</summary>
    sealed record Seen(string Name, bool Sweep, bool SubtitlesOnly, bool MayUseAi, bool Urgent, bool SpareOnly);

    static string Name(Job job) => Path.GetFileNameWithoutExtension(job.Path);

    /// <summary>A job's work, ended as the transcoder ends it: converted, or its subtitles done (complete with its AI).
    /// <paramref name="hold"/> runs first.</summary>
    static Func<Transcoder, Job, CancellationToken, Task> Work(ConcurrentQueue<Seen>? seen = null,
        Func<Job, CancellationToken, Task>? hold = null) => async (t, job, ct) =>
    {
        seen?.Enqueue(new Seen(Name(job), job.Sweep, job.SubtitlesOnly, job.MayUseAi, AiHost.Urgent, VramGate.SpareOnly));
        if (hold is not null) await hold(job, ct);
        if (!job.SubtitlesOnly) job.NewMedia = Ours(job.Media!.Size);
        job.SubtitlesComplete = job.MayUseAi;
        (job.NewPath, job.State, job.Outcome, job.Status) = (job.Path, JobState.Done, Outcome.Done, "Done");
    };

    /// <param name="room">Whether the sweep's lane may take a file now (by default: yes).</param>
    static Engine NewEngine(string dir, AppSettings s, History h, Func<Transcoder, Job, CancellationToken, Task> work, Func<bool>? room = null) => new(s, h)
    {
        LogPath = Path.Combine(dir, "log.txt"), // outside the library, where the scan deletes .txt files as junk
        ResolveEncoder = _ => Task.FromResult<EncoderKind?>(EncoderKind.X265), // one file at a time
        JobWork = work,
        SweepRoom = room ?? (() => true),
        SweepWait = TimeSpan.FromMilliseconds(50),
        FindSidecars = _ => Array.Empty<Sidecar>(),
        Advisor = new FakeAi(),
    };

    static (string Dir, string Lib, History H, AppSettings S) NewLibrary(string name)
    {
        var dir = TestEnv.NewDir(name);
        var lib = Path.Combine(dir, "lib");
        Directory.CreateDirectory(lib);
        return (dir, lib, History.Load(Path.Combine(dir, "h.json")), TestEnv.FastSettings(lib));
    }

    static async Task Until(Func<bool> done, string what, int seconds = 10)
    {
        var until = DateTime.UtcNow.AddSeconds(seconds);
        while (!done())
        {
            Assert.True(DateTime.UtcNow < until, "timed out waiting: " + what);
            await Task.Delay(20);
        }
    }

    [Fact]
    public Task NewFilesFoundAtTheStart_AreConvertedBeforeTheBacklog() => OneThread.Run(async () =>
    {
        // A file that arrived while the app was closed (it starts only when he opens it), and one watch mode listed but hadn't
        // started before a restart: first, with their AI at once, as watch mode's arrivals are. Not by size behind the backlog.
        var (dir, lib, h, s) = NewLibrary("new-first");
        ToConvert(h, lib, "Backlog", 20 << 10); // bigger than both
        string listed;
        using (var before = NewEngine(dir, s, h, Work()))
        {
            await before.ScanAsync();
            listed = await Clip(dir, lib, "Listed", 61);
            await before.AddArrivalAsync(listed);
            Assert.True(before.Jobs[0] is { Arrived: true, State: JobState.Pending });
        }
        var closed = await Clip(dir, lib, "Closed", 61);

        var seen = new ConcurrentQueue<Seen>();
        using var engine = NewEngine(dir, s, h, Work(seen));
        await engine.ScanAsync();
        Assert.True(h.Peek(closed)!.New);
        Assert.All(engine.Jobs.Where(j => j.Path != Path.Combine(lib, "Backlog", "Backlog.mkv")), j => Assert.True(j.Arrived, Name(j)));
        await engine.RunAsync();
        Assert.Equal(new[] { "Closed", "Listed" }, seen.Take(2).Select(x => x.Name).OrderBy(n => n));
        Assert.Equal("Backlog", seen.Last().Name);
        Assert.All(seen.Take(2), x => Assert.True(x is { MayUseAi: true, Urgent: true }, x.Name));
    });

    [Fact]
    public Task AConvertedFileUpgradedBeforeItsSweepTurn_IsConvertedBeforeTheBacklog() => OneThread.Run(async () =>
    {
        // The sweep's lane reads it again at its turn (a Sonarr upgrade the watchers missed): a new file now, handed to the
        // conversions ("Files at once" is 1), where it goes first as a new file does, not by size behind the backlog.
        var (dir, lib, h, s) = NewLibrary("new-upgraded");
        ToConvert(h, lib, "Hold", 40 << 10); // holds the one place
        ToConvert(h, lib, "Backlog", 20 << 10); // bigger than the upgrade
        var done = await Clip(dir, lib, "Done");
        h.Put(done, new FileRecord { Media = Ours(new FileInfo(done).Length), Outcome = Outcome.Done, Note = "Converted", SubtitlesInPlace = true });
        bool room = false;
        var go = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var seen = new ConcurrentQueue<Seen>();
        using var engine = NewEngine(dir, s, h, Work(seen, hold: (j, ct) => Name(j) == "Hold" ? go.Task.WaitAsync(ct) : Task.CompletedTask),
            room: () => room);
        await engine.ScanAsync();
        var run = engine.StartSubtitleSweepAsync();
        await Until(() => seen.Any(x => x.Name == "Hold") && engine.SweepProgress.Waiting is not null, "Hold converting, Done in the lane");
        await Clip(dir, lib, "Done", 61); // replaced: a minute or more, to convert
        room = true;
        await Until(() => engine.Jobs.Single(j => j.Path == done) is { Sweep: false, State: JobState.Pending }, "the lane handing it over");
        go.SetResult();
        await run.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Equal(new[] { "Hold", "Done", "Backlog" }, seen.Where(x => !x.Sweep).Select(x => x.Name));
        Assert.True(seen.First(x => x.Name == "Done") is { MayUseAi: true, Urgent: true });
    });

    [Fact]
    public Task TheSameFilesUnderAnotherPath_StayTheBacklog_FilesFoundAfterItsReadAreNew() => OneThread.Run(async () =>
    {
        // The NAS by another address, or the folders added again as \\tower or a mapped drive: no file has a record at its new
        // path. Its whole backlog would have been "new", each conversion waking the AI at once and keeping its room on the card.
        var (dir, lib, h, s) = NewLibrary("new-reroot");
        await Clip(dir, lib, "Film", 61);
        var seen = new ConcurrentQueue<Seen>();
        using var engine = NewEngine(dir, s, h, Work(seen));
        await engine.ScanAsync();
        Assert.False(h.Peek(Path.Combine(lib, "Film", "Film.mkv"))!.New); // a fresh install's first read

        var lib2 = Path.Combine(dir, "lib2");
        Directory.Move(lib, lib2); // each file's name, size and time kept
        s.Folders = new() { lib2 };
        await engine.ScanAsync();
        var film = Path.Combine(lib2, "Film", "Film.mkv");
        Assert.False(h.Peek(film)!.New);
        await engine.RunAsync();
        Assert.True(seen.Single() is { Name: "Film", MayUseAi: false, Urgent: false });

        var later = await Clip(dir, lib2, "Later"); // read now: one found there afterwards is new
        await engine.AddArrivalAsync(later);
        Assert.True(h.Peek(later)!.New);

        // Moved again while the app runs (no scan since): watch mode's re-check lists each file as an arrival. The first one's
        // record doesn't make the next one new.
        var lib3 = Path.Combine(dir, "lib3");
        Directory.Move(lib2, lib3);
        s.Folders = new() { lib3 };
        foreach (var f in new[] { "Film", "Later" }.Select(n => Path.Combine(lib3, n, n + ".mkv")))
        {
            await engine.AddArrivalAsync(f);
            Assert.False(h.Peek(f)!.New, f);
        }

        // Closed before the re-check listed them all: the next start's read of that folder is still its first.
        var unlisted = await Clip(dir, lib3, "Unlisted");
        var reloaded = History.Load(Path.Combine(dir, "h.json"));
        using var next = NewEngine(dir, s, reloaded, Work());
        await next.ScanAsync();
        Assert.False(reloaded.Peek(unlisted)!.New);
        var fresh = await Clip(dir, lib3, "Fresh"); // and after it, new
        await next.AddArrivalAsync(fresh);
        Assert.True(reloaded.Peek(fresh)!.New);
    });

    [Fact]
    public Task AnOriginalPutBackByARevert_IsNoNewFile() => OneThread.Run(async () =>
    {
        var (dir, lib, h, s) = NewLibrary("new-revert");
        s.BackupFolder = Path.Combine(dir, "backup");
        var film = await Clip(dir, lib, "Film", 61);
        ToConvert(h, lib, "Other", 100); // not reverted: the history isn't empty after the revert, as in a real library
        using var engine = NewEngine(dir, s, h, Work());
        await engine.ScanAsync(); // the library read: files found in it later are new

        // Converted in backup mode: the original in the backup folder, the converted file in its place.
        var backup = Path.Combine(s.BackupFolder, "Film", "Film.mkv");
        Directory.CreateDirectory(Path.GetDirectoryName(backup)!);
        File.Move(film, backup);
        File.WriteAllBytes(film, new byte[1000]);
        long size = new FileInfo(backup).Length;
        h.Put(film, new FileRecord { Media = Ours(1000), Outcome = Outcome.Done, OriginalSize = size, NewSize = 1000, OriginalPath = film, BackupPath = backup });
        Assert.Equal((1, 0), await engine.RevertAsync(new Revert.Plan(new() { new Revert.Item(film, backup, film, 1000, size) }, new())));

        await engine.ScanAsync();
        Assert.Equal(size, new FileInfo(film).Length);
        Assert.True(h.Peek(film) is { New: false, Media.Size: > 1000 }); // read again: the original, here before
        Assert.Equal(JobState.Pending, engine.Jobs.Single(j => j.Path == film).State);
    });

    [Fact]
    public Task SubtitlesTheAiOwesNewFiles_AtAStartWithTheSweepOn_AreDoneAtOnce() => OneThread.Run(async () =>
    {
        // A new file converted while its AI couldn't answer keeps New; the Subtitles button's sweep still on at this start took it
        // as one of its own rows (spare room only, the biggest first), and the owed files' queueing then skipped it.
        var (dir, lib, h, s) = NewLibrary("new-owed-start");
        var big = Converted(h, lib, "Big", 300);
        var fresh = Converted(h, lib, "Fresh", 100);
        h.Peek(fresh)!.New = true;
        s.SubtitleSweep = true; // pressed before the app was closed
        var seen = new ConcurrentQueue<Seen>();
        using (var engine = NewEngine(dir, s, h, Work(seen), room: () => false)) // the sweep's lane never gets spare room
        {
            await engine.StartUpAsync(null);
            await Until(() => h.Peek(fresh) is { New: false, SubtitlesChecked: FileRecord.CheckVersion }, "the owed file's subtitles");
            Assert.True(seen.Single() is { Name: "Fresh", SubtitlesOnly: true, Sweep: false, Urgent: true, SpareOnly: false });
            Assert.True(engine.Jobs.Single(j => j.Path == fresh).Arrived);
            Assert.True(engine.Jobs.Single(j => j.Path == big) is { Sweep: true, State: JobState.Pending });
        }

        // The AI can't answer as the scan ends (a failed wake waits): not the sweep's either, and done once it can answer.
        h.Peek(fresh)!.New = true;
        h.Peek(fresh)!.SubtitlesChecked = 0;
        seen.Clear();
        var ai = new FakeAi { Awake = false };
        using var again = NewEngine(dir, s, h, Work(seen), room: () => false);
        again.Advisor = ai;
        await again.ScanAsync();
        Assert.True(again.Jobs.Single(j => j.Path == fresh) is { Sweep: false, State: JobState.Done });
        ai.Awake = true;
        await again.AiCanWakeAsync();
        await Until(() => h.Peek(fresh) is { New: false, SubtitlesChecked: FileRecord.CheckVersion }, "the owed file's subtitles once the AI can answer");
        Assert.True(seen.Single() is { Name: "Fresh", Sweep: false, Urgent: true, SpareOnly: false });
    });

    [Fact]
    public Task SubtitlesTheAiOwesNewFiles_AtAPress_AreDoneAtOnce() => OneThread.Run(async () =>
    {
        var (dir, lib, h, s) = NewLibrary("new-owed-press");
        Converted(h, lib, "Big", 300);
        var fresh = Converted(h, lib, "Fresh", 100);
        h.Peek(fresh)!.New = true;
        h.Peek(fresh)!.SubtitleAttempts = 1; // its first try failed: back as converted, still owed
        var seen = new ConcurrentQueue<Seen>();

        // Pressed while the AI can answer: at once, not in the sweep's lane.
        using (var engine = NewEngine(dir, s, h, Work(seen), room: () => false))
        {
            engine.Advisor = null; // so the scan's end queues nothing owed
            await engine.ScanAsync();
            engine.Advisor = new FakeAi();
            _ = engine.StartSubtitleSweepAsync(); // runs until stopped: the lane never gets room
            await Until(() => h.Peek(fresh) is { New: false, SubtitlesChecked: FileRecord.CheckVersion }, "the owed file's subtitles");
            Assert.True(seen.Single() is { Name: "Fresh", Sweep: false, Urgent: true, SpareOnly: false });
            engine.StopSubtitleSweep();
        }

        // Pressed while a failed wake waits: not the sweep's, and done once the AI can answer.
        h.Peek(fresh)!.New = true;
        h.Peek(fresh)!.SubtitlesChecked = 0;
        seen.Clear();
        var ai = new FakeAi { Awake = false };
        using var again = NewEngine(dir, s, h, Work(seen), room: () => false);
        again.Advisor = ai;
        await again.ScanAsync();
        _ = again.StartSubtitleSweepAsync();
        await Until(() => again.Jobs.Any(j => j.Sweep), "the sweep's rows"); // its files are looked at off this thread
        Assert.True(again.Jobs.Single(j => j.Path == fresh) is { Sweep: false, State: JobState.Done });
        ai.Awake = true;
        await again.AiCanWakeAsync();
        await Until(() => h.Peek(fresh) is { New: false, SubtitlesChecked: FileRecord.CheckVersion }, "the owed file's subtitles once the AI can answer");
        Assert.True(seen.Single() is { Name: "Fresh", Sweep: false, Urgent: true, SpareOnly: false });
        again.StopSubtitleSweep();
    });

    [Fact]
    public Task AFileTheFirstReadOfItsFolderCouldntRead_StaysTheBacklogWhenReadLater() => OneThread.Run(async () =>
    {
        // The NAS by another address, and it drops as that first read reaches a file (as in his runs). The 10-minute re-check
        // reads it later: the same file, still the backlog, not a new one whose conversion wakes the AI at once.
        var (dir, lib, h, s) = NewLibrary("new-reroot-unread");
        await Clip(dir, lib, "Film", 61);
        var seen = new ConcurrentQueue<Seen>();
        using var engine = NewEngine(dir, s, h, Work(seen));
        await engine.ScanAsync();
        var lib2 = Path.Combine(dir, "lib2");
        Directory.Move(lib, lib2);
        s.Folders = new() { lib2 };
        var film = Path.Combine(lib2, "Film", "Film.mkv");
        using (new FileStream(film, FileMode.Open, FileAccess.Read, FileShare.None)) // can't be read as this read reaches it
            await engine.ScanAsync();
        Assert.Equal(JobState.Failed, engine.Jobs.Single().State);

        await engine.SweepAsync(); // the re-check reads it
        await engine.AddArrivalAsync(film); // its arrival, had it no record (the re-check hands those over once settled)
        Assert.False(h.Peek(film)!.New);
        await engine.RunAsync();
        Assert.True(seen.Single() is { Name: "Film", MayUseAi: false, Urgent: false });
    });

    [Fact]
    public Task ADamagedFileRecordedByItsFoldersFirstRead_IsNotSavedAgainByEveryReCheck() => OneThread.Run(async () =>
    {
        // Recorded as that folder's backlog, it's read again by each re-check and fails each time: nothing changed, and his
        // history is many MB.
        var (dir, lib, h, s) = NewLibrary("new-damaged");
        var damaged = Fake(lib, "Damaged", 100); // no video in it
        using var engine = NewEngine(dir, s, h, Work());
        await engine.ScanAsync();
        Assert.False(h.Peek(damaged)!.New);
        var historyFile = Path.Combine(dir, "h.json");
        var saved = File.GetLastWriteTimeUtc(historyFile);
        await engine.SweepAsync();
        Assert.Equal(JobState.Failed, engine.Jobs.Single().State);
        Assert.Equal(saved, File.GetLastWriteTimeUtc(historyFile));
    });

    [Fact]
    public Task AFolderAddedWhileConverting_IsItsBacklog_FilesArrivingThereAfterItsListingAreNew() => OneThread.Run(async () =>
    {
        // Added in Settings while a queue runs: no scan then, the 10-minute re-check lists it (and watches it from then on).
        // What it holds is its backlog. A file Sonarr puts there later is new, also one that comes while the app is closed.
        var (dir, lib, h, s) = NewLibrary("new-added");
        ToConvert(h, lib, "Hold", 400);
        var lib2 = Path.Combine(dir, "lib2");
        var old = await Clip(dir, lib2, "Old");
        var go = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var seen = new ConcurrentQueue<Seen>();
        using (var engine = NewEngine(dir, s, h, Work(seen, hold: (j, ct) => Name(j) == "Hold" ? go.Task.WaitAsync(ct) : Task.CompletedTask)))
        {
            await engine.ScanAsync();
            var run = engine.RunAsync();
            await Until(() => seen.Any(x => x.Name == "Hold"), "Hold converting");
            s.Folders.Add(lib2);
            await engine.SweepAsync();
            Assert.Contains(lib2, History.Load(Path.Combine(dir, "h.json")).ReadFolders!); // kept at once: closed before the hand-over too
            await engine.AddArrivalAsync(old); // listed by it, handed over once settled
            Assert.False(h.Peek(old)!.New);
            var episode = await Clip(dir, lib2, "Episode");
            await engine.AddArrivalAsync(episode);
            Assert.True(h.Peek(episode)!.New);
            go.SetResult();
            await run.WaitAsync(TimeSpan.FromSeconds(30));
        }

        var closed = await Clip(dir, lib2, "Closed");
        var reloaded = History.Load(Path.Combine(dir, "h.json"));
        using var next = NewEngine(dir, s, reloaded, Work());
        await next.ScanAsync();
        Assert.True(reloaded.Peek(closed)!.New);
        Assert.False(reloaded.Peek(old)!.New);
    });

    [Fact]
    public Task AFolderEmptyAtItsFirstRead_ItsFirstArrival_IsNew() => OneThread.Run(async () =>
    {
        var (dir, lib, h, s) = NewLibrary("new-empty");
        ToConvert(h, lib, "Film", 100);
        var lib2 = Path.Combine(dir, "lib2");
        Directory.CreateDirectory(lib2); // for a show Sonarr has nothing of yet
        s.Folders.Add(lib2);
        using var engine = NewEngine(dir, s, h, Work());
        await engine.ScanAsync();
        var first = await Clip(dir, lib2, "First");
        await engine.AddArrivalAsync(first);
        Assert.True(h.Peek(first)!.New);
    });

    [Fact]
    public Task AHistoryFromBefore_CountsTheFoldersItHasFilesIn_AsRead() => OneThread.Run(async () =>
    {
        // His history at the first start after the update: written before the folders were kept. A file that arrived while the
        // app was closed is new in a folder with files recorded; a folder with none is read as its backlog.
        var (dir, lib, h, s) = NewLibrary("new-seed");
        ToConvert(h, lib, "Backlog", 100);
        Assert.Null(h.ReadFolders);
        var lib2 = Path.Combine(dir, "lib2");
        s.Folders.Add(lib2);
        var later = await Clip(dir, lib, "Later");
        var other = await Clip(dir, lib2, "Other");
        using var engine = NewEngine(dir, s, h, Work());
        await engine.ScanAsync();
        Assert.True(h.Peek(later)!.New);
        Assert.False(h.Peek(other)!.New);
    });

    [Fact]
    public Task ANewFileTheStartCouldntRead_GoesFirstOnceTheRecheckReadsIt() => OneThread.Run(async () =>
    {
        // Listed by watch mode before a restart, its record from an older build's probe (read again at this start), and the NAS
        // dropping as the start reads it: the re-check reads it later and queues it again, first, as a new file.
        var (dir, lib, h, s) = NewLibrary("new-unread");
        ToConvert(h, lib, "Backlog", 20 << 10); // bigger
        var later = await Clip(dir, lib, "Later", 61);
        var media = await Task.Run(() => MediaInfo.ProbeAsync(later, CancellationToken.None));
        media.ProbeVersion--;
        h.Put(later, new FileRecord { Media = media, New = true });
        var seen = new ConcurrentQueue<Seen>();
        using var engine = NewEngine(dir, s, h, Work(seen));
        using (new FileStream(later, FileMode.Open, FileAccess.Read, FileShare.None))
            await engine.ScanAsync();
        Assert.Equal(JobState.Failed, engine.Jobs.Single(j => j.Path == later).State);
        await engine.SweepAsync();
        await engine.RunAsync();
        Assert.Equal(new[] { "Later", "Backlog" }, seen.Select(x => x.Name));
    });

    [Fact]
    public Task OwedSubtitlesAtAPress_TheSwitchTurnedOffBeforeTheirTurn_AreStillDoneByThePress() => OneThread.Run(async () =>
    {
        // At a press, a new file's owed subtitles are queued at once (not in the sweep's lane), here behind a conversion that
        // holds the one place. "AI for new files" turned off before their turn: no AI as a new file's, so the press does them.
        var (dir, lib, h, s) = NewLibrary("new-owed-off");
        ToConvert(h, lib, "Hold", 400);
        var fresh = Converted(h, lib, "Fresh", 100);
        h.Peek(fresh)!.New = true;
        h.Peek(fresh)!.SubtitleAttempts = 1; // its first try failed: back as converted, still owed
        var go = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var seen = new ConcurrentQueue<Seen>();
        using var engine = NewEngine(dir, s, h, Work(seen, hold: (j, ct) => Name(j) == "Hold" ? go.Task.WaitAsync(ct) : Task.CompletedTask));
        engine.Advisor = null; // so the scan's end queues nothing owed
        await engine.ScanAsync();
        engine.Advisor = new FakeAi();
        var run = engine.RunAsync();
        await Until(() => seen.Any(x => x.Name == "Hold"), "Hold converting");
        await engine.StartSubtitleSweepAsync();
        Assert.True(engine.Jobs.Single(j => j.Path == fresh) is { Sweep: false, State: JobState.Pending });
        s.AiForNewFiles = false;
        go.SetResult();
        await run.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Equal(FileRecord.CheckVersion, h.Peek(fresh)!.SubtitlesChecked);
        Assert.True(seen.Single(x => x.Name == "Fresh") is { Sweep: true, Urgent: false, SpareOnly: true });
        Assert.False(s.SubtitleSweep); // the press ended once it was done
    });
}
