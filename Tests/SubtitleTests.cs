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

public class SubtitleDocTests
{
    const string Srt = "1\n00:00:01,000 --> 00:00:02,500\nHello there.\nSecond line\n\n2\n00:00:03,000 --> 00:00:04,000\n<i>Whisper</i>\n\n";

    [Fact]
    public void SrtRoundTrips()
    {
        var d = SubtitleDoc.Parse(Srt, ".srt");
        Assert.Equal(2, d.Events.Count);
        Assert.Equal(TimeSpan.FromMilliseconds(1000), d.Events[0].Start);
        Assert.Equal("Hello there.\nSecond line", d.Events[0].Text);
        Assert.Equal(Srt, d.ToSrt());
    }

    [Fact]
    public void ReadsBomUtf16AndArabicCodePage()
    {
        var bom = new byte[] { 0xEF, 0xBB, 0xBF }.Concat(Encoding.UTF8.GetBytes(Srt)).ToArray();
        Assert.Equal(2, SubtitleDoc.Parse(SubtitleDoc.Decode(bom)).Events.Count);
        var utf16 = new byte[] { 0xFF, 0xFE }.Concat(Encoding.Unicode.GetBytes(Srt)).ToArray();
        Assert.Equal(2, SubtitleDoc.Parse(SubtitleDoc.Decode(utf16)).Events.Count);
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        var arabic = "1\n00:00:01,000 --> 00:00:02,000\nمرحبا بكم في الفيلم\n\n";
        var cp1256 = Encoding.GetEncoding(1256).GetBytes(arabic);
        Assert.Contains("مرحبا", SubtitleDoc.Decode(cp1256));
    }

    [Fact]
    public void RepairsArabicMojibake()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        var arabic = "مرحبا بكم في الفيلم";
        var broken = Encoding.GetEncoding(1252).GetString(Encoding.UTF8.GetBytes(arabic)); // "Ù…Ø±Ø­Ø¨Ø§…"
        Assert.NotEqual(arabic, broken);
        Assert.Equal(arabic, SubtitleDoc.RepairMojibake(broken));
        Assert.Equal("Café crème", SubtitleDoc.RepairMojibake("Café crème")); // normal text untouched
    }

    internal const string Ass = "[Script Info]\nScriptType: v4.00+\nPlayResX: 1920\nPlayResY: 1080\n\n[V4+ Styles]\n" +
        "Format: Name, Fontname, Fontsize, PrimaryColour, SecondaryColour, OutlineColour, BackColour, Bold, Italic, Underline, StrikeOut, ScaleX, ScaleY, Spacing, Angle, BorderStyle, Outline, Shadow, Alignment, MarginL, MarginR, MarginV, Encoding\n" +
        "Style: Default,Arial,60,&H00FFFFFF,&H000000FF,&H00000000,&H00000000,0,0,0,0,100,100,0,0,1,2,0,2,10,10,10,1\n" +
        "Style: Sign,Arial,40,&H00FFFFFF,&H000000FF,&H00000000,&H00000000,0,0,0,0,100,100,0,0,1,2,0,8,10,10,10,1\n\n" +
        "[Events]\nFormat: Layer, Start, End, Style, Name, MarginL, MarginR, MarginV, Effect, Text\n" +
        "Dialogue: 0,0:00:01.00,0:00:03.50,Default,Naruto,0,0,0,,Believe it, dattebayo!\\NNext line\n" +
        "Dialogue: 0,0:00:02.00,0:00:04.00,Default,,0,0,0,,{\\pos(960,100)}Ichiraku Ramen\n" +
        "Dialogue: 0,0:00:05.00,0:00:06.00,Sign,,0,0,0,,Konoha Academy\n" +
        "Comment: 0,0:00:07.00,0:00:08.00,Default,,0,0,0,,translator note\n" +
        "Dialogue: 1,0:00:09.00,0:00:10.00,Default,,0,0,0,,{\\k20}Ka{\\k30}ra{\\k25}oke\n" +
        "\n[Fonts]\nfontname: a.ttf\n";

    [Fact]
    public void AssRoundTripsExactly_AndKnowsWhatIsASign()
    {
        var d = SubtitleDoc.Parse(Ass, ".ass");
        Assert.True(d.IsAss);
        Assert.Equal(5, d.Events.Count);
        Assert.Equal("Believe it, dattebayo!\\NNext line", d.Events[0].Text); // commas in text survive
        Assert.Equal(Ass, d.ToAss());
        Assert.False(d.IsTopPositioned(d.Events[0]));
        Assert.True(d.IsTopPositioned(d.Events[1])); // \pos near the top
        Assert.True(d.IsTopPositioned(d.Events[2])); // style aligned to the top
        Assert.True(d.Events[3].IsComment);
        Assert.True(SubtitleDoc.IsDrawingOrKaraoke(d.Events[4]));
    }

    [Fact]
    public void AssToSrtPutsSignsOnTop()
    {
        var srt = SubtitleDoc.Parse(Ass, ".ass").ToSrt();
        Assert.Contains("{\\an8}Ichiraku Ramen", srt);
        Assert.Contains("{\\an8}Konoha Academy", srt);
        Assert.Contains("Believe it, dattebayo!\nNext line", srt);
        Assert.DoesNotContain("translator note", srt); // comments aren't shown
        // A vector drawing (a sign's box, say) is a shape: its commands were shown as text in the Arabic SRT,
        // also past a colour change inside it; a sign's words after its box stay.
        var drawn = SubtitleDoc.Parse(Ass.Replace("{\\pos(960,100)}Ichiraku Ramen", "{\\an7\\pos(0,0)\\p1}m 0 0 l 100 0 100 100{\\c&H0000FF&}l 0 100{\\p0}")
            .Replace(",,Konoha Academy", ",,{\\p1}m 0 0 l 300 0{\\p0}Konoha Academy"), ".ass").ToSrt();
        Assert.DoesNotContain("m 0 0", drawn);
        Assert.DoesNotContain("l 0 100", drawn);
        Assert.Contains("{\\an8}Konoha Academy", drawn);
        Assert.Equal(3, SubtitleDoc.Parse(drawn, ".srt").Events.Count); // and no empty {\an8} subtitle in its place
    }

    [Fact]
    public void SignsAnywhereOffTheDialogueLine_AreSigns()
    {
        // These went to the bottom of the Arabic SRT, onto the dialogue.
        var d = SubtitleDoc.Parse(Ass, ".ass");
        bool Sign(string text) => d.IsTopPositioned(new SubEvent { Text = text, AssFields = d.Events[0].AssFields });
        Assert.True(Sign("{\\move(960,100,960,150)}Ichiraku Ramen"));
        Assert.True(Sign("{\\an5\\pos(960,540)}Konoha Gate")); // mid-screen
        Assert.True(Sign("{\\pos(960,540)}Konoha Gate"));
        Assert.True(Sign("{\\a6}Old-style top sign"));
        Assert.False(Sign("{\\an3}Over here!{\\an8}"));       // players use the first \an
        Assert.False(Sign("{\\pos(960,1000)}Low line"));
        Assert.True(Sign("{\\an2\\pos(960,120)}NOTICE: Ichiraku (Ramen Shop)")); // anchored at its bottom, but placed high
        Assert.True(Sign("{\\an1\\move(100,120,200,120)}Konoha"));
        Assert.False(Sign("{\\an2\\pos(960,1000)}Low line"));
        Assert.False(Sign("Plain dialogue"));
        // An SSA file numbers style alignments the old way: 10 is the middle of the screen.
        var ssa = SubtitleDoc.Parse(Ass.Replace("[V4+ Styles]", "[V4 Styles]").Replace("0,8,10,10,10,1", "0,10,10,10,10,1"), ".ass");
        Assert.True(ssa.IsTopPositioned(ssa.Events[2]));
        Assert.False(ssa.IsTopPositioned(ssa.Events[0]));
    }

    [Fact]
    public void LayeredSignsAndTemplatedKaraoke_InTheSrt()
    {
        // A sign drawn in two layers showed twice; a karaoke template's syllables (one "fx" line each) stood in a column.
        var d = SubtitleDoc.Parse(Ass.Replace("Comment: 0,0:00:07.00,0:00:08.00,Default,,0,0,0,,translator note\n",
            "Dialogue: 0,0:00:07.00,0:00:08.00,Sign,,0,0,0,,{\\bord8\\blur4}Ichiraku Ramen\n" +
            "Dialogue: 1,0:00:07.00,0:00:08.00,Sign,,0,0,0,,{\\bord2}Ichiraku Ramen\n" +
            "Dialogue: 0,0:00:11.00,0:00:12.00,Default,,0,0,0,fx,{\\an5\\pos(560,40)}ka\n"), ".ass");
        Assert.True(SubtitleDoc.IsDrawingOrKaraoke(d.Events.Single(e => e.Text.EndsWith("}ka")))); // not sent to the AI, not cleaned
        var srt = d.ToSrt();
        Assert.Single(Regex.Matches(srt, "00:00:07,000 -->"));
        Assert.DoesNotContain("00:00:11,000", srt);
    }

    [Fact]
    public void OnlyRealTagsAreTags()
    {
        Assert.Equal("Hi", SubtitleDoc.StripTags("<font color=\"#ffff00\"><I>Hi</I></font>"));
        Assert.Equal("<Busan, 1987>", SubtitleDoc.StripTags("<Busan, 1987>")); // a caption that looks like <b…>: it was deleted as empty
    }
}

public class CleanerTests
{
    static SubtitleDoc Srt(params (double A, double B, string T)[] ev)
    {
        var sb = new StringBuilder();
        int n = 1;
        foreach (var (a, b, t) in ev)
            sb.Append($"{n++}\n{TimeSpan.FromSeconds(a):hh\\:mm\\:ss\\,fff} --> {TimeSpan.FromSeconds(b):hh\\:mm\\:ss\\,fff}\n{t}\n\n");
        return SubtitleDoc.Parse(sb.ToString(), ".srt");
    }

    [Fact]
    public void RemovesAdsAndHearingImpairedTags()
    {
        var d = Srt((1, 3, "Subtitles by XYZ - www.example.com"), (4, 6, "[DOOR CREAKS]"), (7, 9, "JOHN: Where were you?"),
            (10, 12, "(SIGHS) Fine.\n- I know."), (13, 15, "A normal line"), (16, 18, "Visit opensubtitles today"), (19, 21, "♪"),
            (22, 24, "{\\an8}[DOOR OPENS] Who's there?"), (25, 27, "<i>[MUSIC] La la</i>"), (28, 30, "<3 you > me"));
        var c = Cleaner.Clean(d, new CleanOptions { FixRtl = false, Readability = false });
        Assert.Equal(new[] { "Where were you?", "Fine.\n- I know.", "A normal line", "{\\an8}Who's there?", "<i>La la</i>", "<3 you > me" },
            c.Events.Select(e => e.Text));
    }

    [Theory]
    [InlineData("Subtitles by XYZ Group", true)]
    [InlineData("Translated by: John Smith", true)]
    [InlineData("Sync and corrections by n17t01", true)]
    [InlineData("- Synced by honeybunny -", true)]
    [InlineData("Watch more at www.example.com", true)]
    [InlineData("Support us on Patreon", true)]
    [InlineData("Downloaded from YTS.MX", true)]
    [InlineData("follow @subsgroup for more", true)]
    [InlineData("ترجمة: محمد علي", true)]
    [InlineData("ترجمة وتعديل: فريق الترجمة", true)]
    [InlineData("تمت الترجمة بواسطة أحمد", true)]
    [InlineData("Will you support us?", false)]
    [InlineData("Become a member of the council.", false)]
    [InlineData("I wanted...to tell you.", false)]
    [InlineData("The letter was translated by my father.", false)]
    [InlineData("I stand corrected.", false)]
    [InlineData("Email me @ home.", false)]
    [InlineData("أحتاج إلى ترجمة لهذه الرسالة", false)]
    [InlineData("هذه الترجمة غير دقيقة", false)]
    [InlineData("Captain Yuto, by the gate!", false)]
    [InlineData("Timing is everything, by the way.", false)]
    [InlineData("Edited out by the network, they said.", false)]
    [InlineData("Translation from Japanese is hard.", false)]
    [InlineData("Subtitles ripped by Kuroi", true)]
    [InlineData("Sync, corrections: by GoldenBeard", true)]
    [InlineData("Subtitles downloaded from Podnapisi", true)]
    // Review round 5: dialogue the ad rules deleted.
    [InlineData("Can you buy me a coffee?", false)]
    [InlineData("Fixed by tomorrow, I promise.", false)]
    [InlineData("Translated by whom?", false)]
    [InlineData("Downloaded from the internet.", false)]
    [InlineData("Will you support us on this?", false)]
    [InlineData("I met her on match.com.", false)]
    [InlineData("She tagged @aqua_hoshino.", false)]
    [InlineData("Subtitles by explosiveskull", true)]
    [InlineData("Watch free movies online at fmovies.to", true)]
    [InlineData("fmovies.to", true)]
    [InlineData("Buy me a coffee: buymeacoffee.com/subsguy", true)]
    [InlineData("Support us and become VIP member to remove all ads", true)]
    public void JunkLinesOnly(string line, bool junk) => Assert.Equal(junk, Cleaner.IsAd(line));

    [Fact]
    public void KeepsAssTagsWhileCleaningWords()
    {
        var d = SubtitleDoc.Parse("[Script Info]\n\n[Events]\nFormat: Layer, Start, End, Style, Name, MarginL, MarginR, MarginV, Effect, Text\n" +
                                  "Dialogue: 0,0:00:01.00,0:00:02.00,Default,,0,0,0,,{\\i1}[gasps] {\\i0}No way!\n" +
                                  "Dialogue: 0,0:00:03.00,0:00:04.00,Default,,0,0,0,,{\\k20}Ka{\\k30}ra [sic]\n" +
                                  "Dialogue: 0,0:00:05.00,0:00:06.00,Default,,0,0,0,,That's {\\i1}my{\\i0} {\\i1}line{\\i0}!\n" +
                                  "Dialogue: 0,0:00:07.00,0:00:08.00,Default,,0,0,0,,{\\i1}JOHN: Hi.{\\i0}\n" +
                                  "Dialogue: 0,0:00:09.00,0:00:10.00,Default,,0,0,0,,Hey {\\i1}[gasps] {\\i0}you.\n" +
                                  "Dialogue: 0,0:00:11.00,0:00:12.00,Default,,0,0,0,,{\\an3}- Over here!\\N{\\an8}- [WHISTLES]\n" +
                                  "Dialogue: 0,0:00:13.00,0:00:14.00,Default,,0,0,0,,{\\an8}EPISODE 12: Ichiraku (Ramen Shop)\n" +
                                  "Dialogue: 0,0:00:00.50,0:00:00.90,Default,,0,0,0,,Earlier line\n" +
                                  "Dialogue: 0,0:00:15.00,0:00:16.00,Default,,0,0,0,,[man speaking\\Nover radio]\\NUnit 12.\n" +
                                  "Dialogue: 0,0:00:17.00,0:00:18.00,Default,,0,0,0,,Have you watched {\\i1}CSI: Miami{\\i0}?\n" +
                                  "Dialogue: 0,0:00:19.00,0:00:20.00,Default,,0,0,0,,- {\\i1}Hello?{\\i0} - MAN: Who's there?\n" +
                                  "Dialogue: 0,0:00:21.00,0:00:22.00,Default,,0,0,0,,{\\i1}[man on radio]\\NUnit 12, respond.{\\i0}\n" +
                                  "Dialogue: 0,0:00:23.00,0:00:24.00,Default,,0,0,0,,{\\t(0,500,\\fscx120)}Grow!\n" +
                                  "Dialogue: 0,0:00:25.00,0:00:26.00,Default,,0,0,0,,{\\i1}- JOHN: Over here!{\\i0}\n", ".ass");
        var c = Cleaner.Clean(d, new CleanOptions { FixRtl = false, Readability = false });
        Assert.Equal("{\\i1}{\\i0}No way!", c.Events[0].Text);
        Assert.Equal("{\\k20}Ka{\\k30}ra [sic]", c.Events[1].Text); // karaoke untouched
        Assert.Equal("That's {\\i1}my{\\i0} {\\i1}line{\\i0}!", c.Events[2].Text); // was glued into "myline"
        Assert.Equal("{\\i1}Hi.{\\i0}", c.Events[3].Text);
        Assert.Equal("Hey {\\i1}{\\i0}you.", c.Events[4].Text); // one space left, not two
        Assert.Equal("{\\an3}Over here!", c.Events[5].Text);   // the dropped line's {\an8} doesn't move it to the top
        Assert.Equal("{\\an8}EPISODE 12: Ichiraku (Ramen Shop)", c.Events[6].Text); // a sign's words are not sounds or labels
        Assert.Equal("Earlier line", c.Events[7].Text);          // file order kept: ASS draws a layer in that order
        Assert.Equal("Unit 12.", c.Events[8].Text);              // a sound wrapped onto the next line
        Assert.Equal("Have you watched {\\i1}CSI: Miami{\\i0}?", c.Events[9].Text); // a label only where the words start: was "{\i1}Miami"
        Assert.Equal("- {\\i1}Hello?{\\i0} - Who's there?", c.Events[10].Text);     // and where a second speaker starts
        Assert.Equal("{\\i1}Unit 12, respond.{\\i0}", c.Events[11].Text);           // the voice stays italic
        Assert.Equal("{\\t(0,500,\\fscx120)}Grow!", c.Events[12].Text);              // a tag's ( ) is no sound
        Assert.Equal("{\\i1}Over here!{\\i0}", c.Events[13].Text);                   // a label after the dash
    }

    [Fact]
    public void AssItalics_StayWhereTheyAre_InTheSrt()
    {
        // One italic word made the whole line italic, an empty {\i1}{\i0} too, and an italic style lost its italics.
        var d = SubtitleDoc.Parse(SubtitleDocTests.Ass.Replace("Next line\n", "Next line\n" +
                "Dialogue: 0,0:00:11.00,0:00:12.00,Default,,0,0,0,,It's {\\i1}your{\\i0} fault, not mine!\n" +
                "Dialogue: 0,0:00:13.00,0:00:14.00,Default,,0,0,0,,{\\i1}{\\i0}What was that?\n" +
                "Dialogue: 0,0:00:15.00,0:00:16.00,Thought,,0,0,0,,I have to hide it.\\N{\\i1} Now.\n" +
                "Dialogue: 0,0:00:17.00,0:00:18.00,Thought,,0,0,0,,I have to hide it. {\\rDefault}Now!\n" +
                "Dialogue: 0,0:00:19.00,0:00:20.00,Default,,0,0,0,,{\\i1}Still {\\iclip(0,0,10,10)}italic\n" +
                "Dialogue: 0,0:00:21.00,0:00:22.00,Default,,0,0,0,,{\\i1}Who was that?\\N{\\i0}\n" + // an edge \N is no line, inside the italics too
                "Dialogue: 0,0:00:23.00,0:00:24.00,Default,,0,0,0,,{\\i1}\\NWhere is he?{\\i0}\n" +
                "Dialogue: 0,0:00:25.00,0:00:26.00,Thought,,0,0,0,,Narration line\\N\n")
            .Replace("Style: Sign,", "Style: Thought,Arial,60,&H00FFFFFF,&H000000FF,&H00000000,&H00000000,0,-1,0,0,100,100,0,0,1,2,0,2,10,10,10,1\nStyle: Sign,"), ".ass");
        var srt = SubtitleDoc.Parse(d.ToSrt(), ".srt").Events.Select(e => e.Text).ToList();
        Assert.Contains("It's <i>your</i> fault, not mine!", srt);
        Assert.Contains("What was that?", srt);
        Assert.Contains("<i>I have to hide it.\nNow.</i>", srt);
        Assert.Contains("<i>I have to hide it. </i>Now!", srt);
        Assert.Contains("<i>Still italic</i>", srt); // \iclip is a clip, not italics
        Assert.Contains("<i>Who was that?</i>", srt);
        Assert.Contains("<i>Where is he?</i>", srt);
        Assert.Contains("<i>Narration line</i>", srt);
    }

