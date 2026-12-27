using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using TradingAgent.Config;
using TradingAgent.Market;
using TradingAgent.Persistence;
using TradingAgent.Reconciliation;
using TradingAgent.Watchlist;

namespace AgentFox.ChannelTests.Simulation;

/// <summary>
/// The services the protection watches read, over a real ledger in a temp folder: a healthy account read with the
/// holdings a test sets, a simulated calendar, the protection features on, and a notifier that records every alert.
/// </summary>
internal sealed class WatchRig : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "agentfox-watch-" + Guid.NewGuid().ToString("N"));
    public TradingReconciliationState State { get; } = new();
    public RecordingNotifier Notifier { get; } = new();
    public SimCalendar Calendar { get; } = new();
    public SqliteTradingRepository Repository { get; }
    public IServiceProvider Services { get; }
    public string Root => _root;
    /// <summary>The options the services read; changes after construction are seen (the same instance).</summary>
    public TradingAgentOptions Values { get; }

    /// <param name="prices">The newest price per stock, served as the merged quote snapshot; none by default.</param>
    public WatchRig(Action<TradingAgentOptions>? configure = null, IReadOnlyDictionary<string, decimal>? prices = null)
    {
        Directory.CreateDirectory(_root);
        var values = new TradingAgentOptions { DatabasePath = Path.Combine(_root, "trading.db"), ProtectionFeaturesEnabled = true };
        configure?.Invoke(values);
        Values = values;
        var options = Microsoft.Extensions.Options.Options.Create(values);
        Repository = new SqliteTradingRepository(options, new ConfigurationBuilder().Build(), NullLogger<SqliteTradingRepository>.Instance);
        Services = new ServiceCollection()
            .AddSingleton(options)
            .AddSingleton(State)
            .AddSingleton<IMarketCalendar>(Calendar)
            .AddSingleton<ITradingRepository>(Repository)
            .AddSingleton(new ProtectionFeatures(options))
            .AddSingleton<AgentFox.Plugins.Interfaces.IUserNotifier>(Notifier)
            .AddSingleton(new TradingAgent.Research.CompositeLiveQuoteSource([new FixedQuotes(prices ?? new Dictionary<string, decimal>())],
                NullLogger<TradingAgent.Research.CompositeLiveQuoteSource>.Instance))
            .BuildServiceProvider();
    }

    public void Hold(string symbol, int quantity) =>
        State.Update(new(true, true, "synthetic", DateTime.UtcNow) { Positions = [new(symbol, quantity)] });

    public async Task<int> RowsAsync(string rule) =>
        (await Repository.GetRuleShadowDecisionsAsync(DateTime.UtcNow.AddDays(-1), rule)).Count;

    public void Dispose() { try { Directory.Delete(_root, true); } catch { /* temp */ } }
}

/// <summary>Fixed prices, as the merged quote snapshot would serve them.</summary>
internal sealed class FixedQuotes(IReadOnlyDictionary<string, decimal> prices) : TradingAgent.Research.ILiveQuoteSource
{
    public string Name => "fixed";
    public bool IsEnabled => true;
    public Task<TradingAgent.Research.LiveQuoteSnapshot> GetQuotesAsync(CancellationToken ct = default) =>
        Task.FromResult(new TradingAgent.Research.LiveQuoteSnapshot
        {
            Source = Name,
            Quotes = prices.ToDictionary(p => p.Key, p => new TradingAgent.Research.PsxLiveQuote { Symbol = p.Key, Current = p.Value },
                StringComparer.OrdinalIgnoreCase)
        });
}

/// <summary>
/// The protection watches say a thing once (owner, 2026-11-29): every restart wrote every unprotected holding to the
/// decision log again and re-sent the alerts, because what had been said lived in memory. What was said is read back from
/// the decision log, where each row carries its key as the subject.
/// </summary>
[TestClass]
public class CoverageWatchTests
{
    private static ProtectionCoverageWatch NewWatch(WatchRig rig) => new(rig.Services, NullLogger<ProtectionCoverageWatch>.Instance);

    [TestMethod]
    public async Task AnUnprotectedHoldingIsReportedOnce_EvenAcrossARestart()
    {
        using var rig = new WatchRig();
        rig.Hold("AAA", 100);

        var first = NewWatch(rig);
        CollectionAssert.AreEqual(new[] { "AAA" }, (await first.RunOnceAsync(CancellationToken.None)).ToArray());
        Assert.AreEqual(0, (await first.RunOnceAsync(CancellationToken.None)).Count, "the next pass says nothing new");

        var afterRestart = NewWatch(rig);
        Assert.AreEqual(0, (await afterRestart.RunOnceAsync(CancellationToken.None)).Count, "a restart reads back what was reported today");
        Assert.AreEqual(1, await rig.RowsAsync(ProtectionCoverageWatch.Rule), "one decision-log row, not one per restart");
        Assert.AreEqual(1, rig.Notifier.Sent.Count, "one alert, not one per restart");
    }

