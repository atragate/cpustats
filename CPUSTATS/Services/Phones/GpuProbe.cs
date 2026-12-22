using System.Globalization;
using System.Text.RegularExpressions;

namespace CPUSTATS.Services.Phones;

/// <summary>A graphics adapter as Windows lists it, with how Intel's device id maps to its architecture.</summary>
internal sealed record GpuAdapter(string Description, int Vendor, int Device, long DedicatedBytes, long SharedLimitBytes, long Luid, string? Driver)
{
    /// <summary>Integrated graphics have only a small dedicated carve-out and use system memory for the rest.</summary>
    public bool Integrated => DedicatedBytes < 1L << 30;
}

/// <summary>
/// Reads what Windows exposes about the graphics adapter without any vendor tool: the adapter list from the DirectX
/// registry, memory use per adapter (dedicated and shared system memory) and busy time per engine (3D, video decode, copy...)
/// from the GPU performance counters. These work for Intel, AMD and NVIDIA alike, and are the only source of memory use
/// for integrated graphics that share the system's RAM.
/// </summary>
internal sealed partial class GpuProbe
{
    private IReadOnlyList<GpuAdapter> _adapters = [];
    private long _adaptersAt;

    /// <summary>Intel's family for a PCI device id, for example <c>Xe-LPG · Arrow Lake</c>; null when not Intel or unknown.</summary>
    public static string? IntelFamily(int device) => device switch
    {
        0x7D67 or 0x7D41 or 0x7D51 => "Xe-LPG · Arrow Lake",
        0x7D40 or 0x7D45 or 0x7D55 or 0x7D60 or 0x7DD5 => "Xe-LPG · Meteor Lake",
        0x64A0 or 0x64B0 => "Xe2-LPG · Lunar Lake",
        0xE20B or 0xE20C or 0xE210 or 0xE211 or 0xE212 or 0xE216 => "Xe2-HPG · Arc Battlemage",
        >= 0x5690 and <= 0x56C1 => "Xe-HPG · Arc Alchemist",
        >= 0x4905 and <= 0x4908 => "Xe-LP · Iris Xe MAX (DG1)",
        >= 0xA780 and <= 0xA7AF => "Xe-LP · Raptor Lake",
        >= 0xA720 and <= 0xA72F => "Xe-LP · Raptor Lake",
        >= 0x4680 and <= 0x46FF or >= 0x4600 and <= 0x467F => "Xe-LP · Alder Lake",
        >= 0x9A40 and <= 0x9AFF => "Xe-LP · Tiger Lake",
        >= 0x8A50 and <= 0x8A5F => "Gen11 · Ice Lake",
        >= 0x9B00 and <= 0x9BFF => "Gen9.5 · Comet Lake",
        >= 0x3E90 and <= 0x3EA9 => "Gen9.5 · Coffee Lake",
        >= 0x5900 and <= 0x593F => "Gen9.5 · Kaby Lake",
        >= 0x1900 and <= 0x193F => "Gen9 · Skylake",
        _ => null,
    };

    /// <summary>A readable name when the driver only says "Intel(R) Graphics".</summary>
    public static string BetterName(GpuAdapter adapter)
    {
        var family = adapter.Vendor == 0x8086 ? IntelFamily(adapter.Device) : null;
        if (family is null) return adapter.Description;
        var generic = !adapter.Description.Contains("Arc", StringComparison.OrdinalIgnoreCase)
            && !adapter.Description.Contains("Iris", StringComparison.OrdinalIgnoreCase)
            && !adapter.Description.Contains("UHD", StringComparison.OrdinalIgnoreCase);
        return generic ? $"Intel Graphics ({family.Split(' ')[0]})" : adapter.Description;
    }

#if WINDOWS
    /// <summary>Adds the adapter's memory and engine readings to <paramref name="metrics"/> and its facts to <paramref name="text"/>.</summary>
    public void Read(Dictionary<string, double> metrics, Dictionary<string, string> text, bool memory, bool engines)
    {
        var now = Environment.TickCount64;
        if (_adapters.Count == 0 || now - _adaptersAt > 60_000)
        {
            _adapters = ReadAdapters();
            _adaptersAt = now;
        }
        if (_adapters.Count == 0) return;

        var usage = memory || engines ? ReadMemoryUsage() : [];
        var adapter = Pick(usage);
        if (adapter is null) return;

        text["gpu.name"] = BetterName(adapter);
        text["gpu.device"] = $"{adapter.Vendor:X4}:{adapter.Device:X4}";
        if (adapter.Vendor == 0x8086 && IntelFamily(adapter.Device) is { } family) text["gpu.arch"] = family;
        if (adapter.Driver is not null) text["gpu.driver"] = adapter.Driver;

        if (memory && usage.TryGetValue(adapter.Luid, out var used))
        {
            const double Gb = 1024.0 * 1024 * 1024;
            metrics["gpu.mem.dedicated"] = used.Dedicated / Gb;
            metrics["gpu.mem.shared"] = used.Shared / Gb;
            metrics["gpu.mem.shared.limit"] = adapter.SharedLimitBytes / Gb;
            if (adapter.Integrated)
            {
                // The dedicated carve-out plus the share of system RAM the GPU may borrow.
                metrics["gpu.vram.used"] = (used.Dedicated + used.Shared) / Gb;
                metrics["gpu.vram.total"] = (adapter.DedicatedBytes + adapter.SharedLimitBytes) / Gb;
            }
        }
        if (engines) ReadEngines(adapter.Luid, metrics);
    }

