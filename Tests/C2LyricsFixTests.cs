using Any2Hevc.Subs;
using Xunit;

namespace Any2Hevc.Tests;

/// <summary>Song lines for the Arabic (the review of C2): what a karaoke template drew, a song's romaji told by its style,
/// and song words in style names only as words. Pure, no ffmpeg.</summary>
public class C2LyricsFixTests
{
    const string AssHead = "[Script Info]\nScriptType: v4.00+\n\n[V4+ Styles]\nFormat: Name, Fontname, Fontsize, PrimaryColour, SecondaryColour, OutlineColour, BackColour, Bold, Italic, Underline, StrikeOut, ScaleX, ScaleY, Spacing, Angle, BorderStyle, Outline, Shadow, Alignment, MarginL, MarginR, MarginV, Encoding\n" +
        "Style: Default,Arial,20,&H00FFFFFF,&H000000FF,&H00000000,&H00000000,0,0,0,0,100,100,0,0,1,2,0,2,10,10,10,1\n" +
        "Style: OP Romaji,Arial,20,&H00FFFFFF,&H000000FF,&H00000000,&H00000000,0,0,0,0,100,100,0,0,1,2,0,8,10,10,10,1\n" +
        "Style: OP English,Arial,20,&H00FFFFFF,&H000000FF,&H00000000,&H00000000,0,0,0,0,100,100,0,0,1,2,0,2,10,10,10,1\n" +
        "Style: OP,Arial,20,&H00FFFFFF,&H000000FF,&H00000000,&H00000000,0,0,0,0,100,100,0,0,1,2,0,8,10,10,10,1\n" +
        "Style: OP TL,Arial,20,&H00FFFFFF,&H000000FF,&H00000000,&H00000000,0,0,0,0,100,100,0,0,1,2,0,2,10,10,10,1\n\n" +
        "[Events]\nFormat: Layer, Start, End, Style, Name, MarginL, MarginR, MarginV, Effect, Text\n";

    // AssHead's styles and these (name, alignment: 8 top, 2 bottom).
    static string Head(params (string Name, int Align)[] more) => AssHead.Replace("\n\n[Events]",
        string.Concat(more.Select(m => $"\nStyle: {m.Name},Arial,20,&H00FFFFFF,&H000000FF,&H00000000,&H00000000,0,0,0,0,100,100,0,0,1,2,0,{m.Align},10,10,10,1")) + "\n\n[Events]");

    static string Ev(double a, double b, string style, string text, string fx = "", bool comment = false, int layer = 0) =>
        $"{(comment ? "Comment" : "Dialogue")}: {layer},{T(a)},{T(b)},{style},,0,0,0,{fx},{text}\n";

    static string T(double s)
    {
        var t = TimeSpan.FromSeconds(s);
        return $"{(int)t.TotalHours}:{t.Minutes:00}:{t.Seconds:00}.{t.Milliseconds / 10:00}";
    }

    static List<string> Plains(SubtitleDoc d) => d.Events.Where(e => !e.IsComment).Select(e => e.Plain).ToList();

    // What the Arabic is made from and checked against (ReviewedAsync's English), as the SRT it becomes.
    static List<SubEvent> Srt(SubtitleDoc d) => SubtitleDoc.Parse(d.ToSrt()).Events.Where(e => e.Plain.Length > 0).OrderBy(e => e.Start).ToList();

