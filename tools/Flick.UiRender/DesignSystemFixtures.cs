using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using LocalClip.App;
using LocalClip.App.Services;
using LocalClip.App.Views;
using LocalClip.Core.Rules;

namespace Flick.UiRender;

internal static partial class Program
{
    private static MethodInfo HoverFeedback() =>
        typeof(FlickHoverFeedback).GetMethod("ApplyFeedback", PrivateStatic)
        ?? throw new MissingMethodException(nameof(FlickHoverFeedback), "ApplyFeedback");

    /// <summary>
    /// The design-system gallery (DesignSystemPreviewWindow) at its full height in four states:
    /// rest, hover (the production hover feedback applied to every control), disabled, and the
    /// high-contrast feedback path (system highlight outline; Windows settings are not changed).
    /// </summary>
    private static void RenderDesignSystemFixtures(Application app)
    {
        var apply = HoverFeedback();
        foreach (var (number, state, shows) in new[]
        {
            (270, "rest", "Design system gallery at rest: tokens, type ramp, buttons, inputs, chips, segmented controls, toast and cards."),
            (271, "hover", "Design system gallery with the production hover feedback applied to every control at once (a state sheet, not a pointer)."),
            (272, "disabled", "Design system gallery with every control disabled."),
            (273, "high-contrast-feedback", "Design system gallery with the high-contrast feedback path (2 px system highlight outline) on every control; " +
                "the Windows high-contrast theme itself is not switched on."),
        })
        {
            var window = new DesignSystemPreviewWindow();
            try
            {
                Brush background = window.Background ?? (Brush)app.FindResource("Flick.Brush.Canvas");
                var scroll = (ScrollViewer)window.Content;
                var page = (FrameworkElement)scroll.Content;
                scroll.Content = null;
                window.Content = null;
                var host = new Border { Background = background, Child = page, Resources = window.Resources, Width = 1120 };
                host.IsEnabled = state != "disabled";
                host.Measure(new Size(1120, double.PositiveInfinity));
                host.Arrange(new Rect(host.DesiredSize));
                host.UpdateLayout();
                if (state is "hover" or "high-contrast-feedback")
                    foreach (var control in ProductVisuals(host).OfType<Control>())
                        apply.Invoke(null, [control, true, false, state == "high-contrast-feedback"]);
                int height = (int)Math.Min(12000, Math.Ceiling(host.DesiredSize.Height));
                RenderElement(host, $"{number}-design-system-{state}.png", 1120, height, shows);
            }
            finally { window.Close(); }
        }
    }

    /// <summary>The shared brand image style rasterized at 100/125/150/200% (main's logo fixture).</summary>
    private static void RenderBrandScaleSamples(Application app)
    {
        int number = 280;
        foreach (int percent in new[] { 100, 125, 150, 200 })
        {
            double scale = percent / 100d;
            int pixels = (int)Math.Round(38 * scale);
            var mark = new Image { Style = (Style)app.FindResource("Flick.Image.BrandMark") };
            mark.Measure(new Size(38, 38));
            mark.Arrange(new Rect(0, 0, 38, 38));
            mark.UpdateLayout();
            var bitmap = new RenderTargetBitmap(pixels, pixels, 96 * scale, 96 * scale, PixelFormats.Pbgra32);
            bitmap.Render(mark);
            Save(bitmap, $"{number++}-logo-{percent}.png", 38, 38,
                $"The shared Flick.Image.BrandMark style rasterized at {percent}% ({pixels} px); not a per-monitor DPI session.");
        }
    }

    /// <summary>
    /// The three tray icon states (spec 5.6) from the production conversion: grey when off, a red
    /// dot while replay runs, an amber badge on a fault. No NotifyIcon is created.
    /// </summary>
    private static void RenderTrayIcons(Harness h)
    {
        int number = 284;
        foreach (var (state, shows) in new[]
        {
            (TrayIconState.Off, "Tray icon, replay off: the greyscale, dimmed logo."),
            (TrayIconState.On, "Tray icon, replay on: the logo with a red dot."),
            (TrayIconState.Fault, "Tray icon, recording fault: the logo with an amber warning badge."),
        })
        {
            object icon = Invoke(h.Main, "CreateTrayIconCore", state, true)
                ?? throw new InvalidOperationException("The tray icon conversion returned nothing.");
            using var lifetime = (IDisposable)icon;
            var handle = (IntPtr)icon.GetType().GetProperty("Handle")!.GetValue(icon)!;
            var bitmap = Imaging.CreateBitmapSourceFromHIcon(handle, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
            Save(bitmap, $"{number++}-tray-{state.ToString().ToLowerInvariant()}.png", bitmap.PixelWidth, bitmap.PixelHeight, shows);
        }
    }
}
