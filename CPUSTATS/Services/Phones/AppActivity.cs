using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;

namespace CPUSTATS.Services.Phones;

/// <summary>Combined readings for processes of the same executable.</summary>
internal sealed record AppUsage(string Name, double? Cpu, long? MemoryBytes, int ProcessCount, int IconPid);

/// <summary>Samples processes and ranks executable names by combined CPU and resident memory.</summary>
internal sealed class AppActivity
{
    private Dictionary<int, (string Name, double Seconds)> _previous = [];
    private long _at;
    private readonly ConcurrentDictionary<string, string> _icons = new(StringComparer.OrdinalIgnoreCase);

    public IReadOnlyList<AppUsage> Sample(int count)
    {
        var now = Stopwatch.GetTimestamp();
        var elapsed = _at == 0 ? 0 : Stopwatch.GetElapsedTime(_at, now).TotalSeconds;
        var current = new Dictionary<int, (string Name, double Seconds)>();
        var processes = new List<(int Pid, string Name, double? Cpu, long? MemoryBytes)>();

        foreach (var (pid, name, seconds, memory) in Enumerate())
        {
            if (pid == 0) continue; // The Windows idle entry represents unused CPU.
            double? share = null;
            if (seconds is { } usedSeconds)
            {
                current[pid] = (name, usedSeconds);
                if (elapsed > 0 && _previous.TryGetValue(pid, out var before) && before.Name == name && usedSeconds >= before.Seconds)
                    share = (usedSeconds - before.Seconds) / elapsed / Environment.ProcessorCount * 100;
            }
            processes.Add((pid, name, share, memory));
        }

        _previous = current;
        _at = now;
        return RankApps(processes, count);
    }

    internal static IReadOnlyList<AppUsage> RankApps(IEnumerable<(int Pid, string Name, double? Cpu, long? MemoryBytes)> processes, int count)
    {
        return processes.GroupBy(process => process.Name, StringComparer.OrdinalIgnoreCase)
            .Select(group => new AppUsage(
                group.Key,
                group.Any(process => process.Cpu.HasValue) ? group.Sum(process => process.Cpu) : null,
                group.Any(process => process.MemoryBytes.HasValue) ? group.Sum(process => process.MemoryBytes) : null,
                group.Count(),
                group.MaxBy(process => (process.Cpu, process.MemoryBytes)).Pid))
            .OrderByDescending(app => app.Cpu).ThenByDescending(app => app.MemoryBytes)
            .ThenBy(app => app.Name, StringComparer.OrdinalIgnoreCase).Take(count).ToArray();
    }

    /// <summary>PNG of the program's icon as base64, or null when it has none. Cached per program.</summary>
    public string? Icon(string? path, int size = 48, nint window = 0)
    {
        if (path is null && window == 0) return null;
        var key = $"{size}|{path}|{window}";
        if (_icons.TryGetValue(key, out var cached)) return cached;
        string? icon = null;
        try { icon = ExtractIcon(path, window, size); }
        catch (Exception error) when (error is not OutOfMemoryException) { }
        // A missing icon is not cached for good: a window may get its icon a moment after it opens.
        if (icon is not null) _icons[key] = icon;
        return icon;
    }

    public string? ProcessIcon(int pid)
    {
#if WINDOWS
        return Icon(ProcessInfo.PathOf(pid));
#else
        return null;
#endif
    }

    private static IEnumerable<(int Pid, string Name, double? Seconds, long? MemoryBytes)> Enumerate()
    {
#if WINDOWS
        foreach (var process in Process.GetProcesses())
        {
            using (process)
            {
                double? seconds;
                string name;
                try
                {
                    name = process.ProcessName;
                    seconds = ProcessInfo.CpuSeconds(process);
                }
                catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException) { continue; }
                long? memory = null;
                try { memory = process.WorkingSet64; }
                catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException) { }
                yield return (process.Id, name, seconds, memory);
            }
        }
#else
        foreach (var directory in Directory.EnumerateDirectories("/proc"))
        {
            if (!int.TryParse(System.IO.Path.GetFileName(directory), out var pid)) continue;
            string text;
            try { text = File.ReadAllText(System.IO.Path.Combine(directory, "stat")); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { continue; }
            var open = text.IndexOf('(');
            var close = text.LastIndexOf(')');
            if (open < 0 || close < open) continue;
            var fields = text[(close + 2)..].Split(' ');
            if (fields.Length < 13
                || !double.TryParse(fields[11], NumberStyles.Float, CultureInfo.InvariantCulture, out var user)
                || !double.TryParse(fields[12], NumberStyles.Float, CultureInfo.InvariantCulture, out var system)) continue;
            // RSS is field 24 of /proc/PID/stat, in pages.
            long? memory = fields.Length > 21 && long.TryParse(fields[21], NumberStyles.Integer, CultureInfo.InvariantCulture, out var rss) && rss >= 0
                ? rss * Environment.SystemPageSize
                : null;
            yield return (pid, text[(open + 1)..close], (user + system) / 100.0, memory);
        }
#endif
    }

#if WINDOWS
    private static string? ExtractIcon(string? path, nint window, int size) => ProcessInfo.IconPng(path, window, size);
#else
    private static string? ExtractIcon(string? path, nint window, int size) => null;
#endif
}
