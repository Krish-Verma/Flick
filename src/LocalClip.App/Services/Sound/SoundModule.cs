using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Threading;
using LocalClip.Core.Sound;

namespace LocalClip.App.Services.Sound;

/// <summary>What the Sound page and quick panel show, taken in one pass off the UI thread.</summary>
public sealed record SoundSnapshot(
    IReadOnlyList<SoundEndpoint> Endpoints,
    IReadOnlyList<BluetoothAudioDevice> Bluetooth,
    EndpointLevel? Output,
    EndpointLevel? Input,
    IReadOnlyList<AudioAppSession> Apps,
    AirPodsBattery? Battery)
{
    public static SoundSnapshot Empty { get; } = new([], [], null, null, [], null);
    public IReadOnlyList<SoundEndpoint> Outputs => SoundDeviceModel.ActiveOf(Endpoints, SoundFlow.Output);
    public IReadOnlyList<SoundEndpoint> Inputs => SoundDeviceModel.ActiveOf(Endpoints, SoundFlow.Input);
    public SoundEndpoint? DefaultOutput => Outputs.FirstOrDefault(endpoint => endpoint.IsDefault);
    public SoundEndpoint? DefaultInput => Inputs.FirstOrDefault(endpoint => endpoint.IsDefault);

    /// <summary>The paired device the AirPods battery belongs to: a connected Apple/Beats name first.</summary>
    public BluetoothAudioDevice? BatteryOwner => Battery == null ? null :
        Bluetooth.Where(device => AirPodsAdvertisement.IsApplePairedName(device.Name))
            .OrderByDescending(device => device.IsConnected).FirstOrDefault();
}

/// <summary>
/// Settings → Features → Sound &amp; Bluetooth. Exists only while the module is on: the shell
/// creates it when the toggle turns on and disposes it when it turns off, so an off module
/// holds no COM objects, no device subscription and no Bluetooth listener.
/// <para>Costs while idle: one Windows device-change subscription (event-driven, no polling).
/// The AirPods listener runs only while a viewer is open, or for a minute after a Bluetooth
/// headset connects, and never in Gaming mode unless a viewer is open.</para>
/// </summary>
public sealed class SoundModule : IDisposable
{
    /// <summary>How long the battery listener stays on after a Bluetooth headset connects.</summary>
    public static readonly TimeSpan BatteryAfterConnect = TimeSpan.FromSeconds(60);

    private readonly Dispatcher _dispatcher;
    private readonly Func<LocalClip.Core.Models.AppSettings> _settings;
    private readonly SemaphoreSlim _audio = new(1, 1);
    private readonly HashSet<string> _viewers = new(StringComparer.Ordinal);
    private readonly DispatcherTimer _refreshDebounce;
    private readonly DispatcherTimer _batteryWindow;
    private CoreAudio.Watcher? _watcher;
    private AirPodsBatteryWatcher? _battery;
    private bool _batteryEnabled;
    // Devices with a connect or disconnect in flight: their buttons stay busy until Windows
    // reports the new state (or the wait runs out), so a second request can't pile on.
    private readonly Dictionary<string, bool> _connecting = new(StringComparer.OrdinalIgnoreCase);
    public static readonly TimeSpan ConnectWait = TimeSpan.FromSeconds(12);
    private bool _gaming;
    private bool _disposed;
    private readonly bool _fixture;
    private int _refreshGeneration;

    public SoundModule(Dispatcher dispatcher, Func<LocalClip.Core.Models.AppSettings> settings)
        : this(dispatcher, settings, fixture: null) { }

    /// <summary>
    /// A module that shows <paramref name="snapshot"/> and never touches Windows audio or Bluetooth:
    /// no device subscription, no battery listener, actions succeed without effect. For the render
    /// harness and tests only.
    /// </summary>
    public static SoundModule CreateFixture(Dispatcher dispatcher, Func<LocalClip.Core.Models.AppSettings> settings, SoundSnapshot snapshot)
        => new(dispatcher, settings, snapshot);

