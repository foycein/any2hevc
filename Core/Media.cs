using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Any2Hevc;

public sealed class AudioTrack
{
    /// <summary>Absolute stream index in the file.</summary>
    public int Index { get; set; }
    public string Codec { get; set; } = "";
    /// <summary>e.g. "DTS-HD MA", "DTS:X" (ffprobe's profile).</summary>
    public string Profile { get; set; } = "";
    public string Language { get; set; } = "";
    public string Title { get; set; } = "";
    public int Channels { get; set; }
    public string ChannelLayout { get; set; } = "";
    public long BitRate { get; set; }
    public int SampleRate { get; set; }
    public bool Default { get; set; }
    public bool Comment { get; set; }
    public bool VisualImpaired { get; set; }
    public bool HearingImpaired { get; set; }
    public bool Dub { get; set; }
    public bool Original { get; set; }
    /// <summary>First timestamp (seconds), for sync checks.</summary>
    public double Start { get; set; }

    /// <summary>The language from the tag, or from the title when untagged.</summary>
    [JsonIgnore] public string Lang => Languages.OfTrack(Language, Title);

    static readonly HashSet<string> LosslessCodecs = new(StringComparer.OrdinalIgnoreCase)
        { "truehd", "mlp", "flac", "alac", "wavpack", "tta", "ape", "s302m" };

    /// <summary>Lossless (or near: DTS-HD High Resolution) and so worth shrinking.</summary>
    [JsonIgnore]
    public bool IsLossless =>
        LosslessCodecs.Contains(Codec) || Codec.StartsWith("pcm_", StringComparison.OrdinalIgnoreCase) ||
        (Codec.Equals("dts", StringComparison.OrdinalIgnoreCase) &&
         (Profile.Contains("MA", StringComparison.OrdinalIgnoreCase) || Profile.Contains("DTS:X", StringComparison.OrdinalIgnoreCase) ||
          Profile.Contains("HRA", StringComparison.OrdinalIgnoreCase) || Profile.Contains("High Resolution", StringComparison.OrdinalIgnoreCase)));
}

public sealed class SubtitleTrack
{
    public int Index { get; set; }
    public string Codec { get; set; } = "";
    public string Language { get; set; } = "";
    public string Title { get; set; } = "";
    public bool Default { get; set; }
    public bool Forced { get; set; }
    public bool HearingImpaired { get; set; }
    public bool Comment { get; set; }
    /// <summary>Number of subtitle events when the container says (Matroska statistics tags); 0 if unknown.</summary>
    public long Events { get; set; }
    public double Start { get; set; }

    [JsonIgnore] public string Lang => Languages.OfTrack(Language, Title);

    static readonly HashSet<string> Bitmap = new(StringComparer.OrdinalIgnoreCase)
        { "hdmv_pgs_subtitle", "dvd_subtitle", "dvb_subtitle", "xsub" };

    [JsonIgnore] public bool IsBitmap => Bitmap.Contains(Codec);
    [JsonIgnore] public bool IsStyled => Codec is "ass" or "ssa";
}

public sealed class AttachmentInfo
{
    public int Index { get; set; }
    public string FileName { get; set; } = "";
    public string MimeType { get; set; } = "";

    [JsonIgnore]
    public bool IsFont =>
        MimeType.Contains("font", StringComparison.OrdinalIgnoreCase) ||
        MimeType.Contains("opentype", StringComparison.OrdinalIgnoreCase) ||
        MimeType.Contains("truetype", StringComparison.OrdinalIgnoreCase) ||
        Path.GetExtension(FileName).ToLowerInvariant() is ".ttf" or ".otf" or ".ttc" or ".woff" or ".woff2";
}

/// <summary>The file holds only zero bytes (a download that never finished): reading it again won't help.</summary>
public sealed class EmptyFileException() : InvalidOperationException("The file is empty (only zero bytes): download it again");

/// <summary>What ffprobe says about a file; cached in the history so rescans don't re-probe.</summary>
public sealed class MediaInfo
{
    /// <summary>Bumped when probing learns new fields; older cached results are probed again.</summary>
    public const int CurrentProbeVersion = 4;
    public int ProbeVersion { get; set; }

