using LocalClip.Core.Media;
using LocalClip.Core.Models;
using LocalClip.Core.Rules;

namespace LocalClip.Core.Tests;

public class ExportPlanningTests
{
    // ---- PlanForTarget -------------------------------------------------

    [Fact]
    public void PlanForTarget_ShortClip_KeepsSource()
    {
        var plan = BitrateBudgetCalculator.PlanForTarget(30, 20, 1920, 1080, 60);
        Assert.True(plan.Feasible, plan.Reason);
        Assert.Equal(1080, plan.Height);
        Assert.Equal(1920, plan.Width);
        Assert.Equal(60, plan.Fps);
        Assert.Equal(128_000, plan.AudioBps);
        Assert.Equal("", plan.Reason);
    }

    [Fact]
    public void PlanForTarget_LongClip_StepsDown()
    {
        var plan = BitrateBudgetCalculator.PlanForTarget(150, 10, 1920, 1080, 60);
        Assert.True(plan.Feasible, plan.Reason);
        Assert.True(plan.Height <= 540, $"Height {plan.Height}");
        Assert.Equal(30, plan.Fps);
        Assert.Equal(64_000, plan.AudioBps);
        // ~443 kbps video is just under 540's 450 kbps quality threshold.
        Assert.Equal(360, plan.Height);
    }

    [Fact]
    public void PlanForTarget_PrefersLowerRungForQuality()
    {
        // 10 MB over 60 s: ~1.14 Mbps video. That clears 1080's 500 kbps floor
        // but not its 1.8 Mbps quality threshold; 720 needs 0.9 Mbps.
        var plan = BitrateBudgetCalculator.PlanForTarget(60, 10, 1920, 1080, 60);
        Assert.True(plan.Feasible, plan.Reason);
        Assert.True(plan.Height <= 720, $"Height {plan.Height}");
        Assert.Equal((1280, 720), (plan.Width, plan.Height));
    }

    [Theory]
    [InlineData(1920, 1080, 1_800_000)]
    [InlineData(1280, 720, 900_000)]
    [InlineData(960, 540, 450_000)]
    [InlineData(640, 360, 150_000)]
    public void QualityThreshold_MatchesTheRuling(int w, int h, int expected)
    {
        Assert.Equal(expected, BitrateBudgetCalculator.QualityThresholdFor(w, h));
    }

    [Fact]
    public void QualityThreshold_AboveTenEightyScalesByPixels()
    {
        Assert.InRange(BitrateBudgetCalculator.QualityThresholdFor(2560, 1440), 3_150_000, 3_250_000);
        Assert.InRange(BitrateBudgetCalculator.QualityThresholdFor(3840, 2160), 7_150_000, 7_250_000);
        // A source at 1440 with 3.5 Mbps video stays at source.
        var qhd = BitrateBudgetCalculator.PlanForTarget(20, 10, 2560, 1440, 60);
        Assert.Equal((2560, 1440), (qhd.Width, qhd.Height));
    }

    [Fact]
    public void PlanForTarget_InfeasibleTrim_FailsFastWithReason()
    {
        var plan = BitrateBudgetCalculator.PlanForTarget(600, 10, 1920, 1080, 60);
        Assert.False(plan.Feasible);
        Assert.StartsWith("Too long for 10 MB", plan.Reason);
        Assert.Equal("Too long for 10 MB. Trim it or pick a bigger size.", plan.Reason);
    }

    [Fact]
    public void PlanForTarget_BudgetsNinetyFivePercentOfTheCap()
    {
        var plan = BitrateBudgetCalculator.PlanForTarget(10, 10, 1920, 1080, 60);
        // 10 MB * 0.95 * 8 bits / 10 s = 7.6 Mbps total.
        Assert.Equal(7_600_000, plan.VideoBps + plan.AudioBps);
    }

    [Fact]
    public void PlanForTarget_NeverUpscalesAndKeepsAspect()
    {
        var small = BitrateBudgetCalculator.PlanForTarget(10, 50, 1280, 720, 30);
        Assert.Equal((1280, 720, 30), (small.Width, small.Height, small.Fps));

        // 2560x1440 at ~0.89 Mbps: under 1440's 3.2, 1080's 1.8 and 720's 0.9 Mbps quality
        // thresholds, so it lands at 540 even though every floor fits.
        var qhd = BitrateBudgetCalculator.PlanForTarget(60, 8, 2560, 1440, 60);
        Assert.True(qhd.Feasible);
        Assert.Equal((960, 540), (qhd.Width, qhd.Height));

        // Portrait: the ladder applies to the short side.
        var portrait = BitrateBudgetCalculator.PlanForTarget(150, 10, 1080, 1920, 60);
        Assert.True(portrait.Feasible);
        Assert.Equal((360, 640), (portrait.Width, portrait.Height));
        Assert.True(portrait.Height > portrait.Width);
        Assert.Equal(0, portrait.Width % 2);
        Assert.Equal(0, portrait.Height % 2);
    }

