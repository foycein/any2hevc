using System.Runtime.CompilerServices;
using System.Text.Json;

namespace Any2Hevc;

/// <summary>The file changed while it was being converted (a new download or an upgrade replaced it): left alone.</summary>
public sealed class FileChangedException(string message, bool inUse = false) : InvalidOperationException(message)
{
    /// <summary>Unchanged, but open in another program for hours: it couldn't be replaced.</summary>
    public bool InUse { get; } = inUse;
}

/// <summary>How a file looked when its job started: if it looks different at the swap, something else replaced it.</summary>
public readonly record struct FileStamp(long Length, DateTime ModifiedUtc)
{
    public static FileStamp Of(string path)
    {
        var fi = new FileInfo(path);
        fi.Refresh();
        return fi.Exists ? new FileStamp(fi.Length, fi.LastWriteTimeUtc) : default;
    }

    /// <summary>Throws if the file is gone or isn't the one the job started with.</summary>
    public void Check(string path)
    {
        var now = Of(path);
        if (now.Length == 0 && now.ModifiedUtc == default)
            throw new FileChangedException("The original disappeared while it was being converted: nothing was changed");
        if (now != this)
            throw new FileChangedException("The original was replaced while it was being converted (a new download or upgrade?): " +
                                           "nothing was changed, it will be converted again");
    }
}

/// <summary>
/// The subtitle files next to a video that went into its new file: written before the swap, so they are deleted only once
/// the new file is in and recorded, and a crash in between deletes them (or keeps them) by the video's stamp at the next
/// start. Kept in the swap journals' "subs" subfolder, which builds before it never read.
/// </summary>
public static class SidecarJournal
{
    /// <summary>The video (its library folder, and how it looked before and after its new file went in) and the files that go.</summary>
    sealed record Entry(string Root, string Video, FileStamp Before, FileStamp After, List<Sidecar> Sidecars);

    static readonly JsonSerializerOptions Json = new() { WriteIndented = true };
    /// <summary>Each job's journal from its write to <see cref="Finish"/> (the job has no field of its own for it).</summary>
    static readonly ConditionalWeakTable<Job, string> Written = new();

    static string Folder(string journalFolder) => Path.Combine(journalFolder, "subs");