    [Fact]
    public void LyricsAKaraokeTemplateWrote_GetArabicFromTheTemplatesInput()
    {
        // As Aegisub's templater leaves them and ffmpeg takes them out of an MKV: what it drew (fx), then its comments, among
        // them the lines it drew from, marked "karaoke". The ED's "karaoke" comment, which no template drew, isn't shown.
        var doc = SubtitleDoc.Parse(AssHead +
            "Dialogue: 0,0:00:01.00,0:00:05.00,OP Romaji,,0,0,0,fx,{\\an5\\pos(300,40)\\fad(150,150)}ki\n" +
            "Dialogue: 0,0:00:01.20,0:00:05.00,OP Romaji,,0,0,0,fx,{\\an5\\pos(330,40)\\fad(150,150)}mi\n" +
            "Dialogue: 0,0:00:01.00,0:00:05.00,OP English,,0,0,0,fx,{\\fad(150,150)\\blur2}Your voice calls\n" +
            "Dialogue: 0,0:00:03.00,0:00:04.00,Default,,0,0,0,,Wait for me!\n" +
            "Comment: 0,0:00:00.00,0:00:00.00,OP English,,0,0,0,template line,{\\fad(150,150)\\blur2}\n" +
            "Comment: 0,0:00:00.00,0:00:00.00,OP Romaji,,0,0,0,code once,fade = 150\n" +
            "Comment: 0,0:00:01.00,0:00:05.00,OP Romaji,,0,0,0,karaoke,{\\k20}ki{\\k30}mi no {\\k20}koe\n" +
            "Comment: 0,0:00:01.00,0:00:05.00,OP English,,0,0,0,karaoke,Your voice calls\n" +
            "Comment: 0,0:00:10.00,0:00:12.00,ED English,,0,0,0,karaoke,Never drawn\n", ".ass");
        var d = Workshop.ForArabic(doc, "eng");
        // The AI is asked it (it skips comments and karaoke), and the SRT has it once, on top over the dialogue.
        Assert.Single(d.Events, e => !e.IsComment && !SubtitleDoc.IsDrawingOrKaraoke(e) && e.Plain == "Your voice calls");
        Assert.Equal(new[] { "{\\an8}Your voice calls", "Wait for me!" }, SubtitleDoc.Parse(d.ToSrt()).Events.Select(e => e.Text));
        Assert.Equal(9, doc.Events.Count);
        Assert.Equal(5, doc.Events.Count(e => e.IsComment)); // the source isn't changed
    }

    [Fact]
    public void ATemplatesWholeLines_WithItsCommentsStripped_GetArabic()
    {
        // Only what the template drew is left: the OP's syllables (several at once), the English as whole lines in two layers
        // after a fade-in part, over a box and with a star flying by, and a lone one-word line.
        var doc = SubtitleDoc.Parse(AssHead +
            Ev(1, 5, "OP", "{\\an5\\pos(300,40)\\fad(150,150)}ki", "fx") +
            Ev(1, 5, "OP", "{\\an5\\pos(330,40)\\fad(150,150)}mi no", "fx") +
            Ev(0.8, 1, "OP English", "{\\fad(150,0)\\blur2}Your voice calls", "fx") +
            Ev(1, 5, "OP English", "{\\blur2}Your voice calls", "fx") +
            Ev(1, 5, "OP English", "{\\blur2\\bord0}Your voice calls", "fx", layer: 1) +
            Ev(1, 5, "OP English", "{\\p1}m 0 0 l 600 0 600 40 0 40{\\p0}", "fx") +
            Ev(2, 3, "OP English", "{\\move(0,600,640,600)}★", "fx") +
            Ev(6, 9, "OP English", "{\\blur2}Calling out my name", "fx") +
            Ev(10, 11, "OP English", "{\\blur2}Yeah!", "fx") +
            Ev(3, 4, "Default", "Wait for me!"), ".ass");
        var srt = Srt(Workshop.ForArabic(doc, "eng"));
        Assert.Equal(new[] { "{\\an8}Your voice calls", "Wait for me!", "Calling out my name" }, srt.Select(e => e.Text));
        Assert.Equal((0.8, 5.0), (srt[0].Start.TotalSeconds, srt[0].End.TotalSeconds)); // once, over all its parts
        Assert.Equal(10, doc.Events.Count(e => !e.IsComment)); // the source isn't changed
    }

    [Fact]
    public void RomajiLyrics_InAStyleNotNamedSo_AreLeftOutOfTheArabic()
    {
        // No word only Japanese has in three of them ("no" is English too); the style's lines are a song's romaji.
        var doc = SubtitleDoc.Parse(AssHead +
            "Dialogue: 0,0:00:01.00,0:00:05.00,OP,,0,0,0,,{\\k20}sa{\\k15}ku{\\k30}ra {\\k10}no {\\k40}ha{\\k20}na\n" +
            "Dialogue: 0,0:00:01.00,0:00:05.00,OP TL,,0,0,0,,Cherry blossoms\n" +
            "Dialogue: 0,0:00:05.00,0:00:09.00,OP,,0,0,0,,Tooi hi no omoide\n" +
            "Dialogue: 0,0:00:05.00,0:00:09.00,OP TL,,0,0,0,,Memories of distant days\n" +
            "Dialogue: 0,0:00:09.00,0:00:12.00,OP,,0,0,0,,Mabushii hodo\n" +
            "Dialogue: 0,0:00:09.00,0:00:12.00,OP TL,,0,0,0,,So bright\n" +
            "Dialogue: 0,0:00:12.00,0:00:15.00,OP,,0,0,0,,kimi no koe ga kikoeru\n" +
            "Dialogue: 0,0:00:12.00,0:00:15.00,OP TL,,0,0,0,,I can hear your voice\n" +
            "Dialogue: 0,0:00:02.00,0:00:03.00,Default,,0,0,0,,Wait for me!\n", ".ass");
        Assert.Equal(new[] { "Cherry blossoms", "Memories of distant days", "So bright", "I can hear your voice", "Wait for me!" },
            Workshop.ForArabic(doc, "eng").Events.Select(e => e.Plain));

        // From Japanese the kanji is what's translated, and its romaji goes the same way.
        var jpn = SubtitleDoc.Parse(AssHead +
            Ev(1, 5, "OP", "{\\k20}sa{\\k15}ku{\\k30}ra {\\k10}no {\\k40}ha{\\k20}na") + Ev(1, 5, "OP TL", "桜の花") +
            Ev(5, 9, "OP", "Tooi hi no omoide") + Ev(5, 9, "OP TL", "遠い日の思い出") +
            Ev(9, 12, "OP", "Mabushii hodo") + Ev(9, 12, "OP TL", "眩しいほど") +
            Ev(12, 15, "OP", "kimi no koe ga") + Ev(12, 15, "OP TL", "君の声が"), ".ass");
        Assert.Equal(new[] { "桜の花", "遠い日の思い出", "眩しいほど", "君の声が" }, Workshop.ForArabic(jpn, "jpn").Events.Select(e => e.Plain));
    }

