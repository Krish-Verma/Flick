using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using LocalClip.Core.Media;
using LocalClip.Core.Rules;
using LocalClip.Core.Models;

namespace LocalClip.Core.Storage;

/// <summary>
/// One local metadata index and one small folder registry. Linking a directory
/// never copies media, deletes source files or runs a permanent watcher.
/// </summary>
/// <summary>Result of <see cref="ClipStorage.DeleteClips"/>.</summary>
/// <param name="Removed">Ids taken out of the library (and persisted).</param>
/// <param name="Failed">Ids that stayed: unknown, already being deleted, original still on disk, or changed meanwhile.</param>
/// <param name="ImportedRemoved">How many of <paramref name="Removed"/> were imported clips (their files stay).</param>
public sealed record ClipDeleteBatch(IReadOnlyList<string> Removed, IReadOnlyList<string> Failed, int ImportedRemoved);

public sealed class ClipStorage
{
    private readonly string _metadataFile;
    private readonly string _sourcesFile;
    private readonly string _thumbnailsDir;
    private readonly string _root;
    // Clips a batch delete is working on outside the lock (see DeleteClips).
    private readonly HashSet<string> _pendingRemoval = new(StringComparer.Ordinal);
    /// <summary>Test hook: runs between the snapshot and the shell operation, with the lock released.</summary>
    internal Action<IReadOnlyList<string>>? BeforeBatchFileOperation;
    private readonly MediaProber _prober;
    private readonly List<ClipMetadata> _clips = new();
    // Full normalized path -> clip, kept in step with _clips on every mutation.
    private readonly Dictionary<string, ClipMetadata> _pathIndex = new(ClipLibraryPaths.FileComparer);
    private readonly Dictionary<string, string> _pathKeyById = new();
    private readonly List<ConnectedClipFolder> _folders = new();
    private readonly HashSet<string> _ignoredImportedPaths = new(ClipLibraryPaths.FileComparer);
    private readonly object _lock = new();
    private readonly SemaphoreSlim _scanGate = new(1, 1);
    private int _unflushedImportedEntries;
    private bool _indexReadFailed;
    private bool _sourcesReadFailed;
    private const int ImportIndexBatchSize = 32;

    public string LastLoadWarning { get; private set; } = "";

    [DllImport("shell32.dll", CharSet = CharSet.Auto)]
    private static extern int SHFileOperation(ref SHFILEOPSTRUCT fileOp);

    private const int FoDelete = 0x0003;
    private const int FofAllowUndo = 0x0040;
    private const int FofNoConfirmation = 0x0010;
    private const int FofSilent = 0x0004;
    private const int FofNoErrorUi = 0x0400;
    private const int FofWantNukeWarning = 0x4000;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
    private struct SHFILEOPSTRUCT
    {
        public IntPtr hwnd;
        [MarshalAs(UnmanagedType.U4)] public int wFunc;
        public string pFrom;
        public string pTo;
        public short fFlags;
        [MarshalAs(UnmanagedType.Bool)] public bool fAnyOperationsAborted;
        public IntPtr hNameMappings;
        public string lpszProgressTitle;
    }

    private sealed class SourcesState
    {
        public int SchemaVersion { get; set; } = 1;
        public List<ConnectedClipFolder> Folders { get; set; } = new();
        public List<string> IgnoredImportedPaths { get; set; } = new();
    }

    private sealed class IndexPersistenceException(Exception innerException)
        : Exception(innerException.Message, innerException);

    /// <param name="metadataDirectory">Optional test-only isolated metadata root.</param>
    public ClipStorage(AppSettings settings, MediaProber? prober = null,
        string? metadataDirectory = null)
    {
        ArgumentNullException.ThrowIfNull(settings);
        string root = metadataDirectory ?? AppSettings.ResolveLocalDataDirectory();
        try
        {
            Directory.CreateDirectory(root);
            _thumbnailsDir = Path.Combine(root, "Thumbnails");
            Directory.CreateDirectory(_thumbnailsDir);
        }
        catch (Exception ex) when (metadataDirectory == null && ex is IOException or UnauthorizedAccessException
            or NotSupportedException or ArgumentException)
        {
            root = Path.Combine(Path.GetTempPath(), "LocalClip");
            _thumbnailsDir = Path.Combine(root, "Thumbnails");
            try
            {
                Directory.CreateDirectory(root);
                Directory.CreateDirectory(_thumbnailsDir);
            }
            catch (Exception fallbackEx) when (fallbackEx is IOException or UnauthorizedAccessException or NotSupportedException)
            {
                LastLoadWarning = "Clip library directory could not be initialized: " + fallbackEx.Message;
            }
        }
        _metadataFile = Path.Combine(root, "clips_index.json");
        _sourcesFile = Path.Combine(root, "connected_sources.json");
        _root = root;
        _prober = prober ?? new MediaProber();
        LoadIndex();
        LoadSources();
    }

    /// <summary>The library data root (thumbnails, sprites, index): %LOCALAPPDATA%\LocalClip by default.</summary>
    public string DataRoot => _root;

    /// <summary>Where this clip's hover-scrub sprite strip lives (it may not exist yet).</summary>
    public string SpritePathFor(ClipMetadata clip) => ClipLibraryPaths.SpritePathFor(_root, clip.Id);

