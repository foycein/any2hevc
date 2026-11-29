using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Any2Hevc.Subs;

namespace Any2Hevc;

/// <summary>The finished file scored lower than the target over its whole length (the encode can be redone better).</summary>
public sealed class QualityCheckException(string message, double vmaf) : InvalidOperationException(message)
{
    public double Vmaf { get; } = vmaf;
}

/// <summary>
/// The whole-file check made by the encode itself (NVENC), in the same run: the new picture is decoded on the card as it
/// is written and compared with the very frames the encoder took, so the original isn't decoded and filtered a second
/// time. <see cref="Vmaf"/>: libvmaf's log of every <see cref="Every"/>-th frame, each scored with its true neighbours
/// (motion); <see cref="Psnr"/>: every frame's PSNR at <see cref="W"/>x<see cref="H"/>, for damage. <see cref="SmallOnCard"/>:
/// the encoder's frames are made small on the card, as the CPU makes the new picture's (<see cref="Transcoder.SmallOnCardAsync"/>).
/// </summary>
public sealed record InlineCheck(string Vmaf, string Psnr, int Every, int W, int H, bool SmallOnCard = false);

/// <summary>
/// Decides whether a finished encode may replace (and, in delete mode, destroy) the original. Nothing is trusted:
/// the new file is probed, decoded from start to end, scored against the source over its whole length, and its
/// subtitle timings are compared packet by packet.
/// </summary>
public sealed class Verifier
{
    readonly AppSettings _s;
    readonly EncoderKind _enc;
    readonly Action<string> _log;
    readonly Action<string, double> _progress;

    public Verifier(AppSettings s, EncoderKind enc, Action<string> log, Action<string, double> progress)
    {
        _s = s;
        _enc = enc;
        _log = log;
        _progress = progress;
    }

    public sealed record Verdict(double? FullVmaf, double? WorstWindow, long Frames, MediaInfo Output, IReadOnlyList<double> WorstTimes);

    /// <summary>Lowest acceptable average over any half second: below this frames are broken, not just soft.</summary>
    public const double BrokenWindow = 50;
    /// <summary>A scored frame this low is garbage (wrong picture, green or grey blocks), not compression.</summary>
    public const double BrokenFrame = 30;
    /// <summary>How far audio may move against the picture (people notice about 45 ms early, 125 ms late).</summary>
    public const double AvSyncTolerance = 0.045;
    /// <summary>How much the picture's length may change (seconds): rounding at the ends, nothing more.</summary>
    public const double MaxLengthChange = 1.0;

    /// <summary>How far the whole-file average may fall below the target the samples were tuned to.</summary>
    public const double FullFileSlack = 2.0;

    /// <summary>
    /// Lowest mean PSNR (dB) of the colour planes (Cb, Cr) of every converted file, and of all three planes of a converted
    /// Dolby Vision 5 file. VMAF sees no colour and rates a picture decoded without the Dolby Vision mapping as perfect
    /// (100); measured: right ~50 dB, mapping missing 17-23 dB.
    /// </summary>
    public const double MinColourPsnr = 30;

    /// <summary>A half second of the check during the encode whose mean luma PSNR (dB, at <see cref="InlineCheck.W"/>x
    /// <see cref="InlineCheck.H"/>) is below this is broken, not soft; a frame below <see cref="BrokenFrameDb"/> is garbage.
    /// Measured: clean encodes at VMAF 93-96 stay above 35 dB in their worst half second.</summary>
    public const double BrokenWindowDb = 25;
    public const double BrokenFrameDb = 20;

