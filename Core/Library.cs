using System.Security.Cryptography;
using System.Text.RegularExpressions;

namespace Any2Hevc;

/// <summary>Which files under the library folders are videos to work on, and which are download junk.</summary>
public static class Library
{
    public static readonly HashSet<string> VideoExtensions = new(StringComparer.OrdinalIgnoreCase)
        { ".mkv", ".mp4", ".m4v", ".avi", ".mov", ".wmv", ".ts", ".m2ts", ".mts", ".mpg", ".mpeg", ".flv", ".webm", ".divx", ".ogm", ".vob" };

    /// <summary>Our own in-progress names (current and from the app's old name).</summary>
    public static bool IsOurTemp(string path) =>
        path.Contains(".any2hevc-tmp", StringComparison.OrdinalIgnoreCase) ||
        path.Contains(".plexhevc-tmp", StringComparison.OrdinalIgnoreCase) ||
        path.EndsWith(".any2hevc-revert", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Why this PC can't make <paramref name="probePath"/> (an empty file under one of our temp names, deleted on close),
    /// or null when it can. A NAS may let it read a folder but not change it: on his, the folders Radarr made are writable
    /// only by its container's user, which otherwise shows as "access denied" at the swap, hours of work later.
    /// </summary>
    public static string? WriteDenied(string probePath)
    {
        try
        {
            using (new FileStream(probePath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose)) { }
            return null;
        }
        catch (UnauthorizedAccessException ex) { return ex.Message; }
        catch (IOException) { return null; } // the NAS gone, a name taken: the job's own steps tell
    }

    static readonly Regex SampleName = new(@"(^|[-._ \[(])sample([-._ \])]|$)", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    static readonly HashSet<string> SampleFolders = new(StringComparer.OrdinalIgnoreCase) { "sample", "samples" };
    static readonly HashSet<string> JunkFolders = new(StringComparer.OrdinalIgnoreCase) { "sample", "samples", "screens", "screenshots", "proof" };

    /// <summary>
    /// A release's sample clip: named or foldered "sample", small, and next to the real thing (a video at least ten
    /// times its size in the same folder, or in the parent of a Sample folder). An episode called "Free Sample" or a
    /// film called "Sample Size" has no such neighbour, so it's a real video. Never encoded; deleted as junk.
    /// </summary>
    public static bool IsSampleVideo(string path, long size)
    {
        if (!VideoExtensions.Contains(Path.GetExtension(path)) || size > 500L << 20 || size < 0) return false;
        var dir = Path.GetDirectoryName(path);
        if (dir is null) return false;
        var folder = Path.GetFileName(dir);
        bool inSampleFolder = SampleFolders.Contains(folder);
        if (!inSampleFolder && !SampleName.IsMatch(Path.GetFileNameWithoutExtension(path))) return false;
        var near = inSampleFolder ? Path.GetDirectoryName(dir) : dir;
        if (near is null) return false;
        try
        {
            return new DirectoryInfo(near).EnumerateFiles().Any(f =>
                VideoExtensions.Contains(f.Extension) && !f.FullName.Equals(path, StringComparison.OrdinalIgnoreCase) && f.Length >= size * 10 && f.Length > 50L << 20);
        }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }

    /// <summary>Disc folders (a DVD or Blu-ray copied as-is): their files only play together, so they're left alone.</summary>
    static readonly HashSet<string> DiscFolders = new(StringComparer.OrdinalIgnoreCase) { "VIDEO_TS", "AUDIO_TS", "HVDVD_TS", "BDMV", "CERTIFICATE", "BDJO" };

    /// <summary>Folders that are never a media library's: system, programs, games, recycle bins, NAS metadata, camera rolls.</summary>
    static readonly HashSet<string> NotMediaFolders = new(StringComparer.OrdinalIgnoreCase)
    {
        "$RECYCLE.BIN", "System Volume Information", "Windows", "Program Files", "Program Files (x86)", "ProgramData", "AppData",
        "WindowsApps", "steamapps", "SteamLibrary", "Epic Games", "XboxGames", "GOG Games", "Riot Games", "Battle.net", "EA Games",
        "node_modules", ".git", "DCIM", ".Recycle.Bin", "#recycle", "@eaDir", "@Recycle", "lost+found", "$WINDOWS.~BT", "Recovery",
        "RECYCLER", "RECYCLED", // old Windows' recycle bins: the scan goes into System folders, so they're kept out by name
    };

    /// <summary>A path under a disc folder or a never-media folder, below the library folder.</summary>
    static bool InSkippedFolder(string path, string? root)
    {
        var rel = root is not null && Tools.IsUnder(path, root) ? Path.GetRelativePath(root, path) : path;
        var parts = rel.Split(new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar }, StringSplitOptions.RemoveEmptyEntries);
        for (int i = 0; i < parts.Length - 1; i++)
            if (DiscFolders.Contains(parts[i]) || NotMediaFolders.Contains(parts[i]) || parts[i].StartsWith(".Trash", StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    /// <summary>
    /// Why a folder can't be a library folder (Windows, programs, the user profile itself, the system drive), or null
    /// if it can. A whole other drive (D:\) or a NAS share is fine.
    /// </summary>
    public static string? WhyNotALibrary(string folder)
    {
        string full;
        try { full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder)); }
        catch { return "That isn't a valid folder."; }
        var forbidden = new List<string>();
        foreach (var sf in new[] { Environment.SpecialFolder.Windows, Environment.SpecialFolder.ProgramFiles, Environment.SpecialFolder.ProgramFilesX86,
                     Environment.SpecialFolder.CommonApplicationData, Environment.SpecialFolder.ApplicationData, Environment.SpecialFolder.LocalApplicationData,
                     Environment.SpecialFolder.System, Environment.SpecialFolder.UserProfile })
        {
            var p = Environment.GetFolderPath(sf);
            if (p.Length > 0) forbidden.Add(Path.TrimEndingDirectorySeparator(p));
        }
        if (OperatingSystem.IsWindows())
        {
            var sys = Path.GetPathRoot(Environment.GetFolderPath(Environment.SpecialFolder.Windows));
            if (sys is { Length: > 0 } && Path.TrimEndingDirectorySeparator(sys).Equals(full, StringComparison.OrdinalIgnoreCase))
                return "That's the whole Windows drive: pick your movies or TV folder on it instead.";
        }
        foreach (var f in forbidden)
        {
            if (f.Equals(full, StringComparison.OrdinalIgnoreCase))
                return f.Equals(Path.TrimEndingDirectorySeparator(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)), StringComparison.OrdinalIgnoreCase)
                    ? "That's your whole user folder: pick the folder your videos are in instead."
                    : "That's a Windows or program folder, not a video library.";
            // A parent of Windows or Program Files (other than a drive root, handled above) or a folder inside them.
            if (Tools.IsUnder(f, full))
                return "That folder holds Windows, programs or your user folder: pick your movies or TV folder inside it instead.";
            if (Tools.IsUnder(full, f) && !f.Equals(Path.TrimEndingDirectorySeparator(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)), StringComparison.OrdinalIgnoreCase))
                return "That's inside a Windows or program folder, not a video library.";
        }
        if (InSkippedFolder(full + Path.DirectorySeparatorChar + "x", null)) return "That's a system, game or disc folder, not a video library.";
        return null;
    }

