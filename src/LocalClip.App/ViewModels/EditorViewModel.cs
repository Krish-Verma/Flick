using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.CompilerServices;
using System.Windows.Threading;
using LocalClip.App.Services;
using LocalClip.Core.Ipc;
using LocalClip.Core.Models;
using LocalClip.Core.Rules;

namespace LocalClip.App.ViewModels;

/// <summary>An open Rewind snapshot: the capture host's temp file and the transient clip the editor plays.</summary>
public sealed record RewindSession(ReplaySavedInfo Info, ClipMetadata Clip, string TargetName)
{
    public string Path => Info.FilePath;
    public double Seconds => Clip.DurationSeconds;
}

/// <summary>A preview speed segment (0.5×, 1×, 2×).</summary>
public sealed record SpeedChoice(double Value, string Label);

/// <summary>
/// Editor state that is not the clip itself (spec 8 "EditorViewModel: player, trim, audio, share,
/// rewind"). The clip, trim, audio mix and share export stay on <see cref="MainViewModel"/> (main's
/// tested model); this adds Rewind mode, preview speed, looping, Export &amp; copy, the drag tile's
/// text, "Save frame as PNG" and the editor snackbar. The view binds to it, and to
/// <see cref="Main"/> for the clip.
/// </summary>
public sealed class EditorViewModel : INotifyPropertyChanged, IDisposable
{
    public static readonly TimeSpan SnackbarDuration = TimeSpan.FromSeconds(6);
    public const string CopiedMessage = "Copied, paste in Discord";
    public const string FrameSavedMessage = "Frame saved";

    private readonly MainViewModel _main;
    private readonly DispatcherTimer _snackbarTimer;
    private RewindSession? _rewind;
    private bool _keepingRewind;
    private bool _savingFrame;
    private CancellationTokenSource? _frameCancellation;
    private double _previewSpeed = EditorPlayback.DefaultSpeed;
    private bool _loopPlayback = true;
    private string _snackbarText = "", _snackbarAction = "";
    private Action? _snackbarCallback;
    private bool _windowVisible = true;
    private bool _disposed;

    public event PropertyChangedEventHandler? PropertyChanged;

    public EditorViewModel(MainViewModel main, Dispatcher dispatcher)
    {
        _main = main ?? throw new ArgumentNullException(nameof(main));
        _snackbarTimer = new DispatcherTimer(DispatcherPriority.Normal, dispatcher) { Interval = SnackbarDuration };
        _snackbarTimer.Tick += (_, _) => DismissSnackbar();
        SpeedChoices = EditorPlayback.PreviewSpeeds.Select(speed => new SpeedChoice(speed, EditorPlayback.SpeedLabel(speed))).ToArray();
        _selectedSpeed = SpeedChoices.First(choice => choice.Value == EditorPlayback.DefaultSpeed);
        _main.PropertyChanged += OnMainChanged;
        _main.SettingsService.Changed += OnSettingsChanged;
    }

    public MainViewModel Main => _main;

    // ---- Mode ----

    /// <summary>The open Rewind snapshot, or null for a library clip.</summary>
    public RewindSession? Rewind => _rewind;
    public bool IsRewind => _rewind != null;
    public bool IsClipMode => _rewind == null;
    /// <summary>"Rewind · last 2:00".</summary>
    public string RewindTitle => _rewind == null ? "" : RewindRules.Header(_rewind.Seconds);
    public string RewindLength => _rewind == null ? "" : ClipDisplay.Duration(_rewind.Seconds);
    public bool IsKeepingRewind { get => _keepingRewind; private set { if (Set(ref _keepingRewind, value)) Raise(nameof(CanDecideRewind)); } }
    public bool CanDecideRewind => _rewind != null && !_keepingRewind;
    /// <summary>The clip on screen: the Rewind snapshot in Rewind mode, otherwise the selected clip.</summary>
    public ClipMetadata? Clip => _rewind?.Clip ?? _main.SelectedClip;

    public void EnterRewind(RewindSession session)
    {
        ArgumentNullException.ThrowIfNull(session);
        DismissSnackbar();
        _rewind = session;
        RaiseMode();
    }

