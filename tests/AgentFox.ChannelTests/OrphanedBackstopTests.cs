using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using TradingAgent.Config;
using TradingAgent.Persistence;
using TradingAgent.Trading;
using TradingAgent.Watchlist;

namespace AgentFox.ChannelTests;

/// <summary>
/// A local backstop must not outlive the stop it backs.
///
/// <para>
/// Measured 2026-09-25, THCCL. A stop was superseded before any native order was placed for it.
/// <c>RetireSupersededAsync</c> closed the row with a bare state write and left its backstop armed, and
/// the monitor then logged "local backstop stood down" 41 times, long after the shares were sold,
/// because nothing ever retired the armed SELL. Two halves: the supersede close now takes the backstop
/// with it, and the monitor retires any backstop whose stop is already gone.
/// </para>
/// </summary>
[TestClass]
public sealed class OrphanedBackstopTests
{
    private string _root = "";

    [TestInitialize]
    public void SetUp()
    {
        _root = Path.Combine(Path.GetTempPath(), "agentfox-orphanbackstop-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
    }

    [TestCleanup]
    public void TearDown()
    {
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }

    private SqliteTradingRepository NewRepository()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Workspaces:0"] = _root })
            .Build();

        return new SqliteTradingRepository(
            Options.Create(new TradingAgentOptions { DatabasePath = "trading/trading.db" }),
            configuration,
            NullLogger<SqliteTradingRepository>.Instance);
    }

    [TestMethod]
    public async Task Closing_a_superseded_stop_cancels_its_backstop()
    {
        var repository = NewRepository();
        await repository.SaveArmedOrderAsync(Backstop("backstop1", "stop1"));
        await repository.SaveProtectiveStopAsync(Stop("stop1", "superseded_pending_cancel", "backstop1"));

        var closed = await ProtectiveStopWorker.CloseSupersededAsync(
            repository, Stop("stop1", "superseded_pending_cancel", "backstop1"),
            "Superseded before any native order was placed for it; nothing to cancel.", default);

        Assert.IsTrue(closed);
        var stop = (await repository.GetProtectiveStopsAsync(openOnly: false)).Single(s => s.StopId == "stop1");
        Assert.AreEqual("closed", stop.State);
        var backstop = (await repository.GetArmedOrdersAsync(armedOnly: false)).Single(o => o.ArmedId == "backstop1");
        Assert.AreEqual("cancelled", backstop.State,
            "An armed backstop left behind a closed stop meets its trigger and stands down on every "
            + "pass until it expires; nothing else ever retires it.");
    }

    [TestMethod]
    public async Task A_shut_market_pass_closes_only_replaced_stops_that_never_reached_the_broker()
    {
        // Measured 2026-12-02, magma: stops raised after the close stayed mid-replacement until the next open, which
        // blocked the morning's automatic raise. One that never placed an order has nothing to cancel and closes now;
        // one that did waits for an open pass, which reads the book and cancels it.
        var repository = NewRepository();
        await repository.SaveArmedOrderAsync(Backstop("backstop1", "unplaced"));
        var unplaced = Stop("unplaced", "superseded_pending_cancel", "backstop1");
        var placed = Stop("placed", "superseded_pending_cancel", null) with { LastOrderNo = "0411XK7" };
        var live = Stop("live", "active", null);
        foreach (var s in new[] { unplaced, placed, live }) await repository.SaveProtectiveStopAsync(s);

        var closed = await ProtectiveStopWorker.RetireUnplacedSupersededAsync(
            repository, [unplaced, placed, live], default);   // the placed number as the ledger records it

        Assert.AreEqual(1, closed);
        var stops = (await repository.GetProtectiveStopsAsync(openOnly: false)).ToDictionary(s => s.StopId);
        Assert.AreEqual("closed", stops["unplaced"].State);
        Assert.AreEqual("superseded_pending_cancel", stops["placed"].State, "an order at the broker must be cancelled first");
        Assert.AreEqual("active", stops["live"].State);
        var backstop = (await repository.GetArmedOrdersAsync(armedOnly: false)).Single(o => o.ArmedId == "backstop1");
        Assert.AreEqual("cancelled", backstop.State, "the closed row's backstop goes with it");
    }

