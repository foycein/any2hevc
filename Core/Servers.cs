using System.Net.Http.Json;
using System.Text.Json;
using System.Xml.Linq;

namespace Any2Hevc;

/// <summary>
/// Translates between the paths Sonarr / Radarr / Plex see (often inside Docker, e.g. /movies/Dune (2021)) and the
/// same folders as this PC sees them (e.g. \\TOWER\media\movies\Dune (2021)). Mappings come from Settings, or are
/// learned by matching folder names.
/// </summary>
public sealed class PathMapper
{
    readonly List<PathMapping> _maps = new();

    public PathMapper(IEnumerable<PathMapping>? mappings = null)
    {
        if (mappings is not null) _maps.AddRange(mappings.Where(m => m.Remote.Length > 0 && m.Local.Length > 0));
    }

    public IReadOnlyList<PathMapping> Mappings => _maps;

    static string Norm(string p) => p.Replace('\\', '/').TrimEnd('/');

    public string? ToLocal(string remote)
    {
        var r = Norm(remote);
        foreach (var m in _maps.OrderByDescending(m => m.Remote.Length))
        {
            var mr = Norm(m.Remote);
            if (r.Equals(mr, StringComparison.OrdinalIgnoreCase) || r.StartsWith(mr + "/", StringComparison.OrdinalIgnoreCase))
            {
                var rest = r[mr.Length..].TrimStart('/');
                var local = m.Local.TrimEnd('\\', '/');
                return rest.Length == 0 ? local : Path.Combine(local, rest.Replace('/', Path.DirectorySeparatorChar));
            }
        }
        // Same path on both sides (the server runs on this PC).
        return remote;
    }

    public string? ToRemote(string local)
    {
        var l = Norm(local);
        foreach (var m in _maps.OrderByDescending(m => m.Local.Length))
        {
            var ml = Norm(m.Local);
            if (l.Equals(ml, StringComparison.OrdinalIgnoreCase) || l.StartsWith(ml + "/", StringComparison.OrdinalIgnoreCase))
            {
                var rest = l[ml.Length..].TrimStart('/');
                var remote = Norm(m.Remote);
                return rest.Length == 0 ? remote : remote + "/" + rest;
            }
        }
        return local;
    }

    /// <summary>
    /// Learns mappings from folders a server knows (e.g. every movie folder Radarr has) and the library folders here:
    /// a remote parent maps to a local root when the root holds sub-folders of the same names (or to the root's
    /// sub-folder named like the parent, e.g. \\TOWER\media\movies for /data/media/movies, when the root itself doesn't).
    /// </summary>
    public int Learn(IEnumerable<string> remoteFolders, IEnumerable<string> localRoots)
    {
        var byParent = remoteFolders.Select(Norm).Where(p => p.Contains('/'))
            .GroupBy(p => p[..p.LastIndexOf('/')], StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.Select(p => p[(p.LastIndexOf('/') + 1)..]).ToHashSet(StringComparer.OrdinalIgnoreCase),
                StringComparer.OrdinalIgnoreCase);
        int learned = 0;
        // Whether this folder holds one server folder's items (newly mapped or already).
        bool TryLearn(string local)
        {
            HashSet<string> names;
            try { names = Directory.EnumerateDirectories(local).Select(Path.GetFileName).OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase); }
            catch { return false; }
            var best = byParent.Select(kv => (Parent: kv.Key, Hits: kv.Value.Count(names.Contains)))
                .Where(x => x.Hits >= Math.Min(3, names.Count) && x.Hits > 0).OrderByDescending(x => x.Hits).FirstOrDefault();
            if (best.Parent is null) return false;
            if (_maps.Any(m => Norm(m.Remote).Equals(best.Parent, StringComparison.OrdinalIgnoreCase))) return true;
            _maps.Add(new PathMapping { Remote = best.Parent, Local = local });
            learned++;
            return true;
        }
        var parentNames = byParent.Keys.Select(p => p[(p.LastIndexOf('/') + 1)..]).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var root in localRoots.Where(Directory.Exists))
        {
            if (TryLearn(root)) continue;
            // \\tower\media holding movies\ and tv\: only sub-folders named like a server folder, so a stray copy elsewhere never maps.
            try { foreach (var sub in Directory.EnumerateDirectories(root).Where(d => parentNames.Contains(Path.GetFileName(d)))) TryLearn(sub); }
            catch { }
        }
        return learned;
    }
}

/// <summary>Sonarr (v3/v4) or Radarr (v3+) over their API, with the user's existing API key (read, never changed).</summary>
public sealed class ArrClient
{
    public enum Kind { Sonarr, Radarr }

    readonly HttpClient _http;
    readonly string _url;
    public Kind Type { get; }

    public sealed record Item(int Id, string Title, string Path, string? OriginalLanguage);

