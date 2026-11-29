using Any2Hevc.Ai;
using Xunit;
using Xunit.Abstractions;

namespace Any2Hevc.Tests;

/// <summary>End-to-end: real encodes of small generated videos, checked with ffprobe afterwards.</summary>
[Collection("ffmpeg")]
public class PipelineTests
{
    readonly ITestOutputHelper _out;
    public PipelineTests(ITestOutputHelper output)
    {
        _out = output;
        TestEnv.Init();
    }

    async Task<Job> Run(string path, AppSettings s, string? original = "eng", bool safety = false, CancellationToken ct = default)
    {
        var root = s.Folders[0];
        var job = new Job { Path = path, Root = root, Media = await MediaInfo.ProbeAsync(path, ct), OriginalLanguage = original, UseSafetyNet = safety };
        var t = new Transcoder(s, EncoderKind.X265, l => _out.WriteLine(l), (_, _) => { });
        await t.ProcessAsync(job, ct);
        return job;
    }

    static Task<MediaInfo> Probe(string path) => MediaInfo.ProbeAsync(path, CancellationToken.None);

    [Fact]
    public async Task Sharpening_OnlyFor8BitPictures_WhereFfmpegCanSharpen()
    {
        // ffmpeg 8.1's unsharp on 10-bit pictures only takes one step off some pixels (it shifts by 24 bits, not 16): it
        // never brightens one, so it can't sharpen. If a later ffmpeg can, the 10-bit files may get it back.
        var dir = TestEnv.NewDir("sharpen");
        var raw = Path.Combine(dir, "pair.gray10");
        MediaBuilder.Run(new[] { "-y", "-f", "lavfi", "-i", "testsrc2=s=64x64,noise=alls=12:allf=t,format=yuv420p10le", "-frames:v", "1",
            "-filter_complex", "split[a][b];[b]unsharp=luma_msize_x=5:luma_msize_y=5:luma_amount=0.05[s];[a][s]hstack",
            "-f", "rawvideo", "-pix_fmt", "gray10le", raw });
        var px = File.ReadAllBytes(raw);
        int brighter = 0;
        for (int y = 0; y < 64; y++)
            for (int x = 0; x < 64; x++)
                if (BitConverter.ToUInt16(px, 2 * (y * 128 + 64 + x)) > BitConverter.ToUInt16(px, 2 * (y * 128 + x))) brighter++;
        Assert.Equal(0, brighter);

        var s = TestEnv.FastSettings(Path.Combine(dir, "lib"));
        s.Sharpen = true;
        foreach (var (name, video, sharpened) in new[] {
            ("Eight", new MediaBuilder(dir).Seconds(4), true),
            ("Ten", new MediaBuilder(dir).Seconds(4).Video("testsrc2=s=320x240:r=25", "libx265", "-pix_fmt", "yuv420p10le", "-b:v", "1M", "-x265-params", "log-level=error"), false) })
        {
            var src = video.Audio("aac", 2, "eng").Build($"lib/{name}.mkv");
            var log = new List<string>();
            var job = new Job { Path = src, Root = s.Folders[0], Media = await Probe(src), OriginalLanguage = "eng" };
            await new Transcoder(s, EncoderKind.X265, l => { log.Add(l); _out.WriteLine(l); }, (_, _) => { }).ProcessAsync(job, CancellationToken.None);
            Assert.Equal(JobState.Done, job.State);
            Assert.Equal(sharpened, log.Any(l => l.Contains("sharpening 5%")));
        }
    }

