using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows.Threading;
using LocalClip.Core.GameDetection;
using LocalClip.Core.Rules;

namespace LocalClip.App.Services;

/// <summary>
/// Settings → Features → Gaming mode. While a game is in front, Flick gets out of its way:
/// <list type="bullet">
/// <item>optional modules pause (<see cref="ActiveChanged"/>; the Sound module stops its Bluetooth listener);</item>
/// <item>Flick.exe runs in Windows efficiency mode (EcoQoS), while the capture worker is explicitly
/// kept at full speed so clips never suffer;</item>
/// <item>when the window is hidden, one working-set trim returns memory to the game (no collection, nothing pauses).</item>
/// </list>
/// Global shortcuts keep working. A game is: Flick's automatic game session, a recognised game in
/// front, or any other app covering its whole monitor. The poll runs every 3 s only while Gaming
/// mode is on; it reads the foreground window and nothing else.
/// </summary>
public sealed class GamingModeService : IDisposable
{
    public static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(3);

    private readonly Dispatcher _dispatcher;
    private readonly Func<bool> _automaticGameActive;
    private readonly Func<int?> _captureHostProcessId;
    private readonly Func<bool> _windowHidden;
    private readonly Func<IReadOnlyList<ApprovedGameProfile>> _profiles;
    private readonly DispatcherTimer _timer;
    private readonly ForegroundGameProbe _probe = new();
    private readonly GamingModeTracker _tracker = new();
    private bool _enabled;
    private bool _polling;
    private bool _disposed;
    private int? _optedOutHost;

    public GamingModeService(Dispatcher dispatcher, Func<bool> automaticGameActive, Func<int?> captureHostProcessId,
        Func<bool> windowHidden, Func<IReadOnlyList<ApprovedGameProfile>> profiles)
    {
        _dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));
        _automaticGameActive = automaticGameActive;
        _captureHostProcessId = captureHostProcessId;
        _windowHidden = windowHidden;
        _profiles = profiles;
        _timer = new DispatcherTimer(DispatcherPriority.Background, dispatcher) { Interval = PollInterval };
        _timer.Tick += async (_, _) => await PollAsync();
    }

    public bool IsEnabled => _enabled;
    public bool IsActive => _tracker.IsActive;

    /// <summary>Entered (true) or left (false). UI thread.</summary>
    public event Action<bool>? ActiveChanged;

    public void SetEnabled(bool enabled)
    {
        if (_disposed || _enabled == enabled) return;
        _enabled = enabled;
        if (enabled) _timer.Start();
        else
        {
            _timer.Stop();
            if (_tracker.Reset()) Leave();
        }
    }

    /// <summary>Flick came forward: leave at once so the window is fully responsive.</summary>
    public void NotifyFlickActivated()
    {
        if (_disposed || !_enabled) return;
        if (_tracker.Observe(gameInFront: false, flickInFront: true)) Leave();
    }

    private async Task PollAsync()
    {
        if (_polling || _disposed || !_enabled) return;
        _polling = true;
        try
        {
            // The user is in Flick (editor, quick panel): full speed, even mid-game.
            bool flick = IdleMonitor.IsFlickForeground();
            bool game = false;
            if (!flick)
            {
                bool automatic = _automaticGameActive();
                var profiles = _profiles();
                game = automatic || await Task.Run(() => IsGameInFront(profiles));
            }
            if (_disposed || !_enabled) return;
            if (_tracker.Observe(game, flickInFront: flick))
            {
                if (_tracker.IsActive) Enter();
                else Leave();
            }
            if (_tracker.IsActive) KeepCaptureHostAtFullSpeed();
        }
        catch (Exception error) { FlickLog.Write("Gaming mode", "Couldn't check the foreground window: " + error.Message); }
        finally { _polling = false; }
    }

    private bool IsGameInFront(IReadOnlyList<ApprovedGameProfile> profiles)
    {
        var window = _probe.Probe();
        if (window != null && AutoGameRecognizer.Recognize(window.Process.ExecutablePath, window.Title, window.Width,
                window.Height, isFlick: false, window.Elevated, profiles) != null)
            return true;
        return IdleMonitor.IsForegroundFullscreen();
    }

    private void Enter()
    {
        SetEfficiencyMode(Environment.ProcessId, ThrottleState.Efficient);
        KeepCaptureHostAtFullSpeed();
        if (_windowHidden())
        {
            // Return what a hidden window doesn't need. Once per game, a moment after it starts.
            _ = Task.Run(async () =>
            {
                await Task.Delay(TimeSpan.FromSeconds(2));
                if (_disposed || !_tracker.IsActive) return;
                // Only the working set: no collection, so hotkeys and saves are never paused.
                try { _ = SetProcessWorkingSetSize(GetCurrentProcess(), -1, -1); }
                catch (Exception error) { FlickLog.Write("Gaming mode", "Couldn't trim memory: " + error.Message); }
            });
        }
        FlickLog.Write("Gaming mode", "Game in front: Flick switched to efficiency mode.");
        ActiveChanged?.Invoke(true);
    }

    private void Leave()
    {
        SetEfficiencyMode(Environment.ProcessId, ThrottleState.SystemDefault);
        _optedOutHost = null;
        ActiveChanged?.Invoke(false);
    }

    /// <summary>
    /// The capture worker may start after Flick entered efficiency mode (automatic replay starts
    /// exactly when a game appears), so it is opted out explicitly, once per process.
    /// </summary>
    private void KeepCaptureHostAtFullSpeed()
    {
        int? host = _captureHostProcessId();
        if (host is not int pid || pid == _optedOutHost) return;
        if (SetEfficiencyMode(pid, ThrottleState.FullSpeed)) _optedOutHost = pid;
    }

    private enum ThrottleState { SystemDefault, Efficient, FullSpeed }

    /// <summary>EcoQoS through SetProcessInformation(ProcessPowerThrottling). False when Windows refused.</summary>
    private static bool SetEfficiencyMode(int processId, ThrottleState state)
    {
        if (!OperatingSystem.IsWindows()) return false;
        var throttling = new ProcessPowerThrottlingState
        {
            Version = 1,
            ControlMask = state == ThrottleState.SystemDefault ? 0u : PowerThrottlingExecutionSpeed,
            StateMask = state == ThrottleState.Efficient ? PowerThrottlingExecutionSpeed : 0u,
        };
        bool self = processId == Environment.ProcessId;
        IntPtr handle = self ? GetCurrentProcess() : OpenProcess(ProcessSetInformation, false, (uint)processId);
        if (handle == IntPtr.Zero) return false;
        try
        {
            return SetProcessInformation(handle, ProcessPowerThrottling, ref throttling, Marshal.SizeOf<ProcessPowerThrottlingState>());
        }
        catch (Exception error) when (error is EntryPointNotFoundException or DllNotFoundException) { return false; }
        finally { if (!self) CloseHandle(handle); }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _timer.Stop();
        if (_tracker.Reset()) SetEfficiencyMode(Environment.ProcessId, ThrottleState.SystemDefault);
        _disposed = true;
        ActiveChanged = null;
    }

    private const int ProcessPowerThrottling = 4;
    private const uint PowerThrottlingExecutionSpeed = 0x1;
    private const uint ProcessSetInformation = 0x0200;

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessPowerThrottlingState
    {
        public uint Version;
        public uint ControlMask;
        public uint StateMask;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetProcessInformation(IntPtr process, int informationClass,
        ref ProcessPowerThrottlingState information, int size);

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint access, bool inherit, uint processId);

    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(IntPtr handle);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetProcessWorkingSetSize(IntPtr process, nint minimum, nint maximum);
}