    public double Duration { get; set; }
    /// <summary>The container's first timestamp (seconds): ffmpeg moves every input to start at 0 from here.</summary>
    public double StartTime { get; set; }
    public long Size { get; set; }
    public string Format { get; set; } = "";
    /// <summary>The container's title tag (often a release name).</summary>
    public string Title { get; set; } = "";

    /// <summary>Absolute stream index of the main video (cover art is skipped).</summary>
    public int VideoIndex { get; set; }
    public string VideoCodec { get; set; } = "";
    public string VideoProfile { get; set; } = "";
    public int Width { get; set; }
    public int Height { get; set; }
    public string PixFmt { get; set; } = "";
    public int BitDepth { get; set; }
    public string ColorRange { get; set; } = "";
    public string ColorPrimaries { get; set; } = "";
    public string ColorTransfer { get; set; } = "";
    public string ColorSpace { get; set; } = "";
    public string FrameRate { get; set; } = "";
    /// <summary>The video's first timestamp (seconds); sync checks compare other tracks against it.</summary>
    public double VideoStart { get; set; }
    public bool Interlaced { get; set; }
    public bool DolbyVision { get; set; }
    /// <summary>Dolby Vision profile (5, 7, 8...); 0 when not Dolby Vision or not stated.</summary>
    public int DvProfile { get; set; }
    /// <summary>Static HDR10 metadata present (mastering display / content light level), read from the first frame.</summary>
    public bool HasMasteringDisplay { get; set; }
    public bool HasContentLight { get; set; }
    /// <summary>Source video bitrate in bits/s, 0 when the container doesn't say.</summary>
    public long VideoBitrate { get; set; }
    /// <summary>The video stream's own length in seconds (0 = unknown): the container's can include longer audio.</summary>
    public double VideoDuration { get; set; }
    /// <summary>The video stream's frame count from the container (0 = unknown or not trustworthy).</summary>
    public long VideoFrames { get; set; }
    /// <summary>Other real video streams (extra angles etc.), cover art not counted.</summary>
    public int ExtraVideoStreams { get; set; }
    public int CoverArt { get; set; }
    public int DataStreams { get; set; }
    public int Chapters { get; set; }

    public List<AudioTrack> Audio { get; set; } = new();
    public List<SubtitleTrack> Subtitles { get; set; } = new();
    public List<AttachmentInfo> Attachments { get; set; } = new();

    [JsonIgnore] public int AudioStreams => Audio.Count;
    [JsonIgnore] public List<string> SubtitleCodecs => Subtitles.Select(s => s.Codec).ToList();

    /// <summary>Carries this app's container tag, i.e. it is one of our own encodes.</summary>
    public bool EncodedByUs { get; set; }
    /// <summary>The rules version our tag records (0: an encode from before rules were versioned).</summary>
    public int RulesVersion { get; set; }
    /// <summary>Container tag written on every encode (value: the CRF / CQ used and the rules version).</summary>
    public const string OurTag = "ANY2HEVC";
    /// <summary>All tags that mark our encodes: this app was called PlexHevc before, and its encodes say so.</summary>
    static readonly string[] OurTags = { OurTag, "PLEXHEVC" };

    [JsonIgnore] public bool IsHdr => ColorTransfer is "smpte2084" or "arib-std-b67";
    [JsonIgnore] public bool IsHlg => ColorTransfer == "arib-std-b67";
    [JsonIgnore] public string Resolution => Width == 0 ? "" : $"{Width}x{Height}";

    /// <summary>
    /// Dolby Vision profile 5 has no HDR10 base layer: decoded without Dolby Vision its colours are wrong (purple
    /// and green), so its picture is mapped to HDR10 first (<see cref="Encoders.DolbyVisionToHdr10"/>).
    /// </summary>
    [JsonIgnore] public bool IsDolbyVisionOnly => DolbyVision && (DvProfile == 5 || (DvProfile == 0 && ColorSpace is "" or "unknown" && !IsHdr));

    /// <summary>This file as its picture is encoded: Dolby Vision 5 as the plain HDR10 the mapping makes of it.</summary>
    public MediaInfo AsEncoded()
    {
        if (!IsDolbyVisionOnly) return this;
        var c = (MediaInfo)MemberwiseClone();
        (c.ColorPrimaries, c.ColorTransfer, c.ColorSpace, c.ColorRange) = ("bt2020", "smpte2084", "bt2020nc", "tv");
        return c;
    }