    /// <summary>Folders inside the library never to look into: backups, output copies, the safety net.</summary>
    public static List<string> ExcludedFolders(AppSettings s) =>
        new[] { s.BackupFolder, s.OutputFolder }.Where(f => f.Length > 0).ToList();

    public static bool InSafetyNet(string path) =>
        path.Contains(Path.DirectorySeparatorChar + Transcoder.SafetyFolderName + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);

    /// <summary>A running job's local copies (a whole drive like D:\ can be a library folder).</summary>
    static bool InStaging(string path) =>
        path.Contains(Path.DirectorySeparatorChar + Staging.FolderName + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);

    public static bool IsLibraryVideo(string path, List<string> excluded, long size = -1, string? root = null) =>
        VideoExtensions.Contains(Path.GetExtension(path))
        && !IsOurTemp(path)
        && !InSafetyNet(path)
        && !InStaging(path)
        && !excluded.Any(e => Tools.IsUnder(path, e))
        && !InSkippedFolder(path, root)
        && !(size >= 0 && IsSampleVideo(path, size));

    // Not into junctions, links or mounted drives (they lead outside the library, or loop); System folders are skipped by name.
    static readonly EnumerationOptions Walk = new() { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint };

    /// <summary>Every video file under the library folders, minus excluded folders, our temp files and samples.</summary>
    /// <param name="walked">Gets each library folder once it's listed to its end, an empty one too (not one that's away).</param>
    public static IEnumerable<(string Root, FileInfo File)> VideoFiles(AppSettings s, ICollection<string>? walked = null)
    {
        var excluded = ExcludedFolders(s);
        foreach (var root in s.Folders.Where(f => Directory.Exists(f) && WhyNotALibrary(f) is null))
        {
            foreach (var fi in new DirectoryInfo(root).EnumerateFiles("*", Walk))
                if (IsLibraryVideo(fi.FullName, excluded, fi.Length, root)) yield return (root, fi);
            walked?.Add(root);
        }
    }

