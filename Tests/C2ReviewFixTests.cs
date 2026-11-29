using System.Text.RegularExpressions;
using Any2Hevc.Ai;
using Any2Hevc.Subs;
using Xunit;
using Xunit.Abstractions;

namespace Any2Hevc.Tests;

/// <summary>
/// People's Arabic paired with the English (the review of builder C2, #7): by kind, by the share of their time together and
/// a third of the shorter line (half for a line running on into the next one's start); a sign typeset frame by frame as one
/// line; a line people split in two shares its English; a short line whose Arabic starts as it ends goes with it loosely.
/// </summary>
public class C2ReviewFixPairTests
{
    static SubEvent L(double a, double b, string t) => ListenTests.Line(a, b, t);
    static string[] Texts(IEnumerable<SubEvent> lines) => lines.Select(e => e.Text).ToArray();

    [Fact]
    public void ALaterLongerLine_GoesWithItsEnglish()
    {
        // People's usual timing, later and longer: 0.35 s together, under half the English line's 0.8 s.
        var (p, alone) = Workshop.Pair(new[] { L(10.45, 11.6, "a1"), L(20, 21, "a2") }, new[] { L(10.0, 10.8, "e1"), L(20.1, 21.2, "e2") });
        Assert.Equal(new[] { "e1" }, Texts(p[0]));
        Assert.Equal(new[] { "e2" }, Texts(p[1]));
        Assert.Empty(alone);

        (p, alone) = Workshop.Pair(new[] { L(10.45, 11.6, "a1") }, new[] { L(10.0, 10.8, "e1"), L(10.9, 11.6, "e2") });
        Assert.Equal(new[] { "e1", "e2" }, Texts(p[0])); // both English lines it joins
        Assert.Empty(alone);
    }

    [Fact]
    public void ALineRunningOnIntoTheNextEnglishLine_IsNotThatLinesPartner()
    {
        // People's line later and longer than its own English line, running a third into the next one (which their file lacks).
        var (p, alone) = Workshop.Pair(new[] { L(10.2, 11.4, "a1") }, new[] { L(9.9, 11.0, "e1"), L(11.05, 12.0, "e2") });
        Assert.Equal(new[] { "e1" }, Texts(p[0]));
        Assert.Equal(new[] { "e2" }, Texts(alone));
    }

    [Fact]
    public void AShortLineWhoseArabicStartsAsItEnds_GoesWithItLoosely()
    {
        static (SubEvent, bool)[] Talk(params SubEvent[] lines) => lines.Select(l => (l, true)).ToArray();
        // 0.15 s together, under a third of the English line's 0.7 s.
        var (p, alone, loose) = Workshop.Pair(Talk(L(10.55, 11.7, "a1")), Talk(L(10.0, 10.7, "e1")));
        Assert.Equal(new[] { "e1" }, Texts(p[0]));
        Assert.True(loose[0]);
        Assert.Empty(alone);

        // Not a line that has its own English already, nor one it doesn't touch.
        (p, alone, loose) = Workshop.Pair(Talk(L(10.55, 11.7, "a1"), L(13, 14, "a2")), Talk(L(10.0, 10.7, "e1"), L(10.6, 11.8, "e2")));
        Assert.Equal(new[] { "e2" }, Texts(p[0]));
        Assert.False(loose[0]);
        Assert.Empty(p[1]);
        Assert.Equal(new[] { "e1" }, Texts(alone));
    }

    [Fact]
    public void ASignOverALine_GoesWithItsOwnKind()
    {
        var english = new[] { L(58, 65, "{\\an8}Konoha Hospital"), L(60, 63, "We have to go now.") };
        // Only the line in the Arabic: the sign is alone (translated at its own times), not the line's.
        var (p, alone) = Workshop.Pair(new[] { L(60, 63, "سطر") }, english);
        Assert.Equal(new[] { "We have to go now." }, Texts(p[0]));
        Assert.Equal(new[] { "{\\an8}Konoha Hospital" }, Texts(alone));

        // Both in the Arabic: sign with sign, line with line.
        (p, alone) = Workshop.Pair(new[] { L(58, 65, "{\\an8}مستشفى كونوها"), L(60, 63, "سطر") }, english);
        Assert.Equal(new[] { "{\\an8}Konoha Hospital" }, Texts(p[0]));
        Assert.Equal(new[] { "We have to go now." }, Texts(p[1]));
        Assert.Empty(alone);
    }

    [Fact]
    public void ASignPeopleWroteAsAPlainLine_GoesWithTheSign_NotWithTheLineUnderIt()
    {
        // People's sign is a plain line: it overlaps the English line as much as that line's own Arabic does, but shares less
        // of its time with it. It goes with the English sign, of the other kind, which nothing of its own kind took.
        var (p, alone) = Workshop.Pair(new[] { L(58, 65, "مستشفى كونوها"), L(60, 63, "سطر") },
            new[] { L(58, 65, "{\\an8}Konoha Hospital"), L(60, 63, "We have to go now.") });
        Assert.Equal(new[] { "{\\an8}Konoha Hospital" }, Texts(p[0]));
        Assert.Equal(new[] { "We have to go now." }, Texts(p[1]));
        Assert.Empty(alone);
    }

    [Fact]
    public void ASignTypesetFrameByFrame_IsOneLine()
    {
        var frames = Enumerable.Range(0, 50).Select(i => L(58 + 0.04 * i, 58.04 + 0.04 * i, "{\\an8}Konoha")).ToList();
        var (p, alone) = Workshop.Pair(new[] { L(58, 60, "{\\an8}كونوها") }, frames);
        var sign = Assert.Single(p[0]);
        Assert.Equal((58.0, 60.0), (sign.Start.TotalSeconds, sign.End.TotalSeconds));
        Assert.Empty(alone);
        Assert.Equal(58.04, frames[0].End.TotalSeconds, 3); // the English itself isn't changed
    }

