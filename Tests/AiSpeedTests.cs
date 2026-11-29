using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Any2Hevc.Ai;
using Any2Hevc.Subs;
using Xunit;
using Xunit.Abstractions;

namespace Any2Hevc.Tests;

/// <summary>
/// Stands in for llama-server with its slots: answers the app's OCR, glossary and translation questions in the right
/// shape, as many at once as it has slots (more wait, as on the real server), each after a short, uneven delay.
/// </summary>
sealed class SlotServer : IDisposable
{
    readonly HttpListener _l = new();
    readonly SemaphoreSlim _slots = new(AiHost.Slots);
    int _jobs, _arrived, _again;
    public string Url { get; }
    public int Delay { get; init; } = 60;
    /// <summary>The first this many job questions to arrive fail, as on llama.cpp when the slots' shared memory runs out.</summary>
    public int FailFirst { get; init; }
    /// <summary>What a failed question's error says.</summary>
    public string FailMessage { get; init; } = "Context size has been exceeded.";
    /// <summary>The same for the chat's questions.</summary>
    public int FailChatFirst { get; init; }
    /// <summary>The picture subtitle the AI repeats itself on to the length limit (its answer is cut-off JSON) when
    /// it's asked with others; also alone with <see cref="RunAwayAlone"/>.</summary>
    public int RunAwayOn { get; init; } = -1;
    public bool RunAwayAlone { get; init; }
    int _chatArrived;
    /// <summary>Most of the jobs' questions (not the chat's) worked on at once.</summary>
    public int MostJobsAtOnce;
    /// <summary>Most questions asked again worked on at once.</summary>
    public int MostAgainAtOnce;
    /// <summary>The user part of every question.</summary>
    public readonly List<string> Questions = new();
    /// <summary>How often each question (its system and user parts) was asked.</summary>
    public readonly Dictionary<string, int> Asked = new();

    public SlotServer()
    {
        Url = $"http://localhost:{20000 + Random.Shared.Next(20000)}";
        _l.Prefixes.Add(Url + "/");
        _l.Start();
        _ = Task.Run(async () =>
        {
            while (_l.IsListening)
            {
                HttpListenerContext c;
                try { c = await _l.GetContextAsync(); } catch { return; }
                _ = Task.Run(() => AnswerAsync(c));
            }
        });
    }

    // The width of a picture as ToPng drew it: which subtitle it is, in the tests.
    static int PngWidth(string url)
    {
        var png = Convert.FromBase64String(url[(url.IndexOf(',') + 1)..]);
        return png[16] << 24 | png[17] << 16 | png[18] << 8 | png[19];
    }

