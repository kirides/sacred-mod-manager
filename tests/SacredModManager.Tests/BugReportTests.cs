using System.IO.Compression;
using Xunit;
using System.Security.Cryptography;
using SacredModManager.Core.App;
using SacredModManager.Core.Mods;

namespace SacredModManager.Tests;

public class BugReportTests
{
    private const string Cfg = """
        FULLSCREEN : 0
        LANGUAGE : DE
        GFXLOADING : LOADING0.BMP
        NETWORK_CDKEY : AMVW2Y3MF2OTBTSS9TLC
        NETWORK_CDKEY2 : 3L4FLSIRGBQS8BTCMGE9
        NETWORK_IP_ADDRESS : 10.9.19.20
        NETWORK_LOBBY : sacreduweng.ascaron-net.com
        NETWORK_LOBBYLOGIN : stasha
        NETWORK_PLAYER : Dark Elf
        NETWORK_PORT_LISTEN : 2005
        NETWORK_SESSION : Sacred Gameserver
        NETWORK_PASSWORD :
        SOMETHING_NEW : 192.168.0.4
        OTHER_NEW : my.host.example
        MUSICVOLUME : 64
        """;

    [Fact]
    public void ZipHasTheFiveNewestSavegamesOfTheFolderTheGameUses()
    {
        using var dir = new TempDir();
        string game = dir.Combine("game"), vanilla = Path.Combine(game, "Save"), mod = Path.Combine(game, "mods", "reborn"), redirected = Path.Combine(mod, "save");
        Directory.CreateDirectory(vanilla);
        Directory.CreateDirectory(redirected);
        File.WriteAllBytes(Path.Combine(game, "Sacred.exe"), [1]);
        File.WriteAllText(Path.Combine(mod, "overlay.txt"), "# data\nsaves = save   # own saves\n");
        File.WriteAllBytes(Path.Combine(vanilla, "GAME01.PAK"), [1]);
        var start = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        for (int i = 0; i < 7; i++)
        {
            string path = Path.Combine(redirected, "GAME0" + i + ".PAK");
            File.WriteAllBytes(path, [2]);
            File.SetLastWriteTimeUtc(path, start.AddDays(i));
        }

        File.WriteAllBytes(Path.Combine(redirected, "HERO01.PAK"), [3]);
        InstalledMod[] on = [new InstalledMod { Folder = "reborn", Directory = mod, Enabled = true }];
        InstalledMod[] off = [new InstalledMod { Folder = "reborn", Directory = mod, Enabled = false }];

        // without Sacred Gear, or with the mod switched off, the game's own folder is used
        Assert.Equal(vanilla, BugReport.SaveFolder(game, on));
        File.WriteAllBytes(Path.Combine(game, "SacredGear.dll"), [0]);
        Assert.Equal(vanilla, BugReport.SaveFolder(game, off));
        Assert.Equal(redirected, BugReport.SaveFolder(game, on));

        string zipPath = dir.Combine("report.zip");
        string md = BugReport.WriteZip(new BugReportInput { GameFolder = game, Executable = "Sacred.exe", Mode = PlayMode.Singleplayer, ManagerVersion = "t", Items = on }, zipPath);
        using ZipArchive zip = ZipFile.OpenRead(zipPath);
        Assert.Equal(["saves/GAME02.PAK", "saves/GAME03.PAK", "saves/GAME04.PAK", "saves/GAME05.PAK", "saves/GAME06.PAK"],
            zip.Entries.Select(e => e.FullName).Where(n => n.StartsWith("saves/", StringComparison.Ordinal)).Order(StringComparer.Ordinal));
        Assert.Contains("- `saves/GAME06.PAK` (from `mods/reborn/save`, saved 2026-01-07 00:00 UTC)", md);
    }

    [Fact]
    public void SettingsFilterKeepsHarmlessAndDropsPersonalData()
    {
        FilteredSettings f = SettingsPrivacy.Filter(Cfg);
        string kept = string.Join("\n", f.Lines);
        Assert.Contains("FULLSCREEN : 0", kept);
        Assert.Contains("LANGUAGE : DE", kept);
        Assert.Contains("GFXLOADING : LOADING0.BMP", kept);
        Assert.Contains("NETWORK_PORT_LISTEN : 2005", kept);
        Assert.Contains("MUSICVOLUME : 64", kept);
        foreach (string secret in new[] { "AMVW2Y3MF2OTBTSS9TLC", "3L4FLSIRGBQS8BTCMGE9", "10.9.19.20", "ascaron", "stasha", "Dark Elf", "Gameserver", "192.168.0.4", "my.host.example" })
        {
            Assert.DoesNotContain(secret, kept);
        }

        Assert.Contains("NETWORK_CDKEY", f.Omitted);
        Assert.Contains("SOMETHING_NEW", f.Omitted);
    }

