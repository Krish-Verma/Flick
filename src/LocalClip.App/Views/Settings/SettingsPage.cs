using System;
using System.Windows;
using System.Windows.Controls;
using LocalClip.App.Services;
using LocalClip.App.Views.Components;
using LocalClip.Core.Models;
using LocalClip.Core.Rules;

namespace LocalClip.App.Views.Settings;

/// <summary>
/// Base for one Settings page (spec 5.4). Every page has the same hierarchy: Display title,
/// a one-line lede, Subtitle group headings over cards of <see cref="SettingRow"/>s, and
/// Restore defaults at the bottom. Controls write through <see cref="Apply"/>, which runs the
/// change through <see cref="AppSettingsService.TryUpdate"/>: a valid value applies at once,
/// an invalid one is not applied and shows inline under that row in Danger.
/// </summary>
public class SettingsPage : UserControl
{
    private SettingsContext? _context;
    /// <summary>True while controls are being filled from settings, so their change events don't write back.</summary>
    protected bool Loading { get; private set; }

    /// <summary>Key in the section list ("Recording", "Games"…).</summary>
    public virtual string PageKey => "";
    /// <summary>The page has fields <see cref="SettingsPageDefaults"/> can restore.</summary>
    public virtual bool HasDefaults => true;
    /// <summary>The page shows "Changes apply next time replay starts." while replay runs.</summary>
    public virtual bool HasRestartNote => false;

    public SettingsContext Context => _context ?? throw new InvalidOperationException("The page is not attached.");
    protected AppSettings S => Context.Settings;
    public bool IsAttached => _context != null;
    public bool IsShown { get; private set; }

    public void Attach(SettingsContext context)
    {
        _context = context ?? throw new ArgumentNullException(nameof(context));
        Reload();
        OnAttached();
    }

    /// <summary>Fills every control from the live settings without writing anything back.</summary>
    public void Reload()
    {
        if (_context == null) return;
        Loading = true;
        try { Populate(); }
        finally { Loading = false; }
        UpdateRestartNote();
    }

    protected virtual void OnAttached() { }
    protected virtual void Populate() { }

    /// <summary>The page became the visible section (live meters, measurements start here).</summary>
    public void Show()
    {
        if (IsShown) return;
        IsShown = true;
        Reload();
        OnShown();
    }

    /// <summary>The page is hidden, Settings closed, or the window hid: stop anything live.</summary>
    public void Hide()
    {
        if (!IsShown) return;
        IsShown = false;
        OnHidden();
    }

    protected virtual void OnShown() { }
    protected virtual void OnHidden() { }

    /// <summary>Settings is closing for good: cancel scans and release what the page holds.</summary>
    public virtual void Leave() => Hide();

    /// <summary>Live replay state changed (restart note, meter captions).</summary>
    public virtual void OnCaptureStateChanged() => UpdateRestartNote();

    /// <summary>Settings changed outside this page (tray, pill menu, banner): refresh the controls.</summary>
    public virtual void OnSettingsChangedElsewhere() => Reload();

    protected void UpdateRestartNote()
    {
        if (!HasRestartNote || FindName("RestartNote") is not UIElement note || _context == null) return;
        note.Visibility = SettingsPresentation.ShowsReplayRestartNote(Context.CaptureStatus())
            ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>
    /// Applies <paramref name="change"/> through the settings service. On a rejected value the
    /// row shows the reason in Danger and nothing changes; on success its error clears.
    /// The change must be plain property sets: the service runs it on a copy first.
    /// </summary>
    protected bool Apply(Action<AppSettings> change, SettingRow? row = null)
    {
        if (Loading || _context == null) return false;
        bool applied = Context.TryUpdate(change, out string error);
        if (row != null) row.Error = applied ? "" : error;
        return applied;
    }

    protected static void ShowError(SettingRow row, string? error) => row.Error = error ?? "";

    /// <summary>Restore defaults for this page only, after a confirmation.</summary>
    protected void RestoreDefaults_Click(object sender, RoutedEventArgs e)
    {
        if (!HasDefaults || !ConfirmRestoreDefaults()) return;
        RestoreDefaults();
    }

    /// <summary>The confirmation text names what is kept. Tests call <see cref="RestoreDefaults"/> directly.</summary>
    protected virtual string RestoreDefaultsMessage =>
        $"Restore the default {PageKey.ToLowerInvariant()} settings? Your clips aren't affected.";

    protected virtual bool ConfirmRestoreDefaults() =>
        FlickDialog.Show(RestoreDefaultsMessage, "Restore defaults", MessageBoxButton.YesNo,
            MessageBoxImage.Question, MessageBoxResult.No) == MessageBoxResult.Yes;

    /// <summary>Resets this page's fields (<see cref="SettingsPageDefaults"/>) and refreshes the controls.</summary>
    public virtual bool RestoreDefaults()
    {
        if (!HasDefaults || _context == null) return false;
        var defaults = AppSettings.CreateDefault();
        bool applied = Context.TryUpdate(settings => SettingsPageDefaults.Apply(PageKey, settings, defaults), out string error);
        Reload();
        AfterRestoreDefaults(applied, error);
        return applied;
    }

    protected virtual void AfterRestoreDefaults(bool applied, string error) { }
}
