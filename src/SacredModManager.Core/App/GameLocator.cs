using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace SacredModManager.Core.App;

/// <summary>Finding and checking the Sacred Gold folder.</summary>
public static partial class GameLocator
{
    public const string DefaultFolder = @"B:\Spiele\GOG Games\sacred gold GOG";

    public static bool IsGameFolder(string? folder)
        => !string.IsNullOrWhiteSpace(folder) && Directory.Exists(folder) && File.Exists(Path.Combine(folder, "Sacred.exe"));

    /// <summary>The first folder that holds Sacred.exe: the saved one, the manager's own folder, the default, the GOG registry entry, common install places.</summary>
    public static string? Find(string? saved)
    {
        foreach (string? candidate in Candidates(saved))
        {
            if (IsGameFolder(candidate))
            {
                return PathRules.Normalize(candidate!);
            }
        }

        return null;
    }

    /// <summary>The folder of the manager's own program file (a copy in the game folder finds the game by itself); tests can point it elsewhere.</summary>
    public static string? OwnFolder { get; set; } = AppContext.BaseDirectory;

    private static IEnumerable<string?> Candidates(string? saved)
    {
        yield return saved;
        yield return OwnFolder; // the manager sits in the game folder (next to Sacred.exe)
        yield return DefaultFolder;
        if (OperatingSystem.IsWindows())
        {
            yield return FromRegistry();
        }

        foreach (string root in new[] { Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), @"C:\GOG Games", @"D:\GOG Games", @"C:\Games", @"D:\Games" })
        {
            if (root.Length == 0)
            {
                continue;
            }

            yield return Path.Combine(root, "GOG Galaxy", "Games", "Sacred Gold");
            yield return Path.Combine(root, "Sacred Gold");
            yield return Path.Combine(root, "Sacred Gold GOG");
            yield return Path.Combine(root, "Steam", "steamapps", "common", "Sacred Gold");
        }
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static string? FromRegistry()
    {
        try
        {
            using RegistryKey? key = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\WOW6432Node\GOG.com\Games\1207658688");
            return key?.GetValue("path") as string;
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException)
        {
            return null;
        }
    }

    /// <summary>Other executables that start the game; each is offered when it sits next to Sacred.exe.</summary>
    public static IReadOnlyList<(string Name, string Exe)> BuiltInLaunchers { get; } =
    [
        ("Closed Net Client", "SacredClosedNet.exe"),
        ("ReBorn", "SacredReborn.exe"),
    ];

    /// <summary>The built-in launchers whose executable exists in <paramref name="folder"/>.</summary>
    public static IEnumerable<(string Name, string Exe)> FindBuiltInLaunchers(string folder)
        => string.IsNullOrEmpty(folder) ? [] : BuiltInLaunchers.Where(l => File.Exists(Path.Combine(folder, l.Exe)));

    /// <summary>Set by the screenshot mode: no process lookup, the game is reported as not running.</summary>
    public static bool SuppressProcessCheck { get; set; }

    /// <summary>
    /// Is the Sacred of <paramref name="folder"/> running? (Then its files are locked and it would overwrite <c>gear_mods.json</c>.)
    /// A Sacred.exe started from another folder (a test copy) does not count.
    /// </summary>
    public static bool IsGameRunning(string folder)
    {
        if (SuppressProcessCheck)
        {
            return false;
        }

        var paths = new List<string?>();
        foreach (string name in BuiltInLaunchers.Select(l => Path.GetFileNameWithoutExtension(l.Exe)).Prepend("Sacred"))
        {
            foreach (Process p in Process.GetProcessesByName(name))
            {
                try
                {
                    paths.Add(p.MainModule?.FileName);
                }
                catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or NotSupportedException)
                {
                    paths.Add(null); // not readable: cannot tell, assume it is ours
                }
                finally
                {
                    p.Dispose();
                }
            }
        }

        return IsRunningFrom(folder, paths);
    }

    /// <summary>The testable core: does one of the Sacred.exe paths (null: unknown) lie in <paramref name="folder"/>?</summary>
    public static bool IsRunningFrom(string folder, IEnumerable<string?> exePaths)
    {
        string root = PathRules.Normalize(folder);
        foreach (string? exe in exePaths)
        {
            if (exe is null)
            {
                return true;
            }

            string? dir = Path.GetDirectoryName(Path.GetFullPath(exe)) is { } d ? PathRules.Normalize(d) : null;
            if (dir is not null && string.Equals(dir, root, PathRules.Comparison))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Starts the game from its own folder; false when it cannot be started. <paramref name="arguments"/> go to Sacred.exe as typed.</summary>
    public static bool Launch(string folder, out string? error, string? arguments = null, string exeName = "Sacred.exe")
    {
        error = null;
        try
        {
            string exe = Path.Combine(folder, exeName);
            AllowForeground();
            using Process? p = Process.Start(new ProcessStartInfo(exe) { WorkingDirectory = folder, UseShellExecute = true, Arguments = arguments ?? string.Empty });
            return p is not null;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
        {
            error = ex.Message;
            return false;
        }
    }

    /// <summary>
    /// Lets the game take the foreground: Windows otherwise may leave a freshly started program's windows (Bild's setup dialog, the game window)
    /// behind the manager. Best effort, a no-op elsewhere.
    /// </summary>
    private static void AllowForeground()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        try
        {
            _ = AllowSetForegroundWindow(AsfwAny);
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            // not available: start the game anyway
        }
    }

    private const int AsfwAny = -1;

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool AllowSetForegroundWindow(int processId);
}