    [Fact]
    public void ALinePeopleSplitInTwo_SharesItsEnglish_ALineShownWithItDoesnt()
    {
        // The pairing test's lines, and an English line people split in two.
        var arabic = new[] { L(1, 5, "a1"), L(6, 8, "a2"), L(20, 22, "a3"), L(30, 32, "a4"), L(32, 34, "a5") };
        var english = new[] { L(1, 2.9, "e1"), L(3, 5, "e2"), L(5.8, 8.1, "e3"), L(7.8, 9.5, "e4"), L(12, 13, "e5"), L(30, 34, "e6") };
        var (p, alone) = Workshop.Pair(arabic, english);
        Assert.Equal(new[] { "e1", "e2" }, Texts(p[0]));
        Assert.Equal(new[] { "e3" }, Texts(p[1]));
        Assert.Empty(p[2]);
        Assert.Equal(new[] { "e6" }, Texts(p[3]));
        Assert.Same(p[3], p[4]); // one list: checked as one pair
        Assert.Equal(new[] { "e4", "e5" }, Texts(alone));

        // Its second half running on past the English line, more of it after the line than under it: still one line.
        (p, _) = Workshop.Pair(new[] { L(10.2, 11.2, "a1"), L(11.2, 13.2, "a2") }, new[] { L(10, 12, "e1") });
        Assert.Equal(new[] { "e1" }, Texts(p[0]));
        Assert.Same(p[0], p[1]);

        // Two Arabic lines on screen together (a second speaker the English leaves out): the second isn't the first's English.
        (p, _) = Workshop.Pair(new[] { L(10, 13, "a1"), L(10.5, 12.5, "a2") }, new[] { L(10, 13, "e1") });
        Assert.Equal(new[] { "e1" }, Texts(p[0]));
        Assert.Empty(p[1]);
        // Nor a sign after the line, under the end of its English: a sign isn't half of a line.
        (p, _) = Workshop.Pair(new[] { L(10, 11.5, "a1"), L(11.5, 13, "{\\an8}لافتة") }, new[] { L(10, 13, "e1") });
        Assert.Equal(new[] { "e1" }, Texts(p[0]));
        Assert.Empty(p[1]);
    }
}

/// <summary>Arabic credits the clean-up takes from people's files (the review of builder C2's fix, #6): a run of them where
/// nothing is said now stays people's like any line with no English, so only the clean-up can take them.</summary>
public class C2ReviewFixCleanerTests
{
    [Theory]
    [InlineData("تـرجـمـة: أحمد علي", true)] // stretched with tatweel
    [InlineData("ترجمة فريق النجوم", true)]
    [InlineData("ترجمة وتعديل التوقيت: فلان", true)]
    [InlineData("تعديل توقيت: فلان", true)]
    [InlineData("مع تحيات فريق النجوم", true)]
    [InlineData("مع تحياتي: أحمد", true)]
    [InlineData("مشاهدة ممتعة", true)]
    [InlineData("نتمنى لكم مشاهدة ممتعة!", true)]
    [InlineData("ترجمة: محمد علي", true)]
    [InlineData("مع تحياتي لأمك", false)]
    [InlineData("ترجمة فريقك سيئة", false)]
    [InlineData("إليك التذاكر، مشاهدة ممتعة", false)]
    [InlineData("أحتاج إلى ترجمة لهذه الرسالة", false)]
    public void ArabicCredits_AreAds_AndDialogueLikeThemIsNot(string line, bool ad) => Assert.Equal(ad, Cleaner.IsAd("‏" + line + "‏"));
}

/// <summary>
/// People's Arabic next to the video, checked against the English and the speech (the review of builder C2, #6, #7, #15, and
/// of its fix): lines the English has none for stay people's; a sign goes with a sign, known by its style, its Name or its
/// place; lines called wrong are redone whatever their kinds; a split line is checked as one, and a group called wrong is
/// asked again a line at a time; a later, longer line gets no second copy; a line in another script takes no English, unless
/// it is that English left untranslated; people's song lines over dialogue go on top as the AI's do. Generated cues only.
/// </summary>
[Collection("ffmpeg")]
public class C2ReviewFixTests
{
    readonly ITestOutputHelper _out;
    public C2ReviewFixTests(ITestOutputHelper o) { _out = o; TestEnv.Init(); }

    const string Rlm = "‏";

    // People's Arabic as the clean-up leaves it: a right-to-left mark at both ends.
    static string P(string text) => Rlm + text + Rlm;
    static string Plain(string s) => s.Replace(Rlm, "");

    static SubtitleDoc Arabic(SubtitleDoc lines)
    {
        var d = lines.Clone();
        for (int i = 0; i < d.Events.Count; i++) d.Events[i].Text = P($"سطر {i + 1}");
        return d;
    }

    static SubtitleDoc Doc(IEnumerable<SubEvent> events)
    {
        var d = SubtitleDoc.Parse("", ".srt");
        d.Events.AddRange(events.OrderBy(e => e.Start));
        return d;
    }

    // A film in its own folder of a library: 2 s of picture, English audio and these English subtitles (SRT or ASS).
    static string Film(string dir, SubtitleDoc english)
    {
        var video = new MediaBuilder(dir).Seconds(2).SmallVideo().Audio("aac", 2, "eng").Build($"base-{Guid.NewGuid():N}.mkv");
        var film = Path.Combine(dir, "lib", "Film (2020)", "Film (2020).mkv");
        Directory.CreateDirectory(Path.GetDirectoryName(film)!);
        var sub = Path.Combine(dir, english.IsAss ? "english.ass" : "english.srt");
        english.Save(sub);
        MediaBuilder.Run(new[] { "-y", "-copyts", "-i", video, "-i", sub, "-map", "0", "-map", "1", "-metadata:s:s:0", "language=eng",
            "-metadata:s:s:0", "title=English", "-c", "copy", film });
        return film;
    }

