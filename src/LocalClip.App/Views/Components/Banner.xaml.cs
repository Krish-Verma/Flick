using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using LocalClip.App.Services;
using Brush = System.Windows.Media.Brush;
using Brushes = System.Windows.Media.Brushes;
using Color = System.Windows.Media.Color;
using Colors = System.Windows.Media.Colors;
using Point = System.Windows.Point;
using Image = System.Windows.Controls.Image;

namespace LocalClip.App.Views.Components;

/// <summary>Renders one <see cref="BannerItem"/> (spec 5.6). Collapsed when there is none.</summary>
public partial class Banner : UserControl
{
    public static readonly DependencyProperty ItemProperty = DependencyProperty.Register(
        nameof(Item), typeof(BannerItem), typeof(Banner), new PropertyMetadata(null, (d, _) => ((Banner)d).Apply()));

    public Banner() => InitializeComponent();

    public BannerItem? Item
    {
        get => (BannerItem?)GetValue(ItemProperty);
        set => SetValue(ItemProperty, value);
    }

    /// <summary>The action button was clicked for this banner.</summary>
    public event Action<BannerItem>? ActionClicked;
    /// <summary>The user closed this banner.</summary>
    public event Action<BannerItem>? DismissClicked;

    private void Apply()
    {
        var item = Item;
        if (item == null)
        {
            Visibility = Visibility.Collapsed;
            return;
        }
        TxtBannerText.Text = item.Text;
        TxtBannerText.ToolTip = item.Text;
        BtnBannerAction.Content = item.ActionLabel;
        BtnBannerAction.Visibility = item.HasAction ? Visibility.Visible : Visibility.Collapsed;
        BtnBannerDismiss.Visibility = item.CanDismiss ? Visibility.Visible : Visibility.Collapsed;
        System.Windows.Automation.AutomationProperties.SetName(BtnBannerAction, item.ActionLabel);
        string tone = item.Kind switch { BannerKind.Danger => "Danger", BannerKind.Warning => "Warning", _ => "Accent" };
        var color = TryFindResource("Flick.Brush." + tone) is SolidColorBrush brush ? brush.Color : Colors.Transparent;
        BannerChrome.Background = Frozen(color, item.Kind == BannerKind.Info ? .08 : .09);
        BannerChrome.BorderBrush = Frozen(color, .28);
        BannerIcon.Foreground = (Brush)FindResource("Flick.Brush." + tone);
        BannerIcon.Content = FindResource(item.Kind == BannerKind.Info ? "Flick.Icon.Geometry.Info" : "Flick.Icon.Geometry.Warn");
        Visibility = Visibility.Visible;
    }

    private static Brush Frozen(Color color, double opacity)
    {
        var brush = new SolidColorBrush(color) { Opacity = opacity };
        brush.Freeze();
        return brush;
    }

    private void Action_Click(object sender, RoutedEventArgs e)
    {
        if (Item is { } item) ActionClicked?.Invoke(item);
    }

    private void Dismiss_Click(object sender, RoutedEventArgs e)
    {
        if (Item is { } item) DismissClicked?.Invoke(item);
    }
}
