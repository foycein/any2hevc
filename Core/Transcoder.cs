using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Any2Hevc.Ai;
using Any2Hevc.Subs;

namespace Any2Hevc;

/// <summary>Per-file changes, from the AI's advice after a failure.</summary>
public sealed class JobTweaks
{
    public bool NoGpuDecode { get; set; }
    public bool NoCrop { get; set; }
    public bool NoFake4K { get; set; }
    public bool ForceX265 { get; set; }
    /// <summary>The AI saw major damage in a try: none goes in without its clean look (it's woken for it, and waited for).
    /// Kept in the history at once (<see cref="FileRecord.LookAgain"/>): a stop or a restart doesn't forget it.</summary>
    public bool LookAgain { get; set; }
}

/// <summary>The AI saw visible damage in the finished file: redo it at higher quality.</summary>
public sealed class VisualCheckException(string message) : InvalidOperationException(message);

/// <summary>The AI saw damage in an earlier try and can't look at this one ever (no AI, nothing to show it): not swapped in.</summary>
public sealed class NoLookException() : InvalidOperationException("The AI saw damage in an earlier try and can't look at this one: kept as it is");

/// <summary>The new file's folder hasn't room for it: its drive's fault, not the file's. The engine queues it again once
/// <see cref="Folder"/> has <see cref="Needed"/> bytes free.</summary>
public sealed class NoRoomException(string folder, long needed)
    : IOException($"There is not enough space on the disk for its new file: {folder} has less than {Tools.Size(needed)} free")
{
    public string Folder { get; } = folder;
    public long Needed { get; } = needed;
}

public enum JobState { Pending, Skipped, Working, Done, Failed }

public sealed class Job
{
    public required string Path { get; init; }
    /// <summary>The library folder the file was found under; backups and output copies mirror the path below it.</summary>
    public required string Root { get; init; }
    public MediaInfo? Media { get; set; }
    public JobState State { get; set; }
    public Outcome? Outcome { get; set; }
    public string Status { get; set; } = "";
    public string QualityName { get; set; } = "";
    public int? Quality { get; set; }
    public double? Vmaf { get; set; }
    /// <summary>Score of the whole finished file against the source (the full-file check).</summary>
    public double? FullVmaf { get; set; }
    public long? NewSize { get; set; }
    /// <summary>The size before conversion, for a converted file read back from history (its Media is then the new file).</summary>
    public long? OriginalSize { get; set; }
    /// <summary>Picture size after removing black bars, e.g. "1920x800"; null when not cropped.</summary>
    public string? Crop { get; set; }
    /// <summary>Fake 4K stored at its real resolution, e.g. "1920x1080"; null when the resolution was kept.</summary>
    public string? Downscaled { get; set; }
    /// <summary>The library file after the job (the HEVC file when replacing, else the untouched source).</summary>
    public string? NewPath { get; set; }
    /// <summary>Where the original was moved (backup mode), so Revert can put it back.</summary>
    public string? BackupPath { get; set; }
    /// <summary>Delete mode with the safety net: where the original waits a few days before it is deleted.</summary>
    public string? SafetyPath { get; set; }
    /// <summary>Keep this file's original in the safety net instead of deleting it straight away.</summary>
    public bool UseSafetyNet { get; set; }
    /// <summary>The title's original language (ISO 639-2) from Sonarr/Radarr, when known.</summary>
    public string? OriginalLanguage { get; set; }
    public TrackPlan? Plan { get; set; }
    /// <summary>The finished file's probe (from the checks).</summary>
    public MediaInfo? NewMedia { get; set; }
    /// <summary>When the encode finished (local time).</summary>
    public DateTime? Finished { get; set; }
    /// <summary>Found by watch mode; queued ahead of the existing backlog.</summary>
    public bool Arrived { get; set; }
    /// <summary>Free for the UI (its list row).</summary>
    public object? Tag { get; set; }
    public JobTweaks Tweaks { get; } = new();
    /// <summary>What the AI saw in the video ("Anime with clean lines"); null without AI.</summary>
    public string? Content { get; set; }
    /// <summary>Attempts at this file in this run (the AI may advise one retry).</summary>
    public int Attempts { get; set; }
    /// <summary>The subtitle tracks of the output (from the plan and the subtitle workshop).</summary>
    public List<SubOut>? Subs { get; set; }
    /// <summary>Only the subtitles change (the file is already converted): copy everything else.</summary>
    public bool SubtitlesOnly { get; set; }
    /// <summary>With <see cref="SubtitlesOnly"/>: its subtitle blocks are written long after their time (see
    /// <see cref="MkvLayout"/>), so it's written again with them in place even if nothing else changes.</summary>
    public bool SubtitlesLate { get; set; }
    /// <summary>Its video goes into the new file as it is: already HEVC 10-bit, and the target quality would need more room
    /// than the original takes (see <see cref="Transcoder.CanKeepVideo"/>). Only the tracks change.</summary>
    public bool KeepVideo { get; set; }
    /// <summary>A swap journal still to remove once the result is recorded (see <see cref="SwapJournal"/>).</summary>
    public string? JournalPath { get; set; }
    /// <summary>The new file of the latest try, while it's written (a try its drive cut off can leave it behind).</summary>
    public string? TempPath { get; set; }
    /// <summary>Tries in this run that its drive or NAS cut off: after three it's given up on, and he's told.</summary>
    public int DriveFailures { get; set; }
    /// <summary>The new file's size and time as it went in (a rename keeps them), so its record never needs the drive again.</summary>
    public FileStamp? SwappedIn { get; set; }
    /// <summary>While it's converted: the copy on a local disk of an original on a network share (see <see cref="Staging"/>).</summary>
    public string? LocalCopy { get; set; }
    /// <summary>What the job's tools read: the local copy, else the original.</summary>
    public string Source => LocalCopy ?? Path;
    /// <summary>Only zero bytes when read (see <see cref="EmptyFileException"/>): not read again until it changes.</summary>
    public FileStamp? Blank { get; set; }
    /// <summary>Waiting for room (see <see cref="NoRoomException"/>): queued again once its folder has the bytes free.</summary>
    public (string Folder, long Needed)? Room { get; set; }
    /// <summary>Its <see cref="Room"/> once a worker took it, until its start holds that room (the folder test, the lookups and
    /// the AI's language guess come first): the engine's re-check counts it meanwhile. Written under the room's lock.</summary>
    internal (string Folder, long Needed)? Booked { get; set; }
    /// <summary>Queued by the subtitle sweep (<see cref="Engine.StartSubtitleSweepAsync"/>): <see cref="SubtitlesOnly"/>, not late.</summary>
    public bool Sweep { get; set; }
    /// <summary>May use the AI, decided at its start: a sweep job, or a new file with "AI for new files" on.</summary>
    public bool MayUseAi { get; set; }
    /// <summary>Its subtitles came out complete and checked: recorded as checked at <see cref="FileRecord.CheckVersion"/>.</summary>
    public bool SubtitlesComplete { get; set; }
    /// <summary>Why its subtitles aren't complete, for the needs-you line.</summary>
    public string? SubtitlesNote { get; set; }
    /// <summary>Subtitle files next to the original that went in or were judged: deleted for good once it's recorded.</summary>
    public List<Sidecar>? Sidecars { get; set; }
    /// <summary>The original's OpenSubtitles hash, kept in its record (<see cref="FileRecord.OsHash"/>) for the sweep's lookups:
    /// set at its conversion, given from the record to a converted file's subtitle job.</summary>
    public string? OsHash { get; set; }
}

/// <summary>
/// Re-encodes one file to HEVC Main10 at the highest CRF / CQ whose encode still reaches the target VMAF: short
/// samples spread through the file are test-encoded in a binary search, VMAF-scored against the source samples,
/// and the winner predicts the final size. The streams kept follow <see cref="TrackPlanner"/>. The result is
/// verified in full before it replaces the original.
/// </summary>
public sealed class Transcoder
{
    /// <summary>Version of the output rules (10-bit, track rules). Our encodes from older rules are redone.</summary>
    public const int RulesVersion = 2;

    readonly AppSettings _s;
    readonly EncoderKind _enc;
    readonly Action<string> _log;
    /// <summary>Status text and fraction done (negative while it can't be known).</summary>
    readonly Action<string, double> _progress;
    /// <summary>One short plain-English line about a decision, for the dashboard's status line.</summary>
    readonly Action<string> _insight;

    /// <summary>The built-in AI, when it's ready: tunes per video and looks at the finished file.</summary>
    public IAdvisor? Advisor { get; init; }
    /// <summary>What the subtitle workshop may use (cleaning works without AI; translation and OCR need it).</summary>
    public SubtitleTools? SubTools { get; init; }

    const double SampleSeconds = 8;

    public Transcoder(AppSettings settings, EncoderKind encoder, Action<string> log, Action<string, double> progress, Action<string>? insight = null)
    {
        if (encoder == EncoderKind.Auto) throw new ArgumentException("Resolve the encoder before creating a transcoder", nameof(encoder));
        _s = settings;
        _enc = encoder;
        _log = log;
        _progress = progress;
        _insight = insight ?? (_ => { });
    }

    /// <summary>What the plan means, in a few words: "Japanese audio only · English subtitles (Arabic still missing)".</summary>
    public static string Describe(TrackPlan plan, MediaInfo m)
    {
        var parts = new List<string>();
        var langs = plan.Audio.Select(a => Languages.Name(a.Language)).Distinct().ToList();
        if (langs.Count > 0)
        {
            int dropped = m.Audio.Count - plan.Audio.Count;
            parts.Add($"{string.Join(" + ", langs)} audio{(dropped > 0 ? $" ({dropped} other track{(dropped == 1 ? "" : "s")} removed)" : "")}" +
                      (plan.Audio.Any(a => a.Convert) ? ", shrunk to Dolby Digital Plus" : ""));
        }
        var subs = plan.Subtitles.Where(x => x.Role == SubtitleRole.Full).Select(x => Languages.Name(x.Language)).Distinct().ToList();
        parts.Add(subs.Count > 0 ? $"{string.Join(" + ", subs)} subtitles" : "no subtitles yet");
        if (plan.MissingSubtitles.Count > 0 && subs.Count > 0) parts[^1] += $" ({string.Join(" + ", plan.MissingSubtitles.Select(Languages.Name))} still missing)";
        return string.Join(" · ", parts);
    }

    /// <summary>Why a file isn't worth testing at all, or null if it should be queued.</summary>
    public static string? SkipReason(MediaInfo m, AppSettings s)
    {
        if (m.Width == 0) return "No video";
        if (m.VideoCodec == "hevc" && m.EncodedByUs)
        {
            // Re-encoding our own output stacks quality loss: only files made under older rules, and only if wanted.
            if (m.RulesVersion >= RulesVersion) return "Already re-encoded";
            if (!s.RedoOldEncodes) return "Already re-encoded (older rules)";
        }
        else if (m.VideoCodec == "hevc" && !s.ReencodeHevc) return "Already HEVC";
        if (m.AsEncoded().IsHdr && !s.ConvertHdr) return "HDR";
        if (m.IsDolbyVisionOnly && !DolbyVisionWorks()) return "Dolby Vision 5 needs a graphics card with Vulkan";
        if (m.Duration < 60) return "Shorter than 1 min";
        return null;
    }

    static Task<bool>? _dolbyVision;
    static DateTime _dolbyVisionHung;
    static bool _dolbyVisionFailed;
    static readonly object DolbyVisionLock = new();
    internal static TimeSpan DolbyVisionLimit { get; set; } = TimeSpan.FromMinutes(2); // a hung driver mustn't hold a scan
    internal static TimeSpan DolbyVisionRetry { get; set; } = TimeSpan.FromMinutes(5); // within it, every file classified gets the hang at once
    internal static TimeSpan DolbyVisionWait { get; set; } = TimeSpan.FromSeconds(3);
    static Task<bool>? _dolbyVisionWaited; // a test one file already waited for: files sorted while it still runs don't wait again

    /// <summary>
    /// <see cref="DolbyVisionWorksAsync"/> for a file being sorted, waited for <see cref="DolbyVisionWait"/> at most, once per
    /// test: the window's thread sorts new downloads and the re-check's files (his 27 Dolby Vision 5 files one after
    /// another), and a driver that doesn't answer would freeze it for the test's 2 min, at every re-check. Not answered by
    /// then, the file isn't readable for now (<see cref="TimeoutException"/>): the 10-minute re-check reads it again, once
    /// the test has its answer.
    /// </summary>
    static bool DolbyVisionWorks()
    {
        var test = DolbyVisionWorksAsync();
        if (!test.IsCompleted && (test == _dolbyVisionWaited || !((IAsyncResult)test).AsyncWaitHandle.WaitOne(DolbyVisionWait)))
        {
            _dolbyVisionWaited = test;
            throw new TimeoutException("The graphics card hasn't answered its Dolby Vision test yet: read again in a moment");
        }
        return test.GetAwaiter().GetResult();
    }

    /// <summary>
    /// Whether this PC can map Dolby Vision 5 to HDR10 (libplacebo needs Vulkan): tested once, on a tiny clip. A test that
    /// hung (a driver being updated, say), or failed for the first time (a driver being installed or reset: its card gone
    /// for a moment, which looks like no Vulkan), throws a <see cref="TimeoutException"/> and is run again once it's
    /// <see cref="DolbyVisionRetry"/> old. Only a second failure means no Vulkan.
    /// </summary>
    public static Task<bool> DolbyVisionWorksAsync()
    {
        if (Tools.FFmpeg is null) return Task.FromResult(false);
        lock (DolbyVisionLock)
        {
            if (_dolbyVision is { IsFaulted: true } && DateTime.UtcNow - _dolbyVisionHung >= DolbyVisionRetry) _dolbyVision = null;
            return _dolbyVision ??= Task.Run(async () =>
            {
                // Asked while scanning, maybe on the screen's thread: no pause or wait for room on the card may hold it (it
                // takes 0.36 GB of the card for half a second, once).
                PauseGate.Current = null;
                var map = Encoders.DolbyVisionToHdr10("p010le");
                using var hung = new CancellationTokenSource(DolbyVisionLimit);
                try
                {
                    if ((await Tools.RunOnceAsync(Tools.FFmpeg!, Start(map, "-loglevel", "error", "-f", "lavfi", "-i", "testsrc2=s=256x256:d=0.3",
                        "-vf", map, "-f", "null", "-"), hung.Token, false, null)).ExitCode == 0) return true;
                }
                catch (OperationCanceledException) when (hung.IsCancellationRequested)
                {
                    lock (DolbyVisionLock) _dolbyVisionHung = DateTime.UtcNow;
                    throw new TimeoutException("The graphics card didn't answer its Dolby Vision test (its driver may be busy or updating): tried again in a moment");
                }
                catch { }
                lock (DolbyVisionLock)
                {
                    if (_dolbyVisionFailed) return false;
                    _dolbyVisionFailed = true;
                    _dolbyVisionHung = DateTime.UtcNow;
                }
                throw new TimeoutException("The graphics card failed its Dolby Vision test (its driver may be busy or updating): tried again in a moment");
            });
        }
    }

