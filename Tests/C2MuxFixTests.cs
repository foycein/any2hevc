using Any2Hevc.Subs;
using Xunit;
using Xunit.Abstractions;

namespace Any2Hevc.Tests;

/// <summary>
/// Official Arabic pictures moved as a whole (early or late against the speech) have a reader of their own. Beside copied
/// tracks or fonts with no made file, those stayed with the picture's reader and held the moved one back: the pictures were
/// written long after their time, and the check refused the file. Generated clips only.
/// </summary>
[Collection("ffmpeg")]
public class C2MuxFixTests
{
    readonly ITestOutputHelper _out;
    public C2MuxFixTests(ITestOutputHelper o) { _out = o; TestEnv.Init(); }

    /// <summary>A styled English, a line every 7 s.</summary>
    static readonly string StyledEnglish = "[Script Info]\nScriptType: v4.00+\nPlayResX: 320\nPlayResY: 240\n\n[V4+ Styles]\n" +
        "Format: Name, Fontname, Fontsize, PrimaryColour, SecondaryColour, OutlineColour, BackColour, Bold, Italic, Underline, StrikeOut, ScaleX, ScaleY, Spacing, Angle, BorderStyle, Outline, Shadow, Alignment, MarginL, MarginR, MarginV, Encoding\n" +
        "Style: Default,Open Sans,20,&H00FFFFFF,&H000000FF,&H00000000,&H00000000,0,0,0,0,100,100,0,0,1,2,0,2,10,10,10,1\n\n" +
        "[Events]\nFormat: Layer, Start, End, Style, Name, MarginL, MarginR, MarginV, Effect, Text\n" +
        string.Concat(Enumerable.Range(0, 8).Select(i => $"Dialogue: 0,0:00:{1 + 7 * i:00}.50,0:00:{2 + 7 * i:00}.30,Default,,0,0,0,,Line {i + 1}\n"));

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MovedPictures_BesideCopiedTracks_WithNoMadeFile_AreWrittenOnTime(bool styled)
    {
        // Beside a kept forced English whose one sign comes at 45 s, the picture's reader read on to it while the moved
        // pictures waited (33 s late); beside a kept styled English and its font (no packets), they went to the file's end.
        var dir = TestEnv.NewDir("moved-on-time");
        // A keyframe a second, for the index to tell; one thread (beside a busy CPU, x265's own pool took minutes for this).
        var plain = new MediaBuilder(dir).Seconds(60).Video("testsrc2=s=192x108:r=5", "libx265", "-pix_fmt", "yuv420p10le", "-preset", "ultrafast",
            "-x265-params", "log-level=error:keyint=5:pools=1:frame-threads=1").Audio("aac", 2, "eng").Build("plain.mkv");
        var eng = Path.Combine(dir, styled ? "eng.ass" : "eng.srt");
        File.WriteAllText(eng, styled ? StyledEnglish : "1\n00:00:45,500 --> 00:00:46,300\nA sign\n\n");
        var sup = Path.Combine(dir, "ar.sup");
        File.WriteAllBytes(sup, PgsWriter.Write(1920, 1080, Enumerable.Range(0, 20).Select(i => (1.0 + 2 * i, 2.0 + 2 * i, 900, 950, 24, 8)).ToArray()));
        var font = Path.Combine(dir, "font.ttf");
        File.WriteAllBytes(font, new byte[1024]);
        var src = Path.Combine(dir, "lib", "Source.mkv");
        Directory.CreateDirectory(Path.GetDirectoryName(src)!);
        // Each track from a reader of its own, so the original's own blocks are in place: late, its tracks would get readers
        // of their own anyway, and this would prove nothing.
        var mux = new List<string> { "-y", "-copyts", "-i", plain, "-i", eng, "-i", sup, "-map", "0", "-map", "1", "-map", "2", "-c", "copy",
            "-metadata:s:s:0", "language=eng", "-metadata:s:s:1", "language=ara" };
        mux.AddRange(styled ? new[] { "-attach", font, "-metadata:s:t:0", "mimetype=application/x-truetype-font" } : new[] { "-disposition:s:0", "forced" });
        mux.Add(src);
        MediaBuilder.Run(mux);
        Assert.True(MkvLayout.SubtitlesBehind(src) <= MkvLayout.MaxBehind);

        var s = TestEnv.FastSettings(Path.Combine(dir, "lib"));
        var job = new Job { Path = src, Root = s.Folders[0], Media = await MediaInfo.ProbeAsync(src, default), OriginalLanguage = "eng", KeepVideo = true };
        job.Plan = TrackPlanner.Plan(job.Media, "eng", s.Rules);
        Assert.Equal(styled ? 1 : 0, job.Plan.Attachments.Count);
        // The English copied as it is, the pictures moved half a second later, nothing made (an Arabic translation not trusted).
        job.Subs = job.Plan.Subtitles.Select(p => SubOut.From(p) with { Offset = p.Language == "ara" ? 0.5 : 0 }).ToList();
        Assert.Equal(new[] { "eng", "ara" }, job.Subs.Select(x => x.Language));
        var output = Path.Combine(dir, "out.mkv");
        MediaBuilder.Run(new[] { "-y" }.Concat(new Transcoder(s, EncoderKind.X265, _ => { }, (_, _) => { }).EncodeArgs(job, 24, false, output, false).Skip(5)));
        double late = await VerifierTests.LatestBlockAsync(output);
        Assert.True(late < 1, $"a subtitle block is written {late:0} s after its time");
        // The check that refused it, which also holds the pictures to their new times and the English to its own.
        await new Verifier(s, EncoderKind.X265, _out.WriteLine, (_, _) => { }).VerifyAsync(job, output, null, 192, 108, default, remuxOnly: true);
    }

