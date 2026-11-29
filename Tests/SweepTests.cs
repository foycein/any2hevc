using System.Collections.Concurrent;
using Any2Hevc.Ai;
using Any2Hevc.Subs;
using Xunit;

namespace Any2Hevc.Tests;

/// <summary>
/// The Subtitles button's sweep, "AI for new files", and which jobs may use the AI: the engine's rules around each job, its
/// work faked (no encode, no AI, no tool), the engine's own code on one thread as on the app's window.
/// </summary>
[Collection("ffmpeg")] // Staging's gates and the settings file are the whole process's
public class SweepTests
{
    public SweepTests() => TestEnv.Init();

    /// <summary>An AI that answers at once, or can't for now (a failed wake); it counts its guesses, looks and advice.</summary>
    sealed class FakeAi : IAdvisor
    {
        public volatile bool Awake = true;
        public int Guesses, Looks, Advised;
        public bool Ready => Awake;
        public Task<ContentTune?> TuneAsync(IReadOnlyList<byte[]> frames, MediaInfo m, CancellationToken ct) => Task.FromResult<ContentTune?>(null);
        public Task<VisualVerdict?> VisualCheckAsync(IReadOnlyList<byte[]> pairs, CancellationToken ct) => Task.FromResult<VisualVerdict?>(null);
        public Task<VisualVerdict?> LookAgainAsync(IReadOnlyList<byte[]> pairs, CancellationToken ct)
        {
            Interlocked.Increment(ref Looks);
            return Task.FromResult<VisualVerdict?>(null);
        }
        public Task<FailureFix?> AdviseAsync(string error, MediaInfo m, string file, string logTail, CancellationToken ct)
        {
            Interlocked.Increment(ref Advised);
            return Task.FromResult<FailureFix?>(null);
        }
        public Task<(string Language, double Confidence)?> GuessOriginalLanguageAsync(string file, IEnumerable<string> audioTracks, CancellationToken ct)
        {
            Interlocked.Increment(ref Guesses);
            return Task.FromResult<(string, double)?>(("eng", 0.95));
        }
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

