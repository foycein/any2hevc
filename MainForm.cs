using Any2Hevc.Ai;
using Any2Hevc.Subs;

namespace Any2Hevc;

/// <summary>
/// The dashboard: one Start/Pause button, the video being worked on, the space saved and the time left, a
/// "needs you" list that only appears when something does, the savings graph, and the library list.
/// Everything else lives in Settings. The work itself is done by <see cref="Engine"/>.
/// </summary>
public sealed partial class MainForm : Form
{
    readonly AppSettings _settings;
    readonly Engine _engine;
    readonly AiHost _ai;
    readonly ChatSession _chat;
    Button _ask = null!;
    readonly Label _aiStatus = Ui.Text("", Ui.Small, DarkTheme.SubtleText);
    readonly Label _sweepLine = Ui.Text("", Ui.Small, DarkTheme.SubtleText);
    bool _closeWhenStopped;

    // header
    readonly Button _go;
    Button _subs = null!;
    CheckBox _aiNew = null!;
    readonly Label _headline = Ui.Text("", Ui.Headline);
    readonly Label _subline = Ui.Text("", Ui.Body, DarkTheme.SubtleText);
    readonly ContextMenuStrip _more = new();
    ToolStripMenuItem _watchItem = null!, _stopNowItem = null!, _scanItem = null!, _revertItem = null!, _deleteBackupsItem = null!;

    // the video being worked on
    readonly PictureBox _thumb = new() { SizeMode = PictureBoxSizeMode.Zoom, Width = 320, Height = 180, Margin = new Padding(0, 0, 14, 0), BackColor = Color.FromArgb(28, 28, 30) };
    readonly Label _nowTitle = Ui.Text("", Ui.Title);
    readonly Label _nowDetail = Ui.Text("", Ui.Body, DarkTheme.SubtleText);
    readonly ThinProgress _nowBar = new() { Dock = DockStyle.Top, Margin = new Padding(0, 8, 0, 8) };
    readonly LineList _nowAlso = new() { Dock = DockStyle.Fill, Margin = new Padding(0, 2, 0, 0) };
    readonly Label _insight = Ui.Text("", Ui.Body, Ui.Accent);
    Job? _shown;
    string? _thumbFor;

    // numbers
    readonly StatTile _saved = new("Saved so far", Ui.Good);
    readonly StatTile _toSave = new("Still to save", Ui.Accent);
    readonly StatTile _left = new("Time left", Color.FromArgb(196, 181, 253));
    readonly SavingsGraph _graph = new() { Dock = DockStyle.Fill };
    readonly CardPanel _needsCard = new() { Dock = DockStyle.Fill, Visible = false };
    readonly FlowLayoutPanel _needs = new() { Dock = DockStyle.Fill, FlowDirection = FlowDirection.TopDown, WrapContents = false, AutoScroll = true };

    // library list
    readonly ListView _list = new()
    {
        View = View.Details, FullRowSelect = true, Dock = DockStyle.Fill, HideSelection = false, VirtualMode = true, ShowItemToolTips = true,
    };
    readonly List<Job> _view = new();
    Filter _filter = Filter.All;
    readonly Dictionary<Filter, Button> _filterButtons = new();
    readonly Label _footer = Ui.Text("", Ui.Small, DarkTheme.SubtleText);

    readonly System.Windows.Forms.Timer _refresh = new() { Interval = 5000 };

    enum Filter { All, Waiting, Done, Problems, Skipped }

