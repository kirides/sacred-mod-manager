using System.Text;
using SacredModManager.Core.Index;
using SacredModManager.Core.Mods;
using Xunit;

namespace SacredModManager.Tests;

public class IndexLoaderKindsTests
{
    private const string Root = "https://example.com/idx/mod-index.json";
    private const string Pkg = "\"download\":{\"url\":\"pkg.zip\"}";

    private static string Index(string mods, string download = Pkg)
        => "{\"schema\":1," + (download.Length == 0 ? "" : download + ",") + "\"mods\":[" + mods + "]}";

    private static async Task<IndexCatalog> Load(string json, string platform = "win-x64", FakeFetcher? f = null)
    {
        f ??= new FakeFetcher();
        f.Add(Root, json);
        return await new IndexLoader(f, platform).LoadAsync([new Uri(Root)], TestContext.Current.CancellationToken);
    }

    private static string Warn(IndexCatalog c) => string.Join("\n", c.Warnings);

    // ---- kinds -------------------------------------------------------------------------------------------------

    [Fact]
    public async Task ModsWithoutKindStayMods()
    {
        IndexCatalog c = await Load(Index("{\"id\":\"a\",\"path\":\"mods/a\"}"));
        CatalogMod m = Assert.Single(c.Mods);
        Assert.Equal(ItemKind.Mod, m.Kind);
        Assert.Equal("mods/a", m.Path);
        Assert.Equal("a", m.FolderName);
        Assert.Equal("", m.InstallTo);
        Assert.Empty(m.InstallFiles);
        Assert.Null(m.Launch);
        Assert.Equal("Mod", m.KindLabel());
    }

    [Fact]
    public async Task PluginReadsInstallFilesAndTo()
    {
        IndexCatalog c = await Load(Index("""
            {"id":"bild","kind":"Plugin","path":"bild\\sub/","install":{"to":"\\dir/","files":["a.dll",{"from":"bin\\b.dll","to":"c.dll"},{"from":"d"}]}}
            """));
        CatalogMod m = Assert.Single(c.Mods);
        Assert.Equal(ItemKind.Plugin, m.Kind);
        Assert.Equal("bild/sub", m.Path);
        Assert.Equal("dir", m.InstallTo);
        Assert.Equal([("a.dll", "a.dll"), ("bin/b.dll", "c.dll"), ("d", "d")], m.InstallFiles.ToArray());
        Assert.Equal("Plugin", m.KindLabel());
    }

    [Theory]
    [InlineData("\"path\":\"\"")]
    [InlineData("\"path\":\".\"")]
    [InlineData("\"path\":\"/\"")]
    [InlineData("\"path\":\"  \"")]
    [InlineData("\"x\":1")]
    public async Task PluginAndToolWithoutAPathUseTheZipRoot(string pathPart)
    {
        IndexCatalog c = await Load(Index("{\"id\":\"p\",\"kind\":\"plugin\"," + pathPart + "},{\"id\":\"t\",\"kind\":\"tool\"," + pathPart + "}"));
        Assert.Equal(2, c.Mods.Count);
        Assert.All(c.Mods, m => Assert.Equal("", m.Path));
        Assert.Empty(c.Warnings);
    }

    [Fact]
    public async Task ToolReadsLaunch()
    {
        IndexCatalog c = await Load(Index("{\"id\":\"ed\",\"kind\":\"tool\",\"install\":{\"launch\":\"bin\\\\Ed.exe\"}}"));
        CatalogMod m = Assert.Single(c.Mods);
        Assert.Equal(ItemKind.Tool, m.Kind);
        Assert.Equal("bin/Ed.exe", m.Launch);
        Assert.Equal("", m.Path);
    }

    [Fact]
    public async Task ToolWithoutLaunchIsFine()
    {
        IndexCatalog c = await Load(Index("{\"id\":\"ed\",\"kind\":\"tool\"}"));
        Assert.Null(Assert.Single(c.Mods).Launch);
    }

    [Fact]
    public async Task LaunchAndFilesOfTheWrongKindAreIgnored()
    {
        IndexCatalog c = await Load(Index("{\"id\":\"m\",\"path\":\"m\",\"install\":{\"launch\":\"x.exe\",\"files\":[\"a\"],\"to\":\"t\"}},{\"id\":\"p\",\"kind\":\"plugin\",\"install\":{\"launch\":\"x.exe\"}}"));
        Assert.All(c.Mods, m => Assert.Null(m.Launch));
        Assert.Empty(c.Mods[0].InstallFiles);
        Assert.Equal("", c.Mods[0].InstallTo);
    }

