using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Any2Hevc.Subs;

/// <summary>What the clean-up does; every part can be switched off.</summary>
public sealed record CleanOptions
{
    /// <summary>Drop ads and credits for whoever made the file ("Subtitles by…", "www…").</summary>
    public bool RemoveAds { get; init; } = true;
    /// <summary>Drop hearing-impaired descriptions ([door creaks], (SIGHS)) and speaker labels ("JOHN:").</summary>
    public bool RemoveHearingImpaired { get; init; } = true;
    /// <summary>Split long one-line subtitles in two; give very short ones time to be read.</summary>
    public bool Readability { get; init; } = true;
    /// <summary>Right-to-left marks around Arabic (and Hebrew, Persian) lines, so punctuation lands where it belongs.</summary>
    public bool FixRtl { get; init; } = true;
}

/// <summary>
/// Cleans a subtitle: ads and watermarks out, hearing-impaired tags out, readable line lengths and durations,
/// right-to-left text that displays correctly on every TV. Styled (ASS) events keep their tags, positions and
/// karaoke; only their words change.
/// </summary>
public static class Cleaner
{
    const string Credit = @"(sub(title)?s?|captions?|translat(ed|ion|ions)|correct(ed|ions?)|sync(ed|hroni[sz]ed|s)?|re-?sync(ed)?|encoded|" +
        @"ripped|timing|edited|proofread|transcri(bed|pt)|subbed|fixed|improved)(\s+(ripped|downloaded|provided|created|made|uploaded|fixed))?";

    // Not a credit's name: "Fixed by tomorrow", "Translated by my father", "Downloaded from the internet" are dialogue.
    const string NotAName = @"(?!\s*\?|\s+(the|a|an|my|your|his|her|its|our|their|this|that|these|those|it|me|you|him|us|them|whom?|someone|" +
        @"somebody|anyone|anybody|nobody|no\s+one|tomorrow|today|tonight|now|then|next|noon|midnight|morning|evening|hand|mistake|accident|" +
        @"(mon|tues|wednes|thurs|fri|satur|sun)day)\b)";

