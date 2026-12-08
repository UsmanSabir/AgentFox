using TradingAgent.AhlAnalytics;

namespace AgentFox.ChannelTests;

[TestClass]
public sealed class AhlDailyCandleCacheTests
{
    [TestMethod]
    public async Task ShortResponseExpiresAtRetryBoundary_AndCanRecoverToFullDepth()
    {
        var clock = new TestClock();
        var cache = new AhlDailyCandleCache(clock);
        var loads = 0;
        Task<IReadOnlyList<AhlCandle>> Load(CancellationToken _)
        {
            loads++;
            return Task.FromResult<IReadOnlyList<AhlCandle>>(
                Enumerable.Range(0, loads == 1 ? 14 : 260).Select(_ => Bar()).ToList());
        }

        await cache.GetAsync("NEW", TimeSpan.FromHours(12), Load, minimumCandles: 260);
        clock.Now += AhlDailyCandleCache.ShortHistoryRetryAfter - TimeSpan.FromSeconds(1);
        await cache.GetAsync("NEW", TimeSpan.FromHours(12), Load, minimumCandles: 260);
        Assert.AreEqual(1, loads);
        clock.Now += TimeSpan.FromSeconds(1);
        var recovered = await cache.GetAsync("NEW", TimeSpan.FromHours(12), Load, minimumCandles: 260);
        Assert.AreEqual(2, loads);
        Assert.AreEqual(260, recovered.Count);
        clock.Now += TimeSpan.FromHours(1);
        await cache.GetAsync("NEW", TimeSpan.FromHours(12), Load, minimumCandles: 260);
        Assert.AreEqual(2, loads, "Full history keeps the configured TTL.");
    }

    [TestMethod]
    public async Task FullHistoryContainingCurrentSessionExpiresAtRetryBoundary()
    {
        var clock = new TestClock();
        var cache = new AhlDailyCandleCache(clock);
        var loads = 0;
        Task<IReadOnlyList<AhlCandle>> Load(CancellationToken _)
        {
            loads++;
            return Task.FromResult<IReadOnlyList<AhlCandle>>(
                Enumerable.Range(0, 260)
                    .Select(i => Bar(i == 259 ? "2026-09-14 16:00:00" : "2026-09-11 16:00:00"))
                    .ToList());
        }

        await cache.GetAsync("LIVE", TimeSpan.FromHours(12), Load, minimumCandles: 260);
        clock.Now += AhlDailyCandleCache.ShortHistoryRetryAfter - TimeSpan.FromSeconds(1);
        await cache.GetAsync("LIVE", TimeSpan.FromHours(12), Load, minimumCandles: 260);
        Assert.AreEqual(1, loads, "A forming daily response still coalesces nearby reads.");

        clock.Now += TimeSpan.FromSeconds(1);
        await cache.GetAsync("LIVE", TimeSpan.FromHours(12), Load, minimumCandles: 260);
        Assert.AreEqual(2, loads, "Today's forming bar must not stay frozen for twelve hours.");
    }

    [TestMethod]
    public async Task FullSettledHistoryKeepsConfiguredTtl()
    {
        var clock = new TestClock();
        var cache = new AhlDailyCandleCache(clock);
        var loads = 0;
        Task<IReadOnlyList<AhlCandle>> Load(CancellationToken _)
        {
            loads++;
            return Task.FromResult<IReadOnlyList<AhlCandle>>(
                Enumerable.Range(0, 260).Select(_ => Bar("2026-09-11 16:00:00")).ToList());
        }

        await cache.GetAsync("SETTLED", TimeSpan.FromHours(12), Load, minimumCandles: 260);
        clock.Now += TimeSpan.FromHours(1);
        await cache.GetAsync("SETTLED", TimeSpan.FromHours(12), Load, minimumCandles: 260);

        Assert.AreEqual(1, loads, "Only a forming or short series gets the shortened TTL.");
    }

    [TestMethod]
    public async Task SeriesBehindTheLastCompletedSessionIsRetriedAtTheShortBound()
    {
        // MEASURED 2026-12-08: Tuesday's first read ended on Friday because the portal had not published
        // Monday yet, and the twelve-hour lifetime kept Monday off the charts all day.
        var clock = new TestClock();
        var cache = new AhlDailyCandleCache(clock);
        var loads = 0;
        Task<IReadOnlyList<AhlCandle>> Load(CancellationToken _)
        {
            loads++;
            // The clock reads Monday 2026-09-14 in PKT, so the last completed session is Friday the 11th.
            var last = loads == 1 ? "2026-09-10 16:00:00" : "2026-09-11 16:00:00";
            return Task.FromResult<IReadOnlyList<AhlCandle>>(
                Enumerable.Range(0, 260).Select(i => Bar(i == 259 ? last : "2026-09-09 16:00:00")).ToList());
        }
        var expected = new DateOnly(2026, 9, 11);

        await cache.GetAsync("LAG", TimeSpan.FromHours(12), Load, minimumCandles: 260, expectedThrough: expected);
        clock.Now += AhlDailyCandleCache.ShortHistoryRetryAfter;
        await cache.GetAsync("LAG", TimeSpan.FromHours(12), Load, minimumCandles: 260, expectedThrough: expected);
        Assert.AreEqual(2, loads, "A series missing the last completed session must not stay for twelve hours.");

        clock.Now += TimeSpan.FromHours(1);
        await cache.GetAsync("LAG", TimeSpan.FromHours(12), Load, minimumCandles: 260, expectedThrough: expected);
        Assert.AreEqual(2, loads, "Once current it keeps the configured TTL.");
    }

