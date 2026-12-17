using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using LocalClip.Core.Models;
using LocalClip.Core.Updates;

namespace LocalClip.App.Views.Settings;

/// <summary>
/// Settings as a full view in the shell (spec 5.4): the section list on the left and one
/// page at a time on the right (max 680 wide). Changes apply instantly through the settings
/// service; there is no Save or Cancel. Pages are created on first visit and kept until
/// Settings closes, so returning to a page is instant.
/// </summary>
public partial class SettingsView : UserControl
{
    public static readonly IReadOnlyList<string> Categories =
        ["Recording", "Games", "Audio", "Sound", "Shortcuts", "Storage", "Sharing", "Features", "General", "About"];

    private readonly SettingsContext _context;
    private readonly Dictionary<string, SettingsPage> _pages = new(StringComparer.Ordinal);
    private bool _visible = true;
    private bool _left;

    public SettingsView(SettingsContext context)
    {
        _context = context ?? throw new ArgumentNullException(nameof(context));
        InitializeComponent();
        // At the minimum window height the section list scrolls; whenever its size changes (first
        // layout, or the window shrinking) keep the open section visible.
        SettingsNavigationScroll.SizeChanged += (_, _) => KeepSectionInView();
        SizeChanged += (_, _) => UpdateResponsiveSettings();
        _context.Service.Changed += OnSettingsChanged;
        PresentReview();
        PresentModules();
        UpdateResponsiveSettings();
        ShowCategory("Recording");
    }

    private void UpdateResponsiveSettings()
    {
        double width = ActualWidth > 0 ? ActualWidth : Width;
        if (!double.IsFinite(width) || width <= 0) return;
        bool compact = width < 840;
        NavColumn.Width = new GridLength(compact ? 176 : 220);
        SettingsContentGrid.Margin = compact ? new Thickness(24, 20, 24, 28) : new Thickness(40, 28, 40, 40);
    }

    public const string ReviewBackupMessage = "Not saved yet. Flick restored your settings from a backup.";
    public const string ReviewRepairMessage = "Not saved yet. Flick reset settings it couldn't use to safe values.";

    /// <summary>
    /// The "Not saved yet" row: shown while the loaded settings still need review. Changes apply
    /// but stay in memory (and automatic replay stays paused) until "Keep these settings" saves them.
    /// </summary>
    private void PresentReview()
    {
        bool pending = _context.Service.IsReviewPending;
        ReviewRow.Visibility = pending ? Visibility.Visible : Visibility.Collapsed;
        TxtReviewMessage.Text = _context.Settings.RecoveredFromBackup ? ReviewBackupMessage : ReviewRepairMessage;
        if (!pending) ShowReviewError("");
    }

