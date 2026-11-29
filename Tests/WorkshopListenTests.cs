using Any2Hevc.Ai;
using Any2Hevc.Subs;
using Xunit;
using Xunit.Abstractions;

namespace Any2Hevc.Tests;

/// <summary>Voice detection and whisper as given: what it heard, and what it wrote down (null: nothing).</summary>
sealed class FakeSpeech : Speech
{
    readonly SpeechMap? _map;
    readonly (SubtitleDoc Doc, string Language)? _heard;
    public int Detected, Transcribed;

    public FakeSpeech(string dir, SpeechMap? map, (SubtitleDoc Doc, string Language)? heard = null) : base(dir, new AiHost(dir, _ => { }), _ => { }) =>
        (_map, _heard) = (map, heard);

    public override Task<SpeechMap?> DetectAsync(string video, int audioIndex, string work, CancellationToken ct)
    {
        Interlocked.Increment(ref Detected);
        return Task.FromResult(_map);
    }

    public override Task<(SubtitleDoc Doc, string Language)?> TranscribeAsync(string video, int audioIndex, string sourceLang, string work, bool nvidia, CancellationToken ct)
    {
        Interlocked.Increment(ref Transcribed);
        return Task.FromResult(_heard is { } h ? (h.Doc.Clone(), h.Language) : ((SubtitleDoc, string)?)null);
    }
}

/// <summary>
/// The subtitle workshop with speech to check against (the sweep, and new files with their AI): every track checked against
/// generated speech, the subtitle files next to the video used or not, Arabic pictures kept and moved, titles by who wrote
/// the lines, and complete only when all of it is trusted and checked. Generated cues only.
/// </summary>
[Collection("ffmpeg")]
public class WorkshopListenTests
{
    readonly ITestOutputHelper _out;
    public WorkshopListenTests(ITestOutputHelper o) { _out = o; TestEnv.Init(); }

    const char Rlm = '‏';

    /// <summary>People's Arabic lines at the lines' times, as the clean-up leaves them (a mark at both ends).</summary>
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

