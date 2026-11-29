using System.Text.Json;
using Any2Hevc.Subs;
using Xunit;

namespace Any2Hevc.Tests;

/// <summary>The listen check's review fixes: real lines and corner cards never extra, a part of the track far off.</summary>
public class ListenFixTests
{
    // A line for each utterance, from a little before it to a little after: jittered by up to ±0.3 s (seeded) or exact, then
    // put where time says.
    static SubtitleDoc Track(List<Span> talk, int seed, bool jittered, Func<double, double>? time = null)
    {
        if (jittered) return ListenTests.Lines(talk, seed, time);
        time ??= t => t;
        var d = SubtitleDoc.Parse("", ".srt");
        d.Events.AddRange(talk.Select((s, i) => ListenTests.Line(time(s.Start - 0.1), time(s.Start - 0.1) + (s.End - s.Start) + 0.3, $"Line {i + 1}")));
        return d;
    }

    // Every line within half a second of where it belongs (its utterance, a little before it), but for a few that fit both
    // sides of a cut as well (a line beside a scene only the file has sits on that scene's words too).
    static void AllBack(List<Span> talk, SubtitleDoc d, int atCuts = 0)
    {
        Assert.Equal(talk.Count, d.Events.Count);
        var off = talk.Zip(d.Events, (s, e) => e.Start.TotalSeconds - (s.Start - 0.1)).ToList();
        Assert.True(off.Count(o => Math.Abs(o) > 0.5) <= atCuts, $"{off.Count(o => Math.Abs(o) > 0.5)} lines off, worst {off.MaxBy(Math.Abs):0.00} s");
    }

    // The detection hears most short pauses between lines too (other voices, breaths), as on his tracks: lines fit 2-6 s off
    // almost as well as where they belong.
    static List<Span> WithPauses(List<Span> talk, int seed)
    {
        var r = new Random(seed);
        var heard = new List<Span>(talk);
        for (int i = 1; i < talk.Count; i++)
            if (talk[i].Start - talk[i - 1].End < 3 && r.NextDouble() < 0.6) heard.Add(new(talk[i - 1].End, talk[i].Start));
        return heard;
    }

    [Theory]
    [InlineData("{\\an3}DEMON SLAYER: KIMETSU NO YAIBA", false)] // the title card at the bottom right, under the title music
    [InlineData("<font size=\"20\"><b>{\\an3}DEMON SLAYER: KIMETSU NO YAIBA\nENTERTAINMENT DISTRICT ARC</b></font>", false)]
    [InlineData("{\\an1}PARIS, 1985", false)]
    [InlineData("{\\a1}PARIS, 1985", false)] // the old way
    [InlineData("{\\a3}PARIS, 1985", false)]
    [InlineData("{\\an2}Where were you?", true)] // the dialogue line, said so
    [InlineData("{\\a2}Where were you?", true)]
    [InlineData("{\\an2\\an3}Where were you?", true)] // the first tag counts, as players read it
    public void CornerTitleCards_AreNotDialogue(string text, bool spoken)
    {
        var d = SubtitleDoc.Parse("", ".srt");
        d.Events.Add(ListenTests.Line(10, 15, text));
        Assert.Equal(spoken, Listen.IsDialogue(d.Events[0], d));
    }

