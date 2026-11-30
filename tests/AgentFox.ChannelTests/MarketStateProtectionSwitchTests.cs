using AgentFox.ChannelTests.Simulation;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using TradingAgent.Config;
using TradingAgent.Market;

namespace AgentFox.ChannelTests;

/// <summary>
/// Halt detection reads the KSE-30 and the analytics state only for an account with the protection features on (owner,
/// 2026-11-30): every other account would pay two reads every 15 seconds of every session for a feature it does not use.
/// </summary>
[TestClass]
public sealed class MarketStateProtectionSwitchTests
{
    private sealed class CountingIndex : IIndexMoveSource
    {
        public int Reads;
        public Task<IndexMove> ReadAsync(CancellationToken ct) { Reads++; return Task.FromResult(new IndexMove(0.1m, DateTime.UtcNow)); }
    }

    private sealed class CountingAnalytics : IAnalyticsMarketState
    {
        public int Reads;
        public Task<StateObservation> ReadAsync(CancellationToken ct) { Reads++; return Task.FromResult(new StateObservation("OPN", DateTime.UtcNow)); }
    }

    private static (MarketStateService Service, CountingIndex Index, CountingAnalytics Analytics) Build(bool? protectionOn)
    {
        var options = Options.Create(new TradingAgentOptions { ProtectionFeaturesEnabled = protectionOn ?? false });
        var index = new CountingIndex();
        var analytics = new CountingAnalytics();
        var service = new MarketStateService(new SimCalendar(), new SimulatedBroker(), options,
            NullLogger<MarketStateService>.Instance, index, analytics,
            features: protectionOn is null ? null : new ProtectionFeatures(options));
        return (service, index, analytics);
    }

    [TestMethod]
    public async Task With_protection_off_only_the_brokers_own_reading_is_used()
    {
        var (service, index, analytics) = Build(protectionOn: false);
        var reading = await service.EvaluateNowAsync();
        Assert.AreEqual((0, 0), (index.Reads, analytics.Reads), "no KSE-30 and no analytics read");
        Assert.AreNotEqual(MarketPhase.Closed, reading.Phase, "the session is still read as open");
    }

    [TestMethod]
    public async Task With_protection_on_every_source_is_read()
    {
        var (service, index, analytics) = Build(protectionOn: true);
        await service.EvaluateNowAsync();
        Assert.AreEqual((1, 1), (index.Reads, analytics.Reads));
    }

    [TestMethod]
    public async Task A_host_built_without_the_switch_reads_every_source_as_before()
    {
        var (service, index, analytics) = Build(protectionOn: null);
        await service.EvaluateNowAsync();
        Assert.AreEqual((1, 1), (index.Reads, analytics.Reads));
    }
}