    /// <param name="remuxOnly">Only tracks were copied around (the video wasn't re-encoded): no decoding or scoring needed.</param>
    /// <param name="inline">The encode made the whole-file check as it went (<see cref="InlineCheck"/>): its logs are read
    /// instead of scoring the file against the original again.</param>
    public async Task<Verdict> VerifyAsync(Job job, string output, string? filter, int width, int height, CancellationToken ct, bool remuxOnly = false,
        InlineCheck? inline = null)
    {
        var src = job.Media!;
        var plan = job.Plan!;
        var subs = job.Subs ?? plan.Subtitles.Select(SubOut.From).ToList();
        _progress("Checking the new file…", -1);
        var o = await MediaInfo.ProbeAsync(output, ct);

        // ---- structure ----
        Require(o.VideoCodec == "hevc", "Output is not HEVC");
        Require(o.BitDepth == 10 || o.PixFmt.Contains("10"), $"Output is not 10-bit ({o.PixFmt})");
        Require(o.Width == width && o.Height == height, $"Output is {o.Resolution}, expected {width}x{height}");
        // Nothing may be cut off: the picture as long as the source's (to a second), the whole file to two.
        if (src.VideoDuration > 0 && o.VideoDuration > 0)
            Require(Math.Abs(o.VideoDuration - src.VideoDuration) <= MaxLengthChange,
                $"The new file's picture is {o.VideoDuration:0.0}s long, the original's {src.VideoDuration:0.0}s");
        Require(Math.Abs(o.Duration - src.Duration) <= 2,
            $"Output length {o.Duration:0.0}s differs from source {src.Duration:0.0}s");
        Require(o.Audio.Count == plan.Audio.Count, $"Output has {o.Audio.Count} audio tracks, expected {plan.Audio.Count}");
        for (int i = 0; i < plan.Audio.Count; i++)
        {
            var want = plan.Audio[i].Convert ? "eac3" : src.Audio.First(a => a.Index == plan.Audio[i].Index).Codec;
            Require(o.Audio[i].Codec == want, $"Audio track {i + 1} is {o.Audio[i].Codec}, expected {want}");
        }
        Require(o.Subtitles.Count == subs.Count, $"Output has {o.Subtitles.Count} subtitle tracks, expected {subs.Count}");
        Require(o.Attachments.Count == plan.Attachments.Count, $"Output has {o.Attachments.Count} attachments, expected {plan.Attachments.Count}");
        Require(o.CoverArt == 0 || !_s.RemoveEmbeddedJunk, "Output still has cover art");
        if (src.IsHdr)
        {
            Require(o.ColorTransfer == src.ColorTransfer, $"HDR lost: transfer is {o.ColorTransfer}, source {src.ColorTransfer}");
            Require(o.ColorPrimaries == src.ColorPrimaries, $"HDR colours lost: primaries {o.ColorPrimaries}, source {src.ColorPrimaries}");
            Require(!src.HasMasteringDisplay || o.HasMasteringDisplay, "HDR mastering-display metadata was lost");
            Require(!src.HasContentLight || o.HasContentLight, "HDR light-level metadata was lost");
        }
        // Dolby Vision 5 becomes plain HDR10. Its own tags describe IPT (or nothing), and VMAF can't see a wrong tag.
        if (src.IsDolbyVisionOnly)
            Require(o.ColorTransfer == "smpte2084" && o.ColorPrimaries == "bt2020" && o.ColorSpace == "bt2020nc" && o.ColorRange == "tv",
                $"The Dolby Vision original didn't become HDR10 (the new file says {o.ColorTransfer}, {o.ColorPrimaries}, {o.ColorSpace}, {o.ColorRange})");
        if (src.IsDolbyVisionOnly && !remuxOnly)
            Require(await HasDolbyVisionFramesAsync(job.Source, ct), "This file's Dolby Vision data can't be read, so its colours can't be rebuilt");
        Require(!o.DolbyVision, "Output still signals Dolby Vision without its metadata");
        // Lip sync: the kept audio starts the same distance from the picture as in the source.
        for (int i = 0; i < plan.Audio.Count; i++)
        {
            var sa = src.Audio.First(a => a.Index == plan.Audio[i].Index);
            double before = sa.Start - src.VideoStart, after = o.Audio[i].Start - o.VideoStart;
            Require(Math.Abs(after - before) <= AvSyncTolerance,
                $"Audio track {i + 1} moved {1000 * (after - before):0} ms against the picture");
        }
        Require(o.EncodedByUs && o.RulesVersion == Transcoder.RulesVersion, "Output is missing the any2hevc tag");
        // Players read a file in order: a subtitle block written long after its time is missed (the checks below sort times).
        var behind = MkvLayout.SubtitlesBehind(output) ?? 0;
        Require(behind <= MkvLayout.MaxBehind, $"The new file's subtitles are written up to {behind:0} s after their time (players would miss them)");

        var work = Path.Combine(Staging.TempRoot, "verify-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(work);
        try
        {
            // ---- decode the whole new file: any error at all fails it (its picture decoded cleanly as it was written, by the
            // check during the encode: read here packet by packet, its bytes held to their CRCs) ----
            var outSubs = Path.Combine(work, "out-subs.mkv");
            long frames;
            bool copied = false;
            // Over the network (a file no local disk could hold) the light check would read it twice: decoded once instead.
            if (remuxOnly) frames = await CopySubsAsync(output, o, outSubs, ct);
            else (frames, copied) = await DecodeCheckAsync(output, o, outSubs, src.Duration, ct, pictureSeen: inline is not null && !Staging.IsRemote(output));
            void CountFrames()
            {
                if (!remuxOnly && src.VideoFrames > 0)
                    Require(Math.Abs(frames - src.VideoFrames) <= Math.Max(3, src.VideoFrames * 0.0002),
                        $"The new file has {frames} frames, the original {src.VideoFrames}");
            }
            if (remuxOnly)
            {
                // Only tracks around it changed: the picture must be exactly the same packets.
                var counts = await Task.WhenAll(VideoPacketsAsync(job.Source, ct), VideoPacketsAsync(output, ct));
                Require(counts[0] > 0 && counts[0] == counts[1], $"The new file has {counts[1]} video packets, the original {counts[0]}");
            }
            else CountFrames();

            // ---- whole-file quality, and the source's subtitles for the timing comparison ----
            var srcSubs = Path.Combine(work, "src-subs.mkv");
            var vmafLog = Path.Combine(work, "vmaf.json");
            double? full = null, worst = null;
            IReadOnlyList<double> worstTimes = Array.Empty<double>();
            // Its own read, never beside the scoring: there a track whose first line comes late (a forced track's first
            // sign an hour in) left ffmpeg decoding the original ahead into memory, up to 122 GB in his run.
            await ExtractSourceSubsAsync(job, srcSubs, ct);
            if (_s.FullFileCheck && !remuxOnly)
            {
                double mean, low, floor;
                int run;
                string json, damage;
                (string Json, double Mean, List<double> Dense)? during = null;
                if (inline is not null)
                    try
                    {
                        var j = await File.ReadAllTextAsync(inline.Vmaf, ct);
                        var dense = InlinePsnr(await File.ReadAllTextAsync(inline.Psnr, ct));
                        // Every frame compared, and the file holds every one: its PSNR stops with the shorter side, so a
                        // picture the check never decoded, or one missing from the file, shows as a count that differs.
                        if (Math.Abs(dense.Count - frames) > 3) throw new InvalidOperationException($"it compared {dense.Count} of {frames} frames");
                        during = (j, InlineMean(j), dense);
                    }
                    catch (Exception e) when (e is InvalidOperationException or IOException or FormatException or
                                              System.Text.Json.JsonException or KeyNotFoundException)
                    {
                        _log("  the check during the encode can't be used, the whole file is checked again: " + e.Message);
                    }
                if (during is null)
                {
                    // What the encode's check decoded can't be used: the new picture is decoded here after all.
                    if (copied)
                    {
                        frames = (await DecodeCheckAsync(output, o, outSubs, src.Duration, ct)).Frames;
                        CountFrames();
                    }
                    (mean, low, run) = await FullVmafAsync(job, output, filter, width, vmafLog, ct);
                    json = await File.ReadAllTextAsync(vmafLog, ct);
                    worstTimes = WorstMoments(json, src, 3);
                    (floor, damage) = (BrokenWindow, $"VMAF {low:0.0}");
                }
                else
                {
                    (json, mean, var dense) = during.Value;
                    double fps = FrameRate(src.FrameRate);
                    (low, run) = Windows(dense, Math.Max(1, (int)Math.Round(0.5 * fps)), BrokenFrameDb);
                    worstTimes = Lowest(dense.Select((p, i) => (i / fps, p)), src.Duration, 3);
                    (floor, damage) = (BrokenWindowDb, $"PSNR {low:0.0} dB");
                }
                (full, worst) = (mean, low);
                // VMAF sees only brightness: the colour planes get their own floor (a rebuilt Dolby Vision 5 picture, all three).
                double colour = src.IsDolbyVisionOnly ? PicturePsnr(json) : ColourPsnr(json);
                _log($"  full-file check{(during is null ? "" : " during the encode")}: VMAF {full:0.00}, worst half second {damage}, colours PSNR {colour:0.0} dB, {frames} frames decoded cleanly");
                Require(low >= floor, $"Part of the new file is broken ({damage} in its worst half second)");
                Require(run < 2, $"The new file has {run} broken frames in a row");
                Require(colour >= MinColourPsnr, $"The new file's colours don't match the {(src.IsDolbyVisionOnly ? "Dolby Vision " : "")}original (PSNR {colour:0.0} dB)");
                if (full < _s.TargetVmaf - FullFileSlack)
                    throw new QualityCheckException($"Whole-file quality VMAF {full:0.0} is below the target {_s.TargetVmaf:0.#}", full.Value);
            }
            else
            {
                _log(remuxOnly ? "  checked: the picture is the original's, packet for packet" : $"  decode check: {frames} frames decoded cleanly");
            }

            // ---- subtitles: every event at the same time as in the source, and the made ones' words their files' ----
            if (subs.Count > 0)
            {
                await CompareAllSubtitlesAsync(subs, outSubs, o.VideoStart, srcSubs, src.VideoStart, ct);
                await CompareMadeTextAsync(subs, outSubs, work, ct);
            }
            return new Verdict(full, worst, frames, o, worstTimes);
        }
        finally
        {
            try { Directory.Delete(work, true); } catch { }
        }
    }

    static void Require(bool ok, string problem)
    {
        if (!ok) throw new InvalidOperationException(problem);
    }

    IEnumerable<string> Hw() => Encoders.DecodeArgs(_enc, _s.GpuDecode);

    /// <summary>
    /// Decodes every video and audio frame of the new file; copies its subtitle packets out for comparing. With
    /// <paramref name="pictureSeen"/> (every new frame was decoded cleanly as it was written, by the check during the encode)
    /// its picture is read packet by packet and its bytes held to the CRC-32s ffmpeg writes in it, its sound still decoded:
    /// a third decode of every frame on the card's decoders, beside the encode's two, held 8 4K encodes at p3 to ~480 frames
    /// a second instead of 645.
    /// </summary>
    /// <returns>The frames (packets when copied), and whether its picture was only copied.</returns>
    async Task<(long Frames, bool Copied)> DecodeCheckAsync(string output, MediaInfo o, string subsOut, double duration, CancellationToken ct, bool pictureSeen = false)
    {
        var modes = new List<string>();
        if (pictureSeen)
        {
            _progress("Reading the new file to check it…", -1);
            var crc = await Task.Run(() => MkvLayout.CheckCrcs(output, ct), ct);
            // Not what ffmpeg wrote: the disk or the PC's memory, not the original's fault (made again, no strike).
            if (crc is { } c && c.Bad >= 0) throw new NetworkCopyException($"The new file is damaged on the disk (its part at byte {c.Bad} doesn't match its CRC)");
            if (crc is null) _log("  the new file's CRCs can't be read, so its picture is decoded to check it");
            else modes.Add("copy");
        }
        if (Hw().Any()) modes.Add("gpu");
        modes.Add("cpu");
        foreach (var mode in modes)
        {
            bool gpu = mode == "gpu";
            _progress(mode == "copy" ? "Reading the new file to check it…" : "Decoding the new file to check it…", 0);
            long frames = 0;
            // -copyts: the copied subtitle packets keep the file's own timestamps.
            var args = new List<string> { "-hide_banner", "-nostdin", "-y", "-v", "error", "-progress", "pipe:1", "-nostats", "-copyts" };
            if (gpu) args.AddRange(Encoders.DecodeArgs(_enc, _s.GpuDecode, framesStayOnGpu: true));
            args.AddRange(new[] { "-i", output, "-map", "0:v:0", "-map", "0:a?" });
            if (mode == "copy") args.AddRange(new[] { "-c:v", "copy" });
            args.AddRange(new[] { "-f", "null", "-" });
            if (o.Subtitles.Count > 0) args.AddRange(new[] { "-map", "0:s", "-c", "copy", subsOut });
            var r = await Tools.RunAsync(Tools.FFmpeg!, args, ct, _s.LowPriority, line =>
            {
                if (line.StartsWith("frame=") && long.TryParse(line[6..], out var f)) frames = f;
                else if (line.StartsWith("out_time_us=") && long.TryParse(line[12..], out var us) && us > 0 && duration > 0)
                    _progress(mode == "copy" ? "Reading the new file to check it…" : "Decoding the new file to check it…", Math.Clamp(us / 1e6 / duration, 0, 1));
            });
            var errors = Errors(r.StdErr);
            if (r.ExitCode == 0 && errors.Count == 0)
            {
                Require(frames > 0, "The new file has no video frames");
                return (frames, mode == "copy");
            }
            if (mode == "copy")
            {
                _log("  reading the new file failed, decoding it to check it: " + r.Tail(2));
                continue;
            }
            if (gpu)
            {
                // The GPU decoder can be fussier than the file deserves: decide on the CPU.
                _log("  GPU decoding of the new file failed, checking it on the CPU: " + r.Tail(2));
                continue;
            }
            throw new InvalidOperationException("The new file has decoding errors: " + string.Join(" | ", errors.Take(3)));
        }
        throw new InvalidOperationException("unreachable");
    }

    /// <summary>Video packets in the file's first video stream, by reading all of it.</summary>
    static async Task<long> VideoPacketsAsync(string file, CancellationToken ct)
    {
        var r = await Tools.RunAsync(Tools.FFprobe!, new[] { "-v", "error", "-select_streams", "v:0", "-count_packets",
            "-show_entries", "stream=nb_read_packets", "-of", "csv=p=0", file }, ct);
        return r.ExitCode == 0 && long.TryParse(r.StdOut.Trim().Split('\n')[0].Trim().TrimEnd(','), out var n) ? n : -1;
    }

    /// <summary>The lines of a tool's error output that say something went wrong (not that the card's decoder fell back).</summary>
    internal static List<string> Errors(string stderr) =>
        stderr.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Where(l => !IsBenign(l)).ToList();

    /// <summary>Messages that are not damage (hardware decoder chatter).</summary>
    static bool IsBenign(string line) =>
        line.Contains("hwaccel", StringComparison.OrdinalIgnoreCase) || line.Contains("Failed setup for format cuda", StringComparison.OrdinalIgnoreCase);

    static readonly Regex Pooled = new(@"VMAF score: ([\d.]+)", RegexOptions.Compiled);

    /// <summary>
    /// VMAF of the new file against the source (through the same filters) over the whole length, every
    /// n-th frame. Returns the mean and the worst 2-second window.
    /// </summary>
    async Task<(double Mean, double Worst, int LowRun)> FullVmafAsync(Job job, string output, string? filter, int width,
        string log, CancellationToken ct)
    {
        var src = job.Media!;
        int sub = width > 2560 ? 8 : 4;
        bool dv = src.IsDolbyVisionOnly;
        // Dolby Vision 5 read plainly is IPT (purple and green): the reference is the mapped picture the encode was made from.
        var chain = (dv ? Encoders.DolbyVisionToHdr10("yuv420p10le") + "," : "") + (filter is null ? "" : filter + ",") + Transcoder.Align;
        var opts = $"model=version={Transcoder.VmafModel(width)}:n_threads={Transcoder.VmafThreads}:n_subsample={sub}" +
                   $":feature=name=psnr:log_fmt=json:log_path='{Transcoder.FilterPath(log)}'";
        foreach (bool gpu in Hw().Any() ? new[] { true, false } : new[] { false })
        {
            _progress("Scoring the whole new file against the original…", 0);
            var args = new List<string> { "-hide_banner", "-nostdin", "-y", "-v", "error", "-progress", "pipe:1", "-nostats", "-copyts" };
            args.AddRange(Transcoder.Devices(chain));
            if (gpu) args.AddRange(Hw());
            args.AddRange(new[] { "-i", output });
            if (gpu) args.AddRange(Hw());
            args.AddRange(new[] { "-i", job.Source, "-filter_complex",
                $"[0:v:0]{Transcoder.Align}[d];[1:{src.VideoIndex}]{chain}[r];[d][r]libvmaf={opts}[v]",
                "-map", "[v]", "-f", "null", "-" });
            var r = await Tools.RunAsync(Tools.FFmpeg!, args, ct, _s.LowPriority, line =>
            {
                // The scored stream is renumbered at 25 fps (Align), so its clock runs at 0.04 s per source frame.
                if (line.StartsWith("out_time_us=") && long.TryParse(line[12..], out var us) && us > 0 && src.Duration > 0)
                    _progress("Scoring the whole new file against the original…",
                        Math.Clamp(us / 1e6 / (src.Duration * FrameRate(src.FrameRate) * 0.04), 0, 1));
            });
            // ffmpeg ends "successfully" at a read error: a NAS blip isn't a bad encode.
            if (r.ExitCode == 0 && Transcoder.ReadError(r.StdErr) is { } readError)
                throw new InvalidOperationException("Couldn't read the files to the end (is the drive or network OK?): " + readError);
            if (r.ExitCode == 0 && File.Exists(log)) return Summarise(await File.ReadAllTextAsync(log, ct), sub, src);
            if (gpu)
            {
                _log("  the whole-file check failed with GPU decoding, scoring again with CPU decoding: " + r.Tail(2));
                continue;
            }
            throw new InvalidOperationException("Whole-file VMAF failed: " + r.Tail());
        }
        throw new InvalidOperationException("unreachable");
    }

    /// <summary>
    /// Mean over all scored frames, the worst mean over any half second of them, and the longest run of scored
    /// frames that are garbage (below <see cref="BrokenFrame"/>).
    /// </summary>
    internal static (double Mean, double Worst, int LowRun) Summarise(string json, int subsample, MediaInfo src)
    {
        using var doc = JsonDocument.Parse(json);
        var scores = doc.RootElement.GetProperty("frames").EnumerateArray()
            .Select(f => f.GetProperty("metrics").GetProperty("vmaf").GetDouble()).ToList();
        if (scores.Count == 0) throw new InvalidOperationException("Whole-file VMAF scored no frames");
        double mean = doc.RootElement.TryGetProperty("pooled_metrics", out var pooled)
            ? pooled.GetProperty("vmaf").GetProperty("mean").GetDouble() : scores.Average();
        var (worst, run) = Windows(scores, Math.Max(1, (int)Math.Round(0.5 * FrameRate(src.FrameRate) / subsample)), BrokenFrame);
        return (mean, worst, run);
    }

    /// <summary>The worst mean over any <paramref name="window"/> scores in a row, and the longest run below <paramref name="broken"/>.</summary>
    internal static (double Worst, int Run) Windows(IReadOnlyList<double> scores, int window, double broken)
    {
        double worst = double.MaxValue, sum = 0;
        int run = 0, longest = 0;
        for (int i = 0; i < scores.Count; i++)
        {
            sum += scores[i];
            if (i >= window) sum -= scores[i - window];
            if (i >= window - 1 || i == scores.Count - 1) worst = Math.Min(worst, sum / Math.Min(i + 1, window));
            run = scores[i] < broken ? run + 1 : 0;
            longest = Math.Max(longest, run);
        }
        return (worst, longest);
    }

    /// <summary>The mean VMAF of a check made during the encode (its log holds every <see cref="InlineCheck.Every"/>-th frame).</summary>
    internal static double InlineMean(string json)
    {
        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.GetProperty("frames").GetArrayLength() == 0) throw new InvalidOperationException("The check during the encode scored no frames");
        return doc.RootElement.GetProperty("pooled_metrics").GetProperty("vmaf").GetProperty("mean").GetDouble();
    }

