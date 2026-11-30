using TradingAgent.Config;
using TradingAgent.Watchlist;

namespace AgentFox.ChannelTests.Simulation;

/// <summary>
/// "Sell at market if missed" on an existing stop (gap review GAP 1) and per stock in the position plan (GAP 2), owner
/// 2026-11-30. Changing it touches the stop's row and its armed backstop only, never the order resting at the broker.
/// </summary>
[TestClass]
public sealed class MarketIfMissedTests
{
    private const string Symbol = "PPL";

    [TestMethod]
    public async Task TurningItOnChangesTheRowOnly_TheRestingOrderIsNotCancelledOrReplaced()
    {
        using var h = new ProtectionHarness(0m, Symbol);
        var stop = await h.ProtectHoldingAsync(Symbol, 100, 230m, trigger: 220m, limit: 217.80m);
        await h.RunPassAsync();
        var order = h.Broker.RestingSells(Symbol).Single().OrderNo;

        Assert.IsTrue(await h.Repository.SetProtectiveStopMarketIfMissedAsync(stop.StopId, true));
        await h.RunPassAsync();

        Assert.IsTrue((await h.ReloadAsync(stop.StopId)).SellAtMarketIfMissed);
        Assert.AreEqual(order, h.Broker.RestingSells(Symbol).Single().OrderNo, "the same order still rests");
        Assert.AreEqual(1, h.Broker.PlacementCalls, "nothing was placed again");
    }

    [TestMethod]
    public async Task AnArmedBackstopTakesTheMatchingOrderType_BothWays()
    {
        using var h = new ProtectionHarness(0m, Symbol);
        h.Options.ProtectiveStopAction = ProtectiveStopAction.Alert;   // keeps the stop local, so its backstop is armed
        var stop = await h.ProtectHoldingAsync(Symbol, 100, 230m, trigger: 220m, limit: 217.80m);
        await h.RunPassAsync();
        Assert.AreEqual("STOPLOSS", (await BackstopAsync(h, stop.StopId)).OrderType);

        await h.Repository.SetProtectiveStopMarketIfMissedAsync(stop.StopId, true);
        var market = await BackstopAsync(h, stop.StopId);
        Assert.AreEqual(("MARKET", (decimal?)null, (decimal?)null), (market.OrderType, market.Price, market.LimitPrice));

        await h.Repository.SetProtectiveStopMarketIfMissedAsync(stop.StopId, false);
        var limit = await BackstopAsync(h, stop.StopId);
        Assert.AreEqual(("STOPLOSS", (decimal?)220m, (decimal?)217.80m), (limit.OrderType, limit.Price, limit.LimitPrice));
    }

    [TestMethod]
    public async Task OnlyAnActiveStopCanBeChanged()
    {
        using var h = new ProtectionHarness(0m, Symbol);
        Assert.IsFalse(await h.Repository.SetProtectiveStopMarketIfMissedAsync("no-such-stop", true));
        var stop = await h.ProtectHoldingAsync(Symbol, 100, 230m, trigger: 220m, limit: 217.80m);
        await h.Repository.TrySetProtectiveStopStateAsync(stop.StopId, "active", "closed", "test");
        Assert.IsFalse(await h.Repository.SetProtectiveStopMarketIfMissedAsync(stop.StopId, true));
    }

    [TestMethod]
    public void ANewStopTakesTheRequestThenThePlanThenOff()
    {
        var on = new PositionPlan { Symbol = Symbol, SellAtMarketIfMissed = true };
        Assert.IsTrue(PositionPlans.MarketIfMissed(null, on), "the stock's own default");
        Assert.IsFalse(PositionPlans.MarketIfMissed(false, on), "a request that says otherwise wins");
        Assert.IsTrue(PositionPlans.MarketIfMissed(true, null));
        Assert.IsFalse(PositionPlans.MarketIfMissed(null, new PositionPlan { Symbol = Symbol }), "not set is off");
        Assert.IsFalse(PositionPlans.MarketIfMissed(null, null));
    }

    [TestMethod]
    public async Task ThePlanDefaultIsKeptWithThePlan()
    {
        using var h = new ProtectionHarness(0m, Symbol);
        Assert.IsNotNull(await h.Repository.TrySavePositionPlanAsync(new PositionPlan { Symbol = Symbol, SellAtMarketIfMissed = true }, 0));
        Assert.IsTrue((await h.Repository.GetPositionPlanAsync(Symbol))!.SellAtMarketIfMissed);
    }

    private static async Task<ArmedOrder> BackstopAsync(ProtectionHarness h, string stopId) =>
        (await h.Repository.GetArmedOrdersAsync(armedOnly: true)).Single(o => o.ProtectiveStopId == stopId);
}