    /// <summary>
    /// A film in its own folder of a library: 2 s of picture, an audio track in <paramref name="audio"/>, and these subtitle
    /// tracks (lines anywhere: the workshop only reads them). Pictures (PGS) keep their own times.
    /// </summary>
    static string Film(string dir, string audio, bool ours, params (string Lang, object Track, string Title)[] subs)
    {
        var video = new MediaBuilder(dir).Seconds(2).SmallVideo().Audio("aac", 2, audio).Build($"base-{Guid.NewGuid():N}.mkv");
        var film = Path.Combine(dir, "lib", "Film (2020)", "Film (2020).mkv");
        Directory.CreateDirectory(Path.GetDirectoryName(film)!);
        var args = new List<string> { "-y", "-copyts", "-i", video };
        for (int i = 0; i < subs.Length; i++)
        {
            var f = Path.Combine(dir, $"in{i}" + (subs[i].Track is SubtitleDoc ? ".srt" : ".sup"));
            if (subs[i].Track is SubtitleDoc d) d.Save(f);
            else File.WriteAllBytes(f, (byte[])subs[i].Track);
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

    async Task<(SubtitleResult R, List<string> Log, Job Job)> Prepare(string film, SubtitleTools tools, string[]? wanted = null, string original = "eng",
        string? osHash = null)
    {
        wanted ??= new[] { "eng", "ara" };
        var m = await MediaInfo.ProbeAsync(film, default);
        var job = new Job
        {
            Path = film, Root = Path.GetDirectoryName(Path.GetDirectoryName(film))!, Media = m, OriginalLanguage = original, MayUseAi = true, OsHash = osHash,
        };
        var plan = TrackPlanner.Plan(m, original, new TrackRules { SubtitleLanguages = wanted, KeepSources = true });
        var log = new List<string>();
        var r = await new Workshop(tools, wanted, l => { lock (log) log.Add(l); _out.WriteLine(l); }, (_, _) => { }, _ => { })
            .PrepareAsync(job, plan, Path.Combine(TestEnv.NewDir("work"), "subs"), default);
        return (r, log, job);
    }

    static SubtitleDoc Made(SubOut t) => SubtitleDoc.Load(Assert.IsType<string>(t.File));
    static string Plain(string s) => s.Replace(Rlm.ToString(), "");

    // Every line within half a second of where it belongs (its utterance, a little before it).
    static void InPlace(List<Span> talk, SubtitleDoc d)
    {
        Assert.Equal(talk.Count, d.Events.Count);
        var off = talk.Zip(d.Events.OrderBy(e => e.Start), (s, e) => e.Start.TotalSeconds - (s.Start - 0.1)).ToList();
        Assert.True(off.All(o => Math.Abs(o) <= 0.5), $"{off.Count(o => Math.Abs(o) > 0.5)} lines off, worst {off.MaxBy(Math.Abs):0.00} s");
    }

    // Utterances with room on both sides (no other line reaches them) and long enough to be missed.
    static List<int> Alone(List<Span> talk, int count, int from = 20) =>
        Enumerable.Range(from, talk.Count - from - 1).Where(i => talk[i].End - talk[i].Start >= 2 && talk[i].Start - talk[i - 1].End >= 1.5 &&
            talk[i + 1].Start - talk[i].End >= 1.5).Where((_, k) => k % 3 == 0).Take(count).ToList();

    // A quiet stretch between scenes of 12-30 s.
    static double Quiet(List<Span> talk) => talk.Zip(talk.Skip(1), (a, b) => (a.End, b.Start)).First(g => g.Item2 - g.Item1 is >= 12 and <= 30).End;

    [Fact]
    public async Task OwnTracksInSync_AreCopiedAsTheyAre_AndTheFileIsComplete()
    {
        var dir = TestEnv.NewDir("listen-own");
        var talk = ListenTests.Talk(21);
        var film = Film(dir, "eng", false, ("eng", ListenTests.Lines(talk, 1), "English"), ("ara", Arabic(ListenTests.Lines(talk, 2)), "Arabic"),
            ("jpn", ListenTests.Lines(talk, 3), "Japanese"));
        var speech = new FakeSpeech(dir, new SpeechMap(talk, 1440));
        var (r, log, _) = await Prepare(film, new SubtitleTools { Speech = speech });

        Assert.True(r.Complete, string.Join("\n", log));
        Assert.Null(r.Note);
        // Copied byte for byte, the English on; the Japanese source goes now that both are checked.
        Assert.Equal(new[] { ("eng", true), ("ara", false) }, r.Tracks.Select(t => (t.Language, t.Default)));
        Assert.All(r.Tracks, t => Assert.True(t is { SourceIndex: not null, File: null, Offset: 0 }));
        Assert.Empty(r.Sidecars);
        Assert.Equal((1, 0), (speech.Detected, speech.Transcribed)); // nothing to fill: nothing written down
        Assert.Contains(log, l => l.StartsWith("  English subtitles: in sync"));
        Assert.Contains(log, l => l.StartsWith("  Arabic subtitles: in sync"));
    }

    [Fact]
    public async Task OwnTrackLate_IsRetimedIntoAMadeFile()
    {
        var dir = TestEnv.NewDir("listen-late");
        var talk = ListenTests.Talk(22);
        var film = Film(dir, "eng", false, ("eng", ListenTests.Lines(talk, 4, t => t + 3), "English"));
        var (r, log, _) = await Prepare(film, new SubtitleTools { Speech = new FakeSpeech(dir, new SpeechMap(talk, 1440)) }, new[] { "eng" });

        Assert.True(r.Complete, string.Join("\n", log));
        var en = Assert.Single(r.Tracks);
        Assert.True(en is { SourceIndex: null, Language: "eng", Title: "English", Default: true });
        InPlace(talk, Made(en));
        Assert.Contains(log, l => l.StartsWith("  English subtitles: fixed: -3."));
    }

    [Fact]
    public async Task Arabic_IsLinedUpWithTheCheckedEnglish_NotOnlyWithTheSpeech()
    {
        // A quarter second late all through: in sync for the speech (0.3 s), not beside the English it goes with (0.15 s).
        var dir = TestEnv.NewDir("listen-ref");
        var talk = ListenTests.Talk(38);
        var english = ListenTests.Lines(talk, 32);
        var film = Film(dir, "eng", false, ("eng", english, "English"), ("ara", Arabic(ListenTests.Lines(talk, 32, t => t + 0.25)), "Arabic"));
        var (r, log, _) = await Prepare(film, new SubtitleTools { Speech = new FakeSpeech(dir, new SpeechMap(talk, 1440)) });

        Assert.True(r.Complete, string.Join("\n", log));
        Assert.True(r.Tracks.Single(t => t.Language == "eng") is { SourceIndex: not null });
        var ar = r.Tracks.Single(t => t.Language == "ara");
        Assert.True(ar is { SourceIndex: null, Title: "Arabic" });
        var off = english.Events.Zip(Made(ar).Events.OrderBy(e => e.Start), (e, a) => (a.Start - e.Start).TotalSeconds).ToList();
        Assert.Equal(english.Events.Count, off.Count);
        Assert.All(off, o => Assert.InRange(o, -0.03, 0.03));
    }

    [Fact]
    public async Task Arabic_TheCheckedEnglishCantJudge_IsCheckedAgainstTheSpeech()
    {
        // People talk in the first 24 minutes of two hours. The English has their first eight (too little of the film to judge
        // another track by: it can't tell), the Arabic their last nine, five minutes and more away (out of the search's reach).
        var dir = TestEnv.NewDir("listen-ref-short");
        var talk = ListenTests.Talk(39);
        var film = Film(dir, "eng", false, ("eng", ListenTests.Lines(talk.Where(s => s.Start < 500), 33), "English"),
            ("ara", Arabic(ListenTests.Lines(talk.Where(s => s.Start > 900), 34)), "Arabic"));
        var (r, log, _) = await Prepare(film, new SubtitleTools { Speech = new FakeSpeech(dir, new SpeechMap(talk, 7200)) });

        Assert.True(r.Complete, string.Join("\n", log));
        Assert.All(r.Tracks, t => Assert.NotNull(t.SourceIndex)); // both in sync: copied as they are
        Assert.Contains(log, l => l.StartsWith("  Arabic subtitles: in sync"));
    }

    [Fact]
    public async Task OwnTrackThatCantBeTold_IsKept_AndTheFileIsNotComplete()
    {
        var dir = TestEnv.NewDir("listen-canttell");
        var talk = ListenTests.Talk(23);
        var film = Film(dir, "eng", false, ("eng", ListenTests.Lines(talk.Take(10), 5), "English"), ("jpn", ListenTests.Lines(talk, 3), "Japanese"));
        var (r, _, _) = await Prepare(film, new SubtitleTools { Speech = new FakeSpeech(dir, new SpeechMap(talk, 1440)) }, new[] { "eng" });

        Assert.False(r.Complete);
        Assert.Equal("can't tell whether the English subtitles match the speech", r.Note);
        // Kept as it is, and so is the Japanese it could still be made from: sources go only with the file complete.
        Assert.Equal(new[] { ("eng", SubtitleRole.Full), ("jpn", SubtitleRole.Source) }, r.Tracks.Select(t => (t.Language, t.Role)));
        Assert.All(r.Tracks, t => Assert.NotNull(t.SourceIndex));
        Assert.Empty(r.Missing);
    }

    [Fact]
    public async Task NoSpeechHeard_KeepsEverything_AndSaysWhy()
    {
        // The voice detection couldn't run: nothing judged, nothing next to the video used or deleted.
        var dir = TestEnv.NewDir("listen-deaf");
        var talk = ListenTests.Talk(24);
        var film = Film(dir, "eng", false, ("eng", ListenTests.Lines(talk, 6), "English"));
        Beside(film, ".en.srt", ListenTests.Lines(talk, 7));
        var (r, _, _) = await Prepare(film, new SubtitleTools { Speech = new FakeSpeech(dir, null) }, new[] { "eng" });

        Assert.False(r.Complete);
        Assert.Equal("couldn't listen to the speech", r.Note);
        Assert.True(Assert.Single(r.Tracks) is { SourceIndex: not null });
        Assert.Single(r.Sidecars); // judged (can't tell): it stays until a try that can
    }

    [Fact]
    public async Task ASubtitleFileWithTheLinesTheOwnTrackMisses_TakesItsPlace()
    {
        var dir = TestEnv.NewDir("listen-better");
        var talk = ListenTests.Talk(25);
        var half = ListenTests.Lines(talk, 8);
        half.Events.RemoveAll(e => half.Events.IndexOf(e) % 2 == 1);
        var film = Film(dir, "eng", false, ("eng", half, "English"));
        var bazarr = Beside(film, ".en.srt", ListenTests.Lines(talk, 9));
        var speech = new FakeSpeech(dir, new SpeechMap(talk, 1440));
        var (r, log, _) = await Prepare(film, new SubtitleTools { Speech = speech }, new[] { "eng" });

        Assert.True(r.Complete, string.Join("\n", log));
        Assert.Equal(bazarr, Assert.Single(r.Sidecars).Path);
        var en = Assert.Single(r.Tracks);
        Assert.True(en is { SourceIndex: null, Title: "English", HearingImpaired: false });
        InPlace(talk, Made(en));
        Assert.Equal(0, speech.Transcribed);
        Assert.Contains(log, l => l.StartsWith("  English subtitles: from Film (2020).en.srt (in sync"));
    }

    [Fact]
    public async Task ASubtitleFileIsFilledFromWhatsSaid_AndLosesTheLinesNobodySaid()
    {
        var dir = TestEnv.NewDir("listen-fill");
        var talk = ListenTests.Talk(26);
        var gone = Alone(talk, 3);
        Assert.Equal(3, gone.Count);
        var lines = ListenTests.Lines(talk, 10);
        var file = Doc(lines.Events.Where((_, i) => !gone.Contains(i)).Concat(
            new[] { 3.0, 5.5, 8.0 }.Select(d => ListenTests.Line(Quiet(talk) + d, Quiet(talk) + d + 2, $"Line nobody says {d}"))));
        var heard = Doc(talk.Select((s, i) => ListenTests.Line(s.Start, s.End, $"Line {i + 1} said")));
        var film = Film(dir, "eng", false);
        Beside(film, ".en.srt", file);
        var speech = new FakeSpeech(dir, new SpeechMap(talk, 1440), (heard, "eng"));
        var (r, log, _) = await Prepare(film, new SubtitleTools { Speech = speech }, new[] { "eng" });

        Assert.True(r.Complete, string.Join("\n", log));
        var en = Assert.Single(r.Tracks);
        Assert.Equal("English", en.Title); // people wrote most of its lines
        var doc = Made(en);
        InPlace(talk, doc);
        Assert.Equal(gone.Select(i => $"Line {i + 1} said"), doc.Events.Where(e => e.Text.EndsWith(" said")).Select(e => e.Text));
        Assert.DoesNotContain(doc.Events, e => e.Text.Contains("nobody"));
        Assert.Equal(1, speech.Transcribed);
        Assert.Contains(log, l => l.Contains("; 3 lines from speech)"));
    }

    [Fact]
    public async Task ASubtitleFileWhoseWordsArentWhatsSaid_IsNotUsed()
    {
        // The track in the file misses a third of its lines, so the subtitle file next to it (two missing) would win: but its
        // words have nothing in common with what's said.
        var dir = TestEnv.NewDir("listen-words");
        var talk = ListenTests.Talk(27);
        var gone = Alone(talk, 2);
        Assert.Equal(2, gone.Count);
        var own = ListenTests.Lines(talk, 12);
        var film = Film(dir, "eng", false, ("eng", Doc(own.Events.Where((_, i) => i % 3 != 0)), "English"));
        var bazarr = Beside(film, ".en.srt", Doc(ListenTests.Lines(talk, 11).Events.Where((_, i) => !gone.Contains(i))
            .Select(e => ListenTests.Line(e.Start.TotalSeconds, e.End.TotalSeconds, "Bonjour madame"))));
        var heard = Doc(talk.Select((s, i) => ListenTests.Line(s.Start, s.End, $"Something else {i}")));
        var speech = new FakeSpeech(dir, new SpeechMap(talk, 1440), (heard, "eng"));
        var (r, log, _) = await Prepare(film, new SubtitleTools { Speech = speech }, new[] { "eng" });

        Assert.True(r.Complete, string.Join("\n", log));
        Assert.True(Assert.Single(r.Tracks) is { SourceIndex: not null }); // the file's own stays as it is
        Assert.Equal(bazarr, Assert.Single(r.Sidecars).Path); // judged: it goes with the file complete
        Assert.Equal(1, speech.Transcribed);
        Assert.Contains("  Film (2020).en.srt: not used, its words don't match what's said", log);
    }

    [Fact]
    public async Task PeoplesArabic_IsCheckedLineByLine_AndOnlyItsWrongLinesAreRedone()
    {
        var dir = TestEnv.NewDir("listen-review");
        var talk = ListenTests.Talk(28);
        var english = ListenTests.Lines(talk, 13);
        var ids = Alone(talk, 4);
        int wrong = ids[0], machine = ids[1], noArabic = ids[2], noEnglish = ids[3];
        english.Events.RemoveAt(noEnglish); // said, but the English left it out
        var arabic = Arabic(ListenTests.Lines(talk, 14), n => n - 1 == wrong ? "خطأ هنا" : n - 1 == machine ? "آلة هنا" : $"سطر {n}");
        arabic.Events.RemoveAt(noArabic);
        double q = Quiet(talk);
        arabic.Events.Add(ListenTests.Line(q + 4, q + 6, Rlm + "ترجمة فريق النجوم" + Rlm)); // nothing said there, and no English: a credit
        var film = Film(dir, "eng", false, ("eng", english, "English"));
        var bazarr = Beside(film, ".ar.srt", Doc(arabic.Events));
        using var fake = new FakeAi
        {
            Translate = t => "عربي " + t,
            Review = (en, ar) => ar.Contains("خطأ") ? "wrong" : ar.Contains("آلة") ? "machine" : "ok",
        };
        var tools = new SubtitleTools { Ai = new AiClient(fake.Url, "k"), Glossaries = new Glossaries(Path.Combine(dir, "g")), Speech = new FakeSpeech(dir, new SpeechMap(talk, 1440)) };
        var (r, log, _) = await Prepare(film, tools);

        Assert.True(r.Complete, string.Join("\n", log));
        Assert.Equal(bazarr, Assert.Single(r.Sidecars).Path);
        var ar = r.Tracks.Single(t => t.Language == "ara");
        Assert.True(ar is { SourceIndex: null, Title: "Arabic" }); // people wrote most of it
        var lines = Made(ar).Events.ToDictionary(e => e.Start, e => Plain(e.Text));
        string At(int i) => lines[arabic.Events.Single(e => Plain(e.Text) == $"سطر {i + 1}").Start];
        Assert.Equal($"عربي Line {wrong + 1}", lines[arabic.Events.First(e => e.Text.Contains("خطأ")).Start]);
        Assert.Equal($"عربي Line {machine + 1}", lines[arabic.Events.First(e => e.Text.Contains("آلة")).Start]);
        Assert.Equal($"عربي Line {noArabic + 1}", lines[english.Events.Single(e => e.Text == $"Line {noArabic + 1}").Start]); // the English's time
        Assert.Equal($"سطر {noEnglish + 1}", At(noEnglish)); // people's, over speech the English left out
        Assert.Equal($"سطر {wrong + 3}", At(wrong + 2));
        Assert.DoesNotContain(lines.Values, l => l.Contains("النجوم"));
        Assert.Equal(talk.Count, lines.Count);
        // Asked: only the pairs, then only the lines to redo, with people's before them.
        Assert.Contains(fake.Users, u => u.Contains($"EN: Line {wrong + 1}\n   AR: {Rlm}خطأ هنا{Rlm}"));
        Assert.Contains(log, l => l.Contains("translated 3 lines English -> Arabic"));
        Assert.Contains(fake.Users, u => u.Contains($". Line {wrong + 1}") && u.Contains($"Line {wrong} => {Rlm}سطر {wrong}{Rlm}"));
    }

    [Fact]
    public async Task PeoplesArabic_ThatCantBeCheckedNow_WaitsBesideTheVideo()
    {
        var dir = TestEnv.NewDir("listen-review-fail");
        var talk = ListenTests.Talk(29);
        var film = Film(dir, "eng", false, ("eng", ListenTests.Lines(talk, 15), "English"));
        var bazarr = Beside(film, ".ar.srt", Arabic(ListenTests.Lines(talk, 16)));
        using var fake = new FakeAi { Answer = (kind, _, _) => kind == "review" ? "{}" : null };
        var tools = new SubtitleTools { Ai = new AiClient(fake.Url, "k"), Glossaries = new Glossaries(Path.Combine(dir, "g")), Speech = new FakeSpeech(dir, new SpeechMap(talk, 1440)) };
        var (r, log, _) = await Prepare(film, tools);

        Assert.False(r.Complete);
        Assert.Equal("couldn't check the Arabic subtitle file's lines", r.Note);
        Assert.Equal(bazarr, Assert.Single(r.Sidecars).Path); // judged; kept while the file isn't complete
        Assert.Equal(new[] { "ara" }, r.Missing); // nothing made over people's lines meanwhile
        Assert.DoesNotContain(fake.Systems, s => s.Contains("into Arabic"));
        _ = log;

        // Without the AI: the same wait, and the AI isn't needed to say so.
        var (r2, _, _) = await Prepare(film, new SubtitleTools { Speech = new FakeSpeech(dir, new SpeechMap(talk, 1440)) });
        Assert.Equal("the Arabic subtitle file waits for the AI to check it", r2.Note);

        // The AI unsure of the lines it redid: the same wait.
        var wrong = Arabic(ListenTests.Lines(talk, 16), n => n == 30 ? "خطأ هنا" : $"سطر {n}");
        var film3 = Film(TestEnv.NewDir("listen-review-unsure"), "eng", false, ("eng", ListenTests.Lines(talk, 15), "English"));
        Beside(film3, ".ar.srt", wrong);
        using var unsure = new FakeAi { Confidence = 0.5, Review = (_, ar) => ar.Contains("خطأ") ? "wrong" : "ok" };
        var (r3, _, _) = await Prepare(film3, new SubtitleTools
        {
            Ai = new AiClient(unsure.Url, "k"), Glossaries = new Glossaries(Path.Combine(dir, "g3")), Speech = new FakeSpeech(dir, new SpeechMap(talk, 1440)),
        });
        Assert.False(r3.Complete);
        Assert.StartsWith("not sure of the Arabic translation (", r3.Note);
        Assert.Equal(new[] { "ara" }, r3.Missing);
    }

    [Fact]
    public async Task PeoplesArabicWaiting_KeepsTheFilesOwnArabic_AndTheFileIsNotComplete()
    {
        // The file's own Arabic misses half its lines: the subtitle file next to it would win, but can't be checked now.
        var dir = TestEnv.NewDir("listen-review-own");
        var talk = ListenTests.Talk(34);
        var half = Arabic(ListenTests.Lines(talk, 24));
        half.Events.RemoveAll(e => half.Events.IndexOf(e) % 2 == 1);
        var film = Film(dir, "eng", false, ("eng", ListenTests.Lines(talk, 25), "English"), ("ara", half, "Arabic"));
        Beside(film, ".ar.srt", Arabic(ListenTests.Lines(talk, 26)));
        using var fake = new FakeAi { Answer = (kind, _, _) => kind == "review" ? "{}" : null };
        var tools = new SubtitleTools { Ai = new AiClient(fake.Url, "k"), Glossaries = new Glossaries(Path.Combine(dir, "g")), Speech = new FakeSpeech(dir, new SpeechMap(talk, 1440)) };
        var (r, log, _) = await Prepare(film, tools);

        Assert.False(r.Complete, string.Join("\n", log));
        Assert.Equal("couldn't check the Arabic subtitle file's lines", r.Note);
        Assert.All(r.Tracks, t => Assert.True(t is { SourceIndex: not null, File: null })); // both copied as they are
        Assert.Equal(new[] { "eng", "ara" }, r.Tracks.Select(t => t.Language));
        Assert.Single(r.Sidecars);

        // The AI's own Arabic, another episode's: not made again over people's lines waiting beside the video either.
        var film2 = Film(TestEnv.NewDir("listen-review-own2"), "eng", false, ("eng", ListenTests.Lines(talk, 25), "English"),
            ("ara", Arabic(ListenTests.Lines(ListenTests.Talk(37), 24)), "Arabic (AI)"));
        Beside(film2, ".ar.srt", Arabic(ListenTests.Lines(talk, 26)));
        var (r2, log2, _) = await Prepare(film2, tools);
        Assert.False(r2.Complete, string.Join("\n", log2));
        Assert.Equal("couldn't check the Arabic subtitle file's lines", r2.Note);
        Assert.True(r2.Tracks.Single(t => t.Language == "ara") is { SourceIndex: not null, Title: "Arabic (AI)" });
        Assert.DoesNotContain(fake.Systems, s => s.Contains("into Arabic"));
    }

    [Fact]
    public async Task PeoplesArabic_WaitsForAnEnglishThatsChecked()
    {
        // The English can't be told against the speech: lined up with it, every people's line could look wrong.
        var dir = TestEnv.NewDir("listen-review-unchecked");
        var talk = ListenTests.Talk(35);
        var film = Film(dir, "eng", false, ("eng", ListenTests.Lines(talk.Take(10), 27), "English"));
        Beside(film, ".ar.srt", Arabic(ListenTests.Lines(talk, 28)));
        using var fake = new FakeAi { Translate = t => "عربي " + t };
        var tools = new SubtitleTools { Ai = new AiClient(fake.Url, "k"), Glossaries = new Glossaries(Path.Combine(dir, "g")), Speech = new FakeSpeech(dir, new SpeechMap(talk, 1440)) };
        var (r, log, _) = await Prepare(film, tools);

        Assert.False(r.Complete, string.Join("\n", log));
        Assert.Equal("can't tell whether the English subtitles match the speech", r.Note);
        Assert.Equal(new[] { "ara" }, r.Missing);
        Assert.Single(r.Sidecars);
        Assert.Empty(fake.Systems); // neither checked against that English nor made from it
    }

    [Fact]
    public async Task AnotherEpisodesSubtitleFile_IsNotUsed_TheArabicIsMade_AndTheFileGoes()
    {
        var dir = TestEnv.NewDir("listen-wrong");
        var talk = ListenTests.Talk(7);
        var film = Film(dir, "eng", false, ("eng", ListenTests.Lines(talk, 17), "English"));
        var bazarr = Beside(film, ".ar.srt", Arabic(ListenTests.Lines(ListenTests.Talk(8), 18)));
        using var fake = new FakeAi { Translate = t => "عربي " + t };
        var tools = new SubtitleTools { Ai = new AiClient(fake.Url, "k"), Glossaries = new Glossaries(Path.Combine(dir, "g")), Speech = new FakeSpeech(dir, new SpeechMap(talk, 1440)) };
        var (r, log, _) = await Prepare(film, tools);

        Assert.True(r.Complete, string.Join("\n", log));
        Assert.Equal(bazarr, Assert.Single(r.Sidecars).Path);
        var ar = r.Tracks.Single(t => t.Language == "ara");
        Assert.Equal("Arabic (AI)", ar.Title);
        Assert.StartsWith("عربي Line ", Plain(Made(ar).Events[0].Text));
        Assert.Contains(log, l => l.StartsWith("  Film (2020).ar.srt: wrong episode?"));
        Assert.DoesNotContain(fake.Systems, s => s.StartsWith("You check Arabic subtitles"));
    }

    [Fact]
    public async Task AnotherEpisodesTrack_IsKept_AndStillTranslated_ButNotComplete()
    {
        // The check can be wrong (real anime scores like another episode now and then): the track stays and the Arabic is
        // made from it, only as checked as it is. The file is tried again at every sweep.
        var dir = TestEnv.NewDir("listen-wrong-source");
        var talk = ListenTests.Talk(7);
        var film = Film(dir, "eng", false, ("eng", ListenTests.Lines(ListenTests.Talk(8), 19), "English"));
        using var fake = new FakeAi { Translate = t => "عربي " + t };
        var tools = new SubtitleTools { Ai = new AiClient(fake.Url, "k"), Glossaries = new Glossaries(Path.Combine(dir, "g")), Speech = new FakeSpeech(dir, new SpeechMap(talk, 1440)) };
        var (r, log, _) = await Prepare(film, tools);

        Assert.False(r.Complete, string.Join("\n", log));
        Assert.Equal("the English subtitles don't match the speech", r.Note);
        Assert.True(r.Tracks[0] is { Language: "eng", SourceIndex: not null, Default: true }); // kept as it is
        Assert.True(r.Tracks[1] is { Language: "ara", SourceIndex: null, Title: "Arabic (AI)" });
        Assert.StartsWith("عربي Line ", Plain(Made(r.Tracks[1]).Events[0].Text));
        Assert.Empty(r.Missing);
    }

    [Fact]
    public async Task TheAisOwnArabicThatDoesntMatchTheCheckedEnglish_IsMadeAgain_PeoplesIsKept()
    {
        var dir = TestEnv.NewDir("listen-remake");
        var talk = ListenTests.Talk(7);
        var otherEpisode = Arabic(ListenTests.Lines(ListenTests.Talk(8), 31));
        var film = Film(dir, "eng", false, ("eng", ListenTests.Lines(talk, 30), "English"), ("ara", otherEpisode, "Arabic (AI)"));
        using var fake = new FakeAi { Translate = t => "عربي " + t };
        var tools = new SubtitleTools { Ai = new AiClient(fake.Url, "k"), Glossaries = new Glossaries(Path.Combine(dir, "g")), Speech = new FakeSpeech(dir, new SpeechMap(talk, 1440)) };
        var (r, log, _) = await Prepare(film, tools);

        Assert.True(r.Complete, string.Join("\n", log));
        var ar = r.Tracks.Single(t => t.Language == "ara");
        Assert.True(ar is { SourceIndex: null, Title: "Arabic (AI)" });
        Assert.StartsWith("عربي Line ", Plain(Made(ar).Events[0].Text));
        Assert.Contains(log, l => l.StartsWith("  Arabic subtitles (the AI's): ") && l.EndsWith(", made again"));

        // People's Arabic the check doesn't match: kept as it is, never replaced by the AI's.
        var film2 = Film(TestEnv.NewDir("listen-remake2"), "eng", false, ("eng", ListenTests.Lines(talk, 30), "English"), ("ara", otherEpisode, "Arabic"));
        var (r2, log2, _) = await Prepare(film2, tools);
        Assert.False(r2.Complete, string.Join("\n", log2));
        Assert.True(r2.Tracks.Single(t => t.Language == "ara") is { SourceIndex: not null, Title: "Arabic" });
        Assert.Contains("the Arabic subtitles", r2.Note);
    }

    [Fact]
    public async Task ArabicPictures_StayBehindATextArabic_MovedAsAWhole()
    {
        var dir = TestEnv.NewDir("listen-pictures");
        var talk = ListenTests.Talk(30);
        // Official Arabic pictures, 2 s late all through.
        var pictures = PgsWriter.Write(1920, 1080, talk.Select(s => (s.Start + 1.9, s.End + 2.2, 900, 950, 24, 8)).ToArray());
        var film = Film(dir, "eng", false, ("eng", ListenTests.Lines(talk, 20), "English"), ("ara", pictures, ""));
        using var fake = new FakeAi { Translate = t => "عربي " + t };
        var tools = new SubtitleTools { Ai = new AiClient(fake.Url, "k"), Glossaries = new Glossaries(Path.Combine(dir, "g")), Speech = new FakeSpeech(dir, new SpeechMap(talk, 1440)) };
        var (r, log, _) = await Prepare(film, tools);

        Assert.True(r.Complete, string.Join("\n", log));
        Assert.Equal(new[] { "eng", "ara", "ara" }, r.Tracks.Select(t => t.Language));
        Assert.True(r.Tracks[0] is { SourceIndex: not null, Default: true });
        Assert.True(r.Tracks[1] is { SourceIndex: null, Title: "Arabic (AI)" }); // ahead of the pictures: players take it first
        Assert.True(r.Tracks[2] is { SourceIndex: not null, File: null, Title: "Arabic" });
        Assert.InRange(r.Tracks[2].Offset, -2.3, -1.7);
        Assert.Contains(log, l => l.StartsWith("  Arabic picture subtitles: fixed: "));
        Assert.DoesNotContain(fake.Systems, s => s.Contains("read subtitle images")); // never read: the AI misreads Arabic letters

        // One picture before the speech (a title card): moved by as much, it would come before the start. Kept where it is.
        var early = PgsWriter.Write(1920, 1080, talk.Select(s => (s.Start + 1.9, s.End + 2.2, 900, 950, 24, 8)).Prepend((0.5, 1.5, 900, 950, 24, 8)).ToArray());
        var film2 = Film(TestEnv.NewDir("listen-pictures2"), "eng", false, ("eng", ListenTests.Lines(talk, 20), "English"), ("ara", early, ""));
        var (r2, log2, _) = await Prepare(film2, tools);
        Assert.Equal(0, r2.Tracks.Single(t => t.SourceIndex is not null && t.Language == "ara").Offset);
        Assert.Contains(log2, l => l.Contains("kept as they are: moved, the first would come before the start"));
    }

    [Fact]
    public async Task ExactDownload_IsLookedForByTheOriginalsHash_AndChecked()
    {
        var dir = TestEnv.NewDir("listen-online");
        var talk = ListenTests.Talk(31);
        var served = Path.Combine(dir, "online.srt");
        ListenTests.Lines(talk, 21).Save(served);
        using var server = new FakeServer((req, _) => req.Url!.AbsolutePath switch
        {
            "/login" => (200, "{\"token\":\"t\"}", "application/json"),
            "/subtitles" => (200, "{\"data\":[{\"attributes\":{\"files\":[{\"file_id\":7}],\"language\":\"en\",\"moviehash_match\":true}}]}", "application/json"),
            "/download" => (200, $"{{\"link\":\"{req.Url!.GetLeftPart(UriPartial.Authority)}/file/7\"}}", "application/json"),
            "/file/7" => (200, File.ReadAllText(served), "text/plain"),
            _ => (404, "", "text/plain"),
        });
        var online = new OpenSubtitles("k", "u", "p") { Base = server.Url };
        var film = Film(dir, "eng", false);
        var (r, log, _) = await Prepare(film, new SubtitleTools { Online = online, Speech = new FakeSpeech(dir, new SpeechMap(talk, 1440)) }, new[] { "eng" });

        Assert.True(r.Complete, string.Join("\n", log));
        Assert.True(Assert.Single(r.Tracks) is { Title: "English", SourceIndex: null });
        lock (server.Requests) Assert.Contains(server.Requests, q => q.Path.StartsWith("/subtitles?") && q.Path.Contains("moviehash=" + OpenSubtitles.Hash(film)));
        Assert.Contains(log, l => l.StartsWith("  English subtitles from OpenSubtitles: in sync"));

        // One we converted: its own hash never matches. Its original's from the record, else no lookup at all.
        var ours = Film(TestEnv.NewDir("listen-online-ours"), "eng", true);
        lock (server.Requests) server.Requests.Clear();
        await Prepare(ours, new SubtitleTools { Online = online, Speech = new FakeSpeech(dir, new SpeechMap(talk, 1440)) }, new[] { "eng" });
        lock (server.Requests) Assert.DoesNotContain(server.Requests, q => q.Path.StartsWith("/subtitles"));
        await Prepare(ours, new SubtitleTools { Online = online, Speech = new FakeSpeech(dir, new SpeechMap(talk, 1440)) }, new[] { "eng" }, osHash: "0123456789abcdef");
        lock (server.Requests) Assert.Contains(server.Requests, q => q.Path.Contains("moviehash=0123456789abcdef"));

        // A match by hash that's another episode's lines (a mislabelled upload): not used.
        ListenTests.Lines(ListenTests.Talk(8), 19).Save(served);
        var (r4, log4, _) = await Prepare(Film(TestEnv.NewDir("listen-online-wrong"), "eng", false),
            new SubtitleTools { Online = online, Speech = new FakeSpeech(dir, new SpeechMap(ListenTests.Talk(7), 1440)) }, new[] { "eng" });
        Assert.False(r4.Complete);
        Assert.Empty(r4.Tracks);
        Assert.Equal("no English subtitles (the AI wasn't there to make them)", r4.Note);
        Assert.Contains(log4, l => l.StartsWith("  English subtitles from OpenSubtitles: wrong episode?"));
    }

    [Fact]
    public async Task NoSubtitlesAtAll_EnglishFromWhatsSaid_IsTitledSo()
    {
        var dir = TestEnv.NewDir("listen-heard");
        var talk = ListenTests.Talk(32);
        var heard = Doc(talk.Select((s, i) => ListenTests.Line(s.Start, s.End, $"Heard line {i + 1}")));
        using var fake = new FakeAi { Translate = t => "عربي " + t };
        var tools = new SubtitleTools
        {
            Ai = new AiClient(fake.Url, "k"), Glossaries = new Glossaries(Path.Combine(dir, "g")), Speech = new FakeSpeech(dir, new SpeechMap(talk, 1440), (heard, "eng")),
        };
        var (r, log, _) = await Prepare(Film(dir, "eng", false), tools);

        Assert.True(r.Complete, string.Join("\n", log));
        Assert.Equal(new[] { "English (from speech)", "Arabic (AI)" }, r.Tracks.Select(t => t.Title));
        Assert.True(r.Tracks[0].Default);
    }

    [Fact]
    public async Task TheBacklogsConversions_TakeTodaysPath()
    {
        // No speech to check against (the backlog): nothing judged, nothing next to the video looked at, never complete.
        var dir = TestEnv.NewDir("listen-none");
        var talk = ListenTests.Talk(33);
        var film = Film(dir, "eng", false, ("eng", ListenTests.Lines(talk, 22), "English"));
        Beside(film, ".ar.srt", Arabic(ListenTests.Lines(talk, 23)));
        var (r, log, _) = await Prepare(film, new SubtitleTools());
        Assert.False(r.Complete);
        Assert.Null(r.Note);
        Assert.Empty(r.Sidecars);
        Assert.Equal(new[] { "ara" }, r.Missing);
        Assert.DoesNotContain(log, l => l.Contains("in sync"));
    }

    // ---- the transcoder around it ----

    static MediaBuilder Hevc(string dir) => new MediaBuilder(dir).Seconds(6)
        .Video("testsrc2=s=320x240:r=25", "libx265", "-pix_fmt", "yuv420p10le", "-preset", "ultrafast", "-x265-params", "log-level=error");

    [Fact]
    public async Task APictureTrackMovedAsAWhole_IsRemuxedThere_AndCheckedThere()
    {
        // Our earlier conversion, with official Arabic pictures half a second late: moved by a reader of their own, and the
        // check holds the new file's pictures to their new times.
        var dir = TestEnv.NewDir("listen-moved");
        var clip = Hevc(dir).Audio("aac", 2, "eng").Srt("eng", "English").Meta(MediaInfo.OurTag, $"x265 24, rules {Transcoder.RulesVersion}, v2.0.0").Build("clip.mkv");
        var sup = Path.Combine(dir, "ar.sup");
        File.WriteAllBytes(sup, PgsWriter.Write(1920, 1080, (1.0, 2.0, 900, 950, 24, 8), (3.0, 4.0, 900, 950, 24, 8)));
        var film = Path.Combine(dir, "lib", "Movie (2020)", "Movie (2020).mkv");
        Directory.CreateDirectory(Path.GetDirectoryName(film)!);
        MediaBuilder.Run(new[] { "-y", "-copyts", "-i", clip, "-i", sup, "-map", "0", "-map", "1", "-c", "copy", "-metadata:s:s:1", "language=ara",
            "-metadata:s:s:1", "title=Arabic", film }); // its own title: only the move is a change
        var s = TestEnv.FastSettings(Path.Combine(dir, "lib"));
        var m = await MediaInfo.ProbeAsync(film, default);
        Assert.True(m.EncodedByUs);
        var progress = new List<string>();
        Transcoder.TestSubtitles.Value = (job, plan) =>
        {
            var r = new SubtitleResult { Complete = true };
            r.Tracks.AddRange(plan.Subtitles.Select(p => SubOut.From(p) with { Offset = p.Language == "ara" ? -0.5 : 0 }));
            return r;
        };
        var job = new Job { Path = film, Root = s.Folders[0], Media = m, OriginalLanguage = "eng", SubtitlesOnly = true, Sweep = true, MayUseAi = true };
        await new Transcoder(s, EncoderKind.X265, _out.WriteLine, (text, _) => { lock (progress) progress.Add(text); }).ProcessAsync(job, default);

        Assert.Equal(JobState.Done, job.State);
        Assert.Contains(progress, p => p.StartsWith("Adding the subtitles")); // not "nothing to change"
        var back = Path.Combine(dir, "back.sup");
        MediaBuilder.Run(new[] { "-y", "-copyts", "-i", film, "-map", "0:s:1", "-c", "copy", "-f", "sup", back });
        var pics = Pgs.Read(File.ReadAllBytes(back));
        var o = await MediaInfo.ProbeAsync(film, default);
        Assert.Equal(new[] { 0.5, 2.5 }, pics.Select(p => Math.Round(p.Start.TotalSeconds - o.VideoStart, 3)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WithSpeechToCheckAgainst_OtherLanguagesStay_ForTheWorkshopToDrop(bool sweep)
    {
        // A conversion, or a sweep of one converted before: the Japanese stays as material until the workshop says the
        // file is complete (with speech to check against; without, as before, it goes with nothing missing).
        foreach (bool speech in new[] { false, true })
        {
            var dir = TestEnv.NewDir("listen-keep");
            var b = (sweep ? Hevc(dir) : new MediaBuilder(dir).Seconds(2).SmallVideo()).Audio("aac", 2, "eng").Srt("eng", "English").Srt("ara", "Arabic").Srt("jpn", "Japanese");
            if (sweep) b.Meta(MediaInfo.OurTag, $"x265 24, rules {Transcoder.RulesVersion}, v2.0.0");
            var film = b.Build("lib/Movie (2020)/Movie (2020).mkv");
            var s = TestEnv.FastSettings(Path.Combine(dir, "lib"));
            TrackPlan? seen = null;
            Transcoder.TestSubtitles.Value = (_, plan) =>
            {
                seen = plan;
                var r = new SubtitleResult { Complete = true };
                r.Tracks.AddRange(plan.Subtitles.Where(p => p.Role != SubtitleRole.Source).Select(SubOut.From));
                return r;
            };
            var job = new Job { Path = film, Root = s.Folders[0], Media = await MediaInfo.ProbeAsync(film, default), OriginalLanguage = "eng", SubtitlesOnly = sweep, Sweep = sweep };
            await new Transcoder(s, EncoderKind.X265, _out.WriteLine, (_, _) => { }) { SubTools = speech ? new SubtitleTools { Speech = new FakeSpeech(dir, null) } : null }
                .ProcessAsync(job, default);
            Assert.Equal(JobState.Done, job.State);
            Assert.Equal(speech ? new[] { SubtitleRole.Source } : Array.Empty<SubtitleRole>(), seen!.Subtitles.Where(p => p.Language == "jpn").Select(p => p.Role));
        }
    }

    [Fact]
    public void EncodeArgs_GiveAMovedTrackAReaderOfItsOwn()
    {
        var m = new MediaInfo
        {
            VideoIndex = 0, Width = 320, Height = 240, Duration = 6, Size = 1000, Format = "matroska,webm",
            Subtitles = new() { new SubtitleTrack { Index = 2, Codec = "subrip", Language = "eng" }, new SubtitleTrack { Index = 3, Codec = "hdmv_pgs_subtitle", Language = "ara" } },
        };
        var plan = new TrackPlan();
        var job = new Job { Path = "a.mkv", Root = ".", Media = m, Plan = plan, SubtitlesOnly = true };
        job.Subs = new()
        {
            new SubOut(2, null, "eng", SubtitleRole.Full, true, "English", false, false),
            new SubOut(null, "made.srt", "ara", SubtitleRole.Full, false, "Arabic (AI)", false, false),
            new SubOut(3, null, "ara", SubtitleRole.Full, false, "Arabic", false, false, Offset: -1.25),
        };
        File.WriteAllText("made.srt", "1\n00:00:01,000 --> 00:00:02,000\nعربي\n");
        var args = new Transcoder(TestEnv.FastSettings("lib"), EncoderKind.X265, _ => { }, (_, _) => { }).EncodeArgs(job, 0, false, "out.mkv", false);
        var inputs = args.Select((a, i) => (a, i)).Where(x => x.a == "-i").Select(x => args[x.i + 1]).ToList();
        // The picture, the made file, the kept tracks' reader (beside a made file), and the moved track's.
        Assert.Equal(new[] { "a.mkv", "made.srt", "a.mkv", "a.mkv" }, inputs);
        int moved = args.LastIndexOf("-itsoffset");
        Assert.Equal(("-1.25", "-i", "a.mkv"), (args[moved + 1], args[moved + 2], args[moved + 3]));
        var maps = args.Select((a, i) => (a, i)).Where(x => x.a == "-map").Select(x => args[x.i + 1]).ToList();
        Assert.Equal(new[] { "0:0", "2:2", "1:0", "3:3" }, maps);
        Assert.Contains("-max_interleave_delta", args); // read on its own: the muxer waits for its lines
    }
}

/// <summary>The workshop's own rules, without ffmpeg.</summary>
public class WorkshopRuleTests
{
    static ListenResult R(ListenVerdict v, int missing = 0, int extra = 0, SubtitleDoc? doc = null) =>
        new(v, doc ?? SubtitleDoc.Parse("", ".srt"), 0, 1, 1, 5, Enumerable.Range(0, missing).Select(i => new Span(i, i + 1)).ToList(),
            Enumerable.Range(0, extra).Select(i => ListenTests.Line(i, i + 1, "x")).ToList(), "");

    static Workshop.Cand C(ListenVerdict v, int missing = 0, bool machine = false, bool file = false) =>
        new(SubtitleDoc.Parse("", ".srt"), R(v, missing), file ? new Sidecar("a.en.srt", "eng", false, false, default, "h") : null, machine);

    [Fact]
    public void Better_ChecksFirst_ThenPeoplesLines_ThenClearlyFewerHoles()
    {
        var own = C(ListenVerdict.CantTell);
        Assert.Same(C(ListenVerdict.InSync, file: true) is var f ? f : null, Workshop.Better(own, f));
        Assert.Same(own, Workshop.Better(own, C(ListenVerdict.WrongEpisode, file: true)));
        var mine = C(ListenVerdict.InSync, missing: 40, machine: true);
        var theirs = C(ListenVerdict.Fixed, missing: 60, file: true);
        Assert.Same(theirs, Workshop.Better(mine, theirs)); // people's lines, however many holes
        var people = C(ListenVerdict.InSync, missing: 10);
        Assert.Same(people, Workshop.Better(people, C(ListenVerdict.InSync, missing: 8, file: true))); // 2 fewer: not clearly
        var fewer = C(ListenVerdict.InSync, missing: 7, file: true);
        Assert.Same(fewer, Workshop.Better(people, fewer));
        Assert.Same(people, Workshop.Better(people, C(ListenVerdict.InSync, missing: 10, file: true))); // a tie: the file's own stays
        var many = C(ListenVerdict.InSync, missing: 200);
        Assert.Same(many, Workshop.Better(many, C(ListenVerdict.InSync, missing: 192, file: true))); // a twentieth of 200 is 10
    }

    [Fact]
    public void ATrackIsNamedByWhoWroteMostOfItsLines()
    {
        Assert.Equal("Arabic", Workshop.Named("ara", 300, 12, TrackPlanner.AiMark));
        Assert.Equal("Arabic", Workshop.Named("ara", 20, 20, TrackPlanner.AiMark));
        Assert.Equal("Arabic (AI)", Workshop.Named("ara", 20, 21, TrackPlanner.AiMark));
        Assert.Equal("English (from speech)", Workshop.Named("eng", 1, 40, TrackPlanner.SpeechMark));
    }

    [Fact]
    public void Pairing_KeepsJoinedLinesTogether_AndLeavesSliversAlone()
    {
        static SubEvent L(double a, double b, string t) => ListenTests.Line(a, b, t);
        var arabic = new[] { L(1, 5, "a1"), L(6, 8, "a2"), L(20, 22, "a3") };
        var english = new[] { L(1, 2.9, "e1"), L(3, 5, "e2"), L(5.8, 8.1, "e3"), L(7.8, 9.5, "e4"), L(12, 13, "e5") };
        var (partners, alone) = Workshop.Pair(arabic, english);
        Assert.Equal(new[] { "e1", "e2" }, partners[0].Select(e => e.Text)); // one Arabic line for two English ones
        Assert.Equal(new[] { "e3" }, partners[1].Select(e => e.Text));
        Assert.Empty(partners[2]); // nothing in English there
        Assert.Equal(new[] { "e4", "e5" }, alone.Select(e => e.Text)); // e4 only touches a2's end
    }

    [Fact]
    public void Agreement_IsTheShareOfLinesWithAWordHeardNearThem()
    {
        // Lines 10 s apart: what's heard near one line is that line's own. Every other one shares "window" (the case aside).
        var doc = SubtitleDoc.Parse("", ".srt");
        doc.Events.AddRange(Enumerable.Range(0, 30).Select(i => ListenTests.Line(10 * i, 10 * i + 2, $"The window number{i} opens")));
        var same = SubtitleDoc.Parse("", ".srt");
        same.Events.AddRange(Enumerable.Range(0, 30).Select(i => ListenTests.Line(10 * i + 0.5, 10 * i + 2.5, i % 2 == 0 ? "the WINDOW" : "nothing here")));
        Assert.Equal(0.5, Workshop.Agreement(doc, same)!.Value, 3);
        // Heard 1.5 s after each line's end: still near (two seconds either side). 2.5 s after: not.
        var later = SubtitleDoc.Parse("", ".srt");
        later.Events.AddRange(Enumerable.Range(0, 30).Select(i => ListenTests.Line(10 * i + 3.5, 10 * i + 5, "window")));
        Assert.Equal(1, Workshop.Agreement(doc, later));
        foreach (var e in later.Events) { e.Start += TimeSpan.FromSeconds(1); e.End += TimeSpan.FromSeconds(1); }
        Assert.Equal(0, Workshop.Agreement(doc, later));
        var other = SubtitleDoc.Parse("", ".srt");
        other.Events.AddRange(doc.Events.Select(e => ListenTests.Line(e.Start.TotalSeconds, e.End.TotalSeconds, "Bonjour madame, the")));
        Assert.Equal(0, Workshop.Agreement(doc, other)); // "the": too short to count
        doc.Events.RemoveRange(19, doc.Events.Count - 19);
        Assert.Null(Workshop.Agreement(doc, same)); // under 20 lines: can't tell
    }

    [Fact]
    public void Tidy_TakesOutOnlyWhatWhisperDidntHearEither_AndFillsTheHoles()
    {
        static SubEvent L(double a, double b, string t) => ListenTests.Line(a, b, t);
        // Someone speaks every 10 s, but not for 28.5 s after 202.5 s; the track has a line for each, but none at 501 s.
        var talk = Enumerable.Range(0, 100).Where(i => i is not (21 or 22)).Select(i => new Span(10 * i + 1, 10 * i + 2.5)).ToList();
        var doc = SubtitleDoc.Parse("", ".srt");
        doc.Events.AddRange(talk.Where(s => s.Start != 501).Select(s => L(s.Start, s.End, $"line at {s.Start}")));
        // In that quiet, three lines nobody says (8 s of them: too long a run for the detection alone to judge); between two
        // lines, three it didn't hear, the middle one written down by whisper as a note.
        doc.Events.AddRange(new[] { L(206, 208, "ghost"), L(209, 211, "ghost"), L(212, 214, "ghost") });
        doc.Events.AddRange(new[] { L(104, 105, "quiet"), L(106, 107, "quiet"), L(108, 109, "quiet") });
        doc.Events.Sort((a, b) => a.Start.CompareTo(b.Start));
        var clean = SubtitleDoc.Parse("", ".srt");
        clean.Events.AddRange(talk.Select(s => L(s.Start, s.End, "said")));
        var heard = clean.Clone();
        heard.Events.Add(L(106.2, 106.8, "[whispers]"));
        var r = new ListenResult(ListenVerdict.InSync, doc, 0, 1, 1, 5, new[] { new Span(500.8, 502.7) }, Array.Empty<SubEvent>(), "");
        int lines = doc.Events.Count;
        var (tidy, filled) = Workshop.Tidy(r, new SpeechMap(talk, 1000), heard, clean);
        Assert.Equal(1, filled);
        Assert.Equal(lines - 3 + 1, tidy.Events.Count);
        Assert.DoesNotContain(tidy.Events, e => e.Text == "ghost");
        Assert.Equal(3, tidy.Events.Count(e => e.Text == "quiet")); // anything whisper wrote counts as heard
        Assert.Contains(tidy.Events, e => e.Text == "said" && e.Start.TotalSeconds == 501);
        Assert.Equal(lines, doc.Events.Count); // the checked track itself is never changed
    }

    [Fact]
    public void Moved_IsOneOffsetForTheWholeTrack_OrNothing()
    {
        var before = ListenTests.Lines(ListenTests.Talk(41), 1);
        var after = before.Clone();
        foreach (var e in after.Events) { e.Start -= TimeSpan.FromSeconds(1.5); e.End -= TimeSpan.FromSeconds(1.5); }
        ListenResult Fixed(double ratio, int pieces) => new(ListenVerdict.Fixed, after, -1.5, ratio, pieces, 9, Array.Empty<Span>(), Array.Empty<SubEvent>(), "");
        Assert.Equal(-1.5, Workshop.Moved(before, Fixed(1, 1)));
        Assert.Null(Workshop.Moved(before, Fixed(1, 2))); // cut in pieces: pictures can't be
        Assert.Null(Workshop.Moved(before, Fixed(25.0 / 24, 1))); // stretched: nor that
        Assert.Null(Workshop.Moved(before, new ListenResult(ListenVerdict.InSync, before, 0, 1, 1, 9, Array.Empty<Span>(), Array.Empty<SubEvent>(), "")));
    }

    [Theory]
    [InlineData("kimi no koe ga kikoeru", true)]
    [InlineData("Sora wo kakeru yume", true)]
    [InlineData("Take me home tonight", false)]
    [InlineData("Naruto Uzumaki", false)]   // names: syllables, but no word only Japanese has
    [InlineData("I love you so", false)]
    [InlineData("ga", false)]               // one word: too little to tell
    public void Romaji_IsJapaneseSyllablesWithAJapaneseWord(string line, bool romaji) => Assert.Equal(romaji, Workshop.Romaji(line));

    const string AssHead = "[Script Info]\nScriptType: v4.00+\n\n[V4+ Styles]\nFormat: Name, Fontname, Fontsize, PrimaryColour, SecondaryColour, OutlineColour, BackColour, Bold, Italic, Underline, StrikeOut, ScaleX, ScaleY, Spacing, Angle, BorderStyle, Outline, Shadow, Alignment, MarginL, MarginR, MarginV, Encoding\n" +
        "Style: Default,Arial,20,&H00FFFFFF,&H000000FF,&H00000000,&H00000000,0,0,0,0,100,100,0,0,1,2,0,2,10,10,10,1\n" +
        "Style: OP Romaji,Arial,20,&H00FFFFFF,&H000000FF,&H00000000,&H00000000,0,0,0,0,100,100,0,0,1,2,0,8,10,10,10,1\n" +
        "Style: OP English,Arial,20,&H00FFFFFF,&H000000FF,&H00000000,&H00000000,0,0,0,0,100,100,0,0,1,2,0,2,10,10,10,1\n" +
        "Style: OP Kanji,Arial,20,&H00FFFFFF,&H000000FF,&H00000000,&H00000000,0,0,0,0,100,100,0,0,1,2,0,8,10,10,10,1\n\n" +
        "[Events]\nFormat: Layer, Start, End, Style, Name, MarginL, MarginR, MarginV, Effect, Text\n";

    [Fact]
    public void LyricsForTheArabic_AreTheTranslatedLines_WithoutKaraokeTiming_AndOnTopOfDialogue()
    {
        var doc = SubtitleDoc.Parse(AssHead +
            "Dialogue: 0,0:00:01.00,0:00:05.00,OP Romaji,,0,0,0,,{\\k20}ki{\\k30}mi no {\\k20}koe\n" +
            "Dialogue: 0,0:00:01.00,0:00:05.00,OP English,,0,0,0,,{\\k20}Your {\\k30}voice {\\k20}calls\n" +
            "Dialogue: 0,0:00:01.00,0:00:05.00,OP Kanji,,0,0,0,,{\\k20}君の声\n" +
            "Dialogue: 0,0:00:01.00,0:00:05.00,OP English,,0,0,0,fx,{\\k20}Your {\\k30}voice\n" +
            "Dialogue: 0,0:00:03.00,0:00:04.00,Default,,0,0,0,,Wait for me!\n", ".ass");
        var d = Workshop.ForArabic(doc, "eng");
        var texts = d.Events.Select(e => e.Text).ToList();
        Assert.DoesNotContain(texts, t => t.Contains("mi no")); // romaji: the Arabic is of the translated line
        Assert.DoesNotContain(texts, t => t.Contains("君")); // kanji, from an English source
        Assert.Contains("{\\an8}Your voice calls", texts); // over the dialogue: on top
        Assert.Contains("{\\k20}Your {\\k30}voice", texts); // a template's own line stays as it is
        Assert.Contains("Wait for me!", texts);
        Assert.Equal(5, doc.Events.Count); // the source isn't changed
        Assert.Contains(Workshop.ForArabic(doc, "jpn").Events, e => e.Text.Contains("君の声")); // from Japanese, its kanji is the source

        var srt = SubtitleDoc.Parse("1\n00:00:01,000 --> 00:00:05,000\n♪ kimi no koe ga ♪\n\n2\n00:00:01,000 --> 00:00:05,000\n♪ Your voice calls ♪\n\n" +
                                    "3\n00:00:10,000 --> 00:00:12,000\n♪ Alone at night ♪\n\n4\n00:00:02,000 --> 00:00:03,000\nHello.\n\n", ".srt");
        var s = Workshop.ForArabic(srt, "eng").Events.Select(e => e.Text).ToList();
        Assert.Equal(new[] { "{\\an8}♪ Your voice calls ♪", "Hello.", "♪ Alone at night ♪" }, s.OrderBy(t => t.Contains("Alone")).ThenBy(t => t.Contains("Hello")));
    }
}

/// <summary>The planner beside the workshop: Arabic pictures kept beside a text Arabic, the machine's marks, sources kept.</summary>
public class SweepPlannerTests
{
    static SubtitleTrack S(int i, string codec, string lang, string title = "", long events = 100, bool sdh = false) =>
        new() { Index = i, Codec = codec, Language = lang, Title = title, Events = events, HearingImpaired = sdh };

    static MediaInfo M(params SubtitleTrack[] subs) => new()
    {
        Width = 1920, Height = 1080, VideoCodec = "hevc", Duration = 3600, Subtitles = subs.ToList(),
        Audio = new() { new AudioTrack { Index = 1, Codec = "aac", Channels = 2, Language = "eng" } },
    };

    [Fact]
    public void ArabicPictures_StayBesideATextArabic_TextFirst()
    {
        var plan = TrackPlanner.Plan(M(S(2, "hdmv_pgs_subtitle", "ara"), S(3, "subrip", "eng"), S(4, "subrip", "ara", "Arabic (AI)")), "eng", new TrackRules());
        Assert.Equal(new[] { (3, "English"), (4, "Arabic (AI)"), (2, "Arabic") }, plan.Subtitles.Select(p => (p.Index, p.Title)));
        Assert.All(plan.Subtitles, p => Assert.Equal(SubtitleRole.Full, p.Role));
        Assert.Empty(plan.MissingSubtitles);
    }

    [Fact]
    public void PeoplesLines_ComeBeforeTheMachines_AndItsMarksStay()
    {
        var plan = TrackPlanner.Plan(M(S(2, "subrip", "eng", "English (from audio)", events: 900), S(3, "subrip", "eng", "English", events: 400),
            S(4, "subrip", "ara", "Arabic (AI)")), "eng", new TrackRules());
        Assert.Equal(new[] { (3, "English"), (4, "Arabic (AI)") }, plan.Subtitles.Select(p => (p.Index, p.Title)));
        var heard = TrackPlanner.Plan(M(S(2, "subrip", "eng", "English (from audio)"), S(3, "subrip", "ara", "Arabic SDH (AI)", sdh: true)), "eng", new TrackRules());
        Assert.Equal(new[] { "English (from speech)", "Arabic (SDH) (AI)" }, heard.Subtitles.Select(p => p.Title)); // its old name too
    }

    [Fact]
    public void Sources_StayUntilTheWorkshopSaysTheFileIsComplete()
    {
        var m = M(S(2, "subrip", "eng"), S(3, "subrip", "ara"), S(4, "ass", "jpn"));
        Assert.Equal(new[] { 2, 3 }, TrackPlanner.Plan(m, "eng", new TrackRules()).Subtitles.Select(p => p.Index));
        var kept = TrackPlanner.Plan(m, "eng", new TrackRules { KeepSources = true });
        Assert.Equal(new[] { (2, SubtitleRole.Full), (3, SubtitleRole.Full), (4, SubtitleRole.Source) }, kept.Subtitles.Select(p => (p.Index, p.Role)));
    }

    [Fact]
    public void Takes_OnlyFullSubtitleFilesInAWantedLanguage()
    {
        Sidecar F(string lang, bool forced = false) => new("x." + lang + ".srt", Languages.Normalize(lang), forced, false, default, "h");
        var wanted = new[] { "eng", "ara" };
        Assert.True(Workshop.Takes(F("en"), wanted));
        Assert.True(Workshop.Takes(F("ar"), wanted));
        Assert.False(Workshop.Takes(F("en", forced: true), wanted));
        Assert.False(Workshop.Takes(F("fr"), wanted));
        Assert.False(Workshop.Takes(F("und"), wanted));
    }

    [Fact]
    public async Task NoTranscript_WhenTheSweepCantUseTheCard()
    {
        // The sweep's work goes in spare room on the card only: a PC without an NVIDIA card makes no transcript for it, and
        // neither the audio nor the tool is fetched for nothing.
        TestEnv.Init();
        var dir = TestEnv.NewDir("speech-spare");
        var audio = new MediaBuilder(dir).Seconds(2).SmallVideo().Audio("aac", 2, "eng").Build("a.mkv");
        var fetched = new List<string>();
        var speech = new Speech(dir, new AiHost(dir, _ => { }), _ => { }) { Fetch = (url, _, _, _, _) => { fetched.Add(url); return Task.CompletedTask; } };
        var work = Path.Combine(dir, "work");
        VramGate.SpareOnly = true;
        try { Assert.Null(await speech.TranscribeAsync(audio, 1, "eng", work, nvidia: false, default)); }
        finally { VramGate.SpareOnly = false; }
        Assert.Empty(fetched);
        Assert.False(File.Exists(Path.Combine(work, "speech.wav")));
    }
}
