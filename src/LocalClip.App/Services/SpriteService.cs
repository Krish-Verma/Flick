using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using LocalClip.Core.Media;
using LocalClip.Core.Models;
using LocalClip.Core.Rules;
using LocalClip.Core.Storage;

namespace LocalClip.App.Services;

/// <summary>
/// Hover-scrub sprite strips (spec 5.2, 6.2, 6.5). Cards ask for strips when they are
/// realized; strips are generated one at a time by a BelowNormal FFmpeg run, only while
/// Flick is idle and on screen, and cancelled as soon as idle ends. Decoding runs off the
/// UI thread into a small path+mtime LRU cache. Without a strip, cards keep their still.
/// </summary>
public sealed class SpriteService : IDisposable
{
    public const int MaximumQueued = 48;
    public const int MaximumCached = 16;
    public static readonly TimeSpan IdleCheckInterval = TimeSpan.FromSeconds(5);

    private readonly Func<ClipStorage> _storage;
    private readonly Func<MediaProber> _prober;
    private readonly LinkedList<string> _queue = new();          // most recent request first
    private readonly HashSet<string> _failed = new(StringComparer.Ordinal);
    private readonly object _cacheGate = new();
    private readonly Dictionary<string, (long Ticks, BitmapSource Image, long Access)> _cache = new(StringComparer.OrdinalIgnoreCase);
    private long _access;
    private CancellationTokenSource? _job;
    private Task? _jobTask;
    private bool _paused = true;
    private bool _disposed;
    private long _lastIdleCheckMs = long.MinValue;

    public SpriteService(Func<ClipStorage> storage, Func<MediaProber> prober)
    {
        _storage = storage ?? throw new ArgumentNullException(nameof(storage));
        _prober = prober ?? throw new ArgumentNullException(nameof(prober));
    }

    /// <summary>Raised on the UI thread when a strip was generated for this clip id.</summary>
    public event Action<string>? SpriteReady;
    public bool IsGenerating => _jobTask != null;
    public int PendingCount => _queue.Count;

    /// <summary>Hidden or minimized: stop now (the clip is re-queued) and start nothing new.</summary>
    public void Pause()
    {
        _paused = true;
        _job?.Cancel();
    }

    public void Resume() => _paused = false;

    /// <summary>A card for this clip is on screen: make a strip for it when Flick is next idle.</summary>
    public void Request(ClipMetadata clip)
    {
        if (_disposed || clip == null || clip.DurationSeconds <= 0) return;
        lock (_cacheGate)
            if (_failed.Contains(clip.Id)) return;
        var node = _queue.Find(clip.Id);
        if (node != null) _queue.Remove(node);
        _queue.AddFirst(clip.Id);
        while (_queue.Count > MaximumQueued) _queue.RemoveLast();
    }

    /// <summary>Forget queued work (the library was reloaded or the shelf scrolled far away).</summary>
    public void ClearQueue() => _queue.Clear();

    /// <summary>
    /// Called from the shell's status poll; evaluated at most every 5 s. Starts the next strip
    /// when idle and cancels the running one as soon as idle ends. Free when there is no work.
    /// </summary>
    public void OnIdleCheck(bool replayActive, bool appBusy, bool force = false)
    {
        if (_disposed || _paused) return;
        if (_jobTask == null && _queue.Count == 0) return;
        long now = Environment.TickCount64;
        if (!force && _lastIdleCheckMs != long.MinValue && now - _lastIdleCheckMs < (long)IdleCheckInterval.TotalMilliseconds) return;
        _lastIdleCheckMs = now;
        bool idle = !appBusy && IdleMonitor.IsIdle(replayActive);
        if (!idle) { _job?.Cancel(); return; }
        if (_jobTask != null) return;
        while (_queue.Count > 0)
        {
            string id = _queue.First!.Value;
            _queue.RemoveFirst();
            var clip = _storage().GetClipById(id);
            if (clip == null || clip.DurationSeconds <= 0) continue;
            var job = new CancellationTokenSource();
            _job = job;
            _jobTask = GenerateAsync(clip, job);
            return;
        }
    }

