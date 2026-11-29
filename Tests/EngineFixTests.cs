using System.Collections.Concurrent;
using System.Reflection;
using Any2Hevc.Ai;
using Any2Hevc.Subs;
using Xunit;
using Xunit.Abstractions;

namespace Any2Hevc.Tests;

/// <summary>Watch mode and the queue when folders are refused, drives go away, or watchers break.</summary>
[Collection("ffmpeg")]
public class EngineFixTests
{
    readonly ITestOutputHelper _out;
    public EngineFixTests(ITestOutputHelper o) { _out = o; TestEnv.Init(); }

    /// <summary>One thread that runs everything posted to it in order, like the app's UI thread.</summary>
    sealed class UiThread : SynchronizationContext
    {
        readonly BlockingCollection<(SendOrPostCallback, object?)> _work = new();
        public UiThread() => new Thread(() =>
        {
            SetSynchronizationContext(this);
            foreach (var (d, state) in _work.GetConsumingEnumerable())
                try { d(state); } catch { /* the test's own asserts report what went wrong */ }
        }) { IsBackground = true }.Start();
        public override void Post(SendOrPostCallback d, object? state) => _work.Add((d, state));

        public Task Run(Func<Task> body)
        {
            var done = new TaskCompletionSource();
            Post(async _ =>
            {
                try { await body(); done.SetResult(); }
                catch (Exception e) { done.SetException(e); }
            }, null);
            return done.Task;
        }
    }

    [Fact]
    public async Task AStopWhileTheEncoderIsChecked_StopsTheQueue()
    {
        // The first queue of a session waits about a second for the GPU encoder's test: a stop then (an update's --stop-now)
        // was lost and twelve files started; "stop after this file" then was wiped too.
        var dir = TestEnv.NewDir("stop-check");
        var lib = Path.Combine(dir, "lib");
        new MediaBuilder(dir).Seconds(61).SmallVideo().Audio("aac", 2, "eng").Build("lib/Movie/Movie.mkv");
        var checking = new TaskCompletionSource<EncoderKind?>();
        Func<Task<EncoderKind?>> resolve = () => checking.Task;
        var s = TestEnv.FastSettings(lib);
        s.QueueWasRunning = true; // the start after a crash carries on by itself
        using var engine = new Engine(s, History.Load(Path.Combine(dir, "h.json")))
        {
            LogPath = Path.Combine(dir, "log.txt"), ResolveEncoder = _ => resolve(),
        };
        var ended = new List<bool>();
        engine.QueueEnded += (_, _, stopped) => ended.Add(stopped);
        await engine.ScanAsync();
        var run = engine.RunAsync();
        engine.StopNow();
        await run.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.False(engine.Running);
        Assert.False(s.QueueWasRunning); // ended: an update's --exit waits for this
        Assert.True(engine.AutoRunHeld); // as after any stop: watch mode doesn't start it again by itself
        Assert.Equal(JobState.Pending, engine.Jobs.Single().State);

        checking = new();
        run = engine.RunAsync();
        engine.RequestStopAfterCurrent();
        checking.SetResult(EncoderKind.X265);
        await run.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Equal(new[] { true, true }, ended);
        Assert.Equal(JobState.Pending, engine.Jobs.Single().State);

        // A test that hangs (a driver being updated) ends the queue, not for good: watch mode tries again.
        resolve = () => Task.FromException<EncoderKind?>(new TimeoutException("hevc_nvenc's test encode didn't end in 120 s"));
        await engine.RunAsync().WaitAsync(TimeSpan.FromSeconds(30));
        Assert.False(engine.Running);
        Assert.False(engine.AutoRunHeld);
        Assert.Contains(engine.NeedsYou, a => a.Key == "setup");
        Assert.Equal(JobState.Pending, engine.Jobs.Single().State);

        // Paused while it hung: watch mode started it again, unpaused; then it was held for good, its note saying "tried again".
        // Now it stays paused, as any pause, and the test is run again when he resumes.
        engine.Dismiss("setup");
        checking = new();
        resolve = () => checking.Task;
        run = engine.RunAsync();
        engine.Pause();
        checking.SetException(new TimeoutException("hevc_nvenc's test encode didn't end in 120 s"));
        await Task.Delay(300);
        Assert.True(engine.Running);
        Assert.True(engine.Paused);
        Assert.DoesNotContain(engine.NeedsYou, a => a.Key == "setup");
        bool again = false;
        checking = new();
        resolve = () => { again = true; return checking.Task; };
        engine.Resume();
        for (int i = 0; i < 100 && !again; i++) await Task.Delay(50);
        Assert.True(again);
        engine.StopNow();
        await run.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.False(engine.Running);
        Assert.Equal(JobState.Pending, engine.Jobs.Single().State);
    }

    [Fact]
    public async Task AChosenGpuEncoderThatFailsItsTest_IsTriedAgainForAWhile_ThenHeIsAsked()
    {
        // A driver restarting (an update) fails the test at once, as a missing encoder does: his queue was held for good,
        // "choose Automatic or x265", though the card was back a minute later. And the failure was kept for the session.
        var dir = TestEnv.NewDir("enc-fails");
        var lib = Path.Combine(dir, "lib");
        new MediaBuilder(dir).Seconds(61).SmallVideo().Audio("aac", 2, "eng").Build("lib/Movie/Movie.mkv");
        var s = TestEnv.FastSettings(lib);
        s.Encoder = EncoderKind.Nvenc;
        using var engine = new Engine(s, History.Load(Path.Combine(dir, "h.json")))
        {
            LogPath = Path.Combine(dir, "log.txt"), ResolveEncoder = _ => Task.FromResult<EncoderKind?>(null), EncoderGrace = TimeSpan.FromSeconds(2),
        };
        await engine.ScanAsync();
        await engine.RunAsync().WaitAsync(TimeSpan.FromSeconds(30));
        Assert.False(engine.AutoRunHeld); // watch mode tries again
        Assert.Contains(engine.NeedsYou, a => a.Key == "setup" && a.Text.Contains("failed its test"));
        // He stops it meanwhile (no queue running): watch mode's next try started it again anyway.
        engine.StopNow();
        Assert.True(engine.AutoRunHeld);
        await engine.RunAsync().WaitAsync(TimeSpan.FromSeconds(30)); // he starts it: still failing, tried again
        Assert.False(engine.AutoRunHeld);
        engine.RequestStopAfterCurrent();
        Assert.True(engine.AutoRunHeld);
        await Task.Delay(2500);
        await engine.RunAsync().WaitAsync(TimeSpan.FromSeconds(30));
        Assert.True(engine.AutoRunHeld);
        Assert.Contains(engine.NeedsYou, a => a.Key == "setup" && a.Text.Contains("isn't available"));
        Assert.Equal(JobState.Pending, engine.Jobs.Single().State);

        var failed = Tools.EncoderWorksAsync("no_such_encoder_here");
        Assert.False(await failed);
        var next = Tools.EncoderWorksAsync("no_such_encoder_here");
        Assert.NotSame(failed, next); // tested again next time
        Assert.False(await next);
    }

    [Fact]
    public async Task TheAiAbleToAnswerAgain_DoesntRestartAQueueHeStopped()
    {
        // The moment the AI could answer, converted files missing subtitles were queued and the queue started by itself,
        // though he had stopped it: the files he stopped ran again too.
        var dir = TestEnv.NewDir("ai-held");
        var lib = Path.Combine(dir, "lib");
        foreach (var name in new[] { "One", "Two" })
            new MediaBuilder(dir).Seconds(61).SmallVideo().Audio("aac", 2, "eng").Srt("eng", events: 6).Build($"lib/{name}/{name}.mkv");
        var s = TestEnv.FastSettings(lib);
        s.WatchMode = true;
        s.ParallelJobs = 1;
        var history = History.Load(Path.Combine(dir, "h.json"));
        using var engine = new Engine(s, history)
        {
            LogPath = Path.Combine(dir, "log.txt"), SubtitleTools = () => new SubtitleTools(),
        };
        engine.Progress += (_, _, _) => engine.RequestStopAfterCurrent(); // he stops it while the first file runs
        await engine.ScanAsync();
        foreach (var j in engine.Jobs) history.Peek(j.Path)!.New = true; // new files: their AI owes them their subtitles
        await engine.RunAsync().WaitAsync(TimeSpan.FromMinutes(3));
        Assert.True(engine.AutoRunHeld);
        Assert.Single(engine.Jobs, j => j.State == JobState.Done); // its Arabic missing: no AI here
        Assert.Single(engine.Jobs, j => j.State == JobState.Pending);

        await engine.AiCanWakeAsync();
        Assert.False(engine.Running);
        Assert.Equal(2, engine.Jobs.Count(j => j.State == JobState.Pending)); // queued for its subtitles, for his Start
    }

    [Fact]
    public async Task AFullShare_WaitsForRoom_WithNoStrike_AndGoesOnOnceThereIsRoom()
    {
        // Refused at the end for want of room on the share: every 10-minute re-check queued it again, so its film was copied
        // from the NAS and encoded again, to be refused again, until its third time failed it for good.
        var dir = TestEnv.NewDir("share-full");
        var lib = Path.Combine(dir, "lib");
        foreach (var name in new[] { "Movie", "Gone" })
            new MediaBuilder(dir).Seconds(61).SmallVideo().Audio("aac", 2, "eng").Build($"lib/{name}/{name}.mkv");
        var file = Path.Combine(lib, "Movie", "Movie.mkv");
        var s = TestEnv.FastSettings(lib);
        long free = 1L << 30;
        var history = History.Load(Path.Combine(dir, "h.json"));
        using var engine = new Engine(s, history) { LogPath = Path.Combine(dir, "log.txt"), FreeSpace = _ => free };
        var log = new List<string>();
        engine.Logged += l => { lock (log) log.Add(l); };
        int? failed = null;
        engine.QueueEnded += (_, f, _) => failed = f;
        await engine.ScanAsync();
        await engine.RunAsync();
        var job = engine.Jobs.Single(j => j.Path == file);
        Assert.Equal(JobState.Failed, job.State);
        Assert.Null(job.Outcome); // not the file's fault, and not recorded: the next start tries it again
        Assert.Equal(0, job.DriveFailures);
        Assert.StartsWith("Waiting for room", job.Status);
        Assert.Null(history.Peek(file)?.Outcome);
        Assert.Contains(engine.NeedsYou, a => a.Key.StartsWith("room:"));
        Assert.Equal(0, failed); // waiting for room, not failed: no "2 failed" when the queue ends
        lock (log) Assert.DoesNotContain(log, l => l.Contains("  chose ")); // found before the copy and the search, not after

        File.Delete(Path.Combine(lib, "Gone", "Gone.mkv")); // upgraded under a new name, say
        await engine.SweepAsync(); // the 10-minute re-check: still no room, so not copied and encoded again
        Assert.Equal(JobState.Failed, job.State);
        Assert.Contains(engine.NeedsYou, a => a.Key.StartsWith("room:")); // still his to fix
        var gone = engine.Jobs.Single(j => j.Path != file);
        Assert.Equal("File no longer exists", gone.Status);

        free = long.MaxValue;
        await engine.SweepAsync();
        Assert.Equal(JobState.Pending, job.State);
        Assert.NotNull(job.Room); // booked by the next re-checks until a worker takes it
        Assert.DoesNotContain(engine.NeedsYou, a => a.Key.StartsWith("room:")); // the gone file doesn't keep it
        await engine.RunAsync();
        Assert.Equal(JobState.Done, job.State);
        Assert.Null(job.Room);
    }

    [Fact]
    public async Task AShareWithRoomForOneNewFile_TheSecondJobWaitsForRoom()
    {
        // The room was checked per job after its search: jobs checked together counted the same free space, and the last
        // copy back found the share full, its film's hours lost.
        var dir = TestEnv.NewDir("share-one");
        var lib = Path.Combine(dir, "lib");
        foreach (var name in new[] { "A", "B" })
            new MediaBuilder(dir).Seconds(61).SmallVideo().Audio("aac", 2, "eng").Build($"lib/{name}/{name}.mkv");
        var s = TestEnv.FastSettings(lib);
        s.ParallelJobs = 2;
        long size = new FileInfo(Path.Combine(lib, "A", "A.mkv")).Length;
        long free = (1L << 30) + size * 3 / 2 * 11 / 10; // room for one new file as big as its original, not two
        using var engine = new Engine(s, History.Load(Path.Combine(dir, "h.json"))) { LogPath = Path.Combine(dir, "log.txt"), FreeSpace = _ => free };
        await engine.ScanAsync();
        await engine.RunAsync();
        Assert.Single(engine.Jobs, j => j.State == JobState.Done);
        var waits = Assert.Single(engine.Jobs, j => j.State == JobState.Failed);
        Assert.NotNull(waits.Room);
        await engine.SweepAsync(); // the first one's room is free again
        Assert.Equal(JobState.Pending, waits.State);
        await engine.RunAsync();
        Assert.Equal(JobState.Done, waits.State);
    }

