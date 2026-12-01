using AgentFox.ChannelTests.Simulation;
using Microsoft.Extensions.Logging.Abstractions;
using TradingAgent;
using TradingAgent.Watchlist;

namespace AgentFox.ChannelTests;

/// <summary>
/// What protection asks the owner about on the phone (owner, 2026-12-01): a suggested first stop and an exit sale. The edition
/// pushes and serves them; core says when, until when, and sets the stop when one is approved.
/// </summary>
[TestClass]
public sealed class ProtectionRequestsTests
{
    [TestMethod]
    public void ASuggestedStopAnswersForItsPktDay()
    {
        // 2026-12-01 10:00 PKT is 05:00 UTC; the next PKT midnight is 2026-12-01 19:00 UTC.
        Assert.AreEqual(new DateTime(2026, 12, 1, 19, 0, 0, DateTimeKind.Utc),
            ProtectionRequests.StopPlaceDeadline(new DateTime(2026, 12, 1, 5, 0, 0, DateTimeKind.Utc)));
        // 23:30 PKT (18:30 UTC) still belongs to that day.
        Assert.AreEqual(new DateTime(2026, 12, 1, 19, 0, 0, DateTimeKind.Utc),
            ProtectionRequests.StopPlaceDeadline(new DateTime(2026, 12, 1, 18, 30, 0, DateTimeKind.Utc)));
    }

    [TestMethod]
    public void AnObserverThatThrowsChangesNothing()
    {
        var seen = new List<ProtectionRequest>();
        var request = new ProtectionRequest(ProtectionRequest.StopPlace, "ATRL", 73, 795.93m, DateTime.UtcNow, DateTime.UtcNow.AddHours(1),
            null, "coverage", "15% below your buy rate");
        ProtectionRequests.Tell([new Throwing(), new Recording(seen)], request, NullLogger.Instance);
        Assert.AreEqual(1, seen.Count, "the next observer is still told");
    }

    [TestMethod]
    public async Task ApprovingASuggestedStopSetsItOnTheUncoveredShares()
    {
        using var rig = new WatchRig();
        rig.Hold("ATRL", 73);

        var set = await TradingCoreEndpoints.ProtectHoldingAsync(rig.Services,
            new ProtectHoldingRequest("atrl", 795.93m, Reason: "Suggested stop, approved on the phone"), "phone:owner", "the phone", default);
        Assert.IsTrue(set.Accepted, set.Message);
        var stop = (await rig.Repository.GetProtectiveStopsAsync(openOnly: true)).Single();
        Assert.AreEqual(("ATRL", 795.93m, 787.97m, 73, true), (stop.Symbol, stop.StopTrigger, stop.StopLimit, stop.DesiredQuantity, stop.OperatorOriginated));
        StringAssert.Contains(stop.StateReason, "Set from the phone by phone:owner");

        var again = await TradingCoreEndpoints.ProtectHoldingAsync(rig.Services, new ProtectHoldingRequest("ATRL", 800m), "phone:owner", "the phone", default);
        Assert.AreEqual((false, 409), (again.Accepted, again.HttpStatus), "every share is already covered: nothing twice");
    }

    [TestMethod]
    public void ADeclinedSuggestionIsWithdrawnForTheDay()
    {
        using var rig = new WatchRig();
        var watch = new ProtectionCoverageWatch(rig.Services, NullLogger<ProtectionCoverageWatch>.Instance);
        Assert.IsFalse(watch.Decline("ATRL"), "nothing was suggested, so nothing was withdrawn");
        Assert.AreEqual(0, watch.Proposals.Count);
    }

    private sealed class Throwing : IProtectionRequestObserver
    {
        public void OnRequested(ProtectionRequest request) => throw new InvalidOperationException("push down");
    }

    private sealed class Recording(List<ProtectionRequest> seen) : IProtectionRequestObserver
    {
        public void OnRequested(ProtectionRequest request) => seen.Add(request);
    }
}
