using System.Collections.Concurrent;
using Any2Hevc.Ai;
using Xunit;

namespace Any2Hevc.Tests;

/// <summary>
/// The Subtitles button's press from its start to its end: a stop or a queue's end while its files are looked at, Stop then
/// Subtitles again, a late-subtitle repair, a restart in the middle, and its NAS or drive letting it down. The engine's own
/// code on one thread as on the app's window, each job's work faked (no encode, no AI, no tool).
/// </summary>
[Collection("ffmpeg")] // Staging's gates and the settings file are the whole process's
public class SweepPressFixTests
{
    public SweepPressFixTests() => TestEnv.Init();

    /// <summary>An AI that answers at once.</summary>
    sealed class FakeAi : IAdvisor
    {
        public bool Ready => true;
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

        /// <summary>Runs <paramref name="body"/> there (its engine made inside it); fails on anything else thrown there.</summary>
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

    /// <summary>A file of ours, as its probe reads it: HEVC with our tag, under today's rules.</summary>
    static MediaInfo Ours(long size) => new()
    {
        ProbeVersion = MediaInfo.CurrentProbeVersion, Size = size, Duration = 3600, VideoDuration = 3600, VideoCodec = "hevc",
        Width = 1920, Height = 1080, EncodedByUs = true, RulesVersion = Transcoder.RulesVersion,
    };

    /// <summary>A file in a folder of its own: its bytes don't matter, its work is faked.</summary>
    static string Fake(string lib, string file, int kb)
    {
        var path = Path.Combine(lib, Path.GetFileNameWithoutExtension(file), file);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, Enumerable.Repeat((byte)7, kb << 10).ToArray());
        return path;
    }

    /// <summary>A file converted before, its subtitles checked at <paramref name="checkedAt"/> (0: not yet).</summary>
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

    /// <summary>A download still to convert.</summary>
    static string ToConvert(History h, string lib, string name, int kb)
    {
        var path = Fake(lib, name + ".mkv", kb);
        h.Put(path, new FileRecord { Media = Download(new FileInfo(path).Length) });
        return path;
    }

    /// <summary>A download, as its probe reads it.</summary>
    static MediaInfo Download(long size) => new()
    {
        ProbeVersion = MediaInfo.CurrentProbeVersion, Size = size, Duration = 3600, VideoDuration = 3600, VideoCodec = "h264",
        Width = 1920, Height = 1080, Audio = new() { new AudioTrack { Index = 1, Codec = "aac", Channels = 2, Language = "eng" } },
    };

    /// <summary>A subtitle file next to the video, not seen before.</summary>
    static Sidecar Srt(string video, string lang, string hash) =>
        new(Path.ChangeExtension(video, $".{lang}.srt"), lang, false, false, new FileStamp(10, DateTime.UtcNow), hash);

    /// <summary>What a job's work was given at its start.</summary>
    sealed record Seen(string Name, bool Sweep, bool SubtitlesOnly, bool MayUseAi);

    static string Name(Job job) => Path.GetFileNameWithoutExtension(job.Path);

    /// <summary>
    /// A job's work, ended as the transcoder ends it: converted (ours now) or its subtitles done, complete as
    /// <paramref name="complete"/> says (by default: with its AI). <paramref name="hold"/> runs first.
    /// </summary>
    static Func<Transcoder, Job, CancellationToken, Task> Work(ConcurrentQueue<Seen>? seen = null, Func<Job, bool>? complete = null,
        Func<Job, CancellationToken, Task>? hold = null) => async (_, job, ct) =>
    {
        seen?.Enqueue(new Seen(Name(job), job.Sweep, job.SubtitlesOnly, job.MayUseAi));
        if (hold is not null) await hold(job, ct);
        if (!job.SubtitlesOnly) job.NewMedia = Ours(job.Media!.Size);
        job.SubtitlesComplete = complete?.Invoke(job) ?? job.MayUseAi;
        if (!job.SubtitlesComplete) job.SubtitlesNote = "its Arabic isn't sure yet";
        (job.NewPath, job.State, job.Outcome, job.Status) = (job.Path, JobState.Done, Outcome.Done, "Done");
    };

    /// <param name="room">Spare room on the card for the sweep's lane (by default room now).</param>
    /// <param name="freeSpace">The room on the library's share (by default its own).</param>
    static Engine NewEngine(string dir, AppSettings s, History h, Func<Transcoder, Job, CancellationToken, Task> work,
        Func<bool>? room = null, Func<string, IReadOnlyList<Sidecar>>? sidecars = null, Func<string, long?>? freeSpace = null) => new(s, h)
    {
        LogPath = Path.Combine(dir, "log.txt"), // outside the library, where the scan deletes .txt files as junk
        ResolveEncoder = _ => Task.FromResult<EncoderKind?>(EncoderKind.X265),
        JobWork = work,
        SweepRoom = room ?? (() => true),
        SweepWait = TimeSpan.FromMilliseconds(50),
        FindSidecars = sidecars ?? (_ => Array.Empty<Sidecar>()),
        FreeSpace = freeSpace ?? Tools.FreeSpace,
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

    /// <summary>The library's share going away (a NAS restarting) or coming back.</summary>
    static void Move(string from, string to)
    {
        for (int i = 0; ; i++)
            try { Directory.Move(from, to); return; }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException && i < 50) { Thread.Sleep(100); } // a virus scan's look
    }