    [Fact]
    public async Task UnknownKindIsSkippedWithAWarning()
    {
        IndexCatalog c = await Load(Index("{\"id\":\"a\",\"kind\":\"addon\",\"path\":\"a\"},{\"id\":\"b\",\"path\":\"b\"}"));
        Assert.Equal(["b"], c.Mods.Select(m => m.Id).ToArray());
        Assert.Contains("unknown kind 'addon'", Warn(c));
        Assert.Contains("'a'", Warn(c));
        Assert.Equal(1, c.Indexes[0].ModCount);
    }

    [Theory]
    [InlineData("{\"id\":\"a\"}")]
    [InlineData("{\"id\":\"a\",\"path\":\"\"}")]
    [InlineData("{\"id\":\"a\",\"path\":\"../x\"}")]
    [InlineData("{\"id\":\"a\",\"kind\":\"mod\"}")]
    public async Task ModWithoutAValidPathIsStillRejected(string entry)
    {
        IndexCatalog c = await Load(Index(entry));
        Assert.Empty(c.Mods);
        Assert.Contains("no valid path", Warn(c));
    }

    [Fact]
    public async Task WildcardFilesDefaultToTheirLiteralFolderAndKeepAnExplicitTarget()
    {
        IndexCatalog c = await Load(Index("""
            {"id":"w","kind":"plugin","install":{"files":["*.dll","bin/**","lib/*/x?.dll",{"from":"**/*.cfg","to":"conf"}]}}
            """));
        CatalogMod m = Assert.Single(c.Mods);
        Assert.Equal([("*.dll", ""), ("bin/**", "bin"), ("lib/*/x?.dll", "lib"), ("**/*.cfg", "conf")], m.InstallFiles.ToArray());
    }

    [Theory]
    [InlineData("\"..\\\\*.dll\"")]
    [InlineData("\"*/../x.dll\"")]
    [InlineData("\"a/**../x\"")]
    [InlineData("\"a**b\"")]
    [InlineData("\"C:/*.dll\"")]
    [InlineData("\"*:x\"")]
    [InlineData("{\"from\":\"*.dll\",\"to\":\"../up\"}")]
    [InlineData("{\"from\":\"*.dll\",\"to\":\"d*\"}")]
    [InlineData("{\"from\":\"a.dll\",\"to\":\"*.dll\"}")]
    public async Task UnsafeWildcardPatternsAreRejectedWithAWarning(string file)
    {
        IndexCatalog c = await Load(Index("{\"id\":\"p\",\"kind\":\"plugin\",\"install\":{\"files\":[" + file + "]}},{\"id\":\"ok\",\"path\":\"ok\"}"));
        Assert.Equal(["ok"], c.Mods.Select(m => m.Id).ToArray());
        Assert.Contains("skipped 'p'", Warn(c));
    }

