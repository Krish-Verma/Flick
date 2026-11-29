using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using LocalClip.App.Views;
using LocalClip.Core.Rules;

namespace Flick.UiRender;

internal static partial class Program
{
    /// <summary>
    /// Toasts (spec 5.5) on the real ToastOverlayWindow content. The clip-saved toast normally sits
    /// on an Acrylic window, which only the DWM compositor can draw; offscreen it is rendered on the
    /// solid layered fallback surface (the surface Danger and other action-less toasts always use).
    /// Each toast sits 24 px in from the corner of a synthetic dark backdrop. No window is shown.
    /// </summary>
    private static void RenderToastFixtures(Harness h)
    {
        RenderToast("260-toast-saved-solid-fallback.png",
            "Clip saved toast: logo, 'Clip saved', 'Valorant · 0:30', Copy for Discord (primary, copy icon) and Open. " +
            "Drawn on the solid fallback surface: Acrylic cannot be rendered offscreen.",
            window => window.SetContent(ToastText.Saved, ToastText.SavedDetail(FixtureLibrary.Valorant, 30), false,
                ToastText.CopyForDiscord, ToastText.Open, true));
        RenderToast("261-toast-failed.png",
            "Clip not saved toast (Danger heading, the reason on one line, no actions), the click-through solid surface.",
            window => window.SetContent(ToastText.NotSaved,
                ToastText.FailureDetail("The clips folder isn't available. Choose another folder in Settings → Storage."), true, "", "", false));
        RenderToast("262-toast-rewind-ready.png",
            "Rewind ready toast: 'Rewind ready', 'Rewind · last 2:00' and Open. Drawn on the solid fallback surface (Acrylic not rendered offscreen).",
            window => window.SetMessage(ToastText.RewindReady, RewindRules.Header(120), false, ToastText.Open));
    }

    private static void RenderToast(string file, string shows, Action<ToastOverlayWindow> content)
    {
        // acrylic: false is the layered, solid-tint toast; it is created but never shown.
        var window = new ToastOverlayWindow(acrylic: false);
        try
        {
            content(window);
            var toast = (FrameworkElement)window.Content;
            window.Content = null;
            var backdrop = new Grid { Width = 560, Height = 240 };
            backdrop.Background = new LinearGradientBrush(Color.FromRgb(0x1B, 0x14, 0x2B), Color.FromRgb(0x3B, 0x2A, 0x3E), 30);
            backdrop.Children.Add(new TextBlock
            {
                Text = "Synthetic backdrop", Margin = new Thickness(20, 16, 0, 0), Opacity = .45,
                Foreground = Brushes.White, FontSize = 12
            });
            toast.HorizontalAlignment = HorizontalAlignment.Right;
            toast.VerticalAlignment = VerticalAlignment.Bottom;
            toast.Margin = new Thickness(ToastOverlayWindow.EdgeMargin);
            backdrop.Children.Add(toast);
            RenderElement(backdrop, file, 560, 240, shows);
        }
        finally { window.Close(); }
    }
}
