using Any2Hevc.Ai;

namespace Any2Hevc;

/// <summary>
/// Every option, grouped into pages, off the main screen. Changes are saved as they are made and apply from the
/// next file on (folders and connections as soon as the window closes).
/// </summary>
sealed class SettingsForm : Form
{
    readonly AppSettings _s;
    readonly Engine _engine;
    readonly AiHost _ai;
    readonly ListBox _nav = new() { Dock = DockStyle.Left, Width = 190, IntegralHeight = false, BorderStyle = BorderStyle.None, Font = Ui.Strong, ItemHeight = 30, DrawMode = DrawMode.OwnerDrawFixed };
    readonly Panel _host = new() { Dock = DockStyle.Fill, AutoScroll = true, Padding = new Padding(18, 8, 18, 18) };
    readonly List<(string Name, Func<Control> Build)> _pages = new();
    readonly ToolTip _tips = new() { AutoPopDelay = 20000 };

    public SettingsForm(AppSettings settings, Engine engine, AiHost ai)
    {
        _s = settings;
        _engine = engine;
        _ai = ai;
        Text = "Settings";
        Font = Ui.Body;
        StartPosition = FormStartPosition.CenterParent;
        AutoScaleMode = AutoScaleMode.Dpi;
        Size = new Size(940, 720);
        MinimumSize = new Size(800, 560);
        ShowInTaskbar = false;
        MinimizeBox = false;

        _pages.Add(("Library", Library));
        _pages.Add(("Encoding", Encoding));
        _pages.Add(("Audio & subtitles", Tracks));
        _pages.Add(("Tidying", Tidying));
        _pages.Add(("Sonarr, Radarr, Plex", Connections));
        _pages.Add(("AI", AiPage));
        _pages.Add(("Advanced", Advanced));
        foreach (var p in _pages) _nav.Items.Add(p.Name);
        _nav.DrawItem += (_, e) =>
        {
            if (e.Index < 0) return;
            bool sel = (e.State & DrawItemState.Selected) != 0;
            using var bg = new SolidBrush(sel ? Ui.Card : DarkTheme.Background);
            e.Graphics.FillRectangle(bg, e.Bounds);
            if (sel) using (var bar = new SolidBrush(Ui.Accent)) e.Graphics.FillRectangle(bar, e.Bounds.X, e.Bounds.Y + 6, 3, e.Bounds.Height - 12);
            TextRenderer.DrawText(e.Graphics, _pages[e.Index].Name, Ui.Strong, new Rectangle(e.Bounds.X + 14, e.Bounds.Y, e.Bounds.Width - 14, e.Bounds.Height),
                sel ? DarkTheme.Text : DarkTheme.SubtleText, TextFormatFlags.VerticalCenter | TextFormatFlags.Left | TextFormatFlags.NoPrefix); // "Audio & subtitles"
        };
        _nav.SelectedIndexChanged += (_, _) => ShowPage(_nav.SelectedIndex);
        Controls.Add(_host);
        Controls.Add(_nav);
        DarkTheme.Apply(this);
        _nav.BackColor = DarkTheme.Background;
        HandleCreated += (_, _) => DarkTheme.ApplyTitleBar(this);
        FormClosed += (_, _) => _s.Save();
        _nav.SelectedIndex = 0;
    }

    void ShowPage(int i)
    {
        if (i < 0) return;
        _host.SuspendLayout();
        foreach (Control c in _host.Controls) c.Dispose();
        _host.Controls.Clear();
        var page = _pages[i].Build();
        DarkTheme.Apply(page); // before it has window handles: combo and number boxes colored after that stayed white
        _host.Controls.Add(page);
        _host.ResumeLayout();
    }

    // ---------- building blocks ----------

    static FlowLayoutPanel Page(params Control[] items)
    {
        var p = new FlowLayoutPanel { FlowDirection = FlowDirection.TopDown, WrapContents = false, AutoSize = true, Dock = DockStyle.Top };
        p.Controls.AddRange(items);
        return p;
    }

    static Label Heading(string text) => new() { Text = text, AutoSize = true, Font = Ui.Title, Margin = new Padding(0, 14, 0, 4) };