    // People's Arabic next to it, as Bazarr leaves it.
    static string Beside(string film, SubtitleDoc arabic)
    {
        var path = Path.Combine(Path.GetDirectoryName(film)!, Path.GetFileNameWithoutExtension(film) + ".ar.srt");
        arabic.Save(path);
        return path;
    }

    static SubtitleTools Tools(string dir, FakeAi fake, List<Span> talk, string glossaries = "g") => new()
    {
        Ai = new AiClient(fake.Url, "k"), Glossaries = new Glossaries(Path.Combine(dir, glossaries)), Speech = new FakeSpeech(dir, new SpeechMap(talk, 1440)),
    };

    // The file's subtitles made with these tools: complete, and its Arabic track.
    async Task<(SubtitleResult R, SubOut Track, SubtitleDoc Made, List<string> Log)> Prepare(string film, SubtitleTools tools)
    {
        var wanted = new[] { "eng", "ara" };
        var m = await MediaInfo.ProbeAsync(film, default);
        var job = new Job { Path = film, Root = Path.GetDirectoryName(Path.GetDirectoryName(film))!, Media = m, OriginalLanguage = "eng", MayUseAi = true };
        var plan = TrackPlanner.Plan(m, "eng", new TrackRules { SubtitleLanguages = wanted, KeepSources = true });
        var log = new List<string>();
        var r = await new Workshop(tools, wanted, l => { lock (log) log.Add(l); _out.WriteLine(l); }, (_, _) => { }, _ => { })
            .PrepareAsync(job, plan, Path.Combine(TestEnv.NewDir("work"), "subs"), default);
        Assert.True(r.Complete, string.Join("\n", log));
        var ar = r.Tracks.Single(t => t.Language == "ara");
        return (r, ar, SubtitleDoc.Load(Assert.IsType<string>(ar.File)), log);
    }

    static string At(SubtitleDoc made, TimeSpan start) => Plain(made.Events.Single(e => e.Start == start).Text);

    // Utterances with room on both sides (no other line reaches them) and long enough to be missed.
    static List<int> Alone(List<Span> talk, int count, int from = 20) =>
        Enumerable.Range(from, talk.Count - from - 1).Where(i => talk[i].End - talk[i].Start >= 2 && talk[i].Start - talk[i - 1].End >= 1.5 &&
            talk[i + 1].Start - talk[i].End >= 1.5).Where((_, k) => k % 3 == 0).Take(count).ToList();

    // Where each quiet stretch of 12-30 s between scenes starts.
    static List<double> Quiet(List<Span> talk) =>
        talk.Zip(talk.Skip(1), (a, b) => (From: a.End, To: b.Start)).Where(g => g.To - g.From is >= 12 and <= 30).Select(g => g.From).ToList();

    const string AssHead = "[Script Info]\nScriptType: v4.00+\nPlayResX: 1920\nPlayResY: 1080\n\n[V4+ Styles]\n" +
        "Format: Name, Fontname, Fontsize, PrimaryColour, SecondaryColour, OutlineColour, BackColour, Bold, Italic, Underline, StrikeOut, ScaleX, ScaleY, Spacing, Angle, BorderStyle, Outline, Shadow, Alignment, MarginL, MarginR, MarginV, Encoding\n" +
        "Style: Default,Arial,60,&H00FFFFFF,&H000000FF,&H00000000,&H00000000,0,0,0,0,100,100,0,0,1,2,0,2,10,10,10,1\n" +
        "Style: OP,Arial,50,&H00FFFFFF,&H000000FF,&H00000000,&H00000000,0,0,0,0,100,100,0,0,1,2,0,2,10,10,10,1\n" +
        "Style: Signs,Arial,50,&H00FFFFFF,&H000000FF,&H00000000,&H00000000,0,0,0,0,100,100,0,0,1,2,0,2,10,10,10,1\n\n" +
        "[Events]\nFormat: Layer, Start, End, Style, Name, MarginL, MarginR, MarginV, Effect, Text\n";

    static string Dialogue(double a, double b, string style, string name, string text)
    {
        static string Stamp(double s)
        {
            var t = TimeSpan.FromSeconds(Math.Round(s, 2));
            return $"{(int)t.TotalHours}:{t.Minutes:00}:{t.Seconds:00}.{t.Milliseconds / 10:00}";
        }
        return $"Dialogue: 0,{Stamp(a)},{Stamp(b)},{style},{name},0,0,0,,{text}\n";
    }