    static readonly Regex PsnrY = new(@"\bpsnr_y:(inf|[\d.]+)", RegexOptions.Compiled);

    /// <summary>Every frame's luma PSNR from the psnr filter's stats file, in order (a frame identical to its reference: 100).</summary>
    internal static List<double> InlinePsnr(string stats) =>
        PsnrY.Matches(stats).Select(m => m.Groups[1].Value == "inf" ? 100 : double.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture)).ToList();

    /// <summary>The worst plane's mean PSNR (Y, Cb or Cr) in a libvmaf log scored with the psnr feature.</summary>
    internal static double PicturePsnr(string json) => Psnr(json, "psnr_y", "psnr_cb", "psnr_cr");

    /// <summary>The worse colour plane's mean PSNR (Cb or Cr): what VMAF never looks at.</summary>
    internal static double ColourPsnr(string json) => Psnr(json, "psnr_cb", "psnr_cr");

    static double Psnr(string json, params string[] planes)
    {
        using var doc = JsonDocument.Parse(json);
        var pooled = doc.RootElement.GetProperty("pooled_metrics");
        return planes.Min(p => pooled.GetProperty(p).GetProperty("mean").GetDouble());
    }

    /// <summary>
    /// Whether every picture in the original's first seconds carries its Dolby Vision mapping. ffmpeg drops an RPU it
    /// can't read with only a warning; the encode and the reference would then both stay unmapped (purple) and match.
    /// </summary>
    internal static async Task<bool> HasDolbyVisionFramesAsync(string path, CancellationToken ct)
    {
        var r = await Tools.RunAsync(Tools.FFprobe!, new[] { "-v", "error", "-select_streams", "v:0", "-read_intervals", "%+5",
            "-show_frames", "-show_entries", "frame=media_type:frame_side_data=side_data_type", "-of", "csv=p=0", path }, ct);
        var frames = r.StdOut.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return r.ExitCode == 0 && frames.Length > 0 && frames.All(f => f.Contains("Dolby Vision Metadata", StringComparison.Ordinal));
    }

    /// <summary>
    /// The moments (seconds) where the new file scored lowest, at least 20 s apart: where damage would be, for the
    /// AI's visual check.
    /// </summary>
    internal static List<double> WorstMoments(string json, MediaInfo src, int count)
    {
        var fps = FrameRate(src.FrameRate);
        using var doc = JsonDocument.Parse(json);
        return Lowest(doc.RootElement.GetProperty("frames").EnumerateArray()
            .Select(f => (f.GetProperty("frameNum").GetInt32() / fps, f.GetProperty("metrics").GetProperty("vmaf").GetDouble())), src.Duration, count);
    }

    /// <summary>The times of the <paramref name="count"/> lowest scores, at least 20 s apart.</summary>
    static List<double> Lowest(IEnumerable<(double Time, double Score)> scored, double duration, int count)
    {
        var picked = new List<double>();
        foreach (var f in scored.OrderBy(f => f.Score))
        {
            if (picked.All(t => Math.Abs(t - f.Time) >= Math.Min(20, duration / (count + 1)))) picked.Add(f.Time);
            if (picked.Count == count) break;
        }
        return picked;
    }

    internal static double FrameRate(string rate)
    {
        var parts = rate.Split('/');
        if (parts.Length == 2 && double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var n) &&
            double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var d) && d > 0 && n / d is > 1 and < 300)
            return n / d;
        return 24;
    }

    static List<SubOut> Copied(Job job) => (job.Subs ?? job.Plan!.Subtitles.Select(SubOut.From).ToList()).Where(s => s.SourceIndex is not null).ToList();

    /// <summary>Copies the source's subtitle streams that are kept as they are into a small file (text MKV can't hold, as SRT).</summary>
    static void AddSourceSubMaps(Job job, List<string> args, string srcSubs, int inputIndex)
    {
        var copied = Copied(job);
        if (copied.Count == 0) return;
        foreach (var s in copied) args.AddRange(new[] { "-map", $"{inputIndex}:{s.SourceIndex}" });
        args.AddRange(new[] { "-c", "copy" });
        for (int i = 0; i < copied.Count; i++)
            if (copied[i].ToSrt) args.AddRange(new[] { $"-c:s:{i}", "srt" });
        args.Add(srcSubs);
    }

    /// <summary>A remux reads no video: just the subtitle packets of the new file, for the timing comparison.</summary>
    async Task<long> CopySubsAsync(string output, MediaInfo o, string subsOut, CancellationToken ct)
    {
        if (o.Subtitles.Count == 0) return 0;
        var r = await Tools.RunAsync(Tools.FFmpeg!, new[] { "-hide_banner", "-nostdin", "-y", "-v", "error", "-copyts", "-i", output,
            "-map", "0:s", "-c", "copy", subsOut }, ct, _s.LowPriority);
        if (r.ExitCode != 0) throw new InvalidOperationException("Could not read the new file's subtitles: " + r.Tail());
        return 0;
    }

    /// <summary>Copied tracks must match the source event for event; tracks made here must match their own files.</summary>
    async Task CompareAllSubtitlesAsync(List<SubOut> subs, string outSubs, double outStart, string srcSubs, double srcStart, CancellationToken ct)
    {
        _progress("Comparing subtitle timings…", -1);
        var output = Shift(await PacketTimesAsync(outSubs, ct), -outStart);
        var source = Shift(await PacketTimesAsync(srcSubs, ct), -srcStart);
        int k = 0;
        for (int i = 0; i < subs.Count; i++)
        {
            List<double> want;
            // A copied track moved as a whole (picture subtitles early or late against the speech) is where it was moved to.
            if (subs[i].SourceIndex is not null) want = (source.GetValueOrDefault(k++) ?? new()).Select(t => t + subs[i].Offset).ToList();
            else want = (await PacketTimesAsync(subs[i].File!, ct)).GetValueOrDefault(0)?.Select(t => t - srcStart).ToList() ?? new();
            var got = output.GetValueOrDefault(i) ?? new();
            Require(got.Count == want.Count, $"Subtitle track {i + 1} has {got.Count} events, expected {want.Count}");
            for (int e = 0; e < got.Count; e++)
                Require(Math.Abs(got[e] - want[e]) <= 0.002, $"Subtitle track {i + 1} is out of sync at event {e + 1} ({got[e]:0.000}s vs {want[e]:0.000}s)");
        }
    }

    /// <summary>
    /// A made track's lines in the new file are its file's, word for word (not only as many, at the same times): the subtitle
    /// files next to the video are deleted on the strength of it. Both are read the same way, ffmpeg copying the lines out as
    /// it copied them in, and compared in time order.
    /// </summary>
    async Task CompareMadeTextAsync(List<SubOut> subs, string outSubs, string work, CancellationToken ct)
    {
        for (int i = 0; i < subs.Count; i++)
        {
            if (subs[i].File is not { } made) continue;
            var ext = subs[i].ToSrt ? ".srt" : Path.GetExtension(made).ToLowerInvariant();
            var want = await LinesAsync(made, 0, subs[i].ToSrt ? "srt" : "copy", Path.Combine(work, $"made-{i}{ext}"), ct);
            var got = await LinesAsync(outSubs, i, "copy", Path.Combine(work, $"out-{i}{ext}"), ct);
            int bad = Enumerable.Range(0, Math.Max(want.Count, got.Count)).FirstOrDefault(k => k >= want.Count || k >= got.Count || want[k] != got[k], -1);
            Require(bad < 0, $"Subtitle track {i + 1}'s text isn't its file's (line {bad + 1} of {want.Count})");
        }
    }

    async Task<List<string>> LinesAsync(string file, int track, string codec, string to, CancellationToken ct)
    {
        var r = await Tools.RunAsync(Tools.FFmpeg!, new[] { "-hide_banner", "-nostdin", "-y", "-v", "error", "-i", file,
            "-map", $"0:s:{track}", "-c:s", codec, to }, ct, _s.LowPriority);
        if (r.ExitCode != 0) throw new InvalidOperationException("Could not read the subtitles' text: " + r.Tail());
        return SubtitleDoc.Load(to).Events.OrderBy(e => e.Start).ThenBy(e => e.Text, StringComparer.Ordinal).Select(e => e.Text).ToList();
    }

    async Task ExtractSourceSubsAsync(Job job, string srcSubs, CancellationToken ct)
    {
        if (Copied(job).Count == 0) return;
        var args = new List<string> { "-hide_banner", "-nostdin", "-y", "-v", "error", "-copyts", "-i", job.Source };
        AddSourceSubMaps(job, args, srcSubs, inputIndex: 0);
        var r = await Tools.RunAsync(Tools.FFmpeg!, args, ct, _s.LowPriority);
        if (r.ExitCode != 0) throw new InvalidOperationException("Could not read the source's subtitles: " + r.Tail());
        if (Transcoder.ReadError(r.StdErr) is { } readError)
            throw new InvalidOperationException("Couldn't read the files to the end (is the drive or network OK?): " + readError);
    }

    /// <summary>
    /// Same number of subtitle events per track, each at the same time relative to the picture (to the millisecond
    /// Matroska stores). Relative, because remuxing may move a whole file's timeline by a few milliseconds.
    /// </summary>
    internal async Task CompareSubtitlesAsync(string outSubs, double outVideoStart, string srcSubs, double srcVideoStart, int tracks, CancellationToken ct)
    {
        _progress("Comparing subtitle timings…", -1);
        var a = Shift(await PacketTimesAsync(outSubs, ct), -outVideoStart);
        var b = Shift(await PacketTimesAsync(srcSubs, ct), -srcVideoStart);
        for (int i = 0; i < tracks; i++)
        {
            var x = a.GetValueOrDefault(i) ?? new();
            var y = b.GetValueOrDefault(i) ?? new();
            Require(x.Count == y.Count, $"Subtitle track {i + 1} has {x.Count} events, the source has {y.Count}");
            for (int k = 0; k < x.Count; k++)
                Require(Math.Abs(x[k] - y[k]) <= 0.002, $"Subtitle track {i + 1} is out of sync at event {k + 1} ({x[k]:0.000}s vs {y[k]:0.000}s)");
        }
    }

    static Dictionary<int, List<double>> Shift(Dictionary<int, List<double>> d, double by) =>
        d.ToDictionary(kv => kv.Key, kv => kv.Value.Select(t => t + by).ToList());

    static async Task<Dictionary<int, List<double>>> PacketTimesAsync(string file, CancellationToken ct)
    {
        var d = new Dictionary<int, List<double>>();
        if (!File.Exists(file)) return d;
        var r = await Tools.RunAsync(Tools.FFprobe!, new[] { "-v", "error", "-show_entries", "packet=stream_index,pts_time",
            "-of", "csv=p=0", file }, ct);
        if (r.ExitCode != 0) throw new InvalidOperationException("Could not read subtitle timings: " + r.Tail(2));
        foreach (var line in r.StdOut.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var p = line.Split(',');
            if (p.Length < 2 || !int.TryParse(p[0], out var s) ||
                !double.TryParse(p[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var t)) continue;
            (d.TryGetValue(s, out var list) ? list : d[s] = new()).Add(t);
        }
        foreach (var l in d.Values) l.Sort();
        return d;
    }
}
