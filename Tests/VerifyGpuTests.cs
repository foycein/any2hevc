using Xunit;
using Xunit.Abstractions;

namespace Any2Hevc.Tests;

/// <summary>
/// The verifier with GPU decoding, and for Dolby Vision 5 originals converted to HDR10: it scores against the mapped
/// picture and catches a file made without the mapping (VMAF alone rates that purple picture as perfect).
/// </summary>
[Collection("ffmpeg")]
public class VerifyGpuTests
{
    readonly ITestOutputHelper _out;
    readonly List<string> _log = new();
    public VerifyGpuTests(ITestOutputHelper output)
    {
        _out = output;
        TestEnv.Init();
    }

    Verifier V(AppSettings s) => new(s, EncoderKind.Nvenc, l => { _log.Add(l); _out.WriteLine(l); }, (_, _) => { });

    static async Task<bool> HaveNvidia() => await Encoders.WorksAsync(EncoderKind.Nvenc);

    async Task<(Job Job, string Output, AppSettings S)> Encoded(string dir, Func<MediaBuilder, MediaBuilder> make)
    {
        var src = make(new MediaBuilder(dir)).Build("lib/Source.mkv");
        var s = TestEnv.FastSettings(Path.Combine(dir, "lib"));
        var job = new Job { Path = src, Root = s.Folders[0], Media = await MediaInfo.ProbeAsync(src, default), OriginalLanguage = "eng" };
        job.Plan = TrackPlanner.Plan(job.Media, "eng", s.Rules);
        var output = Path.Combine(dir, "encoded.mkv");
        MediaBuilder.Run(new[] { "-y" }.Concat(new Transcoder(s, EncoderKind.X265, _ => { }, (_, _) => { }).EncodeArgs(job, 24, false, output, false).Skip(5)));
        return (job, output, s);
    }

    [Fact]
    public async Task Nvenc_GrainySource_IsNotHeldNear20Mbps()
    {
        // Left to itself NVENC held every encode near 20 Mbps, whatever the CQ: grainy 4K films never reached the target.
        if (!await HaveNvidia()) return;
        var dir = TestEnv.NewDir("nvenc-peak");
        var src = new MediaBuilder(dir).Seconds(3).Video("testsrc2=s=1920x1080:r=24,noise=alls=40:allf=t", "libx264",
            "-preset", "ultrafast", "-crf", "16", "-pix_fmt", "yuv420p").Build("lib/Grain.mkv");
        var s = TestEnv.FastSettings(Path.Combine(dir, "lib"));
        var job = new Job { Path = src, Root = s.Folders[0], Media = await MediaInfo.ProbeAsync(src, default), OriginalLanguage = "eng" };
        job.Plan = TrackPlanner.Plan(job.Media, "eng", s.Rules);
        var output = Path.Combine(dir, "encoded.mkv");
        MediaBuilder.Run(new[] { "-y" }.Concat(new Transcoder(s, EncoderKind.Nvenc, _ => { }, (_, _) => { }).EncodeArgs(job, 16, false, output, false).Skip(5)));
        double mbps = new FileInfo(output).Length * 8 / (await MediaInfo.ProbeAsync(output, default)).Duration / 1e6;
        _out.WriteLine($"source {job.Media.Size * 8 / job.Media.Duration / 1e6:0} Mbps, NVENC CQ 16 {mbps:0} Mbps");
        Assert.True(mbps > 30, $"{mbps:0.0} Mbps");
    }

    [Fact]
    public void Nvenc_PeakRate_FitsFfmpegsBufferSize()
    {
        // ffmpeg's buffer size is a 32-bit number: twice the peak of a lossless source's rate would overflow it.
        var a = Encoders.VideoArgs(EncoderKind.Nvenc, 20, new AppSettings(), new MediaInfo { VideoBitrate = 3_000_000_000 });
        Assert.True(long.Parse(a[a.IndexOf("-bufsize:v:0") + 1]) <= int.MaxValue);
        var slow = Encoders.VideoArgs(EncoderKind.Nvenc, 20, new AppSettings(), new MediaInfo { VideoBitrate = 2_000_000 });
        Assert.Equal("20000000", slow[slow.IndexOf("-maxrate:v:0") + 1]); // never below what NVENC allowed itself before
    }

