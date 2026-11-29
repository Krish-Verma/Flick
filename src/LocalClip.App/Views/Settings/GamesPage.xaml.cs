using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using LocalClip.App.ViewModels;
using LocalClip.Core.GameDetection;
using LocalClip.Core.Models;
using LocalClip.Core.Rules;

namespace LocalClip.App.Views.Settings;

/// <summary>One row of "Detected games": the game and its Record toggle (off ignores the game).</summary>
public sealed class DetectedGameItem
{
    public DetectedGameItem(DetectedGameRow row, bool showDivider, string? note = null)
    {
        Row = row;
        ShowDivider = showDivider;
        Note = note;
    }

    /// <summary>"Applies after this game" while the edit waits for the live session.</summary>
    public string? Note { get; }

    public DetectedGameRow Row { get; }
    public string Name => Row.Name;
    /// <summary>"r5apex.exe", plus " · has its own settings" and " · ignored" when they apply.</summary>
    public string Help => Note ?? Row.ExecutableName + (Row.HasOverride ? " · has its own settings" : "") +
        (Row.Ignored ? " · ignored" : "");
    public bool Ignored => Row.Ignored;
    /// <summary>The toggle's state: on means Flick records this game.</summary>
    public bool Recorded => !Row.Ignored;
    public bool ShowDivider { get; }
    public string RecordLabel => "Record " + Row.Name;
}

/// <summary>One approved game (main's ApprovedGameProfile) with its inline editor.</summary>
public sealed class GameProfileItem : INotifyPropertyChanged
{
    private bool _isEditing;
    private string _nameError = "", _durationError = "";

    public GameProfileItem(ApprovedGameProfile profile, bool showDivider, bool isEditing, string? note = null)
    {
        Profile = profile;
        ShowDivider = showDivider;
        _isEditing = isEditing;
        Note = note;
    }

    /// <summary>"Applies after this game" while the edit waits for the live session.</summary>
    public string? Note { get; }

    public ApprovedGameProfile Profile { get; }
    public Guid Id => Profile.Id;
    public string Name => Profile.Name;
    public string ExecutablePath => Profile.ExecutablePath;
    public bool ShowDivider { get; }
    public bool AllowMicrophone => Profile.AllowMicrophone;
    public bool Enabled => Profile.Enabled;
    public string DurationText => Profile.ReplayDurationSeconds.ToString();
    public int QualityIndex => Profile.QualityPreset switch { RecordingProfiles.Light => 0, RecordingProfiles.Smooth => 2, _ => 1 };

    /// <summary>"Smooth · 1080p 60 · 60 s · microphone on", or "Not used" when switched off.</summary>
    public string Summary => Note ?? (Profile.Enabled ? "" : "Not used · ") +
        SettingsPresentation.QualityLabel(Profile.QualityPreset) + " · " + Profile.ReplayDurationSeconds + " s · microphone " +
        (Profile.AllowMicrophone ? "on" : "off");

    public bool IsEditing
    {
        get => _isEditing;
        set { if (_isEditing == value) return; _isEditing = value; Raise(); Raise(nameof(EditLabel)); }
    }

    public string EditLabel => IsEditing ? "Done" : "Edit";
    public string EditAutomationName => (IsEditing ? "Done editing " : "Edit ") + Name;
    public string NameError { get => _nameError; set { _nameError = value; Raise(); } }
    public string DurationError { get => _durationError; set { _durationError = value; Raise(); } }

    public event PropertyChangedEventHandler? PropertyChanged;
    private void Raise([CallerMemberName] string? name = null) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

/// <summary>
/// Settings → Games (spec 12, zero-setup): the master switch, the detected games with a
/// Record toggle each (off ignores the game), per-game overrides (main's approved profiles) and "Add a game Flick
/// missed". Main's approved-only mode sits under Advanced.
/// </summary>
public partial class GamesPage : SettingsPage
{
    private readonly HashSet<Guid> _editing = new();

    public GamesPage() => InitializeComponent();

    public override string PageKey => SettingsPageDefaults.Games;

    private const string AutoStartHelp = "Recognises games from Steam, Epic, Riot, Battle.net, EA, Ubisoft and Xbox.";
    private const string ApprovedOnlyHelp = "Replay starts only for the games under Per-game settings.";

    protected override string RestoreDefaultsMessage =>
        "Turn automatic game replay off and stop ignoring games? Your per-game settings are kept.";