    private SoundModule(Dispatcher dispatcher, Func<LocalClip.Core.Models.AppSettings> settings, SoundSnapshot? fixture)
    {
        _dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        _batteryEnabled = settings().ShowAirPodsBattery;
        _refreshDebounce = new DispatcherTimer(DispatcherPriority.Background, dispatcher) { Interval = TimeSpan.FromMilliseconds(350) };
        _refreshDebounce.Tick += (_, _) => { _refreshDebounce.Stop(); _ = RefreshAsync(); };
        _batteryWindow = new DispatcherTimer(DispatcherPriority.Background, dispatcher) { Interval = BatteryAfterConnect };
        _batteryWindow.Tick += (_, _) => { _batteryWindow.Stop(); UpdateBatteryListener(); };
        if (fixture != null)
        {
            _fixture = true;
            Snapshot = fixture;
            return;
        }
        // Subscribing touches COM: off the UI thread, and never blocking startup.
        _ = Task.Run(() =>
        {
            var watcher = new CoreAudio.Watcher();
            watcher.Changed += OnDevicesChanged;
            Volatile.Write(ref _watcher, watcher);
            // Dispose may have run meanwhile: whoever takes the watcher out releases it.
            if (Volatile.Read(ref _disposed) && Interlocked.Exchange(ref _watcher, null) is { } late) late.Dispose();
        });
    }

    /// <summary>The latest snapshot (empty until the first refresh).</summary>
    public SoundSnapshot Snapshot { get; private set; } = SoundSnapshot.Empty;

    /// <summary>The snapshot changed (UI thread).</summary>
    public event Action? Changed;

    /// <summary>A short note for the user after an action ("Connecting…", "Microphone muted").</summary>
    public event Action<string>? Notice;

    public bool HasViewers => _viewers.Count > 0;

    /// <summary>True while a connect or disconnect for this device is in flight.</summary>
    public bool IsConnecting(string containerId) => _connecting.ContainsKey(containerId);

    // ---------------------------------------------------------------- viewers and gaming

    /// <summary>A surface opened (the quick panel, the Sound page): refresh now and listen for battery.</summary>
    public void AddViewer(string key)
    {
        if (_disposed || !_viewers.Add(key)) return;
        UpdateBatteryListener();
        _ = RefreshAsync();
    }

    public void RemoveViewer(string key)
    {
        if (!_viewers.Remove(key)) return;
        UpdateBatteryListener();
    }

    /// <summary>Gaming mode: the battery listener stops unless the user has a viewer open.</summary>
    public void SetGaming(bool gaming)
    {
        if (_gaming == gaming) return;
        _gaming = gaming;
        UpdateBatteryListener();
    }

    public void SetBatteryEnabled(bool enabled)
    {
        if (_batteryEnabled == enabled) return;
        _batteryEnabled = enabled;
        UpdateBatteryListener();
        if (!enabled) { Snapshot = Snapshot with { Battery = null }; Changed?.Invoke(); }
    }

    private void UpdateBatteryListener()
    {
        if (_disposed || _fixture) return;
        bool want = _batteryEnabled && (HasViewers || (!_gaming && _batteryWindow.IsEnabled));
        if (want)
        {
            _battery ??= CreateBatteryWatcher();
            if (!_battery.IsRunning) _battery.Start();
        }
        else _battery?.Stop();
    }

