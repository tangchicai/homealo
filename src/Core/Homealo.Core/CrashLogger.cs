using System.Globalization;
using System.Text;

namespace Homealo.Core;

/// <summary>
/// Lightweight append-only crash logger writing unhandled exception details to data/crash.log.
/// </summary>
public static class CrashLogger
{
    private static readonly Lock WriteLock = new();
    private const long MaxLogBytes = 2 * 1024 * 1024;
    private static string? _logPath;
    private static bool _installed;

    public static string? LogPath => _logPath;

    public static void Install(string dataDirectory)
    {
        lock (WriteLock)
        {
            _logPath = Path.Combine(dataDirectory, "crash.log");
            if (_installed)
                return;
            _installed = true;
        }

        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            LogException(
                e.IsTerminating ? "AppDomain.UnhandledException (Terminating)" : "AppDomain.UnhandledException",
                e.ExceptionObject as Exception,
                e.ExceptionObject?.ToString());
        };

        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            LogException("TaskScheduler.UnobservedTaskException", e.Exception);
            e.SetObserved();
        };
    }

    public static void LogException(string source, Exception? ex, string? fallbackDetail = null)
    {
        string? path = _logPath;
        if (string.IsNullOrWhiteSpace(path))
            return;

        try
        {
            lock (WriteLock)
            {
                string? dir = Path.GetDirectoryName(path);
                if (!string.IsNullOrWhiteSpace(dir))
                    Directory.CreateDirectory(dir);

                if (File.Exists(path) && new FileInfo(path).Length > MaxLogBytes)
                {
                    string backup = path + ".old";
                    File.Move(path, backup, overwrite: true);
                }

                var sb = new StringBuilder(512);
                sb.AppendLine(string.Create(CultureInfo.InvariantCulture, $"=== {DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss zzz} [{source}] ==="));
                if (ex is not null)
                    sb.AppendLine(ex.ToString());
                else if (!string.IsNullOrWhiteSpace(fallbackDetail))
                    sb.AppendLine(fallbackDetail);
                else
                    sb.AppendLine("(no exception object)");
                sb.AppendLine();

                File.AppendAllText(path, sb.ToString(), Encoding.UTF8);
            }
        }
        catch
        {
        }
    }
}
