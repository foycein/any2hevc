using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Any2Hevc.Ai;

/// <summary>One message in a conversation with the model.</summary>
public sealed record ChatMessage(string Role, string Content, IReadOnlyList<byte[]>? Images = null, string? ToolCallId = null,
    JsonArray? ToolCalls = null);

/// <summary>A tool the model may call in a chat: name, what it does, and its JSON-schema parameters.</summary>
public sealed record ChatTool(string Name, string Description, JsonObject Parameters);

/// <summary>The model's reply: text, or tool calls to run before it answers.</summary>
public sealed record ChatReply(string Text, List<(string Id, string Name, JsonObject Args)> ToolCalls, JsonArray? RawToolCalls);

/// <summary>
/// Talks to the built-in model over its OpenAI-style API on this PC. Answers can be held to a JSON schema, so
/// the app always gets something it can act on; images go in as JPEG.
/// </summary>
public sealed class AiClient
{
    readonly HttpClient _http;
    volatile string _url;

    public AiClient(string url, string key)
    {
        _url = url.TrimEnd('/');
        _http = new HttpClient { Timeout = TimeSpan.FromMinutes(10) };
        _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", key);
    }

    /// <summary>The engine's address: it may change each time the AI wakes (a new port), for the same client.</summary>
    internal string Url { get => _url; set => _url = value.TrimEnd('/'); }

    /// <summary>The built-in AI behind this client, woken for each question while it sleeps (null: a server that's always up).</summary>
    internal AiHost? Host { get; init; }

    internal TimeSpan Timeout { get => _http.Timeout; set => _http.Timeout = value; } // tests

    public async Task<bool> HealthyAsync(CancellationToken ct)
    {
        try
        {
            using var r = await _http.GetAsync(_url + "/health", ct);
            return r.IsSuccessStatusCode;
        }
        catch (Exception) when (!ct.IsCancellationRequested) { return false; } // its own time limit too: not ready (yet)
    }

    static JsonObject Message(ChatMessage m)
    {
        var o = new JsonObject { ["role"] = m.Role };
        if (m.Images is { Count: > 0 })
        {
            var parts = new JsonArray { new JsonObject { ["type"] = "text", ["text"] = m.Content } };
            foreach (var img in m.Images)
            {
                var mime = img.Length > 4 && img[0] == 0x89 && img[1] == 0x50 ? "image/png" : "image/jpeg";
                parts.Add(new JsonObject { ["type"] = "image_url", ["image_url"] = new JsonObject { ["url"] = $"data:{mime};base64," + Convert.ToBase64String(img) } });
            }
            o["content"] = parts;
        }
        else o["content"] = m.Content;
        if (m.ToolCallId is not null) o["tool_call_id"] = m.ToolCallId;
        if (m.ToolCalls is not null) o["tool_calls"] = m.ToolCalls.DeepClone();
        return o;
    }

