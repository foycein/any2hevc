using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.Loader;
using System.Text.Json.Nodes;
using Any2Hevc.Ai;
using Xunit;
using Xunit.Abstractions;

namespace Any2Hevc.Tests;

/// <summary>Twelve files at once: the graphics card's encoder places, the instant pause, Dolby Vision 5 originals kept.</summary>
[Collection("ffmpeg")]
public class SpeedAndPauseTests
{
    readonly ITestOutputHelper _out;
    public SpeedAndPauseTests(ITestOutputHelper o) { _out = o; TestEnv.Init(); }

    static async Task Until(Func<bool> done, int seconds = 30)
    {
        for (var start = DateTime.UtcNow; !done(); await Task.Delay(5))
            Assert.True(DateTime.UtcNow - start < TimeSpan.FromSeconds(seconds), "timed out");
    }

    /// <summary>"hevc_qsv" / "hevc_amf" as the null output's name: the run counts as a GPU encode without using a card.</summary>
    static string[] FakeEncode(double seconds, string encoder = "hevc_qsv") => new[]
    {
        "-hide_banner", "-nostdin", "-re", "-f", "lavfi", "-i", $"testsrc2=s=64x64:r=25:d={Tools.Str(seconds)}", "-f", "null", encoder,
    };

    [Fact]
    public async Task GpuEncodes_TwelveAtMost_TheRestWaitTheirTurn()
    {
        var seen = new PauseGate(); // never paused: it lists the tools running, from their start to their exit
        PauseGate.Current = seen;
        var all = Task.WhenAll(Enumerable.Range(0, Tools.GpuEncoderPlaces + 3).Select(_ => Tools.RunAsync(Tools.FFmpeg!, FakeEncode(2), default)));
        int most = 0;
        for (; !all.IsCompleted; await Task.Delay(5)) most = Math.Max(most, seen.Pids().Length);
        Assert.All(await all, r => Assert.Equal(0, r.ExitCode));
        Assert.Equal(Tools.GpuEncoderPlaces, most);
    }

    [Fact]
    public async Task GpuEncode_TurnedAwayByTheCard_IsRunAgain()
    {
        var dir = TestEnv.NewDir("gpuretry");
        var clip = new MediaBuilder(dir).Seconds(1).Build("clip.mkv");
        // ffmpeg prints the input's name in its error, so this name reads like the card's refusal until the file is there.
        var input = Path.Combine(dir, "OpenEncodeSessionEx failed (21).mkv");
        string[] Args(string i) => new[] { "-hide_banner", "-nostdin", "-i", i, "-f", "null", "hevc_qsv" };
        var (every, limit) = (Tools.GpuRetryEvery, Tools.GpuRetryFor);
        Tools.GpuRetryEvery = TimeSpan.FromMilliseconds(100);
        try
        {
            var run = Tools.RunAsync(Tools.FFmpeg!, Args(input), default);
            await Task.Delay(1500);
            Assert.False(run.IsCompleted); // one try takes a fraction of a second: it was tried again
            File.Copy(clip, input);
            Assert.Equal(0, (await run.WaitAsync(TimeSpan.FromSeconds(30))).ExitCode);

            // Any other failure comes back at once.
            Tools.GpuRetryEvery = TimeSpan.FromMinutes(1);
            var t = Stopwatch.StartNew();
            Assert.NotEqual(0, (await Tools.RunAsync(Tools.FFmpeg!, Args(Path.Combine(dir, "missing.mkv")), default)).ExitCode);
            Assert.True(t.Elapsed < TimeSpan.FromSeconds(30));

            // A refusal that lasts is given up on, and the failure returned.
            Tools.GpuRetryEvery = TimeSpan.FromMilliseconds(100);
            Tools.GpuRetryFor = TimeSpan.FromMilliseconds(500);
            File.Delete(input);
            Assert.NotEqual(0, (await Tools.RunAsync(Tools.FFmpeg!, Args(input), default).WaitAsync(TimeSpan.FromSeconds(30))).ExitCode);
        }
        finally { (Tools.GpuRetryEvery, Tools.GpuRetryFor) = (every, limit); }
    }

