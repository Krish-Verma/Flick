using System;
using System.ComponentModel;
using System.IO;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using LocalClip.App.Services;
using LocalClip.App.ViewModels;
using LocalClip.App.Views;
using LocalClip.Core.Rules;
using Brush = System.Windows.Media.Brush;
using Brushes = System.Windows.Media.Brushes;
using Color = System.Windows.Media.Color;
using Colors = System.Windows.Media.Colors;
using Point = System.Windows.Point;
using Image = System.Windows.Controls.Image;

namespace LocalClip.App.Views.Components;

/// <summary>
/// One shelf card. Hover scrub is user-driven: the frame under the pointer is picked from
/// the clip's sprite strip (no animation); without a strip the still stays. Selection,
/// open, drag-out and the context menu are handled by the owning <see cref="ShelfView"/>.
/// </summary>
public partial class ClipCard : UserControl
{
    private ShelfCardItem? _item;
    private ShelfView? _owner;
    private ImageBrush? _scrubBrush;
    private int _hoverGeneration;
    private int _stillGeneration;
    private int _lastFrame = -1;
    private readonly RectangleGeometry _clip = new() { RadiusX = 12, RadiusY = 12 };

    public ClipCard()
    {
        InitializeComponent();
        ThumbHost.Clip = _clip;
        DataContextChanged += OnDataContextChanged;
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
        // A card realized again (same data, cached row) asks for its strip and still too;
        // hiding releases sprite brushes so decoded strips are not retained while in the tray.
        IsVisibleChanged += (_, e) =>
        {
            if (e.NewValue is true) Realized();
            else if (e.NewValue is false)
            {
                EndScrub();
                _stillGeneration++;
                StillSurface.Fill = null;
                StillSurface.Visibility = Visibility.Collapsed;
            }
        };
        MouseEnter += (_, _) => UpdateChrome();
        MouseLeave += (_, _) => UpdateChrome();
        PreviewMouseLeftButtonDown += OnPreviewMouseLeftButtonDown;
        PreviewMouseMove += OnPreviewMouseMove;
        PreviewMouseLeftButtonUp += (_, e) =>
        {
            _pressPoint = null;
            if (_item != null && !IsWithin(e.OriginalSource as DependencyObject, BtnStar)) Owner?.OnCardReleased(_item);
        };
        PreviewMouseRightButtonDown += (_, _) => { if (_item != null) Owner?.OnCardContext(this, _item); };
        GotKeyboardFocus += (_, _) => UpdateChrome();
        LostKeyboardFocus += (_, _) => UpdateChrome();
    }

    public ShelfCardItem? Item => _item;
    private ShelfView? Owner => _owner ??= FindOwner(this);

    private static ShelfView? FindOwner(DependencyObject node)
    {
        for (var current = VisualTreeHelper.GetParent(node); current != null; current = VisualTreeHelper.GetParent(current))
            if (current is ShelfView shelf) return shelf;
        return null;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        _owner = FindOwner(this);
        Realized();
    }

    /// <summary>
    /// The card is on screen with its clip: queue its sprite strip (generated only while idle; a
    /// strip that exists is a no-op) and load the still. Runs on load, on a new clip, when a
    /// cached card becomes visible again, and after Clear previews.
    /// </summary>
    private void Realized()
    {
        if (_item == null || !IsLoaded) return;
        _item.Shelf.Sprites.Request(_item.Clip);
        LoadStillIfNeeded();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        EndScrub();
        _stillGeneration++;
        StillSurface.Fill = null;
        StillSurface.Visibility = Visibility.Collapsed;
    }

