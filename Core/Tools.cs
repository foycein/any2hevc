using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;

namespace Any2Hevc;

/// <summary>Finds and runs ffmpeg / ffprobe, plus a few platform helpers.</summary>
public static class Tools
{
    // A running tool's two output readers each hold a pool thread (Windows reads pipes synchronously): twelve files'
    // tools would starve the pool, and every await, pausing included, would wait seconds for new threads.
    static Tools()
    {
        ThreadPool.GetMinThreads(out int workers, out int io);
        ThreadPool.SetMinThreads(Math.Max(workers, 256), io);
    }

    /// <summary>The app's name: window title, folders under %APPDATA% / %LOCALAPPDATA% / %TEMP%, Start menu entry.</summary>
    public const string AppName = "any2hevc";

    /// <summary>This computer, as it appears in our temp file names (letters and digits only).</summary>
    public static string MachineTag { get; } = new string(Environment.MachineName.Where(char.IsLetterOrDigit).ToArray()) is { Length: > 0 } t ? t : "pc";

    /// <summary>A temp name next to <paramref name="finalPath"/> that no other job or computer can be using.</summary>
    public static string TempFor(string finalPath)
    {
        var tail = $".any2hevc-tmp-{MachineTag}-{Random.Shared.Next(0x1000000):x6}" + Path.GetExtension(finalPath);
        var stem = Path.GetFileNameWithoutExtension(finalPath);
        // A name holds 255 UTF-16 units on NTFS and 255 bytes on a Linux NAS: shorten the stem, never the tag.
        while (stem.Length > 1 && Encoding.UTF8.GetByteCount(stem + tail) > 255)
            stem = stem[..^(char.IsLowSurrogate(stem[^1]) ? 2 : 1)];
        return Path.Combine(Path.GetDirectoryName(finalPath)!, stem + tail);
    }

    /// <summary>
    /// Replaces a file in one step with its data on disk first, so a power cut leaves the old file or the new one,
    /// never one full of zeros. Tries again for a moment while antivirus or a backup holds the file.
    /// </summary>
    public static void WriteDurably(string path, string text)
    {
        var tmp = path + ".tmp";
        for (int attempt = 0; ; attempt++)
            try
            {
                using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
                {
                    fs.Write(Encoding.UTF8.GetBytes(text));
                    fs.Flush(flushToDisk: true);
                }
                File.Move(tmp, path, overwrite: true);
                return;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException && attempt < 4)
            {
                Thread.Sleep(250);
            }
    }

    /// <summary>When this version was made: a clock earlier than this is wrong (dead CMOS battery, not synced yet).</summary>
    public static readonly DateTime BuiltUtc = new(2026, 11, 19, 0, 0, 0, DateTimeKind.Utc);

    public static bool ClockLooksWrong(DateTime utcNow) => utcNow < BuiltUtc;

    static readonly System.Collections.Concurrent.ConcurrentDictionary<string, string?> Shares = new(StringComparer.OrdinalIgnoreCase);

