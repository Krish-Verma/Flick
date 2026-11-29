using System.Windows;
using System.Windows.Controls;
using LocalClip.App;
using LocalClip.App.Services;
using LocalClip.App.ViewModels;
using LocalClip.Core.Rules;

namespace Flick.UiRender;

internal static partial class Program
{
    private const int WideWidth = 1440, WideHeight = 900;

    private static int MinimumWidth(Harness h) => (int)Math.Ceiling(h.Main.MinWidth);
    private static int MinimumHeight(Harness h) => (int)Math.Ceiling(h.Main.MinHeight);

    /// <summary>Shelf (spec 5.2): first run, populated, filtered, banners, quick look, multi-select.</summary>
    private static void RenderShelfFixtures(Harness h)
    {
        var vm = h.Vm;
        var shelf = h.Shelf;
        // First run: an empty library, setup not completed, a synthetic main display selected.
        vm.Targets.Add(new TargetItem
        {
            Type = "Monitor", MonitorIndex = 0, MonitorDevice = "SYNTHETIC_DISPLAY_1",
            DisplayName = "Display 1 (2560x1440) · synthetic", Title = "Display 1"
        });
        vm.SelectedTarget = vm.Targets[0];
        h.Call("PresentFirstRun");
        Require(shelf.ShowFirstRun, "A fresh profile with no clips must show first run.");
        Render(h, "200-shelf-first-run.png", WideWidth, WideHeight,
            "Shelf, first run: the three-step setup card (main display, save shortcut, auto-start toggle on, Start replay); no search or toolbar.");

        // Populated: 14 clips over Today, Yesterday and a dated day, two games, one favorite,
        // one Ready card and one card preparing for Discord at 62%.
        foreach (var clip in h.Lib.Clips) h.Storage.AddOrUpdateClip(clip);
        vm.Settings.HasCompletedFirstRun = true; // In memory only; the fixture profile is not rewritten for it.
        vm.ReloadClips();
        shelf.RefreshFirstRun();
        h.Call("PresentFirstRun");
        SettleLibraryPresentation(vm, h.Main.Dispatcher);
        Require(!shelf.ShowFirstRun && shelf.OrderedItems.Count == h.Lib.Clips.Count, "The synthetic library did not reach the shelf.");
        Require(shelf.GameChips.Count == 2, $"Expected two game chips, found {shelf.GameChips.Count}.");
        var preparing = shelf.Find(h.Lib.PreparingClip.Id) ?? throw new InvalidOperationException("The preparing card is missing.");
        preparing.IsPreparing = true;
        preparing.PrepareProgress = .62;
        Render(h, "201-shelf-populated.png", WideWidth, WideHeight,
            "Shelf, populated: chips All / Favorites / Valorant / Rocket League, Today and Yesterday groups (dated day below the fold), " +
            "a 'Ready · 18.4 MB' card, a 'Preparing for Discord… 62%' card and a starred favorite.");
        Render(h, "202-shelf-populated-minimum.png", MinimumWidth(h), MinimumHeight(h),
            "Shelf, populated, at the window minimum: fewer columns, brand label hidden.");
        ShelfScroll(h).ScrollToBottom();
        Render(h, "203-shelf-populated-scrolled.png", WideWidth, WideHeight,
            "Shelf, populated, scrolled to the end: the dated day group (e.g. 'Mon 24 Nov').");
        ShelfScroll(h).ScrollToTop();

        vm.SearchQuery = "no clip has this title";
        Render(h, "204-shelf-filter-empty.png", WideWidth, WideHeight,
            "Shelf, a search with no results: the empty state with Clear search; the query stays in the title-bar search.");
        vm.ClearLibrarySearch();

        vm.BannerService.Post(StorageService.LowDiskBannerKey, BannerKind.Warning, StorageAlerts.LowDiskMessage(3_200_000_000),
            "Open Storage", () => { });
        Render(h, "205-shelf-banner-low-disk.png", WideWidth, WideHeight,
            "Shelf with the low-disk warning banner (exact production text, 3.2 GB left) and its Open Storage action.");
        vm.BannerService.Remove(StorageService.LowDiskBannerKey);

        bool offerBefore = vm.Settings.ZeroSetupOfferPending, autoBefore = vm.Settings.AutoStartReplayForGames;
        try
        {
            vm.Settings.ZeroSetupOfferPending = true;
            vm.Settings.AutoStartReplayForGames = false;
            Invoke(vm, "PostZeroSetupOffer");
            Render(h, "206-shelf-banner-zero-setup.png", WideWidth, WideHeight,
                "Shelf with the one-time zero-setup offer banner ('Flick can now start replay for any game it recognises.' · Turn on).");
        }
        finally
        {
            vm.BannerService.Remove(LocalClip.App.ViewModels.MainViewModel.ZeroSetupBannerKey); // Remove, not Dismiss: nothing is declined.
            vm.Settings.ZeroSetupOfferPending = offerBefore;
            vm.Settings.AutoStartReplayForGames = autoBefore;
        }

        // Quick look (Space): a large still of the selected card. Non-fatal if the still is slow.
        var favorite = shelf.Find(h.Lib.FavoriteClip.Id) ?? throw new InvalidOperationException("The favorite card is missing.");
        shelf.SelectOnly(favorite);
        Invoke(h.ShelfView, "ShowQuickLook", favorite);
        if (!PumpUntil(() => h.ShelfPart<Image>("QuickLookImage").Source != null, h.Main.Dispatcher, 5))
            Fail("Quick look still did not load within 5 s; 209 renders without it.");
        Render(h, "209-shelf-quick-look.png", WideWidth, WideHeight,
            "Shelf quick look (Space): the favorite clip's still over a scrim with its title, Close and Open.");
        Invoke(h.ShelfView, "CloseQuickLook");

        // Multi-select: three cards with Ctrl, the selection bar with Favorite, Export and Delete.
        var items = shelf.OrderedItems;
        shelf.SelectOnly(items[0]);
        shelf.Click(items[2], ctrl: true, shift: false);
        shelf.Click(items[3], ctrl: true, shift: false);
        Require(shelf.HasMultiSelection && shelf.SelectedCount == 3, "Ctrl-click did not build a three-card selection.");
        Render(h, "207-shelf-multi-select.png", WideWidth, WideHeight,
            "Shelf multi-select: three selected cards and the floating selection bar ('3 selected', Favorite, Export, Delete).");
        shelf.ClearMultiSelection();
    }

