using System;
using System.Windows;
using System.Windows.Controls;

namespace LocalClip.App.Views.Components;

/// <summary>
/// The 4 px sunset horizon band: replay-buffer fill in the title bar, trim
/// selection in the editor, export progress on shelf cards. Fill width only
/// changes when <see cref="Progress"/> or the control's size changes; there is
/// no animation, timer or per-frame work.
/// </summary>
public partial class HorizonBand : UserControl
{
    public static readonly DependencyProperty ProgressProperty = DependencyProperty.Register(
        nameof(Progress), typeof(double), typeof(HorizonBand),
        new PropertyMetadata(0d, OnProgressChanged, CoerceProgress));

    public static readonly DependencyProperty ShowStripesProperty = DependencyProperty.Register(
        nameof(ShowStripes), typeof(bool), typeof(HorizonBand),
        new PropertyMetadata(true, OnShowStripesChanged));

    /// <summary>Filled fraction, clamped to 0–1. NaN reads as 0.</summary>
    public double Progress
    {
        get => (double)GetValue(ProgressProperty);
        set => SetValue(ProgressProperty, value);
    }

    /// <summary>Whether the 1 px dark stripes cross the fill. Defaults to true.</summary>
    public bool ShowStripes
    {
        get => (bool)GetValue(ShowStripesProperty);
        set => SetValue(ShowStripesProperty, value);
    }

    public HorizonBand()
    {
        InitializeComponent();
        BandRoot.SizeChanged += (_, _) => UpdateFill();
        UpdateStripes();
    }

    private static object CoerceProgress(DependencyObject d, object value)
    {
        double v = (double)value;
        if (double.IsNaN(v)) return 0d;
        return Math.Clamp(v, 0d, 1d);
    }

    private static void OnProgressChanged(DependencyObject d, DependencyPropertyChangedEventArgs e) =>
        ((HorizonBand)d).UpdateFill();

    private static void OnShowStripesChanged(DependencyObject d, DependencyPropertyChangedEventArgs e) =>
        ((HorizonBand)d).UpdateStripes();

    private void UpdateFill()
    {
        if (FillHost is null || BandRoot is null) return;
        double width = BandRoot.ActualWidth * Progress;
        FillHost.Width = width > 0 ? width : 0;
    }

    private void UpdateStripes()
    {
        if (Stripes is null) return;
        Stripes.Visibility = ShowStripes ? Visibility.Visible : Visibility.Collapsed;
    }
}
