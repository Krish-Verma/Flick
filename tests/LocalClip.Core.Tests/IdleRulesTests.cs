using System;
using LocalClip.Core.Rules;
using Xunit;

namespace LocalClip.Core.Tests;

public class IdleRulesTests
{
    private static readonly TimeSpan Active = TimeSpan.FromSeconds(1);

    [Fact] public void IsIdle_TrueWhenReplayOff() => Assert.True(IdleRules.IsIdle(false, false, true, Active));
    [Fact] public void IsIdle_TrueWhenFlickForeground() => Assert.True(IdleRules.IsIdle(true, true, true, Active));
    [Fact] public void IsIdle_FalseWhenFullscreenGameWithReplayOn() => Assert.False(IdleRules.IsIdle(true, false, true, TimeSpan.FromMinutes(10)));
    [Fact] public void IsIdle_WindowedInactiveOver60s() => Assert.True(IdleRules.IsIdle(true, false, false, TimeSpan.FromSeconds(61)));
    [Fact] public void IsIdle_WindowedInactiveExactly60sIsNotIdle() => Assert.False(IdleRules.IsIdle(true, false, false, TimeSpan.FromSeconds(60)));
}
