using System;
using System.IO;
using System.Text;
using System.Text.Json;

namespace LocalClip.Core.Storage;

/// <summary>
/// Crash-durable JSON persistence. Writes go to a temp file that is flushed to
/// disk before it replaces the target, and the previous good copy is kept as
/// "&lt;path&gt;.bak" so a torn or zero-length primary can be recovered.
/// </summary>
public static class DurableJson
{
    private static readonly JsonSerializerOptions WriteOptions = new() { WriteIndented = true };

    public static string BackupPath(string path) => path + ".bak";

    public static void Save<T>(string path, T value)
    {
        string? dir = Path.GetDirectoryName(Path.GetFullPath(path));
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        string temp = path + ".tmp";
        byte[] bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(value, WriteOptions));
        using (var stream = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            stream.Write(bytes, 0, bytes.Length);
            stream.Flush(true);
        }
        if (File.Exists(path))
            File.Replace(temp, path, BackupPath(path));
        else
            File.Move(temp, path);
    }

    /// <summary>
    /// Loads the primary file, falling back to the .bak copy when the primary
    /// is missing, empty or unreadable. Returns false when neither is usable.
    /// </summary>
    public static bool TryLoad<T>(string path, out T? value, out bool fromBackup)
    {
        if (TryRead(path, out value))
        {
            fromBackup = false;
            return true;
        }
        if (TryRead(BackupPath(path), out value))
        {
            fromBackup = true;
            return true;
        }
        value = default;
        fromBackup = false;
        return false;
    }

    private static bool TryRead<T>(string file, out T? value)
    {
        value = default;
        try
        {
            if (!File.Exists(file) || new FileInfo(file).Length == 0) return false;
            value = JsonSerializer.Deserialize<T>(File.ReadAllText(file));
            return value is not null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
            or JsonException or NotSupportedException or ArgumentException)
        {
            value = default;
            return false;
        }
    }
}