    [Fact]
    public async Task GpuDecode_CleanFilePasses_WithoutFallingBack()
    {
        if (!await HaveNvidia()) return;
        var (job, output, s) = await Encoded(TestEnv.NewDir("gpu-ok"), b => b.Seconds(6).Audio("aac", 2, "eng").Srt("eng"));
        Assert.True(s.GpuDecode);
        var verdict = await V(s).VerifyAsync(job, output, null, 320, 240, default);
        Assert.True(verdict.FullVmaf > 80);
        Assert.True(verdict.Frames >= 149);
        Assert.DoesNotContain(_log, l => l.Contains("GPU decoding"));
    }

    [Fact]
    public async Task GpuDecode_CorruptedFileIsCaught()
    {
        if (!await HaveNvidia()) return;
        var (job, output, s) = await Encoded(TestEnv.NewDir("gpu-corrupt"), b => b.Seconds(8).Video("testsrc2=s=320x240:r=25,noise=alls=20:allf=t").Audio("aac", 2, "eng"));
        var bytes = File.ReadAllBytes(output);
        var rnd = new Random(1);
        for (int i = bytes.Length / 2; i < bytes.Length / 2 + bytes.Length / 8; i++) bytes[i] = (byte)rnd.Next(256);
        File.WriteAllBytes(output, bytes);
        await Assert.ThrowsAnyAsync<InvalidOperationException>(() => V(s).VerifyAsync(job, output, null, 320, 240, default));
        Assert.Contains(_log, l => l.Contains("GPU decoding of the new file failed")); // the GPU looked first, the CPU decided
    }

