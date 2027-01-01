using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;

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
    private const int GwlStyle = -16;
    private const int WsSysMenu = 0x00080000;
    private const uint SwpNoSize = 0x0001;
    private const uint SwpNoMove = 0x0002;
    private const uint SwpNoZOrder = 0x0004;
    private const uint SwpNoActivate = 0x0010;
    private const uint SwpFrameChanged = 0x0020;
    private const int WtaNonClient = 1;
    private const uint WtncaNoDrawCaption = 0x00000001;
    private const uint WtncaNoDrawIcon = 0x00000002;
    private const uint WtncaNoSysMenu = 0x00000004;
    private const uint WtncaNoMirrorHelp = 0x00000008;

    [StructLayout(LayoutKind.Sequential)]
    private struct WtaOptions
    {
        public uint Flags;
        public uint Mask;
    }

    [DllImport("dwmapi.dll", PreserveSig = true)]
    private static extern int DwmSetWindowAttribute(
        IntPtr hwnd, int attribute, ref int value, int size);

    [DllImport("uxtheme.dll", PreserveSig = true)]
    private static extern int SetWindowThemeAttribute(
        IntPtr hwnd, int attribute, ref WtaOptions options, uint size);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongW", SetLastError = true)]
    private static extern int GetWindowLong(IntPtr hwnd, int index);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongW", SetLastError = true)]
    private static extern int SetWindowLong(IntPtr hwnd, int index, int newValue);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowPos(
        IntPtr hwnd, IntPtr hwndInsertAfter, int x, int y, int cx, int cy, uint flags);

    internal static bool ShouldSuppressNativeCaptionChrome =>
        OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000) && !SystemParameters.HighContrast;

    internal static void SuppressNativeCaptionChrome(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero || !ShouldSuppressNativeCaptionChrome) return;
        var options = new WtaOptions
        {
            Flags = WtncaNoDrawCaption | WtncaNoDrawIcon | WtncaNoSysMenu | WtncaNoMirrorHelp,
            Mask = WtncaNoDrawCaption | WtncaNoDrawIcon | WtncaNoSysMenu | WtncaNoMirrorHelp
        };
        try
        {
            _ = SetWindowThemeAttribute(hwnd, WtaNonClient, ref options, (uint)Marshal.SizeOf<WtaOptions>());
        }
        catch (DllNotFoundException) { }
        catch (EntryPointNotFoundException) { }

        // On Windows 11 with WindowChrome (GlassFrameThickness="-1") + Mica (DWMSBT_MAINWINDOW),
        // DWM still composites native min/max/close glyphs onto the extended glass frame whenever
        // WS_SYSMENU is set — even with UseAeroCaptionButtons="False" and DWMWA_COLOR_NONE.
        // Clearing WS_SYSMENU removes native caption buttons while preserving WS_THICKFRAME,
        // WS_MINIMIZEBOX, WS_MAXIMIZEBOX, rounded corners, resize, and HTMAXBUTTON Snap Layouts.
        try
        {
            int style = GetWindowLong(hwnd, GwlStyle);
            if ((style & WsSysMenu) != 0)
            {
                _ = SetWindowLong(hwnd, GwlStyle, style & ~WsSysMenu);
                // SWP_NOACTIVATE without SWP_SHOWWINDOW keeps a tray-hidden HWND hidden.
                _ = SetWindowPos(
                    hwnd, IntPtr.Zero, 0, 0, 0, 0,
                    SwpNoMove | SwpNoSize | SwpNoZOrder | SwpNoActivate | SwpFrameChanged);
            }
        }
        catch (DllNotFoundException) { }
        catch (EntryPointNotFoundException) { }
    }

    /// <summary>
    /// Theme the real Windows caption, not a fake WPF title bar. No custom
    /// borderless window, per-frame effect, animation, timer or memory churn.
    /// Windows high-contrast remains fully owned by the OS.
    /// </summary>
    public static bool TryApplyDarkTitleBar(Window window) =>
        TryApplyDarkTitleBar(window, suppressNativeCaptionChrome: true);

    /// <summary>
    /// Theme the real Windows caption attributes, optionally deferring
    /// <see cref="SuppressNativeCaptionChrome"/> (which invokes <c>SWP_FRAMECHANGED</c>)
    /// until <see cref="System.Windows.Shell.WindowChrome"/> and caption hit-testing settle.
    /// </summary>
    public static bool TryApplyDarkTitleBar(Window window, bool suppressNativeCaptionChrome)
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
            if (hasWindowChrome && suppressNativeCaptionChrome)
            {
                SuppressNativeCaptionChrome(hwnd);
            }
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

    /// <summary>True whenever safe display or WPF software-only rendering is active.</summary>
    public static bool IsSafeDisplayActive =>
        SafeDisplay || RenderOptions.ProcessRenderMode == RenderMode.SoftwareOnly;

    public static bool TryApplyMica(Window window)
    {
        ArgumentNullException.ThrowIfNull(window);
        if (IsSafeDisplayActive || !FlickVisualPreferences.CanUseTransparency ||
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
    public static bool CanUseAcrylic => !IsSafeDisplayActive &&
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
