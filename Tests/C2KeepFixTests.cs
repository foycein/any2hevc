using Any2Hevc.Ai;
using Any2Hevc.Subs;
using Xunit;
using Xunit.Abstractions;

namespace Any2Hevc.Tests;

/// <summary>
/// Which subtitle goes in for each language, and which files next to the video may go with it: people's lines the check
/// can't tell about stay next to the video (the file waits) while the AI or the speech fills their language; people's tracks
/// stay people's whatever their times; a file the AI would mostly redo gives the next one its turn, and never replaces the
/// file's own people's track; a release's styled English keeps its style and gets the lines it lacks from a plain file; the
/// next subtitle file is tried when one isn't this film's; only an own track the check calls another episode's gets the exact
/// download. Generated cues only.
/// </summary>
[Collection("ffmpeg")]
public class C2KeepFixTests
{
    readonly ITestOutputHelper _out;
    public C2KeepFixTests(ITestOutputHelper o) { _out = o; TestEnv.Init(); }

    const char Rlm = '‏';

    // ---- helpers, as WorkshopListenTests' (its own are private), with ASS tracks muxed as ASS ----

    static SubtitleDoc Arabic(SubtitleDoc lines, Func<int, string>? text = null)
    {
        var d = lines.Clone();
        for (int i = 0; i < d.Events.Count; i++) d.Events[i].Text = Rlm + (text?.Invoke(i + 1) ?? $"سطر {i + 1}") + Rlm;
        return d;
    }

    static SubtitleDoc Doc(IEnumerable<SubEvent> events)
    {
        var d = SubtitleDoc.Parse("", ".srt");
        d.Events.AddRange(events.OrderBy(e => e.Start));
        return d;
    }

    static string Film(string dir, string audio, bool ours, params (string Lang, SubtitleDoc Track, string Title)[] subs)
    {
        var video = new MediaBuilder(dir).Seconds(2).SmallVideo().Audio("aac", 2, audio).Build($"base-{Guid.NewGuid():N}.mkv");
        var film = Path.Combine(dir, "lib", "Film (2020)", "Film (2020).mkv");
        Directory.CreateDirectory(Path.GetDirectoryName(film)!);
        var args = new List<string> { "-y", "-copyts", "-i", video };
        for (int i = 0; i < subs.Length; i++)
        {
            var f = Path.Combine(dir, $"in{i}" + (subs[i].Track.IsAss ? ".ass" : ".srt"));
            subs[i].Track.Save(f);
            args.AddRange(new[] { "-i", f });
        }
        args.AddRange(new[] { "-map", "0" });
        for (int i = 0; i < subs.Length; i++)
        {
            args.AddRange(new[] { "-map", $"{i + 1}", $"-metadata:s:s:{i}", $"language={subs[i].Lang}" });
            if (subs[i].Title.Length > 0) args.AddRange(new[] { $"-metadata:s:s:{i}", $"title={subs[i].Title}" });
        }
        args.AddRange(new[] { "-c", "copy" });
        if (ours) args.AddRange(new[] { "-metadata", $"{MediaInfo.OurTag}=x265 24, rules {Transcoder.RulesVersion}, v2.0.0" });
        args.Add(film);
        MediaBuilder.Run(args);
        return film;
    }

    static string Beside(string film, string tail, SubtitleDoc doc)
    {
        var path = Path.Combine(Path.GetDirectoryName(film)!, Path.GetFileNameWithoutExtension(film) + tail);
        doc.Save(path);
        return path;
    }

    async Task<(SubtitleResult R, List<string> Log)> Prepare(string film, SubtitleTools tools, string[]? wanted = null, string original = "eng")
    {
        wanted ??= new[] { "eng", "ara" };
        var m = await MediaInfo.ProbeAsync(film, default);
        var job = new Job { Path = film, Root = Path.GetDirectoryName(Path.GetDirectoryName(film))!, Media = m, OriginalLanguage = original, MayUseAi = true };
        var plan = TrackPlanner.Plan(m, original, new TrackRules { SubtitleLanguages = wanted, KeepSources = true });
        var log = new List<string>();
        var r = await new Workshop(tools, wanted, l => { lock (log) log.Add(l); _out.WriteLine(l); }, (_, _) => { }, _ => { })
            .PrepareAsync(job, plan, Path.Combine(TestEnv.NewDir("work"), "subs"), default);
        _out.WriteLine($"=> complete {r.Complete}, note {r.Note}, tracks: " + string.Join(" | ", r.Tracks.Select(t => $"{t.Language} '{t.Title}' src {t.SourceIndex}")));
        return (r, log);
    }

    static SubtitleTools WithAi(string dir, FakeAi fake, Speech speech, OpenSubtitles? online = null) =>
        new() { Ai = new AiClient(fake.Url, "k"), Glossaries = new Glossaries(Path.Combine(dir, "g")), Speech = speech, Online = online };

