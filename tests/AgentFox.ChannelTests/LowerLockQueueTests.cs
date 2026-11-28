using TradingAgent.Config;
using TradingAgent.Watchlist;

namespace AgentFox.ChannelTests;

/// <summary>The lower-lock sell queue (plan step 10): its decision, and that it stays off until the broker confirms.</summary>
[TestClass]
public sealed class LowerLockQueueTests
{
    [TestMethod]
    public void AStrandedLimitAboveALockedPriceIsRequeuedAtTheLock()
    {
        Assert.AreEqual(90m, LowerLockQueue.RequeueAt(strandedLimit: 97m, lastPrice: 90m, lowerLock: 90m));
    }

    [TestMethod]
    public void NothingIsRequeuedUnlessTheStockIsLockedAndTheLimitSitsAbove()
    {
        Assert.IsNull(LowerLockQueue.RequeueAt(97m, 91m, 90m), "trading above the lock: not locked");
        Assert.IsNull(LowerLockQueue.RequeueAt(90m, 90m, 90m), "already at the lock");
        Assert.IsNull(LowerLockQueue.RequeueAt(97m, null, 90m), "an unknown price decides nothing");
        Assert.IsNull(LowerLockQueue.RequeueAt(97m, 90m, null), "an unknown lock decides nothing");
    }

    [TestMethod]
    public void TheQueueIsOffUntilTheBrokerConfirms()
    {
        Assert.IsFalse(new TradingAgentOptions().LowerLockQueueEnabled);
        Assert.IsFalse(new PositionPlan { Symbol = "PPL" }.LowerLockQueue);
    }
}
