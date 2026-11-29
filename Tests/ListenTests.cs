using System.Diagnostics;
using System.Text.Json;
using Any2Hevc.Ai;
using Any2Hevc.Subs;
using Xunit;
using Xunit.Abstractions;

namespace Any2Hevc.Tests;

/// <summary>Runs on samples of real files kept outside the repo (ANY2HEVC_CALIB_DIR): sNN\a.wav.vad2.json, en.srt, ar.srt.</summary>
public sealed class CalibFactAttribute : FactAttribute
{
    public CalibFactAttribute()
    {
        if (Environment.GetEnvironmentVariable("ANY2HEVC_CALIB_DIR") is not { Length: > 0 } d || !Directory.Exists(d))
            Skip = "set ANY2HEVC_CALIB_DIR to the calibration samples";
    }
}

public class ListenCalibration
{
    readonly ITestOutputHelper _out;
    public ListenCalibration(ITestOutputHelper o) => _out = o;

    [CalibFact]
    public void RealSamples_GetTheMeasuredVerdicts()
    {
        var root = Environment.GetEnvironmentVariable("ANY2HEVC_CALIB_DIR")!;
        var wrong = new List<string>();
        foreach (var d in Directory.GetDirectories(root, "s*").OrderBy(x => x))
        {
            var vad = Path.Combine(d, "a.wav.vad2.json");
            if (!File.Exists(vad) || !File.Exists(Path.Combine(d, "ar.srt"))) continue;
            var spans = JsonSerializer.Deserialize<double[][]>(File.ReadAllText(vad))!.Select(s => new Span(s[0], s[1])).ToList();
            var speech = new SpeechMap(spans, (new FileInfo(Path.Combine(d, "a.wav")).Length - 44) / 32000.0);
            var ar = SubtitleDoc.Load(Path.Combine(d, "ar.srt"));
            var en = SubtitleDoc.Load(Path.Combine(d, "en.srt"));
            var name = Path.GetFileName(d);
            ListenResult Run(string what, SubtitleDoc doc, SubtitleDoc? reference)
            {
                var t = Stopwatch.StartNew();
                var r = Listen.Check(doc, speech, reference);
                _out.WriteLine($"{name} {what,-14} {r.Verdict,-12} offset {r.Offset,6:+0.00;-0.00} ratio {r.Ratio:0.0000} pieces {r.Pieces} z {r.Z,5:0.0} " +
                               $"missing {r.Missing.Count,3} extra {r.Extra.Count,3} {t.ElapsedMilliseconds,5} ms | {r.Summary}");
                return r;
            }
            var a = Run("ar~speech", ar, null);
            Run("ar~en", ar, en);
            Run("en~speech", en, null);
            void Expect(bool ok, string why) { if (!ok) wrong.Add($"{name}: {why} ({a.Summary})"); }
            switch (name)
            {
                case "s00": Expect(a.Verdict is ListenVerdict.WrongEpisode or ListenVerdict.CantTell, "another episode's Arabic"); break;
                case "s01": Expect(a.Verdict == ListenVerdict.InSync && Math.Abs(a.Offset - 0.24) < 0.1, "in sync at about +0.24 s"); break;
                case "s02": Expect(a.Verdict == ListenVerdict.Fixed && Math.Abs(a.Offset - 0.8) < 0.15, "fixed by about +0.8 s"); break;
                case "s03" or "s05" or "s07" or "s08": Expect(a.Verdict == ListenVerdict.InSync, "in sync"); break;
                case "s04": Expect(a.Verdict == ListenVerdict.Fixed && a.Pieces == 2, "fixed in 2 pieces (in sync, then about +3 s)"); break;
                case "s06": Expect(a.Verdict == ListenVerdict.Fixed, "fixed (0.5 s growing to 1.6 s)"); break;
            }
        }
        Assert.True(wrong.Count == 0, string.Join("\n", wrong));
    }
}

public class ListenTests
{
    const double Ntsc = 24000.0 / 1001;

    /// <summary>A generated episode: scenes of talk (utterances of 0.8-4 s, pauses of 0.3-2.8 s) between quiet stretches.</summary>
    internal static List<Span> Talk(int seed, double length = 1440)
    {
        var r = new Random(seed);
        var talk = new List<Span>();
        double t = 5;
        while (t < length - 15)
        {
            double scene = Math.Min(length - 10, t + 30 + 90 * r.NextDouble());
            while (t < scene)
            {
                double d = 0.8 + 3.2 * r.NextDouble();
                talk.Add(new(t, t + d));
                t += d + 0.3 + 2.5 * r.NextDouble();
            }
            t += 5 + 35 * r.NextDouble();
        }
        return talk;
    }

    internal static SubEvent Line(double a, double b, string text) =>
        new() { Start = TimeSpan.FromSeconds(Math.Round(a, 3)), End = TimeSpan.FromSeconds(Math.Round(b, 3)), Text = text };

    /// <summary>
    /// An SRT with a line for each utterance, from a little before it to a little after, each moved by up to ±0.3 s (seeded),
    /// then put where <paramref name="time"/> says (a track made for another cut or frame rate).
    /// </summary>
    internal static SubtitleDoc Lines(IEnumerable<Span> talk, int seed, Func<double, double>? time = null)
    {
        var r = new Random(seed);
        var d = SubtitleDoc.Parse("", ".srt");
        time ??= t => t;
        int i = 0;
        foreach (var s in talk)
        {
            double j = 0.6 * r.NextDouble() - 0.3, a = time(s.Start - 0.1 + j);
            d.Events.Add(Line(a, a + (s.End - s.Start) + 0.3, $"Line {++i}"));
        }
        return d;
    }

    static SpeechMap Heard(List<Span> talk, double length = 1440) => new(talk, length);

