using System.Text.Json.Nodes;

namespace Any2Hevc.Ai;

/// <summary>What a video is, from a few frames, and how to encode it best.</summary>
/// <param name="Kind">animation, live_action, grainy_film, sports, screen_recording or old_video.</param>
/// <param name="Grain">none, light or heavy.</param>
public sealed record ContentTune(string Kind, string Grain, bool Dark, string Summary);

/// <summary>The AI's look at the finished file next to the original.</summary>
public sealed record VisualVerdict(bool Damaged, string Severity, string Problem);

/// <summary>What to change after a failed job: one of the safe fixes, or none.</summary>
public sealed record FailureFix(bool Retry, string Fix, string Explanation);

/// <summary>The AI's help with decisions; every call is best-effort and may return null (then the rules decide alone).</summary>
public interface IAdvisor
{
    /// <summary>Awake: answers now. Only what can do without its answer (a look, advice) asks only then.</summary>
    bool Ready { get; }
    /// <summary>Answers, waking first if it sleeps (the app's AI loads on demand): what needs its answer asks then.</summary>
    bool Available => Ready;
    Task<ContentTune?> TuneAsync(IReadOnlyList<byte[]> frames, MediaInfo m, CancellationToken ct);
    Task<VisualVerdict?> VisualCheckAsync(IReadOnlyList<byte[]> pairs, CancellationToken ct);
    /// <summary>The look at a file it saw major damage in before: wakes it if it sleeps (no look, no swap).</summary>
    Task<VisualVerdict?> LookAgainAsync(IReadOnlyList<byte[]> pairs, CancellationToken ct) => VisualCheckAsync(pairs, ct);
    Task<FailureFix?> AdviseAsync(string error, MediaInfo m, string file, string logTail, CancellationToken ct);
    /// <param name="audioTracks">One line per audio track, in file order (language, codec, channels, flags, title).</param>
    Task<(string Language, double Confidence)?> GuessOriginalLanguageAsync(string file, IEnumerable<string> audioTracks, CancellationToken ct);
}

/// <summary>The built-in model as the engine's <see cref="IAdvisor"/>. Answers are JSON held to a schema.</summary>
public sealed class Advisor : IAdvisor
{
    readonly AiHost _host;
    readonly Action<string> _log;

    public Advisor(AiHost host, Action<string> log)
    {
        _host = host;
        _log = log;
    }

    public bool Ready => _host.State == AiState.Ready && _host.Client is not null;
    public bool Available => _host.CanWake && _host.Client is not null;

    /// <summary>The fixes a failure may get. Nothing here weakens the checks that protect originals.</summary>
    public static readonly string[] Fixes = { "none", "cpu_decode", "no_crop", "no_fake4k", "x265" };

    /// <summary>How long one answer may take, counted from when it's asked.</summary>
    internal TimeSpan AnswerLimit { get; init; } = TimeSpan.FromMinutes(2); // tests

    /// <param name="wake">Wakes a sleeping AI for it (else, asleep, no answer): only what needs the answer.</param>
    async Task<JsonObject?> Ask(string system, string user, JsonObject schema, CancellationToken ct, IReadOnlyList<byte[]>? images = null,
        int maxTokens = 400, bool wake = false)
    {
        if (!(wake ? Available : Ready)) return null;
        try
        {
            return await AiHost.AskAsync(_host.Client, async () =>
            {
                // The time limit is for the answer, not for the wait while other files' questions use every slot.
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                cts.CancelAfter(AnswerLimit);
                return await (_host.Client ?? throw new InvalidOperationException("the AI stopped")).AskJsonAsync(system, user, schema, cts.Token, images, maxTokens);
            }, ct, wake);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            _log("  AI: no answer (" + ex.Message + ")");
            return null;
        }
    }

    const string Expert = "You are the video expert inside a home media library converter. Be precise and conservative.";

    public async Task<ContentTune?> TuneAsync(IReadOnlyList<byte[]> frames, MediaInfo m, CancellationToken ct)
    {
        var schema = AiClient.Obj(
            ("kind", AiClient.Enum("animation", "live_action", "grainy_film", "sports", "screen_recording", "old_video")),
            ("grain", AiClient.Enum("none", "light", "heavy")),
            ("dark", AiClient.Bool()),
            ("summary", AiClient.Str()));
        var a = await Ask(Expert,
            $"These are {frames.Count} frames from one video ({m.Resolution}, {m.VideoCodec}). Classify it for encoding. " +
            "kind: animation (cartoons, anime, CGI cartoons), live_action (normal film/TV), grainy_film (visible film grain or heavy noise), " +
            "sports (fast motion, crowds), screen_recording, old_video (low-quality old TV/VHS/DVD). " +
            "grain: how much grain or noise you see. dark: true if most frames are dark night or low-light scenes. " +
            "summary: at most 8 words, e.g. \"Anime with clean lines\".", schema, ct, frames);
        if (a is null) return null;
        return new ContentTune(a["kind"]?.GetValue<string>() ?? "live_action", a["grain"]?.GetValue<string>() ?? "none",
            a["dark"]?.GetValue<bool>() ?? false, a["summary"]?.GetValue<string>() ?? "");
    }