    public MainForm(AppSettings settings, History history, string? startupCommand = null)
    {
        _settings = settings;
        Text = "any2hevc";
        Font = Ui.Body;
        StartPosition = FormStartPosition.CenterScreen;
        AutoScaleMode = AutoScaleMode.Dpi;
        Size = new Size(1240, 860);
        MinimumSize = new Size(980, 680);
        Padding = new Padding(12);
        Icon = LoadAppIcon();

        _engine = new Engine(settings, history);
        _engine.Logged += OnLogged;
        _engine.JobChanged += j =>
        {
            UpdateRow(j);
            if (j == _shown || j.State == JobState.Working) ShowNow();
            UpdateState(); // "9 waiting" and the filter counts, as files start
        };
        _engine.Progress += OnProgress;
        _engine.ListReset += RebuildList;
        _engine.JobAdded += _ => RebuildList();
        _engine.StateChanged += UpdateState;
        _engine.Insight += (j, text) => { if (j == _shown) _insight.Text = text; };
        _engine.QueueEnded += (encoded, failed, stopped) => TrayQueueEnded(encoded, failed, stopped);
        Connect();

        // The built-in AI: set up with the app, stops with it; loaded only while subtitles or the chat need it.
        _ai = new AiHost(settings.AiFolder.Length > 0 ? settings.AiFolder : null, _engine.Log) { OnDemand = true, LowPriority = settings.LowPriority };
        _ai.Changed += () => { if (IsHandleCreated) BeginInvoke(UpdateAi); };
        _engine.Advisor = new Advisor(_ai, _engine.Log);
        _chat = new ChatSession(_engine, () => _ai.Client);
        var glossaries = new Glossaries(Path.Combine(AppSettings.DataDir, "glossaries"));
        var speech = new Speech(_ai.Folder, _ai, _engine.Log);
        _engine.SubtitleTools = () => new SubtitleTools
        {
            Ai = _ai.CanWake ? _ai.Client : null,
            Glossaries = glossaries,
            Online = _settings.OpenSubtitlesApiKey.Length > 0
                ? new OpenSubtitles(_settings.OpenSubtitlesApiKey, _settings.OpenSubtitlesUser, _settings.OpenSubtitlesPassword) : null,
            Speech = speech,
            Nvidia = _ai.Backend == "cuda",
            AllowSpeech = _settings.SubtitlesFromSpeech,
            Clean = new CleanOptions { RemoveHearingImpaired = _settings.RemoveHearingImpaired },
        };

        _go = Ui.Button("Start", async (_, _) => await GoAsync(), accent: true);
        _go.MinimumSize = new Size(150, 44);
        _go.Font = Ui.Headline;

        var root = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 5 };
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 300));
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.Controls.Add(BuildHeader(), 0, 0);
        root.Controls.Add(BuildTop(), 0, 1);
        root.Controls.Add(BuildList(), 0, 2);
        var foot = new TableLayoutPanel { Dock = DockStyle.Top, AutoSize = true, ColumnCount = 2, Margin = new Padding(6, 4, 6, 0) };
        foot.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        foot.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        foot.Controls.Add(_footer, 0, 0);
        foot.Controls.Add(_aiStatus, 1, 0);
        root.Controls.Add(foot, 0, 3);
        // The subtitle sweep's line, right under the AI's status: a row of its own, so its length takes no room from the
        // footer's text (it's hidden while no sweep runs).
        _sweepLine.Anchor = AnchorStyles.Right;
        _sweepLine.Margin = new Padding(6, 0, 6, 2);
        _sweepLine.Visible = false;
        root.Controls.Add(_sweepLine, 0, 4);
        Controls.Add(root);
        EnableFolderDrop(this);

        DarkTheme.Apply(this);
        DarkTheme.Apply(_list.ContextMenuStrip!);
        DarkTheme.Apply(_more);
        HandleCreated += (_, _) => DarkTheme.ApplyTitleBar(this);
        _refresh.Tick += (_, _) => UpdateNumbers();
        Shown += async (_, _) =>
        {
            ActiveControl = _list; // not the ⋯ button, which then showed a bright focus border
            UpdateState();
            UpdateNumbers();
            ShowNow();
            _refresh.Start();
            // Always set up: the chat, the Subtitles button and new files may need it. It loads nothing until one asks.
            _ = _ai.StartAsync(_settings.AiModel.Length > 0 ? _settings.AiModel : null);
            UpdateAi();
            // A launch's "Turn on/off watch mode" counts from the launch (Engine.StartUpAsync), not after the start.
            await _engine.StartUpAsync(startupCommand);
            if (startupCommand is CmdWatchOn or CmdWatchOff) startupCommand = null;
            UpdateJumpList();
            // Not a launch's Start (or Subtitles, which carries on a stopped queue too) once he stopped it during the scan
            // (else his later stop would be undone).
            if (startupCommand is not null && !(startupCommand is CmdStart or CmdSubtitles && _engine.AutoRunHeld)) await RunCommandAsync(startupCommand);
        };
        FormClosing += OnClosing;
        SetupTray();
    }

    /// <summary>Connects Sonarr / Radarr / Plex when they are set up (original languages, rescans).</summary>
    void Connect()
    {
        var servers = Servers.Create(_settings, _engine.Log);
        if (servers is not null)
            servers.Warning += (key, text) => { if (IsHandleCreated) BeginInvoke(() => _engine.Notify(key, text)); };
        _engine.Metadata = servers;
    }

    // ---------- layout ----------

    Control BuildHeader()
    {
        var more = Ui.Button("⋯", (s, _) => _more.Show((Control)s!, new Point(0, ((Control)s!).Height)));
        more.Font = Ui.Headline;
        var settings = Ui.Button("Settings", (_, _) => OpenSettings());
        _ask = Ui.Button("Ask the AI", (_, _) =>
        {
            if (!_ai.CanChat) return;
            using var f = new ChatForm(_chat);
            f.ShowDialog(this);
        });
        _scanItem = new ToolStripMenuItem("Scan the library now", null, async (_, _) => await _engine.ScanAsync());
        _stopNowItem = new ToolStripMenuItem("Stop now (the current files keep their originals)", null, (_, _) => _engine.StopNow());
        _watchItem = new ToolStripMenuItem("Watch for new files", null, async (_, _) => await _engine.SetWatchingAsync(!_settings.WatchMode));
        _revertItem = new ToolStripMenuItem("Revert to the originals…", null, async (_, _) => await RevertAsync());
        _deleteBackupsItem = new ToolStripMenuItem("Delete backups…", null, async (_, _) => await DeleteBackupsAsync());
        _more.Items.AddRange(new ToolStripItem[]
        {
            _scanItem, _stopNowItem, _watchItem, new ToolStripSeparator(),
            _revertItem, _deleteBackupsItem, new ToolStripSeparator(),
            new ToolStripMenuItem("Open the log", null, (_, _) => OpenPath(_engine.LogPath)),
            new ToolStripMenuItem("Open the data folder", null, (_, _) => OpenPath(AppSettings.DataDir)),
            new ToolStripSeparator(),
            new ToolStripMenuItem("Exit", null, (_, _) => ExitApp()),
        });
        _more.Opening += (_, _) =>
        {
            _watchItem.Checked = _settings.WatchMode;
            _stopNowItem.Enabled = _engine.Running;
            _scanItem.Enabled = !_engine.Running && !_engine.Scanning && !_engine.Busy;
            bool backups = _settings.Handling == OriginalHandling.MoveToBackup || _settings.BackupFolder.Length > 0 ||
                           _engine.History.Safety(dueOnly: false, DateTime.UtcNow).Count > 0;
            _revertItem.Visible = _deleteBackupsItem.Visible = backups;
            _revertItem.Enabled = _deleteBackupsItem.Enabled = !_engine.Running && !_engine.Scanning && !_engine.Busy;
        };

        // Beside Start: the whole library's subtitles, and the switch for new files. Each keeps the width of its longer
        // text, so the header doesn't shift when they change.
        _subs = Ui.Button("Subtitles", async (_, _) => await SubtitlesAsync());
        _subs.MinimumSize = new Size(ButtonWidth("Stop subtitles"), 44);
        _aiNew = new CheckBox
        {
            Appearance = Appearance.Button, AutoSize = true, FlatStyle = FlatStyle.Flat, TextAlign = ContentAlignment.MiddleCenter,
            Padding = new Padding(10, 3, 10, 3), Margin = new Padding(4, 2, 4, 2), MinimumSize = new Size(ButtonWidth("AI for new files: off"), 44),
            Cursor = Cursors.Hand, Tag = DarkTheme.KeepColors, // coloured below: the theme has no switch
        };
        _aiNew.Checked = _settings.AiForNewFiles;
        PaintAiSwitch();
        _aiNew.CheckedChanged += (_, _) =>
        {
            if (_aiNew.Checked != _settings.AiForNewFiles) SetAiForNewFiles(_aiNew.Checked); // not when shown again from the setting
            PaintAiSwitch();
        };
        var tips = new ToolTip { AutoPopDelay = 20000 };
        tips.SetToolTip(_subs, "Makes and checks the subtitles of every file, the AI using only the graphics card's spare room. " +
                               "Files still to convert are converted first. Press again to stop.");
        tips.SetToolTip(_aiNew, "On: each new file gets its subtitles from the AI while it's converted. Off: new files wait for the Subtitles button.");
        var left = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Margin = Padding.Empty };
        left.Controls.AddRange(new Control[] { _go, _subs, _aiNew });

        var words = new FlowLayoutPanel { FlowDirection = FlowDirection.TopDown, AutoSize = true, WrapContents = false, Margin = new Padding(14, 2, 0, 0) };
        words.Controls.AddRange(new Control[] { _headline, _subline });
        var right = new FlowLayoutPanel { FlowDirection = FlowDirection.RightToLeft, AutoSize = true, WrapContents = false, Anchor = AnchorStyles.Right, Dock = DockStyle.Right };
        right.Controls.AddRange(new Control[] { more, settings, _ask });

        var t = new TableLayoutPanel { Dock = DockStyle.Top, AutoSize = true, ColumnCount = 3, Margin = new Padding(6, 0, 6, 6) };
        t.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        t.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        t.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        t.Controls.Add(left, 0, 0);
        t.Controls.Add(words, 1, 0);
        t.Controls.Add(right, 2, 0);
        // The headline and the line under it wrap in the room the buttons leave: a long line doesn't fit beside them in a
        // small window. The buttons' widths never change, so the room changes only with the window's.
        t.SizeChanged += (_, _) => _headline.MaximumSize = _subline.MaximumSize = new Size(Math.Max(100, t.ClientSize.Width -
            left.PreferredSize.Width - left.Margin.Horizontal - right.PreferredSize.Width - right.Margin.Horizontal - words.Margin.Horizontal), 0);
        return t;
    }

    /// <summary>The width a dashboard button needs for this text. Also the switch's: a check box in button style measures
    /// for another look than the flat one it's drawn with, and its text wrapped, the "on" or "off" cut away.</summary>
    static int ButtonWidth(string text)
    {
        using var probe = Ui.Button(text, (_, _) => { });
        probe.Font = Ui.Body;
        return probe.PreferredSize.Width;
    }

    Control BuildTop()
    {
        // Left: the video being worked on.
        var now = new CardPanel { Dock = DockStyle.Fill };
        var text = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 6 };
        text.Controls.Add(Ui.Text("NOW", Ui.Small, DarkTheme.SubtleText), 0, 0);
        text.Controls.Add(_nowTitle, 0, 1);
        text.Controls.Add(_nowDetail, 0, 2);
        text.Controls.Add(_nowBar, 0, 3);
        text.Controls.Add(_insight, 0, 4);
        text.Controls.Add(_nowAlso, 0, 5);
        for (int i = 0; i < 5; i++) text.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        text.RowStyles.Add(new RowStyle(SizeType.Percent, 100)); // the other files being converted get the rest
        foreach (var l in new[] { _nowTitle, _nowDetail, _insight }) { l.AutoSize = false; l.Dock = DockStyle.Top; l.AutoEllipsis = true; l.Height = l.Font.Height + 6; }
        var row = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2 };
        row.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        row.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        row.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        row.Controls.Add(_thumb, 0, 0);
        row.Controls.Add(text, 1, 0);
        now.Controls.Add(row);

        // Right: the numbers, the graph, and anything that needs the user.
        var tiles = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 3, Margin = Padding.Empty };
        for (int i = 0; i < 3; i++) tiles.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 33.3f));
        tiles.Controls.Add(_saved, 0, 0);
        tiles.Controls.Add(_toSave, 1, 0);
        tiles.Controls.Add(_left, 2, 0);

        var graphCard = new CardPanel { Dock = DockStyle.Fill };
        graphCard.Controls.Add(_graph);
        _needsCard.Controls.Add(_needs);
        _needs.SizeChanged += (_, _) => FitNeedsYou();
        // The "needs you" column only takes room while it has something in it.
        var lower = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, Margin = Padding.Empty };
        lower.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        lower.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 0));
        lower.Controls.Add(graphCard, 0, 0);
        lower.Controls.Add(_needsCard, 1, 0);
        _needsCard.VisibleChanged += (_, _) =>
        {
            lower.ColumnStyles[0] = new ColumnStyle(SizeType.Percent, _needsCard.Visible ? 55 : 100);
            lower.ColumnStyles[1] = _needsCard.Visible ? new ColumnStyle(SizeType.Percent, 45) : new ColumnStyle(SizeType.Absolute, 0);
        };

        var side = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 2, Margin = Padding.Empty };
        side.RowStyles.Add(new RowStyle(SizeType.Absolute, 104));
        side.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        side.Controls.Add(tiles, 0, 0);
        side.Controls.Add(lower, 0, 1);

        var top = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, Margin = Padding.Empty };
        top.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
        top.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
        top.Controls.Add(now, 0, 0);
        top.Controls.Add(side, 1, 0);
        return top;
    }

    Control BuildList()
    {
        _list.Columns.Add("File", 430);
        _list.Columns.Add("Size", 85);
        _list.Columns.Add("New size", 85);
        _list.Columns.Add("Saved", 65);
        _list.Columns.Add("Status", 330);
        _list.Columns.Add("Finished", 125);
        _list.RetrieveVirtualItem += (_, e) => e.Item = MakeItem(_view[e.ItemIndex]);
        _list.ColumnClick += (_, e) =>
        {
            if (e.Column is not (ColFile or ColSize or ColFinished)) return;
            // Each click: ascending, descending, then back to queue order.
            if (e.Column != _sortCol) (_sortCol, _sortDesc) = (e.Column, false);
            else if (!_sortDesc) _sortDesc = true;
            else _sortCol = -1;
            RebuildList();
        };
        _list.DoubleClick += (_, _) => { if (SelectedJobs().FirstOrDefault() is { } j) ShowInExplorer(j); };

        var menu = new ContextMenuStrip();
        menu.Items.Add("Skip (never convert)", null, (_, _) => _engine.Skip(SelectedJobs().ToList()));
        menu.Items.Add("Queue again", null, (_, _) => _engine.Retry(SelectedJobs().ToList()));
        menu.Items.Add("Show in Explorer", null, (_, _) => { if (SelectedJobs().FirstOrDefault() is { } j) ShowInExplorer(j); });
        _list.ContextMenuStrip = menu;

        var filters = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Dock = DockStyle.Top, Margin = new Padding(6, 6, 6, 2) };
        filters.Controls.Add(Ui.Text("LIBRARY", Ui.Small, DarkTheme.SubtleText));
        foreach (var f in Enum.GetValues<Filter>())
        {
            var b = Ui.Button(f.ToString(), (_, _) => { _filter = f; RebuildList(); });
            b.Margin = new Padding(6, 0, 0, 0);
            _filterButtons[f] = b;
            filters.Controls.Add(b);
        }
        var t = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 2, Margin = new Padding(6, 6, 6, 0) };
        t.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        t.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        t.Controls.Add(filters, 0, 0);
        t.Controls.Add(_list, 0, 1);
        return t;
    }

    // ---------- start / pause ----------

    async Task GoAsync()
    {
        if (_engine.Running)
        {
            TogglePause();
            return;
        }
        if (_settings.Folders.Count == 0)
        {
            OpenSettings();
            return;
        }
        if (!_engine.ScannedOnce) await _engine.ScanAsync();
        await _engine.RunAsync();
    }

    void TogglePause()
    {
        if (_engine.Paused) _engine.Resume();
        else _engine.Pause();
    }

    /// <summary>The Subtitles button: the whole library's subtitles, or, while they're being done, a stop.</summary>
    async Task SubtitlesAsync()
    {
        if (_settings.SubtitleSweep) _engine.StopSubtitleSweep();
        else if (_settings.Folders.Count == 0) OpenSettings();
        else
        {
            var sweep = _engine.StartSubtitleSweepAsync();
            UpdateState(); // "Stop subtitles" at once: the sweep goes on until the queue ends
            await sweep;
        }
        UpdateState();
    }

    /// <summary>The "AI for new files" switch, from the dashboard or a command: saved at once (turned on, its owed files queued).</summary>
    void SetAiForNewFiles(bool on)
    {
        _engine.SetAiForNewFiles(on); // its StateChanged redraws the switch and the jump list
    }

    // A switch, not a button: green and "on" while new files get the AI, grey and "off" while they don't.
    static readonly Color SwitchOn = Color.FromArgb(22, 101, 52), SwitchOnHover = Color.FromArgb(21, 128, 61);

    void PaintAiSwitch()
    {
        bool on = _aiNew.Checked;
        _aiNew.Text = on ? "AI for new files: on" : "AI for new files: off";
        _aiNew.BackColor = DarkTheme.Surface; // shown while off; on, the checked colour below
        _aiNew.ForeColor = on ? Color.White : DarkTheme.SubtleText;
        _aiNew.FlatAppearance.CheckedBackColor = SwitchOn;
        _aiNew.FlatAppearance.BorderColor = on ? Ui.Good : DarkTheme.Border;
        _aiNew.FlatAppearance.MouseOverBackColor = on ? SwitchOnHover : DarkTheme.Highlight; // else the pointer over it hid its state
    }

    /// <summary>Shows what the AI is doing, and offers the chat once it's ready.</summary>
    bool _aiCouldWake;

    void UpdateAi()
    {
        // The moment the AI can answer again (not each time it wakes): the new files it owes subtitles, and the sweep's files
        // that waited for it, are queued. The engine keeps the rest of the library AI-free.
        if (_ai.CanWake && !_aiCouldWake) _engine.AiCanWake();
        _aiCouldWake = _ai.CanWake;
        _ask.Enabled = _ai.CanChat;
        _aiStatus.Text = _ai.Status.Length > 0 ? _ai.Status : "AI starting…";
        _aiStatus.ForeColor = _ai.State switch { AiState.Ready => Ui.Good, AiState.Failed => Ui.Warn, _ => DarkTheme.SubtleText };
        _engine.NoteAi(_ai.State, _ai.Status);
        // A bigger model would fit now (a new card, or a better one in this version): ask before downloading it.
        if (_ai.CanWake && _settings.AiModel.Length == 0 && _ai.Model is { } m && m.Id != "test" &&
            AiCatalog.ForVram(_ai.VramGb) is { } best && best.Id != m.Id && best.MinVramGb > m.MinVramGb)
            _engine.Notify("ai-upgrade", $"A better AI model fits this PC: {best.Name} ({Tools.Size(best.TotalBytes)}). Choose it in Settings > AI to download it.");
    }

    void OpenSettings()
    {
        var before = string.Join("|", _settings.Folders);
        var connections = Servers.Signature(_settings);
        var model = _settings.AiModel;
        bool aiNew = _settings.AiForNewFiles;
        using (var f = new SettingsForm(_settings, _engine, _ai))
            f.ShowDialog(this);
        // Its switch is set as it's ticked there: switched across the dialog, as from the dashboard (owed files queued).
        _engine.SetAiForNewFiles(_settings.AiForNewFiles, was: aiNew);
        _settings.Save();
        _ai.LowPriority = _settings.LowPriority;
        if (Servers.Signature(_settings) != connections) Connect();
        if (string.Join("|", _settings.Folders) != before) _ = RescanAfterFolderChangeAsync();
        if (_settings.AiModel != model) _ = RestartAiAsync();
        UpdateState(); // the dashboard's switch too: Settings has it as well
    }

    /// <summary>Another model chosen: the AI is set up again with it (a stop would kill an awake engine, so only then).</summary>
    async Task RestartAiAsync()
    {
        await _ai.StopAsync();
        await _ai.StartAsync(_settings.AiModel.Length > 0 ? _settings.AiModel : null);
        UpdateAi();
    }

    async Task RescanAfterFolderChangeAsync()
    {
        if (_engine.Running) return; // picked up by watch mode's re-check, and the next scan
        await _engine.ScanAsync();
        if (_settings.WatchMode) _engine.StartWatching();
    }

    // ---------- folders dragged in ----------

    void AddFolders(IEnumerable<string> paths)
    {
        bool added = false;
        foreach (var raw in paths)
        {
            var path = raw.Length > 3 ? raw.TrimEnd('\\', '/') : raw; // keep "D:\"
            if (_settings.Folders.Contains(path, StringComparer.OrdinalIgnoreCase)) continue;
            if (Any2Hevc.Library.WhyNotALibrary(path) is { } why)
            {
                MessageBox.Show(this, $"{path}\n\n{why}", Text, MessageBoxButtons.OK, MessageBoxIcon.Information);
                continue;
            }
            _settings.Folders.Add(path);
            _engine.Log($"Added library folder {path}");
            added = true;
        }
        if (!added) return;
        _settings.Save();
        _ = RescanAfterFolderChangeAsync();
    }

    /// <summary>Folders dragged from Explorer onto any part of the window are added as library folders.</summary>
    void EnableFolderDrop(Control c)
    {
        c.AllowDrop = true;
        c.DragEnter += (_, e) => e.Effect = DroppedFolders(e).Count > 0 && !_engine.Busy ? DragDropEffects.Link : DragDropEffects.None;
        c.DragDrop += (_, e) => { if (!_engine.Busy) AddFolders(DroppedFolders(e)); };
        foreach (Control child in c.Controls) EnableFolderDrop(child);
    }

    static List<string> DroppedFolders(DragEventArgs e) =>
        e.Data?.GetData(DataFormats.FileDrop) is string[] items ? items.Where(Directory.Exists).ToList() : new();

    // ---------- state shown ----------

    void UpdateState()
    {
        var t = _engine.GetTotals();
        // Files that only get their subtitles aren't converted: like the totals, these count conversions only (the
        // sweep's line under the AI's status counts the rest).
        int working = _engine.Jobs.Count(j => j.State == JobState.Working && !j.SubtitlesOnly);
        int waiting = _engine.Jobs.Count(j => j.State == JobState.Pending && !j.SubtitlesOnly);
        string head, sub;
        if (_settings.Folders.Count == 0)
        {
            head = "Add your library";
            sub = "Drag your movie and TV folders onto this window, or open Settings.";
        }
        else if (_engine.Scanning)
        {
            head = "Reading your library…";
            sub = _engine.Status;
        }
        else if (_engine.Busy)
        {
            head = "Working on backups…";
            sub = _engine.Status;
        }
        else if (_engine.Running)
        {
            var subtitles = _engine.SubtitlesState; // nothing to convert: the sweep's lane, or a converted file's subtitles
            head = _engine.Paused ? "Paused" : _engine.StopAfterCurrent ? "Finishing the current files, then stopping"
                : subtitles is not null ? subtitles
                : working > 1 ? $"Converting {working} files"
                : working == 0 && _engine.Jobs.Any(j => j.State == JobState.Working) ? "Working on subtitles" : "Converting";
            sub = (_engine.Paused ? "Press Resume to carry on where it stopped · " : "") +
                  (subtitles is null ? $"{waiting} waiting · {Encoders.DisplayName(_engine.ActiveEncoder ?? _settings.Encoder)}"
                      : $"{_engine.Jobs.Count(j => j.State == JobState.Pending && j.SubtitlesOnly)} waiting for their subtitles") +
                  (_settings.WatchMode ? " · watching for new files" : "");
        }
        else if (waiting > 0 || _engine.HeldFiles > 0) // subtitle work waits too (a stop's, or queued for his Start)
        {
            head = _engine.AutoRunHeld && _settings.WatchMode ? "Stopped" : "Ready";
            sub = (waiting > 0 ? $"{waiting} files ({Tools.Size(t.PendingBytes)}) waiting" : $"{_engine.HeldFiles} waiting for their subtitles") +
                  (_engine.AutoRunHeld && _settings.WatchMode ? " · carries on when a new file arrives, or press Start" : "");
        }
        else
        {
            // Not while subtitles wait their turn (a stop during the sweep): Start carries on with them.
            head = _engine.ScannedOnce && !_engine.Jobs.Any(j => j.State == JobState.Pending) ? "All done" : "Ready";
            sub = _settings.WatchMode ? "Watching for new files: they're converted as soon as they arrive." : "Press Start to look for files to convert.";
        }
        _headline.Text = head;
        _subline.Text = sub;
        _go.Text = _engine.Running ? (_engine.Paused ? "Resume" : "Pause") : "Start";
        _go.Enabled = !_engine.Scanning && !_engine.Busy;
        _subs.Text = _settings.SubtitleSweep ? "Stop subtitles" : "Subtitles";
        _subs.Enabled = !_engine.Busy; // pressed while the library is read, the sweep starts at the scan's end
        _aiNew.Checked = _settings.AiForNewFiles; // also changed by Settings, a command or the chat
        foreach (var (f, b) in _filterButtons)
        {
            // Counted here, not only when the list is rebuilt: files finishing change them.
            int n = f switch
            {
                Filter.Waiting => _engine.Jobs.Count(j => j.State is JobState.Pending or JobState.Working), // the rows it shows, subtitle work too
                Filter.Done => _engine.Jobs.Count(j => j.State == JobState.Done),
                Filter.Problems => _engine.Jobs.Count(j => j.State == JobState.Failed),
                Filter.Skipped => _engine.Jobs.Count(j => j.State == JobState.Skipped),
                _ => _engine.Jobs.Count,
            };
            b.Text = $"{f} ({n})";
            bool on = f == _filter;
            b.BackColor = on ? Ui.Accent : DarkTheme.Surface;
            b.ForeColor = on ? Color.White : DarkTheme.Text;
            b.Tag = DarkTheme.KeepColors;
        }
        UpdateNeedsYou();
        UpdateNumbers();
        UpdateTray();
        UpdateJumpList();
        if (!_engine.Running && _shown is { State: not JobState.Working }) ShowNow();
    }

    void UpdateNumbers()
    {
        var t = _engine.GetTotals();
        _saved.Set(Tools.Size(t.Saved), $"{t.Done} files converted");
        _toSave.Set(t.Pending > 0 ? "~" + Tools.Size(t.PredictedSaving) : "—", t.Pending > 0 ? $"from {t.Pending} files ({Tools.Size(t.PendingBytes)})" : "nothing waiting");
        _left.Set(t.TimeLeft is { } left ? Ui.Duration(left) : t.Pending > 0 ? "…" : "—",
            t.TimeLeft is { } l2 ? $"done around {DateTime.Now + l2:ddd d MMM, HH:mm}" : t.Pending > 0 ? "known after the first files" : "");
        _graph.Set(_engine.SavingsByDay(30));
        _footer.Text = $"{t.Files} video files in {_settings.Folders.Count} folder(s) · {t.Pending} to convert · " +
                       $"{t.Done} converted, {Tools.Size(t.Saved)} saved" + (_settings.WatchMode ? " · watching for new files" : "");
        // Shown while the Subtitles button's sweep is on (to its end), with what it waits for.
        var (subsDone, subsTotal, subsWaits) = _engine.SweepProgress;
        var subs = string.Join(" · ", new[] { subsTotal > 0 ? $"{subsDone:N0} of {subsTotal:N0} files" : "", subsWaits ?? "" }.Where(s => s.Length > 0));
        _sweepLine.Text = "Subtitles: " + (subs.Length > 0 ? subs : "starting…");
        _sweepLine.Visible = _settings.SubtitleSweep;
    }

    string _needsShown = "";

    void UpdateNeedsYou()
    {
        var items = _engine.NeedsYou.ToList();
        var key = string.Join("\n", items.Select(a => a.Key + a.Text));
        if (key == _needsShown) return; // rebuilt only when it changes (no flicker)
        _needsShown = key;
        _needsCard.Visible = items.Count > 0;
        _needs.SuspendLayout();
        _needs.Controls.Clear();
        _needs.Controls.Add(Ui.Text("NEEDS YOU", Ui.Small, Ui.Warn));
        foreach (var a in items)
        {
            var row = new FlowLayoutPanel { AutoSize = true, WrapContents = false, FlowDirection = FlowDirection.LeftToRight, Margin = new Padding(0, 4, 0, 4) };
            var text = Ui.Text(a.Text, Ui.Body);
            var ok = Ui.Button("OK", (_, _) => _engine.Dismiss(a.Key));
            row.Controls.Add(text);
            row.Controls.Add(ok);
            _needs.Controls.Add(row);
        }
        DarkTheme.Apply(_needs);
        FitNeedsYou();
        _needs.ResumeLayout();
    }

    // The texts wrap to the card's width, which is only known after layout and changes with the window.
    void FitNeedsYou()
    {
        foreach (var row in _needs.Controls.OfType<FlowLayoutPanel>())
        {
            Control text = row.Controls[0], ok = row.Controls[1];
            int room = _needs.ClientSize.Width - SystemInformation.VerticalScrollBarWidth - row.Margin.Horizontal -
                       text.Margin.Horizontal - ok.Margin.Horizontal - ok.PreferredSize.Width;
            text.MaximumSize = new Size(Math.Max(60, room), 0);
        }
    }

    void OnProgress(Job job, string text, double frac)
    {
        UpdateRow(job);
        if (_shown is null || _shown.State != JobState.Working) _shown = job;
        if (job == _shown)
        {
            _nowDetail.Text = text;
            _nowBar.Value = frac;
            TrayProgress(job, text, frac); // one file's pie: twelve would make it jump
        }
        ShowAlso();
    }

    void ShowNow()
    {
        var job = _engine.Jobs.FirstOrDefault(j => j.State == JobState.Working);
        if (job is not null) _shown = job;
        if (_shown is null || (job is null && _shown.State == JobState.Working))
        {
            _nowTitle.Text = _settings.Folders.Count == 0 ? "Nothing yet" : _engine.Jobs.Count == 0 ? "Nothing to show yet" : "Nothing converting right now";
            _nowDetail.Text = _settings.Folders.Count == 0 ? "Drag your library folders onto this window." : "";
            _nowBar.Value = -2;
            _insight.Text = "";
            _nowAlso.Set(Array.Empty<string>());
            SetThumb(null);
            return;
        }
        _nowTitle.Text = Path.GetFileNameWithoutExtension(_shown.Path);
        if (_shown.State != JobState.Working)
        {
            _nowDetail.Text = (_shown.State == JobState.Done ? "Last finished: " : "") + _shown.Status;
            _nowBar.Value = _shown.State == JobState.Done ? 1 : -2;
        }
        SetThumb(_shown);
        ShowAlso();
    }

    void ShowAlso()
    {
        var others = _engine.Jobs.Where(j => j.State == JobState.Working && j != _shown)
            .Select(o => $"{Path.GetFileNameWithoutExtension(o.Path)} · {o.Status}").ToList();
        if (others.Count > 0) others[0] = "Also: " + others[0];
        _nowAlso.Set(others);
    }

    async void SetThumb(Job? job)
    {
        var path = job?.State == JobState.Done ? job.NewPath ?? job.Path : job?.Path;
        if (path == _thumbFor) return;
        _thumbFor = path;
        if (path is null || job?.Media is null)
        {
            var old = _thumb.Image;
            _thumb.Image = null;
            old?.Dispose();
            return;
        }
        var img = await Thumbnails.GetAsync(path, job.Media);
        if (_thumbFor != path) { img?.Dispose(); return; }
        var prev = _thumb.Image;
        _thumb.Image = img;
        prev?.Dispose();
    }

    // ---------- the list ----------

    const int ColFile = 0, ColSize = 1, ColFinished = 5;
    int _sortCol = -1;
    bool _sortDesc;

    void RebuildList()
    {
        IEnumerable<Job> jobs = _engine.Jobs;
        jobs = _filter switch
        {
            Filter.Waiting => jobs.Where(j => j.State is JobState.Pending or JobState.Working),
            Filter.Done => jobs.Where(j => j.State == JobState.Done),
            Filter.Problems => jobs.Where(j => j.State == JobState.Failed),
            Filter.Skipped => jobs.Where(j => j.State == JobState.Skipped),
            _ => jobs,
        };
        var list = jobs.ToList();
        if (_sortCol >= 0) list.Sort(new JobSorter(_sortCol, _sortDesc));
        _view.Clear();
        _view.AddRange(list);
        _list.VirtualListSize = _view.Count;
        _list.Columns[ColFile].Text = "File" + Arrow(ColFile);
        _list.Columns[ColSize].Text = "Size" + Arrow(ColSize);
        _list.Columns[ColFinished].Text = "Finished" + Arrow(ColFinished);
        _list.Invalidate();
        UpdateState();
    }

    string Arrow(int col) => _sortCol == col ? (_sortDesc ? " ▼" : " ▲") : "";

    void UpdateRow(Job j)
    {
        int i = _view.IndexOf(j);
        if (i >= 0 && i < _list.VirtualListSize) _list.RedrawItems(i, i, false);
    }

    static readonly Color DoneColor = Color.FromArgb(120, 200, 130);
    static readonly Color FailedColor = Color.FromArgb(235, 115, 115);
    static readonly Color WorkingColor = Color.FromArgb(110, 175, 255);

    static ListViewItem MakeItem(Job j)
    {
        var m = j.Media;
        long? before = j.OriginalSize ?? m?.Size;
        var saved = j.NewSize is { } n && before > 0 ? $"{1 - n / (double)before:P0}" : "";
        var status = j.State == JobState.Pending && j.Status.Length == 0 ? "Waiting" : j.Status;
        var item = new ListViewItem(new[]
        {
            Path.GetRelativePath(j.Root, j.State == JobState.Done ? j.NewPath ?? j.Path : j.Path), // the .ts became an .mkv
            before is { } b ? Tools.Size(b) : "",
            j.NewSize is { } ns ? Tools.Size(ns) : "",
            saved,
            status,
            j.Finished?.ToString("yyyy-MM-dd HH:mm") ?? "",
        })
        {
            Tag = j,
            ToolTipText = j.Path + (m is null ? "" : $"\n{m.VideoCodec} {m.Resolution}{(m.IsHdr ? " HDR" : "")}" +
                (j.Crop is { } c ? $" → {c}" : "") + (j.Downscaled is { } d ? $" → {d}" : "") +
                (j.Quality is { } q ? $" · {j.QualityName} {q}" : "") + (j.FullVmaf is { } v ? $" · VMAF {v:0.0}" : "")),
            ForeColor = j.State switch
            {
                JobState.Done => DoneColor,
                JobState.Failed => FailedColor,
                JobState.Working => WorkingColor,
                JobState.Skipped => DarkTheme.SubtleText,
                _ => DarkTheme.Text,
            },
            BackColor = DarkTheme.Surface,
        };
        return item;
    }

    IEnumerable<Job> SelectedJobs() => _list.SelectedIndices.Cast<int>().Where(i => i < _view.Count).Select(i => _view[i]);

    sealed class JobSorter(int column, bool descending) : IComparer<Job>
    {
        [System.Runtime.InteropServices.DllImport("shlwapi.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
        static extern int StrCmpLogicalW(string a, string b); // Explorer's order: "E2" before "E10"

        public int Compare(Job? a, Job? b)
        {
            if (a is null || b is null) return 0;
            int c;
            switch (column)
            {
                case ColFinished:
                    // Unfinished files stay at the bottom either way.
                    if (a.Finished is null || b.Finished is null) return (a.Finished is null).CompareTo(b.Finished is null);
                    c = a.Finished.Value.CompareTo(b.Finished.Value);
                    break;
                case ColSize:
                    c = (a.OriginalSize ?? a.Media?.Size ?? 0).CompareTo(b.OriginalSize ?? b.Media?.Size ?? 0);
                    break;
                default:
                    c = StrCmpLogicalW(Path.GetRelativePath(a.Root, a.Path), Path.GetRelativePath(b.Root, b.Path));
                    break;
            }
            return descending ? -c : c;
        }
    }

    static void ShowInExplorer(Job j)
    {
        var path = File.Exists(j.Path) ? j.Path : j.NewPath ?? j.Path;
        try { System.Diagnostics.Process.Start("explorer.exe", $"/select,\"{path}\""); } catch { }
    }

    static void OpenPath(string path)
    {
        try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(path) { UseShellExecute = true }); } catch { }
    }

    void OnLogged(string line) { /* the log is in the file; the dashboard shows the outcome, not the play-by-play */ }

    // ---------- revert and backups (backup mode) ----------

    async Task RevertAsync()
    {
        var plan = await _engine.PrepareRevertAsync(forDelete: false);
        if (plan.Items.Count == 0)
        {
            MessageBox.Show(this, "Nothing to revert: no converted file has its original in the backup folder or the safety net." +
                (plan.Skipped.Count > 0 ? $"\n\n{plan.Skipped.Count} converted files were checked; see the log for why each was left." : ""),
                Text, MessageBoxButtons.OK, MessageBoxIcon.Information);
            foreach (var s in plan.Skipped) _engine.Log("  revert: " + s);
            return;
        }
        long hevc = plan.Items.Sum(i => i.ConvertedSize), originals = plan.Items.Sum(i => i.OriginalSize);
        var msg = $"Revert {plan.Items.Count} converted files?\n\n" +
                  $"• The converted files ({Tools.Size(hevc)}) are deleted from the library.\n" +
                  $"• Their originals ({Tools.Size(originals)}) are moved back from the backup folder or the safety net.\n" +
                  "• The list is cleared; it's rebuilt by the next scan.\n" +
                  (plan.Skipped.Count > 0 ? $"\n{plan.Skipped.Count} other converted files can't be reverted and are left as they are (see the log).\n" : "") +
                  (_settings.WatchMode ? "\nWatch mode is switched off, or the originals would be converted again straight away.\n" : "") +
                  "\nThe converted files can't be recovered afterwards.";
        if (MessageBox.Show(this, msg, "Revert converted files", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes)
            return;
        var (done, failed) = await _engine.RevertAsync(plan, (i, n, name) => { _headline.Text = $"Reverting {i + 1} / {n}"; _subline.Text = name; });
        _engine.Log($"Reverted {done} files" + (failed > 0 ? $", {failed} failed" : ""));
        UpdateState();
        if (_closeWhenStopped) Close();
    }

    async Task DeleteBackupsAsync()
    {
        var plan = await _engine.PrepareRevertAsync(forDelete: true);
        if (plan.Items.Count == 0)
        {
            MessageBox.Show(this, "No backups to delete: no converted file has its original in the backup folder.", Text,
                MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }
        long originals = plan.Items.Sum(i => i.OriginalSize);
        int n = plan.Items.Count;
        if (MessageBox.Show(this, $"Delete {n} backups ({Tools.Size(originals)}) from the backup folder?\n\n" +
                "• The originals are deleted permanently, not to the Recycle Bin.\n" +
                "• The converted files stay in the library as they are.\n• Revert is no longer possible for these files.",
                "Delete backups", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes)
            return;
        if (MessageBox.Show(this, $"Are you sure? {n} original files ({Tools.Size(originals)}) will be gone for good.", "Delete backups: last check",
                MessageBoxButtons.YesNo, MessageBoxIcon.Stop, MessageBoxDefaultButton.Button2) != DialogResult.Yes)
            return;
        var (done, failed, freed) = await _engine.DeleteBackupsAsync(plan, (i, total, name) => { _headline.Text = $"Deleting backup {i + 1} / {total}"; _subline.Text = name; });
        _engine.Log($"Deleted {done} backups, {Tools.Size(freed)} freed" + (failed > 0 ? $"; {failed} failed" : ""));
        UpdateState();
        if (_closeWhenStopped) Close();
    }

    // ---------- closing ----------

    void OnClosing(object? sender, FormClosingEventArgs e)
    {
        // Windows is ending the session: never refuse or tear down here (it may still be cancelled). The job object
        // ends ffmpeg and the AI; the swap journals and the queue's running flag finish or redo the work next start.
        if (e.CloseReason == CloseReason.WindowsShutDown) return;
        // The close button hides to the tray; Exit (tray menu) really closes.
        if (!_exiting && e.CloseReason == CloseReason.UserClosing)
        {
            e.Cancel = true;
            HideToTray();
            return;
        }
        if (!_engine.Running && !_engine.Busy)
        {
            _engine.Dispose();
            _ = _ai.StopAsync();
            ChildProcesses.KillAll(); // ffmpeg and the AI engine go with the app
            return;
        }
        e.Cancel = true;
        if (_closeWhenStopped) return;
        if (e.CloseReason == CloseReason.UserClosing &&
            MessageBox.Show(this, _engine.SubtitlesState is not null ? "Subtitles are being made. Stop and quit? (Each file keeps the subtitles it has.)"
                    : "Files are being converted. Stop and quit? (Their originals are kept.)", Text,
                MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
        _closeWhenStopped = true;
        _engine.StopThen(() => BeginInvoke(Close));
    }
}