    // Every line within half a second of where it belongs (its utterance, a little before it).
    static void AllBack(List<Span> talk, SubtitleDoc d, double within = 0.5)
    {
        Assert.Equal(talk.Count, d.Events.Count);
        var off = talk.Zip(d.Events, (s, e) => e.Start.TotalSeconds - (s.Start - 0.1)).ToList();
        Assert.True(off.All(o => Math.Abs(o) <= within), $"{off.Count(o => Math.Abs(o) > within)} lines off, worst {off.MaxBy(Math.Abs):0.00} s");
    }

    [Fact]
    public void InSync_IsKeptAsItIs()
    {
        var talk = Talk(1);
        var doc = Lines(talk, 1);
        var r = Listen.Check(doc, Heard(talk));
        Assert.Equal(ListenVerdict.InSync, r.Verdict);
        Assert.Same(doc, r.Doc);
        Assert.Equal((1.0, 1), (r.Ratio, r.Pieces));
        Assert.InRange(r.Offset, -0.3, 0.3);
        Assert.True(r.Z >= 4, $"z {r.Z}");
        Assert.Empty(r.Missing);
        Assert.Empty(r.Extra);
        Assert.StartsWith("in sync (", r.Summary);
    }

    [Theory]
    [InlineData(2.5)]
    [InlineData(0.8)]
    [InlineData(-1.7)]
    [InlineData(200)] // the search reaches 5 minutes either way
    public void Offset_IsFixed(double late)
    {
        var talk = Talk(2);
        var doc = Lines(talk, 2, t => t + late);
        var r = Listen.Check(doc, Heard(talk));
        Assert.Equal(ListenVerdict.Fixed, r.Verdict);
        Assert.Equal((1.0, 1), (r.Ratio, r.Pieces));
        Assert.InRange(r.Offset, -late - 0.3, -late + 0.3);
        Assert.NotSame(doc, r.Doc);
        AllBack(talk, r.Doc);
        Assert.StartsWith("fixed: ", r.Summary);
    }

    [Theory]
    [InlineData(25.0, "frame rate x1.0427")] // timed for the PAL release (4% faster), played at NTSC film speed
    [InlineData(24.0, "frame rate x1.0010")] // timed for 24 fps (1.4 s by the end of the episode)
    public void FrameRate_IsFixed(double timedFor, string rate)
    {
        var talk = Talk(3);
        var r = Listen.Check(Lines(talk, 3, t => t * Ntsc / timedFor), Heard(talk));
        Assert.Equal(ListenVerdict.Fixed, r.Verdict);
        Assert.Equal(timedFor / Ntsc, r.Ratio, 9);
        AllBack(talk, r.Doc);
        Assert.Contains(rate, r.Summary);
    }

    [Fact]
    public void AnotherFrameRate_MustFitClearlyBetter()
    {
        // 0.07% slow, which no frame rate makes: 24 against 23.976 fps (0.1%) fits it a little better than no stretch
        // (z +0.6), not clearly, so the track isn't stretched; it is fixed in pieces.
        var talk = Talk(1);
        var r = Listen.Check(Lines(talk, 1, t => t * 1.0007), Heard(talk));
        Assert.Equal(ListenVerdict.Fixed, r.Verdict);
        Assert.Equal(1.0, r.Ratio);
    }

    [Fact]
    public void CutPartWay_IsFixedInTwoPieces()
    {
        // In sync for half the episode, then 2 s late (an ad break the release cut differently).
        var talk = Talk(4);
        var doc = Lines(talk, 4, t => t < 720 ? t : t + 2);
        var r = Listen.Check(doc, Heard(talk));
        Assert.Equal(ListenVerdict.Fixed, r.Verdict);
        Assert.Equal(2, r.Pieces);
        AllBack(talk, r.Doc);
        // The half in sync is left exactly where it was (what it measured is the detection's lead).
        int half = talk.Count(s => s.Start < 700);
        Assert.Equal(doc.Events.Take(half).Select(e => e.Start), r.Doc.Events.Take(half).Select(e => e.Start));
        Assert.Matches(@"^fixed: 2 pieces, \+0\.0 s then -2\.\d s", r.Summary);
    }

    [Fact]
    public void ATrackOfUnder40Lines_IsNeverCut()
    {
        // A piece is 20 lines at least, so 39 lines keep one offset for all: here the last 9 are 3 s late. The talk is sparse
        // (2 s, then 4-10 s of quiet), so those 9 would be worth a cut of their own if a piece could be that small.
        var rnd = new Random(8);
        var few = new List<Span>();
        for (double t = 5; few.Count < 39; t += 6 + 6 * rnd.NextDouble()) few.Add(new(t, t + 2));
        var doc = Lines(few, 8, t => t < few[30].Start - 0.5 ? t : t + 3);
        var r = Listen.Check(doc, Heard(few, few[^1].End + 10));
        Assert.Equal((ListenVerdict.InSync, 1), (r.Verdict, r.Pieces));
    }

    [Fact]
    public void WrongEpisode_IsCalled()
    {
        var doc = Lines(Talk(7), 7);
        var r = Listen.Check(doc, Heard(Talk(8)));
        Assert.Equal(ListenVerdict.WrongEpisode, r.Verdict);
        Assert.True(r.Z < 3, $"z {r.Z}");
        Assert.Same(doc, r.Doc);
        Assert.Equal((0.0, 1.0, 0), (r.Offset, r.Ratio, r.Pieces));
        Assert.StartsWith("wrong episode? (z ", r.Summary);

        // A chance peak between 3 and 4 is neither a match nor a clear miss.
        var maybe = Listen.Check(Lines(Talk(15), 15), Heard(Talk(16)));
        Assert.InRange(maybe.Z, 3, 4);
        Assert.Equal(ListenVerdict.CantTell, maybe.Verdict);
    }