    [Fact]
    public void AnEnglishStyle_WithAJapaneseNameInIt_IsntTakenForRomaji()
    {
        // "Hikari, take me home" has a word only Japanese has, in syllables: that line goes (its own words), never its style's.
        // Three lines are too few to tell by ("Take me home" is all syllables too); four with one of them syllables are English.
        var doc = SubtitleDoc.Parse(Head(("ED TL", 2)) +
            Ev(1, 4, "ED TL", "Take me home") + Ev(4, 8, "ED TL", "Into the light of the morning") + Ev(8, 11, "ED TL", "Hikari, take me home") +
            Ev(21, 24, "OP TL", "Tell me why, I love you") + Ev(24, 27, "OP TL", "Running through the sky of dreams") +
            Ev(27, 30, "OP TL", "Memories of distant days") + Ev(30, 33, "OP TL", "Hikari, take me home"), ".ass");
        Assert.Equal(new[] { "Take me home", "Into the light of the morning", "Tell me why, I love you", "Running through the sky of dreams", "Memories of distant days" },
            Plains(Workshop.ForArabic(doc, "eng")));
    }

    [Fact]
    public void ARomajiStyle_WithEnglishWordsInItsLines_IsLeftOutWhole()
    {
        // A song's romaji with English in two of its lines, one line's translation in a plain style: only English is left.
        var doc = SubtitleDoc.Parse(AssHead +
            Ev(1, 4, "OP", "{\\k20}Tell {\\k20}me {\\k20}why, {\\k20}su{\\k20}ki {\\k20}da {\\k20}yo") + Ev(1, 4, "OP TL", "Tell me why, I love you") +
            Ev(4, 7, "OP", "Sora wo kakeru yume") + Ev(4, 7, "OP TL", "Running through the sky of dreams") +
            Ev(7, 10, "OP", "Tooi hi no omoide") + Ev(7, 10, "OP TL", "Memories of distant days") +
            Ev(10, 13, "OP", "Ikou yo, let's go") + Ev(10, 13, "OP TL", "Here we go!") +
            Ev(13, 16, "OP", "Mabushii hodo") + Ev(13, 16, "Default", "So bright") +
            Ev(16, 19, "OP", "Kokoro no oku made") + Ev(16, 19, "OP TL", "Deep in my heart"), ".ass");
        Assert.Equal(new[] { "Tell me why, I love you", "Running through the sky of dreams", "Memories of distant days", "Here we go!", "So bright", "Deep in my heart" },
            Plains(Workshop.ForArabic(doc, "eng")));

        // An interjection says nothing about the language: alone, as a template's input too, the line is romaji.
        var templated = SubtitleDoc.Parse(AssHead +
            Ev(1, 5, "OP", "{\\an5\\pos(300,40)}a", "fx") +
            Ev(1, 5, "OP TL", "{\\fad(150,150)}Ah, your voice calls", "fx") +
            Ev(1, 5, "OP", "{\\k20}Ah, {\\k20}ki{\\k30}mi {\\k20}no {\\k20}ko{\\k20}e", "karaoke", comment: true) +
            Ev(1, 5, "OP TL", "Ah, your voice calls", "karaoke", comment: true), ".ass");
        Assert.Equal(new[] { "Ah, your voice calls" }, Srt(Workshop.ForArabic(templated, "eng")).Select(e => e.Text));
    }