    [Fact]
    public async Task PeoplesArabic_CaptionsSignsAndLyricsTheEnglishLacks_AreKept()
    {
        var dir = TestEnv.NewDir("c2-kept");
        var talk = ListenTests.Talk(28).Where(s => s.End < 300 || s.Start > 400).ToList(); // a song the detection doesn't hear
        var english = ListenTests.Lines(talk, 13);
        var quiet = Quiet(talk);
        double q = quiet[0], q2 = quiet[1];
        // On-screen text and a song the English has no line for: a place card, a sign, lyrics (every other one without a note).
        var caption = ListenTests.Line(q + 2, q + 5, P("باريس، 1942"));
        var sign = ListenTests.Line(q + 6, q + 8, "{\\an8}" + P("مطعم"));
        var lyrics = Enumerable.Range(0, 15).Select(k => ListenTests.Line(305 + 6 * k, 310 + 6 * k, P(k % 2 == 0 ? $"♪ أغنية {k + 1} ♪" : $"أغنية {k + 1}"))).ToList();
        // Three texts on screen in another quiet stretch that nobody says (the check counts them extra), and a sign at one's times.
        var texts = new[] { (3.0, "أين أنت؟"), (5.5, "في البيت"), (8.0, "سآتي الآن") }.Select(x => ListenTests.Line(q2 + x.Item1, q2 + x.Item1 + 2, P(x.Item2))).ToList();
        var twin = ListenTests.Line(q2 + 5.5, q2 + 7.5, "{\\an8}" + P("لافتة"));
        var film = Film(dir, english);
        var bazarr = Beside(film, Doc(Arabic(ListenTests.Lines(talk, 14)).Events.Concat(lyrics).Concat(texts).Append(caption).Append(sign).Append(twin)));
        using var fake = new FakeAi { Translate = t => "عربي " + t, Review = (_, _) => "ok" };
        var (r, track, made, log) = await Prepare(film, Tools(dir, fake, talk));

        Assert.Equal(bazarr, Assert.Single(r.Sidecars).Path);
        Assert.Contains(log, l => Regex.IsMatch(l, @"\.ar\.srt: .*\b3 extra"));
        Assert.Equal("Arabic", track.Title);
        Assert.Equal("باريس، 1942", At(made, caption.Start));
        Assert.Equal("{\\an8}مطعم", At(made, sign.Start));
        foreach (var l in lyrics) Assert.Equal(Plain(l.Text), At(made, l.Start));
        foreach (var t in texts) Assert.Contains(made.Events, e => e.Start == t.Start && Plain(e.Text) == Plain(t.Text));
        Assert.Contains(made.Events, e => e.Start == twin.Start && Plain(e.Text) == "{\\an8}لافتة");
        Assert.Equal(talk.Count + 21, made.Events.Count);
    }

    [Fact]
    public async Task PeoplesArabic_ASignOverALine_GoesWithItsOwnKind()
    {
        var dir = TestEnv.NewDir("c2-sign");
        var talk = ListenTests.Talk(28);
        int k = Alone(talk, 1)[0];
        var english = ListenTests.Lines(talk, 13);
        var sign = ListenTests.Line(talk[k].Start - 1, talk[k].End + 1, "{\\an8}Konoha Hospital"); // on screen over the line
        var arabic = Arabic(ListenTests.Lines(talk, 14));
        var film = Film(dir, Doc(english.Events.Append(sign)));
        Beside(film, arabic);
        using var fake = new FakeAi { Translate = t => "عربي " + t, Review = (en, ar) => en.Contains("Konoha") && !ar.Contains("كونوها") ? "wrong" : "ok" };
        var (_, _, made, _) = await Prepare(film, Tools(dir, fake, talk));

        Assert.Equal($"سطر {k + 1}", At(made, arabic.Events[k].Start)); // people's, at the bottom
        var konoha = Assert.Single(made.Events, e => e.Text.Contains("Konoha"));
        Assert.True(made.IsTopPositioned(konoha));
        Assert.Equal((sign.Start, sign.End), (konoha.Start, konoha.End)); // the AI's, at the sign's own times
        Assert.DoesNotContain(made.Events, e => e.Text.Contains("Konoha") && (e.Text.Contains("سطر") || e.Text.Contains("Line")));
        Assert.Equal(talk.Count + 1, made.Events.Count);
    }

    // An anime's English ASS: a sign over a line of dialogue, known as one only by its style, its Name field or its place low on
    // the screen (the SRT made from it shows none of these), and its opening's lyric in an "OP" style.
    [Theory]
    [InlineData("Signs", "", "", "ok")]
    [InlineData("Signs", "", "", "wrong")]
    [InlineData("Default", "Sign", "", "ok")]
    [InlineData("Default", "", "{\\pos(960,950)}", "ok")]
    public async Task AnAssEnglishsSignsAndSongs_KnownByStyleNameOrPlace_GoWithTheirOwnKind(string style, string name, string tag, string verdict)
    {
        var dir = TestEnv.NewDir("c2-ass");
        var talk = ListenTests.Talk(28);
        int k = Alone(talk, 1)[0];
        double q = Quiet(talk)[0];
        var english = SubtitleDoc.Parse(AssHead + string.Concat(ListenTests.Lines(talk, 13).Events.Select(e => Dialogue(e.Start.TotalSeconds, e.End.TotalSeconds, "Default", "", e.Text)))
            + Dialogue(talk[k].Start - 1, talk[k].End + 1, style, name, tag + "Ramen shop") + Dialogue(q + 3, q + 6, "OP", "", "Your voice calls"), ".ass");
        Assert.False(Listen.IsDialogue(english.Events.Single(e => e.Text.Contains("Ramen")), english)); // a sign, in the English as it is
        var arabic = Arabic(ListenTests.Lines(talk, 14));
        var lyric = ListenTests.Line(q + 3, q + 6, P("♪ خطأ ♪"));
        var film = Film(dir, english);
        Beside(film, Doc(arabic.Events.Append(lyric)));
        using var fake = new FakeAi
        {
            Translate = t => "عربي " + t,
            Review = (en, ar) => en.Contains("Ramen") && !ar.Contains("رامن") ? verdict : ar.Contains("خطأ") ? "wrong" : "ok",
        };
        var (_, _, made, _) = await Prepare(film, Tools(dir, fake, talk));

        Assert.Equal($"سطر {k + 1}", At(made, arabic.Events[k].Start)); // people's line, theirs
        Assert.Single(made.Events, e => e.Text.Contains("Ramen")); // the sign's own Arabic
        Assert.DoesNotContain(made.Events, e => e.Text.Contains("Ramen") && (e.Text.Contains("Line") || e.Text.Contains("سطر")));
        // People's lyric, wrong, redone: shown once.
        Assert.Contains("Your voice calls", At(made, lyric.Start));
        Assert.DoesNotContain(made.Events, e => e.Text.Contains("خطأ"));
    }

