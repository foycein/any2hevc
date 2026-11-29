using System.Text.RegularExpressions;

namespace Any2Hevc;

/// <summary>Something in the library worth the user's attention. Nothing here changes files: it's a report.</summary>
public sealed record Problem(string Kind, string Text, IReadOnlyList<string> Paths);

/// <summary>
/// Spots problem files: two copies of the same movie or episode, sources too poor to look good, files still
/// missing subtitles, files whose original language is unknown. Used by the chat and the "needs you" list.
/// </summary>
public static class Problems
{
    public const string Duplicate = "duplicate", LowQuality = "low-quality", Sd = "sd", MissingSubs = "missing-subtitles", UnknownLanguage = "unknown-language";

    static readonly Regex Episode = new(@"\bS(\d{1,2})[ ._-]?E(\d{1,3})|\b(\d{1,2})x(\d{2,3})\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    // Plex extras, multi-part movies and editions are meant to sit next to the main file.
    static readonly Regex ExtraFolder = new(@"^(extras?|featurettes?|behind[ ._-]the[ ._-]scenes|deleted[ ._-]scenes|interviews?|scenes|shorts?|trailers?|others?|bonus|samples?)$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);
    static readonly Regex ExtraSuffix = new(@"-(behindthescenes|deleted|featurette|interview|scene|short|trailer|other|sample)$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    static readonly Regex Stacked = new(@"[ _.\-\[(](cd|dvd|part|pt|disc|disk)[ _.\-]?\d", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    static readonly Regex Edition = new(@"\{edition-|director'?s[ ._-]cut|extended|theatrical|unrated|uncut|final[ ._-]cut|imax|remastered",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);
    // "Title (2010)": the year in brackets (a bare number may be the title itself, like 1917 or 2012).
    static readonly Regex Year = new(@"^(.*?[\[(](19|20)\d{2}[\])])", RegexOptions.Compiled);
    static readonly Regex Quality = new(@"[ ._\-\[(](2160p|1080p|720p|576p|480p|4k|uhd|bluray|blu-ray|bdrip|brrip|web-?dl|webrip|hdtv|dvdrip|remux|x26[45]|h\.?26[45]|hevc|avc)\b.*$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    static bool IsExtra(string path)
    {
        var dir = Path.GetFileName(Path.GetDirectoryName(path)) ?? "";
        return ExtraFolder.IsMatch(dir) || ExtraSuffix.IsMatch(Path.GetFileNameWithoutExtension(path));
    }

    /// <summary>What makes two files in one folder the same thing: the episode number, or the title (and year).</summary>
    internal static string? SameAs(string path)
    {
        var name = Path.GetFileNameWithoutExtension(path);
        if (Stacked.IsMatch(name) || Edition.IsMatch(name)) return null;
        var dir = Path.GetDirectoryName(path)!.ToLowerInvariant();
        var ep = Episode.Match(name);
        if (ep.Success)
        {
            int season = int.Parse(ep.Groups[1].Success ? ep.Groups[1].Value : ep.Groups[3].Value);
            int episode = int.Parse(ep.Groups[2].Success ? ep.Groups[2].Value : ep.Groups[4].Value);
            return $"{dir}|S{season}E{episode}";
        }
        var y = Year.Match(name);
        var title = y.Success ? y.Groups[1].Value : Quality.Replace(name, "");
        title = Regex.Replace(title.ToLowerInvariant(), @"[\s._\-\[\]()]+", " ").Trim();
        return title.Length == 0 ? null : $"{dir}|{title}";
    }

    /// <summary>Bits per pixel per frame: how starved the picture is, whatever its size.</summary>
    static double? Density(MediaInfo m)
    {
        if (m.Width <= 0 || m.Height <= 0 || m.Duration <= 0) return null;
        double rate = m.VideoBitrate > 0 ? m.VideoBitrate : m.Size * 8.0 / m.Duration * 0.85;
        double fps = Verifier.FrameRate(m.FrameRate) is > 1 and < 300 and var f ? f : 24;
        return rate / (m.Width * (double)m.Height * fps);
    }

    public static List<Problem> Find(IEnumerable<Job> jobs, History? history = null)
    {
        var list = jobs.ToList();
        var found = new List<Problem>();

        foreach (var g in list.Where(j => !IsExtra(j.Path)).GroupBy(j => SameAs(j.Path)).Where(g => g.Key is not null && g.Count() > 1))
        {
            var files = g.OrderByDescending(j => j.Media?.Size ?? 0).ToList();
            bool episode = g.Key!.Contains("|S") && Episode.IsMatch(Path.GetFileName(files[0].Path));
            found.Add(new Problem(Duplicate,
                $"{files.Count} copies of the same {(episode ? "episode" : "movie")}: " +
                string.Join(", ", files.Select(j => $"{Path.GetFileName(j.Path)} ({Tools.Size(j.Media?.Size ?? 0)})")),
                files.Select(j => j.Path).ToList()));
        }

        foreach (var j in list.Where(j => j.Media is { Duration: > 600 } && !IsExtra(j.Path)))
        {
            var m = j.Media!;
            if (m.Height is > 0 and < 576 && m.Width < 1000)
            {
                found.Add(new Problem(Sd, $"Only standard definition ({m.Width}x{m.Height}): {Path.GetFileName(j.Path)}", new[] { j.Path }));
                continue;
            }
            // Our own encodes are small on purpose; judge only what came in.
            if (m.EncodedByUs || Density(m) is not double d) continue;
            bool modern = m.VideoCodec is "hevc" or "av1" or "vp9";
            if (d < (modern ? 0.012 : 0.022))
            {
                double mbps = (m.VideoBitrate > 0 ? m.VideoBitrate : m.Size * 8.0 / m.Duration) / 1e6;
                found.Add(new Problem(LowQuality, $"Very low quality source ({mbps:0.0} Mbps for {m.Height}p): {Path.GetFileName(j.Path)}", new[] { j.Path }));
            }
        }

        if (history is not null)
        {
            // A converted file's record is under its new name (.mp4 → .mkv).
            var missing = list.Select(j => (j, rec: history.Peek(j.NewPath ?? j.Path))).Where(x => x.rec?.MissingSubs is { Count: > 0 }).ToList();
            foreach (var lang in missing.SelectMany(x => x.rec!.MissingSubs!).Distinct())
            {
                var paths = missing.Where(x => x.rec!.MissingSubs!.Contains(lang)).Select(x => x.j.NewPath ?? x.j.Path).ToList();
                found.Add(new Problem(MissingSubs, $"{paths.Count} file(s) still without {Languages.Name(lang)} subtitles (retried automatically)", paths));
            }
        }

        var unknown = list.Where(j => j.Plan?.OriginalUnknown == true).Select(j => j.Path).ToList();
        if (unknown.Count > 0)
            found.Add(new Problem(UnknownLanguage, $"{unknown.Count} file(s) where the original language couldn't be told, so every audio track was kept", unknown));
        return found;
    }
}
