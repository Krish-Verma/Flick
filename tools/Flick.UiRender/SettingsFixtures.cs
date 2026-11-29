using System.IO;
using System.Windows;
using System.Windows.Controls;
using LocalClip.App.Hotkeys;
using LocalClip.App.Services;
using LocalClip.App.ViewModels;
using LocalClip.App.Views.Components;
using LocalClip.App.Views.Settings;
using LocalClip.Core.Audio;
using LocalClip.Core.GameDetection;
using LocalClip.Core.Models;
using LocalClip.Core.Rules;

namespace Flick.UiRender;

internal static partial class Program
{
    /// <summary>
    /// Settings (spec 5.4): every page at wide, at the window minimum and at its full scroll height,
    /// plus the shortcut conflict errors, the storage-limit confirmation, "Applies after this game"
    /// and Audio's Advanced controls. The production SettingsView runs over an isolated copy of the
    /// fixture settings whose writer discards saves; devices, detected games and the active game
    /// session are synthetic. Replay is on, so the restart note and live meters show.
    /// </summary>
    private static void RenderSettingsFixtures(Harness h)
    {
        var vm = h.Vm;
        vm.CaptureStatus = "Armed";
        var settings = AppSettingsService.Clone(vm.Settings);
        settings.AutoStartReplayForGames = true;
        settings.GameDetectionEnabled = true;
        settings.ZeroSetupOfferPending = false;
        settings.MarkMomentHotkey = "Ctrl+Shift+F6";
        settings.RewindHotkey = "Ctrl+Shift+F7";
        settings.EnableMicrophone = true;
        settings.MicrophoneDeviceId = "{synthetic-input-1}";
        var nowUtc = DateTime.UtcNow;
        settings.DetectedGames = new()
        {
            new DetectedGame { Name = FixtureLibrary.Valorant, ExecutableName = FixtureLibrary.ValorantExe, ExecutablePath = FixtureLibrary.ValorantPath, LastSeenUtc = nowUtc.AddMinutes(-20) },
            new DetectedGame { Name = FixtureLibrary.RocketLeague, ExecutableName = FixtureLibrary.RocketLeagueExe, ExecutablePath = FixtureLibrary.RocketLeaguePath, LastSeenUtc = nowUtc.AddHours(-3) },
            new DetectedGame { Name = "Apex Legends", ExecutableName = "r5apex.exe", ExecutablePath = @"C:\Program Files (x86)\Steam\steamapps\common\Apex Legends\r5apex.exe", LastSeenUtc = nowUtc.AddDays(-2) },
        };
        settings.IgnoredGameExes = new() { "r5apex.exe" };
        var profile = new ApprovedGameProfile
        {
            Id = Guid.Parse("6d6f636b-0000-4000-8000-000000000001"), Name = FixtureLibrary.Valorant, ExecutablePath = FixtureLibrary.ValorantPath,
            Enabled = true, QualityPreset = RecordingProfiles.Smooth, ReplayDurationSeconds = 60, AllowMicrophone = false
        };
        settings.ApprovedGameProfiles = new() { profile };
        // Settings → Features: Sound & Bluetooth on (synthetic devices), Gaming mode on and waiting.
        settings.SoundModuleEnabled = true;
        settings.GamingModeEnabled = true;
        settings.MicMuteHotkey = "Ctrl+Alt+M";
        settings.PreferredSoundDevices = new()
        {
            new LocalClip.Core.Sound.PreferredSoundDevice { Id = "{out-airpods}", Name = "Headphones (AirPods Pro)", Flow = LocalClip.Core.Sound.SoundFlow.Output },
            new LocalClip.Core.Sound.PreferredSoundDevice { Id = "{out-speakers}", Name = "Speakers (Realtek Audio)", Flow = LocalClip.Core.Sound.SoundFlow.Output },
        };

        var service = new AppSettingsService(settings, Path.Combine(h.Fixtures, "settings-render.json"), null, reviewedSave: _ => { });
        var soundModule = LocalClip.App.Services.Sound.SoundModule.CreateFixture(h.Main.Dispatcher, () => service.Current, FixtureSoundSnapshot());
        var sound = new AppSettingsServiceHandle(service, soundModule);
        var hotkeyFailures = new List<HotkeyRegistrationFailure>();
        AutomaticGameSessionInfo? session = null;
        var capPlan = h.Lib.Clips.Where(clip => !clip.IsFavorite).OrderBy(clip => clip.CreatedAt).Take(3).ToList();
        var context = new SettingsContext(service)
        {
            ViewModel = vm,
            Storage = vm.StorageService,
            IsCaptureActive = () => true,
            CaptureStatus = () => "Armed",
            LoadAudioSources = null,
            LoadAudioEndpoints = flow => flow == AudioEndpointFlow.Output
                ? [new AudioEndpoint("{synthetic-output-1}", "Speakers (Synthetic Audio)", true), new AudioEndpoint("{synthetic-output-2}", "Headphones (Synthetic USB)", false)]
                : [new AudioEndpoint("{synthetic-input-1}", "Microphone (Synthetic USB)", true)],
            ApplyWindowsStartup = (_, _) => throw new InvalidOperationException("Render fixtures never change Windows startup."),
            ReadWindowsStartupStatus = _ => new WindowsStartupStatus(WindowsStartupRegistrationState.MissingOrStale, "Synthetic fixture: not read."),
            HotkeyFailures = () => hotkeyFailures,
            LibraryGames = () => SettingsContext.GamesOf(vm.AllClips),
            Confirm = (_, _) => false,
            ClearPreviews = () => Task.FromResult(0L),
            CapProtectedClipIds = () => [],
            PlanCap = _ => Task.FromResult<IReadOnlyList<ClipMetadata>>(capPlan),
            ApplyCapNow = () => throw new InvalidOperationException("The storage-limit fixture always cancels."),
            ActiveGameSession = () => session,
            PickGameExecutable = () => null,
            PickFolder = (_, _) => null,
            SoundModule = () => sound.Enabled ? soundModule : null,
            IsGamingModeActive = () => false,
            OpenWindowsSettings = _ => { },
        };
        var view = new SettingsView(context);
        try
        {
            h.Call("ShowWorkspacePage", view);
            Require(h.Content() == "Settings", "The Settings view did not open in the shell.");
            int number = 230;
            // Sound and Features render after the original pages so earlier file numbers stay stable.
            foreach (string category in SettingsView.Categories.Where(category => category is not ("Sound" or "Features")))
            {
                int first = number;
                number += 3;
                Attempt("Settings " + category, () => RenderSettingsPage(h, view, category, first));
            }

            // Shortcuts: "Already used by Save clip" (Flick's own) and "… is used by another app" (registration).
            Attempt("Settings shortcut conflicts", () =>
            {
                hotkeyFailures.Add(new HotkeyRegistrationFailure("Mark moment", settings.MarkMomentHotkey, HotkeyFailureKind.InUse,
                    settings.MarkMomentHotkey + " is used by another app."));
                ShowSettingsPage(h, view, "Shortcuts");
                var shortcuts = view.Page<ShortcutsPage>("Shortcuts");
                Require(!shortcuts.Record(SettingsPresentation.RewindSlot, settings.SaveReplayHotkey), "A conflicting chord was accepted.");
                Require(Part<SettingRow>(shortcuts, "RowRewind").HasError && Part<SettingRow>(shortcuts, "RowMarkMoment").HasError,
                    "The shortcut errors did not show inline.");
                Render(h, "254-settings-shortcuts-conflict.png", WideWidth, WideHeight,
                    $"Settings → Shortcuts with inline Danger errors: Rewind 'Already used by Save clip' and Mark moment " +
                    $"'{settings.MarkMomentHotkey} is used by another app. Pick a different shortcut.'");
            });
            hotkeyFailures.Clear();
            view.Page<ShortcutsPage>("Shortcuts").Reload();

            // Storage: turning the limit on asks first when clips would go (synthetic plan; cancelled).
            Attempt("Settings storage-limit confirmation", () =>
            {
                ShowSettingsPage(h, view, "Storage");
                var storage = view.Page<StoragePage>("Storage");
                var capRow = Part<SettingRow>(storage, "RowStorageCap");
                string prompt = StoragePresentation.CapRemovalPrompt(capPlan.Count, StoragePresentation.RemovalBytes(capPlan));
                RenderDialog(h, "255-settings-storage-limit-confirm.png", WideWidth, WideHeight, StoragePresentation.CapRemovalCancel,
                    $"Settings → Storage with the storage-limit confirmation: '{prompt}' with Move to Recycle Bin and Cancel " +
                    "(synthetic plan of the 3 oldest non-favorite clips; cancelled, nothing moved).",
                    () => _ = storage.ProposeCapAsync(true, 50, capRow));
                Require(!service.Current.StorageCapEnabled, "Cancelling the storage-limit confirmation changed the setting.");
            });

            // Games: edits that touch the game recording now wait for it ("Applies after this game").
            Attempt("Settings applies after this game", () =>
            {
                var applied = AppSettingsService.Clone(settings);
                applied.GameDetectionEnabled = !settings.GameDetectionEnabled;
                applied.ApprovedGameProfiles = new() { profile with { QualityPreset = RecordingProfiles.Balanced, ReplayDurationSeconds = 30 } };
                session = new AutomaticGameSessionInfo(FixtureLibrary.ValorantPath, profile.Id, GamePreferences.From(applied), PreferencesDeferred: true);
                ShowSettingsPage(h, view, "Games");
                RenderSettingsFull(h, view, "256-settings-games-applies-after-this-game.png",
                    "Settings → Games while Valorant records automatically: the master and 'Only games I add' rows and Valorant's per-game summary read " +
                    "'Applies after this game'; Apex Legends is ignored.");
            });
            session = null;
            view.Page<GamesPage>("Games").Reload();

            Attempt("Settings audio advanced", () =>
            {
                ShowSettingsPage(h, view, "Audio");
                var audio = view.Page<AudioPage>("Audio");
                Part<Expander>(audio, "AudioAdvanced").IsExpanded = true;
                audio.SetLevels(-12f, -18f, -30f);
                RenderSettingsFull(h, view, "257-settings-audio-advanced.png",
                    "Settings → Audio with Advanced open (capture mode, game and voice app, playback device) and live levels (synthetic).");
            });

            RenderSoundFixtures(h, view, sound);
        }
        finally
        {
            view.LeavePage();
            h.Call("ReturnToClipWorkspace");
            soundModule.Dispose();
            service.Dispose();
        }
    }