    async Task AnswerAsync(HttpListenerContext c)
    {
        var body = JsonNode.Parse(await new StreamReader(c.Request.InputStream).ReadToEndAsync())!;
        var msgs = body["messages"]!.AsArray();
        var system = msgs[0]!["content"]!.ToString();
        var userNode = msgs[^1]!["content"]!;
        var user = userNode is JsonArray parts ? parts[0]!["text"]!.ToString() : userNode.ToString();
        bool job = body["response_format"] is not null; // the chat asks without a schema
        bool again;
        lock (Questions) again = (Asked[system + user] = Asked.GetValueOrDefault(system + user) + 1) > 1;
        JsonObject reply;
        int status = 200;
        await _slots.WaitAsync();
        try
        {
            int now = job ? Interlocked.Increment(ref _jobs) : 0;
            int nowAgain = again ? Interlocked.Increment(ref _again) : 0;
            bool fail = job ? Interlocked.Increment(ref _arrived) <= FailFirst : Interlocked.Increment(ref _chatArrived) <= FailChatFirst;
            lock (Questions)
            {
                Questions.Add(user);
                MostJobsAtOnce = Math.Max(MostJobsAtOnce, now);
                MostAgainAtOnce = Math.Max(MostAgainAtOnce, nowAgain);
            }
            await Task.Delay(Delay + Random.Shared.Next(Delay)); // answers come back out of order
            JsonNode answer;
            if (!job) answer = "Hello!";
            else if (system.StartsWith("You prepare a translation glossary")) answer = new JsonObject { ["terms"] = new JsonArray() }.ToJsonString();
            else if (system.StartsWith("You are the video expert")) // the advisor's original-language question
                answer = new JsonObject { ["title"] = "X", ["original_language"] = "jpn", ["confidence"] = 0.9 }.ToJsonString();
            else if (system.Contains("read subtitle images"))
            {
                var seen = ((JsonArray)userNode).Skip(1).Select(p => PngWidth(p!["image_url"]!["url"]!.ToString()) - 24 - 100).ToList();
                answer = seen.Contains(RunAwayOn) && (seen.Count > 1 || RunAwayAlone)
                    ? "{\"lines\":[{\"n\":1,\"text\":\"" + string.Concat(Enumerable.Repeat($"Line {RunAwayOn} ", 50))
                    : new JsonObject
                    {
                        ["lines"] = new JsonArray(seen.Select((k, i) => (JsonNode)new JsonObject { ["n"] = i + 1, ["text"] = $"Line {k}" }).ToArray()),
                    }.ToJsonString();
            }
            else if (user.Contains("Translate this subtitle")) answer = new JsonObject { ["text"] = "عربي " + user[(user.IndexOf(':') + 1)..].Trim() }.ToJsonString();
            else
                answer = new JsonObject
                {
                    ["lines"] = new JsonArray(Regex.Matches(user[(user.LastIndexOf("Translate:") + 10)..], @"^(\d+)\. (.*)$", RegexOptions.Multiline)
                        .Select(m => (JsonNode)new JsonObject { ["n"] = int.Parse(m.Groups[1].Value), ["text"] = "عربي " + m.Groups[2].Value }).ToArray()),
                    ["confidence"] = 0.9,
                }.ToJsonString();
            reply = new JsonObject { ["choices"] = new JsonArray(new JsonObject { ["message"] = new JsonObject { ["role"] = "assistant", ["content"] = answer } }) };
            if (fail)
                (status, reply) = (500, new JsonObject
                    { ["error"] = new JsonObject { ["code"] = 500, ["message"] = FailMessage, ["type"] = "server_error" } });
        }
        finally
        {
            // The slot is free once the answer is ready (the app may send its next question before this one's bytes arrive).
            if (job) Interlocked.Decrement(ref _jobs);
            if (again) Interlocked.Decrement(ref _again);
            _slots.Release();
        }
        var bytes = Encoding.UTF8.GetBytes(reply.ToJsonString());
        c.Response.StatusCode = status;
        c.Response.ContentType = "application/json";
        await c.Response.OutputStream.WriteAsync(bytes);
        c.Response.Close();
    }

    public void Dispose() { try { _l.Stop(); } catch { } }
}

/// <summary>The AI serving many files at once: one gate for every job's questions, a slot kept for the chat.</summary>
[Collection("ffmpeg")] // every test that asks the AI runs here: the gate is shared by the whole process
public class AiSpeedTests
{
    readonly ITestOutputHelper _out;
    public AiSpeedTests(ITestOutputHelper o) { _out = o; TestEnv.Init(); }

    static SubtitleDoc Lines(int count) => SubtitleDoc.Parse(string.Concat(Enumerable.Range(1, count)
        .Select(i => $"{i}\n00:{i / 60:00}:{i % 60:00},000 --> 00:{i / 60:00}:{i % 60:00},500\nLine {i}\n\n")), ".srt");

    [Fact]
    public void TheModelIsChosenByTheCardsTotalMemory_NotWhatIsFree()
    {
        // Twelve encodes hold 13 GB when the AI (re)starts: it must still pick the 27B for this 32 GB card.
        var (devices, vram) = AiHost.Devices("Available devices:\n  CUDA0: NVIDIA GeForce RTX 5090 (32606 MiB, 18450 MiB free)\n");
        Assert.Equal(1, devices);
        Assert.Equal(32606 / 1024.0, vram, 3);
        Assert.Equal("qwen3.8-27b", AiCatalog.ForVram(vram).Id);
        Assert.Equal((0, 0.0), AiHost.Devices("Available devices:\n  CPU0: AMD Ryzen 7 9800X3D (65536 MiB, 40000 MiB free)\n"));
    }

