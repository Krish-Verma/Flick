using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using LocalClip.Core.Models;
using LocalClip.Core.Rules;
using LocalClip.Core.Process;

namespace LocalClip.Core.Media;

public class ExportProgress
{
    public double Percent { get; set; }
    public string Stage { get; set; } = "";
    public int Attempt { get; set; }
}

public class ExportResult
{
    public bool Success { get; set; }
    public string ExportFilePath { get; set; } = "";
    public long FileSizeBytes { get; set; }
    public double DurationSeconds { get; set; }
    public string Fingerprint { get; set; } = "";
    public int AttemptsUsed { get; set; }
    public string ErrorMessage { get; set; } = "";
}

/// <summary>
/// One re-encode attempt. <see cref="LimitFps"/> adds an fps filter at <c>Plan.Fps</c>;
/// <see cref="HwDecode"/> adds the GPU decode arguments that pair with a hardware encoder;
/// <see cref="AspectPreset"/> fits the planned frame into that preset's padded canvas.
/// </summary>
public sealed record EncodeJob(string InputPath, string OutputPath, double StartSec, double DurationSec,
    ExportPlan Plan, string AudioFilter, string Encoder, bool LimitFps, bool HwDecode = true,
    string AspectPreset = ExportAspectPresets.Original);

/// <summary>Outcome of one FFmpeg run; <see cref="Stderr"/> is used to classify encoder failures.</summary>
public sealed record FfmpegRunResult(bool Success, string Stderr);

/// <summary>Video stream copy of the trim with only the audio mix re-encoded.</summary>
public sealed record StreamCopyJob(string InputPath, string OutputPath, double StartSec, double DurationSec,
    string AudioFilter, int AudioBps);

