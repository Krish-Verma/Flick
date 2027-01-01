using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using LocalClip.App.Services;
using LocalClip.App.ViewModels;
using LocalClip.App.Views.Components;
using LocalClip.Core.Rules;
using Brush = System.Windows.Media.Brush;
using Brushes = System.Windows.Media.Brushes;
using Color = System.Windows.Media.Color;
using Colors = System.Windows.Media.Colors;
using Point = System.Windows.Point;
using Image = System.Windows.Controls.Image;

namespace LocalClip.App.Views;

/// <summary>Where opening a clip from the shelf should land in the editor.</summary>
public enum ShelfOpenTarget { Editor, Details, Share }

/// <summary>
/// The shelf view (spec 5.2): toolbar, virtualized rows of cards, empty and first-run
/// states, multi-select bar, Undo snackbar and quick look. Card gestures arrive here from
/// <see cref="ClipCard"/>; filtering and layout live in <see cref="ShelfViewModel"/>.
/// </summary>
public partial class ShelfView : UserControl
{
    private ShelfViewModel? _shelf;
    private ShelfCardItem? _quickLookItem;
    private ImageBrush? _quickLookBrush;
    private int _quickLookGeneration;
    private ShelfCardItem? _collapseOnRelease;

    public ShelfView()
    {
        InitializeComponent();
        PreviewKeyDown += OnPreviewKeyDown;
        FirstRun.StartRequested += auto => FirstRunStartRequested?.Invoke(auto);
        FirstRun.ChangeSourceRequested += () => SettingsRequested?.Invoke("Recording");
        FirstRun.ChangeShortcutRequested += () => SettingsRequested?.Invoke("Shortcuts");
        QuickLookCard.SizeChanged += (_, args) =>
        {
            double height = Math.Round(args.NewSize.Width * 9 / 16);
            if (Math.Abs(QuickLookFrame.Height - height) > 0.5) QuickLookFrame.Height = height;
            QuickLookClip.Rect = new Rect(0, 0, args.NewSize.Width, height);
        };
    }

    public ShelfViewModel? Shelf => _shelf;

    /// <summary>Open a clip in the editor (Enter, double-click, Open, Details, Export as).</summary>
    public event Action<ShelfCardItem, ShelfOpenTarget>? OpenRequested;
    public event Action? ImportFolderRequested;
    public event Action? ClearSearchRequested;
    public event Action<bool>? FirstRunStartRequested;
    public event Action<string>? SettingsRequested;

    internal void Initialize(ShelfViewModel shelf)
    {
        _shelf = shelf ?? throw new ArgumentNullException(nameof(shelf));
        DataContext = shelf;
    }

    internal FirstRunCard FirstRunCard => FirstRun;
    internal bool IsQuickLookOpen => QuickLookLayer.Visibility == Visibility.Visible;

