using System.Globalization;
using System.IO.Compression;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Any2Hevc.Subs;

/// <summary>
/// OpenSubtitles.com: human-made subtitles. Searched by the file's own hash first (an exact match for this
/// release, so the timing fits), then by title. Needs the user's free API key and account (Settings).
/// </summary>
public sealed class OpenSubtitles
{
    readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(30) };
    readonly string _key, _user, _password;
    string? _token;
    string _base = "https://api.opensubtitles.com/api/v1";

    public OpenSubtitles(string apiKey, string user, string password)
    {
        (_key, _user, _password) = (apiKey, user, password);
        _http.DefaultRequestHeaders.Add("Api-Key", apiKey);
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("any2hevc v2");
        _http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
    }

    public bool Configured => _key.Length > 0 && _user.Length > 0 && _password.Length > 0;
    internal string Base { set => _base = value; } // tests
    internal TimeSpan Timeout { set => _http.Timeout = value; } // tests

    /// <summary>OpenSubtitles' movie hash: file size plus the 64-bit sums of the first and last 64 KB.</summary>
    public static string Hash(string path)
    {
        const int chunk = 64 * 1024;
        using var f = File.OpenRead(path);
        ulong hash = (ulong)f.Length;
        var buf = new byte[chunk];
        void Sum(long at)
        {
            f.Position = at;
            int n = f.Read(buf, 0, chunk);
            for (int i = 0; i + 8 <= n; i += 8) hash = unchecked(hash + BitConverter.ToUInt64(buf, i));
        }
        Sum(0);
        Sum(Math.Max(0, f.Length - chunk));
        return hash.ToString("x16");
    }

    static string Iso1(string lang) => Languages.Normalize(lang) switch
    {
        "eng" => "en", "ara" => "ar", "jpn" => "ja", "kor" => "ko", "chi" => "zh-cn", "spa" => "es", "por" => "pt-pt", "fre" => "fr",
        "ger" => "de", "ita" => "it", "rus" => "ru", "tur" => "tr", "hin" => "hi", var x => x[..Math.Min(2, x.Length)],
    };

    async Task LoginAsync(CancellationToken ct)
    {
        if (_token is not null) return;
        using var resp = await _http.PostAsJsonAsync(_base + "/login", new { username = _user, password = _password }, ct);
        resp.EnsureSuccessStatusCode();
        var j = JsonNode.Parse(await resp.Content.ReadAsStringAsync(ct));
        _token = j?["token"]?.GetValue<string>() ?? throw new InvalidOperationException("OpenSubtitles login failed");
        if (j?["base_url"]?.GetValue<string>() is { Length: > 0 } b) _base = $"https://{b.Replace("https://", "")}/api/v1";
    }

    public sealed record Found(int FileId, string Language, bool HashMatch, bool Machine, int Downloads, bool HearingImpaired, string Release);

    /// <summary>Human-made subtitles in one language for the file with this <see cref="Hash"/>, best first (exact-file matches
    /// first). By the hash, not the file: a converted file's is its original's, kept in its record.</summary>
    public async Task<List<Found>> SearchAsync(string movieHash, string lang, string? imdbId, int? tmdbId, int? season, int? episode, CancellationToken ct)
    {
        var q = new List<string> { "moviehash=" + movieHash, "languages=" + Iso1(lang) };
        if (imdbId is { Length: > 0 }) q.Add("imdb_id=" + imdbId.TrimStart('t'));
        else if (tmdbId is int t) q.Add((season is null ? "tmdb_id=" : "parent_tmdb_id=") + t);
        if (season is int s) q.Add("season_number=" + s);
        if (episode is int e) q.Add("episode_number=" + e);
        using var resp = await _http.GetAsync(_base + "/subtitles?" + string.Join("&", q.OrderBy(x => x)), ct);
        resp.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
        var list = new List<Found>();
        foreach (var d in doc.RootElement.GetProperty("data").EnumerateArray())
        {
            var a = d.GetProperty("attributes");
            if (!a.TryGetProperty("files", out var files) || files.GetArrayLength() == 0) continue;
            bool B(string n) => a.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.True;
            list.Add(new Found(files[0].GetProperty("file_id").GetInt32(), a.TryGetProperty("language", out var l) ? l.GetString() ?? "" : "",
                B("moviehash_match"), B("machine_translated") || B("ai_translated"),
                a.TryGetProperty("download_count", out var dc) && dc.ValueKind == JsonValueKind.Number ? dc.GetInt32() : 0,
                B("hearing_impaired"), a.TryGetProperty("release", out var r) ? r.GetString() ?? "" : ""));
        }
        // Human-made only (machine translations are what the built-in AI is there to do better); exact file first.
        return list.Where(f => !f.Machine).OrderByDescending(f => f.HashMatch).ThenBy(f => f.HearingImpaired).ThenByDescending(f => f.Downloads).ToList();
    }

    public async Task<string> DownloadAsync(int fileId, string to, CancellationToken ct)
    {
        await LoginAsync(ct);
        using var req = new HttpRequestMessage(HttpMethod.Post, _base + "/download") { Content = JsonContent.Create(new { file_id = fileId }) };
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _token);
        using var resp = await _http.SendAsync(req, ct);
        resp.EnsureSuccessStatusCode();
        var link = JsonNode.Parse(await resp.Content.ReadAsStringAsync(ct))?["link"]?.GetValue<string>()
                   ?? throw new InvalidOperationException("OpenSubtitles gave no download link");
        var bytes = await _http.GetByteArrayAsync(link, ct);
        await File.WriteAllBytesAsync(to, bytes, ct);
        return to;
    }
}