    /// <summary>The press started, its library away by its files' turn: they wait for it, the press on.</summary>
    static async Task AwayAtTheirTurn(Engine engine, string lib, Action letGo)
    {
        var run = engine.StartSubtitleSweepAsync();
        await Until(() => engine.SweepProgress.Waiting is not null, "the lane's wait");
        Move(lib, lib + ".away");
        letGo();
        await run.WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Fact]
    public Task AStopWhileTheSweepsFilesAreLookedAt_QueuesNothing() => OneThread.Run(async () =>
    {
        // A whole library on the NAS takes tens of seconds to look at, and "Stop subtitles" (a second press, a double-click)
        // comes meanwhile. Its files were queued and swept anyway, the button reading "Subtitles".
        var (dir, lib, h, s) = NewLibrary("press-stop-look");
        var film = Converted(h, lib, "Film", 200);
        Converted(h, lib, "Known", 100, FileRecord.CheckVersion);
        var (looking, go) = (new ManualResetEventSlim(), new ManualResetEventSlim());
        var seen = new ConcurrentQueue<Seen>();
        using var engine = NewEngine(dir, s, h, Work(seen), sidecars: video =>
        {
            looking.Set();
            go.Wait(TimeSpan.FromSeconds(30));
            return new[] { Srt(video, "ar", "new") }; // one its record doesn't know: swept, if the press were on
        });
        await engine.ScanAsync();
        var run = engine.StartSubtitleSweepAsync();
        await Until(() => looking.IsSet, "the look at its files");
        engine.StopSubtitleSweep();
        go.Set();
        await run.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Empty(seen);
        Assert.All(engine.Jobs, j => Assert.True(j is { State: JobState.Done, Sweep: false, SubtitlesOnly: false }, Name(j)));
        Assert.Equal(0, h.Peek(film)!.SubtitlesChecked);
        Assert.False(s.SubtitleSweep);
        Assert.False(engine.Running);
        var log = LogOf(engine);
        Assert.Contains("Subtitles stopped", log);
        Assert.DoesNotContain("converted file(s) queued", log);
    });

    [Fact]
    public Task AQueueEndingWhileTheSweepsFilesAreLookedAt_DoesntEndThePress() => OneThread.Run(async () =>
    {
        // The last conversion ended during the look: that ended the press ("Subtitles finished: 0 file(s) complete"), and
        // the look's files were then swept with the press off (no line for them, the button reading "Subtitles").
        var (dir, lib, h, s) = NewLibrary("press-end-look");
        ToConvert(h, lib, "Raw", 300);
        var film = Converted(h, lib, "Film", 200);
        Converted(h, lib, "Known", 100, FileRecord.CheckVersion);
        var convert = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var (looking, go) = (new ManualResetEventSlim(), new ManualResetEventSlim());
        var seen = new ConcurrentQueue<Seen>();
        using var engine = NewEngine(dir, s, h, Work(seen, hold: async (j, ct) =>
        {
            if (Name(j) != "Raw") return;
            await convert.Task.WaitAsync(ct);
            throw new InvalidOperationException("damaged");
        }), sidecars: _ =>
        {
            looking.Set();
            go.Wait(TimeSpan.FromSeconds(30));
            return Array.Empty<Sidecar>(); // nothing new: Film is the press's only file
        });
        await engine.ScanAsync();
        var queue = engine.RunAsync();
        await Until(() => seen.Any(x => x.Name == "Raw"), "the conversion");
        var press = engine.StartSubtitleSweepAsync();
        await Until(() => looking.IsSet, "the look at its files");
        convert.SetResult();
        await queue.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.False(engine.Running);
        Assert.True(s.SubtitleSweep); // its files aren't queued yet
        go.Set();
        await press.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(FileRecord.CheckVersion, h.Peek(film)!.SubtitlesChecked);
        Assert.False(s.SubtitleSweep);
        var log = LogOf(engine);
        Assert.Equal(1, log.Split("Subtitles finished: ").Length - 1);
        Assert.Contains("Subtitles finished: 1 file(s) complete", log);
    });

