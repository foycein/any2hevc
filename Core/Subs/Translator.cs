using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Any2Hevc.Ai;

namespace Any2Hevc.Subs;

/// <summary>A name or term and how it is written in one target language, kept the same across a whole series.</summary>
public sealed class GlossaryEntry
{
    public string Source { get; set; } = "";
    public string Target { get; set; } = "";
    public string Note { get; set; } = "";
}

/// <summary>Per-series glossaries, saved so episode 40 calls a character what episode 1 did.</summary>
public sealed class Glossaries
{
    readonly string _dir;
    public Glossaries(string dir) => _dir = dir;

    static string Key(string title, string lang) =>
        Regex.Replace(title.ToLowerInvariant(), @"[^\p{L}\p{N}]+", "-").Trim('-') + "." + lang + ".json";

    public List<GlossaryEntry> Load(string title, string lang)
    {
        try
        {
            var f = Path.Combine(_dir, Key(title, lang));
            return File.Exists(f) ? JsonSerializer.Deserialize<List<GlossaryEntry>>(File.ReadAllText(f)) ?? new() : new();
        }
        catch { return new(); }
    }

    public void Save(string title, string lang, List<GlossaryEntry> entries)
    {
        try
        {
            Directory.CreateDirectory(_dir);
            File.WriteAllText(Path.Combine(_dir, Key(title, lang)), JsonSerializer.Serialize(entries, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch { }
    }
}

/// <summary>What a translation came out like: the new document and how sure the AI is of it. <paramref name="Unanswered"/>:
/// lines the AI gave no answer for (it timed out or stopped), left in the source language.</summary>
public sealed record Translation(SubtitleDoc Doc, double Confidence, int Lines, int Fallbacks, int Unanswered = 0);

/// <summary>
/// Translates subtitles with the built-in model, for people who care about lore: names are never translated
/// (written in the target script, the same way every time), fan terms stay (-san, Hokage, jutsu), Arabic is
/// Modern Standard Arabic. Styling tags are protected; each batch sees the lines before it for context; every
/// batch rates its own confidence, and lines that come back wrong are retried one by one.
/// </summary>
public sealed class Translator
{
    readonly AiClient _ai;
    readonly Glossaries _glossaries;
    readonly Action<string> _log;
    int _unanswered;
    public int BatchSize { get; init; } = 30;
    /// <summary>A part translated alongside others is at least this many batches: short subtitles aren't split.</summary>
    const int MinPartBatches = 4;

    public Translator(AiClient ai, Glossaries glossaries, Action<string> log)
    {
        _ai = ai;
        _glossaries = glossaries;
        _log = log;
    }

    static string LanguageRules(string target, bool anime) => target switch
    {
        Languages.Arabic => "Write Modern Standard Arabic (الفصحى), natural and clear, like professional Arabic subtitles. " +
                            "Write names and invented terms in Arabic script by how they sound, each vowel sound once (Raito = رايتو), " +
                            "the same way every time (use the glossary). " +
                            "When nothing shows whether the speaker or the person spoken to is male or female, use the masculine forms, as Arabic subtitles usually do. " +
                            // As pairs: with the Arabic alone the model wrote "Sensei" as سان.
                            (anime ? "Keep fan terms that viewers know, written the way Arabic fansubs write them: Sensei = سينسي، -san = سان، " +
                                     "-kun = كون، -chan = تشان، Senpai = سينباي، Hokage = هوكاجي، jutsu = جوتسو، chakra = تشاكرا، dattebayo = داتيبايو. " : ""),
        Languages.English => "Write natural, fluent English like professional subtitles. Keep names as they are. " +
                             (anime ? "Keep Japanese honorifics, catchphrases and fan terms (-san, -kun, -senpai, -sama, dattebayo, Hokage, jutsu, Bankai) as fans know them. " : ""),
        _ => "Write natural subtitles. Keep names as they are. ",
    };

    /// <summary>Protected pieces of a line (styling tags, line breaks) as ⟦n⟧ placeholders, and how to put them back.</summary>
    static (string Text, List<string> Pieces) Protect(string text, bool ass)
    {
        var pieces = new List<string>();
        var pattern = ass ? @"\{[^}]*\}|\\N|\\n|\\h" : SubtitleDoc.HtmlTagPattern + @"|\{\\an\d\}|\n";
        var t = Regex.Replace(text, pattern, m =>
        {
            pieces.Add(m.Value);
            return $"⟦{pieces.Count}⟧";
        }, RegexOptions.IgnoreCase);
        return (t, pieces);
    }

    static string? Restore(string translated, List<string> pieces)
    {
        var t = translated;
        for (int i = 0; i < pieces.Count; i++)
        {
            var token = $"⟦{i + 1}⟧";
            if (!t.Contains(token)) return null;
            t = t.Replace(token, pieces[i]);
        }
        return Regex.IsMatch(t, @"⟦\d+⟧") ? null : t;
    }

    /// <summary>
    /// Room for the glossary's answer: its 60 terms, which the 27B writes one field a line (in his run 2,000 tokens ended
    /// it at the 55th, cut off, and the film was translated without one), each with what it is and how a name sounds.
    /// </summary>
    internal const int GlossaryTokens = 6000;

    /// <summary>
    /// The model's own best wording, the same every run: at 0.2 a line could come out right in one run and wrong in the
    /// next (Sky Academy E02's "I never bend my words": أغيّر كلامي, then أحنّط كلماتي, "I embalm my words", at 98%).
    /// </summary>
    internal const double Temperature = 0;

    /// <summary>
    /// An answer that ran away at <see cref="Temperature"/> is asked for once more at this one (what every question used
    /// before, and no answer ran away in four days of his run). On temperature 0 the 27B now and then runs away in a batch's
    /// first line, in about 1 batch of his films in 60: the whole batch written into it and copied into every line after it,
    /// a phrase repeated to the length limit, or its own reasoning about who speaks to whom, in English, as the line.
    /// </summary>
    internal const double RetryTemperature = 0.2;

    /// <summary>The names and special terms of a title, with fixed renderings, from a spread of its lines.</summary>
    async Task<List<GlossaryEntry>> BuildGlossaryAsync(SubtitleDoc doc, string from, string to, string title, bool anime, List<GlossaryEntry> known,
        double temperature, CancellationToken ct)
    {
        var sample = doc.Events.Where(e => !e.IsComment).Select(e => e.Plain).Where(t => t.Length > 3).ToList();
        var step = Math.Max(1, sample.Count / 150);
        var lines = string.Join("\n", sample.Where((_, i) => i % step == 0).Take(150));
        // "note" and "sound" come before "target": what a term is in this story and how a name is said decide how it is
        // written (Blake came out بلوك, "Block").
        var schema = AiClient.Obj(("terms", AiClient.Arr(AiClient.Obj(("source", AiClient.Str()), ("note", AiClient.Str()), ("sound", AiClient.Str()), ("target", AiClient.Str())), 60)));
        var already = string.Join("\n", known.Select(k => $"{k.Source} = {k.Target}"));
        var a = await AiHost.AskAsync(_ai, () => _ai.AskJsonAsync(
            $"You prepare a translation glossary for subtitles of \"{title}\". {LanguageRules(to, anime)}",
            $"Subtitle lines in {Languages.Name(from)}:\n{lines}\n\n" +
            (already.Length > 0 ? $"Already decided (keep these exactly):\n{already}\n\n" : "") +
            $"List the character names, places, groups, titles, jobs and ranks, techniques and other special terms in these lines, with how " +
            $"they must be written in {Languages.Name(to)}. Skip ordinary words. note: what it is in this story (a character, a place, an attack, " +
            $"a job and where it is done…). sound: for a name, how it is said, in plain Latin letters (Jake: jayk, Raito: raito); empty for " +
            $"anything else. target: a name spelled the way it sounds" +
            // With sound asked first, the 27B wrote Irma as يرما ("Yirma"), its first vowel on no alif, in all 10 runs; before, إيرما.
            (to == Languages.Arabic ? " (one that starts with a vowel starts with an alif: Ivan = إيفان, Eric = إريك)" : "") +
            $"; anything else in the word {Languages.Name(to)} viewers know for it in this story.",
            schema, ct, maxTokens: GlossaryTokens, temperature: temperature), ct);
        var terms = a["terms"] as JsonArray ?? new JsonArray();
        var result = known.ToList();
        foreach (var t in terms)
        {
            var s = t?["source"]?.GetValue<string>()?.Trim();
            var g = t?["target"]?.GetValue<string>()?.Trim();
            if (string.IsNullOrEmpty(s) || string.IsNullOrEmpty(g) || result.Any(r => r.Source.Equals(s, StringComparison.OrdinalIgnoreCase))) continue;
            result.Add(new GlossaryEntry { Source = s, Target = g, Note = t?["note"]?.GetValue<string>() ?? "" });
        }
        return result;
    }

    /// <summary>
    /// Translates every text event of <paramref name="doc"/> from <paramref name="from"/> into <paramref name="to"/>.
    /// Drawings and karaoke lines are left as they are. Returns the new document with the source's timings.
    /// <paramref name="known"/>: lines (by their index in <paramref name="doc"/>) already translated by people, given as
    /// context only: they take those words, and only the lines between them are asked.
    /// </summary>
    public async Task<Translation> TranslateAsync(SubtitleDoc doc, string from, string to, string title, bool anime, CancellationToken ct,
        Action<double>? progress = null, IReadOnlyDictionary<int, string>? known = null)
    {
        int unanswered = _unanswered;
        var glossary = _glossaries.Load(title, to);
        try
        {
            // Cut off (it ran away to the length limit): asked again once.
            try { glossary = await BuildGlossaryAsync(doc, from, to, title, anime, glossary, Temperature, ct); }
            catch (JsonException) { glossary = await BuildGlossaryAsync(doc, from, to, title, anime, glossary, RetryTemperature, ct); }
            _glossaries.Save(title, to, glossary);
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { _log("  AI: glossary skipped (" + ex.Message + ")"); }

        var result = doc.Clone();
        var people = known?.ToDictionary(k => result.Events[k.Key], k => k.Value);
        // In time order, so each batch's context is the lines just before it (an ASS file keeps its own order).
        var todo = result.Events.Where(e => !e.IsComment && !(doc.IsAss && SubtitleDoc.IsDrawingOrKaraoke(e)) && e.Plain.Length > 0)
            .OrderBy(e => e.Start).ToList();
        int asked = todo.Count(e => people?.ContainsKey(e) != true);
        // Long subtitles go in a few parts at once while the AI has slots to spare, each part in order with its own
        // earlier lines as context; while other files keep every slot busy, one part keeps the context everywhere. Lines
        // between people's go in one part, so each is asked with the people's lines just before it.
        int allBatches = (todo.Count + BatchSize - 1) / BatchSize;
        int parts = people is not null ? 1 : Math.Clamp(Math.Min(allBatches / MinPartBatches, AiHost.JobSlots.CurrentCount), 1, AiHost.Slots - 1);
        int linesDone = 0;
        var gate = new object();
        var results = await Task.WhenAll(todo.Chunk(Math.Max(1, (allBatches + parts - 1) / parts) * BatchSize).Select(part =>
            TranslatePartAsync(part, doc.IsAss, from, to, title, anime, glossary, people, ct, n =>
            {
                lock (gate) progress?.Invoke(Math.Min(1, (linesDone += n) / (double)Math.Max(1, asked)));
            })));
        var done = results.SelectMany(r => r.Done).ToList();
        int batches = results.Sum(r => r.Batches), fallbacks = results.Sum(r => r.Fallbacks);
        double confidence = batches == 0 ? 1 : results.Sum(r => r.ConfSum) / batches;
        // Lines that came back unchanged (not translated) or in the wrong script lower the confidence.
        double wrong = asked == 0 ? 0 : done.Count(d => LooksUntranslated(d.Src, d.Dst, to)) / (double)asked;
        confidence = Math.Max(0, confidence - wrong);
        return new Translation(result, confidence, asked, fallbacks, _unanswered - unanswered);
    }

    /// <summary>One part of the subtitles, batch after batch, each with the lines just before it as context (people's
    /// lines among them taken as they are).</summary>
    async Task<(List<(string Src, string Dst)> Done, double ConfSum, int Batches, int Fallbacks)> TranslatePartAsync(IReadOnlyList<SubEvent> todo,
        bool ass, string from, string to, string title, bool anime, List<GlossaryEntry> glossary, Dictionary<SubEvent, string>? people,
        CancellationToken ct, Action<int> advanced)
    {
        var done = new List<(string Src, string Dst)>();
        var seen = new List<(string Src, string Dst)>(); // done, and people's lines: the context
        double confSum = 0;
        int batches = 0, fallbacks = 0;
        // Batches of the lines to ask, each people's line a step of its own between them.
        var steps = new List<List<SubEvent>>();
        foreach (var e in todo)
            if (people?.ContainsKey(e) == true) steps.Add(new() { e });
            else if (steps.Count > 0 && people?.ContainsKey(steps[^1][0]) != true && steps[^1].Count < BatchSize) steps[^1].Add(e);
            else steps.Add(new() { e });
        var pending = new Stack<List<SubEvent>>(Enumerable.Reverse(steps));
        while (pending.TryPop(out var batch))
        {
            ct.ThrowIfCancellationRequested();
            if (people is not null && people.TryGetValue(batch[0], out var theirs))
            {
                seen.Add((SubtitleDoc.StripTags(batch[0].Text), SubtitleDoc.StripTags(theirs)));
                batch[0].Text = theirs;
                continue;
            }
            var context = seen.TakeLast(8).ToList();
            var (texts, conf, again) = await TranslateBatchAsync(batch, ass, from, to, title, anime, glossary, context, Temperature, ct);
            if (again)
            {
                var retry = await TranslateBatchAsync(batch, ass, from, to, title, anime, glossary, context, RetryTemperature, ct);
                if (retry.Texts is not null && (texts is null || retry.Texts.Count(t => t is null) < texts.Count(t => t is null)))
                    (texts, conf) = (retry.Texts, retry.Confidence);
                // Cut off twice: its two halves, each with the lines before it, down to one line, before lines go on their
                // own, without the scene or who says what to whom (The Old Guard: 30 short lines ran away at 0 and 0.2).
                if (texts is null && batch.Count > 1)
                {
                    pending.Push(batch.Skip(batch.Count / 2).ToList());
                    pending.Push(batch.Take(batch.Count / 2).ToList());
                    continue;
                }
            }
            for (int i = 0; i < batch.Count; i++)
            {
                var src = batch[i].Text;
                var (protectedText, pieces) = Protect(src, ass);
                var restored = texts is not null && i < texts.Count && texts[i] is { } text ? Restore(text, pieces) : null;
                if (restored is not null && from == Languages.English && to == Languages.Arabic && PastForPresent(protectedText, texts![i]!)
                    && await PresentAgainAsync(protectedText, texts[i]!, title, anime, ct) is { } now && Restore(now, pieces) is { } line)
                {
                    _log($"  AI: a line's \"was not\" for \"is not\" asked again: {SubtitleDoc.StripTags(line).Replace("\n", " ")}");
                    restored = line;
                }
                if (restored is null || ForeignScript(restored, to))
                {
                    // One line on its own, keeping only the tags at its start (a sign's position, say); a line with
                    // letters of another script is asked again with that answer shown.
                    restored = await TranslateOneAsync(src, ass, from, to, title, anime, glossary, ct, restored);
                    fallbacks++;
                }
                batch[i].Text = NoEmptyLines(src, restored, ass);
                done.Add((SubtitleDoc.StripTags(src), SubtitleDoc.StripTags(restored)));
                seen.Add(done[^1]);
            }
            confSum += conf;
            batches++;
            advanced(batch.Count);
        }
        return (done, confSum, batches, fallbacks);
    }

    // A line break the model put first or last is an empty line on screen: it goes, its tags stay (unless the source had one).
    static string NoEmptyLines(string src, string text, bool ass)
    {
        var br = ass ? "\\N" : "\n";
        static bool Empty(string line) => SubtitleDoc.StripTags(line).Trim().Length == 0;
        var srcLines = src.Split(br);
        if (srcLines.Any(Empty)) return text;
        var lines = new List<string>();
        var tags = "";
        foreach (var line in text.Split(br))
            if (Empty(line)) tags += line.Trim();
            else { lines.Add(tags + line); tags = ""; }
        if (lines.Count == 0) return text;
        lines[^1] += tags;
        // Two speakers ("- Hi.\n- Hello.") left on one line: the break goes back before the second one's dash.
        // shortcut: the last " -" is taken as the second speaker's, wrong if their own line has one ("- I was - I was…"); count the source's dashes if it shows up.
        int dash = lines[0].LastIndexOf(" -", StringComparison.Ordinal);
        if (lines.Count == 1 && srcLines.Length == 2 && dash > 0 && srcLines.All(l => SubtitleDoc.StripTags(l).TrimStart().StartsWith('-')))
            return lines[0][..dash] + br + lines[0][(dash + 1)..];
        return string.Join(br, lines);
    }

    // Letters of no script a translation may use (Chinese, Japanese, Korean, Cyrillic…), and Arabic letters touching Latin
    // ones in one word. The 27B wrote 刚才 (Chinese, "just now") inside an Arabic line in all three runs of one film's
    // excerpt, and "بالكوakers" for Quakers in his run. A tatweel (ـ) before a Latin name is allowed, and so are Greek
    // letters and letter-like signs (5 μg, 10 Ω): dropped as strays, they would change what a line says.
    static readonly Regex OtherScript = new(@"[\p{L}-[\u0000-\u024F\u0370-\u03FF\u1E00-\u1FFF\u2100-\u214F\u0600-\u06FF\u0750-\u077F\uFB50-\uFDFF\uFE70-\uFEFF]]");
    static readonly Regex MixedWord = new(@"[\p{IsArabic}-[\P{Lo}]][A-Za-z]|[A-Za-z][\p{IsArabic}-[\P{Lo}]]");

    static readonly Regex MixedWords = new(@"\S*(?:" + MixedWord + @")\S*");
    static readonly Regex OtherScriptRuns = new(OtherScript + "+");
    static readonly Regex ArabicRuns = new(@"[\p{IsArabic}-[\P{L}]]+");

    /// <summary>
    /// A batch line's answer as its translation, or null if it is something else: longer than the line could need (the
    /// whole batch's translation, or the model's reasoning), or for Arabic, the line's English after a dash, three English
    /// words or more the line doesn't have (the model's notes), or the line itself untranslated. American Hustle on
    /// temperature 0: one batch with each line's English after it ("أتقصد سيدني؟ - You mean Sydney?"), another with the
    /// model's notes on who says it ("Speaker: Irving (male)… Correct."), both whole.
    /// </summary>
    internal static string? Fit(string src, string answer, string to)
    {
        if (answer.Length > 3 * src.Length + 40) return null;
        var t = WithoutNotes(answer, to, src);
        if (to != Languages.Arabic) return t;
        var plain = Regex.Replace(t, @"⟦\d+⟧", " ");
        var own = LatinWord.Matches(src).Select(m => m.Value.ToLowerInvariant()).ToList();
        var words = LatinWord.Matches(plain).Select(m => m.Value.ToLowerInvariant()).ToList();
        bool untranslated = own.Count >= 3 && !Regex.IsMatch(plain, @"\p{IsArabic}") && words.SequenceEqual(own);
        return untranslated || EnglishAfterArabic.IsMatch(plain) || words.Count(w => !own.Contains(w)) >= 3 ? null : t;
    }

    static readonly Regex LatinWord = new(@"[A-Za-z][A-Za-z'’]*");
    // Three English words or more behind a dash after Arabic: the line again, not a name (حبات Red Hots, الـFBI, صوت XVC).
    static readonly Regex EnglishAfterArabic = new(@"\p{IsArabic}[^A-Za-z]*\s-\s+[A-Za-z][A-Za-z'’]*(?:[^\p{L}\d]+[A-Za-z][A-Za-z'’]*){2,}");

    // English in brackets in an Arabic line, which Arabic subtitles never have: the line's English again ("انظروا إلى ذلك!
    // (Look at that!)", 30 of The Boy and the Heron's 756 lines on temperature 0, some with the line's break inside), or a
    // note on who says it ("(Carmine?)").
    static readonly Regex LatinNote = new(@"\s*\([^()\p{IsArabic}]*[A-Za-z]{2,}[^()\p{IsArabic}]*\)");

    // The model's other wordings after its answer, in brackets, closed or cut off: "لعنة. (أو: إيش! / يا إلهي! - لكن" for
    // "Shit." (The Old Guard, in a batch asked in halves).
    static readonly Regex Alternatives = new(@"\s*\((?:أو|or)\b[^()]*(?:\)|$)|\s*\([^()]*$", RegexOptions.IgnoreCase);

    /// <summary>
    /// A line without the model's notes: its other wordings in brackets (where the line itself has no bracket), and for
    /// Arabic its English in brackets, if Arabic is left without them.
    /// </summary>
    internal static string WithoutNotes(string text, string to, string src)
    {
        if (src.IndexOfAny(new[] { '(', '（' }) < 0 && Alternatives.IsMatch(text) && Alternatives.Replace(text, "").Trim() is { Length: > 0 } kept) text = kept;
        if (to != Languages.Arabic || !LatinNote.IsMatch(text)) return text;
        var t = LatinNote.Replace(text, "").Trim();
        return Regex.IsMatch(t, @"\p{IsArabic}") ? t : text;
    }

    /// <summary>A line meant to be in <paramref name="to"/> that has letters of another script in it.</summary>
    internal static bool ForeignScript(string text, string to) => ForeignParts(text, to).Count > 0;

    /// <summary>The pieces of a line in another script, as the AI is shown them when asked again.</summary>
    static List<string> ForeignParts(string text, string to)
    {
        var t = SubtitleDoc.StripTags(text);
        var parts = OtherScriptRuns.Matches(t).Select(m => m.Value).ToList();
        parts.AddRange((to == Languages.Arabic ? MixedWords : ArabicRuns).Matches(t).Select(m => m.Value));
        return parts.Distinct().ToList();
    }

    /// <summary>
    /// Still there after two asks: a few stray letters of another script go, the rest of the line being the target's
    /// (刚才, "just now", in a line otherwise Arabic); more than a third, or a word half in Latin, and there is none.
    /// </summary>
    internal static string? WithoutStrays(string line, string to)
    {
        var plain = SubtitleDoc.StripTags(line);
        if (to == Languages.Arabic ? MixedWord.IsMatch(plain) : Regex.IsMatch(plain, @"\p{IsArabic}")) return null;
        int stray = OtherScriptRuns.Matches(plain).Sum(m => m.Length);
        int own = Regex.Matches(plain, to == Languages.Arabic ? @"[\p{IsArabic}-[\P{L}]]" : "[A-Za-z]").Count;
        if (stray == 0 || stray * 3 > own) return null;
        return Regex.Replace(Regex.Replace(OtherScriptRuns.Replace(line, ""), " {2,}", " "), @" +([.,!?،؟…])", "$1").Trim();
    }

    // "Was not" (لم يكن، لم تكن، لم أكن…), not before ل: لم تكن لتذهب ("she wouldn't have gone"), لم يكن لديها ("she had no").
    static readonly Regex PastBe = new(@"(?<!\p{L})[وف]?لم\s+[يتأن]ك(?:ن|ونوا|وني|ونا)(?!\p{L})(?!\s+ل)");
    // "isn't", "aren't", "I'm not", "you're not", "it's not" (not "let's not").
    static readonly Regex PresentNotBe = new(@"(?i)\b(?:is|are|am)\s+not\b|\b(?:isn|aren|ain)['’]?t\b|\b(?!let['’]s\b)\w+['’](?:m|re|s)\s+not\b");
    // A past or a condition in the line, where the Arabic past is right: "What if you're not on that list?" (ماذا لو لم تكوني).
    static readonly Regex PastOrIf = new(@"(?i)\b(?:was|were|wasn['’]?t|weren['’]?t|been|had|hadn['’]?t|did|didn['’]?t|used\s+to|ago|yesterday|if|unless|wish)\b");

    static string NoMarks(string arabic) => Regex.Replace(arabic, @"[ً-ْٰـ]", "");

    /// <summary>
    /// An Arabic line that says "was not" for an English "is not": Sky Academy's "Your chakra wings aren't ready yet." came
    /// out لم تكن جاهزة ("weren't ready") in E01 and E02, on temperature 0 every time. None of 14,911 batch lines the 27B
    /// wrote for five of his films is one (443 with an English "isn't" or "aren't").
    /// </summary>
    internal static bool PastForPresent(string src, string arabic) =>
        PresentNotBe.IsMatch(src) && !PastOrIf.IsMatch(src) && PastBe.IsMatch(NoMarks(arabic));

    /// <summary>
    /// Such a line asked again with its "was not" shown; null if the answer still has it, isn't the line's translation, or
    /// doesn't come (the batch's line stays).
    /// </summary>
    async Task<string?> PresentAgainAsync(string src, string answer, string title, bool anime, CancellationToken ct)
    {
        try
        {
            var a = await AiHost.AskAsync(_ai, () => _ai.AskJsonAsync(
                $"Professional subtitle translator for \"{title}\", English to Arabic. {LanguageRules(Languages.Arabic, anime)}",
                $"English: {src}\nArabic: {answer}\n\"{PastBe.Match(NoMarks(answer)).Value.Trim()}\" in it is the past (was not, were not), " +
                $"but the English says \"{PresentNotBe.Match(src).Value}\", now. Write the Arabic again with the present " +
                "(ليس، ليست، لست، لسنا، لستم، ليسوا) and the rest as it is; keep every ⟦number⟧ placeholder exactly.",
                AiClient.Obj(("text", AiClient.Str())), ct, maxTokens: 400, temperature: Temperature), ct);
            var t = Fit(src, a["text"]?.GetValue<string>() ?? "", Languages.Arabic);
            return string.IsNullOrWhiteSpace(t) || PastBe.IsMatch(NoMarks(t)) || ForeignScript(t, Languages.Arabic) ? null : t;
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { return null; }
    }

    static bool LooksUntranslated(string src, string dst, string to)
    {
        if (dst.Trim().Length == 0) return src.Trim().Length > 0;
        if (ForeignScript(dst, to)) return true;
        if (to == Languages.Arabic) return !Cleaner.IsRtl(dst) && Regex.IsMatch(dst, @"\p{L}{3,}");
        return src.Split(' ').Length >= 4 && src.Equals(dst, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// One batch at <paramref name="temperature"/>: its lines' answers in order, null for a line whose answer ran away
    /// (<see cref="Fit"/>); no list if the answer was cut off, didn't fit, or never came. Again: worth asking once more (it
    /// ran away; an AI that gave no answer, timed out or stopped, isn't asked the whole batch again).
    /// </summary>
    async Task<(List<string?>? Texts, double Confidence, bool Again)> TranslateBatchAsync(List<SubEvent> batch, bool ass, string from, string to, string title,
        bool anime, List<GlossaryEntry> glossary, List<(string Src, string Dst)> context, double temperature, CancellationToken ct)
    {
        var protectedTexts = batch.Select(e => Protect(e.Text, ass).Text).ToList();
        var numbered = protectedTexts.Select((t, i) => $"{i + 1}. {t}").ToList();
        var words = string.Join(" ", batch.Select(e => e.Plain));
        var relevant = glossary.Where(g => words.Contains(g.Source, StringComparison.OrdinalIgnoreCase)).Take(40).ToList();
        // Arabic says "I" and "you" as a man or as a woman: each line first says who says it and to whom, as the lines show
        // it. Left to itself the 27B wrote تفضلي and أعطيني ("come on", "give it to me", to a woman) all through a scene of
        // men, in every run of one film; asked only to whom, it took a man talked about for the one talked to (يا لك من غبي,
        // "what an idiot you are", for "What an asshole." about Daniel, gone).
        bool gendered = to == Languages.Arabic;
        var line = gendered
            ? AiClient.Obj(("n", AiClient.Num(1, batch.Count)), ("from", AiClient.Str()), ("to", AiClient.Str()), ("text", AiClient.Str()))
            : AiClient.Obj(("n", AiClient.Num(1, batch.Count)), ("text", AiClient.Str()));
        var schema = AiClient.Obj(("lines", AiClient.Arr(line, batch.Count, batch.Count)), ("confidence", AiClient.Num(0, 1)));
        var system = $"You are a professional subtitle translator for \"{title}\", translating {Languages.Name(from)} into {Languages.Name(to)}. " +
                     LanguageRules(to, anime) +
                     "Keep the meaning, tone, jokes and lore exact; keep lines short enough to read. Keep every ⟦number⟧ placeholder exactly, in a sensible place. " +
                     "Translate each numbered line on its own (same count, same order). " +
                     (gendered ? "from and to: who says the line and who it is said to (not someone it only talks about), as this line and the " +
                                 "lines just before it show them (a name, he or she, a word for a man or a woman), each with man, woman or " +
                                 "group; \"unknown\" when they don't show it. Use the feminine for the one speaking or the one spoken to only " +
                                 "when from or to is a woman (or women) those lines show; otherwise the masculine. " : "") +
                     "confidence: 0 to 1, how sure you are the translation is accurate.";
        var user = (relevant.Count > 0 ? "Glossary (always use):\n" + string.Join("\n", relevant.Select(g => $"{g.Source} = {g.Target}")) + "\n\n" : "") +
                   (context.Count > 0 ? "Earlier lines, for context:\n" + string.Join("\n", context.Select(c => $"{c.Src} => {c.Dst}")) + "\n\n" : "") +
                   "Translate:\n" + string.Join("\n", numbered);
        try
        {
            // Who says each line and to whom takes about 20 tokens more a line ("from": "unknown", "to": "Detective Getweiler, a man").
            int room = 120 + batch.Sum(e => e.Text.Length) * 4 + (gendered ? batch.Count * 45 : 0);
            var a = await AiHost.AskAsync(_ai, () => _ai.AskJsonAsync(system, user, schema, ct, maxTokens: Math.Min(8000, room), temperature: temperature), ct);
            var lines = (a["lines"] as JsonArray)?.Select(l => (N: (int)(l?["n"]?.GetValue<double>() ?? 0), T: l?["text"]?.GetValue<string>() ?? "")).ToList();
            double conf = a["confidence"]?.GetValue<double>() ?? 0.5;
            if (lines is null || lines.Count != batch.Count) return (null, conf * 0.8, true);
            var answers = lines.OrderBy(l => l.N).Select(l => l.T).ToList();
            var texts = answers.Select((t, i) => Fit(protectedTexts[i], t, to)).ToList();
            if (texts.IndexOf(null) is var k and >= 0)
                _log($"  AI: {texts.Count(t => t is null)} line(s) of a translation batch came back as something else (line {k + 1}: " +
                     $"{answers[k].Length} characters for {protectedTexts[k].Length}: \"{answers[k][..Math.Min(60, answers[k].Length)]}\"), " +
                     (temperature == Temperature ? "asking again" : "those lines one by one"));
            return (texts, conf, texts.Contains(null));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            bool again = ex is JsonException; // cut off at the length limit
            _log("  AI: a translation batch failed (" + ex.Message + "), " + (again && temperature == Temperature ? "asking again" :
                again && batch.Count > 1 ? "asking in two halves" : "translating line by line"));
            return (null, 0.5, again);
        }
    }

    /// <summary>
    /// One line on its own. An answer with letters of another script (<paramref name="wrong"/>, or its own) is asked
    /// once more with that answer and its wrong pieces shown; still wrong, a few stray letters go (<see cref="WithoutStrays"/>),
    /// or the line stays as it was, visible to the confidence check.
    /// </summary>
    async Task<string> TranslateOneAsync(string text, bool ass, string from, string to, string title, bool anime, List<GlossaryEntry> glossary,
        CancellationToken ct, string? wrong = null)
    {
        var lead = Regex.Match(text, ass ? @"^(\{[^}]*\})*" : @"^(\{\\an\d\})?").Value;
        var plain = SubtitleDoc.StripTags(text[lead.Length..]);
        var br = ass ? "\\N" : "\n";
        var relevant = glossary.Where(g => plain.Contains(g.Source, StringComparison.OrdinalIgnoreCase)).Take(20).ToList();
        for (int ask = 0; ask < 2; ask++)
        {
            try
            {
                var system = $"Professional subtitle translator for \"{title}\", {Languages.Name(from)} to {Languages.Name(to)}. {LanguageRules(to, anime)}";
                var user = (relevant.Count > 0 ? "Glossary: " + string.Join("; ", relevant.Select(g => $"{g.Source} = {g.Target}")) + "\n" : "") +
                    "Translate this subtitle (lines separated by | ):\n" + plain.Replace("\n", " | ") +
                    (wrong is null ? "" : $"\n\nAn earlier answer was: {SubtitleDoc.StripTags(wrong).Replace("\n", " | ")}\n" +
                        string.Join(", ", ForeignParts(wrong, to).Select(p => $"\"{p}\"")) + $" in it is not {Languages.Name(to)}. " +
                        $"Write the whole line again in {Languages.Name(to)} only, with {Languages.Name(to)} words in place of those" +
                        (to == Languages.Arabic ? ", names in Arabic letters too." : "."));
                Task<JsonObject> Ask(double temperature) => AiHost.AskAsync(_ai, () => _ai.AskJsonAsync(system, user,
                    AiClient.Obj(("text", AiClient.Str())), ct, maxTokens: 400, temperature: temperature), ct);
                JsonObject a;
                try { a = await Ask(Temperature); }
                catch (JsonException) { a = await Ask(RetryTemperature); } // ran away to the length limit
                var t = WithoutNotes(a["text"]?.GetValue<string>() ?? plain, to, plain);
                var line = lead + string.Join(br, t.Split('|').Select(x => x.Trim()).Where(x => x.Length > 0));
                if (!ForeignScript(line, to)) return line;
                wrong = line;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Interlocked.Increment(ref _unanswered);
                return text; // untranslated, and the translation isn't trusted (Translation.Unanswered)
            }
        }
        if (WithoutStrays(wrong!, to) is { } kept)
        {
            _log($"  AI: letters of another script left out of a line: {SubtitleDoc.StripTags(wrong!).Replace("\n", " ")}");
            return kept;
        }
        return text;
    }

    /// <summary>What the AI said of a pair of people's Arabic and the English it translates.</summary>
    public const string Ok = "ok", Wrong = "wrong", Machine = "machine";

    /// <summary>
    /// People's Arabic lines (a subtitle file Bazarr downloaded) checked against the English they're timed with, in batches:
    /// <see cref="Ok"/>, <see cref="Wrong"/> (another line or meaning, or what matters left out) or <see cref="Machine"/>
    /// (word for word, unnatural). Null if a batch got no answer that fits: nothing is judged on a part.
    /// </summary>
    public async Task<List<string>?> ReviewAsync(IReadOnlyList<(string En, string Ar)> pairs, string title, CancellationToken ct)
    {
        var verdicts = new string[pairs.Count];
        int failed = 0;
        await Parallel.ForEachAsync(Enumerable.Range(0, (pairs.Count + BatchSize - 1) / BatchSize),
            new ParallelOptions { MaxDegreeOfParallelism = AiHost.Slots - 1, CancellationToken = ct }, async (b, token) =>
            {
                var batch = pairs.Skip(b * BatchSize).Take(BatchSize).ToList();
                var (got, again) = await ReviewBatchAsync(batch, title, Temperature, token);
                if (got is null && again) (got, _) = await ReviewBatchAsync(batch, title, RetryTemperature, token);
                if (got is null) Interlocked.Increment(ref failed);
                else got.CopyTo(verdicts, b * BatchSize);
            });
        return failed > 0 ? null : verdicts.ToList();
    }

    async Task<(List<string>? Verdicts, bool Again)> ReviewBatchAsync(List<(string En, string Ar)> batch, string title, double temperature, CancellationToken ct)
    {
        static string Flat(string s) => SubtitleDoc.StripTags(s).Replace("\n", " / ");
        var schema = AiClient.Obj(("pairs", AiClient.Arr(AiClient.Obj(("n", AiClient.Num(1, batch.Count)), ("verdict", AiClient.Enum(Ok, Wrong, Machine))),
            batch.Count, batch.Count)));
        try
        {
            var a = await AiHost.AskAsync(_ai, () => _ai.AskJsonAsync(
                $"You check Arabic subtitles that people wrote for \"{title}\" against the English lines they are timed with.",
                "For each numbered pair, say whether the Arabic says what the English says. ok: it does, in its own words too (a line split or joined differently counts). " +
                "wrong: it says something else (another line, another meaning, or it leaves out what matters). machine: a word-for-word " +
                "machine translation, unnatural Arabic.\n\n" + string.Join("\n", batch.Select((p, i) => $"{i + 1}. EN: {Flat(p.En)}\n   AR: {Flat(p.Ar)}")),
                schema, ct, maxTokens: 60 + 20 * batch.Count, temperature: temperature), ct);
            var list = (a["pairs"] as JsonArray)?.Select(x => (N: (int)(x?["n"]?.GetValue<double>() ?? 0), V: x?["verdict"]?.GetValue<string>() ?? "")).ToList();
            if (list is null || list.Select(x => x.N).Distinct().Count() != batch.Count || list.Any(x => x.N < 1 || x.N > batch.Count)) return (null, true);
            return (list.OrderBy(x => x.N).Select(x => x.V is Wrong or Machine ? x.V : Ok).ToList(), false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _log("  AI: an Arabic check failed (" + ex.Message + ")");
            return (null, ex is JsonException); // cut off at the length limit; an AI that gave no answer isn't asked again
        }
    }
}
