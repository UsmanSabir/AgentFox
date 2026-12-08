using System.Collections.Concurrent;

namespace TradingAgent.AhlAnalytics;

/// <summary>
/// Per-symbol, single-flight cache for daily AHL candles. Kept separate from the HTTP client so the
/// concurrency and failure-caching rules can be tested without a broker login or a real portal.
/// </summary>
internal sealed class AhlDailyCandleCache
{
    internal static readonly TimeSpan ShortHistoryRetryAfter = TimeSpan.FromMinutes(15);
    private readonly TimeProvider _clock;

    public AhlDailyCandleCache(TimeProvider? clock = null) => _clock = clock ?? TimeProvider.System;

    private readonly ConcurrentDictionary<string, Entry> _entries =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _gates =
        new(StringComparer.OrdinalIgnoreCase);

    public async Task<IReadOnlyList<AhlCandle>> GetAsync(
        string symbol,
        TimeSpan ttl,
        Func<CancellationToken, Task<IReadOnlyList<AhlCandle>>> loader,
        CancellationToken ct = default,
        int minimumCandles = 0,
        DateOnly? expectedThrough = null)
    {
        if (TryGetFresh(symbol, ttl, minimumCandles, expectedThrough, out var cached)) return cached;

        var gate = _gates.GetOrAdd(symbol, static _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            if (TryGetFresh(symbol, ttl, minimumCandles, expectedThrough, out cached)) return cached;

            var loaded = await loader(ct);
            // Never cache an outage or a rate-limit response masquerading as an empty series.
            if (loaded.Count > 0)
                _entries[symbol] = new Entry(_clock.GetUtcNow(), loaded);
            return loaded;
        }
        finally
        {
            gate.Release();
        }
    }

    private bool TryGetFresh(
        string symbol, TimeSpan ttl, int minimumCandles, DateOnly? expectedThrough, out IReadOnlyList<AhlCandle> candles)
    {
        if (_entries.TryGetValue(symbol, out var entry))
        {
            // A short response is not proof of listing age, and a response containing today's bar
            // is not settled history even when its COUNT is complete. Bound retries for both cases
            // without bypassing single-flight loading. Otherwise an early, zero-range daily bar can
            // remain the scanner's answer for the full twelve-hour cache lifetime.
            //
            // A response that does not yet reach the last completed session is retried on the same
            // bound. MEASURED 2026-12-08: the portal publishes a session's daily bar the NEXT MORNING,
            // after an agent starting at 08:45 has already read, so Tuesday's first read ended on
            // Friday and the twelve-hour lifetime then kept Monday off every chart for the whole day.
            if ((entry.Candles.Count < minimumCandles
                    || ContainsCurrentPktSession(entry.Candles)
                    || (expectedThrough is { } expected && LatestSession(entry.Candles) is { } latest && latest < expected))
                && ttl > ShortHistoryRetryAfter)
                ttl = ShortHistoryRetryAfter;
            if (_clock.GetUtcNow() - entry.StoredAt < ttl)
            {
                candles = entry.Candles;
                return true;
            }
        }

        candles = [];
        return false;
    }

    private bool ContainsCurrentPktSession(IReadOnlyList<AhlCandle> candles)
    {
        var today = AhlCandleSource.PktSessionDate(_clock.GetUtcNow());
        return candles.Any(candle => SessionOf(candle) == today);
    }

    private static DateOnly? LatestSession(IReadOnlyList<AhlCandle> candles)
    {
        DateOnly? latest = null;
        foreach (var candle in candles)
            if (SessionOf(candle) is { } date && (latest is null || date > latest)) latest = date;
        return latest;
    }

    private static DateOnly? SessionOf(AhlCandle candle) =>
        candle.Date is { Length: >= 10 } stamp
        && DateOnly.TryParseExact(
            stamp[..10], "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.None, out var date)
            ? date
            : null;

    private sealed record Entry(DateTimeOffset StoredAt, IReadOnlyList<AhlCandle> Candles);
}