    [Fact]
    public void PlanForTarget_DropsFpsOnlyUnderTwoPointFiveMbps()
    {
        Assert.Equal(60, BitrateBudgetCalculator.PlanForTarget(20, 10, 1920, 1080, 60).Fps);  // 3.7 Mbps
        Assert.Equal(30, BitrateBudgetCalculator.PlanForTarget(40, 10, 1920, 1080, 60).Fps);  // 1.9 Mbps
        Assert.Equal(24, BitrateBudgetCalculator.PlanForTarget(40, 10, 1920, 1080, 24).Fps);  // never raises
    }

    [Fact]
    public void PlanForTarget_UsesThreeSixtyFloorBeforeGivingUp()
    {
        // 10 MB over 400 s: 190 kbps total, 126 kbps video: below the 150 kbps floor.
        Assert.False(BitrateBudgetCalculator.PlanForTarget(400, 10, 1920, 1080, 60).Feasible);
        // 10 MB over 300 s: 253 kbps total, 189 kbps video: fits 360.
        var plan = BitrateBudgetCalculator.PlanForTarget(300, 10, 1920, 1080, 60);
        Assert.True(plan.Feasible);
        Assert.Equal((640, 360), (plan.Width, plan.Height));
    }

    [Fact]
    public void StepDownAfterOvershoot_LowersBitrateByAtLeastTenPercent()
    {
        var plan = BitrateBudgetCalculator.PlanForTarget(30, 20, 1920, 1080, 60);
        var next = BitrateBudgetCalculator.StepDownAfterOvershoot(plan, 20_100_000, 20_000_000, 1920, 1080);
        Assert.True(next.Feasible);
        Assert.True(next.VideoBps <= plan.VideoBps * 0.9 + 1);
        var big = BitrateBudgetCalculator.StepDownAfterOvershoot(plan, 40_000_000, 20_000_000, 1920, 1080);
        Assert.True(big.VideoBps < plan.VideoBps * 0.5);
    }

    [Fact]
    public void StepDownAfterOvershoot_StepsDownTheLadderForQuality()
    {
        var plan = new ExportPlan(true, 1280, 720, 30, 1_000_000, 64_000, "");
        // ~864 kbps after the overshoot: under 720's 0.9 Mbps quality threshold, so 540.
        var next = BitrateBudgetCalculator.StepDownAfterOvershoot(plan, 11_000_000, 10_000_000, 1920, 1080);
        Assert.True(next.Feasible);
        Assert.Equal(540, next.Height);
        // Never steps back up, even when the bitrate would allow 1080.
        var low = new ExportPlan(true, 960, 540, 30, 9_000_000, 128_000, "");
        Assert.Equal(540, BitrateBudgetCalculator.StepDownAfterOvershoot(low, 11_000_000, 10_000_000, 1920, 1080).Height);
        var last = new ExportPlan(true, 640, 360, 30, 155_000, 64_000, "");
        var none = BitrateBudgetCalculator.StepDownAfterOvershoot(last, 11_000_000, 10_000_000, 1920, 1080);
        Assert.False(none.Feasible);
        Assert.StartsWith("Too long for 10 MB", none.Reason);
    }

    // ---- ExportStrategy ------------------------------------------------

    [Theory]
    [InlineData("h264_texture_amf", "h264_amf")]
    [InlineData("h264_fallback_amf", "h264_amf")]
    [InlineData("obs_qsv11_v2", "h264_qsv")]
    [InlineData("obs_qsv11_soft", "h264_qsv")]
    [InlineData("obs_nvenc_h264_tex", "h264_nvenc")]
    [InlineData("jim_nvenc", "h264_nvenc")]
    [InlineData("ffmpeg_nvenc", "h264_nvenc")]
    [InlineData("obs_x264", "libx264")]
    public void ChooseEncoder_MapsAmfAndQsv(string captureId, string expected)
    {
        Assert.Equal(expected, ExportStrategy.ChooseEncoder(captureId, Array.Empty<string>()));
    }

    [Fact]
    public void ChooseEncoder_SkipsFailed()
    {
        Assert.Equal("h264_nvenc", ExportStrategy.ChooseEncoder(null, []));
        Assert.Equal("h264_nvenc", ExportStrategy.ChooseEncoder("something_new", []));
        Assert.Equal("h264_amf", ExportStrategy.ChooseEncoder(null, ["h264_nvenc"]));
        Assert.Equal("h264_qsv", ExportStrategy.ChooseEncoder(null, ["h264_nvenc", "h264_amf"]));
        Assert.Equal("libx264", ExportStrategy.ChooseEncoder(null, ["h264_nvenc", "h264_amf", "h264_qsv"]));
        // A failed capture encoder falls through the ladder in order.
        Assert.Equal("h264_nvenc", ExportStrategy.ChooseEncoder("h264_texture_amf", ["h264_amf"]));
        Assert.Equal("h264_qsv", ExportStrategy.ChooseEncoder("obs_qsv11_v2", ["h264_nvenc"]));
    }

