using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using LocalClip.App.Services;
using LocalClip.App.ViewModels;
using LocalClip.App.Views.Components;
using LocalClip.Core.Models;
using Xunit;

namespace LocalClip.App.Tests;

/// <summary>
/// Task 10 shell and shelf, in the existing unshown single-Application fixture: the status
/// pill and horizon band follow replay state, banners render and act, the shelf lays the
/// library out as virtualizable rows with chips and selection, delete waits behind Undo,
/// and the hidden-window poll slows to 5 s. No capture, codec process, clipboard or file deletion.
/// </summary>
internal static class ShellAssertions
{
    private const BindingFlags Hidden = BindingFlags.Instance | BindingFlags.NonPublic;

    public static void Run(MainWindow window, MainViewModel vm)
    {
        Assert.True(window.Dispatcher.CheckAccess());
        Assert.False(window.IsLoaded);
        PillAndBandFollowReplay(window, vm);
        BannerRendersAndActs(window, vm);
        using (var fixture = new ResearchPresentationAssertions.OwnedLibrary(window, vm))
            ShelfLaysOutChipsSelectsAndUndoes(window, vm, fixture);
        HiddenWindowSlowsThePoll(vm);
        Assert.False(vm.CaptureHost.IsRunning);
    }

    private static void PillAndBandFollowReplay(MainWindow window, MainViewModel vm)
    {
        var update = typeof(MainWindow).GetMethod("UpdateStatusBadgeColor", Hidden)!;
        var pill = ShellParts.Pill(window);
        var length = ShellParts.PillPart<TextBlock>(window, "TxtReplayLength");
        var band = Assert.IsType<HorizonBand>(window.FindName("BufferBand"));
        var save = Assert.IsType<Button>(window.FindName("BtnSaveReplay"));
        var rewind = Assert.IsType<Button>(window.FindName("BtnRewind"));
        string before = vm.CaptureStatus;
        bool armedBefore = vm.IsArmed;
        try
        {
            vm.CaptureStatus = "Off";
            update.Invoke(window, null);
            Assert.Equal(0, band.Progress);
            Assert.False(save.IsEnabled);
            Assert.Equal("Start replay first", save.ToolTip);
            Assert.Equal(Visibility.Collapsed, rewind.Visibility);
            Assert.Equal(Visibility.Collapsed, length.Visibility);
            Assert.Equal(vm.CaptureStateText, pill.Text);

            vm.CaptureStatus = "Armed"; vm.IsArmed = true;
            update.Invoke(window, null);
            Assert.Equal(1, band.Progress); // Full while armed (spec 4: horizon band).
            Assert.True(save.IsEnabled);
            Assert.Equal(Visibility.Visible, rewind.Visibility);
            Assert.Equal(Visibility.Visible, length.Visibility);
            Assert.Equal("· " + LocalClip.Core.Rules.ClipDisplay.Duration(vm.ActiveReplayDurationSeconds), length.Text);
            Assert.Equal(vm.CaptureStateTone, pill.Tone);
        }
        finally
        {
            vm.CaptureStatus = before; vm.IsArmed = armedBefore;
            update.Invoke(window, null);
        }
    }

