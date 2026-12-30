using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Globalization;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Threading;
using LocalClip.App.Services;
using LocalClip.Core.Media;
using LocalClip.Core.Models;
using LocalClip.Core.Rules;

namespace LocalClip.App.ViewModels;

public abstract class ShelfBindable : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;
    protected void Raise([CallerMemberName] string? name = null) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    protected bool Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value;
        Raise(name);
        return true;
    }
}

/// <summary>A virtualized shelf row: a day header or a row of cards.</summary>
public abstract class ShelfRow { }

public sealed class ShelfHeaderRow : ShelfRow
{
    public ShelfHeaderRow(string header, int count) { Header = header; CountText = count == 1 ? "1 clip" : $"{count} clips"; }
    public string Header { get; }
    public string CountText { get; }
}

public sealed class ShelfCardRow : ShelfRow
{
    public ShelfCardRow(IReadOnlyList<ShelfCardItem> items, int columns) { Items = items; Columns = columns; }
    public IReadOnlyList<ShelfCardItem> Items { get; }
    public int Columns { get; }
}

public sealed class ShelfChipItem : ShelfBindable
{
    private bool _isChecked;
    private int _count;
    public ShelfChipItem(string key, string label, int count) { Key = key; Label = label; _count = count; }
    public string Key { get; }
    public string Label { get; }
    public int Count { get => _count; set { if (Set(ref _count, value)) Raise(nameof(CountText)); } }
    public string CountText => _count.ToString(CultureInfo.CurrentCulture);
    public bool IsChecked { get => _isChecked; set => Set(ref _isChecked, value); }
    public string AccessibleName => $"{Label}, {Count} {(Count == 1 ? "clip" : "clips")}";
}

/// <summary>One shelf card: the clip's display text plus shelf-only state (selection, preparing).</summary>
public sealed class ShelfCardItem : ShelfBindable, IDisposable
{
    private ClipMetadata _clip;
    private bool _isSelected, _isPreparing;
    private double _prepareProgress;

    public ShelfCardItem(ShelfViewModel shelf, ClipMetadata clip)
    {
        Shelf = shelf;
        _clip = clip;
        _clip.PropertyChanged += ClipChanged;
    }

    public ShelfViewModel Shelf { get; }
    public ClipMetadata Clip => _clip;
    public string Id => _clip.Id;
    public string Title => ClipDisplay.CardTitle(_clip);
    public string Subtitle => ClipDisplay.Subtitle(_clip);
    public string DurationText => ClipDisplay.Duration(_clip.DurationSeconds);
    public string ThumbnailPath => _clip.ThumbnailPath ?? "";
    public bool IsFavorite => _clip.IsFavorite;
    public string ReadyText => ClipDisplay.ReadyLabel(_clip);
    public bool HasReady => ReadyText.Length > 0 && !_isPreparing;
    public bool IsOffline => _clip.HasKnownAvailability && !_clip.IsAvailableForUi;
    public string AccessibleName => $"{Title}, {Subtitle}, {DurationText}" + (IsFavorite ? ", favorite" : "") +
                                   (HasReady ? ", ready for Discord" : "");
    public bool IsSelected { get => _isSelected; set => Set(ref _isSelected, value); }
    public bool IsPreparing
    {
        get => _isPreparing;
        set { if (Set(ref _isPreparing, value)) { Raise(nameof(HasReady)); Raise(nameof(PrepareText)); } }
    }
    public double PrepareProgress
    {
        get => _prepareProgress;
        set { if (Set(ref _prepareProgress, Math.Clamp(double.IsFinite(value) ? value : 0, 0, 1))) Raise(nameof(PrepareText)); }
    }
    public string PrepareText => _prepareProgress > 0
        ? $"Preparing for Discord… {(int)Math.Round(_prepareProgress * 100)}%" : "Preparing for Discord…";

    /// <summary>Bumped when this clip's sprite strip lands, so its card can scrub or show a still.</summary>
    public int SpriteRevision { get; private set; }

    internal void NotifySpriteReady()
    {
        SpriteRevision++;
        Raise(nameof(SpriteRevision));
    }

    /// <summary>Bumped when the previews were cleared: a realized card asks for its strip again.</summary>
    public int PreviewsRevision { get; private set; }