    internal static Task<bool>? _openCl; // tests set it
    static DateTime _openClAt;

    /// <summary>
    /// Whether the NVIDIA card sharpens through OpenCL (<see cref="SharpenOnCard"/>): tested once on a tiny clip, a failure
    /// tried again after 10 minutes (a driver being installed or reset). Until then the CPU sharpens.
    /// </summary>
    internal static Task<bool> OpenClWorksAsync()
    {
        if (Tools.FFmpeg is null) return Task.FromResult(false);
        lock (DolbyVisionLock)
        {
            if (_openCl is { IsCompleted: true, Result: false } && DateTime.UtcNow - _openClAt >= TimeSpan.FromMinutes(10)) _openCl = null;
            return _openCl ??= Task.Run(async () =>
            {
                PauseGate.Current = null; // half a second, once: no pause holds it
                _openClAt = DateTime.UtcNow;
                using var hung = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                try
                {
                    return (await Tools.RunOnceAsync(Tools.FFmpeg!, Start(SharpenOnCard, "-loglevel", "error", "-f", "lavfi", "-i",
                        "testsrc2=s=256x256:d=0.3", "-vf", SharpenOnCard, "-f", "null", "-"), hung.Token, false, null)).ExitCode == 0;
                }
                catch { return false; }
            });
        }
    }

    static readonly System.Collections.Concurrent.ConcurrentDictionary<(int, int, int, int), Task<bool>> SmallSame = new();

    /// <summary>
    /// Whether the card's nearest-pixel scaling (scale_cuda) picks the very pixels the CPU's (swscale's neighbor) does from
    /// <paramref name="w"/>x<paramref name="h"/> to <paramref name="cw"/>x<paramref name="ch"/>: then the check's reference side
    /// is made small on the card and only small frames come to the PC's memory (<see cref="InlineCheck.SmallOnCard"/>). Most
    /// sizes match (3840x1608 to 480x200 does), not all (3832x2068 to 480x258 doesn't): tested once per size, on a frame whose
    /// every pixel differs from its neighbours. A test that couldn't run is tried again by the next file.
    /// </summary>
    internal static async Task<bool> SmallOnCardAsync(int w, int h, int cw, int ch)
    {
        if (Tools.FFmpeg is null) return false;
        var key = (w, h, cw, ch);
        var test = SmallSame.GetOrAdd(key, _ => Task.Run(async () =>
        {
            PauseGate.Current = null; // a second, once a size: no pause holds it
            Directory.CreateDirectory(Staging.TempRoot);
            var log = Path.Combine(Staging.TempRoot, $"small-{Guid.NewGuid():N}.log");
            try
            {
                using var hung = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                var graph = $"nullsrc=s={w}x{h}:d=1:r=1,format=yuv420p10le," +
                            "geq=lum='mod(X*7+Y*131,1024)':cb='mod(X*11+Y*17,1024)':cr='mod(X*5+Y*29+1,1024)',format=p010le,split[a][b];" +
                            $"[a]hwupload,scale_cuda={cw}:{ch}:interp_algo=nearest,hwdownload,format=p010le,format=yuv420p10le[g];" +
                            $"[b]scale={cw}:{ch}:flags=neighbor,format=yuv420p10le[c];[g][c]psnr=stats_file='{FilterPath(log)}'";
                var r = await Tools.RunOnceAsync(Tools.FFmpeg!, new List<string> { "-hide_banner", "-nostdin", "-loglevel", "error",
                    "-init_hw_device", "cuda=cu", "-filter_hw_device", "cu", "-filter_complex", graph, "-f", "null", "-" }, hung.Token, false, null);
                if (r.ExitCode != 0 || !File.Exists(log)) throw new IOException(r.Tail(2));
                var lines = await File.ReadAllLinesAsync(log);
                return lines.Length > 0 && lines.All(l => l.Contains("psnr_avg:inf", StringComparison.Ordinal));
            }
            finally { try { File.Delete(log); } catch { } }
        }));
        try { return await test; }
        catch { SmallSame.TryRemove(new(key, test)); return false; }
    }

    static bool Known(string v) => v.Length > 0 && v != "unknown" && v != "reserved";

    /// <summary>Encoder options plus the colour signalling, shared by test samples and the full encode.</summary>
    /// <param name="chain">The video filters, from <see cref="EncodeChain"/>.</param>
    /// <param name="graph">The chain runs in the encode's filter graph (the check during the encode): only the encoder's options here.</param>
    List<string> VideoArgs(int q, MediaInfo m, string? chain, bool graph = false)
    {
        var a = new List<string>();
        if (chain is not null && !graph) a.AddRange(new[] { "-filter:v:0", chain });
        var c = m.AsEncoded(); // Dolby Vision 5 goes out as plain HDR10
        a.AddRange(Encoders.VideoArgs(_enc, q, _s, c));
        if (OnCard(chain)) a.AddRange(new[] { "-pix_fmt:v:0", "cuda" }); // overrides p010le: the frames are on the card already
        if (Known(c.ColorPrimaries)) a.AddRange(new[] { "-color_primaries:v:0", c.ColorPrimaries });
        if (Known(c.ColorTransfer)) a.AddRange(new[] { "-color_trc:v:0", c.ColorTransfer });
        if (Known(c.ColorSpace)) a.AddRange(new[] { "-colorspace:v:0", c.ColorSpace });
        if (Known(c.ColorRange)) a.AddRange(new[] { "-color_range:v:0", c.ColorRange });
        a.AddRange(new[] { "-fps_mode:v:0", "passthrough" });
        return a;
    }

    /// <summary>NVENC takes the decoder's frames on the card, made 10-bit there (the same values the CPU would make).</summary>
    const string OnGpu = "scale_cuda=format=p010le";

    /// <summary>The encode's frames end on the card: NVENC takes them there, and the check's copy is brought from there.</summary>
    static bool OnCard(string? chain) => chain == OnGpu;

    /// <summary>
    /// Whether frames can go from the decoder to NVENC without leaving the graphics card: no filter on the way (Dolby
    /// Vision's mapping is one) but a crop the decoder makes (<see cref="_cardCrop"/>), and plain 4:2:0 video, which the
    /// card makes 10-bit exactly as the CPU does.
    /// </summary>
    bool GpuFrames(MediaInfo m) =>
        _enc == EncoderKind.Nvenc && (_filter is null || _filter == _cardCrop?.Filter) && !m.IsDolbyVisionOnly &&
        m.PixFmt is "yuv420p" or "yuv420p10le" && m.ColorRange != "pc";

    /// <summary>
    /// The black bars' crop as the card's decoder makes it (cuvid's own crop, to the bit the CPU's: measured), when the file
    /// has bars and its codec a cuvid decoder. The crop filter on the card's frames is ignored by what follows it (the
    /// whole picture came out), and the frames brought to the CPU for it held a 4K encode beside 8 others to 257 fps in
    /// all instead of 415. -c:V: the real picture only, not a cover.
    /// </summary>
    (string Filter, string[] Args)? _cardCrop;

    static string? Cuvid(string codec) => codec switch
    {
        "hevc" or "h264" or "av1" or "vp9" or "vp8" or "vc1" or "mpeg4" => codec + "_cuvid",
        "mpeg2video" => "mpeg2_cuvid",
        "mpeg1video" => "mpeg1_cuvid",
        _ => null,
    };

    /// <summary>Input options for the card's decoder, its crop included when the frames stay there.</summary>
    IEnumerable<string> CardDecode(bool gpu, bool frames) =>
        Encoders.DecodeArgs(_enc, gpu, frames).Concat(frames && _cardCrop is { } c ? c.Args : Array.Empty<string>());

    /// <summary>
    /// An encode's video filters: none on the CPU when <paramref name="frames"/> stay on the card, else Dolby Vision 5's
    /// mapping (when <paramref name="dv"/>) and the chain.
    /// </summary>
    string? EncodeChain(bool dv, bool frames) =>
        frames ? OnGpu : Picture(dv, _filter, _filter is null && Encoders.IsHardware(_enc) ? "p010le" : "yuv420p10le"); // what the encoder takes

    /// <summary><paramref name="chain"/> on the real picture: when <paramref name="dv"/>, Dolby Vision 5 is mapped to HDR10 first.</summary>
    static string? Picture(bool dv, string? chain, string pixFmt = "yuv420p10le") =>
        dv ? Encoders.DolbyVisionToHdr10(pixFmt) + (chain is null ? "" : "," + chain) : chain;

    /// <summary>The device <paramref name="graph"/>'s filters need: libplacebo (Dolby Vision 5's mapping) Vulkan's, the
    /// sharpening on the card OpenCL's.</summary>
    internal static IEnumerable<string> Devices(string? graph) =>
        graph?.Contains("libplacebo") == true ? Encoders.VulkanFilterDevice
        : graph?.Contains("unsharp_opencl") == true ? Encoders.OpenClFilterDevice : Array.Empty<string>();

    /// <summary>The start of an ffmpeg command that runs <paramref name="graph"/>.</summary>
    static List<string> Start(string? graph, params string[] options)
    {
        var a = new List<string> { "-hide_banner", "-nostdin" };
        a.AddRange(Devices(graph));
        a.AddRange(options);
        return a;
    }

    /// <summary>Decode on the graphics card (NVENC jobs) until that fails once for this file; then the CPU decodes.</summary>
    bool _gpu;

    /// <summary>Input options: decoding on the graphics card while it works, its frames left there when <paramref name="frames"/>.</summary>
    IEnumerable<string> Hw(bool frames = false) => CardDecode(_gpu, frames);

    /// <summary>
    /// Runs ffmpeg (arguments built anew each try) decoding on the graphics card while that works for this file. When a
    /// run fails there it runs again on the CPU, which decodes everything, and so does the rest of this file.
    /// </summary>
    async Task<Tools.RunResult> DecodeAsync(Func<IEnumerable<string>> args, CancellationToken ct)
    {
        while (true)
        {
            var r = await Tools.RunAsync(Tools.FFmpeg!, args(), ct, _s.LowPriority);
            if (r.ExitCode == 0) return r;
            if (SharpenOnCpu(r, named: true)) continue;
            if (_gpu)
            {
                _log("  GPU decoding failed, the CPU decodes this file instead: " + r.Tail(2));
                _gpu = false;
                continue;
            }
            if (!SharpenOnCpu(r)) return r;
        }
    }

    /// <summary>
    /// A run that failed with the sharpening on the card: this file is sharpened on the CPU from now on. With
    /// <paramref name="named"/>, only when ffmpeg named OpenCL (then the card's decoder isn't blamed first).
    /// </summary>
    bool SharpenOnCpu(Tools.RunResult failed, bool named = false)
    {
        if (_filter?.Contains(SharpenOnCard, StringComparison.Ordinal) != true) return false;
        if (named && !failed.StdErr.Contains("opencl", StringComparison.OrdinalIgnoreCase)) return false;
        _log("  sharpening on the graphics card failed, the CPU sharpens this file instead: " + failed.Tail(2));
        _filter = _filter.Replace(SharpenOnCard, Sharpen);
        return true;
    }

    /// <summary>One output frame per input frame, so VMAF can still pair frames by number.</summary>
    const string Deinterlace = "bwdif=mode=send_frame";

    /// <summary>
    /// 5% unsharp mask on luma only (chroma sharpening just adds colour fringes). The VMAF reference gets it too,
    /// so the search measures compression loss rather than rewarding the sharper picture.
    /// </summary>
    const string Sharpen = "unsharp=luma_msize_x=5:luma_msize_y=5:luma_amount=0.05";

    /// <summary>
    /// <see cref="Sharpen"/> on an NVIDIA card (OpenCL). The CPU's integer unsharp rounds 5% of every difference down, so it
    /// takes a step off each pixel a little darker than its surroundings and adds nothing to a lighter one below 20 steps: on
    /// one of his films' 8-bit clips the mean luma fell 0.25 (91.80 to 91.55) and the encode came out 5% bigger. This one
    /// rounds (mean 91.7995), and one 1080p encode beside it took 4.9 ms of CPU a frame instead of 17.3 (395 fps, 108).
    /// </summary>
    internal const string SharpenOnCard = "format=nv12,hwupload,unsharp_opencl=lx=5:ly=5:la=0.05:cx=5:cy=5:ca=0,hwdownload,format=nv12";

    /// <summary>Deinterlace / crop / downscale / sharpen chain for the current file, or null.</summary>
    string? _filter;
    /// <summary>Picture size of the output.</summary>
    int _outW, _outH;

    /// <summary>
    /// The filter chain for the current file (also the VMAF reference's), for the verifier. Dolby Vision 5's mapping
    /// isn't in it: whatever reads such a source maps it first (<see cref="Encoders.DolbyVisionToHdr10"/>).
    /// </summary>
    public string? Filter => _filter;

    /// <summary>Dolby Vision 5 test samples still need the mapping (stream copies); lossless ones were mapped as they were cut.</summary>
    bool _dvSamples;

    sealed record Crop(int W, int H, int X, int Y);

    static readonly Regex CropLine = new(@"crop=(\d+):(\d+):(\d+):(\d+)", RegexOptions.Compiled);

    /// <summary>
    /// Finds black bars on any side by running cropdetect at 12 points through the file and keeping everything any
    /// point saw as picture. A dark scene, or a wider shot elsewhere (IMAX sequences), is never cut off.
    /// Null when there is nothing to crop.
    /// </summary>
    async Task<Crop?> DetectCropAsync(string src, MediaInfo m, CancellationToken ct)
    {
        _progress("Looking for black bars…", -1);
        const int Points = 12;
        // limit < 1 is a fraction of full scale, so it works for any source bit depth (video black is ~0.063).
        var detect = Picture(m.IsDolbyVisionOnly, (m.Interlaced ? Deinterlace + "," : "") + "cropdetect=limit=0.094:round=2:reset=0");
        int left = int.MaxValue, top = int.MaxValue, right = 0, bottom = 0;
        for (int i = 0; i < Points; i++)
        {
            double t = m.Duration * (0.05 + 0.9 * (i + 0.5) / Points);
            var r = await DecodeAsync(() => Start(detect, "-ss", Str(Math.Round(t, 3))).Concat(Hw()).Concat(new[] {
                "-i", src, "-map", $"0:{m.VideoIndex}", "-frames:v", "24", "-vf", detect!, "-f", "null", "-" }), ct);
            var found = CropLine.Matches(r.StdErr);
            if (found.Count == 0) continue;
            var g = found[^1].Groups;
            int w = int.Parse(g[1].Value), h = int.Parse(g[2].Value), x = int.Parse(g[3].Value), y = int.Parse(g[4].Value);
            if (w == 0 || h == 0) continue;
            left = Math.Min(left, x);
            top = Math.Min(top, y);
            right = Math.Max(right, x + w);
            bottom = Math.Max(bottom, y + h);
        }
        if (right == 0) return null;

        // 4:2:0 needs even offsets and sizes; round outwards so no picture is lost.
        left &= ~1;
        top &= ~1;
        right = Math.Min(m.Width, right + (right & 1));
        bottom = Math.Min(m.Height, bottom + (bottom & 1));
        int cw = (right - left) & ~1, ch = (bottom - top) & ~1;
        if (cw >= m.Width - 1 && ch >= m.Height - 1) return null;
        // Less than half the frame left means a mostly black video, not bars.
        if (cw < m.Width / 2 || ch < m.Height / 2) return null;
        return new Crop(cw, ch, left, top);
    }

