using System.Text;

namespace Any2Hevc.Tests;

/// <summary>Points the engine at the ffmpeg build to test with (ANY2HEVC_FFMPEG_DIR) and a throwaway data folder.</summary>
public static class TestEnv
{
    static readonly object Lock = new();
    static bool _ready;

    /// <summary>Before any test: AppSettings picks its folder once, and a test reaching it before Init wrote into his real app data.</summary>
#pragma warning disable CA2255 // a test assembly: this has to run before any test
    [System.Runtime.CompilerServices.ModuleInitializer]
#pragma warning restore CA2255
    internal static void UseTestData() =>
        Environment.SetEnvironmentVariable("ANY2HEVC_DATA", Path.Combine(Path.GetTempPath(), "any2hevc-test-data"));

    public static void Init()
    {
        lock (Lock)
        {
            if (_ready) return;
            var dir = Environment.GetEnvironmentVariable("ANY2HEVC_FFMPEG_DIR");
            if (dir is { Length: > 0 }) Tools.Use(Path.Combine(dir, "ffmpeg"), Path.Combine(dir, "ffprobe"));
            else Tools.Prepare();
            _ready = true;
        }
    }

    public static bool HaveFFmpeg
    {
        get
        {
            Init();
            return Tools.FFmpeg is not null && File.Exists(Tools.FFmpeg);
        }
    }

    public static string NewDir(string name)
    {
        // Not under %TEMP%: on Windows that is inside AppData, which the app rightly refuses as a library folder.
        var d = Path.Combine(AppContext.BaseDirectory, "any2hevc-tests", name + "-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(d);
        return d;
    }

    /// <summary>Settings that make test encodes quick: CPU x265 at its fastest preset.</summary>
    public static AppSettings FastSettings(string library) => new()
    {
        SettingsVersion = AppSettings.CurrentVersion,
        Folders = new() { library },
        Encoder = EncoderKind.X265,
        X265Preset = "ultrafast",
        TargetVmaf = 90,
        LowPriority = false,
        KeepAwake = false,
        WatchMode = false,
        CropBlackBars = false,
        Handling = OriginalHandling.Delete,
        SafetyNetFiles = 0,
    };
}

/// <summary>Makes small test videos with ffmpeg: any mix of audio, subtitle and attachment tracks.</summary>
public sealed class MediaBuilder
{
    readonly string _dir;
    double _seconds = 8;
    string _video = "testsrc2=s=320x240:r=25";
    string _vcodec = "libx264";
    readonly List<string> _vextra = new() { "-pix_fmt", "yuv420p", "-b:v", "1M" }; // shrinkable, see SmallVideo
    readonly List<(string Codec, int Channels, string Lang, string Title, string[] Extra)> _audio = new();
    readonly List<(string File, string Lang, string Title, string Codec, bool Forced)> _subs = new();
    readonly List<(string File, string Mime)> _attach = new();
    string? _cover;
    readonly List<string> _globalMeta = new();

    public MediaBuilder(string dir) => _dir = dir;

