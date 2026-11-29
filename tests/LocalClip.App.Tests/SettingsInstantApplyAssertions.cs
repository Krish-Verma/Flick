using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using LocalClip.App.Hotkeys;
using LocalClip.App.Services;
using LocalClip.App.ViewModels;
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
        KeepingReviewedSettingsRearmsGameAutomation();
        WindowsStartupFailureIsNeverPersisted();
        ResourceUsageAndRestoreDefaultsArePerPage();
        AudioChoicesKeepExactIdsAndNewPicksMustBeAvailable();
        MicrophoneOffDuringReplayAsksFirst();
        ShortcutsRecordChordsAndShowConflictsInline();
        GamesPageMapsTheConsentsAndIgnoresGames();
        StorageAndSharingApplyAndValidate();
        EveryPageFollowsTheHierarchy();
        ClipSavedToastOffersCopyAndOpen();
        StorageLimitAsksBeforeMovingClipsAndAppliesAtOnce();
        OpeningEveryPageWithLegacySettingsWritesNothing();
        AudioPicksSurviveAPendingRefreshAndNeverEnableTheMicrophone();
        UnreadableWebhookIsKeptUntilReplaced();
        GameEditsDuringALiveSessionWaitForTheGame();
        FeaturesAreOptInAndSoundFollowsItsModule();
    }

    /// <summary>
    /// Settings → Features: clipping-only by default (no Sound section, no Sound shortcuts), the
    /// toggle shows them, and the Sound page explains itself until the shell's module is running.
    /// With a module it lists devices, Bluetooth, apps and ranking without writing anything.
    /// </summary>
    private static void FeaturesAreOptInAndSoundFollowsItsModule()
    {
        using var fixture = new Fixture();
        var view = fixture.View();
        var nav = Find<RadioButton>(view, "NavSound");
        Assert.Equal(Visibility.Collapsed, nav.Visibility);
        view.ShowCategory("Shortcuts");
        Assert.Equal(Visibility.Collapsed, Find<Border>(view.Page<ShortcutsPage>("Shortcuts"), "SoundShortcuts").Visibility);
        view.ShowCategory("Features");
        var features = view.Page<FeaturesPage>("Features");
        Assert.False(Find<CheckBox>(features, "ChkSoundModule").IsChecked);
        Assert.False(Find<CheckBox>(features, "ChkGamingMode").IsChecked); // Opt-in.
        Find<CheckBox>(features, "ChkSoundModule").IsChecked = true;
        Assert.True(fixture.Settings.SoundModuleEnabled);
        Assert.Equal(Visibility.Visible, nav.Visibility);
        view.ShowCategory("Sound");
        var off = view.Page<SoundPage>("Sound");
        Assert.False(off.ShowsModule); // No module yet: explains, never throws.
        Assert.Equal(Visibility.Visible, Find<Border>(off, "OffCard").Visibility);
        view.LeavePage();

        var endpoints = new List<LocalClip.Core.Sound.SoundEndpoint>
        {
            new("{speakers}", "Speakers", "", LocalClip.Core.Sound.SoundFlow.Output, LocalClip.Core.Sound.SoundDeviceState.Active, false, "a", true, true),
            new("{airpods}", "Headphones (AirPods Pro)", "AirPods Pro", LocalClip.Core.Sound.SoundFlow.Output,
                LocalClip.Core.Sound.SoundDeviceState.Unplugged, true, "b", false, false),
            new("{mic}", "Microphone (USB)", "", LocalClip.Core.Sound.SoundFlow.Input, LocalClip.Core.Sound.SoundDeviceState.Active, false, "c", true, true),
        };
        var snapshot = new LocalClip.App.Services.Sound.SoundSnapshot(endpoints, LocalClip.Core.Sound.SoundDeviceModel.GroupBluetooth(endpoints),
            new LocalClip.Core.Sound.EndpointLevel(0.5f, false), new LocalClip.Core.Sound.EndpointLevel(0.9f, true),
            [new LocalClip.Core.Sound.AudioAppSession(42, "Discord", 0.7f, false, false)], null);
        using var module = LocalClip.App.Services.Sound.SoundModule.CreateFixture(Dispatcher.CurrentDispatcher, () => fixture.Settings, snapshot);
        fixture.Context = new SettingsContext(fixture.Service)
        {
            LoadAudioEndpoints = _ => [],
            SoundModule = () => module,
            OpenWindowsSettings = _ => throw new InvalidOperationException("Opening the page must not open Windows Settings."),
        };
        int writesBefore = fixture.Writes;
        string before = JsonSerializer.Serialize(fixture.Settings);
        var live = fixture.View();
        live.ShowCategory("Sound");
        var sound = live.Page<SoundPage>("Sound");
        Assert.True(sound.ShowsModule);
        Assert.Equal("{speakers}", Assert.IsType<LocalClip.Core.Sound.SoundEndpoint>(Find<ComboBox>(sound, "CmbOutput").SelectedItem).Id);
        Assert.Equal("50%", Find<SettingRow>(sound, "RowOutputVolume").Help);
        Assert.Equal("Muted", Find<SettingRow>(sound, "RowInputVolume").Help);
        var bluetooth = Find<SettingsCardPanel>(sound, "BluetoothCard").Children.OfType<SettingRow>().First();
        Assert.Equal("AirPods Pro", bluetooth.Title);
        Assert.Equal("Paired, not connected", bluetooth.Help);
        var connect = Assert.IsType<Button>(bluetooth.Content);
        Assert.Equal("Connect", connect.Content);
        // A local Style of null hides the theme's implicit Button style (the unstyled system button).
        Assert.NotNull(connect.ReadLocalValue(FrameworkElement.StyleProperty));
        Assert.Equal("Discord", Find<SettingsCardPanel>(sound, "AppsList").Children.OfType<SettingRow>().Single().Title);
        Assert.True(module.HasViewers);                       // Shown: the page is a viewer of the module.
        Assert.Equal(before, JsonSerializer.Serialize(fixture.Settings)); // Presenting writes nothing.
        // Ranking a device applies at once through the service.
        Find<Button>(sound, "BtnAddPriority").RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
        Assert.Single(fixture.Settings.PreferredSoundDevices);
        live.ShowCategory("Recording");
        Assert.False(module.HasViewers);                      // Hidden: it holds nothing.
        live.LeavePage();
        Assert.Equal(writesBefore, fixture.Writes);           // Debounced; nothing written synchronously.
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
        Assert.Equal("Saved settings were damaged, so Flick restored the last good copy. " +
            "Automatic replay is paused until you review your settings.", banner.Text);
        Assert.Equal("Review", banner.ActionLabel);
        // Final review I2: the banner can't be closed, so changes held in memory are never dropped silently.
        Assert.False(banner.CanDismiss);
        fixture.Banners.Dismiss(AppSettingsService.ReviewBannerKey);
        Assert.True(fixture.Banners.Contains(AppSettingsService.ReviewBannerKey));
        // No draft: the page applies changes live, held in memory until the user keeps them.
        var view = fixture.View();
        Assert.Equal(Visibility.Visible, Find<Border>(view, "ReviewRow").Visibility);
        Assert.Equal("Not saved yet. Flick restored your settings from a backup.", Find<TextBlock>(view, "TxtReviewMessage").Text);
        Assert.Equal("Keep these settings", Find<Button>(view, "BtnKeepReviewedSettings").Content);
        var recording = view.Page<RecordingPage>("Recording");
        Find<TextBox>(recording, "TxtReplayLength").Text = "70";
        recording.CommitReplayLengthText();
        Assert.Equal(70, fixture.Settings.ReplayDurationSeconds);
        Assert.False(fixture.Service.HasPendingSave);
        fixture.Flush();
        Assert.Equal(0, fixture.Writes);
        fixture.Banners.Invoke(AppSettingsService.ReviewBannerKey); // "Review" only opens Settings.
        Assert.True(reviewOpened);
        Assert.Equal(0, fixture.Writes);
        Assert.True(fixture.Settings.RequiresExplicitSettingsSave);
        Assert.True(fixture.Banners.Contains(AppSettingsService.ReviewBannerKey));
        Find<Button>(view, "BtnKeepReviewedSettings").RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); // The explicit save.
        Assert.Equal(1, fixture.Writes);
        Assert.Equal(70, fixture.Persisted!.ReplayDurationSeconds);
        Assert.False(fixture.Settings.RequiresExplicitSettingsSave);
        Assert.False(fixture.Banners.Contains(AppSettingsService.ReviewBannerKey));
        Assert.Equal(Visibility.Collapsed, Find<Border>(view, "ReviewRow").Visibility);
        view.LeavePage();
        System.IO.Directory.Delete(directory, true);
    }

    /// <summary>
    /// The review hold stops game automation and background replay. It isn't a saved field, so
    /// the shell's settings diff sees no change when "Keep these settings" clears it: the view
    /// model re-arms on the service's ReviewCompleted, and the game timer runs again at once.
    /// </summary>
    private static void KeepingReviewedSettingsRearmsGameAutomation()
    {
        const BindingFlags hidden = BindingFlags.Instance | BindingFlags.NonPublic;
        string directory = Path.Combine(Path.GetTempPath(), "Flick-settings-tests", Guid.NewGuid().ToString("N"));
        var good = AppSettings.CreateDefault();
        good.OriginalsFolder = Path.Combine(directory, "Originals");
        good.ExportsFolder = Path.Combine(directory, "Exports");
        good.TempFolder = Path.Combine(directory, "Temp");
        foreach (string folder in new[] { good.OriginalsFolder, good.ExportsFolder, good.TempFolder })
            System.IO.Directory.CreateDirectory(folder);
        good.AutoStartReplayForGames = true;
        good.ShowClipSavedOverlay = false;
        good.PlayClipSavedSound = false;
        good.FailureSoundEnabled = false;
        string file = Path.Combine(directory, "settings.json");
        File.WriteAllText(DurableJson.BackupPath(file), JsonSerializer.Serialize(good));
        File.WriteAllText(file, "{ torn");
        var recovered = AppSettings.LoadExistingFile(file);
        Assert.True(recovered.RequiresExplicitSettingsSave);
        Assert.True(recovered.AutoStartReplayForGames);
        // An isolated metadata root also isolates the view model's settings file.
        var vm = (MainViewModel)(typeof(MainViewModel).GetConstructor(hidden, null, [typeof(AppSettings), typeof(string)], null)
            ?? throw new InvalidOperationException("Owned MainViewModel(AppSettings, metadataDirectory) constructor is missing."))
            .Invoke([recovered, Path.Combine(directory, "Metadata")]);
        void StopTimers()
        {
            foreach (var field in typeof(MainViewModel).GetFields(hidden))
                if (field.GetValue(vm) is DispatcherTimer timer) timer.Stop();
        }
        StopTimers();
        var gameTimerField = typeof(MainViewModel).GetField("_gameTimer", hidden)
            ?? throw new InvalidOperationException("MainViewModel._gameTimer is missing.");
        bool GameTimerRunning() => gameTimerField.GetValue(vm) is DispatcherTimer { IsEnabled: true };
        SettingsView? view = null;
        try
        {
            // Owned seams: an isolated suppression file (never the real profile) and an inert tick
            // (no foreground probe, no helper start). The timer itself is the production one.
            (typeof(MainViewModel).GetField("_gameSuppressionStore", hidden)
                ?? throw new InvalidOperationException("MainViewModel._gameSuppressionStore is missing."))
                .SetValue(vm, new GameSuppressionStore(Path.Combine(directory, "game-replay-state.json")));
            vm.DiagnosticReservationAllowed = () => false;
            // Startup under the hold: automation stays stopped and the shell says "Review Settings".
            Task startup = vm.ApplyGameDetectionPreferencesAsync();
            PumpUntil(() => startup.IsCompleted);
            Assert.True(startup.IsCompletedSuccessfully);
            Assert.False(GameTimerRunning());
            Assert.Equal("Review Settings", vm.ReplayWaitingText);
            var raised = new List<string?>();
            vm.PropertyChanged += (_, args) => raised.Add(args.PropertyName);
            view = new SettingsView(new SettingsContext(vm.SettingsService)
            {
                LoadAudioEndpoints = _ => [],
                ApplyWindowsStartup = (_, _) => throw new InvalidOperationException("No startup change."),
                ReadWindowsStartupStatus = _ => new WindowsStartupStatus(WindowsStartupRegistrationState.Registered, "Owned fixture"),
                PickFolder = (_, _) => null,
                PickGameExecutable = () => null,
            });
            Assert.Equal(Visibility.Visible, Find<Border>(view, "ReviewRow").Visibility);
            Find<Button>(view, "BtnKeepReviewedSettings").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.False(vm.Settings.RequiresExplicitSettingsSave);
            Assert.Contains(nameof(MainViewModel.ReplayWaitingText), raised);
            // No restart and no game-detection edit: Keep alone re-arms automatic replay.
            PumpUntil(GameTimerRunning);
            Assert.NotEqual("Review Settings", vm.ReplayWaitingText);
            Assert.Equal("Waiting for a game.", vm.GameDetectionStatus);
        }
        finally
        {
            view?.LeavePage();
            StopTimers();
            vm.Dispose();
            StopTimers();
            try { System.IO.Directory.Delete(directory, true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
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

        // Detected games: history plus library games, each with a Record toggle (off ignores it).
        var detected = Find<ItemsControl>(games, "DetectedGamesList").ItemsSource!.Cast<DetectedGameItem>().ToList();
        Assert.Equal(["Counter-Strike 2", "Valorant"], detected.Select(item => item.Name));
        Assert.All(detected, item => Assert.True(item.Recorded));
        Assert.True(games.SetIgnored("cs2.exe", true));
        Assert.Equal(["cs2.exe"], fixture.Settings.IgnoredGameExes);
        var ignored = Find<ItemsControl>(games, "DetectedGamesList").ItemsSource!.Cast<DetectedGameItem>().First();
        Assert.True(ignored.Ignored);
        Assert.False(ignored.Recorded);
        Assert.EndsWith(" · ignored", ignored.Help);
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
        // No drive size in this fixture, so the slider tops out at the 200 GB default cap;
        // 147 snaps to the 10 GB step.
        Assert.Equal(200, Find<Slider>(storage, "SldCapGb").Maximum);
        Find<Slider>(storage, "SldCapGb").Value = 147;
        Assert.True(Wait(storage.CommitCapAsync()));
        Assert.Equal(150, fixture.Settings.StorageCapGb);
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
            // The view is never shown in a window, so IsVisible is false; use Visibility up the tree.
            var rows = Descendants<SettingRow>(page).Where(row => IsShownWithin(row, page)).ToList();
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
        // Ruling: toasts without actions are layered and click-through; toasts with actions use Acrylic.
        Assert.True(toast.AllowsTransparency);
        Assert.False(toast.IsAcrylicWindow);
        var acrylic = new LocalClip.App.Views.ToastOverlayWindow(acrylic: true);
        try
        {
            Assert.True(acrylic.IsAcrylicWindow);
            Assert.False(acrylic.AllowsTransparency); // A DWM backdrop needs a non-layered window.
        }
        finally { acrylic.Close(); }
    }

    /// <summary>Review R1: turning the limit on or lowering it applies now, after one confirmation when clips would go.</summary>
    private static void StorageLimitAsksBeforeMovingClipsAndAppliesAtOnce()
    {
        using var fixture = new Fixture();
        const long gb = 1024L * 1024 * 1024;
        var doomed = new List<ClipMetadata> { new() { FileSizeBytes = 3 * gb }, new() { FileSizeBytes = gb, ExportedFileSizeBytes = gb / 5 } };
        var prompts = new List<string>();
        bool confirm = false;
        int applied = 0;
        var plannedSizes = new List<int>();
        fixture.Context = new SettingsContext(fixture.Service)
        {
            LoadAudioEndpoints = _ => [],
            PlanCap = capGb => { plannedSizes.Add(capGb); return Task.FromResult<IReadOnlyList<ClipMetadata>>(capGb < 300 ? doomed : []); },
            ConfirmCapRemoval = message => { prompts.Add(message); return confirm; },
            ApplyCapNow = () => { applied++; return Task.FromResult(StorageCapResult.None); },
        };
        var view = fixture.View();
        view.ShowCategory("Storage");
        var storage = view.Page<StoragePage>("Storage");
        var toggle = Find<CheckBox>(storage, "ChkStorageCap");
        // Cancel puts the switch back and moves nothing.
        toggle.IsChecked = true;
        PumpUntil(() => prompts.Count == 1);
        Assert.Equal("Move 2 clips · 4.2 GB to the Recycle Bin?", prompts[0]);
        PumpUntil(() => toggle.IsChecked == false);
        Assert.False(fixture.Settings.StorageCapEnabled);
        Assert.Equal(0, applied);
        // Confirming applies the limit and runs the cap at once.
        confirm = true;
        toggle.IsChecked = true;
        PumpUntil(() => applied == 1);
        Assert.True(fixture.Settings.StorageCapEnabled);
        Assert.Equal(200, fixture.Settings.StorageCapGb);
        // Raising the limit removes nothing: no question, it just applies. This fixture has no
        // StorageService, so give the slider the range a measured 1 TB drive gets
        // (StoragePresentation.CapMaximumGb); unmeasured, it stops at the current 200 GB cap.
        Find<Slider>(storage, "SldCapGb").Maximum = StoragePresentation.CapMaximumGb(1000L * 1024 * 1024 * 1024, 200);
        Find<Slider>(storage, "SldCapGb").Value = 400;
        Assert.True(Wait(storage.CommitCapAsync()));
        Assert.Equal(400, fixture.Settings.StorageCapGb);
        Assert.Equal(2, prompts.Count);
        // Lowering asks once (pointer release), and Cancel restores the slider and the setting.
        confirm = false;
        Find<Slider>(storage, "SldCapGb").Value = 250;
        Assert.False(Wait(storage.CommitCapAsync()));
        Assert.Equal(3, prompts.Count);
        Assert.Equal(400, fixture.Settings.StorageCapGb);
        Assert.Equal(400, Find<Slider>(storage, "SldCapGb").Value);
        Assert.Equal(TimeSpan.FromMilliseconds(600), StoragePage.CapKeyboardSettle);
        view.LeavePage();
    }

    /// <summary>Review fold-in: opening every page with old or unusual settings never writes or changes them.</summary>
    private static void OpeningEveryPageWithLegacySettingsWritesNothing()
    {
        using var fixture = new Fixture(settings =>
        {
            settings.AudioMode = "Separated";
            settings.GameAudioSource = new AudioProcessIdentity(42, 123, @"C:\Synthetic\game.exe", "Generated game");
            settings.SystemAudioDeviceId = "unplugged-output";
            settings.MicrophoneDeviceId = "unplugged-mic";
            settings.DiscordTargetSizeMb = 37;                   // Custom size.
            settings.ClipSavedSoundTone = "Custom";
            settings.ClipSavedSoundPath = @"Z:\missing.wav";    // Missing file.
            settings.MaskedWebhookUrl = "not-dpapi";             // Unreadable here.
            settings.StorageCapGb = 205;                         // Off the slider's steps.
            settings.ReplayDurationSeconds = 47;                 // Off the slider's ticks.
            settings.ExtraSaveHotkeys = [new() { Chord = "", Seconds = 33 }];
            settings.GameDetectionEnabled = true;
            settings.ApprovedGameProfiles = [new ApprovedGameProfile { Id = Guid.NewGuid(), Enabled = true, Name = "Old game",
                ExecutablePath = @"C:\Games\Old\old.exe", QualityPreset = "Light", ReplayDurationSeconds = 90 }];
            settings.IgnoredGameExes = ["cs2.exe"];
            RecordingProfiles.TryApply(RecordingProfiles.Light, settings);
        });
        fixture.Context = new SettingsContext(fixture.Service)
        {
            LoadAudioEndpoints = _ => [],
            ReadWindowsStartupStatus = _ => new WindowsStartupStatus(WindowsStartupRegistrationState.Registered, "Owned fixture"),
            ApplyWindowsStartup = (_, _) => throw new InvalidOperationException("Opening a page must not touch startup."),
        };
        string before = JsonSerializer.Serialize(fixture.Settings);
        var view = fixture.View();
        foreach (string category in SettingsView.Categories)
        {
            view.ShowCategory(category);
            if (category == "Audio") PumpUntil(() => Find<Button>(view.CurrentPage!, "BtnRefreshAudioDevices").IsEnabled);
            Assert.False(fixture.Service.HasPendingSave, category + " scheduled a save just by opening.");
            Assert.Equal(before, JsonSerializer.Serialize(fixture.Settings));
        }
        Assert.Equal(SharingPage.UnreadableWebhook, Find<SettingRow>(view.Page<SharingPage>("Sharing"), "RowWebhookUrl").Error);
        view.LeavePage();
        fixture.Flush();
        Assert.Equal(0, fixture.Writes);
    }

    /// <summary>Main's audio persistence intents: picks made during a pending refresh stay; a device pick never records.</summary>
    private static void AudioPicksSurviveAPendingRefreshAndNeverEnableTheMicrophone()
    {
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        using var fixture = new Fixture(settings => { settings.MicrophoneDeviceId = "remembered-mic"; settings.SystemAudioDeviceId = "remembered-output"; });
        fixture.Context = new SettingsContext(fixture.Service)
        {
            LoadAudioEndpoints = flow =>
            {
                entered.Set();
                release.Wait(TimeSpan.FromSeconds(5));
                return flow == AudioEndpointFlow.Output
                    ? [new AudioEndpoint("speakers", "Speakers", false), new AudioEndpoint("headphones", "Headphones", false)]
                    : [new AudioEndpoint("usb-mic", "USB microphone", false)];
            },
        };
        var view = fixture.View();
        try
        {
            view.ShowCategory("Audio");
            var audio = view.Page<AudioPage>("Audio");
            Assert.True(entered.Wait(TimeSpan.FromSeconds(2)));
            var output = Find<ComboBox>(audio, "CmbSystemAudioDevice");
            var mic = Find<ComboBox>(audio, "CmbMicrophoneDevice");
            // Before discovery the remembered microphone is listed but unavailable: turning it on is refused.
            Assert.False(audio.SetMicrophone(true));
            Assert.Equal("Choose an available microphone first.", Find<SettingRow>(audio, "RowMicrophone").Error);
            Assert.False(fixture.Settings.EnableMicrophone);
            // The default device is a valid pick while the read is pending; it applies at once.
            output.SelectedItem = output.Items.OfType<AudioEndpointChoice>().First(choice => choice.Id == "default");
            release.Set();
            PumpUntil(() => Find<Button>(audio, "BtnRefreshAudioDevices").IsEnabled);
            // The refresh shows the newer pick, not the value from before it started.
            Assert.Equal("default", Assert.IsType<AudioEndpointChoice>(output.SelectedItem).Id);
            Assert.Equal("default", fixture.Settings.SystemAudioDeviceId);
            Assert.Equal("remembered-mic", Assert.IsType<AudioEndpointChoice>(mic.SelectedItem).Id); // Kept, not replaced.
            // Choosing a microphone device alone never turns recording on.
            mic.SelectedItem = mic.Items.OfType<AudioEndpointChoice>().First(choice => choice.Id == "usb-mic");
            Assert.Equal("usb-mic", fixture.Settings.MicrophoneDeviceId);
            Assert.False(fixture.Settings.EnableMicrophone);
            Assert.True(audio.SetMicrophone(true)); // Now available: the explicit switch records.
            Assert.True(fixture.Settings.EnableMicrophone);
        }
        finally { release.Set(); view.LeavePage(); }
    }

    /// <summary>A webhook protected on another PC can't be read here: say so, and never clear it unless the box is edited.</summary>
    private static void UnreadableWebhookIsKeptUntilReplaced()
    {
        using var fixture = new Fixture(settings => { settings.MaskedWebhookUrl = "other-pc-secret"; settings.EnableDiscordWebhook = true; });
        var view = fixture.View();
        view.ShowCategory("Sharing");
        var sharing = view.Page<SharingPage>("Sharing");
        sharing.UnprotectSecret = _ => throw new System.Security.Cryptography.CryptographicException("Not this user.");
        sharing.ProtectSecret = plain => "protected:" + plain;
        sharing.Reload();
        var row = Find<SettingRow>(sharing, "RowWebhookUrl");
        Assert.Equal("Saved webhook can't be read on this PC. Paste it again.", row.Error);
        var box = Find<PasswordBox>(sharing, "TxtWebhookUrl");
        Assert.Equal("", box.Password);
        // Leaving the empty box (LostKeyboardFocus handlers take KeyboardFocusChangedEventArgs).
        box.RaiseEvent(new KeyboardFocusChangedEventArgs(Keyboard.PrimaryDevice, Environment.TickCount, box, null)
            { RoutedEvent = UIElement.LostKeyboardFocusEvent });
        Assert.Equal("other-pc-secret", fixture.Settings.MaskedWebhookUrl);
        Assert.True(fixture.Settings.EnableDiscordWebhook);
        Assert.False(fixture.Service.HasPendingSave);
        const string webhook = "https://discord.com/api/webhooks/123456789012345678/replacement-token";
        Assert.True(sharing.SetWebhookUrl(webhook));
        Assert.Equal("protected:" + webhook, fixture.Settings.MaskedWebhookUrl);
        view.LeavePage();
    }

    /// <summary>Ruling: edits that touch the game recording now show "Applies after this game"; others apply normally.</summary>
    private static void GameEditsDuringALiveSessionWaitForTheGame()
    {
        var live = new ApprovedGameProfile { Id = Guid.NewGuid(), Enabled = true, Name = "Live game", ExecutablePath = @"C:\Games\Live\live.exe" };
        var other = new ApprovedGameProfile { Id = Guid.NewGuid(), Enabled = true, Name = "Other game", ExecutablePath = @"C:\Games\Other\other.exe" };
        using var fixture = new Fixture(settings =>
        {
            settings.AutoStartReplayForGames = true;
            settings.GameDetectionEnabled = true;
            settings.ApprovedGameProfiles = [live, other];
            settings.DetectedGames = [new DetectedGame { Name = "Live game", ExecutableName = "live.exe", ExecutablePath = live.ExecutablePath, LastSeenUtc = DateTime.UtcNow }];
        });
        var applied = GamePreferences.From(fixture.Settings);
        fixture.Context = new SettingsContext(fixture.Service)
        {
            LoadAudioEndpoints = _ => [],
            // The view model defers what touches the session (GameSessionRules); this fake mirrors it.
            ActiveGameSession = () => new LocalClip.App.ViewModels.AutomaticGameSessionInfo(live.ExecutablePath, live.Id, applied,
                GameSessionRules.Impact(applied, GamePreferences.From(fixture.Settings), live.ExecutablePath, live.Id) != GameSessionImpact.None),
        };
        var view = fixture.View();
        view.ShowCategory("Games");
        var games = view.Page<GamesPage>("Games");
        GameProfileItem Item(Guid id) => Find<ItemsControl>(games, "GameProfilesList").ItemsSource!.Cast<GameProfileItem>().Single(item => item.Id == id);
        Assert.True(games.UpdateProfile(Item(other.Id), profile => profile with { AllowMicrophone = true }, _ => { }));
        Assert.DoesNotContain("Applies after this game", Item(other.Id).Summary);
        Assert.NotEqual(GameSessionRules.AppliesAfterThisGame, Find<SettingRow>(games, "RowAutoStart").Help);
        Assert.True(games.UpdateProfile(Item(live.Id), profile => profile with { QualityPreset = "Smooth" }, _ => { }));
        Assert.Equal("Applies after this game", Item(live.Id).Summary);
        Assert.True(games.SetIgnored("live.exe", true));
        Assert.Equal("Applies after this game",
            Find<ItemsControl>(games, "DetectedGamesList").ItemsSource!.Cast<DetectedGameItem>().Single().Help);
        // An edit is never a consent widening: switching a game off and on keeps approved-game replay as it was.
        Assert.True(games.UpdateProfile(Item(other.Id), profile => profile with { Enabled = false }, _ => { }));
        Assert.True(fixture.Settings.GameDetectionEnabled);
        view.LeavePage();
    }

    private static bool Wait(Task<bool> task)
    {
        PumpUntil(() => task.IsCompleted);
        return task.GetAwaiter().GetResult();
    }

    /// <summary>True when the element and every visual ancestor up to <paramref name="root"/> are Visible.</summary>
    private static bool IsShownWithin(DependencyObject element, DependencyObject root)
    {
        for (var current = element; current != null; current = System.Windows.Media.VisualTreeHelper.GetParent(current))
        {
            if (current is UIElement { Visibility: not Visibility.Visible }) return false;
            if (ReferenceEquals(current, root)) return true;
        }
        return false;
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
