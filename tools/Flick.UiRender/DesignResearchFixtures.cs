using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using LocalClip.App;
using LocalClip.App.Services;
using LocalClip.App.ViewModels;
using LocalClip.App.Views;
using LocalClip.App.Views.Components;
using LocalClip.Core.Audio;
using LocalClip.Core.Diagnostics;
using LocalClip.Core.Models;
using LocalClip.Core.Rules;
using LocalClip.Core.Storage;

namespace Flick.UiRender;

internal static partial class Program
{
    private static IReadOnlyList<string> RenderDesignResearchFixtures(MainWindow window, MainViewModel vm,
        AppSettings settings, ClipStorage storage, string fixtures, string output, Action<string, int, int> render)
    {
        // Retired in Task 12: this fixture drove main's draft-model SettingsWindow and the
        // Connected folders page, which the instant-apply SettingsView replaced. Task 13
        // re-adds Settings render fixtures against Views/Settings (see task-12-report.md).
        return Array.Empty<string>();
    }

    private static object ResearchBounds(Rect bounds) => new { bounds.Left, bounds.Top, bounds.Width, bounds.Height };

    private static bool ResearchTrimHit(Canvas canvas, Thumb target)
    {
        var point = new Point(Canvas.GetLeft(target) + target.ActualWidth / 2, Canvas.GetTop(target) + target.ActualHeight / 2);
        DependencyObject? hit = VisualTreeHelper.HitTest(canvas, point)?.VisualHit;
        while (hit != null && hit is not Thumb) hit = VisualTreeHelper.GetParent(hit);
        return ReferenceEquals(hit, target);
    }
}
