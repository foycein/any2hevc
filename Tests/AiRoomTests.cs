using System.Diagnostics;
using System.Reflection;
using Any2Hevc.Ai;
using Xunit;
using static Any2Hevc.Tests.AiOnDemandTests;

namespace Any2Hevc.Tests;

/// <summary>
/// Conversions first: the sweep's AI takes only the graphics card's spare room and gives it back the moment a file's tool
/// waits for it; a new file's and the chat's keep their room at once.
/// </summary>
[Collection("ffmpeg")] // the room kept for the AI (Tools.ReservedVramMib) and the AI's slots are the whole process's
public class AiRoomTests
{
    const long Need = 4096; // the test model's footprint on the stand-in card

    static Task Started(AiHost host, string dir) => host.StartAsync(testModel: (LibraryTests.Touch(dir, "m.gguf"), LibraryTests.Touch(dir, "mm.gguf")));

    /// <summary>Run as the sweep's job: its tools take only spare room.</summary>
    static Task<T> Sweeps<T>(Func<Task<T>> run) => Task.Run(() => { VramGate.SpareOnly = true; return run(); });

    static int FailedWakes(AiHost host) => (int)typeof(AiHost).GetField("_failedWakes", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(host)!;
    static DateTime LastAside(AiHost host) => (DateTime)typeof(AiHost).GetField("_lastAside", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(host)!;

    /// <summary>A card whose free memory drops by the AI's while its engine runs, as nvidia-smi's figure does.</summary>
    sealed class Card
    {
        long _free;
        public AiHost? Ai;
        public readonly VramGate Gate;
        public Card(long free)
        {
            _free = free;
            Gate = new VramGate(_ => Task.FromResult<long?>(Interlocked.Read(ref _free) - (Ai?.Engine is null ? 0 : Need)))
            {
                Settle = TimeSpan.FromMilliseconds(100), Poll = TimeSpan.FromMilliseconds(50),
            };
        }
    }

    /// <summary>When each wake decided to load (the moment it says "Waking the AI").</summary>
    static List<DateTime> Loads(AiHost host)
    {
        var at = new List<DateTime>();
        host.Changed += () => { if (host.Status.StartsWith("Waking the AI", StringComparison.Ordinal)) lock (at) at.Add(DateTime.UtcNow); };
        return at;
    }

    [AiServerFixTests.WindowsFact]
    public async Task ASweepsWake_LoadsOnlyOnceTheRoomHasBeenSpareAWhile_ANewFilesAtOnce()
    {
        var dir = TestEnv.NewDir("ai-spare-for");
        var ai = AnsweringEngine(dir);
        var host = new AiHost(ai, _ => { })
        {
            OnDemand = true, Gate = new VramGate(_ => Task.FromResult<long?>(30_000)), WakePoll = TimeSpan.FromMilliseconds(50),
            SpareFor = TimeSpan.FromSeconds(2), IdleLimit = TimeSpan.FromMilliseconds(300),
        };
        var loads = Loads(host);
        try
        {
            await Started(host, dir);
            var asked = DateTime.UtcNow;
            await Question(host, default).WaitAsync(TimeSpan.FromSeconds(30)); // the sweep's: AiHost.Urgent isn't set
            DateTime load;
            lock (loads) load = Assert.Single(loads);
            Assert.True(load - asked >= TimeSpan.FromSeconds(1.9), $"loaded after {(load - asked).TotalSeconds:0.0} s of spare room, not 2");
            await Until(() => host.State == AiState.Asleep, "asleep");

            // A new file's question (urgent through AiHost.Urgent) loads it as soon as the room is there.
            asked = DateTime.UtcNow;
            await NewFiles(() => Question(host, default)).WaitAsync(TimeSpan.FromSeconds(30));
            lock (loads) load = loads.Last();
            Assert.True(load - asked < TimeSpan.FromSeconds(1), $"a new file's wake waited {(load - asked).TotalSeconds:0.0} s to load");
            Assert.Equal(2, Starts(ai).Count);
        }
        finally { await host.StopAsync(); }
    }

    [AiServerFixTests.WindowsFact]
    public async Task AToolThatWaitedForRoom_EvenBetweenTwoLooks_StartsTheSweepsWaitAgain()
    {
        var dir = TestEnv.NewDir("ai-spare-again");
        var ai = AnsweringEngine(dir);
        var looks = new List<DateTime>();
        var gate = new VramGate(_ => { lock (looks) looks.Add(DateTime.UtcNow); return Task.FromResult<long?>(30_000); })
        {
            Settle = TimeSpan.FromMilliseconds(100), Poll = TimeSpan.FromMilliseconds(50),
        };
        var host = new AiHost(ai, _ => { }) { OnDemand = true, Gate = gate, WakePoll = TimeSpan.FromSeconds(1), SpareFor = TimeSpan.FromSeconds(2) };
        var loads = Loads(host);
        try
        {
            await Started(host, dir);
            using var encode = await gate.AdmitAsync(1000, wait: true, default); // ours on the card: a tool that doesn't fit waits
            int before;
            lock (looks) before = looks.Count;
            var q = Question(host, default);
            await Until(() => { lock (looks) return looks.Count > before; }, "the wake's first look");
            DateTime first;
            lock (looks) first = looks[before];

            // Half a second later, between two of its looks, a file's tool waits a moment for room.
            var gap = first.AddMilliseconds(500) - DateTime.UtcNow;
            if (gap > TimeSpan.Zero) await Task.Delay(gap);
            using (var cts = new CancellationTokenSource())
            {
                var tool = gate.AdmitAsync(40_000, wait: true, cts.Token);
                await Until(() => gate.Starved, "the tool waiting", 2);
                cts.Cancel();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => tool);
            }
            var ended = gate.LastStarved;
            Assert.True(ended < first.AddSeconds(1), "the tool waited until the wake's next look: the test can't tell");

            await q.WaitAsync(TimeSpan.FromSeconds(30));
            DateTime load;
            lock (loads) load = Assert.Single(loads);
            Assert.True(load >= ended.AddSeconds(1.9), $"loaded {(load - ended).TotalSeconds:0.0} s after the tool waited, not 2");
        }
        finally { await host.StopAsync(); }
    }

    [AiServerFixTests.WindowsFact]
    public async Task AToolWaitingForRoom_PutsAnAiWithOnlySweepQuestionsToSleepAtOnce_TheToolGetsIt_NotAFailedWake()
    {
        var dir = TestEnv.NewDir("ai-aside");
        var ai = AnsweringEngine(dir);
        var card = new Card(12_000);
        var log = new List<string>();
        var host = card.Ai = new AiHost(ai, l => { lock (log) log.Add(l); })
        {
            OnDemand = true, Gate = card.Gate, WakePoll = TimeSpan.FromMilliseconds(50), SpareFor = TimeSpan.Zero, IdleLimit = TimeSpan.FromHours(1),
        };
        try
        {
            await Started(host, dir);
            using var encode = await card.Gate.AdmitAsync(1000, wait: true, default); // ours on the card
            using var sweep = await host.UseAsync(true, default).WaitAsync(TimeSpan.FromSeconds(30)); // the sweep's question
            Assert.NotNull(sweep);
            int pid = Assert.Single(Starts(ai));
            int missed = host.Missed;

            // An encode that doesn't fit beside the awake AI (7,904 MiB free, 6,500 + the headroom needed). While a job is
            // paused it stays: the frozen tools hold their memory, and the chat may use it.
            var paused = new PauseGate();
            paused.Pause();
            Task<VramGate.Admission?> encode2;
            try
            {
                encode2 = card.Gate.AdmitAsync(6500, wait: true, default);
                await Until(() => card.Gate.Starved, "the encode waiting");
                await Task.Delay(500);
                Assert.Equal(AiState.Ready, host.State);
            }
            finally { paused.Resume(); }
            var t = Stopwatch.StartNew();
            using (await encode2.WaitAsync(TimeSpan.FromSeconds(30)))
                Assert.True(t.Elapsed < TimeSpan.FromSeconds(5), $"the encode waited {t.Elapsed.TotalSeconds:0.0} s for the AI's room");
            Assert.Equal(AiState.Asleep, host.State);
            Assert.True(AiServerFixTests.Gone(pid), "the AI that stepped aside still holds its memory");
            await Until(() => { lock (log) return log.Any(l => l.Contains("a file's tool waits")); }, "its note", 10);

            // Not a failed wake: no wait before the next, and the files that asked meanwhile weren't without it.
            Assert.Equal(missed, host.Missed);
            Assert.Equal(0, FailedWakes(host));
            Assert.True(host.CanWake);
            Assert.True(host.Proven);
        }
        finally { await host.StopAsync(); }
    }

    [AiServerFixTests.WindowsFact]
    public async Task AfterAStepAside_NoSweepWakeForAWhile()
    {
        var dir = TestEnv.NewDir("ai-aside-hold");
        var ai = AnsweringEngine(dir);
        var card = new Card(12_000);
        var host = card.Ai = new AiHost(ai, _ => { })
        {
            OnDemand = true, Gate = card.Gate, WakePoll = TimeSpan.FromMilliseconds(50), SpareFor = TimeSpan.Zero,
            AsideHold = TimeSpan.FromSeconds(2), IdleLimit = TimeSpan.FromHours(1),
        };
        var loads = Loads(host);
        try
        {
            await Started(host, dir);
            using var encode = await card.Gate.AdmitAsync(1000, wait: true, default);
            using (await host.UseAsync(true, default).WaitAsync(TimeSpan.FromSeconds(30)))
            using (await card.Gate.AdmitAsync(6500, wait: true, default).WaitAsync(TimeSpan.FromSeconds(30))) { } // it steps aside
            var aside = LastAside(host);
            Assert.NotEqual(default, aside);

            // The room is spare again at once, but the sweep's next question waits for the hold.
            await Question(host, default).WaitAsync(TimeSpan.FromSeconds(30));
            DateTime second;
            lock (loads) second = loads.Last();
            Assert.Equal(2, Starts(ai).Count);
            Assert.True(second >= aside.AddSeconds(1.9), $"woken {(second - aside).TotalSeconds:0.0} s after it stepped aside, not 2");
        }
        finally { await host.StopAsync(); }
    }

    [AiServerFixTests.WindowsFact]
    public async Task AnUrgentLease_OrUrgentUseAWhileAgo_KeepsItAwake_ForAToolWaitingForRoom()
    {
        var dir = TestEnv.NewDir("ai-aside-urgent");
        var ai = AnsweringEngine(dir);
        var card = new Card(12_000);
        var host = card.Ai = new AiHost(ai, _ => { })
        {
            OnDemand = true, Gate = card.Gate, WakePoll = TimeSpan.FromMilliseconds(50), SpareFor = TimeSpan.Zero,
            AsideHold = TimeSpan.Zero, IdleLimit = TimeSpan.FromSeconds(1.5),
        };
        try
        {
            await Started(host, dir);
            using var encode = await card.Gate.AdmitAsync(1000, wait: true, default);
            using var sweep = await host.UseAsync(true, default).WaitAsync(TimeSpan.FromSeconds(30)); // keeps it from idling
            var newFile = await NewFiles(() => host.LeaseAsync(true, default)).WaitAsync(TimeSpan.FromSeconds(30));
            Assert.NotNull(newFile);

            int pid = Assert.Single(Starts(ai));
            var tool = card.Gate.AdmitAsync(6500, wait: true, default);
            await Until(() => card.Gate.Starved, "the encode waiting");
            // A sweep question that comes now gets no lease on it: it waits for its next wake, and its row says so.
            var shown = new List<string>();
            var late = Task.Run(() => { AiHost.Waiting = s => { lock (shown) shown.Add(s); }; return host.LeaseAsync(true, default); });
            await Task.Delay(1000);
            Assert.Equal(AiState.Ready, host.State); // a new file's question holds it
            Assert.False(tool.IsCompleted);
            Assert.False(late.IsCompleted);
            lock (shown) Assert.Contains(shown, s => s.Contains("Waiting for the AI"));

            newFile!.Dispose();
            await Task.Delay(600);
            Assert.Equal(AiState.Ready, host.State); // its questions may come again for a while (IdleLimit)
            Assert.False(tool.IsCompleted);

            using (await tool.WaitAsync(TimeSpan.FromSeconds(10))) { } // then it steps aside
            Assert.True(AiServerFixTests.Gone(pid));
            using (var next = await late.WaitAsync(TimeSpan.FromSeconds(30))) Assert.NotNull(next); // woken again for it
            Assert.Equal(2, Starts(ai).Count);
        }
        finally { await host.StopAsync(); }
    }

    [AiServerFixTests.WindowsFact]
    public async Task AQuestionCutOffByAStepAside_IsAskedAgainAfterTheNextWake_ItsCallerGetsTheAnswer()
    {
        var dir = TestEnv.NewDir("ai-aside-reask");
        var ai = AnsweringEngine(dir);
        foreach (var rt in Directory.GetDirectories(Path.Combine(ai, "runtime")))
            File.WriteAllText(Path.Combine(rt, "slow.txt"), "3000"); // still answering when the encode comes
        var card = new Card(12_000);
        var host = card.Ai = new AiHost(ai, _ => { })
        {
            OnDemand = true, Gate = card.Gate, WakePoll = TimeSpan.FromMilliseconds(50), SpareFor = TimeSpan.Zero,
            AsideHold = TimeSpan.Zero, IdleLimit = TimeSpan.FromHours(1),
        };
        try
        {
            await Started(host, dir);
            using var encode = await card.Gate.AdmitAsync(1000, wait: true, default);
            var q = Question(host, default); // the sweep's
            await Until(() => host.State == AiState.Ready, "awake");
            await Task.Delay(300);
            int missed = host.Missed;
            using (await card.Gate.AdmitAsync(6500, wait: true, default).WaitAsync(TimeSpan.FromSeconds(30))) { } // it steps aside mid-answer
            Assert.False(q.IsCompleted);

            Assert.Equal("ok", (await q.WaitAsync(TimeSpan.FromSeconds(30)))["text"]!.GetValue<string>());
            Assert.Equal(2, Starts(ai).Count);
            Assert.Equal(missed, host.Missed); // not a question that went without the AI
            Assert.Equal(0, FailedWakes(host));
        }
        finally { await host.StopAsync(); }
    }

    [AiServerFixTests.WindowsFact]
    public async Task ANewFilesWake_KeepsItsRoomAtOnce_ChecksReadOnTheCpu_ItLoadsOnceTheRunningToolsEnd()
    {
        var dir = TestEnv.NewDir("ai-urgent-room");
        var ai = AnsweringEngine(dir);
        long free = 5_000; // room for a check beside our encode, not for the AI and the headroom
        var gate = new VramGate(_ => Task.FromResult<long?>(Interlocked.Read(ref free))) { Settle = TimeSpan.FromMilliseconds(100), Poll = TimeSpan.FromMilliseconds(50) };
        var host = new AiHost(ai, _ => { })
        {
            OnDemand = true, Gate = gate, WakePoll = TimeSpan.FromMilliseconds(50), ForceAfter = TimeSpan.FromHours(1), IdleLimit = TimeSpan.FromHours(1),
        };
        try
        {
            await Started(host, dir);
            var encode = await gate.AdmitAsync(1000, wait: true, default);
            var q = NewFiles(() => Question(host, default));
            await Until(() => Interlocked.Read(ref Tools.ReservedVramMib) == Need, "the room kept at once", 2);
            Assert.Null(await gate.AdmitAsync(500, wait: false, default)); // a check reads on the CPU
            Assert.Null(await gate.AdmitAsync(500, wait: true, default, ahead: true, cpu: true));
            var next = gate.AdmitAsync(500, wait: true, default); // a new encode waits
            await Task.Delay(300);
            Assert.False(next.IsCompleted);
            Assert.Empty(Starts(ai));

            encode.Dispose(); // the running encode ends
            Interlocked.Exchange(ref free, 30_000);
            Assert.Equal("ok", (await q.WaitAsync(TimeSpan.FromSeconds(30)))["text"]!.GetValue<string>());
            Assert.Single(Starts(ai));
            using (await next.WaitAsync(TimeSpan.FromSeconds(10))) { } // awake, its memory is in nvidia-smi's figure
        }
        finally
        {
            await host.StopAsync();
            Interlocked.Exchange(ref Tools.ReservedVramMib, 0);
        }
    }

    [AiServerFixTests.WindowsFact]
    public async Task SpareRoomNow_IsRoomForTheAiAndTheHeadroom_WithNoToolWaiting_OrItsAwake()
    {
        var dir = TestEnv.NewDir("ai-spare-now");
        var ai = AnsweringEngine(dir);
        long free = 30_000;
        var gate = new VramGate(_ => Task.FromResult<long?>(Interlocked.Read(ref free))) { Settle = TimeSpan.FromMilliseconds(100), Poll = TimeSpan.FromMilliseconds(50) };
        var host = new AiHost(ai, _ => { })
        {
            OnDemand = true, Gate = gate, WakePoll = TimeSpan.FromMilliseconds(50), SpareFor = TimeSpan.Zero, IdleLimit = TimeSpan.FromHours(1),
        };
        try
        {
            Assert.False(host.SpareRoomNow); // not started: nothing to wake
            await Started(host, dir);
            await Until(() => host.SpareRoomNow, "the card's room read", 5);
            using var encode = await gate.AdmitAsync(1000, wait: true, default); // ours on the card: the headroom too
            Interlocked.Exchange(ref free, 5_000);
            await Until(() => !host.SpareRoomNow, "no room for the AI and the headroom", 5);
            Interlocked.Exchange(ref free, 30_000);
            await Until(() => host.SpareRoomNow, "room again", 5);

            using (var cts = new CancellationTokenSource())
            {
                var big = gate.AdmitAsync(40_000, wait: true, cts.Token); // a file's tool waiting for room
                await Until(() => gate.Starved, "the tool waiting");
                Assert.False(host.SpareRoomNow);
                cts.Cancel();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => big);
            }
            await Until(() => host.SpareRoomNow, "nothing waiting", 5);
            using (var cts = new CancellationTokenSource())
            {
                var check = gate.AdmitAsync(40_000, wait: true, cts.Token, ahead: true); // a check waiting, with no place in line
                await Until(() => gate.Starved, "the check waiting");
                Assert.False(host.SpareRoomNow);
                cts.Cancel();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => check);
            }
            await Until(() => host.SpareRoomNow, "nothing waiting", 5);
            var pause = new PauseGate();
            pause.Pause();
            try
            {
                using var cts = new CancellationTokenSource();
                var held = Task.Run(() => { PauseGate.Current = pause; return gate.AdmitAsync(1000, wait: true, cts.Token); });
                await Task.Delay(300);
                Assert.False(host.SpareRoomNow); // a tool in line, though its job is paused
                cts.Cancel();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => held);
            }
            finally { pause.Resume(); }
            await Until(() => host.SpareRoomNow, "nothing waiting", 5);

