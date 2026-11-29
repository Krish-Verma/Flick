using System;
using System.Collections.Generic;
using System.Linq;

namespace LocalClip.Core.Rules;

public class BitrateBudget
{
    public long TargetBytes { get; set; }
    public long MarginBytes { get; set; }
    public long AvailableBytes { get; set; }
    public int AudioBitrateBps { get; set; }
    public int VideoBitrateBps { get; set; }
    public int RecommendedWidth { get; set; }
    public int RecommendedHeight { get; set; }
    public int RetryCount { get; set; }
    public string AspectPreset { get; set; } = ExportAspectPresets.Original;
}

/// <summary>
/// Up-front feasibility plan for a size-capped share export. Width/Height are
/// the target frame (aspect preserved, never upscaled); Reason is empty when feasible.
/// </summary>
public sealed record ExportPlan(bool Feasible, int Width, int Height, int Fps, int VideoBps, int AudioBps,
    string Reason);

public static class BitrateBudgetCalculator
{
    public const long BYTES_PER_MB = 1_000_000L;
    public const long BYTES_PER_MIB = 1_048_576L;

    public const int VIDEO_RATE_FLOOR_BPS = 500_000;    // 500 kbps floor
    public const int VIDEO_RATE_CEILING_BPS = 40_000_000; // Bound pathological short/high-cap exports
    public const int AUDIO_RATE_FLOOR_BPS = 64_000;     // 64 kbps floor
    public const int AUDIO_RATE_DEFAULT_BPS = 128_000;  // 128 kbps standard

    public static long TargetMbToBytes(int targetMb)
    {
        return targetMb * BYTES_PER_MB;
    }

    public static long ComputeMarginBytes(long targetBytes)
    {
        // Margin: at least the larger of 5% of the cap or 256 KiB
        long fivePercent = (long)(targetBytes * 0.05);
        long min256KiB = 256L * 1024L;
        return Math.Max(fivePercent, min256KiB);
    }

    public static BitrateBudget Calculate(
        int targetMb,
        double durationSeconds,
        int sourceWidth = 1920,
        int sourceHeight = 1080,
        int retryAttempt = 0,
        long previousOvershootBytes = 0)
    {
        if (durationSeconds <= 0.01) durationSeconds = 0.01;

        long targetBytes = TargetMbToBytes(targetMb);
        long baseMargin = ComputeMarginBytes(targetBytes);

        // If retrying due to overshoot, subtract additional penalty based on overshoot + 5%
        long totalMargin = baseMargin;
        if (retryAttempt > 0 && previousOvershootBytes > 0)
        {
            totalMargin += (long)(previousOvershootBytes * 1.15) + (retryAttempt * 256L * 1024L);
        }

        long availableBytes = Math.Max(targetBytes - totalMargin, targetBytes / 2);

        // Compute total bits available
        double totalBits = availableBytes * 8.0;
        double totalBps = totalBits / durationSeconds;

        int audioBps = AUDIO_RATE_DEFAULT_BPS;
        if (totalBps < 1_200_000)
        {
            // Lower audio bitrate for very constrained budgets
            audioBps = 96_000;
        }
        if (totalBps < 800_000)
        {
            audioBps = AUDIO_RATE_FLOOR_BPS;
        }

        // Casting a huge double directly to int can wrap on short trims with
        // a large custom cap. Bound the requested encoder rate before casting.
        int videoBps = (int)Math.Clamp(totalBps - audioBps,
            VIDEO_RATE_FLOOR_BPS, VIDEO_RATE_CEILING_BPS);

        // Recommend resolution downscaling if bitrate is too low for 1080p
        int recWidth = sourceWidth;
        int recHeight = sourceHeight;

        if (videoBps < 1_800_000 && sourceHeight >= 1080)
        {
            recWidth = 1280;
            recHeight = 720;
        }
        if (videoBps < 800_000 && sourceHeight >= 720)
        {
            recWidth = 854;
            recHeight = 480;
        }

        return new BitrateBudget
        {
            TargetBytes = targetBytes,
            MarginBytes = totalMargin,
            AvailableBytes = availableBytes,
            AudioBitrateBps = audioBps,
            VideoBitrateBps = videoBps,
            RecommendedWidth = recWidth,
            RecommendedHeight = recHeight,
            RetryCount = retryAttempt
        };
    }

    // ---- Feasibility planning (Flick 1.1) --------------------------------

    public const int PLAN_BUDGET_PERCENT = 95;                // Budget 95% of the cap
    public const int PLAN_FPS_DROP_BELOW_BPS = 2_500_000;     // Drop to 30 FPS under 2.5 Mbps video
    public const int PLAN_LOW_AUDIO_BELOW_BPS = 800_000;      // 64 kbps audio under 800 kbps total
    public const int PLAN_REDUCED_FPS = 30;
    private static readonly int[] LadderShortSides = { 1080, 720, 540, 360 };

    /// <summary>Lowest video bitrate a rung may use: 500 kbps at 720 and above, 250 at 540, 150 at 360.</summary>
    public static int VideoFloorFor(int shortSide) =>
        shortSide >= 720 ? 500_000 : shortSide >= 540 ? 250_000 : 150_000;