    [Fact]
    public void Readability_SplitsLongLines_AndExtendsFlashes()
    {
        var d = Srt((1, 1.2, "Short"), (1.5, 4, "This is a rather long subtitle line that really should be split in two"), (5, 7, "Next"));
        var c = Cleaner.Clean(d, new CleanOptions { FixRtl = false });
        Assert.True(c.Events[0].End - c.Events[0].Start >= TimeSpan.FromMilliseconds(260)); // up to the next one
        Assert.True(c.Events[0].End <= c.Events[1].Start);
        var lines = c.Events[1].Text.Split('\n');
        Assert.Equal(2, lines.Length);
        Assert.True(Math.Abs(lines[0].Length - lines[1].Length) < 12);
    }

    [Fact]
    public void ArabicGetsRightToLeftMarks_AfterLeadingTags()
    {
        var d = Srt((1, 3, "مرحبا، كيف حالك؟"), (4, 6, "{\\an8}لافتة"), (7, 9, "English stays"), (10, 12, "{\\an8} إذن نركض."));
        var c = Cleaner.Clean(d, new CleanOptions());
        Assert.Equal("‏مرحبا، كيف حالك؟‏", c.Events[0].Text);
        Assert.Equal("{\\an8}‏لافتة‏", c.Events[1].Text);
        Assert.Equal("English stays", c.Events[2].Text);
        // The 27B model left a space after the tag (Bright Lights' Arabic): none at the start of the line,
        // also with hearing-impaired removal switched off.
        Assert.Equal("{\\an8}‏إذن نركض.‏", c.Events[3].Text);
        Assert.Equal(c.Events[3].Text, Cleaner.Clean(d, new CleanOptions { RemoveHearingImpaired = false }).Events[3].Text);
        // Cleaning twice doesn't add marks twice (it did after a leading tag).
        Assert.Equal(c.Events.Select(e => e.Text), Cleaner.Clean(c, new CleanOptions()).Events.Select(e => e.Text));
    }

    // Found by review. Each is cleaned with the defaults, then again: the second pass changes nothing.
    [Theory]
    [InlineData("{\\an8} <i> Who's there?</i>", "{\\an8}<i>Who's there?</i>")] // spaces between leading tags too
    [InlineData("<Busan, 1987> Let's go.", "<Busan, 1987> Let's go.")]       // looks like a tag, is words
    [InlineData("{laughing} Okay.", "{laughing} Okay.")]
    [InlineData("‏(يتنهد) حسناً", "‏حسناً‏")]                  // after a right-to-left mark
    [InlineData("{\\an8}‏ إذن نركض.‏", "{\\an8}‏إذن نركض.‏")]
    [InlineData("{\\an8}WANTED: DEAD OR ALIVE", "{\\an8}WANTED: DEAD OR ALIVE")] // after a tag a label can't be told from a caption
    [InlineData("{\\an8}[DOOR OPENS] JOHN: Who's there?", "{\\an8}JOHN: Who's there?")]
    [InlineData("Hey <i>[gasps] </i>you.", "Hey you.")]                          // one space left, not two; no empty <i></i>
    [InlineData("<i>[THUNDER RUMBLING]</i>\n- Get inside!", "Get inside!")]
    [InlineData("<b><i>[SIGHS]</i></b>\n- Fine.", "Fine.")]
    [InlineData("<i>[man speaking</i>\n<i>over radio]</i>\n- Unit 12.", "Unit 12.")]
    [InlineData("[<i>man on radio\nspeaking] Unit 12.</i>", "<i>Unit 12.</i>")]  // the italics opened inside the sound stay
    [InlineData("Holy sh*t, what the f*!", "Holy sh*t, what the f*!")]
    [InlineData("*uck this sh*t.", "*uck this sh*t.")]
    [InlineData("- <i>-Wait!</i>", "- <i>-Wait!</i>")]                         // a second dash: settled in one pass
    [InlineData("هذا سطر عربي طويل نوعا ما فيه كلمات كثيرة", "‏هذا سطر عربي طويل نوعا ما فيه كلمات كثيرة‏")] // marks take no room
    [InlineData("‏ إذن نركض.", "‏إذن نركض.‏")]                  // no space after a mark either
    [InlineData("I can't believe you said <font color=\"#ffff00\" face=\"Arial\">that to her, you know.</font>",
                "I can't believe you said\n<font color=\"#ffff00\" face=\"Arial\">that to her, you know.</font>")] // not split inside the tag
    [InlineData("Holy sh*t, what the f*ck?", "Holy sh*t, what the f*ck?")]   // two censored words, not one *sound*: was "Holy shck?"
    [InlineData("What the f**k is this sh*t?", "What the f**k is this sh*t?")]
    [InlineData("Hey, *whispering* come here.", "Hey, come here.")]
    [InlineData("- [man speaking indistinctly\nover police radio]\n- Unit 12, respond.", "Unit 12, respond.")] // a sound wrapped onto two lines
    [InlineData("Let's go. [car engine\nstarting in distance]", "Let's go.")]
    [InlineData("<i>(CROWD CHEERING\nAND APPLAUDING)</i>", "")]
    [InlineData(" - What? - Nothing.", "- What? - Nothing.")]                  // two speakers on one line keep the first dash
    [InlineData(" - Did you lock the back door before we left? - Yes, I checked it twice.",
                "- Did you lock the back door before we left?\n- Yes, I checked it twice.")] // split where the second speaker starts
    [InlineData("Are you coming with us tonight? - No, I can't, I have work.", "Are you coming with us tonight?\n- No, I can't, I have work.")]
    [InlineData("We were so close to the end - and then it all fell apart.", "We were so close to the end -\nand then it all fell apart.")] // no fake second speaker
    [InlineData("- [GASPS]\n- I was going to tell you - but I didn't know how to say it.", "I was going to tell you - but\nI didn't know how to say it.")]
    [InlineData("<i>هذا سطر عربي طويل نوعا ما فيه كلمات كثيرة! [يضحك]</i>", "<i>‏هذا سطر عربي طويل نوعا ما فيه كلمات كثيرة! </i>‏")] // 42: split on no clean
    [InlineData("{\\an8}[MAN ON TV]\nWe interrupt this program.", "{\\an8}We interrupt this program.")] // still on top
    [InlineData("<i>[SIGHS]\nI'm so tired.</i>", "<i>I'm so tired.</i>")]
    [InlineData("-40 degrees tonight.", "-40 degrees tonight.")]             // a minus, not a dialogue dash
    [InlineData("--and then he left.", "--and then he left.")]
    [InlineData("<i>- What?</i>", "<i>What?</i>")]
    [InlineData("‏- [يتنهد]\n‏- حسناً", "‏حسناً‏")]       // the dash-only line goes
    [InlineData("‏[موسيقى]", "")]                                          // nothing left to read: the subtitle goes
    [InlineData("That's > 50% of the vote, which is more than enough to win it", "That's > 50% of the vote, which\nis more than enough to win it")]
    // Review round 4.
    [InlineData("(I can't let him find out...\nnot until the festival is over)", "(I can't let him find out...\nnot until the festival is over)")] // a thought, not a sound
    [InlineData("(Just breathe. Stay calm.)", "(Just breathe. Stay calm.)")]
    [InlineData("مرحبا.\n(يتنهد\nبعمق)", "‏مرحبا.‏")]                 // a wrapped Arabic sound at its own line's start is a sound
    [InlineData("<i>(What should I do now?)</i>", "<i>(What should I do now?)</i>")]
    [InlineData("Can't make it :( Call you later :)", "Can't make it :( Call you later :)")]
    [InlineData("(SIGHS) Fine.", "Fine.")]
    [InlineData("- I was just going to tell you that-- - Tell me what? Say it, go on.", "- I was just going to tell you that--\n- Tell me what? Say it, go on.")]
    [InlineData("- <i>Hello? Is anyone there? Hello?</i> - Yeah, I'm here, what do you want?", "- <i>Hello? Is anyone there? Hello?</i>\n- Yeah, I'm here, what do you want?")]
    [InlineData("- I was going to-- - To what?", "- I was going to-- - To what?")]
    [InlineData("- If you'd just let me finish— - No, you listen to me.", "- If you'd just let me finish—\n- No, you listen to me.")]
    [InlineData("- Are you sure you want to do this, Jack? - [sighs]", "Are you sure you want to do this, Jack?")] // a turn that was only a sound
    [InlineData("- Are you okay? - [groans]", "Are you okay?")]
    [InlineData("- [sighs] - What is it?", "What is it?")]
    [InlineData("- Are you okay? - <i>[groans]</i>", "Are you okay?")]
    [InlineData("- [sighs] - JOHN: What is it?", "What is it?")]                 // the label came to the front only then: it showed
    [InlineData("- What? - [sighs] - JOHN: Nothing.", "- What? - Nothing.")]
    [InlineData("--and then he left. - [sighs]", "--and then he left.")]       // its "--" went with the empty turn
    [InlineData("قالت: \"لا تثق بـ(مايك)\".", "‏قالت: \"لا تثق بـ(مايك)\".‏")]   // Arabic ( ) inside a sentence marks a name
    [InlineData("مطعم (لوك)", "‏مطعم (لوك)‏")]
    [InlineData("\"(سارة): أين أنت؟ أنا أنتظرك\"", "‏\"(سارة): أين أنت؟ أنا أنتظرك\"‏")]
    [InlineData("هل أنت متأكد من هذا القرار ؟ لأنني لست متأكداً أبداً", "‏هل أنت متأكد من هذا القرار ؟‏\n‏لأنني لست متأكداً أبداً‏")] // no line starts with ؟
    [InlineData("لا أعرف ما الذي حدث هنا ! لكنني سأكتشف ذلك قريباً", "‏لا أعرف ما الذي حدث هنا !‏\n‏لكنني سأكتشف ذلك قريباً‏")]
    [InlineData("- JOHN: Where were you last night? - MARA: At the office.", "- Where were you last night?\n- At the office.")] // the second label too
    [InlineData("- JOHN: Hi. - MARA: Hello.", "- Hi. - Hello.")]
    // Review round 5.
    [InlineData("- MAN: [grunts] - Get back!", "Get back!")]                     // an empty turn only once its label is gone: was "- - Get back!"
    [InlineData("- MAN: [grunts] - JOHN: Get back!", "Get back!")]
    [InlineData("- [sighs] - I just thought --", "I just thought --")]
    [InlineData("<i>- [groans]</i> - What happened?", "What happened?")]          // no "<i></i>" left
    [InlineData("<i>(SIGHS) </i>Fine.", "Fine.")]
    [InlineData("Can't make it :-( Call you later :-)", "Can't make it :-( Call you later :-)")] // faces with a nose or a tear
    [InlineData("<i>Sorry :'( Call me later :')</i>", "<i>Sorry :'( Call me later :')</i>")]
    [InlineData("Can't come :-(\nCall you later :-)", "Can't come :-(\nCall you later :-)")] // a face across a line break
    [InlineData("(MAN ON P.A.) Attention, all passengers.", "Attention, all passengers.")] // a caption's ( ), whatever its dots
    [InlineData("(PHONE RINGING...)\nHello?", "Hello?")]
    [InlineData("NARRATOR (V.O.): It was the summer of 1969.", "It was the summer of 1969.")]
    [InlineData("(WHAT DO I DO NOW?)", "(WHAT DO I DO NOW?)")]                     // in capitals with nothing else: maybe a thought
    [InlineData("(Gunshots!)\n- Get down!", "(Gunshots!)\n- Get down!")]
    [InlineData("ذهبنا أمس مع العائلة إلى مطعم (لوك) وتناولنا العشاء هناك معاً", "‏ذهبنا أمس مع العائلة إلى مطعم (لوك)‏\n‏وتناولنا العشاء هناك معاً‏")] // not split before "(لوك)"
    [InlineData("Last night we stayed up watching CSI: Miami until it was almost two.", "Last night we stayed up watching CSI:\nMiami until it was almost two.")] // nor before "CSI:"
    [InlineData("- When will it be ready? - Fixed by Monday.", "- When will it be ready?\n- Fixed by Monday.")] // dialogue, not a credit
    [InlineData("- Who wrote this?\n- Translated by my father.", "- Who wrote this?\n- Translated by my father.")]
    [InlineData("Did you check imdb.com?", "Did you check imdb.com?")]
    public void ReviewedCases(string line, string expected)
    {
        var c = Cleaner.Clean(Srt((1, 3, line)), new CleanOptions());
        Assert.Equal(expected, c.Events.SingleOrDefault()?.Text ?? "");
        Assert.Equal(c.Events.Select(e => e.Text), Cleaner.Clean(c, new CleanOptions()).Events.Select(e => e.Text));
    }

    [Fact]
    public void ArabicTypedBackwards_IsPutInReadingOrder()
    {
        // Typed for players that lay every line out left to right (".مرحبا", "مرحبا -"): the marks showed it backwards.
        var back = Srt((1, 2, "!مرحبا يا صديقي -\n؟كيف حالك -"), (3, 4, "أنا بخير -"), (5, 6, "<i>...لا أعرف</i>"), (7, 8, "كيف حالك؟"));
        var c = Cleaner.Clean(back, new CleanOptions());
        // A one-line subtitle's dash, once in front, is noise like any other: it went only on a second clean.
        Assert.Equal(new[] { "‏- مرحبا يا صديقي!‏\n‏- كيف حالك؟‏", "‏أنا بخير‏", "<i>‏لا أعرف...</i>‏", "‏كيف حالك؟‏" },
            c.Events.Select(e => e.Text));
        // One such line alone proves nothing, nor three among many typed the right way.
        Assert.Equal("‏...وبعد ذلك‏", Cleaner.Clean(Srt((1, 2, "...وبعد ذلك")), new CleanOptions()).Events[0].Text);
        var many = Cleaner.Clean(Srt(Enumerable.Range(0, 12).Select(i => (i * 2.0, i * 2 + 1.0, i < 3 ? "...وبعد ذلك" : "أنا بخير.")).ToArray()), new CleanOptions());
        Assert.Equal("‏...وبعد ذلك‏", many.Events[0].Text);
        Assert.Equal(c.Events.Select(e => e.Text), Cleaner.Clean(c, new CleanOptions()).Events.Select(e => e.Text));
        // Typed the right way, a line going on from the last one ("...وبعد ذلك") stays as it is.
        var fwd = Cleaner.Clean(Srt((1, 2, "- مرحبا يا صديقي!\n- كيف حالك؟"), (3, 4, "...وبعد ذلك"), (5, 6, "أنا بخير.")), new CleanOptions());
        Assert.Equal("‏...وبعد ذلك‏", fwd.Events[1].Text);
        // Both ends swap: a dash typed right after the words, "..." typed last, and dots at both ends (review round 4).
        var both = Cleaner.Clean(Srt((1, 2, ".لقد عدت"), (3, 4, "!انتظر-"), (5, 6, "أين كنت؟-\n.في الخارج-"), (7, 8, ".بأننا يجب أن نرحل..."),
            (9, 10, "...لا أعرف..."), (11, 12, "...ربما... -"), (13, 14, "!؟حقاً")), new CleanOptions());
        Assert.Equal(new[] { "‏لقد عدت.‏", "‏انتظر!‏", "‏- أين كنت؟‏\n‏- في الخارج.‏", "‏...بأننا يجب أن نرحل.‏", "‏...لا أعرف...‏", "‏...ربما...‏", "‏حقاً؟!‏" },
            both.Events.Select(e => e.Text));
        Assert.Equal(both.Events.Select(e => e.Text), Cleaner.Clean(both, new CleanOptions()).Events.Select(e => e.Text));
        // An interruption typed right after a word ("كنت سأقول-") is no vote: this file is the right way round.
        var cut = Cleaner.Clean(Srt((1, 2, "كنت سأقول-"), (3, 4, "لكنك قاطعتني-"), (5, 6, "ثم ذهبت-"), (7, 8, "أنا هنا.")), new CleanOptions());
        Assert.Equal("‏كنت سأقول-‏", cut.Events[0].Text);
        // Nor after a word ending in tanween ("شيئاً-"): its mark is part of the word (review round 5).
        var tanween = Srt((1, 2, "كنت سأخبرك شيئاً-"), (3, 4, "ماذا؟"), (5, 6, "لقد كان ذلك رائعاً-"), (7, 8, "كنت أفكر..."), (9, 10, "أنا أيضاً-"), (11, 12, "هل أنت بخير؟"));
        Assert.Equal(new[] { "‏كنت سأخبرك شيئاً-‏", "‏ماذا؟‏", "‏لقد كان ذلك رائعاً-‏", "‏كنت أفكر...‏", "‏أنا أيضاً-‏", "‏هل أنت بخير؟‏" },
            Cleaner.Clean(tanween, new CleanOptions()).Events.Select(e => e.Text));
        // Once turned round, it stays so: a second clean flipped "...كنت أفكر" back, its dashes gone and only dots left to vote.
        var turned = Cleaner.Clean(Srt(new[] { "مرحبا -", "كيف حالك؟ -", "أين كنت -", "لا أعرف -", "تعال هنا -", "اجلس -", "ماذا تريد؟ -", "لا شيء -",
            "حسناً -", "كنت أفكر...", "فيك...", "وفي المستقبل..." }.Select((t, i) => (i * 2.0, i * 2 + 1.0, t)).ToArray()), new CleanOptions());
        Assert.Equal("‏...كنت أفكر‏", turned.Events[9].Text);
        Assert.Equal(turned.Events.Select(e => e.Text), Cleaner.Clean(turned, new CleanOptions()).Events.Select(e => e.Text));
        // A long run of dots followed by words is quick, and so is one of spaces (5 s at 200,000).
        var sw = Stopwatch.StartNew();
        Cleaner.Clean(Srt((1, 2, ".أ"), (3, 4, ".ب"), (5, 6, ".ج"), (7, 8, "د" + new string('.', 5000) + "x")), new CleanOptions());
        Assert.Equal("‏أ ب‏", Cleaner.Clean(Srt((1, 2, ".أ"), (3, 4, ".ب"), (5, 6, ".ج"), (7, 8, "أ" + new string(' ', 200_000) + "ب")), new CleanOptions()).Events[3].Text);
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(2), sw.Elapsed.ToString());
    }

    [Fact]
    public void StyledAss_KeepsItsBrackets_SingleStyleIsCleaned()
    {
        // A fansub has no hearing-impaired tags: its song echo "(Hold my hand)" and "(Never let go)" went as sounds.
        string With(string ass) => ass.Replace("Next line\n", "Next line\n" +
            "Dialogue: 0,0:00:11.00,0:00:12.00,Default,,0,0,0,,Hold my hand (Hold my hand)\n" +
            "Dialogue: 0,0:00:13.00,0:00:14.00,Default,,0,0,0,,(Never let go)\n" +
            "Dialogue: 0,0:00:15.00,0:00:16.00,Default,,0,0,0,,Itadakimasu! (Let's eat!)\n");
        var styled = Cleaner.Clean(SubtitleDoc.Parse(With(SubtitleDocTests.Ass), ".ass"), new CleanOptions { FixRtl = false, Readability = false });
        Assert.Equal(new[] { "Hold my hand (Hold my hand)", "(Never let go)", "Itadakimasu! (Let's eat!)" }, styled.Events.Skip(1).Take(3).Select(e => e.Text));
        // An SDH SRT stored as ASS has one style: its sounds still go.
        var one = SubtitleDoc.Parse(With(SubtitleDocTests.Ass).Replace("Style: Sign,Arial,40,&H00FFFFFF,&H000000FF,&H00000000,&H00000000,0,0,0,0,100,100,0,0,1,2,0,8,10,10,10,1\n", ""), ".ass");
        Assert.Equal(1, one.StyleCount);
        var c = Cleaner.Clean(one, new CleanOptions { FixRtl = false, Readability = false });
        Assert.Equal(new[] { "Hold my hand", "Itadakimasu! (Let's eat!)" }, c.Events.Skip(1).Take(2).Select(e => e.Text));
    }

    [Fact]
    public void AssSignsAndKaraoke_KeepTheirFrameExactTiming()
    {
        // The last frame of a tracked sign hung on into the next shot, stretched to 0.7 s like dialogue.
        var d = SubtitleDoc.Parse("[Script Info]\nPlayResY: 720\n\n[Events]\nFormat: Layer, Start, End, Style, Name, MarginL, MarginR, MarginV, Effect, Text\n" +
            "Dialogue: 0,0:00:10.21,0:00:10.25,Default,,0,0,0,,{\\an5\\pos(615,200)}Konoha Police Station\n" +
            "Dialogue: 0,0:00:11.50,0:00:11.80,Default,,0,0,0,,Short line\n" +
            "Dialogue: 0,0:00:20.00,0:00:20.10,Default,,0,0,0,,{\\k10}ka\n", ".ass");
        var c = Cleaner.Clean(d, new CleanOptions());
        Assert.Equal(TimeSpan.FromSeconds(10.25), c.Events[0].End);
        Assert.Equal(TimeSpan.FromSeconds(12.2), c.Events[1].End); // dialogue still gets its 0.7 s
        Assert.Equal(TimeSpan.FromSeconds(20.1), c.Events[2].End);
    }

    [Fact]
    public void LongLineSplit_LeavesNoLeadingSpace_AndHugeLinesStayFast()
    {
        // With hearing-impaired removal off a double space stays; the split used one of the two.
        var c = Cleaner.Clean(Srt((1, 3, "I can't believe you said that to her,  you know how she gets about it.")),
            new CleanOptions { RemoveHearingImpaired = false });
        Assert.Equal("I can't believe you said that to her,\nyou know how she gets about it.", c.Events[0].Text);
        // A broken file's huge line is cleaned in one pass (the first version of the space rule took minutes on it).
        var sw = Stopwatch.StartNew();
        Cleaner.Clean(Srt((1, 3, "a" + new string(' ', 200_000) + "b"), (4, 6, string.Concat(Enumerable.Repeat("<i> ", 50_000)) + "Hello")), new CleanOptions());
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(5), sw.Elapsed.ToString());
    }
}