    [Fact]
    public void TooLittle_CantTell()
    {
        var talk = Talk(9);
        // 19 lines, even in sync, could line up anywhere.
        var few = Listen.Check(Lines(talk.Take(19), 9), Heard(talk));
        Assert.Equal(ListenVerdict.CantTell, few.Verdict);
        Assert.Equal("can't tell: 19 lines of dialogue", few.Summary);
        // No wrong episode called on 60 lines (under 100, and under 10 minutes of them): too few to have shown a peak.
        var some = Listen.Check(Lines(Talk(10).Take(60), 10), Heard(talk));
        Assert.True(some.Z < 3, $"z {some.Z}");
        Assert.Equal(ListenVerdict.CantTell, some.Verdict);
        Assert.Contains("too few lines", some.Summary);
        // Nor on speech heard in under a tenth of the file.
        var quiet = Listen.Check(Lines(Talk(13), 13), Heard(talk.Where((s, i) => i % 12 == 0).ToList()));
        Assert.True(quiet.Z < 3, $"z {quiet.Z}");
        Assert.Equal(ListenVerdict.CantTell, quiet.Verdict);
        Assert.Contains("too little speech", quiet.Summary);
    }

    [Fact]
    public void MissingLines_AreFound()
    {
        var talk = Talk(11);
        var doc = Lines(talk, 11);
        var gone = new[] { 30, 31, 90, 150, 200 }.Where(i => talk[i].End - talk[i].Start >= 1).ToList();
        foreach (var i in gone.OrderDescending()) doc.Events.RemoveAt(i);
        var r = Listen.Check(doc, Heard(talk));
        Assert.Equal(ListenVerdict.InSync, r.Verdict);
        Assert.Equal(gone.Select(i => talk[i]), r.Missing);
        Assert.EndsWith($", {gone.Count} missing", r.Summary);

        // Under a second of speech with no line (a gasp, a name called) is no missing line; two short bits with a pause
        // under 0.3 s between them are one.
        double g = Gap(talk);
        var more = new[] { new Span(g + 3, g + 3.6), new Span(g + 6, g + 6.6), new Span(g + 6.8, g + 7.4) };
        var r2 = Listen.Check(doc, Heard(talk.Concat(more).OrderBy(s => s.Start).ToList()));
        Assert.Equal(gone.Select(i => talk[i]).Append(new Span(g + 6, g + 7.4)).OrderBy(s => s.Start), r2.Missing);
    }

    // A quiet stretch between scenes of 12-30 s (the detection was listening on both sides of it).
    static double Gap(List<Span> talk) => talk.Zip(talk.Skip(1), (a, b) => (a.End, b.Start)).First(g => g.Item2 - g.Item1 is >= 12 and <= 30).End;

    static List<SubEvent> Run(double from, int count, string text) =>
        Enumerable.Range(0, count).Select(k => Line(from + 2 * k, from + 1.5 + 2 * k, $"{text} {k}")).ToList();

    // Three lines nobody says, 4.2 s of them from 1.5 s after someone is heard to 1.3 s before someone is heard again (the
    // detection was listening on both sides): the only kind of extra lines the detection alone judges.
    static (List<SubEvent> Ads, List<Span> Heard) Ads(List<Span> talk, double late = 0)
    {
        double g = Gap(talk);
        var ads = Enumerable.Range(0, 3).Select(k => Line(g + 1.5 + 1.5 * k + late, g + 2.7 + 1.5 * k + late, $"Ad {k}")).ToList();
        return (ads, talk.Append(new Span(g + 7, g + 8)).OrderBy(s => s.Start).ToList());
    }

    [Fact]
    public void ExtraLines_AreFound()
    {
        var talk = Talk(12);
        var doc = Lines(talk, 12);
        var (added, heard) = Ads(talk);
        doc.Events.AddRange(added);
        var r = Listen.Check(doc, Heard(heard));
        Assert.Equal(ListenVerdict.InSync, r.Verdict);
        Assert.Equal(added.Select(e => e.Text), r.Extra.Select(e => e.Text));
        Assert.EndsWith(", 3 extra", r.Summary);

        // Speech just beside each of them (within a second: the detection's pads) counts as theirs.
        var beside = added.Select(e => new Span(e.End.TotalSeconds + 0.2, e.End.TotalSeconds + 0.4));
        Assert.Empty(Listen.Check(doc, Heard(heard.Concat(beside).OrderBy(s => s.Start).ToList())).Extra);

        // The detection alone doesn't judge them where it may have gone deaf (under music or screams it hears nobody for half
        // a minute): nobody heard for over 2 s after them, or before them, or lines over 5 s.
        double g = Gap(talk);
        SpeechMap And(Span s) => Heard(talk.Append(s).OrderBy(x => x.Start).ToList());
        Assert.Empty(Listen.Check(doc, Heard(talk)).Extra);
        var later = Lines(talk, 12);
        later.Events.AddRange(Ads(talk, late: 3.5).Ads);
        Assert.Empty(Listen.Check(later, And(new Span(g + 10.5, g + 11.5))).Extra);
        var spread = Lines(talk, 12);
        spread.Events.AddRange(added.Select((e, k) => Line(e.Start.TotalSeconds + 0.5 * k, e.End.TotalSeconds + 0.5 * k, e.Text)));
        Assert.Empty(Listen.Check(spread, And(new Span(g + 8.5, g + 9.5))).Extra);

        // Two in a row are kept: the detection misses a whisper now and then.
        doc.Events.RemoveAt(doc.Events.Count - 1);
        Assert.Empty(Listen.Check(doc, Heard(heard)).Extra);
    }

