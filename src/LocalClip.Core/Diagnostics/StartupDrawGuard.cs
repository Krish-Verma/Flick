namespace LocalClip.Core.Diagnostics;

/// <summary>
/// Remembers whether the last visible start of the main window ever drew a frame. A start that
/// never drew (a blank window the user had to close, a render failure, a stuck first frame)
/// switches the next start to safe display: software rendering and no Mica backdrop. Safe display
/// then stays on, because normal display already failed on this PC, until the user turns it off.
/// Two empty marker files; nothing runs after startup. Never throws: a guard that can't write
/// simply keeps normal display.
/// </summary>
public sealed class StartupDrawGuard
{
    public const string PendingFileName = "display-start-pending";
    public const string SafeFileName = "display-safe-mode";

    private readonly string _pending;
    private readonly string _safe;

    public StartupDrawGuard(string directory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        _pending = Path.Combine(directory, PendingFileName);
        _safe = Path.Combine(directory, SafeFileName);
        PreviousStartDidNotDraw = Exists(_pending);
        if (PreviousStartDidNotDraw) Touch(_safe);
        SafeDisplay = PreviousStartDidNotDraw || Exists(_safe);
    }

    /// <summary>The last visible start never drew its first frame.</summary>
    public bool PreviousStartDidNotDraw { get; }

    /// <summary>This session uses software rendering and a solid background.</summary>
    public bool SafeDisplay { get; }

    /// <summary>The main window is about to appear on screen.</summary>
    public void BeginAttempt() => Touch(_pending);

    /// <summary>The main window drew its first frame.</summary>
    public void Drew() => Delete(_pending);

    /// <summary>The window went straight to the tray: nothing was meant to draw.</summary>
    public void Abandon() => Delete(_pending);

    /// <summary>The next start tries normal display again.</summary>
    public void ClearSafeDisplay()
    {
        Delete(_safe);
        Delete(_pending);
    }

    private static bool Exists(string path)
    {
        try { return File.Exists(path); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return false; }
    }

    private static void Touch(string path)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllBytes(path, []);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or NotSupportedException) { }
    }

    private static void Delete(string path)
    {
        try { File.Delete(path); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }
}
