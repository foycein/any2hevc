using System.Text.Json;
using System.Text.Json.Serialization;

namespace Any2Hevc;

public enum DarkSceneProtection { Off, Protect, Strong }

/// <summary>What happens to the source file once its HEVC copy has been verified.</summary>
public enum OriginalHandling
{
    /// <summary>Replace in the library; the original moves to the backup folder (same sub-folders).</summary>
    MoveToBackup,
    /// <summary>Replace in the library; the original is deleted (after a short safety net for each new app version).</summary>
    Delete,
    /// <summary>Library untouched; the HEVC copy is written to the output folder (same sub-folders).</summary>
    WriteToOutputFolder,
}

/// <summary>A Docker (or other server-side) path and the same folder as this PC sees it.</summary>
public sealed class PathMapping
{
    public string Remote { get; set; } = "";
    public string Local { get; set; } = "";
}

public sealed class AppSettings
{
    /// <summary>Bumped when defaults change in a way existing settings should follow once.</summary>
    public const int CurrentVersion = 2;
    public int SettingsVersion { get; set; }

    public List<string> Folders { get; set; } = new();

    // ---------- encoding ----------
    public EncoderKind Encoder { get; set; } = EncoderKind.Auto;
    /// <summary>What Automatic found last, kept across starts: finding less is taken as a driver restarting for 5 min.</summary>
    public EncoderKind? AutoFound { get; set; }
    public string X265Preset { get; set; } = "slow";
    /// <summary>p4: 3.5x p7's speed on the RTX 5090 (12 4K encodes at once: 511 fps against 145; p5 452), 2.7% bigger at the
    /// same VMAF on four of his films' samples (p5 2.2%); p6 is as slow as p7, p3 14-31% bigger. The encoder is what holds
    /// the files back now that the checks run on the card.</summary>
    public string NvencPreset { get; set; } = "p4";
    /// <summary>Decode on the GPU too when encoding with NVENC (much faster for 4K); falls back to the CPU per file.</summary>
    public bool GpuDecode { get; set; } = true;
    /// <summary>Files encoded at the same time; 0 = automatic (2 on an NVIDIA GPU, else 1).</summary>
    public int ParallelJobs { get; set; }
    /// <summary>Mean VMAF the encode must reach on the test samples. 95 is hard to tell apart from the source on a TV.</summary>
    public double TargetVmaf { get; set; } = 95;
    /// <summary>Remove black bars (letterbox / pillarbox) from all four sides; players add them back as needed.</summary>
    public bool CropBlackBars { get; set; } = true;
    /// <summary>Light 5% unsharp mask on the luma, for slightly crisper detail.</summary>
    public bool Sharpen { get; set; }
    /// <summary>
    /// Off; Protect: give dark, flat areas more bits (adaptive quantization) so shadows and night scenes don't band
    /// or block; Strong: also make the dark frames reach the target VMAF, scored with the shadows brightened.
    /// </summary>
    public DarkSceneProtection DarkScenes { get; set; }

    /// <summary>Per file, from the AI's look at it: x265's tune (animation, grain). Not saved.</summary>
    [JsonIgnore] public string? X265Tune { get; set; }

    // ---------- AI ----------
    /// <summary>Retired: "AI for new files" and the Subtitles button decide now. Kept so older settings files load; read nowhere.</summary>
    public bool UseAi { get; set; } = true;
    /// <summary>"AI for new files" on the dashboard: a new file gets its subtitles during its conversion, the AI woken for
    /// it at once. Missing in older settings files, so it starts on.</summary>
    public bool AiForNewFiles { get; set; } = true;
    /// <summary>The Subtitles button was pressed and its sweep isn't finished: it goes on after a restart.</summary>
    public bool SubtitleSweep { get; set; }
    /// <summary>That sweep's results so far, by converted file (null: complete, else why not), so a restart doesn't do them
    /// again in the same press. None once it's over; missing in older settings files.</summary>
    public Dictionary<string, string?>? SubtitleSweepResults { get; set; }
    /// <summary>A model id from the catalog; empty = the best that fits the graphics card.</summary>
    public string AiModel { get; set; } = "";
    /// <summary>Where the AI runtime and model live; empty = %LOCALAPPDATA%\any2hevc\ai.</summary>
    public string AiFolder { get; set; } = "";

    /// <summary>Older settings files: the on/off switch that became <see cref="DarkScenes"/>.</summary>
    public bool ProtectDarkScenes
    {
        get => DarkScenes != DarkSceneProtection.Off;
        set { if (value && DarkScenes == DarkSceneProtection.Off) DarkScenes = DarkSceneProtection.Protect; }
    }

    /// <summary>Convert HDR10 / HLG files keeping HDR (Dolby Vision keeps its HDR10 base layer). Off: HDR files are skipped.</summary>
    public bool ConvertHdr { get; set; } = true;
    /// <summary>Store "fake 4K" (upscaled from 1080p, no real 4K detail) at 1080p.</summary>
    public bool FixFake4K { get; set; } = true;
    /// <summary>Also convert HEVC files made elsewhere, so the whole library ends up in one format.</summary>
    public bool ReencodeHevc { get; set; } = true;
    /// <summary>Re-encode files this app made under older rules (8-bit, before track rules).</summary>
    public bool RedoOldEncodes { get; set; } = true;

