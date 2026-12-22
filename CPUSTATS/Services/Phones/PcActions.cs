using System.Diagnostics;
using System.Runtime.InteropServices;

namespace CPUSTATS.Services.Phones;

/// <summary>A program the user lets phones start from the control screen. Only the user edits these, in the settings file.</summary>
internal sealed record PcShortcut(string Label, string File, string Args = "");

/// <summary>What phones may do to this PC. Power is off until the user turns it on.</summary>
internal sealed record PcPolicy(bool AllowMedia, bool AllowPower, IReadOnlyList<PcShortcut> Shortcuts);

/// <summary>The outcome of one action: a message for the phone, and a countdown when a restart or shut down began.</summary>
internal sealed record ActionResult(string Message, bool Ok, string? Countdown = null, int Seconds = 0);

/// <summary>
/// Runs the actions a phone asks for: media and volume keys, capture shortcuts, user-defined shortcuts, and lock, restart
/// and shut down. Every action is checked against the policy first. Restart and shut down start a delayed system command
/// that can be cancelled, they never act at once.
/// </summary>
internal sealed class PcActions(Action<string, string> run, Action<int[]> press)
{
    public static readonly string[] MediaIds =
        ["media.playpause", "media.next", "media.prev", "media.volup", "media.voldown", "media.mute",
         "key.screenshot", "key.snip", "key.record", "key.gamebar", "key.replay", "key.desktop", "key.taskview"];

    /// <summary>Windows virtual-key combinations. The keys are pressed together, in order.</summary>
    private static readonly Dictionary<string, int[]> Keys = new()
    {
        ["media.playpause"] = [0xB3], ["media.next"] = [0xB0], ["media.prev"] = [0xB1],
        ["media.volup"] = [0xAF], ["media.voldown"] = [0xAE], ["media.mute"] = [0xAD],
        ["key.screenshot"] = [0x5B, 0x2C],        // Win + Print Screen: saves to Pictures\Screenshots
        ["key.snip"] = [0x5B, 0x10, 0x53],        // Win + Shift + S: snipping tool
        ["key.desktop"] = [0x5B, 0x44],           // Win + D: show the desktop
        ["key.taskview"] = [0x5B, 0x09],          // Win + Tab: task view
        ["key.record"] = [0x5B, 0x12, 0x52],      // Win + Alt + R: Game Bar start or stop recording
        ["key.gamebar"] = [0x5B, 0x47],           // Win + G
        ["key.replay"] = [0x5B, 0x12, 0x47],      // Win + Alt + G: save the last moments
    };

    /// <summary>Seconds a restart or shut down waits before it happens.</summary>
    public static int Delay => OperatingSystem.IsWindows() ? 10 : 60;

    public ActionResult Execute(string id, PcPolicy policy)
    {
        if (id.StartsWith("power.", StringComparison.Ordinal)) return Power(id[6..], policy);
        if (!policy.AllowMedia) return new("Media keys and shortcuts are off in CPUSTATS settings", false);

        if (id.StartsWith("shortcut.", StringComparison.Ordinal))
        {
            if (!int.TryParse(id.AsSpan(9), out var index) || index < 0 || index >= policy.Shortcuts.Count)
                return new("That shortcut no longer exists", false);
            var shortcut = policy.Shortcuts[index];
            run(shortcut.File, shortcut.Args);
            return new($"Opened {shortcut.Label}", true);
        }

        if (!MediaIds.Contains(id)) return new("Unknown action", false);
        if (OperatingSystem.IsWindows())
        {
            press(Keys[id]);
            return new("Sent", true);
        }
        return Linux(id);
    }

    private ActionResult Linux(string id)
    {
        switch (id)
        {
            case "media.playpause": run("playerctl", "play-pause"); break;
            case "media.next": run("playerctl", "next"); break;
            case "media.prev": run("playerctl", "previous"); break;
            case "media.volup": run("pactl", "set-sink-volume @DEFAULT_SINK@ +5%"); break;
            case "media.voldown": run("pactl", "set-sink-volume @DEFAULT_SINK@ -5%"); break;
            case "media.mute": run("pactl", "set-sink-mute @DEFAULT_SINK@ toggle"); break;
            default: return new("Not available on this system", false);
        }
        return new("Sent", true);
    }

    private ActionResult Power(string action, PcPolicy policy)
    {
        if (!policy.AllowPower) return new("Power actions are off in CPUSTATS settings", false);
        var windows = OperatingSystem.IsWindows();
        var seconds = Delay;
        switch (action)
        {
            case "lock":
                if (windows) run("rundll32.exe", "user32.dll,LockWorkStation"); else run("loginctl", "lock-session");
                return new("PC locked", true);
            case "sleep":
                if (windows) run("rundll32.exe", "powrprof.dll,SetSuspendState 0,1,0"); else run("systemctl", "suspend");
                return new("PC going to sleep", true);
            case "restart":
                if (windows) run("shutdown", $"/r /t {seconds} /c \"CPUSTATS: restart requested from a phone\"");
                else run("shutdown", "-r +1");
                return new($"Restarting in {seconds} seconds", true, "restart", seconds);
            case "shutdown":
                if (windows) run("shutdown", $"/s /t {seconds} /c \"CPUSTATS: shut down requested from a phone\"");
                else run("shutdown", "-P +1");
                return new($"Shutting down in {seconds} seconds", true, "shutdown", seconds);
            case "cancel":
                if (windows) run("shutdown", "/a"); else run("shutdown", "-c");
                return new("Cancelled", true, "cancel");
            default:
                return new("Unknown action", false);
        }
    }

    // ---- The real thing -------------------------------------------------------------------------

    public static PcActions Create() => new(StartProgram, PressKeys);

    private static void StartProgram(string file, string args)
    {
        try
        {
            // The shell resolves programs, documents and protocols such as steam:// the way Start > Run does.
            Process.Start(new ProcessStartInfo(file, args) { UseShellExecute = true, CreateNoWindow = true })?.Dispose();
        }
        catch (Exception error) when (error is System.ComponentModel.Win32Exception or InvalidOperationException or FileNotFoundException) { }
    }

    private static void PressKeys(int[] keys)
    {
#if WINDOWS
        foreach (var key in keys) keybd_event((byte)key, 0, 0, 0);
        foreach (var key in keys.Reverse()) keybd_event((byte)key, 0, 2, 0); // KEYEVENTF_KEYUP
#endif
    }

#if WINDOWS
    [DllImport("user32.dll")] private static extern void keybd_event(byte key, byte scan, uint flags, nuint extra);
#endif
}
