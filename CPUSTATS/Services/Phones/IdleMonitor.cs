using System.Diagnostics;
using System.Runtime.InteropServices;

namespace CPUSTATS.Services.Phones;

/// <summary>When to pause the phones and when to bring them back. Kept apart from the clock so it can be tested.</summary>
internal static class IdlePolicy
{
    /// <summary>Phones keep showing while a game is on: a controller does not count as PC input.</summary>
    public static bool ShouldPause(TimeSpan idle, int minutes, bool enabled, bool gaming, bool showing) =>
        enabled && !gaming && showing && minutes > 0 && idle >= TimeSpan.FromMinutes(minutes);

    /// <summary>Back as soon as the keyboard or mouse is used, or when the feature is switched off.</summary>
    public static bool ShouldResume(TimeSpan idle, bool enabled) => !enabled || idle < TimeSpan.FromSeconds(3);
}

/// <summary>How long the user has not touched the keyboard or mouse. Windows reads the last input time; Linux uses xprintidle.</summary>
internal sealed class IdleMonitor
{
    private bool _linuxUnavailable;

    public TimeSpan? IdleFor()
    {
#if WINDOWS
        var info = new LastInput { Size = (uint)Marshal.SizeOf<LastInput>() };
        if (!GetLastInputInfo(ref info)) return null;
        return TimeSpan.FromMilliseconds(unchecked((uint)Environment.TickCount - info.Time));
#else
        if (_linuxUnavailable) return null;
        try
        {
            using var process = Process.Start(new ProcessStartInfo("xprintidle") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false })!;
            if (!process.WaitForExit(1500)) { process.Kill(); return null; }
            return long.TryParse(process.StandardOutput.ReadToEnd().Trim(), out var milliseconds) ? TimeSpan.FromMilliseconds(milliseconds) : null;
        }
        catch (Exception error) when (error is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
        {
            _linuxUnavailable = true; // xprintidle is not installed: the feature stays off.
            return null;
        }
#endif
    }

#if WINDOWS
    [StructLayout(LayoutKind.Sequential)]
    private struct LastInput { public uint Size; public uint Time; }

    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool GetLastInputInfo(ref LastInput info);
#endif
}