    internal void NotifyPreviewsCleared()
    {
        PreviewsRevision++;
        Raise(nameof(PreviewsRevision));
    }

    internal void Rebind(ClipMetadata clip)
    {
        if (ReferenceEquals(clip, _clip)) return;
        _clip.PropertyChanged -= ClipChanged;
        _clip = clip;
        _clip.PropertyChanged += ClipChanged;
        RaiseAll();
    }

    internal void RaiseAll()
    {
        foreach (string name in new[] { nameof(Clip), nameof(Title), nameof(Subtitle), nameof(DurationText), nameof(ThumbnailPath),
                     nameof(IsFavorite), nameof(ReadyText), nameof(HasReady), nameof(IsOffline), nameof(AccessibleName) })
            Raise(name);
    }

    private void ClipChanged(object? sender, PropertyChangedEventArgs args)
    {
        // Clip notifications may arrive from library workers; the shelf marshals them.
        Shelf.OnUi(RaiseAll);
    }

    public void Dispose() => _clip.PropertyChanged -= ClipChanged;
}

/// <summary>
/// The shelf (spec 5.2): rows of cards built from the library query, chips, selection,
/// delete with Undo, share-file preparation per card, and the first-run decision.
/// Filtering stays in <see cref="MainViewModel"/>; the shelf only lays out its result.
/// </summary>
public sealed class ShelfViewModel : ShelfBindable, IDisposable
{
    public static readonly TimeSpan SnackbarDuration = TimeSpan.FromSeconds(6);
    private readonly MainViewModel _vm;
    private readonly Dispatcher _dispatcher;
    private readonly Dictionary<string, ShelfCardItem> _items = new(StringComparer.Ordinal);
    private readonly HashSet<string> _selected = new(StringComparer.Ordinal);
    private readonly HashSet<string> _pendingDelete = new(StringComparer.Ordinal);
    private readonly List<string> _deleteBatch = new();
    private readonly DispatcherTimer _snackbarTimer;
    private readonly CancellationTokenSource _lifetime = new();
    private List<ShelfCardItem> _ordered = new();
    private string _layoutSignature = "";
    private List<IReadOnlyList<ShelfCardItem>> _cardRows = new();
    private string? _anchor;
    private string? _primary;
    private int _columns = 4;
    private bool _syncingSelection;
    private bool _disposed;
    private string _snackbarText = "";
    private string _snackbarAction = "";
    private Action? _snackbarCallback;
    /// <summary>What an Undo snackbar commits when it closes without Undo (a discarded Rewind snapshot).</summary>
    private Action? _snackbarCommit;
    private bool _showFirstRun;
    private bool _windowVisible = true;
    private Task _commitTask = Task.CompletedTask;

    public ShelfViewModel(MainViewModel vm, SpriteService sprites, Dispatcher? dispatcher = null)
    {
        _vm = vm ?? throw new ArgumentNullException(nameof(vm));
        Sprites = sprites ?? throw new ArgumentNullException(nameof(sprites));
        Sprites.SpriteReady += OnSpriteReady;
        _dispatcher = dispatcher ?? Dispatcher.CurrentDispatcher;
        _snackbarTimer = new DispatcherTimer(DispatcherPriority.Normal, _dispatcher) { Interval = SnackbarDuration };
        _snackbarTimer.Tick += (_, _) => DismissSnackbar(commit: true);
        AllChip = new ShelfChipItem(ShelfChip.AllKey, "All", 0);
        FavoritesChip = new ShelfChipItem(ShelfChip.FavoritesKey, "Favorites", 0);
        _vm.FilteredClips.CollectionChanged += FilteredClipsChanged;
        _vm.PropertyChanged += ViewModelChanged;
        Rebuild();
        RefreshFirstRun();
    }

