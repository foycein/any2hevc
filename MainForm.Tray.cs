namespace Any2Hevc;

/// <summary>
/// Tray icon: shows what the app is doing (a pie that fills while encoding, a spinner while testing quality, a dot
/// for watch mode or a queue that only waits, a tick or warning when the queue ends unseen). Closing the window hides
/// it here; encoding and watch mode carry on. Exit is in the tray menu.
/// </summary>
public sealed partial class MainForm
{
    readonly NotifyIcon _tray = new();
    readonly System.Windows.Forms.Timer _trayAnim = new() { Interval = 120 };
    int _trayFrame;
    double _trayProgress = -1;
    string _trayStatus = "";
    /// <summary>Done or Error once a queue ends; cleared when the window is next looked at.</summary>
    IconArt.Badge _trayAlert = IconArt.Badge.None;
    (IconArt.Badge Badge, int Step)? _trayDrawn;
    bool _exiting, _toldAboutTray;
    ToolStripMenuItem? _trayStart, _trayPause, _trayWatch;

    static Icon LoadAppIcon()
    {
        using var s = typeof(MainForm).Assembly.GetManifestResourceStream("any2hevc.ico");
        return s is null ? SystemIcons.Application : new Icon(s);
    }

    void SetupTray()
    {
        var menu = new ContextMenuStrip();
        menu.Items.Add("Open", null, (_, _) => ShowFromTray()).Font = new Font(menu.Font, FontStyle.Bold);
        menu.Items.Add(new ToolStripSeparator());
        _trayStart = new ToolStripMenuItem("Start", null, async (_, _) => await GoAsync());
        _trayPause = new ToolStripMenuItem("Pause", null, (_, _) => TogglePause());
        _trayWatch = new ToolStripMenuItem("Watch for new files", null, async (_, _) => await _engine.SetWatchingAsync(!_settings.WatchMode));
        menu.Items.AddRange(new ToolStripItem[] { _trayStart, _trayPause, _trayWatch, new ToolStripSeparator() });
        menu.Items.Add("Exit", null, (_, _) => ExitApp());
        menu.Opening += (_, _) =>
        {
            _trayStart.Enabled = !_engine.Running && !_engine.Scanning && !_engine.Busy;
            _trayPause.Text = _engine.Paused ? "Resume" : "Pause";
            _trayPause.Enabled = _engine.Running;
            _trayWatch.Checked = _settings.WatchMode;
        };
        DarkTheme.Apply(menu);

        _tray.ContextMenuStrip = menu;
        _tray.MouseClick += (_, e) => { if (e.Button == MouseButtons.Left) ShowFromTray(); };
        _tray.BalloonTipClicked += (_, _) => ShowFromTray();
        _trayAnim.Tick += (_, _) => { _trayFrame = (_trayFrame + 1) % 8; UpdateTray(); };
        Activated += (_, _) =>
        {
            if (_trayAlert == IconArt.Badge.None) return;
            _trayAlert = IconArt.Badge.None;
            UpdateTray();
        };
        FormClosed += (_, _) =>
        {
            _trayAnim.Stop();
            _tray.Visible = false;
            _tray.Dispose();
        };
        UpdateTray();
        _tray.Visible = true;
    }

    /// <summary>Redraws the tray icon and tooltip for the current state (only when the picture changes).</summary>
    // Windows scales this app for it (DpiUnawareGdiScaled), so SmallIconSize reads 16 even at 175%: drawn at the
    // display's real size instead, or the tray would stretch a 16-pixel icon.
    static readonly int TrayIconSize = Math.Max(16, 16 * (Microsoft.Win32.Registry.GetValue(
        @"HKEY_CURRENT_USER\Control Panel\Desktop\WindowMetrics", "AppliedDPI", 96) as int? ?? 96) / 96);

