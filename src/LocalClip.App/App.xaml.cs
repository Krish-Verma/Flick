using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;
using LocalClip.App.Services;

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

    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        FlickLog.Error("Dispatcher", e.Exception);
        if (IsFatal(e.Exception)) return; // Let the process end; the log has the cause.
        e.Handled = true;
        PostRecoveredBanner();
    }

    private void OnUnobservedTaskException(object? sender, UnobservedTaskExceptionEventArgs e)
    {
        FlickLog.Error("Task", e.Exception);
        e.SetObserved();
        PostRecoveredBanner();
    }

    private static void OnAppDomainUnhandledException(object sender, UnhandledExceptionEventArgs e) =>
        FlickLog.Error(e.IsTerminating ? "AppDomain (terminating)" : "AppDomain", e.ExceptionObject as Exception);

    private void PostRecoveredBanner()
    {
        try
        {
            if (Dispatcher.HasShutdownStarted) return;
            // BannerService marshals to the UI thread itself; MainWindow may be read off-thread only via the dispatcher.
            _ = Dispatcher.BeginInvoke(new Action(() =>
            {
                if (MainWindow is LocalClip.App.MainWindow main)
                    main.ViewModel.BannerService.Post(RecoveredErrorBannerKey, BannerKind.Danger,
                        "Something went wrong. Flick recovered.", "Open log", FlickLog.Open);
            }));
        }
        catch (Exception error) { FlickLog.Error("Banner", error); }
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