    [Fact]
    public void ExtraLines_AfterAFix_AreTheFixedTracksOwn()
    {
        var talk = Talk(12);
        var doc = Lines(talk, 12, t => t + 2.5);
        var (added, heard) = Ads(talk, late: 2.5);
        doc.Events.AddRange(added);
        var r = Listen.Check(doc, Heard(heard));
        Assert.Equal(ListenVerdict.Fixed, r.Verdict);
        Assert.Equal(3, r.Extra.Count);
        Assert.All(r.Extra, e => Assert.Contains(e, r.Doc.Events));
    }

    [Fact]
    public void UnheardLines_InASongLongStretch_AreNotExtra()
    {
        // An opening song typed as plain lines (no ♪) over 90 s the detection heard nothing in: lyrics, not extra lines.
        var talk = Talk(13).Where(s => s.Start is < 300 or > 390).ToList();
        var doc = Lines(talk, 13);
        doc.Events.AddRange(Run(302, 20, "Lyric").Select((e, k) => Line(302 + 4 * k, 305.5 + 4 * k, e.Text)));
        var r = Listen.Check(doc, Heard(talk));
        Assert.Equal(ListenVerdict.InSync, r.Verdict);
        Assert.Empty(r.Extra);
    }

    [Fact]
    public void UnheardLines_WhereTheDetectionMissesALot_AreNotExtra()
    {
        // A quiet film: the detection missed a third of the speech, so a few unheard lines in a row are its own misses.
        var talk = Talk(14);
        var r = new Random(14);
        var heard = talk.Where(_ => r.NextDouble() > 0.35).ToList();
        var check = Listen.Check(Lines(talk, 14), Heard(heard));
        Assert.Equal(ListenVerdict.InSync, check.Verdict);
        Assert.Empty(check.Extra);
    }

    [Fact]
    public void UnheardLines_WithTheReferencesLinesNearThem_AreNotExtra()
    {
        // Arabic lines nobody was heard saying, 7.5 s of them in a quiet stretch of 12-30 s: too long for the detection alone
        // to judge, extra against a checked English with no line there, real where it has lines too (a song it subtitles).
        var talk = Talk(15);
        var english = Lines(talk, 16);
        var arabic = Lines(talk, 15);
        var song = Run(Gap(talk) + 2, 4, "Song");
        arabic.Events.AddRange(song);
        Assert.Empty(Listen.Check(arabic, Heard(talk)).Extra);
        Assert.Equal(4, Listen.Check(arabic, Heard(talk), english).Extra.Count);
        english.Events.AddRange(song.Select(e => e.Clone()));
        var r = Listen.Check(arabic, Heard(talk), english);
        Assert.Equal(ListenVerdict.InSync, r.Verdict);
        Assert.Empty(r.Extra);
    }

    static SubtitleDoc Srt(params SubEvent[] events)
    {
        var d = SubtitleDoc.Parse("", ".srt");
        d.Events.AddRange(events);
        return d;
    }

    [Theory]
    [InlineData("Where were you?", 2, true)]
    [InlineData("MARA: Where were you?", 2, true)] // the label goes, the words stay
    [InlineData("♪ Under the sea ♪", 2, false)]
    [InlineData("♫ la la", 2, false)]
    [InlineData("[door creaks]", 2, false)]
    [InlineData("(SIGHS)", 2, false)]
    [InlineData("{\\an8}Konoha Academy", 2, false)]
    [InlineData("{\\pos(960,900)}A sign at the bottom", 2, false)]
    [InlineData("<i></i>", 2, false)]
    [InlineData("A line on screen for 13 s", 13, false)]
    [InlineData("A line that ends where it starts", 0, false)]
    public void Dialogue_InAnSrt(string text, double seconds, bool spoken)
    {
        var d = Srt(Line(10, 10 + seconds, text));
        Assert.Equal(spoken, Listen.IsDialogue(d.Events[0], d));
    }

    const string AssHead = "[Script Info]\nScriptType: v4.00+\nPlayResX: 1920\nPlayResY: 1080\n\n[V4+ Styles]\n" +
        "Format: Name, Fontname, Fontsize, PrimaryColour, SecondaryColour, OutlineColour, BackColour, Bold, Italic, Underline, StrikeOut, ScaleX, ScaleY, Spacing, Angle, BorderStyle, Outline, Shadow, Alignment, MarginL, MarginR, MarginV, Encoding\n" +
        "Style: Default,Arial,60,&H00FFFFFF,&H000000FF,&H00000000,&H00000000,0,0,0,0,100,100,0,0,1,2,0,2,10,10,10,1\n" +
        "Style: Top,Arial,40,&H00FFFFFF,&H000000FF,&H00000000,&H00000000,0,0,0,0,100,100,0,0,1,2,0,8,10,10,10,1\n" +
        "Style: OP Romaji,Arial,50,&H00FFFFFF,&H000000FF,&H00000000,&H00000000,0,0,0,0,100,100,0,0,1,2,0,2,10,10,10,1\n" +
        "Style: Signs,Arial,50,&H00FFFFFF,&H000000FF,&H00000000,&H00000000,0,0,0,0,100,100,0,0,1,2,0,2,10,10,10,1\n" +
        "Style: Ed,Arial,60,&H00FFFFFF,&H000000FF,&H00000000,&H00000000,0,0,0,0,100,100,0,0,1,2,0,2,10,10,10,1\n\n" +
        "[Events]\nFormat: Layer, Start, End, Style, Name, MarginL, MarginR, MarginV, Effect, Text\n";