    /// <summary>OpenSubtitles with one exact match for each language that has a file (by its two-letter code), else none.</summary>
    static FakeServer Served(Func<string, string?> fileFor) => new((req, body) =>
    {
        var lang = req.QueryString["languages"] ?? "";
        return req.Url!.AbsolutePath switch
        {
            "/login" => (200, "{\"token\":\"t\"}", "application/json"),
            "/subtitles" => fileFor(lang) is null ? (200, "{\"data\":[]}", "application/json")
                : (200, $"{{\"data\":[{{\"attributes\":{{\"files\":[{{\"file_id\":{(lang == "ar" ? 8 : 7)}}}],\"language\":\"{lang}\",\"moviehash_match\":true}}}}]}}", "application/json"),
            "/download" => (200, $"{{\"link\":\"{req.Url!.GetLeftPart(UriPartial.Authority)}/file/{(body.Contains('8') ? "ar" : "en")}\"}}", "application/json"),
            "/file/en" or "/file/ar" => (200, File.ReadAllText(fileFor(req.Url!.AbsolutePath[^2..])!), "text/plain"),
            _ => (404, "", "text/plain"),
        };
    });

    static SubtitleDoc Made(SubOut t) => SubtitleDoc.Load(Assert.IsType<string>(t.File));
    static string Plain(string s) => s.Replace(Rlm.ToString(), "");

    static void InPlace(List<Span> talk, SubtitleDoc d)
    {
        Assert.Equal(talk.Count, d.Events.Count);
        var off = talk.Zip(d.Events.OrderBy(e => e.Start), (s, e) => e.Start.TotalSeconds - (s.Start - 0.1)).ToList();
        Assert.True(off.All(o => Math.Abs(o) <= 0.5), $"{off.Count(o => Math.Abs(o) > 0.5)} lines off, worst {off.MaxBy(Math.Abs):0.00} s");
    }

    static List<int> Alone(List<Span> talk, int count, int from = 20) =>
        Enumerable.Range(from, talk.Count - from - 1).Where(i => talk[i].End - talk[i].Start >= 2 && talk[i].Start - talk[i - 1].End >= 1.5 &&
            talk[i + 1].Start - talk[i].End >= 1.5).Where((_, k) => k % 3 == 0).Take(count).ToList();

    static SubtitleDoc Merged(SubtitleDoc d) =>
        Doc(d.Events.Chunk(2).Select(p => ListenTests.Line(p[0].Start.TotalSeconds, p[^1].End.TotalSeconds, string.Join(" ", p.Select(e => e.Text)))));

    const string AssHead = "[Script Info]\nScriptType: v4.00+\n\n[V4+ Styles]\nFormat: Name, Fontname, Fontsize, PrimaryColour, SecondaryColour, OutlineColour, BackColour, Bold, Italic, Underline, StrikeOut, ScaleX, ScaleY, Spacing, Angle, BorderStyle, Outline, Shadow, Alignment, MarginL, MarginR, MarginV, Encoding\n" +
        "Style: Default,Arial,20,&H00FFFFFF,&H000000FF,&H00000000,&H00000000,0,0,0,0,100,100,0,0,1,2,0,2,10,10,10,1\n" +
        "Style: Sign,Arial,20,&H00FFFFFF,&H000000FF,&H00000000,&H00000000,0,0,0,0,100,100,0,0,1,2,0,8,10,10,10,1\n\n" +
        "[Events]\nFormat: Layer, Start, End, Style, Name, MarginL, MarginR, MarginV, Effect, Text\n";

    static string Ass(double s) => TimeSpan.FromSeconds(s).ToString(@"h\:mm\:ss\.ff");

    // ---- #1: people's lines the check can't tell about ----

