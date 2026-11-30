using TradingAgent.Watchlist;

namespace AgentFox.ChannelTests;

/// <summary>
/// "Protected" means an order is resting at the broker (owner, 2026-11-30). A stop that is held off, missed, watched
/// here (Alert/Ask) or not placed yet is shown as such, and still counts as an instruction, so no alert or fallback
/// proposal appears for a holding that has a stop.
/// </summary>
[TestClass]
public sealed class HonestCoverageTests
{
    private static readonly DateOnly Today = new(2026, 11, 30);
    private static readonly DateTime Now = new(2026, 11, 30, 6, 0, 0, DateTimeKind.Utc);

    private static ProtectiveStop Stop(int qty, bool placedToday = false, int? placed = null) => new()
    {
        StopId = Guid.NewGuid().ToString("N"), Symbol = "PPL", StopTrigger = 90m, StopLimit = 89m, DesiredQuantity = qty,
        State = "active", LastPlacedSessionDate = placedToday ? Today : Today.AddDays(-1),
        PlacedQuantity = placed ?? (placedToday ? qty : 0)
    };

    private static HoldingCoverage Classify(int held, ProtectiveStop stop, StopPlacementState state, bool native = true) =>
        ProtectionCoverage.Classify("PPL", held, [stop], [], native, Today,
            new Dictionary<string, StopPlacementState> { [stop.StopId] = state });

    // ── Where a stop's order is ──────────────────────────────────────────────

    [TestMethod]
    public void PlacementFollowsWhatTheStopWorkerKnows_InOrderOfPrecedence()
    {
        var placed = Stop(100, placedToday: true);
        var stranded = (Now.AddMinutes(-1), Now.AddMinutes(1));

        Assert.AreEqual(StopPlacement.AtBroker, ProtectionCoverage.PlacementOf(placed, Today, Now, false, false, null).State);
        Assert.AreEqual(100, ProtectionCoverage.PlacementOf(placed, Today, Now, false, false, null).AtBrokerQuantity);
        Assert.AreEqual(StopPlacement.Pending, ProtectionCoverage.PlacementOf(Stop(100), Today, Now, false, false, null).State,
            "yesterday's placement is not at the broker today: the venue clears its book at the close");
        Assert.AreEqual(StopPlacement.Triggered, ProtectionCoverage.PlacementOf(placed, Today, Now, false, false, stranded).State);
        Assert.AreEqual(StopPlacement.Missed,
            ProtectionCoverage.PlacementOf(placed, Today, Now.AddMinutes(2), false, false, stranded).State, "past the grace");
        Assert.AreEqual(StopPlacement.HeldOff, ProtectionCoverage.PlacementOf(placed, Today, Now, false, true, stranded).State);
        Assert.AreEqual(StopPlacement.Watched, ProtectionCoverage.PlacementOf(placed, Today, Now, true, true, stranded).State);
    }

    // ── What the holding reads ───────────────────────────────────────────────

    [TestMethod]
    public void OnlyAnOrderAtTheBrokerIsProtected()
    {
        var stop = Stop(100, placedToday: true);
        var c = Classify(100, stop, ProtectionCoverage.PlacementOf(stop, Today, Now, false, false, null));
        Assert.AreEqual((CoverageStatus.Protected, 100), (c.Status, c.AtBrokerQuantity));
    }

    [TestMethod]
    [DataRow(StopPlacement.Pending, CoverageStatus.Pending)]
    [DataRow(StopPlacement.HeldOff, CoverageStatus.HeldOff)]
    [DataRow(StopPlacement.Watched, CoverageStatus.Watched)]
    [DataRow(StopPlacement.Missed, CoverageStatus.Missed)]
    public void AStopWithNoOrderAtTheBrokerIsNeverProtected_ButStillCountsAsAStop(string placement, string status)
    {
        var c = Classify(100, Stop(100), new StopPlacementState(placement));

        Assert.AreEqual(status, c.Status);
        Assert.AreEqual(0, c.AtBrokerQuantity);
        Assert.AreEqual(100, c.CoveredQuantity, "the instruction still covers the shares");
        Assert.IsFalse(ProtectionCoverage.NeedsStop(c), "so no Unprotected alert and no fallback proposal");
    }

    [TestMethod]
    public void AMissedStopOutranksAnotherStopsOrder_BecauseTheHoldingLooksCoveredAndIsNot()
    {
        var resting = Stop(60, placedToday: true);
        var missed = Stop(40, placedToday: true);
        var c = ProtectionCoverage.Classify("PPL", 100, [resting, missed], [], true, Today,
            new Dictionary<string, StopPlacementState>
            {
                [resting.StopId] = new(StopPlacement.AtBroker, 60),
                [missed.StopId] = new(StopPlacement.Missed)
            });
        Assert.AreEqual(CoverageStatus.Missed, c.Status);
        Assert.AreEqual(StopPlacement.Missed, c.Stops.Single(s => s.StopId == missed.StopId).Placement);
    }

    [TestMethod]
    public void PartOfTheSharesAtTheBrokerIsProtectedWithAWarning()
    {
        var stop = Stop(100, placedToday: true, placed: 40);
        var c = Classify(100, stop, ProtectionCoverage.PlacementOf(stop, Today, Now, false, false, null));
        Assert.AreEqual((CoverageStatus.Protected, 40), (c.Status, c.AtBrokerQuantity));
        Assert.IsTrue(c.Warnings.Any(w => w.Contains("Only 40 of 100")));
    }

    [TestMethod]
    public void WithoutPlacementFacts_OrOnABrokerThatRestsNoStops_NothingChanges()
    {
        var stop = Stop(100);
        Assert.AreEqual(CoverageStatus.Protected,
            ProtectionCoverage.Classify("PPL", 100, [stop], [], true, Today).Status, "no facts: as before");
        Assert.AreEqual(CoverageStatus.BackstopOnly,
            Classify(100, stop, new StopPlacementState(StopPlacement.Pending), native: false).Status,
            "a broker with no native stops: the agent's own stop, as before");
        Assert.IsNull(ProtectionCoverage.Classify("PPL", 100, [stop], [], true, Today).Stops.Single().Placement);
    }

    [TestMethod]
    public void EachStopCarriesItsMarketIfMissedSetting()
    {
        var stop = Stop(100) with { SellAtMarketIfMissed = true };
        Assert.IsTrue(Classify(100, stop, new StopPlacementState(StopPlacement.Pending)).Stops.Single().SellAtMarketIfMissed);
    }
}