    protected override void Populate()
    {
        bool master = GameAutomationChoice.MasterOn(S.GameDetectionEnabled, S.AutoStartReplayForGames);
        ChkAutoStartReplay.IsChecked = master;
        ChkGameDetectionEnabled.IsChecked = GameAutomationChoice.ApprovedOnly(S.GameDetectionEnabled, S.AutoStartReplayForGames);
        RowApprovedOnly.IsEnabled = master;
        RowAutoStart.Error = "";
        RowApprovedOnly.Error = "";
        RefreshStatus();

        // Edits that touch the game recording right now wait for it to end (controller ruling).
        var session = Context.ActiveGameSession();
        var impact = session is { PreferencesDeferred: true }
            ? GameSessionRules.Impact(session.Applied, GamePreferences.From(S), session.ExecutablePath, session.ProfileId)
            : GameSessionImpact.None;
        const string waits = GameSessionRules.AppliesAfterThisGame;
        RowAutoStart.Help = impact.HasFlag(GameSessionImpact.Consent) ? waits : AutoStartHelp;
        RowApprovedOnly.Help = impact.HasFlag(GameSessionImpact.Consent) ? waits : ApprovedOnlyHelp;
        string activeExe = DetectedGames.ExecutableName(session?.ExecutablePath);
        bool IsActive(string exe) => activeExe.Length > 0 && string.Equals(exe, activeExe, StringComparison.OrdinalIgnoreCase);

        var rows = DetectedGames.Rows(S.DetectedGames, Context.LibraryGames(), S.IgnoredGameExes, S.ApprovedGameProfiles);
        DetectedGamesList.ItemsSource = rows.Select((row, index) => new DetectedGameItem(row, index > 0,
            impact.HasFlag(GameSessionImpact.ActiveIgnore) && IsActive(row.ExecutableName) ? waits : null)).ToList();
        DetectedGamesList.Visibility = rows.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        RowNoDetectedGames.Visibility = rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

        var profiles = S.ApprovedGameProfiles ?? new List<ApprovedGameProfile>();
        _editing.IntersectWith(profiles.Select(profile => profile.Id));
        GameProfilesList.ItemsSource = profiles.Select((profile, index) =>
            new GameProfileItem(profile, index > 0, _editing.Contains(profile.Id),
                impact.HasFlag(GameSessionImpact.ActiveProfile) &&
                (profile.Id == session?.ProfileId || IsActive(DetectedGames.ExecutableName(profile.ExecutablePath))) ? waits : null)).ToList();
        GameProfilesList.Visibility = profiles.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        RowNoProfiles.Visibility = profiles.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        BtnAddGame.IsEnabled = profiles.Count < GameDetectionPolicy.MaximumProfiles;
    }

    /// <summary>Shows the note only when replay won't start on its own, and says why.</summary>
    public void RefreshStatus()
    {
        var vm = Context.ViewModel;
        string? reason = GameAutomationChoice.WontStartReason(
            GameAutomationChoice.MasterOn(S.GameDetectionEnabled, S.AutoStartReplayForGames),
            S.RequiresExplicitSettingsSave,
            vm is not null && (vm.HasAutomaticReplayStartFailure || vm.IsAutomaticReplayPaused),
            vm?.GameDetectionStatus);
        TxtGameStatus.Text = reason ?? "";
        GameStatusNote.Visibility = reason is null ? Visibility.Collapsed : Visibility.Visible;
    }

    private bool HasEnabledProfiles => (S.ApprovedGameProfiles ?? new()).Any(profile => profile.Enabled);

    private void AutoStart_Changed(object sender, RoutedEventArgs e)
    {
        if (Loading) return;
        bool master = ChkAutoStartReplay.IsChecked == true;
        bool approvedOnly = master && GameAutomationChoice.ApprovedOnly(S.GameDetectionEnabled, S.AutoStartReplayForGames);
        ApplyChoice(master, approvedOnly, RowAutoStart);
    }

    private void ApprovedOnly_Changed(object sender, RoutedEventArgs e)
    {
        if (Loading) return;
        ApplyChoice(master: true, ChkGameDetectionEnabled.IsChecked == true, RowApprovedOnly);
    }

