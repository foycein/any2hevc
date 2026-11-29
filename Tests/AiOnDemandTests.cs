using System.Reflection;
using System.Text.Json.Nodes;
using Any2Hevc.Ai;
using Any2Hevc.Subs;
using Xunit;

namespace Any2Hevc.Tests;

/// <summary>
/// The app's AI sleeps (not in the graphics card's memory) while no AI work waits, so twelve files' encodes and checks
/// have the card; a question wakes it once the card has room, and it sleeps again after a while without one.
/// </summary>
[Collection("ffmpeg")] // the room kept for the AI (Tools.ReservedVramMib) is the whole process's
public class AiOnDemandTests
{
    /// <summary>
    /// An AI folder whose engine, for every backend, is a stand-in llama-server: it lists one 32 GB graphics card, notes each
    /// start in starts.txt, runs <paramref name="then"/>, and answers /health and every question ({"text":"ok"}) on its port
    /// (each question after the milliseconds a slow.txt beside it says). Without <paramref name="card"/> it lists none: the AI
    /// runs on the CPU.
    /// </summary>
    internal static string AnsweringEngine(string dir, string then = "", bool card = true)
    {
        var engine = AiServerFixTests.StandIn(dir, "llama-server", """
            using System; using System.IO; using System.Net; using System.Net.Sockets; using System.Text; using System.Threading;
            class P {
              static void Main(string[] a) {
                if (Array.IndexOf(a, "--list-devices") >= 0) { /*CARD*/Console.WriteLine("  CUDA0: NVIDIA Stand-in (32606 MiB, 30000 MiB free)"); return; }
                int port = int.Parse(a[Array.IndexOf(a, "--port") + 1]);
                File.AppendAllText("starts.txt", System.Diagnostics.Process.GetCurrentProcess().Id + "\n");
                /*THEN*/
                var l = new TcpListener(IPAddress.Loopback, port);
                l.Start();
                while (true) { var c = l.AcceptTcpClient(); ThreadPool.QueueUserWorkItem(_ => Serve(c)); }
              }
              static void Serve(TcpClient c) {
                try {
                  using (c) {
                    var s = c.GetStream(); var head = new StringBuilder(); var one = new byte[1];
                    while (!head.ToString().EndsWith("\r\n\r\n")) { if (s.Read(one, 0, 1) <= 0) return; head.Append((char)one[0]); }
                    int len = 0;
                    foreach (var line in head.ToString().Split('\n'))
                      if (line.ToLowerInvariant().StartsWith("content-length:")) len = int.Parse(line.Substring(15).Trim());
                    var body = new byte[len]; int got = 0;
                    while (got < len) { int n = s.Read(body, got, len - got); if (n <= 0) break; got += n; }
                    if (!head.ToString().StartsWith("GET") && File.Exists("slow.txt")) Thread.Sleep(int.Parse(File.ReadAllText("slow.txt")));
                    string reply = head.ToString().StartsWith("GET") ? "{\"status\":\"ok\"}"
                      : "{\"choices\":[{\"message\":{\"role\":\"assistant\",\"content\":\"{\\\"text\\\":\\\"ok\\\"}\"}}]}";
                    var r = Encoding.UTF8.GetBytes("HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nConnection: close\r\nContent-Length: " +
                      Encoding.UTF8.GetByteCount(reply) + "\r\n\r\n" + reply);
                    s.Write(r, 0, r.Length);
                  }
                } catch { }
              }
            }
            """.Replace("/*THEN*/", then).Replace("/*CARD*/", card ? "" : "if (false) "));
        var ai = Path.Combine(dir, "ai");
        foreach (var backend in new[] { "cuda", "vulkan", "cpu" })
        {
            var rt = Path.Combine(ai, "runtime", $"{AiCatalog.RuntimeTag}-{backend}");
            Directory.CreateDirectory(rt);
            File.Copy(engine, Path.Combine(rt, "llama-server.exe"));
            File.WriteAllText(Path.Combine(rt, ".complete"), AiCatalog.RuntimeTag);
        }
        return ai;
    }

    /// <summary>The engine processes started so far, from every backend's folder.</summary>
    internal static List<int> Starts(string ai) => Directory.EnumerateFiles(Path.Combine(ai, "runtime"), "starts.txt", SearchOption.AllDirectories)
        .SelectMany(File.ReadAllLines).Where(l => l.Length > 0).Select(int.Parse).ToList();

    internal static Task<JsonObject> Question(AiHost host, CancellationToken ct, bool wake = true) =>
        AiHost.AskAsync(host.Client, () => host.Client!.AskJsonAsync("s", "u", AiClient.Obj(("text", AiClient.Str())), ct), ct, wake);

    /// <summary>Asked for a new file's job: its questions are urgent.</summary>
    internal static Task<T> NewFiles<T>(Func<Task<T>> ask) => Task.Run(() => { AiHost.Urgent = true; return ask(); });

    internal static async Task Until(Func<bool> done, string what, int seconds = 30)
    {
        var until = DateTime.UtcNow.AddSeconds(seconds);
        while (!done())
        {
            Assert.True(DateTime.UtcNow < until, "timed out waiting: " + what);
            await Task.Delay(20);
        }
    }

