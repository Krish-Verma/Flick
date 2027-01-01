using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using Brush = System.Windows.Media.Brush;
using Brushes = System.Windows.Media.Brushes;
using Color = System.Windows.Media.Color;
using Colors = System.Windows.Media.Colors;
using Point = System.Windows.Point;
using Image = System.Windows.Controls.Image;

namespace LocalClip.App;

/// <summary>
/// Custom caption buttons for the WindowChrome title bar. The maximize button answers
/// WM_NCHITTEST with HTMAXBUTTON so Windows 11 shows Snap layouts on hover (also when
/// maximized); its click arrives as a non-client button message and is handled here.
/// </summary>
public partial class MainWindow
{
    private const int WmNcHitTest = 0x0084;
    private const int WmNcMouseMove = 0x00A0;
    private const int WmNcLButtonDown = 0x00A1;
    private const int WmNcLButtonUp = 0x00A2;
    private const int WmNcMouseLeave = 0x02A2;
    private const int HtMaxButton = 9;
    private const int SmCxPaddedBorder = 92;

    private const int WmStyleChanging = 0x007C;
    private const int GwlStyle = -16;
    private const int WsSysMenu = 0x00080000;
    private const int SmCxFrame = 32;
    private const int SmCyFrame = 33;

    [StructLayout(LayoutKind.Sequential)]
    private struct StyleStruct
    {
        public int StyleOld;
        public int StyleNew;
    }

    [DllImport("user32.dll")] private static extern int GetSystemMetricsForDpi(int index, uint dpi);

    private bool _maximizePressed;
    private HwndSource? _captionSource;

    private void HookCaptionHitTest()
    {
        if (PresentationSource.FromVisual(this) is HwndSource source && !ReferenceEquals(_captionSource, source))
        {
            _captionSource?.RemoveHook(CaptionHook);
            _captionSource = source;
            source.AddHook(CaptionHook);
        }
        UpdateMaximizedChrome();
    }

    private void UnhookCaptionHitTest()
    {
        if (_captionSource == null) return;
        _captionSource.RemoveHook(CaptionHook);
        _captionSource = null;
    }

    private IntPtr CaptionHook(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        switch (message)
        {
            case WmNcHitTest:
                if (IsOverMaximize(lParam))
                {
                    SetMaximizeVisual(_maximizePressed ? "pressed" : "hover");
                    handled = true;
                    return new IntPtr(HtMaxButton);
                }
                SetMaximizeVisual(null);
                break;
            case WmNcLButtonDown when wParam.ToInt32() == HtMaxButton:
                _maximizePressed = true;
                SetMaximizeVisual("pressed");
                handled = true;
                break;
            case WmNcLButtonUp when wParam.ToInt32() == HtMaxButton:
                if (_maximizePressed) ToggleMaximize();
                _maximizePressed = false;
                SetMaximizeVisual(null);
                handled = true;
                break;
            case WmNcMouseMove when wParam.ToInt32() != HtMaxButton:
            case WmNcMouseLeave:
                _maximizePressed = false;
                SetMaximizeVisual(null);
                break;
            case WmStyleChanging when unchecked((int)wParam.ToInt64()) == GwlStyle &&
                lParam != IntPtr.Zero &&
                Services.FlickBackdropService.ShouldSuppressNativeCaptionChrome:
            {
                var styles = Marshal.PtrToStructure<StyleStruct>(lParam);
                if ((styles.StyleNew & WsSysMenu) != 0)
                {
                    styles.StyleNew &= ~WsSysMenu;
                    Marshal.StructureToPtr(styles, lParam, false);
                }
                break;
            }
        }
        return IntPtr.Zero;
    }

    private bool IsOverMaximize(IntPtr lParam)
    {
        if (!BtnMaximize.IsVisible) return false;
        long value = lParam.ToInt64();
        var screen = new Point((short)(value & 0xFFFF), (short)((value >> 16) & 0xFFFF));
        try
        {
            var local = BtnMaximize.PointFromScreen(screen);
            return local.X >= 0 && local.Y >= 0 && local.X < BtnMaximize.ActualWidth && local.Y < BtnMaximize.ActualHeight;
        }
        catch (InvalidOperationException) { return false; } // Not connected to a presentation source yet.
    }

    private void SetMaximizeVisual(string? state)
    {
        if (!Equals(BtnMaximize.Tag, state)) BtnMaximize.Tag = state;
    }

    private void ToggleMaximize() =>
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;

    private void BtnMinimize_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;
    private void BtnMaximize_Click(object sender, RoutedEventArgs e) => ToggleMaximize();
    private void BtnClose_Click(object sender, RoutedEventArgs e) => Close();

    /// <summary>
    /// A maximized WindowChrome window overhangs the monitor by the resize frame; pad the
    /// content by that frame so the title bar and edges stay on screen. Also swaps the glyph.
    /// </summary>
    private void UpdateMaximizedChrome()
    {
        bool maximized = WindowState == WindowState.Maximized;
        if (maximized)
        {
            // The overhang is the sizing frame plus the padded border, in physical pixels at
            // this window's DPI (per-monitor), converted back to DIPs.
            var dpi = VisualTreeHelper.GetDpi(this);
            double horizontal, vertical;
            try
            {
                uint value = (uint)Math.Round(dpi.PixelsPerInchX);
                int padded = GetSystemMetricsForDpi(SmCxPaddedBorder, value);
                horizontal = (GetSystemMetricsForDpi(SmCxFrame, value) + padded) / dpi.DpiScaleX;
                vertical = (GetSystemMetricsForDpi(SmCyFrame, value) + padded) / dpi.DpiScaleY;
            }
            catch (Exception error) when (error is DllNotFoundException or EntryPointNotFoundException)
            {
                var frame = SystemParameters.WindowResizeBorderThickness; // Before Windows 10 1607.
                horizontal = frame.Left + 4;
                vertical = frame.Top + 4;
            }
            WindowRoot.Margin = new Thickness(horizontal, vertical, horizontal, vertical);
        }
        else WindowRoot.Margin = new Thickness(0);
        MaximizeGlyph.Content = FindResource(maximized ? "Flick.Icon.Geometry.Restore" : "Flick.Icon.Geometry.Maximize");
        BtnMaximize.ToolTip = maximized ? "Restore down" : "Maximize";
        System.Windows.Automation.AutomationProperties.SetName(BtnMaximize, maximized ? "Restore down" : "Maximize");
    }
}
