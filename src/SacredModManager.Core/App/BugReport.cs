using System.Globalization;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using SacredModManager.Core.Mods;

namespace SacredModManager.Core.App;

/// <summary>How the player was playing when the problem happened.</summary>
public enum PlayMode
{
    Singleplayer,
    Lan,
    OpenNet,
    ClosedNet,
}

public static class PlayModes
{
    public static IReadOnlyList<PlayMode> All { get; } = [PlayMode.Singleplayer, PlayMode.Lan, PlayMode.OpenNet, PlayMode.ClosedNet];

    public static string Describe(PlayMode mode) => mode switch
    {
        PlayMode.Singleplayer => "Singleplayer",
        PlayMode.Lan => "LAN",
        PlayMode.OpenNet => "Open net",
        _ => "Closed net",
    };
}

/// <summary>Everything a bug report is made from.</summary>
public sealed class BugReportInput
{
    public required string GameFolder { get; init; }

    /// <summary>File name of the program the player starts Sacred with (in the game folder).</summary>
    public required string Executable { get; init; }

    public required PlayMode Mode { get; init; }

    /// <summary>The player's own words; empty gives the headings to fill in.</summary>
    public string Description { get; init; } = string.Empty;

    public required string ManagerVersion { get; init; }
    public required IReadOnlyList<InstalledMod> Items { get; init; }

    /// <summary>Ids of the mods in the order Gear loads them (can be empty).</summary>
    public IReadOnlyList<string> LoadOrder { get; init; } = [];

    public DateTime NowUtc { get; init; } = DateTime.UtcNow;

    /// <summary>The machine (processor, memory, graphics); null reads it from the system.</summary>
    public MachineInfo? Machine { get; init; }
}

/// <summary>Builds the markdown bug report (for GitHub or Discord) from the game folder and the installed mods.</summary>
public static partial class BugReport
{
    private const int MaxListed = 20;
    private const int MaxSavegames = 5;