    [System.Runtime.InteropServices.DllImport("mpr.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    static extern int WNetGetConnection(string localName, System.Text.StringBuilder remoteName, ref int length);

    /// <summary>
    /// One spelling per file: a mapped network drive (Z:\Movies) as its share (\\tower\media\Movies), so the same
    /// file reached two ways is seen as one.
    /// </summary>
    public static string Canonical(string path)
    {
        string full;
        try { full = Path.GetFullPath(path); } catch { return path; }
        if (!OperatingSystem.IsWindows() || full.Length < 2 || full[1] != ':') return full;
        var unc = Shares.GetOrAdd(full[..2], d =>
        {
            try
            {
                if (new DriveInfo(d).DriveType != DriveType.Network) return null;
                var sb = new System.Text.StringBuilder(1024);
                int len = sb.Capacity;
                return WNetGetConnection(d, sb, ref len) == 0 ? sb.ToString().TrimEnd('\\') : null;
            }
            catch { return null; }
        });
        return unc is null ? full : unc + full[2..];
    }
    /// <summary>What it was called before; its leftovers are moved over or cleaned up.</summary>
    public const string OldAppName = "PlexHevc";

    /// <summary>A separate data folder (e.g. a test copy beside the real one): ANY2HEVC_DATA, or the old PLEXHEVC_DATA.</summary>
    public static string? DataOverride =>
        new[] { "ANY2HEVC_DATA", "PLEXHEVC_DATA" }.Select(Environment.GetEnvironmentVariable).FirstOrDefault(v => v is { Length: > 0 });

    public static string? FFmpeg { get; private set; }
    public static string? FFprobe { get; private set; }

    static bool IsWindows => RuntimeInformation.IsOSPlatform(OSPlatform.Windows);
    static string Exe(string name) => IsWindows ? name + ".exe" : name;

    /// <summary>
    /// Locates ffmpeg / ffprobe: copies next to the exe win (a newer build dropped in by hand), then ANY2HEVC_FFMPEG_DIR,
    /// then the ones embedded in <paramref name="resources"/>, then PATH. Call once at startup.
    /// </summary>
    public static void Prepare(Assembly? resources = null)
    {
        string? unpacked = null;
        try { if (resources is not null) unpacked = UnpackEmbedded(resources); }
        catch { /* read-only profile or disk full: fall back to PATH */ }
        FFmpeg = Find(Exe("ffmpeg"), unpacked);
        FFprobe = Find(Exe("ffprobe"), unpacked);
    }

    /// <summary>Uses these exact tools (tests).</summary>
    public static void Use(string ffmpeg, string ffprobe)
    {
        FFmpeg = ffmpeg;
        FFprobe = ffprobe;
    }

    /// <summary>
    /// Brotli-compressed ffmpeg.exe / ffprobe.exe ship inside the exe (see the csproj). They are unpacked once per
    /// app build to %LOCALAPPDATA%\any2hevc\ffmpeg\&lt;build id&gt;, and older builds' copies are removed (also the
    /// ones under the app's old name, %LOCALAPPDATA%\PlexHevc).
    /// </summary>
    static string? UnpackEmbedded(Assembly asm)
    {
        var names = asm.GetManifestResourceNames().Where(n => n.EndsWith(".br")).ToList();
        if (names.Count == 0) return null; // built without them

        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var parent = Path.Combine(local, AppName, "ffmpeg");
        if (Directory.Exists(Path.Combine(local, OldAppName)))
            try { Directory.Delete(Path.Combine(local, OldAppName), true); } catch { /* an old copy is still running */ }
        var dir = Path.Combine(parent, asm.ManifestModule.ModuleVersionId.ToString("N"));
        foreach (var name in names)
        {
            var target = Path.Combine(dir, name[..^3]);
            if (File.Exists(target)) continue;
            Directory.CreateDirectory(dir);
            // Unpack to a private name and rename, so a second instance never runs a half-written exe.
            var tmp = $"{target}.{Environment.ProcessId}.tmp";
            using (var src = new System.IO.Compression.BrotliStream(asm.GetManifestResourceStream(name)!,
                       System.IO.Compression.CompressionMode.Decompress))
            using (var dst = File.Create(tmp))
            {
                src.CopyTo(dst);
                dst.Flush(flushToDisk: true); // else a crash can leave an exe of zeros that is never rewritten
            }
            try { File.Move(tmp, target); }
            catch (IOException) when (File.Exists(target)) { File.Delete(tmp); } // another instance won
        }

        foreach (var old in Directory.EnumerateDirectories(parent))
            if (!old.Equals(dir, StringComparison.OrdinalIgnoreCase))
                try { Directory.Delete(old, true); } catch { /* in use by an older copy still running */ }
        return dir;
    }

    static string? Find(string exe, string? unpacked)
    {
        var local = Path.Combine(AppContext.BaseDirectory, exe);
        if (File.Exists(local)) return local;
        if (Environment.GetEnvironmentVariable("ANY2HEVC_FFMPEG_DIR") is { Length: > 0 } custom && File.Exists(Path.Combine(custom, exe)))
            return Path.Combine(custom, exe);
        if (unpacked is not null && File.Exists(Path.Combine(unpacked, exe))) return Path.Combine(unpacked, exe);
        foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            try
            {
                var p = Path.Combine(dir.Trim('"'), exe);
                if (File.Exists(p)) return p;
            }
            catch { /* malformed PATH entry */ }
        }
        return null;
    }

    public sealed record RunResult(int ExitCode, string StdOut, string StdErr)
    {
        /// <summary>Last few stderr lines, for error messages.</summary>
        public string Tail(int lines = 4) =>
            string.Join(" | ", StdErr.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).TakeLast(lines));
    }

    /// <summary>
    /// Runs a tool to completion. Cancelling kills it (and waits so its files are unlocked). A paused job's tools are
    /// frozen where they are (<see cref="PauseGate"/>). A GPU encode takes one of the card's encoder places and waits for
    /// room in its memory (<see cref="VramGate"/>), and is run again a little later when the card turned it away. A step
    /// that only reads the picture on an NVIDIA card waits for room there, ahead of the encodes.
    /// </summary>
    public static async Task<RunResult> RunAsync(string exe, IEnumerable<string> args, CancellationToken ct,
        bool lowPriority = false, Action<string>? onStdOut = null)
    {
        var list = args.ToList();
        var gpu = list.Select(a => GpuEncoder.Match(a)).FirstOrDefault(m => m.Success)?.Groups[1].Value;
        // Each decoder on the card: the inputs', and the encode's own check reading its new picture back (hevc_cuvid).
        int cuda = Enumerable.Range(0, Math.Max(0, list.Count - 1)).Count(i => list[i] == "-hwaccel" && list[i + 1] == "cuda" || list[i] == "-c:v" && list[i + 1] == "hevc_cuvid");
        bool vulkan = list.Contains(Encoders.VulkanFilterDevice[1]) || list.Contains(Encoders.OpenClFilterDevice[1]); // filters on the card
        if (gpu is null && cuda == 0 && !vulkan) return await RunOnceAsync(exe, list, ct, lowPriority, onStdOut);
        long need = VramGate.NeedMib(gpu is not null, cuda, vulkan, VramGate.Picture, shared: list.Contains(Encoders.SharedCuda[1]));
        if (gpu is null)
        {
            // A step that reads the picture on the card waits for room there, ahead of the encodes waiting (it's short, and
            // holds a job under way). On the CPU instead, a 4K decode took 42 ms of a core per frame, and in his run beside 12
            // encodes nearly every check went there. While the AI's room is kept it reads on the CPU (the AI may wait for
            // hours of encodes to end); Dolby Vision's mapping only runs on the card.
            using var on = await VramGate.Card.AdmitAsync(need, wait: true, ct, ahead: true, cpu: !vulkan);
            return await RunOnceAsync(exe, on is null ? VramGate.WithoutCuda(list) : list, ct, lowPriority, onStdOut);
        }
        DateTime? giveUp = null; // counted from the card's first refusal, not from the wait for room
        while (true)
        {
            RunResult r;
            await GpuSlots.WaitAsync(ct);
            try
            {
                using var on = gpu == "nvenc" ? await VramGate.Card.AdmitAsync(need, wait: true, ct) : null;
                r = await RunOnceAsync(exe, list, ct, lowPriority, onStdOut);
            }
            finally { GpuSlots.Release(); }
            if (r.ExitCode == 0 || !GpuFull.IsMatch(r.StdErr)) return r;
            giveUp ??= DateTime.UtcNow + GpuRetryFor;
            if (DateTime.UtcNow >= giveUp) return r;
            if (!list.Contains("-y")) list.Insert(0, "-y"); // the turned-away try may have left its output file
            await Task.Delay(GpuRetryEvery, ct);
        }
    }