/// <summary>Writes Blu-ray PGS for tests: two-colour run-length bitmaps, as a disc would carry them.</summary>
static class PgsWriter
{
    static void Seg(List<byte> o, double t, byte type, byte[] body)
    {
        uint pts = (uint)(t * 90000);
        o.AddRange(new byte[] { (byte)'P', (byte)'G', (byte)(pts >> 24), (byte)(pts >> 16), (byte)(pts >> 8), (byte)pts, 0, 0, 0, 0, type,
            (byte)(body.Length >> 8), (byte)body.Length });
        o.AddRange(body);
    }

    static byte[] Rle(bool[,] px)
    {
        int h = px.GetLength(0), w = px.GetLength(1);
        var o = new List<byte>();
        for (int y = 0; y < h; y++)
        {
            int x = 0;
            while (x < w)
            {
                bool on = px[y, x];
                int n = 1;
                while (x + n < w && px[y, x + n] == on && n < 16000) n++;
                byte color = (byte)(on ? 1 : 0);
                if (color == 0)
                {
                    if (n < 64) o.AddRange(new byte[] { 0, (byte)n });
                    else o.AddRange(new byte[] { 0, (byte)(0x40 | (n >> 8)), (byte)n });
                }
                else if (n < 3) for (int k = 0; k < n; k++) o.Add(color);
                else if (n < 64) o.AddRange(new byte[] { 0, (byte)(0x80 | n), color });
                else o.AddRange(new byte[] { 0, (byte)(0xC0 | (n >> 8)), (byte)n, color });
                x += n;
            }
            o.AddRange(new byte[] { 0, 0 });
        }
        return o.ToArray();
    }

    /// <summary>Each subtitle: a filled rectangle with a hole (so its pixels are checkable), at x, y, from a to b seconds.</summary>
    public static byte[] Write(int screenW, int screenH, params (double A, double B, int X, int Y, int W, int H)[] subs)
    {
        var o = new List<byte>();
        ushort num = 0;
        foreach (var s in subs)
        {
            var px = new bool[s.H, s.W];
            for (int y = 0; y < s.H; y++) for (int x = 0; x < s.W; x++) px[y, x] = !(x > s.W / 3 && x < s.W * 2 / 3 && y > s.H / 3 && y < s.H * 2 / 3);
            var rle = Rle(px);
            Seg(o, s.A, 0x16, new byte[] { (byte)(screenW >> 8), (byte)screenW, (byte)(screenH >> 8), (byte)screenH, 0x10, (byte)(num >> 8), (byte)num, 0x80, 0, 0, 1,
                0, 0, 0, 0, (byte)(s.X >> 8), (byte)s.X, (byte)(s.Y >> 8), (byte)s.Y });
            num++;
            Seg(o, s.A, 0x17, new byte[] { 1, 0, (byte)(s.X >> 8), (byte)s.X, (byte)(s.Y >> 8), (byte)s.Y, (byte)(s.W >> 8), (byte)s.W, (byte)(s.H >> 8), (byte)s.H });
            Seg(o, s.A, 0x14, new byte[] { 0, 0, 0, 16, 128, 128, 0, 1, 235, 128, 128, 255 });
            int len = rle.Length + 4;
            var ods = new List<byte> { 0, 0, 0, 0xC0, (byte)(len >> 16), (byte)(len >> 8), (byte)len, (byte)(s.W >> 8), (byte)s.W, (byte)(s.H >> 8), (byte)s.H };
            ods.AddRange(rle);
            Seg(o, s.A, 0x15, ods.ToArray());
            Seg(o, s.A, 0x80, Array.Empty<byte>());
            // Clear at the end time.
            Seg(o, s.B, 0x16, new byte[] { (byte)(screenW >> 8), (byte)screenW, (byte)(screenH >> 8), (byte)screenH, 0x10, (byte)(num >> 8), (byte)num, 0x00, 0, 0, 0 });
            num++;
            Seg(o, s.B, 0x17, new byte[] { 1, 0, (byte)(s.X >> 8), (byte)s.X, (byte)(s.Y >> 8), (byte)s.Y, (byte)(s.W >> 8), (byte)s.W, (byte)(s.H >> 8), (byte)s.H });
            Seg(o, s.B, 0x80, Array.Empty<byte>());
        }
        return o.ToArray();
    }

    /// <summary>One display set showing all <paramref name="parts"/> at once (one composition, an object and a window each,
    /// each part a solid block), from a to b seconds.</summary>
    public static byte[] WriteTogether(int screenW, int screenH, double a, double b, params (int X, int Y, int W, int H)[] parts)
    {
        var o = new List<byte>();
        var comp = new List<byte> { (byte)(screenW >> 8), (byte)screenW, (byte)(screenH >> 8), (byte)screenH, 0x10, 0, 0, 0x80, 0, 0, (byte)parts.Length };
        var win = new List<byte> { (byte)parts.Length };
        for (int i = 0; i < parts.Length; i++)
        {
            var (x, y, w, h) = parts[i];
            comp.AddRange(new byte[] { 0, (byte)i, (byte)i, 0, (byte)(x >> 8), (byte)x, (byte)(y >> 8), (byte)y });
            win.AddRange(new byte[] { (byte)i, (byte)(x >> 8), (byte)x, (byte)(y >> 8), (byte)y, (byte)(w >> 8), (byte)w, (byte)(h >> 8), (byte)h });
        }
        Seg(o, a, 0x16, comp.ToArray());
        Seg(o, a, 0x17, win.ToArray());
        Seg(o, a, 0x14, new byte[] { 0, 0, 0, 16, 128, 128, 0, 1, 235, 128, 128, 255 });
        for (int i = 0; i < parts.Length; i++)
        {
            var px = new bool[parts[i].H, parts[i].W];
            for (int y = 0; y < parts[i].H; y++) for (int x = 0; x < parts[i].W; x++) px[y, x] = true;
            var rle = Rle(px);
            int len = rle.Length + 4;
            var ods = new List<byte> { 0, (byte)i, 0, 0xC0, (byte)(len >> 16), (byte)(len >> 8), (byte)len,
                (byte)(parts[i].W >> 8), (byte)parts[i].W, (byte)(parts[i].H >> 8), (byte)parts[i].H };
            ods.AddRange(rle);
            Seg(o, a, 0x15, ods.ToArray());
        }
        Seg(o, a, 0x80, Array.Empty<byte>());
        Seg(o, b, 0x16, new byte[] { (byte)(screenW >> 8), (byte)screenW, (byte)(screenH >> 8), (byte)screenH, 0x10, 0, 1, 0x00, 0, 0, 0 });
        Seg(o, b, 0x80, Array.Empty<byte>());
        return o.ToArray();
    }
}

[Collection("ffmpeg")]
public class PgsTests
{
    public PgsTests() => TestEnv.Init();

    [Fact]
    public void DecodesTimingPlacementAndPixels()
    {
        var sup = PgsWriter.Write(1920, 1080, (1.0, 3.0, 400, 900, 300, 60), (5.0, 6.5, 500, 80, 200, 50));
        var subs = Pgs.Read(sup);
        Assert.Equal(2, subs.Count);
        Assert.Equal(TimeSpan.FromSeconds(1), subs[0].Start);
        Assert.Equal(TimeSpan.FromSeconds(3), subs[0].End);
        Assert.Equal((400, 900, 300, 60), (subs[0].X, subs[0].Y, subs[0].Width, subs[0].Height));
        Assert.False(subs[0].IsTop);
        Assert.True(subs[1].IsTop);
        // Corner pixel is the white, opaque colour; the middle is the transparent hole.
        Assert.Equal(255, subs[0].Rgba[3]);
        Assert.True(subs[0].Rgba[0] > 200);
        int mid = ((30 * 300) + 150) * 4;
        Assert.Equal(0, subs[0].Rgba[mid + 3]);
        var png = subs[0].ToPng();
        Assert.Equal(0x89, png[0]);
    }

    [Fact]
    public async Task SurvivesMuxingThroughFfmpeg()
    {
        var dir = TestEnv.NewDir("pgs");
        var sup = Path.Combine(dir, "in.sup");
        await File.WriteAllBytesAsync(sup, PgsWriter.Write(1920, 1080, (1.0, 2.0, 100, 900, 400, 80), (3.0, 4.0, 100, 900, 400, 80)));
        var mkv = Path.Combine(dir, "with.mkv");
        MediaBuilder.Run(new[] { "-y", "-f", "lavfi", "-t", "5", "-i", "color=black:s=1920x1080:r=25", "-i", sup, "-map", "0", "-map", "1",
            "-c:v", "libx264", "-preset", "ultrafast", "-c:s", "copy", "-metadata:s:s:0", "language=eng", mkv });
        var m = await MediaInfo.ProbeAsync(mkv, default);
        Assert.Equal("hdmv_pgs_subtitle", Assert.Single(m.Subtitles).Codec);
        var back = Path.Combine(dir, "back.sup");
        MediaBuilder.Run(new[] { "-y", "-copyts", "-i", mkv, "-map", "0:s:0", "-c", "copy", "-f", "sup", back });
        var subs = Pgs.Read(await File.ReadAllBytesAsync(back));
        Assert.Equal(2, subs.Count);
        // Muxing moved the subtitle input to start at 0 (ffmpeg's default for every input): 1 s earlier throughout.
        Assert.Equal(subs[0].Start + TimeSpan.FromSeconds(2), subs[1].Start);
    }

    [Fact]
    public void SignOnTopAndLineAtTheBottom_InOneComposition_AreTwo()
    {
        var subs = Pgs.Read(PgsWriter.WriteTogether(1920, 1080, 1.0, 3.0, (600, 60, 700, 50), (500, 900, 900, 60)));
        Assert.Equal(2, subs.Count);
        Assert.Equal((500, 60, 900, 50, true), (subs[0].X, subs[0].Y, subs[0].Width, subs[0].Height, subs[0].IsTop));
        Assert.Equal((500, 900, 900, 60, false), (subs[1].X, subs[1].Y, subs[1].Width, subs[1].Height, subs[1].IsTop));
        Assert.All(subs, s => Assert.Equal((1.0, 3.0), (s.Start.TotalSeconds, s.End.TotalSeconds)));
        // Two lines at the bottom stay one subtitle.
        Assert.Single(Pgs.Read(PgsWriter.WriteTogether(1920, 1080, 1.0, 3.0, (500, 880, 900, 50), (500, 950, 900, 50))));
    }
}

[Collection("ffmpeg")]
public class VobSubTests
{
    public VobSubTests() => TestEnv.Init();

    /// <summary><paramref name="video"/> with subtitle tracks of DVD pictures, made by ffmpeg's own DVD encoder from PGS.</summary>
    internal static void Write(string mkv, string video, params (string Lang, byte[] Sup)[] tracks)
    {
        var dir = Path.GetDirectoryName(mkv)!;
        var args = new List<string> { "-y", "-i", video };
        for (int i = 0; i < tracks.Length; i++)
        {
            var sup = Path.Combine(dir, $"in{i}.sup");
            File.WriteAllBytes(sup, tracks[i].Sup);
            args.AddRange(new[] { "-fix_sub_duration", "-i", sup });
        }
        args.AddRange(new[] { "-map", "0" });
        for (int i = 0; i < tracks.Length; i++) args.AddRange(new[] { "-map", $"{i + 1}", $"-metadata:s:s:{i}", $"language={tracks[i].Lang}" });
        args.AddRange(new[] { "-c:v", "copy", "-c:a", "copy", "-c:s", "dvdsub", mkv });
        MediaBuilder.Run(args.ToArray());
    }

    [Fact]
    public async Task DecodesTimingPlacementAndPixels_AsFfmpegWritesThem()
    {
        var dir = TestEnv.NewDir("vobsub");
        var mkv = Path.Combine(dir, "dvd.mkv");
        Write(mkv, new MediaBuilder(dir).Seconds(6).Audio("aac", 2, "eng").Build("v.mkv"),
            ("eng", PgsWriter.Write(720, 480, (1.0, 3.0, 100, 400, 300, 40), (4.0, 5.5, 200, 30, 200, 36))));
        var m = await MediaInfo.ProbeAsync(mkv, default);
        var track = Assert.Single(m.Subtitles);
        Assert.Equal("dvd_subtitle", track.Codec);

        var subs = await VobSub.ReadAsync(mkv, track.Index, default);
        Assert.NotNull(subs);
        Assert.Equal(2, subs.Count);
        // Muxing may move the subtitle input's start; what's between the pictures and how long each shows stays.
        Assert.Equal(3.0, (subs[1].Start - subs[0].Start).TotalSeconds, 1);
        Assert.Equal(2.0, (subs[0].End - subs[0].Start).TotalSeconds, 1);
        Assert.Equal(1.5, (subs[1].End - subs[1].Start).TotalSeconds, 1);
        Assert.Equal((100, 400, 300, 40), (subs[0].X, subs[0].Y, subs[0].Width, subs[0].Height));
        Assert.Equal((720, 480), (subs[0].ScreenWidth, subs[0].ScreenHeight));
        Assert.False(subs[0].IsTop);
        Assert.True(subs[1].IsTop);
        // The frame's corner is white and opaque; the hole in its middle is transparent.
        Assert.Equal(255, subs[0].Rgba[3]);
        Assert.True(subs[0].Rgba[0] > 200);
        Assert.Equal(0, subs[0].Rgba[((20 * 300) + 150) * 4 + 3]);
        // A DVD's small letters go to the AI at twice their size.
        Assert.Equal(2, subs[0].OcrScale);
        Assert.Equal((300 + 24) * 2, ReadPngWidth(subs[0].ToPng(scale: 2)));
    }

    static int ReadPngWidth(byte[] png) => png[16] << 24 | png[17] << 16 | png[18] << 8 | png[19];

    [Fact]
    public void ReadsFfprobesHexDump()
    {
        var dump = "\n00000000: 0b7e 0b5f 0000 0000 0000 0000 0000 0000  .~._............\n00000010: 0102 03                                  ...\n";
        Assert.Equal(new byte[] { 0x0b, 0x7e, 0x0b, 0x5f, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 1, 2, 3 }, VobSub.Hex(dump));
    }

    // 2-bit pixels as a DVD authoring tool codes them (ffmpeg's encoder uses only some of this): codes of 1-4 nibbles, the
    // rest of the line for a last run of 64 or more, a pad nibble at a line's odd end, one field from row 0 or 1.
    static List<byte> Rle(int w, int h, Func<int, int, int> pix, int row)
    {
        var bytes = new List<byte>();
        for (int y = row; y < h; y += 2)
        {
            var nib = new List<int>();
            for (int x = 0; x < w;)
            {
                int c = pix(x, y), n = 1;
                while (x + n < w && pix(x + n, y) == c && n < 255) n++;
                int v = n << 2 | c;
                if (x + n == w && n >= 64) nib.AddRange(new[] { 0, 0, 0, c });
                else if (n < 4) nib.Add(v);
                else if (n < 16) { nib.Add(v >> 4); nib.Add(v & 15); }
                else if (n < 64) { nib.Add(0); nib.Add(v >> 4); nib.Add(v & 15); }
                else { nib.Add(0); nib.Add(v >> 8); nib.Add((v >> 4) & 15); nib.Add(v & 15); }
                x += n;
            }
            if (nib.Count % 2 == 1) nib.Add(0);
            for (int i = 0; i < nib.Count; i += 2) bytes.Add((byte)(nib[i] << 4 | nib[i + 1]));
        }
        return bytes;
    }