    static string Stamp(double s)
    {
        var t = TimeSpan.FromSeconds(Math.Round(s, 2));
        return $"{(int)t.TotalHours}:{t.Minutes:00}:{t.Seconds:00}.{t.Milliseconds / 10:00}";
    }

    static string Event(double a, double b, string style, string text, string name = "", string effect = "", bool comment = false) =>
        $"{(comment ? "Comment" : "Dialogue")}: 0,{Stamp(a)},{Stamp(b)},{style},{name},0,0,0,{effect},{text}\n";

    [Theory]
    [InlineData("Default", "Tanjiro", "", "Let's go!", false, true)]
    [InlineData("Ed", "", "", "Brother!", false, true)] // a character's style, not the ending song
    [InlineData("Default", "", "", "[a note, in a styled release]", false, true)] // its brackets are songs and thoughts
    [InlineData("Top", "", "", "A sign at the top", false, false)]
    [InlineData("OP Romaji", "", "", "Kimi no na wa", false, false)]
    [InlineData("Signs", "", "", "Ramen shop", false, false)]
    [InlineData("Default", "Song", "", "Sung words", false, false)]
    [InlineData("Default", "", "karaoke", "Sung words", false, false)]
    [InlineData("Default", "", "template syl", "Sung words", false, false)] // a karaoke templater's line
    [InlineData("Default", "", "", "{\\k20}Ka{\\k30}ra{\\k25}oke", false, false)]
    [InlineData("Default", "", "", "{\\move(10,10,500,10)}A moving sign", false, false)]
    [InlineData("Default", "", "", "A translator's note", true, false)]
    public void Dialogue_InStyledAss(string style, string name, string effect, string text, bool comment, bool spoken)
    {
        var d = SubtitleDoc.Parse(AssHead + Event(10, 12, style, text, name, effect, comment) + Event(20, 22, "Default", "Another line"), ".ass");
        Assert.Equal(spoken, Listen.IsDialogue(d.Events[0], d));
    }

    // Quiet stretches between scenes of 12-30 s.
    static List<(double From, double To)> Gaps(List<Span> talk) =>
        talk.Zip(talk.Skip(1), (a, b) => (a.End, b.Start)).Where(g => g.Item2 - g.Item1 is >= 12 and <= 30).ToList();

    static SubtitleDoc AssLines(List<Span> talk, int seed, Func<double, double>? time = null, string extra = "", string style = "Default")
    {
        var srt = Lines(talk, seed, time);
        return SubtitleDoc.Parse(AssHead + string.Concat(srt.Events.Select(e => Event(e.Start.TotalSeconds, e.End.TotalSeconds, style, e.Text, "Tanjiro"))) + extra, ".ass");
    }

    [Fact]
    public void LyricsSignsAndKaraoke_AreNeverExtraNorMissing()
    {
        var talk = Talk(21);
        var gaps = Gaps(talk);
        var (quiet, sung) = (gaps[0].From + 2, gaps[1].From + 2);
        var extra = new System.Text.StringBuilder();
        // Unheard: a song style, signs on top and karaoke, in a stretch nobody speaks in.
        for (int k = 0; k < 4; k++)
        {
            extra.Append(Event(quiet + 2 * k, quiet + 1.5 + 2 * k, "OP Romaji", $"Lyric {k}"));
            extra.Append(Event(quiet + 2 * k, quiet + 1.5 + 2 * k, "Default", $"{{\\an8}}Sign {k}"));
            extra.Append(Event(quiet + 2 * k, quiet + 1.5 + 2 * k, "Default", $"{{\\k20}}Ka{{\\k30}}ra {k}"));
        }
        // Heard: singing is speech to the voice detection, and a song line is over it.
        var heard = talk.ToList();
        for (int k = 0; k < 4; k++)
        {
            extra.Append(Event(sung + 2 * k, sung + 1.9 + 2 * k, "OP Romaji", $"Sung {k}"));
            heard.Add(new(sung + 2 * k, sung + 1.9 + 2 * k));
        }
        var doc = AssLines(talk, 21, extra: extra.ToString());
        var r = Listen.Check(doc, Heard(heard.OrderBy(s => s.Start).ToList()));
        Assert.Equal(ListenVerdict.InSync, r.Verdict);
        Assert.Empty(r.Extra);
        Assert.Empty(r.Missing);
    }

    [Fact]
    public void AgainstACheckedTrack_InSyncIsTighter()
    {
        var talk = Talk(22);
        var english = Lines(talk, 22);
        var arabic = Lines(talk, 22, t => t + 0.2); // the English's own timing, 0.2 s late
        Assert.Equal(ListenVerdict.InSync, Listen.Check(arabic, Heard(talk)).Verdict); // within the voice detection's ±0.3 s
        var r = Listen.Check(arabic, Heard(talk), english);
        Assert.Equal(ListenVerdict.Fixed, r.Verdict);
        Assert.Equal(-0.2, r.Offset, 2);
        Assert.All(r.Doc.Events.Zip(english.Events), p => Assert.InRange((p.First.Start - p.Second.Start).TotalSeconds, -0.011, 0.011));
    }

