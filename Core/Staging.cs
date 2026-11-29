using System.Security.Cryptography;
using System.Text;

namespace Any2Hevc;

/// <summary>A copy to or from a network share broke off or came out different: the drive's fault, not the file's.</summary>
public sealed class NetworkCopyException(string message, Exception? inner = null) : IOException(message, inner);

/// <summary>
/// A file on a network share is copied to a local disk once, and every step reads that copy; the new file is made there
/// too and copied back, read back and compared, before the swap. Read over the network, each step (subtitles, the
/// encode, the checks: about six reads of the file) left the graphics card waiting on the link.
/// </summary>
public static class Staging
{
    /// <summary>At the root of the local disk used; inside it, one folder per data folder, so a test copy never clears the app's.</summary>
    public const string FolderName = ".any2hevc-copies";

    /// <summary>Left free on the disk besides the jobs' own room.</summary>
    internal static long Margin { get; set; } = 64L << 30;

    /// <summary>Tests: local files are copied too.</summary>
    internal static bool Always { get; set; }

    /// <summary>Tests: the local disks and their free bytes, in place of this PC's; and the wait between looks for room.</summary>
    internal static Func<IEnumerable<(string Root, long Free)>>? Disks { get; set; }
    internal static TimeSpan RoomWait { get; set; } = TimeSpan.FromSeconds(5);

    static int _roomWaiters; // conversions waiting for room on a local disk (under Leases): the sweep's jobs go after them

    // One copy at a time each way: copies at once only share the same link, and one at a time the first file starts sooner.
    static readonly SemaphoreSlim CopyIn = new(1, 1), CopyOut = new(1, 1);
    static readonly List<Lease> Leases = new();
    internal static readonly HashSet<string> Refused = new(StringComparer.OrdinalIgnoreCase); // disks whose root we may not write to

