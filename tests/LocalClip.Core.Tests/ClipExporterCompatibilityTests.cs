using LocalClip.Core.Media;
using LocalClip.Core.Models;
using LocalClip.Core.Rules;

namespace LocalClip.Core.Tests;

public class ClipExporterCompatibilityTests
{
    private const string Nvenc = ExportStrategy.Nvenc, Amf = ExportStrategy.Amf,
        Qsv = ExportStrategy.Qsv, X264 = ExportStrategy.X264;

    // Encoder-init stderr, as FFmpeg prints it when the GPU or its runtime is missing.
    private static EncodeOutcome InitFail => new(false, 128, "[h264 @ 0x1] Cannot load runtime DLL");
    // A failure that says nothing about the encoder (input or filter problem).
    private static EncodeOutcome PlainFail => new(false, 128, "Invalid data found when processing input");
    // The -hwaccel decode device could not be set up (FFmpeg 7+ makes an explicit hwaccel fatal).
    private static EncodeOutcome DecodeFail => new(false, 128,
        "d3d11va hwaccel requested for input stream #0:0, but cannot be initialized.");
    private static EncodeOutcome Ok(int bytes = 100_000) => new(true, bytes);

    [Fact]
    public async Task EncoderInitFailureWithGpuDecodeSkipsTheRetryAndFallsThrough()
    {
        using var fixture = new ExportFixture();
        Assert.False(fixture.Settings.UseTwoPassSoftwareIfHardwareOvershoots);
        fixture.Settings.AllowSoftwareFallback = false; // This preference controls recording, not explicit exports.
        var exporter = new FixtureExporter([InitFail, Ok()]);
        var result = await exporter.ExportForDiscordAsync(fixture.Clip, fixture.Settings);
        Assert.True(result.Success, result.ErrorMessage);
        // The encoder itself cannot start, so a retry without GPU decode would fail the same way.
        Assert.Equal(new[] { Nvenc, Amf }, exporter.Encoders);
        Assert.Equal(new[] { true, true }, exporter.HwDecode);
        Assert.Equal(2, result.AttemptsUsed);
        Assert.Equal(new[] { Nvenc }, exporter.Failures.Snapshot());
        Assert.Equal(1, exporter.ProbeCalls);
        Assert.Equal(1, exporter.DecodeCalls);
        Assert.Equal(100_000, new FileInfo(result.ExportFilePath).Length);
        Assert.Equal(fixture.OriginalBytes, File.ReadAllBytes(fixture.Clip.OriginalFilePath));
        Assert.Empty(Directory.EnumerateFiles(fixture.Settings.ExportsFolder, ".flick-export-*"));
    }

    [Fact]
    public async Task UnclassifiedFailureWithGpuDecodeRetriesTheEncoderWithoutIt()
    {
        using var fixture = new ExportFixture();
        var exporter = new FixtureExporter([PlainFail, InitFail, Ok()]);
        var result = await exporter.ExportForDiscordAsync(fixture.Clip, fixture.Settings);
        Assert.True(result.Success, result.ErrorMessage);
        Assert.Equal(new[] { Nvenc, Nvenc, Amf }, exporter.Encoders);
        Assert.Equal(new[] { true, false, true }, exporter.HwDecode);
        Assert.Equal(3, result.AttemptsUsed);
        Assert.Equal(new[] { Nvenc }, exporter.Failures.Snapshot());
    }

    [Fact]
    public async Task GpuDecodeFailureKeepsTheEncoderAndDropsDecodeForRetries()
    {
        using var fixture = new ExportFixture();
        var exporter = new FixtureExporter([DecodeFail, Ok(3_000_000), Ok()]);
        var result = await exporter.ExportForDiscordAsync(fixture.Clip, fixture.Settings);
        Assert.True(result.Success, result.ErrorMessage);
        Assert.Equal(new[] { Nvenc, Nvenc, Nvenc }, exporter.Encoders);
        Assert.Equal(new[] { true, false, false }, exporter.HwDecode);
        Assert.Empty(exporter.Failures.Snapshot());
    }

