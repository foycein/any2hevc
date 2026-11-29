using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using Any2Hevc.Ai;
using Any2Hevc.Subs;
using Xunit;
using static Any2Hevc.Tests.AiOnDemandTests;

namespace Any2Hevc.Tests;

/// <summary>
/// The review's AI fixes: a set-up that failed is tried again by itself, or at once by the chat; the sweep copies no film while
/// its AI is awake only for someone else; a sweep's wake still loading gives way to a file's tool; the sweep's end leaves a chat
/// its idle time. And their skeptics': a download that goes silent or isn't the tested file, the space note after OK.
/// </summary>
[Collection("ffmpeg")] // the room kept for the AI (Tools.ReservedVramMib) and the settings file are the whole process's
public class AiFixTests
{
    public AiFixTests() => TestEnv.Init();

    const long Need = 4096; // the test model's footprint on the stand-in card

    /// <summary>
    /// As <see cref="AiOnDemandTests.AnsweringEngine"/>, but each start loads its model for 5 s first: it listens at once and
    /// answers /health 503 meanwhile, as llama-server does (one that didn't listen yet took 2 s a look on Windows).
    /// </summary>
    static string LoadingEngine(string dir)
    {
        var engine = AiServerFixTests.StandIn(dir, "llama-server", """
            using System; using System.IO; using System.Net; using System.Net.Sockets; using System.Text; using System.Threading;
            class P {
              static DateTime loaded;
              static void Main(string[] a) {
                if (Array.IndexOf(a, "--list-devices") >= 0) { Console.WriteLine("  CUDA0: NVIDIA Stand-in (32606 MiB, 30000 MiB free)"); return; }
                int port = int.Parse(a[Array.IndexOf(a, "--port") + 1]);
                File.AppendAllText("starts.txt", System.Diagnostics.Process.GetCurrentProcess().Id + "\n");
                loaded = DateTime.UtcNow.AddSeconds(5);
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
                    bool loading = DateTime.UtcNow < loaded;
                    string reply = loading ? "{\"error\":\"Loading model\"}" : head.ToString().StartsWith("GET") ? "{\"status\":\"ok\"}"
                      : "{\"choices\":[{\"message\":{\"role\":\"assistant\",\"content\":\"{\\\"text\\\":\\\"ok\\\"}\"}}]}";
                    var r = Encoding.UTF8.GetBytes("HTTP/1.1 " + (loading ? "503 Service Unavailable" : "200 OK") +
                      "\r\nContent-Type: application/json\r\nConnection: close\r\nContent-Length: " + Encoding.UTF8.GetByteCount(reply) + "\r\n\r\n" + reply);
                    s.Write(r, 0, r.Length);
                  }
                } catch { }
              }
            }
            """);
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

    static Task Started(AiHost host, string dir) => host.StartAsync(testModel: (LibraryTests.Touch(dir, "m.gguf"), LibraryTests.Touch(dir, "mm.gguf")));

    static int FailedWakes(AiHost host) => (int)typeof(AiHost).GetField("_failedWakes", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(host)!;
    static DateTime LastAside(AiHost host) => (DateTime)typeof(AiHost).GetField("_lastAside", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(host)!;

    /// <summary>A card whose free memory drops by the AI's while its engine runs, as nvidia-smi's figure does.</summary>
    sealed class Card
    {
        public AiHost? Ai;
        public readonly VramGate Gate;
        public Card(long free) => Gate = new VramGate(_ => Task.FromResult<long?>(free - (Ai?.Engine is null ? 0 : Need)))
        {
            Settle = TimeSpan.FromMilliseconds(100), Poll = TimeSpan.FromMilliseconds(50),
        };
    }

    static AiHost Host(string ai, VramGate gate, TimeSpan asideHold, Action<string>? log = null) => new(ai, log ?? (_ => { }))
    {
        OnDemand = true, Gate = gate, WakePoll = TimeSpan.FromMilliseconds(50), SpareFor = TimeSpan.Zero, AsideHold = asideHold,
        IdleLimit = TimeSpan.FromHours(1),
    };

    /// <summary>Its wake's engine started and still loading; its process id.</summary>
    static async Task<int> Loading(AiHost host, string ai)
    {
        var starts = new List<int>();
        await Until(() =>
        {
            try { starts = Starts(ai); } catch (IOException) { return false; } // the stand-in still writing its start
            return host.Engine is not null && host.State == AiState.Starting && starts.Count == 1;
        }, "the load");
        return starts[0];
    }

    /// <summary>Every backend's engine made unrunnable (a download cut off, a broken driver); the call puts them back.</summary>
    static Action Broken(string ai)
    {
        var engines = Directory.GetFiles(Path.Combine(ai, "runtime"), "llama-server.exe", SearchOption.AllDirectories);
        var bytes = File.ReadAllBytes(engines[0]); // the same stand-in for every backend
        foreach (var e in engines) File.WriteAllText(e, "not a program");
        return () => { foreach (var e in engines) File.WriteAllBytes(e, bytes); };
    }

    // ---------- a set-up that failed (#8) ----------

    [AiServerFixTests.WindowsFact]
    public async Task ASetUpThatFailed_IsTriedAgainByItself_TheAppHearsItCanWake()
    {
        // His launch's set-up failed once (a download cut off, no runtime starting): the sweep waited for the AI and the chat
        // stayed greyed until the app's next start.
        var dir = TestEnv.NewDir("ai-setup-again");
        var ai = AnsweringEngine(dir);
        var mend = Broken(ai);
        var heard = new List<AiState>();
        var host = new AiHost(ai, _ => { })
        {
            OnDemand = true, Gate = new VramGate(_ => Task.FromResult<long?>(30_000)), WakePoll = TimeSpan.FromMilliseconds(50),
            SpareFor = TimeSpan.Zero, RetryAfter = TimeSpan.FromSeconds(1),
        };
        host.Changed += () => { lock (heard) heard.Add(host.State); };
        try
        {
            await Started(host, dir);
            Assert.Equal(AiState.Failed, host.State);
            Assert.False(host.CanWake);
            Assert.True(host.CanChat); // a chat question tries it at once (ASetUpThatFailed_TheChatTriesItAgainAtOnce)
            Assert.Contains("trying again at", host.Status);

            mend(); // the runtime starts now
            await Until(() => host.CanWake, "the set-up tried again", 15);
            Assert.Equal(AiState.Asleep, host.State);
            // The app hears it: its window then queues the files that waited for the AI, and the chat button comes back.
            await Until(() => { lock (heard) return heard.LastOrDefault() == AiState.Asleep; }, "the change heard", 5);
            Assert.True(host.CanChat);
            Assert.Equal("ok", (await Question(host, default).WaitAsync(TimeSpan.FromSeconds(30)))["text"]!.GetValue<string>());
        }
        finally { await host.StopAsync(); }
    }

    [AiServerFixTests.WindowsFact]
    public async Task ASetUpThatFailed_StoppedBeforeItsNextTry_IsNotTriedAgain()
    {
        // The app closing, or Settings choosing another model (a stop, then its own start): the old set-up isn't tried after it.
        var dir = TestEnv.NewDir("ai-setup-stopped");
        var ai = AnsweringEngine(dir);
        var mend = Broken(ai);
        var host = new AiHost(ai, _ => { })
        {
            OnDemand = true, Gate = new VramGate(_ => Task.FromResult<long?>(30_000)), WakePoll = TimeSpan.FromMilliseconds(50),
            RetryAfter = TimeSpan.FromMilliseconds(500),
        };
        try
        {
            await Started(host, dir);
            Assert.Equal(AiState.Failed, host.State);
            await host.StopAsync();
            mend();
            await Task.Delay(1500); // past its next try
            Assert.Equal(AiState.Off, host.State);
            Assert.False(host.CanWake);
        }
        finally { await host.StopAsync(); }
    }

    // ---------- the sweep takes no film the AI won't answer (#12) ----------

    /// <summary>A file of ours converted before, its subtitles not checked yet; its bytes don't matter (its work is faked).</summary>
    static string Converted(History h, string lib, string name)
    {
        var path = Path.Combine(lib, name, name + ".mkv");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, Enumerable.Repeat((byte)7, 100 << 10).ToArray()); // not all zero: that reads as "download it again"
        long size = new FileInfo(path).Length;
        h.Put(path, new FileRecord
        {
            Media = new MediaInfo
            {
                ProbeVersion = MediaInfo.CurrentProbeVersion, Size = size, Duration = 3600, VideoDuration = 3600, VideoCodec = "hevc",
                Width = 1920, Height = 1080, EncodedByUs = true, RulesVersion = Transcoder.RulesVersion,
            },
            Outcome = Outcome.Done, Note = "Converted", OriginalSize = 2 * size, NewSize = size, FinishedUtc = DateTime.UtcNow, Seconds = 100,
            SubtitlesInPlace = true,
        });
        return path;
    }

    [AiServerFixTests.WindowsFact]
    public async Task TheSweepTakesNoFilm_WhileItsAiIsAwakeOnlyForANewFile_AndAFilesToolWaitsForItsRoom()
    {
        // Awake for a new file, with a conversion's tool waiting for the card's room, the AI answers no sweep question (it's
        // about to step aside): a film taken now would sit copied from the NAS on a local disk, waiting.
        var dir = TestEnv.NewDir("sweep-ai-not-its");
        var lib = Path.Combine(dir, "lib");
        Directory.CreateDirectory(lib);
        var h = History.Load(Path.Combine(dir, "h.json"));
        var film = Converted(h, lib, "Film");
        var ai = AnsweringEngine(dir);
        var gate = new VramGate(_ => Task.FromResult<long?>(5_000)) { Settle = TimeSpan.FromMilliseconds(100), Poll = TimeSpan.FromMilliseconds(50) };
        var host = Host(ai, gate, TimeSpan.Zero);
        int taken = 0;
        using var engine = new Engine(TestEnv.FastSettings(lib), h)
        {
            LogPath = Path.Combine(dir, "log.txt"),
            ResolveEncoder = _ => Task.FromResult<EncoderKind?>(EncoderKind.X265),
            JobWork = (_, job, _) =>
            {
                Interlocked.Increment(ref taken);
                (job.OsHash, job.SubtitlesComplete) = (null, true);
                (job.NewPath, job.State, job.Outcome, job.Status) = (job.Path, JobState.Done, Outcome.Done, "Done");
                return Task.CompletedTask;
            },
            SweepWait = TimeSpan.FromMilliseconds(50),
            FindSidecars = _ => Array.Empty<Sidecar>(),
            Advisor = new Advisor(host, _ => { }),
            SubtitleTools = () => new SubtitleTools { Ai = host.Client },
        };
        IDisposable? newFile = null;
        using var cts = new CancellationTokenSource();
        try
        {
            await Started(host, dir);
            newFile = await NewFiles(() => host.LeaseAsync(true, default)).WaitAsync(TimeSpan.FromSeconds(30));
            Assert.Equal(AiState.Ready, host.State);
            using var encode = await gate.AdmitAsync(1000, wait: true, default); // ours on the card: a tool that doesn't fit waits
            var tool = gate.AdmitAsync(40_000, wait: true, cts.Token);
            await Until(() => gate.Starved, "the tool waiting");

            await engine.ScanAsync();
            var run = engine.StartSubtitleSweepAsync();
            await Until(() => engine.SweepProgress.Waiting is not null || Volatile.Read(ref taken) > 0, "the lane's first look");
            await Task.Delay(300); // several of its looks
            Assert.Equal(0, Volatile.Read(ref taken));
            Assert.Equal(JobState.Pending, engine.Jobs.Single().State);
            Assert.Equal("waiting for spare room on the card", engine.SweepProgress.Waiting);

            cts.Cancel(); // the tool stops waiting: the AI can answer the sweep again
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => tool);
            await run.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(1, taken);
            Assert.Equal(FileRecord.CheckVersion, h.Peek(film)!.SubtitlesChecked);
        }
        finally
        {
            newFile?.Dispose();
            await host.StopAsync();
        }
    }

    // ---------- a sweep's wake still loading (#14) ----------

    [AiServerFixTests.WindowsFact]
    public async Task ASweepsWakeStillLoading_GivesWayToAFilesToolThatNeedsItsRoom_NotAFailedWake()
    {
        // Conversions never wait for it: the 27B loads for ~10 s (minutes on a first start), and an encode that came
        // meanwhile waited for all of it and then for the step-aside, the AI killed unused.
        var dir = TestEnv.NewDir("ai-load-aside");
        var ai = LoadingEngine(dir);
        var card = new Card(12_000);
        var log = new List<string>();
        // A hold after the step-aside: this card's figure doesn't show our tools, so it would load again beside the encode.
        var host = card.Ai = Host(ai, card.Gate, TimeSpan.FromSeconds(2), l => { lock (log) log.Add(l); });
        try
        {
            await Started(host, dir);
            using var encode = await card.Gate.AdmitAsync(1000, wait: true, default); // ours on the card
            var q = Question(host, default); // the sweep's
            int pid = await Loading(host, ai);
            int missed = host.Missed;

            // An encode that doesn't fit beside the loaded AI (7,904 MiB free, 6,500 + the headroom needed).
            var t = Stopwatch.StartNew();
            using (await card.Gate.AdmitAsync(6500, wait: true, default).WaitAsync(TimeSpan.FromSeconds(30)))
            {
                Assert.True(t.Elapsed < TimeSpan.FromSeconds(3), $"the encode waited {t.Elapsed.TotalSeconds:0.0} s for the AI's load");
                Assert.True(AiServerFixTests.Gone(pid), "the load that gave way still holds its memory");
                // A step-aside, not a failed wake: no file went without the AI, no wait before the next, no sweep wake meanwhile.
                Assert.Equal(missed, host.Missed);
                Assert.Equal(0, FailedWakes(host));
                Assert.True(host.CanWake);
                Assert.NotEqual(default, LastAside(host));
                Assert.False(q.IsCompleted);
            }
            // Its question is asked again after the next wake.
            Assert.Equal("ok", (await q.WaitAsync(TimeSpan.FromSeconds(30)))["text"]!.GetValue<string>());
            Assert.Equal(2, Starts(ai).Count);
            lock (log) Assert.Contains(log, l => l.Contains("its wake gave way"));
        }
        finally { await host.StopAsync(); }
    }

    [AiServerFixTests.WindowsFact]
    public async Task AToolThatFitsBesideASweepsLoad_GoesAtOnce_TheLoadGoesOn()
    {
        // While it loaded, the room kept for it and its memory already in nvidia-smi's figure were both counted.
        var dir = TestEnv.NewDir("ai-load-beside");
        var ai = LoadingEngine(dir);
        var card = new Card(12_000);
        var host = card.Ai = Host(ai, card.Gate, TimeSpan.Zero);
        try
        {
            await Started(host, dir);
            using var encode = await card.Gate.AdmitAsync(1000, wait: true, default);
            var q = Question(host, default); // the sweep's
            await Loading(host, ai);

            // 7,904 MiB free with its memory showing: room for 4,500 and the headroom beside the loaded AI.
            var t = Stopwatch.StartNew();
            using (await card.Gate.AdmitAsync(4500, wait: true, default).WaitAsync(TimeSpan.FromSeconds(30)))
                Assert.True(t.Elapsed < TimeSpan.FromSeconds(3), $"the tool waited {t.Elapsed.TotalSeconds:0.0} s for the AI's load");
            Assert.Equal("ok", (await q.WaitAsync(TimeSpan.FromSeconds(30)))["text"]!.GetValue<string>());
            Assert.Single(Starts(ai)); // its load went on
        }
        finally { await host.StopAsync(); }
    }

    [AiServerFixTests.WindowsFact]
    public async Task ACheckDuringASweepsLoad_GetsTheCardOnceTheLoadGivesWay_NotTheCpu()
    {
        // A check reads on the CPU only while an urgent wake keeps its room (that wake doesn't give way). A sweep's does: the
        // check gets the card (a 4K decode on the CPU takes 42 ms of a core a frame, beside twelve encodes).
        var dir = TestEnv.NewDir("ai-load-check");
        var ai = LoadingEngine(dir);
        var card = new Card(Need + VramGate.HeadroomMib + 1000 + 500);
        var host = card.Ai = Host(ai, card.Gate, TimeSpan.FromHours(1));
        using var cts = new CancellationTokenSource();
        try
        {
            await Started(host, dir);
            using var encode = await card.Gate.AdmitAsync(1000, wait: true, default); // ours on the card
            var sweep = host.UseAsync(true, cts.Token); // the sweep's question
            await Loading(host, ai);
            using (var check = await card.Gate.AdmitAsync(2000, wait: true, default, ahead: true, cpu: true).WaitAsync(TimeSpan.FromSeconds(10)))
            {
                Assert.NotNull(check);
                Assert.Null(host.Engine); // there once the load gave way, not beside it
            }
            cts.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => sweep);
        }
        finally { await host.StopAsync(); }
    }

