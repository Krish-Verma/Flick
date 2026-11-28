namespace LocalClip.Core.Storage;

/// <summary>
/// The one list of what Settings → Storage calls "Previews": hover-preview sprite strips and
/// Flick's own playback previews, both under the app data root and both rebuilt when needed.
/// The legend's Previews figure and "Clear previews" both use this list, so clearing brings the
/// figure down by what it shows. Clip thumbnails are not previews (main only rebuilds them on
/// selection, so clearing them would blank the shelf); like everything else in the data root
/// (settings, the library index, logs, Rewind snapshots, temp) they count under Other files and
/// Clear previews never touches them.
/// </summary>
public static class CacheLocations
{
    /// <summary>Folders relative to the data root (%LOCALAPPDATA%\LocalClip).</summary>
    public static IReadOnlyList<string> RelativeDirectories { get; } =
    [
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