    static string Instance => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(AppSettings.DataDir.ToUpperInvariant())))[..8];

    /// <summary>This app's work folders on the system disk (a job without a local copy, the checks), cleared with the copies.</summary>
    public static string TempRoot => Path.Combine(Path.GetTempPath(), Tools.AppName, Instance);

    /// <summary>A \\server path or a mapped network drive.</summary>
    public static bool IsRemote(string path)
    {
        if (path.StartsWith(@"\\", StringComparison.Ordinal))
            return !path.StartsWith(@"\\?\", StringComparison.Ordinal) || path.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase);
        try { return path.Length > 1 && path[1] == ':' && new DriveInfo(path[..2]).DriveType == DriveType.Network; }
        catch { return false; }
    }

    /// <summary>One job's folder on a local disk, with room kept for it until disposed (the folder goes with it).</summary>
    public sealed class Lease : IDisposable
    {
        internal Lease(string root, string dir, long bytes) => (Root, Dir, Bytes) = (root, dir, bytes);
        internal string Root { get; }
        public string Dir { get; }
        internal long Bytes { get; }

        public void Dispose()
        {
            try { Directory.Delete(Dir, recursive: true); } catch { /* removed at the next start */ }
            lock (Leases) Leases.Remove(this);
        }
    }

    /// <summary>
    /// A folder on the local disk with the most room for <paramref name="bytes"/> (beyond what the running jobs still
    /// need and <see cref="Margin"/>), once one has it; null when no disk ever could (the job then reads over the network).
    /// The subtitle sweep's jobs (<see cref="VramGate.SpareOnly"/>) take room only while no conversion waits for it.
    /// </summary>
    public static async Task<Lease?> ReserveAsync(long bytes, Action waiting, CancellationToken ct)
    {
        bool sweep = VramGate.SpareOnly, counted = false;
        try
        {
            for (bool told = false; ; told = true)
            {
                lock (Leases)
                {
                    var disks = (Disks?.Invoke() ?? Fixed()).Select(Disk).Where(d => !Refused.Contains(d.Root)).ToList();
                    var best = disks.Where(d => d.Room >= bytes + Margin).OrderByDescending(d => d.Room).FirstOrDefault();
                    if (best.Root is not null && (!sweep || _roomWaiters == 0))
                    {
                        var lease = new Lease(best.Root, Path.Combine(best.Root, FolderName, Instance, Guid.NewGuid().ToString("N")), bytes);
                        try { Directory.CreateDirectory(lease.Dir); }
                        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Refused.Add(best.Root); continue; }
                        Leases.Add(lease);
                        return lease;
                    }
                    if (!disks.Any(d => d.Ceiling >= bytes + Margin)) return null;
                    if (!sweep && !counted) (counted, _roomWaiters) = (true, _roomWaiters + 1);
                }
                if (!told) waiting();
                await Task.Delay(RoomWait, ct);
            }
        }
        finally { if (counted) lock (Leases) _roomWaiters--; }
    }

    /// <summary>This PC's local disks and their free bytes.</summary>
    static IEnumerable<(string Root, long Free)> Fixed()
    {
        foreach (var d in DriveInfo.GetDrives())
        {
            (string, long)? disk = null;
            try { if (d.DriveType == DriveType.Fixed && d.IsReady) disk = (d.RootDirectory.FullName, d.AvailableFreeSpace); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            if (disk is { } x) yield return x;
        }
    }

    // Room: free now minus what the jobs on it haven't written yet. Ceiling: free once they're all done.
    static (string Root, long Room, long Ceiling) Disk((string Root, long Free) d)
    {
        long owed = 0, used = 0;
        foreach (var l in Leases.Where(l => l.Root.Equals(d.Root, StringComparison.OrdinalIgnoreCase)))
        {
            long written = SizeOf(l.Dir);
            used += written;
            owed += Math.Max(0, l.Bytes - written);
        }
        return (d.Root, d.Free - owed, d.Free + used);
    }

    internal static long SizeOf(string dir)
    {
        // Refreshed: a listing gives a file still being written (the copy, the encode's output) its size when last closed.
        try { return new DirectoryInfo(dir).EnumerateFiles("*", SearchOption.AllDirectories).Sum(f => { f.Refresh(); return f.Exists ? f.Length : 0; }); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return 0; }
    }

    /// <summary>
    /// Copies <paramref name="from"/> to a new <paramref name="to"/>, one copy at a time each way. With
    /// <paramref name="readBack"/> the copy is read back and must match what was written (else nothing is swapped).
    /// </summary>
    public static async Task CopyAsync(string from, string to, bool readBack, string what, Action<string, double> progress, CancellationToken ct)
    {
        var gate = readBack ? CopyOut : CopyIn;
        if (gate.CurrentCount == 0) progress($"{what}: waiting for the file being copied now", -1);
        // The subtitle sweep's copy goes only while no conversion's waits: one that does is handed the link as a copy ends.
        if (VramGate.SpareOnly) while (!gate.Wait(0)) await Task.Delay(TimeSpan.FromSeconds(1), ct);
        else await gate.WaitAsync(ct);
        try
        {
            var written = await HashAsync(from, to, f => progress($"{what} · {f:P0}", f), ct);
            // shortcut: Windows may answer the read-back from its own cache of what was written; reading past it needs unbuffered reads
            if (readBack && !written.SequenceEqual(await HashAsync(to, null, f => progress($"Checking the copy · {f:P0}", f), ct)))
                throw new NetworkCopyException($"The copy on {Path.GetDirectoryName(to)} came out different from the checked file: nothing was changed");
        }
        catch (IOException e) when (e is not NetworkCopyException)
        {
            throw new NetworkCopyException($"Copying {Path.GetFileName(from)} broke off: {e.Message}", e);
        }
        finally { gate.Release(); }
    }

    /// <summary>SHA-256 of <paramref name="path"/>, written to <paramref name="copyTo"/> on the way when given.</summary>
    static async Task<byte[]> HashAsync(string path, string? copyTo, Action<double> progress, CancellationToken ct)
    {
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[] buf = new byte[16 << 20], next = new byte[16 << 20];
        await using var src = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        await using var dst = copyTo is null ? null : new FileStream(copyTo, FileMode.CreateNew, FileAccess.Write, FileShare.Read, 1, FileOptions.Asynchronous);
        long total = src.Length, done = 0;
        // The next block comes in while this one is hashed and written: one after the other, his 1 Gbit/s link gave ~94 MB/s.
        var reading = src.ReadAsync(buf, ct).AsTask();
        try
        {
            for (int n; (n = await reading) > 0; (buf, next) = (next, buf))
            {
                reading = src.ReadAsync(next, ct).AsTask();
                if (PauseGate.Current is { } pause) await pause.WaitAsync(ct);
                sha.AppendData(buf, 0, n);
                if (dst is not null) await dst.WriteAsync(buf.AsMemory(0, n), ct);
                progress(total > 0 ? Math.Min(1, (done += n) / (double)total) : 1);
            }
        }
        finally { try { await reading; } catch { } } // no read left running into a buffer once the files close
        dst?.Flush(flushToDisk: true);
        return sha.GetHashAndReset();
    }

    /// <summary>The local copies and work folders of jobs cut off last time (a crash, a power cut). Only while none of this app's jobs run.</summary>
    public static void Clean()
    {
        try { if (Directory.Exists(TempRoot)) Directory.Delete(TempRoot, recursive: true); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { /* next start */ }
        foreach (var d in DriveInfo.GetDrives())
            try
            {
                if (d.DriveType != DriveType.Fixed || !d.IsReady) continue;
                var parent = Path.Combine(d.RootDirectory.FullName, FolderName);
                var mine = Path.Combine(parent, Instance);
                if (Directory.Exists(mine)) Directory.Delete(mine, recursive: true);
                if (Directory.Exists(parent) && !Directory.EnumerateFileSystemEntries(parent).Any()) Directory.Delete(parent);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { /* next start */ }
    }
}