    static string Str(double v) => v.ToString(CultureInfo.InvariantCulture);

    /// <summary>Output container rules: MKV unless MP4 is kept (then only text subtitles, no attachments).</summary>
    TrackRules RulesFor(bool mp4)
    {
        var r = _s.Rules;
        return new TrackRules
        {
            OriginalAudioOnly = r.OriginalAudioOnly, RemoveCommentary = r.RemoveCommentary, ShrinkLosslessAudio = r.ShrinkLosslessAudio,
            SubtitleLanguages = r.SubtitleLanguages, KeepSourcesWhileMissing = r.KeepSourcesWhileMissing,
            // With speech to check against, the workshop decides when the sources go (once every language is checked).
            KeepSources = r.KeepSourcesWhileMissing && SubTools?.Speech is not null && !mp4,
            RemoveEmbeddedJunk = r.RemoveEmbeddedJunk, Mp4 = mp4,
        };
    }

    /// <summary>
    /// The subtitle workshop decides the output's subtitle tracks (cleaned, read from pictures, translated or found
    /// online). Any trouble there never fails the file: then the tracks are copied as planned.
    /// </summary>
    async Task PrepareSubtitlesAsync(Job job, TrackPlan plan, bool mp4, string work, CancellationToken ct)
    {
        job.Subs = plan.Subtitles.Select(SubOut.From).ToList();
        (job.SubtitlesComplete, job.SubtitlesNote, job.Sidecars) = (false, null, null); // this try's own
        var test = TestSubtitles.Value;
        if ((SubTools is null && test is null) || _s.Rules.SubtitleLanguages.Count == 0 || mp4) return;
        try
        {
            var r = test?.Invoke(job, plan) ?? await new Workshop(SubTools!, _s.Rules.SubtitleLanguages, _log, _progress, _insight)
                .PrepareAsync(job, plan, Path.Combine(work, "subs"), ct);
            job.Subs = r.Tracks;
            job.SubtitlesComplete = r.Complete;
            job.SubtitlesNote = r.Note;
            // Deleted once it's recorded; never beside an original that stays as it is (a copy in an output folder).
            if (r.Sidecars.Count > 0 && _s.Handling != OriginalHandling.WriteToOutputFolder) job.Sidecars = r.Sidecars.ToList();
            plan.MissingSubtitles.Clear();
            plan.MissingSubtitles.AddRange(r.Missing);
            // Fonts are needed only while a styled (ASS) track is kept.
            var m = job.Media!;
            bool styled = r.Tracks.Any(t => t.File?.EndsWith(".ass", StringComparison.OrdinalIgnoreCase) == true ||
                                            (t.SourceIndex is int i && m.Subtitles.First(x => x.Index == i).IsStyled));
            if (!styled) plan.Attachments.Clear();
            else if (plan.Attachments.Count == 0) plan.Attachments.AddRange(m.Attachments.Where(a => a.IsFont).Select(a => a.Index));
        }
        catch (Exception ex) when (!ct.IsCancellationRequested) // a web lookup's own time limit too: not a stop
        {
            _log("  subtitles: kept as they are (" + ex.Message + ")");
            job.SubtitlesNote = ex.Message;
        }
    }

    /// <summary>Tests: the subtitle workshop's result for a job (the subtitle files it used, whether it's complete), in
    /// this async flow only.</summary>
    internal static readonly AsyncLocal<Func<Job, TrackPlan, SubtitleResult>?> TestSubtitles = new();

    /// <summary>Where swap journals are written (null: no journal, e.g. in tests that call this directly).</summary>
    public string? JournalFolder { get; set; }

    /// <summary>Tests: the kept video's check fails with this message (an odd stream's, or a drive's).</summary>
    internal string? FailKeptVideo { get; init; }
    /// <summary>Free bytes in a folder (tests: a full disk).</summary>
    internal Func<string, long?> FreeSpace { get; init; } = Tools.FreeSpace;

    /// <summary>Per share or disk, the room held for the running jobs' new files: the engine's, one for all its jobs.</summary>
    internal Dictionary<string, long> RoomHeld { get; init; } = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>Tests: the whole-file check of try n fails with this (the target missed, damage the AI saw).</summary>
    internal Func<int, Exception?>? FailCheck { get; init; }
    /// <summary>The AI saw major damage in the job's new file: the engine keeps that in the history at once.</summary>
    internal Action<Job>? SawDamage { get; init; }
    /// <summary>"Use the built-in AI" as it is now: the engine's own setting (this job's copy never sees him change it).</summary>
    internal Func<bool>? AiOn { get; init; }
    /// <summary>Between asks while the AI can't look at a file it saw damage in before (a wake failed, say; tests: shorter).</summary>
    internal static TimeSpan LookWait { get; set; } = TimeSpan.FromMinutes(5);
    /// <summary>What a job's start asks on its share beyond what all the running jobs hold (see <see cref="HoldRoom"/>).</summary>
    internal const long RoomMargin = 1L << 30;

    /// <summary>
    /// Room in <paramref name="folder"/> for a new file of up to <paramref name="size"/> (nothing bigger than the original goes
    /// in; a kept video with new subtitles, a little more), checked before the copy and the hours of work, and held until the
    /// job ends: jobs checked together would count the same free space, and the last copy back would find the share full.
    /// None: <see cref="NoRoomException"/>, the engine queues it again once there is.
    /// </summary>
    IDisposable HoldRoom(Job job, string folder, long size)
    {
        var root = Path.GetPathRoot(folder) ?? folder;
        long bytes = (long)(size * 1.1), free = FreeSpace(folder) ?? long.MaxValue;
        lock (RoomHeld)
        {
            long held = RoomHeld.GetValueOrDefault(root);
            if (free - held < bytes + RoomMargin) throw new NoRoomException(folder, bytes + RoomMargin);
            RoomHeld[root] = held + bytes;
            job.Booked = null; // held now: counted here, no longer as booked (Engine.SweepAsync reads both under this lock)
        }
        return new Held(() => { lock (RoomHeld) RoomHeld[root] -= bytes; });
    }

    sealed class Held(Action release) : IDisposable
    {
        int _done;
        public void Dispose() { if (Interlocked.Exchange(ref _done, 1) == 0) release(); }
    }

    /// <summary>
    /// A copy back cut off by a full share (another program filled it meanwhile): its wait for room, no strike. Not while
    /// the folder has the room, its own cut-off part counted: a network drop, or an Unraid disk full under a share with
    /// room on its other disks, stays the drive's fault (tried again in place). It waits for what its start asks again
    /// (<paramref name="original"/>: the job is done again from the start), not for its new file's size.
    /// </summary>
    NoRoomException? Full(string folder, string cutOff, long size, long original)
    {
        long part = File.Exists(cutOff) ? new FileInfo(cutOff).Length : 0;
        return FreeSpace(folder) is long free && free + part < size + RoomMargin ? new NoRoomException(folder, (long)(original * 1.1) + RoomMargin) : null;
    }

    /// <summary>Between tries of copying a new file back to a NAS that dropped (tests: shorter).</summary>
    internal static TimeSpan CopyBackWait { get; set; } = TimeSpan.FromMinutes(5);
    static readonly TimeSpan CopyBackAwayMax = TimeSpan.FromHours(24);

