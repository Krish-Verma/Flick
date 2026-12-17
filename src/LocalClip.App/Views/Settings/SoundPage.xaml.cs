using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using LocalClip.App.Services.Sound;
using LocalClip.App.Views.Components;
using LocalClip.Core.Rules;
using LocalClip.Core.Sound;

namespace LocalClip.App.Views.Settings;

/// <summary>
/// Settings → Sound (Sound &amp; Bluetooth module). Output and microphone with volume and mute,
/// paired Bluetooth headphones with Connect/Disconnect and AirPods battery, device priority,
/// per-app volume and the tray quick panel. While the page is shown it is a viewer of the
/// module (live devices, apps and battery); hidden, it holds nothing. With the module off it
/// only explains how to turn it on.
/// </summary>
public partial class SoundPage : SettingsPage
{
    public const string ViewerKey = "settings";
    private SoundModule? _module;
    private bool _presenting;
    private readonly LatestValueSender _outputVolume;
    private readonly LatestValueSender _inputVolume;
    private readonly Dictionary<int, LatestValueSender> _appVolume = new();

    public SoundPage()
    {
        InitializeComponent();
        _outputVolume = new LatestValueSender(value => _module?.SetVolumeAsync(SoundFlow.Output, value) ?? System.Threading.Tasks.Task.CompletedTask);
        _inputVolume = new LatestValueSender(value => _module?.SetVolumeAsync(SoundFlow.Input, value) ?? System.Threading.Tasks.Task.CompletedTask);
    }

    public override string PageKey => SettingsPageDefaults.Sound;

    /// <summary>"Open Features" while the module is off.</summary>
    public event Action? FeaturesPageRequested;

    protected override string RestoreDefaultsMessage =>
        "Restore the default sound options? Your device ranking and Windows sound settings aren't changed.";

    protected override void Populate()
    {
        var module = Context.SoundModule();
        bool on = S.SoundModuleEnabled && module != null;
        ShowSections(on);
        ChkAirPodsBattery.IsChecked = S.ShowAirPodsBattery;
        ChkKeepStereo.IsChecked = S.KeepBluetoothStereo;
        ChkAutoSwitch.IsChecked = S.AutoSwitchToPreferredDevices;
        ChkQuickPanel.IsChecked = S.SoundQuickPanelFromTray;
        foreach (var row in new[] { RowOutput, RowInput, RowOutputVolume, RowInputVolume, RowAirPodsBattery, RowKeepStereo,
                     RowAutoSwitch, RowAddPriority, RowQuickPanel, RowWindowsSound })
            row.Error = "";
        Present(module?.Snapshot ?? SoundSnapshot.Empty);
    }