    public List<ClipMetadata> GetAllClips()
    {
        lock (_lock)
            return _clips.OrderByDescending(c => c.CreatedAt).ToList();
    }

    public ClipMetadata? GetClipById(string id)
    {
        lock (_lock)
            return _clips.FirstOrDefault(c => c.Id == id);
    }

    public IReadOnlyList<ConnectedClipFolder> GetConnectedFolders()
    {
        lock (_lock)
            return _folders.Select(CopyFolder).ToList();
    }

    private static ConnectedClipFolder CopyFolder(ConnectedClipFolder f) => new()
    {
        Id = f.Id, Path = f.Path, DisplayName = f.DisplayName,
        IncludeSubfolders = f.IncludeSubfolders, ConnectedAtUtc = f.ConnectedAtUtc
    };

    public ConnectedClipFolder ConnectFolder(string path, bool includeSubfolders = true)
    {
        string normalized = ClipLibraryPaths.Normalize(path);
        ClipLibraryPaths.ValidateImportRoot(normalized);
        lock (_lock)
        {
            var existing = _folders.FirstOrDefault(f =>
                ClipLibraryPaths.FileComparer.Equals(f.Path, normalized));
            if (existing != null)
            {
                if (existing.IncludeSubfolders != includeSubfolders)
                {
                    bool previous = existing.IncludeSubfolders;
                    existing.IncludeSubfolders = includeSubfolders;
                    try { SaveSourcesLocked(); }
                    catch { existing.IncludeSubfolders = previous; throw; }
                }
                return CopyFolder(existing);
            }
            if (_folders.Count >= 32)
                throw new InvalidOperationException("Flick supports at most 32 linked folders. Unlink an unused folder or choose a parent directory.");

            var folder = new ConnectedClipFolder
            {
                Path = normalized,
                DisplayName = new DirectoryInfo(normalized).Name,
                IncludeSubfolders = includeSubfolders
            };
            _folders.Add(folder);
            try { SaveSourcesLocked(); }
            catch { _folders.Remove(folder); throw; }
            return CopyFolder(folder);
        }
    }

    public bool DisconnectFolder(string id)
    {
        lock (_lock)
        {
            var folder = _folders.FirstOrDefault(f => f.Id == id);
            if (folder is null) return false;
            var remainingFolders = _folders.Where(f => f.Id != id).ToList();
            var remainingClips = _clips.Where(c =>
                !(c.IsImported && c.ConnectedFolderId == id)).ToList();
            var ignored = _ignoredImportedPaths.Where(p =>
                !IsWithin(p, folder.Path) ||
                remainingFolders.Any(other => IsWithin(p, other.Path))).ToList();
            // Do not delete any actual imported video or user-created export.
            PersistSourceMembershipChangeLocked(() =>
            {
                _folders.Remove(folder);
                _clips.Clear();
                _clips.AddRange(remainingClips);
                _ignoredImportedPaths.Clear();
                foreach (var p in ignored) _ignoredImportedPaths.Add(p);
            });
            RebuildIndexLocked();
            return true;
        }
    }

    public void AddOrUpdateClip(ClipMetadata clip)
    {
        ArgumentNullException.ThrowIfNull(clip);
        ValidateOrganization(clip);
        lock (_lock)
        {
            if (_pendingRemoval.Contains(clip.Id)) return;
            int idx = _clips.FindIndex(c => c.Id == clip.Id);
            ClipMetadata? previous = idx >= 0 ? _clips[idx] : null;
            if (idx >= 0) _clips[idx] = clip;
            else _clips.Add(clip);
            try { SaveIndexLocked(); }
            catch
            {
                if (previous != null) _clips[idx] = previous;
                else _clips.Remove(clip);
                throw;
            }
            IndexSetLocked(clip);
        }
    }

    /// <summary>
    /// Replaces several indexed clips (matched by id) with one durable index write: the shelf's
    /// batch favorite. Clips that are no longer indexed are skipped. If the write fails, every
    /// entry is restored and the error is thrown. Returns how many entries were replaced.
    /// </summary>
    public int UpdateClips(IEnumerable<ClipMetadata> clips)
    {
        ArgumentNullException.ThrowIfNull(clips);
        var batch = clips.Where(clip => clip != null).GroupBy(clip => clip.Id, StringComparer.Ordinal)
            .Select(group => group.Last()).ToList();
        foreach (var clip in batch) ValidateOrganization(clip);
        lock (_lock)
        {
            var replaced = new List<(int Index, ClipMetadata Previous, ClipMetadata Clip)>();
            foreach (var clip in batch)
            {
                int index = _clips.FindIndex(c => c.Id == clip.Id);
                if (index < 0 || _pendingRemoval.Contains(clip.Id)) continue;
                replaced.Add((index, _clips[index], clip));
                _clips[index] = clip;
            }
            if (replaced.Count == 0) return 0;
            try { SaveIndexLocked(); }
            catch
            {
                foreach (var entry in replaced) _clips[entry.Index] = entry.Previous;
                throw;
            }
            foreach (var entry in replaced) IndexSetLocked(entry.Clip);
            return replaced.Count;
        }
    }

