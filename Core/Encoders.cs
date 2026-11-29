namespace Any2Hevc;

/// <summary>Which HEVC encoder does the work. Stored as numbers in settings.json: keep the existing values.</summary>
public enum EncoderKind { X265 = 0, Nvenc = 1, Amf = 2, Qsv = 3, Auto = 9 }

/// <summary>
/// The HEVC Main10 encoders the app can use: x265 on the CPU, or the GPU's own (NVIDIA NVENC, AMD AMF, Intel QSV).
/// Each has its own quality scale; higher always means smaller and worse, so the quality search works the same.
/// </summary>
public static class Encoders
{
    /// <summary>Hardware encoders tried for Auto, fastest-per-quality first.</summary>
    static readonly EncoderKind[] AutoOrder = { EncoderKind.Nvenc, EncoderKind.Qsv, EncoderKind.Amf };

    public static string FfmpegName(EncoderKind e) => e switch
    {
        EncoderKind.Nvenc => "hevc_nvenc",
        EncoderKind.Amf => "hevc_amf",
        EncoderKind.Qsv => "hevc_qsv",
        _ => "libx265",
    };

    public static string QualityName(EncoderKind e) => e switch
    {
        EncoderKind.X265 => "CRF",
        EncoderKind.Nvenc => "CQ",
        EncoderKind.Amf => "QP",
        EncoderKind.Qsv => "ICQ",
        _ => "Q",
    };

    public static string DisplayName(EncoderKind e) => e switch
    {
        EncoderKind.X265 => "x265 (CPU)",
        EncoderKind.Nvenc => "NVIDIA NVENC",
        EncoderKind.Amf => "AMD AMF",
        EncoderKind.Qsv => "Intel Quick Sync",
        _ => "Automatic",
    };

    /// <summary>Search range; higher is smaller and worse.</summary>
    public static (int Min, int Max) Range(EncoderKind e) => e switch
    {
        EncoderKind.X265 => (14, 32),
        EncoderKind.Nvenc => (16, 38),
        _ => (16, 36),
    };

    public static bool IsHardware(EncoderKind e) => e is EncoderKind.Nvenc or EncoderKind.Amf or EncoderKind.Qsv;

    /// <summary>Its place in Automatic's order: lower is what Automatic takes first (x265 last).</summary>
    public static int Rank(EncoderKind e) => Array.IndexOf(AutoOrder, e) is >= 0 and var i ? i : AutoOrder.Length;

    /// <summary>
    /// The encoder to use: the chosen one if this PC can run it, for Auto the first GPU encoder that works, else x265.
    /// Null when the chosen GPU encoder doesn't work here (the caller says so instead of silently switching).
    /// </summary>
    public static async Task<EncoderKind?> ResolveAsync(EncoderKind chosen)
    {
        if (chosen == EncoderKind.X265) return EncoderKind.X265;
        if (chosen != EncoderKind.Auto) return await WorksAsync(chosen) ? chosen : null;
        foreach (var e in AutoOrder)
            if (await WorksAsync(e)) return e;
        return EncoderKind.X265;
    }

    public static Task<bool> WorksAsync(EncoderKind e) => e switch
    {
        EncoderKind.X265 => Tools.EncoderWorksAsync("libx265", new[] { "-x265-params", "log-level=error" }),
        EncoderKind.Amf => AmfWorksAsync(),
        _ => Tools.EncoderWorksAsync(FfmpegName(e)),
    };

    /// <summary>
    /// AMD's pre-analysis (more quality for the bits) isn't on every AMD chip: the Radeon graphics of a Ryzen 7 9800X3D
    /// encode HEVC 10-bit but refuse it (Init fails with error 4), so every encode with it failed there. Set by the test.
    /// </summary>
    internal static volatile bool AmfPreanalysis = true;

    static async Task<bool> AmfWorksAsync()
    {
        if (await Tools.EncoderWorksAsync("hevc_amf", new[] { "-preanalysis", "true" })) return AmfPreanalysis = true;
        bool plain = await Tools.EncoderWorksAsync("hevc_amf");
        if (plain) AmfPreanalysis = false;
        return plain;
    }

    /// <summary>
    /// Dolby Vision profile 5 has no HDR10 layer: its picture is IPT (purple and green when read as YCbCr). libplacebo
    /// applies the RPU on the GPU and gives plain HDR10 (PQ, BT.2020). Needs <see cref="VulkanFilterDevice"/> before the
    /// input. <paramref name="pixFmt"/>: p010le for the encoders, yuv420p10le for libvmaf.
    /// </summary>
    public static string DolbyVisionToHdr10(string pixFmt) =>
        $"libplacebo=apply_dolbyvision=1:colorspace=bt2020nc:color_primaries=bt2020:color_trc=smpte2084:range=tv:format={pixFmt}";

    /// <summary>Global options that give libplacebo its Vulkan device (any GPU vendor).</summary>
    public static readonly string[] VulkanFilterDevice = { "-init_hw_device", "vulkan=vk", "-filter_hw_device", "vk" };

    /// <summary>Global options that give the sharpening on an NVIDIA card its OpenCL device (a PC with AMD graphics too has
    /// two platforms, and ffmpeg takes neither unasked).</summary>
    public static readonly string[] OpenClFilterDevice = { "-init_hw_device", "opencl=ocl:,platform_vendor=NVIDIA", "-filter_hw_device", "ocl" };

