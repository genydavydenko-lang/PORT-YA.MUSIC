using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Threading;

namespace MusicPort;

public partial class App : System.Windows.Application
{
    private static readonly string LogPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "MusicPort", "startup.log");

    public App()
    {
        DispatcherUnhandledException += OnDispatcherUnhandledException;
        AppDomain.CurrentDomain.UnhandledException += OnUnhandledException;
        TaskScheduler.UnobservedTaskException += OnUnobservedTaskException;
    }

    protected override void OnStartup(StartupEventArgs e)
    {
        WriteLog("=== MusicPort startup ===");
        WriteLog($"OS: {Environment.OSVersion}");
        WriteLog($"64-bit process: {Environment.Is64BitProcess}");
        WriteLog($"Base directory: {AppContext.BaseDirectory}");
        base.OnStartup(e);
    }

    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        WriteException("WPF dispatcher exception", e.Exception);
        MessageBox.Show(
            "MusicPort не смог открыть окно. Подробности записаны в:\n" + LogPath +
            "\n\nОшибка: " + e.Exception.Message,
            "MusicPort · ошибка запуска", MessageBoxButton.OK, MessageBoxImage.Error);
        e.Handled = true;
        Shutdown(1);
    }

    private static void OnUnhandledException(object sender, UnhandledExceptionEventArgs e)
    {
        if (e.ExceptionObject is Exception ex)
            WriteException("Fatal application exception", ex);
        else
            WriteLog("Fatal application exception: " + e.ExceptionObject);
    }

    private static void OnUnobservedTaskException(object? sender, UnobservedTaskExceptionEventArgs e)
    {
        WriteException("Unobserved task exception", e.Exception);
        e.SetObserved();
    }

    internal static void WriteException(string source, Exception ex)
    {
        WriteLog(source + Environment.NewLine + ex);
    }

    private static void WriteLog(string message)
    {
        try
        {
            var directory = Path.GetDirectoryName(LogPath)!;
            Directory.CreateDirectory(directory);
            File.AppendAllText(LogPath,
                $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}] {message}{Environment.NewLine}{Environment.NewLine}",
                Encoding.UTF8);
        }
        catch
        {
            // Logging must never prevent the application from starting.
        }
    }
}
