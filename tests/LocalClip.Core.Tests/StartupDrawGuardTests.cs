using LocalClip.Core.Diagnostics;

namespace LocalClip.Core.Tests;

public sealed class StartupDrawGuardTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "flick-draw-guard-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_directory, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    [Fact]
    public void FirstStartUsesNormalDisplay()
    {
        var guard = new StartupDrawGuard(_directory);
        Assert.False(guard.SafeDisplay);
        Assert.False(guard.PreviousStartDidNotDraw);
    }

    [Fact]
    public void StartThatNeverDrewTurnsOnSafeDisplayNextTime()
    {
        new StartupDrawGuard(_directory).BeginAttempt();

        var next = new StartupDrawGuard(_directory);
        Assert.True(next.PreviousStartDidNotDraw);
        Assert.True(next.SafeDisplay);
    }

    [Fact]
    public void StartThatDrewKeepsNormalDisplay()
    {
        var guard = new StartupDrawGuard(_directory);
        guard.BeginAttempt();
        guard.Drew();

        var next = new StartupDrawGuard(_directory);
        Assert.False(next.SafeDisplay);
        Assert.False(next.PreviousStartDidNotDraw);
    }

    [Fact]
    public void SafeDisplayStaysOnAfterItWorks()
    {
        new StartupDrawGuard(_directory).BeginAttempt(); // Normal display failed.
        var safe = new StartupDrawGuard(_directory);
        safe.BeginAttempt();
        safe.Drew(); // Safe display worked: going back to normal would fail again.

        var next = new StartupDrawGuard(_directory);
        Assert.True(next.SafeDisplay);
        Assert.False(next.PreviousStartDidNotDraw);
    }

    [Fact]
    public void ClearingSafeDisplayReturnsToNormalNextStart()
    {
        new StartupDrawGuard(_directory).BeginAttempt();
        var safe = new StartupDrawGuard(_directory);
        safe.ClearSafeDisplay();

        Assert.False(new StartupDrawGuard(_directory).SafeDisplay);
    }

    [Fact]
    public void TrayLaunchThatNeverShowsIsNotAFailure()
    {
        var guard = new StartupDrawGuard(_directory);
        guard.BeginAttempt();
        guard.Abandon(); // Started hidden in the tray: nothing was meant to draw.

        Assert.False(new StartupDrawGuard(_directory).SafeDisplay);
    }

    [Fact]
    public void UnwritableFolderNeverThrowsAndStaysNormal()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_directory)!);
        File.WriteAllText(_directory, "not a folder");
        try
        {
            var guard = new StartupDrawGuard(_directory);
            guard.BeginAttempt();
            guard.Drew();
            guard.ClearSafeDisplay();
            Assert.False(guard.SafeDisplay);
        }
        finally { File.Delete(_directory); }
    }
}