    /// <summary>GPU encodes at once: as many as NVIDIA's driver allows (it refuses a 13th).</summary>
    internal const int GpuEncoderPlaces = 12;
    static readonly SemaphoreSlim GpuSlots = new(GpuEncoderPlaces, GpuEncoderPlaces);
    static readonly Regex GpuEncoder = new(@"^[a-z0-9]+_(nvenc|amf|qsv)$", RegexOptions.CultureInvariant);
    /// <summary>The card had no encoder or memory free: NVENC, CUDA, AMF (error 6 is its out of memory), Quick Sync.</summary>
    static readonly Regex GpuFull = new(@"OpenEncodeSessionEx failed|incompatible client key|out[ _]of[ _]memory|No capable devices found|" +
        @"failed with error 6\b|failed to allocate memory", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    internal static TimeSpan GpuRetryEvery { get; set; } = TimeSpan.FromSeconds(15);
    internal static TimeSpan GpuRetryFor { get; set; } = TimeSpan.FromMinutes(30);

    /// <summary>Graphics memory (MiB) new tools on the card leave free besides, while the AI loads: squeezed, it spills into
    /// shared memory and runs about 13 times slower all session.</summary>
    internal static long ReservedVramMib;

    /// <summary>
    /// Waits while <paramref name="freeMib"/> reports less graphics memory than <paramref name="needMib"/>, at most
    /// <paramref name="limit"/>; unknown = go.
    /// </summary>
    internal static async Task WaitForVramAsync(Func<CancellationToken, Task<long?>> freeMib, TimeSpan every, TimeSpan limit, CancellationToken ct,
        long needMib)
    {
        var until = DateTime.UtcNow + limit;
        while (await freeMib(ct) is { } free && free < needMib && DateTime.UtcNow < until)
            await Task.Delay(every, ct);
    }

    static readonly Lazy<string?> NvidiaSmi = new(() => Find(Exe("nvidia-smi"), null) ??
        (IsWindows && File.Exists(Path.Combine(Environment.SystemDirectory, "nvidia-smi.exe")) ? Path.Combine(Environment.SystemDirectory, "nvidia-smi.exe") : null));

    /// <summary>Free graphics memory in MiB on the emptiest NVIDIA card; null when nvidia-smi isn't there or can't tell.</summary>
    internal static async Task<long?> FreeVramMibAsync(CancellationToken ct)
    {
        PauseGate.Current = null; // not a job's tool: held by a pause, it would answer "unknown", and that admits anything
        if (NvidiaSmi.Value is not { } smi) return null;
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(10)); // a hung driver must not hold the encode up
        try
        {
            var r = await RunOnceAsync(smi, new() { "--query-gpu=memory.free", "--format=csv,noheader,nounits" }, limit.Token, false, null);
            return r.ExitCode != 0 ? null : r.StdOut.Split('\n')
                .Select(l => long.TryParse(l.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) ? v : (long?)null).Max();
        }
        catch (Exception) when (!ct.IsCancellationRequested) { return null; }
    }

    /// <summary>Tests: each tool as it starts (to watch its memory).</summary>
    internal static Action<Process>? Started;

    internal static async Task<RunResult> RunOnceAsync(string exe, List<string> args, CancellationToken ct, bool lowPriority, Action<string>? onStdOut,
        IReadOnlyDictionary<string, string>? env = null)
    {
        var gate = PauseGate.Current;
        if (gate is not null) await gate.WaitAsync(ct); // a paused job starts nothing new
        var psi = new ProcessStartInfo(exe)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardError = true,
            RedirectStandardOutput = true,
            StandardErrorEncoding = Encoding.UTF8,
            StandardOutputEncoding = Encoding.UTF8,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        if (env is not null) foreach (var (k, v) in env) psi.Environment[k] = v;

        using var p = new Process { StartInfo = psi };
        var err = new StringBuilder();
        var output = new StringBuilder();
        p.ErrorDataReceived += (_, e) =>
        {
            if (e.Data is null) return;
            lock (err)
            {
                err.AppendLine(e.Data);
                if (err.Length > 200_000) err.Remove(0, err.Length - 100_000);
            }
        };
        p.OutputDataReceived += (_, e) =>
        {
            if (e.Data is null) return;
            if (onStdOut is not null) onStdOut(e.Data);
            else lock (output) output.AppendLine(e.Data);
        };

        ct.ThrowIfCancellationRequested();
        p.Start();
        ChildProcesses.Track(p, capped: true);
        Started?.Invoke(p);
        gate?.Add(p);
        try
        {
            if (lowPriority)
                try { p.PriorityClass = ProcessPriorityClass.BelowNormal; } catch { /* already exited */ }
            p.BeginErrorReadLine();
            p.BeginOutputReadLine();
            try
            {
                await p.WaitForExitAsync(ct);
            }
            catch (OperationCanceledException)
            {
                try { p.Kill(entireProcessTree: true); p.WaitForExit(10_000); } catch { } // frozen or not
                throw;
            }
            p.WaitForExit(); // drains the async readers
        }
        finally { gate?.Remove(p); }
        string o, e2;
        lock (output) o = output.ToString();
        lock (err) e2 = err.ToString();
        return new(p.ExitCode, o, e2);
    }