    // ---------- junk ----------

    static readonly HashSet<string> AlwaysJunk = new(StringComparer.OrdinalIgnoreCase)
        { ".exe", ".url", ".lnk", ".website", ".scr", ".bat", ".cmd", ".vbs", ".txt" };
    static readonly HashSet<string> Images = new(StringComparer.OrdinalIgnoreCase)
        { ".jpg", ".jpeg", ".png", ".gif", ".bmp", ".webp", ".tbn" };
    static readonly Regex AdName = new(@"www\.|rarbg|\byts\b|yify|torrent|\bscreen|\bproof\b|\bsample\b|\bettv\b|\beztv\b|downloaded\s+from",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);
    // Plex/Kodi/Sonarr/Radarr artwork names: poster.jpg, fanart.jpg, Show-S01E01-thumb.jpg, season01-poster.jpg, clearlogo.png…
    static readonly Regex Artwork = new(@"(^|[-._ ])(poster|fanart|banner|thumb|landscape|clearlogo|clearart|logo|disc|discart|folder|cover|backdrop|background|" +
        @"art|keyart|characterart|season(\d+|-all|-specials)?(-(poster|banner|fanart|landscape))?|show|movie|cdart)(\d*)$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    static readonly Regex MicroDvd = new(@"^\s*\{\d+\}\{\d*\}", RegexOptions.Compiled);

    /// <summary>
    /// Why a file is download junk, or null to keep it. Only inside a media folder (one holding a video, or a
    /// Sample/Screens/Proof folder of one): never loose files at the top of a library folder or in folders without
    /// videos, so a whole drive or share as a library folder is safe. Artwork, metadata, and anything named after a
    /// video next to it (its subtitles, its thumbnail) are always kept.
    /// </summary>
    public static string? JunkReason(FileInfo f, string? root = null)
    {
        var ext = f.Extension;
        var dir = f.Directory;
        if (dir is null || IsOurTemp(f.FullName)) return null; // temps are handled separately, only when nothing is running
        if (root is not null && Path.TrimEndingDirectorySeparator(dir.FullName).Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(root)), StringComparison.OrdinalIgnoreCase))
            return null;
        bool junkFolder = JunkFolders.Contains(dir.Name) && !HasVideo(dir);
        if (!junkFolder && !HasVideo(dir)) return null;
        if (junkFolder && (dir.Parent is null || !HasVideo(dir.Parent))) return null;

