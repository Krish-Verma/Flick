using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using LocalClip.App.Views.Components;
using LocalClip.Core.Audio;
using LocalClip.Core.Models;
using LocalClip.Core.Rules;

namespace LocalClip.App.Views.Settings;

/// <summary>A Game or Voice app choice (main's AudioChoice): an exact process identity, or none.</summary>
public sealed record AudioAppChoice(AudioProcessIdentity? Identity)
{
    public string Label => Identity?.DisplayLabel ?? "None";
}

/// <summary>
/// Settings → Audio (spec 5.4, 12): "Record game audio separately" (automatic), the
/// microphone, live levels while the page is open, and main's Separated/System audio
/// controls under Advanced. Device discovery is read-only and runs off the UI thread.
/// </summary>
public partial class AudioPage : SettingsPage
{
    private IReadOnlyList<AudioEndpoint> _outputs = Array.Empty<AudioEndpoint>();
    private IReadOnlyList<AudioEndpoint> _inputs = Array.Empty<AudioEndpoint>();
    private bool _devicesLoaded;
    private int _devicesEpoch;
    private int _devicesRequest;
    private List<AudioAppChoice>? _refreshedApps;
    private const double MeterWidth = 160;

    public AudioPage() => InitializeComponent();

    public override string PageKey => SettingsPageDefaults.Audio;
    public override bool HasRestartNote => true;

    /// <summary>The page wants live levels (true while shown). The shell coordinates with the pill.</summary>
    public event Action<bool>? MetersRequested;

    protected override void Populate()
    {
        ChkSeparateGameAudio.IsChecked = S.SeparateGameAudioAutomatically;
        CmbAudioMode.SelectedIndex = AudioCapturePolicy.IsSeparated(S) ? 1 : 0;
        // App choices: the last refresh (if any) plus the saved identities, so a saved app
        // that isn't running right now stays selectable instead of being silently replaced.
        var apps = new List<AudioAppChoice> { new(null) };
        if (_refreshedApps != null) apps.AddRange(_refreshedApps.Where(choice => choice.Identity != null));
        foreach (var kept in new[] { S.GameAudioSource, S.VoiceAudioSource })
            if (kept != null && !apps.Any(choice => Same(choice.Identity, kept))) apps.Add(new AudioAppChoice(kept));
        CmbGameAudio.ItemsSource = apps;
        CmbVoiceAudio.ItemsSource = apps;
        CmbGameAudio.SelectedItem = Choices(CmbGameAudio).FirstOrDefault(choice => Same(choice.Identity, S.GameAudioSource)) ?? Choices(CmbGameAudio).First();
        CmbVoiceAudio.SelectedItem = Choices(CmbVoiceAudio).FirstOrDefault(choice => Same(choice.Identity, S.VoiceAudioSource)) ?? Choices(CmbVoiceAudio).First();
        ChkMicrophone.IsChecked = S.EnableMicrophone;
        PopulateDevices(S.SystemAudioDeviceId, S.MicrophoneDeviceId);
        UpdateModeRows();
        UpdateMeterCaption();
        foreach (var row in new[] { RowAudioMode, RowGameAudio, RowVoiceAudio, RowSystemDevice, RowMicrophone, RowMicrophoneDevice, RowSeparateGameAudio })
            row.Error = "";
    }

    private static IEnumerable<AudioAppChoice> Choices(ComboBox box) => box.ItemsSource?.OfType<AudioAppChoice>() ?? [];

    private void PopulateDevices(string? outputId, string? inputId)
    {
        var outputs = AudioEndpointChoices.ForSelection(AudioEndpointFlow.Output, outputId, _outputs);
        var inputs = AudioEndpointChoices.ForSelection(AudioEndpointFlow.Input, inputId, _inputs);
        CmbSystemAudioDevice.ItemsSource = outputs;
        CmbSystemAudioDevice.SelectedItem = outputs.FirstOrDefault(c => string.Equals(c.Id, outputId, StringComparison.OrdinalIgnoreCase)) ?? outputs[0];
        CmbMicrophoneDevice.ItemsSource = inputs;
        CmbMicrophoneDevice.SelectedItem = inputs.FirstOrDefault(c => string.Equals(c.Id, inputId, StringComparison.OrdinalIgnoreCase)) ?? inputs[0];
    }

    private void UpdateModeRows()
    {
        bool separated = CmbAudioMode.SelectedIndex == 1;
        RowSystemDevice.IsEnabled = !separated;
        RowMicrophoneDevice.IsEnabled = ChkMicrophone.IsChecked == true;
    }

