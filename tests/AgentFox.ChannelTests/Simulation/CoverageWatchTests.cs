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
/// The coverage watch reports an unprotected holding once a day per state (owner, 2026-11-29: every restart wrote all
/// seventeen rows to the decision log again and re-sent the alerts, because what had been reported lived in memory).
/// What was reported is read back from the decision log, where each row carries its report key.
/// </summary>
[TestClass]
public class CoverageWatchTests
{
    private sealed class Rig : IDisposable
    {
        private readonly string _root = Path.Combine(Path.GetTempPath(), "agentfox-coverage-" + Guid.NewGuid().ToString("N"));
        public TradingReconciliationState State { get; } = new();
        public RecordingNotifier Notifier { get; } = new();
        public SqliteTradingRepository Repository { get; }
        public IServiceProvider Services { get; }

        public Rig()
        {
            Directory.CreateDirectory(_root);
            var options = Microsoft.Extensions.Options.Options.Create(new TradingAgentOptions
            {
                DatabasePath = Path.Combine(_root, "trading.db"),
                ProtectionFeaturesEnabled = true
            });
            Repository = new SqliteTradingRepository(options, new ConfigurationBuilder().Build(), NullLogger<SqliteTradingRepository>.Instance);
            Services = new ServiceCollection()
                .AddSingleton(options)
                .AddSingleton(State)
                .AddSingleton<IMarketCalendar>(new SimCalendar())
                .AddSingleton<ITradingRepository>(Repository)
                .AddSingleton(new ProtectionFeatures(options))
                .AddSingleton<AgentFox.Plugins.Interfaces.IUserNotifier>(Notifier)
                .BuildServiceProvider();
        }

        public void Hold(string symbol, int quantity) =>
            State.Update(new(true, true, "synthetic", DateTime.UtcNow) { Positions = [new(symbol, quantity)] });

        /// <summary>A fresh watch over the same ledger: what a restart gives.</summary>
        public ProtectionCoverageWatch NewWatch() => new(Services, NullLogger<ProtectionCoverageWatch>.Instance);

        public async Task<int> RowsAsync() =>
            (await Repository.GetRuleShadowDecisionsAsync(DateTime.UtcNow.AddDays(-1), ProtectionCoverageWatch.Rule)).Count;

        public void Dispose() { try { Directory.Delete(_root, true); } catch { /* temp */ } }
    }

    [TestMethod]
    public async Task AnUnprotectedHoldingIsReportedOnce_EvenAcrossARestart()
    {
        using var rig = new Rig();
        rig.Hold("AAA", 100);

        var first = rig.NewWatch();
        CollectionAssert.AreEqual(new[] { "AAA" }, (await first.RunOnceAsync(CancellationToken.None)).ToArray());
        Assert.AreEqual(0, (await first.RunOnceAsync(CancellationToken.None)).Count, "the next pass says nothing new");

        var afterRestart = rig.NewWatch();
        Assert.AreEqual(0, (await afterRestart.RunOnceAsync(CancellationToken.None)).Count, "a restart reads back what was reported today");
        Assert.AreEqual(1, await rig.RowsAsync(), "one decision-log row, not one per restart");
        Assert.AreEqual(1, rig.Notifier.Sent.Count, "one alert, not one per restart");
    }

    [TestMethod]
    public async Task ANewStateOfTheHoldingIsReportedAgain()
    {
        using var rig = new Rig();
        rig.Hold("AAA", 100);
        await rig.NewWatch().RunOnceAsync(CancellationToken.None);

        rig.Hold("AAA", 150);   // more shares bought: a different state of the holding
        CollectionAssert.AreEqual(new[] { "AAA" }, (await rig.NewWatch().RunOnceAsync(CancellationToken.None)).ToArray());
        Assert.AreEqual(2, await rig.RowsAsync());
    }
}
