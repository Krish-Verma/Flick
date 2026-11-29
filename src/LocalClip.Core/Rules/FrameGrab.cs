using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;

namespace LocalClip.Core.Rules;

/// <summary>
/// "Save frame as PNG" (feature 14): FFmpeg grabs the frame at the playhead into the exports
/// folder as <c>{title}-frame-{mm-ss.fff}.png</c>.
/// </summary>
public static class FrameGrab
{
    public const int MaxTitleLength = 60;
    private const string Fallback = "Clip";
    // Windows' invalid file-name characters, fixed so the result is the same on every OS.
    private static readonly char[] Invalid = ['<', '>', ':', '"', '/', '\\', '|', '?', '*'];
    private static readonly HashSet<string> Reserved = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"
    };

    /// <summary>"Clutch 1v3-frame-00-12.400.png" for a frame at 12.4 s.</summary>
    public static string FileName(string? title, double seconds) =>
        $"{SafeTitle(title)}-frame-{Stamp(seconds)}.png";

    /// <summary>mm-ss.fff: total minutes (at least two digits), seconds, milliseconds.</summary>
    public static string Stamp(double seconds)
    {
        double safe = double.IsFinite(seconds) && seconds > 0 ? seconds : 0;
        long millis = (long)Math.Round(safe * 1000, MidpointRounding.AwayFromZero);
        long minutes = millis / 60_000;
        long secs = millis / 1000 % 60;
        long ms = millis % 1000;
        return string.Create(CultureInfo.InvariantCulture, $"{minutes:00}-{secs:00}.{ms:000}");
    }

    /// <summary>A title that is a valid Windows file name: invalid and control characters become
    /// '-', runs collapse, edges are trimmed, length is bounded and device names are avoided.</summary>
    public static string SafeTitle(string? title)
    {
        if (string.IsNullOrWhiteSpace(title)) return Fallback;
        var builder = new StringBuilder(title.Length);
        foreach (char c in title.Trim())
        {
            char next = char.IsControl(c) || Array.IndexOf(Invalid, c) >= 0 ? '-' : c;
            if (next == '-' && builder.Length > 0 && builder[^1] == '-') continue;
            builder.Append(next);
        }
        string safe = builder.ToString().Trim(' ', '.', '-');
        if (safe.Length > MaxTitleLength) safe = safe[..MaxTitleLength].TrimEnd(' ', '.', '-');
        if (safe.Length == 0) return Fallback;
        string stem = safe.Split('.')[0];
        return Reserved.Contains(stem) ? Fallback + "-" + safe : safe;
    }

    /// <summary>
    /// The first free path for <paramref name="fileName"/> in <paramref name="directory"/>:
    /// the name itself, then "name (2).png", "name (3).png" and so on.
    /// </summary>
    public static string UniquePath(string directory, string fileName, Func<string, bool> exists)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        ArgumentException.ThrowIfNullOrWhiteSpace(fileName);
        ArgumentNullException.ThrowIfNull(exists);
        string candidate = Path.Combine(directory, fileName);
        if (!exists(candidate)) return candidate;
        string stem = Path.GetFileNameWithoutExtension(fileName), extension = Path.GetExtension(fileName);
        for (int n = 2; n < 10_000; n++)
        {
            candidate = Path.Combine(directory, $"{stem} ({n}){extension}");
            if (!exists(candidate)) return candidate;
        }
        throw new IOException("Too many frames with this name. Choose another folder.");
    }

    /// <summary>
    /// One PNG frame at <paramref name="seconds"/>. Input seeking decodes from the previous key
    /// frame to the exact time; -n never overwrites; audio is ignored.
    /// </summary>
    public static IReadOnlyList<string> FfmpegArguments(string input, double seconds, string output)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(input);
        ArgumentException.ThrowIfNullOrWhiteSpace(output);
        double safe = double.IsFinite(seconds) && seconds > 0 ? seconds : 0;
        return new[]
        {
            "-hide_banner", "-loglevel", "error", "-nostats", "-n",
            "-ss", safe.ToString("F3", CultureInfo.InvariantCulture), "-i", input,
            "-map", "0:v:0", "-frames:v", "1", "-an", "-update", "1",
            "-c:v", "png", output
        };
    }
}