    [Fact]
    public async Task TheRecheck_QueuesAgainOnlyTheFilesTheShareHasRoomFor()
    {
        // The re-check went by the share's free space alone: while the running jobs held the room it queued every file
        // waiting for room again, to be refused at once (each after its folder test, Sonarr's lookup, the AI's language
        // guess), its note back every 10 minutes; and with room for one, all of them.
        var dir = TestEnv.NewDir("share-recheck");
        var lib = Path.Combine(dir, "lib");
        foreach (var name in new[] { "A", "B", "C" })
            new MediaBuilder(dir).Seconds(61).SmallVideo().Audio("aac", 2, "eng").Build($"lib/{name}/{name}.mkv");
        var s = TestEnv.FastSettings(lib);
        s.ParallelJobs = 3;
        long size = new FileInfo(Path.Combine(lib, "A", "A.mkv")).Length;
        long free = (1L << 30) + size * 3 / 2 * 11 / 10; // room for one new file as big as its original, not two
        using var engine = new Engine(s, History.Load(Path.Combine(dir, "h.json"))) { LogPath = Path.Combine(dir, "log.txt"), FreeSpace = _ => free };
        var log = new List<string>();
        engine.Logged += l => { lock (log) log.Add(l); };
        await engine.ScanAsync();
        await engine.RunAsync();
        Assert.Single(engine.Jobs, j => j.State == JobState.Done);
        Assert.Equal(2, engine.Jobs.Count(j => j.State == JobState.Failed && j.Room is not null));

        var held = (Dictionary<string, long>)typeof(Engine).GetField("_roomHeld", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(engine)!;
        lock (held) held[Path.GetPathRoot(lib)!] = free; // a running job holds the room
        await engine.SweepAsync();
        Assert.Equal(2, engine.Jobs.Count(j => j.State == JobState.Failed && j.Room is not null));
        lock (log) Assert.DoesNotContain(log, l => l.Contains("back in the queue"));

        lock (held) held.Clear(); // it ended: room for one
        await engine.SweepAsync();
        Assert.Single(engine.Jobs, j => j.State == JobState.Pending);
        Assert.Single(engine.Jobs, j => j.State == JobState.Failed && j.Room is not null);
        Assert.Contains(engine.NeedsYou, a => a.Key.StartsWith("room:")); // one still waits

        // Not started yet (stopped, paused, every worker busy): the next re-check queued the other into the same room.
        await engine.SweepAsync();
        Assert.Single(engine.Jobs, j => j.State == JobState.Pending);
        Assert.Single(engine.Jobs, j => j.State == JobState.Failed && j.Room is not null);
    }

    [Fact]
    public async Task TheRecheck_QueuesAsManyFilesAsTheirStartsWouldTake()
    {
        // It booked each file's 1 GB margin, which a job's start asks once on top of all that's held: files that fit waited
        // another 10 minutes with workers idle (twelve anime episodes: five queued).
        var dir = TestEnv.NewDir("share-margin");
        var lib = Path.Combine(dir, "lib");
        foreach (var name in new[] { "A", "B", "C" })
            new MediaBuilder(dir).Seconds(61).SmallVideo().Audio("aac", 2, "eng").Build($"lib/{name}/{name}.mkv");
        var s = TestEnv.FastSettings(lib);
        s.ParallelJobs = 3;
        long size = new FileInfo(Path.Combine(lib, "A", "A.mkv")).Length;
        long free = (1L << 30) + size * 3 / 2 * 11 / 10; // room for one new file as big as its original, not two
        using var engine = new Engine(s, History.Load(Path.Combine(dir, "h.json"))) { LogPath = Path.Combine(dir, "log.txt"), FreeSpace = _ => free };
        await engine.ScanAsync();
        await engine.RunAsync();
        var waiting = engine.Jobs.Where(j => j.State == JobState.Failed && j.Room is not null).ToList();
        Assert.Equal(2, waiting.Count);

        free = (1L << 30) + waiting.Sum(j => j.Room!.Value.Needed - (1L << 30)); // what their two starts would take, no more
        await engine.SweepAsync();
        Assert.All(waiting, j => Assert.Equal(JobState.Pending, j.State));
        await engine.RunAsync();
        Assert.All(waiting, j => Assert.Equal(JobState.Done, j.State));
    }

    [Fact]
    public async Task TheRecheck_CountsAQueuedFileAWorkerTook_UntilItsStartHoldsItsRoom_AndOnceAfter()
    {
        // A worker taking a file the re-check had queued dropped its booking at once, but its start holds the room only after
        // its folder test, Sonarr's lookup and the AI's language guess: a re-check meanwhile queued another into that room.
        var dir = TestEnv.NewDir("share-starting");
        var lib = Path.Combine(dir, "lib");
        foreach (var name in new[] { "A", "B", "C" })
            new MediaBuilder(dir).Seconds(61).SmallVideo().Audio("aac", 2, "eng").Build($"lib/{name}/{name}.mkv");
        var s = TestEnv.FastSettings(lib);
        s.ParallelJobs = 3;
        long size = new FileInfo(Path.Combine(lib, "A", "A.mkv")).Length;
        long free = (1L << 30) + size * 3 / 2 * 11 / 10; // room for one new file as big as its original, not two
        int stall = 0; // 1: the next start stops just before it holds its room (as a slow lookup or the AI's wake keeps it)
        var stalled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var go = new ManualResetEventSlim();
        try
        {
            await new UiThread().Run(async () =>
            {
                using var engine = new Engine(s, History.Load(Path.Combine(dir, "h.json")))
                {
                    LogPath = Path.Combine(dir, "log.txt"),
                    FreeSpace = _ =>
                    {
                        if (Interlocked.Exchange(ref stall, 0) == 1) { stalled.SetResult(); go.Wait(); } // HoldRoom's call
                        return free;
                    },
                };
                await engine.ScanAsync();
                await engine.RunAsync();
                var waiting = engine.Jobs.Where(j => j.State == JobState.Failed && j.Room is not null).ToList();
                Assert.Equal(2, waiting.Count);
                await engine.SweepAsync(); // room for one: queued again, booked
                var first = Assert.Single(waiting, j => j.State == JobState.Pending);
                var other = Assert.Single(waiting, j => j.State == JobState.Failed);
                long Bytes(Job j) => j.Room!.Value.Needed - (1L << 30);
                long both = (1L << 30) + Bytes(first) + Bytes(other);

                stall = 1;
                var run = engine.RunAsync();
                await stalled.Task.WaitAsync(TimeSpan.FromMinutes(2)); // a worker has it; its start hasn't held the room yet
                Assert.Equal(JobState.Working, first.State);
                await engine.SweepAsync();
                Assert.Equal(JobState.Failed, other.State); // not queued into the room the first one's start takes
                Assert.NotNull(other.Room);

                // Its start holds the room now, and no longer counts as booked too: with room for both, the other fits.
                var held = (Dictionary<string, long>)typeof(Engine).GetField("_roomHeld", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(engine)!;
                bool Holds() { lock (held) return held.Values.Any(v => v > 0); }
                go.Set();
                for (int i = 0; i < 1200 && !Holds(); i++) await Task.Delay(10);
                engine.Pause(); // it stays at work, holding its room
                free = both;
                await engine.SweepAsync();
                Assert.Equal(JobState.Pending, other.State);
                engine.Resume();
                await run;
                Assert.All(waiting, j => Assert.Equal(JobState.Done, j.State));
            });
        }
        finally { go.Set(); } // a failed assert mustn't leave the start blocked
    }

    [Fact]
    public async Task TheRecheck_CountsAFileThatStartsDuringItsWalkOnce()
    {
        // The files an earlier re-check queued were booked from a list taken before the walk of the library, the running
        // jobs' room read live: one a worker started during the walk counted twice, and a file that fit waited 10 min more.
        var dir = TestEnv.NewDir("share-walk");
        var lib = Path.Combine(dir, "lib");
        foreach (var name in new[] { "A", "B", "C", "D" })
            new MediaBuilder(dir).Seconds(61).SmallVideo().Audio("aac", 2, "eng").Build($"lib/{name}/{name}.mkv");
        var s = TestEnv.FastSettings(lib);
        s.ParallelJobs = 4;
        long size = new FileInfo(Path.Combine(lib, "A", "A.mkv")).Length;
        long free = (1L << 30) + size * 3 / 2 * 11 / 10; // room for one new file as big as its original, not two
        Action? asked = null; // the re-check's room test
        using var engine = new Engine(s, History.Load(Path.Combine(dir, "h.json")))
        {
            LogPath = Path.Combine(dir, "log.txt"), FreeSpace = _ => { asked?.Invoke(); return free; },
        };
        await engine.ScanAsync();
        await engine.RunAsync();
        await engine.SweepAsync(); // room for one of the three waiting
        var first = engine.Jobs.Single(j => j.State == JobState.Pending);
        var waiting = engine.Jobs.Where(j => j.State == JobState.Failed && j.Room is not null).ToList();
        Assert.Equal(2, waiting.Count);
        var held = (Dictionary<string, long>)typeof(Engine).GetField("_roomHeld", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(engine)!;
        long Bytes(Job j) => j.Room!.Value.Needed - (1L << 30);

        // A worker starts it as the walk goes, its start holding its room (as NextJob and HoldRoom leave it): counted once,
        // so one more fits.
        long bytes = Bytes(first);
        free = (1L << 30) + bytes + waiting.Max(Bytes);
        asked = () => { asked = null; lock (held) { first.State = JobState.Working; first.Room = first.Booked = null; held[Path.GetPathRoot(lib)!] = bytes; } };
        await engine.SweepAsync();
        Assert.Single(waiting, j => j.State == JobState.Pending);
        Assert.Single(waiting, j => j.State == JobState.Failed && j.Room is not null);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)] // the scan couldn't read it (the NAS dropped as it read an older build's record): read by the re-check
    public async Task TheRecheck_BooksTheRoomOfTheFilesItQueuesWithNoRoomTest(bool unread)
    {
        // A file back from a NAS drop (or in a folder that can be changed now, or read again) is queued with no room test of
        // its own: the files waiting for room were queued beside it, in that re-check and the next ones, into the room its
        // start takes, to be refused at once.
        var dir = TestEnv.NewDir("share-back");
        var a = new MediaBuilder(dir).Seconds(61).SmallVideo().Audio("aac", 2, "eng").Build("lib/A/A.mkv"); // walked first
        var z = new MediaBuilder(dir).Seconds(61).SmallVideo().Audio("aac", 2, "eng").Build("lib/Z/Z.mkv");
        var s = TestEnv.FastSettings(Path.Combine(dir, "lib"));
        long size = new FileInfo(a).Length;
        long free = (1L << 30) + size * 3 / 2 * 11 / 10; // room for one new file as big as its original, not two
        using var engine = new Engine(s, History.Load(Path.Combine(dir, "h.json"))) { LogPath = Path.Combine(dir, "log.txt"), FreeSpace = _ => free };
        await engine.ScanAsync();
        var waits = engine.Jobs.Single(j => j.Path == a);
        var back = engine.Jobs.Single(j => j.Path == z);
        (waits.State, waits.Status) = (JobState.Failed, "Waiting for room");
        waits.Room = (Path.GetDirectoryName(a)!, (long)(size * 1.1) + (1L << 30)); // as HoldRoom refused it
        (back.State, back.Status) = (JobState.Failed, unread ? "Can't read: the NAS dropped" : "File no longer exists"); // as the scan or its turn left it
        if (unread) engine.History.Peek(z)!.Media!.ProbeVersion = MediaInfo.CurrentProbeVersion - 1; // why the scan read it: an older build's record

        await engine.SweepAsync();
        Assert.Equal(JobState.Pending, back.State);
        Assert.Equal(JobState.Failed, waits.State); // not queued into the room the other's start takes
        await engine.SweepAsync(); // the other not started yet (stopped, paused, every worker busy)
        Assert.Equal(JobState.Failed, waits.State);

        await engine.RunAsync(); // its start held that room, and its end gave it back
        Assert.Equal(JobState.Done, back.State);
        await engine.SweepAsync();
        Assert.Equal(JobState.Pending, waits.State);
    }

    [Fact]
    public async Task TheRecheck_QueuesAWaitingFile_TheQueueTakesBeforeTheFilesItBooks()
    {
        // Files queued with no room test of their own (back from a NAS drop, a folder fixed, read again) were booked in the
        // walk's order before the files waiting for room, and kept that booking at the next re-checks: a smaller one kept a
        // bigger waiting file out, though the queue (biggest first) takes that one first and its start had the room.
        var dir = TestEnv.NewDir("share-order");
        var small = new MediaBuilder(dir).Seconds(61).SmallVideo().Audio("aac", 2, "eng").Build("lib/A/A.mkv"); // walked first
        var big = new MediaBuilder(dir).Seconds(62).SmallVideo().Audio("aac", 2, "eng").Build("lib/Z/Z.mkv");
        var s = TestEnv.FastSettings(Path.Combine(dir, "lib"));
        long bs = new FileInfo(big).Length, ss = new FileInfo(small).Length;
        Assert.True(bs > ss);
        long free = (1L << 30) + (long)(bs * 1.1) + (long)(ss * 1.1) / 2; // room for the bigger one's new file, not both
        using var engine = new Engine(s, History.Load(Path.Combine(dir, "h.json"))) { LogPath = Path.Combine(dir, "log.txt"), FreeSpace = _ => free };
        await engine.ScanAsync();
        var waits = engine.Jobs.Single(j => j.Path == big);
        var back = engine.Jobs.Single(j => j.Path == small);
        void Refused() // as HoldRoom refused it
        {
            (waits.State, waits.Status) = (JobState.Failed, "Waiting for room");
            waits.Room = (Path.GetDirectoryName(big)!, (long)(bs * 1.1) + (1L << 30));
        }
        Refused();
        (back.State, back.Status) = (JobState.Failed, "File no longer exists"); // its NAS away at its turn, back now

        await engine.SweepAsync();
        Assert.Equal(JobState.Pending, back.State);
        Assert.Equal(JobState.Pending, waits.State); // the queue takes it first, and its start has the room

        // The smaller one booked by an earlier re-check and not started yet: not counted against it either.
        Refused();
        back.Room = (Path.GetDirectoryName(small)!, (long)(ss * 1.1) + (1L << 30));
        await engine.SweepAsync();
        Assert.Equal(JobState.Pending, waits.State);

        await engine.RunAsync(); // one at a time (x265), the bigger first: each start has its room
        Assert.All(new[] { waits, back }, j => Assert.Equal(JobState.Done, j.State));
    }

    [Fact]
    public async Task TheRecheck_DoesNotCountABooking_ThatABiggerFileQueuedAheadOfItHasTaken()
    {
        // A file booked by an earlier re-check counted against every smaller file waiting for room, also once a bigger waiting
        // file queued ahead of it (the queue takes the biggest first) had taken that room, so its own start is refused: a smaller
        // file with room beside the bigger one waited for that refusal and the next re-check.
        var dir = TestEnv.NewDir("share-stale");
        var small = new MediaBuilder(dir).Seconds(61).SmallVideo().Audio("aac", 2, "eng").Build("lib/A/A.mkv");
        var mid = new MediaBuilder(dir).Seconds(62).SmallVideo().Audio("aac", 2, "eng").Build("lib/B/B.mkv");
        var big = new MediaBuilder(dir).Seconds(63).SmallVideo().Audio("aac", 2, "eng").Build("lib/C/C.mkv");
        var s = TestEnv.FastSettings(Path.Combine(dir, "lib"));
        long Need(string f) => (long)(new FileInfo(f).Length * 1.1) + (1L << 30); // what its start asks (HoldRoom)
        Assert.True(Need(big) > Need(mid) && Need(mid) > Need(small));
        long free = Need(big) + Need(small) - (1L << 30); // room for the biggest and the smallest, not the middle one beside the biggest
        using var engine = new Engine(s, History.Load(Path.Combine(dir, "h.json"))) { LogPath = Path.Combine(dir, "log.txt"), FreeSpace = _ => free };
        await engine.ScanAsync();
        Job J(string f) => engine.Jobs.Single(j => j.Path == f);
        foreach (var f in new[] { big, small }) // as HoldRoom refused them
        {
            var job = J(f);
            (job.State, job.Status) = (JobState.Failed, "Waiting for room");
            job.Room = (Path.GetDirectoryName(f)!, Need(f));
        }
        J(mid).Room = (Path.GetDirectoryName(mid)!, Need(mid)); // booked by an earlier re-check, not started yet (every worker busy)

        await engine.SweepAsync();
        Assert.Equal(JobState.Pending, J(big).State); // the queue takes it first, and its start has the room
        Assert.Equal(JobState.Pending, J(small).State); // the middle one's start is refused then: this one fits beside the biggest
    }

    [Fact]
    public async Task TheRecheck_QueuesAWaitingArrival_AheadOfABiggerBacklogFile()
    {
        // The queue takes arrivals first, then the biggest (NextJob): a re-check that tested and counted the files by size alone
        // kept a new download waiting for room behind a bigger backlog film whose start comes after it.
        var dir = TestEnv.NewDir("share-arrival");
        var small = new MediaBuilder(dir).Seconds(61).SmallVideo().Audio("aac", 2, "eng").Build("lib/A/A.mkv");
        var big = new MediaBuilder(dir).Seconds(62).SmallVideo().Audio("aac", 2, "eng").Build("lib/Z/Z.mkv");
        var s = TestEnv.FastSettings(Path.Combine(dir, "lib"));
        long bs = new FileInfo(big).Length, ss = new FileInfo(small).Length;
        Assert.True(bs > ss);
        long free = (1L << 30) + (long)(bs * 1.1) + (long)(ss * 1.1) / 2; // room for either one's new file, not both
        using var engine = new Engine(s, History.Load(Path.Combine(dir, "h.json"))) { LogPath = Path.Combine(dir, "log.txt"), FreeSpace = _ => free };
        await engine.ScanAsync();
        var arrival = engine.Jobs.Single(j => j.Path == small);
        var backlog = engine.Jobs.Single(j => j.Path == big);
        arrival.Arrived = true; // found by watch mode, as AddArrivalAsync lists it
        void Refused(Job j, long size) // as HoldRoom refused it
        {
            (j.State, j.Status) = (JobState.Failed, "Waiting for room");
            j.Room = (Path.GetDirectoryName(j.Path)!, (long)(size * 1.1) + (1L << 30));
        }
        Refused(arrival, ss);
        Refused(backlog, bs);

        await engine.SweepAsync(); // room for one: the arrival, which starts first
        Assert.Equal(JobState.Pending, arrival.State);
        Assert.Equal(JobState.Failed, backlog.State);

        // The backlog film booked by an earlier re-check and not started yet: not counted against the arrival either.
        Refused(arrival, ss);
        backlog.State = JobState.Pending; // its Room kept, as a re-check that queued it leaves it
        await engine.SweepAsync();
        Assert.Equal(JobState.Pending, arrival.State);
    }

    [Fact]
    public async Task TheRecheck_BooksTheRoomOfAFileItReadsAgain_OnlyOnceItIsRead()
    {
        // A damaged download he skipped is read again at each start and stays "Can't read" (its skip recorded no media): every
        // re-check booked its room before reading it, so a film waiting for room that it fits in waited for the next start.
        var dir = TestEnv.NewDir("share-unreadable");
        var lib = Path.Combine(dir, "lib");
        var film = new MediaBuilder(dir).Seconds(61).SmallVideo().Audio("aac", 2, "eng").Build("lib/A/A.mkv");
        long size = new FileInfo(film).Length;
        var broken = Path.Combine(lib, "B", "B.mkv");
        Directory.CreateDirectory(Path.GetDirectoryName(broken)!);
        var junk = new byte[size];
        "not a video file"u8.CopyTo(junk);
        File.WriteAllBytes(broken, junk); // as big as the film, and damaged
        var s = TestEnv.FastSettings(lib);
        long free = (1L << 30) + size * 3 / 2 * 11 / 10; // room for one new file as big as its original, not two
        using var engine = new Engine(s, History.Load(Path.Combine(dir, "h.json"))) { LogPath = Path.Combine(dir, "log.txt"), FreeSpace = _ => free };
        await engine.ScanAsync();
        engine.Skip(engine.Jobs.Where(j => j.Path == broken).ToList()); // "Skip (never convert)" on its "Can't read" row
        await engine.ScanAsync(); // the next start reads it again: "Can't read", the skip not applied
        var unreadable = engine.Jobs.Single(j => j.Path == broken);
        Assert.True(unreadable is { State: JobState.Failed, Outcome: null }, unreadable.Status);
        var waits = engine.Jobs.Single(j => j.Path == film);
        (waits.State, waits.Status) = (JobState.Failed, "Waiting for room");
        waits.Room = (Path.GetDirectoryName(film)!, (long)(size * 1.1) + (1L << 30)); // as HoldRoom refused it

        await engine.SweepAsync();
        Assert.Equal(JobState.Pending, waits.State); // the file that stays unreadable holds no room
        Assert.Equal(JobState.Failed, unreadable.State);
    }

    [Fact]
    public async Task TheRecheck_GoesOn_WhenAWorkerTakesAFileWaitingForRoomDuringItsWalk()
    {
        // Skipped and queued again by him during the walk, a file waiting for room was taken by a worker after the walk had set
        // it aside: its room, read again for its test, was gone, and the re-check threw ("Watch: Nullable object must have a
        // value."): nothing queued again, no arrival noted, for 10 minutes.
        var dir = TestEnv.NewDir("share-taken");
        var a = new MediaBuilder(dir).Seconds(61).SmallVideo().Audio("aac", 2, "eng").Build("lib/A/A.mkv");
        var z = new MediaBuilder(dir).Seconds(63).SmallVideo().Audio("aac", 2, "eng").Build("lib/Z/Z.mkv"); // bigger: tested first
        var s = TestEnv.FastSettings(Path.Combine(dir, "lib"));
        Action? asked = null; // the re-check's room test
        using var engine = new Engine(s, History.Load(Path.Combine(dir, "h.json")))
        {
            LogPath = Path.Combine(dir, "log.txt"), FreeSpace = _ => { asked?.Invoke(); return null; },
        };
        await engine.ScanAsync();
        var waits = engine.Jobs.Single(j => j.Path == a);
        var back = engine.Jobs.Single(j => j.Path == z);
        (waits.State, waits.Status) = (JobState.Failed, "Waiting for room");
        waits.Room = (Path.GetDirectoryName(a)!, 1L << 31); // as HoldRoom refused it
        (back.State, back.Status) = (JobState.Failed, "File no longer exists"); // its NAS away at its turn, back now
        // At the first room test, a worker takes A (as NextJob leaves it).
        asked = () => { asked = null; waits.State = JobState.Working; (waits.Booked, waits.Room) = (waits.Room, null); };

        await engine.SweepAsync();
        Assert.Equal(JobState.Pending, back.State); // the re-check went on
        Assert.Equal(JobState.Working, waits.State); // its worker's
    }

    [Fact]
    public async Task TheRecheck_GoesOn_WhenAFileItBookedEndsAtItsStartDuringItsWalk()
    {
        // Booked by an earlier re-check, a file was taken by a worker as the walk went, and its start ended at once (its file
        // gone, or a folder this PC can't change) before its room test. Its entry there has no record: queued again as one back
        // from a NAS drop, the re-check threw, and nothing else was queued again or noted for 10 minutes.
        var dir = TestEnv.NewDir("share-kept-ended");
        var a = new MediaBuilder(dir).Seconds(61).SmallVideo().Audio("aac", 2, "eng").Build("lib/A/A.mkv");
        var z = new MediaBuilder(dir).Seconds(63).SmallVideo().Audio("aac", 2, "eng").Build("lib/Z/Z.mkv"); // bigger: tested first
        Assert.True(new FileInfo(z).Length > new FileInfo(a).Length);
        var s = TestEnv.FastSettings(Path.Combine(dir, "lib"));
        Action? asked = null; // the re-check's room test
        using var engine = new Engine(s, History.Load(Path.Combine(dir, "h.json")))
        {
            LogPath = Path.Combine(dir, "log.txt"), FreeSpace = _ => { asked?.Invoke(); return null; },
        };
        await engine.ScanAsync();
        var kept = engine.Jobs.Single(j => j.Path == a);
        var back = engine.Jobs.Single(j => j.Path == z);
        kept.Room = (Path.GetDirectoryName(a)!, 1L << 31); // booked by an earlier re-check, not started yet (every worker busy)
        (back.State, back.Status) = (JobState.Failed, "File no longer exists"); // its NAS away at its turn, back now
        // At Z's room test a worker has taken A, and its start ended at once (as NextJob and ProcessOneAsync leave it).
        asked = () =>
        {
            asked = null;
            (kept.Booked, kept.Room) = (kept.Room, null);
            (kept.State, kept.Outcome, kept.Status) = (JobState.Failed, null, "File no longer exists");
        };

        await engine.SweepAsync();
        Assert.Equal(JobState.Pending, back.State); // the re-check went on
        Assert.Equal(JobState.Failed, kept.State); // the next re-check's, which reads its record
    }

    [Theory]
    [InlineData("held")]    // its start held its room before the walk's test of it: booked again on top, a file that fit waited 10 min
    [InlineData("booked")]  // its start hasn't held it yet: its worker's booking counts, once
    [InlineData("refused")] // its start refused after that test: the same re-check queued it again at once, to be refused again
    [InlineData("queued")]  // no worker has it yet: its booking counts against the files after it, as an earlier re-check's does
    public async Task TheRecheck_LeavesAWaitingFileHeQueuedAgainDuringItsWalk_ToItsWorker(string start)
    {
        // He picked Skip, then Queue again, on a file waiting for room as the walk went, and a worker took it: its test after the
        // walk found its room gone (the worker's now) and took it for a file with no room test of its own.
        var dir = TestEnv.NewDir("share-requeued");
        var lib = Path.Combine(dir, "lib");
        var x = new MediaBuilder(dir).Seconds(65).SmallVideo().Audio("aac", 2, "eng").Build("lib/X/X.mkv"); // the biggest: tested first
        var t = new MediaBuilder(dir).Seconds(63).SmallVideo().Audio("aac", 2, "eng").Build("lib/T/T.mkv");
        var v = new MediaBuilder(dir).Seconds(61).SmallVideo().Audio("aac", 2, "eng").Build("lib/V/V.mkv"); // tested last
        long Bytes(string f) => (long)(new FileInfo(f).Length * 1.1); // what a start holds
        long bt = Bytes(t), bv = Bytes(v), margin = 1L << 30;
        Assert.True(Bytes(x) > bt && bt > bv);
        // V fits beside T's hold; not beside its booking; T doesn't fit at all, V does
        long free = margin + (start switch { "held" => 2 * bt, "booked" or "queued" => bt + bv - 1, _ => bv });
        Action? asked = null; // the re-check's room test
        using var engine = new Engine(TestEnv.FastSettings(lib), History.Load(Path.Combine(dir, "h.json")))
        {
            LogPath = Path.Combine(dir, "log.txt"), FreeSpace = _ => { asked?.Invoke(); return free; },
        };
        await engine.ScanAsync();
        Job Waits(string f, long needed) // as HoldRoom's refusal leaves it
        {
            var job = engine.Jobs.Single(j => j.Path == f);
            (job.State, job.Status) = (JobState.Failed, "Waiting for room");
            job.Room = (Path.GetDirectoryName(f)!, needed);
            return job;
        }
        Waits(x, 1L << 50); // never fits
        var taken = Waits(t, bt + margin);
        var last = Waits(v, bv + margin);
        var held = (Dictionary<string, long>)typeof(Engine).GetField("_roomHeld", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(engine)!;
        int calls = 0;
        asked = () =>
        {
            lock (held)
                if (++calls == 1 && start == "queued") (taken.State, taken.Status) = (JobState.Pending, "Waiting"); // as Skip, Queue again leave it
                else if (calls == 1) // X's test: he has queued T again and a worker has it (as Skip, Queue again and NextJob leave it)
                {
                    taken.State = JobState.Working;
                    (taken.Booked, taken.Room) = (taken.Room, null);
                    if (start == "held") { taken.Booked = null; held[Path.GetPathRoot(lib)!] = bt; } // as HoldRoom leaves it
                }
                else if (calls == 2 && start == "refused") // the next test, after T's: its start refused (as ProcessOneAsync leaves it)
                {
                    (taken.State, taken.Status) = (JobState.Failed, "Waiting for room");
                    taken.Room = (Path.GetDirectoryName(t)!, bt + margin);
                }
        };

        await engine.SweepAsync();
        // Its worker's, waiting, or his: not queued again
        Assert.Equal(start switch { "refused" => JobState.Failed, "queued" => JobState.Pending, _ => JobState.Working }, taken.State);
        Assert.Equal(start is "booked" or "queued" ? JobState.Failed : JobState.Pending, last.State); // T counted once (nothing once refused)
    }

    [Fact]
    public async Task ASubtitleJob_OnAFullShare_WaitsForRoom_AndIsQueuedAgainOnceThereIs()
    {
        // It became "done" for the run with no note: its subtitles waited, unseen, for the next start.
        var dir = TestEnv.NewDir("subs-room");
        var lib = Path.Combine(dir, "lib");
        new MediaBuilder(dir).Seconds(61).SmallVideo().Audio("aac", 2, "eng").Srt("eng", events: 6).Build("lib/Movie/Movie.mkv");
        var file = Path.Combine(lib, "Movie", "Movie.mkv");
        var s = TestEnv.FastSettings(lib);
        var history = History.Load(Path.Combine(dir, "h.json"));
        using (var first = new Engine(s, history) { LogPath = Path.Combine(dir, "log1.txt"), SubtitleTools = () => new SubtitleTools() })
        {
            await first.ScanAsync();
            history.Peek(file)!.New = true; // a new file: owed its subtitles once its AI can answer
            await first.RunAsync(); // converted with no AI here: its Arabic missing
        }
        long free = 1L << 30;
        using var engine = new Engine(s, history)
        {
            LogPath = Path.Combine(dir, "log2.txt"), SubtitleTools = () => new SubtitleTools(), Advisor = new AskedAdvisor(), FreeSpace = _ => free,
        };
        await engine.ScanAsync();
        var job = engine.Jobs.Single();
        Assert.True(job is { State: JobState.Pending, SubtitlesOnly: true }); // queued for its Arabic (the AI can answer)
        await engine.RunAsync();
        Assert.Equal(JobState.Failed, job.State);
        Assert.NotNull(job.Room);
        Assert.Contains(engine.NeedsYou, a => a.Key.StartsWith("room:"));
        Assert.Equal(0, history.Peek(file)!.SubtitleAttempts);

        free = long.MaxValue;
        await engine.SweepAsync();
        Assert.Equal(JobState.Pending, job.State);
        Assert.True(job.SubtitlesOnly);
        Assert.DoesNotContain(engine.NeedsYou, a => a.Key.StartsWith("room:"));
    }

    [Fact]
    public async Task Automatic_ThatFoundAGpuEncoder_DoesntFallToALesserOneWhileItsDriverRestarts()
    {
        // Automatic takes the first encoder that passes its test, and a passing test is kept for the session: so a driver
        // restarting (an update) fails NVENC's as the app starts, and the whole backlog went to the Radeon in the CPU (or
        // x265) for weeks. What it found is kept across starts.
        var dir = TestEnv.NewDir("auto-down");
        var lib = Path.Combine(dir, "lib");
        new MediaBuilder(dir).Seconds(61).SmallVideo().Audio("aac", 2, "eng").Build("lib/Movie/Movie.mkv");
        var s = TestEnv.FastSettings(lib);
        s.Encoder = EncoderKind.Auto;
        s.AutoFound = EncoderKind.Nvenc; // at an earlier start
        using var engine = new Engine(s, History.Load(Path.Combine(dir, "h.json")))
        {
            LogPath = Path.Combine(dir, "log.txt"), EncoderGrace = TimeSpan.FromSeconds(2), EncoderRetry = TimeSpan.FromMilliseconds(500),
            ResolveEncoder = _ => Task.FromResult<EncoderKind?>(EncoderKind.X265), // its driver restarting: only the CPU passes
        };
        await engine.ScanAsync();
        await engine.RunAsync().WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Equal(JobState.Pending, engine.Jobs.Single().State);
        Assert.False(engine.AutoRunHeld);
        Assert.Contains(engine.NeedsYou, a => a.Key == "setup" && a.Text.Contains("failed its test"));

        // Tried again by itself, also without watch mode (its note said "in a moment", and nothing ever tried): still only
        // the CPU after a while, what this PC has now.
        for (int i = 0; i < 2400 && engine.Jobs.Single().State != JobState.Done; i++) await Task.Delay(50);
        Assert.Equal(JobState.Done, engine.Jobs.Single().State);
        Assert.Equal(EncoderKind.X265, s.AutoFound);
    }

    [Theory]
    [InlineData(EncoderKind.Amf)] // AMF taken while NVENC's driver restarted
    [InlineData(EncoderKind.Nvenc)] // his case at every start: the same one found again
    public async Task Automatic_ThatFindsABetterOrTheSameEncoderAsLastTime_TakesItAtOnce(EncoderKind before)
    {
        // NVENC passing at a later start counted as a failure: 5 min of "failed its test" and no queue.
        var dir = TestEnv.NewDir("auto-up-" + before);
        var lib = Path.Combine(dir, "lib");
        new MediaBuilder(dir).Seconds(61).SmallVideo().Audio("aac", 2, "eng").Build("lib/Movie/Movie.mkv");
        var s = TestEnv.FastSettings(lib);
        s.Encoder = EncoderKind.Auto;
        s.AutoFound = before;
        var found = new TaskCompletionSource<EncoderKind?>();
        using var engine = new Engine(s, History.Load(Path.Combine(dir, "h.json")))
        {
            LogPath = Path.Combine(dir, "log.txt"), ResolveEncoder = _ => found.Task, EncoderGrace = TimeSpan.FromMinutes(5),
        };
        await engine.ScanAsync();
        var run = engine.RunAsync();
        engine.Pause(); // the queue starts, no file runs: NVENC isn't run here
        found.SetResult(EncoderKind.Nvenc);
        for (int i = 0; i < 100 && engine.ActiveEncoder is null; i++) await Task.Delay(50);
        Assert.Equal(EncoderKind.Nvenc, engine.ActiveEncoder);
        Assert.Equal(EncoderKind.Nvenc, s.AutoFound);
        engine.StopNow();
        await run.WaitAsync(TimeSpan.FromSeconds(30));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)] // "Stop after the current files" from the jump list: with nothing running, the same stop
    public async Task AStopGivenWhileTheLibraryIsReadAtTheStart_Holds(bool afterCurrent)
    {
        // He picked "Stop now" (the taskbar, or an update's --stop-now) while the app read his library as it started: the
        // scan's end turned watch mode back on, which lifted the stop, and 12 films started copying from the NAS.
        var dir = TestEnv.NewDir("stop-at-start");
        var lib = Path.Combine(dir, "lib");
        new MediaBuilder(dir).Seconds(61).SmallVideo().Audio("aac", 2, "eng").Build("lib/Movie/Movie.mkv");
        var s = TestEnv.FastSettings(lib);
        s.WatchMode = true;
        s.QueueWasRunning = true; // after a crash
        using var engine = new Engine(s, History.Load(Path.Combine(dir, "h.json"))) { LogPath = Path.Combine(dir, "log.txt") };
        await engine.ScanAsync();
        if (afterCurrent) engine.RequestStopAfterCurrent(); else engine.StopNow(); // nothing running yet
        await engine.SetWatchingAsync(true); // the start restores watch mode
        Assert.False(engine.Running);
        Assert.True(engine.AutoRunHeld);
        await engine.RunAsync(unattended: true); // a crash's carry-on, likewise
        Assert.False(engine.Running);
        Assert.False(s.QueueWasRunning); // and the next start doesn't carry on either (no queue's end came to clear it)
        var job = engine.Jobs.Single();
        Assert.Equal(JobState.Pending, job.State);
        await engine.RunAsync(); // he starts it
        Assert.Equal(JobState.Done, job.State);
    }

    [Fact]
    public async Task ALaunchsTurnOnWatchMode_KeepsAStopGivenWhileTheLibraryIsRead()
    {
        // Watch mode off, the app started by the taskbar's "Turn on watch mode", and "Stop now" picked while it read his
        // library: the launch's watch-on ran after the scan, lifted the stop, and the queue started against it.
        var dir = TestEnv.NewDir("watch-on-launch");
        new MediaBuilder(dir).Seconds(61).SmallVideo().Audio("aac", 2, "eng").Build("lib/Movie/Movie.mkv");
        var s = TestEnv.FastSettings(Path.Combine(dir, "lib")); // watch mode off
        using var engine = new Engine(s, History.Load(Path.Combine(dir, "h.json"))) { LogPath = Path.Combine(dir, "log.txt") };
        engine.ListReset += () => { if (engine.Scanning) engine.StopNow(); }; // the stop, while the library is read
        await engine.StartUpAsync("watch-on"); // as the jump list's --watch-on reaches it (JumpList, Program)
        Assert.True(s.WatchMode); // the launch's watch-on is kept
        Assert.True(engine.AutoRunHeld); // and so is his stop
        Assert.False(engine.Running);
        Assert.Equal(JobState.Pending, engine.Jobs.Single().State);
    }

    [Fact]
    public async Task ALaunchsTurnOffWatchMode_StartsNoBacklog()
    {
        // Watch mode saved on, the app started by the taskbar's "Turn off watch mode": it was turned off only after the scan,
        // once the restored watch mode's first tick had started the whole backlog (12 at a time, copying from the NAS).
        var dir = TestEnv.NewDir("watch-off-launch");
        new MediaBuilder(dir).Seconds(61).SmallVideo().Audio("aac", 2, "eng").Build("lib/Movie/Movie.mkv");
        var s = TestEnv.FastSettings(Path.Combine(dir, "lib"));
        s.WatchMode = true;
        using var engine = new Engine(s, History.Load(Path.Combine(dir, "h.json"))) { LogPath = Path.Combine(dir, "log.txt") };
        await engine.StartUpAsync("watch-off");
        Assert.False(s.WatchMode);
        Assert.False(engine.Watching);
        Assert.False(engine.Running);
        Assert.Equal(JobState.Pending, engine.Jobs.Single().State);
    }

    [Fact]
    public async Task ALaunchsTurnOffWatchMode_AfterACrash_EndsItsStartOnceTheCarryOnRuns()
    {
        // Watch mode saved on, a power cut mid-queue, the app started by the taskbar's "Turn off watch mode": the start awaited
        // the crash's carry-on to its end (days on his library), and the jump list, redrawn only then, kept offering
        // "Turn off watch mode".
        var dir = TestEnv.NewDir("watch-off-carry-on");
        new MediaBuilder(dir).Seconds(61).SmallVideo().Audio("aac", 2, "eng").Build("lib/Movie/Movie.mkv");
        var s = TestEnv.FastSettings(Path.Combine(dir, "lib"));
        s.WatchMode = true;
        s.QueueWasRunning = true; // a power cut mid-queue
        var checking = new TaskCompletionSource<EncoderKind?>(); // the carry-on stays at its encoder's test
        using var engine = new Engine(s, History.Load(Path.Combine(dir, "h.json")))
        {
            LogPath = Path.Combine(dir, "log.txt"), ResolveEncoder = _ => checking.Task,
        };
        await engine.StartUpAsync("watch-off").WaitAsync(TimeSpan.FromSeconds(30));
        Assert.False(s.WatchMode);
        Assert.True(engine.Running); // the carry-on runs on after the start (MainForm then redraws the jump list)
        engine.StopNow();
        for (int i = 0; i < 200 && engine.Running; i++) await Task.Delay(50);
        Assert.False(engine.Running);
    }

    [Theory]
    [InlineData(false, false)] // the jump list's "Start converting" (MainForm.RunCommandAsync calls CarryOn)
    [InlineData(true, false)]  // told the chat to start
    [InlineData(false, true)]  // then "Stop now", still while the library is read: that stop holds
    public async Task AStartGivenWhileTheLibraryIsRead_RunsAtTheScansEnd_WithoutWatchMode(bool chat, bool thenStop)
    {
        // Watch mode saved on, the app started by the taskbar's "Turn off watch mode", and "Start converting" picked while it
        // read his library: only watch mode ran a Start given then, so it was dropped and his files sat under "Ready".
        var dir = TestEnv.NewDir("start-during-scan");
        new MediaBuilder(dir).Seconds(61).SmallVideo().Audio("aac", 2, "eng").Build("lib/Movie/Movie.mkv");
        var s = TestEnv.FastSettings(Path.Combine(dir, "lib"));
        s.WatchMode = true;
        using var engine = new Engine(s, History.Load(Path.Combine(dir, "h.json"))) { LogPath = Path.Combine(dir, "log.txt") };
        var talk = new ChatSession(engine, () => null);
        string? reply = null;
        engine.ListReset += () =>
        {
            if (!engine.Scanning || reply is not null) return; // once, while the library is read
            if (chat) reply = talk.RunToolAsync("start", new()).GetAwaiter().GetResult(); // answered at once during a scan
            else { engine.CarryOn(); reply = ""; }
            if (thenStop) engine.StopNow();
        };
        await engine.StartUpAsync("watch-off");
        Assert.False(s.WatchMode); // the launch's watch-off holds
        var job = engine.Jobs.Single();
        if (thenStop)
        {
            Assert.False(engine.Running);
            Assert.Equal(JobState.Pending, job.State);
            return;
        }
        if (chat) Assert.Equal("the library is being read: converting starts by itself when that's done", reply);
        for (int i = 0; i < 2400 && job.State != JobState.Done; i++) await Task.Delay(50);
        Assert.Equal(JobState.Done, job.State);
    }

    [Fact]
    public async Task AStartKeptForTheScansEnd_IsUsedOnce_AndOnlyIfGivenDuringTheScan()
    {
        // Watch mode off. A Start given while the library is read runs at that scan's end, once: kept past it, or kept from a
        // Start given while nothing was read, a later "Scan library" (run only to list a new download) converted it by itself.
        var dir = TestEnv.NewDir("start-after-scan-once");
        var lib = Path.Combine(dir, "lib");
        Directory.CreateDirectory(lib);
        var never = new TaskCompletionSource<EncoderKind?>(); // a queue that starts stays at its encoder's test
        using var engine = new Engine(TestEnv.FastSettings(lib), History.Load(Path.Combine(dir, "h.json")))
        {
            LogPath = Path.Combine(dir, "log.txt"), ResolveEncoder = _ => never.Task,
        };
        bool given = false;
        engine.ListReset += () => { if (engine.Scanning && !given) { given = true; engine.CarryOn(); } }; // the jump list's Start, once
        await engine.ScanAsync(); // its end uses that Start: nothing to convert yet
        Assert.True(given);
        var chat = new ChatSession(engine, () => null);
        Assert.StartsWith("not started", await chat.RunToolAsync("start", new())); // a Start while nothing is read (no scan of its own)
        new MediaBuilder(dir).Seconds(61).SmallVideo().Audio("aac", 2, "eng").Build("lib/Movie/Movie.mkv"); // a download
        await engine.ScanAsync(); // "Scan library", to list it
        Assert.False(engine.Running); // neither Start is used again
        Assert.Equal(JobState.Pending, engine.Jobs.Single().State);
    }

    [Fact]
    public async Task AStartGivenAfterAStopWhileTheLibraryIsRead_Holds()
    {
        // He stopped it while the app read his library as it started, then picked "Start converting" (or told the chat):
        // the Start was dropped, the stop held, and his 5,000 files waited for a new download.
        var dir = TestEnv.NewDir("start-at-start");
        var lib = Path.Combine(dir, "lib");
        new MediaBuilder(dir).Seconds(61).SmallVideo().Audio("aac", 2, "eng").Build("lib/Movie/Movie.mkv");
        var s = TestEnv.FastSettings(lib);
        s.WatchMode = true;
        using var engine = new Engine(s, History.Load(Path.Combine(dir, "h.json"))) { LogPath = Path.Combine(dir, "log.txt") };
        await engine.ScanAsync();
        engine.StopNow(); // nothing running yet
        engine.CarryOn(); // his Start (the jump list's and the chat's call this first)
        await engine.SetWatchingAsync(true); // the scan's end: watch mode runs the queue
        var job = engine.Jobs.Single();
        for (int i = 0; i < 2400 && job.State != JobState.Done; i++) await Task.Delay(50);
        Assert.Equal(JobState.Done, job.State);
    }

    [Fact]
    public async Task Start_AfterStopAfterTheCurrentFiles_CallsTheStopOff()
    {
        // He picked "Stop after the current files", then "Start converting" (or told the chat to start): nothing happened,
        // and the queue still stopped after its files, held until a new download came.
        var dir = TestEnv.NewDir("carry-on");
        var lib = Path.Combine(dir, "lib");
        foreach (var name in new[] { "A", "B" })
            new MediaBuilder(dir).Seconds(61).SmallVideo().Audio("aac", 2, "eng").Build($"lib/{name}/{name}.mkv");
        var s = TestEnv.FastSettings(lib);
        s.ParallelJobs = 1;
        using var engine = new Engine(s, History.Load(Path.Combine(dir, "h.json"))) { LogPath = Path.Combine(dir, "log.txt") };
        var chat = new ChatSession(engine, () => null);
        int once = 0;
        Task<string>? started = null;
        engine.Progress += (_, _, _) =>
        {
            if (Interlocked.Exchange(ref once, 1) == 0) { engine.RequestStopAfterCurrent(); started = chat.RunToolAsync("start", new()); }
        };
        bool? stopped = null;
        engine.QueueEnded += (_, _, st) => stopped = st;
        await engine.ScanAsync();
        await engine.RunAsync();
        Assert.Equal("started", await started!);
        Assert.All(engine.Jobs, j => Assert.Equal(JobState.Done, j.State));
        Assert.False(engine.AutoRunHeld);
        Assert.False(stopped);
    }

    [Fact]
    public async Task TheChatsStart_SaysWhenNothingStarted()
    {
        // It answered "started" when nothing could start (nothing to convert, a setup problem): he waited for a queue.
        var dir = TestEnv.NewDir("chat-start");
        var lib = Path.Combine(dir, "lib");
        Directory.CreateDirectory(lib);
        using var engine = new Engine(TestEnv.FastSettings(lib), History.Load(Path.Combine(dir, "h.json"))) { LogPath = Path.Combine(dir, "log.txt") };
        var chat = new ChatSession(engine, () => null);
        Assert.StartsWith("not started", await chat.RunToolAsync("start", new()));
    }

    [Fact]
    public async Task TheChatsStart_SaysWhyASetupProblemHeldIt()
    {
        // Backup mode and no backup folder: it answered "not started: Found 1 video files." (the last status), not why.
        var dir = TestEnv.NewDir("chat-start-setup");
        var lib = Path.Combine(dir, "lib");
        new MediaBuilder(dir).Seconds(61).SmallVideo().Audio("aac", 2, "eng").Build("lib/Movie/Movie.mkv");
        var s = TestEnv.FastSettings(lib);
        s.Handling = OriginalHandling.MoveToBackup; // BackupFolder left ""
        using var engine = new Engine(s, History.Load(Path.Combine(dir, "h.json"))) { LogPath = Path.Combine(dir, "log.txt") };
        await engine.ScanAsync();
        var chat = new ChatSession(engine, () => null);
        Assert.Equal("not started: Can't encode: Choose a backup folder for the originals (Settings).", await chat.RunToolAsync("start", new()));
    }

    [Fact]
    public async Task TheChatsStart_WaitsForTheEncodersTest()
    {
        // A chosen GPU encoder that's gone: it answered "started" while the test ran, and nothing ever started.
        var dir = TestEnv.NewDir("chat-start-enc");
        var lib = Path.Combine(dir, "lib");
        new MediaBuilder(dir).Seconds(61).SmallVideo().Audio("aac", 2, "eng").Build("lib/Movie/Movie.mkv");
        var s = TestEnv.FastSettings(lib);
        s.Encoder = EncoderKind.Nvenc;
        using var engine = new Engine(s, History.Load(Path.Combine(dir, "h.json")))
        {
            LogPath = Path.Combine(dir, "log.txt"), EncoderGrace = TimeSpan.Zero, // past the grace: "isn't available"
            ResolveEncoder = async _ => { await Task.Delay(300); return (EncoderKind?)null; },
        };
        await engine.ScanAsync();
        var chat = new ChatSession(engine, () => null);
        Assert.StartsWith("not started: Can't encode: NVIDIA NVENC isn't available", await chat.RunToolAsync("start", new()));
    }

    [Fact]
    public async Task TheChatsStart_SaysStarted_WhenEveryFileEndedBeforeItLooked()
    {
        // The session's first Start waits for the GPU encoder's test; every file then ended at once (its folder can't be changed,
        // its drive away) before the chat's next look: it answered "not started: Queue finished.", though each file was tried.
        var dir = TestEnv.NewDir("chat-start-ended");
        var file = new MediaBuilder(dir).Seconds(61).SmallVideo().Audio("aac", 2, "eng").Build("lib/Movie/Movie.mkv");
        var s = TestEnv.FastSettings(Path.Combine(dir, "lib"));
        await new UiThread().Run(async () => // the app's UI thread: after the test the whole queue runs in one go
        {
            using var engine = new Engine(s, History.Load(Path.Combine(dir, "h.json")))
            {
                LogPath = Path.Combine(dir, "log.txt"),
                ResolveEncoder = async _ => { await Task.Delay(300); return (EncoderKind?)EncoderKind.X265; }, // a session's first test
            };
            await engine.ScanAsync();
            File.Delete(file); // its drive unplugged since the scan: "File no longer exists" at once
            var chat = new ChatSession(engine, () => null);
            Assert.StartsWith("started", await chat.RunToolAsync("start", new()));
            Assert.Equal("File no longer exists", engine.Jobs.Single().Status); // it was tried
        });
    }

    [Fact]
    public async Task TheChatsOverview_AfterARevert_DoesNotSayANewFileCarriesOn()
    {
        // A revert holds the queue and turns watch mode off: the overview said "stopped until a new file arrives: True", though
        // nothing watched for one, so the AI could tell him to wait for a download instead of pressing Start.
        var dir = TestEnv.NewDir("chat-overview-revert");
        var lib = Path.Combine(dir, "lib");
        Directory.CreateDirectory(lib);
        var s = TestEnv.FastSettings(lib);
        s.WatchMode = true; // his setting
        using var engine = new Engine(s, History.Load(Path.Combine(dir, "h.json"))) { LogPath = Path.Combine(dir, "log.txt") };
        var chat = new ChatSession(engine, () => null);
        await engine.RevertAsync(new Revert.Plan(new(), new()));
        Assert.False(s.WatchMode);
        Assert.Contains("stopped until a new file arrives: False", await chat.RunToolAsync("overview", new()));
        await engine.SetWatchingAsync(true); // watch mode on again, then his stop: there a new file does carry on
        engine.StopNow();
        Assert.Contains("stopped until a new file arrives: True", await chat.RunToolAsync("overview", new()));
    }

    [Fact]
    public async Task AStopBetweenTheTriesOfAFailingEncoderTest_HoldsWithoutWatchMode_AndAtTheNextStart()
    {
        // Watch mode off, after a crash: the carry-on's encoder test fails (its driver restarting) and is tried again in a
        // moment. "Stop after the current files" from the taskbar meanwhile, with nothing running, must hold: the next try
        // doesn't start the queue, and the next start doesn't carry it on.
        var dir = TestEnv.NewDir("stop-between-tries");
        var lib = Path.Combine(dir, "lib");
        new MediaBuilder(dir).Seconds(61).SmallVideo().Audio("aac", 2, "eng").Build("lib/Movie/Movie.mkv");
        var s = TestEnv.FastSettings(lib); // watch mode off
        s.Encoder = EncoderKind.Nvenc;
        s.QueueWasRunning = true;
        int tries = 0;
        using var engine = new Engine(s, History.Load(Path.Combine(dir, "h.json")))
        {
            LogPath = Path.Combine(dir, "log.txt"), EncoderRetry = TimeSpan.FromMilliseconds(500),
            ResolveEncoder = _ => { Interlocked.Increment(ref tries); return Task.FromResult<EncoderKind?>(null); },
        };
        await engine.ScanAsync();
        await engine.RunAsync(unattended: true).WaitAsync(TimeSpan.FromSeconds(30)); // the crash's carry-on
        Assert.Contains(engine.NeedsYou, a => a.Key == "setup" && a.Text.Contains("tried again"));
        engine.RequestStopAfterCurrent();
        await Task.Delay(2000); // the next try was due 500 ms after the first
        Assert.Equal(1, tries); // it held: not tested again, no queue
        Assert.True(engine.AutoRunHeld);
        Assert.False(s.QueueWasRunning); // nor carried on at the next start
    }

    [Fact]
    public async Task AnEncoderTestTriedAgainWithoutWatchMode_CarriesOnAfterAScanThatRanWhenItWasDue()
    {
        // Its note said "tried again in a moment" (watch mode off): a try due while the library was read again found the list
        // empty and nothing tried again, so his Start's files waited for his next Start. After a revert it ends there: the
        // revert cleared the list on purpose, and its originals aren't converted again by themselves.
        var dir = TestEnv.NewDir("retry-scan");
        var lib = Path.Combine(dir, "lib");
        new MediaBuilder(dir).Seconds(61).SmallVideo().Audio("aac", 2, "eng").Build("lib/Movie/Movie.mkv");
        var s = TestEnv.FastSettings(lib); // watch mode off
        bool hangs = true;
        await new UiThread().Run(async () =>
        {
            using var engine = new Engine(s, History.Load(Path.Combine(dir, "h.json")))
            {
                LogPath = Path.Combine(dir, "log.txt"), EncoderRetry = TimeSpan.FromMilliseconds(50),
                ResolveEncoder = _ => hangs ? Task.FromException<EncoderKind?>(new TimeoutException("hevc_nvenc's test encode didn't end in 120 s"))
                                            : Task.FromResult<EncoderKind?>(EncoderKind.X265),
            };
            await engine.ScanAsync();
            async Task HangThenScan(bool revert)
            {
                hangs = true;
                await engine.RunAsync(); // his Start: the test hangs (a driver being updated)
                Assert.Contains(engine.NeedsYou, a => a.Key == "setup" && a.Text.Contains("tried again in a moment"));
                hangs = false;
                if (revert) await engine.RevertAsync(new Revert.Plan(new(), new())); // leaves the list as a revert does
                Thread.Sleep(1000); // the next try comes due: on this thread (the app's UI thread) it runs inside the scan
                await engine.ScanAsync(); // "Scan the library now"
            }
            await HangThenScan(revert: true);
            await Task.Delay(1000);
            Assert.False(engine.Running);
            Assert.Equal(JobState.Pending, engine.Jobs.Single().State);
            await HangThenScan(revert: false);
            var job = engine.Jobs.Single();
            for (int i = 0; i < 2400 && job.State != JobState.Done; i++) await Task.Delay(50);
            Assert.Equal(JobState.Done, job.State);
        });
    }

    [Fact]
    public async Task ARevert_EndsTheEncoderTestsTries_AlsoWhenTheScanAfterItEndsBeforeTheNextTry()
    {
        // Watch mode off, his Start's encoder test hung and was tried again every 15 s. He reverted a file and had the library
        // read again within one wait: the next try found the list full again and nothing holding it, and converted the
        // reverted original again without his say (in delete mode, its original deleted again).
        var dir = TestEnv.NewDir("retry-revert");
        var lib = Path.Combine(dir, "lib");
        new MediaBuilder(dir).Seconds(61).SmallVideo().Audio("aac", 2, "eng").Build("lib/Movie/Movie.mkv");
        var s = TestEnv.FastSettings(lib); // watch mode off
        s.QueueWasRunning = true; // a crash's carry-on still due as well (its test failed the same way)
        var retry = TimeSpan.FromSeconds(5);
        bool hangs = true;
        int tests = 0;
        await new UiThread().Run(async () =>
        {
            using var engine = new Engine(s, History.Load(Path.Combine(dir, "h.json")))
            {
                LogPath = Path.Combine(dir, "log.txt"), EncoderRetry = retry,
                ResolveEncoder = _ =>
                {
                    tests++;
                    return hangs ? Task.FromException<EncoderKind?>(new TimeoutException("hevc_nvenc's test encode didn't end in 120 s"))
                                 : Task.FromResult<EncoderKind?>(EncoderKind.X265);
                },
            };
            await engine.ScanAsync();
            var started = DateTime.UtcNow;
            await engine.RunAsync(); // his Start: the test hangs (a driver being updated)
            Assert.Contains(engine.NeedsYou, a => a.Key == "setup" && a.Text.Contains("tried again in a moment"));
            hangs = false; // the driver answers again
            await engine.RevertAsync(new Revert.Plan(new(), new())); // leaves the engine and the list as a revert does
            await engine.ScanAsync(); // "Scan the library now": the original is pending again
            Assert.True(DateTime.UtcNow - started < retry, "the scan ended before the next try"); // else this proves nothing
            await Task.Delay(retry + TimeSpan.FromSeconds(2)); // the next try comes
            Assert.Equal(1, tests); // it held: not tested again, no queue
            Assert.False(engine.Running);
            Assert.Equal(JobState.Pending, engine.Jobs.Single().State);
            Assert.False(s.QueueWasRunning); // nor carried on at the next start
        });
    }

    [Fact]
    public async Task AnEncoderTestTriedAgainWithoutWatchMode_CarriesOnAfterDeletingBackupsThatRanWhenItWasDue()
    {
        // Watch mode off: a try due while "Delete backups…" ran found the engine busy, and nothing tried again though the list
        // was still there, so his Start's files waited for his next Start under a note saying "tried again in a moment".
        var dir = TestEnv.NewDir("retry-delete-backups");
        var lib = Path.Combine(dir, "lib");
        new MediaBuilder(dir).Seconds(61).SmallVideo().Audio("aac", 2, "eng").Build("lib/Movie/Movie.mkv");
        var s = TestEnv.FastSettings(lib); // watch mode off
        bool hangs = true;
        await new UiThread().Run(async () =>
        {
            using var engine = new Engine(s, History.Load(Path.Combine(dir, "h.json")))
            {
                LogPath = Path.Combine(dir, "log.txt"), EncoderRetry = TimeSpan.FromMilliseconds(50),
                ResolveEncoder = _ => hangs ? Task.FromException<EncoderKind?>(new TimeoutException("hevc_nvenc's test encode didn't end in 120 s"))
                                            : Task.FromResult<EncoderKind?>(EncoderKind.X265),
            };
            await engine.ScanAsync();
            await engine.RunAsync(); // his Start: the test hangs (a driver being updated)
            Assert.Contains(engine.NeedsYou, a => a.Key == "setup" && a.Text.Contains("tried again in a moment"));
            hangs = false;
            var gone = Path.Combine(dir, "gone.mkv"); // no converted file: that backup is kept, the deletion goes on
            // The next try comes due while a backup is worked on: on this thread (the app's UI thread) it runs at the deletion's await.
            await engine.DeleteBackupsAsync(new Revert.Plan(new() { new Revert.Item(gone, gone + ".bak", gone, 1, 1) }, new()),
                (_, _, _) => Thread.Sleep(1000));
            var job = engine.Jobs.Single();
            for (int i = 0; i < 2400 && job.State != JobState.Done; i++) await Task.Delay(50);
            Assert.Equal(JobState.Done, job.State);
        });
    }

    [Fact]
    public async Task AnEncoderTestWatchModeWasTryingAgain_IsStillTriedAgainOnceWatchModeIsTurnedOff()
    {
        // Watch mode on (his setting): an encoder test that hung (a driver being updated) was tried again only by watch mode's
        // tick, its note saying "tried again in a moment". Watch mode turned off meanwhile (Settings, the tray, the ⋯ menu, the
        // jump list, the chat) took the tick with it: nothing tried again, and his files waited for a Start under that note.
        var dir = TestEnv.NewDir("retry-watch-off");
        var lib = Path.Combine(dir, "lib");
        new MediaBuilder(dir).Seconds(61).SmallVideo().Audio("aac", 2, "eng").Build("lib/Movie/Movie.mkv");
        var s = TestEnv.FastSettings(lib);
        s.WatchMode = true;
        bool hangs = true;
        using var engine = new Engine(s, History.Load(Path.Combine(dir, "h.json")))
        {
            LogPath = Path.Combine(dir, "log.txt"), EncoderRetry = TimeSpan.FromMilliseconds(50),
            ResolveEncoder = _ => hangs ? Task.FromException<EncoderKind?>(new TimeoutException("hevc_nvenc's test encode didn't end in 120 s"))
                                        : Task.FromResult<EncoderKind?>(EncoderKind.X265),
        };
        await engine.ScanAsync();
        await engine.SetWatchingAsync(true); // as the app starts: the tick runs the queue, and the encoder's test hangs
        Assert.False(engine.Running);
        Assert.Contains(engine.NeedsYou, a => a.Key == "setup" && a.Text.Contains("tried again in a moment"));
        hangs = false; // the driver is back
        await engine.SetWatchingAsync(false);
        var job = engine.Jobs.Single();
        for (int i = 0; i < 2400 && job.State != JobState.Done; i++) await Task.Delay(50);
        Assert.Equal(JobState.Done, job.State);
        Assert.DoesNotContain(engine.NeedsYou, a => a.Key == "setup");
    }

    [Fact]
    public async Task WatchModeTurnedOnAndOffWhileAnEncoderTestsNextTryWaits_AddsNoSecondChainOfTries()
    {
        // Watch mode off: his Start's GPU test failed (a driver restarting), its next try due in a moment. He ticked "Watch for
        // new files" and unticked it before that try: the untick armed a second chain beside the waiting one, and the card was
        // tested twice as often until it passed or the 5 minutes' grace ended.
        var dir = TestEnv.NewDir("retry-one-chain");
        new MediaBuilder(dir).Seconds(61).SmallVideo().Audio("aac", 2, "eng").Build("lib/Movie/Movie.mkv");
        var s = TestEnv.FastSettings(Path.Combine(dir, "lib")); // watch mode off
        s.Encoder = EncoderKind.Nvenc;
        var retry = TimeSpan.FromSeconds(1);
        var tests = new List<DateTime>();
        await new UiThread().Run(async () => // the app's UI thread: every try runs there, one after the other
        {
            using var engine = new Engine(s, History.Load(Path.Combine(dir, "h.json")))
            {
                LogPath = Path.Combine(dir, "log.txt"), EncoderRetry = retry,
                ResolveEncoder = _ => { tests.Add(DateTime.UtcNow); return Task.FromResult<EncoderKind?>(null); }, // refused at once
            };
            await engine.ScanAsync();
            await engine.RunAsync(); // his Start: refused inside the grace, its next try waits
            Assert.Contains(engine.NeedsYou, a => a.Key == "setup" && a.Text.Contains("tried again in a moment"));
            await engine.SetWatchingAsync(true); // the tray's "Watch for new files": its tick's own test, refused
            await engine.SetWatchingAsync(false); // unticked before the waiting try
            Assert.Equal(2, tests.Count);
            for (int i = 0; i < 200 && tests.Count < 4; i++) await Task.Delay(50); // the waiting try, and the next
            Assert.True(tests.Count >= 4, $"{tests.Count} tests");
            // One chain tries again a whole wait after its try; a second one's try came right after the first's.
            Assert.True(tests[3] - tests[2] > retry * 0.75, $"two tries {(tests[3] - tests[2]).TotalMilliseconds:0} ms apart");
        });
    }

    [Fact]
    public async Task AnEncoderTestsTryThatCameWhileWatchModeWasOn_DoesntKeepTheNextTriesOut()
    {
        // Watch mode off: his Start's GPU test failed (a driver restarting), its next try due in a moment. He ticked "Watch for
        // new files", that try came while it was on (the tick tries again then), and he unticked it: the untick's try must still
        // come. A try that kept its mark when it found watch mode on kept every later one out for the session, under a note
        // saying "tried again in a moment".
        var dir = TestEnv.NewDir("retry-while-watching");
        new MediaBuilder(dir).Seconds(61).SmallVideo().Audio("aac", 2, "eng").Build("lib/Movie/Movie.mkv");
        var s = TestEnv.FastSettings(Path.Combine(dir, "lib")); // watch mode off
        s.Encoder = EncoderKind.Nvenc;
        var retry = TimeSpan.FromMilliseconds(300);
        int tests = 0;
        await new UiThread().Run(async () => // the app's UI thread: the waiting try comes only at an await
        {
            using var engine = new Engine(s, History.Load(Path.Combine(dir, "h.json")))
            {
                LogPath = Path.Combine(dir, "log.txt"), EncoderRetry = retry,
                ResolveEncoder = _ => { tests++; return Task.FromResult<EncoderKind?>(null); }, // refused at once
            };
            await engine.ScanAsync();
            await engine.RunAsync(); // his Start: refused inside the grace, its next try waits
            await engine.SetWatchingAsync(true); // the tray's "Watch for new files": its tick's own test, refused
            await Task.Delay(TimeSpan.FromSeconds(2)); // the waiting try comes while watch mode is on: it tests nothing
            Assert.Equal(2, tests);
            await engine.SetWatchingAsync(false); // unticked: tried again in a moment
            for (int i = 0; i < 200 && tests < 3; i++) await Task.Delay(50);
            Assert.True(tests >= 3, $"{tests} tests: nothing tried again once watch mode was off");
        });
    }

    [Fact]
    public async Task AQuit_WhenTheQueueEndedWhileHeWasAsked_StillQuits()
    {
        // "Stop and quit?" stayed up while the current files finished ("stop after the current files", then Exit): his Yes
        // found no queue to stop, and no queue's end came to close the app.
        var dir = TestEnv.NewDir("quit-ended");
        var lib = Path.Combine(dir, "lib");
        new MediaBuilder(dir).Seconds(61).SmallVideo().Audio("aac", 2, "eng").Build("lib/Movie/Movie.mkv");
        using var engine = new Engine(TestEnv.FastSettings(lib), History.Load(Path.Combine(dir, "h.json"))) { LogPath = Path.Combine(dir, "log.txt") };
        await engine.ScanAsync();
        int quits = 0;
        engine.StopThen(() => Interlocked.Increment(ref quits));
        Assert.Equal(1, quits);
        Assert.True(engine.AutoRunHeld);

        // A queue running: once, at its end.
        int at = 0;
        engine.Progress += (_, _, _) => { if (Interlocked.Exchange(ref at, 1) == 0) engine.StopThen(() => Interlocked.Increment(ref quits)); };
        await engine.RunAsync();
        await Task.Delay(200);
        Assert.Equal(2, quits);
    }

    sealed class AskedAdvisor : IAdvisor
    {
        public int Asked;
        public bool Ready => true;
        public Task<ContentTune?> TuneAsync(IReadOnlyList<byte[]> frames, MediaInfo m, CancellationToken ct) => Task.FromResult<ContentTune?>(null);
        public Task<VisualVerdict?> VisualCheckAsync(IReadOnlyList<byte[]> pairs, CancellationToken ct) => Task.FromResult<VisualVerdict?>(null);
        public Task<FailureFix?> AdviseAsync(string error, MediaInfo m, string file, string logTail, CancellationToken ct)
        {
            Interlocked.Increment(ref Asked);
            return Task.FromResult<FailureFix?>(new FailureFix(true, "cpu_decode", "Its graphics card couldn't read it."));
        }
        public Task<(string Language, double Confidence)?> GuessOriginalLanguageAsync(string file, IEnumerable<string> audioTracks, CancellationToken ct) =>
            Task.FromResult<(string, double)?>(null);
    }

    [Fact]
    public async Task AFileKeptAsItIs_IsntSentToTheAiForAnotherTry()
    {
        // "Kept as it is" is the app's own choice (no setting makes it smaller), not a failure: the AI's advice made it run
        // the whole file again (hours, for a film) to end the same way.
        var dir = TestEnv.NewDir("kept-noadvice");
        var lib = Path.Combine(dir, "lib");
        new MediaBuilder(dir).Seconds(61).Video("testsrc2=s=320x240:r=25", "libx264", "-pix_fmt", "yuv420p", "-crf", "40", "-preset", "veryslow")
            .Audio("aac", 2, "eng").Build("lib/Tiny (2020)/Tiny (2020).mkv");
        var advisor = new AskedAdvisor();
        var history = History.Load(Path.Combine(dir, "h.json"));
        using var engine = new Engine(TestEnv.FastSettings(lib), history)
        {
            LogPath = Path.Combine(dir, "log.txt"), Advisor = advisor,
        };
        await engine.ScanAsync();
        history.Peek(engine.Jobs.Single().Path)!.New = true; // a new file: its failures go to the AI's advice
        await engine.RunAsync();
        var job = engine.Jobs.Single();
        Assert.Equal(Outcome.Failed, job.Outcome);
        Assert.Contains("kept as it is", job.Status);
        Assert.Equal(0, advisor.Asked);
        Assert.Equal(1, job.Attempts);
    }

    /// <summary>Sees major damage; asked anything after that, it notes what the history holds then and stops the queue.</summary>
    sealed class DamageAdvisor(Func<bool?> history, Action stop) : IAdvisor
    {
        public bool? Kept;
        public bool Ready => true;
        public Task<ContentTune?> TuneAsync(IReadOnlyList<byte[]> frames, MediaInfo m, CancellationToken ct) => Task.FromResult<ContentTune?>(null);
        public Task<VisualVerdict?> VisualCheckAsync(IReadOnlyList<byte[]> pairs, CancellationToken ct) =>
            Task.FromResult<VisualVerdict?>(new VisualVerdict(true, "major", "blocks across the picture"));
        public Task<VisualVerdict?> LookAgainAsync(IReadOnlyList<byte[]> pairs, CancellationToken ct) { Next(); return Task.FromResult<VisualVerdict?>(null); }
        public Task<FailureFix?> AdviseAsync(string error, MediaInfo m, string file, string logTail, CancellationToken ct) { Next(); return Task.FromResult<FailureFix?>(null); }
        void Next() { Kept ??= history(); stop(); }
        public Task<(string Language, double Confidence)?> GuessOriginalLanguageAsync(string file, IEnumerable<string> audioTracks, CancellationToken ct) =>
            Task.FromResult<(string, double)?>(null);
    }

    [Fact]
    public async Task DamageTheAiSaw_IsKeptInTheHistoryAtOnce_ForEveryLaterTry()
    {
        // The AI's verdict lived only on the job in memory: a stop, a crash or a restart during its retry (hours, for a film)
        // forgot it, and the next start's try, the same encode, went in unlooked while the AI slept.
        var dir = TestEnv.NewDir("look-history");
        var lib = Path.Combine(dir, "lib");
        new MediaBuilder(dir).Seconds(61).SmallVideo().Audio("aac", 2, "eng").Build("lib/Movie/Movie.mkv");
        var file = Path.Combine(lib, "Movie", "Movie.mkv");
        var s = TestEnv.FastSettings(lib);
        var path = Path.Combine(dir, "h.json");
        var history = History.Load(path);
        Engine first = null!;
        var advisor = new DamageAdvisor(() => history.Peek(file)?.LookAgain, () => first.StopNow());
        first = new Engine(s, history) { LogPath = Path.Combine(dir, "log1.txt"), Advisor = advisor };
        using (first)
        {
            await first.ScanAsync();
            history.Peek(file)!.New = true; // a new file: the AI looks at its conversion
            await first.RunAsync();
        }
        Assert.True(advisor.Kept); // saved when the AI saw it: before its retry (or anything else) ended
        Assert.True(History.Load(path).Peek(file)!.LookAgain); // on disk: a crash keeps it too

        var again = History.Load(path);
        using var engine = new Engine(s, again) { LogPath = Path.Combine(dir, "log2.txt") };
        await engine.ScanAsync();
        var job = engine.Jobs.Single();
        Assert.True(job.Tweaks.LookAgain); // the next start's try waits for the look
        engine.Skip(new[] { job });
        Assert.True(again.Peek(file)!.LookAgain); // recorded with it
        engine.Retry(new[] { job }); // Queue again
        Assert.True(job.Tweaks.LookAgain);
        Assert.True(again.Peek(file)!.LookAgain);
    }

    [Fact]
    public void TheSafetyNetsPlaces_AreCountedPerBuild()
    {
        // Every build said 2.0.0, so the 20 safety copies of "each new version" were used up by the first builds, and later
        // ones kept none (The Creator, replaced by a bigger file in his run, had no copy).
        var dir = TestEnv.NewDir("net-build");
        using var engine = new Engine(TestEnv.FastSettings(dir), History.Load(Path.Combine(dir, "h.json")));
        Assert.Equal(typeof(Engine).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()!.InformationalVersion, engine.Version);
        Assert.Contains("+", engine.Version); // its commit
    }

    [Fact]
    public async Task AnEncoderTestThatHangs_TimesOut_AndIsTriedAgain()
    {
        // A GPU driver being updated can hold the test encode: it held the queue, and the app's close, for good.
        var slow = new[] { "-x265-params", "log-level=error", "-vf", "realtime=speed=0.05" }; // 0.3 s of picture in 6 s
        var took = System.Diagnostics.Stopwatch.StartNew();
        await Assert.ThrowsAsync<TimeoutException>(() => Tools.EncoderWorksAsync("libx265", slow, TimeSpan.FromSeconds(1)));
        Assert.True(took.Elapsed < TimeSpan.FromSeconds(5), $"took {took.Elapsed.TotalSeconds:0} s");
        Assert.True(await Tools.EncoderWorksAsync("libx265", slow, TimeSpan.FromMinutes(1))); // not kept: tried again
    }

    [Fact]
    public async Task AJobThatThrowsOutsideItsOwnCatches_IsNotLeftWorking()
    {
        // Its file gone while it was read again (the NAS dropping just then), or a stop then: the row showed "Starting…" for
        // the rest of the run, nothing took it again, and the queue ended with an error. It kept a safety-net place too.
        var dir = TestEnv.NewDir("worker-throws");
        var lib = Path.Combine(dir, "lib");
        new MediaBuilder(dir).Seconds(61).SmallVideo().Audio("aac", 2, "eng").Build("lib/Movie/Movie.mkv");
        var s = TestEnv.FastSettings(lib);
        s.SafetyNetFiles = 5;
        using var engine = new Engine(s, History.Load(Path.Combine(dir, "h.json")))
        {
            LogPath = Path.Combine(dir, "log.txt"), SubtitleTools = () => throw new IOException("The network path was not found."),
        };
        await engine.ScanAsync();
        await engine.RunAsync().WaitAsync(TimeSpan.FromMinutes(1));
        var job = engine.Jobs.Single();
        Assert.Equal(JobState.Failed, job.State);
        Assert.Null(job.Outcome); // not the file's fault: a re-check queues it again
        Assert.Equal(0, s.SafetyNetUsed);
    }

    [Fact]
    public async Task RefusedFolder_FromOldSettings_IsNeitherWatchedNorConverted()
    {
        var dir = TestEnv.NewDir("refused");
        // Version 1 had no folder check: a phone backup's DCIM folder (or the whole user folder, or C:\) can be in its settings.
        var refused = Path.Combine(dir, "DCIM");
        Assert.NotNull(Library.WhyNotALibrary(refused));
        var clip = new MediaBuilder(dir).Seconds(61).SmallVideo().Audio("aac", 2, "eng").Build("DCIM/phone video.mp4");
        var s = TestEnv.FastSettings(refused);
        s.WatchMode = true;
        using var engine = new Engine(s, History.Load(Path.Combine(dir, "h.json"))) { LogPath = Path.Combine(dir, "log.txt") };
        var log = new List<string>();
        engine.Logged += log.Add;
        engine.StartWatching();
        Assert.Contains(log, l => l.Contains("Watching 0 folder(s)"));
        await engine.AddArrivalAsync(clip); // what watch mode does with a new file once it has settled
        Assert.Empty(engine.Jobs);
    }

    [Fact]
    public async Task NasOutage_WhileTheQueueRuns_TheBacklogComesBackWithIt()
    {
        var dir = TestEnv.NewDir("outage");
        var lib = Path.Combine(dir, "lib");
        foreach (var name in new[] { "lib/A/A.mkv", "lib/B/B.mkv" })
            new MediaBuilder(dir).Seconds(61).SmallVideo().Audio("aac", 2, "eng").Build(name);
        var s = TestEnv.FastSettings(lib);
        s.WatchMode = true;
        using var engine = new Engine(s, History.Load(Path.Combine(dir, "history.json"))) { LogPath = Path.Combine(dir, "log.txt") };
        engine.Logged += _out.WriteLine;
        await engine.ScanAsync();
        Assert.Equal(2, engine.Jobs.Count(j => j.State == JobState.Pending));

        // The NAS reboots just as the queue reaches them: every one of them fails at once.
        Directory.Move(lib, lib + "-away");
        await engine.RunAsync(unattended: true);
        Assert.All(engine.Jobs, j => Assert.Equal(JobState.Failed, j.State));

        // It's back: the next re-check puts them in the queue again, and the queue starts by itself.
        Directory.Move(lib + "-away", lib);
        await engine.WatchTickAsync();
        Assert.True(engine.Running);
        Assert.All(engine.Jobs, j => Assert.True(j.State is JobState.Pending or JobState.Working, j.Status));
        engine.StopNow();
        for (int i = 0; i < 300 && engine.Running; i++) await Task.Delay(100);
        Assert.False(engine.Running);
    }

    [Fact]
    public async Task FolderThisPcCantChange_IsFoundAtTheStart_AndConvertedOnceItCanBe()
    {
        if (!OperatingSystem.IsWindows()) return; // a deny rule is how Windows refuses it
        // His NAS: the folders Radarr made are writable only by its container's user. The first film in one was encoded
        // and checked for four hours, then its new file was refused at the swap ("Access to the path ... is denied").
        var dir = TestEnv.NewDir("cant-change");
        var lib = Path.Combine(dir, "lib");
        var clip = new MediaBuilder(dir).Seconds(61).SmallVideo().Audio("aac", 2, "eng").Build("lib/A/A.mkv");
        var folder = new DirectoryInfo(Path.GetDirectoryName(clip)!);
        var deny = new System.Security.AccessControl.FileSystemAccessRule(System.Security.Principal.WindowsIdentity.GetCurrent().User!,
            System.Security.AccessControl.FileSystemRights.CreateFiles, System.Security.AccessControl.AccessControlType.Deny);
        var acl = folder.GetAccessControl();
        acl.AddAccessRule(deny);
        folder.SetAccessControl(acl);
        var s = TestEnv.FastSettings(lib);
        s.WatchMode = true;
        var history = History.Load(Path.Combine(dir, "history.json"));
        using var engine = new Engine(s, history) { LogPath = Path.Combine(dir, "log.txt") };
        var log = new List<string>();
        engine.Logged += l => { lock (log) log.Add(l); _out.WriteLine(l); };
        int? failed = null;
        engine.QueueEnded += (_, f, _) => failed = f;
        var every = Engine.SweepEvery;
        try
        {
            await engine.ScanAsync();
            var t = System.Diagnostics.Stopwatch.StartNew();
            await engine.RunAsync(unattended: true);
            var job = Assert.Single(engine.Jobs);
            Assert.Equal(JobState.Failed, job.State);
            Assert.Null(job.Outcome); // not recorded as failed: tried again
            Assert.Equal(Engine.WriteDeniedStatus, job.Status);
            Assert.Equal(0, job.Attempts); // nothing was encoded
            Assert.True(t.Elapsed < TimeSpan.FromSeconds(30), t.Elapsed.ToString());
            Assert.Contains(engine.NeedsYou, a => a.Key == "write" && a.Text.StartsWith("1 file(s)"));
            Assert.Null(history.Peek(clip)?.Outcome);
            Assert.Equal(new[] { "A.mkv" }, folder.GetFiles().Select(f => f.Name)); // the check left nothing
            Assert.Equal(0, failed); // waiting for him, not failed: no "1 failed" when the queue ends

            // Still refused: the re-checks leave it as it is. Before, each queued it again, and with nothing else to do the
            // queue started and "failed" every 10 minutes, with a Windows notification each time.
            int before;
            lock (log) before = log.Count;
            Engine.SweepEvery = TimeSpan.Zero;
            await engine.WatchTickAsync();
            await engine.WatchTickAsync();
            await Task.Delay(500);
            Assert.False(engine.Running);
            Assert.Equal(Engine.WriteDeniedStatus, job.Status);
            Assert.Contains(engine.NeedsYou, a => a.Key == "write" && a.Text.StartsWith("1 file(s)"));
            lock (log) Assert.DoesNotContain(log.Skip(before), l => l.Contains("back in the queue") || l.Contains("Starting:"));
            // He presses OK (leaving those folders for later): the re-checks don't bring the same note back.
            engine.Dismiss("write");
            await engine.WatchTickAsync();
            await engine.WatchTickAsync();
            Assert.DoesNotContain(engine.NeedsYou, a => a.Key == "write");
        }
        finally
        {
            acl.RemoveAccessRule(deny);
            folder.SetAccessControl(acl);
        }

        // Fixed (on Unraid: New Permissions): the next re-check queues it again (the note goes at once), and it's converted.
        try { await engine.WatchTickAsync(); }
        finally { Engine.SweepEvery = every; }
        lock (log) Assert.Contains(log, l => l.Contains("Folders this PC can change now: 1 file(s) back in the queue"));
        Assert.DoesNotContain(engine.NeedsYou, a => a.Key == "write");
        for (int i = 0; i < 50 && !engine.Running; i++) await Task.Delay(100);
        for (int i = 0; i < 1200 && engine.Running; i++) await Task.Delay(100);
        Assert.Equal(JobState.Done, Assert.Single(engine.Jobs).State);
    }

    [Fact]
    public async Task FolderThisPcCantChange_FileGoneMeanwhile_IsNoLongerCounted()
    {
        if (!OperatingSystem.IsWindows()) return;
        // Radarr upgrades a refused film under a new name (its names carry the quality) or deletes it: the note must not
        // keep counting the old file, or it would stay after he fixes the permissions.
        var dir = TestEnv.NewDir("cant-change-gone");
        var lib = Path.Combine(dir, "lib");
        var clip = new MediaBuilder(dir).Seconds(61).SmallVideo().Audio("aac", 2, "eng").Build("lib/A/A.mkv");
        var folder = new DirectoryInfo(Path.GetDirectoryName(clip)!);
        var deny = new System.Security.AccessControl.FileSystemAccessRule(System.Security.Principal.WindowsIdentity.GetCurrent().User!,
            System.Security.AccessControl.FileSystemRights.CreateFiles, System.Security.AccessControl.AccessControlType.Deny);
        var acl = folder.GetAccessControl();
        acl.AddAccessRule(deny);
        folder.SetAccessControl(acl);
        var s = TestEnv.FastSettings(lib);
        s.WatchMode = true;
        using var engine = new Engine(s, History.Load(Path.Combine(dir, "history.json"))) { LogPath = Path.Combine(dir, "log.txt") };
        engine.Logged += _out.WriteLine;
        var every = Engine.SweepEvery;
        try
        {
            await engine.ScanAsync();
            await engine.RunAsync(unattended: true);
            Assert.Contains(engine.NeedsYou, a => a.Key == "write" && a.Text.StartsWith("1 file(s)"));
            File.Delete(clip); // the rule refuses new files only
            var redrawn = new List<Job>();
            engine.JobChanged += redrawn.Add;
            Engine.SweepEvery = TimeSpan.Zero;
            await engine.WatchTickAsync();
            Assert.DoesNotContain(engine.NeedsYou, a => a.Key == "write");
            var job = Assert.Single(engine.Jobs);
            Assert.Equal(JobState.Failed, job.State);
            Assert.NotEqual(Engine.WriteDeniedStatus, job.Status);
            Assert.Contains(job, redrawn); // its row shows that, not the old status
            Assert.False(engine.Running);
        }
        finally
        {
            Engine.SweepEvery = every;
            acl.RemoveAccessRule(deny);
            folder.SetAccessControl(acl);
        }
    }

    [Fact]
    public async Task FolderThisPcCantChange_FixedThenScannedAgain_TheNoteGoes()
    {
        if (!OperatingSystem.IsWindows()) return;
        // The queue idle, he fixes the permissions and presses "Scan the library now" before the next re-check: the scan
        // lists the file anew (no longer refused), so only the re-check's recount can take the old note away.
        var dir = TestEnv.NewDir("cant-change-rescan");
        var lib = Path.Combine(dir, "lib");
        var clip = new MediaBuilder(dir).Seconds(61).SmallVideo().Audio("aac", 2, "eng").Build("lib/A/A.mkv");
        var folder = new DirectoryInfo(Path.GetDirectoryName(clip)!);
        var deny = new System.Security.AccessControl.FileSystemAccessRule(System.Security.Principal.WindowsIdentity.GetCurrent().User!,
            System.Security.AccessControl.FileSystemRights.CreateFiles, System.Security.AccessControl.AccessControlType.Deny);
        var acl = folder.GetAccessControl();
        acl.AddAccessRule(deny);
        folder.SetAccessControl(acl);
        var s = TestEnv.FastSettings(lib);
        s.WatchMode = true;
        using var engine = new Engine(s, History.Load(Path.Combine(dir, "history.json"))) { LogPath = Path.Combine(dir, "log.txt") };
        engine.Logged += _out.WriteLine;
        var every = Engine.SweepEvery;
        try
        {
            await engine.ScanAsync();
            await engine.RunAsync(unattended: true);
            Assert.Contains(engine.NeedsYou, a => a.Key == "write" && a.Text.StartsWith("1 file(s)"));
            acl.RemoveAccessRule(deny);
            folder.SetAccessControl(acl);
            await engine.ScanAsync();
            Assert.Equal(JobState.Pending, Assert.Single(engine.Jobs).State);
            Engine.SweepEvery = TimeSpan.Zero;
            await engine.WatchTickAsync();
            Assert.DoesNotContain(engine.NeedsYou, a => a.Key == "write");
            for (int i = 0; i < 50 && !engine.Running; i++) await Task.Delay(100);
            for (int i = 0; i < 1200 && engine.Running; i++) await Task.Delay(100);
            Assert.Equal(JobState.Done, Assert.Single(engine.Jobs).State);
        }
        finally
        {
            Engine.SweepEvery = every;
            acl.RemoveAccessRule(deny);
            folder.SetAccessControl(acl);
        }
    }

    [Fact]
    public void SwapRefusedByItsFolder_RecordedAsFailedBefore_IsTriedAgain()
    {
        // Lord of War on his NAS, recorded as failed before jobs checked their folder first: not the file's fault.
        var m = new MediaInfo { Width = 1920, Height = 1080, VideoCodec = "h264", Duration = 7300 };
        var job = new Job { Path = @"\\nas\plex\Movies\X (2005)\X.mkv", Root = @"\\nas\plex\Movies" };
        Engine.Classify(job, new FileRecord { Media = m, Outcome = Outcome.Failed,
            Note = @"Access to the path '\\nas\plex\Movies\X (2005)\X.any2hevc-tmp-PC-20b357.mkv' is denied." }, new AppSettings());
        Assert.Equal(JobState.Pending, job.State);
        Assert.Null(job.Outcome);
        // A failure of the file itself stays one.
        var other = new Job { Path = job.Path, Root = job.Root };
        Engine.Classify(other, new FileRecord { Media = m, Outcome = Outcome.Failed, Note = "Output still signals Dolby Vision without its metadata" }, new AppSettings());
        Assert.Equal(JobState.Failed, other.State);
    }

    [Fact]
    public void CheckThatRanOutOfMemory_RecordedAsFailed_IsTriedAgain()
    {
        // 11 films in his run: one runaway ffmpeg used up the PC's memory, and every whole-file check beside it failed.
        var m = new MediaInfo { Width = 3840, Height = 1600, VideoCodec = "hevc", Duration = 7343 };
        var job = new Job { Path = @"\\nas\plex\Movies\X (2017)\X.mkv", Root = @"\\nas\plex\Movies" };
        Engine.Classify(job, new FileRecord { Media = m, Outcome = Outcome.Failed, Vmaf = 95.07, Quality = 32,
            Note = "Whole-file VMAF failed: [Parsed_libvmaf_7 @ 00000000007d2d80] problem during vmaf_picture_alloc. | [fc#0 @ 000000000071ae00] " +
                   "Error while filtering: Cannot allocate memory | [fc#0 @ 000000000071ae00] Task finished with error code: -12 (Cannot allocate memory)" },
            new AppSettings());
        Assert.Equal(JobState.Pending, job.State);
        Assert.Null(job.Outcome);
        Assert.Null(job.Quality); // searched again: not the failed try's setting
    }

    [Fact]
    public void HdrMetadataTheCardsCropDropped_RecordedAsFailed_IsTriedAgain()
    {
        // 11 of his 4K HDR10 films with black bars on e844f25: the card's crop dropped their metadata, not the files' fault.
        var m = new MediaInfo { Width = 3840, Height = 2160, VideoCodec = "hevc", Duration = 9360, HasMasteringDisplay = true, HasContentLight = true };
        var job = new Job { Path = @"\\nas\plex\Movies\Dune (2021)\Dune.mkv", Root = @"\\nas\plex\Movies" };
        Engine.Classify(job, new FileRecord { Media = m, Outcome = Outcome.Failed, Quality = 30, Crop = "3840x1604",
            Note = "HDR mastering-display metadata was lost" }, new AppSettings());
        Assert.Equal(JobState.Pending, job.State);
        Assert.Null(job.Outcome);
        Assert.Null(job.Crop); // found again
        // With no crop it wasn't the card's: it stays failed.
        var other = new Job { Path = job.Path, Root = job.Root };
        Engine.Classify(other, new FileRecord { Media = m, Outcome = Outcome.Failed, Note = "HDR mastering-display metadata was lost" }, new AppSettings());
        Assert.Equal(JobState.Failed, other.State);
    }

    [Fact]
    public async Task NasOutage_MidJob_ItIsQueuedAgainWhenItsBack()
    {
        var dir = TestEnv.NewDir("outage-mid-job");
        var lib = Path.Combine(dir, "lib");
        new MediaBuilder(dir).Seconds(61).SmallVideo().Audio("aac", 2, "eng").Build("lib/A/A.mkv");
        var s = TestEnv.FastSettings(lib);
        s.WatchMode = true;
        using var engine = new Engine(s, History.Load(Path.Combine(dir, "history.json"))) { LogPath = Path.Combine(dir, "log.txt") };
        engine.Logged += _out.WriteLine;
        int moved = 0;
        // The NAS reboots during the quality search (the original isn't open then, so Windows lets the folder go).
        engine.Progress += (_, text, _) =>
        {
            if (text.StartsWith("Testing") && Interlocked.Exchange(ref moved, 1) == 0) Directory.Move(lib, lib + "-away");
        };
        await engine.ScanAsync();
        await engine.RunAsync(unattended: true);
        var job = Assert.Single(engine.Jobs);
        Assert.Equal(1, moved);
        Assert.Equal(JobState.Failed, job.State);
        Assert.Null(job.Outcome); // not the file's fault: no "failed" for him to look at

        Directory.Move(lib + "-away", lib);
        File.WriteAllText(job.TempPath!, "cut off"); // the new file of a try cut off part way stays behind
        // Cut off in its swap, and the files don't add up (a copy aside while the original is in place, which the
        // re-check leaves for him): not queued again while that swap is unfinished.
        var aside = Path.Combine(lib, Transcoder.SafetyFolderName, "A", "A.mkv");
        Directory.CreateDirectory(Path.GetDirectoryName(aside)!);
        File.Copy(job.Path, aside);
        var journal = new SwapJournal(SwapJournal.Safety, lib, job.Path, job.TempPath!, job.Path, aside, 1, 1, DateTime.UtcNow).Write(engine.JournalFolder);
        var every = Engine.SweepEvery;
        Engine.SweepEvery = TimeSpan.Zero; // a re-check on every tick
        try
        {
            await engine.WatchTickAsync();
            Assert.Equal(JobState.Failed, job.State);
            Assert.True(File.Exists(job.TempPath)); // that swap may need it
            SwapJournal.Delete(journal);
            await engine.WatchTickAsync();
        }
        finally
        {
            Engine.SweepEvery = every;
        }
        Assert.True(job.State is JobState.Pending or JobState.Working, job.Status);
        engine.StopNow();
        for (int i = 0; i < 300 && engine.Running; i++) await Task.Delay(100);
        Assert.False(engine.Running);
        Assert.Empty(Directory.GetFiles(lib, "*any2hevc-tmp*", SearchOption.AllDirectories)); // the cut-off try's too
    }

    [Fact]
    public async Task FileTheScanCouldntRead_IsReadAgainByTheReCheck_OnceItsBack()
    {
        var dir = TestEnv.NewDir("unread-at-scan");
        var lib = Path.Combine(dir, "lib");
        var src = new MediaBuilder(dir).Seconds(61).SmallVideo().Audio("aac", 2, "eng").Build("lib/A/A.mkv");
        var s = TestEnv.FastSettings(lib);
        s.WatchMode = true;
        var history = History.Load(Path.Combine(dir, "history.json"));
        using (var before = new Engine(s, history) { LogPath = Path.Combine(dir, "log.txt") }) await before.ScanAsync();
        history.Peek(src)!.Media!.ProbeVersion = MediaInfo.CurrentProbeVersion - 1; // read by the build before this one
        using var engine = new Engine(s, history) { LogPath = Path.Combine(dir, "log.txt") };
        engine.Logged += _out.WriteLine;
        using (new FileStream(src, FileMode.Open, FileAccess.Read, FileShare.None)) // the NAS drops while the scan reads it again
            await engine.ScanAsync();
        var job = Assert.Single(engine.Jobs);
        Assert.Equal(JobState.Failed, job.State);
        Assert.Null(job.Outcome);
        var every = Engine.SweepEvery;
        Engine.SweepEvery = TimeSpan.Zero;
        try { await engine.WatchTickAsync(); }
        finally { Engine.SweepEvery = every; }
        Assert.True(job.State is JobState.Pending or JobState.Working, job.Status);
        Assert.Equal(MediaInfo.CurrentProbeVersion, history.Peek(src)!.Media!.ProbeVersion);
        engine.StopNow();
        for (int i = 0; i < 300 && engine.Running; i++) await Task.Delay(100);
        Assert.False(engine.Running);
    }

    [Fact]
    public async Task ASwapTheNasCutOff_IsUndoneByTheReCheck_NotLeftHiddenUntilTheNextStart()
    {
        var dir = TestEnv.NewDir("swap-cut-sweep");
        var lib = Path.Combine(dir, "lib");
        var src = new MediaBuilder(dir).Seconds(61).SmallVideo().Audio("aac", 2, "eng").Build("lib/A/A.mkv");
        var s = TestEnv.FastSettings(lib);
        s.WatchMode = true;
        using var engine = new Engine(s, History.Load(Path.Combine(dir, "history.json"))) { LogPath = Path.Combine(dir, "log.txt") };
        engine.Logged += _out.WriteLine;
        await engine.ScanAsync();
        var job = Assert.Single(engine.Jobs);
        // Its swap: the original went into the safety net, then the NAS dropped. The move back failed too, so the job
        // ended "not reachable" with its journal kept and its new file cleared away.
        var aside = Path.Combine(lib, Transcoder.SafetyFolderName, "A", "A.mkv");
        Directory.CreateDirectory(Path.GetDirectoryName(aside)!);
        File.Move(src, aside);
        var journal = new SwapJournal(SwapJournal.Safety, lib, src, Path.Combine(lib, "A", "A.any2hevc-tmp-PC-abcdef.mkv"), src, aside,
            new FileInfo(aside).Length, 1, DateTime.UtcNow).Write(engine.JournalFolder);
        (job.State, job.Outcome, job.Status) = (JobState.Failed, null, "Not reachable");

        var every = Engine.SweepEvery;
        Engine.SweepEvery = TimeSpan.Zero;
        try { await engine.WatchTickAsync(); } // the 10-minute re-check, the app still running
        finally { Engine.SweepEvery = every; }
        Assert.True(File.Exists(src)); // back in his library now, not at the next start
        Assert.False(File.Exists(aside));
        Assert.False(File.Exists(journal));
        Assert.True(job.State is JobState.Pending or JobState.Working, job.Status); // and converted again
        engine.StopNow();
        for (int i = 0; i < 300 && engine.Running; i++) await Task.Delay(100);
        Assert.False(engine.Running);
    }

    [Fact]
    public async Task AnEmptyFile_IsNotReadAgainByEveryReCheck_UntilItChanges()
    {
        var dir = TestEnv.NewDir("blank-sweep");
        var lib = Path.Combine(dir, "lib");
        var blank = Path.Combine(lib, "Show", "Season 01", "Show - S01E01.mkv");
        Directory.CreateDirectory(Path.GetDirectoryName(blank)!);
        File.WriteAllBytes(blank, new byte[2 << 20]); // all zeros, as on his NAS
        var s = TestEnv.FastSettings(lib);
        s.WatchMode = true;
        var historyFile = Path.Combine(dir, "history.json");
        var logFile = Path.Combine(dir, "log.txt");
        using var engine = new Engine(s, History.Load(historyFile)) { LogPath = logFile };
        engine.Logged += _out.WriteLine;
        bool NoticedAsNew() => File.ReadAllLines(logFile).Any(l => l.Contains("  New file: ") && l.Contains("download it again"));
        await engine.ScanAsync();
        Assert.Contains("download it again", Assert.Single(engine.Jobs).Status);

        async Task ReCheck()
        {
            var (every, settle) = (Engine.SweepEvery, Engine.Settle);
            try
            {
                Engine.SweepEvery = TimeSpan.Zero;
                Engine.Settle = TimeSpan.Zero;
                await engine.WatchTickAsync(); // the 10-minute re-check
                Engine.SweepEvery = TimeSpan.FromHours(1);
                await engine.WatchTickAsync(); // then the ticks that queue what settled
                await engine.WatchTickAsync();
            }
            finally { (Engine.SweepEvery, Engine.Settle) = (every, settle); }
        }
        await engine.WatchTickAsync(); // the hourly purge, out of the way
        var saved = File.GetLastWriteTimeUtc(historyFile);
        await ReCheck();
        Assert.False(NoticedAsNew());

        File.WriteAllBytes(blank, new byte[3 << 20]); // downloaded again (here: still zeros)
        await ReCheck();
        Assert.True(NoticedAsNew());
        Assert.Equal(saved, File.GetLastWriteTimeUtc(historyFile)); // reading it changed nothing to save
    }

    [Fact]
    public async Task DriveFailingEveryTry_IsGivenUpOnAfterThree_AndHeIsTold()
    {
        var dir = TestEnv.NewDir("outage-thrice");
        var lib = Path.Combine(dir, "lib");
        new MediaBuilder(dir).Seconds(61).SmallVideo().Audio("aac", 2, "eng").Build("lib/A/A.mkv");
        var s = TestEnv.FastSettings(lib);
        s.WatchMode = true;
        using var engine = new Engine(s, History.Load(Path.Combine(dir, "history.json"))) { LogPath = Path.Combine(dir, "log.txt") };
        engine.Logged += _out.WriteLine;
        int cuts = 0;
        // A disk that drops out at the same place every time.
        engine.Progress += (_, text, _) =>
        {
            if (text.StartsWith("Testing") && Directory.Exists(lib)) { Directory.Move(lib, lib + "-away"); cuts++; }
        };
        var every = Engine.SweepEvery;
        Engine.SweepEvery = TimeSpan.Zero;
        try
        {
            await engine.ScanAsync();
            var job = Assert.Single(engine.Jobs);
            await engine.RunAsync(unattended: true);
            for (int i = 0; i < 2; i++)
            {
                Directory.Move(lib + "-away", lib);
                await engine.WatchTickAsync(); // back in the queue, which starts by itself
                Assert.True(engine.Running, job.Status);
                for (int t = 0; t < 600 && engine.Running; t++) await Task.Delay(100);
            }
            Assert.Equal(3, cuts);
            Assert.Equal(Outcome.Failed, job.Outcome);
            Assert.Contains(engine.NeedsYou, a => a.Key == "drive:" + job.Path);

            Directory.Move(lib + "-away", lib);
            await engine.WatchTickAsync();
            Assert.False(engine.Running); // given up on: not queued again by itself
            Assert.Equal(JobState.Failed, job.State);

            // He checked the drive and queues it again: the cut-off try's new file goes.
            File.WriteAllText(job.TempPath!, "cut off");
            engine.Retry(new[] { job });
            Assert.Equal(JobState.Pending, job.State);
            Assert.False(File.Exists(job.TempPath));
        }
        finally
        {
            Engine.SweepEvery = every;
        }
    }

    [Theory]
    [InlineData("Couldn't read the whole original (is the drive or network OK?): [in#0/matroska @ 0x55] Error during demuxing: Input/output error", true)]
    [InlineData("Whole-file VMAF failed: [in#1/matroska @ 0x1] Read error at pos. 123 (I/O error) | Conversion failed!", true)]
    [InlineData("Encode failed: [out#0/matroska @ 0x1] Error writing trailer: No space left on device | Conversion failed!", true)]
    [InlineData("There is not enough space on the disk. : 'D:\\.any2hevc-copies\\1\\2\\work\\subs\\eng.srt'", true)]
    [InlineData("Encode failed: [libx265 @ 0x1] Cannot open libx265 encoder | Conversion failed!", false)]
    [InlineData("Encode failed: [in#0/matroska @ 0x1] Error during demuxing: Invalid data found when processing input | Conversion failed!", false)]
    [InlineData("The new file has decoding errors: [hevc @ 0x2] Could not find ref with POC 12", false)]
    // ffmpeg 8's last lines when the encoder won't start: "...thread with return code -22 (Invalid argument)" isn't a read.
    [InlineData("Encode failed: [vost#0:0/hevc_nvenc @ 0x1] Could not open encoder before EOF | [vost#0:0/hevc_nvenc @ 0x1] Task finished with error code: -22 (Invalid argument) | " +
                "[vost#0:0/hevc_nvenc @ 0x1] Terminating thread with return code -22 (Invalid argument) | [out#0/matroska @ 0x1] Nothing was written into output file, because at least one of its streams received no packets.", false)]
    public void DriveFailures_AreToldByTheirError_WhenTheShareIsBackAlready(string error, bool drive)
    {
        var here = typeof(EngineFixTests).Assembly.Location; // a file that's there
        Assert.Equal(drive, Engine.DriveFailed(new InvalidOperationException(error), new Job { Path = here, Root = Path.GetDirectoryName(here)! }));
    }

    [Fact]
    public async Task DriveGoneRightAfterTheSwap_TheResultIsStillSaved()
    {
        var dir = TestEnv.NewDir("record-fails");
        var lib = Path.Combine(dir, "lib");
        new MediaBuilder(dir).Seconds(61).SmallVideo().Audio("aac", 2, "eng").Build("lib/A/A.mkv");
        var s = TestEnv.FastSettings(lib);
        s.SafetyNetFiles = 5; // the original is moved aside, with a journal
        // On one thread like the app's, the log line is handled before the job's end is.
        await new UiThread().Run(async () =>
        {
            using var engine = new Engine(s, History.Load(Path.Combine(dir, "history.json"))) { LogPath = Path.Combine(dir, "log.txt") };
            // The NAS drops just after the swap, before the result is saved.
            engine.Logged += l =>
            {
                _out.WriteLine(l);
                if (!l.Contains("  done:")) return;
                for (int i = 0; ; i++)
                    try { Directory.Move(lib, lib + "-away"); return; }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException && i < 50) { Thread.Sleep(100); } // a virus scan's look
            };
            await engine.ScanAsync();
            await engine.RunAsync(unattended: true);
            var job = Assert.Single(engine.Jobs);
            Assert.False(Directory.Exists(lib));
            Assert.Equal(JobState.Done, job.State);
            Assert.Empty(Directory.GetFiles(engine.JournalFolder)); // saved anyway: no swap left to finish

            Directory.Move(lib + "-away", lib);
            var rec = engine.History.Get(job.Path, new FileInfo(job.Path)); // this very file
            Assert.Equal(Outcome.Done, rec?.Outcome);
            Assert.NotNull(rec!.SafetyPath); // so its safety copy goes when its days are up
            await engine.ScanAsync(); // the next start
            Assert.Equal(JobState.Done, Assert.Single(engine.Jobs).State);
        });
    }

    [Fact]
    public async Task Watchers_ComeBack_AfterAnError_AndForAFolderThatWasAway()
    {
        if (!OperatingSystem.IsWindows()) return; // how Windows stops a watcher after an error
        var dir = TestEnv.NewDir("rearm");
        var nas = Directory.CreateDirectory(Path.Combine(dir, "nas")).FullName;
        var usb = Path.Combine(dir, "usb"); // not plugged in when watching starts
        var s = TestEnv.FastSettings(nas);
        s.Folders.Add(usb);
        s.WatchMode = true;
        var settle = Engine.Settle;
        Engine.Settle = TimeSpan.Zero;
        try
        {
            await new UiThread().Run(async () =>
            {
                using var engine = new Engine(s, History.Load(Path.Combine(dir, "h.json"))) { LogPath = Path.Combine(dir, "log.txt") };
                var log = new List<string>();
                engine.Logged += l => { log.Add(l); _out.WriteLine(l); };
                Task<string> Clip(string name) => Task.Run(() => new MediaBuilder(dir).Seconds(2).Build(name));
                bool Listed(string path) => engine.Jobs.Any(j => j.Path.Equals(path, StringComparison.OrdinalIgnoreCase));
                async Task Until(Func<bool> done)
                {
                    for (var start = DateTime.UtcNow; !done(); await Task.Delay(100))
                    {
                        Assert.True(DateTime.UtcNow - start < TimeSpan.FromSeconds(15), "timed out:\n" + string.Join("\n", log));
                        await engine.WatchTickAsync();
                    }
                }

                engine.StartWatching();
                Directory.Delete(nas); // the NAS reboots: its watcher gets an error
                await Until(() => log.Any(l => l.Contains("Watcher error")));
                Directory.CreateDirectory(nas);
                Directory.CreateDirectory(usb); // and the USB drive is plugged in
                var before = await Clip("nas/Before.mkv");
                await Until(() => Listed(before)); // found by the re-check the error asked for
                var onNas = await Clip("nas/After.mkv");
                var onUsb = await Clip("usb/After.mkv");
                await Until(() => Listed(onNas) && Listed(onUsb)); // no re-check is due for 10 minutes: only a watcher sees these
            });
        }
        finally
        {
            Engine.Settle = settle;
        }
    }
}
