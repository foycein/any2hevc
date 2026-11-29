using System.Net;
using System.Text;
using Xunit;

namespace Any2Hevc.Tests;

/// <summary>A tiny HTTP server standing in for Radarr / Sonarr / Plex; records every request it gets.</summary>
sealed class FakeServer : IDisposable
{
    readonly HttpListener _listener = new();
    readonly Func<HttpListenerRequest, string, (int Status, string Body, string Type)> _handle;
    public readonly List<(string Method, string Path, string Body, string? Key)> Requests = new();
    public string Url { get; }

    public FakeServer(Func<HttpListenerRequest, string, (int, string, string)> handle)
    {
        _handle = handle;
        int port = 20000 + Random.Shared.Next(20000);
        Url = $"http://localhost:{port}";
        _listener.Prefixes.Add(Url + "/");
        _listener.Start();
        _ = Task.Run(Loop);
    }

    async Task Loop()
    {
        while (_listener.IsListening)
        {
            HttpListenerContext ctx;
            try { ctx = await _listener.GetContextAsync(); } catch { return; }
            var body = new StreamReader(ctx.Request.InputStream).ReadToEnd();
            lock (Requests) Requests.Add((ctx.Request.HttpMethod, ctx.Request.Url!.PathAndQuery, body, ctx.Request.Headers["X-Api-Key"] ?? ctx.Request.Headers["X-Plex-Token"]));
            var (status, text, type) = _handle(ctx.Request, body);
            ctx.Response.StatusCode = status;
            ctx.Response.ContentType = type;
            var bytes = Encoding.UTF8.GetBytes(text);
            ctx.Response.OutputStream.Write(bytes);
            ctx.Response.Close();
        }
    }

    public void Dispose()
    {
        try { _listener.Stop(); } catch { }
    }
}

public class ServerTests
{
    [Fact]
    public void PathMapper_LearnsDockerPathsFromFolderNames()
    {
        var root = TestEnv.NewDir("map");
        var movies = Path.Combine(root, "media", "movies");
        foreach (var m in new[] { "Dune (2021)", "Heat (1995)", "Up (2009)" }) Directory.CreateDirectory(Path.Combine(movies, m));
        var tv = Path.Combine(root, "media", "tv");
        Directory.CreateDirectory(Path.Combine(tv, "Show A"));

        var map = new PathMapper();
        int learned = map.Learn(new[] { "/data/movies/Dune (2021)", "/data/movies/Heat (1995)", "/data/movies/Up (2009)", "/data/movies/Other (2000)", "/tv/Show A" },
            new[] { movies, tv });
        Assert.Equal(2, learned);
        Assert.Equal(Path.Combine(movies, "Dune (2021)", "Dune (2021).mkv"), map.ToLocal("/data/movies/Dune (2021)/Dune (2021).mkv"));
        Assert.Equal("/data/movies/Heat (1995)", map.ToRemote(Path.Combine(movies, "Heat (1995)")));
        Assert.Equal(Path.Combine(tv, "Show A"), map.ToLocal("/tv/Show A"));
        Assert.Equal("/elsewhere/x", map.ToLocal("/elsewhere/x")); // no mapping: same path (server on this PC)
    }

    [Fact]
    public void PathMapper_UsesConfiguredMappingsFirst_LongestWins()
    {
        var map = new PathMapper(new[]
        {
            new PathMapping { Remote = "/data", Local = "/mnt/data" },
            new PathMapping { Remote = "/data/anime", Local = "/mnt/anime" },
        });
        Assert.Equal(Path.Combine("/mnt/anime", "Show", "e1.mkv"), map.ToLocal("/data/anime/Show/e1.mkv"));
        Assert.Equal(Path.Combine("/mnt/data", "movies"), map.ToLocal("/data/movies"));
    }

