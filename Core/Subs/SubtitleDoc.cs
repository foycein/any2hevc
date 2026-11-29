using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Any2Hevc.Subs;

/// <summary>One subtitle event. For ASS, the fields before the text are kept as they were (style, position, layer).</summary>
public sealed class SubEvent
{
    public TimeSpan Start { get; set; }
    public TimeSpan End { get; set; }
    /// <summary>The text: SRT with \n line breaks and HTML-ish tags; ASS with its override tags and \N breaks.</summary>
    public string Text { get; set; } = "";
    /// <summary>ASS only: every field of the Dialogue line except Start, End and Text, in the file's own order.</summary>
    public string[]? AssFields { get; set; }
    /// <summary>ASS Comment line (kept, never shown).</summary>
    public bool IsComment { get; set; }

    public SubEvent Clone() => new() { Start = Start, End = End, Text = Text, AssFields = (string[]?)AssFields?.Clone(), IsComment = IsComment };

    /// <summary>The text people see: tags removed, line breaks as \n.</summary>
    public string Plain => SubtitleDoc.StripTags(Text);
}

/// <summary>
/// A subtitle file in memory: SRT or ASS (styles, positions, fonts and karaoke preserved: only the text of events
/// is ever changed). Reads any encoding, including the common broken ones; writes UTF-8.
/// </summary>
public sealed class SubtitleDoc
{
    public bool IsAss { get; private set; }
    /// <summary>ASS: everything before the events (script info, styles), and after them (fonts, graphics).</summary>
    public string AssHeader { get; private set; } = "";
    public string AssFooter { get; private set; } = "";
    /// <summary>ASS: the Format line's field names, in order.</summary>
    public string[] AssFormat { get; private set; } = Array.Empty<string>();
    public List<SubEvent> Events { get; } = new();

    public SubtitleDoc CloneEmpty(bool asAss) => new()
    {
        IsAss = asAss && IsAss, AssHeader = AssHeader, AssFooter = AssFooter, AssFormat = AssFormat,
    };

    public SubtitleDoc Clone()
    {
        var d = CloneEmpty(IsAss);
        d.Events.AddRange(Events.Select(e => e.Clone()));
        return d;
    }

    // ---------- reading ----------

