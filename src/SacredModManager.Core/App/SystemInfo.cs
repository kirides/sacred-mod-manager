using System.Globalization;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace SacredModManager.Core.App;

/// <summary>One graphics adapter as the system reports it.</summary>
public sealed record GpuInfo(string Name, string Driver, long DedicatedVramBytes, long? VramBudgetBytes);

/// <summary>What the machine is: processor, memory, graphics adapters. Read only; nothing is started, and nothing identifies the owner (no machine or user name).</summary>
public sealed record MachineInfo(string Cpu, int Threads, long TotalMemoryBytes, long? AvailableMemoryBytes, IReadOnlyList<GpuInfo> Gpus);

/// <summary>Reads <see cref="MachineInfo"/>. Every part may be missing (other platforms, locked-down systems): the report then says "unknown".</summary>
public static unsafe class SystemInfo
{
    private const string DisplayClass = @"SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}";

    public static MachineInfo Read()
    {
        (long total, long? available) = Memory();
        return new MachineInfo(CpuName(), Environment.ProcessorCount, total, available, OperatingSystem.IsWindows() ? Gpus() : []);
    }

    // ---- processor and memory -----------------------------------------------------------------------------------

    private static string CpuName()
    {
        try
        {
            if (OperatingSystem.IsWindows())
            {
                using RegistryKey? key = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\CentralProcessor\0");
                if (key?.GetValue("ProcessorNameString") is string name && name.Trim().Length > 0)
                {
                    return Collapse(name);
                }
            }
            else if (File.Exists("/proc/cpuinfo"))
            {
                string? line = File.ReadLines("/proc/cpuinfo").FirstOrDefault(l => l.StartsWith("model name", StringComparison.Ordinal));
                if (line is not null && line.IndexOf(':') is var at and >= 0)
                {
                    return Collapse(line[(at + 1)..]);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
        }

        return RuntimeInformation.ProcessArchitecture.ToString();
    }

    private static (long Total, long? Available) Memory()
    {
        try
        {
            if (OperatingSystem.IsLinux() && File.Exists("/proc/meminfo"))
            {
                long total = 0, free = 0;
                foreach (string l in File.ReadLines("/proc/meminfo"))
                {
                    if (l.StartsWith("MemTotal:", StringComparison.Ordinal))
                    {
                        total = Kb(l);
                    }
                    else if (l.StartsWith("MemAvailable:", StringComparison.Ordinal))
                    {
                        free = Kb(l);
                    }
                }

                return (total, free > 0 ? free : null);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }

        if (OperatingSystem.IsWindows() && WindowsMemory() is { } win)
        {
            return win;
        }

        // the runtime knows the physical memory and how much of it is in use
        GCMemoryInfo info = GC.GetGCMemoryInfo(GCKind.Any);
        long all = info.TotalAvailableMemoryBytes;
        return (all, info.MemoryLoadBytes > 0 && all > info.MemoryLoadBytes ? all - info.MemoryLoadBytes : null);
    }

    /// <summary>kernel32's GlobalMemoryStatusEx: physical memory total and available.</summary>
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static (long Total, long? Available)? WindowsMemory()
    {
        try
        {
            IntPtr lib = NativeLibrary.Load("kernel32.dll");
            try
            {
                var status = (delegate* unmanaged[Stdcall]<byte*, int>)NativeLibrary.GetExport(lib, "GlobalMemoryStatusEx");
                byte* m = stackalloc byte[64]; // MEMORYSTATUSEX
                new Span<byte>(m, 64).Clear();
                *(uint*)m = 64;
                return status(m) == 0 ? null : ((long)*(ulong*)(m + 8), (long)*(ulong*)(m + 16));
            }
            finally
            {
                NativeLibrary.Free(lib);
            }
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            return null;
        }
    }

    private static long Kb(string line) => long.TryParse(line.Split(':')[1].Replace("kB", string.Empty, StringComparison.Ordinal).Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out long kb) ? kb * 1024 : 0;

    // ---- graphics (Windows) -------------------------------------------------------------------------------------

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static List<GpuInfo> Gpus()
    {
        var result = new List<GpuInfo>();
        try
        {
            foreach ((string name, long dedicated, long? budget) in DxgiAdapters())
            {
                result.Add(new GpuInfo(name, DriverOf(name, out long registryVram), dedicated > 0 ? dedicated : registryVram, budget));
            }
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException or InvalidOperationException or ArgumentException)
        {
        }

        if (result.Count == 0)
        {
            // DXGI did not answer: the driver registry has the names at least
            foreach (string name in RegistryAdapters())
            {
                result.Add(new GpuInfo(name, DriverOf(name, out long vram), vram, null));
            }
        }

        return result;
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static IEnumerable<string> RegistryAdapters()
    {
        var names = new List<string>();
        try
        {
            using RegistryKey? cls = Registry.LocalMachine.OpenSubKey(DisplayClass);
            foreach (string sub in cls?.GetSubKeyNames() ?? [])
            {
                using RegistryKey? k = cls!.OpenSubKey(sub);
                if (k?.GetValue("DriverDesc") is string d && d.Length > 0)
                {
                    names.Add(Collapse(d));
                }
            }
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException)
        {
        }

        return names;
    }

    /// <summary>"31.0.21921.1000 (2025-01-10)" of the driver registered for the adapter; the dedicated memory the driver wrote down is returned too.</summary>
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static string DriverOf(string adapterName, out long vramBytes)
    {
        vramBytes = 0;
        try
        {
            using RegistryKey? cls = Registry.LocalMachine.OpenSubKey(DisplayClass);
            foreach (string sub in cls?.GetSubKeyNames() ?? [])
            {
                using RegistryKey? k = cls!.OpenSubKey(sub);
                if (k?.GetValue("DriverDesc") is not string desc || !string.Equals(Collapse(desc), adapterName, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (k.GetValue("HardwareInformation.qwMemorySize") is long q)
                {
                    vramBytes = q;
                }

                string version = k.GetValue("DriverVersion") as string ?? "?";
                string date = k.GetValue("DriverDate") as string ?? string.Empty;
                return date.Length > 0 ? version + " (" + date + ")" : version;
            }
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException)
        {
        }

        return "unknown";
    }

    // DXGI by hand (a few vtable calls): the names of the adapters, their dedicated memory, and the video memory budget Windows gives an application now.
    private static readonly Guid IidFactory1 = new("770aae78-f26f-4dba-a829-253c83d1b387");
    private static readonly Guid IidAdapter3 = new("645967a4-1392-4310-a798-8053ce3e93fd");

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static List<(string Name, long Dedicated, long? Budget)> DxgiAdapters()
    {
        var list = new List<(string, long, long?)>();
        IntPtr lib = NativeLibrary.Load("dxgi.dll");
        try
        {
            var create = (delegate* unmanaged[Stdcall]<Guid*, void**, int>)NativeLibrary.GetExport(lib, "CreateDXGIFactory1");
            void* factory = null;
            Guid iid = IidFactory1;
            if (create(&iid, &factory) < 0 || factory is null)
            {
                return list;
            }

            byte* desc = stackalloc byte[320];
            var seen = new HashSet<string>(StringComparer.Ordinal);
            try
            {
                for (uint i = 0; i < 16; i++)
                {
                    void* adapter = null;
                    // IDXGIFactory1::EnumAdapters1 (slot 12)
                    if (((delegate* unmanaged[Stdcall]<void*, uint, void**, int>)VTable(factory)[12])(factory, i, &adapter) < 0 || adapter is null)
                    {
                        break;
                    }

                    try
                    {
                        // IDXGIAdapter1::GetDesc1 (slot 10): DXGI_ADAPTER_DESC1, 64 bit layout
                        if (((delegate* unmanaged[Stdcall]<void*, byte*, int>)VTable(adapter)[10])(adapter, desc) < 0)
                        {
                            continue;
                        }

                        uint flags = *(uint*)(desc + 304);
                        if ((flags & 2) != 0)
                        {
                            continue; // the software adapter ("Basic Render Driver")
                        }

                        // the same card can be listed more than once (a virtual display driver adds an adapter with another LUID): the PCI identity tells
                        string identity = *(uint*)(desc + 256) + "/" + *(uint*)(desc + 260) + "/" + *(uint*)(desc + 264) + "/" + *(uint*)(desc + 268);
                        if (!seen.Add(identity))
                        {
                            continue;
                        }

                        string name = Collapse(new string((char*)desc));
                        long dedicated = (long)*(nuint*)(desc + 272);
                        list.Add((name, dedicated, Budget(adapter)));
                    }
                    finally
                    {
                        Release(adapter);
                    }
                }
            }
            finally
            {
                Release(factory);
            }
        }
        finally
        {
            NativeLibrary.Free(lib);
        }

        return list;
    }

    private static long? Budget(void* adapter)
    {
        void* adapter3 = null;
        Guid iid = IidAdapter3;
        // IUnknown::QueryInterface (slot 0)
        if (((delegate* unmanaged[Stdcall]<void*, Guid*, void**, int>)VTable(adapter)[0])(adapter, &iid, &adapter3) < 0 || adapter3 is null)
        {
            return null;
        }

        try
        {
            ulong* info = stackalloc ulong[4]; // Budget, CurrentUsage, AvailableForReservation, CurrentReservation
            // IDXGIAdapter3::QueryVideoMemoryInfo (slot 14): node 0, local (dedicated) memory
            return ((delegate* unmanaged[Stdcall]<void*, uint, int, ulong*, int>)VTable(adapter3)[14])(adapter3, 0, 0, info) < 0 ? null : (long)info[0];
        }
        finally
        {
            Release(adapter3);
        }
    }

    private static void** VTable(void* com) => *(void***)com;

    private static void Release(void* com) => ((delegate* unmanaged[Stdcall]<void*, uint>)VTable(com)[2])(com);

    private static string Collapse(string s) => string.Join(' ', s.Split([' ', '\t', '\0'], StringSplitOptions.RemoveEmptyEntries));
}