    protected override void OnShown()
    {
        MetersRequested?.Invoke(true);
        if (!_devicesLoaded)
        {
            _devicesLoaded = true;
            _ = RefreshDevicesAsync();
        }
    }

    protected override void OnHidden()
    {
        MetersRequested?.Invoke(false);
        _devicesEpoch++; // A pending device read no longer updates this page.
        _devicesLoaded = false;
        SetLevels(float.NegativeInfinity, float.NegativeInfinity, float.NegativeInfinity);
    }

    public override void OnCaptureStateChanged()
    {
        base.OnCaptureStateChanged();
        UpdateMeterCaption();
    }

    private void UpdateMeterCaption()
    {
        bool live = Context.CaptureStatus() is "Buffering" or "Armed";
        MetersOffNote.Visibility = live ? Visibility.Collapsed : Visibility.Visible;
        if (!live) SetLevels(float.NegativeInfinity, float.NegativeInfinity, float.NegativeInfinity);
    }

    /// <summary>Latest peaks from the helper (dBFS). Cheap: three widths, no animation.</summary>
    public void SetLevels(float gameDb, float micDb, float systemDb)
    {
        GameLevelFill.Width = ShellPresentation.MeterFill(gameDb) * MeterWidth;
        MicLevelFill.Width = (S.EnableMicrophone ? ShellPresentation.MeterFill(micDb) : 0) * MeterWidth;
        SystemLevelFill.Width = ShellPresentation.MeterFill(systemDb) * MeterWidth;
    }

    private void SeparateGameAudio_Changed(object sender, RoutedEventArgs e)
    {
        bool separate = ChkSeparateGameAudio.IsChecked == true;
        if (separate != S.SeparateGameAudioAutomatically)
            Apply(settings => settings.SeparateGameAudioAutomatically = separate, RowSeparateGameAudio);
    }