/// <summary>
/// Last resort for a file with no subtitles in any language: whisper.cpp listens to the original audio and writes down
/// what was said, in that language (the AI translates it, with its confidence check). Downloaded the first time it's needed.
/// </summary>
public class Speech
{
    public const string Tag = "v1.9.0";
    const string Releases = "https://github.com/ggml-org/whisper.cpp/releases/download/" + Tag + "/";
    public const string ModelUrl = "https://huggingface.co/ggerganov/whisper.cpp/resolve/main/ggml-large-v3-turbo.bin";
    public const long ModelBytes = 1624555275;
    public const string ModelSha = "1fc70f774d38eb169993ac391eea357ef47c88757ef72ee5943879b7e8e2bc69";
    /// <summary>Voice detection: only speech is listened to, so music or silence never comes out as "Thank you."</summary>
    public const string VadUrl = "https://huggingface.co/ggml-org/whisper-vad/resolve/main/ggml-silero-v6.2.0.bin";
    public const long VadBytes = 885098;
    public const string VadSha = "2aa269b785eeb53a82983a20501ddf7c1d9c48e33ab63a41391ac6c9f7fb6987";

    const string VadExe = "whisper-vad-speech-segments.exe";

    readonly string _dir;
    readonly Ai.AiHost _downloader;
    readonly Action<string> _log;
    // Everything but the sweep's speech-to-text (a new file's), one file at a time: each run is given all but two of the
    // CPU's cores. (Downloads take their turns under _fetch; room on the card is VramGate's, run by run.)
    readonly SemaphoreSlim _gate = new(1, 1);
    // The sweep's files take turns of their own, never that one: a sweep's run may wait hours for spare room on the card
    // while the conversions fill it, and a new file's mustn't wait behind that. So a run of each may be on the card at once,
    // each in its own room; a new file's may still wait for room a sweep's run took (one run at most).
    readonly SemaphoreSlim _sweep = new(1, 1);
    // One download or unpack at a time: voice detection and speech-to-text fetch the same release and Silero model.
    readonly SemaphoreSlim _fetch = new(1, 1);
    // One voice detection at a time: it takes several cores, and the conversions need them.
    readonly SemaphoreSlim _detect = new(1, 1);
    // The card hidden from voice detection: the GPU build runs it on the CPU, but would still open the card at its start.
    static readonly Dictionary<string, string> NoCard = new() { ["CUDA_VISIBLE_DEVICES"] = "-1" };