        var stem = Path.GetFileNameWithoutExtension(f.Name);
        bool namedAfterVideo = !junkFolder && SiblingVideoStems(dir).Any(v => stem.StartsWith(v, StringComparison.OrdinalIgnoreCase));
        if (AlwaysJunk.Contains(ext))
        {
            if (ext.Equals(".txt", StringComparison.OrdinalIgnoreCase) && (namedAfterVideo || LooksLikeSubtitle(f))) return null;
            return "download leftover";
        }
        if (ext.Equals(".nfo", StringComparison.OrdinalIgnoreCase)) return IsMetadataNfo(f) ? null : "release info";
        if (Images.Contains(ext))
        {
            if (Artwork.IsMatch(stem) || namedAfterVideo) return null;
            return junkFolder || AdName.IsMatch(stem) ? "screenshot / ad image" : null;
        }
        if (IsSampleVideo(f.FullName, f.Length)) return "sample clip";
        return null;
    }

    static bool HasVideo(DirectoryInfo d)
    {
        try { return d.EnumerateFiles().Any(f => VideoExtensions.Contains(f.Extension) && !IsOurTemp(f.FullName) && !IsSampleVideo(f.FullName, f.Length)); }
        catch (IOException) { return true; }               // can't tell: treat as media, nothing gets deleted by the
        catch (UnauthorizedAccessException) { return true; } // "no video" rule, and the other rules still apply
    }

    static IEnumerable<string> SiblingVideoStems(DirectoryInfo d)
    {
        try { return d.EnumerateFiles().Where(f => VideoExtensions.Contains(f.Extension) && !IsOurTemp(f.FullName)).Select(f => Path.GetFileNameWithoutExtension(f.Name)).ToList(); }
        catch { return Array.Empty<string>(); }
    }

    static bool LooksLikeSubtitle(FileInfo f)
    {
        try
        {
            using var r = new StreamReader(f.FullName);
            for (int i = 0; i < 5 && r.ReadLine() is { } line; i++)
                if (MicroDvd.IsMatch(line) || line.Contains("-->")) return true;
        }
        catch { return true; }
        return false;
    }

    /// <summary>Kodi/Plex/Sonarr .nfo files: XML, or Kodi's one-line link to the movie's page. A release's .nfo is ASCII art.</summary>
    static bool IsMetadataNfo(FileInfo f)
    {
        try
        {
            using var r = new StreamReader(f.FullName);
            var buf = new char[1024];
            int n = r.Read(buf, 0, buf.Length);
            var head = new string(buf, 0, n).TrimStart('\uFEFF', ' ', '\r', '\n', '\t');
            if (head.StartsWith('<')) return true;
            return f.Length < 1024 && Regex.IsMatch(head, @"imdb\.com/title/tt\d+|themoviedb\.org/|thetvdb\.com/|anidb\.net/", RegexOptions.IgnoreCase);
        }
        catch { return true; } // unreadable: leave it
    }

    /// <summary>The base name an in-progress file belongs to: "Movie.any2hevc-tmp-PC-1a2b.mkv" → "Movie".</summary>
    public static string TempOwnerStem(string tempPath)
    {
        var name = Path.GetFileName(tempPath);
        int i = name.IndexOf(".any2hevc-tmp", StringComparison.OrdinalIgnoreCase);
        if (i < 0) i = name.IndexOf(".plexhevc-tmp", StringComparison.OrdinalIgnoreCase);
        if (i < 0 && name.EndsWith(".any2hevc-revert", StringComparison.OrdinalIgnoreCase)) return Path.GetFileNameWithoutExtension(name[..^".any2hevc-revert".Length]);
        return i < 0 ? Path.GetFileNameWithoutExtension(name) : name[..i];
    }

    /// <summary>Our temp file made on another computer (the same NAS can be shared), still recent: not ours to remove.</summary>
    static bool OtherComputersRecentTemp(FileInfo f)
    {
        var m = Regex.Match(f.Name, @"\.any2hevc-tmp-([^-.]+)-[0-9a-f]{6}\.", RegexOptions.IgnoreCase);
        return m.Success && !m.Groups[1].Value.Equals(Tools.MachineTag, StringComparison.OrdinalIgnoreCase)
            && DateTime.UtcNow - f.LastWriteTimeUtc < TimeSpan.FromDays(2);
    }

    /// <summary>
    /// A leftover of an interrupted job, safe to delete: its video is still there next to it. One whose video is
    /// gone (a swap cut off half way) is the only copy, so it's kept and reported instead.
    /// </summary>
    static string? StaleTemp(FileInfo f, Action<string> log, Action<string>? notify)
    {
        if (OtherComputersRecentTemp(f)) return null;
        var dir = f.Directory;
        if (dir is null) return null;
        var stem = TempOwnerStem(f.Name);
        bool owner;
        try
        {
            owner = dir.EnumerateFiles(stem + ".*").Any(v => VideoExtensions.Contains(v.Extension) && !IsOurTemp(v.FullName) &&
                Path.GetFileNameWithoutExtension(v.Name).Equals(stem, StringComparison.OrdinalIgnoreCase));
        }
        catch { return null; }
        if (owner) return "leftover from an interrupted job";
        log($"Kept {f.FullName}: an unfinished conversion whose original isn't next to it any more (it may be the only copy)");
        notify?.Invoke(f.FullName);
        return null;
    }

    /// <summary>
    /// Deletes download junk under the library folders (and, when <paramref name="includeTemp"/>, our own stale temp
    /// files), then folders the clean-up left empty. Never touches anything outside the folders, the safety net,
    /// backups or output copies. Returns what was deleted.
    /// </summary>
    public static List<string> Clean(AppSettings s, bool includeTemp, Action<string> log, CancellationToken ct = default, Action<string>? keptTemp = null)
    {
        var deleted = new List<string>();
        if (!s.CleanDownloadLeftovers && !(includeTemp && s.CleanEmptyFolders)) return deleted;
        var excluded = ExcludedFolders(s);
        var touched = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var root in s.Folders.Where(f => Directory.Exists(f) && WhyNotALibrary(f) is null))
        {
            foreach (var f in new DirectoryInfo(root).EnumerateFiles("*", Walk))
            {
                ct.ThrowIfCancellationRequested();
                if (InSafetyNet(f.FullName) || InStaging(f.FullName) || excluded.Any(e => Tools.IsUnder(f.FullName, e)) || InSkippedFolder(f.FullName, root)) continue;
                string? why = IsOurTemp(f.FullName) ? (includeTemp ? StaleTemp(f, log, keptTemp) : null)
                    : s.CleanDownloadLeftovers ? JunkReason(f, root) : null;
                if (why is null) continue;
                try
                {
                    if (f.IsReadOnly) f.IsReadOnly = false; // Windows won't delete a read-only file
                    f.Delete();
                    deleted.Add(f.FullName);
                    if (f.DirectoryName is { } d) touched.Add(d);
                    log($"Junk: deleted {Path.GetRelativePath(root, f.FullName)} ({why})");
                }
                catch (Exception ex) { log($"Junk: could not delete {f.FullName}: {ex.Message}"); }
            }
            if (s.CleanEmptyFolders)
                foreach (var d in touched.Where(d => Tools.IsUnder(d, root)).ToList())
                    RemoveEmptyUpwards(d, root, log);
        }
        return deleted;
    }

    /// <summary>Removes <paramref name="dir"/> and its parents while they are empty, stopping below <paramref name="root"/>.</summary>
    public static void RemoveEmptyUpwards(string dir, string root, Action<string>? log = null)
    {
        var stop = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        try
        {
            for (var d = new DirectoryInfo(dir); d is not null; d = d.Parent)
            {
                var full = Path.TrimEndingDirectorySeparator(d.FullName);
                if (full.Equals(stop, StringComparison.OrdinalIgnoreCase) || !Tools.IsUnder(full, stop)) break;
                if (!d.Exists || d.EnumerateFileSystemInfos().Any()) break;
                d.Delete();
                log?.Invoke($"Junk: removed empty folder {Path.GetRelativePath(stop, full)}");
            }
        }
        catch { /* leftover empty folders are harmless */ }
    }

    // After the video's name: ".en.srt", ".Arabic.forced.srt", ".en.hi.srt", or a bare ".srt". A lone ".hi" is hearing-impaired
    // (Bazarr's ".en.hi" without its language), not Hindi.
    static readonly Regex SidecarTail = new(@"^(\.(?<lang>[^.]+))??(\.(?<kind>forced|hi|sdh|cc))?\.(srt|ass|ssa)$",
        RegexOptions.IgnoreCase | RegexOptions.ExplicitCapture | RegexOptions.Compiled);

    /// <summary>
    /// The subtitle files next to <paramref name="video"/> that belong to it: its exact name, then the language and kind. Each
    /// file goes to the video with the longest name it starts with ("Show.S01E01.Part2.srt" is "Show.S01E01.Part2.mkv"'s, never
    /// "Show.S01E01.mkv"'s). One listing of the folder; the video isn't read. A folder it can't read: none.
    /// </summary>
    public static IReadOnlyList<Sidecar> Sidecars(string video)
    {
        var found = new List<Sidecar>();
        FileInfo[] files;
        try { files = new DirectoryInfo(Path.GetDirectoryName(video)!).GetFiles(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return found; }
        var stems = files.Where(f => VideoExtensions.Contains(f.Extension))
            .Select(f => Path.GetFileNameWithoutExtension(f.Name)).OrderByDescending(s => s.Length).ToList();
        var mine = Path.GetFileNameWithoutExtension(video);
        foreach (var f in files)
        {
            var owner = stems.FirstOrDefault(s => f.Name.Length > s.Length && f.Name[s.Length] == '.' && f.Name.StartsWith(s, StringComparison.OrdinalIgnoreCase));
            if (owner is null || !owner.Equals(mine, StringComparison.OrdinalIgnoreCase) || SidecarTail.Match(f.Name[owner.Length..]) is not { Success: true } tail) continue;
            var lang = tail.Groups["lang"];
            var code = lang.Success ? Languages.Normalize(lang.Value) : Languages.Undetermined;
            if (lang.Success && code == Languages.Undetermined) continue; // "Movie.Directors Cut.srt": not a language, not its subtitles
            var kind = tail.Groups["kind"].Value.ToLowerInvariant();
            try
            {
                // The stamp before the text: a file changed after it is never deleted on the strength of this read.
                var stamp = FileStamp.Of(f.FullName);
                found.Add(new Sidecar(f.FullName, code, kind == "forced", kind is "hi" or "sdh" or "cc", stamp,
                    Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(f.FullName)))));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } // being written, or locked: not offered
        }
        return found;
    }
}

