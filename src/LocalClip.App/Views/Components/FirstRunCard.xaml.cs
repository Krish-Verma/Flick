using System;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using LocalClip.Core.Rules;
using Brush = System.Windows.Media.Brush;
using Brushes = System.Windows.Media.Brushes;
using Color = System.Windows.Media.Color;
using Colors = System.Windows.Media.Colors;
using Point = System.Windows.Point;
using Image = System.Windows.Controls.Image;

namespace LocalClip.App.Views.Components;

/// <summary>First-run setup (spec 5.2, 12): capture source, save shortcut, then Start replay.</summary>
public partial class FirstRunCard : UserControl
{
    public FirstRunCard() => InitializeComponent();

    /// <summary>Start replay was clicked; the argument is the automatic-replay toggle.</summary>
    public event Action<bool>? StartRequested;
    public event Action? ChangeSourceRequested;
    public event Action? ChangeShortcutRequested;

    public bool AutoStartForGames => ChkAutoStartReplay.IsChecked == true;

    /// <summary>Shows the current source, save shortcut and replay length.</summary>
    public void Present(string? sourceName, bool isMainDisplay, string saveChord, int replaySeconds, bool canStart,
        bool replayActive = false)
    {
        bool hasSource = !string.IsNullOrWhiteSpace(sourceName);
        TxtSourceTitle.Text = !hasSource ? "Pick what to record" : isMainDisplay ? "Record your main display" : "Record " + sourceName;
        TxtSourceCaption.Text = hasSource ? sourceName + ". Change in Settings." : "Choose a display or a game window in Settings.";
        StepOneCheck.Visibility = hasSource ? Visibility.Visible : Visibility.Collapsed;
        StepOneNumber.Visibility = hasSource ? Visibility.Collapsed : Visibility.Visible;
        StepOneBadge.Background = hasSource && TryFindResource("Flick.Brush.Success") is System.Windows.Media.SolidColorBrush ok
            ? Frozen(ok.Color, .16) : (System.Windows.Media.Brush)FindResource("Flick.Brush.ControlFill");
        SaveChordKeys.ItemsSource = (saveChord ?? "").Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToArray();
        System.Windows.Automation.AutomationProperties.SetName(SaveChordKeys, "Save shortcut " + saveChord);
        TxtLede.Text = ShellPresentation.FirstRunLede(replaySeconds);
        BtnFirstRunStart.Content = replayActive ? "Finish setup" : "Start replay";
        BtnFirstRunStart.ToolTip = replayActive ? "Replay is already running. Save setup and open your library." : null;
        BtnFirstRunStart.IsEnabled = replayActive || canStart;
    }

    private static System.Windows.Media.Brush Frozen(System.Windows.Media.Color color, double opacity)
    {
        var brush = new System.Windows.Media.SolidColorBrush(color) { Opacity = opacity };
        brush.Freeze();
        return brush;
    }

    private void Start_Click(object sender, RoutedEventArgs e) => StartRequested?.Invoke(AutoStartForGames);
    private void ChangeSource_Click(object sender, RoutedEventArgs e) => ChangeSourceRequested?.Invoke();
    private void ChangeShortcut_Click(object sender, RoutedEventArgs e) => ChangeShortcutRequested?.Invoke();
}
