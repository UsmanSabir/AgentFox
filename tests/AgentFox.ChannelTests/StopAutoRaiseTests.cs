using AgentFox.ChannelTests.Simulation;
using TradingAgent.Watchlist;

namespace AgentFox.ChannelTests;

/// <summary>Stops move up by themselves (owner, 2026-12-01): which stops, and the row that replaces one.</summary>
[TestClass]
public sealed class StopAutoRaiseTests
{
    private static ProtectiveStop Stop(string id, decimal trigger, bool operatorSet = true, string state = "active",
        string? supersedes = null, decimal? trail = null) => new()
    {
        StopId = id, Symbol = "ATRL", StopTrigger = trigger, StopLimit = trigger * 0.99m, DesiredQuantity = 73,
        State = state, OperatorOriginated = operatorSet, SupersedesStopId = supersedes, TrailAtrMultiple = trail,
        PlacedQuantity = 73, LastOrderNo = "0411XK1", LastPlacedSessionDate = new DateOnly(2026, 11, 30)
    };

    [TestMethod]
    public void OnlyTheStopsAPersonSetAndNothingMidReplacementIsRaised()
    {
        var open = new List<ProtectiveStop>
        {
            Stop("mine", 880m),
            Stop("strategy", 870m, operatorSet: false),          // a strategy's stop follows its own exit plan
            Stop("self-trailing", 860m, trail: 3m),              // an AI agent's trailing stop raises itself
            Stop("old", 850m), Stop("new", 900m, supersedes: "old"),   // a raise in flight: neither link is raised again
            Stop("pending", 840m, state: "pending_fill"),
        };
        CollectionAssert.AreEqual(new[] { "mine" }, StopAutoRaise.Raisable(open).Select(s => s.StopId).ToArray());
    }

    [TestMethod]
    public void TheRaisedRowMovesOnlyTheLevelAndTurnsSellAtMarketOn()
    {
        var head = Stop("mine", 880m);
        var raised = StopAutoRaise.Raised(head, 912.56m, 903.43m, "3.5 × ATR (25) below ATRL's highest close 1,000", plan: null);

        Assert.AreEqual((912.56m, 903.43m, "mine"), (raised.StopTrigger, raised.StopLimit, raised.SupersedesStopId));
        Assert.AreNotEqual(head.StopId, raised.StopId);
        Assert.AreEqual((73, true, "active"), (raised.DesiredQuantity, raised.OperatorOriginated, raised.State), "everything else carried");
        Assert.AreEqual((0, null, null), (raised.PlacedQuantity, raised.LastOrderNo, raised.LastPlacedSessionDate), "a new order at the next open");
        Assert.IsTrue(raised.SellAtMarketIfMissed, "a moved stop is a trailing stop: it sells at market rather than strand on a gap");
        StringAssert.Contains(raised.Note, "Raised automatically 880 → 912.56");

        var planOff = new PositionPlan { Symbol = "ATRL", SellAtMarketIfMissed = false };
        Assert.IsFalse(StopAutoRaise.Raised(head, 912.56m, 903.43m, "x", planOff).SellAtMarketIfMissed, "the stock's plan can say off");
        Assert.IsTrue(StopAutoRaise.Raised(head with { SellAtMarketIfMissed = true }, 912.56m, 903.43m, "x", planOff).SellAtMarketIfMissed,
            "a stop already on keeps it");
    }

    [TestMethod]
    public async Task TheRaisedRowGoesThroughTheSupersedePathAndIsNotRaisedTwice()
    {
        using var rig = new WatchRig();
        var head = Stop("a1b2c3d4e5f6a7b8c9d0e1f2a3b4c5d6", 880m) with { PlacedQuantity = 0, LastOrderNo = null, LastPlacedSessionDate = null };
        await rig.Repository.SaveProtectiveStopAsync(head);

        var raised = StopAutoRaise.Raised(head, 912.56m, 903.43m, "trail", null);
        await rig.Repository.SaveProtectiveStopAsync(raised);

        var open = await rig.Repository.GetProtectiveStopsAsync(openOnly: true);
        Assert.AreEqual(0, StopAutoRaise.Raisable(open).Count, "the old stop is being replaced and the new one replaces it: wait a pass");

        // A second raise of the same old stop is refused by the ledger rather than forking the chain.
        await Assert.ThrowsExactlyAsync<ProtectiveStopSupersedeConflictException>(() =>
            rig.Repository.SaveProtectiveStopAsync(StopAutoRaise.Raised(head, 920m, 910.8m, "again", null)));
    }
}
