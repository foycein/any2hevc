using System.Globalization;
using System.Text.RegularExpressions;

namespace Any2Hevc.Subs;

/// <summary>A stretch of time in seconds, on the subtitles' timeline.</summary>
public sealed record Span(double Start, double End);

/// <summary>When someone speaks in a file (voice detection), and how long it is.</summary>
public sealed record SpeechMap(IReadOnlyList<Span> Speech, double Duration);

public enum ListenVerdict { InSync, Fixed, WrongEpisode, CantTell }

/// <summary>
/// A subtitle track checked against the speech: its verdict, the track (retimed when fixed), how it was moved (offset in
/// seconds, frame-rate ratio, pieces), the peak's strength, speech with no line over it, and dialogue lines with no speech.
/// </summary>
public sealed record ListenResult(ListenVerdict Verdict, SubtitleDoc Doc, double Offset, double Ratio, int Pieces,
    double Z, IReadOnlyList<Span> Missing, IReadOnlyList<SubEvent> Extra, string Summary);

/// <summary>
/// Checks a subtitle track against when people speak (or against a track that passed its own check): in sync, fixed
/// (moved, stretched or cut into pieces), the wrong episode, or too little to tell. See docs/subtitle-sweep-design.md.
/// </summary>
public static class Listen
{
    // Section 11 of the design: right-episode tracks peaked at z 4.6-11.6 against speech, wrong ones at 2.1-2.5.
    internal const double MatchZ = 4, NoMatchZ = 3;
    // Tracks in sync measured -0.22 to +0.24 s against the voice detection (its pads, the reading lead), 0-0.12 s against
    // another checked track.
    internal const double SpeechTolerance = 0.3, ReferenceTolerance = 0.15;
    const double MaxLag = 300, Step = 0.02, FineStep = 0.01, LongestLine = 12;
    // Fewer lines than this can line up anywhere by chance: never judged.
    const int FewestLines = 20;
    // A wrong episode is called only on enough of both: else it's too little to tell.
    const int EnoughLines = 100;
    const double EnoughLineSeconds = 600, EnoughSpeech = 0.10;
    // A frame rate other than the file's must beat the plain fit clearly: noise mustn't stretch a track that fits as it is.
    const double OtherRateZ = 1.0;
    // Pieces (ad breaks, cuts, a slow drift): each at least 20 lines, a handful at most, each cut worth a few seconds of
    // lines over speech, with an offset of its own near the whole track's.
    const int MaxPieces = 6, PieceLines = 20;
    const double PieceRange = 20, PieceStep = 0.05, SplitPenalty = 10, Elsewhere = 2;
    // A part far from the rest (a track for another cut) must line up sharply there: its overlap at its offset less the
    // overlap 2-6 s either side, as a z-score over ±300 s. On his tracks in sync, 60 lines scored 4.7-8.8 where they belong
    // (each track's lowest tenth) and at most 4.6 elsewhere (plain z: 0.7-3.2 where they belong, up to 3.8 elsewhere);
    // generated tracks 7.7-12.8. 40 lines lined up by chance up to 4.9 within ±300 s, and up to 6.3 beyond it out to ±15 min.
    // Every stretch of 40 lines is looked at, so a part of 50 is found.
    const double FarZ = 5, FartherZ = 6.5, SharpNear = 2, SharpFar = 6, ChunkStep = 0.2, FarLag = 900;
    const int ChunkLines = 40, ChunkMove = 10;
    // Lines moved across a cut to keep the pieces in order must fit where they are no better than 2-6 s either side of it, as
    // chance does: within a quarter more, and 2 s of overlap for each one's luck (a line can sit on someone's words by
    // chance), less for each line more as luck evens out. And 5 minutes of lines at most: dense talk fits 2-6 s off almost as
    // well (on his tracks), so the test can't tell there, and a scene the file lacks with lines of its own leaves no gap at its
    // cut: a gap further off (a quiet stretch 20 minutes on) is no cut. The detection is deaf beside a cut for half a minute at
    // a time on his tracks, 2.5 minutes in the tests.
    static readonly double[] ChanceAside = { 2, 4, 6 };
    const double Chance = 1.25, ChanceSlack = 2, ScanSeconds = 300;
    // Where a part far off is now, the detection must hear at least a quarter of the speech it hears over the whole track.
    const double HeardThere = 0.25;
    // Missing and extra lines. Under music, screams or a song the detection hears nobody for 17-28 s at a time (spoken lines
    // of his in-sync tracks): alone it judges only a run of lines within 5 s, with someone heard within 2 s on both sides.
    const double SpeechGap = 0.3, MissingSeconds = 1, ExtraNear = 1, DeafGap = 30, ByChance = 0.05, Listening = 2, ShortRun = 5;
    const int ExtraRun = 3;
    const double Ntsc = 24000.0 / 1001;
    // Played at another frame rate than it was timed for: PAL speed-up (25) and film (24) against NTSC film (23.976).
    static readonly double[] Ratios = { 1, 25 / Ntsc, Ntsc / 25, 24 / Ntsc, Ntsc / 24, 25.0 / 24, 24.0 / 25 };

