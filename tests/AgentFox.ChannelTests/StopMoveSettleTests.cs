using TradingAgent;

namespace AgentFox.ChannelTests;

/// <summary>
/// A stop move answers after the stop worker's pass (TradingCoreEndpoints.SettleMoveAsync), so the replaced stop is already
/// retired when the page re-reads. Measured 2026-12-23, magma: the move answered at once and the page showed the old and the
/// new CNERGY stop side by side for the three seconds before the pass closed the old one.
/// </summary>
[TestClass]
public sealed class StopMoveSettleTests
{
    [TestMethod]
    public async Task APassThatFinishesInsideTheWaitIsReportedFinished()
    {
        var ran = false;
        Assert.IsTrue(await TradingCoreEndpoints.AwaitPassAsync(async () => { await Task.Delay(10); ran = true; }, TimeSpan.FromSeconds(5)));
        Assert.IsTrue(ran);
    }

    [TestMethod]
    public async Task ASlowPassIsAnsweredAtTheWaitAndIsNeverCancelled()
    {
        // A pass may be placing or cancelling an order: the answer stops waiting, the pass does not.
        var release = new TaskCompletionSource();
        var finished = new TaskCompletionSource();
        var settled = await TradingCoreEndpoints.AwaitPassAsync(async () =>
        {
            await release.Task;
            finished.SetResult();
        }, TimeSpan.FromMilliseconds(50));

        Assert.IsFalse(settled);
        Assert.IsFalse(finished.Task.IsCompleted);
        release.SetResult();
        await finished.Task.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [TestMethod]
    public async Task AFailedPassIsNotFinishedAndDoesNotThrow()
    {
        Assert.IsFalse(await TradingCoreEndpoints.AwaitPassAsync(() => throw new InvalidOperationException("broker read failed"),
            TimeSpan.FromSeconds(5)));
        Assert.IsFalse(await TradingCoreEndpoints.AwaitPassAsync(async () =>
        {
            await Task.Delay(5);
            throw new InvalidOperationException("late");
        }, TimeSpan.FromSeconds(5)));
    }

    [TestMethod]
    public async Task NoWorkerSettlesNothing() =>
        Assert.IsFalse(await TradingCoreEndpoints.SettleMoveAsync(null));
}
