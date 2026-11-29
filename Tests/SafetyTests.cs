using Xunit;
using Xunit.Abstractions;

namespace Any2Hevc.Tests;

/// <summary>The checks that decide whether an original may be deleted must catch damaged and out-of-sync files.</summary>
[Collection("ffmpeg")]
public class VerifierTests
{
    readonly ITestOutputHelper _out;
    public VerifierTests(ITestOutputHelper output)
    {
        _out = output;
        TestEnv.Init();
    }

    /// <summary>Encodes a clip to a temp output (not swapped in), so the verifier can be run on altered copies.</summary>
    async Task<(Job Job, string Output, AppSettings S)> Encoded(string dir, Func<MediaBuilder, MediaBuilder> make)
    {
        var src = make(new MediaBuilder(dir)).Build("lib/Source.mkv");
        var s = TestEnv.FastSettings(Path.Combine(dir, "lib"));
        var job = new Job { Path = src, Root = s.Folders[0], Media = await MediaInfo.ProbeAsync(src, default), OriginalLanguage = "eng" };
        job.Plan = TrackPlanner.Plan(job.Media, "eng", s.Rules);
        var output = Path.Combine(dir, "encoded.mkv");
        var t = new Transcoder(s, EncoderKind.X265, _ => { }, (_, _) => { });
        // Run adds -hide_banner -nostdin -loglevel error itself.
        MediaBuilder.Run(new[] { "-y" }.Concat(t.EncodeArgs(job, 24, false, output, false).Skip(5)));
        return (job, output, s);
    }

    Verifier V(AppSettings s) => new(s, EncoderKind.X265, l => _out.WriteLine(l), (_, _) => { });

    [Fact]
    public async Task CleanEncodePasses()
    {
        var dir = TestEnv.NewDir("verify-ok");
        var (job, output, s) = await Encoded(dir, b => b.Seconds(6).Audio("aac", 2, "eng").Srt("eng"));
        var verdict = await V(s).VerifyAsync(job, output, null, 320, 240, default);
        Assert.True(verdict.FullVmaf > 80);
        Assert.True(verdict.Frames >= 149);
    }

    [Fact]
    public async Task ScoringRun_HasOneOutput_KeptTracksAreReadOnTheirOwn()
    {
        // His run: the scoring run also copied a kept forced track out of the original; waiting for that track's first
        // sign (an hour in), ffmpeg decoded the original ahead into memory (122 GB), and every check beside it failed.
        var dir = TestEnv.NewDir("verify-one-output");
        var (job, output, s) = await Encoded(dir, b => b.Seconds(6).Audio("aac", 2, "eng").Srt("eng", "Forced", forced: true, events: 1, offset: 4));
        Assert.Contains(job.Plan!.Subtitles, p => p.Role == SubtitleRole.Forced); // kept as it is: the check copies it out of the original
        var runs = new List<List<string>>();
        Tools.Started = p => { if (p.StartInfo.ArgumentList.Any(a => a.StartsWith(dir))) lock (runs) runs.Add(p.StartInfo.ArgumentList.ToList()); };
        try { await V(s).VerifyAsync(job, output, null, 320, 240, default); }
        finally { Tools.Started = null; }
        var scoring = Assert.Single(runs, a => a.Any(x => x.Contains("libvmaf")));
        Assert.Equal(new[] { "[v]" }, scoring.Where((x, i) => i > 0 && scoring[i - 1] == "-map"));
        Assert.Equal("-", scoring[^1]);
        Assert.Contains(runs, a => a.Contains(job.Source) && !a.Any(x => x.Contains("libvmaf")) && a.Contains("-map")); // the original's tracks, read alone
    }