    [Fact]
    public async Task ASubtitleFileTheCheckCantTell_IsNotDeleted_WhileTheAiOrTheSpeechFillsItsLanguage()
    {
        // People's Arabic at the right times, but only 12 lines: too few to tell. The AI's Arabic goes in meanwhile, named for
        // it, and the file waits with the file next to it.
        var dir = TestEnv.NewDir("keep-unsure");
        var talk = ListenTests.Talk(40);
        var film = Film(dir, "eng", false, ("eng", ListenTests.Lines(talk, 41), "English"));
        var bazarr = Beside(film, ".ar.srt", Arabic(ListenTests.Lines(talk.Take(12), 42)));
        using var fake = new FakeAi { Translate = t => "عربي " + t };
        var (r, log) = await Prepare(film, WithAi(dir, fake, new FakeSpeech(dir, new SpeechMap(talk, 1440))));

        Assert.Contains(log, l => l.StartsWith("  Film (2020).ar.srt: can't tell"));
        Assert.False(r.Complete, string.Join("\n", log));
        Assert.Equal("can't tell whether the Arabic subtitle file matches the speech", r.Note);
        Assert.True(r.Tracks.Single(t => t.Language == "ara") is { SourceIndex: null, Title: "Arabic (AI)" });
        Assert.Equal(bazarr, Assert.Single(r.Sidecars).Path); // judged, and kept while the file isn't complete

        // The AI's own Arabic in the file: kept as it is, not certified over them.
        var film2 = Film(TestEnv.NewDir("keep-unsure-ai"), "eng", false, ("eng", ListenTests.Lines(talk, 41), "English"),
            ("ara", Arabic(ListenTests.Lines(talk, 43), n => $"آلي {n}"), "Arabic (AI)"));
        Beside(film2, ".ar.srt", Arabic(ListenTests.Lines(talk.Take(12), 42)));
        var (r2, log2) = await Prepare(film2, WithAi(dir, fake, new FakeSpeech(dir, new SpeechMap(talk, 1440))));
        Assert.False(r2.Complete, string.Join("\n", log2));
        Assert.Equal("can't tell whether the Arabic subtitle file matches the speech", r2.Note);
        Assert.True(r2.Tracks.Single(t => t.Language == "ara") is { SourceIndex: not null, Title: "Arabic (AI)" });

        // An exact download that checks is a people's track: in it goes (fetched once), and the file is complete.
        var served = Path.Combine(dir, "online-ar.srt");
        Arabic(ListenTests.Lines(talk, 44)).Save(served);
        using var server = Served(lang => lang == "ar" ? served : null);
        var online = new OpenSubtitles("k", "u", "p") { Base = server.Url };
        var film3 = Film(TestEnv.NewDir("keep-unsure-online"), "eng", false, ("eng", ListenTests.Lines(talk, 41), "English"));
        var bazarr3 = Beside(film3, ".ar.srt", Arabic(ListenTests.Lines(talk.Take(12), 42)));
        using var fake3 = new FakeAi { Translate = t => "عربي " + t };
        var (r3, log3) = await Prepare(film3, WithAi(dir, fake3, new FakeSpeech(dir, new SpeechMap(talk, 1440)), online));
        Assert.True(r3.Complete, string.Join("\n", log3));
        Assert.True(r3.Tracks.Single(t => t.Language == "ara") is { SourceIndex: null, Title: "Arabic" });
        Assert.Equal(bazarr3, Assert.Single(r3.Sidecars).Path);
        Assert.DoesNotContain(fake3.Systems, s => s.Contains("into Arabic"));
        lock (server.Requests) Assert.Single(server.Requests, q => q.Path.StartsWith("/download"));

        // Guards: the file's own people's Arabic in sync lets it go; so does an empty file beside an Arabic made from the English.
        var film4 = Film(TestEnv.NewDir("keep-unsure-own"), "eng", false, ("eng", ListenTests.Lines(talk, 41), "English"),
            ("ara", Arabic(ListenTests.Lines(talk, 43)), "Arabic"));
        var bazarr4 = Beside(film4, ".ar.srt", Arabic(ListenTests.Lines(talk.Take(12), 42)));
        var (r4, log4) = await Prepare(film4, WithAi(dir, fake, new FakeSpeech(dir, new SpeechMap(talk, 1440))));
        Assert.True(r4.Complete, string.Join("\n", log4));
        Assert.Equal(bazarr4, Assert.Single(r4.Sidecars).Path);
        var film5 = Film(TestEnv.NewDir("keep-unsure-empty"), "eng", false, ("eng", ListenTests.Lines(talk, 41), "English"));
        var empty = Beside(film5, ".ar.srt", SubtitleDoc.Parse("", ".srt"));
        var (r5, log5) = await Prepare(film5, WithAi(dir, fake, new FakeSpeech(dir, new SpeechMap(talk, 1440))));
        Assert.True(r5.Complete, string.Join("\n", log5));
        Assert.Equal("Arabic (AI)", r5.Tracks.Single(t => t.Language == "ara").Title);
        Assert.Equal(empty, Assert.Single(r5.Sidecars).Path);
    }

