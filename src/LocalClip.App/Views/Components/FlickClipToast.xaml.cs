using System;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using Brush = System.Windows.Media.Brush;
using Brushes = System.Windows.Media.Brushes;

namespace LocalClip.App.Views.Components;

/// <summary>
/// The clip-saved toast body (spec 5.5, prototype "Toast"): the logo, a heading, a Caption
/// detail ("Valorant · 0:30") and up to two actions, a primary one with an optional icon
/// ("Copy for Discord", "Open") and a secondary one ("Open"). <see cref="IsError"/> turns
/// the heading Danger for "Clip not saved". The actions are not focusable.
/// </summary>
public partial class FlickClipToast : UserControl
{
    public static readonly DependencyProperty HeadingProperty = DependencyProperty.Register(
        nameof(Heading), typeof(string), typeof(FlickClipToast), new PropertyMetadata("Clip saved"));
    public static readonly DependencyProperty DetailProperty = DependencyProperty.Register(
        nameof(Detail), typeof(string), typeof(FlickClipToast), new PropertyMetadata("0:30"));
    public static readonly DependencyProperty IsErrorProperty = DependencyProperty.Register(
        nameof(IsError), typeof(bool), typeof(FlickClipToast), new PropertyMetadata(false, OnErrorChanged));

    public string Heading { get => (string)GetValue(HeadingProperty); set => SetValue(HeadingProperty, value); }
    public string Detail { get => (string)GetValue(DetailProperty); set => SetValue(DetailProperty, value); }
    public bool IsError { get => (bool)GetValue(IsErrorProperty); set => SetValue(IsErrorProperty, value); }

    /// <summary>Clicked the primary action ("Copy for Discord", or "Open" on Rewind ready).</summary>
    public event EventHandler? ActionClicked;
    /// <summary>Clicked the secondary action ("Open").</summary>
    public event EventHandler? SecondaryClicked;

    public FlickClipToast()
    {
        InitializeComponent();
        UpdateHeadingBrush();
    }

    /// <summary>Shows the primary action with this label (empty hides both actions).</summary>
    public void SetAction(string label) => SetActions(label, "", showCopyIcon: false);

    /// <summary>
    /// The primary and secondary actions. Empty labels hide them; with no primary the action row
    /// collapses. <paramref name="showCopyIcon"/> puts the copy glyph on the primary button.
    /// </summary>
    public void SetActions(string primary, string secondary, bool showCopyIcon)
    {
        bool hasPrimary = !string.IsNullOrWhiteSpace(primary);
        bool hasSecondary = !string.IsNullOrWhiteSpace(secondary);
        TxtActionLabel.Text = hasPrimary ? primary : "";
        AutomationProperties.SetName(BtnToastAction, hasPrimary ? primary : "");
        ActionIcon.Visibility = showCopyIcon ? Visibility.Visible : Visibility.Collapsed;
        BtnToastAction.Visibility = hasPrimary ? Visibility.Visible : Visibility.Collapsed;
        BtnToastSecondary.Content = hasSecondary ? secondary : null;
        AutomationProperties.SetName(BtnToastSecondary, hasSecondary ? secondary : "");
        BtnToastSecondary.Visibility = hasSecondary ? Visibility.Visible : Visibility.Collapsed;
        ToastActions.Visibility = hasPrimary || hasSecondary ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>Disables the actions while a copy is being prepared.</summary>
    public void SetActionsEnabled(bool enabled)
    {
        BtnToastAction.IsEnabled = enabled;
        BtnToastSecondary.IsEnabled = enabled;
    }

    public bool HasActions => ToastActions.Visibility == Visibility.Visible;

    private void ToastAction_Click(object sender, RoutedEventArgs e) => ActionClicked?.Invoke(this, EventArgs.Empty);
    private void ToastSecondary_Click(object sender, RoutedEventArgs e) => SecondaryClicked?.Invoke(this, EventArgs.Empty);

    private static void OnErrorChanged(DependencyObject d, DependencyPropertyChangedEventArgs e) => ((FlickClipToast)d).UpdateHeadingBrush();

    private void UpdateHeadingBrush()
    {
        if (TxtHeading == null) return;
        if (IsError) TxtHeading.SetResourceReference(TextBlock.ForegroundProperty, "Flick.Brush.Danger");
        else TxtHeading.SetResourceReference(TextBlock.ForegroundProperty, "Flick.Brush.Text1");
    }

    /// <summary>Over Acrylic the compositor supplies the blur, so the surface keeps only a light tint.</summary>
    public void UseAcrylicSurface(bool acrylic)
    {
        if (acrylic)
        {
            ToastSurface.Background = Brushes.Transparent;
            ToastSurface.BorderThickness = new Thickness(0);
            ToastSurface.CornerRadius = new CornerRadius(0);
        }
        else
        {
            ToastSurface.ClearValue(Border.BackgroundProperty);
            ToastSurface.ClearValue(Border.BorderThicknessProperty);
            ToastSurface.ClearValue(Border.CornerRadiusProperty);
        }
    }
}