    public static async Task<MediaInfo> ProbeAsync(string path, CancellationToken ct)
    {
        var r = await Tools.RunAsync(Tools.FFprobe!,
            new[] { "-v", "error", "-print_format", "json", "-show_format", "-show_streams", "-show_chapters", path }, ct);
        if (r.ExitCode != 0 && OnlyZeros(path)) throw new EmptyFileException();
        if (r.ExitCode != 0) throw new InvalidOperationException("ffprobe: " + r.Tail(2));

        var m = Parse(r.StdOut);
        if (m.Size == 0) m.Size = new FileInfo(path).Length;

        // HDR10 static metadata usually lives in the stream's SEI, not the container: read it from the first frame. So
        // does Dolby Vision: a remux that lost the container's record (TS, old muxers) leaves 10-bit HEVC with no colour tags.
        if ((m.IsHdr && !(m.HasMasteringDisplay && m.HasContentLight)) ||
            (m.VideoCodec == "hevc" && m.BitDepth == 10 && !m.DolbyVision && m.ColorTransfer is "" or "unknown"))
            await ReadFirstFrameAsync(m, path, ct);
        return m;
    }

    /// <summary>
    /// Whether the first picture carries Dolby Vision (an RPU) whatever the container says: an older remux (a Tdarr flow)
    /// lost its record but kept its HDR10 tags, so <see cref="ProbeAsync"/> didn't look. Unreadable counts as yes.
    /// </summary>
    public static async Task<bool> HasDolbyVisionFrameAsync(string path, int videoIndex, CancellationToken ct)
    {
        var m = new MediaInfo { VideoIndex = videoIndex };
        return !await ReadFirstFrameAsync(m, path, ct) || m.DolbyVision;
    }

    /// <summary>The first picture's side data (HDR10 static metadata, Dolby Vision) into <paramref name="m"/>; false if unreadable.</summary>
    static async Task<bool> ReadFirstFrameAsync(MediaInfo m, string path, CancellationToken ct)
    {
        var f = await Tools.RunAsync(Tools.FFprobe!, new[] { "-v", "error", "-print_format", "json", "-select_streams",
            $"{m.VideoIndex}", "-read_intervals", "%+#1", "-show_frames", "-show_entries", "frame=side_data_list", path }, ct);
        if (f.ExitCode == 0) ReadFrameSideData(m, f.StdOut);
        return f.ExitCode == 0;
    }

