using System.Diagnostics;
using Xunit;
using Xunit.Abstractions;

namespace Any2Hevc.Tests;

/// <summary>The scan, the junk clean-up, the library-folder check and the safety-net purge, as the Windows review found them.</summary>
public class LibraryFixTests
{
    /// <summary>Junctions, file attributes and drive letters as Windows has them (Linux has none of these).</summary>
    public sealed class WindowsFactAttribute : FactAttribute
    {
        public WindowsFactAttribute()
        {
            if (!OperatingSystem.IsWindows()) Skip = "Windows only";
        }
    }

    readonly ITestOutputHelper _out;
    public LibraryFixTests(ITestOutputHelper o) { _out = o; TestEnv.Init(); }

    static string Touch(string root, string rel, string content = "x") => LibraryTests.Touch(root, rel, content);

    static List<string> Found(AppSettings s, string root) =>
        Library.VideoFiles(s).Select(v => Path.GetRelativePath(root, v.File.FullName).Replace('\\', '/')).OrderBy(x => x).ToList();

    /// <summary>A junction (no admin needed, unlike a folder symlink); remove it with Directory.Delete(link).</summary>
    static string Junction(string link, string target)
    {
        using var p = Process.Start(new ProcessStartInfo("cmd", $"/c mklink /J \"{link}\" \"{target}\"") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true })!;
        p.WaitForExit();
        Assert.True(new DirectoryInfo(link).Attributes.HasFlag(FileAttributes.ReparsePoint), "made the junction " + link);
        return link;
    }

    [WindowsFact]
    public void Junctions_AreNotFollowedOutOfTheLibrary()
    {
        var dir = TestEnv.NewDir("junction");
        var lib = Path.Combine(dir, "lib");
        Touch(lib, "Movie/Movie.mkv");
        // A game folder linked into the library: its intro video, its program and its readme aren't his library's.
        var outside = new[] { Touch(dir, "SomeGame/intro.mp4"), Touch(dir, "SomeGame/SomeGame.exe"), Touch(dir, "SomeGame/readme.txt") };
        var links = new[] { Junction(Path.Combine(lib, "Games"), Path.Combine(dir, "SomeGame")), Junction(Path.Combine(dir, "alias"), lib) };
        try
        {
            var s = new AppSettings { Folders = { lib } };
            Assert.Empty(Library.Clean(s, includeTemp: true, _out.WriteLine));
            Assert.All(outside, f => Assert.True(File.Exists(f), "kept " + f));
            Assert.Equal(new[] { "Movie/Movie.mkv" }, Found(s, lib));
            // A library folder that is itself a junction still works.
            Assert.Equal(new[] { "Movie/Movie.mkv" }, Found(new AppSettings { Folders = { links[1] } }, links[1]));
        }
        finally
        {
            foreach (var l in links) Directory.Delete(l);
        }
    }

    [WindowsFact]
    public void JunctionLoop_DoesNotBreakTheScan()
    {
        var lib = TestEnv.NewDir("loop");
        Touch(lib, "Movie/Movie.mkv");
        var loop = Junction(Path.Combine(lib, "All"), lib);
        try
        {
            var s = new AppSettings { Folders = { lib } };
            Assert.Empty(Library.Clean(s, includeTemp: true, _out.WriteLine));
            Assert.Equal(new[] { "Movie/Movie.mkv" }, Found(s, lib));
        }
        finally
        {
            Directory.Delete(loop);
        }
    }

    [WindowsFact]
    public void SystemAttributeFolders_AreScanned_OldRecycleBinsAreNot()
    {
        var lib = TestEnv.NewDir("system");
        Touch(lib, "Normal (2010)/Normal.mp4");
        Touch(lib, "Up (2009)/Up.mp4");
        var junk = Touch(lib, "Up (2009)/RARBG.txt");
        Touch(lib, "RECYCLER/S-1-5-21-1/Dc1.mp4");
        var binned = Touch(lib, "RECYCLER/S-1-5-21-1/Dc2.txt");
        Touch(lib, "RECYCLED/Dc3.mp4");
        // A folder-icon tool's +s, and old Windows' recycle bins (+h +s), which only their System attribute kept out before.
        File.SetAttributes(Path.Combine(lib, "Up (2009)"), FileAttributes.Directory | FileAttributes.System);
        foreach (var bin in new[] { "RECYCLER", "RECYCLED" })
            File.SetAttributes(Path.Combine(lib, bin), FileAttributes.Directory | FileAttributes.System | FileAttributes.Hidden);
        var s = new AppSettings { Folders = { lib } };
        Assert.Equal(new[] { junk }, Library.Clean(s, includeTemp: true, _out.WriteLine));
        Assert.True(File.Exists(binned));
        Assert.Equal(new[] { "Normal (2010)/Normal.mp4", "Up (2009)/Up.mp4" }, Found(s, lib));
    }

    [WindowsFact]
    public void ReadOnlyJunk_IsDeleted()
    {
        // Windows won't delete a read-only file: it stayed, and every re-check logged "could not delete".
        var lib = TestEnv.NewDir("readonly-junk");
        Touch(lib, "Up (2009)/Up.mp4");
        var junk = Touch(lib, "Up (2009)/RARBG.txt");
        File.SetAttributes(junk, FileAttributes.ReadOnly);
        Assert.Equal(new[] { junk }, Library.Clean(new AppSettings { Folders = { lib } }, includeTemp: true, _out.WriteLine));
        Assert.False(File.Exists(junk));
    }

    [Fact]
    public void ParentOfTheUserFolder_CantBeALibrary()
    {
        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var users = Path.GetDirectoryName(profile)!;
        Assert.NotNull(Library.WhyNotALibrary(users)); // C:\Users: every Desktop and Downloads on the PC
        Assert.NotNull(Library.WhyNotALibrary(users + Path.DirectorySeparatorChar));
        Assert.Null(Library.WhyNotALibrary(Path.Combine(users, "Public")));
        Assert.Null(Library.WhyNotALibrary(Path.Combine(profile, "Videos")));
        Assert.Null(Library.WhyNotALibrary(TestEnv.NewDir("lib")));
    }

    [WindowsFact]
    public void Purge_DriveOffline_KeepsTheCopyOnRecord()
    {
        var dir = TestEnv.NewDir("purge-offline");
        var lib = Path.Combine(dir, "lib");
        var letter = "QRSTUVWXYZ".First(c => !Directory.Exists(c + @":\")); // an unplugged USB drive
        var offline = $@"{letter}:\Movies\{Transcoder.SafetyFolderName}\M\M.mkv";
        var h = History.Load(Path.Combine(dir, "h.json"));
        var m = Touch(lib, "M/M.mkv");
        h.Put(m, new FileRecord { SafetyPath = offline, SafetyUntilUtc = DateTime.UtcNow.AddDays(-1) });
        // A copy that is gone from a drive that is there is still forgotten.
        var n = Touch(lib, "N/N.mkv");
        h.Put(n, new FileRecord { SafetyPath = Path.Combine(lib, Transcoder.SafetyFolderName, "N", "N.mp4"), SafetyUntilUtc = DateTime.UtcNow.AddDays(-1) });
        var s = new AppSettings { Folders = { $@"{letter}:\Movies", lib } };

        Assert.Equal(1, SafetyNet.PurgeDue(h, s, _out.WriteLine, DateTime.UtcNow));
        Assert.Equal(offline, h.Peek(m)!.SafetyPath);
        Assert.NotNull(h.Peek(m)!.SafetyUntilUtc);
        Assert.Null(h.Peek(n)!.SafetyPath);
        // Its folder taken out of the settings while the drive is unplugged: still kept.
        Assert.Equal(0, SafetyNet.PurgeDue(h, new AppSettings { Folders = { lib } }, _out.WriteLine, DateTime.UtcNow));
        Assert.Equal(offline, h.Peek(m)!.SafetyPath);
    }

    [WindowsFact]
    public void Purge_DeletesReadOnlyCopies()
    {
        var dir = TestEnv.NewDir("purge-readonly");
        var lib = Path.Combine(dir, "lib");
        var copy = Touch(lib, $"{Transcoder.SafetyFolderName}/M/M.mp4");
        File.SetAttributes(copy, FileAttributes.ReadOnly); // ticked in Properties, or copied off a disc
        var m = Touch(lib, "M/M.mkv");
        var h = History.Load(Path.Combine(dir, "h.json"));
        h.Put(m, new FileRecord { SafetyPath = copy, SafetyUntilUtc = DateTime.UtcNow.AddDays(-1) });
        try
        {
            Assert.Equal(1, SafetyNet.PurgeDue(h, new AppSettings { Folders = { lib } }, _out.WriteLine, DateTime.UtcNow));
            Assert.False(File.Exists(copy));
            Assert.Null(h.Peek(m)!.SafetyPath);
        }
        finally
        {
            if (File.Exists(copy)) File.SetAttributes(copy, FileAttributes.Normal);
        }
    }
}
