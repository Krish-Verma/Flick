using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using LocalClip.Core.Models;
using System.Windows.Input;
using System.Windows.Interop;

namespace LocalClip.App.Hotkeys;

public enum HotkeyFailureKind { InUse, Invalid, Duplicate }

/// <summary>One shortcut Flick could not register, for the banner and the Shortcuts page.</summary>
public sealed record HotkeyRegistrationFailure(string Action, string Chord, HotkeyFailureKind Kind, string Message, int ErrorCode = 0);

public class HotkeyManager : IDisposable
{
    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnregisterHotKey(IntPtr hWnd, int id);

    private bool _isShortcutEditing;
    private bool _disposed;

    public bool IsShortcutEditing
    {
        get => _isShortcutEditing;
        set
        {
            if (_disposed || value == _isShortcutEditing) return;
            _isShortcutEditing = value;
            if (value)
            {
                // Dropping WM_HOTKEY is insufficient: Windows still consumes
                // the registered chord before the shortcut field can see it.
                ClearRegistrations(clearConfiguration: false);
                ClearExtraRegistrations();
                return;
            }

            if (!RestoreConfiguredHotkeys())
                ShortcutRestoreFailed?.Invoke("Some shortcuts are unavailable. Choose another shortcut in Settings.");
        }
    }

    private const int WM_HOTKEY = 0x0312;

    private const uint MOD_ALT = 0x0001;
    private const uint MOD_CONTROL = 0x0002;
    private const uint MOD_SHIFT = 0x0004;
    private const uint MOD_WIN = 0x0008;
    private const uint MOD_NOREPEAT = 0x4000;

    private IntPtr _hwnd;
    private HwndSource? _source;
    private int _currentId = 1000;

    public event Action? OnCaptureToggleHotkeyPressed;
    public event Action? OnSaveReplayHotkeyPressed;
    public event Action<string>? ShortcutRestoreFailed;
    /// <summary>An extra save-length shortcut: save the whole buffer, then trim to the last N seconds.</summary>
    public event Action<int>? OnSaveLengthHotkeyPressed;
    public event Action? OnMarkMomentHotkeyPressed;
    public event Action? OnRewindHotkeyPressed;
    /// <summary>Sound module shortcuts; registered only while the module is on.</summary>
    public event Action? OnMicMuteHotkeyPressed;
    public event Action? OnSwitchOutputHotkeyPressed;

    public const string ToggleAction = "Start/stop replay";
    public const string SaveAction = "Save clip";
    public const string MarkMomentAction = "Mark moment";
    public const string RewindAction = "Rewind";
    public const string MicMuteAction = "Mute microphone";
    public const string SwitchOutputAction = "Switch output device";
    public static string SaveLengthAction(int seconds) => $"Save last {seconds} s";

    private sealed class ExtraHotkey
    {
        public required string Action { get; init; }
        public required string Chord { get; init; }
        public required System.Action Handler { get; init; }
        public int Id { get; set; }
        public HotkeyRegistrationFailure? Failure { get; set; }
    }

    private readonly List<ExtraHotkey> _extras = new();
    private IReadOnlyList<HotkeyRegistrationFailure> _lastFailures = Array.Empty<HotkeyRegistrationFailure>();

    private int _toggleId = 0;
    private int _saveId = 0;
    private string? _toggleHotkey;
    private string? _saveHotkey;