    private async Task GenerateAsync(ClipMetadata clip, CancellationTokenSource job)
    {
        string original = clip.OriginalFilePath;
        string target = _storage().SpritePathFor(clip);
        double duration = clip.DurationSeconds;
        try
        {
            // File checks run on the worker, never on the UI thread (spec 6.4).
            bool needed = await Task.Run(() => File.Exists(original) && !File.Exists(target), job.Token).ConfigureAwait(true);
            if (!needed) return;
            bool made = await _prober().GenerateSpriteStripAsync(original, target, duration, job.Token).ConfigureAwait(true);
            if (made && !_disposed) SpriteReady?.Invoke(clip.Id);
            else if (!made) lock (_cacheGate) _failed.Add(clip.Id);
        }
        catch (OperationCanceledException)
        {
            // Idle ended or the window was hidden: try again next time.
            if (!_disposed && _queue.Find(clip.Id) == null) _queue.AddFirst(clip.Id);
        }
        catch (Exception error)
        {
            lock (_cacheGate) _failed.Add(clip.Id); // An optional preview; the still thumbnail stays.
            FlickLog.Write("Sprites", "Sprite strip failed: " + error.Message);
        }
        finally
        {
            if (ReferenceEquals(_job, job)) _job = null;
            _jobTask = null;
            job.Dispose();
        }
    }

    /// <summary>
    /// The decoded strip for a clip, or null when it does not exist yet (the clip is then
    /// queued). File inspection and decoding run on a worker; results are cached by path and mtime.
    /// </summary>
    public async Task<BitmapSource?> GetAsync(ClipMetadata clip, CancellationToken cancellationToken = default)
    {
        if (_disposed || clip == null) return null;
        string path = _storage().SpritePathFor(clip);
        var image = await Task.Run(() => Load(path), cancellationToken).ConfigureAwait(true);
        if (image == null) Request(clip);
        return image;
    }

    private BitmapSource? Load(string path)
    {
        long ticks;
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists || info.Length == 0 || info.Length > 4 * 1024 * 1024) return null;
            ticks = info.LastWriteTimeUtc.Ticks;
        }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
        lock (_cacheGate)
        {
            if (_cache.TryGetValue(path, out var hit) && hit.Ticks == ticks)
            {
                _cache[path] = (hit.Ticks, hit.Image, ++_access);
                return hit.Image;
            }
        }
        try
        {
            byte[] bytes = File.ReadAllBytes(path);
            using var stream = new MemoryStream(bytes);
            var decoder = BitmapDecoder.Create(stream, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
            BitmapSource decoded = decoder.Frames[0];
            if (decoded.PixelWidth > SpriteStrip.StripWidth * 2 || decoded.PixelHeight > SpriteStrip.FrameHeight * 4) return null;
            int width = decoded.PixelWidth;
            int height = decoded.PixelHeight;
            BitmapSource pixelSource = decoded.Format == PixelFormats.Bgra32
                ? decoded
                : new FormatConvertedBitmap(decoded, PixelFormats.Bgra32, null, 0);
            int stride = width * 4;
            byte[] pixels = new byte[stride * height];
            pixelSource.CopyPixels(pixels, stride, 0);
            BitmapSource frame = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, pixels, stride);
            frame.Freeze();
            lock (_cacheGate)
            {
                _cache[path] = (ticks, frame, ++_access);
                while (_cache.Count > MaximumCached)
                    _cache.Remove(_cache.MinBy(entry => entry.Value.Access).Key);
            }
            return frame;
        }
        catch (Exception) { return null; }
    }

    /// <summary>Drops decoded strips and transient failure marks (window hidden or previews cleared).</summary>
    public void ClearCache()
    {
        lock (_cacheGate)
        {
            _cache.Clear();
            _failed.Clear();
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _queue.Clear();
        _job?.Cancel();
        ClearCache();
    }
}
