using System;

namespace LocalClip.Core.Rules;

public static class IdleRules
{
    public static readonly TimeSpan InactiveThreshold = TimeSpan.FromSeconds(60);

    // Spec 6.2: idle when replay is off, Flick is the foreground window, or the
    // foreground window is not full screen and the user has been inactive > 60 s.
    public static bool IsIdle(bool replayArmed, bool flickForeground, bool foregroundFullscreen, TimeSpan userInactive)
        => !replayArmed
           || flickForeground
           || (!foregroundFullscreen && userInactive > InactiveThreshold);
}