    /// <summary>Builds the info from ffprobe's JSON (-show_format -show_streams -show_chapters).</summary>
    public static MediaInfo Parse(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        var m = new MediaInfo { ProbeVersion = CurrentProbeVersion };
        if (root.TryGetProperty("format", out var fmt))
        {
            m.Duration = Num(fmt, "duration");
            m.StartTime = Num(fmt, "start_time");
            m.Size = (long)Num(fmt, "size");
            m.Format = Str(fmt, "format_name");
            if (fmt.TryGetProperty("tags", out var ftags))
            {
                foreach (var t in ftags.EnumerateObject())
                {
                    if (t.Name.Equals("title", StringComparison.OrdinalIgnoreCase)) m.Title = t.Value.GetString() ?? "";
                    if (OurTags.Contains(t.Name, StringComparer.OrdinalIgnoreCase))
                    {
                        m.EncodedByUs = true;
                        m.RulesVersion = Math.Max(m.RulesVersion, RulesIn(t.Value.GetString()));
                    }
                }
            }
        }
        if (root.TryGetProperty("chapters", out var ch)) m.Chapters = ch.GetArrayLength();

        bool haveVideo = false;
        foreach (var s in root.GetProperty("streams").EnumerateArray())
        {
            var index = (int)Num(s, "index");
            var tags = s.TryGetProperty("tags", out var tg) ? tg : default;
            switch (Str(s, "codec_type"))
            {
                case "video" when IsCoverArt(s):
                    m.CoverArt++;
                    break;
                case "video" when haveVideo:
                    m.ExtraVideoStreams++;
                    break;
                case "video":
                    haveVideo = true;
                    m.VideoIndex = index;
                    m.VideoCodec = Str(s, "codec_name");
                    m.VideoProfile = Str(s, "profile");
                    m.Width = (int)Num(s, "width");
                    m.Height = (int)Num(s, "height");
                    m.PixFmt = Str(s, "pix_fmt");
                    m.BitDepth = (int)Num(s, "bits_per_raw_sample") is > 0 and var bd ? bd : DepthOf(m.PixFmt);
                    m.ColorRange = Str(s, "color_range");
                    m.ColorPrimaries = Str(s, "color_primaries");
                    m.ColorTransfer = Str(s, "color_transfer");
                    m.ColorSpace = Str(s, "color_space");
                    m.FrameRate = Str(s, "r_frame_rate");
                    m.VideoStart = Num(s, "start_time");
                    m.Interlaced = Str(s, "field_order") is "tt" or "bb" or "tb" or "bt";
                    m.VideoBitrate = (long)Num(s, "bit_rate");
                    if (m.VideoBitrate == 0 && tags.ValueKind == JsonValueKind.Object)
                        m.VideoBitrate = (long)(Num(tags, "BPS") is > 0 and var bps ? bps : Num(tags, "BPS-eng"));
                    if (s.TryGetProperty("side_data_list", out var sd))
                    {
                        foreach (var d in sd.EnumerateArray())
                        {
                            var type = Str(d, "side_data_type");
                            if (type.Contains("DOVI"))
                            {
                                m.DolbyVision = true;
                                m.DvProfile = (int)Num(d, "dv_profile");
                            }
                            if (type.Contains("Mastering display")) m.HasMasteringDisplay = true;
                            if (type.Contains("Content light level")) m.HasContentLight = true;
                        }
                    }
                    if (m.Duration == 0) m.Duration = Num(s, "duration");
                    m.VideoDuration = Num(s, "duration") is > 0 and var vd ? vd : TagDuration(tags);
                    long frames = (long)Num(s, "nb_frames");
                    if (frames == 0 && tags.ValueKind == JsonValueKind.Object)
                        frames = (long)(Num(tags, "NUMBER_OF_FRAMES") is > 0 and var nf ? nf : Num(tags, "NUMBER_OF_FRAMES-eng"));
                    // Muxers' statistics can be stale (copied from an older version of the file): trusted only when
                    // they agree with the length and frame rate.
                    double fps = RateOf(m.FrameRate), len = m.VideoDuration > 0 ? m.VideoDuration : m.Duration;
                    m.VideoFrames = frames > 0 && fps > 0 && len > 0 && Math.Abs(frames - len * fps) <= Math.Max(3, len * fps * 0.01) ? frames : 0;
                    break;
                case "audio":
                    m.Audio.Add(new AudioTrack
                    {
                        Index = index,
                        Codec = Str(s, "codec_name"),
                        Profile = Str(s, "profile"),
                        Language = TagStr(tags, "language"),
                        Title = TagStr(tags, "title"),
                        Channels = (int)Num(s, "channels"),
                        ChannelLayout = Str(s, "channel_layout"),
                        BitRate = (long)Num(s, "bit_rate") is > 0 and var abr ? abr : (long)Num(tags, "BPS"),
                        SampleRate = (int)Num(s, "sample_rate"),
                        Default = Disposition(s, "default"),
                        Comment = Disposition(s, "comment"),
                        VisualImpaired = Disposition(s, "visual_impaired"),
                        HearingImpaired = Disposition(s, "hearing_impaired"),
                        Dub = Disposition(s, "dub"),
                        Original = Disposition(s, "original"),
                        Start = Num(s, "start_time"),
                    });
                    break;
                case "subtitle":
                    m.Subtitles.Add(new SubtitleTrack
                    {
                        Index = index,
                        Codec = Str(s, "codec_name"),
                        Language = TagStr(tags, "language"),
                        Title = TagStr(tags, "title"),
                        Default = Disposition(s, "default"),
                        Forced = Disposition(s, "forced"),
                        HearingImpaired = Disposition(s, "hearing_impaired"),
                        Comment = Disposition(s, "comment"),
                        Events = (long)(Num(tags, "NUMBER_OF_FRAMES") is > 0 and var n ? n : Num(tags, "NUMBER_OF_FRAMES-eng")),
                        Start = Num(s, "start_time"),
                    });
                    break;
                case "attachment":
                    m.Attachments.Add(new AttachmentInfo
                    {
                        Index = index,
                        FileName = TagStr(tags, "filename"),
                        MimeType = TagStr(tags, "mimetype"),
                    });
                    break;
                case "data":
                    m.DataStreams++;
                    break;
            }
        }
        return m;
    }