    [Fact]
    public void CanStreamCopy_TrueWhenUnderCap()
    {
        // 100 MB over 120 s, trimmed to 20 s: ~16.7 MB, under 0.95 * 20 MB.
        Assert.True(ExportStrategy.CanStreamCopy("h264", 20, 120, 100_000_000, 20));
        Assert.True(ExportStrategy.CanStreamCopy("H264", 20, 120, 100_000_000, 20));
        // ~25 MB is over the cap.
        Assert.False(ExportStrategy.CanStreamCopy("h264", 30, 120, 100_000_000, 20));
        // Exactly 95% fits.
        Assert.True(ExportStrategy.CanStreamCopy("h264", 19, 20, 20_000_000, 20));
        Assert.False(ExportStrategy.CanStreamCopy("h264", 19, 20, 20_000_002, 20));
        Assert.False(ExportStrategy.CanStreamCopy("h264", 0, 100, 1_000, 10));
        Assert.False(ExportStrategy.CanStreamCopy("h264", 10, 0, 1_000, 10));
    }

    [Fact]
    public void CanStreamCopy_FalseForHevc()
    {
        Assert.False(ExportStrategy.CanStreamCopy("hevc", 20, 120, 1_000_000, 20));
        Assert.False(ExportStrategy.CanStreamCopy("av1", 20, 120, 1_000_000, 20));
        Assert.False(ExportStrategy.CanStreamCopy("", 20, 120, 1_000_000, 20));
    }

    [Theory]
    [InlineData("yuv420p", 1920, 1080, true)]
    [InlineData("yuvj420p", 1280, 720, true)]
    [InlineData("yuv444p", 1920, 1080, false)]
    [InlineData("yuv420p10le", 1920, 1080, false)]
    [InlineData("", 1920, 1080, false)]
    [InlineData("yuv420p", 641, 359, false)]
    public void IsShareSafeVideo_RequiresEightBit420AndEvenSize(string pixFmt, int w, int h, bool expected)
    {
        Assert.Equal(expected, ExportStrategy.IsShareSafeVideo(pixFmt, w, h));
    }

    [Theory]
    [InlineData("[h264_nvenc @ 000001] Cannot load nvEncodeAPI64.dll")]
    [InlineData("[h264_nvenc @ 0x1] OpenEncodeSessionEx failed: unsupported device (2): (no details)")]
    [InlineData("[h264_nvenc @ 0x1] No capable devices found")]
    [InlineData("[h264_nvenc @ 0x1] No NVENC capable devices found")]
    [InlineData("[h264_amf @ 0x1] DLL amfrt64.dll failed to open")]
    [InlineData("Error while opening encoder for output stream #0:0 - maybe incorrect parameters such as bit_rate, rate, width or height")]
    [InlineData("[vost#0:0/h264_qsv @ 0x1] Could not open encoder before EOF")]
    [InlineData("[h264_qsv @ 0x1] Selected ratecontrol mode is not supported by the QSV runtime.")]
    [InlineData("ERROR WHILE OPENING ENCODER")]
    [InlineData("[h264_qsv @ 0x1] Error creating a MFX session: -9.")]
    public void IsEncoderInitFailure_RecognisesEncoderSetupErrors(string stderr)
    {
        Assert.True(ExportStrategy.IsEncoderInitFailure(stderr));
    }

    [Theory]
    [InlineData("")]
    [InlineData("[matroska,webm @ 0x1] Invalid EBML header\nsource.mkv: Invalid data found when processing input")]
    [InlineData("[aac @ 0x1] Channel layout not supported for this filter graph")]
    [InlineData("Stream specifier ':a:3' in filtergraph description matches no streams.")]
    public void IsEncoderInitFailure_IgnoresInputAndFilterErrors(string stderr)
    {
        Assert.False(ExportStrategy.IsEncoderInitFailure(stderr.Replace("\\n", "\n")));
    }

    [Theory]
    [InlineData("d3d11va hwaccel requested for input stream #0:0, but cannot be initialized.")]
    [InlineData("Device creation failed: -1313558101.")]
    [InlineData("Device setup failed for decoder on input stream #0:0 : Generic error in an external library")]
    [InlineData("[h264 @ 0x1] Failed setup for format d3d11: hwaccel initialisation returned error.")]
    public void IsGpuDecodeSetupFailure_RecognisesDecodeDeviceErrors(string stderr)
    {
        Assert.True(ExportStrategy.IsGpuDecodeSetupFailure(stderr));
    }

