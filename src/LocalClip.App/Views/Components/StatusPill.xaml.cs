using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using Brush = System.Windows.Media.Brush;
using Brushes = System.Windows.Media.Brushes;
using Color = System.Windows.Media.Color;
using Colors = System.Windows.Media.Colors;
using Point = System.Windows.Point;
using Image = System.Windows.Controls.Image;

namespace LocalClip.App.Views.Components;

/// <summary>
/// The title-bar status pill (spec 5.1). The shell pushes one presentation per change
/// (never per tick); clicking toggles replay and the chevron opens the pill's ContextMenu.
/// </summary>
public partial class StatusPill : UserControl
{
    private readonly Dictionary<string, (Brush Fill, Brush Stroke)> _tints = new();
    private string _tone = "";
    private string _lastDetail = "";
    private string _lastToggleHint = "";
    private bool _menuOpen;
    private ContextMenu? _attachedMenu;

    public StatusPill()
    {
        InitializeComponent();
        Loaded += (_, _) => AttachMenuHandlers(ContextMenu);
        Unloaded += (_, _) => AttachMenuHandlers(null);
    }

    protected override void OnPropertyChanged(DependencyPropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);
        if (e.Property == ContextMenuProperty && IsLoaded) AttachMenuHandlers(ContextMenu);
    }

    private void AttachMenuHandlers(ContextMenu? menu)
    {
        if (ReferenceEquals(_attachedMenu, menu)) return;
        if (_attachedMenu != null)
        {
            _attachedMenu.Opened -= OnContextMenuOpened;
            _attachedMenu.Closed -= OnContextMenuClosed;
        }
        _attachedMenu = menu;
        if (_attachedMenu != null)
        {
            _attachedMenu.Opened += OnContextMenuOpened;
            _attachedMenu.Closed += OnContextMenuClosed;
        }
    }

    private void OnContextMenuOpened(object sender, RoutedEventArgs e)
    {
        _menuOpen = true;
        ToolTipService.SetIsEnabled(BtnPillToggle, false);
        ToolTipService.SetIsEnabled(BtnPillMenu, false);
        ApplyToggleToolTip();
    }

    private void OnContextMenuClosed(object sender, RoutedEventArgs e)
    {
        _menuOpen = false;
        ToolTipService.SetIsEnabled(BtnPillToggle, true);
        ToolTipService.SetIsEnabled(BtnPillMenu, true);
        ApplyToggleToolTip();
    }

    private void ApplyToggleToolTip()
    {
        if (_menuOpen) { BtnPillToggle.ToolTip = null; return; }
        BtnPillToggle.ToolTip = string.IsNullOrWhiteSpace(_lastDetail) ? _lastToggleHint : _lastDetail + "\n" + _lastToggleHint;
    }

    /// <summary>The pill body was clicked: start or stop replay.</summary>
    public event Action? ToggleRequested;

    public string Text => TxtCaptureStatus.Text;
    public string Tone => _tone;

    /// <summary>
    /// Applies the replay state: <paramref name="tone"/> is Success, Warning, Danger or
    /// Neutral (main's RecordingStatusPresentation tones); <paramref name="lengthCaption"/>
    /// is "· 0:30" while replay runs.
    /// </summary>
    public void Present(string text, string tone, string lengthCaption, string detail, string toggleHint, bool canToggle)
    {
        TxtCaptureStatus.Text = text;
        TxtReplayLength.Text = lengthCaption;
        TxtReplayLength.Visibility = string.IsNullOrEmpty(lengthCaption) ? Visibility.Collapsed : Visibility.Visible;
        _lastDetail = detail ?? "";
        _lastToggleHint = toggleHint ?? "";
        ApplyToggleToolTip();
        BtnPillToggle.IsEnabled = canToggle;
        AutomationProperties.SetName(BtnPillToggle, text + (string.IsNullOrEmpty(lengthCaption) ? "" : " " + lengthCaption));
        AutomationProperties.SetHelpText(BtnPillToggle, _lastToggleHint);
        if (tone == _tone) return;
        _tone = tone;
        string key = tone is "Success" or "Warning" or "Danger" ? "Flick.Brush." + tone : "Flick.Brush.TextMuted";
        CaptureStateDot.Fill = (Brush)FindResource(key);
        var (fill, stroke) = TintFor(tone);
        PillChrome.Background = fill;
        PillChrome.BorderBrush = stroke;
    }

    // Spec prototype: a state-coloured pill at 8% fill and 22% stroke; neutral is the control fill.
    private (Brush, Brush) TintFor(string tone)
    {
        if (_tints.TryGetValue(tone, out var cached)) return cached;
        (Brush, Brush) tint;
        if (tone is "Success" or "Warning" or "Danger" && TryFindResource("Flick.Brush." + tone) is SolidColorBrush state)
            tint = (Frozen(state.Color, .08), Frozen(state.Color, .22));
        else
            tint = ((Brush)FindResource("Flick.Brush.TrackFill"), (Brush)FindResource("Flick.Brush.Stroke"));
        _tints[tone] = tint;
        return tint;
    }

    private static Brush Frozen(Color color, double opacity)
    {
        var brush = new SolidColorBrush(color) { Opacity = opacity };
        brush.Freeze();
        return brush;
    }

    /// <summary>High contrast or theme change: rebuild the cached tints.</summary>
    public void ResetTints()
    {
        _tints.Clear();
        string tone = _tone;
        _tone = "";
        Present(TxtCaptureStatus.Text, tone, TxtReplayLength.Text, _lastDetail, _lastToggleHint, BtnPillToggle.IsEnabled);
    }

    /// <summary>Shows the game/mic meters (only while replay is on and the window is visible).</summary>
    public void ShowMeters(bool visible)
    {
        Meters.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        if (!visible) Meters.Reset();
    }

    public bool MetersVisible => Meters.Visibility == Visibility.Visible;

    public void SetLevels(float gameDb, float micDb) => Meters.SetLevels(gameDb, micDb);

    private void Toggle_Click(object sender, RoutedEventArgs e) => ToggleRequested?.Invoke();

    private void Menu_Click(object sender, RoutedEventArgs e) => OpenMenu();

    /// <summary>Opens the pill's ContextMenu under the chevron.</summary>
    public void OpenMenu()
    {
        if (ContextMenu is not { } menu) return;
        menu.PlacementTarget = BtnPillMenu;
        menu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
        menu.IsOpen = true;
    }
}
