using LocalClip.Core.Rules;

namespace LocalClip.Core.Tests;

public class ProcessTimeoutTests
{
    [Fact]
    public void IsCallerCancellation_FalseForInternalTimeout()
    {
        using var caller = new CancellationTokenSource();
        using var timeout = new CancellationTokenSource();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(caller.Token, timeout.Token);
        timeout.Cancel();
        var ex = new OperationCanceledException(linked.Token);
        Assert.False(ProcessTimeout.IsCallerCancellation(ex, caller.Token));
        caller.Cancel();
        Assert.True(ProcessTimeout.IsCallerCancellation(ex, caller.Token));
    }

    [Fact]
    public void ForMedia_ScalesAndClamps()
    {
        var floor = TimeSpan.FromMinutes(2);
        var ceiling = TimeSpan.FromMinutes(60);
        Assert.Equal(floor, ProcessTimeout.ForMedia(30, floor, 4, ceiling));
        Assert.Equal(ceiling, ProcessTimeout.ForMedia(1200, floor, 4, ceiling));
        Assert.Equal(TimeSpan.FromMinutes(40), ProcessTimeout.ForMedia(600, floor, 4, ceiling));
    }
}
