using System.IO;
using System.Reflection;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using LocalClip.App;
using LocalClip.App.ViewModels;
using LocalClip.App.Views;
using LocalClip.App.Views.Components;
using LocalClip.Core.Models;
using LocalClip.Core.Storage;

namespace Flick.UiRender;

/// <summary>
/// Renders the real Flick 1.1 WPF views with synthetic fixtures on an isolated GitHub Actions
/// runner (render-ui.yml). Nothing is shown on screen: the unshown MainWindow's client visual and
/// standalone controls are rasterized directly. No capture helper, encoder, network request,
/// clipboard, drag or real Windows setting is touched. Every PNG is listed in render-catalog.json
/// with what it shows; a fixture group that fails is recorded in render-failures.json, the other
/// groups still render, and the process exits non-zero at the end.
/// </summary>
internal static partial class Program
{
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;
    private const BindingFlags PrivateStatic = BindingFlags.Static | BindingFlags.NonPublic;
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };
    private static readonly List<string> Failures = new();
    private static readonly List<object> Catalog = new();
    private static readonly List<object> LayoutObservations = new();
    private static string _output = "";

    /// <summary>The live shell and its owned fixture state, shared by every fixture group.</summary>
    private sealed class Harness
    {
        public required Application App { get; init; }
        public required MainWindow Main { get; init; }
        public required MainViewModel Vm { get; init; }
        public required FrameworkElement Root { get; init; }
        public required ClipStorage Storage { get; init; }
        public required string Fixtures { get; init; }
        public FixtureLibrary? Library { get; set; }

        public ShelfViewModel Shelf => (ShelfViewModel)Property(Main, "ShelfModel");
        public ShelfView ShelfView => (ShelfView)Property(Main, "Shelf");
        public EditorView Editor => (EditorView)Property(Main, "Editor");
        public StatusPill Pill => (StatusPill)Property(Main, "Pill");
        public EditorViewModel EditorModel => (EditorViewModel)Editor.DataContext;
        public FixtureLibrary Lib => Library ?? throw new InvalidOperationException("The synthetic clip library was not created.");

        public T Find<T>(string name) where T : class => Part<T>(Main, name);
        public T EditorPart<T>(string name) where T : class => Part<T>(Editor, name);
        public T ShelfPart<T>(string name) where T : class => Part<T>(ShelfView, name);
        public object? Call(string method, params object?[] args) => Invoke(Main, method, args);

        public string Content() => Property(Main, "CurrentContent").ToString() ?? "";
    }

    [STAThread]
    private static int Main(string[] args)
    {
        if (Environment.GetEnvironmentVariable("GITHUB_ACTIONS") != "true")
            throw new InvalidOperationException("This synthetic renderer runs only in an isolated GitHub Actions job.");
        _output = Path.GetFullPath(args.Length == 0 ? "ui-render" : args[0]);
        Directory.CreateDirectory(_output);
        string fixtures = Path.Combine(Path.GetTempPath(), "Flick-UiRender-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(fixtures);
        string profile = AppSettings.GetSettingsFilePath();
        if (File.Exists(profile)) throw new InvalidOperationException("Refusing to replace an existing Flick profile.");
        var settings = AppSettings.CreateDefault();
        settings.StorageRoot = fixtures;
        settings.OriginalsFolder = Path.Combine(fixtures, "Originals");
        settings.ExportsFolder = Path.Combine(fixtures, "Exports");
        settings.TempFolder = Path.Combine(fixtures, "Temp");
        // Deterministic title bar: no live RAM/CPU sampling of the harness process.
        settings.ShowResourceUsage = false;
        settings.StartWithWindows = false;
        settings.KeepReplayReadyInBackground = false;
        settings.SaveToFile(profile);

        // Awaited page work (device lists, storage measuring) resumes on this dispatcher, as in the app.
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        // An exception escaping app code on the dispatcher (an async void handler, say) is recorded
        // as a fixture failure instead of ending the run, so the remaining groups still render.
        app.DispatcherUnhandledException += (_, args) =>
        {
            Fail("Unhandled dispatcher exception: " + args.Exception);
            args.Handled = true;
        };
        foreach (string dictionary in new[] { "Colors", "Metrics", "Typography", "Icons", "Controls", "Chrome" })
            app.Resources.MergedDictionaries.Add(new ResourceDictionary {
                Source = new Uri($"/Flick;component/Resources/Theme/Flick.{dictionary}.xaml", UriKind.Relative)
            });
        var main = new MainWindow();
        var vm = (MainViewModel)main.DataContext;
        // An unshown Window still constructs the VM's poll timer. Synthetic state must not be
        // replaced by a real no-host polling result.
        ((DispatcherTimer)typeof(MainViewModel).GetField("_pollTimer", Private)!.GetValue(vm)!).Stop();
        // FlickDialog draws only in the shell's own modal layer (the dialog fixtures).
        app.MainWindow = main;
        // Do not show the Window: Loaded would discover recording targets, register hotkeys and
        // create the tray icon. Render its actual WPF client visual directly instead.
        var root = (FrameworkElement)main.Content;
        // The Window normally paints this underneath its content (Canvas when Mica is off).
        if (root is Panel panel) panel.Background = main.Background;
        var h = new Harness
        {
            App = app, Main = main, Vm = vm, Root = root, Fixtures = fixtures,
            Storage = (ClipStorage)typeof(MainViewModel).GetField("_storage", Private)!.GetValue(vm)!,
        };

        Step(h, "Synthetic clip library", () => h.Library = FixtureLibrary.Create(h, settings));
        Step(h, "Shelf", () => RenderShelfFixtures(h));
        Step(h, "Status pill and Recording health", () => RenderPillFixtures(h));
        Step(h, "Editor and Rewind", () => RenderEditorFixtures(h));
        Step(h, "Settings", () => RenderSettingsFixtures(h));
        Step(h, "Dialogs", () => RenderDialogFixtures(h));
        Step(h, "Toasts", () => RenderToastFixtures(h));
        Step(h, "Design system preview", () => RenderDesignSystemFixtures(app));
        Step(h, "Control interaction states", () => RenderHoverFixtures(app));
        Step(h, "Logo", () => RenderBrandScaleSamples(app));
        Step(h, "Tray icons", () => RenderTrayIcons(h));

        string applicationVersion = typeof(MainWindow).Assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "unknown";
        File.WriteAllText(Path.Combine(_output, "PROVENANCE.txt"), Provenance(applicationVersion));
        WriteEvidence();
        vm.Dispose();
        app.Shutdown();
        Console.WriteLine($"Rendered {Catalog.Count} images; {Failures.Count} fixture failure(s).");
        return Failures.Count == 0 ? 0 : 1;
    }

    private static string Provenance(string version) =>
        "Actual WPF rendering of the Flick 1.1 shell, shelf, editor, Settings, toasts and design system.\n" +
        "Application informational version: " + version + "\n" +
        "Application and renderer commit: " + Environment.GetEnvironmentVariable("GITHUB_SHA") + "\n" +
        "Every image is a synthetic fixture: clip names, games, thumbnails, filmstrip frames, capture source,\n" +
        "audio devices, detected games, levels and export bytes are generated by this renderer. render-catalog.json\n" +
        "lists each PNG with its viewport and what it shows; render-failures.json lists fixture groups that failed.\n" +
        "Sizes are deterministic DIPs at 96 DPI: wide 1440x900, the window minimum (MainWindow MinWidth x MinHeight),\n" +
        "1240x720 for scrolled editor sections, 'full' Settings pages at 1440 wide and their whole scroll height, and\n" +
        "2x crops for the title bar and the timeline.\n" +
        "The MainWindow is never shown: no Loaded, hotkeys, tray icon, capture helper, encoder, MediaElement decode,\n" +
        "clipboard, drag, network or Windows startup change. The VM poll timer is stopped. Popup menus are drawn into\n" +
        "the client image at their placement; no native popup HWND opens. Dialogs use the real same-window FlickDialog\n" +
        "and are dismissed with their safe action (Cancel / OK).\n" +
        "Editor Ready is backed by a real 18.4 MB placeholder file whose name, fingerprint and size pass the production\n" +
        "ReadyShareFile check; it is not playable media. Exporting is a visual state (no export runs). Rewind opens a\n" +
        "synthetic snapshot sentinel that is never decoded.\n" +
        "Settings render over an isolated settings copy whose writer discards saves; storage figures are measured from\n" +
        "the runner's real drive and the fixture folders. The storage-limit confirmation uses a synthetic removal plan\n" +
        "and is cancelled.\n" +
        "Toasts: the clip-saved toast normally uses Acrylic, which a DWM backdrop draws and an offscreen render cannot;\n" +
        "these images use the solid layered fallback surface over a synthetic backdrop.\n" +
        "Interaction-state sheets apply the production FlickHoverFeedback operation; the high-contrast sheet exercises\n" +
        "the feedback path only, without changing Windows settings.\n" +
        "No gameplay, live playback, OS title bar, real recording, Discord acceptance or physical-display QA is claimed.\n";

    // ---- Fixture groups ----

    private static void Step(Harness h, string name, Action action)
    {
        Console.WriteLine("Fixture group: " + name);
        try { action(); }
        catch (Exception error) { Fail(name + ": " + Unwrap(error)); }
        finally
        {
            try { Reset(h); }
            catch (Exception error) { Fail(name + " (reset): " + Unwrap(error).Message); }
        }
    }

    private static Exception Unwrap(Exception error) =>
        error is TargetInvocationException { InnerException: { } inner } ? Unwrap(inner) : error;

    private static void Fail(string message)
    {
        Failures.Add(message);
        Console.Error.WriteLine("FIXTURE FAILURE: " + message);
        WriteEvidence();
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    /// <summary>Back to a neutral shell between groups: shelf, replay off, no panel, banner or snackbar.</summary>
    private static void Reset(Harness h)
    {
        if (LocalClip.App.Services.FlickDialog.IsOpen) throw new InvalidOperationException("A dialog was left open.");
        typeof(MainWindow).GetField("_backgroundWorkRunning", Private)?.SetValue(h.Main, false);
        if (h.Vm.CaptureStatus != "Off") h.Vm.CaptureStatus = "Off";
        h.Call("UpdateStatusBadgeColor");
        h.Find<Border>("RecordingHealthPanel").Visibility = Visibility.Collapsed;
        if (h.Content() != "Shelf") h.Call("ShowShelf");
        Invoke(h.ShelfView, "CloseQuickLook");
        h.Shelf.DismissSnackbar(commit: true);
        if (!string.IsNullOrEmpty(h.Vm.SearchQuery)) h.Vm.ClearLibrarySearch();
        foreach (string key in h.Vm.BannerService.Items.Select(item => item.Key).ToList()) h.Vm.BannerService.Remove(key);
        DrainDispatcherThroughContextIdle(h.Main.Dispatcher);
    }

    private static void WriteEvidence()
    {
        if (_output.Length == 0) return;
        File.WriteAllText(Path.Combine(_output, "render-catalog.json"), JsonSerializer.Serialize(new {
            Synthetic = true, Commit = Environment.GetEnvironmentVariable("GITHUB_SHA"), Images = Catalog
        }, Json));
        File.WriteAllText(Path.Combine(_output, "layout-observations.json"), JsonSerializer.Serialize(LayoutObservations, Json));
        File.WriteAllText(Path.Combine(_output, "render-failures.json"), JsonSerializer.Serialize(new {
            BatchMustFail = Failures.Count > 0, Failures
        }, Json));
    }

    // ---- Rendering the shell ----

    /// <summary>A popup (menu) drawn into the client image at a DIP position.</summary>
    private sealed record Overlay(FrameworkElement Element, Point At);

    private static void Render(Harness h, string file, int width, int height, string shows) =>
        RenderShell(h, file, width, height, shows);

    /// <summary>
    /// Settles bindings and layout at the viewport, waits for the bounded thumbnail loads, then
    /// rasterizes the shell. <paramref name="crop"/> (DIPs) keeps one region; <paramref name="scale"/>
    /// rasterizes at a higher DPI for crisp crops.
    /// </summary>
    private static void RenderShell(Harness h, string file, int width, int height, string shows,
        Func<Rect>? crop = null, double scale = 1, IReadOnlyList<Overlay>? overlays = null)
    {
        // One image failing (a slow load, a crop outside the viewport) is recorded; the group goes on.
        try { RenderShellCore(h, file, width, height, shows, crop, scale, overlays); }
        catch (Exception error) { Fail(file + ": " + Unwrap(error)); }
    }

    private static void RenderShellCore(Harness h, string file, int width, int height, string shows,
        Func<Rect>? crop, double scale, IReadOnlyList<Overlay>? overlays)
    {
        SettleShell(h, width, height);
        ObserveShell(h, file, width, height);
        BitmapSource image = Rasterize(h.Root, width, height, scale);
        if (overlays is { Count: > 0 })
        {
            var visual = new DrawingVisual();
            using (var context = visual.RenderOpen())
            {
                context.DrawImage(image, new Rect(0, 0, width, height));
                foreach (var overlay in overlays)
                {
                    var element = overlay.Element;
                    var size = element.RenderSize;
                    var bitmap = Rasterize(element, (int)Math.Ceiling(size.Width), (int)Math.Ceiling(size.Height), scale, arrange: false);
                    context.DrawImage(bitmap, new Rect(overlay.At, new Size(Math.Ceiling(size.Width), Math.Ceiling(size.Height))));
                }
            }
            var composed = new RenderTargetBitmap(Pixels(width, scale), Pixels(height, scale), 96 * scale, 96 * scale, PixelFormats.Pbgra32);
            composed.Render(visual);
            image = composed;
        }
        if (crop != null)
        {
            Rect region = Rect.Intersect(crop(), new Rect(0, 0, width, height));
            Require(!region.IsEmpty && region.Width > 0 && region.Height > 0, "The crop region is outside the viewport in " + file);
            image = new CroppedBitmap(image, new Int32Rect((int)Math.Floor(region.X * scale), (int)Math.Floor(region.Y * scale),
                Math.Min(Pixels(region.Width, scale), image.PixelWidth - (int)Math.Floor(region.X * scale)),
                Math.Min(Pixels(region.Height, scale), image.PixelHeight - (int)Math.Floor(region.Y * scale))));
        }
        Save(image, file, width, height, shows);
    }

    private static int Pixels(double dips, double scale) => (int)Math.Ceiling(dips * scale);

    private static void SettleShell(Harness h, int width, int height)
    {
        // The responsive title bar reads the window width; match the viewport being rendered.
        if (Math.Abs(h.Main.Width - width) > .5 || Math.Abs(h.Main.Height - height) > .5)
        {
            h.Main.Width = width;
            h.Main.Height = height;
            h.Call("UpdateResponsiveTitleBar");
        }
        SettleLibraryPresentation(h.Vm, h.Main.Dispatcher);
        SettleLayout(h.Root, width, height);
        CompleteSnapshotThumbnails(h.Root);
        SettleLayout(h.Root, width, height);
    }

    private static void SettleLayout(FrameworkElement root, double width, double height)
    {
        var viewport = new Size(width, height);
        var bounds = new Rect(0, 0, width, height);
        // A live Window schedules another measure after binding and template changes. This
        // detached client visual repeats the same work explicitly. The unshown Window never runs Loaded.
        for (int pass = 0; pass < 3; pass++)
        {
            DrainDispatcherThroughContextIdle(root.Dispatcher);
            root.Dispatcher.Invoke(() => { }, DispatcherPriority.DataBind);
            InvalidateVisualMeasure(root);
            root.Measure(viewport);
            root.Arrange(bounds);
            root.UpdateLayout();
            root.Dispatcher.Invoke(() => { }, DispatcherPriority.Render);
            root.UpdateLayout();
            DrainDispatcherThroughContextIdle(root.Dispatcher);
        }
    }

    /// <summary>The Save clip caption must never clip (main's check, kept); recorded per image.</summary>
    private static void ObserveShell(Harness h, string file, int width, int height)
    {
        var save = h.Find<Button>("BtnSaveReplay");
        var presenter = FindVisualDescendant<ContentPresenter>(save);
        bool captionFits = true;
        double required = 0;
        // Visibility, not IsVisible: an unshown window's elements never report IsVisible.
        if (presenter != null && save.Visibility == Visibility.Visible)
        {
            presenter.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            double caption = Math.Max(0, presenter.DesiredSize.Width - presenter.Margin.Left - presenter.Margin.Right);
            SettleLayout(h.Root, width, height);
            required = caption + save.Padding.Left + save.Padding.Right + save.BorderThickness.Left + save.BorderThickness.Right;
            double tolerance = 0.5 / VisualTreeHelper.GetDpi(save).DpiScaleX;
            captionFits = save.ActualWidth + tolerance >= required && presenter.ActualWidth + tolerance >= caption;
        }
        LayoutObservations.Add(new {
            image = file, viewportWidth = width, viewportHeight = height, content = h.Content(),
            captureStatus = h.Vm.CaptureStatus, saveCaption = Convert.ToString(save.Content),
            saveActualWidth = save.ActualWidth, saveRequiredWidth = required, captionFits,
            dialogOpen = LocalClip.App.Services.FlickDialog.IsOpen,
        });
        if (!captionFits) Fail($"Save caption is clipped in {file}: {save.ActualWidth:F1} < {required:F1}.");
    }

    private static BitmapSource Rasterize(FrameworkElement element, int width, int height, double scale = 1, bool arrange = true)
    {
        if (arrange)
        {
            element.Measure(new Size(width, height));
            element.Arrange(new Rect(0, 0, width, height));
            element.UpdateLayout();
        }
        var bitmap = new RenderTargetBitmap(Pixels(width, scale), Pixels(height, scale), 96 * scale, 96 * scale, PixelFormats.Pbgra32);
        bitmap.Render(element);
        return bitmap;
    }

    /// <summary>Lays out a standalone element at a width (and its natural or a fixed height) and saves it.</summary>
    private static void RenderElement(FrameworkElement element, string file, int width, int? height, string shows, double scale = 1)
    {
        element.Measure(new Size(width, height ?? double.PositiveInfinity));
        int finalHeight = height ?? (int)Math.Ceiling(element.DesiredSize.Height);
        element.Arrange(new Rect(0, 0, width, finalHeight));
        element.UpdateLayout();
        DrainDispatcherThroughContextIdle(element.Dispatcher);
        element.Measure(new Size(width, height ?? double.PositiveInfinity));
        finalHeight = height ?? (int)Math.Ceiling(element.DesiredSize.Height);
        element.Arrange(new Rect(0, 0, width, finalHeight));
        element.UpdateLayout();
        element.Dispatcher.Invoke(() => { }, DispatcherPriority.Render);
        Save(Rasterize(element, width, finalHeight, scale, arrange: false), file, width, finalHeight, shows);
    }

    private static void Save(BitmapSource image, string file, int width, int height, string shows)
    {
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(image));
        using (var stream = File.Create(Path.Combine(_output, file))) encoder.Save(stream);
        Catalog.Add(new { file, viewport = $"{width}x{height}", pixels = $"{image.PixelWidth}x{image.PixelHeight}", shows, synthetic = true });
        Console.WriteLine("Rendered " + file);
    }

    // ---- Settling helpers (main's, kept) ----

    private static void InvalidateVisualMeasure(DependencyObject visual)
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(visual); i++)
            InvalidateVisualMeasure(VisualTreeHelper.GetChild(visual, i));
        if (visual is UIElement element) element.InvalidateMeasure();
    }

    private static void SettleLibraryPresentation(MainViewModel vm, Dispatcher dispatcher)
    {
        var work = vm.WhenLibraryPresentationSettledAsync();
        var elapsed = System.Diagnostics.Stopwatch.StartNew();
        while (!work.IsCompleted)
        {
            if (elapsed.Elapsed > TimeSpan.FromSeconds(15))
                throw new TimeoutException("Owned library fixture observations did not finish.");
            DrainDispatcherThroughContextIdle(dispatcher);
            Thread.Sleep(1);
        }
        work.GetAwaiter().GetResult();
        DrainDispatcherThroughContextIdle(dispatcher);
    }

    private static void CompleteSnapshotThumbnails(FrameworkElement root)
    {
        var loads = new List<Task>();
        void Visit(DependencyObject visual)
        {
            if (visual is Image image && image.Visibility == Visibility.Visible &&
                !string.IsNullOrWhiteSpace(LocalClip.App.Services.AsyncThumbnail.GetPath(image)))
                loads.Add(LocalClip.App.Services.AsyncThumbnail.LoadForSnapshotAsync(image));
            for (int index = 0; index < VisualTreeHelper.GetChildrenCount(visual); index++)
                Visit(VisualTreeHelper.GetChild(visual, index));
        }
        Visit(root);
        Task completed = Task.WhenAll(loads);
        var elapsed = System.Diagnostics.Stopwatch.StartNew();
        // The production loader marshals frozen stills back to this dispatcher.
        // Pump it rather than synchronously blocking its completion continuation.
        while (!completed.IsCompleted)
        {
            if (elapsed.Elapsed > TimeSpan.FromSeconds(10))
                throw new TimeoutException("Bounded fixture still images did not finish loading.");
            root.Dispatcher.Invoke(() => { }, DispatcherPriority.ContextIdle);
            Thread.Sleep(1);
        }
        completed.GetAwaiter().GetResult();
        root.UpdateLayout();
    }

    /// <summary>Pumps the dispatcher until <paramref name="done"/> or the deadline; false on timeout.</summary>
    private static bool PumpUntil(Func<bool> done, Dispatcher dispatcher, double seconds = 10)
    {
        var timer = System.Diagnostics.Stopwatch.StartNew();
        while (!done() && timer.Elapsed < TimeSpan.FromSeconds(seconds))
        {
            DrainDispatcherThroughContextIdle(dispatcher);
            Thread.Sleep(5);
        }
        DrainDispatcherThroughContextIdle(dispatcher);
        return done();
    }

    // ---- Reflection helpers: the shell keeps these members private or internal ----

    private static T Part<T>(FrameworkElement scope, string name) where T : class =>
        scope.FindName(name) as T ?? throw new InvalidOperationException(
            $"{scope.GetType().Name} has no element '{name}' of type {typeof(T).Name}.");

    private static object Property(object target, string name) =>
        target.GetType().GetProperty(name, Private | BindingFlags.Public)?.GetValue(target)
        ?? throw new MissingMemberException(target.GetType().Name, name);

    private static object? Invoke(object target, string name, params object?[] args)
    {
        var candidates = target.GetType().GetMethods(Private | BindingFlags.Public)
            .Where(method => method.Name == name && method.GetParameters().Length == args.Length).ToArray();
        if (candidates.Length != 1) throw new MissingMethodException(target.GetType().Name, name + $" ({args.Length} arguments)");
        return candidates[0].Invoke(target, args);
    }

    private static T? FindVisualDescendant<T>(DependencyObject visual) where T : DependencyObject
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(visual); i++)
        {
            var child = VisualTreeHelper.GetChild(visual, i);
            if (child is T match) return match;
            if (FindVisualDescendant<T>(child) is { } nested) return nested;
        }
        return null;
    }

    private static IEnumerable<DependencyObject> ProductVisuals(DependencyObject root)
    {
        yield return root;
        for (int index = 0; index < VisualTreeHelper.GetChildrenCount(root); index++)
            foreach (var child in ProductVisuals(VisualTreeHelper.GetChild(root, index))) yield return child;
    }

    private static Rect RelativeBounds(FrameworkElement child, FrameworkElement ancestor) =>
        child.TransformToAncestor(ancestor).TransformBounds(new Rect(child.RenderSize));

    private static bool ProductContains(Rect outer, Rect inner) => inner.Width > 0 && inner.Height > 0 &&
        inner.Left >= outer.Left - 1 && inner.Top >= outer.Top - 1 && inner.Right <= outer.Right + 1 && inner.Bottom <= outer.Bottom + 1;

    private static bool HasVisualAncestor(DependencyObject child, DependencyObject ancestor, DependencyObject boundary)
    {
        for (DependencyObject? current = VisualTreeHelper.GetParent(child); current != null; current = VisualTreeHelper.GetParent(current))
        {
            if (ReferenceEquals(current, ancestor)) return true;
            if (ReferenceEquals(current, boundary)) return false;
        }
        return false;
    }

    private static bool IsInRenderedPath(FrameworkElement child, FrameworkElement boundary)
    {
        for (DependencyObject? current = child; current != null; current = VisualTreeHelper.GetParent(current))
        {
            if (current is UIElement element && element.Visibility != Visibility.Visible) return false;
            if (ReferenceEquals(current, boundary)) return child.ActualWidth > 0 && child.ActualHeight > 0;
        }
        return false;
    }

    private static bool IsUserScrollSurface(ScrollViewer surface, FrameworkElement boundary)
    {
        if (!IsInRenderedPath(surface, boundary)) return false;
        // WPF single-line text inputs use ScrollViewer PART_ContentHost for caret positioning;
        // that implementation detail is not a second vertically scrolling pane.
        for (DependencyObject? current = VisualTreeHelper.GetParent(surface); current != null; current = VisualTreeHelper.GetParent(current))
        {
            if (current is TextBox { AcceptsReturn: false } or PasswordBox) return false;
            if (ReferenceEquals(current, boundary)) break;
        }
        return true;
    }
}
