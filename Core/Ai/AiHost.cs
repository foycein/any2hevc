using System.Diagnostics;
using System.Formats.Tar;
using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace Any2Hevc.Ai;

/// <summary>A model the app can run, with exact files (and checksums) so a download is always the tested one.</summary>
/// <param name="Context">Tokens one question may use (its prompt, pictures and answer).</param>
public sealed record ModelChoice(string Id, string Name, string Repo, string File, long Bytes, string Sha256,
    string Mmproj, long MmprojBytes, string MmprojSha256, int MinVramGb, int Context)
{
    public long TotalBytes => Bytes + MmprojBytes;
}

/// <summary>The AI engine build (llama.cpp's server) for one kind of hardware.</summary>
public sealed record RuntimeChoice(string Backend, string[] Archives);

/// <summary>
/// The models and runtime builds the app knows. One model does everything (vision for frames and picture
/// subtitles, translation, reasoning); the biggest that fits the graphics card's memory is used.
/// </summary>
public static class AiCatalog
{
    /// <summary>llama.cpp release the app is tested with.</summary>
    public const string RuntimeTag = "b12542";
    const string Releases = "https://github.com/ggml-org/llama.cpp/releases/download/" + RuntimeTag + "/";

    public static readonly ModelChoice[] Models =
    {
        new("qwen3.8-27b", "Qwen 3.8 27B", "ggml-org/Qwen3.8-27B-GGUF",
            "Qwen3.8-27B-Q4_K_M.gguf", 19403684480, "d15d4b6de55f662ac40e867702d31afe738d032fa06b829b2b1a21a49d4a48ee",
            "mmproj-Qwen3.8-27B-Q8_0.gguf", 629247008, "2e968a6af97ce35d8971890b257b9b7edabf20ad91450501fa53162a19ee33eb",
            MinVramGb: 23, Context: 16384),
        new("qwen3.5-9b", "Qwen 3.5 9B", "unsloth/Qwen3.5-9B-GGUF",
            "Qwen3.5-9B-Q4_K_M.gguf", 5680522464, "03b74727a860a56338e042c4420bb3f04b2fec5734175f4cb9fa853daf52b7e8",
            "mmproj-F16.gguf", 918166080, "f70dc3509053962b0d0d3ee8a7eacebf5d60aa560cad78254ae8698516ae029f",
            MinVramGb: 9, Context: 8192),
        new("qwen3.5-4b", "Qwen 3.5 4B", "unsloth/Qwen3.5-4B-GGUF",
            "Qwen3.5-4B-Q4_K_M.gguf", 2740937888, "00fe7986ff5f6b463e62455821146049db6f9313603938a70800d1fb69ef11a4",
            "mmproj-F16.gguf", 672423616, "cd88edcf8d031894960bb0c9c5b9b7e1fea6ebee02b9f7ce925a00d12891f864",
            MinVramGb: 0, Context: 4096),
    };

    public static ModelChoice? Find(string id) => Models.FirstOrDefault(m => m.Id == id);

    /// <summary>The best model for this much graphics memory (0 = none / unknown: the small one, on the CPU).</summary>
    public static ModelChoice ForVram(double gb) => Models.FirstOrDefault(m => gb >= m.MinVramGb) ?? Models[^1];

    public static string ModelUrl(string repo, string file) => $"https://huggingface.co/{repo}/resolve/main/{file}";

    /// <summary>Runtime builds to try on this PC, best first: CUDA on NVIDIA, Vulkan (any GPU), then the CPU.</summary>
    public static List<RuntimeChoice> Runtimes(bool nvidia)
    {
        var list = new List<RuntimeChoice>();
        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            if (nvidia)
                list.Add(new("cuda", new[] { Releases + $"llama-{RuntimeTag}-bin-win-cuda-12.4-x64.zip", Releases + "cudart-llama-bin-win-cuda-12.4-x64.zip" }));
            list.Add(new("vulkan", new[] { Releases + $"llama-{RuntimeTag}-bin-win-vulkan-x64.zip" }));
            list.Add(new("cpu", new[] { Releases + $"llama-{RuntimeTag}-bin-win-cpu-x64.zip" }));
        }
        else
        {
            list.Add(new("cpu", new[] { Releases + $"llama-{RuntimeTag}-bin-ubuntu-x64.tar.gz" }));
        }
        return list;
    }
}

/// <summary>What the AI is doing. Asleep: everything is downloaded but it isn't loaded (on demand); a question wakes it.</summary>
public enum AiState { Off, Preparing, Downloading, Starting, Ready, Failed, Asleep }

