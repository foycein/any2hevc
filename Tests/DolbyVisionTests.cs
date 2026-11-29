using System.Text;
using Any2Hevc.Ai;
using Xunit;
using Xunit.Abstractions;

namespace Any2Hevc.Tests;

/// <summary>Dolby Vision 5 (no HDR10 layer: its picture is IPT) is converted to plain HDR10, in the right colours.</summary>
[Collection("ffmpeg")]
public class DolbyVisionTests
{
    readonly ITestOutputHelper _out;
    public DolbyVisionTests(ITestOutputHelper output)
    {
        _out = output;
        TestEnv.Init();
    }

    /// <summary>The AI as these tests need it: it keeps what it was shown and changes nothing.</summary>
    sealed class Eyes : IAdvisor
    {
        public readonly List<byte[]> Frames = new(), Pairs = new();
        public MediaInfo? Told;
        public bool Ready => true;
        public Task<ContentTune?> TuneAsync(IReadOnlyList<byte[]> frames, MediaInfo m, CancellationToken ct)
        {
            Frames.AddRange(frames);
            Told = m;
            return Task.FromResult<ContentTune?>(null);
        }
        public Task<VisualVerdict?> VisualCheckAsync(IReadOnlyList<byte[]> pairs, CancellationToken ct)
        {
            Pairs.AddRange(pairs);
            return Task.FromResult<VisualVerdict?>(null);
        }
        public Task<FailureFix?> AdviseAsync(string error, MediaInfo m, string file, string logTail, CancellationToken ct) => Task.FromResult<FailureFix?>(null);
        public Task<(string Language, double Confidence)?> GuessOriginalLanguageAsync(string file, IEnumerable<string> audioTracks, CancellationToken ct) =>
            Task.FromResult<(string, double)?>(null);
    }

    /// <summary>
    /// The whole pipeline on a copy of a sample, with the encoder this PC would pick (NVENC also decodes on the card).
    /// Null where Vulkan doesn't work: then the file must be skipped, saying why.
    /// </summary>
    async Task<(Job Job, string Log, Eyes Eyes)?> Convert(string name)
    {
        var lib = TestEnv.NewDir("dv5");
        var path = Path.Combine(lib, name);
        File.Copy(Path.Combine(Dv5FactAttribute.Samples, name), path);
        var m = await MediaInfo.ProbeAsync(path, default);
        Assert.True(m.IsDolbyVisionOnly);
        var s = TestEnv.FastSettings(lib);
        s.CropBlackBars = true;
        if (!await Transcoder.DolbyVisionWorksAsync())
        {
            Assert.Equal("Dolby Vision 5 needs a graphics card with Vulkan", Transcoder.SkipReason(m, s));
            return null;
        }
        var log = new StringBuilder();
        var eyes = new Eyes();
        var job = new Job { Path = path, Root = lib, Media = m, OriginalLanguage = "eng" };
        var t = new Transcoder(s, (await Encoders.ResolveAsync(EncoderKind.Auto))!.Value, l => { _out.WriteLine(l); log.AppendLine(l); }, (_, _) => { })
            { Advisor = eyes };
        await t.ProcessAsync(job, default);
        Assert.Equal(JobState.Done, job.State);
        Assert.DoesNotContain("GPU decoding failed", log.ToString());
        return (job, log.ToString(), eyes);
    }

    /// <summary>Plain HDR10: 10-bit HEVC tagged BT.2020 / PQ / limited range, and no Dolby Vision left in it.</summary>
    static async Task AssertHdr10(string file)
    {
        var o = await MediaInfo.ProbeAsync(file, default);
        Assert.Equal("hevc", o.VideoCodec);
        Assert.Equal("yuv420p10le", o.PixFmt);
        Assert.Equal(("bt2020", "smpte2084", "bt2020nc", "tv"), (o.ColorPrimaries, o.ColorTransfer, o.ColorSpace, o.ColorRange));
        Assert.False(o.DolbyVision);
        var r = await Tools.RunAsync(Tools.FFprobe!, new[] { "-v", "error", "-select_streams", "v:0", "-show_streams", "-show_frames",
            "-read_intervals", "%+#5", "-of", "json", file }, default);
        Assert.Equal(0, r.ExitCode);
        Assert.DoesNotContain("DOVI", r.StdOut);
        Assert.DoesNotContain("Dolby Vision", r.StdOut);
    }

    /// <summary>HDR10 to SDR the way c-out.png looks (the closest of the tone mappings tried on its HDR10, c-hdr10.mkv).</summary>
    const string ToneMap = "libplacebo=colorspace=bt709:color_primaries=bt709:color_trc=bt709:range=tv:format=yuv420p:tonemapping=bt.2390";