    /// <summary>Owner, 2026-12-27: "Protect: None" was followed by a notification for every holding, every day.</summary>
    [TestMethod]
    public async Task ProtectNoneSendsNothing_AndSwitchingBackOnTheSameDayStillReports()
    {
        using var rig = new WatchRig(o => o.AutoProtect = false);
        rig.Hold("AAA", 100);
        var watch = NewWatch(rig);

        Assert.AreEqual(0, (await watch.RunOnceAsync(CancellationToken.None)).Count);
        rig.Hold("AAA", 150);
        Assert.AreEqual(0, (await watch.RunOnceAsync(CancellationToken.None)).Count, "a share change says nothing either");
        Assert.AreEqual(0, rig.Notifier.Sent.Count);
        Assert.AreEqual(0, await rig.RowsAsync(ProtectionCoverageWatch.Rule));

        rig.Values.AutoProtect = true;   // no prices in this rig, so no stop can be set and the holding is reported
        CollectionAssert.AreEqual(new[] { "AAA" }, (await watch.RunOnceAsync(CancellationToken.None)).ToArray());
        Assert.AreEqual(1, rig.Notifier.Sent.Count);
    }

    [TestMethod]
    public void ASuggestionIsKeptForItsDayAndShareCountOnly()
    {
        // 20:00 UTC on the 23rd is 01:00 on the 24th in Pakistan.
        var proposal = new ProposedStop("AAA", PositionModes.Investment, 90m, 89m, 100, "synthetic",
            new DateTime(2026, 12, 23, 20, 0, 0, DateTimeKind.Utc));
        HoldingCoverage Held(int held) => new("AAA", held, CoverageStatus.Unprotected, 0, false, 0, 0, 0, [], [], []);
        var day = new DateOnly(2026, 12, 24);
        Assert.IsTrue(ProtectionCoverageWatch.IsCurrent(proposal, Held(100), day));
        Assert.IsFalse(ProtectionCoverageWatch.IsCurrent(proposal, Held(150), day), "shares changed");
        Assert.IsFalse(ProtectionCoverageWatch.IsCurrent(proposal, Held(100), day.AddDays(1)), "a new day has a new close");
    }

    [TestMethod]
    public async Task ANewStateOfTheHoldingIsReportedAgain()
    {
        using var rig = new WatchRig();
        rig.Hold("AAA", 100);
        await NewWatch(rig).RunOnceAsync(CancellationToken.None);

        rig.Hold("AAA", 150);   // more shares bought: a different state of the holding
        CollectionAssert.AreEqual(new[] { "AAA" }, (await NewWatch(rig).RunOnceAsync(CancellationToken.None)).ToArray());
        Assert.AreEqual(2, await rig.RowsAsync(ProtectionCoverageWatch.Rule));
    }

    [TestMethod]
    public async Task APreEventAlertIsSentOnce_EvenAcrossARestart()
    {
        using var rig = new WatchRig(o =>
        {
            o.PreEvent.TradingDaysBefore = 2;
            o.PreEvent.IncludeResults = false;
        });
        rig.Values.PreEvent.MacroEventsPath = Path.Combine(rig.Root, "macro-events.yaml");
        var tomorrow = DateOnly.FromDateTime(rig.Calendar.GetStatus().PktNow).AddDays(1);
        File.WriteAllText(Path.Combine(rig.Root, "macro-events.yaml"),
            $"events:\n  - date: {tomorrow:yyyy-MM-dd}\n    kind: SBP-MPS\n    title: Monetary policy\n");
        rig.Calendar.IsOpen = false;   // the position-mode pass runs after the session
        rig.Hold("AAA", 100);          // no plan: INVESTMENT, so the event is an alert, never a proposal

        PositionModeWorker NewWorker() => new(rig.Services, NullLogger<PositionModeWorker>.Instance);
        Assert.AreEqual(1, (await NewWorker().RunOnceAsync(CancellationToken.None)).PreEvent.Count);
        Assert.AreEqual(0, (await NewWorker().RunOnceAsync(CancellationToken.None)).PreEvent.Count,
            "a restart reads back the pre-event alerts already sent");
        Assert.AreEqual(1, rig.Notifier.Sent.Count);
        Assert.AreEqual(1, await rig.RowsAsync(PositionModeWorker.PreEventRule));
    }

    [TestMethod]
    public void StopAdviceRowsCarryTheLevelTheyAdvised() =>
        Assert.AreEqual("AAA:96.5", PositionModeWorker.AdviceSubject("aaa", 96.5m));
}
