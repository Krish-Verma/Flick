using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Brush = System.Windows.Media.Brush;
using Cursors = System.Windows.Input.Cursors;
using Point = System.Windows.Point;

namespace LocalClip.App.Views.Components;

/// <summary>
/// The editor's drag tile for the exported MP4 (spec 5.3). The owner supplies the text and
/// state; the tile raises <see cref="DragRequested"/> once the pointer moves past the system
/// drag distance while <see cref="IsReady"/>, and <see cref="CopyRequested"/> for Ctrl+C.
/// The owner builds the data with ShareService.CreateDragData and runs DoDragDrop.
/// </summary>
public partial class DragTile : UserControl
{
    public static readonly DependencyProperty TitleProperty = DependencyProperty.Register(
        nameof(Title), typeof(string), typeof(DragTile), new PropertyMetadata("", OnTitleChanged));
    public static readonly DependencyProperty DetailProperty = DependencyProperty.Register(
        nameof(Detail), typeof(string), typeof(DragTile), new PropertyMetadata("", OnDetailChanged));
    public static readonly DependencyProperty ProgressProperty = DependencyProperty.Register(
        nameof(Progress), typeof(double), typeof(DragTile), new PropertyMetadata(0d, OnProgressChanged));
    public static readonly DependencyProperty IsBusyProperty = DependencyProperty.Register(
        nameof(IsBusy), typeof(bool), typeof(DragTile), new PropertyMetadata(false, OnStateChanged));
    public static readonly DependencyProperty IsReadyProperty = DependencyProperty.Register(
        nameof(IsReady), typeof(bool), typeof(DragTile), new PropertyMetadata(false, OnStateChanged));
    public static readonly DependencyProperty ThumbnailProperty = DependencyProperty.Register(
        nameof(Thumbnail), typeof(ImageSource), typeof(DragTile), new PropertyMetadata(null, OnStateChanged));

    private Point? _dragStart;

    /// <summary>The pointer moved far enough to start dragging the ready file.</summary>
    public event EventHandler? DragRequested;
    /// <summary>Ctrl+C while the tile has keyboard focus.</summary>
    public event EventHandler? CopyRequested;

    public string Title { get => (string)GetValue(TitleProperty); set => SetValue(TitleProperty, value); }
    public string Detail { get => (string)GetValue(DetailProperty); set => SetValue(DetailProperty, value); }
    /// <summary>Export progress, 0–1, shown on the sunset band while <see cref="IsBusy"/>.</summary>
    public double Progress { get => (double)GetValue(ProgressProperty); set => SetValue(ProgressProperty, value); }
    public bool IsBusy { get => (bool)GetValue(IsBusyProperty); set => SetValue(IsBusyProperty, value); }
    /// <summary>A verified MP4 exists, so the tile can be dragged.</summary>
    public bool IsReady { get => (bool)GetValue(IsReadyProperty); set => SetValue(IsReadyProperty, value); }
    public ImageSource? Thumbnail { get => (ImageSource?)GetValue(ThumbnailProperty); set => SetValue(ThumbnailProperty, value); }

    public DragTile()
    {
        InitializeComponent();
        MouseEnter += (_, _) => ApplyState();
        MouseLeave += (_, _) => ApplyState();
        ApplyState();
    }

    // Parts are set directly (no ancestor bindings), so the tile reads correctly before layout.
    private static void OnTitleChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var tile = (DragTile)d;
        string text = e.NewValue as string ?? "";
        tile.TxtTileTitle.Text = text;
        System.Windows.Automation.AutomationProperties.SetName(tile, text);
    }

    private static void OnDetailChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var tile = (DragTile)d;
        string text = e.NewValue as string ?? "";
        tile.TxtTileState.Text = text;
        tile.TxtTileState.ToolTip = text.Length == 0 ? null : text;
    }

    private static void OnProgressChanged(DependencyObject d, DependencyPropertyChangedEventArgs e) =>
        ((DragTile)d).TileProgress.Progress = e.NewValue is double value ? value : 0;

    private static void OnStateChanged(DependencyObject d, DependencyPropertyChangedEventArgs e) => ((DragTile)d).ApplyState();

    private void ApplyState()
    {
        if (TileChrome is null) return;
        bool ready = IsReady && !IsBusy;
        TileChrome.Stroke = Resource(ready ? "Flick.Brush.AccentStroke" : "Flick.Brush.Stroke");
        TileChrome.Fill = ready ? Resource(IsMouseOver ? "Tile.FillHover" : "Tile.Fill") : Resource("Flick.Brush.TrackFill");
        Cursor = ready ? Cursors.Hand : Cursors.Arrow;
        TileProgress.Visibility = IsBusy ? Visibility.Visible : Visibility.Collapsed;
        TileThumb.Source = Thumbnail;
        TileGlyph.Visibility = Thumbnail == null ? Visibility.Visible : Visibility.Collapsed;
    }

    private Brush Resource(string key) => (Brush)FindResource(key);

    protected override void OnPreviewMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnPreviewMouseLeftButtonDown(e);
        _dragStart = IsReady && !IsBusy ? e.GetPosition(this) : null;
        if (Focusable) Focus();
    }

    protected override void OnPreviewMouseMove(MouseEventArgs e)
    {
        base.OnPreviewMouseMove(e);
        if (e.LeftButton != MouseButtonState.Pressed || _dragStart is not { } from)
        {
            _dragStart = null;
            return;
        }
        Point now = e.GetPosition(this);
        if (Math.Abs(now.X - from.X) < SystemParameters.MinimumHorizontalDragDistance &&
            Math.Abs(now.Y - from.Y) < SystemParameters.MinimumVerticalDragDistance) return;
        _dragStart = null;
        DragRequested?.Invoke(this, EventArgs.Empty);
    }

    protected override void OnPreviewMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        base.OnPreviewMouseLeftButtonUp(e);
        _dragStart = null;
    }

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        base.OnPreviewKeyDown(e);
        if (e.Key == Key.C && Keyboard.Modifiers == ModifierKeys.Control)
        {
            CopyRequested?.Invoke(this, EventArgs.Empty);
            e.Handled = true;
        }
    }
}