    [Fact]
    public async Task ASubtitleFileTheCheckCantTell_DoesNotLeaveItsLanguageEmpty()
    {
        // Another episode's Arabic on a short episode: too few lines for the check to say so. The Arabic is made from the
        // checked English all the same, and the file waits with the file next to it.
        var dir = TestEnv.NewDir("keep-unsure-short");
        var talk = ListenTests.Talk(40, 400);
        var film = Film(dir, "eng", false, ("eng", ListenTests.Lines(talk, 41), "English"));
        var other = Beside(film, ".ar.srt", Arabic(ListenTests.Lines(ListenTests.Talk(99, 400), 5)));
        using var fake = new FakeAi { Translate = t => "عربي " + t };
        var (r, log) = await Prepare(film, WithAi(dir, fake, new FakeSpeech(dir, new SpeechMap(talk, 400))));
        Assert.Contains(log, l => l.StartsWith("  Film (2020).ar.srt: can't tell"));
        Assert.False(r.Complete, string.Join("\n", log));
        var ar = r.Tracks.Single(t => t.Language == "ara");
        Assert.Equal("Arabic (AI)", ar.Title);
        Assert.All(Made(ar).Events, e => Assert.StartsWith("عربي Line ", Plain(e.Text)));
        Assert.Equal(other, Assert.Single(r.Sidecars).Path);

        // The film's only English is a small file next to it: what's said goes in, the Arabic is made from it, and the file waits.
        var dir2 = TestEnv.NewDir("keep-unsure-only");
        var talk2 = ListenTests.Talk(40);
        var heard = Doc(talk2.Select((s, i) => ListenTests.Line(s.Start, s.End, $"Heard line {i + 1}")));
        var film2 = Film(dir2, "eng", false);
        var small = Beside(film2, ".en.srt", ListenTests.Lines(talk2.Take(12), 42));
        var (r2, log2) = await Prepare(film2, WithAi(dir2, fake, new FakeSpeech(dir2, new SpeechMap(talk2, 1440), (heard, "eng"))));
        Assert.False(r2.Complete, string.Join("\n", log2));
        Assert.Equal("can't tell whether the English subtitle file matches the speech", r2.Note);
        Assert.Equal("English (from speech)", r2.Tracks.Single(t => t.Language == "eng").Title);
        Assert.Equal("Arabic (AI)", r2.Tracks.Single(t => t.Language == "ara").Title);
        Assert.Equal(small, Assert.Single(r2.Sidecars).Path);
    }

    [Fact]
    public async Task TheAisOwnArabicOfAnotherEpisode_IsMadeAgain_WhileAPeoplesFileNextToItCantBeTold()
    {
        // It holds no people's line: made again from the checked English (one search for an Arabic download, not two), and the
        // file still waits with the people's file next to it.
        var dir = TestEnv.NewDir("keep-remake-unsure");
        var talk = ListenTests.Talk(40);
        var film = Film(dir, "eng", false, ("eng", ListenTests.Lines(talk, 41), "English"),
            ("ara", Arabic(ListenTests.Lines(ListenTests.Talk(8), 19), n => $"آلي {n}"), "Arabic (AI)"));
        var bazarr = Beside(film, ".ar.srt", Arabic(ListenTests.Lines(talk.Take(12), 42)));
        using var server = Served(_ => null);
        using var fake = new FakeAi { Translate = t => "عربي " + t };
        var (r, log) = await Prepare(film, WithAi(dir, fake, new FakeSpeech(dir, new SpeechMap(talk, 1440)), new OpenSubtitles("k", "u", "p") { Base = server.Url }));

        Assert.Contains(log, l => l.StartsWith("  Arabic subtitles (the AI's): wrong episode?") && l.EndsWith(", made again"));
        var ar = r.Tracks.Single(t => t.Language == "ara");
        Assert.True(ar is { SourceIndex: null, Title: "Arabic (AI)" });
        Assert.All(Made(ar).Events, e => Assert.StartsWith("عربي Line ", Plain(e.Text)));
        Assert.False(r.Complete, string.Join("\n", log));
        Assert.Equal("can't tell whether the Arabic subtitle file matches the speech", r.Note);
        Assert.Equal(bazarr, Assert.Single(r.Sidecars).Path);
        lock (server.Requests) Assert.Single(server.Requests, q => q.Path.StartsWith("/subtitles?") && q.Path.Contains("languages=ar"));
    }

    [Fact]
    public async Task NoVoiceDetection_NothingIsComplete_AndTheSubtitleFilesStay()
    {
        var talk = ListenTests.Talk(40);
        var heard = Doc(talk.Select((s, i) => ListenTests.Line(s.Start, s.End, $"Heard line {i + 1}")));
        using var fake = new FakeAi { Translate = t => "عربي " + t };

        // Bazarr's English and Arabic next to it, never judged: whatever goes in meanwhile, the file waits with them.
        var dir = TestEnv.NewDir("keep-deaf");
        var film = Film(dir, "eng", false);
        Beside(film, ".en.srt", ListenTests.Lines(talk, 41));
        Beside(film, ".ar.srt", Arabic(ListenTests.Lines(talk, 42)));
        var (r, log) = await Prepare(film, WithAi(dir, fake, new FakeSpeech(dir, null, (heard, "eng"))));
        Assert.False(r.Complete, string.Join("\n", log));
        Assert.Equal("couldn't listen to the speech", r.Note);
        Assert.Equal(2, r.Sidecars.Count); // judged: kept while the file isn't complete
        Assert.All(r.Tracks, t => Assert.True(TrackPlanner.IsMachine(t.Title), t.Title)); // nothing passed off as people's

        // Nothing next to it: what's said goes in, but nothing was checked against the speech.
        var dir2 = TestEnv.NewDir("keep-deaf-none");
        var (r2, log2) = await Prepare(Film(dir2, "eng", false), WithAi(dir2, fake, new FakeSpeech(dir2, null, (heard, "eng"))));
        Assert.False(r2.Complete, string.Join("\n", log2));
        Assert.Equal("couldn't listen to the speech", r2.Note);
    }

    // ---- #2: people's tracks stay people's, whatever their times ----

