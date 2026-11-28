using System.IO;
using System.Linq;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using LocalClip.App.Hotkeys;
using LocalClip.App.Services;
using LocalClip.App.Views.Components;
using LocalClip.App.Views.Settings;
using LocalClip.Core.Audio;
using LocalClip.Core.GameDetection;
using LocalClip.Core.Models;
using LocalClip.Core.Rules;
using LocalClip.Core.Storage;
using Xunit;

namespace LocalClip.App.Tests;

/// <summary>
/// Instant-apply Settings (spec 12, Task 12), replacing main's draft-model tests
/// (SettingsDraft/Persistence/AudioPersistence/ResourceUsage/ShortcutCapture assertions).
/// Same coverage intent: a change applies and saves through the single write path, an
/// invalid value is rejected inline and never applied, the recovered-settings banner holds
/// writes until kept, Windows startup is never claimed on failure, audio choices keep exact
/// IDs, shortcuts are captured as chords, and game, storage and sharing rules hold.
/// Runs on the suite's STA with the production theme. Files, devices, startup and
/// shortcuts are fakes; nothing touches the real profile, HKCU or a recording helper.
/// </summary>
internal static class SettingsInstantApplyAssertions
{
    public static void Run()
    {
        // Model a real dispatcher: awaited page work (device reads) resumes on the UI thread.
        var previous = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));
        try { RunAll(); }
        finally { SynchronizationContext.SetSynchronizationContext(previous); }
    }

    private static void RunAll()
    {
        ChangesApplyAtOnceAndSaveThroughTheService();
        InvalidValuesAreRejectedInlineAndNotApplied();
        RecoveredSettingsShowTheBannerAndHoldWritesUntilKept();
        WindowsStartupFailureIsNeverPersisted();
        ResourceUsageAndRestoreDefaultsArePerPage();
        AudioChoicesKeepExactIdsAndNewPicksMustBeAvailable();
        MicrophoneOffDuringReplayAsksFirst();
        ShortcutsRecordChordsAndShowConflictsInline();
        GamesPageMapsTheConsentsAndIgnoresGames();
        StorageAndSharingApplyAndValidate();
        EveryPageFollowsTheHierarchy();
        ClipSavedToastOffersCopyAndOpen();
    }

    internal sealed class Fixture : IDisposable
    {
        public readonly string Directory = Path.Combine(Path.GetTempPath(), "Flick-settings-tests", Guid.NewGuid().ToString("N"));
        public readonly AppSettings Settings;
        public readonly BannerService Banners = new(Dispatcher.CurrentDispatcher);
        public readonly AppSettingsService Service;
        public int Writes;
        public AppSettings? Persisted;
        public int Forbidden;
        public bool ConfirmAnswer = true;
        public int Confirms;
        public bool CaptureActive;
        public string CaptureStatus = "Off";
        public List<HotkeyRegistrationFailure> Failures = new();
        public SettingsContext Context;

        public Fixture(Action<AppSettings>? setup = null, AppSettings? loaded = null)
        {
            Settings = loaded ?? AppSettings.CreateDefault();
            if (loaded == null)
            {
                Settings.OriginalsFolder = Path.Combine(Directory, "Originals");
                Settings.ExportsFolder = Path.Combine(Directory, "Exports");
            }
            setup?.Invoke(Settings);
            Service = new AppSettingsService(Settings, Path.Combine(Directory, "settings.json"), Banners, snapshot =>
            {
                Writes++;
                Persisted = JsonSerializer.Deserialize<AppSettings>(JsonSerializer.Serialize(snapshot));
            });
            Context = new SettingsContext(Service)
            {
                IsCaptureActive = () => CaptureActive,
                CaptureStatus = () => CaptureStatus,
                LoadAudioEndpoints = _ => { Forbidden++; throw new InvalidOperationException("No real endpoint enumeration."); },
                ApplyWindowsStartup = (_, _) => { Forbidden++; throw new InvalidOperationException("No startup change."); },
                ReadWindowsStartupStatus = _ => new WindowsStartupStatus(WindowsStartupRegistrationState.Registered, "Owned fixture"),
                HotkeyFailures = () => Failures,
                Confirm = (_, _) => { Confirms++; return ConfirmAnswer; },
                PickFolder = (_, _) => null,
                PickGameExecutable = () => null,
            };
        }

        public SettingsView View() => new(Context);

        /// <summary>Writes the pending debounced save now (as quitting does).</summary>
        public void Flush() => Service.Flush();

        public void Dispose()
        {
            Service.Dispose();
            if (System.IO.Directory.Exists(Directory)) System.IO.Directory.Delete(Directory, true);
        }
    }

    private static T Find<T>(FrameworkElement scope, string name) where T : class =>
        Assert.IsAssignableFrom<T>(scope.FindName(name));

    private static void ChangesApplyAtOnceAndSaveThroughTheService()
    {
        using var fixture = new Fixture();
        var view = fixture.View();
        Assert.Equal("Recording", view.CurrentCategory);
        var recording = view.Page<RecordingPage>("Recording");
        Find<TextBox>(recording, "TxtReplayLength").Text = "60";
        recording.CommitReplayLengthText();
        Assert.Equal(60, fixture.Settings.ReplayDurationSeconds); // Live at once, no Save.
        Assert.True(fixture.Service.HasPendingSave);
        Assert.Equal(0, fixture.Writes);                             // Debounced, then written once.
        Find<ComboBox>(recording, "CmbQuality").SelectedIndex = 2;
        Assert.Equal(RecordingProfiles.Smooth, RecordingProfiles.Identify(fixture.Settings));
        Find<CheckBox>(recording, "ChkSoftwareFallback").IsChecked = false;
        Assert.False(fixture.Settings.AllowSoftwareFallback);
        fixture.Flush();
        Assert.Equal(1, fixture.Writes);
        Assert.Equal(60, fixture.Persisted!.ReplayDurationSeconds);
        Assert.False(fixture.Persisted.AllowSoftwareFallback);
        Assert.Contains("MB", Find<TextBlock>(recording, "TxtReplayMemory").Text);
        // No Save or Cancel anywhere: closing is just "back to clips".
        bool closed = false;
        view.CloseRequested += () => closed = true;
        Find<Button>(view, "BtnSettingsBack").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Assert.True(closed);
        Assert.Null(view.FindName("BtnSaveSettings"));
        Assert.Null(view.FindName("BtnCancelSettings"));
        view.LeavePage();
        Assert.Equal(0, fixture.Forbidden);
    }

    private static void InvalidValuesAreRejectedInlineAndNotApplied()
    {
        using var fixture = new Fixture();
        var view = fixture.View();
        var recording = view.Page<RecordingPage>("Recording");
        var row = Find<SettingRow>(recording, "RowReplayLength");
        Find<TextBox>(recording, "TxtReplayLength").Text = "121";
        recording.CommitReplayLengthText();
        Assert.Equal("Choose 15–120 seconds.", row.Error);
        Assert.True(row.HasError);
        Assert.Equal(30, fixture.Settings.ReplayDurationSeconds);
        Assert.False(fixture.Service.HasPendingSave);
        Find<TextBox>(recording, "TxtReplayLength").Text = "45";
        recording.CommitReplayLengthText();
        Assert.Equal("", row.Error);
        Assert.Equal(45, fixture.Settings.ReplayDurationSeconds);

        // The service itself rejects what validation forbids (separate folders), inline.
        view.ShowCategory("Storage");
        var storage = view.Page<StoragePage>("Storage");
        Assert.False(storage.ChangeFolder(originals: false, fixture.Settings.OriginalsFolder));
        Assert.Equal("Choose separate folders for clips and exports.", Find<SettingRow>(storage, "RowExportsFolder").Error);
        Assert.Equal(Path.Combine(fixture.Directory, "Exports"), fixture.Settings.ExportsFolder);

        view.ShowCategory("Sharing");
        var sharing = view.Page<SharingPage>("Sharing");
        Assert.False(sharing.SetCustomSize("251"));
        Assert.Equal("Choose a size from 1 to 250 MB.", Find<SettingRow>(sharing, "RowShareSize").Error);
        Assert.Equal(20, fixture.Settings.DiscordTargetSizeMb);
        Assert.True(sharing.SetCustomSize("25"));
        Assert.Equal(25, fixture.Settings.DiscordTargetSizeMb);
        view.LeavePage();
    }

    private static void RecoveredSettingsShowTheBannerAndHoldWritesUntilKept()
    {
        string directory = Path.Combine(Path.GetTempPath(), "Flick-settings-tests", Guid.NewGuid().ToString("N"));
        System.IO.Directory.CreateDirectory(directory);
        string file = Path.Combine(directory, "settings.json");
        var good = AppSettings.CreateDefault();
        good.ReplayDurationSeconds = 50;
        File.WriteAllText(DurableJson.BackupPath(file), JsonSerializer.Serialize(good));
        File.WriteAllText(file, "{ torn");
        var recovered = AppSettings.LoadExistingFile(file);
        Assert.True(recovered.RequiresExplicitSettingsSave);
        Assert.True(recovered.RecoveredFromBackup);
        using var fixture = new Fixture(loaded: recovered);
        bool reviewOpened = false;
        fixture.Service.OpenSettingsForReview = () => reviewOpened = true;
        fixture.Service.PostLoadBanner();
        var banner = Assert.Single(fixture.Banners.Items);
        Assert.Equal(AppSettingsService.ReviewBannerKey, banner.Key);
        Assert.Equal("Saved settings were damaged, so Flick restored the last good copy.", banner.Text);
        // No draft: the page applies changes live, held in memory until the banner is answered.
        var view = fixture.View();
        var recording = view.Page<RecordingPage>("Recording");
        Find<TextBox>(recording, "TxtReplayLength").Text = "70";
        recording.CommitReplayLengthText();
        Assert.Equal(70, fixture.Settings.ReplayDurationSeconds);
        Assert.False(fixture.Service.HasPendingSave);
        fixture.Flush();
        Assert.Equal(0, fixture.Writes);
        fixture.Banners.Invoke(AppSettingsService.ReviewBannerKey); // "Review" keeps the restored copy.
        Assert.True(reviewOpened);
        Assert.Equal(1, fixture.Writes);
        Assert.Equal(70, fixture.Persisted!.ReplayDurationSeconds);
        Assert.False(fixture.Settings.RequiresExplicitSettingsSave);
        Assert.False(fixture.Banners.Contains(AppSettingsService.ReviewBannerKey));
        view.LeavePage();
        System.IO.Directory.Delete(directory, true);
    }

    private static void WindowsStartupFailureIsNeverPersisted()
    {
        using var fixture = new Fixture();
        var calls = new List<(bool Enabled, bool Minimized)>();
        bool fail = true;
        fixture.Context = new SettingsContext(fixture.Service)
        {
            ApplyWindowsStartup = (enabled, minimized) =>
            {
                calls.Add((enabled, minimized));
                if (fail && enabled) throw new UnauthorizedAccessException("Synthetic HKCU denial");
            },
            ReadWindowsStartupStatus = _ => new WindowsStartupStatus(WindowsStartupRegistrationState.Registered, "Owned fixture"),
            LoadAudioEndpoints = _ => [],
        };
        var view = fixture.View();
        view.ShowCategory("General");
        var general = view.Page<GeneralPage>("General");
        Assert.False(general.SetStartWithWindows(true));
        Assert.False(fixture.Settings.StartWithWindows); // A failed OS change never claims success.
        Assert.False(Find<CheckBox>(general, "ChkStartWithWindows").IsChecked);
        Assert.Equal("Windows startup couldn't be updated. Try again.", Find<SettingRow>(general, "RowStartWithWindows").Error);
        fail = false;
        Assert.True(general.SetStartWithWindows(true));
        Assert.True(fixture.Settings.StartWithWindows);
        Assert.Contains((true, false), calls);
        // The tray flag rides on the Run entry: changing it re-registers first.
        Find<CheckBox>(general, "ChkStartMinimized").IsChecked = true;
        Assert.True(fixture.Settings.StartMinimizedToTray);
        Assert.Equal((true, true), calls[^1]);
        view.LeavePage();
    }

    private static void ResourceUsageAndRestoreDefaultsArePerPage()
    {
        using var fixture = new Fixture(settings => settings.ShowResourceUsage = false);
        var view = fixture.View();
        view.ShowCategory("General");
        var general = view.Page<GeneralPage>("General");
        var toggle = Find<CheckBox>(general, "ChkShowResourceUsage");
        Assert.Equal("Show RAM and CPU", System.Windows.Automation.AutomationProperties.GetName(toggle));
        Assert.False(toggle.IsChecked);
        toggle.IsChecked = true;
        Assert.True(fixture.Settings.ShowResourceUsage);

        // Restore defaults touches only its page.
        view.ShowCategory("Recording");
        var recording = view.Page<RecordingPage>("Recording");
        Find<TextBox>(recording, "TxtReplayLength").Text = "90";
        recording.CommitReplayLengthText();
        fixture.Settings.DiscordTargetSizeMb = 50;
        Assert.True(recording.RestoreDefaults());
        Assert.Equal(30, fixture.Settings.ReplayDurationSeconds);
        Assert.Equal("30", Find<TextBox>(recording, "TxtReplayLength").Text);
        Assert.Equal(50, fixture.Settings.DiscordTargetSizeMb);
        Assert.True(fixture.Settings.ShowResourceUsage);
        Assert.False(view.Page<AboutPage>("About").HasDefaults);
        view.LeavePage();
    }

    private static void AudioChoicesKeepExactIdsAndNewPicksMustBeAvailable()
    {
        using var fixture = new Fixture(settings =>
        {
            settings.SystemAudioDeviceId = "usb-output";
            settings.MicrophoneDeviceId = "usb-mic";
            settings.EnableMicrophone = true;
        });
        var outputs = new[] { new AudioEndpoint("speakers", "Speakers", false) };
        var inputs = new[] { new AudioEndpoint("headset-mic", "Headset microphone", false) };
        fixture.Context = new SettingsContext(fixture.Service)
        {
            LoadAudioEndpoints = flow => flow == AudioEndpointFlow.Output ? outputs : inputs,
            IsCaptureActive = () => false,
        };
        var view = fixture.View();
        view.ShowCategory("Audio");
        var audio = view.Page<AudioPage>("Audio");
        // Showing the page started the read-only device refresh off the UI thread.
        PumpUntil(() => Find<Button>(audio, "BtnRefreshAudioDevices").IsEnabled);
        Assert.Equal("1 outputs · 1 microphones", Find<SettingRow>(audio, "RowAudioDevices").Help);
        var output = Find<ComboBox>(audio, "CmbSystemAudioDevice");
        var mic = Find<ComboBox>(audio, "CmbMicrophoneDevice");
        // Remembered devices that are unplugged stay selected; nothing is silently replaced.
        Assert.Equal("usb-output", Assert.IsType<AudioEndpointChoice>(output.SelectedItem).Id);
        Assert.False(((AudioEndpointChoice)output.SelectedItem).IsAvailable);
        Assert.Equal("usb-mic", Assert.IsType<AudioEndpointChoice>(mic.SelectedItem).Id);
        Assert.Equal("usb-output", fixture.Settings.SystemAudioDeviceId);
        // A new, available pick applies at once with its exact ID.
        output.SelectedItem = output.Items.OfType<AudioEndpointChoice>().First(choice => choice.Id == "speakers");
        Assert.Equal("speakers", fixture.Settings.SystemAudioDeviceId);
        mic.SelectedItem = mic.Items.OfType<AudioEndpointChoice>().First(choice => choice.Id == "headset-mic");
        Assert.Equal("headset-mic", fixture.Settings.MicrophoneDeviceId);
        // Separated audio needs an app first: rejected inline, mode unchanged.
        Find<ComboBox>(audio, "CmbAudioMode").SelectedIndex = 1;
        Assert.Equal("SystemFallback", fixture.Settings.AudioMode);
        Assert.Contains("Game or Voice", Find<SettingRow>(audio, "RowAudioMode").Error);
        Assert.Equal("Keeps voice chat on its own track.", Find<SettingRow>(audio, "RowSeparateGameAudio").Help);
        Find<CheckBox>(audio, "ChkSeparateGameAudio").IsChecked = false;
        Assert.False(fixture.Settings.SeparateGameAudioAutomatically);
        view.LeavePage();
    }

    private static void MicrophoneOffDuringReplayAsksFirst()
    {
        using var fixture = new Fixture(settings => settings.EnableMicrophone = true);
        fixture.Context = new SettingsContext(fixture.Service)
        {
            LoadAudioEndpoints = _ => [],
            IsCaptureActive = () => fixture.CaptureActive,
            Confirm = (_, _) => { fixture.Confirms++; return fixture.ConfirmAnswer; },
        };
        fixture.CaptureActive = true;
        fixture.ConfirmAnswer = false;
        var view = fixture.View();
        view.ShowCategory("Audio");
        var audio = view.Page<AudioPage>("Audio");
        Assert.False(audio.SetMicrophone(false));
        Assert.Equal(1, fixture.Confirms);
        Assert.True(fixture.Settings.EnableMicrophone);
        Assert.True(Find<CheckBox>(audio, "ChkMicrophone").IsChecked);
        fixture.ConfirmAnswer = true;
        Assert.True(audio.SetMicrophone(false));
        Assert.False(fixture.Settings.EnableMicrophone);
        // The shell then stops replay for MicrophoneTurnedOff (SettingsChangeRules).
        view.LeavePage();
    }

    private static void ShortcutsRecordChordsAndShowConflictsInline()
    {
        using var fixture = new Fixture();
        var view = fixture.View();
        bool editing = false;
        view.ShortcutEditingChanged += active => editing = active;
        view.ShowCategory("Shortcuts");
        var shortcuts = view.Page<ShortcutsPage>("Shortcuts");
        var toggleChip = Find<KeyChip>(shortcuts, "ChipToggleReplay");
        Assert.Equal(["Ctrl", "Shift", "F9"], toggleChip.Keys);
        Assert.True(Find<KeyChip>(shortcuts, "ChipRewind").IsEmpty);

        // Recording: plain keys hint, Ctrl/Alt chords apply instantly, Esc and Tab cancel.
        toggleChip.StartRecording();
        Assert.True(editing);
        Assert.True(toggleChip.IsRecording);
        toggleChip.HandleRecordingKey(Key.K, ModifierKeys.None);
        Assert.Equal("Use Ctrl or Alt with a key.", Find<SettingRow>(shortcuts, "RowToggleReplay").Error);
        Assert.True(toggleChip.IsRecording);
        toggleChip.HandleRecordingKey(Key.Escape, ModifierKeys.None);
        Assert.False(toggleChip.IsRecording);
        Assert.False(editing);
        Assert.Equal("Ctrl+Shift+F9", fixture.Settings.CaptureToggleHotkey);
        toggleChip.StartRecording();
        toggleChip.HandleRecordingKey(Key.Tab, ModifierKeys.None);
        Assert.False(toggleChip.IsRecording);
        foreach (var modifiers in new[] { ModifierKeys.Control, ModifierKeys.Alt, ModifierKeys.Control | ModifierKeys.Shift,
                     ModifierKeys.Alt | ModifierKeys.Shift, ModifierKeys.Control | ModifierKeys.Alt })
        {
            toggleChip.StartRecording();
            toggleChip.HandleRecordingKey(Key.K, modifiers);
            string expected = KeyChip.Compose(Key.K, modifiers);
            Assert.Equal(expected, fixture.Settings.CaptureToggleHotkey);
            Assert.Equal(expected, toggleChip.Chord);
            Assert.False(toggleChip.IsRecording);
        }

        // A clash with another Flick shortcut: "Already used by {name}", nothing changes.
        string before = fixture.Settings.CaptureToggleHotkey;
        Assert.False(shortcuts.Record(SettingsPresentation.ToggleSlot, fixture.Settings.SaveReplayHotkey));
        Assert.Equal("Already used by Save clip", Find<SettingRow>(shortcuts, "RowToggleReplay").Error);
        Assert.True(toggleChip.HasError);
        Assert.Equal(before, fixture.Settings.CaptureToggleHotkey);
        // A reserved chord is refused as before.
        Assert.False(shortcuts.Record(SettingsPresentation.ToggleSlot, "Ctrl+Win+K"));

        // Optional slots: Mark moment, Rewind and two save lengths (5–120 s).
        Assert.True(shortcuts.Record(SettingsPresentation.RewindSlot, "Alt+F11"));
        Assert.Equal("Alt+F11", fixture.Settings.RewindHotkey);
        Assert.True(shortcuts.Record(SettingsPresentation.SaveLengthSlot1, "Ctrl+Shift+F7"));
        Assert.Equal("Ctrl+Shift+F7", Assert.Single(fixture.Settings.ExtraSaveHotkeys).Chord);
        Assert.Equal(15, fixture.Settings.ExtraSaveHotkeys[0].Seconds);
        Assert.False(shortcuts.SetSaveLength(0, "4"));
        Assert.Equal("Choose 5–120 seconds.", Find<SettingRow>(shortcuts, "RowSaveLength1").Error);
        Assert.True(shortcuts.SetSaveLength(0, "20"));
        Assert.Equal(20, fixture.Settings.ExtraSaveHotkeys[0].Seconds);
        Assert.Equal("Save last 20 seconds", Find<SettingRow>(shortcuts, "RowSaveLength1").Title);
        Assert.False(shortcuts.Record(SettingsPresentation.MarkMomentSlot, "Ctrl+Shift+F7"));
        Assert.Equal("Already used by Save last 20 seconds", Find<SettingRow>(shortcuts, "RowMarkMoment").Error);
        Assert.True(shortcuts.Record(SettingsPresentation.RewindSlot, "")); // Delete clears an optional slot.
        Assert.Equal("", fixture.Settings.RewindHotkey);
        Assert.False(shortcuts.Record(SettingsPresentation.SaveSlot, "")); // The main two can't be cleared.

        // A chord another app holds: the inline message the spec words exactly.
        fixture.Failures.Add(new HotkeyRegistrationFailure(HotkeyManager.MarkMomentAction, "Alt+F10", HotkeyFailureKind.InUse,
            "Alt+F10 is used by another app."));
        Assert.False(shortcuts.Record(SettingsPresentation.MarkMomentSlot, "Alt+F10"));
        Assert.Equal("Alt+F10 is used by another app. Pick a different shortcut.", Find<SettingRow>(shortcuts, "RowMarkMoment").Error);
        Assert.True(Find<KeyChip>(shortcuts, "ChipMarkMoment").HasError);
        // Hiding the window never leaves a chip recording.
        Find<KeyChip>(shortcuts, "ChipRewind").StartRecording();
        Assert.True(editing);
        view.CancelShortcutEditingForHide();
        Assert.False(editing);
        fixture.Flush();
        Assert.DoesNotContain("Press a shortcut", JsonSerializer.Serialize(fixture.Persisted));
        view.LeavePage();
    }

    private static void GamesPageMapsTheConsentsAndIgnoresGames()
    {
        var approved = new ApprovedGameProfile { Id = Guid.NewGuid(), Enabled = true, Name = "Synthetic approved game",
            ExecutablePath = @"C:\Synthetic\Game.exe" };
        using var fixture = new Fixture(settings =>
        {
            settings.ApprovedGameProfiles = [approved];
            settings.ZeroSetupOfferPending = true;
            settings.DetectedGames = [new DetectedGame { Name = "Valorant", ExecutableName = "VALORANT-Win64-Shipping.exe",
                ExecutablePath = @"C:\Riot Games\VALORANT\live\VALORANT-Win64-Shipping.exe", LastSeenUtc = DateTime.UtcNow }];
        });
        fixture.Context = new SettingsContext(fixture.Service)
        {
            LibraryGames = () => [("cs2.exe", "Counter-Strike 2")],
            PickGameExecutable = () => @"C:\Tools\Emulator\emu.exe",
            LoadAudioEndpoints = _ => [],
        };
        var view = fixture.View();
        view.ShowCategory("Games");
        var games = view.Page<GamesPage>("Games");
        var master = Find<CheckBox>(games, "ChkAutoStartReplay");
        Assert.False(master.IsChecked);
        Assert.Equal("Start replay automatically when I launch a game", Find<SettingRow>(games, "RowAutoStart").Title);
        // Turning it on is zero-setup, answers the one-time offer, and enabled games count too.
        master.IsChecked = true;
        Assert.True(fixture.Settings.AutoStartReplayForGames);
        Assert.True(fixture.Settings.GameDetectionEnabled);
        Assert.False(fixture.Settings.ZeroSetupOfferPending);
        // "Only games I add" is main's approved-only mode.
        Find<CheckBox>(games, "ChkGameDetectionEnabled").IsChecked = true;
        Assert.False(fixture.Settings.AutoStartReplayForGames);
        Assert.True(fixture.Settings.GameDetectionEnabled);
        Assert.True(master.IsChecked);

        // Detected games: history plus library games, each with Ignore.
        var detected = Find<ItemsControl>(games, "DetectedGamesList").ItemsSource!.Cast<DetectedGameItem>().ToList();
        Assert.Equal(["Counter-Strike 2", "Valorant"], detected.Select(item => item.Name));
        Assert.True(games.SetIgnored("cs2.exe", true));
        Assert.Equal(["cs2.exe"], fixture.Settings.IgnoredGameExes);
        Assert.True(Find<ItemsControl>(games, "DetectedGamesList").ItemsSource!.Cast<DetectedGameItem>().First().Ignored);
        Assert.True(games.SetIgnored("cs2.exe", false));
        Assert.Empty(fixture.Settings.IgnoredGameExes);

        // Per-game overrides edit main's profile fields in place, with inline validation.
        var item = Find<ItemsControl>(games, "GameProfilesList").ItemsSource!.Cast<GameProfileItem>().Single();
        Assert.True(games.UpdateProfile(item, profile => profile with { AllowMicrophone = true, ReplayDurationSeconds = 60 }, _ => { }));
        Assert.True(Assert.Single(fixture.Settings.ApprovedGameProfiles).AllowMicrophone);
        Assert.Equal(60, fixture.Settings.ApprovedGameProfiles[0].ReplayDurationSeconds);
        string? error = null;
        item = Find<ItemsControl>(games, "GameProfilesList").ItemsSource!.Cast<GameProfileItem>().Single();
        Assert.False(games.UpdateProfile(item, profile => profile with { ReplayDurationSeconds = 500 }, message => error = message));
        Assert.NotNull(error);
        Assert.Equal(60, fixture.Settings.ApprovedGameProfiles[0].ReplayDurationSeconds);

        // "Add a game Flick missed" adds an enabled entry; removing the last one drops approved-only mode.
        Assert.True(games.AddGame(@"C:\Tools\Emulator\emu.exe"));
        Assert.Equal(2, fixture.Settings.ApprovedGameProfiles.Count);
        Assert.False(games.AddGame(@"C:\Tools\Emulator\emu.exe"));
        Assert.Equal("That game is already listed below.", Find<SettingRow>(games, "RowAddGame").Error);
        Assert.False(games.AddGame(@"\\server\share\game.exe"));
        foreach (var profile in fixture.Settings.ApprovedGameProfiles.ToList()) Assert.True(games.RemoveProfile(profile.Id));
        Assert.Empty(fixture.Settings.ApprovedGameProfiles);
        Assert.False(fixture.Settings.GameDetectionEnabled);
        Assert.False(master.IsChecked);
        // Approved-only with no game is refused inline.
        Assert.False(games.ApplyChoice(master: true, approvedOnly: true, Find<SettingRow>(games, "RowApprovedOnly")));
        Assert.Equal("Add a game under Per-game settings first.", Find<SettingRow>(games, "RowApprovedOnly").Error);
        view.LeavePage();
    }

    private static void StorageAndSharingApplyAndValidate()
    {
        using var fixture = new Fixture();
        string? protectedValue = null;
        var view = fixture.View();
        view.ShowCategory("Storage");
        var storage = view.Page<StoragePage>("Storage");
        Assert.Equal(SettingsPresentation.StorageCapHelp, Find<SettingRow>(storage, "RowStorageCap").Help);
        Assert.True(Find<StorageBar>(storage, "UsageBar").IsLoading || fixture.Context.Storage == null);
        Find<CheckBox>(storage, "ChkStorageCap").IsChecked = true;
        Assert.True(fixture.Settings.StorageCapEnabled);
        Find<Slider>(storage, "SldCapGb").Value = 247;
        Assert.True(storage.CommitCap());
        Assert.Equal(250, fixture.Settings.StorageCapGb);
        string newClips = Path.Combine(fixture.Directory, "NewClips");
        Assert.True(storage.ChangeFolder(originals: true, newClips));
        Assert.Equal(newClips, fixture.Settings.OriginalsFolder);
        Assert.True(Directory.Exists(newClips));
        // Linked folders live here now (no separate window); they need the shell's library.
        Assert.Equal(Visibility.Collapsed, Find<StackPanel>(storage, "LinkedFoldersGroup").Visibility);

        view.ShowCategory("Sharing");
        var sharing = view.Page<SharingPage>("Sharing");
        sharing.ProtectSecret = plain => protectedValue = "protected:" + plain;
        sharing.UnprotectSecret = value => value.StartsWith("protected:", StringComparison.Ordinal) ? value["protected:".Length..] : "";
        Find<CheckBox>(sharing, "ChkEnableWebhook").IsChecked = true;
        Assert.False(fixture.Settings.EnableDiscordWebhook); // Needs a URL first.
        Assert.Equal("Enter the webhook URL below first.", Find<SettingRow>(sharing, "RowEnableWebhook").Error);
        Assert.False(sharing.SetWebhookUrl("https://example.com/not-a-webhook"));
        Assert.Equal("Enter a valid Discord webhook URL.", Find<SettingRow>(sharing, "RowWebhookUrl").Error);
        const string webhook = "https://discord.com/api/webhooks/123456789012345678/synthetic-token";
        Assert.True(sharing.SetWebhookUrl(webhook));
        Assert.Equal("protected:" + webhook, fixture.Settings.MaskedWebhookUrl); // Protected once, never plain.
        Assert.Equal(protectedValue, fixture.Settings.MaskedWebhookUrl);
        Find<CheckBox>(sharing, "ChkEnableWebhook").IsChecked = true;
        Assert.True(fixture.Settings.EnableDiscordWebhook);
        Assert.True(sharing.SetWebhookUrl(""));
        Assert.False(fixture.Settings.EnableDiscordWebhook);
        Find<ComboBox>(sharing, "CmbAutoPrepare").SelectedIndex = 1;
        Assert.Equal("Never", fixture.Settings.AutoPrepareShareFile);
        view.LeavePage();
    }

    /// <summary>Display title, a lede, Subtitle group headings and SettingRows (Body strong + one Caption line).</summary>
    private static void EveryPageFollowsTheHierarchy()
    {
        using var fixture = new Fixture();
        fixture.Context = new SettingsContext(fixture.Service) { LoadAudioEndpoints = _ => [] };
        var view = fixture.View();
        var display = Assert.IsType<Style>(view.FindResource("Flick.Settings.PageTitle"));
        var group = Assert.IsType<Style>(view.FindResource("Flick.Settings.Group"));
        foreach (string category in SettingsView.Categories)
        {
            view.ShowCategory(category);
            var page = Assert.IsAssignableFrom<SettingsPage>(view.CurrentPage);
            var root = Find<StackPanel>(page, "PageRoot");
            var title = Assert.IsType<TextBlock>(root.Children[0]);
            Assert.Equal(category, title.Text);
            Assert.Same(display, title.Style);
            Assert.Same(view.FindResource("Flick.Settings.Lede"), Assert.IsType<TextBlock>(root.Children[1]).Style);
            var headings = root.Children.OfType<TextBlock>().Where(text => ReferenceEquals(text.Style, group)).ToList();
            Assert.NotEmpty(headings);
            Assert.Equal(new Thickness(0, 28, 0, 10), group.Setters.OfType<Setter>().Single(s => s.Property == FrameworkElement.MarginProperty).Value);
            Assert.Equal(page.HasDefaults, page.FindName("BtnRestoreDefaults") is Button);
            page.Measure(new Size(680, 4000));
            page.Arrange(new Rect(0, 0, 680, 4000));
            page.UpdateLayout();
            var rows = Descendants<SettingRow>(page).Where(row => row.IsVisible).ToList();
            Assert.NotEmpty(rows);
            foreach (var row in rows)
            {
                Assert.False(string.IsNullOrWhiteSpace(row.Title));
                Assert.True(row.ActualHeight >= 64, $"{category} → {row.Title} is {row.ActualHeight} high.");
                Assert.DoesNotContain('\n', row.Help ?? "");
            }
        }
        view.LeavePage();
    }

    /// <summary>Spec 5.5: "Clip saved", "{Game} · m:ss", Copy for Discord (primary) and Open; Danger without actions.</summary>
    private static void ClipSavedToastOffersCopyAndOpen()
    {
        var toast = new LocalClip.App.Views.ToastOverlayWindow(acrylic: false); // Never shown.
        try
        {
            toast.SetContent(ToastText.Saved, ToastText.SavedDetail("Valorant", 30), false, ToastText.CopyForDiscord, ToastText.Open, true);
            var body = toast.Body;
            Assert.Equal("Clip saved", body.Heading);
            Assert.Equal("Valorant · 0:30", body.Detail);
            var primary = Assert.IsType<Button>(body.FindName("BtnToastAction"));
            var secondary = Assert.IsType<Button>(body.FindName("BtnToastSecondary"));
            Assert.Equal(Visibility.Visible, primary.Visibility);
            Assert.False(primary.Focusable); // The toast never takes focus from the game.
            Assert.Same(toast.FindResource("Flick.Button.Primary"), primary.Style);
            Assert.Equal("Copy for Discord", System.Windows.Automation.AutomationProperties.GetName(primary));
            Assert.Equal("Open", secondary.Content);
            Assert.True(toast.IsHitTestVisible);
            int copies = 0, opens = 0;
            toast.ActionClicked += (_, _) => copies++;
            toast.SecondaryClicked += (_, _) => opens++;
            primary.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            secondary.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.Equal((1, 1), (copies, opens));
            toast.SetContent(ToastText.NotSaved, ToastText.FailureDetail("The disk is full.\nDetails"), true, "", "", false);
            Assert.True(body.IsError);
            Assert.False(body.HasActions);
            Assert.Equal("The disk is full.", body.Detail);
            Assert.Same(toast.FindResource("Flick.Brush.Danger"), ((TextBlock)body.FindName("TxtHeading")).Foreground);
            Assert.False(toast.IsHitTestVisible); // Without actions it is click-through.
            toast.SetMessage(ToastText.RewindReady, "Rewind · last 0:30", false, ToastText.Open); // Task 11's variant.
            Assert.Equal(Visibility.Collapsed, secondary.Visibility);
            Assert.Equal(Visibility.Visible, primary.Visibility);
        }
        finally { toast.Close(); }
    }

    private static IEnumerable<T> Descendants<T>(DependencyObject root) where T : DependencyObject
    {
        int count = System.Windows.Media.VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < count; i++)
        {
            var child = System.Windows.Media.VisualTreeHelper.GetChild(root, i);
            if (child is T match) yield return match;
            foreach (var nested in Descendants<T>(child)) yield return nested;
        }
    }

    private static void PumpUntil(Func<bool> done)
    {
        var timer = System.Diagnostics.Stopwatch.StartNew();
        while (!done())
        {
            if (timer.Elapsed > TimeSpan.FromSeconds(8)) throw new TimeoutException("Owned settings work did not settle.");
            Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ContextIdle);
            Thread.Sleep(1);
        }
    }
}
