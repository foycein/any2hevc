using Any2Hevc.Ai;
using Any2Hevc.Subs;
using Xunit;

namespace Any2Hevc.Tests;

/// <summary>Speech's fixes: voice detection's start time, and a sweep's speech-to-text kept out of a new file's way.</summary>
[Collection("ffmpeg")] // the room kept for the AI (Tools.ReservedVramMib) is the whole process's
public class SpeechFixTests
{
    public SpeechFixTests() => TestEnv.Init();

    // A tool of the whisper release, from a few lines of C#, unpacked whole (its mark) where Speech looks for it.
    static void Release(string dir, string variant, string exe, string code)
    {
        var built = AiServerFixTests.StandIn(dir, Path.GetFileNameWithoutExtension(exe), code);
        var release = Path.Combine(dir, "speech", $"{Speech.Tag}-{variant}");
        Directory.CreateDirectory(Path.Combine(release, "Release"));
        File.Copy(built, Path.Combine(release, "Release", exe));
        File.WriteAllText(Path.Combine(release, ".complete"), Speech.Tag);
    }

    [AiServerFixTests.WindowsFact]
    public async Task VoiceDetection_WhoseStartTimeCantBeRead_IsNull_AndNothingKept()
    {
        var dir = TestEnv.NewDir("speech-vad-start");
        Release(dir, "cpu", "whisper-vad-speech-segments.exe", """
            class P {
                static void Main() { System.Console.WriteLine("Speech segment 0: start = 150.00, end = 420.00"); }
            }
            """);
        // A transport stream starting at 10 s or so, as broadcasts do.
        var video = Path.Combine(dir, "late.ts");
        MediaBuilder.Run(new[] { "-y", "-f", "lavfi", "-i", "testsrc2=size=160x120:rate=25:duration=12", "-f", "lavfi", "-i", "sine=frequency=700:duration=12",
            "-c:v", "libx264", "-preset", "ultrafast", "-c:a", "aac", "-output_ts_offset", "10", video });
        var p = await Tools.RunAsync(Tools.FFprobe!, new[] { "-v", "error", "-show_entries", "format=start_time", "-of", "default=nw=1:nk=1", video }, default);
        double start = double.Parse(p.StdOut.Trim(), System.Globalization.CultureInfo.InvariantCulture);
        Assert.InRange(start, 9.9, 12);

        var log = new List<string>();
        var speech = new Speech(dir, new AiHost(dir, log.Add), log.Add) { Fetch = (_, _, _, _, _) => Task.CompletedTask };
        var work = Path.Combine(dir, "work");
        await Speech.WavAsync(video, 1, work, default); // made while the file could be read
        // Another program holds the file now: the probe can't open it.
        using (new FileStream(video, FileMode.Open, FileAccess.Read, FileShare.None))
            Assert.Null(await speech.DetectAsync(video, 1, work, default));
        Assert.Contains(log, l => l.Contains("couldn't read the file's start time"));
        Assert.False(File.Exists(Path.Combine(work, "speech-1.vad.json")));

        // Once it can be read: on the subtitles' timeline, not a map 10 s early kept from the failed try.
        var map = await speech.DetectAsync(video, 1, work, default);
        Assert.Equal(1.5 + start, map!.Speech[0].Start, 6);

        // A file with no start time ("N/A", as a WAV has) is at 0.
        var wav = Path.Combine(dir, "tone.wav");
        MediaBuilder.Run(new[] { "-y", "-f", "lavfi", "-i", "sine=frequency=700:duration=2", wav });
        Assert.Equal(1.5, (await speech.DetectAsync(wav, 0, Path.Combine(dir, "work-wav"), default))!.Speech[0].Start, 6);
    }

    static readonly AsyncLocal<bool> NewFile = new(); // the new file's call, as the stand-in card sees it

    // Under his conversions' full CPU a tool can take a minute to start: a step that starts one gets minutes, and the step
    // that tells the fix from the fault starts none (its own, shorter limit is all the fault costs).
    static async Task Within(Task t, TimeSpan limit, string what) =>
        Assert.True(await Task.WhenAny(t, Task.Delay(limit)) == t, $"{what}: not within {limit.TotalMinutes:0} min");

    [AiServerFixTests.WindowsFact]
    public async Task ASweepWaitingForSpareRoom_DoesNotHoldSpeechToTextFromANewFile()
    {
        var dir = TestEnv.NewDir("speech-sweep-room");
        // whisper: one line, in the file it's told to write.
        Release(dir, "cuda", "whisper-cli.exe", """
            class P {
                static void Main(string[] a) {
                    System.IO.File.WriteAllText(a[System.Array.IndexOf(a, "-of") + 1] + ".srt", "1\n00:00:00,500 --> 00:00:01,500\nHeard.\n\n");
                }
            }
            """);
        var clip = Path.Combine(dir, "tone.mka");
        MediaBuilder.Run(new[] { "-y", "-f", "lavfi", "-i", "sine=frequency=700:duration=2", "-c:a", "flac", clip });
        // Their WAVs made first: from here to the new file's look at the card, no tool starts.
        string sweepWork = Path.Combine(dir, "sweep"), newWork = Path.Combine(dir, "new");
        await Speech.WavAsync(clip, 0, sweepWork, default);
        await Speech.WavAsync(clip, 0, newWork, default);

        // 1,000 MiB free: never spare room for whisper's 2,700 and the headroom, while a new file's turn goes anyway with
        // nothing of ours on the card.
        long free = 1000;
        TaskCompletionSource looked = new(TaskCreationOptions.RunContinuationsAsynchronously), reached = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var card = new VramGate(_ => { (NewFile.Value ? reached : looked).TrySetResult(); return Task.FromResult<long?>(Interlocked.Read(ref free)); })
            { Poll = TimeSpan.FromMilliseconds(50), Settle = TimeSpan.FromMilliseconds(100) };
        var log = new List<string>();
        // The stand-in at the test's own priority: below his conversions' it could wait minutes for the CPU.
        var speech = new Speech(dir, new AiHost(dir, log.Add) { Gate = card, LowPriority = false }, log.Add) { Fetch = (_, _, _, _, _) => Task.CompletedTask };
        using var cts = new CancellationTokenSource();
        try
        {
            var sweep = Task.Run(() => { VramGate.SpareOnly = true; return speech.TranscribeAsync(clip, 0, "eng", sweepWork, nvidia: true, cts.Token); });
            await Within(looked.Task, TimeSpan.FromMinutes(2), "the sweep's look for spare room on the card");

            var fresh = Task.Run(() => { NewFile.Value = true; return speech.TranscribeAsync(clip, 0, "eng", newWork, nvidia: true, default); });
            // Its turn on the card comes while the sweep still waits there, not after it.
            await Within(reached.Task, TimeSpan.FromMinutes(2), "the new file's look at the card (behind the sweep's wait?)");
            Assert.False(sweep.IsCompleted);
            await Within(fresh, TimeSpan.FromMinutes(5), "the new file's transcript");
            Assert.Single((await fresh)!.Value.Doc.Events);
            Assert.False(sweep.IsCompleted);

            // Spare room: the sweep's goes too.
            Interlocked.Exchange(ref free, 30_000);
            await Within(sweep, TimeSpan.FromMinutes(5), "the sweep's transcript once the room is spare");
            Assert.Single((await sweep)!.Value.Doc.Events);
        }
        finally { cts.Cancel(); }
    }
}