    [Fact]
    public async Task ComplexMkv_FollowsAllTrackRules()
    {
        var dir = TestEnv.NewDir("complex");
        var src = new MediaBuilder(dir).Seconds(8)
            .Audio("flac", 2, "eng", "English")
            .Audio("aac", 2, "jpn", "Japanese")
            .Audio("ac3", 2, "eng", "Commentary")
            .Srt("eng", "English")
            .Ass("eng", "Full")
            .Srt("fre", "French")
            .Srt("ger", "German")
            .Font().CoverAttachment()
            .Meta("title", "Movie.2020.1080p.WEB-DL.x264-GRP")
            .Build("lib/Movie (2020)/Movie (2020).mkv");
        var s = TestEnv.FastSettings(Path.Combine(dir, "lib"));
        var job = await Run(src, s);

        Assert.Equal(JobState.Done, job.State);
        Assert.Equal(src, job.NewPath); // same name: replaced in place
        var o = await Probe(src);
        Assert.Equal("hevc", o.VideoCodec);
        Assert.Equal("Main 10", o.VideoProfile);
        Assert.Equal("yuv420p10le", o.PixFmt);
        var a = Assert.Single(o.Audio);
        Assert.Equal("eac3", a.Codec);
        Assert.Equal("eng", a.Language);
        Assert.Equal("English Stereo", a.Title);
        Assert.True(a.Default);
        // English: the styled ASS track (default); Arabic is missing so French and German stay as sources.
        Assert.Equal("ass", o.Subtitles[0].Codec);
        Assert.True(o.Subtitles[0].Default);
        Assert.Equal(new[] { "eng", "fre", "ger" }, o.Subtitles.Select(x => x.Language));
        Assert.All(o.Subtitles.Skip(1), x => Assert.False(x.Default));
        var font = Assert.Single(o.Attachments);
        Assert.True(font.IsFont);
        Assert.Equal("", o.Title); // release-name title cleared
        Assert.True(o.EncodedByUs);
        Assert.Equal(Transcoder.RulesVersion, o.RulesVersion);
        Assert.NotNull(job.FullVmaf);
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(src)!, "*any2hevc-tmp*"));
    }

    [Fact]
    public async Task Hdr10_KeepsTransferAndMetadata()
    {
        var dir = TestEnv.NewDir("hdr");
        var src = new MediaBuilder(dir).Seconds(6)
            .Video("testsrc2=s=640x360:r=24,setparams=color_primaries=bt2020:color_trc=smpte2084:colorspace=bt2020nc", "libx265", "-pix_fmt", "yuv420p10le", "-preset", "ultrafast",
                "-x265-params", "log-level=error:colorprim=bt2020:transfer=smpte2084:colormatrix=bt2020nc:" +
                "master-display=G(13250,34500)B(7500,3000)R(34000,16000)WP(15635,16450)L(10000000,50):max-cll=1000,400:hdr10=1:repeat-headers=1",
                "-color_primaries", "bt2020", "-color_trc", "smpte2084", "-colorspace", "bt2020nc")
            .Audio("aac", 2, "eng")
            .Build("lib/HDR Movie.mkv");
        var m = await Probe(src);
        Assert.True(m.IsHdr);
        Assert.True(m.HasMasteringDisplay);
        Assert.True(m.HasContentLight);

        var job = await Run(src, TestEnv.FastSettings(Path.Combine(dir, "lib")));
        Assert.Equal(JobState.Done, job.State);
        var o = await Probe(src);
        Assert.Equal("smpte2084", o.ColorTransfer);
        Assert.Equal("bt2020", o.ColorPrimaries);
        Assert.True(o.HasMasteringDisplay);
        Assert.True(o.HasContentLight);
    }

    [Fact]
    public async Task Interlaced_IsDeinterlaced()
    {
        var dir = TestEnv.NewDir("interlaced");
        var src = new MediaBuilder(dir).Seconds(6)
            .Video("testsrc2=s=720x480:r=30000/1001,tinterlace=mode=interleave_top", "libx264", "-pix_fmt", "yuv420p",
                "-flags", "+ilme+ildct", "-top", "1", "-preset", "ultrafast")
            .Audio("ac3", 2, "eng")
            .Build("lib/Old Show.mkv");
        Assert.True((await Probe(src)).Interlaced);
        var job = await Run(src, TestEnv.FastSettings(Path.Combine(dir, "lib")));
        Assert.Equal(JobState.Done, job.State);
        Assert.False((await Probe(src)).Interlaced);
    }

    [Fact]
    public async Task Mp4_BecomesMkv_MovTextToSrt_CoverDropped()
    {
        var dir = TestEnv.NewDir("mp4");
        var src = new MediaBuilder(dir).Seconds(6).Audio("aac", 2, "eng").Srt("eng").CoverStream().Build("lib/Clip.mp4");
        var m = await Probe(src);
        Assert.Equal("mov_text", m.Subtitles[0].Codec);
        Assert.Equal(1, m.CoverArt);

        var job = await Run(src, TestEnv.FastSettings(Path.Combine(dir, "lib")));
        Assert.Equal(JobState.Done, job.State);
        Assert.False(File.Exists(src)); // original deleted
        var mkv = Path.ChangeExtension(src, ".mkv");
        Assert.Equal(mkv, job.NewPath);
        var o = await Probe(mkv);
        Assert.Equal("subrip", Assert.Single(o.Subtitles).Codec);
        Assert.Equal(0, o.CoverArt);
    }

    [Fact]
    public async Task Mp4AacPriming_PictureAndSoundStillStartTogether()
    {
        // The MP4 edit list skips AAC's 21 ms priming packet; copied along into MKV, it pushed the picture back 21 ms.
        var dir = TestEnv.NewDir("priming");
        var src = new MediaBuilder(dir).Seconds(6).Audio("aac", 2, "eng").Build("lib/Clip.mp4");
        var job = await Run(src, TestEnv.FastSettings(Path.Combine(dir, "lib")));
        Assert.Equal(JobState.Done, job.State);
        var o = await Probe(job.NewPath!);
        Assert.Equal("aac", Assert.Single(o.Audio).Codec); // copied, not re-encoded
        Assert.InRange(o.VideoStart, 0, 0.002);
        Assert.InRange(o.Audio[0].Start, 0, 0.002);
    }

    [Fact]
    public async Task Mp4AudioBeforeTheStart_IsNotCopied()
    {
        // An MP4 edit list hides the first second of audio (as in a Dolby Vision trailer): it must not play, or delay the picture.
        var dir = TestEnv.NewDir("preroll");
        var src = Path.Combine(dir, "lib", "Trailer.mp4");
        Directory.CreateDirectory(Path.GetDirectoryName(src)!);
        MediaBuilder.Run(new[] { "-y", "-f", "lavfi", "-t", "6", "-i", "testsrc2=s=320x240:r=25", "-itsoffset", "-1", "-f", "lavfi", "-t", "7",
            "-i", "sine=f=300:r=48000", "-map", "0:v", "-map", "1:a", "-c:v", "libx264", "-pix_fmt", "yuv420p", "-c:a", "eac3", "-ac", "2",
            "-metadata:s:a:0", "language=eng", src });
        var job = await Run(src, TestEnv.FastSettings(Path.Combine(dir, "lib")));
        Assert.Equal(JobState.Done, job.State);
        var o = await Probe(job.NewPath!);
        Assert.InRange(o.VideoDuration, 5.9, 6.1);
        Assert.InRange(o.Duration, 5.9, 6.1);
    }

    [Fact]
    public async Task LosslessSurround_BecomesEac351()
    {
        var dir = TestEnv.NewDir("pcm");
        var src = new MediaBuilder(dir).Seconds(6).Audio("pcm_s24le", 8, "eng").Build("lib/Concert.mkv");
        var job = await Run(src, TestEnv.FastSettings(Path.Combine(dir, "lib")));
        Assert.Equal(JobState.Done, job.State);
        var a = Assert.Single((await Probe(src)).Audio);
        Assert.Equal("eac3", a.Codec);
        Assert.Equal(6, a.Channels);
        Assert.Equal(48000, a.SampleRate);
    }

    [Fact]
    public async Task NoAudio_AndUnicodeName_Work()
    {
        var dir = TestEnv.NewDir("unicode");
        var src = new MediaBuilder(dir).Seconds(6).Build("lib/Amélie's Café [2001] عربي.mkv");
        var job = await Run(src, TestEnv.FastSettings(Path.Combine(dir, "lib")));
        Assert.Equal(JobState.Done, job.State);
        Assert.Empty((await Probe(src)).Audio);
    }

    [Fact]
    public async Task SafetyNet_KeepsOriginalHiddenNextToLibrary()
    {
        var dir = TestEnv.NewDir("safety");
        var lib = Path.Combine(dir, "lib");
        var src = new MediaBuilder(dir).Seconds(6).Audio("aac", 2, "eng").Build("lib/Film/Film.mp4");
        var job = await Run(src, TestEnv.FastSettings(lib), safety: true);
        Assert.Equal(JobState.Done, job.State);
        Assert.False(File.Exists(src));
        Assert.NotNull(job.SafetyPath);
        Assert.True(File.Exists(job.SafetyPath));
        Assert.Equal(Path.Combine(lib, Transcoder.SafetyFolderName, "Film", "Film.mp4"), job.SafetyPath);
        Assert.Equal("*\n", File.ReadAllText(Path.Combine(lib, Transcoder.SafetyFolderName, ".plexignore")));
        Assert.False(Library.IsLibraryVideo(job.SafetyPath!, new()));
    }

    [SlowFact]
    public async Task FakeUhd_IsStoredAt1080p_RealUhdIsNot()
    {
        var dir = TestEnv.NewDir("uhd");
        var fake = new MediaBuilder(dir).Seconds(2)
            .Video("testsrc2=s=1920x1080:r=24,scale=3840:2160:flags=bicubic", "libx264", "-preset", "ultrafast", "-crf", "12", "-pix_fmt", "yuv420p")
            .Build("lib/Fake.mkv");
        var real = new MediaBuilder(dir).Seconds(2)
            .Video("testsrc2=s=3840x2160:r=24,noise=alls=10:allf=t", "libx264", "-preset", "ultrafast", "-crf", "12", "-pix_fmt", "yuv420p")
            .Build("lib/Real.mkv");
        var s = TestEnv.FastSettings(Path.Combine(dir, "lib"));
        s.FullFileCheck = false; // 4K full-file scoring is slow on a test machine; covered elsewhere

        var f = await Run(fake, s);
        Assert.Equal("1920x1080", f.Downscaled);
        Assert.Equal(1920, (await Probe(fake)).Width);

        var r = await Run(real, s);
        Assert.Null(r.Downscaled);
        Assert.Equal(3840, (await Probe(real)).Width);
    }

    [SlowFact]
    public async Task SoftReal4K_LikeFilms_IsKeptAt4K()
    {
        // Real 4K films are soft at the pixel level: a 1080p round trip scored VMAF 99.5-100 on The Dark Knight
        // Rises, Dune and Tenet, and the old check stored every 4K film at 1080p. This picture scores 99.2.
        var dir = TestEnv.NewDir("soft4k");
        var soft = new MediaBuilder(dir).Seconds(2)
            .Video("testsrc2=s=3840x2160:r=24,gblur=sigma=1.4", "libx264", "-preset", "ultrafast", "-crf", "12", "-pix_fmt", "yuv420p")
            .Build("lib/Soft.mkv");
        var s = TestEnv.FastSettings(Path.Combine(dir, "lib"));
        s.FullFileCheck = false;

        var job = await Run(soft, s);
        Assert.Equal(JobState.Done, job.State);
        Assert.Null(job.Downscaled);
        Assert.Equal(3840, (await Probe(soft)).Width);
    }

    [Fact]
    public async Task OldEncode_IsRedoneAndTaggedWithNewRules()
    {
        var dir = TestEnv.NewDir("old");
        var src = new MediaBuilder(dir).Seconds(6)
            .Video("testsrc2=s=320x240:r=25", "libx265", "-pix_fmt", "yuv420p", "-preset", "ultrafast", "-x265-params", "log-level=error")
            .Audio("aac", 2, "eng").Meta("ANY2HEVC", "CQ 24")
            .Build("lib/Old Encode.mkv");
        var m = await Probe(src);
        Assert.True(m.EncodedByUs);
        Assert.Equal(0, m.RulesVersion);
        Assert.Null(Transcoder.SkipReason(new MediaInfo { Width = 1, VideoCodec = "hevc", EncodedByUs = true, Duration = 100 }, new AppSettings()));

        var job = await Run(src, TestEnv.FastSettings(Path.Combine(dir, "lib")));
        Assert.Equal(JobState.Done, job.State);
        var o = await Probe(src);
        Assert.Equal(Transcoder.RulesVersion, o.RulesVersion);
        Assert.Equal("Main 10", o.VideoProfile);
    }

    static async Task<string> VideoPackets(string path) =>
        (await Tools.RunAsync(Tools.FFmpeg!, new[] { "-v", "error", "-i", path, "-map", "0:v:0", "-c", "copy", "-f", "streamhash", "-hash", "sha256", "-" },
            CancellationToken.None)).StdOut.Trim();

    [Fact]
    public async Task EfficientHevc10_KeepsItsVideo_TheTracksStillFollowTheRules()
    {
        // His x265 WEB-DLs: at the target quality the new video would be bigger than the original's. Kept no bigger, the
        // re-encode only lost picture (VMAF 88 in his run), and the full-file check then failed it after hours.
        var dir = TestEnv.NewDir("keepvideo");
        var src = new MediaBuilder(dir).Seconds(8)
            .Video("testsrc2=s=320x240:r=25,noise=alls=12:allf=t", "libx265", "-pix_fmt", "yuv420p10le", "-preset", "medium", "-crf", "36",
                "-x265-params", "log-level=error")
            .Audio("aac", 2, "eng", "English")
            .Audio("aac", 2, "fre", "French")
            .Srt("eng", "English")
            .Build("lib/Efficient (2022)/Efficient (2022).mkv");
        var before = await VideoPackets(src);
        var s = TestEnv.FastSettings(Path.Combine(dir, "lib"));
        s.TargetVmaf = 99.5;
        var log = new List<string>();
        // An earlier try's leftovers (the AI's retry reuses the job): a fake-4K verdict it skips now, and that try's encode.
        var job = new Job { Path = src, Root = s.Folders[0], Media = await Probe(src), OriginalLanguage = "eng",
            Downscaled = "1920x1080", Quality = 24, Vmaf = 95.3, FullVmaf = 95.6 };
        await new Transcoder(s, EncoderKind.X265, l => { log.Add(l); _out.WriteLine(l); }, (_, _) => { }).ProcessAsync(job, CancellationToken.None);

        Assert.Equal(JobState.Done, job.State);
        Assert.True(job.KeepVideo);
        Assert.Null(job.Quality);
        Assert.Null(job.Vmaf);
        Assert.Null(job.FullVmaf);
        Assert.Null(job.Downscaled);
        Assert.Contains(log, l => l.Contains("would make the file bigger than the source"));
        Assert.DoesNotContain(log, l => l.Contains("to keep it no larger")); // no search for a smaller setting it won't use
        Assert.Contains(log, l => l.Contains("the video is kept as it is"));
        Assert.Equal(before, await VideoPackets(src)); // the very same video packets
        var o = await Probe(src);
        Assert.Equal("eng", Assert.Single(o.Audio).Language); // the dub still goes
        Assert.Equal("eng", Assert.Single(o.Subtitles).Language);
        Assert.True(o.EncodedByUs);
        Assert.Equal(Transcoder.RulesVersion, o.RulesVersion);
        Assert.Equal("Already re-encoded", Transcoder.SkipReason(o, s)); // the next scan leaves it be
        Assert.StartsWith("Tracks done, video kept as it was", job.Status);
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(src)!, "*any2hevc-tmp*"));
    }

    [Fact]
    public void KeepVideo_OnlyProgressiveHevcMain10WithoutDolbyVision_KeptAtItsSize_IntoMkv()
    {
        var job = new Job { Path = "a.mkv", Root = "r" };
        const string p10 = "yuv420p10le";
        var ok = new MediaInfo { VideoCodec = "hevc", BitDepth = 10, PixFmt = p10 };
        Assert.True(Transcoder.CanKeepVideo(ok, job, mp4: false));
        Assert.False(Transcoder.CanKeepVideo(ok, job, mp4: true));
        Assert.False(Transcoder.CanKeepVideo(new MediaInfo { VideoCodec = "hevc", BitDepth = 8, PixFmt = "yuv420p" }, job, false));
        Assert.False(Transcoder.CanKeepVideo(new MediaInfo { VideoCodec = "h264", BitDepth = 10, PixFmt = p10 }, job, false));
        // 4:4:4 and 4:2:2 (RExt): every encode is Main 10 4:2:0, the format players decode in hardware.
        Assert.False(Transcoder.CanKeepVideo(new MediaInfo { VideoCodec = "hevc", BitDepth = 10, PixFmt = "yuv444p10le" }, job, false));
        Assert.False(Transcoder.CanKeepVideo(new MediaInfo { VideoCodec = "hevc", BitDepth = 10, PixFmt = "yuv422p10le" }, job, false));
        Assert.False(Transcoder.CanKeepVideo(new MediaInfo { VideoCodec = "hevc", BitDepth = 10, PixFmt = p10, DolbyVision = true, DvProfile = 8 }, job, false));
        Assert.False(Transcoder.CanKeepVideo(new MediaInfo { VideoCodec = "hevc", BitDepth = 10, PixFmt = p10, Interlaced = true }, job, false));
        Assert.False(Transcoder.CanKeepVideo(ok, new Job { Path = "a.mkv", Root = "r", Downscaled = "1920x1080" }, false));
    }

    static async Task<long> PacketCount(string path) =>
        long.Parse((await Tools.RunAsync(Tools.FFprobe!, new[] { "-v", "quiet", "-select_streams", "v:0", "-count_packets",
            "-show_entries", "stream=nb_read_packets", "-of", "csv=p=0", path }, CancellationToken.None)).StdOut.Trim().Split('\n')[0].Trim().TrimEnd(','));

    /// <summary>Efficient HEVC 10-bit that the search can't shrink at the target (the cap), as in <see cref="EfficientHevc10_KeepsItsVideo_TheTracksStillFollowTheRules"/>.</summary>
    static MediaBuilder Efficient(string dir, params string[] x265) => Hevc(dir, 36, x265);
    /// <summary>At CRF 30, VMAF 99.5 would still make it bigger, but the lowest qualities on offer can shrink it (at 36 none can).</summary>
    static MediaBuilder Hevc(string dir, int crf, params string[] x265) => new MediaBuilder(dir).Seconds(8)
        .Video("testsrc2=s=320x240:r=25,noise=alls=12:allf=t", "libx265", "-pix_fmt", "yuv420p10le", "-preset", "medium", "-crf", crf.ToString(),
            "-x265-params", string.Join(':', x265.Prepend("log-level=error")))
        .Audio("aac", 2, "eng", "English")
        .Audio("aac", 2, "fre", "French");

    [Fact]
    public async Task EfficientHevc10Recording_StartingBetweenKeyframes_KeepsEveryPicture()
    {
        // A TS cut mid-GOP: 15 pictures before its first keyframe. A plain stream copy drops them, so the picture started
        // 0.6 s late and the packet check failed a fine file.
        var dir = TestEnv.NewDir("keepts");
        var full = Efficient(dir, "keyint=25", "min-keyint=25", "bframes=0", "scenecut=0").Build("full.ts");
        var src = Path.Combine(dir, "lib", "Recording (2021)", "Recording (2021).ts");
        Directory.CreateDirectory(Path.GetDirectoryName(src)!);
        MediaBuilder.Run(new[] { "-y", "-i", full, "-ss", "0.4", "-map", "0", "-c", "copy", "-copyinkf", src });
        long packets = await PacketCount(src);
        var s = TestEnv.FastSettings(Path.Combine(dir, "lib"));
        s.TargetVmaf = 99.5;
        var job = new Job { Path = src, Root = s.Folders[0], Media = await Probe(src), OriginalLanguage = "eng" };
        await new Transcoder(s, EncoderKind.X265, _out.WriteLine, (_, _) => { }).ProcessAsync(job, CancellationToken.None);

        Assert.Equal(JobState.Done, job.State);
        Assert.True(job.KeepVideo);
        Assert.Equal(packets, await PacketCount(job.NewPath!));
        Assert.Equal("eng", Assert.Single((await Probe(job.NewPath!)).Audio).Language);
    }

    [Fact]
    public async Task KeptVideo_ThatFailsItsCheck_IsReEncodedInstead()
    {
        // An odd stream the copy can't carry cleanly: re-encoded at the capped setting, as before, not failed for good.
        var dir = TestEnv.NewDir("keepfail");
        var src = Hevc(dir, 30).Build("lib/Odd (2020)/Odd (2020).mkv");
        var before = await VideoPackets(src);
        var s = TestEnv.FastSettings(Path.Combine(dir, "lib"));
        s.TargetVmaf = 99.5;
        s.FullFileCheck = false; // the capped re-encode misses the target by design; this is about reaching it
        var log = new List<string>();
        var job = new Job { Path = src, Root = s.Folders[0], Media = await Probe(src), OriginalLanguage = "eng" };
        await new Transcoder(s, EncoderKind.X265, l => { log.Add(l); _out.WriteLine(l); }, (_, _) => { })
            { FailKeptVideo = "The new file has 174 video packets, the original 189" }.ProcessAsync(job, CancellationToken.None);

        Assert.Equal(JobState.Done, job.State);
        Assert.False(job.KeepVideo);
        Assert.Contains(log, l => l.Contains("re-encoding it instead"));
        Assert.Contains(log, l => l.Contains("to keep it no larger"));
        Assert.NotNull(job.Quality);
        Assert.NotEqual(before, await VideoPackets(src));
        Assert.Equal("eng", Assert.Single((await Probe(src)).Audio).Language);
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(src)!, "*any2hevc-tmp*"));
    }

    [Fact]
    public async Task CappedReEncode_ThatMissesTheTarget_IsKeptAsItIs_NotEncodedAgainBigger()
    {
        // The Creator (2023) in his run: capped at the source's size (Dolby Vision 8: its video couldn't be kept), its
        // whole-file check missed the target, and the second try at a better setting came out 38% bigger than the original,
        // which it replaced. Any setting better than the cap is bigger than the source.
        var dir = TestEnv.NewDir("capagain");
        // One audio track: nothing the rules drop leaves room for a better setting.
        var src = new MediaBuilder(dir).Seconds(8)
            .Video("testsrc2=s=320x240:r=25,noise=alls=12:allf=t", "libx265", "-pix_fmt", "yuv420p10le", "-preset", "medium", "-crf", "30",
                "-x265-params", "log-level=error")
            .Audio("aac", 2, "eng", "English")
            .Build("lib/Again (2020)/Again (2020).mkv");
        var before = FileStamp.Of(src);
        var s = TestEnv.FastSettings(Path.Combine(dir, "lib"));
        s.TargetVmaf = 99.5;
        Assert.True(s.FullFileCheck);
        var log = new List<string>();
        var job = new Job { Path = src, Root = s.Folders[0], Media = await Probe(src), OriginalLanguage = "eng" };
        var e = await Assert.ThrowsAnyAsync<Exception>(() =>
            new Transcoder(s, EncoderKind.X265, l => { log.Add(l); _out.WriteLine(l); }, (_, _) => { })
                { FailKeptVideo = "The new file has 174 video packets, the original 189" }.ProcessAsync(job, CancellationToken.None));

        Assert.Contains("kept as it is", e.Message);
        Assert.Contains(log, l => l.Contains("to keep it no larger"));
        Assert.DoesNotContain(log, l => l.Contains("encoding again at"));
        Assert.Equal(before, FileStamp.Of(src));
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(src)!, "*any2hevc-tmp*"));
    }

    [Fact]
    public async Task CappedReEncode_ThatMissesTheTarget_IsEncodedAgain_WhenTheRulesLeaveRoom()
    {
        // Capped at its video's size, but the dub the rules drop (lossless here) leaves room: a better setting still makes it
        // smaller than the original, so the second try isn't given up.
        var dir = TestEnv.NewDir("caproom");
        var src = new MediaBuilder(dir).Seconds(8)
            .Video("testsrc2=s=320x240:r=25,noise=alls=12:allf=t", "libx265", "-pix_fmt", "yuv420p10le", "-preset", "medium", "-crf", "30",
                "-x265-params", "log-level=error")
            .Audio("aac", 2, "eng", "English")
            .Audio("pcm_s16le", 2, "fre", "French")
            .Build("lib/Room (2020)/Room (2020).mkv");
        var s = TestEnv.FastSettings(Path.Combine(dir, "lib"));
        s.TargetVmaf = 99.5;
        var log = new List<string>();
        var job = new Job { Path = src, Root = s.Folders[0], Media = await Probe(src), OriginalLanguage = "eng" };
        try
        {
            await new Transcoder(s, EncoderKind.X265, l => { log.Add(l); _out.WriteLine(l); }, (_, _) => { })
                { FailKeptVideo = "The new file has 174 video packets, the original 189" }.ProcessAsync(job, CancellationToken.None);
        }
        catch (QualityCheckException) { } // the second try may miss the target too

        Assert.Contains(log, l => l.Contains("to keep it no larger"));
        Assert.Contains(log, l => l.Contains("encoding again at"));
    }

    [Fact]
    public async Task ReEncodeThatComesOutBigger_KeepsAVideoThatCanBeKept_TheTracksStillDone()
    {
        // The samples skip the first and last 5%: they promised a smaller file, the whole one came out bigger and was refused
        // at the end, after its checks, its dub and tracks left as they were. A video that can be kept goes in as it is instead.
        var dir = TestEnv.NewDir("bigger-keep");
        const string noisy = "not(between(t,8,16)+between(t,26,34)+between(t,44,52))"; // all but the 3 samples of a minute
        var src = new MediaBuilder(dir).Seconds(60)
            .Video($"testsrc2=s=320x240:r=25,noise=alls=90:allf=t:enable='{noisy}'", "libx265", "-pix_fmt", "yuv420p10le", "-preset", "medium",
                "-crf", "26", "-x265-params", "log-level=error:keyint=25:min-keyint=25:zones=0,199,q=51/400,649,q=51/850,1099,q=51/1300,1499,q=51")
            .Audio("aac", 2, "eng", "English")
            .Audio("aac", 1, "fre", "French", "-b:a:1", "16k") // small: dropping it mustn't make up for the growth
            .Build("lib/Noisy (2020)/Noisy (2020).mkv");
        var before = await VideoPackets(src);
        var s = TestEnv.FastSettings(Path.Combine(dir, "lib"));
        s.TargetVmaf = 80; // the samples' clean picture shrinks a lot at it (CRF 32: 69% of theirs)
        var log = new List<string>();
        var job = new Job { Path = src, Root = s.Folders[0], Media = await Probe(src), OriginalLanguage = "eng" };
        await new Transcoder(s, EncoderKind.X265, l => { log.Add(l); _out.WriteLine(l); }, (_, _) => { }).ProcessAsync(job, CancellationToken.None);

        Assert.Equal(JobState.Done, job.State);
        Assert.True(job.KeepVideo);
        Assert.Null(job.Quality); // nothing of the refused encode is its own
        Assert.Null(job.Vmaf);
        Assert.Contains(log, l => l.Contains("bigger than the original: the video is kept as it is"));
        Assert.DoesNotContain(log, l => l.Contains("full-file check: VMAF")); // no hours of checks on a file that can't go in
        Assert.Equal(before, await VideoPackets(src));
        Assert.Equal("eng", Assert.Single((await Probe(src)).Audio).Language); // the dub still goes
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(src)!, "*any2hevc-tmp*"));
    }

    [Fact]
    public async Task ReEncodeThatMissesTheTargetTwice_KeepsAVideoThatCanBeKept()
    {
        // Its second try missed the target too: the file failed (and the AI's advice ran it all again) though its video could
        // go in as it is, its tracks done.
        var dir = TestEnv.NewDir("twice-keep");
        var src = Hevc(dir, 14).Build("lib/Twice (2020)/Twice (2020).mkv"); // shrinks a lot: a second try has room
        var before = await VideoPackets(src);
        var s = TestEnv.FastSettings(Path.Combine(dir, "lib"));
        s.TargetVmaf = 90; // well above the lowest setting: there is a better one to try
        var log = new List<string>();
        var job = new Job { Path = src, Root = s.Folders[0], Media = await Probe(src), OriginalLanguage = "eng" };
        await new Transcoder(s, EncoderKind.X265, l => { log.Add(l); _out.WriteLine(l); }, (_, _) => { })
            { FailCheck = _ => new QualityCheckException("Whole-file quality VMAF 85.0 is below the target 90", 85) }.ProcessAsync(job, CancellationToken.None);

        Assert.Equal(JobState.Done, job.State);
        Assert.True(job.KeepVideo);
        Assert.Contains(log, l => l.Contains("encoding again at"));
        Assert.Contains(log, l => l.Contains("below the target 90: the video is kept as it is"));
        Assert.Equal(before, await VideoPackets(src));
        Assert.Equal("eng", Assert.Single((await Probe(src)).Audio).Language); // the dub still goes
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(src)!, "*any2hevc-tmp*"));
    }

    [Fact]
    public async Task VisibleDamage_OnACappedReEncode_IsLeftToTheAisAdvice()
    {
        // The damage the AI saw may be the card's decoding, which its advice can try another way (on the CPU): "kept as it
        // is" ended it there.
        var dir = TestEnv.NewDir("capdamage");
        var src = new MediaBuilder(dir).Seconds(8)
            .Video("testsrc2=s=320x240:r=25,noise=alls=12:allf=t", "libx265", "-pix_fmt", "yuv420p10le", "-preset", "medium", "-crf", "30",
                "-x265-params", "log-level=error")
            .Audio("aac", 2, "eng", "English")
            .Build("lib/Damage (2020)/Damage (2020).mkv");
        var s = TestEnv.FastSettings(Path.Combine(dir, "lib"));
        s.TargetVmaf = 99.5; // capped: a better setting would be bigger
        var job = new Job { Path = src, Root = s.Folders[0], Media = await Probe(src), OriginalLanguage = "eng" };
        var e = await Assert.ThrowsAsync<VisualCheckException>(() =>
            new Transcoder(s, EncoderKind.X265, _out.WriteLine, (_, _) => { })
            {
                FailKeptVideo = "The new file has 174 video packets, the original 189",
                FailCheck = _ => new VisualCheckException("The AI saw visible damage in the new file: blocks across the picture"),
            }.ProcessAsync(job, CancellationToken.None));

        Assert.DoesNotContain("kept as it is", e.Message);
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(src)!, "*any2hevc-tmp*"));
    }

    sealed class LookingAdvisor : IAdvisor
    {
        public bool Awake, CanWake, Damage;
        public int LooksAgain;
        public bool Ready => Awake;
        public bool Available => Awake || CanWake;
        public Task<ContentTune?> TuneAsync(IReadOnlyList<byte[]> frames, MediaInfo m, CancellationToken ct) => Task.FromResult<ContentTune?>(null);
        public Task<VisualVerdict?> VisualCheckAsync(IReadOnlyList<byte[]> pairs, CancellationToken ct) =>
            Task.FromResult<VisualVerdict?>(Damage ? new VisualVerdict(true, "major", "blocks across the picture") : new VisualVerdict(false, "none", ""));
        public Task<VisualVerdict?> LookAgainAsync(IReadOnlyList<byte[]> pairs, CancellationToken ct)
        {
            Interlocked.Increment(ref LooksAgain);
            return Available ? VisualCheckAsync(pairs, ct) : Task.FromResult<VisualVerdict?>(null); // as the Advisor: no answer
        }
        public Task<FailureFix?> AdviseAsync(string error, MediaInfo m, string file, string logTail, CancellationToken ct) => Task.FromResult<FailureFix?>(null);
        public Task<(string Language, double Confidence)?> GuessOriginalLanguageAsync(string file, IEnumerable<string> audioTracks, CancellationToken ct) =>
            Task.FromResult<(string, double)?>(null);
    }

    [Fact]
    public async Task MajorDamageTheAiSaw_EveryLaterTryOfTheFileWaitsForItsLook()
    {
        var dir = TestEnv.NewDir("look-sets");
        var src = new MediaBuilder(dir).Seconds(6).Build("lib/Movie.mkv");
        var before = FileStamp.Of(src);
        var s = TestEnv.FastSettings(Path.Combine(dir, "lib"));
        var job = new Job { Path = src, Root = s.Folders[0], Media = await Probe(src) };
        Job? saw = null;
        await Assert.ThrowsAsync<VisualCheckException>(() => new Transcoder(s, EncoderKind.X265, _out.WriteLine, (_, _) => { })
            { Advisor = new LookingAdvisor { Awake = true, Damage = true }, SawDamage = j => saw = j }.ProcessAsync(job, CancellationToken.None));
        Assert.True(job.Tweaks.LookAgain); // the advice's retry reuses the job
        Assert.Same(job, saw); // and the engine keeps it in the history at once: a stop or a restart doesn't forget it
        Assert.Equal(before, FileStamp.Of(src));
    }

    [Fact]
    public async Task AfterTheAiSawDamage_ATryWaitsForItsLook_AndOneItCanNeverLookAtIsKeptAsItIs()
    {
        // The AI saw major damage in a try; the advice's retry made the same file and, with the AI asleep at its look (it
        // sleeps 2 min after its last question), went in unlooked, the original deleted. Then an AI away for a while (a
        // failed wake's wait) failed the file for good, the hours of its retry thrown away.
        var dir = TestEnv.NewDir("look-again");
        var src = new MediaBuilder(dir).Seconds(6).Build("lib/Movie.mkv");
        var before = FileStamp.Of(src);
        var s = TestEnv.FastSettings(Path.Combine(dir, "lib"));
        var wait = Transcoder.LookWait;
        Transcoder.LookWait = TimeSpan.FromMilliseconds(200);
        try
        {
            // Never: no AI here, or the AI gone (the engine's, read live).
            foreach (var none in new IAdvisor?[] { null, new LookingAdvisor { Awake = true } })
            {
                var once = new Job { Path = src, Root = s.Folders[0], Media = await Probe(src), Tweaks = { LookAgain = true } };
                var e = await Assert.ThrowsAsync<NoLookException>(() =>
                    new Transcoder(s, EncoderKind.X265, _out.WriteLine, (_, _) => { }) { Advisor = none, AiOn = () => none is null }
                        .ProcessAsync(once, CancellationToken.None));
                Assert.Contains("kept as it is", e.Message);
                Assert.Equal(before, FileStamp.Of(src));
                Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(src)!, "*any2hevc-tmp*"));
            }

            // For now (asleep, and it can't wake): waited for, its checked file kept; it goes in once the AI looks.
            var ai = new LookingAdvisor();
            var job = new Job { Path = src, Root = s.Folders[0], Media = await Probe(src), Tweaks = { LookAgain = true } };
            var run = new Transcoder(s, EncoderKind.X265, _out.WriteLine, (_, _) => { }) { Advisor = ai }.ProcessAsync(job, CancellationToken.None);
            for (int i = 0; i < 2400 && Volatile.Read(ref ai.LooksAgain) < 2 && !run.IsCompleted; i++) await Task.Delay(50);
            Assert.False(run.IsCompleted);
            Assert.True(Volatile.Read(ref ai.LooksAgain) >= 2); // asked again after a wait
            Assert.Equal(before, FileStamp.Of(src));
            ai.CanWake = true; // woken for that look, which is clean: the file goes in
            await run.WaitAsync(TimeSpan.FromMinutes(2));
            Assert.Equal(JobState.Done, job.State);
        }
        finally { Transcoder.LookWait = wait; }
    }

    [Fact]
    public async Task AFileTheAiSawDamageIn_StartedWhileTheAiCouldntWake_WaitsForItsLook()
    {
        // Its job started while the AI couldn't wake (a failed wake's wait): it ran without the AI, hours of work for a film,
        // to fail at the look, though the AI could answer by then.
        var dir = TestEnv.NewDir("look-engine");
        var lib = Path.Combine(dir, "lib");
        new MediaBuilder(dir).Seconds(61).SmallVideo().Audio("aac", 2, "eng").Build("lib/Movie/Movie.mkv");
        var ai = new LookingAdvisor(); // asleep, and it can't wake
        using var engine = new Engine(TestEnv.FastSettings(lib), History.Load(Path.Combine(dir, "h.json")))
            { LogPath = Path.Combine(dir, "log.txt"), Advisor = ai };
        await engine.ScanAsync();
        var job = engine.Jobs.Single();
        job.Tweaks.LookAgain = true; // the AI saw damage in an earlier try
        var wait = Transcoder.LookWait;
        Transcoder.LookWait = TimeSpan.FromMilliseconds(200);
        try
        {
            var run = engine.RunAsync();
            for (int i = 0; i < 2400 && Volatile.Read(ref ai.LooksAgain) < 1 && !run.IsCompleted; i++) await Task.Delay(50);
            Assert.False(run.IsCompleted);
            ai.CanWake = true;
            await run.WaitAsync(TimeSpan.FromMinutes(2));
            Assert.Equal(JobState.Done, job.State);
        }
        finally { Transcoder.LookWait = wait; }
    }

    [Fact]
    public async Task AFileTheAiSawDamageIn_ItsLookFollowsTheEnginesAi_NotTheOneAtItsStart()
    {
        // The look read the job's own copy of the settings. Turned off while it waited, the AI was waited for a day (a worker,
        // the share's room and a local copy held). The engine's AI now, read live: gone while it waits, it ends.
        var dir = TestEnv.NewDir("look-off");
        var src = new MediaBuilder(dir).Seconds(61).SmallVideo().Audio("aac", 2, "eng").Build("lib/Movie/Movie.mkv");
        var before = FileStamp.Of(src);
        var s = TestEnv.FastSettings(Path.Combine(dir, "lib"));
        var ai = new LookingAdvisor(); // asleep, and it can't wake
        using var engine = new Engine(s, History.Load(Path.Combine(dir, "h.json"))) { LogPath = Path.Combine(dir, "log.txt"), Advisor = ai };
        await engine.ScanAsync();
        var job = engine.Jobs.Single();
        job.Tweaks.LookAgain = true; // the AI saw damage in an earlier try
        var wait = Transcoder.LookWait;
        Transcoder.LookWait = TimeSpan.FromMilliseconds(200);
        try
        {
            var run = engine.RunAsync();
            for (int i = 0; i < 2400 && Volatile.Read(ref ai.LooksAgain) < 2 && !run.IsCompleted; i++) await Task.Delay(50);
            Assert.False(run.IsCompleted); // its look waits for the AI
            engine.Advisor = null; // and the AI gone while it waits: it ends now, not after a day
            await run.WaitAsync(TimeSpan.FromMinutes(1));
            Assert.Equal(JobState.Failed, job.State); // the x264 clip's video can't be kept
            Assert.Contains("kept as it is", job.Status);
            Assert.Equal(before, FileStamp.Of(src));
        }
        finally { Transcoder.LookWait = wait; }
    }

    [Fact]
    public async Task AFileTheAiSawDamageIn_KeepsWaitingForItsLook_WhenTheAiIsTurnedOffAndOnAgain()
    {
        // The wait read his setting once per ask: off at one ask only (unticked and ticked again, or the AI restarted over two
        // Settings windows), the file failed for good ("kept as it is"), its hours of work thrown away, the AI on again.
        var dir = TestEnv.NewDir("look-toggle");
        var src = new MediaBuilder(dir).Seconds(6).Build("lib/Movie.mkv");
        var s = TestEnv.FastSettings(Path.Combine(dir, "lib"));
        var ai = new LookingAdvisor(); // asleep, and it can't wake
        var job = new Job { Path = src, Root = s.Folders[0], Media = await Probe(src), Tweaks = { LookAgain = true } };
        var wait = Transcoder.LookWait;
        Transcoder.LookWait = TimeSpan.FromMilliseconds(200);
        try
        {
            var run = new Transcoder(s, EncoderKind.X265, _out.WriteLine, (_, _) => { })
            {
                Advisor = ai,
                AiOn = () => Volatile.Read(ref ai.LooksAgain) != 2, // off from its 2nd unanswered ask to its 3rd: one check
            }.ProcessAsync(job, CancellationToken.None);
            for (int i = 0; i < 2400 && Volatile.Read(ref ai.LooksAgain) < 4 && !run.IsCompleted; i++) await Task.Delay(50);
            Assert.False(run.IsCompleted); // on again: still waiting for its look
            ai.CanWake = true; // woken for that look, which is clean: the file goes in
            await run.WaitAsync(TimeSpan.FromMinutes(2));
            Assert.Equal(JobState.Done, job.State);
        }
        finally { Transcoder.LookWait = wait; }
    }

    [Fact]
    public async Task AFileTheAiSawDamageIn_GetsItsLook_WhenTheAiIsOffOnlyAsItsTryReachesIt()
    {
        // The test before the pictures read his setting once: off just then (unticked and ticked again, or the AI restarted
        // over two Settings windows), the file failed for good ("kept as it is"), its hours of work thrown away, the AI on again.
        var dir = TestEnv.NewDir("look-toggle-first");
        var src = new MediaBuilder(dir).Seconds(6).Build("lib/Movie.mkv");
        var s = TestEnv.FastSettings(Path.Combine(dir, "lib"));
        var job = new Job { Path = src, Root = s.Folders[0], Media = await Probe(src), Tweaks = { LookAgain = true } };
        var ai = new LookingAdvisor { Awake = true }; // its look is clean
        System.Diagnostics.Stopwatch? off = null; // off for 100 ms from its first read
        var wait = Transcoder.LookWait;
        Transcoder.LookWait = TimeSpan.FromMilliseconds(200);
        try
        {
            await new Transcoder(s, EncoderKind.X265, _out.WriteLine, (_, _) => { })
            {
                Advisor = ai,
                AiOn = () => (off ??= System.Diagnostics.Stopwatch.StartNew()).ElapsedMilliseconds >= 100,
            }.ProcessAsync(job, CancellationToken.None); // threw NoLookException: the x264 clip's video can't be kept
            Assert.Equal(JobState.Done, job.State);
            Assert.Equal(1, ai.LooksAgain); // in after its look, not unlooked
        }
        finally { Transcoder.LookWait = wait; }
    }

    [Fact]
    public async Task AfterTheAiSawDamage_AVideoThatCanBeKept_GoesInAsItIs_WhenTheAiCantLook()
    {
        // A keepable HEVC 10-bit file whose re-encode the AI couldn't look at failed: worse than a second "major" verdict,
        // which keeps its video (no look needed) and does its tracks.
        var dir = TestEnv.NewDir("look-keep");
        var src = Hevc(dir, 14).Build("lib/Keep (2020)/Keep (2020).mkv");
        var before = await VideoPackets(src);
        var s = TestEnv.FastSettings(Path.Combine(dir, "lib"));
        s.TargetVmaf = 90; // re-encoded, not capped
        var job = new Job { Path = src, Root = s.Folders[0], Media = await Probe(src), OriginalLanguage = "eng", Tweaks = { LookAgain = true } };
        await new Transcoder(s, EncoderKind.X265, _out.WriteLine, (_, _) => { }).ProcessAsync(job, CancellationToken.None); // no AI here

        Assert.Equal(JobState.Done, job.State);
        Assert.True(job.KeepVideo);
        Assert.Equal(before, await VideoPackets(src));
        Assert.Equal("eng", Assert.Single((await Probe(src)).Audio).Language); // the dub still goes
    }

    [Fact]
    public async Task TheSecondTry_AfterDamageTheAiSaw_DoesntKeepTheFirstTrysWholeFileVmaf()
    {
        // The 3-steps-better second try kept the first try's whole-file VMAF: failing before its own check, it went into the
        // history and the tooltip as this try's.
        var dir = TestEnv.NewDir("second-numbers");
        var src = Hevc(dir, 14).Build("lib/Second (2020)/Second (2020).mkv"); // shrinks a lot: a second try has room
        var s = TestEnv.FastSettings(Path.Combine(dir, "lib"));
        s.TargetVmaf = 90;
        var log = new List<string>();
        var job = new Job { Path = src, Root = s.Folders[0], Media = await Probe(src), OriginalLanguage = "eng" };
        var e = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            new Transcoder(s, EncoderKind.X265, l => { lock (log) log.Add(l); _out.WriteLine(l); }, (_, _) => { })
            {
                Advisor = new LookingAdvisor { Awake = true, Damage = true },
                FailCheck = a => a == 2 ? new InvalidOperationException("broken") : null,
            }.ProcessAsync(job, CancellationToken.None));
        Assert.Equal("broken", e.Message);
        lock (log) Assert.Contains(log, l => l.Contains("encoding again at"));
        Assert.NotNull(job.Quality);
        Assert.Null(job.FullVmaf);
    }

    [Fact]
    public async Task ATryThatFailsBeforeItsOwnNumbers_DoesntKeepTheLastTrys()
    {
        // The AI's retry reuses the job: a try that failed before its own search or check kept the last try's quality and
        // whole-file VMAF, which went into the history and the tooltip as its own.
        var dir = TestEnv.NewDir("numbers-reset");
        var src = new MediaBuilder(dir).Seconds(6).Build("lib/Movie.mkv");
        var s = TestEnv.FastSettings(Path.Combine(dir, "lib"));
        var job = new Job { Path = src, Root = s.Folders[0], Media = await Probe(src), Quality = 31, Vmaf = 96.1, FullVmaf = 93.6 };
        await Assert.ThrowsAsync<NoRoomException>(() =>
            new Transcoder(s, EncoderKind.X265, _out.WriteLine, (_, _) => { }) { FreeSpace = _ => 0 }.ProcessAsync(job, CancellationToken.None));
        Assert.Null(job.Quality);
        Assert.Null(job.Vmaf);
        Assert.Null(job.FullVmaf);
    }

    [Fact]
    public async Task AnEarlierTrysCrop_IsntKept_WhenThisTryCropsNothing()
    {
        // The AI's retry reuses the job: its "no_crop" fix skips the crop check, and the earlier try's crop went into the
        // history as the new file's.
        var dir = TestEnv.NewDir("crop-reset");
        var src = new MediaBuilder(dir).Seconds(6).Build("lib/Movie.mkv");
        var s = TestEnv.FastSettings(Path.Combine(dir, "lib"));
        var job = new Job { Path = src, Root = s.Folders[0], Media = await Probe(src), Crop = "320x200", Tweaks = { NoCrop = true } };
        await new Transcoder(s, EncoderKind.X265, _out.WriteLine, (_, _) => { }).ProcessAsync(job, CancellationToken.None);
        Assert.Equal(JobState.Done, job.State);
        Assert.Null(job.Crop);
    }

    [Fact]
    public async Task SourceThatNoSettingCanShrink_IsKeptAsItIs_WithNoEncode()
    {
        // So efficient that even the lowest quality on offer comes out bigger: before, that "capped" encode replaced it.
        var dir = TestEnv.NewDir("noshrink");
        var src = new MediaBuilder(dir).Video("testsrc2=s=320x240:r=25", "libx264", "-pix_fmt", "yuv420p", "-crf", "40", "-preset", "veryslow")
            .Audio("aac", 2, "eng").Build("lib/Tiny (2020)/Tiny (2020).mkv");
        var before = FileStamp.Of(src);
        var s = TestEnv.FastSettings(Path.Combine(dir, "lib"));
        var log = new List<string>();
        var job = new Job { Path = src, Root = s.Folders[0], Media = await Probe(src), OriginalLanguage = "eng" };
        var e = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            new Transcoder(s, EncoderKind.X265, l => { log.Add(l); _out.WriteLine(l); }, (_, _) => { }).ProcessAsync(job, CancellationToken.None));

        Assert.Contains("bigger than the original", e.Message);
        Assert.False(Engine.DriveFailed(e, job));
        Assert.DoesNotContain(log, l => l.Contains("full-file check")); // no encode
        Assert.Equal(before, FileStamp.Of(src));
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(src)!, "*any2hevc-tmp*"));
    }

    [Fact]
    public async Task KeptVideo_WhoseDriveFailsDuringItsCheck_IsNotReEncoded()
    {
        // A read cut off while the copy was checked is the drive's fault: the job ends for the engine to call "not reachable"
        // and try again later, not hours of a capped re-encode that loses picture.
        var dir = TestEnv.NewDir("keepdrive");
        var src = Efficient(dir).Build("lib/Drive (2020)/Drive (2020).mkv");
        var before = FileStamp.Of(src);
        var s = TestEnv.FastSettings(Path.Combine(dir, "lib"));
        s.TargetVmaf = 99.5;
        var log = new List<string>();
        var job = new Job { Path = src, Root = s.Folders[0], Media = await Probe(src), OriginalLanguage = "eng" };
        const string readError = "Couldn't read the files to the end (is the drive or network OK?): Error during demuxing: Input/output error";
        var e = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            new Transcoder(s, EncoderKind.X265, l => { log.Add(l); _out.WriteLine(l); }, (_, _) => { }) { FailKeptVideo = readError }
                .ProcessAsync(job, CancellationToken.None));

        Assert.True(Engine.DriveFailed(e, job));
        Assert.DoesNotContain(log, l => l.Contains("re-encoding it instead"));
        Assert.Equal(before, FileStamp.Of(src));
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(src)!, "*any2hevc-tmp*"));
    }

    [Fact]
    public void TestEncodes_AreCappedAtTheSamplesOwnBytes_NotTheWholeFilesRate()
    {
        // Samples run richer than the file's average (they skip its quiet first and last 5%). Capped at the whole file's rate,
        // a test 8% smaller than the very frames it encoded counted as bigger, so the file kept its video for nothing.
        double origVideo = Math.Min(1000.0 / 10 * 3600, 300_000); // the samples' rate over the hour, clamped to the file's size
        Assert.Equal(1000, Transcoder.MaxTestBytes(1000, 10, origVideo, 3600));
        Assert.Equal(500, Transcoder.MaxTestBytes(0, 10, 180_000, 3600)); // lossless samples: the original's video rate
    }

    [Fact]
    public async Task StrongDarkScenes_Runs()
    {
        var dir = TestEnv.NewDir("dark");
        var src = new MediaBuilder(dir).Seconds(6)
            .Video("testsrc2=s=320x240:r=25,eq=brightness=-0.35", "libx264", "-pix_fmt", "yuv420p", "-preset", "ultrafast")
            .Build("lib/Night.mkv");
        var s = TestEnv.FastSettings(Path.Combine(dir, "lib"));
        s.DarkScenes = DarkSceneProtection.Strong;
        var job = await Run(src, s);
        Assert.Equal(JobState.Done, job.State);
    }

    [Fact]
    public async Task Cancel_LeavesOriginalAndNoTempFiles()
    {
        var dir = TestEnv.NewDir("cancel");
        var src = new MediaBuilder(dir).Seconds(30).Video("testsrc2=s=640x480:r=25", "libx264", "-preset", "ultrafast", "-pix_fmt", "yuv420p")
            .Audio("aac", 2, "eng").Build("lib/Long.mkv");
        long size = new FileInfo(src).Length;
        var s = TestEnv.FastSettings(Path.Combine(dir, "lib"));
        s.X265Preset = "slow";
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(4));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Run(src, s, ct: cts.Token));
        Assert.True(File.Exists(src));
        Assert.Equal(size, new FileInfo(src).Length);
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(src)!, "*any2hevc-tmp*"));
    }

    [Fact]
    public async Task ExistingTargetName_FailsWithoutTouchingAnything()
    {
        var dir = TestEnv.NewDir("collision");
        var src = new MediaBuilder(dir).Seconds(4).Build("lib/Same.mp4");
        File.WriteAllText(Path.Combine(dir, "lib", "Same.mkv"), "someone else's file");
        await Assert.ThrowsAsync<InvalidOperationException>(() => Run(src, TestEnv.FastSettings(Path.Combine(dir, "lib"))));
        Assert.True(File.Exists(src));
        Assert.Equal("someone else's file", File.ReadAllText(Path.Combine(dir, "lib", "Same.mkv")));
    }

    [Fact]
    public async Task AllZeroFile_IsCalledEmpty_OtherUnreadableFilesAreNot()
    {
        var dir = TestEnv.NewDir("zeros");
        var zeros = Path.Combine(dir, "Gintama - 001.mkv");
        File.WriteAllBytes(zeros, new byte[5 << 20]); // a download that was never filled in
        InvalidOperationException e = await Assert.ThrowsAsync<EmptyFileException>(() => Probe(zeros));
        Assert.Equal("The file is empty (only zero bytes): download it again", e.Message);

        var junk = new byte[5 << 20];
        "not a video file"u8.CopyTo(junk);
        var broken = Path.Combine(dir, "Broken.mkv");
        File.WriteAllBytes(broken, junk);
        e = await Assert.ThrowsAsync<InvalidOperationException>(() => Probe(broken));
        Assert.StartsWith("ffprobe: ", e.Message);
    }
}