    /// <summary>An SPU: its first control sequence at 0 (start, colours, contrast <paramref name="alpha"/>, area, fields),
    /// then the <paramref name="later"/> ones as (delay in s, commands), the last pointing at itself.</summary>
    static byte[] Spu(int x1, int y1, int w, int h, Func<int, int, int> pix, int[] alpha, params (double Delay, byte[] Cmds)[] later)
    {
        var o = new List<byte> { 0, 0, 0, 0 };
        int topOff = o.Count; o.AddRange(Rle(w, h, pix, 0));
        int botOff = o.Count; o.AddRange(Rle(w, h, pix, 1));
        int x2 = x1 + w - 1, y2 = y1 + h - 1;
        var first = new byte[] { 0x01, 0x03, 0x32, 0x10, 0x04, (byte)(alpha[3] << 4 | alpha[2]), (byte)(alpha[1] << 4 | alpha[0]),
            0x05, (byte)(x1 >> 4), (byte)((x1 & 15) << 4 | x2 >> 8), (byte)x2, (byte)(y1 >> 4), (byte)((y1 & 15) << 4 | y2 >> 8), (byte)y2,
            0x06, (byte)(topOff >> 8), (byte)topOff, (byte)(botOff >> 8), (byte)botOff };
        var seqs = new List<(int Delay, byte[] Cmds)> { (0, first) };
        seqs.AddRange(later.Select(l => ((int)Math.Round(l.Delay * 90000 / 1024), l.Cmds)));
        int startPos = o.Count, p = startPos;
        var pos = new List<int>();
        foreach (var s in seqs) { pos.Add(p); p += 4 + s.Cmds.Length + 1; }
        for (int i = 0; i < seqs.Count; i++)
        {
            int next = i + 1 < seqs.Count ? pos[i + 1] : pos[i];
            o.AddRange(new[] { (byte)(seqs[i].Delay >> 8), (byte)seqs[i].Delay, (byte)(next >> 8), (byte)next });
            o.AddRange(seqs[i].Cmds);
            o.Add(0xFF);
        }
        (o[0], o[1], o[2], o[3]) = ((byte)(o.Count >> 8), (byte)o.Count, (byte)(startPos >> 8), (byte)startPos);
        return o.ToArray();
    }

    static readonly int[] Opaque = { 0, 15, 15, 0 };
    static readonly (double, byte[]) StopAt2 = (2.0, new byte[] { 0x02 });
    const string Palette = "size: 720x480\npalette: 000000, ffffff, 000000, 808080, 000000, 000000, 000000, 000000, 000000, 000000, 000000, 000000, 000000, 000000, 000000, 000000\n";

    /// <summary>Pixels of <paramref name="s"/> that show where <paramref name="pix"/> (drawn at x0, y0) has none, or the reverse.</summary>
    static int Wrong(PictureSub s, int x0, int y0, Func<int, int, int> pix)
    {
        int bad = 0;
        for (int y = 0; y < s.Height; y++)
            for (int x = 0; x < s.Width; x++)
                if ((s.Rgba[(y * s.Width + x) * 4 + 3] != 0) != (pix(x + s.X - x0, y + s.Y - y0) != 0)) bad++;
        return bad;
    }

    [Fact]
    public async Task ReadCutOffPartWay_Throws()
    {
        var dir = TestEnv.NewDir("vobsub-cut");
        var mkv = Path.Combine(dir, "dvd.mkv");
        Write(mkv, new MediaBuilder(dir).Seconds(62).Audio("aac", 2, "eng").Build("v.mkv"),
            ("eng", PgsWriter.Write(720, 480, Enumerable.Range(0, 30).Select(k => (k * 2 + 1.0, k * 2 + 2.0, 40, 400, 200, 30)).ToArray())));
        var track = Assert.Single((await MediaInfo.ProbeAsync(mkv, default)).Subtitles);
        var work = Directory.CreateDirectory(Path.Combine(dir, "work")).FullName;
        Assert.Equal(30, (await VobSub.ReadAsync(mkv, track.Index, default))!.Count);
        // A drive that stops answering part way (the reader's own ffprobe just stops there, with no error).
        using var fs = new FileStream(mkv, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        fs.Lock(fs.Length / 2, fs.Length / 4);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            new Workshop(new SubtitleTools(), new[] { "eng" }, _ => { }, (_, _) => { }, _ => { }).OcrAsync(mkv, track, "eng", work, default));
    }

    [Fact]
    public void SignOnTopAndLineAtTheBottom_InOnePicture_AreTwo()
    {
        int Pix(int x, int y) => x >= 200 && x < 520 && (y < 30 || y >= 380) ? 1 : 0;
        var subs = VobSub.Read("", new[] { (1.0, 0.0, Spu(0, 20, 720, 430, Pix, Opaque, StopAt2)) });
        Assert.Equal(2, subs.Count);
        Assert.Equal((200, 20, 320, 30, true), (subs[0].X, subs[0].Y, subs[0].Width, subs[0].Height, subs[0].IsTop));
        Assert.Equal((200, 400, 320, 50, false), (subs[1].X, subs[1].Y, subs[1].Width, subs[1].Height, subs[1].IsTop));
        Assert.All(subs, s => { Assert.Equal(1.0, s.Start.TotalSeconds, 3); Assert.Equal(3.0, s.End.TotalSeconds, 2); });
    }

    [Fact]
    public void TwoLinesAtTheBottom_StayOnePicture()
    {
        int Pix(int x, int y) => x >= 200 && x < 520 && (y < 30 || y >= 40) ? 1 : 0;
        var s = Assert.Single(VobSub.Read("", new[] { (1.0, 0.0, Spu(0, 400, 720, 70, Pix, Opaque, StopAt2)) }));
        Assert.Equal((400, 70), (s.Y, s.Height));
        // Two lines of one sign across the line between top and bottom: still one.
        Assert.Single(VobSub.Read("", new[] { (1.0, 0.0, Spu(0, 150, 720, 70, Pix, Opaque, StopAt2)) }));
        // Far apart, but both at the bottom: still one.
        int Far(int x, int y) => x >= 200 && x < 520 && (y < 30 || y >= 100) ? 1 : 0;
        Assert.Single(VobSub.Read("", new[] { (1.0, 0.0, Spu(0, 300, 720, 130, Far, Opaque, StopAt2)) }));
    }

    [Fact]
    public void ShortRuns_DecodeExactly()
    {
        int Pix(int x, int y) => x % 7 == 0 || x is >= 40 and < 52 or >= 100 and < 140 or >= 200 and < 300 ? 1 : 0;
        var s = Assert.Single(VobSub.Read(Palette, new[] { (1.0, 0.0, Spu(10, 400, 330, 4, Pix, Opaque, StopAt2)) }));
        Assert.Equal(0, Wrong(s, 10, 400, Pix));
    }

    [Fact]
    public void OddNibbleLines_StayAligned()
    {
        int Pix(int x, int y) => x == 0 || (y % 3 == 0 && x == 5) ? 1 : 0;
        var s = Assert.Single(VobSub.Read(Palette, new[] { (1.0, 0.0, Spu(100, 400, 10, 6, Pix, Opaque, StopAt2)) }));
        Assert.Equal((100, 400, 6, 6), (s.X, s.Y, s.Width, s.Height));
        Assert.Equal(0, Wrong(s, 100, 400, Pix));
    }

    [Fact]
    public void Fields_AreInterlacedInOrder()
    {
        // Row 0 black (value 2), the odd rows white (value 1), the other even rows empty.
        int Pix(int x, int y) => y % 2 == 1 && x < 20 ? 1 : x < 20 && y == 0 ? 2 : 0;
        var s = Assert.Single(VobSub.Read(Palette, new[] { (1.0, 0.0, Spu(100, 400, 20, 10, Pix, Opaque, StopAt2)) }));
        Assert.Equal((0, 255), (s.Rgba[0], s.Rgba[3]));
        Assert.Equal((255, 255), (s.Rgba[20 * 4], s.Rgba[20 * 4 + 3]));
        Assert.Equal(0, s.Rgba[2 * 20 * 4 + 3]);
    }

    [Fact]
    public void Fade_ShowsAtItsFullest()
    {
        int Pix(int x, int y) => x is >= 10 and < 30 && y is >= 6 and < 14 ? 1 : 0;
        var spu = Spu(100, 400, 40, 20, Pix, new[] { 0, 0, 0, 0 },
            (0.5, new byte[] { 0x04, 0x00, 0xF0 }), (1.5, new byte[] { 0x04, 0x00, 0x00 }), StopAt2);
        var s = Assert.Single(VobSub.Read("", new[] { (1.0, 0.0, spu) }));
        Assert.Equal(255, s.Rgba[3]);
        Assert.Equal(1.0, s.Start.TotalSeconds, 3);
        Assert.Equal(3.0, s.End.TotalSeconds, 2);
    }
}

/// <summary>
/// Stands in for the built-in model: answers the app's subtitle questions in the right JSON shape, so the plumbing
/// (placeholders, batches, line counts, OCR batching, glossary) is tested without a real model.
/// </summary>
sealed class FakeAi : IDisposable
{
    readonly HttpListener _l = new();
    public string Url { get; }
    public int Requests;
    public Func<string, string>? Translate { get; set; } = t => "[AR] " + t;
    /// <summary>What it reads off the n-th subtitle picture of a question.</summary>
    public Func<int, string> Read { get; set; } = i => $"Read line {i}";
    public double Confidence { get; set; } = 0.92;
    /// <summary>Its verdict on a pair of people's Arabic and its English (ok, wrong or machine).</summary>
    public Func<string, string, string> Review { get; set; } = (_, _) => "ok";
    /// <summary>(minItems, maxItems) of every "lines" list the app asked for.</summary>
    public readonly List<(int Min, int Max)> LineCounts = new();
    /// <summary>The system prompt of every question, and its question.</summary>
    public readonly List<string> Systems = new();
    public readonly List<string> Users = new();
    /// <summary>The answer length the glossary question allowed.</summary>
    public int GlossaryMaxTokens;
    /// <summary>The temperature of every question (-1: none sent).</summary>
    public readonly List<double> Temperatures = new();
    /// <summary>The glossary question, and the fields of its terms in the order the model must write them.</summary>
    public string GlossaryAsk = "";
    public List<string> GlossaryFields = new();
    /// <summary>The last translation batch's answer length and the fields of its lines, in the order the model must write them.</summary>
    public int BatchMaxTokens;
    public List<string> LineFields = new();
    /// <summary>Changes an answer before it goes: (the question, "glossary", "batch", "line" or "ocr"; its temperature; the
    /// answer) to the text sent, or null to send the answer as it is then.</summary>
    public Func<string, double, JsonObject, string?>? Answer { get; set; }

    public FakeAi()
    {
        Url = $"http://localhost:{20000 + Random.Shared.Next(20000)}";
        _l.Prefixes.Add(Url + "/");
        _l.Start();
        _ = Task.Run(Loop);
    }

    async Task Loop()
    {
        while (_l.IsListening)
        {
            HttpListenerContext c;
            try { c = await _l.GetContextAsync(); } catch { return; }
            Interlocked.Increment(ref Requests);
            string reply;
            if (c.Request.Url!.AbsolutePath == "/health") reply = "{\"status\":\"ok\"}";
            else
            {
                var body = JsonNode.Parse(new StreamReader(c.Request.InputStream).ReadToEnd())!;
                lock (Temperatures) Temperatures.Add((double?)body["temperature"] ?? -1);
                if (body["response_format"]?["json_schema"]?["schema"]?["properties"]?["lines"] is { } ls)
                    lock (LineCounts) LineCounts.Add(((int?)ls["minItems"] ?? 0, (int?)ls["maxItems"] ?? 0));
                var msgs = body["messages"]!.AsArray();
                var system = msgs[0]!["content"]!.ToString();
                lock (Systems) Systems.Add(system);
                var userNode = msgs[^1]!["content"]!;
                string user = userNode is JsonArray parts ? parts[0]!["text"]!.ToString() : userNode.ToString();
                lock (Users) Users.Add(user);
                int images = userNode is JsonArray p2 ? p2.Count - 1 : 0;
                JsonObject answer;
                string kind = "batch";
                if (system.StartsWith("You prepare a translation glossary"))
                {
                    kind = "glossary";
                    GlossaryMaxTokens = (int?)body["max_tokens"] ?? 0;
                    GlossaryAsk = user;
                    GlossaryFields = (body["response_format"]?["json_schema"]?["schema"]?["properties"]?["terms"]?["items"]?["properties"] as JsonObject)?
                        .Select(p => p.Key).ToList() ?? new();
                    answer = new JsonObject { ["terms"] = new JsonArray(new JsonObject { ["source"] = "Naruto", ["target"] = "ناروتو", ["note"] = "character" }) };
                }
                else if (system.Contains("read subtitle images"))
                {
                    kind = "ocr";
                    answer = new JsonObject
                    {
                        ["lines"] = new JsonArray(Enumerable.Range(1, images).Select(i => (JsonNode)new JsonObject { ["n"] = i, ["text"] = Read(i) }).ToArray()),
                    };
                }
                else if (user.Contains("Translate this subtitle"))
                {
                    kind = "line";
                    answer = new JsonObject { ["text"] = Translate!(user[(user.IndexOf(':') + 1)..].Trim()) };
                }
                else if (user.Contains("Write the Arabic again with the present"))
                {
                    kind = "present";
                    answer = new JsonObject { ["text"] = Translate!(user) };
                }
                else if (system.StartsWith("You check Arabic subtitles"))
                {
                    kind = "review";
                    var pairs = Regex.Matches(user, @"^(\d+)\. EN: (.*)\n\s+AR: (.*)$", RegexOptions.Multiline);
                    answer = new JsonObject
                    {
                        ["pairs"] = new JsonArray(pairs.Select(m => (JsonNode)new JsonObject
                            { ["n"] = int.Parse(m.Groups[1].Value), ["verdict"] = Review(m.Groups[2].Value, m.Groups[3].Value) }).ToArray()),
                    };
                }
                else
                {
                    BatchMaxTokens = (int?)body["max_tokens"] ?? 0;
                    LineFields = (body["response_format"]?["json_schema"]?["schema"]?["properties"]?["lines"]?["items"]?["properties"] as JsonObject)?
                        .Select(p => p.Key).ToList() ?? new();
                    var lines = Regex.Matches(user[(user.LastIndexOf("Translate:") + 10)..], @"^(\d+)\. (.*)$", RegexOptions.Multiline);
                    answer = new JsonObject
                    {
                        ["lines"] = new JsonArray(lines.Select(m => (JsonNode)new JsonObject { ["n"] = int.Parse(m.Groups[1].Value), ["text"] = Translate!(m.Groups[2].Value) }).ToArray()),
                        ["confidence"] = Confidence,
                    };
                }
                var content = Answer?.Invoke(kind, (double?)body["temperature"] ?? -1, answer) ?? answer.ToJsonString();
                reply = new JsonObject { ["choices"] = new JsonArray(new JsonObject { ["message"] = new JsonObject { ["role"] = "assistant", ["content"] = content } }) }.ToJsonString();
            }
            var bytes = Encoding.UTF8.GetBytes(reply);
            c.Response.ContentType = "application/json";
            await c.Response.OutputStream.WriteAsync(bytes);
            c.Response.Close();
        }
    }

    public void Dispose() { try { _l.Stop(); } catch { } }
}

[Collection("ffmpeg")]
public class TranslatorTests
{
    readonly ITestOutputHelper _out;
    public TranslatorTests(ITestOutputHelper o) { _out = o; TestEnv.Init(); }

    [Fact]
    public async Task KeepsTagsAndTimings_UsesGlossary()
    {
        using var fake = new FakeAi();
        var dir = TestEnv.NewDir("tr");
        var g = new Glossaries(dir);
        var tr = new Translator(new AiClient(fake.Url, "k"), g, _out.WriteLine) { BatchSize = 2 };
        var src = SubtitleDoc.Parse("[Script Info]\n\n[Events]\nFormat: Layer, Start, End, Style, Name, MarginL, MarginR, MarginV, Effect, Text\n" +
            "Dialogue: 0,0:00:01.00,0:00:02.00,Default,,0,0,0,,{\\pos(960,100)}Naruto runs\\Nfast\n" +
            "Dialogue: 0,0:00:03.00,0:00:04.00,Default,,0,0,0,,Hello\n" +
            "Dialogue: 0,0:00:05.00,0:00:06.00,Default,,0,0,0,,{\\k20}Ka{\\k30}ra\n" +
            "Dialogue: 0,0:00:07.00,0:00:08.00,Default,,0,0,0,,Bye\n", ".ass");
        var r = await tr.TranslateAsync(src, "eng", "ara", "Naruto", anime: true, default);
        Assert.Equal("[AR] {\\pos(960,100)}Naruto runs\\Nfast", r.Doc.Events[0].Text);
        Assert.Equal("{\\k20}Ka{\\k30}ra", r.Doc.Events[2].Text); // karaoke left alone
        Assert.Equal(src.Events.Select(e => e.Start), r.Doc.Events.Select(e => e.Start));
        Assert.Equal("ناروتو", Assert.Single(g.Load("Naruto", "ara")).Target); // saved for the next episode
        Assert.Equal(3, r.Lines);
        // Room for all 60 terms one field a line, about 36 tokens each in his run (2,000 cut it off at the 55th), more with
        // what each term is and how a name sounds: 100 each.
        Assert.True(fake.GlossaryMaxTokens >= 60 * 100, fake.GlossaryMaxTokens.ToString());
    }

    [Fact]
    public async Task TheGlossary_SaysWhatATermIsAndHowANameSounds_BeforeWritingIt()
    {
        // The real 27B, the spelling written first: Blake as بلوك ("Block"), and with no jobs asked for, Night Train's
        // conductor as المشغّل ("the operator"). With these first: بليك, and مدير القطار ("the person in charge of the train").
        using var fake = new FakeAi();
        var tr = new Translator(new AiClient(fake.Url, "k"), new Glossaries(TestEnv.NewDir("g")), _out.WriteLine);
        var src = SubtitleDoc.Parse("1\n00:00:01,000 --> 00:00:02,000\nThe conductor knows Blake.\n\n", ".srt");
        await tr.TranslateAsync(src, "eng", "ara", "X", false, default);
        Assert.Equal(new[] { "source", "note", "sound", "target" }, fake.GlossaryFields);
        Assert.Contains("jobs and ranks", fake.GlossaryAsk);
        // With the sound first, Irma came out يرما ("Yirma") in all 10 runs: a first vowel needs its alif.
        Assert.Contains("starts with a vowel starts with an alif", fake.GlossaryAsk);
        await tr.TranslateAsync(src, "jpn", "eng", "X", false, default);
        Assert.DoesNotContain("alif", fake.GlossaryAsk);
    }

    [Fact]
    public async Task EachArabicLine_FirstSaysWhoSaysItAndToWhom_TheFeminineOnlyForAWomanTheLinesShow()
    {
        // The real 27B wrote تفضلي and أعطيني ("come on", "give it to me", to a woman) all through a scene of men, in every
        // run of one film; asked only to whom, it took a man talked about for the one talked to ("what an idiot you are").
        using var fake = new FakeAi();
        var tr = new Translator(new AiClient(fake.Url, "k"), new Glossaries(TestEnv.NewDir("g")), _out.WriteLine);
        var src = SubtitleDoc.Parse(string.Concat(Enumerable.Range(1, 30).Select(i => $"{i}\n00:00:{i:00},000 --> 00:00:{i:00},500\nYes.\n\n")), ".srt");
        await tr.TranslateAsync(src, "eng", "ara", "X", false, default);
        Assert.Equal(new[] { "n", "from", "to", "text" }, fake.LineFields);
        Assert.Contains("not someone it only talks about", fake.Systems.Last());
        Assert.Contains("only when from or to is a woman", fake.Systems.Last());
        // Room for it: 30 short lines take about 35 tokens each with who says them and to whom (600 in all cut the answer off).
        Assert.True(fake.BatchMaxTokens >= 30 * 50, fake.BatchMaxTokens.ToString());
        await tr.TranslateAsync(src, "jpn", "eng", "X", false, default);
        Assert.Equal(new[] { "n", "text" }, fake.LineFields); // English says "you" the same way to everyone
    }