    [Theory]
    [InlineData("Ah, kimi no koe", true)]
    [InlineData("Oh oh, sora wo kakeru", true)]
    [InlineData("Oh oh, take me home", false)]
    [InlineData("La la la", false)]
    public void Romaji_LooksPastInterjections(string line, bool romaji) => Assert.Equal(romaji, Workshop.Romaji(line));

    [Fact]
    public void ShortEnglishLyrics_BesideCardsBoxesNotesAndOtherSingers_StayInTheArabic()
    {
        // "Here we go", "We are one": Japanese syllables, but English. A song's title card, a box drawn behind it, an empty
        // line, a notes-only cue, a second singer or romaji with an English word on screen with them isn't their romaji.
        var card = SubtitleDoc.Parse(Head(("OP Title", 7), ("ED Title", 8), ("ED TL", 2)) +
            Ev(1, 9, "OP Title", "\"Here We Go\" by Sky Band") + Ev(1, 3, "OP Romaji", "{\\k20}ko{\\k20}ko {\\k20}ka{\\k20}ra") +
            Ev(1, 3, "OP TL", "Here we go") + Ev(3, 5, "OP TL", "Into the blue sky") + Ev(5, 7, "OP TL", "One more time") + Ev(7, 9, "OP TL", "Take on me") +
            Ev(21, 30, "ED Title", "Ending Theme: \"Hikari\" by Hana") + Ev(21, 24, "ED TL", "Take me home") +
            Ev(24, 28, "ED TL", "Into the light of the morning"), ".ass");
        var p = Plains(Workshop.ForArabic(card, "eng"));
        Assert.Contains("Here we go", p);
        Assert.Contains("One more time", p);
        Assert.Contains("Take me home", p);

        var box = SubtitleDoc.Parse(Head(("OP Box", 2)) +
            Ev(1, 7, "OP Box", "{\\p1}m 0 0 l 1920 0 1920 120 0 120{\\p0}") +
            Ev(1, 3, "OP TL", "We are one") + Ev(3, 5, "OP TL", "Take on me") + Ev(5, 7, "OP TL", "Into the blue sky") +
            Ev(11, 13, "OP TL", "{\\an2\\blur3}") + Ev(11, 13, "OP TL", "You are mine") +
            Ev(21, 24, "OP", "{\\k30}I{\\k30}ko{\\k30}u {\\k30}yo, {\\k40}let's {\\k40}go") + Ev(21, 24, "OP TL", "Here we go!"), ".ass");
        var en = Srt(Workshop.ForArabic(box, "eng"));
        foreach (var line in new[] { "We are one", "Take on me", "You are mine", "Here we go!" }) Assert.Contains(en, e => e.Plain == line);
        // People's Arabic for them (Bazarr's) keeps its English partners for the review: no partner and no voice heard, it would go.
        var ar = SubtitleDoc.Parse("1\n00:00:01,000 --> 00:00:03,000\n♪ نحن واحد ♪\n\n2\n00:00:03,000 --> 00:00:05,000\n♪ خذني معك ♪\n\n" +
                                   "3\n00:00:05,000 --> 00:00:07,000\n♪ إلى السماء الزرقاء ♪\n\n", ".srt").Events;
        var (partners, _) = Workshop.Pair(ar, en);
        Assert.Equal(new[] { "We are one", "Take on me", "Into the blue sky" }, partners.Select(x => Assert.Single(x).Plain));

        var srt = SubtitleDoc.Parse("1\n00:00:10,000 --> 00:00:14,000\n♪ We are one ♪\n\n2\n00:00:10,000 --> 00:00:14,000\n♪ Together we stand ♪\n\n" +
                                    "3\n00:00:20,000 --> 00:00:30,000\n♪ ♪\n\n4\n00:00:22,000 --> 00:00:24,000\n♪ Take on me ♪\n\n", ".srt");
        var s = Workshop.ForArabic(srt, "eng").Events.Select(e => e.Plain).ToList();
        Assert.Contains("♪ We are one ♪", s);
        Assert.Contains("♪ Take on me ♪", s);
    }

