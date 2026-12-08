using TradingAgent.Research;

namespace AgentFox.ChannelTests;

[TestClass]
public sealed class CandleHistoryProviderTests
{
    [TestMethod]
    public void Candle_source_description_changes_for_sources_not_request_size()
    {
        var chartRead = CandleHistoryProvider.DescribeHistorySourceSet(
            [CandleSource.LocalArchive]);
        var strategyRead = CandleHistoryProvider.DescribeHistorySourceSet(
            Enumerable.Repeat(CandleSource.LocalArchive, 30));
        var mixedReadInAnotherOrder = CandleHistoryProvider.DescribeHistorySourceSet(
            [CandleSource.PsxPortal, CandleSource.AhlAnalytics, CandleSource.PsxPortal]);
        var sameMixedRead = CandleHistoryProvider.DescribeHistorySourceSet(
            [CandleSource.AhlAnalytics, CandleSource.PsxPortal]);

        Assert.AreEqual(chartRead, strategyRead,
            "A one-symbol chart and a universe scan using the same source must not alternate activity rows.");
        Assert.AreEqual(mixedReadInAnotherOrder, sameMixedRead,
            "Source ordering and frequency are request shape, not an operational source transition.");
        Assert.AreNotEqual(chartRead, sameMixedRead);

        Assert.AreEqual(
            CandleHistoryProvider.DescribeLiveSourceSet(["psx", "AHL", "psx"]),
            CandleHistoryProvider.DescribeLiveSourceSet(["AHL", "PSX"]));
        Assert.AreEqual("none", CandleHistoryProvider.DescribeLiveSourceSet([]));
    }

    [TestMethod]
    [DataRow(0, 60, true, true)]
    [DataRow(19, 60, true, true)]
    [DataRow(20, 60, true, false)]
    [DataRow(4, 5, true, true)]
    [DataRow(5, 5, true, false)]
    // The progressive path renders what the archive already holds. Holding nothing, it renders an
    // empty chart, so an empty archive takes the portal top-up even when the caller asked to stay
    // local — one slow first paint beats a blank pane until a backfill arrives.
    [DataRow(0, 60, false, true)]
    [DataRow(1, 60, false, false)]
    public void Portal_top_up_policy_keeps_progressive_chart_reads_local(
        int archivedBars, int requestedSessions, bool allowPortalFallback, bool expected)
    {
        Assert.AreEqual(expected, CandleHistoryProvider.ShouldTopUpArchiveFromPortal(
            archivedBars, requestedSessions, allowPortalFallback));
    }

    // MEASURED 2026-12-08: on Tuesday the broker's series still ended on Friday while the archive held Monday.
    private static readonly DateOnly Thu = new(2026, 12, 3), Fri = new(2026, 12, 4),
        Mon = new(2026, 12, 7), Tue = new(2026, 12, 8);

    [TestMethod]
    public void A_broker_series_behind_the_archive_gets_the_missing_session_before_the_live_bar()
    {
        var broker = new[] { Bar(Thu, 216.2m), Bar(Fri, 218.59m), Bar(Tue, 212m, live: true) };
        var archived = new[] { Bar(Fri, 218.59m), Bar(Mon, 210.23m) };

        var merged = CandleHistoryProvider.AppendNewerSettled(broker, archived, through: Mon);

        CollectionAssert.AreEqual(new[] { Thu, Fri, Mon, Tue }, merged.Select(b => b.Date).ToArray());
        Assert.AreEqual(210.23m, merged[2].Close, "The appended session is the archive's own bar.");
        Assert.IsTrue(merged[^1].IsLive, "The forming bar stays last.");
    }

    [TestMethod]
    public void Nothing_from_the_archive_replaces_or_precedes_a_broker_bar()
    {
        var broker = new[] { Bar(Thu, 216.2m), Bar(Fri, 218.59m) };
        // A different Friday close (another scale) and an older session must both be ignored.
        var archived = new[] { Bar(Thu, 1m), Bar(Fri, 2m), Bar(Mon, 210.23m) };

        var merged = CandleHistoryProvider.AppendNewerSettled(broker, archived, through: Mon);

        CollectionAssert.AreEqual(new[] { 216.2m, 218.59m, 210.23m }, merged.Select(b => b.Close).ToArray());
    }

    [TestMethod]
    public void A_current_broker_series_and_a_session_past_the_bound_are_left_alone()
    {
        var current = new[] { Bar(Fri, 218.59m), Bar(Mon, 210.23m) };
        Assert.AreSame(current, CandleHistoryProvider.AppendNewerSettled(current, [Bar(Mon, 210.23m)], through: Mon));

        var behind = new[] { Bar(Thu, 216.2m), Bar(Fri, 218.59m) };
        var merged = CandleHistoryProvider.AppendNewerSettled(
            behind, [Bar(Mon, 210.23m), Bar(Tue, 212m)], through: Mon);
        CollectionAssert.AreEqual(new[] { Thu, Fri, Mon }, merged.Select(b => b.Date).ToArray(),
            "Today's bar is never taken from the archive as settled; only up to the last completed session.");
    }

    private static PsxCandle Bar(DateOnly date, decimal close, bool live = false) => new()
    {
        Symbol = "PPL", Date = date, Open = close, High = close, Low = close, Close = close, Volume = 1, IsLive = live
    };
}
