using Any2Hevc.Ai;
using Any2Hevc.Subs;
using Xunit;
using Xunit.Abstractions;

namespace Any2Hevc.Tests;

/// <summary>Files on a network share are worked on from a copy on a local disk (see <see cref="Staging"/>).</summary>
[Collection("ffmpeg")] // Staging's switches are shared by the whole process
public class StagingTests
{
    readonly ITestOutputHelper _out;
    public StagingTests(ITestOutputHelper o) { _out = o; TestEnv.Init(); }

    [Fact]
    public async Task ANetworkFile_IsReadOnce_ThenEverythingWorksOnTheLocalCopy()
    {
        var dir = TestEnv.NewDir("staged");
        var src = new MediaBuilder(dir).Seconds(6).Audio("aac", 2, "eng").Srt("eng", "English").Build("lib/Movie (2020)/Movie (2020).mkv");
        var s = TestEnv.FastSettings(Path.Combine(dir, "lib"));
        var job = new Job { Path = src, Root = s.Folders[0], Media = await MediaInfo.ProbeAsync(src, default), OriginalLanguage = "eng" };
        FileStream? held = null;
        string? copy = null;
        var log = new List<string>();
        var t = new Transcoder(s, EncoderKind.X265, l =>
        {
            _out.WriteLine(l);
            log.Add(l);
            // Once copied, nothing may read the original until the new file goes back: a tool that tried would fail the job.
            if (l.Contains("copied to") && held is null) { copy = job.LocalCopy; held = new FileStream(src, FileMode.Open, FileAccess.Read, FileShare.Delete); }
        }, (text, _) => { if (text.StartsWith("Copying the new file back")) held?.Dispose(); });
        Staging.Always = true;
        try { await t.ProcessAsync(job, default); }
        finally { Staging.Always = false; held?.Dispose(); }

        Assert.Equal(JobState.Done, job.State);
        Assert.NotNull(copy);
        Assert.Contains(Staging.FolderName, copy);
        Assert.False(Directory.Exists(Path.GetDirectoryName(copy))); // its copy, new file and samples are gone
        Assert.Null(job.LocalCopy);
        var o = await MediaInfo.ProbeAsync(src, default);
        Assert.Equal("hevc", o.VideoCodec);
        Assert.Equal("eng", Assert.Single(o.Subtitles).Language);
        Assert.NotNull(job.FullVmaf);
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(src)!, "*any2hevc-tmp*"));
    }

    [Fact]
    public async Task ASubtitleOnlyJob_OnANetworkFile_WorksOnALocalCopyToo()
    {
        // Its subtitles are read out, ffmpeg reads it twice (the kept track gets a reader of its own beside the made Arabic)
        // and the check reads both files: from the NAS, five reads of every file over his 1 Gbit link.
        var dir = TestEnv.NewDir("staged-subs");
        var src = new MediaBuilder(dir).Seconds(61).SmallVideo().Audio("aac", 2, "eng").Srt("eng", events: 6)
            .Build("lib/Movie (2020)/Movie (2020).mkv");
        var s = TestEnv.FastSettings(Path.Combine(dir, "lib"));
        // Converted earlier, without the AI: no Arabic yet.
        var first = new Job { Path = src, Root = s.Folders[0], Media = await MediaInfo.ProbeAsync(src, default), OriginalLanguage = "eng" };
        await new Transcoder(s, EncoderKind.X265, _out.WriteLine, (_, _) => { }).ProcessAsync(first, default);
        Assert.Equal(JobState.Done, first.State);
        using var fake = new FakeAi { Translate = t => "عربي " + t };
        var job = new Job { Path = src, Root = s.Folders[0], Media = await MediaInfo.ProbeAsync(src, default), OriginalLanguage = "eng", SubtitlesOnly = true };
        FileStream? held = null;
        string? copy = null;
        var t = new Transcoder(s, EncoderKind.X265, l =>
        {
            _out.WriteLine(l);
            // Once copied, nothing may read the original until the new file goes back.
            if (l.Contains("copied to") && held is null) { copy = job.LocalCopy; held = new FileStream(src, FileMode.Open, FileAccess.Read, FileShare.Delete); }
        }, (text, _) => { if (text.StartsWith("Copying the new file back")) held?.Dispose(); })
        {
            SubTools = new SubtitleTools { Ai = new AiClient(fake.Url, "k"), Glossaries = new Glossaries(Path.Combine(dir, "g")) },
        };
        Staging.Always = true;
        try { await t.ProcessAsync(job, default); }
        finally { Staging.Always = false; held?.Dispose(); }

        Assert.Equal(JobState.Done, job.State);
        Assert.NotNull(copy);
        Assert.False(Directory.Exists(Path.GetDirectoryName(copy))); // its copy and new file are gone
        Assert.Null(job.LocalCopy);
        Assert.Equal(new[] { "eng", "ara" }, (await MediaInfo.ProbeAsync(src, default)).Subtitles.Select(x => x.Language));
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(src)!, "*any2hevc-tmp*"));
    }

    [Fact]
    public async Task ACopyBackThatFails_IsTriedAgain_WithTheCheckedNewFileKept()
    {
        var dir = TestEnv.NewDir("copyback-retry");
        var src = new MediaBuilder(dir).Seconds(6).Audio("aac", 2, "eng").Build("lib/Movie (2020)/Movie (2020).mkv");
        var s = TestEnv.FastSettings(Path.Combine(dir, "lib"));
        var job = new Job { Path = src, Root = s.Folders[0], Media = await MediaInfo.ProbeAsync(src, default), OriginalLanguage = "eng" };
        var log = new List<string>();
        var t = new Transcoder(s, EncoderKind.X265, l =>
        {
            _out.WriteLine(l);
            log.Add(l);
            // The NAS refuses the first copy back (here: something in the way of its name, which the next try clears).
            if (l.Contains("copied to")) File.WriteAllText(job.TempPath!, "in the way");
        }, (_, _) => { });
        var wait = Transcoder.CopyBackWait;
        Staging.Always = true;
        Transcoder.CopyBackWait = TimeSpan.FromSeconds(1);
        try { await t.ProcessAsync(job, default); }
        finally { Staging.Always = false; Transcoder.CopyBackWait = wait; }

        Assert.Equal(JobState.Done, job.State);
        Assert.Single(log, l => l.Contains("trying again"));
        Assert.Single(log, l => l.Contains("copied to")); // nothing was done again but the copy back
        Assert.Equal("hevc", (await MediaInfo.ProbeAsync(src, default)).VideoCodec);
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(src)!, "*any2hevc-tmp*"));
    }

    [Fact]
    public async Task ACopyBackCutOffByAFullShare_WaitsForRoom()
    {
        // Another program filled the share while the film was worked on: the cut-off copy back counted as the drive's fault,
        // tried again in place for half an hour, then a strike (three failed the file for good).
        var dir = TestEnv.NewDir("copyback-full");
        var src = new MediaBuilder(dir).Seconds(6).Audio("aac", 2, "eng").Build("lib/Movie (2020)/Movie (2020).mkv");
        var s = TestEnv.FastSettings(Path.Combine(dir, "lib"));
        var job = new Job { Path = src, Root = s.Folders[0], Media = await MediaInfo.ProbeAsync(src, default), OriginalLanguage = "eng" };
        long free = long.MaxValue;
        var log = new List<string>();
        var t = new Transcoder(s, EncoderKind.X265, l =>
        {
            _out.WriteLine(l);
            log.Add(l);
            if (!l.Contains("copied to")) return;
            File.WriteAllText(job.TempPath!, "in the way"); // the copy back is cut off
            free = 1L << 30; // the share is full now
        }, (_, _) => { }) { FreeSpace = _ => free };
        var wait = Transcoder.CopyBackWait;
        Staging.Always = true;
        Transcoder.CopyBackWait = TimeSpan.FromSeconds(1);
        NoRoomException e;
        try { e = await Assert.ThrowsAsync<NoRoomException>(() => t.ProcessAsync(job, default)); }
        finally { Staging.Always = false; Transcoder.CopyBackWait = wait; }

        Assert.DoesNotContain(log, l => l.Contains("trying again"));
        // Done again from the start: it waits for what its start holds, not for its new file (else queued too early, refused).
        Assert.Equal((long)(job.Media!.Size * 1.1) + (1L << 30), e.Needed);
        Assert.NotEqual("hevc", (await MediaInfo.ProbeAsync(src, default)).VideoCodec); // the original stays
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(src)!, "*any2hevc-tmp*"));
    }

    [Fact]
    public async Task ASubtitleJobsCopyBackCutOffByAFullShare_WaitsForRoom()
    {
        var dir = TestEnv.NewDir("subs-copyback-full");
        var src = new MediaBuilder(dir).Seconds(61).SmallVideo().Audio("aac", 2, "eng").Srt("eng", events: 6)
            .Build("lib/Movie (2020)/Movie (2020).mkv");
        var s = TestEnv.FastSettings(Path.Combine(dir, "lib"));
        // Converted earlier, without the AI: no Arabic yet.
        var first = new Job { Path = src, Root = s.Folders[0], Media = await MediaInfo.ProbeAsync(src, default), OriginalLanguage = "eng" };
        await new Transcoder(s, EncoderKind.X265, _out.WriteLine, (_, _) => { }).ProcessAsync(first, default);
        Assert.Equal(JobState.Done, first.State);
        using var fake = new FakeAi { Translate = x => "عربي " + x };
        var job = new Job { Path = src, Root = s.Folders[0], Media = await MediaInfo.ProbeAsync(src, default), OriginalLanguage = "eng", SubtitlesOnly = true };
        long free = long.MaxValue;
        var log = new List<string>();
        var t = new Transcoder(s, EncoderKind.X265, l =>
        {
            _out.WriteLine(l);
            log.Add(l);
            if (!l.Contains("copied to")) return;
            File.WriteAllText(job.TempPath!, "in the way"); // the copy back is cut off
            free = 1L << 30; // the share is full now
        }, (_, _) => { })
        {
            FreeSpace = _ => free, SubTools = new SubtitleTools { Ai = new AiClient(fake.Url, "k"), Glossaries = new Glossaries(Path.Combine(dir, "g")) },
        };
        var before = FileStamp.Of(src);
        var wait = Transcoder.CopyBackWait;
        Staging.Always = true;
        Transcoder.CopyBackWait = TimeSpan.FromSeconds(1);
        NoRoomException e;
        try { e = await Assert.ThrowsAsync<NoRoomException>(() => t.ProcessAsync(job, default)); }
        finally { Staging.Always = false; Transcoder.CopyBackWait = wait; }

        Assert.DoesNotContain(log, l => l.Contains("trying again"));
        // Done again from the start: it waits for what its start holds (the converted file's size), not for its new file.
        Assert.Equal((long)(job.Media!.Size * 1.1) + (1L << 30), e.Needed);
        Assert.Equal(before, FileStamp.Of(src));
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(src)!, "*any2hevc-tmp*"));
    }

    [Fact]
    public async Task ACopyBackWhileTheNasIsOff_WaitsForIt_WithoutSpendingItsTries()
    {
        var dir = TestEnv.NewDir("copyback-away");
        var src = new MediaBuilder(dir).Seconds(6).Audio("aac", 2, "eng").Build("lib/Movie (2020)/Movie (2020).mkv");
        var s = TestEnv.FastSettings(Path.Combine(dir, "lib"));
        var root = s.Folders[0];
        var job = new Job { Path = src, Root = root, Media = await MediaInfo.ProbeAsync(src, default), OriginalLanguage = "eng" };
        var log = new List<string>();
        int waits = 0;
        var t = new Transcoder(s, EncoderKind.X265, l =>
        {
            _out.WriteLine(l);
            log.Add(l);
            if (l.Contains("copied to")) File.WriteAllText(job.TempPath!, "in the way"); // the first copy back fails
            if (!l.Contains("trying again")) return;
            // Then the NAS is off for longer than all the tries would last, and comes back.
            if (++waits == 1) MoveDir(root, root + "-off");
            if (waits == 9) MoveDir(root + "-off", root);
        }, (_, _) => { });
        var wait = Transcoder.CopyBackWait;
        Staging.Always = true;
        Transcoder.CopyBackWait = TimeSpan.FromSeconds(1);
        try { await t.ProcessAsync(job, default); }
        finally { Staging.Always = false; Transcoder.CopyBackWait = wait; if (Directory.Exists(root + "-off")) MoveDir(root + "-off", root); }

        Assert.Equal(JobState.Done, job.State);
        Assert.Equal(9, waits);
        Assert.Single(log, l => l.Contains("copied to")); // nothing was done again but the copy back
        Assert.Equal("hevc", (await MediaInfo.ProbeAsync(src, default)).VideoCodec);
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(src)!, "*any2hevc-tmp*"));
    }

    // A scanner can hold a new file in the folder for a moment.
    static void MoveDir(string from, string to)
    {
        for (int i = 0; ; i++)
            try { Directory.Move(from, to); return; }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException && i < 100) { Thread.Sleep(100); }
    }

    [Fact]
    public void AFileStillBeingWritten_TakesItsRoomSoFar()
    {
        var dir = TestEnv.NewDir("sizeof");
        using var fs = new FileStream(Path.Combine(dir, "new.any2hevc-tmp.mkv"), FileMode.CreateNew, FileAccess.Write, FileShare.Read);
        fs.Write(new byte[8 << 20]);
        fs.Flush(); // as an encoder writes: open, nothing closed yet
        Assert.True(Staging.SizeOf(dir) >= 8 << 20);
    }

    [Fact]
    public async Task SubtitlesCutOffByAReadError_NeverPassAsTheWholeTrack()
    {
        var dir = TestEnv.NewDir("cutoff-subs");
        var src = new MediaBuilder(dir).Seconds(30).Audio("aac", 2, "eng").Srt("eng", "English", events: 10).Build("lib/A/A.mkv");
        var index = Assert.Single((await MediaInfo.ProbeAsync(src, default)).Subtitles).Index;
        var work = Directory.CreateDirectory(Path.Combine(dir, "work")).FullName;
        Assert.Equal(10, (await Subs.Workshop.ExtractTextAsync(src, index, false, work, default))!.Events.Count);
        // A subtitle-only job reads the NAS itself: here the file stops being readable half way, as when the NAS drops.
        using var fs = new FileStream(src, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        fs.Lock(fs.Length / 2, fs.Length / 4);
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => Subs.Workshop.ExtractTextAsync(src, index, false, work, default));
        _out.WriteLine(ex.Message);
    }

    [Fact]
    public async Task ACopyThatBreaksOff_IsTheDrivesFault()
    {
        var dir = TestEnv.NewDir("copyfail");
        var gone = Path.Combine(dir, "gone.mkv");
        var ex = await Assert.ThrowsAsync<NetworkCopyException>(() =>
            Staging.CopyAsync(gone, Path.Combine(dir, "copy.mkv"), readBack: false, "Copying", (_, _) => { }, default));
        // Tried again later like a NAS that dropped mid-encode (here the original and its folder are fine), not marked failed for good.
        File.WriteAllText(Path.Combine(dir, "here.mkv"), "x");
        Assert.True(Engine.DriveFailed(ex, new Job { Path = Path.Combine(dir, "here.mkv"), Root = dir }));

        var from = Path.Combine(dir, "new.mkv");
        await File.WriteAllBytesAsync(from, Enumerable.Range(0, 40 << 20).Select(i => (byte)(i * 7)).ToArray());
        var to = Path.Combine(dir, "back.mkv");
        await Staging.CopyAsync(from, to, readBack: true, "Copying", (_, _) => { }, default);
        Assert.Equal(await File.ReadAllBytesAsync(from), await File.ReadAllBytesAsync(to));
    }

    [Fact]
    public async Task JobsWaitForRoomOnALocalDisk_AndReadOverTheNetworkOnlyWhenNoDiskEverHasIt()
    {
        var disks = DriveInfo.GetDrives().Where(d => d.DriveType == DriveType.Fixed && d.IsReady).OrderByDescending(d => d.AvailableFreeSpace).ToList();
        long most = disks[0].AvailableFreeSpace;
        var margin = Staging.Margin;
        // The emptiest disk alone: another with about as much room took the second job (his D: and E: came within 1 GB
        // of each other once his app's copies were gone).
        var others = disks.Skip(1).Select(d => d.RootDirectory.FullName).Where(Staging.Refused.Add).ToList();
        try
        {
            Staging.Margin = most - (3L << 30); // the emptiest disk has room for one 2 GB job
            var first = await Staging.ReserveAsync(2L << 30, () => { }, default);
            Assert.NotNull(first);
            bool waited = false;
            var second = Staging.ReserveAsync(2L << 30, () => waited = true, default);
            await Task.Delay(1000);
            Assert.False(second.IsCompleted); // the first job's room is kept for it, though it wrote nothing yet
            Assert.True(waited);
            first!.Dispose();
            using var next = await second.WaitAsync(TimeSpan.FromSeconds(30));
            Assert.NotNull(next);
            Assert.Null(await Staging.ReserveAsync(1L << 50, () => { }, default));
        }
        finally
        {
            Staging.Margin = margin;
            Staging.Refused.ExceptWith(others);
            Staging.Clean();
        }
    }

    [Fact]
    public async Task WorkFoldersOfAJobCutOff_GoAtTheNextStart_NotAnotherDataFoldersOnes()
    {
        // A kill skips the removal of a job's work folders on the system disk (its own without a local copy, the check's):
        // they piled up (14 GB on his C:). Only this app's own go: a test copy beside it has another data folder.
        var dir = TestEnv.NewDir("tempwork");
        var src = new MediaBuilder(dir).Seconds(4).Audio("aac", 2, "eng").Build("lib/Movie (2020)/Movie (2020).mkv");
        var s = TestEnv.FastSettings(Path.Combine(dir, "lib"));
        var job = new Job { Path = src, Root = s.Folders[0], Media = await MediaInfo.ProbeAsync(src, default), OriginalLanguage = "eng" };
        var seen = new HashSet<string>();
        await new Transcoder(s, EncoderKind.X265, _out.WriteLine, (_, _) =>
        {
            try { foreach (var d in Directory.EnumerateDirectories(Staging.TempRoot)) lock (seen) seen.Add(Path.GetFileName(d)); }
            catch (DirectoryNotFoundException) { }
        }).ProcessAsync(job, default);
        Assert.Equal(JobState.Done, job.State);
        Assert.Contains(seen, n => !n.StartsWith("verify-")); // the job's work folder is where the next start looks
        Assert.Contains(seen, n => n.StartsWith("verify-")); // and so is the check's

        var cutOff = Path.Combine(Staging.TempRoot, Guid.NewGuid().ToString("N"));
        var others = Path.Combine(Path.GetDirectoryName(Staging.TempRoot)!, "0THER0DATA", Guid.NewGuid().ToString("N"));
        foreach (var d in new[] { cutOff, others })
        {
            Directory.CreateDirectory(d);
            File.WriteAllText(Path.Combine(d, "samples.mkv"), "x");
        }
        try
        {
            Staging.Clean();
            Assert.False(Directory.Exists(cutOff));
            Assert.True(File.Exists(Path.Combine(others, "samples.mkv")));
        }
        finally { Directory.Delete(Path.GetDirectoryName(others)!, true); }
    }
}