    /// <summary>The Sound section shows in the list only while its module is on (the page itself explains how to turn it on).</summary>
    private void PresentModules()
    {
        bool sound = _context.Settings.SoundModuleEnabled;
        NavSound.Visibility = sound || CurrentCategory == "Sound" ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>The Sound module started or stopped: the Sound page re-attaches to it.</summary>
    public void OnSoundModuleChanged()
    {
        if (_left) return;
        PresentModules();
        if (_pages.GetValueOrDefault("Sound") is SoundPage sound) sound.OnModuleChanged();
        if (CurrentPage is FeaturesPage features) features.Reload();
    }

    /// <summary>Gaming mode entered or left: the Features page's status line follows.</summary>
    public void OnGamingModeChanged()
    {
        if (!_left && CurrentPage is FeaturesPage features) features.Reload();
    }

    private void ShowReviewError(string error)
    {
        TxtReviewError.Text = error;
        TxtReviewError.Visibility = error.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    /// <summary>"Keep these settings": the explicit save that replaces the recovered or repaired file.</summary>
    public bool KeepReviewedSettings()
    {
        if (_left) return false;
        bool kept = _context.Service.KeepReviewedSettings(out string error);
        ShowReviewError(kept ? "" : "Flick couldn't save your settings. " + error);
        PresentReview();
        return kept;
    }

    private void KeepReviewedSettings_Click(object sender, RoutedEventArgs e) => KeepReviewedSettings();

    public SettingsContext Context => _context;
    public string CurrentCategory { get; private set; } = "";
    public SettingsPage? CurrentPage => _pages.GetValueOrDefault(CurrentCategory);
    public IReadOnlyDictionary<string, SettingsPage> Pages => _pages;

    /// <summary>Back to clips (the Clips button or Esc).</summary>
    public event Action? CloseRequested;
    public event Func<DownloadedUpdate, CancellationToken, Task<string?>>? InstallUpdateRequested;
    public event Action? UninstallRequested;
    public event Action<bool>? ShortcutEditingChanged;
    public event Action<bool, string, string>? PreviewNotificationRequested;
    /// <summary>The Audio page wants live levels (true) or no longer needs them (false).</summary>
    public event Action<bool>? MetersRequested;
    public event Action? RecordingHealthRequested;
    public event Action? DiagnosticsRequested;

    /// <summary>The page for a section, created on first use.</summary>
    public T Page<T>(string category) where T : SettingsPage => (T)GetOrCreate(category);

    /// <summary>Opens a section by name ("Storage", "Audio", "Shortcuts"…). Unknown names are ignored.</summary>
    public void ShowCategory(string category)
    {
        if (!Categories.Contains(category) || _left) return;
        if (category == CurrentCategory) { CurrentPage?.Reload(); return; }
        CurrentPage?.Hide();
        CurrentCategory = category;
        var page = GetOrCreate(category);
        PageHost.Content = page;
        PresentModules();
        var nav = NavButton(category);
        nav.IsChecked = true;
        nav.BringIntoView(); // The section list scrolls at the minimum window height (see KeepSectionInView).
        SettingsScroll.ScrollToTop();
        if (_visible) page.Show();
    }

    private RadioButton NavButton(string category) => (RadioButton)FindName("Nav" + category);

    private void KeepSectionInView()
    {
        if (CurrentCategory is { } category && NavButton(category) is { IsChecked: true } nav) nav.BringIntoView();
    }

    private void Nav_Checked(object sender, RoutedEventArgs e)
    {
        if (sender is RadioButton { Tag: string category }) ShowCategory(category);
    }

    private SettingsPage GetOrCreate(string category)
    {
        if (_pages.TryGetValue(category, out var existing)) return existing;
        SettingsPage page = category switch
        {
            "Recording" => new RecordingPage(),
            "Games" => new GamesPage(),
            "Audio" => new AudioPage(),
            "Shortcuts" => new ShortcutsPage(),
            "Storage" => new StoragePage(),
            "Sharing" => new SharingPage(),
            "Sound" => new SoundPage(),
            "Features" => new FeaturesPage(),
            "General" => new GeneralPage(),
            "About" => new AboutPage(),
            _ => throw new ArgumentOutOfRangeException(nameof(category))
        };
        switch (page)
        {
            case RecordingPage recording: recording.RecordingHealthRequested += () => RecordingHealthRequested?.Invoke(); break;
            case AudioPage audio: audio.MetersRequested += wanted => MetersRequested?.Invoke(wanted); break;
            case ShortcutsPage shortcuts: shortcuts.ShortcutEditingChanged += editing => ShortcutEditingChanged?.Invoke(editing); break;
            case GeneralPage general:
                general.PreviewNotificationRequested += (sound, tone, path) => PreviewNotificationRequested?.Invoke(sound, tone, path);
                general.InstallUpdateRequested += (download, token) =>
                    InstallUpdateRequested?.Invoke(download, token) ?? Task.FromResult<string?>("Open Settings again to install the update.");
                break;
            case FeaturesPage features: features.SoundPageRequested += () => ShowCategory("Sound"); break;
            case SoundPage sound: sound.FeaturesPageRequested += () => ShowCategory("Features"); break;
            case AboutPage about:
                about.UninstallRequested += () => UninstallRequested?.Invoke();
                about.DiagnosticsRequested += () => DiagnosticsRequested?.Invoke();
                break;
        }
        page.Attach(_context);
        _pages[category] = page;
        return page;
    }

    /// <summary>A change from outside the pages (tray, pill menu, banner, editor): refresh what's on screen.</summary>
    private void OnSettingsChanged(AppSettings settings)
    {
        if (_left) return;
        if (Dispatcher.CheckAccess()) { PresentReview(); PresentModules(); }
        else Dispatcher.BeginInvoke(new Action(() => { if (!_left) { PresentReview(); PresentModules(); } }));
        if (_context.IsPageApplying) return;
        if (Dispatcher.CheckAccess()) CurrentPage?.OnSettingsChangedElsewhere();
        else Dispatcher.BeginInvoke(new Action(() => CurrentPage?.OnSettingsChangedElsewhere()));
    }

    /// <summary>Replay started or stopped: restart notes and meter captions follow.</summary>
    public void OnCaptureStateChanged()
    {
        if (_left) return;
        CurrentPage?.OnCaptureStateChanged();
        if (CurrentPage is GamesPage games) games.RefreshStatus();
    }

    /// <summary>The window hid or came back. Hidden pages stop meters, measurements and key recording.</summary>
    public void SetWindowVisible(bool visible)
    {
        if (_visible == visible || _left) return;
        _visible = visible;
        if (visible) CurrentPage?.Show();
        else CurrentPage?.Hide();
    }

    /// <summary>Live levels from the helper, forwarded only to a visible Audio page.</summary>
    public void SetLevels(float gameDb, float micDb, float systemDb)
    {
        if (CurrentPage is AudioPage { IsShown: true } audio) audio.SetLevels(gameDb, micDb, systemDb);
    }

    /// <summary>Hiding the window never leaves a shortcut chip waiting for the next key.</summary>
    public void CancelShortcutEditingForHide()
    {
        if (_pages.GetValueOrDefault("Shortcuts") is ShortcutsPage shortcuts) shortcuts.StopRecording();
    }

    public void MarkUpdateInstallerStarted()
    {
        if (_pages.GetValueOrDefault("General") is GeneralPage general) general.MarkUpdateInstallerStarted();
    }

    /// <summary>Settings closes: every page stops and releases what it holds (scans, downloads, meters).</summary>
    public void LeavePage()
    {
        if (_left) return;
        _left = true;
        _context.Service.Changed -= OnSettingsChanged;
        foreach (var page in _pages.Values) page.Leave();
    }

    private void Back_Click(object sender, RoutedEventArgs e) => CloseRequested?.Invoke();

    private void Settings_KeyDown(object sender, KeyEventArgs e)
    {
        // Key chips and open drop-downs handle Escape themselves first.
        if (e.Key != Key.Escape || e.Handled || (Keyboard.Modifiers & ~ModifierKeys.Shift) != ModifierKeys.None) return;
        e.Handled = true;
        CloseRequested?.Invoke();
    }
}
