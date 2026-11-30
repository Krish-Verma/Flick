using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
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
        {
            try { _singleInstanceActivation = new FlickSingleInstanceActivation(); }
            catch (Exception) { /* Optional activation must not prevent the first instance from opening. */ }
        }
        const string mutexName = "LocalClip_SingleInstance_UserLock";
        _singleInstanceMutex = new Mutex(true, mutexName, out bool createdNew);
        _ownsSingleInstanceMutex = createdNew;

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
            StartupUri = new Uri("Views/DesignSystemPreviewWindow.xaml", UriKind.Relative);
        else StartDisplayGuard(e.Args);

        if (_singleInstanceActivation != null)
        {
            // The event already exists, retaining an early second-launch signal.
            // Register after the default StartupUri has created the real window.
            _ = Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
            {
                if (Dispatcher.HasShutdownStarted || _singleInstanceActivation == null) return;
                try
                {
                    _singleInstanceActivation.Listen(action =>
                    {
                        if (Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished) return false;
                        _ = Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, action);
                        return true;
                    }, () =>
                    {
                        if (MainWindow is LocalClip.App.MainWindow main && !Dispatcher.HasShutdownStarted)
                            main.ActivateFromSecondInstance();
                    });
                }
                catch (Exception)
                {
                    _singleInstanceActivation.Dispose();
                    _singleInstanceActivation = null;
                }
            }));
        }

        _visualPreferences = new FlickVisualPreferences(this);
        RegisterGlobalExceptionHandlers();
        base.OnStartup(e);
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
            var guard = new StartupDrawGuard(Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "LocalClip"));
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

    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        bool fatal = IsFatal(e.Exception);
        if (!fatal) e.Handled = true; // Fatal errors end the process; the log has the cause.
        HandleError("Dispatcher", e.Exception, postBanner: !fatal);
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
