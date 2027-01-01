using System;
using System.Diagnostics;
using System.Reflection;
using System.Threading;
using System.Windows.Media;
using System.Windows.Threading;
using LocalClip.Core.Diagnostics;

namespace LocalClip.App.Services;

/// <summary>
/// Startup evidence in flick.log, so a window that opens blank says where it stopped: one header
/// line (version, Windows build, render tier, display mode), one "first frame" line, and lines
/// only when something goes wrong. A watchdog thread checks the UI thread once a second for the
/// first 90 seconds and then exits; it costs nothing while gaming.
/// </summary>
internal static class FlickStartupTrace
{
    public static readonly TimeSpan WatchPeriod = TimeSpan.FromSeconds(90);
    public static readonly TimeSpan StallThreshold = TimeSpan.FromSeconds(5);

    private static readonly Stopwatch Clock = Stopwatch.StartNew();
    private static volatile string _step = "starting";
    private static long _firstFrameMs = -1;
    private static long _visibleWindowSinceMs;

    public static StartupDrawGuard? DrawGuard { get; private set; }

    /// <summary>Milliseconds since Flick started.</summary>
    public static long ElapsedMs => Clock.ElapsedMilliseconds;

    /// <summary>The startup step now running; named in the log if the UI thread stalls.</summary>
    public static void Step(string step) => _step = step;

    public static void Begin(StartupDrawGuard guard, bool safeDisplay)
    {
        DrawGuard = guard;
        Volatile.Write(ref _visibleWindowSinceMs, ElapsedMs);
        string version = typeof(FlickStartupTrace).Assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "unknown";
        int tier = RenderCapability.Tier >> 16;
        string display = safeDisplay
            ? (guard.PreviousStartDidNotDraw ? "safe (the last start never drew)" : "safe")
            : "normal";
        FlickLog.Write("Startup", $"Flick {version} on Windows {Environment.OSVersion.Version}, " +
            $"render tier {tier}, display {display}, transparency {(FlickVisualPreferences.CanUseTransparency ? "on" : "off")}");
    }

    /// <summary>The main window drew its first frame.</summary>
    public static void FirstFrame()
    {
        if (Interlocked.CompareExchange(ref _firstFrameMs, ElapsedMs, -1) != -1) return;
        DrawGuard?.Drew();
        FlickLog.Write("Startup", $"First frame after {_firstFrameMs} ms");
    }

    /// <summary>
    /// Pings the UI thread once a second for <see cref="WatchPeriod"/>. A stall longer than
    /// <see cref="StallThreshold"/> is logged with the step that was running, once, and again
    /// when the thread answers.
    /// </summary>
    public static void StartWatchdog(Dispatcher dispatcher)
    {
        var thread = new Thread(() => Watch(dispatcher)) { IsBackground = true, Name = "Flick startup watchdog", Priority = ThreadPriority.BelowNormal };
        thread.Start();
    }

    private static void Watch(Dispatcher dispatcher)
    {
        long lastAnswer = ElapsedMs;
        long stalledSince = -1;
        bool reportedNoFrame = false;
        while (ElapsedMs < WatchPeriod.TotalMilliseconds && !dispatcher.HasShutdownStarted)
        {
            try
            {
                _ = dispatcher.BeginInvoke(DispatcherPriority.Send, new Action(() => Interlocked.Exchange(ref lastAnswer, ElapsedMs)));
            }
            catch (Exception) { return; }
            Thread.Sleep(1000);
            long now = ElapsedMs, answered = Interlocked.Read(ref lastAnswer);
            if (now - answered > StallThreshold.TotalMilliseconds)
            {
                if (stalledSince < 0)
                {
                    stalledSince = answered;
                    FlickLog.Write("Startup", $"The window isn't responding: the UI thread has been busy for {(now - answered) / 1000} s during \"{_step}\"");
                }
            }
            else if (stalledSince >= 0)
            {
                FlickLog.Write("Startup", $"The window is responding again after {(answered - stalledSince) / 1000.0:0.0} s (\"{_step}\")");
                stalledSince = -1;
            }
            long visibleSince = Volatile.Read(ref _visibleWindowSinceMs);
            if (!reportedNoFrame && now - visibleSince > 20_000 && Interlocked.Read(ref _firstFrameMs) < 0 && DrawGuard != null && WindowExpected)
            {
                reportedNoFrame = true;
                FlickLog.Write("Startup", $"The window hasn't drawn after 20 s (step \"{_step}\"). The next start uses safe display.");
            }
        }
    }

    /// <summary>False once a launch went straight to the tray (no frame is expected).</summary>
    public static volatile bool WindowExpected = true;

    /// <summary>The window went to the tray without being shown.</summary>
    public static void StartedHidden()
    {
        WindowExpected = false;
        DrawGuard?.Abandon();
    }

    /// <summary>A window that started hidden in the tray is opening visibly for the first time.</summary>
    public static void BeginVisibleWindow()
    {
        if (Interlocked.Read(ref _firstFrameMs) >= 0) return;
        Volatile.Write(ref _visibleWindowSinceMs, ElapsedMs);
        WindowExpected = true;
        DrawGuard?.BeginAttempt();
        Step("opening window from tray");
    }
}
