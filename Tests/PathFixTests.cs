using System.Text;
using Xunit;
using Xunit.Abstractions;

namespace Any2Hevc.Tests;

/// <summary>Paths that used to break a step: long names and folders, and a Windows profile name with ' or # in %TEMP%.</summary>
[Collection("ffmpeg")] // also keeps other tests from running while %TEMP% is changed for the whole process
public class PathFixTests
{
    readonly ITestOutputHelper _out;
    public PathFixTests(ITestOutputHelper o) { _out = o; TestEnv.Init(); }

    async Task<Job> Run(string path, AppSettings s)
    {
        var job = new Job { Path = path, Root = s.Folders[0], Media = await MediaInfo.ProbeAsync(path, default), OriginalLanguage = "eng" };
        await new Transcoder(s, EncoderKind.X265, _out.WriteLine, (_, _) => { }).ProcessAsync(job, default);
        return job;
    }

    /// <summary>Runs <paramref name="body"/> with %TEMP% in <paramref name="folder"/>, as under a Windows profile of that name.</summary>
    static async Task<T> WithTemp<T>(string folder, Func<Task<T>> body)
    {
        var names = new[] { "TMP", "TEMP", "TMPDIR" };
        var old = names.Select(Environment.GetEnvironmentVariable).ToArray();
        foreach (var n in names) Environment.SetEnvironmentVariable(n, folder);
        try
        {
            Assert.StartsWith(folder, Path.GetTempPath());
            return await body();
        }
        finally
        {
            for (int i = 0; i < names.Length; i++) Environment.SetEnvironmentVariable(names[i], old[i]);
        }
    }

    [Fact]
    public void LongFileName_TempNameStillFits()
    {
        var dir = TestEnv.NewDir("longname");
        try
        {
            // Names near the limit, as Sonarr/Radarr leave them: ASCII, Japanese (3 bytes each on the NAS), emoji (surrogate pairs).
            foreach (var stem in new[] { new string('a', 226), string.Concat(Enumerable.Repeat("アニメ", 26)), string.Concat(Enumerable.Repeat("🎬", 60)) })
            {
                var temp = Tools.TempFor(Path.Combine(dir, stem + ".mkv"));
                var name = Path.GetFileName(temp);
                Assert.True(Encoding.UTF8.GetByteCount(name) <= 255, $"{name.Length} characters, {Encoding.UTF8.GetByteCount(name)} bytes: {name}");
                Assert.Equal(name, Encoding.UTF8.GetString(Encoding.UTF8.GetBytes(name))); // no half of a surrogate pair
                Assert.Equal(dir, Path.GetDirectoryName(temp));
                Assert.EndsWith(".mkv", name);
                Assert.True(Library.IsOurTemp(temp));
                Assert.StartsWith(Library.TempOwnerStem(temp), stem);
                File.WriteAllText(temp, "x");
            }
            Assert.Equal("Movie (2020)", Library.TempOwnerStem(Tools.TempFor(Path.Combine(dir, "Movie (2020).mkv"))));
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void LongFolder_FreeSpaceIsKnown()
    {
        var root = TestEnv.NewDir("freespace");
        try
        {
            // Around and past Windows' old 260-character limit: a deep season folder of a long series name.
            foreach (int length in new[] { 258, 259, 260, 300, 420 })
            {
                var dir = root;
                while (dir.Length < length) dir = Path.Combine(dir, new string('s', Math.Clamp(length - dir.Length - 1, 1, 200)));
                Directory.CreateDirectory(dir);
                Assert.True(Tools.FreeSpace(dir) is not null, $"{dir.Length} characters");
            }
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public async Task ApostropheInTempFolder_VmafLogsAreWritten()
    {
        var dir = TestEnv.NewDir("apostrophe");
        var src = new MediaBuilder(dir).Seconds(4).Audio("aac", 2, "eng").Build("lib/Movie (2020)/Movie (2020).mkv");
        var s = TestEnv.FastSettings(Path.Combine(dir, "lib"));
        s.DarkScenes = DarkSceneProtection.Strong; // its pass writes two more files named in filter options
        var job = await WithTemp(Path.Combine(dir, "O'Brien", "Temp"), () => Run(src, s));
        Assert.Equal(JobState.Done, job.State);
        Assert.NotNull(job.FullVmaf);
    }

    [Fact]
    public async Task HashInTempFolder_SamplesAreCut()
    {
        var dir = TestEnv.NewDir("hash");
        var src = new MediaBuilder(dir).Seconds(4).Audio("aac", 2, "eng").Build("lib/Movie (2020)/Movie (2020).mkv");
        var s = TestEnv.FastSettings(Path.Combine(dir, "lib"));
        s.FullFileCheck = false; // leaves the sample list as the only place a work path is read back by ffmpeg
        var job = await WithTemp(Path.Combine(dir, "C#dev O'Brien", "Temp"), () => Run(src, s));
        Assert.Equal(JobState.Done, job.State);
    }
}