    [Fact]
    public async Task LostPlaceholders_AreRedoneLineByLine()
    {
        using var fake = new FakeAi { Translate = t => Regex.Replace(t, @"⟦\d+⟧", "") };
        var tr = new Translator(new AiClient(fake.Url, "k"), new Glossaries(TestEnv.NewDir("g")), _out.WriteLine);
        var src = SubtitleDoc.Parse("1\n00:00:01,000 --> 00:00:02,000\n<i>One</i>\n\n2\n00:00:03,000 --> 00:00:04,000\nTwo\n\n", ".srt");
        var r = await tr.TranslateAsync(src, "eng", "ara", "X", false, default);
        Assert.Equal(1, r.Fallbacks); // the italic line lost its tags in the batch
        Assert.Equal("Two", r.Doc.Events[1].Text);
    }

    [Fact]
    public async Task EveryTranslationQuestion_AsksForTheModelsBestWording_TheSameEveryRun()
    {
        // At 0.2 the 27B wrote Sky Academy E02's "I never bend my words" right in one run and as "I embalm my words" in the
        // next, at 98%; and Bright Lights' "conductor" as المشغّل ("the operator") where Night Train's had مسؤول القطار.
        using var fake = new FakeAi { Translate = t => Regex.Replace(t, @"⟦\d+⟧", "") }; // the italic line is redone on its own
        var tr = new Translator(new AiClient(fake.Url, "k"), new Glossaries(TestEnv.NewDir("g")), _out.WriteLine);
        var src = SubtitleDoc.Parse("1\n00:00:01,000 --> 00:00:02,000\n<i>One</i>\n\n2\n00:00:03,000 --> 00:00:04,000\nTwo\n\n", ".srt");
        var r = await tr.TranslateAsync(src, "eng", "ara", "X", false, default);
        Assert.Equal(1, r.Fallbacks);
        Assert.Equal(new double[] { 0, 0, 0 }, fake.Temperatures); // the glossary, the batch and the line on its own
    }

    [Theory]
    [InlineData("لقد شعرنا刚才 بزلزال بقوة 9.1.", "ara", true)]   // Chinese inside the Arabic (his excerpt, all three runs)
    [InlineData("بالكوakers", "ara", true)]                       // a word half in Latin (his run)
    [InlineData("Take 5 μg, not 10 Ω.", "eng", false)]           // Greek and letter-like signs are units, not strays
    [InlineData("خذ 5 μg فقط.", "ara", false)]
    [InlineData("هذا مشهدひどい", "ara", true)]
    [InlineData("Привет يا صديقي", "ara", true)]
    [InlineData("أرهم التذاكر، لا الخريطة.", "ara", false)]
    [InlineData("اتصل بالـFBI الآن، وخذ الـiPhone.", "ara", false)] // a tatweel, a name in Latin on its own
    [InlineData("قال OK، ثم ذهب.", "ara", false)]                 // Latin, then an Arabic comma
    [InlineData("{\\an8}<i>‏البوابة السابعة‏</i>", "ara", false)]
    [InlineData("{\\pos(960,120)}سأثبت ذلك!\\Nأنا لا أغيّر كلامي\\hأبداً", "ara", false)] // ASS tags and breaks
    [InlineData("Let them watch. 見てろ", "eng", true)]
    [InlineData("Café au lait, naïve Zoë.", "eng", false)]
    [InlineData("Sensei, the Sky Academy\nentrance exam!", "eng", false)]
    public void ForeignScript_IsLettersNoTranslationMayHave(string line, string to, bool foreign) =>
        Assert.Equal(foreign, Translator.ForeignScript(line, to));

    [Fact]
    public async Task ALineWithLettersOfAnotherScript_IsAskedAgain_WithThatAnswerShown()
    {
        var asked = new List<string>();
        using var fake = new FakeAi
        {
            Translate = t =>
            {
                lock (asked) asked.Add(t);
                return t.Contains("An earlier answer") ? "لقد شعرنا للتو بزلزال." : t.StartsWith("We just") ? "لقد شعرنا刚才 بزلزال." : "اركض.";
            },
        };
        var tr = new Translator(new AiClient(fake.Url, "k"), new Glossaries(TestEnv.NewDir("g")), _out.WriteLine);
        var src = SubtitleDoc.Parse("1\n00:00:01,000 --> 00:00:02,000\nWe just felt a 9.1.\n\n2\n00:00:03,000 --> 00:00:04,000\nRun.\n\n", ".srt");
        var r = await tr.TranslateAsync(src, "eng", "ara", "X", false, default);
        Assert.Equal("لقد شعرنا للتو بزلزال.", r.Doc.Events[0].Text);
        Assert.Equal("اركض.", r.Doc.Events[1].Text);
        Assert.Equal(1, r.Fallbacks);
        Assert.Contains(asked, a => a.Contains("An earlier answer was: لقد شعرنا刚才 بزلزال.") && a.Contains("\"刚才\" in it is not Arabic"));
        Assert.Equal(0.92, r.Confidence, 3);
    }

    [Theory]
    [InlineData("Your chakra wings aren't ready yet.", "أجنحة التشاكرا لديك لم تكن جاهزة بعد.", true)] // Sky Academy, 8d234a1
    [InlineData("She isn't here.", "ولم تكن هنا.", true)]
    [InlineData("You aren't alone.", "لَمْ تَكُنْ وحدك.", true)]                                     // with its vowel marks
    [InlineData("You're not ready.", "لست مستعداً.", false)]                                          // the present
    [InlineData("I wasn't exactly honest.", "لم أكن صادقاً تماماً.", false)]                          // the English is the past
    [InlineData("He's not been well.", "لم يكن بخير.", false)]
    [InlineData("What if you're not on that list?", "ماذا لو لم تكوني على تلك القائمة؟", false)]     // after if (his film)
    [InlineData("He's not one to quit.", "لم يكن ليستسلم أبداً.", false)]                            // "would never"
    [InlineData("Let's not go there.", "لم نكن هناك.", false)]                                       // not "is"
    [InlineData("It isn't over.", "لم ينتهِ الأمر بعد.", false)]                                     // another verb
    public void PastForPresent_IsWasNotForAnEnglishIsNot(string en, string ar, bool flagged) =>
        Assert.Equal(flagged, Translator.PastForPresent(en, ar));

    [Theory]
    [InlineData("أجنحة التشاكرا لديك ليست جاهزة بعد.", "أجنحة التشاكرا لديك ليست جاهزة بعد.")]
    [InlineData("أجنحتك لم تكن جاهزة.", "أجنحة التشاكرا لديك لم تكن جاهزة بعد.")] // still "was not": the batch's line stays
    [InlineData("", "أجنحة التشاكرا لديك لم تكن جاهزة بعد.")]
    [InlineData("أجنحة التشاكرا ليست جاهزة刚才.", "أجنحة التشاكرا لديك لم تكن جاهزة بعد.")]
    public async Task WasNotForAnEnglishIsNot_IsAskedAgain_WithThatPieceShown(string again, string expected)
    {
        // Sky Academy E01 and E02 on 8d234a1: "Your chakra wings aren't ready yet." as لم تكن جاهزة ("weren't ready").
        var asked = new List<string>();
        using var fake = new FakeAi
        {
            Translate = t =>
            {
                lock (asked) asked.Add(t);
                return t.Contains("again with the present") ? again : t.StartsWith("Your") ? "أجنحة التشاكرا لديك لم تكن جاهزة بعد." : "اركض.";
            },
        };
        var tr = new Translator(new AiClient(fake.Url, "k"), new Glossaries(TestEnv.NewDir("g")), _out.WriteLine);
        var src = SubtitleDoc.Parse("1\n00:00:01,000 --> 00:00:02,000\nYour chakra wings aren't ready yet.\n\n2\n00:00:03,000 --> 00:00:04,000\nRun.\n\n", ".srt");
        var r = await tr.TranslateAsync(src, "eng", "ara", "X", true, default);
        Assert.Equal(expected, r.Doc.Events[0].Text);
        Assert.Equal("اركض.", r.Doc.Events[1].Text);
        Assert.Equal(0, r.Fallbacks);
        Assert.Single(asked, a => a.Contains("again with the present"));
        Assert.Contains(asked, a => a.Contains("Arabic: أجنحة التشاكرا لديك لم تكن جاهزة بعد.") && a.Contains("\"لم تكن\" in it is the past") && a.Contains("\"aren't\""));
        await tr.TranslateAsync(src, "jpn", "eng", "X", true, default); // into English: nothing to ask
        Assert.Single(asked, a => a.Contains("again with the present"));
    }

    [Fact]
    public async Task StrayLettersStillThereAfterTwoAsks_Go_TheRestOfTheLineKept()
    {
        // What the 27B did with this line on temperature 0: 刚才 again, every time.
        using var fake = new FakeAi { Translate = _ => "لقد شعرنا刚才 بزلزال ." };
        var tr = new Translator(new AiClient(fake.Url, "k"), new Glossaries(TestEnv.NewDir("g")), _out.WriteLine);
        var src = SubtitleDoc.Parse("1\n00:00:01,000 --> 00:00:02,000\nWe just felt a 9.1.\n\n", ".srt");
        var r = await tr.TranslateAsync(src, "eng", "ara", "X", false, default);
        Assert.Equal("لقد شعرنا بزلزال.", r.Doc.Events[0].Text); // never shown with the Chinese in it
        Assert.Equal(4, fake.Temperatures.Count);              // the glossary, the batch, then the line twice
        Assert.Equal(0.92, r.Confidence, 3);
    }

    [Fact]
    public async Task AWordStillHalfInLatin_LeavesTheLineAsItWas_CountedAgainstTheTranslation()
    {
        using var fake = new FakeAi { Translate = _ => "وصل بالكوakers إلى هنا." };
        var tr = new Translator(new AiClient(fake.Url, "k"), new Glossaries(TestEnv.NewDir("g")), _out.WriteLine);
        var src = SubtitleDoc.Parse("1\n00:00:01,000 --> 00:00:02,000\nThe Quakers came here.\n\n", ".srt");
        var r = await tr.TranslateAsync(src, "eng", "ara", "X", false, default);
        Assert.Equal("The Quakers came here.", r.Doc.Events[0].Text);
        Assert.True(r.Confidence < Workshop.TrustedConfidence, r.Confidence.ToString());
    }

    [Fact]
    public async Task AJapaneseLineLeftInJapanese_CountsAgainstTheEnglish()
    {
        // Before, only an English target line equal to its source with 4 words or more counted: Japanese has no spaces.
        using var fake = new FakeAi { Translate = _ => "見させておけ。俺は怖くない。" };
        var tr = new Translator(new AiClient(fake.Url, "k"), new Glossaries(TestEnv.NewDir("g")), _out.WriteLine);
        var src = SubtitleDoc.Parse("1\n00:00:01,000 --> 00:00:02,000\n見させておけ。俺は怖くない。\n\n", ".srt");
        var r = await tr.TranslateAsync(src, "jpn", "eng", "X", true, default);
        Assert.Equal("見させておけ。俺は怖くない。", r.Doc.Events[0].Text);
        Assert.True(r.Confidence < Workshop.TrustedConfidence, r.Confidence.ToString());
    }

    [Theory]
    [InlineData("لقد شعرنا刚才 بزلزال بقوة 9.1.", "ara", "لقد شعرنا بزلزال بقوة 9.1.")]
    [InlineData("{\\an8}هذا مشهدひ رائع !", "ara", "{\\an8}هذا مشهد رائع!")]
    [InlineData("هذا 中文的句子 فقط", "ara", null)]  // more than a third of the line
    [InlineData("وصل بالكوakers", "ara", null)]      // a word half in Latin can't lose its half
    [InlineData("وصل بالكوakers刚才 هنا", "ara", null)] // not even with a stray to drop
    [InlineData("Let them watch. 見てろ", "eng", "Let them watch.")]
    [InlineData("شكراً", "ara", null)]               // nothing stray
    public void WithoutStrays_DropsOnlyAFewStrayLetters(string line, string to, string? expected) =>
        Assert.Equal(expected, Translator.WithoutStrays(line, to));

    [Fact]
    public async Task BreakPutLast_LeavesNoEmptyLine()
    {
        // The 27B model put a line's break at its end: an empty line under the Arabic on screen.
        using var fake = new FakeAi { Translate = t => "عربي " + t.Replace("⟦1⟧", " ") + "⟦1⟧" };
        var tr = new Translator(new AiClient(fake.Url, "k"), new Glossaries(TestEnv.NewDir("g")), _out.WriteLine);
        var src = SubtitleDoc.Parse("1\n00:00:01,000 --> 00:00:02,000\nI'll prove it!\nDattebayo!\n\n" +
                                    "2\n00:00:03,000 --> 00:00:04,000\n- Hi.\n- Hello.\n\n", ".srt");
        var r = await tr.TranslateAsync(src, "eng", "ara", "X", false, default);
        Assert.Equal("عربي I'll prove it! Dattebayo!", r.Doc.Events[0].Text);
        // Two speakers on one line lost the first one's dash in the clean-up: the break goes back between them.
        Assert.Equal("عربي - Hi.\n- Hello.", r.Doc.Events[1].Text);
    }

    [Fact]
    public async Task AngleBracketCaption_IsTranslated()
    {
        // "<Busan, 1987>" looked like a <b> tag, so it stayed English in the Arabic.
        using var fake = new FakeAi { Translate = t => "عربي " + t.Replace("<Busan, 1987>", "<بوسان، 1987>") };
        var tr = new Translator(new AiClient(fake.Url, "k"), new Glossaries(TestEnv.NewDir("g")), _out.WriteLine);
        var src = SubtitleDoc.Parse("1\n00:00:01,000 --> 00:00:02,000\n<Busan, 1987> Let's go.\n\n", ".srt");
        var r = await tr.TranslateAsync(src, "eng", "ara", "X", false, default);
        Assert.Equal("عربي <بوسان، 1987> Let's go.", r.Doc.Events[0].Text);
    }

    [Fact]
    public async Task AssLines_AreReadInTimeOrder()
    {
        // An ASS file keeps its own order; the AI still gets the lines as they're spoken, the ones just before as context.
        var seen = new List<string>();
        using var fake = new FakeAi { Translate = t => { lock (seen) seen.Add(t); return "عربي " + t; } };
        var tr = new Translator(new AiClient(fake.Url, "k"), new Glossaries(TestEnv.NewDir("g")), _out.WriteLine) { BatchSize = 2 };
        var src = SubtitleDoc.Parse("[Script Info]\n\n[Events]\nFormat: Layer, Start, End, Style, Name, MarginL, MarginR, MarginV, Effect, Text\n" +
            "Dialogue: 0,0:00:05.00,0:00:06.00,Default,,0,0,0,,Third\n" +
            "Dialogue: 0,0:00:01.00,0:00:02.00,Default,,0,0,0,,First\n" +
            "Dialogue: 0,0:00:03.00,0:00:04.00,Default,,0,0,0,,Second\n", ".ass");
        var r = await tr.TranslateAsync(src, "eng", "ara", "X", false, default);
        Assert.Equal(new[] { "First", "Second", "Third" }, seen);
        Assert.Equal("عربي Third", r.Doc.Events[0].Text); // the file keeps its order
    }

    [Theory]
    // His American Hustle on temperature 0: a whole batch with each line's English after it.
    [InlineData("You mean Sydney?", "أتقصد سيدني؟ - You mean Sydney?", null)]
    [InlineData("- What the...⟦1⟧- Please.", "- ما هذا...⟦1⟧- أرجوك. - What the...⟦1⟧- Please.", null)]
    // Another batch with the model's notes on who says each line.
    [InlineData("Who is it?", "Speaker: Irving to Carmine. من هناك؟", null)]
    // The Boy and the Heron: the line's English in brackets, taken out (also with the line's break inside, and a note).
    [InlineData("Look at that!", "انظروا إلى ذلك! (Look at that!)", "انظروا إلى ذلك!")]
    [InlineData("Your Majesty,⟦1⟧is this paradise?", "جلالتك، ⟦1⟧ هل هذه الجنة؟ (Your Majesty, ⟦1⟧ is this paradise?)", "جلالتك، ⟦1⟧ هل هذه الجنة؟")]
    [InlineData("Who is it?", "من هناك؟ (Carmine?)", "من هناك؟")]
    [InlineData("The Godfather is on.", "(العراب) يُعرض الآن.", "(العراب) يُعرض الآن.")]    // Arabic in brackets stays
    [InlineData("Look at that!", "(Look at that!)", null)]                           // untranslated, nothing Arabic left
    [InlineData("This is not Arabic at all", "This is not Arabic at all", null)]
    [InlineData("Sydney!", "Sydney!", "Sydney!")]                                     // a name alone is the line
    // Names in Latin that the line has, and the line's own words, stay.
    [InlineData("Red Hots and Tic Tacs, please.", "حبات Red Hots و Tic Tacs من فضلك.", "حبات Red Hots و Tic Tacs من فضلك.")]
    [InlineData("Call the FBI, take the iPhone.", "اتصل بالـFBI الآن، وخذ الـiPhone.", "اتصل بالـFBI الآن، وخذ الـiPhone.")]
    [InlineData("- Hi.⟦1⟧- Hello.", "عربي - Hi. - Hello.⟦1⟧", "عربي - Hi. - Hello.⟦1⟧")]
    // The batch written into one line (his Hustle: 2,113 characters for 47).
    [InlineData("Hi.", "مرحبا. أهلاً. مرحبا. أهلاً. مرحبا. أهلاً. مرحبا. أهلاً. مرحبا.", null)]
    // The Old Guard, its batch asked in halves: the model's other wordings after its answer, cut off or closed, taken out;
    // a line's own bracket stays, and so does a word that only starts like "or".
    [InlineData("Shit.", "لعنة. (أو: إيش! / يا إلهي! - لكن ", "لعنة.")]
    [InlineData("Hey.", "مهلاً. (أو: أنت!)", "مهلاً.")]
    [InlineData("Run!", "اركض! (بسرعة، لأن", "اركض!")]
    [InlineData("I said (to him", "قلت (له", "قلت (له")]
    [InlineData("First, go.", "اذهب (أولاً).", "اذهب (أولاً).")]
    public void ABatchLinesAnswer_IsItsTranslation_OrSentBack(string src, string answer, string? expected) =>
        Assert.Equal(expected, Translator.Fit(src, answer, "ara"));

    [Theory]
    [InlineData("見させておけ。俺は怖くない。", "Let them watch. I'm not afraid. (Look!)", "Let them watch. I'm not afraid. (Look!)")]
    [InlineData("くそっ", "Damn it. (Or: Shoot!)", "Damn it.")]
    [InlineData("ラーメン（またはうどん）", "Ramen (or udon)", "Ramen (or udon)")] // the line's own bracket
    public void English_KeepsWhatItsAnswerSays_WithoutItsOtherWordings(string src, string answer, string expected) =>
        Assert.Equal(expected, Translator.Fit(src, answer, "eng"));

    [Fact]
    public async Task OtherWordingsInBrackets_AreTakenOut_OnALineOnItsOwnToo()
    {
        using var fake = new FakeAi { Translate = t => "لعنة. (أو: " + Regex.Replace(t, @"⟦\d+⟧", "") };
        var tr = new Translator(new AiClient(fake.Url, "k"), new Glossaries(TestEnv.NewDir("g")), _out.WriteLine);
        var src = SubtitleDoc.Parse("1\n00:00:01,000 --> 00:00:02,000\nShit.\n\n2\n00:00:03,000 --> 00:00:04,000\n<i>Damn.</i>\n\n", ".srt");
        var r = await tr.TranslateAsync(src, "eng", "ara", "X", false, default);
        Assert.Equal(new[] { "لعنة.", "لعنة." }, r.Doc.Events.Select(e => e.Text));
        Assert.Equal(1, r.Fallbacks); // the second lost its italics in the batch, then went on its own
    }