    [TestMethod]
    public void A_stop_still_being_replaced_is_waiting_not_advice_only()
    {
        var old = Stop("old", "superseded_pending_cancel", null) with { OperatorOriginated = true };
        var head = Stop("head", "active", null) with { OperatorOriginated = true, StopTrigger = 85m, SupersedesStopId = "old" };

        Assert.AreEqual(0, StopAutoRaise.Raisable([old, head]).Count, "one link at a time");
        Assert.IsTrue(StopAutoRaise.WaitingOnReplacement([old, head], "thccl", 86m));
        Assert.IsFalse(StopAutoRaise.WaitingOnReplacement([old, head], "THCCL", 85m), "already at the level");
        Assert.IsFalse(StopAutoRaise.WaitingOnReplacement([head with { SupersedesStopId = null }], "THCCL", 86m),
            "raisable now, so it is raised rather than waiting");
        Assert.IsFalse(StopAutoRaise.WaitingOnReplacement([old, head with { OperatorOriginated = false }], "THCCL", 86m),
            "a strategy's stop is advised, never raised");
    }

    [TestMethod]
    public async Task A_shut_market_pass_closes_an_active_stop_its_successor_replaces()
    {
        // Measured 2026-12-02, magma: raises after the close left PRL with two ACTIVE stops (67.18 and its successor 67.21),
        // both watched over the whole holding, until the next open pass.
        var repository = NewRepository();
        await repository.SaveArmedOrderAsync(Backstop("backstop1", "old"));
        var old = Stop("old", "active", "backstop1");
        var raised = Stop("raised", "active", null) with { StopTrigger = 81m, StopLimit = 80.5m, SupersedesStopId = "old" };
        var placedOld = Stop("placedOld", "active", null) with { Symbol = "PRL", LastOrderNo = "0411XK9" };
        var placedRaise = Stop("placedRaise", "active", null) with { Symbol = "PRL", StopTrigger = 81m, SupersedesStopId = "placedOld" };
        foreach (var s in new[] { old, raised, placedOld, placedRaise }) await repository.SaveProtectiveStopAsync(s);

        var closed = await ProtectiveStopWorker.RetireUnplacedSupersededAsync(repository, [old, raised, placedOld, placedRaise], default);

        Assert.AreEqual(1, closed);
        var stops = (await repository.GetProtectiveStopsAsync(openOnly: false)).ToDictionary(s => s.StopId);
        Assert.AreEqual("closed", stops["old"].State, "never at the broker: nothing to cancel, the successor covers it");
        Assert.AreEqual("active", stops["raised"].State);
        Assert.AreEqual("active", stops["placedOld"].State, "one with a broker order waits for an open pass to cancel it");
        var backstop = (await repository.GetArmedOrdersAsync(armedOnly: false)).Single(o => o.ArmedId == "backstop1");
        Assert.AreEqual("cancelled", backstop.State);
    }

    [TestMethod]
    public void A_raise_at_or_above_the_newest_price_is_held_back()
    {
        // Measured 2026-12-02, magma: LUCK's trail 418.81 passed against the archived Dec 1 close 421.05, with LUCK at 417.
        Assert.IsNotNull(StopAutoRaise.TooCloseToRaise(418.81m, 421.05m, 417m, null, 2m), "the newer, lower price decides");
        Assert.IsNotNull(StopAutoRaise.TooCloseToRaise(417m, 417m, null, null, 2m), "at the price would sell at once");
        Assert.IsNull(StopAutoRaise.TooCloseToRaise(67.21m, 79.04m, 79m, 3.38m, 2m), "far under the price: raised");
    }

    [TestMethod]
    public void A_raise_must_leave_two_ATR_under_the_price()
    {
        // Measured 2026-12-03, magma: LUCK's trail 417.44 sat 0.14 under 417.58 and the first dip asked to sell it.
        Assert.AreEqual(19.24m, StopAutoRaise.TooCloseToRaise(417.44m, 417.58m, null, 9.62m, 2m));
        Assert.IsNull(StopAutoRaise.TooCloseToRaise(385.41m, 417.58m, 417m, 9.62m, 2m), "31.6 of room is more than 2 × ATR");
        Assert.IsNull(StopAutoRaise.TooCloseToRaise(410m, 417.58m, null, null, 2m), "no ATR: only at or above the price is too close");
    }

    [TestMethod]
    public void The_trail_high_counts_no_higher_than_the_buy_rate_or_the_last_close()
    {
        Assert.AreEqual(419.08m, StopAutoRaise.TrailHigh(451.11m, 419.08m, 417m), "LUCK: the Sep peak predates the newer shares");
        Assert.AreEqual(500m, StopAutoRaise.TrailHigh(550m, 400m, 500m), "a winner trails from the last close the stop already ratcheted past");
        Assert.AreEqual(417m, StopAutoRaise.TrailHigh(451.11m, null, 417m), "no buy rate: the last close, the lower level");
        Assert.AreEqual(410m, StopAutoRaise.TrailHigh(410m, 419.08m, 417m), "a lower high is kept as it is");
        Assert.IsNull(StopAutoRaise.TrailHigh(null, 419.08m, 417m));
    }