    [Fact]
    public async Task Servers_OriginalLanguage_Rescan_PlexRefresh_AndCutoffWarning()
    {
        TestEnv.Init();
        var root = TestEnv.NewDir("servers");
        var movies = Path.Combine(root, "movies");
        var anime = Path.Combine(root, "anime");
        foreach (var d in new[] { Path.Combine(movies, "Spirited Away (2001)"), Path.Combine(movies, "Heat (1995)"), Path.Combine(movies, "Up (2009)"), Path.Combine(anime, "Frieren") })
            Directory.CreateDirectory(d);
        const string key = "secret-key";

        using var radarr = new FakeServer((req, body) =>
        {
            if (req.Headers["X-Api-Key"] != key) return (401, "", "text/plain");
            var p = req.Url!.AbsolutePath;
            if (p == "/api/v3/movie")
                return (200, """
                    [{"id":1,"title":"Spirited Away","path":"/movies/Spirited Away (2001)","originalLanguage":{"id":8,"name":"Japanese"}},
                     {"id":2,"title":"Heat","path":"/movies/Heat (1995)","originalLanguage":{"id":1,"name":"English"}},
                     {"id":3,"title":"Up","path":"/movies/Up (2009)","originalLanguage":{"id":1,"name":"English"}}]
                    """, "application/json");
            if (p == "/api/v3/command" && req.HttpMethod == "POST") return (201, """{"id":77,"status":"queued"}""", "application/json");
            if (p == "/api/v3/command/77") return (200, """{"id":77,"status":"completed"}""", "application/json");
            if (p == "/api/v3/moviefile") return (200, """[{"id":5,"qualityCutoffNotMet":true}]""", "application/json");
            if (p == "/api/v3/system/status") return (200, """{"appName":"Radarr","version":"5.9"}""", "application/json");
            return (404, "", "text/plain");
        });
        using var sonarr = new FakeServer((req, body) =>
        {
            if (req.Headers["X-Api-Key"] != key) return (401, "", "text/plain");
            if (req.Url!.AbsolutePath == "/api/v3/series")
                return (200, """[{"id":9,"title":"Frieren","path":"/anime/Frieren","originalLanguage":{"id":8,"name":"Japanese"}}]""", "application/json");
            if (req.Url.AbsolutePath == "/api/v3/command") return (201, """{"id":5}""", "application/json");
            return (404, "", "text/plain");
        });
        using var plex = new FakeServer((req, body) =>
        {
            if (req.Url!.AbsolutePath == "/library/sections")
                return (200, """<MediaContainer><Directory key="3" title="Movies"><Location path="/data/movies"/></Directory><Directory key="4" title="Anime"><Location path="/data/anime"/></Directory></MediaContainer>""", "text/xml");
            return (200, "", "text/xml");
        });

        var s = new AppSettings
        {
            Folders = { movies, anime }, RadarrUrl = radarr.Url, RadarrApiKey = key, SonarrUrl = sonarr.Url, SonarrApiKey = key,
            PlexUrl = plex.Url, PlexToken = "plex-token", RefreshPlex = true,
        };
        var log = new List<string>();
        var servers = Servers.Create(s, log.Add)!;
        var warnings = new List<string>();
        servers.Warning += (k, t) => warnings.Add(t);

        var spirited = Path.Combine(movies, "Spirited Away (2001)", "Spirited Away (2001).mkv");
        Assert.Equal("jpn", await servers.OriginalLanguageAsync(spirited, default));
        Assert.Equal("eng", await servers.OriginalLanguageAsync(Path.Combine(movies, "Heat (1995)", "Heat.mkv"), default));
        Assert.Equal("jpn", await servers.OriginalLanguageAsync(Path.Combine(anime, "Frieren", "Season 01", "Frieren - S01E01.mkv"), default));
        Assert.Null(await servers.OriginalLanguageAsync(Path.Combine(movies, "Unknown (2020)", "x.mkv"), default));
        Assert.Contains(s.PathMappings, m => m.Remote == "/movies" && m.Local == movies); // learned and saved

        await servers.FileChangedAsync(spirited.Replace(".mkv", ".mp4"), spirited, default);
        Assert.Contains(radarr.Requests, r => r.Method == "POST" && r.Body.Contains("RescanMovie") && r.Body.Contains("\"movieId\":1"));
        Assert.All(radarr.Requests, r => Assert.Equal(key, r.Key)); // the existing key, as is
        Assert.Contains(plex.Requests, r => r.Path.StartsWith("/library/sections/3/refresh?path=") &&
                                            Uri.UnescapeDataString(r.Path).Contains("/data/movies/Spirited Away (2001)"));
        Assert.Single(warnings); // Radarr would re-download: the user is told

        await servers.FileChangedAsync("", Path.Combine(anime, "Frieren", "Season 01", "e1.mkv"), default);
        Assert.Contains(sonarr.Requests, r => r.Method == "POST" && r.Body.Contains("RescanSeries") && r.Body.Contains("\"seriesId\":9"));
        Assert.Contains(plex.Requests, r => r.Path.StartsWith("/library/sections/4/refresh"));
    }