    [Fact]
    public void AStyleHoldingRomajiAndItsTranslation_KeepsTheTranslation()
    {
        // Both in one style at the bottom, the romaji the more lines: each line shown with its translation isn't a romaji style.
        var doc = SubtitleDoc.Parse(Head(("Song", 2)) +
            Ev(1, 3, "Song", "Kimi no koe ga kikoeru") + Ev(1, 3, "Song", "I can hear your voice") +
            Ev(3, 5, "Song", "Tooi hi no omoide") + Ev(5, 7, "Song", "Mabushii hodo") + Ev(3, 7, "Song", "Memories so bright"), ".ass");
        var p = Plains(Workshop.ForArabic(doc, "eng"));
        Assert.Contains("I can hear your voice", p);
        Assert.Contains("Memories so bright", p);
        Assert.DoesNotContain("Kimi no koe ga kikoeru", p); // its own words still tell
    }

    [Theory]
    [InlineData("Insert Song", "top")]
    [InlineData("InsertSong", "top")]
    [InlineData("insertsong", "top")]
    [InlineData("Themesong", "top")]
    [InlineData("TLsong", "top")]
    [InlineData("Karaoke", "top")]
    [InlineData("KaraokeEN", "top")]
    [InlineData("Kara-OP", "top")]
    [InlineData("OPkara", "top")]
    [InlineData("Songs", "top")]
    [InlineData("Lyrics", "top")]
    [InlineData("Openings", "top")]
    [InlineData("Endings", "top")]
    [InlineData("ED_Eng", "top")]
    [InlineData("OPromaji", "out")] // a song's romaji, run on after OP
    [InlineData("EDromaji", "out")]
    [InlineData("opromaji", "out")]
    [InlineData("OPkanji", "out")]
    [InlineData("EDkanji", "out")]
    [InlineData("Karasuma", "kept")] // Assassination Classroom's
    [InlineData("Takarada", "kept")] // SSSS.Gridman's
    [InlineData("Akara", "kept")]    // a word inside a name, after its capital
    [InlineData("Pending", "kept")]
    [InlineData("Songbird", "kept")]
    [InlineData("Kanjiro", "kept")]
    public void SongWordsInAStyleName_CountOnlyAsWords(string style, string outcome)
    {
        // A lyric goes on top where it overlaps dialogue, a romaji or kanji one is left out; a character's line stays as it is.
        var doc = SubtitleDoc.Parse(AssHead +
            $"Dialogue: 0,0:00:01.00,0:00:04.00,{style},,0,0,0,,Hold my hand\n" +
            "Dialogue: 0,0:00:03.00,0:00:05.00,Default,,0,0,0,,Yes, sir!\n", ".ass");
        var texts = Workshop.ForArabic(doc, "eng").Events.Select(e => e.Text).ToList();
        Assert.Equal(outcome switch { "top" => new[] { "{\\an8}Hold my hand", "Yes, sir!" }, "out" => new[] { "Yes, sir!" }, _ => new[] { "Hold my hand", "Yes, sir!" } },
            texts);
    }

    [Fact]
    public void ALyricOverAnyLineAtTheBottom_GoesOnTop()
    {
        // Karasuma's style has "kara" inside it, a note's style "Note": neither is dialogue to the speech check, but both sit
        // at the bottom, where a lyric would land on them.
        var doc = SubtitleDoc.Parse(Head(("Karasuma", 2), ("TL Note", 2)) +
            Ev(1, 4, "Karasuma", "Everyone, focus.") + Ev(1, 4, "OP TL", "Your voice calls") +
            Ev(10, 12, "TL Note", "Kara means from") + Ev(10, 12, "OP TL", "Hold my hand") +
            Ev(20, 22, "OP TL", "Alone at night"), ".ass");
        Assert.Equal(new[] { "Everyone, focus.", "{\\an8}Your voice calls", "Kara means from", "{\\an8}Hold my hand", "Alone at night" },
            Workshop.ForArabic(doc, "eng").Events.Select(e => e.Text));
    }

    [Fact]
    public void ChineseSongLines_FromChinese_AreTranslated()
    {
        // Chinese is written in kanji too: from Chinese only kana marks a Japanese line; from English both are left out.
        var srt = SubtitleDoc.Parse("1\n00:00:01,000 --> 00:00:05,000\n♪ 我们一起走 ♪\n\n2\n00:00:06,000 --> 00:00:08,000\n你好。\n\n" +
                                    "3\n00:00:09,000 --> 00:00:12,000\n♪ 君の声が聞こえる ♪\n\n", ".srt");
        Assert.Equal(new[] { "♪ 我们一起走 ♪", "你好。" }, Workshop.ForArabic(srt, "chi").Events.Select(e => e.Text));
        Assert.Equal(new[] { "你好。" }, Workshop.ForArabic(srt, "eng").Events.Select(e => e.Text));
    }
}