    [Fact]
    public async Task PeoplesArabicOnTheEnglishsTimes_InAFileWeConverted_StaysPeoples()
    {
        // An official Arabic translated on the English's timing template (a streaming release's, or one this build reviewed from
        // such a file), in a file we converted: nothing tells it from an earlier build's AI Arabic, so it stays people's.
        var dir = TestEnv.NewDir("keep-template");
        var talk = ListenTests.Talk(28);
        var english = ListenTests.Lines(talk, 13);
        var film = Film(dir, "eng", true, ("eng", english, "English"), ("ara", Arabic(english, n => $"بشر {n}"), "Arabic"));
        using var fake = new FakeAi { Translate = t => "عربي " + t, Review = (_, _) => "machine" };
        SubtitleTools Tools() => WithAi(dir, fake, new FakeSpeech(dir, new SpeechMap(talk, 1440)));

        static void Kept(SubtitleResult r, List<string> log)
        {
            Assert.True(r.Complete, string.Join("\n", log));
            Assert.True(r.Tracks.Single(t => t.Language == "ara") is { SourceIndex: not null, Title: "Arabic" }, string.Join("\n", log));
            Assert.DoesNotContain(r.Tracks, t => t.Title.Contains("(AI)"));
        }

        // Alone; beside a Bazarr file the AI would redo; beside one it calls people's; and with three song lines left in English.
        var (r, log) = await Prepare(film, Tools());
        Kept(r, log);
        var bazarr = Beside(film, ".ar.srt", Arabic(ListenTests.Lines(talk, 14)));
        (r, log) = await Prepare(film, Tools());
        Kept(r, log);
        Assert.Equal(bazarr, Assert.Single(r.Sidecars).Path);
        fake.Review = (_, _) => "ok";
        (r, log) = await Prepare(film, Tools());
        Kept(r, log);
        fake.Review = (_, _) => "machine";
        var lyrics = Film(TestEnv.NewDir("keep-template-lyrics"), "eng", true, ("eng", english, "English"),
            ("ara", Arabic(english, n => n is >= 50 and <= 52 ? $"Line {n}" : $"بشر {n}"), "Arabic"));
        (r, log) = await Prepare(lyrics, Tools());
        Kept(r, log);

        // This build's own: Bazarr's people's Arabic on the English's times, reviewed and put in at one press, is still people's
        // at the next (the file ours by then).
        fake.Review = (_, _) => "ok";
        var first = Film(TestEnv.NewDir("keep-template-1"), "eng", false, ("eng", english, "English"));
        Beside(first, ".ar.srt", Arabic(english, n => $"بشر {n}"));
        (r, log) = await Prepare(first, Tools());
        Assert.True(r.Complete, string.Join("\n", log));
        var made = r.Tracks.Single(t => t.Language == "ara");
        Assert.Equal("Arabic", made.Title);
        var second = Film(TestEnv.NewDir("keep-template-2"), "eng", true, ("eng", english, "English"), ("ara", Made(made), "Arabic"));
        (r, log) = await Prepare(second, Tools());
        Kept(r, log);

        // People's with their own times, and with two of the English's cues to each line (a translator's): likewise.
        foreach (var arabic in new[] { Arabic(ListenTests.Lines(talk, 15)), Arabic(Merged(english)) })
        {
            var other = Film(TestEnv.NewDir("keep-template-people"), "eng", true, ("eng", english, "English"), ("ara", arabic, "Arabic"));
            (r, log) = await Prepare(other, Tools());
            Kept(r, log);
        }
    }

    [Fact]
    public async Task APeoplesEnglish_TimedOnTheOriginalsSubtitles_StaysPeoples_InAFileWeConverted()
    {
        // An official English is timed on the original language's subtitles, one for one, as an earlier build's AI English made
        // from them would be: no evidence, so its title stays.
        var dir = TestEnv.NewDir("keep-old-ai-en");
        var talk = ListenTests.Talk(28);
        var japanese = ListenTests.Lines(talk, 16);
        var english = japanese.Clone();
        foreach (var e in japanese.Events) e.Text = "台詞 " + e.Text;
        var film = Film(dir, "jpn", true, ("eng", english, "English"), ("jpn", japanese, "Japanese"));
        var (r, log) = await Prepare(film, new SubtitleTools { Speech = new FakeSpeech(dir, new SpeechMap(talk, 1440)) }, new[] { "eng" }, original: "jpn");
        Assert.True(r.Complete, string.Join("\n", log));
        Assert.True(Assert.Single(r.Tracks) is { SourceIndex: not null, Title: "English" });
    }