    public async Task ProcessAsync(Job job, CancellationToken ct)
    {
        VramGate.Picture = job.Media is { } pic ? (long)pic.Width * pic.Height : 0; // what its tools take on the card
        AiHost.Waiting = text => _progress(text, -1); // its subtitles wait for the AI to wake
        if (job.SubtitlesOnly)
        {
            await SubtitlesOnlyAsync(job, ct);
            return;
        }
        var m = job.Media!;
        job.QualityName = Encoders.QualityName(_enc);
        _gpu = _s.GpuDecode && _enc == EncoderKind.Nvenc && !job.Tweaks.NoGpuDecode;
        _folder = Path.GetDirectoryName(job.Path) ?? "";
        _inlineTests = true;
        // The file as it is now must be the file that was read; at the swap it must still be.
        var stamp = FileStamp.Of(job.Path);
        if (stamp.Length != m.Size) throw new FileChangedException("The file changed since it was read: it will be read again");

        var ext = Path.GetExtension(job.Path).ToLowerInvariant();
        bool mp4 = ext is ".mp4" or ".m4v" && _s.KeepMp4;
        var outExt = mp4 ? ext : ".mkv";
        if (_s.Handling == OriginalHandling.WriteToOutputFolder && _s.OutputFolder.Length == 0)
            throw new InvalidOperationException("Choose an output folder");
        if (_s.Handling == OriginalHandling.MoveToBackup && _s.BackupFolder.Length == 0)
            throw new InvalidOperationException("Choose a backup folder");
        var finalPath = _s.Handling == OriginalHandling.WriteToOutputFolder
            ? Path.ChangeExtension(Mirror(_s.OutputFolder, job), outExt)
            : Path.ChangeExtension(job.Path, outExt);
        if (!finalPath.Equals(job.Path, StringComparison.OrdinalIgnoreCase) && File.Exists(finalPath))
            throw new InvalidOperationException($"{Path.GetFileName(finalPath)} already exists");

        var outDir = Path.GetDirectoryName(finalPath)!;
        Directory.CreateDirectory(outDir);
        var tempOut = job.TempPath = Tools.TempFor(finalPath);
        job.SwappedIn = null;
        job.KeepVideo = false; // decided again by this try's search
        job.Downscaled = job.Crop = null; // and by its crop and fake-4K checks (an AI fix may skip them)
        (job.Quality, job.Vmaf, job.FullVmaf) = (null, null, null); // a try that fails before its own would record the last one's
        using var room = HoldRoom(job, outDir, m.Size);
        // On a network share: its copy, the new file and the samples on a local disk, room for a new file as big as the original.
        var local = Staging.Always || Staging.IsRemote(job.Path)
            ? await Staging.ReserveAsync(2 * m.Size + (4L << 30), () => _progress("Waiting for room on a local disk…", -1), ct) : null;
        var work = local is not null ? Path.Combine(local.Dir, "work") : Path.Combine(Staging.TempRoot, Guid.NewGuid().ToString("N"));
        var newFile = local is not null ? Path.Combine(local.Dir, "new.any2hevc-tmp" + outExt) : tempOut;

        var dv = m.IsDolbyVisionOnly ? " Dolby Vision 5 -> HDR10" : m.DolbyVision ? $" DV{(m.DvProfile > 0 ? " p" + m.DvProfile : "")}" : "";
        _log($"{Path.GetFileName(job.Path)}: {m.VideoCodec} {m.Resolution}{(m.IsHdr ? (m.IsHlg ? " HLG" : " HDR10") : "")}{dv}, " +
             $"{Tools.Size(m.Size)}, {TimeSpan.FromSeconds(m.Duration):h\\:mm\\:ss}, {Encoders.DisplayName(_enc)}");
        try
        {
            Directory.CreateDirectory(work);
            if (local is not null)
            {
                var copy = Path.Combine(local.Dir, "original.any2hevc-tmp" + ext);
                await Staging.CopyAsync(job.Path, copy, readBack: false, "Copying it to a local disk", _progress, ct);
                stamp.Check(job.Path); // the copy is of the file the job started with
                job.LocalCopy = copy;
                _log($"  copied to {local.Root} to work on");
            }
            // The original's OpenSubtitles hash, for its lookups now and the sweep's later (the new file's never matches). One
            // of our own encodes keeps the hash its record has.
            if (!m.EncodedByUs)
                try { job.OsHash = OpenSubtitles.Hash(job.Source); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            var plan = job.Plan = TrackPlanner.Plan(m, job.OriginalLanguage, RulesFor(mp4));
            foreach (var note in plan.Notes) _log("  " + note);
            _insight(Describe(plan, m));
            await PrepareSubtitlesAsync(job, plan, mp4, work, ct);
            if (m.IsHdr) _insight((m.IsHlg ? "HLG" : "HDR10") + " kept" + (m.DolbyVision ? " (Dolby Vision's HDR10 layer)" : "") + " · " + Describe(plan, m));
            else if (m.IsDolbyVisionOnly) _insight("Dolby Vision 5 -> HDR10 · " + Describe(plan, m));
            if (plan.MissingSubtitles.Count > 0)
                _log($"  no {string.Join(" / ", plan.MissingSubtitles.Select(Languages.Name))} subtitles yet");

            // Deinterlace before cropping so the fields stay intact, downscale fake 4K after cropping, sharpen last.
            // The same chain is applied to the test encodes, the VMAF reference and the full encode.
            var filters = new List<string>();
            if (m.Interlaced) filters.Add(Deinterlace);
            (_outW, _outH) = (m.Width, m.Height);
            _cardCrop = null;
            if (_s.CropBlackBars && !job.Tweaks.NoCrop && await DetectCropAsync(job.Source, m, ct) is { } crop)
            {
                job.Crop = $"{crop.W}x{crop.H}";
                filters.Add($"crop={crop.W}:{crop.H}:{crop.X}:{crop.Y}");
                // Not with HDR10's static metadata: cuvid hands on none from the picture (only what the container carries), so
                // NVENC wrote none and the check refused the file (11 of his 4K films on e844f25). The CPU's crop keeps it.
                if (Cuvid(m.VideoCodec) is { } dec && !m.HasMasteringDisplay && !m.HasContentLight)
                    _cardCrop = (filters[^1], new[] { "-c:V", dec, "-crop", $"{crop.Y}x{m.Height - crop.Y - crop.H}x{crop.X}x{m.Width - crop.X - crop.W}" });
                (_outW, _outH) = (crop.W, crop.H);
                _log($"  black bars: cropping {m.Resolution} to {job.Crop} (left {crop.X}, top {crop.Y})");
            }
            _filter = filters.Count > 0 ? string.Join(",", filters) : null;

            var samples = await MakeSamplesAsync(job.Source, m, work, ct);

            await TuneAsync(job, m, samples.Path, work, ct);

            if (_s.FixFake4K && !job.Tweaks.NoFake4K && _outW >= 3200 && await IsFakeUhdAsync(samples, work, ct) is { } fit)
            {
                int w = 1920, h = (int)Math.Round(_outH * 1920.0 / _outW / 2) * 2;
                filters.Add($"scale={w}:{h}:flags=lanczos");
                job.Downscaled = $"{w}x{h}";
                _log($"  fake 4K (an exact {fit.Width}-wide {fit.Kernel} upscale: {fit.Dip:0.00} of the next width's leftover): storing at {job.Downscaled}");
                _insight($"This \"4K\" is upscaled from {fit.Width} wide: stored at {job.Downscaled}, nothing visible lost");
                (_outW, _outH) = (w, h);
            }
            // Only 8-bit pictures: on 10-bit ones (all HDR and 4K, Dolby Vision 5's mapping) ffmpeg 8.1's unsharp shifts by
            // 24 bits instead of 16, so it never sharpens: it only took one step off half the pixels, for ~55 ms of CPU a
            // 4K frame (measured: -1 on 49% of the pixels, nothing else).
            if (_s.Sharpen && m.BitDepth <= 8 && !m.IsDolbyVisionOnly)
            {
                // On the card for plain 4:2:0 (yuvj's full range would be squeezed on its way to nv12).
                bool card = _enc == EncoderKind.Nvenc && m.PixFmt == "yuv420p" && m.ColorRange != "pc" && await OpenClWorksAsync();
                filters.Add(card ? SharpenOnCard : Sharpen);
                _log(card ? "  sharpening 5% on the graphics card" : "  sharpening 5%");
            }
            _filter = filters.Count > 0 ? string.Join(",", filters) : null;

            // The full file is predicted from the samples: source video bytes/s vs HEVC bytes/s, other streams
            // as kept. The search may not pick a setting whose video would outgrow the source's: the samples' own bytes.
            double origVideo = samples.Bytes > 0 ? samples.Bytes / samples.Seconds * m.Duration
                : m.VideoBitrate > 0 ? m.VideoBitrate / 8.0 * m.Duration : m.Size * 0.9;
            origVideo = Math.Min(origVideo, m.Size);
            double maxBytes = MaxTestBytes(samples.Bytes, samples.Seconds, origVideo, m.Duration);
            // Already HEVC 10-bit, and the target quality would take more room than the original's video: kept no bigger,
            // a re-encode could only lose picture. The video goes in as it is; the tracks still follow the rules. (Not when
            // the target is out of reach at any size: a grainy remux still shrinks a lot just below it.)
            bool keepable = await CanKeepVideoAsync(m, job, mp4, ct);
            var tried = new Dictionary<int, Trial>();
            var best = await SearchAsync(m, samples, work, maxBytes, keepable, tried, ct);
            job.KeepVideo = best.Capped && keepable;
            double Predicted(Trial t) => m.Size - origVideo + t.Bytes / samples.Seconds * m.Duration;
            void Chose(Trial t)
            {
                job.Quality = t.Q;
                job.Vmaf = t.Vmaf;
                if (!t.Capped) LastChosen[_folder] = LastChosen[""] = t.Q;
                double change = Predicted(t) / m.Size - 1;
                _insight($"Smallest setting that still looks like the original: {job.QualityName} {t.Q}, about {Math.Max(0, -change):P0} smaller");
                _log($"  chose {job.QualityName} {t.Q} (VMAF {t.Vmaf:0.0}" + (t.Dark is double bd ? $", dark scenes {bd:0.0}" : "") + $"), predicted {Tools.Size((long)Predicted(t))} " +
                     (change <= 0 ? $"= {-change:P0} smaller" : $"= {change:P0} larger"));
            }
            if (job.KeepVideo)
            {
                _insight($"Already HEVC 10-bit, and VMAF {_s.TargetVmaf:0.#} would make it bigger: its video is kept as it is, only the tracks change");
                _log($"  already HEVC 10-bit, and VMAF {_s.TargetVmaf:0.#} would make it bigger: the video is kept as it is, only the tracks change");
            }
            else Chose(best);

            // A copy that fails its check (an odd stream) is re-encoded instead, as before (the best setting no bigger, if any).
            if (job.KeepVideo && !await KeepVideoAsync(job, newFile, ct))
            {
                job.KeepVideo = keepable = false;
                Chose(best = await SearchAsync(m, samples, work, maxBytes, false, tried, ct));
            }
            // Copied as it is, bars and all; nothing of an earlier try's encode (the AI's retry reuses the job) is its own.
            if (job.KeepVideo) (job.Crop, job.Quality, job.Vmaf, job.FullVmaf) = (null, null, null, null);
            // A re-encode bigger than the original is never swapped in (The Creator in his run: 38% bigger, and it replaced
            // the original). A video that can be kept goes in as it is instead, its tracks still done; else the file stays as it is.
            async Task<bool> KeptInsteadAsync(string why)
            {
                File.Delete(newFile);
                if (!keepable) return false;
                _log($"  {why}: the video is kept as it is, only the tracks change");
                job.KeepVideo = true;
                if (!await KeepVideoAsync(job, newFile, ct)) return job.KeepVideo = keepable = false;
                (job.Crop, job.Quality, job.Vmaf, job.FullVmaf) = (null, null, null, null);
                return true;
            }
            // Encode and check; if the whole file falls short of the samples' promise, once more at higher quality.
            int q = best.Q;
            var during = Inline(m, work);
            if (during is not null && GpuFrames(m)) during = during with { SmallOnCard = await SmallOnCardAsync(_outW, _outH, during.W, during.H) };
            for (int attempt = 1; !job.KeepVideo; attempt++)
            {
                bool inline = await EncodeAsync(job, q, mp4, newFile, during, ct);
                // The samples promised a smaller file, the whole file isn't (they skip its first and last 5%, and are under 1%
                // of a film): no hours of checks for a file that can't go in.
                long size = new FileInfo(newFile).Length;
                if (size > m.Size)
                {
                    var bigger = $"the new file came out {size / (double)m.Size - 1:P0} bigger than the original";
                    if (await KeptInsteadAsync(bigger)) break;
                    throw new InvalidOperationException($"The new file came out {size / (double)m.Size - 1:P0} bigger than the original: kept as it is");
                }
                try
                {
                    if (FailCheck?.Invoke(attempt) is { } fail) throw fail;
                    var verdict = await new Verifier(_s, _enc, _log, _progress).VerifyAsync(job, newFile, _filter, _outW, _outH, ct, inline: inline ? during : null);
                    job.FullVmaf = verdict.FullVmaf;
                    job.NewMedia = verdict.Output;
                    await LookAsync(job, newFile, verdict, work, ct);
                    _insight(verdict.FullVmaf is double fv ? $"Checked every frame against the original: VMAF {fv:0.0}, no damage" : "Checked: every frame decodes cleanly");
                    break;
                }
                catch (Exception qe) when (qe is QualityCheckException or VisualCheckException && attempt == 1 && q > Encoders.Range(_enc).Min)
                {
                    // Only if that file would still be smaller than the original: this one plus its video's growth in the samples.
                    // Capped at its source's size, a file has no room left, unless the rules shrink its tracks (a dub, lossless audio).
                    int better = Math.Max(Encoders.Range(_enc).Min, q - 3);
                    var test = await TestAsync(m, samples, work, tried, better, ct);
                    if (size + (test.Bytes - tried[q].Bytes) / samples.Seconds * m.Duration > m.Size)
                    {
                        var why = $"{qe.Message}, and {job.QualityName} {better} would make it bigger than the original";
                        if (await KeptInsteadAsync(why)) break;
                        // Visible damage may be the card's decoding: the AI's advice can still try it another way.
                        Exception kept = qe is QualityCheckException check ? new QualityCheckException(why + ": kept as it is", check.Vmaf) : new VisualCheckException(why);
                        throw kept;
                    }
                    _log($"  {qe.Message}: encoding again at {job.QualityName} {better}");
                    q = better;
                    (job.Quality, job.Vmaf, job.FullVmaf) = (q, test.Vmaf, null); // its own, from its own check on
                    File.Delete(newFile);
                }
                // No better try left (the second, or already the encoder's best setting): a video that can be kept goes in as it is.
                catch (Exception qe) when (qe is QualityCheckException or VisualCheckException && keepable)
                {
                    if (await KeptInsteadAsync(qe.Message)) break;
                    throw;
                }
                // The AI saw damage in an earlier try and can't look at this one: a video that can be kept needs no look.
                catch (NoLookException) when (keepable)
                {
                    if (await KeptInsteadAsync("the AI can't look at this try (it saw damage in an earlier one)")) break;
                    throw;
                }
            }

            // Kept even when it saved little or nothing: every file ends up in the same format (its video kept, new
            // subtitles may add a little).
            long newSize = new FileInfo(newFile).Length;
            double savings = 1 - newSize / (double)m.Size;

            var away = TimeSpan.Zero;
            for (int tries = 1; newFile != tempOut;)
                try
                {
                    await Staging.CopyAsync(newFile, tempOut, readBack: true, "Copying the new file back", _progress, ct);
                    break;
                }
                catch (NetworkCopyException) when (Full(outDir, tempOut, newSize, m.Size) is { } full) { throw full; }
                // The checked new file is still on the local disk: only its copy is done again, once the NAS answers. Not
                // when the NAS answers and the original is gone (removed or renamed meanwhile). Tries count only while it
                // answers: switched off for a while (an Unraid restart), it is waited for, up to a day.
                catch (NetworkCopyException e) when (Directory.Exists(job.Root) is var up && (up ? tries < 6 && File.Exists(job.Path) : away < CopyBackAwayMax))
                {
                    if (up) tries++; else away += CopyBackWait;
                    _log($"  {e.Message}: trying again in {CopyBackWait.TotalMinutes:0.#} min");
                    _progress("Waiting for the NAS to take the new file…", -1);
                    await Task.Delay(CopyBackWait, ct);
                    try { File.Delete(tempOut); } catch { } // the cut-off part: the copy never overwrites
                }
            ct.ThrowIfCancellationRequested();
            FlushToDisk(tempOut);
            if (_s.Handling != OriginalHandling.WriteToOutputFolder) await WaitUntilClosedAsync(job.Path, ct);
            stamp.Check(job.Path);
            // Output-folder mode records the untouched source instead.
            if (_s.Handling != OriginalHandling.WriteToOutputFolder)
            {
                job.SwappedIn = FileStamp.Of(tempOut);
                SidecarJournal.Write(job, JournalFolder, finalPath, finalPath.Equals(job.Path, StringComparison.OrdinalIgnoreCase) ? stamp : default, job.SwappedIn.Value);
            }
            try { await Task.Run(() => SwapIn(job, tempOut, finalPath, m.Size, newSize), CancellationToken.None); }
            catch { SidecarJournal.Drop(job); throw; } // its subtitle files stay
            job.NewSize = newSize;
            job.NewPath = _s.Handling == OriginalHandling.WriteToOutputFolder ? job.Path : finalPath;
            job.State = JobState.Done;
            job.Outcome = Outcome.Done;
            job.Status = job.KeepVideo ? $"Tracks done, video kept as it was (saved {Math.Max(0, savings):P0})" : $"Saved {savings:P0}";
            _log($"  done: {Tools.Size(m.Size)} -> {Tools.Size(newSize)} " +
                 (savings >= 0 ? $"({savings:P0} smaller)" : $"({-savings:P0} larger)"));
        }
        finally
        {
            job.LocalCopy = null;
            try { Directory.Delete(work, recursive: true); } catch { }
            try { if (File.Exists(tempOut)) File.Delete(tempOut); } catch { }
            local?.Dispose();
        }
    }

    /// <summary>
    /// A file converted earlier whose subtitles are now completed (the AI wasn't ready then, or a translation wasn't
    /// trusted yet): everything is copied, only the subtitle tracks change. Checked like any other file, then swapped in.
    /// </summary>
    async Task SubtitlesOnlyAsync(Job job, CancellationToken ct)
    {
        var m = job.Media!;
        var stamp = FileStamp.Of(job.Path);
        if (stamp.Length != m.Size) throw new FileChangedException("The file changed since it was read: it will be read again");
        var tempOut = job.TempPath = Tools.TempFor(job.Path);
        job.SwappedIn = null;
        using var room = HoldRoom(job, Path.GetDirectoryName(tempOut)!, m.Size);
        // On a network share it's worked on from a local copy, as a conversion is: its subtitles are read out, ffmpeg reads
        // it twice when the kept tracks get a reader of their own, and the check reads both files again.
        var local = Staging.Always || Staging.IsRemote(job.Path)
            ? await Staging.ReserveAsync(2 * m.Size + (4L << 30), () => _progress("Waiting for room on a local disk…", -1), ct) : null;
        var work = local is not null ? Path.Combine(local.Dir, "work") : Path.Combine(Staging.TempRoot, Guid.NewGuid().ToString("N"));
        var newFile = local is not null ? Path.Combine(local.Dir, "new.any2hevc-tmp" + Path.GetExtension(tempOut)) : tempOut;
        _log($"{Path.GetFileName(job.Path)}: {(job.SubtitlesLate ? "putting its subtitles back in place" : "completing subtitles")}");
        try
        {
            Directory.CreateDirectory(work);
            if (local is not null)
            {
                var copy = Path.Combine(local.Dir, "original.any2hevc-tmp" + Path.GetExtension(job.Path).ToLowerInvariant());
                await Staging.CopyAsync(job.Path, copy, readBack: false, "Copying it to a local disk", _progress, ct);
                stamp.Check(job.Path); // the copy is of the file the job started with
                job.LocalCopy = copy;
                _log($"  copied to {local.Root} to work on");
            }
            var rules = RulesFor(false);
            // Dubs go now if the original language is known by now (it wasn't at the conversion); nothing is re-encoded.
            var plan = job.Plan = TrackPlanner.Plan(m, job.OriginalLanguage, new TrackRules
            {
                OriginalAudioOnly = rules.OriginalAudioOnly, RemoveCommentary = false, ShrinkLosslessAudio = false, SubtitleLanguages = rules.SubtitleLanguages,
                KeepSourcesWhileMissing = true, KeepSources = SubTools?.Speech is not null, RemoveEmbeddedJunk = rules.RemoveEmbeddedJunk,
            });
            foreach (var note in plan.Notes) _log("  " + note);
            await PrepareSubtitlesAsync(job, plan, false, work, ct);
            int dubs = m.Audio.Count - plan.Audio.Count;
            // Every language there, but not all of it checked: why (the needs-you line says it too).
            bool unfinished = plan.MissingSubtitles.Count > 0 || !job.SubtitlesComplete && job.SubtitlesNote is not null;
            string subsDone = plan.MissingSubtitles.Count > 0 ? $"still no {string.Join(" / ", plan.MissingSubtitles.Select(Languages.Name))} subtitles"
                : unfinished ? job.SubtitlesNote! : "subtitles complete";
            // Nothing in the file would change (every track copied as it is, under its own title): no remux and no copy back.
            // The subtitle files it judged go once it's recorded, as after a swap. An MP4's titles aren't rewritten here (its
            // text tracks can't be remuxed into it as SRT).
            bool mp4 = Path.GetExtension(job.Path).ToLowerInvariant() is ".mp4" or ".m4v";
            if (!job.SubtitlesLate && dubs == 0 && job.Subs!.Count == m.Subtitles.Count &&
                job.Subs!.All(x => x.SourceIndex is int i && Math.Abs(x.Offset) < 0.0005 && (mp4 || m.Subtitles.FirstOrDefault(t => t.Index == i)?.Title == x.Title)))
            {
                job.SwappedIn = stamp; // recorded as the file it judged: one replaced meanwhile isn't taken as checked
                SidecarJournal.Write(job, JournalFolder, job.Path, stamp, stamp);
                job.State = JobState.Done;
                job.Outcome = Outcome.Done;
                job.NewPath = job.Path;
                job.NewSize = m.Size;
                job.Status = char.ToUpper(subsDone[0]) + subsDone[1..];
                return;
            }
            (_outW, _outH) = (m.Width, m.Height);
            _progress("Adding the subtitles…", -1);
            var r = await Tools.RunAsync(Tools.FFmpeg!, EncodeArgs(job, 0, false, newFile, false), ct, _s.LowPriority);
            if (r.ExitCode != 0) throw new InvalidOperationException("Adding subtitles failed: " + r.Tail());
            var verdict = await new Verifier(_s, _enc, _log, _progress).VerifyAsync(job, newFile, null, m.Width, m.Height, ct, remuxOnly: true);
            job.NewMedia = verdict.Output;
            // Cut off, it's done again another time (subtitle work is retried): only the copy would be redone, at most a remux.
            if (newFile != tempOut)
                try { await Staging.CopyAsync(newFile, tempOut, readBack: true, "Copying the new file back", _progress, ct); }
                catch (NetworkCopyException) when (Full(Path.GetDirectoryName(tempOut)!, tempOut, new FileInfo(newFile).Length, m.Size) is { } full) { throw full; }
            ct.ThrowIfCancellationRequested();
            FlushToDisk(tempOut);
            await WaitUntilClosedAsync(job.Path, ct);
            stamp.Check(job.Path);
            job.SwappedIn = FileStamp.Of(tempOut);
            SidecarJournal.Write(job, JournalFolder, job.Path, stamp, job.SwappedIn.Value);
            try { File.Move(tempOut, job.Path, overwrite: true); } // one atomic replace
            catch { SidecarJournal.Drop(job); throw; } // nothing moved: its subtitle files stay
            job.NewSize = job.SwappedIn.Value.Length; // a rename keeps it: nothing may fail between the move and the record
            job.NewPath = job.Path;
            job.State = JobState.Done;
            job.Outcome = Outcome.Done;
            job.Status = dubs > 0 ? $"{dubs} dubbed audio track(s) removed; {subsDone}"
                : job.SubtitlesLate ? "Subtitles put back in place" + (unfinished ? $" ({subsDone})" : "")
                : unfinished ? $"Subtitles improved ({subsDone})" : "Subtitles complete";
            _log("  " + job.Status);
        }
        finally
        {
            job.LocalCopy = null;
            try { Directory.Delete(work, recursive: true); } catch { }
            try { if (File.Exists(tempOut)) File.Delete(tempOut); } catch { }
            local?.Dispose();
        }
    }

    /// <summary>The job's path re-rooted under <paramref name="folder"/>, keeping the library folder's name.</summary>
    static string Mirror(string folder, Job job) =>
        Path.Combine(folder, Path.GetFileName(Path.TrimEndingDirectorySeparator(job.Root)), Path.GetRelativePath(job.Root, job.Path));

    /// <summary>The hidden folder, inside each library folder, where the safety net keeps originals.</summary>
    public const string SafetyFolderName = ".any2hevc-safety";

    public static string SafetyPathFor(Job job) =>
        Path.Combine(job.Root, SafetyFolderName, Path.GetRelativePath(job.Root, job.Path));

    /// <summary>How long a swap waits for another program to close the original.</summary>
    public static TimeSpan OpenWaitLimit { get; set; } = TimeSpan.FromHours(4);

    /// <summary>
    /// Windows can't replace or move a file another program has open (someone is watching it): waits until it's
    /// closed, for at most <see cref="OpenWaitLimit"/>.
    /// </summary>
    async Task WaitUntilClosedAsync(string path, CancellationToken ct)
    {
        // shortcut: a player opening it between this check and the move still fails the swap; retry the move itself if that shows up
        var until = DateTime.UtcNow + OpenWaitLimit;
        while (IsOpen(path))
        {
            if (DateTime.UtcNow > until)
                throw new FileChangedException("The original stayed open in another program (being watched?): nothing was changed, it will be converted again", inUse: true);
            _progress("Waiting until the original is closed (being watched?)…", -1);
            await Task.Delay(TimeSpan.FromSeconds(5), ct);
        }
    }

    /// <summary>The new file's data on disk before it takes the original's place: after a power cut, NTFS can have the rename but not the data.</summary>
    static void FlushToDisk(string path)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
        fs.Flush(flushToDisk: true);
    }

