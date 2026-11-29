using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using LocalClip.App.Services.Sound;
using LocalClip.App.Views.Settings;
using LocalClip.App.Views.Sound;
using LocalClip.Core.Models;
using LocalClip.Core.Sound;

namespace Flick.UiRender;

internal static partial class Program
{
    /// <summary>
    /// Synthetic devices for Settings → Sound and the quick panel: speakers (default), AirPods Pro
    /// connected over Bluetooth with a battery reading, a USB microphone, Sony headphones paired but
    /// not connected, and four apps. Nothing here touches Windows audio or Bluetooth.
    /// </summary>
    private static SoundSnapshot FixtureSoundSnapshot()
    {
        SoundEndpoint E(string id, string name, SoundFlow flow, bool active, bool bluetooth, string container, bool isDefault,
            string device = "") => new(id, name, device, flow, active ? SoundDeviceState.Active : SoundDeviceState.Unplugged,
            bluetooth, container, isDefault, isDefault);
        var endpoints = new List<SoundEndpoint>
        {
            E("{out-speakers}", "Speakers (Realtek Audio)", SoundFlow.Output, true, false, "realtek", true),
            E("{out-airpods}", "Headphones (AirPods Pro)", SoundFlow.Output, true, true, "airpods", false, "AirPods Pro"),
            E("{out-airpods-hfp}", "Headset (AirPods Pro Hands-Free)", SoundFlow.Output, false, true, "airpods", false, "AirPods Pro"),
            E("{in-airpods}", "Headset Microphone (AirPods Pro)", SoundFlow.Input, false, true, "airpods", false, "AirPods Pro"),
            E("{in-usb}", "Microphone (USB Audio)", SoundFlow.Input, true, false, "usb", true),
            E("{out-sony}", "Headphones (WH-1000XM5)", SoundFlow.Output, false, true, "sony", false, "WH-1000XM5"),
        };
        var apps = new List<AudioAppSession>
        {
            new(0, "System sounds", 0.6f, false, true),
            new(4120, "Discord", 0.8f, false, false),
            new(5310, "Spotify", 0.45f, false, false),
            new(6620, "VALORANT", 1f, false, false),
        };
        var battery = new AirPodsBattery("AirPods Pro 2", 80, 70, 40, false, false, true, false);
        return new SoundSnapshot(endpoints, SoundDeviceModel.GroupBluetooth(endpoints), new EndpointLevel(0.62f, false),
            new EndpointLevel(0.85f, false), SoundDeviceModel.MergeSessions(apps), battery);
    }

    /// <summary>Features and Sound pages (on and off) and the quick panel over a synthetic backdrop.</summary>
    private static void RenderSoundFixtures(Harness h, SettingsView view, AppSettingsServiceHandle service)
    {
        Attempt("Settings Features", () => RenderSettingsPage(h, view, "Features", 260));
        Attempt("Settings Sound", () => RenderSettingsPage(h, view, "Sound", 263));
        Attempt("Sound quick panel", () => RenderQuickPanel(h, service.Module));
        Attempt("Settings Sound off", () =>
        {
            service.SetSoundModule(false);
            view.OnSoundModuleChanged();
            ShowSettingsPage(h, view, "Sound");
            Render(h, "267-settings-sound-off.png", WideWidth, WideHeight,
                "Settings → Sound while the module is off: one 'Turned off' row pointing to Features. Nothing is loaded.");
            service.SetSoundModule(true);
            view.OnSoundModuleChanged();
        });
    }

    private static void RenderQuickPanel(Harness h, SoundModule module)
    {
        var panel = new SoundQuickPanel(module); // Created, never shown.
        try
        {
            var body = (FrameworkElement)panel.Content;
            panel.Content = null;
            var surface = new Border
            {
                Width = 340, Child = body, CornerRadius = new CornerRadius(8),
                Background = (Brush)panel.FindResource("Flick.Brush.SurfaceSolid"),
                BorderBrush = (Brush)panel.FindResource("Flick.Brush.Border"), BorderThickness = new Thickness(1),
                HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Bottom,
                Margin = new Thickness(12),
            };
            var backdrop = new Grid { Width = 420, Background = new LinearGradientBrush(Color.FromRgb(0x1B, 0x14, 0x2B), Color.FromRgb(0x3B, 0x2A, 0x3E), 30) };
            backdrop.Children.Add(new TextBlock
            {
                Text = "Synthetic desktop", Margin = new Thickness(16, 12, 0, 0), Opacity = .45, Foreground = Brushes.White, FontSize = 12
            });
            backdrop.Children.Add(surface);
            RenderElement(backdrop, "266-sound-quick-panel.png", 420, null,
                "The Sound quick panel from a tray-icon left-click (solid fallback surface; Acrylic on Windows 11): outputs with the " +
                "current one checked, output and microphone levels, AirPods Pro connected with L/R/Case battery, Sony paired but " +
                "not connected, and per-app volume. Synthetic devices.");
        }
        finally { panel.Close(); }
    }

    /// <summary>The render's settings service plus the fixture Sound module it hands to Settings.</summary>
    private sealed class AppSettingsServiceHandle
    {
        private readonly LocalClip.App.Services.AppSettingsService _service;
        public AppSettingsServiceHandle(LocalClip.App.Services.AppSettingsService service, SoundModule module)
        {
            _service = service;
            Module = module;
        }

        public SoundModule Module { get; }
        public bool Enabled { get; private set; } = true;

        public void SetSoundModule(bool enabled)
        {
            Enabled = enabled;
            _service.TryUpdate(settings => settings.SoundModuleEnabled = enabled, out _);
        }
    }
}