    /// <summary>Commit a late worker result only to its still-indexed source.
    /// This cannot register a new capture or revive a removed/unlinked item.</summary>
    public bool TryUpdateExistingClip(ClipMetadata expected, string originalPath,
        string connectedFolderId, Action<ClipMetadata> update)
    {
        ArgumentNullException.ThrowIfNull(expected);
        ArgumentNullException.ThrowIfNull(update);
        lock (_lock)
        {
            if (_pendingRemoval.Contains(expected.Id)) return false;
            var current = _clips.FirstOrDefault(item => item.Id == expected.Id);
            if (!ReferenceEquals(current, expected) ||
                !ClipLibraryPaths.FileComparer.Equals(SafeNormalize(current!.OriginalFilePath), SafeNormalize(originalPath)) ||
                current.ConnectedFolderId != connectedFolderId ||
                (current.IsImported && !_folders.Any(folder => folder.Id == connectedFolderId))) return false;
            update(current);
            ValidateOrganization(current);
            SaveIndexLocked();
            return true;
        }
    }

    private static void ValidateOrganization(ClipMetadata clip)
    {
        if (clip.GameName == null) throw new InvalidDataException("Clip index contains an invalid game label.");
        clip.Tags = ClipOrganization.NormalizeTags(clip.Tags);
        clip.GameName = ClipOrganization.NormalizeGame(clip.GameName);
        clip.Markers = ClipOrganization.ValidateMarkers(clip.Markers, clip.DurationSeconds);
        if (!ExportAspectPresets.IsValid(clip.ExportAspectPreset))
            throw new InvalidDataException("Clip index contains an invalid export aspect preset.");
        if (clip.LastExportTargetMb != 0 && !ShareExportTargets.IsValid(clip.LastExportTargetMb))
            throw new InvalidDataException("Clip index contains an invalid previous export size.");
    }

    public async Task<ClipMetadata> RegisterNewOriginalAsync(string originalPath,
        string targetName = "", IReadOnlyList<string>? trackNames = null,
        CancellationToken cancellationToken = default, bool generateThumbnail = true)
    {
        cancellationToken.ThrowIfCancellationRequested();
        string normalized = ClipLibraryPaths.Normalize(originalPath);
        lock (_lock)
        {
            var duplicate = FindByPathLocked(normalized);
            if (duplicate != null) return duplicate;
        }
        return await RegisterOriginalAsync(normalized, targetName, null, trackNames,
            thumbnail: generateThumbnail, cancellationToken);
    }

