using System.Collections.ObjectModel;
using System.Reflection;
using System.Text.Json;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using LocalClip.App;
using LocalClip.App.ViewModels;
using LocalClip.App.Views;
using LocalClip.Core.GameDetection;
using LocalClip.Core.Models;
using Xunit;

namespace LocalClip.App.Tests;

public partial class SettingsStagingTests
{
    // Runs inside the existing single-Application STA fixture. No window is
    // shown, no picker is invoked, no profile is saved and no helper can start.
    private static void VerifyGameSettingsAndReservations(MainViewModel vm, MainWindow window)
    {
        const BindingFlags hidden = BindingFlags.Instance | BindingFlags.NonPublic;
        // Instant apply: a profile edit applies to the live settings at once (no draft, no
        // Cancel), and the window's change handler never touches native game automation in an
        // unshown fixture (the suppression store stays unopened, asserted below).
        var approved = new ApprovedGameProfile { Id = Guid.NewGuid(), Enabled = true, Name = "Synthetic approved game", ExecutablePath = @"C:\Synthetic\Game.exe" };
        var context = (LocalClip.App.Views.Settings.SettingsContext)typeof(MainWindow).GetMethod("CreateSettingsContext", hidden)!.Invoke(window, null)!;
        Assert.Same(vm.SettingsService, context.Service);
        string originalProfiles = JsonSerializer.Serialize(vm.Settings.ApprovedGameProfiles);
        bool originalDetection = vm.Settings.GameDetectionEnabled;
        // This fixture's view model uses the real settings path: swap in an owned writer first.
        var writerField = typeof(LocalClip.App.Services.AppSettingsService).GetField("_reviewedSave", hidden)!;
        var realWriter = writerField.GetValue(vm.SettingsService);
        int writes = 0;
        writerField.SetValue(vm.SettingsService, new Action<AppSettings>(_ => writes++));
        var page = new LocalClip.App.Views.Settings.SettingsView(context);
        try
        {
            vm.SettingsService.Update(settings => settings.ApprovedGameProfiles = [approved]);
            page.ShowCategory("Games");
            var games = page.Page<LocalClip.App.Views.Settings.GamesPage>("Games");
            var item = Assert.Single(((ItemsControl)games.FindName("GameProfilesList")).ItemsSource!
                .Cast<LocalClip.App.Views.Settings.GameProfileItem>());
            Assert.True(games.UpdateProfile(item, profile => profile with { Name = "Live rename", AllowMicrophone = true }, _ => { }));
            Assert.Equal("Live rename", Assert.Single(vm.Settings.ApprovedGameProfiles).Name);
            Assert.True(vm.Settings.ApprovedGameProfiles[0].AllowMicrophone);
            Assert.False(vm.Settings.GameDetectionEnabled); // Automatic replay stays off until switched on.
        }
        finally
        {
            page.LeavePage();
            vm.SettingsService.Update(settings =>
            {
                settings.ApprovedGameProfiles = JsonSerializer.Deserialize<List<ApprovedGameProfile>>(originalProfiles)!;
                settings.GameDetectionEnabled = originalDetection;
            });
            vm.SettingsService.Flush(); // Pending writes go to the owned writer, never the profile.
            writerField.SetValue(vm.SettingsService, realWriter);
        }
        Assert.True(writes > 0);

        var busy = typeof(MainViewModel).GetField("_gameAutomationBusy", hidden)!;
        var operation = typeof(MainViewModel).GetField("_gameOperationTask", hidden)!;
        var cancellationField = typeof(MainViewModel).GetField("_gameOperationCancellation", hidden)!;
        var stopField = typeof(MainViewModel).GetField("_stopCaptureTask", hidden)!;
        var epoch = typeof(MainViewModel).GetField("_captureEpoch", hidden)!;
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var cancellation = new CancellationTokenSource();
        var manualStop = typeof(MainViewModel).GetField("_manualStopOperation", hidden)!;
        var manualIntent = typeof(MainViewModel).GetField("_manualReplayIntent", hidden)!;
        var manualReserved = typeof(MainViewModel).GetField("_manualReplayReserved", hidden)!;
        object? originalBusy = busy.GetValue(vm), originalOperation = operation.GetValue(vm),
            originalCancellation = cancellationField.GetValue(vm), originalStop = stopField.GetValue(vm),
            originalIntent = manualIntent.GetValue(vm), originalReservation = manualReserved.GetValue(vm);
        Assert.Null(manualStop.GetValue(vm)); // This fixture must own its stop reservation.
        var originalContext = SynchronizationContext.Current;
        string originalState = vm.CaptureStatus;
        object? originalEpoch = epoch.GetValue(vm);
        busy.SetValue(vm, true); operation.SetValue(vm, completion.Task); cancellationField.SetValue(vm, cancellation);
        stopField.SetValue(vm, Task.CompletedTask); // Even a failed guard cannot invoke native IPC.
        // A raw STA thread that never runs Application.Run has no ambient WPF
        // context. Model a real dispatcher click locally: the awaited stop's UI
        // notifications must resume on this dispatcher, including duplicate-
        // stop completion. Earlier blocking Settings helpers stay out
        // of this scope.
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(window.Dispatcher));
        try
        {
            Assert.False(vm.CanRunRecordingDiagnostic);
            Assert.False(vm.CanChangeCaptureSource);
            Assert.False(vm.CanStartExport);
            Assert.True(vm.IsCaptureActive);
            Assert.True(vm.IsBackgroundWorkActive);
            Task stop = vm.StopCaptureAsync();
            Task duplicateStop = vm.StopCaptureAsync();
            Assert.False(duplicateStop.IsCompleted);
            Assert.True(cancellation.IsCancellationRequested);
            Assert.False(stop.IsCompleted);
            Assert.Equal(originalEpoch, epoch.GetValue(vm));
            completion.TrySetResult();
            var frame = new DispatcherFrame();
            var guard = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
            guard.Tick += (_, _) => frame.Continue = false;
            Task stopped = Task.WhenAll(stop, duplicateStop);
            _ = stopped.ContinueWith(_ => window.Dispatcher.BeginInvoke(new Action(() => frame.Continue = false)), TaskScheduler.Default);
            guard.Start();
            try { Dispatcher.PushFrame(frame); }
            finally { guard.Stop(); }
            Assert.True(stop.IsCompletedSuccessfully,
                "First stop failed or timed out: " + Describe(stop) + "; duplicate: " + Describe(duplicateStop));
            Assert.True(duplicateStop.IsCompletedSuccessfully,
                "Duplicate stop failed or timed out: " + Describe(duplicateStop));
            Assert.Null(manualStop.GetValue(vm));
            Assert.Equal(originalState, vm.CaptureStatus);
            Assert.Equal(originalEpoch, epoch.GetValue(vm));
            Assert.False(vm.CaptureHost.IsRunning);
            Assert.False(vm.DiagnosticsInitialized);
            Assert.Null(typeof(MainViewModel).GetField("_gameSuppressionStore", hidden)!.GetValue(vm));
        }
        finally
        {
            completion.TrySetResult();
            busy.SetValue(vm, originalBusy); operation.SetValue(vm, originalOperation); cancellationField.SetValue(vm, originalCancellation);
            stopField.SetValue(vm, originalStop);
            manualIntent.SetValue(vm, originalIntent); manualReserved.SetValue(vm, originalReservation);
            SynchronizationContext.SetSynchronizationContext(originalContext);
        }

        static string Describe(Task task) => task.Status + (task.Exception == null ? "" : ": " + task.Exception);
    }
}