    [Fact]
    public async Task WrongKey_IsReportedNotThrown()
    {
        using var radarr = new FakeServer((_, _) => (401, "", "text/plain"));
        var root = TestEnv.NewDir("badkey");
        var s = new AppSettings { Folders = { root }, RadarrUrl = radarr.Url, RadarrApiKey = "wrong", RefreshPlex = false };
        var log = new List<string>();
        var servers = Servers.Create(s, log.Add)!;
        Assert.Null(await servers.OriginalLanguageAsync(Path.Combine(root, "a.mkv"), default));
        Assert.Contains(log, l => l.Contains("Radarr") && l.Contains("can't read"));
        await Assert.ThrowsAnyAsync<HttpRequestException>(() => new ArrClient(ArrClient.Kind.Radarr, radarr.Url, "wrong").TestAsync(default));
    }

    [Fact]
    public void NothingConfigured_MeansNoProvider()
    {
        Assert.Null(Servers.Create(new AppSettings { PlexToken = "" }, _ => { }));
    }

    [Fact]
    public void PlexToken_IsReadFromPlexOrTautulli()
    {
        // His Unraid denies reading Plex's Preferences.xml from the PC; Tautulli's config.ini holds the same token.
        var dir = TestEnv.NewDir("plex-token");
        var xml = Path.Combine(dir, "Preferences.xml");
        File.WriteAllText(xml, "<?xml version=\"1.0\"?><Preferences MachineIdentifier=\"m\" PlexOnlineToken=\"xml-token\"/>");
        var ini = Path.Combine(dir, "config.ini");
        File.WriteAllText(ini, "[General]\nhttp_port = 8181\n[PMS]\npms_url = http://192.168.1.80:32400\npms_token = ini-token\n");
        Assert.Equal("xml-token", Discovery.TokenFrom(xml));
        Assert.Equal("ini-token", Discovery.TokenFrom(ini));
        File.WriteAllText(ini, "[PMS]\npms_token = \npms_url = http://192.168.1.80:32400\n");
        Assert.Null(Discovery.TokenFrom(ini)); // not signed in yet
        Assert.Null(Discovery.TokenFrom(Path.Combine(dir, "missing.ini")));
    }

    [Fact]
    public async Task PlexToken_OnlyOneThePlexServerAcceptsIsKept()
    {
        using var plex = new FakeServer((req, _) => req.Headers["X-Plex-Token"] == "live"
            ? (200, "<MediaContainer><Directory title=\"Movies\"/></MediaContainer>", "text/xml") : (401, "", "text/plain"));
        Assert.Equal("live", await Discovery.FirstWorkingAsync(plex.Url, new[] { "old", "live" }));
        Assert.Null(await Discovery.FirstWorkingAsync(plex.Url, new[] { "old" }));
        Assert.All(plex.Requests, r => Assert.Equal("GET", r.Method)); // only read
    }
}
