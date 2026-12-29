using System.IO;
using System.Text;

namespace PokemonTRILauncher.Services;

public static class LauncherLogger
{
    private const long MaxLogBytes = 2 * 1024 * 1024; // 2 MB
    private static readonly object SyncLock = new();
    private static string? _logPath;

    public static void Initialize(string logFilePath)
    {
        lock (SyncLock)
        {
            _logPath = logFilePath;
            try
            {
                if (File.Exists(logFilePath) && new FileInfo(logFilePath).Length > MaxLogBytes)
                {
                    var backup = logFilePath + ".old";
                    File.Move(logFilePath, backup, overwrite: true);
                }
            }
            catch
            {
                // Nunca bloquear el launcher por el log.
            }
        }
    }

    public static void Info(string message) => Write("INFO", message);
    public static void Warn(string message) => Write("WARN", message);
    public static void Error(string message, Exception? ex = null)
    {
        var full = ex is null ? message : $"{message} | {ex.GetType().Name}: {ex.Message}";
        Write("ERROR", full);
    }

    private static void Write(string level, string message)
    {
        lock (SyncLock)
        {
            if (string.IsNullOrEmpty(_logPath))
            {
                return;
            }

            try
            {
                var line = $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}] [{level}] {message}{Environment.NewLine}";
                File.AppendAllText(_logPath, line, Encoding.UTF8);
            }
            catch
            {
                // Ignorar errores de E/S del archivo de log.
            }
        }
    }
}