    /// <summary>
    /// Before the new file takes <paramref name="video"/>'s place (or the job ends with nothing to put in): the job's subtitle
    /// files, on disk, so a crash after the move still deletes them. Only for subtitles complete and checked; never an MP4's
    /// (the subtitles made here don't go into one, so its files stay).
    /// </summary>
    internal static void Write(Job job, string? journalFolder, string video, FileStamp before, FileStamp after)
    {
        if (journalFolder is null || !job.SubtitlesComplete || job.Sidecars is not { Count: > 0 } used ||
            Path.GetExtension(video).ToLowerInvariant() is ".mp4" or ".m4v") return;
        var dir = Folder(journalFolder);
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, $"{DateTime.UtcNow:yyyyMMddHHmmss}-{Guid.NewGuid():N}.json");
        using (var fs = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            JsonSerializer.Serialize(fs, new Entry(job.Root, video, before, after, used), Json);
            fs.Flush(flushToDisk: true);
        }
        Written.AddOrUpdate(job, path);
    }

    /// <summary>The move failed: nothing goes.</summary>
    internal static void Drop(Job job)
    {
        if (!Written.TryGetValue(job, out var path)) return;
        Written.Remove(job);
        SwapJournal.Delete(path);
    }

    /// <summary>After <paramref name="job"/> is recorded: deletes its used subtitle files whose stamps are unchanged.</summary>
    public static void Finish(Job job, Action<string> log)
    {
        if (!Written.TryGetValue(job, out var path)) return;
        Written.Remove(job);
        if (job.State != JobState.Done) return; // moved, then not done: the next start decides by the video's stamp
        if (Read(path) is not { } e) SwapJournal.Delete(path);
        else if (Settle(e, null, log)) SwapJournal.Delete(path);
    }

    /// <summary>At the start: finishes or drops the journals a crash left.</summary>
    public static void RecoverAll(string journalFolder, History history, Action<string> log)
    {
        var dir = Folder(journalFolder);
        var files = Directory.Exists(dir) ? Directory.GetFiles(dir, "*.json").OrderBy(f => f).ToList() : new();
        if (files.Count == 0) return; // the history isn't written again for nothing (13.8 MB on his PC)
        foreach (var f in files)
            try
            {
                // Unreadable (cut off while it was written, before anything moved): its files stay.
                if (Read(f) is not { } e || Settle(e, history, log)) SwapJournal.Delete(f);
            }
            catch (Exception ex) { log($"Could not finish the subtitle files of an interrupted job yet: {ex.Message} (will try again)"); }
        history.Save();
    }

    /// <summary>
    /// By the video's stamp now: its new file is in (after), so its files go, those unchanged since they were read; it never
    /// moved (before), or was replaced since: they stay. False while a file couldn't be deleted or its library folder can't be
    /// reached: the journal is kept for the next start. At the start the record is written as the job would have.
    /// </summary>
    static bool Settle(Entry e, History? history, Action<string> log)
    {
        if (!Directory.Exists(e.Root)) return false; // the NAS is off: next time
        var now = FileStamp.Of(e.Video);
        if (now != e.After)
        {
            if (now != e.Before) log($"Kept the subtitle files of {Path.GetFileName(e.Video)}: it was replaced since its subtitles went in");
            return true;
        }
        bool all = true;
        foreach (var s in e.Sidecars) all &= DeleteIfSame(s.Path, s.Stamp, log);
        if (history?.Peek(e.Video) is { } rec)
        {
            var at = new FileStamp(rec.Size, rec.ModifiedUtc);
            // It stopped before its record: the record before is the new file's now (read again at the scan). The original's own
            // too, when its new file replaced it in place: that move writes no swap journal to record the new file.
            if (at == e.Before && at != e.After)
            {
                if (rec.Outcome != Outcome.Done)
                    rec = new FileRecord { Outcome = Outcome.Done, Note = "Converted (finished after an interruption)", OriginalSize = at.Length,
                                           OriginalPath = e.Video, FinishedUtc = e.After.ModifiedUtc, OsHash = rec.OsHash };
                rec.Media = null;
                rec.NewSize = e.After.Length;
                at = e.After;
                history.Put(e.Video, rec, at);
            }
            if (at == e.After)
            {
                rec.SubtitlesChecked = FileRecord.CheckVersion;
                rec.MissingSubs = null;
                rec.New = false; // complete: no longer a new file owed its subtitles, as the job's own record says
                rec.Sidecars = Seen(rec.Sidecars, e.Sidecars);
            }
        }
        return all;
    }

    /// <summary>The subtitle files a record knows, and <paramref name="used"/> (by their text's hash): the same text again
    /// is only deleted (<see cref="DeleteKnown"/>). For the record a job with complete subtitles writes.</summary>
    public static List<SidecarSeen> Seen(List<SidecarSeen>? known, IEnumerable<Sidecar> used) =>
        (known ?? new()).Concat(used.Select(s => new SidecarSeen(Path.GetFileName(s.Path), s.Hash))).DistinctBy(s => s.Hash).ToList();

    /// <summary>Deletes a subtitle file for good if it is still as it was read (read-only cleared first). False if it couldn't.</summary>
    static bool DeleteIfSame(string path, FileStamp stamp, Action<string> log)
    {
        try
        {
            var fi = new FileInfo(path);
            if (!fi.Exists) return true;
            if (new FileStamp(fi.Length, fi.LastWriteTimeUtc) != stamp)
            {
                log($"  kept {fi.Name}: it changed since it was read (downloaded again?)");
                return true;
            }
            // shortcut: one rewritten in the instant between this look and the delete goes too; check the stamp on an open
            // handle (DeleteOnClose) if that ever shows up
            if (fi.IsReadOnly) fi.IsReadOnly = false; // Windows won't delete a read-only file
            fi.Delete();
            log($"  deleted {fi.Name}: the video has its subtitles now");
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            log($"  could not delete {Path.GetFileName(path)} yet ({ex.Message}): tried again at the next start");
            return false;
        }
    }

    static Entry? Read(string path)
    {
        try { return JsonSerializer.Deserialize<Entry>(File.ReadAllText(path)); }
        catch { return null; }
    }

    /// <summary>A file checked complete whose subtitle files next to it were all used or judged before (the same text: Bazarr
    /// downloaded one again): those are deleted, with no copy of the video. How many.</summary>
    public static int DeleteKnown(string video, FileRecord rec, Action<string> log)
    {
        if (rec.SubtitlesChecked != FileRecord.CheckVersion || rec.Sidecars is not { Count: > 0 } seen ||
            Path.GetExtension(video).ToLowerInvariant() is ".mp4" or ".m4v") return 0;
        // The record is the file's as it is now: a file replaced since has none of them inside.
        if (FileStamp.Of(video) != new FileStamp(rec.Size, rec.ModifiedUtc)) return 0;
        var known = seen.Select(s => s.Hash).ToHashSet(StringComparer.OrdinalIgnoreCase);
        int n = 0;
        foreach (var s in Library.Sidecars(video).Where(s => known.Contains(s.Hash)))
            if (DeleteIfSame(s.Path, s.Stamp, log) && !File.Exists(s.Path)) n++;
        return n;
    }
}