    [Fact]
    public async Task TheChat_AsksAgain_WhenTheJobsFillTheSharedMemory()
    {
        var dir = TestEnv.NewDir("chatfull");
        using var engine = new Engine(TestEnv.FastSettings(dir), History.Load(Path.Combine(dir, "h.json"))) { LogPath = Path.Combine(dir, "log.txt") };
        using var ai = new SlotServer { FailChatFirst = 2 };
        var client = new AiClient(ai.Url, "k");
        Assert.Equal("Hello!", await new ChatSession(engine, () => client).SendAsync("hello", default)); // the third try answered

        using var full = new SlotServer { FailChatFirst = 100 };
        var stuck = new AiClient(full.Url, "k");
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => new ChatSession(engine, () => stuck).SendAsync("hello", default));
        Assert.Contains("Context size has been exceeded", ex.Message);
        Assert.Equal(3, full.Questions.Count); // then it says so instead of waiting on
    }

    [Fact]
    public async Task TheAi_LoadsOnceTheCardHasRoom_AndEncodesLeaveItRoomMeanwhile()
    {
        // The 27B takes about 23.6 GB: twelve encodes (13 GB) on the 32 GB card leave too little, so it waits for them.
        long need = AiHost.FootprintMib(AiCatalog.Find("qwen3.8-27b")!, "cuda");
        Assert.InRange(need, 22_500, 24_500);
        Assert.Equal(0, AiHost.FootprintMib(AiCatalog.Find("qwen3.8-27b")!, "cpu"));

        var host = new AiHost(TestEnv.NewDir("room"), _out.WriteLine) { RoomLimit = TimeSpan.FromMinutes(1) };
        int roomMade = 0, aiAsked = 0;
        long reservedWhileWaiting = 0;
        Task<long?> Free(CancellationToken _)
        {
            Interlocked.Increment(ref aiAsked);
            Interlocked.Exchange(ref reservedWhileWaiting, Interlocked.Read(ref Tools.ReservedVramMib));
            return Task.FromResult<long?>(Volatile.Read(ref roomMade) == 1 ? 24_000 : 18_000);
        }
        var launch = host.LaunchWithRoomAsync(Path.Combine(TestEnv.NewDir("noexe"), "llama-server.exe"), "m", "mm", 2048, need,
            Free, TimeSpan.FromMilliseconds(20), default);

        // An encode asking meanwhile needs room for itself besides the AI's, even with nothing else of ours on the card.
        int encodeAsked = 0;
        var gate = new VramGate(_ => Task.FromResult<long?>(++encodeAsked < 3 ? need : need + 5000)) { Poll = TimeSpan.FromMilliseconds(10) };
        (await gate.AdmitAsync(2000, wait: true, default).WaitAsync(TimeSpan.FromSeconds(30)))!.Dispose();
        Assert.Equal(3, encodeAsked);
        Assert.False(launch.IsCompleted); // the AI still waits for room
        Volatile.Write(ref roomMade, 1); // encodes finished
        await Assert.ThrowsAnyAsync<Exception>(() => launch).WaitAsync(TimeSpan.FromSeconds(30)); // no server to start here
        Assert.True(aiAsked >= 2);
        Assert.Equal(need, Interlocked.Read(ref reservedWhileWaiting));
        Assert.Equal(0, Interlocked.Read(ref Tools.ReservedVramMib)); // the room is given back, though it failed
    }

    [Fact]
    public void TheSlotsSharedMemory_IsSmallerOnACardJustBigEnoughForTheModel()
    {
        // A third question's worth costs the 27B 1 GB: the RTX 5090 has room for it, a 24 GB card doesn't.
        Assert.Equal(3, AiHost.PoolContexts(32606 / 1024.0, 23));
        Assert.Equal(2, AiHost.PoolContexts(24564 / 1024.0, 23));
        Assert.Equal(2, AiHost.PoolContexts(0, 0)); // no graphics card
    }

    [Fact]
    public async Task TwelveFilesShareTheSlots_OneStaysFreeForTheChat()
    {
        using var ai = new SlotServer { Delay = 150 };
        var client = new AiClient(ai.Url, "k");
        var files = Enumerable.Range(0, 12).Select(i => new Translator(client, new Glossaries(TestEnv.NewDir("g")), _ => { }) { BatchSize = 2 }
            .TranslateAsync(Lines(16), "eng", "ara", $"Show {i}", false, default)).ToList();
        await Task.Delay(1000);
        var sw = Stopwatch.StartNew();
        Assert.Equal("Hello!", (await client.ChatAsync(new[] { new ChatMessage("user", "How far along is it?") }, default)).Text);
        var chat = sw.Elapsed;
        await Task.WhenAll(files);
        _out.WriteLine($"chat answered in {chat.TotalSeconds:F2}s; jobs at once: {ai.MostJobsAtOnce}");
        // The files leave one slot free, so the chat never waits for one of their answers (150-300 ms each here).
        Assert.True(chat < TimeSpan.FromSeconds(1.5), $"the chat waited {chat.TotalSeconds:F1}s behind the files");
        Assert.Equal(AiHost.Slots - 1, ai.MostJobsAtOnce);
        Assert.All(files, f => Assert.Equal("عربي Line 16", f.Result.Doc.Events[^1].Text));
    }

    [Fact]
    public async Task LongSubtitles_AreTranslatedInPartsAtOnce_InOrder()
    {
        using var ai = new SlotServer();
        var tr = new Translator(new AiClient(ai.Url, "k"), new Glossaries(TestEnv.NewDir("g")), _out.WriteLine) { BatchSize = 2 };
        var r = await tr.TranslateAsync(Lines(16), "eng", "ara", "X", false, default);
        Assert.Equal(Enumerable.Range(1, 16).Select(i => $"عربي Line {i}"), r.Doc.Events.Select(e => e.Text));
        Assert.Equal(16, r.Lines);
        Assert.Equal(0.9, r.Confidence, 3);
        // Eight batches in two parts of four, side by side: each part's first batch is the only one without the lines before it.
        Assert.Equal(2, ai.MostJobsAtOnce);
        Assert.Equal(8 - 2, ai.Questions.Count(q => q.Contains("Earlier lines")));
    }

    [Fact]
    public async Task WhileOtherFilesUseTheAi_OnePartKeepsEveryLinesContext()
    {
        using var ai = new SlotServer();
        // Other files' questions hold every job slot but one: splitting would cost context and gain nothing.
        for (int i = 0; i < AiHost.Slots - 2; i++) await AiHost.JobSlots.WaitAsync();
        try
        {
            var tr = new Translator(new AiClient(ai.Url, "k"), new Glossaries(TestEnv.NewDir("g")), _out.WriteLine) { BatchSize = 2 };
            var r = await tr.TranslateAsync(Lines(16), "eng", "ara", "X", false, default);
            Assert.Equal(Enumerable.Range(1, 16).Select(i => $"عربي Line {i}"), r.Doc.Events.Select(e => e.Text));
            Assert.Equal(1, ai.MostJobsAtOnce);
            Assert.Equal(8 - 1, ai.Questions.Count(q => q.Contains("Earlier lines")));
        }
        finally { AiHost.JobSlots.Release(AiHost.Slots - 2); }
    }

    // A Blu-ray's English picture subtitles read through the stand-in: 60 subtitles, 8 per question, each one's width says
    // which it is (the stand-in reads it off the picture). Every 10th is a sign on top.
    async Task<SubtitleResult> ReadPictureSubsAsync(SlotServer ai, string name)
    {
        var dir = TestEnv.NewDir(name);
        var subs = Enumerable.Range(0, 60).Select(k => (k * 2 + 1.0, k * 2 + 2.0, 40, k % 10 == 0 ? 20 : 900, 100 + k, 30)).ToArray();
        var sup = Path.Combine(dir, "en.sup");
        await File.WriteAllBytesAsync(sup, PgsWriter.Write(1920, 1080, subs)); // a Blu-ray's size: drawn as is (a DVD's is doubled)
        var src = new MediaBuilder(dir).Seconds(4).Audio("aac", 2, "eng").Build("lib/a.mkv");
        var film = Path.Combine(dir, "lib", "Bluray.mkv");
        MediaBuilder.Run(new[] { "-y", "-i", src, "-i", sup, "-map", "0", "-map", "1", "-c", "copy", "-metadata:s:s:0", "language=eng", film });
        var s = TestEnv.FastSettings(Path.Combine(dir, "lib"));
        s.SubtitleLanguages = new() { "eng" };
        var job = new Job { Path = film, Root = s.Folders[0], Media = await MediaInfo.ProbeAsync(film, default), OriginalLanguage = "eng" };
        var tools = new SubtitleTools { Ai = new AiClient(ai.Url, "k"), Glossaries = new Glossaries(Path.Combine(dir, "g")) };
        return await new Workshop(tools, s.SubtitleLanguages, _out.WriteLine, (_, _) => { }, _ => { })
            .PrepareAsync(job, TrackPlanner.Plan(job.Media, "eng", s.Rules), Path.Combine(dir, "work"), default);
    }

    static readonly string[] AllSixty = Enumerable.Range(0, 60).Select(k => (k % 10 == 0 ? "{\\an8}" : "") + $"Line {k}").ToArray();

    [Fact]
    public async Task PictureSubtitles_SeveralQuestionsAtOnce_KeepTheirOrder()
    {
        using var ai = new SlotServer();
        var doc = SubtitleDoc.Load(Assert.Single((await ReadPictureSubsAsync(ai, "ocr-many")).Tracks).File!);
        Assert.Equal(AllSixty, doc.Events.Select(e => e.Text));
        Assert.Equal(doc.Events.Select(e => e.Start).Order(), doc.Events.Select(e => e.Start));
        Assert.InRange(ai.MostJobsAtOnce, 2, AiHost.Slots - 1);
    }

    [Fact]
    public async Task PictureSubtitles_WhoseQuestionsRanOutOfMemory_AreAskedAgain()
    {
        // With pictures, llama.cpp says this instead of "Context size has been exceeded" when the slots' memory is full.
        using var ai = new SlotServer { FailFirst = 3, FailMessage = "failed to process mtmd chunk" };
        var doc = SubtitleDoc.Load(Assert.Single((await ReadPictureSubsAsync(ai, "ocr-mtmd")).Tracks).File!);
        Assert.Equal(AllSixty, doc.Events.Select(e => e.Text));
    }

    [Fact]
    public async Task PictureSubtitles_WithAPictureThatNeverReads_StayPictures()
    {
        // One question of eight lost 8 of 60 lines: it once passed as "mostly read" and the track lost them for good.
        using var ai = new SlotServer { RunAwayOn = 13, RunAwayAlone = true };
        var track = Assert.Single((await ReadPictureSubsAsync(ai, "ocr-gap")).Tracks);
        Assert.Null(track.File);
        Assert.NotNull(track.SourceIndex); // the pictures are kept as they are
    }

    [Fact]
    public async Task PictureSubtitles_TheAiRanOnAndOnIn_AreAskedOnePictureAtATime()
    {
        // On his films the 27B model sometimes repeated one subtitle to the length limit: the cut-off answer failed
        // its group of eight, and so the whole track stayed pictures (no text, so no Arabic made from it).
        using var ai = new SlotServer { RunAwayOn = 13 };
        var doc = SubtitleDoc.Load(Assert.Single((await ReadPictureSubsAsync(ai, "ocr-runaway")).Tracks).File!);
        Assert.Equal(AllSixty, doc.Events.Select(e => e.Text));
    }

    [Fact]
    public async Task WhenTheSlotsMemoryRunsOut_TheStoppedQuestionsAreAskedAgain_OneAtATime()
    {
        // llama.cpp stops every question at work when together they fill the slots' shared memory: here the first
        // wave, seven of twelve episodes' glossaries.
        using var ai = new SlotServer { FailFirst = AiHost.Slots - 1 };
        var log = new List<string>();
        var client = new AiClient(ai.Url, "k");
        var files = await Task.WhenAll(Enumerable.Range(0, 12).Select(i =>
            new Translator(client, new Glossaries(TestEnv.NewDir("g")), l => { lock (log) log.Add(l); }) { BatchSize = 2 }
                .TranslateAsync(Lines(16), "eng", "ara", $"Show {i}", false, default)));
        Assert.All(files, f => Assert.Equal(Enumerable.Range(1, 16).Select(i => $"عربي Line {i}"), f.Doc.Events.Select(e => e.Text)));
        Assert.All(files, f => Assert.Equal(0, f.Fallbacks));
        Assert.DoesNotContain(log, l => l.Contains("glossary skipped"));
        Assert.Equal(AiHost.Slots - 1, ai.Asked.Values.Count(n => n == 2));
        Assert.Equal(1, ai.MostAgainAtOnce);
    }

    [Fact]
    public async Task WhileTheSlotsMemoryStaysFull_AQuestionIsAskedFourTimesAtMost()
    {
        using var ai = new SlotServer { FailFirst = int.MaxValue };
        var r = await new Translator(new AiClient(ai.Url, "k"), new Glossaries(TestEnv.NewDir("g")), _out.WriteLine) { BatchSize = 2 }
            .TranslateAsync(Lines(4), "eng", "ara", "X", false, default);
        // The glossary, two batches and their four lines one by one: each asked four times, then the source line stays.
        Assert.Equal(7, ai.Asked.Count);
        Assert.All(ai.Asked.Values, n => Assert.Equal(4, n));
        Assert.Equal(Enumerable.Range(1, 4).Select(i => $"Line {i}"), r.Doc.Events.Select(e => e.Text));
    }

    static Advisor AdvisorOn(SlotServer ai, ITestOutputHelper o) =>
        new(new AiHost(TestEnv.NewDir("ai"), new AiClient(ai.Url, "k")), o.WriteLine) { AnswerLimit = TimeSpan.FromSeconds(1) };

    [Fact]
    public async Task AdvisorQuestion_WaitingForASlot_StillHasItsWholeTimeLimit()
    {
        using var ai = new SlotServer();
        var adv = AdvisorOn(ai, _out);
        // Other files' questions hold every slot but one, and a slow one holds that one longer than the advisor's limit.
        for (int i = 0; i < AiHost.Slots - 2; i++) await AiHost.JobSlots.WaitAsync();
        try
        {
            var slow = AiHost.AskAsync(null, async () => { await Task.Delay(2500); return 0; }, default);
            // Once timed from before the wait, it was cancelled in it: the engine took that for a stop and began the file again.
            var guess = await adv.GuessOriginalLanguageAsync("Show/S01E01.mkv", new[] { "jpn aac 2ch default" }, default);
            Assert.True(slow.IsCompleted);
            Assert.Equal("jpn", guess?.Language);
        }
        finally { AiHost.JobSlots.Release(AiHost.Slots - 2); }
    }

    [Fact]
    public async Task PausedJob_GivesBackTheSlotItWaitedFor_AndItsTimeLimitStartsAfterTheResume()
    {
        using var ai = new SlotServer();
        var adv = AdvisorOn(ai, _out);
        var pause = new PauseGate();
        for (int i = 0; i < AiHost.Slots - 1; i++) await AiHost.JobSlots.WaitAsync(); // other files' questions use every slot
        PauseGate.Current = pause; // as inside a job
        var guess = adv.GuessOriginalLanguageAsync("Show/S01E01.mkv", new[] { "jpn aac 2ch default" }, default);
        PauseGate.Current = null;
        pause.Pause();
        AiHost.JobSlots.Release(AiHost.Slots - 1); // their answers came while he paused
        await Task.Delay(2000); // twice the advisor's limit
        Assert.False(guess.IsCompleted);
        Assert.Equal(AiHost.Slots - 1, AiHost.JobSlots.CurrentCount); // the paused question keeps no slot from the others
        pause.Resume();
        Assert.Equal("jpn", (await guess)?.Language);
    }
}