    /// <summary>An NVENC encode that checks itself as it goes (<see cref="InlineCheck"/>); <paramref name="damage"/> spoils the
    /// encoder's frames only, as a broken encode would look to the check.</summary>
    async Task<(Job Job, string Output, AppSettings S, InlineCheck Check)> InlineEncoded(string dir, bool gpuDecode, string? damage = null)
    {
        var src = new MediaBuilder(dir).Seconds(6).Audio("aac", 2, "eng").Build("lib/Source.mkv");
        var s = TestEnv.FastSettings(Path.Combine(dir, "lib"));
        var job = new Job { Path = src, Root = s.Folders[0], Media = await MediaInfo.ProbeAsync(src, default), OriginalLanguage = "eng" };
        job.Plan = TrackPlanner.Plan(job.Media, "eng", s.Rules);
        var output = Path.Combine(dir, "encoded.mkv");
        var check = new InlineCheck(Path.Combine(dir, "v.json"), Path.Combine(dir, "p.log"), 8, 320, 240);
        Transcoder.EncodeDamage = damage;
        try { MediaBuilder.Run(new[] { "-y" }.Concat(new Transcoder(s, EncoderKind.Nvenc, _ => { }, (_, _) => { }).EncodeArgs(job, 24, false, output, gpuDecode, check).Skip(5))); }
        finally { Transcoder.EncodeDamage = null; }
        return (job, output, s, check);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CheckDuringTheEncode_CleanEncodePasses(bool gpuDecode)
    {
        if (!await HaveNvidia()) return;
        var (job, output, s, check) = await InlineEncoded(TestEnv.NewDir("inline-ok"), gpuDecode);
        var runs = new System.Collections.Concurrent.ConcurrentQueue<List<string>>();
        Tools.Started = p => runs.Enqueue(p.StartInfo.ArgumentList.ToList());
        Verifier.Verdict verdict;
        try { verdict = await V(s).VerifyAsync(job, output, null, 320, 240, default, inline: check); }
        finally { Tools.Started = null; }
        Assert.True(verdict.FullVmaf > 80, $"VMAF {verdict.FullVmaf}");
        Assert.True(Verifier.InlinePsnr(File.ReadAllText(check.Psnr)).Count >= 149);
        Assert.Contains(_log, l => l.Contains("during the encode"));
        // Its picture was decoded as it was written: the check after reads it packet by packet (a third decode of every frame
        // held the card's decoders), its sound decoded, its bytes held to their CRCs.
        Assert.Contains(runs, a => ReadsNewPicture(a, output) && CopiesPicture(a));
        Assert.DoesNotContain(runs, a => ReadsNewPicture(a, output) && !CopiesPicture(a));

        // A byte of it changed on the disk: found by the CRC of the part it's in, and the disk's fault (made again, no strike).
        var b = File.ReadAllBytes(output);
        b[b.AsSpan().IndexOf(new byte[] { 0x1F, 0x43, 0xB6, 0x75 }) + 100] ^= 0x55; // in the first cluster
        File.WriteAllBytes(output, b);
        var ex = await Assert.ThrowsAsync<NetworkCopyException>(() => V(s).VerifyAsync(job, output, null, 320, 240, default, inline: check));
        Assert.Contains("damaged on the disk", ex.Message);
        Assert.True(Engine.DriveFailed(ex, job));
    }

    [Fact]
    public async Task CheckDuringTheEncode_OverTheNetwork_TheNewFileIsDecodedOnce()
    {
        // A file no local disk could hold is written on the NAS: the light check would read it twice over the network.
        if (!await HaveNvidia()) return;
        var (job, output, s, check) = await InlineEncoded(TestEnv.NewDir("inline-remote"), true);
        var full = Path.GetFullPath(output);
        var unc = $@"\\localhost\{full[0]}$\{full[3..]}";
        if (!File.Exists(unc)) return; // no admin share here
        var runs = new System.Collections.Concurrent.ConcurrentQueue<List<string>>();
        Tools.Started = p => runs.Enqueue(p.StartInfo.ArgumentList.ToList());
        try { await V(s).VerifyAsync(job, unc, null, 320, 240, default, inline: check); }
        finally { Tools.Started = null; }
        Assert.Contains(_log, l => l.Contains("during the encode"));
        Assert.Single(runs, a => ReadsNewPicture(a, unc));
        Assert.DoesNotContain(runs, a => ReadsNewPicture(a, unc) && CopiesPicture(a));
    }

    /// <summary>A read of the new file's picture by the check after: decoded, or (<see cref="CopiesPicture"/>) packet by packet.</summary>
    static bool ReadsNewPicture(List<string> a, string output) => a.Contains(output) && a.Contains("0:v:0") && a.Contains("0:a?");
    static bool CopiesPicture(List<string> a) => a.IndexOf("-c:v") is var i && i >= 0 && a[i + 1] == "copy";

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CheckDuringTheEncode_CatchesBrokenFrames(bool gpuDecode)
    {
        if (!await HaveNvidia()) return;
        const string box = "drawbox=c=green:t=fill:enable='between(n\\,60\\,75)'";
        var damage = gpuDecode ? $"hwdownload,format=p010le,format=yuv420p,{box},format=p010le,hwupload_cuda" : box;
        var (job, output, s, check) = await InlineEncoded(TestEnv.NewDir("inline-broken"), gpuDecode, damage);
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => V(s).VerifyAsync(job, output, null, 320, 240, default, inline: check));
        Assert.Contains("broken", ex.Message);
    }