    [Fact]
    public void Retime_MovesOnlyTheTimes_AndNeverChangesTheInput()
    {
        var talk = Talk(23);
        // 3 s late, with a sign at the very start (moved before 0: held at 0) and a comment.
        var doc = AssLines(talk, 23, t => t + 3, Event(1, 2.5, "Top", "{\\fad(200,200)}Episode 1") + Event(500, 501, "Default", "note", comment: true));
        var before = doc.ToAss();
        var r = Listen.Check(doc, Heard(talk));
        Assert.Equal(ListenVerdict.Fixed, r.Verdict);
        Assert.Equal(before, doc.ToAss());
        Assert.Equal(doc.AssHeader, r.Doc.AssHeader);
        int si = Array.IndexOf(doc.AssFormat, "Start"), ei = Array.IndexOf(doc.AssFormat, "End");
        double moved = (r.Doc.Events[^1].Start - doc.Events[^1].Start).TotalSeconds; // the comment, at 500 s
        Assert.InRange(moved, -3.3, -2.7);
        foreach (var (a, b) in doc.Events.Zip(r.Doc.Events))
        {
            Assert.Equal((a.Text, a.IsComment), (b.Text, b.IsComment));
            Assert.Equal(a.AssFields!.Where((_, i) => i != si && i != ei), b.AssFields!.Where((_, i) => i != si && i != ei));
            double at = a.Start.TotalSeconds + moved;
            if (at < 0) Assert.Equal(TimeSpan.Zero, b.Start); // held at 0
            else
            {
                Assert.Equal(at, b.Start.TotalSeconds, 3);
                Assert.Equal(a.End - a.Start, b.End - b.Start);
            }
        }
    }

    // Utterances of a second or more with a second's pause around them, where a removed line leaves only speech.
    static List<int> Lonely(List<Span> talk, int count) =>
        Enumerable.Range(1, talk.Count - 2).Where(i => talk[i].End - talk[i].Start >= 1 && talk[i].Start - talk[i - 1].End >= 1 && talk[i + 1].Start - talk[i].End >= 1)
            .Where((_, k) => k % 7 == 3).Take(count).ToList();

    [Fact]
    public void Fill_AddsWhatWasHeardWhereNoLineIs()
    {
        var talk = Talk(24);
        var gone = Lonely(talk, 3);
        var heard = Srt(talk.Select((s, i) => Line(s.Start, s.End, $"Heard {i}")).ToArray());
        // Heard as one with the end of the line before it, which the track has: its own words again, not added, though its
        // middle is in the stretch with no line.
        int k = gone[1];
        double from = talk[k - 1].End - 0.3;
        heard.Events[k] = Line(from, talk[k].Start + talk[k].End - from, "Heard twice");
        // Words heard where the voice detection heard nobody: not a missing stretch, not added.
        heard.Events.Add(Line(Gap(talk) + 2, Gap(talk) + 4, "Heard in the quiet"));

        var srt = Lines(talk, 24);
        foreach (var i in gone.OrderDescending()) srt.Events.RemoveAt(i);
        var r = Listen.Check(srt, Heard(talk));
        Assert.Equal(gone.Count, r.Missing.Count);
        var before = srt.ToSrt();
        var filled = Listen.Fill(srt, r.Missing, heard);
        Assert.Equal(before, srt.ToSrt());
        Assert.Equal(gone.Where(i => i != k).Select(i => $"Heard {i}"), filled.Events.Where(e => e.Text.StartsWith("Heard")).Select(e => e.Text));
        Assert.Equal(srt.Events.Count + gone.Count - 1, filled.Events.Count);
        Assert.Equal(filled.Events.Select(e => e.Start).Order(), filled.Events.Select(e => e.Start));

        // In an ASS, an added line looks like the dialogue around it, with no speaker of its own.
        var ass = AssLines(talk, 24, style: "Ed");
        foreach (var i in gone.OrderDescending()) ass.Events.RemoveAt(i);
        var added = Listen.Fill(ass, Listen.Check(ass, Heard(talk)).Missing, heard).Events.Single(e => e.Text == $"Heard {gone[0]}");
        string Field(SubEvent e, string name) => e.AssFields![Array.IndexOf(ass.AssFormat, name)];
        Assert.Equal("Ed", Field(added, "Style"));
        Assert.Equal("", Field(added, "Name")); // the lines around it are Tanjiro's

        // With no dialogue to look like (only a sign), the default style.
        var signs = SubtitleDoc.Parse(AssHead + Event(1, 3, "Signs", "Ramen shop"), ".ass");
        var lone = Listen.Fill(signs, new[] { new Span(10, 12) }, Srt(Line(10, 12, "Hello"))).Events.Single(e => e.Text == "Hello");
        Assert.Equal(("Default", "0", ""), (Field(lone, "Style"), Field(lone, "MarginV"), Field(lone, "Effect")));
    }

    [Fact]
    public void VoiceDetection_IsReadInCentiseconds()
    {
        var spans = Speech.ParseSegments("whisper_vad: detected 2 speech segments\nSpeech segment 0: start = 365.00, end = 512.50\n" +
                                         "Speech segment 1: start = 61234.00, end = 61300.20\n");
        Assert.Equal(new[] { new Span(3.65, 5.125), new Span(612.34, 613.002) }, spans);
    }