    [Theory]
    [InlineData("")]
    [InlineData("[h264_amf @ 0x1] DLL amfrt64.dll failed to open")]
    [InlineData("source.mkv: Invalid data found when processing input")]
    public void IsGpuDecodeSetupFailure_IgnoresEncoderAndInputErrors(string stderr)
    {
        Assert.False(ExportStrategy.IsGpuDecodeSetupFailure(stderr));
    }

    [Theory]
    // The encoder cannot start: no retry without GPU decode, whichever run it was.
    [InlineData("Cannot load nvcuda.dll", true, HardwareFailureAction.MarkEncoderFailed)]
    [InlineData("[h264_amf @ 0x1] DLL amfrt64.dll failed to open", false, HardwareFailureAction.MarkEncoderFailed)]
    // GPU decode may be the problem: retry once without it.
    [InlineData("d3d11va hwaccel requested for input stream #0:0, but cannot be initialized.", true, HardwareFailureAction.RetryWithoutGpuDecode)]
    [InlineData("Invalid data found when processing input", true, HardwareFailureAction.RetryWithoutGpuDecode)]
    // Unclassified, and GPU decode was already off.
    [InlineData("Invalid data found when processing input", false, HardwareFailureAction.SkipEncoderForThisExport)]
    [InlineData("", false, HardwareFailureAction.SkipEncoderForThisExport)]
    public void ClassifyHardwareFailure_SkipsPointlessRetries(string stderr, bool usedGpuDecode, HardwareFailureAction expected)
    {
        Assert.Equal(expected, ExportStrategy.ClassifyHardwareFailure(stderr, usedGpuDecode));
    }

    [Theory]
    [InlineData(2_050_000, 3_000_000, 3.02, 3.0, true)]
    [InlineData(2_050_000, 3_000_000, 3.45, 3.0, true)]
    // The trim did not start on a keyframe: the copy carries the earlier video and runs long.
    [InlineData(2_050_000, 3_000_000, 7.0, 2.0, false)]
    [InlineData(3_000_001, 3_000_000, 3.0, 3.0, false)]
    [InlineData(0, 3_000_000, 3.0, 3.0, false)]
    [InlineData(2_050_000, 3_000_000, double.NaN, 3.0, false)]
    public void IsAcceptableStreamCopy_RequiresCapAndTrimDuration(long bytes, long cap, double copied, double requested, bool expected)
    {
        Assert.Equal(expected, ExportStrategy.IsAcceptableStreamCopy(bytes, cap, copied, requested));
    }

    [Fact]
    public void CanStreamCopy_DeclinesWhenTheTrimsShareOfTheSourceExceedsTheCap()
    {
        // The real-media fixture: 6,965,001 bytes over 8 s (5.42 MB H.264 + two PCM tracks).
        // Its first 3 s hold 2,015,938 bytes of video alone, over a 2 MB cap, so no copy is tried.
        Assert.False(ExportStrategy.CanStreamCopy("h264", 3, 8, 6_965_001, 2));
        // At 3 MB the same trim qualifies, and the copy (about 2.05 MB) fits.
        Assert.True(ExportStrategy.CanStreamCopy("h264", 3, 8, 6_965_001, 3));
    }

    [Theory]
    [InlineData("h264_nvenc", "-hwaccel cuda")]
    [InlineData("h264_amf", "-hwaccel d3d11va")]
    [InlineData("h264_qsv", "-hwaccel d3d11va")]
    [InlineData("libx264", "")]
    public void HwDecodeArgs_MatchEncoder(string encoder, string expected)
    {
        Assert.Equal(expected, ExportStrategy.HwDecodeArgs(encoder));
    }

    [Fact]
    public void EncoderFailureSet_RemembersFailures()
    {
        var set = new EncoderFailureSet();
        set.Add("h264_nvenc");
        Assert.True(set.Contains("h264_nvenc"));
        Assert.Contains("h264_nvenc", set.Snapshot());
        set.Add("h264_amf");
        set.Remove("h264_nvenc");
        Assert.Equal(new[] { "h264_amf" }, set.Snapshot());
        set.Clear();
        Assert.Empty(set.Snapshot());
    }

    // ---- FFmpeg argument builders ---------------------------------------

    [Fact]
    public void BuildEncodeArguments_PutsHardwareDecodeAndSeekBeforeInput()
    {
        var plan = new ExportPlan(true, 1280, 720, 30, 2_000_000, 128_000, "");
        var args = ClipExporter.BuildEncodeArguments(new EncodeJob("in.mkv", "out.mp4", 4.25, 2.5, plan,
            "[0:a:1]volume=1.00,alimiter=limit=0.98[outa]", "h264_nvenc", LimitFps: true)).ToList();
        int input = args.IndexOf("-i");
        Assert.Equal("in.mkv", args[input + 1]);
        Assert.True(args.IndexOf("-hwaccel") < input);
        Assert.Equal("cuda", args[args.IndexOf("-hwaccel") + 1]);
        Assert.True(args.IndexOf("-ss") < input);
        Assert.Equal("4.250", args[args.IndexOf("-ss") + 1]);
        Assert.Equal("h264_nvenc", args[args.IndexOf("-c:v") + 1]);
        string graph = args[args.IndexOf("-filter_complex") + 1];
        Assert.StartsWith("[0:v]fps=30,scale=1280:720:", graph);
        Assert.Contains("[outa]", graph);
        Assert.Equal("2000000", args[args.IndexOf("-b:v") + 1]);
        Assert.Equal("128000", args[args.IndexOf("-b:a") + 1]);
        Assert.Contains("+faststart", args);
        Assert.Equal("out.mp4", args[^1]);
    }