    /// <summary>
    /// Off: only the "Turned off" group. On: every other group. The title, lede and Restore
    /// defaults always show; headings stay direct children of the page (the page hierarchy).
    /// </summary>
    private void ShowSections(bool on)
    {
        for (int i = 2; i < PageRoot.Children.Count; i++)
        {
            var child = PageRoot.Children[i];
            if (ReferenceEquals(child, BtnRestoreDefaults))
            {
                child.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
                continue;
            }
            bool offPart = ReferenceEquals(child, OffHeading) || ReferenceEquals(child, OffCard);
            child.Visibility = offPart != on ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    /// <summary>True while the page shows the module's controls (not the "Turned off" group).</summary>
    public bool ShowsModule => OffCard.Visibility != Visibility.Visible;

    protected override void OnShown() => Attach();
    protected override void OnHidden() => Detach();

    /// <summary>The module started or stopped (Features toggle): follow it.</summary>
    public void OnModuleChanged()
    {
        if (!IsShown) { Reload(); return; }
        Detach();
        Reload();
        Attach();
    }

    private void Attach()
    {
        var module = Context.SoundModule();
        if (module == null || !S.SoundModuleEnabled || ReferenceEquals(module, _module)) return;
        _module = module;
        module.Changed += OnModuleSnapshot;
        module.AddViewer(ViewerKey);
        Present(module.Snapshot);
    }

    private void Detach()
    {
        if (_module == null) return;
        _module.Changed -= OnModuleSnapshot;
        _module.RemoveViewer(ViewerKey);
        _module = null;
        _appVolume.Clear();
    }

    private void OnModuleSnapshot()
    {
        if (_module != null && IsShown) Present(_module.Snapshot);
    }

    // ---------------------------------------------------------------- presentation

    private void Present(SoundSnapshot snapshot)
    {
        _presenting = true;
        try
        {
            PresentDevice(CmbOutput, snapshot.Outputs, snapshot.DefaultOutput, RowOutput, "No output devices found.");
            PresentDevice(CmbInput, snapshot.Inputs, snapshot.DefaultInput, RowInput, "No microphones found.");
            PresentLevel(snapshot.Output, SldOutputVolume, RowOutputVolume, BtnOutputMute, IcoOutputMute,
                "Flick.Icon.Geometry.Speaker", "Output");
            PresentLevel(snapshot.Input, SldInputVolume, RowInputVolume, BtnInputMute, IcoInputMute,
                "Flick.Icon.Geometry.Mic", "Microphone");
            PresentBluetooth(snapshot);
            PresentPriority(snapshot);
            PresentApps(snapshot);
        }
        finally { _presenting = false; }
    }

    private static void PresentDevice(ComboBox box, IReadOnlyList<SoundEndpoint> devices, SoundEndpoint? current, SettingRow row, string empty)
    {
        if (!SameIds(box.ItemsSource as IReadOnlyList<SoundEndpoint>, devices)) box.ItemsSource = devices;
        else box.ItemsSource = devices; // Names or default flags may have changed.
        box.SelectedItem = current == null ? null : devices.FirstOrDefault(device => device.Id == current.Id);
        box.IsEnabled = devices.Count > 0;
        if (devices.Count == 0) row.Error = empty;
        else if (row.Error == empty) row.Error = "";
    }

    private static bool SameIds(IReadOnlyList<SoundEndpoint>? left, IReadOnlyList<SoundEndpoint> right) =>
        left != null && left.Select(item => item.Id).SequenceEqual(right.Select(item => item.Id));

    private void PresentLevel(EndpointLevel? level, Slider slider, SettingRow row, Button mute, ContentControl icon,
        string iconKey, string noun)
    {
        bool known = level != null;
        slider.IsEnabled = known;
        mute.IsEnabled = known;
        if (level is not { } value)
        {
            row.Help = "No default " + noun.ToLowerInvariant() + ".";
            return;
        }
        if (!(noun == "Output" ? _outputVolume : _inputVolume).IsSending)
            slider.Value = SoundDeviceModel.Percent(value.Volume);
        icon.Content = FindResource(value.Muted ? "Flick.Icon.Geometry.Mute" : iconKey);
        AutomationPropertiesHelper.SetName(mute, value.Muted ? "Unmute " + noun.ToLowerInvariant() : "Mute " + noun.ToLowerInvariant());
        row.Help = value.Muted ? "Muted" : SoundDeviceModel.Percent(value.Volume) + "%";
    }

    private void PresentBluetooth(SoundSnapshot snapshot)
    {
        RemoveDynamic(BluetoothCard);
        int index = 0;
        var owner = snapshot.BatteryOwner;
        if (snapshot.Bluetooth.Count == 0)
        {
            var empty = DynamicRow("No Bluetooth headphones paired", "Pair them once in Windows Settings, then connect here.");
            var pair = new Button { Content = "Pair a device…" };
            pair.Click += PairDevice_Click;
            empty.Content = pair;
            BluetoothCard.Children.Insert(index, empty);
            return;
        }
        foreach (var device in snapshot.Bluetooth)
        {
            string help = device.IsConnected ? "Connected" : "Paired, not connected";
            if (owner != null && owner.ContainerId == device.ContainerId && snapshot.Battery is { } battery)
                help += " · " + AirPodsAdvertisement.Describe(battery);
            bool busy = _module?.IsConnecting(device.ContainerId) == true;
            var row = DynamicRow(device.Name, busy ? (device.IsConnected ? "Disconnecting…" : "Connecting…") : help);
            var button = new Button
            {
                Content = device.IsConnected ? "Disconnect" : "Connect",
                Tag = device,
                IsEnabled = !busy,
            };
            // Only set a style when one is wanted: a local Style of null hides the theme's
            // implicit Button style and draws the unstyled system button.
            if (device.IsConnected) button.Style = (Style)FindResource("Flick.Button.Subtle");
            AutomationPropertiesHelper.SetName(button, (device.IsConnected ? "Disconnect " : "Connect ") + device.Name);
            button.Click += Connection_Click;
            row.Content = button;
            BluetoothCard.Children.Insert(index++, row);
        }
        if (snapshot.Battery is { } nearby && owner == null)
            BluetoothCard.Children.Insert(index, DynamicRow(nearby.Model + " nearby", AirPodsAdvertisement.Describe(nearby)));
    }

    private void PresentPriority(SoundSnapshot snapshot)
    {
        RemoveDynamic(PriorityCard);
        var ranked = SoundPriority.Clean(S.PreferredSoundDevices);
        int index = PriorityCard.Children.IndexOf(RowAutoSwitch) + 1;
        foreach (var flow in new[] { SoundFlow.Output, SoundFlow.Input })
        {
            var ofFlow = ranked.Where(device => device.Flow == flow).ToList();
            for (int i = 0; i < ofFlow.Count; i++)
            {
                var device = ofFlow[i];
                bool connected = snapshot.Endpoints.Any(endpoint => endpoint.Id == device.Id && endpoint.IsActive);
                string role = flow == SoundFlow.Output ? "Output" : "Microphone";
                var row = DynamicRow(device.Name, $"{role} · {Ordinal(i + 1)} choice" + (connected ? "" : " · not connected"));
                var buttons = new StackPanel { Orientation = Orientation.Horizontal };
                buttons.Children.Add(IconButton("Flick.Icon.Geometry.ArrowUp", "Move " + device.Name + " up", device.Id, -1, i > 0));
                buttons.Children.Add(IconButton("Flick.Icon.Geometry.ArrowDown", "Move " + device.Name + " down", device.Id, 1, i < ofFlow.Count - 1));
                buttons.Children.Add(IconButton("Flick.Icon.Geometry.Close", "Remove " + device.Name, device.Id, 0, true));
                row.Content = buttons;
                PriorityCard.Children.Insert(index++, row);
            }
        }
        var candidates = snapshot.Endpoints.Where(endpoint => endpoint.IsActive &&
                !ranked.Any(device => string.Equals(device.Id, endpoint.Id, StringComparison.OrdinalIgnoreCase)))
            .OrderBy(endpoint => endpoint.Flow).ThenBy(endpoint => endpoint.Name, StringComparer.CurrentCultureIgnoreCase)
            .Select(endpoint => new PriorityCandidate(endpoint, (endpoint.Flow == SoundFlow.Output ? "Output · " : "Mic · ") + endpoint.Name))
            .ToList();
        CmbAddPriority.ItemsSource = candidates;
        CmbAddPriority.DisplayMemberPath = nameof(PriorityCandidate.Name);
        CmbAddPriority.SelectedIndex = candidates.Count > 0 ? 0 : -1;
        CmbAddPriority.IsEnabled = BtnAddPriority.IsEnabled = candidates.Count > 0;
        RowAddPriority.Help = ranked.Count == 0 ? "Rank the devices you prefer, top first." : "Ranked devices win in order, top first.";
    }

    private void PresentApps(SoundSnapshot snapshot)
    {
        var activeKeys = snapshot.Apps.Select(app => app.IsSystemSounds ? -1 : app.ProcessId).ToHashSet();
        foreach (int staleKey in _appVolume.Keys.Where(key => !activeKeys.Contains(key)).ToList())
            _appVolume.Remove(staleKey);

        // Same apps as on screen: update levels in place, so a slider being dragged isn't replaced.
        var rows = AppsList.Children.OfType<SettingRow>().Where(row => row.Content is StackPanel).ToList();
        if (rows.Count == snapshot.Apps.Count && rows.Count > 0 &&
            rows.Select(row => (row.Tag as AudioAppSession)?.ProcessId).SequenceEqual(snapshot.Apps.Select(app => (int?)app.ProcessId)))
        {
            for (int i = 0; i < rows.Count; i++) UpdateAppRow(rows[i], snapshot.Apps[i]);
            return;
        }
        AppsList.Children.Clear();
        if (snapshot.Apps.Count == 0)
        {
            AppsList.Children.Add(DynamicRow("No apps are playing sound", "Apps appear here while they have sound open."));
            return;
        }
        foreach (var app in snapshot.Apps)
        {
            var row = DynamicRow(app.Name, app.Muted ? "Muted" : SoundDeviceModel.Percent(app.Volume) + "%");
            row.Tag = app;
            var panel = new StackPanel { Orientation = Orientation.Horizontal };
            var mute = new Button { Style = (Style)FindResource("Flick.Button.Icon"), Margin = new Thickness(0, 0, 8, 0), Tag = app };
            mute.Content = new ContentControl
            {
                Style = (Style)FindResource("Flick.Icon"),
                Content = FindResource(app.Muted ? "Flick.Icon.Geometry.Mute" : "Flick.Icon.Geometry.Speaker")
            };
            AutomationPropertiesHelper.SetName(mute, (app.Muted ? "Unmute " : "Mute ") + app.Name);
            mute.Click += AppMute_Click;
            var slider = new Slider
            {
                Style = (Style)FindResource("Flick.Slider"), Width = 200, Minimum = 0, Maximum = 100,
                Value = SoundDeviceModel.Percent(app.Volume), VerticalAlignment = VerticalAlignment.Center,
                Tag = app, Opacity = app.Muted ? 0.55 : 1
            };
            AutomationPropertiesHelper.SetName(slider, app.Name + " volume");
            slider.ValueChanged += AppVolume_ValueChanged;
            panel.Children.Add(mute);
            panel.Children.Add(slider);
            row.Content = panel;
            AppsList.Children.Add(row);
        }
    }

    private void UpdateAppRow(SettingRow row, AudioAppSession app)
    {
        row.Tag = app;
        row.Title = app.Name;
        if (row.Content is not StackPanel { Children: [Button mute, Slider slider] }) return;
        mute.Tag = app;
        slider.Tag = app;
        slider.Opacity = app.Muted ? 0.55 : 1;
        ((ContentControl)mute.Content).Content = FindResource(app.Muted ? "Flick.Icon.Geometry.Mute" : "Flick.Icon.Geometry.Speaker");
        AutomationPropertiesHelper.SetName(mute, (app.Muted ? "Unmute " : "Mute ") + app.Name);
        bool interacting = slider.IsMouseCaptureWithin || slider.IsKeyboardFocusWithin;
        if (!interacting) slider.Value = SoundDeviceModel.Percent(app.Volume);
        if (!interacting) row.Help = app.Muted ? "Muted" : SoundDeviceModel.Percent(app.Volume) + "%";
    }

    private sealed record PriorityCandidate(SoundEndpoint Endpoint, string Name);

    private static string Ordinal(int value) => value switch { 1 => "1st", 2 => "2nd", 3 => "3rd", _ => value + "th" };

    private static SettingRow DynamicRow(string title, string help) => new() { Title = title, Help = help, Tag = DynamicTag };

    private const string DynamicTag = "sound-dynamic";

    private static void RemoveDynamic(Panel panel)
    {
        for (int i = panel.Children.Count - 1; i >= 0; i--)
            if (panel.Children[i] is FrameworkElement { Tag: DynamicTag }) panel.Children.RemoveAt(i);
    }

    private Button IconButton(string iconKey, string name, string id, int direction, bool enabled)
    {
        var button = new Button
        {
            Style = (Style)FindResource("Flick.Button.Icon"),
            Content = new ContentControl { Style = (Style)FindResource("Flick.Icon"), Content = FindResource(iconKey) },
            Tag = (id, direction),
            IsEnabled = enabled,
            Margin = new Thickness(2, 0, 0, 0),
            ToolTip = name,
        };
        AutomationPropertiesHelper.SetName(button, name);
        button.Click += Priority_Click;
        return button;
    }

    // ---------------------------------------------------------------- device and level actions

    private async void Output_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_presenting || Loading || _module == null || CmbOutput.SelectedItem is not SoundEndpoint device || device.IsDefault) return;
        var result = await _module.SetDefaultAsync(device.Id);
        RowOutput.Error = result.Succeeded ? "" : result.Message;
    }

