using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace LocalClip.App.Services;

/// <summary>
/// Optional Windows 11 compositor backdrop; no background capture, custom
/// pixel shader, timer, or additional process. Solid fallback is mandatory.
/// Not wired into the existing capture window until the approved shell slice.
/// </summary>
public static class FlickBackdropService
{
    private const int DwmwaSystemBackdropType = 38;
    private const int DwmSystemBackdropAuto = 0;
    private const int DwmSystemBackdropMica = 2;
    private const int DwmSystemBackdropTransient = 3; // DWMSBT_TRANSIENTWINDOW (Acrylic)
    private const int DwmwaWindowCornerPreference = 33;
    private const int DwmCornerRound = 2; // DWMWCP_ROUND
    // Windows 11 DWM attributes allow native caption theming while retaining
    // genuine Windows min/max/close, keyboard access, Snap and resize.
    private const int DwmwaUseImmersiveDarkMode = 20;
    private const int DwmwaCaptionColor = 35;
    private const int DwmwaTextColor = 36;
    private const int DwmwaBorderColor = 34;

    [DllImport("dwmapi.dll", PreserveSig = true)]
    private static extern int DwmSetWindowAttribute(
        IntPtr hwnd, int attribute, ref int value, int size);

    /// <summary>
    /// Theme the real Windows caption, not a fake WPF title bar. No custom
    /// borderless window, per-frame effect, animation, timer or memory churn.
    /// Windows high-contrast remains fully owned by the OS.
    /// </summary>
    public static bool TryApplyDarkTitleBar(Window window)
    {
        ArgumentNullException.ThrowIfNull(window);
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000) ||
            SystemParameters.HighContrast) return false;
        IntPtr hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd == IntPtr.Zero) return false;
        try
        {
            int darkMode = 1;
            bool hasWindowChrome = System.Windows.Shell.WindowChrome.GetWindowChrome(window) != null;
            int bg = hasWindowChrome
                ? unchecked((int)0xFFFFFFFE) // DWMWA_COLOR_NONE: let WindowChrome + Mica draw without an opaque DWM caption bar or native glyphs.
                : ResourceColorRef(window, "Flick.Color.Surface", 21, 22, 34);
            int fg = ResourceColorRef(window, "Flick.Color.TextPrimary", 242, 239, 249);
            int edge = ResourceColorRef(window, "Flick.Color.Divider", 37, 35, 50);
            bool dark = DwmSetWindowAttribute(
                hwnd, DwmwaUseImmersiveDarkMode, ref darkMode, sizeof(int)) >= 0;
            bool caption = DwmSetWindowAttribute(
                hwnd, DwmwaCaptionColor, ref bg, sizeof(int)) >= 0;
            if (!hasWindowChrome)
            {
                _ = DwmSetWindowAttribute(
                    hwnd, DwmwaTextColor, ref fg, sizeof(int));
            }
            _ = DwmSetWindowAttribute(
                hwnd, DwmwaBorderColor, ref edge, sizeof(int));
            return dark && caption;
        }
        catch (DllNotFoundException) { return false; }
        catch (EntryPointNotFoundException) { return false; }
    }

    private static int ColorRef(byte r, byte g, byte b) =>
        r | (g << 8) | (b << 16);

    private static int ResourceColorRef(Window window, string key, byte r, byte g, byte b) =>
        window.TryFindResource(key) is System.Windows.Media.Color color
            ? ColorRef(color.R, color.G, color.B) : ColorRef(r, g, b);

    /// <summary>
    /// Safe display (the last start never drew a frame): no Mica or Acrylic this session, so the
    /// window keeps its solid background under software rendering.
    /// </summary>
    public static bool SafeDisplay { get; set; }

    public static bool TryApplyMica(Window window)
    {
        ArgumentNullException.ThrowIfNull(window);
        if (SafeDisplay || !FlickVisualPreferences.CanUseTransparency ||
            !OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22621))
            return false;

        IntPtr hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd == IntPtr.Zero) return false;

        int desired = DwmSystemBackdropMica;
        try
        {
            // HRESULT >= 0 means accepted, not proof of visible translucency.
            return DwmSetWindowAttribute(
                hwnd, DwmwaSystemBackdropType, ref desired, sizeof(int)) >= 0;
        }
        catch (DllNotFoundException) { return false; }
        catch (EntryPointNotFoundException) { return false; }
    }

    /// <summary>Windows 11 22H2+ with transparency effects on: the transient Acrylic backdrop is available.</summary>
    public static bool CanUseAcrylic => !SafeDisplay &&
        FlickVisualPreferences.CanUseTransparency && OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22621);

    /// <summary>
    /// Acrylic for transient surfaces (the toast, spec 4: DWMSBT_TRANSIENTWINDOW). The window must
    /// be non-layered with its DWM frame extended over the client area (WindowChrome glass -1) and
    /// a transparent background. Also asks for dark mode, so the tint is dark, and rounded corners.
    /// Returns false (the caller keeps its solid tint) when Windows refuses or is too old.
    /// </summary>
    public static bool TryApplyAcrylic(Window window)
    {
        ArgumentNullException.ThrowIfNull(window);
        if (!CanUseAcrylic) return false;
        IntPtr hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd == IntPtr.Zero) return false;
        try
        {
            int dark = 1, round = DwmCornerRound, transient = DwmSystemBackdropTransient;
            _ = DwmSetWindowAttribute(hwnd, DwmwaUseImmersiveDarkMode, ref dark, sizeof(int));
            _ = DwmSetWindowAttribute(hwnd, DwmwaWindowCornerPreference, ref round, sizeof(int));
            return DwmSetWindowAttribute(hwnd, DwmwaSystemBackdropType, ref transient, sizeof(int)) >= 0;
        }
        catch (DllNotFoundException) { return false; }
        catch (EntryPointNotFoundException) { return false; }
    }

    public static void Reset(Window window)
    {
        ArgumentNullException.ThrowIfNull(window);
        IntPtr hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd == IntPtr.Zero) return;
        int defaultType = DwmSystemBackdropAuto;
        try
        {
            _ = DwmSetWindowAttribute(
                hwnd, DwmwaSystemBackdropType, ref defaultType, sizeof(int));
            // Reset custom caption controls when disposing the native window.
            int defaultColor = unchecked((int)0xFFFFFFFF);
            int noDarkPreference = 0;
            _ = DwmSetWindowAttribute(
                hwnd, DwmwaCaptionColor, ref defaultColor, sizeof(int));
            _ = DwmSetWindowAttribute(
                hwnd, DwmwaTextColor, ref defaultColor, sizeof(int));
            _ = DwmSetWindowAttribute(
                hwnd, DwmwaBorderColor, ref defaultColor, sizeof(int));
            _ = DwmSetWindowAttribute(
                hwnd, DwmwaUseImmersiveDarkMode, ref noDarkPreference, sizeof(int));
        }
        catch (DllNotFoundException) { }
        catch (EntryPointNotFoundException) { }
    }
}