    static Label Note(string text) => new()
    {
        Text = text, AutoSize = true, MaximumSize = new Size(640, 0), ForeColor = DarkTheme.SubtleText, Tag = DarkTheme.Subtle,
        Margin = new Padding(24, 0, 0, 6),
    };

    void Save() => _s.Save();

    Control Check(string text, Func<bool> get, Action<bool> set, string? note = null)
    {
        var c = new CheckBox { Text = text, AutoSize = true, Checked = get(), Margin = new Padding(0, 6, 0, 0) };
        c.CheckedChanged += (_, _) => { set(c.Checked); Save(); };
        return note is null ? c : Page(c, Note(note));
    }

    static FlowLayoutPanel Row(params Control[] c)
    {
        var p = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Margin = new Padding(0, 4, 0, 0) };
        p.Controls.AddRange(c);
        return p;
    }

    static Label Caption(string text) => new() { Text = text, AutoSize = true, Margin = new Padding(0, 7, 8, 0) };

    Control Choice<T>(string caption, (string Text, T Value)[] options, Func<T> get, Action<T> set, string? note = null, int width = 320)
    {
        // Every choice in view: the drop-down's scroll bar would be a white one.
        var cb = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = width, MaxDropDownItems = Math.Clamp(options.Length, 1, 100) };
        cb.Items.AddRange(options.Select(o => (object)o.Text).ToArray());
        cb.SelectedIndex = Math.Max(0, Array.FindIndex(options, o => EqualityComparer<T>.Default.Equals(o.Value, get())));
        cb.SelectedIndexChanged += (_, _) => { set(options[cb.SelectedIndex].Value); Save(); };
        var row = Row(Caption(caption), cb);
        return note is null ? row : Page(row, Note(note));
    }

    Control Number(string caption, decimal min, decimal max, decimal step, int decimals, Func<decimal> get, Action<decimal> set, string? note = null, string suffix = "")
    {
        var n = new NumericUpDown { Minimum = min, Maximum = max, Increment = step, DecimalPlaces = decimals, Width = 80, Value = Math.Clamp(get(), min, max) };
        n.ValueChanged += (_, _) => { set(n.Value); Save(); };
        var row = suffix.Length > 0 ? Row(Caption(caption), n, Caption(suffix)) : Row(Caption(caption), n);
        return note is null ? row : Page(row, Note(note));
    }

    Control TextField(string caption, Func<string> get, Action<string> set, int width = 360, bool secret = false)
    {
        var t = new TextBox { Width = width, Text = get(), UseSystemPasswordChar = secret };
        t.TextChanged += (_, _) => { set(t.Text.Trim()); Save(); };
        return Row(Caption(caption), t);
    }

    Control FolderField(string caption, Func<string> get, Action<string> set)
    {
        var t = new TextBox { Width = 380, Text = get() };
        t.TextChanged += (_, _) => { set(t.Text.Trim()); Save(); };
        var browse = Ui.Button("Browse…", (_, _) =>
        {
            using var dlg = new FolderBrowserDialog { SelectedPath = t.Text, UseDescriptionForTitle = true, Description = caption };
            if (dlg.ShowDialog(this) == DialogResult.OK) t.Text = dlg.SelectedPath;
        });
        return Row(Caption(caption), t, browse);
    }

    // ---------- pages ----------

    Control Library()
    {
        var folders = new ListBox { Width = 560, Height = 150, IntegralHeight = false };
        foreach (var f in _s.Folders) folders.Items.Add(f);
        var add = Ui.Button("Add folder…", (_, _) =>
        {
            using var dlg = new FolderBrowserDialog { Description = "Pick a video library folder (movies, TV, anime…)", UseDescriptionForTitle = true };
            if (dlg.ShowDialog(this) != DialogResult.OK) return;
            var path = dlg.SelectedPath.Length > 3 ? dlg.SelectedPath.TrimEnd('\\', '/') : dlg.SelectedPath;
            if (_s.Folders.Contains(path, StringComparer.OrdinalIgnoreCase)) return;
            if (Any2Hevc.Library.WhyNotALibrary(path) is { } why)
            {
                MessageBox.Show(this, $"{path}\n\n{why}", "any2hevc", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            _s.Folders.Add(path);
            folders.Items.Add(path);
            Save();
        });
        var remove = Ui.Button("Remove", (_, _) =>
        {
            if (folders.SelectedItem is not string f) return;
            _s.Folders.Remove(f);
            folders.Items.Remove(f);
            Save();
            _engine.Dismiss("refused:" + f); // its notes would stay forever otherwise
            _engine.Dismiss("unreachable:" + f);
        });
        var buttons = new FlowLayoutPanel { FlowDirection = FlowDirection.TopDown, AutoSize = true };
        buttons.Controls.AddRange(new Control[] { add, remove });

        var handling = Choice("When a file is done:", new[]
        {
            ("Delete the original once every check passes", OriginalHandling.Delete),
            ("Move the original to a backup folder", OriginalHandling.MoveToBackup),
            ("Leave the library alone, write copies to an output folder", OriginalHandling.WriteToOutputFolder),
        }, () => _s.Handling, v => _s.Handling = v,
            "Deleting needs no space for backups. Each new version of the app still keeps the originals of its first few files for a few days (below), in case something about it is wrong.",
            width: 420);

        return Page(
            Heading("Library folders"),
            Note("Movies, TV and anime folders, local or on the network (\\\\server\\share). Sub-folders are included. You can also drag folders onto the main window."),
            Row(folders, buttons),
            Heading("Originals"),
            handling,
            FolderField("Backup folder:", () => _s.BackupFolder, v => _s.BackupFolder = v),
            FolderField("Output folder:", () => _s.OutputFolder, v => _s.OutputFolder = v),
            Number("Safety net: keep the originals of each new version's first", 0, 200, 1, 0, () => _s.SafetyNetFiles, v => _s.SafetyNetFiles = (int)v, suffix: "files"),
            Number("for", 0, 60, 1, 0, () => _s.SafetyNetDays, v => _s.SafetyNetDays = (int)v,
                "They wait in a hidden \".any2hevc-safety\" folder inside each library folder (Plex, Sonarr and Radarr ignore it), then are deleted by themselves.", "days"),
            Heading("New files"),
            Check("Watch the folders and convert new files automatically", () => _s.WatchMode, v => _ = _engine.SetWatchingAsync(v),
                "New downloads and upgraded releases are picked up once they have stopped changing for a minute. They go ahead of the backlog."));
    }

    Control Encoding()
    {
        var encoders = new[]
        {
            ("Automatic (the graphics card if it can, else the CPU)", EncoderKind.Auto),
            ("NVIDIA NVENC (GeForce GTX 10-series or newer)", EncoderKind.Nvenc),
            ("AMD AMF (Radeon RX 5000 or newer)", EncoderKind.Amf),
            ("Intel Quick Sync (11th gen or newer, Arc)", EncoderKind.Qsv),
            ("x265 on the CPU (smallest files, much slower)", EncoderKind.X265),
        };
        var found = new Label { AutoSize = true, ForeColor = DarkTheme.SubtleText, Tag = DarkTheme.Subtle, Margin = new Padding(24, 0, 0, 6), Text = "Checking this PC…" };
        _ = Task.Run(async () =>
        {
            var works = new List<string>();
            foreach (var e in new[] { EncoderKind.Nvenc, EncoderKind.Amf, EncoderKind.Qsv })
                try { if (await Encoders.WorksAsync(e)) works.Add(Encoders.DisplayName(e)); }
                catch (TimeoutException) { } // its driver hangs: not listed
            var text = works.Count > 0 ? "Works on this PC: " + string.Join(", ", works) + ", x265" : "No GPU encoder works on this PC: x265 on the CPU will be used.";
            try { BeginInvoke(() => found.Text = text); } catch { }
        });
        return Page(
            Heading("Encoder"),
            Choice("Encode with:", encoders, () => _s.Encoder, v => _s.Encoder = v, width: 420),
            found,
            Number("Files at once:", 0, 12, 1, 0, () => _s.ParallelJobs, v => _s.ParallelJobs = (int)v,
                "0 = automatic: 2 on an NVIDIA card (it has several encoder chips), otherwise 1. Up to 12: files the graphics card " +
                "has no room for yet wait their turn."),
            Check("Decode on the graphics card too (NVIDIA)", () => _s.GpuDecode, v => _s.GpuDecode = v,
                "Much faster for 4K. Falls back to the CPU by itself for any file the card can't decode."),
            Choice("x265 speed:", new[] { "ultrafast", "superfast", "veryfast", "faster", "fast", "medium", "slow", "slower", "veryslow" }.Select(p => (p, p)).ToArray(),
                () => _s.X265Preset, v => _s.X265Preset = v, width: 140),
            Choice("NVENC preset:", new[] { "p1", "p2", "p3", "p4", "p5", "p6", "p7" }.Select(p => (p, p)).ToArray(),
                () => _s.NvencPreset, v => _s.NvencPreset = v, width: 140),
            Heading("Quality"),
            Number("Target VMAF:", 85, 99, 0.5m, 1, () => (decimal)_s.TargetVmaf, v => _s.TargetVmaf = (double)v,
                "The smallest file that still reaches this score is kept. 93 = good, 95 = hard to tell from the original on a TV, 97 = practically identical."),
            Choice("Dark scenes:", new[] { ("Off", DarkSceneProtection.Off), ("Protect", DarkSceneProtection.Protect), ("Strong", DarkSceneProtection.Strong) },
                () => _s.DarkScenes, v => _s.DarkScenes = v,
                "Protect gives shadows and night scenes more bits. Strong also makes the dark frames reach the target on their own; files with many dark scenes come out bigger.",
                width: 140),
            Check("Crop black bars (all four sides)", () => _s.CropBlackBars, v => _s.CropBlackBars = v),
            Check("Sharpen 5%", () => _s.Sharpen, v => _s.Sharpen = v,
                "8-bit video only: on 10-bit video (all HDR and 4K) ffmpeg's sharpening can't sharpen, so it's left out there."),
            Heading("Which files"),
            Check("Convert HDR files, keeping HDR", () => _s.ConvertHdr, v => _s.ConvertHdr = v,
                "HDR10 and HLG stay HDR. Dolby Vision files keep their HDR10 layer; profile 5, which has none, is turned into HDR10."),
            Check("Store fake 4K at its real resolution", () => _s.FixFake4K, v => _s.FixFake4K = v,
                "\"4K\" that is really 1080p scaled up is stored at 1080p: much smaller, no visible difference. Real 4K stays 4K."),
            Check("Convert HEVC files made elsewhere too", () => _s.ReencodeHevc, v => _s.ReencodeHevc = v),
            Check("Redo files this app converted under older rules", () => _s.RedoOldEncodes, v => _s.RedoOldEncodes = v),
            Heading("Checks"),
            Check("Check the whole new file before replacing the original", () => _s.FullFileCheck, v => _s.FullFileCheck = v,
                "Decodes every frame and scores the whole file against the original, and checks lip sync and subtitle timing. Adds some time; recommended, especially when originals are deleted."));
    }

    Control Tracks()
    {
        return Page(
            Heading("Audio"),
            Check("Keep only the original language", () => _s.OriginalAudioOnly, v => _s.OriginalAudioOnly = v,
                "Dubs are removed. The original language comes from Sonarr/Radarr. When it can't be known, no audio is removed; a file is never left silent."),
            Check("Remove commentary and audio description", () => _s.RemoveCommentary, v => _s.RemoveCommentary = v),
            Check("Shrink lossless audio to Dolby Digital Plus", () => _s.ShrinkLosslessAudio, v => _s.ShrinkLosslessAudio = v,
                "TrueHD, DTS-HD MA, FLAC and PCM become Dolby Digital Plus 5.1 (saves 2–5 GB per movie, plays everywhere; Atmos height effects are lost). An existing Dolby track is used instead when there is one."),
            Heading("Subtitles"),
            TextField("Languages to keep:", () => string.Join(", ", _s.SubtitleLanguages),
                v => _s.SubtitleLanguages = v.Split(',', ';', ' ').Select(x => x.Trim()).Where(x => x.Length > 0).Select(Languages.Normalize)
                    .Where(x => x != Languages.Undetermined).Distinct().ToList(), 200),
            Note("ISO codes or names, the first on by default (e.g. \"eng, ara\"). Empty keeps every subtitle. While a language is missing, the others stay as material to translate from."),
            Note("Missing languages are filled in this order: official subtitles matching the file exactly (OpenSubtitles, below), then the built-in AI's " +
                 "translation from the best subtitle in the file (names and terms kept consistent per series; Arabic in Modern Standard Arabic), and only as a " +
                 "last resort the AI listening to the audio. Picture subtitles are read into text; styled anime subtitles keep their styling."),
            Check("Remove hearing-impaired tags ([door creaks], (SIGHS), \"JOHN:\")", () => _s.RemoveHearingImpaired, v => _s.RemoveHearingImpaired = v),
            Check("Make subtitles from the audio when a file has none at all (last resort)", () => _s.SubtitlesFromSpeech, v => _s.SubtitlesFromSpeech = v),
            Heading("OpenSubtitles (optional)"),
            Note("A free account at opensubtitles.com, and a free API key from its \"API consumers\" page. Used to find human-made subtitles for the exact file."),
            TextField("API key:", () => _s.OpenSubtitlesApiKey, v => _s.OpenSubtitlesApiKey = v, 300, secret: true),
            TextField("Username:", () => _s.OpenSubtitlesUser, v => _s.OpenSubtitlesUser = v, 220),
            TextField("Password:", () => _s.OpenSubtitlesPassword, v => _s.OpenSubtitlesPassword = v, 220, secret: true),
            Heading("Inside files"),
            Check("Remove cover images, extra video angles and data tracks", () => _s.RemoveEmbeddedJunk, v => _s.RemoveEmbeddedJunk = v,
                "Fonts that styled (anime) subtitles need are always kept."),
            Check("Keep MP4 files as MP4", () => _s.KeepMp4, v => _s.KeepMp4 = v,
                "Off: everything becomes MKV, which is needed for styled subtitles and fonts."));
    }

    Control Tidying() => Page(
        Heading("Download leftovers"),
        Check("Delete download leftovers in the library folders", () => _s.CleanDownloadLeftovers, v => _s.CleanDownloadLeftovers = v,
            "Sample clips, .txt/.url/.exe files, release .nfo files and screenshot images. Posters, fanart and metadata .nfo files are kept. Files on network shares don't go to the Recycle Bin."),
        Check("Remove folders the clean-up leaves empty, and temp files of interrupted jobs", () => _s.CleanEmptyFolders, v => _s.CleanEmptyFolders = v));

    /// <summary>What "Find them automatically" found: kept when the page is rebuilt to show it.</summary>
    string _found = "";

    Control Connections()
    {
        var status = new Label { AutoSize = true, MaximumSize = new Size(640, 0), Margin = new Padding(0, 8, 0, 0), Text = _found };
        async Task Test(string what, Func<Task<string>> run)
        {
            status.Text = $"Testing {what}…";
            try { status.Text = $"{what}: connected ({await run()})"; status.ForeColor = Ui.Good; }
            catch (Exception ex) { status.Text = $"{what}: {ex.Message}"; status.ForeColor = Ui.Bad; }
        }
        var mappings = new TextBox
        {
            Multiline = true, Width = 560, Height = 90, ScrollBars = ScrollBars.Vertical,
            Text = string.Join(Environment.NewLine, _s.PathMappings.Select(m => $"{m.Remote} = {m.Local}")),
        };
        mappings.TextChanged += (_, _) =>
        {
            _s.PathMappings = mappings.Lines.Select(l => l.Split('=', 2)).Where(p => p.Length == 2)
                .Select(p => new PathMapping { Remote = p[0].Trim(), Local = p[1].Trim() }).Where(m => m.Remote.Length > 0 && m.Local.Length > 0).ToList();
            Save();
        };
        var find = Ui.Button("Find them automatically", async (_, _) =>
        {
            status.Text = "Looking on this PC and your server…";
            status.ForeColor = DarkTheme.Text;
            _found = await Discovery.FindAsync(_s);
            ShowPage(_nav.SelectedIndex);
        });

        return Page(
            Heading("Connections"),
            Note("Your existing addresses and API keys are only used, never changed, so your phone apps keep working. Sonarr and Radarr give each title's original language (for the audio rule) and are told to rescan a title after its file changes; Plex refreshes just that folder."),
            Row(find),
            status,
            Heading("Radarr"),
            TextField("Address:", () => _s.RadarrUrl, v => _s.RadarrUrl = v),
            TextField("API key:", () => _s.RadarrApiKey, v => _s.RadarrApiKey = v, 300, secret: true),
            Row(Ui.Button("Test Radarr", async (_, _) => await Test("Radarr", () => new ArrClient(ArrClient.Kind.Radarr, _s.RadarrUrl, _s.RadarrApiKey).TestAsync(default)))),
            Heading("Sonarr"),
            TextField("Address:", () => _s.SonarrUrl, v => _s.SonarrUrl = v),
            TextField("API key:", () => _s.SonarrApiKey, v => _s.SonarrApiKey = v, 300, secret: true),
            Row(Ui.Button("Test Sonarr", async (_, _) => await Test("Sonarr", () => new ArrClient(ArrClient.Kind.Sonarr, _s.SonarrUrl, _s.SonarrApiKey).TestAsync(default)))),
            Heading("Plex"),
            TextField("Address:", () => _s.PlexUrl, v => _s.PlexUrl = v),
            TextField("Token:", () => _s.PlexToken, v => _s.PlexToken = v, 300, secret: true),
            Note("Your X-Plex-Token: in Plex Web open any item > Get Info > View XML; it's at the end of the address."),
            Row(Ui.Button("Test Plex", async (_, _) => await Test("Plex", async () => "libraries: " + string.Join(", ", await Plex.LibrariesAsync(_s.PlexUrl, _s.PlexToken))))),
            Check("Refresh Plex after each file", () => _s.RefreshPlex, v => _s.RefreshPlex = v),
            Heading("Path mappings"),
            Note("How the server's paths (often Docker's) look on this PC, one per line: /movies = \\\\TOWER\\media\\movies. Found by themselves once Radarr/Sonarr are connected; edit only if a title isn't recognised."),
            mappings);
    }

    Control AiPage()
    {
        var models = new List<(string, string)> { ("Automatic: the best that fits this PC's graphics card", "") };
        models.AddRange(AiCatalog.Models.Select(m => ($"{m.Name} ({Tools.Size(m.TotalBytes)}, needs {(m.MinVramGb > 0 ? m.MinVramGb + " GB of graphics memory" : "no graphics card")})", m.Id)));
        return Page(
            Heading("Built-in AI"),
            Note("Runs on this PC only, inside the app. It loads only while it has work, then gives the graphics card back to the conversions. " +
                 "It makes, fixes and checks subtitles, and answers in the chat. The model is downloaded once."),
            Check("AI for new files", () => _s.AiForNewFiles, v => _s.AiForNewFiles = v,
                "On: each new file gets its subtitles from the AI as it arrives, while it's converted. The Subtitles button on the main " +
                "window does the rest of the library. The same switch is on the main window."),
            Choice("Model:", models.ToArray(), () => _s.AiModel, v => _s.AiModel = v, width: 520),
            Note("Changing the model downloads it the next time this window closes. Status: " + (_ai.Status.Length > 0 ? _ai.Status : "off") +
                 (_ai.VramGb > 0 ? $" · graphics memory: {_ai.VramGb:0} GB" : "")),
            Note("AI files are kept in " + _ai.Folder + "."));
    }

    Control Advanced() => Page(
        Heading("Running"),
        Check("Low CPU priority (the PC stays responsive)", () => _s.LowPriority, v => _s.LowPriority = v),
        Check("Keep the PC awake while converting", () => _s.KeepAwake, v => _s.KeepAwake = v),
        Heading("Data"),
        Note("Settings, history and the log are kept in " + AppSettings.DataDir + ". Copy that folder with the app to carry on on another PC."));
}
