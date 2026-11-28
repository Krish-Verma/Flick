using System;

namespace LocalClip.Core.Rules;

/// <summary>What to log for one observed error.</summary>
/// <param name="WriteFull">First sighting of this error: log the full details (stack).</param>
/// <param name="Summary">A short counter line to log instead, or null to log nothing.</param>
public readonly record struct ErrorLogDecision(bool WriteFull, string? Summary);

/// <summary>
/// Keeps the global error handlers from flooding the log and the banner queue when
/// something throws in a loop. The first occurrence of an error (type + message)
/// is logged in full; repeats are counted and written as "(repeated N times)" at
/// most once per <see cref="SummaryInterval"/>, or when a different error arrives.
/// The recovered-error banner may be posted at most once per <see cref="BannerInterval"/>.
/// Thread-safe; pure apart from the caller-supplied clock.
/// </summary>
public sealed class ErrorReportThrottle
{
    public static readonly TimeSpan DefaultInterval = TimeSpan.FromSeconds(10);
    private readonly object _gate = new();
    private string? _lastKey;
    private int _unreportedRepeats;
    private DateTime _lastSummaryUtc;
    private DateTime? _lastBannerUtc;

    public ErrorReportThrottle(TimeSpan? bannerInterval = null, TimeSpan? summaryInterval = null)
    {
        BannerInterval = bannerInterval ?? DefaultInterval;
        SummaryInterval = summaryInterval ?? DefaultInterval;
    }

    public TimeSpan BannerInterval { get; }
    public TimeSpan SummaryInterval { get; }

    public static string KeyFor(string? type, string? message) => (type ?? "") + "|" + (message ?? "");

    public ErrorLogDecision Observe(string key, DateTime nowUtc)
    {
        lock (_gate)
        {
            if (key == _lastKey)
            {
                _unreportedRepeats++;
                if (nowUtc - _lastSummaryUtc < SummaryInterval) return new(false, null);
                string summary = $"(repeated {_unreportedRepeats} times)";
                _unreportedRepeats = 0;
                _lastSummaryUtc = nowUtc;
                return new(false, summary);
            }
            string? previous = _unreportedRepeats > 0 ? $"Previous error (repeated {_unreportedRepeats} times)" : null;
            _lastKey = key;
            _unreportedRepeats = 0;
            _lastSummaryUtc = nowUtc;
            return new(true, previous);
        }
    }

    /// <summary>True when the recovered-error banner may be posted now (and records the post).</summary>
    public bool TryPostBanner(DateTime nowUtc)
    {
        lock (_gate)
        {
            if (_lastBannerUtc is { } last && nowUtc - last < BannerInterval) return false;
            _lastBannerUtc = nowUtc;
            return true;
        }
    }
}
