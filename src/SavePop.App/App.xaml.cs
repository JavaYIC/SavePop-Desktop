using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows;
using SavePop.Core;

namespace SavePop.App;

public partial class App : Application
{
    private Mutex? instanceMutex;
    private bool ownsMutex;
    private DownloadQueue? queue;
    private PipeServer? pipe;
    private bool shuttingDown;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        try
        {
            instanceMutex = new Mutex(false, @"Local\SavePop.Desktop.v1");
            try
            {
                ownsMutex = instanceMutex.WaitOne(0);
            }
            catch (AbandonedMutexException)
            {
                ownsMutex = true;
            }

            if (!ownsMutex)
            {
                Shutdown();
                return;
            }

            if (SavePopStorage.DirectoryOverride("DATA_DIR") is null && SavePopStorage.PreviousAppRunning())
            {
                MessageBox.Show("请先退出旧版 SavePop，再打开新版以迁移下载记录。", "SavePop",
                    MessageBoxButton.OK, MessageBoxImage.Information);
                Shutdown();
                return;
            }

            var paths = SavePopStorage.Open(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), DownloadsFolder());
            var tools = SavePopStorage.DirectoryOverride("TOOLS_DIR") ?? Path.Combine(AppContext.BaseDirectory, "tools");
            var settings = new SavePopSettingsStore(paths.Data, paths.Downloads, paths.DownloadsOverride);

            queue = new DownloadQueue(paths.Data, settings.Current.DownloadsDirectory, tools);
            queue.UpdatePreferences(new DownloadPreferences(
                settings.Current.DownloadsDirectory, settings.Current.MaximumVideoHeight,
                settings.Current.MaximumConcurrentDownloads));
            var window = new MainWindow(queue, settings);
            MainWindow = window;
            window.Closed += OnWindowClosed;
            window.Show();
            pipe = new PipeServer(queue, Protocol.BridgeFrames.PipeName, window.OpenPostFromEdgeAsync);
            if (!ReportUpdateStartup())
            {
                // Exit promptly so the waiting updater can roll the desktop back.
                CloseApplication();
            }
        }
        catch (Exception ex)
        {
            MessageBox.Show("无法启动 SavePop。\n" + ex.Message, "SavePop", MessageBoxButton.OK, MessageBoxImage.Error);
            CloseApplication();
        }
    }

    private static bool ReportUpdateStartup()
    {
        const string variable = "SAVEPOP_UPDATE_READY_FILE";
        string? marker = Environment.GetEnvironmentVariable(variable);
        if (string.IsNullOrEmpty(marker))
            return true;
        Environment.SetEnvironmentVariable(variable, null);
        try
        {
            string path = Path.GetFullPath(marker);
            var payload = Directory.GetParent(path);
            if (Path.GetFileName(path) != "app-ready" || payload?.Name != "payload" ||
                payload.Parent is not { } stage ||
                !stage.Name.StartsWith("SavePop-update-", StringComparison.Ordinal) ||
                !string.Equals(stage.Parent?.FullName,
                    Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath())),
                    StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            EdgeBundle.Apply(AppContext.BaseDirectory, () =>
            {
                string temporary = path + ".tmp";
                using (var status = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                using (var writer = new StreamWriter(status))
                    writer.Write(typeof(App).Assembly.GetName().Version);
                File.Move(temporary, path);
            });
            return true;
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException
            or ArgumentException or NotSupportedException or System.Text.Json.JsonException
            or KeyNotFoundException or FormatException or InvalidOperationException)
        {
            System.Diagnostics.Trace.TraceError("SavePop Edge update: {0}", error.Message);
            return false;
        }
    }

    private static string DownloadsFolder()
    {
        var folder = new Guid("374DE290-123F-4565-9164-39C4925E467B");
        var result = SHGetKnownFolderPath(in folder, 0, IntPtr.Zero, out var path);
        try
        {
            return result == 0 && Marshal.PtrToStringUni(path) is { Length: > 0 } known
                ? known
                : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
        }
        finally
        {
            Marshal.FreeCoTaskMem(path);
        }
    }

    [DllImport("shell32.dll", ExactSpelling = true)]
    private static extern int SHGetKnownFolderPath(in Guid folder, uint flags, IntPtr token, out IntPtr path);

    private void OnWindowClosed(object? sender, EventArgs e) => CloseApplication();

    private async void CloseApplication()
    {
        if (shuttingDown)
            return;
        shuttingDown = true;
        try
        {
            try
            {
                if (pipe is not null)
                    await pipe.DisposeAsync();
            }
            finally
            {
                if (queue is not null)
                    await queue.DisposeAsync();
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or OperationCanceledException)
        {
            MessageBox.Show("关闭过程中连接或文件写入中断，请在下次启动时核对下载记录。", "SavePop",
                MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally { Shutdown(); }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        if (ownsMutex)
        {
            instanceMutex?.ReleaseMutex();
        }

        instanceMutex?.Dispose();
        base.OnExit(e);
    }
}
