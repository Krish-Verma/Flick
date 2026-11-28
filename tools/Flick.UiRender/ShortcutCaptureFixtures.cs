using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using LocalClip.App;
using LocalClip.App.ViewModels;
using LocalClip.App.Views;
using LocalClip.Core.Models;

namespace Flick.UiRender;

internal static partial class Program
{
    private static IReadOnlyList<string> RenderShortcutCaptureFixtures(MainWindow window, MainViewModel vm,
        AppSettings settings, string fixtures, string output, Action<string, int, int> render)
    {
        // Retired in Task 12: this fixture drove main's draft-model SettingsWindow and the
        // Connected folders page, which the instant-apply SettingsView replaced. Task 13
        // re-adds Settings render fixtures against Views/Settings (see task-12-report.md).
        return Array.Empty<string>();
    }
}
