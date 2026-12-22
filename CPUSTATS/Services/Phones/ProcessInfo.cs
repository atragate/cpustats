using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace CPUSTATS.Services.Phones;

/// <summary>
/// Facts about another process that .NET's <see cref="Process"/> refuses for elevated or protected programs (games with
/// anti-cheat, launchers running as administrator): the program's path, its CPU time, and an icon that works for any program.
/// </summary>
internal static class ProcessInfo
{
    /// <summary>The program's file path. Uses the limited-access query so it also works for elevated and protected processes.</summary>
    public static string? PathOf(int pid)
    {
#if WINDOWS
        var handle = OpenProcess(0x1000, false, pid); // PROCESS_QUERY_LIMITED_INFORMATION
        if (handle != 0)
        {
            try
            {
                var text = new StringBuilder(1024);
                var length = text.Capacity;
                if (QueryFullProcessImageName(handle, 0, text, ref length)) return text.ToString(0, length);
            }
            finally { CloseHandle(handle); }
        }
        try
        {
            using var process = Process.GetProcessById(pid);
            return process.MainModule?.FileName;
        }
        catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException or ArgumentException) { return null; }
#else
        try { return File.ResolveLinkTarget($"/proc/{pid}/exe", false)?.FullName; }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
#endif
    }

    /// <summary>Total CPU seconds a process has used, or null when it cannot be read.</summary>
    public static double? CpuSeconds(Process process)
    {
#if WINDOWS
        try { return process.TotalProcessorTime.TotalSeconds; }
        catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException) { }
        var handle = OpenProcess(0x1000, false, process.Id);
        if (handle == 0) return null;
        try
        {
            return GetProcessTimes(handle, out _, out _, out var kernel, out var user)
                ? (kernel + user) / 1e7
                : null;
        }
        finally { CloseHandle(handle); }
#else
        return null;
#endif
    }

#if WINDOWS
    /// <summary>
    /// PNG (base64) of the best icon available: the program's own icon at the requested size, then the shell's icon for it,
    /// then the icon of its window. A program with no icon resource still shows what its title bar shows.
    /// </summary>
    public static string? IconPng(string? path, nint window, int size)
    {
        if (path is not null)
        {
            if (FromFile(path, size) is { } png) return png;
        }
        return window != 0 ? FromWindow(window, size) : null;
    }

    private static string? FromFile(string path, int size)
    {
        try
        {
            // Ask for the largest icon in the file so it stays sharp when the phone enlarges it.
            var handles = new nint[1];
            var ids = new uint[1];
            var found = PrivateExtractIcons(path, 0, 256, 256, handles, ids, 1, 0);
            if (found > 0 && handles[0] != 0)
            {
                try { return ToPng(System.Drawing.Icon.FromHandle(handles[0]), size); }
                finally { DestroyIcon(handles[0]); }
            }
            using var icon = System.Drawing.Icon.ExtractAssociatedIcon(path);
            return icon is null ? null : ToPng(icon, size);
        }
        catch (Exception error) when (error is ArgumentException or System.ComponentModel.Win32Exception or IOException or InvalidOperationException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static string? FromWindow(nint window, int size)
    {
        // WM_GETICON with ICON_BIG, then the window class's icon.
        if (!SendMessageTimeout(window, 0x007F, 1, 0, 0x2, 300, out var big)) big = 0;
        var handle = (nint)big;
        if (handle == 0) handle = GetClassLongPtr(window, -14); // GCLP_HICON
        if (handle == 0 && SendMessageTimeout(window, 0x007F, 2, 0, 0x2, 300, out var small)) handle = (nint)small;
        if (handle == 0) return null;
        try { return ToPng(System.Drawing.Icon.FromHandle(handle), size); }
        catch (ArgumentException) { return null; }
    }

    private static string ToPng(System.Drawing.Icon icon, int size)
    {
        using var bitmap = new System.Drawing.Bitmap(icon.ToBitmap(), new System.Drawing.Size(size, size));
        using var stream = new MemoryStream();
        bitmap.Save(stream, System.Drawing.Imaging.ImageFormat.Png);
        return Convert.ToBase64String(stream.ToArray());
    }

    [DllImport("kernel32.dll", SetLastError = true)] private static extern nint OpenProcess(uint access, bool inherit, int pid);
    [DllImport("kernel32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool CloseHandle(nint handle);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryFullProcessImageName(nint process, uint flags, StringBuilder text, ref int length);
    [DllImport("kernel32.dll")] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetProcessTimes(nint process, out long created, out long exited, out long kernel, out long user);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern uint PrivateExtractIcons(string file, int index, int width, int height, nint[] icons, uint[] ids, uint count, uint flags);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool DestroyIcon(nint icon);
    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SendMessageTimeout(nint window, uint message, nint wParam, nint lParam, uint flags, uint timeout, out nuint result);
    [DllImport("user32.dll", EntryPoint = "GetClassLongPtrW")] private static extern nint GetClassLongPtr(nint window, int index);
#endif
}
