using Xunit;

namespace Any2Hevc.Tests;

public class ProblemTests
{
    static Job J(string path, long size = 4_000_000_000, int w = 1920, int h = 1080, double dur = 6000, string codec = "h264", long vbr = 0) => new()
    {
        Path = path.Replace('/', Path.DirectorySeparatorChar),
        Root = "/lib",
        Media = new MediaInfo { Size = size, Width = w, Height = h, Duration = dur, VideoCodec = codec, VideoBitrate = vbr, FrameRate = "24000/1001" },
    };

    [Fact]
    public void FindsDuplicateMoviesAndEpisodes()
    {
        var p = Problems.Find(new[]
        {
            J("/lib/Movies/Inception (2010)/Inception (2010) - 1080p.mkv"),
            J("/lib/Movies/Inception (2010)/Inception (2010) - 2160p.mkv"),
            J("/lib/TV/Show/Season 1/Show - S01E02 - Pilot.mkv"),
            J("/lib/TV/Show/Season 1/Show.S01E02.720p.WEB.mkv"),
            J("/lib/TV/Show/Season 1/Show - S01E03.mkv"),
        }).Where(x => x.Kind == Problems.Duplicate).ToList();
        Assert.Equal(2, p.Count);
        Assert.Contains(p, x => x.Text.Contains("movie") && x.Paths.Count == 2);
        Assert.Contains(p, x => x.Text.Contains("episode") && x.Paths.Count == 2);
    }

    [Fact]
    public void ExtrasPartsAndEditionsAreNotDuplicates()
    {
        var p = Problems.Find(new[]
        {
            J("/lib/Movies/Alien (1979)/Alien (1979).mkv"),
            J("/lib/Movies/Alien (1979)/Alien (1979) {edition-Director's Cut}.mkv"),
            J("/lib/Movies/Alien (1979)/Featurettes/Alien (1979) - Making of.mkv"),
            J("/lib/Movies/Alien (1979)/Alien (1979)-trailer.mkv"),
            J("/lib/Movies/Long (2001)/Long (2001) - cd1.mkv"),
            J("/lib/Movies/Long (2001)/Long (2001) - cd2.mkv"),
            J("/lib/TV/Show/Season 1/Show - S01E01.mkv"),
            J("/lib/TV/Show/Season 2/Show - S02E01.mkv"),
            J("/lib/TV/Other/Season 1/Other - S01E01.mkv"),
            J("/lib/Flat/1917 (2019).mkv"),
            J("/lib/Flat/1917 Another Film (2020).mkv"),
        });
        Assert.DoesNotContain(p, x => x.Kind == Problems.Duplicate);
    }

    [Fact]
    public void FlagsStarvedAndSdSources_NotOurOwnOrShortOnes()
    {
        var ours = J("/lib/b/Ours (2020).mkv", size: 300_000_000);
        ours.Media!.EncodedByUs = true;
        var p = Problems.Find(new[]
        {
            J("/lib/a/Starved (2020).mkv", vbr: 1_000_000),          // 1 Mbps H.264 1080p
            J("/lib/a/Fine (2020).mkv", vbr: 8_000_000),
            J("/lib/a/FineHevc (2020).mkv", codec: "hevc", vbr: 1_500_000), // HEVC can do more with less
            J("/lib/a/Old (1990).mkv", w: 720, h: 480, vbr: 2_000_000),
            J("/lib/a/Clip.mkv", dur: 120, vbr: 100_000),             // too short to judge
            ours,
        });
        Assert.Equal(new[] { "Starved (2020).mkv" }, p.Where(x => x.Kind == Problems.LowQuality).Select(x => Path.GetFileName(x.Paths[0])));
        Assert.Equal(new[] { "Old (1990).mkv" }, p.Where(x => x.Kind == Problems.Sd).Select(x => Path.GetFileName(x.Paths[0])));
    }

    [Fact]
    public void ReportsMissingSubtitlesFromHistory()
    {
        var dir = TestEnv.NewDir("problems");
        var video = Path.Combine(dir, "Film (2001).mkv");
        File.WriteAllText(video, "x");
        var h = History.Load(Path.Combine(dir, "h.json"));
        h.Put(video, new FileRecord { MissingSubs = new() { "ara" } });
        var p = Problems.Find(new[] { new Job { Path = video, Root = dir } }, h);
        Assert.Contains(p, x => x.Kind == Problems.MissingSubs && x.Text.Contains("Arabic") && x.Paths.Count == 1);
    }

    [Fact]
    public void MissingSubtitles_FoundUnderTheConvertedName()
    {
        // Old Broadcast.ts, Plain Show.mp4 and the .avi became .mkv: the chat counted 2 files without subtitles instead of 5.
        var dir = TestEnv.NewDir("problems-renamed");
        var mkv = Path.Combine(dir, "Show - S01E01.mkv");
        File.WriteAllText(mkv, "x");
        var h = History.Load(Path.Combine(dir, "h.json"));
        h.Put(mkv, new FileRecord { MissingSubs = new() { "eng", "ara" } });
        var job = new Job { Path = Path.Combine(dir, "Show - S01E01.mp4"), NewPath = mkv, Root = dir, State = JobState.Done };
        var p = Problems.Find(new[] { job }, h);
        Assert.Equal(2, p.Count(x => x.Kind == Problems.MissingSubs && x.Paths.Single() == mkv));
    }
}
