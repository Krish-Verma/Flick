namespace LocalClip.Core.Rules;

/// <summary>
/// When Gaming mode turns on and off. It enters on the first poll that sees a game in front and
/// leaves after <see cref="MissesToLeave"/> polls without one, so a quick alt-tab or a loading
/// screen doesn't flap it. Bringing Flick forward leaves at once: the user wants Flick responsive.
/// </summary>
public sealed class GamingModeTracker
{
    public const int MissesToLeave = 2;
    private int _misses;

    public bool IsActive { get; private set; }

    /// <summary>One poll. Returns true when <see cref="IsActive"/> changed.</summary>
    public bool Observe(bool gameInFront, bool flickInFront)
    {
        bool before = IsActive;
        if (flickInFront)
        {
            _misses = 0;
            IsActive = false;
        }
        else if (gameInFront)
        {
            _misses = 0;
            IsActive = true;
        }
        else if (IsActive && ++_misses >= MissesToLeave)
        {
            _misses = 0;
            IsActive = false;
        }
        return before != IsActive;
    }

    /// <summary>Gaming mode was turned off in Settings (or Flick is quitting).</summary>
    public bool Reset()
    {
        bool changed = IsActive;
        IsActive = false;
        _misses = 0;
        return changed;
    }

    /// <summary>The Features page status line.</summary>
    public static string Status(bool enabled, bool active) =>
        !enabled ? "Off. Flick keeps its normal priority while you play."
        : active ? "Active now: Flick is in efficiency mode and optional features are paused."
        : "Waiting for a game. It turns on by itself when one is in front.";
}