    private GpuAdapter? Pick(Dictionary<long, (double Dedicated, double Shared)> usage)
    {
        var real = _adapters.Where(item => !item.Description.Contains("Basic Render", StringComparison.OrdinalIgnoreCase)).ToList();
        if (real.Count == 0) return null;
        return real.OrderByDescending(item => usage.TryGetValue(item.Luid, out var used) ? used.Dedicated + used.Shared : 0)
            .ThenByDescending(item => item.DedicatedBytes).First();
    }

    private static List<GpuAdapter> ReadAdapters()
    {
        var list = new List<GpuAdapter>();
        try
        {
            using var root = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\DirectX");
            if (root is null) return list;
            foreach (var name in root.GetSubKeyNames())
            {
                using var key = root.OpenSubKey(name);
                if (key?.GetValue("Description") is not string description) continue;
                static long Number(object? value) => value switch { long l => l, int i => i, _ => 0 };
                string? driver = null;
                if (key.GetValue("DriverVersion") is long packed)
                    driver = $"{(packed >> 48) & 0xFFFF}.{(packed >> 32) & 0xFFFF}.{(packed >> 16) & 0xFFFF}.{packed & 0xFFFF}";
                list.Add(new GpuAdapter(description, (int)Number(key.GetValue("VendorId")), (int)Number(key.GetValue("DeviceId")),
                    Number(key.GetValue("DedicatedVideoMemory")), Number(key.GetValue("SharedSystemMemory")),
                    Number(key.GetValue("AdapterLuid")), driver));
            }
        }
        catch (Exception error) when (error is System.Security.SecurityException or UnauthorizedAccessException or IOException) { }
        return list;
    }

    private static Dictionary<long, (double Dedicated, double Shared)> ReadMemoryUsage()
    {
        var result = new Dictionary<long, (double, double)>();
        try
        {
            using var searcher = new System.Management.ManagementObjectSearcher("SELECT Name, DedicatedUsage, SharedUsage FROM Win32_PerfFormattedData_GPUPerformanceCounters_GPUAdapterMemory");
            foreach (System.Management.ManagementObject row in searcher.Get())
            {
                using (row)
                {
                    if (LuidOf(row["Name"] as string) is not { } luid) continue;
                    var dedicated = Convert.ToDouble(row["DedicatedUsage"], CultureInfo.InvariantCulture);
                    var shared = Convert.ToDouble(row["SharedUsage"], CultureInfo.InvariantCulture);
                    result[luid] = result.TryGetValue(luid, out var old) ? (old.Item1 + dedicated, old.Item2 + shared) : (dedicated, shared);
                }
            }
        }
        catch (Exception error) when (error is System.Management.ManagementException or System.Runtime.InteropServices.COMException or InvalidCastException) { }
        return result;
    }

    private static void ReadEngines(long luid, Dictionary<string, double> metrics)
    {
        // Each process has its own instance of every engine, so add the processes up per engine, then take the busiest
        // engine of each kind: that is how Task Manager draws it.
        var perEngine = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        try
        {
            using var searcher = new System.Management.ManagementObjectSearcher("SELECT Name, UtilizationPercentage FROM Win32_PerfFormattedData_GPUPerformanceCounters_GPUEngine WHERE UtilizationPercentage > 0");
            foreach (System.Management.ManagementObject row in searcher.Get())
            {
                using (row)
                {
                    if (row["Name"] is not string name || LuidOf(name) != luid) continue;
                    var match = EnginePattern().Match(name);
                    if (!match.Success) continue;
                    var key = match.Groups[1].Value + "|" + match.Groups[2].Value;
                    perEngine[key] = perEngine.GetValueOrDefault(key) + Convert.ToDouble(row["UtilizationPercentage"], CultureInfo.InvariantCulture);
                }
            }
        }
        catch (Exception error) when (error is System.Management.ManagementException or System.Runtime.InteropServices.COMException or InvalidCastException) { }

        double Busiest(params string[] kinds) => Math.Min(100, perEngine.Where(pair => kinds.Contains(pair.Key[(pair.Key.IndexOf('|') + 1)..], StringComparer.OrdinalIgnoreCase))
            .Select(pair => pair.Value).DefaultIfEmpty(0).Max());
        metrics["gpu.eng.3d"] = Busiest("3D");
        metrics["gpu.eng.compute"] = Busiest("Compute", "Cuda");
        metrics["gpu.eng.copy"] = Busiest("Copy");
        metrics["gpu.eng.decode"] = Busiest("VideoDecode");
        metrics["gpu.eng.video"] = Busiest("VideoProcessing", "VideoEncode");
    }

    private static long? LuidOf(string? name)
    {
        if (name is null) return null;
        var match = LuidPattern().Match(name);
        return match.Success && long.TryParse(match.Groups[1].Value, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var low) ? low : null;
    }

    [GeneratedRegex(@"luid_0x[0-9A-Fa-f]+_0x([0-9A-Fa-f]+)")] private static partial Regex LuidPattern();
    [GeneratedRegex(@"eng_(\d+)_engtype_(\w+)")] private static partial Regex EnginePattern();
#else
    public void Read(Dictionary<string, double> metrics, Dictionary<string, string> text, bool memory, bool engines) { }
#endif
}
