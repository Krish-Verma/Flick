using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using LocalClip.App;
using LocalClip.App.ViewModels;
using LocalClip.App.Views;
using LocalClip.Core.Audio;
using LocalClip.Core.Models;

namespace Flick.UiRender;

internal static partial class Program
{
    private static IReadOnlyList<string> RenderCleanSettingsFixtures(MainWindow window, MainViewModel vm, AppSettings settings,
        string fixtures, string output, Action<string, int, int> render)
    {
        // Retired in Task 12: this fixture drove main's draft-model SettingsWindow and the
        // Connected folders page, which the instant-apply SettingsView replaced. Task 13
        // re-adds Settings render fixtures against Views/Settings (see task-12-report.md).
        return Array.Empty<string>();
    }

    private static Rect RelativeBounds(FrameworkElement child, FrameworkElement ancestor) =>
        child.TransformToAncestor(ancestor).TransformBounds(new Rect(child.RenderSize));

    private static bool HasVisualAncestor(DependencyObject child, DependencyObject ancestor, DependencyObject boundary)
    {
        for (DependencyObject? current = VisualTreeHelper.GetParent(child); current != null; current = VisualTreeHelper.GetParent(current))
        {
            if (ReferenceEquals(current, ancestor)) return true;
            if (ReferenceEquals(current, boundary)) return false;
        }
        return false;
    }

    private static bool IsInRenderedPath(FrameworkElement child, FrameworkElement boundary)
    {
        for (DependencyObject? current = child; current != null; current = VisualTreeHelper.GetParent(current))
        {
            if (current is UIElement element && element.Visibility != Visibility.Visible) return false;
            if (ReferenceEquals(current, boundary)) return child.ActualWidth > 0 && child.ActualHeight > 0;
        }
        return false;
    }

    private static bool IsUserScrollSurface(ScrollViewer surface, FrameworkElement boundary)
    {
        if (!IsInRenderedPath(surface, boundary)) return false;
        // WPF single-line text inputs use ScrollViewer PART_ContentHost for
        // caret/horizontal text positioning. Counting that implementation
        // detail as a second vertically scrolling pane is a false positive.
        // A real multiline input or any independently scrolling list remains
        // included, even if its current content happens not to overflow.
        for (DependencyObject? current = VisualTreeHelper.GetParent(surface); current != null; current = VisualTreeHelper.GetParent(current))
        {
            if (current is TextBox { AcceptsReturn: false } or PasswordBox) return false;
            if (ReferenceEquals(current, boundary)) break;
        }
        return true;
    }
}
