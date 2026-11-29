using Xunit;

namespace Any2Hevc.Tests;

public class DurableSaveTests
{
    [Fact]
    public void WriteDurably_ReplacesInOneStep_AndWaitsOutABriefLock()
    {
        var dir = TestEnv.NewDir("durable");
        var file = Path.Combine(dir, "history.json");
        Tools.WriteDurably(file, "{\"a\":1}");
        Assert.Equal("{\"a\":1}", File.ReadAllText(file));

        // Antivirus or a backup holding the file for a moment: the save waits instead of being dropped.
        var held = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read);
        _ = Task.Delay(400).ContinueWith(_ => held.Dispose());
        Tools.WriteDurably(file, "{\"a\":2}");
        Assert.Equal("{\"a\":2}", File.ReadAllText(file));
        Assert.Equal(new[] { file }, Directory.GetFiles(dir)); // no .tmp left behind
    }

    [Fact]
    public void DataStaysNextToTheExe_OnlyWhereItAlreadyIs()
    {
        // An exe put on the Desktop must not scatter settings (with API keys), history and journals there.
        var fresh = TestEnv.NewDir("exe-fresh");
        Assert.False(AppSettings.Portable(fresh));
        Assert.Empty(Directory.GetFileSystemEntries(fresh)); // and no write-test file was left either

        var portable = TestEnv.NewDir("exe-portable");
        File.WriteAllText(Path.Combine(portable, "settings.json"), "{}");
        Assert.True(AppSettings.Portable(portable));
    }
}