    [Fact]
    public async Task CheckDuringTheEncode_KeepsMadeSubtitlesInPlace_WhenThePicturesTimesJump()
    {
        // ffmpeg reads for the output furthest behind: the check's clock at the file's own rate fell 20 s behind a picture
        // whose times jump (or a rate ffprobe reads too high), and held the made subtitles' reader back until their blocks
        // were written late, so the file was refused.
        if (!await HaveNvidia()) return;
        var dir = TestEnv.NewDir("inline-jump");
        var src = new MediaBuilder(dir).Seconds(60).Video("testsrc2=s=320x240:r=24:d=30,setpts='if(gte(N,240),PTS+20/TB,PTS)'",
            "libx264", "-pix_fmt", "yuv420p", "-b:v", "1M").Build("lib/Source.mkv");
        var s = TestEnv.FastSettings(Path.Combine(dir, "lib"));
        var job = new Job { Path = src, Root = s.Folders[0], Media = await MediaInfo.ProbeAsync(src, default), OriginalLanguage = "eng" };
        job.Plan = TrackPlanner.Plan(job.Media, "eng", s.Rules);
        var made = Path.Combine(dir, "made.srt");
        static string T(double x) => TimeSpan.FromSeconds(x).ToString(@"hh\:mm\:ss\,fff");
        File.WriteAllText(made, string.Concat(Enumerable.Range(0, 20).Select(i => (i, t: i < 4 ? 1 + 2 * i : 27 + i))
            .Select(x => $"{x.i + 1}\n{T(x.t)} --> {T(x.t + 0.8)}\nLine {x.i}\n\n")));
        job.Subs = new List<Subs.SubOut> { new(null, made, "ara", SubtitleRole.Full, false, "Arabic", false, false) };
        var output = Path.Combine(dir, "encoded.mkv");
        var check = new InlineCheck(Path.Combine(dir, "v.json"), Path.Combine(dir, "p.log"), 8, 320, 240);
        MediaBuilder.Run(new[] { "-y" }.Concat(new Transcoder(s, EncoderKind.Nvenc, _ => { }, (_, _) => { }).EncodeArgs(job, 24, false, output, true, check).Skip(5)));
        // By each block's place in the file (the old clock: 4.9 s late; this one 0.3).
        var late = await VerifierTests.LatestBlockAsync(output);
        Assert.True(late < 1, $"a made subtitle block is written {late:0.0} s after its time");
    }

    [Fact]
    public async Task ErrorsReadingTheOriginal_SendTheFileToTheCheckAfter()
    {
        // The check during the encode compares the new picture with the pictures the encoder was given: ones the original's
        // decoder couldn't read are the same on both sides, so it proves nothing about them. The check after reads it again.
        if (!await HaveNvidia()) return;
        var dir = TestEnv.NewDir("inline-decode-errors");
        var src = new MediaBuilder(dir).Seconds(8).Audio("aac", 2, "eng").Build("lib/Source.ts");
        var bytes = File.ReadAllBytes(src);
        var rnd = new Random(1);
        for (int i = bytes.Length / 2; i < bytes.Length / 2 + 4096; i++) bytes[i] = (byte)rnd.Next(256);
        File.WriteAllBytes(src, bytes);
        var s = TestEnv.FastSettings(Path.Combine(dir, "lib"));
        var job = new Job { Path = src, Root = s.Folders[0], Media = await MediaInfo.ProbeAsync(src, default), OriginalLanguage = "eng" };
        job.Tweaks.NoGpuDecode = true; // the CPU's decoder says what it couldn't read
        try { await new Transcoder(s, EncoderKind.Nvenc, l => { _log.Add(l); _out.WriteLine(l); }, (_, _) => { }).ProcessAsync(job, default); }
        catch (Exception e) { _out.WriteLine("the job: " + e.Message); } // the two reads of the damage may differ: the path is what counts
        Assert.Contains(_log, l => l.Contains("errors while the original was read"));
        Assert.Contains(_log, l => l.Contains("full-file check:"));
        Assert.DoesNotContain(_log, l => l.Contains("during the encode:"));
    }