    [Fact]
    public async Task GpuDecodeDeviceFailureIsSkippedByTheEncodersThatShareIt()
    {
        using var fixture = new ExportFixture();
        var exporter = new FixtureExporter([InitFail, DecodeFail, InitFail, Ok()]);
        var result = await exporter.ExportForDiscordAsync(fixture.Clip, fixture.Settings);
        Assert.True(result.Success, result.ErrorMessage);
        // AMF's D3D11VA decode cannot be set up, so QSV (also D3D11VA) starts without it.
        Assert.Equal(new[] { Nvenc, Amf, Amf, Qsv }, exporter.Encoders);
        Assert.Equal(new[] { true, true, false, false }, exporter.HwDecode);
        Assert.Equal(new[] { Amf, Nvenc }, exporter.Failures.Snapshot().Order());
    }

    [Fact]
    public async Task GpuLessMachineReachesCpuInABoundedNumberOfLaunches()
    {
        using var fixture = new ExportFixture();
        // What FFmpeg prints on a PC with no NVIDIA, AMD or Intel GPU (the Windows CI runner),
        // then one libx264 size retry.
        var exporter = new FixtureExporter([
            new(false, 0, "Cannot load nvcuda.dll\nDevice creation failed: -1313558101."),
            DecodeFail,
            new(false, 0, "[h264_amf @ 0x1] DLL amfrt64.dll failed to open"),
            new(false, 0, "[h264_qsv @ 0x1] Error creating a MFX session: -9."),
            Ok(3_000_000), Ok()]);
        var result = await exporter.ExportForDiscordAsync(fixture.Clip, fixture.Settings);
        Assert.True(result.Success, result.ErrorMessage);
        Assert.Equal(new[] { Nvenc, Amf, Amf, Qsv, X264, X264 }, exporter.Encoders);
        Assert.Equal(6, result.AttemptsUsed);
        Assert.Equal(new[] { Amf, Nvenc, Qsv }, exporter.Failures.Snapshot().Order());
    }

    [Fact]
    public async Task UnrecognisedHardwareFailureMovesOnWithoutASessionMark()
    {
        using var fixture = new ExportFixture();
        var exporter = new FixtureExporter([PlainFail, PlainFail, Ok()]);
        var result = await exporter.ExportForDiscordAsync(fixture.Clip, fixture.Settings);
        Assert.True(result.Success, result.ErrorMessage);
        Assert.Equal(new[] { Nvenc, Nvenc, Amf }, exporter.Encoders);
        Assert.Empty(exporter.Failures.Snapshot());
    }

    [Fact]
    public async Task NoHardwareEncoderEndsOnCpu()
    {
        using var fixture = new ExportFixture();
        var exporter = new FixtureExporter([InitFail, InitFail, InitFail, Ok()]);
        var result = await exporter.ExportForDiscordAsync(fixture.Clip, fixture.Settings);
        Assert.True(result.Success, result.ErrorMessage);
        Assert.Equal(new[] { Nvenc, Amf, Qsv, X264 }, exporter.Encoders);
        Assert.Equal(4, result.AttemptsUsed);
        Assert.Equal(3, exporter.Failures.Snapshot().Count);
        Assert.Empty(Directory.EnumerateFiles(fixture.Settings.ExportsFolder, ".flick-export-*"));

        // The next export in this session goes straight to libx264.
        fixture.Clip.TrimStartSeconds = 1;
        var next = new FixtureExporter([Ok()], failures: exporter.Failures);
        Assert.True((await next.ExportForDiscordAsync(fixture.Clip, fixture.Settings)).Success);
        Assert.Equal(new[] { X264 }, next.Encoders);
    }

