using System.Diagnostics;
using System.Globalization;

namespace CPUSTATS.Services.Phones;

/// <summary>One busy application: processes of the same program are added together.</summary>
internal sealed record AppUsage(string Name, double Cpu, string? Path);

/// <summary>Finds the applications using the most CPU. Rates come from process CPU time, so the first sample is empty.</summary>
internal sealed class AppActivity
{
    private static readonly HashSet<string> Ignored = new(StringComparer.OrdinalIgnoreCase)
    {
        "Idle", "System", "System Idle Process", "Memory Compression", "Registry", "Secure System",
    };

    private Dictionary<int, double> _previous = [];
    private long _at;
    private readonly Dictionary<string, string?> _icons = new(StringComparer.OrdinalIgnoreCase);

    public IReadOnlyList<AppUsage> Sample(int count = 3)
    {
        var now = Stopwatch.GetTimestamp();
        var elapsed = _at == 0 ? 0 : Stopwatch.GetElapsedTime(_at, now).TotalSeconds;
        var current = new Dictionary<int, double>();
        var totals = new Dictionary<string, (double Cpu, string? Path)>(StringComparer.OrdinalIgnoreCase);

        foreach (var (pid, name, seconds, path) in Enumerate())
        {
            if (Ignored.Contains(name)) continue;
            current[pid] = seconds;
            if (elapsed <= 0 || !_previous.TryGetValue(pid, out var before)) continue;
            var share = (seconds - before) / elapsed / Environment.ProcessorCount * 100;
            if (share <= 0) continue;
            totals[name] = totals.TryGetValue(name, out var sum)
                ? (sum.Cpu + share, sum.Path ?? path?.Invoke())
                : (share, path?.Invoke());
        }

        _previous = current;
        _at = now;
        return totals.OrderByDescending(pair => pair.Value.Cpu).Take(count)
            .Select(pair => new AppUsage(pair.Key, Math.Round(pair.Value.Cpu, 1), pair.Value.Path)).ToArray();
    }

    /// <summary>PNG of the program's icon as base64, or null when it has none. Cached per program.</summary>
    public string? Icon(AppUsage app, int size = 48)
    {
        if (app.Path is null) return null;
        var key = $"{size}|{app.Path}";
        if (_icons.TryGetValue(key, out var cached)) return cached;
        string? icon = null;
        try { icon = ExtractIcon(app.Path, size); }
        catch (Exception error) when (error is not OutOfMemoryException) { }
        _icons[key] = icon;
        return icon;
    }

    private static IEnumerable<(int Pid, string Name, double Seconds, Func<string?>? Path)> Enumerate()
    {
#if WINDOWS
        foreach (var process in Process.GetProcesses())
        {
            using (process)
            {
                double seconds;
                string name;
                try
                {
                    seconds = process.TotalProcessorTime.TotalSeconds;
                    name = process.ProcessName;
                }
                catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException) { continue; }
                var id = process.Id;
                yield return (id, name, seconds, () => PathOf(id));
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
            yield return (pid, text[(open + 1)..close], (user + system) / 100.0, null);
        }
#endif
    }

#if WINDOWS
    private static string? PathOf(int pid)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            return process.MainModule?.FileName;
        }
        catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException or ArgumentException) { return null; }
    }

    private static string? ExtractIcon(string path, int size)
    {
        using var icon = System.Drawing.Icon.ExtractAssociatedIcon(path);
        if (icon is null) return null;
        using var bitmap = new System.Drawing.Bitmap(icon.ToBitmap(), new System.Drawing.Size(size, size));
        using var stream = new MemoryStream();
        bitmap.Save(stream, System.Drawing.Imaging.ImageFormat.Png);
        return Convert.ToBase64String(stream.ToArray());
    }
#else
    private static string? ExtractIcon(string path, int size) => null;
#endif
}
