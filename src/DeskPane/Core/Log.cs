using System;
using System.IO;

namespace DeskPane.Core;

public static class Log
{
    private static readonly object Gate = new();
    private static string FilePath => Path.Combine(ConfigStore.Directory, "deskpane.log");

    public static void Info(string message) => Write("INFO", message);

    public static void Error(Exception? ex, string? context = null) =>
        Write("ERROR", $"{context} {ex}".Trim());

    private static void Write(string level, string message)
    {
        try
        {
            lock (Gate)
            {
                Directory.CreateDirectory(ConfigStore.Directory);
                var info = new FileInfo(FilePath);
                if (info.Exists && info.Length > 1_000_000) info.Delete();
                File.AppendAllText(FilePath, $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {level} {message}{Environment.NewLine}");
            }
        }
        catch
        {
            // Logging must never crash the app.
        }
    }
}
