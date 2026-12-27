using Microsoft.Extensions.Logging.Abstractions;
using TradingAgent;
using TradingAgent.Watchlist;

namespace AgentFox.ChannelTests.Simulation;

/// <summary>
/// Auto-protect (owner, 2026-12-02): every holding gets a stop by itself, and a stop follows the holding as shares are
/// bought and sold, at the same level. Off, share changes leave stops alone.
/// </summary>
[TestClass]
public class AutoProtectTests
{
    private static readonly DateOnly Today = new(2026, 12, 2);

    private static ProtectiveStop Stop(string id, int quantity, bool mine = true, string state = "active", string? supersedes = null) => new()
    {
        StopId = id, Symbol = "LUCK", StopTrigger = 395m, StopLimit = 391m, DesiredQuantity = quantity, Recurring = true,
        State = state, OperatorOriginated = mine, SupersedesStopId = supersedes
    };

    private static ArmedOrder Sell(string id, ArmedTriggerKind kind, int quantity, decimal? floor = null) => new()
    {
        ArmedId = id, Symbol = "LUCK", TriggerKind = kind, TriggerPrice = 448m, Action = "SELL", Quantity = quantity,
        OrderType = "LIMIT", Price = 448m, PriceBound = floor
    };

    private static HoldingCoverage Holding(int held, IReadOnlyList<ProtectiveStop> stops, IReadOnlyList<ArmedOrder>? sells = null) =>
        ProtectionCoverage.Classify("LUCK", held, stops.Where(s => s.State == "active").ToList(), sells ?? [], nativeStops: true, Today);

    [TestMethod]
    public void A_trailing_sell_with_a_minimum_price_is_not_protection()
    {
        // Measured 2026-12-02, magma: LUCK read "Backstop only" from a trailing sell that never sells under 455, at 418.
        var h = Holding(66, [], [Sell("trail", ArmedTriggerKind.PercentDrop, 90, floor: 455m)]);
        Assert.AreEqual(CoverageStatus.TakeProfitOnly, h.Status);
        Assert.IsTrue(ProtectionCoverage.NeedsStop(h), "so a stop is suggested for it");
        Assert.AreEqual("protective", ProtectionCoverage.LabelFor(Sell("plain", ArmedTriggerKind.PriceBelow, 10)), "without a floor it still protects");
    }

    [TestMethod]
    public void No_stop_gets_one_on_every_uncovered_share()
    {
        var step = StopAutoProtect.Decide(Holding(66, []), [], null);
        Assert.AreEqual(new AutoProtectStep(StopAutoProtect.Create, 66), step);
        Assert.IsNull(StopAutoProtect.Decide(Holding(66, []), [], new PositionPlan { Symbol = "LUCK", AutoProtect = false }),
            "a stock left out of auto-protect is left alone");
    }

    [TestMethod]
    public void A_stop_grows_with_a_buy_and_shrinks_with_a_sale()
    {
        var stop = Stop("s1", 66);
        var grow = StopAutoProtect.Decide(Holding(86, [stop]), [stop], null);
        Assert.AreEqual(StopAutoProtect.Resize, grow?.Kind);
        Assert.AreEqual(86, grow?.Quantity);
        var shrink = StopAutoProtect.Decide(Holding(36, [stop]), [stop], null);
        Assert.AreEqual(36, shrink?.Quantity);
        Assert.IsNull(StopAutoProtect.Decide(Holding(66, [stop]), [stop], null), "already the holding's size");

        var row = StopAutoProtect.Resized(stop, 86, 86);
        Assert.AreEqual("s1", row.SupersedesStopId);
        Assert.AreEqual(stop.StopTrigger, row.StopTrigger, "only the size moves");
        Assert.IsNull(row.LastOrderNo);
    }

    [TestMethod]
    public void A_strategy_stop_or_one_being_replaced_is_not_resized()
    {
        var strategy = Stop("s1", 66, mine: false);
        Assert.IsNull(StopAutoProtect.Decide(Holding(86, [strategy]), [strategy], null), "a strategy sizes its own stop");

        var old = Stop("old", 66, state: "superseded_pending_cancel");
        var head = Stop("head", 66, supersedes: "old");
        Assert.AreEqual(StopAutoProtect.Wait, StopAutoProtect.Decide(Holding(86, [head]), [old, head], null)?.Kind, "one link at a time");
    }

    [TestMethod]
    public void Several_stops_only_have_a_shortfall_filled()
    {
        var a = Stop("a", 30);
        var b = Stop("b", 30);
        Assert.AreEqual(new AutoProtectStep(StopAutoProtect.Create, 26), StopAutoProtect.Decide(Holding(86, [a, b]), [a, b], null));
        Assert.IsNull(StopAutoProtect.Decide(Holding(50, [a, b]), [a, b], null), "never merged or shrunk");
    }

    [TestMethod]
    public void An_armed_downside_sell_counts_against_the_size()
    {
        var stop = Stop("s1", 66);
        var step = StopAutoProtect.Decide(Holding(86, [stop], [Sell("drop", ArmedTriggerKind.PriceBelow, 20)]), [stop], null);
        Assert.IsNull(step, "66 + the 20 the armed sell covers is the 86 held");
    }

