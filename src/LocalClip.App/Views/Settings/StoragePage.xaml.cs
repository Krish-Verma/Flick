using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using LocalClip.App.Services;
using LocalClip.App.Views.Components;
using LocalClip.Core.Models;
using LocalClip.Core.Rules;
using LocalClip.Core.Storage;
using Brush = System.Windows.Media.Brush;

namespace LocalClip.App.Views.Settings;

/// <summary>One legend entry under the storage bar.</summary>
public sealed class StorageLegendItem
{
    public StorageLegendItem(string label, Brush swatch, string value, bool loading)
    {
        Label = label; Swatch = swatch; Value = value; Loading = loading;
    }

    public string Label { get; }
    public Brush Swatch { get; }
    public string Value { get; }
    public bool Loading { get; }
    public Visibility ValueVisibility => Loading ? Visibility.Collapsed : Visibility.Visible;
    public Visibility SkeletonVisibility => Loading ? Visibility.Visible : Visibility.Collapsed;
}

/// <summary>One linked folder (indexed in place, never managed).</summary>
public sealed class LinkedFolderItem
{
    public LinkedFolderItem(ConnectedClipFolder folder, int clips, bool showDivider)
    {
        Folder = folder; Clips = clips; ShowDivider = showDivider;
    }

    public ConnectedClipFolder Folder { get; }
    public int Clips { get; }
    public bool ShowDivider { get; }
    public string Name => string.IsNullOrWhiteSpace(Folder.DisplayName) ? Folder.Path : Folder.DisplayName;
    public string Help => Folder.IsAvailable
        ? $"{Folder.Path} · {(Clips == 1 ? "1 clip" : Clips + " clips")}, indexed, not managed"
        : $"{Folder.Path} · unavailable, the link is kept";
    public string RescanLabel => "Rescan " + Name;
    public string UnlinkLabel => "Unlink " + Name;
}

/// <summary>
/// Settings → Storage (spec 5.4): the drive bar and legend (measured off the UI thread, with
/// a skeleton meanwhile), the clips and exports folders, linked folders inline (the old
/// Connected folders page), the storage limit with its warning, and Clear cache.
/// </summary>
public partial class StoragePage : SettingsPage
{
    private CancellationTokenSource? _measure;
    private System.Windows.Threading.DispatcherTimer? _capKeyTimer;
    private bool _capBusy;
    /// <summary>Keyboard steps on the cap slider settle for this long before one confirmation.</summary>
    public static readonly TimeSpan CapKeyboardSettle = TimeSpan.FromMilliseconds(600);
    private StorageBreakdown? _breakdown;
    /// <summary>The cap's own view of usage (known clips only), measured with the breakdown.</summary>
    private StorageCapPlan? _capPlan;

    public StoragePage() => InitializeComponent();

    public override string PageKey => SettingsPageDefaults.Storage;

    protected override string RestoreDefaultsMessage =>
        "Use the default clips and exports folders and turn the storage limit off? Existing clips stay where they are.";

    protected override void Populate()
    {
        RowOriginalsFolder.Help = S.OriginalsFolder;
        RowExportsFolder.Help = S.ExportsFolder;
        RowOriginalsFolder.Error = "";
        RowExportsFolder.Error = "";
        ChkStorageCap.IsChecked = S.StorageCapEnabled;
        RowCapSize.IsEnabled = S.StorageCapEnabled;
        SldCapGb.Maximum = StoragePresentation.CapMaximumGb(_breakdown?.DriveTotalBytes ?? 0, S.StorageCapGb);
        SldCapGb.Value = Math.Clamp(S.StorageCapGb, StoragePresentation.CapMinimumGb, (int)SldCapGb.Maximum);
        TxtCapGb.Text = StoragePresentation.FormatBytes(StorageAlerts.CapBytes(S.StorageCapGb));
        RowClearPreviews.Visibility = Context.ClearPreviews == null ? Visibility.Collapsed : Visibility.Visible;
        PopulateFolders();
        PresentUsage();
    }

    private void PopulateFolders()
    {
        var vm = Context.ViewModel;
        LinkedFoldersGroup.Visibility = vm == null ? Visibility.Collapsed : Visibility.Visible;
        if (vm == null) return;
        var clips = vm.AllClips;
        var folders = vm.ConnectedFolders.ToList();
        FolderList.ItemsSource = folders.Select((folder, index) => new LinkedFolderItem(folder,
            clips.Count(clip => string.Equals(clip.ConnectedFolderId, folder.Id, StringComparison.Ordinal)), index > 0)).ToList();
        FolderList.Visibility = folders.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        RowAddFolder.Help = folders.Count == 0
            ? "Index MP4 and MKV clips you already have. They stay where they are."
            : StoragePresentation.LinkedFoldersSummary(folders.Count, clips.Count(clip => clip.IsImported));
        TxtImportStatus.Text = vm.ImportStatusText;
        BtnCancelScan.Visibility = vm.IsImporting ? Visibility.Visible : Visibility.Collapsed;
        ImportStatusRow.Visibility = vm.IsImporting || !string.IsNullOrWhiteSpace(vm.ImportStatusText)
            ? Visibility.Visible : Visibility.Collapsed;
        BtnAddFolder.IsEnabled = !vm.IsImporting;
    }