/// <summary>NVENC jobs decode on the graphics card; what it can't decode, the CPU does.</summary>
[Collection("ffmpeg")]
public class GpuDecodeTests
{
    readonly ITestOutputHelper _out;
    public GpuDecodeTests(ITestOutputHelper output)
    {
        _out = output;
        TestEnv.Init();
    }

    [Fact]
    public void PlainVideo_GoesFromTheDecoderToNvencOnTheCard()
    {
        var s = new AppSettings();
        var m = new MediaInfo { Width = 1920, Height = 1080, VideoCodec = "h264", PixFmt = "yuv420p", ColorRange = "tv", Duration = 100 };
        var job = new Job { Path = "in.mkv", Root = ".", Media = m, Plan = TrackPlanner.Plan(m, "eng", s.Rules) };
        var t = new Transcoder(s, EncoderKind.Nvenc, _ => { }, (_, _) => { });
        string After(List<string> a, string option) => a[a.LastIndexOf(option) + 1];

        var gpu = t.EncodeArgs(job, 24, false, "out.mkv", true);
        Assert.Equal(new[] { "-hwaccel", "cuda", "-hwaccel_output_format", "cuda", "-i" }, gpu.SkipWhile(x => x != "-hwaccel").Take(5));
        Assert.Equal("scale_cuda=format=p010le", After(gpu, "-filter:v:0"));
        Assert.Equal("cuda", After(gpu, "-pix_fmt:v:0"));

        var cpu = t.EncodeArgs(job, 24, false, "out.mkv", false);
        Assert.DoesNotContain("-hwaccel", cpu);
        Assert.DoesNotContain("-filter:v:0", cpu);
        Assert.Equal("p010le", After(cpu, "-pix_fmt:v:0"));

        // The check during the encode: the encoder's frames split two ways, the check's copy brought to the PC's memory at once
        // (left on the card, frames waiting for the check filled it), the new picture read back once on the card.
        var c = new InlineCheck("v.json", "p.log", 64, 480, 270);
        var inl = t.EncodeArgs(job, 24, false, "out.mkv", true, c);
        Assert.DoesNotContain("-filter:v:0", inl);
        Assert.Equal("[0:0]scale_cuda=format=p010le,split[e][x];[x]hwdownload,format=p010le[c]", inl[inl.IndexOf("-filter_complex") + 1]);
        Assert.Equal("[e]", inl[inl.IndexOf("-map") + 1]);
        Assert.Equal("cuda", After(inl, "-pix_fmt:v:0"));
        Assert.Equal(new[] { "-c:v", "hevc_cuvid", "-dec", "0:0", "-filter_complex" }, inl.Skip(inl.IndexOf("out.mkv") + 1).Take(5));
        Assert.DoesNotContain("-resize", inl);
        // One CUDA context for the decoder, the encoder, the read-back and the scaling on the card.
        Assert.Equal(new[] { "-init_hw_device", "cuda=cu", "-filter_hw_device", "cu", "-hwaccel", "cuda", "-hwaccel_output_format", "cuda", "-hwaccel_device", "cu", "-i", "in.mkv" },
            inl.SkipWhile(x => x != "-init_hw_device").Take(12));
        var graph = After(inl, "-filter_complex");
        const string sel64 = "select='lt(mod(n+1\\,64)\\,3)'";
        Assert.Contains(sel64, graph);
        Assert.Contains("log_path='v.json'", graph);
        // The frames become planar only after select: before, ffmpeg converted every 4K frame first (30 ms of CPU a frame, not 6).
        // A second a frame: at the file's own rate this clock fell behind the picture and held the made subtitles back.
        Assert.Contains($"[dec:0]settb=1/1000000,setpts=N*1000000,split[d0][d1];[d0]{sel64},format=p010le,format=yuv420p10le[d]", graph);
        Assert.Contains($"[c]settb=1/1000000,setpts=N*1000000,split[s][p];[s]{sel64},format=p010le,format=yuv420p10le[r]", graph);
        // Every frame, both sides made small alike by the CPU, one pixel of each block: nothing goes back to the card.
        const string small = "scale=480:270:flags=neighbor,format=yuv420p10le";
        Assert.Contains($"[d1]{small}[dd];[p]{small}[pp];[dd][pp]psnr=shortest=1:stats_file='p.log'[vp]", graph);
        Assert.DoesNotContain("hwupload", graph);
        Assert.DoesNotContain("scale_cuda", graph);
        var cpuInl = t.EncodeArgs(job, 24, false, "out.mkv", false, c);
        Assert.Equal("[0:0]null,split[e][c]", cpuInl[cpuInl.IndexOf("-filter_complex") + 1]);
        Assert.Equal(graph, After(cpuInl, "-filter_complex"));
        // Decoding on the CPU, the encoder and the read-back share one CUDA context (3.0 GB on the card for 4K, else 2.2).
        Assert.Equal(new[] { "-init_hw_device", "cuda=cu", "-filter_hw_device", "cu", "-i", "in.mkv" }, cpuInl.SkipWhile(x => x != "-init_hw_device").Take(6));
        Assert.DoesNotContain("-init_hw_device", t.EncodeArgs(job, 24, false, "out.mkv", false));

        // Where the card makes the encoder's frames small as the CPU makes the new picture's, only the small ones and the scored
        // ones come to the PC's memory (a 4K frame is 18.5 MB); on the CPU's chain it changes nothing.
        var small2 = t.EncodeArgs(job, 24, false, "out.mkv", true, c with { SmallOnCard = true });
        Assert.Equal("[0:0]scale_cuda=format=p010le,split[e][x];[x]settb=1/1000000,setpts=N*1000000,split[xs][xp];" +
                     $"[xs]{sel64},hwdownload,format=p010le[s];[xp]scale_cuda=480:270:interp_algo=nearest,hwdownload,format=p010le[p]",
            small2[small2.IndexOf("-filter_complex") + 1]);
        var sg = After(small2, "-filter_complex");
        // Numbered in the encode's graph, they come over in its output's time base (frame 1 at 1.001 s): back to whole seconds.
        const string reclock = "settb=1/1000000,setpts=round(PTS*TB)*1000000";
        Assert.Contains($"[dec:0]settb=1/1000000,setpts=N*1000000,split[d0][d1];[d0]{sel64},format=p010le,format=yuv420p10le[d];[s]{reclock},format=p010le,format=yuv420p10le[r];", sg);
        Assert.Contains($"[d1]{small}[dd];[p]{reclock},format=yuv420p10le[pp];[dd][pp]psnr=shortest=1:stats_file='p.log'[vp]", sg);
        Assert.DoesNotContain("[c]", sg);
        Assert.Equal(cpuInl, t.EncodeArgs(job, 24, false, "out.mkv", false, c with { SmallOnCard = true }));

        // The check's read-backs decode on the card: not when he turned that off.
        Assert.NotNull(t.Inline(m, "."));
        Assert.Null(new Transcoder(new AppSettings { GpuDecode = false }, EncoderKind.Nvenc, _ => { }, (_, _) => { }).Inline(m, "."));

        // A test encode scores itself: the chain's frames split between the encoder and the score, the new picture read back.
        var test = t.TestArgs(m, "s.mkv", 30, "t.mkv", "t.json", true);
        Assert.Equal(new[] { "-init_hw_device", "cuda=cu", "-hwaccel", "cuda", "-hwaccel_output_format", "cuda", "-hwaccel_device", "cu", "-i", "s.mkv" },
            test.SkipWhile(x => x != "-init_hw_device").Take(10));
        Assert.Equal("[0:v:0]scale_cuda=format=p010le,split[e][r]", test[test.IndexOf("-filter_complex") + 1]);
        Assert.Equal("[e]", test[test.IndexOf("-map") + 1]);
        Assert.DoesNotContain("-filter:v:0", test);
        Assert.Equal(new[] { "-c:v", "hevc_cuvid", "-dec", "0:0" }, test.Skip(test.IndexOf("t.mkv") + 1).Take(4));
        var tg = After(test, "-filter_complex");
        var selTest = $"select='lt(mod(n+1\\,{Transcoder.TestEvery})\\,3)'";
        Assert.Contains("n_subsample=3", tg);
        Assert.Contains("log_path='t.json'", tg);
        Assert.Contains($"[dec:0]settb=1/1000000,setpts=N*41667,{selTest},format=p010le,format=yuv420p10le[d]", tg);
        Assert.Contains($"{selTest},hwdownload,format=p010le,format=yuv420p10le[rr]", tg);
        var cpuTest = t.TestArgs(m, "s.mkv", 30, "t.mkv", "t.json", false);
        Assert.DoesNotContain("-hwaccel", cpuTest);
        Assert.Equal("[0:v:0]null,split[e][r]", cpuTest[cpuTest.IndexOf("-filter_complex") + 1]);
        Assert.DoesNotContain("hwdownload", After(cpuTest, "-filter_complex"));
        Assert.Contains($"{selTest},format=p010le,format=yuv420p10le[rr]", After(cpuTest, "-filter_complex"));
    }