    static readonly Regex PosMove = new(@"\\(?:pos|move)\s*\(", RegexOptions.Compiled);
    // The first alignment tag, as players read it: \an1 and \an3 (\a1 and \a3 the old way) are the bottom corners, where
    // title cards go ("DEMON SLAYER: KIMETSU NO YAIBA" at the bottom right under the title music), not the dialogue line.
    static readonly Regex Align = new(@"\\an?(\d+)", RegexOptions.Compiled);
    // Fansub styles for signs, songs and notes: "Sign", "Signs-Top", "OP Romaji", "ED_Eng", "OPRomaji", "Kara", "Insert Song",
    // "TL Note", "Title". OP and ED only in capitals or all small: "Ed" is Edward's style in a character-styled release.
    static readonly Regex NotSpokenStyle = new(@"(?i:sign|song|kara|lyric|romaji|kanji|opening|ending|insert|typeset|title|eyecatch|note)|" +
        @"(?<![A-Za-z])(?:OP|ED|op|ed)(?![a-z])", RegexOptions.Compiled);
    static readonly Regex NotSpokenActor = new(@"^(?:signs?|songs?|kara(?:oke)?|lyrics?|typeset|ts|title)$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    static readonly char[] Notes = { '♪', '♫', '♬' };
    // What the hearing-impaired clean-up can take away: brackets, *stars* and "NAME:" labels.
    static readonly char[] HiMarks = { '[', '(', '（', '*', ':' };
    static readonly CleanOptions HiOnly = new() { RemoveAds = false, RemoveHearingImpaired = true, Readability = false, FixRtl = false };

    /// <summary>
    /// A line that is spoken dialogue: signs (on top, placed, or in a bottom corner), lyrics, karaoke, hearing-impaired notes
    /// and lines over 12 s aren't.
    /// </summary>
    public static bool IsDialogue(SubEvent e, SubtitleDoc doc)
    {
        if (e.IsComment || e.End <= e.Start || (e.End - e.Start).TotalSeconds > LongestLine) return false;
        var plain = e.Plain;
        if (plain.Trim().Length == 0 || plain.IndexOfAny(Notes) >= 0 || SubtitleDoc.IsDrawingOrKaraoke(e)) return false;
        if (doc.IsTopPositioned(e) || PosMove.IsMatch(e.Text) || Align.Match(e.Text).Groups[1].Value is "1" or "3") return false;
        if (doc.IsAss && (Field(doc, e, "Style") is { } style && NotSpokenStyle.IsMatch(style) ||
                          (Field(doc, e, "Name") ?? Field(doc, e, "Actor")) is { } actor && NotSpokenActor.IsMatch(actor) ||
                          Field(doc, e, "Effect") is { } fx && (fx.Contains("karaoke", StringComparison.OrdinalIgnoreCase) ||
                                                              fx.StartsWith("template", StringComparison.OrdinalIgnoreCase))))
            return false;
        // Only a hearing-impaired note ("[door creaks]", "(SIGHS)"): the clean-up would take the whole line (it leaves styled
        // ASS alone: its brackets are songs, thoughts and notes).
        if (plain.IndexOfAny(HiMarks) >= 0)
        {
            var one = doc.CloneEmpty(doc.IsAss);
            one.Events.Add(e.Clone());
            if (Cleaner.Clean(one, HiOnly).Events.Count == 0) return false;
        }
        return true;
    }

    static string? Field(SubtitleDoc doc, SubEvent e, string name)
    {
        int i = Array.FindIndex(doc.AssFormat, f => f.Equals(name, StringComparison.OrdinalIgnoreCase));
        return i >= 0 && e.AssFields is { } f && i < f.Length ? f[i].Trim() : null;
    }

    /// <summary>The verdict for <paramref name="doc"/>; it is never changed (a fixed track is a new one).</summary>
    public static ListenResult Check(SubtitleDoc doc, SpeechMap speech, SubtitleDoc? reference = null)
    {
        var spoken = doc.Events.Select(e => IsDialogue(e, doc)).ToArray();
        var cues = Lines(doc, spoken);
        var voice = Spans.Of(speech.Speech.Select(s => (s.Start, s.End)));
        var theirs = reference is null ? null : Lines(reference, reference.Events.Select(e => IsDialogue(e, reference)).ToArray());
        var against = theirs is null ? voice : Spans.Of(theirs.Select(c => (c.Start, c.End)));
        double tolerance = reference is null ? SpeechTolerance : ReferenceTolerance;
        double length = speech.Duration > 0 ? speech.Duration : Math.Max(cues.Length > 0 ? cues.Max(c => c.End) : 0, against.Count > 0 ? against.End[^1] : 0);
        double share = length > 0 ? against.Total / length : 0, talk = cues.Sum(c => c.End - c.Start);

        ListenResult Unsure(ListenVerdict v, double z, string why) =>
            new(v, doc, 0, 1, 0, z, Array.Empty<Span>(), Array.Empty<SubEvent>(), why);
        if (cues.Length < FewestLines) return Unsure(ListenVerdict.CantTell, 0, $"can't tell: {cues.Length} lines of dialogue");
        if (theirs is { Length: < FewestLines }) return Unsure(ListenVerdict.CantTell, 0, $"can't tell: the other track has {theirs.Length} lines of dialogue");
        if (against.Total <= 0) return Unsure(ListenVerdict.CantTell, 0, "can't tell: no speech heard");

        var fit = Global(cues, against);
        if (fit.Z < MatchZ)
        {
            // No peak: the wrong episode only with enough lines and enough speech to have shown one.
            bool lines = cues.Length >= EnoughLines || talk >= EnoughLineSeconds, heard = share >= EnoughSpeech;
            return fit.Z < NoMatchZ && lines && heard ? Unsure(ListenVerdict.WrongEpisode, fit.Z, $"wrong episode? (z {Z(fit.Z)})")
                : Unsure(ListenVerdict.CantTell, fit.Z, $"can't tell (z {Z(fit.Z)}{(fit.Z >= NoMatchZ ? "" : !lines ? ", too few lines" : ", too little speech")})");
        }

        var x = cues.Select(c => fit.Ratio * c.Start).ToArray();
        var len = cues.Select(c => c.End - c.Start).ToArray();
        var pieces = Cut(x, len, cues, against, fit.Offset);
        bool inSync = fit.Ratio == 1 && pieces.All(p => Math.Abs(p.Offset) <= tolerance);
        SubtitleDoc result = doc;
        string summary;
        if (inSync) summary = $"in sync ({Off(fit.Offset)} s, z {Z(fit.Z)})";
        else
        {
            // A piece already in sync stays where it is: its measured offset is the detection's own lead, not the track's.
            if (fit.Ratio == 1) pieces = pieces.Select(p => Math.Abs(p.Offset) <= tolerance ? p with { Offset = 0 } : p).ToList();
            result = Retime(doc, cues, pieces, fit.Ratio);
            var rate = fit.Ratio == 1 ? "" : $"frame rate x{fit.Ratio.ToString("0.0000", CultureInfo.InvariantCulture)}, ";
            summary = pieces.Count == 1 ? $"fixed: {rate}{Off(pieces[0].Offset)} s (z {Z(fit.Z)})"
                : $"fixed: {rate}{pieces.Count} pieces, {string.Join(" then ", pieces.Select(p => Off(p.Offset, "0.0") + " s"))} (z {Z(fit.Z)})";
        }

        // Missing and extra lines are against the voice detection, and only where it heard enough to judge by.
        var missing = new List<Span>();
        var extra = new List<SubEvent>();
        if (length > 0 && voice.Total / length >= EnoughSpeech)
        {
            missing = Missing(result, voice);
            var shown = reference is null ? null : Spans.Of(reference.Events.Where(e => !e.IsComment).Select(e => (e.Start.TotalSeconds, e.End.TotalSeconds)));
            extra = Extra(result, spoken, voice, shown);
            if (missing.Count > 0) summary += $", {missing.Count} missing";
            if (extra.Count > 0) summary += $", {extra.Count} extra";
        }
        return new(inSync ? ListenVerdict.InSync : ListenVerdict.Fixed, result, fit.Offset, fit.Ratio, inSync ? 1 : pieces.Count, fit.Z, missing, extra, summary);
    }

    /// <summary>Lines heard in the <paramref name="missing"/> stretches added to <paramref name="doc"/> (the same language).</summary>
    public static SubtitleDoc Fill(SubtitleDoc doc, IReadOnlyList<Span> missing, SubtitleDoc heard)
    {
        var d = doc.Clone();
        var spoken = doc.Events.Select(e => IsDialogue(e, doc)).ToArray();
        var lines = Lines(doc, spoken);
        var talk = d.Events.Where((e, i) => spoken[i] && e.AssFields is not null).ToList();
        var gaps = missing.OrderBy(m => m.Start).ToList();
        foreach (var h in heard.Events.Where(h => !h.IsComment && h.End > h.Start && h.Plain.Length > 0).OrderBy(h => h.Start))
        {
            double a = h.Start.TotalSeconds, b = h.End.TotalSeconds, mid = (a + b) / 2;
            // Only into a stretch nobody's line covers: a heard line that touches one of the track's is its own words again.
            if (!gaps.Any(m => m.Start <= mid && mid <= m.End) || lines.Any(c => c.Start < b && c.End > a)) continue;
            var e = new SubEvent { Start = h.Start, End = h.End, Text = d.IsAss ? h.Plain.Replace("\n", "\\N") : h.Text };
            if (d.IsAss) e.AssFields = FieldsFor(d, talk, a);
            int at = d.Events.FindIndex(x => x.Start > h.Start);
            d.Events.Insert(at < 0 ? d.Events.Count : at, e);
        }
        return d;
    }

    /// <summary>
    /// The lines of a checked track nobody said, with what whisper wrote down as a second listener: a run of them with neither
    /// the detection nor whisper hearing anyone within a second, in a silence of half a minute at most, as against a checked
    /// reference. The detection alone judges only short runs (under music it hears nobody).
    /// </summary>
    public static IReadOnlyList<SubEvent> Unsaid(ListenResult r, SpeechMap speech, SubtitleDoc heard)
    {
        var d = r.Doc;
        var said = Spans.Of(heard.Events.Where(e => !e.IsComment).Select(e => (e.Start.TotalSeconds, e.End.TotalSeconds)));
        return Extra(d, d.Events.Select(e => IsDialogue(e, d)).ToArray(), Spans.Of(speech.Speech.Select(s => (s.Start, s.End))), said);
    }

    // An added ASS line looks like the dialogue around it: the nearest spoken line's style and margins, with no speaker or
    // effect of its own (with no dialogue at all, the default style: never a sign's).
    static string[] FieldsFor(SubtitleDoc d, List<SubEvent> talk, double at)
    {
        var like = talk.MinBy(e => Math.Abs(e.Start.TotalSeconds - at));
        var fields = like is null ? new string[d.AssFormat.Length - 1] : (string[])like.AssFields!.Clone();
        for (int i = 0; i < fields.Length && i < d.AssFormat.Length; i++)
        {
            var name = d.AssFormat[i];
            if (like is null) fields[i] = name.Equals("Style", StringComparison.OrdinalIgnoreCase) ? "Default" : name.StartsWith("Margin", StringComparison.OrdinalIgnoreCase) || name.Equals("Layer", StringComparison.OrdinalIgnoreCase) ? "0" : "";
            else if (name is "Name" or "Actor" or "Effect") fields[i] = "";
        }
        return fields;
    }

    // ---------- the fit ----------

    readonly record struct Cue(double Start, double End, int Index);

    static Cue[] Lines(SubtitleDoc doc, bool[] spoken) =>
        doc.Events.Select((e, i) => new Cue(e.Start.TotalSeconds, e.End.TotalSeconds, i)).Where(c => spoken[c.Index]).OrderBy(c => c.Start).ToArray();

    /// <summary>Stretches of time, in order and apart (overlapping or touching ones joined).</summary>
    internal sealed class Spans
    {
        public double[] Start = Array.Empty<double>(), End = Array.Empty<double>();
        public int Count => Start.Length;
        public double Total;

        public static Spans Of(IEnumerable<(double Start, double End)> raw, double gap = 0)
        {
            var s = new List<double>();
            var e = new List<double>();
            foreach (var (a, b) in raw.Where(r => r.End > r.Start).OrderBy(r => r.Start))
                if (s.Count > 0 && a <= e[^1] + gap) e[^1] = Math.Max(e[^1], b);
                else { s.Add(a); e.Add(b); }
            var o = new Spans { Start = s.ToArray(), End = e.ToArray() };
            for (int i = 0; i < o.Count; i++) o.Total += o.End[i] - o.Start[i];
            return o;
        }

        /// <summary>The first stretch that ends after <paramref name="t"/> (Count if none).</summary>
        public int After(double t)
        {
            int lo = 0, hi = Count;
            while (lo < hi)
            {
                int m = (lo + hi) / 2;
                if (End[m] > t) hi = m; else lo = m + 1;
            }
            return lo;
        }

        public double Overlap(double a, double b)
        {
            double sum = 0;
            for (int j = After(a); j < Count && Start[j] < b; j++) sum += Math.Min(b, End[j]) - Math.Max(a, Start[j]);
            return sum;
        }

        public bool Any(double a, double b) => After(a) is var j && j < Count && Start[j] < b;
    }

    /// <summary>
    /// How much the lines [from, to) overlap the stretches, each line moved from <paramref name="x"/> to x + lo + k·step, for
    /// every k below <paramref name="n"/>. A line against a stretch is a trapezoid in the move, so the whole curve is built
    /// from their corners in one pass, then summed twice: nothing is done or allocated per move.
    /// </summary>
    internal static double[] Curve(double[] x, double[] len, int from, int to, Spans sig, double lo, double step, int n)
    {
        var slope = new double[n];
        var level = new double[n];
        double hi = lo + (n - 1) * step, per = 1 / step;
        void Corner(double at, double w)
        {
            double pos = (at - lo) * per;
            if (pos > n - 1) return;
            int j = pos <= 0 ? 0 : (int)Math.Ceiling(pos);
            if (j >= n) return;
            slope[j] += w;
            level[j] += w * (lo + j * step - at); // the ramp's height at j: exact whichever side of it the corner falls
        }
        for (int i = from; i < to; i++)
        {
            double a = x[i], l = len[i];
            for (int j = sig.After(a + lo); j < sig.Count && sig.Start[j] < a + l + hi; j++)
            {
                double c = sig.Start[j], d = sig.End[j], m = Math.Min(l, d - c);
                Corner(c - a - l, 1);
                Corner(c - a - l + m, -1);
                Corner(d - a - m, -1);
                Corner(d - a, 1);
            }
        }
        var f = new double[n];
        double s = 0, g = 0, h = 0;
        for (int k = 0; k < n; k++)
        {
            if (k > 0) g += step * s;
            s += slope[k];
            h += level[k];
            f[k] = g + h;
        }
        return f;
    }

    /// <summary>The highest point and how far it stands out of all the others (z-score).</summary>
    static (int At, double Z) Peak(double[] f)
    {
        int k = 0;
        double sum = 0, sq = 0;
        for (int i = 0; i < f.Length; i++)
        {
            if (f[i] > f[k]) k = i;
            sum += f[i];
            sq += f[i] * f[i];
        }
        double mean = sum / f.Length, sd = Math.Sqrt(Math.Max(0, sq / f.Length - mean * mean));
        return (k, sd > 1e-9 ? (f[k] - mean) / sd : 0);
    }

    readonly record struct Fit(double Ratio, double Offset, double Z);

    /// <summary>The best frame-rate ratio and offset for the whole track, within ±300 s, and its z against every other offset.</summary>
    static Fit Global(Cue[] cues, Spans sig)
    {
        var len = cues.Select(c => c.End - c.Start).ToArray();
        int n = (int)Math.Round(2 * MaxLag / Step) + 1;
        // Each frame rate on its own core: a 2-hour film's seven searches take a few tenths of a second, not seconds.
        var fits = new Fit[Ratios.Length];
        Parallel.For(0, Ratios.Length, i =>
        {
            double r = Ratios[i];
            var f = Curve(cues.Select(c => r * c.Start).ToArray(), len, 0, cues.Length, sig, -MaxLag, Step, n);
            var (k, z) = Peak(f);
            fits[i] = new Fit(r, -MaxLag + k * Step, z);
        });
        Fit plain = fits[0], other = fits.Skip(1).MaxBy(f => f.Z);
        var pick = other.Z > plain.Z + OtherRateZ ? other : plain;
        var x = cues.Select(c => pick.Ratio * c.Start).ToArray();
        return pick with { Offset = Fine(x, len, 0, cues.Length, sig, pick.Offset) };
    }

    /// <summary>The offset to 10 ms near <paramref name="around"/>: the middle of the top of the curve, which is often flat.</summary>
    static double Fine(double[] x, double[] len, int from, int to, Spans sig, double around, double half = 0.3)
    {
        int n = (int)Math.Round(2 * half / FineStep) + 1;
        double lo = around - half, total = 0;
        for (int i = from; i < to; i++) total += len[i];
        var f = Curve(x, len, from, to, sig, lo, FineStep, n);
        var (k, _) = Peak(f);
        int a = k, b = k;
        while (a > 0 && f[a - 1] >= f[k] - total * 0.001) a--;
        while (b < n - 1 && f[b + 1] >= f[k] - total * 0.001) b++;
        return Math.Round(lo + (a + b) / 2.0 * FineStep, 3);
    }

    sealed record Piece(int From, int To, double Offset);

    /// <summary>
    /// The track cut into pieces, each with its own offset near the whole track's (alass-like): the most overlap with speech
    /// less a penalty per cut, over blocks of lines, then each cut moved to the best line and each offset found to 10 ms.
    /// A piece whose lines line up clearly further off (a track for another cut, after a scene the file lacks or has more of)
    /// is cut again with offsets near there too.
    /// </summary>
    static List<Piece> Cut(double[] x, double[] len, Cue[] cues, Spans sig, double offset)
    {
        int n = cues.Length;
        if (n < 2 * PieceLines) return new() { new(0, n, Fine(x, len, 0, n, sig, offset)) };
        int g = Math.Max(10, (n + 149) / 150), blocks = (n + g - 1) / g; // 150 blocks at most: their pairs are the cost
        int k = (int)Math.Round(2 * PieceRange / PieceStep) + 1;
        int Line(int b) => Math.Min(n, b * g);
        bool Valid(int a, int b) => Line(b) - Line(a) >= PieceLines;
        if (!Valid(0, blocks)) return new() { new(0, n, Fine(x, len, 0, n, sig, offset)) };
        double Heard(int i, double o) => sig.Overlap(x[i] + o, x[i] + len[i] + o);
        double Fit(Piece p, double o) => Enumerable.Range(p.From, p.To - p.From).Sum(i => Heard(i, o));
        double Aside(int i, double o) => ChanceAside.Sum(d => Heard(i, o - d) + Heard(i, o + d)) / (2 * ChanceAside.Length);
        double Gain(int i, double o) => Heard(i, o) - Chance * Aside(i, o); // how much better than chance a line fits there

        // Each cut to the line where it fits best, within the blocks on either side of it, with the lines kept in order: a piece
        // moved back past the one before it starts only after a gap that leaves it room (90 s for one 90 s late). Then each
        // piece's offset to 10 ms.
        List<Piece> Recut(List<Piece> pieces)
        {
            for (int i = 1; i < pieces.Count; i++)
            {
                Piece a = pieces[i - 1], b = pieces[i];
                int from = Math.Max(a.From + PieceLines, b.From - g), to = Math.Min(b.To - PieceLines, b.From + g);
                if (from >= to) continue;
                bool InOrder(int t) => x[t - 1] + a.Offset <= x[t] + b.Offset;
                double sum = 0, top = double.NegativeInfinity, any = double.NegativeInfinity;
                int cut = b.From, fits = b.From;
                // sum: lines from..t-1 at a's offset and t..to at b's, relative to all at b's.
                for (int t = from; t <= to; t++)
                {
                    if (t > from) sum += Heard(t - 1, a.Offset) - Heard(t - 1, b.Offset);
                    if (sum > any) (any, fits) = (sum, t);
                    if (sum > top && InOrder(t)) (top, cut) = (sum, t);
                }
                // None in order near it: the detection was deaf for a while beside the cut (music, screams), and those lines
                // went with the side they fit by chance. The nearest cut in order further off, if the lines it moves fit no
                // better than a few seconds either side, as chance does (lines where they belong fit far better); else the cut
                // where the lines fit best, not the blocks' (a part moved back took a few of the lines before it along).
                if (double.IsNegativeInfinity(top))
                {
                    int? later = null, earlier = null;
                    double over = 0;
                    for (int t = b.From + 1; t <= b.To - PieceLines && x[t - 1] - x[b.From] <= ScanSeconds; t++)
                    {
                        over += Gain(t - 1, b.Offset);
                        if (over > ChanceSlack * Math.Sqrt(t - b.From)) break;
                        if (InOrder(t)) { later = t; break; }
                    }
                    over = 0;
                    for (int t = b.From - 1; t >= a.From + PieceLines && x[b.From - 1] - x[t] <= ScanSeconds; t--)
                    {
                        over += Gain(t, a.Offset);
                        if (over > ChanceSlack * Math.Sqrt(b.From - t)) break;
                        if (InOrder(t)) { earlier = t; break; }
                    }
                    cut = later is { } l && (earlier is not { } e || l - b.From <= b.From - e) ? l : earlier ?? fits;
                }
                pieces[i - 1] = a with { To = cut };
                pieces[i] = b with { From = cut };
            }
            return pieces.Select(p => p with { Offset = Fine(x, len, p.From, p.To, sig, p.Offset) }).ToList();
        }

        // The pieces, each with an offset within ±20 s of one of these.
        List<Piece> Pieces(List<double> around)
        {
            // sums[b][w·k + j]: the overlap of blocks 0..b-1 at offset around[w] - 20 + j·step.
            int m = around.Count * k;
            double Offset(int j) => around[j / k] - PieceRange + j % k * PieceStep;
            var sums = new double[blocks + 1][];
            sums[0] = new double[m];
            for (int b = 0; b < blocks; b++)
            {
                sums[b + 1] = (double[])sums[b].Clone();
                for (int w = 0; w < around.Count; w++)
                {
                    var c = Curve(x, len, b * g, Math.Min(n, (b + 1) * g), sig, around[w] - PieceRange, PieceStep, k);
                    for (int j = 0; j < k; j++) sums[b + 1][w * k + j] += c[j];
                }
            }
            var score = new double[blocks + 1, blocks + 1];
            var at = new int[blocks + 1, blocks + 1];
            for (int a = 0; a < blocks; a++)
                for (int b = a + 1; b <= blocks; b++)
                {
                    if (!Valid(a, b)) continue;
                    int top = 0;
                    for (int j = 1; j < m; j++) if (sums[b][j] - sums[a][j] > sums[b][top] - sums[a][top]) top = j;
                    score[a, b] = sums[b][top] - sums[a][top];
                    at[a, b] = top;
                }
            // best[p, b]: the most overlap blocks 0..b-1 can have in p pieces, less the cuts' penalty.
            var best = new double[MaxPieces + 1, blocks + 1];
            var back = new int[MaxPieces + 1, blocks + 1];
            for (int p = 0; p <= MaxPieces; p++) for (int b = 0; b <= blocks; b++) best[p, b] = double.NegativeInfinity;
            for (int b = 1; b <= blocks; b++) if (Valid(0, b)) best[1, b] = score[0, b];
            for (int p = 2; p <= MaxPieces; p++)
                for (int b = 2; b <= blocks; b++)
                    for (int a = 1; a < b; a++)
                    {
                        if (double.IsNegativeInfinity(best[p - 1, a]) || !Valid(a, b)) continue;
                        double v = best[p - 1, a] + score[a, b] - SplitPenalty;
                        if (v > best[p, b]) (best[p, b], back[p, b]) = (v, a);
                    }
            int count = 1;
            for (int p = 2; p <= MaxPieces; p++) if (best[p, blocks] > best[count, blocks]) count = p;
            var edges = new List<int> { blocks };
            for (int p = count, b = blocks; p > 1; p--) edges.Insert(0, b = back[p, b]);
            edges.Insert(0, 0);
            var pieces = new List<Piece>();
            for (int i = 0; i + 1 < edges.Count; i++) pieces.Add(new(Line(edges[i]), Line(edges[i + 1]), Offset(at[edges[i], edges[i + 1]])));
            return Recut(pieces);
        }

        // How much of the time the detection hears speech where lines [from, to) are (moved by the whole track's offset).
        double Speech(int from, int to)
        {
            double a = x[from] + offset, b = x[to - 1] + len[to - 1] + offset;
            return b > a ? sig.Overlap(a, b) / (b - a) : 0;
        }
        double usual = Speech(0, n);
        // A part far off must line up sharply there, and be where the detection hears speech as it does elsewhere: lines it
        // was deaf to (music, screams, the opening song) give no sign they're misplaced, and line up far off by chance as
        // well as anywhere (the cold open and opening song of one of his episodes, sharply at +207 s).
        bool Proven(double sharp, int from, int to) => sharp >= FarZ && Speech(from, to) >= HeardThere * usual;

        var around = new List<double> { offset };
        var pieces = Pieces(around);
        // Parts that line up sharply more than 20 s from the rest are out of the pieces' reach: their lines fit nowhere within
        // it, so they were left inside a piece near the rest. Every stretch of 40 lines is looked at within 15 minutes, and the
        // pieces: each such part is cut again with offsets near where it lines up too. A stretch's overlap is the sum of its
        // lines', so each 10 lines' is found once, and the stretches share the cores (a 2-hour film's 250 in a few tenths of a
        // second, not seconds).
        int wide = (int)Math.Round(2 * FarLag / ChunkStep) + 1;
        double lo = offset - FarLag;
        var tens = new double[n / ChunkMove][];
        Parallel.For(0, tens.Length, b => tens[b] = Curve(x, len, b * ChunkMove, (b + 1) * ChunkMove, sig, lo, ChunkStep, wide));
        double[] Over(int from, int to)
        {
            int b0 = (from + ChunkMove - 1) / ChunkMove, b1 = Math.Max(b0, to / ChunkMove);
            var f = new double[wide];
            void Add(double[] c) { for (int j = 0; j < wide; j++) f[j] += c[j]; }
            if (from < b0 * ChunkMove) Add(Curve(x, len, from, Math.Min(to, b0 * ChunkMove), sig, lo, ChunkStep, wide));
            if (Math.Max(from, b1 * ChunkMove) < to) Add(Curve(x, len, Math.Max(from, b1 * ChunkMove), to, sig, lo, ChunkStep, wide));
            for (int b = b0; b < b1; b++) Add(tens[b]);
            return f;
        }
        var stretches = pieces.Select(p => (p.From, p.To)).Concat(Enumerable.Range(0, Math.Max(0, (n - ChunkLines) / ChunkMove + 1))
            .Select(c => (From: c * ChunkMove, To: c * ChunkMove + ChunkLines))).ToArray();
        // The sharpest within ±300 s, and the sharpest beyond it, which must be sharper: a search three times as wide lines up
        // somewhere by chance as sharply as a part within reach does. Each is a candidate of its own: with only a stretch's
        // sharpest anywhere, at 5, two late parts made in his tracks came out with lines 60-90 s off.
        var sharpest = new (double At, double Sharp, double Need)[stretches.Length][];
        Parallel.For(0, stretches.Length, i =>
        {
            var s = Sharp(Over(stretches[i].From, stretches[i].To), ChunkStep, MaxLag);
            int mid = (wide - 1) / 2, reach = (int)Math.Round(MaxLag / ChunkStep), near = mid, far = 0;
            for (int j = 0; j < wide; j++)
            {
                ref int top = ref Math.Abs(j - mid) <= reach ? ref near : ref far;
                if (s[j] > s[top]) top = j;
            }
            sharpest[i] = new[] { (lo + near * ChunkStep, s[near], FarZ), (lo + far * ChunkStep, s[far], FartherZ) };
        });
        for (int i = 0; i < stretches.Length; i++)
            foreach (var (at, sharp, need) in sharpest[i])
                if (sharp >= need && Math.Abs(at - offset) > PieceRange && Proven(sharp, stretches[i].From, stretches[i].To) &&
                    !around.Any(c => Math.Abs(c - at) <= PieceRange))
                    around.Add(at);
        if (around.Count > 1) pieces = Pieces(around);
        var alone = pieces.Select(p => Alone(x, len, p, sig, offset)).ToList();

        // A piece must line up on its own. Lyrics or a preview that fit somewhere within ±20 s by chance fit better somewhere
        // else entirely (hundreds of seconds away on his files) and don't stand out where they were put (z under 3): they go
        // with the neighbour they fit better. A real piece's lines fit best where it was put, even when songs and a deaf
        // patch of the detection weaken its z. One more than 20 s from the rest, or from the pieces on both sides of it (a
        // few lines of a late part put near the rest by chance), must be proven, also one the fine fit took just past 20 s:
        // how sharply a short part lines up tells where it belongs better than its z (an episode's last 30 lines 20.1 s late).
        bool Far(int i) => Math.Abs(pieces[i].Offset - offset) > PieceRange || i > 0 && i < pieces.Count - 1 &&
            Math.Abs(pieces[i].Offset - pieces[i - 1].Offset) > PieceRange && Math.Abs(pieces[i].Offset - pieces[i + 1].Offset) > PieceRange;
        // Nor may it go where the other pieces' lines already are, half as long as its own or more: a track's lines cover the
        // file's speech once (lines the detection was deaf to lined up by chance 351 s back, on a scene with lines of its own).
        // A scene the file lacks leaves only its own few lines where the part after it goes. Not by how well they fit: 40
        // lines of his tracks fit where they belong only 1.2-1.5 times as well as 2-6 s off (medians), a coin toss there.
        bool Taken(int i)
        {
            Piece p = pieces[i];
            double from = x[p.From] + p.Offset, to = x[p.To - 1] + len[p.To - 1] + p.Offset;
            double there = pieces.Where(q => q != p).Sum(q => Enumerable.Range(q.From, q.To - q.From)
                .Where(j => x[j] + q.Offset >= from && x[j] + len[j] + q.Offset <= to).Sum(j => len[j]));
            return there >= Enumerable.Range(p.From, p.To - p.From).Sum(j => len[j]) / 2;
        }
        bool folded = false;
        while (pieces.Count > 1)
        {
            // Judged within ±300 s of where it was put, as the parts measured: one may be 15 minutes from the rest.
            var strays = Enumerable.Range(0, pieces.Count).Where(i => Far(i) ? !Proven(Alone(x, len, pieces[i], sig, pieces[i].Offset).Sharp, pieces[i].From, pieces[i].To) || Taken(i)
                : alone[i].Z < NoMatchZ && Math.Abs(alone[i].Best - pieces[i].Offset) > Elsewhere).ToList();
            if (strays.Count == 0) break;
            int w = strays.MinBy(i => alone[i].Z);
            int into = w == 0 ? 1 : w == pieces.Count - 1 || Fit(pieces[w], pieces[w - 1].Offset) >= Fit(pieces[w], pieces[w + 1].Offset) ? w - 1 : w + 1;
            int first = Math.Min(w, into);
            pieces[first] = new(pieces[first].From, pieces[first + 1].To, Fine(x, len, pieces[first].From, pieces[first + 1].To, sig, pieces[into].Offset));
            alone[first] = Alone(x, len, pieces[first], sig, offset);
            pieces.RemoveAt(first + 1);
            alone.RemoveAt(first + 1);
            folded = true;
        }
        // A stray goes with the side its lines fit by chance, which may leave the rest out of order: the cuts again.
        return folded ? Recut(pieces) : pieces;
    }

    /// <summary>
    /// A piece's lines at every offset within ±300 s of <paramref name="around"/>: how far its own offset stands out, where they
    /// fit best, and how sharply they line up at its offset.
    /// </summary>
    sealed record Lone(double Z, double Best, double Sharp);

    static Lone Alone(double[] x, double[] len, Piece p, Spans sig, double around)
    {
        int n = (int)Math.Round(2 * MaxLag / Step) + 1;
        double lo = around - MaxLag;
        var f = Curve(x, len, p.From, p.To, sig, lo, Step, n);
        var (top, _) = Peak(f);
        double mean = f.Average(), sd = Math.Sqrt(f.Average(v => (v - mean) * (v - mean)));
        int at = Math.Clamp((int)Math.Round((p.Offset - lo) / Step), 0, n - 1);
        return new(sd > 1e-9 ? (f[at] - mean) / sd : 0, lo + top * Step, Sharp(f, Step)[at]);
    }

    /// <summary>
    /// How sharply lines line up at each offset, as z-scores over all of them (or those near the middle): the overlap there
    /// less the mean overlap 2-6 s either side. Lines line up where they belong within a second or so, while chance and the
    /// speech's own ebb and flow rise and fall over many seconds (0 at the ends, where the sides don't fit).
    /// </summary>
    static double[] Sharp(double[] f, double step, double within = double.PositiveInfinity)
    {
        int n = f.Length, a = (int)Math.Round(SharpNear / step), b = (int)Math.Round(SharpFar / step);
        var s = new double[n];
        if (n <= 2 * b) return s;
        var p = new double[n + 1];
        for (int i = 0; i < n; i++) p[i + 1] = p[i] + f[i];
        // Scored against the offsets within `within` of the middle only, as the thresholds were measured: further off the
        // lines move over other parts of the file or past its ends, and scored over all 15 minutes three late parts made in
        // his tracks were left late.
        double mid = (n - 1) / 2.0, half = within / step, sum = 0, sq = 0;
        int count = 0;
        for (int i = b; i < n - b; i++)
        {
            s[i] = f[i] - (p[i - a + 1] - p[i - b] + p[i + b + 1] - p[i + a]) / (2 * (b - a + 1));
            if (Math.Abs(i - mid) > half) continue;
            sum += s[i];
            sq += s[i] * s[i];
            count++;
        }
        double mean = sum / count, sd = Math.Sqrt(Math.Max(0, sq / count - mean * mean));
        for (int i = b; i < n - b; i++) s[i] = sd > 1e-9 ? (s[i] - mean) / sd : 0;
        return s;
    }

    /// <summary>
    /// A new track with every line moved by its piece (signs, songs and notes with the lines around them): Start and End only,
    /// each line as long as it was, never before 0. A piece starts halfway through the gap before its first line.
    /// </summary>
    static SubtitleDoc Retime(SubtitleDoc doc, Cue[] cues, List<Piece> pieces, double ratio)
    {
        var starts = new double[pieces.Count];
        starts[0] = double.NegativeInfinity;
        for (int p = 1; p < pieces.Count; p++)
        {
            Cue last = cues[pieces[p].From - 1], next = cues[pieces[p].From];
            starts[p] = last.End < next.Start ? (last.End + next.Start) / 2 : next.Start;
        }
        var d = doc.Clone();
        foreach (var e in d.Events)
        {
            double s = e.Start.TotalSeconds, length = (e.End - e.Start).TotalSeconds;
            int p = pieces.Count - 1;
            while (p > 0 && s < starts[p]) p--;
            if (ratio == 1 && pieces[p].Offset == 0) continue; // kept where it was, to the tick
            double at = ratio * s + pieces[p].Offset;
            e.Start = TimeSpan.FromMilliseconds(Math.Round(Math.Max(0, at) * 1000));
            e.End = TimeSpan.FromMilliseconds(Math.Round(Math.Max(0, at + length) * 1000));
        }
        return d;
    }

    /// <summary>
    /// Speech of a second or more (pauses under 0.3 s inside it) with no line over it: a song or a sign over it counts as
    /// covered (singing is speech to the voice detection).
    /// </summary>
    static List<Span> Missing(SubtitleDoc d, Spans voice)
    {
        var shown = d.Events.Where(e => !e.IsComment && e.End > e.Start).Select(e => (S: e.Start.TotalSeconds, E: e.End.TotalSeconds)).OrderBy(c => c.S).ToArray();
        var stretches = Spans.Of(voice.Start.Zip(voice.End), SpeechGap);
        var o = new List<Span>();
        int next = 0;
        double reach = double.NegativeInfinity; // the latest end of the lines that start before this stretch ends
        for (int j = 0; j < stretches.Count; j++)
        {
            double a = stretches.Start[j], b = stretches.End[j];
            for (; next < shown.Length && shown[next].S < b; next++) reach = Math.Max(reach, shown[next].E);
            if (b - a >= MissingSeconds && reach <= a) o.Add(new(a, b));
        }
        return o;
    }

    /// <summary>
    /// Runs of three or more dialogue lines in a row with no speech (nor a line of the reference) within a second of any of
    /// them, longer than the detection's own misses (shouts over music, whispers) would make by chance in this track, and only
    /// where the silence can be trusted. The detection alone hears nobody for half a minute under music or screams, so it
    /// judges only a short run with someone heard just before and just after it. A checked reference with no line there
    /// either judges a stretch up to half a minute (not a song's length).
    /// </summary>
    static List<SubEvent> Extra(SubtitleDoc d, bool[] spoken, Spans voice, Spans? reference)
    {
        var lines = d.Events.Where((e, i) => spoken[i]).OrderBy(e => e.Start).ToList();
        bool Heard(SubEvent e)
        {
            double a = e.Start.TotalSeconds - ExtraNear, b = e.End.TotalSeconds + ExtraNear;
            return voice.Any(a, b) || reference?.Any(a, b) == true;
        }
        var heard = lines.Select(Heard).ToArray();
        int n = lines.Count;
        double p = n == 0 ? 0 : heard.Count(h => !h) / (double)n;
        // The shortest run the detection's misses alone would make in fewer than one track in 20.
        int shortest = p >= 1 ? int.MaxValue : p <= 0 ? ExtraRun : Math.Max(ExtraRun, (int)Math.Ceiling(Math.Log(ByChance / n) / Math.Log(p)));
        var o = new List<SubEvent>();
        for (int i = 0, j; i < n; i = j)
        {
            for (j = i + 1; !heard[i] && j < n && !heard[j]; j++) { }
            if (heard[i] || j - i < shortest) continue;
            var run = lines.GetRange(i, j - i);
            double a = run[0].Start.TotalSeconds, b = run.Max(e => e.End.TotalSeconds);
            int before = voice.After(a), after = voice.After(b);
            double from = before > 0 ? voice.End[before - 1] : double.NegativeInfinity, to = after < voice.Count ? voice.Start[after] : double.PositiveInfinity;
            if (reference is null ? a - from <= Listening && to - b <= Listening && b - a <= ShortRun : to - from <= DeafGap) o.AddRange(run);
        }
        return o;
    }

    static string Z(double z) => z.ToString("0.0", CultureInfo.InvariantCulture);
    static string Off(double s, string format = "0.00") => s.ToString($"+{format};-{format};+{format}", CultureInfo.InvariantCulture);
}