            // Awake: yes, unless a tool waits for the room it holds (a new file's question keeps it from stepping aside).
            using (var newFile = await NewFiles(() => host.LeaseAsync(true, default)).WaitAsync(TimeSpan.FromSeconds(30)))
            {
                Interlocked.Exchange(ref free, 5_000);
                Assert.True(host.SpareRoomNow);
                using var cts = new CancellationTokenSource();
                var big = gate.AdmitAsync(40_000, wait: true, cts.Token);
                await Until(() => gate.Starved, "a tool waiting beside it");
                Assert.Equal(AiState.Ready, host.State);
                Assert.False(host.SpareRoomNow);
                cts.Cancel();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => big);
            }
        }
        finally { await host.StopAsync(); }
    }

    [AiServerFixTests.WindowsFact]
    public async Task SleepNow_PutsItToSleepOnceNoLeaseHoldsIt_NotAfterTheIdleWait()
    {
        var dir = TestEnv.NewDir("ai-sleep-now");
        var ai = AnsweringEngine(dir);
        var host = new AiHost(ai, _ => { })
        {
            OnDemand = true, Gate = new VramGate(_ => Task.FromResult<long?>(30_000)), WakePoll = TimeSpan.FromMilliseconds(50),
            SpareFor = TimeSpan.Zero, IdleLimit = TimeSpan.FromHours(1),
        };
        try
        {
            await Started(host, dir);
            var sweep = await host.UseAsync(true, default).WaitAsync(TimeSpan.FromSeconds(30));
            int pid = Assert.Single(Starts(ai));
            host.SleepNow(); // the sweep's end
            await Task.Delay(500);
            Assert.Equal(AiState.Ready, host.State); // its last question still holds it
            sweep!.Dispose();
            await Until(() => host.State == AiState.Asleep, "asleep", 5);
            Assert.True(AiServerFixTests.Gone(pid));

            // Asked again after the call (a new file's question meanwhile), it sleeps after IdleLimit as usual.
            var a = await host.UseAsync(true, default).WaitAsync(TimeSpan.FromSeconds(30));
            host.SleepNow();
            var b = await NewFiles(() => host.LeaseAsync(true, default)).WaitAsync(TimeSpan.FromSeconds(30));
            a!.Dispose();
            b!.Dispose();
            await Task.Delay(500);
            Assert.Equal(AiState.Ready, host.State);
        }
        finally { await host.StopAsync(); }
    }

    [AiServerFixTests.WindowsFact]
    public async Task AnAiOnTheCpu_NeverStepsAside_ItHoldsNoRoomOnTheCard()
    {
        var dir = TestEnv.NewDir("ai-cpu-aside");
        var ai = AnsweringEngine(dir, card: false);
        long free = 1_000;
        var gate = new VramGate(_ => Task.FromResult<long?>(Interlocked.Read(ref free))) { Settle = TimeSpan.FromMilliseconds(100), Poll = TimeSpan.FromMilliseconds(50) };
        var host = new AiHost(ai, _ => { }) { OnDemand = true, Gate = gate, WakePoll = TimeSpan.FromMilliseconds(50), IdleLimit = TimeSpan.FromHours(1) };
        try
        {
            await Started(host, dir);
            Assert.Equal("cpu", host.Backend);
            using var encode = await gate.AdmitAsync(500, wait: true, default);
            using var sweep = await host.UseAsync(true, default).WaitAsync(TimeSpan.FromSeconds(30));
            using var cts = new CancellationTokenSource();
            var tool = gate.AdmitAsync(4000, wait: true, cts.Token);
            await Until(() => gate.Starved, "a tool waiting for room");
            using (var more = await host.UseAsync(true, default).WaitAsync(TimeSpan.FromSeconds(5))) Assert.NotNull(more); // its questions go on
            await Task.Delay(500);
            Assert.Equal(AiState.Ready, host.State);
            Assert.Single(Starts(ai)); // never put to sleep meanwhile
            Assert.True(host.SpareRoomNow);
            cts.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => tool);
        }
        finally { await host.StopAsync(); }
    }

    [AiServerFixTests.WindowsFact]
    public async Task TheChatsQuestion_KeepsTheAiItsRoomAtOnce()
    {
        TestEnv.Init();
        var dir = TestEnv.NewDir("ai-chat-room");
        var ai = AnsweringEngine(dir);
        var gate = new VramGate(_ => Task.FromResult<long?>(5_000)) { Settle = TimeSpan.FromMilliseconds(100), Poll = TimeSpan.FromMilliseconds(50) };
        var host = new AiHost(ai, _ => { }) { OnDemand = true, Gate = gate, WakePoll = TimeSpan.FromMilliseconds(50), ForceAfter = TimeSpan.FromHours(1) };
        using var engine = new Engine(TestEnv.FastSettings(dir), History.Load(Path.Combine(dir, "h.json"))) { LogPath = Path.Combine(dir, "log.txt") };
        try
        {
            await Started(host, dir);
            using var encode = await gate.AdmitAsync(1000, wait: true, default); // the card full beside it
            using var cts = new CancellationTokenSource();
            var reply = new ChatSession(engine, () => host.Client).SendAsync("hello", cts.Token); // he waits for its answer
            await Until(() => Interlocked.Read(ref Tools.ReservedVramMib) == Need, "the chat's room kept at once", 3);
            cts.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => reply);
        }
        finally
        {
            await host.StopAsync();
            Interlocked.Exchange(ref Tools.ReservedVramMib, 0);
        }
    }

    [Fact]
    public async Task SpareRoom_LeavesTheFirstToolInLineItsNeed_ALookKeepsNothing()
    {
        long free = 25_000;
        var gate = new VramGate(_ => Task.FromResult<long?>(Interlocked.Read(ref free))) { Settle = TimeSpan.FromMilliseconds(50), Poll = TimeSpan.FromMilliseconds(20) };
        using var encode = await gate.AdmitAsync(1000, wait: true, default); // ours on the card: the headroom too
        await Task.Delay(100); // settled
        var pause = new PauseGate();
        pause.Pause();
        try
        {
            Assert.True(await gate.ReserveAsync(Need, default, spare: true, keep: false));
            Assert.Equal(0, Interlocked.Read(ref Tools.ReservedVramMib)); // only looked

            // A file's encode in line (its job paused, so it isn't waiting for room yet): the sweep's AI leaves it its room.
            using var cts = new CancellationTokenSource();
            var held = Task.Run(() => { PauseGate.Current = pause; return gate.AdmitAsync(20_000, wait: true, cts.Token); });
            await Task.Delay(100);
            Assert.False(gate.Starved);
            Assert.False(await gate.ReserveAsync(Need, default, spare: true, keep: false)); // 25,000 less its 20,000
            Assert.True(await gate.ReserveAsync(Need, default)); // an urgent wake's doesn't
            cts.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => held);

            // A check waiting for room, with no place in line: no spare room either.
            using var waits = new CancellationTokenSource();
            var check = gate.AdmitAsync(30_000, wait: true, waits.Token, ahead: true);
            await Until(() => gate.Starved, "the check waiting");
            Assert.False(await gate.ReserveAsync(Need, default, spare: true, keep: false));
            waits.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => check);
        }
        finally
        {
            pause.Resume();
            Interlocked.Exchange(ref Tools.ReservedVramMib, 0);
        }
    }

    [Fact]
    public async Task TheSweepsTools_TakeOnlySpareRoom_NeverAheadOfAToolWaiting_NorMakingOneWait()
    {
        long free = 1_000;
        var gate = new VramGate(_ => Task.FromResult<long?>(Interlocked.Read(ref free))) { Settle = TimeSpan.FromMilliseconds(50), Poll = TimeSpan.FromMilliseconds(20) };

        // Nothing of ours on the card isn't spare room (a file's encode would go anyway): another program's memory fills it.
        var alone = Sweeps(() => gate.AdmitAsync(2700, wait: true, default));
        await Task.Delay(300);
        Assert.False(alone.IsCompleted);
        Assert.False(gate.Starved); // the AI doesn't step aside for the sweep's own tools
        Interlocked.Exchange(ref free, 10_000);
        using (await alone.WaitAsync(TimeSpan.FromSeconds(5))) { }

        using var encode = await gate.AdmitAsync(1000, wait: true, default); // ours on the card
        await Task.Delay(100); // settled

        // A file's encode in line, held by its job's pause: no sweep tool goes before it, though one would fit.
        var pause = new PauseGate();
        pause.Pause();
        try
        {
            using var cts = new CancellationTokenSource();
            var held = Task.Run(() => { PauseGate.Current = pause; return gate.AdmitAsync(1000, wait: true, cts.Token); });
            await Task.Delay(100);
            var whisper = Sweeps(() => gate.AdmitAsync(2700, wait: true, default));
            await Task.Delay(300);
            Assert.False(whisper.IsCompleted);
            cts.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => held);
            using (await whisper.WaitAsync(TimeSpan.FromSeconds(5))) { }
        }
        finally { pause.Resume(); }

        // A check waiting for room ahead of the encodes (no place in line): likewise.
        using (var cts = new CancellationTokenSource())
        {
            var check = gate.AdmitAsync(20_000, wait: true, cts.Token, ahead: true);
            await Until(() => gate.Starved, "the check waiting");
            var whisper = Sweeps(() => gate.AdmitAsync(2700, wait: true, default));
            await Task.Delay(300);
            Assert.False(whisper.IsCompleted);
            cts.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => check);
            using (await whisper.WaitAsync(TimeSpan.FromSeconds(5))) { }
        }

        // A sweep tool waiting takes no place in line: an encode after it goes as soon as it fits, and the AI isn't told
        // to step aside.
        await Task.Delay(100);
        Interlocked.Exchange(ref free, 4_000);
        var waiting = Sweeps(() => gate.AdmitAsync(2700, wait: true, default));
        await Task.Delay(300);
        Assert.False(waiting.IsCompleted);
        Assert.False(gate.Starved);
        using (await gate.AdmitAsync(1000, wait: true, default).WaitAsync(TimeSpan.FromSeconds(5))) { }
        Interlocked.Exchange(ref free, 10_000);
        using (await waiting.WaitAsync(TimeSpan.FromSeconds(5))) { }
    }

    [Fact]
    public async Task Starved_OnlyOnceAToolFailedItsRoomTest_AfterItsPauseWait()
    {
        long free = 1_000;
        var gate = new VramGate(_ => Task.FromResult<long?>(Interlocked.Read(ref free))) { Settle = TimeSpan.FromMilliseconds(50), Poll = TimeSpan.FromMilliseconds(20) };
        using var encode = await gate.AdmitAsync(500, wait: true, default); // ours on the card: a tool that doesn't fit waits
        var pause = new PauseGate();
        pause.Pause();
        try
        {
            var tool = Task.Run(() => { PauseGate.Current = pause; return gate.AdmitAsync(4000, wait: true, default); });
            await Task.Delay(300);
            Assert.False(gate.Starved); // in line, but its job is paused: it waits for the resume, not for room

            pause.Resume();
            await Until(() => gate.Starved, "its room test failed", 5);
            pause.Pause();
            await Until(() => !gate.Starved, "paused again", 5);
            pause.Resume();
            await Until(() => gate.Starved, "waiting for room again", 5);

            Interlocked.Exchange(ref free, 10_000);
            using (await tool.WaitAsync(TimeSpan.FromSeconds(5))) Assert.False(gate.Starved);
        }
        finally { pause.Resume(); }
    }
}