    [Fact]
    public Task ALookThatFindsNothing_AfterTheQueueEndedDuringIt_EndsThePress() => OneThread.Run(async () =>
    {
        // The AI able to answer again looks for what the press still has to do while the last conversion ends: nothing, and
        // the queue's end had left the press's end to the look. It stayed on with nothing to do.
        var (dir, lib, h, s) = NewLibrary("press-end-nothing");
        ToConvert(h, lib, "Raw", 300);
        Converted(h, lib, "Known", 100, FileRecord.CheckVersion);
        var convert = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var (looking, go) = (new ManualResetEventSlim(), new ManualResetEventSlim());
        var seen = new ConcurrentQueue<Seen>();
        using var engine = NewEngine(dir, s, h, Work(seen, hold: async (_, ct) =>
        {
            await convert.Task.WaitAsync(ct);
            throw new InvalidOperationException("damaged"); // kept as it is: nothing joins the press
        }), sidecars: _ =>
        {
            looking.Set();
            go.Wait(TimeSpan.FromSeconds(30));
            return Array.Empty<Sidecar>();
        });
        await engine.ScanAsync();
        var queue = engine.RunAsync();
        await Until(() => seen.Any(x => x.Name == "Raw"), "the conversion");
        s.SubtitleSweep = true; // pressed earlier: what it still has to do is the conversion
        var wake = engine.AiCanWakeAsync();
        await Until(() => looking.IsSet, "the look at its files");
        convert.SetResult();
        await queue.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.True(s.SubtitleSweep);
        go.Set();
        await wake.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.False(s.SubtitleSweep);
        Assert.Contains("Subtitles finished: 0 file(s) complete", LogOf(engine));
    });

    [Fact]
    public Task StopSubtitlesThenSubtitlesAgain_SweepsTheFilesThatWereRunning() => OneThread.Run(async () =>
    {
        // A change of mind, or a double-click on "Stop subtitles": the new press's look passes the running files by (their
        // tools still unwinding), and their stop put them back as done, the biggest files left out of the press.
        var (dir, lib, h, s) = NewLibrary("press-again");
        var files = new[] { Converted(h, lib, "A", 300), Converted(h, lib, "B", 200), Converted(h, lib, "C", 100) };
        var unwound = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int calls = 0;
        var seen = new ConcurrentQueue<Seen>();
        using var engine = NewEngine(dir, s, h, Work(seen, hold: async (_, ct) =>
        {
            if (Interlocked.Increment(ref calls) > 2) return;
            try { await Task.Delay(Timeout.Infinite, ct); }
            finally { await unwound.Task; }
        }));
        await engine.ScanAsync();
        var run = engine.StartSubtitleSweepAsync();
        await Until(() => seen.Count == 2, "two files at once");
        engine.StopSubtitleSweep();
        await engine.StartSubtitleSweepAsync();
        unwound.SetResult();
        await run.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.All(files, f => Assert.Equal(FileRecord.CheckVersion, h.Peek(f)!.SubtitlesChecked));
        Assert.Equal(new[] { "A", "A", "B", "B", "C" }, seen.Select(x => x.Name).OrderBy(n => n));
        Assert.Contains("Subtitles finished: 3 file(s) complete", LogOf(engine));
        Assert.False(s.SubtitleSweep);
    });

    [Fact]
    public Task ALateSubtitleRepairWaitingAtThePress_IsSweptOnceRepaired() => OneThread.Run(async () =>
    {
        // The scan queues the repair of a file whose subtitle blocks sit late before the press looks at its files: the look
        // passes it by (queued already), and the repair's end only put it back as converted.
        var (dir, lib, h, s) = NewLibrary("press-late");
        var film = Converted(h, lib, "Film", 100);
        var seen = new ConcurrentQueue<Seen>();
        using var engine = NewEngine(dir, s, h, Work(seen));
        await engine.ScanAsync();
        var row = engine.Jobs.Single();
        (row.SubtitlesOnly, row.SubtitlesLate, row.State) = (true, true, JobState.Pending); // as the scan queues one whose blocks sit late
        await engine.StartSubtitleSweepAsync();
        Assert.Equal(new[] { (false, false), (true, true) }, seen.Select(x => (x.Sweep, x.MayUseAi))); // its repair, then its sweep
        Assert.Equal(FileRecord.CheckVersion, h.Peek(film)!.SubtitlesChecked);
        Assert.Contains("Subtitles finished: 1 file(s) complete", LogOf(engine));
        Assert.False(s.SubtitleSweep);
    });

