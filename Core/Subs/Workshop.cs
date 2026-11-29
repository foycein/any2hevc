using System.Security.Cryptography;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Any2Hevc.Ai;

namespace Any2Hevc.Subs;

/// <summary>One subtitle track of the output: copied from the source (by index), or a file made here. A copied track can be
/// moved by <paramref name="Offset"/> seconds as a whole (picture subtitles early or late against the speech), by a reader
/// of its own.</summary>
public sealed record SubOut(int? SourceIndex, string? File, string Language, SubtitleRole Role, bool Default, string Title,
    bool ToSrt, bool HearingImpaired, double Offset = 0)
{
    public static SubOut From(SubtitlePlan p) => new(p.Index, null, p.Language, p.Role, p.Default, p.Title, p.ToSrt, p.HearingImpaired);
}

/// <summary>What the workshop decided for one file.</summary>
public sealed class SubtitleResult
{
    public List<SubOut> Tracks { get; } = new();
    /// <summary>Wanted languages still missing (or only in a translation the AI wasn't confident about).</summary>
    public List<string> Missing { get; } = new();
    /// <summary>Every wanted language there, trusted, and checked against the speech (in sync, or fixed).</summary>
    public bool Complete { get; set; }
    /// <summary>Why not complete (not sure, no source, can't tell), for the needs-you line.</summary>
    public string? Note { get; set; }
    /// <summary>Subtitle files next to the original that went into the result or were judged not needed.</summary>
    public List<Sidecar> Sidecars { get; } = new();
}

/// <summary>Everything the workshop may use; the AI parts are null while the AI isn't ready.</summary>
public sealed class SubtitleTools
{
    public AiClient? Ai { get; init; }
    public Glossaries? Glossaries { get; init; }
    public OpenSubtitles? Online { get; init; }
    public Speech? Speech { get; init; }
    public bool Nvidia { get; init; }
    /// <summary>Make subtitles from the audio when a file has none in any language (last resort).</summary>
    public bool AllowSpeech { get; init; } = true;
    public CleanOptions Clean { get; init; } = new();
}

/// <summary>
/// Makes each file's subtitles right: every kept English/Arabic track cleaned (ads, broken encodings, hearing-impaired
/// tags, readability, right-to-left), picture subtitles turned into text, and missing languages filled in this order:
/// official human-made subtitles that match the file exactly, then a lore-aware translation by the built-in AI from
/// the best subtitle in the file, and only as a last resort the AI listening to the audio. Styled anime subtitles
/// stay styled. Sources are dropped only once every wanted language is there and trusted. With speech to listen to (the
/// sweep, and new files with "AI for new files"), every track is also checked against what's said, the subtitle files next
/// to the video are used, and the file counts as complete only once all of it is trusted and checked.
/// </summary>
public sealed class Workshop
{
    readonly SubtitleTools _t;
    readonly IReadOnlyList<string> _wanted;
    readonly Action<string> _log;
    readonly Action<string, double> _progress;
    readonly Action<string> _insight;

    /// <summary>Below this the AI's translation is not trusted on its own: the source subtitle stays beside it.</summary>
    public const double TrustedConfidence = 0.75;

    public Workshop(SubtitleTools tools, IReadOnlyList<string> wanted, Action<string> log, Action<string, double> progress, Action<string> insight)
    {
        _t = tools;
        _wanted = wanted.Select(Languages.Normalize).Where(l => l != Languages.Undetermined).Distinct().ToList();
        _log = log;
        _progress = progress;
        _insight = insight;
    }

    /// <summary>A readable title for the AI and the glossary: the movie or series folder.</summary>
    public static string TitleOf(Job job)
    {
        var dir = new DirectoryInfo(Path.GetDirectoryName(job.Path)!);
        if (Regex.IsMatch(dir.Name, @"^(season|series|s)\s*\d+$|^specials$", RegexOptions.IgnoreCase) && dir.Parent is { } p) dir = p;
        var name = Tools.IsUnder(job.Path, job.Root) && !Path.TrimEndingDirectorySeparator(dir.FullName).Equals(Path.TrimEndingDirectorySeparator(job.Root), StringComparison.OrdinalIgnoreCase)
            ? dir.Name : Path.GetFileNameWithoutExtension(job.Path);
        return Regex.Replace(name, @"[._]", " ").Trim();
    }

    // Japanese-made counts: the AI's own look at the video only comes after the subtitles.
    static bool IsAnime(Job job) =>
        job.Path.Contains("anime", StringComparison.OrdinalIgnoreCase) || job.Content?.Contains("anime", StringComparison.OrdinalIgnoreCase) == true ||
        Languages.Normalize(job.OriginalLanguage) == "jpn" || job.Media?.Audio.Any(a => Languages.Normalize(a.Lang) == "jpn") == true;

    /// <summary>A subtitle file next to a video that it takes: a full track in a wanted language. Forced ones, and files
    /// without a language in their name, stay as they are.</summary>
    public static bool Takes(Sidecar s, IEnumerable<string> wanted) => !s.Forced && wanted.Any(w => Languages.Same(w, s.Language));

    public Task<SubtitleResult> PrepareAsync(Job job, TrackPlan plan, string work, CancellationToken ct) =>
        _t.Speech is null ? AsBeforeAsync(job, plan, work, ct) : ListenAsync(job, plan, work, ct);

    /// <summary>Without speech to listen to (the backlog's conversions): cleaned, read and filled, nothing checked, never complete.</summary>
    async Task<SubtitleResult> AsBeforeAsync(Job job, TrackPlan plan, string work, CancellationToken ct)
    {
        var m = job.Media!;
        var result = new SubtitleResult();
        var tracks = plan.Subtitles.Select(SubOut.From).ToList();
        var docs = new Dictionary<string, SubtitleDoc>(); // the best text doc we have per language, for translating from
        var title = TitleOf(job);
        bool anime = IsAnime(job);
        Directory.CreateDirectory(work);

        // 1. Wanted-language tracks already in the file: cleaned, and picture subtitles read into text. A file this app
        // converted before had its text tracks cleaned then; sounds and labels left in them are kept on purpose (an Arabic
        // sign made from ASS). Picture subtitles read only now were never cleaned: they get the full clean.
        var opts = m.EncodedByUs && m.RulesVersion >= 2 ? _t.Clean with { RemoveHearingImpaired = false } : _t.Clean;
        for (int i = 0; i < tracks.Count; i++)
        {
            var tr = tracks[i];
            if (tr.SourceIndex is not int idx || !_wanted.Contains(tr.Language)) continue;
            var src = m.Subtitles.First(s => s.Index == idx);
            SubtitleDoc? doc = null;
            if (!src.IsBitmap) doc = await ExtractTextAsync(job.Source, idx, src.IsStyled, work, ct);
            // Arabic pictures stay pictures: the AI misread the letters' dots in about a third of a real Blu-ray's lines
            // ("ثملين" as "تمدين"), and its text would replace the official translation for good.
            else if (Readable(src) && _t.Ai is not null && tr.Language != Languages.Arabic)
            {
                _progress($"Reading the {Languages.Name(tr.Language)} picture subtitles…", -1);
                doc = await OcrAsync(job.Source, src, tr.Language, work, ct);
                if (doc is not null) _insight($"Picture subtitles ({Languages.Name(tr.Language)}) turned into text");
            }
            if (doc is null) continue;
            var clean = Cleaner.Clean(doc, src.IsBitmap ? _t.Clean : opts);
            if (tr.Role == SubtitleRole.Full) docs.TryAdd(tr.Language, clean);
            if (src.IsBitmap || Changed(doc, clean))
            {
                var file = Save(clean, work, $"{tr.Language}-{i}");
                tracks[i] = tr with { SourceIndex = null, File = file, ToSrt = false };
                if (!src.IsBitmap) _log($"  {Languages.Name(tr.Language)} subtitles cleaned ({doc.Events.Count - clean.Events.Count} lines removed)");
            }
        }

        // 2. Missing languages, in the order the user listed them (English first, so Arabic can come from it).
        foreach (var lang in _wanted)
        {
            if (tracks.Any(t => t.Language == lang && t.Role == SubtitleRole.Full)) continue;
            ct.ThrowIfCancellationRequested();
            SubtitleDoc? made = null;
            string how = "";

            // a. Official, human-made, for this exact file.
            if (await DownloadAsync(job, lang, work, ct) is { } online)
            {
                made = online;
                how = "official (OpenSubtitles, exact match)";
            }

            // b. Translated by the AI from the best subtitle there is.
            if (made is null && _t.Ai is not null && _t.Glossaries is not null)
            {
                var (from, source) = await BestSourceAsync(job, lang, docs, tracks, work, ct);
                if (source is null && lang == Languages.English && _t.AllowSpeech && _t.Speech is not null)
                {
                    // c. Last resort: nothing to translate from at all. Listen to the original audio.
                    var audio = plan.Audio.FirstOrDefault();
                    if (audio is not null)
                    {
                        _progress("No subtitles at all: the AI is listening to the audio (last resort)…", -1);
                        // Nothing said: an empty transcript in no language is nothing to translate.
                        if (await _t.Speech.TranscribeAsync(job.Source, audio.Index, audio.Language, work, _t.Nvidia, ct) is { Doc.Events.Count: > 0 } heard)
                        {
                            Shift(heard.Doc, m.StartTime);
                            how = "from the audio (speech-to-text, last resort)";
                            if (heard.Language == Languages.English) made = Cleaner.Clean(heard.Doc, _t.Clean);
                            else (from, source) = (heard.Language, Cleaner.Clean(heard.Doc, new CleanOptions { FixRtl = false, Readability = false,
                                RemoveHearingImpaired = _t.Clean.RemoveHearingImpaired })); // in its own language: cleaned like any source, then translated
                        }
                    }
                }
                if (made is null && source is not null)
                {
                    _progress($"Translating {Languages.Name(from)} subtitles to {Languages.Name(lang)}…", 0);
                    var tr = new Translator(_t.Ai, _t.Glossaries, _log);
                    var res = await tr.TranslateAsync(source, from, lang, title, anime, ct,
                        f => _progress($"Translating {Languages.Name(from)} subtitles to {Languages.Name(lang)}…", f));
                    LogTranslation(res, from, lang);
                    // A line the AI never answered is a hole in the track (Kinds of Kindness got a 30-line scene in English, at
                    // 93%, while the AI timed out): not trusted, so the source stays until a later try.
                    if (res.Confidence >= TrustedConfidence && res.Unanswered == 0)
                    {
                        // Arabic as SRT: renders correctly on every device; signs go to the top. No hearing-impaired pass:
                        // the source had its own, and a ( ) in the AI's words is a title or a name ("(العراب) فيلم رائع."),
                        // or a sign's words that ASS keeps in brackets.
                        var doc = lang == Languages.Arabic && res.Doc.IsAss ? SubtitleDoc.Parse(res.Doc.ToSrt()) : res.Doc;
                        made = Cleaner.Clean(doc, _t.Clean with { RemoveHearingImpaired = false });
                        how += (how.Length > 0 ? ", " : "") + $"translated by the AI from {Languages.Name(from)} ({res.Confidence:P0} sure)";
                    }
                    else
                    {
                        _log($"  not confident enough in the {Languages.Name(lang)} translation: keeping the {Languages.Name(from)} subtitles until a better one exists");
                        result.Missing.Add(lang);
                        continue;
                    }
                }
            }

            if (made is null || made.Events.Count == 0)
            {
                result.Missing.Add(lang);
                continue;
            }
            docs[lang] = made;
            var path = Save(made, work, $"made-{lang}");
            var name = Languages.Name(lang) + (how.StartsWith("from the audio") ? " (from audio)" : "");
            tracks.Add(new SubOut(null, path, lang, SubtitleRole.Full, false, name, false, false));
            _log($"  {Languages.Name(lang)} subtitles: {how}");
            _insight($"{Languages.Name(lang)} subtitles {how}");
        }

        // 3. Once every wanted language is there and trusted, the other languages go.
        if (result.Missing.Count == 0) tracks.RemoveAll(t => t.Role == SubtitleRole.Source);
        // English (the first wanted language) full track on by default; nothing else.
        var first = tracks.FirstOrDefault(t => t.Language == _wanted.FirstOrDefault() && t.Role == SubtitleRole.Full);
        tracks = tracks.Select(t => t with { Default = ReferenceEquals(t, first) }).ToList();
        result.Tracks.AddRange(tracks.OrderBy(t => Order(t)));
        return result;
    }

