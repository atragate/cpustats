using System.ComponentModel;
using System.Diagnostics;
using System.Text.RegularExpressions;

namespace CPUSTATS.Services.Phones;

internal sealed record AdbResult(int ExitCode, string Output, string Error)
{
    public bool Ok => ExitCode == 0;
    public string Message => (Error.Trim().Length > 0 ? Error : Output).Trim();
}

/// <summary>One line of <c>adb devices -l</c>.</summary>
internal sealed record AdbDevice(string Serial, string State, string? Model, bool Wireless)
{
    public bool Ready => State == "device";
}

/// <summary>Runs the adb client. Finds adb beside the app, in the Android SDK or on PATH.</summary>
internal sealed partial class Adb
{
    private static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(15);

    public string? Executable { get; }
    public bool Available => Executable is not null;

    public Adb(string? executable = null) => Executable = executable ?? Locate();

    public static string? Locate()
    {
        var name = OperatingSystem.IsWindows() ? "adb.exe" : "adb";
        var candidates = new List<string>
        {
            Path.Combine(AppContext.BaseDirectory, "platform-tools", name),
            Path.Combine(AppContext.BaseDirectory, name),
            // Linux packages keep the bundled adb in <prefix>/lib/cpustats, beside <prefix>/bin.
            Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "lib", "cpustats", "platform-tools", name)),
        };
        foreach (var variable in new[] { "ANDROID_HOME", "ANDROID_SDK_ROOT" })
            if (Environment.GetEnvironmentVariable(variable) is { Length: > 0 } sdk)
                candidates.Add(Path.Combine(sdk, "platform-tools", name));
        candidates.Add(OperatingSystem.IsWindows()
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Android", "Sdk", "platform-tools", name)
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Android", "Sdk", "platform-tools", name));
        foreach (var directory in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            candidates.Add(Path.Combine(directory.Trim('"'), name));
        return candidates.FirstOrDefault(File.Exists);
    }

    /// <summary>Starts the adb server without capturing output: the forked server would hold the pipes open.</summary>
    public async Task<bool> StartServerAsync(CancellationToken cancellation)
    {
        if (Executable is null) return false;
        try
        {
            using var process = Process.Start(new ProcessStartInfo(Executable)
            {
                ArgumentList = { "start-server" },
                UseShellExecute = false,
                CreateNoWindow = true,
            });
            if (process is null) return false;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            timeout.CancelAfter(TimeSpan.FromSeconds(20));
            await process.WaitForExitAsync(timeout.Token);
            return process.ExitCode == 0;
        }
        catch (Exception error) when (error is Win32Exception or InvalidOperationException or OperationCanceledException && !cancellation.IsCancellationRequested)
        {
            return false;
        }
    }

    /// <summary>Stops and starts the adb server. A server that has gone stale keeps listing no devices until it is restarted.</summary>
    public async Task<bool> RestartServerAsync(CancellationToken cancellation)
    {
        if (Executable is null) return false;
        await RunAsync(null, new[] { "kill-server" }, TimeSpan.FromSeconds(8), cancellation);
        return await StartServerAsync(cancellation);
    }

    /// <summary>True when Windows reports a connected phone with an ADB interface.</summary>
    public static async Task<bool> UsbAdbInterfacePresentAsync(CancellationToken cancellation)
    {
        if (!OperatingSystem.IsWindows()) return false;
        try
        {
            using var process = Process.Start(new ProcessStartInfo("pnputil.exe")
            {
                ArgumentList = { "/enum-devices", "/connected", "/class", "AndroidUsbDeviceClass" },
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
            });
            if (process is null) return false;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            timeout.CancelAfter(TimeSpan.FromSeconds(8));
            var output = await process.StandardOutput.ReadToEndAsync(timeout.Token);
            await process.WaitForExitAsync(timeout.Token);
            return output.Contains("USB\\VID_", StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception error) when (error is Win32Exception or InvalidOperationException or OperationCanceledException && !cancellation.IsCancellationRequested)
        {
            return false;
        }
    }

    public Task<AdbResult> RunAsync(string? serial, CancellationToken cancellation, params string[] arguments) =>
        RunAsync(serial, arguments, DefaultTimeout, cancellation);

    public async Task<AdbResult> RunAsync(string? serial, IReadOnlyList<string> arguments, TimeSpan timeout, CancellationToken cancellation)
    {
        if (Executable is null) return new AdbResult(-1, "", "adb was not found.");
        var start = new ProcessStartInfo(Executable)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
        };
        if (serial is not null)
        {
            start.ArgumentList.Add("-s");
            start.ArgumentList.Add(serial);
        }
        foreach (var argument in arguments) start.ArgumentList.Add(argument);

        Process? process;
        try { process = Process.Start(start); }
        catch (Win32Exception error) { return new AdbResult(-1, "", error.Message); }
        if (process is null) return new AdbResult(-1, "", "adb could not start.");

        using (process)
        {
            process.StandardInput.Close();
            var output = process.StandardOutput.ReadToEndAsync(cancellation);
            var error = process.StandardError.ReadToEndAsync(cancellation);
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            limit.CancelAfter(timeout);
            try
            {
                await process.WaitForExitAsync(limit.Token);
                return new AdbResult(process.ExitCode, await output, await error);
            }
            catch (OperationCanceledException)
            {
                try { process.Kill(true); }
                catch (InvalidOperationException) { }
                catch (Win32Exception) { }
                cancellation.ThrowIfCancellationRequested();
                return new AdbResult(-1, "", $"adb {string.Join(' ', arguments)} timed out.");
            }
        }
    }

    public static IReadOnlyList<AdbDevice> ParseDevices(string output)
    {
        var devices = new List<AdbDevice>();
        foreach (var raw in output.Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0 || line.StartsWith("List of devices", StringComparison.Ordinal) || line.StartsWith('*'))
                continue;
            var fields = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (fields.Length < 2) continue;
            // "no permissions (...)" on Linux splits into several words; keep the first.
            var state = fields[1];
            string? model = null;
            foreach (var field in fields.Skip(2))
                if (field.StartsWith("model:", StringComparison.Ordinal))
                    model = field["model:".Length..].Replace('_', ' ');
            devices.Add(new AdbDevice(fields[0], state, model, IsWireless(fields[0])));
        }
        return devices;
    }

    public static bool IsWireless(string serial) =>
        serial.Contains("._adb-tls-connect.", StringComparison.Ordinal) || EndpointPattern().IsMatch(serial);

    /// <summary>Reads the IPv4 address from <c>ip -f inet addr show wlan0</c>.</summary>
    public static string? ParseWifiAddress(string output) =>
        InetPattern().Match(output) is { Success: true } match ? match.Groups[1].Value : null;

    public static int? ParseVersionCode(string dumpsys) =>
        VersionCodePattern().Match(dumpsys) is { Success: true } match && int.TryParse(match.Groups[1].Value, out var code) ? code : null;

    /// <summary>Accepts <c>host:port</c> with an IPv4 address or host name.</summary>
    public static bool IsEndpoint(string value) => EndpointPattern().IsMatch(value);

    [GeneratedRegex(@"\A[A-Za-z0-9.\-]+:\d{1,5}\z")] private static partial Regex EndpointPattern();
    [GeneratedRegex(@"inet (\d{1,3}(?:\.\d{1,3}){3})/")] private static partial Regex InetPattern();
    [GeneratedRegex(@"versionCode=(\d+)")] private static partial Regex VersionCodePattern();
}