    [Fact]
    public void BuildEncodeArguments_CpuHasNoHardwareDecodeOrFpsFilterWhenNotLimited()
    {
        var plan = new ExportPlan(true, 1920, 1080, 60, 6_000_000, 128_000, "");
        var args = ClipExporter.BuildEncodeArguments(new EncodeJob("in.mkv", "out.mp4", 0, 10, plan,
            "anullsrc=r=48000:cl=stereo[outa]", "libx264", LimitFps: false)).ToList();
        Assert.DoesNotContain("-hwaccel", args);
        Assert.Equal("libx264", args[args.IndexOf("-c:v") + 1]);
        Assert.DoesNotContain("fps=", args[args.IndexOf("-filter_complex") + 1]);
    }

    [Fact]
    public void BuildEncodeArguments_RetryWithoutHardwareDecodeDropsHwaccel()
    {
        var plan = new ExportPlan(true, 1280, 720, 30, 2_000_000, 128_000, "");
        var args = ClipExporter.BuildEncodeArguments(new EncodeJob("in.mkv", "out.mp4", 0, 10, plan,
            "anullsrc=r=48000:cl=stereo[outa]", "h264_nvenc", LimitFps: false, HwDecode: false));
        Assert.DoesNotContain("-hwaccel", args);
        Assert.Contains("h264_nvenc", args);
    }

    [Fact]
    public void BuildStreamCopyArguments_CopiesVideoAndReencodesOnlyTheMix()
    {
        var args = ClipExporter.BuildStreamCopyArguments(new StreamCopyJob("in.mkv", "out.mp4", 3, 12,
            "[0:a:1]volume=1.00,alimiter=limit=0.98[outa]", 128_000)).ToList();
        int input = args.IndexOf("-i");
        Assert.True(args.IndexOf("-ss") < input);
        Assert.Equal("3.000", args[args.IndexOf("-ss") + 1]);
        Assert.Equal("copy", args[args.IndexOf("-c:v") + 1]);
        Assert.Equal("aac", args[args.IndexOf("-c:a") + 1]);
        Assert.Equal("0:v:0", args[args.IndexOf("-map") + 1]);
        Assert.Contains("[outa]", args);
        Assert.Contains("+faststart", args);
        Assert.Equal("12.000", args[args.LastIndexOf("-t") + 1]);
        Assert.Equal("out.mp4", args[^1]);
    }

    // ---- ExportForDiscordAsync orchestration (no real FFmpeg) ------------

    [Fact]
    public async Task Export_InfeasibleTrimFailsBeforeAnyFfmpegRun()
    {
        using var fixture = new PlanFixture(durationSeconds: 600, capMb: 10);
        var exporter = new PlanExporter();
        var result = await exporter.ExportForDiscordAsync(fixture.Clip, fixture.Settings);
        Assert.False(result.Success);
        Assert.Equal("Too long for 10 MB. Trim it or pick a bigger size.", result.ErrorMessage);
        Assert.Empty(exporter.Encoders);
        Assert.Equal(0, exporter.CopyCalls);
        Assert.Equal(0, result.AttemptsUsed);
    }

    [Fact]
    public async Task Export_AspectPresetNeverStreamCopiesAndEncodesThePaddedCanvas()
    {
        using var fixture = new PlanFixture(durationSeconds: 10, capMb: 10);
        fixture.Clip.ExportAspectPreset = ExportAspectPresets.Vertical9x16;
        var exporter = new PlanExporter { SourceCodec = "h264", CopyBytes = 200_000 };
        var result = await exporter.ExportForDiscordAsync(fixture.Clip, fixture.Settings);
        Assert.True(result.Success, result.ErrorMessage);
        Assert.Equal(0, exporter.CopyCalls);
        var job = Assert.Single(exporter.Jobs);
        Assert.Equal(ExportAspectPresets.Vertical9x16, job.AspectPreset);
        var (width, height) = ExportAspectPresets.Canvas(job.AspectPreset, job.Plan.Width, job.Plan.Height);
        string graph = ClipExporter.BuildEncodeArguments(job).SkipWhile(a => a != "-filter_complex").ElementAt(1);
        Assert.Contains($"pad={width}:{height}:", graph);
        Assert.EndsWith(".mp4", result.ExportFilePath);
    }