    [Fact]
    public async Task CheckDuringTheEncode_Unreadable_TheWholeFileIsCheckedAfter()
    {
        // A log the check didn't finish (its disk full a moment) failed the file where the check after would have passed it.
        var (job, output, s) = await Encoded(TestEnv.NewDir("inline-missing"), b => b.Seconds(6).Audio("aac", 2, "eng"));
        var dir = Path.GetDirectoryName(output)!;
        var v = new Verifier(s, EncoderKind.X265, l => { _log.Add(l); _out.WriteLine(l); }, (_, _) => { });
        var runs = new System.Collections.Concurrent.ConcurrentQueue<List<string>>();
        Tools.Started = p => runs.Enqueue(p.StartInfo.ArgumentList.ToList());
        Verifier.Verdict verdict;
        try
        {
            verdict = await v.VerifyAsync(job, output, null, 320, 240, default,
                inline: new InlineCheck(Path.Combine(dir, "missing.json"), Path.Combine(dir, "missing.log"), 8, 320, 240));
        }
        finally { Tools.Started = null; }
        Assert.True(verdict.FullVmaf > 80, $"VMAF {verdict.FullVmaf}");
        Assert.Contains(_log, l => l.Contains("can't be used"));
        Assert.Contains(_log, l => l.Contains("full-file check:"));
        // What it decoded can't be used, so neither can its word that the picture decoded cleanly: decoded here.
        Assert.Contains(runs, a => ReadsNewPicture(a, output) && !CopiesPicture(a));

        // Cut short: the frames it didn't compare would go unseen.
        string json = Path.Combine(dir, "short.json"), stats = Path.Combine(dir, "short.log");
        File.WriteAllText(json, "{\"frames\":[{\"frameNum\":0,\"metrics\":{\"vmaf\":99}}],\"pooled_metrics\":{\"vmaf\":{\"mean\":99}}}");
        File.WriteAllText(stats, "n:1 mse_avg:1.00 mse_y:1.00 mse_u:1.00 mse_v:1.00 psnr_avg:40.00 psnr_y:41.20 psnr_u:45.00 psnr_v:45.00\n");
        _log.Clear();
        await v.VerifyAsync(job, output, null, 320, 240, default, inline: new InlineCheck(json, stats, 8, 320, 240));
        Assert.Contains(_log, l => l.Contains("it compared 1 of"));
        Assert.Contains(_log, l => l.Contains("full-file check:"));

        // More frames compared than the file holds: pictures checked as they were written are missing from it.
        File.WriteAllText(stats, string.Concat(Enumerable.Repeat(File.ReadAllText(stats), 200)));
        _log.Clear();
        await v.VerifyAsync(job, output, null, 320, 240, default, inline: new InlineCheck(json, stats, 8, 320, 240));
        Assert.Contains(_log, l => l.Contains("it compared 200 of"));

        // Its CRCs can't be read and the check can't be used: decoded once, not twice.
        var bare = Path.Combine(dir, "bare.mkv");
        MediaBuilder.Run(new[] { "-y", "-v", "error", "-i", output, "-map", "0", "-c", "copy", "-write_crc32", "0", bare });
        runs.Clear();
        _log.Clear();
        Tools.Started = p => runs.Enqueue(p.StartInfo.ArgumentList.ToList());
        try { await v.VerifyAsync(job, bare, null, 320, 240, default, inline: new InlineCheck(json, stats, 8, 320, 240)); }
        finally { Tools.Started = null; }
        Assert.Contains(_log, l => l.Contains("CRCs can't be read"));
        Assert.Single(runs, a => ReadsNewPicture(a, bare));
    }