    private async Task<ClipMetadata> RegisterOriginalAsync(
        string normalized, string targetName, ConnectedClipFolder? source,
        IReadOnlyList<string>? trackNames, bool thumbnail,
        CancellationToken cancellationToken, bool wrapIndexPersistenceFailure = false)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!File.Exists(normalized))
            throw new FileNotFoundException("Video file is unavailable.", normalized);

        var probe = await _prober.ProbeFileAsync(normalized, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        if (!probe.IsValid || probe.DurationSeconds <= 0 ||
            probe.Width <= 0 || probe.Height <= 0)
            throw new InvalidDataException("Video failed media validation: " +
                                           (probe.ErrorMessage ?? normalized));

        if (trackNames?.Count == probe.AudioTracks.Count)
            for (int i = 0; i < trackNames.Count; i++)
                if (!string.IsNullOrWhiteSpace(trackNames[i]))
                {
                    probe.AudioTracks[i].Name = trackNames[i];
                    if (source == null) probe.AudioTracks[i].Role = LocalClip.Core.Audio.AudioTrackRoles.FromNativeName(trackNames[i]);
                }

        if (source != null)
        {
            // An external OBS/SteelSeries MKV's first track is not necessarily
            // Flick's combined preview mix. Do not invent game/Discord labels
            // or automatically mix every unknown track twice.
            foreach (var track in probe.AudioTracks)
            {
                track.IsMuted = AudioMixDefaults.ShouldMute(
                    imported: true, probe.AudioTracks.Count, track.TrackIndex);
                if (track.Name == "Combined Audio")
                    track.Name = "Audio Track 1";
            }
        }

        if (source == null && trackNames?.Count == probe.AudioTracks.Count)
            LocalClip.Core.Audio.AudioTrackRoles.Reset(new ClipMetadata { AudioTracks = probe.AudioTracks });
        var info = new FileInfo(normalized);
        var clip = new ClipMetadata
        {
            OriginalFilePath = normalized,
            Title = source == null ? ClipTitleRules.Create(targetName, info.CreationTime)
                : Path.GetFileNameWithoutExtension(normalized),
            CreatedAt = info.CreationTime,
            DurationSeconds = probe.DurationSeconds,
            FileSizeBytes = info.Length,
            Width = probe.Width,
            Height = probe.Height,
            Fps = probe.Fps,
            TargetName = targetName,
            AudioTracks = probe.AudioTracks,
            TrimEndSeconds = probe.DurationSeconds,
            SourceKind = source == null ? "Flick" : "Imported",
            ConnectedFolderId = source?.Id ?? "",
            SourceLabel = source?.DisplayName ?? ""
        };

        // Only the first few imported clips get thumbnails during initial
        // indexing; large folders must not launch thousands of video decoders.
        if (thumbnail)
        {
            string thumb = Path.Combine(_thumbnailsDir, clip.Id + ".jpg");
            try
            {
                var generated = await _prober.GenerateThumbnailAsync(
                    normalized, thumb, Math.Min(1.0, probe.DurationSeconds / 2.0),
                    cancellationToken);
                clip.ThumbnailPath = generated;
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception error) when (error is MediaWorkerExitUnconfirmedException or LocalClip.Core.Audio.MediaWorkerCleanupException) { throw; }
            catch { /* Metadata and originals remain usable without a thumbnail. */ }
        }

        lock (_lock)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var existing = FindByPathLocked(normalized);
            if (existing != null) return existing;
            if (source != null && !_folders.Any(f => f.Id == source.Id))
                throw new InvalidOperationException("The folder was disconnected during indexing.");
            _clips.Add(clip);
            try
            {
                if (source == null)
                    SaveIndexLocked();
                else if (++_unflushedImportedEntries >= ImportIndexBatchSize)
                    SaveIndexLocked();
            }
            catch (Exception error)
            {
                _clips.Remove(clip);
                if (wrapIndexPersistenceFailure)
                    throw new IndexPersistenceException(error);
                throw;
            }
            IndexSetLocked(clip);
        }
        return clip;
    }

    public async Task<ClipImportSummary> ScanConnectedFolderAsync(
        string folderId, IProgress<ClipImportProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        await _scanGate.WaitAsync(cancellationToken);
        try
        {
            ConnectedClipFolder source;
            HashSet<string> existing;
            HashSet<string> ignored;
            lock (_lock)
            {
                source = CopyFolder(_folders.FirstOrDefault(f => f.Id == folderId)
                    ?? throw new ArgumentException("Unknown linked clip folder.", nameof(folderId)));
                existing = new HashSet<string>(
                    _clips.Select(c => SafeNormalize(c.OriginalFilePath)), ClipLibraryPaths.FileComparer);
                ignored = new HashSet<string>(_ignoredImportedPaths, ClipLibraryPaths.FileComparer);
            }

            // Explicit import only; existence check and enumeration run on a worker thread
            // so a disconnected drive never stalls the UI thread.
            var discovery = await Task.Run<VideoDiscoveryResult?>(() =>
                Directory.Exists(source.Path)
                    ? ClipLibraryPaths.DiscoverVideosWithLimits(source.Path, source.IncludeSubfolders, cancellationToken)
                    : null, cancellationToken);
            if (discovery is null)
                return new ClipImportSummary { FolderUnavailable = true };
            var media = discovery.Videos;
            int imported = 0, already = 0, skipped = 0, failed = 0, processed = 0;
            int thumbnailsStarted = 0;
            var pending = new List<string>();
            foreach (var path in media)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (ignored.Contains(path)) skipped++;
                else if (!existing.Add(path)) already++;
                else pending.Add(path);
            }
            int preExamined = skipped + already;

            void ReportProgress(int examined) => progress?.Report(new ClipImportProgress
            {
                Examined = examined, TotalDiscovered = media.Count,
                Imported = Volatile.Read(ref imported), AlreadyIndexed = already,
                Ignored = skipped, Failed = Volatile.Read(ref failed)
            });
            if (preExamined > 0 || pending.Count == 0) ReportProgress(preExamined);

            // Probing is the slow part; three ffprobe workers at most.
            // Registration itself mutates the index under _lock.
            await Parallel.ForEachAsync(pending,
                new ParallelOptions { MaxDegreeOfParallelism = 3, CancellationToken = cancellationToken },
                async (path, ct) =>
                {
                    try
                    {
                        await RegisterOriginalAsync(path, source.DisplayName, source,
                            trackNames: null,
                            thumbnail: Interlocked.Increment(ref thumbnailsStarted) <= 16, ct);
                        Interlocked.Increment(ref imported);
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                    // An unconfirmed worker exit aborts the whole scan (and cancels the other workers).
                    catch (Exception error) when (error is MediaWorkerExitUnconfirmedException or LocalClip.Core.Audio.MediaWorkerCleanupException) { throw; }
                    catch (Exception)
                    {
                        Interlocked.Increment(ref failed); // Later manual rescan may retry.
                    }
                    int done = Interlocked.Increment(ref processed);
                    if (done % 25 == 0 || done == pending.Count)
                        ReportProgress(preExamined + done);
                    if (done % 100 == 0)
                        await Task.Delay(25, ct);
                });
            return new ClipImportSummary
            {
                TotalDiscovered = media.Count, Imported = Volatile.Read(ref imported),
                AlreadyIndexed = already, Ignored = skipped, Failed = Volatile.Read(ref failed),
                ScanLimitReached = discovery.ScanLimitReached,
                ScanLimitDescription = discovery.LimitDescription
            };
        }
        finally
        {
            // Bound metadata writes while processing huge libraries and save
            // partial progress even when the user cancels to resume gameplay.
            try
            {
                lock (_lock)
                    if (_unflushedImportedEntries > 0) SaveIndexLocked();
            }
            finally { _scanGate.Release(); }
        }
    }

    public async Task RescanMediaFolderAsync(string originalsDir,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(originalsDir)) return;
        await _scanGate.WaitAsync(cancellationToken);
        try
        {
            var discovered = await Task.Run(() =>
            {
                var files = new List<string>();
                if (!Directory.Exists(originalsDir)) return files;
                try
                {
                    foreach (var file in Directory.EnumerateFiles(originalsDir, "*.mkv",
                                 SearchOption.TopDirectoryOnly))
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        if (ClipLibraryPaths.IsReparsePoint(file)) continue;
                        files.Add(ClipLibraryPaths.Normalize(file));
                    }
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or DirectoryNotFoundException)
                {
                    // Originals folder became unavailable mid-scan; return what was found so far.
                }
                return files;
            }, cancellationToken);

            foreach (var path in discovered)
            {
                cancellationToken.ThrowIfCancellationRequested();
                bool alreadyKnown;
                lock (_lock) alreadyKnown = FindByPathLocked(path) != null;
                if (alreadyKnown) continue;
                try
                {
                    await RegisterOriginalAsync(path, "Discovered Original", null,
                        trackNames: null, thumbnail: true, cancellationToken,
                        wrapIndexPersistenceFailure: true);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
                catch (Exception error) when (error is MediaWorkerExitUnconfirmedException or LocalClip.Core.Audio.MediaWorkerCleanupException) { throw; }
                catch (IndexPersistenceException error)
                {
                    ExceptionDispatchInfo.Capture(error.InnerException!).Throw();
                }
                catch (Exception)
                {
                    // Skip a single unreadable or corrupt file so the rest of the folder still indexes.
                }
            }
        }
        finally
        {
            _scanGate.Release();
        }
    }

    public async Task<string> EnsureThumbnailAsync(string clipId,
        CancellationToken cancellationToken = default)
    {
        ClipMetadata? clip = GetClipById(clipId);
        if (clip is null || !clip.IsAvailable) return "";
        if (!string.IsNullOrWhiteSpace(clip.ThumbnailPath) &&
            File.Exists(clip.ThumbnailPath)) return clip.ThumbnailPath;
        string originalPath = clip.OriginalFilePath;
        string folderId = clip.ConnectedFolderId;
        string target = Path.Combine(_thumbnailsDir, clip.Id + ".jpg");
        string generated = await _prober.GenerateThumbnailAsync(
            originalPath, target, Math.Min(1d, clip.DurationSeconds / 2d),
            cancellationToken);
        if (File.Exists(generated))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!TryUpdateExistingClip(clip, originalPath, folderId, current => current.ThumbnailPath = generated))
                return "";
        }
        return generated;
    }

    public bool RenameClip(string id, string newTitle)
    {
        if (string.IsNullOrWhiteSpace(newTitle)) return false;
        lock (_lock)
        {
            var clip = _clips.FirstOrDefault(c => c.Id == id);
            if (clip is null || _pendingRemoval.Contains(id)) return false;
            string original = clip.Title;
            clip.Title = newTitle.Trim();
            try { SaveIndexLocked(); return true; }
            catch { clip.Title = original; throw; }
        }
    }

    /// <summary>Never deletes an externally linked source file.</summary>
    public bool DeleteClip(string id, bool moveToRecycleBin = true)
    {
        lock (_lock)
        {
            var clip = _clips.FirstOrDefault(c => c.Id == id);
            if (clip is null || _pendingRemoval.Contains(id)) return false;
            if (clip.IsImported)
            {
                string key = SafeNormalize(clip.OriginalFilePath);
                PersistSourceMembershipChangeLocked(() =>
                {
                    _ignoredImportedPaths.Add(key);
                    _clips.Remove(clip);
                });
                IndexRemoveLocked(clip);
                DeleteCacheFiles(clip);
                return true;
            }

            if (File.Exists(clip.OriginalFilePath))
            {
                if (moveToRecycleBin)
                {
                    if (!SendToRecycleBin(clip.OriginalFilePath)) return false;
                }
                else File.Delete(clip.OriginalFilePath);
            }

            // Existing Flick-original deletion semantics, never applied to imports.
            if (!string.IsNullOrEmpty(clip.ExportedFilePath) &&
                File.Exists(clip.ExportedFilePath))
            {
                try { File.Delete(clip.ExportedFilePath); } catch { }
            }
            int index = _clips.IndexOf(clip);
            _clips.RemoveAt(index);
            try { SaveIndexLocked(); }
            catch { _clips.Insert(index, clip); throw; }
            IndexRemoveLocked(clip);
            DeleteCacheFiles(clip);
            return true;
        }
    }

    /// <summary>
    /// Deletes several clips with one Recycle Bin operation and one index write (the shelf's
    /// batch delete), without holding the library lock during the shell operation:
    /// <list type="number">
    /// <item>Under the lock, the targets are snapshotted and marked as pending removal (a
    /// concurrent <see cref="DeleteClip"/> or <see cref="DeleteClips"/> skips them).</item>
    /// <item>Outside the lock, Flick originals go to the Recycle Bin (or are deleted).</item>
    /// <item>Under the lock again, entries whose original is really gone, and imported entries,
    /// are removed and persisted once; anything else keeps its entry and is reported as failed.</item>
    /// </list>
    /// Imported clips only leave the library; their files stay. If the index (or the folder
    /// registry) cannot be written, both are restored in memory and on disk and the error is
    /// thrown. Originals already moved to the Recycle Bin or deleted are not restored, which
    /// is the same contract as <see cref="DeleteClip"/>.
    /// <para>With <paramref name="recycleOnly"/> (the storage cap, which runs unattended, often
    /// mid-game) no dialog can appear: only originals the Recycle Bin will really take are handed to
    /// the shell, without the permanent-delete warning. An original that can't be recycled (no
    /// Recycle Bin on its drive, the bin turned off or too small) stays put and is reported as failed.</para>
    /// </summary>
    public ClipDeleteBatch DeleteClips(IEnumerable<string> ids, bool moveToRecycleBin = true, bool recycleOnly = false)
    {
        ArgumentNullException.ThrowIfNull(ids);
        var requested = ids.Where(id => !string.IsNullOrWhiteSpace(id)).Distinct(StringComparer.Ordinal).ToList();
        var failed = new List<string>();
        var owned = new List<(ClipMetadata Clip, string Original, string Export)>();
        var imported = new List<(ClipMetadata Clip, string Original)>();
        var marked = new List<string>();

        // 1. Snapshot and mark, under the lock.
        lock (_lock)
        {
            foreach (string id in requested)
            {
                var clip = _clips.FirstOrDefault(c => c.Id == id);
                if (clip == null || _pendingRemoval.Contains(id)) { failed.Add(id); continue; }
                _pendingRemoval.Add(id);
                marked.Add(id);
                if (clip.IsImported) imported.Add((clip, clip.OriginalFilePath));
                else owned.Add((clip, clip.OriginalFilePath, clip.ExportedFilePath ?? ""));
            }
        }

        if (marked.Count == 0) return new ClipDeleteBatch(Array.Empty<string>(), failed, 0);
        var removed = new List<ClipMetadata>();
        try
        {
            // 2. The shell operation, with the lock released.
            BeforeBatchFileOperation?.Invoke(marked);
            var onDisk = owned.Where(t => File.Exists(t.Original)).Select(t => t.Original).ToList();
            if (moveToRecycleBin && recycleOnly) onDisk = onDisk.Where(RecycleBinProbe.WillRecycle).ToList();
            if (onDisk.Count > 0)
            {
                if (moveToRecycleBin) SendToRecycleBin(onDisk, nukeWarning: !recycleOnly);
                else foreach (string path in onDisk)
                    try { File.Delete(path); } catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
            }
            var ownedGone = new List<(ClipMetadata Clip, string Original)>();
            foreach (var target in owned)
            {
                if (File.Exists(target.Original)) { failed.Add(target.Clip.Id); continue; }
                ownedGone.Add((target.Clip, target.Original));
                // Existing Flick-original deletion semantics, never applied to imports.
                if (target.Export.Length > 0 && File.Exists(target.Export))
                    try { File.Delete(target.Export); } catch { }
            }

            // 3. Commit what is really gone, under the lock; anything that changed meanwhile stays.
            lock (_lock)
            {
                bool Current(ClipMetadata clip, string original) =>
                    _clips.Contains(clip) && string.Equals(clip.OriginalFilePath, original, StringComparison.OrdinalIgnoreCase);
                var ownedRemoved = ownedGone.Where(t => Current(t.Clip, t.Original)).Select(t => t.Clip).ToList();
                var importedRemoved = imported.Where(t => Current(t.Clip, t.Original)).ToList();
                failed.AddRange(ownedGone.Where(t => !Current(t.Clip, t.Original)).Select(t => t.Clip.Id));
                failed.AddRange(imported.Where(t => !Current(t.Clip, t.Original)).Select(t => t.Clip.Id));
                removed.AddRange(ownedRemoved);
                removed.AddRange(importedRemoved.Select(t => t.Clip));
                if (removed.Count == 0) return new ClipDeleteBatch(Array.Empty<string>(), failed, 0);
                var removedSet = new HashSet<ClipMetadata>(removed);
                if (importedRemoved.Count > 0)
                {
                    // One persistence step for the folder registry and the index, rolled back together.
                    PersistSourceMembershipChangeLocked(() =>
                    {
                        foreach (var target in importedRemoved) _ignoredImportedPaths.Add(SafeNormalize(target.Original));
                        _clips.RemoveAll(removedSet.Contains);
                    });
                }
                else
                {
                    var before = _clips.ToArray();
                    _clips.RemoveAll(removedSet.Contains);
                    try { SaveIndexLocked(); }
                    catch { _clips.Clear(); _clips.AddRange(before); throw; }
                }
                foreach (var clip in removed) IndexRemoveLocked(clip);
            }
            foreach (var clip in removed) DeleteCacheFiles(clip); // Cache cleanup needs no lock.
            return new ClipDeleteBatch(removed.Select(c => c.Id).ToList(), failed,
                removed.Count(c => c.IsImported));
        }
        finally
        {
            lock (_lock) foreach (string id in marked) _pendingRemoval.Remove(id);
        }
    }

    private static bool SendToRecycleBin(string path) => SendToRecycleBin(new[] { path }) && !File.Exists(path);

    /// <summary>
    /// One shell operation for every path (a double-null-terminated list), so a batch is one
    /// Recycle Bin entry set and one undo step. The caller checks which files actually left.
    /// </summary>
    /// <param name="nukeWarning">Ask before destroying a file the bin can't take. Off only for
    /// <see cref="DeleteClips"/>' recycle-only mode, whose paths were checked first.</param>
    private static bool SendToRecycleBin(IReadOnlyCollection<string> paths, bool nukeWarning = true)
    {
        if (paths.Count == 0) return true;
        try
        {
            var shf = new SHFILEOPSTRUCT
            {
                wFunc = FoDelete,
                pFrom = string.Join('\0', paths) + '\0' + '\0',
                fFlags = (short)(FofAllowUndo | FofNoConfirmation | FofNoErrorUi |
                                 FofSilent | (nukeWarning ? FofWantNukeWarning : 0))
            };
            return SHFileOperation(ref shf) == 0 && !shf.fAnyOperationsAborted;
        }
        catch { return false; }
    }

    private ClipMetadata? FindByPathLocked(string path) =>
        _pathIndex.TryGetValue(path, out var clip) ? clip : null;

    /// <summary>Case-insensitive O(1) lookup by full original path.</summary>
    public ClipMetadata? FindByPath(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        string key = SafeNormalize(path);
        lock (_lock) return FindByPathLocked(key);
    }

    private void IndexSetLocked(ClipMetadata clip)
    {
        IndexRemoveLocked(clip);
        string key = SafeNormalize(clip.OriginalFilePath);
        _pathIndex[key] = clip;
        _pathKeyById[clip.Id] = key;
    }

    private void IndexRemoveLocked(ClipMetadata clip)
    {
        if (!_pathKeyById.Remove(clip.Id, out var key)) return;
        if (_pathIndex.TryGetValue(key, out var held) && held.Id == clip.Id)
            _pathIndex.Remove(key);
    }

    private void RebuildIndexLocked()
    {
        _pathIndex.Clear();
        _pathKeyById.Clear();
        foreach (var c in _clips) IndexSetLocked(c);
    }

    private IEnumerable<string> CacheFilesFor(ClipMetadata clip)
    {
        yield return ClipLibraryPaths.ThumbnailPathFor(_root, clip.Id);
        yield return ClipLibraryPaths.SpritePathFor(_root, clip.Id);
        if (!string.IsNullOrWhiteSpace(clip.ThumbnailPath) && IsWithin(
                SafeNormalize(clip.ThumbnailPath), SafeNormalize(_thumbnailsDir)))
            yield return clip.ThumbnailPath;
    }

    private void DeleteCacheFiles(ClipMetadata clip)
    {
        foreach (var file in CacheFilesFor(clip))
            try { if (File.Exists(file)) File.Delete(file); } catch { }
    }

    private static string SafeNormalize(string path)
    {
        try { return ClipLibraryPaths.Normalize(path); }
        catch { return path; }
    }

    private static bool IsWithin(string path, string root) =>
        ClipLibraryPaths.FileComparer.Equals(path, root) ||
        path.StartsWith(root + Path.DirectorySeparatorChar,
            StringComparison.OrdinalIgnoreCase);

    private void LoadIndex()
    {
        lock (_lock)
        {
            if (!File.Exists(_metadataFile) && !File.Exists(DurableJson.BackupPath(_metadataFile))) return;
            try
            {
                bool fromBackup = false;
                List<ClipMetadata>? data = null;
                string? primaryError = null;
                try
                {
                    if (File.Exists(_metadataFile))
                    {
                        data = JsonSerializer.Deserialize<List<ClipMetadata>>(File.ReadAllText(_metadataFile));
                        if (data is null) primaryError = "Clip index contains no library array.";
                    }
                }
                catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException
                    or NotSupportedException or ArgumentException)
                {
                    primaryError = ex.Message;
                }
                if (data is null)
                {
                    if (!DurableJson.TryLoad<List<ClipMetadata>>(_metadataFile, out data, out fromBackup) || data is null || !fromBackup)
                        throw new InvalidDataException(primaryError ?? "Clip index contains no library array.");
                }
                var seen = new HashSet<string>(ClipLibraryPaths.FileComparer);
                var validated = new List<ClipMetadata>();
                foreach (var clip in data)
                {
                    // JSON nulls bypass non-null property initializers. Reject
                    // damaged records before the library exposes them to search,
                    // audio editing or source-ownership-sensitive deletion.
                    if (clip is null || string.IsNullOrWhiteSpace(clip.Id) ||
                        clip.Title is null || clip.TargetName is null ||
                        clip.AudioTracks is null || clip.AudioTracks.Any(track => track is null) ||
                        (!string.Equals(clip.SourceKind, "Flick", StringComparison.OrdinalIgnoreCase) &&
                         !string.Equals(clip.SourceKind, "Imported", StringComparison.OrdinalIgnoreCase)))
                        throw new InvalidDataException("Clip index contains a damaged entry. Back up or repair the original index before editing the library.");
                    if (string.IsNullOrWhiteSpace(clip.OriginalFilePath)) continue;
                    ValidateOrganization(clip); // Missing legacy fields keep safe model defaults; invalid fields preserve raw index.
                    var path = SafeNormalize(clip.OriginalFilePath);
                    if (seen.Add(path))
                    {
                        clip.OriginalFilePath = path;
                        validated.Add(clip); // Keep OFFLINE entries across unplug/restart.
                    }
                }
                // A later bad record cannot leave a partially loaded index that
                // appears complete. Existing recovery guards preserve raw bytes.
                _clips.AddRange(validated);
                foreach (var c in validated) IndexSetLocked(c);
                if (fromBackup)
                {
                    // Only a fully validated backup replaces the damaged primary, so
                    // the next Save's File.Replace rotates a valid file into .bak.
                    try { File.Copy(DurableJson.BackupPath(_metadataFile), _metadataFile, overwrite: true); }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
                    LastLoadWarning = "Your clip library was restored from a backup.";
                }
            }
            catch (Exception ex)
            {
                _indexReadFailed = true;
                LastLoadWarning = "Clip index unavailable; original metadata was preserved. " + ex.Message;
                // Leave the original JSON untouched for recovery.
            }
        }
    }

    private void LoadSources()
    {
        lock (_lock)
        {
            if (!File.Exists(_sourcesFile) && !File.Exists(DurableJson.BackupPath(_sourcesFile))) return;
            try
            {
                if (!DurableJson.TryLoad<SourcesState>(_sourcesFile, out var data, out var fromBackup) || data is null)
                    throw new InvalidDataException("Connected folder registry could not be read.");
                if (data.Folders is null || data.IgnoredImportedPaths is null)
                    throw new InvalidDataException("Connected folder registry contains a damaged section. Back up or repair the original registry before linking folders.");
                var seen = new HashSet<string>(ClipLibraryPaths.FileComparer);
                var validatedFolders = new List<ConnectedClipFolder>();
                foreach (var folder in data.Folders)
                {
                    if (folder is null || string.IsNullOrWhiteSpace(folder.Id) ||
                        folder.Path is null || folder.DisplayName is null)
                        throw new InvalidDataException("Connected folder registry contains a damaged folder entry. Back up or repair the original registry before linking folders.");
                    string path = SafeNormalize(folder.Path);
                    if (string.IsNullOrWhiteSpace(path) || !seen.Add(path)) continue;
                    folder.Path = path;
                    validatedFolders.Add(folder); // Offline folder registration persists.
                }
                var validatedIgnored = new List<string>();
                foreach (var path in data.IgnoredImportedPaths)
                {
                    if (path is null)
                        throw new InvalidDataException("Connected folder registry contains a damaged ignored-path entry. Back up or repair the original registry before linking folders.");
                    if (!string.IsNullOrWhiteSpace(path))
                        validatedIgnored.Add(SafeNormalize(path));
                }
                _folders.AddRange(validatedFolders);
                foreach (var path in validatedIgnored)
                    _ignoredImportedPaths.Add(path);
                if (fromBackup)
                {
                    try { File.Copy(DurableJson.BackupPath(_sourcesFile), _sourcesFile, overwrite: true); }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
                    if (string.IsNullOrEmpty(LastLoadWarning))
                        LastLoadWarning = "Your linked folders were restored from a backup.";
                }
            }
            catch (Exception ex)
            {
                _sourcesReadFailed = true;
                LastLoadWarning = "Connected folder registry unavailable; original metadata was preserved. " + ex.Message;
            }
        }
    }

    // The registry and index have separate atomic files. If the second
    // commit fails, compensate the first before reporting a failed change.
    // No media operation belongs in this metadata-only transaction.
    private void PersistSourceMembershipChangeLocked(Action change)
    {
        var beforeFolders = _folders.ToArray();
        var beforeClips = _clips.ToArray();
        var beforeIgnored = _ignoredImportedPaths.ToArray();
        int beforeUnflushed = _unflushedImportedEntries;
        bool sourcesCommitted = false;
        try
        {
            change();
            SaveSourcesLocked();
            sourcesCommitted = true;
            SaveIndexLocked();
        }
        catch (Exception saveError)
        {
            _folders.Clear(); _folders.AddRange(beforeFolders);
            _clips.Clear(); _clips.AddRange(beforeClips);
            _ignoredImportedPaths.Clear();
            foreach (string path in beforeIgnored) _ignoredImportedPaths.Add(path);
            _unflushedImportedEntries = beforeUnflushed;
            if (sourcesCommitted)
            {
                try { SaveSourcesLocked(); }
                catch (Exception rollbackError)
                {
                    _sourcesReadFailed = true;
                    LastLoadWarning = "The library change failed and its folder registry could not be restored. " +
                        "Media files were preserved. Back up and repair the library metadata before editing it again.";
                    throw new IOException(LastLoadWarning, new AggregateException(saveError, rollbackError));
                }
            }
            throw;
        }
    }

    private void SaveIndexLocked()
    {
        if (_indexReadFailed)
            throw new InvalidDataException("Flick preserved a damaged clips_index.json; back up or repair it before editing the library.");
        DurableJson.Save(_metadataFile, _clips);
        _unflushedImportedEntries = 0;
    }

    private void SaveSourcesLocked()
    {
        if (_sourcesReadFailed)
            throw new InvalidDataException("Flick preserved a damaged connected_sources.json; back up or repair it before linking folders.");
        DurableJson.Save(_sourcesFile, new SourcesState
        {
            Folders = _folders,
            IgnoredImportedPaths = _ignoredImportedPaths.ToList()
        });
    }
}