    [Fact]
    public async Task PeoplesLinesCalledWrong_AreRedone_WhateverTheirKinds()
    {
        var dir = TestEnv.NewDir("c2-kinds");
        var talk = ListenTests.Talk(28);
        var ids = Alone(talk, 4);
        int other = ids[0], plain = ids[1], wrongSign = ids[2], top = ids[3];
        var english = ListenTests.Lines(talk, 13);
        var arabic = Arabic(ListenTests.Lines(talk, 14));
        // People wrote a sign on top where the English has only a line, which they left out: the two say different things...
        var theirSign = ListenTests.Line(talk[other].Start - 1, talk[other].End + 1, "{\\an8}" + P("مدرسة كونوها"));
        // ... as a plain line a sign the English has on top, over a line they have too: right, and once wrong...
        var plainSign = ListenTests.Line(talk[plain].Start - 1, talk[plain].End + 1, P("مستشفى كونوها"));
        var sign = ListenTests.Line(talk[plain].Start - 1, talk[plain].End + 1, "{\\an8}Konoha Hospital");
        var badSign = ListenTests.Line(talk[wrongSign].Start - 1, talk[wrongSign].End + 1, P("خطأ كونوها"));
        var gate = ListenTests.Line(talk[wrongSign].Start - 1, talk[wrongSign].End + 1, "{\\an8}Konoha Gate");
        // ... and a line of theirs on top (over burned-in text), wrong, where the English line is at the bottom.
        arabic.Events[top].Text = "{\\an8}" + P("خطأ هنا");
        var film = Film(dir, Doc(english.Events.Append(sign).Append(gate)));
        Beside(film, Doc(arabic.Events.Where((_, i) => i != other).Append(theirSign).Append(plainSign).Append(badSign)));
        using var fake = new FakeAi
        {
            Translate = t => "عربي " + t,
            Review = (en, ar) => ar.Contains("خطأ") || ar.Contains("كونوها") && !en.Contains("Konoha") ? "wrong" : "ok",
        };
        var (_, _, made, _) = await Prepare(film, Tools(dir, fake, talk));

        // Wrong: redone at people's times, shown once (a sign over a line people left out is lost with it: nothing tells it apart).
        Assert.Equal($"عربي Line {other + 1}", At(made, theirSign.Start));
        Assert.Contains("Konoha Gate", At(made, badSign.Start));
        Assert.Single(made.Events, e => e.Text.Contains("Konoha Gate"));
        Assert.Equal($"سطر {wrongSign + 1}", At(made, arabic.Events[wrongSign].Start));
        Assert.Equal($"عربي Line {top + 1}", At(made, arabic.Events[top].Start));
        Assert.DoesNotContain(made.Events, e => e.Text.Contains("خطأ") || e.Text.Contains("مدرسة"));
        // The same sign, right: people's, on top where the English has it; the line under it people's too.
        var right = made.Events.Single(e => e.Start == plainSign.Start);
        Assert.Contains("مستشفى كونوها", right.Text);
        Assert.True(made.IsTopPositioned(right));
        Assert.Equal($"سطر {plain + 1}", At(made, arabic.Events[plain].Start));
        Assert.DoesNotContain(made.Events, e => e.Text.Contains("Konoha Hospital"));
        Assert.Equal(talk.Count + 2, made.Events.Count);
    }

    [Fact]
    public async Task PeoplesArabic_ALineSplitInTwo_IsCheckedAsOne()
    {
        var dir = TestEnv.NewDir("c2-split");
        var talk = ListenTests.Talk(28);
        var ids = Alone(talk, 3);
        int good = ids[0], bad = ids[1], long2 = ids[2];
        var english = ListenTests.Lines(talk, 13);
        // People split these English lines in two, one half after the other.
        SubEvent[] Halves(int i, string first, string second)
        {
            var e = english.Events[i];
            var mid = TimeSpan.FromMilliseconds(Math.Round((e.Start + e.End).TotalMilliseconds / 2));
            return new[] { new SubEvent { Start = e.Start, End = mid, Text = P(first) }, new SubEvent { Start = mid, End = e.End, Text = P(second) } };
        }
        var halves = Halves(good, "نصف أول", "نصف ثان");
        var wrong = Halves(bad, "خطأ أول", "خطأ ثان");
        // And one whose second half runs on past it for reading time: more of it after the English line than under it.
        double s = talk[long2].Start;
        english.Events[long2] = ListenTests.Line(s, s + 2.0, $"Line {long2 + 1}");
        var runs = new[] { ListenTests.Line(s + 0.2, s + 1.2, P("نصف أول ب")), ListenTests.Line(s + 1.2, s + 3.2, P("نصف ثان ب")) };
        var film = Film(dir, english);
        Beside(film, Doc(Arabic(ListenTests.Lines(talk, 14)).Events.Where((_, i) => i != good && i != bad && i != long2).Concat(halves).Concat(wrong).Concat(runs)));
        using var fake = new FakeAi
        {
            Translate = t => "عربي " + t,
            // A half on its own leaves out what matters: only the two together say the line.
            Review = (en, ar) => ar.Contains("خطأ") || ar.Contains("نصف") && !(ar.Contains("أول") && ar.Contains("ثان")) ? "wrong" : "ok",
        };
        var (_, _, made, _) = await Prepare(film, Tools(dir, fake, talk));

        Assert.Contains(fake.Users, u => u.Contains($"EN: Line {good + 1}\n   AR: {P("نصف أول")} / {P("نصف ثان")}"));
        Assert.Equal("نصف أول", At(made, halves[0].Start)); // people's, each half at its own times
        Assert.Equal("نصف ثان", At(made, halves[1].Start));
        Assert.Equal("نصف أول ب", At(made, runs[0].Start));
        Assert.Equal("نصف ثان ب", At(made, runs[1].Start));
        var redone = made.Events.Single(e => e.Start == wrong[0].Start);
        Assert.Equal($"عربي Line {bad + 1}", Plain(redone.Text)); // one line of the AI's over both halves
        Assert.Equal(wrong[1].End, redone.End);
        Assert.DoesNotContain(made.Events, e => e.Text.Contains("خطأ"));
        Assert.Equal(talk.Count + 2, made.Events.Count);
    }

