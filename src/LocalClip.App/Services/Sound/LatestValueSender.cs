using System;
using System.Threading.Tasks;

namespace LocalClip.App.Services.Sound;

/// <summary>
/// Sends only the latest slider value: while one change is being applied, newer values replace
/// each other, and the newest is sent when the current one finishes. Dragging a volume slider
/// never queues up dozens of Windows calls. UI thread only.
/// </summary>
public sealed class LatestValueSender
{
    private readonly Func<float, Task> _send;
    private float? _pending;
    private bool _sending;

    public LatestValueSender(Func<float, Task> send) => _send = send ?? throw new ArgumentNullException(nameof(send));

    public bool IsSending => _sending;

    public async void Post(float value)
    {
        _pending = value;
        if (_sending) return;
        _sending = true;
        try
        {
            while (_pending is float next)
            {
                _pending = null;
                try { await _send(next); }
                catch (Exception error) { FlickLog.Write("Sound", "Couldn't apply a level: " + error.Message); }
            }
        }
        finally { _sending = false; }
    }
}
