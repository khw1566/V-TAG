using System.Diagnostics;
using System.Globalization;
using System.Text;

namespace VTag.Media;

/// <summary>
/// Daily log files shared by the desktop app and the worker, kept for <see cref="RetentionDays"/> days.
/// Entries hold error text, job and camera IDs and tool exit codes, never video content.
/// Logging never throws: a failure to write a log must not stop recording or analysis.
/// </summary>
public static class AppLog
{
    public const int RetentionDays = 14;
    private static readonly object Gate = new();
    private static string component = "app";

    /// <summary>%LOCALAPPDATA%\VTag\logs, or VTAG_LOG_DIR when set (used by verification runs).</summary>
    public static string Directory { get; } = Environment.GetEnvironmentVariable("VTAG_LOG_DIR") is { Length: > 0 } custom
        ? Path.GetFullPath(custom)
        : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "VTag", "logs");

    public static string CurrentFile => Path.Combine(Directory, $"{component}-{DateTime.Now:yyyyMMdd}.log");

    /// <summary>Names the log file for this process and removes logs older than the retention period.</summary>
    public static void Initialize(string name)
    {
        component = name;
        try
        {
            System.IO.Directory.CreateDirectory(Directory);
            var cutoff = DateTime.Now.Date.AddDays(-RetentionDays);
            foreach (var file in System.IO.Directory.EnumerateFiles(Directory, "*.log"))
                if (File.GetLastWriteTime(file) < cutoff)
                    File.Delete(file);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }

    public static void Info(string message) => Write("INFO", message, null);

    public static void Warning(string message) => Write("WARN", message, null);

    public static void Error(string context, Exception error) => Write("ERROR", context, error);

    public static void Error(string context, string detail) => Write("ERROR", $"{context}\n{detail}", null);

    private static void Write(string level, string message, Exception? error)
    {
        var entry = new StringBuilder()
            .Append(DateTimeOffset.Now.ToString("yyyy-MM-dd HH:mm:ss.fff zzz", CultureInfo.InvariantCulture))
            .Append(" [").Append(level).Append("] pid=").Append(Environment.ProcessId)
            .Append(' ').Append(message.TrimEnd());
        if (error is not null)
            entry.AppendLine().Append(error);
        entry.AppendLine();
        try
        {
            lock (Gate)
            {
                System.IO.Directory.CreateDirectory(Directory);
                // Several workers may share one daily file; each entry is appended in a single write.
                using var stream = new FileStream(CurrentFile, FileMode.Append, FileAccess.Write,
                    FileShare.ReadWrite | FileShare.Delete);
                stream.Write(Encoding.UTF8.GetBytes(entry.ToString()));
            }
        }
        catch (Exception failure) when (failure is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            Debug.WriteLine(entry.ToString());
        }
    }
}