    [Theory]
    [InlineData(12, true)]
    [InlineData(12, false)]
    [InlineData(17, true)]
    [InlineData(17, false)]
    [InlineData(18, true)]
    [InlineData(18, false)]
    public void InSyncLines_UnderADeafStretch_AreNotExtra(int seed, bool jittered)
    {
        // Six or seven lines of a scene said under music or screams: the detection hears nobody for 20-30 s, though it hears
        // someone 1.6-2.4 s before the first and after the last (s04 at 1056-1084 s). Two title cards in the corner too.
        var talk = ListenTests.Talk(seed);
        var (from, count) = Enumerable.Range(1, talk.Count - 9).SelectMany(i => new[] { (i, 6), (i, 7) }).First(c =>
        {
            var (i, k) = c;
            double before = talk[i].Start - talk[i - 1].End, after = talk[i + k].Start - talk[i + k - 1].End, quiet = talk[i + k].Start - talk[i - 1].End;
            return before is >= 1.6 and <= 2.4 && after is >= 1.6 and <= 2.4 && quiet is >= 20 and <= 29.5;
        });
        var heard = talk.Where((_, i) => i < from || i >= from + count).ToList();
        var doc = Track(talk, seed, jittered);
        doc.Events.Add(ListenTests.Line(talk[from + 1].Start, talk[from + 1].Start + 3, "{\\an3}TITLE CARD"));
        doc.Events.Add(ListenTests.Line(talk[from + 3].Start, talk[from + 3].Start + 3, "{\\an3}TITLE CARD"));
        var r = Listen.Check(doc, new SpeechMap(heard, 1440));
        Assert.Equal(ListenVerdict.InSync, r.Verdict);
        Assert.Empty(r.Extra);
    }

    [CalibFact]
    public void RealTracks_HaveNoExtraLines()
    {
        // Every line the rule before called extra on these samples was real: said under music or screams, lyrics, title cards
        // (5 on s00's English, 13 on s04's).
        var root = Environment.GetEnvironmentVariable("ANY2HEVC_CALIB_DIR")!;
        var extra = new List<string>();
        foreach (var d in Directory.GetDirectories(root, "s*").OrderBy(x => x))
        {
            var vad = Path.Combine(d, "a.wav.vad2.json");
            if (!File.Exists(vad) || !File.Exists(Path.Combine(d, "ar.srt"))) continue;
            var spans = JsonSerializer.Deserialize<double[][]>(File.ReadAllText(vad))!.Select(s => new Span(s[0], s[1])).ToList();
            var speech = new SpeechMap(spans, (new FileInfo(Path.Combine(d, "a.wav")).Length - 44) / 32000.0);
            var ar = SubtitleDoc.Load(Path.Combine(d, "ar.srt"));
            var en = SubtitleDoc.Load(Path.Combine(d, "en.srt"));
            foreach (var (what, doc, reference) in new[] { ("ar~speech", ar, (SubtitleDoc?)null), ("ar~en", ar, en), ("en~speech", en, null) })
                if (Listen.Check(doc, speech, reference).Extra is { Count: > 0 } e)
                    extra.Add($"{Path.GetFileName(d)} {what}: {e.Count} ({string.Join(" | ", e.Take(3).Select(x => x.Plain.Replace("\n", " / ")))})");
        }
        Assert.True(extra.Count == 0, string.Join("\n", extra));
    }

