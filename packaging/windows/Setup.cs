using System;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Security.Cryptography;
using System.Threading;
using System.Windows.Forms;

internal static class Setup
{
    [STAThread]
    private static int Main()
    {
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        try
        {
            using (var mutex = new Mutex(false, @"Global\CPUSTATS.Setup"))
            {
                try
                {
                    if (!mutex.WaitOne(0))
                    {
                        MessageBox.Show("CPUSTATS Setup is already running.", "CPUSTATS Setup");
                        return 1618;
                    }
                }
                catch (AbandonedMutexException) { }

                try { return RunInstaller(); }
                finally { mutex.ReleaseMutex(); }
            }
        }
        catch (Exception ex)
        {
            MessageBox.Show(ex.Message, "CPUSTATS Setup", MessageBoxButtons.OK, MessageBoxIcon.Error);
            return 1603;
        }
    }

    private static int RunInstaller()
    {
        string cache = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            "CPUSTATS Setup Cache");
        Directory.CreateDirectory(cache);
        if ((File.GetAttributes(cache) & FileAttributes.ReparsePoint) != 0)
            throw new IOException("Setup cannot use a redirected installer cache.");

        string version = FileVersionInfo.GetVersionInfo(Assembly.GetExecutingAssembly().Location).FileVersion;
        using (Stream source = Assembly.GetExecutingAssembly().GetManifestResourceStream("CPUSTATS.msi"))
        using (var sha = SHA256.Create())
        {
            byte[] embeddedHash = sha.ComputeHash(source);
            source.Position = 0;
            string suffix = BitConverter.ToString(embeddedHash, 0, 8).Replace("-", "");
            string package = Path.Combine(cache, "CPUSTATS-" + version + "-" + suffix + ".msi");
            if (!File.Exists(package))
            {
                string temporary = Path.Combine(cache, Guid.NewGuid().ToString("N") + ".tmp");
                try
                {
                    using (var output = new FileStream(temporary, FileMode.CreateNew))
                        source.CopyTo(output);
                    File.Move(temporary, package);
                }
                finally { File.Delete(temporary); }
                source.Position = 0;
            }

            using (var cached = File.OpenRead(package))
            {
                if (!StructuralEquals(embeddedHash, sha.ComputeHash(cached)))
                    throw new IOException("The cached installer differs from this copy of Setup.");

                using (var window = new SetupWindow(package, version))
                {
                    Application.Run(window);
                    return window.ExitCode;
                }
            }
        }
    }

    private static bool StructuralEquals(byte[] first, byte[] second)
    {
        return System.Collections.StructuralComparisons.StructuralEqualityComparer.Equals(first, second);
    }
}