    private AirPodsBatteryWatcher CreateBatteryWatcher()
    {
        var watcher = new AirPodsBatteryWatcher();
        watcher.Changed += () => _dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
        {
            if (_disposed) return;
            Snapshot = Snapshot with { Battery = _battery?.Latest };
            Changed?.Invoke();
        }));
        return watcher;
    }

    private void OnDevicesChanged()
    {
        // A Windows thread: queue a debounced refresh (a headset connecting fires several events).
        if (_disposed) return;
        _dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
        {
            if (_disposed) return;
            _refreshDebounce.Stop();
            _refreshDebounce.Start();
        }));
    }

    // ---------------------------------------------------------------- refresh

    /// <summary>Reads devices, levels, apps and battery off the UI thread; raises <see cref="Changed"/>.</summary>
    public async Task RefreshAsync()
    {
        if (_disposed || _fixture) return;
        int generation = Interlocked.Increment(ref _refreshGeneration);
        bool includeApps = HasViewers;
        SoundSnapshot next;
        await _audio.WaitAsync().ConfigureAwait(false);
        try
        {
            next = await Task.Run(() =>
            {
                var endpoints = CoreAudio.ListEndpoints();
                return new SoundSnapshot(endpoints, SoundDeviceModel.GroupBluetooth(endpoints),
                    CoreAudio.GetLevel(SoundFlow.Output), CoreAudio.GetLevel(SoundFlow.Input),
                    includeApps ? CoreAudio.ListSessions() : Array.Empty<AudioAppSession>(), null);
            }).ConfigureAwait(false);
        }
        catch (Exception error)
        {
            FlickLog.Write("Sound", "Couldn't read sound devices: " + error.Message);
            return;
        }
        finally { _audio.Release(); }
        await UiThread.On(_dispatcher);
        if (_disposed || generation != _refreshGeneration) return;
        var before = Snapshot;
        Snapshot = next with { Battery = _battery?.Latest };
        foreach (var device in next.Bluetooth)
            if (_connecting.TryGetValue(device.ContainerId, out bool target) && device.IsConnected == target)
                _connecting.Remove(device.ContainerId);
        // A Bluetooth headset just connected: listen for its battery for a minute.
        bool connected = next.Bluetooth.Any(device => device.IsConnected &&
            !before.Bluetooth.Any(old => old.ContainerId == device.ContainerId && old.IsConnected));
        if (connected && before.Endpoints.Count > 0 && _batteryEnabled)
        {
            _batteryWindow.Stop();
            _batteryWindow.Start();
            UpdateBatteryListener();
        }
        Changed?.Invoke();
        await ApplyAutomaticChoicesAsync(before, next);
    }

    /// <summary>
    /// Device priority and "Keep Bluetooth headphones in stereo", after Windows reported a change.
    /// Priority acts only when something connected or disconnected, so a hand-picked device holds.
    /// </summary>
    private async Task ApplyAutomaticChoicesAsync(SoundSnapshot before, SoundSnapshot next)
    {
        if (_disposed) return;
        var settings = _settings();
        bool first = before.Endpoints.Count == 0;
        bool connectionsChanged = !first && SoundPriority.ActiveSetChanged(before.Endpoints, next.Endpoints);
        bool outputMoved = first || before.DefaultOutput?.Id != next.DefaultOutput?.Id;
        string? notice = null;
        if (settings.AutoSwitchToPreferredDevices && connectionsChanged)
        {
            foreach (var flow in new[] { SoundFlow.Output, SoundFlow.Input })
            {
                if (SoundPriority.PreferredDefault(settings.PreferredSoundDevices, flow, next.Endpoints) is not { } preferred) continue;
                var result = await RunAsync(() => CoreAudio.SetDefault(preferred.Id), refresh: false);
                if (result.Succeeded) { notice ??= (flow == SoundFlow.Output ? "Output: " : "Microphone: ") + preferred.Name; outputMoved |= flow == SoundFlow.Output; }
            }
        }
        if (settings.KeepBluetoothStereo && (connectionsChanged || outputMoved))
        {
            var endpoints = outputMoved && !first ? await RunValueAsync(CoreAudio.ListEndpoints) ?? next.Endpoints : next.Endpoints;
            if (SoundPriority.StereoMicrophone(endpoints, settings.PreferredSoundDevices) is { } microphone)
            {
                var result = await RunAsync(() => CoreAudio.SetDefault(microphone.Id), refresh: false);
                if (result.Succeeded) notice ??= "Headphones stay in stereo: apps use " + microphone.Name;
            }
        }
        if (notice != null) Notice?.Invoke(notice);
    }

    // ---------------------------------------------------------------- actions

    public Task<SoundResult> SetDefaultAsync(string endpointId) =>
        RunAsync(() => CoreAudio.SetDefault(endpointId), refresh: true);

    public Task<SoundResult> SetVolumeAsync(SoundFlow flow, float level) =>
        RunAsync(() => CoreAudio.SetVolume(flow, level), refresh: false);

    public Task<SoundResult> SetMuteAsync(SoundFlow flow, bool muted) =>
        RunAsync(() => CoreAudio.SetMute(flow, muted), refresh: true);

    public Task<SoundResult> SetAppVolumeAsync(AudioAppSession app, float level) =>
        RunAsync(() => CoreAudio.SetSession(app.ProcessId, app.IsSystemSounds, level, null), refresh: false);

    public Task<SoundResult> SetAppMuteAsync(AudioAppSession app, bool muted) =>
        RunAsync(() => CoreAudio.SetSession(app.ProcessId, app.IsSystemSounds, null, muted), refresh: true);

    public async Task<SoundResult> SetConnectionAsync(BluetoothAudioDevice device, bool connect)
    {
        if (_connecting.ContainsKey(device.ContainerId)) return SoundResult.Ok(connect ? "Connecting…" : "Disconnecting…");
        _connecting[device.ContainerId] = connect;
        Changed?.Invoke();
        var result = await RunAsync(() => CoreAudio.SetBluetoothConnection(device.EndpointIds, connect), refresh: false);
        if (!result.Succeeded) _connecting.Remove(device.ContainerId);
        else _ = ExpireConnectingAsync(device.ContainerId);
        Changed?.Invoke();
        if (result.Succeeded && connect && _batteryEnabled && AirPodsAdvertisement.IsApplePairedName(device.Name))
        {
            _batteryWindow.Stop();
            _batteryWindow.Start();
            UpdateBatteryListener();
        }
        // The device-change subscription refreshes when Windows finishes connecting.
        return result;
    }

    private async Task ExpireConnectingAsync(string containerId)
    {
        await Task.Delay(ConnectWait);
        await UiThread.On(_dispatcher);
        if (_disposed || !_connecting.Remove(containerId)) return;
        Changed?.Invoke(); // Windows never reported the change: the button is usable again.
        _ = RefreshAsync();
    }

    /// <summary>The "Mute microphone" shortcut: every active mic, so no app keeps hearing you.</summary>
    public async Task ToggleMicrophoneMuteAsync()
    {
        bool? muted = await RunValueAsync(CoreAudio.ToggleMicrophoneMute);
        Notice?.Invoke(muted switch
        {
            true => "Microphone muted",
            false => "Microphone on",
            null => "No microphone to mute"
        });
        _ = RefreshAsync();
    }

    /// <summary>The "Switch output device" shortcut: the next active output, by name.</summary>
    public async Task SwitchOutputAsync()
    {
        var endpoints = await RunValueAsync(CoreAudio.ListEndpoints);
        if (SoundDeviceModel.NextOutput(endpoints ?? []) is not { } next)
        {
            Notice?.Invoke("Only one output device");
            return;
        }
        var result = await SetDefaultAsync(next.Id);
        Notice?.Invoke(result.Succeeded ? "Output: " + next.Name : result.Message);
    }

    private async Task<SoundResult> RunAsync(Func<SoundResult> action, bool refresh)
    {
        if (_disposed) return SoundResult.Fail("Sound is off.");
        if (_fixture) return SoundResult.Ok();
        SoundResult result;
        await _audio.WaitAsync().ConfigureAwait(false);
        try { result = await Task.Run(action).ConfigureAwait(false); }
        catch (Exception error)
        {
            FlickLog.Write("Sound", "A sound action failed: " + error.Message);
            result = SoundResult.Fail("Windows didn't accept that change.");
        }
        finally { _audio.Release(); }
        await UiThread.On(_dispatcher);
        if (refresh && !_disposed) _ = RefreshAsync();
        return result;
    }

    private async Task<T?> RunValueAsync<T>(Func<T> action)
    {
        if (_disposed || _fixture) return default;
        await _audio.WaitAsync().ConfigureAwait(false);
        try { return await Task.Run(action).ConfigureAwait(false); }
        catch (Exception error)
        {
            FlickLog.Write("Sound", "A sound action failed: " + error.Message);
            return default;
        }
        finally
        {
            _audio.Release();
            await UiThread.On(_dispatcher);
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        Volatile.Write(ref _disposed, true);
        _refreshDebounce.Stop();
        _batteryWindow.Stop();
        _viewers.Clear();
        _battery?.Dispose();
        _battery = null;
        if (Interlocked.Exchange(ref _watcher, null) is { } watcher) _ = Task.Run(watcher.Dispose); // Unsubscribing touches COM; never on the UI thread.
        Changed = null;
        Notice = null;
    }
}
