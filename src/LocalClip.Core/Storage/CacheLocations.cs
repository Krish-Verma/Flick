namespace LocalClip.Core.Storage;

/// <summary>
/// The one list of what Flick calls "cache" (Settings → Storage): clip thumbnails, hover-preview
/// sprite strips and Flick's own playback previews, all under the app data root and all rebuilt
/// when needed. The storage legend's Cache figure and "Clear cache" both use this list, so
/// clearing brings the figure down by what it shows. Everything else in the data root
/// (settings, the library index, logs, Rewind snapshots, temp) is not cache: the legend counts
/// it under Other files and Clear cache never touches it.
/// </summary>
public static class CacheLocations
{
    /// <summary>Folders relative to the data root (%LOCALAPPDATA%\LocalClip).</summary>
    public static IReadOnlyList<string> RelativeDirectories { get; } =
    [
        "Thumbnails",
        "sprites",
        // Only Flick's own preview namespace: other files there may be user media.
        Path.Combine("PreviewCache", Media.MediaProber.PlaybackPreviewNamespace),
    ];

    public static IEnumerable<string> Under(string dataRoot) =>
        string.IsNullOrWhiteSpace(dataRoot) ? [] : RelativeDirectories.Select(relative => Path.Combine(dataRoot, relative));

    /// <summary>
    /// Deletes the files in every cache folder (never following links) and returns the bytes freed.
    /// Files in use are skipped; the folders themselves stay.
    /// </summary>
    public static long ClearUnder(string dataRoot)
    {
        long freed = 0;
        foreach (string directory in Under(dataRoot))
        {
            try
            {
                var root = new DirectoryInfo(directory);
                if (!root.Exists || (root.Attributes & FileAttributes.ReparsePoint) != 0) continue;
                var pending = new Stack<DirectoryInfo>();
                pending.Push(root);
                while (pending.Count > 0)
                {
                    var current = pending.Pop();
                    foreach (var file in current.EnumerateFiles())
                    {
                        try
                        {
                            if ((file.Attributes & FileAttributes.ReparsePoint) != 0) continue;
                            long length = file.Length;
                            file.Delete();
                            freed += length;
                        }
                        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { /* In use: kept. */ }
                    }
                    foreach (var child in current.EnumerateDirectories())
                        if ((child.Attributes & FileAttributes.ReparsePoint) == 0) pending.Push(child);
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Security.SecurityException) { }
        }
        return freed;
    }
}
