using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Media;
using Brush = System.Windows.Media.Brush;
using Color = System.Windows.Media.Color;
using Microsoft.Win32;

namespace LocalClip.App.Services;

/// <summary>
/// Follows operating-system accessibility and transparency preferences.
/// No frame polling, shader, separate process or background refresh timer.
/// Existing WPF DynamicResource controls update in place.
/// </summary>
public sealed class FlickVisualPreferences : IDisposable
{
    private readonly Application _app;
    private bool _disposed;

    /// <summary>Every key the high-contrast map overrides; removed again when it ends.</summary>
    private static readonly string[] ContrastKeys = [.. BuildContrastBrushes().Keys];

    /// <summary>
    /// Built on every <see cref="Apply"/> from live GetSysColor values, so a
    /// switch between two high-contrast themes never leaves stale colours
    /// (SystemColors' own brushes are cached and may lag the change).
    /// Fills mapped to the Control (button face) colour pair with ControlText.
    /// </summary>
    private static Dictionary<string, Brush> BuildContrastBrushes()
    {
        Brush window = SysBrush(ColorWindow);
        Brush windowText = SysBrush(ColorWindowText);
        Brush control = SysBrush(ColorButtonFace);
        Brush controlText = SysBrush(ColorButtonText);
        Brush highlight = SysBrush(ColorHighlight);
        Brush highlightText = SysBrush(ColorHighlightText);
        return new Dictionary<string, Brush>
        {
            ["Flick.Brush.Canvas"] = window,
            ["Flick.Brush.Surface"] = window,
            ["Flick.Brush.Raised"] = control,
            ["Flick.Brush.Hover"] = control,
            ["Flick.Brush.Frosted"] = window,
            ["Flick.Brush.Scrim"] = window,
            ["Flick.Brush.Toast"] = window,
            ["Flick.Brush.TextPrimary"] = windowText,
            ["Flick.Brush.TextSecondary"] = windowText,
            ["Flick.Brush.TextMuted"] = windowText,
            ["Flick.Brush.Accent"] = highlight,
            ["Flick.Brush.AccentHover"] = highlight,
            ["Flick.Brush.PrimaryGradient"] = highlight,
            ["Flick.Brush.PrimaryGradientHover"] = highlight,
            ["Flick.Brush.BrandAccent"] = windowText,
            ["Flick.Brush.OnAccent"] = highlightText,
            ["Flick.Brush.OnAccentFill"] = highlightText,
            ["Flick.Brush.ShareSurface"] = control,
            ["Flick.Brush.ShareTile"] = control,
            ["Flick.Brush.SharePreview"] = window,
            ["Flick.Brush.Border"] = windowText,
            ["Flick.Brush.Divider"] = windowText,
            ["Flick.Brush.BorderStrong"] = windowText,
            ["Flick.Brush.Focus"] = highlight,
            ["Flick.Brush.Success"] = windowText,
            ["Flick.Brush.Warning"] = windowText,
            ["Flick.Brush.Danger"] = windowText,
            ["Flick.Brush.SurfaceSolid"] = window,
            ["Flick.Brush.Pressed"] = control,
            ["Flick.Brush.Text1"] = windowText,
            ["Flick.Brush.Text2"] = windowText,
            ["Flick.Brush.Text3"] = windowText,
            ["Flick.Brush.Stroke"] = windowText,
            ["Flick.Brush.StrokeStrong"] = windowText,
            ["Flick.Brush.StrokeHover"] = windowText,
            ["Flick.Brush.ControlFill"] = control,
            ["Flick.Brush.ControlFillHover"] = control,
            ["Flick.Brush.ControlFillPressed"] = control,
            ["Flick.Brush.SelectedFill"] = control,
            ["Flick.Brush.TrackFill"] = control,
            ["Flick.Brush.SliderTrack"] = windowText,
            ["Flick.Brush.AccentSoft"] = control,
            ["Flick.Brush.AccentStroke"] = highlight,
            ["Flick.Brush.Primary"] = highlight,
            ["Flick.Brush.PrimaryHover"] = highlight,
            ["Flick.Brush.PrimaryPressed"] = highlight,
            ["Flick.Brush.TextOnPrimary"] = highlightText,
            ["Flick.Brush.Sunset"] = highlight,
            ["Flick.Brush.HorizonTrack"] = control,
            ["Flick.Brush.ScrollThumb"] = windowText,
            ["Flick.Brush.ScrollThumbHover"] = highlight,
            ["Flick.Brush.ScrollThumbPressed"] = highlight,
            ["Flick.Brush.KnobPressed"] = highlight,
            ["Flick.Brush.TextOnSelected"] = controlText,
            ["Flick.Brush.CaptionClose"] = highlight,
            ["Flick.Brush.CaptionClosePressed"] = highlight,
            // Stripes are decoration; high contrast drops them.
            ["Flick.Brush.HorizonStripes"] = System.Windows.Media.Brushes.Transparent
        };
    }