    protected override void OnAttached()
    {
        if (Context.ViewModel is { } vm) vm.PropertyChanged += ViewModel_PropertyChanged;
    }

    private void ViewModel_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (!IsShown || e.PropertyName is not ("ImportStatusText" or "IsImporting")) return;
        if (Dispatcher.CheckAccess()) PopulateFolders();
        else Dispatcher.BeginInvoke(new Action(PopulateFolders));
    }

    protected override void OnShown() => _ = MeasureAsync();

    protected override void OnHidden()
    {
        _capKeyTimer?.Stop();
        _measure?.Cancel();
        _measure = null;
    }

    public override void Leave()
    {
        base.Leave();
        _capKeyTimer?.Stop();
        if (Context.ViewModel is { } vm)
        {
            vm.PropertyChanged -= ViewModel_PropertyChanged;
            if (vm.IsImporting) vm.CancelImport(); // Leaving cancels only the folder scan.
        }
    }

    /// <summary>Measures the folders off the UI thread; the bar shows a skeleton until it returns.</summary>
    public async Task MeasureAsync()
    {
        var storage = Context.Storage;
        if (storage == null) { PresentUsage(); return; }
        _measure?.Cancel();
        var cancellation = new CancellationTokenSource();
        _measure = cancellation;
        _breakdown = null;
        PresentUsage();
        try
        {
            var breakdown = await storage.MeasureAsync(cancellation.Token);
            if (!ReferenceEquals(_measure, cancellation)) return;
            var plan = await storage.PlanAsync(S.StorageCapGb, cancellationToken: cancellation.Token);
            if (!ReferenceEquals(_measure, cancellation)) return;
            _breakdown = breakdown;
            _capPlan = plan;
            Reload();
        }
        catch (OperationCanceledException) { }
        catch (Exception error)
        {
            if (ReferenceEquals(_measure, cancellation)) TxtFreeNote.Text = "Couldn't measure the clips drive. " + error.Message;
        }
    }

    private void PresentUsage()
    {
        bool loading = _breakdown == null;
        var breakdown = _breakdown ?? default;
        var segments = StoragePresentation.Segments(breakdown);
        UsageBar.IsLoading = loading;
        UsageBar.Segments = loading ? null : segments;
        UsageLegend.ItemsSource = segments.Select(segment => new StorageLegendItem(segment.Label,
            StorageBar.BrushFor(this, segment.Key), StoragePresentation.FormatBytes(segment.Bytes), loading)).ToList();
        TxtSpaceHeading.Text = loading ? "Space used" : StoragePresentation.Heading(breakdown);
        TxtFreeNote.Text = loading ? (Context.Storage == null ? "Storage use isn't available here." : "Measuring…")
            : StoragePresentation.FreeNote(breakdown);
        if (!loading)
            AutomationPropertiesHelper.SetName(UsageBar, string.Join(", ", segments.Select(s => s.Label + " " + StoragePresentation.FormatBytes(s.Bytes))));
        PresentCap();
    }

    /// <summary>
    /// "Currently X of Y" and the unreachable-cap warning use the cap's own figures (Flick clips in
    /// the clips folder and their exports), so the page says exactly what a cap pass would do.
    /// </summary>
    private void PresentCap()
    {
        var plan = _breakdown == null ? null : _capPlan;
        long used = plan?.UsedBytes ?? -1;
        RowCapSize.Help = used >= 0 ? StoragePresentation.CapUsage(used, S.StorageCapGb) : "Clips and exports together.";
        TxtCapGb.SetResourceReference(ForegroundProperty, S.StorageCapEnabled ? "Flick.Brush.Text1" : "Flick.Brush.TextMuted");
        long cap = StorageAlerts.CapBytes(S.StorageCapGb);
        bool warn = S.StorageCapEnabled && plan != null && !StorageCapPlan.IsReachable(plan.UsedBytes, plan.MinimumReachableBytes, cap);
        CapWarning.Visibility = warn ? Visibility.Visible : Visibility.Collapsed;
        TxtCapWarning.Text = warn ? StoragePresentation.CapWarning(plan!.MinimumReachableBytes) : "";
    }

    private async void StorageCap_Changed(object sender, RoutedEventArgs e)
    {
        if (Loading) return;
        bool enabled = ChkStorageCap.IsChecked == true;
        if (enabled == S.StorageCapEnabled) return;
        if (enabled) await ProposeCapAsync(true, S.StorageCapGb, RowStorageCap);
        else
        {
            Apply(settings => settings.StorageCapEnabled = false, RowStorageCap);
            RowCapSize.IsEnabled = false;
            PresentCap();
        }
    }

    private void CapSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (Loading || TxtCapGb == null) return;
        TxtCapGb.Text = StoragePresentation.FormatBytes(StorageAlerts.CapBytes(StoragePresentation.SnapCapGb(e.NewValue)));
        // Keyboard steps confirm once, 600 ms after the last one; never one dialog per tick.
        if (SldCapGb.IsKeyboardFocusWithin && Mouse.LeftButton != MouseButtonState.Pressed)
        {
            _capKeyTimer ??= new System.Windows.Threading.DispatcherTimer(CapKeyboardSettle,
                System.Windows.Threading.DispatcherPriority.Input, (_, _) => { _capKeyTimer!.Stop(); _ = CommitCapAsync(); }, Dispatcher);
            _capKeyTimer.Stop();
            _capKeyTimer.Start();
        }
    }

    /// <summary>Pointer released on the slider: confirm the size once.</summary>
    private void CapSlider_Commit(object sender, RoutedEventArgs e)
    {
        _capKeyTimer?.Stop();
        _ = CommitCapAsync();
    }

    /// <summary>The slider's size: applies at once, or asks first when it would remove clips now.</summary>
    public async Task<bool> CommitCapAsync()
    {
        if (Loading) return false;
        int gb = StoragePresentation.SnapCapGb(SldCapGb.Value);
        if (gb == S.StorageCapGb) return true;
        if (!S.StorageCapEnabled)
        {
            bool applied = Apply(settings => settings.StorageCapGb = gb, RowCapSize);
            PresentCap();
            return applied;
        }
        return await ProposeCapAsync(true, gb, RowCapSize);
    }

    /// <summary>
    /// Task 12 review R1: turning the limit on or lowering it applies now. A dry run with the same
    /// planner and protected clips finds what would go; if anything would, "Move {N} clips · {X} GB
    /// to the Recycle Bin?" asks first. Confirming moves them at once; Cancel puts the switch or
    /// slider back. When nothing would be removed the change just applies.
    /// </summary>
    public async Task<bool> ProposeCapAsync(bool enabled, int gb, SettingRow row)
    {
        if (_capBusy) { Reload(); return false; }
        _capBusy = true;
        try
        {
            row.Error = "";
            IReadOnlyList<ClipMetadata> plan;
            try { plan = await Context.PlanCapAsync(gb); }
            catch (Exception error)
            {
                Reload();
                row.Error = "Couldn't check what the limit would remove. " + error.Message;
                return false;
            }
            if (plan.Count > 0 && !Context.ConfirmCapRemoval(
                    StoragePresentation.CapRemovalPrompt(plan.Count, StoragePresentation.RemovalBytes(plan))))
            {
                Reload(); // Cancel: the switch or slider goes back.
                return false;
            }
            if (!Apply(settings => { settings.StorageCapEnabled = enabled; settings.StorageCapGb = gb; }, row))
            {
                string error = row.Error;
                Reload();
                row.Error = error;
                return false;
            }
            if (plan.Count > 0)
            {
                try
                {
                    var result = await Context.ApplyCapNowAsync();
                    if (result.KeptClips.Count > 0)
                        row.Error = "Some clips couldn't be moved to the Recycle Bin, so they were kept.";
                }
                catch (Exception error) { row.Error = "Some clips couldn't be moved. " + error.Message; }
            }
            string kept = row.Error;
            Reload();
            row.Error = kept;
            if (IsShown) _ = MeasureAsync();
            return true;
        }
        finally { _capBusy = false; }
    }

    private void OpenFolder_Click(object sender, RoutedEventArgs e)
    {
        bool originals = Equals((sender as FrameworkElement)?.Tag, "originals");
        string folder = originals ? S.OriginalsFolder : S.ExportsFolder;
        var row = originals ? RowOriginalsFolder : RowExportsFolder;
        if (!Directory.Exists(folder))
        {
            row.Error = "This folder doesn't exist yet. Flick creates it with the next clip.";
            return;
        }
        try { Process.Start(new ProcessStartInfo("explorer.exe", "\"" + folder + "\"") { UseShellExecute = true }); }
        catch (Exception error) { row.Error = "Couldn't open the folder. " + error.Message; }
    }

    private void ChangeFolder_Click(object sender, RoutedEventArgs e)
    {
        bool originals = Equals((sender as FrameworkElement)?.Tag, "originals");
        string? chosen = Context.PickFolder(originals ? "Choose a folder for saved clips" : "Choose a folder for Discord exports",
            originals ? S.OriginalsFolder : S.ExportsFolder);
        if (chosen != null) ChangeFolder(originals, chosen);
    }

    /// <summary>New clips (or exports) go to <paramref name="folder"/>. Both must be separate, full paths.</summary>
    public bool ChangeFolder(bool originals, string folder)
    {
        var row = originals ? RowOriginalsFolder : RowExportsFolder;
        row.Error = "";
        string path;
        try
        {
            if (!Path.IsPathFullyQualified(folder.Trim())) throw new ArgumentException();
            path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder.Trim()));
        }
        catch (Exception) { row.Error = "Choose a folder on a drive, like D:\\Clips."; return false; }
        bool applied = originals
            ? Apply(settings => settings.OriginalsFolder = path, row)
            : Apply(settings => settings.ExportsFolder = path, row);
        if (!applied) return false;
        try { Directory.CreateDirectory(path); }
        catch (Exception error) { row.Error = "Saved, but Flick couldn't create the folder yet. " + error.Message; }
        string kept = row.Error;
        Reload();
        row.Error = kept;
        _ = MeasureAsync();
        return true;
    }

    private async void AddFolder_Click(object sender, RoutedEventArgs e)
    {
        var vm = Context.ViewModel;
        if (vm == null) return;
        if (vm.IsImporting) { RowAddFolder.Error = "Wait for the current scan, or cancel it first."; return; }
        string? folder = Context.PickFolder("Choose a folder of clips you already have", "");
        if (folder == null) return;
        RowAddFolder.Error = "";
        try
        {
            var result = await vm.ImportFolderAsync(folder, ChkIncludeSubfolders.IsChecked == true);
            vm.RefreshConnectedFolders();
            vm.ReloadClips();
            if (result.FolderUnavailable) RowAddFolder.Error = "That folder is unavailable right now. The link is kept.";
            else if (result.TotalDiscovered == 0) RowAddFolder.Error = "No MP4 or MKV files were found there.";
        }
        catch (OperationCanceledException) { }
        catch (Exception error) { RowAddFolder.Error = "Couldn't index that folder. " + error.Message; }
        string kept = RowAddFolder.Error;
        Reload();
        RowAddFolder.Error = kept;
    }

    private async void RescanFolder_Click(object sender, RoutedEventArgs e)
    {
        var vm = Context.ViewModel;
        if (vm == null || sender is not FrameworkElement { DataContext: LinkedFolderItem item }) return;
        try { await vm.RescanConnectedFolderAsync(item.Folder.Id); vm.ReloadClips(); }
        catch (OperationCanceledException) { }
        catch (Exception error) { RowAddFolder.Error = "Rescan failed. " + error.Message; }
        PopulateFolders();
    }

    private void UnlinkFolder_Click(object sender, RoutedEventArgs e)
    {
        var vm = Context.ViewModel;
        if (vm == null || sender is not FrameworkElement { DataContext: LinkedFolderItem item }) return;
        if (vm.IsImporting) { RowAddFolder.Error = "Cancel the scan before unlinking a folder."; return; }
        if (!Context.Confirm($"Unlink {item.Name}? Its clips leave the Flick library. The videos and exports stay untouched.",
                "Unlink folder")) return;
        try
        {
            vm.RemoveConnectedFolder(item.Folder.Id);
            vm.ReloadClips();
        }
        catch (Exception error) { RowAddFolder.Error = "Couldn't unlink the folder. " + error.Message; }
        Reload();
    }

    private void CancelScan_Click(object sender, RoutedEventArgs e) => Context.ViewModel?.CancelImport();

    /// <summary>"Import folder" from the shelf lands here: bring Link a folder into view and focus it.</summary>
    public void FocusLinkedFolders() => Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Loaded, new Action(() =>
    {
        if (LinkedFoldersGroup.Visibility != Visibility.Visible) return;
        RowAddFolder.BringIntoView();
        BtnAddFolder.Focus();
    }));

    private async void ClearPreviews_Click(object sender, RoutedEventArgs e)
    {
        if (Context.ClearPreviews == null) return;
        BtnClearPreviews.IsEnabled = false;
        try
        {
            long freed = await Context.ClearPreviews();
            RowClearPreviews.Help = freed > 0 ? $"Cleared {StoragePresentation.FormatBytes(freed)}. Rebuilt when needed."
                : "Nothing to clear right now.";
        }
        catch (Exception error) { RowClearPreviews.Error = "Couldn't clear the previews. " + error.Message; }
        finally { BtnClearPreviews.IsEnabled = true; }
        _ = MeasureAsync();
    }
}

internal static class AutomationPropertiesHelper
{
    public static void SetName(DependencyObject element, string name) =>
        System.Windows.Automation.AutomationProperties.SetName(element, name);
}
