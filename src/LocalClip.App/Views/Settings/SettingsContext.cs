using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using LocalClip.App.Hotkeys;
using LocalClip.App.Services;
using LocalClip.App.ViewModels;
using LocalClip.Core.Audio;
using LocalClip.Core.Models;

namespace LocalClip.App.Views.Settings;

/// <summary>
/// Everything the Settings pages need from the running app. Every change goes through
/// <see cref="Service"/> (instant apply, spec 12); the shell reacts to its Changed event.
/// Tests build one with an isolated service and fakes, and leave <see cref="ViewModel"/> null.
/// </summary>
public sealed class SettingsContext
{
    public SettingsContext(AppSettingsService service)
    {
        Service = service ?? throw new ArgumentNullException(nameof(service));
    }

    public AppSettingsService Service { get; }
    public AppSettings Settings => Service.Current;

    /// <summary>True while a page's own change is being applied, so the view doesn't reload the page under it.</summary>
    public bool IsPageApplying { get; private set; }

    /// <summary>The pages' single write path: <see cref="AppSettingsService.TryUpdate"/>, marked as the page's own change.</summary>
    public bool TryUpdate(Action<AppSettings> change, out string error)
    {
        bool outer = IsPageApplying;
        IsPageApplying = true;
        try { return Service.TryUpdate(change, out error); }
        finally { IsPageApplying = outer; }
    }

    /// <summary>The shell's view model (capture sources, linked folders, library games). Null in isolated tests.</summary>
    public MainViewModel? ViewModel { get; init; }
    public StorageService? Storage { get; init; }