/// <summary>
/// The built-in AI: downloads the runtime and the model once (resumable, checksummed), starts llama.cpp's server
/// as a hidden child process bound to this PC only (it dies with the app), and restarts it if it stops. Nothing
/// to install or manage: it starts with the app and stops with it. <see cref="OnDemand"/> (the app): it's loaded only
/// while there's AI work, so its graphics memory is the files' the rest of the time.
/// </summary>
public sealed class AiHost : IAsyncDisposable
{
    readonly string _dir;
    readonly Action<string> _log;
    readonly HttpClient _http = new() { Timeout = Timeout.InfiniteTimeSpan };
    Process? _server;
    internal Process? Engine => _server; // tests
    CancellationTokenSource? _cts;
    readonly string _key = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));

    public AiState State { get; private set; } = AiState.Off;
    /// <summary>What it's doing, in a few words ("Downloading the AI: 43% of 19 GB").</summary>
    public string Status { get; private set; } = "";
    public double Progress { get; private set; } = -1;
    public ModelChoice? Model { get; private set; }
    public string? Backend { get; private set; }
    /// <summary>Graphics memory seen by the runtime, in GB (0 when none).</summary>
    public double VramGb { get; private set; }
    public AiClient? Client { get; private set; }
    public event Action? Changed;
    /// <summary>How long the engine may take to load before it counts as failed (a first CUDA start compiles its kernels).</summary>
    internal TimeSpan StartLimit { get; init; } = TimeSpan.FromMinutes(30);

    /// <summary>
    /// Asleep until a question comes, and asleep again after <see cref="IdleLimit"/> without one: the 27B's 23 GB would
    /// otherwise leave the graphics card room for one 4K encode and one check at a time, the CPU decoding everything else.
    /// Off (tests): it's loaded once started and stays.
    /// </summary>
    public bool OnDemand { get; init; }
    /// <summary>The tools' "Low CPU priority" setting, which the engine's priority follows (<see cref="Priority"/>) from its
    /// next start.</summary>
    public bool LowPriority { get; set; } = true;

    /// <summary>
    /// One step above the tools on a graphics card: there it needs a core only between the card's steps, and below them a
    /// full CPU cut it from 55 tokens a second to 1 (measured beside six CPU encodes: his answers took over 10 minutes and
    /// were redone line by line). Above them it ran at 92% of its idle speed and cost the encodes 5.5% of the CPU while it
    /// answered, less per answer than level with them (60%). On the CPU it computes with every core: level with them.
    /// </summary>
    internal static ProcessPriorityClass Priority(bool lowPriority, string? backend) => (lowPriority, backend == "cpu") switch
    {
        (true, true) => ProcessPriorityClass.BelowNormal,
        (false, false) => ProcessPriorityClass.AboveNormal,
        _ => ProcessPriorityClass.Normal,
    };
    /// <summary>How long it stays awake without a question; also how long after an urgent one it doesn't step aside.</summary>
    internal TimeSpan IdleLimit { get; init; } = TimeSpan.FromMinutes(2);
    /// <summary>
    /// After two failed wakes in a row, how long a new file's wake waits for room that comes by itself before its questions
    /// go without the AI for a while. Otherwise an urgent wake keeps its room at once, and the sweep's never.
    /// </summary>
    internal TimeSpan ForceAfter { get; init; } = TimeSpan.FromMinutes(30);
    /// <summary>How long the room must have been spare, in a row, before a wake nobody waits for at once (the sweep's) loads.</summary>
    internal TimeSpan SpareFor { get; init; } = TimeSpan.FromSeconds(60);
    /// <summary>After a step-aside, no such wake for this long: it would load into the room the files just took back.</summary>
    internal TimeSpan AsideHold { get; init; } = TimeSpan.FromMinutes(3);
    internal TimeSpan WakePoll { get; init; } = TimeSpan.FromSeconds(5);
    /// <summary>
    /// After a wake that failed, questions go without the AI for this long (twice as long after each further failure in a
    /// row, up to 16 times); then it's tried again, and the files that went without it get their turn. A set-up that failed
    /// (on demand) is tried again the same way.
    /// </summary>
    internal TimeSpan RetryAfter { get; init; } = TimeSpan.FromMinutes(5);
    /// <summary>How long a wake may load once it has been awake before (the first load may compile the card's kernels).</summary>
    internal TimeSpan WakeLimit { get; init; } = TimeSpan.FromMinutes(5);
    /// <summary>The card's room, as the files' tools see it.</summary>
    internal VramGate Gate { get; init; } = VramGate.Card;

    (string Exe, string Model, string Mmproj, int Context, long Need)? _launch; // on demand, once everything is downloaded
    readonly object _use = new();
    int _users; // questions being asked or waiting for it to wake
    int _urgentUsers, _chats; // of those, the urgent ones (a new file's, the chat's), and the chat's
    DateTime _lastUsed, _lastUrgent;
    Task<bool>? _waking;
    int _asides; // step-asides so far: a lease from before one was cut off
    DateTime _lastAside;
    bool _sleepSoon; // SleepNow: asleep once no lease holds it
    bool _squeezed; // woken for the chat beside paused files' tools: the chat's alone, and asleep again once they resume
    bool _wokeOnce;
    int _failedWakes, _window; // failed wakes in a row; which wait after one is on (each failed wake or stop: a new one)
    int _failedSetUps; // set-ups that failed in a row (on demand), for the wait before the next try
    SetUpTry? _setUp; // a failed set-up's next try (on demand)

    /// <summary>A failed set-up's next try: <c>Now</c> starts it at once (a chat question), <c>Done</c> ends with it.</summary>
    sealed record SetUpTry(TaskCompletionSource Now, Task Done);

    /// <summary>Changes with each failed wake and each stop: a job that saw it change went without the AI for a while.</summary>
    internal int Missed { get { lock (_use) return _window; } }

    /// <summary>Whether a question gets an answer: it's awake, or asleep and wakes for it.</summary>
    public bool CanWake => State == AiState.Ready || (OnDemand && _launch is not null && State is AiState.Asleep or AiState.Starting);
    /// <summary>The chat button: also while a failed wake or set-up waits for its next try (a chat question tries at once).</summary>
    public bool CanChat => CanWake || OnDemand && State == AiState.Failed; // on demand both are tried again by themselves

    /// <summary>It has woken since the start, and no wake failed since: the next one should work too.</summary>
    internal bool Proven { get { lock (_use) return _wokeOnce && _failedWakes == 0; } }

    string Where => Backend == "cpu" ? "the CPU" : $"the graphics card ({Backend})";
    const string Sleeping = "AI asleep: it wakes for subtitles and the chat";

    /// <summary>Where runtime and models live (default %LOCALAPPDATA%\any2hevc\ai).</summary>
    public AiHost(string? dir, Action<string> log)
    {
        _dir = dir ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), Tools.AppName, "ai");
        _log = log;
    }

    /// <summary>Tests: an AI server that's already running.</summary>
    internal AiHost(string dir, AiClient client) : this(dir, _ => { }) => (Client, State) = (client, AiState.Ready);

    public string Folder => _dir;

    void Set(AiState state, string status, double progress = -1)
    {
        State = state;
        Status = status;
        Progress = progress;
        Changed?.Invoke();
    }

    /// <summary>
    /// Makes the AI ready: downloads what's missing, picks the backend and model that suit this PC, starts the server.
    /// Never throws: on failure the state says why, and the app works on without AI.
    /// </summary>
    /// <param name="modelId">A catalog id to use instead of choosing by graphics memory.</param>
    /// <param name="testModel">Tests: an existing model file pair (model, mmproj) to use as is.</param>
    public async Task StartAsync(string? modelId = null, (string Model, string Mmproj)? testModel = null, bool nvidiaHint = false)
    {
        if (State is AiState.Preparing or AiState.Downloading or AiState.Starting or AiState.Ready or AiState.Asleep) return;
        _cts = new CancellationTokenSource();
        var ct = _cts.Token;
        try
        {
            Set(AiState.Preparing, "Getting the AI ready…");
            Directory.CreateDirectory(_dir);
            string? exe = null;
            string? lastError = null;
            foreach (var rt in AiCatalog.Runtimes(nvidiaHint || HasNvidia()))
            {
                try
                {
                    var bin = await EnsureRuntimeAsync(rt, ct);
                    var (devices, vram) = await ListDevicesAsync(bin, ct);
                    if (rt.Backend != "cpu" && devices == 0)
                    {
                        _log($"AI: the {rt.Backend} runtime sees no graphics card; trying the next one");
                        continue;
                    }
                    (exe, Backend, VramGb) = (bin, rt.Backend, vram);
                    break;
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    lastError = ex.Message;
                    _log($"AI: {rt.Backend} runtime not usable ({ex.Message})");
                }
            }
            if (exe is null) throw new InvalidOperationException("no AI runtime works on this PC" + (lastError is null ? "" : $" ({lastError})"));

            string modelPath, mmprojPath;
            int context;
            if (testModel is { } tm)
            {
                (modelPath, mmprojPath, context) = (tm.Model, tm.Mmproj, 2048);
                Model = new ModelChoice("test", Path.GetFileNameWithoutExtension(tm.Model), "", tm.Model, 0, "", tm.Mmproj, 0, "", 0, context);
            }
            else
            {
                Model = (modelId is not null ? AiCatalog.Find(modelId) : null) ?? AiCatalog.ForVram(Backend == "cpu" ? 0 : VramGb);
                (modelPath, mmprojPath) = await EnsureModelAsync(Model, ct);
                context = Model.Context;
            }

            if (OnDemand)
            {
                lock (_use) (_launch, _failedWakes, _wokeOnce, _failedSetUps) = ((exe, modelPath, mmprojPath, context, FootprintMib(Model, Backend)), 0, false, 0);
                Client ??= new AiClient("http://127.0.0.1:1", _key) { Host = this }; // the jobs hold it from the start; each wake points it at the engine
                Set(AiState.Asleep, Sleeping);
                _log($"AI: ready to wake ({Model.Name} on {Where}); asleep while nothing needs it, so the graphics card is the files'");
                return;
            }
            Set(AiState.Starting, $"Starting the AI ({Model.Name})…");
            await LaunchWithRoomAsync(exe, modelPath, mmprojPath, context, FootprintMib(Model, Backend), Tools.FreeVramMibAsync, TimeSpan.FromSeconds(5), ct);
            Set(AiState.Ready, $"AI ready: {Model.Name} on {Where}");
            _log("AI: " + Status);
        }
        catch (OperationCanceledException)
        {
            Set(AiState.Off, "AI off");
        }
        catch (Exception ex)
        {
            _log("AI: not available: " + ex.Message);
            // On demand nothing is loaded here: a download cut off, no disk space or no runtime starting is tried again by
            // itself, as a failed wake is, and at once by a chat question. Before, the sweep and the new files' subtitles waited
            // for the app's next start.
            TimeSpan? again = null;
            if (OnDemand)
            {
                lock (_use) again = RetryAfter * (1 << Math.Min(_failedSetUps++, 4));
                Client ??= new AiClient("http://127.0.0.1:1", _key) { Host = this }; // the chat asks through it
            }
            Set(AiState.Failed, "AI not available: " + ex.Message + (again is { } a ? $"; trying again at {DateTime.Now + a:HH:mm}" : ""));
            if (again is { } wait)
            {
                // Started once it's Failed (a start while it still prepares does nothing), on another thread: it's in _setUp
                // before its own failure can put the next try there.
                var now = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                lock (_use) _setUp = new(now, Task.Run(() => SetUpAgainAsync(wait, now.Task, ct, modelId, testModel, nvidiaHint)));
            }
        }
    }

    /// <summary>A set-up that failed is tried again after <paramref name="wait"/>, or at once on <paramref name="now"/> (a chat
    /// question), unless it was stopped meanwhile (the app's end, or another model chosen: <paramref name="ct"/> is that start's).</summary>
    async Task SetUpAgainAsync(TimeSpan wait, Task now, CancellationToken ct, string? modelId, (string Model, string Mmproj)? testModel, bool nvidiaHint)
    {
        await Task.WhenAny(Task.Delay(wait, ct), now);
        if (ct.IsCancellationRequested) return;
        await StartAsync(modelId, testModel, nvidiaHint);
    }

    static bool HasNvidia()
    {
        if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows)) return false;
        var sys = Environment.GetFolderPath(Environment.SpecialFolder.System);
        return File.Exists(Path.Combine(sys, "nvcuda.dll")) || File.Exists(Path.Combine(sys, "nvidia-smi.exe"));
    }

    // ---------- runtime ----------

    async Task<string> EnsureRuntimeAsync(RuntimeChoice rt, CancellationToken ct)
    {
        var folder = Path.Combine(_dir, "runtime", $"{AiCatalog.RuntimeTag}-{rt.Backend}");
        var exeName = RuntimeInformation.IsOSPlatform(OSPlatform.Windows) ? "llama-server.exe" : "llama-server";
        var found = Directory.Exists(folder) ? Directory.EnumerateFiles(folder, exeName, SearchOption.AllDirectories).FirstOrDefault() : null;
        if (found is not null && File.Exists(Path.Combine(folder, ".complete"))) return found;

        if (Directory.Exists(folder)) Directory.Delete(folder, true);
        var staging = folder + ".part";
        if (Directory.Exists(staging)) Directory.Delete(staging, true);
        Directory.CreateDirectory(staging);
        foreach (var url in rt.Archives)
        {
            var archive = Path.Combine(_dir, "downloads", Path.GetFileName(new Uri(url).LocalPath));
            await DownloadAsync(url, archive, -1, null, $"Downloading the AI engine ({rt.Backend})", ct);
            Extract(archive, staging);
            File.Delete(archive);
        }
        // Linux builds keep the binaries in a sub-folder; make them runnable.
        if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            foreach (var f in Directory.EnumerateFiles(staging, "*", SearchOption.AllDirectories))
                try { File.SetUnixFileMode(f, File.GetUnixFileMode(f) | UnixFileMode.UserExecute); } catch { }
        File.WriteAllText(Path.Combine(staging, ".complete"), AiCatalog.RuntimeTag);
        Directory.Move(staging, folder);
        return Directory.EnumerateFiles(folder, exeName, SearchOption.AllDirectories).FirstOrDefault()
               ?? throw new InvalidOperationException($"{exeName} missing from the {rt.Backend} download");
    }

    static void Extract(string archive, string to)
    {
        if (archive.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
        {
            ZipFile.ExtractToDirectory(archive, to, overwriteFiles: true);
            return;
        }
        using var file = File.OpenRead(archive);
        using var gz = new GZipStream(file, CompressionMode.Decompress);
        TarFile.ExtractToDirectory(gz, to, overwriteFiles: true);
    }

    static readonly Regex DeviceLine = new(@"^\s*(?<name>[A-Za-z]+\d+)\s*:\s*(?<desc>.+?)\((?<total>\d+)\s*MiB", RegexOptions.Multiline | RegexOptions.Compiled);

    /// <summary>The runtime's own list of graphics devices: how many, and the biggest one's memory in GB.</summary>
    static async Task<(int Devices, double VramGb)> ListDevicesAsync(string exe, CancellationToken ct)
    {
        var r = await Tools.RunAsync(exe, new[] { "--list-devices" }, ct);
        var found = Devices(r.StdOut + "\n" + r.StdErr);
        if (r.ExitCode != 0 && found.Devices == 0) throw new InvalidOperationException("the runtime doesn't start: " + r.Tail(2));
        return found;
    }

    /// <summary>
    /// Graphics devices in "--list-devices" output ("CUDA0: NVIDIA GeForce RTX 5090 (32606 MiB, 30991 MiB free)"). The
    /// card's total memory, not what's free: twelve encodes running when the app starts mustn't make it pick a smaller AI.
    /// </summary>
    internal static (int Devices, double VramGb) Devices(string text)
    {
        var devices = DeviceLine.Matches(text).Where(m => !m.Groups["name"].Value.StartsWith("CPU", StringComparison.OrdinalIgnoreCase)).ToList();
        return (devices.Count, devices.Count == 0 ? 0 : devices.Max(m => double.Parse(m.Groups["total"].Value)) / 1024.0);
    }

    // ---------- model ----------

    async Task<(string Model, string Mmproj)> EnsureModelAsync(ModelChoice m, CancellationToken ct)
    {
        var folder = Path.Combine(_dir, "models", m.Id);
        var model = Path.Combine(folder, m.File);
        var mmproj = Path.Combine(folder, m.Mmproj);
        long free = Tools.FreeSpace(_dir) ?? long.MaxValue;
        long need = (File.Exists(model) ? 0 : m.Bytes) + (File.Exists(mmproj) ? 0 : m.MmprojBytes);
        if (need > 0 && free < need + (2L << 30))
            throw new InvalidOperationException($"not enough free space for the AI model ({Tools.Size(need)} needed in {_dir})");
        await DownloadAsync(AiCatalog.ModelUrl(m.Repo, m.Mmproj), mmproj, m.MmprojBytes, m.MmprojSha256, $"Downloading the AI's eyes ({m.Name})", ct);
        await DownloadAsync(AiCatalog.ModelUrl(m.Repo, m.File), model, m.Bytes, m.Sha256, $"Downloading the AI ({m.Name})", ct);
        return (model, mmproj);
    }

    /// <summary>Downloads one file for another tool (resumable; size and SHA-256 checked when given). The AI's own
    /// state stays as it is: it may be in use meanwhile.</summary>
    public Task FetchAsync(string url, string target, long size, string? sha256, CancellationToken ct) =>
        DownloadAsync(url, target, size, sha256, null, ct);

    /// <summary>How long a download may get no data before its connection is dropped and the download resumed.</summary>
    internal TimeSpan Stall { get; init; } = TimeSpan.FromMinutes(2);

    readonly HashSet<string> _notTested = new(); // downloads (url and checksum) that came whole and aren't the tested file

    /// <summary>
    /// Downloads to a .part file, resuming where an earlier attempt stopped, then checks size and SHA-256 before the
    /// file takes its real name. A finished, verified file is never downloaded again. With <paramref name="what"/>,
    /// the AI's state shows the progress.
    /// </summary>
    async Task DownloadAsync(string url, string target, long size, string? sha256, string? what, CancellationToken ct)
    {
        if (File.Exists(target) && (size < 0 || new FileInfo(target).Length == size)) return;
        // One that came whole and wrong (replaced where it's published) isn't downloaded again this session: each try of the
        // set-up (every 80 min at most, for good) downloaded the 19 GB model five times.
        string key = url + " " + sha256;
        lock (_notTested) if (_notTested.Contains(key)) throw new IOException(NotTested);
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        var part = target + ".part";
        bool fresh = false; // every byte in the part came in this call (one kept from before may be what's damaged)
        bool again = true; // another attempt now may get it
        for (int attempt = 1; ; attempt++)
        {
            try
            {
                long have = File.Exists(part) ? new FileInfo(part).Length : 0;
                if (size > 0 && have > size) { File.Delete(part); have = 0; }
                if (size < 0 || have < size)
                {
                    // A connection a short outage left silent (a router restarting) never ends by itself: with no data for
                    // Stall it's dropped, and resumed as one cut off.
                    using var stall = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    stall.CancelAfter(Stall);
                    using var req = new HttpRequestMessage(HttpMethod.Get, url);
                    if (have > 0) req.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(have, null);
                    using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, stall.Token);
                    if (resp.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable) { File.Delete(part); continue; }
                    resp.EnsureSuccessStatusCode();
                    bool append = have > 0 && resp.StatusCode == HttpStatusCode.PartialContent;
                    // Not the tested file's size: none of it is downloaded (a part kept stays), so a later try costs nothing.
                    if (size > 0 && (append ? resp.Content.Headers.ContentRange?.Length : resp.Content.Headers.ContentLength) is { } whole && whole != size)
                    {
                        again = false;
                        throw new IOException($"the file there isn't the tested one ({whole:N0} bytes, not {size:N0})");
                    }
                    if (!append) (have, fresh) = (0, true);
                    long total = size > 0 ? size : (resp.Content.Headers.ContentLength ?? -1) + have;
                    await using var src = await resp.Content.ReadAsStreamAsync(stall.Token);
                    await using var dst = new FileStream(part, append ? FileMode.Append : FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20);
                    var buf = new byte[1 << 20];
                    long done = have;
                    var shown = DateTime.MinValue;
                    int n;
                    while ((n = await src.ReadAsync(buf, stall.Token)) > 0)
                    {
                        stall.CancelAfter(Stall);
                        await dst.WriteAsync(buf.AsMemory(0, n), ct);
                        done += n;
                        if (what is not null && DateTime.UtcNow - shown > TimeSpan.FromMilliseconds(500))
                        {
                            shown = DateTime.UtcNow;
                            Set(AiState.Downloading, total > 0 ? $"{what}: {done / (double)total:P0} of {Tools.Size(total)}" : $"{what}: {Tools.Size(done)}",
                                total > 0 ? done / (double)total : -1);
                        }
                    }
                }
                if (size > 0 && new FileInfo(part).Length != size) throw new IOException("download incomplete");
                if (sha256 is { Length: > 0 })
                {
                    if (what is not null) Set(AiState.Downloading, $"{what}: checking the download…");
                    string hash; // the part closed first: Windows won't delete a file still open
                    await using (var f = File.OpenRead(part)) hash = Convert.ToHexString(await SHA256.HashDataAsync(f, ct)).ToLowerInvariant();
                    if (hash != sha256)
                    {
                        File.Delete(part);
                        // Downloaded once more from the start (a part kept from before, a power cut's say, may be what's
                        // damaged); whole and damaged from the start, it isn't the tested file.
                        if (fresh)
                        {
                            lock (_notTested) _notTested.Add(key);
                            again = false;
                            throw new IOException(NotTested);
                        }
                        throw new IOException("download damaged (checksum mismatch)");
                    }
                }
                File.Move(part, target, overwrite: true);
                return;
            }
            catch (Exception ex) when (again && !ct.IsCancellationRequested)
            {
                bool stalled = ex is OperationCanceledException; // no data for Stall: not a stop
                if (attempt == 5)
                {
                    if (stalled) throw new IOException($"download stalled (no data for {Stall.TotalSeconds:0} s)");
                    throw;
                }
                _log($"AI: download interrupted ({(stalled ? "no data came" : ex.Message)}), retrying");
                await Task.Delay(TimeSpan.FromSeconds(5 * attempt), ct);
            }
        }
    }

    const string NotTested = "the file there isn't the tested one (its checksum differs)";

    // ---------- server ----------

    /// <summary>
    /// Questions the AI works on at once (llama.cpp's -np). Measured with the 27B on an RTX 5090: 8 slots translate about
    /// twice as fast as 2 and read picture subtitles about 1.5 times as fast, for 2 GB more graphics memory.
    /// </summary>
    public const int Slots = 8;
    /// <summary>
    /// The slots' shared memory pool, in whole contexts of one question: three where the card has room to spare, two (as
    /// much as the two slots had) on one just big enough for the model: a 24 GB card can't hold the 27B's third.
    /// </summary>
    internal static int PoolContexts(double vramGb, int minVramGb) => vramGb >= minVramGb + 4 ? 3 : 2;

    /// <summary>
    /// The one gate every job's questions go through (subtitles, translations, the advisor), shared by all files: every
    /// slot but one, which stays free so the chat answers at once while twelve files read their subtitles.
    /// </summary>
    public static readonly SemaphoreSlim JobSlots = new(Slots - 1, Slots - 1);

    /// <summary>Questions asked again after the slots' shared memory ran out: one at a time.</summary>
    static readonly SemaphoreSlim AskedAgain = new(1, 1);

    static readonly AsyncLocal<Action<string>?> WaitingScope = new();

    /// <summary>Shows the calling job waiting for the AI to wake (it flows through awaits); null: not shown.</summary>
    public static Action<string>? Waiting { get => WaitingScope.Value; set => WaitingScope.Value = value; }

    static readonly AsyncLocal<bool> UrgentScope = new();

    /// <summary>The calling job's questions are urgent, a new file's (it flows through awaits; the chat's are by themselves):
    /// its wake keeps room on the card at once, and the AI doesn't step aside while they come. Otherwise a wake takes only
    /// spare room.</summary>
    public static bool Urgent { get => UrgentScope.Value; set => UrgentScope.Value = value; }

    /// <summary>The card has room for the AI now beside the files' tools, and no tool waits for room (or it's awake for them,
    /// and not about to step aside): a sweep job takes its file only then.</summary>
    public bool SpareRoomNow
    {
        get
        {
            long need;
            lock (_use)
            {
                if (State == AiState.Ready) return !_squeezed && !Yields();
                if (!OnDemand || _launch is not { } l || State is not (AiState.Asleep or AiState.Starting)) return false;
                need = l.Need;
            }
            return need == 0 || Gate.SpareNow(need);
        }
    }

    /// <summary>Sleeps the engine as soon as no lease is held (the sweep's end), not after <see cref="IdleLimit"/>; after an
    /// urgent use (the chat's answer), only once IdleLimit has passed since: his next question finds it awake.</summary>
    public void SleepNow() { lock (_use) _sleepSoon = State == AiState.Ready; }

    // A tool waits for the card's room the awake AI holds: it's about to give it back (only the urgent may still use it).
    bool Yields() => OnDemand && _launch is { Need: > 0 } && Gate.Starved; // under _use

    // It gives the card's room back to a tool that waits for it: no urgent use holds it or came within IdleLimit, and nothing is paused.
    bool GivesWay(DateTime now) => _urgentUsers == 0 && now - _lastUrgent >= IdleLimit && !PauseGate.AnyPaused; // under _use

    // It gives that room back now: a tool waits for it.
    bool StepsAside(DateTime now) => Yields() && GivesWay(now); // under _use

    /// <summary>
    /// One job question to <paramref name="ai"/>, asked once it's awake and a slot is free. A sleeping AI is woken for it,
    /// unless <paramref name="wake"/> is false: then, like an AI that's off or couldn't wake, it isn't asked (an exception).
    /// One the AI's step-aside cut off is asked again once it's awake again: no caller counts it as a failure (a batch
    /// gone line by line, a line unanswered, pictures kept as pictures).
    /// </summary>
    public static async Task<T> AskAsync<T>(AiClient? ai, Func<Task<T>> ask, CancellationToken ct, bool wake = true)
    {
        while (true)
        {
            using var awake = ai?.Host is { } host
                ? await host.LeaseAsync(wake, ct) ?? throw new InvalidOperationException(wake ? "the AI isn't available" : "the AI is asleep")
                : null;
            try { return await AskedAsync(ask, ct); }
            catch (Exception) when (awake is Lease { Cut: true } && !ct.IsCancellationRequested) { }
        }
    }

    static async Task<T> AskedAsync<T>(Func<Task<T>> ask, CancellationToken ct)
    {
        try { return await InSlotAsync(ask, ct); }
        catch (Exception ex) when (PoolFull(ex)) { }
        // The questions at work filled the slots' shared memory, so llama.cpp stopped them all: they're asked again one
        // at a time beside the others, so the same big ones (a season's glossaries, say) can't fill it again together.
        await AskedAgain.WaitAsync(ct);
        try
        {
            for (int attempt = 1; ; attempt++)
                try { return await InSlotAsync(ask, ct); }
                catch (Exception ex) when (attempt < 3 && PoolFull(ex)) { }
        }
        finally { AskedAgain.Release(); }
    }

    // A paused job waits before it takes a slot and gives back one it got while paused: a question's time limit (the
    // advisor's) starts once it's asked, never in a pause or in the wait for a slot.
    static async Task<T> InSlotAsync<T>(Func<Task<T>> ask, CancellationToken ct)
    {
        while (true)
        {
            if (PauseGate.Current is { } pause) await pause.WaitAsync(ct);
            await JobSlots.WaitAsync(ct);
            if (PauseGate.Current is not { Paused: true }) break;
            JobSlots.Release();
        }
        try { return await ask(); }
        finally { JobSlots.Release(); }
    }

    // llama.cpp's errors for every question at work when their shared memory runs out, the second for one with pictures
    // (one question too long for its slot gets "exceeds the available context size" instead).
    internal static bool PoolFull(Exception ex) => ex.Message.Contains("Context size has been exceeded", StringComparison.Ordinal) ||
                                                   ex.Message.Contains("failed to process mtmd chunk", StringComparison.Ordinal);

    int _port;

    /// <summary>Graphics memory a model takes once loaded, in MiB (0 on the CPU).</summary>
    // shortcut: its files plus 4 GiB for the slots' pool and buffers (the 27B measured 23.6 GB); measure again if the pool changes.
    internal static long FootprintMib(ModelChoice m, string? backend) => backend == "cpu" ? 0 : m.TotalBytes / (1024 * 1024) + 4096;

    /// <summary>How long the AI waits for encodes to give it room before it loads anyway (as long as encodes wait for it).</summary>
    internal TimeSpan RoomLimit { get; init; } = TimeSpan.FromMinutes(10);

    /// <summary>
    /// Loads the model once the card has room for it: new encodes leave its memory free while it waits and loads, and
    /// running ones finish (after a restart they can fill the card). Without room it would spill into shared memory.
    /// </summary>
    internal async Task LaunchWithRoomAsync(string exe, string model, string mmproj, int context, long need,
        Func<CancellationToken, Task<long?>> freeMib, TimeSpan every, CancellationToken ct)
    {
        Interlocked.Exchange(ref Tools.ReservedVramMib, need);
        try
        {
            if (need > 0 && await freeMib(ct) is { } free && free < need)
            {
                _log($"AI: waiting for room on the graphics card ({free / 1024.0:0.0} GB free, {need / 1024.0:0.0} GB needed); new encodes wait meanwhile");
                await Tools.WaitForVramAsync(freeMib, every, RoomLimit, ct, need);
            }
            await LaunchAsync(exe, model, mmproj, context, StartLimit, ct);
        }
        finally { Interlocked.Exchange(ref Tools.ReservedVramMib, 0); }
    }

    // ---------- on demand ----------

    /// <summary>
    /// Keeps the AI awake while the lease is held, waking it first if it sleeps and <paramref name="wake"/>. Null when no
    /// answer can come: off, failed, its wake failed, or asleep and not woken. <paramref name="chat"/>: the chat's, whose
    /// answer he waits for: urgent, as a new file's (<see cref="Urgent"/>), and it may also try a failed wake or set-up again
    /// at once.
    /// </summary>
    internal async Task<IDisposable?> UseAsync(bool wake, CancellationToken ct, bool chat = false)
    {
        bool urgent = chat || Urgent, tried = false;
        while (true)
        {
            Task<bool>? waking = null;
            Task? setUp = null;
            int asides = 0;
            lock (_use)
            {
                // Woken for the chat beside paused files, it's the chat's: a file's question waits for it to sleep (once
                // they resume), then wakes it with its room. About to step aside for a tool, it takes no question nobody
                // waits for at once: that one waits for its next wake.
                bool held = State == AiState.Ready && (_squeezed && !chat || !urgent && Yields());
                if (State == AiState.Ready && !held) return Take(urgent, chat, joined: false);
                // A set-up that failed: the chat tries it again at once (he waits for its answer), once a question.
                if (chat && wake && _launch is null && _setUp is { } s && !tried)
                {
                    s.Now.TrySetResult();
                    (setUp, tried) = (s.Done, true);
                }
                // The chat may also try again a wake that failed (he waits for its answer); the files wait for RetryAfter.
                else if (!wake || !OnDemand || _launch is null ||
                    !held && State is not (AiState.Asleep or AiState.Starting) && !(chat && State == AiState.Failed)) return null;
                else if (!held)
                {
                    (_users, _urgentUsers, _chats) = (_users + 1, _urgentUsers + (urgent ? 1 : 0), _chats + (chat ? 1 : 0));
                    (waking, asides) = (_waking ??= Task.Run(WakeAsync), _asides);
                }
            }
            if (setUp is not null) { await setUp.WaitAsync(ct); continue; }
            if (waking is null) { await Task.Delay(WakePoll, ct); continue; }
            bool up = false;
            try { up = await waking.WaitAsync(ct); }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { } // stopped meanwhile (its settings changed): no answer
            finally
            {
                // The chat gone (he closed it), its hurry goes with it: the files that joined its wake wait as theirs do.
                if (!up) Release(urgent, chat, served: false);
            }
            if (!up)
            {
                lock (_use) if (_asides != asides) continue; // its load gave way to a file's tool: asked again at its next wake
                return null;
            }
            lock (_use) if ((chat || !_squeezed) && (urgent || !Yields())) return Take(urgent, chat, joined: true);
            Release(urgent, chat, served: false);
        }
    }

    Lease Take(bool urgent, bool chat, bool joined) // under _use
    {
        if (!joined) (_users, _urgentUsers, _chats) = (_users + 1, _urgentUsers + (urgent ? 1 : 0), _chats + (chat ? 1 : 0));
        _sleepSoon = false; // in use again: it sleeps after IdleLimit as usual
        return new Lease(this, urgent, chat, _asides);
    }

    /// <summary><see cref="UseAsync"/> for a job: a paused one waits first (it doesn't wake it), and shows the wait for the wake.</summary>
    internal async Task<IDisposable?> LeaseAsync(bool wake, CancellationToken ct)
    {
        if (PauseGate.Current is { } pause) await pause.WaitAsync(ct);
        bool yields;
        lock (_use) yields = !Urgent && Yields();
        if (wake && (State != AiState.Ready || yields)) Waiting?.Invoke("Waiting for the AI: it wakes once the graphics card has room…");
        return await UseAsync(wake, ct);
    }

    void Release(bool urgent, bool chat, bool served)
    {
        lock (_use)
        {
            (_users, _urgentUsers, _chats, _lastUsed) = (_users - 1, _urgentUsers - (urgent ? 1 : 0), _chats - (chat ? 1 : 0), DateTime.UtcNow);
            if (urgent && served) _lastUrgent = _lastUsed; // someone waits for its answers: it doesn't step aside for a while
        }
    }

    sealed class Lease(AiHost host, bool urgent, bool chat, int asides) : IDisposable
    {
        int _done;
        /// <summary>It stepped aside since this lease was taken: a question asked on it was cut off.</summary>
        internal bool Cut => Volatile.Read(ref host._asides) != asides;
        public void Dispose() { if (Interlocked.Exchange(ref _done, 1) == 0) host.Release(urgent, chat, served: true); }
    }

    /// <summary>
    /// Loads the sleeping AI once the card has room: kept for it between two admissions of the files' tools, so none takes
    /// it meanwhile. An urgent wake (a new file's, the chat's) keeps its room at once: new tools leave it free, and it loads
    /// once running ones end. Any other (the sweep's) takes only spare room, there for <see cref="SpareFor"/> in a row with
    /// no tool waiting, and none for <see cref="AsideHold"/> after a step-aside. A pause holds the files' tools and their
    /// memory where they are, so its time doesn't count, and the chat then loads it at once, for itself
    /// (<see cref="_squeezed"/>). With nothing of ours on the card it loads anyway after <see cref="RoomLimit"/>. False when
    /// nobody waits for it anymore, or it failed (then questions go without it for a while: <see cref="RetryAfter"/>).
    /// </summary>
    async Task<bool> WakeAsync()
    {
        var ct = _cts?.Token ?? CancellationToken.None;
        var (waited, last) = (TimeSpan.Zero, DateTime.UtcNow);
        DateTime? spare = null; // since when the room has been spare, for a wake that takes only that
        bool up = false, squeezed = false, gaveUp = false, gaveWay = false;
        (string Why, TimeSpan Wait, int Window)? failed = null;
        try
        {
            var (exe, model, mmproj, context, need) = _launch ?? throw new InvalidOperationException("the AI is off");
            Set(AiState.Starting, "AI waking: waiting for room on the graphics card…");
            bool told = false;
            while (true)
            {
                bool urgent, chat;
                int failedBefore;
                DateTime aside;
                lock (_use)
                {
                    if (_users == 0) return false; // its questions went (the files stopped): it sleeps on
                    (urgent, chat, failedBefore, aside) = (_urgentUsers > 0, _chats > 0, _failedWakes, _lastAside);
                }
                if (need == 0) break;
                bool paused = PauseGate.AnyPaused;
                var now = DateTime.UtcNow;
                if (!paused) waited += now - last;
                last = now;
                if (urgent)
                {
                    if (await Gate.ReserveAsync(need, ct)) break;
                    // Failed twice in a row (a damaged model, a driver its runtime can't use): the files' tools aren't held
                    // back again to fail in seconds. A new file's wake takes room that comes by itself (the chat's still
                    // keeps it: he waits), and goes without it after ForceAfter.
                    bool keeps = chat || failedBefore < 2;
                    if (!keeps && waited >= ForceAfter) { gaveUp = true; throw new InvalidOperationException("no room on the graphics card for it yet"); }
                    Interlocked.Exchange(ref Tools.ReservedVramMib, keeps ? need : 0);
                    if (keeps && !told) _log($"AI: new tools on the graphics card leave it room ({need / 1024.0:0.0} GB) until it's awake");
                    told |= keeps;
                    spare = null;
                }
                else
                {
                    Interlocked.Exchange(ref Tools.ReservedVramMib, 0); // the urgent ones gone: the files' tools go on
                    // Spare all along: no pause (a file's wake never loads in one), and no tool waited since, even between looks.
                    if (paused || spare is { } since && Gate.LastStarved >= since) spare = null;
                    bool due = now - (spare ?? now) >= SpareFor && now - aside >= AsideHold;
                    // Its load gives way to a check as to an encode, unless a new file or the chat joins it (read live).
                    if (paused || !await Gate.ReserveAsync(need, ct, spare: true, keep: due, givesWay: () => { lock (_use) return GivesWay(DateTime.UtcNow); }))
                        spare = null;
                    else if (due) break;
                    else spare ??= now;
                }
                squeezed = chat && paused;
                if (squeezed || waited >= RoomLimit && Gate.Use().On == 0)
                {
                    Interlocked.Exchange(ref Tools.ReservedVramMib, need);
                    _log(squeezed ? "AI: waking for the chat beside the paused files (asleep again once they resume)"
                                  : "AI: the graphics card stays full (another program): waking anyway");
                    break;
                }
                await Task.Delay(WakePoll, ct);
            }
            Set(AiState.Starting, $"Waking the AI ({Model!.Name})…");
            // While it loads, too, it gives way to a file's tool that waits for room (conversions never wait for it).
            await LaunchAsync(exe, model, mmproj, context, _wokeOnce ? WakeLimit : StartLimit, ct, () => { lock (_use) return gaveWay = StepsAside(DateTime.UtcNow); });
            up = true;
            return true;
        }
        catch (OperationCanceledException) when (gaveWay)
        {
            return false; // a step-aside, not a failed wake: its questions are asked again at its next wake
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            lock (_use)
            {
                if (!gaveUp) _failedWakes++; // no room isn't a failure of its own: the wait stays as it was
                failed = (ex.Message, RetryAfter * (1 << Math.Min(_failedWakes - 1, 4)), ++_window);
            }
            _log($"AI: couldn't wake: {ex.Message}; tried again in {failed.Value.Wait.TotalMinutes:0} min (the files go on without it meanwhile)");
            return false;
        }
        finally
        {
            Gate.Unreserve(); // awake, its memory is in nvidia-smi's figure
            Process? p;
            lock (_use)
            {
                (_waking, p) = (null, _server);
                if (gaveWay) (_asides, _lastAside) = (_asides + 1, DateTime.UtcNow); // with _waking: UseAsync's waiters see it
                if (up && p is not null && State == AiState.Starting)
                    (State, Status, _lastUsed, _squeezed, _wokeOnce, _failedWakes, _sleepSoon) = (AiState.Ready, $"AI awake: {Model!.Name} on {Where}", DateTime.UtcNow, squeezed, true, 0, false);
                else if (State == AiState.Starting)
                    (State, Status) = _launch is null ? (AiState.Off, "AI off")
                        : failed is { } f ? (AiState.Failed, $"AI couldn't wake ({f.Why}); trying again at {DateTime.Now + f.Wait:HH:mm}")
                        : (AiState.Asleep, Sleeping);
            }
            Changed?.Invoke();
            if (failed is { } fw) _ = RetryLaterAsync(fw.Wait, fw.Window);
            if (gaveWay) _log("AI: its wake gave way: a file's tool waits for the graphics card's memory (it wakes again once there's room to spare)");
            if (up && p is not null)
            {
                _log("AI: " + Status);
                WatchIdle(p);
            }
        }
    }

    /// <summary>
    /// After a failed wake's wait it may wake again (CanWake, and Changed: the app then queues the files that went without it).
    /// </summary>
    async Task RetryLaterAsync(TimeSpan wait, int window)
    {
        await Task.Delay(wait);
        lock (_use)
        {
            if (State != AiState.Failed || _launch is null || _window != window) return; // stopped, or restarted meanwhile
            (State, Status) = (AiState.Asleep, Sleeping);
        }
        Changed?.Invoke();
    }

    /// <summary>
    /// Puts the awake AI back to sleep once no question has come for <see cref="IdleLimit"/>: its graphics memory is the
    /// files' again. Woken for the chat beside paused files: as soon as they resume and the chat lets it go. After
    /// <see cref="SleepNow"/>: as soon as no lease holds it and no urgent use came within IdleLimit. A tool waiting for the
    /// card's room: at once, its questions cut off and asked again at its next wake, unless an urgent one holds it or came
    /// within IdleLimit (not a failed wake).
    /// </summary>
    void WatchIdle(Process p) => _ = Task.Run(async () =>
    {
        while (true)
        {
            await Task.Delay(WakePoll);
            bool resumed, aside, soon;
            lock (_use)
            {
                if (_server != p || State != AiState.Ready) return; // stopped, crashed, or put to sleep
                var now = DateTime.UtcNow;
                resumed = _squeezed && !PauseGate.AnyPaused; // their tools need that memory back
                bool idle = _users == 0 && (resumed || _sleepSoon && now - _lastUrgent >= IdleLimit || now - _lastUsed >= IdleLimit);
                aside = !idle && StepsAside(now);
                if (!idle && !aside) continue;
                soon = _sleepSoon;
                if (aside) (_asides, _lastAside) = (_asides + 1, now);
                (_server, State, Status, _squeezed, _sleepSoon) = (null, AiState.Asleep, Sleeping, false, false); // a question from here on wakes it again
            }
            Changed?.Invoke();
            try { p.Kill(entireProcessTree: true); await p.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10)); }
            catch { }
            _log(aside ? "AI: asleep: a file's tool waits for the graphics card's memory (it wakes again once there's room to spare)"
                 : resumed ? "AI: asleep: the files resumed, and their tools need the graphics card's memory"
                 : soon ? "AI: asleep: its work is done, so the graphics card's memory is the files'"
                 : $"AI: asleep after {IdleLimit.TotalMinutes:0.#} min without AI work: the graphics card's memory is the files'");
            return;
        }
    });

    /// <param name="stepsAside">Asked while it loads: true stops the load (an <see cref="OperationCanceledException"/>).</param>
    internal async Task LaunchAsync(string exe, string model, string mmproj, int context, TimeSpan limit, CancellationToken ct,
        Func<bool>? stepsAside = null)
    {
        _port = FreePort();
        // The slots share one memory pool: each question may still use the model's whole context, as it could with two
        // slots of their own, and three contexts held twelve episodes' first questions at once (glossaries of 6,000
        // tokens each). When the pool does fill up, AskAsync asks again.
        var args = new List<string>
        {
            "-m", model, "--mmproj", mmproj, "--host", "127.0.0.1", "--port", _port.ToString(), "--api-key", _key,
            "-c", (context * PoolContexts(VramGb, Model!.MinVramGb)).ToString(), "-np", Slots.ToString(), "-kvu", "--kv-unified-per-slot", context.ToString(),
            "--jinja", "--no-webui", "-ngl", "999", "--flash-attn", "auto", "--reasoning-format", "deepseek",
        };
        var psi = new ProcessStartInfo(exe) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true, RedirectStandardOutput = true };
        foreach (var a in args) psi.ArgumentList.Add(a);
        psi.WorkingDirectory = Path.GetDirectoryName(exe)!;
        var tail = new Queue<string>();
        var p = new Process { StartInfo = psi, EnableRaisingEvents = true };
        void Keep(string? line)
        {
            if (line is null) return;
            lock (tail)
            {
                tail.Enqueue(line);
                while (tail.Count > 40) tail.Dequeue();
            }
        }
        p.OutputDataReceived += (_, e) => Keep(e.Data);
        p.ErrorDataReceived += (_, e) => Keep(e.Data);
        ct.ThrowIfCancellationRequested(); // stopped meanwhile: nothing starts
        p.Start();
        ChildProcesses.Track(p);
        try { p.PriorityClass = Priority(LowPriority, Backend); } catch { }
        p.BeginOutputReadLine();
        p.BeginErrorReadLine();
        lock (_use) _server = p;
        // One client for every start: what holds it (a job's subtitle tools) still reaches the AI once it wakes on another port.
        var client = Client ??= new AiClient($"http://127.0.0.1:{_port}", _key) { Host = this };
        client.Url = $"http://127.0.0.1:{_port}";

        try
        {
            // A big model takes a while to load into graphics memory.
            var until = DateTime.UtcNow + limit;
            while (DateTime.UtcNow < until)
            {
                ct.ThrowIfCancellationRequested();
                if (stepsAside?.Invoke() == true) throw new OperationCanceledException("gave way to a file's tool");
                if (p.HasExited)
                {
                    string last;
                    lock (tail) last = string.Join(" | ", tail.TakeLast(4));
                    throw new InvalidOperationException("the AI stopped while loading: " + last);
                }
                if (await client.HealthyAsync(ct)) break;
                await Task.Delay(1000, ct);
            }
            if (!await client.HealthyAsync(ct)) throw new InvalidOperationException("the AI didn't start in time");
        }
        catch
        {
            // Stopped, gone or too slow: a half-loaded engine would hold its graphics memory all session (StopAsync may
            // have looked before it was started).
            try { p.Kill(entireProcessTree: true); } catch { }
            lock (_use) if (_server == p) _server = null;
            throw;
        }

        p.Exited += (_, _) =>
        {
            if (OnDemand)
            {
                // Asleep, as after a while without questions: the next one wakes it again (the idle watch put it to sleep: not this).
                bool crashed;
                lock (_use)
                {
                    crashed = _server == p && State == AiState.Ready;
                    if (crashed) (_server, State, Status, _squeezed) = (null, AiState.Asleep, Sleeping, false);
                }
                if (crashed)
                {
                    _log("AI: the engine stopped unexpectedly; it wakes again for the next question");
                    Changed?.Invoke();
                }
                return;
            }
            if (State != AiState.Ready || _cts is null || _cts.IsCancellationRequested) return;
            _log("AI: the engine stopped unexpectedly; restarting it");
            Set(AiState.Failed, "AI restarting…");
            // Its memory stays kept for it: encodes waiting for room would take it in the seconds before it loads again.
            var m = Model;
            Interlocked.Exchange(ref Tools.ReservedVramMib, m is null ? 0 : FootprintMib(m, Backend));
            _ = Task.Run(async () =>
            {
                try
                {
                    await Task.Delay(3000);
                    State = AiState.Off;
                    await (m is { Id: "test" } t ? StartAsync(testModel: (t.File, t.Mmproj)) : StartAsync(m?.Id));
                }
                finally { Interlocked.Exchange(ref Tools.ReservedVramMib, 0); }
            });
        };
    }

    static int FreePort()
    {
        var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        int port = ((IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        return port;
    }

    public async Task StopAsync()
    {
        _cts?.Cancel();
        Process? p;
        lock (_use) (p, _server, _launch, _window, _failedSetUps, _setUp) = (_server, null, null, _window + 1, 0, null);
        if (p is not null)
            try { if (!p.HasExited) { p.Kill(entireProcessTree: true); await p.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10)); } }
            catch { }
        Set(AiState.Off, "AI off");
    }

    public async ValueTask DisposeAsync() => await StopAsync();
}