    public MediaBuilder Seconds(double s) { _seconds = s; return this; }
    public MediaBuilder Video(string lavfi, string codec = "libx264", params string[] extra)
    {
        _video = lavfi;
        _vcodec = codec;
        _vextra.Clear();
        _vextra.AddRange(extra);
        return this;
    }
    /// <summary>A small, quick video the encoder can shrink, as it does real films: at its default CRF, x264 packs
    /// testsrc2 tighter than x265 ultrafast at the test target, so its conversion would come out bigger.</summary>
    public MediaBuilder SmallVideo() => Video("testsrc2=s=192x108:r=25", "libx264", "-b:v", "1M");
    public MediaBuilder Audio(string codec, int channels, string lang, string title = "", params string[] extra)
    {
        _audio.Add((codec, channels, lang, title, extra));
        return this;
    }
    public MediaBuilder Srt(string lang, string title = "", bool forced = false, int events = 4, double offset = 0)
    {
        var file = Path.Combine(_dir, $"sub{_subs.Count}.srt");
        var sb = new StringBuilder();
        for (int i = 0; i < events; i++)
        {
            double a = 0.5 + offset + i * (_seconds - 1) / events, b = a + 0.8;
            sb.AppendLine($"{i + 1}\n{T(a)} --> {T(b)}\nLine {i + 1} in {lang}\n");
        }
        File.WriteAllText(file, sb.ToString());
        _subs.Add((file, lang, title, "srt", forced));
        return this;
    }
    public MediaBuilder Ass(string lang, string title = "", bool forced = false, int events = 4)
    {
        var file = Path.Combine(_dir, $"sub{_subs.Count}.ass");
        var sb = new StringBuilder("[Script Info]\nScriptType: v4.00+\nPlayResX: 320\nPlayResY: 240\n\n[V4+ Styles]\n" +
            "Format: Name, Fontname, Fontsize, PrimaryColour, SecondaryColour, OutlineColour, BackColour, Bold, Italic, Underline, StrikeOut, ScaleX, ScaleY, Spacing, Angle, BorderStyle, Outline, Shadow, Alignment, MarginL, MarginR, MarginV, Encoding\n" +
            "Style: Default,Open Sans,20,&H00FFFFFF,&H000000FF,&H00000000,&H00000000,0,0,0,0,100,100,0,0,1,2,0,2,10,10,10,1\n" +
            "Style: Sign,Open Sans,16,&H0000FFFF,&H000000FF,&H00000000,&H00000000,1,0,0,0,100,100,0,0,1,1,0,8,10,10,10,1\n\n" +
            "[Events]\nFormat: Layer, Start, End, Style, Name, MarginL, MarginR, MarginV, Effect, Text\n");
        for (int i = 0; i < events; i++)
        {
            double a = 0.5 + i * (_seconds - 1) / events, b = a + 0.8;
            sb.AppendLine($"Dialogue: 0,{A(a)},{A(b)},{(i % 2 == 0 ? "Default" : "Sign")},,0,0,0,,{{\\pos(160,30)}}Line {i + 1}");
        }
        File.WriteAllText(file, sb.ToString());
        _subs.Add((file, lang, title, "ass", forced));
        return this;
    }
    public MediaBuilder Font(string? path = null)
    {
        path ??= OperatingSystem.IsWindows() ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Fonts), "arial.ttf")
            : "/usr/share/fonts/truetype/google-fonts/ofl/opensans/OpenSans[wdth,wght].ttf";
        _attach.Add((path, "application/x-truetype-font"));
        return this;
    }
    public MediaBuilder CoverAttachment()
    {
        var jpg = Path.Combine(_dir, "cover.jpg");
        Run(new[] { "-y", "-f", "lavfi", "-i", "color=c=red:s=64x64:d=0.04", "-frames:v", "1", jpg });
        _attach.Add((jpg, "image/jpeg"));
        return this;
    }
    /// <summary>A cover image as an attached-picture video stream (how MP4 and some MKVs carry posters).</summary>
    public MediaBuilder CoverStream()
    {
        _cover = Path.Combine(_dir, "poster.png");
        Run(new[] { "-y", "-f", "lavfi", "-i", "color=c=blue:s=64x64:d=0.04", "-frames:v", "1", _cover });
        return this;
    }
    public MediaBuilder Meta(string key, string value)
    {
        _globalMeta.AddRange(new[] { "-metadata", $"{key}={value}" });
        return this;
    }

    static string T(double s) => TimeSpan.FromSeconds(s).ToString(@"hh\:mm\:ss\,fff");
    static string A(double s) => TimeSpan.FromSeconds(s).ToString(@"h\:mm\:ss\.ff");

    public string Build(string name)
    {
        var path = Path.GetFullPath(Path.Combine(_dir, name)); // "lib/a.mkv" with Windows separators, as a scan sees it
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var a = new List<string> { "-y", "-f", "lavfi", "-t", Tools.Str(_seconds), "-i", _video };
        foreach (var x in _audio)
            a.AddRange(new[] { "-f", "lavfi", "-i", $"sine=f={300 + 100 * _audio.IndexOf(x)}:d={Tools.Str(_seconds)}:r=48000" });
        foreach (var s in _subs) a.AddRange(new[] { "-i", s.File });
        if (_cover is not null) a.AddRange(new[] { "-i", _cover });
        int input = 0;
        a.AddRange(new[] { "-map", $"{input++}:v" });
        foreach (var _ in _audio) a.AddRange(new[] { "-map", $"{input++}:a" });
        foreach (var _ in _subs) a.AddRange(new[] { "-map", $"{input++}:s" });
        if (_cover is not null) a.AddRange(new[] { "-map", $"{input++}:v" });
        a.AddRange(new[] { "-c:v:0", _vcodec });
        a.AddRange(_vextra.Select(e => e));
        for (int i = 0; i < _audio.Count; i++)
        {
            var x = _audio[i];
            a.AddRange(new[] { $"-c:a:{i}", x.Codec, $"-ac:a:{i}", x.Channels.ToString(), $"-metadata:s:a:{i}", $"language={x.Lang}" });
            if (x.Title.Length > 0) a.AddRange(new[] { $"-metadata:s:a:{i}", $"title={x.Title}" });
            a.AddRange(x.Extra);
        }
        bool mp4 = path.EndsWith(".mp4") || path.EndsWith(".m4v");
        for (int i = 0; i < _subs.Count; i++)
        {
            var s = _subs[i];
            a.AddRange(new[] { $"-c:s:{i}", mp4 ? "mov_text" : s.Codec, $"-metadata:s:s:{i}", $"language={s.Lang}" });
            if (s.Title.Length > 0) a.AddRange(new[] { $"-metadata:s:s:{i}", $"title={s.Title}" });
            if (s.Forced) a.AddRange(new[] { $"-disposition:s:{i}", "forced" });
        }
        if (_cover is not null) a.AddRange(new[] { "-c:v:1", "png", "-disposition:v:1", "attached_pic" });
        for (int i = 0; i < _attach.Count; i++)
            a.AddRange(new[] { "-attach", _attach[i].File, $"-metadata:s:t:{i}", $"mimetype={_attach[i].Mime}" });
        a.AddRange(_globalMeta);
        a.Add(path);
        Run(a);
        return path;
    }

    public static void Run(IEnumerable<string> args)
    {
        var all = new List<string> { "-hide_banner", "-nostdin", "-loglevel", "error" };
        all.AddRange(args);
        var r = Tools.RunAsync(Tools.FFmpeg!, all, CancellationToken.None).GetAwaiter().GetResult();
        if (r.ExitCode != 0) throw new InvalidOperationException("ffmpeg failed: " + r.StdErr + "\nargs: " + string.Join(' ', all));
    }
}

/// <summary>A test too slow for every run (4K on a small machine): runs when ANY2HEVC_SLOW=1.</summary>
public sealed class SlowFactAttribute : Xunit.FactAttribute
{
    public SlowFactAttribute()
    {
        if (Environment.GetEnvironmentVariable("ANY2HEVC_SLOW") != "1") Skip = "slow: set ANY2HEVC_SLOW=1";
    }
}
