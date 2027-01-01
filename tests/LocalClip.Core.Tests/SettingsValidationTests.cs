using System;
using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using LocalClip.Core.Ipc;
using LocalClip.Core.Models;
using LocalClip.Core.Rules;
using LocalClip.Core.Sharing;
using Xunit;

namespace LocalClip.Core.Tests;

public class SettingsValidationExtendedTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "flick-sv-ext-" + Guid.NewGuid().ToString("N"));
    public SettingsValidationExtendedTests() => Directory.CreateDirectory(_dir);
    public void Dispose() { try { Directory.Delete(_dir, true); } catch { } }

    private AppSettings Valid() => new()
    {
        OriginalsFolder = Path.Combine(_dir, "Originals"),
        ExportsFolder = Path.Combine(_dir, "Exports"),
        TempFolder = Path.Combine(_dir, "Temp")
    };

    [Fact]
    public void SoundModuleHotkeys_ValidateChordAndDetectDuplicates()
    {
        var s = Valid();
        s.MicMuteHotkey = "Ctrl+Alt+M";
        s.SwitchOutputHotkey = "Ctrl+Alt+O";
        Assert.Null(SettingsValidation.Validate(s));

        // Duplicate against SaveReplayHotkey (different modifier ordering)
        var dupSave = Valid();
        dupSave.MicMuteHotkey = "shift+ctrl+f8";
        Assert.Equal("shift+ctrl+f8 is already used by another Flick shortcut.", SettingsValidation.Validate(dupSave));

        // Duplicate against CaptureToggleHotkey
        var dupToggle = Valid();
        dupToggle.SwitchOutputHotkey = "Ctrl+Shift+F9";
        Assert.Equal("Ctrl+Shift+F9 is already used by another Flick shortcut.", SettingsValidation.Validate(dupToggle));

        // Duplicate against each other
        var dupSelf = Valid();
        dupSelf.MicMuteHotkey = "Ctrl+Alt+M";
        dupSelf.SwitchOutputHotkey = "alt+ctrl+m";
        Assert.Equal("alt+ctrl+m is already used by another Flick shortcut.", SettingsValidation.Validate(dupSelf));

        // Duplicate against RewindHotkey
        var dupRewind = Valid();
        dupRewind.RewindHotkey = "Alt+F11";
        dupRewind.SwitchOutputHotkey = "alt+f11";
        Assert.Equal("alt+f11 is already used by another Flick shortcut.", SettingsValidation.Validate(dupRewind));

        // Invalid chord rejected via supplied chord parser
        var invalidMic = Valid();
        invalidMic.MicMuteHotkey = "M";
        Assert.Equal("M can't be used as a shortcut.",
            SettingsValidation.Validate(invalidMic, chord => chord.Contains('+'), (a, b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase)));

        var invalidSwitch = Valid();
        invalidSwitch.SwitchOutputHotkey = "O";
        Assert.Equal("O can't be used as a shortcut.",
            SettingsValidation.Validate(invalidSwitch, chord => chord.Contains('+'), (a, b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase)));
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(99, false)]
    [InlineData(100, true)]
    [InlineData(20_000, true)]
    [InlineData(50_000, true)]
    [InlineData(50_001, false)]
    [InlineData(250_000, false)]
    public void VideoBitrateKbps_IsBoundedToSupportedRange(int bitrateKbps, bool expectedValid)
    {
        var s = Valid();
        s.VideoBitrateKbps = bitrateKbps;
        string? error = SettingsValidation.Validate(s);
        if (expectedValid)
            Assert.Null(error);
        else
            Assert.Equal("Choose a valid recording quality.", error);
    }
}

public class HostMemorySafetyLimitTests
{
    [Fact]
    public void HostMemoryLimit_ScalesAboveBufferWithFloorAndCeiling()
    {
        // Default 256 MiB buffer + 512 MiB headroom == 768 MiB floor
        Assert.Equal(RecordingProfiles.MinHostMemorySafetyLimitBytes, RecordingProfiles.HostMemorySafetyLimitBytes(256));
        Assert.Equal(768L * 1024 * 1024, RecordingProfiles.HostMemorySafetyLimitBytes(0));

        // Smooth 120 s (20 Mbps + mic) uses 420 MiB buffer -> 932 MiB limit (never trips old 768 MiB limit)
        var smooth120 = AppSettings.CreateDefault();
        RecordingProfiles.TryApply(RecordingProfiles.Smooth, smooth120);
        smooth120.ReplayDurationSeconds = 120;
        smooth120.EnableMicrophone = true;
        int bufferMb = RecordingProfiles.AutoReplayBufferMegabytes(120, smooth120.VideoBitrateKbps, true);
        Assert.Equal(420, bufferMb);
        long smoothLimit = RecordingProfiles.HostMemorySafetyLimitBytes(smooth120);
        Assert.Equal((420L + 512L) * 1024 * 1024, smoothLimit);
        Assert.True(smoothLimit > RecordingProfiles.MinHostMemorySafetyLimitBytes);

        // Max 1024 MiB buffer + 512 MiB headroom == 1536 MiB ceiling
        Assert.Equal(RecordingProfiles.MaxHostMemorySafetyLimitBytes, RecordingProfiles.HostMemorySafetyLimitBytes(1024));
        Assert.Equal(1536L * 1024 * 1024, RecordingProfiles.HostMemorySafetyLimitBytes(2048));
    }
}

public class CaptureHostFaultDetailTests
{
    [Fact]
    public void OptionalFaultDetail_ParsesWhenPresentAndDefaultsToNull()
    {
        var withDetail = JsonSerializer.SerializeToElement(new
        {
            state = "Faulted",
            fault_reason = "capture_output_stopped",
            fault_detail = "NVENC session limit exceeded"
        });
        var parsed = CaptureHostStatus.FromResponse(new IpcResponse { Ok = true, Result = withDetail });
        Assert.Equal("Faulted", parsed.State);
        Assert.Equal("capture_output_stopped", parsed.FaultReason);
        Assert.Equal("NVENC session limit exceeded", parsed.FaultDetail);

        var withoutDetail = JsonSerializer.SerializeToElement(new
        {
            state = "Faulted",
            fault_reason = "capture_audio_source_lost"
        });
        var parsedMissing = CaptureHostStatus.FromResponse(new IpcResponse { Ok = true, Result = withoutDetail });
        Assert.Equal("capture_audio_source_lost", parsedMissing.FaultReason);
        Assert.Null(parsedMissing.FaultDetail);

        var emptyDetail = JsonSerializer.SerializeToElement(new
        {
            state = "Faulted",
            fault_reason = "capture_output_stopped",
            fault_detail = "   "
        });
        Assert.Null(CaptureHostStatus.FromResponse(new IpcResponse { Ok = true, Result = emptyDetail }).FaultDetail);

        var invalidDetail = JsonSerializer.SerializeToElement(new
        {
            state = "Faulted",
            fault_detail = 42
        });
        Assert.Throws<InvalidDataException>(() =>
            CaptureHostStatus.FromResponse(new IpcResponse { Ok = true, Result = invalidDetail }));
    }
}

public class DiscordWebhookClientReuseTests
{
    [Fact]
    public void DefaultConstructedClients_ReuseSingleStaticHttpClientWithInfiniteTimeout()
    {
        var first = new DiscordWebhookClient();
        var second = new DiscordWebhookClient();
        Assert.Same(first.HttpClient, second.HttpClient);
        Assert.Equal(Timeout.InfiniteTimeSpan, first.HttpClient.Timeout);
    }
}
