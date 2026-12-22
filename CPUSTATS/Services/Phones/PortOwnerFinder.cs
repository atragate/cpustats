using System.Diagnostics;
using System.Globalization;

namespace CPUSTATS.Services.Phones;

/// <summary>A process that holds a listening port.</summary>
internal sealed record PortOwner(int Pid, string Name);

/// <summary>Finds which process listens on a local TCP port, so the user can be asked before it is closed.</summary>
internal static class PortOwnerFinder
{
    public static PortOwner? Find(int port)
    {
        try
        {
            var owner = OperatingSystem.IsWindows() ? FindWindows(port)
                : OperatingSystem.IsLinux() ? FindLinux(port) : null;
            return owner is { } found && found.Pid != Environment.ProcessId ? found : null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException
            or System.ComponentModel.Win32Exception or FormatException)
        {
            return null;
        }
    }

    /// <summary>
    /// Whether the port is held by another CPUSTATS, found by its hello line, and which version. Works through
    /// a Flatpak sandbox, where the other process can't be seen.
    /// </summary>
    public static string? FindCpustats(int port)
    {
        try
        {
            using var socket = new System.Net.Sockets.TcpClient();
            if (!socket.ConnectAsync(System.Net.IPAddress.Loopback, port).Wait(1500)) return null;
            socket.ReceiveTimeout = 1500;
            using var reader = new StreamReader(socket.GetStream());
            var line = reader.ReadLine();
            if (line is null || System.Text.Json.Nodes.JsonNode.Parse(line) is not System.Text.Json.Nodes.JsonObject hello
                || hello["type"]?.GetValue<string>() != "hello") return null;
            var app = hello["app"]?.GetValue<string>() ?? "";
            return app.StartsWith("CPUSTATS", StringComparison.Ordinal) ? app : null;
        }
        catch (Exception error) when (error is IOException or AggregateException or System.Net.Sockets.SocketException
            or System.Text.Json.JsonException or InvalidOperationException or FormatException)
        {
            return null;
        }
    }

    /// <summary>
    /// When a CPUSTATS of the same or a newer version already runs, asks it to show its window and returns true, so
    /// this launch can end. An older one returns false, so this one can offer to replace it.
    /// </summary>
    public static bool ShowRunning(int port, string ownVersion)
    {
        if (FindCpustats(port) is not { } running) return false;
        if (Version.TryParse(running.Replace("CPUSTATS", "", StringComparison.Ordinal).Trim(), out var theirs)
            && Version.TryParse(ownVersion, out var ours) && theirs < ours) return false;
        try
        {
            using var socket = new System.Net.Sockets.TcpClient();
            if (!socket.ConnectAsync(System.Net.IPAddress.Loopback, port).Wait(1500)) return false;
            socket.GetStream().Write(System.Text.Encoding.UTF8.GetBytes("{\"type\":\"show\"}\n"));
            socket.GetStream().Flush();
            return true;
        }
        catch (Exception error) when (error is IOException or AggregateException or System.Net.Sockets.SocketException) { return false; }
    }

    /// <summary>Asks the other CPUSTATS to quit and waits for it to release the port.</summary>
    public static bool AskToQuit(int port)
    {
        try
        {
            using (var socket = new System.Net.Sockets.TcpClient())
            {
                if (!socket.ConnectAsync(System.Net.IPAddress.Loopback, port).Wait(1500)) return false;
                var bytes = System.Text.Encoding.UTF8.GetBytes("{\"type\":\"handover\"}\n");
                socket.GetStream().Write(bytes);
                socket.GetStream().Flush();
            }
            for (var wait = 0; wait < 40; wait++)
            {
                Thread.Sleep(100);
                try
                {
                    var probe = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, port);
                    probe.Start();
                    probe.Stop();
                    return true;
                }
                catch (System.Net.Sockets.SocketException) { }
            }
        }
        catch (Exception error) when (error is IOException or AggregateException or System.Net.Sockets.SocketException) { }
        return false;
    }

    /// <summary>Closes the process that holds the port. Returns an error message, or null.</summary>
    public static string? Close(PortOwner owner)
    {
        try
        {
            using var process = Process.GetProcessById(owner.Pid);
            process.Kill(true);
            process.WaitForExit(3000);
            return null;
        }
        catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception or ArgumentException or IOException)
        {
            return error.Message;
        }
    }

    private static PortOwner? FindLinux(int port)
    {
        var inodes = new HashSet<string>();
        foreach (var table in new[] { "/proc/net/tcp", "/proc/net/tcp6" })
        {
            if (!File.Exists(table)) continue;
            foreach (var line in File.ReadLines(table).Skip(1))
            {
                var columns = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (columns.Length < 10 || columns[3] != "0A") continue;
                var local = columns[1];
                var colon = local.LastIndexOf(':');
                if (colon < 0 || int.Parse(local[(colon + 1)..], NumberStyles.HexNumber, CultureInfo.InvariantCulture) != port) continue;
                inodes.Add($"socket:[{columns[9]}]");
            }
        }
        if (inodes.Count == 0) return null;

        foreach (var directory in Directory.EnumerateDirectories("/proc"))
        {
            if (!int.TryParse(Path.GetFileName(directory), out var pid)) continue;
            try
            {
                foreach (var descriptor in Directory.EnumerateFileSystemEntries(Path.Combine(directory, "fd")))
                {
                    if (new FileInfo(descriptor).LinkTarget is { } target && inodes.Contains(target))
                        return new PortOwner(pid, File.ReadAllText(Path.Combine(directory, "comm")).Trim());
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
        return null;
    }

    private static PortOwner? FindWindows(int port)
    {
        using var netstat = Process.Start(new ProcessStartInfo("netstat", "-ano -p tcp")
        {
            RedirectStandardOutput = true,
            CreateNoWindow = true,
            UseShellExecute = false,
        });
        if (netstat is null) return null;
        var output = netstat.StandardOutput.ReadToEnd();
        netstat.WaitForExit(3000);
        foreach (var line in output.Split('\n'))
        {
            var columns = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (columns.Length < 5 || !columns[1].EndsWith($":{port}", StringComparison.Ordinal)
                || !columns[3].Equals("LISTENING", StringComparison.OrdinalIgnoreCase)
                || !int.TryParse(columns[4], out var pid)) continue;
            using var process = Process.GetProcessById(pid);
            return new PortOwner(pid, process.ProcessName);
        }
        return null;
    }
}