    [Fact]
    public void EncodeArgs_EveryMixOfTracks_HasItsReaders()
    {
        var dir = TestEnv.NewDir("moved-readers");
        var made = Path.Combine(dir, "made.srt");
        File.WriteAllText(made, "1\n00:00:01,000 --> 00:00:02,000\nعربي\n");
        var m = new MediaInfo
        {
            VideoIndex = 0, Width = 320, Height = 240, Duration = 6, Size = 1000, Format = "matroska,webm",
            Audio = new() { new AudioTrack { Index = 1, Codec = "aac", Language = "eng", Channels = 2 } },
            Subtitles = new() { new SubtitleTrack { Index = 2, Codec = "subrip", Language = "eng" }, new SubtitleTrack { Index = 3, Codec = "hdmv_pgs_subtitle", Language = "ara" } },
        };
        var eng = new SubOut(2, null, "eng", SubtitleRole.Full, true, "English", false, false);
        var mine = new SubOut(null, made, "ara", SubtitleRole.Full, false, "Arabic (AI)", false, false);
        var pics = new SubOut(3, null, "ara", SubtitleRole.Full, false, "Arabic", false, false);
        var moved = pics with { Offset = 1.5 };
        // The readers (with the move each is given) and the maps: picture, sound, subtitles, then the font (stream 4).
        var mixes = new (string Name, SubOut[] Subs, bool Font, string Inputs, string Maps)[]
        {
            ("kept", new[] { eng, pics }, false, "a.mkv", "0:0 0:1 0:2 0:3"),
            ("kept, font", new[] { eng }, true, "a.mkv", "0:0 0:1 0:2 0:4"),
            ("made", new[] { mine }, false, "a.mkv made.srt", "0:0 0:1 1:0"),
            ("made, kept", new[] { eng, mine, pics }, false, "a.mkv made.srt a.mkv", "0:0 0:1 2:2 1:0 2:3"),
            ("made, font", new[] { mine }, true, "a.mkv made.srt a.mkv", "0:0 0:1 1:0 2:4"),
            ("moved", new[] { moved }, false, "a.mkv 1.5 a.mkv", "0:0 0:1 1:3"),
            ("moved, kept", new[] { eng, moved }, false, "a.mkv a.mkv 1.5 a.mkv", "0:0 0:1 1:2 2:3"),
            ("moved, font", new[] { moved }, true, "a.mkv a.mkv 1.5 a.mkv", "0:0 0:1 2:3 1:4"),
            ("moved, kept, font", new[] { eng, moved }, true, "a.mkv a.mkv 1.5 a.mkv", "0:0 0:1 1:2 2:3 1:4"),
            ("moved, made", new[] { mine, moved }, false, "a.mkv made.srt 1.5 a.mkv", "0:0 0:1 1:0 2:3"),
            ("moved, made, kept, font", new[] { eng, mine, moved }, true, "a.mkv made.srt a.mkv 1.5 a.mkv", "0:0 0:1 2:2 1:0 3:3 2:4"),
        };
        var t = new Transcoder(TestEnv.FastSettings("lib"), EncoderKind.X265, _ => { }, (_, _) => { });
        foreach (var x in mixes)
            foreach (var (kind, subtitlesOnly, keepVideo) in new[] { ("subtitles only", true, false), ("video kept", false, true), ("encode", false, false) })
            {
                var plan = new TrackPlan();
                plan.Audio.Add(new AudioPlan(1, "eng", false, 2, 0, "English"));
                if (x.Font) plan.Attachments.Add(4);
                var job = new Job { Path = "a.mkv", Root = ".", Media = m, Plan = plan, SubtitlesOnly = subtitlesOnly, KeepVideo = keepVideo, Subs = x.Subs.ToList() };
                var args = t.EncodeArgs(job, 24, false, "out.mkv", false);
                var inputs = args.Select((a, i) => (a, i)).Where(y => y.a == "-i").Select(y => (args[y.i - 2] == "-itsoffset" ? args[y.i - 1] + " " : "") + args[y.i + 1]);
                var maps = args.Select((a, i) => (a, i)).Where(y => y.a == "-map").Select(y => args[y.i + 1]);
                string got = $"{string.Join(" ", inputs).Replace(made, "made.srt")} | {string.Join(" ", maps)}", want = $"{x.Inputs} | {x.Maps}";
                Assert.True(got == want, $"{x.Name}, {kind}: {got} (expected {want})");
            }
    }
}
