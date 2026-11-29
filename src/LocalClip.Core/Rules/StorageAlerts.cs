using System;
using System.Globalization;

namespace LocalClip.Core.Rules;

/// <summary>Low-disk banner rules and storage-cap units. Pure, so it is testable on any OS.</summary>
public static class StorageAlerts
{
    public const long BytesPerGb = 1024L * 1024 * 1024;
    public const long LowDiskThresholdBytes = 5 * BytesPerGb;
    public const int MinCapGb = 1;
    public const int MaxCapGb = 100_000;

    /// <summary>
    /// True when the clips drive has less than 5 GB free. An unknown drive (total 0,
    /// for example a disconnected or unreadable volume) never raises the banner.
    /// </summary>
    public static bool IsLowDisk(long freeBytes, long totalBytes) =>
        totalBytes > 0 && freeBytes >= 0 && freeBytes < LowDiskThresholdBytes;

    public static string FormatGb(long bytes) =>
        (Math.Max(0, bytes) / (double)BytesPerGb).ToString("0.#", CultureInfo.CurrentCulture);

    public static string LowDiskMessage(long freeBytes) =>
        $"Your clips drive is almost full ({FormatGb(freeBytes)} GB left).";

    public static bool IsValidCapGb(int gb) => gb is >= MinCapGb and <= MaxCapGb;

    public static long CapBytes(int gb) => Math.Clamp(gb, MinCapGb, MaxCapGb) * BytesPerGb;
}