    /// <summary>Downloads a file (url, target, size, SHA-256); tests see what is fetched.</summary>
    internal Func<string, string, long, string?, CancellationToken, Task> Fetch { get; set; }

    public Speech(string dir, Ai.AiHost downloader, Action<string> log)
    {
        _dir = Path.Combine(dir, "speech");
        _downloader = downloader;
        _log = log;
        Fetch = downloader.FetchAsync;
    }

    async Task<T> OneAtATimeAsync<T>(Func<Task<T>> fetch, CancellationToken ct)
    {
        await _fetch.WaitAsync(ct);
        try { return await fetch(); }
        finally { _fetch.Release(); }
    }

    // A build counts once wholly unpacked (its marker), as for the AI engine.
    static string? Unpacked(string folder, string exe) =>
        File.Exists(Path.Combine(folder, ".complete")) ? Directory.EnumerateFiles(folder, exe, SearchOption.AllDirectories).FirstOrDefault() : null;

    /// <summary>The release's folder (GPU build on NVIDIA, CPU otherwise), downloaded and unpacked once.</summary>
    Task<string> ReleaseAsync(bool nvidia, CancellationToken ct) => OneAtATimeAsync(async () =>
    {
        var variant = nvidia ? "cuda" : "cpu";
        var folder = Path.Combine(_dir, $"{Tag}-{variant}");
        if (Unpacked(folder, "whisper-cli.exe") is not null) return folder;
        var zip = Path.Combine(_dir, variant + ".zip");
        await Fetch(Releases + (nvidia ? "whisper-cublas-12.4.0-bin-x64.zip" : "whisper-bin-x64.zip"), zip, -1, null, ct);
        ZipFile.ExtractToDirectory(zip, folder, true);
        File.WriteAllText(Path.Combine(folder, ".complete"), Tag);
        File.Delete(zip);
        return folder;
    }, ct);

    Task<string> SileroAsync(CancellationToken ct) => OneAtATimeAsync(async () =>
    {
        var vad = Path.Combine(_dir, "ggml-silero-v6.2.0.bin");
        await Fetch(VadUrl, vad, VadBytes, VadSha, ct);
        return vad;
    }, ct);