    [Theory]
    [InlineData("{\"id\":\"p\",\"kind\":\"plugin\",\"path\":\"../x\"}")]
    [InlineData("{\"id\":\"p\",\"kind\":\"plugin\",\"path\":\"a/../../x\"}")]
    [InlineData("{\"id\":\"p\",\"kind\":\"plugin\",\"path\":\"C:/x\"}")]
    [InlineData("{\"id\":\"p\",\"kind\":\"plugin\",\"install\":{\"to\":\"..\"}}")]
    [InlineData("{\"id\":\"p\",\"kind\":\"plugin\",\"install\":{\"to\":\"a/../../b\"}}")]
    [InlineData("{\"id\":\"p\",\"kind\":\"plugin\",\"install\":{\"to\":\"C:\\\\Windows\"}}")]
    [InlineData("{\"id\":\"p\",\"kind\":\"plugin\",\"install\":{\"files\":[\"../evil.dll\"]}}")]
    [InlineData("{\"id\":\"p\",\"kind\":\"plugin\",\"install\":{\"files\":[\"..\\\\evil.dll\"]}}")]
    [InlineData("{\"id\":\"p\",\"kind\":\"plugin\",\"install\":{\"files\":[\"C:/evil.dll\"]}}")]
    [InlineData("{\"id\":\"p\",\"kind\":\"plugin\",\"install\":{\"files\":[{\"from\":\"a.dll\",\"to\":\"../evil.dll\"}]}}")]
    [InlineData("{\"id\":\"p\",\"kind\":\"plugin\",\"install\":{\"files\":[{\"from\":\"a.dll\",\"to\":\"d:evil.dll\"}]}}")]
    [InlineData("{\"id\":\"p\",\"kind\":\"plugin\",\"install\":{\"files\":[{\"from\":\"a.dll\",\"to\":\"\"}]}}")]
    [InlineData("{\"id\":\"p\",\"kind\":\"plugin\",\"install\":{\"files\":[\"a/./b.dll\"]}}")]
    [InlineData("{\"id\":\"p\",\"kind\":\"plugin\",\"install\":{\"files\":[5]}}")]
    [InlineData("{\"id\":\"p\",\"kind\":\"plugin\",\"install\":{\"files\":[null]}}")]
    [InlineData("{\"id\":\"p\",\"kind\":\"plugin\",\"install\":{\"files\":[{}]}}")]
    [InlineData("{\"id\":\"p\",\"kind\":\"plugin\",\"install\":{\"files\":[\"\"]}}")]
    [InlineData("{\"id\":\"p\",\"kind\":\"tool\",\"install\":{\"launch\":\"../x.exe\"}}")]
    [InlineData("{\"id\":\"p\",\"kind\":\"tool\",\"install\":{\"launch\":\"C:/x.exe\"}}")]
    public async Task UnsafeInstallPathsAreRejectedWithAWarning(string entry)
    {
        IndexCatalog c = await Load(Index(entry + ",{\"id\":\"ok\",\"path\":\"ok\"}"));
        Assert.Equal(["ok"], c.Mods.Select(m => m.Id).ToArray());
        Assert.Contains("skipped 'p'", Warn(c));
    }

    [Fact]
    public async Task LeadingSlashOfAnInstallPathIsTrimmedNotRejected()
    {
        // documented behaviour of CleanPath: "/dir" is read as "dir" below the game folder (an absolute path cannot be expressed)
        IndexCatalog c = await Load(Index("{\"id\":\"p\",\"kind\":\"plugin\",\"install\":{\"to\":\"/etc\",\"files\":[\"/passwd\"]}}"));
        CatalogMod m = Assert.Single(c.Mods);
        Assert.Equal("etc", m.InstallTo);
        Assert.Equal([("passwd", "passwd")], m.InstallFiles.ToArray());
    }

    [Fact]
    public async Task InvalidIdIsRejectedForEveryKind()
    {
        IndexCatalog c = await Load(Index("{\"id\":\"a b\",\"kind\":\"plugin\"},{\"id\":\"../x\",\"kind\":\"tool\"},{\"kind\":\"tool\"}"));
        Assert.Empty(c.Mods);
        Assert.Equal(3, c.Warnings.Count(w => w.Contains("no valid id")));
    }

    [Fact]
    public async Task EveryModRequiresSacredGearButPluginsToolsAndGearItselfDoNot()
    {
        IndexCatalog c = await Load(Index("""
            {"id":"a","path":"a"},
            {"id":"b","path":"b","requires":["sacred-gear>=0.4.1","x"]},
            {"id":"sacred-gear","kind":"plugin","path":"g"},
            {"id":"t","kind":"tool","path":"t"}
            """));
        Assert.Equal(["sacred-gear"], c.Mods.Single(m => m.Id == "a").Requires.ToArray());
        CatalogMod b = c.Mods.Single(m => m.Id == "b");
        Assert.Equal(["sacred-gear", "x"], b.Requires.ToArray());
        Assert.Equal("0.4.1", b.MinVersions["sacred-gear"]);
        Assert.Empty(c.Mods.Single(m => m.Id == "sacred-gear").Requires);
        Assert.Empty(c.Mods.Single(m => m.Id == "t").Requires);
    }