    /// <summary>
    /// Video bitrate a rung needs to look good: 1.8 Mbps at 1080 (scaled by pixel count above
    /// 1080, so 1440p needs ~3.2 Mbps), 0.9 at 720, 0.45 at 540, and the floor at 360.
    /// Floors decide feasibility; these thresholds decide which feasible rung to prefer.
    /// </summary>
    public static int QualityThresholdFor(int width, int height)
    {
        int shortSide = Math.Min(width, height);
        if (shortSide > 1080)
            return (int)Math.Round(1_800_000.0 * ((double)width * height) / (1920.0 * 1080.0));
        if (shortSide >= 1080) return 1_800_000;
        if (shortSide >= 720) return 900_000;
        if (shortSide >= 540) return 450_000;
        return VideoFloorFor(shortSide);
    }

    public static string TooLongReason(int targetMb) =>
        $"Too long for {targetMb} MB. Trim it or pick a bigger size.";

    /// <summary>
    /// Chooses resolution, FPS and bitrates that fit <paramref name="targetMb"/> before any
    /// encoding starts. Ladder: source, 1080, 720, 540, 360 (short side, never upscaling). The
    /// highest rung whose quality threshold the video bitrate meets wins; failing that, the lowest
    /// rung that clears its feasibility floor. Infeasible when no rung clears its floor.
    /// </summary>
    public static ExportPlan PlanForTarget(double durationSec, int targetMb, int srcW, int srcH, int srcFps)
    {
        if (!double.IsFinite(durationSec) || durationSec <= 0.01) durationSec = 0.01;
        (srcW, srcH, srcFps) = NormalizeSource(srcW, srcH, srcFps);

        long budgetBytes = Math.Max(0, TargetMbToBytes(targetMb)) * PLAN_BUDGET_PERCENT / 100;
        double totalBps = budgetBytes * 8.0 / durationSec;
        int audioBps = totalBps < PLAN_LOW_AUDIO_BELOW_BPS ? AUDIO_RATE_FLOOR_BPS : AUDIO_RATE_DEFAULT_BPS;
        int videoBps = (int)Math.Clamp(totalBps - audioBps, 0, VIDEO_RATE_CEILING_BPS);
        return PlanOnLadder(Ladder(srcW, srcH), videoBps, audioBps, srcFps, targetMb);
    }

    /// <summary>
    /// Safety net after an encoder overshoots the cap: lowers the video bitrate by at least
    /// 10% (proportionally more for a large overshoot) and re-runs the rung selection on the
    /// current rung and those below it, so it steps down for quality or feasibility. Never steps up.
    /// </summary>
    public static ExportPlan StepDownAfterOvershoot(ExportPlan current, long outputBytes, long capBytes,
        int srcW, int srcH)
    {
        (srcW, srcH, _) = NormalizeSource(srcW, srcH, current.Fps);
        int targetMb = (int)Math.Max(0, capBytes / BYTES_PER_MB);
        double factor = 0.9;
        if (outputBytes > 0 && capBytes > 0)
            factor = Math.Min(factor, capBytes * (PLAN_BUDGET_PERCENT / 100.0) / outputBytes);
        int videoBps = (int)Math.Max(0, current.VideoBps * factor);
        int currentShort = Math.Min(current.Width, current.Height);
        var rungs = Ladder(srcW, srcH).Where(r => Math.Min(r.Width, r.Height) <= currentShort).ToList();
        if (rungs.Count == 0) rungs = Ladder(srcW, srcH);
        return PlanOnLadder(rungs, videoBps, current.AudioBps, current.Fps, targetMb);
    }

    private static ExportPlan PlanOnLadder(IReadOnlyList<(int Width, int Height)> rungs, int videoBps,
        int audioBps, int srcFps, int targetMb)
    {
        int fps = videoBps < PLAN_FPS_DROP_BELOW_BPS ? Math.Min(srcFps, PLAN_REDUCED_FPS) : srcFps;
        // Highest rung that looks good at this bitrate.
        foreach (var (w, h) in rungs)
        {
            if (videoBps >= QualityThresholdFor(w, h))
                return new ExportPlan(true, w, h, fps, videoBps, audioBps, "");
        }
        // Otherwise the lowest rung that is still feasible.
        for (int i = rungs.Count - 1; i >= 0; i--)
        {
            var (w, h) = rungs[i];
            if (videoBps >= VideoFloorFor(Math.Min(w, h)))
                return new ExportPlan(true, w, h, fps, videoBps, audioBps, "");
        }
        var lowest = rungs[^1];
        return new ExportPlan(false, lowest.Width, lowest.Height, fps, videoBps, audioBps,
            TooLongReason(targetMb));
    }

    private static (int W, int H, int Fps) NormalizeSource(int w, int h, int fps)
    {
        if (w <= 0 || h <= 0) { w = 1920; h = 1080; }
        if (fps <= 0) fps = 60;
        return (w, h, fps);
    }

    /// <summary>Source frame, then each standard rung below the source's short side.</summary>
    private static List<(int Width, int Height)> Ladder(int srcW, int srcH)
    {
        int shortSide = Math.Min(srcW, srcH), longSide = Math.Max(srcW, srcH);
        bool landscape = srcW >= srcH;
        var rungs = new List<(int, int)> { (srcW, srcH) };
        foreach (int rung in LadderShortSides)
        {
            if (rung >= shortSide) continue;
            int scaledLong = (int)Math.Round(longSide * (double)rung / shortSide / 2.0) * 2;
            rungs.Add(landscape ? (scaledLong, rung) : (rung, scaledLong));
        }
        return rungs;
    }
}