    [Fact]
    public async Task ABatchCutOffAtTemperature0_IsAskedOnceMoreAt02_BeforeLineByLine()
    {
        // On temperature 0 the 27B now and then ran away in a batch's first line to the length limit ("end of data"), and
        // every line of that batch was then asked on its own. At 0.2, as every question was asked before, it finishes.
        using var fake = new FakeAi { Answer = (kind, temp, a) => kind == "batch" && temp == 0 ? a.ToJsonString()[..40] : null };
        var tr = new Translator(new AiClient(fake.Url, "k"), new Glossaries(TestEnv.NewDir("g")), _out.WriteLine);
        var src = SubtitleDoc.Parse("1\n00:00:01,000 --> 00:00:02,000\nOne\n\n2\n00:00:03,000 --> 00:00:04,000\nTwo\n\n", ".srt");
        var r = await tr.TranslateAsync(src, "eng", "ara", "X", false, default);
        Assert.Equal(0, r.Fallbacks);
        Assert.Equal(new[] { 0, 0, Translator.RetryTemperature }, fake.Temperatures); // the glossary, then the batch twice
        Assert.Equal("[AR] Two", r.Doc.Events[1].Text);
    }

    [Fact]
    public async Task ABatchCutOffTwice_IsAskedInHalves_EachWithTheLinesBefore_BeforeLineByLine()
    {
        // The real 27B ran away at 0 and 0.2 in one batch of 30 short lines (The Old Guard) in every build, and all 30 went
        // on their own, without the scene or who says what to whom.
        using var fake = new FakeAi { Answer = (kind, temp, a) => kind == "batch" && a.ToJsonString().Contains("Six") ? a.ToJsonString()[..40] : null };
        var tr = new Translator(new AiClient(fake.Url, "k"), new Glossaries(TestEnv.NewDir("g")), _out.WriteLine) { BatchSize = 8 };
        var words = new[] { "One", "Two", "Three", "Four", "Five", "Six", "Seven", "Eight" };
        var src = SubtitleDoc.Parse(string.Concat(words.Select((w, i) => $"{i + 1}\n00:00:{i * 2 + 1:00},000 --> 00:00:{i * 2 + 2:00},000\n{w}\n\n")), ".srt");
        var r = await tr.TranslateAsync(src, "eng", "ara", "X", false, default);
        Assert.Equal(1, r.Fallbacks); // only Six, on its own
        Assert.Equal(words.Select(w => "[AR] " + w), r.Doc.Events.Select(e => e.Text));
        var batches = fake.Users.Where(u => u.Contains("Translate:")).Select(u => u[(u.IndexOf("Translate:") + 11)..]).ToList();
        // 1-8 twice, 1-4, 5-8 twice, 5-6 twice, 5, 6 twice, 7-8: Seven and Eight with Five and Six just before them.
        Assert.Equal(new[] { 8, 8, 4, 4, 4, 2, 2, 1, 1, 1, 2 }, batches.Select(b => b.Split('\n').Length));
        Assert.Contains("Six => [AR] Six\n\nTranslate:\n1. Seven\n2. Eight", fake.Users[^1]);
    }

    [Fact]
    public async Task ALineThatRunsAway_IsAskedAgainWithItsBatch_ThenOnItsOwn()
    {
        using var fake = new FakeAi
        {
            Answer = (kind, temp, a) =>
            {
                if (kind == "batch") a["lines"]![0]!["text"] = string.Concat(Enumerable.Repeat("ما هذا؟ ", 30));
                return null;
            },
        };
        var tr = new Translator(new AiClient(fake.Url, "k"), new Glossaries(TestEnv.NewDir("g")), _out.WriteLine);
        var src = SubtitleDoc.Parse("1\n00:00:01,000 --> 00:00:02,000\nOne\n\n2\n00:00:03,000 --> 00:00:04,000\nTwo\n\n", ".srt");
        var r = await tr.TranslateAsync(src, "eng", "ara", "X", false, default);
        Assert.Equal(1, r.Fallbacks);
        Assert.Equal(new[] { 0, 0, Translator.RetryTemperature, 0 }, fake.Temperatures);
        Assert.Equal(new[] { "[AR] One", "[AR] Two" }, r.Doc.Events.Select(e => e.Text));
    }

    [Fact]
    public async Task ABatchWithItsEnglishAfterEachLine_IsAskedAgain()
    {
        using var fake = new FakeAi
        {
            Translate = _ => "أتقصد سيدني؟",
            Answer = (kind, temp, a) =>
            {
                if (kind == "batch" && temp == 0) foreach (var l in a["lines"]!.AsArray()) l!["text"] = "أتقصد سيدني؟ - You mean Sydney?";
                return null;
            },
        };
        var tr = new Translator(new AiClient(fake.Url, "k"), new Glossaries(TestEnv.NewDir("g")), _out.WriteLine);
        var src = SubtitleDoc.Parse("1\n00:00:01,000 --> 00:00:02,000\nYou mean Sydney?\n\n", ".srt");
        var r = await tr.TranslateAsync(src, "eng", "ara", "X", false, default);
        Assert.Equal("أتقصد سيدني؟", r.Doc.Events[0].Text);
        Assert.Equal(0, r.Fallbacks);
        Assert.Equal(new[] { 0, 0, Translator.RetryTemperature }, fake.Temperatures);
    }

    [Fact]
    public async Task EnglishInBrackets_IsTakenOut_InABatchAndOnALineOnItsOwn()
    {
        using var fake = new FakeAi { Translate = t => "انظروا! (" + Regex.Replace(t, @"⟦\d+⟧", "") + ")" };
        var tr = new Translator(new AiClient(fake.Url, "k"), new Glossaries(TestEnv.NewDir("g")), _out.WriteLine);
        var src = SubtitleDoc.Parse("1\n00:00:01,000 --> 00:00:02,000\nLook at that!\n\n2\n00:00:03,000 --> 00:00:04,000\n<i>Carmine?</i>\n\n", ".srt");
        var r = await tr.TranslateAsync(src, "eng", "ara", "X", false, default);
        Assert.Equal("انظروا!", r.Doc.Events[0].Text);
        Assert.Equal("انظروا!", r.Doc.Events[1].Text); // lost its italics in the batch, then asked on its own
        Assert.Equal(1, r.Fallbacks);
    }

    [Fact]
    public async Task ABatchWithALineMissing_IsAskedAgain()
    {
        using var fake = new FakeAi { Answer = (kind, temp, a) => { if (kind == "batch" && temp == 0) a["lines"]!.AsArray().RemoveAt(1); return null; } };
        var tr = new Translator(new AiClient(fake.Url, "k"), new Glossaries(TestEnv.NewDir("g")), _out.WriteLine);
        var src = SubtitleDoc.Parse("1\n00:00:01,000 --> 00:00:02,000\nOne\n\n2\n00:00:03,000 --> 00:00:04,000\nTwo\n\n", ".srt");
        var r = await tr.TranslateAsync(src, "eng", "ara", "X", false, default);
        Assert.Equal(0, r.Fallbacks);
        Assert.Equal(new[] { 0, 0, Translator.RetryTemperature }, fake.Temperatures);
    }

    [Fact]
    public async Task ABatchTheAiGaveNoAnswerTo_IsNotAskedAgain_ItsLinesGoOnTheirOwn_UnansweredCounted()
    {
        // No answer at all (its time limit while twelve files queued for it, 2026-11-23): asked again, the batch would only
        // wait as long again.
        using var fake = new FakeAi { Answer = (kind, temp, a) => kind is "batch" or "line" ? "[1]" : null };
        var tr = new Translator(new AiClient(fake.Url, "k"), new Glossaries(TestEnv.NewDir("g")), _out.WriteLine);
        var src = SubtitleDoc.Parse("1\n00:00:01,000 --> 00:00:02,000\nOne\n\n2\n00:00:03,000 --> 00:00:04,000\nTwo\n\n", ".srt");
        var r = await tr.TranslateAsync(src, "eng", "ara", "X", false, default);
        Assert.Equal(new double[] { 0, 0, 0, 0 }, fake.Temperatures); // the glossary, the batch, each line once
        Assert.Equal(2, r.Unanswered);
        Assert.Equal(new[] { "One", "Two" }, r.Doc.Events.Select(e => e.Text));
    }

    [Fact]
    public async Task ALineOnItsOwnCutOffAtTemperature0_IsAskedOnceMoreAt02()
    {
        using var fake = new FakeAi { Answer = (kind, temp, a) => kind == "batch" ? "[1]" : kind == "line" && temp == 0 ? a.ToJsonString()[..5] : null };
        var tr = new Translator(new AiClient(fake.Url, "k"), new Glossaries(TestEnv.NewDir("g")), _out.WriteLine);
        var src = SubtitleDoc.Parse("1\n00:00:01,000 --> 00:00:02,000\nOne\n\n", ".srt");
        var r = await tr.TranslateAsync(src, "eng", "ara", "X", false, default);
        Assert.Equal(new[] { 0, 0, 0, Translator.RetryTemperature }, fake.Temperatures);
        Assert.Equal(0, r.Unanswered);
        Assert.Equal("[AR] One", r.Doc.Events[0].Text);
    }

    [Fact]
    public async Task AGlossaryCutOffAtTemperature0_IsAskedOnceMoreAt02()
    {
        using var fake = new FakeAi { Answer = (kind, temp, a) => kind == "glossary" && temp == 0 ? a.ToJsonString()[..20] : null };
        var g = new Glossaries(TestEnv.NewDir("g"));
        var tr = new Translator(new AiClient(fake.Url, "k"), g, _out.WriteLine);
        var src = SubtitleDoc.Parse("1\n00:00:01,000 --> 00:00:02,000\nNaruto runs fast.\n\n", ".srt");
        await tr.TranslateAsync(src, "eng", "ara", "Naruto", true, default);
        Assert.Equal("ناروتو", Assert.Single(g.Load("Naruto", "ara")).Target);
        Assert.Equal(new[] { 0, Translator.RetryTemperature }, fake.Temperatures.Take(2));
    }

    [Fact]
    public async Task UntranslatedOutput_LowersConfidence()
    {
        using var fake = new FakeAi { Translate = t => t };
        var tr = new Translator(new AiClient(fake.Url, "k"), new Glossaries(TestEnv.NewDir("g")), _out.WriteLine);
        var src = SubtitleDoc.Parse("1\n00:00:01,000 --> 00:00:02,000\nThis is not Arabic at all\n\n", ".srt");
        var r = await tr.TranslateAsync(src, "eng", "ara", "X", false, default);
        Assert.True(r.Confidence < Workshop.TrustedConfidence);
    }
}

[Collection("ffmpeg")]
public class SubtitlePipelineTests
{
    readonly ITestOutputHelper _out;
    public SubtitlePipelineTests(ITestOutputHelper o) { _out = o; TestEnv.Init(); }

    async Task<Job> Run(string path, AppSettings s, SubtitleTools tools, string? original = "eng")
    {
        var job = new Job { Path = path, Root = s.Folders[0], Media = await MediaInfo.ProbeAsync(path, default), OriginalLanguage = original };
        await new Transcoder(s, EncoderKind.X265, _out.WriteLine, (_, _) => { }) { SubTools = tools }.ProcessAsync(job, default);
        return job;
    }

    static async Task<string> TrackText(string file, int subIndex)
    {
        var dir = TestEnv.NewDir("x");
        var o = Path.Combine(dir, "s.srt");
        MediaBuilder.Run(new[] { "-y", "-i", file, "-map", $"0:s:{subIndex}", "-c:s", "srt", o });
        return await File.ReadAllTextAsync(o);
    }

    [Fact]
    public async Task WithoutAi_EnglishIsCleaned_ArabicRecordedMissing()
    {
        var dir = TestEnv.NewDir("subs-noai");
        var srt = Path.Combine(dir, "en.srt");
        File.WriteAllText(srt, "1\n00:00:00,500 --> 00:00:01,500\nSubtitles by Some Group www.example.com\n\n2\n00:00:02,000 --> 00:00:03,000\n[THUNDER] Run!\n\n" +
                              "3\n00:00:03,500 --> 00:00:04,500\nKeep going\n\n");
        var src = new MediaBuilder(dir).Seconds(6).Audio("aac", 2, "eng").Build("lib/Film.mkv");
        var withSubs = Path.Combine(dir, "lib", "Film2.mkv");
        MediaBuilder.Run(new[] { "-y", "-i", src, "-i", srt, "-i", srt, "-map", "0", "-map", "1", "-map", "2", "-c", "copy",
            "-metadata:s:s:0", "language=eng", "-metadata:s:s:1", "language=fre", withSubs });
        File.Delete(src);
        var job = await Run(withSubs, TestEnv.FastSettings(Path.Combine(dir, "lib")), new SubtitleTools());
        Assert.Equal(JobState.Done, job.State);
        Assert.Contains("ara", job.Plan!.MissingSubtitles);
        var o = await MediaInfo.ProbeAsync(withSubs, default);
        Assert.Equal(new[] { "eng", "fre" }, o.Subtitles.Select(s => s.Language)); // French kept as a source while Arabic is missing
        var en = await TrackText(withSubs, 0);
        Assert.DoesNotContain("example.com", en);
        Assert.DoesNotContain("THUNDER", en);
        Assert.Contains("Run!", en);
    }

    [Fact]
    public async Task WithAi_ArabicIsTranslated_SourcesDropped()
    {
        // A title in ( ) at the start of the AI's Arabic line went as a sound: the source had its sounds taken out already.
        using var fake = new FakeAi { Translate = t => "(العراب) عربي " + t };
        var dir = TestEnv.NewDir("subs-ai");
        var src = new MediaBuilder(dir).Seconds(6).Audio("aac", 2, "eng").Srt("eng", "English", events: 5).Srt("fre", "French").Build("lib/Film.mkv");
        var tools = new SubtitleTools { Ai = new AiClient(fake.Url, "k"), Glossaries = new Glossaries(Path.Combine(dir, "g")) };
        var job = await Run(src, TestEnv.FastSettings(Path.Combine(dir, "lib")), tools);
        Assert.Equal(JobState.Done, job.State);
        Assert.Empty(job.Plan!.MissingSubtitles);
        var o = await MediaInfo.ProbeAsync(src, default);
        Assert.Equal(new[] { "eng", "ara" }, o.Subtitles.Select(s => s.Language)); // French gone once Arabic is trusted
        Assert.True(o.Subtitles[0].Default);
        Assert.False(o.Subtitles[1].Default);
        var ar = await TrackText(src, 1);
        Assert.Contains("‏", ar); // right-to-left marks
        Assert.Contains("Line 1 in eng", ar);
        Assert.Contains("(العراب)", ar);
        Assert.Equal(5, Regex.Matches(ar, "-->").Count);
    }

    [Fact]
    public async Task ATranslationWithLinesTheAiNeverAnswered_IsNotTrusted()
    {
        // His Kinds of Kindness: the AI timed out on one batch and on each of its lines, and the Arabic went in with a
        // 30-line scene in English (93% sure). A line the AI never answered keeps the source until a later try.
        using var fake = new FakeAi
        {
            Translate = t => "عربي " + t,
            Answer = (kind, temp, a) =>
            {
                if (kind == "line") return "[1]"; // no answer
                if (kind == "batch") a["lines"]![0]!["text"] = string.Concat(Enumerable.Repeat("عربي ", 40)); // runs away
                return null;
            },
        };
        var dir = TestEnv.NewDir("subs-unanswered");
        var src = new MediaBuilder(dir).Seconds(30).Audio("aac", 2, "eng").Srt("eng", "English", events: 30).Srt("fre", "French").Build("lib/Film.mkv");
        var tools = new SubtitleTools { Ai = new AiClient(fake.Url, "k"), Glossaries = new Glossaries(Path.Combine(dir, "g")) };
        var job = await Run(src, TestEnv.FastSettings(Path.Combine(dir, "lib")), tools);
        Assert.Contains("ara", job.Plan!.MissingSubtitles);
        Assert.Equal(new[] { "eng", "fre" }, (await MediaInfo.ProbeAsync(src, default)).Subtitles.Select(s => s.Language));
    }

    [Fact]
    public async Task UntrustedTranslation_KeepsTheSource()
    {
        using var fake = new FakeAi { Confidence = 0.3 };
        var dir = TestEnv.NewDir("subs-untrusted");
        var src = new MediaBuilder(dir).Seconds(6).Audio("aac", 2, "eng").Srt("eng").Srt("jpn").Build("lib/Show.mkv");
        var tools = new SubtitleTools { Ai = new AiClient(fake.Url, "k"), Glossaries = new Glossaries(Path.Combine(dir, "g")) };
        var job = await Run(src, TestEnv.FastSettings(Path.Combine(dir, "lib")), tools);
        Assert.Contains("ara", job.Plan!.MissingSubtitles);
        Assert.Equal(new[] { "eng", "jpn" }, (await MediaInfo.ProbeAsync(src, default)).Subtitles.Select(s => s.Language));
    }

    [Fact]
    public async Task PictureSubtitles_AreReadIntoText()
    {
        using var fake = new FakeAi();
        var dir = TestEnv.NewDir("subs-ocr");
        var sup = Path.Combine(dir, "en.sup");
        await File.WriteAllBytesAsync(sup, PgsWriter.Write(320, 240, (1.0, 2.0, 40, 180, 200, 30), (3.0, 4.0, 40, 20, 200, 30)));
        var src = new MediaBuilder(dir).Seconds(6).Audio("aac", 2, "eng").Build("lib/a.mkv");
        var film = Path.Combine(dir, "lib", "Bluray.mkv");
        MediaBuilder.Run(new[] { "-y", "-i", src, "-i", sup, "-map", "0", "-map", "1", "-c", "copy", "-metadata:s:s:0", "language=eng", film });
        File.Delete(src);
        var s = TestEnv.FastSettings(Path.Combine(dir, "lib"));
        s.SubtitleLanguages = new() { "eng" };
        var job = await Run(film, s, new SubtitleTools { Ai = new AiClient(fake.Url, "k"), Glossaries = new Glossaries(Path.Combine(dir, "g")) });
        Assert.Equal(JobState.Done, job.State);
        var o = await MediaInfo.ProbeAsync(film, default);
        Assert.Equal("subrip", Assert.Single(o.Subtitles).Codec); // pictures became text
        var text = await TrackText(film, 0);
        Assert.Contains("Read line 1", text);
        Assert.Contains("{\\an8}Read line 2", text); // the top one stays on top
        // One line per image is required: a real model allowed fewer once answered with none, and every picture was thrown away.
        Assert.NotEmpty(fake.LineCounts);
        Assert.All(fake.LineCounts, c => Assert.Equal(c.Max, c.Min));
    }