    /// <summary>
    /// A download that was never filled in: its first 1 MB and 64 KB at 8 points through the rest are all zero bytes.
    /// False when it can't be read.
    /// </summary>
    internal static bool OnlyZeros(string path)
    {
        try
        {
            using var f = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var buf = new byte[1 << 20];
            for (int i = 0; i <= 8; i++)
            {
                f.Position = f.Length * i / 9;
                var part = buf.AsSpan(0, i == 0 ? buf.Length : 64 << 10);
                if (part[..f.ReadAtLeast(part, part.Length, throwOnEndOfStream: false)].ContainsAnyExcept((byte)0)) return false;
            }
            return true;
        }
        catch { return false; }
    }

    static void ReadFrameSideData(MediaInfo m, string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("frames", out var frames)) return;
            foreach (var f in frames.EnumerateArray())
            {
                if (!f.TryGetProperty("side_data_list", out var sd)) continue;
                foreach (var d in sd.EnumerateArray())
                {
                    var type = Str(d, "side_data_type");
                    if (type.Contains("Mastering display")) m.HasMasteringDisplay = true;
                    if (type.Contains("Content light level")) m.HasContentLight = true;
                    if (type.Contains("Dolby Vision")) m.DolbyVision = true;
                }
            }
        }
        catch (JsonException) { }
    }

    /// <summary>The rules version in our tag's value, e.g. "CQ 24, rules 2" → 2; older values have none (0).</summary>
    static int RulesIn(string? value)
    {
        if (value is null) return 0;
        var i = value.IndexOf("rules", StringComparison.OrdinalIgnoreCase);
        if (i < 0) return 0;
        var digits = new string(value[(i + 5)..].SkipWhile(c => !char.IsDigit(c)).TakeWhile(char.IsDigit).ToArray());
        return int.TryParse(digits, out var v) ? v : 0;
    }

    static int DepthOf(string pixFmt) =>
        pixFmt.Contains("10") ? 10 : pixFmt.Contains("12") ? 12 : pixFmt.Contains("16") ? 16 : pixFmt.Length > 0 ? 8 : 0;

    static bool IsCoverArt(JsonElement s) =>
        s.TryGetProperty("disposition", out var d) && d.TryGetProperty("attached_pic", out var a) && a.GetInt32() == 1;

    static bool Disposition(JsonElement s, string name) =>
        s.TryGetProperty("disposition", out var d) && d.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.GetInt32() == 1;

    static string TagStr(JsonElement tags, string name)
    {
        if (tags.ValueKind != JsonValueKind.Object) return "";
        foreach (var t in tags.EnumerateObject())
            if (t.Name.Equals(name, StringComparison.OrdinalIgnoreCase) && t.Value.ValueKind == JsonValueKind.String)
                return t.Value.GetString() ?? "";
        return "";
    }

    static string Str(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";

    static double RateOf(string rate)
    {
        var p = rate.Split('/');
        return p.Length == 2 && double.TryParse(p[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var a) &&
               double.TryParse(p[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var b) && b > 0 ? a / b
            : double.TryParse(rate, NumberStyles.Float, CultureInfo.InvariantCulture, out var r) ? r : 0;
    }

    /// <summary>Matroska's per-stream DURATION tag, "01:23:45.678000000".</summary>
    static double TagDuration(JsonElement tags)
    {
        if (tags.ValueKind != JsonValueKind.Object) return 0;
        foreach (var name in new[] { "DURATION", "DURATION-eng" })
            if (tags.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String &&
                System.Text.RegularExpressions.Regex.Match(v.GetString()!, @"^(\d+):(\d{2}):(\d{2}(?:\.\d+)?)$") is { Success: true } x)
                return int.Parse(x.Groups[1].Value) * 3600 + int.Parse(x.Groups[2].Value) * 60 + double.Parse(x.Groups[3].Value, CultureInfo.InvariantCulture);
        return 0;
    }

    static double Num(JsonElement e, string name)
    {
        if (e.ValueKind != JsonValueKind.Object || !e.TryGetProperty(name, out var v)) return 0;
        if (v.ValueKind == JsonValueKind.Number) return v.GetDouble();
        return double.TryParse(v.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var d) ? d : 0;
    }
}
