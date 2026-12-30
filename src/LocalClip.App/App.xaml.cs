using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Brushes = System.Windows.Media.Brushes;
using Color = System.Windows.Media.Color;
using FontFamily = System.Windows.Media.FontFamily;
using LocalClip.App.Services;
using LocalClip.Core.Diagnostics;
using LocalClip.Core.Rules;

namespace LocalClip.App;

/// <summary>
/// Interaction logic for App.xaml
/// </summary>
public partial class App : System.Windows.Application
{
    private static Mutex? _singleInstanceMutex;
    private static bool _ownsSingleInstanceMutex;
    private FlickVisualPreferences? _visualPreferences;
    private FlickSingleInstanceActivation? _singleInstanceActivation;

    protected override void OnStartup(StartupEventArgs e)
    {
        bool designPreview = e.Args.Any(arg => arg.Equals("--design-preview", StringComparison.OrdinalIgnoreCase));
        if (!designPreview)
            RegisterGlobalExceptionHandlers();

        if (!designPreview)
        {
            try { _singleInstanceActivation = new FlickSingleInstanceActivation(); }
            catch (Exception) { /* Optional activation must not prevent the first instance from opening. */ }
        }
        const string mutexName = "LocalClip_SingleInstance_UserLock";
        bool createdNew = true;
        try
        {
            _singleInstanceMutex = new Mutex(true, mutexName, out createdNew);
            _ownsSingleInstanceMutex = createdNew;
        }
        catch (Exception error)
        {
            // Never fail silently if the single-instance mutex cannot be created.
            FlickLog.Error("SingleInstance", error);
        }

        if (!createdNew)
        {
            // A deliberate second launch shows the existing tray instance.
            // Logon/minimized launches and design fixtures never steal focus.
            if (FlickSingleInstanceActivation.ShouldActivateExisting(e.Args))
                _singleInstanceActivation?.RequestActivation();
            _singleInstanceActivation?.Dispose();
            _singleInstanceActivation = null;
            Shutdown();
            return;
        }

        // Designer-only opt-in: normal users still start the same qualified main window.
        if (designPreview)
        {
            base.OnStartup(e);
            var preview = new Views.DesignSystemPreviewWindow();
            MainWindow = preview;
            preview.Show();
            _startupComplete = true;
            return;
        }

        StartDisplayGuard(e.Args);
        try { _visualPreferences = new FlickVisualPreferences(this); }
        catch (Exception error) { FlickLog.Error("VisualPreferences", error); }

        base.OnStartup(e);
        try
        {
            var main = new LocalClip.App.MainWindow();
            MainWindow = main;
            AttachSingleInstanceActivation(main);
            Action? onStartupCompleted = null;
            onStartupCompleted = () =>
            {
                _startupComplete = true;
                main.FirstVisibleFrameRendered -= onStartupCompleted;
                main.HiddenTrayStartupCompleted -= onStartupCompleted;
            };
            main.FirstVisibleFrameRendered += onStartupCompleted;
            if (main.ShouldLaunchInTray)
            {
                main.HiddenTrayStartupCompleted += onStartupCompleted;
                main.StartHiddenInTray();
            }
            else
            {
                FlickStartupTrace.Step("opening window");
                main.Show();
            }
        }
        catch (Exception error)
        {
            HandleStartupFailure(error);
        }
    }

