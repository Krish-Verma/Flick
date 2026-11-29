using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using LocalClip.App.ViewModels;
using LocalClip.Core.Models;
using LocalClip.Core.Rules;

namespace LocalClip.App.Views.Settings;

/// <summary>Settings → Recording: replay length, quality, memory, capture source, encoder and CPU fallback.</summary>
public partial class RecordingPage : SettingsPage
{
    public RecordingPage() => InitializeComponent();

    public override string PageKey => SettingsPageDefaults.Recording;
    public override bool HasRestartNote => true;

    /// <summary>"Open" on Recording health (the shell shows its health panel).</summary>
    public event Action? RecordingHealthRequested;

    protected override void Populate()
    {
        SldReplayLength.Value = Math.Clamp(S.ReplayDurationSeconds, 15, 120);
        TxtReplayLength.Text = S.ReplayDurationSeconds.ToString();
        RowReplayLength.Error = "";
        CmbQuality.SelectedIndex = RecordingProfiles.Identify(S) switch
        {
            RecordingProfiles.Light => 0,
            RecordingProfiles.Smooth => 2,
            _ => 1
        };
        ChkSoftwareFallback.IsChecked = S.AllowSoftwareFallback;
        TxtReplayMemory.Text = SettingsPresentation.ReplayMemoryText(S);
        var vm = Context.ViewModel;
        RowCaptureSource.Visibility = vm == null ? Visibility.Collapsed : Visibility.Visible;
        if (vm != null)
        {
            CmbCaptureSource.ItemsSource = vm.Targets;
            CmbCaptureSource.SelectedItem = vm.SelectedTarget;
            CmbCaptureSource.IsEnabled = vm.CanChangeCaptureSource && !vm.IsAutomaticGameCapture;
            RowCaptureSource.Help = vm.IsAutomaticGameCapture
                ? "Game replay is using " + vm.AutomaticGameSourceText.Replace("Auto · ", "") + " right now."
                : "A display, or one window. Game replay picks the game by itself.";
            string encoder = vm.CaptureEncodingText;
            TxtEncoder.Text = string.IsNullOrWhiteSpace(encoder) ? "Auto" : encoder;
            TxtEncoder.ToolTip = TxtEncoder.Text;
        }
        else TxtEncoder.Text = "Auto";
    }

    private void ReplayLengthSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (Loading || TxtReplayLength == null) return;
        TxtReplayLength.Text = ((int)Math.Round(e.NewValue)).ToString();
        // Keyboard arrows change the value without a pointer release; apply those at once.
        if (SldReplayLength.IsKeyboardFocusWithin && Mouse.LeftButton != MouseButtonState.Pressed) CommitReplayLength();
    }

    private void ReplayLengthSlider_Commit(object sender, RoutedEventArgs e) => CommitReplayLength();

    private void ReplayLengthText_Commit(object sender, RoutedEventArgs e) => CommitReplayLengthText();

    private void NumberBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        CommitReplayLengthText();
        e.Handled = true;
    }

    private void CommitReplayLength()
    {
        if (Loading) return;
        int seconds = (int)Math.Round(SldReplayLength.Value);
        if (seconds == S.ReplayDurationSeconds) return;
        if (Apply(settings => settings.ReplayDurationSeconds = seconds, RowReplayLength))
            TxtReplayMemory.Text = SettingsPresentation.ReplayMemoryText(S);
    }

    /// <summary>A typed length: out of range shows "Choose 15–120 seconds." and nothing changes.</summary>
    public void CommitReplayLengthText()
    {
        if (Loading) return;
        string? error = SettingsPresentation.ReplayLengthError(TxtReplayLength.Text, out int seconds);
        if (error != null) { RowReplayLength.Error = error; return; }
        RowReplayLength.Error = "";
        if (seconds == S.ReplayDurationSeconds) return;
        if (Apply(settings => settings.ReplayDurationSeconds = seconds, RowReplayLength))
        {
            SldReplayLength.Value = seconds; // Its handler only mirrors the text; focus is in the box.
            TxtReplayMemory.Text = SettingsPresentation.ReplayMemoryText(S);
        }
    }

    private void Quality_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (Loading || CmbQuality.SelectedItem is not ComboBoxItem { Tag: string preset }) return;
        if (preset == RecordingProfiles.Identify(S)) return;
        if (Apply(settings => RecordingProfiles.TryApply(preset, settings), RowQuality))
            TxtReplayMemory.Text = SettingsPresentation.ReplayMemoryText(S);
    }

    private void SoftwareFallback_Changed(object sender, RoutedEventArgs e)
    {
        bool allow = ChkSoftwareFallback.IsChecked == true;
        if (allow != S.AllowSoftwareFallback) Apply(settings => settings.AllowSoftwareFallback = allow, RowSoftwareFallback);
    }

    private void CaptureSource_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        var vm = Context.ViewModel;
        if (Loading || vm == null || CmbCaptureSource.SelectedItem is not TargetItem target ||
            ReferenceEquals(target, vm.SelectedTarget)) return;
        // Main's rule: the view model confirms and commits the source before it takes effect.
        vm.SelectedTarget = target;
        if (!ReferenceEquals(vm.SelectedTarget, target)) Reload();
    }

    private async void RefreshSources_Click(object sender, RoutedEventArgs e)
    {
        var vm = Context.ViewModel;
        if (vm == null) return;
        BtnRefreshSources.IsEnabled = false;
        try { await vm.RefreshTargetsAsync(); }
        finally { BtnRefreshSources.IsEnabled = true; Reload(); }
    }

    private void OpenRecordingHealth_Click(object sender, RoutedEventArgs e) => RecordingHealthRequested?.Invoke();
}