    private const int ColorWindow = 5;
    private const int ColorWindowText = 8;
    private const int ColorHighlight = 13;
    private const int ColorHighlightText = 14;
    private const int ColorButtonFace = 15;
    private const int ColorButtonText = 18;

    [DllImport("user32.dll")]
    private static extern uint GetSysColor(int index);

    private static Brush SysBrush(int index)
    {
        uint bgr;
        try { bgr = GetSysColor(index); }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            bgr = index is ColorWindowText or ColorButtonText ? 0x000000u : 0xFFFFFFu;
        }
        var brush = new SolidColorBrush(Color.FromRgb(
            (byte)(bgr & 0xFF), (byte)((bgr >> 8) & 0xFF), (byte)((bgr >> 16) & 0xFF)));
        brush.Freeze();
        return brush;
    }

    public static bool ShouldAnimate =>
        !SystemParameters.HighContrast && SystemParameters.ClientAreaAnimation;

    public static bool CanUseTransparency
    {
        get
        {
            if (SystemParameters.HighContrast) return false;
            try
            {
                using var key = Registry.CurrentUser.OpenSubKey(
                    @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
                return key?.GetValue("EnableTransparency") is not int enabled || enabled != 0;
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or System.IO.IOException
                or System.Security.SecurityException)
            {
                return false; // Respect the more conservative opaque fallback.
            }
        }
    }

    public FlickVisualPreferences(Application app)
    {
        _app = app ?? throw new ArgumentNullException(nameof(app));
        Apply();
        SystemEvents.UserPreferenceChanged += OnUserPreferenceChanged;
    }

    private void OnUserPreferenceChanged(object? sender, UserPreferenceChangedEventArgs args)
    {
        if (_disposed) return;
        if (_app.Dispatcher.CheckAccess()) Apply();
        else _ = _app.Dispatcher.BeginInvoke(new Action(Apply));
    }

    private void Apply()
    {
        if (_disposed) return;
        if (SystemParameters.HighContrast)
        {
            foreach (var (key, brush) in BuildContrastBrushes())
                _app.Resources[key] = brush;
        }
        else
        {
            // Removing local overrides reveals the original design-token
            // brushes in App.xaml's merged resource dictionaries.
            foreach (var key in ContrastKeys)
                _app.Resources.Remove(key);
        }

        foreach (Window window in _app.Windows)
        {
            if (window is not MainWindow || !window.IsLoaded) continue;
            // The client area is transparent only while Mica is really behind it; otherwise the
            // style's solid canvas returns (a transparent window with no backdrop draws nothing).
            if (CanUseTransparency && FlickBackdropService.TryApplyMica(window))
                window.Background = System.Windows.Media.Brushes.Transparent;
            else
            {
                FlickBackdropService.Reset(window);
                window.ClearValue(Window.BackgroundProperty);
                _ = FlickBackdropService.TryApplyDarkTitleBar(window);
            }
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        SystemEvents.UserPreferenceChanged -= OnUserPreferenceChanged;
    }
}
