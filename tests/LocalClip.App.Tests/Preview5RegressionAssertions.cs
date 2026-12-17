using System;
using System.IO;
using System.Reflection;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using LocalClip.App.Services;
using LocalClip.App.ViewModels;
using LocalClip.App.Views.Components;
using LocalClip.Core.Models;
using Xunit;

namespace LocalClip.App.Tests;

internal static class Preview5RegressionAssertions
{
    private const BindingFlags Hidden = BindingFlags.Instance | BindingFlags.NonPublic;

    public static void Run()
    {
        StatusPillResetTintsPreservesToolTipAndHelpText();
        SpriteServiceLoadProducesCrossThreadFrozenBitmap();
        ManualPauseDoesNotReportReplayPausedWhenBackgroundReplayOff();
    }

    private static void StatusPillResetTintsPreservesToolTipAndHelpText()
    {
        var pill = new StatusPill();
        pill.Present("Replay ready", "Success", "· 0:30", "Display 1", "Click to stop replay (Alt+F9)", canToggle: true);
        var toggle = Assert.IsType<Button>(pill.FindName("BtnPillToggle"));
        string toolTip = Assert.IsType<string>(toggle.ToolTip);
        string help = AutomationProperties.GetHelpText(toggle);
        Assert.Contains("Display 1", toolTip);
        Assert.Equal("Click to stop replay (Alt+F9)", help);

        pill.ResetTints();
        Assert.Equal(toolTip, toggle.ToolTip);
        Assert.Equal(help, AutomationProperties.GetHelpText(toggle));
    }

    private static void SpriteServiceLoadProducesCrossThreadFrozenBitmap()
    {
        string path = Path.Combine(Path.GetTempPath(), $"flick-sprite-{Guid.NewGuid():N}.png");
        try
        {
            byte[] pixels = new byte[160 * 90 * 4];
            for (int i = 0; i < pixels.Length; i += 4)
            {
                pixels[i] = 40;
                pixels[i + 1] = 120;
                pixels[i + 2] = 200;
                pixels[i + 3] = 255;
            }
            var source = BitmapSource.Create(160, 90, 96, 96, PixelFormats.Bgra32, null, pixels, 160 * 4);
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(source));
            using (var stream = File.Create(path))
                encoder.Save(stream);

            using var sprites = new SpriteService(() => null!, () => null!);
            var loadMethod = typeof(SpriteService).GetMethod("Load", Hidden)!;
            var loaded = Task.Run(() => (BitmapSource?)loadMethod.Invoke(sprites, [path])).GetAwaiter().GetResult();

            Assert.NotNull(loaded);
            Assert.True(loaded!.IsFrozen);
            var brush = new ImageBrush(loaded);
            brush.Freeze();
        }
        finally
        {
            try { File.Delete(path); } catch { }
        }
    }

    private static void ManualPauseDoesNotReportReplayPausedWhenBackgroundReplayOff()
    {
        string root = Path.Combine(Path.GetTempPath(), $"flick-vm-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            var settings = AppSettings.CreateDefault();
            settings.AutoStartReplayForGames = false;
            settings.GameDetectionEnabled = false;
            var ctor = typeof(MainViewModel).GetConstructor(Hidden, null, [typeof(AppSettings), typeof(string)], null)
                ?? throw new InvalidOperationException("Owned MainViewModel(AppSettings, metadataDirectory) constructor is missing.");
            using var vm = (MainViewModel)ctor.Invoke([settings, root]);
            Assert.False(vm.BackgroundReplayEnabled);
            Assert.False(vm.IsAutomaticReplayPaused);

            Task pause = vm.PauseAutomaticReplayAsync();
            var frame = new DispatcherFrame();
            var guard = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
            guard.Tick += (_, _) => frame.Continue = false;
            var dispatcher = Dispatcher.CurrentDispatcher;
            _ = pause.ContinueWith(_ => dispatcher.BeginInvoke(new Action(() => frame.Continue = false)), TaskScheduler.Default);
            guard.Start();
            try { Dispatcher.PushFrame(frame); }
            finally { guard.Stop(); }

            Assert.True(pause.IsCompletedSuccessfully);
            Assert.False(vm.IsAutomaticReplayPaused);
            Assert.Equal("Replay off", vm.ReplayWaitingText);
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }
}