    private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (_item != null) _item.PropertyChanged -= ItemChanged;
        _item = e.NewValue as ShelfCardItem;
        if (_item != null) _item.PropertyChanged += ItemChanged;
        // A recycled card must never show the previous clip's frames.
        EndScrub();
        _stillGeneration++;
        StillSurface.Fill = null;
        StillSurface.Visibility = Visibility.Collapsed;
        UpdateChrome();
        Realized();
    }

    private void ItemChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(ShelfCardItem.ThumbnailPath)) LoadStillIfNeeded();
        if (e.PropertyName is nameof(ShelfCardItem.PreviewsRevision)) Realized();
        if (e.PropertyName is nameof(ShelfCardItem.SpriteRevision))
        {
            // The strip just landed: show it as the still, and start scrubbing if the pointer is here.
            LoadStillIfNeeded();
            if (ThumbHost.IsMouseOver && _scrubBrush == null) ThumbHost_MouseEnter(ThumbHost, null);
        }
        if (e.PropertyName is nameof(ShelfCardItem.IsFavorite) or nameof(ShelfCardItem.IsPreparing) or nameof(ShelfCardItem.HasReady)
            or nameof(ShelfCardItem.IsSelected) or nameof(ShelfCardItem.ReadyText) or null)
            UpdateChrome();
    }

    private void UpdateChrome()
    {
        bool hovered = IsMouseOver;
        bool favorite = _item?.IsFavorite == true;
        bool preparing = _item?.IsPreparing == true;
        BtnStar.Visibility = favorite || hovered || IsKeyboardFocusWithin ? Visibility.Visible : Visibility.Collapsed;
        StarIcon.Style = (Style)FindResource(favorite ? "Flick.Icon.Solid" : "Flick.Icon");
        StarIcon.Foreground = (Brush)FindResource(favorite ? "Flick.Brush.Warning" : "Flick.Brush.Text1");
        BtnStar.ToolTip = favorite ? "Remove from favorites" : "Favorite";
        System.Windows.Automation.AutomationProperties.SetName(BtnStar, favorite ? "Remove from favorites" : "Favorite");
        PrepareOverlay.Visibility = preparing ? Visibility.Visible : Visibility.Collapsed;
        ReadyChip.Visibility = _item?.HasReady == true ? Visibility.Visible : Visibility.Collapsed;
        DurationBadge.Visibility = preparing ? Visibility.Collapsed : Visibility.Visible;
        ThumbStroke.BorderBrush = (Brush)FindResource(hovered ? "Flick.Brush.StrokeHover" : "Flick.Brush.Stroke");
        bool selected = _item?.IsSelected == true;
        SelectionChrome.Background = selected ? (Brush)FindResource("Flick.Brush.Hover") : Brushes.Transparent;
        SelectionChrome.BorderBrush = selected ? (Brush)FindResource("Flick.Brush.BorderStrong") : Brushes.Transparent;
    }

    private void ThumbHost_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        // 16:9 from the column width; only width changes trigger a new height.
        if (e.WidthChanged)
        {
            double height = Math.Round(e.NewSize.Width * 9 / 16);
            if (Math.Abs(ThumbHost.Height - height) > 0.5) ThumbHost.Height = height;
        }
        _clip.Rect = new Rect(0, 0, ThumbHost.ActualWidth, ThumbHost.ActualHeight);
    }

    // ---- Still from the sprite strip when a clip has no thumbnail (imported libraries) ----

    private async void LoadStillIfNeeded()
    {
        if (_item == null) { StillSurface.Visibility = Visibility.Collapsed; return; }
        int generation = ++_stillGeneration;
        var item = _item;
        // A ThumbnailPath whose file is gone counts as no thumbnail: fall back to the sprite's
        // middle frame, then the placeholder. The file check runs off the UI thread (spec 6.4).
        string thumbnail = item.ThumbnailPath;
        bool hasThumbnail = false;
        if (!string.IsNullOrWhiteSpace(thumbnail))
        {
            try { hasThumbnail = await Task.Run(() => File.Exists(thumbnail)); }
            catch { hasThumbnail = false; }
            await UiThread.Of(this);
            if (generation != _stillGeneration || !ReferenceEquals(item, _item)) return;
        }
        if (hasThumbnail)
        {
            StillSurface.Visibility = Visibility.Collapsed;
            return;
        }
        BitmapSource? strip;
        try { strip = await item.Shelf.Sprites.GetAsync(item.Clip); }
        catch { return; }
        await UiThread.Of(this);
        if (strip == null || generation != _stillGeneration || !ReferenceEquals(item, _item)) return;
        StillSurface.Fill = FrameBrush(strip, SpriteStrip.FrameCount / 2);
        StillSurface.Visibility = Visibility.Visible;
    }

    // ---- Hover scrub ----

    private async void ThumbHost_MouseEnter(object sender, MouseEventArgs? e)
    {
        if (_item == null) return;
        int generation = ++_hoverGeneration;
        var item = _item;
        BitmapSource? strip;
        try { strip = await item.Shelf.Sprites.GetAsync(item.Clip); }
        catch { return; }
        await UiThread.Of(this);
        if (strip == null || generation != _hoverGeneration || !ReferenceEquals(item, _item) || !ThumbHost.IsMouseOver) return;
        _scrubBrush = FrameBrush(strip, 0);
        _lastFrame = -1;
        ScrubSurface.Fill = _scrubBrush;
        ScrubSurface.Visibility = Visibility.Visible;
        ScrubLine.Visibility = Visibility.Visible;
        Scrub(Mouse.GetPosition(ThumbHost).X);
    }

    private void ThumbHost_MouseMove(object sender, MouseEventArgs e)
    {
        if (_scrubBrush != null) Scrub(e.GetPosition(ThumbHost).X);
    }

    private void ThumbHost_MouseLeave(object sender, MouseEventArgs e) => EndScrub();

    private void Scrub(double x)
    {
        if (_scrubBrush == null) return;
        double width = ThumbHost.ActualWidth;
        int frame = SpriteStrip.FrameIndex(x, width);
        if (frame != _lastFrame)
        {
            _lastFrame = frame;
            _scrubBrush.Viewbox = new Rect(SpriteStrip.ViewboxX(frame), 0, 1d / SpriteStrip.FrameCount, 1);
        }
        ScrubLine.Margin = new Thickness(Math.Clamp(x, 0, Math.Max(0, width - 2)), 0, 0, 0);
    }

    private void EndScrub()
    {
        _hoverGeneration++;
        _scrubBrush = null;
        ScrubSurface.Fill = null;
        ScrubSurface.Visibility = Visibility.Collapsed;
        ScrubLine.Visibility = Visibility.Collapsed;
    }

    private static ImageBrush FrameBrush(BitmapSource strip, int frame) => new(strip)
    {
        ViewboxUnits = BrushMappingMode.RelativeToBoundingBox,
        Viewbox = new Rect(SpriteStrip.ViewboxX(frame), 0, 1d / SpriteStrip.FrameCount, 1),
        Stretch = Stretch.UniformToFill
    };

    // ---- Input, handed to the shelf ----

    private Point? _pressPoint;

    private void OnPreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (_item == null || IsWithin(e.OriginalSource as DependencyObject, BtnStar)) return;
        _pressPoint = e.GetPosition(this);
        Owner?.OnCardPressed(this, _item, e);
    }

    private void OnPreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (_item == null || _pressPoint is not { } start) return;
        if (e.LeftButton != MouseButtonState.Pressed) { _pressPoint = null; return; }
        var position = e.GetPosition(this);
        if (Math.Abs(position.X - start.X) < SystemParameters.MinimumHorizontalDragDistance &&
            Math.Abs(position.Y - start.Y) < SystemParameters.MinimumVerticalDragDistance) return;
        _pressPoint = null;
        EndScrub();
        Owner?.OnCardDragged(this, _item);
    }

    private void Star_Click(object sender, RoutedEventArgs e)
    {
        if (_item != null) Owner?.OnCardStar(_item);
    }

    private static bool IsWithin(DependencyObject? node, DependencyObject ancestor)
    {
        for (var current = node; current != null; current = current is Visual or System.Windows.Media.Media3D.Visual3D
                 ? VisualTreeHelper.GetParent(current) : LogicalTreeHelper.GetParent(current))
            if (ReferenceEquals(current, ancestor)) return true;
        return false;
    }
}