    void UpdateTray()
    {
        if (_tray.ContextMenuStrip is null) return; // not set up yet
        // Only the sweep's lane waiting (for room on the card, the AI): the waiting dot, not a file's pie (frozen) or spinner.
        var badge = _engine.Running ? (_engine.Paused ? IconArt.Badge.Paused
                : _engine.WaitingFor is not null ? IconArt.Badge.Watching : IconArt.Badge.Working)
            : _trayAlert != IconArt.Badge.None ? _trayAlert
            : _settings.WatchMode ? (_engine.AutoRunHeld ? IconArt.Badge.Paused : IconArt.Badge.Watching)
            : IconArt.Badge.None;
        bool spinning = badge == IconArt.Badge.Working && _trayProgress < 0;
        if (spinning != _trayAnim.Enabled) _trayAnim.Enabled = spinning;

        // The pie moves in 1/32 steps, so the icon is redrawn about 32 times per file, not on every progress tick.
        int step = badge != IconArt.Badge.Working ? 0 : spinning ? -1 - _trayFrame : (int)(_trayProgress * 32);
        if (_trayDrawn != (badge, step))
        {
            _trayDrawn = (badge, step);
            using var bmp = IconArt.Draw(TrayIconSize, badge, spinning ? -1 : step / 32.0, _trayFrame);
            var old = _tray.Icon;
            _tray.Icon = IconArt.ToIcon(bmp);
            old?.Dispose();
        }

        var text = badge switch
        {
            // A file's own progress while one is worked on; else what the queue does.
            IconArt.Badge.Working => _trayStatus.Length > 0 && _engine.Jobs.Any(j => j.State == JobState.Working) ? _trayStatus
                : _engine.SubtitlesState ?? "Encoding",
            IconArt.Badge.Done => "Queue finished",
            IconArt.Badge.Error => "Queue finished with errors (see the log)",
            IconArt.Badge.Paused => _engine.Running ? "Paused" : "Stopped until a new file arrives",
            IconArt.Badge.Watching => _engine.SubtitlesState ?? "Watching for new files", // the lane's wait, while it runs
            _ => "Idle",
        };
        text = "any2hevc: " + text;
        _tray.Text = text.Length > 127 ? text[..126] + "…" : text; // the tooltip limit
    }

    void TrayProgress(Job job, string text, double frac)
    {
        _trayProgress = frac;
        _trayStatus = frac >= 0 ? $"{Path.GetFileName(job.Path)} {frac:P0}" : $"{Path.GetFileName(job.Path)}: {text}";
        if (_engine.Running) _trayAlert = IconArt.Badge.None;
        UpdateTray();
    }

    /// <summary>Called when a queue ends: badge and a notification if nobody is looking at the window.</summary>
    void TrayQueueEnded(int encoded, int failed, bool stopped)
    {
        _trayProgress = -1;
        _trayStatus = "";
        int subtitled = _engine.Subtitled; // converted files whose subtitles alone were done: not "encoded"
        bool unseen = !Visible || WindowState == FormWindowState.Minimized || !ContainsFocus;
        if (unseen && (encoded > 0 || subtitled > 0 || failed > 0))
        {
            _trayAlert = failed > 0 ? IconArt.Badge.Error : IconArt.Badge.Done;
            var counts = new[] { encoded > 0 || subtitled == 0 ? $"{encoded} encoded" : "", subtitled > 0 ? $"{subtitled} subtitled" : "",
                                 failed > 0 ? $"{failed} failed" : "" }.Where(c => c.Length > 0);
            if (!stopped)
                _tray.ShowBalloonTip(5000, "any2hevc", $"Queue finished: {string.Join(", ", counts)}.",
                    failed > 0 ? ToolTipIcon.Warning : ToolTipIcon.Info);
        }
        UpdateTray();
    }

    void HideToTray()
    {
        Hide();
        if (_toldAboutTray) return;
        _toldAboutTray = true;
        _tray.ShowBalloonTip(4000, "any2hevc is still running",
            "Encoding and watch mode carry on in the background. Click the tray icon to open it; right-click > Exit to quit.",
            ToolTipIcon.Info);
    }

    public void ShowFromTray()
    {
        Show();
        if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal;
        Activate();
    }

    // ---------- taskbar jump list ----------