public class ClipExporter
{
    private readonly string _ffmpegPath;
    private readonly MediaProber _prober;
    private readonly EncoderFailureSet _encoderFailures;
    private static readonly SemaphoreSlim ExportGate = new(1, 1);
    private static readonly Regex OrphanedExportTempNamePattern = new(
        @"^\.flick-export-[0-9a-f]{32}(?:\.copy)?\.tmp\.mp4$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    // Size-driven retries (overshoot safety net). Encoder failures don't consume these:
    // they walk the encoder ladder, which always ends at libx264.
    private const int MAX_SIZE_ATTEMPTS = 3;
    // Upper bound: copy + (with and without GPU decode) x 3 hardware encoders + libx264 + size
    // retries. An encoder-init error skips its no-GPU-decode retry, so a PC without those GPUs
    // normally uses far fewer.
    private const int MAX_FFMPEG_RUNS = 12;

    public ClipExporter(string? ffmpegPath = null, MediaProber? prober = null,
        EncoderFailureSet? encoderFailures = null)
    {
        string baseDir = AppContext.BaseDirectory;
        _ffmpegPath = ffmpegPath ?? FindExecutable("ffmpeg.exe", baseDir);
        _prober = prober ?? new MediaProber(ffmpegPath: _ffmpegPath);
        _encoderFailures = encoderFailures ?? EncoderFailureSet.Session;
    }

    /// <summary>
    /// The capture host's negotiated encoder ID (CaptureEncodingProfile.EncoderId), used to pick
    /// the matching FFmpeg encoder. Null tries NVENC, AMF, QSV, then libx264.
    /// </summary>
    public string? PreferredCaptureEncoderId { get; set; }

    /// <summary>When true (default), an H.264 source that fits the cap is copied instead of re-encoded.</summary>
    public bool AllowStreamCopy { get; set; } = true;

    private static string FindExecutable(string name, string baseDir)
    {
        string probe1 = Path.Combine(baseDir, name);
        string probe2 = Path.Combine(baseDir, "tools", "ffmpeg", name);
        string devPath = Path.GetFullPath(Path.Combine(baseDir, "..", "..", "..", "..", "..", "tools", "ffmpeg", name));

        if (File.Exists(probe1)) return probe1;
        if (File.Exists(probe2)) return probe2;
        if (File.Exists(devPath)) return devPath;
        return name;
    }

    public async Task<ExportResult> ExportForDiscordAsync(
        ClipMetadata clip,
        AppSettings settings,
        IProgress<ExportProgress>? progress = null,
        CancellationToken ct = default)
    {
        await ExportGate.WaitAsync(ct);
        var temporaryFiles = new List<string>();
        try
        {
        if (!ExportAspectPresets.IsValid(clip.ExportAspectPreset))
            return new ExportResult { Success = false, ErrorMessage = "Choose a supported export aspect preset." };
        if (!File.Exists(clip.OriginalFilePath))
        {
            return new ExportResult { Success = false, ErrorMessage = "Original file does not exist: " + clip.OriginalFilePath };
        }

        // Validate trim
        var trimRes = TrimValidator.Validate(clip.TrimStartSeconds, clip.TrimEndSeconds, clip.DurationSeconds);
        if (!trimRes.IsValid)
        {
            return new ExportResult { Success = false, ErrorMessage = trimRes.ErrorMessage };
        }

        double startSec = trimRes.ValidatedStart;
        double endSec = trimRes.ValidatedEnd;
        double duration = trimRes.ValidatedDuration;
        int targetMb = settings.DiscordTargetSizeMb;

        string fingerprint = ExportFingerprint.Compute(
            clip.OriginalFilePath,
            startSec,
            endSec,
            clip.AudioTracks,
            targetMb,
            clip.ExportAspectPreset
        );

        long targetCapBytes = BitrateBudgetCalculator.TargetMbToBytes(targetMb);

        string exportsDir = settings.ExportsFolder;
        if (string.IsNullOrWhiteSpace(exportsDir))
            exportsDir = Path.Combine(Path.GetDirectoryName(clip.OriginalFilePath)!, "..", "Exports");
        string finalExportPath = Path.Combine(exportsDir,
            ShareExportNaming.ForOriginal(clip.OriginalFilePath, targetMb, clip.ExportAspectPreset));

        // Never reuse an old export at a different destination or one with a
        // legacy filename that another imported clip may have overwritten.
        if (!string.IsNullOrEmpty(clip.ExportedFilePath) &&
            File.Exists(clip.ExportedFilePath) &&
            string.Equals(Path.GetFullPath(clip.ExportedFilePath),
                Path.GetFullPath(finalExportPath), StringComparison.OrdinalIgnoreCase) &&
            clip.LastExportFingerprint == fingerprint &&
            clip.IsExportReady)
        {
            long existingSize = new FileInfo(clip.ExportedFilePath).Length;
            // The full decode already passed when this file was produced. When the
            // fingerprint and the recorded size both still match, a stream probe is enough.
            bool sizeMatchesRecord = clip.ExportedFileSizeBytes > 0 && existingSize == clip.ExportedFileSizeBytes;
            if (existingSize <= targetCapBytes &&
                IsValidShareMedia(await ProbeExportAsync(clip.ExportedFilePath, ct), duration, clip.ExportAspectPreset) &&
                (sizeMatchesRecord || await VerifyFullDecodeAsync(clip.ExportedFilePath, ct, duration)))
            {
                return new ExportResult
                {
                    Success = true,
                    ExportFilePath = clip.ExportedFilePath,
                    FileSizeBytes = existingSize,
                    DurationSeconds = duration,
                    Fingerprint = fingerprint,
                    AttemptsUsed = 0
                };
            }
        }

        // Plan first: fail immediately, before any FFmpeg work, when the trim cannot fit.
        int sourceWidth = clip.Width > 0 ? clip.Width : 1920;
        int sourceHeight = clip.Height > 0 ? clip.Height : 1080;
        var plan = BitrateBudgetCalculator.PlanForTarget(duration, targetMb, sourceWidth, sourceHeight, clip.Fps);
        if (!plan.Feasible)
        {
            return new ExportResult { Success = false, ErrorMessage = plan.Reason, AttemptsUsed = 0 };
        }

        Directory.CreateDirectory(exportsDir);
        SweepOrphanedExportTemps(exportsDir, TimeSpan.FromHours(1));
        string audioFilter = BuildAudioMixFilter(clip.AudioTracks);
        int ffmpegRuns = 0;

        ExportResult Promote(string tempPath)
        {
            progress?.Report(new ExportProgress
            {
                Percent = 98.0,
                Stage = "Finalizing share file...",
                Attempt = ffmpegRuns
            });
            try
            {
                File.Move(tempPath, finalExportPath, overwrite: true);
            }
            catch (Exception ex)
            {
                return new ExportResult
                {
                    Success = false,
                    ErrorMessage = "Failed to promote export artifact to final path: " + ex.Message,
                    AttemptsUsed = ffmpegRuns
                };
            }
            return new ExportResult
            {
                Success = true,
                ExportFilePath = finalExportPath,
                FileSizeBytes = new FileInfo(finalExportPath).Length,
                DurationSeconds = duration,
                Fingerprint = fingerprint,
                AttemptsUsed = ffmpegRuns
            };
        }

        // Fast path: copy the H.264 video untouched and re-encode only the audio mix.
        // A copied stream keeps the source frame, so only the Original aspect preset qualifies.
        if (AllowStreamCopy && clip.ExportAspectPreset == ExportAspectPresets.Original)
        {
            string copyPath = Path.Combine(exportsDir, $".flick-export-{Guid.NewGuid():N}.copy.tmp.mp4");
            temporaryFiles.Add(copyPath);
            if (await TryStreamCopyAsync(clip, startSec, duration, targetMb, targetCapBytes, audioFilter,
                    plan.AudioBps, copyPath, progress, () => ++ffmpegRuns, ct))
            {
                return Promote(copyPath);
            }
        }

        // Keep temporary export on the final destination volume for atomic promotion.
        string tempExportPath = Path.Combine(exportsDir, $".flick-export-{Guid.NewGuid():N}.tmp.mp4");
        temporaryFiles.Add(tempExportPath);

        // Session marks added by this export (undone if libx264 also fails: bad input, not bad
        // encoders) and encoders skipped for this export only after an unclassified failure.
        var sessionMarksThisExport = new List<string>();
        var skippedThisExport = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        // GPU decode devices (HwDecodeArgs) that could not be set up during this export.
        var gpuDecodeFailedThisExport = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        string NextEncoder() => ExportStrategy.ChooseEncoder(PreferredCaptureEncoderId,
            _encoderFailures.Snapshot().Concat(skippedThisExport).ToArray());
        string encoder = NextEncoder();
        bool decodeOnGpu = true; // per encoder; turned off after a failure with GPU decode
        int sizeAttempts = 0;

        while (ffmpegRuns < MAX_FFMPEG_RUNS)
        {
            ct.ThrowIfCancellationRequested();
            ffmpegRuns++;

            bool finalSizeAttempt = sizeAttempts == MAX_SIZE_ATTEMPTS - 1;
            string attemptEncoder = finalSizeAttempt && settings.UseTwoPassSoftwareIfHardwareOvershoots
                ? ExportStrategy.X264
                : encoder;
            // Only ever lower a known source rate; an unknown rate is left alone.
            bool limitFps = clip.Fps > 0 && plan.Fps > 0 && plan.Fps < clip.Fps;

            progress?.Report(new ExportProgress
            {
                Percent = Math.Min(80.0, sizeAttempts * 25.0 + 15.0),
                Stage = $"Encoding MP4 with {ExportStrategy.DisplayName(attemptEncoder)} ({plan.Width}x{plan.Height} @ {plan.VideoBps / 1000} kbps)...",
                Attempt = ffmpegRuns
            });

            bool usedGpuDecode = decodeOnGpu && ExportStrategy.HwDecodeArgs(attemptEncoder) != "";
            var run = await RunFfmpegEncodeAsync(new EncodeJob(
                clip.OriginalFilePath,
                tempExportPath,
                startSec,
                duration,
                plan,
                audioFilter,
                attemptEncoder,
                limitFps,
                decodeOnGpu,
                clip.ExportAspectPreset), ct);
            ct.ThrowIfCancellationRequested();

            if (!run.Success || !File.Exists(tempExportPath))
            {
                try { File.Delete(tempExportPath); } catch { }
                if (attemptEncoder != ExportStrategy.X264)
                {
                    // A hardware encoder may be registered in FFmpeg on a PC without that GPU.
                    // An encoder-init error marks it for the session with no GPU-decode retry
                    // (that retry would fail the same way). GPU decode can fail where the encoder
                    // works, so other failures with it retry once without it. Anything else skips
                    // the encoder for this export. Every path walks the ladder to libx264.
                    switch (ExportStrategy.ClassifyHardwareFailure(run.Stderr, usedGpuDecode))
                    {
                        case HardwareFailureAction.RetryWithoutGpuDecode:
                            // A decode device that cannot be set up is skipped by the other
                            // encoders sharing it (AMF and QSV both decode with D3D11VA).
                            if (ExportStrategy.IsGpuDecodeSetupFailure(run.Stderr))
                                gpuDecodeFailedThisExport.Add(ExportStrategy.HwDecodeArgs(attemptEncoder));
                            decodeOnGpu = false;
                            continue;
                        case HardwareFailureAction.MarkEncoderFailed:
                            _encoderFailures.Add(attemptEncoder);
                            sessionMarksThisExport.Add(attemptEncoder);
                            break;
                        default:
                            skippedThisExport.Add(attemptEncoder);
                            break;
                    }
                    encoder = NextEncoder();
                    decodeOnGpu = !gpuDecodeFailedThisExport.Contains(ExportStrategy.HwDecodeArgs(encoder));
                    continue;
                }
                // libx264 failed on the same input: the input is the problem, so this export's
                // hardware failures say nothing about the encoders.
                foreach (string marked in sessionMarksThisExport) _encoderFailures.Remove(marked);
                return new ExportResult
                {
                    Success = false,
                    ErrorMessage = $"FFmpeg encoding failed after {ffmpegRuns} attempts.",
                    AttemptsUsed = ffmpegRuns
                };
            }

            long outputBytes = new FileInfo(tempExportPath).Length;

            // Verify size cap. Retry at a lower bitrate (or the next rung), never the same settings.
            if (outputBytes > targetCapBytes)
            {
                sizeAttempts++;
                try { File.Delete(tempExportPath); } catch { }
                var lowered = BitrateBudgetCalculator.StepDownAfterOvershoot(
                    plan, outputBytes, targetCapBytes, sourceWidth, sourceHeight);
                if (sizeAttempts < MAX_SIZE_ATTEMPTS && lowered.Feasible)
                {
                    plan = lowered;
                    continue;
                }
                return new ExportResult
                {
                    Success = false,
                    ErrorMessage = $"Export exceeded {targetMb} MB cap ({outputBytes / 1_000_000.0:F2} MB) after {sizeAttempts} attempts.",
                    AttemptsUsed = ffmpegRuns
                };
            }

            // Probe output verification
            progress?.Report(new ExportProgress
            {
                Percent = 85.0,
                Stage = "Validating exported streams and duration...",
                Attempt = ffmpegRuns
            });

            var probeOut = await ProbeExportAsync(tempExportPath, ct);
            if (!IsValidShareMedia(probeOut, duration, clip.ExportAspectPreset) ||
                clip.ExportAspectPreset != ExportAspectPresets.Original &&
                (probeOut.Width, probeOut.Height) != CanvasFor(plan, clip.ExportAspectPreset))
            {
                try { File.Delete(tempExportPath); } catch { }
                if (attemptEncoder != ExportStrategy.X264)
                {
                    skippedThisExport.Add(attemptEncoder);
                    encoder = NextEncoder();
                    decodeOnGpu = !gpuDecodeFailedThisExport.Contains(ExportStrategy.HwDecodeArgs(encoder));
                    continue;
                }
                return new ExportResult
                {
                    Success = false,
                    ErrorMessage = "Exported file validation failed: " + probeOut.ErrorMessage,
                    AttemptsUsed = ffmpegRuns
                };
            }

            // Full decode check for corruption
            progress?.Report(new ExportProgress
            {
                Percent = 92.0,
                Stage = "Running full decode corruption check...",
                Attempt = ffmpegRuns
            });

            bool decodeClean = await VerifyFullDecodeAsync(tempExportPath, ct, duration);
            if (!decodeClean)
            {
                try { File.Delete(tempExportPath); } catch { }
                if (attemptEncoder != ExportStrategy.X264)
                {
                    skippedThisExport.Add(attemptEncoder);
                    encoder = NextEncoder();
                    decodeOnGpu = !gpuDecodeFailedThisExport.Contains(ExportStrategy.HwDecodeArgs(encoder));
                    continue;
                }
                return new ExportResult
                {
                    Success = false,
                    ErrorMessage = "Exported file failed full decode corruption check.",
                    AttemptsUsed = ffmpegRuns
                };
            }

            return Promote(tempExportPath);
        }

        return new ExportResult
        {
            Success = false,
            ErrorMessage = "Export aborted after maximum retry attempts.",
            AttemptsUsed = ffmpegRuns
        };
        }
        catch (TimeoutException ex)
        {
            return new ExportResult { Success = false, ErrorMessage = ex.Message };
        }
        finally
        {
            foreach (string temporary in temporaryFiles)
                try { File.Delete(temporary); } catch { }
            ExportGate.Release();
        }
    }

    /// <summary>
    /// Tries the stream-copy fast path. True only when the copied file is under the cap,
    /// valid share media, within 0.5 s of the trim (start on a keyframe) and decodes cleanly.
    /// Any other outcome deletes the copy and returns false so the caller re-encodes.
    /// </summary>
    private async Task<bool> TryStreamCopyAsync(ClipMetadata clip, double startSec, double duration,
        int targetMb, long targetCapBytes, string audioFilter, int audioBps, string copyPath,
        IProgress<ExportProgress>? progress, Func<int> countRun, CancellationToken ct)
    {
        long sourceBytes;
        try { sourceBytes = new FileInfo(clip.OriginalFilePath).Length; }
        catch (IOException) { return false; }
        double sourceSec = clip.DurationSeconds;
        // Cheap size gate first, so large sources are never probed for nothing.
        if (!ExportStrategy.CanStreamCopy("h264", duration, sourceSec, sourceBytes, targetMb)) return false;

        ProbeResult source;
        try { source = await ProbeSourceAsync(clip.OriginalFilePath, ct); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception) { return false; }
        if (!source.IsValid ||
            !ExportStrategy.CanStreamCopy(source.VideoCodec, duration,
                source.DurationSeconds > 0 ? source.DurationSeconds : sourceSec, sourceBytes, targetMb) ||
            !ExportStrategy.IsShareSafeVideo(source.PixelFormat, source.Width, source.Height))
            return false;

        int run = countRun();
        progress?.Report(new ExportProgress
        {
            Percent = 15.0,
            Stage = "Copying video without re-encoding...",
            Attempt = run
        });

        bool copied;
        try
        {
            copied = await RunFfmpegStreamCopyAsync(
                new StreamCopyJob(clip.OriginalFilePath, copyPath, startSec, duration, audioFilter, audioBps), ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (MediaWorkerExitUnconfirmedException) { throw; }
        catch (Exception) { copied = false; } // includes TimeoutException: re-encode instead
        ct.ThrowIfCancellationRequested();

        long copiedBytes = copied && File.Exists(copyPath) ? new FileInfo(copyPath).Length : 0;
        bool accepted = copiedBytes > 0 && copiedBytes <= targetCapBytes;
        try
        {
            if (accepted)
            {
                var probe = await ProbeExportAsync(copyPath, ct);
                accepted = IsValidShareMedia(probe, duration, ExportAspectPresets.Original) &&
                    ExportStrategy.IsAcceptableStreamCopy(copiedBytes, targetCapBytes, probe.DurationSeconds, duration);
            }
            if (accepted)
            {
                progress?.Report(new ExportProgress
                {
                    Percent = 92.0,
                    Stage = "Running full decode corruption check...",
                    Attempt = run
                });
                accepted = await VerifyFullDecodeAsync(copyPath, ct, duration);
            }
        }
        catch (TimeoutException)
        {
            // A timeout anywhere on the copy path falls back to a re-encode, not an abort.
            accepted = false;
        }
        if (!accepted)
        {
            try { File.Delete(copyPath); } catch { }
        }
        return accepted;
    }

    private static bool IsValidShareMedia(ProbeResult media, double requestedDuration, string aspectPreset) =>
        media.IsValid &&
        media.VideoCodec.Equals("h264", StringComparison.OrdinalIgnoreCase) &&
        media.AudioTracks.Count == 1 &&
        media.AudioTracks[0].Codec.Equals("aac", StringComparison.OrdinalIgnoreCase) &&
        Math.Abs(media.DurationSeconds - requestedDuration) <= 1.0 &&
        ExportAspectPresets.MatchesDimensions(aspectPreset, media.Width, media.Height);

    public static string BuildAudioMixFilter(List<AudioTrackInfo>? tracks)
    {
        var activeTracks = LocalClip.Core.Audio.AudioTrackRoles.EffectiveMix(tracks);

        if (activeTracks.Count == 0)
        {
            // All muted: generate silent stereo
            return "anullsrc=r=48000:cl=stereo[outa]";
        }

        if (activeTracks.Count == 1)
        {
            var t = activeTracks[0];
            string gainStr = t.Gain.ToString("F3", CultureInfo.InvariantCulture);
            return $"[0:a:{t.TrackIndex}]volume={gainStr},alimiter=limit=0.98[outa]";
        }

        var sb = new StringBuilder();
        for (int i = 0; i < activeTracks.Count; i++)
        {
            var t = activeTracks[i];
            string gainStr = t.Gain.ToString("F3", CultureInfo.InvariantCulture);
            sb.Append($"[0:a:{t.TrackIndex}]volume={gainStr}[a{i}];");
        }

        for (int i = 0; i < activeTracks.Count; i++)
        {
            sb.Append($"[a{i}]");
        }
        sb.Append($"amix=inputs={activeTracks.Count}:normalize=0,alimiter=limit=0.98[outa]");
        return sb.ToString();
    }

    protected virtual Task<ProbeResult> ProbeExportAsync(string filePath, CancellationToken ct) =>
        _prober.ProbeFileAsync(filePath, ct);

    /// <summary>Probes the original for codec, pixel format and size (stream-copy eligibility).</summary>
    protected virtual Task<ProbeResult> ProbeSourceAsync(string filePath, CancellationToken ct) =>
        _prober.ProbeFileAsync(filePath, ct);

    /// <summary>FFmpeg arguments for a re-encode attempt. Pure, so it is testable without FFmpeg.</summary>
    public static IReadOnlyList<string> BuildEncodeArguments(EncodeJob job)
    {
        string startStr = Seconds(job.StartSec);
        string durStr = Seconds(job.DurationSec);
        var plan = job.Plan;

        // Imported videos may be rotated or use odd coded dimensions. Preserve
        // their displayed aspect ratio and produce even YUV420-compatible output
        // rather than stretching a portrait frame or repeatedly failing x264.
        // The aspect preset fits the planned frame into its canvas (padded, never cropped).
        string fpsFilter = job.LimitFps && plan.Fps > 0 ? $"fps={plan.Fps}," : "";
        var (canvasWidth, canvasHeight) = CanvasFor(plan, job.AspectPreset);
        string scaleFilter = ExportAspectPresets.VideoFilter(job.AspectPreset, canvasWidth, canvasHeight,
            ExportStrategy.EncoderPixelFormat(job.Encoder));
        string filterComplex = $"[0:v]{fpsFilter}{scaleFilter}[outv];{job.AudioFilter}";

        var args = new List<string> { "-hide_banner", "-loglevel", "error", "-nostats", "-y" };
        // GPU decode pairs with hardware encode; frames come back to system memory for the
        // software scale/fps filters, and FFmpeg falls back to CPU decode if it is unsupported.
        if (job.HwDecode)
            args.AddRange(ExportStrategy.HwDecodeArgs(job.Encoder)
                .Split(' ', StringSplitOptions.RemoveEmptyEntries));
        args.AddRange(new[] { "-ss", startStr, "-t", durStr, "-i", job.InputPath });
        args.AddRange(new[] { "-filter_complex", filterComplex });
        args.AddRange(new[] { "-map", "[outv]", "-map", "[outa]" });
        args.AddRange(new[] { "-t", durStr, "-shortest" });
        args.AddRange(new[] { "-c:v", job.Encoder });
        args.AddRange(ExportStrategy.EncoderOptions(job.Encoder));
        args.AddRange(new[]
        {
            "-b:v", plan.VideoBps.ToString(CultureInfo.InvariantCulture),
            "-maxrate", plan.VideoBps.ToString(CultureInfo.InvariantCulture),
            "-bufsize", ((long)plan.VideoBps * 2).ToString(CultureInfo.InvariantCulture)
        });
        args.AddRange(new[]
        {
            "-c:a", "aac", "-b:a", plan.AudioBps.ToString(CultureInfo.InvariantCulture), "-ar", "48000", "-ac", "2"
        });
        args.AddRange(new[] { "-movflags", "+faststart", job.OutputPath });
        return args;
    }

    /// <summary>
    /// FFmpeg arguments for the stream-copy fast path: input seek (keyframe-aligned for copied
    /// video), video copied, only the audio mix re-encoded. avoid_negative_ts make_zero shifts
    /// every stream by the same offset, so a start that is not on a keyframe shows up as extra
    /// duration, which the caller rejects beyond 0.5 s.
    /// </summary>
    public static IReadOnlyList<string> BuildStreamCopyArguments(StreamCopyJob job)
    {
        string durStr = Seconds(job.DurationSec);
        return new List<string>
        {
            "-hide_banner", "-loglevel", "error", "-nostats", "-y",
            "-ss", Seconds(job.StartSec), "-i", job.InputPath,
            "-filter_complex", job.AudioFilter,
            "-map", "0:v:0", "-map", "[outa]",
            "-t", durStr,
            "-c:v", "copy",
            "-c:a", "aac", "-b:a", job.AudioBps.ToString(CultureInfo.InvariantCulture), "-ar", "48000", "-ac", "2",
            "-avoid_negative_ts", "make_zero",
            "-movflags", "+faststart",
            job.OutputPath
        };
    }

    /// <summary>
    /// "Save frame as PNG": writes the frame at <paramref name="seconds"/> to <paramref name="outputPng"/>
    /// (which must not exist). BelowNormal priority inside the worker job, 60 s limit.
    /// </summary>
    public virtual async Task<bool> SaveFrameAsync(string inputPath, double seconds, string outputPng, CancellationToken ct = default)
    {
        if (!File.Exists(inputPath)) throw new FileNotFoundException("The video is unavailable.", inputPath);
        bool saved = false;
        try
        {
            var (exitCode, _) = await RunConfinedFfmpegAsync(FrameGrab.FfmpegArguments(inputPath, seconds, outputPng), ct,
                TimeSpan.FromSeconds(60), "Failed to confine FFmpeg frame worker", "Saving the frame timed out.");
            saved = exitCode == 0 && File.Exists(outputPng) && new FileInfo(outputPng).Length > 0;
            return saved;
        }
        finally
        {
            // A failed, timed-out or cancelled grab never leaves a partial PNG behind.
            if (!saved)
                try { if (File.Exists(outputPng)) File.Delete(outputPng); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    /// <summary>
    /// Rewind "Keep selection": stream-copies [start, start+duration) of <paramref name="inputPath"/>
    /// into a new Matroska file at <paramref name="outputPath"/>. Writes to a temporary sibling first
    /// (never a .mkv a library scan could pick up) and moves it into place without overwriting.
    /// </summary>
    public virtual async Task<bool> StreamCopyTrimAsync(string inputPath, string outputPath, double start, double duration,
        CancellationToken ct = default)
    {
        if (!File.Exists(inputPath)) throw new FileNotFoundException("The Rewind snapshot is unavailable.", inputPath);
        string partial = outputPath + ".partial";
        try
        {
            if (File.Exists(partial)) File.Delete(partial);
            var (exitCode, _) = await RunConfinedFfmpegAsync(RewindRules.StreamCopyArguments(inputPath, partial, start, duration), ct,
                ProcessTimeout.ForMedia(duration, TimeSpan.FromMinutes(2), 2, TimeSpan.FromMinutes(20)),
                "Failed to confine FFmpeg copy worker", "Keeping the selection timed out.");
            if (exitCode != 0 || !File.Exists(partial) || new FileInfo(partial).Length == 0) return false;
            File.Move(partial, outputPath, overwrite: false);
            return true;
        }
        finally
        {
            try { if (File.Exists(partial)) File.Delete(partial); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    private static (int Width, int Height) CanvasFor(ExportPlan plan, string aspectPreset) =>
        ExportAspectPresets.Canvas(aspectPreset, plan.Width, plan.Height);

    private static string Seconds(double value) => value.ToString("F3", CultureInfo.InvariantCulture);

    protected virtual async Task<FfmpegRunResult> RunFfmpegEncodeAsync(EncodeJob job, CancellationToken ct)
    {
        var (exitCode, stderr) = await RunConfinedFfmpegAsync(BuildEncodeArguments(job), ct,
            ProcessTimeout.ForMedia(job.DurationSec, TimeSpan.FromMinutes(10), 6, TimeSpan.FromMinutes(60)),
            "Failed to confine FFmpeg encode worker",
            "The export timed out before FFmpeg finished encoding.");
        return new FfmpegRunResult(exitCode == 0, stderr);
    }

    protected virtual async Task<bool> RunFfmpegStreamCopyAsync(StreamCopyJob job, CancellationToken ct)
    {
        var (exitCode, _) = await RunConfinedFfmpegAsync(BuildStreamCopyArguments(job), ct,
            ProcessTimeout.ForMedia(job.DurationSec, TimeSpan.FromMinutes(10), 6, TimeSpan.FromMinutes(60)),
            "Failed to confine FFmpeg copy worker",
            "The export timed out before FFmpeg finished copying.");
        return exitCode == 0;
    }

    /// <summary>
    /// Deletes crash-orphaned temporary export artifacts (<c>.flick-export-*.tmp.mp4</c> and
    /// <c>.flick-export-*.copy.tmp.mp4</c>) older than <paramref name="minAge"/> in
    /// <paramref name="exportsFolder"/>. Locked or inaccessible files are ignored safely.
    /// </summary>
    public static int SweepOrphanedExportTemps(string exportsFolder, TimeSpan minAge)
    {
        if (string.IsNullOrWhiteSpace(exportsFolder) || !Directory.Exists(exportsFolder))
            return 0;

        DateTime cutoffUtc = DateTime.UtcNow - (minAge < TimeSpan.Zero ? TimeSpan.Zero : minAge);
        int deleted = 0;
        try
        {
            foreach (string path in Directory.EnumerateFiles(exportsFolder, ".flick-export-*.tmp.mp4", SearchOption.TopDirectoryOnly))
            {
                try
                {
                    if (!OrphanedExportTempNamePattern.IsMatch(Path.GetFileName(path)))
                        continue;
                    var info = new FileInfo(path);
                    if (!info.Exists || (info.Attributes & FileAttributes.ReparsePoint) != 0)
                        continue;
                    if (info.LastWriteTimeUtc > cutoffUtc)
                        continue;
                    File.Delete(path);
                    deleted++;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
                {
                    // Locked by an active export or inaccessible; skip safely.
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or DirectoryNotFoundException or ArgumentException)
        {
            // Folder vanished or became inaccessible; nothing to sweep.
        }
        return deleted;
    }

    protected virtual async Task<bool> VerifyFullDecodeAsync(string filePath, CancellationToken ct, double mediaSeconds = 0)
    {
        try
        {
            var (exitCode, stderr) = await RunConfinedFfmpegAsync(
                new[] { "-v", "error", "-i", filePath, "-f", "null", "-" }, ct,
                ProcessTimeout.ForMedia(mediaSeconds, TimeSpan.FromMinutes(2), 2, TimeSpan.FromMinutes(20)),
                "Failed to confine FFmpeg validation worker",
                "The export timed out while checking the finished file.");
            return exitCode == 0 && string.IsNullOrWhiteSpace(stderr);
        }
        catch (OperationCanceledException) { throw; }
        catch (TimeoutException) { throw; }
        catch (MediaWorkerExitUnconfirmedException) { throw; }
        catch
        {
            ct.ThrowIfCancellationRequested();
            return false;
        }
    }

    /// <summary>
    /// Runs one FFmpeg worker inside a kill-on-close job object at BelowNormal priority, so
    /// exports yield to a running game. An internal timeout throws TimeoutException; a caller
    /// cancellation rethrows OperationCanceledException.
    /// </summary>
    private async Task<(int ExitCode, string Stderr)> RunConfinedFfmpegAsync(IReadOnlyList<string> arguments,
        CancellationToken ct, TimeSpan timeoutAfter, string confineError, string timeoutMessage)
    {
        var psi = new ProcessStartInfo
        {
            FileName = _ffmpegPath,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardError = true
        };
        foreach (string argument in arguments) psi.ArgumentList.Add(argument);

        using var proc = new System.Diagnostics.Process { StartInfo = psi };
        using var job = new JobObject();
        proc.Start();
        Task<string>? stderr = null;
        try
        {
            if (!job.AssignProcess(proc) && !proc.HasExited)
                throw new InvalidOperationException(confineError);
            // Can fail if the worker already exited (or access is denied); priority is best effort.
            try { proc.PriorityClass = ProcessPriorityClass.BelowNormal; } catch { }

            using var timeout = new CancellationTokenSource(timeoutAfter);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, timeout.Token);
            stderr = proc.StandardError.ReadToEndAsync(linked.Token);
            using var registration = linked.Token.Register(() =>
            {
                try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { }
            });

            await proc.WaitForExitAsync(linked.Token);
            string errors = await stderr;
            return (proc.ExitCode, errors);
        }
        catch (OperationCanceledException ex)
        {
            if (ProcessTimeout.IsCallerCancellation(ex, ct)) throw;
            throw new TimeoutException(timeoutMessage);
        }
        finally
        {
            try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { }
            job.Dispose();
            using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            try { await proc.WaitForExitAsync(cleanup.Token).ConfigureAwait(false); }
            catch (Exception)
            {
                throw new MediaWorkerExitUnconfirmedException(
                    "FFmpeg worker exit could not be confirmed within five seconds.");
            }
            if (stderr != null)
            {
                try { await stderr.ConfigureAwait(false); } catch (Exception) { }
            }
        }
    }
}
