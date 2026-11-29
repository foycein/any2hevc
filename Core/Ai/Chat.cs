using System.Text;
using System.Text.Json.Nodes;

namespace Any2Hevc.Ai;

/// <summary>
/// The chat behind the chat button: answers questions about the library and carries out simple requests (pause,
/// start, skip, queue again, watch mode) through a few tools on the engine. Replies in the language it's written to.
/// Nothing it can do deletes files.
/// </summary>
public sealed class ChatSession
{
    readonly Engine _engine;
    readonly Func<AiClient?> _client;
    readonly List<ChatMessage> _history = new();
    /// <summary>Asks the user to confirm an action that changes many files (count, what); true = go ahead.</summary>
    public Func<string, Task<bool>>? Confirm { get; set; }

    public ChatSession(Engine engine, Func<AiClient?> client)
    {
        _engine = engine;
        _client = client;
    }

    const string SystemPrompt =
        "You are the assistant built into any2hevc, an app that converts a home video library to small, clean HEVC files " +
        "(original-language audio only, English and Arabic subtitles). The user is not technical: answer in short, plain sentences, " +
        "in the same language the user writes in (English or Arabic). Plain text only: the chat window shows no markdown, so no ** or #. " +
        "Use the tools to look things up or act; never invent numbers " +
        "or file names. You cannot delete files. If asked for something you can't do, say so and say what you can do.";

    static readonly IReadOnlyList<ChatTool> ToolList = new[]
    {
        new ChatTool("overview", "Current status and totals: files, waiting, converted, space saved, what's being converted now, problems.",
            AiClient.Obj()),
        new ChatTool("find_files", "Find library files whose path contains the given words (case-insensitive). Returns up to 25 with size, state and status.",
            AiClient.Obj(("query", AiClient.Str()), ("state", AiClient.Enum("any", "waiting", "done", "failed", "skipped")))),
        new ChatTool("biggest_files", "The biggest files still waiting (or all), largest first.",
            AiClient.Obj(("count", AiClient.Num(1, 50)), ("waiting_only", AiClient.Bool()))),
        new ChatTool("problem_files", "Problem files: two copies of the same movie/episode, very low quality or SD-only sources, files still missing subtitles, unknown original language. Report only; nothing is changed.",
            AiClient.Obj(("kind", AiClient.Enum("all", "duplicate", "low-quality", "sd", "missing-subtitles", "unknown-language")))),
        new ChatTool("skip_files", "Never convert the files whose path contains the words (e.g. a show name).", AiClient.Obj(("query", AiClient.Str()))),
        new ChatTool("queue_again", "Queue again the failed or skipped files whose path contains the words.", AiClient.Obj(("query", AiClient.Str()))),
        new ChatTool("pause", "Pause converting at once: the files being converted wait where they are until resumed.", AiClient.Obj()),
        new ChatTool("start", "Start converting, or resume after a pause.", AiClient.Obj()),
        new ChatTool("watch", "Turn watching for new files on or off.", AiClient.Obj(("on", AiClient.Bool()))),
    };

    public IReadOnlyList<ChatMessage> History => _history;

    /// <summary>One user message in, the assistant's reply out (after any tool calls).</summary>
    /// <param name="waking">Told when the AI sleeps and is woken first (that waits for room on the graphics card).</param>
    public async Task<string> SendAsync(string text, CancellationToken ct, Action<string>? waking = null)
    {
        var client = _client() ?? throw new InvalidOperationException("The AI isn't ready yet.");
        PauseGate.Current = null; // the chat answers while the jobs are paused
        if (client.Host is { State: not AiState.Ready })
            waking?.Invoke("Waking up… The files are using the graphics card's memory: I'll answer as soon as there's room for me " +
                           "(new files wait meanwhile), or at once if you pause converting.");
        using var awake = client.Host is { } host
            ? await host.UseAsync(wake: true, ct, chat: true) ?? // failed: why, and its next try
              throw new InvalidOperationException(host.State == AiState.Failed ? host.Status : "The AI isn't available right now.")
            : null;
        _history.Add(new ChatMessage("user", text));
        for (int round = 0; round < 5; round++)
        {
            var messages = new List<ChatMessage> { new("system", SystemPrompt) };
            messages.AddRange(_history.TakeLast(24));
            var reply = await AskAsync(client, messages, ct);
            if (reply.ToolCalls.Count == 0)
            {
                var answer = reply.Text.Trim();
                _history.Add(new ChatMessage("assistant", answer));
                return answer;
            }
            _history.Add(new ChatMessage("assistant", reply.Text, ToolCalls: reply.RawToolCalls));
            foreach (var (id, name, args) in reply.ToolCalls)
                _history.Add(new ChatMessage("tool", await RunToolAsync(name, args), ToolCallId: id));
        }
        const string gaveUp = "Sorry, I couldn't finish that. Try asking in a simpler way.";
        _history.Add(new ChatMessage("assistant", gaveUp));
        return gaveUp;
    }