    /// <summary>
    /// Global options for one CUDA context for an NVENC encode that checks itself: its decoder (with "-hwaccel_device cu"),
    /// encoder, read-back and the filters on the card. Each made its own before (4K: 3.1 GB on the card, now 2.0).
    /// </summary>
    public static readonly string[] SharedCuda = { "-init_hw_device", "cuda=cu", "-filter_hw_device", "cu" };

    /// <summary>
    /// Input options that decode on the same GPU (frames come back to system memory, so CPU filters still work).
    /// <paramref name="framesStayOnGpu"/>: nothing on the CPU reads the pictures (a decode-only check), so they aren't copied back.
    /// </summary>
    public static IEnumerable<string> DecodeArgs(EncoderKind e, bool gpuDecode, bool framesStayOnGpu = false) =>
        !gpuDecode || e != EncoderKind.Nvenc ? Array.Empty<string>()
        : framesStayOnGpu ? new[] { "-hwaccel", "cuda", "-hwaccel_output_format", "cuda" } : new[] { "-hwaccel", "cuda" };

    /// <summary>
    /// Encoder options for the first output video stream: HEVC Main10 (10-bit 4:2:0), plays on every HEVC device
    /// made in the last decade and needed for HDR. HDR10 metadata (mastering display, light level) is passed
    /// through by ffmpeg from the source frames; Dolby Vision RPUs are not written (plain HDR10 out).
    /// </summary>
    public static List<string> VideoArgs(EncoderKind e, int q, AppSettings s, MediaInfo m)
    {
        var a = new List<string>();
        switch (e)
        {
            case EncoderKind.X265:
                var x265 = "log-level=error";
                if (s.ProtectDarkScenes) x265 += ":aq-mode=3";
                if (s.X265Tune is "animation" or "grain") x265 += ":tune=" + s.X265Tune;
                // HDR10: QP tuned for PQ, and the metadata repeated with every keyframe so seeking players keep it.
                if (m.ColorTransfer == "smpte2084") x265 += ":hdr10-opt=1:repeat-headers=1";
                a.AddRange(new[] { "-c:v:0", "libx265", "-preset:v:0", s.X265Preset, "-crf:v:0", Tools.Str(q),
                    "-pix_fmt:v:0", "yuv420p10le", "-profile:v:0", "main10", "-dolbyvision:v:0", "0", "-x265-params:v:0", x265 });
                break;
            case EncoderKind.Nvenc:
                // Left to itself NVENC holds near 20 Mbps whatever the CQ: a grainy 4K film stayed at VMAF 93.8 from CQ 27
                // down to 18. Peaks may reach twice the source's average rate, which what played the source can play
                // (at most 1 Gbps: ffmpeg's buffer size, twice the peak, is a 32-bit number).
                long source = m.VideoBitrate > 0 ? m.VideoBitrate : m.Duration > 0 ? (long)(m.Size * 8 / m.Duration) : 0;
                long peak = Math.Clamp(2 * source, 20_000_000, 1_000_000_000);
                a.AddRange(new[] { "-c:v:0", "hevc_nvenc", "-preset:v:0", s.NvencPreset, "-tune:v:0", "hq",
                    "-rc:v:0", "vbr", "-cq:v:0", Tools.Str(q), "-b:v:0", "0", "-maxrate:v:0", Tools.Str(peak), "-bufsize:v:0", Tools.Str(2 * peak),
                    // No second pass: at VMAF 95 it saved nothing on four of his films' samples (p7 and p4), and took a fifth
                    // to a quarter of the speed.
                    "-multipass:v:0", "disabled",
                    // 16 frames ahead, not 32: the same bytes at VMAF 95 on four of his films' samples (291.3 MB against
                    // 291.4), 6% faster at 1080p (12 at once with the check 1,198 frames a second against 1,126, measured
                    // back to back), the same at 4K. Temporal AQ costs no speed, and without it a sample needed 9% more.
                    "-spatial-aq:v:0", "1", "-temporal-aq:v:0", "1", "-rc-lookahead:v:0", "16",
                    "-bf:v:0", "4", "-b_ref_mode:v:0", "middle", "-pix_fmt:v:0", "p010le", "-profile:v:0", "main10" });
                if (s.ProtectDarkScenes) a.AddRange(new[] { "-aq-strength:v:0", "12" }); // default 8
                break;
            case EncoderKind.Amf:
                a.AddRange(new[] { "-c:v:0", "hevc_amf", "-usage:v:0", "transcoding", "-quality:v:0", "quality",
                    "-rc:v:0", "cqp", "-qp_i:v:0", Tools.Str(Math.Max(0, q - 2)), "-qp_p:v:0", Tools.Str(q),
                    "-pix_fmt:v:0", "p010le", "-profile:v:0", "main10" });
                if (AmfPreanalysis) a.AddRange(new[] { "-preanalysis:v:0", "true" });
                if (s.ProtectDarkScenes) a.AddRange(new[] { "-vbaq:v:0", "true" });
                break;
            case EncoderKind.Qsv:
                a.AddRange(new[] { "-c:v:0", "hevc_qsv", "-preset:v:0", "veryslow", "-global_quality:v:0", Tools.Str(q),
                    "-look_ahead_depth:v:0", "40", "-extbrc:v:0", "1", "-pix_fmt:v:0", "p010le", "-profile:v:0", "main10" });
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(e), "Resolve the encoder first");
        }
        return a;
    }
}
