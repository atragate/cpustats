using System.Diagnostics;
using System.Globalization;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text.RegularExpressions;

namespace CPUSTATS.Services.Phones;

/// <summary>
/// Readings the sensor snapshot doesn't carry: memory in GB, network and disk throughput, uptime.
/// Rates are derived from counters, so the first sample has none.
/// </summary>
internal sealed partial class SystemMetrics : IDisposable
{
    private long _networkAt, _diskAt;
    private int _samples;
    private int? _processes;
    private long? _received, _sent, _read, _written;
#if WINDOWS
    private System.Management.ManagementObjectSearcher? _diskSearcher, _frequencySearcher, _energySearcher;
#else
    private long? _energy;
    private long _energyAt;
#endif

    public Dictionary<string, double> Sample(bool cores = true, bool drives = true, bool extras = true, bool gpuMemory = true, bool gpuEngines = true)
    {
        var metrics = new Dictionary<string, double>
        {
            ["sys.uptime"] = Environment.TickCount64 / 1000.0,
            ["sys.boot"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - Environment.TickCount64,
            ["cpu.threads"] = Environment.ProcessorCount,
        };
        ReadProcessor(metrics, cores);
        var driveList = drives ? FixedDrives() : [];
        for (var index = 0; index < driveList.Count; index++)
        {
            try
            {
                metrics[$"drive.{index}.total"] = driveList[index].TotalSize / 1_073_741_824.0;
                metrics[$"drive.{index}.used"] = (driveList[index].TotalSize - driveList[index].AvailableFreeSpace) / 1_073_741_824.0;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
        if (_samples % 10 == 0 || Text.Count == 0) RefreshText();
        if (extras) ReadExtras(metrics);
        if (gpuMemory || gpuEngines) ReadGpu(metrics, gpuMemory, gpuEngines);
        if (_samples++ % 5 == 0) _processes = CountProcesses();
        if (_processes is { } processes) metrics["sys.procs"] = processes;
        if (ReadMemory() is var (used, total) && total > 0)
        {
            metrics["ram.used"] = used / 1_073_741_824.0;
            metrics["ram.total"] = total / 1_073_741_824.0;
            metrics["ram.free"] = (total - used) / 1_073_741_824.0;
        }

        var now = Stopwatch.GetTimestamp();
        if (ReadNetwork() is var (received, sent))
        {
            metrics["net.rx.total"] = received;
            metrics["net.tx.total"] = sent;
            if (_received is { } rx && _sent is { } tx && now > _networkAt)
            {
                var seconds = Stopwatch.GetElapsedTime(_networkAt, now).TotalSeconds;
                if (seconds > 0)
                {
                    metrics["net.rx"] = Math.Max(0, received - rx) * 8 / seconds;
                    metrics["net.tx"] = Math.Max(0, sent - tx) * 8 / seconds;
                }
            }
            (_received, _sent, _networkAt) = (received, sent, now);
        }

        if (ReadDisk() is { } disk)
        {
            if (disk.Rate)
            {
                metrics["disk.read"] = disk.Read;
                metrics["disk.write"] = disk.Written;
            }
            else
            {
                if (_read is { } read && _written is { } written && now > _diskAt)
                {
                    var seconds = Stopwatch.GetElapsedTime(_diskAt, now).TotalSeconds;
                    if (seconds > 0)
                    {
                        metrics["disk.read"] = Math.Max(0, disk.Read - read) / seconds;
                        metrics["disk.write"] = Math.Max(0, disk.Written - written) / seconds;
                    }
                }
                (_read, _written, _diskAt) = (disk.Read, disk.Written, now);
            }
        }
        return metrics;
    }

    /// <summary>
    /// CPU clock and power without a driver or admin rights. Windows: the "Processor Information" counters give the
    /// real (actual) frequency, and the "Energy Meter" counters expose Intel RAPL (PKG = package, PP1 = graphics, in mW).
    /// Linux: the powercap RAPL energy counter (root only on recent kernels) and the i915/Xe GT frequency files.
    /// </summary>
    private void ReadProcessor(Dictionary<string, double> metrics, bool cores)
    {
#if WINDOWS
        try
        {
            _frequencySearcher ??= new System.Management.ManagementObjectSearcher(
                "SELECT Name, ActualFrequency, PercentProcessorUtility FROM Win32_PerfFormattedData_Counters_ProcessorInformation");
            var coreCount = 0;
            foreach (System.Management.ManagementObject row in _frequencySearcher.Get())
                using (row)
                {
                    var name = row["Name"] as string ?? "";
                    var mhz = Convert.ToDouble(row["ActualFrequency"], CultureInfo.InvariantCulture);
                    if (name == "_Total")
                    {
                        if (mhz > 0) metrics["cpu.clock"] = mhz;
                    }
                    else if (cores && name.StartsWith("0,", StringComparison.Ordinal) && int.TryParse(name.AsSpan(2), out var core))
                    {
                        metrics[$"cpu.core.{core}"] = Math.Clamp(Convert.ToDouble(row["PercentProcessorUtility"], CultureInfo.InvariantCulture), 0, 100);
                        if (mhz > 0) metrics[$"cpu.coreclock.{core}"] = mhz;
                        coreCount = Math.Max(coreCount, core + 1);
                    }
                }
            if (coreCount > 0) metrics["cpu.cores"] = coreCount;

            _energySearcher ??= new System.Management.ManagementObjectSearcher(
                "SELECT Name, Power FROM Win32_PerfFormattedData_PowerMeterCounter_EnergyMeter");
            foreach (System.Management.ManagementObject row in _energySearcher.Get())
                using (row)
                {
                    var watts = Convert.ToDouble(row["Power"], CultureInfo.InvariantCulture) / 1000.0;
                    switch (row["Name"] as string)
                    {
                        case "RAPL_Package0_PKG" when watts > 0: metrics["cpu.power"] = watts; break;
                        case "RAPL_Package0_PP1" when watts >= 0: metrics["gpu.power"] = watts; break;
                    }
                }
        }
        catch (Exception error) when (error is System.Management.ManagementException or InvalidCastException or FormatException or COMException or UnauthorizedAccessException) { }
#else
        try
        {
            const string package = "/sys/class/powercap/intel-rapl:0/energy_uj";
            if (File.Exists(package) && long.TryParse(File.ReadAllText(package), out var microjoules))
            {
                var now = Stopwatch.GetTimestamp();
                if (_energy is { } before && now > _energyAt)
                    metrics["cpu.power"] = (microjoules - before) / 1e6 / Stopwatch.GetElapsedTime(_energyAt, now).TotalSeconds;
                _energy = microjoules;
                _energyAt = now;
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        if (ReadGpuFrequency() is { } gpuMhz) metrics["gpu.clock"] = gpuMhz;
        if (cores) ReadLinuxCores(metrics);
#endif
    }

#if !WINDOWS
    private long[]? _coreBusy, _coreTotal;

    /// <summary>Per-core load from /proc/stat and clock from cpufreq.</summary>
    private void ReadLinuxCores(Dictionary<string, double> metrics)
    {
        try
        {
            var busy = new List<long>();
            var total = new List<long>();
            foreach (var line in File.ReadLines("/proc/stat"))
            {
                if (!line.StartsWith("cpu", StringComparison.Ordinal) || line.Length < 4 || !char.IsDigit(line[3])) continue;
                var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                var numbers = parts.Skip(1).Select(part => long.TryParse(part, out var number) ? number : 0).ToArray();
                if (numbers.Length < 4) continue;
                var all = numbers.Take(8).Sum();
                busy.Add(all - numbers[3] - (numbers.Length > 4 ? numbers[4] : 0));
                total.Add(all);
            }
            for (var core = 0; core < busy.Count; core++)
            {
                if (_coreTotal is { } before && core < before.Length && total[core] > before[core])
                    metrics[$"cpu.core.{core}"] = Math.Clamp((busy[core] - _coreBusy![core]) * 100.0 / (total[core] - before[core]), 0, 100);
                var frequency = $"/sys/devices/system/cpu/cpu{core}/cpufreq/scaling_cur_freq";
                if (File.Exists(frequency) && double.TryParse(File.ReadAllText(frequency), NumberStyles.Float, CultureInfo.InvariantCulture, out var khz))
                    metrics[$"cpu.coreclock.{core}"] = khz / 1000.0;
            }
            if (busy.Count > 0) metrics["cpu.cores"] = busy.Count;
            (_coreBusy, _coreTotal) = (busy.ToArray(), total.ToArray());
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }

    private static double? ReadGpuFrequency()
    {
        string[] candidates = ["gt_cur_freq_mhz", "device/tile0/gt0/freq0/cur_freq", "gt/gt0/rps_cur_freq_mhz"];
        try
        {
            foreach (var card in Directory.EnumerateDirectories("/sys/class/drm", "card?"))
                foreach (var file in candidates)
                {
                    var path = Path.Combine(card, file);
                    if (File.Exists(path) && double.TryParse(File.ReadAllText(path), NumberStyles.Float, CultureInfo.InvariantCulture, out var mhz) && mhz > 0)
                        return mhz;
                }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        return null;
    }
#endif

    private readonly GpuProbe _gpu = new();
    private Dictionary<string, string> _gpuText = [];

    private void ReadGpu(Dictionary<string, double> metrics, bool memory, bool engines)
    {
        var text = new Dictionary<string, string>();
        _gpu.Read(metrics, text, memory, engines);
        if (text.Count == 0) return;
        _gpuText = text;
        var merged = new Dictionary<string, string>(Text);
        foreach (var (key, value) in text) merged[key] = value;
        Text = merged;
    }

    private double? _ping;
    private long _pingAt;

    /// <summary>Round trip time to the internet, refreshed in the background.</summary>
    private void ReadExtras(Dictionary<string, double> metrics)
    {
        var now = Stopwatch.GetTimestamp();
        if (Stopwatch.GetElapsedTime(_pingAt, now).TotalSeconds >= 4)
        {
            _pingAt = now;
            _ = Task.Run(async () =>
            {
                try
                {
                    using var ping = new Ping();
                    var reply = await ping.SendPingAsync("1.1.1.1", 1500);
                    _ping = reply.Status == IPStatus.Success ? reply.RoundtripTime : null;
                }
                catch (Exception error) when (error is PingException or InvalidOperationException or System.Net.Sockets.SocketException) { _ping = null; }
            });
        }
        if (_ping is { } rtt) metrics["net.ping"] = rtt;
    }

    /// <summary>Fixed local drives, at most four: the layout and the readings both use this order.</summary>
    internal static List<DriveInfo> FixedDrives()
    {
        try { return DriveInfo.GetDrives().Where(drive => drive.DriveType == DriveType.Fixed && drive.IsReady && drive.TotalSize > 0).Take(4).ToList(); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return []; }
    }

    /// <summary>Short names for the drives, such as "C:" or "/home".</summary>
    internal static IReadOnlyList<string> DriveNames() =>
        FixedDrives().Select(drive => drive.Name.TrimEnd('\\', '/') is { Length: > 0 } name ? name : drive.Name).ToList();

    /// <summary>Text facts for the detail views: system, adapter and driver. Refreshed every ten samples.</summary>
    public Dictionary<string, string> Text { get; private set; } = [];

    private string? _cpuCores, _gpuDriver;
    private bool _staticRead;

    private void RefreshText()
    {
        var text = new Dictionary<string, string>
        {
            ["os.name"] = RuntimeInformation.OSDescription,
            ["host.user"] = Environment.UserName,
            ["cpu.threads.text"] = $"{Environment.ProcessorCount} threads",
        };
        if (!_staticRead)
        {
            _staticRead = true;
            ReadStaticText();
        }
        if (_cpuCores is not null) text["cpu.cores.text"] = _cpuCores;
        if (_gpuDriver is not null) text["gpu.driver"] = _gpuDriver;
        foreach (var (key, value) in _gpuText) text[key] = value;
        try
        {
            var adapter = NetworkInterface.GetAllNetworkInterfaces()
                .Where(item => item.OperationalStatus == OperationalStatus.Up && item.NetworkInterfaceType is not (NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel))
                .OrderByDescending(item => item.GetIPProperties().GatewayAddresses.Count > 0)
                .ThenByDescending(item => item.Speed)
                .FirstOrDefault();
            if (adapter is not null)
            {
                text["net.name"] = adapter.Name;
                var address = adapter.GetIPProperties().UnicastAddresses.FirstOrDefault(item => item.Address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork);
                if (address is not null) text["net.ip"] = address.Address.ToString();
                if (adapter.Speed > 0) text["net.speed"] = adapter.Speed >= 1_000_000_000 ? $"{adapter.Speed / 1e9:0.#} Gb/s" : $"{adapter.Speed / 1e6:0} Mb/s";
                text["net.type"] = adapter.NetworkInterfaceType is NetworkInterfaceType.Wireless80211 ? "Wi-Fi" : "Ethernet";
            }
        }
        catch (Exception error) when (error is NetworkInformationException or PlatformNotSupportedException or InvalidOperationException) { }
        Text = text;
    }

    private void ReadStaticText()
    {
#if WINDOWS
        try
        {
            using var processors = new System.Management.ManagementObjectSearcher("SELECT NumberOfCores, NumberOfLogicalProcessors FROM Win32_Processor");
            foreach (System.Management.ManagementObject row in processors.Get())
                using (row)
                    _cpuCores = $"{row["NumberOfCores"]} cores · {row["NumberOfLogicalProcessors"]} threads";
            using var video = new System.Management.ManagementObjectSearcher("SELECT Name, DriverVersion FROM Win32_VideoController");
            foreach (System.Management.ManagementObject row in video.Get())
                using (row)
                    if (_gpuDriver is null && row["DriverVersion"] is string version && row["Name"] is string name && !name.Contains("Basic", StringComparison.OrdinalIgnoreCase))
                        _gpuDriver = version;
        }
        catch (Exception error) when (error is System.Management.ManagementException or COMException or UnauthorizedAccessException) { }
#else
        _cpuCores = $"{Environment.ProcessorCount} threads";
#endif
    }

    private static int? CountProcesses()
    {
        try
        {
            var all = Process.GetProcesses();
            foreach (var process in all) process.Dispose();
            return all.Length;
        }
        catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception or PlatformNotSupportedException) { return null; }
    }

    private static (long Received, long Sent)? ReadNetwork()
    {
        try
        {
            long received = 0, sent = 0;
            foreach (var adapter in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (adapter.OperationalStatus != OperationalStatus.Up ||
                    adapter.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel) continue;
                var statistics = adapter.GetIPv4Statistics();
                received += statistics.BytesReceived;
                sent += statistics.BytesSent;
            }
            return (received, sent);
        }
        catch (Exception error) when (error is NetworkInformationException or PlatformNotSupportedException or InvalidOperationException)
        {
            return null;
        }
    }

    private (long Used, long Total)? ReadMemory()
    {
        try
        {
            if (OperatingSystem.IsWindows()) return WindowsMemory();
            long? total = null, available = null;
            foreach (var line in File.ReadLines("/proc/meminfo"))
            {
                var fields = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (fields.Length < 2 || !long.TryParse(fields[1], CultureInfo.InvariantCulture, out var kilobytes)) continue;
                if (fields[0] == "MemTotal:") total = kilobytes * 1024;
                if (fields[0] == "MemAvailable:") available = kilobytes * 1024;
            }
            return total is > 0 && available is not null ? (total.Value - available.Value, total.Value) : null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return null; }
    }

    private sealed record DiskReading(long Read, long Written, bool Rate);

    private DiskReading? ReadDisk()
    {
        try
        {
#if WINDOWS
            if (OperatingSystem.IsWindows()) return WindowsDisk();
#endif
            if (File.Exists("/proc/diskstats") && ParseDiskStats(File.ReadAllText("/proc/diskstats")) is var (read, written))
                return new DiskReading(read, written, false);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        return null;
    }

    /// <summary>Total bytes read and written by whole disks in <c>/proc/diskstats</c>, partitions excluded.</summary>
    public static (long Read, long Written)? ParseDiskStats(string text)
    {
        long read = 0, written = 0;
        var found = false;
        foreach (var line in text.Split('\n'))
        {
            var fields = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (fields.Length < 10 || !WholeDisk().IsMatch(fields[2])) continue;
            if (!long.TryParse(fields[5], CultureInfo.InvariantCulture, out var sectorsRead) ||
                !long.TryParse(fields[9], CultureInfo.InvariantCulture, out var sectorsWritten)) continue;
            read += sectorsRead * 512;
            written += sectorsWritten * 512;
            found = true;
        }
        return found ? (read, written) : null;
    }

    [GeneratedRegex(@"\A(sd[a-z]+|vd[a-z]+|xvd[a-z]+|nvme\d+n\d+|mmcblk\d+)\z")]
    private static partial Regex WholeDisk();

#if WINDOWS
    [SupportedOSPlatform("windows")]
    private DiskReading? WindowsDisk()
    {
        try
        {
            _diskSearcher ??= new System.Management.ManagementObjectSearcher(
                "SELECT DiskReadBytesPersec, DiskWriteBytesPersec FROM Win32_PerfFormattedData_PerfDisk_PhysicalDisk WHERE Name='_Total'");
            foreach (System.Management.ManagementObject row in _diskSearcher.Get())
                using (row)
                    return new DiskReading(Convert.ToInt64(row["DiskReadBytesPersec"], CultureInfo.InvariantCulture),
                        Convert.ToInt64(row["DiskWriteBytesPersec"], CultureInfo.InvariantCulture), true);
        }
        catch (Exception error) when (error is System.Management.ManagementException or COMException or InvalidCastException or FormatException) { }
        return null;
    }
#endif

    [SupportedOSPlatform("windows")]
    private static (long Used, long Total)? WindowsMemory()
    {
        var status = new MemoryStatus();
        return GlobalMemoryStatusEx(status)
            ? ((long)(status.TotalPhysical - status.AvailablePhysical), (long)status.TotalPhysical)
            : null;
    }

    public void Dispose()
    {
#if WINDOWS
        _diskSearcher?.Dispose();
        _frequencySearcher?.Dispose();
        _energySearcher?.Dispose();
#endif
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern bool GlobalMemoryStatusEx(MemoryStatus status);

    [StructLayout(LayoutKind.Sequential)]
    private sealed class MemoryStatus
    {
        public uint Length = (uint)Marshal.SizeOf<MemoryStatus>();
        public uint MemoryLoad;
        public ulong TotalPhysical, AvailablePhysical, TotalPage, AvailablePage, TotalVirtual, AvailableVirtual, AvailableExtended;
    }
}
