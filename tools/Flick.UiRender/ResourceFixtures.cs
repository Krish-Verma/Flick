using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using LocalClip.App;
using LocalClip.App.ViewModels;
using LocalClip.App.Views;
using LocalClip.Core.Diagnostics;
using LocalClip.Core.Ipc;
using LocalClip.Core.Rules;

namespace Flick.UiRender;

internal static partial class Program
{
    private static void RenderResourceFixtures(MainWindow window, MainViewModel vm, string output, Action<string, int, int> render)
    {
        // Retired in Task 12: this fixture drove main's draft-model SettingsWindow and the
        // Connected folders page, which the instant-apply SettingsView replaced. Task 13
        // re-adds Settings render fixtures against Views/Settings (see task-12-report.md).
        return;
    }

    private static (bool Fits, object Observation) InspectResourceStatsLayout(MainWindow window)
    {
        var vm = (MainViewModel)window.DataContext;
        var caption = (TextBlock)window.FindName("TxtResourceStats");
        var footer = (Border)window.FindName("AppStatusBar");
        var root = (FrameworkElement)window.Content;
        string tooltip = Convert.ToString(caption.ToolTip) ?? "";
        bool bindingsMatch = caption.Text == vm.ResourceStatsText && tooltip == vm.ResourceStatsDetails;
        if (!vm.ResourceStatsVisible)
        {
            bool collapsed = caption.Visibility == Visibility.Collapsed;
            return (collapsed && bindingsMatch, new { Caption = caption.Text, Tooltip = tooltip,
                Enabled = false, Collapsed = collapsed, BindingsMatch = bindingsMatch });
        }
        Rect bounds = caption.TransformToAncestor(root).TransformBounds(new Rect(caption.RenderSize));
        Rect footerBounds = footer.TransformToAncestor(root).TransformBounds(new Rect(footer.RenderSize));
        var natural = new FormattedText(caption.Text, CultureInfo.CurrentUICulture, caption.FlowDirection,
            new Typeface(caption.FontFamily, caption.FontStyle, caption.FontWeight, caption.FontStretch), caption.FontSize,
            caption.Foreground ?? Brushes.White, VisualTreeHelper.GetDpi(caption).PixelsPerDip);
        if (!double.IsNaN(caption.LineHeight)) natural.LineHeight = caption.LineHeight;
        bool visible = caption.Visibility == Visibility.Visible && footer.Visibility == Visibility.Visible;
        bool contained = bounds.Width > 0 && bounds.Height > 0 && bounds.Left >= footerBounds.Left - 1 &&
            bounds.Top >= footerBounds.Top - 1 && bounds.Right <= footerBounds.Right + 1 && bounds.Bottom <= footerBounds.Bottom + 1;
        bool textFits = caption.ActualWidth + 1 >= natural.WidthIncludingTrailingWhitespace && caption.ActualHeight + 1 >= natural.Height &&
            caption.TextTrimming == TextTrimming.None && caption.TextWrapping == TextWrapping.NoWrap;
        bool meaning = tooltip.Contains("CPU", StringComparison.OrdinalIgnoreCase) && tooltip.Contains("RAM", StringComparison.OrdinalIgnoreCase) &&
            tooltip.Contains("Flick", StringComparison.OrdinalIgnoreCase);
        return (visible && contained && textFits && meaning && bindingsMatch, new {
            Caption = caption.Text, Tooltip = tooltip, Visible = visible, Contained = contained, TextFits = textFits,
            TooltipNamesCpuRamAndFlick = meaning, BindingsMatch = bindingsMatch,
            caption.ActualWidth, caption.ActualHeight, caption.FontSize,
            NaturalTextWidth = natural.WidthIncludingTrailingWhitespace, NaturalTextHeight = natural.Height,
            FooterHeight = footer.ActualHeight });
    }
}