    [CalibFact]
    public void RealTracks_ALatePartMadeInThem_IsFound()
    {
        // His in-sync tracks made into another cut's: the last 60 lines late; the last third 90 s late after a scene the file
        // lacks, its lines copied from a quarter in; 15% of the middle 60 s late, before a minute only the file has. How
        // sharply 40 lines line up scored over all 15 minutes, not the ±300 s its thresholds were measured on, left s04's and
        // s00's late; one candidate a stretch (its sharpest anywhere) put s06's and s07's lines 60-90 s off.
        var root = Environment.GetEnvironmentVariable("ANY2HEVC_CALIB_DIR")!;
        var wrong = new List<string>();
        foreach (var (sample, track, part) in new[] { ("s04", "en", "last60+90"), ("s04", "en", "last60+20.1"), ("s00", "en", "third+90"),
                     ("s06", "en", "mid+60"), ("s07", "ar", "third+90") })
        {
            var d = Path.Combine(root, sample);
            var spans = JsonSerializer.Deserialize<double[][]>(File.ReadAllText(Path.Combine(d, "a.wav.vad2.json")))!.Select(s => new Span(s[0], s[1])).ToList();
            var speech = new SpeechMap(spans, (new FileInfo(Path.Combine(d, "a.wav")).Length - 44) / 32000.0);
            var real = SubtitleDoc.Load(Path.Combine(d, track + ".srt"));
            var lines = real.Events.OrderBy(e => e.Start).ToList();
            var dialogue = lines.Where(e => Listen.IsDialogue(e, real)).Select(e => e.Start.TotalSeconds).Order().ToList();
            double first = dialogue[0], span = dialogue[^1] - first;
            // Each line as the other cut has it, and where it belongs (a copied scene's lines nowhere).
            var rows = new List<(SubEvent Line, double? At)>();
            void Add(SubEvent e, double by, bool copied = false)
            {
                var c = e.Clone();
                c.Start += TimeSpan.FromSeconds(by);
                c.End += TimeSpan.FromSeconds(by);
                rows.Add((c, copied ? null : e.Start.TotalSeconds));
            }
            if (part.StartsWith("last"))
            {
                double from = dialogue[^60] - 0.001, late = part.EndsWith("20.1") ? 20.1 : 90;
                foreach (var e in lines) Add(e, e.Start.TotalSeconds >= from ? late : 0);
            }
            else if (part == "third+90")
            {
                double cut = lines.First(e => e.Start.TotalSeconds >= first + span * 2 / 3).Start.TotalSeconds, from = first + span / 4;
                foreach (var e in lines) Add(e, e.Start.TotalSeconds >= cut ? 90 : 0);
                foreach (var e in lines.Where(e => e.Start.TotalSeconds >= from && e.End.TotalSeconds < from + 89)) Add(e, cut - from + 0.3, copied: true);
                rows = rows.OrderBy(r => r.Line.Start).ToList();
            }
            else
            {
                double a = first + span * 0.4, b = first + span * 0.55;
                foreach (var e in lines.Where(e => e.Start.TotalSeconds < b || e.Start.TotalSeconds >= b + 60))
                    Add(e, e.Start.TotalSeconds >= a && e.Start.TotalSeconds < b ? 60 : 0);
            }
            var doc = SubtitleDoc.Parse("", ".srt");
            doc.Events.AddRange(rows.Select(r => r.Line));
            var res = Listen.Check(doc, speech);
            int off = rows.Where((r, i) => r.At is { } at && Math.Abs(res.Doc.Events[i].Start.TotalSeconds - at) > 0.5).Count();
            if (res.Verdict != ListenVerdict.Fixed || off > 0) wrong.Add($"{sample} {track} {part}: {res.Verdict}, {off} lines off ({res.Summary})");
        }
        Assert.True(wrong.Count == 0, string.Join("\n", wrong));
    }

    [Theory]
    [InlineData(41, true)]
    [InlineData(42, true)]
    [InlineData(43, true)]
    [InlineData(44, true)]
    [InlineData(45, true)]
    [InlineData(46, true)]
    [InlineData(47, true)]
    [InlineData(41, false)]
    [InlineData(44, false)]
    public void AnotherCut_ALatePartOver20s_IsFixedOrCantTell(int seed, bool jittered)
    {
        // A film's track made for another cut: in sync for an hour, then 90 s late (after a scene the file lacks). The pieces
        // reach only 20 s from the rest, so the late part was folded into the one in sync and the track called in sync.
        var talk = ListenTests.Talk(seed, 5400);
        var doc = Track(talk, seed, jittered, t => t < 3600 ? t : t + 90);
        foreach (var reference in new[] { null, ListenTests.Lines(talk, seed + 1) })
        {
            var r = Listen.Check(doc, new SpeechMap(talk, 5400), reference);
            Assert.True(r.Z >= 4, $"z {r.Z}");
            Assert.NotEqual(ListenVerdict.InSync, r.Verdict);
            if (r.Verdict == ListenVerdict.CantTell) Assert.Same(doc, r.Doc);
            else
            {
                Assert.Equal(ListenVerdict.Fixed, r.Verdict);
                AllBack(talk, r.Doc);
            }
        }
    }