    static readonly Lazy<bool> CodePages = new(() =>
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        return true;
    });

    /// <summary>
    /// Decodes subtitle bytes: UTF-8 (with or without BOM), UTF-16, else Windows-1256 when it looks Arabic, else
    /// Windows-1252. Text that was UTF-8 read as Windows-1252 ("Ø§Ù„" for Arabic) is repaired.
    /// </summary>
    public static string Decode(byte[] bytes)
    {
        _ = CodePages.Value;
        if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE) return Encoding.Unicode.GetString(bytes, 2, bytes.Length - 2);
        if (bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF) return Encoding.BigEndianUnicode.GetString(bytes, 2, bytes.Length - 2);
        int skip = bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF ? 3 : 0;
        string text;
        try
        {
            text = new UTF8Encoding(false, throwOnInvalidBytes: true).GetString(bytes, skip, bytes.Length - skip);
        }
        catch (DecoderFallbackException)
        {
            // Not UTF-8: many bytes in the Arabic letter range of Windows-1256 means Arabic.
            int high = bytes.Count(b => b >= 0xC1 && b <= 0xFE);
            var cp = high > bytes.Length / 8 ? 1256 : 1252;
            text = Encoding.GetEncoding(cp).GetString(bytes);
        }
        return RepairMojibake(text);
    }

    static readonly Regex Mojibake = new("[ØÙÚÛ][\u0080-\u00BF\u0152\u0153\u0160\u0161\u0178\u017D\u017E\u0192\u02C6\u02DC\u2013-\u203A\u20AC\u2122]", RegexOptions.Compiled);

    /// <summary>UTF-8 Arabic (or accented text) that was once read as Windows-1252 and saved again: decoded back.</summary>
    public static string RepairMojibake(string text)
    {
        if (Mojibake.Matches(text).Count < 3) return text;
        _ = CodePages.Value;
        try
        {
            var bytes = Encoding.GetEncoding(1252, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback).GetBytes(text);
            return new UTF8Encoding(false, true).GetString(bytes);
        }
        catch { return text; }
    }

    public static SubtitleDoc Load(string path) => Parse(Decode(File.ReadAllBytes(path)), Path.GetExtension(path));

    public static SubtitleDoc Parse(string text, string? hint = null)
    {
        text = text.Replace("\r\n", "\n").Replace('\r', '\n');
        bool ass = hint is ".ass" or ".ssa" || text.TrimStart().StartsWith("[Script Info]", StringComparison.OrdinalIgnoreCase);
        return ass ? ParseAss(text) : ParseSrt(text);
    }

    static readonly Regex SrtTime = new(@"(\d{1,2}):(\d{2}):(\d{2})[,.](\d{1,3})\s*-->\s*(\d{1,2}):(\d{2}):(\d{2})[,.](\d{1,3})", RegexOptions.Compiled);

    static TimeSpan T(string h, string m, string s, string f) =>
        new TimeSpan(0, int.Parse(h), int.Parse(m), int.Parse(s), int.Parse(f.PadRight(3, '0')[..3]));

    static SubtitleDoc ParseSrt(string text)
    {
        var doc = new SubtitleDoc();
        var lines = text.Split('\n');
        for (int i = 0; i < lines.Length; i++)
        {
            var m = SrtTime.Match(lines[i]);
            if (!m.Success) continue;
            var body = new List<string>();
            int j = i + 1;
            for (; j < lines.Length; j++)
            {
                if (lines[j].Trim().Length == 0)
                {
                    // A blank line ends the event, unless the next lines are clearly still text (no number + time follows).
                    if (j + 1 < lines.Length && (SrtTime.IsMatch(lines[j + 1]) || (j + 2 < lines.Length && SrtTime.IsMatch(lines[j + 2])))) break;
                    if (j + 1 >= lines.Length || lines[j + 1].Trim().Length == 0) break;
                    if (int.TryParse(lines[j + 1].Trim(), out _) && j + 2 < lines.Length && SrtTime.IsMatch(lines[j + 2])) break;
                    continue;
                }
                if (SrtTime.IsMatch(lines[j])) break;
                body.Add(lines[j].TrimEnd());
            }
            // A trailing event number that belongs to the next event.
            if (body.Count > 0 && j < lines.Length && SrtTime.IsMatch(lines[j]) && int.TryParse(body[^1].Trim(), out _)) body.RemoveAt(body.Count - 1);
            var g = m.Groups;
            doc.Events.Add(new SubEvent
            {
                Start = T(g[1].Value, g[2].Value, g[3].Value, g[4].Value),
                End = T(g[5].Value, g[6].Value, g[7].Value, g[8].Value),
                Text = string.Join("\n", body).Trim('\n'),
            });
            i = j - 1;
        }
        return doc;
    }

    static TimeSpan AssTime(string s)
    {
        var p = s.Trim().Split(':', '.');
        if (p.Length < 4) return TimeSpan.Zero;
        return new TimeSpan(0, int.Parse(p[0]), int.Parse(p[1]), int.Parse(p[2]), int.Parse(p[3].PadRight(2, '0')[..2]) * 10);
    }

    static SubtitleDoc ParseAss(string text)
    {
        var doc = new SubtitleDoc { IsAss = true };
        var header = new StringBuilder();
        var footer = new StringBuilder();
        int section = 0; // 0 = before events, 1 = events, 2 = after
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.TrimEnd();
            if (line.StartsWith('[') && line.EndsWith(']'))
            {
                // '\n', not AppendLine: Windows' "\r\n" would mix line endings with the events written below.
                if (line.Equals("[Events]", StringComparison.OrdinalIgnoreCase)) { section = 1; header.Append(line).Append('\n'); continue; }
                if (section == 1) section = 2;
            }
            switch (section)
            {
                case 0:
                    header.Append(line).Append('\n');
                    break;
                case 1:
                    if (line.StartsWith("Format:", StringComparison.OrdinalIgnoreCase))
                    {
                        doc.AssFormat = line[7..].Split(',').Select(f => f.Trim()).ToArray();
                        header.Append(line).Append('\n');
                    }
                    else if (line.StartsWith("Dialogue:", StringComparison.OrdinalIgnoreCase) || line.StartsWith("Comment:", StringComparison.OrdinalIgnoreCase))
                    {
                        bool comment = line.StartsWith("Comment:", StringComparison.OrdinalIgnoreCase);
                        var body = line[(line.IndexOf(':') + 1)..].TrimStart();
                        if (doc.AssFormat.Length == 0)
                            doc.AssFormat = "Layer, Start, End, Style, Name, MarginL, MarginR, MarginV, Effect, Text".Split(',').Select(f => f.Trim()).ToArray();
                        var parts = body.Split(',', doc.AssFormat.Length);
                        if (parts.Length < doc.AssFormat.Length) continue;
                        int si = Array.FindIndex(doc.AssFormat, f => f.Equals("Start", StringComparison.OrdinalIgnoreCase));
                        int ei = Array.FindIndex(doc.AssFormat, f => f.Equals("End", StringComparison.OrdinalIgnoreCase));
                        doc.Events.Add(new SubEvent
                        {
                            Start = AssTime(parts[si]), End = AssTime(parts[ei]), Text = parts[^1], AssFields = parts[..^1], IsComment = comment,
                        });
                    }
                    break;
                default:
                    footer.Append(line).Append('\n');
                    break;
            }
        }
        doc.AssHeader = header.ToString();
        doc.AssFooter = footer.ToString().TrimEnd('\n', '\r') is { Length: > 0 } f ? f + "\n" : "";
        return doc;
    }

    // ---------- writing ----------

    static string SrtStamp(TimeSpan t) => $"{(int)t.TotalHours:00}:{t.Minutes:00}:{t.Seconds:00},{t.Milliseconds:000}";
    static string AssStamp(TimeSpan t) => $"{(int)t.TotalHours}:{t.Minutes:00}:{t.Seconds:00}.{t.Milliseconds / 10:00}";

    public string ToSrt()
    {
        var sb = new StringBuilder();
        var seen = new HashSet<(TimeSpan, TimeSpan, string)>();
        int n = 1;
        foreach (var e in Events.Where(e => !e.IsComment).OrderBy(e => e.Start))
        {
            var text = IsAss ? AssToSrtText(e) : e.Text;
            // A sign drawn in layers (its border, then its fill) is one subtitle.
            if (text.Trim().Length == 0 || !seen.Add((e.Start, e.End, text))) continue;
            sb.Append(n++).Append('\n').Append(SrtStamp(e.Start)).Append(" --> ").Append(SrtStamp(e.End)).Append('\n');
            sb.Append(text.Trim('\n')).Append("\n\n");
        }
        return sb.ToString();
    }

    public string ToAss()
    {
        if (!IsAss) throw new InvalidOperationException("Not an ASS document");
        var sb = new StringBuilder(AssHeader);
        int si = Array.FindIndex(AssFormat, f => f.Equals("Start", StringComparison.OrdinalIgnoreCase));
        int ei = Array.FindIndex(AssFormat, f => f.Equals("End", StringComparison.OrdinalIgnoreCase));
        foreach (var e in Events)
        {
            var fields = (string[])e.AssFields!.Clone();
            fields[si] = AssStamp(e.Start);
            fields[ei] = AssStamp(e.End);
            sb.Append(e.IsComment ? "Comment: " : "Dialogue: ").Append(string.Join(',', fields)).Append(',').Append(e.Text).Append('\n');
        }
        if (AssFooter.Length > 0) sb.Append('\n').Append(AssFooter);
        return sb.ToString();
    }

    public void Save(string path) => File.WriteAllText(path, IsAss && path.EndsWith(".ass", StringComparison.OrdinalIgnoreCase) ? ToAss() : ToSrt(),
        new UTF8Encoding(true));

    /// <summary>An SRT formatting tag (&lt;i&gt;, &lt;b&gt;, &lt;u&gt;, &lt;font …&gt;; match it ignoring case). "&lt;Busan, 1987&gt;" or "&lt;3" is words.</summary>
    public const string HtmlTagPattern = @"</?(?:i|b|u|font)(?=[\s/>])[^>]*>";
    static readonly Regex AssTag = new(@"\{[^}]*\}", RegexOptions.Compiled);
    static readonly Regex HtmlTag = new(HtmlTagPattern, RegexOptions.IgnoreCase | RegexOptions.Compiled);
    static readonly Regex Align = new(@"\\an(\d)|\\a(\d+)", RegexOptions.Compiled);
    static readonly Regex Place = new(@"\\(?:pos|move)\(\s*-?[\d.]+\s*,\s*(-?[\d.]+)", RegexOptions.Compiled);

    public static string StripTags(string text) =>
        HtmlTag.Replace(AssTag.Replace(text, ""), "").Replace("\\N", "\n").Replace("\\n", "\n").Replace("\\h", " ").Trim();

    /// <summary>
    /// An ASS event as SRT text: tags removed, italics kept where they are ("It's {\i1}your{\i0} fault"), and signs placed
    /// at the top of the screen ({\an8}) so they never land on top of the dialogue.
    /// </summary>
    string AssToSrtText(SubEvent e)
    {
        if (IsTemplated(e)) return ""; // one syllable per line: a column of them in the SRT
        bool Italic(string? style) => style is not null && Styles.TryGetValue(style, out var s) && s.Italic;
        bool baseItalic = Italic(StyleOf(e)), on = false;
        var sb = new StringBuilder();
        void Set(bool italic) { if (italic != on) sb.Append(italic ? "<i>" : "</i>"); on = italic; }
        Set(baseItalic);
        foreach (var part in Regex.Split(NoDrawings(e.Text), @"(\{[^}]*\})"))
            if (!part.StartsWith('{')) sb.Append(part.Replace("\\N", "\n").Replace("\\n", "\n").Replace("\\h", " "));
            // \i1 on, \i0 off, a bare \i or a \r back to the style's (\rName: that style's). \iclip is no italic.
            else foreach (Match m in Regex.Matches(part, @"\\i(\d*)(?![a-z])|\\r([^\\}]*)"))
                Set(m.Value[1] == 'r' ? (m.Groups[2].Length > 0 ? Italic(m.Groups[2].Value.Trim()) : baseItalic) :
                    m.Groups[1].Value is "1" || m.Groups[1].Value is not "0" && baseItalic);
        Set(false);
        var text = Regex.Replace(Regex.Replace(sb.ToString(), @"<i>(\s*)</i>", "$1"), @"</i>(\s*)<i>", "$1");
        // No space at a line's edges, also inside its italics ("{\i1} Hello" is "<i>Hello</i>").
        text = string.Join('\n', text.Split('\n').Select(l => Regex.Replace(Regex.Replace(l, @"^((?:</?i>)*)\s+", "$1"), @"\s+((?:</?i>)*)$", "$1")));
        // Nor an empty line at either end, inside the italics too: "{\i1}What was that?\N{\i0}" is "<i>What was that?</i>".
        text = Regex.Replace(text, @"^(?:</?i>|\n)+|(?:</?i>|\n)+$", m => m.Value.Replace("\n", ""));
        if (StripTags(text).Length == 0) return "";
        return IsTopPositioned(e) ? "{\\an8}" + text : text;
    }

    // A vector drawing (from \p1 to \p0, across any tags in between) is a shape: its commands would show as text.
    static string NoDrawings(string text)
    {
        bool drawing = false;
        return string.Concat(Regex.Split(text, @"(\{[^}]*\})").Select(part =>
        {
            if (!part.StartsWith('{')) return drawing ? "" : part;
            if (Regex.Matches(part, @"\\p(\d)") is { Count: > 0 } p) drawing = p[^1].Groups[1].Value != "0";
            return part;
        }));
    }

    /// <summary>
    /// A sign, off the dialogue line: aligned to the top or the middle (the first \an or old-style \a counts, as players do),
    /// placed by \pos or \move above the bottom quarter whatever its anchor, or a style aligned that way. The SRT puts it at the top.
    /// </summary>
    public bool IsTopPositioned(SubEvent e)
    {
        var a = Align.Match(e.Text);
        if (a.Success && (a.Groups[1].Success ? a.Groups[1].Value[0] >= '4' : int.TryParse(a.Groups[2].Value, out var n) && n >= 5)) return true; // old \a: 1-3 bottom
        if (Place.Match(e.Text) is { Success: true } p && double.TryParse(p.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var y))
            return y < PlayResY * 0.75;
        if (a.Success) return false; // \an1-3 and no position: the dialogue line
        var style = StyleOf(e);
        return style is not null && Styles.TryGetValue(style, out var s) && s.Align is >= 4 and <= 9;
    }

    string? StyleOf(SubEvent e)
    {
        int i = Array.FindIndex(AssFormat, f => f.Equals("Style", StringComparison.OrdinalIgnoreCase));
        return i >= 0 && e.AssFields is { } f && i < f.Length ? f[i].Trim() : null;
    }

    double PlayResY => Regex.Match(AssHeader, @"PlayResY:\s*(\d+)") is { Success: true } m ? double.Parse(m.Groups[1].Value) : 288;

    /// <summary>How many styles the ASS defines: one for a plain SRT that ffmpeg or HandBrake stored as ASS, more when it's styled.</summary>
    public int StyleCount => Styles.Count;

    readonly record struct StyleInfo(int Align, bool Italic);
    Dictionary<string, StyleInfo>? _styles;
    Dictionary<string, StyleInfo> Styles => _styles ??= ReadStyles();

    Dictionary<string, StyleInfo> ReadStyles()
    {
        var d = new Dictionary<string, StyleInfo>(StringComparer.OrdinalIgnoreCase);
        string[]? format = null;
        bool inStyles = false, old = false;
        foreach (var line in AssHeader.Split('\n'))
        {
            var l = line.Trim();
            if (l.StartsWith('[')) { inStyles = l.Contains("Styles", StringComparison.OrdinalIgnoreCase); old = !l.Contains('+'); continue; }
            if (!inStyles) continue;
            if (l.StartsWith("Format:", StringComparison.OrdinalIgnoreCase)) format = l[7..].Split(',').Select(x => x.Trim()).ToArray();
            else if (l.StartsWith("Style:", StringComparison.OrdinalIgnoreCase) && format is not null)
            {
                var p = l[6..].Split(',').Select(x => x.Trim()).ToArray();
                int ni = Array.IndexOf(format, "Name"), ai = Array.IndexOf(format, "Alignment"), ii = Array.IndexOf(format, "Italic");
                if (ni < 0 || ni >= p.Length) continue;
                // [V4 Styles] (SSA) numbers them the old way: 5-7 top, 9-11 middle. As numpad: 7-9 and 4-6.
                int a = ai >= 0 && ai < p.Length && int.TryParse(p[ai], out var v) ? (old ? (v >= 9 ? v - 5 : v >= 5 ? v + 2 : v) : v) : 2;
                d[p[ni]] = new(a, ii >= 0 && ii < p.Length && int.TryParse(p[ii], out var it) && it != 0); // Italic is -1 (or 1) when on
            }
        }
        return d;
    }

    /// <summary>Lines that are drawings or karaoke (\k timing, or a karaoke template's output): not text to translate or clean.</summary>
    public static bool IsDrawingOrKaraoke(SubEvent e) =>
        Regex.IsMatch(e.Text, @"\\p[1-9]") || Regex.IsMatch(e.Text, @"\\[kK][fo]?\d") || IsTemplated(e);

    // Aegisub's karaoke templater writes each syllable as its own line, "fx" in the Effect field (the last before the text).
    static bool IsTemplated(SubEvent e) => e.AssFields is { Length: > 0 } f && f[^1].Trim().Equals("fx", StringComparison.OrdinalIgnoreCase);
}