    // The review as a careful reader does it: "سطر N" says "Line N". Strict: another line in the Arabic is wrong. Lenient:
    // the English's lines are all there.
    static string Judge(string en, string ar, bool strict)
    {
        static HashSet<int> Numbers(string s, string word) => Regex.Matches(s, word + @" (\d+)").Select(m => int.Parse(m.Groups[1].Value)).ToHashSet();
        var (e, a) = (Numbers(en, "Line"), Numbers(ar, "سطر"));
        return (strict ? e.SetEquals(a) : e.IsSubsetOf(a)) ? "ok" : "wrong";
    }

    // A reply the English leaves out, said while the English line before it is still on screen (that line runs on over it).
    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task AReplyTheEnglishLeavesOut_UnderTheLineBefore_IsKept(bool strict, bool longerFirst)
    {
        var dir = TestEnv.NewDir("c2-reply");
        var talk = ListenTests.Talk(28);
        int k = Enumerable.Range(20, talk.Count - 23).First(i =>
        {
            double gap = talk[i + 1].Start - talk[i].End, d0 = talk[i].End - talk[i].Start, d1 = talk[i + 1].End - talk[i + 1].Start;
            return gap is >= 0.6 and <= 1.4 && talk[i].Start - talk[i - 1].End >= 1.5 && talk[i + 2].Start - talk[i + 1].End >= 1.5 &&
                   talk[i + 1].End - talk[i].Start <= 10 && (longerFirst ? d0 > d1 + 0.5 : d1 > d0 + 0.5);
        });
        var english = ListenTests.Lines(talk, 13);
        english.Events[k] = ListenTests.Line(english.Events[k].Start.TotalSeconds, english.Events[k + 1].End.TotalSeconds, $"Line {k + 1}");
        english.Events.RemoveAt(k + 1);
        var arabic = Arabic(ListenTests.Lines(talk, 14));
        var film = Film(dir, english);
        Beside(film, arabic);
        using var fake = new FakeAi { Translate = t => "عربي " + t, Review = (en, ar) => Judge(en, ar, strict) };
        var (_, _, made, _) = await Prepare(film, Tools(dir, fake, talk));

        Assert.Equal($"سطر {k + 1}", At(made, arabic.Events[k].Start)); // people's, right
        Assert.Equal($"سطر {k + 2}", At(made, arabic.Events[k + 1].Start)); // people's reply the English left out
        Assert.DoesNotContain(made.Events, e => e.Text.Contains("عربي"));
    }

    [Fact]
    public async Task APeoplesLineOverTwoEnglishLines_SayingOne_StaysTheirs_AndTheOtherIsTranslated()
    {
        var dir = TestEnv.NewDir("c2-two");
        var talk = ListenTests.Talk(28);
        int k = Alone(talk, 1)[0];
        double s = talk[k].Start;
        var english = ListenTests.Lines(talk, 13);
        english.Events[k] = ListenTests.Line(s, s + 1.0, $"Line {k + 1}");
        var more = ListenTests.Line(s + 1.1, s + 2.0, "And more");
        var arabic = Arabic(ListenTests.Lines(talk, 14));
        arabic.Events[k] = ListenTests.Line(s + 0.1, s + 2.2, P($"سطر {k + 1}")); // over both, saying the first only
        var film = Film(dir, Doc(english.Events.Append(more)));
        Beside(film, arabic);
        using var fake = new FakeAi { Translate = t => "عربي " + t, Review = (en, _) => en.Contains("And more") ? "wrong" : "ok" };
        var (_, _, made, _) = await Prepare(film, Tools(dir, fake, talk));

        Assert.Contains(fake.Users, u => u.Contains($"EN: Line {k + 1} / And more\n   AR: {P($"سطر {k + 1}")}"));
        Assert.Equal($"سطر {k + 1}", At(made, arabic.Events[k].Start));
        Assert.Equal("عربي And more", At(made, more.Start));
        Assert.Equal(talk.Count + 1, made.Events.Count);
    }

    [Fact]
    public async Task PeoplesArabic_ALaterLongerLine_GetsNoSecondCopy()
    {
        var dir = TestEnv.NewDir("c2-late");
        var talk = ListenTests.Talk(28);
        int k = Alone(talk, 1)[0];
        double s = talk[k].Start;
        var english = ListenTests.Lines(talk, 13);
        english.Events[k] = ListenTests.Line(s - 0.1, s + 0.7, $"Line {k + 1}");
        var arabic = Arabic(ListenTests.Lines(talk, 14));
        arabic.Events[k] = ListenTests.Line(s + 0.35, s + 1.5, P($"سطر {k + 1}")); // people's timing: later and longer
        var film = Film(dir, english);
        Beside(film, arabic);
        using var fake = new FakeAi { Translate = t => "عربي " + t, Review = (_, _) => "ok" };
        var (_, _, made, _) = await Prepare(film, Tools(dir, fake, talk));

        Assert.Contains(fake.Users, u => u.Contains($"EN: Line {k + 1}\n   AR: {P($"سطر {k + 1}")}"));
        Assert.Equal($"سطر {k + 1}", At(made, arabic.Events[k].Start));
        Assert.DoesNotContain(made.Events, e => e.Text.Contains("عربي")); // that English line isn't the AI's as well
        Assert.Equal(talk.Count, made.Events.Count);
    }