    /// <summary>Replay or a recording test owns the helper (main's _isCaptureActive callback).</summary>
    public Func<bool> IsCaptureActive { get; init; } = () => false;
    /// <summary>"Off", "Starting", "Buffering", "Armed"…, for the "Changes apply next time replay starts." note.</summary>
    public Func<string> CaptureStatus { get; init; } = () => "Off";
    public Func<Task<TargetList>>? LoadAudioSources { get; init; }
    public Func<AudioEndpointFlow, IReadOnlyList<AudioEndpoint>> LoadAudioEndpoints { get; init; } = WindowsAudioEndpointEnumerator.Enumerate;
    public Action<bool, bool> ApplyWindowsStartup { get; init; } = WindowsStartupRegistration.Apply;
    public Func<bool, WindowsStartupStatus> ReadWindowsStartupStatus { get; init; } = WindowsStartupRegistration.ReadStatus;
    /// <summary>Per-chord registration failures after the last hotkey change (Task 9's HotkeyManager results).</summary>
    public Func<IReadOnlyList<HotkeyRegistrationFailure>> HotkeyFailures { get; init; } = () => Array.Empty<HotkeyRegistrationFailure>();
    /// <summary>Games of saved clips (ClipMetadata.GameExe, GameName) for the Detected games list.</summary>
    public Func<IEnumerable<(string Exe, string Name)>> LibraryGames { get; init; } = () => [];
    /// <summary>Asks before a change stops live replay (privacy: turning the microphone off). Tests answer it.</summary>
    public Func<string, string, bool> Confirm { get; init; } = (message, title) =>
        FlickDialog.Show(message, title, System.Windows.MessageBoxButton.YesNo, System.Windows.MessageBoxImage.Warning,
            System.Windows.MessageBoxResult.No) == System.Windows.MessageBoxResult.Yes;
    /// <summary>Clears hover and playback previews; returns the bytes freed. Null hides the row.</summary>
    public Func<Task<long>>? ClearPreviews { get; init; }
    /// <summary>Clips the storage cap must never remove now (the open clip, exports in progress).</summary>
    public Func<IEnumerable<string>> CapProtectedClipIds { get; init; } = () => [];
    /// <summary>
    /// Dry run of the storage cap at a size in GB: what a pass would move to the Recycle Bin now.
    /// Defaults to <see cref="StorageService.PlanCapAsync"/> with <see cref="CapProtectedClipIds"/>.
    /// </summary>
    public Func<int, Task<IReadOnlyList<ClipMetadata>>>? PlanCap { get; init; }
    /// <summary>Applies the cap now (after the confirmation). Defaults to the storage service.</summary>
    public Func<Task<StorageCapResult>>? ApplyCapNow { get; init; }
    /// <summary>"Move {N} clips · {X} GB to the Recycle Bin?" with Move to Recycle Bin / Cancel. Tests answer it.</summary>
    public Func<string, bool> ConfirmCapRemoval { get; init; } = message =>
        FlickDialog.Confirm(message, "Storage limit", LocalClip.Core.Rules.StoragePresentation.CapRemovalConfirm,
            LocalClip.Core.Rules.StoragePresentation.CapRemovalCancel);
    /// <summary>The automatic game session recording now, if any (Games: "Applies after this game").</summary>
    public Func<AutomaticGameSessionInfo?> ActiveGameSession { get; init; } = () => null;
    /// <summary>Settings → Features: Gaming mode is active right now (a game is in front).</summary>
    public Func<bool> IsGamingModeActive { get; init; } = () => false;
    /// <summary>The running Sound module, or null while it is off (and in isolated tests).</summary>
    public Func<LocalClip.App.Services.Sound.SoundModule?> SoundModule { get; init; } = () => null;
    /// <summary>Opens Windows Settings at a page ("ms-settings:bluetooth"). Tests replace it.</summary>
    public Action<string> OpenWindowsSettings { get; init; } = uri =>
    {
        if (!uri.StartsWith("ms-settings:", StringComparison.Ordinal)) return;
        try { using var _ = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(uri) { UseShellExecute = true }); }
        catch (Exception error) when (error is System.ComponentModel.Win32Exception or InvalidOperationException) { }
    };

    public Task<IReadOnlyList<ClipMetadata>> PlanCapAsync(int capGb) =>
        PlanCap?.Invoke(capGb) ?? Storage?.PlanCapAsync(capGb, CapProtectedClipIds())
        ?? Task.FromResult<IReadOnlyList<ClipMetadata>>(Array.Empty<ClipMetadata>());

    public Task<StorageCapResult> ApplyCapNowAsync() =>
        ApplyCapNow?.Invoke() ?? Storage?.ApplyCapAsync(CapProtectedClipIds()) ?? Task.FromResult(StorageCapResult.None);

    /// <summary>Picks an .exe for "Add a game Flick missed". Tests return a path.</summary>
    public Func<string?> PickGameExecutable { get; init; } = () =>
    {
        var picker = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Choose the game's .exe", Filter = "Programs (*.exe)|*.exe", CheckFileExists = true, Multiselect = false
        };
        return picker.ShowDialog() == true ? picker.FileName : null;
    };
    /// <summary>Picks a folder (clips, exports, linked folders). Tests return a path.</summary>
    public Func<string, string, string?> PickFolder { get; init; } = (title, start) =>
    {
        using var dialog = new System.Windows.Forms.FolderBrowserDialog
        {
            Description = title, UseDescriptionForTitle = true, SelectedPath = start
        };
        return dialog.ShowDialog() == System.Windows.Forms.DialogResult.OK ? dialog.SelectedPath : null;
    };

    /// <summary>Library games from the view model's clips (exe file name and game name).</summary>
    public static IEnumerable<(string Exe, string Name)> GamesOf(IEnumerable<ClipMetadata> clips) =>
        clips.Where(clip => !string.IsNullOrWhiteSpace(clip.GameExe) && !string.IsNullOrWhiteSpace(clip.GameName)
                && !LocalClip.Core.GameDetection.DetectedGames.IsSelfExecutable(clip.GameExe))
            .Select(clip => (clip.GameExe, clip.GameName));
}