    private void AttachSingleInstanceActivation(LocalClip.App.MainWindow main)
    {
        if (_singleInstanceActivation == null) return;
        try
        {
            _singleInstanceActivation.Listen(action =>
            {
                if (Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished) return false;
                _ = Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, action);
                return true;
            }, () =>
            {
                if (!Dispatcher.HasShutdownStarted)
                    main.ActivateFromSecondInstance();
            });
        }
        catch (Exception error)
        {
            FlickLog.Write("SingleInstance", FlickLog.Describe(error));
            _singleInstanceActivation.Dispose();
            _singleInstanceActivation = null;
        }
    }

    public const string RecoveredErrorBannerKey = "app-error";
    public const string SafeDisplayArgument = "--safe-display";

    /// <summary>
    /// A start whose window never drew (blank grey window) switches the next start to safe
    /// display: software rendering and no Mica. Must run before any window exists.
    /// </summary>
    private void StartDisplayGuard(string[] args)
    {
        try
        {
            var guard = new StartupDrawGuard(FlickLog.ResolveLocalDataDirectory());
            bool safe = guard.SafeDisplay ||
                args.Any(arg => arg.Equals(SafeDisplayArgument, StringComparison.OrdinalIgnoreCase));
            if (safe)
            {
                RenderOptions.ProcessRenderMode = RenderMode.SoftwareOnly;
                FlickBackdropService.SafeDisplay = true;
            }
            FlickStartupTrace.Begin(guard, safe);
            guard.BeginAttempt();
            FlickStartupTrace.StartWatchdog(Dispatcher);
        }
        catch (Exception error)
        {
            // Diagnostics must never stop Flick from opening.
            FlickLog.Error("Startup", error);
        }
    }

    // Spec 7 App #4: log every unhandled error and show a recoverable banner
    // instead of crashing or failing silently.
    private void RegisterGlobalExceptionHandlers()
    {
        DispatcherUnhandledException += OnDispatcherUnhandledException;
        TaskScheduler.UnobservedTaskException += OnUnobservedTaskException;
        AppDomain.CurrentDomain.UnhandledException += OnAppDomainUnhandledException;
    }

    private void UnregisterGlobalExceptionHandlers()
    {
        DispatcherUnhandledException -= OnDispatcherUnhandledException;
        TaskScheduler.UnobservedTaskException -= OnUnobservedTaskException;
        AppDomain.CurrentDomain.UnhandledException -= OnAppDomainUnhandledException;
    }

    internal static bool IsFatal(Exception error) => error is OutOfMemoryException or StackOverflowException
        or AccessViolationException or InvalidProgramException or BadImageFormatException
        or System.Runtime.InteropServices.SEHException;

    // Flood and re-entry protection: an error inside a handler (logging, posting the
    // banner) must not recurse, and an exception thrown in a loop logs one full stack
    // plus "(repeated N times)" counters and at most one banner per 10 s.
    private static readonly ErrorReportThrottle ErrorThrottle = new();
    [ThreadStatic] private static bool _handlingError;
    private bool _startupComplete;
    private bool _startupErrorShown;

    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        bool fatal = IsFatal(e.Exception);
        bool canHandle = !fatal && (_startupComplete || !_startupErrorShown);
        if (canHandle) e.Handled = true; // Fatal errors end the process; the log has the cause.
        HandleError("Dispatcher", e.Exception, postBanner: _startupComplete && !fatal);
        if (!fatal && !_startupComplete)
            ShowStartupErrorWindow(e.Exception);
    }

    private void HandleStartupFailure(Exception error)
    {
        try { FlickLog.Error("Startup", error); } catch { }
        ShowStartupErrorWindow(error);
    }

    private void ShowStartupErrorWindow(Exception error)
    {
        if (_startupErrorShown || Dispatcher.HasShutdownStarted) return;
        _startupErrorShown = true;
        try
        {
            // Styled self-contained WPF window (zero theme/asset assumptions in case startup failed early).
            var bg = new SolidColorBrush(Color.FromRgb(0x15, 0x16, 0x22));
            var panelBg = new SolidColorBrush(Color.FromRgb(0x20, 0x22, 0x34));
            var border = new SolidColorBrush(Color.FromRgb(0x36, 0x39, 0x52));
            var fg = new SolidColorBrush(Color.FromRgb(0xF2, 0xEF, 0xF9));
            var muted = new SolidColorBrush(Color.FromRgb(0xB4, 0xAF, 0xC8));
            var accent = new SolidColorBrush(Color.FromRgb(0xFF, 0x6E, 0x5A));

            var window = new Window
            {
                Title = "Flick — Startup Error",
                Width = 460,
                SizeToContent = SizeToContent.Height,
                ResizeMode = ResizeMode.NoResize,
                WindowStartupLocation = WindowStartupLocation.CenterScreen,
                Background = bg,
                Foreground = fg
            };

            var stack = new System.Windows.Controls.StackPanel { Margin = new Thickness(24) };
            stack.Children.Add(new System.Windows.Controls.TextBlock
            {
                Text = "Flick couldn't finish starting",
                FontSize = 18,
                FontWeight = FontWeights.SemiBold,
                Foreground = fg,
                Margin = new Thickness(0, 0, 0, 8)
            });
            stack.Children.Add(new System.Windows.Controls.TextBlock
            {
                Text = "An unexpected error prevented the main window from opening. Details were saved to the diagnostic log.",
                TextWrapping = TextWrapping.Wrap,
                Foreground = muted,
                Margin = new Thickness(0, 0, 0, 12)
            });
            stack.Children.Add(new System.Windows.Controls.Border
            {
                Background = panelBg,
                BorderBrush = border,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(12),
                Margin = new Thickness(0, 0, 0, 16),
                Child = new System.Windows.Controls.TextBlock
                {
                    Text = $"{error.GetType().Name}: {error.Message}",
                    TextWrapping = TextWrapping.Wrap,
                    Foreground = fg,
                    FontFamily = new FontFamily("Consolas"),
                    FontSize = 12
                }
            });

            var actions = new System.Windows.Controls.StackPanel
            {
                Orientation = System.Windows.Controls.Orientation.Horizontal,
                HorizontalAlignment = HorizontalAlignment.Right
            };
            var openLogBtn = new System.Windows.Controls.Button
            {
                Content = "Open log",
                Padding = new Thickness(14, 7, 14, 7),
                Margin = new Thickness(0, 0, 8, 0),
                Background = panelBg,
                Foreground = fg,
                BorderBrush = border
            };
            openLogBtn.Click += (_, _) => { try { FlickLog.Open(); } catch { } };
            var closeBtn = new System.Windows.Controls.Button
            {
                Content = "Close",
                Padding = new Thickness(16, 7, 16, 7),
                Background = accent,
                Foreground = Brushes.White,
                BorderThickness = new Thickness(0)
            };
            closeBtn.Click += (_, _) => window.Close();
            actions.Children.Add(openLogBtn);
            actions.Children.Add(closeBtn);
            stack.Children.Add(actions);

            window.Content = stack;
            if (MainWindow is LocalClip.App.MainWindow brokenMain)
            {
                try { brokenMain.Hide(); } catch { }
            }
            MainWindow = window;
            ShutdownMode = ShutdownMode.OnMainWindowClose;
            window.Show();
        }
        catch
        {
            Shutdown(1);
        }
    }

    private void OnUnobservedTaskException(object? sender, UnobservedTaskExceptionEventArgs e)
    {
        e.SetObserved();
        HandleError("Task", e.Exception, postBanner: true);
    }

    private void OnAppDomainUnhandledException(object sender, UnhandledExceptionEventArgs e) =>
        HandleError(e.IsTerminating ? "AppDomain (terminating)" : "AppDomain", e.ExceptionObject as Exception, postBanner: false);

    private void HandleError(string source, Exception? error, bool postBanner)
    {
        if (_handlingError) return; // Re-entered from our own logging or banner code.
        _handlingError = true;
        try
        {
            var decision = ErrorThrottle.Observe(FlickLog.KeyFor(error), DateTime.UtcNow);
            if (decision.Summary != null) FlickLog.Write(source, decision.Summary);
            if (decision.WriteFull) FlickLog.Error(source, error);
            if (postBanner && ErrorThrottle.TryPostBanner(DateTime.UtcNow)) PostRecoveredBanner();
        }
        catch (Exception)
        {
            // Never let error reporting raise a second error.
        }
        finally { _handlingError = false; }
    }

    private void PostRecoveredBanner()
    {
        if (Dispatcher.HasShutdownStarted) return;
        // BannerService de-duplicates by key; MainWindow is read on the UI thread only.
        _ = Dispatcher.BeginInvoke(new Action(() =>
        {
            try
            {
                if (MainWindow is LocalClip.App.MainWindow main)
                    main.ViewModel.BannerService.Post(RecoveredErrorBannerKey, BannerKind.Danger,
                        "Something went wrong. Flick recovered.", "Open log", FlickLog.Open);
            }
            catch (Exception error) { FlickLog.Write("Banner", FlickLog.Describe(error)); }
        }));
    }

    protected override void OnExit(ExitEventArgs e)
    {
        UnregisterGlobalExceptionHandlers();
        _singleInstanceActivation?.Dispose();
        _singleInstanceActivation = null;
        _visualPreferences?.Dispose();
        _visualPreferences = null;
        if (_ownsSingleInstanceMutex) _singleInstanceMutex?.ReleaseMutex();
        _singleInstanceMutex?.Dispose();
        _ownsSingleInstanceMutex = false;
        _singleInstanceMutex = null;
        base.OnExit(e);
    }
}
