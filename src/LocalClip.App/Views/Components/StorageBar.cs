using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Media;
using Brush = System.Windows.Media.Brush;
using Color = System.Windows.Media.Color;
using Size = System.Windows.Size;
using LocalClip.Core.Rules;

namespace LocalClip.App.Views.Components;

/// <summary>
/// One horizontal stacked bar for the clips drive (spec 5.4 Storage): Flick clips,
/// Discord exports, cache and other files over a free-space track. Drawn in OnRender
/// with frozen theme brushes; it re-renders only when the segments, the loading state
/// or the size change. While <see cref="IsLoading"/> it shows a static skeleton track.
/// </summary>
public class StorageBar : FrameworkElement
{
    public static readonly DependencyProperty SegmentsProperty = DependencyProperty.Register(
        nameof(Segments), typeof(IReadOnlyList<StorageSegment>), typeof(StorageBar),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));
    public static readonly DependencyProperty IsLoadingProperty = DependencyProperty.Register(
        nameof(IsLoading), typeof(bool), typeof(StorageBar),
        new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.AffectsRender));

    public IReadOnlyList<StorageSegment>? Segments
    {
        get => (IReadOnlyList<StorageSegment>?)GetValue(SegmentsProperty);
        set => SetValue(SegmentsProperty, value);
    }

    public bool IsLoading { get => (bool)GetValue(IsLoadingProperty); set => SetValue(IsLoadingProperty, value); }

    public StorageBar()
    {
        Height = 14;
        SnapsToDevicePixels = true;
        UseLayoutRounding = true;
    }

    /// <summary>The legend swatch for a segment key, from the theme (Sunset stops for Flick, a white tint for other files).</summary>
    public static Brush BrushFor(FrameworkElement scope, string key) => key switch
    {
        StoragePresentation.ClipsKey => Find(scope, "Flick.Brush.StorageClips", Color.FromRgb(0xD6, 0x3B, 0xAF)),
        StoragePresentation.ExportsKey => Find(scope, "Flick.Brush.StorageExports", Color.FromRgb(0xF2, 0x9A, 0x6B)),
        StoragePresentation.CacheKey => Find(scope, "Flick.Brush.StorageCache", Color.FromRgb(0x5A, 0x27, 0xD9)),
        _ => Find(scope, "Flick.Brush.StorageOther", Color.FromArgb(0x38, 0xFF, 0xFF, 0xFF)),
    };

    private static Brush Find(FrameworkElement scope, string key, Color fallback)
    {
        if (scope.TryFindResource(key) is Brush brush) return brush;
        var created = new SolidColorBrush(fallback);
        created.Freeze();
        return created;
    }

    protected override Size MeasureOverride(Size availableSize) =>
        new(double.IsInfinity(availableSize.Width) ? 0 : availableSize.Width, Height);

    protected override void OnRender(DrawingContext drawing)
    {
        double width = ActualWidth, height = ActualHeight;
        if (width <= 0 || height <= 0) return;
        double radius = height / 2;
        var track = new RectangleGeometry(new Rect(0, 0, width, height), radius, radius);
        track.Freeze();
        var trackBrush = Find(this, "Flick.Brush.StorageTrack", Color.FromArgb(0x14, 0xFF, 0xFF, 0xFF));
        drawing.DrawGeometry(trackBrush, null, track);
        if (IsLoading || Segments is not { Count: > 0 } segments) return;
        drawing.PushClip(track);
        double x = 0;
        foreach (var segment in segments)
        {
            double w = Math.Round(Math.Clamp(segment.Fraction, 0, 1) * width);
            // A non-empty segment always shows at least a sliver.
            if (segment.Bytes > 0 && w < 2) w = 2;
            if (w <= 0) continue;
            w = Math.Min(w, width - x);
            if (w <= 0) break;
            drawing.DrawRectangle(BrushFor(this, segment.Key), null, new Rect(x, 0, w, height));
            x += w;
        }
        drawing.Pop();
    }
}