    /// <summary>A picture (or the frame at <paramref name="at"/> seconds) as 32x18 RGB cells: how it looks, not its detail.</summary>
    static async Task<byte[]> Cells(string file, string? filter = null, double at = -1)
    {
        var raw = Path.Combine(TestEnv.NewDir("cells"), "cells.rgb");
        var a = new List<string> { "-hide_banner", "-nostdin", "-y", "-loglevel", "error" };
        a.AddRange(Encoders.VulkanFilterDevice);
        if (at >= 0) a.AddRange(new[] { "-ss", Tools.Str(at) });
        a.AddRange(new[] { "-i", file, "-frames:v", "1", "-vf", (filter is null ? "" : filter + ",") + "scale=32:18:flags=area,format=rgb24",
            "-f", "rawvideo", raw });
        var r = await Tools.RunAsync(Tools.FFmpeg!, a, default);
        Assert.True(r.ExitCode == 0, r.StdErr);
        return await File.ReadAllBytesAsync(raw);
    }

    static double Distance(byte[] a, byte[] b) => a.Zip(b, (x, y) => Math.Abs(x - y)).Average();
    static double Mean(byte[] cells, int channel) => cells.Where((_, i) => i % 3 == channel).Average(x => (double)x);

    [Dv5Fact]
    public async Task DolbyVisionRemuxThatLostItsRecord_IsNeverKeptAsItIs()
    {
        // An old remux (a Tdarr flow) lost the Dolby Vision record but kept HDR10 tags, so the probe saw plain HEVC Main 10
        // and didn't read its frames. Copied as it is, its RPUs would go into the library that keeps no Dolby Vision.
        var lib = TestEnv.NewDir("dvkeep");
        var ts = Path.Combine(lib, "edgerunners-dv5.ts");
        MediaBuilder.Run(new[] { "-y", "-i", Path.Combine(Dv5FactAttribute.Samples, "edgerunners-dv5.mkv"), "-map", "0", "-c", "copy", ts });
        var m = await MediaInfo.ProbeAsync(ts, default);
        (m.DolbyVision, m.DvProfile) = (false, 0); // what the probe reports for such a remux
        var job = new Job { Path = ts, Root = lib, Media = m };
        Assert.True(Transcoder.CanKeepVideo(m, job, false));
        Assert.False(await Transcoder.CanKeepVideoAsync(m, job, false, default)); // its first picture still says Dolby Vision
    }

    [Dv5Fact]
    public async Task Dv5InATsWithoutItsRecord_IsFoundFromItsFrames_AndNeverStoredInWrongColours()
    {
        // Only its frames still say it's Dolby Vision: read as plain 10-bit HEVC, it was stored purple and green, and the
        // checks passed (VMAF doesn't see colour).
        var lib = TestEnv.NewDir("dv5ts");
        var ts = Path.Combine(lib, "edgerunners-dv5.ts");
        MediaBuilder.Run(new[] { "-y", "-i", Path.Combine(Dv5FactAttribute.Samples, "edgerunners-dv5.mkv"), "-map", "0", "-c", "copy", ts });
        var m = await MediaInfo.ProbeAsync(ts, default);
        Assert.Equal(0, m.DvProfile); // the record is gone
        Assert.True(m.IsDolbyVisionOnly);
        if (!await Transcoder.DolbyVisionWorksAsync()) return;

        var before = FileStamp.Of(ts);
        var job = new Job { Path = ts, Root = lib, Media = m, OriginalLanguage = "eng" };
        var t = new Transcoder(TestEnv.FastSettings(lib), (await Encoders.ResolveAsync(EncoderKind.Auto))!.Value, _out.WriteLine, (_, _) => { });
        try { await t.ProcessAsync(job, default); }
        catch (InvalidOperationException e) { _out.WriteLine("failed: " + e.Message); }
        // shortcut: its encode's timestamps fail the decode check today (the original is kept); converting it is still to do
        if (job.State == JobState.Done) await AssertHdr10(job.NewPath!);
        else Assert.Equal(before, FileStamp.Of(ts));
    }