    /// <summary>Applies a master/approved-only choice. Turning zero-setup on answers the one-time offer.</summary>
    public bool ApplyChoice(bool master, bool approvedOnly, Components.SettingRow row)
    {
        var modes = GameAutomationChoice.For(master, approvedOnly, HasEnabledProfiles);
        if (modes is not { } chosen)
        {
            row.Error = "Add a game under Per-game settings first.";
            Reload();
            row.Error = "Add a game under Per-game settings first.";
            return false;
        }
        bool applied = Apply(settings =>
        {
            settings.GameDetectionEnabled = chosen.GameDetectionEnabled;
            settings.AutoStartReplayForGames = chosen.AutoStartReplayForGames;
            if (chosen.AutoStartReplayForGames) settings.ZeroSetupOfferPending = false;
        }, row);
        string error = row.Error;
        if (applied && chosen.AutoStartReplayForGames)
            Context.ViewModel?.BannerService.Remove(MainViewModel.ZeroSetupBannerKey);
        Reload();
        row.Error = error;
        return applied;
    }

    private void Record_Changed(object sender, RoutedEventArgs e)
    {
        if (Loading || sender is not CheckBox { DataContext: DetectedGameItem item } box) return;
        SetIgnored(item.Row.ExecutableName, ignore: box.IsChecked != true);
    }

    /// <summary>Ignore (or stop ignoring) a game by its executable name.</summary>
    public bool SetIgnored(string executableName, bool ignore)
    {
        if (DetectedGames.IsIgnored(executableName, S.IgnoredGameExes) == ignore) return true;
        bool applied = Apply(settings => settings.IgnoredGameExes = DetectedGames.SetIgnored(settings.IgnoredGameExes, executableName, ignore));
        Reload();
        return applied;
    }

    private void AddGame_Click(object sender, RoutedEventArgs e)
    {
        string? path = Context.PickGameExecutable();
        if (path != null) AddGame(path);
    }

    /// <summary>"Add a game Flick missed": a new enabled per-game entry, opened for editing.</summary>
    public bool AddGame(string path)
    {
        RowAddGame.Error = "";
        if (!GameDetectionPolicy.TryNormalizePath(path, out string normalized))
        {
            RowAddGame.Error = "Choose a game .exe on a local drive.";
            return false;
        }
        var profiles = S.ApprovedGameProfiles ?? new List<ApprovedGameProfile>();
        if (profiles.Count >= GameDetectionPolicy.MaximumProfiles)
        {
            RowAddGame.Error = $"Keep at most {GameDetectionPolicy.MaximumProfiles} games.";
            return false;
        }
        var existing = profiles.FirstOrDefault(profile => string.Equals(profile.ExecutablePath, normalized, StringComparison.OrdinalIgnoreCase));
        if (existing != null)
        {
            _editing.Add(existing.Id);
            Reload();
            RowAddGame.Error = "That game is already listed below.";
            return false;
        }
        var profile = new ApprovedGameProfile
        {
            Id = Guid.NewGuid(), Enabled = true, Name = GameName(normalized), ExecutablePath = normalized,
            QualityPreset = RecordingProfiles.Identify(S), ReplayDurationSeconds = S.ReplayDurationSeconds
        };
        bool autoStart = S.AutoStartReplayForGames, detection = S.GameDetectionEnabled;
        // Adding a game is the explicit consent that may turn approved-game replay on.
        var modes = GameAutomationChoice.AfterProfilesChanged(detection, autoStart, hasEnabledProfiles: true, adding: true);
        bool applied = Apply(settings =>
        {
            settings.ApprovedGameProfiles = (settings.ApprovedGameProfiles ?? new()).Append(profile).ToList();
            settings.GameDetectionEnabled = modes.GameDetectionEnabled;
        }, RowAddGame);
        if (applied) _editing.Add(profile.Id);
        string error = RowAddGame.Error;
        Reload();
        RowAddGame.Error = error;
        return applied;
    }

    /// <summary>A friendly name: the built-in map, then the exe's product name, then its file name.</summary>
    private static string GameName(string path)
    {
        string exe = Path.GetFileName(path);
        if (GameNameResolver.TryGetKnownName(exe, "", out string known)) return Trim(known);
        try
        {
            var info = FileVersionInfo.GetVersionInfo(path);
            foreach (string? candidate in new[] { info.ProductName, info.FileDescription })
                if (!string.IsNullOrWhiteSpace(candidate)) return Trim(candidate);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException) { }
        return Trim(Path.GetFileNameWithoutExtension(path));

        static string Trim(string name)
        {
            name = new string(name.Where(character => !char.IsControl(character)).ToArray()).Trim();
            return name.Length <= 120 ? name : name[..120].Trim();
        }
    }