    [AiServerFixTests.WindowsFact]
    public async Task Asleep_UntilAsked_WakesOnceTheCardHasRoom_SleepsAgainWhenIdle_TheSameClientReachesItAgain()
    {
        var dir = TestEnv.NewDir("ai-wake");
        var ai = AnsweringEngine(dir);
        long free = 1000; // twelve encodes on the card
        var gate = new VramGate(_ => Task.FromResult<long?>(Interlocked.Read(ref free)));
        var host = new AiHost(ai, _ => { }) { OnDemand = true, SpareFor = TimeSpan.Zero, Gate = gate, IdleLimit = TimeSpan.FromSeconds(3), WakePoll = TimeSpan.FromMilliseconds(50) };
        try
        {
            await host.StartAsync(testModel: (LibraryTests.Touch(dir, "m.gguf"), LibraryTests.Touch(dir, "mm.gguf")));
            Assert.Equal(AiState.Asleep, host.State);
            Assert.True(host.CanWake);
            Assert.Empty(Starts(ai)); // set up, not loaded
            long need = AiHost.FootprintMib(host.Model!, host.Backend);
            Assert.Equal(4096, need); // the stand-in card is an NVIDIA one: the AI needs room there

            // What can do without the AI doesn't wake it.
            await Assert.ThrowsAsync<InvalidOperationException>(() => Question(host, default, wake: false));
            var advisor = new Advisor(host, _ => { });
            Assert.False(advisor.Ready);
            Assert.True(advisor.Available);
            Assert.Null(await advisor.TuneAsync(new[] { new byte[] { 1 } }, new MediaInfo(), default));
            Assert.Empty(Starts(ai));

            // A question that needs it waits while the card has no room, and leaves the files' tools alone meanwhile.
            var client = host.Client;
            var first = Question(host, default);
            await Until(() => host.State == AiState.Starting, "the wake");
            await Task.Delay(300);
            Assert.False(first.IsCompleted);
            Assert.Empty(Starts(ai));
            Assert.Equal(0, Interlocked.Read(ref Tools.ReservedVramMib)); // not yet: new tools still go on the card

            // A tool just started (its memory not in nvidia-smi's figure yet) counts against the room.
            using (await gate.AdmitAsync(1000, wait: true, default)) // with nothing of ours on the card it goes at once
            {
                Interlocked.Exchange(ref free, need + VramGate.HeadroomMib + 500);
                await Task.Delay(300);
                Assert.Equal(0, Interlocked.Read(ref Tools.ReservedVramMib));
                Assert.Empty(Starts(ai));
            }
            Assert.Equal("ok", (await first.WaitAsync(TimeSpan.FromSeconds(30)))["text"]!.GetValue<string>());
            Assert.Single(Starts(ai));
            Assert.Equal(AiState.Ready, host.State); // asleep only after IdleLimit (3 s) without a question
            Assert.Equal(0, Interlocked.Read(ref Tools.ReservedVramMib)); // awake, its memory is in nvidia-smi's figure

            // A while without questions: asleep again, its engine gone.
            int pid = Starts(ai)[0];
            await Until(() => host.State == AiState.Asleep, "sleep");
            Assert.True(AiServerFixTests.Gone(pid), "the sleeping AI's engine still runs (and holds its graphics memory)");

            // Woken again for the next question, on the same client (the subtitle tools of a running job hold it).
            Assert.Same(client, host.Client);
            Assert.Equal("ok", (await Question(host, default).WaitAsync(TimeSpan.FromSeconds(30)))["text"]!.GetValue<string>());
            Assert.Equal(2, Starts(ai).Count);
            Assert.Same(client, host.Client);
        }
        finally { await host.StopAsync(); }
        Assert.All(Starts(ai), p => Assert.True(AiServerFixTests.Gone(p)));
    }

