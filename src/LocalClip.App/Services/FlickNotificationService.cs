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

    public void NotifySaved(double durationSeconds, bool showOverlay, bool playSound, string tone = "Chime", string customPath = "") =>
        NotifyClipSaved("", durationSeconds, showOverlay, playSound, tone, customPath, copy: null, open: null);

    /// <summary>
    /// "Clip saved" with "{Game} · m:ss" and, when given, Copy for Discord (primary) and Open
    /// (spec 5.5). The sound plays first: it only runs after the host acknowledged the save.
    /// <paramref name="copy"/> prepares the share file and puts it on the clipboard; the toast
    /// shows its progress and result, with the timer held meanwhile.
    /// </summary>
    public void NotifyClipSaved(string gameName, double durationSeconds, bool showOverlay, bool playSound, string tone,
        string customPath, Func<Task<bool>>? copy, Action? open)
    {
        if (_disposed) return;
        if (!_dispatcher.CheckAccess())
        {
            _ = _dispatcher.BeginInvoke(new Action(() =>
                NotifyClipSaved(gameName, durationSeconds, showOverlay, playSound, tone, customPath, copy, open)));
            return;
        }
        if (playSound) PlayChime(tone, customPath);
        if (!showOverlay) return;
        string detail = ToastText.SavedDetail(gameName, durationSeconds);
        Show(new ToastRequest(ToastText.Saved, detail, false,
            copy == null ? "" : ToastText.CopyForDiscord, open == null ? "" : ToastText.Open, copy != null,
            copy == null ? null : () => CopyFromToastAsync(detail, copy), open, ToastText.SavedDuration, PrimaryKeepsToast: true));
    }

    /// <summary>Structured variant of <see cref="NotifyClipSaved"/> that surfaces explicit copy/export failure messages.</summary>
    public void NotifyClipSavedDetailed(string gameName, double durationSeconds, bool showOverlay, bool playSound, string tone,
        string customPath, Func<Task<ShareOperationResult>>? copyDetailed, Action? open)
    {
        if (_disposed) return;
        if (!_dispatcher.CheckAccess())
        {
            _ = _dispatcher.BeginInvoke(new Action(() =>
                NotifyClipSavedDetailed(gameName, durationSeconds, showOverlay, playSound, tone, customPath, copyDetailed, open)));
            return;
        }
        if (playSound) PlayChime(tone, customPath);
        if (!showOverlay) return;
        string detail = ToastText.SavedDetail(gameName, durationSeconds);
        Show(new ToastRequest(ToastText.Saved, detail, false,
            copyDetailed == null ? "" : ToastText.CopyForDiscord, open == null ? "" : ToastText.Open, copyDetailed != null,
            copyDetailed == null ? null : () => CopyFromToastDetailedAsync(detail, copyDetailed), open, ToastText.SavedDuration, PrimaryKeepsToast: true));
    }

    /// <summary>Copy for Discord from the toast: "Preparing for Discord…", then "Copied, paste in Discord" or why not.</summary>
    private async Task CopyFromToastAsync(string detail, Func<Task<bool>> copy)
    {
        ShareService.ClearLastCopyFailureReason();
        await CopyFromToastCoreAsync(detail, async () =>
        {
            bool copied = await copy();
            if (copied) return new ShareOperationResult(true);
            string? reason = ShareService.LastCopyFailureReason;
            return new ShareOperationResult(false, null, reason ?? "");
        });
    }

    private Task CopyFromToastDetailedAsync(string detail, Func<Task<ShareOperationResult>> copyDetailed) =>
        CopyFromToastCoreAsync(detail, copyDetailed);

    private async Task CopyFromToastCoreAsync(string detail, Func<Task<ShareOperationResult>> copy)
    {
        var window = _window;
        if (window == null) return;
        int generation = _generation; // A newer toast replaces this one; its result is then dropped.
        _dismissTimer?.Stop();
        _copyInProgress = true;
        window.Body.Heading = ToastText.Preparing;
        window.Body.SetActionsEnabled(false);
        bool copied;
        string failure = "";
        try
        {
            var result = await copy();
            copied = result.Success;
            if (!copied && !string.IsNullOrWhiteSpace(result.ErrorMessage))
                failure = ToastText.FailureDetail(result.ErrorMessage);
        }
        catch (Exception error) { copied = false; failure = ToastText.FailureDetail(error.Message); }
        finally { if (generation == _generation) _copyInProgress = false; }
        if (_disposed || generation != _generation || !ReferenceEquals(_window, window)) return;
        // The result has no actions, so it shows as a click-through toast (a new layered window if needed).
        Show(new ToastRequest(copied ? ToastText.Copied : ToastText.CopyFailed,
            copied ? detail : (failure.Length > 0 ? failure : "Open the clip in Flick to see why."), !copied, "", "", false,
            null, null, copied ? ToastText.SavedDuration : ToastText.LongDuration));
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
        Show(new ToastRequest(ToastText.NotSaved, FailureDetail(message), true, "", "", false, null, null, ToastText.LongDuration));
    }

    /// <summary>
    /// A short click-through notice from an optional module ("Microphone muted", "Output: AirPods").
    /// Never takes focus from the game; replaced by the next toast.
    /// </summary>
    public void NotifyStatus(string heading, string detail)
    {
        if (_disposed || string.IsNullOrWhiteSpace(heading)) return;
        if (!_dispatcher.CheckAccess())
        {
            _ = _dispatcher.BeginInvoke(new Action(() => NotifyStatus(heading, detail)));
            return;
        }
        Show(new ToastRequest(heading, detail ?? "", false, "", "", false, null, null, ToastText.SavedDuration));
    }

    /// <summary>The soft tick for the mark-moment hotkey (callers check the save-sound preference).</summary>
    public void PlayMarkTick()
    {
        if (_disposed) return;
        PlayGenerated(ToneKind.Tick);
    }

    internal static string FailureDetail(string message) => ToastText.FailureDetail(message);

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

    /// <summary>Settings → General Preview: the sound, and the clip-saved toast as it looks after a save.</summary>
    public void Preview(bool playSound, string tone = "Chime", string customPath = "")
    {
        if (_disposed) return;
        if (!_dispatcher.CheckAccess())
        {
            _ = _dispatcher.BeginInvoke(new Action(() => Preview(playSound, tone, customPath)));
            return;
        }
        if (playSound) PlayChime(tone, customPath);
        // The actions only close the preview.
        Show(new ToastRequest(ToastText.Saved, ToastText.SavedDetail("Valorant", 30), false, ToastText.CopyForDiscord,
            ToastText.Open, true, () => Task.CompletedTask, () => { }, ToastText.SavedDuration));
    }

    private Func<Task>? _primaryAction;
    private Action? _secondaryAction;
    private bool _copyInProgress;
    private bool _primaryKeepsToast;
    public static readonly TimeSpan ActionToastDuration = ToastText.LongDuration;

    /// <summary>What one toast shows and does.</summary>
    private sealed record ToastRequest(string Heading, string Detail, bool Error, string Primary, string Secondary,
        bool CopyIcon, Func<Task>? PrimaryAction, Action? SecondaryAction, TimeSpan Duration, bool PrimaryKeepsToast = false);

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
        Show(new ToastRequest(ToastText.RewindReady, detail, false, ToastText.Open, "", false,
            () => { open(); return Task.CompletedTask; }, null, ActionToastDuration));
    }

    /// <summary>The toast currently on screen (tests and the render harness read it).</summary>
    internal ToastOverlayWindow? CurrentToast => _window;

    private void Show(ToastRequest request)
    {
        if (_disposed) return;

        // Never stack notifications or leave a topmost surface running.
        _generation++;
        _copyInProgress = false; // A copy still running belongs to the replaced toast.
        _dismissTimer?.Stop();
        // A toast with actions is an Acrylic window (clickable); one without is layered and
        // click-through on the solid Toast surface. The mode is fixed per window, so switch windows.
        bool interactive = request.PrimaryAction != null || request.SecondaryAction != null;
        bool acrylic = interactive && FlickBackdropService.CanUseAcrylic;
        if (_window != null && _window.IsAcrylicWindow != acrylic)
        {
            var replaced = _window;
            _window = null;
            replaced.BeginAnimation(Window.OpacityProperty, null);
            replaced.Close();
        }
        if (_window is null)
        {
            // Created lazily for this burst, closed when it ends (spec 5.5).
            var created = new ToastOverlayWindow(acrylic);
            created.Closed += (_, _) =>
            {
                if (!_disposed && ReferenceEquals(_window, created)) _window = null;
            };
            created.ActionClicked += OnToastPrimary;
            created.SecondaryClicked += OnToastSecondary;
            // Hover pauses the timer (spec 5.5); a toast with actions accepts the pointer.
            created.MouseEnter += (_, _) => _dismissTimer?.Stop();
            created.MouseLeave += (_, _) =>
            {
                if (ReferenceEquals(_window, created) && !_copyInProgress) _dismissTimer?.Start();
            };
            _window = created;
        }
        _primaryAction = request.PrimaryAction;
        _secondaryAction = request.SecondaryAction;
        _primaryKeepsToast = request.PrimaryKeepsToast;
        _window.SetContent(request.Heading, request.Detail, request.Error,
            request.PrimaryAction == null ? "" : request.Primary,
            request.SecondaryAction == null ? "" : request.Secondary, request.CopyIcon);
        bool canAnimateOpacity = FlickVisualPreferences.ShouldAnimate && !_window.IsAcrylicWindow;
        if (!_window.IsVisible)
        {
            if (canAnimateOpacity) _window.Opacity = 0;
            _window.Show();
        }

        _window.PlaceOnForegroundDisplay();
        _window.BeginAnimation(Window.OpacityProperty, null);
        if (canAnimateOpacity)
        {
            _window.Opacity = 0;
            _window.BeginAnimation(Window.OpacityProperty,
                new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(130))
                { FillBehavior = FillBehavior.Stop });
        }
        _window.Opacity = 1;
        RestartTimer(request.Duration);
    }

    private void RestartTimer(TimeSpan duration)
    {
        _dismissTimer ??= new DispatcherTimer(DispatcherPriority.Background, _dispatcher);
        _dismissTimer.Stop();
        _dismissTimer.Interval = duration;
        _dismissTimer.Tick -= OnDismiss;
        _dismissTimer.Tick += OnDismiss;
        // A pointer already over the toast keeps it paused until it leaves.
        if (_window?.IsMouseOver != true) _dismissTimer.Start();
    }

    private async void OnToastPrimary(object? sender, EventArgs e)
    {
        var action = _primaryAction;
        _primaryAction = null;
        if (action == null) return;
        // "Copy for Discord" keeps the toast to show its progress and result; other actions close it first.
        if (!_primaryKeepsToast) OnDismiss(sender, e);
        try { await action(); }
        catch (Exception error) { FlickLog.Write("Toast", "Toast action failed: " + FlickLog.Describe(error)); }
    }

    private void OnToastSecondary(object? sender, EventArgs e)
    {
        var action = _secondaryAction;
        _secondaryAction = null;
        OnDismiss(sender, e);
        try { action?.Invoke(); }
        catch (Exception error) { FlickLog.Write("Toast", "Toast action failed: " + FlickLog.Describe(error)); }
    }

    private void OnDismiss(object? sender, EventArgs e)
    {
        _dismissTimer?.Stop();
        if (_window is null || _copyInProgress) return;
        var window = _window;
        int generation = _generation;
        if (!FlickVisualPreferences.ShouldAnimate || window.IsAcrylicWindow)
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

    public const string CustomChimeBannerKey = "custom-chime-failed";
    public event Action<string>? CustomChimeLoadFailed;

    private enum ToneKind { Chime, Quiet, Failure, Tick }

    private void PlayGenerated(ToneKind kind) => PlaySound(() => CreateToneWave(kind), isCustom: false);

    private void PlayChime(string tone, string customPath)
    {
        bool isCustom = tone == "Custom";
        PlaySound(() =>
        {
            if (isCustom)
                return new MemoryStream(NotificationSoundFile.Read(customPath));
            return CreateToneWave(tone == "Quiet" ? ToneKind.Quiet : ToneKind.Chime);
        }, isCustom);
    }

    private void ReportCustomChimeFailure(Exception error, bool defaultPlayed, Exception? defaultError = null)
    {
        string warning = defaultPlayed
            ? "Custom save sound couldn't be played; used the default chime instead."
            : "Custom save sound couldn't be played, and the default chime also failed.";
        string logDetail = defaultPlayed
            ? "Custom chime WAV failed; fell back to default chime: " + FlickLog.Describe(error)
            : "Custom chime WAV failed (" + FlickLog.Describe(error) + ") and default chime fallback failed: " +
              (defaultError != null ? FlickLog.Describe(defaultError) : "playback cancelled or unavailable");
        FlickLog.Write("Notifications", logDetail);
        _silenceBanners?.Post(CustomChimeBannerKey, BannerKind.Warning, warning, "", null);
        try { CustomChimeLoadFailed?.Invoke(warning); }
        catch { }
    }

    private async Task<bool> PlayWaveAsync(MemoryStream wave, int epoch, Action? onPlayed = null)
    {
        using var stop = new CancellationTokenSource();
        _ = NotificationWaveRules.TryGetDuration(wave.ToArray(), out double seconds);
        using (wave)
        using (var player = new SoundPlayer(wave))
        {
            player.Load();
            lock (_soundGate)
            {
                if (_disposed || epoch != _soundEpoch) return false;
                _chime = player;
                _soundStop = stop;
                player.Play(); // Start atomically with the disabled/disposed check.
            }
            onPlayed?.Invoke();
            await Task.Delay(TimeSpan.FromSeconds(seconds + .05), stop.Token);
            lock (_soundGate) if (ReferenceEquals(_chime, player)) _chime = null;
        }
        return true;
    }

    private void PlaySound(Func<MemoryStream> createWave, bool isCustom)
    {
        // Coalesce bursts; IO, validation and decoding never run on the save/UI path.
        if (Interlocked.CompareExchange(ref _soundBusy, 1, 0) != 0) return;
        int epoch;
        lock (_soundGate) epoch = _soundEpoch;
        _ = Task.Run(async () =>
        {
            try
            {
                using MemoryStream wave = createWave();
                await PlayWaveAsync(wave, epoch, () => _silenceBanners?.Remove(CustomChimeBannerKey));
            }
            catch (OperationCanceledException) { }
            catch (Exception error)
            {
                if (isCustom)
                {
                    bool defaultPlayed = false;
                    Exception? defaultError = null;
                    bool cancelled = false;
                    try
                    {
                        using var fallback = CreateToneWave(ToneKind.Chime);
                        bool playedFallback = await PlayWaveAsync(fallback, epoch, () => defaultPlayed = true);
                        if (!playedFallback && !defaultPlayed)
                        {
                            lock (_soundGate) cancelled = _disposed || epoch != _soundEpoch;
                        }
                    }
                    catch (OperationCanceledException)
                    {
                        lock (_soundGate) cancelled = _disposed || epoch != _soundEpoch;
                    }
                    catch (Exception fallbackError) { defaultError = fallbackError; }
                    if (!cancelled || defaultPlayed)
                        ReportCustomChimeFailure(error, defaultPlayed, defaultError);
                }
                else
                {
                    // Confirmation audio never invalidates a saved clip, but log failures visibly.
                    FlickLog.Write("Notifications", "Notification sound failed: " + FlickLog.Describe(error));
                }
            }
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