    // ---------- tracks ----------
    /// <summary>Keep only the original-language audio; dubs are removed.</summary>
    public bool OriginalAudioOnly { get; set; } = true;
    public bool RemoveCommentary { get; set; } = true;
    /// <summary>Lossless audio (TrueHD, DTS-HD MA, FLAC, PCM) becomes Dolby Digital Plus.</summary>
    public bool ShrinkLosslessAudio { get; set; } = true;
    /// <summary>Subtitle languages to keep (ISO 639-2), the first on by default. Empty keeps all subtitles.</summary>
    public List<string> SubtitleLanguages { get; set; } = new() { Languages.English, Languages.Arabic };
    /// <summary>Remove hearing-impaired tags ([door creaks], (SIGHS), "JOHN:") from subtitles.</summary>
    public bool RemoveHearingImpaired { get; set; } = true;
    /// <summary>When a file has no subtitles in any language, let the AI listen to the audio (last resort).</summary>
    public bool SubtitlesFromSpeech { get; set; } = true;
    /// <summary>OpenSubtitles.com (free account + API key): official subtitles that match the file exactly.</summary>
    public string OpenSubtitlesApiKey { get; set; } = "";
    public string OpenSubtitlesUser { get; set; } = "";
    public string OpenSubtitlesPassword { get; set; } = "";
    /// <summary>Drop cover art, extra video angles and data tracks from inside files.</summary>
    public bool RemoveEmbeddedJunk { get; set; } = true;
    /// <summary>Keep MP4 files as MP4; otherwise everything becomes MKV (needed for styled subtitles and fonts).</summary>
    public bool KeepMp4 { get; set; }

    // ---------- checks and originals ----------
    /// <summary>After encoding, decode the whole new file and score it against the source (not just samples).</summary>
    public bool FullFileCheck { get; set; } = true;
    public OriginalHandling Handling { get; set; } = OriginalHandling.Delete;
    public string BackupFolder { get; set; } = "";
    public string OutputFolder { get; set; } = "";
    /// <summary>Delete mode: each new app version keeps the originals of its first this-many files for a few days.</summary>
    public int SafetyNetFiles { get; set; } = 20;
    public int SafetyNetDays { get; set; } = 3;
    /// <summary>The app version the safety net is counting for, and how many of its files it has kept so far.</summary>
    public string SafetyNetVersion { get; set; } = "";
    public int SafetyNetUsed { get; set; }

    // ---------- library tidying ----------
    /// <summary>Delete download leftovers (sample clips, .nfo/.txt/.url/.exe, screenshots) inside the library folders.</summary>
    public bool CleanDownloadLeftovers { get; set; } = true;
    /// <summary>Remove folders left empty by the clean-up, and stale temp files from interrupted jobs.</summary>
    public bool CleanEmptyFolders { get; set; } = true;

    // ---------- running ----------
    public bool LowPriority { get; set; } = true;
    public bool KeepAwake { get; set; } = true;
    /// <summary>Watch the library folders and encode new files automatically.</summary>
    public bool WatchMode { get; set; } = true;
    /// <summary>The queue was running when the app last closed or crashed: it carries on by itself at the next start.</summary>
    public bool QueueWasRunning { get; set; }

    // ---------- media server and library managers ----------
    public string PlexUrl { get; set; } = "http://localhost:32400";
    public string PlexToken { get; set; } = "";
    public bool RefreshPlex { get; set; } = true;
    public string SonarrUrl { get; set; } = "";
    public string SonarrApiKey { get; set; } = "";
    public string RadarrUrl { get; set; } = "";
    public string RadarrApiKey { get; set; } = "";
    /// <summary>Server-side paths (Docker) and the same folders here; found automatically, editable.</summary>
    public List<PathMapping> PathMappings { get; set; } = new();

    [JsonIgnore]
    public TrackRules Rules => new()
    {
        OriginalAudioOnly = OriginalAudioOnly,
        RemoveCommentary = RemoveCommentary,
        ShrinkLosslessAudio = ShrinkLosslessAudio,
        SubtitleLanguages = SubtitleLanguages.Select(Languages.Normalize).Where(l => l != Languages.Undetermined).ToList(),
        RemoveEmbeddedJunk = RemoveEmbeddedJunk,
        Mp4 = false,
    };

    // Before Dir: static fields initialise in order and PickDataDir reads this.
    static readonly string[] DataFiles = { "settings.json", "history.json", "log.txt" };

    static readonly string Dir = PickDataDir();
    public static string DataDir => Dir;

