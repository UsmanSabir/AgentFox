using System.Text.Json;
using TradingAgent.Config;
using TradingAgent.Watchlist;

namespace AgentFox.ChannelTests.Simulation;

/// <summary>
/// Protective stops set to Alert me or Ask me (owner, 2026-11-30): nothing reaches the broker, the local backstop watches
/// the price, and at the trigger the owner is told, or asked, instead of the shares being sold.
/// </summary>
[TestClass]
public sealed class ProtectiveStopActionTests
{
    private const string Symbol = "PPL";

    // ── The setting ──────────────────────────────────────────────────────────

    [TestMethod]
    public void TheDefaultIsPlace_AndSettingsWin_AndTheProtectionSwitchGatesIt()
    {
        var options = new TradingAgentOptions();
        Assert.AreEqual(ProtectiveStopAction.Place, options.ProtectiveStopAction, "the stop rests at the broker unless chosen");

        var runtime = new Dictionary<string, object?> { [ProtectiveStopActionSetting.SettingKey] = "ask" };
        Assert.AreEqual(ProtectiveStopAction.Ask, ProtectiveStopActionSetting.Effective(null, runtime, options));
        Assert.AreEqual(ProtectiveStopAction.Place, ProtectiveStopActionSetting.Effective(null,
            new Dictionary<string, object?> { [ProtectiveStopActionSetting.SettingKey] = "sometimes" }, options),
            "an unreadable value falls back to the configured one");

        var off = new ProtectionFeatures(Microsoft.Extensions.Options.Options.Create(options));
        Assert.AreEqual(ProtectiveStopAction.Place, ProtectiveStopActionSetting.Effective(off, runtime, options),
            "with the protection features off every stop is placed, whatever the setting says");
    }

    // ── The stop worker ──────────────────────────────────────────────────────

    [TestMethod]
    [DataRow(ProtectiveStopAction.Alert)]
    [DataRow(ProtectiveStopAction.Ask)]
    public async Task NothingReachesTheBroker_AndTheBackstopWatchesTheStopsLevel(ProtectiveStopAction action)
    {
        using var h = new ProtectionHarness(0m, Symbol);
        h.Options.ProtectiveStopAction = action;
        var stop = await h.ProtectHoldingAsync(Symbol, 100, 230m, trigger: 220m, limit: 217.80m);

        await h.RunPassAsync();
        await h.RunPassAsync();

        Assert.AreEqual(0, h.Broker.PlacementCalls, "no stop order is sent");
        Assert.AreEqual(0, h.Broker.RestingSells(Symbol).Count);
        var backstop = await BackstopAsync(h, stop.StopId);
        Assert.AreEqual((220m, 100), (backstop.TriggerPrice, backstop.Quantity), "the backstop watches the stop's level");
    }

    [TestMethod]
    public async Task AStopAlreadyAtTheBrokerStaysWhenTheSettingChanges()
    {
        using var h = new ProtectionHarness(0m, Symbol);
        await h.ProtectHoldingAsync(Symbol, 100, 230m, trigger: 220m, limit: 217.80m);
        await h.RunPassAsync();
        Assert.AreEqual(1, h.Broker.RestingSells(Symbol).Count);

        h.Options.ProtectiveStopAction = ProtectiveStopAction.Alert;
        await h.RunPassAsync();

        Assert.AreEqual(1, h.Broker.RestingSells(Symbol).Count, "nothing is cancelled on the owner's behalf");
        Assert.AreEqual(1, h.Broker.PlacementCalls, "and nothing new is placed");
    }

    // ── At the trigger ───────────────────────────────────────────────────────