    /// <summary>Programs of the game folder the player can pick (the manager itself and uninstallers are not listed), Sacred.exe first.</summary>
    public static List<string> ListExecutables(string gameFolder)
    {
        var list = new List<string>();
        if (!Directory.Exists(gameFolder))
        {
            return list;
        }

        string? own = AppExecutable.Path() is { } p ? Path.GetFileName(p) : null;
        foreach (string file in Directory.EnumerateFiles(gameFolder, "*.exe", SearchOption.TopDirectoryOnly))
        {
            string name = Path.GetFileName(file);
            if (UninstallerName().IsMatch(name) || own is not null && string.Equals(name, own, PathRules.Comparison) || name.StartsWith("Gear Mod Manager", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            list.Add(name);
        }

        list.Sort((a, b) =>
        {
            bool sa = string.Equals(a, "Sacred.exe", StringComparison.OrdinalIgnoreCase), sb = string.Equals(b, "Sacred.exe", StringComparison.OrdinalIgnoreCase);
            return sa != sb ? (sa ? -1 : 1) : string.Compare(a, b, StringComparison.OrdinalIgnoreCase);
        });
        return list;
    }

    [GeneratedRegex(@"^unins\d*\.exe$", RegexOptions.IgnoreCase)]
    private static partial Regex UninstallerName();

    public static string Build(BugReportInput input)
    {
        var sb = new StringBuilder();
        sb.Append("# Sacred bug report\n\n");
        sb.Append("_Made by Gear Mod Manager ").Append(input.ManagerVersion).Append(" on ").Append(input.NowUtc.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)).Append(" UTC. "
            + "Personal data (CD keys, names, addresses) is left out._\n\n");

        sb.Append("## What went wrong\n\n");
        if (string.IsNullOrWhiteSpace(input.Description))
        {
            sb.Append("**What happened:**\n\n**What I expected:**\n\n**How to make it happen again:**\n\n");
        }
        else
        {
            sb.Append(input.Description.Trim().Replace("\r\n", "\n", StringComparison.Ordinal)).Append("\n\n");
        }

        AppendGame(sb, input);
        AppendMods(sb, input);
        AppendSystem(sb, input.Machine ?? SystemInfo.Read());
        AppendSettings(sb, input.GameFolder);
        AppendAttachments(sb, input);
        return sb.ToString().Replace("\r\n", "\n", StringComparison.Ordinal);
    }

    private static void AppendGame(StringBuilder sb, BugReportInput input)
    {
        string exe = Path.Combine(input.GameFolder, input.Executable);
        sb.Append("## Game\n\n| | |\n|---|---|\n");
        sb.Append("| Play mode | ").Append(PlayModes.Describe(input.Mode)).Append(" |\n");
        sb.Append("| Program | ").Append(Cell(input.Executable)).Append(" |\n");
        if (File.Exists(exe))
        {
            sb.Append("| SHA-256 | `").Append(HashFile(exe)).Append("` |\n");
            sb.Append("| Size | ").Append(new FileInfo(exe).Length.ToString("N0", CultureInfo.InvariantCulture)).Append(" bytes |\n");
            string? fileVersion = FileVersion(exe);
            if (fileVersion is not null)
            {
                sb.Append("| File version | ").Append(Cell(fileVersion)).Append(" |\n");
            }
        }
        else
        {
            sb.Append("| SHA-256 | (the file is not there) |\n");
        }

        sb.Append("| Sacred-Bild | ").Append(Cell(VersionOf(input, "sacred-bild", "SacredBild_version.txt", "ddraw.dll", "SacredBild"))).Append(" |\n");
        sb.Append("| Sacred Gear | ").Append(Cell(VersionOf(input, "sacred-gear", "SacredGear_version.txt", "SacredGear.dll", "Sacred Gear"))).Append(" |\n\n");
    }

    /// <summary>The version of a plugin as the DLL, its version file and the manager's record tell it.</summary>
    private static string VersionOf(BugReportInput input, string pluginId, string versionFile, string dll, string product)
    {
        string? fromDll = null;
        string dllPath = Path.Combine(input.GameFolder, dll);
        if (File.Exists(dllPath) && VersionResource(dllPath) is { } info && !string.IsNullOrWhiteSpace(info.FileVersion))
        {
            // another ddraw.dll (a wrapper) must not pass for Sacred-Bild
            if (!string.Equals(info.ProductName?.Trim(), product, StringComparison.OrdinalIgnoreCase))
            {
                return dll + " is not " + product + " (" + (info.ProductName?.Trim() is { Length: > 0 } other ? other : "unnamed") + " " + info.FileVersion.Trim() + ")";
            }

            fromDll = info.FileVersion.Trim();
        }

        string? fromFile = null;
        try
        {
            string path = Path.Combine(input.GameFolder, versionFile);
            if (File.Exists(path))
            {
                fromFile = File.ReadLines(path).Select(l => l.Trim()).FirstOrDefault(l => l.Length > 0);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }

        InstalledMod? plugin = input.Items.FirstOrDefault(i => i.Kind == ItemKind.Plugin && string.Equals(i.Id, pluginId, StringComparison.OrdinalIgnoreCase));
        string managed = plugin?.Version ?? string.Empty;
        return DescribeVersion(dll, fromDll, fromFile, managed);
    }

    /// <summary>The DLL's own version counts (then the version file, then the manager's record); every source that disagrees with it is named.</summary>
    public static string DescribeVersion(string dll, string? fromDll, string? fromFile, string? managed)
    {
        string? shown = new[] { fromDll, fromFile, managed }.FirstOrDefault(v => !string.IsNullOrEmpty(v));
        if (shown is null)
        {
            return "not found";
        }

        var notes = new List<string>();
        if (!string.IsNullOrEmpty(fromFile) && fromFile != shown)
        {
            notes.Add("version file says " + fromFile);
        }

        if (!string.IsNullOrEmpty(managed) && managed != shown)
        {
            notes.Add("manager installed " + managed);
        }

        if (notes.Count > 0 && !string.IsNullOrEmpty(fromDll))
        {
            notes.Insert(0, "from " + dll);
        }

        return notes.Count > 0 ? shown + " (" + string.Join("; ", notes) + ")" : shown;
    }

    private static void AppendMods(StringBuilder sb, BugReportInput input)
    {
        var shown = input.Items.Where(i => i.Kind != ItemKind.Tool).ToList();
        var enabled = shown.Where(i => i.Enabled).ToList();
        int Order(InstalledMod m)
        {
            int at = m.Kind == ItemKind.Mod ? input.LoadOrder.ToList().IndexOf(m.Id) : -1;
            return m.Kind == ItemKind.Plugin ? -1 : at < 0 ? int.MaxValue : at;
        }

        enabled = [.. enabled.OrderBy(Order).ThenBy(m => m.Id, StringComparer.OrdinalIgnoreCase)];

        sb.Append("## Enabled mods and plugins (").Append(enabled.Count.ToString(CultureInfo.InvariantCulture)).Append(")\n\n");
        var touched = new List<(InstalledMod Item, Touch Touch)>();
        if (enabled.Count == 0)
        {
            sb.Append("_None._\n\n");
        }
        else
        {
            sb.Append("| Load | Type | Name | Id | Version | Files |\n|---|---|---|---|---|---|\n");
            foreach (InstalledMod m in enabled)
            {
                Touch t = Inspect(m);
                if (t.IsTouched)
                {
                    touched.Add((m, t));
                }

                int at = m.Kind == ItemKind.Mod ? input.LoadOrder.ToList().IndexOf(m.Id) : -1;
                sb.Append("| ").Append(at >= 0 ? (at + 1).ToString(CultureInfo.InvariantCulture) : "-")
                    .Append(" | ").Append(m.Kind == ItemKind.Plugin ? "plugin" : "mod")
                    .Append(" | ").Append(Cell(m.DisplayName))
                    .Append(" | ").Append(Cell(m.Id))
                    .Append(" | ").Append(Cell(m.Version.Length > 0 ? m.Version : "?"))
                    .Append(" | ").Append(Cell(t.Summary)).Append(" |\n");
            }

            sb.Append('\n');
        }

        if (touched.Count > 0)
        {
            sb.Append("<details><summary>Touched files (").Append(touched.Count.ToString(CultureInfo.InvariantCulture)).Append(touched.Count == 1 ? " item" : " items").Append(")</summary>\n\n");
            sb.Append("Touched means: changed after the manager installed it, deleted, or (mods) extra scripts added. Names are relative to the mod folder (plugins: the game folder).\n\n");
            foreach ((InstalledMod item, Touch t) in touched)
            {
                sb.Append("**").Append(Cell(item.DisplayName)).Append("**\n\n");
                AppendNames(sb, "changed", t.Changed);
                AppendNames(sb, "missing", t.Missing);
                AppendNames(sb, "added", t.Added);
                sb.Append('\n');
            }

            sb.Append("</details>\n\n");
        }

        var plugins = shown.Where(i => i.Kind == ItemKind.Plugin && i.Tracked is not null).ToList();
        if (plugins.Count > 0)
        {
            sb.Append("<details><summary>Plugin files (SHA-256 on disk now)</summary>\n\n```\n");
            foreach (InstalledMod p in plugins)
            {
                foreach (string rel in p.Tracked!.Files.Keys.OrderBy(k => k, StringComparer.OrdinalIgnoreCase))
                {
                    string path = Path.Combine(p.Directory, rel.Replace('/', Path.DirectorySeparatorChar));
                    sb.Append(File.Exists(path) ? HashFile(path) : "(missing)".PadRight(64)).Append("  ").Append(rel).Append('\n');
                }
            }

            sb.Append("```\n</details>\n\n");
        }

        var off = shown.Where(i => !i.Enabled).ToList();
        if (off.Count > 0)
        {
            sb.Append("<details><summary>Installed but switched off (").Append(off.Count.ToString(CultureInfo.InvariantCulture)).Append(")</summary>\n\n");
            foreach (InstalledMod m in off.OrderBy(m => m.Id, StringComparer.OrdinalIgnoreCase))
            {
                sb.Append("- ").Append(Cell(m.DisplayName)).Append(" `").Append(m.Version.Length > 0 ? m.Version : "?").Append("`\n");
            }

            sb.Append("\n</details>\n\n");
        }
    }

    private static void AppendNames(StringBuilder sb, string what, List<string> names)
    {
        if (names.Count == 0)
        {
            return;
        }

        sb.Append("- ").Append(what).Append(": ").Append(string.Join(", ", names.Take(MaxListed).Select(n => "`" + n + "`")));
        if (names.Count > MaxListed)
        {
            sb.Append(", and ").Append((names.Count - MaxListed).ToString(CultureInfo.InvariantCulture)).Append(" more");
        }

        sb.Append('\n');
    }

    private static void AppendSettings(StringBuilder sb, string gameFolder)
    {
        // the game's own file is Settings.cfg; sacred.cfg is how it is often called
        foreach (string name in new[] { "Settings.cfg", "sacred.cfg", "SacredBild.ini" })
        {
            string path = Path.Combine(gameFolder, name);
            if (!File.Exists(path) || name == "sacred.cfg" && File.Exists(Path.Combine(gameFolder, "Settings.cfg")))
            {
                continue;
            }

            FilteredSettings f;
            try
            {
                f = SettingsPrivacy.Filter(File.ReadAllText(path));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                continue;
            }

            sb.Append("<details><summary>").Append(name).Append(" (").Append(f.Lines.Count(l => !l.StartsWith('[')).ToString(CultureInfo.InvariantCulture)).Append(" settings)</summary>\n\n```ini\n");
            foreach (string l in f.Lines)
            {
                sb.Append(l).Append('\n');
            }

            sb.Append("```\n");
            if (f.Omitted.Count > 0)
            {
                sb.Append("\nLeft out as personal data (").Append(f.Omitted.Count.ToString(CultureInfo.InvariantCulture)).Append("): ").Append(string.Join(", ", f.Omitted.Distinct())).Append('\n');
            }

            sb.Append("</details>\n\n");
        }
    }

    private static void AppendSystem(StringBuilder sb, MachineInfo m)
    {
        sb.Append("## System\n\n| | |\n|---|---|\n");
        sb.Append("| OS | ").Append(Cell(RuntimeInformation.OSDescription)).Append(" (").Append(RuntimeInformation.OSArchitecture).Append(") |\n");
        sb.Append("| CPU | ").Append(Cell(m.Cpu)).Append(", ").Append(m.Threads.ToString(CultureInfo.InvariantCulture)).Append(" threads |\n");
        sb.Append("| Memory | ").Append(Memory(m)).Append(" |\n");
        if (m.Gpus.Count == 0)
        {
            sb.Append("| GPU | unknown |\n");
        }

        for (int i = 0; i < m.Gpus.Count; i++)
        {
            GpuInfo g = m.Gpus[i];
            string label = m.Gpus.Count > 1 ? "GPU " + (i + 1).ToString(CultureInfo.InvariantCulture) : "GPU";
            sb.Append("| ").Append(label).Append(" | ").Append(Cell(g.Name)).Append(" |\n");
            sb.Append("| ").Append(label).Append(" driver | ").Append(Cell(g.Driver)).Append(" |\n");
            sb.Append("| ").Append(label).Append(" VRAM | ").Append(g.DedicatedVramBytes > 0 ? Gb(g.DedicatedVramBytes) + " dedicated" : "unknown")
                .Append(g.VramBudgetBytes is { } b ? ", " + Gb(b) + " available to applications now" : string.Empty).Append(" |\n");
        }

        sb.Append('\n');
    }

    private static string Memory(MachineInfo m)
        => m.TotalMemoryBytes <= 0 ? "unknown" : Gb(m.TotalMemoryBytes) + " total" + (m.AvailableMemoryBytes is { } a ? ", " + Gb(a) + " available" : string.Empty);

    private static string Gb(long bytes) => (bytes / 1073741824.0).ToString("0.0", CultureInfo.InvariantCulture) + " GB";

    // ---- attachments --------------------------------------------------------------------------------------------

    /// <summary>What goes into the zip besides the report: every log of Sacred-Bild and Sacred Gear (this run and the earlier ones) and the crash dumps they name.</summary>
    public static (IReadOnlyList<string> Logs, IReadOnlyList<string> Dumps) Attachments(string gameFolder)
    {
        if (!Directory.Exists(gameFolder))
        {
            return ([], []);
        }

        // SacredBild.log, SacredBild.prev.log, SacredBild.prev2.log, SacredBild-server.log, SacredGear-blocked.log, ...
        List<string> logs = Directory.EnumerateFiles(gameFolder, "*.log", SearchOption.TopDirectoryOnly)
            .Where(f => LogName().IsMatch(Path.GetFileName(f)))
            .Order(StringComparer.OrdinalIgnoreCase).ToList();

        var dumps = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string log in logs)
        {
            try
            {
                foreach (string line in ReadShared(log))
                {
                    foreach (Match m in DumpName().Matches(line))
                    {
                        // only the file name counts, and only in the game folder: a log line cannot pull in a file from elsewhere
                        string path = Path.Combine(gameFolder, m.Value);
                        if (File.Exists(path))
                        {
                            dumps.Add(path);
                        }
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }

        return (logs, dumps.ToList());
    }

    [GeneratedRegex(@"^Sacred(Bild|Gear)[\w.-]*\.log$", RegexOptions.IgnoreCase)]
    private static partial Regex LogName();

    // "SacredBild-crash-20261202-181500.dmp" at the end of a path; the "-*.dmp" of the start-up line does not match
    [GeneratedRegex(@"Sacred[\w-]*-\d{8}-\d{6}\.dmp", RegexOptions.IgnoreCase)]
    private static partial Regex DumpName();

    /// <summary>
    /// The folder the game reads and writes its savegames in: <c>Save\</c> of the game folder, unless Sacred Gear is there and a switched-on mod
    /// redirects it with <c>saves = folder</c> in its <c>overlay.txt</c> (ReBorn does). With several such mods Gear takes the first by folder name.
    /// </summary>
    public static string SaveFolder(string gameFolder, IReadOnlyList<InstalledMod> items)
    {
        if (File.Exists(Path.Combine(gameFolder, "SacredGear.dll")))
        {
            foreach (InstalledMod mod in items.Where(i => i.Kind == ItemKind.Mod && i.Enabled).OrderBy(i => i.Folder, StringComparer.OrdinalIgnoreCase))
            {
                if (SaveRule(mod.Directory) is { } redirected)
                {
                    return redirected;
                }
            }
        }

        // the game writes "SAVE\", the folder on disk is usually "Save": this matters where names are case sensitive
        return Directory.Exists(gameFolder)
            ? Directory.EnumerateDirectories(gameFolder).FirstOrDefault(d => string.Equals(Path.GetFileName(d), "save", StringComparison.OrdinalIgnoreCase)) ?? Path.Combine(gameFolder, "Save")
            : Path.Combine(gameFolder, "Save");
    }

    /// <summary>The folder of a mod's <c>saves =</c> rule, read the way Sacred Gear reads it; null without one.</summary>
    private static string? SaveRule(string modFolder)
    {
        string? folder = null;
        try
        {
            string path = Path.Combine(modFolder, "overlay.txt");
            if (!File.Exists(path))
            {
                return null;
            }

            foreach (string raw in File.ReadLines(path))
            {
                string line = raw.Split('#')[0];
                int eq = line.IndexOf('=');
                if (eq < 0 || !line[..eq].Trim().Equals("saves", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                string value = line[(eq + 1)..].Trim();
                // the target must be inside the mod's folder
                if (value.Contains("..", StringComparison.Ordinal) || value.Length > 1 && value[1] == ':' || value.StartsWith('\\') || value.StartsWith('/'))
                {
                    continue;
                }

                folder = Path.Combine(modFolder, value.Replace('\\', Path.DirectorySeparatorChar).Replace('/', Path.DirectorySeparatorChar).TrimEnd(Path.DirectorySeparatorChar));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }

        return folder;
    }

    /// <summary>The newest savegames (<c>GAMEnn.PAK</c>) of the save folder in use, newest first, so today's come before older ones.</summary>
    public static IReadOnlyList<string> Savegames(string gameFolder, IReadOnlyList<InstalledMod> items)
    {
        string folder = SaveFolder(gameFolder, items);
        try
        {
            return !Directory.Exists(folder)
                ? []
                : new DirectoryInfo(folder).EnumerateFiles()
                    .Where(f => SavegameName().IsMatch(f.Name))
                    .OrderByDescending(f => f.LastWriteTimeUtc)
                    .ThenBy(f => f.Name, StringComparer.OrdinalIgnoreCase)
                    .Take(MaxSavegames)
                    .Select(f => f.FullName)
                    .ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    [GeneratedRegex(@"^GAME\d+\.PAK$", RegexOptions.IgnoreCase)]
    private static partial Regex SavegameName();

    /// <summary>The lines of a log; the game may be running and writing it.</summary>
    private static IEnumerable<string> ReadShared(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(stream);
        while (reader.ReadLine() is { } line)
        {
            yield return line;
        }
    }

    /// <summary>
    /// Writes the report as a zip: <c>report.md</c>, <c>logs/</c> (complete, with paths, names, addresses and keys replaced), <c>dumps/</c>
    /// (the crash dumps as they are: memory cannot be filtered) and <c>saves/</c> (the newest savegames, as they are).
    /// </summary>
    public static string WriteZip(BugReportInput input, string zipPath)
    {
        string report = Build(input);
        (IReadOnlyList<string> logs, IReadOnlyList<string> dumps) = Attachments(input.GameFolder);
        List<(string, string)> literals = Secrets(input.GameFolder);
        var utf8 = new UTF8Encoding(false);

        using FileStream file = File.Create(zipPath);
        using var zip = new ZipArchive(file, ZipArchiveMode.Create);
        using (var writer = new StreamWriter(zip.CreateEntry("report.md").Open(), utf8))
        {
            writer.Write(report);
        }

        foreach (string log in logs)
        {
            using var writer = new StreamWriter(zip.CreateEntry("logs/" + Path.GetFileName(log)).Open(), utf8);
            try
            {
                foreach (string line in ReadShared(log))
                {
                    writer.Write(SettingsPrivacy.RedactText(line, literals));
                    writer.Write('\n');
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                writer.Write("(this log could not be read completely)\n");
            }
        }

        foreach ((string folder, string path) in dumps.Select(d => ("dumps/", d)).Concat(Savegames(input.GameFolder, input.Items).Select(s => ("saves/", s))))
        {
            FileStream source;
            try
            {
                source = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                continue;
            }

            using (source)
            using (Stream target = zip.CreateEntry(folder + Path.GetFileName(path)).Open())
            {
                source.CopyTo(target);
            }
        }

        return report;
    }

    private static List<(string, string)> Secrets(string gameFolder)
    {
        var literals = new List<(string, string)> { (gameFolder.TrimEnd('\\', '/'), "<game>") };
        string profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (profile.Length > 0)
        {
            literals.Add((profile.TrimEnd('\\', '/'), "<profile>"));
        }

        literals.Add((Environment.UserName, "<user>"));
        literals.Add((Environment.MachineName, "<pc>"));
        return literals;
    }

    private static void AppendAttachments(StringBuilder sb, BugReportInput input)
    {
        (IReadOnlyList<string> logs, IReadOnlyList<string> dumps) = Attachments(input.GameFolder);
        IReadOnlyList<string> saves = Savegames(input.GameFolder, input.Items);
        sb.Append("## Attached files\n\nIn the zip next to this report:\n\n");
        if (logs.Count + dumps.Count + saves.Count == 0)
        {
            sb.Append("_No logs, crash dumps or savegames were found._\n");
            return;
        }

        foreach ((string folder, string path) in logs.Select(l => ("logs/", l)).Concat(dumps.Select(d => ("dumps/", d))))
        {
            sb.Append("- `").Append(folder).Append(Path.GetFileName(path)).Append("`\n");
        }

        // relative to the game folder: which folder it is tells whether a mod redirected the saves
        string saveFolder = Path.GetRelativePath(input.GameFolder, SaveFolder(input.GameFolder, input.Items)).Replace('\\', '/');
        foreach (string save in saves)
        {
            sb.Append("- `saves/").Append(Path.GetFileName(save)).Append("` (from `").Append(saveFolder).Append("`, saved ")
                .Append(File.GetLastWriteTimeUtc(save).ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)).Append(" UTC)\n");
        }
    }

    // ---- touched ------------------------------------------------------------------------------------------------

    private sealed class Touch
    {
        public List<string> Changed { get; } = [];
        public List<string> Missing { get; } = [];
        public List<string> Added { get; } = [];
        public string Summary { get; set; } = string.Empty;
        public bool IsTouched => Changed.Count + Missing.Count + Added.Count > 0;
    }

    /// <summary>Compares the files on disk with what the manager wrote (hash). A mod put there by hand has no record, so it cannot be compared.</summary>
    private static Touch Inspect(InstalledMod m)
    {
        var t = new Touch();
        if (m.Tracked is null)
        {
            t.Summary = "not installed by the manager (cannot compare)";
            return t;
        }

        foreach ((string rel, string hash) in m.Tracked.Files)
        {
            string path = Path.Combine(m.Directory, rel.Replace('/', Path.DirectorySeparatorChar));
            if (!File.Exists(path))
            {
                t.Missing.Add(rel);
            }
            else if (!string.Equals(HashFile(path), hash, StringComparison.OrdinalIgnoreCase))
            {
                t.Changed.Add(rel);
            }
        }

        if (m.Kind == ItemKind.Mod && Directory.Exists(m.Directory))
        {
            // scripts the manager did not write; data the mod saved itself (not scripts) is normal
            foreach (string file in Directory.EnumerateFiles(m.Directory, "*.lua", SearchOption.AllDirectories))
            {
                string rel = Path.GetRelativePath(m.Directory, file).Replace('\\', '/');
                if (!m.Tracked.Files.Keys.Contains(rel, StringComparer.OrdinalIgnoreCase) && !string.Equals(rel, "config.lua", StringComparison.OrdinalIgnoreCase))
                {
                    t.Added.Add(rel);
                }
            }
        }

        t.Changed.Sort(StringComparer.OrdinalIgnoreCase);
        t.Missing.Sort(StringComparer.OrdinalIgnoreCase);
        t.Added.Sort(StringComparer.OrdinalIgnoreCase);
        var parts = new List<string>();
        if (t.Changed.Count > 0)
        {
            parts.Add(t.Changed.Count + " changed");
        }

        if (t.Missing.Count > 0)
        {
            parts.Add(t.Missing.Count + " missing");
        }

        if (t.Added.Count > 0)
        {
            parts.Add(t.Added.Count + " added");
        }

        t.Summary = parts.Count == 0 ? "untouched" : "TOUCHED: " + string.Join(", ", parts);
        return t;
    }

    // ---- helpers ------------------------------------------------------------------------------------------------

    private static string HashFile(string path)
    {
        try
        {
            using FileStream s = File.OpenRead(path);
            return Convert.ToHexStringLower(SHA256.HashData(s));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return "(cannot be read)";
        }
    }

    private static string? FileVersion(string path)
        => VersionResource(path)?.FileVersion is { } v && !string.IsNullOrWhiteSpace(v) ? v.Trim() : null;

    private static System.Diagnostics.FileVersionInfo? VersionResource(string path)
    {
        try
        {
            return System.Diagnostics.FileVersionInfo.GetVersionInfo(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }

    /// <summary>Text for a table cell: no pipes, no line breaks.</summary>
    private static string Cell(string text) => text.Replace("|", "\\|", StringComparison.Ordinal).Replace("\r", " ", StringComparison.Ordinal).Replace("\n", " ", StringComparison.Ordinal);
}