/// <summary>
/// A swap in progress, written to disk before the original is moved and removed once the result is recorded. If the
/// app, the PC or the NAS goes away half way, the next start reads it and either finishes the swap or puts the
/// original back — the library always ends with one playable copy, and never loses the only one.
/// </summary>
public sealed record SwapJournal(string Mode, string Root, string Original, string Temp, string Final, string? Aside,
    long OriginalSize, long TempSize, DateTime StartedUtc)
{
    public const string Safety = "safety", Backup = "backup", Replace = "replace";

    static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    /// <summary>Saves the journal to <paramref name="folder"/> (flushed to disk) and returns its path.</summary>
    public string Write(string folder)
    {
        Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, $"{DateTime.UtcNow:yyyyMMddHHmmss}-{Guid.NewGuid():N}.json");
        using (var fs = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            JsonSerializer.Serialize(fs, this, Json);
            fs.Flush(flushToDisk: true);
        }
        return path;
    }

    public static IEnumerable<(string Path, SwapJournal? Journal)> ReadAll(string folder)
    {
        if (!Directory.Exists(folder)) yield break;
        foreach (var f in Directory.EnumerateFiles(folder, "*.json").OrderBy(f => f))
        {
            SwapJournal? j = null;
            try { j = JsonSerializer.Deserialize<SwapJournal>(File.ReadAllText(f)); } catch { }
            yield return (f, j);
        }
    }

    public static void Delete(string? path)
    {
        if (path is null) return;
        try { File.Delete(path); } catch { }
    }

    public enum Result { Finished, RolledBack, NothingToDo, Unreachable, NeedsYou }

    /// <summary>
    /// Brings the files back to a consistent state. <paramref name="recordFinished"/> is told about a swap that was
    /// finished (so the history knows the new file and where its original went).
    /// </summary>
    public Result Recover(Action<string> log, Action<SwapJournal> recordFinished)
    {
        var dir = Path.GetDirectoryName(Original);
        if (!Directory.Exists(Root) || dir is null || !Directory.Exists(dir)) return Result.Unreachable;
        bool same = Final.Equals(Original, StringComparison.OrdinalIgnoreCase);
        bool orig = File.Exists(Original), temp = File.Exists(Temp), fin = File.Exists(Final);
        bool aside = Aside is not null && File.Exists(Aside);
        var name = System.IO.Path.GetFileName(Original);

        if (Mode is Safety or Backup)
        {
            // Same name: only the length tells the new file from an original whose first move was refused.
            if (fin && !temp && (!same || new FileInfo(Final).Length == TempSize))
            {
                // The new file got its place: the swap was done, only the record of it may be missing.
                if (!same && orig && aside) return Result.NeedsYou; // should not happen: both versions present and a copy aside
                recordFinished(this);
                log($"Recovered: {name} had been converted; the original is kept in {(Mode == Safety ? "the safety net" : "the backup folder")}");
                return Result.Finished;
            }
            if (aside && !orig && !fin)
            {
                // Cut off between the two moves: the original goes back, the new file is thrown away and redone. Also when
                // the new file is gone already (a network error in the second move, then the job cleared it away).
                File.Move(Aside!, Original);
                if (temp) File.Delete(Temp);
                log($"Recovered: {name} was being swapped when the app stopped; the original is back in place");
                return Result.RolledBack;
            }
            if (orig && !aside)
            {
                // The original never moved.
                if (temp) File.Delete(Temp);
                return Result.NothingToDo;
            }
            return Result.NeedsYou;
        }

        // Replace with a new extension: the new file goes in place first, then the original is deleted.
        if (fin && !temp)
        {
            if (orig && !same)
            {
                if (new FileInfo(Final).Length != TempSize) return Result.NeedsYou; // something else is at the new name
                File.Delete(Original);
                log($"Recovered: {name} had been converted; removed the original it replaces");
            }
            recordFinished(this);
            return Result.Finished;
        }
        if (temp && orig)
        {
            File.Delete(Temp);
            return Result.NothingToDo;
        }
        // The new file never got its place (its move hit a network error, then the job cleared it away): nothing changed.
        if (orig && !temp && !fin) return Result.NothingToDo;
        return Result.NeedsYou;
    }
}