    private void ShelfRows_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        // Scroll padding (24 left, 12 right) plus the 12 px scrollbar lane.
        _shelf?.SetAvailableWidth(e.NewSize.Width - 48);
    }

    // ---- Card gestures (from ClipCard) ----

    internal void OnCardPressed(ClipCard card, ShelfCardItem item, MouseButtonEventArgs e)
    {
        if (_shelf == null) return;
        card.Focus();
        if (e.ClickCount >= 2)
        {
            _shelf.SelectOnly(item);
            OpenRequested?.Invoke(item, ShelfOpenTarget.Editor);
            e.Handled = true;
            return;
        }
        var modifiers = Keyboard.Modifiers;
        bool ctrl = modifiers.HasFlag(ModifierKeys.Control), shift = modifiers.HasFlag(ModifierKeys.Shift);
        // A plain press on a card that is already part of a multi-selection keeps the
        // selection so the group can be acted on; anything else follows Explorer rules.
        if (!ctrl && !shift && item.IsSelected && _shelf.HasMultiSelection)
        {
            _collapseOnRelease = item; // Collapses to this card on release unless a drag starts.
            return;
        }
        _collapseOnRelease = null;
        _shelf.Click(item, ctrl, shift);
    }

    internal void OnCardReleased(ShelfCardItem item)
    {
        if (ReferenceEquals(_collapseOnRelease, item)) _shelf?.SelectOnly(item);
        _collapseOnRelease = null;
    }

    internal void OnCardContext(ClipCard card, ShelfCardItem item)
    {
        _shelf?.EnsureSelected(item);
        card.Focus();
    }

    internal void OnCardStar(ShelfCardItem item) => _shelf?.ToggleFavorite(new[] { item });

    /// <summary>
    /// Drag-out (spec 5.2): with a current share file an OLE drag starts at once (CF_HDROP
    /// and a drag image); otherwise the card prepares one ("Preparing for Discord…") and
    /// becomes draggable when done.
    /// </summary>
    internal void OnCardDragged(ClipCard card, ShelfCardItem item)
    {
        _collapseOnRelease = null;
        if (_shelf == null) return;
        if (!_shelf.TryGetReady(item, out string path))
        {
            _ = _shelf.PrepareAsync(item);
            return;
        }
        try
        {
            var data = ShareService.CreateDragData(path, item.Clip.ThumbnailPath);
            var result = DragDrop.DoDragDrop(card, data, DragDropEffects.Copy);
            if (result != DragDropEffects.None) _shelf.ShowSnackbar("File handed to Windows. Check the attachment in Discord.");
        }
        catch (System.Runtime.InteropServices.ExternalException)
        { _shelf.ShowSnackbar("Windows couldn't start the drag. Press Ctrl+C to copy the file instead."); }
        catch (IOException)
        { _shelf.ShowSnackbar("The Discord file is no longer available. Drag again to prepare it."); }
    }

    // ---- Keyboard (spec 5.2) ----

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (_shelf == null || FlickDialog.IsOpen) return;
        if (IsQuickLookOpen)
        {
            HandleQuickLookKey(e);
            return;
        }
        if (Keyboard.FocusedElement is System.Windows.Controls.Primitives.TextBoxBase or ComboBox) return;
        bool onCard = Keyboard.FocusedElement is ClipCard || ShelfRows.IsKeyboardFocusWithin;
        var modifiers = Keyboard.Modifiers;
        var targets = ActionTargets();
        switch (e.Key)
        {
            case Key.C when modifiers == ModifierKeys.Control && onCard && targets.Count > 0:
                _ = _shelf.CopyAsync(targets);
                e.Handled = true;
                return;
            case Key.A when modifiers == ModifierKeys.Control && onCard:
                _shelf.SelectAll();
                e.Handled = true;
                return;
            case Key.Delete when modifiers == ModifierKeys.None && onCard && targets.Count > 0:
                _shelf.BeginDelete(targets);
                FocusPrimarySoon();
                e.Handled = true;
                return;
            case Key.F2 when modifiers == ModifierKeys.None && onCard && _shelf.PrimaryItem is { } renamed:
                Rename(renamed);
                e.Handled = true;
                return;
            case Key.Space when modifiers == ModifierKeys.None && onCard && _shelf.PrimaryItem is { } looked:
                ShowQuickLook(looked);
                e.Handled = true;
                return;
            case Key.Enter when modifiers == ModifierKeys.None && onCard && _shelf.PrimaryItem is { } opened:
                OpenRequested?.Invoke(opened, ShelfOpenTarget.Editor);
                e.Handled = true;
                return;
            case Key.Escape when _shelf.HasMultiSelection:
                _shelf.ClearMultiSelection();
                e.Handled = true;
                return;
        }
        if (!onCard || modifiers is not (ModifierKeys.None or ModifierKeys.Shift)) return;
        ShelfMove? move = e.Key switch
        {
            Key.Left => ShelfMove.Left, Key.Right => ShelfMove.Right, Key.Up => ShelfMove.Up, Key.Down => ShelfMove.Down,
            Key.Home => ShelfMove.Home, Key.End => ShelfMove.End, _ => null
        };
        if (move is not { } direction) return;
        if (_shelf.Move(direction, extend: modifiers == ModifierKeys.Shift) is { } target) FocusItem(target);
        e.Handled = true;
    }

    /// <summary>The selection when it has cards; the primary card otherwise.</summary>
    private IReadOnlyList<ShelfCardItem> ActionTargets()
    {
        if (_shelf == null) return Array.Empty<ShelfCardItem>();
        var selected = _shelf.SelectedItems;
        if (selected.Count > 0) return selected;
        return _shelf.PrimaryItem is { } primary ? new[] { primary } : Array.Empty<ShelfCardItem>();
    }

    private void Rename(ShelfCardItem item)
    {
        if (_shelf == null) return;
        string? title = FlickDialog.Prompt("Rename clip", "Enter a clip title:", item.Clip.DisplayTitle);
        if (title != null) _ = _shelf.Main.RenameClipAsync(item.Clip, title);
        FocusItem(item);
    }

    /// <summary>Scrolls a card into view and gives it keyboard focus.</summary>
    internal void FocusItem(ShelfCardItem item)
    {
        if (_shelf == null) return;
        int row = _shelf.RowIndexOf(item);
        if (row < 0) return;
        if (FindDescendant<VirtualizingStackPanel>(ShelfRows) is { } panel) panel.BringIndexIntoViewPublic(row);
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
        {
            var card = FindDescendants<ClipCard>(ShelfRows).FirstOrDefault(c => ReferenceEquals(c.Item, item));
            card?.BringIntoView();
            card?.Focus();
        }));
    }

    private void FocusPrimarySoon()
    {
        if (_shelf?.PrimaryItem is { } primary) FocusItem(primary);
    }

    // ---- Toolbar ----

    private void Chip_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: string key }) _shelf?.SelectChip(key);
    }

    private FoldingRowPanel? _gameChipsPanel;
    private readonly List<object> _foldedGameMenuItems = new();

    private void GameChipsPanel_Loaded(object sender, RoutedEventArgs e)
    {
        _gameChipsPanel = sender as FoldingRowPanel;
        FitGameChips();
    }

    private void ChipBar_SizeChanged(object sender, SizeChangedEventArgs e) => FitGameChips();

    /// <summary>
    /// The chip row never wraps: game chips get only the room beside All, Favorites, Filters and
    /// the sort and Import group. Measured from ShelfRoot, which the window sizes: an overflowing
    /// row is arranged at its natural width, so the chip bar's own width would never fold anything.
    /// </summary>
    private void FitGameChips()
    {
        if (ShelfRoot.ActualWidth <= 0) return; // Not laid out yet; SizeChanged follows.
        static double Outer(FrameworkElement element) => element.ActualWidth + element.Margin.Left + element.Margin.Right;
        double room = ShelfRoot.ActualWidth - ShelfToolbar.Margin.Left - ShelfToolbar.Margin.Right - Outer(ShelfToolbarActions)
            - Outer(RadioAllClips) - Outer(RadioFavorites) - Outer(BtnLibraryFilters);
        double maxWidth = Math.Max(0, Math.Floor(room));
        if (Math.Abs(GameChipsHost.MaxWidth - maxWidth) >= 1) GameChipsHost.MaxWidth = maxWidth;
    }

    /// <summary>Game chips folded off the row, then games past the sixth chip, for the Filters menu.</summary>
    private IEnumerable<ShelfChipItem> FoldedGames()
    {
        if (_shelf == null) return Array.Empty<ShelfChipItem>();
        int visible = _gameChipsPanel?.VisibleCount ?? _shelf.GameChips.Count;
        return _shelf.GameChips.Skip(visible).Concat(_shelf.OverflowGames);
    }

    private void AddFoldedGamesToFiltersMenu()
    {
        foreach (var stale in _foldedGameMenuItems) FiltersMenu.Items.Remove(stale);
        _foldedGameMenuItems.Clear();
        if (_shelf == null) return;
        int index = FiltersMenu.Items.IndexOf(MenuGamesStart) + 1;
        foreach (var chip in FoldedGames())
        {
            var item = new MenuItem { Header = $"{chip.Label} · {chip.CountText}", Tag = chip.Key, IsCheckable = true, IsChecked = chip.IsChecked };
            item.Click += (_, _) => _shelf.SelectChip(chip.Key);
            FiltersMenu.Items.Insert(index++, item);
            _foldedGameMenuItems.Add(item);
        }
        if (_foldedGameMenuItems.Count == 0) return;
        var separator = new Separator();
        FiltersMenu.Items.Insert(index, separator);
        _foldedGameMenuItems.Add(separator);
    }

    private void Sort_Click(object sender, RoutedEventArgs e)
    {
        if (_shelf == null) return;
        foreach (var item in SortMenu.Items.OfType<MenuItem>()) item.IsChecked = Equals(item.Tag, _shelf.Main.LibrarySort);
        OpenMenu(BtnSort, SortMenu);
    }

    private void SortChoice_Click(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { Tag: string sort }) _shelf?.SetSort(sort);
    }

    private void Filters_Click(object sender, RoutedEventArgs e) => OpenMenu(BtnLibraryFilters, FiltersMenu);

    private void FiltersMenu_Opened(object sender, RoutedEventArgs e)
    {
        if (_shelf == null) return;
        var vm = _shelf.Main;
        MenuLibrarySummary.Header = vm.LibrarySummaryText;
        AddFoldedGamesToFiltersMenu();
        foreach (var item in new[] { MenuSourceAll, MenuSourceFlick, MenuSourceImported }) item.IsChecked = Equals(item.Tag, vm.ClipSourceFilter);
        foreach (var item in new[] { MenuPeriodAny, MenuPeriod7, MenuPeriod30 }) item.IsChecked = Equals(item.Tag, vm.LibraryPeriod);
        MenuResetFilters.IsEnabled = vm.LibraryHasFilters;
    }

    private void SourceChoice_Click(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { Tag: string source } && _shelf != null) _shelf.Main.ClipSourceFilter = source;
    }

    private void PeriodChoice_Click(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { Tag: string period } && _shelf != null) _shelf.Main.LibraryPeriod = period;
    }

    private void ClearLibraryFilters_Click(object sender, RoutedEventArgs e)
    {
        if (_shelf == null) return;
        _shelf.Main.ClearLibraryFilters();
        RadioAllClips.SetCurrentValue(System.Windows.Controls.Primitives.ToggleButton.IsCheckedProperty, true); // Keep the chip binding.
    }

    private async void Rescan_Click(object sender, RoutedEventArgs e)
    {
        if (_shelf != null) await _shelf.Main.RescanLibraryAsync();
    }

    private void ImportFolder_Click(object sender, RoutedEventArgs e) => ImportFolderRequested?.Invoke();
    private void ClearSearch_Click(object sender, RoutedEventArgs e) => ClearSearchRequested?.Invoke();

    private static void OpenMenu(FrameworkElement target, ContextMenu menu)
    {
        menu.PlacementTarget = target;
        menu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
        menu.IsOpen = true;
    }

    // ---- Card context menu ----

    private static ShelfCardItem? MenuItemOwner(object sender) =>
        sender is MenuItem { Parent: ContextMenu { PlacementTarget: ClipCard { Item: { } item } } } ? item : null;

    private IReadOnlyList<ShelfCardItem> MenuTargets(object sender)
    {
        if (MenuItemOwner(sender) is not { } item || _shelf == null) return Array.Empty<ShelfCardItem>();
        return item.IsSelected && _shelf.HasMultiSelection ? _shelf.SelectedItems : new[] { item };
    }

    private void CardMenu_Opened(object sender, RoutedEventArgs e)
    {
        if (sender is not ContextMenu { PlacementTarget: ClipCard { Item: { } item } } menu || _shelf == null) return;
        var targets = item.IsSelected && _shelf.HasMultiSelection ? _shelf.SelectedItems : new[] { item };
        bool many = targets.Count > 1;
        foreach (var entry in menu.Items.OfType<MenuItem>())
        {
            switch (entry.Header as string)
            {
                case "Favorite" or "Remove from favorites":
                    entry.Header = targets.All(t => t.IsFavorite) ? "Remove from favorites" : "Favorite";
                    break;
                case "Open" or "Rename" or "Details…" or "Show in Explorer" or "Export as…":
                    entry.IsEnabled = !many;
                    break;
            }
        }
    }

    private void CardMenu_Closed(object sender, RoutedEventArgs e)
    {
        if (sender is not ContextMenu menu) return;
        // Release PlacementTarget after any MenuItem.Click dispatched for this close completes,
        // so the shared ContextMenu never pins a scrolled-away ClipCard.
        Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
        {
            if (!menu.IsOpen) menu.PlacementTarget = null;
        }));
    }

    private void CardOpen_Click(object sender, RoutedEventArgs e)
    {
        if (MenuItemOwner(sender) is { } item) { _shelf?.SelectOnly(item); OpenRequested?.Invoke(item, ShelfOpenTarget.Editor); }
    }

    private void CardCopy_Click(object sender, RoutedEventArgs e) => _ = _shelf?.CopyAsync(MenuTargets(sender));

    private void CardRename_Click(object sender, RoutedEventArgs e)
    {
        if (MenuItemOwner(sender) is { } item) Rename(item);
    }

    private void CardFavorite_Click(object sender, RoutedEventArgs e) => _shelf?.ToggleFavorite(MenuTargets(sender));

    private void CardDetails_Click(object sender, RoutedEventArgs e)
    {
        if (MenuItemOwner(sender) is { } item) { _shelf?.SelectOnly(item); OpenRequested?.Invoke(item, ShelfOpenTarget.Details); }
    }

    private void CardShowInExplorer_Click(object sender, RoutedEventArgs e)
    {
        if (MenuItemOwner(sender) is not { } item || _shelf == null) return;
        _shelf.SelectOnly(item);
        _shelf.Main.OpenOriginalFolder();
    }

    private void CardExportAs_Click(object sender, RoutedEventArgs e)
    {
        if (MenuItemOwner(sender) is { } item) { _shelf?.SelectOnly(item); OpenRequested?.Invoke(item, ShelfOpenTarget.Share); }
    }

    private void CardDelete_Click(object sender, RoutedEventArgs e)
    {
        var targets = MenuTargets(sender);
        if (targets.Count > 0) _shelf?.BeginDelete(targets);
    }

    // ---- Multi-select bar and snackbar ----

    private void BatchFavorite_Click(object sender, RoutedEventArgs e) => _shelf?.ToggleFavorite(_shelf.SelectedItems);
    private void BatchExport_Click(object sender, RoutedEventArgs e) => _ = _shelf?.PrepareAllAsync(_shelf.SelectedItems);
    private void BatchDelete_Click(object sender, RoutedEventArgs e)
    {
        if (_shelf != null) _shelf.BeginDelete(_shelf.SelectedItems);
    }
    private void ClearSelection_Click(object sender, RoutedEventArgs e) => _shelf?.ClearMultiSelection();
    private void SnackbarAction_Click(object sender, RoutedEventArgs e) => _shelf?.InvokeSnackbarAction();
    private void SnackbarClose_Click(object sender, RoutedEventArgs e) => _shelf?.DismissSnackbar(commit: true);

    // ---- Quick look (Space) ----

    internal async void ShowQuickLook(ShelfCardItem item)
    {
        _quickLookItem = item;
        int generation = ++_quickLookGeneration;
        QuickLookTitle.Text = item.Title;
        QuickLookSubtitle.Text = string.IsNullOrWhiteSpace(item.DurationText) ||
            item.Subtitle.StartsWith(item.DurationText, StringComparison.Ordinal)
            ? item.Subtitle
            : item.Subtitle + " · " + item.DurationText;
        QuickLookImage.Source = null;
        QuickLookScrub.Visibility = Visibility.Collapsed;
        _quickLookBrush = null;
        QuickLookLayer.Visibility = Visibility.Visible;
        BtnQuickLookOpen.Focus();
        string path = item.ThumbnailPath;
        BitmapSource? still = string.IsNullOrWhiteSpace(path) ? null : await Task.Run(() => DecodeStill(path));
        if (generation != _quickLookGeneration || !IsQuickLookOpen) return;
        if (still != null) QuickLookImage.Source = still;
        var strip = await item.Shelf.Sprites.GetAsync(item.Clip);
        if (generation != _quickLookGeneration || !IsQuickLookOpen || strip == null) return;
        _quickLookBrush = new ImageBrush(strip)
        {
            ViewboxUnits = BrushMappingMode.RelativeToBoundingBox,
            Viewbox = new Rect(SpriteStrip.ViewboxX(SpriteStrip.FrameCount / 2), 0, 1d / SpriteStrip.FrameCount, 1),
            Stretch = Stretch.Uniform
        };
        if (still == null)
        {
            QuickLookScrub.Fill = _quickLookBrush;
            QuickLookScrub.Visibility = Visibility.Visible;
        }
    }

    private static BitmapSource? DecodeStill(string path)
    {
        try
        {
            if (!SharePreviewLoader.TryGetLocalPath(path, out string local)) return null;
            using var file = new FileStream(local, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete, 16384, FileOptions.SequentialScan);
            if (file.Length is <= 0 or > 8 * 1024 * 1024) return null;
            using var stream = new MemoryStream((int)file.Length);
            byte[] chunk = new byte[16384];
            int read;
            while ((read = file.Read(chunk, 0, chunk.Length)) > 0)
            {
                if (stream.Length + read > 8 * 1024 * 1024) return null;
                stream.Write(chunk, 0, read);
            }
            stream.Position = 0;
            var metadata = BitmapDecoder.Create(stream, BitmapCreateOptions.DelayCreation, BitmapCacheOption.None);
            if (metadata.Frames.Count == 0) return null;
            var metaFrame = metadata.Frames[0];
            if (metaFrame.PixelWidth is <= 0 or > 32768 || metaFrame.PixelHeight is <= 0 or > 32768 ||
                (long)metaFrame.PixelWidth * metaFrame.PixelHeight > SharePreviewLoader.MaximumSourcePixels)
                return null;
            bool landscape = metaFrame.PixelWidth >= metaFrame.PixelHeight;

            stream.Position = 0;
            var decoded = new BitmapImage();
            decoded.BeginInit();
            decoded.CacheOption = BitmapCacheOption.OnLoad;
            decoded.StreamSource = stream;
            if (landscape) decoded.DecodePixelWidth = Math.Min(960, metaFrame.PixelWidth);
            else decoded.DecodePixelHeight = Math.Min(960, metaFrame.PixelHeight);
            decoded.EndInit();

            // Copy decoded pixels into a detached WriteableBitmap so the MemoryStream is never retained.
            BitmapSource source = decoded.Format == PixelFormats.Bgra32
                ? decoded
                : new FormatConvertedBitmap(decoded, PixelFormats.Bgra32, null, 0);
            int width = source.PixelWidth;
            int height = source.PixelHeight;
            if (width <= 0 || height <= 0) return null;
            int stride = width * 4;
            byte[] pixels = new byte[stride * height];
            source.CopyPixels(pixels, stride, 0);
            var copy = new WriteableBitmap(width, height, 96, 96, PixelFormats.Bgra32, null);
            copy.WritePixels(new Int32Rect(0, 0, width, height), pixels, stride, 0);
            copy.Freeze();
            return copy;
        }
        catch (Exception) { return null; }
    }

    private void QuickLookFrame_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (QuickLookFrame.ActualWidth > 0 && QuickLookFrame.ActualHeight > 0)
            QuickLookClip.Rect = new Rect(0, 0, QuickLookFrame.ActualWidth, QuickLookFrame.ActualHeight);
    }

    private void QuickLookFrame_MouseMove(object sender, MouseEventArgs e)
    {
        if (_quickLookBrush == null) return;
        int frame = SpriteStrip.FrameIndex(e.GetPosition(QuickLookFrame).X, QuickLookFrame.ActualWidth);
        _quickLookBrush.Viewbox = new Rect(SpriteStrip.ViewboxX(frame), 0, 1d / SpriteStrip.FrameCount, 1);
        QuickLookScrub.Fill = _quickLookBrush;
        QuickLookScrub.Visibility = Visibility.Visible;
    }

    private void QuickLookFrame_MouseLeave(object sender, MouseEventArgs e)
    {
        if (QuickLookImage.Source != null) QuickLookScrub.Visibility = Visibility.Collapsed;
    }

    internal void CloseQuickLook()
    {
        if (!IsQuickLookOpen) return;
        _quickLookGeneration++;
        QuickLookLayer.Visibility = Visibility.Collapsed;
        QuickLookImage.Source = null;
        QuickLookScrub.Fill = null;
        _quickLookBrush = null;
        var item = _quickLookItem;
        _quickLookItem = null;
        if (item != null) FocusItem(item);
    }

    private void HandleQuickLookKey(KeyEventArgs e)
    {
        switch (e.Key)
        {
            case Key.Space or Key.Escape:
                CloseQuickLook();
                e.Handled = true;
                break;
            case Key.Enter when _quickLookItem is { } item:
                CloseQuickLook();
                OpenRequested?.Invoke(item, ShelfOpenTarget.Editor);
                e.Handled = true;
                break;
            case Key.Left or Key.Right when _shelf != null:
                if (_shelf.Move(e.Key == Key.Left ? ShelfMove.Left : ShelfMove.Right, extend: false) is { } next) ShowQuickLook(next);
                e.Handled = true;
                break;
        }
    }

    private void QuickLookBackdrop_MouseLeftButtonDown(object sender, MouseButtonEventArgs e) => CloseQuickLook();
    private void QuickLookCard_MouseLeftButtonDown(object sender, MouseButtonEventArgs e) => e.Handled = true;
    private void QuickLookClose_Click(object sender, RoutedEventArgs e) => CloseQuickLook();

    private void QuickLookOpen_Click(object sender, RoutedEventArgs e)
    {
        var item = _quickLookItem;
        CloseQuickLook();
        if (item != null) OpenRequested?.Invoke(item, ShelfOpenTarget.Editor);
    }

    // ---- Visual tree helpers ----

    private static T? FindDescendant<T>(DependencyObject root) where T : DependencyObject =>
        FindDescendants<T>(root).FirstOrDefault();

    private static IEnumerable<T> FindDescendants<T>(DependencyObject root) where T : DependencyObject
    {
        int count = VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T match) yield return match;
            foreach (var nested in FindDescendants<T>(child)) yield return nested;
        }
    }
}