    [TestMethod]
    public void Buying_below_the_stop_works_the_first_stop_again_from_the_lowest_buy()
    {
        var options = new TradingAgentOptions();
        var stop = Stop("s1", "active", null) with { StopTrigger = 417m, DesiredQuantity = 66 };
        Assert.IsTrue(StopAutoProtect.BoughtBelowStop(stop, 96, 405m));
        Assert.IsFalse(StopAutoProtect.BoughtBelowStop(stop, 96, 430m), "bought above the stop: it only grows");
        Assert.IsFalse(StopAutoProtect.BoughtBelowStop(stop, 40, 405m), "a sale shrinks it; nothing is lowered");
        Assert.IsFalse(StopAutoProtect.BoughtBelowStop(stop, 96, null), "no price: nothing is lowered");

        Assert.AreEqual(344.25m, StopAutoProtect.FromLowestBuy(PositionModes.Investment, 419.08m, 405m, 9.62m, options)?.Level,
            "INVESTMENT: 15% below the lowest buy (the price, under the average)");
        Assert.AreEqual(385.76m, StopAutoProtect.FromLowestBuy(PositionModes.Trade, 419.08m, 405m, 9.62m, options)?.Level,
            "TRADE: 2 × ATR below the lowest buy");
        Assert.AreEqual(344.25m, StopAutoProtect.FromLowestBuy(PositionModes.Trade, 419.08m, 405m, null, options)?.Level,
            "TRADE without an ATR: the fallback percent");
        Assert.AreEqual(380m, StopAutoProtect.FromLowestBuy(PositionModes.Investment, null, 400m, 10m,
            new TradingAgentOptions { InvestmentMode = { CatastrophicBelowHighestWeeklyClosePct = 2 } })?.Level,
            "never within 2 × ATR of the price");
    }

    [TestMethod]
    public async Task A_supersede_close_that_lost_the_race_leaves_the_backstop_alone()
    {
        // Another path already moved the row on. That path owns what happens to the backstop, so this
        // one must not touch it on the strength of a close it did not make.
        var repository = NewRepository();
        await repository.SaveArmedOrderAsync(Backstop("backstop1", "stop1"));
        await repository.SaveProtectiveStopAsync(Stop("stop1", "active", "backstop1"));

        var closed = await ProtectiveStopWorker.CloseSupersededAsync(
            repository, Stop("stop1", "superseded_pending_cancel", "backstop1"), "reason", default);

        Assert.IsFalse(closed);
        var backstop = (await repository.GetArmedOrdersAsync(armedOnly: false)).Single(o => o.ArmedId == "backstop1");
        Assert.AreEqual("armed", backstop.State);
    }

    [TestMethod]
    public void A_backstop_is_orphaned_only_once_its_stop_is_closed_or_gone()
    {
        Assert.IsNotNull(ProtectiveStopDecisions.OrphanedBackstopReason(null));

        var closed = ProtectiveStopDecisions.OrphanedBackstopReason(
            Stop("stop1", "closed", "backstop1") with { StateReason = "Superseded." });
        StringAssert.Contains(closed, "Superseded.");

        // Every open state keeps its backstop, including the in-between one a supersede passes through:
        // until the old order is confirmed gone, the backstop may still be what covers the position.
        foreach (var open in new[] { "pending_fill", "active", "superseded_pending_cancel" })
            Assert.IsNull(ProtectiveStopDecisions.OrphanedBackstopReason(Stop("stop1", open, "backstop1")), open);
    }

    private static ProtectiveStop Stop(string stopId, string state, string? backstopId) => new()
    {
        StopId = stopId,
        Symbol = "THCCL",
        StopTrigger = 80m,
        StopLimit = 79.5m,
        DesiredQuantity = 57,
        Recurring = true,
        State = state,
        LocalBackstopArmedId = backstopId
    };

    private static ArmedOrder Backstop(string armedId, string stopId) => new()
    {
        ArmedId = armedId,
        Symbol = "THCCL",
        TriggerKind = ArmedTriggerKind.PriceBelow,
        TriggerPrice = 80m,
        Action = "SELL",
        Quantity = 57,
        OrderType = "LIMIT",
        Price = 79.5m,
        ProtectiveStopId = stopId,
        Note = "local backstop"
    };
}