    static bool IsOpen(string path)
    {
        try
        {
            using var _ = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None);
            return false;
        }
        catch (IOException) { return File.Exists(path); } // a sharing violation; a missing file isn't open
        catch (UnauthorizedAccessException) { return false; } // e.g. being deleted: the stamp check tells
    }

    /// <summary>
    /// Puts the checked new file in place of the original. Whenever the original is moved or deleted, a journal is
    /// written first, so an interruption at any point is undone or finished at the next start (see SwapJournal).
    /// The new file never overwrites anything but the original itself.
    /// </summary>
    internal void SwapIn(Job job, string tempOut, string finalPath, long originalSize, long newSize)
    {
        bool same = finalPath.Equals(job.Path, StringComparison.OrdinalIgnoreCase);
        if (!same && File.Exists(finalPath)) throw new IOException($"{Path.GetFileName(finalPath)} appeared while converting: nothing was changed");
        string? Journal(string mode, string? aside) =>
            JournalFolder is null ? null : new SwapJournal(mode, job.Root, job.Path, tempOut, finalPath, aside, originalSize, newSize, DateTime.UtcNow).Write(JournalFolder);
        void FirstMove(string from, string to, string? journal)
        {
            try { File.Move(from, to); }
            catch { if (File.Exists(from)) SwapJournal.Delete(journal); throw; } // nothing moved: no swap is left to finish later
        }
        // Windows won't replace or delete a read-only file (Linux would): the original is being replaced anyway.
        // GetAttributes throws if it's gone (FileInfo would read -1, "read-only", and write that back as Hidden|System).
        var attrs = File.GetAttributes(job.Path);
        if (_s.Handling != OriginalHandling.WriteToOutputFolder && attrs.HasFlag(FileAttributes.ReadOnly))
            File.SetAttributes(job.Path, attrs & ~FileAttributes.ReadOnly);

        switch (_s.Handling)
        {
            case OriginalHandling.WriteToOutputFolder:
                File.Move(tempOut, finalPath); // the original isn't touched
                break;
            case OriginalHandling.MoveToBackup:
            {
                var backup = Mirror(_s.BackupFolder, job);
                Directory.CreateDirectory(Path.GetDirectoryName(backup)!);
                for (int i = 2; File.Exists(backup); i++)
                    backup = Path.Combine(Path.GetDirectoryName(Mirror(_s.BackupFolder, job))!,
                        $"{Path.GetFileNameWithoutExtension(job.Path)} ({i}){Path.GetExtension(job.Path)}");
                _progress("Moving original to backup…", -1);
                var journal = Journal(SwapJournal.Backup, backup);
                FirstMove(job.Path, backup, journal);
                try
                {
                    File.Move(tempOut, finalPath);
                }
                catch
                {
                    File.Move(backup, job.Path); // put the original back: the library is as before
                    SwapJournal.Delete(journal);
                    throw;
                }
                job.BackupPath = backup;
                job.JournalPath = journal;
                break;
            }
            case OriginalHandling.Delete when job.UseSafetyNet:
            {
                // Same volume as the library file, so the move is a rename. Players and Sonarr/Radarr skip dot-folders.
                var safety = SafetyPathFor(job);
                Directory.CreateDirectory(Path.GetDirectoryName(safety)!);
                var ignore = Path.Combine(job.Root, SafetyFolderName, ".plexignore");
                if (!File.Exists(ignore)) File.WriteAllText(ignore, "*\n");
                for (int i = 2; File.Exists(safety); i++)
                    safety = Path.Combine(Path.GetDirectoryName(SafetyPathFor(job))!,
                        $"{Path.GetFileNameWithoutExtension(job.Path)} ({i}){Path.GetExtension(job.Path)}");
                var journal = Journal(SwapJournal.Safety, safety);
                FirstMove(job.Path, safety, journal);
                try
                {
                    File.Move(tempOut, finalPath);
                }
                catch
                {
                    File.Move(safety, job.Path); // put the original back: the library is as before
                    SwapJournal.Delete(journal);
                    throw;
                }
                job.SafetyPath = safety;
                job.JournalPath = journal;
                break;
            }
            case OriginalHandling.Delete when same:
                File.Move(tempOut, finalPath, overwrite: true); // one atomic replace of the original
                break;
            case OriginalHandling.Delete:
            {
                // New extension: the new file in place first, then the original goes.
                var journal = Journal(SwapJournal.Replace, null);
                FirstMove(tempOut, finalPath, journal);
                try
                {
                    File.Delete(job.Path);
                }
                catch (Exception ex)
                {
                    // In use (a player has it open?): the new file is in place; the journal removes the original later.
                    _log($"  the original is in use and couldn't be removed yet ({ex.Message}): it will be at the next start");
                    if (journal is not null) { job.JournalPath = null; break; }
                    throw;
                }
                job.JournalPath = journal;
                break;
            }
        }
    }

    // ---------- fake 4K ----------

    /// <summary>The fit when the samples are provably an upscale (see <see cref="FakeUhd"/>), else null: real 4K, or
    /// it can't be told, and either way it stays 4K.</summary>
    async Task<FakeUhd.Fit?> IsFakeUhdAsync(Samples samples, string work, CancellationToken ct)
    {
        _progress("Checking for fake 4K…", -1);
        // Luma of 8 frames spread over all the samples (one upscaled scene can't decide); every 8th row is plenty.
        var chain = Picture(_dvSamples, (_filter is null ? "" : _filter + ",") + $"fps={Str(8 / samples.Seconds)},format=gray16le");
        var raw = Path.Combine(work, "fake4k.raw");
        var r = await DecodeAsync(() => Start(chain).Concat(Hw()).Concat(new[] { "-i", samples.Path, "-vf", chain!,
            "-frames:v", "8", "-fps_mode", "passthrough", "-f", "rawvideo", "-y", raw }), ct);
        long frame = 2L * _outW * _outH;
        if (r.ExitCode != 0 || !File.Exists(raw) || new FileInfo(raw).Length < frame)
        {
            _log("  fake 4K check failed, keeping 4K: " + r.Tail(2));
            return null;
        }
        var rows = new List<float[]>();
        var buf = new byte[2 * _outW];
        using (var f = File.OpenRead(raw))
            for (long n = f.Length / frame, i = 0; i < n; i++)
                for (int y = 0; y < _outH; y += 8)
                {
                    f.Position = i * frame + 2L * _outW * y;
                    f.ReadExactly(buf);
                    var row = new float[_outW];
                    for (int x = 0; x < _outW; x++) row[x] = BitConverter.ToUInt16(buf, 2 * x) / 64f; // 10-bit units
                    rows.Add(row);
                }
        File.Delete(raw);
        var fit = await Task.Run(() => FakeUhd.Measure(rows), ct);
        if (!fit.IsUpscale) _log($"  kept at 4K: not provably upscaled (best fit {fit.Dip:0.00} of the next width's, detail {fit.Detail:0.0})");
        return fit.IsUpscale ? fit : null;
    }

    // ---------- samples ----------

    /// <param name="Bytes">Source video bytes in the samples; 0 when they had to be re-encoded losslessly.</param>
    sealed record Samples(string Path, double Seconds, long Bytes);

    /// <summary>
    /// Cuts 3-8 short clips spread over the file (skipping the first and last 5%: logos, credits) and joins them.
    /// Stream copy keeps the source bitrate measurable; sources that can't be copied cleanly fall back to lossless FFV1.
    /// </summary>
    async Task<Samples> MakeSamplesAsync(string src, MediaInfo m, string work, CancellationToken ct)
    {
        int n = Math.Clamp((int)Math.Round(m.Duration / 600), 3, 8);
        foreach (bool copy in new[] { true, false })
        {
            _progress(copy ? "Cutting test samples…" : "Cutting test samples (lossless)…", -1);
            var list = new StringBuilder();
            bool ok = true;
            for (int i = 0; i < n && ok; i++)
            {
                double t = Math.Max(0, m.Duration * 0.05 + (i + 0.5) * m.Duration * 0.9 / n - SampleSeconds / 2);
                var seg = Path.Combine(work, $"seg{i}.mkv");
                // Lossless copies can't keep Dolby Vision's metadata: its picture is mapped to HDR10 as they're cut.
                var map = Picture(m.IsDolbyVisionOnly && !copy, null);
                IEnumerable<string> Args() => Start(map, "-y", "-loglevel", "error", "-ss", Str(Math.Round(t, 3)))
                    .Concat(copy ? Array.Empty<string>() : Hw())
                    .Concat(new[] { "-i", src, "-t", Str(SampleSeconds), "-map", $"0:{m.VideoIndex}", "-avoid_negative_ts", "make_zero" })
                    .Concat(map is null ? Array.Empty<string>() : new[] { "-vf", map })
                    .Concat(copy ? new[] { "-c:v", "copy", seg } : new[] { "-c:v", "ffv1", seg });
                var r = copy ? await Tools.RunAsync(Tools.FFmpeg!, Args(), ct, _s.LowPriority) : await DecodeAsync(Args, ct);
                ok = r.ExitCode == 0 && File.Exists(seg) && new FileInfo(seg).Length > 0;
                // Absolute: ffmpeg resolves a relative name like a URL, so a # in the work folder cut the path off.
                list.AppendLine($"file '{seg.Replace("'", @"'\''")}'");
            }
            if (!ok) continue;

            var listPath = Path.Combine(work, "list.txt");
            await File.WriteAllTextAsync(listPath, list.ToString(), ct);
            var joined = Path.Combine(work, "samples.mkv");
            var c = await Tools.RunAsync(Tools.FFmpeg!, new[] { "-hide_banner", "-nostdin", "-y", "-loglevel", "error",
                "-f", "concat", "-safe", "0", "-i", listPath, "-c", "copy", joined }, ct, _s.LowPriority);
            if (c.ExitCode != 0) continue;

            var info = await MediaInfo.ProbeAsync(joined, ct);
            if (info.Duration < Math.Min(SampleSeconds, m.Duration * 0.5)) continue;
            _dvSamples = m.IsDolbyVisionOnly && copy;
            return new(joined, info.Duration, copy ? new FileInfo(joined).Length : 0);
        }
        throw new InvalidOperationException("Could not cut test samples from the file");
    }

    // ---------- quality search ----------

    /// <param name="Dark">Strong dark-scene protection: mean VMAF of the dark frames with their shadows brightened
    /// (null when off, or when the samples have too few dark frames to matter).</param>
    /// <param name="Capped">The target quality would have taken more room than the source: this is the best setting no bigger
    /// (for a video that can be kept as it is, the target's own test).</param>
    sealed record Trial(int Q, double Vmaf, double? Dark, long Bytes, bool Capped = false)
    {
        /// <summary>What has to reach the target: the overall VMAF, and the dark frames' too when they count.</summary>
        public double Score => Dark is double d ? Math.Min(Vmaf, d) : Vmaf;
    }

    /// <summary>The samples encoded at <paramref name="q"/> (once: <paramref name="tried"/> keeps each): VMAF and bytes.</summary>
    async Task<Trial> TestAsync(MediaInfo m, Samples samples, string work, Dictionary<int, Trial> tried, int q, CancellationToken ct)
    {
        if (tried.TryGetValue(q, out var t)) return t;
        var name = Encoders.QualityName(_enc);
        _progress($"Testing {name} {q} (test {tried.Count + 1})…", -1);
        var encoded = Path.Combine(work, $"test{q}.mkv");
        double vmaf = double.NaN;
        double? dark = null;
        if (_inlineTests && _enc == EncoderKind.Nvenc && _s.GpuDecode && _s.DarkScenes != DarkSceneProtection.Strong)
        {
            var json = Path.Combine(work, $"test{q}-vmaf.json");
            File.Delete(json);
            var one = await Tools.RunAsync(Tools.FFmpeg!, TestArgs(m, samples.Path, q, encoded, json,
                _gpu && samples.Bytes > 0 && GpuFrames(m)), ct, _s.LowPriority); // stream copies decode like the source
            try
            {
                if (one.ExitCode != 0) throw new InvalidOperationException(one.Tail(2));
                vmaf = Verifier.InlineMean(await File.ReadAllTextAsync(json, ct));
            }
            catch (Exception e) when (e is InvalidOperationException or IOException or System.Text.Json.JsonException or KeyNotFoundException)
            {
                _log("  the test encode with its VMAF in one run failed, testing the old way: " + e.Message);
                _inlineTests = false;
            }
        }
        if (double.IsNaN(vmaf))
        {
            var r = await DecodeAsync(() =>
            {
                bool frames = _gpu && samples.Bytes > 0 && GpuFrames(m); // stream copies decode like the source
                var chain = EncodeChain(_dvSamples, frames);
                var args = Start(chain, "-y", "-loglevel", "error");
                args.AddRange(Hw(frames));
                args.AddRange(new[] { "-i", samples.Path, "-map", "0:v:0" });
                args.AddRange(VideoArgs(q, m, chain));
                args.Add(encoded);
                return args;
            }, ct);
            if (r.ExitCode != 0) throw new InvalidOperationException("Test encode failed: " + r.Tail());
            (vmaf, dark) = await VmafAsync(encoded, samples.Path, work, ct);
        }

        long bytes = new FileInfo(encoded).Length;
        File.Delete(encoded);
        t = tried[q] = new Trial(q, vmaf, dark, bytes);
        _log($"  {name} {q}: VMAF {vmaf:0.00}" + (dark is double d ? $", dark scenes {d:0.00}" : "") +
             (samples.Bytes > 0 ? $", {bytes / (double)samples.Bytes:P0} of source video" : ""));
        return t;
    }

    /// <summary>Test encodes score their VMAF in their own run until that fails once for the job (<see cref="TestArgs"/>).</summary>
    bool _inlineTests = true;

    /// <summary>Of every this many test frames, one is scored, with its true neighbours for motion.</summary>
    internal const int TestEvery = 8;

    /// <summary>
    /// After select in a scoring graph: the frames kept become planar (libvmaf's, psnr's) only once select has dropped the
    /// rest. Without the p010le first, ffmpeg made every decoded frame planar before select (6 ms of CPU per 4K frame: the
    /// check during a 4K encode took 30 ms a frame instead of 6, with the same scores).
    /// </summary>
    const string Scored = "format=p010le,format=yuv420p10le";

    /// <summary>
    /// A test encode on NVENC that scores itself: its new picture is decoded on the card as it's written and compared with
    /// the chain's own frames, so the samples are decoded and filtered once, not twice (the 5% sharpening alone is ~60 ms of
    /// CPU per 4K frame), and every <see cref="TestEvery"/>th frame is scored instead of every 2nd.
    /// </summary>
    internal List<string> TestArgs(MediaInfo m, string samples, int q, string encoded, string json, bool frames)
    {
        var chain = EncodeChain(_dvSamples, frames);
        var args = Start(chain, "-y", "-loglevel", "error");
        args.AddRange(Encoders.SharedCuda[..2]); // its filters on the card need no device of their own (Dolby Vision's is Vulkan's)
        args.AddRange(CardDecode(frames || _gpu, frames));
        if (frames || _gpu) args.AddRange(new[] { "-hwaccel_device", "cu" });
        args.AddRange(new[] { "-i", samples, "-filter_complex", $"[0:v:0]{chain ?? "null"},split[e][r]", "-map", "[e]" });
        args.AddRange(VideoArgs(q, m, chain, graph: true));
        args.Add(encoded);
        var rt = $"settb=1/1000000,setpts=N*{Str(Math.Round(1e6 / Verifier.FrameRate(m.FrameRate)))}";
        var sel = $"select='lt(mod(n+1\\,{TestEvery})\\,3)'";
        var whole = OnCard(chain) ? ",hwdownload" : "";
        args.AddRange(new[] { "-c:v", "hevc_cuvid", "-dec", "0:0", "-filter_complex",
            $"[dec:0]{rt},{sel},{Scored}[d];[r]{rt},{sel}{whole},{Scored}[rr];" +
            $"[d][rr]libvmaf=model=version={VmafModel(_outW)}:n_threads={Math.Min(Environment.ProcessorCount, 16)}:n_subsample=3:log_fmt=json:log_path='{FilterPath(json)}'[v]",
            "-map", "[v]", "-f", "null", "-" });
        return args;
    }

    /// <summary>
    /// Binary search for the highest CRF / CQ that still reaches the target VMAF (about 5 test encodes),
    /// limited to settings whose sample encode is at most <paramref name="maxBytes"/> (the source's size).
    /// </summary>
    /// <param name="keepable">Its video can be kept as it is: once the target would make it bigger, no smaller setting is needed.</param>
    /// <param name="tried">The test encodes so far (a second search reuses them).</param>
    async Task<Trial> SearchAsync(MediaInfo m, Samples samples, string work, double maxBytes, bool keepable, Dictionary<int, Trial> tried, CancellationToken ct)
    {
        var (lo, hi) = Encoders.Range(_enc);
        var name = Encoders.QualityName(_enc);
        Task<Trial> Test(int q) => TestAsync(m, samples, work, tried, q, ct);

        // Started where the last file of this folder landed (a series' next episode), else the last file anywhere: about 2-3
        // tests instead of 5.
        int start = LastChosen.TryGetValue(_folder, out var last) || LastChosen.TryGetValue("", out last) ? last : (lo + hi + 1) / 2;
        lo = await HighestPassing(lo, hi, start, _s.TargetVmaf, async q => (await Test(q)).Score);
        // Even the lowest value can miss the target on very grainy sources; it's still the best on offer.
        var best = await Test(lo);
        if (best.Bytes <= maxBytes) return best;
        if (keepable)
        {
            _log($"  {name} {best.Q} would make the file bigger than the source");
            return best with { Capped = true };
        }

        // At the target quality the file would grow (a source that is already small). Every file is still
        // converted, for a consistent library, so take the best quality that is no bigger than the source instead.
        int capLo = best.Q + 1, capHi = Encoders.Range(_enc).Max;
        while (capLo < capHi)
        {
            int mid = (capLo + capHi) / 2;
            if ((await Test(mid)).Bytes <= maxBytes) capHi = mid;
            else capLo = mid + 1;
        }
        var capped = await Test(capLo);
        // Even the lowest quality on offer is bigger (a very efficient source): kept as it is, with no hours spent on an
        // encode the size check after it would refuse (before, that encode replaced the original).
        if (capped.Bytes > maxBytes)
            throw new InvalidOperationException($"Even at {name} {capped.Q} the new file would be bigger than the original: kept as it is");
        _log($"  {name} {best.Q} would make the file bigger than the source; using {name} {capped.Q} to keep it no larger");
        return capped with { Capped = true };
    }

    /// <summary>The setting chosen last in each folder this run: a series' next episode usually lands within a step of it.</summary>
    static readonly System.Collections.Concurrent.ConcurrentDictionary<string, int> LastChosen = new();

    /// <summary>The job's folder (<see cref="LastChosen"/>).</summary>
    string _folder = "";

    /// <summary>
    /// The highest setting in [lo, hi] whose score reaches <paramref name="target"/> (lo when none does), the scores falling
    /// as the setting rises. The first test is at <paramref name="start"/>, each next one where the scores so far put the
    /// target (VMAF moves about 0.6 a step near it); halving from the 4th, so never many more than a plain halving's ~5.
    /// </summary>
    internal static async Task<int> HighestPassing(int lo, int hi, int start, double target, Func<int, Task<double>> score)
    {
        var seen = new Dictionary<int, double>();
        int probe = start;
        for (int n = 0; lo < hi; n++)
        {
            int q = Math.Clamp(n < 3 ? probe : (lo + hi + 1) / 2, lo + 1, hi);
            double s = seen[q] = await score(q);
            if (s >= target) lo = q; else hi = q - 1;
            // With one test only, a steep guess: the start is usually within a step or two, and a short first jump is cheaper.
            double slope = seen.Where(o => o.Key != q).OrderBy(o => Math.Abs(o.Key - q))
                .Select(o => Math.Clamp((o.Value - s) / (q - o.Key), 0.2, 2.0)).DefaultIfEmpty(1.0).First();
            probe = (int)Math.Round(q + (s - target) / slope);
        }
        return lo;
    }

    /// <summary>Whether the video can go into the new file as it is (<see cref="Job.KeepVideo"/>): already HEVC Main 10
    /// (4:2:0, the library's one format), no Dolby Vision (the new file carries none), progressive, kept at its size, into MKV.</summary>
    internal static bool CanKeepVideo(MediaInfo m, Job job, bool mp4) =>
        m.VideoCodec == "hevc" && m.PixFmt == "yuv420p10le" && !m.DolbyVision && !m.Interlaced && job.Downscaled is null && !mp4;

    /// <summary><see cref="CanKeepVideo"/>, and no Dolby Vision in its first picture either: a remux that lost its record but
    /// kept HDR10 tags (the probe didn't look) would carry its RPUs into the library.</summary>
    internal static async Task<bool> CanKeepVideoAsync(MediaInfo m, Job job, bool mp4, CancellationToken ct) =>
        CanKeepVideo(m, job, mp4) && !await MediaInfo.HasDolbyVisionFrameAsync(job.Source, m.VideoIndex, ct);

    /// <summary>The most a test encode of the samples may take: the samples' own video bytes, the very frames it encodes (the
    /// whole file's average rate can be lower: the samples skip its quiet first and last 5%); with lossless samples (no
    /// bytes to go by), the original's video rate over the samples' length.</summary>
    internal static double MaxTestBytes(long sampleBytes, double sampleSeconds, double origVideo, double duration) =>
        sampleBytes > 0 ? sampleBytes : origVideo / duration * sampleSeconds;

    /// <summary>The video copied packet for packet, the tracks as planned; checked like a subtitles-only change. False (logged)
    /// when the copy or its check fails: the video is then re-encoded.</summary>
    async Task<bool> KeepVideoAsync(Job job, string output, CancellationToken ct)
    {
        var m = job.Media!;
        _progress("Copying the video as it is, with the new tracks…", -1);
        var r = await Tools.RunAsync(Tools.FFmpeg!, EncodeArgs(job, 0, false, output, false), ct, _s.LowPriority);
        if (r.ExitCode == 0 && ReadError(r.StdErr) is { } readError)
            throw new InvalidOperationException("Couldn't read the whole original (is the drive or network OK?): " + readError);
        try
        {
            if (r.ExitCode != 0) throw new InvalidOperationException("Copying the video failed: " + r.Tail());
            if (FailKeptVideo is { } test) throw new InvalidOperationException(test);
            job.NewMedia = (await new Verifier(_s, _enc, _log, _progress).VerifyAsync(job, output, null, m.Width, m.Height, ct, remuxOnly: true)).Output;
            return true;
        }
        // The drive's fault (a read cut off, a disk another program filled) isn't the stream's: it ends "not reachable" and
        // the copy is tried again later, as everywhere else.
        catch (InvalidOperationException e) when (!Engine.DriveFailed(e, job))
        {
            _log($"  the video as it is didn't pass ({e.Message}): re-encoding it instead");
            File.Delete(output);
            return false;
        }
    }

    internal static readonly Regex VmafScore = new(@"VMAF score: ([\d.]+)", RegexOptions.Compiled);

    // Strong dark-scene protection. A frame is dark when its average luma (8-bit, black = 16) is below this.
    const double DarkLuma = 48;
    // Dark frames only get their own check when they are at least this share of the samples.
    const double MinDarkShare = 0.05;
    // Brightens shadows (both sides) before the dark frames are scored: VMAF hardly notices damage in dark
    // areas, the way a viewer's eye, adjusted to a dark scene, does.
    const string LiftShadows = "eq=gamma=2.0";
    static readonly Regex YAvg = new(@"YAVG=([\d.]+)", RegexOptions.Compiled);

    /// <summary>Renumbers both streams' frames identically so the comparison pairs frame n with frame n.</summary>
    internal const string Align = "settb=1/1000,setpts=N*40,format=yuv420p10le";
    const string Align8 = "settb=1/1000,setpts=N*40,format=yuv420p";

    internal static string VmafModel(int width) => width > 2560 ? "vmaf_4k_v0.6.1" : "vmaf_v0.6.1";

    /// <summary>
    /// libvmaf's threads in a whole-file check (every 8th 4K frame scored, so decoding sets the pace, not these). Each takes
    /// ~150 MB at 4K: in his run seven 4K checks at 16 each filled the PC's memory, Windows paged, and everything crawled.
    /// Measured at 4K: 4.7 GB at 16, 2.9 GB at 4, the same speed.
    /// </summary>
    internal static int VmafThreads => Math.Clamp(Environment.ProcessorCount / 4, 2, 16);

    /// <summary>
    /// Mean VMAF of the encode against the reference. With strong dark-scene protection, a second pass scores
    /// the frames with their shadows brightened and returns the dark frames' mean as well.
    /// </summary>
    async Task<(double Vmaf, double? Dark)> VmafAsync(string encoded, string reference, string work, CancellationToken ct)
    {
        var model = VmafModel(_outW);
        var refChain = Picture(_dvSamples, (_filter is null ? "" : _filter + ",") + Align);
        // Short and before the encode: as many threads as help, kept well under a tool's memory cap on big CPUs.
        var vmafOpts = $"model=version={model}:n_threads={Math.Min(Environment.ProcessorCount, 16)}:n_subsample=2";
        var graph = $"[0:v]{Align}[d];[1:v]{refChain}[r];[d][r]libvmaf={vmafOpts}";
        IEnumerable<string> Args(string g) => Start(g).Concat(Hw()).Concat(new[] { "-i", encoded }).Concat(Hw())
            .Concat(new[] { "-i", reference, "-lavfi", g, "-f", "null", "-" });
        var r = await DecodeAsync(() => Args(graph), ct);
        var match = VmafScore.Match(r.StdErr);
        if (r.ExitCode != 0 || !match.Success) throw new InvalidOperationException("VMAF failed: " + r.Tail());
        var vmaf = double.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture);
        if (_s.DarkScenes != DarkSceneProtection.Strong) return (vmaf, null);

        // Per-frame scores go to a JSON log; the reference's per-frame brightness (before brightening, on the
        // 8-bit scale the threshold uses) to a text file.
        var json = Path.Combine(work, "vmaf-dark.json");
        var luma = Path.Combine(work, "luma.txt");
        File.Delete(json);
        File.Delete(luma);
        var refChain8 = Picture(_dvSamples, (_filter is null ? "" : _filter + ",") + Align8);
        graph = $"[0:v]{Align8},{LiftShadows}[d];" +
                $"[1:v]{refChain8},signalstats,metadata=print:key=lavfi.signalstats.YAVG:file='{FilterPath(luma)}',{LiftShadows}[r];" +
                $"[d][r]libvmaf={vmafOpts}:log_fmt=json:log_path='{FilterPath(json)}'";
        r = await DecodeAsync(() => Args(graph), ct);
        if (r.ExitCode != 0 || !File.Exists(json) || !File.Exists(luma))
            throw new InvalidOperationException("Dark-scene VMAF failed: " + r.Tail());

        var brightness = YAvg.Matches(await File.ReadAllTextAsync(luma, ct))
            .Select(x => double.Parse(x.Groups[1].Value, CultureInfo.InvariantCulture)).ToList();
        using var doc = System.Text.Json.JsonDocument.Parse(await File.ReadAllTextAsync(json, ct));
        int scored = 0;
        var dark = new List<double>();
        foreach (var f in doc.RootElement.GetProperty("frames").EnumerateArray())
        {
            scored++;
            int n = f.GetProperty("frameNum").GetInt32(); // the source frame's number, also with n_subsample
            if (n < brightness.Count && brightness[n] < DarkLuma)
                dark.Add(f.GetProperty("metrics").GetProperty("vmaf").GetDouble());
        }
        return (vmaf, dark.Count > 0 && dark.Count >= scored * MinDarkShare ? dark.Average() : null);
    }

    /// <summary>A file path as a filter option value inside '…': forward slashes, the drive colon escaped.</summary>
    // An apostrophe closes the quote, is escaped for both levels of filter parsing, then the quote reopens.
    internal static string FilterPath(string path) => path.Replace('\\', '/').Replace(":", "\\:").Replace("'", @"\'\''");

    // ---------- full encode ----------

    static readonly Regex JunkTitle = new(
        @"\b(480p|576p|720p|1080p|2160p|4k|x264|x265|h\.?26[45]|hevc|avc|web-?dl|webrip|blu-?ray|bdrip|brrip|remux|hdtv|dvdrip|yts|rarbg|ettv|eztv|psa|qxr|tigole)\b|www\.|\.(com|org|net|to|me)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>The full encode's arguments (public for tests: what the planner decided, as ffmpeg options).</summary>
    // ---------- the AI's eyes ----------

    /// <summary>Stills at given times (seconds) as small JPEGs, through an optional filter chain.</summary>
    async Task<List<byte[]>> GrabAsync(string path, IEnumerable<double> times, string work, string? chain, int width, CancellationToken ct)
    {
        var list = new List<byte[]>();
        int i = 0;
        foreach (var t in times)
        {
            var jpg = Path.Combine(work, $"still{i++}.jpg");
            var vf = (chain is null ? "" : chain + ",") + $"scale={width}:-2";
            var r = await DecodeAsync(() => Start(vf, "-y", "-loglevel", "error", "-ss", Str(Math.Round(t, 3))).Concat(Hw())
                .Concat(new[] { "-i", path, "-map", "0:v:0", "-frames:v", "1", "-vf", vf, "-q:v", "3", jpg }), ct);
            if (r.ExitCode == 0 && File.Exists(jpg)) list.Add(await File.ReadAllBytesAsync(jpg, ct));
        }
        return list;
    }

    /// <summary>
    /// The AI looks at a few frames: cartoons and anime get x265's animation tuning, grainy film its grain tuning,
    /// mostly dark videos extra protection for shadows. Without AI (or on any doubt) the defaults stay.
    /// </summary>
    async Task TuneAsync(Job job, MediaInfo m, string samples, string work, CancellationToken ct)
    {
        if (Advisor is not { Ready: true }) return;
        _progress("The AI is looking at the video…", -1);
        var info = await MediaInfo.ProbeAsync(samples, ct);
        var frames = await GrabAsync(samples, new[] { 0.15, 0.4, 0.65, 0.9 }.Select(f => f * info.Duration), work,
            Picture(_dvSamples, m.AsEncoded().IsHdr ? HdrPreview : (m.Interlaced ? Deinterlace : null)), 448, ct);
        if (frames.Count == 0) return;
        var tune = await Advisor.TuneAsync(frames, m.AsEncoded(), ct);
        if (tune is null) return;
        job.Content = tune.Summary;
        var changes = new List<string>();
        if (_enc == EncoderKind.X265 && tune.Kind == "animation") { _s.X265Tune = "animation"; changes.Add("tuned for animation"); }
        else if (_enc == EncoderKind.X265 && (tune.Kind == "grainy_film" || tune.Grain == "heavy")) { _s.X265Tune = "grain"; changes.Add("tuned to keep the film grain"); }
        if (tune.Dark && _s.DarkScenes == DarkSceneProtection.Off) { _s.DarkScenes = DarkSceneProtection.Protect; changes.Add("shadows protected"); }
        _log($"  AI: {tune.Kind}, grain {tune.Grain}{(tune.Dark ? ", dark" : "")}: \"{tune.Summary}\"" + (changes.Count > 0 ? " -> " + string.Join(", ", changes) : ""));
        _insight(tune.Summary + (changes.Count > 0 ? " → " + string.Join(", ", changes) : ""));
    }

    /// <summary>HDR stills tone-mapped for the AI (and people) to see them as they look on a TV.</summary>
    const string HdrPreview = "zscale=t=linear:npl=100,format=gbrpf32le,zscale=p=bt709,tonemap=hable:desat=0,zscale=t=bt709:m=bt709:r=tv,format=yuv420p";

    /// <summary>
    /// The AI compares the original and the new file side by side where the new file scored lowest. Major visible
    /// damage fails the check (the file is redone or the original kept); anything less is only logged.
    /// </summary>
    async Task LookAsync(Job job, string output, Verifier.Verdict verdict, string work, CancellationToken ct)
    {
        // After major damage in a try (the advice's retry, a later start included), none goes in unlooked: the AI is woken
        // for it, and waited for.
        bool again = job.Tweaks.LookAgain;
        bool On() => AiOn?.Invoke() ?? Advisor is not null; // it may go or come back while the file is worked on, or waits
        void NoLook()
        {
            if (again) throw new NoLookException();
        }
        // Off for a moment (unticked and ticked again, or the AI restarted over two Settings windows) isn't off: read again
        // after one wait, as the wait for its answer below does.
        if (again && !On()) { _progress("Waiting for the AI to look at it…", -1); await Task.Delay(LookWait, ct); }
        if (Advisor is not { } adv || !(again ? On() : adv.Ready) || verdict.WorstTimes.Count == 0) { NoLook(); return; }
        _progress("The AI is comparing the new file with the original…", -1);
        var m = job.Media!;
        var pairs = new List<byte[]>();
        int i = 0;
        foreach (var t in verdict.WorstTimes)
        {
            var jpg = Path.Combine(work, $"pair{i++}.jpg");
            var chain = Picture(m.IsDolbyVisionOnly, (_filter is null ? "" : _filter + ",") + $"scale={Math.Min(640, _outW)}:-2");
            var hdr = m.AsEncoded().IsHdr ? HdrPreview + "," : "";
            var graph = $"[0:{m.VideoIndex}]{chain},{hdr}setsar=1[a];[1:v:0]scale={Math.Min(640, _outW)}:-2,{hdr}setsar=1[b];[a][b]hstack";
            var at = Str(Math.Round(t, 3));
            var r = await DecodeAsync(() => Start(graph, "-y", "-loglevel", "error", "-ss", at).Concat(Hw()).Concat(new[] { "-i", job.Source, "-ss", at })
                .Concat(Hw()).Concat(new[] { "-i", output, "-filter_complex", graph, "-frames:v", "1", "-q:v", "3", jpg }), ct);
            if (r.ExitCode == 0 && File.Exists(jpg)) pairs.Add(await File.ReadAllBytesAsync(jpg, ct));
        }
        if (pairs.Count == 0) { NoLook(); return; }
        var v = again ? await adv.LookAgainAsync(pairs, ct) : await adv.VisualCheckAsync(pairs, ct);
        // The AI away for now (a failed wake's wait, no room on the card, an answer cut off): waited for, the checked file kept.
        // Turned off, it ends once it's still off at the next ask: not when he turns it off and on again (unticked and ticked,
        // or the AI restarted over two Settings windows), which failed the file for good with the AI on.
        bool wasOff = false;
        for (var waited = TimeSpan.Zero; again && v is null; waited += LookWait)
        {
            bool off = !On();
            if (off && wasOff || waited >= CopyBackAwayMax) NoLook();
            wasOff = off;
            if (waited == TimeSpan.Zero) _log("  The AI can't look at it now: waiting for it (it saw damage in an earlier try)");
            _progress("Waiting for the AI to look at it…", -1);
            await Task.Delay(LookWait, ct);
            v = await adv.LookAgainAsync(pairs, ct);
        }
        if (v is null) return;
        _log($"  AI visual check: {(v.Damaged ? v.Severity + " damage" : "no visible damage")}{(v.Problem.Length > 0 ? ": " + v.Problem : "")}");
        if (v.Damaged && v.Severity == "major")
        {
            job.Tweaks.LookAgain = true;
            SawDamage?.Invoke(job);
            throw new VisualCheckException("The AI saw visible damage in the new file: " + v.Problem);
        }
    }

    /// <param name="check">Make the whole-file check during the encode (<see cref="Inline"/>); null: it's made after.</param>
    public List<string> EncodeArgs(Job job, int q, bool mp4, string output, bool gpuDecode, InlineCheck? check = null)
    {
        var m = job.Media!;
        var plan = job.Plan!;
        var name = Encoders.QualityName(_enc);
        var subs = job.Subs ?? plan.Subtitles.Select(SubOut.From).ToList();
        var files = subs.Where(x => x.File is not null).Select(x => x.File!).ToList();
        bool keep = job.SubtitlesOnly || job.KeepVideo; // the video as it is
        bool frames = gpuDecode && !keep && GpuFrames(m);
        var chain = keep ? null : EncodeChain(m.IsDolbyVisionOnly, frames);
        if (keep) check = null;
        var args = new List<string> { "-hide_banner", "-nostdin", "-y", "-loglevel", "error", "-progress", "pipe:1", "-nostats" };
        var devices = Devices(chain).ToList();
        args.AddRange(devices);
        // Decoding on the CPU, NVENC and the check's two read-backs each made their own CUDA context: one for all three took
        // 2.2 GB on the card for a 4K film instead of 3.0 (measured, 4 at once). Not the filters' device when the chain's
        // filters have one of their own (OpenCL's sharpening).
        if (check is not null) args.AddRange(devices.Count > 0 ? Encoders.SharedCuda[..2] : Encoders.SharedCuda);
        args.AddRange(CardDecode(gpuDecode, frames));
        if (check is not null && gpuDecode) args.AddRange(new[] { "-hwaccel_device", "cu" });
        args.AddRange(new[] { "-i", job.Source });
        // ffmpeg moves the source so it starts at 0 (by its start time: 0 for most MKV/MP4, more for TS); SRT/ASS
        // files aren't moved. Their times are the source's own, so they get the same move.
        foreach (var f in files)
        {
            if (Math.Abs(m.StartTime) > 0.0005) args.AddRange(new[] { "-itsoffset", Str(Math.Round(-m.StartTime, 3)) });
            args.AddRange(new[] { "-i", f });
        }
        // ffmpeg reads only for the track furthest behind. A kept track read by the picture's reader, sparse (a forced
        // track's first sign an hour in), held the made files' readers back until its next packet; fonts (no packets at
        // all) held every other reader back to the original's end: their blocks landed in the file long after their time,
        // and players that read in order miss them. Kept tracks and fonts get a reader of their own, which runs ahead
        // instead; so do the tracks of a file whose own blocks are late (its single reader would copy them as they lie).
        // A copied track moved as a whole (picture subtitles early or late against the speech) is read by a reader of its own,
        // moved by that much: held back as a made file's reader is, so beside it too kept tracks and fonts get theirs (with
        // no made file they stayed with the picture, and the moved pictures were written up to the file's end).
        var moved = Enumerable.Range(0, subs.Count).Where(i => subs[i].SourceIndex is not null && Math.Abs(subs[i].Offset) >= 0.0005).ToList();
        bool keptSubs = Enumerable.Range(0, subs.Count).Any(i => subs[i].SourceIndex is not null && !moved.Contains(i));
        int kept = (files.Count > 0 || moved.Count > 0) && (keptSubs || plan.Attachments.Count > 0) ||
                   keptSubs && MkvLayout.SubtitlesBehind(job.Source) > MkvLayout.MaxBehind ? 1 + files.Count : 0;
        if (kept > 0) args.AddRange(new[] { "-i", job.Source });
        var reader = new Dictionary<int, int>();
        foreach (var i in moved)
        {
            reader[i] = 1 + files.Count + (kept > 0 ? 1 : 0) + reader.Count;
            args.AddRange(new[] { "-itsoffset", Str(Math.Round(subs[i].Offset, 3)), "-i", job.Source });
        }
        // The encoder's frames, and the same frames once more for the check during the encode, brought from the card to the
        // PC's memory here: left on the card they piled up there while the check worked (4K, 12 at once: past its 32 GB).
        // Where the card makes them small as the CPU makes the new picture's, only the small ones and the scored ones come.
        if (check is not null)
        {
            var e = EncodeDamage is null ? "e" : "e0";
            var graph = !OnCard(chain) ? $"[0:{m.VideoIndex}]{chain ?? "null"},split[{e}][c]"
                : check.SmallOnCard ? $"[0:{m.VideoIndex}]{chain},split[{e}][x];[x]{CheckClock},split[xs][xp];[xs]{CheckPick(check.Every)},hwdownload,format=p010le[s];" +
                                      $"[xp]scale_cuda={check.W}:{check.H}:interp_algo=nearest,hwdownload,format=p010le[p]"
                : $"[0:{m.VideoIndex}]{chain},split[{e}][x];[x]hwdownload,format=p010le[c]";
            args.AddRange(new[] { "-filter_complex", graph + (EncodeDamage is null ? "" : $";[e0]{EncodeDamage}[e]") });
        }
        args.AddRange(new[] { "-map", check is null ? $"0:{m.VideoIndex}" : "[e]" });
        foreach (var a in plan.Audio) args.AddRange(new[] { "-map", $"0:{a.Index}" });
        for (int i = 0; i < subs.Count; i++)
            args.AddRange(new[] { "-map", subs[i].SourceIndex is int si ? $"{reader.GetValueOrDefault(i, kept)}:{si}" : $"{1 + files.IndexOf(subs[i].File!)}:0" });
        foreach (var t in plan.Attachments) args.AddRange(new[] { "-map", $"{kept}:{t}" });
        args.AddRange(new[] { "-map_metadata", "0", "-map_chapters", "0", "-c", "copy" });
        // Audio an MP4 edit list cuts from the start (before 0) isn't copied: it would play, and push the picture back.
        args.AddRange(new[] { "-copypriorss:a", "0" });

        for (int i = 0; i < plan.Audio.Count; i++)
        {
            var a = plan.Audio[i];
            var src = m.Audio.First(x => x.Index == a.Index);
            if (a.Convert)
                args.AddRange(new[] { $"-c:a:{i}", "eac3", $"-b:a:{i}", $"{a.Bitrate / 1000}k", $"-ac:a:{i}", $"{a.Channels}", $"-ar:a:{i}", "48000" });
            if (!Languages.IsKnown(src.Language) && Languages.IsKnown(a.Language))
                args.AddRange(new[] { $"-metadata:s:a:{i}", $"language={a.Language}" });
            args.AddRange(new[] { $"-metadata:s:a:{i}", $"title={a.Title}", $"-disposition:a:{i}", i == 0 ? "default" : "0" });
        }
        for (int i = 0; i < subs.Count; i++)
        {
            var s = subs[i];
            if (s.ToSrt || (mp4 && s.File is not null)) args.AddRange(new[] { $"-c:s:{i}", mp4 ? "mov_text" : "srt" });
            if (Languages.IsKnown(s.Language)) args.AddRange(new[] { $"-metadata:s:s:{i}", $"language={s.Language}" });
            var flags = new List<string>();
            if (s.Default) flags.Add("default");
            if (s.Role == SubtitleRole.Forced) flags.Add("forced");
            if (s.HearingImpaired) flags.Add("hearing_impaired");
            args.AddRange(new[] { $"-metadata:s:s:{i}", $"title={s.Title}", $"-disposition:s:{i}", flags.Count > 0 ? string.Join("+", flags) : "0" });
        }
        // -copyinkf: a recording that starts between keyframes keeps its first pictures (else the start and the counts move).
        if (keep) args.AddRange(new[] { "-c:v:0", "copy", "-copyinkf:v:0" });
        else args.AddRange(VideoArgs(q, m, chain, graph: check is not null));
        args.AddRange(new[] { "-metadata:s:v:0", "title=" });
        if (JunkTitle.IsMatch(m.Title)) args.AddRange(new[] { "-metadata", "title=" });
        var version = typeof(Transcoder).Assembly.GetName().Version?.ToString(3) ?? "";
        args.AddRange(new[] { "-max_muxing_queue_size", "9999" });
        // A track read on its own is read, after each line, only once the picture reaches that line's end, and the muxer
        // keeps 10 s of picture for a track with nothing waiting: a line under a longer one (dialogue under a 30 s sign)
        // landed late by the overlap past those 10 s. The muxer waits that much longer. Kept tracks beside fonts are all
        // read at the start. shortcut: it holds at most 4 GB of the file meanwhile (at the original's rate; the new file is
        // never bigger), and a longer overlap fails the check (none in his library: at most 1,110 s, 0.5 GB).
        double hold = 4e9 / Math.Max(1, m.Size / Math.Max(1, m.Duration)); // seconds of the file in 4 GB
        double over = files.Select(f => MkvLayout.Overlap(SubtitleDoc.Load(f).Events.Where(e => !e.IsComment)
            .Select(e => (e.Start.TotalSeconds, e.End.TotalSeconds)))).DefaultIfEmpty(0).Max();
        // A Matroska index without the lines' lengths (muxed before about 2013, or none): as long as 4 GB allow. MP4's text
        // follows one line after another; other containers get a guess.
        if (kept > 0 && keptSubs && plan.Attachments.Count == 0 || moved.Count > 0)
            over = Math.Max(over, MkvLayout.SubtitleOverlap(job.Source) ?? (m.Format.StartsWith("matroska", StringComparison.Ordinal) ? hold : 50));
        if (over > 0) args.AddRange(new[] { "-max_interleave_delta", $"{(long)((Math.Min(over, hold) + 10) * 1e6)}" });
        if (!job.SubtitlesOnly) args.AddRange(new[] { "-metadata", $"{MediaInfo.OurTag}={(job.KeepVideo ? "video kept" : $"{name} {q}")}, rules {RulesVersion}, v{version}" });
        if (mp4) args.AddRange(new[] { "-tag:v:0", "hvc1", "-movflags", "+faststart+use_metadata_tags" });
        args.Add(output);
        if (check is not null) args.AddRange(CheckArgs(check, OnCard(chain) && check.SmallOnCard));
        return args;
    }

    /// <summary>Tests: a filter on the encoder's frames only (after the check's copies are taken), to make damage.</summary>
    internal static string? EncodeDamage;

    /// <summary>
    /// The check during an NVENC encode, or null (it's made after): the encode's new picture is decoded on the card as it's
    /// written, and its own input frames are the reference, so the original isn't decoded and filtered a second time (that
    /// pass took ~200 ms of CPU per 4K frame). Not for Dolby Vision 5: its mapping is checked against a reading of its own.
    /// </summary>
    internal InlineCheck? Inline(MediaInfo m, string work)
    {
        // Its read-backs decode on the card: not when he turned that off.
        if (_enc != EncoderKind.Nvenc || !_s.FullFileCheck || !_s.GpuDecode || m.IsDolbyVisionOnly) return null;
        long frames = m.VideoFrames > 0 ? m.VideoFrames : (long)(m.Duration * Verifier.FrameRate(m.FrameRate));
        int every = 8; // about 1,000 frames scored (a 4K film's every 128th): the mean to a tenth; every frame is seen for damage
        while (every < 128 && frames / (every * 2) >= 1000) every *= 2;
        int w = Math.Min(480, _outW) / 2 * 2, h = Math.Max(2, (int)Math.Round(w * (double)_outH / _outW / 2) * 2);
        return new(Path.Combine(work, "check-vmaf.json"), Path.Combine(work, "check-psnr.log"), every, w, h);
    }

    /// <summary>
    /// The check's half of the encode's command (<see cref="InlineCheck"/>): a loopback decoder on the card reads the new
    /// picture as it's written, beside the encoder's own input frames ([c], split into [s] whole and [p] made small).
    /// Frames K-1, K and K+1 of every K are scored (libvmaf's every third of them: K, with its true neighbours for motion).
    /// </summary>
    List<string> CheckArgs(InlineCheck c, bool smallOnCard)
    {
        // Every frame compared for damage, both sides made small alike: one pixel of each block, the same pixels from either
        // 10-bit layout. The new picture comes to the PC's memory whole (a loopback decoder can't keep its frames on the
        // card) and the CPU makes it small; the encoder's frames are made small on the card where it picks the same pixels
        // (smallOnCard: [s] the scored frames, [p] the small ones), else by the CPU too ([c]). Made small on the card from
        // the PC's memory instead, each new frame went back there for it: 12 encodes at once made 598 1080p frames a second in
        // all instead of 1,382, and 8 at 4K 160 instead of 427, for the same scores (44.0 and 50.0 dB on average, 37.8 and
        // 43.1 at worst).
        var sel = CheckPick(c.Every);
        var small = $"scale={c.W}:{c.H}:flags=neighbor,format=yuv420p10le";
        var scored = smallOnCard ? $"[s]{CheckReclock},{Scored}[r]" : $"[c]{CheckClock},split[s][p];[s]{sel},{Scored}[r]";
        var graph = $"[dec:0]{CheckClock},split[d0][d1];[d0]{sel},{Scored}[d];{scored};" +
                    $"[d][r]libvmaf=model=version={VmafModel(_outW)}:n_threads=2:n_subsample=3:feature=name=psnr:log_fmt=json:log_path='{FilterPath(c.Vmaf)}'[v];" +
                    $"[d1]{small}[dd];[p]{(smallOnCard ? CheckReclock + ",format=yuv420p10le" : small)}[pp];[dd][pp]{CheckPsnr}:stats_file='{FilterPath(c.Psnr)}'[vp]";
        return new() { "-c:v", "hevc_cuvid", "-dec", "0:0", "-filter_complex", graph, "-map", "[v]", "-f", "null", "-", "-map", "[vp]", "-f", "null", "-" };
    }

    /// <summary>
    /// Both sides of the check renumbered alike, so frame n pairs with frame n, a second a frame: ffmpeg reads for the output
    /// furthest behind, and at the file's own rate this clock fell behind the picture wherever ffprobe's rate is above it (50
    /// for 25 fps interlaced, VFR) or the times jump, holding the made subtitles' readers back until their blocks came late.
    /// </summary>
    const string CheckClock = "settb=1/1000000,setpts=N*1000000";

    /// <summary>
    /// Frames numbered in the encode's graph reach the check's in that output's time base, a frame of the file's rate (frame 1
    /// at 1.001 s for 23.976 fps), so neighbours were paired in runs (4K: 41.2 dB on average instead of 50.0, 8.0 at worst):
    /// back to whole seconds.
    /// </summary>
    const string CheckReclock = "settb=1/1000000,setpts=round(PTS*TB)*1000000";

    /// <summary>
    /// The check's PSNR stops with the shorter side, a line per pair: by default it went on comparing the last decoded frame
    /// with the rest of the encoder's, so a picture the check never decoded still had its line.
    /// </summary>
    internal const string CheckPsnr = "psnr=shortest=1";

    /// <summary>Frames K-1, K and K+1 of every K (the check's VMAF scores K, with its true neighbours for motion).</summary>
    static string CheckPick(int every) => $"select='lt(mod(n+1\\,{every})\\,3)'";

    internal static string? ReadError(string stderr) =>
        stderr.Split('\n').Select(l => l.Trim()).FirstOrDefault(l =>
            l.Contains("Error during demuxing", StringComparison.OrdinalIgnoreCase) ||
            l.Contains("Input/output error", StringComparison.OrdinalIgnoreCase) ||
            l.Contains("I/O error", StringComparison.OrdinalIgnoreCase) ||
            Regex.IsMatch(l, @"Error (reading|in) (from )?(file|input|the input)|Invalid argument.*read|Connection (reset|timed out)", RegexOptions.IgnoreCase));

    /// <returns>Whether <paramref name="check"/> was made (a failing encode is made once more without it).</returns>
    async Task<bool> EncodeAsync(Job job, int q, bool mp4, string output, InlineCheck? check, CancellationToken ct)
    {
        var m = job.Media!;
        var name = Encoders.QualityName(_enc);
        while (true)
        {
            var started = DateTime.UtcNow;
            string speed = "";
            _progress($"Encoding at {name} {q}…", 0);
            if (check is not null) { File.Delete(check.Vmaf); File.Delete(check.Psnr); }
            var r = await Tools.RunAsync(Tools.FFmpeg!, EncodeArgs(job, q, mp4, output, _gpu, check), ct, _s.LowPriority, line =>
            {
                if (line.StartsWith("speed=")) speed = line[6..].Trim();
                else if (line.StartsWith("out_time_us=") && long.TryParse(line[12..], out var us) && us > 0)
                {
                    double frac = Math.Clamp(us / 1e6 / m.Duration, 0, 1);
                    var elapsed = DateTime.UtcNow - started;
                    var eta = frac > 0.005 ? TimeSpan.FromSeconds(elapsed.TotalSeconds * (1 - frac) / frac) : (TimeSpan?)null;
                    _progress($"Encoding at {name} {q} · {frac:P1} · {speed}" +
                              (eta is { } e ? $" · {(int)e.TotalHours}:{e:mm\\:ss} left" : ""), frac);
                }
            });
            // ffmpeg treats a read error as the end of the file and finishes "successfully": a NAS that dropped
            // part way would give a cut-off file. Damaged frames in the source are not this, and don't stop it.
            if (r.ExitCode == 0 && ReadError(r.StdErr) is { } readError)
                throw new InvalidOperationException("Couldn't read the whole original (is the drive or network OK?): " + readError);
            if (r.ExitCode == 0)
            {
                // ffmpeg carries on past pictures it couldn't decode: the check compared the encode with those same pictures,
                // so it proves nothing about them. The check after reads the original again.
                if (check is not null && Verifier.Errors(r.StdErr) is { Count: > 0 } errors)
                {
                    _log("  errors while the original was read, so the check comes after: " + string.Join(" | ", errors.Take(2)));
                    return false;
                }
                return check is not null;
            }
            if (SharpenOnCpu(r, named: true)) continue;
            if (_gpu)
            {
                // Some sources (odd formats, damaged streams) don't decode on the GPU: the CPU always can.
                _log("  GPU decoding failed, encoding again with CPU decoding: " + r.Tail(2));
                _gpu = false;
                continue;
            }
            if (SharpenOnCpu(r)) continue;
            if (check is not null)
            {
                _log("  the encode with its check failed, encoding without it (the check comes after): " + r.Tail(2));
                check = null;
                continue;
            }
            throw new InvalidOperationException("Encode failed: " + r.Tail());
        }
    }
}