    [Fact]
    public async Task Export_StreamCopyUnderCapSkipsReencode()
    {
        using var fixture = new PlanFixture(durationSeconds: 10, capMb: 10);
        var exporter = new PlanExporter { SourceCodec = "h264", CopyBytes = 200_000 };
        var result = await exporter.ExportForDiscordAsync(fixture.Clip, fixture.Settings);
        Assert.True(result.Success, result.ErrorMessage);
        Assert.Equal(1, exporter.CopyCalls);
        Assert.Empty(exporter.Encoders);
        Assert.Equal(1, result.AttemptsUsed);
        Assert.Equal(200_000, new FileInfo(result.ExportFilePath).Length);
        Assert.Equal(1, exporter.DecodeCalls);
        Assert.Empty(Directory.EnumerateFiles(fixture.Settings.ExportsFolder, ".flick-export-*"));
    }

    [Fact]
    public async Task Export_HevcSourceIsNeverStreamCopied()
    {
        using var fixture = new PlanFixture(durationSeconds: 10, capMb: 10);
        var exporter = new PlanExporter { SourceCodec = "hevc" };
        var result = await exporter.ExportForDiscordAsync(fixture.Clip, fixture.Settings);
        Assert.True(result.Success, result.ErrorMessage);
        Assert.Equal(0, exporter.CopyCalls);
        Assert.Equal(new[] { "h264_nvenc" }, exporter.Encoders);
    }

    [Fact]
    public async Task Export_StreamCopyOverCapFallsBackToReencode()
    {
        using var fixture = new PlanFixture(durationSeconds: 10, capMb: 10);
        var exporter = new PlanExporter { SourceCodec = "h264", CopyBytes = 10_000_001 };
        var result = await exporter.ExportForDiscordAsync(fixture.Clip, fixture.Settings);
        Assert.True(result.Success, result.ErrorMessage);
        Assert.Equal(1, exporter.CopyCalls);
        Assert.Equal(new[] { "h264_nvenc" }, exporter.Encoders);
        Assert.Equal(2, result.AttemptsUsed);
    }

    [Fact]
    public async Task Export_StreamCopyErrorFallsBackToReencode()
    {
        using var fixture = new PlanFixture(durationSeconds: 10, capMb: 10);
        var exporter = new PlanExporter { SourceCodec = "h264", CopySucceeds = false };
        var result = await exporter.ExportForDiscordAsync(fixture.Clip, fixture.Settings);
        Assert.True(result.Success, result.ErrorMessage);
        Assert.Equal(1, exporter.CopyCalls);
        Assert.Equal(new[] { "h264_nvenc" }, exporter.Encoders);
    }

    [Fact]
    public async Task Export_StreamCopyWithStartOffKeyframeFallsBackToReencode()
    {
        using var fixture = new PlanFixture(durationSeconds: 10, capMb: 10);
        // The copied file runs 0.8 s long: the start was not on a keyframe within 0.5 s.
        var exporter = new PlanExporter { SourceCodec = "h264", CopyDurationError = 0.8 };
        var result = await exporter.ExportForDiscordAsync(fixture.Clip, fixture.Settings);
        Assert.True(result.Success, result.ErrorMessage);
        Assert.Equal(1, exporter.CopyCalls);
        Assert.Equal(new[] { "h264_nvenc" }, exporter.Encoders);
    }

    [Fact]
    public async Task Export_StreamCopyWithinHalfSecondIsAccepted()
    {
        using var fixture = new PlanFixture(durationSeconds: 10, capMb: 10);
        var exporter = new PlanExporter { SourceCodec = "h264", CopyDurationError = 0.4 };
        var result = await exporter.ExportForDiscordAsync(fixture.Clip, fixture.Settings);
        Assert.True(result.Success, result.ErrorMessage);
        Assert.Empty(exporter.Encoders);
    }

    [Fact]
    public async Task Export_StreamCopyTimeoutFallsBackToReencode()
    {
        using var fixture = new PlanFixture(durationSeconds: 10, capMb: 10);
        var exporter = new PlanExporter { SourceCodec = "h264", CopyTimesOut = true };
        var result = await exporter.ExportForDiscordAsync(fixture.Clip, fixture.Settings);
        Assert.True(result.Success, result.ErrorMessage);
        Assert.Equal(1, exporter.CopyCalls);
        Assert.Equal(new[] { "h264_nvenc" }, exporter.Encoders);
        Assert.Empty(Directory.EnumerateFiles(fixture.Settings.ExportsFolder, ".flick-export-*"));
    }

    [Fact]
    public async Task Export_CopyVerifyTimeoutFallsBackToReencode()
    {
        using var fixture = new PlanFixture(durationSeconds: 10, capMb: 10);
        var exporter = new PlanExporter { SourceCodec = "h264", CopyVerifyTimesOut = true };
        var result = await exporter.ExportForDiscordAsync(fixture.Clip, fixture.Settings);
        Assert.True(result.Success, result.ErrorMessage);
        Assert.Equal(new[] { "h264_nvenc" }, exporter.Encoders);
    }