    [Fact]
    public Task ASweepsResults_HoldAcrossARestart() => OneThread.Run(async () =>
    {
        // An update's restart in the middle of a press: what it did (not sure, failed, skipped by him) isn't done again, and
        // its end tells the whole press. Before, each was copied from the NAS and asked of the AI again, his skip undone.
        var (dir, lib, h, s) = NewLibrary("press-restart");
        var unsure = Converted(h, lib, "Unsure", 500);
        var broken = Converted(h, lib, "Broken", 400);
        Converted(h, lib, "Skipped", 300);
        var sure = Converted(h, lib, "Sure", 200);
        Converted(h, lib, "Last", 100);
        var first = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var never = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var seen = new ConcurrentQueue<Seen>();
        using (var engine = NewEngine(dir, s, h, Work(seen, complete: j => Name(j) != "Unsure", hold: async (j, ct) =>
               {
                   if (Name(j) is "Unsure" or "Broken") await first.Task.WaitAsync(ct);
                   if (Name(j) == "Broken") throw new InvalidOperationException("its subtitle track can't be read");
                   if (Name(j) == "Last") await never.Task.WaitAsync(ct);
               })))
        {
            await engine.ScanAsync();
            var run = engine.StartSubtitleSweepAsync();
            await Until(() => seen.Count == 2, "Unsure and Broken");
            engine.Skip(engine.Jobs.Where(j => Name(j) == "Skipped"));
            first.SetResult();
            await Until(() => seen.Any(x => x.Name == "Last") && h.Peek(sure)!.SubtitlesChecked == FileRecord.CheckVersion, "Sure done, Last running");
            engine.StopNow(); // an update's --stop-now
            await run.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.True(s.SubtitleSweep);
        }

        var s2 = AppSettings.Load();
        var seen2 = new ConcurrentQueue<Seen>();
        using var again = NewEngine(dir, s2, History.Load(Path.Combine(dir, "h.json")), Work(seen2, complete: j => Name(j) != "Unsure"));
        await again.StartUpAsync(null);
        await Until(() => !again.Running && !s2.SubtitleSweep, "the press's end");
        Assert.Equal(new[] { "Last" }, seen2.Select(x => x.Name));
        var log = LogOf(again);
        Assert.Contains("Subtitles finished: 2 file(s) complete, 3 not (", log);
        Assert.Contains("1: skipped by you", log);
        Assert.Contains(again.NeedsYou, a => a.Key == "sweep:" + unsure); // its notes stand
        Assert.Contains(again.NeedsYou, a => a.Key == "sweep:" + broken);
        Assert.Null(AppSettings.Load().SubtitleSweepResults); // over: nothing carries on

        seen2.Clear();
        await again.StartSubtitleSweepAsync(); // the next press: what wasn't complete is tried again, with no limit
        Assert.Equal(new[] { "Broken", "Skipped", "Unsure" }, seen2.Select(x => x.Name).OrderBy(n => n));
    });

    [Fact]
    public Task ASweepWhoseLibraryIsAwayAtItsTurn_StaysOn_AndIsFinishedOnceItsBack() => OneThread.Run(async () =>
    {
        // The NAS restarting during a press: its files wait for it, and the 10-minute re-check queues them again once it
        // answers. The queue's end ended the press ("Subtitles finished"), the rest of the library left for his next press.
        var (dir, lib, h, s) = NewLibrary("press-nas-away");
        var files = new[] { Converted(h, lib, "A", 200), Converted(h, lib, "B", 100) };
        bool room = false;
        using var engine = NewEngine(dir, s, h, Work(), room: () => room);
        await engine.ScanAsync();
        await AwayAtTheirTurn(engine, lib, () => room = true);
        Assert.True(s.SubtitleSweep);
        Assert.All(engine.Jobs, j => Assert.True(j is { State: JobState.Failed, Outcome: null, Sweep: true, SubtitlesOnly: true }, Name(j)));
        Assert.DoesNotContain("Subtitles finished", LogOf(engine));

        Move(lib + ".away", lib);
        await engine.SweepAsync(); // the 10-minute re-check
        Assert.All(engine.Jobs, j => Assert.True(j is { State: JobState.Pending, Sweep: true }, Name(j)));
        await engine.RunAsync(); // as watch mode's tick runs it
        Assert.All(files, f => Assert.Equal(FileRecord.CheckVersion, h.Peek(f)!.SubtitlesChecked));
        Assert.False(s.SubtitleSweep);
        Assert.Contains("Subtitles finished: 2 file(s) complete", LogOf(engine));
    });

    [Fact]
    public Task ASweepFileWhoseNasCopyBrokeOff_IsDoneAgainInTheSamePress() => OneThread.Run(async () =>
    {
        // Its copy from or to the NAS broke off: it went back as converted, out of the press.
        var (dir, lib, h, s) = NewLibrary("press-copy-broke");
        var film = Converted(h, lib, "Film", 100);
        int tries = 0;
        using var engine = NewEngine(dir, s, h, Work(hold: (_, _) => Interlocked.Increment(ref tries) == 1
            ? Task.FromException(new NetworkCopyException("Copying Film.mkv broke off")) : Task.CompletedTask));
        await engine.ScanAsync();
        await engine.StartSubtitleSweepAsync();
        Assert.True(s.SubtitleSweep); // it waits for its file
        Assert.True(engine.Jobs.Single() is { State: JobState.Failed, Outcome: null, Sweep: true });
        await engine.SweepAsync(); // the 10-minute re-check
        await engine.RunAsync();
        Assert.Equal(2, tries);
        Assert.Equal(FileRecord.CheckVersion, h.Peek(film)!.SubtitlesChecked);
        Assert.False(s.SubtitleSweep);
        Assert.Contains("Subtitles finished: 1 file(s) complete", LogOf(engine));
    });