    [Fact]
    public async Task PeoplesLateLines_OnShortOrNextEnglishLines_AreTheirsOrStayBesideThem()
    {
        var dir = TestEnv.NewDir("c2-short");
        var talk = ListenTests.Talk(28);
        var ids = Alone(talk, 3);
        var english = ListenTests.Lines(talk, 13);
        var arabic = Arabic(ListenTests.Lines(talk, 14));
        // A short English line, people's later one together with it for less than a third of it: right, and saying another thing.
        foreach (var (i, text) in new[] { (ids[0], $"سطر {ids[0] + 1}"), (ids[1], "شيء آخر") })
        {
            double s = talk[i].Start;
            english.Events[i] = ListenTests.Line(s - 0.1, s + 0.6, $"Line {i + 1}");
            arabic.Events[i] = ListenTests.Line(s + 0.45, s + 1.6, P(text));
        }
        // People's later, longer line running a third into the next English line, which their file lacks.
        double r = talk[ids[2]].Start;
        english.Events[ids[2]] = ListenTests.Line(r - 0.1, r + 1.0, $"Line {ids[2] + 1}");
        arabic.Events[ids[2]] = ListenTests.Line(r + 0.2, r + 1.4, P($"سطر {ids[2] + 1}"));
        var more = ListenTests.Line(r + 1.05, r + 2.0, "And more");
        var film = Film(dir, Doc(english.Events.Append(more)));
        Beside(film, arabic);
        // An AI that misses what a line leaves out: only the line that says another thing is wrong.
        using var fake = new FakeAi { Translate = t => "عربي " + t, Review = (_, ar) => ar.Contains("شيء آخر") ? "wrong" : "ok" };
        var (_, _, made, _) = await Prepare(film, Tools(dir, fake, talk));

        Assert.Equal($"سطر {ids[0] + 1}", At(made, arabic.Events[ids[0]].Start)); // no second copy
        Assert.Equal("شيء آخر", At(made, arabic.Events[ids[1]].Start)); // not the same line: people's stays...
        Assert.Equal($"عربي Line {ids[1] + 1}", At(made, english.Events[ids[1]].Start)); // ... and the English is the AI's
        Assert.Equal($"سطر {ids[2] + 1}", At(made, arabic.Events[ids[2]].Start));
        Assert.Equal("عربي And more", At(made, more.Start));
        Assert.Equal(talk.Count + 2, made.Events.Count);
    }

    [Fact]
    public async Task PeoplesRomajiOverTheirArabicLyric_TakesNoEnglish()
    {
        var dir = TestEnv.NewDir("c2-romaji");
        var talk = ListenTests.Talk(28);
        double q = Quiet(talk)[0];
        var english = Doc(ListenTests.Lines(talk, 13).Events.Append(ListenTests.Line(q + 3, q + 6, "♪ Your voice calls ♪")));
        var romaji = ListenTests.Line(q + 3, q + 6, "{\\an8}kimi no koe ga");
        var theirs = ListenTests.Line(q + 3, q + 6, P("صوتك ينادي"));
        var film = Film(dir, english);
        Beside(film, Doc(Arabic(ListenTests.Lines(talk, 14)).Events.Append(romaji).Append(theirs)));
        using var fake = new FakeAi { Translate = t => "عربي " + t, Review = (_, ar) => ar.Contains("kimi") ? "wrong" : "ok" };
        var (_, _, made, _) = await Prepare(film, Tools(dir, fake, talk));

        Assert.Contains(made.Events, e => e.Start == theirs.Start && Plain(e.Text) == "صوتك ينادي");
        Assert.Contains(made.Events, e => e.Start == romaji.Start && Plain(e.Text) == "{\\an8}kimi no koe ga"); // people's, as they put it
        Assert.DoesNotContain(made.Events, e => e.Text.Contains("عربي"));
        Assert.Equal(talk.Count + 2, made.Events.Count);
    }

    [Fact]
    public async Task PeoplesLineLeftInEnglish_IsRedone_ButOneBesideTheirArabicStays()
    {
        var dir = TestEnv.NewDir("c2-left");
        var talk = ListenTests.Talk(28);
        var (q, q2) = (Quiet(talk)[0], Quiet(talk)[1]);
        var english = Doc(ListenTests.Lines(talk, 13).Events.Append(ListenTests.Line(q + 3, q + 6, "♪ Your voice calls ♪"))
            .Append(ListenTests.Line(q2 + 3, q2 + 6, "♪ Far away ♪")));
        // People left one song line in English (its notes dropped); the other they show in English over their Arabic.
        var left = ListenTests.Line(q + 3.2, q + 6.1, "Your voice calls!");
        var shown = ListenTests.Line(q2 + 3, q2 + 6, "{\\an8}♪ Far away ♪");
        var theirs = ListenTests.Line(q2 + 3, q2 + 6, P("♪ بعيدا ♪"));
        var film = Film(dir, english);
        Beside(film, Doc(Arabic(ListenTests.Lines(talk, 14)).Events.Append(left).Append(shown).Append(theirs)));
        using var fake = new FakeAi { Translate = t => "عربي " + t, Review = (_, ar) => Cleaner.IsRtl(ar) ? "ok" : "wrong" };
        var (_, _, made, _) = await Prepare(film, Tools(dir, fake, talk));

        Assert.Contains("عربي", At(made, left.Start)); // the AI's, at people's times, once
        Assert.DoesNotContain(made.Events, e => e.Text.Contains("Your voice calls!"));
        Assert.Contains(made.Events, e => e.Start == shown.Start && e.Text.Contains("Far away") && !e.Text.Contains("عربي"));
        Assert.Contains(made.Events, e => e.Start == theirs.Start && e.Text.Contains("بعيدا"));
        Assert.DoesNotContain(made.Events, e => e.Text.Contains("عربي") && e.Text.Contains("Far away"));
        Assert.Equal(talk.Count + 3, made.Events.Count);
    }