    [Fact]
    public async Task Export_StreamCopyDisabledAlwaysReencodes()
    {
        using var fixture = new PlanFixture(durationSeconds: 10, capMb: 10);
        var exporter = new PlanExporter { SourceCodec = "h264", AllowStreamCopy = false };
        var result = await exporter.ExportForDiscordAsync(fixture.Clip, fixture.Settings);
        Assert.True(result.Success, result.ErrorMessage);
        Assert.Equal(0, exporter.CopyCalls);
        Assert.Equal(0, exporter.SourceProbeCalls);
    }

    [Fact]
    public async Task Export_PrefersTheCaptureEncoderAndRemembersFailures()
    {
        using var fixture = new PlanFixture(durationSeconds: 10, capMb: 10);
        var failures = new EncoderFailureSet();
        var first = new PlanExporter(failures) { PreferredCaptureEncoderId = "h264_texture_amf", FailEncoders = ["h264_amf"] };
        var result = await first.ExportForDiscordAsync(fixture.Clip, fixture.Settings);
        Assert.True(result.Success, result.ErrorMessage);
        // AMF fails to start (an init error), so it is not retried without GPU decode; NVENC runs.
        Assert.Equal(new[] { "h264_amf", "h264_nvenc" }, first.Encoders);
        Assert.Equal(new[] { true, true }, first.Jobs.Select(job => job.HwDecode));
        Assert.True(failures.Contains("h264_amf"));

        fixture.Clip.TrimStartSeconds = 1; // new fingerprint, so no cache reuse
        var second = new PlanExporter(failures) { PreferredCaptureEncoderId = "h264_texture_amf" };
        result = await second.ExportForDiscordAsync(fixture.Clip, fixture.Settings);
        Assert.True(result.Success, result.ErrorMessage);
        Assert.Equal(new[] { "h264_nvenc" }, second.Encoders);
    }

    [Fact]
    public async Task Export_PassesThePlannedSizeAndHardwareDecodeToTheEncoder()
    {
        using var fixture = new PlanFixture(durationSeconds: 150, capMb: 10);
        var exporter = new PlanExporter();
        var result = await exporter.ExportForDiscordAsync(fixture.Clip, fixture.Settings);
        Assert.True(result.Success, result.ErrorMessage);
        var job = Assert.Single(exporter.Jobs);
        Assert.True(job.Plan.Height <= 540);
        Assert.True(job.LimitFps);
        Assert.Contains("-hwaccel", ClipExporter.BuildEncodeArguments(job));
    }

    [Fact]
    public async Task Export_CacheHitWithMatchingSizeSkipsFullDecode()
    {
        using var fixture = new PlanFixture(durationSeconds: 10, capMb: 10);
        var exporter = new PlanExporter();
        var first = await exporter.ExportForDiscordAsync(fixture.Clip, fixture.Settings);
        Assert.True(first.Success, first.ErrorMessage);
        fixture.Clip.ExportedFilePath = first.ExportFilePath;
        fixture.Clip.LastExportFingerprint = first.Fingerprint;
        fixture.Clip.ExportedFileSizeBytes = first.FileSizeBytes;
        fixture.Clip.IsExportReady = true;

        int decodes = exporter.DecodeCalls, probes = exporter.ProbeCalls;
        var reused = await exporter.ExportForDiscordAsync(fixture.Clip, fixture.Settings);
        Assert.True(reused.Success, reused.ErrorMessage);
        Assert.Equal(0, reused.AttemptsUsed);
        Assert.Equal(decodes, exporter.DecodeCalls);
        Assert.Equal(probes + 1, exporter.ProbeCalls);
    }

    [Fact]
    public async Task Export_CacheHitWithUnknownOrChangedSizeStillDecodes()
    {
        using var fixture = new PlanFixture(durationSeconds: 10, capMb: 10);
        var exporter = new PlanExporter();
        var first = await exporter.ExportForDiscordAsync(fixture.Clip, fixture.Settings);
        fixture.Clip.ExportedFilePath = first.ExportFilePath;
        fixture.Clip.LastExportFingerprint = first.Fingerprint;
        fixture.Clip.IsExportReady = true;

        fixture.Clip.ExportedFileSizeBytes = 0; // legacy index entry
        int decodes = exporter.DecodeCalls;
        var reused = await exporter.ExportForDiscordAsync(fixture.Clip, fixture.Settings);
        Assert.Equal(0, reused.AttemptsUsed);
        Assert.Equal(decodes + 1, exporter.DecodeCalls);

        fixture.Clip.ExportedFileSizeBytes = first.FileSizeBytes + 1;
        var mismatched = await exporter.ExportForDiscordAsync(fixture.Clip, fixture.Settings);
        Assert.Equal(0, mismatched.AttemptsUsed);
        Assert.Equal(decodes + 2, exporter.DecodeCalls);
    }