    public Task<VisualVerdict?> VisualCheckAsync(IReadOnlyList<byte[]> pairs, CancellationToken ct) => LookAsync(pairs, ct, wake: false);
    public Task<VisualVerdict?> LookAgainAsync(IReadOnlyList<byte[]> pairs, CancellationToken ct) => LookAsync(pairs, ct, wake: true);

    async Task<VisualVerdict?> LookAsync(IReadOnlyList<byte[]> pairs, CancellationToken ct, bool wake)
    {
        var schema = AiClient.Obj(
            ("damaged", AiClient.Bool()),
            ("severity", AiClient.Enum("none", "minor", "major")),
            ("problem", AiClient.Str()));
        var a = await Ask(Expert,
            "Each image shows the ORIGINAL frame on the left and the RE-ENCODED frame on the right, at the same moment. " +
            "Is the right side visibly damaged compared to the left? Damage means: blocks, smeared faces, green/grey/pink patches, " +
            "a frozen or wrong picture, missing parts, broken colours, heavy banding that the left doesn't have. " +
            "Slight softness or tiny differences are NOT damage (severity none). major = anyone would notice on a TV. " +
            "problem: one short sentence, empty if none.", schema, ct, pairs, wake: wake);
        if (a is null) return null;
        return new VisualVerdict(a["damaged"]?.GetValue<bool>() ?? false, a["severity"]?.GetValue<string>() ?? "none", a["problem"]?.GetValue<string>() ?? "");
    }

    public async Task<FailureFix?> AdviseAsync(string error, MediaInfo m, string file, string logTail, CancellationToken ct)
    {
        var schema = AiClient.Obj(
            ("retry", AiClient.Bool()),
            ("fix", AiClient.Enum(Fixes)),
            ("explanation", AiClient.Str()));
        var info = $"File: {file}\nVideo: {m.VideoCodec} {m.VideoProfile} {m.Resolution} {m.PixFmt} {(m.IsHdr ? "HDR" : "SDR")}{(m.Interlaced ? " interlaced" : "")}\n" +
                   $"Audio: {string.Join(", ", m.Audio.Select(x => $"{x.Codec} {x.Channels}ch {x.Language}"))}\n" +
                   $"Subtitles: {string.Join(", ", m.Subtitles.Select(x => $"{x.Codec} {x.Language}"))}\n";
        var a = await Ask(Expert,
            "A conversion failed. Pick ONE safe fix to retry with, or none if retrying can't help (e.g. the source file itself is broken, " +
            "the disk is full, or a file with the same name already exists).\n" +
            "Fixes: cpu_decode (graphics-card decoding failed or produced errors), no_crop (black-bar cropping caused a size/aspect problem), " +
            "no_fake4k (the 1080p downscale caused trouble), x265 (the graphics card encoder failed or can't handle this format).\n" +
            "explanation: one plain sentence for a non-technical person.\n\n" +
            $"Error: {error}\n\n{info}\nLast log lines:\n{logTail}", schema, ct, maxTokens: 300);
        if (a is null) return null;
        var fix = a["fix"]?.GetValue<string>() ?? "none";
        return new FailureFix((a["retry"]?.GetValue<bool>() ?? false) && fix != "none" && Fixes.Contains(fix), fix, a["explanation"]?.GetValue<string>() ?? "");
    }

    public async Task<(string Language, double Confidence)?> GuessOriginalLanguageAsync(string file, IEnumerable<string> audioTracks, CancellationToken ct)
    {
        var schema = AiClient.Obj(
            ("title", AiClient.Str()),
            ("original_language", AiClient.Str()),
            ("confidence", AiClient.Num(0, 1)));
        var a = await Ask(Expert,
            "Work out which movie, series or anime this file is, and the language it was ORIGINALLY made in (not a dub). " +
            "If you know the title, go by what you know. If you don't, go by its audio tracks: releases usually put the original first or " +
            "as default, often in the best quality, and label dubs; but anime and other foreign titles often come with the English dub first, " +
            "and French or Italian 'MULTi'/'VF' releases put their own dub first. " +
            "Answer with an ISO 639-2 code like eng, jpn, kor, fre, spa, hin. confidence: 0 to 1; 0.8 or more only if you know the title " +
            "or the tracks leave no real doubt.\n" +
            $"Path: {file}\nAudio tracks, in file order:\n{string.Join("\n", audioTracks)}", schema, ct, maxTokens: 200, wake: true); // dubs go on it
        if (a is null) return null;
        var lang = Languages.Normalize(a["original_language"]?.GetValue<string>());
        double conf = a["confidence"]?.GetValue<double>() ?? 0;
        return lang == Languages.Undetermined ? null : (lang, conf);
    }
}