    [TestMethod]
    public void LastSessionBeforeSkipsTheWeekendAndHolidays()
    {
        var calendar = new HolidayCalendar(new DateOnly(2026, 12, 7));
        Assert.AreEqual(new DateOnly(2026, 12, 4), AhlCandleSource.LastSessionBefore(calendar, new DateOnly(2026, 12, 8)),
            "Monday a holiday: Tuesday expects Friday.");
        Assert.AreEqual(new DateOnly(2026, 12, 8), AhlCandleSource.LastSessionBefore(calendar, new DateOnly(2026, 12, 9)));
        Assert.AreEqual(new DateOnly(2026, 12, 4), AhlCandleSource.LastSessionBefore(calendar, new DateOnly(2026, 12, 6)));
    }

    private sealed class HolidayCalendar(DateOnly holiday) : TradingAgent.Market.IMarketCalendar
    {
        public TradingAgent.Market.MarketStatus GetStatus(DateTime? utcNow = null) => default;
        public bool IsTradingDay(DateOnly date) =>
            date != holiday && date.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday);
    }

    [TestMethod]
    public void PktSessionDateUsesTheExchangeDateRatherThanTheUtcDate()
    {
        var beforePktMidnight = new DateTimeOffset(2026, 9, 14, 18, 59, 59, TimeSpan.Zero);
        var afterPktMidnight = beforePktMidnight.AddSeconds(1);

        Assert.AreEqual(new DateOnly(2026, 9, 14), AhlCandleSource.PktSessionDate(beforePktMidnight));
        Assert.AreEqual(new DateOnly(2026, 9, 15), AhlCandleSource.PktSessionDate(afterPktMidnight));
    }

    [TestMethod]
    public async Task ShortHistoryNeverExtendsAShorterConfiguredTtl()
    {
        var clock = new TestClock();
        var cache = new AhlDailyCandleCache(clock);
        var loads = 0;
        Task<IReadOnlyList<AhlCandle>> Load(CancellationToken _)
        {
            loads++;
            return Task.FromResult<IReadOnlyList<AhlCandle>>([Bar()]);
        }
        await cache.GetAsync("NEW", TimeSpan.FromMinutes(1), Load, minimumCandles: 260);
        clock.Now += TimeSpan.FromMinutes(1);
        await cache.GetAsync("NEW", TimeSpan.FromMinutes(1), Load, minimumCandles: 260);
        Assert.AreEqual(2, loads);
    }

    private sealed class TestClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 9, 14, 5, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    [TestMethod]
    public async Task RepeatedSymbolRead_UsesOnePortalLoad()
    {
        var cache = new AhlDailyCandleCache();
        var loads = 0;

        Task<IReadOnlyList<AhlCandle>> Load(CancellationToken _) 
        {
            loads++;
            return Task.FromResult<IReadOnlyList<AhlCandle>>([Bar()]);
        }

        await cache.GetAsync("OGDC", TimeSpan.FromHours(12), Load);
        await cache.GetAsync("ogdc", TimeSpan.FromHours(12), Load);

        Assert.AreEqual(1, loads, "Symbols are case-insensitive and must share the daily cache.");
    }

    [TestMethod]
    public async Task ConcurrentColdReads_AreSingleFlightPerSymbol()
    {
        var cache = new AhlDailyCandleCache();
        var loads = 0;

        async Task<IReadOnlyList<AhlCandle>> Load(CancellationToken ct)
        {
            Interlocked.Increment(ref loads);
            await Task.Delay(20, ct);
            return [Bar()];
        }

        await Task.WhenAll(Enumerable.Range(0, 8)
            .Select(_ => cache.GetAsync("PPL", TimeSpan.FromHours(12), Load)));

        Assert.AreEqual(1, loads, "Concurrent monitor/UI reads must not duplicate the upstream GET.");
    }

    [TestMethod]
    public async Task EmptyFailureResponse_IsNotCached()
    {
        var cache = new AhlDailyCandleCache();
        var loads = 0;

        Task<IReadOnlyList<AhlCandle>> Load(CancellationToken _)
        {
            loads++;
            return Task.FromResult<IReadOnlyList<AhlCandle>>([]);
        }

        await cache.GetAsync("MARI", TimeSpan.FromHours(12), Load);
        await cache.GetAsync("MARI", TimeSpan.FromHours(12), Load);

        Assert.AreEqual(2, loads, "A transient empty/rate-limited result must recover on the next read.");
    }

    private static AhlCandle Bar(string date = "2026-08-20 16:00:00") => new()
    {
        Date = date,
        Open = 100m,
        High = 105m,
        Low = 99m,
        Close = 104m,
        Volume = 1234
    };
}