    public void Initialize(IntPtr hwnd)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _hwnd = hwnd;
        _source = HwndSource.FromHwnd(hwnd);
        _source?.AddHook(HwndHook);
    }

    public bool RegisterToggleHotkey(string hotkeyStr, out string errorMessage)
        => Register(ref _toggleId, ref _toggleHotkey, hotkeyStr, out errorMessage);

    public bool RegisterSaveHotkey(string hotkeyStr, out string errorMessage)
        => Register(ref _saveId, ref _saveHotkey, hotkeyStr, out errorMessage);

    private bool Register(ref int currentId, ref string? previous, string requested, out string errorMessage)
        => Register(ref currentId, ref previous, requested, out errorMessage, out _);

    private bool Register(ref int currentId, ref string? previous, string requested, out string errorMessage, out int errorCode)
    {
        errorMessage = "";
        errorCode = 0;
        if (!CanChangeRegistrations(out errorMessage)) return false;
        if (!ParseHotkey(requested, out uint modifiers, out uint vk))
        {
            errorMessage = $"Invalid hotkey: {requested}";
            return false;
        }
        if (currentId != 0 && previous != null && AreEquivalentHotkeys(previous, requested))
            return true;

        // Register replacement before removing the prior working shortcut.
        int candidate = ++_currentId;
        if (!RegisterHotKey(_hwnd, candidate, modifiers | MOD_NOREPEAT, vk))
        {
            errorCode = Marshal.GetLastWin32Error();
            errorMessage = $"Unable to register '{requested}' (Windows error {errorCode}).";
            if (currentId != 0) errorMessage += " The previous shortcut remains active.";
            return false;
        }
        if (currentId != 0) UnregisterHotKey(_hwnd, currentId);
        currentId = candidate;
        previous = requested;
        return true;
    }

    // Configuration survives editing and a failed restore. These properties
    // describe actual native registrations, so callers can report lost keys.
    public string? RegisteredToggleHotkey => _toggleId != 0 ? _toggleHotkey : null;
    public string? RegisteredSaveHotkey => _saveId != 0 ? _saveHotkey : null;
    /// <summary>Structured per-chord registration failures from the most recent <see cref="TryConfigure"/> call.</summary>
    public IReadOnlyList<HotkeyRegistrationFailure> LastFailures => _lastFailures;

    public bool TryConfigure(string toggle, string save, out string error)
    {
        error = "";
        _lastFailures = Array.Empty<HotkeyRegistrationFailure>();
        if (!CanChangeRegistrations(out error)) return false;
        bool toggleValid = IsValidHotkey(toggle);
        bool saveValid = IsValidHotkey(save);
        bool duplicate = toggleValid && saveValid && AreEquivalentHotkeys(toggle, save);
        if (!toggleValid || !saveValid || duplicate)
        {
            var invalidFailures = new List<HotkeyRegistrationFailure>();
            if (!toggleValid)
                invalidFailures.Add(new(ToggleAction, toggle, HotkeyFailureKind.Invalid, $"{toggle} can't be used as a shortcut."));
            if (!saveValid)
                invalidFailures.Add(new(SaveAction, save, HotkeyFailureKind.Invalid, $"{save} can't be used as a shortcut."));
            if (duplicate)
                invalidFailures.Add(new(SaveAction, save, HotkeyFailureKind.Duplicate, $"{save} is already used by another Flick shortcut."));
            _lastFailures = invalidFailures.AsReadOnly();
            error = "Use two distinct, valid hotkeys.";
            return false;
        }
        if (_toggleId != 0 && _saveId != 0 && _toggleHotkey != null && _saveHotkey != null &&
            AreEquivalentHotkeys(toggle, _toggleHotkey) &&
            AreEquivalentHotkeys(save, _saveHotkey))
            return true;

        int prevToggleId = _toggleId, prevSaveId = _saveId;
        string? oldToggle = _toggleHotkey, oldSave = _saveHotkey;
        bool hadFullPrevious = prevToggleId != 0 && prevSaveId != 0 && oldToggle != null && oldSave != null;
        bool isSwap = (prevSaveId != 0 && oldSave != null && AreEquivalentHotkeys(toggle, oldSave)) ||
                      (prevToggleId != 0 && oldToggle != null && AreEquivalentHotkeys(save, oldToggle));
        if (isSwap) ClearRegistrations(clearConfiguration: false);

        // Register Toggle and Save independently so a conflict on one chord
        // (e.g. Ctrl+Shift+F9 held by an overlay) never wipes out the other.
        bool toggleOk = Register(ref _toggleId, ref _toggleHotkey, toggle, out var toggleError, out int toggleErrorCode);
        bool saveOk = Register(ref _saveId, ref _saveHotkey, save, out var saveError, out int saveErrorCode);
        if (toggleOk && saveOk) return true;

        var failures = new List<HotkeyRegistrationFailure>();
        if (!toggleOk)
            failures.Add(new(ToggleAction, toggle, HotkeyFailureKind.InUse, $"{toggle} is used by another app.", toggleErrorCode));
        if (!saveOk)
            failures.Add(new(SaveAction, save, HotkeyFailureKind.InUse, $"{save} is used by another app.", saveErrorCode));
        _lastFailures = failures.AsReadOnly();

        error = !toggleOk && !saveOk
            ? $"{toggleError} {saveError}"
            : !toggleOk ? toggleError : saveError;

        if (hadFullPrevious)
        {
            // When updating an already-working pair, unregister any newly acquired
            // conflicting chord first (e.g. failed partial swap (A, B) -> (C, A) where
            // A moved to Save) so restoring oldToggle / oldSave cannot collide with it.
            if (_toggleId != 0 && _toggleHotkey != null && !AreEquivalentHotkeys(_toggleHotkey, oldToggle!) &&
                AreEquivalentHotkeys(_toggleHotkey, oldSave!))
            {
                UnregisterHotKey(_hwnd, _toggleId);
                _toggleId = 0;
            }
            if (_saveId != 0 && _saveHotkey != null && !AreEquivalentHotkeys(_saveHotkey, oldSave!) &&
                AreEquivalentHotkeys(_saveHotkey, oldToggle!))
            {
                UnregisterHotKey(_hwnd, _saveId);
                _saveId = 0;
            }

            bool restoredToggle = (_toggleId != 0 && _toggleHotkey != null && AreEquivalentHotkeys(_toggleHotkey, oldToggle!))
                || RegisterToggleHotkey(oldToggle!, out _);
            if (!restoredToggle && _toggleId != 0)
            {
                // Never keep a rejected replacement chord active or misreported under oldToggle.
                UnregisterHotKey(_hwnd, _toggleId);
                _toggleId = 0;
            }
            if (!restoredToggle) _toggleHotkey = oldToggle;

            bool restoredSave = (_saveId != 0 && _saveHotkey != null && AreEquivalentHotkeys(_saveHotkey, oldSave!))
                || RegisterSaveHotkey(oldSave!, out _);
            if (!restoredSave && _saveId != 0)
            {
                UnregisterHotKey(_hwnd, _saveId);
                _saveId = 0;
            }
            if (!restoredSave) _saveHotkey = oldSave;

            if (!restoredToggle || !restoredSave) error += " Previous shortcuts could not all be restored.";
        }
        else
        {
            // Startup or recovering from a prior conflict: keep whichever shortcut
            // succeeded active and record the requested chord for the failed one.
            if (!toggleOk && _toggleId == 0) _toggleHotkey = toggle;
            if (!saveOk && _saveId == 0) _saveHotkey = save;
        }
        return false;
    }

    private bool CanChangeRegistrations(out string error)
    {
        error = _disposed ? "Flick is closing." :
            _isShortcutEditing ? "Finish editing the shortcut first." : "";
        return error.Length == 0;
    }

    private bool RestoreConfiguredHotkeys()
    {
        string? toggle = _toggleHotkey, save = _saveHotkey;
        bool toggleRestored = toggle == null || RegisterToggleHotkey(toggle, out _);
        // Restore the other key even when one was claimed by another app.
        bool saveRestored = save == null || RegisterSaveHotkey(save, out _);
        bool extrasRestored = RegisterExtras();
        return toggleRestored && saveRestored && extrasRestored;
    }

    private void ClearRegistrations(bool clearConfiguration = true)
    {
        if (_toggleId != 0) UnregisterHotKey(_hwnd, _toggleId);
        if (_saveId != 0) UnregisterHotKey(_hwnd, _saveId);
        _toggleId = _saveId = 0;
        if (clearConfiguration) _toggleHotkey = _saveHotkey = null;
    }

    /// <summary>
    /// Registers the optional shortcuts: up to two save-length chords, Mark moment and
    /// Rewind. Each registers independently, so one chord taken by another app never
    /// blocks the others. Empty chords are skipped. Returns the per-chord failures.
    /// </summary>
    public IReadOnlyList<HotkeyRegistrationFailure> ConfigureExtras(
        IReadOnlyList<SaveLengthHotkey>? saveLengths, string? markMoment, string? rewind,
        string? micMute = null, string? switchOutput = null)
    {
        if (_disposed) return Array.Empty<HotkeyRegistrationFailure>();
        ClearExtraRegistrations();
        _extras.Clear();
        foreach (var hotkey in (saveLengths ?? Array.Empty<SaveLengthHotkey>()).Take(AppSettings.MaxExtraSaveHotkeys))
        {
            if (hotkey == null || string.IsNullOrWhiteSpace(hotkey.Chord)) continue;
            int seconds = hotkey.Seconds;
            _extras.Add(new ExtraHotkey { Action = SaveLengthAction(seconds), Chord = hotkey.Chord.Trim(),
                Handler = () => OnSaveLengthHotkeyPressed?.Invoke(seconds) });
        }
        if (!string.IsNullOrWhiteSpace(markMoment))
            _extras.Add(new ExtraHotkey { Action = MarkMomentAction, Chord = markMoment.Trim(),
                Handler = () => OnMarkMomentHotkeyPressed?.Invoke() });
        if (!string.IsNullOrWhiteSpace(rewind))
            _extras.Add(new ExtraHotkey { Action = RewindAction, Chord = rewind.Trim(),
                Handler = () => OnRewindHotkeyPressed?.Invoke() });
        if (!string.IsNullOrWhiteSpace(micMute))
            _extras.Add(new ExtraHotkey { Action = MicMuteAction, Chord = micMute.Trim(),
                Handler = () => OnMicMuteHotkeyPressed?.Invoke() });
        if (!string.IsNullOrWhiteSpace(switchOutput))
            _extras.Add(new ExtraHotkey { Action = SwitchOutputAction, Chord = switchOutput.Trim(),
                Handler = () => OnSwitchOutputHotkeyPressed?.Invoke() });
        if (!_isShortcutEditing) RegisterExtras();
        return ExtraFailures;
    }

    public IReadOnlyList<HotkeyRegistrationFailure> ExtraFailures =>
        _extras.Where(extra => extra.Failure != null).Select(extra => extra.Failure!).ToArray();

    /// <summary>The optional shortcuts that are currently registered with Windows.</summary>
    public IReadOnlyList<string> RegisteredExtraHotkeys =>
        _extras.Where(extra => extra.Id != 0).Select(extra => extra.Chord).ToArray();

    private bool RegisterExtras()
    {
        if (_disposed || _isShortcutEditing) return true;
        bool allRegistered = true;
        for (int i = 0; i < _extras.Count; i++)
        {
            var extra = _extras[i];
            if (extra.Id != 0) continue;
            extra.Failure = null;
            if (!ParseHotkey(extra.Chord, out uint modifiers, out uint vk))
            {
                extra.Failure = new(extra.Action, extra.Chord, HotkeyFailureKind.Invalid, $"{extra.Chord} can't be used as a shortcut.");
                allRegistered = false;
                continue;
            }
            bool duplicate = (_toggleHotkey != null && AreEquivalentHotkeys(extra.Chord, _toggleHotkey)) ||
                (_saveHotkey != null && AreEquivalentHotkeys(extra.Chord, _saveHotkey)) ||
                _extras.Take(i).Any(earlier => AreEquivalentHotkeys(earlier.Chord, extra.Chord));
            if (duplicate)
            {
                extra.Failure = new(extra.Action, extra.Chord, HotkeyFailureKind.Duplicate,
                    $"{extra.Chord} is already used by another Flick shortcut.");
                allRegistered = false;
                continue;
            }
            int candidate = ++_currentId;
            if (!RegisterHotKey(_hwnd, candidate, modifiers | MOD_NOREPEAT, vk))
            {
                extra.Failure = new(extra.Action, extra.Chord, HotkeyFailureKind.InUse,
                    $"{extra.Chord} is used by another app.", Marshal.GetLastWin32Error());
                allRegistered = false;
                continue;
            }
            extra.Id = candidate;
        }
        return allRegistered;
    }

    private void ClearExtraRegistrations()
    {
        foreach (var extra in _extras)
        {
            if (extra.Id != 0) UnregisterHotKey(_hwnd, extra.Id);
            extra.Id = 0;
        }
    }

    public static bool AreEquivalentHotkeys(string left, string right) =>
        ParseHotkey(left, out var leftMods, out var leftKey) &&
        ParseHotkey(right, out var rightMods, out var rightKey) &&
        leftMods == rightMods && leftKey == rightKey;

    public static bool IsValidHotkey(string hotkey) => ParseHotkey(hotkey, out _, out _);

    private static bool ParseHotkey(string str, out uint modifiers, out uint vk)
    {
        modifiers = 0;
        vk = 0;
        if (string.IsNullOrWhiteSpace(str)) return false;

        string[] tokens = str.Split('+', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        Key key = Key.None;

        foreach (string token in tokens)
        {
            if (token.Equals("Ctrl", StringComparison.OrdinalIgnoreCase) || token.Equals("Control", StringComparison.OrdinalIgnoreCase))
            {
                modifiers |= MOD_CONTROL;
            }
            else if (token.Equals("Shift", StringComparison.OrdinalIgnoreCase))
            {
                modifiers |= MOD_SHIFT;
            }
            else if (token.Equals("Alt", StringComparison.OrdinalIgnoreCase))
            {
                modifiers |= MOD_ALT;
            }
            else if (token.Equals("Win", StringComparison.OrdinalIgnoreCase) || token.Equals("Windows", StringComparison.OrdinalIgnoreCase))
            {
                modifiers |= MOD_WIN;
            }
            else
            {
                if (Enum.TryParse<Key>(token, true, out var parsedKey) &&
                    Enum.IsDefined(typeof(Key), parsedKey) && key == Key.None)
                    key = parsedKey;
                else return false;
            }
        }

        if (key == Key.None) return false;
        vk = (uint)KeyInterop.VirtualKeyFromKey(key);
        return LocalClip.Core.Rules.ShortcutChordRules.IsAllowed(modifiers, vk);
    }

    private IntPtr HwndHook(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WM_HOTKEY)
        {
            if (IsShortcutEditing || LocalClip.App.Services.FlickDialog.BlocksHotkeys) { handled = true; return IntPtr.Zero; }
            int id = wParam.ToInt32();
            if (id == _toggleId)
            {
                OnCaptureToggleHotkeyPressed?.Invoke();
                handled = true;
            }
            else if (id == _saveId)
            {
                OnSaveReplayHotkeyPressed?.Invoke();
                handled = true;
            }
            else if (_extras.FirstOrDefault(extra => extra.Id == id) is { } extra)
            {
                extra.Handler();
                handled = true;
            }
        }
        return IntPtr.Zero;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _isShortcutEditing = false;
        ClearRegistrations();
        ClearExtraRegistrations();
        _extras.Clear();
        _lastFailures = Array.Empty<HotkeyRegistrationFailure>();
        _source?.RemoveHook(HwndHook);
        _source = null;
        _hwnd = IntPtr.Zero;
        GC.SuppressFinalize(this);
    }
}
