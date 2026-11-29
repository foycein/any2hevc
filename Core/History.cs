using System.Text.Json;

namespace Any2Hevc;

public enum Outcome
{
    /// <summary>Re-encoded. Keyed by the file now in the library (the HEVC one, unless writing to an output folder).</summary>
    Done,
    /// <summary>No longer produced (every file is converted now); old records are put back in the queue.</summary>
    NotWorthIt,
    /// <summary>Skipped by the user from the list.</summary>
    UserSkipped,
    Failed,
}

/// <summary>One file as last seen. Size + modified time tell whether it changed since.</summary>
public sealed class FileRecord
{
    public long Size { get; set; }
    public DateTime ModifiedUtc { get; set; }
    public MediaInfo? Media { get; set; }
    public Outcome? Outcome { get; set; }
    public string? Note { get; set; }
    public int? Quality { get; set; }
    public double? Vmaf { get; set; }
    /// <summary>Picture size after removing black bars, if any.</summary>
    public string? Crop { get; set; }
    /// <summary>Source and HEVC sizes (Done only).</summary>
    public long? OriginalSize { get; set; }
    public long? NewSize { get; set; }
    /// <summary>When the encode finished (Done only).</summary>
    public DateTime? FinishedUtc { get; set; }
    /// <summary>Where the source was, and where it was moved to in backup mode (Done only; Revert uses them).</summary>
    public string? OriginalPath { get; set; }
    public string? BackupPath { get; set; }
    /// <summary>Delete mode, safety net: where the original waits, and when it is deleted for good.</summary>
    public string? SafetyPath { get; set; }
    public DateTime? SafetyUntilUtc { get; set; }
    /// <summary>How long the whole job took (Done only), for time-left estimates.</summary>
    public double? Seconds { get; set; }
    /// <summary>Whole-file VMAF of the finished encode.</summary>
    public double? FullVmaf { get; set; }
    /// <summary>Subtitle languages the file still lacks (completed later, when the AI can).</summary>
    public List<string>? MissingSubs { get; set; }
    /// <summary>Times the subtitles were tried again without success (given up after a few).</summary>
    public int SubtitleAttempts { get; set; }
    /// <summary>Times putting its subtitles back in place failed (given up after a few).</summary>
    public int PlaceAttempts { get; set; }
    /// <summary>The converted file's subtitle blocks were found where players read them (see <see cref="MkvLayout"/>).</summary>
    public bool SubtitlesInPlace { get; set; }
    /// <summary>The AI saw major damage in a try: no later try goes in without its clean look (see <see cref="JobTweaks.LookAgain"/>).</summary>
    public bool LookAgain { get; set; }

    /// <summary>The subtitle check's version: a file checked below it is swept again (bumped when the check changes).</summary>
    public const int CheckVersion = 1;
    /// <summary>Found after the library was first read, and not ours: its conversion may use the AI ("AI for new files").
    /// Cleared by its conversion's record, unless the AI couldn't answer then (its subtitles are still owed).</summary>
    public bool New { get; set; }
    /// <summary>The <see cref="CheckVersion"/> its subtitles came out complete and checked at; 0: not yet.</summary>
    public int SubtitlesChecked { get; set; }
    /// <summary>Subtitle files next to it that were used or judged (name, hash of their text): the same one again is only deleted.</summary>
    public List<SidecarSeen>? Sidecars { get; set; }
    /// <summary>The original's OpenSubtitles hash, kept at its conversion (the new file never matches a download).</summary>
    public string? OsHash { get; set; }
}

/// <summary>A subtitle file next to a video, as it was when used or judged.</summary>
public sealed record SidecarSeen(string Name, string Hash);