    [Fact]
    public async Task RequiresAreKeptAcrossKinds()
    {
        IndexCatalog c = await Load(Index("""
            {"id":"m","path":"m"},
            {"id":"p","kind":"plugin","requires":["m","bad id","m"]},
            {"id":"t","kind":"tool","requires":["p","m"]}
            """));
        Assert.Equal(["sacred-gear"], c.Mods.Single(m => m.Id == "m").Requires.ToArray()); // the implicit Sacred Gear requirement only
        Assert.Equal(["m"], c.Mods.Single(m => m.Id == "p").Requires.ToArray());
        Assert.Equal(["p", "m"], c.Mods.Single(m => m.Id == "t").Requires.ToArray());
    }

    [Fact]
    public async Task SameIdOfDifferentKindsIsOneEntry()
    {
        IndexCatalog c = await Load(Index("{\"id\":\"x\",\"path\":\"x\"},{\"id\":\"x\",\"kind\":\"plugin\"}"));
        Assert.Equal(ItemKind.Mod, Assert.Single(c.Mods).Kind);
        Assert.Contains("already offered", Warn(c));
    }

    // ---- platforms ---------------------------------------------------------------------------------------------

    [Fact]
    public async Task EntriesForAnotherPlatformAreHiddenSilently()
    {
        string json = Index("""
            {"id":"w","kind":"tool","platforms":["win"]},
            {"id":"l","kind":"tool","platforms":["linux-x64"]},
            {"id":"any","kind":"plugin"},
            {"id":"both","path":"both","platforms":["osx","linux"]}
            """);
        IndexCatalog lin = await Load(json, "linux-x64");
        Assert.Equal(["l", "any", "both"], lin.Mods.Select(m => m.Id).ToArray());
        Assert.Empty(lin.Warnings);
        Assert.Equal(3, lin.Indexes[0].ModCount);

        IndexCatalog win = await Load(json, "win-x64");
        Assert.Equal(["w", "any"], win.Mods.Select(m => m.Id).ToArray());
        Assert.Empty(win.Warnings);
        Assert.Equal(2, win.Indexes[0].ModCount);

        IndexCatalog arm = await Load(json, "linux-arm64");
        Assert.Equal(["any", "both"], arm.Mods.Select(m => m.Id).ToArray());
    }

    [Fact]
    public async Task PlatformsAreLowerCasedOnTheCatalogEntry()
    {
        IndexCatalog c = await Load(Index("{\"id\":\"w\",\"kind\":\"tool\",\"platforms\":[\" WIN-x64 \",\"\"]}"), "win-x64");
        Assert.Equal(["win-x64"], Assert.Single(c.Mods).Platforms.ToArray());
    }

    [Fact]
    public async Task OneIdCanBeOfferedPerPlatform()
    {
        string json = Index("""
            {"id":"ed","kind":"tool","platforms":["win"],"name":"Win","install":{"launch":"Ed.exe"}},
            {"id":"ed","kind":"tool","platforms":["linux"],"name":"Lin","install":{"launch":"ed"}}
            """);
        CatalogMod lin = Assert.Single((await Load(json, "linux-x64")).Mods);
        Assert.Equal("Lin", lin.Name);
        Assert.Equal("ed", lin.Launch);
        CatalogMod win = Assert.Single((await Load(json, "win-x64")).Mods);
        Assert.Equal("Win", win.Name);
    }

    [Fact]
    public async Task AnInvalidEntryForAnotherPlatformStillWarns()
    {
        IndexCatalog c = await Load(Index("{\"id\":\"w\",\"kind\":\"plugin\",\"platforms\":[\"win\"],\"install\":{\"to\":\"..\"}}"), "linux-x64");
        Assert.Empty(c.Mods);
        Assert.Contains("skipped 'w'", Warn(c));
    }

    [Fact]
    public async Task DefaultPlatformIsTheCurrentOne()
    {
        var f = new FakeFetcher();
        string other = Core.App.PlatformInfo.CurrentRid.StartsWith("win", StringComparison.Ordinal) ? "linux" : "win";
        f.Add(Root, Index("{\"id\":\"here\",\"kind\":\"tool\",\"platforms\":[\"" + Core.App.PlatformInfo.CurrentRid + "\"]},{\"id\":\"there\",\"kind\":\"tool\",\"platforms\":[\"" + other + "\"]}"));
        IndexCatalog c = await new IndexLoader(f).LoadAsync([new Uri(Root)], TestContext.Current.CancellationToken);
        Assert.Equal(["here"], c.Mods.Select(m => m.Id).ToArray());
    }
}
