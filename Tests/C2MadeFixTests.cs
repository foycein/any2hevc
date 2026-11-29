using System.Text.RegularExpressions;
using Any2Hevc.Ai;
using Any2Hevc.Subs;
using Xunit;
using Xunit.Abstractions;

namespace Any2Hevc.Tests;

/// <summary>
/// What the workshop makes, and from what (the reviews of C2): people's Arabic is never lined up with an English the AI or
/// whisper made, and a line called wrong against such English stays people's (its holes, machine-like lines and lines left
/// in English are redone); it gives the English before whisper does, once the speech checks it, with what's said in its
/// holes; while English is wanted, nothing else is translated around it, and a source the check moved is what every later
/// language is made from; whisper that heard only sounds makes no track; an English file's lines nobody said go, written
/// down for or not. Generated cues only.
/// </summary>
[Collection("ffmpeg")]
public class C2MadeFixTests
{
    readonly ITestOutputHelper _out;
    public C2MadeFixTests(ITestOutputHelper o) { _out = o; TestEnv.Init(); }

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

    /// <summary>A film in its own folder of a library: 2 s of picture, an audio track in <paramref name="audio"/>, and these
    /// subtitle tracks (lines anywhere: the workshop only reads them).</summary>
    static string Film(string dir, string audio, params (string Lang, object Track, string Title)[] subs)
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
        args.AddRange(new[] { "-c", "copy", film });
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
        return (r, log);
    }

    static SubtitleTools Tools(FakeAi fake, string dir, Speech speech, bool allowSpeech = true) => new()
    {
        Ai = new AiClient(fake.Url, "k"), Glossaries = new Glossaries(Path.Combine(dir, $"g-{Guid.NewGuid():N}")), Speech = speech, AllowSpeech = allowSpeech,
    };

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

    // The English of the AI's translations from Arabic: "Line said 12" for "سطر 12"; anything else into Arabic.
    static string English(string t) => Regex.IsMatch(t, @"\p{IsArabic}") ? "Line said " + Regex.Match(t, @"\d+").Value : "عربي " + t;

    [Fact]
    public async Task PeoplesArabicAlone_GivesTheEnglish_AndKeepsEveryPeoplesLine()
    {
        // Japanese audio, no subtitles in the file, Bazarr's Arabic beside it: the English is the AI's, made from people's
        // Arabic before anything is written down from the speech; the Arabic stays people's: checked line by line against an
        // English made from it, a line called wrong may be that English's mistake.
        var dir = TestEnv.NewDir("made-arabic-alone");
        var talk = ListenTests.Talk(38);
        var film = Film(dir, "jpn");
        var bazarr = Beside(film, ".ar.srt", Arabic(ListenTests.Lines(talk, 39)));
        var heard = Doc(talk.Select((s, i) => ListenTests.Line(s.Start - 0.3, s.End, $"聞こえた {i + 1}")));
        var speech = new FakeSpeech(dir, new SpeechMap(talk, 1440), (heard, "jpn"));
        using var fake = new FakeAi { Translate = English, Review = (_, _) => "wrong" };
        var (r, log) = await Prepare(film, Tools(fake, dir, speech), original: "jpn");

        Assert.True(r.Complete, string.Join("\n", log));
        Assert.Equal(0, speech.Transcribed);
        var en = r.Tracks.Single(t => t.Language == "eng");
        Assert.True(en is { SourceIndex: null, Title: "English (AI)", Default: true });
        Assert.StartsWith("Line said ", Made(en).Events[0].Text);
        Assert.Contains(log, l => l.StartsWith("  Arabic subtitles to translate from: in sync"));
        Assert.Contains(log, l => l.StartsWith("  Film (2020).ar.srt: in sync"));
        var ar = r.Tracks.Single(t => t.Language == "ara");
        Assert.True(ar is { SourceIndex: null, Title: "Arabic" });
        Assert.Equal(talk.Count, Made(ar).Events.Count);
        Assert.All(Made(ar).Events, e => Assert.StartsWith("سطر", Plain(e.Text)));
        Assert.Contains(fake.Systems, s => s.StartsWith("You check Arabic subtitles")); // every line called wrong, each kept
        Assert.Equal(bazarr, Assert.Single(r.Sidecars).Path);

        // The file's own Arabic text, with subtitles from speech turned off in Settings: the English is made from it too,
        // instead of the file waiting at every press. The Arabic in sync is copied as it is.
        var dir2 = TestEnv.NewDir("made-arabic-own");
        var film2 = Film(dir2, "jpn", ("ara", Arabic(ListenTests.Lines(talk, 39)), "Arabic"));
        var speech2 = new FakeSpeech(dir2, new SpeechMap(talk, 1440), (heard, "jpn"));
        var (r2, log2) = await Prepare(film2, Tools(fake, dir2, speech2, allowSpeech: false), original: "jpn");
        Assert.True(r2.Complete, string.Join("\n", log2));
        Assert.Equal(0, speech2.Transcribed);
        Assert.True(r2.Tracks.Single(t => t.Language == "eng") is { SourceIndex: null, Title: "English (AI)" });
        Assert.True(r2.Tracks.Single(t => t.Language == "ara") is { SourceIndex: not null, Title: "Arabic" });
    }

    [Fact]
    public async Task PeoplesArabic_IsCheckedAgainstTheSpeech_NotAnEnglishWhisperWrote()
    {
        // The file's English is whisper's, a quarter second early all through: in sync for the speech (0.3 s), but people's
        // Arabic lined up with it (0.15 s) would be moved by as much. Checked line by line against its words, a line called
        // wrong may be whisper's mistake: people's stays.
        var dir = TestEnv.NewDir("made-arabic-whisper");
        var talk = ListenTests.Talk(38);
        var film = Film(dir, "eng", ("eng", ListenTests.Lines(talk, 40, t => t - 0.25), "English (from speech)"));
        var arabic = Arabic(ListenTests.Lines(talk, 40));
        Beside(film, ".ar.srt", arabic);
        using var fake = new FakeAi { Translate = t => "عربي " + t, Review = (_, _) => "wrong" };
        var (r, log) = await Prepare(film, Tools(fake, dir, new FakeSpeech(dir, new SpeechMap(talk, 1440))));

        Assert.True(r.Complete, string.Join("\n", log));
        Assert.True(r.Tracks.Single(t => t.Language == "eng") is { SourceIndex: not null, Title: "English (from speech)" });
        Assert.Contains(log, l => l.StartsWith("  Film (2020).ar.srt: in sync"));
        var ar = r.Tracks.Single(t => t.Language == "ara");
        Assert.True(ar is { SourceIndex: null, Title: "Arabic" });
        var made = Made(ar).Events.OrderBy(e => e.Start).ToList();
        Assert.Equal(arabic.Events.Select(e => Plain(e.Text)), made.Select(e => Plain(e.Text)));
        Assert.All(arabic.Events.Zip(made, (a, b) => (b.Start - a.Start).TotalSeconds), o => Assert.InRange(o, -0.03, 0.03));
        Assert.Contains(fake.Systems, s => s.StartsWith("You check Arabic subtitles"));
    }

    [Fact]
    public async Task Arabic_WaitsForTheEnglish_NeverTranslatedAroundIt()
    {
        // Japanese subtitles 3 s late, and the AI not sure of the English it makes from them: no Arabic from the Japanese
        // (his order: to English first, then to Arabic); the Japanese stays for a later try.
        var dir = TestEnv.NewDir("made-arabic-waits");
        var talk = ListenTests.Talk(40);
        var film = Film(dir, "jpn", ("jpn", ListenTests.Lines(talk, 41, t => t + 3), "Japanese"));
        using var fake = new FakeAi { Translate = t => "عربي " + t };
        fake.Answer = (kind, _, a) =>
        {
            if (kind == "batch" && fake.Systems[^1].Contains("into English"))
            {
                a["confidence"] = 0.5;
                foreach (var l in a["lines"]!.AsArray()) l!["text"] = $"English {l["n"]}";
            }
            return null;
        };
        var (r, log) = await Prepare(film, Tools(fake, dir, new FakeSpeech(dir, new SpeechMap(talk, 1440))), original: "jpn");

        Assert.False(r.Complete);
        Assert.StartsWith("not sure of the English translation", r.Note);
        Assert.Contains(log, l => l.StartsWith("  Japanese subtitles to translate from: fixed: -3."));
        Assert.DoesNotContain(r.Tracks, t => t.Language == "ara");
        Assert.Contains("ara", r.Missing);
        Assert.DoesNotContain(fake.Systems, s => s.Contains("Japanese into Arabic"));
        Assert.True(r.Tracks.Single(t => t.Language == "jpn") is { Role: SubtitleRole.Source, SourceIndex: not null });

        // English pictures the AI can't read, and French subtitles: no Arabic from the French either.
        var dir2 = TestEnv.NewDir("made-arabic-waits-pictures");
        var pictures = PgsWriter.Write(1920, 1080, talk.Select(s => (s.Start, s.End, 900, 950, 24, 8)).ToArray());
        var film2 = Film(dir2, "eng", ("eng", pictures, "English"), ("fre", ListenTests.Lines(talk, 42), "French"));
        using var blind = new FakeAi { Read = _ => "", Translate = t => "عربي " + t };
        var (r2, log2) = await Prepare(film2, Tools(blind, dir2, new FakeSpeech(dir2, new SpeechMap(talk, 1440))));
        Assert.False(r2.Complete, string.Join("\n", log2));
        Assert.Equal("the English subtitles are pictures that couldn't be read", r2.Note);
        Assert.DoesNotContain(r2.Tracks, t => t.Language == "ara");
        Assert.DoesNotContain(blind.Systems, s => s.Contains("into Arabic"));

        // Arabic listed before English: it says what it waits for (the English comes in this try, the Arabic in the next).
        var dir3 = TestEnv.NewDir("made-arabic-waits-order");
        using var ai3 = new FakeAi { Translate = t => Regex.IsMatch(t, @"^Line \d+$") ? "English " + t : "عربي " + t };
        var (r3, log3) = await Prepare(Film(dir3, "jpn", ("jpn", ListenTests.Lines(talk, 41), "Japanese")),
            Tools(ai3, dir3, new FakeSpeech(dir3, new SpeechMap(talk, 1440))), new[] { "ara", "eng" }, original: "jpn");
        Assert.False(r3.Complete, string.Join("\n", log3));
        Assert.Equal("the Arabic subtitles wait for the English", r3.Note);
        Assert.DoesNotContain(r3.Tracks, t => t.Language == "ara");
        Assert.True(r3.Tracks.Single(t => t.Language == "eng") is { SourceIndex: null, Title: "English (AI)" });
    }

    [Fact]
    public async Task WithNothingToListenTo_TheArabicStillWaitsForTheEnglish()
    {
        // The same order where no speech is listened to (the subtitles of a conversion without it): an English the AI isn't
        // sure of makes no Arabic from the Japanese either.
        var dir = TestEnv.NewDir("made-arabic-waits-unheard");
        var film = Film(dir, "jpn", ("jpn", ListenTests.Lines(ListenTests.Talk(40), 41), "Japanese"));
        using var fake = new FakeAi { Translate = t => "عربي " + t };
        fake.Answer = (kind, _, a) =>
        {
            if (kind == "batch" && fake.Systems[^1].Contains("into English"))
            {
                a["confidence"] = 0.5;
                foreach (var l in a["lines"]!.AsArray()) l!["text"] = $"English {l["n"]}";
            }
            return null;
        };
        var (r, log) = await Prepare(film, new SubtitleTools { Ai = new AiClient(fake.Url, "k"), Glossaries = new Glossaries(Path.Combine(dir, "g")) },
            original: "jpn");

        Assert.Equal(new[] { "eng", "ara" }, r.Missing);
        Assert.Contains(fake.Systems, s => s.Contains("Japanese into English"));
        Assert.DoesNotContain(fake.Systems, s => s.Contains("into Arabic"));
        Assert.True(r.Tracks.Single(t => t.Language == "jpn") is { Role: SubtitleRole.Source, SourceIndex: not null }, string.Join("\n", log));
    }

    [Fact]
    public async Task ASourceTheCheckMoved_IsWhatEveryLaterLanguageIsMadeFrom()
    {
        // English not wanted: the Arabic and the French both come from the Japanese, 3 s late. The check moves it once for
        // the Arabic, and the French is made from it where it was moved to, not from the late copy.
        var dir = TestEnv.NewDir("made-later-language");
        var talk = ListenTests.Talk(40);
        var film = Film(dir, "jpn", ("jpn", ListenTests.Lines(talk, 41, t => t + 3), "Japanese"));
        using var fake = new FakeAi { Translate = t => "عربي " + t };
        fake.Answer = (kind, _, a) =>
        {
            if (kind == "batch" && fake.Systems[^1].Contains("into French"))
                foreach (var l in a["lines"]!.AsArray()) l!["text"] = $"Réplique {l["n"]}";
            return null;
        };
        var (r, log) = await Prepare(film, Tools(fake, dir, new FakeSpeech(dir, new SpeechMap(talk, 1440))), new[] { "ara", "fre" }, original: "jpn");

        Assert.True(r.Complete, string.Join("\n", log));
        Assert.Single(log, l => l.StartsWith("  Japanese subtitles to translate from: fixed: -3."));
        InPlace(talk, Made(r.Tracks.Single(t => t.Language == "ara")));
        var fr = r.Tracks.Single(t => t.Language == "fre");
        Assert.StartsWith("Réplique ", Made(fr).Events[0].Text);
        InPlace(talk, Made(fr));

        // The original language unknown: the Japanese is found among the other tracks, not first, and read once all the same.
        var dir2 = TestEnv.NewDir("made-later-language-und");
        var film2 = Film(dir2, "jpn", ("jpn", ListenTests.Lines(talk, 41, t => t + 3), "Japanese"));
        var (r2, log2) = await Prepare(film2, Tools(fake, dir2, new FakeSpeech(dir2, new SpeechMap(talk, 1440))), new[] { "ara", "fre" }, original: "und");
        Assert.True(r2.Complete, string.Join("\n", log2));
        InPlace(talk, Made(r2.Tracks.Single(t => t.Language == "ara")));
        InPlace(talk, Made(r2.Tracks.Single(t => t.Language == "fre")));
    }

    [Fact]
    public async Task OnlySoundsHeard_MakeNoEnglishTrack()
    {
        // Whisper wrote only sounds: cleaned away, nothing is left to put in (an empty track would be the default English).
        var dir = TestEnv.NewDir("made-only-sounds");
        var talk = ListenTests.Talk(40);
        var sounds = Doc(talk.Select((s, i) => ListenTests.Line(s.Start, s.End, new[] { "[Music]", "(applause)", "♪" }[i % 3])));
        using var fake = new FakeAi { Translate = t => "عربي " + t };
        var (r, log) = await Prepare(Film(dir, "eng"), Tools(fake, dir, new FakeSpeech(dir, new SpeechMap(talk, 1440), (sounds, "eng"))));

        Assert.False(r.Complete, string.Join("\n", log));
        Assert.Empty(r.Tracks);
        Assert.Equal(new[] { "eng", "ara" }, r.Missing);
        Assert.Equal("no English subtitles, and nothing to make them from", r.Note);

        // In another language: nothing to translate, so the AI isn't asked.
        var dir2 = TestEnv.NewDir("made-only-sounds-jpn");
        var claps = Doc(talk.Select(s => ListenTests.Line(s.Start, s.End, "（拍手）")));
        var (r2, log2) = await Prepare(Film(dir2, "jpn"), Tools(fake, dir2, new FakeSpeech(dir2, new SpeechMap(talk, 1440), (claps, "jpn"))), original: "jpn");
        Assert.False(r2.Complete, string.Join("\n", log2));
        Assert.DoesNotContain(r2.Tracks, t => t.Language == "eng");
        Assert.Equal("no English subtitles, and nothing to make them from", r2.Note);
        Assert.Empty(fake.Systems);
    }

    [Fact]
    public async Task AnEnglishSubtitleFileOnJapaneseAudio_IsNotWrittenDown_AndLosesTheLinesNobodySaid()
    {
        // Bazarr's English beside Japanese audio: three lines missing, and three lines in a pause where nobody speaks (someone
        // speaks just before and just after them). Whisper, told the audio is Japanese, would only write Japanese: it isn't
        // run, nothing is filled, and the lines nobody said go by the voice detection alone.
        var dir = TestEnv.NewDir("made-english-on-jpn");
        var talk = ListenTests.Talk(40);
        double q = Quiet(talk);
        talk.Insert(talk.FindIndex(s => s.Start > q), new Span(q + 7, q + 8));
        var gone = Alone(talk, 3);
        Assert.Equal(3, gone.Count);
        var file = Doc(ListenTests.Lines(talk, 41).Events.Where((_, i) => !gone.Contains(i)).Concat(
            new[] { 1.5, 2.9, 4.3 }.Select(d => ListenTests.Line(q + d, q + d + 1.2, $"Line nobody says {d}"))));
        var heard = Doc(talk.Select((s, i) => ListenTests.Line(s.Start, s.End, $"台詞 {i}")));
        var film = Film(dir, "jpn");
        Beside(film, ".en.srt", file);
        var speech = new FakeSpeech(dir, new SpeechMap(talk, 1440), (heard, "jpn"));
        var (r, log) = await Prepare(film, new SubtitleTools { Speech = speech }, new[] { "eng" }, original: "jpn");

        Assert.True(r.Complete, string.Join("\n", log));
        Assert.Contains(log, l => l.StartsWith("  Film (2020).en.srt: in sync") && l.Contains("3 missing") && l.Contains("3 extra"));
        var en = Assert.Single(r.Tracks);
        Assert.Equal("English", en.Title);
        var doc = Made(en);
        Assert.Equal(talk.Count - 3, doc.Events.Count);
        Assert.DoesNotContain(doc.Events, e => e.Text.Contains("nobody") || e.Text.Contains("台詞"));
        Assert.Equal((1, 0), (speech.Detected, speech.Transcribed));

        // Audio in no language: whisper tells which, and it's Japanese. Its lines are no use to an English file: nothing is
        // filled, and the lines nobody said go all the same (whisper heard nothing near them either).
        var dir2 = TestEnv.NewDir("made-english-on-und");
        var film2 = Film(dir2, "und");
        Beside(film2, ".en.srt", file);
        var speech2 = new FakeSpeech(dir2, new SpeechMap(talk, 1440), (heard, "jpn"));
        var (r2, log2) = await Prepare(film2, new SubtitleTools { Speech = speech2 }, new[] { "eng" }, original: "jpn");
        Assert.True(r2.Complete, string.Join("\n", log2));
        var doc2 = Made(Assert.Single(r2.Tracks));
        Assert.Equal(talk.Count - 3, doc2.Events.Count);
        Assert.DoesNotContain(doc2.Events, e => e.Text.Contains("nobody") || e.Text.Contains("台詞"));
        Assert.Equal(1, speech2.Transcribed);
    }

    [Fact]
    public async Task AnEnglishSubtitleFile_WithNothingWrittenDown_StillLosesTheLinesNobodySaid()
    {
        // English audio, speech-to-text off in Settings: nothing to fill the file from, but its three lines in a pause where
        // nobody speaks go all the same, by the voice detection alone (as on audio in another language).
        var dir = TestEnv.NewDir("made-english-unwritten");
        var talk = ListenTests.Talk(40);
        double q = Quiet(talk);
        talk.Insert(talk.FindIndex(s => s.Start > q), new Span(q + 7, q + 8));
        var file = Doc(ListenTests.Lines(talk, 41).Events.Concat(
            new[] { 1.5, 2.9, 4.3 }.Select(d => ListenTests.Line(q + d, q + d + 1.2, $"Line nobody says {d}"))));
        var film = Film(dir, "eng");
        Beside(film, ".en.srt", file);
        var speech = new FakeSpeech(dir, new SpeechMap(talk, 1440));
        var (r, log) = await Prepare(film, new SubtitleTools { Speech = speech, AllowSpeech = false }, new[] { "eng" });

        Assert.True(r.Complete, string.Join("\n", log));
        Assert.Contains(log, l => l.StartsWith("  Film (2020).en.srt: in sync") && l.Contains("3 extra"));
        var doc = Made(Assert.Single(r.Tracks));
        Assert.Equal(talk.Count, doc.Events.Count);
        Assert.DoesNotContain(doc.Events, e => e.Text.Contains("nobody"));
        Assert.Equal(0, speech.Transcribed);
    }

    [Fact]
    public async Task TheEnglishIsMadeOnlyFromPeoplesArabicTheSpeechChecks()
    {
        // The file's own Arabic has 15 lines (too few to tell), Bazarr's has every line and checks: the English is made from
        // Bazarr's, not from the 15 (an English made from those would be kept as the file's own at every later try).
        var dir = TestEnv.NewDir("made-arabic-checked");
        var talk = ListenTests.Talk(38);
        var film = Film(dir, "jpn", ("ara", Arabic(ListenTests.Lines(talk.Take(15), 39)), "Arabic"));
        Beside(film, ".ar.srt", Arabic(ListenTests.Lines(talk, 41)));
        var heard = Doc(talk.Select((s, i) => ListenTests.Line(s.Start, s.End, $"聞こえた {i + 1}")));
        var speech = new FakeSpeech(dir, new SpeechMap(talk, 1440), (heard, "jpn"));
        using var fake = new FakeAi { Translate = English };
        var (r, log) = await Prepare(film, Tools(fake, dir, speech), original: "jpn");

        Assert.True(r.Complete, string.Join("\n", log));
        Assert.Equal(0, speech.Transcribed);
        var en = r.Tracks.Single(t => t.Language == "eng");
        Assert.Equal("English (AI)", en.Title);
        Assert.Equal(talk.Count, Made(en).Events.Count);

        // The file's own Arabic is another episode's: the English is what's said, not made from it.
        var dir2 = TestEnv.NewDir("made-arabic-wrong");
        var talk2 = ListenTests.Talk(7);
        var film2 = Film(dir2, "eng", ("ara", Arabic(ListenTests.Lines(ListenTests.Talk(8), 31)), "Arabic"));
        var heard2 = Doc(talk2.Select((s, i) => ListenTests.Line(s.Start, s.End, $"Said line {i + 1}")));
        var speech2 = new FakeSpeech(dir2, new SpeechMap(talk2, 1440), (heard2, "eng"));
        using var fake2 = new FakeAi { Translate = English };
        var (r2, log2) = await Prepare(film2, Tools(fake2, dir2, speech2));
        Assert.Contains(log2, l => l.Contains("wrong episode?"));
        Assert.Equal(1, speech2.Transcribed);
        Assert.True(r2.Tracks.Single(t => t.Language == "eng") is { Title: "English (from speech)", Default: true }, string.Join("\n", log2));
        Assert.DoesNotContain(fake2.Systems, s => s.Contains("Arabic into English"));
    }

    [Fact]
    public async Task BazarrsArabicBesideAnAiEnglish_IsReviewed_ItsHolesAndMachineLinesRedone_ItsWrongOnesKept()
    {
        // An anime with people's Japanese subtitles and no English: the English is the AI's. Bazarr's Arabic misses three
        // lines, and has a machine-like line, one left in English and one the AI calls wrong. Those it misses, the
        // machine-like and the English one are redone (his answer); called wrong against the AI's English, the line may be
        // fine and the English wrong: it stays people's.
        var dir = TestEnv.NewDir("made-review-ai-english");
        var talk = ListenTests.Talk(40);
        var film = Film(dir, "jpn", ("jpn", ListenTests.Lines(talk, 41), "Japanese"));
        var ids = Alone(talk, 6);
        Assert.Equal(6, ids.Count);
        int machine = ids[3], wrong = ids[4], latin = ids[5];
        var arabic = Arabic(ListenTests.Lines(talk, 42), n => n - 1 == machine ? "آلة هنا" : n - 1 == wrong ? "خطأ هنا" : $"سطر {n}");
        arabic.Events[latin].Text = $"Left in English {latin + 1}";
        var bazarr = Beside(film, ".ar.srt", Doc(arabic.Events.Where((_, i) => !ids.Take(3).Contains(i))));
        using var fake = new FakeAi
        {
            Translate = t => Regex.IsMatch(t, @"^Line \d+$") ? "English " + t : "عربي " + t,
            Review = (_, ar) => ar.Contains("آلة") ? "machine" : ar.Contains("خطأ") || !Regex.IsMatch(ar, @"\p{IsArabic}") ? "wrong" : "ok",
        };
        var (r, log) = await Prepare(film, Tools(fake, dir, new FakeSpeech(dir, new SpeechMap(talk, 1440))), original: "jpn");

        Assert.True(r.Complete, string.Join("\n", log));
        Assert.Equal(bazarr, Assert.Single(r.Sidecars).Path);
        Assert.Equal("English (AI)", r.Tracks.Single(t => t.Language == "eng").Title);
        var ar = r.Tracks.Single(t => t.Language == "ara");
        Assert.Equal("Arabic", ar.Title); // people's lines are most of it
        var lines = Made(ar).Events.Select(e => Plain(e.Text)).ToList();
        Assert.Equal(talk.Count, lines.Count);
        foreach (var i in ids.Take(3).Append(machine).Append(latin)) Assert.Contains($"عربي English Line {i + 1}", lines);
        Assert.Contains("خطأ هنا", lines);
        Assert.DoesNotContain(lines, l => l.Contains("آلة") || l.StartsWith("Left in English"));
    }

    [Fact]
    public async Task PeoplesArabic_BesideEnglishLinesFromSpeech_StaysPeoples()
    {
        // Bazarr's English misses three lines, filled from what's said: the English is people's (most of it), but the Arabic
        // lines beside those three aren't judged by whisper's words.
        var dir = TestEnv.NewDir("made-review-heard-lines");
        var talk = ListenTests.Talk(38);
        var gone = Alone(talk, 3);
        Assert.Equal(3, gone.Count);
        var film = Film(dir, "eng");
        Beside(film, ".en.srt", Doc(ListenTests.Lines(talk, 40).Events.Where((_, i) => !gone.Contains(i))));
        Beside(film, ".ar.srt", Arabic(ListenTests.Lines(talk, 41)));
        var heard = Doc(talk.Select((s, i) => ListenTests.Line(s.Start, s.End, $"Heard line {i + 1}")));
        using var fake = new FakeAi { Translate = t => "عربي " + t, Review = (en, _) => en.Contains("Heard") ? "wrong" : "ok" };
        var (r, log) = await Prepare(film, Tools(fake, dir, new FakeSpeech(dir, new SpeechMap(talk, 1440), (heard, "eng"))));

        Assert.True(r.Complete, string.Join("\n", log));
        var en = r.Tracks.Single(t => t.Language == "eng");
        Assert.Equal("English", en.Title);
        Assert.Equal(gone.Select(i => $"Heard line {i + 1}"), Made(en).Events.Where(e => e.Text.StartsWith("Heard")).Select(e => e.Text));
        Assert.Contains(fake.Users, u => u.Contains("EN: Heard line")); // asked about, and called wrong
        var ar = r.Tracks.Single(t => t.Language == "ara");
        Assert.Equal("Arabic", ar.Title);
        Assert.Equal(talk.Count, Made(ar).Events.Count);
        Assert.All(Made(ar).Events, e => Assert.StartsWith("سطر", Plain(e.Text)));
    }

    [Fact]
    public async Task AnEnglishMadeFromPeoplesArabic_HasItsHolesFromWhatsSaid_AndTheArabicFromThem()
    {
        // An English film with no subtitles of its own and Bazarr's Arabic missing three lines: the English is made from that
        // Arabic, what's said where it has no line is written down there, and the Arabic's three are translated from those.
        var dir = TestEnv.NewDir("made-arabic-holes");
        var talk = ListenTests.Talk(38);
        var gone = Alone(talk, 3);
        Assert.Equal(3, gone.Count);
        var film = Film(dir, "eng");
        Beside(film, ".ar.srt", Doc(Arabic(ListenTests.Lines(talk, 39)).Events.Where((_, i) => !gone.Contains(i))));
        var heard = Doc(talk.Select((s, i) => ListenTests.Line(s.Start, s.End, $"Said line {i + 1}")));
        var speech = new FakeSpeech(dir, new SpeechMap(talk, 1440), (heard, "eng"));
        using var fake = new FakeAi { Translate = English };
        var (r, log) = await Prepare(film, Tools(fake, dir, speech));

        Assert.True(r.Complete, string.Join("\n", log));
        Assert.Equal(1, speech.Transcribed);
        var en = r.Tracks.Single(t => t.Language == "eng");
        Assert.Equal("English (AI)", en.Title); // the AI wrote most of it
        var english = Made(en).Events.Select(e => e.Text).ToList();
        Assert.Equal(talk.Count, english.Count);
        Assert.Equal(gone.Select(i => $"Said line {i + 1}"), english.Where(t => t.StartsWith("Said")));
        var ar = r.Tracks.Single(t => t.Language == "ara");
        Assert.Equal("Arabic", ar.Title);
        var arabic = Made(ar).Events.Select(e => Plain(e.Text)).ToList();
        Assert.Equal(talk.Count, arabic.Count);
        Assert.Equal(gone.Select(i => $"عربي Said line {i + 1}"), arabic.Where(t => t.StartsWith("عربي")));

        // Bazarr's Arabic has only every third line: most of the English is what's said, and it's named so.
        var dir2 = TestEnv.NewDir("made-arabic-holes-most");
        var film2 = Film(dir2, "eng");
        Beside(film2, ".ar.srt", Doc(Arabic(ListenTests.Lines(talk, 39)).Events.Where((_, i) => i % 3 == 0)));
        var (r2, log2) = await Prepare(film2, Tools(fake, dir2, new FakeSpeech(dir2, new SpeechMap(talk, 1440), (heard, "eng"))));
        Assert.Contains(log2, l => l.StartsWith("  English subtitles: translated by the AI from Arabic") && l.EndsWith(" lines from speech"));
        Assert.Equal("English (from speech)", r2.Tracks.Single(t => t.Language == "eng").Title);
    }
}
