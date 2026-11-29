using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using LocalClip.App.Services;
using LocalClip.App.ViewModels;
using LocalClip.App.Views;
using LocalClip.Core.Models;

namespace Flick.UiRender;

internal static partial class Program
{
    private static readonly List<object> DialogObservations = new();

    /// <summary>
    /// Main's dialog fixtures on the 1.1 shell: Rename (shelf F2, cancelled), Export details
    /// (editor Share status, OK) and one synthetic long message that must scroll inside the
    /// shared modal with its actions fixed. No rename, save or external operation happens.
    /// </summary>
    private static void RenderDialogFixtures(Harness h)
    {
        var vm = h.Vm;
        var item = h.Shelf.Find(h.Lib.MarkerClip.Id) ?? throw new InvalidOperationException("The rename fixture card is missing.");
        h.Shelf.SelectOnly(item);
        string titleBefore = item.Clip.Title;
        vm.SettingsService.Flush(); // Earlier fixture changes (the capture source) are written now, not mid-comparison.
        byte[] preferencesBefore = File.ReadAllBytes(AppSettings.GetSettingsFilePath());
        RenderDialog(h, "290-dialog-rename-wide.png", WideWidth, WideHeight, "Cancel",
            "Rename clip dialog over the shelf (F2): caption, prompt, the title in a text box, Cancel and Save. Cancelled.",
            () => Invoke(h.ShelfView, "Rename", item), expectInput: true);
        RenderDialog(h, "291-dialog-rename-minimum.png", MinimumWidth(h), MinimumHeight(h), "Cancel",
            "Rename clip dialog at the window minimum. Cancelled.",
            () => Invoke(h.ShelfView, "Rename", item), expectInput: true);

        string statusBefore = vm.ExportStatusMessage;
        try
        {
            Open(h, h.Lib.MarkerClip);
            vm.ExportStatusMessage = "Export failed: " + string.Join(" ", Enumerable.Repeat(
                "Synthetic retained export detail; the selected output folder was unavailable. No export is running.", 6));
            string full = vm.ExportStatusMessage;
            RenderDialog(h, "292-dialog-export-details-minimum.png", MinimumWidth(h), MinimumHeight(h), "OK",
                "Export details dialog (Share status → Details) with a long synthetic failure, at the window minimum; the full message is kept.",
                () => Invoke(h.Editor, "ShareDetails_Click", h.Editor, new RoutedEventArgs()), expectedMessage: full);
        }
        finally { vm.ExportStatusMessage = statusBefore; }

        RenderDialog(h, "293-dialog-long-detail-minimum.png", MinimumWidth(h), MinimumHeight(h), "OK",
            "A synthetic long message in the shared modal at the window minimum, scrolled to its end: one body scroller, OK stays fixed.",
            () => FlickDialog.Show("Synthetic long retained detail: " +
                string.Join(" ", Enumerable.Repeat("A local file was unavailable. Choose an accessible folder and try again.", 20)),
                "Synthetic details"), requireOverflow: true);

        vm.SettingsService.Flush();
        Require(item.Clip.Title == titleBefore, "The rename fixture changed the clip title.");
        Require(preferencesBefore.SequenceEqual(File.ReadAllBytes(AppSettings.GetSettingsFilePath())), "Dialog fixtures changed the preferences.");
    }

    /// <summary>
    /// Opens a real FlickDialog through <paramref name="open"/>, renders the shell while it is open
    /// (from inside the dialog's own dispatcher frame), checks its geometry, then presses the
    /// safe action. Geometry problems are recorded as failures; the image is kept.
    /// </summary>
    private static void RenderDialog(Harness h, string file, int width, int height, string safeLabel, string shows, Action open,
        bool expectInput = false, bool requireOverflow = false, string? expectedMessage = null)
    {
        bool observed = false;
        Exception? failure = null;
        h.Main.Dispatcher.BeginInvoke(new Action(() =>
        {
            var host = h.Find<ContentControl>("DialogContentHost");
            Button? safe = null;
            try
            {
                Require(FlickDialog.IsOpen, "The dialog did not open.");
                observed = true;
                SettleShell(h, width, height);
                var buttons = ProductVisuals(host).OfType<Button>().ToArray();
                safe = buttons.FirstOrDefault(button => Equals(button.Content, safeLabel))
                    ?? throw new InvalidOperationException($"The dialog has no '{safeLabel}' action.");
                var scrollers = ProductVisuals(host).OfType<ScrollViewer>().Where(candidate => IsUserScrollSurface(candidate, host)).ToArray();
                var inputs = ProductVisuals(host).OfType<TextBox>().ToArray();
                Rect bounds = new(h.Root.RenderSize);
                bool actionsFit = buttons.All(button => ProductContains(bounds, RelativeBounds(button, h.Root)));
                bool singleBodyScroll = scrollers.Length == 1 && double.IsFinite(scrollers[0].ViewportHeight) && scrollers[0].ViewportHeight > 0 &&
                    buttons.All(button => !HasVisualAncestor(button, scrollers[0], host));
                bool inputFits = inputs.Length == (expectInput ? 1 : 0) && inputs.All(input => ProductContains(bounds, RelativeBounds(input, h.Root)));
                bool fullMessage = expectedMessage == null ||
                    ProductVisuals(host).OfType<TextBlock>().Any(text => text.Text.Contains(expectedMessage, StringComparison.Ordinal));
                bool overflowWorks = !requireOverflow;
                if (requireOverflow && scrollers.Length == 1)
                {
                    scrollers[0].ScrollToBottom();
                    SettleLayout(h.Root, width, height);
                    overflowWorks = scrollers[0].ScrollableHeight > 0 && scrollers[0].VerticalOffset > 0;
                }
                RenderShell(h, file, width, height, shows);
                DialogObservations.Add(new { image = file, actionsFit, singleBodyScroll, inputFits, inputExpected = expectInput,
                    overflowRequired = requireOverflow, overflowWorks, fullMessage, safeAction = safeLabel });
                File.WriteAllText(Path.Combine(_output, "dialog-observations.json"), JsonSerializer.Serialize(DialogObservations, Json));
                if (!actionsFit || !singleBodyScroll || !inputFits || !fullMessage || !overflowWorks)
                    Fail($"Dialog geometry regressed in {file} (actions {actionsFit}, one scroller {singleBodyScroll}, input {inputFits}, " +
                        $"message {fullMessage}, overflow {overflowWorks}).");
            }
            catch (Exception error) { failure = error; }
            finally
            {
                // Always leave through the safe action; never confirm in a rendering fixture.
                safe ??= ProductVisuals(host).OfType<Button>().FirstOrDefault(button => Equals(button.Content, safeLabel));
                safe?.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            }
        }), DispatcherPriority.Normal);
        open();
        DrainDispatcherThroughContextIdle(h.Main.Dispatcher);
        if (FlickDialog.IsOpen) throw new InvalidOperationException("The dialog did not close in " + file);
        if (failure != null) throw new InvalidOperationException("Dialog fixture failed: " + file, failure);
        if (!observed) throw new InvalidOperationException("The dialog never opened for " + file);
    }
}