    private async void Input_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_presenting || Loading || _module == null || CmbInput.SelectedItem is not SoundEndpoint device || device.IsDefault) return;
        var result = await _module.SetDefaultAsync(device.Id);
        RowInput.Error = result.Succeeded ? "" : result.Message;
    }

    private void OutputVolume_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_presenting || Loading || _module == null) return;
        RowOutputVolume.Help = (int)Math.Round(e.NewValue) + "%";
        _outputVolume.Post((float)(e.NewValue / 100d));
    }

    private void InputVolume_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_presenting || Loading || _module == null) return;
        RowInputVolume.Help = (int)Math.Round(e.NewValue) + "%";
        _inputVolume.Post((float)(e.NewValue / 100d));
    }

    private async void OutputMute_Click(object sender, RoutedEventArgs e)
    {
        if (_module?.Snapshot.Output is not { } level) return;
        var result = await _module.SetMuteAsync(SoundFlow.Output, !level.Muted);
        RowOutputVolume.Error = result.Succeeded ? "" : result.Message;
    }

    private async void InputMute_Click(object sender, RoutedEventArgs e)
    {
        if (_module?.Snapshot.Input is not { } level) return;
        var result = await _module.SetMuteAsync(SoundFlow.Input, !level.Muted);
        RowInputVolume.Error = result.Succeeded ? "" : result.Message;
    }

    private async void Connection_Click(object sender, RoutedEventArgs e)
    {
        if (_module == null || sender is not Button { Tag: BluetoothAudioDevice device }) return;
        // The module marks the device busy and the list re-presents; only a failure needs words here.
        var result = await _module.SetConnectionAsync(device, !device.IsConnected);
        if (!result.Succeeded) RowAirPodsBattery.Error = device.Name + ": " + result.Message;
        else if (RowAirPodsBattery.Error.StartsWith(device.Name + ":", StringComparison.Ordinal)) RowAirPodsBattery.Error = "";
    }

    private void AppVolume_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_presenting || Loading || _module == null || sender is not Slider { Tag: AudioAppSession app } slider) return;
        if (slider.Parent is StackPanel { Parent: SettingRow row }) row.Help = (int)Math.Round(e.NewValue) + "%";
        int key = app.IsSystemSounds ? -1 : app.ProcessId;
        if (!_appVolume.TryGetValue(key, out var sender2))
        {
            sender2 = new LatestValueSender(value => _module?.SetAppVolumeAsync(app, value) ?? System.Threading.Tasks.Task.CompletedTask);
            _appVolume[key] = sender2;
        }
        sender2.Post((float)(e.NewValue / 100d));
    }

    private async void AppMute_Click(object sender, RoutedEventArgs e)
    {
        if (_module == null || sender is not Button { Tag: AudioAppSession app }) return;
        await _module.SetAppMuteAsync(app, !app.Muted);
    }

    // ---------------------------------------------------------------- settings

    private void AirPodsBattery_Changed(object sender, RoutedEventArgs e)
    {
        bool on = ChkAirPodsBattery.IsChecked == true;
        Apply(settings => settings.ShowAirPodsBattery = on, RowAirPodsBattery);
    }

    private void KeepStereo_Changed(object sender, RoutedEventArgs e)
    {
        bool on = ChkKeepStereo.IsChecked == true;
        Apply(settings => settings.KeepBluetoothStereo = on, RowKeepStereo);
    }

    private void AutoSwitch_Changed(object sender, RoutedEventArgs e)
    {
        bool on = ChkAutoSwitch.IsChecked == true;
        Apply(settings => settings.AutoSwitchToPreferredDevices = on, RowAutoSwitch);
    }

    private void QuickPanel_Changed(object sender, RoutedEventArgs e)
    {
        bool on = ChkQuickPanel.IsChecked == true;
        Apply(settings => settings.SoundQuickPanelFromTray = on, RowQuickPanel);
    }

    private void AddPriority_Click(object sender, RoutedEventArgs e)
    {
        if (CmbAddPriority.SelectedItem is not PriorityCandidate candidate) return;
        var next = SoundPriority.Add(S.PreferredSoundDevices, candidate.Endpoint);
        if (Apply(settings => settings.PreferredSoundDevices = next, RowAddPriority))
            PresentPriority(_module?.Snapshot ?? SoundSnapshot.Empty);
    }

    private void Priority_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: ValueTuple<string, int> tag }) return;
        var (id, direction) = tag;
        var next = direction == 0 ? SoundPriority.Remove(S.PreferredSoundDevices, id) : SoundPriority.Move(S.PreferredSoundDevices, id, direction);
        if (Apply(settings => settings.PreferredSoundDevices = next, RowAddPriority))
            PresentPriority(_module?.Snapshot ?? SoundSnapshot.Empty);
    }

    public override void OnSettingsChangedElsewhere()
    {
        base.OnSettingsChangedElsewhere();
        if (IsShown && _module == null) Attach();
    }

    private void OpenFeatures_Click(object sender, RoutedEventArgs e) => FeaturesPageRequested?.Invoke();
    private void PairDevice_Click(object sender, RoutedEventArgs e) => Context.OpenWindowsSettings("ms-settings:bluetooth");
    private void WindowsSound_Click(object sender, RoutedEventArgs e) => Context.OpenWindowsSettings("ms-settings:sound");
}
