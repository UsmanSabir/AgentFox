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

    // ── The phone: told, and executed through core's one proposal path ───────

    private sealed class RecordingAskObserver : IProtectiveStopAskObserver
    {
        public readonly List<ProtectiveStopAsk> Asks = [];
        public void OnAsked(ProtectiveStopAsk ask) => Asks.Add(ask);
    }

    [TestMethod]
    public async Task Ask_TellsItsObservers_TheExactSaleAndItsDeadline()
    {
        using var h = new ProtectionHarness(0m, Symbol);
        h.Options.ProtectiveStopAction = ProtectiveStopAction.Ask;
        var stop = await h.ProtectHoldingAsync(Symbol, 100, 230m, trigger: 220m, limit: 217.80m);
        await h.RunPassAsync();
        var observer = new RecordingAskObserver();
        var handler = new ProtectiveStopTriggerHandler(h.Repository, h.Policy, Microsoft.Extensions.Options.Options.Create(h.Options),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<ProtectiveStopTriggerHandler>.Instance, h.Notifier, null, [observer]);
        var now = DateTime.UtcNow;

        await handler.HandleAsync(await BackstopAsync(h, stop.StopId), 219m, ProtectiveStopAction.Ask, now);

        var ask = observer.Asks.Single();
        var proposal = (await h.Repository.GetOpenProposalsAsync()).Single();
        Assert.AreEqual((proposal.ProposalId, stop.StopId, Symbol, 100, (decimal?)217.80m, false),
            (ask.ProposalId, ask.StopId, ask.Symbol, ask.Quantity, ask.LimitPrice, ask.AtMarket));
        Assert.AreEqual(now.AddMinutes(15), ask.DeadlineUtc);
    }

    [TestMethod]
    public async Task AnApprovedAskSells_AndALapsedOneIsRefused()
    {
        using var h = new ProtectionHarness(0m, Symbol);
        h.Options.ProtectiveStopAction = ProtectiveStopAction.Ask;
        var stop = await h.ProtectHoldingAsync(Symbol, 100, 230m, trigger: 220m, limit: 217.80m);
        await h.RunPassAsync();
        var backstop = await BackstopAsync(h, stop.StopId);

        await h.StopTriggers.HandleAsync(backstop, 219m, ProtectiveStopAction.Ask, DateTime.UtcNow);
        var proposal = (await h.Repository.GetOpenProposalsAsync()).Single();
        var approved = await TradingAgent.TradingCoreEndpoints.ExecuteProposalAsync(Services(h), proposal.ProposalId, "owner",
            Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance, CancellationToken.None);
        Assert.IsTrue(approved.Accepted, approved.Message);
        Assert.AreEqual(("executed", 1), (approved.Status, h.Broker.PlacementCalls), "the sale reached the broker");

        using var later = new ProtectionHarness(0m, Symbol);
        later.Options.ProtectiveStopAction = ProtectiveStopAction.Ask;
        var lateStop = await later.ProtectHoldingAsync(Symbol, 100, 230m, trigger: 220m, limit: 217.80m);
        await later.RunPassAsync();
        await later.StopTriggers.HandleAsync(await BackstopAsync(later, lateStop.StopId), 219m, ProtectiveStopAction.Ask,
            DateTime.UtcNow.AddMinutes(-16));   // asked 16 minutes ago: its 15 have passed
        var lapsed = await TradingAgent.TradingCoreEndpoints.ExecuteProposalAsync(Services(later),
            (await later.Repository.GetOpenProposalsAsync()).Single().ProposalId, "owner",
            Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance, CancellationToken.None);
        Assert.IsFalse(lapsed.Accepted);
        Assert.AreEqual(("already_resolved", "expired", 0), (lapsed.Code, lapsed.Status, later.Broker.PlacementCalls));
    }

    private static IServiceProvider Services(ProtectionHarness h)
    {
        var services = new Microsoft.Extensions.DependencyInjection.ServiceCollection();
        Microsoft.Extensions.DependencyInjection.ServiceCollectionServiceExtensions.AddSingleton<TradingAgent.Persistence.ITradingRepository>(services, h.Repository);
        Microsoft.Extensions.DependencyInjection.ServiceCollectionServiceExtensions.AddSingleton(services, h.Manager);
        Microsoft.Extensions.DependencyInjection.ServiceCollectionServiceExtensions.AddSingleton(services, h.Policy);
        Microsoft.Extensions.DependencyInjection.ServiceCollectionServiceExtensions.AddSingleton(services, h.Approvals);
        return Microsoft.Extensions.DependencyInjection.ServiceCollectionContainerBuilderExtensions.BuildServiceProvider(services);
    }

    private static async Task<ArmedOrder> BackstopAsync(ProtectionHarness h, string stopId) =>
        (await h.Repository.GetArmedOrdersAsync(armedOnly: true)).Single(o => o.ProtectiveStopId == stopId);
}