    [Fact]
    public async Task GpuPlace_WaitCanBeCancelled_AndOtherToolsNeverWait()
    {
        var seen = new PauseGate(); // never paused: it lists the tools running
        PauseGate.Current = seen;
        using var stop = new CancellationTokenSource();
        var full = Enumerable.Range(0, Tools.GpuEncoderPlaces).Select(_ => Tools.RunAsync(Tools.FFmpeg!, FakeEncode(60, "hevc_amf"), stop.Token)).ToList();
        try
        {
            Assert.Equal(Tools.GpuEncoderPlaces, seen.Pids().Length); // every place taken
            using var cancel = new CancellationTokenSource();
            var waiting = Tools.RunAsync(Tools.FFmpeg!, FakeEncode(1, "hevc_amf"), cancel.Token);
            // Not a GPU encode: it never waits for a place.
            Assert.Equal(0, (await Tools.RunAsync(Tools.FFmpeg!, new[] { "-hide_banner", "-version" }, default).WaitAsync(TimeSpan.FromSeconds(30))).ExitCode);
            Assert.False(waiting.IsCompleted);
            Assert.Equal(Tools.GpuEncoderPlaces, seen.Pids().Length); // the 13th never started
            cancel.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting).WaitAsync(TimeSpan.FromSeconds(10));
        }
        finally
        {
            stop.Cancel();
            foreach (var r in full) await Assert.ThrowsAnyAsync<OperationCanceledException>(() => r);
        }
    }

    [Fact]
    public async Task FortyToolsRunning_DoNotHoldUpTheNext()
    {
        // Twelve files run up to forty tools at once, and each tool's output readers hold two pool threads.
        using var stop = new CancellationTokenSource();
        var running = Enumerable.Range(0, 40).Select(_ => Tools.RunAsync(Tools.FFmpeg!, FakeEncode(120, "null"), stop.Token)).ToList();
        try
        {
            await Task.Delay(1500);
            var t = Stopwatch.StartNew();
            Assert.Equal(0, (await Tools.RunAsync(Tools.FFmpeg!, new[] { "-hide_banner", "-version" }, default).WaitAsync(TimeSpan.FromSeconds(60))).ExitCode);
            _out.WriteLine($"ffmpeg -version beside 40 running tools: {t.Elapsed.TotalSeconds:0.0} s");
            Assert.True(t.Elapsed < TimeSpan.FromSeconds(5), $"took {t.Elapsed.TotalSeconds:0.0} s");
        }
        finally
        {
            stop.Cancel();
            foreach (var r in running) await Assert.ThrowsAnyAsync<OperationCanceledException>(() => r);
        }
    }

    [Fact]
    public async Task VramWait_GoesWhenThereIsRoom_OrAfterTheLimit()
    {
        var every = TimeSpan.FromMilliseconds(20);
        var free = new Queue<long?>(new long?[] { 500, 1000, 4000 });
        int asked = 0;
        await Tools.WaitForVramAsync(_ => { asked++; return Task.FromResult(free.Dequeue()); }, every, TimeSpan.FromMinutes(1), default, 1536);
        Assert.Equal(3, asked); // waited while the card was full, went once there was room

        var t = Stopwatch.StartNew();
        await Tools.WaitForVramAsync(_ => Task.FromResult<long?>(100), every, TimeSpan.FromMilliseconds(300), default, 1536);
        Assert.InRange(t.Elapsed, TimeSpan.FromMilliseconds(250), TimeSpan.FromSeconds(10)); // full for too long: goes ahead anyway

        asked = 0;
        await Tools.WaitForVramAsync(_ => { asked++; return Task.FromResult<long?>(null); }, every, TimeSpan.FromMinutes(1), default, 1536);
        Assert.Equal(1, asked); // no nvidia-smi (AMD, Intel, no GPU): no wait

        using var cancel = new CancellationTokenSource(100);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            Tools.WaitForVramAsync(_ => Task.FromResult<long?>(100), every, TimeSpan.FromMinutes(1), cancel.Token, 1536));

        // This PC's real answer: unknown, or a sane number of MiB.
        var real = await Tools.FreeVramMibAsync(default);
        _out.WriteLine($"free graphics memory: {real?.ToString() ?? "unknown"} MiB");
        Assert.True(real is null or > 0 and < 1_000_000);
    }

    [Fact]
    public async Task VramGate_ToolsStartedTogether_CantAllTakeTheSameRoom()
    {
        // His run: the AI (23.3 GB) beside four 4K encodes and two checks decoding on the card. nvidia-smi showed 1.6 GB
        // free all along, Windows paged the card's memory, the AI answered a word per 30 s and the encodes ran 20x slower.
        long free = 10_000;
        var gate = new VramGate(_ => Task.FromResult<long?>(Interlocked.Read(ref free))) { Poll = TimeSpan.FromMilliseconds(10), Settle = TimeSpan.FromMinutes(1) };
        var first = await gate.AdmitAsync(4000, wait: true, default);
        Assert.NotNull(first);
        Assert.Null(await gate.AdmitAsync(4000, wait: false, default)); // the first's memory isn't in nvidia-smi's figure yet
        var second = gate.AdmitAsync(4000, wait: true, default);
        await Task.Delay(300);
        Assert.False(second.IsCompleted);
        first!.Dispose(); // it ended
        var a2 = await second.WaitAsync(TimeSpan.FromSeconds(10));

        // Once a tool has settled, nvidia-smi's figure has it: a 4K encode (3 GB + 2 GB left free) waits for room.
        var settled = new VramGate(_ => Task.FromResult<long?>(Interlocked.Read(ref free))) { Poll = TimeSpan.FromMilliseconds(10), Settle = TimeSpan.FromMilliseconds(50) };
        using var on = await settled.AdmitAsync(1000, wait: true, default);
        await Task.Delay(100);
        Interlocked.Exchange(ref free, 4000);
        var uhd = settled.AdmitAsync(VramGate.NeedMib(true, 1, false, 3840 * 2160), wait: true, default);
        var hd = settled.AdmitAsync(VramGate.NeedMib(true, 1, false, 1920 * 1080), wait: true, default); // it would fit, but waits its turn
        await Task.Delay(300);
        Assert.False(uhd.IsCompleted);
        Assert.False(hd.IsCompleted);
        // The 4K encode can't fit before the running tool ends: a check may use the room beside it meanwhile.
        (await settled.AdmitAsync(500, wait: false, default))!.Dispose();
        Interlocked.Exchange(ref free, 9000);
        (await uhd.WaitAsync(TimeSpan.FromSeconds(10)))!.Dispose();
        (await hd.WaitAsync(TimeSpan.FromSeconds(10)))!.Dispose();
        a2!.Dispose();

        // With nothing of ours on the card a waiting tool goes anyway, else nothing would ever run.
        var full = new VramGate(_ => Task.FromResult<long?>(500)) { Poll = TimeSpan.FromMilliseconds(10) };
        using var alone = await full.AdmitAsync(3000, wait: true, default).WaitAsync(TimeSpan.FromSeconds(10));
        var next = full.AdmitAsync(3000, wait: true, default);
        await Task.Delay(200);
        Assert.False(next.IsCompleted);
        alone!.Dispose();
        (await next.WaitAsync(TimeSpan.FromSeconds(10)))!.Dispose();

        // nvidia-smi can't tell (AMD, Intel): no wait.
        Assert.NotNull(await new VramGate(_ => Task.FromResult<long?>(null)).AdmitAsync(100_000, wait: false, default));
    }

    [Fact]
    public async Task VramGate_ACheck_TakesTheRoomTheNextEncodeCantUseYet_NeverRoomItCouldTake()
    {
        // His run: beside the AI one 4K encode fitted at a time, an encode always waited, so every check read on the CPU
        // (seven 4K checks at once, the CPU at 100%) while the ~2.9 GB left on the card sat idle.
        long free = 4500;
        var gate = new VramGate(_ => Task.FromResult<long?>(Interlocked.Read(ref free))) { Poll = TimeSpan.FromHours(1), Settle = TimeSpan.Zero };
        long encodeNeed = VramGate.NeedMib(true, 1, false, 3840 * 2160), checkNeed = VramGate.NeedMib(false, 2, false, 3840 * 2160);
        using var running = await gate.AdmitAsync(500, wait: true, default); // one of ours on the card
        using var stop = new CancellationTokenSource();
        var encode = gate.AdmitAsync(encodeNeed, wait: true, stop.Token); // first in line: 3,050 + 2,048 > 4,500, it waits
        await Task.Delay(100);
        Assert.False(encode.IsCompleted);
        using (var beside = await gate.AdmitAsync(checkNeed, wait: false, default)) Assert.NotNull(beside);

        Interlocked.Exchange(ref free, 6000); // the encode fits now (its next look takes it): a check leaves it that room
        Assert.Null(await gate.AdmitAsync(checkNeed, wait: false, default));
        Interlocked.Exchange(ref free, 9500); // room for both
        using (var both = await gate.AdmitAsync(checkNeed, wait: false, default)) Assert.NotNull(both);

        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => encode);
    }

    [Fact]
    public async Task VramGate_ACheck_LeavesTheCardToTheFirstEncode_ThatGoesAnywayOnceNothingOfOursIsOnIt()
    {
        // Another program holds part of the card: the 4K encode first in line only ever goes with nothing of ours on it.
        // The finished job's check, there first, took the card and kept that encode (and every one behind it) out to its end.
        var gate = new VramGate(_ => Task.FromResult<long?>(4500)) { Poll = TimeSpan.FromHours(1), Settle = TimeSpan.Zero };
        var running = await gate.AdmitAsync(500, wait: true, default);
        using var stop = new CancellationTokenSource();
        var encode = gate.AdmitAsync(VramGate.NeedMib(true, 1, false, 3840 * 2160), wait: true, stop.Token);
        await Task.Delay(100);
        running!.Dispose(); // nothing of ours on the card: the encode's next look takes it
        Assert.Null(await gate.AdmitAsync(VramGate.NeedMib(false, 2, false, 3840 * 2160), wait: false, default)); // the CPU reads it
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => encode);
    }

    [Fact]
    public void VramGate_Needs_CoverWhatWasMeasured_OnTheRtx5090()
    {
        const long uhd = 3840 * 2160, hd = 1920 * 1080, dv = 3840 * 1920;
        // Peak memory over idle, nvidia-smi, the app's own arguments (p7, 32 frames of lookahead, multipass).
        foreach (var (need, measured) in new[]
        {
            (VramGate.NeedMib(true, 1, false, uhd), 2759L), // 4K encode decoding on the card (2,663 with a CPU filter)
            (VramGate.NeedMib(true, 0, false, uhd), 1921L), // 4K encode, CPU decoding
            (VramGate.NeedMib(true, 1, false, hd), 1057L),  // 1080p encode decoding on the card
            (VramGate.NeedMib(true, 0, false, hd), 813L),
            (VramGate.NeedMib(false, 2, false, uhd), 1920L), // 4K VMAF, both files decoded on the card
            (VramGate.NeedMib(false, 1, false, uhd), 1204L), // 4K decode check
            (VramGate.NeedMib(false, 1, false, hd), 561L),
            (VramGate.NeedMib(true, 1, true, dv), 2812L),   // Dolby Vision 5 encode
            (VramGate.NeedMib(false, 0, true, dv), 362L),
            // p5 without multipass, the check during the encode (two hevc_cuvid read-backs), 6 to 10 at once.
            (VramGate.NeedMib(true, 3, false, 3840 * 1608), 3099L),
            (VramGate.NeedMib(true, 3, false, hd), 1413L),
            // The same, 4 at once, with the frames brought to the CPU (crop, sharpening); and decoded on the CPU with one CUDA
            // context for the encoder and the read-backs (1080p: 999, booked 1,400).
            (VramGate.NeedMib(true, 3, false, 3840 * 1608), 2873L),
            (VramGate.NeedMib(true, 3, false, hd), 1197L),
            (VramGate.NeedMib(true, 2, false, 3840 * 1608), 2244L),
            // One CUDA context for all, one read-back, the check's copy brought to the PC's memory in the encode's graph, p4, 8
            // (4K) or 12 at once: decoded and checked on the card; decoded on the card with a CPU filter; decoded on the CPU;
            // sharpened on the card (OpenCL).
            (VramGate.NeedMib(true, 2, false, uhd, shared: true), 3005L),
            (VramGate.NeedMib(true, 2, false, 3840 * 1608, shared: true), 2494L),
            (VramGate.NeedMib(true, 2, false, 1920 * 804, shared: true), 1022L),
            (VramGate.NeedMib(true, 2, false, 3840 * 1608, shared: true), 2506L),
            (VramGate.NeedMib(true, 2, false, 1920 * 804, shared: true), 992L),
            (VramGate.NeedMib(true, 1, false, 3840 * 1608, shared: true), 1877L),
            (VramGate.NeedMib(true, 1, false, 1920 * 804, shared: true), 871L),
            (VramGate.NeedMib(true, 2, true, uhd, shared: true), 2962L),
            (VramGate.NeedMib(true, 2, true, 1920 * 804, shared: true), 1431L),
        })
            Assert.InRange(need, measured, measured * 1.4); // enough, without leaving the card idle
        Assert.Equal(VramGate.NeedMib(true, 1, false, uhd), VramGate.NeedMib(true, 1, false, 0)); // unknown size: 4K
    }

    [Fact]
    public async Task VramGate_APause_AdmitsNothingUnchecked_AndFrozenToolsCountAsStartingAgain()
    {
        var pause = new PauseGate();
        PauseGate.Current = pause; // as inside a job
        try
        {
            // nvidia-smi isn't a job's tool: held by the pause, it answered "unknown" after 10 s, and that admitted anything.
            var outside = await Tools.FreeVramMibAsync(default);
            pause.Pause();
            var t = Stopwatch.StartNew();
            var during = await Tools.FreeVramMibAsync(default).WaitAsync(TimeSpan.FromSeconds(30));
            Assert.True(t.Elapsed < TimeSpan.FromSeconds(8), $"held {t.Elapsed}");
            Assert.Equal(outside is null, during is null);
            pause.Resume();

            // Paused while the figure was asked for: nothing goes on it (it's old by the end); asked again once resumed.
            var asking = new TaskCompletionSource();
            var answer = new TaskCompletionSource<long?>();
            int asks = 0;
            var gate = new VramGate(_ => Interlocked.Increment(ref asks) == 1 ? SetAndWait() : Task.FromResult<long?>(100_000)) { Poll = TimeSpan.FromMilliseconds(10) };
            Task<long?> SetAndWait() { asking.SetResult(); return answer.Task; }
            var admit = gate.AdmitAsync(1000, wait: true, default);
            await asking.Task.WaitAsync(TimeSpan.FromSeconds(10));
            pause.Pause();
            answer.SetResult(100_000);
            await Task.Delay(300);
            Assert.False(admit.IsCompleted);
            pause.Resume();
            (await admit.WaitAsync(TimeSpan.FromSeconds(10)))!.Dispose();
            Assert.Equal(2, asks);

            // A tool frozen by the pause before its memory showed takes it once resumed: it counts as starting again.
            var settle = new VramGate(_ => Task.FromResult<long?>(6000)) { Poll = TimeSpan.FromMilliseconds(10), Settle = TimeSpan.FromSeconds(1) };
            using var early = await settle.AdmitAsync(3000, wait: true, default);
            pause.Pause();
            await Task.Delay(1500);
            pause.Resume();
            Assert.Null(await settle.AdmitAsync(1000, wait: false, default));
            await Task.Delay(1300);
            using var later = await settle.AdmitAsync(1000, wait: false, default);
            Assert.NotNull(later); // settled: nvidia-smi's figure has it now
        }
        finally { pause.Resume(); PauseGate.Current = null; }
    }

    [Fact]
    public async Task VramGate_DolbyVisionMapping_WaitsForRoom_NotBehindTheEncodes()
    {
        // The mapping only runs on the card; the encodes ahead of it may wait for hours while it holds a job under way.
        long free = 3000;
        var gate = new VramGate(_ => Task.FromResult<long?>(Interlocked.Read(ref free))) { Poll = TimeSpan.FromMilliseconds(10), Settle = TimeSpan.Zero };
        using var running = await gate.AdmitAsync(500, wait: true, default);
        var encode = gate.AdmitAsync(4000, wait: true, default);
        await Task.Delay(100);
        (await gate.AdmitAsync(VramGate.NeedMib(false, 0, true, 3840 * 1920), wait: true, default, ahead: true).WaitAsync(TimeSpan.FromSeconds(10)))!.Dispose();
        Assert.False(encode.IsCompleted);
        Interlocked.Exchange(ref free, 10_000);
        (await encode.WaitAsync(TimeSpan.FromSeconds(10)))!.Dispose();
    }

    [Fact]
    public async Task VramGate_ACheck_ReadsOnTheCpu_WhileTheAisRoomIsKept()
    {
        // A check waits for room on the card while ours are on it. While the AI's room is kept (it may wait for hours of
        // encodes to end, or the chat asked) it reads on the CPU instead; Dolby Vision's mapping, which only the card runs, waits.
        long free = 10_000;
        var gate = new VramGate(_ => Task.FromResult<long?>(Interlocked.Read(ref free))) { Poll = TimeSpan.FromMilliseconds(10), Settle = TimeSpan.Zero };
        using var running = await gate.AdmitAsync(100, wait: false, default);
        Assert.NotNull(running);
        Interlocked.Exchange(ref free, 1000);
        var check = gate.AdmitAsync(1300, wait: true, default, ahead: true, cpu: true);
        await Task.Delay(100);
        Assert.False(check.IsCompleted);
        try
        {
            Interlocked.Exchange(ref Tools.ReservedVramMib, 5000);
            Assert.Null(await check.WaitAsync(TimeSpan.FromSeconds(5)));
            var mapping = gate.AdmitAsync(450, wait: true, default, ahead: true);
            await Task.Delay(100);
            Assert.False(mapping.IsCompleted);
            Interlocked.Exchange(ref Tools.ReservedVramMib, 0);
            Interlocked.Exchange(ref free, 10_000);
            (await mapping.WaitAsync(TimeSpan.FromSeconds(5)))!.Dispose();
        }
        finally { Interlocked.Exchange(ref Tools.ReservedVramMib, 0); }
    }

    [Fact]
    public async Task ACheck_ReadsOnTheCpu_WhileTheAisRoomIsKept_TheSameArgumentsWithoutTheCard()
    {
        var args = new List<string> { "-hide_banner", "-hwaccel", "cuda", "-hwaccel_output_format", "cuda", "-i", "a.mkv", "-hwaccel", "cuda", "-i", "b.mkv", "-f", "null", "-" };
        Assert.Equal(new[] { "-hide_banner", "-i", "a.mkv", "-i", "b.mkv", "-f", "null", "-" }, VramGate.WithoutCuda(args));
        var clip = new MediaBuilder(TestEnv.NewDir("cpucheck")).Seconds(1).Build("clip.mkv");
        var r = await Tools.RunAsync(Tools.FFmpeg!, VramGate.WithoutCuda(new List<string> { "-hide_banner", "-nostdin", "-v", "error",
            "-hwaccel", "cuda", "-hwaccel_output_format", "cuda", "-i", clip, "-map", "0:v:0", "-f", "null", "-" }), default);
        Assert.Equal(0, r.ExitCode);

        // Tools.RunAsync's path: at once, not after the AI has loaded.
        if (await Tools.FreeVramMibAsync(default) is null) return; // no nvidia-smi: the gate can't tell
        var (exe, echo) = OperatingSystem.IsWindows() ? ("cmd.exe", new[] { "/c", "echo" }) : ("/bin/echo", Array.Empty<string>());
        Interlocked.Exchange(ref Tools.ReservedVramMib, 1_000_000);
        try
        {
            var run = await Tools.RunAsync(exe, echo.Concat(new[] { "-v", "error", "-hwaccel", "cuda", "-i", clip, "-f", "null", "-" }), default)
                .WaitAsync(TimeSpan.FromSeconds(20));
            Assert.DoesNotContain("hwaccel", run.StdOut);
            Assert.Contains(clip, run.StdOut);
        }
        finally { Interlocked.Exchange(ref Tools.ReservedVramMib, 0); }
    }

    [Fact]
    public async Task ACheck_WaitsForRoomOnTheCard_AheadOfTheEncodes_AndReadsThere()
    {
        // Tools.RunAsync's path for a tool that reads the picture on the card (here Dolby Vision's mapping too): it waits for
        // room for all it takes, not in line behind encodes that may wait hours, and reads on the card. It went to the CPU
        // before, where beside 12 encodes a 4K decode took 42 ms of a core per frame and nearly every check went.
        if (await Tools.FreeVramMibAsync(default) is not { } free || free < 6000) return; // no nvidia-smi, or the card is busy
        var clip = new MediaBuilder(TestEnv.NewDir("dvroom")).Seconds(1).Build("clip.mkv");
        using var running = await VramGate.Card.AdmitAsync(100, wait: false, default); // one of ours on the card
        if (running is null) return;
        using var stop = new CancellationTokenSource();
        var encode = VramGate.Card.AdmitAsync(1_000_000_000, wait: true, stop.Token); // first in line; never fits beside ours
        await Task.Delay(100);
        Interlocked.Exchange(ref Tools.ReservedVramMib, 1_000_000); // no room on the card
        using var held = new CancellationTokenSource();
        var hold = Task.CompletedTask;
        try
        {
            // echo stands in for ffmpeg: only the arguments decide the path, it ends at once, and it prints what it was given.
            var (exe, echo) = OperatingSystem.IsWindows() ? ("cmd.exe", new[] { "/c", "echo" }) : ("/bin/echo", Array.Empty<string>());
            var run = Tools.RunAsync(exe, echo.Concat(new[] { "-v", "error", "-hwaccel", "cuda", "-i", clip }).Concat(Encoders.VulkanFilterDevice), default);
            await Task.Delay(1500);
            Assert.False(run.IsCompleted); // it waits for room on the card
            // Room for all it takes (decoding and mapping, 1,750 MiB), not for the encode first in line, kept so while the other
            // test runs' tools come and go on the card (it timed out once beside them).
            long need = VramGate.NeedMib(false, 1, true, 0);
            hold = Task.Run(async () =>
            {
                while (!held.IsCancellationRequested)
                {
                    if (await Tools.FreeVramMibAsync(default) is long now) Interlocked.Exchange(ref Tools.ReservedVramMib, now - 200 - VramGate.HeadroomMib - need);
                    await Task.Delay(200);
                }
            });
            var r = await run.WaitAsync(TimeSpan.FromSeconds(20)); // the card's gate looks every 5 s
            Assert.Contains("-hwaccel cuda", r.StdOut); // the picture is read on the card
            Assert.Contains("vulkan=vk", r.StdOut);
            Assert.False(encode.IsCompleted);
        }
        finally
        {
            held.Cancel();
            await hold;
            Interlocked.Exchange(ref Tools.ReservedVramMib, 0);
            stop.Cancel();
            try { (await encode)?.Dispose(); } catch (OperationCanceledException) { }
        }
    }

    [Fact]
    public async Task DolbyVisionCapabilityCheck_IsntHeldByAPause_NorByTheCardsRoom()
    {
        // The check is asked while scanning, maybe from a paused job's code: that pause flowed into it and held it (and the
        // scan) until resumed; so would a wait for room on the card while the AI loads. It runs once per process, so a fresh
        // copy of the engine is loaded for it; ffprobe stands in for ffmpeg (it ends at once, and what it answers doesn't
        // matter here).
        var alc = new AssemblyLoadContext("dvcheck", isCollectible: true);
        var core = alc.LoadFromAssemblyPath(typeof(Tools).Assembly.Location);
        var gateType = core.GetType("Any2Hevc.PauseGate")!;
        var pause = Activator.CreateInstance(gateType)!;
        try
        {
            var tools = core.GetType("Any2Hevc.Tools")!;
            tools.GetMethod("Use")!.Invoke(null, new object[] { Tools.FFprobe!, Tools.FFprobe! });
            tools.GetField("ReservedVramMib", BindingFlags.Static | BindingFlags.NonPublic)!.SetValue(null, 1_000_000L); // the copy's: no room on the card
            gateType.GetMethod("Pause")!.Invoke(pause, null);
            gateType.GetProperty("Current")!.SetValue(null, pause); // a paused job's code asks
            var check = (Task<bool>)core.GetType("Any2Hevc.Transcoder")!.GetMethod("DolbyVisionWorksAsync")!.Invoke(null, null)!;
            Assert.Same(check, await Task.WhenAny(check, Task.Delay(TimeSpan.FromSeconds(30))));
        }
        finally
        {
            gateType.GetMethod("Resume")!.Invoke(pause, null);
            gateType.GetProperty("Current")!.SetValue(null, null);
            alc.Unload();
        }
    }

    [AiServerFixTests.WindowsFact]
    public async Task ADolbyVisionCheckThatHangs_IsntKept_ItsFilesAreReadAgainOnceItAnswers()
    {
        // A check that hung (a driver being updated) was kept as "no Vulkan": every Dolby Vision 5 file stayed skipped for
        // the rest of the run (days, in watch mode). It runs once per process, so a fresh copy of the engine is loaded.
        var dir = TestEnv.NewDir("dv-hung");
        var answer = Path.Combine(dir, "answer.txt");
        using var core = new FreshCore(dir, "class P { static void Main() { while (!System.IO.File.Exists(@\"" + answer + "\")) System.Threading.Thread.Sleep(50); } }");
        core.Set("DolbyVisionLimit", TimeSpan.FromSeconds(1));
        core.Set("DolbyVisionRetry", TimeSpan.Zero);

        await Assert.ThrowsAsync<TimeoutException>(core.Check);
        core.Classify(); // a Dolby Vision 5 file read meanwhile: not readable for now, so the 10-minute re-check reads it again
        Assert.Equal("Failed", core.Get("State")!.ToString());
        Assert.Null(core.Get("Outcome"));
        Assert.Contains("Dolby Vision test", (string)core.Get("Status")!);

        File.WriteAllText(answer, "");
        core.Set("DolbyVisionLimit", TimeSpan.FromMinutes(1)); // a busy PC starts it slowly
        Assert.True(await core.Check()); // tested again
        core.Classify();
        Assert.Equal("Pending", core.Get("State")!.ToString());
    }

    [Fact]
    public async Task ADolbyVisionCheckThatTakesLong_DoesntHoldTheFilesBeingSorted()
    {
        // The window's thread sorts new downloads and the re-check's files, and waited for the test: a driver that didn't
        // answer froze the whole window for the test's 2 min, at every re-check.
        var dir = TestEnv.NewDir("dv-slow");
        var answer = Path.Combine(dir, "answer.txt");
        using var core = new FreshCore(dir, "class P { static void Main() { while (!System.IO.File.Exists(@\"" + answer + "\")) System.Threading.Thread.Sleep(50); } }");
        core.Set("DolbyVisionLimit", TimeSpan.FromMinutes(1));
        var took = Stopwatch.StartNew();
        core.Classify();
        Assert.True(took.Elapsed < TimeSpan.FromSeconds(15), $"took {took.Elapsed.TotalSeconds:0} s");
        Assert.Equal("Failed", core.Get("State")!.ToString()); // not readable for now: the 10-minute re-check reads it again
        Assert.Null(core.Get("Outcome"));
        // His 27 Dolby Vision 5 files sorted one after another while it still hangs: each waited its 3 s (81 s frozen).
        took.Restart();
        for (int i = 0; i < 5; i++) core.Classify();
        Assert.True(took.Elapsed < TimeSpan.FromSeconds(3), $"took {took.Elapsed.TotalSeconds:0.0} s");
        Assert.Equal("Failed", core.Get("State")!.ToString());

        File.WriteAllText(answer, "");
        Assert.True(await core.Check()); // the same test, answered
        core.Classify();
        Assert.Equal("Pending", core.Get("State")!.ToString());
    }

    [Fact]
    public async Task ADolbyVisionCheckThatFailsOnce_IsTriedAgain_TwiceMeansNoVulkan()
    {
        // A driver being installed or reset fails the test at once, as no Vulkan does: that was kept for the run, and every
        // Dolby Vision 5 file stayed skipped (days, in watch mode).
        var dir = TestEnv.NewDir("dv-once");
        var marker = Path.Combine(dir, "failed-once");
        using (var once = new FreshCore(dir, "class P { static int Main() { if (System.IO.File.Exists(@\"" + marker + "\")) return 0; " +
                                             "System.IO.File.WriteAllText(@\"" + marker + "\", \"\"); return 1; } }"))
        {
            once.Set("DolbyVisionRetry", TimeSpan.Zero);
            await Assert.ThrowsAsync<TimeoutException>(once.Check);
            Assert.True(await once.Check());
        }
        using var never = new FreshCore(TestEnv.NewDir("dv-never"), "class P { static int Main() { return 1; } }");
        never.Set("DolbyVisionRetry", TimeSpan.Zero);
        await Assert.ThrowsAsync<TimeoutException>(never.Check);
        Assert.False(await never.Check());
        never.Classify();
        Assert.Equal("Skipped", never.Get("State")!.ToString());
        Assert.Contains("Vulkan", (string)never.Get("Status")!);
    }

    /// <summary>
    /// A fresh copy of the engine (its Dolby Vision test runs once per process) whose ffmpeg is a stand-in made from
    /// <paramref name="ffmpegCode"/>, with a Dolby Vision 5 film's job to sort.
    /// </summary>
    sealed class FreshCore : IDisposable
    {
        readonly AssemblyLoadContext _alc = new("fresh-core", isCollectible: true);
        readonly Assembly _core;
        readonly object _job, _media;

        public FreshCore(string dir, string ffmpegCode)
        {
            var ffmpeg = AiServerFixTests.StandIn(dir, "ffmpeg", ffmpegCode);
            _core = _alc.LoadFromAssemblyPath(typeof(Tools).Assembly.Location);
            _core.GetType("Any2Hevc.Tools")!.GetMethod("Use")!.Invoke(null, new object[] { ffmpeg, Tools.FFprobe! });
            _media = New("MediaInfo", ("Width", 3840), ("Height", 2160), ("VideoCodec", "hevc"), ("Duration", 3600.0), ("DolbyVision", true), ("DvProfile", 5));
            _job = New("Job", ("Path", Path.Combine(dir, "Film.mkv")), ("Root", dir), ("Media", _media));
        }

        object New(string type, params (string Name, object Value)[] values)
        {
            var o = Activator.CreateInstance(_core.GetType("Any2Hevc." + type)!)!;
            foreach (var (name, value) in values) o.GetType().GetProperty(name)!.SetValue(o, value);
            return o;
        }

        public void Set(string property, TimeSpan value) =>
            _core.GetType("Any2Hevc.Transcoder")!.GetProperty(property, BindingFlags.Static | BindingFlags.NonPublic)!.SetValue(null, value);
        public Task<bool> Check() => (Task<bool>)_core.GetType("Any2Hevc.Transcoder")!.GetMethod("DolbyVisionWorksAsync")!.Invoke(null, null)!;
        public void Classify() => _core.GetType("Any2Hevc.Engine")!.GetMethod("Classify")!.Invoke(null, new[] { _job, New("FileRecord", ("Media", _media)), New("AppSettings") });
        public object? Get(string name) => _job.GetType().GetProperty(name)!.GetValue(_job);
        public void Dispose() => _alc.Unload();
    }

    [Fact]
    public async Task GpuEncode_LongWaitForRoom_DoesntUseUpItsRetries()
    {
        // The 30 min of retries were counted from before the wait for room: after a long wait the card's first refusal
        // ended the encode.
        if (await Tools.FreeVramMibAsync(default) is null) return; // no nvidia-smi: nothing waits for room
        var dir = TestEnv.NewDir("gpuroom");
        var clip = new MediaBuilder(dir).Seconds(1).Build("clip.mkv");
        var input = Path.Combine(dir, "OpenEncodeSessionEx failed (21).mkv"); // reads like the card's refusal while missing
        var (every, limit) = (Tools.GpuRetryEvery, Tools.GpuRetryFor);
        (Tools.GpuRetryEvery, Tools.GpuRetryFor) = (TimeSpan.FromMilliseconds(100), TimeSpan.FromSeconds(3));
        Interlocked.Exchange(ref Tools.ReservedVramMib, 1_000_000); // no room on the card
        try
        {
            var run = Tools.RunAsync(Tools.FFmpeg!, new[] { "-hide_banner", "-nostdin", "-i", input, "-f", "null", "hevc_nvenc" }, default);
            await Task.Delay(4000); // longer than the retries
            Interlocked.Exchange(ref Tools.ReservedVramMib, 0); // room (the gate looks every 5 s); the card refuses it at first
            await Task.Delay(3000);
            Assert.False(run.IsCompleted);
            File.Copy(clip, input);
            Assert.Equal(0, (await run.WaitAsync(TimeSpan.FromSeconds(30))).ExitCode);
        }
        finally
        {
            Interlocked.Exchange(ref Tools.ReservedVramMib, 0);
            (Tools.GpuRetryEvery, Tools.GpuRetryFor) = (every, limit);
        }
    }

    [Fact]
    public async Task Pause_FreezesARunningTool_AndHoldsNewOnes()
    {
        if (!OperatingSystem.IsWindows()) return; // elsewhere a running tool finishes its step; only new ones wait
        var gate = new PauseGate();
        PauseGate.Current = gate; // as inside a job
        var run = Tools.RunAsync(Tools.FFmpeg!, new[] { "-hide_banner", "-nostdin", "-f", "lavfi", "-i", "testsrc2=s=1280x720:d=1200", "-f", "null", "-" }, default);
        await Until(() => gate.Pids().Length == 1);
        using var p = Process.GetProcessById(gate.Pids()[0]);
        await Task.Delay(300);
        gate.Pause();
        await Task.Delay(100);
        var before = p.TotalProcessorTime;
        await Task.Delay(1000);
        p.Refresh();
        Assert.True(p.TotalProcessorTime - before < TimeSpan.FromMilliseconds(50), $"used {(p.TotalProcessorTime - before).TotalMilliseconds} ms while paused");

        var next = Tools.RunAsync(Tools.FFmpeg!, new[] { "-hide_banner", "-version" }, default);
        await Task.Delay(500);
        Assert.False(next.IsCompleted); // nothing new starts
        Assert.Single(gate.Pids());
        Assert.False(run.IsCompleted);

        gate.Resume();
        Assert.Equal(0, (await next.WaitAsync(TimeSpan.FromSeconds(30))).ExitCode);
        Assert.Equal(0, (await run.WaitAsync(TimeSpan.FromMinutes(3))).ExitCode); // carried on from where it was, to the end
    }

    async Task<(Engine Engine, Job Job, string Lib)> OneFileAsync(string name, IMetadataProvider? metadata = null)
    {
        var dir = TestEnv.NewDir(name);
        var lib = Path.Combine(dir, "lib");
        new MediaBuilder(dir).Seconds(61).SmallVideo().Audio("aac", 2, "eng").Build("lib/A/A.mkv");
        var engine = new Engine(TestEnv.FastSettings(lib), History.Load(Path.Combine(dir, "h.json")))
            { LogPath = Path.Combine(dir, "log.txt"), Version = "9.9.9", Metadata = metadata };
        engine.Logged += _out.WriteLine;
        await engine.ScanAsync();
        return (engine, Assert.Single(engine.Jobs), lib);
    }

    /// <summary>CPU time each still-running process uses over a second.</summary>
    static async Task<TimeSpan> CpuOverASecond(int[] pids)
    {
        var procs = pids.Select(id => { try { return Process.GetProcessById(id); } catch (ArgumentException) { return null; } }).OfType<Process>().ToList();
        TimeSpan Cpu() => procs.Aggregate(TimeSpan.Zero, (sum, p) => { try { p.Refresh(); return sum + p.TotalProcessorTime; } catch { return sum; } });
        var before = Cpu();
        await Task.Delay(1000);
        var used = Cpu() - before;
        procs.ForEach(p => p.Dispose());
        return used;
    }

    static bool Exited(int pid)
    {
        try
        {
            using var p = Process.GetProcessById(pid);
            return p.HasExited;
        }
        catch (ArgumentException) { return true; }
    }

    [Fact]
    public async Task Pause_IsInstant_AndResumeCarriesOnToTheEnd()
    {
        var (engine, job, _) = await OneFileAsync("pause");
        using var _e = engine;
        var chat = new ChatSession(engine, () => null);
        var run = engine.RunAsync();
        await Until(() => engine.Gate.Pids().Length > 0); // a tool is working on the file
        Assert.StartsWith("paused", await chat.RunToolAsync("pause", new JsonObject()));
        Assert.True(engine.Paused);
        Assert.Equal("Paused.", engine.Status);
        var frozen = engine.Gate.Pids();
        if (OperatingSystem.IsWindows()) Assert.True(await CpuOverASecond(frozen) < TimeSpan.FromMilliseconds(50));
        await Task.Delay(500);
        Assert.Subset(frozen.ToHashSet(), engine.Gate.Pids().ToHashSet()); // nothing new started
        Assert.Equal(JobState.Working, job.State);

        Assert.Equal("resumed", await chat.RunToolAsync("start", new JsonObject()));
        Assert.False(engine.Paused);
        await run.WaitAsync(TimeSpan.FromMinutes(3));
        Assert.Equal(JobState.Done, job.State);
    }

    [Fact]
    public async Task StopNow_WhilePaused_LeavesNothingRunning()
    {
        var (engine, job, lib) = await OneFileAsync("stoppaused");
        using var _e = engine;
        long size = new FileInfo(job.Path).Length;
        var run = engine.RunAsync();
        await Until(() => engine.Gate.Pids().Length > 0);
        engine.Pause();
        var frozen = engine.Gate.Pids();
        await Task.Delay(300);
        engine.StopNow();
        await run.WaitAsync(TimeSpan.FromSeconds(60));
        Assert.False(engine.Running);
        Assert.False(engine.Paused); // never kept for the next queue
        Assert.Equal(JobState.Pending, job.State);
        Assert.Equal("Stopped", job.Status);
        Assert.Equal(size, new FileInfo(job.Path).Length); // the original, untouched
        Assert.Empty(Directory.GetFiles(lib, "*any2hevc-tmp*", SearchOption.AllDirectories));
        await Until(() => frozen.All(Exited), 15);
    }

    /// <summary>A local stand-in for the AI server: counts the requests, and hangs up on them or never answers.</summary>
    sealed class FakeAiServer : IDisposable
    {
        readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        readonly List<TcpClient> _open = new();
        int _calls;

        public FakeAiServer(bool hangUp)
        {
            _listener.Start();
            _ = Task.Run(async () =>
            {
                try
                {
                    while (true)
                    {
                        var c = await _listener.AcceptTcpClientAsync();
                        Interlocked.Increment(ref _calls);
                        if (hangUp) c.Dispose();
                        else lock (_open) _open.Add(c);
                    }
                }
                catch { /* stopped */ }
            });
        }

        public int Calls => Volatile.Read(ref _calls);
        public AiClient Client() => new($"http://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}", "key");

        public void Dispose()
        {
            _listener.Stop();
            lock (_open) _open.ForEach(c => c.Dispose());
        }
    }

    [Fact]
    public async Task Pause_HoldsAJobsAiQuestions_ButNotTheChat()
    {
        using var server = new FakeAiServer(hangUp: true);
        var client = server.Client();
        var dir = TestEnv.NewDir("aipause");
        using var engine = new Engine(TestEnv.FastSettings(dir), History.Load(Path.Combine(dir, "h.json"))) { LogPath = Path.Combine(dir, "log.txt") };
        var gate = new PauseGate();
        gate.Pause();
        PauseGate.Current = gate; // as inside a paused job

        await Assert.ThrowsAnyAsync<HttpRequestException>(() => new ChatSession(engine, () => client).SendAsync("hello", default))
            .WaitAsync(TimeSpan.FromSeconds(30)); // the chat went straight to the AI
        await Until(() => server.Calls > 0);
        int seen = server.Calls;

        var ask = client.AskJsonAsync("system", "user", AiClient.Obj(), default);
        await Task.Delay(700);
        Assert.False(ask.IsCompleted); // the job's question waits for the pause to end
        Assert.Equal(seen, server.Calls);
        gate.Resume();
        await Assert.ThrowsAnyAsync<HttpRequestException>(() => ask).WaitAsync(TimeSpan.FromSeconds(30));
        await Until(() => server.Calls > seen);
    }

    [Fact]
    public async Task AiTooSlow_IsNoAnswer_NotAStop()
    {
        using var server = new FakeAiServer(hangUp: false);
        var client = server.Client();
        client.Timeout = TimeSpan.FromMilliseconds(500);
        // A cancel would read as Stop to the engine and start the whole file over.
        await Assert.ThrowsAsync<TimeoutException>(() => client.AskJsonAsync("system", "user", AiClient.Obj(), default)).WaitAsync(TimeSpan.FromSeconds(30));
        using var stop = new CancellationTokenSource(200);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.AskJsonAsync("system", "user", AiClient.Obj(), stop.Token)); // a real stop stays one
    }

    /// <summary>Sonarr/Radarr that never answer: a job waits there, using nothing, until stopped.</summary>
    sealed class HeldLookup : IMetadataProvider
    {
        int _waiting;
        public int Waiting => Volatile.Read(ref _waiting);
        public async Task<string?> OriginalLanguageAsync(string path, CancellationToken ct)
        {
            Interlocked.Increment(ref _waiting);
            try { await Task.Delay(Timeout.Infinite, ct); return null; }
            finally { Interlocked.Decrement(ref _waiting); }
        }
        public Task FileChangedAsync(string oldPath, string newPath, CancellationToken ct) => Task.CompletedTask;
    }

    [Fact]
    public async Task DolbyVision5_Original_IsKept_WithoutTakingASafetyNetPlace()
    {
        var held = new HeldLookup();
        var (engine, job, _) = await OneFileAsync("dv5net", held);
        using var _e = engine;
        var s = engine.Settings;
        s.SafetyNetFiles = 1;
        s.SafetyNetVersion = engine.Version;
        s.SafetyNetUsed = 1; // the safety net's places are all taken
        job.Media!.DolbyVision = true;
        job.Media.DvProfile = 5; // how a profile 5 file reads

        var run = engine.RunAsync();
        await Until(() => held.Waiting == 1);
        Assert.True(job.UseSafetyNet); // kept all the same
        Assert.Equal(1, s.SafetyNetUsed); // without taking a place
        engine.StopNow();
        await run.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Equal(1, s.SafetyNetUsed); // nor giving back one it never took

        // Any other file takes a place, and gives it back when it doesn't finish.
        job.Media.DolbyVision = false;
        s.SafetyNetUsed = 0;
        run = engine.RunAsync();
        await Until(() => held.Waiting == 1);
        Assert.True(job.UseSafetyNet);
        Assert.Equal(1, s.SafetyNetUsed);
        engine.StopNow();
        await run.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Equal(0, s.SafetyNetUsed);
    }

    [Fact]
    public async Task FilesAtOnce_RaisedWhileTheQueueRuns_AppliesAtOnce()
    {
        var dir = TestEnv.NewDir("raise");
        var lib = Path.Combine(dir, "lib");
        foreach (var n in new[] { "A", "B", "C" })
            new MediaBuilder(dir).Seconds(61).SmallVideo().Audio("aac", 2, "eng").Build($"lib/{n}/{n}.mkv");
        var s = TestEnv.FastSettings(lib);
        s.ParallelJobs = 1;
        var held = new HeldLookup();
        using var engine = new Engine(s, History.Load(Path.Combine(dir, "h.json"))) { LogPath = Path.Combine(dir, "log.txt"), Metadata = held };
        await engine.ScanAsync();
        var run = engine.RunAsync();
        await Until(() => held.Waiting == 1);
        await Task.Delay(2500);
        Assert.Equal(1, held.Waiting); // one at a time, as set
        s.ParallelJobs = 3; // raised in Settings while the queue runs
        await Until(() => held.Waiting == 3, 10);
        engine.StopNow();
        await run.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.All(engine.Jobs, j => Assert.Equal(JobState.Pending, j.State));
    }
}