    /// <summary>Leaves Rewind mode and returns the session; the caller decides what happens to the file (R2: discard with Undo).</summary>
    public RewindSession? LeaveRewind()
    {
        var session = _rewind;
        if (session == null) return null;
        _rewind = null;
        RaiseMode();
        return session;
    }

    /// <summary>
    /// Keep selection: stream-copies the selection into Originals and registers it. On success the
    /// editor is back in clip mode on the new clip. The view releases the player first.
    /// </summary>
    public async Task<ClipMetadata?> KeepRewindAsync(double start, double end)
    {
        if (_rewind is not { } session || _keepingRewind) return null;
        IsKeepingRewind = true;
        try
        {
            var clip = await _main.KeepRewindSelectionAsync(session.Info, session.TargetName, session.Seconds, start, end,
                audioMix: session.Clip.AudioTracks);
            if (ReferenceEquals(_rewind, session))
            {
                _rewind = null;
                RaiseMode();
            }
            ShowSnackbar("Clip saved");
            return clip;
        }
        catch (Exception error)
        {
            FlickLog.Write("Rewind", "Keep selection failed: " + FlickLog.Describe(error));
            ShowSnackbar("Couldn't keep the selection. " + FirstLine(error.Message));
            return null;
        }
        finally { IsKeepingRewind = false; }
    }

    private void RaiseMode()
    {
        foreach (string name in new[] { nameof(Rewind), nameof(IsRewind), nameof(IsClipMode), nameof(RewindTitle),
                     nameof(RewindLength), nameof(CanDecideRewind), nameof(Clip) })
            Raise(name);
    }

    // ---- Playback ----

    public IReadOnlyList<SpeedChoice> SpeedChoices { get; }
    private SpeedChoice _selectedSpeed;
    /// <summary>The segmented control's item; preview only, never the export.</summary>
    public SpeedChoice SelectedSpeed
    {
        get => _selectedSpeed;
        set
        {
            if (value == null || !Set(ref _selectedSpeed, value)) return;
            PreviewSpeed = value.Value;
        }
    }
    public double PreviewSpeed
    {
        get => _previewSpeed;
        set
        {
            double speed = EditorPlayback.NormalizeSpeed(value);
            if (!Set(ref _previewSpeed, speed)) return;
            var match = SpeedChoices.First(choice => choice.Value == speed);
            if (!ReferenceEquals(match, _selectedSpeed)) { _selectedSpeed = match; Raise(nameof(SelectedSpeed)); }
        }
    }
    /// <summary>Playback loops inside the trim range (on by default).</summary>
    public bool LoopPlayback { get => _loopPlayback; set => Set(ref _loopPlayback, value); }

    // ---- Share ----

    private bool CopyAfterExport => _main.Settings.CopyAfterExport;
    /// <summary>"Export &amp; copy" when Settings → Sharing copies after export, otherwise "Export MP4".</summary>
    public string ExportButtonLabel => CopyAfterExport ? "Export & copy" : "Export MP4";
    /// <summary>True when the primary button only needs to copy the ready file.</summary>
    public bool PrimaryCopiesReadyFile => CopyAfterExport && _main.ShareCanCopy;

    private bool ExportingThisClip => _main.IsExporting &&
        (_main.ExportingClipId == null || _main.ExportingClipId == _main.SelectedClip?.Id);
    public bool DragTileReady => _main.ShareCanCopy;
    public bool DragTileBusy => ExportingThisClip;
    /// <summary>"Exporting… 62%", "Drag to Discord · 18.4 MB", or main's share state.</summary>
    public string DragTileTitle => DragTileText.Title(ExportingThisClip, _main.ExportProgress, _main.ShareCanCopy,
        _main.SelectedClip?.ExportedFileSizeBytes ?? 0, _main.ShareTileStateText);
    /// <summary>The file name once ready, the export stage while exporting, otherwise the next step.</summary>
    public string DragTileDetail => _main.ShareCanCopy && _main.ReadyExportFilePath.Length > 0
        ? Path.GetFileName(_main.ReadyExportFilePath)
        : ExportingThisClip ? _main.ShareTileStateText : _main.ShareTileHint;
    public double DragTileProgress => ExportingThisClip ? Math.Clamp(_main.ExportProgress / 100d, 0, 1) : 0;