    private static void BannerRendersAndActs(MainWindow window, MainViewModel vm)
    {
        var strip = Assert.IsType<Banner>(window.FindName("BannerStrip"));
        int acted = 0, dismissed = 0;
        const string key = "fixture-banner";
        vm.BannerService.Post(new BannerItem(key, BannerKind.Danger, "Synthetic banner for the fixture.", "Retry",
            () => acted++, () => dismissed++));
        try
        {
            Drain(window.Dispatcher);
            Assert.Same(vm.TopBanner, strip.Item);
            Assert.Equal(Visibility.Visible, strip.Visibility);
            Assert.Equal("Synthetic banner for the fixture.", ((TextBlock)strip.FindName("TxtBannerText")).Text);
            ((Button)strip.FindName("BtnBannerAction")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.Equal(1, acted);
            ((Button)strip.FindName("BtnBannerDismiss")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Drain(window.Dispatcher);
            Assert.Equal(1, dismissed);
            Assert.False(vm.BannerService.Contains(key));
        }
        finally { vm.BannerService.Remove(key); Drain(window.Dispatcher); }
    }

    private static void ShelfLaysOutChipsSelectsAndUndoes(MainWindow window, MainViewModel vm, ResearchPresentationAssertions.OwnedLibrary fixture)
    {
        var shelf = Assert.IsType<ShelfViewModel>(typeof(MainWindow).GetProperty("ShelfModel", Hidden)!.GetValue(window));
        Drain(window.Dispatcher);
        Assert.Equal(2, shelf.OrderedItems.Count);
        Assert.IsType<ShelfHeaderRow>(shelf.Rows[0]);
        Assert.Equal("Today", ((ShelfHeaderRow)shelf.Rows[0]).Header);
        Assert.All(shelf.Rows.OfType<ShelfCardRow>(), row => Assert.True(row.Items.Count <= shelf.Columns));
        Assert.Equal(2, shelf.AllChip.Count);
        Assert.Equal(1, shelf.FavoritesChip.Count); // "Arena finish" is a favorite.
        Assert.Contains(shelf.GameChips, chip => chip.Label == "Arena");

        shelf.SelectChip("favorites");
        Drain(window.Dispatcher);
        Assert.True(vm.FavoritesOnly);
        Assert.Same(fixture.First, Assert.Single(shelf.OrderedItems).Clip);
        Assert.True(shelf.FavoritesChip.IsChecked);
        shelf.SelectChip("all");
        Drain(window.Dispatcher);
        Assert.Equal(2, shelf.OrderedItems.Count);

        var first = shelf.Find(fixture.First.Id)!;
        var offline = shelf.Find(fixture.Offline.Id)!;
        shelf.SelectOnly(first);
        Assert.Same(fixture.First, vm.SelectedClip);
        Assert.True(first.IsSelected);
        shelf.Click(offline, ctrl: true, shift: false);
        Assert.Equal(2, shelf.SelectedCount);
        Assert.True(shelf.HasMultiSelection);

        // Delete hides the cards behind Undo; nothing is removed from the library until it closes.
        shelf.BeginDelete(new[] { offline });
        Drain(window.Dispatcher);
        Assert.DoesNotContain(shelf.OrderedItems, item => item.Id == fixture.Offline.Id);
        Assert.True(shelf.IsSnackbarVisible);
        Assert.Equal("Undo", shelf.SnackbarAction);
        Assert.NotNull(Storage(vm).GetClipById(fixture.Offline.Id));
        shelf.InvokeSnackbarAction();
        Drain(window.Dispatcher);
        Assert.Contains(shelf.OrderedItems, item => item.Id == fixture.Offline.Id);
        Assert.False(shelf.HasPendingDeletes);
        Assert.False(shelf.IsSnackbarVisible);
        Assert.NotNull(Storage(vm).GetClipById(fixture.Offline.Id));

        // Card text recognises main's automatic titles; the shelf keeps the user's title.
        Assert.Equal("Arena finish", first.Title);
        Assert.Equal("0:10", first.DurationText);
    }

    private static void HiddenWindowSlowsThePoll(MainViewModel vm)
    {
        var poll = Assert.IsType<DispatcherTimer>(typeof(MainViewModel).GetField("_pollTimer", Hidden)!.GetValue(vm));
        bool wasEnabled = poll.IsEnabled;
        try
        {
            vm.SetWindowPresence(false);
            Assert.Equal(TimeSpan.FromSeconds(5), poll.Interval);
            Assert.True((bool)typeof(MainViewModel).GetField("_resourceSamplingPaused", Hidden)!.GetValue(vm)!);
            vm.SetWindowPresence(true);
            Assert.Equal(TimeSpan.FromSeconds(1), poll.Interval);
            Assert.False((bool)typeof(MainViewModel).GetField("_resourceSamplingPaused", Hidden)!.GetValue(vm)!);
        }
        finally
        {
            vm.SetWindowPresence(true);
            if (!wasEnabled) poll.Stop();
        }
    }

    private static LocalClip.Core.Storage.ClipStorage Storage(MainViewModel vm) =>
        Assert.IsType<LocalClip.Core.Storage.ClipStorage>(typeof(MainViewModel).GetField("_storage", Hidden)!.GetValue(vm));

    private static void Drain(Dispatcher dispatcher)
    {
        for (int pass = 0; pass < 3; pass++)
            dispatcher.Invoke(() => { }, DispatcherPriority.ContextIdle, CancellationToken.None, TimeSpan.FromSeconds(2));
    }
}
