using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using LocalClip.Core.Ipc;
using LocalClip.Core.Rules;
using System.Media;
using System.Windows;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using LocalClip.App.Views;

namespace LocalClip.App.Services;

/// <summary>
/// Lazily creates one short-lived overlay per burst of notifications, then
/// closes it completely. Hidden/inactive Flick never runs an overlay timer.
/// Sound uses a tiny generated PCM tone in-process, not a media player engine.
/// </summary>
public sealed class FlickNotificationService : IDisposable
{
    private readonly Dispatcher _dispatcher;
    private ToastOverlayWindow? _window;
    private DispatcherTimer? _dismissTimer;
    private SoundPlayer? _chime;
    private readonly object _soundGate = new();
    private CancellationTokenSource? _soundStop;
    private int _soundBusy;
    private int _soundEpoch;
    private bool _disposed;
    private int _generation;

    public FlickNotificationService(Dispatcher dispatcher)
    {
        _dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));
    }

    public void NotifySaved(double durationSeconds, bool showOverlay, bool playSound, string tone = "Chime", string customPath = "")
    {
        if (_disposed) return;
        if (!_dispatcher.CheckAccess())
        {
            _ = _dispatcher.BeginInvoke(new Action(() =>
                NotifySaved(durationSeconds, showOverlay, playSound, tone, customPath)));
            return;
        }

        if (playSound) PlayChime(tone, customPath);
        if (!showOverlay) return;
        Show("Clip Saved", NotificationWaveRules.DurationText(durationSeconds), error: false);
    }

    /// <summary>
    /// Never fail silently: a failed save always shows the Danger toast with its reason,
    /// whatever the "clip saved" overlay preference, and plays the distinct failure
    /// sound when <paramref name="playFailureSound"/> (FailureSoundEnabled) is on.
    /// </summary>
    public void NotifySaveFailed(string message, bool playFailureSound)
    {
        if (_disposed) return;
        if (!_dispatcher.CheckAccess())
        {
            _ = _dispatcher.BeginInvoke(new Action(() => NotifySaveFailed(message, playFailureSound)));
            return;
        }
        if (playFailureSound) PlayGenerated(ToneKind.Failure);
        Show("Clip not saved", FailureDetail(message), error: true);
    }

    /// <summary>The soft tick for the mark-moment hotkey (callers check the save-sound preference).</summary>
    public void PlayMarkTick()
    {
        if (_disposed) return;
        PlayGenerated(ToneKind.Tick);
    }

    internal static string FailureDetail(string message)
    {
        string text = string.IsNullOrWhiteSpace(message) ? "Check Flick for details." : message.Trim();
        int newline = text.IndexOfAny(['\r', '\n']);
        if (newline > 0) text = text[..newline];
        return text.Length <= 96 ? text : text[..95] + "…";
    }

    private CaptureHostClient? _silenceSource;
    private BannerService? _silenceBanners;
    private Action? _checkAudio;
    public const string SilentMicBannerKey = "silent-mic";

    /// <summary>
    /// Subscribes to the capture host's silence transitions. A silent microphone raises
    /// the "Check audio" banner; sound coming back removes it. No polling: the host
    /// reports transitions with its normal replies and events.
    /// </summary>
    public void ObserveAudioSilence(CaptureHostClient host, BannerService banners, Action checkAudio)
    {
        ArgumentNullException.ThrowIfNull(host);
        if (_silenceSource != null) _silenceSource.AudioSilenceChanged -= OnAudioSilenceChanged;
        _silenceSource = host;
        _silenceBanners = banners ?? throw new ArgumentNullException(nameof(banners));
        _checkAudio = checkAudio;
        host.AudioSilenceChanged += OnAudioSilenceChanged;
    }

    private void OnAudioSilenceChanged(string source, bool silent)
    {
        if (_disposed || !string.Equals(source, "mic", StringComparison.OrdinalIgnoreCase)) return;
        if (!_dispatcher.CheckAccess())
        {
            if (!_dispatcher.HasShutdownStarted)
                _ = _dispatcher.BeginInvoke(new Action(() => OnAudioSilenceChanged(source, silent)));
            return;
        }
        if (silent)
            _silenceBanners?.Post(SilentMicBannerKey, BannerKind.Warning,
                "Your microphone hasn't picked up sound for 2 minutes.", "Check audio", () => _checkAudio?.Invoke());
        else
            _silenceBanners?.Remove(SilentMicBannerKey);
    }

    public void Preview(bool playSound, string tone = "Chime", string customPath = "")
    {
        if (_disposed) return;
        if (!_dispatcher.CheckAccess())
        {
            _ = _dispatcher.BeginInvoke(new Action(() => Preview(playSound, tone, customPath)));
            return;
        }
        if (playSound) PlayChime(tone, customPath);
        Show("Clip Saved", "30 sec", error: false);
    }

    /// <summary>Clicked "Open" on the "Rewind ready" toast.</summary>
    private Action? _toastAction;
    public static readonly TimeSpan ActionToastDuration = TimeSpan.FromSeconds(6);

    /// <summary>
    /// "Rewind ready" with an Open action (spec 5.3 / R1): the snapshot waits until the user opens
    /// Flick or clicks Open. The toast never activates, so the game keeps focus; hovering pauses it.
    /// </summary>
    public void NotifyRewindReady(string detail, Action open)
    {
        if (_disposed) return;
        if (!_dispatcher.CheckAccess())
        {
            _ = _dispatcher.BeginInvoke(new Action(() => NotifyRewindReady(detail, open)));
            return;
        }
        Show("Rewind ready", detail, error: false, actionLabel: "Open", action: open);
    }

    private void Show(string heading, string detail, bool error, string actionLabel = "", Action? action = null)
    {
        if (_disposed) return;

        // Never stack notifications or leave a topmost surface running.
        _generation++;
        _dismissTimer?.Stop();
        if (_window is null)
        {
            var created = new ToastOverlayWindow();
            created.Closed += (_, _) =>
            {
                if (!_disposed && ReferenceEquals(_window, created)) _window = null;
            };
            created.ActionClicked += OnToastAction;
            // Hover pauses the timer (spec 5.5); it only matters for a toast that accepts the pointer.
            created.MouseEnter += (_, _) => _dismissTimer?.Stop();
            created.MouseLeave += (_, _) => { if (ReferenceEquals(_window, created)) _dismissTimer?.Start(); };
            _window = created;
        }
        _toastAction = action;
        _window.SetMessage(heading, detail, error, action == null ? "" : actionLabel);
        if (!_window.IsVisible)
        {
            _window.Opacity = 0;
            _window.Show();
        }

        _window.PlaceOnForegroundDisplay();
        _window.BeginAnimation(Window.OpacityProperty, null);
        if (FlickVisualPreferences.ShouldAnimate)
        {
            _window.Opacity = 0;
            _window.BeginAnimation(Window.OpacityProperty,
                new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(130))
                { FillBehavior = FillBehavior.Stop });
        }
        _window.Opacity = 1;

        _dismissTimer ??= new DispatcherTimer(DispatcherPriority.Background, _dispatcher);
        _dismissTimer.Interval = action == null ? TimeSpan.FromSeconds(2) : ActionToastDuration;
        _dismissTimer.Tick -= OnDismiss;
        _dismissTimer.Tick += OnDismiss;
        _dismissTimer.Start();
    }

    private void OnToastAction(object? sender, EventArgs e)
    {
        var action = _toastAction;
        _toastAction = null;
        OnDismiss(sender, e);
        try { action?.Invoke(); }
        catch (Exception error) { FlickLog.Write("Toast", "Toast action failed: " + FlickLog.Describe(error)); }
    }

    private void OnDismiss(object? sender, EventArgs e)
    {
        _dismissTimer?.Stop();
        if (_window is null) return;
        var window = _window;
        int generation = _generation;
        if (!FlickVisualPreferences.ShouldAnimate)
        {
            _window = null;
            window.Close();
            return;
        }
        var animation = new DoubleAnimation(1, 0, TimeSpan.FromMilliseconds(140))
        {
            FillBehavior = FillBehavior.Stop
        };
        animation.Completed += (_, _) =>
        {
            if (!_disposed && generation == _generation && ReferenceEquals(_window, window))
            {
                _window = null;
                window.Close();
            }
        };
        window.BeginAnimation(Window.OpacityProperty, animation);
    }

    public void StopSound()
    {
        lock (_soundGate)
        {
            _soundEpoch++;
            try { _soundStop?.Cancel(); _chime?.Stop(); } catch { }
        }
    }

    private enum ToneKind { Chime, Quiet, Failure, Tick }

    private void PlayGenerated(ToneKind kind) => PlaySound(() => CreateToneWave(kind));

    private void PlayChime(string tone, string customPath) => PlaySound(() =>
    {
        try
        {
            return tone == "Custom" ? new MemoryStream(NotificationSoundFile.Read(customPath))
                : CreateToneWave(tone == "Quiet" ? ToneKind.Quiet : ToneKind.Chime);
        }
        catch { return CreateToneWave(ToneKind.Chime); }
    });

    private void PlaySound(Func<MemoryStream> createWave)
    {
        // Coalesce bursts; IO, validation and decoding never run on the save/UI path.
        if (Interlocked.CompareExchange(ref _soundBusy, 1, 0) != 0) return;
        int epoch;
        lock (_soundGate) epoch = _soundEpoch;
        _ = Task.Run(async () =>
        {
            try
            {
                MemoryStream wave = createWave();
                using var stop = new CancellationTokenSource();
                _ = NotificationWaveRules.TryGetDuration(wave.ToArray(), out double seconds);
                using (wave)
                using (var player = new SoundPlayer(wave))
                {
                    player.Load();
                    lock (_soundGate)
                    {
                        if (_disposed || epoch != _soundEpoch) return;
                        _chime = player;
                        _soundStop = stop;
                        player.Play(); // Start atomically with the disabled/disposed check.
                    }
                    await Task.Delay(TimeSpan.FromSeconds(seconds + .05), stop.Token);
                    lock (_soundGate) if (ReferenceEquals(_chime, player)) _chime = null;
                }
            }
            catch { /* Confirmation audio never invalidates a saved clip. */ }
            finally
            {
                lock (_soundGate) { _chime = null; _soundStop = null; }
                Interlocked.Exchange(ref _soundBusy, 0);
            }
        });
    }

    private static MemoryStream CreateToneWave(ToneKind kind)
    {
        bool quiet = kind == ToneKind.Quiet;
        const int sampleRate = 22050;
        int sampleCount = kind switch
        {
            ToneKind.Tick => 772,      // 35 ms
            ToneKind.Failure => 7056,  // 320 ms
            _ => 3969                  // 180 ms
        };
        var memory = new MemoryStream(44 + sampleCount * 2);
        using (var writer = new BinaryWriter(memory, System.Text.Encoding.ASCII, leaveOpen: true))
        {
            writer.Write(System.Text.Encoding.ASCII.GetBytes("RIFF"));
            writer.Write(36 + sampleCount * 2);
            writer.Write(System.Text.Encoding.ASCII.GetBytes("WAVEfmt "));
            writer.Write(16);
            writer.Write((short)1);
            writer.Write((short)1);
            writer.Write(sampleRate);
            writer.Write(sampleRate * 2);
            writer.Write((short)2);
            writer.Write((short)16);
            writer.Write(System.Text.Encoding.ASCII.GetBytes("data"));
            writer.Write(sampleCount * 2);
            for (int i = 0; i < sampleCount; i++)
            {
                double t = (double)i / sampleRate;
                double ramp = Math.Min(1d, t / 0.012) *
                              Math.Min(1d, (sampleCount - i) / (sampleRate * 0.065));
                // Rising two-note chime; the failure sound falls (distinct by design);
                // the tick is a single short, soft blip.
                double frequency = kind switch
                {
                    ToneKind.Tick => 1318.5,
                    ToneKind.Failure => i < sampleCount * .5 ? 523.25 : 392,
                    _ => i < sampleCount * .48 ? (quiet ? 660 : 784) : (quiet ? 784 : 1046.5)
                };
                double tone = Math.Sin(2d * Math.PI * frequency * t);
                double level = kind switch { ToneKind.Tick => 1800, ToneKind.Quiet => 2600, _ => 5400 };
                writer.Write((short)(tone * ramp * level)); // deliberately quiet
            }
        }
        memory.Position = 0;
        return memory;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _dismissTimer?.Stop();
        _dismissTimer = null;
        if (_window != null)
        {
            _window.Close();
            _window = null;
        }
        if (_silenceSource != null) _silenceSource.AudioSilenceChanged -= OnAudioSilenceChanged;
        _silenceSource = null;
        StopSound(); // Worker owns bounded stream/player disposal; no idle cache.
    }
}
