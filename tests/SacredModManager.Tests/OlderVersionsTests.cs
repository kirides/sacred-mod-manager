using SacredModManager.Core.Index;
using Xunit;

namespace SacredModManager.Tests;

public class OlderVersionsTests
{
    [Fact]
    public async Task OlderReleasesAreReadAndApplied()
    {
        string folder = Path.Combine(Path.GetTempPath(), "smm-older-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        string file = Path.Combine(folder, "mod-index.json");
        await File.WriteAllTextAsync(file, """
            {"schema":1,"name":"t","download":{"url":"https://example.com/new.zip"},
             "mods":[{"id":"a","path":"mods/a","version":"2.0","requires":["b"],
               "versions":[{"version":"1.0","requires":[],"download":{"url":"https://example.com/old.zip","sha256":"AB"}},{"version":"0.9"}]}]}
            """, TestContext.Current.CancellationToken);
        try
        {
            IndexCatalog catalog = await new IndexLoader(new Fetcher()).LoadAsync([new Uri(file)], TestContext.Current.CancellationToken);
            CatalogMod mod = Assert.Single(catalog.Mods);
            CatalogRelease release = Assert.Single(mod.Releases);
            CatalogMod old = mod.At(release);
            Assert.Equal(("1.0", "mods/a", "https://example.com/old.zip", "ab"), (old.Version, old.Path, old.DownloadUrl.AbsoluteUri, old.DownloadSha256));
            Assert.Equal(["sacred-gear"], old.Requires);
            Assert.Equal("2.0", mod.Version);
            Assert.Contains(catalog.Warnings, w => w.Contains("older version", StringComparison.Ordinal));
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }
}