    [AiServerFixTests.WindowsFact]
    public async Task TheSweepsWake_NeverKeepsTheAiItsRoom_TheChatsAtOnce_AndAWakeNobodyWaitsForIsDropped()
    {
        var dir = TestEnv.NewDir("ai-force");
        var ai = AnsweringEngine(dir);
        // The card stays this full: room for a check beside our encode, not for the AI (4,096 MiB) and the headroom.
        var gate = new VramGate(_ => Task.FromResult<long?>(5000));
        var host = new AiHost(ai, _ => { })
        {
            OnDemand = true, Gate = gate, WakePoll = TimeSpan.FromMilliseconds(50), ForceAfter = TimeSpan.FromSeconds(5),
        };
        try
        {
            await host.StartAsync(testModel: (LibraryTests.Touch(dir, "m.gguf"), LibraryTests.Touch(dir, "mm.gguf")));
            long need = AiHost.FootprintMib(host.Model!, host.Backend);
            using var encode = await gate.AdmitAsync(1000, wait: true, default);

            // The sweep's question takes only room the files' tools leave by themselves: even after a while, new ones don't
            // leave it any (conversions first).
            using (var cts = new CancellationTokenSource())
            {
                var q = Question(host, cts.Token);
                await Task.Delay(5500); // past ForceAfter
                Assert.Equal(0, Interlocked.Read(ref Tools.ReservedVramMib));
                using (var check = await gate.AdmitAsync(500, wait: false, default)) Assert.NotNull(check); // a check still goes on the card
                cts.Cancel(); // the files stopped: nobody waits for the AI
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => q);
            }
            await Until(() => host.State == AiState.Asleep && Interlocked.Read(ref Tools.ReservedVramMib) == 0, "the wake dropped");
            Assert.Empty(Starts(ai));

            // The chat: someone waits for its answer, so the room is kept at once.
            using (var cts = new CancellationTokenSource())
            {
                var chat = host.UseAsync(wake: true, cts.Token, chat: true);
                await Until(() => Interlocked.Read(ref Tools.ReservedVramMib) == need, "the chat's room kept", seconds: 3); // ForceAfter: 5 s
                cts.Cancel();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => chat);
            }
            await Until(() => host.State == AiState.Asleep && Interlocked.Read(ref Tools.ReservedVramMib) == 0, "the chat's wake dropped");
            Assert.Empty(Starts(ai));
        }
        finally
        {
            await host.StopAsync();
            Interlocked.Exchange(ref Tools.ReservedVramMib, 0);
        }
    }

    [AiServerFixTests.WindowsFact]
    public async Task TheLanguageGuess_WakesTheAi_TheLookAtTheFinishedFile_DoesNot()
    {
        var dir = TestEnv.NewDir("ai-who");
        var ai = AnsweringEngine(dir);
        var host = new AiHost(ai, _ => { }) { OnDemand = true, SpareFor = TimeSpan.Zero, Gate = new VramGate(_ => Task.FromResult<long?>(30_000)), WakePoll = TimeSpan.FromMilliseconds(50) };
        try
        {
            await host.StartAsync(testModel: (LibraryTests.Touch(dir, "m.gguf"), LibraryTests.Touch(dir, "mm.gguf")));
            var advisor = new Advisor(host, _ => { });
            Assert.Null(await advisor.VisualCheckAsync(new[] { new byte[] { 1 } }, default));
            Assert.Null(await advisor.AdviseAsync("failed", new MediaInfo(), "f.mkv", "", default));
            Assert.Empty(Starts(ai));
            await advisor.GuessOriginalLanguageAsync("Show/S01E01.mkv", new[] { "1. eng: aac 2ch", "2. jpn: aac 2ch" }, default); // dubs are deleted on it
            Assert.Single(Starts(ai));
            Assert.Equal(AiState.Ready, host.State);
            Assert.True(advisor.Ready);
        }
        finally { await host.StopAsync(); }
    }

    [AiServerFixTests.WindowsFact]
    public async Task TheLookAtAFileItSawDamageIn_WakesTheAi()
    {
        // After major damage no try of that file goes in unlooked: that look wakes it (the usual look doesn't).
        var dir = TestEnv.NewDir("ai-look-again");
        var ai = AnsweringEngine(dir);
        var host = new AiHost(ai, _ => { }) { OnDemand = true, SpareFor = TimeSpan.Zero, Gate = new VramGate(_ => Task.FromResult<long?>(30_000)), WakePoll = TimeSpan.FromMilliseconds(50) };
        try
        {
            await host.StartAsync(testModel: (LibraryTests.Touch(dir, "m.gguf"), LibraryTests.Touch(dir, "mm.gguf")));
            await new Advisor(host, _ => { }).LookAgainAsync(new[] { new byte[] { 1 } }, default);
            Assert.Single(Starts(ai));
        }
        finally { await host.StopAsync(); }
    }

    [AiServerFixTests.WindowsFact]
    public async Task APausedJobsQuestion_WaitsForTheResume_BeforeItWakesTheAi()
    {
        // A paused job's lease waits for the pause first: woken then, the AI would load beside the frozen tools, and the
        // job's row would say it waits for the AI instead of being paused.
        var dir = TestEnv.NewDir("ai-pausedask");
        var ai = AnsweringEngine(dir);
        var host = new AiHost(ai, _ => { })
        {
            OnDemand = true, SpareFor = TimeSpan.Zero, Gate = new VramGate(_ => Task.FromResult<long?>(100_000)), WakePoll = TimeSpan.FromMilliseconds(50),
            IdleLimit = TimeSpan.FromHours(1),
        };
        var pause = new PauseGate();
        var shown = new List<string>();
        try
        {
            await host.StartAsync(testModel: (LibraryTests.Touch(dir, "m.gguf"), LibraryTests.Touch(dir, "mm.gguf")));
            Assert.Equal(AiState.Asleep, host.State);
            pause.Pause();
            var question = Task.Run(() =>
            {
                PauseGate.Current = pause;
                AiHost.Waiting = shown.Add;
                return Question(host, default);
            });
            await Task.Delay(1000);
            Assert.False(question.IsCompleted);
            Assert.Empty(Starts(ai));
            Assert.Equal(AiState.Asleep, host.State);
            Assert.Empty(shown);

            pause.Resume();
            await question.WaitAsync(TimeSpan.FromSeconds(30));
            Assert.Single(Starts(ai));
            Assert.Contains(shown, s => s.Contains("Waiting for the AI"));
        }
        finally { pause.Resume(); await host.StopAsync(); }
    }

    [Fact]
    public async Task APause_DoesntWakeItForTheFiles_TheChatWakesItAtOnceForItself_AsleepAgainOnceTheyResume()
    {
        // Before, a file's wake that had waited 10 minutes loaded the 27B beside the paused files' tools, and after Resume it
        // stayed squeezed in beside them (the a615d08 run: everything 20 times slower). The chat waited those 10 minutes.
        var dir = TestEnv.NewDir("ai-pause");
        var ai = AnsweringEngine(dir);
        long free = 1000; // the paused files' tools keep their memory
        var gate = new VramGate(_ => Task.FromResult<long?>(Interlocked.Read(ref free)));
        var host = new AiHost(ai, _ => { })
        {
            OnDemand = true, Gate = gate, WakePoll = TimeSpan.FromMilliseconds(50), ForceAfter = TimeSpan.FromSeconds(3),
            RoomLimit = TimeSpan.FromMilliseconds(200), IdleLimit = TimeSpan.FromHours(1),
        };
        var pause = new PauseGate();
        try
        {
            await host.StartAsync(testModel: (LibraryTests.Touch(dir, "m.gguf"), LibraryTests.Touch(dir, "mm.gguf")));
            var encode = await gate.AdmitAsync(1000, wait: true, default); // ours on the card
            var file = Question(host, default);
            await Until(() => host.State == AiState.Starting, "the file's wake");
            await Task.Delay(400); // past RoomLimit: it waits for the encode's room (only with nothing of ours on the card it'd load)
            Assert.Empty(Starts(ai));
            pause.Pause();
            await Task.Delay(3500); // past ForceAfter, paused: a pause's time doesn't count
            Assert.Empty(Starts(ai));
            Assert.Equal(0, Interlocked.Read(ref Tools.ReservedVramMib)); // no room kept for it yet

            // The chat, during the pause: loaded at once, for the chat alone.
            using (var chat = await host.UseAsync(wake: true, default, chat: true).WaitAsync(TimeSpan.FromSeconds(30)))
            {
                Assert.NotNull(chat);
                Assert.Single(Starts(ai));
                Assert.Equal(AiState.Ready, host.State);
                await Task.Delay(300);
                Assert.False(file.IsCompleted); // a file's question isn't asked beside the frozen tools
            }
            await Task.Delay(300);
            Assert.Equal(AiState.Ready, host.State); // still paused: it stays for the chat's next question
            int first = Starts(ai)[0];

            pause.Resume();
            // Asleep, and within a poll waking again for the file's question (which waits for room): a moment to miss.
            await Until(() => host.State != AiState.Ready, "asleep once the files resume");
            Assert.True(AiServerFixTests.Gone(first), "the chat's AI stays beside the resumed files");

            // The file's question wakes it again once there's room.
            Interlocked.Exchange(ref free, 30_000);
            encode.Dispose();
            Assert.Equal("ok", (await file.WaitAsync(TimeSpan.FromSeconds(30)))["text"]!.GetValue<string>());
            Assert.Equal(2, Starts(ai).Count);
        }
        finally
        {
            pause.Resume();
            await host.StopAsync();
            Interlocked.Exchange(ref Tools.ReservedVramMib, 0);
        }
    }

    [AiServerFixTests.WindowsFact]
    public async Task TheAiStoppedWhileAQuestionWaitsForItsWake_GivesNoAnswer_TheJobIsntStopped()
    {
        // Settings > AI changed while files wait for the wake: their questions go without it, as when it's off. Before,
        // the cancelled wake reached them as a stop, and they started over.
        var dir = TestEnv.NewDir("ai-stop-wake");
        var ai = AnsweringEngine(dir);
        var host = new AiHost(ai, _ => { }) { OnDemand = true, Gate = new VramGate(_ => Task.FromResult<long?>(1000)), WakePoll = TimeSpan.FromMilliseconds(50) };
        try
        {
            await host.StartAsync(testModel: (LibraryTests.Touch(dir, "m.gguf"), LibraryTests.Touch(dir, "mm.gguf")));
            var q = Question(host, default);
            await Until(() => host.State == AiState.Starting, "the wake");
            await host.StopAsync();
            await Assert.ThrowsAsync<InvalidOperationException>(() => q.WaitAsync(TimeSpan.FromSeconds(30)));
        }
        finally
        {
            await host.StopAsync();
            Interlocked.Exchange(ref Tools.ReservedVramMib, 0);
        }
        Assert.Empty(Starts(ai));
    }

    [AiServerFixTests.WindowsFact]
    public async Task AWakeThatFails_ShowsIt_GoesWithoutItAWhile_ThenWakesAgain_EachFailureWaitingLonger()
    {
        // Before, a failed wake left it looking ready to wake: files done meanwhile went without Arabic and nothing queued
        // them again; an engine that never got ready was tried every 5 minutes, each time keeping the card's room 30 minutes.
        var dir = TestEnv.NewDir("ai-wake-fails");
        var ai = AiServerFixTests.NeverReadyEngine(dir, "System.IO.File.AppendAllText(\"starts.txt\", System.Diagnostics.Process.GetCurrentProcess().Id + \"\\n\");");
        var host = new AiHost(ai, _ => { })
        {
            OnDemand = true, Gate = new VramGate(_ => Task.FromResult<long?>(30_000)), WakePoll = TimeSpan.FromMilliseconds(50),
            StartLimit = TimeSpan.FromSeconds(1), WakeLimit = TimeSpan.FromSeconds(1), RetryAfter = TimeSpan.FromSeconds(2),
        };
        // What the app hears (Changed), timed as it happens: the test's own steps can run late on a busy PC.
        var heard = new List<(DateTime At, AiState State, string Status)>();
        host.Changed += () => { lock (heard) heard.Add((DateTime.UtcNow, host.State, host.Status)); };
        (DateTime At, AiState State, string Status)[] Heard(AiState s) { lock (heard) return heard.Where(h => h.State == s).ToArray(); }
        try
        {
            await host.StartAsync(testModel: (LibraryTests.Touch(dir, "m.gguf"), LibraryTests.Touch(dir, "mm.gguf")));
            Assert.True(host.CanWake);
            await Assert.ThrowsAsync<InvalidOperationException>(() => Question(host, default)); // no answer: the file goes on without it
            // Failed (CanWake false: files started meanwhile know it) until the wait's end tells the app, which then queues
            // their subtitles.
            var failed = Assert.Single(Heard(AiState.Failed));
            Assert.Contains("couldn't wake", failed.Status);
            Assert.Equal(0, Interlocked.Read(ref Tools.ReservedVramMib));
            Assert.All(Starts(ai), p => Assert.True(AiServerFixTests.Gone(p), "the engine that missed its limit still runs"));
            await Until(() => Heard(AiState.Asleep).Any(h => h.At > failed.At), "the wait's end");
            Assert.True(host.CanWake);
            var first = Heard(AiState.Asleep).First(h => h.At > failed.At).At - failed.At;
            Assert.True(first >= TimeSpan.FromSeconds(1.8), $"the wait was {first.TotalSeconds:0.0} s, not 2");

            // Again: twice as long this time.
            await Assert.ThrowsAsync<InvalidOperationException>(() => Question(host, default));
            var again = Heard(AiState.Failed).Last();
            Assert.True(again.At > failed.At);
            await Until(() => Heard(AiState.Asleep).Any(h => h.At > again.At), "the second wait's end");
            var second = Heard(AiState.Asleep).First(h => h.At > again.At).At - again.At;
            Assert.True(second >= TimeSpan.FromSeconds(3.6), $"the second wait was {second.TotalSeconds:0.0} s, not 4");
            Assert.Equal(2, Starts(ai).Count);
        }
        finally { await host.StopAsync(); }
        Assert.All(Starts(ai), p => Assert.True(AiServerFixTests.Gone(p)));
    }

    [AiServerFixTests.WindowsFact]
    public async Task AWakeAfterTheFirst_IsHeldToItsOwnShorterLimit()
    {
        // The first load may compile the card's kernels (30 min); before, a later wake whose engine never got ready kept the
        // card's room that long too, at every try.
        var dir = TestEnv.NewDir("ai-wake-limit");
        var ai = AnsweringEngine(dir, "if (File.Exists(\"served.txt\")) Thread.Sleep(-1); File.WriteAllText(\"served.txt\", \"\");");
        var host = new AiHost(ai, _ => { })
        {
            OnDemand = true, SpareFor = TimeSpan.Zero, Gate = new VramGate(_ => Task.FromResult<long?>(30_000)), WakePoll = TimeSpan.FromMilliseconds(50),
            IdleLimit = TimeSpan.FromSeconds(1), StartLimit = TimeSpan.FromMinutes(2), WakeLimit = TimeSpan.FromSeconds(2),
        };
        try
        {
            await host.StartAsync(testModel: (LibraryTests.Touch(dir, "m.gguf"), LibraryTests.Touch(dir, "mm.gguf")));
            Assert.False(host.Proven); // not woken yet: a subtitle job wakes it before copying its file
            Assert.Equal("ok", (await Question(host, default).WaitAsync(TimeSpan.FromSeconds(30)))["text"]!.GetValue<string>());
            Assert.True(host.Proven);
            await Until(() => host.State == AiState.Asleep, "sleep");
            var t = System.Diagnostics.Stopwatch.StartNew();
            await Assert.ThrowsAsync<InvalidOperationException>(() => Question(host, default).WaitAsync(TimeSpan.FromSeconds(20)));
            Assert.True(t.Elapsed < TimeSpan.FromSeconds(15), $"the second wake took {t.Elapsed.TotalSeconds:0} s");
            Assert.Equal(AiState.Failed, host.State);
            Assert.False(host.Proven); // a driver update after it had worked, say: woken first again
        }
        finally { await host.StopAsync(); }
        Assert.Equal(2, Starts(ai).Count);
        Assert.All(Starts(ai), p => Assert.True(AiServerFixTests.Gone(p)));
    }

    [AiServerFixTests.WindowsFact]
    public async Task ASubtitleJobsEarlyWake_KeepsTheAiAwakeThroughItsCopy()
    {
        // An AI not yet proven is woken before the job copies its film, so a wake that fails costs no copy. Its lease went at
        // once: it slept again during the copy (2 min idle; a film's copy takes 4) and the first question woke it a second
        // time, another wait for room on a full card.
        TestEnv.Init();
        var dir = TestEnv.NewDir("ai-early-held");
        var lib = Path.Combine(dir, "lib");
        new MediaBuilder(dir).Seconds(61).SmallVideo().Audio("aac", 2, "eng").Srt("eng", events: 6).Build("lib/Movie/Movie.mkv");
        var history = History.Load(Path.Combine(dir, "h.json"));
        using (var first = new Engine(TestEnv.FastSettings(lib), history) { LogPath = Path.Combine(dir, "log1.txt"), SubtitleTools = () => new SubtitleTools() })
        {
            await first.ScanAsync();
            await first.RunAsync().WaitAsync(TimeSpan.FromMinutes(3)); // converted, its Arabic missing (no AI)
        }
        var ai = AnsweringEngine(dir);
        var host = new AiHost(ai, _ => { })
        {
            // Asleep as soon as no lease holds it: the job's own steps before its first question (its probe, the copy)
            // outlast that.
            OnDemand = true, SpareFor = TimeSpan.Zero, Gate = new VramGate(_ => Task.FromResult<long?>(30_000)), WakePoll = TimeSpan.FromMilliseconds(20),
            IdleLimit = TimeSpan.FromMilliseconds(1),
        };
        try
        {
            await host.StartAsync(testModel: (LibraryTests.Touch(dir, "m.gguf"), LibraryTests.Touch(dir, "mm.gguf")));
            using var engine = new Engine(TestEnv.FastSettings(lib), history)
            {
                LogPath = Path.Combine(dir, "log2.txt"), SweepRoom = () => true,
                SubtitleTools = () => new SubtitleTools { Ai = host.Client, Glossaries = new Glossaries(Path.Combine(dir, "g")) },
            };
            await engine.ScanAsync();
            Assert.Equal(1, engine.QueueSweep());
            await engine.RunAsync().WaitAsync(TimeSpan.FromMinutes(3));
            Assert.Single(Starts(ai)); // woken once, before the copy, not again at its first question
        }
        finally { await host.StopAsync(); }
    }

    [AiServerFixTests.WindowsFact]
    public async Task AnAiThatKeepsFailingToWake_NoLongerHoldsTheFilesToolsBack()
    {
        // A model damaged on disk, or a driver its runtime can't use, fails every load within seconds: before each failure
        // the files' new tools were held back for its room (checks on the CPU, encodes waiting) for hours, at every try.
        TestEnv.Init();
        var dir = TestEnv.NewDir("ai-no-drain");
        long free = 30_000;
        var log = new List<string>();
        var host = new AiHost(AnsweringEngine(dir, "Thread.Sleep(-1);"), l => { lock (log) log.Add(l); }) // on a graphics card, never ready
        {
            OnDemand = true, SpareFor = TimeSpan.Zero, Gate = new VramGate(_ => Task.FromResult<long?>(Interlocked.Read(ref free))), WakePoll = TimeSpan.FromMilliseconds(20),
            StartLimit = TimeSpan.FromSeconds(1), RetryAfter = TimeSpan.FromSeconds(1), ForceAfter = TimeSpan.FromMilliseconds(300),
        };
        try
        {
            await host.StartAsync(testModel: (LibraryTests.Touch(dir, "m.gguf"), LibraryTests.Touch(dir, "mm.gguf")));
            for (int i = 0; i < 2; i++)
            {
                await Until(() => host.CanWake, "its next try");
                Assert.Null(await host.LeaseAsync(true, default).WaitAsync(TimeSpan.FromSeconds(30))); // fails to load
            }
            Interlocked.Exchange(ref free, 1_000); // the files' tools fill the card
            await Until(() => host.CanWake, "its third try");
            // A new file's question (the sweep's takes only spare room, and never keeps any): gives up for now.
            Assert.Null(await NewFiles(() => host.LeaseAsync(true, default)).WaitAsync(TimeSpan.FromSeconds(10)));
            lock (log) Assert.DoesNotContain(log, l => l.Contains("leave it room"));
            // No room isn't a failure of its own: its next try waits as long as before (it doubled toward 80 min each time).
            Assert.Equal(2, typeof(AiHost).GetField("_failedWakes", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(host));
            // Meanwhile the chat may try at once (its button was greyed until the next try).
            Assert.Equal(AiState.Failed, host.State);
            Assert.False(host.CanWake);
            Assert.True(host.CanChat);
            Interlocked.Exchange(ref free, 30_000);
            int failures;
            lock (log) failures = log.Count(l => l.Contains("couldn't wake"));
            Assert.Null(await host.UseAsync(true, default, chat: true).WaitAsync(TimeSpan.FromSeconds(30))); // this engine never gets ready
            lock (log) Assert.Equal(failures + 1, log.Count(l => l.Contains("couldn't wake")));
        }
        finally { await host.StopAsync(); Interlocked.Exchange(ref Tools.ReservedVramMib, 0); }
    }

    [AiServerFixTests.WindowsFact]
    public async Task TheChatsWake_EndsWithTheChat_TheFilesThatJoinedItDontHoldTheCard()
    {
        // After two failed wakes he asked the chat, then closed it: its hurry stayed with the files' questions that had
        // joined its wake, so the card took no new tool until it had the AI's whole room, for a model that fails in seconds.
        TestEnv.Init();
        var dir = TestEnv.NewDir("ai-chat-gone");
        long free = 30_000;
        var ai = AnsweringEngine(dir, "Thread.Sleep(-1);"); // on a graphics card, never ready
        var host = new AiHost(ai, _ => { })
        {
            OnDemand = true, SpareFor = TimeSpan.Zero, Gate = new VramGate(_ => Task.FromResult<long?>(Interlocked.Read(ref free))), WakePoll = TimeSpan.FromMilliseconds(20),
            StartLimit = TimeSpan.FromSeconds(1), RetryAfter = TimeSpan.FromSeconds(1), ForceAfter = TimeSpan.FromSeconds(8),
        };
        try
        {
            await host.StartAsync(testModel: (LibraryTests.Touch(dir, "m.gguf"), LibraryTests.Touch(dir, "mm.gguf")));
            for (int i = 0; i < 2; i++)
            {
                await Until(() => host.CanWake, "its next try");
                Assert.Null(await host.LeaseAsync(true, default).WaitAsync(TimeSpan.FromSeconds(30))); // fails to load
            }
            int starts = Starts(ai).Count;
            Interlocked.Exchange(ref free, 1_000); // the files' tools fill the card
            using var chat = new CancellationTokenSource();
            var asked = host.UseAsync(true, chat.Token, chat: true); // he asks the chat
            await Until(() => Interlocked.Read(ref Tools.ReservedVramMib) > 0, "the chat's room kept");
            var file = NewFiles(() => host.LeaseAsync(true, default)); // a new file's question joins its wake
            await Task.Delay(200);
            chat.Cancel(); // he closes the chat
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => asked);
            await Until(() => Interlocked.Read(ref Tools.ReservedVramMib) == 0, "the room given back", 3);
            Assert.Null(await file.WaitAsync(TimeSpan.FromSeconds(30))); // only room that comes by itself, as after two failures
            Assert.Equal(starts, Starts(ai).Count); // never loaded beside the full card
            Assert.Equal(2, typeof(AiHost).GetField("_failedWakes", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(host));
        }
        finally { await host.StopAsync(); Interlocked.Exchange(ref Tools.ReservedVramMib, 0); }
    }

    sealed class UnsureAdvisor : IAdvisor
    {
        public bool Ready => true;
        public Task<ContentTune?> TuneAsync(IReadOnlyList<byte[]> frames, MediaInfo m, CancellationToken ct) => Task.FromResult<ContentTune?>(null);
        public Task<VisualVerdict?> VisualCheckAsync(IReadOnlyList<byte[]> pairs, CancellationToken ct) => Task.FromResult<VisualVerdict?>(null);
        public Task<FailureFix?> AdviseAsync(string error, MediaInfo m, string file, string logTail, CancellationToken ct) => Task.FromResult<FailureFix?>(null);
        public Task<(string Language, double Confidence)?> GuessOriginalLanguageAsync(string file, IEnumerable<string> audioTracks, CancellationToken ct) =>
            Task.FromResult<(string, double)?>(("jpn", 0.5));
    }

    [Fact]
    public async Task ADubsOnlyJob_WhoseLanguageStaysUnknown_CopiesNothing()
    {
        // Its language still unknown after the AI's guess (unsure), every language stays: it still copied its film from the
        // NAS, for no change, at each of its three tries.
        TestEnv.Init();
        var dir = TestEnv.NewDir("ai-dubs-unsure");
        var lib = Path.Combine(dir, "lib");
        var file = new MediaBuilder(dir).Seconds(61).SmallVideo().Audio("aac", 2, "eng").Audio("aac", 2, "jpn").Build("lib/Movie/Movie.mkv");
        var s = TestEnv.FastSettings(lib);
        s.SubtitleLanguages = new();
        var history = History.Load(Path.Combine(dir, "h.json"));
        using (var first = new Engine(s, history) { LogPath = Path.Combine(dir, "log1.txt") })
        {
            await first.ScanAsync();
            history.Peek(file)!.New = true; // a new file, converted while its AI couldn't answer
            await first.RunAsync().WaitAsync(TimeSpan.FromMinutes(3));
        }
        var log = new List<string>();
        using var engine = new Engine(s, history) { LogPath = Path.Combine(dir, "log2.txt"), Advisor = new UnsureAdvisor() };
        engine.Logged += l => { lock (log) log.Add(l); };
        await engine.ScanAsync(); // queued: several audio languages left, owed to it
        Assert.Equal(JobState.Pending, engine.Jobs.Single().State);
        await engine.RunAsync().WaitAsync(TimeSpan.FromMinutes(3));
        lock (log) Assert.DoesNotContain(log, l => l.Contains("completing subtitles"));
        Assert.Equal(1, history.Peek(file)!.SubtitleAttempts); // a try: after three it isn't queued again
        Assert.Equal(2, (await MediaInfo.ProbeAsync(file, default)).Audio.Count);
    }

    [AiServerFixTests.WindowsFact]
    public async Task AFileConvertedWhileAWakeFailed_GetsItsSubtitlesOnceTheAiCanWakeAgain()
    {
        // Its translation got no answer (the wake failed), and it was still converting when the app queued the files that
        // went without the AI (only finished ones): nothing queued it again until the next start.
        TestEnv.Init();
        var dir = TestEnv.NewDir("ai-missed");
        var lib = Path.Combine(dir, "lib");
        new MediaBuilder(dir).Seconds(61).SmallVideo().Audio("aac", 2, "eng").Srt("eng", events: 6).Build("lib/Movie/Movie.mkv");
        var ai = AiServerFixTests.NeverReadyEngine(dir, "System.IO.File.AppendAllText(\"starts.txt\", System.Diagnostics.Process.GetCurrentProcess().Id + \"\\n\");");
        var host = new AiHost(ai, _ => { })
        {
            OnDemand = true, Gate = new VramGate(_ => Task.FromResult<long?>(30_000)), WakePoll = TimeSpan.FromMilliseconds(50),
            StartLimit = TimeSpan.FromSeconds(1), RetryAfter = TimeSpan.FromMinutes(10), // can't wake again during the test
        };
        try
        {
            await host.StartAsync(testModel: (LibraryTests.Touch(dir, "m.gguf"), LibraryTests.Touch(dir, "mm.gguf")));
            var history = History.Load(Path.Combine(dir, "h.json"));
            using var engine = new Engine(TestEnv.FastSettings(lib), history)
            {
                LogPath = Path.Combine(dir, "log.txt"), Advisor = new Advisor(host, _ => { }),
                SubtitleTools = () => new SubtitleTools { Ai = host.Client, Glossaries = new Glossaries(Path.Combine(dir, "g")) },
            };
            var log = new List<string>();
            engine.Logged += l => { lock (log) log.Add(l); };
            await engine.ScanAsync();
            var file = Path.Combine(lib, "Movie", "Movie.mkv");
            history.Peek(file)!.New = true; // a new file: its conversion uses the AI
            await engine.RunAsync().WaitAsync(TimeSpan.FromMinutes(3));
            Assert.Equal(0, history.Peek(file)!.SubtitleAttempts); // the AI was away: no try used (after three, never again)
            Assert.Equal(new[] { "ara" }, history.Peek(file)!.MissingSubs);
            Assert.False(host.CanWake);
            int starts = Starts(ai).Count;
            Assert.True(starts > 0); // its translation tried to wake it

            // The app queues it again the moment the AI may wake again; if its turn comes while it still can't, it waits for
            // it: no copy made, no wake tried, no try used.
            Assert.True(history.Peek(file)!.New); // still owed its subtitles
            Assert.Equal(1, engine.QueueOwed());
            await engine.RunAsync().WaitAsync(TimeSpan.FromMinutes(3));
            lock (log) Assert.Contains(log, l => l.Contains("its subtitles wait for the AI"));
            lock (log) Assert.DoesNotContain(log, l => l.Contains("completing subtitles"));
            Assert.Equal(starts, Starts(ai).Count);
            Assert.Equal(0, history.Peek(file)!.SubtitleAttempts);
            Assert.Equal(1, engine.QueueOwed()); // queued again when it can wake
        }
        finally { await host.StopAsync(); }
    }

    [AiServerFixTests.WindowsFact]
    public async Task AWakeThatFailsAgainAtEachTry_CopiesNoConvertedFile()
    {
        // Each time a failed wake's wait ended, every worker took a converted file for its subtitles and copied it from the
        // NAS (twelve films) before the first question found the wake failing again: no try used, so again at the next.
        TestEnv.Init();
        var dir = TestEnv.NewDir("ai-fails-again");
        var lib = Path.Combine(dir, "lib");
        new MediaBuilder(dir).Seconds(61).SmallVideo().Audio("aac", 2, "eng").Srt("eng", events: 6).Build("lib/Movie/Movie.mkv");
        var ai = AiServerFixTests.NeverReadyEngine(dir, "");
        var host = new AiHost(ai, _ => { })
        {
            OnDemand = true, Gate = new VramGate(_ => Task.FromResult<long?>(30_000)), WakePoll = TimeSpan.FromMilliseconds(50),
            StartLimit = TimeSpan.FromSeconds(1), RetryAfter = TimeSpan.FromSeconds(1),
        };
        try
        {
            await host.StartAsync(testModel: (LibraryTests.Touch(dir, "m.gguf"), LibraryTests.Touch(dir, "mm.gguf")));
            var history = History.Load(Path.Combine(dir, "h.json"));
            using var engine = new Engine(TestEnv.FastSettings(lib), history)
            {
                LogPath = Path.Combine(dir, "log.txt"), SweepRoom = () => true, // no advisor: only the sweep below queues it again
                SubtitleTools = () => new SubtitleTools { Ai = host.Client, Glossaries = new Glossaries(Path.Combine(dir, "g")) },
            };
            var log = new List<string>();
            engine.Logged += l => { lock (log) log.Add(l); };
            await engine.ScanAsync();
            await engine.RunAsync().WaitAsync(TimeSpan.FromMinutes(3));
            var file = Path.Combine(lib, "Movie", "Movie.mkv");
            Assert.Equal(new[] { "ara" }, history.Peek(file)!.MissingSubs);

            // The wait's end: the sweep queues it, and the AI is woken (and fails) before any copy.
            await Until(() => host.CanWake, "the wait's end");
            Assert.Equal(1, engine.QueueSweep());
            await engine.RunAsync().WaitAsync(TimeSpan.FromMinutes(3));
            lock (log) Assert.Contains(log, l => l.Contains("its subtitles wait for the AI"));
            lock (log) Assert.DoesNotContain(log, l => l.Contains("completing subtitles"));
            Assert.Equal(0, history.Peek(file)!.SubtitleAttempts);
            Assert.Equal(new[] { "ara" }, history.Peek(file)!.MissingSubs);
        }
        finally { await host.StopAsync(); }
    }

    [AiServerFixTests.WindowsFact]
    public async Task ADubsOnlyJob_ThatSonarrOrRadarrSettles_DoesNotWakeTheAi()
    {
        // Converted while its original language wasn't known, it kept a dub. Sonarr/Radarr answer now and no subtitle is
        // missing: the AI has nothing to do. Woken before the job, it loaded onto the card for nothing.
        TestEnv.Init();
        var dir = TestEnv.NewDir("ai-dubs");
        var lib = Path.Combine(dir, "lib");
        var file = new MediaBuilder(dir).Seconds(61).SmallVideo().Audio("aac", 2, "eng").Audio("aac", 2, "jpn").Build("lib/Movie/Movie.mkv");
        var s = TestEnv.FastSettings(lib);
        s.SubtitleLanguages = new();
        var history = History.Load(Path.Combine(dir, "h.json"));
        using (var first = new Engine(s, history) { LogPath = Path.Combine(dir, "log1.txt") })
        {
            await first.ScanAsync();
            history.Peek(file)!.New = true; // a new file, converted while its AI couldn't answer
            await first.RunAsync().WaitAsync(TimeSpan.FromMinutes(3));
        }
        Assert.Equal(2, (await MediaInfo.ProbeAsync(file, default)).Audio.Count); // nothing told which one was the original

        var ai = AnsweringEngine(dir);
        var host = new AiHost(ai, _ => { }) { OnDemand = true, Gate = new VramGate(_ => Task.FromResult<long?>(30_000)), WakePoll = TimeSpan.FromMilliseconds(50) };
        try
        {
            await host.StartAsync(testModel: (LibraryTests.Touch(dir, "m.gguf"), LibraryTests.Touch(dir, "mm.gguf")));
            using var engine = new Engine(s, history)
            {
                LogPath = Path.Combine(dir, "log.txt"), Advisor = new Advisor(host, _ => { }), Metadata = new EngineTests.FakeMetadata(),
                SubtitleTools = () => new SubtitleTools { Ai = host.Client, Glossaries = new Glossaries(Path.Combine(dir, "g")) },
            };
            await engine.ScanAsync(); // queued: several audio languages left
            Assert.Contains(engine.Jobs, j => j.SubtitlesOnly && j.State == JobState.Pending);
            await engine.RunAsync().WaitAsync(TimeSpan.FromMinutes(3));
            Assert.Equal("eng", Assert.Single((await MediaInfo.ProbeAsync(file, default)).Audio).Lang);
            Assert.Empty(Starts(ai));
        }
        finally { await host.StopAsync(); }
    }

    [AiServerFixTests.WindowsFact]
    public async Task ADubsOnlyJob_WaitsForTheAiOnlyForItsLanguage()
    {
        // Its language unknown, the guess's wake failed and it still copied its film from the NAS, for nothing (no dub can
        // go without the language), at every try of the wake. Known from Sonarr or Radarr, it waited for an AI it didn't
        // need while a failed wake's wait ran (up to 80 min).
        TestEnv.Init();
        var dir = TestEnv.NewDir("ai-dubs-wait");
        var lib = Path.Combine(dir, "lib");
        var file = new MediaBuilder(dir).Seconds(61).SmallVideo().Audio("aac", 2, "eng").Audio("aac", 2, "jpn").Build("lib/Movie/Movie.mkv");
        var s = TestEnv.FastSettings(lib);
        s.SubtitleLanguages = new();
        var history = History.Load(Path.Combine(dir, "h.json"));
        using (var first = new Engine(s, history) { LogPath = Path.Combine(dir, "log1.txt") })
        {
            await first.ScanAsync();
            history.Peek(file)!.New = true; // a new file, converted while its AI couldn't answer
            await first.RunAsync().WaitAsync(TimeSpan.FromMinutes(3));
        }
        var ai = AiServerFixTests.NeverReadyEngine(dir, "");
        var host = new AiHost(ai, _ => { })
        {
            OnDemand = true, Gate = new VramGate(_ => Task.FromResult<long?>(30_000)), WakePoll = TimeSpan.FromMilliseconds(50),
            StartLimit = TimeSpan.FromSeconds(1), RetryAfter = TimeSpan.FromMinutes(10), // can't wake again during the test
        };
        Engine With(IMetadataProvider? metadata, string name) => new(s, history)
        {
            LogPath = Path.Combine(dir, name), Advisor = new Advisor(host, _ => { }), Metadata = metadata,
            SubtitleTools = () => new SubtitleTools { Ai = host.Client, Glossaries = new Glossaries(Path.Combine(dir, "g")) },
        };
        try
        {
            await host.StartAsync(testModel: (LibraryTests.Touch(dir, "m.gguf"), LibraryTests.Touch(dir, "mm.gguf")));
            var log = new List<string>();
            using (var engine = With(null, "log2.txt"))
            {
                engine.Logged += l => { lock (log) log.Add(l); };
                await engine.ScanAsync(); // queued: several audio languages left
                await engine.RunAsync().WaitAsync(TimeSpan.FromMinutes(3));
            }
            lock (log) Assert.Contains(log, l => l.Contains("its subtitles wait for the AI"));
            lock (log) Assert.DoesNotContain(log, l => l.Contains("completing subtitles"));
            Assert.False(host.CanWake);

            using (var engine = With(new EngineTests.FakeMetadata(), "log3.txt"))
            {
                await engine.ScanAsync();
                Assert.Equal(1, engine.QueueOwed());
                await engine.RunAsync().WaitAsync(TimeSpan.FromMinutes(3));
            }
            Assert.Equal("eng", Assert.Single((await MediaInfo.ProbeAsync(file, default)).Audio).Lang); // without the AI
        }
        finally { await host.StopAsync(); }
    }

    [Fact]
    public async Task TheAiKeepsItsRoom_OnACardThatCantShowItsNeedAndTheHeadroom_NotOnAFailedReading()
    {
        try
        {
            // A 24 GB card with the 27B: never its need plus the headroom, so it waited 10 or 30 minutes for every wake.
            // With nothing of ours on the card, its need alone.
            const long need = 23_200;
            var small = new VramGate(_ => Task.FromResult<long?>(24_000));
            Assert.True(await small.ReserveAsync(need, default));
            Interlocked.Exchange(ref Tools.ReservedVramMib, 0);
            using (await small.AdmitAsync(500, wait: true, default)) // beside our tools, the headroom too
                Assert.False(await small.ReserveAsync(need, default));

            // nvidia-smi answered before: one reading it can't give isn't room (the 27B would load into a full card).
            long? reading = 30_000;
            var gate = new VramGate(_ => Task.FromResult(reading));
            Assert.True(await gate.ReserveAsync(4096, default));
            Interlocked.Exchange(ref Tools.ReservedVramMib, 0);
            reading = null;
            Assert.False(await gate.ReserveAsync(4096, default));
            Assert.Null(await gate.AdmitAsync(500, wait: false, default)); // a check reads on the CPU this time

            // A card nvidia-smi never reads (other makers): no figure is room, as before.
            var other = new VramGate(_ => Task.FromResult<long?>(null));
            Assert.True(await other.ReserveAsync(4096, default));
            Interlocked.Exchange(ref Tools.ReservedVramMib, 0);
            Assert.NotNull(await other.AdmitAsync(500, wait: false, default));
        }
        finally { Interlocked.Exchange(ref Tools.ReservedVramMib, 0); }
    }
}