    [Fact]
    public Task ASweepFileWhoseNasCopyBreaksEveryTime_EndsThePressAfterThreeTries() => OneThread.Run(async () =>
    {
        // A disk failing every read would hold the press forever: after three, the file is left for the next press (told in
        // its end), which gives it three tries of its own.
        var (dir, lib, h, s) = NewLibrary("press-copy-dead");
        var film = Converted(h, lib, "Film", 100);
        int tries = 0;
        using var engine = NewEngine(dir, s, h, Work(hold: (_, _) =>
        {
            Interlocked.Increment(ref tries);
            return Task.FromException(new NetworkCopyException("Copying Film.mkv broke off"));
        }));
        await engine.ScanAsync();
        await engine.StartSubtitleSweepAsync();
        for (int i = 0; i < 2; i++)
        {
            Assert.True(s.SubtitleSweep);
            await engine.SweepAsync();
            await engine.RunAsync();
        }
        Assert.Equal(3, tries);
        Assert.False(s.SubtitleSweep);
        Assert.True(engine.Jobs.Single() is { State: JobState.Done, Sweep: false, SubtitlesOnly: false });
        Assert.Equal(0, h.Peek(film)!.SubtitlesChecked);
        Assert.Contains("Subtitles finished: 0 file(s) complete, 1 not (1: its drive or network failed 3 times), tried again at the next press", LogOf(engine));
        Assert.Equal("Film.mkv: its drive or network failed 3 times; tried again at the next subtitle sweep",
            engine.NeedsYou.Single(a => a.Key == "sweep:" + film).Text);
        Assert.DoesNotContain(engine.NeedsYou, a => a.Key.StartsWith("drive:")); // no "Queue again" for him: the next press does it

        await engine.StartSubtitleSweepAsync();
        Assert.Equal(4, tries);
        Assert.True(s.SubtitleSweep); // its first try of three: it waits for its drive again
        Assert.True(engine.Jobs.Single() is { State: JobState.Failed, Outcome: null, Sweep: true });
        engine.StopSubtitleSweep();
    });

    [Fact]
    public Task ASweepFileWaitingForRoomOnItsShare_HoldsThePress_UntilThereIsRoom() => OneThread.Run(async () =>
    {
        // Its share filled by another program: the press waits for the room, as a conversion does, and a re-check queues it
        // again once there is. The queue's end ended the press, the file left for the next.
        var (dir, lib, h, s) = NewLibrary("press-room");
        var film = Converted(h, lib, "Film", 100);
        long free = 0;
        int tries = 0;
        using var engine = NewEngine(dir, s, h, Work(hold: (j, _) => Interlocked.Increment(ref tries) == 1
            ? Task.FromException(new NoRoomException(Path.GetDirectoryName(j.Path)!, 10L << 30)) : Task.CompletedTask), freeSpace: _ => free);
        await engine.ScanAsync();
        await engine.StartSubtitleSweepAsync();
        Assert.True(s.SubtitleSweep);
        Assert.True(engine.Jobs.Single() is { State: JobState.Failed, Outcome: null, Sweep: true, Room: not null });
        Assert.Equal((0, 1, "waiting for room on " + Path.GetPathRoot(film)), engine.SweepProgress); // the line says why
        await engine.SweepAsync(); // still full
        Assert.True(s.SubtitleSweep);
        Assert.True(engine.Jobs.Single() is { State: JobState.Failed, Sweep: true });
        free = 100L << 30;
        await engine.SweepAsync();
        await engine.RunAsync();
        Assert.Equal(2, tries);
        Assert.Equal(FileRecord.CheckVersion, h.Peek(film)!.SubtitlesChecked);
        Assert.False(s.SubtitleSweep);
        Assert.Contains("Subtitles finished: 1 file(s) complete", LogOf(engine));
    });

    [Fact]
    public Task ASweepFileGoneWhileItsNasWasAway_NoLongerHoldsThePress() => OneThread.Run(async () =>
    {
        // Deleted, or upgraded under a new name, while the NAS was away: once it answers without the file, the press ends.
        var (dir, lib, h, s) = NewLibrary("press-nas-gone");
        Converted(h, lib, "Film", 100);
        bool room = false;
        using var engine = NewEngine(dir, s, h, Work(), room: () => room);
        await engine.ScanAsync();
        await AwayAtTheirTurn(engine, lib, () => room = true);
        Assert.True(s.SubtitleSweep);
        File.Delete(Path.Combine(lib + ".away", "Film", "Film.mkv"));
        Move(lib + ".away", lib);
        await engine.SweepAsync(); // the 10-minute re-check
        Assert.False(s.SubtitleSweep);
        Assert.True(engine.Jobs.Single() is { State: JobState.Done, Sweep: false, SubtitlesOnly: false, Status: "Converted" });
        Assert.Contains("Subtitles finished: 0 file(s) complete", LogOf(engine));
    });