    [Theory]
    [InlineData(700, 45, 20.1, true, false)]
    [InlineData(705, 30, 20.1, true, false)]
    [InlineData(713, 60, 20.25, true, false)]
    [InlineData(709, 45, 20.1, false, false)]
    [InlineData(701, 30, 20.25, false, false)]
    [InlineData(705, 30, 20.1, true, true)]
    [InlineData(705, 30, 20.25, false, true)]
    public void ALatePartJustPastThePiecesReach_IsFixed(int seed, int count, double late, bool jittered, bool pausesHeard)
    {
        // An episode's last lines 20.1-20.25 s late: the first cut finds them at the edge of its ±20 s and the fine fit takes
        // them just past it. They were judged as a part far off by their z (4 needed) and folded back, so called in sync.
        // Judged as a piece within reach they fold too once the detection hears most pauses as well, as on his tracks: then
        // 30 lines stand out only by how sharply they line up.
        var talk = ListenTests.Talk(seed, 1440);
        double at = talk[^count].Start - 0.5;
        var heard = pausesHeard ? WithPauses(talk, seed) : talk;
        var r = Listen.Check(Track(talk, seed, jittered, t => t < at ? t : t + late), new SpeechMap(heard, 1440));
        Assert.Equal(ListenVerdict.Fixed, r.Verdict);
        AllBack(talk, r.Doc);
    }

    [Theory]
    [InlineData(46, 15, true)]
    [InlineData(41, 40, true)]
    [InlineData(43, 90, true)]
    [InlineData(44, 150, true)]
    [InlineData(47, 150, true)]
    [InlineData(47, 20, false)]
    [InlineData(41, 40, false)]
    [InlineData(44, 90, false)]
    [InlineData(46, 150, false)]
    public void AnotherCut_DeafBesideTheCut_KeepsEveryLineWhereItBelongs(int seed, double deaf, bool before)
    {
        // A film's last third 90 s late, the detection deaf for 15-150 s just before the cut (music into the scene the file
        // lacks) or just after it. Those lines fit the other side's offset by chance as well as anywhere, and the cut in order
        // was further off than the cut's own search: 11-39 in-sync lines were moved 90 s early, or 11-36 late ones left late.
        var talk = ListenTests.Talk(seed, 5400);
        var heard = talk.Where(s => before ? s.End < 3600 - deaf || s.Start > 3600 : s.End < 3600 || s.Start > 3600 + deaf).ToList();
        var r = Listen.Check(ListenTests.Lines(talk, seed, t => t < 3600 ? t : t + 90), new SpeechMap(heard, 5400));
        Assert.Equal(ListenVerdict.Fixed, r.Verdict);
        AllBack(talk, r.Doc);
        Assert.Equal(r.Doc.Events.Select(e => e.Start).Order(), r.Doc.Events.Select(e => e.Start));
    }

    [Theory]
    [InlineData(41)]
    [InlineData(44)]
    public void AnotherCut_ASceneTheFileLacksWithLines_MovesNoLinesFarOff(int seed)
    {
        // An extended edition's track: a 90 s scene the file lacks, with lines of its own, then the rest 90 s late. The
        // detection hears most pauses between lines too (other voices), as on his tracks, so lines fit 2-6 s off almost as
        // well as where they belong. No cut near the scene keeps the lines in order, and the next gap in the lines that does
        // (a scene the track has no lines for, 12 minutes on) was taken: every late line up to it was left 90 s late.
        var talk = ListenTests.Talk(seed, 5400);
        var heard = WithPauses(talk, seed);
        var kept = talk.Where(s => s.Start < 4300 || s.Start > 4420).ToList();
        var doc = Track(kept, seed, false, t => t < 3600 ? t : t + 90);
        foreach (var s in talk.Where(s => s.Start >= 1000 && s.End < 1088))
            doc.Events.Add(ListenTests.Line(s.Start + 2600, s.End + 2600, "Scene"));
        doc.Events.Sort((p, q) => p.Start.CompareTo(q.Start));
        var res = Listen.Check(doc, new SpeechMap(heard, 5400));
        Assert.Equal(ListenVerdict.Fixed, res.Verdict);
        var off = res.Doc.Events.Where(e => e.Text.StartsWith("Line ")).Select(e => e.Start.TotalSeconds - (kept[int.Parse(e.Text[5..]) - 1].Start - 0.1)).ToList();
        Assert.True(off.Count(o => Math.Abs(o) > 0.5) <= 2, $"{off.Count(o => Math.Abs(o) > 0.5)} lines off, worst {off.MaxBy(Math.Abs):0.00} s");
    }