    /// <summary>
    /// The primary action (button and Enter). With "Copy after export" on, a ready file is copied
    /// at once; otherwise the clip is exported and, when the setting is on, copied afterwards.
    /// </summary>
    public async Task ExportAndCopyAsync()
    {
        if (IsRewind) return;
        if (PrimaryCopiesReadyFile) { CopyReadyFile(); return; }
        await ExportThenMaybeCopyAsync(CopyAfterExport);
    }

    /// <summary>Ctrl+C: copy the ready file, exporting it first when needed.</summary>
    public async Task CopyForDiscordAsync()
    {
        if (IsRewind) return;
        if (_main.ShareCanCopy) { CopyReadyFile(); return; }
        await ExportThenMaybeCopyAsync(copy: true);
    }

    private async Task ExportThenMaybeCopyAsync(bool copy)
    {
        if (!_main.CanStartExport || _main.SelectedClip is not { } clip) return;
        await _main.ExportForDiscordAsync();
        if (copy && ReferenceEquals(_main.SelectedClip, clip) && _main.ShareCanCopy) CopyReadyFile();
    }

    private void CopyReadyFile()
    {
        _main.CopyExportedFileToClipboard();
        if (_main.ExportStatusMessage.StartsWith("File copied", StringComparison.Ordinal))
            ShowSnackbar(CopiedMessage);
    }

    // ---- Save frame as PNG ----

    public bool IsSavingFrame { get => _savingFrame; private set => Set(ref _savingFrame, value); }

    /// <summary>
    /// FFmpeg writes the frame at <paramref name="seconds"/> to the exports folder as
    /// {title}-frame-{mm-ss.fff}.png, then the snackbar offers "Show in folder".
    /// </summary>
    public async Task<string?> SaveFrameAsync(double seconds)
    {
        var clip = Clip;
        if (clip?.IsAvailableForUi != true || _savingFrame) return null;
        string folder = _main.Settings.ExportsFolder;
        string source = clip.OriginalFilePath;
        string title = IsRewind ? "Rewind" : clip.DisplayTitle;
        var exporter = _main.Exporter;
        var cancellation = new CancellationTokenSource();
        _frameCancellation = cancellation;
        var token = cancellation.Token;
        IsSavingFrame = true;
        try
        {
            string? saved = await Task.Run(async () =>
            {
                Directory.CreateDirectory(folder);
                string target = FrameGrab.UniquePath(folder, FrameGrab.FileName(title, seconds), File.Exists);
                return await exporter.SaveFrameAsync(source, seconds, target, token) ? target : null;
            }, token);
            if (saved == null) { ShowSnackbar("Couldn't save the frame. Try another moment."); return null; }
            ShowSnackbar(FrameSavedMessage, "Show in folder", () => ShowInFolder(saved));
            return saved;
        }
        catch (OperationCanceledException) { return null; } // Hidden or quitting: nothing to say.
        catch (Exception error)
        {
            FlickLog.Write("Editor", "Save frame failed: " + FlickLog.Describe(error));
            ShowSnackbar("Couldn't save the frame. " + FirstLine(error.Message));
            return null;
        }
        finally
        {
            Interlocked.CompareExchange(ref _frameCancellation, null, cancellation);
            cancellation.Dispose();
            IsSavingFrame = false;
        }
    }

    /// <summary>Cancels a frame grab in progress (window hidden, quitting).</summary>
    public void CancelFrameGrab()
    {
        var pending = Interlocked.Exchange(ref _frameCancellation, null);
        if (pending == null) return;
        try { pending.Cancel(); } catch (ObjectDisposedException) { }
    }