    [Fact]
    public Task SkippingTheFileAPressWaitsFor_EndsThePress() => OneThread.Run(async () =>
    {
        var (dir, lib, h, s) = NewLibrary("press-skip-held");
        Converted(h, lib, "Film", 100);
        bool room = false;
        using var engine = NewEngine(dir, s, h, Work(), room: () => room);
        await engine.ScanAsync();
        await AwayAtTheirTurn(engine, lib, () => room = true);
        Assert.True(s.SubtitleSweep);
        engine.Skip(engine.Jobs);
        Assert.False(s.SubtitleSweep);
        Assert.True(engine.Jobs.Single() is { State: JobState.Done, Sweep: false, SubtitlesOnly: false });
        Assert.Contains("Subtitles finished: 0 file(s) complete, 1 not (1: skipped by you)", LogOf(engine));
        Move(lib + ".away", lib);
    });

    [Fact]
    public Task AStopThenAPressDuringTheScansLook_SweepsTheLibraryAgain() => OneThread.Run(async () =>
    {
        // A press carried on after a restart; while the start's scan looks at its files, "Stop subtitles" and then "Subtitles"
        // (a change of mind, three clicks). The new press leaves its look to the scan's, which was the old press's: it queued
        // nothing, and the press ended at once. The new press's results start over, so a file the old one left not complete
        // (passed by in that look) is the new press's too.
        var (dir, lib, h, s) = NewLibrary("press-scan-again");
        var film = Converted(h, lib, "Film", 200);
        var unsure = Converted(h, lib, "Unsure", 100);
        Converted(h, lib, "Known", 50, FileRecord.CheckVersion);
        (s.SubtitleSweep, s.SubtitleSweepResults) = (true, new() { [unsure] = "its Arabic isn't sure yet" }); // on before the restart
        var (looking, go) = (new ManualResetEventSlim(), new ManualResetEventSlim());
        var seen = new ConcurrentQueue<Seen>();
        using var engine = NewEngine(dir, s, h, Work(seen), sidecars: _ =>
        {
            looking.Set();
            go.Wait(TimeSpan.FromSeconds(30));
            return Array.Empty<Sidecar>();
        });
        var start = engine.StartUpAsync(null);
        await Until(() => looking.IsSet, "the scan's look at the press's files");
        engine.StopSubtitleSweep();
        await engine.StartSubtitleSweepAsync(); // at once: the scan's end queues it
        go.Set();
        await start.WaitAsync(TimeSpan.FromSeconds(10));
        await Until(() => !engine.Running && !s.SubtitleSweep, "the press's end");
        Assert.Equal(new[] { "Film", "Unsure" }, seen.Select(x => x.Name).OrderBy(n => n));
        Assert.All(new[] { film, unsure }, f => Assert.Equal(FileRecord.CheckVersion, h.Peek(f)!.SubtitlesChecked));
        Assert.Contains("Subtitles finished: 2 file(s) complete", LogOf(engine));
    });

    [Fact]
    public Task StopNowWhileThePressLooksAtItsFiles_Holds() => OneThread.Run(async () =>
    {
        // "Stop now" (the menu, the jump list, an update's --stop-now) while the press looks at its files: once the look was
        // over, the press ran the queue anyway, the stopped backlog with it.
        var (dir, lib, h, s) = NewLibrary("press-stopnow-look");
        ToConvert(h, lib, "Raw", 300);
        var film = Converted(h, lib, "Film", 200);
        Converted(h, lib, "Known", 100, FileRecord.CheckVersion);
        var (looking, go) = (new ManualResetEventSlim(), new ManualResetEventSlim());
        var seen = new ConcurrentQueue<Seen>();
        int raws = 0;
        using var engine = NewEngine(dir, s, h, Work(seen, hold: async (j, ct) =>
        {
            if (Name(j) == "Raw" && Interlocked.Increment(ref raws) == 1) await Task.Delay(Timeout.Infinite, ct);
        }), sidecars: _ =>
        {
            looking.Set();
            go.Wait(TimeSpan.FromSeconds(30));
            return Array.Empty<Sidecar>();
        });
        await engine.ScanAsync();
        var queue = engine.RunAsync();
        await Until(() => seen.Any(x => x.Name == "Raw"), "the conversion");
        var press = engine.StartSubtitleSweepAsync();
        await Until(() => looking.IsSet, "the press's look");
        engine.StopNow();
        await queue.WaitAsync(TimeSpan.FromSeconds(10));
        go.Set();
        await press.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(new[] { "Raw" }, seen.Select(x => x.Name));
        Assert.False(engine.Running);
        Assert.True(s.SubtitleSweep); // held, not over: its file waits for Start
        Assert.True(engine.Jobs.Single(j => Name(j) == "Film") is { State: JobState.Pending, Sweep: true });

        engine.CarryOn(); // his Start
        await engine.RunAsync();
        Assert.Equal(FileRecord.CheckVersion, h.Peek(film)!.SubtitlesChecked);
        Assert.Contains("Subtitles finished: 2 file(s) complete", LogOf(engine)); // Film, and Raw once converted
    });

