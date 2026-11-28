using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using System.Threading.Tasks;

namespace LocalClip.Core.Ipc;

/// <summary>
/// Routes one helper stdout line to its waiting request, a late save reply or the
/// event dispatcher. Process-free so the save settlement rules are testable.
/// </summary>
public sealed class CaptureHostMessageRouter
{
    private readonly ConcurrentDictionary<string, TaskCompletionSource<IpcResponse>> _pending = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, string> _saveRequests = new(StringComparer.Ordinal); // request id -> save id
    private readonly ConcurrentDictionary<string, string> _lateSaves = new(StringComparer.Ordinal);    // timed-out request id -> save id
    private readonly ConcurrentDictionary<string, byte> _answeredRejections = new(StringComparer.Ordinal);
    // Saves settled by a late rejection reply. The caller only saw a timeout, so the
    // helper's terminal event is still forwarded once, without settling anything again.
    private readonly ConcurrentDictionary<string, byte> _lateSettled = new(StringComparer.Ordinal);
    private readonly PendingReplaySaves _saves;
    private readonly Action<string, JsonElement?> _dispatchEvent;
    private readonly Action _pendingSavesChanged;

    public CaptureHostMessageRouter(PendingReplaySaves saves, Action<string, JsonElement?> dispatchEvent, Action pendingSavesChanged)
    {
        _saves = saves ?? throw new ArgumentNullException(nameof(saves));
        _dispatchEvent = dispatchEvent ?? throw new ArgumentNullException(nameof(dispatchEvent));
        _pendingSavesChanged = pendingSavesChanged ?? throw new ArgumentNullException(nameof(pendingSavesChanged));
    }

    /// <summary>Timed-out save requests still waiting for the helper's reply.</summary>
    public int LateHandlerCount => _lateSaves.Count;

    /// <param name="saveId">Set for save_replay requests so a rejection settles that save.</param>
    public Task<IpcResponse> Register(string id, string? saveId = null)
    {
        var tcs = new TaskCompletionSource<IpcResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (saveId != null) _saveRequests[id] = saveId;
        _pending[id] = tcs;
        return tcs.Task;
    }

    /// <summary>Forget a request that was never written to the helper.</summary>
    public void Cancel(string id)
    {
        _pending.TryRemove(id, out _);
        _saveRequests.TryRemove(id, out _);
    }

    /// <summary>
    /// Fail a request that is still waiting. A save request's reply that arrives
    /// afterwards still settles a rejected save instead of being dropped.
    /// Returns false when the reply already won the race.
    /// </summary>
    public bool Expire(string id, Exception error)
    {
        // Register the late route before removing the waiter, so a reply racing
        // this timeout always finds one or the other.
        bool isSave = _saveRequests.TryGetValue(id, out var saveId);
        if (isSave) _lateSaves[id] = saveId!;
        if (_pending.TryRemove(id, out var waiting))
        {
            _saveRequests.TryRemove(id, out _);
            waiting.TrySetException(error);
            return true;
        }
        if (isSave) _lateSaves.TryRemove(id, out _);
        return false;
    }

    /// <summary>
    /// Forget late save routes and answered rejections, which only make sense for
    /// the helper that produced them. Called when a new helper starts.
    /// </summary>
    public void ResetSaveRoutes()
    {
        _lateSaves.Clear();
        _answeredRejections.Clear();
        _lateSettled.Clear();
    }

    public void FailAll(Exception error)
    {
        foreach (var entry in _pending)
            if (_pending.TryRemove(entry.Key, out var request)) request.TrySetException(error);
        _saveRequests.Clear();
        _lateSaves.Clear();
        _answeredRejections.Clear();
        _lateSettled.Clear();
    }

    /// <param name="onResponseMatched">Runs on this reader thread just before a waiting request is
    /// resolved, so the client can record that this helper answered before its caller resumes.</param>
    public void RouteLine(string line, Action? onResponseMatched = null)
    {
        using var doc = JsonDocument.Parse(line);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object) return;