    [Fact]
    public async Task TheAisOwnArabic_WithSongLinesLeftInTheEnglishsWords_IsNotMadeAgain()
    {
        // The AI's own Arabic, in sync, with three song lines left as the English's words at its times: kept as it is. Made
        // again it would come out the same (a translation with lines the AI never answered isn't put in at all).
        var dir = TestEnv.NewDir("keep-ai-lyrics");
        var talk = ListenTests.Talk(28);
        var english = ListenTests.Lines(talk, 13);
        var film = Film(dir, "eng", true, ("eng", english, "English"),
            ("ara", Arabic(english, n => n is >= 50 and <= 52 ? $"Line {n}" : $"عربي {n}"), "Arabic (AI)"));
        using var fake = new FakeAi { Translate = t => "عربي " + t };
        var (r, log) = await Prepare(film, WithAi(dir, fake, new FakeSpeech(dir, new SpeechMap(talk, 1440))));
        Assert.True(r.Complete, string.Join("\n", log));
        Assert.True(r.Tracks.Single(t => t.Language == "ara") is { SourceIndex: not null, Title: "Arabic (AI)" }, string.Join("\n", log));
        Assert.DoesNotContain(log, l => l.Contains("made again"));
    }

    // ---- #3: the release's styled track ----

    [Fact]
    public async Task AReleasesStyledEnglish_KeepsItsStyle_AndGetsTheLinesItLacks_FromAPlainFile()
    {
        // The release's styled English with lines missing (six on their own, or a whole scene: 15% of them in a row) and a
        // complete plain file next to it. Its signs and styles stay, the plain file's lines fill what it lacks, and the plain
        // file goes with the file complete.
        var talk = ListenTests.Talk(25);
        int scene = talk.Count * 3 / 20;
        foreach (var gone in new[] { Alone(talk, 6), Enumerable.Range(100, scene).ToList() })
        {
            var dir = TestEnv.NewDir("keep-styled");
            var lines = ListenTests.Lines(talk, 8).Events.Where((_, i) => !gone.Contains(i)).ToList();
            var quiet = talk.Zip(talk.Skip(1), (a, b) => (a.End, b.Start)).First(g => g.Start - g.End >= 8).End + 2;
            var ass = SubtitleDoc.Parse(AssHead + string.Concat(lines.Select(e => $"Dialogue: 0,{Ass(e.Start.TotalSeconds)},{Ass(e.End.TotalSeconds)},Default,,0,0,0,,{e.Text}\n")) +
                $"Dialogue: 0,{Ass(quiet)},{Ass(quiet + 3)},Sign,,0,0,0,,{{\\pos(960,80)}}SKY ACADEMY\n", ".ass");
            var film = Film(dir, "jpn", false, ("eng", ass, "English"));
            var plain = Beside(film, ".en.srt", ListenTests.Lines(talk, 9));
            var (r, log) = await Prepare(film, new SubtitleTools { Speech = new FakeSpeech(dir, new SpeechMap(talk, 1440)) }, new[] { "eng" }, original: "jpn");

            Assert.True(r.Complete, string.Join("\n", log));
            var en = Assert.Single(r.Tracks);
            Assert.True(en is { SourceIndex: null, Title: "English" });
            var made = Made(en);
            Assert.True(made.IsAss && made.StyleCount == 2, "the styles are gone");
            Assert.Contains(made.Events, e => e.Text == "{\\pos(960,80)}SKY ACADEMY");
            var dialogue = made.Events.Where(e => e.Plain.StartsWith("Line ")).ToList();
            Assert.True(dialogue.Count == talk.Count, $"{dialogue.Count} lines of dialogue for {talk.Count} said, {gone.Count} missing before\n" + string.Join("\n", log));
            InPlace(talk, Doc(dialogue)); // one line for each thing said: none missing, none twice
            Assert.Contains(log, l => l.StartsWith("  English subtitles: the file's own (in sync") && l.EndsWith(" lines from Film (2020).en.srt"));
            Assert.Equal(plain, Assert.Single(r.Sidecars).Path);
        }
    }

    // ---- #4: the file's own people's track against a result that is mostly the AI's ----

    [Fact]
    public async Task AFilesOwnPeoplesArabic_IsNotReplacedByASubtitleFileTheAiMostlyRedid()
    {
        var dir = TestEnv.NewDir("keep-own-ar");
        var talk = ListenTests.Talk(36);
        var gone = Alone(talk, 4);
        Assert.Equal(4, gone.Count);
        var ownAr = Doc(Arabic(ListenTests.Lines(talk, 24)).Events.Where((_, i) => !gone.Contains(i))); // the songs official subtitles leave out
        var film = Film(dir, "eng", false, ("eng", ListenTests.Lines(talk, 25), "English"), ("ara", ownAr, "Arabic"));
        var bazarr = Beside(film, ".ar.srt", Arabic(ListenTests.Lines(talk, 26)));
        using var fake = new FakeAi { Translate = t => "عربي " + t, Review = (_, _) => "machine" };
        var (r, log) = await Prepare(film, WithAi(dir, fake, new FakeSpeech(dir, new SpeechMap(talk, 1440))));

        Assert.True(r.Complete, string.Join("\n", log));
        Assert.True(r.Tracks.Single(t => t.Language == "ara") is { SourceIndex: not null, File: null, Title: "Arabic" });
        Assert.DoesNotContain(r.Tracks, t => t.Title.Contains("(AI)"));
        Assert.Equal(bazarr, Assert.Single(r.Sidecars).Path); // judged, and it lost: it goes with the file complete

        // The file's own can't be told (12 lines): still never replaced by the AI's; the file waits, the file beside it too.
        var film2 = Film(TestEnv.NewDir("keep-own-ar2"), "eng", false, ("eng", ListenTests.Lines(talk, 25), "English"),
            ("ara", Arabic(ListenTests.Lines(talk.Take(12), 24)), "Arabic"));
        Beside(film2, ".ar.srt", Arabic(ListenTests.Lines(talk, 26)));
        var (r2, log2) = await Prepare(film2, WithAi(dir, fake, new FakeSpeech(dir, new SpeechMap(talk, 1440))));
        Assert.False(r2.Complete, string.Join("\n", log2));
        Assert.True(r2.Tracks.Single(t => t.Language == "ara") is { SourceIndex: not null, Title: "Arabic" });
        Assert.DoesNotContain(r2.Tracks, t => t.Title.Contains("(AI)"));
    }

