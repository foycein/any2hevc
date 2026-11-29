using System.Text.RegularExpressions;

namespace Any2Hevc;

/// <summary>One audio track in the output.</summary>
/// <param name="Index">Absolute stream index in the source.</param>
/// <param name="Convert">Re-encode to E-AC-3 (lossless or very large source track); otherwise copied untouched.</param>
/// <param name="Channels">Output channels when converting (E-AC-3 tops out at 5.1).</param>
/// <param name="Bitrate">Output bitrate in bits/s when converting.</param>
public sealed record AudioPlan(int Index, string Language, bool Convert, int Channels, int Bitrate, string Title);

/// <summary>One subtitle track in the output.</summary>
/// <param name="Role">Full, Forced or Source (kept only until an English / Arabic one exists).</param>
public sealed record SubtitlePlan(int Index, string Language, SubtitleRole Role, bool Default, bool ToSrt, string Title, bool HearingImpaired);

public enum SubtitleRole { Full, Forced, Source }

/// <summary>Which streams of a file are kept, converted or dropped, and why.</summary>
public sealed class TrackPlan
{
    public List<AudioPlan> Audio { get; } = new();
    public List<SubtitlePlan> Subtitles { get; } = new();
    /// <summary>Attachments kept (fonts needed by styled subtitles).</summary>
    public List<int> Attachments { get; } = new();
    /// <summary>Plain-English notes for the log: what was dropped and why.</summary>
    public List<string> Notes { get; } = new();
    /// <summary>The configured subtitle languages that are still missing (to be made by the subtitle pipeline).</summary>
    public List<string> MissingSubtitles { get; } = new();
    /// <summary>The original language could not be determined, so no audio was removed.</summary>
    public bool OriginalUnknown { get; set; }
}

/// <summary>The rules for what a finished file contains.</summary>
public sealed class TrackRules
{
    /// <summary>Keep only the original-language audio (dubs removed). When the original language is unknown nothing is removed.</summary>
    public bool OriginalAudioOnly { get; init; } = true;
    /// <summary>Drop commentary, audio description and isolated-score tracks.</summary>
    public bool RemoveCommentary { get; init; } = true;
    /// <summary>Re-encode lossless audio (TrueHD, DTS-HD MA, FLAC, PCM) to E-AC-3.</summary>
    public bool ShrinkLosslessAudio { get; init; } = true;
    /// <summary>Subtitle languages to keep, first one on by default. Empty: keep every subtitle track as it is.</summary>
    public IReadOnlyList<string> SubtitleLanguages { get; init; } = new[] { Languages.English, Languages.Arabic };
    /// <summary>Keep other-language subtitles while a wanted language is missing, as translation sources.</summary>
    public bool KeepSourcesWhileMissing { get; init; } = true;
    /// <summary>Keep one other-language subtitle per language even with nothing missing: the subtitle workshop drops them once
    /// every wanted language is trusted and checked (with speech to check against).</summary>
    public bool KeepSources { get; init; }
    /// <summary>Drop cover art, extra video angles and data tracks.</summary>
    public bool RemoveEmbeddedJunk { get; init; } = true;
    /// <summary>Output container is MP4 (only text subtitles as mov_text, no attachments); otherwise MKV.</summary>
    public bool Mp4 { get; init; }
}