    /// <summary>One page at wide, at the window minimum and at its full height.</summary>
    private static void RenderSettingsPage(Harness h, SettingsView view, string category, int number)
    {
        ShowSettingsPage(h, view, category);
        string name = category.ToLowerInvariant();
        Render(h, $"{number}-settings-{name}-wide.png", WideWidth, WideHeight,
            $"Settings → {category} at {WideWidth}x{WideHeight}: section list, Display title, lede and the first groups of setting rows.");
        Render(h, $"{number + 1}-settings-{name}-minimum.png", MinimumWidth(h), MinimumHeight(h),
            $"Settings → {category} at the window minimum ({MinimumWidth(h)}x{MinimumHeight(h)}).");
        RenderSettingsFull(h, view, $"{number + 2}-settings-{name}-full.png",
            $"Settings → {category}, the whole page at {WideWidth} wide (window grown to the page's scroll height), down to Restore defaults.");
    }

    /// <summary>One image or state: a failure is recorded and the remaining Settings images still render.</summary>
    private static void Attempt(string label, Action action)
    {
        try { action(); }
        catch (Exception error) { Fail(label + ": " + Unwrap(error)); }
    }

    private static void ShowSettingsPage(Harness h, SettingsView view, string category)
    {
        view.ShowCategory(category);
        Require(view.CurrentCategory == category, "Settings did not open " + category);
        var page = view.CurrentPage!;
        // Device lists and storage measuring run off the UI thread; wait for them (bounded).
        if (page is AudioPage audio)
        {
            PumpUntil(() => Part<SettingRow>(audio, "RowAudioDevices").Help != "Finding devices…", h.Main.Dispatcher, 5);
            audio.SetLevels(-12f, -18f, -30f);
        }
        if (page is StoragePage storage && !PumpUntil(() => Part<TextBlock>(storage, "TxtFreeNote").Text != "Measuring…", h.Main.Dispatcher, 10))
            Fail("Storage measuring did not finish within 10 s; the Storage images show the skeleton.");
        DrainDispatcherThroughContextIdle(h.Main.Dispatcher);
    }

    /// <summary>The page's whole height: the viewport grows by what its scroller still hides.</summary>
    private static void RenderSettingsFull(Harness h, SettingsView view, string file, string shows)
    {
        SettleShell(h, WideWidth, WideHeight);
        var scroll = Part<ScrollViewer>(view, "SettingsScroll");
        scroll.ScrollToTop();
        SettleLayout(h.Root, WideWidth, WideHeight);
        double hidden = Math.Max(0, scroll.ExtentHeight - scroll.ViewportHeight);
        int height = (int)Math.Min(6000, Math.Ceiling(WideHeight + hidden));
        Render(h, file, WideWidth, height, shows);
    }
}