    // ---- #5: the next subtitle file when one isn't this film's, or the AI would mostly redo it ----

    [Fact]
    public async Task TwoSubtitleFiles_TheFirstsWordsArentWhatsSaid_TheOtherIsUsed()
    {
        var dir = TestEnv.NewDir("keep-next");
        var talk = ListenTests.Talk(40);
        var gone = Alone(talk, 6);
        Assert.Equal(6, gone.Count);
        var film = Film(dir, "eng", false);
        var good = Beside(film, ".en.srt", Doc(ListenTests.Lines(talk, 41).Events.Where((_, i) => !gone.Contains(i))));
        // Two lines missing, so it's picked first: another language's words on the right times.
        var bad = Beside(film, ".en.hi.srt", Doc(ListenTests.Lines(talk, 42).Events.Where((_, i) => !gone.Take(2).Contains(i))
            .Select(e => ListenTests.Line(e.Start.TotalSeconds, e.End.TotalSeconds, "Bonjour madame"))));
        var heard = Doc(talk.Select((s, i) => ListenTests.Line(s.Start, s.End, $"Line {i + 1} said")));
        var speech = new FakeSpeech(dir, new SpeechMap(talk, 1440), (heard, "eng"));
        using var fake = new FakeAi();
        var (r, log) = await Prepare(film, WithAi(dir, fake, speech), new[] { "eng" });

        Assert.True(r.Complete, string.Join("\n", log));
        var en = Assert.Single(r.Tracks);
        Assert.Equal("English", en.Title);
        InPlace(talk, Made(en));
        Assert.DoesNotContain(Made(en).Events, e => e.Text.Contains("Bonjour"));
        Assert.Contains("  Film (2020).en.hi.srt: not used, its words don't match what's said", log);
        Assert.Contains(log, l => l.StartsWith("  English subtitles: from Film (2020).en.srt ("));
        Assert.Equal(new[] { bad, good }.Order(), r.Sidecars.Select(s => s.Path).Order());
        Assert.Equal(1, speech.Transcribed);
    }

    [Fact]
    public async Task TwoArabicFiles_TheFirstMostlyRedone_TheSecondsPeoplesLinesGoIn()
    {
        // No Arabic of its own. The file with no holes is tried first, but the AI would redo all of it: set aside, and the
        // people's file next to it goes in. Both were judged: both go with the file complete.
        var dir = TestEnv.NewDir("keep-two-ar");
        var talk = ListenTests.Talk(36);
        var gone = Alone(talk, 4);
        Assert.Equal(4, gone.Count);
        var film = Film(dir, "eng", false, ("eng", ListenTests.Lines(talk, 25), "English"));
        var machine = Beside(film, ".ar.srt", Arabic(ListenTests.Lines(talk, 26), n => $"آلة {n}"));
        var people = Beside(film, ".ara.srt", Doc(Arabic(ListenTests.Lines(talk, 27)).Events.Where((_, i) => !gone.Contains(i))));
        using var fake = new FakeAi { Translate = t => "عربي " + t, Review = (_, ar) => ar.Contains("آلة") ? "machine" : "ok" };
        var (r, log) = await Prepare(film, WithAi(dir, fake, new FakeSpeech(dir, new SpeechMap(talk, 1440))));

        Assert.True(r.Complete, string.Join("\n", log));
        Assert.Contains("  Film (2020).ar.srt: set aside, most of its lines would be the AI's", log);
        Assert.Contains(log, l => l.StartsWith("  Arabic subtitles: from Film (2020).ara.srt ("));
        var ar = r.Tracks.Single(t => t.Language == "ara");
        Assert.Equal("Arabic", ar.Title);
        var lines = Made(ar).Events;
        Assert.True(lines.Count(e => Plain(e.Text).StartsWith("سطر ")) > talk.Count / 2, string.Join("\n", log));
        Assert.DoesNotContain(lines, e => e.Text.Contains("آلة"));
        Assert.Equal(new[] { machine, people }.Order(), r.Sidecars.Select(s => s.Path).Order());

        // Only a file the AI would mostly redo: that goes in, named for the AI (people's lines beat it wherever there are some).
        File.Delete(people);
        var (r2, log2) = await Prepare(film, WithAi(dir, fake, new FakeSpeech(dir, new SpeechMap(talk, 1440))));
        Assert.True(r2.Complete, string.Join("\n", log2));
        Assert.True(r2.Tracks.Single(t => t.Language == "ara") is { SourceIndex: null, Title: "Arabic (AI)" });
        Assert.Equal(machine, Assert.Single(r2.Sidecars).Path);
    }

