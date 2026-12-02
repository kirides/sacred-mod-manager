using SacredModManager.Core.App;
using SacredModManager.Core.Index;
using Xunit;

namespace SacredModManager.Tests;

public class UpdateCheckerTests
{
    private static string Info(string tag, string title, string published, string? url = null)
        => "{\"tag\":\"" + tag + "\",\"title\":\"" + title + "\",\"url\":\"" + (url ?? "https://github.com/kirides/sacred-mod-manager/releases/tag/" + tag)
           + "\",\"published\":\"" + published + "\"}";

    private static Task<UpdateInfo?> Check(string current, string info)
    {
        BuildInfo build = BuildInfo.Parse(current);
        var f = new FakeFetcher().Add(UpdateChecker.InfoUrl(UpdateChecker.Repository, build.Kind).AbsoluteUri, info);
        return new UpdateChecker(f).CheckAsync(build, UpdateChecker.Repository, TestContext.Current.CancellationToken);
    }

    [Theory]
    [InlineData("nightly-20261120-abc1234", BuildKind.Nightly)]
    [InlineData("nightly-20261120-abc1234+sourcehash", BuildKind.Nightly)]
    [InlineData("1.2.3", BuildKind.Release)]
    [InlineData("v2.0", BuildKind.Release)]
    [InlineData("dev", BuildKind.Development)]
    [InlineData("", BuildKind.Development)]
    [InlineData(null, BuildKind.Development)]
    [InlineData("nightly-garbage", BuildKind.Development)]
    [InlineData("nightly-20261340-abc1234", BuildKind.Development)]
    public void BuildInfoParsesTheStamp(string? text, BuildKind kind) => Assert.Equal(kind, BuildInfo.Parse(text).Kind);

    [Fact]
    public void NightlyStampKeepsTheShaAndTheDay()
    {
        BuildInfo b = BuildInfo.Parse("nightly-20261120-ABC1234");
        Assert.Equal("abc1234", b.Sha);
        Assert.Equal(new DateOnly(2026, 11, 20), b.Built);
    }

    [Fact]
    public async Task ANewerNightlyIsOffered()
    {
        UpdateInfo? u = await Check("nightly-20261119-aaaaaaa", Info("nightly-bbbbbbb", "Nightly - 2026-11-20", "2026-11-20T02:17:00Z"));
        Assert.Equal("nightly-bbbbbbb", u!.Tag);
        Assert.Equal("https://github.com/kirides/sacred-mod-manager/releases/tag/nightly-bbbbbbb", u.Url.AbsoluteUri);
    }

    [Fact]
    public async Task TheSameOrAnOlderBuildIsNotOffered()
    {
        Assert.Null(await Check("nightly-20261119-aaaaaaa", Info("nightly-aaaaaaa", "x", "2026-11-19T02:17:00Z")));
        Assert.Null(await Check("nightly-20261125-ccccccc", Info("nightly-bbbbbbb", "x", "2026-11-20T02:17:00Z")));
        Assert.Null(await Check("1.1.0", Info("v1.1.0", "x", "2026-11-19T00:00:00Z")));
    }

    [Fact]
    public async Task ANewerReleaseIsOffered()
        => Assert.Equal("v1.1.0", (await Check("1.0.0", Info("v1.1.0", "x", "2026-11-19T00:00:00Z")))!.Tag);

    [Fact]
    public async Task ADevelopmentBuildNeverAsks()
    {
        var f = new FakeFetcher();
        Assert.Null(await new UpdateChecker(f).CheckAsync(BuildInfo.Parse("dev"), UpdateChecker.Repository, TestContext.Current.CancellationToken));
        Assert.Empty(f.Calls);
    }

    [Fact]
    public async Task GarbageOrANonHttpsPageMeansNoUpdate()
    {
        Assert.Null(await Check("1.0.0", "<html>nope</html>"));
        Assert.Null(await Check("1.0.0", Info("v9.0.0", "x", "2026-11-20T00:00:00Z", "http://evil.example/x")));
    }
}