    /// <summary>Opens Explorer with the file selected.</summary>
    public static void ShowInFolder(string path)
    {
        try
        {
            if (File.Exists(path))
                Process.Start(new ProcessStartInfo("explorer.exe") { UseShellExecute = false, ArgumentList = { "/select,", path } });
            else if (Path.GetDirectoryName(path) is { Length: > 0 } folder && Directory.Exists(folder))
                Process.Start(new ProcessStartInfo(folder) { UseShellExecute = true });
        }
        catch (Exception error) { FlickLog.Write("Editor", "Couldn't open the folder: " + error.Message); }
    }

    // ---- Snackbar (spec 6.1: its timer runs only while the window is visible) ----

    public string SnackbarText { get => _snackbarText; private set => Set(ref _snackbarText, value); }
    public string SnackbarAction { get => _snackbarAction; private set { if (Set(ref _snackbarAction, value)) Raise(nameof(HasSnackbarAction)); } }
    public bool HasSnackbarAction => _snackbarAction.Length > 0;
    public bool IsSnackbarVisible => _snackbarText.Length > 0;

    public void ShowSnackbar(string text, string action = "", Action? callback = null)
    {
        if (_disposed) return;
        _snackbarTimer.Stop();
        _snackbarCallback = callback;
        SnackbarAction = callback == null ? "" : action;
        SnackbarText = text ?? "";
        Raise(nameof(IsSnackbarVisible));
        if (_windowVisible && IsSnackbarVisible) _snackbarTimer.Start();
    }

    public void InvokeSnackbarAction()
    {
        var callback = _snackbarCallback;
        DismissSnackbar();
        callback?.Invoke();
    }

    public void DismissSnackbar()
    {
        _snackbarTimer.Stop();
        _snackbarCallback = null;
        SnackbarText = "";
        SnackbarAction = "";
        Raise(nameof(IsSnackbarVisible));
    }

    public void OnWindowHidden()
    {
        _windowVisible = false;
        CancelFrameGrab();
        DismissSnackbar();
    }

    public void OnWindowShown() => _windowVisible = true;

    // ---- Notifications ----

    private void OnMainChanged(object? sender, PropertyChangedEventArgs args)
    {
        switch (args.PropertyName)
        {
            case nameof(MainViewModel.SelectedClip):
                if (_rewind == null) Raise(nameof(Clip));
                RaiseShare();
                break;
            case nameof(MainViewModel.IsExporting) or nameof(MainViewModel.ExportProgress) or nameof(MainViewModel.ShareCanCopy)
                or nameof(MainViewModel.ShareTileStateText) or nameof(MainViewModel.ShareTileHint) or nameof(MainViewModel.IsExportReady)
                or nameof(MainViewModel.ReadyExportFilePath) or nameof(MainViewModel.ExportingClipId):
                RaiseShare();
                break;
        }
    }

    private void OnSettingsChanged(AppSettings settings)
    {
        Raise(nameof(ExportButtonLabel));
        Raise(nameof(PrimaryCopiesReadyFile));
    }

    private void RaiseShare()
    {
        foreach (string name in new[] { nameof(DragTileReady), nameof(DragTileBusy), nameof(DragTileTitle), nameof(DragTileDetail),
                     nameof(DragTileProgress), nameof(PrimaryCopiesReadyFile) })
            Raise(name);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        CancelFrameGrab();
        _snackbarTimer.Stop();
        _main.PropertyChanged -= OnMainChanged;
        _main.SettingsService.Changed -= OnSettingsChanged;
    }

    private static string FirstLine(string text)
    {
        string line = (text ?? "").Split('\n')[0].Trim();
        return line.Length > 96 ? line[..96].TrimEnd() + "…" : line;
    }

    private void Raise([CallerMemberName] string? name = null)
    {
        var handler = PropertyChanged;
        if (handler == null) return;
        var dispatcher = _snackbarTimer.Dispatcher;
        if (dispatcher.CheckAccess()) handler(this, new PropertyChangedEventArgs(name));
        else if (!dispatcher.HasShutdownStarted)
            dispatcher.BeginInvoke(new Action(() => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name))));
    }

    private bool Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value;
        Raise(name);
        return true;
    }
}