    /// <summary>A download still to convert, with these audio languages.</summary>
    static MediaInfo Download(long size, string[] audio) => new()
    {
        ProbeVersion = MediaInfo.CurrentProbeVersion, Size = size, Duration = 3600, VideoDuration = 3600, VideoCodec = "h264",
        Width = 1920, Height = 1080, Audio = audio.Select((l, i) => new AudioTrack { Index = i + 1, Codec = "aac", Channels = 2, Language = l }).ToList(),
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
    static string Converted(History h, string lib, string name, int kb, int checkedAt = 0, string ext = ".mkv")
    {
        var path = Fake(lib, name + ext, kb);
        long size = new FileInfo(path).Length;
        h.Put(path, new FileRecord
        {
            Media = Ours(size), Outcome = Outcome.Done, Note = "Converted", OriginalSize = 2 * size, NewSize = size,
            FinishedUtc = DateTime.UtcNow, Seconds = 100, SubtitlesInPlace = true, SubtitlesChecked = checkedAt,
        });
        return path;
    }

    /// <summary>A real video in a folder of its own (the probe reads it); ours, if <paramref name="ours"/>. Made off the
    /// window's thread: the builder blocks on ffmpeg, whose end would be posted to that thread.</summary>
    static Task<string> Clip(string dir, string lib, string name, double seconds = 8, bool ours = false) => Task.Run(() =>
    {
        var b = new MediaBuilder(dir).Seconds(seconds).SmallVideo().Audio("aac", 2, "eng");
        if (ours) b.Meta(MediaInfo.OurTag, $"CQ 24, rules {Transcoder.RulesVersion}");
        var clip = b.Build($"clips/{Guid.NewGuid():N}.mkv");
        var to = Path.Combine(lib, name, name + ".mkv");
        Directory.CreateDirectory(Path.GetDirectoryName(to)!);
        File.Move(clip, to, overwrite: true);
        return to;
    });

    /// <summary>A file still to convert; <paramref name="isNew"/>: found after the library was first read.</summary>
    static string ToConvert(History h, string lib, string name, int kb, bool isNew = false, params string[] audio)
    {
        var path = Fake(lib, name + ".mkv", kb);
        h.Put(path, new FileRecord { Media = Download(new FileInfo(path).Length, audio), New = isNew });
        return path;
    }

    /// <summary>What a job's work was given at its start.</summary>
    sealed record Seen(string Name, bool Sweep, bool SubtitlesOnly, bool MayUseAi, bool Urgent, bool SpareOnly, IAdvisor? Advisor,
        bool HasClient, bool HasSpeech, string? OriginalLanguage, string? OsHash);

    static string Name(Job job) => Path.GetFileNameWithoutExtension(job.Path);

    /// <summary>
    /// A job's work, ended as the transcoder ends it: converted (ours now, its original's hash kept) or its subtitles done,
    /// complete as <paramref name="complete"/> says (by default: with its AI). <paramref name="hold"/> runs first.
    /// </summary>
    static Func<Transcoder, Job, CancellationToken, Task> Work(ConcurrentQueue<Seen>? seen = null, Func<Job, bool>? complete = null,
        Func<Job, CancellationToken, Task>? hold = null) => async (t, job, ct) =>
    {
        seen?.Enqueue(new Seen(Name(job), job.Sweep, job.SubtitlesOnly, job.MayUseAi, AiHost.Urgent, VramGate.SpareOnly, t.Advisor,
            t.SubTools?.Ai is not null, t.SubTools?.Speech is not null, job.OriginalLanguage, job.OsHash));
        if (hold is not null) await hold(job, ct);
        if (!job.SubtitlesOnly) (job.NewMedia, job.OsHash) = (Ours(job.Media!.Size), "os:" + Name(job));
        else job.OsHash = null; // one found no hash of its own: its record keeps the original's
        job.SubtitlesComplete = complete?.Invoke(job) ?? job.MayUseAi;
        if (!job.SubtitlesComplete) job.SubtitlesNote = "its Arabic isn't sure yet";
        (job.NewPath, job.State, job.Outcome, job.Status) = (job.Path, JobState.Done, Outcome.Done, "Done");
    };

    static Task Fail(string message) => Task.FromException(new InvalidOperationException(message));

    /// <param name="byTheAi">The lane looks at the AI itself, as in the app (else <paramref name="room"/>, by default room now).</param>
    static Engine NewEngine(string dir, AppSettings s, History h, Func<Transcoder, Job, CancellationToken, Task> work,
        Func<bool>? room = null, bool byTheAi = false, Func<string, IReadOnlyList<Sidecar>>? sidecars = null) => new(s, h)
    {
        LogPath = Path.Combine(dir, "log.txt"), // outside the library, where the scan deletes .txt files as junk
        ResolveEncoder = _ => Task.FromResult<EncoderKind?>(EncoderKind.X265),
        JobWork = work,
        SweepRoom = byTheAi ? null : room ?? (() => true),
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

    [Fact]
    public Task TheSweep_TakesOurConvertedMkvsNotCheckedYet_TheBiggestFirst() => OneThread.Run(async () =>
    {
        // Not one checked already, an MP4 (its subtitles go inside an MKV), an untouched source (written to an output folder)
        // or one changed since its record (the scan reads it first).
        var (dir, lib, h, s) = NewLibrary("sweep-pick");
        var small = Converted(h, lib, "Small", 100);
        var big = Converted(h, lib, "Big", 300);
        Converted(h, lib, "Checked", 400, FileRecord.CheckVersion);
        Converted(h, lib, "Clip", 500, ext: ".mp4");
        h.Peek(Converted(h, lib, "Theirs", 600))!.Media!.EncodedByUs = false;
        var changed = Converted(h, lib, "Changed", 700);
        var taken = new List<string>();
        using var engine = NewEngine(dir, s, h, Work());
        engine.JobChanged += j => { if (j.Status == "Starting…") taken.Add(Name(j)); };
        await engine.ScanAsync();
        File.AppendAllText(changed, "x");
        Assert.Equal(2, engine.QueueSweep());
        Assert.Equal(new[] { "Big", "Small" }, engine.Jobs.Where(j => j.State == JobState.Pending).Select(Name).OrderBy(n => n));
        Assert.All(engine.Jobs.Where(j => j.State == JobState.Pending), j => Assert.True(j is { Sweep: true, SubtitlesOnly: true, Arrived: false }));
        await engine.RunAsync();
        Assert.Equal(new[] { "Big", "Small" }, taken);
        Assert.All(new[] { small, big }, f => Assert.Equal(FileRecord.CheckVersion, h.Peek(f)!.SubtitlesChecked));
    });

    [Fact]
    public Task ASweepFile_CompleteIsRecordedAsChecked_OneNotIsToldAndTriedAgainAtTheNextPress() => OneThread.Run(async () =>
    {
        // No try limit: a file given up on before (three failures) is swept too, and a failure of its own uses no try.
        var (dir, lib, h, s) = NewLibrary("sweep-result");
        var sure = Converted(h, lib, "Sure", 300);
        var broken = Converted(h, lib, "Broken", 200);
        var unsure = Converted(h, lib, "Unsure", 100);
        h.Peek(unsure)!.SubtitleAttempts = 3;
        h.Peek(unsure)!.Media!.Audio = new() // its dubs still undecided: a subtitle job outside the sweep would count a try
        {
            new AudioTrack { Index = 1, Codec = "aac", Channels = 2, Language = "eng" },
            new AudioTrack { Index = 2, Codec = "aac", Channels = 2, Language = "jpn" },
        };
        bool later = false;
        var seen = new ConcurrentQueue<Seen>();
        using var engine = NewEngine(dir, s, h, Work(seen, complete: j => later || Name(j) != "Unsure",
            hold: (j, _) => Name(j) == "Broken" && !later ? Fail("its subtitle track can't be read") : Task.CompletedTask));
        await engine.ScanAsync();
        await engine.StartSubtitleSweepAsync();

        Assert.Equal(FileRecord.CheckVersion, h.Peek(sure)!.SubtitlesChecked);
        Assert.Equal(2 * h.Peek(sure)!.NewSize, h.Peek(sure)!.OriginalSize); // its conversion's numbers kept
        Assert.All(new[] { broken, unsure }, f => Assert.True(h.Peek(f) is { SubtitlesChecked: 0, Outcome: Outcome.Done }));
        Assert.Equal(0, h.Peek(broken)!.SubtitleAttempts);
        Assert.Equal(3, h.Peek(unsure)!.SubtitleAttempts);
        Assert.Equal("Unsure.mkv: its Arabic isn't sure yet; tried again at the next subtitle sweep", engine.NeedsYou.Single(a => a.Key == "sweep:" + unsure).Text);
        Assert.Equal("Broken.mkv: its subtitle track can't be read; tried again at the next subtitle sweep", engine.NeedsYou.Single(a => a.Key == "sweep:" + broken).Text);
        Assert.False(s.SubtitleSweep); // ended by itself
        var log = LogOf(engine);
        Assert.Contains("Subtitles finished: 1 file(s) complete, 2 not (", log);
        Assert.Contains("1: its Arabic isn't sure yet", log);
        Assert.Contains("1: its subtitle track can't be read", log);
        Assert.Contains("), tried again at the next press", log);
        Assert.All(engine.Jobs, j => Assert.Equal(JobState.Done, j.State));
        Assert.Equal(0, engine.QueueSweep()); // not again in this press

        later = true;
        seen.Clear();
        await engine.StartSubtitleSweepAsync();
        Assert.Equal(new[] { "Broken", "Unsure" }, seen.Select(x => x.Name).OrderBy(n => n));
        Assert.All(new[] { broken, unsure }, f => Assert.Equal(FileRecord.CheckVersion, h.Peek(f)!.SubtitlesChecked));
        Assert.DoesNotContain(engine.NeedsYou, a => a.Key.StartsWith("sweep:"));
    });

    [Fact]
    public Task ASweepStillOn_CarriesOnAfterARestart_AndEndsByItself() => OneThread.Run(async () =>
    {
        var (dir, lib, h, s) = NewLibrary("sweep-restart");
        var film = Converted(h, lib, "Film", 100);
        s.SubtitleSweep = true; // pressed before the app was closed
        using var engine = NewEngine(dir, s, h, Work());
        await engine.StartUpAsync(null);
        await Until(() => !engine.Running && !s.SubtitleSweep, "the sweep's end");
        Assert.Equal(FileRecord.CheckVersion, h.Peek(film)!.SubtitlesChecked);
        Assert.Contains("Subtitles finished: 1 file(s) complete", LogOf(engine));
        Assert.False(AppSettings.Load().SubtitleSweep); // saved: the next start doesn't sweep again
    });

    [Fact]
    public Task TheAiAbleToAnswerAgain_QueuesWhatASweepThatsOnStillHasToDo() => OneThread.Run(async () =>
    {
        // A file whose drive was away at its turn went back as it was: the next queueing point while the sweep is on takes it.
        var (dir, lib, h, s) = NewLibrary("sweep-wake");
        var film = Converted(h, lib, "Film", 100);
        using var engine = NewEngine(dir, s, h, Work());
        await engine.ScanAsync();
        s.SubtitleSweep = true;
        await engine.AiCanWakeAsync();
        await Until(() => !engine.Running && !s.SubtitleSweep, "the sweep's end");
        Assert.Equal(FileRecord.CheckVersion, h.Peek(film)!.SubtitlesChecked);
    });

    [Fact]
    public Task TheSweepsLane_TakesNoFileUntilItsAiHasSpareRoom() => OneThread.Run(async () =>
    {
        // No film is copied from the NAS to wait there: a file is taken only once its AI can answer beside the conversions.
        var (dir, lib, h, s) = NewLibrary("sweep-room");
        var film = Converted(h, lib, "Film", 100);
        bool room = false;
        var seen = new ConcurrentQueue<Seen>();
        using var engine = NewEngine(dir, s, h, Work(seen), room: () => room);
        await engine.ScanAsync();
        var run = engine.StartSubtitleSweepAsync();
        await Until(() => engine.SweepProgress.Waiting is not null, "the lane's wait");
        Assert.Equal((0, 1, "waiting for spare room on the card"), engine.SweepProgress);
        await Task.Delay(300); // several of its looks
        Assert.Empty(seen);
        Assert.Equal(JobState.Pending, engine.Jobs.Single().State);
        room = true;
        await run.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Single(seen);
        Assert.Equal(FileRecord.CheckVersion, h.Peek(film)!.SubtitlesChecked);
    });

    [Fact]
    public Task TheSweepsLane_WaitsForTheAi_AndTakesItsFileOnceItCanAnswer() => OneThread.Run(async () =>
    {
        var (dir, lib, h, s) = NewLibrary("sweep-ai");
        var film = Converted(h, lib, "Film", 100);
        int taken = 0;
        using var engine = NewEngine(dir, s, h, Work(), byTheAi: true);
        engine.Advisor = null; // still starting
        engine.JobChanged += j => { if (j.Status == "Starting…") taken++; };
        await engine.ScanAsync();
        var run = engine.StartSubtitleSweepAsync();
        await Until(() => engine.SweepProgress.Waiting == "waiting for the AI", "the lane's wait");
        await Task.Delay(300);
        Assert.Equal(0, taken); // not taken to wait inside its job
        engine.Advisor = new FakeAi();
        await run.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(1, taken);
        Assert.Equal(FileRecord.CheckVersion, h.Peek(film)!.SubtitlesChecked);
    });

    [Fact]
    public Task ASweepFileWhoseAiCantAnswerAtItsStart_WaitsInTheLane_WithNoTryUsed() => OneThread.Run(async () =>
    {
        // Its AI gone between the lane's look and its start (a wake failed meanwhile): back in the lane, not done for this press.
        var (dir, lib, h, s) = NewLibrary("sweep-ai-gone");
        var film = Converted(h, lib, "Film", 100);
        using var engine = NewEngine(dir, s, h, Work());
        engine.Advisor = null;
        await engine.ScanAsync();
        var run = engine.StartSubtitleSweepAsync();
        await Until(() => LogOf(engine).Contains("its subtitles wait for the AI"), "its wait");
        Assert.True(engine.Jobs.Single() is { Sweep: true, SubtitlesOnly: true });
        engine.Advisor = new FakeAi();
        await run.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.True(h.Peek(film) is { SubtitlesChecked: FileRecord.CheckVersion, SubtitleAttempts: 0 });
    });

    [Fact]
    public Task ASweepFileAwayAtItsTurn_IsLeftForTheNextPress() => OneThread.Run(async () =>
    {
        // Its drive unplugged: the sweep's end puts its row back as the converted file, not a subtitle job a re-check revives.
        var (dir, lib, h, s) = NewLibrary("sweep-away");
        var film = Converted(h, lib, "Film", 100);
        bool room = false;
        using var engine = NewEngine(dir, s, h, Work(), room: () => room);
        await engine.ScanAsync();
        var run = engine.StartSubtitleSweepAsync();
        await Until(() => engine.SweepProgress.Waiting is not null, "the lane's wait");
        File.Move(film, film + ".away");
        room = true;
        await run.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.False(s.SubtitleSweep);
        Assert.True(engine.Jobs.Single() is { State: JobState.Done, Sweep: false, SubtitlesOnly: false, Status: "Converted" });
        File.Move(film + ".away", film);
        Assert.Equal(1, engine.QueueSweep()); // the next press takes it
    });

    [Fact]
    public Task StoppingTheSweep_LeavesItsFilesAsTheyAre_WithNoTryUsed() => OneThread.Run(async () =>
    {
        var (dir, lib, h, s) = NewLibrary("sweep-stop");
        var files = new[] { Converted(h, lib, "A", 300), Converted(h, lib, "B", 200), Converted(h, lib, "C", 100) };
        var seen = new ConcurrentQueue<Seen>();
        using var engine = NewEngine(dir, s, h, Work(seen, hold: (_, ct) => Task.Delay(Timeout.Infinite, ct)));
        await engine.ScanAsync();
        var run = engine.StartSubtitleSweepAsync();
        await Until(() => seen.Count == 2, "two files at once");
        engine.StopSubtitleSweep();
        await run.WaitAsync(TimeSpan.FromSeconds(10)); // the running ones stopped too
        Assert.All(engine.Jobs, j => Assert.True(j is { State: JobState.Done, Outcome: Outcome.Done, SubtitlesOnly: false, Sweep: false }, Name(j)));
        Assert.All(files, f => Assert.True(h.Peek(f) is { SubtitleAttempts: 0, SubtitlesChecked: 0, Outcome: Outcome.Done }));
        Assert.DoesNotContain(engine.NeedsYou, a => a.Key.StartsWith("sweep:"));
        Assert.False(s.SubtitleSweep);
        Assert.Contains("Subtitles stopped: 1 file(s) left as they are", LogOf(engine));
        Assert.Equal(3, engine.QueueSweep()); // all three at the next press
    });

    [Fact]
    public Task APause_AndStopAfterTheCurrentFiles_HoldTheSweepsLane() => OneThread.Run(async () =>
    {
        var (dir, lib, h, s) = NewLibrary("sweep-hold");
        foreach (var (name, kb) in new[] { ("A", 500), ("B", 400), ("C", 300), ("D", 200), ("E", 100) }) Converted(h, lib, name, kb);
        var gates = new ConcurrentDictionary<string, TaskCompletionSource>();
        TaskCompletionSource Gate(string name) => gates.GetOrAdd(name, _ => new(TaskCreationOptions.RunContinuationsAsynchronously));
        var seen = new ConcurrentQueue<Seen>();
        using var engine = NewEngine(dir, s, h, Work(seen, hold: (j, ct) => Gate(Name(j)).Task.WaitAsync(ct)));
        await engine.ScanAsync();
        var run = engine.StartSubtitleSweepAsync();
        await Until(() => seen.Count == 2, "two files at once, beside \"Files at once\"");
        engine.Pause();
        Gate("A").SetResult();
        Gate("B").SetResult();
        await Until(() => engine.Jobs.Count(j => j is { State: JobState.Done, Sweep: false }) == 2, "A and B done");
        await Task.Delay(300); // a few of the lane's looks
        Assert.Equal(2, seen.Count); // nothing new while paused

        engine.Resume();
        await Until(() => seen.Count == 4, "C and D once resumed");
        engine.RequestStopAfterCurrent();
        Gate("C").SetResult();
        Gate("D").SetResult();
        await run.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(4, seen.Count);
        Assert.True(engine.Jobs.Single(j => Name(j) == "E") is { State: JobState.Pending, Sweep: true });
        Assert.True(s.SubtitleSweep); // not its end: the next start carries on
        Gate("E").SetResult();
        await engine.RunAsync();
        Assert.Equal(5, seen.Count);
        Assert.False(s.SubtitleSweep);
    });

    [Fact]
    public Task AStop_KeepsTheSweepsFilesQueued_ForTheNextStart() => OneThread.Run(async () =>
    {
        // An update's restart (--stop-now): the files it cut off carry on with the sweep, with no try used and no note.
        var (dir, lib, h, s) = NewLibrary("sweep-stopnow");
        var files = new[] { Converted(h, lib, "A", 200), Converted(h, lib, "B", 100) };
        var go = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var seen = new ConcurrentQueue<Seen>();
        using var engine = NewEngine(dir, s, h, Work(seen, hold: (_, ct) => go.Task.WaitAsync(ct)));
        await engine.ScanAsync();
        var run = engine.StartSubtitleSweepAsync();
        await Until(() => seen.Count == 2, "both files");
        engine.StopNow();
        await run.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.All(engine.Jobs, j => Assert.True(j is { State: JobState.Pending, Sweep: true, SubtitlesOnly: true }, Name(j)));
        Assert.True(s.SubtitleSweep);
        Assert.DoesNotContain(engine.NeedsYou, a => a.Key.StartsWith("sweep:"));
        Assert.All(files, f => Assert.Equal(0, h.Peek(f)!.SubtitleAttempts));
        go.SetResult();
        await engine.RunAsync();
        Assert.All(files, f => Assert.Equal(FileRecord.CheckVersion, h.Peek(f)!.SubtitlesChecked));
        Assert.False(s.SubtitleSweep);
    });

    [Fact]
    public Task ASweepFileQueued_IsNoFileToConvert_AndSkipPutsItBackAsConverted() => OneThread.Run(async () =>
    {
        var (dir, lib, h, s) = NewLibrary("sweep-skip");
        var film = Converted(h, lib, "Film", 200);
        Converted(h, lib, "Other", 100);
        using var engine = NewEngine(dir, s, h, Work());
        await engine.ScanAsync();
        Assert.Equal(2, engine.QueueSweep());
        var totals = engine.GetTotals(); // files left and time left: a converted file's subtitles are no file to convert
        Assert.Equal((0, 0L), (totals.Pending, totals.PendingBytes));
        Assert.Null(totals.TimeLeft);

        var row = engine.Jobs.Single(j => j.Path == film);
        engine.Skip(new[] { row });
        Assert.True(row is { State: JobState.Done, Outcome: Outcome.Done, SubtitlesOnly: false, Sweep: false, Status: "Converted" });
        Assert.Equal(Outcome.Done, h.Peek(film)!.Outcome); // not "skipped by you" over the converted file
        Assert.Equal(0, engine.QueueSweep()); // not again in this press
    });

    [Fact]
    public Task NewFiles_AreThoseFoundAfterTheLibraryWasFirstRead_NotOursOrAProbeBump() => OneThread.Run(async () =>
    {
        var (dir0, lib0, h0, s0) = NewLibrary("sweep-new-install");
        using (var install = NewEngine(dir0, s0, h0, Work()))
        {
            var early = await Clip(dir0, lib0, "Early");
            await install.AddArrivalAsync(early); // watch mode's, before a fresh install's library was read: the backlog too
            Assert.False(h0.Peek(early)!.New);
        }

        var (dir, lib, h, s) = NewLibrary("sweep-new");
        Task<string> Into(string name, double seconds = 8, bool ours = false) => Clip(dir, lib, name, seconds, ours);
        var first = await Into("First", 61);
        var seen = new ConcurrentQueue<Seen>();
        using var engine = NewEngine(dir, s, h, Work(seen));
        await engine.ScanAsync();
        Assert.False(h.Peek(first)!.New); // a fresh install's first read is the backlog

        var later = await Into("Later"); // arrived while the app was closed
        var ours = await Into("Ours", ours: true);
        h.Peek(first)!.Media!.ProbeVersion--; // read again by a newer probe: the same file
        await engine.ScanAsync();
        Assert.True(h.Peek(later)!.New);
        Assert.False(h.Peek(ours)!.New);
        Assert.False(h.Peek(first)!.New);

        // Sonarr/Radarr upgrades: found by a scan, or by the queue as it reaches the file.
        await Into("Ours", 9);
        await engine.ScanAsync();
        Assert.True(h.Peek(ours)!.New);
        await Into("First", 62); // a minute or more: converted
        await engine.RunAsync();
        Assert.True(seen.Single(x => x.Name == "First").MayUseAi); // read again at its turn: new, its AI with it

        var arrived = await Into("Arrived"); // watch mode's
        await engine.AddArrivalAsync(arrived);
        Assert.True(h.Peek(arrived)!.New);
        var moved = await Into("Moved", ours: true); // one of ours under a new name (Radarr renamed its folder)
        await engine.AddArrivalAsync(moved);
        Assert.False(h.Peek(moved)!.New);
    });

    [Fact]
    public Task OnlyNewFilesAndTheSweep_MayUseTheAi_ANewOneAtOnce_TheSweepInSpareRoom() => OneThread.Run(async () =>
    {
        // Converted one at a time, the new files first, then the biggest; "AI for new files" turned off as Fresh starts, read at
        // each job's start.
        var (dir, lib, h, s) = NewLibrary("sweep-ai-rules");
        var fresh = ToConvert(h, lib, "Fresh", 500, isNew: true, "eng", "jpn");
        ToConvert(h, lib, "Backlog", 400, isNew: false, "eng", "jpn");
        ToConvert(h, lib, "Later", 300, isNew: true);
        var damaged = ToConvert(h, lib, "Damaged", 200);
        h.Peek(damaged)!.LookAgain = true; // the AI saw damage in an earlier try
        Converted(h, lib, "Done", 100);
        var ai = new FakeAi();
        var seen = new ConcurrentQueue<Seen>();
        using var engine = NewEngine(dir, s, h, Work(seen, hold: (j, _) =>
        {
            if (Name(j) == "Fresh") s.AiForNewFiles = false;
            return Task.CompletedTask;
        }));
        engine.Advisor = ai;
        engine.SubtitleTools = () => new SubtitleTools
        {
            Ai = new AiClient("http://127.0.0.1:9", "k"), Speech = new Speech(dir, new AiHost(dir, _ => { }), _ => { }),
            Glossaries = new Glossaries(Path.Combine(dir, "g")),
        };
        await engine.ScanAsync();
        await engine.RunAsync();
        var by = seen.ToDictionary(x => x.Name);
        Assert.True(by["Fresh"] is { MayUseAi: true, Urgent: true, SpareOnly: false, HasClient: true, HasSpeech: true, OriginalLanguage: "eng" });
        Assert.Same(ai, by["Fresh"].Advisor);
        Assert.False(h.Peek(fresh)!.New); // converted with its AI: no longer new
        // The backlog: no AI, no speech, no language guess.
        Assert.True(by["Backlog"] is { MayUseAi: false, Urgent: false, SpareOnly: false, Advisor: null, HasClient: false, HasSpeech: false, OriginalLanguage: null });
        Assert.Equal(1, ai.Guesses);
        Assert.True(by["Later"] is { MayUseAi: false, Advisor: null, HasClient: false });
        // Only the look at what the AI saw damage in.
        Assert.True(by["Damaged"] is { MayUseAi: false, HasClient: false, Advisor: { Ready: false } });
        Assert.NotSame(ai, by["Damaged"].Advisor);
        await by["Damaged"].Advisor!.LookAgainAsync(Array.Empty<byte[]>(), default);
        Assert.Equal(1, ai.Looks);

        seen.Clear();
        await engine.StartSubtitleSweepAsync();
        Assert.Equal(new[] { "Backlog", "Damaged", "Done", "Later" }, seen.Select(x => x.Name).OrderBy(n => n));
        Assert.All(seen, x => Assert.True(x is { Sweep: true, MayUseAi: true, Urgent: false, SpareOnly: true, HasClient: true, HasSpeech: true }, x.Name));
        Assert.All(seen, x => Assert.Same(ai, x.Advisor));
    });

    [Fact]
    public Task ANewFile_StaysNewThroughAFailureAndItsRetry() => OneThread.Run(async () =>
    {
        var (dir, lib, h, s) = NewLibrary("sweep-new-kept");
        var fine = ToConvert(h, lib, "Fine", 300, isNew: true);
        var broken = ToConvert(h, lib, "Broken", 200, isNew: true);
        ToConvert(h, lib, "Old", 100);
        var ai = new FakeAi();
        using var engine = NewEngine(dir, s, h, Work(hold: (j, _) => Name(j) is "Broken" or "Old" ? Fail("damaged") : Task.CompletedTask));
        engine.Advisor = ai;
        await engine.ScanAsync();
        await engine.RunAsync();
        Assert.False(h.Peek(fine)!.New);
        Assert.True(h.Peek(broken) is { New: true, Outcome: Outcome.Failed }); // tried again with its AI
        Assert.Equal(1, ai.Advised); // Broken's failure: the backlog's isn't sent to the AI
        engine.Retry(engine.Jobs.Where(j => j.Path == broken));
        Assert.True(h.Peek(broken)!.New);
    });

    [Fact]
    public Task ANewFileConvertedWithoutItsAi_IsQueuedAgainOnceTheAiCanWake() => OneThread.Run(async () =>
    {
        var (dir, lib, h, s) = NewLibrary("sweep-owed");
        var film = ToConvert(h, lib, "Film", 100, isNew: true);
        var ai = new FakeAi { Awake = false }; // a wake failed: it can't answer for now
        bool made = false;
        var seen = new ConcurrentQueue<Seen>();
        using var engine = NewEngine(dir, s, h, Work(seen, complete: _ => made));
        engine.Advisor = ai;
        await engine.ScanAsync();
        await engine.RunAsync();
        Assert.True(h.Peek(film)!.New); // its subtitles are still owed
        s.AiForNewFiles = false;
        Assert.Equal(0, engine.QueueOwed()); // turned off since: the sweep does it
        s.AiForNewFiles = true;
        h.Peek(film)!.SubtitleAttempts = 3;
        Assert.Equal(0, engine.QueueOwed()); // given up on after three failures of its own
        h.Peek(film)!.SubtitleAttempts = 0;

        (ai.Awake, made) = (true, true);
        await engine.AiCanWakeAsync();
        Assert.True(engine.Jobs.Single() is { State: JobState.Pending, SubtitlesOnly: true, Sweep: false, Arrived: true });
        Assert.False(engine.Running); // without watch mode or a sweep, it waits for his Start
        s.AiForNewFiles = false; // turned off before its turn: nothing copied for it, still owed
        await engine.RunAsync();
        Assert.Single(seen);
        Assert.True(engine.Jobs.Single() is { State: JobState.Done, SubtitlesOnly: false });
        Assert.True(h.Peek(film)!.New);
        s.AiForNewFiles = true;
        await engine.AiCanWakeAsync();
        await engine.RunAsync();
        Assert.True(h.Peek(film) is { New: false, SubtitlesChecked: FileRecord.CheckVersion });
        Assert.Equal(new[] { (false, true), (true, true) }, seen.Select(x => (x.SubtitlesOnly, x.MayUseAi))); // converted, then its subtitles
    });

    [Fact]
    public Task AFileConvertedWhileTheSweepIsOn_JoinsItAfterItsConversion_TheSweepRunningBeside() => OneThread.Run(async () =>
    {
        // "Files at once" is 1: the sweep's lane holds no encoder place, so a converted file is swept while another converts.
        // A new file converted with its AI isn't swept again in this press, its Arabic unsure: that was this press's try.
        var (dir, lib, h, s) = NewLibrary("sweep-join");
        var fresh = ToConvert(h, lib, "Fresh", 300, isNew: true);
        var film = ToConvert(h, lib, "Film", 200);
        var done = Converted(h, lib, "Done", 100);
        var go = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var seen = new ConcurrentQueue<Seen>();
        using var engine = NewEngine(dir, s, h, Work(seen, complete: j => j.MayUseAi && Name(j) != "Fresh",
            hold: (j, ct) => j.SubtitlesOnly ? Task.CompletedTask : go.Task.WaitAsync(ct)));
        await engine.ScanAsync();
        var run = engine.StartSubtitleSweepAsync();
        await Until(() => h.Peek(done)!.SubtitlesChecked == FileRecord.CheckVersion, "the converted file's sweep");
        Assert.Equal((1, 1, "converting the other files first"), engine.SweepProgress);
        Assert.Equal(new[] { "Done", "Fresh" }, seen.Select(x => x.Name).OrderBy(n => n)); // Film waits for the one place
        go.SetResult();
        await run.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(4, seen.Count);
        Assert.Contains(seen, x => x is { Name: "Film", SubtitlesOnly: false, MayUseAi: false });
        Assert.DoesNotContain(seen, x => x is { Name: "Fresh", Sweep: true });
        Assert.Equal(0, h.Peek(fresh)!.SubtitlesChecked);
        var last = seen.Last();
        Assert.True(last is { Name: "Film", Sweep: true, MayUseAi: true, OsHash: "os:Film" }); // its original's hash, from the record
        Assert.True(h.Peek(film) is { SubtitlesChecked: FileRecord.CheckVersion, OsHash: "os:Film" });
        Assert.Equal((0, 0, (string?)null), engine.SweepProgress);
        Assert.False(s.SubtitleSweep);
    });

    [Fact]
    public Task ASubtitleFileNotSeenBefore_IsSwept_OnesSeenBeforeAreNot() => OneThread.Run(async () =>
    {
        // Bazarr downloading one again, the same: only deleted (the sidecar part's), not swept again.
        var (dir, lib, h, s) = NewLibrary("sweep-sidecars");
        var known = Converted(h, lib, "Known", 400, FileRecord.CheckVersion);
        var fresh = Converted(h, lib, "Fresh", 300, FileRecord.CheckVersion);
        var unsure = Converted(h, lib, "Unsure", 200, FileRecord.CheckVersion);
        Converted(h, lib, "Bare", 100, FileRecord.CheckVersion);
        h.Peek(known)!.Sidecars = new() { new("Known.ar.srt", "k1") };
        h.Peek(fresh)!.Sidecars = new() { new("Fresh.en.srt", "f0") };
        Sidecar Srt(string video, string lang, string hash) =>
            new(Path.ChangeExtension(video, $".{lang}.srt"), lang, false, false, new FileStamp(10, DateTime.UtcNow), hash);
        var next = new Dictionary<string, Sidecar[]>
        {
            [known] = new[] { Srt(known, "ar", "k1") }, [fresh] = new[] { Srt(fresh, "en", "f0"), Srt(fresh, "ar", "f1") },
            [unsure] = new[] { Srt(unsure, "ar", "u1") },
        };
        IReadOnlyList<Sidecar> Find(string video) => next.TryGetValue(video, out var c) ? c : Array.Empty<Sidecar>();
        var seen = new ConcurrentQueue<Seen>();
        var work = Work(seen, complete: j => Name(j) != "Unsure");
        using var engine = NewEngine(dir, s, h, (t, job, ct) =>
        {
            job.Sidecars = Find(job.Path).Where(c => c.Hash is "f1" or "u1").ToList(); // the ones it used
            return work(t, job, ct);
        }, sidecars: Find);
        await engine.ScanAsync();
        await engine.StartSubtitleSweepAsync();
        Assert.Equal(new[] { "Fresh", "Unsure" }, seen.Select(x => x.Name).OrderBy(n => n));
        Assert.True(h.Peek(fresh) is { SubtitlesChecked: FileRecord.CheckVersion });
        Assert.Equal(new[] { "f0", "f1" }, h.Peek(fresh)!.Sidecars!.Select(c => c.Hash).OrderBy(x => x));
        // Not complete: its check is undone, so the next press takes it, and its subtitle file isn't recorded as seen (only a
        // complete run's are: a file seen before is deleted with no look).
        Assert.True(h.Peek(unsure) is { SubtitlesChecked: 0, Sidecars: null });

        using var again = NewEngine(dir, s, h, Work(), sidecars: Find); // the next press: only what isn't complete
        await again.ScanAsync();
        Assert.Equal(1, again.QueueSweep());
        Assert.Equal("Unsure", Name(again.Jobs.Single(j => j.State == JobState.Pending)));
    });

    [Fact]
    public Task SubtitleFilesTheWorkshopWouldntTake_SweepNothing_AndStay() => OneThread.Run(async () =>
    {
        // A forced one, another language's, one with no language: never judged, so never "seen". Taken for them, the file
        // would come back at every press.
        var (dir, lib, h, s) = NewLibrary("sweep-sidecars-not-taken");
        var film = Converted(h, lib, "Film", 200, FileRecord.CheckVersion);
        var other = Converted(h, lib, "Other", 100, FileRecord.CheckVersion);
        Sidecar Srt(string video, string tail, string lang, bool forced, string hash)
        {
            var path = Path.ChangeExtension(video, tail);
            File.WriteAllText(path, "1\n00:00:01,000 --> 00:00:02,000\nHi\n");
            return new(path, lang, forced, false, new FileStamp(10, DateTime.UtcNow), hash);
        }
        var next = new Dictionary<string, Sidecar[]>
        {
            [film] = new[] { Srt(film, ".en.forced.srt", "eng", true, "a"), Srt(film, ".fr.srt", "fre", false, "b"), Srt(film, ".srt", "und", false, "c") },
            [other] = new[] { Srt(other, ".ar.srt", "ara", false, "d") },
        };
        IReadOnlyList<Sidecar> Find(string video) => next.TryGetValue(video, out var c) ? c : Array.Empty<Sidecar>();
        using var engine = NewEngine(dir, s, h, Work(), sidecars: Find);
        await engine.ScanAsync();
        Assert.Equal(1, engine.QueueSweep());
        Assert.Equal("Other", Name(engine.Jobs.Single(j => j.State == JobState.Pending)));
        Assert.All(next[film], c => Assert.True(File.Exists(c.Path)));
    });

    [Fact]
    public Task ASweepWithNothingLeftToDo_EndsAtOnce() => OneThread.Run(async () =>
    {
        // Pressed with every file checked, or still on while the library is read again after its last file.
        var (dir, lib, h, s) = NewLibrary("sweep-nothing");
        Converted(h, lib, "Film", 100, FileRecord.CheckVersion);
        using var engine = NewEngine(dir, s, h, Work());
        await engine.ScanAsync();
        await engine.StartSubtitleSweepAsync();
        Assert.False(s.SubtitleSweep);
        Assert.Contains("Subtitles finished: 0 file(s) complete", LogOf(engine));
        s.SubtitleSweep = true;
        await engine.ScanAsync();
        Assert.False(s.SubtitleSweep);
    });

    [Fact]
    public Task ALateSubtitleRepair_OfANewFileStillOwedItsSubtitles_UsesNoAi_AndLeavesThemOwed() => OneThread.Run(async () =>
    {
        // Its blocks put in place is no new file's conversion: its AI comes for the subtitles it still owes.
        var (dir, lib, h, s) = NewLibrary("sweep-late");
        var film = Converted(h, lib, "Film", 100);
        h.Peek(film)!.New = true; // converted while its AI couldn't answer
        var seen = new ConcurrentQueue<Seen>();
        using var engine = NewEngine(dir, s, h, Work(seen));
        engine.Advisor = null; // so the scan queues nothing owed
        await engine.ScanAsync();
        var row = engine.Jobs.Single();
        (row.SubtitlesOnly, row.SubtitlesLate, row.State) = (true, true, JobState.Pending); // as the scan queues one whose blocks sit late
        engine.Advisor = new FakeAi();
        await engine.RunAsync();
        Assert.True(seen.Single() is { SubtitlesOnly: true, MayUseAi: false, Urgent: false, Advisor: null });
        Assert.True(h.Peek(film)!.New);
    });

    [Fact]
    public Task ASweepFileReplacedBeforeItsTurn_IsConvertedInAConversionsPlace() => OneThread.Run(async () =>
    {
        // A Sonarr upgrade while it waited in the lane: a file to convert now, handed to the conversions (the lane holds no
        // encoder place, and "Files at once" is 1).
        var (dir, lib, h, s) = NewLibrary("sweep-replaced");
        ToConvert(h, lib, "Film", 300);
        var done = await Clip(dir, lib, "Done");
        h.Put(done, new FileRecord { Media = Ours(new FileInfo(done).Length), Outcome = Outcome.Done, Note = "Converted", SubtitlesInPlace = true });
        bool room = false;
        var go = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var seen = new ConcurrentQueue<Seen>();
        using var engine = NewEngine(dir, s, h, Work(seen, hold: (j, ct) => Name(j) == "Film" ? go.Task.WaitAsync(ct) : Task.CompletedTask),
            room: () => room);
        await engine.ScanAsync();
        var run = engine.StartSubtitleSweepAsync();
        await Until(() => seen.Any(x => x.Name == "Film") && engine.SweepProgress.Waiting is not null, "Film converting, Done in the lane");
        await Clip(dir, lib, "Done", 61); // a minute or more: a file to convert
        room = true;
        await Until(() => LogOf(engine).Contains("Done.mkv changed since the scan"), "the lane reading it again");
        await Task.Delay(300);
        Assert.DoesNotContain(seen, x => x.Name == "Done");
        go.SetResult();
        await run.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.True(seen.Single(x => x.Name == "Done") is { Sweep: false, SubtitlesOnly: false, SpareOnly: false });
    });

    [Fact]
    public async Task TheSweepsCopyFromTheNas_GoesAfterEveryConversionsWaitingForTheLink()
    {
        // One copy at a time: a conversion that waits for the link gets it before a sweep file that waited longer.
        var dir = TestEnv.NewDir("sweep-copy");
        string Source(string name)
        {
            var p = Path.Combine(dir, name);
            File.WriteAllBytes(p, new byte[1 << 20]);
            return p;
        }
        var (a, b, sweep) = (Source("a.mkv"), Source("b.mkv"), Source("s.mkv"));
        var order = new ConcurrentQueue<string>();
        var held = new PauseGate();
        held.Pause();
        var waited = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task Copy(string from, bool spare) => Task.Run(async () =>
        {
            VramGate.SpareOnly = spare;
            PauseGate.Current = from == a ? held : null; // the first copy holds the link until it's let go
            await Staging.CopyAsync(from, from + ".copy", readBack: false, "Copying", (text, _) => { if (spare && text.Contains("waiting")) waited.TrySetResult(); }, default);
            order.Enqueue(Path.GetFileNameWithoutExtension(from));
        });
        try
        {
            var first = Copy(a, spare: false);
            await Until(() => File.Exists(a + ".copy"), "the first copy");
            var swept = Copy(sweep, spare: true);
            await waited.Task.WaitAsync(TimeSpan.FromSeconds(10));
            var second = Copy(b, spare: false);
            await Task.Delay(200); // waiting for the link too
            held.Resume();
            await Task.WhenAll(first, second, swept).WaitAsync(TimeSpan.FromSeconds(20));
            Assert.Equal(new[] { "a", "b", "s" }, order);
        }
        finally { held.Resume(); }
    }

    [Fact]
    public async Task TheSweepsRoomOnALocalDisk_GoesAfterEveryConversionWaitingForRoom()
    {
        var root = TestEnv.NewDir("sweep-disk");
        var (disks, margin, wait) = (Staging.Disks, Staging.Margin, Staging.RoomWait);
        Staging.Disks = () => new[] { (root, 1000L) };
        Staging.Margin = 0;
        Staging.RoomWait = TimeSpan.FromMilliseconds(50);
        try
        {
            var held = await Staging.ReserveAsync(600, () => { }, default);
            Assert.NotNull(held);
            bool waits = false;
            var conversion = Staging.ReserveAsync(500, () => waits = true, default);
            Assert.True(waits);
            var sweep = Task.Run(() =>
            {
                VramGate.SpareOnly = true;
                return Staging.ReserveAsync(100, () => { }, default);
            });
            await Task.Delay(300); // 400 bytes are free beside the 600 held, but a conversion waits for room
            Assert.False(sweep.IsCompleted);
            held!.Dispose();
            using var c = await conversion.WaitAsync(TimeSpan.FromSeconds(5));
            using var w = await sweep.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.NotNull(c);
            Assert.NotNull(w);
        }
        finally { (Staging.Disks, Staging.Margin, Staging.RoomWait) = (disks, margin, wait); }
    }
}