    [TestMethod]
    public async Task Alert_TellsTheOwnerOncePerSession_AndSellsNothing()
    {
        using var h = new ProtectionHarness(0m, Symbol);
        h.Options.ProtectiveStopAction = ProtectiveStopAction.Alert;
        var stop = await h.ProtectHoldingAsync(Symbol, 100, 230m, trigger: 220m, limit: 217.80m);
        await h.RunPassAsync();
        var backstop = await BackstopAsync(h, stop.StopId);
        var now = DateTime.UtcNow;

        Assert.IsTrue(await h.StopTriggers.HandleAsync(backstop, 219m, ProtectiveStopAction.Alert, now));
        Assert.IsTrue(await h.StopTriggers.HandleAsync(backstop, 218m, ProtectiveStopAction.Alert, now.AddMinutes(1)),
            "still handled, so the caller still does not sell");

        var alerts = h.Notifier.Sent.Where(s => s.Topic == "trading.stop.alert").ToList();
        Assert.AreEqual(1, alerts.Count, "said once this session");
        StringAssert.Contains(alerts[0].Message, "Nothing was sold");
        Assert.AreEqual(0, h.Broker.PlacementCalls);
        Assert.AreEqual(0, (await h.Repository.GetOpenProposalsAsync()).Count, "Alert files no proposal");
    }

    [TestMethod]
    public async Task Ask_FilesASaleToApprove_ThatLapsesUnansweredWithNothingSold()
    {
        using var h = new ProtectionHarness(0m, Symbol);
        h.Options.ProtectiveStopAction = ProtectiveStopAction.Ask;
        var stop = await h.ProtectHoldingAsync(Symbol, 100, 230m, trigger: 220m, limit: 217.80m);
        await h.RunPassAsync();
        var backstop = await BackstopAsync(h, stop.StopId);
        var now = DateTime.UtcNow;

        Assert.IsTrue(await h.StopTriggers.HandleAsync(backstop, 219m, ProtectiveStopAction.Ask, now));

        var proposal = (await h.Repository.GetOpenProposalsAsync()).Single();
        var order = proposal.Proposal.GetProperty("orders")[0];
        Assert.AreEqual(("SELL", Symbol, 100, 217.80m, "LIMIT"),
            (order.GetProperty("action").GetString(), order.GetProperty("symbol").GetString(),
             order.GetProperty("quantity").GetInt32(), order.GetProperty("price").GetDecimal(),
             order.GetProperty("order_type").GetString()), "the sale the stop would have made");
        var deadline = ProtectiveStopTriggerHandler.DeadlineOf(proposal.Proposal);
        Assert.IsNotNull(deadline);
        Assert.AreEqual(15, Math.Round((deadline.Value - now).TotalMinutes), "the owner's 15 minutes");
        Assert.IsTrue(h.Notifier.Sent.Any(s => s.Topic == "trading.stop.ask" && s.Message.Contains("approve the sale")));
        Assert.AreEqual(1, h.StopTriggers.PendingAsks);

        await h.StopTriggers.SweepAsync(now.AddMinutes(14));
        Assert.AreEqual("proposed", (await h.Repository.GetProposalAsync(proposal.ProposalId))!.Status, "still open");

        await h.StopTriggers.SweepAsync(now.AddMinutes(16));
        Assert.AreEqual("expired", (await h.Repository.GetProposalAsync(proposal.ProposalId))!.Status);
        Assert.IsTrue(h.Notifier.Sent.Any(s => s.Message.Contains("lapsed")), "and the owner is told");
        Assert.AreEqual(0, h.StopTriggers.PendingAsks);
        Assert.AreEqual(0, h.Broker.PlacementCalls, "nothing was sold at any point");
    }

    [TestMethod]
    public async Task Place_IsNotHandled_SoTheBackstopSellsAsBefore()
    {
        using var h = new ProtectionHarness(0m, Symbol);
        var order = new ArmedOrder { ArmedId = "b1", Symbol = Symbol, Action = "SELL", Quantity = 10, ProtectiveStopId = "s1",
            TriggerKind = ArmedTriggerKind.PriceBelow, TriggerPrice = 220m, OrderType = "STOPLOSS" };

        Assert.IsFalse(await h.StopTriggers.HandleAsync(order, 219m, ProtectiveStopAction.Place, DateTime.UtcNow));
        Assert.IsFalse(await h.StopTriggers.HandleAsync(order with { ProtectiveStopId = null }, 219m,
            ProtectiveStopAction.Alert, DateTime.UtcNow), "an ordinary armed order is never a stop's alert");
        Assert.AreEqual(0, h.Notifier.Sent.Count);
    }

