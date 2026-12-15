using System.Text;

namespace AcademicDebate.WinUI;

internal static class AppLog
{
    private static readonly object Sync = new();
    private static string _logDirectory = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "AcademicDebateRoom",
        "logs");

    public static string LogDirectory
    {
        get
        {
            Directory.CreateDirectory(_logDirectory);
            return _logDirectory;
        }
    }

    public static void Initialize(string dataDirectory)
    {
        _logDirectory = Path.Combine(dataDirectory, "logs");
        Directory.CreateDirectory(_logDirectory);
        CleanupOldLogs();
    }

    public static void Info(string message) => Write("INFO", message, null);

    public static void Warning(string message) => Write("WARN", message, null);

    public static void Error(string message, Exception? exception = null) => Write("ERROR", message, exception);

    private static void Write(string level, string message, Exception? exception)
    {
        try
        {
            lock (Sync)
            {
                Directory.CreateDirectory(_logDirectory);
                var path = Path.Combine(_logDirectory, $"academic-debate-{DateTime.Now:yyyyMMdd}.log");
                var builder = new StringBuilder()
                    .Append(DateTimeOffset.Now.ToString("O")).Append(" [").Append(level).Append("] ")
                    .Append(message).AppendLine();
                if (exception is not null) builder.AppendLine(exception.ToString());
                File.AppendAllText(path, builder.ToString(), new UTF8Encoding(false));
                TrimCurrentLog(path);
            }
        }
        catch
        {
        }
    }

    private static void TrimCurrentLog(string path)
    {
        var info = new FileInfo(path);
        if (!info.Exists || info.Length <= 4 * 1024 * 1024) return;
        var lines = File.ReadAllLines(path);
        File.WriteAllLines(path, lines.TakeLast(2000), new UTF8Encoding(false));
    }

    private static void CleanupOldLogs()
    {
        try
        {
            var cutoff = DateTime.Now.AddDays(-30);
            foreach (var file in Directory.EnumerateFiles(_logDirectory, "academic-debate-*.log"))
                if (File.GetLastWriteTime(file) < cutoff) File.Delete(file);
        }
        catch
        {
        }
    }
}