    /// <summary>
    /// %APPDATA%\any2hevc. The exe's own folder only when it was set up that way (copied with its data), so an exe on
    /// the Desktop doesn't scatter settings, keys and crash journals there. ANY2HEVC_DATA overrides both, e.g. for testing.
    /// </summary>
    static string PickDataDir()
    {
        if (Tools.DataOverride is { } custom) return custom;
        var roaming = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        var appData = Path.Combine(roaming, Tools.AppName);
        var oldAppData = Path.Combine(roaming, Tools.OldAppName); // when the app was called PlexHevc
        var exeDir = Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory);
        var dir = Portable(exeDir) ? exeDir : appData;

        // Earlier versions kept everything in %APPDATA%\PlexHevc: bring it over once.
        foreach (var from in new[] { appData, oldAppData })
        {
            if (from.Equals(dir, StringComparison.OrdinalIgnoreCase)) continue;
            foreach (var name in DataFiles)
            {
                var src = Path.Combine(from, name);
                var dst = Path.Combine(dir, name);
                try
                {
                    if (!File.Exists(src) || File.Exists(dst)) continue;
                    Directory.CreateDirectory(dir);
                    File.Move(src, dst);
                }
                catch { /* left where it was; this file starts fresh */ }
            }
        }
        return dir;
    }

    internal static bool Portable(string exeDir) => DataFiles.Any(f => File.Exists(Path.Combine(exeDir, f))) && CanWrite(exeDir);

    static bool CanWrite(string dir)
    {
        try
        {
            var probe = Path.Combine(dir, $".any2hevc-write-test-{Environment.ProcessId}");
            File.WriteAllText(probe, "");
            File.Delete(probe);
            return true;
        }
        catch { return false; }
    }
    static string FilePath => Path.Combine(Dir, "settings.json");
    static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = true };
    static readonly object SaveLock = new();

    /// <summary>Snapshot taken per file, so edits in the window apply from the next file on.</summary>
    public AppSettings Clone() => JsonSerializer.Deserialize<AppSettings>(JsonSerializer.Serialize(this))!;

    public static AppSettings Load() => Load(FilePath);

    public static AppSettings Load(string path)
    {
        AppSettings s;
        try
        {
            s = File.Exists(path) ? JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(path), JsonOpts) ?? new() : new();
            if (!File.Exists(path)) s.SettingsVersion = CurrentVersion;
        }
        catch { s = new() { SettingsVersion = CurrentVersion }; /* corrupt file: fall back to defaults */ }
        s.Upgrade();
        return s;
    }

    /// <summary>
    /// Settings from version 1 (8-bit, everything copied, originals to a backup folder) move to the new defaults once:
    /// automatic encoder, the track rules, originals deleted after the checks, watch mode on. Folders and the rest stay.
    /// </summary>
    void Upgrade()
    {
        if (SettingsVersion >= CurrentVersion) return;
        Encoder = EncoderKind.Auto;
        Handling = OriginalHandling.Delete;
        WatchMode = true;
        RefreshPlex = true;
        SettingsVersion = CurrentVersion;
    }

    public void Save() => Save(FilePath);

    public void Save(string path)
    {
        lock (SaveLock)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                Tools.WriteDurably(path, JsonSerializer.Serialize(this, JsonOpts));
            }
            catch { }
        }
    }

    /// <summary>The jump list's commands that never start the app (see Program).</summary>
    public const string CmdStopAfter = "stop-after", CmdStopNow = "stop-now", CmdExit = "exit",
        CmdSubtitlesStop = "subtitles-stop", CmdAiNewOn = "ai-new-on", CmdAiNewOff = "ai-new-off";

    /// <summary>
    /// One of those given while no copy of the app runs (Windows keeps offering a pinned app's tasks after it quits): the app
    /// isn't started for it, and what he clicked is saved for the next start, which would otherwise do the opposite: carry on
    /// the queue a crash cut off (a stop calls that off, as in the running app), carry the sweep on, keep the switch. False
    /// for the commands that start it.
    /// </summary>
    public static bool ApplyWhileClosed(string command) => ApplyWhileClosed(command, FilePath);

    internal static bool ApplyWhileClosed(string command, string path)
    {
        if (command is not (CmdStopAfter or CmdStopNow or CmdExit or CmdSubtitlesStop or CmdAiNewOn or CmdAiNewOff)) return false;
        if (command == CmdExit) return true; // nothing to quit
        AppSettings s;
        if (!File.Exists(path)) s = Load(path);
        else
            try { s = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(path), JsonOpts) ?? throw new JsonException("empty"); }
            catch { return true; } // can't be read now: never written over with defaults (his folders and keys are in it)
        if (command is CmdStopAfter or CmdStopNow)
        {
            if (!s.QueueWasRunning) return true; // no crash's carry-on to call off
            s.QueueWasRunning = false;
        }
        else if (command == CmdSubtitlesStop) (s.SubtitleSweep, s.SubtitleSweepResults) = (false, null); // as StopSubtitleSweep
        else s.AiForNewFiles = command == CmdAiNewOn;
        s.Save(path);
        return true;
    }
}