    [Fact]
    public void IniFilterKeepsSectionsOfKeptEntries()
    {
        FilteredSettings f = SettingsPrivacy.Filter("# c\n[Display]\nVSync=1\n[Net]\nLobbyHost=x.y\nUserName=bob\n[UI]\n; note\nScale=0\nPath=C:\\Users\\bob\\x\nShaderCache=D:\\Games\\x\n");
        Assert.Equal(["[Display]", "VSync=1", "[UI]", "Scale=0"], f.Lines);
        Assert.DoesNotContain("[Net]", f.Lines);
        Assert.Equal(4, f.Omitted.Count(o => o.StartsWith("[Net]") || o.StartsWith("[UI]")));
    }

    [Theory]
    [InlineData("Borderless", false)]
    [InlineData("CdKey", true)]
    [InlineData("LobbyHost", true)]
    [InlineData("PLAYER_NAME", true)]
    [InlineData("Scale", false)]
    public void NameRules(string key, bool sensitive) => Assert.Equal(sensitive, SettingsPrivacy.IsSensitiveName(key));

    [Theory]
    [InlineData("12:30:00", false)]
    [InlineData("1600", false)]
    [InlineData("0.75", false)]
    [InlineData("LOADING0.BMP", false)]
    [InlineData("user@example.com", true)]
    [InlineData("https://x.y/z", true)]
    [InlineData("fe80::1ff:fe23:4567:890a", true)]
    public void ValueRules(string value, bool sensitive) => Assert.Equal(sensitive, SettingsPrivacy.IsSensitiveValue(value));

    [Fact]
    public async Task ReportListsTouchedModsExeHashAndFilteredSettings()
    {
        using var dir = new TempDir();
        string game = dir.Combine("game");
        string mods = Path.Combine(game, "mods");
        Directory.CreateDirectory(Path.Combine(mods, "m1"));
        File.WriteAllBytes(Path.Combine(game, "Sacred.exe"), [1, 2, 3]);
        File.WriteAllBytes(Path.Combine(game, "SacredClosedNet.exe"), [4]);
        File.WriteAllBytes(Path.Combine(game, "unins000.exe"), [5]);
        File.WriteAllText(Path.Combine(game, "Settings.cfg"), Cfg);
        File.WriteAllText(Path.Combine(game, "SacredBild_version.txt"), "0.3.4\n");
        string lua = "return { id = 'm1', name = 'M|One', version = '1.0' }";
        File.WriteAllText(Path.Combine(mods, "m1", "mod.lua"), lua);
        File.WriteAllText(Path.Combine(mods, "m1", "main.lua"), "-- edited");
        File.WriteAllText(Path.Combine(mods, "m1", "extra.lua"), "x");
        string Sha(string s) => Convert.ToHexStringLower(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(s)));
        var tracked = new TrackedMod { Id = "m1", Folder = "m1", Version = "1.0", Files = new() { ["mod.lua"] = Sha(lua), ["main.lua"] = Sha("-- original"), ["gone.lua"] = Sha("g") } };

        List<string> exes = BugReport.ListExecutables(game);
        Assert.Equal(["Sacred.exe", "SacredClosedNet.exe"], exes);