    [Fact]
    public void ATwoHourFilm_IsCheckedInUnderTwoSeconds()
    {
        var rnd = new Random(25);
        var talk = new List<Span>();
        double t = 10;
        for (int i = 0; i < 2500; i++)
        {
            double d = 0.8 + 2 * rnd.NextDouble();
            talk.Add(new(t, t + d));
            t += d + 0.3 + 1.5 * rnd.NextDouble();
        }
        // The detection splits every fifth utterance at a breath: 3,000 stretches.
        var heard = talk.SelectMany((s, i) => i % 5 == 0
            ? new[] { new Span(s.Start, (s.Start + s.End) / 2 - 0.05), new Span((s.Start + s.End) / 2 + 0.05, s.End) } : new[] { s }).ToList();
        Assert.Equal(3000, heard.Count);
        var doc = Lines(talk, 25, x => x + 1.3);
        Listen.Check(Lines(talk.Take(40), 1), new SpeechMap(heard, t)); // compiled before it's timed
        var watch = Stopwatch.StartNew();
        var r = Listen.Check(doc, new SpeechMap(heard, t + 10));
        watch.Stop();
        Assert.Equal(ListenVerdict.Fixed, r.Verdict);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(2), $"{watch.ElapsedMilliseconds} ms");
    }

    [Fact]
    public void LinesThatFitNowhere_AreNoPieceOfTheirOwn()
    {
        // The ending song typed as plain lines after the last, busy scene, with no speech under it. Moved 20 s earlier they'd
        // overlap that scene's talk, but nowhere do they line up with speech: they stay with the track, which is in sync.
        var talk = Talk(26).Where(s => s.End < 1290).ToList();
        for (double t = 1300; t < 1338; t += 2.3) talk.Add(new(t, t + 2));
        var doc = Lines(talk, 26);
        doc.Events.AddRange(Enumerable.Range(0, 25).Select(k => Line(1342 + 3.5 * k, 1345.4 + 3.5 * k, $"Lyric {k}")));
        var r = Listen.Check(doc, Heard(talk));
        Assert.Equal(ListenVerdict.InSync, r.Verdict);
        Assert.Same(doc, r.Doc);
    }

    [Theory]
    [InlineData(31)]
    [InlineData(33)]
    public void APieceWithASongInIt_IsStillAPiece(int seed)
    {
        // A cold open, the opening song typed as plain lines (no speech under it), then the episode; the detection misses half
        // the talk up to 450 s and hears things that aren't there. The track is in sync up to 700 s, then 3 s late. The first
        // piece stands out little (z under 3), but its lines fit best where they are: it keeps them there.
        var r = new Random(seed);
        var talk = Talk(seed).Where(s => s.Start is < 55 or > 150).ToList();
        var heard = talk.Where(s => s.Start is > 450 or < 55 || r.NextDouble() < 0.5).ToList();
        for (double t = 150; t < 450; t += 7 + 10 * r.NextDouble()) heard.Add(new(t, t + 1 + r.NextDouble()));
        var doc = Lines(talk, seed, t => t < 700 ? t : t + 3);
        doc.Events.InsertRange(talk.Count(s => s.Start < 55), Enumerable.Range(0, 20).Select(k => Line(62 + 4 * k, 65.8 + 4 * k, $"Lyric {k}")));
        var check = Listen.Check(doc, Heard(heard.OrderBy(s => s.Start).ToList()));
        Assert.Equal(ListenVerdict.Fixed, check.Verdict);
        Assert.Matches(@"^fixed: 2 pieces, \+0\.0 s then -3\.\d s", check.Summary);
    }
}

[Collection("ffmpeg")] // one test sets CUDA_VISIBLE_DEVICES for the whole process (to another value that hides the card)
public class VoiceDetectionTests
{
    // A stand-in voice detection where the release puts it: it writes down how it was run and prints two segments (in
    // centiseconds, one on each stream).
    static string StandIn(string dir, int exitCode = 0)
    {
        var calls = Path.Combine(dir, "calls.txt");
        var exe = AiServerFixTests.StandIn(dir, "vad", $$"""
            class P {
                static int Main(string[] a) {
                    System.IO.File.AppendAllText(@"{{calls}}", string.Join(" ", a) + " | CUDA " + System.Environment.GetEnvironmentVariable("CUDA_VISIBLE_DEVICES") + "\n");
                    System.Console.WriteLine("Speech segment 0: start = 150.00, end = 420.00");
                    System.Console.Error.WriteLine("Speech segment 1: start = 600.50, end = 1000.00");
                    return {{exitCode}};
                }
            }
            """);
        var release = Path.Combine(dir, "speech", $"{Speech.Tag}-cpu");
        Directory.CreateDirectory(Path.Combine(release, "Release"));
        File.Copy(exe, Path.Combine(release, "Release", "whisper-vad-speech-segments.exe"));
        File.WriteAllText(Path.Combine(release, ".complete"), Speech.Tag);
        return calls;
    }

    static string[] Calls(string calls) => File.Exists(calls) ? File.ReadAllLines(calls) : Array.Empty<string>();

    // The samples of a 16-bit WAV, wherever its data starts (ffmpeg writes a LIST chunk before it).
    static short[] Samples(string wav)
    {
        var b = File.ReadAllBytes(wav);
        int i = 12;
        while (System.Text.Encoding.ASCII.GetString(b, i, 4) != "data") i += 8 + BitConverter.ToInt32(b, i + 4);
        int n = BitConverter.ToInt32(b, i + 4) / 2;
        return Enumerable.Range(0, n).Select(k => BitConverter.ToInt16(b, i + 8 + 2 * k)).ToArray();
    }

    [Fact]
    public async Task TheWav_IsOnTheFilesTimeline_AndMadeOnce()
    {
        TestEnv.Init();
        var dir = TestEnv.NewDir("speech-wav");
        // The sound starts 1.5 s after the picture.
        var video = Path.Combine(dir, "late.mkv");
        MediaBuilder.Run(new[] { "-y", "-f", "lavfi", "-i", "testsrc2=size=160x120:rate=25:duration=6", "-itsoffset", "1.5", "-f", "lavfi",
            "-i", "sine=frequency=700:duration=4", "-map", "0", "-map", "1", "-c:v", "libx264", "-preset", "ultrafast", "-c:a", "flac", video });
        var work = Path.Combine(dir, "work");

        var wav = await Speech.WavAsync(video, 1, work, default);
        var s = Samples(wav);
        Assert.InRange(s.Length / 16000.0, 5.4, 5.6);
        Assert.All(s.Take(16000 * 14 / 10), v => Assert.Equal(0, v)); // silence where nothing is said yet
        Assert.True(s.Skip(16000 * 16 / 10).Take(16000 * 3).Average(v => Math.Abs((double)v)) > 1000);

        // Voice detection and speech-to-text share it: not made again.
        var made = File.GetLastWriteTimeUtc(wav);
        Assert.Equal(wav, await Speech.WavAsync(video, 1, work, default));
        Assert.Equal(made, File.GetLastWriteTimeUtc(wav));
        // One cut off (no mark that it is whole) or made from another file is made again.
        File.Delete(wav + ".done");
        File.SetLastWriteTimeUtc(wav, made.AddHours(-1));
        await Speech.WavAsync(video, 1, work, default);
        Assert.NotEqual(made.AddHours(-1), File.GetLastWriteTimeUtc(wav));
        made = File.GetLastWriteTimeUtc(wav);
        File.SetLastWriteTimeUtc(wav, made.AddHours(-1));
        File.SetLastWriteTimeUtc(video, File.GetLastWriteTimeUtc(video).AddMinutes(1));
        await Speech.WavAsync(video, 1, work, default);
        Assert.NotEqual(made.AddHours(-1), File.GetLastWriteTimeUtc(wav));
    }