/// <summary>Probe cache and results of every file processed, so rescans are quick and work is never repeated.</summary>
public sealed class History
{
    public Dictionary<string, FileRecord> Files { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>The library folders a scan or a re-check listed (see <see cref="ReadBefore"/>); null in a history from before.</summary>
    public List<string>? ReadFolders { get; set; }

    string _path = Path.Combine(AppSettings.DataDir, "history.json");
    /// <summary>The folder the history lives in (swap journals go next to it).</summary>
    public string Folder => Path.GetDirectoryName(Path.GetFullPath(_path))!;
    readonly object _lock = new();

    /// <summary>The record for this exact file version, or null if new or changed since.</summary>
    public FileRecord? Get(string path, FileInfo fi)
    {
        lock (_lock)
            return Files.TryGetValue(path, out var r) && r.Size == fi.Length && r.ModifiedUtc == fi.LastWriteTimeUtc ? r : null;
    }

    /// <summary>The record however the file looks now (e.g. to find a safety-net copy of a file that changed since).</summary>
    public FileRecord? Peek(string path)
    {
        lock (_lock) return Files.TryGetValue(path, out var r) ? r : null;
    }

    /// <param name="stamp">The file's size and time if already known (a new file as it was swapped in): its drive may be gone by now.</param>
    public FileRecord Put(string path, FileRecord record, FileStamp? stamp = null)
    {
        if (stamp is { } known) (record.Size, record.ModifiedUtc) = (known.Length, known.ModifiedUtc);
        else
        {
            var fi = new FileInfo(path);
            record.Size = fi.Length;
            record.ModifiedUtc = fi.LastWriteTimeUtc;
        }
        lock (_lock)
        {
            // A file replaced since (an upgrade) keeps the safety-net copy of its earlier version: it's still due for removal.
            if (record.SafetyPath is null && Files.TryGetValue(path, out var old) && old.SafetyPath is not null && !ReferenceEquals(old, record))
            {
                record.SafetyPath = old.SafetyPath;
                record.SafetyUntilUtc = old.SafetyUntilUtc;
            }
            // Ours now where its original was recorded unconverted: the app stopped between the move that replaced it and its
            // record (in place with no safety copy, no journal says what it was). What that record knew stays: the original's
            // size (the savings), its hash, and whether it's a new file (whose subtitles its AI may still owe).
            if (record is { Outcome: null, Media.EncodedByUs: true } && Files.TryGetValue(path, out var original) &&
                original is { Outcome: not Any2Hevc.Outcome.Done, Media.EncodedByUs: false })
                (record.OriginalSize, record.OsHash, record.New) = (record.OriginalSize ?? original.Size, record.OsHash ?? original.OsHash, record.New || original.New);
            Files[path] = record;
        }
        return record;
    }

    public void Remove(string path)
    {
        lock (_lock) Files.Remove(path);
    }

    /// <summary>
    /// The library folders read before now. A file found in one with no record of its version is new: a folder's first listing
    /// records each file it holds, one it couldn't read too. In any other (a fresh install, a folder just added, the NAS by
    /// another address or a mapped drive: no file has a record at its path) it's the backlog. A history from before they were
    /// kept counts the folders of <paramref name="library"/> with a file recorded in them, once.
    /// </summary>
    internal List<string> ReadBefore(IEnumerable<string> library)
    {
        lock (_lock)
        {
            ReadFolders ??= library.Where(f => Files.Keys.Any(k => Tools.IsUnder(k, f))).ToList();
            return ReadFolders.ToList();
        }
    }

    /// <summary>A scan or a re-check listed these folders to their end, each file in them recorded. Folders no longer in the
    /// library are forgotten: added again later, they're read anew, as at a fresh install. True if that changed anything.</summary>
    internal bool MarkRead(IEnumerable<string> walked, IEnumerable<string> library)
    {
        lock (_lock)
        {
            var read = (ReadFolders ?? new()).Where(f => library.Contains(f, StringComparer.OrdinalIgnoreCase))
                .Union(walked, StringComparer.OrdinalIgnoreCase).ToList();
            bool changed = ReadFolders is null || !read.SequenceEqual(ReadFolders, StringComparer.OrdinalIgnoreCase);
            ReadFolders = read;
            return changed;
        }
    }

    public (int Files, long Saved) Savings()
    {
        lock (_lock)
        {
            var done = Files.Values.Where(r => r.Outcome == Any2Hevc.Outcome.Done && r.OriginalSize is not null && r.NewSize is not null).ToList();
            return (done.Count, done.Sum(r => r.OriginalSize!.Value - r.NewSize!.Value));
        }
    }

    /// <summary>Snapshot of every finished encode, keyed by the converted file's path.</summary>
    public List<(string Path, FileRecord Record)> Done()
    {
        lock (_lock)
            return Files.Where(f => f.Value.Outcome == Any2Hevc.Outcome.Done).Select(f => (f.Key, f.Value)).ToList();
    }

    /// <summary>Originals kept by the safety net: (converted file, its record), all of them or only those now due.</summary>
    public List<(string Path, FileRecord Record)> Safety(bool dueOnly, DateTime nowUtc)
    {
        lock (_lock)
            return Files.Where(f => f.Value.SafetyPath is not null && (!dueOnly || f.Value.SafetyUntilUtc <= nowUtc))
                .Select(f => (f.Key, f.Value)).ToList();
    }

    public static History Load() => Load(Path.Combine(AppSettings.DataDir, "history.json"));

    public static History Load(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                var h = JsonSerializer.Deserialize<History>(File.ReadAllText(path)) ?? new();
                h.Files = new(h.Files, StringComparer.OrdinalIgnoreCase);
                h._path = path;
                return h;
            }
        }
        catch { /* corrupt file: start over, files just get re-probed */ }
        return new() { _path = path };
    }

    public void Save()
    {
        lock (_lock)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
                Tools.WriteDurably(_path, JsonSerializer.Serialize(this));
            }
            catch { }
        }
    }
}