    // ---- #9: the exact download for an own track the check calls another episode's ----

    [Fact]
    public async Task OnlyAnOwnTrackTheCheckCallsAnotherEpisodes_GetsTheExactDownload()
    {
        var dir = TestEnv.NewDir("keep-own-online");
        var talk = ListenTests.Talk(7);
        var served = Path.Combine(dir, "online.srt");
        ListenTests.Lines(talk, 21).Save(served);
        using var server = Served(lang => lang == "en" ? served : null);
        var online = new OpenSubtitles("k", "u", "p") { Base = server.Url };
        SubtitleTools Tools() => new() { Online = online, Speech = new FakeSpeech(dir, new SpeechMap(talk, 1440)) };
        int Downloads() { lock (server.Requests) return server.Requests.Count(q => q.Path.StartsWith("/download")); }
        var another = ListenTests.Lines(ListenTests.Talk(8), 19);

        // Another episode's: the download takes its place.
        var film = Film(TestEnv.NewDir("keep-own-online-film"), "eng", false, ("eng", another, "English"));
        var (r, log) = await Prepare(film, Tools(), new[] { "eng" });
        Assert.Contains(log, l => l.StartsWith("  English subtitles from OpenSubtitles: in sync"));
        lock (server.Requests) Assert.Contains(server.Requests, q => q.Path.StartsWith("/subtitles?") && q.Path.Contains("moviehash=" + OpenSubtitles.Hash(film)));
        Assert.True(r.Complete, string.Join("\n", log));
        var en = Assert.Single(r.Tracks);
        Assert.True(en is { SourceIndex: null, Title: "English", Default: true });
        Assert.Equal(talk.Count, Made(en).Events.Count);

        // The download another episode's too: the own track stays as it is, and the file isn't complete.
        ListenTests.Lines(ListenTests.Talk(9), 19).Save(served);
        var film2 = Film(TestEnv.NewDir("keep-own-online-wrong"), "eng", false, ("eng", another, "English"));
        var (r2, log2) = await Prepare(film2, Tools(), new[] { "eng" });
        Assert.False(r2.Complete, string.Join("\n", log2));
        Assert.Contains(log2, l => l.StartsWith("  English subtitles from OpenSubtitles: wrong episode?"));
        Assert.NotNull(Assert.Single(r2.Tracks).SourceIndex);

        // With Bazarr's Arabic beside it: checked against the download.
        ListenTests.Lines(talk, 21).Save(served);
        var film3 = Film(TestEnv.NewDir("keep-own-online-ar"), "eng", false, ("eng", another, "English"));
        Beside(film3, ".ar.srt", Arabic(ListenTests.Lines(talk, 43)));
        using var fake = new FakeAi { Review = (_, _) => "ok" };
        var (r3, log3) = await Prepare(film3, WithAi(dir, fake, new FakeSpeech(dir, new SpeechMap(talk, 1440)), online));
        Assert.Contains(fake.Systems, s => s.StartsWith("You check Arabic subtitles"));
        Assert.True(r3.Complete, string.Join("\n", log3));
        Assert.True(r3.Tracks.Single(t => t.Language == "ara") is { SourceIndex: null, Title: "Arabic" });

        // One the check can't tell about (12 lines) may be this very download, put in at an earlier press (that takes what it
        // can't tell about): it isn't fetched again at the next.
        ListenTests.Lines(talk.Take(12), 5).Save(served);
        var (r4, log4) = await Prepare(Film(TestEnv.NewDir("keep-own-online-1"), "eng", false), Tools(), new[] { "eng" });
        Assert.False(r4.Complete, string.Join("\n", log4));
        var put = Assert.Single(r4.Tracks);
        Assert.True(put is { SourceIndex: null, Title: "English" });
        int before = Downloads();
        var film5 = Film(TestEnv.NewDir("keep-own-online-2"), "eng", false, ("eng", Made(put), "English"));
        var (r5, log5) = await Prepare(film5, Tools(), new[] { "eng" });
        Assert.False(r5.Complete, string.Join("\n", log5));
        Assert.NotNull(Assert.Single(r5.Tracks).SourceIndex);
        Assert.Equal(before, Downloads());
    }
}