    [TestMethod]
    public void AProposalsDeadlineIsReadFromItsOwnJson()
    {
        using var with = JsonDocument.Parse("""{"orders":[],"expires_utc":"2026-12-01T05:15:00.0000000Z"}""");
        using var without = JsonDocument.Parse("""{"orders":[]}""");

        Assert.AreEqual(new DateTime(2026, 12, 1, 5, 15, 0, DateTimeKind.Utc),
            ProtectiveStopTriggerHandler.DeadlineOf(with.RootElement));
        Assert.IsNull(ProtectiveStopTriggerHandler.DeadlineOf(without.RootElement), "the queue's TTL alone applies");
    }

    // ── What the Protection page is told ─────────────────────────────────────

    [TestMethod]
    public async Task ThePageCallsAStopProtectedOnlyWhileItsOrderIsAtTheBroker()
    {
        using var h = new ProtectionHarness(0m, Symbol);
        await h.ProtectHoldingAsync(Symbol, 100, 230m, trigger: 220m, limit: 217.80m);

        Assert.AreEqual(TradingAgent.Watchlist.CoverageStatus.Pending, (await CoverageAsync(h)).Status, "nothing placed yet");

        await h.RunPassAsync();
        var placed = await CoverageAsync(h);
        Assert.AreEqual((TradingAgent.Watchlist.CoverageStatus.Protected, 100), (placed.Status, placed.AtBrokerQuantity));

        h.Options.ProtectiveStopAction = ProtectiveStopAction.Alert;
        var watched = await CoverageAsync(h);
        Assert.AreEqual(TradingAgent.Watchlist.CoverageStatus.Watched, watched.Status,
            "Alert me: the order placed this morning still rests, but the page must not promise a sale");
        Assert.AreEqual(100, watched.CoveredQuantity, "and it is still a stop, so nothing proposes another");
    }

    private static async Task<HoldingCoverage> CoverageAsync(ProtectionHarness h)
    {
        var state = new TradingAgent.Reconciliation.TradingReconciliationState();
        state.Update(await h.Broker.ReadSnapshotAsync());
        var services = new Microsoft.Extensions.DependencyInjection.ServiceCollection();
        Microsoft.Extensions.DependencyInjection.ServiceCollectionServiceExtensions.AddSingleton(services, state);
        Microsoft.Extensions.DependencyInjection.ServiceCollectionServiceExtensions.AddSingleton<TradingAgent.Market.IMarketCalendar>(services, h.Calendar);
        Microsoft.Extensions.DependencyInjection.ServiceCollectionServiceExtensions.AddSingleton<TradingAgent.Persistence.ITradingRepository>(services, h.Repository);
        Microsoft.Extensions.DependencyInjection.ServiceCollectionServiceExtensions.AddSingleton(services, h.Worker);
        Microsoft.Extensions.DependencyInjection.ServiceCollectionServiceExtensions.AddSingleton(services, h.StopAction);
        using var provider = Microsoft.Extensions.DependencyInjection.ServiceCollectionContainerBuilderExtensions.BuildServiceProvider(services);
        var report = await ProtectionCoverageWatch.ReadAsync(provider, CancellationToken.None);
        return report.Holdings.Single(x => x.Symbol == Symbol);
    }

    private static async Task<ArmedOrder> BackstopAsync(ProtectionHarness h, string stopId) =>
        (await h.Repository.GetArmedOrdersAsync(armedOnly: true)).Single(o => o.ProtectiveStopId == stopId);
}
