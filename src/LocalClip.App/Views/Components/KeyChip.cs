using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using LocalClip.Core.Rules;

namespace LocalClip.App.Views.Components;

/// <summary>
/// A shortcut shown as key caps (spec 5.4 Shortcuts). Clicking it records the next chord:
/// Ctrl, Alt, Shift or Win with a key. Escape cancels, Tab leaves, and Delete or Backspace
/// clears an optional shortcut. The chip only proposes the chord through
/// <see cref="ChordRecorded"/>; the page validates and applies it (instant apply).
/// The template lives in Flick.Controls.xaml (implicit style).
/// </summary>
public class KeyChip : Button
{
    public static readonly DependencyProperty ChordProperty = DependencyProperty.Register(
        nameof(Chord), typeof(string), typeof(KeyChip), new PropertyMetadata("", OnChordChanged));
    public static readonly DependencyProperty IsRecordingProperty = DependencyProperty.Register(
        nameof(IsRecording), typeof(bool), typeof(KeyChip), new PropertyMetadata(false));
    public static readonly DependencyProperty HasErrorProperty = DependencyProperty.Register(
        nameof(HasError), typeof(bool), typeof(KeyChip), new PropertyMetadata(false));
    public static readonly DependencyProperty AllowClearProperty = DependencyProperty.Register(
        nameof(AllowClear), typeof(bool), typeof(KeyChip), new PropertyMetadata(false));
    public static readonly DependencyProperty EmptyTextProperty = DependencyProperty.Register(
        nameof(EmptyText), typeof(string), typeof(KeyChip), new PropertyMetadata("Add shortcut"));

    private static readonly DependencyPropertyKey KeysKey = DependencyProperty.RegisterReadOnly(
        nameof(Keys), typeof(IReadOnlyList<string>), typeof(KeyChip), new PropertyMetadata(Array.Empty<string>()));
    public static readonly DependencyProperty KeysProperty = KeysKey.DependencyProperty;
    private static readonly DependencyPropertyKey IsEmptyKey = DependencyProperty.RegisterReadOnly(
        nameof(IsEmpty), typeof(bool), typeof(KeyChip), new PropertyMetadata(true));
    public static readonly DependencyProperty IsEmptyProperty = IsEmptyKey.DependencyProperty;

    public const string RecordingText = "Press a shortcut…";

    /// <summary>The chord, e.g. "Ctrl+Shift+F8". Empty shows <see cref="EmptyText"/>.</summary>
    public string Chord { get => (string)GetValue(ChordProperty); set => SetValue(ChordProperty, value); }
    public bool IsRecording { get => (bool)GetValue(IsRecordingProperty); private set => SetValue(IsRecordingProperty, value); }
    /// <summary>Draws a Danger edge while the row shows an inline error.</summary>
    public bool HasError { get => (bool)GetValue(HasErrorProperty); set => SetValue(HasErrorProperty, value); }
    /// <summary>Delete or Backspace while recording clears the shortcut (optional slots only).</summary>
    public bool AllowClear { get => (bool)GetValue(AllowClearProperty); set => SetValue(AllowClearProperty, value); }
    public string EmptyText { get => (string)GetValue(EmptyTextProperty); set => SetValue(EmptyTextProperty, value); }
    public IReadOnlyList<string> Keys => (IReadOnlyList<string>)GetValue(KeysProperty);
    public bool IsEmpty => (bool)GetValue(IsEmptyProperty);

    /// <summary>A chord was pressed (or "" to clear). The page validates and applies it.</summary>
    public event Action<KeyChip, string>? ChordRecorded;
    /// <summary>Recording started (true) or ended (false). The shell pauses global shortcuts meanwhile.</summary>
    public event Action<KeyChip, bool>? RecordingChanged;
    /// <summary>A key combination that can never be a shortcut (no Ctrl or Alt): a hint for the row.</summary>
    public event Action<KeyChip, string>? RecordingHint;

    private static void OnChordChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var chip = (KeyChip)d;
        var keys = SettingsPresentation.ChordKeys(e.NewValue as string);
        chip.SetValue(KeysKey, keys);
        chip.SetValue(IsEmptyKey, keys.Count == 0);
    }

    public void StartRecording()
    {
        if (IsRecording) return;
        IsRecording = true;
        RecordingChanged?.Invoke(this, true);
        Focus();
        Keyboard.Focus(this);
    }

    public void StopRecording()
    {
        if (!IsRecording) return;
        IsRecording = false;
        RecordingChanged?.Invoke(this, false);
    }

    protected override void OnClick()
    {
        base.OnClick();
        if (IsRecording) StopRecording();
        else StartRecording();
    }

    protected override void OnLostKeyboardFocus(KeyboardFocusChangedEventArgs e)
    {
        base.OnLostKeyboardFocus(e);
        StopRecording();
    }

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        if (!IsRecording) { base.OnPreviewKeyDown(e); return; }
        Key key = e.Key == Key.System ? e.SystemKey : e.Key;
        HandleRecordingKey(key, Keyboard.Modifiers, e);
    }

    /// <summary>The recording logic, separate from the keyboard device so tests can drive it.</summary>
    public void HandleRecordingKey(Key key, ModifierKeys modifiers, KeyEventArgs? e = null)
    {
        // Plain Tab and Shift+Tab still move focus (and end recording through focus loss).
        if (key == Key.Tab && (modifiers & ~ModifierKeys.Shift) == ModifierKeys.None) { StopRecording(); return; }
        if (e != null) e.Handled = true;
        if (key == Key.Escape && (modifiers & ~ModifierKeys.Shift) == ModifierKeys.None) { StopRecording(); return; }
        if (AllowClear && key is Key.Delete or Key.Back && modifiers == ModifierKeys.None)
        {
            StopRecording();
            ChordRecorded?.Invoke(this, "");
            return;
        }
        if (key is Key.LeftCtrl or Key.RightCtrl or Key.LeftShift or Key.RightShift or Key.LeftAlt or Key.RightAlt or
            Key.LWin or Key.RWin or Key.None or Key.System or Key.ImeProcessed or Key.DeadCharProcessed) return;
        if ((modifiers & (ModifierKeys.Control | ModifierKeys.Alt)) == ModifierKeys.None)
        {
            RecordingHint?.Invoke(this, "Use Ctrl or Alt with a key.");
            return;
        }
        string proposal = Compose(key, modifiers);
        StopRecording();
        ChordRecorded?.Invoke(this, proposal);
    }

    /// <summary>Main's chord text: modifiers in Ctrl, Shift, Alt, Win order, then the WPF key name.</summary>
    public static string Compose(Key key, ModifierKeys modifiers)
    {
        string chord = "";
        if (modifiers.HasFlag(ModifierKeys.Control)) chord += "Ctrl+";
        if (modifiers.HasFlag(ModifierKeys.Shift)) chord += "Shift+";
        if (modifiers.HasFlag(ModifierKeys.Alt)) chord += "Alt+";
        if (modifiers.HasFlag(ModifierKeys.Windows)) chord += "Win+";
        return chord + key;
    }
}
