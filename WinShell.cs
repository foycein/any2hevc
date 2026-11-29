namespace Any2Hevc;

/// <summary>Windows shell bits that only the app needs.</summary>
static class WinShell
{
    /// <summary>
    /// Keeps a Start menu shortcut pointing at this exe, so the app shows up in Start search and can be pinned to the
    /// taskbar from there (Windows lets only the user pin; an exe on its own offers no "Pin to taskbar"). Updated
    /// when the exe moves. The entry from the app's old name is removed. Test copies (ANY2HEVC_DATA) leave it alone.
    /// </summary>
    public static void EnsureStartMenuShortcut()
    {
        if (Tools.DataOverride is not null) return;
        try
        {
            var programs = Environment.GetFolderPath(Environment.SpecialFolder.Programs);
            var oldLnk = Path.Combine(programs, "Plex HEVC Re-encoder.lnk");
            if (File.Exists(oldLnk)) File.Delete(oldLnk);

            var exe = Environment.ProcessPath!;
            var lnk = Path.Combine(programs, Tools.AppName + ".lnk");
            dynamic shell = Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell")!)!;
            dynamic link = shell.CreateShortcut(lnk);
            if (File.Exists(lnk) && string.Equals((string)link.TargetPath, exe, StringComparison.OrdinalIgnoreCase)) return;
            link.TargetPath = exe;
            link.WorkingDirectory = Path.GetDirectoryName(exe);
            link.IconLocation = exe + ",0";
            link.Description = "Re-encode a video library to HEVC";
            link.Save();
        }
        catch { /* no Start menu entry; the app works the same */ }
    }
}