    /// <summary>The title-bar status pill: off, on with meters, fault; its menu; Recording health.</summary>
    private static void RenderPillFixtures(Harness h)
    {
        var vm = h.Vm;
        var titleBar = () => new Rect(0, 0, WideWidth, 140);
        vm.CaptureStatus = "Off";
        RenderShell(h, "210-pill-off.png", WideWidth, WideHeight,
            "Title bar, replay off (2x crop): grey dot 'Replay off', Save clip disabled, no Rewind, empty horizon band.", titleBar, 2);

        vm.CaptureStatus = "Armed";
        SetMetersVisible(h, true);
        h.Pill.SetLevels(-9f, -22f);
        RenderShell(h, "211-pill-on-meters.png", WideWidth, WideHeight,
            "Title bar, replay on (2x crop): success dot, '· 0:30', game and mic meters (synthetic levels), Rewind, Save clip enabled, full horizon band.",
            titleBar, 2);

        // Pill menu open (spec 5.1): drawn at its placement under the chevron.
        var menu = (ContextMenu)(typeof(MainWindow).GetField("PillMenu", Private)?.GetValue(h.Main)
            ?? throw new MissingFieldException(nameof(MainWindow), "PillMenu"));
        h.Call("PillMenu_Opened", menu, new RoutedEventArgs());
        SettleShell(h, WideWidth, WideHeight);
        menu.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        menu.Arrange(new Rect(menu.DesiredSize));
        menu.UpdateLayout();
        // StatusPill.OpenMenu places it Bottom of the chevron; WPF shifts a popup left to stay on screen.
        var chevron = Part<FrameworkElement>(h.Pill, "BtnPillMenu");
        Point at = chevron.TransformToAncestor(h.Root).Transform(new Point(0, chevron.ActualHeight));
        at.X = Math.Max(8, Math.Min(at.X, WideWidth - menu.ActualWidth - 8));
        Require(menu.ActualWidth > 0 && menu.ActualHeight > 0 && chevron.ActualWidth > 0, "The pill menu did not lay out.");
        RenderShell(h, "208-shelf-pill-menu-open.png", WideWidth, WideHeight,
            "Shelf with the status-pill menu open (drawn at its placement; no native popup): Stop replay, Capture source (synthetic display), " +
            "Quality, Recording health, Recording settings….", overlays: [new Overlay(menu, at)]);
        SetMetersVisible(h, false);

        vm.CaptureStatus = "Faulted";
        RenderShell(h, "212-pill-fault.png", WideWidth, WideHeight,
            "Title bar, replay stopped by a recording fault (2x crop): Danger pill and the 'Replay stopped because of a recording problem.' banner with Retry.",
            () => new Rect(0, 0, WideWidth, 160), 2);
        vm.CaptureStatus = "Off";

        h.Call("BtnRecordingHealth_Click", h.Main, new RoutedEventArgs());
        Render(h, "213-recording-health.png", WideWidth, WideHeight,
            "Recording health panel (pill menu → Recording health) over the shelf, replay off, no session, diagnostics not initialized.");
        Require(!vm.DiagnosticsInitialized, "Rendering Recording health must not open a diagnostics journal.");
        h.Find<Border>("RecordingHealthPanel").Visibility = Visibility.Collapsed;
    }

    /// <summary>The shelf's scroller lives in the rows' template (not a named part of the view).</summary>
    private static ScrollViewer ShelfScroll(Harness h) =>
        FindVisualDescendant<ScrollViewer>(h.ShelfPart<ItemsControl>("ShelfRows"))
        ?? throw new InvalidOperationException("The shelf rows have no ScrollViewer.");

    /// <summary>The pill meters show only while the window is on screen; the unshown fixture says it is.</summary>
    private static void SetMetersVisible(Harness h, bool visible)
    {
        typeof(MainWindow).GetField("_backgroundWorkRunning", Private)!.SetValue(h.Main, visible);
        h.Call("UpdateStatusBadgeColor");
        if (!visible) typeof(MainWindow).GetField("_metersOn", Private)?.SetValue(h.Main, false);
    }
}