    private void EditProfile_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: GameProfileItem item }) return;
        item.IsEditing = !item.IsEditing;
        if (item.IsEditing) _editing.Add(item.Id); else _editing.Remove(item.Id);
    }

    private void ProfileField_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || sender is not TextBox box) return;
        if (Equals(box.Tag, "name")) ProfileName_Commit(sender, e);
        else ProfileDuration_Commit(sender, e);
        e.Handled = true;
    }

    private void ProfileName_Commit(object sender, RoutedEventArgs e)
    {
        if (Loading || sender is not TextBox { DataContext: GameProfileItem item } box) return;
        string name = box.Text.Trim();
        if (name == item.Name) { item.NameError = ""; return; }
        if (name.Length == 0) { item.NameError = "Enter a game name."; return; }
        if (name.Length > 120 || name.Any(char.IsControl)) { item.NameError = "Use 1–120 visible characters for the game name."; return; }
        UpdateProfile(item, profile => profile with { Name = name }, error => item.NameError = error);
    }

    private void ProfileDuration_Commit(object sender, RoutedEventArgs e)
    {
        if (Loading || sender is not TextBox { DataContext: GameProfileItem item } box) return;
        if (!int.TryParse(box.Text.Trim(), out int seconds) || seconds is < 15 or > 120)
        {
            item.DurationError = "Choose 15–120 seconds for this game.";
            return;
        }
        if (seconds == item.Profile.ReplayDurationSeconds) { item.DurationError = ""; return; }
        UpdateProfile(item, profile => profile with { ReplayDurationSeconds = seconds }, error => item.DurationError = error);
    }

    private void ProfileQuality_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (Loading || sender is not ComboBox { DataContext: GameProfileItem item } box || box.SelectedIndex < 0) return;
        string preset = box.SelectedIndex switch { 0 => RecordingProfiles.Light, 2 => RecordingProfiles.Smooth, _ => RecordingProfiles.Balanced };
        if (preset != item.Profile.QualityPreset)
            UpdateProfile(item, profile => profile with { QualityPreset = preset }, _ => { });
    }

    private void ProfileMicrophone_Changed(object sender, RoutedEventArgs e)
    {
        if (Loading || sender is not CheckBox { DataContext: GameProfileItem item } box) return;
        bool allow = box.IsChecked == true;
        if (allow != item.Profile.AllowMicrophone)
            UpdateProfile(item, profile => profile with { AllowMicrophone = allow }, _ => { });
    }

    private void ProfileEnabled_Changed(object sender, RoutedEventArgs e)
    {
        if (Loading || sender is not CheckBox { DataContext: GameProfileItem item } box) return;
        bool enabled = box.IsChecked == true;
        if (enabled != item.Profile.Enabled)
            UpdateProfile(item, profile => profile with { Enabled = enabled }, _ => { });
    }

    private void RemoveProfile_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: GameProfileItem item }) RemoveProfile(item.Id);
    }

    public bool RemoveProfile(Guid id)
    {
        var remaining = (S.ApprovedGameProfiles ?? new()).Where(profile => profile.Id != id).ToList();
        var modes = GameAutomationChoice.AfterProfilesChanged(S.GameDetectionEnabled, S.AutoStartReplayForGames,
            remaining.Any(profile => profile.Enabled));
        bool applied = Apply(settings =>
        {
            settings.ApprovedGameProfiles = remaining.ToList();
            settings.GameDetectionEnabled = modes.GameDetectionEnabled;
            settings.AutoStartReplayForGames = modes.AutoStartReplayForGames;
        });
        _editing.Remove(id);
        Reload();
        return applied;
    }

    /// <summary>Edits one profile in place. Turning the last enabled game off also turns approved-game replay off.</summary>
    public bool UpdateProfile(GameProfileItem item, Func<ApprovedGameProfile, ApprovedGameProfile> edit, Action<string> showError)
    {
        var updated = (S.ApprovedGameProfiles ?? new()).Select(profile => profile.Id == item.Id ? edit(profile) : profile).ToList();
        var modes = GameAutomationChoice.AfterProfilesChanged(S.GameDetectionEnabled, S.AutoStartReplayForGames,
            updated.Any(profile => profile.Enabled));
        if (!Context.TryUpdate(settings =>
            {
                settings.ApprovedGameProfiles = updated.ToList();
                settings.GameDetectionEnabled = modes.GameDetectionEnabled;
                settings.AutoStartReplayForGames = modes.AutoStartReplayForGames;
            }, out string error))
        {
            showError(error);
            return false;
        }
        Reload();
        return true;
    }

    public override bool RestoreDefaults()
    {
        _editing.Clear();
        return base.RestoreDefaults();
    }
}
