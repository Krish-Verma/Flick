using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shell;
using System.Windows.Forms;
using LocalClip.App.Services;
using Brush = System.Windows.Media.Brush;

namespace LocalClip.App.Views;

/// <summary>
/// The clip-saved toast window (spec 5.5): a small transient surface at the bottom right of
/// the monitor the player is using (the foreground window's monitor). It never activates
/// (WS_EX_NOACTIVATE), so the game keeps focus. Where Windows 11 offers it the window uses
/// the Acrylic transient backdrop (DWMSBT_TRANSIENTWINDOW); otherwise it is a layered window
/// with the Toast tint. A toast without actions is click-through. No polling, no effects.
/// </summary>
public partial class ToastOverlayWindow : Window
{
    private const int GwlExstyle = -20;
    private const int WsExTransparent = 0x20;
    private const int WsExToolwindow = 0x80;
    private const int WsExNoactivate = 0x08000000;
    private const uint SwpNoactivate = 0x0010;
    private const uint SwpNozorder = 0x0004;
    /// <summary>Distance from the work area's edges (prototype: right 24, bottom 24).</summary>
    public const double EdgeMargin = 24;

    [DllImport("user32.dll", EntryPoint = "GetWindowLongW", SetLastError = true)]
    private static extern int GetWindowLong(IntPtr hwnd, int index);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongW", SetLastError = true)]
    private static extern int SetWindowLong(IntPtr hwnd, int index, int value);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint flags);

    [DllImport("shcore.dll")]
    private static extern int GetDpiForMonitor(IntPtr monitor, int dpiType, out uint dpiX, out uint dpiY);

    private const uint MonitorDefaultToNearest = 2;
    private const int MdtEffectiveDpi = 0;
    private const int WmNcHitTest = 0x0084;
    private const int HtTransparent = -1;

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowPos(IntPtr hwnd, IntPtr insertAfter, int x, int y, int cx, int cy, uint flags);

    private bool _interactive;
    private readonly bool _wantsAcrylic;

    /// <summary>True when the Acrylic backdrop was accepted for this window.</summary>
    public bool UsesAcrylic { get; private set; }

    public ToastOverlayWindow() : this(FlickBackdropService.CanUseAcrylic) { }

    /// <summary>
    /// <paramref name="acrylic"/> must be decided before the window exists: a DWM backdrop needs a
    /// non-layered window, while the fallback needs AllowsTransparency for its rounded tint.
    /// </summary>
    public ToastOverlayWindow(bool acrylic)
    {
        InitializeComponent();
        _wantsAcrylic = acrylic;
        if (acrylic)
        {
            // The DWM frame spans the client area; the compositor draws the blur and the corners.
            WindowChrome.SetWindowChrome(this, new WindowChrome
            {
                CaptionHeight = 0, ResizeBorderThickness = new Thickness(0), GlassFrameThickness = new Thickness(-1),
                UseAeroCaptionButtons = false, CornerRadius = new CornerRadius(0)
            });
        }
        else AllowsTransparency = true;
        SourceInitialized += (_, _) =>
        {
            UsesAcrylic = _wantsAcrylic && FlickBackdropService.TryApplyAcrylic(this);
            if (_wantsAcrylic && !UsesAcrylic) Background = (Brush)FindResource("Flick.Brush.Toast");
            NotificationBody.UseAcrylicSurface(UsesAcrylic);
            ApplyExtendedStyle();
            // A non-layered (Acrylic) window ignores WS_EX_TRANSPARENT; answering HTTRANSPARENT to
            // hit tests makes a toast without actions click-through on that path too.
            HwndSource.FromHwnd(new WindowInteropHelper(this).Handle)?.AddHook(HitTestHook);
        };
    }

    public Components.FlickClipToast Body => NotificationBody;

    /// <summary>Clicked the primary action ("Copy for Discord", or "Open" on Rewind ready).</summary>
    public event EventHandler? ActionClicked
    {
        add => NotificationBody.ActionClicked += value;
        remove => NotificationBody.ActionClicked -= value;
    }

    /// <summary>Clicked the secondary action ("Open" on Clip saved).</summary>
    public event EventHandler? SecondaryClicked
    {
        add => NotificationBody.SecondaryClicked += value;
        remove => NotificationBody.SecondaryClicked -= value;
    }

    /// <summary>Kept for Task 11's Rewind toast: one action, no icon.</summary>
    public void SetMessage(string heading, string detail, bool error, string actionLabel = "") =>
        SetContent(heading, detail, error, actionLabel, "", showCopyIcon: false);

    public void SetContent(string heading, string detail, bool error, string primary, string secondary, bool showCopyIcon)
    {
        NotificationBody.Heading = heading;
        NotificationBody.Detail = detail;
        NotificationBody.IsError = error;
        NotificationBody.SetActions(primary, secondary, showCopyIcon);
        NotificationBody.SetActionsEnabled(true);
        SetInteractive(!string.IsNullOrWhiteSpace(primary) || !string.IsNullOrWhiteSpace(secondary));
    }

    /// <summary>
    /// A toast with actions accepts the pointer (clicks, and hover pausing its timer); every toast
    /// stays non-activating. Without actions a layered toast is click-through.
    /// </summary>
    private void SetInteractive(bool interactive)
    {
        _interactive = interactive;
        IsHitTestVisible = interactive;
        ToastRoot.IsHitTestVisible = interactive;
        ApplyExtendedStyle();
    }

    private IntPtr HitTestHook(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (message != WmNcHitTest || _interactive) return IntPtr.Zero;
        handled = true;
        return new IntPtr(HtTransparent);
    }

    /// <summary>The effective DPI scale of the monitor a window is on (the game's monitor), or null.</summary>
    private static (double X, double Y)? MonitorScale(IntPtr windowOnMonitor)
    {
        try
        {
            IntPtr monitor = MonitorFromWindow(windowOnMonitor, MonitorDefaultToNearest);
            if (monitor == IntPtr.Zero || GetDpiForMonitor(monitor, MdtEffectiveDpi, out uint x, out uint y) != 0 || x == 0 || y == 0)
                return null;
            return (x / 96d, y / 96d);
        }
        catch (DllNotFoundException) { return null; }
        catch (EntryPointNotFoundException) { return null; }
    }

    private void ApplyExtendedStyle()
    {
        IntPtr hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero) return;
        int exstyle = GetWindowLong(hwnd, GwlExstyle) | WsExNoactivate | WsExToolwindow;
        // WS_EX_TRANSPARENT only makes a layered window click-through; an Acrylic toast keeps hit testing.
        exstyle = _interactive || UsesAcrylic ? exstyle & ~WsExTransparent : exstyle | WsExTransparent;
        // (The Acrylic path is made click-through by HitTestHook instead.)
        _ = SetWindowLong(hwnd, GwlExstyle, exstyle);
    }

    /// <summary>Bottom right of the monitor with the foreground window (the game), 24 px in from the work area.</summary>
    public void PlaceOnForegroundDisplay()
    {
        IntPtr foreground = GetForegroundWindow();
        var display = foreground != IntPtr.Zero ? Screen.FromHandle(foreground) : Screen.PrimaryScreen;
        if (display is null) return;
        UpdateLayout();
        // Position in the monitor's physical coordinates through Win32, so mixed scaling never
        // puts the toast on the wrong display.
        IntPtr hwnd = new WindowInteropHelper(this).Handle;
        // Size for the target monitor's DPI, not the monitor the toast happens to be on now.
        var dpi = VisualTreeHelper.GetDpi(this);
        var target = foreground != IntPtr.Zero ? MonitorScale(foreground) : null;
        double scaleX = Math.Max(1d, target?.X ?? dpi.DpiScaleX), scaleY = Math.Max(1d, target?.Y ?? dpi.DpiScaleY);
        int width = (int)Math.Ceiling(ActualWidth * scaleX);
        int height = (int)Math.Ceiling(ActualHeight * scaleY);
        int x = display.WorkingArea.Right - width - (int)Math.Round(EdgeMargin * scaleX);
        int y = display.WorkingArea.Bottom - height - (int)Math.Round(EdgeMargin * scaleY);
        if (!SetWindowPos(hwnd, IntPtr.Zero, x, y, width, height, SwpNoactivate | SwpNozorder))
        {
            Left = display.WorkingArea.Right / scaleX - ActualWidth - EdgeMargin;
            Top = display.WorkingArea.Bottom / scaleY - ActualHeight - EdgeMargin;
        }
    }
}
