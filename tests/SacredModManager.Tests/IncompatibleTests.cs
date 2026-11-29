using System.Text;
using SacredModManager.Core.Index;
using SacredModManager.Core.Mods;
using Xunit;

namespace SacredModManager.Tests;

public class IncompatibleTests
{
    private static async Task<IndexCatalog> Load(string json)
    {
        var f = new FakeFetcher();
        f.Add("https://example.com/i/mod-index.json", Encoding.UTF8.GetBytes(json));
        return await new IndexLoader(f).LoadAsync([new Uri("https://example.com/i/mod-index.json")], TestContext.Current.CancellationToken);
    }

    [Fact]
    public void ManifestReadsTheList()
    {
        ModManifest m = LuaManifestReader.Read("return {id = 'x', incompatible = {'reborn', 'other'}}");
        Assert.Equal(["reborn", "other"], m.Incompatible.ToArray());
        Assert.Empty(LuaManifestReader.Read("return {id = 'x'}").Incompatible);
    }

    [Fact]
    public async Task LoaderKeepsPlainIdsAndDropsSelfAndRecommendedOnes()
    {
        IndexCatalog c = await Load("""
            {"schema":1,"download":{"url":"p.zip"},"mods":[
              {"id":"m","path":"mods/m","recommended":["reborn","theme"],"incompatible":["reborn","m","bad id","reborn"]}]}
            """);
        CatalogMod m = Assert.Single(c.Mods);
        Assert.Equal(["reborn"], m.Incompatible.ToArray());
        Assert.Equal(["theme"], m.Recommended.ToArray());
    }

    [Fact]
    public async Task AnEntryWithoutTheFieldHasNone()
    {
        IndexCatalog c = await Load("""{"schema":1,"download":{"url":"p.zip"},"mods":[{"id":"m","path":"mods/m"}]}""");
        Assert.Empty(Assert.Single(c.Mods).Incompatible);
    }

    private static (string, IEnumerable<string>) Other(string id, params string[] lists) => (id, lists);

    [Fact]
    public void AConflictCountsBothWays()
    {
        (string, IEnumerable<string>)[] others = [Other("a"), Other("b", "me"), Other("c"), Other("me", "a")];
        // me lists c; b lists me; a does not list me (me lists a only through its own entry, which is not asked here)
        Assert.Equal(["b", "c"], Incompatibility.With("me", ["c"], others));
        Assert.Empty(Incompatibility.With("me", [], [Other("a"), Other("c")]));
    }
}
