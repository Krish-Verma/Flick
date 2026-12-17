using System;
using System.Windows;
using LocalClip.Core.Rules;

namespace LocalClip.App.Views.Settings;

/// <summary>
/// Settings → Features: the module hub. Clipping is always on; Sound &amp; Bluetooth and Gaming
/// mode are toggles, both off by default. A module
/// that is off loads nothing: the shell creates and disposes it from these settings.
/// </summary>
public partial class FeaturesPage : SettingsPage
{
    public FeaturesPage() => InitializeComponent();

    public override string PageKey => SettingsPageDefaults.Features;

    protected override string RestoreDefaultsMessage =>
        "Restore the default features? Sound & Bluetooth and Gaming mode turn off. Your clips aren't affected.";

    /// <summary>Open the Sound page (the section list's Sound entry appears while the module is on).</summary>
    public event Action? SoundPageRequested;

    protected override void Populate()
    {
        ChkSoundModule.IsChecked = S.SoundModuleEnabled;
        ChkGamingMode.IsChecked = S.GamingModeEnabled;
        bool active = Context.IsGamingModeActive();
        RowGamingStatus.Help = GamingModeTracker.Status(S.GamingModeEnabled, active);
        TxtGamingState.Text = !S.GamingModeEnabled ? "Off" : active ? "Active" : "Waiting";
        RowSoundStatus.Help = S.SoundModuleEnabled
            ? "On. Left-click Flick's tray icon for the quick panel."
            : "Off. Nothing is loaded and no devices are watched.";
        BtnOpenSound.Visibility = S.SoundModuleEnabled ? Visibility.Visible : Visibility.Collapsed;
        TxtSoundState.Visibility = S.SoundModuleEnabled ? Visibility.Collapsed : Visibility.Visible;
        RowSoundModule.Error = "";
        RowGamingMode.Error = "";
    }

    private void SoundModule_Changed(object sender, RoutedEventArgs e)
    {
        bool on = ChkSoundModule.IsChecked == true;
        if (Apply(settings => settings.SoundModuleEnabled = on, RowSoundModule)) Reload();
    }

    private void GamingMode_Changed(object sender, RoutedEventArgs e)
    {
        bool on = ChkGamingMode.IsChecked == true;
        if (Apply(settings => settings.GamingModeEnabled = on, RowGamingMode)) Reload();
    }

    private void OpenSound_Click(object sender, RoutedEventArgs e) => SoundPageRequested?.Invoke();
}