    [Fact]
    public async Task Nvenc_DecodesOnTheCard_AndOnTheCpuWhatTheCardCant()
    {
        if (!await Encoders.WorksAsync(EncoderKind.Nvenc)) return; // no NVIDIA card here: nothing to test
        var dir = TestEnv.NewDir("gpudecode");
        var s = TestEnv.FastSettings(Path.Combine(dir, "lib"));
        async Task<string> Run(string path)
        {
            var log = new System.Text.StringBuilder();
            var job = new Job { Path = path, Root = s.Folders[0], Media = await MediaInfo.ProbeAsync(path, default), OriginalLanguage = "eng" };
            await new Transcoder(s, EncoderKind.Nvenc, l => { _out.WriteLine(l); log.AppendLine(l); }, (_, _) => { }).ProcessAsync(job, default);
            Assert.Equal(JobState.Done, job.State);
            return log.ToString();
        }

        Assert.DoesNotContain("GPU decoding failed", await Run(new MediaBuilder(dir).Seconds(6).Audio("aac", 2, "eng").Build("lib/Plain.mkv")));
        // DivX 3: the card has no decoder for it.
        var divx = new MediaBuilder(dir).Seconds(6).Video("testsrc2=s=320x240:r=25", "msmpeg4", "-pix_fmt", "yuv420p", "-q:v", "4").Build("lib/Old.avi");
        Assert.Contains("GPU decoding failed", await Run(divx));
    }