    /// <summary>
    /// With speech to listen to: each wanted language's text from the file's own track, a subtitle file next to the video
    /// (Bazarr's), an exact download, the AI's translation or, last, what's said; whichever goes in is checked against the
    /// original language's speech (a language other than English against the checked English) and retimed into a made file
    /// when it's off. Copied tracks in sync stay byte for byte. Complete only when every wanted language is trusted and checked;
    /// only then do the other languages go.
    /// </summary>
    async Task<SubtitleResult> ListenAsync(Job job, TrackPlan plan, string work, CancellationToken ct)
    {
        var m = job.Media!;
        var result = new SubtitleResult();
        var tracks = plan.Subtitles.Select(SubOut.From).ToList();
        var title = TitleOf(job);
        bool anime = IsAnime(job);
        Directory.CreateDirectory(work);
        var opts = m.EncodedByUs && m.RulesVersion >= 2 ? _t.Clean with { RemoveHearingImpaired = false } : _t.Clean;
        var notes = new List<string>();                   // why it isn't complete, the first for the needs-you line
        var docs = new Dictionary<string, SubtitleDoc>(); // the text each language has (what goes in, or to translate from)
        var checks = new Dictionary<string, ListenVerdict>(); // that text against the speech
        var good = new HashSet<string>();                 // trusted and checked
        bool waits = false;                               // a subtitle file next to it waits for a later try
        bool Bitmap(SubOut t) => t.SourceIndex is int i && m.Subtitles.First(s => s.Index == i).IsBitmap;
        bool Checked(string lang) => checks.TryGetValue(lang, out var v) && v is ListenVerdict.InSync or ListenVerdict.Fixed;

        // When people speak, on the original language's audio (the first track may be a dub): voice detection, on the CPU.
        var original = Languages.Normalize(job.OriginalLanguage);
        var audio = plan.Audio.FirstOrDefault(a => Languages.Same(a.Language, original)) ?? plan.Audio.FirstOrDefault();
        SpeechMap? speech = null;
        if (audio is null) notes.Add("no audio to check the subtitles against");
        else
        {
            _progress("Listening for speech…", -1);
            speech = await _t.Speech!.DetectAsync(job.Source, audio.Index, work, ct);
            if (speech is null) notes.Add("couldn't listen to the speech");
        }

        // What's said, written down by whisper: only once it's needed (lines to fill or take out, or nothing else at all).
        SubtitleDoc? heard = null;
        string heardIn = Languages.Undetermined;
        bool listened = false;
        async Task<SubtitleDoc?> HeardAsync()
        {
            if (listened || audio is null || !_t.AllowSpeech) return heard;
            listened = true;
            _progress("Writing down what's said…", -1);
            if (await _t.Speech!.TranscribeAsync(job.Source, audio.Index, audio.Language, work, _t.Nvidia, ct) is { Doc.Events.Count: > 0 } h)
            {
                Shift(h.Doc, m.StartTime);
                (heard, heardIn) = (h.Doc, h.Language);
            }
            return heard;
        }

        // The English that goes in is the AI's or whisper's (by its title's mark): people's lines are never judged by it.
        bool MachineEnglish() => tracks.Any(t => t.Language == Languages.English && t.Role == SubtitleRole.Full && TrackPlanner.IsMachine(t.Title));
        var heardInto = new List<Span>(); // where a subtitle file's English was filled from what's said
        // An English line the AI or whisper wrote: all of a track titled so, else those filled from what's said (in its holes).
        bool MachineLine(SubEvent e) => MachineEnglish() || heardInto.Any(s => s.Start <= (e.Start + e.End).TotalSeconds / 2 && (e.Start + e.End).TotalSeconds / 2 <= s.End);
        // A track against the speech; another language against the English once that's checked and people's (a subtitle lines
        // up with another far more steadily than with speech; whisper's padded times or a translation's would move people's
        // lines), and against the speech when that can't tell.
        ListenResult Judge(SubtitleDoc doc, string lang)
        {
            if (speech is null) return Unheard(doc);
            var reference = lang != Languages.English && Checked(Languages.English) && !MachineEnglish() ? docs.GetValueOrDefault(Languages.English) : null;
            var r = Listen.Check(doc, speech, reference);
            return reference is not null && r.Verdict == ListenVerdict.CantTell ? Listen.Check(doc, speech) : r;
        }
        void Settle(string lang, ListenResult r)
        {
            checks[lang] = r.Verdict;
            if (Usable(r)) good.Add(lang);
            else if (speech is not null) // couldn't listen: said once already
                notes.Add(r.Verdict == ListenVerdict.WrongEpisode ? $"the {Languages.Name(lang)} subtitles don't match the speech"
                    : $"can't tell whether the {Languages.Name(lang)} subtitles match the speech");
        }
        // The better text goes in where the file's own was (that one's dropped), or beside the rest.
        void Put(string lang, SubtitleDoc doc, string name, bool hi, Dictionary<string, (int At, SubtitleDoc Raw, SubtitleDoc Clean, bool Read)> own)
        {
            var t = new SubOut(null, Save(doc, work, $"made-{lang}"), lang, SubtitleRole.Full, false, name, false, hi);
            if (own.TryGetValue(lang, out var o)) tracks[o.At] = t; else tracks.Add(t);
            docs[lang] = doc;
        }
        void Said(string lang, string how)
        {
            _log($"  {Languages.Name(lang)} subtitles: {how}");
            _insight($"{Languages.Name(lang)} subtitles {how}");
        }

        // 1. The file's own tracks in the wanted languages, read (English pictures too) and cleaned as before. Forced tracks
        // are only cleaned: a few signs can't be lined up with speech, and they never hold a file back.
        var own = new Dictionary<string, (int At, SubtitleDoc Raw, SubtitleDoc Clean, bool Read)>();
        var unread = new Dictionary<string, int>(); // full tracks kept as they are: pictures, or a text that couldn't be read
        for (int i = 0; i < tracks.Count; i++)
        {
            var tr = tracks[i];
            if (tr.SourceIndex is not int idx || !_wanted.Contains(tr.Language) || tr.Role == SubtitleRole.Source) continue;
            var src = m.Subtitles.First(s => s.Index == idx);
            SubtitleDoc? doc = null;
            if (!src.IsBitmap) doc = await ExtractTextAsync(job.Source, idx, src.IsStyled, work, ct);
            // Arabic pictures stay pictures (the AI misreads Arabic letters): a text Arabic goes beside them.
            else if (Readable(src) && _t.Ai is not null && tr.Language != Languages.Arabic)
            {
                _progress($"Reading the {Languages.Name(tr.Language)} picture subtitles…", -1);
                doc = await OcrAsync(job.Source, src, tr.Language, work, ct);
                if (doc is not null) _insight($"Picture subtitles ({Languages.Name(tr.Language)}) turned into text");
            }
            if (doc is null)
            {
                if (tr.Role == SubtitleRole.Full) unread.TryAdd(tr.Language, i);
                continue;
            }
            var clean = Cleaner.Clean(doc, src.IsBitmap ? _t.Clean : opts);
            if (tr.Role == SubtitleRole.Full && !own.ContainsKey(tr.Language))
            {
                own[tr.Language] = (i, doc, clean, src.IsBitmap);
                docs[tr.Language] = clean;
            }
            else if (src.IsBitmap || Changed(doc, clean)) tracks[i] = tr with { SourceIndex = null, File = Save(clean, work, $"{tr.Language}-{i}"), ToSrt = false };
        }
        var nearby = Library.Sidecars(job.Path).Where(s => Takes(s, _wanted)).ToList();

        // The exact download (OpenSubtitles, by the original's hash), in only once it checks: then in the file's own track's place,
        // as a better subtitle file is. Without the speech nothing could check it (and each download counts against the account).
        async Task<bool> ExactAsync(string lang)
        {
            if (speech is null || await DownloadAsync(job, lang, work, ct) is not { Events.Count: > 0 } got) return false;
            var r = Judge(got, lang);
            _log($"  {Languages.Name(lang)} subtitles from OpenSubtitles: {r.Summary}");
            if (!Usable(r)) return false;
            Put(lang, r.Verdict == ListenVerdict.Fixed ? r.Doc : got, Languages.Name(lang), false, own);
            Said(lang, "official (OpenSubtitles, exact match)");
            Settle(lang, r);
            return true;
        }

        // 2. Each wanted language in turn: English first, so the Arabic is lined up with it and made from it.
        foreach (var lang in _wanted)
        {
            ct.ThrowIfCancellationRequested();
            var name = Languages.Name(lang);
            bool arabic = lang == Languages.Arabic;
            if (unread.TryGetValue(lang, out var u) && !(arabic && Bitmap(tracks[u])))
            {
                // Kept as they are (read once the AI can): a subtitle file next to it waits for them.
                notes.Add(Bitmap(tracks[u]) ? $"the {name} subtitles are pictures that couldn't be read" : $"the {name} subtitles couldn't be read");
                continue;
            }

            // a. The file's own track and the subtitle files next to it, each checked against the speech.
            var cands = new List<Cand>();
            if (own.TryGetValue(lang, out var mine))
            {
                _progress($"Checking the {name} subtitles against the speech…", -1);
                cands.Add(new Cand(mine.Clean, Judge(mine.Clean, lang), null, TrackPlanner.IsMachine(tracks[mine.At].Title)));
            }
            foreach (var s in nearby.Where(s => Languages.Same(s.Language, lang)))
                if (ReadSidecar(s, m.StartTime) is { } d)
                {
                    result.Sidecars.Add(s); // judged: it goes once the file is complete, used or not
                    var r = Judge(d, lang);
                    _log($"  {Path.GetFileName(s.Path)}: {r.Summary}");
                    cands.Add(new Cand(d, r, s, false));
                }
            var ownCand = cands.FirstOrDefault(c => c.Sidecar is null);
            // People's lines the check can't tell about go only beside a checked people's track of their language: whatever the
            // AI or the speech makes meanwhile, the file waits with them next to it (an empty file has nothing to keep).
            bool unsure = cands.Any(c => c.Sidecar is not null && c.R.Verdict == ListenVerdict.CantTell && c.Doc.Events.Count > 0);
            // A file next to it only once it's checked: one the check can't tell stays where it is.
            Cand? Pick()
            {
                Cand? p = null;
                foreach (var c in cands.Where(c => c.Sidecar is null || Usable(c.R))) p = p is null ? c : Better(p, c);
                return p;
            }
            var pick = Pick();
            // A subtitle file's lines, put right (English) or checked line by line (Arabic), in the file's own track's place.
            void Use(Cand c, (SubtitleDoc Doc, int People, int Machine) x)
            {
                if (!arabic && x.Machine > 0) heardInto.AddRange(c.R.Missing); // what it filled lies there
                bool hi = c.Sidecar!.HearingImpaired && !_t.Clean.RemoveHearingImpaired;
                Put(lang, x.Doc, Named(lang, x.People, x.Machine, arabic ? TrackPlanner.AiMark : TrackPlanner.SpeechMark) + (hi ? " (SDH)" : ""), hi, own);
                Said(lang, $"from {Path.GetFileName(c.Sidecar.Path)} ({c.R.Summary}" + (x.Machine > 0 ? $"; {x.Machine} lines {(arabic ? "by the AI" : "from speech")})" : ")"));
                Settle(lang, c.R);
            }

            bool done = false, waited = false;
            (Cand From, (SubtitleDoc Doc, int People, int Machine) Made)? redone = null;
            while (pick is { Sidecar: { } side })
            {
                // b. A subtitle file better than the file's own: put right with what's said (English), or checked line by line
                // against the English (Arabic, whose wrong and machine-like lines the AI redoes).
                // The English it's checked against only once that's checked itself: paired with lines of another cut, every
                // people's line would look wrong and be redone from it.
                var (made, why, wait) = arabic
                    ? await ReviewedAsync(pick.R, Checked(Languages.English) ? docs[Languages.English] : null, MachineLine, title, anime, ct)
                    : await TidiedAsync(pick.R, lang, speech!, audio!.Language, HeardAsync, () => heardIn);
                if (made is not null && !arabic && ownCand is { Machine: false } styled && Usable(styled.R) && Styled(styled.Doc) && !Styled(pick.Doc))
                {
                    // The release's styled English stays (its signs, karaoke and fonts would be lost for good under plain lines),
                    // and gets this file's lines wherever it shows nothing, short ones too (the check calls only a second or more
                    // missing): they'd be lost with the file. Not the ones the check found nothing said near. shortcut: a line it
                    // lacks under one of its signs or songs isn't added (they'd show twice); upgrade if his styled tracks lack those.
                    var gaps = pick.R.Doc.Events.Where(e => !e.IsComment && e.End > e.Start && !pick.R.Extra.Contains(e) &&
                            !styled.R.Doc.Events.Any(o => !o.IsComment && o.Start < e.End && o.End > e.Start))
                        .Select(e => new Span(e.Start.TotalSeconds, e.End.TotalSeconds)).ToList();
                    var filled = Listen.Fill(styled.R.Doc, gaps, pick.R.Doc);
                    if (filled.Events.Count > styled.R.Doc.Events.Count)
                    {
                        var at = own[lang].At;
                        tracks[at] = tracks[at] with { SourceIndex = null, File = Save(filled, work, $"{lang}-{at}"), ToSrt = false };
                        docs[lang] = filled;
                        Said(lang, $"the file's own ({styled.R.Summary}), with {filled.Events.Count - styled.R.Doc.Events.Count} lines from {Path.GetFileName(side.Path)}");
                        Settle(lang, styled.R);
                        done = true;
                    }
                    else pick = styled;
                }
                else if (made is { } x && x.Machine > x.People)
                {
                    // Mostly redone: set aside while the next file is tried (it may be people's lines). It goes in only where the
                    // file has no people's track of its own: people's lines are never replaced by the AI's or the speech's.
                    _log($"  {Path.GetFileName(side.Path)}: set aside, most of its lines would be {(arabic ? "the AI's" : "from speech")}");
                    if (redone is not { } before || x.People > before.Made.People) redone = (pick, x);
                    cands.Remove(pick);
                    pick = Pick();
                    continue;
                }
                else if (made is { } y)
                {
                    Use(pick, y);
                    done = true;
                }
                else if (wait)
                {
                    // People's lines that can't be checked now wait beside the video (Plex shows them): the file's own stays, and
                    // nothing is made over them meanwhile.
                    notes.Add(why);
                    waits = waited = true;
                    pick = ownCand;
                    done = pick is null;
                }
                else
                {
                    // Not this file's lines after all: not used (it goes once the file is complete). The next best is tried.
                    _log($"  {Path.GetFileName(side.Path)}: not used, {why}");
                    cands.Remove(pick);
                    pick = Pick();
                    continue;
                }
                break;
            }
            if (!done && !waited && redone is { } best && pick is not { Machine: false })
            {
                Use(best.From, best.Made);
                done = true;
            }
            // The AI's own Arabic that doesn't match the checked English (made from another episode's lines, or from an English
            // put right since): made again from that English; kept as it is if it can't be.
            if (!done && !waited && arabic && pick is { Sidecar: null, Machine: true } && !Usable(pick.R) && Checked(Languages.English) && _t.Ai is not null)
            {
                _log($"  {name} subtitles (the AI's): {pick.R.Summary}, made again");
                docs.Remove(lang);
                await MakeAsync(lang);
                done = true;
            }
            // The file's own track the check calls another episode's: the exact download first, in its place once that checks. Not
            // one the check can't tell about: that may be this very download, put in at an earlier press (MakeAsync takes those),
            // and it would be fetched again at every press, each time counting against the account.
            if (!done && !waited && pick is { Sidecar: null, R.Verdict: ListenVerdict.WrongEpisode }) done = await ExactAsync(lang);
            if (!done && pick is not null)
            {
                // The file's own: copied as it is, byte for byte, when in sync and the clean-up changed nothing; else made here.
                var (at, raw, clean, read) = own[lang];
                var r = pick.R;
                var doc = r.Verdict == ListenVerdict.Fixed ? r.Doc : clean;
                if (r.Verdict == ListenVerdict.Fixed || read || Changed(raw, clean))
                    tracks[at] = tracks[at] with { SourceIndex = null, File = Save(doc, work, $"{lang}-{at}"), ToSrt = false };
                if (!read && Changed(raw, clean)) _log($"  {name} subtitles cleaned ({raw.Events.Count - clean.Events.Count} lines removed)");
                _log($"  {name} subtitles: {r.Summary}");
                docs[lang] = doc;
                Settle(lang, r);
            }
            else if (!done) await MakeAsync(lang);
            if (unsure && !waited && !(good.Contains(lang) &&
                    tracks.Any(t => t.Language == lang && t.Role == SubtitleRole.Full && !Bitmap(t) && !TrackPlanner.IsMachine(t.Title))))
            {
                notes.Add($"can't tell whether the {name} subtitle file matches the speech");
                waits = true;
            }
            // Arabic pictures (official) stay beside the text, moved as a whole when they're early or late.
            if (arabic && unread.TryGetValue(lang, out var pictures)) await PicturesInTimeAsync(pictures);
        }

        // c. Nothing usable in the file or next to it: official subtitles for this exact file, the AI's translation, and only
        // as a last resort what's said.
        async Task MakeAsync(string lang)
        {
            var name = Languages.Name(lang);
            if (await DownloadAsync(job, lang, work, ct) is { Events.Count: > 0 } got)
            {
                var r = Judge(got, lang);
                _log($"  {name} subtitles from OpenSubtitles: {r.Summary}");
                if (r.Verdict != ListenVerdict.WrongEpisode)
                {
                    Put(lang, r.Verdict == ListenVerdict.Fixed ? r.Doc : got, name, false, own);
                    Said(lang, "official (OpenSubtitles, exact match)");
                    Settle(lang, r);
                    return;
                }
            }
            if (_t.Ai is null || _t.Glossaries is null)
            {
                notes.Add($"no {name} subtitles (the AI wasn't there to make them)");
                return;
            }
            var (from, source) = await BestSourceAsync(job, lang, docs, tracks, work, ct);
            // People's Arabic comes before what's said: his order puts the subtitles there before speech-to-text.
            if (source is null && lang == Languages.English && PeoplesArabic() is { } ar) (from, source) = (Languages.Arabic, ar);
            bool sourceTimed = false;
            string how = "", mark = TrackPlanner.AiMark;
            ListenResult? fit = null; // the source against the speech, checked here
            if (source is not null)
            {
                if (!checks.ContainsKey(from))
                {
                    var r = fit = Judge(source, from);
                    _log($"  {Languages.Name(from)} subtitles to translate from: {r.Summary}");
                    if (r.Verdict == ListenVerdict.Fixed) docs[from] = source = r.Doc; // what any later language is made from too
                    if (r.Verdict == ListenVerdict.WrongEpisode) notes.Add($"the {Languages.Name(from)} subtitles don't match the speech");
                    checks[from] = r.Verdict;
                }
                // A source the check calls another episode's is still translated (the check can be wrong): the result is
                // only as checked as its source, so the file isn't complete and is tried again.
                sourceTimed = Checked(from);
            }
            else if (lang == Languages.English && await HeardAsync() is { } h)
            {
                // Last resort: nothing to translate from at all. What's said, in the language it's said in, timed by the speech.
                (how, mark, sourceTimed) = ("from the audio (speech-to-text, last resort)", TrackPlanner.SpeechMark, true);
                // Only sounds heard ([Music], ♪) are cleaned away: no track (an empty one would be the default English).
                if (Languages.Same(heardIn, Languages.English) && Cleaner.Clean(h, _t.Clean) is { Events.Count: > 0 } said)
                {
                    Put(lang, said, name + mark, false, own);
                    Said(lang, how);
                    checks[lang] = ListenVerdict.InSync; // timed by the speech itself
                    good.Add(lang);
                    return;
                }
                if (!Languages.Same(heardIn, Languages.English))
                    (from, source) = (heardIn, Cleaner.Clean(h, new CleanOptions { FixRtl = false, Readability = false,
                        RemoveHearingImpaired = _t.Clean.RemoveHearingImpaired })); // in its own language: cleaned like any source, then translated
            }
            if (source is not { Events.Count: > 0 }) // nothing, or only sounds
            {
                // While English is wanted, nothing else is made from anything but the English: a later try, once it's there.
                notes.Add(lang != Languages.English && _wanted.Contains(Languages.English) ? $"the {name} subtitles wait for the English"
                    : $"no {name} subtitles, and nothing to make them from");
                return;
            }
            _progress($"Translating {Languages.Name(from)} subtitles to {name}…", 0);
            var res = await new Translator(_t.Ai, _t.Glossaries, _log).TranslateAsync(lang == Languages.Arabic ? ForArabic(source, from) : source,
                from, lang, title, anime, ct, f => _progress($"Translating {Languages.Name(from)} subtitles to {name}…", f));
            LogTranslation(res, from, lang);
            if (res.Confidence < TrustedConfidence || res.Unanswered > 0)
            {
                _log($"  not confident enough in the {name} translation: keeping the {Languages.Name(from)} subtitles until a better one exists");
                notes.Add(res.Unanswered > 0 ? $"the AI didn't answer every {name} line" : $"not sure of the {name} translation ({res.Confidence:P0})");
                return;
            }
            var doc = lang == Languages.Arabic && res.Doc.IsAss ? SubtitleDoc.Parse(res.Doc.ToSrt()) : res.Doc;
            var made = Cleaner.Clean(doc, _t.Clean with { RemoveHearingImpaired = false });
            // Speech the source has no line for, said in English: written down there, as a subtitle file's holes are (speech-to-
            // text only for those lines; the Arabic then has them from it). Named by who wrote most of it.
            int heardLines = 0;
            if (lang == Languages.English && fit is { Missing.Count: > 0 } && (!Languages.IsKnown(audio!.Language) || Languages.Same(audio.Language, lang)) &&
                await HeardAsync() is { } spoken && Languages.Same(heardIn, lang))
            {
                var full = Listen.Fill(made, fit.Missing, Cleaner.Clean(spoken, _t.Clean));
                (heardLines, made) = (full.Events.Count - made.Events.Count, full);
            }
            Put(lang, made, name + (heardLines > made.Events.Count - heardLines ? TrackPlanner.SpeechMark : mark), false, own);
            Said(lang, how + (how.Length > 0 ? ", " : "") + $"translated by the AI from {Languages.Name(from)} ({res.Confidence:P0} sure)" +
                (heardLines > 0 ? $"; {heardLines} lines from speech" : ""));
            checks[lang] = sourceTimed ? ListenVerdict.InSync : ListenVerdict.CantTell; // the source's times
            if (sourceTimed) good.Add(lang);
            else if (speech is not null) notes.Add($"can't tell whether the {name} subtitles match the speech");
        }

        // The English's source when there's no other: people's Arabic that the speech checks, the file's own or a file next to
        // it, the better as the Arabic's own pick goes (moved where it's off, its lines nobody said left out). None checks
        // (another episode's, too few lines): what's said instead, as an English made from it would never be made again.
        // The AI's own Arabic isn't one.
        SubtitleDoc? PeoplesArabic()
        {
            var cands = new List<Cand>();
            if (own.TryGetValue(Languages.Arabic, out var o) && !TrackPlanner.IsMachine(tracks[o.At].Title))
                cands.Add(new Cand(o.Clean, Judge(o.Clean, Languages.Arabic), null, false));
            foreach (var s in nearby.Where(s => Languages.Same(s.Language, Languages.Arabic)))
                if (ReadSidecar(s, m.StartTime) is { } d) cands.Add(new Cand(d, Judge(d, Languages.Arabic), s, false));
            Cand? pick = null;
            foreach (var c in cands.Where(c => Usable(c.R))) pick = pick is null ? c : Better(pick, c);
            return pick is null ? null : Unfilled(pick.R, speech!).Item1!.Value.Doc;
        }

        // Pictures can't be retimed line by line: early or late by the same amount all through, they're moved as a whole by
        // their reader; anything else (a drift, a cut) is left as it is.
        async Task PicturesInTimeAsync(int at)
        {
            var tr = tracks[at];
            var src = m.Subtitles.First(s => s.Index == tr.SourceIndex);
            if (speech is null || !Readable(src)) return;
            var pics = await PicturesAsync(job.Source, src, work, ct);
            if (pics is not { Count: > 0 }) return;
            var doc = SubtitleDoc.Parse("", ".srt");
            doc.Events.AddRange(pics.Select(p => new SubEvent { Start = p.Start, End = p.End, Text = (p.IsTop ? "{\\an8}" : "") + "…" }));
            var r = Judge(doc, tr.Language);
            _log($"  {Languages.Name(tr.Language)} picture subtitles: {r.Summary}");
            if (Moved(doc, r) is not double by) return;
            // Nothing may land before the file's start (the muxer would move every track for it).
            if (doc.Events.Min(e => e.Start).TotalSeconds - m.StartTime + by < 0) _log("  kept as they are: moved, the first would come before the start");
            else tracks[at] = tr with { Offset = by };
        }

        // 3. Complete: every wanted language in, trusted and checked. Only then do the other languages go.
        foreach (var lang in _wanted)
            if (!tracks.Any(t => t.Language == lang && t.Role == SubtitleRole.Full)) result.Missing.Add(lang);
        result.Complete = speech is not null && !waits && _wanted.All(good.Contains); // without the speech, what's said was checked by nothing
        if (!result.Complete)
            result.Note = notes.FirstOrDefault() ?? (result.Missing.Count > 0 ? $"no {Languages.Name(result.Missing[0])} subtitles" : "not every subtitle could be checked");
        else tracks.RemoveAll(t => t.Role == SubtitleRole.Source);
        // Text before pictures of a language (players take the first); English's first full track on by default.
        var ordered = tracks.OrderBy(Order).ThenBy(Bitmap).ToList();
        var first = ordered.FirstOrDefault(t => t.Language == _wanted.FirstOrDefault() && t.Role == SubtitleRole.Full);
        result.Tracks.AddRange(ordered.Select(t => t with { Default = ReferenceEquals(t, first) }));
        return result;
    }

    void LogTranslation(Translation res, string from, string to) =>
        _log($"  translated {res.Lines} lines {Languages.Name(from)} -> {Languages.Name(to)}, confidence {res.Confidence:P0}" +
             (res.Fallbacks > 0 ? $", {res.Fallbacks} redone one by one" : "") +
             (res.Unanswered > 0 ? $", {res.Unanswered} the AI didn't answer" : ""));

    /// <summary>A subtitle and its check: the file's own (no <see cref="Sidecar"/>) or a file next to the video.</summary>
    internal sealed record Cand(SubtitleDoc Doc, ListenResult R, Sidecar? Sidecar, bool Machine);

    static bool Usable(ListenResult r) => r.Verdict is ListenVerdict.InSync or ListenVerdict.Fixed;

    static ListenResult Unheard(SubtitleDoc doc) =>
        new(ListenVerdict.CantTell, doc, 0, 1, 0, 0, Array.Empty<Span>(), Array.Empty<SubEvent>(), "can't tell: not listened to");

    /// <summary>
    /// Of the track there is and another (a file next to the video): checked beats can't-tell beats the wrong episode; then
    /// people's lines beat the AI's; then clearly fewer lines missing or extra against the speech (three, and a twentieth).
    /// Else the one there is stays: a copied track stays byte for byte.
    /// </summary>
    internal static Cand Better(Cand have, Cand other)
    {
        static int Rank(ListenVerdict v) => v switch { ListenVerdict.InSync or ListenVerdict.Fixed => 2, ListenVerdict.CantTell => 1, _ => 0 };
        int a = Rank(have.R.Verdict), b = Rank(other.R.Verdict);
        if (a != b) return b > a ? other : have;
        if (have.Machine != other.Machine) return have.Machine ? other : have;
        int pa = have.R.Missing.Count + have.R.Extra.Count, pb = other.R.Missing.Count + other.R.Extra.Count;
        return pa - pb >= Math.Max(3, pa / 20) ? other : have;
    }

    /// <summary>A release's styled track (signs, karaoke, fonts): ASS with more than one style.</summary>
    static bool Styled(SubtitleDoc d) => d.IsAss && d.StyleCount > 1;

    /// <summary>A track's name by who wrote most of its lines: people's ("Arabic"), else with the machine's mark ("Arabic (AI)").</summary>
    internal static string Named(string lang, int people, int machine, string mark) => Languages.Name(lang) + (machine > people ? mark : "");

    /// <summary>How far a fixed track moved, when it moved as a whole (one piece, at its own frame rate): else null.</summary>
    internal static double? Moved(SubtitleDoc before, ListenResult r)
    {
        if (r is not { Verdict: ListenVerdict.Fixed, Ratio: 1, Pieces: 1 } || before.Events.Count != r.Doc.Events.Count || before.Events.Count == 0) return null;
        var by = before.Events.Zip(r.Doc.Events, (a, b) => (b.Start - a.Start).TotalSeconds).Order().ToList();
        double d = Math.Round(by[by.Count / 2], 3);
        return Math.Abs(d) < 0.0005 ? null : d;
    }

    /// <summary>
    /// A subtitle file in the spoken language: the lines the speech has no line for filled from what's said, and lines with
    /// nothing said under or near them taken out (only where whisper heard nothing within a second either: the voice detection
    /// misses whispers). Not used when its words and what's said have next to nothing in common. Said in another language
    /// (<paramref name="spoken"/>, the audio's tag, or what whisper heard on an untagged one), or nothing written down:
    /// nothing to fill from or compare words with, so only the lines nobody said go, and a tagged track isn't written down for it.
    /// </summary>
    async Task<((SubtitleDoc Doc, int People, int Machine)?, string Why, bool Wait)> TidiedAsync(ListenResult r, string lang, SpeechMap speech,
        string spoken, Func<Task<SubtitleDoc?>> heardAsync, Func<string> heardIn)
    {
        if (r.Missing.Count == 0 && r.Extra.Count == 0) return ((r.Doc, r.Doc.Events.Count, 0), "", false);
        if (Languages.IsKnown(spoken) && !Languages.Same(spoken, lang)) return Unfilled(r, speech);
        if (await heardAsync() is not { } h) return Unfilled(r, speech); // speech-to-text off, or it failed
        if (!Languages.Same(heardIn(), lang)) return Unfilled(r, speech, h); // someone heard, in another language: nothing to fill from
        if (Agreement(r.Doc, h) is < 0.1) return (null, $"its words don't match what's said", false);
        var (doc, filled) = Tidy(r, speech, h, Cleaner.Clean(h, _t.Clean));
        return ((doc, doc.Events.Count - filled, filled), "", false);
    }

    /// <summary>A checked track as people wrote it, only its lines nobody said taken out (as <see cref="Tidy"/> does), nothing
    /// filled.</summary>
    static ((SubtitleDoc Doc, int People, int Machine)?, string Why, bool Wait) Unfilled(ListenResult r, SpeechMap speech, SubtitleDoc? heard = null)
    {
        var doc = Tidy(r with { Missing = Array.Empty<Span>() }, speech, heard, null).Doc;
        return ((doc, doc.Events.Count, 0), "", false);
    }

    /// <summary>A checked track with its lines nobody said taken out and the stretches of speech it has no line for filled from
    /// what was heard (<paramref name="clean"/>: whisper's lines cleaned); how many lines were filled. With what whisper wrote
    /// down (<paramref name="heard"/>) as a second listener, a run of lines neither it nor the voice detection heard anyone near
    /// goes (anything it wrote counts, a [music] note too); with nothing written down, only the detection's own short runs.</summary>
    internal static (SubtitleDoc Doc, int Filled) Tidy(ListenResult r, SpeechMap speech, SubtitleDoc? heard, SubtitleDoc? clean)
    {
        var gone = (heard is null ? r.Extra : Listen.Unsaid(r, speech, heard)).ToHashSet();
        var doc = r.Doc;
        if (gone.Count > 0)
        {
            doc = r.Doc.CloneEmpty(r.Doc.IsAss);
            doc.Events.AddRange(r.Doc.Events.Where(e => !gone.Contains(e)).Select(e => e.Clone()));
        }
        if (r.Missing.Count == 0 || clean is null) return (doc, 0);
        int before = doc.Events.Count;
        doc = Listen.Fill(doc, r.Missing, clean);
        return (doc, doc.Events.Count - before);
    }

    /// <summary>The share of a track's dialogue lines with a word of four letters or more heard within two seconds of them:
    /// null with under 20 lines. Shortcut: not measured on his files; only next to nothing in common (under 0.1) counts.</summary>
    internal static double? Agreement(SubtitleDoc doc, SubtitleDoc heard)
    {
        var lines = doc.Events.Where(e => Listen.IsDialogue(e, doc)).ToList();
        if (lines.Count < 20) return null;
        var said = heard.Events.Where(h => !h.IsComment).Select(h => (A: h.Start.TotalSeconds - 2, B: h.End.TotalSeconds + 2, W: Words(h.Plain))).ToList();
        return lines.Count(e => Words(e.Plain) is { Count: > 0 } w && said.Any(h => h.A < e.End.TotalSeconds && h.B > e.Start.TotalSeconds && h.W.Overlaps(w)))
               / (double)lines.Count;
    }

    static HashSet<string> Words(string text) => Regex.Matches(text.ToLowerInvariant(), @"\p{L}{4,}").Select(x => x.Value).ToHashSet();

    /// <summary>
    /// People's Arabic (a file next to the video, lined up with the English) checked against the English it's timed with:
    /// lines the AI calls right keep people's words (on top where their English is); wrong and machine-like ones, and English
    /// lines with no Arabic, are translated with the lines around them. Called wrong against English lines the AI or whisper
    /// wrote (<paramref name="machineLine"/>), people's Arabic stays: the English may be what's wrong. Several lines called
    /// wrong together are asked again a line at a time: the ones right on their own stay. Arabic lines with no English (signs,
    /// songs, captions the English leaves out, a reply it skips, a line in another script) stay people's; ads and credits went
    /// with the clean-up. Null, and why, when that can't be done or trusted now: the file waits for a later try.
    /// </summary>
    async Task<((SubtitleDoc Doc, int People, int Machine)?, string Why, bool Wait)> ReviewedAsync(ListenResult arabic, SubtitleDoc? english,
        Func<SubEvent, bool> machineLine, string title, bool anime, CancellationToken ct)
    {
        if (english is null) return (null, "the Arabic subtitle file waits for English subtitles checked against the speech", true);
        if (_t.Ai is null || _t.Glossaries is null) return (null, "the Arabic subtitle file waits for the AI to check it", true);
        var lines = Lines(arabic.Doc);
        var en = Lines(ForArabic(english, Languages.English));
        // A line of people's in another script (an opening's romaji over its Arabic) says no English line: it stays as it is, unless
        // it is the English line at its time with no Arabic of theirs beside it (left untranslated). Most of them in another
        // script, the file isn't Arabic at all (named so by mistake): every line is checked.
        static bool InArabic(SubEvent e) => Cleaner.IsRtl(e.Plain) || !e.Plain.Any(char.IsLetter);
        static bool Together(SubEvent a, SubEvent b) => a.Start < b.End && b.Start < a.End;
        static string Letters(string s) => string.Concat(s.Where(char.IsLetterOrDigit)).ToLowerInvariant();
        bool ToCheck(SubEvent a) => InArabic(a) || (en.Any(x => Together(x.Line, a) && Letters(x.Line.Plain) == Letters(a.Plain)) &&
            !lines.Any(y => Cleaner.IsRtl(y.Line.Plain) && Together(y.Line, a)));
        bool arabicFile = lines.Count(x => InArabic(x.Line)) * 2 >= lines.Count;
        var ar = lines.Where(x => !arabicFile || ToCheck(x.Line)).ToList();
        var kept = lines.Where(x => arabicFile && !ToCheck(x.Line)).Select(x => x.Line.Clone()).ToList();
        var (partners, alone, loose) = Pair(ar, en);
        // The lines of one English line people split in two share its list: asked as one pair.
        var paired = Enumerable.Range(0, ar.Count).Where(j => partners[j].Count > 0).GroupBy(j => partners[j], ReferenceEqualityComparer.Instance)
            .Select(g => g.ToList()).ToList();
        var tr = new Translator(_t.Ai, _t.Glossaries, _log);
        _progress("Checking the Arabic subtitle file's lines…", -1);
        var verdicts = paired.Count == 0 ? new List<string>()
            : await tr.ReviewAsync(paired.Select(g => (Join(partners[g[0]]), Join(g.Select(j => ar[j].Line).ToList()))).ToList(), title, ct);
        if (verdicts is null) return (null, "couldn't check the Arabic subtitle file's lines", true);
        // Wrong against only the AI's or whisper's English lines: people's stays, unless it isn't Arabic at all (left in English).
        var spared = Enumerable.Range(0, paired.Count).Where(k => verdicts[k] == Translator.Wrong && partners[paired[k][0]].All(machineLine) &&
            paired[k].All(j => Cleaner.IsRtl(ar[j].Line.Plain))).ToHashSet();
        // Several lines called wrong together, asked again one Arabic and one English line at a time: one of people's lines may be
        // a reply the English leaves out (under the end of the line before), or say only one of the two English lines it spans.
        var parts = Enumerable.Range(0, paired.Count)
            .Where(k => verdicts[k] == Translator.Wrong && !spared.Contains(k) && !loose[paired[k][0]] && paired[k].Count + partners[paired[k][0]].Count > 2)
            .SelectMany(k => paired[k].SelectMany(j => partners[j].Select(e => (K: k, J: j, En: e)))).ToList();
        var again = parts.Count == 0 ? new List<string>() : await tr.ReviewAsync(parts.Select(p => (p.En.Text, ar[p.J].Line.Text)).ToList(), title, ct);
        if (again is null) return (null, "couldn't check the Arabic subtitle file's lines", true);
        var right = parts.Where((_, i) => again[i] == Translator.Ok).ToList();

        var items = new List<(SubEvent Line, string? Theirs)>();
        var srt = SubtitleDoc.Parse("", ".srt");
        // People's line at its own times, with the English it says; on top where that is (a sign, a song over dialogue), as the
        // AI's lines are.
        void Theirs(SubEvent a, List<SubEvent> said) => items.Add((new SubEvent { Start = a.Start, End = a.End, Text = Join(said) },
            said.Any(srt.IsTopPositioned) && !srt.IsTopPositioned(a) ? "{\\an8}" + a.Text : a.Text));
        void Translated(SubEvent e) => items.Add((new SubEvent { Start = e.Start, End = e.End, Text = e.Text }, null));
        for (int k = 0; k < paired.Count; k++)
        {
            var (theirs, said) = (paired[k].Select(j => ar[j].Line).ToList(), partners[paired[k][0]]);
            var ok = right.Where(p => p.K == k).ToList();
            if (verdicts[k] == Translator.Ok || spared.Contains(k)) foreach (var a in theirs) Theirs(a, said);
            else if (verdicts[k] == Translator.Wrong && (loose[paired[k][0]] || ok.Count > 0))
            {
                // Lines only just touching, or a group with a part right on its own: the lines called wrong say something else.
                // They stay people's, and the English none of them says is translated at its own times.
                foreach (int j in paired[k])
                    if (ok.Where(p => p.J == j).Select(p => p.En).ToList() is { Count: > 0 } says) Theirs(ar[j].Line, says);
                    else kept.Add(ar[j].Line.Clone());
                foreach (var e in said.Where(e => !ok.Any(p => p.En == e))) Translated(e);
            }
            else items.Add((new SubEvent { Start = theirs.Min(a => a.Start), End = theirs.Max(a => a.End), Text = Join(said) }, null));
        }
        // Lines the English has none for stay people's: signs, songs, captions and texts it leaves out. A run of them where
        // nothing is said may be on-screen text as well as junk, and ads and credits went with the clean-up.
        kept.AddRange(Enumerable.Range(0, ar.Count).Where(j => partners[j].Count == 0).Select(j => ar[j].Line.Clone()));
        foreach (var e in alone) Translated(e);
        items = items.OrderBy(x => x.Line.Start).ToList();
        var todo = SubtitleDoc.Parse("", ".srt");
        todo.Events.AddRange(items.Select(x => x.Line));
        var known = Enumerable.Range(0, items.Count).Where(i => items[i].Theirs is not null).ToDictionary(i => i, i => items[i].Theirs!);
        int machine = items.Count - known.Count;
        SubtitleDoc doc;
        if (machine == 0)
        {
            doc = todo.Clone();
            foreach (var (i, text) in known) doc.Events[i].Text = text;
        }
        else
        {
            _progress("Translating the Arabic lines to redo…", 0);
            var res = await tr.TranslateAsync(todo, Languages.English, Languages.Arabic, title, anime, ct, f => _progress("Translating the Arabic lines to redo…", f), known);
            LogTranslation(res, Languages.English, Languages.Arabic);
            if (res.Unanswered > 0) return (null, "the AI didn't answer every Arabic line", true);
            if (res.Confidence < TrustedConfidence) return (null, $"not sure of the Arabic translation ({res.Confidence:P0})", true);
            doc = res.Doc;
        }
        _log($"  Arabic subtitle file: {known.Count + kept.Count} of people's lines kept, {machine} by the AI, {lines.Count - known.Count - kept.Count} dropped or redone");
        var all = doc.Events.Concat(kept).OrderBy(e => e.Start).ToList();
        doc.Events.Clear();
        doc.Events.AddRange(all);
        // People's song lines over dialogue go on top too, as the AI's do (ForArabic's rule): never over a line of dialogue.
        var talk = doc.Events.Where(e => Listen.IsDialogue(e, doc)).ToList();
        foreach (var e in doc.Events)
            if (IsLyric(e, doc) && !doc.IsTopPositioned(e) && talk.Any(t => t.Start < e.End && t.End > e.Start)) e.Text = "{\\an8}" + e.Text;
        return ((Cleaner.Clean(doc, _t.Clean with { RemoveHearingImpaired = false }), known.Count + kept.Count, machine), "", false);
    }

    // Each line as the SRT has it, with its kind read on the file as it is: an ASS sign may be one only by its style, its Name
    // or Effect field, or a \pos low on the screen, all of which the SRT drops.
    static List<(SubEvent Line, bool Talk)> Lines(SubtitleDoc d)
    {
        if (!d.IsAss) return d.Events.Where(e => !e.IsComment && e.Plain.Length > 0).OrderBy(e => e.Start).Select(e => (e, Listen.IsDialogue(e, d))).ToList();
        var lines = new List<(SubEvent Line, bool Talk)>();
        var seen = new HashSet<(TimeSpan, TimeSpan, string)>();
        foreach (var e in d.Events.Where(e => !e.IsComment).OrderBy(e => e.Start))
        {
            var one = d.CloneEmpty(true);
            one.Events.Add(e);
            // A sign drawn in layers (its border, then its fill) is one line, as in the SRT.
            if (SubtitleDoc.Parse(one.ToSrt(), ".srt").Events.FirstOrDefault() is { } x && x.Plain.Length > 0 && seen.Add((x.Start, x.End, x.Text)))
                lines.Add((x, Listen.IsDialogue(e, d)));
        }
        return lines;
    }

    static string Join(List<SubEvent> lines) => string.Join("\n", lines.Select(l => l.Text));

    /// <summary>Pair with each line's kind read on its own as an SRT line.</summary>
    internal static (List<SubEvent>[] Partners, List<SubEvent> Alone) Pair(IReadOnlyList<SubEvent> arabic, IReadOnlyList<SubEvent> english)
    {
        var srt = SubtitleDoc.Parse("", ".srt");
        var (partners, alone, _) = Pair(arabic.Select(a => (a, Listen.IsDialogue(a, srt))).ToList(), english.Select(e => (e, Listen.IsDialogue(e, srt))).ToList());
        return (partners, alone);
    }

    /// <summary>
    /// The English lines each Arabic line says, each line with its kind (dialogue, or a sign or song). An English line goes
    /// with the Arabic line of its own kind it overlaps most for their two lengths: by a third of the shorter at least when it
    /// starts and ends before it (people's lines often start later and run longer), else by half (a line only running on into
    /// the next one's start isn't its partner); with one of the other kind only where nothing of its own kind was there (a sign
    /// one file has on top and the other as a plain line). Two English lines one Arabic line joins are both its. An Arabic line
    /// with no English of its own, a third of it at least under an English line of its kind and shown after or before that
    /// line's Arabic, not beside it (a line people split in two, its second half maybe running on), shares that line's list.
    /// Last, an English line nothing took goes loosely with the line nothing took that it overlaps most, however little (a short
    /// line whose Arabic starts as it ends): Loose, so one saying something else stays beside it. English lines still left are
    /// alone; a sign typeset frame by frame is one line.
    /// </summary>
    internal static (List<SubEvent>[] Partners, List<SubEvent> Alone, bool[] Loose) Pair(IReadOnlyList<(SubEvent Line, bool Talk)> arabic,
        IReadOnlyList<(SubEvent Line, bool Talk)> english)
    {
        static double Length(SubEvent e) => (e.End - e.Start).TotalSeconds;
        static double Overlap(SubEvent a, SubEvent b) => Math.Min(a.End.TotalSeconds, b.End.TotalSeconds) - Math.Max(a.Start.TotalSeconds, b.Start.TotalSeconds);
        // A moving sign is the same text again in a line for every frame, each touching the last.
        var lines = new List<(SubEvent Line, bool Talk)>();
        var last = new Dictionary<string, SubEvent>();
        foreach (var (e, talk) in english.OrderBy(x => x.Line.Start))
            if (last.TryGetValue(e.Text, out var m) && e.Start <= m.End + TimeSpan.FromSeconds(0.05)) m.End = e.End > m.End ? e.End : m.End;
            else lines.Add((last[e.Text] = e.Clone(), talk));
        var partners = arabic.Select(_ => new List<SubEvent>()).ToArray();
        var lead = new Dictionary<SubEvent, int>(); // each taken English line's Arabic line
        bool Take(SubEvent e, Func<int, bool> may)
        {
            int best = -1;
            double most = 0;
            for (int j = 0; j < arabic.Count; j++)
            {
                var a = arabic[j].Line;
                double o = Overlap(e, a);
                if (o <= 0 || o < Math.Min(Length(e), Length(a)) / (e.Start < a.Start && e.End < a.End ? 3 : 2) || !may(j)) continue;
                // By the share of their time together: a long sign over a line overlaps it as much as the line's own Arabic does.
                double share = o / (Math.Max(e.End.TotalSeconds, a.End.TotalSeconds) - Math.Min(e.Start.TotalSeconds, a.Start.TotalSeconds));
                if (share > most) (best, most) = (j, share);
            }
            if (best < 0) return false;
            lead[e] = best;
            partners[best].Add(e);
            return true;
        }
        var left = new List<(SubEvent Line, bool Talk)>();
        foreach (var x in lines)
            if (!Take(x.Line, j => arabic[j].Talk == x.Talk)) left.Add(x);
        // Then the other kind, only for an Arabic line none of its own kind took: a sign one file has on top, the other as a plain line.
        var own = partners.Select(p => p.Count > 0).ToArray();
        var alone = new List<SubEvent>();
        foreach (var x in left)
            if (!Take(x.Line, j => arabic[j].Talk != x.Talk && !own[j])) alone.Add(x.Line);
        // An Arabic line left over, a third of it under an English line and shown before or after that line's Arabic, not with it: a
        // line people split in two. One shown with it may say what the English leaves out (a second speaker): it stays on its own.
        for (int j = 0; j < arabic.Count; j++)
        {
            var x = arabic[j].Line;
            if (partners[j].Count > 0) continue;
            var under = lines.Where(e => lead.ContainsKey(e.Line) && e.Talk == arabic[j].Talk).Select(e => e.Line).Where(e => Overlap(e, x) >= Length(x) / 3)
                .MaxBy(e => Overlap(e, x));
            if (under is null) continue;
            var with = partners[lead[under]];
            if (Enumerable.Range(0, arabic.Count).Where(i => partners[i] == with).Sum(i => Math.Max(0, Overlap(arabic[i].Line, x))) < Length(x) / 2) partners[j] = with;
        }
        var loose = new bool[arabic.Count];
        foreach (var e in alone.ToList())
        {
            int best = -1;
            double most = 0;
            for (int j = 0; j < arabic.Count; j++)
                if ((partners[j].Count == 0 || loose[j]) && Overlap(e, arabic[j].Line) > most) (best, most) = (j, Overlap(e, arabic[j].Line));
            if (best < 0) continue;
            partners[best].Add(e);
            loose[best] = true;
            alone.Remove(e);
        }
        return (partners, alone, loose);
    }

    // Song lyrics: ♪ lines, song and karaoke styles, \k karaoke timing.
    static readonly char[] Notes = { '♪', '♫', '♬' };
    // Song words only as words of their own ("Insert Song", "OPRomaji", "Kara-OP", "KaraokeEN", "Openings"), or run on after
    // OP, ED, Insert, Theme or two capitals ("OPromaji", "opromaji", "insertsong", "TLsong"): a character's style can have one
    // inside its name ("Karasuma", "Takarada").
    static readonly Regex SongStyle = new(@"(?:(?<![A-Za-z])|(?=[A-Z])|(?<=[A-Z]{2})|(?<=(?<![A-Za-z])(?i:op|ed|insert|theme)))" +
        @"(?i:songs?|karaoke|kara|lyrics?|romaji|kanji|openings?|endings?|insert)(?![a-z])|(?<![A-Za-z])(?:OP|ED|op|ed)(?![a-z])", RegexOptions.Compiled);
    static readonly Regex RomajiStyle = new(@"(?i:romaji)|(?<![A-Za-z])(?i:rom)(?![A-Za-z])", RegexOptions.Compiled);
    static readonly Regex KanjiStyle = new(@"(?i:kanji|japanese)|(?<![A-Za-z])(?i:jp|jpn|kan)(?![A-Za-z])", RegexOptions.Compiled);
    static readonly Regex KaraokeTag = new(@"\\[kK][fo]?\d+", RegexOptions.Compiled);
    static readonly Regex JapaneseScript = new(@"[\u3040-\u30FF\u4E00-\u9FFF]", RegexOptions.Compiled);
    static readonly Regex Kana = new(@"[\u3040-\u30FF]", RegexOptions.Compiled);
    static readonly Regex Drawing = new(@"\\p[1-9]", RegexOptions.Compiled);
    // One word of Japanese syllables: a consonant (doubled before a small tsu) or none, then a vowel; or the n.
    static readonly Regex MoraWord = new(@"^(?:(?:kk|ss|tt|pp|cc|tc|gg|dd|zz|bb|hh|mm|rr|ff|jj)?(?:ky|gy|sh|ch|ts|ny|hy|by|py|my|ry|j|k|g|s|z|t|d|n|h|b|p|m|y|r|w|f|v)?[aiueoāīūēō]|n)+$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);
    static readonly HashSet<string> JapaneseWords = new(StringComparer.OrdinalIgnoreCase)
        { "wa", "ga", "wo", "ni", "de", "mo", "ka", "kimi", "boku", "ore", "watashi", "anata", "kokoro", "sekai", "yume", "mirai", "namida", "sora", "hikari" };
    // Sung in either language: they tell nothing.
    static readonly HashSet<string> Interjections = new(StringComparer.OrdinalIgnoreCase) { "ah", "aah", "oh", "ooh", "eh", "uh", "hey", "yeah", "whoa", "woah", "wow", "la" };

    /// <summary>A lyric line in romaji: two words at least (interjections aside: "Ah, kimi no koe"), each one Japanese syllables,
    /// one of them a word only Japanese has ("kimi no koe ga"). English lyrics are rarely all syllables ("Take me home"), and never
    /// with those.</summary>
    internal static bool Romaji(string plain) => SungWords(plain) is var w && Syllables(w) && w.Any(JapaneseWords.Contains);

    static List<string> SungWords(string plain) =>
        Regex.Split(plain.ToLowerInvariant(), @"[^\p{L}]+").Where(w => w.Length > 0 && !Interjections.Contains(w)).ToList();

    // Two words at least, each one Japanese syllables: romaji, and now and then English ("Take me home", "Here we go").
    static bool Syllables(List<string> words) => words.Count >= 2 && words.All(MoraWord.IsMatch);

    /// <summary>A style's lyrics that are a song's romaji, its English words too ("Tell me why, suki da yo"): four lines at
    /// least (a few short English ones can all be syllables), mostly Japanese syllables, one with a word only Japanese has,
    /// and sung one after another (a style showing each line with its translation holds both: nothing tells its short English
    /// lines from romaji).</summary>
    static bool RomajiLines(List<SubEvent> lines)
    {
        var shown = lines.Select(e => (E: e, Plain: e.Plain)).ToList();
        var words = shown.Select(x => SungWords(x.Plain)).Where(w => w.Count >= 2).ToList();
        return words.Count >= 4 && words.Count(Syllables) * 2 > words.Count && words.Any(w => Syllables(w) && w.Any(JapaneseWords.Contains)) &&
               !shown.Any(a => shown.Any(b => Together(a.E, b.E) && a.Plain != b.Plain));
    }

    // Shown at the same time: over half the shorter line, as Pair takes partners (not a line that runs into the next).
    static bool Together(SubEvent a, SubEvent b)
    {
        double o = Math.Min(a.End.TotalSeconds, b.End.TotalSeconds) - Math.Max(a.Start.TotalSeconds, b.Start.TotalSeconds);
        return o > 0 && o >= 0.5 * Math.Min((a.End - a.Start).TotalSeconds, (b.End - b.Start).TotalSeconds);
    }

    static string? Field(SubtitleDoc doc, SubEvent e, string name)
    {
        int i = Array.FindIndex(doc.AssFormat, f => f.Equals(name, StringComparison.OrdinalIgnoreCase));
        return i >= 0 && e.AssFields is { } f && i < f.Length ? f[i].Trim() : null;
    }

    static bool IsLyric(SubEvent e, SubtitleDoc doc) =>
        e.Plain.IndexOfAny(Notes) >= 0 ||
        doc.IsAss && (KaraokeTag.IsMatch(e.Text) || Field(doc, e, "Style") is { } s && SongStyle.IsMatch(s) ||
                      Field(doc, e, "Effect")?.Contains("karaoke", StringComparison.OrdinalIgnoreCase) == true);

    // Aegisub's karaoke templater writes what it draws with "fx" in the Effect field (the last before the text).
    static bool Template(SubEvent e) => e.AssFields is { Length: > 0 } f && f[^1].Trim().Equals("fx", StringComparison.OrdinalIgnoreCase);

    /// <summary>A karaoke template's whole lines, as lyric lines, in the styles it drew with no comment of what it drew from
    /// (stripped before the release): a line shown with no other words of its style at the time, its layers and its fade's
    /// parts as one. Syllables and letters show several at once and are left out.</summary>
    static List<SubEvent> Drawn(SubtitleDoc doc, HashSet<string?> inputs)
    {
        var fx = doc.Events.Where(e => !e.IsComment && Template(e) && !Drawing.IsMatch(e.Text) && !inputs.Contains(Field(doc, e, "Style")))
            .Select(e => (E: e, Style: Field(doc, e, "Style"), Plain: e.Plain)).Where(x => x.Plain.Any(char.IsLetter)).ToList();
        var whole = new List<SubEvent>();
        foreach (var g in fx.Where(x => SungWords(x.Plain).Count >= 2 &&
                                       !fx.Any(o => o.Style == x.Style && o.Plain != x.Plain && o.E.Start < x.E.End && o.E.End > x.E.Start))
                            .GroupBy(x => (x.Style, x.Plain)))
        {
            SubEvent? last = null;
            foreach (var x in g.OrderBy(x => x.E.Start))
                if (last is not null && x.E.Start <= last.End) { if (x.E.End > last.End) last.End = x.E.End; }
                else { last = x.E.Clone(); last.AssFields![^1] = "karaoke"; whole.Add(last); } // a lyric now, no longer the template's
        }
        return whole;
    }

    /// <summary>
    /// What the Arabic is translated from (the source isn't changed): song lyrics as plain lines, karaoke timing taken out so
    /// they're translated too; the lyrics' romaji lines, and their kanji lines unless it's Japanese, left out (the Arabic is of
    /// the translated line); lyrics over a line at the bottom go to the top, where they never cover it. A karaoke template's own
    /// syllable lines stay as they are (the SRT leaves them out); the lines it made them from are translated in their place.
    /// </summary>
    internal static SubtitleDoc ForArabic(SubtitleDoc doc, string from)
    {
        bool japanese = Languages.Same(from, "jpn");
        // Chinese is written in kanji too: from Chinese, only kana marks a Japanese line.
        var japaneseScript = Languages.Same(from, "chi") ? Kana : JapaneseScript;
        // A style a karaoke template drew shows only the template's lines: its words are in the comments marked "karaoke".
        var drawn = doc.Events.Where(e => !e.IsComment && Template(e)).Select(e => Field(doc, e, "Style")).ToHashSet();
        bool Input(SubEvent e) => e.IsComment && drawn.Contains(Field(doc, e, "Style")) && Field(doc, e, "Effect")?.Contains("karaoke", StringComparison.OrdinalIgnoreCase) == true;
        var events = doc.Events.Concat(Drawn(doc, doc.Events.Where(Input).Select(e => Field(doc, e, "Style")).ToHashSet())).ToList();
        bool Lyric(SubEvent e) => (!e.IsComment || Input(e)) && !Template(e) && IsLyric(e, doc);
        string Voice(SubEvent e) => doc.IsAss ? $"{Field(doc, e, "Style")} {Field(doc, e, "Name") ?? Field(doc, e, "Actor")}" : "";
        // Each style's top and bottom apart (one style can hold the romaji above its translation); an SRT has no styles to tell by.
        var romaji = doc.IsAss ? events.Where(Lyric).GroupBy(e => (Voice(e), doc.IsTopPositioned(e))).Where(g => RomajiLines(g.ToList())).Select(g => g.Key).ToHashSet()
            : new HashSet<(string, bool)>();
        var d = doc.CloneEmpty(doc.IsAss);
        var lyrics = new HashSet<SubEvent>();
        foreach (var src in events)
        {
            var e = src.Clone();
            if (Input(src)) e.IsComment = false; // translated in place of the template's lines
            if (Lyric(src))
            {
                e.Text = KaraokeTag.Replace(e.Text, "").Replace("{}", "");
                var style = Voice(src);
                if (RomajiStyle.IsMatch(style) || romaji.Contains((style, doc.IsTopPositioned(src))) || Romaji(e.Plain) ||
                    !japanese && (KanjiStyle.IsMatch(style) || japaneseScript.IsMatch(e.Plain))) continue;
                lyrics.Add(e);
            }
            d.Events.Add(e);
        }
        // Any words at the bottom, dialogue or not (a note, a caption, a character whose style has a song word in its name).
        var bottom = d.Events.Where(e => !lyrics.Contains(e) && !e.IsComment && e.Plain.Trim().Length > 0 && !SubtitleDoc.IsDrawingOrKaraoke(e) &&
                                         !d.IsTopPositioned(e)).Select(e => (e.Start, e.End)).ToList();
        foreach (var l in lyrics)
            if (!d.IsTopPositioned(l) && bottom.Any(t => t.Start < l.End && t.End > l.Start)) l.Text = "{\\an8}" + l.Text;
        return d;
    }

    int Order(SubOut t)
    {
        int l = _wanted.ToList().IndexOf(t.Language);
        return (l < 0 ? _wanted.Count : l) * 10 + (int)t.Role;
    }

    /// <summary>Times relative to the file's start, moved onto the source's own timeline.</summary>
    static void Shift(SubtitleDoc d, double seconds)
    {
        if (Math.Abs(seconds) < 0.0005) return;
        var by = TimeSpan.FromSeconds(seconds);
        foreach (var e in d.Events) { e.Start += by; e.End += by; }
    }

    static bool Changed(SubtitleDoc a, SubtitleDoc b) =>
        a.Events.Count != b.Events.Count || a.Events.Zip(b.Events).Any(x => x.First.Text != x.Second.Text || x.First.End != x.Second.End);

    static string Save(SubtitleDoc doc, string work, string name)
    {
        var path = Path.Combine(work, name + (doc.IsAss ? ".ass" : ".srt"));
        doc.Save(path);
        return path;
    }

    /// <summary>The original's OpenSubtitles hash: kept in a converted file's record (its own never matches), else read now.</summary>
    static string? HashOf(Job job) => job.OsHash ?? (job.Media?.EncodedByUs == true ? null : OpenSubtitles.Hash(job.Source));

    /// <summary>Official human-made subtitles for this exact file (OpenSubtitles, by the original's hash), on the source's
    /// timeline and cleaned; null if there are none, or the lookup failed.</summary>
    async Task<SubtitleDoc?> DownloadAsync(Job job, string lang, string work, CancellationToken ct)
    {
        if (_t.Online is not { Configured: true }) return null;
        try
        {
            _progress($"Looking for official {Languages.Name(lang)} subtitles…", -1);
            if (HashOf(job) is not { } hash) return null;
            var found = (await _t.Online.SearchAsync(hash, lang, null, null, null, null, ct)).FirstOrDefault(f => f.HashMatch);
            if (found is null) return null;
            var file = await _t.Online.DownloadAsync(found.FileId, Path.Combine(work, $"online-{lang}.srt"), ct);
            var online = SubtitleDoc.Load(file);
            Shift(online, job.Media!.StartTime);
            return Cleaner.Clean(online, _t.Clean);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested) // its own time limit too
        {
            _log($"  OpenSubtitles: {ex.Message}");
            return null;
        }
    }

    /// <summary>A file next to the video as it was found (its text's hash the same), on the source's timeline and cleaned (an
    /// empty one too: judged, it goes once the file is complete). Null if it changed since or can't be read.</summary>
    SubtitleDoc? ReadSidecar(Sidecar s, double start)
    {
        try
        {
            var bytes = File.ReadAllBytes(s.Path);
            if (!Convert.ToHexString(SHA256.HashData(bytes)).Equals(s.Hash, StringComparison.OrdinalIgnoreCase))
            {
                _log($"  {Path.GetFileName(s.Path)}: changed since it was found, left for the next try");
                return null;
            }
            var doc = SubtitleDoc.Parse(SubtitleDoc.Decode(bytes), Path.GetExtension(s.Path).ToLowerInvariant());
            Shift(doc, start);
            return Cleaner.Clean(doc, _t.Clean);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            _log($"  {Path.GetFileName(s.Path)}: couldn't read it ({e.Message})");
            return null;
        }
    }

    internal static async Task<SubtitleDoc?> ExtractTextAsync(string video, int index, bool styled, string work, CancellationToken ct)
    {
        var file = Path.Combine(work, $"track{index}{(styled ? ".ass" : ".srt")}");
        var r = await Tools.RunAsync(Tools.FFmpeg!, new[] { "-hide_banner", "-nostdin", "-y", "-loglevel", "error", "-copyts", "-i", video,
            "-map", $"0:{index}", "-c:s", styled ? "copy" : "srt", file }, ct);
        ThrowIfCutOff(r);
        return r.ExitCode == 0 && File.Exists(file) ? SubtitleDoc.Load(file) : null;
    }

    /// <summary>
    /// ffmpeg ends without an error code when its file stops being readable part way (a NAS dropping): the part read
    /// would replace the whole track. Throwing keeps every track as it is, and the language is tried again later.
    /// </summary>
    internal static void ThrowIfCutOff(Tools.RunResult r)
    {
        if (Transcoder.ReadError(r.StdErr) is { } e) throw new InvalidOperationException("Couldn't read the file to the end (is the drive or network OK?): " + e);
    }

    /// <summary>
    /// What to translate <paramref name="target"/> from: while English is wanted, another language only from the English (his
    /// order: to English first, then to Arabic; without it, a later try makes it); otherwise the original language's
    /// subtitles, then English, then any other. Picture subtitles are read first if needed.
    /// </summary>
    async Task<(string From, SubtitleDoc? Doc)> BestSourceAsync(Job job, string target, Dictionary<string, SubtitleDoc> docs, List<SubOut> tracks,
        string work, CancellationToken ct)
    {
        if (target != Languages.English && _wanted.Contains(Languages.English))
            return docs.TryGetValue(Languages.English, out var en) && en.Events.Count > 0 ? (Languages.English, en) : (Languages.Undetermined, null);
        var original = Languages.Normalize(job.OriginalLanguage);
        var order = new List<string>();
        if (target != Languages.English) order.Add(Languages.English);
        if (original != Languages.Undetermined) order.Add(original);
        order.Add(Languages.English);
        foreach (var lang in order.Distinct())
            if (docs.TryGetValue(lang, out var d) && d.Events.Count > 0) return (lang, d);

        var m = job.Media!;
        var candidates = tracks.Where(t => t.SourceIndex is int && t.Role == SubtitleRole.Source)
            .Select(t => (Track: t, Info: m.Subtitles.First(s => s.Index == t.SourceIndex)))
            .OrderBy(x => x.Track.Language == original ? 0 : x.Track.Language == Languages.English ? 1 : 2)
            .ThenBy(x => x.Info.IsBitmap).ToList();
        foreach (var (t, info) in candidates)
        {
            // Read once: a later language is made from the copy the check moved, not one read out again at the old times.
            if (docs.TryGetValue(t.Language, out var had) && had.Events.Count > 0) return (t.Language, had);
            SubtitleDoc? doc = info.IsBitmap
                ? Readable(info) ? await OcrAsync(job.Source, info, t.Language, work, ct) : null
                : await ExtractTextAsync(job.Source, info.Index, info.IsStyled, work, ct);
            if (doc is { Events.Count: > 0 })
            {
                var clean = Cleaner.Clean(doc, new CleanOptions { FixRtl = false, Readability = false, RemoveHearingImpaired = _t.Clean.RemoveHearingImpaired });
                docs[t.Language] = clean;
                return (t.Language, clean);
            }
        }
        return (Languages.Undetermined, null);
    }

    /// <summary>Picture subtitles the AI can read: Blu-ray (PGS) and DVD (VobSub).</summary>
    static bool Readable(SubtitleTrack s) => s.Codec is "hdmv_pgs_subtitle" or "dvd_subtitle";

    /// <summary>A picture track's pictures, copied out by ffmpeg first, DVD too: only ffmpeg says when a read broke off
    /// (ffprobe just stops there).</summary>
    static async Task<List<PictureSub>?> PicturesAsync(string video, SubtitleTrack src, string work, CancellationToken ct)
    {
        bool dvd = src.Codec == "dvd_subtitle";
        var file = Path.Combine(work, dvd ? $"dvd{src.Index}.mks" : $"pgs{src.Index}.sup");
        var r = await Tools.RunAsync(Tools.FFmpeg!, new[] { "-hide_banner", "-nostdin", "-y", "-loglevel", "error", "-copyts", "-i", video,
            "-map", $"0:{src.Index}", "-c:s", "copy", "-f", dvd ? "matroska" : "sup", file }, ct);
        ThrowIfCutOff(r);
        if (r.ExitCode != 0 || !File.Exists(file)) return null;
        return dvd ? await VobSub.ReadAsync(file, 0, ct) : Pgs.Read(await File.ReadAllBytesAsync(file, ct));
    }

    /// <summary>Picture subtitles read by the AI's eyes, a few images per question and several questions at once,
    /// timings and order kept.</summary>
    internal async Task<SubtitleDoc?> OcrAsync(string video, SubtitleTrack src, string lang, string work, CancellationToken ct)
    {
        var pics = await PicturesAsync(video, src, work, ct);
        if (pics is not { Count: > 0 } || _t.Ai is null) return null;
        var doc = SubtitleDoc.Parse("");
        const int per = 8;
        var read = new List<string>?[(pics.Count + per - 1) / per];
        int asked = 0, failed = 0;
        async Task<List<string>?> ReadAsync(List<PictureSub> batch, CancellationToken token)
        {
            try
            {
                var schema = AiClient.Obj(("lines", AiClient.Arr(AiClient.Obj(("n", AiClient.Num(1, batch.Count)), ("text", AiClient.Str())), batch.Count, batch.Count)));
                var a = await AiHost.AskAsync(_t.Ai, () => _t.Ai.AskJsonAsync(
                    "You read subtitle images exactly, character for character. Never translate, never add anything.",
                    $"There are {batch.Count} images, each one subtitle in {Languages.Name(lang)} (white text on black). For each image, in order, " +
                    "write exactly the text it shows; keep its line breaks as \\n; italics as <i>…</i> only if clearly italic. Empty text if an image shows none.",
                    schema, token, batch.Select(p => p.ToPng(scale: p.OcrScale)).ToList(), maxTokens: 120 * batch.Count), token);
                var lines = (a["lines"] as JsonArray)?.Select(l => (N: (int)(l?["n"]?.GetValue<double>() ?? 0), T: l?["text"]?.GetValue<string>() ?? "")).ToList();
                if (lines is not null && lines.Count == batch.Count) return lines.OrderBy(l => l.N).Select(l => l.T.Replace("\\n", "\n")).ToList();
            }
            catch (Exception ex) when (ex is not OperationCanceledException) { _log("  AI: couldn't read some picture subtitles (" + ex.Message + ")"); }
            return null;
        }
        // Each file keeps at most the jobs' share of slots waiting, so a long track doesn't hold up the other files' questions.
        await Parallel.ForEachAsync(Enumerable.Range(0, read.Length), new ParallelOptions { MaxDegreeOfParallelism = AiHost.Slots - 1, CancellationToken = ct },
            async (b, token) =>
            {
                var batch = pics.Skip(b * per).Take(per).ToList();
                read[b] = await ReadAsync(batch, token);
                // The AI sometimes repeats itself to the length limit on one picture (cut-off JSON): asked one at a
                // time, the rest of the group is still read, and usually that one too.
                if (read[b] is null && batch.Count > 1)
                {
                    var one = new List<string>();
                    for (int k = 0; k < batch.Count && one is not null; k++)
                        if (await ReadAsync(batch.GetRange(k, 1), token) is [var text]) one.Add(text);
                        else one = null;
                    read[b] = one;
                }
                if (read[b] is null) Interlocked.Increment(ref failed);
                _progress($"Reading {Languages.Name(lang)} picture subtitles…", Interlocked.Add(ref asked, batch.Count) / (double)pics.Count);
            });
        // A question that failed left lines out: those pictures stay until a later try reads them all.
        if (failed > 0)
        {
            _log($"  {Languages.Name(lang)} picture subtitles: {failed} of {read.Length} groups couldn't be read, kept as pictures");
            return null;
        }
        int unread = 0;
        for (int i = 0; i < pics.Count; i++)
        {
            var text = read[i / per]?[i % per].Trim() ?? "";
            if (text.Length == 0) { unread++; continue; }
            doc.Events.Add(new SubEvent { Start = pics[i].Start, End = pics[i].End, Text = (pics[i].IsTop ? "{\\an8}" : "") + text });
        }
        // Mostly unreadable: not good enough to replace the pictures.
        if (doc.Events.Count == 0 || unread > pics.Count / 5)
        {
            _log($"  {Languages.Name(lang)} picture subtitles: only {doc.Events.Count} of {pics.Count} read, kept as pictures");
            return null;
        }
        _log($"  read {doc.Events.Count} picture subtitles ({Languages.Name(lang)})");
        return doc;
    }
}
