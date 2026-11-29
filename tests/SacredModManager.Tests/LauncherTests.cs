using SacredModManager.Core.App;
using Xunit;

namespace SacredModManager.Tests;

public class LauncherTests
{
    [Fact]
    public void LaunchersAndTheLastOneSurviveSaveAndLoad()
    {
        using var dir = new TempDir();
        string path = dir.Combine("settings.json");
        var s = new AppSettings
        {
            Launchers = [new GameLauncher { Name = "Gear", Arguments = "-gear-instance" }, new GameLauncher { Name = "gear", Arguments = "dup" }, new GameLauncher { Name = " " }],
            LastLauncher = "Gear",
        };
        SettingsFile.Save(path, s);
        AppSettings back = SettingsFile.Load(path);
        GameLauncher only = Assert.Single(back.Launchers);
        Assert.Equal("-gear-instance", only.Arguments);
        Assert.Equal("Gear", back.LastLauncher);
    }

    [Fact]
    public void AnOldSettingsFileHasNoLaunchers()
    {
        using var dir = new TempDir();
        string path = dir.Combine("settings.json");
        File.WriteAllText(path, "{\"theme\":\"dark\"}");
        AppSettings s = SettingsFile.Load(path);
        Assert.Empty(s.Launchers);
        Assert.Equal(string.Empty, s.LastLauncher);
    }

    [Fact]
    public void TheBuiltInLaunchersAreFoundByTheirExecutable()
    {
        using var dir = new TempDir();
        Assert.Empty(GameLocator.FindBuiltInLaunchers(dir.Path));
        File.WriteAllBytes(dir.Combine("SacredClosedNet.exe"), []);
        File.WriteAllBytes(dir.Combine("SacredReborn.exe"), []);
        Assert.Equal(["Closed Net Client", "ReBorn"], GameLocator.FindBuiltInLaunchers(dir.Path).Select(l => l.Name));
    }
}
