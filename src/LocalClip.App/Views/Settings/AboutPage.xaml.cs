using System;
using System.Diagnostics;
using System.IO;
using System.Windows;
using LocalClip.App.Services;

namespace LocalClip.App.Views.Settings;

/// <summary>Settings → About (spec 5.4): version, privacy, licences, the log, diagnostics and uninstall.</summary>
public partial class AboutPage : SettingsPage
{
    private const string RepositoryUrl = "https://github.com/Krish-Verma/Flick";

    public AboutPage()
    {
        InitializeComponent();
        TxtVersion.Text = "Flick " + FlickUpdateService.CurrentVersion;
        RowUninstall.Help = FlickUninstallLauncher.IsInstalled
            ? "Your videos and exports are kept."
            : "Portable copy: quit Flick, then delete its folder. Your videos are kept.";
    }

    public override string PageKey => "About";
    public override bool HasDefaults => false;

    /// <summary>The user confirmed Uninstall (main's flow); the shell checks for running work and launches it.</summary>
    public event Action? UninstallRequested;
    /// <summary>"Export…" on Diagnostics (the shell asks where to save the ZIP).</summary>
    public event Action? DiagnosticsRequested;

    private void Privacy_Click(object sender, RoutedEventArgs e) => OpenDocument("PRIVACY.md", RowPrivacy);
    private void Licences_Click(object sender, RoutedEventArgs e) => OpenDocument("THIRD-PARTY-NOTICES.md", RowLicences);

    /// <summary>Opens a document shipped beside Flick, or its copy on GitHub.</summary>
    private static void OpenDocument(string name, Components.SettingRow row)
    {
        row.Error = "";
        string local = Path.Combine(AppContext.BaseDirectory, name);
        string target = File.Exists(local) ? local : RepositoryUrl + "/blob/main/" + name;
        try { Process.Start(new ProcessStartInfo(target) { UseShellExecute = true }); }
        catch (Exception) { row.Error = "Couldn't open it. Visit github.com/Krish-Verma/Flick."; }
    }

    private void OpenLog_Click(object sender, RoutedEventArgs e)
    {
        RowLog.Error = "";
        try { FlickLog.Open(); }
        catch (Exception error) { RowLog.Error = "Couldn't open the log. " + error.Message; }
    }

    private void ExportDiagnostics_Click(object sender, RoutedEventArgs e) => DiagnosticsRequested?.Invoke();

    private void UninstallFlick_Click(object sender, RoutedEventArgs e)
    {
        if (!FlickUninstallLauncher.IsInstalled)
        {
            FlickDialog.Show(Window.GetWindow(this),
                "This is a portable copy. Quit Flick from the tray and delete its folder. Your videos and settings live separately.",
                "Portable Flick", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        if (FlickDialog.Show(Window.GetWindow(this),
                "Uninstall Flick now? Replay stops. The uninstaller asks separately whether to remove settings and caches. Your recordings and exports are kept.",
                "Uninstall Flick", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes)
            return;
        UninstallRequested?.Invoke();
    }
}