        var item = new InstalledMod
        {
            Folder = "m1", Directory = Path.Combine(mods, "m1"), Tracked = tracked, Enabled = true,
            Manifest = await LuaManifestReader.ReadAsync(lua, "mod.lua"),
        };
        string md = BugReport.Build(new BugReportInput
        {
            GameFolder = game, Executable = "SacredClosedNet.exe", Mode = PlayMode.ClosedNet, ManagerVersion = "test", Items = [item], LoadOrder = ["m1"],
        });
        Assert.Contains("| Play mode | Closed net |", md);
        Assert.Contains("| Program | SacredClosedNet.exe |", md);
        Assert.Contains(Convert.ToHexStringLower(SHA256.HashData([4])), md);
        Assert.Contains("| Sacred-Bild | 0.3.4 |", md);
        Assert.Contains("| 1 | mod | M\\|One | m1 | 1.0 | TOUCHED: 1 changed, 1 missing, 1 added |", md);
        Assert.Contains("`main.lua`", md);
        Assert.Contains("`extra.lua`", md);
        Assert.Contains("NETWORK_PORT_LISTEN : 2005", md);
        Assert.DoesNotContain("AMVW2Y3MF2OTBTSS9TLC", md);
        Assert.DoesNotContain("10.9.19.20", md);
        Assert.DoesNotContain(game, md);
    }

    [Fact]
    public void ReportHasSystemInformationAndTheZipRedactedLogs()
    {
        using var dir = new TempDir();
        string game = dir.Combine("game");
        Directory.CreateDirectory(game);
        File.WriteAllBytes(Path.Combine(game, "Sacred.exe"), [1]);
        string secretUser = Environment.UserName;
        File.WriteAllText(Path.Combine(game, "SacredBild.log"), string.Join("\n", ["11:31:51.902 [1] start " + game + @"\mods ok", "11:31:52.000 [1] relay 192.168.1.20 and host.example.com and me@example.org key AMVW2Y3MF2OTBTSS9TLC", @"11:31:53.000 [1] Class::Add fine C:\Users\someone\x"]));
        File.WriteAllText(Path.Combine(game, "SacredGear.log"), "gear line\n");
        var machine = new MachineInfo("Test CPU 9000", 16, 32L << 30, 20L << 30, [new GpuInfo("Test GPU", "1.2.3 (2026-01-01)", 8L << 30, 7L << 30)]);
        string md = BugReport.Build(new BugReportInput { GameFolder = game, Executable = "Sacred.exe", Mode = PlayMode.Singleplayer, ManagerVersion = "t", Items = [], Machine = machine });
        Assert.Contains("| CPU | Test CPU 9000, 16 threads |", md);
        Assert.Contains("| Memory | 32.0 GB total, 20.0 GB available |", md);
        Assert.Contains("| GPU | Test GPU |", md);
        Assert.Contains("| GPU driver | 1.2.3 (2026-01-01) |", md);
        Assert.Contains("| GPU VRAM | 8.0 GB dedicated, 7.0 GB available to applications now |", md);
        Assert.DoesNotContain("relay", md); // no log text in the report itself
        Assert.Contains("- `logs/SacredBild.log`", md);
        Assert.DoesNotContain(game, md);

        File.WriteAllText(Path.Combine(game, "SacredBild.prev.log"), "CRASH: exception c0000005; dump written to " + game + @"\SacredBild-crash-20261202-181500.dmp" + "\nother C:\\x\\SacredBild-crash-20260101-000000.dmp\n");
        File.WriteAllBytes(Path.Combine(game, "SacredBild-crash-20261202-181500.dmp"), [9, 8, 7]);
        File.WriteAllBytes(Path.Combine(game, "SacredBild-crash-20261001-000000.dmp"), [1]); // no log names it
        string path = dir.Combine("report.zip");
        BugReport.WriteZip(new BugReportInput { GameFolder = game, Executable = "Sacred.exe", Mode = PlayMode.Singleplayer, ManagerVersion = "t", Items = [], Machine = machine }, path);

        using ZipArchive zip = ZipFile.OpenRead(path);
        Assert.Equal(["dumps/SacredBild-crash-20261202-181500.dmp", "logs/SacredBild.log", "logs/SacredBild.prev.log", "logs/SacredGear.log", "report.md"],
            zip.Entries.Select(e => e.FullName).Order(StringComparer.Ordinal));
        using var reader = new StreamReader(zip.GetEntry("logs/SacredBild.log")!.Open());
        string log = reader.ReadToEnd();
        Assert.Contains("start <game>", log);
        Assert.Contains("relay <ip> and <host> and <url> key <key>", log);
        Assert.Contains(@"Class::Add fine C:\Users\<user>\x", log);
        Assert.DoesNotContain("192.168.1.20", log);
        Assert.DoesNotContain("someone", log);
        Assert.Equal(3, zip.GetEntry("dumps/SacredBild-crash-20261202-181500.dmp")!.Length);
    }

    [Fact]
    public void SystemInfoReadsWithoutThrowing()
    {
        MachineInfo m = SystemInfo.Read();
        Assert.False(string.IsNullOrWhiteSpace(m.Cpu));
        Assert.True(m.Threads > 0);
        Assert.True(m.TotalMemoryBytes > 0);
    }
}
