using System.Collections.Concurrent;
using Any2Hevc.Ai;
using Xunit;

namespace Any2Hevc.Tests;

/// <summary>
/// What the dashboard, the tray, Exit and the jump list are told about the Subtitles button's sweep and "AI for new files":
/// the switch turned on, the sweep's lane waiting or stopped, the queue's end, the commands given while the app is closed.
/// The engine's own code on one thread, as on the app's window; each job's work faked (no encode, no AI, no tool).
/// </summary>
[Collection("ffmpeg")] // the settings file is the whole process's
public class SweepUiFixTests
{
    public SweepUiFixTests() => TestEnv.Init();

    /// <summary>An AI that answers at once, or can't for now (a failed wake).</summary>
    sealed class FakeAi : IAdvisor
    {
        public volatile bool Awake = true;
        public bool Ready => Awake;
        public Task<ContentTune?> TuneAsync(IReadOnlyList<byte[]> frames, MediaInfo m, CancellationToken ct) => Task.FromResult<ContentTune?>(null);
        public Task<VisualVerdict?> VisualCheckAsync(IReadOnlyList<byte[]> pairs, CancellationToken ct) => Task.FromResult<VisualVerdict?>(null);
        public Task<VisualVerdict?> LookAgainAsync(IReadOnlyList<byte[]> pairs, CancellationToken ct) => Task.FromResult<VisualVerdict?>(null);
        public Task<FailureFix?> AdviseAsync(string error, MediaInfo m, string file, string logTail, CancellationToken ct) => Task.FromResult<FailureFix?>(null);
        public Task<(string Language, double Confidence)?> GuessOriginalLanguageAsync(string file, IEnumerable<string> audioTracks, CancellationToken ct) =>
            Task.FromResult<(string, double)?>(("eng", 0.95));
    }

    /// <summary>The window's thread: the engine's own code runs only there, as in the app (its lists aren't shared).</summary>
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

    static MediaInfo Download(long size) => new()
    {
        ProbeVersion = MediaInfo.CurrentProbeVersion, Size = size, Duration = 3600, VideoDuration = 3600, VideoCodec = "h264",
        Width = 1920, Height = 1080,
    };