    [Fact]
    public async Task BlackBars_AreCroppedByTheCardsDecoder_SoTheFramesStayOnTheCard()
    {
        if (!await Encoders.WorksAsync(EncoderKind.Nvenc)) return; // no NVIDIA card here: nothing to test
        var dir = TestEnv.NewDir("cardcrop");
        var s = TestEnv.FastSettings(Path.Combine(dir, "lib"));
        s.CropBlackBars = true;
        // A 2.4:1 film in a 16:9 frame, HEVC 10-bit like his.
        var src = new MediaBuilder(dir).Seconds(6).Video("testsrc2=s=1280x528:r=24,pad=1280:720:0:96:black", "libx265",
            "-pix_fmt", "yuv420p10le", "-b:v", "3M", "-x265-params", "log-level=error").Audio("aac", 2, "eng").Build("lib/Bars.mkv");
        var orig = Path.Combine(dir, "orig.mkv");
        File.Copy(src, orig); // the new file takes its place
        var runs = new System.Collections.Concurrent.ConcurrentQueue<List<string>>();
        Tools.Started = p => runs.Enqueue(p.StartInfo.ArgumentList.ToList());
        var log = new System.Text.StringBuilder();
        var job = new Job { Path = src, Root = s.Folders[0], Media = await MediaInfo.ProbeAsync(src, default), OriginalLanguage = "eng" };
        try { await new Transcoder(s, EncoderKind.Nvenc, l => { _out.WriteLine(l); log.AppendLine(l); }, (_, _) => { }).ProcessAsync(job, default); }
        finally { Tools.Started = null; }
        Assert.Equal(JobState.Done, job.State);
        Assert.Contains("black bars: cropping 1280x720 to 1280x528 (left 0, top 96)", log.ToString());

        // The decoder crops (top x bottom x left x right) and the frames go to NVENC on the card, in the test encodes too.
        var encodes = runs.Where(a => a.Contains("hevc_nvenc")).ToList();
        var encode = Assert.Single(encodes, a => a.Contains(src));
        Assert.Equal(new[] { "-hwaccel", "cuda", "-hwaccel_output_format", "cuda", "-c:V", "hevc_cuvid", "-crop", "96x96x0x0", "-hwaccel_device", "cu", "-i", src },
            encode.SkipWhile(x => x != "-hwaccel").Take(12));
        Assert.StartsWith("[0:0]scale_cuda=format=p010le,split[e][x]", encode[encode.IndexOf("-filter_complex") + 1]);
        Assert.DoesNotContain(encode, a => a.Contains("crop="));
        var tests = encodes.Where(a => a.Any(x => x.EndsWith("samples.mkv"))).ToList();
        Assert.NotEmpty(tests);
        Assert.All(tests, a => Assert.Equal("96x96x0x0", a[a.IndexOf("-crop") + 1]));

        // The very picture the CPU's crop makes (a wrong window would score far lower).
        var output = job.NewPath!;
        var probe = await MediaInfo.ProbeAsync(output, default);
        Assert.Equal((1280, 528), (probe.Width, probe.Height));
        var r = await Tools.RunAsync(Tools.FFmpeg!, new[] { "-hide_banner", "-nostdin", "-i", output, "-i", orig, "-lavfi",
            "[1:v]crop=1280:528:0:96,format=yuv420p10le[r];[0:v]format=yuv420p10le[d];[d][r]psnr", "-f", "null", "-" }, default);
        var db = double.Parse(System.Text.RegularExpressions.Regex.Match(r.StdErr, @"average:([\d.]+)").Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture);
        _out.WriteLine($"PSNR against the CPU's crop: {db:0.0} dB");
        Assert.True(db > 25, $"{db:0.0} dB");
    }