    [Fact]
    public async Task FallbackEncoderStaysSelectedWhenItsOutputNeedsASmallerBitrate()
    {
        using var fixture = new ExportFixture();
        var exporter = new FixtureExporter([InitFail, Ok(3_000_000), Ok()]);
        var result = await exporter.ExportForDiscordAsync(fixture.Clip, fixture.Settings);
        Assert.True(result.Success, result.ErrorMessage);
        Assert.Equal(new[] { Nvenc, Amf, Amf }, exporter.Encoders);
        Assert.True(exporter.Plans[2].VideoBps <= exporter.Plans[1].VideoBps * 0.9);
        Assert.InRange(result.FileSizeBytes, 1, 2_000_000);
        Assert.Empty(Directory.EnumerateFiles(fixture.Settings.ExportsFolder, ".flick-export-*"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OvershootPreferenceRemainsIndependentFromHardwareFailure(bool useSoftwareForOvershoot)
    {
        using var fixture = new ExportFixture();
        fixture.Settings.UseTwoPassSoftwareIfHardwareOvershoots = useSoftwareForOvershoot;
        var exporter = new FixtureExporter([Ok(3_000_000), Ok(3_000_000), Ok()]);
        var result = await exporter.ExportForDiscordAsync(fixture.Clip, fixture.Settings);
        Assert.True(result.Success, result.ErrorMessage);
        Assert.Equal(new[] { Nvenc, Nvenc, useSoftwareForOvershoot ? X264 : Nvenc }, exporter.Encoders);
        // Every retry lowers the bitrate instead of repeating the same settings.
        Assert.True(exporter.Plans[1].VideoBps < exporter.Plans[0].VideoBps);
        Assert.True(exporter.Plans[2].VideoBps < exporter.Plans[1].VideoBps);
    }

    [Fact]
    public async Task CpuFailureMeansBadInputAndClearsThisExportsHardwareMarks()
    {
        using var fixture = new ExportFixture();
        var exporter = new FixtureExporter([InitFail, InitFail, InitFail, PlainFail]);
        exporter.Failures.Add("h264_vaapi"); // a mark from an earlier export survives
        var result = await exporter.ExportForDiscordAsync(fixture.Clip, fixture.Settings);
        Assert.False(result.Success);
        Assert.Equal(4, result.AttemptsUsed);
        Assert.Equal(new[] { Nvenc, Amf, Qsv, X264 }, exporter.Encoders);
        Assert.Equal(new[] { "h264_vaapi" }, exporter.Failures.Snapshot());
        Assert.Empty(Directory.EnumerateFiles(fixture.Settings.ExportsFolder));
        Assert.Equal(fixture.OriginalBytes, File.ReadAllBytes(fixture.Clip.OriginalFilePath));
    }

    [Fact]
    public async Task CancellationAfterHardwareFailureDoesNotStartAFallbackOrLeaveAPartialFile()
    {
        using var fixture = new ExportFixture();
        using var cancellation = new CancellationTokenSource();
        var exporter = new FixtureExporter([InitFail], cancellation);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            exporter.ExportForDiscordAsync(fixture.Clip, fixture.Settings, ct: cancellation.Token));
        Assert.Equal(new[] { Nvenc }, exporter.Encoders);
        Assert.Empty(Directory.EnumerateFiles(fixture.Settings.ExportsFolder));
    }

    [Fact]
    public async Task FallbackFileThatFailsDecodeIsNeverPromotedForSharing()
    {
        using var fixture = new ExportFixture();
        var exporter = new FixtureExporter([InitFail, Ok(), Ok(), Ok()]) { DecodeClean = false };
        var result = await exporter.ExportForDiscordAsync(fixture.Clip, fixture.Settings);
        Assert.False(result.Success);
        Assert.Equal(new[] { Nvenc, Amf, Qsv, X264 }, exporter.Encoders);
        Assert.Equal(3, exporter.DecodeCalls);
        Assert.Empty(Directory.EnumerateFiles(fixture.Settings.ExportsFolder));
    }

    [Fact]
    public async Task HardwareOutputFailingMediaValidationFallsBackToSoftware()
    {
        using var fixture = new ExportFixture();
        var exporter = new FixtureExporter([Ok(), Ok(), Ok(), Ok()])
        {
            ProbeValidForEncoder = enc => enc == X264
        };
        var result = await exporter.ExportForDiscordAsync(fixture.Clip, fixture.Settings);
        Assert.True(result.Success, result.ErrorMessage);
        Assert.Equal(new[] { Nvenc, Amf, Qsv, X264 }, exporter.Encoders);
        Assert.Empty(exporter.Failures.Snapshot());
        Assert.Equal(4, exporter.ProbeCalls);
        Assert.Equal(1, exporter.DecodeCalls);
        Assert.True(File.Exists(result.ExportFilePath));
        Assert.Empty(Directory.EnumerateFiles(fixture.Settings.ExportsFolder, ".flick-export-*"));
    }

    [Fact]
    public async Task HardwareOutputFailingDecodeFallsBackToSoftwareAndSucceeds()
    {
        using var fixture = new ExportFixture();
        var exporter = new FixtureExporter([Ok(), Ok(), Ok(), Ok()])
        {
            DecodeCleanForEncoder = enc => enc == X264
        };
        var result = await exporter.ExportForDiscordAsync(fixture.Clip, fixture.Settings);
        Assert.True(result.Success, result.ErrorMessage);
        Assert.Equal(new[] { Nvenc, Amf, Qsv, X264 }, exporter.Encoders);
        Assert.Empty(exporter.Failures.Snapshot());
        Assert.Equal(4, exporter.DecodeCalls);
        Assert.True(File.Exists(result.ExportFilePath));
        Assert.Empty(Directory.EnumerateFiles(fixture.Settings.ExportsFolder, ".flick-export-*"));
    }

    [Fact]
    public void SweepOrphanedExportTempsDeletesStaleTempsAndKeepsFreshLockedAndRealExports()
    {
        using var fixture = new ExportFixture();
        string exportsDir = fixture.Settings.ExportsFolder;
        Directory.CreateDirectory(exportsDir);

        string staleTemp = Path.Combine(exportsDir, ".flick-export-0123456789abcdef0123456789abcdef.tmp.mp4");
        string staleCopy = Path.Combine(exportsDir, ".flick-export-fedcba9876543210fedcba9876543210.copy.tmp.mp4");
        string freshTemp = Path.Combine(exportsDir, ".flick-export-11111111222222223333333344444444.tmp.mp4");
        string lockedTemp = Path.Combine(exportsDir, ".flick-export-aaaaaaaabbbbbbbbccccccccdddddddd.tmp.mp4");
        string customTemp = Path.Combine(exportsDir, ".flick-export-custom.tmp.mp4");
        string realExport = Path.Combine(exportsDir, "clip-10MB.mp4");

        foreach (string path in new[] { staleTemp, staleCopy, freshTemp, lockedTemp, customTemp, realExport })
            File.WriteAllBytes(path, [1, 2, 3, 4]);

        DateTime oldUtc = DateTime.UtcNow.AddHours(-2);
        File.SetLastWriteTimeUtc(staleTemp, oldUtc);
        File.SetLastWriteTimeUtc(staleCopy, oldUtc);
        File.SetLastWriteTimeUtc(lockedTemp, oldUtc);
        File.SetLastWriteTimeUtc(customTemp, oldUtc);
        File.SetLastWriteTimeUtc(realExport, oldUtc);

        using (new FileStream(lockedTemp, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            int deleted = ClipExporter.SweepOrphanedExportTemps(exportsDir, TimeSpan.FromMinutes(30));
            Assert.Equal(2, deleted);
        }

        Assert.False(File.Exists(staleTemp));
        Assert.False(File.Exists(staleCopy));
        Assert.True(File.Exists(freshTemp));
        Assert.True(File.Exists(lockedTemp));
        Assert.True(File.Exists(customTemp));
        Assert.True(File.Exists(realExport));
        Assert.Equal(0, ClipExporter.SweepOrphanedExportTemps(Path.Combine(exportsDir, "missing"), TimeSpan.FromMinutes(1)));
    }

    private sealed record EncodeOutcome(bool Success, int Bytes, string Stderr = "");

    // Run the real export retry/budget/verification/promotion flow, replacing
    // only native media operations. These bytes are test fixtures, never video.
    // Each exporter gets its own encoder-failure set so tests never share session state.
    private sealed class FixtureExporter(IReadOnlyList<EncodeOutcome> outcomes,
        CancellationTokenSource? cancelAfterEncode = null, EncoderFailureSet? failures = null)
        : ClipExporter(encoderFailures: failures)
    {
        // Instance initializers run before the base constructor call, so the base gets this set.
        public EncoderFailureSet Failures { get; } = failures ??= new EncoderFailureSet();
        public List<string> Encoders { get; } = [];
        public List<bool> HwDecode { get; } = [];
        public List<ExportPlan> Plans { get; } = [];
        public int ProbeCalls { get; private set; }
        public int DecodeCalls { get; private set; }
        public bool DecodeClean { get; init; } = true;
        public Func<string, bool>? ProbeValidForEncoder { get; init; }
        public Func<string, bool>? DecodeCleanForEncoder { get; init; }

        // The 4-byte fixture source is not video: report it as unprobeable (no stream copy).
        protected override Task<ProbeResult> ProbeSourceAsync(string filePath, CancellationToken ct) =>
            Task.FromResult(new ProbeResult { IsValid = false, ErrorMessage = "fixture" });

        protected override Task<FfmpegRunResult> RunFfmpegEncodeAsync(EncodeJob job, CancellationToken ct)
        {
            var outcome = outcomes[Encoders.Count];
            Encoders.Add(job.Encoder);
            HwDecode.Add(job.HwDecode && ExportStrategy.HwDecodeArgs(job.Encoder) != "");
            Plans.Add(job.Plan);
            File.WriteAllBytes(job.OutputPath, new byte[outcome.Bytes]);
            cancelAfterEncode?.Cancel();
            return Task.FromResult(new FfmpegRunResult(outcome.Success, outcome.Stderr));
        }

        protected override Task<ProbeResult> ProbeExportAsync(string filePath, CancellationToken ct)
        {
            ProbeCalls++;
            bool valid = ProbeValidForEncoder?.Invoke(Encoders[^1]) ?? true;
            return Task.FromResult(new ProbeResult {
                IsValid = valid, DurationSeconds = 10, VideoCodec = "h264", Width = 1920, Height = 1080,
                AudioTracks = [new AudioTrackInfo { Codec = "aac" }],
                ErrorMessage = valid ? "" : "synthetic invalid media"
            });
        }

        protected override Task<bool> VerifyFullDecodeAsync(string filePath, CancellationToken ct, double mediaSeconds = 0)
        {
            DecodeCalls++;
            return Task.FromResult(DecodeCleanForEncoder?.Invoke(Encoders[^1]) ?? DecodeClean);
        }
    }

    private sealed class ExportFixture : IDisposable
    {
        private readonly string _root = Path.Combine(Path.GetTempPath(), "flick-export-fallback-" + Guid.NewGuid().ToString("N"));
        public byte[] OriginalBytes { get; } = [1, 2, 3, 4];
        public AppSettings Settings { get; }
        public ClipMetadata Clip { get; }
        public ExportFixture()
        {
            Directory.CreateDirectory(_root);
            string source = Path.Combine(_root, "source.mkv");
            File.WriteAllBytes(source, OriginalBytes);
            Settings = AppSettings.CreateDefault();
            Settings.ExportsFolder = Path.Combine(_root, "Exports");
            Settings.DiscordTargetSizeMb = 2;
            Clip = new ClipMetadata {
                OriginalFilePath = source, DurationSeconds = 10, TrimEndSeconds = 10,
                Width = 1920, Height = 1080, AudioTracks = [new AudioTrackInfo { TrackIndex = 0, Codec = "aac" }]
            };
        }
        public void Dispose() => Directory.Delete(_root, recursive: true);
    }
}
