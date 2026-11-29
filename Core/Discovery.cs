using System.Net;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace Any2Hevc;

/// <summary>
/// Finds Sonarr, Radarr and Plex without typing: tries this PC and the servers the library folders live on, at the
/// apps' standard ports, and reads their existing API keys from their own config files where those are reachable
/// (Windows installs, or Unraid's appdata share). Nothing on the servers is changed. Only empty settings are filled.
/// </summary>
public static class Discovery
{
    static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(4) };

    /// <summary>Server names from UNC library folders (\\TOWER\media → TOWER), plus this PC and Unraid's default name.</summary>
    public static List<string> Hosts(AppSettings s)
    {
        var hosts = new List<string> { "localhost" };
        foreach (var f in s.Folders)
        {
            var m = Regex.Match(f, @"^\\\\([^\\]+)\\");
            if (m.Success) hosts.Add(m.Groups[1].Value);
        }
        hosts.Add("tower");
        return hosts.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>Where an app's config file may be: Windows installs, then Unraid appdata shares (common container names).</summary>
    static IEnumerable<string> ConfigFiles(string app, IEnumerable<string> hosts)
    {
        var programData = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
        yield return Path.Combine(programData, app, "config.xml");
        foreach (var h in hosts.Where(h => h != "localhost"))
            foreach (var share in new[] { "appdata", "cache\\appdata" })
                foreach (var dir in new[] { app.ToLowerInvariant(), "binhex-" + app.ToLowerInvariant(), app })
                    yield return $@"\\{h}\{share}\{dir}\config.xml";
    }

    static string? KeyFrom(string file)
    {
        try
        {
            if (!File.Exists(file)) return null;
            var doc = XDocument.Load(file);
            var key = doc.Root?.Element("ApiKey")?.Value;
            return key is { Length: > 0 } ? key : null;
        }
        catch { return null; }
    }

    static string? PortFrom(string file)
    {
        try { return XDocument.Load(file).Root?.Element("Port")?.Value; }
        catch { return null; }
    }

    static async Task<bool> Answers(string url, string? key)
    {
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, url.TrimEnd('/') + "/api/v3/system/status");
            if (key is not null) req.Headers.Add("X-Api-Key", key);
            using var resp = await Http.SendAsync(req);
            return key is null ? resp.StatusCode is HttpStatusCode.OK or HttpStatusCode.Unauthorized : resp.IsSuccessStatusCode;
        }
        catch { return false; }
    }

    public static async Task<string> FindAsync(AppSettings s)
    {
        var hosts = Hosts(s);
        var report = new List<string>();
        foreach (var (app, standardPort) in new[] { ("Radarr", 7878), ("Sonarr", 8989) })
        {
            int port = standardPort;
            bool radarr = app == "Radarr";
            string url = radarr ? s.RadarrUrl : s.SonarrUrl, key = radarr ? s.RadarrApiKey : s.SonarrApiKey;
            if (key.Length == 0)
            {
                foreach (var file in ConfigFiles(app, hosts))
                    if (KeyFrom(file) is { } k)
                    {
                        key = k;
                        if (url.Length == 0 && PortFrom(file) is { } p && int.TryParse(p, out var pn)) port = pn;
                        break;
                    }
            }
            if (url.Length == 0)
                foreach (var h in hosts)
                    if (await Answers($"http://{h}:{port}", null)) { url = $"http://{h}:{port}"; break; }

            if (url.Length > 0 && key.Length > 0 && await Answers(url, key)) report.Add($"{app}: connected at {url}.");
            else if (url.Length > 0 && key.Length == 0) report.Add($"{app}: found at {url}; paste its API key (Radarr/Sonarr web page > Settings > General).");
            else if (url.Length > 0) report.Add($"{app}: found at {url}, but the API key doesn't work.");
            else report.Add($"{app}: not found; type its address (e.g. http://tower:{port}).");
            if (radarr) { s.RadarrUrl = url; s.RadarrApiKey = key; }
            else { s.SonarrUrl = url; s.SonarrApiKey = key; }
        }

        if (s.PlexUrl is "" or "http://localhost:32400")
            foreach (var h in hosts)
            {
                try
                {
                    using var resp = await Http.GetAsync($"http://{h}:32400/identity");
                    if (resp.IsSuccessStatusCode) { s.PlexUrl = $"http://{h}:32400"; break; }
                }
                catch { }
            }
        if (s.PlexToken.Length == 0 && await FirstWorkingAsync(s.PlexUrl, PlexTokens(hosts)) is { } token) s.PlexToken = token;
        report.Add(s.PlexToken.Length > 0 ? $"Plex: {s.PlexUrl}, token found." : $"Plex: {s.PlexUrl}; paste your Plex token to let it refresh after changes.");
        s.Save();
        return string.Join(" ", report);
    }

    /// <summary>
    /// The server's own token: Plex's Preferences.xml on Unraid's appdata share (Docker installs), or the same token
    /// in Tautulli's config.ini (Unraid often won't let other PCs read Plex's file).
    /// </summary>
    static IEnumerable<string> PlexTokens(List<string> hosts)
    {
        foreach (var h in hosts.Where(h => h != "localhost"))
        {
            var files = new[] { "plex", "binhex-plex", "binhex-plexpass", "Plex-Media-Server", "plexmediaserver" }
                .Select(dir => $@"\\{h}\appdata\{dir}\Library\Application Support\Plex Media Server\Preferences.xml")
                .Concat(new[] { "tautulli", "Tautulli", "binhex-tautulli" }.Select(dir => $@"\\{h}\appdata\{dir}\config.ini"));
            foreach (var file in files)
                if (TokenFrom(file) is { } token) yield return token;
        }
    }

    /// <summary>A token left in a config file may be old (his Tautulli's was): only one the server accepts is kept.</summary>
    internal static async Task<string?> FirstWorkingAsync(string url, IEnumerable<string> tokens)
    {
        foreach (var token in tokens.Distinct())
        {
            try
            {
                await Plex.LibrariesAsync(url, token);
                return token;
            }
            catch { }
        }
        return null;
    }

    internal static string? TokenFrom(string file)
    {
        try
        {
            if (!File.Exists(file)) return null;
            var token = file.EndsWith(".ini", StringComparison.OrdinalIgnoreCase)
                ? Regex.Match(File.ReadAllText(file), @"(?m)^[ \t]*pms_token[ \t]*=[ \t]*(\S+)").Groups[1].Value
                : XDocument.Load(file).Root?.Attribute("PlexOnlineToken")?.Value;
            return token is { Length: > 0 } ? token : null;
        }
        catch { return null; } // unreadable (permissions) or not what we expect
    }
}