    [Fact]
    public async Task Hdr10WithBlackBars_KeepsItsMetadata_OnNvenc()
    {
        if (!await Encoders.WorksAsync(EncoderKind.Nvenc)) return; // no NVIDIA card here: nothing to test
        var dir = TestEnv.NewDir("hdrbars");
        var s = TestEnv.FastSettings(Path.Combine(dir, "lib"));
        s.CropBlackBars = true;
        // Like Dune on his NAS: the HDR10 metadata in the picture only (x265's SEI), none in the container.
        var src = new MediaBuilder(dir).Seconds(6)
            .Video("testsrc2=s=1280x528:r=24,pad=1280:720:0:96:black,setparams=color_primaries=bt2020:color_trc=smpte2084:colorspace=bt2020nc",
                "libx265", "-pix_fmt", "yuv420p10le", "-b:v", "3M", "-x265-params", "log-level=error:colorprim=bt2020:transfer=smpte2084:colormatrix=bt2020nc:" +
                "master-display=G(13250,34500)B(7500,3000)R(34000,16000)WP(15635,16450)L(10000000,50):max-cll=1000,400:hdr10=1:repeat-headers=1",
                "-color_primaries", "bt2020", "-color_trc", "smpte2084", "-colorspace", "bt2020nc")
            .Audio("aac", 2, "eng").Build("lib/HDR Bars.mkv");
        var m = await MediaInfo.ProbeAsync(src, default);
        Assert.True(m.HasMasteringDisplay && m.HasContentLight);
        var runs = new System.Collections.Concurrent.ConcurrentQueue<List<string>>();
        Tools.Started = p => runs.Enqueue(p.StartInfo.ArgumentList.ToList());
        var log = new System.Text.StringBuilder();
        var job = new Job { Path = src, Root = s.Folders[0], Media = m, OriginalLanguage = "eng" };
        try { await new Transcoder(s, EncoderKind.Nvenc, l => { _out.WriteLine(l); log.AppendLine(l); }, (_, _) => { }).ProcessAsync(job, default); }
        finally { Tools.Started = null; }
        Assert.Equal(JobState.Done, job.State);
        Assert.Contains("black bars: cropping 1280x720 to 1280x528", log.ToString());
        Assert.DoesNotContain(runs, a => a.Contains("-crop")); // cropped on the CPU: the card's decoder would drop the metadata
        var o = await MediaInfo.ProbeAsync(job.NewPath!, default);
        Assert.Equal((1280, 528), (o.Width, o.Height));
        Assert.True(o.HasMasteringDisplay);
        Assert.True(o.HasContentLight);
    }

