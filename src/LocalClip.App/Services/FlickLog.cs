using System;
using System.Diagnostics;
using System.IO;
using System.Text;

namespace LocalClip.App.Services;

/// <summary>
/// A small local error log at %LOCALAPPDATA%\LocalClip\logs\flick.log. It rolls to
/// flick.log.1 once it reaches 1 MB, so at most about 2 MB is kept. Local only:
/// nothing is uploaded. Writing never throws.
/// </summary>
public static class FlickLog
{
    public const long MaxBytes = 1024 * 1024;
    private static readonly object Gate = new();

    public static string DirectoryPath { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "LocalClip", "logs");

    public static string FilePath => Path.Combine(DirectoryPath, "flick.log");

    public static void Error(string source, Exception? error) =>
        Write(source, error == null ? "Unknown error" : error.ToString());

    public static void Write(string source, string message)
    {
        try
        {
            string line = $"{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss.fff zzz} [{source}] {message}{Environment.NewLine}";
            lock (Gate)
            {
                Directory.CreateDirectory(DirectoryPath);
                var file = new FileInfo(FilePath);
                if (file.Exists && file.Length + Encoding.UTF8.GetByteCount(line) > MaxBytes)
                    File.Move(FilePath, FilePath + ".1", overwrite: true);
                File.AppendAllText(FilePath, line, Encoding.UTF8);
            }
        }
        catch (Exception logError)
        {
            Debug.WriteLine("[Flick] Log write failed: " + logError.Message);
        }
    }

    /// <summary>Opens the log in the default text viewer (the "Open log" banner action).</summary>
    public static void Open()
    {
        try
        {
            string target = File.Exists(FilePath) ? FilePath : DirectoryPath;
            Directory.CreateDirectory(DirectoryPath);
            Process.Start(new ProcessStartInfo(target) { UseShellExecute = true });
        }
        catch (Exception error)
        {
            Debug.WriteLine("[Flick] Couldn't open the log: " + error.Message);
        }
    }
}