    [TestMethod]
    public async Task The_watch_resizes_a_stop_after_a_buy_only_while_auto_protect_is_on()
    {
        using var rig = new WatchRig(o => o.AutoProtect = false);
        await rig.Repository.SaveProtectiveStopAsync(Stop("s1", 66));
        rig.Hold("LUCK", 86);

        var watch = new ProtectionCoverageWatch(rig.Services, NullLogger<ProtectionCoverageWatch>.Instance);
        Assert.AreEqual(0, (await watch.RunPassAsync(CancellationToken.None)).AutoProtected.Count, "off: nothing changes");
        Assert.AreEqual(1, (await rig.Repository.GetProtectiveStopsAsync(openOnly: true)).Count);
        Assert.AreEqual(0, rig.Notifier.Sent.Count, "off: the uncovered shares are not told either");

        rig.Values.AutoProtect = true;
        var pass = await watch.RunPassAsync(CancellationToken.None);
        Assert.AreEqual(1, pass.AutoProtected.Count);
        var open = await rig.Repository.GetProtectiveStopsAsync(openOnly: true);
        var successor = open.Single(s => s.SupersedesStopId == "s1");
        Assert.AreEqual(86, successor.DesiredQuantity);
        Assert.AreEqual(395m, successor.StopTrigger);
        Assert.AreEqual(0, pass.Alerted.Count, "a stop being resized is not reported as partly protected");
        StringAssert.Contains(rig.Notifier.Sent[^1].Message, "Protected automatically", "the on pass tells what it did");

        Assert.AreEqual(0, (await watch.RunPassAsync(CancellationToken.None)).AutoProtected.Count, "the next pass waits for the link");
    }

    [TestMethod]
    public async Task Buying_below_the_stop_lowers_it_from_the_lowest_buy_over_every_share()
    {
        // Owner, 2026-12-03: stop 417 on 66 LUCK, 30 more bought at 405. Growing it as it is would ask to sell all 96 at once.
        using var rig = new WatchRig(o => o.AutoProtect = true, new Dictionary<string, decimal> { ["LUCK"] = 405m });
        await rig.Repository.SaveProtectiveStopAsync(Stop("s1", 66) with { StopTrigger = 417m, StopLimit = 413m });
        rig.Hold("LUCK", 96);

        var pass = await new ProtectionCoverageWatch(rig.Services, NullLogger<ProtectionCoverageWatch>.Instance).RunPassAsync(default);

        var successor = (await rig.Repository.GetProtectiveStopsAsync(openOnly: true)).Single(s => s.SupersedesStopId == "s1");
        Assert.AreEqual(344.25m, successor.StopTrigger, "INVESTMENT: 15% below the lowest buy, 405");
        Assert.AreEqual(96, successor.DesiredQuantity, "over every share");
        StringAssert.Contains(successor.LoweringAuthorizedBy, "auto-protect");
        StringAssert.Contains(pass.AutoProtected.Single(), "bought below the stop at 417");
    }

    [TestMethod]
    public async Task Buying_above_the_stop_only_grows_it()
    {
        using var rig = new WatchRig(o => o.AutoProtect = true, new Dictionary<string, decimal> { ["LUCK"] = 430m });
        await rig.Repository.SaveProtectiveStopAsync(Stop("s1", 66) with { StopTrigger = 417m, StopLimit = 413m });
        rig.Hold("LUCK", 96);

        await new ProtectionCoverageWatch(rig.Services, NullLogger<ProtectionCoverageWatch>.Instance).RunPassAsync(default);

        var successor = (await rig.Repository.GetProtectiveStopsAsync(openOnly: true)).Single(s => s.SupersedesStopId == "s1");
        Assert.AreEqual(417m, successor.StopTrigger);
        Assert.AreEqual(96, successor.DesiredQuantity);
        Assert.IsNull(successor.LoweringAuthorizedBy);
    }

    [TestMethod]
    public async Task Removing_a_stocks_last_stop_leaves_it_out_of_auto_protect()
    {
        using var rig = new WatchRig(o => o.AutoProtect = true);
        await rig.Repository.SaveProtectiveStopAsync(Stop("s1", 66));
        Assert.IsFalse(await TradingCoreEndpoints.LeaveOutOfAutoProtectAsync(rig.Services, rig.Repository, "LUCK", default),
            "a stop is still open");

        await rig.Repository.TrySetProtectiveStopStateAsync("s1", "active", "closed", "test");
        Assert.IsTrue(await TradingCoreEndpoints.LeaveOutOfAutoProtectAsync(rig.Services, rig.Repository, "luck", default));
        Assert.AreEqual(false, (await rig.Repository.GetPositionPlanAsync("LUCK"))?.AutoProtect);

        rig.Values.AutoProtect = false;
        Assert.IsFalse(await TradingCoreEndpoints.LeaveOutOfAutoProtectAsync(rig.Services, rig.Repository, "OGDC", default),
            "with auto-protect off there is nothing to leave out of");
    }
}
