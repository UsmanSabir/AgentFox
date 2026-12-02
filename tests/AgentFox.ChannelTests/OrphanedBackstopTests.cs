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
        Assert.IsTrue(StopAutoRaise.AtOrAbovePrice(418.81m, 417m));
        Assert.IsTrue(StopAutoRaise.AtOrAbovePrice(417m, 417m), "at the price would sell at once too");
        Assert.IsFalse(StopAutoRaise.AtOrAbovePrice(67.21m, 79.04m));
        Assert.IsFalse(StopAutoRaise.AtOrAbovePrice(418.81m, null), "an unknown price leaves the settled check alone");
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