    /// <summary>When the jobs' questions fill the slots' shared memory, llama.cpp stops the chat's too: asked again a moment later.</summary>
    internal static async Task<ChatReply> AskAsync(AiClient client, List<ChatMessage> messages, CancellationToken ct)
    {
        for (int attempt = 1; ; attempt++)
            try { return await client.ChatAsync(messages, ct, tools: ToolList, maxTokens: 900, temperature: 0.3); }
            catch (Exception ex) when (attempt < 3 && AiHost.PoolFull(ex)) { await Task.Delay(TimeSpan.FromSeconds(attempt), ct); }
    }

    IEnumerable<Job> Matching(string? query) =>
        string.IsNullOrWhiteSpace(query) ? Enumerable.Empty<Job>() :
        _engine.Jobs.Where(j => query.Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .All(w => j.Path.Contains(w, StringComparison.OrdinalIgnoreCase)));

    /// <summary>Tool arguments as the model sent them: numbers or booleans, maybe as strings.</summary>
    static double? Number(JsonNode? n)
    {
        if (n is not JsonValue v) return null;
        if (v.TryGetValue(out double d)) return d;
        if (v.TryGetValue(out int i)) return i;
        if (v.TryGetValue(out long l)) return l;
        return v.TryGetValue(out string? s) && double.TryParse(s, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out d) ? d : null;
    }

    static bool? Flag(JsonNode? n)
    {
        if (n is not JsonValue v) return null;
        if (v.TryGetValue(out bool b)) return b;
        return v.TryGetValue(out string? s) && bool.TryParse(s, out b) ? b : null;
    }

    static string? Text(JsonNode? n) => n is JsonValue v && v.TryGetValue(out string? s) ? s : n?.ToString();

    static string Line(Job j) =>
        $"{Path.GetFileName(j.Path)} | {Tools.Size(j.Media?.Size ?? 0)}{(j.NewSize is { } n ? " -> " + Tools.Size(n) : "")} | {j.State} | {j.Status}";

