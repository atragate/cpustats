using System.Diagnostics;
using System.Runtime.InteropServices;

namespace CPUSTATS.Services.Phones;

/// <summary>A program that looks like a game in front: its process id and a display name.</summary>
internal readonly record struct GameInfo(int Pid, string Name, string? Path = null);

/// <summary>
/// Spots a game by what is in front: a window that covers its whole monitor (fullscreen or borderless) and belongs to a
/// program that is not a browser, player or the desktop shell. FPS then comes from the sensor service's frame counters
/// for that process, so a program only counts as a game while it is really presenting frames.
/// </summary>
internal sealed class GameDetector
{
    private static readonly HashSet<string> NotGames = new(StringComparer.OrdinalIgnoreCase)
    {
        "explorer", "dwm", "chrome", "msedge", "firefox", "brave", "opera", "vivaldi", "vlc", "mpv", "mpc-hc64", "mpc-hc",
        "wmplayer", "applicationframehost", "shellexperiencehost", "searchhost", "startmenuexperiencehost", "lockapp",
        "cpustats", "teams", "slack", "discord", "obs64", "mstsc", "vmware", "vmware-vmx", "virtualboxvm",
    };

    /// <summary>The foreground game candidate, or null.</summary>
    public GameInfo? Detect()
    {
#if WINDOWS
        try
        {
            var window = GetForegroundWindow();
            if (window == 0 || !GetWindowRect(window, out var rect)) return null;
            var monitor = MonitorFromWindow(window, 2); // MONITOR_DEFAULTTONEAREST
            var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
            if (monitor == 0 || !GetMonitorInfo(monitor, ref info)) return null;
            var screen = info.Monitor;
            if (rect.Left > screen.Left || rect.Top > screen.Top || rect.Right < screen.Right || rect.Bottom < screen.Bottom) return null;
            GetWindowThreadProcessId(window, out var pid);
            if (pid == 0) return null;
            using var process = Process.GetProcessById((int)pid);
            if (NotGames.Contains(process.ProcessName)) return null;
            var title = process.MainWindowTitle;
            string? path = null;
            try { path = process.MainModule?.FileName; }
            catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException) { }
            return new GameInfo((int)pid, string.IsNullOrWhiteSpace(title) ? process.ProcessName : title.Length > 48 ? title[..48] : title, path);
        }
        catch (Exception error) when (error is InvalidOperationException or ArgumentException or System.ComponentModel.Win32Exception or NotSupportedException)
        {
            return null;
        }
#else
        return null;
#endif
    }

#if WINDOWS
    [StructLayout(LayoutKind.Sequential)]
    private struct Rect { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo { public int Size; public Rect Monitor, Work; public int Flags; }

    [DllImport("user32.dll")] private static extern nint GetForegroundWindow();
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool GetWindowRect(nint window, out Rect rect);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(nint window, out uint pid);
    [DllImport("user32.dll")] private static extern nint MonitorFromWindow(nint window, uint flags);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool GetMonitorInfo(nint monitor, ref MonitorInfo info);
#endif
}