    public ArrClient(Kind kind, string url, string apiKey, HttpClient? http = null)
    {
        Type = kind;
        _url = url.TrimEnd('/');
        _http = http ?? new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
        _http.DefaultRequestHeaders.Remove("X-Api-Key");
        _http.DefaultRequestHeaders.Add("X-Api-Key", apiKey);
    }

    string Things => Type == Kind.Radarr ? "movie" : "series";

    /// <summary>Every movie (Radarr) or series (Sonarr): id, title, folder, original language.</summary>
    public async Task<List<Item>> ItemsAsync(CancellationToken ct)
    {
        using var resp = await _http.GetAsync($"{_url}/api/v3/{Things}", ct);
        resp.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
        var list = new List<Item>();
        foreach (var e in doc.RootElement.EnumerateArray())
        {
            string? lang = null;
            if (e.TryGetProperty("originalLanguage", out var ol) && ol.ValueKind == JsonValueKind.Object &&
                ol.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String)
                lang = n.GetString();
            list.Add(new Item(e.GetProperty("id").GetInt32(), e.TryGetProperty("title", out var t) ? t.GetString() ?? "" : "",
                e.TryGetProperty("path", out var p) ? p.GetString() ?? "" : "", lang));
        }
        return list;
    }

    /// <summary>Asks for the item's folder to be read again (so its records show the new file). Returns the command id.</summary>
    public async Task<int?> RescanAsync(int id, CancellationToken ct)
    {
        object body = Type == Kind.Radarr ? new { name = "RescanMovie", movieId = id } : new { name = "RescanSeries", seriesId = id };
        using var resp = await _http.PostAsJsonAsync($"{_url}/api/v3/command", body, ct);
        resp.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
        return doc.RootElement.TryGetProperty("id", out var cid) && cid.ValueKind == JsonValueKind.Number ? cid.GetInt32() : null;
    }

    /// <summary>Waits (up to <paramref name="timeout"/>) for a command to finish.</summary>
    public async Task WaitAsync(int commandId, TimeSpan timeout, CancellationToken ct)
    {
        var until = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < until)
        {
            using var resp = await _http.GetAsync($"{_url}/api/v3/command/{commandId}", ct);
            if (!resp.IsSuccessStatusCode) return;
            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
            var status = doc.RootElement.TryGetProperty("status", out var s) ? s.GetString() : null;
            if (status is "completed" or "failed" or "aborted" or "cancelled") return;
            await Task.Delay(1000, ct);
        }
    }

    /// <summary>
    /// Radarr: whether the movie's file is now below its profile's cutoff (it would look for an "upgrade" and
    /// download the movie again). Null when unknown or for Sonarr.
    /// </summary>
    public async Task<bool?> CutoffNotMetAsync(int id, CancellationToken ct)
    {
        if (Type != Kind.Radarr) return null;
        using var resp = await _http.GetAsync($"{_url}/api/v3/moviefile?movieId={id}", ct);
        if (!resp.IsSuccessStatusCode) return null;
        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
        foreach (var f in doc.RootElement.EnumerateArray())
            if (f.TryGetProperty("qualityCutoffNotMet", out var q) && q.ValueKind is JsonValueKind.True or JsonValueKind.False)
                return q.GetBoolean();
        return null;
    }

    /// <summary>A quick check that the address and key work: the app's name and version.</summary>
    public async Task<string> TestAsync(CancellationToken ct)
    {
        using var resp = await _http.GetAsync($"{_url}/api/v3/system/status", ct);
        resp.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
        var r = doc.RootElement;
        return $"{(r.TryGetProperty("appName", out var a) ? a.GetString() : Type.ToString())} {(r.TryGetProperty("version", out var v) ? v.GetString() : "")}".Trim();
    }
}

/// <summary>
/// Sonarr, Radarr and Plex together, as the engine's <see cref="IMetadataProvider"/>: original languages from
/// Sonarr/Radarr, and after each file a rescan of just that movie or series (and a refresh of that folder in Plex).
/// </summary>
public sealed class Servers : IMetadataProvider
{
    readonly AppSettings _s;
    readonly Action<string> _log;
    readonly List<ArrClient> _arrs = new();
    readonly PathMapper _map;
    readonly SemaphoreSlim _lock = new(1, 1);
    List<(ArrClient Arr, ArrClient.Item Item, string Local)>? _items;
    DateTime _loaded;

    /// <summary>Raised when Radarr would re-download a converted movie (its profile scores the new file lower).</summary>
    public event Action<string, string>? Warning;

    Servers(AppSettings s, Action<string> log)
    {
        _s = s;
        _log = log;
        _map = new PathMapper(s.PathMappings);
        if (s.RadarrUrl.Length > 0 && s.RadarrApiKey.Length > 0) _arrs.Add(new ArrClient(ArrClient.Kind.Radarr, s.RadarrUrl, s.RadarrApiKey));
        if (s.SonarrUrl.Length > 0 && s.SonarrApiKey.Length > 0) _arrs.Add(new ArrClient(ArrClient.Kind.Sonarr, s.SonarrUrl, s.SonarrApiKey));
    }

