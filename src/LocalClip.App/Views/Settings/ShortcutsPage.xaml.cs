using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using LocalClip.App.Hotkeys;
using LocalClip.App.Views.Components;
using LocalClip.Core.Models;
using LocalClip.Core.Rules;

namespace LocalClip.App.Views.Settings;

/// <summary>
/// Settings → Shortcuts (spec 5.4): key chips for Save clip, two "Save last N seconds" slots,
/// Mark moment, Start or stop replay and Rewind. A recorded chord applies at once; a clash
/// with another Flick shortcut ("Already used by {name}") or a chord another app holds
/// ("{chord} is used by another app. Pick a different shortcut.") shows under that row.
/// </summary>
public partial class ShortcutsPage : SettingsPage
{
    /// <summary>Default seconds for the two save-length slots before the user sets them.</summary>
    public static readonly int[] DefaultSaveLengths = [15, 60];

    private sealed record Slot(string Key, SettingRow Row, KeyChip Chip, Func<AppSettings, string> Get,
        Action<AppSettings, string> Set, bool Optional);

    private readonly List<Slot> _slots;

    public ShortcutsPage()
    {
        InitializeComponent();
        _slots =
        [
            new(SettingsPresentation.SaveSlot, RowSaveClip, ChipSaveClip, s => s.SaveReplayHotkey, (s, c) => s.SaveReplayHotkey = c, false),
            new(SettingsPresentation.SaveLengthSlot1, RowSaveLength1, ChipSaveLength1, s => Extra(s, 0).Chord,
                (s, c) => s.ExtraSaveHotkeys = WithExtra(s.ExtraSaveHotkeys, 0, chord: c), true),
            new(SettingsPresentation.SaveLengthSlot2, RowSaveLength2, ChipSaveLength2, s => Extra(s, 1).Chord,
                (s, c) => s.ExtraSaveHotkeys = WithExtra(s.ExtraSaveHotkeys, 1, chord: c), true),
            new(SettingsPresentation.MarkMomentSlot, RowMarkMoment, ChipMarkMoment, s => s.MarkMomentHotkey, (s, c) => s.MarkMomentHotkey = c, true),
            new(SettingsPresentation.ToggleSlot, RowToggleReplay, ChipToggleReplay, s => s.CaptureToggleHotkey, (s, c) => s.CaptureToggleHotkey = c, false),
            new(SettingsPresentation.RewindSlot, RowRewind, ChipRewind, s => s.RewindHotkey, (s, c) => s.RewindHotkey = c, true),
            new(SettingsPresentation.MicMuteSlot, RowMicMute, ChipMicMute, s => s.MicMuteHotkey, (s, c) => s.MicMuteHotkey = c, true),
            new(SettingsPresentation.SwitchOutputSlot, RowSwitchOutput, ChipSwitchOutput, s => s.SwitchOutputHotkey, (s, c) => s.SwitchOutputHotkey = c, true),
        ];
        foreach (var slot in _slots)
        {
            slot.Chip.ChordRecorded += (_, chord) => Record(slot.Key, chord);
            slot.Chip.RecordingChanged += (_, recording) => OnRecordingChanged(slot, recording);
            slot.Chip.RecordingHint += (_, hint) => slot.Row.Error = hint;
        }
    }

    public override string PageKey => SettingsPageDefaults.Shortcuts;

    /// <summary>A chip is recording (true) or stopped (false). The shell pauses global shortcuts meanwhile.</summary>
    public event Action<bool>? ShortcutEditingChanged;

    public bool IsRecording => _slots.Any(slot => slot.Chip.IsRecording);

    protected override void Populate()
    {
        SoundShortcutsHeading.Visibility = SoundShortcuts.Visibility =
            S.SoundModuleEnabled ? Visibility.Visible : Visibility.Collapsed;
        foreach (var slot in _slots)
        {
            slot.Chip.Chord = slot.Get(S) ?? "";
            slot.Row.Error = "";
            slot.Chip.HasError = false;
        }
        TxtSaveLength1.Text = Extra(S, 0).Seconds.ToString();
        TxtSaveLength2.Text = Extra(S, 1).Seconds.ToString();
        RowSaveLength1.Title = SettingsPresentation.SaveLengthName(Extra(S, 0).Seconds);
        RowSaveLength2.Title = SettingsPresentation.SaveLengthName(Extra(S, 1).Seconds);
        // Chords that already failed to register (the banner's "Change shortcut" lands here).
        foreach (var failure in Context.HotkeyFailures())
        {
            var slot = _slots.FirstOrDefault(candidate => !string.IsNullOrWhiteSpace(candidate.Chip.Chord) &&
                HotkeyManager.AreEquivalentHotkeys(candidate.Chip.Chord, failure.Chord));
            if (slot != null) ShowFailure(slot, failure);
        }
    }

    protected override void OnHidden() => StopRecording();

    /// <summary>Hiding the window or leaving Settings never leaves a chip waiting for the next key.</summary>
    public void StopRecording()
    {
        foreach (var slot in _slots) slot.Chip.StopRecording();
    }

    private void OnRecordingChanged(Slot slot, bool recording)
    {
        if (recording)
        {
            foreach (var other in _slots.Where(other => !ReferenceEquals(other, slot))) other.Chip.StopRecording();
            slot.Row.Error = "";
            slot.Chip.HasError = false;
        }
        ShortcutEditingChanged?.Invoke(IsRecording);
    }