    public MainViewModel Main => _vm;
    public SpriteService Sprites { get; }
    public LibraryObservableCollection<ShelfRow> Rows { get; } = new();
    public ShelfChipItem AllChip { get; }
    public ShelfChipItem FavoritesChip { get; }
    public ObservableCollection<ShelfChipItem> GameChips { get; } = new();
    public ObservableCollection<ShelfChipItem> OverflowGames { get; } = new();
    public bool HasOverflowGames => OverflowGames.Count > 0;
    public int Columns => _columns;
    public IReadOnlyList<ShelfCardItem> OrderedItems => _ordered;
    public IReadOnlyList<ShelfCardItem> SelectedItems => _ordered.Where(item => _selected.Contains(item.Id)).ToList();
    public ShelfCardItem? PrimaryItem => _primary != null && _items.TryGetValue(_primary, out var item) && !_pendingDelete.Contains(_primary) ? item : null;
    public int SelectedCount => _ordered.Count(item => _selected.Contains(item.Id));
    public bool HasMultiSelection => SelectedCount > 1;
    public string SelectionSummary => $"{SelectedCount} selected";
    public string SortLabel => _vm.LibrarySort switch { "Recently Exported" => "Recently exported", var sort => sort };
    public bool ShowFirstRun
    {
        get => _showFirstRun;
        private set { if (Set(ref _showFirstRun, value)) { Raise(nameof(ShowEmptyState)); Raise(nameof(ShowToolbar)); } }
    }
    /// <summary>The toolbar and rows give way to the first-run card (prototype "First run").</summary>
    public bool ShowToolbar => !_showFirstRun;
    public bool ShowEmptyState => _vm.LibraryIsEmpty && !_showFirstRun;
    /// <summary>Hidden cards still waiting on Undo (not yet being deleted).</summary>
    public bool HasPendingDeletes => _deleteBatch.Count > 0;
    /// <summary>The running (or last) delete commit; quitting awaits it.</summary>
    public Task PendingCommit => _commitTask;
    public string SnackbarText { get => _snackbarText; private set => Set(ref _snackbarText, value); }
    public string SnackbarAction { get => _snackbarAction; private set { if (Set(ref _snackbarAction, value)) Raise(nameof(HasSnackbarAction)); } }
    public bool HasSnackbarAction => _snackbarAction.Length > 0;
    public bool IsSnackbarVisible => _snackbarText.Length > 0;

    /// <summary>Raised before pending deletes are committed (the shell releases the player).</summary>
    public event Action? DeletesCommitting;

    internal void OnUi(Action action)
    {
        if (_disposed || _dispatcher.HasShutdownStarted) return;
        if (_dispatcher.CheckAccess()) action();
        else _dispatcher.BeginInvoke(action);
    }

    // ---- Layout ----

    /// <summary>The shelf's content width changed; rows re-wrap only when the column count changes.</summary>
    public void SetAvailableWidth(double width)
    {
        int columns = ShelfLayout.Columns(width);
        if (columns == _columns) return;
        _columns = columns;
        Raise(nameof(Columns));
        BuildRows();
    }

    private void FilteredClipsChanged(object? sender, NotifyCollectionChangedEventArgs args) => OnUi(Rebuild);

    private void ViewModelChanged(object? sender, PropertyChangedEventArgs args)
    {
        OnUi(() =>
        {
            switch (args.PropertyName)
            {
                case nameof(MainViewModel.SelectedClip):
                    SyncSelectionFromModel();
                    break;
                case nameof(MainViewModel.FavoritesOnly):
                case nameof(MainViewModel.GameFilter):
                    RefreshChipSelection();
                    break;
                case nameof(MainViewModel.LibrarySort):
                    Raise(nameof(SortLabel));
                    break;
                case nameof(MainViewModel.LibraryHasClips):
                case nameof(MainViewModel.Settings):
                    RefreshFirstRun();
                    break;
                case nameof(MainViewModel.LibraryIsEmpty):
                    Raise(nameof(ShowEmptyState));
                    break;
            }
        });
    }

    /// <summary>Re-reads the library result, chips and selection.</summary>
    public void Rebuild()
    {
        if (_disposed) return;
        var visible = _vm.FilteredClips.Where(clip => !_pendingDelete.Contains(clip.Id)).ToList();
        var live = new HashSet<string>(_vm.AllClips.Select(clip => clip.Id), StringComparer.Ordinal);
        foreach (var clip in visible) live.Add(clip.Id);
        foreach (var stale in _items.Keys.Where(id => !live.Contains(id)).ToList())
        {
            _items[stale].Dispose();
            _items.Remove(stale);
            _selected.Remove(stale);
        }
        _ordered = new List<ShelfCardItem>(visible.Count);
        foreach (var clip in visible)
        {
            if (_items.TryGetValue(clip.Id, out var item)) item.Rebind(clip);
            else _items[clip.Id] = item = new ShelfCardItem(this, clip);
            _ordered.Add(item);
        }
        BuildRows(force: false);
        RebuildChips();
        SyncSelectionFromModel();
        RaiseSelection();
        Raise(nameof(ShowEmptyState));
    }