    // Junk lines: links and subtitle sites anywhere, credit phrases only at the start of a line ("Translated by: X"),
    // so real dialogue ("Will you support us?", "أحتاج إلى ترجمة") is never touched.
    static readonly Regex Ad = new(
        @"www\.|https?://|opensubtitles|addic7ed|subscene|podnapisi|buymeacoffee|become\s+vip\s+member\b|" +
        @"\byify\b|\byts\b|rarbg|patreon|ko-fi|advertise\s+your\s+(product|brand|business)|" +
        @"^\W*(english\s+|arabic\s+)?" + Credit + @"(\s*(,|&|and|/|\+)\s*" + Credit + @")*\s*(:|\s)\s*by\b" + NotAName + "|" +
        @"^\W*(sub(title)?s?\s+)?(downloaded|ripped)\s+from\b" + NotAName + @"|^\W*sync\s*(&|and)\s*corrections?\b|" +
        @"^\W*(ال)?(ترجمة|تدقيق|توقيت|(تعديل|ضبط)\s*(ال)?توقيت)\s*((و|&)\s*\S+(\s+ال\S+)?\s*)*(:|：|-|–|بواسطة|من\s+قبل)|" +
        @"^\W*(ال)?ترجمة\s+(ال)?(فريق|مجموعة)\b|^\W*مع\s+تحيات(ي)?\s*(:|فريق|(ال)?مترجم|(ال)?ترجمة)|" +
        @"\A\W*((نتمنى|أتمنى|اتمنى)\s+(لكم\s+)?)?مشاهدة\s+ممتعة\W*\z|" +
        @"تمت\s+الترجمة|^\W*مترجم\s+(من\s+قبل|بواسطة)",
        RegexOptions.IgnoreCase | RegexOptions.Multiline | RegexOptions.Compiled);
    // A bare site name or an @handle is an ad only with an ad's words or on its own: "Did you check imdb.com?" and
    // "She tagged @aqua_hoshino." are dialogue, "Watch free movies at fmovies.to" and "follow @subsgroup" are not.
    static readonly Regex Mention = new(@"(?-i:\b[a-z0-9-]{2,}\.(com|net|org|io|tv|me|to|cc|ws|xyz)\b)|(^|\s)@[a-z0-9_]{3,}\b",
        RegexOptions.IgnoreCase | RegexOptions.Multiline | RegexOptions.Compiled);
    static readonly Regex AdWords = new(@"\b(watch|download(s|ed)?|stream(ing)?|free|movies?|series|torrents?|subs|subtitles?|visit|ads?|vip|" +
        @"online|follow|join|telegram|discord|twitter|instagram|facebook|youtube|channel|fansubs?)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    // No \s* in front of *sighs* (the double-space rule takes the space): from each space of a long run it rescanned the run.
    // Its stars wrap whole words: "sh*t, what the f*ck" is two censored words, not one sound. None spans a tag, a tag's own
    // "(960,100)" is no sound, and ":(", ":-(" and ":'(" are faces.
    static readonly Regex Brackets = new(@"\[[^\]{}]*\]|(?<!\{[^{}]*|[:;=][-'^]?)\([^){}]*\)|（[^）{}]*）|(?:♪\s*)?(?<![\w*])\*(?=\w)[^*\n{}]+(?<=[\w.!?…])\*(?![\w*])", RegexOptions.Compiled);
    // A sound wrapped onto the next line ("[man speaking\nover police radio]"): each half becomes an empty [] the line pass removes.
    static readonly Regex Wrapped = new(@"\[(?<a>[^\[\]\n\\{}]*)(?:\n|\\N)(?<b>[^\[\]\n\\{}]*)\]|(?<![:;=][-'^]?)\((?<a>[^()\n\\{}]*)(?:\n|\\N)(?<b>[^()\n\\{}]*)\)", RegexOptions.Compiled);
    // A ( ) that reads as speech is words: a thought "(What do I do now?)", "(I can't...)", "（どうしよう…）".
    static readonly Regex SpeechMark = new(@"[?!…？！。؟]|\.\.|\.\s*[)）]$", RegexOptions.Compiled);
    // Where a speaker's turn ends: a sentence end, or an interruption ("I was going to-- - To what?", "finish— - No.").
    const string TurnEnd = @"(?:[.?!…؟][""'”»]?|--|[—–])";
    // A second speaker on the same line: a turn ends, then a dash ("- Where? - Here.").
    static readonly Regex Turn = new(TurnEnd + @"\s+-", RegexOptions.Compiled);
    static readonly Regex Speaker = new(@"^\s*(-\s*)?[A-Z][A-Z0-9 .'-]{1,24}:\s+", RegexOptions.Multiline | RegexOptions.Compiled);
    static readonly Regex Label = new(@"\G[A-Z][A-Z0-9 .'-]{1,24}:\s+", RegexOptions.Compiled);
    static readonly Regex Rtl = new(@"[֐-׿؀-ۿݐ-ݿﭐ-﷿ﹰ-﻿]", RegexOptions.Compiled);
    const char Rlm = '‏';
    const RegexOptions Opt = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;

    // A tag: any {…} block in ASS; in SRT only real ones ({\an8}, <i>, <font …>), so "<3 you > me" and "{laughing}" stay words.
    static string Tag(bool ass) => ass ? @"\{[^}]*\}" : @"\{\\[^}]*\}|" + SubtitleDoc.HtmlTagPattern;
    static string TagsIn(string text, bool ass) => string.Concat(Regex.Matches(text, Tag(ass), Opt).Select(m => m.Value));
    static readonly Regex AssTagHere = new(@"\G\{[^}]*\}", RegexOptions.Compiled);
    static readonly Regex SrtTagHere = new(@"\G(?:" + Tag(false) + ")", Opt | RegexOptions.Compiled);
    // An invisible mark (U+200F and the like): shown as nothing.
    static bool IsMark(char c) => char.GetUnicodeCategory(c) == UnicodeCategory.Format;
    static bool Empty(string text) => text.All(c => char.IsWhiteSpace(c) || IsMark(c));

    // Where a line's words start: after its leading tags, spaces and marks. One pass, however long the line.
    static int WordsStart(string line, bool ass)
    {
        int i = 0;
        while (i < line.Length)
            if ((ass ? AssTagHere : SrtTagHere).Match(line, i) is { Success: true } m) i += m.Length;
            else if (char.IsWhiteSpace(line[i]) || IsMark(line[i])) i++;
            else break;
        return i;
    }

    // No space before a line's first word (one the AI left after {\an8}, or one a removed [sound] left behind); tags and marks stay.
    static string NoLeadingSpaces(string line, bool ass)
    {
        int end = WordsStart(line, ass);
        var lead = new StringBuilder();
        for (int i = 0; i < end;)
            if ((ass ? AssTagHere : SrtTagHere).Match(line, i) is { Success: true } m) { lead.Append(m.Value); i += m.Length; }
            else { if (!char.IsWhiteSpace(line[i])) lead.Append(line[i]); i++; }
        return lead.Append(line, end, line.Length - end).ToString();
    }

    static string EachLine(string text, bool ass, Func<string, string> f)
    {
        var br = ass ? "\\N" : "\n";
        return string.Join(br, text.Split(br).Select(f));
    }

    public static bool IsRtl(string text) => Rtl.IsMatch(text);

    /// <summary>An ad or credit line rather than dialogue: short, and it matches the patterns.</summary>
    public static bool IsAd(string plain)
    {
        var t = plain.Replace("\u0640", "").Trim(); // the tatweel that stretches a credit's letters ("تـرجـمـة") is no letter of its own
        return t.Length > 0 && t.Length < 160 &&
            (Ad.IsMatch(t) || Mention.IsMatch(t) && (AdWords.IsMatch(t) || !Mention.Replace(t, "").Any(char.IsLetter)));
    }

    public static SubtitleDoc Clean(SubtitleDoc doc, CleanOptions o)
    {
        var d = doc.Clone();
        if (o.FixRtl) InReadingOrder(d); // first: every rule below reads a line from its start
        // Styled ASS (fansubs, official anime) has no hearing-impaired tags: its brackets are song lines, thoughts and notes.
        // An SDH SRT that ffmpeg or HandBrake stored as ASS has a single style.
        bool hi = o.RemoveHearingImpaired && !(d.IsAss && d.StyleCount > 1);
        var keep = new List<SubEvent>();
        foreach (var e in d.Events)
        {
            if (e.IsComment || (d.IsAss && SubtitleDoc.IsDrawingOrKaraoke(e))) { keep.Add(e); continue; }
            if (o.RemoveAds && IsAd(e.Plain)) continue;
            // An ASS sign is words on screen ("EPISODE 12: …", "Ichiraku (Ramen Shop)"), not a sound or a speaker's name.
            if (hi && !(d.IsAss && d.IsTopPositioned(e))) e.Text = RemoveHi(e.Text, d.IsAss);
            e.Text = EachLine(e.Text, d.IsAss, l => NoLeadingSpaces(l, d.IsAss));
            if (Empty(e.Plain.Replace("-", "").Replace("♪", ""))) continue;
            keep.Add(e);
        }
        d.Events.Clear();
        // ASS draws a layer's events in file order (a sign's box, then its text): only SRT is put in time order.
        d.Events.AddRange(d.IsAss ? keep : keep.OrderBy(e => e.Start));
        if (o.Readability) Readable(d);
        if (o.FixRtl) FixRightToLeft(d);
        return d;
    }

    /// <summary>Removes [sounds] and (SIGHS) and "NAME:" labels, line by line; a line left empty goes.</summary>
    static string RemoveHi(string text, bool ass)
    {
        var br = ass ? "\\N" : "\n";
        var outLines = new List<string>();
        var tags = "";
        bool rtl = IsRtl(text);
        // An all-caps ( ) among lowercase words is a caption's sound or speaker, whatever its dots: "(MAN ON P.A.) Attention".
        bool mixed = Brackets.Replace(SubtitleDoc.StripTags(text), "").Any(char.IsLower);
        text = Wrapped.Replace(text, m => Kept(m.Value, rtl, mixed, LineBefore(text, m.Index, br)) ? m.Value :
            TagsIn(m.Groups["a"].Value, ass) + "[]" + br + TagsIn(m.Groups["b"].Value, ass) + "[]");
        // A dialogue dash with no words after it, up to the next dash or the end. Not part of a "--" ("--and then", "What are you --").
        var emptyTurn = @"(?<=^(?:" + Tag(ass) + @")*|\s)-(?!-)(?=(?:\s|" + Tag(ass) + @")*(?:-|$))";
        foreach (var line in text.Split(br))
        {
            // Tags stay in place: only the visible text between them changes.
            var cleaned = Brackets.Replace(line, m => Kept(m.Value, rtl, mixed, line[..m.Index]) ? m.Value : "");
            if (!ass) cleaned = NoEmptyPairs(cleaned);
            // A turn whose words were all a sound goes with its dash ("- Are you okay? - [groans]"), before the labels and after:
            // "- [sighs] - JOHN: What is it?" has a label where the words start then, "- MAN: [grunts] - Get back!" an empty turn.
            cleaned = Labels(NoEmptyTurn(cleaned, line, emptyTurn), ass);
            if (NoEmptyTurn(cleaned, line, emptyTurn) is var again && again != cleaned) cleaned = Labels(again, ass);
            if (Empty(SubtitleDoc.StripTags(cleaned).Replace("-", "")) && !Empty(SubtitleDoc.StripTags(line)))
            {
                // A line's tags count for what follows: in SRT for the whole subtitle ({\an8} keeps it on top, <i> spans lines),
                // in ASS for the next line ("{\i1}[man on radio]\NUnit 12" is an italic voice).
                tags += TagsIn(line, ass);
                continue;
            }
            // No double space where a sound went, also across tags ("Hey {\i1}[gasps] {\i0}you"); "my{\i0} {\i1}line" keeps its one.
            cleaned = Regex.Replace(cleaned, @"\s(?:\s|" + Tag(ass) + @")*\s", m => " " + TagsIn(m.Value, ass), Opt);
            outLines.Add(tags + cleaned.TrimEnd());
            tags = "";
        }
        if (outLines.Count == 0) return "";
        if (!ass) outLines[^1] += tags; // in ASS tags after the last words change nothing
        // A dialogue dash left on a single remaining line is noise. A minus ("-40"), a dash pair ("--and then"), a dash
        // before another ("- -Wait!", which a second clean would strip again) or two speakers on one line ("- What? - Nothing.") stays.
        if (outLines.Count == 1 && outLines[0] is var l && WordsStart(l, ass) is var s && s + 1 < l.Length && l[s] == '-' &&
            !char.IsDigit(l[s + 1]) && s + 1 + WordsStart(l[(s + 1)..], ass) is var t && t < l.Length && l[t] != '-' &&
            !Turn.IsMatch(SubtitleDoc.StripTags(l)))
            outLines[0] = l.Remove(s, 1);
        // Tags carried from a dropped line can still pair up empty: "<i></i>Unit 12."
        var result = string.Join(br, outLines);
        return ass ? result : NoEmptyPairs(result);
    }

    // Only when the clean made one: "- -Wait!" as typed stays.
    static string NoEmptyTurn(string cleaned, string line, string emptyTurn) =>
        Regex.Matches(cleaned, emptyTurn, Opt).Count > Regex.Matches(line, emptyTurn, Opt).Count ? Regex.Replace(cleaned, emptyTurn, "", Opt) : cleaned;

    // A label where the words start. In SRT only at the very start: after a tag ("{\an8}WANTED: DEAD OR ALIVE") it can't be
    // told from a caption. In ASS not after every tag either: "Have you watched {\i1}CSI: Miami{\i0}?". And where a second
    // speaker starts: "- JOHN: Hi. - MARA: Hello."
    static string Labels(string line, bool ass)
    {
        line = ass ? NoLabel(line) : Speaker.Replace(line, m => m.Value.TrimStart().StartsWith('-') ? "- " : "");
        return Regex.Replace(line, "(?<=" + TurnEnd + "(?i:" + Tag(ass) + @")*\s+)-\s*[A-Z][A-Z0-9 .'-]{1,24}:\s+", "- ");
    }

    // In SRT a removed "<i>[THUNDER]</i>" leaves "<i></i>": nothing to show, so it goes too ("<i> </i>" leaves its space).
    static readonly Regex EmptyPair = new(@"<(i|b|u|font)\b[^>]*>(\s*)</\1>", Opt | RegexOptions.Compiled);
    static string NoEmptyPairs(string s)
    {
        while (EmptyPair.IsMatch(s)) s = EmptyPair.Replace(s, "$2");
        return s;
    }

    // Words, not a sound: a ( ) that reads as speech, or in Arabic one inside the sentence ("لا تثق بـ(مايك)"), where ( ) marks
    // names and terms. Square brackets and *stars* are always sounds.
    static bool Kept(string match, bool rtl, bool mixed, string before) => match[0] is '(' or '（' &&
        !(mixed && !match.Any(char.IsLower) && match.Count(char.IsUpper) >= 2) &&
        (SpeechMark.IsMatch(match) || rtl && !Empty(SubtitleDoc.StripTags(before).Replace("-", "")));

    static string LineBefore(string text, int index, string br)
    {
        var b = text[..index];
        int s = b.LastIndexOf(br, StringComparison.Ordinal);
        return s < 0 ? b : b[(s + br.Length)..];
    }

    // An ASS "NAME:" label where the words start, after any tags and a dialogue dash.
    static string NoLabel(string line)
    {
        int p = WordsStart(line, true);
        if (p < line.Length && line[p] == '-') p += 1 + WordsStart(line[(p + 1)..], true);
        return Label.Match(line, p) is { Success: true } m ? line.Remove(m.Index, m.Length) : line;
    }

    /// <summary>At least 0.7 s on screen (without running into the next one); a single long line split near its middle.</summary>
    static void Readable(SubtitleDoc d)
    {
        var events = d.Events.Where(e => !e.IsComment).OrderBy(e => e.Start).ToList();
        for (int i = 0; i < events.Count; i++)
        {
            var e = events[i];
            if (d.IsAss && (SubtitleDoc.IsDrawingOrKaraoke(e) || d.IsTopPositioned(e))) continue; // signs keep their frame-exact timing and layout
            var min = TimeSpan.FromMilliseconds(700);
            if (e.End - e.Start < min)
            {
                var next = i + 1 < events.Count ? events[i + 1].Start - TimeSpan.FromMilliseconds(40) : TimeSpan.MaxValue;
                var end = e.Start + min;
                e.End = end < next ? end : (next > e.End ? next : e.End);
            }
            var br = d.IsAss ? "\\N" : "\n";
            if (e.Text.Contains(br) || e.Text.Contains("\\n")) continue;
            // Right-to-left marks take no room, and a space they shut in ("text </i>‏") neither.
            if (string.Concat(e.Plain.Where(c => !IsMark(c))).Trim().Length <= 42) continue;
            e.Text = EachLine(SplitMiddle(e.Text, br, d.IsAss), d.IsAss, l => NoLeadingSpaces(l, d.IsAss));
        }
    }

    /// <summary>
    /// Breaks a line at the space nearest its middle, never inside a tag ("> 50%" in the words is not one). A second speaker
    /// ("Where? - Here.") gets the second line; no other dash may start one, or it would read as a new speaker.
    /// </summary>
    static string SplitMiddle(string text, string br, bool ass)
    {
        var inTag = new bool[text.Length];
        foreach (Match m in Regex.Matches(text, Tag(ass), Opt)) Array.Fill(inTag, true, m.Index, m.Length);
        int Rank(int i)
        {
            if (i + 1 < text.Length && ".,!?…؟،:;".Contains(text[i + 1])) return 2; // "القرار ؟" keeps its ؟
            // Nor a line start the next clean reads differently: "(لوك)" or "{\i1}NCIS: Los Angeles" there would go.
            int k = i + 1;
            while (k < text.Length && inTag[k]) k++;
            if (k < text.Length && (text[k] is '(' or '（' || Label.IsMatch(text, k))) return 2;
            if (i + 1 >= text.Length || text[i + 1] != '-') return 1;
            // Where the turn before ends, past closing tags and a quote: "Hello?</i> - Yeah", "that-- - Tell me".
            int j = i - 1;
            while (j >= 0 && inTag[j]) j--;
            if (j >= 0 && "\"'”»".Contains(text[j])) j--;
            return j >= 0 && (".?!…؟—–".Contains(text[j]) || j > 0 && text[j] == '-' && text[j - 1] == '-') ? 0 : 2;
        }
        int mid = text.Length / 2, best = -1;
        for (int i = 0; i < text.Length; i++)
            if (text[i] == ' ' && !inTag[i] && (best < 0 || Rank(i) < Rank(best) || Rank(i) == Rank(best) && Math.Abs(i - mid) < Math.Abs(best - mid))) best = i;
        return best < 0 ? text : text[..best] + br + text[(best + 1)..];
    }

    /// <summary>
    /// TVs and players often show Arabic punctuation on the wrong side because the line has no direction of its own.
    /// A right-to-left mark at both ends of each line fixes it, and changes nothing that's displayed.
    /// </summary>
    static void FixRightToLeft(SubtitleDoc d)
    {
        var br = d.IsAss ? "\\N" : "\n";
        foreach (var e in d.Events.Where(e => !e.IsComment && IsRtl(e.Text)))
            e.Text = string.Join(br, e.Text.Split(br).Select(line =>
            {
                var t = line.Trim(Rlm);
                // Put the mark after any leading tags ({\an8}, <i>), so they still work; once, however often the line is cleaned.
                var tags = Regex.Match(t, "^(?:" + Tag(d.IsAss) + ")*", Opt).Value;
                return tags + Rlm + t[tags.Length..].TrimStart(Rlm) + Rlm;
            }));
    }

    static void InReadingOrder(SubtitleDoc d)
    {
        var br = d.IsAss ? "\\N" : "\n";
        var events = d.Events.Where(e => !e.IsComment && IsRtl(e.Text)).ToList();
        var lines = events.SelectMany(e => e.Text.Split(br)).Where(IsRtl).ToList();
        // This app's own output (a mark at both ends of every line) is in reading order: a second clean mustn't turn it round.
        if (lines.All(l => l.EndsWith(Rlm) && Regex.IsMatch(l, "^(?:" + Tag(d.IsAss) + ")*" + Rlm, Opt)) || !TypedBackwards(lines)) return;
        foreach (var e in events)
            e.Text = EachLine(e.Text, d.IsAss, line => WordsStart(line, d.IsAss) is var w ? line[..w] + ReadingOrder(line[w..], d.IsAss) : line);
    }

    const string Punctuation = ".!?,،:;…";

    /// <summary>
    /// Arabic typed for players that lay every line out left to right: ".مرحبا" and "مرحبا -", punctuation first and the
    /// dash last. The marks would show it backwards. Decided for the whole file, so a line that starts with "..." because
    /// it goes on from the last one can't trip it. (؟ is a letter to players: it stays last in such files.)
    /// </summary>
    static bool TypedBackwards(IEnumerable<string> lines)
    {
        int back = 0, forward = 0;
        foreach (var line in lines)
        {
            var v = string.Concat(SubtitleDoc.StripTags(line).Where(c => !IsMark(c))).Trim();
            if (v.Length < 2 || !IsRtl(v)) continue;
            // A speaker's dash typed last follows a space or a mark ("مرحبا -", "أين كنت؟-"); one right after a word ("كنت سأقول-",
            // "شيئاً-" with its tanween) is an interruption, typed last in any file.
            int w = v.Length - 2;
            while (w > 0 && char.GetUnicodeCategory(v[w]) == UnicodeCategory.NonSpacingMark) w--;
            bool b = Punctuation.Contains(v[0]) || v[^1] == '-' && v[w] != '-' && !char.IsLetterOrDigit(v[w]);
            bool f = Punctuation.Contains(v[^1]) || v[0] == '-';
            if (b && !f) back++;
            else if (f && !b) forward++;
        }
        return back >= 3 && back >= 3 * forward;
    }

    static readonly Regex Lead = new(@"^[.!?,،:;…؟]+", RegexOptions.Compiled);
    // A run of dots is one piece ("(?>…)"): split every way it could be, a long one followed by a word took forever. Read
    // from the end: from the left, every space of a long run started a scan of the whole run.
    static readonly Regex Trail = new(@"(?:\s*(?:-|(?>\.{2,})|…))+\s*$", RegexOptions.Compiled | RegexOptions.RightToLeft);

    /// <summary>
    /// ".مرحبا -" → "- مرحبا.": both ends swap. Punctuation typed first goes to the end (mirrored, "?!" → "!?"); a dash or
    /// "..." typed last goes to the front ("...ربما... -" → "- ...ربما...").
    /// </summary>
    static string ReadingOrder(string words, bool ass)
    {
        int end = Regex.Match(words, "(?:" + Tag(ass) + ")*$", Opt | RegexOptions.RightToLeft).Index; // closing tags stay last
        var body = words[..end];
        var lead = Lead.Match(body).Value;
        body = body[lead.Length..];
        var trail = Trail.Match(body).Value;
        body = body[..^trail.Length].Trim();
        var front = string.Concat(Regex.Matches(trail, @"-|\.{2,}|…").Reverse().Select(m => m.Value == "-" ? "- " : m.Value));
        return front + body + new string(lead.Reverse().ToArray()) + words[end..];
    }
}