    [Fact]
    public void CheckDuringTheEncode_ComparesOnlyWhatBothSidesHave()
    {
        // The check's PSNR went on comparing the last decoded frame with the rest of the encoder's: a picture the check never
        // decoded still had its line.
        var dir = TestEnv.NewDir("check-psnr");
        var stats = Path.Combine(dir, "p.log");
        MediaBuilder.Run(new[] { "-y", "-v", "error", "-f", "lavfi", "-i", "testsrc2=s=160x120:r=25:d=2", "-f", "lavfi", "-i", "testsrc2=s=160x120:r=25:d=3",
            "-filter_complex", $"[0:v][1:v]{Transcoder.CheckPsnr}:stats_file='{Transcoder.FilterPath(stats)}'", "-f", "null", "-" });
        Assert.Equal(50, Verifier.InlinePsnr(File.ReadAllText(stats)).Count);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TestEncode_ScoresItself_AsASeparateScoreWould(bool onCard)
    {
        // The search's test encode scores every 8th frame of its own new picture, read back on the card: the same VMAF, to
        // well within a step of the setting (~0.6), as scoring every frame of the written file against the samples.
        if (!await HaveNvidia()) return;
        var dir = TestEnv.NewDir("test-scores");
        var src = new MediaBuilder(dir).Seconds(10).Build("samples.mkv");
        var m = await MediaInfo.ProbeAsync(src, default);
        string enc = Path.Combine(dir, "t.mkv"), json = Path.Combine(dir, "t.json");
        var t = new Transcoder(TestEnv.FastSettings(dir), EncoderKind.Nvenc, _ => { }, (_, _) => { });
        MediaBuilder.Run(new[] { "-y" }.Concat(t.TestArgs(m, src, 30, enc, json, onCard).Skip(5)));
        double inline = Verifier.InlineMean(File.ReadAllText(json));
        var r = await Tools.RunAsync(Tools.FFmpeg!, new[] { "-hide_banner", "-nostdin", "-i", enc, "-i", src, "-lavfi",
            $"[0:v]{Transcoder.Align}[d];[1:v]{Transcoder.Align}[r];[d][r]libvmaf=model=version=vmaf_v0.6.1", "-f", "null", "-" }, default);
        double whole = double.Parse(Transcoder.VmafScore.Match(r.StdErr).Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture);
        _out.WriteLine($"in the test's own run {inline:0.00}, every frame of the file {whole:0.00}");
        Assert.True(Math.Abs(inline - whole) < 0.5, $"{inline:0.00} vs {whole:0.00}");
    }

    [Fact]
    public void ColourPsnr_IsTheWorstPlane()
    {
        var json = "{\"frames\":[],\"pooled_metrics\":{\"vmaf\":{\"mean\":100.0},\"psnr_y\":{\"mean\":19.6},\"psnr_cb\":{\"mean\":27.7},\"psnr_cr\":{\"mean\":28.7}}}";
        Assert.Equal(19.6, Verifier.PicturePsnr(json));
        Assert.Equal(27.7, Verifier.ColourPsnr(json));
    }

    [Fact]
    public async Task SwappedColours_Fail_ThoughVmafSeesNothing()
    {
        var dir = TestEnv.NewDir("colours");
        var (job, output, s) = await Encoded(dir, b => b.Seconds(4).Audio("aac", 2, "eng"));
        var swapped = Path.Combine(dir, "swapped.mkv");
        MediaBuilder.Run(new[] { "-y", "-i", output, "-map", "0", "-c", "copy", "-c:v:0", "libx265", "-x265-params", "log-level=error",
            "-vf", "shuffleplanes=0:2:1", "-pix_fmt", "yuv420p10le", swapped });
        var cpu = new Verifier(s, EncoderKind.X265, l => { _log.Add(l); _out.WriteLine(l); }, (_, _) => { });
        await cpu.VerifyAsync(job, output, null, 320, 240, default); // the right colours pass
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => cpu.VerifyAsync(job, swapped, null, 320, 240, default));
        Assert.Contains("colours don't match the original", ex.Message);
    }

    [Dv5Fact]
    public async Task Dv5_FramesCarryTheMapping_PlainVideoDoesNot()
    {
        Assert.True(await Verifier.HasDolbyVisionFramesAsync(Path.Combine(Samples, "edgerunners-dv5.mkv"), default));
        Assert.True(await Verifier.HasDolbyVisionFramesAsync(Path.Combine(Samples, "knight-dv5.mp4"), default));
        var plain = new MediaBuilder(TestEnv.NewDir("plain-video")).Seconds(2).Build("lib/plain.mkv");
        Assert.False(await Verifier.HasDolbyVisionFramesAsync(plain, default));
    }

    // ---------- Dolby Vision 5 (real samples from his library, copied; never changed) ----------

    const string Samples = Dv5FactAttribute.Samples;

