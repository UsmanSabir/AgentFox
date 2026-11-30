using TradingAgent.Config;
using TradingAgent.Market;

namespace AgentFox.ChannelTests.Simulation;

/// <summary>
/// The protection rules as they are NOW, and the halt facts the Health tab shows (gap review GAP 3 and GAP 4, owner
/// 2026-11-30). Display only.
/// </summary>
[TestClass]
public sealed class ProtectionRulesTests
{
    private static ProtectionParameter Rule(string path) => ProtectionParameters.All.Single(p => p.Path == path);

    [TestMethod]
    public void ARuleReadsItsSettingsValueFirst_ThenTheConfiguredOne()
    {
        var options = new TradingAgentOptions { ProtectiveStopLiveCoverage = RuleRollout.On, DailyLossLimitPct = 2m };

        Assert.AreEqual(("On", false), ProtectionParameters.CurrentOf(Rule("ProtectiveStopLiveCoverage"), options, null),
            "no Settings key: the configured value");
        Assert.AreEqual(("2", false), ProtectionParameters.CurrentOf(Rule("DailyLossLimitPct"), options,
            new Dictionary<string, object?>()), "a key that was never set: the configured value");
        Assert.AreEqual(("4.5", true), ProtectionParameters.CurrentOf(Rule("DailyLossLimitPct"), options,
            new Dictionary<string, object?> { ["dailyLossLimitPct"] = "4.5" }), "Settings wins, and says so");
        Assert.AreEqual(("true", true), ProtectionParameters.CurrentOf(Rule("ProtectionFeaturesEnabled"), options,
            new Dictionary<string, object?> { ["protectionFeatures"] = true }));
    }

    [TestMethod]
    public void EveryCatalogedRuleHasACurrentValue()
    {
        foreach (var p in ProtectionParameters.All)
            Assert.IsFalse(string.IsNullOrEmpty(ProtectionParameters.CurrentOf(p, new TradingAgentOptions(), null).Value), p.Path);
    }

    [TestMethod]
    public async Task TheLastHaltIsKeptWithItsStartAndEnd()
    {
        using var h = new ProtectionHarness(0m, "PPL");
        await h.RunPassAsync();
        Assert.IsNull(h.MarketState.LastHalt, "none yet");

        h.Broker.Halt();
        await h.RunPassAsync();
        var during = h.MarketState.LastHalt;
        Assert.IsNotNull(during);
        Assert.IsNull(during.Value.EndUtc, "still halted");

        h.Broker.Reopen();
        await h.RunPassAsync();
        var after = h.MarketState.LastHalt;
        Assert.AreEqual(during.Value.StartUtc, after!.Value.StartUtc);
        Assert.IsNotNull(after.Value.EndUtc, "the reopen ends it");
        Assert.AreEqual(MarketPhase.ReopenSettling, h.MarketState.Current.Phase);
    }
}