    static string Fake(string lib, string file, int kb)
    {
        var path = Path.Combine(lib, Path.GetFileNameWithoutExtension(file), file);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, Enumerable.Repeat((byte)7, kb << 10).ToArray());
        return path;
    }

    /// <summary>A file converted before, its subtitles not checked yet.</summary>
    static string Converted(History h, string lib, string name, int kb)
    {
        var path = Fake(lib, name + ".mkv", kb);
        long size = new FileInfo(path).Length;
        h.Put(path, new FileRecord
        {
            Media = Ours(size), Outcome = Outcome.Done, Note = "Converted", OriginalSize = 2 * size, NewSize = size,
            FinishedUtc = DateTime.UtcNow, Seconds = 100, SubtitlesInPlace = true,
        });
        return path;
    }

    /// <summary>A file still to convert; <paramref name="isNew"/>: found after the library was first read.</summary>
    static string ToConvert(History h, string lib, string name, int kb, bool isNew = false)
    {
        var path = Fake(lib, name + ".mkv", kb);
        h.Put(path, new FileRecord { Media = Download(new FileInfo(path).Length), New = isNew });
        return path;
    }

    /// <summary>Sonarr or Radarr: the original language known, told of each changed file (<paramref name="told"/>: its rescan,
    /// waited for).</summary>
    sealed class Arr(Func<Task>? told = null) : IMetadataProvider
    {
        public Task<string?> OriginalLanguageAsync(string path, CancellationToken ct) => Task.FromResult<string?>(Languages.English);
        public Task FileChangedAsync(string oldPath, string newPath, CancellationToken ct) => told?.Invoke() ?? Task.CompletedTask;
    }

    sealed record Seen(string Name, bool Sweep, bool SubtitlesOnly, bool MayUseAi);

    static string Name(Job job) => Path.GetFileNameWithoutExtension(job.Path);

    /// <summary>A job's work, ended as the transcoder ends it: converted, or its subtitles done (complete as
    /// <paramref name="complete"/> says, by default with its AI). <paramref name="hold"/> runs first.</summary>
    static Func<Transcoder, Job, CancellationToken, Task> Work(ConcurrentQueue<Seen>? seen = null, Func<Job, bool>? complete = null,
        Func<Job, CancellationToken, Task>? hold = null) => async (t, job, ct) =>
    {
        seen?.Enqueue(new Seen(Name(job), job.Sweep, job.SubtitlesOnly, job.MayUseAi));
        if (hold is not null) await hold(job, ct);
        if (!job.SubtitlesOnly) job.NewMedia = Ours(job.Media!.Size);
        job.SubtitlesComplete = complete?.Invoke(job) ?? job.MayUseAi;
        (job.NewPath, job.State, job.Outcome, job.Status) = (job.Path, JobState.Done, Outcome.Done, "Done");
    };

    static Engine NewEngine(string dir, AppSettings s, History h, Func<Transcoder, Job, CancellationToken, Task> work, Func<bool>? room = null) => new(s, h)
    {
        LogPath = Path.Combine(dir, "log.txt"), // outside the library, where the scan deletes .txt files as junk
        ResolveEncoder = _ => Task.FromResult<EncoderKind?>(EncoderKind.X265),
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

    static string LogOf(Engine e) => File.Exists(e.LogPath) ? File.ReadAllText(e.LogPath) : "";

    /// <summary>A new film converted while its AI couldn't answer (a failed wake): its subtitles are owed.</summary>
    static async Task<(Engine Engine, string Film, FakeAi Ai, ConcurrentQueue<Seen> Seen)> OwedFilm(string dir, string lib, History h, AppSettings s)
    {
        var film = ToConvert(h, lib, "Film", 100, isNew: true);
        var ai = new FakeAi { Awake = false };
        var seen = new ConcurrentQueue<Seen>();
        var engine = NewEngine(dir, s, h, Work(seen, complete: _ => ai.Awake));
        engine.Advisor = ai;
        await engine.ScanAsync();
        await engine.RunAsync();
        Assert.True(h.Peek(film)!.New);
        return (engine, film, ai, seen);
    }

    // ---------- #18: the switch turned on ----------

    [Fact]
    public Task TurningTheSwitchOn_QueuesTheNewFilesStillOwedTheirSubtitles_AtOnce() => OneThread.Run(async () =>
    {
        // The AI able to answer all along since: no wake's edge comes, and no start, scan or press may come for days.
        var (dir, lib, h, s) = NewLibrary("ui-owed-on");
        var (engine, film, ai, seen) = await OwedFilm(dir, lib, h, s);
        using var _ = engine;
        ai.Awake = true;
        engine.SetAiForNewFiles(false);
        await engine.AiCanWakeAsync(); // off: nothing for it
        Assert.True(engine.Jobs.Single() is { State: JobState.Done, SubtitlesOnly: false });

        engine.SetAiForNewFiles(true); // only that
        Assert.True(engine.Jobs.Single() is { State: JobState.Pending, SubtitlesOnly: true, Sweep: false, Arrived: true });
        Assert.False(engine.Running); // without watch mode or a sweep, it waits for his Start, as any queueing point leaves it
        Assert.Contains("AI for new files on.", LogOf(engine));
        (int, int, bool)? ended = null;
        int subtitled = -1;
        engine.QueueEnded += (e, f, st) => (ended, subtitled) = ((e, f, st), engine.Subtitled);
        await engine.RunAsync();
        Assert.True(h.Peek(film) is { New: false, SubtitlesChecked: FileRecord.CheckVersion });
        Assert.True(seen.Last() is { Name: "Film", SubtitlesOnly: true, MayUseAi: true });
        // #22 too: its subtitles done are no file encoded.
        Assert.Equal((0, 0, false), ended);
        Assert.Equal(1, subtitled);
    });

    [Fact]
    public Task TurningTheSwitchOn_WithWatchMode_RunsThemAtOnce_AndQueuesNothingWhileTheAiCantAnswer() => OneThread.Run(async () =>
    {
        var (dir, lib, h, s) = NewLibrary("ui-owed-watch");
        var (engine, film, ai, _) = await OwedFilm(dir, lib, h, s);
        using var __ = engine;
        engine.SetAiForNewFiles(false);
        s.WatchMode = true; // its tick isn't running here: only the switch can start the queue
        engine.SetAiForNewFiles(true); // the AI still can't answer: its wake's edge queues them later
        Assert.True(engine.Jobs.Single() is { State: JobState.Done, SubtitlesOnly: false });
        Assert.False(engine.Running);

        engine.SetAiForNewFiles(false);
        ai.Awake = true;
        engine.SetAiForNewFiles(true);
        Assert.True(engine.Running);
        await Until(() => !engine.Running, "the queue the switch started");
        Assert.True(h.Peek(film) is { New: false, SubtitlesChecked: FileRecord.CheckVersion });
    });

    [Fact]
    public Task TheSwitchTurnedOnInSettings_QueuesThemAsTheWindowCloses() => OneThread.Run(async () =>
    {
        // Settings sets the switch as it's ticked, nothing more: the main window passes on what it was before.
        var (dir, lib, h, s) = NewLibrary("ui-owed-settings");
        var (engine, _, ai, _) = await OwedFilm(dir, lib, h, s);
        using var __ = engine;
        ai.Awake = true;
        engine.SetAiForNewFiles(false);
        s.AiForNewFiles = true; // ticked in Settings
        Assert.True(engine.Jobs.Single() is { State: JobState.Done });
        engine.SetAiForNewFiles(s.AiForNewFiles, was: false); // the window closes
        Assert.True(engine.Jobs.Single() is { State: JobState.Pending, SubtitlesOnly: true, Sweep: false, Arrived: true });
        int logged = LogOf(engine).Split("AI for new files on.").Length;
        engine.SetAiForNewFiles(s.AiForNewFiles, was: true); // closed again with no change: nothing
        Assert.Equal(logged, LogOf(engine).Split("AI for new files on.").Length);
    });

    // ---------- #20: the sweep's lane, waiting or stopped ----------

    [Fact]
    public Task TheSweepsLaneWaiting_IsSubtitleWork_NotConverting_AndIsTold() => OneThread.Run(async () =>
    {
        // Only the lane waits (for spare room on the card): not "Converting", "0 waiting", the tray's "Encoding", or Exit's
        // "Files are being converted".
        var (dir, lib, h, s) = NewLibrary("ui-lane-waits");
        Converted(h, lib, "Film", 100);
        bool room = false;
        using var engine = NewEngine(dir, s, h, Work(), room: () => room);
        var told = new List<string?>(); // what the window would show at each of its redraws
        engine.StateChanged += () => told.Add(engine.SubtitlesState);
        await engine.ScanAsync();
        var run = engine.StartSubtitleSweepAsync();
        await Until(() => engine.SweepProgress.Waiting is not null, "the lane's wait");
        Assert.True(engine.Running);
        Assert.DoesNotContain(engine.Jobs, j => j.State == JobState.Working);
        Assert.False(engine.Converting);
        Assert.Equal("Subtitles: waiting for spare room on the card", engine.SubtitlesState);
        Assert.Contains("Subtitles: waiting for spare room on the card", told); // no job's event comes while it waits
        room = true;
        await run.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Null(engine.SubtitlesState);
    });

    [Fact]
    public Task TheLaneWaitingBesideAConversion_IsConverting_ThenSubtitleWorkOnceItsDone() => OneThread.Run(async () =>
    {
        var (dir, lib, h, s) = NewLibrary("ui-lane-converting");
        Converted(h, lib, "Done", 100);
        ToConvert(h, lib, "Film", 200);
        bool room = false;
        var go = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var seen = new ConcurrentQueue<Seen>();
        using var engine = NewEngine(dir, s, h, Work(seen, hold: (j, ct) => j.SubtitlesOnly ? Task.CompletedTask : go.Task.WaitAsync(ct)),
            room: () => room);
        await engine.ScanAsync();
        var run = engine.StartSubtitleSweepAsync();
        await Until(() => seen.Any(x => x.Name == "Film") && engine.SweepProgress.Waiting is not null, "Film converting, the lane waiting");
        Assert.True(engine.Converting);
        Assert.Null(engine.SubtitlesState);
        go.SetResult();
        await Until(() => !engine.Converting, "Film converted");
        Assert.True(engine.Running); // Done and Film wait in the lane
        Assert.Equal("Subtitles: waiting for spare room on the card", engine.SubtitlesState);
        room = true;
        await run.WaitAsync(TimeSpan.FromSeconds(10));
    });

    [Fact]
    public Task AStopDuringAPress_HoldsItsFiles_AndTheSweepLineSaysSo() => OneThread.Run(async () =>
    {
        // Watch mode on: "Stopped · … carries on when a new file arrives, or press Start", as the tray and the chat say, not
        // "Ready / Watching for new files" with nothing waiting.
        var (dir, lib, h, s) = NewLibrary("ui-held");
        s.WatchMode = true;
        Converted(h, lib, "A", 200);
        Converted(h, lib, "B", 100);
        var go = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var seen = new ConcurrentQueue<Seen>();
        using var engine = NewEngine(dir, s, h, Work(seen, hold: (_, ct) => go.Task.WaitAsync(ct)));
        await engine.ScanAsync();
        var run = engine.StartSubtitleSweepAsync();
        await Until(() => seen.Count == 2, "both files");
        engine.StopNow();
        await run.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.True(engine.AutoRunHeld);
        Assert.False(engine.Running);
        Assert.All(engine.Jobs, j => Assert.True(j is { State: JobState.Pending, Sweep: true }, Name(j)));
        Assert.True(s.SubtitleSweep);
        Assert.Equal(2, engine.HeldFiles);
        Assert.Equal((0, 2, "stopped: carries on when a new file arrives, or press Start"), engine.SweepProgress);
        s.WatchMode = false; // no new file starts it then
        Assert.Equal("stopped: press Start to carry on", engine.SweepProgress.Waiting);
        Assert.Null(engine.SubtitlesState);
        go.SetResult();
        await engine.RunAsync(); // Start
        Assert.Equal(0, engine.HeldFiles);
        Assert.False(s.SubtitleSweep);
    });

    [Fact]
    public Task AStopBeforeTheSweepHasAFile_SaysStopped_NotConvertingTheOtherFilesFirst() => OneThread.Run(async () =>
    {
        var (dir, lib, h, s) = NewLibrary("ui-held-convert");
        ToConvert(h, lib, "Film", 100);
        var seen = new ConcurrentQueue<Seen>();
        using var engine = NewEngine(dir, s, h, Work(seen, hold: (_, ct) => Task.Delay(Timeout.Infinite, ct)));
        await engine.ScanAsync();
        var run = engine.StartSubtitleSweepAsync();
        await Until(() => seen.Count == 1, "Film converting");
        Assert.Equal((0, 0, "converting the other files first"), engine.SweepProgress);
        engine.StopNow();
        await run.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal((0, 0, "stopped: press Start to carry on"), engine.SweepProgress);
        Assert.Equal(1, engine.HeldFiles);
    });

    // ---------- #22: the queue's end ----------

    [Fact]
    public Task TheQueuesEnd_CountsSubtitleWorkApartFromTheFilesEncoded() => OneThread.Run(async () =>
    {
        // A sweep that re-encodes nothing said "Queue finished: 2000 encoded", and a file converted during it counted twice.
        var (dir, lib, h, s) = NewLibrary("ui-count");
        var files = new[] { Converted(h, lib, "A", 100), Converted(h, lib, "B", 200), ToConvert(h, lib, "C", 300) };
        using var engine = NewEngine(dir, s, h, Work());
        (int, int, bool)? ended = null;
        int subtitled = -1;
        engine.QueueEnded += (e, f, st) => (ended, subtitled) = ((e, f, st), engine.Subtitled);
        await engine.ScanAsync();
        await engine.StartSubtitleSweepAsync();
        Assert.Equal((1, 0, false), ended);
        Assert.Equal(3, subtitled); // A, B, and C after its conversion
        Assert.All(files, f => Assert.Equal(FileRecord.CheckVersion, h.Peek(f)!.SubtitlesChecked));
    });

    [Fact]
    public Task SubtitlesAloneDone_StillAskPlexToReadTheFilesAgain() => OneThread.Run(async () =>
    {
        // Their new tracks are in the file: Plex reads it again, as after a conversion.
        var (dir, lib, h, s) = NewLibrary("ui-plex");
        Converted(h, lib, "Film", 100);
        (s.PlexToken, s.PlexUrl) = ("t", "no-server"); // not an address: nothing leaves this PC, the ask fails at once
        using var engine = NewEngine(dir, s, h, Work());
        int encoded = -1;
        engine.QueueEnded += (e, _, _) => encoded = e;
        await engine.ScanAsync();
        await engine.StartSubtitleSweepAsync();
        Assert.Equal(0, encoded);
        Assert.Equal(1, engine.Subtitled);
        Assert.Contains("Plex rescan failed", LogOf(engine)); // asked
    });

    // ---------- #23: the jump list while the app is closed ----------

    [Fact]
    public Task StopSubtitlesAndTheAiSwitch_GivenWhileClosed_AreSavedForTheNextStart() => OneThread.Run(async () =>
    {
        // He quit during a press, then picked "Stop subtitles" and "Turn off AI for new files" from the taskbar: the next start
        // carried the sweep on and kept the switch.
        var (dir, lib, h, s) = NewLibrary("ui-closed-cmd");
        var film = Converted(h, lib, "Film", 100);
        var path = Path.Combine(dir, "settings.json");
        (s.SubtitleSweep, s.AiForNewFiles, s.PlexToken) = (true, true, "his token");
        s.Save(path);

        Assert.True(AppSettings.ApplyWhileClosed(AppSettings.CmdSubtitlesStop, path));
        Assert.True(AppSettings.ApplyWhileClosed(AppSettings.CmdAiNewOff, path));
        var saved = AppSettings.Load(path);
        Assert.True(saved is { SubtitleSweep: false, AiForNewFiles: false, PlexToken: "his token" });
        Assert.Equal(s.Folders, saved.Folders);
        using (var engine = NewEngine(dir, saved, h, Work()))
        {
            await engine.StartUpAsync(null); // the next start
            Assert.False(engine.Running);
            Assert.DoesNotContain(engine.Jobs, j => j.Sweep || j.SubtitlesOnly);
            Assert.Equal(0, h.Peek(film)!.SubtitlesChecked);
        }

        Assert.True(AppSettings.ApplyWhileClosed(AppSettings.CmdAiNewOn, path));
        Assert.True(AppSettings.Load(path).AiForNewFiles);
        // No queue a crash cut off, nothing to quit: not started, nothing saved. The rest start the app: nothing saved here.
        var before = File.ReadAllText(path);
        foreach (var command in new[] { "stop-now", "stop-after", "exit" })
            Assert.True(AppSettings.ApplyWhileClosed(command, path), command);
        foreach (var command in new[] { "start", "show", "scan", "subtitles", Engine.CmdWatchOn, Engine.CmdWatchOff })
            Assert.False(AppSettings.ApplyWhileClosed(command, path), command);
        Assert.Equal(before, File.ReadAllText(path));
    });

    [Fact]
    public void AJumpListCommand_NeverWritesOverSettingsItCantRead()
    {
        // His folders and keys are in it: unreadable for now (cut off, or held by another program), it stays as it is.
        var dir = TestEnv.NewDir("ui-closed-unreadable");
        var path = Path.Combine(dir, "settings.json");
        const string cut = "{ \"Folders\": [ \"D:\\\\Films\" ], \"PlexToken\": \"his tok";
        File.WriteAllText(path, cut);
        Assert.True(AppSettings.ApplyWhileClosed(AppSettings.CmdAiNewOff, path)); // still not a reason to start the app
        Assert.Equal(cut, File.ReadAllText(path));
        // None yet (the data folder emptied): made, with the switch as he clicked it.
        var none = Path.Combine(dir, "fresh", "settings.json");
        Assert.True(AppSettings.ApplyWhileClosed(AppSettings.CmdAiNewOff, none));
        Assert.False(AppSettings.Load(none).AiForNewFiles);
    }

    // ---------- what the dashboard, the tray and Exit say between and beside the files ----------

    [Fact]
    public Task OwedSubtitlesBesideASweepThatsDone_AreNotTheOtherFilesConverting() => OneThread.Run(async () =>
    {
        // The press's own files done, a new file's owed subtitles still being made: nothing converts.
        var (dir, lib, h, s) = NewLibrary("ui-owed-beside");
        var a = Converted(h, lib, "A", 100);
        ToConvert(h, lib, "Film", 200, isNew: true);
        var ai = new FakeAi { Awake = false };
        var go = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var seen = new ConcurrentQueue<Seen>();
        using var engine = NewEngine(dir, s, h, Work(seen, complete: _ => ai.Awake,
            hold: (j, ct) => j.SubtitlesOnly && Name(j) == "Film" ? go.Task.WaitAsync(ct) : Task.CompletedTask));
        engine.Advisor = ai;
        await engine.ScanAsync();
        await engine.RunAsync(); // Film converted while its AI couldn't answer: its subtitles owed
        ai.Awake = true;
        await engine.AiCanWakeAsync();
        var run = engine.StartSubtitleSweepAsync();
        await Until(() => h.Peek(a)!.SubtitlesChecked == FileRecord.CheckVersion && seen.Any(x => x is { Name: "Film", SubtitlesOnly: true }),
            "A swept, Film's subtitles being made");
        Assert.Equal((1, 1, (string?)null), engine.SweepProgress);
        Assert.Equal("Working on subtitles", engine.SubtitlesState);
        go.SetResult();
        await run.WaitAsync(TimeSpan.FromSeconds(10));
    });

    [Fact]
    public Task OnlyTheLanesWait_IsWaiting_NotAFileWorkedOn() => OneThread.Run(async () =>
    {
        // The tray's waiting dot, for the hours it may wait: not a file's pie (frozen at the last file's) or a spinner. While a
        // file is worked on, the lane's second worker waiting beside it, that file's progress shows.
        var (dir, lib, h, s) = NewLibrary("ui-waiting-for");
        Converted(h, lib, "A", 200);
        Converted(h, lib, "B", 100);
        int looks = 0;
        bool open = false;
        var go = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var seen = new ConcurrentQueue<Seen>();
        using var engine = NewEngine(dir, s, h, Work(seen, hold: (j, ct) => Name(j) == "A" ? go.Task.WaitAsync(ct) : Task.CompletedTask),
            room: () => open || Interlocked.Increment(ref looks) == 1); // room for A only
        await engine.ScanAsync();
        var run = engine.StartSubtitleSweepAsync();
        await Until(() => seen.Any(x => x.Name == "A") && engine.SweepProgress.Waiting is not null, "A worked on, B waiting");
        Assert.Null(engine.WaitingFor);
        Assert.Equal("Working on subtitles", engine.SubtitlesState);
        go.SetResult();
        await Until(() => engine.WaitingFor is not null, "A done, only B waiting");
        Assert.Equal("waiting for spare room on the card", engine.WaitingFor);
        Assert.Equal("Subtitles: waiting for spare room on the card", engine.SubtitlesState);
        open = true;
        await run.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Null(engine.WaitingFor);
    });

    [Fact]
    public Task TheMomentsAfterTheLastConversion_AreNotSubtitleWork() => OneThread.Run(async () =>
    {
        // Sonarr, Radarr and Plex told of the converted film (up to a minute while Radarr rescans): no subtitle work anywhere,
        // so the headline stays "Converting" and Exit asks about files being converted, as before the sweep.
        var (dir, lib, h, s) = NewLibrary("ui-told");
        ToConvert(h, lib, "Film", 100);
        var told = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var engine = NewEngine(dir, s, h, Work());
        engine.Metadata = new Arr(() => { told.TrySetResult(); return release.Task; });
        await engine.ScanAsync();
        var run = engine.RunAsync();
        await told.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.True(engine.Running);
        Assert.False(engine.Converting);
        Assert.Null(engine.SubtitlesState);
        Assert.Null(engine.WaitingFor);
        release.SetResult();
        await run.WaitAsync(TimeSpan.FromSeconds(10));
    });

    [Fact]
    public Task SubtitleWorkQueuedForHisStart_IsCountedAsWaiting() => OneThread.Run(async () =>
    {
        // The switch turned on without watch mode (or a sweep) queues the owed files for his Start: "Ready · 1 waiting for
        // their subtitles", not "Press Start to look for files to convert" with nothing counted.
        var (dir, lib, h, s) = NewLibrary("ui-owed-ready");
        var (engine, _, ai, _) = await OwedFilm(dir, lib, h, s);
        using var __ = engine;
        ai.Awake = true;
        engine.SetAiForNewFiles(false);
        engine.SetAiForNewFiles(true);
        Assert.True(engine.Jobs.Single() is { State: JobState.Pending, SubtitlesOnly: true });
        Assert.False(engine.Running || engine.AutoRunHeld);
        Assert.Equal(1, engine.HeldFiles);
    });

    // ---------- the queue's end ----------

    [Fact]
    public Task ASweepFileDoneAgainInItsPress_IsCountedOnce() => OneThread.Run(async () =>
    {
        // Its first pass went without the AI (it couldn't answer; no subtitle language and its original language known, so the
        // pass ran), so it's done again in this press once the AI can: one file, not "2 subtitled".
        var (dir, lib, h, s) = NewLibrary("ui-count-once");
        s.SubtitleLanguages = new();
        var film = Converted(h, lib, "Film", 100);
        var ai = new FakeAi { Awake = false };
        int passes = 0;
        using var engine = NewEngine(dir, s, h, Work(complete: _ => Volatile.Read(ref passes) > 1,
            hold: (_, _) => { if (Interlocked.Increment(ref passes) == 1) ai.Awake = true; return Task.CompletedTask; }));
        engine.Advisor = ai;
        engine.Metadata = new Arr();
        (int, int, bool)? ended = null;
        engine.QueueEnded += (e, f, st) => ended = (e, f, st);
        await engine.ScanAsync();
        await engine.StartSubtitleSweepAsync();
        Assert.Equal(2, passes);
        Assert.Equal(FileRecord.CheckVersion, h.Peek(film)!.SubtitlesChecked);
        Assert.Equal((0, 0, false), ended);
        Assert.Equal(1, engine.Subtitled);
    });

    // ---------- the jump list while the app is closed ----------

    [Fact]
    public Task AStopGivenWhileClosed_CallsOffTheQueueACrashCutOff() => OneThread.Run(async () =>
    {
        // As the running app does with nothing running (Hold): else the next start carried on the queue he stopped.
        var (dir, lib, h, s) = NewLibrary("ui-closed-stop");
        ToConvert(h, lib, "Film", 100);
        var path = Path.Combine(dir, "settings.json");
        foreach (var command in new[] { AppSettings.CmdStopNow, AppSettings.CmdStopAfter })
        {
            s.QueueWasRunning = true; // a crash or a power cut mid-queue
            s.Save(path);
            Assert.True(AppSettings.ApplyWhileClosed(command, path), command); // the app isn't started for it
            Assert.False(AppSettings.Load(path).QueueWasRunning, command);
        }
        using var engine = NewEngine(dir, AppSettings.Load(path), h, Work());
        await engine.StartUpAsync(null); // the next start
        Assert.False(engine.Running);
        Assert.True(engine.Jobs.Single() is { State: JobState.Pending });
        // None saved yet (the data folder emptied): nothing to call off, nothing written.
        var none = Path.Combine(dir, "fresh", "settings.json");
        Assert.True(AppSettings.ApplyWhileClosed(AppSettings.CmdStopNow, none));
        Assert.False(File.Exists(none));
    });
}
