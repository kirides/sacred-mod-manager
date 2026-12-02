using SacredModManager.Core.Index;
using SacredModManager.Core.Mods;
using Xunit;

namespace SacredModManager.Tests;

public sealed class AssetVersionTests : IDisposable
{
    private readonly TempDir _root = new();

    public void Dispose() => _root.Dispose();

    [Theory]
    [InlineData("SacredGear-v0.21.1.zip", "0.22.0", "0.21.1")]
    [InlineData("SacredGear-v0.22.0.zip", "0.22.0", null)]
    [InlineData("SacredGear-v0.22.1.zip", "0.22.0", null)]
    [InlineData("Editor-v2.0.zip", "3.1.4", null)] // another numbering
    [InlineData("tool-1.0.0.zip", "2.0.0", null)]
    [InlineData("mods.zip", "1.0.0", null)]
    public void OnlyAnOlderVersionInTheNameCounts(string name, string listed, string? expected)
        => Assert.Equal(expected, AssetVersion.Behind(name, listed));

    [Theory]
    [InlineData("plugin", "https://github.com/o/r/releases/download/n/Gear-v0.21.1.zip", "0.21.1")]
    [InlineData("tool", "https://github.com/o/r/releases/download/n/Gear-v0.21.1.zip", "0.21.1")]
    [InlineData("plugin", "https://github.com/o/r/releases/download/n/Gear-v0.22.0.zip", "0.22.0")]
    [InlineData("plugin", "https://example.com/Gear-v0.21.1.zip", "0.22.0")]
    [InlineData(null, "https://github.com/o/r/releases/download/n/Gear-v0.21.1.zip", "0.22.0")]
    public void AWronglyRecordedVersionIsRepairedOnLoad(string? kind, string url, string expected)
    {
        var registry = new InstallRegistry(_root.Path);
        registry.Save(new InstallRegistryFile { Mods = { ["gear"] = new TrackedMod { Id = "gear", Kind = kind, Version = "0.22.0", PackageUrl = url } } });

        Assert.Equal(expected, registry.Load().Mods["gear"].Version);
    }
}