    private void BuildRows(bool force = true)
    {
        // Availability refreshes re-run the library query with the same result; keep the
        // realized cards (and the scroll position) when nothing visible changed.
        string signature = _vm.LibrarySort + "|" + _columns + "|" + DateTime.Now.Date.ToString("yyyyMMdd") + "|" +
                           string.Join(",", _ordered.Select(item => _vm.LibrarySort == "Game" ? item.Id + ":" + item.Clip.GameGroup : item.Id));
        if (!force && signature == _layoutSignature && Rows.Count > 0)
        {
            _ordered = _cardRows.SelectMany(row => row).ToList(); // Keyboard order follows the screen.
            return;
        }
        _layoutSignature = signature;
        var byId = _ordered.ToDictionary(item => item.Id, StringComparer.Ordinal);
        var sections = ShelfLayout.Sections(_ordered.Select(item => item.Clip).ToList(), _vm.LibrarySort, DateTime.Now);
        var specs = ShelfLayout.Rows(sections.Select(section =>
            (section.Header, (IReadOnlyList<ShelfCardItem>)section.Clips.Select(clip => byId[clip.Id]).ToList())), _columns);
        var rows = new List<ShelfRow>(specs.Count);
        _cardRows = new List<IReadOnlyList<ShelfCardItem>>();
        foreach (var spec in specs)
        {
            if (spec.IsHeader) rows.Add(new ShelfHeaderRow(spec.Header!, spec.GroupCount));
            else
            {
                rows.Add(new ShelfCardRow(spec.Items, _columns));
                _cardRows.Add(spec.Items);
            }
        }
        // Sections may reorder clips (Oldest groups); keyboard order follows what is on screen.
        _ordered = _cardRows.SelectMany(row => row).ToList();
        Rows.ReplaceAll(rows);
    }

    // ---- Chips, sort and filters ----

    private void RebuildChips()
    {
        var all = _vm.AllClips;
        AllChip.Count = all.Count;
        FavoritesChip.Count = all.Count(clip => clip.IsFavorite);
        var (chips, overflow) = ShelfChips.Games(all);
        Sync(GameChips, chips);
        Sync(OverflowGames, overflow);
        Raise(nameof(HasOverflowGames));
        RefreshChipSelection();

        static void Sync(ObservableCollection<ShelfChipItem> target, IReadOnlyList<ShelfChip> source)
        {
            bool same = target.Count == source.Count && target.Zip(source).All(pair => pair.First.Key == pair.Second.Key);
            if (same)
            {
                for (int i = 0; i < source.Count; i++) target[i].Count = source[i].Count;
                return;
            }
            target.Clear();
            foreach (var chip in source) target.Add(new ShelfChipItem(chip.Key, chip.Label, chip.Count));
        }
    }