    [Fact]
    public async Task ArabicPictureSubtitles_StayPictures_EnglishOnesAreRead()
    {
        // On a real Blu-ray the AI misread Arabic letters' dots in a third of the lines; that text would have replaced the
        // official Arabic pictures for good.
        using var fake = new FakeAi();
        var dir = TestEnv.NewDir("subs-ocr-arabic");
        var en = Path.Combine(dir, "en.sup");
        var ar = Path.Combine(dir, "ar.sup");
        await File.WriteAllBytesAsync(en, PgsWriter.Write(320, 240, (1.0, 2.0, 40, 180, 200, 30), (3.0, 4.0, 40, 180, 200, 30)));
        await File.WriteAllBytesAsync(ar, PgsWriter.Write(320, 240, (1.0, 2.0, 40, 180, 200, 30), (3.0, 4.0, 40, 180, 200, 30)));
        var src = new MediaBuilder(dir).Seconds(6).Audio("aac", 2, "eng").Build("lib/a.mkv");
        var film = Path.Combine(dir, "lib", "Bluray.mkv");
        MediaBuilder.Run(new[] { "-y", "-i", src, "-i", en, "-i", ar, "-map", "0", "-map", "1", "-map", "2", "-c", "copy",
            "-metadata:s:s:0", "language=eng", "-metadata:s:s:1", "language=ara", film });
        File.Delete(src);
        var job = await Run(film, TestEnv.FastSettings(Path.Combine(dir, "lib")),
            new SubtitleTools { Ai = new AiClient(fake.Url, "k"), Glossaries = new Glossaries(Path.Combine(dir, "g")) });
        Assert.Equal(JobState.Done, job.State);
        Assert.Empty(job.Plan!.MissingSubtitles);
        var o = await MediaInfo.ProbeAsync(film, default);
        Assert.Equal(new[] { ("eng", "subrip"), ("ara", "hdmv_pgs_subtitle") }, o.Subtitles.Select(x => (x.Language, x.Codec)));
        Assert.Single(fake.LineCounts); // only the English pictures were read
    }

    [Fact]
    public async Task DvdPictureSubtitles_AreReadIntoText_ArabicOnesStayPictures()
    {
        // 64 files of his (Hajime no Ippo, Samurai Champloo, 12 films) had only DVD pictures: never read, they got no
        // English text and no Arabic.
        using var fake = new FakeAi();
        var dir = TestEnv.NewDir("subs-ocr-dvd");
        var src = new MediaBuilder(dir).Seconds(6).Audio("aac", 2, "eng").Build("lib/a.mkv");
        var film = Path.Combine(dir, "lib", "Dvd.mkv");
        var pictures = PgsWriter.Write(720, 480, (1.0, 2.0, 40, 400, 200, 30), (3.0, 4.0, 40, 20, 200, 30));
        VobSubTests.Write(film, src, ("eng", pictures), ("ara", pictures));
        File.Delete(src);
        var job = await Run(film, TestEnv.FastSettings(Path.Combine(dir, "lib")),
            new SubtitleTools { Ai = new AiClient(fake.Url, "k"), Glossaries = new Glossaries(Path.Combine(dir, "g")) });
        Assert.Equal(JobState.Done, job.State);
        Assert.Empty(job.Plan!.MissingSubtitles);
        var o = await MediaInfo.ProbeAsync(film, default);
        Assert.Equal(new[] { ("eng", "subrip"), ("ara", "dvd_subtitle") }, o.Subtitles.Select(x => (x.Language, x.Codec)));
        var text = await TrackText(film, 0);
        Assert.Contains("Read line 1", text);
        Assert.Contains("{\\an8}Read line 2", text); // the top one stays on top
        Assert.Single(fake.LineCounts); // only the English pictures were read
    }

    [Fact]
    public async Task PictureSubtitlesReadLater_AreCleaned()
    {
        // A Blu-ray converted while the AI was off kept its pictures. Read on a later run, the text skipped the clean as if
        // it had been cleaned with the file: "[DOOR OPENS]" and "JOHN:" stayed.
        var dir = TestEnv.NewDir("subs-ocr-later");
        var sup = Path.Combine(dir, "en.sup");
        await File.WriteAllBytesAsync(sup, PgsWriter.Write(320, 240, (1.0, 2.0, 40, 180, 200, 30), (3.0, 4.0, 40, 180, 200, 30)));
        var src = new MediaBuilder(dir).Seconds(6).Audio("aac", 2, "eng").Build("lib/a.mkv");
        var film = Path.Combine(dir, "lib", "Bluray.mkv");
        MediaBuilder.Run(new[] { "-y", "-i", src, "-i", sup, "-map", "0", "-map", "1", "-c", "copy", "-metadata:s:s:0", "language=eng", film });
        File.Delete(src);
        var s = TestEnv.FastSettings(Path.Combine(dir, "lib"));
        s.SubtitleLanguages = new() { "eng" };
        Assert.Equal(JobState.Done, (await Run(film, s, new SubtitleTools())).State);
        Assert.Equal("hdmv_pgs_subtitle", Assert.Single((await MediaInfo.ProbeAsync(film, default)).Subtitles).Codec);

        using var fake = new FakeAi { Read = i => i == 1 ? "[DOOR OPENS]" : "JOHN: Who's there?" };
        var again = new Job { Path = film, Root = s.Folders[0], Media = await MediaInfo.ProbeAsync(film, default), OriginalLanguage = "eng", SubtitlesOnly = true };
        Assert.True(again.Media.EncodedByUs);
        var tools = new SubtitleTools { Ai = new AiClient(fake.Url, "k"), Glossaries = new Glossaries(Path.Combine(dir, "g")) };
        await new Transcoder(s, EncoderKind.X265, _out.WriteLine, (_, _) => { }) { SubTools = tools }.ProcessAsync(again, default);
        Assert.Equal(JobState.Done, again.State);
        var text = await TrackText(film, 0);
        Assert.Contains("Who's there?", text);
        Assert.DoesNotContain("JOHN", text);
        Assert.DoesNotContain("DOOR", text);
    }

    [Fact]
    public async Task StyledAnimeSubs_StayStyled_ArabicAsSrt()
    {
        // A sign's words in brackets, kept in the English ASS, went from the Arabic SRT as if they were sounds. At the start
        // of the line: a "( )" after Arabic words is kept anyway, as a name.
        using var fake = new FakeAi { Translate = t => "(مطعم) عربي " + t };
        var dir = TestEnv.NewDir("subs-anime");
        var src = new MediaBuilder(dir).Seconds(6).Audio("aac", 2, "jpn").Ass("eng", "Full", events: 4).Font().Build("lib/Anime/Show - S01E01.mkv");
        var tools = new SubtitleTools { Ai = new AiClient(fake.Url, "k"), Glossaries = new Glossaries(Path.Combine(dir, "g")) };
        var job = await Run(src, TestEnv.FastSettings(Path.Combine(dir, "lib")), tools, "jpn");
        Assert.Equal(JobState.Done, job.State);
        var o = await MediaInfo.ProbeAsync(src, default);
        Assert.Equal(new[] { "ass", "subrip" }, o.Subtitles.Select(x => x.Codec));
        Assert.Single(o.Attachments); // the font stays for the styled English track
        var ar = await TrackText(src, 1);
        Assert.Contains("{\\an8}", ar); // signs at the top, not on the dialogue
        Assert.Contains("(مطعم)", ar);

        // A later subtitle update (an undecided audio language, say) cleaned that SRT again with sounds removed: the words went then.
        var again = new Job { Path = src, Root = TestEnv.FastSettings(Path.Combine(dir, "lib")).Folders[0], Media = await MediaInfo.ProbeAsync(src, default),
            OriginalLanguage = "jpn", SubtitlesOnly = true };
        Assert.True(again.Media.EncodedByUs);
        await new Transcoder(TestEnv.FastSettings(Path.Combine(dir, "lib")), EncoderKind.X265, _out.WriteLine, (_, _) => { }) { SubTools = tools }.ProcessAsync(again, default);
        Assert.Equal(JobState.Done, again.State);
        Assert.Contains("(مطعم)", await TrackText(src, 1));
    }

    [Fact]
    public async Task JapaneseShow_KeepsFanTerms_WithoutAnimeInItsPath()
    {
        // The 27B model turned "だってばよ" into "I swear" and "ハル君" into "Haru": the anime rules never reached it.
        // English answers for the Japanese lines: the Arabic is made only from a trusted English (to English first, then Arabic).
        using var fake = new FakeAi { Translate = t => t.EndsWith(" in jpn") ? t.Replace(" in jpn", " in English") : "عربي " + t };
        var dir = TestEnv.NewDir("subs-jpn");
        var src = new MediaBuilder(dir).Seconds(6).Audio("aac", 2, "jpn").Srt("jpn", "Japanese").Build("lib/Sky Academy/Season 01/Sky Academy - S01E02.mkv");
        var tools = new SubtitleTools { Ai = new AiClient(fake.Url, "k"), Glossaries = new Glossaries(Path.Combine(dir, "g")) };
        var job = await Run(src, TestEnv.FastSettings(Path.Combine(dir, "lib")), tools, "jpn");
        Assert.Equal(JobState.Done, job.State);
        Assert.Contains(fake.Systems, s => s.Contains("Japanese into English") && s.Contains("dattebayo"));
        Assert.Contains(fake.Systems, s => s.Contains("into Arabic") && s.Contains("fan terms") && s.Contains("Sensei = سينسي")); // not سان
        // The 27B model wrote a boy's "I'm not afraid" as أنا لست خائفة (a girl speaking): masculine unless something shows otherwise.
        Assert.Contains(fake.Systems, s => s.Contains("into Arabic") && s.Contains("use the masculine forms"));
    }

    /// <summary>whisper as large-v3-turbo really is: it writes down what was said, in the language it was said in.</summary>
    sealed class HeardJapanese : Speech
    {
        public HeardJapanese(string dir) : base(dir, new AiHost(dir, _ => { }), _ => { }) { }
        // Its voice detection (the real one would download its tool).
        public override Task<SpeechMap?> DetectAsync(string video, int audioIndex, string work, CancellationToken ct) =>
            Task.FromResult<SpeechMap?>(new(new[] { new Span(1, 3), new Span(4, 5) }, 6));
        public override Task<(SubtitleDoc Doc, string Language)?> TranscribeAsync(string video, int audioIndex, string sourceLang, string work, bool nvidia, CancellationToken ct) =>
            Task.FromResult<(SubtitleDoc, string)?>((SubtitleDoc.Parse("1\n00:00:01,000 --> 00:00:03,000\n夜行列車は真夜中に出る\n\n2\n00:00:04,000 --> 00:00:05,000\n（拍手）\n\n", ".srt"), sourceLang));
    }

    [Fact]
    public async Task SpeechInAnotherLanguage_IsTranslatedByTheAi()
    {
        // Asked to translate, turbo wrote Japanese, and that became the default "English" track.
        using var fake = new FakeAi { Translate = t => t.Contains("列車") ? "The night train leaves at midnight" : "عربي " + t };
        var dir = TestEnv.NewDir("subs-speech");
        var src = new MediaBuilder(dir).Seconds(6).Audio("aac", 2, "jpn").Build("lib/Show/Show - S01E01.mkv");
        var tools = new SubtitleTools { Ai = new AiClient(fake.Url, "k"), Glossaries = new Glossaries(Path.Combine(dir, "g")), Speech = new HeardJapanese(dir) };
        var job = await Run(src, TestEnv.FastSettings(Path.Combine(dir, "lib")), tools, "jpn");
        Assert.Equal(JobState.Done, job.State);
        Assert.Empty(job.Plan!.MissingSubtitles);
        Assert.Contains(fake.Systems, s => s.Contains("Japanese into English"));
        var o = await MediaInfo.ProbeAsync(src, default);
        Assert.Equal(new[] { "eng", "ara" }, o.Subtitles.Select(x => x.Language));
        Assert.Equal("English (from speech)", o.Subtitles[0].Title);
        Assert.Equal("Arabic (AI)", o.Subtitles[1].Title);
        var en = await TrackText(src, 0);
        Assert.Contains("The night train leaves at midnight", en);
        Assert.DoesNotContain("列車", en);
        Assert.DoesNotContain("拍手", en); // a sound it wrote down (applause) is cleaned out before translating, as from any source
    }

    /// <summary>whisper on an untagged track where nothing is said: no lines, and no language named.</summary>
    sealed class HeardNothing : Speech
    {
        public HeardNothing(string dir) : base(dir, new AiHost(dir, _ => { }), _ => { }) { }
        public override Task<SpeechMap?> DetectAsync(string video, int audioIndex, string work, CancellationToken ct) =>
            Task.FromResult<SpeechMap?>(new(Array.Empty<Span>(), 6));
        public override Task<(SubtitleDoc Doc, string Language)?> TranscribeAsync(string video, int audioIndex, string sourceLang, string work, bool nvidia, CancellationToken ct) =>
            Task.FromResult<(SubtitleDoc, string)?>((SubtitleDoc.Parse("", ".srt"), Languages.Undetermined));
    }

    [Fact]
    public async Task NothingSaid_OnAnUntaggedTrack_IsNotTranslated()
    {
        // The SD AVI's untagged tone logged "translated 0 lines Unknown -> English, confidence 100%".
        using var fake = new FakeAi();
        var dir = TestEnv.NewDir("subs-silence");
        var src = new MediaBuilder(dir).Seconds(6).Audio("aac", 2, "und").Build("lib/Show/Show - S01E02.mkv");
        var tools = new SubtitleTools { Ai = new AiClient(fake.Url, "k"), Glossaries = new Glossaries(Path.Combine(dir, "g")), Speech = new HeardNothing(dir) };
        var s = TestEnv.FastSettings(Path.Combine(dir, "lib"));
        var log = new List<string>();
        var job = new Job { Path = src, Root = s.Folders[0], Media = await MediaInfo.ProbeAsync(src, default) };
        await new Transcoder(s, EncoderKind.X265, l => { lock (log) log.Add(l); }, (_, _) => { }) { SubTools = tools }.ProcessAsync(job, default);
        Assert.Equal(JobState.Done, job.State);
        Assert.Equal(new[] { "eng", "ara" }, job.Plan!.MissingSubtitles);
        Assert.DoesNotContain(log, l => l.Contains("translated"));
        Assert.Empty(fake.Systems); // the AI was never asked
    }

    [Fact]
    public async Task SubtitlesOnly_CompletesAnEarlierConversion()
    {
        var dir = TestEnv.NewDir("subs-later");
        var lib = Path.Combine(dir, "lib");
        new MediaBuilder(dir).Seconds(61).SmallVideo().Audio("aac", 2, "eng").Srt("eng", events: 6).Build("lib/Movie/Movie.mkv");
        var s = TestEnv.FastSettings(lib);
        var history = History.Load(Path.Combine(dir, "h.json"));
        using var engine = new Engine(s, history) { LogPath = Path.Combine(dir, "log.txt"), SubtitleTools = () => new SubtitleTools(), SweepRoom = () => true };
        await engine.ScanAsync();
        await engine.RunAsync();
        var file = Path.Combine(lib, "Movie", "Movie.mkv");
        Assert.Equal(new[] { "ara" }, history.Peek(file)!.MissingSubs);

        // Queued by the sweep, but the AI can't answer by its turn: it waits for it, with no copy made and no try used.
        Assert.Equal(1, engine.QueueSweep());
        await engine.RunAsync();
        Assert.Equal("Its subtitles wait for the AI", engine.Jobs.Single().Status);
        Assert.Equal(0, history.Peek(file)!.SubtitleAttempts);

        // The AI is ready now.
        using var fake = new FakeAi { Translate = t => "عربي " + t };
        engine.SubtitleTools = () => new SubtitleTools { Ai = new AiClient(fake.Url, "k"), Glossaries = new Glossaries(Path.Combine(dir, "g")) };
        Assert.Equal(1, engine.QueueSweep());
        long original = history.Peek(file)!.OriginalSize!.Value;
        Assert.Equal(original, engine.Jobs.Single().OriginalSize); // the row shows the size before conversion, not 0% saved
        s.SafetyNetFiles = 5;
        await engine.RunAsync();
        Assert.Equal(0, s.SafetyNetUsed); // a subtitle update keeps no copy, so it takes none of the safety net's places
        var o = await MediaInfo.ProbeAsync(file, default);
        Assert.Equal(new[] { "eng", "ara" }, o.Subtitles.Select(x => x.Language));
        Assert.Null(history.Peek(file)!.MissingSubs);
        Assert.Equal(original, history.Peek(file)!.OriginalSize); // the first conversion's record is kept
        Assert.Equal(0, engine.QueueSweep()); // done in this sweep
        await engine.ScanAsync();
        Assert.Equal(original, engine.Jobs.Single().OriginalSize); // and after a restart
    }