    // Commands a second launch passes on (taskbar jump list, or just starting the exe again: "show"). An older build shows
    // its window for a command it doesn't know.
    public const string CmdShow = "show", CmdStart = "start", CmdStopAfter = AppSettings.CmdStopAfter, CmdStopNow = AppSettings.CmdStopNow,
        CmdScan = "scan", CmdWatchOn = Engine.CmdWatchOn, CmdWatchOff = Engine.CmdWatchOff, CmdExit = AppSettings.CmdExit,
        CmdSubtitles = "subtitles", CmdSubtitlesStop = AppSettings.CmdSubtitlesStop, CmdAiNewOn = AppSettings.CmdAiNewOn,
        CmdAiNewOff = AppSettings.CmdAiNewOff;

    (bool, bool, bool)? _jumpListShown;

    /// <summary>The right-click menu of the taskbar button. Its switch items name what clicking them will do.</summary>
    void UpdateJumpList()
    {
        // UpdateState calls it at every change: written only when an item changes.
        var shown = (_settings.WatchMode, _settings.SubtitleSweep, _settings.AiForNewFiles);
        if (_jumpListShown == shown) return;
        _jumpListShown = shown;
        JumpList.SetTasks(new JumpList.Item?[]
        {
            new("Start converting", CmdStart, "Scan if needed, then convert everything waiting"),
            new("Stop after the current files", CmdStopAfter, "Finish the current files, then stop"),
            new("Stop now", CmdStopNow, "Stop at once; the current files keep their originals"),
            null,
            new("Scan library", CmdScan, "Look for new and changed files"),
            _settings.WatchMode
                ? new("Turn off watch mode", CmdWatchOff, "Stop encoding new files automatically")
                : new("Turn on watch mode", CmdWatchOn, "Encode new files automatically as they arrive"),
            null,
            _settings.SubtitleSweep
                ? new("Stop subtitles", CmdSubtitlesStop, "Stop the subtitle work; each file keeps the subtitles it has")
                : new("Subtitles for the whole library", CmdSubtitles, "Make and check every file's subtitles (files still to convert first)"),
            _settings.AiForNewFiles
                ? new("Turn off AI for new files", CmdAiNewOff, "New files wait for the Subtitles button")
                : new("Turn on AI for new files", CmdAiNewOn, "New files get their subtitles from the AI as they arrive"),
            null,
            new("Exit", CmdExit, "Quit any2hevc (asks first if an encode is running)"),
        });
    }

    public async Task RunCommandAsync(string command)
    {
        switch (command)
        {
            case CmdStart:
                _engine.CarryOn(); // an earlier stop is called off; given while the library is read, the scan's end runs the queue
                if (_engine.Paused) _engine.Resume();
                if (_engine.Running || _engine.Scanning) return;
                await GoAsync();
                break;
            case CmdStopAfter:
                _engine.RequestStopAfterCurrent();
                break;
            case CmdStopNow:
                _engine.StopNow();
                break;
            case CmdScan:
                await _engine.ScanAsync();
                break;
            case CmdWatchOn:
            case CmdWatchOff:
                await _engine.SetWatchingAsync(command == CmdWatchOn); // its StateChanged redraws the jump list
                break;
            case CmdSubtitles:
                if (!_settings.SubtitleSweep) await SubtitlesAsync(); // the button's press, never its "Stop subtitles"
                break;
            case CmdSubtitlesStop:
                if (_settings.SubtitleSweep) await SubtitlesAsync();
                break;
            case CmdAiNewOn:
            case CmdAiNewOff:
                SetAiForNewFiles(command == CmdAiNewOn);
                break;
            case CmdExit:
                ExitApp();
                break;
            default:
                ShowFromTray();
                break;
        }
    }

    void ExitApp()
    {
        if (_engine.Running) ShowFromTray(); // the "stop the encode?" question needs the window
        _exiting = true;
        Close();
        // Answered No: the window closes to the tray again later. (Yes closes once the encode has stopped.)
        if (!IsDisposed && !_closeWhenStopped) _exiting = false;
    }
}