    [Theory]
    [InlineData(42, 450, true)]
    [InlineData(46, 350, false)]
    [InlineData(50, 600, false)]
    [InlineData(51, 350, true)]
    [InlineData(53, 450, false)]
    public void AnotherCut_ASceneWithAnEarlierScenesLines_IsNotPutOverThatScene(int seed, double back, bool jittered)
    {
        // An extended edition's track: a 90 s scene the file lacks whose lines are those of a scene 350-600 s before (a
        // flashback only that cut has), then the rest 90 s late. Its lines line up sharply with the earlier scene, which the
        // detection hears, so it was moved there, over that scene's own lines, and 1-4 late lines beside it went with it.
        var talk = ListenTests.Talk(seed, 5400);
        var doc = Track(talk, seed, jittered, t => t < 3600 ? t : t + 90);
        foreach (var s in talk.Where(s => s.Start >= 3600 - back && s.End < 3600 - back + 89))
            doc.Events.Add(ListenTests.Line(s.Start + back + 0.2, s.End + back + 0.5, "Scene"));
        doc.Events.Sort((p, q) => p.Start.CompareTo(q.Start));
        var r = Listen.Check(doc, new SpeechMap(talk, 5400));
        Assert.Equal(ListenVerdict.Fixed, r.Verdict);
        var off = r.Doc.Events.Where(e => e.Text.StartsWith("Line ")).Select(e => e.Start.TotalSeconds - (talk[int.Parse(e.Text[5..]) - 1].Start - 0.1)).ToList();
        Assert.True(off.Count(o => Math.Abs(o) > 0.5) == 0, $"{off.Count(o => Math.Abs(o) > 0.5)} lines off, worst {off.MaxBy(Math.Abs):0.00} s");
    }

    [Fact]
    public void AnotherCut_LinesTheDetectionWasDeafTo_AreNotPutOnAnotherScene()
    {
        // A film's last third 90 s late, the detection deaf for the first 150 s after the cut: those 32 lines fit nowhere,
        // and the search 15 minutes wide found where they line up sharply by chance, 351 s back, on a scene whose own lines
        // fit it. They were moved there, over that scene's lines.
        var talk = ListenTests.Talk(47, 5400);
        var heard = talk.Where(s => s.End < 3600 || s.Start > 3750).ToList();
        var r = Listen.Check(Track(talk, 47, false, t => t < 3600 ? t : t + 90), new SpeechMap(heard, 5400));
        Assert.Equal(ListenVerdict.Fixed, r.Verdict);
        AllBack(talk, r.Doc);
    }

    [Fact]
    public void AnotherCut_LinesTheDetectionWasDeafToInsideTheLatePart_StayWithIt()
    {
        // A film's last third 90 s late, the detection deaf for 90 s inside it: those 20 lines fit nowhere, and a piece of
        // them was put 9 s from the rest by chance, so 99 s from the late part on both sides of it.
        var talk = ListenTests.Talk(49, 5400);
        var heard = talk.Where(s => s.End < 4000 || s.Start > 4090).ToList();
        var r = Listen.Check(Track(talk, 49, true, t => t < 3600 ? t : t + 90), new SpeechMap(heard, 5400));
        Assert.Equal(ListenVerdict.Fixed, r.Verdict);
        AllBack(talk, r.Doc);
    }