    [AiServerFixTests.WindowsFact]
    public async Task WithNothingOfOursOnTheCard_AToolThatDoesntFitBesideASweepsLoad_GoesOnlyOnceItGaveWay()
    {
        // A tool goes anyway with nothing of ours on the card, but not beside a load: the two wouldn't fit together.
        var dir = TestEnv.NewDir("ai-load-alone");
        var ai = LoadingEngine(dir);
        var card = new Card(12_000);
        var host = card.Ai = Host(ai, card.Gate, TimeSpan.FromHours(1));
        using var cts = new CancellationTokenSource();
        try
        {
            await Started(host, dir);
            var sweep = host.UseAsync(true, cts.Token);
            await Loading(host, ai);
            using (await card.Gate.AdmitAsync(10_000, wait: true, default).WaitAsync(TimeSpan.FromSeconds(10)))
                Assert.Null(host.Engine);
            cts.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => sweep);
        }
        finally { await host.StopAsync(); }
    }

    [AiServerFixTests.WindowsFact]
    public async Task AToolStartedDuringASweepsLoad_IsNotTakenForTheAisMemory()
    {
        // nvidia-smi's figure drops by our tools too: one that fit beside the load mustn't make the AI's room look taken.
        var dir = TestEnv.NewDir("ai-load-ours");
        var ai = LoadingEngine(dir);
        long ours = 0; // our tools' memory as the figure shows it (the loading AI's doesn't show yet)
        var gate = new VramGate(_ => Task.FromResult<long?>(13_000 - Interlocked.Read(ref ours)))
        {
            Settle = TimeSpan.FromMilliseconds(100), Poll = TimeSpan.FromMilliseconds(50),
        };
        var host = Host(ai, gate, TimeSpan.FromHours(1));
        using var cts = new CancellationTokenSource();
        try
        {
            await Started(host, dir);
            using var encode = await gate.AdmitAsync(1000, wait: true, default);
            Interlocked.Add(ref ours, 1000);
            var sweep = host.UseAsync(true, cts.Token);
            await Loading(host, ai);
            using var beside = await gate.AdmitAsync(4000, wait: true, default).WaitAsync(TimeSpan.FromSeconds(5)); // beside its room
            Interlocked.Add(ref ours, 4000);
            await Task.Delay(300); // in the figure now
            using (await gate.AdmitAsync(2000, wait: true, default).WaitAsync(TimeSpan.FromSeconds(10)))
                Assert.Null(host.Engine); // not in the room the AI still fills: once the load gave way
            cts.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => sweep);
        }
        finally { await host.StopAsync(); }
    }

    // ---------- the sweep's end and the chat (#21) ----------

    [AiServerFixTests.WindowsFact]
    public async Task TheSweepsEnd_LeavesAChatAnsweredJustBeforeItsIdleTime()
    {
        // His spec: asked in the chat, the AI unloads a few minutes after. The sweep ending a moment after an answer unloaded it
        // within a second, so his next question waited for a reload.
        var dir = TestEnv.NewDir("ai-sleep-chat");
        var ai = AnsweringEngine(dir);
        var host = new AiHost(ai, _ => { })
        {
            OnDemand = true, Gate = new VramGate(_ => Task.FromResult<long?>(30_000)), WakePoll = TimeSpan.FromMilliseconds(50),
            SpareFor = TimeSpan.Zero, IdleLimit = TimeSpan.FromSeconds(3),
        };
        try
        {
            await Started(host, dir);
            using (await host.UseAsync(true, default, chat: true).WaitAsync(TimeSpan.FromSeconds(30))) { } // his question answered
            host.SleepNow(); // the sweep's end
            await Task.Delay(1000);
            Assert.Equal(AiState.Ready, host.State); // his next question finds it awake
            await Until(() => host.State == AiState.Asleep, "asleep once its idle time has passed", 10);

            // Still answering him at the sweep's end: the same.
            using (await host.UseAsync(true, default, chat: true).WaitAsync(TimeSpan.FromSeconds(30))) host.SleepNow();
            await Task.Delay(1000);
            Assert.Equal(AiState.Ready, host.State);
            await Until(() => host.State == AiState.Asleep, "asleep once its idle time has passed", 10);
        }
        finally { await host.StopAsync(); }
    }

    // ---------- the skeptics' findings on those fixes ----------

    [AiServerFixTests.WindowsFact]
    public async Task AToolStartedJustBeforeASweepsReservation_IsNotTakenForTheAisMemory()
    {
        // A tool admitted a moment before the reservation: its memory, not in nvidia-smi's figure yet then, shows during the load.
        // Taken for the AI's, the gate counted room the loaded AI fills once the tool was past its settle time (the card over-full).
        var dir = TestEnv.NewDir("ai-load-before");
        var ai = LoadingEngine(dir); // 5 s
        long shown = 0; // our tools' memory as the figure shows it; the AI's shows once it's awake
        AiHost? h = null;
        var gate = new VramGate(_ => Task.FromResult<long?>(13_000 - Interlocked.Read(ref shown) - (h?.State == AiState.Ready ? Need : 0)))
        {
            Settle = TimeSpan.FromSeconds(2), Poll = TimeSpan.FromMilliseconds(50),
        };
        var host = h = Host(ai, gate, TimeSpan.FromHours(1));
        using var cts = new CancellationTokenSource();
        try
        {
            await Started(host, dir);
            var since = Stopwatch.StartNew();
            using var early = await gate.AdmitAsync(3000, wait: true, default); // started: its memory isn't in the figure yet
            var sweep = host.UseAsync(true, cts.Token); // the sweep's wake reserves now
            await Loading(host, ai);
            Interlocked.Add(ref shown, 3000); // its memory shows, while the AI loads
            while (since.Elapsed < TimeSpan.FromSeconds(2.3)) await Task.Delay(20); // past its settle time
            Assert.NotNull(host.Engine); // still loading
            // Once loaded, 13,000 - 3,000 - 4,096 = 5,904 left, under 4,000 + the headroom: it waits, and the load gives way.
            using (await gate.AdmitAsync(4000, wait: true, default).WaitAsync(TimeSpan.FromSeconds(15)))
                Assert.Null(host.Engine);
            cts.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => sweep);
        }
        finally { await host.StopAsync(); }
    }

    [AiServerFixTests.WindowsFact]
    public async Task ACheckDuringASweepsLoadTheChatJoined_ReadsOnTheCpu()
    {
        // Joined by the chat, the load no longer gives way: a check that can read on the CPU does, as beside any urgent wake's
        // room, instead of waiting for the load and his answers.
        var dir = TestEnv.NewDir("ai-load-chat-check");
        var ai = LoadingEngine(dir);
        var card = new Card(Need + VramGate.HeadroomMib + 1000 + 500);
        var host = card.Ai = Host(ai, card.Gate, TimeSpan.FromHours(1));
        using var cts = new CancellationTokenSource();
        Task<IDisposable?>? sweep = null, chat = null;
        try
        {
            await Started(host, dir);
            using var encode = await card.Gate.AdmitAsync(1000, wait: true, default); // ours on the card
            sweep = host.UseAsync(true, cts.Token);
            await Loading(host, ai);
            chat = host.UseAsync(true, cts.Token, chat: true); // he asks meanwhile: it joins the load
            Assert.Null(await card.Gate.AdmitAsync(2000, wait: true, cts.Token, ahead: true, cpu: true).WaitAsync(TimeSpan.FromSeconds(3)));
            Assert.NotNull(host.Engine); // the load goes on, for him
        }
        finally
        {
            cts.Cancel();
            foreach (var t in new[] { sweep, chat })
                try { if (t is not null) (await t)?.Dispose(); } catch (OperationCanceledException) { }
            await host.StopAsync();
        }
    }

    [AiServerFixTests.WindowsFact]
    public async Task ASetUpThatFailed_TheChatTriesItAgainAtOnce_AndSaysWhyWhenItCant()
    {
        // Between the set-up's tries (5 to 80 min apart) the chat button was greyed, and a question didn't try it.
        var dir = TestEnv.NewDir("ai-setup-chat");
        var ai = AnsweringEngine(dir);
        var mend = Broken(ai);
        var host = new AiHost(ai, _ => { })
        {
            OnDemand = true, Gate = new VramGate(_ => Task.FromResult<long?>(30_000)), WakePoll = TimeSpan.FromMilliseconds(50),
            SpareFor = TimeSpan.Zero, RetryAfter = TimeSpan.FromHours(1),
        };
        var lib = Path.Combine(dir, "lib");
        Directory.CreateDirectory(lib);
        using var engine = new Engine(TestEnv.FastSettings(lib), History.Load(Path.Combine(dir, "h.json")));
        var chat = new ChatSession(engine, () => host.Client);
        try
        {
            await Started(host, dir);
            Assert.Equal(AiState.Failed, host.State);
            Assert.True(host.CanChat);

            // Still failing: no answer, and he reads why (its next try is an hour away).
            var e = await Assert.ThrowsAsync<InvalidOperationException>(() => chat.SendAsync("hello", default).WaitAsync(TimeSpan.FromSeconds(30)));
            Assert.Contains("no AI runtime works", e.Message);
            Assert.Equal(AiState.Failed, host.State);

            mend(); // it would work now: his next question sets it up and wakes it
            using (var lease = await host.UseAsync(true, default, chat: true).WaitAsync(TimeSpan.FromSeconds(30)))
                Assert.NotNull(lease);
            Assert.True(host.CanWake);
        }
        finally { await host.StopAsync(); }
    }

    [Fact]
    public async Task ADownloadWhoseConnectionGoesSilent_IsDroppedAndResumed()
    {
        // A short internet outage or a router restarting leaves the connection silent, with no reset: the download (the AI's
        // set-up with it) waited for good.
        var data = new byte[1_000_000];
        new Random(3).NextBytes(data);
        var sha = Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var held = new List<TcpClient>();
        var asked = new List<long>(); // where each request started
        _ = Task.Run(async () =>
        {
            while (true)
            {
                TcpClient c;
                try { c = await listener.AcceptTcpClientAsync(); } catch { return; }
                lock (held) held.Add(c);
                _ = Task.Run(async () =>
                {
                    try
                    {
                        var s = c.GetStream();
                        var head = new StringBuilder();
                        var one = new byte[1];
                        while (!head.ToString().EndsWith("\r\n\r\n")) { if (await s.ReadAsync(one) <= 0) return; head.Append((char)one[0]); }
                        var range = System.Text.RegularExpressions.Regex.Match(head.ToString(), @"Range: bytes=(\d+)-", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                        long from = range.Success ? long.Parse(range.Groups[1].Value) : 0;
                        lock (asked) asked.Add(from);
                        await s.WriteAsync(Encoding.ASCII.GetBytes(from == 0 ? $"HTTP/1.1 200 OK\r\nContent-Length: {data.Length}\r\n\r\n"
                            : $"HTTP/1.1 206 Partial Content\r\nContent-Range: bytes {from}-{data.Length - 1}/{data.Length}\r\nContent-Length: {data.Length - from}\r\n\r\n"));
                        if (from == 0) { await s.WriteAsync(data.AsMemory(0, 10)); return; } // then silent, the connection left open
                        await s.WriteAsync(data.AsMemory((int)from));
                        c.Close();
                    }
                    catch { }
                });
            }
        });
        var dir = TestEnv.NewDir("dl-silent");
        var host = new AiHost(Path.Combine(dir, "ai"), _ => { }) { Stall = TimeSpan.FromSeconds(1) };
        var target = Path.Combine(dir, "model.gguf");
        try
        {
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            await host.FetchAsync($"http://127.0.0.1:{port}/model.gguf", target, data.Length, sha, default).WaitAsync(TimeSpan.FromSeconds(30));
            Assert.Equal(data, await File.ReadAllBytesAsync(target));
            lock (asked) Assert.Equal(new long[] { 0, 10 }, asked); // dropped, then resumed where it stopped
        }
        finally
        {
            listener.Stop();
            lock (held) foreach (var c in held) c.Dispose();
        }
    }

    [Fact]
    public async Task ADownloadThatIsntTheTestedFile_IsDownloadedOnceASession_NotAtEveryTry()
    {
        // Replaced where it's published (another checksum): each try of the AI's set-up, every 80 min at most for good,
        // downloaded the 19 GB model five times over.
        var data = new byte[3_000_000];
        new Random(5).NextBytes(data);
        using var server = new FakeRangeServer(data, () => false);
        var dir = TestEnv.NewDir("dl-not-tested");
        var host = new AiHost(dir, _ => { });
        var target = Path.Combine(dir, "model.gguf");
        var tested = new string('0', 64);
        for (int setUp = 0; setUp < 2; setUp++)
            await Assert.ThrowsAnyAsync<IOException>(() => host.FetchAsync(server.Url + "/model.gguf", target, data.Length, tested, default).WaitAsync(TimeSpan.FromSeconds(20)));
        lock (server.Ranges) Assert.Single(server.Ranges); // once, from the start
        Assert.False(File.Exists(target));
        Assert.False(File.Exists(target + ".part"));

        // A part kept from before (a power cut's) may be what's damaged: it's downloaded once more from the start.
        var other = Path.Combine(dir, "other.gguf");
        File.WriteAllBytes(other + ".part", new byte[data.Length]);
        await host.FetchAsync(server.Url + "/model.gguf", other, data.Length, Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant(), default)
            .WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Equal(data, await File.ReadAllBytesAsync(other));
    }

    [Fact]
    public async Task ADownloadOfAnotherSizeThanTheTestedFile_DownloadsNoneOfIt()
    {
        // Its size told before any of it comes: downloaded whole, it was found "incomplete" and downloaded again, five times a try.
        var data = new byte[3_000_000];
        new Random(6).NextBytes(data);
        using var server = new FakeRangeServer(data.Concat(new byte[1000]).ToArray(), () => false);
        var dir = TestEnv.NewDir("dl-other-size");
        var host = new AiHost(dir, _ => { });
        var target = Path.Combine(dir, "model.gguf");
        var e = await Assert.ThrowsAnyAsync<IOException>(() =>
            host.FetchAsync(server.Url + "/model.gguf", target, data.Length, Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant(), default)
                .WaitAsync(TimeSpan.FromSeconds(20)));
        Assert.Contains("isn't the tested one", e.Message);
        Assert.False(File.Exists(target + ".part"));
        lock (server.Ranges) Assert.Single(server.Ranges); // asked once: the same answer would come in a moment
    }

    [Fact]
    public void TheAisSpaceNote_DismissedWithOk_DoesntComeBackAtEachTryOfTheSetUp()
    {
        // A set-up that fails for want of disk space is tried again every 5 to 80 min: each try took the note away and brought
        // it back with its new time, so his OK never held.
        var dir = TestEnv.NewDir("ai-space-note");
        var lib = Path.Combine(dir, "lib");
        Directory.CreateDirectory(lib);
        using var engine = new Engine(TestEnv.FastSettings(lib), History.Load(Path.Combine(dir, "h.json")));
        const string why = @"AI not available: not enough free space for the AI model (19.4 GB needed in D:\ai)";
        engine.NoteAi(AiState.Preparing, "Getting the AI ready…");
        engine.NoteAi(AiState.Failed, why + "; trying again at 21:05");
        Assert.Equal(why, Assert.Single(engine.NeedsYou, a => a.Key == "ai").Text); // what to fix, not when it's tried next
        engine.Dismiss("ai"); // his OK
        foreach (var at in new[] { "21:15", "21:35", "22:15" })
        {
            engine.NoteAi(AiState.Preparing, "Getting the AI ready…");
            engine.NoteAi(AiState.Downloading, "Downloading the AI's eyes (Qwen 3.8 27B): 3% of 600 MB");
            engine.NoteAi(AiState.Failed, why + "; trying again at " + at);
        }
        Assert.DoesNotContain(engine.NeedsYou, a => a.Key == "ai");

        // Another problem is shown; once set up, the note goes.
        engine.NoteAi(AiState.Failed, @"AI not available: not enough free space for the AI model (6.1 GB needed in D:\ai); trying again at 23:00");
        Assert.Contains(engine.NeedsYou, a => a.Key == "ai");
        engine.NoteAi(AiState.Asleep, "AI asleep: it wakes for subtitles and the chat");
        Assert.DoesNotContain(engine.NeedsYou, a => a.Key == "ai");
    }
}
