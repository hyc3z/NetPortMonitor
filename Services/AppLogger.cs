using System.IO;

namespace NetPortMonitor.Services;

internal static class AppLogger
{
    private static readonly object Sync = new();
    private static readonly string LogPath = ResolveLogPath();
    private static DateTime _lastThrottledUtc = DateTime.MinValue;

    public static string FilePath => LogPath;

    private static string ResolveLogPath()
    {
        try
        {
            string baseDir = AppContext.BaseDirectory;
            if (!string.IsNullOrWhiteSpace(baseDir) && Directory.Exists(baseDir))
                return Path.Combine(baseDir, "NetPortMonitor.log");
        }
        catch { }

        string fallbackDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Programs", "NetPortMonitor");
        return Path.Combine(fallbackDir, "NetPortMonitor.log");
    }

    public static void Info(string message) => Write("INFO", message);

    public static void Warn(string message) => Write("WARN", message);

    public static void Error(string context, Exception ex) =>
        Write("ERROR", $"{context}: {ex.GetType().FullName}: {ex.Message}{Environment.NewLine}{ex.StackTrace}");

    public static void ErrorThrottled(string context, Exception ex, int minIntervalSeconds = 10)
    {
        var now = DateTime.UtcNow;
        lock (Sync)
        {
            if ((now - _lastThrottledUtc).TotalSeconds < minIntervalSeconds) return;
            _lastThrottledUtc = now;
        }
        Error(context, ex);
    }

    private static void Write(string level, string message)
    {
        try
        {
            lock (Sync)
            {
                string? dir = Path.GetDirectoryName(LogPath);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

                if (File.Exists(LogPath) && new FileInfo(LogPath).Length > 256 * 1024)
                {
                    string oldPath = LogPath + ".old";
                    if (File.Exists(oldPath)) File.Delete(oldPath);
                    File.Move(LogPath, oldPath);
                }

                string line = $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}] [{level}] [PID:{Environment.ProcessId}] {message}{Environment.NewLine}";
                File.AppendAllText(LogPath, line);
            }
        }
        catch { }
    }
}