/// <summary>A subtitle file next to a video (Bazarr's): its language, kind, how it looked when found, and its text's hash.</summary>
public sealed record Sidecar(string Path, string Language, bool Forced, bool HearingImpaired, FileStamp Stamp, string Hash);

/// <summary>
/// Delete mode keeps the originals of each new app version's first few files for a few days (in a hidden folder
/// next to them), so a bug in a brand-new version can never destroy files. Afterwards they are deleted by themselves.
/// </summary>
public static class SafetyNet
{
    static readonly object Lock = new();

    /// <summary>Takes one of the current version's safety-net places, if any are left. Give it back if the job fails.</summary>
    public static bool Claim(AppSettings s, string version)
    {
        lock (Lock)
        {
            if (s.Handling != OriginalHandling.Delete || s.SafetyNetFiles <= 0) return false;
            if (s.SafetyNetVersion != version)
            {
                s.SafetyNetVersion = version;
                s.SafetyNetUsed = 0;
            }
            if (s.SafetyNetUsed >= s.SafetyNetFiles) return false;
            s.SafetyNetUsed++;
            s.Save();
            return true;
        }
    }

    public static void Release(AppSettings s)
    {
        lock (Lock)
        {
            if (s.SafetyNetUsed > 0) s.SafetyNetUsed--;
            s.Save();
        }
    }