    /// <summary>The connections, or null when none are set up (then the engine just refreshes all of Plex at the end).</summary>
    public static Servers? Create(AppSettings s, Action<string> log)
    {
        var servers = new Servers(s, log);
        return servers._arrs.Count > 0 || (s.RefreshPlex && s.PlexToken.Length > 0) ? servers : null;
    }

    /// <summary>Changes when any connection setting changes (to reconnect).</summary>
    public static string Signature(AppSettings s) =>
        string.Join("|", s.SonarrUrl, s.SonarrApiKey, s.RadarrUrl, s.RadarrApiKey, s.PlexUrl, s.PlexToken, s.RefreshPlex,
            string.Join(";", s.PathMappings.Select(m => m.Remote + ">" + m.Local)));

    async Task<List<(ArrClient Arr, ArrClient.Item Item, string Local)>> ItemsAsync(CancellationToken ct, bool refresh = false)
    {
        await _lock.WaitAsync(ct);
        try
        {
            if (_items is not null && !refresh && DateTime.UtcNow - _loaded < TimeSpan.FromMinutes(10)) return _items;
            var all = new List<(ArrClient, ArrClient.Item)>();
            foreach (var arr in _arrs)
            {
                try { all.AddRange((await arr.ItemsAsync(ct)).Select(i => (arr, i))); }
                catch (Exception ex) when (!ct.IsCancellationRequested) { _log($"{arr.Type}: can't read its library ({ex.Message})"); } // its own time limit too
            }
            int learned = _map.Learn(all.Select(x => x.Item2.Path), _s.Folders);
            if (learned > 0)
            {
                foreach (var m in _map.Mappings.Where(m => !_s.PathMappings.Any(x => x.Remote == m.Remote)))
                {
                    _s.PathMappings.Add(new PathMapping { Remote = m.Remote, Local = m.Local });
                    _log($"Path mapping found: {m.Remote} = {m.Local}");
                }
                _s.Save();
            }
            _items = all.Select(x => (x.Item1, x.Item2, _map.ToLocal(x.Item2.Path) ?? x.Item2.Path)).ToList();
            _loaded = DateTime.UtcNow;
            return _items;
        }
        finally { _lock.Release(); }
    }

    async Task<(ArrClient Arr, ArrClient.Item Item)?> FindAsync(string path, CancellationToken ct)
    {
        foreach (bool refresh in new[] { false, true })
        {
            var items = await ItemsAsync(ct, refresh);
            var hit = items.Where(x => x.Local.Length > 0 && Tools.IsUnder(path, x.Local)).OrderByDescending(x => x.Local.Length).FirstOrDefault();
            if (hit.Arr is not null) return (hit.Arr, hit.Item);
            if (_arrs.Count == 0) break;
        }
        return null;
    }

    public async Task<string?> OriginalLanguageAsync(string path, CancellationToken ct)
    {
        if (_arrs.Count == 0) return null;
        var hit = await FindAsync(path, ct);
        if (hit is not { } h || h.Item.OriginalLanguage is null) return null;
        var lang = Languages.Normalize(h.Item.OriginalLanguage);
        return lang == Languages.Undetermined ? null : lang;
    }

    public async Task FileChangedAsync(string oldPath, string newPath, CancellationToken ct)
    {
        if (await FindAsync(newPath, ct) is { } h)
        {
            var cmd = await h.Arr.RescanAsync(h.Item.Id, ct);
            _log($"  asked {h.Arr.Type} to rescan \"{h.Item.Title}\"");
            if (cmd is int id && h.Arr.Type == ArrClient.Kind.Radarr)
            {
                await h.Arr.WaitAsync(id, TimeSpan.FromSeconds(60), ct);
                if (await h.Arr.CutoffNotMetAsync(h.Item.Id, ct) == true)
                    Warning?.Invoke("radarr-cutoff:" + h.Item.Id,
                        $"Radarr now thinks \"{h.Item.Title}\" is below its quality cutoff and may download it again. " +
                        "Its quality profile probably scores HEVC/x265 lower: allow HEVC in that profile.");
            }
        }
        if (_s.RefreshPlex && _s.PlexToken.Length > 0)
        {
            try
            {
                var folder = Path.GetDirectoryName(newPath)!;
                if (await Plex.RefreshFolderAsync(_s.PlexUrl, _s.PlexToken, folder, _s.Folders, ct)) _log("  asked Plex to refresh that folder");
            }
            catch (Exception ex) when (!ct.IsCancellationRequested) { _log("  Plex refresh failed: " + ex.Message); }
        }
    }
}