    /// <summary>The tool (GPU build on NVIDIA, CPU otherwise) and the models, downloaded once.</summary>
    async Task<(string Exe, string Model, string Vad)> EnsureAsync(bool nvidia, CancellationToken ct)
    {
        if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows)) throw new PlatformNotSupportedException("speech-to-text runs on Windows");
        var exe = Directory.EnumerateFiles(await ReleaseAsync(nvidia, ct), "whisper-cli.exe", SearchOption.AllDirectories).First();
        var model = await OneAtATimeAsync(async () =>
        {
            var model = Path.Combine(_dir, "ggml-large-v3-turbo.bin");
            await Fetch(ModelUrl, model, ModelBytes, ModelSha, ct);
            return model;
        }, ct);
        return (exe, model, await SileroAsync(ct));
    }

    /// <summary>
    /// The 16 kHz mono WAV of one audio track that voice detection and speech-to-text listen to, made once per job. Its 0 is
    /// the file's first timestamp (ffmpeg moves the file there), and a track that starts later is padded with silence, so a
    /// word heard at t in it is said at t + the file's start time on the subtitles' timeline.
    /// </summary>
    internal static async Task<string> WavAsync(string video, int audioIndex, string work, CancellationToken ct)
    {
        Directory.CreateDirectory(work);
        var wav = Path.Combine(work, "speech.wav");
        var done = wav + ".done"; // written once the WAV is whole: a cut-off one is made again
        var key = Key(video, audioIndex);
        if (File.Exists(wav) && File.Exists(done) && File.ReadAllText(done) == key) return wav;
        File.Delete(done);
        var r = await Tools.RunAsync(Tools.FFmpeg!, new[] { "-hide_banner", "-nostdin", "-y", "-loglevel", "error", "-i", video,
            "-map", $"0:{audioIndex}", "-af", "aresample=async=1:first_pts=0", "-ac", "1", "-ar", "16000", "-c:a", "pcm_s16le", wav }, ct);
        Workshop.ThrowIfCutOff(r);
        if (r.ExitCode != 0) throw new InvalidOperationException("Could not read the audio: " + r.Tail());
        File.WriteAllText(done, key);
        return wav;
    }

    // Which file and track a WAV or a voice map was made from (a file re-grabbed under the same name is another file).
    static string Key(string video, int audioIndex)
    {
        var f = new FileInfo(video);
        return $"{audioIndex}|{f.Length}|{f.LastWriteTimeUtc.Ticks}|{f.FullName}";
    }

    /// <summary>The voice detection's output: "Speech segment 0: start = 365.00, end = 512.00", in centiseconds.</summary>
    internal static List<Span> ParseSegments(string output) =>
        Regex.Matches(output, @"Speech segment \d+:\s*start\s*=\s*([\d.]+)\s*,\s*end\s*=\s*([\d.]+)")
            .Select(m => new Span(double.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture) / 100, double.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture) / 100))
            .ToList();

    sealed record Heard(string Key, double Duration, double[][] Speech);

    /// <summary>
    /// When someone speaks on one audio track (by absolute stream index), already on the subtitles' timeline (the file's start
    /// time added: not shifted again like the transcript): Silero voice detection on the CPU, any language. Kept in the job's
    /// work folder, so a retry doesn't listen again. Needs only the release and the small Silero model, never the 1.6 GB
    /// speech model. Null when the tool can't run.
    /// </summary>
    public virtual async Task<SpeechMap?> DetectAsync(string video, int audioIndex, string work, CancellationToken ct)
    {
        var key = Key(video, audioIndex);
        var kept = Path.Combine(work, $"speech-{audioIndex}.vad.json");
        try
        {
            if (JsonSerializer.Deserialize<Heard>(File.ReadAllText(kept)) is { } h && h.Key == key)
                return new SpeechMap(h.Speech.Select(s => new Span(s[0], s[1])).ToList(), h.Duration);
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException) { /* not heard yet */ }

        string exe, silero;
        try
        {
            if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows)) throw new PlatformNotSupportedException("voice detection runs on Windows");
            // Either build will do with the card hidden: the one already there, else the small CPU one.
            exe = Unpacked(Path.Combine(_dir, $"{Tag}-cpu"), VadExe) ?? Unpacked(Path.Combine(_dir, $"{Tag}-cuda"), VadExe)
                  ?? Unpacked(await ReleaseAsync(false, ct), VadExe) ?? throw new FileNotFoundException(VadExe + " isn't in the speech-to-text release");
            silero = await SileroAsync(ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _log("  voice detection: " + ex.Message);
            return null;
        }
        var wav = await WavAsync(video, audioIndex, work, ct); // a read cut off throws, as for speech-to-text
        var p = await Tools.RunAsync(Tools.FFprobe!, new[] { "-v", "error", "-show_entries", "format=start_time", "-of", "default=nw=1:nk=1", video }, ct);
        var said = p.StdOut.Trim();
        double start = 0; // "N/A": the file has no start time, so the WAV's 0 is its 0
        if (p.ExitCode != 0 || said != "N/A" && !double.TryParse(said, NumberStyles.Float, CultureInfo.InvariantCulture, out start))
        {
            // Taken as 0, the map would be off the subtitles' timeline by the start time (a TS at 1.4 s: an in-sync track's
            // lines all moved 1.4 s early), and kept for the retries.
            _log("  voice detection: couldn't read the file's start time: " + (p.ExitCode != 0 ? p.Tail(2) : said));
            return null;
        }
        Tools.RunResult r;
        await _detect.WaitAsync(ct);
        try
        {
            r = await Tools.RunOnceAsync(exe, new() { "-f", wav, "-vm", silero, "-np", "-t", Math.Clamp(Environment.ProcessorCount / 2, 1, 8).ToString() },
                ct, _downloader.LowPriority, null, NoCard);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _log("  voice detection: " + ex.Message);
            return null;
        }
        finally { _detect.Release(); }
        if (r.ExitCode != 0)
        {
            _log($"  voice detection failed: {r.Tail(2)}");
            return null;
        }
        var heard = ParseSegments(r.StdOut + "\n" + r.StdErr).Select(x => new Span(x.Start + start, x.End + start)).ToList();
        var map = new SpeechMap(heard, Math.Max(0, new FileInfo(wav).Length - 44) / 32000.0); // 16-bit mono at 16 kHz after its header
        var tmp = kept + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(new Heard(key, map.Duration, heard.Select(x => new[] { x.Start, x.End }).ToArray())));
        File.Move(tmp, kept, true);
        return map;
    }

    /// <summary>What was said on one audio track (by absolute stream index) of a file, and in which language.</summary>
    public virtual async Task<(SubtitleDoc Doc, string Language)?> TranscribeAsync(string video, int audioIndex, string sourceLang, string work, bool nvidia, CancellationToken ct)
    {
        // The sweep's work goes only in spare room on the card, never onto the CPU the conversions use: there it waits for
        // room as the AI does, and a PC without an NVIDIA card makes no transcript for it.
        var where = (nvidia ? new[] { true, false } : new[] { false }).Where(gpu => gpu || !VramGate.SpareOnly).ToList();
        if (where.Count == 0) return null;
        var wav = await WavAsync(video, audioIndex, work, ct);
        var gate = VramGate.SpareOnly ? _sweep : _gate;
        await gate.WaitAsync(ct);
        try
        {
            foreach (bool gpu in where)
            {
                try
                {
                    var (exe, model, vad) = await EnsureAsync(gpu, ct);
                    var lang = Languages.TwoLetter(sourceLang);
                    // Speech pads and pauses of 300 ms keep whole sentences together (shorter ones split them mid-way).
                    // No --translate: large-v3-turbo can't (it writes the original language anyway). Untold, whisper assumes English.
                    var args = new List<string> { "-m", model, "-f", wav, "-osrt", "-of", Path.Combine(work, "speech"), "-t", Math.Max(2, Environment.ProcessorCount - 2).ToString(),
                        "--max-len", "84", "--split-on-word", "--vad", "-vm", vad, "-vp", "300", "-vsd", "300", "-l", lang ?? "auto" };
                    // On the card it takes 2.4 GB (measured on the RTX 5090), so it waits for room like the encodes.
                    using var room = gpu ? await _downloader.Gate.AdmitAsync(2700, wait: true, ct) : null;
                    var w = await Tools.RunAsync(exe, args, ct, _downloader.LowPriority); // below the tools, a full CPU starves it
                    var srt = Path.Combine(work, "speech.srt");
                    // Told "auto", whisper names what it heard: "auto-detected language: ja (p = 0.97)".
                    if (w.ExitCode == 0 && File.Exists(srt))
                        return (SubtitleDoc.Load(srt), Languages.Normalize(lang is not null ? sourceLang
                            : System.Text.RegularExpressions.Regex.Match(w.StdErr, @"auto-detected language: (\w+)").Groups[1].Value));
                    _log($"  speech-to-text ({(gpu ? "GPU" : "CPU")}) failed: {w.Tail(2)}");
                }
                catch (Exception ex) when (ex is not OperationCanceledException) { _log("  speech-to-text: " + ex.Message); }
            }
            return null;
        }
        finally { gate.Release(); }
    }
}