    [Fact]
    public Task ASweepFilesDriveFailures_DontShortenItsConversionsTries() => OneThread.Run(async () =>
    {
        // A sweep file's copy from the NAS broke off (one of the press's three tries), and Radarr grabbed it again under the
        // same name before its next turn: the same row is a conversion now. It failed for good after two drive failures of its own.
        var (dir, lib, h, s) = NewLibrary("press-drive-count");
        var film = Converted(h, lib, "Film", 100);
        using var engine = NewEngine(dir, s, h, Work(hold: (_, _) => Task.FromException(new NetworkCopyException("Copying Film.mkv broke off"))));
        await engine.ScanAsync();
        await engine.StartSubtitleSweepAsync();
        var row = engine.Jobs.Single();
        Assert.True(row is { State: JobState.Failed, Outcome: null, Sweep: true, DriveFailures: 1 }, row.Status);
        await engine.SweepAsync(); // the 10-minute re-check: back for its subtitles
        Assert.True(row is { State: JobState.Pending, Sweep: true }, row.Status);
        File.WriteAllBytes(film, Enumerable.Repeat((byte)8, 150 << 10).ToArray()); // grabbed again: another file
        h.Put(film, new FileRecord { Media = Download(new FileInfo(film).Length) });
        await engine.RunAsync(); // read again at its start, then converted: its first drive failure
        Assert.True(row is { State: JobState.Failed, Outcome: null, Sweep: false, SubtitlesOnly: false }, row.Status);
        await engine.SweepAsync();
        await engine.RunAsync(); // its second
        Assert.True(row is { State: JobState.Failed, Outcome: null, DriveFailures: 2 }, $"{row.Status} ({row.DriveFailures} drive failures)");
        Assert.DoesNotContain(engine.NeedsYou, a => a.Key.StartsWith("drive:"));
    });

    /// <summary>The scan's row for a converted file whose subtitle blocks sit late: queued for their repair before the press.</summary>
    static Job LateRepair(Engine engine)
    {
        var row = engine.Jobs.Single();
        (row.SubtitlesOnly, row.SubtitlesLate, row.State) = (true, true, JobState.Pending);
        return row;
    }

    [Fact]
    public Task ALateRepairCutOffWithItsNasAway_IsHeldForThePress() => OneThread.Run(async () =>
    {
        // A late-subtitle repair queued before the press (its look passes it by), its copy from the NAS cut off as the NAS went
        // away: it went back as converted, and the press ended without the file.
        var (dir, lib, h, s) = NewLibrary("press-late-cut");
        var film = Converted(h, lib, "Film", 100);
        var seen = new ConcurrentQueue<Seen>();
        using var engine = NewEngine(dir, s, h, Work(seen, hold: (j, _) =>
        {
            if (!j.SubtitlesLate) return Task.CompletedTask;
            Move(lib, lib + ".away");
            return Task.FromException(new NetworkCopyException("Copying Film.mkv broke off"));
        }));
        await engine.ScanAsync();
        var row = LateRepair(engine);
        await engine.StartSubtitleSweepAsync();
        Assert.True(s.SubtitleSweep); // it waits for the file's NAS
        Assert.True(row is { State: JobState.Failed, Outcome: null, Sweep: true, SubtitlesLate: false }, row.Status);
        Move(lib + ".away", lib);
        await engine.SweepAsync(); // the 10-minute re-check
        await engine.RunAsync();
        Assert.Equal(new[] { false, true }, seen.Select(x => x.Sweep)); // its repair, then the press's
        Assert.Equal(FileRecord.CheckVersion, h.Peek(film)!.SubtitlesChecked);
        Assert.Contains("Subtitles finished: 1 file(s) complete", LogOf(engine));
    });

    [Fact]
    public Task ALateRepairThatFailsDuringAPress_IsSweptInIt() => OneThread.Run(async () =>
    {
        // Its repair failed on its own (or was stopped): it went back as converted, and the press ended without the file.
        var (dir, lib, h, s) = NewLibrary("press-late-failed");
        var film = Converted(h, lib, "Film", 100);
        var seen = new ConcurrentQueue<Seen>();
        using var engine = NewEngine(dir, s, h, Work(seen, hold: (j, _) => j.SubtitlesLate
            ? Task.FromException(new InvalidOperationException("its subtitle blocks can't be moved")) : Task.CompletedTask));
        await engine.ScanAsync();
        LateRepair(engine);
        await engine.StartSubtitleSweepAsync();
        Assert.Equal(new[] { false, true }, seen.Select(x => x.Sweep)); // its repair, then the press's
        Assert.Equal(1, h.Peek(film)!.PlaceAttempts); // its own failure still counts
        Assert.Equal(FileRecord.CheckVersion, h.Peek(film)!.SubtitlesChecked);
        Assert.Contains("Subtitles finished: 1 file(s) complete", LogOf(engine));
        Assert.False(s.SubtitleSweep);
    });

