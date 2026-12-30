using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Interop;
using LocalClip.App;
using LocalClip.App.Hotkeys;
using Xunit;

namespace LocalClip.App.Tests;

public sealed class HotkeyRecoveryTests
{
    [Fact]
    public void NativeShortcutEditingReleasesAndRestoresKeysWithHonestConflictAndDisposalState()
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                // Message-only windows: no Application, real user profile,
                // visible UI, capture source, keyboard injection or normal
                // Flick shortcut is involved.
                using var blocker = new HwndSource(new HwndSourceParameters("Flick hotkey qualification blocker") {
                    ParentWindow = new IntPtr(-3), WindowStyle = 0, Width = 1, Height = 1 });
                using var target = new HwndSource(new HwndSourceParameters("Flick hotkey qualification target") {
                    ParentWindow = new IntPtr(-3), WindowStyle = 0, Width = 1, Height = 1 });
                var reserved = new List<(int Id, uint Key, string Chord)>();
                try
                {
                    for (int function = 17; function <= 24 && reserved.Count < 3; function++)
                    {
                        int id = 4000 + function;
                        uint key = (uint)(0x70 + function - 1);
                        if (RegisterHotKey(blocker.Handle, id, Modifiers, key))
                            reserved.Add((id, key, $"Ctrl+Alt+Shift+F{function}"));
                    }
                    Assert.Equal(3, reserved.Count); // unavailable is not a passing skipped test
                    var toggle = reserved[0];
                    var save = reserved[1];
                    var conflict = reserved[2];
                    Assert.True(UnregisterHotKey(blocker.Handle, toggle.Id));
                    Assert.True(UnregisterHotKey(blocker.Handle, save.Id));
                    using (var manager = new HotkeyManager())
                    {
                        manager.Initialize(target.Handle);
                        Assert.True(manager.TryConfigure(toggle.Chord, save.Chord, out var initialError), initialError);
                        Assert.False(manager.TryConfigure(toggle.Chord, conflict.Chord, out var error));
                        Assert.Contains("1409", error); // ERROR_HOTKEY_ALREADY_REGISTERED
                        Assert.Equal(toggle.Chord, manager.RegisteredToggleHotkey);
                        Assert.Equal(save.Chord, manager.RegisteredSaveHotkey);
                        Assert.False(RegisterHotKey(blocker.Handle, toggle.Id, Modifiers, toggle.Key));
                        Assert.Equal(1409, Marshal.GetLastWin32Error());
                        Assert.False(RegisterHotKey(blocker.Handle, save.Id, Modifiers, save.Key));
                        Assert.Equal(1409, Marshal.GetLastWin32Error());

                        var restoreErrors = new List<string>();
                        manager.ShortcutRestoreFailed += restoreErrors.Add;
                        manager.IsShortcutEditing = true;
                        manager.IsShortcutEditing = true; // repeated focus/edit notifications are harmless
                        Assert.Null(manager.RegisteredToggleHotkey);
                        Assert.Null(manager.RegisteredSaveHotkey);
                        Assert.True(RegisterHotKey(blocker.Handle, toggle.Id, Modifiers, toggle.Key));
                        Assert.True(RegisterHotKey(blocker.Handle, save.Id, Modifiers, save.Key));
                        Assert.False(manager.TryConfigure(conflict.Chord, save.Chord, out var pausedError));
                        Assert.Contains("Finish editing", pausedError);
                        Assert.False(manager.RegisterToggleHotkey(conflict.Chord, out _));
                        Assert.False(manager.RegisterSaveHotkey(conflict.Chord, out _));
                        Assert.True(UnregisterHotKey(blocker.Handle, toggle.Id));
                        Assert.True(UnregisterHotKey(blocker.Handle, save.Id));
                        manager.IsShortcutEditing = false;
                        manager.IsShortcutEditing = false;
                        Assert.Equal(toggle.Chord, manager.RegisteredToggleHotkey);
                        Assert.Equal(save.Chord, manager.RegisteredSaveHotkey);
                        Assert.Empty(restoreErrors);
                        Assert.False(RegisterHotKey(blocker.Handle, toggle.Id, Modifiers, toggle.Key));
                        Assert.Equal(1409, Marshal.GetLastWin32Error());
                        Assert.False(RegisterHotKey(blocker.Handle, save.Id, Modifiers, save.Key));
                        Assert.Equal(1409, Marshal.GetLastWin32Error());

                        // Another owned window can claim a key while editing.
                        // A failed restore must expose the missing native key,
                        // retain its configured chord, and allow a real retry.
                        manager.IsShortcutEditing = true;
                        Assert.True(RegisterHotKey(blocker.Handle, save.Id, Modifiers, save.Key));
                        manager.IsShortcutEditing = false;
                        Assert.Equal(toggle.Chord, manager.RegisteredToggleHotkey);
                        Assert.Null(manager.RegisteredSaveHotkey);
                        Assert.Contains("Settings", Assert.Single(restoreErrors));
                        manager.IsShortcutEditing = false;
                        Assert.Single(restoreErrors);
                        Assert.True(UnregisterHotKey(blocker.Handle, save.Id));
                        Assert.True(manager.TryConfigure(toggle.Chord, save.Chord, out var retryError), retryError);
                        Assert.Equal(toggle.Chord, manager.RegisteredToggleHotkey);
                        Assert.Equal(save.Chord, manager.RegisteredSaveHotkey);

                        // The individual registration API must also reacquire
                        // an equivalent configured chord when its native ID is absent.
                        manager.IsShortcutEditing = true;
                        Assert.True(RegisterHotKey(blocker.Handle, toggle.Id, Modifiers, toggle.Key));
                        manager.IsShortcutEditing = false;
                        Assert.Null(manager.RegisteredToggleHotkey);
                        Assert.Equal(save.Chord, manager.RegisteredSaveHotkey);
                        Assert.Equal(2, restoreErrors.Count);
                        Assert.True(UnregisterHotKey(blocker.Handle, toggle.Id));
                        Assert.True(manager.RegisterToggleHotkey(toggle.Chord, out var directRetryError), directRetryError);
                        Assert.Equal(toggle.Chord, manager.RegisteredToggleHotkey);
                    }
                    Assert.True(RegisterHotKey(blocker.Handle, toggle.Id, Modifiers, toggle.Key));
                    Assert.True(RegisterHotKey(blocker.Handle, save.Id, Modifiers, save.Key));
                    Assert.True(UnregisterHotKey(blocker.Handle, toggle.Id));
                    Assert.True(UnregisterHotKey(blocker.Handle, save.Id));

                    using var pausedManager = new HotkeyManager();
                    pausedManager.Initialize(target.Handle);
                    Assert.True(pausedManager.TryConfigure(toggle.Chord, save.Chord, out var pausedInitialError), pausedInitialError);
                    int disposedRestoreErrors = 0;
                    pausedManager.ShortcutRestoreFailed += _ => disposedRestoreErrors++;
                    pausedManager.IsShortcutEditing = true;
                    Assert.True(RegisterHotKey(blocker.Handle, toggle.Id, Modifiers, toggle.Key));
                    Assert.True(RegisterHotKey(blocker.Handle, save.Id, Modifiers, save.Key));
                    pausedManager.Dispose();
                    pausedManager.IsShortcutEditing = false;
                    pausedManager.IsShortcutEditing = true;
                    Assert.False(pausedManager.IsShortcutEditing);
                    Assert.Null(pausedManager.RegisteredToggleHotkey);
                    Assert.Null(pausedManager.RegisteredSaveHotkey);
                    Assert.Equal(0, disposedRestoreErrors);
                    Assert.False(pausedManager.TryConfigure(toggle.Chord, save.Chord, out _));
                    Assert.False(pausedManager.RegisterSaveHotkey(save.Chord, out _));
                    Assert.True(UnregisterHotKey(blocker.Handle, toggle.Id));
                    Assert.True(UnregisterHotKey(blocker.Handle, save.Id));
                    Assert.True(RegisterHotKey(blocker.Handle, toggle.Id, Modifiers, toggle.Key));
                    Assert.True(RegisterHotKey(blocker.Handle, save.Id, Modifiers, save.Key));
                }
                finally
                {
                    foreach (var item in reserved) UnregisterHotKey(blocker.Handle, item.Id);
                }
            }
            catch (Exception ex) { failure = ex; }
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(20)), "Owned hotkey qualification thread timed out.");
        if (failure != null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
    }

    [Fact]
    public void TryConfigure_RegistersToggleAndSaveIndependentlyWhenOneConflictsOnStartup()
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                using var blocker = new HwndSource(new HwndSourceParameters("Flick partial hotkey blocker") {
                    ParentWindow = new IntPtr(-3), WindowStyle = 0, Width = 1, Height = 1 });
                using var target = new HwndSource(new HwndSourceParameters("Flick partial hotkey target") {
                    ParentWindow = new IntPtr(-3), WindowStyle = 0, Width = 1, Height = 1 });
                var reserved = new List<(int Id, uint Key, string Chord)>();
                try
                {
                    for (int function = 17; function <= 24 && reserved.Count < 3; function++)
                    {
                        int id = 5000 + function;
                        uint key = (uint)(0x70 + function - 1);
                        if (RegisterHotKey(blocker.Handle, id, Modifiers, key))
                            reserved.Add((id, key, $"Ctrl+Alt+Shift+F{function}"));
                    }
                    Assert.Equal(3, reserved.Count);
                    var toggle = reserved[0];
                    var save = reserved[1];
                    var conflict = reserved[2];
                    Assert.True(UnregisterHotKey(blocker.Handle, toggle.Id));
                    Assert.True(UnregisterHotKey(blocker.Handle, save.Id));

                    // Toggle conflicts on initial startup, Save is free -> Save MUST still register!
                    using (var manager = new HotkeyManager())
                    {
                        manager.Initialize(target.Handle);
                        Assert.False(manager.TryConfigure(conflict.Chord, save.Chord, out var error));
                        Assert.Contains("1409", error);
                        Assert.Contains(conflict.Chord, error);
                        Assert.Null(manager.RegisteredToggleHotkey);
                        Assert.Equal(save.Chord, manager.RegisteredSaveHotkey);
                        Assert.False(RegisterHotKey(blocker.Handle, save.Id, Modifiers, save.Key));
                        Assert.Equal(1409, Marshal.GetLastWin32Error());
                    }

                    // Save conflicts on initial startup, Toggle is free -> Toggle MUST still register!
                    using (var manager = new HotkeyManager())
                    {
                        manager.Initialize(target.Handle);
                        Assert.False(manager.TryConfigure(toggle.Chord, conflict.Chord, out var error));
                        Assert.Contains("1409", error);
                        Assert.Contains(conflict.Chord, error);
                        Assert.Equal(toggle.Chord, manager.RegisteredToggleHotkey);
                        Assert.Null(manager.RegisteredSaveHotkey);
                        Assert.False(RegisterHotKey(blocker.Handle, toggle.Id, Modifiers, toggle.Key));
                        Assert.Equal(1409, Marshal.GetLastWin32Error());
                    }
                }
                finally
                {
                    foreach (var item in reserved) UnregisterHotKey(blocker.Handle, item.Id);
                }
            }
            catch (Exception ex) { failure = ex; }
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(20)), "Partial hotkey qualification thread timed out.");
        if (failure != null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
    }

    [Fact]
    public void TryConfigure_RollsBackFailedPartialSwapWithoutSelfCollision()
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                using var blocker = new HwndSource(new HwndSourceParameters("Flick swap rollback blocker") {
                    ParentWindow = new IntPtr(-3), WindowStyle = 0, Width = 1, Height = 1 });
                using var target = new HwndSource(new HwndSourceParameters("Flick swap rollback target") {
                    ParentWindow = new IntPtr(-3), WindowStyle = 0, Width = 1, Height = 1 });
                var reserved = new List<(int Id, uint Key, string Chord)>();
                try
                {
                    for (int function = 17; function <= 24 && reserved.Count < 3; function++)
                    {
                        int id = 6000 + function;
                        uint key = (uint)(0x70 + function - 1);
                        if (RegisterHotKey(blocker.Handle, id, Modifiers, key))
                            reserved.Add((id, key, $"Ctrl+Alt+Shift+F{function}"));
                    }
                    Assert.Equal(3, reserved.Count);
                    var chordA = reserved[0];
                    var chordB = reserved[1];
                    var chordC = reserved[2]; // Kept held by blocker to force failure.
                    Assert.True(UnregisterHotKey(blocker.Handle, chordA.Id));
                    Assert.True(UnregisterHotKey(blocker.Handle, chordB.Id));

                    using var manager = new HotkeyManager();
                    manager.Initialize(target.Handle);
                    Assert.True(manager.TryConfigure(chordA.Chord, chordB.Chord, out var initError), initError);

                    // (A, B) -> (C, A): C fails on Toggle while A succeeds on Save.
                    // Rollback MUST release A from Save before restoring A to Toggle and B to Save.
                    Assert.False(manager.TryConfigure(chordC.Chord, chordA.Chord, out var swapError1));
                    Assert.Contains("1409", swapError1);
                    Assert.DoesNotContain("could not all be restored", swapError1);
                    var failure1 = Assert.Single(manager.LastFailures);
                    Assert.Equal(HotkeyManager.ToggleAction, failure1.Action);
                    Assert.Equal(chordC.Chord, failure1.Chord);
                    Assert.Equal(HotkeyFailureKind.InUse, failure1.Kind);
                    Assert.Equal(1409, failure1.ErrorCode);
                    Assert.Equal(chordA.Chord, manager.RegisteredToggleHotkey);
                    Assert.Equal(chordB.Chord, manager.RegisteredSaveHotkey);
                    Assert.False(RegisterHotKey(blocker.Handle, chordA.Id, Modifiers, chordA.Key));
                    Assert.Equal(1409, Marshal.GetLastWin32Error());
                    Assert.False(RegisterHotKey(blocker.Handle, chordB.Id, Modifiers, chordB.Key));
                    Assert.Equal(1409, Marshal.GetLastWin32Error());

                    // Symmetric (A, B) -> (B, C): B moves to Toggle while C fails on Save.
                    Assert.False(manager.TryConfigure(chordB.Chord, chordC.Chord, out var swapError2));
                    Assert.Contains("1409", swapError2);
                    Assert.DoesNotContain("could not all be restored", swapError2);
                    var failure2 = Assert.Single(manager.LastFailures);
                    Assert.Equal(HotkeyManager.SaveAction, failure2.Action);
                    Assert.Equal(chordC.Chord, failure2.Chord);
                    Assert.Equal(HotkeyFailureKind.InUse, failure2.Kind);
                    Assert.Equal(1409, failure2.ErrorCode);
                    Assert.Equal(chordA.Chord, manager.RegisteredToggleHotkey);
                    Assert.Equal(chordB.Chord, manager.RegisteredSaveHotkey);
                    Assert.False(RegisterHotKey(blocker.Handle, chordA.Id, Modifiers, chordA.Key));
                    Assert.Equal(1409, Marshal.GetLastWin32Error());
                    Assert.False(RegisterHotKey(blocker.Handle, chordB.Id, Modifiers, chordB.Key));
                    Assert.Equal(1409, Marshal.GetLastWin32Error());
                }
                finally
                {
                    foreach (var item in reserved) UnregisterHotKey(blocker.Handle, item.Id);
                }
            }
            catch (Exception ex) { failure = ex; }
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(20)), "Swap rollback hotkey qualification thread timed out.");
        if (failure != null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
    }

    [Fact]
    public void TryConfigure_ReportsSimultaneousToggleAndSaveConflictsIndependently()
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                using var blocker = new HwndSource(new HwndSourceParameters("Flick dual conflict blocker") {
                    ParentWindow = new IntPtr(-3), WindowStyle = 0, Width = 1, Height = 1 });
                using var target = new HwndSource(new HwndSourceParameters("Flick dual conflict target") {
                    ParentWindow = new IntPtr(-3), WindowStyle = 0, Width = 1, Height = 1 });
                var reserved = new List<(int Id, uint Key, string Chord)>();
                try
                {
                    for (int function = 17; function <= 24 && reserved.Count < 4; function++)
                    {
                        int id = 7000 + function;
                        uint key = (uint)(0x70 + function - 1);
                        if (RegisterHotKey(blocker.Handle, id, Modifiers, key))
                            reserved.Add((id, key, $"Ctrl+Alt+Shift+F{function}"));
                    }
                    Assert.Equal(4, reserved.Count);
                    var freeToggle = reserved[0];
                    var freeSave = reserved[1];
                    var conflictToggle = reserved[2]; // Kept held by blocker.
                    var conflictSave = reserved[3];   // Kept held by blocker.
                    Assert.True(UnregisterHotKey(blocker.Handle, freeToggle.Id));
                    Assert.True(UnregisterHotKey(blocker.Handle, freeSave.Id));

                    var mainFailuresMethod = typeof(MainWindow).GetMethod("MainShortcutFailures",
                        BindingFlags.Static | BindingFlags.NonPublic)!;

                    using var manager = new HotkeyManager();
                    manager.Initialize(target.Handle);

                    // Startup when BOTH Toggle and Save conflict simultaneously.
                    Assert.False(manager.TryConfigure(conflictToggle.Chord, conflictSave.Chord, out var dualError));
                    Assert.Contains(conflictToggle.Chord, dualError);
                    Assert.Contains(conflictSave.Chord, dualError);
                    Assert.Null(manager.RegisteredToggleHotkey);
                    Assert.Null(manager.RegisteredSaveHotkey);
                    Assert.Equal(2, manager.LastFailures.Count);
                    Assert.Contains(manager.LastFailures, f =>
                        f.Action == HotkeyManager.ToggleAction && f.Chord == conflictToggle.Chord &&
                        f.Kind == HotkeyFailureKind.InUse && f.ErrorCode == 1409);
                    Assert.Contains(manager.LastFailures, f =>
                        f.Action == HotkeyManager.SaveAction && f.Chord == conflictSave.Chord &&
                        f.Kind == HotkeyFailureKind.InUse && f.ErrorCode == 1409);

                    // MainWindow.MainShortcutFailures must preserve BOTH conflicts rather than overwriting Toggle with Save.
                    var surfaced = ((IEnumerable<HotkeyRegistrationFailure>)mainFailuresMethod.Invoke(
                        null, [manager.LastFailures, conflictToggle.Chord, conflictSave.Chord, dualError])!).ToList();
                    Assert.Equal(2, surfaced.Count);
                    Assert.Contains(surfaced, f => f.Action == HotkeyManager.ToggleAction && f.Chord == conflictToggle.Chord);
                    Assert.Contains(surfaced, f => f.Action == HotkeyManager.SaveAction && f.Chord == conflictSave.Chord);

                    // Succeeding configuration clears LastFailures.
                    Assert.True(manager.TryConfigure(freeToggle.Chord, freeSave.Chord, out var okError), okError);
                    Assert.Empty(manager.LastFailures);

                    // Updating an already-working pair to two conflicting chords reports BOTH and keeps originals active.
                    Assert.False(manager.TryConfigure(conflictToggle.Chord, conflictSave.Chord, out _));
                    Assert.Equal(2, manager.LastFailures.Count);
                    Assert.Contains(manager.LastFailures, f => f.Action == HotkeyManager.ToggleAction && f.Chord == conflictToggle.Chord);
                    Assert.Contains(manager.LastFailures, f => f.Action == HotkeyManager.SaveAction && f.Chord == conflictSave.Chord);
                    Assert.Equal(freeToggle.Chord, manager.RegisteredToggleHotkey);
                    Assert.Equal(freeSave.Chord, manager.RegisteredSaveHotkey);
                }
                finally
                {
                    foreach (var item in reserved) UnregisterHotKey(blocker.Handle, item.Id);
                }
            }
            catch (Exception ex) { failure = ex; }
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(20)), "Dual conflict hotkey qualification thread timed out.");
        if (failure != null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
    }

    private const uint Modifiers = 0x4007; // NOREPEAT + CTRL + ALT + SHIFT
    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool RegisterHotKey(IntPtr window, int id, uint modifiers, uint key);
    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnregisterHotKey(IntPtr window, int id);
}