    [Theory]
    [InlineData(57, 5400, 3600, true)] // the last third, 368 lines
    [InlineData(57, 5400, 3600, false)]
    [InlineData(42, 5400, 4800, true)] // the last 600 s, 110 lines
    [InlineData(4, 1440, 720, false)] // an episode's second half, 148 lines
    [InlineData(2, 1440, 720, false)] // the same, and the whole track fits the late half best: the half in sync was moved 90 s
    [InlineData(11, 1440, 960, false)] // its last 96 lines
    public void AnotherCut_ALatePartTheFirstCutLeftInPlace_IsFound(int seed, double length, double from, bool jittered)
    {
        // Found before only when the first cut happened to give the late part a piece of its own: else it was folded into
        // the rest and the track called in sync, its late part 90 s late.
        var talk = ListenTests.Talk(seed, length);
        var r = Listen.Check(Track(talk, seed, jittered, t => t < from ? t : t + 90), new SpeechMap(talk, length));
        Assert.Equal(ListenVerdict.Fixed, r.Verdict);
        AllBack(talk, r.Doc);
    }

    [Theory]
    [InlineData(41, 400)]
    [InlineData(44, 400)]
    [InlineData(42, 600)]
    public void AnotherCut_ALatePartOver300s_IsFound(int seed, double late)
    {
        // A film's last third over five minutes late (another cut's added scenes before it): beyond the ±300 s every search
        // looked within, so the track was called in sync.
        var talk = ListenTests.Talk(seed, 5400);
        var r = Listen.Check(Track(talk, seed, false, t => t < 3600 ? t : t + late), new SpeechMap(talk, 5400));
        Assert.Equal(ListenVerdict.Fixed, r.Verdict);
        AllBack(talk, r.Doc);
    }

    [Fact]
    public void InSyncLines_TheDetectionWasDeafTo_StayPut_ThoughTheyLineUpFarOff()
    {
        // 200 s the detection heard nothing in (music, screams), and a flashback it heard nothing of after the last scene: an
        // earlier scene's lines, timed alike, so they line up sharply with that scene's speech 120 s before. Both were moved
        // there (by +260 s and -120 s).
        var talk = ListenTests.Talk(117);
        var doc = ListenTests.Lines(talk, 117);
        var r = Listen.Check(doc, new SpeechMap(talk.Where(s => s.End < 576 || s.Start > 776).ToList(), 1440));
        Assert.Equal(ListenVerdict.InSync, r.Verdict);
        Assert.Same(doc, r.Doc);

        foreach (int seed in new[] { 408, 410 })
        {
            var scenes = ListenTests.Talk(seed).Where(s => s.End < 1150).ToList();
            double from = scenes[^1].End + 3;
            var flashback = scenes.Where(s => s.Start >= from - 120 && s.End <= from - 30).Select(s => new Span(s.Start + 120, s.End + 120));
            doc = ListenTests.Lines(scenes.Concat(flashback), seed);
            r = Listen.Check(doc, new SpeechMap(scenes, 1440));
            Assert.Equal(ListenVerdict.InSync, r.Verdict);
            Assert.Same(doc, r.Doc);
        }
    }

    [Fact]
    public void InSyncLines_OfADeafFlashback_StayPut_ThoughTheyLineUpWithTheSceneBefore()
    {
        // A flashback mid-episode that replays the scene 120 s before it, the detection deaf to it: its lines line up sharply
        // 120 s back. No cut before it keeps the lines in order, so the cut stayed at its 10-line block, 5 heard lines before
        // the flashback went with it, their speech made it look heard where it is, and it was moved 120 s back.
        var talk = ListenTests.Talk(411, 1440);
        var replay = talk.Where(s => s.Start >= 680 && s.End <= 770).Select(s => new Span(s.Start + 120, s.End + 120)).ToList();
        var scenes = talk.Where(s => s.End < 798 || s.Start > 892).ToList();
        var doc = ListenTests.Lines(scenes.Concat(replay).OrderBy(s => s.Start), 411);
        var r = Listen.Check(doc, new SpeechMap(scenes, 1440));
        Assert.Equal(ListenVerdict.InSync, r.Verdict);
        Assert.Same(doc, r.Doc);
    }