    private void RefreshChipSelection()
    {
        string key = ShelfChips.KeyFor(_vm.FavoritesOnly, _vm.GameFilter);
        AllChip.IsChecked = key == ShelfChip.AllKey;
        FavoritesChip.IsChecked = key == ShelfChip.FavoritesKey;
        foreach (var chip in GameChips.Concat(OverflowGames))
            chip.IsChecked = string.Equals(chip.Key, key, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>All, Favorites or a game. Chips are exclusive; source, date and search still apply.</summary>
    public void SelectChip(string key)
    {
        var (favorites, game) = ShelfChips.Apply(key);
        if (_vm.GameFilter != game) _vm.GameFilter = game;
        if (_vm.FavoritesOnly != favorites) _vm.FavoritesOnly = favorites;
        RefreshChipSelection();
    }

    public void SetSort(string sort)
    {
        if (_vm.LibrarySortChoices.Contains(sort)) _vm.LibrarySort = sort;
        Raise(nameof(SortLabel));
    }

    // ---- Selection ----

    public ShelfCardItem? Find(string id) => _items.TryGetValue(id, out var item) && !_pendingDelete.Contains(id) ? item : null;

    /// <summary>A click on a card: plain selects, Ctrl toggles, Shift selects a range (Explorer rules).</summary>
    public void Click(ShelfCardItem item, bool ctrl, bool shift)
    {
        var (selected, anchor) = ShelfSelection.Click(_ordered.Select(i => i.Id).ToList(), _selected, _anchor, item.Id, ctrl, shift);
        _anchor = anchor;
        string? primary = selected.Contains(item.Id) ? item.Id : selected.FirstOrDefault();
        ApplySelection(selected, primary);
    }

    public void SelectOnly(ShelfCardItem item)
    {
        _anchor = item.Id;
        ApplySelection(new[] { item.Id }, item.Id);
    }

    /// <summary>Right-click keeps a multi-selection that contains the card; otherwise selects only it.</summary>
    public void EnsureSelected(ShelfCardItem item)
    {
        if (!_selected.Contains(item.Id)) SelectOnly(item);
    }

    public void SelectAll() => ApplySelection(_ordered.Select(item => item.Id).ToList(), _primary ?? _ordered.FirstOrDefault()?.Id);

    public void ClearMultiSelection()
    {
        if (PrimaryItem is { } primary) SelectOnly(primary);
    }

    /// <summary>Arrow keys: the card the selection moves to, or null.</summary>
    public ShelfCardItem? Move(ShelfMove move, bool extend)
    {
        if (_cardRows.Count == 0) return null;
        var current = PrimaryItem;
        int row = 0, column = 0;
        if (current != null)
        {
            for (int r = 0; r < _cardRows.Count; r++)
            {
                int c = IndexOf(_cardRows[r], current);
                if (c >= 0) { row = r; column = c; break; }
            }
        }
        var (toRow, toColumn) = current == null ? (0, 0) : ShelfNavigation.Move(row, column, _cardRows.Select(r => r.Count).ToList(), move);
        var target = _cardRows[toRow][toColumn];
        if (extend) Click(target, ctrl: false, shift: true);
        else SelectOnly(target);
        return target;

        static int IndexOf(IReadOnlyList<ShelfCardItem> items, ShelfCardItem item)
        {
            for (int i = 0; i < items.Count; i++) if (ReferenceEquals(items[i], item)) return i;
            return -1;
        }
    }

    /// <summary>The visual row index (headers included) that holds a card, for bringing it into view.</summary>
    public int RowIndexOf(ShelfCardItem item)
    {
        for (int i = 0; i < Rows.Count; i++)
            if (Rows[i] is ShelfCardRow row && row.Items.Contains(item)) return i;
        return -1;
    }

    private void ApplySelection(IReadOnlyCollection<string> ids, string? primary)
    {
        _selected.Clear();
        foreach (string id in ids) _selected.Add(id);
        _primary = primary;
        foreach (var item in _items.Values) item.IsSelected = _selected.Contains(item.Id);
        RaiseSelection();
        var clip = PrimaryItem?.Clip;
        if (clip != null && !ReferenceEquals(_vm.SelectedClip, clip))
        {
            _syncingSelection = true;
            try { _vm.SelectedClip = clip; }
            finally { _syncingSelection = false; }
            // Unsaved clip details can refuse the change; follow the model.
            if (!ReferenceEquals(_vm.SelectedClip, clip)) SyncSelectionFromModel(force: true);
        }
    }

    private void SyncSelectionFromModel(bool force = false)
    {
        if (_syncingSelection && !force) return;
        var clip = _vm.SelectedClip;
        if (clip == null)
        {
            if (_primary != null && !_items.ContainsKey(_primary)) _primary = null;
            return;
        }
        if (!force && _selected.Contains(clip.Id) && _primary == clip.Id) return;
        if (!force && _selected.Contains(clip.Id)) { _primary = clip.Id; RaiseSelection(); return; }
        _selected.Clear();
        _selected.Add(clip.Id);
        _primary = _anchor = clip.Id;
        foreach (var item in _items.Values) item.IsSelected = _selected.Contains(item.Id);
        RaiseSelection();
    }

    private void RaiseSelection()
    {
        Raise(nameof(SelectedCount));
        Raise(nameof(HasMultiSelection));
        Raise(nameof(SelectionSummary));
        Raise(nameof(PrimaryItem));
    }

    // ---- Favorite ----

    /// <summary>Favorite the cards, or unfavorite them when every one is already a favorite.</summary>
    public void ToggleFavorite(IReadOnlyList<ShelfCardItem> items)
    {
        if (items.Count == 0) return;
        bool favorite = !items.All(item => item.IsFavorite);
        _ = _vm.SetFavoriteAsync(items.Select(item => item.Clip).ToList(), favorite);
    }

    // ---- Delete with Undo (spec 5.2) ----

    /// <summary>Hides the cards now and deletes them when the Undo snackbar closes.</summary>
    public void BeginDelete(IReadOnlyList<ShelfCardItem> items)
    {
        if (items.Count == 0) return;
        BeginDelete(items.Select(item => item.Clip).ToList());
    }

    /// <summary>
    /// The same Undo batch for clips that may not have a card on screen (the editor's Delete:
    /// the shell returns to the shelf, which shows the Undo snackbar).
    /// </summary>
    public void BeginDelete(IReadOnlyList<ClipMetadata> clips)
    {
        if (clips.Count == 0) return;
        CommitPendingDeletes(); // One Undo at a time.
        foreach (var clip in clips) _pendingDelete.Add(clip.Id);
        _deleteBatch.Clear();
        _deleteBatch.AddRange(clips.Select(clip => clip.Id));
        int count = clips.Count;
        int importedCount = clips.Count(clip => clip.IsImported);
        int flickCount = count - importedCount;
        string text = (flickCount, importedCount) switch
        {
            (0, 1) => "Clip removed from Flick. The file stays in its folder.",
            (0, _) => $"{importedCount} clips removed from Flick. The files stay in their folders.",
            (1, 0) => "Clip moved to the Recycle Bin.",
            (_, 0) => $"{flickCount} clips moved to the Recycle Bin.",
            _ => $"{flickCount} moved to the Recycle Bin; {importedCount} removed from Flick (files kept)."
        };
        // Pick the next card before the rows change, so the keyboard keeps a place.
        var next = NextAfter(clips.Select(clip => clip.Id).ToHashSet(StringComparer.Ordinal));
        Rebuild();
        if (next != null) SelectOnly(next);
        ShowSnackbar(text, "Undo", UndoDelete);
        Raise(nameof(HasPendingDeletes));
    }

    private ShelfCardItem? NextAfter(HashSet<string> ids)
    {
        int last = _ordered.FindLastIndex(item => ids.Contains(item.Id));
        for (int i = last + 1; i < _ordered.Count; i++) if (!ids.Contains(_ordered[i].Id)) return _ordered[i];
        for (int i = last - 1; i >= 0; i--) if (!ids.Contains(_ordered[i].Id)) return _ordered[i];
        return null;
    }

    public void UndoDelete()
    {
        if (_deleteBatch.Count == 0) return;
        foreach (string id in _deleteBatch) _pendingDelete.Remove(id);
        string first = _deleteBatch[0];
        _deleteBatch.Clear();
        DismissSnackbar(commit: false);
        Rebuild();
        if (Find(first) is { } restored) SelectOnly(restored);
        Raise(nameof(HasPendingDeletes));
    }

    /// <summary>Deletes what the snackbar was holding (it closed, the window hid, or Flick is quitting).</summary>
    public void CommitPendingDeletes() => _ = CommitPendingDeletesAsync();

    /// <summary>
    /// Starts deleting the Undo batch on a worker (one Recycle Bin operation, one index write).
    /// The cards stay hidden until the library reloads. Commits run one after another.
    /// </summary>
    public Task CommitPendingDeletesAsync()
    {
        if (_deleteBatch.Count == 0) return _commitTask;
        var ids = _deleteBatch.ToList();
        _deleteBatch.Clear();
        Raise(nameof(HasPendingDeletes));
        DeletesCommitting?.Invoke();
        _commitTask = CommitAsync(_commitTask, ids);
        return _commitTask;
    }

    private async Task CommitAsync(Task previous, List<string> ids)
    {
        try { await previous; } catch { /* The earlier batch reported its own failure. */ }
        try { await _vm.DeleteClipsAsync(ids); }
        finally
        {
            await UiThread.On(_dispatcher); // The rows are bound: rebuild them on the UI thread.
            foreach (string id in ids) _pendingDelete.Remove(id);
            if (!_disposed) Rebuild();
        }
    }

    // ---- Snackbar ----

    /// <summary>
    /// Shows one message. A message without an action replaces an Undo snackbar, so the deletes
    /// it was holding are committed first: Undo is never silently lost (and never offered
    /// for clips the user can no longer see being undone).
    /// </summary>
    public void ShowSnackbar(string text, string action = "", Action? callback = null)
    {
        RunSnackbarCommit(); // A replaced Undo snackbar commits what it was holding.
        if (callback == null) CommitPendingDeletes();
        _snackbarTimer.Stop();
        _snackbarCallback = callback;
        SnackbarAction = callback == null ? "" : action;
        SnackbarText = text;
        Raise(nameof(IsSnackbarVisible));
        if (_windowVisible) _snackbarTimer.Start(); // No timers while hidden (spec 6.1).
    }

    /// <summary>
    /// An Undo snackbar for something other than clip deletes (R2: "Rewind discarded"). Closing it
    /// any way but Undo runs <paramref name="commit"/>: the 6 s timeout (visible window only), a
    /// later message, hiding the window, leaving the shelf for the editor, or quitting.
    /// </summary>
    public void ShowUndoSnackbar(string text, Action undo, Action commit)
    {
        ArgumentNullException.ThrowIfNull(undo);
        ArgumentNullException.ThrowIfNull(commit);
        CommitPendingDeletes(); // One Undo at a time.
        ShowSnackbar(text, "Undo", undo);
        _snackbarCommit = commit;
    }

    public bool HasPendingSnackbarCommit => _snackbarCommit != null;

    private void RunSnackbarCommit()
    {
        var commit = _snackbarCommit;
        _snackbarCommit = null;
        if (commit == null) return;
        try { commit(); }
        catch (Exception error) { FlickLog.Write("Shelf", "Snackbar commit failed: " + FlickLog.Describe(error)); }
    }

    public void InvokeSnackbarAction()
    {
        var callback = _snackbarCallback;
        _snackbarCallback = null;
        _snackbarCommit = null; // Undo: nothing to commit.
        callback?.Invoke();
    }

    public void DismissSnackbar(bool commit)
    {
        RunSnackbarCommit();
        _snackbarTimer.Stop();
        _snackbarCallback = null;
        SnackbarText = "";
        SnackbarAction = "";
        Raise(nameof(IsSnackbarVisible));
        if (commit) CommitPendingDeletes();
    }

    /// <summary>
    /// Leaving the shelf (opening the editor or Rewind): pending deletes commit, and an Undo
    /// snackbar closes with them so no dead Undo stays on screen. Other messages stay.
    /// </summary>
    public void CommitAndCloseUndo()
    {
        if (HasSnackbarAction && (HasPendingDeletes || _snackbarCommit != null)) DismissSnackbar(commit: true);
        else CommitPendingDeletes();
    }

    /// <summary>Spec 6.1: no timers while hidden. Pending deletes are committed rather than left waiting.</summary>
    public void OnWindowHidden()
    {
        _windowVisible = false;
        DismissSnackbar(commit: true);
    }

    public void OnWindowShown()
    {
        _windowVisible = true;
        if (IsSnackbarVisible) _snackbarTimer.Start();
    }

    // ---- Share files (drag-out and Ctrl+C) ----

    /// <summary>The prepared Discord file for a card when it is current, without exporting.</summary>
    public bool TryGetReady(ShelfCardItem item, out string path) =>
        _vm.ShareService.TryGetReady(item.Clip, _vm.TargetSizeMb, out path);

    /// <summary>
    /// Makes sure a Discord share file exists, showing progress on the card as the horizon
    /// band. Returns the file, or null when it could not be prepared (the snackbar says why).
    /// </summary>
    public async Task<string?> PrepareAsync(ShelfCardItem item)
    {
        if (item.IsPreparing) return null;
        if (TryGetReady(item, out string ready)) return ready;
        if (!item.Clip.IsAvailableForUi && item.Clip.HasKnownAvailability)
        {
            ShowSnackbar("The original video is offline. Reconnect its folder to share it.");
            return null;
        }
        item.PrepareProgress = 0;
        item.IsPreparing = true;
        var progress = new Progress<ExportProgress>(update => item.PrepareProgress = update.Percent / 100d);
        try
        {
            string? path = await _vm.ShareService.EnsureShareFileAsync(item.Clip, _vm.TargetSizeMb, progress, _lifetime.Token);
            await UiThread.On(_dispatcher);
            if (path == null) ShowSnackbar("Couldn't prepare this clip for Discord. Open it to see why.");
            return path;
        }
        catch (OperationCanceledException) { return null; }
        catch (Exception error)
        {
            await UiThread.On(_dispatcher);
            ShowSnackbar("Couldn't prepare this clip for Discord. " + FirstLine(error.Message));
            return null;
        }
        finally
        {
            await UiThread.On(_dispatcher);
            item.IsPreparing = false;
            item.RaiseAll();
            if (ReferenceEquals(_vm.SelectedClip, item.Clip)) _vm.RecheckShareReadiness();
        }
    }

    /// <summary>Ctrl+C: copies the Discord file(s), exporting first when needed ("Copied, paste in Discord").</summary>
    public async Task CopyAsync(IReadOnlyList<ShelfCardItem> items)
    {
        if (items.Count == 0) return;
        if (items.Count == 1)
        {
            var item = items[0];
            if (!TryGetReady(item, out _) && await PrepareAsync(item) == null) return;
            try
            {
                bool copied = await _vm.ShareService.CopyForDiscordAsync(item.Clip, _vm.TargetSizeMb, _lifetime.Token);
                await UiThread.On(_dispatcher);
                if (copied) ShowSnackbar("Copied, paste in Discord");
            }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                await UiThread.On(_dispatcher);
                ShowSnackbar("Couldn't copy the file. " + FirstLine(error.Message));
            }
            return;
        }
        var paths = new List<string>();
        foreach (var item in items)
        {
            string? path = TryGetReady(item, out string ready) ? ready : await PrepareAsync(item);
            if (path != null) paths.Add(path);
        }
        if (paths.Count == 0) return;
        await UiThread.On(_dispatcher); // The clipboard needs the STA UI thread.
        try
        {
            var files = new System.Collections.Specialized.StringCollection();
            files.AddRange(paths.ToArray());
            System.Windows.Clipboard.SetFileDropList(files);
            ShowSnackbar(paths.Count == items.Count ? $"Copied {paths.Count} clips, paste in Discord"
                : $"Copied {paths.Count} of {items.Count} clips, paste in Discord");
        }
        catch (Exception error) { ShowSnackbar("Couldn't copy the files. " + FirstLine(error.Message)); }
    }

    /// <summary>Batch "Export for Discord": prepares each selected card in turn.</summary>
    public async Task PrepareAllAsync(IReadOnlyList<ShelfCardItem> items)
    {
        int ready = 0;
        foreach (var item in items)
            if (await PrepareAsync(item) != null) ready++;
        await UiThread.On(_dispatcher);
        if (items.Count > 1) ShowSnackbar(ready == items.Count ? $"{ready} clips ready for Discord" : $"{ready} of {items.Count} clips ready for Discord");
    }

    private static string FirstLine(string message)
    {
        string line = (message ?? "").Split('\n')[0].Trim();
        return line.Length > 96 ? line[..95] + "…" : line;
    }

    // ---- Sprites ----

    /// <summary>Settings → Storage cleared the previews: every card on screen requests its strip again.</summary>
    public void OnPreviewsCleared() => OnUi(() =>
    {
        foreach (var item in _items.Values) item.NotifyPreviewsCleared();
    });

    private void OnSpriteReady(string clipId) => OnUi(() =>
    {
        if (_items.TryGetValue(clipId, out var item)) item.NotifySpriteReady();
    });

    // ---- First run ----

    public void RefreshFirstRun() =>
        ShowFirstRun = ShellPresentation.ShowFirstRun(_vm.Settings.HasCompletedFirstRun, _vm.LibraryHasClips);

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _snackbarTimer.Stop();
        _lifetime.Cancel();
        Sprites.SpriteReady -= OnSpriteReady;
        _vm.FilteredClips.CollectionChanged -= FilteredClipsChanged;
        _vm.PropertyChanged -= ViewModelChanged;
        foreach (var item in _items.Values) item.Dispose();
        _items.Clear();
    }
}