    static readonly Dictionary<string, Task<bool>> EncoderChecks = new();

    /// <summary>
    /// Whether this PC can use an ffmpeg encoder (e.g. a GPU's): tested with a tiny 10-bit encode, since the encoder
    /// being compiled in says nothing about the hardware or driver being there. Kept once it works; a failure is tested again.
    /// </summary>
    /// <exception cref="TimeoutException">The test didn't end in <paramref name="limit"/> (2 min): a driver that hangs (being
    /// updated) mustn't hold the queue for good. Not kept: tried again next time.</exception>
    public static Task<bool> EncoderWorksAsync(string encoder, IEnumerable<string>? extra = null, TimeSpan? limit = null)
    {
        var key = string.Join(" ", new[] { encoder }.Concat(extra ?? Array.Empty<string>()));
        lock (EncoderChecks)
        {
            if (EncoderChecks.TryGetValue(key, out var t)) return t;
            var args = new List<string> { "-hide_banner", "-nostdin", "-loglevel", "error", "-f", "lavfi",
                "-i", "testsrc2=s=256x256:d=0.3", "-pix_fmt", "p010le", "-c:v", encoder, "-profile:v", "main10" };
            if (extra is not null) args.AddRange(extra);
            args.AddRange(new[] { "-f", "null", "-" });
            var within = limit ?? TimeSpan.FromMinutes(2);
            t = Task.Run(async () =>
            {
                using var cts = new CancellationTokenSource(within);
                // Past the GPU gate: a missing encoder must fail at once, not be tried again for half an hour.
                try { if (FFmpeg is not null && (await RunOnceAsync(FFmpeg, args, cts.Token, false, null)).ExitCode == 0) return true; }
                catch (OperationCanceledException) when (cts.IsCancellationRequested)
                {
                    lock (EncoderChecks) EncoderChecks.Remove(key);
                    throw new TimeoutException($"{encoder}'s test encode didn't end in {within.TotalSeconds:0} s");
                }
                catch { }
                lock (EncoderChecks) EncoderChecks.Remove(key); // not kept either: a driver restarting fails at once too
                return false;
            });
            EncoderChecks[key] = t;
            return t;
        }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern bool GetDiskFreeSpaceEx(string directory, out ulong freeForUser, out ulong total, out ulong totalFree);

    /// <summary>Free bytes on the volume holding <paramref name="dir"/> (works for UNC shares); null if unknown.</summary>
    public static long? FreeSpace(string dir)
    {
        try
        {
            if (IsWindows)
            {
                if (!dir.EndsWith('\\')) dir += '\\';
                // This API reads a folder of 259+ characters only in its \\?\ form (no long-path support of its own).
                if (dir.Length >= 259 && !dir.StartsWith(@"\\?\")) dir = dir.StartsWith(@"\\") ? @"\\?\UNC\" + dir[2..] : @"\\?\" + dir;
                return GetDiskFreeSpaceEx(dir, out var free, out _, out _) ? (long)free : null;
            }
            return new DriveInfo(Path.GetFullPath(dir)).AvailableFreeSpace;
        }
        catch { return null; }
    }

    [DllImport("kernel32.dll")]
    static extern uint SetThreadExecutionState(uint flags);

    /// <summary>Stops Windows sleeping while encoding (display may still turn off). Call on the UI thread.</summary>
    public static void KeepAwake(bool on)
    {
        if (IsWindows) SetThreadExecutionState(on ? 0x80000001u /* CONTINUOUS | SYSTEM_REQUIRED */ : 0x80000000u);
    }

    public static string Size(long bytes) => bytes switch
    {
        < 0 => "-" + Size(-bytes),
        >= 1L << 40 => $"{bytes / (double)(1L << 40):0.00} TB",
        >= 1L << 30 => $"{bytes / (double)(1L << 30):0.00} GB",
        _ => $"{bytes / (double)(1L << 20):0} MB",
    };

    /// <summary>Invariant-culture number, for ffmpeg arguments.</summary>
    public static string Str(double v) => v.ToString(CultureInfo.InvariantCulture);

    /// <summary>Whether <paramref name="path"/> lies inside <paramref name="folder"/> (any depth).</summary>
    public static bool IsUnder(string path, string folder)
    {
        try
        {
            var f = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
            var sep = Path.DirectorySeparatorChar;
            return path.StartsWith(f.EndsWith(sep) ? f : f + sep, StringComparison.OrdinalIgnoreCase);
        }
        catch (ArgumentException)
        {
            return false; // malformed folder setting
        }
    }
}

/// <summary>
/// Every tool process the app starts. On exit (or a crash) they are killed, so no ffmpeg or AI runtime is left
/// running in the background after the app is gone.
/// </summary>
public static class ChildProcesses
{
    static readonly List<Process> Running = new();

    /// <param name="capped">A tool (ffmpeg, whisper…): held to <see cref="JobObject.ToolMemoryLimit"/>. The AI runtime isn't.</param>
    public static void Track(Process p, bool capped = false)
    {
        lock (Running)
        {
            Running.RemoveAll(x => { try { return x.HasExited; } catch { return true; } });
            Running.Add(p);
        }
        JobObject.Add(p, capped);
    }

    public static void KillAll()
    {
        lock (Running)
        {
            Stop(Running);
            Running.Clear();
        }
    }

    /// <summary>Kills them and waits until they're really gone: the AI engine takes seconds to let go of graphics memory.</summary>
    internal static void Stop(IReadOnlyCollection<Process> processes)
    {
        foreach (var p in processes)
            try { if (!p.HasExited) p.Kill(entireProcessTree: true); } catch { }
        var until = DateTime.UtcNow.AddSeconds(10);
        foreach (var p in processes)
            try { p.WaitForExit(Math.Max(0, (int)(until - DateTime.UtcNow).TotalMilliseconds)); } catch { }
    }
}

/// <summary>
/// The graphics card's memory, shared by the AI, the encodes and the checks that decode on the card. Past what Windows
/// lets programs have (about 95% of it) it moves memory to and from the PC's all the time and everything on the card
/// crawls: on the RTX 5090, the AI (23.3 GB) beside four 4K encodes and two checks answered a word per 30 s, the encodes
/// ran 20 times slower, and nvidia-smi still showed 1.6 GB free. So a tool goes on the card only while nvidia-smi's free
/// memory covers what it will take, besides the tools just started (their memory isn't in that figure yet) and the AI's
/// while it loads.
/// </summary>
internal sealed class VramGate
{
    public static readonly VramGate Card = new(Tools.FreeVramMibAsync);

    /// <summary>Left free besides: what Windows keeps (1.6 GB on a 32 GB card) and some slack.</summary>
    internal const long HeadroomMib = 2048;

    /// <summary>
    /// Graphics memory a tool takes at most, in MiB: measured on the RTX 5090 at 4K and 1080p, plus about a tenth. A CUDA
    /// context 350; NVENC at p7 with 32 frames of lookahead 100 + 1,500 per 4K picture; each decoder on the card 825 per
    /// 4K picture; Vulkan's Dolby Vision mapping 360. (A 4K encode took 1.9 GB, 2.7 decoding on the card; a 1080p one 0.8.)
    /// With one CUDA context for all (<paramref name="shared"/>: an encode that checks itself, at p4 without multipass, 8 to
    /// 12 at once) the encoder and its context 540 + 970 per 4K picture and each decoder 835 (3840x2160 decoded and checked
    /// on the card 3,005; 3840x1608 2,494, 2,506 with a CPU filter, 1,877 decoded on the CPU; 1920x804 1,022, 992, 871).
    /// <paramref name="vulkan"/>: filters with a device of their own on the card, Vulkan's or OpenCL's (the sharpening on the
    /// card: 1,431 for 1920x804, 2,962 for 3840x2160).
    /// </summary>
    internal static long NeedMib(bool encode, int cudaInputs, bool vulkan, long pixels, bool shared = false)
    {
        double r = (pixels > 0 ? pixels : 3840 * 2160) / (3840.0 * 2160); // unknown: 4K
        if (shared && encode) return (long)Math.Ceiling(590 + 1065 * r + cudaInputs * 920 * r + (vulkan ? 450 : 0));
        return (long)Math.Ceiling((encode || cudaInputs > 0 ? 400 : 0) + (encode ? 150 + 1600 * r : 0) + cudaInputs * 900 * r + (vulkan ? 450 : 0));
    }

    static readonly AsyncLocal<long> PictureScope = new();

    /// <summary>The picture size (pixels) of the file the calling job works on (it flows through awaits); 0: unknown.</summary>
    public static long Picture { get => PictureScope.Value; set => PictureScope.Value = value; }

    static readonly AsyncLocal<bool> SpareOnlyScope = new();

    /// <summary>The calling job is the subtitle sweep's (it flows through awaits): a wait for room admits only in spare room,
    /// never ahead of a tool that waits.</summary>
    public static bool SpareOnly { get => SpareOnlyScope.Value; set => SpareOnlyScope.Value = value; }

    int _starved; // tools whose room test failed after their pause wait, still waiting for room
    long _lastStarved; // when one last started or stopped waiting so (UTC ticks)

    /// <summary>A tool waits for room on the card (its room test failed after its pause wait): the AI steps aside for it.</summary>
    public bool Starved => Volatile.Read(ref _starved) > 0;

    /// <summary>When a tool last waited for room: the room wasn't spare then, even if no look of the AI's saw it.</summary>
    internal DateTime LastStarved => new(Interlocked.Read(ref _lastStarved), DateTimeKind.Utc);

    void Starve(ref bool starved, bool now)
    {
        if (starved == now) return;
        starved = now;
        Interlocked.Add(ref _starved, now ? 1 : -1);
        Interlocked.Exchange(ref _lastStarved, DateTime.UtcNow.Ticks);
    }

    /// <summary>The same reading on the CPU: without the card's decoder.</summary>
    internal static List<string> WithoutCuda(List<string> args)
    {
        var a = new List<string>(args.Count);
        for (int i = 0; i < args.Count; i++)
            if (args[i] is "-hwaccel" or "-hwaccel_output_format" && i + 1 < args.Count && args[i + 1] == "cuda") i++;
            else a.Add(args[i]);
        return a;
    }

    readonly Func<CancellationToken, Task<long?>> _free;
    readonly SemaphoreSlim _lock = new(1, 1);
    readonly List<Admission> _on = new();
    readonly SortedDictionary<long, long> _queue = new(); // the tools waiting for room (ticket → need), first come first served
    long _tickets;

    public VramGate(Func<CancellationToken, Task<long?>> free) => _free = free;

    /// <summary>How long a started tool's memory may take to show in nvidia-smi's figure.</summary>
    public TimeSpan Settle { get; init; } = TimeSpan.FromSeconds(30);
    public TimeSpan Poll { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>A tool's place on the card, until disposed.</summary>
    public sealed class Admission : IDisposable
    {
        readonly VramGate _gate;
        internal readonly long Mib;
        internal readonly DateTime Since;
        internal Admission(VramGate gate, long mib, DateTime since) => (_gate, Mib, Since) = (gate, mib, since);
        public void Dispose() { lock (_gate._on) _gate._on.Remove(this); }
    }

    /// <summary>
    /// A place for a tool taking <paramref name="needMib"/>. When <paramref name="wait"/>, waits its turn and for room (with
    /// nothing of ours on the card it goes anyway, else nothing would run); in turn, so 1080p encodes can't keep a 4K one
    /// out. Otherwise null at once unless there's room beside what the first tool waiting could take now (a check can read
    /// on the CPU instead): room that tool can't use until a running one ends would sit idle while the CPU decodes.
    /// Also a place when nvidia-smi can't tell (other cards) and nothing waits. <paramref name="ahead"/>: waits for room
    /// only, not its turn. <paramref name="cpu"/>: null instead of waiting while the AI's room is kept for a wake that won't
    /// give way to it (it can read on the CPU).
    /// Under <see cref="SpareOnly"/> a wait takes no turn and goes only in spare room: nothing waits, and its need plus the
    /// headroom free.
    /// </summary>
    public async Task<Admission?> AdmitAsync(long needMib, bool wait, CancellationToken ct, bool ahead = false, bool cpu = false)
    {
        bool spare = wait && SpareOnly; // the sweep's: no ticket, so no tool in line waits behind it
        long ticket = 0;
        bool starved = false;
        if (wait && !ahead && !spare) lock (_queue) _queue.Add(ticket = ++_tickets, needMib);
        try
        {
            while (true)
            {
                if (PauseGate.Current is { } pause)
                {
                    if (pause.Paused) Starve(ref starved, false); // frozen, it waits for the resume, not for room
                    await pause.WaitAsync(ct); // a paused job's tools take no room
                }
                await _lock.WaitAsync(ct);
                try
                {
                    bool turn, waiting;
                    long next = 0; // what the first tool waiting takes, for a tool that doesn't wait
                    lock (_queue)
                    {
                        turn = ahead || !wait || spare || _queue.Keys.First() == ticket;
                        if (!wait && !ahead && _queue.Count > 0) next = _queue.First().Value;
                        waiting = _queue.Count > 0;
                    }
                    if (turn)
                    {
                        var free = await FreeAsync(ct);
                        if (PauseGate.Current is { Paused: true }) continue; // paused meanwhile: that figure will be old
                        var now = DateTime.UtcNow;
                        var (on, starting) = Use();
                        long reserved = Interlocked.Read(ref Tools.ReservedVramMib);
                        long room = free - starting - Reserved(free) ?? 0; // going anyway (below) waits for any load
                        // Its next look takes it: it fits now, or goes anyway with nothing of ours on the card.
                        long kept = next > 0 && (room >= next + HeadroomMib || on == 0 && reserved == 0) ? next : 0;
                        // No reading: a card nvidia-smi can't read (other makers), or a hiccup of one it read before.
                        if (spare
                                // Nothing of ours on the card isn't a reason to go: another program's memory is no spare room.
                                ? !waiting && !Starved && (free is null ? !_measured : room >= needMib + HeadroomMib)
                                : free is null ? next == 0 && (!_measured || wait && on == 0 && reserved == 0)
                                               : room - kept >= needMib + HeadroomMib || wait && on == 0 && reserved == 0)
                        {
                            Starve(ref starved, false);
                            var a = new Admission(this, needMib, now);
                            lock (_on) _on.Add(a);
                            return a;
                        }
                        // It waits for room the AI may hold (a check that reads on the CPU instead doesn't); the sweep's
                        // tools only take what's spare, so the AI never steps aside for them.
                        if (wait && !spare && !(cpu && KeptAtOnce())) Starve(ref starved, true);
                    }
                }
                finally { _lock.Release(); }
                if (!wait || cpu && KeptAtOnce()) return null;
                await Task.Delay(Poll, ct);
            }
        }
        finally
        {
            Starve(ref starved, false);
            if (ticket != 0) lock (_queue) _queue.Remove(ticket);
        }
    }

    /// <summary>Our tools on the card now, and what those started too recently to show in nvidia-smi's figure take (in a
    /// figure read at <paramref name="reading"/>: also those started since).</summary>
    internal (int On, long StartingMib) Use(DateTime? reading = null)
    {
        var now = reading ?? DateTime.UtcNow;
        var resumed = PauseGate.LastResumed; // a tool frozen before its memory showed takes it once resumed
        lock (_on) return (_on.Count, _on.Where(a => now - (a.Since > resumed ? a.Since : resumed) < Settle).Sum(a => a.Mib));
    }

    /// <summary>
    /// Keeps <paramref name="needMib"/> free for the AI from now on (<see cref="Tools.ReservedVramMib"/>) if the card has room
    /// for it now: decided between admissions, so no tool takes that room in the same moment. With nothing of ours on the
    /// card, its need alone (a 24 GB card can't show the 27B its need plus the headroom). Unknown free memory = room, unless
    /// nvidia-smi has answered before (one failed reading mustn't load it into a full card). <paramref name="spare"/>: only
    /// room no tool waits for (none waits for room it hasn't got, and the first in line keeps its need). Without
    /// <paramref name="keep"/> it only looks. <paramref name="givesWay"/> (the sweep's load): asked whether that load gives way
    /// to a tool that waits for its room (see <see cref="KeptAtOnce"/>); while it loads, its room counts as <see cref="Reserved"/>.
    /// </summary>
    internal async Task<bool> ReserveAsync(long needMib, CancellationToken ct, bool spare = false, bool keep = true, Func<bool>? givesWay = null)
    {
        await _lock.WaitAsync(ct);
        try
        {
            var (on, starting) = Use();
            long first = 0;
            if (spare)
            {
                if (Starved) return false;
                lock (_queue) first = _queue.Count > 0 ? _queue.First().Value : 0;
            }
            var free = await FreeAsync(ct);
            if (free is null ? _measured : free - starting - first < needMib + (on == 0 ? 0 : HeadroomMib)) return false;
            if (keep)
            {
                // The figure as the room test above took it: our tools still starting count as shown, so their memory showing
                // during the load isn't taken for the AI's.
                if (givesWay is not null && free is { } f) lock (_on) _load = (f - starting, DateTime.UtcNow, givesWay);
                Interlocked.Exchange(ref Tools.ReservedVramMib, needMib);
            }
            return true;
        }
        finally { _lock.Release(); }
    }

    // nvidia-smi's figure when room was kept for a load that gives way (less our tools still starting), when, and whether it
    // gives way now (under _on)
    (long Free, DateTime At, Func<bool> GivesWay)? _load;

    /// <summary>
    /// What's kept for the AI beside nvidia-smi's figure <paramref name="free"/>. While a sweep's wake loads, only what that
    /// figure doesn't show of it yet (its drop since, less our tools started since): counting the room kept and its memory
    /// already in the figure left a tool that fits beside the loaded AI waiting for the load.
    /// </summary>
    long Reserved(long? free)
    {
        long reserved = Interlocked.Read(ref Tools.ReservedVramMib);
        lock (_on)
            return _load is { } l && free is { } f
                ? Math.Max(0, reserved - Math.Max(0, l.Free - f - _on.Where(a => a.Since >= l.At).Sum(a => a.Mib)))
                : reserved;
    }

    /// <summary>Room kept for a wake that won't give way (an urgent one: a new file's, the chat's, or a sweep's load one of them
    /// joined): a check reads on the CPU instead of waiting. A load that gives way does so for the check instead.</summary>
    bool KeptAtOnce()
    {
        Func<bool>? givesWay;
        lock (_on) givesWay = _load?.GivesWay;
        return Interlocked.Read(ref Tools.ReservedVramMib) > 0 && givesWay?.Invoke() != true; // asked outside the lock: it takes the AI's
    }

    /// <summary>Nothing kept for the AI anymore: it's awake (its memory in nvidia-smi's figure), or its wake ended.</summary>
    internal void Unreserve()
    {
        lock (_on) _load = null;
        Interlocked.Exchange(ref Tools.ReservedVramMib, 0);
    }

    bool _measured; // nvidia-smi has given a figure (read under _lock)
    (long? Free, DateTime At) _last; // its last figure, for a look that can't wait for it (under _on)
    int _reading;

    async Task<long?> FreeAsync(CancellationToken ct)
    {
        var free = await _free(ct);
        if (free is not null) _measured = true;
        lock (_on) _last = (free, DateTime.UtcNow);
        return free;
    }

    /// <summary>
    /// Room for <paramref name="needMib"/> plus the headroom beside our tools now (its need alone with none on the card), and
    /// no tool waiting for room, from nvidia-smi's last figure: read again meanwhile once it's older than <see cref="Poll"/>,
    /// since this can't wait for it. No figure from the last minute: no.
    /// </summary>
    internal bool SpareNow(long needMib)
    {
        if (Starved) return false;
        lock (_queue) if (_queue.Count > 0) return false;
        (long? Free, DateTime At) last;
        lock (_on) last = _last;
        var now = DateTime.UtcNow;
        if (now - last.At > Poll && Interlocked.Exchange(ref _reading, 1) == 0)
            _ = Task.Run(async () =>
            {
                try
                {
                    await _lock.WaitAsync();
                    try { await FreeAsync(CancellationToken.None); } finally { _lock.Release(); }
                }
                catch { } // no figure this time: the next look asks again
                finally { Interlocked.Exchange(ref _reading, 0); }
            });
        if (now - last.At > TimeSpan.FromMinutes(1)) return false;
        var (on, starting) = Use(last.At);
        return last.Free is not { } free ? !_measured : free - starting >= needMib + (on == 0 ? 0 : HeadroomMib);
    }
}

/// <summary>
/// Pause for the running jobs: their tools are frozen where they are (nothing is lost or done twice), and new tools
/// and AI requests wait until <see cref="Resume"/>. Only work done for a job waits: the chat never does.
/// </summary>
public sealed class PauseGate
{
    static readonly AsyncLocal<PauseGate?> Scope = new();

    /// <summary>The gate of the job the calling code works for (it flows through awaits); null outside jobs.</summary>
    public static PauseGate? Current { get => Scope.Value; set => Scope.Value = value; }

    readonly object _lock = new();
    readonly HashSet<Process> _running = new();
    TaskCompletionSource? _resumed;

    public bool Paused { get { lock (_lock) return _resumed is not null; } }

    /// <summary>When a pause last ended (any gate's).</summary>
    internal static DateTime LastResumed { get; private set; }

    static int _pausedGates;
    /// <summary>Some job's tools are frozen now (any gate's).</summary>
    internal static bool AnyPaused => Volatile.Read(ref _pausedGates) > 0;

    public void Pause()
    {
        lock (_lock)
        {
            if (_resumed is not null) return;
            _resumed = new(TaskCreationOptions.RunContinuationsAsynchronously);
            Interlocked.Increment(ref _pausedGates);
            foreach (var p in _running) Freeze(p, true);
        }
    }

    public void Resume()
    {
        lock (_lock)
        {
            if (_resumed is null) return;
            Interlocked.Decrement(ref _pausedGates);
            LastResumed = DateTime.UtcNow;
            foreach (var p in _running) Freeze(p, false);
            _resumed.SetResult();
            _resumed = null;
        }
    }

    /// <summary>Done at once unless paused, else when resumed.</summary>
    public Task WaitAsync(CancellationToken ct)
    {
        lock (_lock) return _resumed?.Task.WaitAsync(ct) ?? Task.CompletedTask;
    }

    internal void Add(Process p)
    {
        lock (_lock)
        {
            _running.Add(p);
            if (_resumed is not null) Freeze(p, true); // started just as the pause came
        }
    }

    internal void Remove(Process p) { lock (_lock) _running.Remove(p); }

    /// <summary>The tools running for these jobs (tests).</summary>
    internal int[] Pids() { lock (_lock) return _running.Select(p => p.Id).ToArray(); }

    [DllImport("ntdll.dll")] static extern int NtSuspendProcess(IntPtr process);
    [DllImport("ntdll.dll")] static extern int NtResumeProcess(IntPtr process);

    // shortcut: only Windows freezes running tools; elsewhere they finish their step and only new ones wait. Add SIGSTOP/SIGCONT if it ships there.
    static void Freeze(Process p, bool on)
    {
        if (!OperatingSystem.IsWindows()) return;
        try { _ = on ? NtSuspendProcess(p.Handle) : NtResumeProcess(p.Handle); }
        catch { /* it just ended */ }
    }
}

/// <summary>
/// Windows job objects with "kill on close": children assigned to them die with the app even if it crashes or is
/// killed from Task Manager. The tools' one also caps each tool's memory. A no-op elsewhere.
/// </summary>
static class JobObject
{
    /// <summary>
    /// Memory (committed bytes) one tool may take: three times the most one needs (a 4K check, 5 GB). One that
    /// runs away fails alone instead of using up the PC's memory: in his run one ffmpeg reached 122 GB, and every check
    /// beside it failed with "Cannot allocate memory".
    /// </summary>
    internal const long ToolMemoryLimit = 16L << 30;

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    static extern IntPtr CreateJobObject(IntPtr attributes, string? name);

    [DllImport("kernel32.dll")]
    static extern bool SetInformationJobObject(IntPtr job, int infoClass, ref ExtendedLimitInformation info, int size);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool AssignProcessToJobObject(IntPtr job, IntPtr process);

    [StructLayout(LayoutKind.Sequential)]
    struct BasicLimitInformation
    {
        public long PerProcessUserTimeLimit, PerJobUserTimeLimit;
        public uint LimitFlags;
        public UIntPtr MinimumWorkingSetSize, MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public UIntPtr Affinity;
        public uint PriorityClass, SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct IoCounters
    {
        public ulong ReadOperationCount, WriteOperationCount, OtherOperationCount, ReadTransferCount, WriteTransferCount, OtherTransferCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct ExtendedLimitInformation
    {
        public BasicLimitInformation Basic;
        public IoCounters Io;
        public UIntPtr ProcessMemoryLimit, JobMemoryLimit, PeakProcessMemoryUsed, PeakJobMemoryUsed;
    }

    static readonly Lazy<IntPtr> Plain = new(() => Create(0)), Tools = new(() => Create(ToolMemoryLimit));

    static IntPtr Create(long memoryLimit)
    {
        if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows)) return IntPtr.Zero;
        try
        {
            var job = CreateJobObject(IntPtr.Zero, null);
            var info = new ExtendedLimitInformation
            {
                Basic = { LimitFlags = 0x2000u /* KILL_ON_JOB_CLOSE */ | (memoryLimit > 0 ? 0x100u /* PROCESS_MEMORY */ : 0) },
                ProcessMemoryLimit = (UIntPtr)(ulong)memoryLimit,
            };
            SetInformationJobObject(job, 9 /* ExtendedLimitInformation */, ref info, Marshal.SizeOf<ExtendedLimitInformation>());
            return job;
        }
        catch { return IntPtr.Zero; }
    }

    public static void Add(Process p, bool capped)
    {
        var job = (capped ? Tools : Plain).Value;
        if (job == IntPtr.Zero) return;
        try { AssignProcessToJobObject(job, p.Handle); } catch { }
    }
}
