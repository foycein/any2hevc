using System.Globalization;
using System.IO.Pipes;

namespace Any2Hevc;

static class Program
{
    [STAThread]
    static void Main(string[] args)
    {
        // The UI is English: Gregorian dates and '.' decimals whatever the Windows regional format (an Arabic one gave
        // Hijri dates, and its calendar throws past 2077). First, before any regex is built with the culture's casing.
        CultureInfo.DefaultThreadCurrentCulture = CultureInfo.DefaultThreadCurrentUICulture =
            CultureInfo.CurrentCulture = CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("en-US");
        // Taskbar jump-list tasks start the exe with --start, --scan, etc.; a plain start means "show".
        var command = args.FirstOrDefault(a => a.StartsWith("--"))?[2..].ToLowerInvariant() ?? MainForm.CmdShow;

        // One instance per data folder (ANY2HEVC_DATA lets a test copy run beside the real one).
        var key = Tools.AppName + "_" + AppSettings.DataDir.ToLowerInvariant().Replace('\\', '_');
        using var mutex = new Mutex(true, key, out bool firstInstance);
        if (!firstInstance)
        {
            SendCommand(key, command); // the running copy (maybe hidden in the tray) acts on it
            return;
        }
        // The stops, Exit, "Stop subtitles" and the AI switch don't start it ("subtitles" does, as "start" does): what they
        // change is saved, and the next start does what he clicked.
        if (AppSettings.ApplyWhileClosed(command)) return;

        ApplicationConfiguration.Initialize();
        // Whatever happens, no ffmpeg (or AI runtime) is left running once the app is gone.
        AppDomain.CurrentDomain.ProcessExit += (_, _) => ChildProcesses.KillAll();
        Application.ThreadException += (_, e) => Crashed(e.Exception);
        AppDomain.CurrentDomain.UnhandledException += (_, e) => Crashed(e.ExceptionObject as Exception);
        WinShell.EnsureStartMenuShortcut();
        Tools.Prepare(typeof(Program).Assembly);
        if (Tools.FFmpeg is null || Tools.FFprobe is null)
        {
            MessageBox.Show($"The built-in ffmpeg could not be unpacked to %LOCALAPPDATA%\\{Tools.AppName}, and ffmpeg.exe / " +
                "ffprobe.exe were not found next to this app or on PATH.\n\n" +
                "Free some disk space, or install them with:  winget install Gyan.FFmpeg", Tools.AppName,
                MessageBoxButtons.OK, MessageBoxIcon.Error);
            return;
        }

        var form = new MainForm(AppSettings.Load(), History.Load(), command == MainForm.CmdShow ? null : command);
        new Thread(() => ListenForCommands(key, form)) { IsBackground = true }.Start();
        Application.Run(form);
    }

    /// <summary>
    /// Logs an unexpected error. After a UI-thread error the app goes on, and so do its encodes; if the app dies, the
    /// job object ends ffmpeg and the AI, and the queue resumes by itself at the next start (it was marked as running).
    /// </summary>
    static void Crashed(Exception? ex)
    {
        try
        {
            File.AppendAllText(Path.Combine(AppSettings.DataDir, "log.txt"),
                $"{DateTime.Now:yyyy-MM-dd HH:mm:ss}  Unexpected error: {ex}{Environment.NewLine}");
        }
        catch { }
    }

    static void SendCommand(string key, string command)
    {
        try
        {
            using var pipe = new NamedPipeClientStream(".", key, PipeDirection.Out, PipeOptions.CurrentUserOnly);
            pipe.Connect(5000);
            using var w = new StreamWriter(pipe);
            w.WriteLine(command);
        }
        catch { /* the other copy is closing */ }
    }

    static void ListenForCommands(string key, MainForm form)
    {
        while (true)
        {
            try
            {
                using var pipe = new NamedPipeServerStream(key, PipeDirection.In, 1, PipeTransmissionMode.Byte, PipeOptions.CurrentUserOnly);
                pipe.WaitForConnection();
                using var r = new StreamReader(pipe);
                if (r.ReadLine() is { Length: > 0 } cmd)
                    form.BeginInvoke(async () => await form.RunCommandAsync(cmd));
            }
            catch { Thread.Sleep(500); } // window not created yet, or closing
        }
    }
}