    [Fact]
    public async Task MadeSubtitles_BesideASparseKeptTrack_AreWrittenOnTime()
    {
        // A kept forced track whose first sign comes late held the made tracks' readers back until it: their blocks were
        // written at that sign's place in the file (77 s late in a 2-minute clip), so players that read in order missed them.
        var dir = TestEnv.NewDir("subs-on-time");
        var src = new MediaBuilder(dir).Seconds(60).Audio("aac", 2, "eng").Srt("eng", "Forced", forced: true, events: 1, offset: 45).Build("lib/Source.mkv");
        var s = TestEnv.FastSettings(Path.Combine(dir, "lib"));
        var job = new Job { Path = src, Root = s.Folders[0], Media = await MediaInfo.ProbeAsync(src, default), OriginalLanguage = "eng", KeepVideo = true };
        job.Plan = TrackPlanner.Plan(job.Media, "eng", s.Rules);
        var forced = Assert.Single(job.Plan.Subtitles, p => p.Role == SubtitleRole.Forced); // kept as it is, from the original
        var made = Path.Combine(dir, "made.srt");
        static string T(double x) => TimeSpan.FromSeconds(x).ToString(@"hh\:mm\:ss\,fff");
        File.WriteAllText(made, string.Concat(Enumerable.Range(0, 29).Select(i => $"{i + 1}\n{T(1 + 2 * i)} --> {T(2 + 2 * i)}\nLine {i}\n\n")));
        job.Subs = new List<Subs.SubOut> { Subs.SubOut.From(forced), new(null, made, "ara", SubtitleRole.Full, false, "Arabic", false, false) };
        var output = Path.Combine(dir, "out.mkv");
        MediaBuilder.Run(new[] { "-y" }.Concat(new Transcoder(s, EncoderKind.X265, _ => { }, (_, _) => { }).EncodeArgs(job, 24, false, output, false).Skip(5)));

        var r = await Tools.RunAsync(Tools.FFprobe!, new[] { "-v", "error", "-show_entries", "packet=stream_index,pts_time,pos", "-of", "csv=p=0", output }, default);
        var packets = r.StdOut.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => l.Trim().Split(','))
            .Select(a => (S: int.Parse(a[0]), T: double.Parse(a[1], System.Globalization.CultureInfo.InvariantCulture), P: long.Parse(a[2]))).ToList();
        var video = packets.Where(p => p.S == 0).OrderBy(p => p.P).ToList();
        // How far the picture at each made block's place in the file is past the block's own time.
        var late = packets.Where(p => p.S == 3).Select(b => video.LastOrDefault(v => v.P < b.P).T - b.T).ToList();
        Assert.Equal(29, late.Count);
        Assert.True(late.Max() < 5, $"a made subtitle block is written {late.Max():0} s after its time");
    }

    [Fact]
    public async Task MadeSubtitles_UnderALongLine_AreWrittenOnTime()
    {
        // A made track's reader waits after each line until the picture reaches that line's end, and the muxer holds only
        // 10 s of picture for a track with nothing waiting: dialogue under a 30 s sign (anime) was written up to 19 s late.
        var dir = TestEnv.NewDir("subs-overlap");
        var src = new MediaBuilder(dir).Seconds(60).Audio("aac", 2, "eng").Build("lib/Source.mkv");
        var s = TestEnv.FastSettings(Path.Combine(dir, "lib"));
        var job = new Job { Path = src, Root = s.Folders[0], Media = await MediaInfo.ProbeAsync(src, default), OriginalLanguage = "eng", KeepVideo = true };
        job.Plan = TrackPlanner.Plan(job.Media, "eng", s.Rules);
        var made = Path.Combine(dir, "made.srt");
        static string T(double x) => TimeSpan.FromSeconds(x).ToString(@"hh\:mm\:ss\,fff");
        File.WriteAllText(made, $"1\n{T(10)} --> {T(40)}\n{{\\an8}}A sign\n\n" +
                                string.Concat(Enumerable.Range(0, 24).Select(i => $"{i + 2}\n{T(11 + 2 * i)} --> {T(12 + 2 * i)}\nLine {i}\n\n")));
        job.Subs = new List<Subs.SubOut> { new(null, made, "ara", SubtitleRole.Full, false, "Arabic", false, false) };
        var output = Path.Combine(dir, "out.mkv");
        MediaBuilder.Run(new[] { "-y" }.Concat(new Transcoder(s, EncoderKind.X265, _ => { }, (_, _) => { }).EncodeArgs(job, 24, false, output, false).Skip(5)));
        Assert.True(await LatestBlockAsync(output) < 1, $"a subtitle block is written {await LatestBlockAsync(output):0} s after its time");
        Assert.True(MkvLayout.SubtitlesBehind(output) <= MkvLayout.MaxBehind);
        Assert.Equal(29, MkvLayout.SubtitleOverlap(output)!.Value, 1);

        // A kept track read on its own (beside a made one, no fonts), under an 11-minute sign (past the 10 minutes a flat
        // cap allowed: two of his files overlap longer): measured from the original's index.
        var b = new MediaBuilder(dir).Seconds(720).Audio("aac", 2, "eng").Srt("eng");
        File.WriteAllText(Path.Combine(dir, "sub0.srt"), $"1\n{T(10)} --> {T(700)}\n{{\\an8}}A sign\n\n" +
                                                          string.Concat(Enumerable.Range(0, 53).Select(i => $"{i + 2}\n{T(11 + 2 * i)} --> {T(12 + 2 * i)}\nLine {i}\n\n")));
        var kept = b.Build("lib/Kept.mkv");
        Assert.Equal(689, MkvLayout.SubtitleOverlap(kept)!.Value, 1);
        job = new Job { Path = kept, Root = s.Folders[0], Media = await MediaInfo.ProbeAsync(kept, default), OriginalLanguage = "eng", KeepVideo = true };
        job.Plan = TrackPlanner.Plan(job.Media, "eng", s.Rules);
        File.WriteAllText(made, string.Concat(Enumerable.Range(0, 59).Select(i => $"{i + 1}\n{T(1 + 2 * i)} --> {T(2 + 2 * i)}\nLine {i}\n\n")));
        job.Subs = new List<Subs.SubOut> { Subs.SubOut.From(Assert.Single(job.Plan.Subtitles)), new(null, made, "ara", SubtitleRole.Full, false, "Arabic", false, false) };
        MediaBuilder.Run(new[] { "-y" }.Concat(new Transcoder(s, EncoderKind.X265, _ => { }, (_, _) => { }).EncodeArgs(job, 24, false, output, false).Skip(5)));
        Assert.True(await LatestBlockAsync(output) < 1, $"a kept subtitle block is written {await LatestBlockAsync(output):0} s after its time");

        // The same original muxed before its index had the lines' lengths (mkvmerge before about 2013): a 50 s guess let
        // the dialogue under the sign come 630 s late.
        var bare = Path.Combine(dir, "lib", "Bare.mkv");
        File.Copy(kept, bare);
        DropCueDurations(bare);
        Assert.Null(MkvLayout.SubtitleOverlap(bare));
        job = new Job { Path = bare, Root = s.Folders[0], Media = await MediaInfo.ProbeAsync(bare, default), OriginalLanguage = "eng", KeepVideo = true };
        job.Plan = TrackPlanner.Plan(job.Media, "eng", s.Rules);
        job.Subs = new List<Subs.SubOut> { Subs.SubOut.From(Assert.Single(job.Plan.Subtitles)), new(null, made, "ara", SubtitleRole.Full, false, "Arabic", false, false) };
        MediaBuilder.Run(new[] { "-y" }.Concat(new Transcoder(s, EncoderKind.X265, _ => { }, (_, _) => { }).EncodeArgs(job, 24, false, output, false).Skip(5)));
        Assert.True(await LatestBlockAsync(output) < 1, $"a kept subtitle block is written {await LatestBlockAsync(output):0} s after its time");
    }

    /// <summary>Its index without the lines' lengths: each CueDuration becomes an EBML Void of the same size.</summary>
    static void DropCueDurations(string file)
    {
        var b = File.ReadAllBytes(file);
        int Len(int p) { int n = 1; while ((b[p] & (0x80 >> (n - 1))) == 0) n++; return n; }
        long Size(int p) { int n = Len(p); long v = b[p] & (0xFF >> n); for (int k = 1; k < n; k++) v = (v << 8) | b[p + k]; return v; }
        void Walk(int from, long to)
        {
            for (int p = from; p < to;)
            {
                int idLen = Len(p), id = 0;
                for (int k = 0; k < idLen; k++) id = (id << 8) | b[p + k];
                int data = p + idLen + Len(p + idLen);
                long size = Size(p + idLen);
                if (id is 0xBB or 0xB7) Walk(data, data + size); // CuePoint, CueTrackPositions
                else if (id == 0xB2) b[p] = 0xEC;
                p = (int)(data + size);
            }
        }
        int cues = b.Length - 4;
        while (!(b[cues] == 0x1C && b[cues + 1] == 0x53 && b[cues + 2] == 0xBB && b[cues + 3] == 0x6B)) cues--; // ffmpeg writes them last
        int start = cues + 4 + Len(cues + 4);
        Walk(start, start + Size(cues + 4));
        File.WriteAllBytes(file, b);
    }

    [Fact]
    public void Crcs_OfEveryPart_AreChecked_AndAChangedByteIsFound()
    {
        // ffmpeg writes a CRC-32 first in every top-level element: what the check after an encode that decoded its own new
        // picture holds the file's bytes to, instead of decoding it again.
        Assert.Equal(0xCBF43926u, MkvLayout.Crc("123456789"u8));
        var dir = TestEnv.NewDir("crcs");
        var file = new MediaBuilder(dir).Seconds(20).Audio("aac", 2, "eng").Srt("eng").Build("a.mkv");
        var ok = MkvLayout.CheckCrcs(file);
        Assert.True(ok is { Checked: > 5, Bad: -1 }, $"{ok}");

        var b = File.ReadAllBytes(file);
        int cluster = b.AsSpan().IndexOf(new byte[] { 0x1F, 0x43, 0xB6, 0x75 });
        int second = cluster + 4 + b.AsSpan(cluster + 4).IndexOf(new byte[] { 0x1F, 0x43, 0xB6, 0x75 });
        b[second + 100] ^= 0x55;
        var changed = Path.Combine(dir, "changed.mkv");
        File.WriteAllBytes(changed, b);
        Assert.Equal(second, MkvLayout.CheckCrcs(changed)?.Bad);

        // Clusters without CRCs, or cut off: it can't tell.
        var bare = Path.Combine(dir, "bare.mkv");
        MediaBuilder.Run(new[] { "-y", "-v", "error", "-i", file, "-map", "0", "-c", "copy", "-write_crc32", "0", bare });
        Assert.Null(MkvLayout.CheckCrcs(bare));
        var cut = Path.Combine(dir, "cut.mkv");
        File.WriteAllBytes(cut, File.ReadAllBytes(file)[..(b.Length * 3 / 4)]);
        Assert.Null(MkvLayout.CheckCrcs(cut));

        // A cluster's ID changed: its CRC covers only its data, and players skip a part they don't know without a word.
        var id = File.ReadAllBytes(file);
        id[second + 3] ^= 0x01;
        var renamed = Path.Combine(dir, "renamed.mkv");
        File.WriteAllBytes(renamed, id);
        Assert.Null(MkvLayout.CheckCrcs(renamed));
        // Bytes after its end.
        var longer = Path.Combine(dir, "longer.mkv");
        File.WriteAllBytes(longer, File.ReadAllBytes(file).Concat(new byte[16]).ToArray());
        Assert.Null(MkvLayout.CheckCrcs(longer));
    }

    [Fact]
    public async Task Crcs_APausedJob_ReadsNothing()
    {
        var dir = TestEnv.NewDir("crcs-pause");
        var file = new MediaBuilder(dir).Seconds(5).Build("a.mkv");
        var gate = new PauseGate();
        gate.Pause();
        PauseGate.Current = gate;
        var walk = Task.Run(() => MkvLayout.CheckCrcs(file));
        PauseGate.Current = null;
        await Task.Delay(500);
        Assert.False(walk.IsCompleted);
        gate.Resume();
        Assert.Equal(-1, (await walk.WaitAsync(TimeSpan.FromSeconds(30)))?.Bad);
    }

    [Fact]
    public void Overlap_OfLinesThatStartTogether_CountsTheLongest()
    {
        // Two lines at one time come in an order of ffmpeg's: the short one may wait for the long one's end.
        Assert.Equal(30, MkvLayout.Overlap(new[] { (10.0, 40.0), (10.0, 12.0) }));
        Assert.Equal(0, MkvLayout.Overlap(new[] { (10.0, 12.0), (12.0, 14.0) }));
    }

    /// <summary>How far the picture at each subtitle block's place in the file is past the block's own time, at worst.</summary>
    internal static async Task<double> LatestBlockAsync(string file)
    {
        var r = await Tools.RunAsync(Tools.FFprobe!, new[] { "-v", "error", "-show_entries", "packet=stream_index,codec_type,pts_time,pos", "-of", "csv=p=0", file }, default);
        var packets = r.StdOut.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => l.Trim().Split(','))
            .Select(a => (S: int.Parse(a[1]), Sub: a[0] == "subtitle", T: double.Parse(a[2], System.Globalization.CultureInfo.InvariantCulture), P: long.Parse(a[3]))).ToList(); // ffprobe's own order
        var video = packets.Where(p => p.S == 0).OrderBy(p => p.P).ToList();
        return packets.Where(p => p.Sub).Max(b => video.LastOrDefault(v => v.P < b.P).T - b.T);
    }

    [Fact]
    public async Task KeptAndMadeSubtitles_BesideFonts_AreWrittenOnTime_AndTheOldLayoutFailsTheCheck()
    {
        // Fonts copied with the picture's reader send no packets, and ffmpeg reads for the track furthest behind: it read
        // nothing but the original until its end, so every block from another reader (the kept ASS, the Arabic) was
        // written at the end of the file, 49 s late in the 2-minute test anime. Players that read in order miss them.
        var dir = TestEnv.NewDir("subs-fonts");
        var src = new MediaBuilder(dir).Seconds(60).Video("testsrc2=s=320x240:r=25", "libx265", "-pix_fmt", "yuv420p10le", "-preset", "ultrafast", "-x265-params", "log-level=error")
            .Audio("aac", 2, "eng").Ass("eng", events: 8).Font().Build("lib/Source.mkv");
        var s = TestEnv.FastSettings(Path.Combine(dir, "lib"));
        var job = new Job { Path = src, Root = s.Folders[0], Media = await MediaInfo.ProbeAsync(src, default), OriginalLanguage = "eng", KeepVideo = true };
        job.Plan = TrackPlanner.Plan(job.Media, "eng", s.Rules);
        int font = Assert.Single(job.Plan.Attachments); // it goes along with the styled track
        var made = Path.Combine(dir, "made.srt");
        static string T(double x) => TimeSpan.FromSeconds(x).ToString(@"hh\:mm\:ss\,fff");
        File.WriteAllText(made, string.Concat(Enumerable.Range(0, 29).Select(i => $"{i + 1}\n{T(1 + 2 * i)} --> {T(2 + 2 * i)}\nLine {i}\n\n")));
        job.Subs = new List<Subs.SubOut> { Subs.SubOut.From(Assert.Single(job.Plan.Subtitles)), new(null, made, "ara", SubtitleRole.Full, false, "Arabic", false, false) };
        var output = Path.Combine(dir, "out.mkv");
        var args = new Transcoder(s, EncoderKind.X265, _ => { }, (_, _) => { }).EncodeArgs(job, 24, false, output, false);
        MediaBuilder.Run(new[] { "-y" }.Concat(args.Skip(5)));
        Assert.True(await LatestBlockAsync(output) < 1, $"a subtitle block is written {await LatestBlockAsync(output):0} s after its time");
        Assert.True(MkvLayout.SubtitlesBehind(output) <= MkvLayout.MaxBehind);
        await V(s).VerifyAsync(job, output, null, 320, 240, default, remuxOnly: true);

        // As before: the fonts from the picture's reader.
        var old = args.ToList();
        old[old.IndexOf($"2:{font}")] = $"0:{font}";
        old[^1] = Path.Combine(dir, "old.mkv");
        MediaBuilder.Run(new[] { "-y" }.Concat(old.Skip(5)));
        Assert.True(await LatestBlockAsync(old[^1]) > 10);
        Assert.True(MkvLayout.SubtitlesBehind(old[^1]) > 10);
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => V(s).VerifyAsync(job, old[^1], null, 320, 240, default, remuxOnly: true));
        Assert.Contains("after their time", ex.Message);
        Assert.Null(MkvLayout.SubtitlesBehind(made)); // not Matroska: can't tell

        // A source whose own blocks are late (an older conversion, a sloppy remux): its tracks come out in place.
        var late = new Job { Path = old[^1], Root = s.Folders[0], Media = await MediaInfo.ProbeAsync(old[^1], default), OriginalLanguage = "eng", KeepVideo = true };
        late.Plan = TrackPlanner.Plan(late.Media, "eng", s.Rules);
        var again = Path.Combine(dir, "again.mkv");
        MediaBuilder.Run(new[] { "-y" }.Concat(new Transcoder(s, EncoderKind.X265, _ => { }, (_, _) => { }).EncodeArgs(late, 24, false, again, false).Skip(5)));
        Assert.Equal(2, late.Plan.Subtitles.Count);
        Assert.True(await LatestBlockAsync(again) < 1, $"a subtitle block is written {await LatestBlockAsync(again):0} s after its time");

        // Only made tracks beside the fonts (the styled track rewritten when cleaned): the fonts still get their own reader.
        var ass = Path.Combine(dir, "eng.ass");
        MediaBuilder.Run(new[] { "-y", "-i", src, "-map", "0:s:0", "-c", "copy", ass });
        job.Subs = new List<Subs.SubOut> { new(null, ass, "eng", SubtitleRole.Full, true, "English", false, false), job.Subs[1] };
        var madeOnly = Path.Combine(dir, "made-only.mkv");
        MediaBuilder.Run(new[] { "-y" }.Concat(new Transcoder(s, EncoderKind.X265, _ => { }, (_, _) => { }).EncodeArgs(job, 24, false, madeOnly, false).Skip(5)));
        Assert.True(await LatestBlockAsync(madeOnly) < 1, $"a made subtitle block is written {await LatestBlockAsync(madeOnly):0} s after its time");
    }

    [Fact]
    public async Task CorruptedMiddle_IsCaught()
    {
        var dir = TestEnv.NewDir("verify-corrupt");
        var (job, output, s) = await Encoded(dir, b => b.Seconds(8).Video("testsrc2=s=320x240:r=25,noise=alls=20:allf=t").Audio("aac", 2, "eng"));
        // Smash a stretch of bytes in the middle of the file, as a bad disk or network copy would.
        var bytes = File.ReadAllBytes(output);
        var rnd = new Random(1);
        for (int i = bytes.Length / 2; i < bytes.Length / 2 + bytes.Length / 8; i++) bytes[i] = (byte)rnd.Next(256);
        File.WriteAllBytes(output, bytes);
        var ex = await Assert.ThrowsAnyAsync<InvalidOperationException>(() => V(s).VerifyAsync(job, output, null, 320, 240, default));
        _out.WriteLine("caught: " + ex.Message);
    }

    [Fact]
    public async Task TruncatedFile_IsCaught()
    {
        var dir = TestEnv.NewDir("verify-trunc");
        var (job, output, s) = await Encoded(dir, b => b.Seconds(8).Audio("aac", 2, "eng"));
        using (var f = new FileStream(output, FileMode.Open)) f.SetLength(f.Length * 2 / 3);
        await Assert.ThrowsAnyAsync<InvalidOperationException>(() => V(s).VerifyAsync(job, output, null, 320, 240, default));
    }

    [Fact]
    public async Task MissingTrack_IsCaught()
    {
        var dir = TestEnv.NewDir("verify-missing");
        var (job, output, s) = await Encoded(dir, b => b.Seconds(6).Audio("aac", 2, "eng").Srt("eng"));
        var stripped = Path.Combine(dir, "stripped.mkv");
        MediaBuilder.Run(new[] { "-y", "-i", output, "-map", "0:v", "-map", "0:a", "-c", "copy", stripped });
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => V(s).VerifyAsync(job, stripped, null, 320, 240, default));
        Assert.Contains("subtitle", ex.Message);
    }

    [Fact]
    public async Task ShiftedSubtitles_AreCaught()
    {
        var dir = TestEnv.NewDir("verify-subs");
        var a = Path.Combine(dir, "a.srt");
        var b = Path.Combine(dir, "b.srt");
        File.WriteAllText(a, "1\n00:00:01,000 --> 00:00:02,000\nHi\n\n2\n00:00:03,000 --> 00:00:04,000\nBye\n");
        File.WriteAllText(b, "1\n00:00:01,000 --> 00:00:02,000\nHi\n\n2\n00:00:03,250 --> 00:00:04,250\nBye\n");
        var am = Path.Combine(dir, "a.mkv");
        var bm = Path.Combine(dir, "b.mkv");
        MediaBuilder.Run(new[] { "-y", "-i", a, "-c", "copy", am });
        MediaBuilder.Run(new[] { "-y", "-i", b, "-c", "copy", bm });
        var v = V(new AppSettings());
        await v.CompareSubtitlesAsync(am, 0, am, 0, 1, default); // same: fine
        await v.CompareSubtitlesAsync(am, 0.5, am, 0.5, 1, default); // whole timeline moved together: fine
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => v.CompareSubtitlesAsync(bm, 0, am, 0, 1, default));
        Assert.Contains("out of sync", ex.Message);
    }

    [Fact]
    public void WorstWindowFindsABrokenStretch()
    {
        var frames = string.Join(",", Enumerable.Range(0, 100).Select(i =>
            $"{{\"frameNum\":{i * 4},\"metrics\":{{\"vmaf\":{(i is >= 50 and < 56 ? 5.0 : 96.0)}}}}}"));
        var json = $"{{\"frames\":[{frames}],\"pooled_metrics\":{{\"vmaf\":{{\"mean\":91.0}}}}}}";
        var (mean, worst, run) = Verifier.Summarise(json, 4, new MediaInfo { FrameRate = "24/1" });
        Assert.Equal(91.0, mean);
        Assert.True(worst < Verifier.BrokenWindow, $"worst {worst}");
        Assert.Equal(6, run);

        // One soft frame (a flash, a hard cut) is not damage.
        var one = string.Join(",", Enumerable.Range(0, 100).Select(i => $"{{\"frameNum\":{i * 4},\"metrics\":{{\"vmaf\":{(i == 50 ? 60.0 : 96.0)}}}}}"));
        var (_, w1, r1) = Verifier.Summarise($"{{\"frames\":[{one}]}}", 4, new MediaInfo { FrameRate = "24/1" });
        Assert.True(w1 >= Verifier.BrokenWindow, $"worst {w1}");
        Assert.Equal(0, r1);
    }

    [Fact]
    public void CheckDuringTheEncode_ReadsEveryFrame_AndFindsABrokenStretch()
    {
        // The psnr filter's stats file: one line per frame; a frame identical to its reference reads "inf".
        var stats = string.Join("\n", Enumerable.Range(1, 100).Select(n => $"n:{n} mse_avg:1.00 mse_y:1.00 mse_u:1.00 mse_v:1.00 psnr_avg:40.00 " +
            $"psnr_y:{(n is >= 50 and < 60 ? "12.50" : n == 20 ? "inf" : "41.20")} psnr_u:45.00 psnr_v:45.00 "));
        var y = Verifier.InlinePsnr(stats);
        Assert.Equal(100, y.Count);
        Assert.Equal(100, y[19]);
        var (worst, run) = Verifier.Windows(y, 12, Verifier.BrokenFrameDb);
        Assert.True(worst < Verifier.BrokenWindowDb, $"worst {worst}");
        Assert.Equal(10, run);
        var clean = Verifier.Windows(y.Select(p => Math.Max(p, 41.2)).ToList(), 12, Verifier.BrokenFrameDb);
        Assert.True(clean.Worst >= Verifier.BrokenWindowDb && clean.Run == 0);
    }

    [Fact]
    public void ToolErrors_LeaveOutTheCardsDecoderFallingBack()
    {
        Assert.Empty(Verifier.Errors(""));
        Assert.Empty(Verifier.Errors("Failed setup for format cuda: hwaccel initialisation returned error\r\n"));
        Assert.Equal(new[] { "[hevc @ 0] Could not find ref with POC 7" }, Verifier.Errors("\n[hevc @ 0] Could not find ref with POC 7\r\n"));
    }

    [Fact]
    public async Task Search_FindsTheSameSettingAsAHalving_InFewerTests()
    {
        // Scores falling as the setting rises, unevenly (steep at the top, flat at the bottom, a kink), as VMAF does.
        foreach (double steep in new[] { 0.25, 0.6, 1.4 })
        foreach (double target in new[] { 80.0, 93.0, 95.0, 97.5, 101.0 })
        for (int start = 16; start <= 38; start += 2)
        {
            double Score(int q) => 100 - steep * (q - 16) * (1 + (q - 16) / 30.0) - (q >= 30 ? 0.7 : 0);
            int expected = Enumerable.Range(17, 22).Where(q => Score(q) >= target).DefaultIfEmpty(16).Max();
            int tests = 0;
            int got = await Transcoder.HighestPassing(16, 38, start, target, q => { tests++; return Task.FromResult(Score(q)); });
            Assert.Equal(expected, got);
            Assert.True(tests <= 8, $"{tests} tests (steep {steep}, target {target}, start {start})");
            if (Math.Abs(start - expected) <= 1 && expected is > 16 and < 38) Assert.True(tests <= 3, $"{tests} tests from {start} next to {expected}");
        }
    }
}