    [Fact]
    public Task ALateRepairWhoseNasIsAwayAtItsTurn_IsHeldForThePress() => OneThread.Run(async () =>
    {
        // Its NAS away when its turn came: it stayed a repair waiting for the NAS, which the press didn't wait for.
        var (dir, lib, h, s) = NewLibrary("press-late-turn");
        var film = Converted(h, lib, "Film", 100);
        var seen = new ConcurrentQueue<Seen>();
        using var engine = NewEngine(dir, s, h, Work(seen));
        await engine.ScanAsync();
        var row = LateRepair(engine);
        Move(lib, lib + ".away"); // the NAS restarting
        await engine.StartSubtitleSweepAsync();
        Assert.True(s.SubtitleSweep);
        Assert.True(row is { State: JobState.Failed, Outcome: null, Sweep: true, SubtitlesLate: false }, row.Status);
        Move(lib + ".away", lib);
        await engine.SweepAsync();
        await engine.RunAsync();
        Assert.Equal(new[] { true }, seen.Select(x => x.Sweep)); // the press's, its blocks put in place with its subtitles
        Assert.Equal(FileRecord.CheckVersion, h.Peek(film)!.SubtitlesChecked);
        Assert.Contains("Subtitles finished: 1 file(s) complete", LogOf(engine));
    });

    /// <summary>The 10-minute re-check and watch mode's ticks, run by hand: no timer, files settled at once.</summary>
    static async Task BackFromTheNas(Engine engine, AppSettings s)
    {
        s.WatchMode = true;
        await engine.SweepAsync(); // the NAS answers: its files arrive
        Assert.True(s.SubtitleSweep); // not listed yet
        await engine.WatchTickAsync(); // still settling
        await engine.WatchTickAsync(); // listed
    }

    [Fact]
    public Task APressCarriedOnWithItsNasAwayAtTheStart_WaitsForIt_AndFinishesOnceItsBack() => OneThread.Run(async () =>
    {
        // A power cut, the PC up before the NAS: the start's scan lists none of the press's files, and its end ended the press,
        // the rest of the library left for his next press. Once the NAS answers, the re-check finds its files as arrivals, and
        // the press takes the ones it hasn't done once they're listed.
        var (dir, lib, h, s) = NewLibrary("press-start-away");
        var a = Converted(h, lib, "A", 200);
        var b = Converted(h, lib, "B", 100);
        (s.SubtitleSweep, s.SubtitleSweepResults) = (true, new() { [a] = null }); // A done in this press before the restart
        Move(lib, lib + ".away");
        var settle = Engine.Settle;
        Engine.Settle = TimeSpan.Zero;
        try
        {
            var seen = new ConcurrentQueue<Seen>();
            using var engine = NewEngine(dir, s, h, Work(seen));
            await engine.StartUpAsync(null);
            Assert.True(s.SubtitleSweep);
            Assert.Equal((1, 1, "waiting for " + lib), engine.SweepProgress); // the line says why
            Move(lib + ".away", lib);
            await BackFromTheNas(engine, s);
            await Until(() => !engine.Running && !s.SubtitleSweep, "the press's end");
            Assert.Equal(new[] { "B" }, seen.Select(x => x.Name));
            Assert.Equal(FileRecord.CheckVersion, h.Peek(b)!.SubtitlesChecked);
            Assert.Contains("Subtitles finished: 2 file(s) complete", LogOf(engine));
        }
        finally { Engine.Settle = settle; }
    });

    [Fact]
    public Task APressWhoseNasCameBackWithNothingLeftForIt_EndsOnceItsFilesAreListed() => OneThread.Run(async () =>
    {
        // Its files back from the NAS were all done before the restart: nothing runs once they're listed, and the press stayed
        // on until a re-check ten minutes later.
        var (dir, lib, h, s) = NewLibrary("press-start-away-done");
        var a = Converted(h, lib, "A", 200);
        (s.SubtitleSweep, s.SubtitleSweepResults) = (true, new() { [a] = null });
        Move(lib, lib + ".away");
        var settle = Engine.Settle;
        Engine.Settle = TimeSpan.Zero;
        try
        {
            using var engine = NewEngine(dir, s, h, Work());
            await engine.StartUpAsync(null);
            Move(lib + ".away", lib);
            await BackFromTheNas(engine, s);
            Assert.False(s.SubtitleSweep);
            Assert.Contains("Subtitles finished: 1 file(s) complete", LogOf(engine));
        }
        finally { Engine.Settle = settle; }
    });

    [Fact]
    public Task APressWaitingForItsNas_SaysSoOnItsLine() => OneThread.Run(async () =>
    {
        // Its files held for their NAS: the line read "Subtitles: starting…" (none counted, nothing waited for).
        var (dir, lib, h, s) = NewLibrary("press-nas-line");
        Converted(h, lib, "A", 200);
        Converted(h, lib, "B", 100);
        bool room = false;
        using var engine = NewEngine(dir, s, h, Work(), room: () => room);
        await engine.ScanAsync();
        await AwayAtTheirTurn(engine, lib, () => room = true);
        var line = engine.SweepProgress;
        Move(lib + ".away", lib);
        Assert.Equal((0, 2, "waiting for " + lib), line);
    });
}
