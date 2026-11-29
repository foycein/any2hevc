using System.Xml.Linq;

namespace Any2Hevc;

/// <summary>Talks to Plex Media Server so it picks up replaced files without waiting for its next scan.</summary>
public static class Plex
{
    static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(15) };

    static async Task<string> GetAsync(string url, string token, string path, CancellationToken ct = default)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, url.TrimEnd('/') + path);
        req.Headers.Add("X-Plex-Token", token);
        using var resp = await Http.SendAsync(req, ct);
        resp.EnsureSuccessStatusCode();
        return await resp.Content.ReadAsStringAsync(ct);
    }

    /// <summary>Names of the server's libraries; used to test the connection.</summary>
    public static async Task<List<string>> LibrariesAsync(string url, string token)
    {
        var xml = XDocument.Parse(await GetAsync(url, token, "/library/sections"));
        return xml.Descendants("Directory").Select(d => (string?)d.Attribute("title") ?? "?").ToList();
    }

    public static Task RefreshAllAsync(string url, string token) =>
        GetAsync(url, token, "/library/sections/all/refresh");

    /// <summary>Library sections and their folders as Plex sees them (often Docker paths).</summary>
    public static async Task<List<(string Key, string Location)>> LocationsAsync(string url, string token, CancellationToken ct)
    {
        var xml = XDocument.Parse(await GetAsync(url, token, "/library/sections", ct));
        return xml.Descendants("Directory")
            .SelectMany(d => d.Elements("Location").Select(l => ((string?)d.Attribute("key") ?? "", (string?)l.Attribute("path") ?? "")))
            .Where(x => x.Item1.Length > 0 && x.Item2.Length > 0).ToList();
    }

    static DateTime _lastFullRefresh;

    /// <summary>
    /// Refreshes just the folder holding a changed file. Plex's path for it is found by matching the library
    /// folder's name here with a Plex library location of the same name (e.g. \\TOWER\media\movies ↔ /data/movies).
    /// Without a match the whole server is refreshed, at most every 10 minutes.
    /// </summary>
    public static async Task<bool> RefreshFolderAsync(string url, string token, string folder, IEnumerable<string> roots, CancellationToken ct)
    {
        var locations = await LocationsAsync(url, token, ct);
        var root = roots.Where(r => Tools.IsUnder(folder, r) || string.Equals(Path.TrimEndingDirectorySeparator(r), folder, StringComparison.OrdinalIgnoreCase))
            .MaxBy(r => r.Length);
        if (root is not null)
        {
            var name = Tools.Canonical(root).TrimEnd('\\', '/').Split('\\', '/').Last(); // \\tower\movies, or a Z:\ mapped to it, is "movies"
            foreach (var (key, location) in locations)
            {
                var loc = location.Replace('\\', '/').TrimEnd('/');
                if (!loc.EndsWith("/" + name, StringComparison.OrdinalIgnoreCase) && !loc.Equals(name, StringComparison.OrdinalIgnoreCase)) continue;
                var rel = Path.GetRelativePath(root, folder).Replace('\\', '/');
                var plexPath = rel == "." ? loc : loc + "/" + rel;
                await GetAsync(url, token, $"/library/sections/{key}/refresh?path={Uri.EscapeDataString(plexPath)}", ct);
                return true;
            }
        }
        if (DateTime.UtcNow - _lastFullRefresh < TimeSpan.FromMinutes(10)) return false;
        _lastFullRefresh = DateTime.UtcNow;
        await RefreshAllAsync(url, token);
        return true;
    }
}