    [Fact]
    public async Task CheckDuringTheEncode_MakesTheEncodersFramesSmallOnTheCard_WhereItPicksTheCpusPixels()
    {
        if (!await Encoders.WorksAsync(EncoderKind.Nvenc)) return; // no NVIDIA card here: nothing to test
        // The card's nearest pixel and the CPU's are the same pixel for most sizes, not all.
        Assert.True(await Transcoder.SmallOnCardAsync(3840, 1608, 480, 200));
        Assert.True(await Transcoder.SmallOnCardAsync(1920, 1080, 480, 270));
        Assert.False(await Transcoder.SmallOnCardAsync(3832, 2068, 480, 258));

        var dir = TestEnv.NewDir("smallcard");
        var s = TestEnv.FastSettings(Path.Combine(dir, "lib"));
        s.Encoder = EncoderKind.Nvenc;
        // At 23.976 fps: the check's frames, numbered in the encode's graph, come over at 1.001 s apart (at 24, exactly 1).
        var src = new MediaBuilder(dir).Seconds(6).Video("testsrc2=s=1920x1080:r=24000/1001", "libx265", "-preset", "ultrafast", "-pix_fmt", "yuv420p10le",
            "-b:v", "4M", "-x265-params", "log-level=error").Audio("aac", 2, "eng").Build("lib/Small.mkv");
        var runs = new System.Collections.Concurrent.ConcurrentQueue<List<string>>();
        Tools.Started = p => runs.Enqueue(p.StartInfo.ArgumentList.ToList());
        var log = new System.Text.StringBuilder();
        var job = new Job { Path = src, Root = s.Folders[0], Media = await MediaInfo.ProbeAsync(src, default), OriginalLanguage = "eng" };
        try { await new Transcoder(s, EncoderKind.Nvenc, l => { _out.WriteLine(l); log.AppendLine(l); }, (_, _) => { }).ProcessAsync(job, default); }
        finally { Tools.Started = null; }
        Assert.Equal(JobState.Done, job.State);
        var encode = Assert.Single(runs, a => a.Contains("hevc_nvenc") && a.Contains("[e]") && !a.Any(x => x.EndsWith("samples.mkv")));
        Assert.Contains("[xp]scale_cuda=480:270:interp_algo=nearest,hwdownload,format=p010le[p]", encode[encode.IndexOf("-filter_complex") + 1]);
        // Every frame compared, and the same pixels on both sides (a pixel off would score far lower than a clean encode does).
        var line = Assert.Single(log.ToString().Split('\n'), l => l.Contains("full-file check during the encode"));
        var worst = double.Parse(System.Text.RegularExpressions.Regex.Match(line, @"worst half second PSNR ([\d.]+) dB").Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture);
        Assert.True(worst > 35, line);
        // The new picture decoded as it was written: the check after reads it packet by packet, not decoded a third time.
        Assert.Contains(runs, a => a.Contains("0:a?") && a.IndexOf("-c:v") is var i && i >= 0 && a[i + 1] == "copy");
    }