    [Fact]
    public async Task AnEnglishFileNamedArabic_IsCheckedLineByLine_NotKeptAsAnotherScript()
    {
        var dir = TestEnv.NewDir("c2-named");
        var talk = ListenTests.Talk(28);
        var film = Film(dir, ListenTests.Lines(talk, 13));
        var named = ListenTests.Lines(talk, 14); // English in its own words, named .ar.srt
        for (int i = 0; i < named.Events.Count; i++) named.Events[i].Text = $"Words {i + 1}";
        Beside(film, named);
        using var fake = new FakeAi { Translate = t => "عربي " + t, Review = (_, ar) => Cleaner.IsRtl(ar) ? "ok" : "wrong" };
        var (_, track, made, _) = await Prepare(film, Tools(dir, fake, talk));

        Assert.All(made.Events, e => Assert.StartsWith("عربي Line", Plain(e.Text)));
        Assert.Equal(talk.Count, made.Events.Count);
        Assert.Equal("Arabic (AI)", track.Title);
    }

    [Fact]
    public async Task PeoplesCredits_WhereNothingIsSaid_AreTakenOut()
    {
        var dir = TestEnv.NewDir("c2-credits");
        var talk = ListenTests.Talk(28);
        var english = ListenTests.Lines(talk, 13);
        double q = Quiet(talk)[0];
        // Before the first words, in a quiet stretch, after the last words: no English, nothing said, the clean-up's to take.
        var credits = new[]
        {
            ListenTests.Line(0.5, 2.0, P("تـرجـمـة: أحمد علي")), ListenTests.Line(2.2, 3.8, P("ترجمة وتعديل التوقيت: فلان")),
            ListenTests.Line(q + 4, q + 7, P("ترجمة فريق النجوم")), ListenTests.Line(talk[^1].End + 5, talk[^1].End + 8, P("مشاهدة ممتعة")),
        };
        var film = Film(dir, english);
        Beside(film, Doc(Arabic(ListenTests.Lines(talk, 14)).Events.Concat(credits)));
        using var fake = new FakeAi { Translate = t => "عربي " + t, Review = (_, _) => "ok" };
        var (_, _, made, _) = await Prepare(film, Tools(dir, fake, talk));

        Assert.DoesNotContain(made.Events, e => e.Text.Contains("أحمد") || e.Text.Contains("فلان") || e.Text.Contains("النجوم") || e.Text.Contains("ممتعة"));
        Assert.Equal(talk.Count, made.Events.Count);
    }

    [Fact]
    public async Task PeoplesSongLinesOverDialogue_GoOnTop_AsTheAisDo()
    {
        var dir = TestEnv.NewDir("c2-songs");
        var talk = ListenTests.Talk(28);
        var ids = Alone(talk, 4);
        double q = Quiet(talk)[0];
        // A song line from a little before a line of dialogue to just into it.
        SubEvent Song(int i, string text) => ListenTests.Line(talk[ids[i]].Start - 1.2, talk[ids[i]].Start + 0.6, text);
        var english = Doc(ListenTests.Lines(talk, 13).Events.Append(Song(0, "♪ Your voice calls ♪")).Append(Song(1, "♪ Alone at night ♪"))
            .Append(ListenTests.Line(q + 3, q + 6, "♪ Far away ♪")).Append(Song(3, "♪ Hold me close ♪")));
        var voice = Song(0, P("♪ صوتك ينادي ♪"));
        var wrong = Song(1, P("♪ خطأ ♪"));
        var far = ListenTests.Line(q + 3, q + 6, P("♪ بعيدا ♪"));
        var theirs = Song(2, P("♪ وحدي ♪")); // a song line the English leaves out
        var hold = Song(3, P("ضمني إليك")); // people's song line written without notes
        var film = Film(dir, english);
        Beside(film, Doc(Arabic(ListenTests.Lines(talk, 14)).Events.Append(voice).Append(wrong).Append(far).Append(theirs).Append(hold)));

        // Some lines redone by the AI, then every line people's (nothing to translate).
        foreach (bool allOk in new[] { false, true })
        {
            using var fake = new FakeAi { Translate = t => "عربي " + t, Review = (_, ar) => !allOk && ar.Contains("خطأ") ? "wrong" : "ok" };
            var (_, _, made, _) = await Prepare(film, Tools(dir, fake, talk, allOk ? "g2" : "g"));
            SubEvent Line(SubEvent l) => made.Events.Single(e => e.Start == l.Start);

            Assert.Contains("صوتك ينادي", Line(voice).Text); // people's, on top where the English is
            Assert.True(made.IsTopPositioned(Line(voice)));
            Assert.Contains(allOk ? "خطأ" : "عربي", Line(wrong).Text); // people's or the AI's, on top either way
            Assert.True(made.IsTopPositioned(Line(wrong)));
            Assert.True(made.IsTopPositioned(Line(theirs))); // people's over dialogue, with no English of its own
            Assert.Equal("{\\an8}ضمني إليك", Plain(Line(hold).Text)); // on top as its English is, though it has no note
            Assert.False(made.IsTopPositioned(Line(far))); // no dialogue under it
            Assert.All(made.Events.Where(e => e.Text.Contains("سطر")), e => Assert.False(made.IsTopPositioned(e)));
            Assert.Equal(talk.Count + 5, made.Events.Count);
        }
    }
}