    [AiServerFixTests.WindowsFact]
    public async Task VoiceDetection_RunsOnTheCpuWithSileroOnly_OnTheSubtitlesTimeline()
    {
        TestEnv.Init();
        var dir = TestEnv.NewDir("speech-vad");
        var calls = StandIn(dir);
        // A transport stream starting at 10 s or so, as broadcasts do.
        var video = Path.Combine(dir, "late.ts");
        MediaBuilder.Run(new[] { "-y", "-f", "lavfi", "-i", "testsrc2=size=160x120:rate=25:duration=12", "-f", "lavfi", "-i", "sine=frequency=700:duration=12",
            "-c:v", "libx264", "-preset", "ultrafast", "-c:a", "aac", "-output_ts_offset", "10", video });
        var p = await Tools.RunAsync(Tools.FFprobe!, new[] { "-v", "error", "-show_entries", "format=start_time", "-of", "default=nw=1:nk=1", video }, default);
        double start = double.Parse(p.StdOut.Trim(), System.Globalization.CultureInfo.InvariantCulture);
        Assert.InRange(start, 9.9, 12);

        var log = new List<string>();
        var fetched = new List<string>();
        var speech = new Speech(dir, new AiHost(dir, log.Add), log.Add) { Fetch = (url, _, _, _, _) => { fetched.Add(url); return Task.CompletedTask; } };
        var work = Path.Combine(dir, "work");
        var was = Environment.GetEnvironmentVariable("CUDA_VISIBLE_DEVICES");
        SpeechMap? map;
        try
        {
            Environment.SetEnvironmentVariable("CUDA_VISIBLE_DEVICES", "-2"); // still no card; shows it's the app's own -1
            map = await speech.DetectAsync(video, 1, work, default);
        }
        finally { Environment.SetEnvironmentVariable("CUDA_VISIBLE_DEVICES", was); }

        Assert.NotNull(map);
        var want = new[] { (1.5, 4.2), (6.005, 10.0) };
        Assert.Equal(want.Length, map!.Speech.Count);
        foreach (var (w, got) in want.Zip(map.Speech))
        {
            Assert.Equal(w.Item1 + start, got.Start, 6);
            Assert.Equal(w.Item2 + start, got.End, 6);
        }
        Assert.InRange(map.Duration, 11.9, 12.2);
        Assert.Equal(new[] { Speech.VadUrl }, fetched); // the small Silero model only, never the 1.6 GB speech model
        var call = Assert.Single(Calls(calls));
        Assert.EndsWith(" | CUDA -1", call);
        Assert.Contains("-vm " + Path.Combine(dir, "speech", "ggml-silero-v6.2.0.bin"), call);
        Assert.Contains("-f " + Path.Combine(work, "speech.wav"), call);

        // Kept in the job's work folder: a retry doesn't listen again, a file re-grabbed under the same name does.
        var again = await speech.DetectAsync(video, 1, work, default);
        Assert.Equal(map.Speech, again!.Speech);
        Assert.Single(Calls(calls));
        File.SetLastWriteTimeUtc(video, File.GetLastWriteTimeUtc(video).AddMinutes(1));
        await speech.DetectAsync(video, 1, work, default);
        Assert.Equal(2, Calls(calls).Length);
    }

    [AiServerFixTests.WindowsFact]
    public async Task VoiceDetection_ThatCantRun_IsNull()
    {
        TestEnv.Init();
        var video = Path.Combine(TestEnv.NewDir("speech-vad-clip"), "tone.mka");
        MediaBuilder.Run(new[] { "-y", "-f", "lavfi", "-i", "sine=frequency=700:duration=2", "-c:a", "flac", video });

        // No tool, and its download fails.
        var dir = TestEnv.NewDir("speech-vad-none");
        var log = new List<string>();
        var speech = new Speech(dir, new AiHost(dir, log.Add), log.Add) { Fetch = (_, _, _, _, _) => throw new IOException("offline") };
        Assert.Null(await speech.DetectAsync(video, 0, Path.Combine(dir, "work"), default));
        Assert.Contains(log, l => l.Contains("voice detection: offline"));

        // The tool fails: nothing kept, so the next try runs it again.
        dir = TestEnv.NewDir("speech-vad-fails");
        var calls = StandIn(dir, exitCode: 1);
        speech = new Speech(dir, new AiHost(dir, log.Add), log.Add) { Fetch = (_, _, _, _, _) => Task.CompletedTask };
        Assert.Null(await speech.DetectAsync(video, 0, Path.Combine(dir, "work"), default));
        Assert.Null(await speech.DetectAsync(video, 0, Path.Combine(dir, "work"), default));
        Assert.Equal(2, Calls(calls).Length);
    }
}