    [Fact]
    public async Task Sharpening8Bit_RunsOnTheCard_AndOnTheCpuWhereTheCardCant()
    {
        if (!await Encoders.WorksAsync(EncoderKind.Nvenc)) return; // no NVIDIA card here: nothing to test
        var dir = TestEnv.NewDir("cardsharpen");
        var s = TestEnv.FastSettings(Path.Combine(dir, "lib"));
        s.Sharpen = true;
        async Task<(Job Job, string Log, List<List<string>> Runs)> Run(string name)
        {
            var src = new MediaBuilder(dir).Seconds(6).Audio("aac", 2, "eng").Build($"lib/{name}.mkv"); // H.264 8-bit
            var runs = new System.Collections.Concurrent.ConcurrentQueue<List<string>>();
            Tools.Started = p => runs.Enqueue(p.StartInfo.ArgumentList.ToList());
            var log = new System.Text.StringBuilder();
            var job = new Job { Path = src, Root = s.Folders[0], Media = await MediaInfo.ProbeAsync(src, default), OriginalLanguage = "eng" };
            try { await new Transcoder(s, EncoderKind.Nvenc, l => { _out.WriteLine(l); log.AppendLine(l); }, (_, _) => { }).ProcessAsync(job, default); }
            finally { Tools.Started = null; }
            Assert.Equal(JobState.Done, job.State);
            return (job, log.ToString(), runs.ToList());
        }

        // OpenCL sharpens on the card; its frames come back to the PC's memory for NVENC (which takes them from there with
        // the one CUDA context) and the check. No CUDA context of the filters' own (one each was ~0.4 GB on the card).
        var (_, log, runs) = await Run("Card");
        Assert.Contains("sharpening 5% on the graphics card", log);
        var encode = Assert.Single(runs, a => a.Contains("hevc_nvenc") && a.Contains("[e]") && !a.Any(x => x.EndsWith("samples.mkv")));
        Assert.Equal(Encoders.OpenClFilterDevice, encode.SkipWhile(x => x != "-init_hw_device").Take(4));
        Assert.Contains("cuda=cu", encode);
        Assert.DoesNotContain("cu", encode.Where((x, i) => i > 0 && encode[i - 1] == "-filter_hw_device"));
        Assert.Equal($"[0:0]{Transcoder.SharpenOnCard},split[e][c]", encode[encode.IndexOf("-filter_complex") + 1]);
        Assert.Equal("p010le", encode[encode.LastIndexOf("-pix_fmt:v:0") + 1]);
        Assert.All(runs, a => Assert.DoesNotContain(a, x => x.Contains("hwupload_cuda")));
        Assert.All(runs.Where(a => a.Contains("hevc_nvenc")), a => Assert.Contains(a, x => x.Contains("unsharp_opencl")));

        // The card's OpenCL test failed: the CPU sharpens.
        var was = Transcoder._openCl;
        Transcoder._openCl = Task.FromResult(false);
        try
        {
            (_, log, runs) = await Run("NoOpenCl");
            Assert.DoesNotContain("on the graphics card", log);
            Assert.All(runs, a => Assert.DoesNotContain(a, x => x.Contains("opencl")));
            Assert.Contains(runs, a => a.Contains("hevc_nvenc") && a.Any(x => x.Contains("unsharp=luma_msize_x=5")));
        }
        finally { Transcoder._openCl = was; }

        // A file whose runs fail with the card's sharpening (the test passed): sharpened on the CPU, and converted.
        var device = Encoders.OpenClFilterDevice[1];
        Encoders.OpenClFilterDevice[1] = "opencl=ocl:,platform_vendor=NoSuchVendor";
        Transcoder._openCl = Task.FromResult(true);
        try
        {
            (_, log, runs) = await Run("Fails");
            Assert.Contains("sharpening on the graphics card failed, the CPU sharpens this file instead", log);
            Assert.DoesNotContain("GPU decoding failed", log); // ffmpeg named OpenCL: the card still decodes
            var last = runs.Last(a => a.Contains("hevc_nvenc") && !a.Any(x => x.EndsWith("samples.mkv")));
            Assert.Contains(last, x => x.Contains("unsharp=luma_msize_x=5"));
            Assert.DoesNotContain(last, x => x.Contains("opencl"));
        }
        finally { Encoders.OpenClFilterDevice[1] = device; Transcoder._openCl = was; }
    }
}

[CollectionDefinition("ffmpeg", DisableParallelization = true)]
public class FfmpegCollection { }
