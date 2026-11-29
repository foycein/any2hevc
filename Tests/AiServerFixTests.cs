using System.Diagnostics;
using System.IO.Compression;
using Any2Hevc.Ai;
using Any2Hevc.Subs;
using Xunit;

namespace Any2Hevc.Tests;

public class AiServerFixTests
{
    /// <summary>Runs on Windows only (UNC paths, the speech tool, stand-in programs).</summary>
    public sealed class WindowsFactAttribute : FactAttribute
    {
        public WindowsFactAttribute()
        {
            if (!OperatingSystem.IsWindows()) Skip = "Windows only";
        }
    }

    /// <summary>A stand-in program from a few lines of C#, built with the compiler every Windows has (.NET Framework's csc).</summary>
    internal static string StandIn(string dir, string name, string code)
    {
        var csc = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "Microsoft.NET", "Framework64", "v4.0.30319", "csc.exe");
        var src = Path.Combine(dir, name + ".cs");
        File.WriteAllText(src, code);
        var exe = Path.Combine(dir, name + ".exe");
        var r = Tools.RunAsync(csc, new[] { "/nologo", "/out:" + exe, src }, default).GetAwaiter().GetResult();
        Assert.True(r.ExitCode == 0, r.StdOut + r.StdErr);
        return exe;
    }

    internal static bool Gone(int pid)
    {
        try
        {
            using var p = Process.GetProcessById(pid);
            return p.WaitForExit(5000);
        }
        catch (ArgumentException) { return true; } // not running
    }

    /// <summary>An AI folder whose engine, for every backend, is a stand-in that loads forever after <paramref name="code"/>.</summary>
    internal static string NeverReadyEngine(string dir, string code)
    {
        var engine = StandIn(dir, "llama-server", "class P { static void Main(string[] a) { if (System.Array.IndexOf(a, \"--list-devices\") >= 0) return; " +
            code + " System.Threading.Thread.Sleep(-1); } }");
        var ai = Path.Combine(dir, "ai");
        foreach (var backend in new[] { "cuda", "vulkan", "cpu" })
        {
            var rt = Path.Combine(ai, "runtime", $"{AiCatalog.RuntimeTag}-{backend}");
            Directory.CreateDirectory(rt);
            File.Copy(engine, Path.Combine(rt, "llama-server.exe"));
            File.WriteAllText(Path.Combine(rt, ".complete"), AiCatalog.RuntimeTag);
        }
        return ai;
    }

    [WindowsFact]
    public async Task AiThatNeverGetsReady_IsStopped_NotLeftHoldingGraphicsMemory()
    {
        var dir = TestEnv.NewDir("ai-slow");
        // An engine that loads forever: it never answers and never exits.
        var ai = NeverReadyEngine(dir, "System.IO.File.WriteAllText(\"pid.txt\", System.Diagnostics.Process.GetCurrentProcess().Id.ToString());");
        var host = new AiHost(ai, _ => { }) { StartLimit = TimeSpan.FromSeconds(2) };
        try
        {
            await host.StartAsync(testModel: (LibraryTests.Touch(dir, "m.gguf"), LibraryTests.Touch(dir, "mm.gguf")));
            Assert.Equal(AiState.Failed, host.State);
            Assert.False(host.CanWake); // nothing asks the engine that missed its start limit
            var pid = int.Parse(File.ReadAllText(Path.Combine(ai, "runtime", $"{AiCatalog.RuntimeTag}-cpu", "pid.txt")));
            Assert.True(Gone(pid), "the engine that missed its start limit is still running");
        }
        finally { await host.StopAsync(); }
    }

    [Fact]
    public async Task AHealthCheckThatTimesOut_MeansNotReady_NotAStop()
    {
        // An engine that takes the connection and never answers: its load goes on (and fails in time), not as a stop.
        var l = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        l.Start();
        try
        {
            _ = l.AcceptTcpClientAsync();
            var client = new AiClient($"http://127.0.0.1:{((System.Net.IPEndPoint)l.LocalEndpoint).Port}", "k") { Timeout = TimeSpan.FromSeconds(1) };
            Assert.False(await client.HealthyAsync(default));
        }
        finally { l.Stop(); }
    }

    [WindowsFact]
    public async Task AnAiStartStoppedWhileLoading_LeavesNoEngine()
    {
        // StopAsync may look for the engine just before a wake starts it; the start then has to end it itself. Before, it
        // ran on beside the files, holding the 27B's 23 GB for the rest of the session.
        var dir = TestEnv.NewDir("ai-stop-load");
        var ai = NeverReadyEngine(dir, "System.IO.File.WriteAllText(\"pid.txt\", System.Diagnostics.Process.GetCurrentProcess().Id.ToString());");
        var host = new AiHost(ai, _ => { }) { StartLimit = TimeSpan.FromSeconds(1) };
        var (model, mmproj) = (LibraryTests.Touch(dir, "m.gguf"), LibraryTests.Touch(dir, "mm.gguf"));
        await host.StartAsync(testModel: (model, mmproj)); // never ready: it fails, its model chosen
        var exe = Path.Combine(ai, "runtime", $"{AiCatalog.RuntimeTag}-cpu", "llama-server.exe");
        var pidFile = Path.Combine(Path.GetDirectoryName(exe)!, "pid.txt");
        File.Delete(pidFile);
        using (var cts = new CancellationTokenSource())
        {
            var launch = host.LaunchAsync(exe, model, mmproj, 2048, TimeSpan.FromMinutes(5), cts.Token);
            for (int i = 0; !File.Exists(pidFile) && i < 300; i++) await Task.Delay(100);
            await Task.Delay(200); // its pid written
            cts.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => launch);
            Assert.True(Gone(int.Parse(File.ReadAllText(pidFile))), "the start that was stopped left its engine running");
            Assert.Null(host.Engine);

            // Stopped before it started: nothing starts.
            File.Delete(pidFile);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => host.LaunchAsync(exe, model, mmproj, 2048, TimeSpan.FromMinutes(5), cts.Token));
            await Task.Delay(1000);
            Assert.False(File.Exists(pidFile));
        }
        await host.StopAsync();
    }

    [WindowsFact]
    public async Task TheEngine_RunsAboveTheToolsOnAGraphicsCard_LevelWithThemOnTheCpu()
    {
        // His tools run at Normal ("Low CPU priority" off). The engine below them, at BelowNormal, was starved by a full
        // CPU: 113 of its answers took over 10 minutes in a day, and one film's Arabic was lost to them.
        Assert.Equal(System.Diagnostics.ProcessPriorityClass.AboveNormal, AiHost.Priority(false, "cuda"));
        Assert.Equal(System.Diagnostics.ProcessPriorityClass.Normal, AiHost.Priority(true, "vulkan"));
        var dir = TestEnv.NewDir("ai-priority");
        var ai = NeverReadyEngine(dir, "");
        var (model, mmproj) = (LibraryTests.Touch(dir, "m.gguf"), LibraryTests.Touch(dir, "mm.gguf"));
        var exe = Path.Combine(ai, "runtime", $"{AiCatalog.RuntimeTag}-cpu", "llama-server.exe");
        foreach (var (low, expected) in new[] { (false, System.Diagnostics.ProcessPriorityClass.Normal), (true, System.Diagnostics.ProcessPriorityClass.BelowNormal) })
        {
            var host = new AiHost(ai, _ => { }) { StartLimit = TimeSpan.FromSeconds(1), LowPriority = low };
            await host.StartAsync(testModel: (model, mmproj)); // never ready: it fails, its model chosen
            Assert.Equal("cpu", host.Backend); // the stand-in lists no graphics card
            using var cts = new CancellationTokenSource();
            var launch = host.LaunchAsync(exe, model, mmproj, 2048, TimeSpan.FromMinutes(5), cts.Token);
            for (int i = 0; host.Engine is null && i < 200; i++) await Task.Delay(50);
            Assert.Equal(expected, host.Engine!.PriorityClass);
            cts.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => launch);
            await host.StopAsync();
        }
    }

    [WindowsFact]
    public async Task AiServer_EightSlots_EachQuestionKeepsTheContextItHadWithTwo()
    {
        var dir = TestEnv.NewDir("ai-args");
        var ai = NeverReadyEngine(dir, "System.IO.File.WriteAllLines(\"args.txt\", a);");
        var host = new AiHost(ai, _ => { }) { StartLimit = TimeSpan.FromSeconds(2) };
        try
        {
            await host.StartAsync(testModel: (LibraryTests.Touch(dir, "m.gguf"), LibraryTests.Touch(dir, "mm.gguf")));
            var args = string.Join(" ", File.ReadAllLines(Path.Combine(ai, "runtime", $"{AiCatalog.RuntimeTag}-cpu", "args.txt")));
            // The test model had 4096 for two slots: 2048 per question, still, from a pool of two questions' worth (no graphics card here).
            Assert.Contains($"-np {AiHost.Slots} -kvu --kv-unified-per-slot 2048", args);
            Assert.Contains("-c 4096 ", args);
        }
        finally { await host.StopAsync(); }
    }

    [WindowsFact]
    public async Task HalfUnpackedSpeechTool_IsUnpackedAgain()
    {
        TestEnv.Init();
        var dir = TestEnv.NewDir("speech-tool");
        var speech = Path.Combine(dir, "speech");
        // The app stopped while unpacking: the tool is there, the DLLs it needs aren't. The download is still there.
        LibraryTests.Touch(speech, $"{Speech.Tag}-cpu/Release/whisper-cli.exe", "half");
        using (var zip = ZipFile.Open(Path.Combine(speech, "cpu.zip"), ZipArchiveMode.Create))
            foreach (var name in new[] { "Release/whisper-cli.exe", "Release/whisper.dll" })
                using (var w = new StreamWriter(zip.CreateEntry(name).Open())) w.Write("x");
        // Sparse stand-ins of the exact sizes: nothing is downloaded.
        LibraryTests.Touch(speech, "ggml-large-v3-turbo.bin", "x", Speech.ModelBytes);
        LibraryTests.Touch(speech, "ggml-silero-v6.2.0.bin", "x", Speech.VadBytes);
        var audio = Path.Combine(dir, "tone.mka");
        MediaBuilder.Run(new[] { "-y", "-f", "lavfi", "-i", "sine=frequency=700:duration=2", "-c:a", "flac", audio });

        var log = new List<string>();
        await new Speech(dir, new AiHost(dir, log.Add), log.Add).TranscribeAsync(audio, 0, "eng", dir, nvidia: false, default);
        Assert.True(File.Exists(Path.Combine(speech, $"{Speech.Tag}-cpu", "Release", "whisper.dll")), string.Join("\n", log));
    }

    [Fact]
    public void PathMapper_LearnsFromALibraryFolderThatHoldsTheirFolders()
    {
        // \\tower\media as the library folder, holding the movies and tv folders Radarr and Sonarr use.
        var media = Path.Combine(TestEnv.NewDir("parent-map"), "media");
        foreach (var m in new[] { "A (2001)", "B (2002)", "C (2003)" }) Directory.CreateDirectory(Path.Combine(media, "movies", m));
        foreach (var s in new[] { "Show X", "Show Y" }) Directory.CreateDirectory(Path.Combine(media, "tv", s));
        Directory.CreateDirectory(Path.Combine(media, "downloads", "A (2001)")); // a stray copy, not where Radarr's movies are

        var map = new PathMapper();
        int learned = map.Learn(new[] { "/data/media/movies/A (2001)", "/data/media/movies/B (2002)", "/data/media/movies/C (2003)",
            "/data/media/tv/Show X", "/data/media/tv/Show Y" }, new[] { media });
        Assert.Equal(2, learned);
        Assert.Equal(Path.Combine(media, "movies", "B (2002)", "b.mkv"), map.ToLocal("/data/media/movies/B (2002)/b.mkv"));
        Assert.Equal(Path.Combine(media, "tv", "Show X"), map.ToLocal("/data/media/tv/Show X"));
    }

    [WindowsFact]
    public async Task Plex_ShareRootLibrary_RefreshesJustThatFolder()
    {
        using var plex = new FakeServer((req, _) => req.Url!.AbsolutePath == "/library/sections"
            ? (200, """<MediaContainer><Directory key="2" title="TV"><Location path="/data/tv"/></Directory><Directory key="3" title="Movies"><Location path="/data/movies"/></Directory></MediaContainer>""", "text/xml")
            : (200, "", "text/xml"));
        // A whole share as the library folder (only a name here: nothing is opened). Its name is the share's.
        var root = @"\\nas\movies";
        await Plex.RefreshFolderAsync(plex.Url, "token", Path.Combine(root, "Dune (2021)"), new[] { root }, default);
        Assert.Contains(plex.Requests, r => r.Path.StartsWith("/library/sections/3/refresh?path=") &&
                                            Uri.UnescapeDataString(r.Path).EndsWith("/data/movies/Dune (2021)"));
    }
}