    internal async Task<string> RunToolAsync(string name, JsonObject args)
    {
        try
        {
            switch (name)
            {
                case "overview":
                {
                    var t = _engine.GetTotals();
                    var sb = new StringBuilder();
                    sb.AppendLine($"files: {t.Files}, waiting: {t.Pending} ({Tools.Size(t.PendingBytes)}), converted so far: {t.Done}, saved: {Tools.Size(t.Saved)}");
                    if (t.TimeLeft is { } left) sb.AppendLine($"time left: about {left.TotalHours:0} hours");
                    sb.AppendLine($"running: {_engine.Running}, watching for new files: {_engine.Settings.WatchMode}, paused: {_engine.Paused}, " +
                                  // as the dashboard: without watch mode no arrival is noticed (a revert or a stop holds it then too)
                                  $"stopped until a new file arrives: {_engine.AutoRunHeld && !_engine.Running && _engine.Settings.WatchMode}");
                    foreach (var j in _engine.Jobs.Where(j => j.State == JobState.Working)) sb.AppendLine("converting now: " + Line(j));
                    var failed = _engine.Jobs.Where(j => j.State == JobState.Failed).Take(10).ToList();
                    if (failed.Count > 0) sb.AppendLine("problems:\n" + string.Join("\n", failed.Select(Line)));
                    foreach (var a in _engine.NeedsYou) sb.AppendLine("needs the user: " + a.Text);
                    return sb.ToString();
                }
                case "find_files":
                {
                    var state = Text(args["state"]) ?? "any";
                    var hits = Matching(Text(args["query"])).Where(j => state switch
                    {
                        "waiting" => j.State is JobState.Pending or JobState.Working,
                        "done" => j.State == JobState.Done,
                        "failed" => j.State == JobState.Failed,
                        "skipped" => j.State == JobState.Skipped,
                        _ => true,
                    }).ToList();
                    return hits.Count == 0 ? "no matching files" : $"{hits.Count} match(es):\n" + string.Join("\n", hits.Take(25).Select(Line));
                }
                case "biggest_files":
                {
                    int count = (int)(Number(args["count"]) ?? 10);
                    bool waiting = Flag(args["waiting_only"]) ?? true;
                    var list = _engine.Jobs.Where(j => !waiting || j.State == JobState.Pending).OrderByDescending(j => j.Media?.Size ?? 0).Take(Math.Clamp(count, 1, 50));
                    return string.Join("\n", list.Select(Line));
                }
                case "problem_files":
                {
                    var kind = Text(args["kind"]) ?? "all";
                    var found = Problems.Find(_engine.Jobs, _engine.History).Where(p => kind == "all" || p.Kind == kind).ToList();
                    if (found.Count == 0) return "no problems of that kind";
                    // The names too, so the AI can say which files (the texts only count most kinds).
                    return $"{found.Count} problem(s):\n" + string.Join("\n", found.Take(30).Select(p => $"[{p.Kind}] {p.Text}" +
                               (p.Kind == Problems.Duplicate ? "" : ": " + string.Join(", ", p.Paths.Take(15).Select(Path.GetFileName)) +
                                                                    (p.Paths.Count > 15 ? $" and {p.Paths.Count - 15} more" : "")))) +
                           (found.Count > 30 ? $"\n…and {found.Count - 30} more" : "");
                }
                case "skip_files":
                {
                    var hits = Matching(Text(args["query"])).Where(j => j.State is JobState.Pending or JobState.Failed).ToList();
                    if (hits.Count == 0) return "no waiting files match";
                    if (hits.Count > 3 && Confirm is not null && !await Confirm($"Skip {hits.Count} files (never convert them)?"))
                        return "the user said no";
                    _engine.Skip(hits);
                    return $"skipped {hits.Count} file(s)";
                }
                case "queue_again":
                {
                    var hits = Matching(Text(args["query"])).Where(j => j.State is JobState.Failed or JobState.Skipped).ToList();
                    _engine.Retry(hits);
                    return hits.Count == 0 ? "no failed or skipped files match" : $"queued {hits.Count} file(s) again";
                }
                case "pause":
                    _engine.Pause();
                    return _engine.Paused ? "paused: the files being converted wait where they are until resumed" : "nothing was running";
                case "start":
                    _engine.CarryOn(); // an earlier stop is called off
                    if (_engine.Paused)
                    {
                        _engine.Resume();
                        return "resumed";
                    }
                    if (_engine.Scanning) return "the library is being read: converting starts by itself when that's done"; // CarryOn
                    if (!_engine.ScannedOnce) await _engine.ScanAsync();
                    int begun = _engine.QueuesBegun;
                    _ = _engine.RunAsync();
                    // Its encoder's test comes first (seconds): answered once that's decided, not past 10 s (a hung driver takes 2 min).
                    for (int i = 0; i < 40 && _engine.Running && _engine.ActiveEncoder is null; i++) await Task.Delay(250);
                    // Every file set aside at once (a folder it can't change, a drive away) can end the queue between two looks.
                    return _engine.Running ? "started"
                         : _engine.QueuesBegun != begun ? "started, and already ended: " + _engine.Status
                         : "not started: " + _engine.Status;
                case "watch":
                    await _engine.SetWatchingAsync(Flag(args["on"]) ?? true);
                    return _engine.Settings.WatchMode ? "watch mode on" : "watch mode off";
                default:
                    return "unknown tool";
            }
        }
        catch (Exception ex)
        {
            return "tool error: " + ex.Message;
        }
    }
}