    /// <summary>A chat turn. <paramref name="schema"/> forces the reply to be JSON of that shape.</summary>
    public async Task<ChatReply> ChatAsync(IEnumerable<ChatMessage> messages, CancellationToken ct, JsonObject? schema = null,
        IReadOnlyList<ChatTool>? tools = null, int maxTokens = 1024, double temperature = 0.2, bool think = false)
    {
        var body = new JsonObject
        {
            ["messages"] = new JsonArray(messages.Select(m => (JsonNode)Message(m)).ToArray()),
            ["max_tokens"] = maxTokens,
            ["temperature"] = temperature,
            ["chat_template_kwargs"] = new JsonObject { ["enable_thinking"] = think },
        };
        if (schema is not null)
            body["response_format"] = new JsonObject
            {
                ["type"] = "json_schema",
                ["json_schema"] = new JsonObject { ["name"] = "answer", ["schema"] = schema.DeepClone() },
            };
        if (tools is { Count: > 0 })
            body["tools"] = new JsonArray(tools.Select(t => (JsonNode)new JsonObject
            {
                ["type"] = "function",
                ["function"] = new JsonObject { ["name"] = t.Name, ["description"] = t.Description, ["parameters"] = t.Parameters.DeepClone() },
            }).ToArray());

        if (PauseGate.Current is { } gate) await gate.WaitAsync(ct); // a paused job asks nothing; the chat has no gate
        using var content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
        HttpResponseMessage posted;
        // Its own time limit (twelve files can queue for the AI) is no answer, not a stop: a stop would restart the whole file.
        try { posted = await _http.PostAsync(_url + "/v1/chat/completions", content, ct); }
        catch (TaskCanceledException e) when (!ct.IsCancellationRequested) { throw new TimeoutException("The AI took too long to answer.", e); }
        using var resp = posted;
        var text = await resp.Content.ReadAsStringAsync(ct);
        if (!resp.IsSuccessStatusCode) throw new InvalidOperationException($"AI error {(int)resp.StatusCode}: {Trim(text)}");
        var msg = JsonNode.Parse(text)?["choices"]?[0]?["message"] ?? throw new InvalidOperationException("AI gave no answer");
        var calls = new List<(string, string, JsonObject)>();
        var raw = msg["tool_calls"] as JsonArray;
        if (raw is not null)
            foreach (var c in raw)
            {
                var f = c?["function"];
                if (f is null) continue;
                JsonObject args;
                try { args = JsonNode.Parse(f["arguments"]?.GetValue<string>() ?? "{}") as JsonObject ?? new JsonObject(); }
                catch (JsonException) { args = new JsonObject(); }
                calls.Add((c?["id"]?.GetValue<string>() ?? Guid.NewGuid().ToString("N"), f["name"]?.GetValue<string>() ?? "", args));
            }
        return new ChatReply(msg["content"]?.GetValue<string>() ?? "", calls, raw);
    }

    /// <summary>Asks for a JSON answer of <paramref name="schema"/>'s shape and parses it.</summary>
    public async Task<JsonObject> AskJsonAsync(string system, string user, JsonObject schema, CancellationToken ct,
        IReadOnlyList<byte[]>? images = null, int maxTokens = 600, bool think = false, double temperature = 0.2)
    {
        var reply = await ChatAsync(new[] { new ChatMessage("system", system), new ChatMessage("user", user, images) }, ct, schema,
            maxTokens: maxTokens, temperature: temperature, think: think);
        var t = reply.Text.Trim();
        // Some models wrap JSON in a code fence even when constrained.
        if (t.StartsWith("```")) t = t.Trim('`').Replace("json\n", "", StringComparison.OrdinalIgnoreCase).Trim();
        return JsonNode.Parse(t) as JsonObject ?? throw new InvalidOperationException("AI answer was not JSON");
    }

    static string Trim(string s) => s.Length > 300 ? s[..300] + "…" : s;

    // ---------- small schema helpers ----------

    public static JsonObject Obj(params (string Name, JsonObject Schema)[] props)
    {
        var p = new JsonObject();
        foreach (var (n, s) in props) p[n] = s;
        return new JsonObject
        {
            ["type"] = "object",
            ["properties"] = p,
            ["required"] = new JsonArray(props.Select(x => (JsonNode)x.Name).ToArray()),
            ["additionalProperties"] = false,
        };
    }

    public static JsonObject Enum(params string[] values) =>
        new() { ["type"] = "string", ["enum"] = new JsonArray(values.Select(v => (JsonNode)v).ToArray()) };

    public static JsonObject Str() => new() { ["type"] = "string" };
    public static JsonObject Bool() => new() { ["type"] = "boolean" };
    public static JsonObject Num(double min, double max) => new() { ["type"] = "number", ["minimum"] = min, ["maximum"] = max };
    /// <summary>An array of at least <paramref name="min"/> items: without a minimum the model may answer with none.</summary>
    public static JsonObject Arr(JsonObject item, int max, int min = 0) =>
        new() { ["type"] = "array", ["items"] = item, ["minItems"] = min, ["maxItems"] = max };
}