public class LibraryTests
{
    /// <summary>A file; with <paramref name="size"/>, a sparse one that big (sizes matter for the sample rule).</summary>
    internal static string Touch(string root, string rel, string content = "x", long size = -1)
    {
        var p = Path.GetFullPath(Path.Combine(root, rel)); // Windows separators, as a scan sees it
        Directory.CreateDirectory(Path.GetDirectoryName(p)!);
        File.WriteAllText(p, content);
        if (size >= 0)
            using (var f = new FileStream(p, FileMode.Open))
            {
                // NTFS really allocates a file's length unless it's sparse: a fake 4 GB video would take 4 GB of disk.
                if (OperatingSystem.IsWindows()) DeviceIoControl(f.SafeFileHandle, 0x900C4 /* FSCTL_SET_SPARSE */, IntPtr.Zero, 0, IntPtr.Zero, 0, out _, IntPtr.Zero);
                f.SetLength(size);
            }
        return p;
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    static extern bool DeviceIoControl(Microsoft.Win32.SafeHandles.SafeFileHandle h, uint code, IntPtr inBuf, uint inSize, IntPtr outBuf, uint outSize, out uint returned, IntPtr overlapped);

    const long GB = 1L << 30, MB = 1L << 20;

    [Fact]
    public void SampleClips_OnlyNextToTheRealThing()
    {
        var root = TestEnv.NewDir("samples");
        Touch(root, "Movie/Movie (2020).mkv", size: 8 * GB);
        Assert.True(Library.IsSampleVideo(Touch(root, "Movie/Sample/movie.mkv", size: 50 * MB), 50 * MB));
        Assert.True(Library.IsSampleVideo(Touch(root, "Movie/movie.2020.1080p-sample.mkv", size: 50 * MB), 50 * MB));
        Assert.True(Library.IsSampleVideo(Touch(root, "Movie/sample-movie.mkv", size: 50 * MB), 50 * MB));
        Assert.False(Library.IsSampleVideo(Touch(root, "Movie/big-sample.mkv", size: 2 * GB), 2 * GB)); // too big to be a sample
        // Real videos with "sample" in the name: nothing ten times bigger next to them.
        var ep = Touch(root, "Show/Season 03/Show - S03E07 - Free Sample [HDTV-720p].mkv", size: 400 * MB);
        Touch(root, "Show/Season 03/Show - S03E06 - Pilot [HDTV-720p].mkv", size: 420 * MB);
        Assert.False(Library.IsSampleVideo(ep, 400 * MB));
        var film = Touch(root, "Sample Size (2019)/Sample Size (2019).mkv", size: 450 * MB);
        Assert.False(Library.IsSampleVideo(film, 450 * MB));
        var demo = Touch(root, "Demos/Samples/Atmos demo.mkv", size: 300 * MB);
        Assert.False(Library.IsSampleVideo(demo, 300 * MB)); // a folder of demo clips, no film above it
        Assert.False(Library.IsSampleVideo(Path.Combine(root, "Movie/Samples.txt"), 10));
    }

    [Fact]
    public void JunkIsDeleted_ArtworkAndMetadataKept()
    {
        var root = TestEnv.NewDir("junk");
        var keep = new[]
        {
            Touch(root, "Movie (2020)/Movie (2020).mkv", size: 4 * GB),
            Touch(root, "Movie (2020)/poster.jpg"),
            Touch(root, "Movie (2020)/fanart.jpg"),
            Touch(root, "Movie (2020)/Movie (2020)-fanart.jpg"),
            Touch(root, "Movie (2020)/Movie (2020).txt", "my notes about this film"),
            Touch(root, "Movie (2020)/movie.nfo", "<?xml version=\"1.0\"?><movie><title>Movie</title></movie>"),
            Touch(root, "Death Proof (2007)/Death Proof (2007).mkv", size: 4 * GB),
            Touch(root, "Death Proof (2007)/Death Proof (2007)-poster.jpg"),
            Touch(root, "Death Proof (2007)/Death Proof (2007).nfo", "https://www.imdb.com/title/tt1028528/"),
            Touch(root, "Old (1999)/Old (1999).avi", size: 700 * MB),
            Touch(root, "Old (1999)/subs.txt", "{1}{25}Hello there\n{30}{60}General Kenobi"),
            Touch(root, "Show/tvshow.nfo", "<tvshow></tvshow>"),
            Touch(root, "Show/Season 01/Show - S01E01.mkv", size: 1 * GB),
            Touch(root, "Show/Season 01/Show - S01E01.en.srt"),
            Touch(root, "Show/Season 01/Show - S01E01-thumb.jpg"),
            Touch(root, "Show/.plexignore", "*.txt"),
            Touch(root, "Proof/poster.jpg"),                       // a show called Proof: its art stays
            Touch(root, "Proof/Season 1/Proof - S01E01.mkv", size: 1 * GB),
            Touch(root, "readme.txt"),                             // loose at the top of the library folder
            Touch(root, "Software/setup.exe"),                     // a folder with no videos at all
            Touch(root, "Pictures/Screenshots/shot.png"),
        };
        var junk = new[]
        {
            Touch(root, "Movie (2020)/RARBG.txt"),
            Touch(root, "Movie (2020)/RARBG_DO_NOT_MIRROR.exe"),
            Touch(root, "Movie (2020)/www.YTS.MX.jpg"),
            Touch(root, "Movie (2020)/Torrent downloaded from site.url"),
            Touch(root, "Movie (2020)/release-group.nfo", "  ____  ___ \n |  _ \\| _ \\  RELEASE INFO\n" + new string('x', 2000) + " https://www.imdb.com/title/tt0000001/"),
            Touch(root, "Movie (2020)/Sample/movie-sample.mkv", size: 40 * MB),
            Touch(root, "Movie (2020)/Screens/screen01.png"),
        };
        var s = new AppSettings { Folders = { root } };
        var deleted = Library.Clean(s, includeTemp: false, _ => { });
        Assert.All(keep, f => Assert.True(File.Exists(f), "kept " + f));
        Assert.All(junk, f => Assert.False(File.Exists(f), "deleted " + f));
        Assert.Equal(junk.Length, deleted.Count);
        Assert.False(Directory.Exists(Path.Combine(root, "Movie (2020)", "Sample"))); // emptied by the clean-up
        Assert.False(Directory.Exists(Path.Combine(root, "Movie (2020)", "Screens")));
        Assert.True(Directory.Exists(Path.Combine(root, "Movie (2020)")));
    }

    [Fact]
    public void TempFilesOnlyRemovedWhenAsked_SafetyNetNeverTouched()
    {
        var root = TestEnv.NewDir("temp");
        Touch(root, "Movie/Movie.mkv");
        var tmp = Touch(root, "Movie/Movie.any2hevc-tmp.mkv");
        var mine = Touch(root, $"Movie/Movie.any2hevc-tmp-{Tools.MachineTag}-1a2b3c.mkv");
        var revert = Touch(root, "Movie/Movie.mkv.any2hevc-revert");
        var otherPc = Touch(root, "Movie/Movie.any2hevc-tmp-OTHERPC9-abcdef.mkv");
        var orphan = Touch(root, "Gone/Gone.any2hevc-tmp-OTHERPC9-abcdef.mkv");
        File.SetLastWriteTimeUtc(orphan, DateTime.UtcNow.AddDays(-5));
        var orphan2 = Touch(root, "Gone2/Gone2.any2hevc-tmp.mkv");
        var safe = Touch(root, $"{Transcoder.SafetyFolderName}/Movie/Movie.mp4");
        var safeTxt = Touch(root, $"{Transcoder.SafetyFolderName}/Movie/notes.txt");
        var s = new AppSettings { Folders = { root } };
        Library.Clean(s, includeTemp: false, _ => { });
        Assert.True(File.Exists(tmp));
        var kept = new List<string>();
        Library.Clean(s, includeTemp: true, _ => { }, keptTemp: kept.Add);
        Assert.False(File.Exists(tmp));
        Assert.False(File.Exists(mine));
        Assert.False(File.Exists(revert));
        Assert.True(File.Exists(otherPc));   // another computer is still working on it
        Assert.True(File.Exists(orphan));    // its original isn't there: may be the only copy
        Assert.True(File.Exists(orphan2));
        Assert.Equal(2, kept.Count);
        Assert.True(File.Exists(safe));
        Assert.True(File.Exists(safeTxt));
    }

    [Fact]
    public void ExcludedFoldersAreNeverCleaned()
    {
        var root = TestEnv.NewDir("excluded");
        var backup = Path.Combine(root, "_backup");
        Touch(root, "_backup/Movie/Movie.mkv");
        var txt = Touch(root, "_backup/Movie/RARBG.txt");
        var s = new AppSettings { Folders = { root }, BackupFolder = backup };
        Library.Clean(s, includeTemp: true, _ => { });
        Assert.True(File.Exists(txt));
    }

    [Fact]
    public void LibraryVideos_SkipTempsSamplesSafetyNetDiscsAndSystemFolders()
    {
        var root = TestEnv.NewDir("videos");
        Touch(root, "A/A.mkv", size: 1 * GB);
        Touch(root, "A/A.any2hevc-tmp.mkv");
        Touch(root, "A/Sample/a-sample.mkv", size: 10 * MB);
        Touch(root, $"{Transcoder.SafetyFolderName}/A/A.mp4");
        Touch(root, "B/B.MP4");
        Touch(root, "Film (2001)/VIDEO_TS/VTS_01_1.VOB");
        Touch(root, "Film (2002)/BDMV/STREAM/00001.m2ts");
        Touch(root, "$RECYCLE.BIN/S-1-5/deleted.mkv");
        Touch(root, "SteamLibrary/steamapps/common/Game/intro.webm");
        Touch(root, "Photos/DCIM/100APPLE/IMG_0001.MOV");
        Touch(root, ".Trash-1000/files/old.mkv");
        Touch(root, "C/standalone.m2ts");
        var s = new AppSettings { Folders = { root } };
        var found = Library.VideoFiles(s).Select(v => Path.GetRelativePath(root, v.File.FullName).Replace('\\', '/')).OrderBy(x => x).ToList();
        Assert.Equal(new[] { "A/A.mkv", "B/B.MP4", "C/standalone.m2ts" }, found);
    }

    [Fact]
    public void SystemFoldersCantBeLibraries()
    {
        Assert.NotNull(Library.WhyNotALibrary(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)));
        var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        if (appData.Length > 0) Assert.NotNull(Library.WhyNotALibrary(Path.Combine(appData, "Something")));
        Assert.NotNull(Library.WhyNotALibrary(Path.Combine(TestEnv.NewDir("lib"), "SteamLibrary")));
        Assert.Null(Library.WhyNotALibrary(TestEnv.NewDir("lib")));
        Assert.Null(Library.WhyNotALibrary(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Videos")));
    }
}

public class SafetyNetTests
{
    [Fact]
    public void EachVersionGetsItsOwnPlaces()
    {
        TestEnv.Init();
        var s = new AppSettings { Handling = OriginalHandling.Delete, SafetyNetFiles = 2 };
        Assert.True(SafetyNet.Claim(s, "2.0.0"));
        Assert.True(SafetyNet.Claim(s, "2.0.0"));
        Assert.False(SafetyNet.Claim(s, "2.0.0"));
        SafetyNet.Release(s); // a failed job gives its place back
        Assert.True(SafetyNet.Claim(s, "2.0.0"));
        Assert.True(SafetyNet.Claim(s, "2.0.1")); // a new version starts again
        Assert.False(SafetyNet.Claim(new AppSettings { Handling = OriginalHandling.MoveToBackup }, "2.0.0"));
    }

    [Fact]
    public void DueOriginalsAreDeleted_OthersWait()
    {
        TestEnv.Init();
        var root = TestEnv.NewDir("purge");
        var net = Path.Combine(root, Transcoder.SafetyFolderName);
        Directory.CreateDirectory(Path.Combine(net, "A"));
        Directory.CreateDirectory(Path.Combine(net, "B"));
        File.WriteAllText(Path.Combine(net, ".plexignore"), "*\n");
        var a = Path.Combine(net, "A", "A.mp4");
        var b = Path.Combine(net, "B", "B.mp4");
        File.WriteAllText(a, "a");
        File.WriteAllText(b, "b");
        var conv = Path.Combine(root, "A", "A.mkv");
        Directory.CreateDirectory(Path.GetDirectoryName(conv)!);
        File.WriteAllText(conv, "new");
        File.WriteAllText(Path.Combine(root, "A", "B.mkv"), "new");
        var h = History.Load(Path.Combine(root, "history.json"));
        h.Put(conv, new FileRecord { Outcome = Outcome.Done, SafetyPath = a, SafetyUntilUtc = DateTime.UtcNow.AddDays(-1) });
        h.Put(Path.Combine(root, "A", "B.mkv"), new FileRecord { Outcome = Outcome.Done, SafetyPath = b, SafetyUntilUtc = DateTime.UtcNow.AddDays(2) });
        var s = new AppSettings { Folders = { root } };

        Assert.Equal(1, SafetyNet.PurgeDue(h, s, _ => { }, DateTime.UtcNow));
        Assert.False(File.Exists(a));
        Assert.False(Directory.Exists(Path.Combine(net, "A")));
        Assert.True(File.Exists(b));
        Assert.Null(h.Peek(conv)!.SafetyPath);

        Assert.Equal(1, SafetyNet.PurgeDue(h, s, _ => { }, DateTime.UtcNow.AddDays(3)));
        Assert.False(Directory.Exists(net)); // only the ignore file was left: the whole folder goes
    }
}