    private sealed class PlanExporter(EncoderFailureSet? failures = null)
        : ClipExporter(encoderFailures: failures ?? new EncoderFailureSet())
    {
        public string SourceCodec { get; init; } = "";
        public bool CopySucceeds { get; init; } = true;
        public bool CopyTimesOut { get; init; }
        public bool CopyVerifyTimesOut { get; init; }
        public int CopyBytes { get; init; } = 100_000;
        public double CopyDurationError { get; init; }
        public IReadOnlyCollection<string> FailEncoders { get; init; } = [];
        public List<string> Encoders { get; } = [];
        public List<EncodeJob> Jobs { get; } = [];
        public int CopyCalls { get; private set; }
        public int SourceProbeCalls { get; private set; }
        public int ProbeCalls { get; private set; }
        public int DecodeCalls { get; private set; }
        private readonly HashSet<string> _copied = new(StringComparer.OrdinalIgnoreCase);
        private double _requested;

        protected override Task<ProbeResult> ProbeSourceAsync(string filePath, CancellationToken ct)
        {
            SourceProbeCalls++;
            return Task.FromResult(new ProbeResult {
                IsValid = SourceCodec != "", VideoCodec = SourceCodec, PixelFormat = "yuv420p",
                Width = 1920, Height = 1080, Fps = 60, DurationSeconds = 600
            });
        }

        protected override Task<bool> RunFfmpegStreamCopyAsync(StreamCopyJob job, CancellationToken ct)
        {
            CopyCalls++;
            _requested = job.DurationSec;
            if (CopyTimesOut) throw new TimeoutException("The export timed out before FFmpeg finished copying.");
            File.WriteAllBytes(job.OutputPath, new byte[CopyBytes]);
            _copied.Add(job.OutputPath);
            return Task.FromResult(CopySucceeds);
        }

        protected override Task<FfmpegRunResult> RunFfmpegEncodeAsync(EncodeJob job, CancellationToken ct)
        {
            Encoders.Add(job.Encoder);
            Jobs.Add(job);
            _requested = job.DurationSec;
            _copied.Remove(job.OutputPath);
            bool ok = !FailEncoders.Contains(job.Encoder);
            File.WriteAllBytes(job.OutputPath, new byte[ok ? 100_000 : 64]);
            return Task.FromResult(new FfmpegRunResult(ok, ok ? "" : $"[{job.Encoder} @ 0x1] Cannot load runtime DLL"));
        }

        protected override Task<ProbeResult> ProbeExportAsync(string filePath, CancellationToken ct)
        {
            ProbeCalls++;
            double duration = _requested + (_copied.Contains(filePath) ? CopyDurationError : 0);
            // A re-encode produces the aspect preset's canvas; a copy keeps the source frame.
            var (width, height) = !_copied.Contains(filePath) && Jobs.Count > 0
                ? ExportAspectPresets.Canvas(Jobs[^1].AspectPreset, Jobs[^1].Plan.Width, Jobs[^1].Plan.Height)
                : (1920, 1080);
            return Task.FromResult(new ProbeResult {
                IsValid = true, DurationSeconds = duration, VideoCodec = "h264", Width = width, Height = height,
                AudioTracks = [new AudioTrackInfo { Codec = "aac" }]
            });
        }

        protected override Task<bool> VerifyFullDecodeAsync(string filePath, CancellationToken ct, double mediaSeconds = 0)
        {
            DecodeCalls++;
            if (CopyVerifyTimesOut && _copied.Contains(filePath))
                throw new TimeoutException("The export timed out while checking the finished file.");
            return Task.FromResult(true);
        }
    }

    private sealed class PlanFixture : IDisposable
    {
        private readonly string _root = Path.Combine(Path.GetTempPath(), "flick-export-plan-" + Guid.NewGuid().ToString("N"));
        public AppSettings Settings { get; }
        public ClipMetadata Clip { get; }
        public PlanFixture(double durationSeconds, int capMb)
        {
            Directory.CreateDirectory(_root);
            string source = Path.Combine(_root, "source.mkv");
            File.WriteAllBytes(source, [1, 2, 3, 4]);
            Settings = AppSettings.CreateDefault();
            Settings.ExportsFolder = Path.Combine(_root, "Exports");
            Settings.DiscordTargetSizeMb = capMb;
            Clip = new ClipMetadata {
                OriginalFilePath = source, DurationSeconds = durationSeconds, TrimEndSeconds = durationSeconds,
                Width = 1920, Height = 1080, Fps = 60,
                AudioTracks = [new AudioTrackInfo { TrackIndex = 0, Codec = "aac" }]
            };
        }
        public void Dispose() => Directory.Delete(_root, recursive: true);
    }
}