/// <summary>
/// Decides the output's streams from the probe: original-language audio only (commentary and dubs dropped,
/// lossless shrunk), the wanted subtitle languages (one full track each, plus a forced one), fonts for styled
/// subtitles, nothing else. Pure logic, no I/O, so every rule is unit-tested.
/// </summary>
public static class TrackPlanner
{
    static readonly Regex CommentaryTitle = new(
        @"comment|kommentar|audio\s*desc|descriptive|\bAD\b|narrat(ed|ion|or)|isolated\s*(score|music)|\btrivia\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);
    static readonly Regex ForcedTitle = new(@"forced|foreign|signs|\bsigns\s*&\s*songs\b|\bnon[-\s]?english\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    static readonly Regex SdhTitle = new(@"\bSDH\b|\bCC\b|\bHI\b|hearing|deaf", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>Subtitle codecs Matroska can hold as they are.</summary>
    static readonly HashSet<string> MkvSubtitles = new(StringComparer.OrdinalIgnoreCase)
        { "subrip", "srt", "ass", "ssa", "webvtt", "hdmv_pgs_subtitle", "dvd_subtitle", "dvb_subtitle" };
    /// <summary>Text subtitle codecs that are converted to SRT for Matroska.</summary>
    static readonly HashSet<string> ToSrtCodecs = new(StringComparer.OrdinalIgnoreCase) { "mov_text", "text", "subviewer", "microdvd", "mpl2", "jacosub", "realtext", "sami", "stl", "vplayer", "pjs" };

    public static bool IsCommentary(AudioTrack a) =>
        a.Comment || a.VisualImpaired || CommentaryTitle.IsMatch(a.Title);

    public static TrackPlan Plan(MediaInfo m, string? originalLanguage, TrackRules rules)
    {
        var plan = new TrackPlan();
        PlanAudio(m, Languages.Normalize(originalLanguage), rules, plan);
        PlanSubtitles(m, rules, plan);

        if (!rules.Mp4 && plan.Subtitles.Any(s => m.Subtitles.First(x => x.Index == s.Index).IsStyled))
            plan.Attachments.AddRange(m.Attachments.Where(a => a.IsFont).Select(a => a.Index));
        int droppedAttachments = m.Attachments.Count - plan.Attachments.Count;
        if (droppedAttachments > 0) plan.Notes.Add($"dropped {droppedAttachments} attachment(s) not needed by the kept subtitles");
        if (m.CoverArt > 0) plan.Notes.Add($"dropped {m.CoverArt} cover image(s)");
        if (m.ExtraVideoStreams > 0) plan.Notes.Add($"dropped {m.ExtraVideoStreams} extra video stream(s)");
        if (m.DataStreams > 0) plan.Notes.Add($"dropped {m.DataStreams} data stream(s)");
        return plan;
    }

    // ---------- audio ----------

    static void PlanAudio(MediaInfo m, string original, TrackRules rules, TrackPlan plan)
    {
        if (m.Audio.Count == 0) return;
        var candidates = rules.RemoveCommentary ? m.Audio.Where(a => !IsCommentary(a)).ToList() : m.Audio.ToList();
        foreach (var a in m.Audio.Except(candidates)) plan.Notes.Add($"dropped commentary/description track #{a.Index} \"{a.Title}\"");
        if (candidates.Count == 0) candidates = new() { m.Audio[0] }; // never leave a file silent

        List<AudioTrack> keep;
        if (!rules.OriginalAudioOnly)
        {
            keep = candidates;
        }
        else
        {
            var lang = original;
            if (lang == Languages.Undetermined && candidates.FirstOrDefault(a => a.Original) is { } flagged) lang = flagged.Lang;

            if (lang == Languages.Undetermined)
            {
                // Without knowing the original language every language stays, rather than guessing and deleting the original.
                var languages = candidates.Select(a => a.Lang).Distinct().ToList();
                if (languages.Count > 1)
                {
                    plan.OriginalUnknown = true;
                    plan.Notes.Add("original language unknown: all audio languages kept");
                    keep = BestPerLanguage(candidates);
                }
                else keep = new() { Best(candidates) };
            }
            else
            {
                var matching = candidates.Where(a => Languages.Same(a.Lang, lang)).ToList();
                if (matching.Count == 0)
                {
                    // An untagged track is most likely the original when the tagged ones are other languages.
                    var untagged = candidates.Where(a => a.Lang == Languages.Undetermined).ToList();
                    if (untagged.Count > 0)
                    {
                        matching = untagged;
                        plan.Notes.Add($"no {Languages.Name(lang)} audio tag: kept the untagged track as the original");
                    }
                    else
                    {
                        matching = new() { candidates.FirstOrDefault(a => a.Default) ?? candidates[0] };
                        plan.Notes.Add($"no {Languages.Name(lang)} audio in the file: kept the main track so it isn't silent");
                    }
                }
                keep = new() { BestOf(matching, rules) };
                foreach (var a in candidates.Except(keep))
                    plan.Notes.Add($"dropped audio #{a.Index} ({Languages.Name(a.Lang)}, {a.Codec} {a.Channels}ch)");
            }
        }

        foreach (var a in keep)
        {
            bool convert = rules.ShrinkLosslessAudio && a.IsLossless;
            int channels = Math.Clamp(a.Channels, 1, 6);
            int bitrate = channels >= 6 ? 768_000 : channels >= 3 ? 640_000 : channels == 2 ? 256_000 : 160_000;
            if (convert)
                plan.Notes.Add($"audio #{a.Index} {a.Codec}{(a.Profile.Length > 0 ? " " + a.Profile : "")} {a.Channels}ch -> E-AC-3 {channels}ch {bitrate / 1000} kb/s");
            plan.Audio.Add(new AudioPlan(a.Index, a.Lang, convert, convert ? channels : a.Channels, bitrate, AudioTitle(a, convert ? channels : a.Channels)));
        }
    }

    /// <summary>
    /// The one track to keep among same-language tracks. A lossy Dolby track with enough channels beats converting a
    /// lossless one (no extra generation, and E-AC-3 keeps Atmos when it already has it); otherwise the richest.
    /// </summary>
    static AudioTrack BestOf(List<AudioTrack> tracks, TrackRules rules)
    {
        var best = Best(tracks);
        if (rules.ShrinkLosslessAudio && best.IsLossless)
        {
            var dolby = tracks.Where(a => a.Codec is "eac3" or "ac3" && a.Channels >= Math.Min(best.Channels, 6))
                .OrderByDescending(a => a.Codec == "eac3").ThenByDescending(a => a.Channels).ThenByDescending(a => a.BitRate).FirstOrDefault();
            if (dolby is not null) return dolby;
        }
        return best;
    }

    /// <summary>Most channels, then lossless, then bitrate; the default-flagged one wins a tie.</summary>
    static AudioTrack Best(List<AudioTrack> tracks) =>
        tracks.OrderByDescending(a => Math.Min(a.Channels, 8)).ThenByDescending(a => a.IsLossless)
            .ThenByDescending(a => a.BitRate).ThenByDescending(a => a.Default).ThenBy(a => a.Index).First();

    static List<AudioTrack> BestPerLanguage(List<AudioTrack> tracks) =>
        tracks.GroupBy(a => a.Lang).Select(g => Best(g.ToList())).OrderBy(a => a.Index).ToList();

    static string AudioTitle(AudioTrack a, int channels)
    {
        var layout = channels switch { 1 => "Mono", 2 => "Stereo", 6 => "5.1", 8 => "7.1", var c => $"{c}ch" };
        return $"{Languages.Name(a.Lang)} {layout}";
    }

    // ---------- subtitles ----------

    static bool IsForced(SubtitleTrack s) => s.Forced || ForcedTitle.IsMatch(s.Title);
    static bool IsSdh(SubtitleTrack s) => s.HearingImpaired || SdhTitle.IsMatch(s.Title);
    static bool IsCommentarySub(SubtitleTrack s) => s.Comment || CommentaryTitle.IsMatch(s.Title);

    /// <summary>The title's mark for lines the AI translated, or heard (whisper; "(from audio)" before it was renamed).</summary>
    public const string AiMark = " (AI)", SpeechMark = " (from speech)";
    static readonly Regex AiTitle = new(@"\(AI\)", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    static readonly Regex SpeechTitle = new(@"\(from (?:speech|audio)\)", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>The mark a track's title carries on every later remux: what the AI made stays told from people's.</summary>
    public static string Mark(string title) => AiTitle.IsMatch(title) ? AiMark : SpeechTitle.IsMatch(title) ? SpeechMark : "";

    /// <summary>Lines the AI wrote or heard, not people's (by the title's mark).</summary>
    public static bool IsMachine(string title) => Mark(title).Length > 0;

    static void PlanSubtitles(MediaInfo m, TrackRules rules, TrackPlan plan)
    {
        var usable = new List<SubtitleTrack>();
        foreach (var s in m.Subtitles)
        {
            bool ok = rules.Mp4
                ? s.Codec is "mov_text" or "subrip" or "srt" or "text"
                : MkvSubtitles.Contains(s.Codec) || ToSrtCodecs.Contains(s.Codec);
            if (ok) usable.Add(s);
            else plan.Notes.Add($"dropped subtitle #{s.Index} ({s.Codec}: not supported in the output)");
        }

        if (rules.SubtitleLanguages.Count == 0)
        {
            // No language rule: keep every usable subtitle as it is.
            foreach (var s in usable) plan.Subtitles.Add(Make(s, s.Lang, IsForced(s) ? SubtitleRole.Forced : SubtitleRole.Full, s.Default, rules));
            return;
        }

        var wanted = rules.SubtitleLanguages.Select(Languages.Normalize).Distinct().ToList();
        var chosen = new List<SubtitleTrack>();
        bool first = true;
        foreach (var lang in wanted)
        {
            var mine = usable.Where(s => Languages.Same(s.Lang, lang) && !IsCommentarySub(s)).ToList();
            // People's lines before the AI's.
            var full = mine.Where(s => !IsForced(s)).OrderBy(s => s.IsBitmap).ThenBy(s => IsMachine(s.Title)).ThenByDescending(s => s.IsStyled)
                .ThenBy(IsSdh).ThenByDescending(s => s.Events).ThenByDescending(s => s.Default).ThenBy(s => s.Index).FirstOrDefault();
            var forced = mine.Where(IsForced).OrderBy(s => s.IsBitmap).ThenBy(s => s.Index).FirstOrDefault();
            if (full is not null)
            {
                plan.Subtitles.Add(Make(full, lang, SubtitleRole.Full, first, rules));
                chosen.Add(full);
                // Official Arabic pictures stay beside a text Arabic (made from them, the English or a file next to it): the
                // AI misreads Arabic letters, so the pictures are never replaced by text.
                if (lang == Languages.Arabic && !full.IsBitmap &&
                    mine.Where(s => !IsForced(s) && s.IsBitmap).OrderBy(IsSdh).ThenBy(s => s.Index).FirstOrDefault() is { } pictures)
                {
                    plan.Subtitles.Add(Make(pictures, lang, SubtitleRole.Full, false, rules));
                    chosen.Add(pictures);
                }
            }
            else plan.MissingSubtitles.Add(lang);
            if (forced is not null)
            {
                plan.Subtitles.Add(Make(forced, lang, SubtitleRole.Forced, false, rules));
                chosen.Add(forced);
            }
            first = false;
        }

        // While a wanted language is missing (or not yet checked), other subtitles stay as material to translate from (one per language).
        if (plan.MissingSubtitles.Count > 0 && rules.KeepSourcesWhileMissing || rules.KeepSources)
        {
            var covered = wanted.Except(plan.MissingSubtitles).ToList();
            var sources = usable.Except(chosen).Where(s => !IsCommentarySub(s) && !IsForced(s) && !covered.Contains(s.Lang))
                .GroupBy(s => s.Lang)
                .Select(g => g.OrderBy(s => s.IsBitmap).ThenBy(IsSdh).ThenByDescending(s => s.Events).ThenBy(s => s.Index).First())
                .OrderBy(s => s.Index).ToList();
            foreach (var s in sources) plan.Subtitles.Add(Make(s, s.Lang, SubtitleRole.Source, false, rules));
            chosen.AddRange(sources);
        }
        foreach (var s in usable.Except(chosen))
            plan.Notes.Add($"dropped subtitle #{s.Index} ({Languages.Name(s.Lang)}{(s.Title.Length > 0 ? ", \"" + s.Title + "\"" : "")})");
        // Text before pictures of the same language and role (players take the first).
        var sorted = plan.Subtitles.OrderBy(p => Order(p, wanted)).ThenBy(p => m.Subtitles.First(s => s.Index == p.Index).IsBitmap).ToList();
        plan.Subtitles.Clear();
        plan.Subtitles.AddRange(sorted);
    }

    static int Order(SubtitlePlan p, List<string> wanted)
    {
        int lang = wanted.IndexOf(p.Language);
        if (lang < 0) lang = wanted.Count;
        return lang * 10 + (int)p.Role;
    }

    static SubtitlePlan Make(SubtitleTrack s, string lang, SubtitleRole role, bool isDefault, TrackRules rules)
    {
        bool toSrt = rules.Mp4 ? s.Codec != "mov_text" : ToSrtCodecs.Contains(s.Codec) || s.Codec == "webvtt";
        var name = lang == Languages.Undetermined ? "Unknown" : Languages.Name(lang);
        var title = role switch
        {
            SubtitleRole.Forced => $"{name} (Forced)",
            _ when IsSdh(s) => $"{name} (SDH){Mark(s.Title)}",
            _ => name + Mark(s.Title),
        };
        return new SubtitlePlan(s.Index, lang, role, isDefault && role == SubtitleRole.Full, toSrt, title, IsSdh(s));
    }
}