    /// <summary>A copy of a sample as the original, and an NVENC encode of it through <paramref name="vf"/> (null: none).</summary>
    async Task<(Job Job, string Output, AppSettings S)> Dv5(string sample, string? vf)
    {
        var dir = TestEnv.NewDir("dv5");
        var src = Path.Combine(dir, "lib", sample);
        Directory.CreateDirectory(Path.GetDirectoryName(src)!);
        File.Copy(Path.Combine(Samples, sample), src);
        var s = TestEnv.FastSettings(Path.Combine(dir, "lib"));
        var job = new Job { Path = src, Root = s.Folders[0], Media = await MediaInfo.ProbeAsync(src, default), OriginalLanguage = "eng" };
        Assert.True(job.Media.IsDolbyVisionOnly);
        job.Plan = TrackPlanner.Plan(job.Media, "eng", s.Rules);
        Assert.All(job.Plan.Audio, x => Assert.False(x.Convert)); // copied as they are below
        var output = Path.Combine(dir, "encoded.mkv");
        var a = new List<string> { "-y" };
        a.AddRange(Encoders.VulkanFilterDevice);
        a.AddRange(new[] { "-hwaccel", "cuda", "-i", src, "-map", $"0:{job.Media.VideoIndex}" });
        foreach (var t in job.Plan.Audio) a.AddRange(new[] { "-map", $"0:{t.Index}" });
        if (vf is not null) a.AddRange(new[] { "-vf", vf });
        // The MP4's audio has 1 s of edit-list pre-roll: copied along, MKV would shift the whole picture 1 s late.
        a.AddRange(new[] { "-c:a", "copy", "-copypriorss:a", "0", "-c:v", "hevc_nvenc", "-preset", "p4", "-rc", "vbr", "-cq", "24", "-b:v", "0",
            "-pix_fmt", "p010le", "-profile:v", "main10", "-metadata", $"{MediaInfo.OurTag}=CQ 24, rules {Transcoder.RulesVersion}", output });
        MediaBuilder.Run(a);
        return (job, output, s);
    }

    [Dv5Theory]
    [InlineData("edgerunners-dv5.mkv")]
    [InlineData("knight-dv5.mp4")]
    public async Task Dv5_ConvertedToHdr10_Passes(string sample)
    {
        if (!await HaveNvidia()) return;
        var (job, output, s) = await Dv5(sample, Encoders.DolbyVisionToHdr10("p010le"));
        var verdict = await V(s).VerifyAsync(job, output, null, job.Media!.Width, job.Media.Height, default);
        Assert.True(verdict.FullVmaf > 90, $"VMAF {verdict.FullVmaf}");
        Assert.Equal("smpte2084", verdict.Output.ColorTransfer);
        Assert.False(verdict.Output.DolbyVision);
    }

    [Dv5Theory]
    [InlineData("edgerunners-dv5.mkv")]
    [InlineData("knight-dv5.mp4")]
    public async Task Dv5_WithoutTheMapping_Fails(string sample)
    {
        if (!await HaveNvidia()) return;
        // The plain (purple) picture, tagged as HDR10 so only the picture itself can give it away.
        var (job, output, s) = await Dv5(sample, "setparams=color_primaries=bt2020:color_trc=smpte2084:colorspace=bt2020nc:range=tv");
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => V(s).VerifyAsync(job, output, null, job.Media!.Width, job.Media.Height, default));
        Assert.Contains("colours", ex.Message);
    }

    [Dv5Fact]
    public async Task Dv5_NotTaggedAsHdr10_Fails()
    {
        if (!await HaveNvidia()) return;
        var (job, output, s) = await Dv5("edgerunners-dv5.mkv", null);
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => V(s).VerifyAsync(job, output, null, job.Media!.Width, job.Media.Height, default));
        Assert.Contains("didn't become HDR10", ex.Message);
    }
}

/// <summary>Needs the Dolby Vision 5 samples copied from his library; skipped on other machines.</summary>
public sealed class Dv5FactAttribute : FactAttribute
{
    public const string Samples = @"C:\any2hevc-dv5";
    public Dv5FactAttribute() { if (!Directory.Exists(Samples)) Skip = "no Dolby Vision 5 samples in " + Samples; }
}

public sealed class Dv5TheoryAttribute : TheoryAttribute
{
    public Dv5TheoryAttribute() { if (!Directory.Exists(Dv5FactAttribute.Samples)) Skip = "no Dolby Vision 5 samples in " + Dv5FactAttribute.Samples; }
}
