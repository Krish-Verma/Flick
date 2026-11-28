using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using LocalClip.App;
using LocalClip.App.ViewModels;
using LocalClip.App.Views;
using LocalClip.Core.Audio;
using LocalClip.Core.GameDetection;
using LocalClip.Core.Models;
using LocalClip.Core.Rules;
using LocalClip.Core.Storage;

namespace Flick.UiRender;

internal static partial class Program
{
    private static void RenderProductPhaseFixtures(MainWindow window, MainViewModel vm, AppSettings settings,
        ClipStorage storage, string fixtures, string output, Action<string, int, int> render)
    {
        // Retired in Task 12: this fixture drove main's draft-model SettingsWindow and the
        // Connected folders page, which the instant-apply SettingsView replaced. Task 13
        // re-adds Settings render fixtures against Views/Settings (see task-12-report.md).
        return;
    }

    private static IEnumerable<DependencyObject> ProductVisuals(DependencyObject root)
    {
        yield return root;
        for (int index = 0; index < VisualTreeHelper.GetChildrenCount(root); index++)
            foreach (var child in ProductVisuals(VisualTreeHelper.GetChild(root, index))) yield return child;
    }
    private static bool ProductContains(Rect outer, Rect inner) => inner.Width > 0 && inner.Height > 0 &&
        inner.Left >= outer.Left - 1 && inner.Top >= outer.Top - 1 && inner.Right <= outer.Right + 1 && inner.Bottom <= outer.Bottom + 1;
}