    private void AudioMode_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (Loading || CmbAudioMode.SelectedItem is not ComboBoxItem { Tag: string mode }) return;
        if (!string.Equals(mode, S.AudioMode, StringComparison.OrdinalIgnoreCase) &&
            !Apply(settings => settings.AudioMode = mode, RowAudioMode))
        {
            string error = RowAudioMode.Error;
            Reload();
            RowAudioMode.Error = error; // "Select at least one Game or Voice app…": pick an app first.
            return;
        }
        UpdateModeRows();
    }

    private void AppSource_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (Loading || sender is not ComboBox box || box.SelectedItem is not AudioAppChoice choice) return;
        bool game = ReferenceEquals(box, CmbGameAudio);
        var current = game ? S.GameAudioSource : S.VoiceAudioSource;
        if (Same(choice.Identity, current)) return;
        var row = game ? RowGameAudio : RowVoiceAudio;
        bool applied = game
            ? Apply(settings => settings.GameAudioSource = choice.Identity, row)
            : Apply(settings => settings.VoiceAudioSource = choice.Identity, row);
        if (!applied)
        {
            string error = row.Error;
            Reload();
            row.Error = error;
        }
    }

    private void SystemDevice_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (Loading || CmbSystemAudioDevice.SelectedItem is not AudioEndpointChoice output) return;
        if (string.Equals(output.Id, S.SystemAudioDeviceId, StringComparison.OrdinalIgnoreCase)) { RowSystemDevice.Error = ""; return; }
        // A remembered device may be unplugged; keeping it is fine, but a new pick must be available.
        if (!output.IsAvailable)
        {
            const string error = "Choose an available audio output.";
            Reload();
            RowSystemDevice.Error = error;
            return;
        }
        if (!Apply(settings => settings.SystemAudioDeviceId = output.Id, RowSystemDevice))
        {
            string error = RowSystemDevice.Error;
            Reload();
            RowSystemDevice.Error = error;
        }
    }

    private void MicrophoneDevice_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (Loading || CmbMicrophoneDevice.SelectedItem is not AudioEndpointChoice input) return;
        if (string.Equals(input.Id, S.MicrophoneDeviceId, StringComparison.OrdinalIgnoreCase)) { RowMicrophoneDevice.Error = ""; return; }
        if (S.EnableMicrophone && !input.IsAvailable)
        {
            const string error = "Choose an available microphone.";
            Reload();
            RowMicrophoneDevice.Error = error;
            return;
        }
        if (!Apply(settings => settings.MicrophoneDeviceId = input.Id, RowMicrophoneDevice))
        {
            string error = RowMicrophoneDevice.Error;
            Reload();
            RowMicrophoneDevice.Error = error;
        }
    }

    private void Microphone_Changed(object sender, RoutedEventArgs e)
    {
        if (Loading) return;
        SetMicrophone(ChkMicrophone.IsChecked == true);
    }

    /// <summary>
    /// Turning the microphone on needs an available device. Turning it off while replay runs
    /// asks first: the shell stops replay so the microphone is released (main's privacy rule).
    /// </summary>
    public bool SetMicrophone(bool enable)
    {
        if (enable == S.EnableMicrophone) return true;
        if (enable && CmbMicrophoneDevice.SelectedItem is AudioEndpointChoice { IsAvailable: false })
        {
            Reload();
            RowMicrophone.Error = "Choose an available microphone first.";
            return false;
        }
        if (!enable && Context.IsCaptureActive() &&
            !Context.Confirm("Turning off the microphone stops the current replay so Flick releases it. Unsaved replay footage is discarded.",
                "Turn off microphone"))
        {
            Reload();
            return false;
        }
        bool applied = Apply(settings => settings.EnableMicrophone = enable, RowMicrophone);
        UpdateModeRows();
        if (!applied) { string error = RowMicrophone.Error; Reload(); RowMicrophone.Error = error; }
        return applied;
    }

    private async void RefreshAudioDevices_Click(object sender, RoutedEventArgs e) => await RefreshDevicesAsync();

    public async Task RefreshDevicesAsync()
    {
        if (!BtnRefreshAudioDevices.IsEnabled) return;
        int request = ++_devicesRequest;
        int epoch = ++_devicesEpoch;
        BtnRefreshAudioDevices.IsEnabled = false;
        RowAudioDevices.Help = "Finding devices…";
        try
        {
            // Read-only COM enumeration off the UI thread. It never opens a microphone.
            var load = Context.LoadAudioEndpoints;
            var found = await Task.Run(() => (Outputs: load(AudioEndpointFlow.Output), Inputs: load(AudioEndpointFlow.Input)));
            if (epoch != _devicesEpoch) return;
            _outputs = found.Outputs;
            _inputs = found.Inputs;
            Reload();
            RowAudioDevices.Help = $"{_outputs.Count} {(_outputs.Count == 1 ? "output" : "outputs")} · {_inputs.Count} {(_inputs.Count == 1 ? "microphone" : "microphones")}";
        }
        catch (Exception)
        {
            if (epoch == _devicesEpoch) RowAudioDevices.Help = "Couldn't refresh devices. Your choices are kept.";
        }
        finally
        {
            if (request == _devicesRequest)
            {
                BtnRefreshAudioDevices.IsEnabled = true;
                if (epoch != _devicesEpoch) _devicesLoaded = false;
            }
        }
    }

    private async void RefreshAudioSources_Click(object sender, RoutedEventArgs e) => await RefreshAudioSourcesAsync();

    public async Task RefreshAudioSourcesAsync()
    {
        if (Context.LoadAudioSources == null || Context.IsCaptureActive())
        {
            RowAudioSources.Help = "Stop replay before refreshing apps.";
            return;
        }
        BtnRefreshAudioSources.IsEnabled = false;
        try
        {
            var targets = await Context.LoadAudioSources();
            var choices = new List<AudioAppChoice> { new(null) };
            choices.AddRange(targets.Windows.Where(window => AudioProcessIdentity.FromWindow(window).IsComplete)
                .GroupBy(window => window.Pid).Select(group => new AudioAppChoice(AudioProcessIdentity.FromWindow(group.First()))));
            _refreshedApps = choices;
            Reload();
            RowAudioSources.Help = "Apps refreshed. Choose what to record.";
        }
        catch (Exception) { RowAudioSources.Help = "Couldn't refresh apps. Stop replay and try again."; }
        finally { BtnRefreshAudioSources.IsEnabled = true; }
    }

    public static bool Same(AudioProcessIdentity? first, AudioProcessIdentity? second) => first == null ? second == null :
        second != null && first.ProcessId == second.ProcessId && first.CreationTime == second.CreationTime &&
        string.Equals(first.ExecutablePath, second.ExecutablePath, StringComparison.OrdinalIgnoreCase);

    protected override string RestoreDefaultsMessage =>
        "Restore the default audio settings? The microphone turns off and game audio is recorded separately.";

    public override bool RestoreDefaults()
    {
        if (S.EnableMicrophone && Context.IsCaptureActive() &&
            !Context.Confirm("Restoring defaults turns off the microphone and stops the current replay. Unsaved replay footage is discarded.",
                "Restore defaults"))
            return false;
        return base.RestoreDefaults();
    }
}
