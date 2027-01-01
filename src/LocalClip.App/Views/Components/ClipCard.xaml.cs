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
    public static BooleanToVisibilityConverter BoolToVis { get; } = new();
    public static SolidColorBrush BadgeFill { get; } = CreateFrozenBadgeFill();
    public static LinearGradientBrush PrepareOverlayMask { get; } = CreateFrozenPrepareOverlayMask();

    private static Style? s_iconStyle;
    private static Style? s_iconSolidStyle;

    private ShelfCardItem? _item;
    private bool _itemSubscribed;
    private ShelfView? _owner;
    private ImageBrush? _scrubBrush;
    private int _hoverGeneration;
    private int _stillGeneration;
    private string? _inFlightThumbnailPath;
    private string? _verifiedThumbnailPath;
    private int _lastFrame = -1;
    private bool _lastStarVisible;
    private bool _lastFavorite;
    private bool _lastPreparing;
    private bool _lastHasReady;
    private bool _lastHovered;
    private bool _lastSelected;
    private readonly RectangleGeometry _clip = new() { RadiusX = 12, RadiusY = 12 };

    private static SolidColorBrush CreateFrozenBadgeFill()
    {
        var color = System.Windows.Application.Current?.TryFindResource("Flick.Color.Canvas") is Color canvas
            ? canvas
            : Color.FromRgb(0x0D, 0x0A, 0x14);
        var brush = new SolidColorBrush(color) { Opacity = 0.78 };
        brush.Freeze();
        return brush;
    }

    private static LinearGradientBrush CreateFrozenPrepareOverlayMask()
    {
        var brush = new LinearGradientBrush
        {
            StartPoint = new Point(0, 0),
            EndPoint = new Point(0, 1),
            GradientStops =
            {
                new GradientStop(Colors.Transparent, 0),
                new GradientStop(Colors.Black, 0.7)
            }
        };
        brush.Freeze();
        return brush;
    }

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
                _inFlightThumbnailPath = null;
                _verifiedThumbnailPath = null;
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

    private void AttachItem()
    {
        if (_item == null || _itemSubscribed) return;
        _item.PropertyChanged += ItemChanged;
        _itemSubscribed = true;
    }

    private void DetachItem()
    {
        if (_item == null || !_itemSubscribed) return;
        _item.PropertyChanged -= ItemChanged;
        _itemSubscribed = false;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        _owner = FindOwner(this);
        AttachItem();
        UpdateChrome();
        Realized();
    }

    /// <summary>
    /// The card is on screen with its clip: queue its sprite strip (generated only while idle; a
    /// strip that exists is a no-op) and load the still. Runs on load, on a new clip, when a
    /// cached card becomes visible again, and after Clear previews.
    /// </summary>
    private void Realized()
    {
        if (_item == null || !IsLoaded || !IsVisible) return;
        _item.Shelf.Sprites.Request(_item.Clip);
        LoadStillIfNeeded();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        // Detach from ShelfCardItem so scrolled-away cards are never pinned in memory by ShelfViewModel._items.
        DetachItem();
        _owner = null;
        EndScrub();
        _stillGeneration++;
        _inFlightThumbnailPath = null;
        _verifiedThumbnailPath = null;
        StillSurface.Fill = null;
        StillSurface.Visibility = Visibility.Collapsed;
    }

    private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        DetachItem();
        _item = e.NewValue as ShelfCardItem;
        // Only subscribe while loaded so containers dropped before Loaded never stay pinned by ShelfViewModel._items.
        if (IsLoaded) AttachItem();
        // A recycled card must never show the previous clip's frames.
        EndScrub();
        _stillGeneration++;
        _inFlightThumbnailPath = null;
        _verifiedThumbnailPath = null;
        StillSurface.Fill = null;
        StillSurface.Visibility = Visibility.Collapsed;
        UpdateChrome();
        Realized();
    }

    protected override System.Windows.Size MeasureOverride(System.Windows.Size constraint)
    {
        // Offscreen snapshot harnesses (Flick.UiRender) measure and rasterize without firing
        // Loaded, so sync chrome from _item before measuring when detached from a live Window.
        if (!IsLoaded && _item != null) UpdateChrome();
        return base.MeasureOverride(constraint);
    }

    private void ItemChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(ShelfCardItem.ThumbnailPath))
        {
            _inFlightThumbnailPath = null;
            _verifiedThumbnailPath = null;
            LoadStillIfNeeded(forceReload: true);
        }
        if (e.PropertyName is nameof(ShelfCardItem.PreviewsRevision))
        {
            _inFlightThumbnailPath = null;
            _verifiedThumbnailPath = null;
            Realized();
        }
        if (e.PropertyName is nameof(ShelfCardItem.SpriteRevision))
        {
            // The strip just landed: show it as the still if no thumbnail exists, and start scrubbing if the pointer is here.
            if (string.IsNullOrWhiteSpace(_item?.ThumbnailPath) ||
                !string.Equals(_verifiedThumbnailPath, _item.ThumbnailPath, StringComparison.Ordinal))
            {
                LoadStillIfNeeded(forceReload: true);
            }
            if (ThumbHost.IsMouseOver && _scrubBrush == null) ThumbHost_MouseEnter(ThumbHost, null);
        }
        if (e.PropertyName is nameof(ShelfCardItem.IsFavorite) or nameof(ShelfCardItem.IsPreparing) or nameof(ShelfCardItem.HasReady)
            or nameof(ShelfCardItem.IsSelected) or nameof(ShelfCardItem.ReadyText) or null)
            UpdateChrome();
    }

    private Style? GetIconStyle(bool solid)
    {
        if (solid)
        {
            if (s_iconSolidStyle == null && TryFindResource("Flick.Icon.Solid") is Style found)
                s_iconSolidStyle = found;
            return s_iconSolidStyle;
        }
        if (s_iconStyle == null && TryFindResource("Flick.Icon") is Style foundNormal)
            s_iconStyle = foundNormal;
        return s_iconStyle;
    }

    private void UpdateChrome()
    {
        bool hovered = IsMouseOver;
        bool favorite = _item?.IsFavorite == true;
        bool preparing = _item?.IsPreparing == true;
        bool hasReady = _item?.HasReady == true;
        bool selected = _item?.IsSelected == true;
        bool starVisible = favorite || hovered || IsKeyboardFocusWithin;

        if (starVisible != _lastStarVisible)
        {
            _lastStarVisible = starVisible;
            BtnStar.Visibility = starVisible ? Visibility.Visible : Visibility.Collapsed;
        }
        if (favorite != _lastFavorite)
        {
            _lastFavorite = favorite;
            if (GetIconStyle(favorite) is { } iconStyle) StarIcon.Style = iconStyle;
            StarIcon.SetResourceReference(Control.ForegroundProperty, favorite ? "Flick.Brush.Warning" : "Flick.Brush.Text1");
            string starLabel = favorite ? "Remove from favorites" : "Favorite";
            BtnStar.ToolTip = starLabel;
            System.Windows.Automation.AutomationProperties.SetName(BtnStar, starLabel);
        }
        if (preparing != _lastPreparing)
        {
            _lastPreparing = preparing;
            PrepareOverlay.Visibility = preparing ? Visibility.Visible : Visibility.Collapsed;
            DurationBadge.Visibility = preparing ? Visibility.Collapsed : Visibility.Visible;
        }
        if (hasReady != _lastHasReady)
        {
            _lastHasReady = hasReady;
            ReadyChip.Visibility = hasReady ? Visibility.Visible : Visibility.Collapsed;
        }
        if (hovered != _lastHovered)
        {
            _lastHovered = hovered;
            ThumbStroke.SetResourceReference(Border.BorderBrushProperty, hovered ? "Flick.Brush.StrokeHover" : "Flick.Brush.Stroke");
        }
        if (selected != _lastSelected)
        {
            _lastSelected = selected;
            if (selected)
            {
                SelectionChrome.SetResourceReference(Border.BackgroundProperty, "Flick.Brush.Hover");
                SelectionChrome.SetResourceReference(Border.BorderBrushProperty, "Flick.Brush.BorderStrong");
            }
            else
            {
                SelectionChrome.Background = Brushes.Transparent;
                SelectionChrome.BorderBrush = Brushes.Transparent;
            }
        }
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

    private async void LoadStillIfNeeded(bool forceReload = false)
    {
        if (_item == null)
        {
            _inFlightThumbnailPath = null;
            _verifiedThumbnailPath = null;
            StillSurface.Fill = null;
            StillSurface.Visibility = Visibility.Collapsed;
            return;
        }
        var item = _item;
        // A ThumbnailPath whose file is gone counts as no thumbnail: fall back to the sprite's
        // middle frame, then the placeholder. The file check runs off the UI thread (spec 6.4).
        string thumbnail = item.ThumbnailPath;
        bool hasThumbnail = false;
        if (!string.IsNullOrWhiteSpace(thumbnail))
        {
            if (!forceReload)
            {
                if (string.Equals(_verifiedThumbnailPath, thumbnail, StringComparison.Ordinal))
                {
                    StillSurface.Fill = null;
                    StillSurface.Visibility = Visibility.Collapsed;
                    return;
                }
                if (Thumb.Source != null && string.Equals(AsyncThumbnail.GetPath(Thumb), thumbnail, StringComparison.Ordinal))
                {
                    _verifiedThumbnailPath = thumbnail;
                    _inFlightThumbnailPath = null;
                    StillSurface.Fill = null;
                    StillSurface.Visibility = Visibility.Collapsed;
                    return;
                }
                if (string.Equals(_inFlightThumbnailPath, thumbnail, StringComparison.Ordinal))
                    return;
            }
            int generation = ++_stillGeneration;
            _inFlightThumbnailPath = thumbnail;
            try { hasThumbnail = await Task.Run(() => File.Exists(thumbnail)); }
            catch { hasThumbnail = false; }
            await UiThread.Of(this);
            if (generation != _stillGeneration || !ReferenceEquals(item, _item)) return;
            _inFlightThumbnailPath = null;
            if (hasThumbnail)
            {
                _verifiedThumbnailPath = thumbnail;
                StillSurface.Fill = null;
                StillSurface.Visibility = Visibility.Collapsed;
                return;
            }
            _verifiedThumbnailPath = null;
            BitmapSource? stripAfterCheck;
            try { stripAfterCheck = await item.Shelf.Sprites.GetAsync(item.Clip); }
            catch { return; }
            await UiThread.Of(this);
            if (stripAfterCheck == null || generation != _stillGeneration || !ReferenceEquals(item, _item)) return;
            var stillBrush = FrameBrush(stripAfterCheck, SpriteStrip.FrameCount / 2);
            stillBrush.Freeze();
            StillSurface.Fill = stillBrush;
            StillSurface.Visibility = Visibility.Visible;
            return;
        }
        _inFlightThumbnailPath = null;
        _verifiedThumbnailPath = null;
        if (!forceReload && StillSurface.Visibility == Visibility.Visible && StillSurface.Fill != null)
            return;
        int fallbackGeneration = ++_stillGeneration;
        BitmapSource? strip;
        try { strip = await item.Shelf.Sprites.GetAsync(item.Clip); }
        catch { return; }
        await UiThread.Of(this);
        if (strip == null || fallbackGeneration != _stillGeneration || !ReferenceEquals(item, _item)) return;
        var brush = FrameBrush(strip, SpriteStrip.FrameCount / 2);
        brush.Freeze();
        StillSurface.Fill = brush;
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
