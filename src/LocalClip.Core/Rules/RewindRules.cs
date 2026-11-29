using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;

namespace LocalClip.Core.Rules;

/// <summary>A file seen by the Rewind startup sweep.</summary>
public sealed record RewindFileInfo(string Path, DateTime LastWriteUtc);

/// <summary>
/// Rewind (spec 5.3, feature 8). The capture host snapshots the live buffer into
/// %LOCALAPPDATA%\LocalClip\rewind\Flick_{saveId}.mkv; while it moves the file it is named
/// *.mkv.rewind-part in the originals folder. "Keep selection" stream-copies the selection
/// into the originals folder and registers it as a normal clip; "Discard" deletes the snapshot.
/// </summary>
public static class RewindRules
{
    public const string PartExtension = ".rewind-part";
    /// <summary>A Keep selection copy that never finished (ClipExporter.StreamCopyTrimAsync's temp name).</summary>
    public const string KeepPartialExtension = ".mkv.partial";
    /// <summary>Within this much, a kept file counts as exactly the requested length.</summary>
    public const double KeepToleranceSeconds = 0.05;
    public const string SnapshotExtension = ".mkv";
    public static readonly TimeSpan MaxAge = TimeSpan.FromHours(24);

    /// <summary>The folder the capture host writes snapshots to (main.cpp rewind_directory()).</summary>
    public static string Folder(string localAppData)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(localAppData);
        return Path.Combine(localAppData, "LocalClip", "rewind");
    }

    /// <summary>Editor header: "Rewind · last 2:00".</summary>
    public static string Header(double snapshotSeconds) => "Rewind · last " + ClipDisplay.Duration(snapshotSeconds);

    /// <summary>
    /// Files the startup sweep deletes: every *.rewind-part (an interrupted move), and snapshots
    /// (.mkv) whose last write is more than 24 h ago. Other files are left alone, and so is
    /// <paramref name="keepPath"/> (a snapshot open in the editor).
    /// </summary>
    public static IReadOnlyList<string> SelectForSweep(IEnumerable<RewindFileInfo> files, DateTime nowUtc, string? keepPath = null)
    {
        ArgumentNullException.ThrowIfNull(files);
        var selected = new List<string>();
        foreach (var file in files)
        {
            if (file is null || string.IsNullOrWhiteSpace(file.Path)) continue;
            if (keepPath != null && string.Equals(file.Path, keepPath, StringComparison.OrdinalIgnoreCase)) continue;
            if (file.Path.EndsWith(PartExtension, StringComparison.OrdinalIgnoreCase))
            {
                selected.Add(file.Path);
                continue;
            }
            if (!file.Path.EndsWith(SnapshotExtension, StringComparison.OrdinalIgnoreCase)) continue;
            DateTime written = file.LastWriteUtc.Kind == DateTimeKind.Local ? file.LastWriteUtc.ToUniversalTime() : file.LastWriteUtc;
            if (nowUtc - written > MaxAge) selected.Add(file.Path);
        }
        return selected;
    }

    /// <summary>
    /// Only *.rewind-part and unfinished Keep copies (*.mkv.partial) from the originals folder:
    /// everything else there is the user's library.
    /// </summary>
    public static IReadOnlyList<string> SelectOriginalsLeftovers(IEnumerable<string> paths)
    {
        ArgumentNullException.ThrowIfNull(paths);
        return paths.Where(path => !string.IsNullOrWhiteSpace(path) &&
            (path.EndsWith(PartExtension, StringComparison.OrdinalIgnoreCase) ||
             path.EndsWith(KeepPartialExtension, StringComparison.OrdinalIgnoreCase))).ToArray();
    }

    /// <summary>
    /// A stream copy starts on the key frame at or before the in point, so the kept file can be
    /// longer than the selection by that lead-in. The kept clip gets a non-destructive trim that
    /// opens at the user's in point: start = max(0, kept − requested), end = kept. Within
    /// <see cref="KeepToleranceSeconds"/> the start is 0. An unknown length gives (0, 0).
    /// </summary>
    public static (double Start, double End) KeptClipTrim(double keptSeconds, double requestedSeconds)
    {
        if (!double.IsFinite(keptSeconds) || keptSeconds <= 0) return (0, 0);
        if (!double.IsFinite(requestedSeconds) || requestedSeconds <= 0) return (0, keptSeconds);
        double lead = keptSeconds - requestedSeconds;
        double start = lead > KeepToleranceSeconds ? lead : 0;
        // Never leave less than the timeline's minimum selection.
        start = Math.Min(start, Math.Max(0, keptSeconds - TrimTimelineMath.MinSelectionSeconds));
        return (start, keptSeconds);
    }

    /// <summary>Name for a kept selection in the originals folder, in the capture host's style.</summary>
    public static string OriginalFileName(DateTime utc, Guid id) =>
        "Flick_clip_" + utc.ToUniversalTime().ToString("yyyyMMdd_HHmmss", CultureInfo.InvariantCulture) + "_" + id.ToString("N") + ".mkv";

    /// <summary>
    /// The selection to keep, as (start, duration). An unset or invalid selection keeps the
    /// whole snapshot; a valid one is clamped exactly as the trim timeline clamps it.
    /// </summary>
    public static (double Start, double Duration) KeepRange(double snapshotSeconds, double start, double end)
    {
        if (!double.IsFinite(snapshotSeconds) || snapshotSeconds <= 0) return (0, 0);
        if (!TrimTimelineMath.TryCreate(snapshotSeconds, start, end, out double s, out double e)) return (0, snapshotSeconds);
        return (s, e - s);
    }

    /// <summary>
    /// Names a snapshot's probed audio tracks from the capture host's track list and gives them
    /// the default mix, exactly as Keep selection will register them, so the Rewind card's Audio
    /// section starts where the kept clip would.
    /// </summary>
    public static void NameSnapshotTracks(List<Models.AudioTrackInfo> tracks, IReadOnlyList<string>? names)
    {
        ArgumentNullException.ThrowIfNull(tracks);
        if (names?.Count != tracks.Count) return;
        for (int i = 0; i < names.Count; i++)
        {
            if (string.IsNullOrWhiteSpace(names[i])) continue;
            tracks[i].Name = names[i];
            tracks[i].Role = Audio.AudioTrackRoles.FromNativeName(names[i]);
        }
        Audio.AudioTrackRoles.Reset(new Models.ClipMetadata { AudioTracks = tracks });
    }

    /// <summary>
    /// Carries the mute and volume chosen in Rewind onto the kept clip's tracks, matched by track
    /// index (the copy maps every stream, so indexes line up). True when anything changed.
    /// </summary>
    public static bool CarryMix(IEnumerable<Models.AudioTrackInfo>? chosen, IEnumerable<Models.AudioTrackInfo> kept)
    {
        ArgumentNullException.ThrowIfNull(kept);
        if (chosen == null) return false;
        var byIndex = chosen.GroupBy(track => track.TrackIndex).ToDictionary(group => group.Key, group => group.First());
        bool changed = false;
        foreach (var track in kept)
        {
            if (!byIndex.TryGetValue(track.TrackIndex, out var choice)) continue;
            double gain = double.IsFinite(choice.Gain) ? Math.Clamp(choice.Gain, 0, 2) : track.Gain;
            if (track.IsMuted == choice.IsMuted && track.Gain.Equals(gain)) continue;
            track.IsMuted = choice.IsMuted;
            track.Gain = gain;
            changed = true;
        }
        return changed;
    }

    /// <summary>
    /// Stream-copy trim into Matroska: every stream (all audio tracks) copied, no re-encode.
    /// Input seeking starts the copy on the key frame at or before <paramref name="start"/>.
    /// The output format is explicit because the caller writes to a temporary name first.
    /// </summary>
    public static IReadOnlyList<string> StreamCopyArguments(string input, string output, double start, double duration)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(input);
        ArgumentException.ThrowIfNullOrWhiteSpace(output);
        if (!double.IsFinite(duration) || duration <= 0) throw new ArgumentOutOfRangeException(nameof(duration));
        double from = double.IsFinite(start) && start > 0 ? start : 0;
        var args = new List<string> { "-hide_banner", "-loglevel", "error", "-nostats", "-n" };
        if (from > 0) args.AddRange(new[] { "-ss", from.ToString("F3", CultureInfo.InvariantCulture) });
        args.AddRange(new[]
        {
            "-i", input,
            "-t", duration.ToString("F3", CultureInfo.InvariantCulture),
            "-map", "0", "-c", "copy",
            "-avoid_negative_ts", "make_zero",
            "-f", "matroska", output
        });
        return args;
    }
}