    [Fact]
    public async Task MissingSubtitles_AreQueuedByTheScan_OnlyForTheSweep()
    {
        // His app's AI can wake two seconds after the start, before the scan has found anything: the app's own call found
        // no file, and nothing queued them again that run. The scan itself queues them, but only for the Subtitles button's
        // sweep: an AI that can answer no longer takes the backlog's subtitles by itself.
        var dir = TestEnv.NewDir("subs-scan-queue");
        var lib = Path.Combine(dir, "lib");
        new MediaBuilder(dir).Seconds(61).SmallVideo().Audio("aac", 2, "eng").Srt("eng", events: 6).Build("lib/Movie/Movie.mkv");
        var s = TestEnv.FastSettings(lib);
        var history = History.Load(Path.Combine(dir, "h.json"));
        using var engine = new Engine(s, history) { LogPath = Path.Combine(dir, "log.txt"), SubtitleTools = () => new SubtitleTools() };
        engine.Logged += _out.WriteLine;
        await engine.ScanAsync();
        await engine.RunAsync();
        Assert.Equal(new[] { "ara" }, history.Peek(Path.Combine(lib, "Movie", "Movie.mkv"))!.MissingSubs);
        await engine.ScanAsync(); // no AI: nothing to queue
        Assert.Equal(JobState.Done, engine.Jobs.Single().State);

        engine.Advisor = new LateAdvisor { Ready = true };
        await engine.ScanAsync();
        Assert.Equal(JobState.Done, engine.Jobs.Single().State); // the backlog's: left for the sweep

        s.SubtitleSweep = true; // pressed, and still on at this start
        await engine.ScanAsync();
        var job = engine.Jobs.Single();
        Assert.Equal(JobState.Pending, job.State);
        Assert.True(job is { SubtitlesOnly: true, Sweep: true });
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ConvertedFile_WithSubtitlesWrittenLate_IsPutBackInPlace_Once(bool fonts)
    {
        // Four of his films were converted with their subtitle blocks written up to 6,260 s after their time (ffmpeg held
        // their readers back): players that read in order miss them. Found at the next start, rewritten with them in place.
        var dir = TestEnv.NewDir("subs-replace-" + fonts);
        var lib = Path.Combine(dir, "lib");
        var file = new MediaBuilder(dir).Seconds(61).SmallVideo().Audio("aac", 2, "eng").Ass("eng", events: 6).Font()
            .Build("lib/Show/Show - S01E01.mkv");
        var history = History.Load(Path.Combine(dir, "h.json"));
        using var engine = new Engine(TestEnv.FastSettings(lib), history) { LogPath = Path.Combine(dir, "log.txt"), SubtitleTools = () => new SubtitleTools() };
        var log = new List<string>();
        engine.Logged += l => { lock (log) log.Add(l); _out.WriteLine(l); };
        await engine.ScanAsync();
        await engine.RunAsync();
        Assert.True(history.Peek(file)!.SubtitlesInPlace); // checked when it was converted
        long original = history.Peek(file)!.OriginalSize!.Value;

        // A record from before the check: looked at once, found in place.
        history.Peek(file)!.SubtitlesInPlace = false;
        await engine.ScanAsync();
        Assert.Equal(JobState.Done, engine.Jobs.Single().State);
        Assert.True(history.Peek(file)!.SubtitlesInPlace);

        // Converted the old way: the fonts held the subtitles back to the end of the file.
        var bad = Path.Combine(dir, "bad.mkv");
        MediaBuilder.Run(new[] { "-y", "-i", file, "-i", file, "-map", "0:v", "-map", "0:a", "-map", "1:s", "-map", "0:t", "-map_metadata", "0", "-c", "copy", bad });
        if (!fonts) // his films: no fonts; one reader copies the blocks as they lie
        {
            MediaBuilder.Run(new[] { "-y", "-i", bad, "-map", "0", "-map", "-0:t", "-map_metadata", "0", "-c", "copy", bad + ".mkv" });
            File.Move(bad + ".mkv", bad, overwrite: true);
        }
        File.Move(bad, file, overwrite: true);
        Assert.True(MkvLayout.SubtitlesBehind(file) > 10);
        var rec = history.Peek(file)!;
        rec.Media = await MediaInfo.ProbeAsync(file, default);
        rec.SubtitlesInPlace = false;
        rec.SubtitleAttempts = 3; // its subtitle tries used up (an older build counted every stop): its place is checked anyway
        history.Put(file, rec);

        await engine.ScanAsync();
        var job = engine.Jobs.Single();
        Assert.Equal(JobState.Pending, job.State);
        Assert.True(job.SubtitlesOnly && job.SubtitlesLate);
        await engine.RunAsync();
        Assert.Equal(JobState.Done, job.State);
        Assert.StartsWith("Subtitles put back in place", job.Status);
        Assert.True(MkvLayout.SubtitlesBehind(file) <= MkvLayout.MaxBehind);
        var o = await MediaInfo.ProbeAsync(file, default);
        Assert.Equal("ass", Assert.Single(o.Subtitles).Codec);
        Assert.Equal(fonts ? 1 : 0, o.Attachments.Count); // its font kept
        Assert.True(history.Peek(file)!.SubtitlesInPlace);
        Assert.Equal(original, history.Peek(file)!.OriginalSize); // the first conversion's record is kept
        Assert.Contains(log, l => l.Contains("put back in place"));

        await engine.ScanAsync();
        Assert.Equal(JobState.Done, engine.Jobs.Single().State); // once
    }

    [Fact]
    public async Task SubtitleUpdate_CutOffByTheDrive_IsNotGivenUpOn()
    {
        var dir = TestEnv.NewDir("subs-drive");
        var lib = Path.Combine(dir, "lib");
        new MediaBuilder(dir).Seconds(61).SmallVideo().Audio("aac", 2, "eng").Srt("eng", events: 6).Build("lib/Movie/Movie.mkv");
        var history = History.Load(Path.Combine(dir, "h.json"));
        using var engine = new Engine(TestEnv.FastSettings(lib), history) { LogPath = Path.Combine(dir, "log.txt"), SubtitleTools = () => new SubtitleTools() };
        engine.Logged += _out.WriteLine;
        await engine.ScanAsync();
        await engine.RunAsync();

        // The NAS drops while the AI translates: its third drop this run.
        int drops = 0;
        using var fake = new FakeAi
        {
            Translate = t =>
            {
                if (Interlocked.Exchange(ref drops, 1) == 0)
                    for (int i = 0; ; i++)
                        try { Directory.Move(lib, lib + "-away"); break; }
                        catch (Exception e) when (e is IOException or UnauthorizedAccessException && i < 50) { Thread.Sleep(100); } // a virus scan's look
                return "عربي " + t;
            },
        };
        engine.SubtitleTools = () => new SubtitleTools { Ai = new AiClient(fake.Url, "k"), Glossaries = new Glossaries(Path.Combine(dir, "g")) };
        history.Peek(Path.Combine(lib, "Movie", "Movie.mkv"))!.New = true; // a new file, converted while its AI couldn't answer
        Assert.Equal(1, engine.QueueOwed());
        var job = engine.Jobs.Single();
        job.DriveFailures = 2;
        await engine.RunAsync();
        Directory.Move(lib + "-away", lib);
        Assert.Equal(1, drops);
        // Nothing for him to do: subtitle work is tried again later by itself.
        Assert.DoesNotContain(engine.NeedsYou, a => a.Key.StartsWith("drive:"));
        Assert.Equal(new[] { "ara" }, history.Peek(job.Path)!.MissingSubs);
        // Not the file's fault, so not one of its three tries (after them its subtitles were never tried again).
        Assert.Equal(0, history.Peek(job.Path)!.SubtitleAttempts);

        // What the copy back had written before the drop (its NAS away, nothing could delete it): gone at the next
        // re-check once the NAS is back. Before, it stayed in the film's folder until the app's next start.
        var cut = job.TempPath!;
        File.WriteAllText(cut, "part of the new file");
        await engine.SweepAsync();
        Assert.False(File.Exists(cut));
    }

    [Fact]
    public async Task SubtitleUpdate_OfAFileAwayAtItsTurn_IsQueuedAgainOnceItIsBack()
    {
        // Its NAS away when its turn came: the row stayed "File no longer exists" for the rest of the run (nothing took it
        // again, "Queue again" did nothing) though the file was back minutes later.
        var dir = TestEnv.NewDir("subs-away");
        var lib = Path.Combine(dir, "lib");
        new MediaBuilder(dir).Seconds(61).SmallVideo().Audio("aac", 2, "eng").Srt("eng", events: 6).Build("lib/Movie/Movie.mkv");
        var history = History.Load(Path.Combine(dir, "h.json"));
        using var engine = new Engine(TestEnv.FastSettings(lib), history)
            { LogPath = Path.Combine(dir, "log.txt"), SubtitleTools = () => new SubtitleTools(), SweepRoom = () => true };
        engine.Logged += _out.WriteLine;
        await engine.ScanAsync();
        await engine.RunAsync();
        var file = Path.Combine(lib, "Movie", "Movie.mkv");

        using var fake = new FakeAi { Translate = t => "عربي " + t };
        engine.SubtitleTools = () => new SubtitleTools { Ai = new AiClient(fake.Url, "k"), Glossaries = new Glossaries(Path.Combine(dir, "g")) };
        Assert.Equal(1, engine.QueueSweep());
        static void Move(string from, string to)
        {
            for (int i = 0; ; i++)
                try { Directory.Move(from, to); return; }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException && i < 50) { Thread.Sleep(100); } // a virus scan's look
        }
        Move(lib, lib + "-away");
        await engine.RunAsync();
        Assert.Equal("File no longer exists", engine.Jobs.Single().Status);
        Move(lib + "-away", lib);
        await engine.SweepAsync(); // the 10-minute re-check
        Assert.Equal(JobState.Pending, engine.Jobs.Single().State);
        await engine.RunAsync();
        Assert.Equal(new[] { "eng", "ara" }, (await MediaInfo.ProbeAsync(file, default)).Subtitles.Select(x => x.Language));
        Assert.Null(history.Peek(file)!.MissingSubs);
    }

    [Fact]
    public async Task SubtitleUpdate_OnAFullDisk_StopsBeforeTheCopy()
    {
        // A full share refused the new file only at the end, after the whole film was copied from the NAS; as the drive's
        // fault it used no try, so it was queued, and copied, again and again.
        var dir = TestEnv.NewDir("subs-full");
        var lib = Path.Combine(dir, "lib");
        new MediaBuilder(dir).Seconds(61).SmallVideo().Audio("aac", 2, "eng").Srt("eng", events: 6).Build("lib/Movie/Movie.mkv");
        var s = TestEnv.FastSettings(lib);
        using (var engine = new Engine(s, History.Load(Path.Combine(dir, "h.json"))) { LogPath = Path.Combine(dir, "log.txt"), SubtitleTools = () => new SubtitleTools() })
        {
            await engine.ScanAsync();
            await engine.RunAsync();
        }
        var file = Path.Combine(lib, "Movie", "Movie.mkv");
        var job = new Job { Path = file, Root = lib, Media = await MediaInfo.ProbeAsync(file, default), SubtitlesOnly = true, OriginalLanguage = "eng" };
        var log = new List<string>();
        await Assert.ThrowsAsync<NoRoomException>(() => // waits for room: none of its three tries used (after three, never again)
            new Transcoder(s, EncoderKind.X265, l => { lock (log) log.Add(l); }, (_, _) => { }) { FreeSpace = _ => 1L << 30 }.ProcessAsync(job, default));
        lock (log) Assert.DoesNotContain(log, l => l.Contains("completing subtitles"));
        Assert.Null(job.LocalCopy);
    }

    [Fact]
    public async Task MissingSubtitles_QueuedTwiceForARenamedFile_AreQueuedOnce()
    {
        // The app queued them the moment the AI could wake again while a converted MP4's end waited on Sonarr: the job's own
        // call then went to replace a row no longer in the list, and its worker crashed.
        var dir = TestEnv.NewDir("subs-twice");
        var lib = Path.Combine(dir, "lib");
        new MediaBuilder(dir).Seconds(61).SmallVideo().Audio("aac", 2, "eng").Srt("eng", events: 6).Build("lib/Movie/Movie.mp4");
        using var engine = new Engine(TestEnv.FastSettings(lib), History.Load(Path.Combine(dir, "h.json"))) { LogPath = Path.Combine(dir, "log.txt"), SubtitleTools = () => new SubtitleTools() };
        await engine.ScanAsync();
        await engine.RunAsync();
        var done = engine.Jobs.Single();
        Assert.EndsWith(".mkv", done.NewPath);
        Assert.Equal(1, engine.QueueSweep());
        Assert.Equal(0, engine.QueueSweep(new[] { done }));
        Assert.Equal(done.NewPath, engine.Jobs.Single().Path);
    }

    [Fact]
    public async Task SubtitleUpdate_Stopped_IsNoTry()
    {
        // Every stop (each update restarts his app) counted as a failed try: after three, the file's subtitles, or a late
        // file's repair, were never tried again.
        var dir = TestEnv.NewDir("subs-stopped");
        var lib = Path.Combine(dir, "lib");
        new MediaBuilder(dir).Seconds(61).SmallVideo().Audio("aac", 2, "eng").Srt("eng", events: 6).Build("lib/Movie/Movie.mkv");
        var history = History.Load(Path.Combine(dir, "h.json"));
        using var engine = new Engine(TestEnv.FastSettings(lib), history) { LogPath = Path.Combine(dir, "log.txt"), SubtitleTools = () => new SubtitleTools() };
        engine.Logged += _out.WriteLine;
        await engine.ScanAsync();
        await engine.RunAsync();
        var file = Path.Combine(lib, "Movie", "Movie.mkv");

        using var asked = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        using var fake = new FakeAi { Translate = t => { asked.Set(); release.Wait(TimeSpan.FromSeconds(60)); return "عربي " + t; } };
        engine.SubtitleTools = () => new SubtitleTools { Ai = new AiClient(fake.Url, "k"), Glossaries = new Glossaries(Path.Combine(dir, "g")) };
        history.Peek(file)!.New = true; // a new file, converted while its AI couldn't answer: its tries are counted
        Assert.Equal(1, engine.QueueOwed());
        var run = engine.RunAsync();
        Assert.True(asked.Wait(TimeSpan.FromSeconds(60)), "the AI was never asked");
        engine.StopNow();
        await run;
        release.Set();
        Assert.Equal(0, history.Peek(file)!.SubtitleAttempts);
        Assert.Equal(new[] { "ara" }, history.Peek(file)!.MissingSubs);
        Assert.Equal(1, engine.QueueOwed()); // tried again
    }

    [Fact]
    public async Task SubtitleUpdate_OfAFileReplacedMeanwhile_ConvertsTheNewFile()
    {
        // Sonarr replaced a converted file (a re-grab, same name) while it waited for its subtitles: the new H.264 file was
        // then only given subtitles, and recorded as converted for good.
        var dir = TestEnv.NewDir("subs-replaced");
        var lib = Path.Combine(dir, "lib");
        var file = new MediaBuilder(dir).Seconds(61).SmallVideo().Audio("aac", 2, "eng").Srt("eng", events: 6).Build("lib/Movie/Movie.mkv");
        var history = History.Load(Path.Combine(dir, "h.json"));
        using var engine = new Engine(TestEnv.FastSettings(lib), history)
            { LogPath = Path.Combine(dir, "log.txt"), SubtitleTools = () => new SubtitleTools(), SweepRoom = () => true };
        engine.Logged += _out.WriteLine;
        await engine.ScanAsync();
        await engine.RunAsync();
        using var fake = new FakeAi { Translate = t => "عربي " + t };
        engine.SubtitleTools = () => new SubtitleTools { Ai = new AiClient(fake.Url, "k"), Glossaries = new Glossaries(Path.Combine(dir, "g")) };
        Assert.Equal(1, engine.QueueSweep());

        new MediaBuilder(dir).Seconds(62).SmallVideo().Audio("aac", 2, "eng").Srt("eng", events: 6).Build("new.mkv");
        File.Move(Path.Combine(dir, "new.mkv"), file, overwrite: true);
        await engine.RunAsync();
        var o = await MediaInfo.ProbeAsync(file, default);
        Assert.Equal("hevc", o.VideoCodec);
        Assert.True(o.EncodedByUs);
        Assert.Equal(new[] { "eng", "ara" }, o.Subtitles.Select(x => x.Language)); // a new file: converted with its AI
    }

    [Fact]
    public async Task OpenSubtitles_TimingOut_IsNotAStop()
    {
        // OpenSubtitles holding a request past its 30 s limit threw what a stop throws: the job went back in the queue as
        // "Stopped" and was taken again at once, its film copied from the NAS again each time, for as long as it was slow.
        var dir = TestEnv.NewDir("subs-online-slow");
        var lib = Path.Combine(dir, "lib");
        var file = new MediaBuilder(dir).Seconds(61).SmallVideo().Audio("aac", 2, "eng").Srt("eng", events: 6).Build("lib/Movie/Movie.mkv");
        using var slow = new HttpListener();
        var url = $"http://localhost:{20000 + Random.Shared.Next(20000)}";
        slow.Prefixes.Add(url + "/");
        slow.Start();
        _ = Task.Run(async () => { while (slow.IsListening) try { await slow.GetContextAsync(); } catch { return; } }); // never answers
        var online = new OpenSubtitles("k", "u", "p") { Base = url, Timeout = TimeSpan.FromSeconds(1) };
        using var fake = new FakeAi { Translate = t => "عربي " + t };
        var log = new List<string>();
        var history = History.Load(Path.Combine(dir, "h.json"));
        using var engine = new Engine(TestEnv.FastSettings(lib), history)
        {
            LogPath = Path.Combine(dir, "log.txt"),
            SubtitleTools = () => new SubtitleTools { Ai = new AiClient(fake.Url, "k"), Glossaries = new Glossaries(Path.Combine(dir, "g")), Online = online },
        };
        engine.Logged += l => { lock (log) log.Add(l); _out.WriteLine(l); };
        await engine.ScanAsync();
        history.Peek(file)!.New = true; // a new file: converted with its AI
        await engine.RunAsync().WaitAsync(TimeSpan.FromMinutes(3));
        Assert.Equal(JobState.Done, engine.Jobs.Single().State);
        lock (log) Assert.Contains(log, l => l.Contains("OpenSubtitles:"));
        lock (log) Assert.DoesNotContain(log, l => l.Contains("stopped"));
        var o = await MediaInfo.ProbeAsync(file, default);
        Assert.Equal(new[] { "eng", "ara" }, o.Subtitles.Select(x => x.Language)); // the AI's, once the lookup gave up
    }

    /// <summary>The AI: not ready at first; once it is, says the original language.</summary>
    sealed class LateAdvisor : IAdvisor
    {
        public bool Ready { get; set; }
        public string Tracks = "";
        public Task<ContentTune?> TuneAsync(IReadOnlyList<byte[]> frames, MediaInfo m, CancellationToken ct) => Task.FromResult<ContentTune?>(null);
        public Task<VisualVerdict?> VisualCheckAsync(IReadOnlyList<byte[]> pairs, CancellationToken ct) => Task.FromResult<VisualVerdict?>(null);
        public Task<FailureFix?> AdviseAsync(string error, MediaInfo m, string file, string logTail, CancellationToken ct) => Task.FromResult<FailureFix?>(null);
        public Task<(string Language, double Confidence)?> GuessOriginalLanguageAsync(string file, IEnumerable<string> audioTracks, CancellationToken ct)
        {
            Tracks = string.Join("\n", audioTracks);
            return Task.FromResult<(string, double)?>(("eng", 0.95));
        }
    }

    [Fact]
    public async Task ConvertedWhileTheAiStarted_GetsArabicAndLosesItsDubOnceReady()
    {
        var dir = TestEnv.NewDir("subs-late-ai");
        var lib = Path.Combine(dir, "lib");
        var file = new MediaBuilder(dir).Seconds(61).SmallVideo().Audio("aac", 2, "eng").Audio("aac", 2, "fre", "French")
            .Srt("eng", events: 6).Build("lib/Night Train (2020)/Night Train (2020).mkv");
        var history = History.Load(Path.Combine(dir, "h.json"));
        using var fake = new FakeAi { Translate = t => "عربي " + t };
        var ai = new LateAdvisor();
        using var engine = new Engine(TestEnv.FastSettings(lib), history)
        {
            LogPath = Path.Combine(dir, "log.txt"), Advisor = ai,
            SubtitleTools = () => ai.Ready ? new SubtitleTools { Ai = new AiClient(fake.Url, "k"), Glossaries = new Glossaries(Path.Combine(dir, "g")) } : new SubtitleTools(),
        };
        // The AI gets ready while the file is being checked: its subtitles and audio were decided without it.
        engine.Logged += l => { _out.WriteLine(l); if (l.Contains("frames decoded cleanly")) ai.Ready = true; };
        await engine.ScanAsync();
        history.Peek(file)!.New = true; // a new file: its conversion may use the AI
        await engine.RunAsync();

        var o = await MediaInfo.ProbeAsync(file, default);
        Assert.Equal("eng", Assert.Single(o.Audio).Language); // the French dub went once the original was known
        Assert.Equal(new[] { "eng", "ara" }, o.Subtitles.Select(x => x.Language));
        Assert.Contains("2. fre", ai.Tracks); // the AI saw the tracks themselves, not just their languages
        Assert.All(fake.LineCounts, c => Assert.Equal(c.Max, c.Min));
        Assert.Null(history.Peek(file)!.MissingSubs);
        Assert.Equal(0, engine.QueueOwed()); // nothing left for the AI
        Assert.False(history.Peek(file)!.New);
    }
}

public class OpenSubtitlesTests
{
    [Fact]
    public void HashMatchesTheReferenceAlgorithm()
    {
        var dir = TestEnv.NewDir("hash");
        var f = Path.Combine(dir, "v.bin");
        var data = new byte[300_000];
        new Random(3).NextBytes(data);
        File.WriteAllBytes(f, data);
        ulong h = (ulong)data.Length;
        for (int i = 0; i < 65536; i += 8) h = unchecked(h + BitConverter.ToUInt64(data, i));
        for (int i = data.Length - 65536; i < data.Length; i += 8) h = unchecked(h + BitConverter.ToUInt64(data, i));
        Assert.Equal(h.ToString("x16"), OpenSubtitles.Hash(f));
    }
}
