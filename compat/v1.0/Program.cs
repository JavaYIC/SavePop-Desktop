using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace SavePop.Migration;

internal static class Program
{
    private const string ReadyVariable = "SAVEPOP_UPDATE_READY_FILE";

    [STAThread]
    public static int Main()
    {
        string? ready = Environment.GetEnvironmentVariable(ReadyVariable);
        try
        {
            string install = Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory);
            Payload.EnsureRegular(install, true);
            string desktop = Path.Combine(install, "SavePop.exe");
            var start = new ProcessStartInfo(desktop) { WorkingDirectory = install, UseShellExecute = false };
            using var migration = new Mutex(false, @"Local\SavePop.MigrateFrom10.v1");
            if (!Acquire(migration)) return 1;
            try
            {
                // A v1.0 shortcut is still valid after migration, even after later
                // upgrades. Never reinstall the bundled 1.0.1 over a newer desktop.
                if (ready is null && File.Exists(desktop))
                {
                    Payload.EnsureRegular(desktop);
                    string assembly = Path.Combine(install, "SavePop.dll");
                    Payload.EnsureRegular(assembly);
                    var name = AssemblyName.GetAssemblyName(assembly);
                    if (name.Name != "SavePop" || name.Version is null || name.Version < new Version(1, 0, 1))
                        throw new IOException("Invalid installed SavePop version.");
                    using var process = Process.Start(start);
                    return process is null ? 1 : 0;
                }

                if (ready is not null && !ValidHandoff(ready)) return 1;
                // The old helper releases its mutex before starting us but retains
                // the handle. Acquire it rather than testing the handle's existence.
                using var previous = new Mutex(false, @"Local\LuoDian.Desktop.v1");
                if (!Acquire(previous)) return 1;
                try { return Migrate(install, start, ready); }
                finally { previous.ReleaseMutex(); }
            }
            finally { migration.ReleaseMutex(); }
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or
            ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception or
            System.Security.SecurityException or BadImageFormatException or NotSupportedException)
        {
            // The original updater owns the failure message and rollback. A
            // manually unpacked archive has no such parent.
            if (ready is null)
                MessageBoxW(IntPtr.Zero, "无法启动 SavePop。请确认程序目录完整，并关闭其他版本后重试。", "SavePop", 0x30);
            return 1;
        }
    }

    private static int Migrate(string install, ProcessStartInfo start, string? ready)
    {
        using var payload = new Payload(install);
        using var profile = new Profile();
        using var current = new Mutex(false, @"Local\SavePop.Desktop.v1");
        if (!Acquire(current)) return 1;
        try
        {
            payload.Install();
            start.Environment["SAVEPOP_DATA_DIR"] = Profile.Override() ??
                profile.CopyFrom(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData));
        }
        finally { current.ReleaseMutex(); }

        using var child = Process.Start(start) ?? throw new IOException("SavePop could not be started.");
        if (ready is not null && !ConfirmDesktopStart(child, ready)) return 1;
        payload.Commit();
        profile.Commit();
        EdgeBridge.RegisterIfOwned(install, Registry.CurrentUser, EdgeBridge.Root);
        return 0;
    }

    private static bool ValidHandoff(string marker)
    {
        if (!Path.IsPathFullyQualified(marker) || Path.GetFileName(marker) != "app-ready") return false;
        var payload = Directory.GetParent(marker);
        if (payload?.Name != "payload" || payload.Parent is not { } temp ||
            !temp.Name.StartsWith("SavePop-update-", StringComparison.Ordinal) ||
            !string.Equals(temp.Parent?.FullName, Path.TrimEndingDirectorySeparator(Path.GetTempPath()),
                StringComparison.OrdinalIgnoreCase)) return false;
        Payload.EnsureRegular(temp.FullName, true);
        Payload.EnsureRegular(payload.FullName, true);
        Payload.EnsureRegular(Path.Combine(payload.FullName, "ready"));
        return !Path.Exists(marker);
    }

    private static bool ConfirmDesktopStart(Process child, string marker)
    {
        // Only the real desktop can write the acknowledgement. The original
        // helper observes the launcher process until it consumes that file.
        string request = Path.Combine(Path.GetDirectoryName(marker)!, "ready");
        var elapsed = Stopwatch.StartNew();
        bool acknowledged = false;
        while (elapsed.Elapsed < TimeSpan.FromSeconds(16))
        {
            if (child.HasExited) return false;
            if (!File.Exists(request)) return true;
            if (File.Exists(marker))
            {
                try
                {
                    Payload.EnsureRegular(marker);
                    if (File.ReadAllText(marker).Trim() == "1.0.1.0") acknowledged = true;
                }
                catch (IOException) { /* The parent may already be cleaning up. */ }
            }
            if (acknowledged && !File.Exists(marker)) return true;
            child.WaitForExit(35);
        }
        if (acknowledged && !child.HasExited) return true;
        if (!child.HasExited && child.CloseMainWindow()) child.WaitForExit(1000);
        return false;
    }

    private static bool Acquire(Mutex mutex)
    {
        try { return mutex.WaitOne(0); }
        catch (AbandonedMutexException) { return true; }
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int MessageBoxW(IntPtr window, string message, string title, uint type);
}