        if (root.TryGetProperty("id", out var idProp) && idProp.ValueKind == JsonValueKind.String &&
            !string.IsNullOrEmpty(idProp.GetString()))
        {
            RouteResponse(onResponseMatched, new IpcResponse
            {
                Id = idProp.GetString()!,
                Ok = root.TryGetProperty("ok", out var okProp) && okProp.ValueKind == JsonValueKind.True,
                Error = root.TryGetProperty("error", out var errProp) && errProp.ValueKind == JsonValueKind.String ? errProp.GetString() : null,
                Result = root.TryGetProperty("result", out var resProp) ? resProp.Clone() : null
            });
        }
        else if (root.TryGetProperty("event", out var evProp) && evProp.ValueKind == JsonValueKind.String)
        {
            JsonElement? data = root.TryGetProperty("data", out var dataProp) ? dataProp.Clone() : null;
            RouteEvent(evProp.GetString() ?? "", data);
        }
    }

    private void RouteResponse(Action? onResponseMatched, IpcResponse response)
    {
        if (_pending.TryRemove(response.Id, out var waiting))
        {
            try
            {
                onResponseMatched?.Invoke();
                // Settle on this reader thread, before the helper's matching
                // save_failed event is read, so that event can be recognised as
                // already reported to the caller.
                if (_saveRequests.TryRemove(response.Id, out var saveId) && !response.Ok)
                {
                    _answeredRejections[saveId] = 0;
                    if (_saves.Acknowledge(saveId, accepted: false)) _pendingSavesChanged();
                }
            }
            finally
            {
                waiting.TrySetResult(response);
            }
            return;
        }
        if (!_lateSaves.TryRemove(response.Id, out var lateSave)) return;
        try
        {
            if (_saves.Acknowledge(lateSave, response.Ok))
            {
                _lateSettled[lateSave] = 0;
                _pendingSavesChanged();
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[CaptureHost IPC] Late save reply handling failed: {ex.Message}");
        }
    }

    /// <summary>Routes one parsed helper event (also the client's test seam).</summary>
    public void RouteEvent(string name, JsonElement? data)
    {
        if (name is not ("replay_saved" or "save_failed"))
        {
            _dispatchEvent(name, data);
            return;
        }

        // A malformed terminal event can neither index a clip nor settle a save.
        if (!TryReadTerminal(name, data, out string saveId)) return;

        // The caller already received this rejection as the request's reply.
        // Forwarding the helper's save_failed too would report it twice.
        if (name == "save_failed" && _answeredRejections.TryRemove(saveId, out _))
        {
            if (_saves.Complete(saveId)) _pendingSavesChanged();
            return;
        }

        // Drop stale or duplicate terminal events before any subscriber can index a
        // clip or change health. A claimed completion still counts as a pending save.
        if (!_saves.TryClaimCompletion(saveId))
        {
            if (name == "save_failed" && _lateSettled.TryRemove(saveId, out _)) _dispatchEvent(name, data);
            return;
        }
        _lateSettled.TryRemove(saveId, out _);
        try
        {
            _dispatchEvent(name, data);
        }
        finally
        {
            // Subscribers begin their work synchronously before a successful native
            // save stops protecting the updater gate; a throwing subscriber must not
            // leave the save pending forever.
            if (_saves.FinishCompletion(saveId)) _pendingSavesChanged();
        }
    }

    private static bool TryReadTerminal(string name, JsonElement? data, out string saveId)
    {
        saveId = "";
        if (data is not JsonElement terminal || terminal.ValueKind != JsonValueKind.Object ||
            !terminal.TryGetProperty("save_id", out var identity) || identity.ValueKind != JsonValueKind.String ||
            string.IsNullOrWhiteSpace(identity.GetString())) return false;
        if (name == "replay_saved")
        {
            if (!terminal.TryGetProperty("path", out var path) || path.ValueKind != JsonValueKind.String ||
                string.IsNullOrWhiteSpace(path.GetString())) return false;
            if (terminal.TryGetProperty("tracks", out var tracks))
            {
                if (tracks.ValueKind != JsonValueKind.Array) return false;
                foreach (var track in tracks.EnumerateArray())
                    if (track.ValueKind != JsonValueKind.String) return false;
            }
        }
        saveId = identity.GetString()!;
        return true;
    }
}
