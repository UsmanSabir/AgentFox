using TradingAgent.Watchlist;

namespace AgentFox.ChannelTests;

/// <summary>Per-holding protection status and armed-sell labels (P0, owner 2026-11-28).</summary>
[TestClass]
public sealed class ProtectionCoverageTests
{
    private static readonly DateOnly Today = new(2026, 11, 30);

    private static ProtectiveStop Stop(int qty, decimal trigger = 90m) => new()
    {
        StopId = Guid.NewGuid().ToString("N"), Symbol = "PPL", StopTrigger = trigger, StopLimit = trigger - 1m,
        DesiredQuantity = qty, State = "active"
    };

    private static ArmedOrder Sell(ArmedTriggerKind kind, int qty, decimal trigger, string? stopId = null) => new()
    {
        ArmedId = Guid.NewGuid().ToString("N"), Symbol = "PPL", TriggerKind = kind, TriggerPrice = trigger,
        Action = "SELL", Quantity = qty, OrderType = "LIMIT", ProtectiveStopId = stopId
    };

    private static HoldingCoverage Classify(int held, ProtectiveStop[] stops, ArmedOrder[] sells, bool native = true) =>
        ProtectionCoverage.Classify("PPL", held, stops, sells, native, Today);

    [TestMethod]
    public void ANativeStopOnEveryShareIsProtected()
    {
        var c = Classify(100, [Stop(100)], []);
        Assert.AreEqual((CoverageStatus.Protected, 100, false), (c.Status, c.CoveredQuantity, c.Partial));
        Assert.AreEqual(0, c.Warnings.Count);
        Assert.IsFalse(ProtectionCoverage.NeedsStop(c));
    }

    [TestMethod]
    public void AStopOnPartOfTheHoldingIsProtectedButPartial()
    {
        var c = Classify(150, [Stop(100)], []);   // a buy of 50 more just filled
        Assert.AreEqual((CoverageStatus.Protected, 100, true), (c.Status, c.CoveredQuantity, c.Partial));
        Assert.IsTrue(ProtectionCoverage.NeedsStop(c));
        StringAssert.Contains(c.Warnings.Single(), "Only 100 of 150");
    }

    [TestMethod]
    public void OnABrokerWithoutNativeStopsAStopIsTheAgentsOwnBackstop()
    {
        var c = Classify(100, [Stop(100)], [], native: false);
        Assert.AreEqual((CoverageStatus.BackstopOnly, 0, 100), (c.Status, c.NativeStopQuantity, c.BackstopQuantity));
    }

    [TestMethod]
    public void AnArmedSellBelowThePriceIsABackstopAndOneAboveIsATakeProfit()
    {
        var backstop = Classify(100, [], [Sell(ArmedTriggerKind.PriceBelow, 100, 90m)]);
        Assert.AreEqual(CoverageStatus.BackstopOnly, backstop.Status);
        Assert.AreEqual("protective", backstop.ArmedSells.Single().Label);

        var takeProfit = Classify(100, [], [Sell(ArmedTriggerKind.PriceAbove, 100, 120m)]);
        Assert.AreEqual(CoverageStatus.TakeProfitOnly, takeProfit.Status);
        Assert.AreEqual("take-profit", takeProfit.ArmedSells.Single().Label);
        Assert.IsTrue(ProtectionCoverage.NeedsStop(takeProfit), "a take-profit does nothing on a fall");

        var none = Classify(100, [], [Sell(ArmedTriggerKind.Scheduled, 100, 0m)]);
        Assert.AreEqual((CoverageStatus.Unprotected, "exit"), (none.Status, none.ArmedSells.Single().Label));
    }

    [TestMethod]
    public void AStopsOwnBackstopIsLabelledAndNotCountedTwice()
    {
        var stop = Stop(100);
        var c = Classify(100, [stop], [Sell(ArmedTriggerKind.PriceBelow, 100, 90m, stop.StopId)]);
        Assert.AreEqual("backstop", c.ArmedSells.Single().Label);
        Assert.AreEqual((CoverageStatus.Protected, 100), (c.Status, c.CoveredQuantity));
        Assert.AreEqual(0, c.Warnings.Count, "a native stop and its own backstop are one protection, not two sells");
    }

    [TestMethod]
    public void SellsOfOneKindAddingUpToMoreThanTheHoldingAreWarned()
    {
        var c = Classify(100, [Stop(100)], [Sell(ArmedTriggerKind.PercentDrop, 100, 85m), Sell(ArmedTriggerKind.PriceAbove, 60, 120m), Sell(ArmedTriggerKind.PriceAbove, 60, 130m)]);
        Assert.IsTrue(c.Warnings.Any(w => w.Contains("Protective sells add up to 200")));
        Assert.IsTrue(c.Warnings.Any(w => w.Contains("Take-profit sells add up to 120")));
        Assert.AreEqual(100, c.TakeProfitQuantity, "shown capped at the holding");
    }

    [TestMethod]
    public void NothingAtAllIsUnprotected()
    {
        var c = Classify(100, [], []);
        Assert.AreEqual((CoverageStatus.Unprotected, 0), (c.Status, c.CoveredQuantity));
        Assert.IsTrue(ProtectionCoverage.NeedsStop(c));
    }
}