    /// <summary>Validates and applies a recorded chord for a slot ("" clears an optional slot).</summary>
    public bool Record(string key, string chord)
    {
        var slot = _slots.First(candidate => candidate.Key == key);
        slot.Row.Error = "";
        slot.Chip.HasError = false;
        chord = (chord ?? "").Trim();
        if (chord.Length == 0)
        {
            if (!slot.Optional) return false;
            bool cleared = Apply(settings => slot.Set(settings, ""), slot.Row);
            Reload();
            return cleared;
        }
        if (!HotkeyManager.IsValidHotkey(chord))
        {
            Fail(slot, "That shortcut is reserved. Try another key.");
            return false;
        }
        var others = _slots.Select(candidate => new ShortcutSlot(candidate.Key, NameOf(candidate), candidate.Get(S) ?? ""));
        if (SettingsPresentation.ConflictOwner(chord, others, slot.Key, HotkeyManager.AreEquivalentHotkeys) is { } owner)
        {
            Fail(slot, SettingsPresentation.AlreadyUsedBy(owner));
            return false;
        }
        if (HotkeyManager.AreEquivalentHotkeys(chord, slot.Get(S) ?? "")) return true;
        if (!Apply(settings => slot.Set(settings, chord), slot.Row))
        {
            slot.Chip.HasError = true;
            return false;
        }
        // The shell registered the chord synchronously (Changed). A chord another app holds
        // fails there: main's two shortcuts go back to the old chord, optional ones stay with an error.
        var failure = Context.HotkeyFailures().FirstOrDefault(candidate =>
            HotkeyManager.AreEquivalentHotkeys(candidate.Chord, chord));
        Reload();
        if (failure != null)
        {
            ShowFailure(slot, failure);
            return false;
        }
        return true;
    }

    private void ShowFailure(Slot slot, HotkeyRegistrationFailure failure) =>
        Fail(slot, failure.Kind == HotkeyFailureKind.InUse ? SettingsPresentation.UsedByAnotherApp(failure.Chord) : failure.Message);

    private static void Fail(Slot slot, string message)
    {
        slot.Row.Error = message;
        slot.Chip.HasError = true;
    }

    /// <summary>The row's name as other rows report it: "Save clip", "Save last 15 seconds"…</summary>
    private string NameOf(Slot slot) => slot.Key switch
    {
        SettingsPresentation.SaveLengthSlot1 => SettingsPresentation.SaveLengthName(Extra(S, 0).Seconds),
        SettingsPresentation.SaveLengthSlot2 => SettingsPresentation.SaveLengthName(Extra(S, 1).Seconds),
        _ => slot.Row.Title
    };

    private void SaveLength_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        SaveLength_Commit(sender, e);
        e.Handled = true;
    }

    private void SaveLength_Commit(object sender, RoutedEventArgs e)
    {
        if (Loading || sender is not TextBox { Tag: string key } box) return;
        SetSaveLength(key == SettingsPresentation.SaveLengthSlot1 ? 0 : 1, box.Text);
    }

    /// <summary>A save-length slot's seconds (5–120). Out of range shows inline and nothing changes.</summary>
    public bool SetSaveLength(int index, string text)
    {
        var row = index == 0 ? RowSaveLength1 : RowSaveLength2;
        string? error = SettingsPresentation.SaveLengthError(text, out int seconds);
        if (error != null) { row.Error = error; return false; }
        row.Error = "";
        if (seconds == Extra(S, index).Seconds) return true;
        bool applied = Apply(settings => settings.ExtraSaveHotkeys = WithExtra(settings.ExtraSaveHotkeys, index, seconds: seconds), row);
        if (applied) Reload();
        return applied;
    }

    /// <summary>Slot <paramref name="index"/> of the extra save shortcuts, or its default.</summary>
    public static SaveLengthHotkey Extra(AppSettings settings, int index) =>
        settings.ExtraSaveHotkeys?.ElementAtOrDefault(index) is { } hotkey ? hotkey
            : new SaveLengthHotkey { Chord = "", Seconds = DefaultSaveLengths[index] };

    /// <summary>
    /// The extra-shortcut list with slot <paramref name="index"/> changed. Earlier slots are filled
    /// with their defaults; trailing slots that are blank and default are dropped, so an untouched
    /// slot never reaches the file.
    /// </summary>
    public static List<SaveLengthHotkey> WithExtra(IReadOnlyList<SaveLengthHotkey>? current, int index,
        string? chord = null, int? seconds = null)
    {
        var list = new List<SaveLengthHotkey>();
        for (int i = 0; i < AppSettings.MaxExtraSaveHotkeys; i++)
        {
            var existing = current?.ElementAtOrDefault(i);
            list.Add(existing is null ? new SaveLengthHotkey { Chord = "", Seconds = DefaultSaveLengths[i] } : existing with { });
        }
        list[index] = list[index] with { Chord = chord ?? list[index].Chord, Seconds = seconds ?? list[index].Seconds };
        while (list.Count > 0 && string.IsNullOrWhiteSpace(list[^1].Chord) && list[^1].Seconds == DefaultSaveLengths[list.Count - 1])
            list.RemoveAt(list.Count - 1);
        return list;
    }
}