    /// <summary>
    /// When a copy kept now may go. A clock that is plainly wrong (earlier than this version was made) gives no date
    /// yet: the days start counting at the first start with a right clock, so a wrong clock can't purge early.
    /// </summary>
    public static DateTime Until(DateTime nowUtc, AppSettings s) =>
        Tools.ClockLooksWrong(nowUtc) ? DateTime.MaxValue : nowUtc.AddDays(Math.Max(0, s.SafetyNetDays));

    /// <summary>Deletes the originals whose days are up. Returns how many were deleted.</summary>
    public static int PurgeDue(History history, AppSettings s, Action<string> log, DateTime nowUtc)
    {
        int n = 0;
        if (Tools.ClockLooksWrong(nowUtc)) return 0;
        bool restamped = false;
        foreach (var (_, rec) in history.Safety(dueOnly: false, nowUtc).Where(x => x.Record.SafetyUntilUtc == DateTime.MaxValue))
        {
            rec.SafetyUntilUtc = Until(nowUtc, s);
            restamped = true;
        }
        if (restamped) history.Save();
        foreach (var (path, rec) in history.Safety(dueOnly: true, nowUtc))
        {
            var original = rec.SafetyPath!;
            // Only ever a file inside one of our safety folders, whatever the history says.
            if (!Library.InSafetyNet(original))
            {
                log($"Safety net: {original} isn't inside a safety folder, left alone");
                rec.SafetyPath = null;
                rec.SafetyUntilUtc = null;
                continue;
            }
            var root = s.Folders.Where(f => Tools.IsUnder(original, f)).MaxBy(f => f.Length);
            // Its drive or NAS is off (its library folder, or its drive when that folder left the settings, is missing):
            // try again next time, never forget the copy.
            if (!File.Exists(original) && !Directory.Exists(root ?? Path.GetPathRoot(original))) continue;
            try
            {
                var copy = new FileInfo(original);
                if (copy.Exists)
                {
                    if (copy.IsReadOnly) copy.IsReadOnly = false; // Windows won't delete a read-only file
                    copy.Delete();
                }
                n++;
                log($"Safety net: deleted the original of {Path.GetFileName(path)} (kept {s.SafetyNetDays} days)");
                if (root is not null)
                {
                    var net = Path.Combine(root, Transcoder.SafetyFolderName);
                    Library.RemoveEmptyUpwards(Path.GetDirectoryName(original)!, net);
                    // The folder itself goes once only the Plex ignore file is left.
                    if (Directory.Exists(net) && Directory.EnumerateFileSystemEntries(net).All(e => Path.GetFileName(e) == ".plexignore"))
                        Directory.Delete(net, true);
                }
                rec.SafetyPath = null;
                rec.SafetyUntilUtc = null;
            }
            catch (Exception ex)
            {
                log($"Safety net: could not delete {original}: {ex.Message}");
            }
        }
        if (n > 0) history.Save();
        return n;
    }
}