    [Dv5Fact]
    public async Task Edgerunners_BecomesHdr10_InTheRightColours()
    {
        if (await Convert("edgerunners-dv5.mkv") is not { } r) return;
        var (job, log, eyes) = r;
        Assert.Contains("Dolby Vision 5 -> HDR10", log);
        await AssertHdr10(job.NewPath!);
        // The AI saw stills and side-by-sides (each through the mapping), and was told the video is HDR.
        Assert.Equal(4, eyes.Frames.Count);
        Assert.NotEmpty(eyes.Pairs);
        Assert.True(eyes.Told!.IsHdr);

        var output = await Cells(job.NewPath!, ToneMap, 8);
        var right = await Cells(Path.Combine(Dv5FactAttribute.Samples, "c-out.png"));
        var naive = await Cells(Path.Combine(Dv5FactAttribute.Samples, "a-naive.png"));
        double toRight = Distance(output, right), toNaive = Distance(output, naive);
        _out.WriteLine($"frame at 8 s: {toRight:0.0} from c-out.png, {toNaive:0.0} from a-naive.png; means " +
            string.Join(" / ", Enumerable.Range(0, 3).Select(c => $"{Mean(output, c):0.0} vs {Mean(right, c):0.0}")));
        Assert.True(toRight < 8, $"the frame at 8 s is {toRight:0.0} away from c-out.png");
        Assert.True(toNaive > 2 * toRight, $"the frame at 8 s is as close to the naive (purple) decode: {toNaive:0.0}");
        for (int c = 0; c < 3; c++) Assert.InRange(Mean(output, c) - Mean(right, c), -5, 5);
    }

    [Dv5Fact]
    public async Task Knight4kMp4_BecomesHdr10Mkv()
    {
        if (await Convert("knight-dv5.mp4") is not { } r) return;
        var (job, _, eyes) = r;
        Assert.Equal(".mkv", Path.GetExtension(job.NewPath));
        await AssertHdr10(job.NewPath!);
        Assert.Equal(4, eyes.Frames.Count);
        // Its audio has 1 s of MP4 pre-roll: the picture must still start at 0, with the sound.
        var o = await MediaInfo.ProbeAsync(job.NewPath!, default);
        Assert.InRange(o.VideoStart, 0, 0.005);
        Assert.InRange(Assert.Single(o.Audio).Start - o.VideoStart, -0.045, 0.045);
    }

    static MediaInfo Dv5() => new()
    {
        Width = 1920, Height = 1080, VideoCodec = "hevc", PixFmt = "yuv420p10le", ColorRange = "pc", DolbyVision = true, DvProfile = 5, Duration = 100,
    };

    static List<string> Args(EncoderKind e, MediaInfo m, bool gpuDecode)
    {
        var s = new AppSettings();
        var job = new Job { Path = "in.mkv", Root = ".", Media = m, Plan = TrackPlanner.Plan(m, "eng", s.Rules) };
        return new Transcoder(s, e, _ => { }, (_, _) => { }).EncodeArgs(job, 24, false, "out.mkv", gpuDecode);
    }

    static string After(List<string> args, string option) => args[args.LastIndexOf(option) + 1];

    [Fact]
    public void AsEncoded_IsPlainHdr10_ForDolbyVision5Only()
    {
        var c = Dv5().AsEncoded();
        Assert.True(c.IsHdr);
        Assert.Equal(("bt2020", "smpte2084", "bt2020nc", "tv"), (c.ColorPrimaries, c.ColorTransfer, c.ColorSpace, c.ColorRange));
        var dv8 = new MediaInfo { ColorTransfer = "smpte2084", DolbyVision = true, DvProfile = 8 };
        Assert.Same(dv8, dv8.AsEncoded());
    }

    [Fact]
    public void Encode_MapsTheSourceToHdr10_AndTagsItSo()
    {
        foreach (var (e, pixFmt) in new[] { (EncoderKind.Nvenc, "p010le"), (EncoderKind.X265, "yuv420p10le") })
        {
            var a = Args(e, Dv5(), gpuDecode: true);
            int vulkan = a.IndexOf(Encoders.VulkanFilterDevice[0]);
            Assert.InRange(vulkan, 0, a.IndexOf("-i"));
            Assert.Equal(Encoders.VulkanFilterDevice, a.Skip(vulkan).Take(4));
            Assert.Equal(Encoders.DolbyVisionToHdr10(pixFmt), After(a, "-filter:v:0"));
            Assert.Equal(("bt2020", "smpte2084", "bt2020nc", "tv"),
                (After(a, "-color_primaries:v:0"), After(a, "-color_trc:v:0"), After(a, "-colorspace:v:0"), After(a, "-color_range:v:0")));
            Assert.DoesNotContain("-hwaccel_output_format", a); // libplacebo takes frames from memory
        }
        Assert.Contains("hdr10-opt=1", After(Args(EncoderKind.X265, Dv5(), false), "-x265-params:v:0"));

        var plain = Args(EncoderKind.X265, new MediaInfo { Width = 1920, Height = 1080, VideoCodec = "h264", PixFmt = "yuv420p", Duration = 100 }, false);
        Assert.DoesNotContain(Encoders.VulkanFilterDevice[0], plain);
        Assert.DoesNotContain("-filter:v:0", plain);
    }
}