    [Theory]
    [InlineData(2, 207, true)]
    [InlineData(3, 130, false)]
    [InlineData(4, 207, false)]
    [InlineData(17, 207, true)] // the cut where the lines fit: at its block's edge, heard lines after the cold open went along
    [InlineData(19, 207, false)] // and made it look heard where it is
    [InlineData(20, 207, true)]
    public void InSyncLines_OfADeafColdOpen_StayPut_ThoughTheyLineUpWithTheSong(int seed, double song, bool lyrics)
    {
        // An episode's cold open the detection hears nobody in (music under it), then the opening song, heard as speech, with
        // no dialogue under it (lyrics, or no lines at all): the cold open's lines line up sharply on the song (one of his
        // episodes' did by chance, at +207 s; here the song is timed so), where no other lines are. They were moved there.
        var talk = ListenTests.Talk(seed, 1440).Where(s => s.End < song - 3 || s.Start > song + 113).ToList();
        var doc = ListenTests.Lines(talk, seed);
        if (lyrics)
            for (double t = song + 2; t < song + 106; t += 4) doc.Events.Add(ListenTests.Line(t, t + 3.5, "♪ la la ♪"));
        doc.Events.Sort((p, q) => p.Start.CompareTo(q.Start));
        var heard = talk.Where(s => s.Start > 110).Concat(talk.Where(s => s.End < 110).Select(s => new Span(s.Start + song, s.End + song)))
            .OrderBy(s => s.Start).ToList();
        var r = Listen.Check(doc, new SpeechMap(heard, 1440));
        Assert.Equal(ListenVerdict.InSync, r.Verdict);
        Assert.Same(doc, r.Doc);
    }

    [Theory]
    [InlineData(41)]
    [InlineData(44)]
    public void AnotherCut_AScene90sLateInTheMiddle_IsFound(int seed)
    {
        // Ten minutes in the middle of a film 90 s late (a scene before them the file lacks), then in sync again after a
        // scene only the file has.
        var talk = ListenTests.Talk(seed, 5400);
        var kept = talk.Where(s => s.Start - 0.1 < 2600 || s.Start - 0.1 >= 2690).ToList();
        var r = Listen.Check(Track(kept, seed, false, t => t >= 2000 && t < 2600 ? t + 90 : t), new SpeechMap(talk, 5400));
        Assert.Equal(ListenVerdict.Fixed, r.Verdict);
        AllBack(kept, r.Doc, atCuts: 1);
    }

    [Theory]
    [InlineData(60, true)]
    [InlineData(90, true)]
    [InlineData(150, true)]
    [InlineData(60, false)]
    [InlineData(90, false)]
    [InlineData(150, false)]
    public void AnotherCut_WithADeafStretch_KeepsItsInSyncLinesInPlace(double deaf, bool jittered)
    {
        // The same track with a stretch of its in-sync part the detection heard nothing in (music, screams): those lines fit
        // the late part's offsets by chance as well as anywhere, and were moved 98 s with it.
        var talk = ListenTests.Talk(47, 5400);
        var heard = talk.Where(s => s.End < 2500 || s.Start > 2500 + deaf).ToList();
        var r = Listen.Check(Track(talk, 47, jittered, t => t < 3600 ? t : t + 90), new SpeechMap(heard, 5400));
        Assert.Equal(ListenVerdict.Fixed, r.Verdict);
        AllBack(talk, r.Doc);
    }
}
