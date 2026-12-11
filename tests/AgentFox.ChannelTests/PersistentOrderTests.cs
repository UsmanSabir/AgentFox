using TradingAgent.Models;
using TradingAgent.Reconciliation;
using TradingAgent.Risk;
using TradingAgent.Trading;

namespace AgentFox.ChannelTests;

[TestClass]
public sealed class PersistentOrderTests
{
    private static readonly DateOnly Today = new(2026, 8, 21);
    private static readonly DateOnly Tomorrow = new(2026, 8, 22);
    private static readonly DateTime Now = new(2026, 8, 21, 5, 0, 0, DateTimeKind.Utc);

    [TestMethod]
    public void Eligibility_AllowsRestingOrders_ButNeverMarket()
    {
        Assert.IsNull(PersistentOrderDecisions.ValidateEligibility("LIMIT"));
        Assert.IsNull(PersistentOrderDecisions.ValidateEligibility("STOPLOSS"));
        StringAssert.Contains(PersistentOrderDecisions.ValidateEligibility("MARKET"), "one-shot");
    }

    [TestMethod]
    public void Quantity_UsesOnlyTheUnfilledRemainder()
    {
        var intent = Intent(quantity: 100);
        Assert.AreEqual(35, PersistentOrderDecisions.QuantityToPlace(intent, filled: 65));
        Assert.AreEqual(0, PersistentOrderDecisions.QuantityToPlace(intent, filled: 100));
    }

    [TestMethod]
    public void SellQuantity_IsClampedToUncommittedHoldings()
    {
        var intent = Intent(quantity: 100) with { Action = "SELL" };
        Assert.AreEqual(25,
            PersistentOrderDecisions.QuantityToPlace(intent, filled: 40, availableToSell: 25));
    }

    [TestMethod]
    public void SellAvailability_SubtractsOutstandingSellsFromHoldings()
    {
        var snapshot = Snapshot(
            positions: [new("LUCK", 50m)],
            openOrders: [new("S1", "LUCK", "SEL", 20, 900m)]);

        var decision = SellQuantityRule.Available(
            snapshot, "LUCK", Now, TimeSpan.FromMinutes(2));

        Assert.IsTrue(decision.Known);
        Assert.AreEqual(30, decision.AvailableQuantity);
    }

    [TestMethod]
    public void SellAvailability_FailsClosedWhenAnOpenSellQuantityIsUnknown()
    {
        var snapshot = Snapshot(
            positions: [new("LUCK", 50m)],
            openOrders: [new("S1", "LUCK", "SELL", null, 900m)]);

        var decision = SellQuantityRule.Available(
            snapshot, "LUCK", Now, TimeSpan.FromMinutes(2));

        Assert.IsFalse(decision.Known);
        StringAssert.Contains(decision.Reason, "no remaining quantity");
    }

    [TestMethod]
    public void SellSizing_ReducesOneHundredRequestedToFiftyHeld()
    {
        IReadOnlyList<IReadOnlyList<TradingSignal>> groups =
        [
            [new() { Action = "SELL", Symbol = "LUCK", Quantity = 100,
                     OrderType = "LIMIT", EntryPrice = 900m }]
        ];

        var plan = SellQuantityRule.SizeIndependentSells(
            groups,
            Snapshot(positions: [new("LUCK", 50m)]),
            Now,
            TimeSpan.FromMinutes(2));

        Assert.IsNull(plan.Problem);
        Assert.AreEqual(50, plan.Groups[0][0].Quantity);
        Assert.AreEqual(100, plan.Adjustments.Single().RequestedQuantity);
        Assert.AreEqual(100, groups[0][0].Quantity, "The approved request must remain immutable.");
    }

    [TestMethod]
    public void Attempt_IsOncePerTradingDate_AndNeverWhileResting()
    {
        var intent = Intent(quantity: 100) with { LastAttemptSessionDate = Today };
        Assert.IsFalse(PersistentOrderDecisions.MayAttempt(
            intent, Now, Today, ownOrderIsResting: false, out _));
        Assert.IsTrue(PersistentOrderDecisions.MayAttempt(
            intent, Now, Tomorrow, ownOrderIsResting: false, out _));
        Assert.IsFalse(PersistentOrderDecisions.MayAttempt(
            intent, Now, Tomorrow, ownOrderIsResting: true, out _));
    }

    [TestMethod]
    public void Attempt_StopsAtExpiryOrUnknownAttention()
    {
        var expired = Intent(quantity: 10) with { ExpiresUtc = Now };
        Assert.IsFalse(PersistentOrderDecisions.MayAttempt(
            expired, Now, Today, false, out _));

        var attention = Intent(quantity: 10) with { State = "attention" };
        Assert.IsFalse(PersistentOrderDecisions.MayAttempt(
            attention, Now, Today, false, out _));
    }

    [TestMethod]
    public void PriorAcceptedOrderWithoutObservedClose_StopsReplacement()
    {
        var intent = Intent(10) with { LastAttemptSessionDate = Today };
        var accepted = new PersistentOrderPlacement
        {
            PlacementId = "p1",
            IntentId = intent.IntentId,
            SessionDate = Today,
            Attempt = 1,
            Quantity = 10,
            State = "accepted"
        };
        Assert.IsTrue(PersistentOrderDecisions.PriorOutcomeWasNotObserved(
            intent, accepted, Tomorrow));
        Assert.IsFalse(PersistentOrderDecisions.PriorOutcomeWasNotObserved(
            intent, accepted with { State = "lapsed" }, Tomorrow));
    }

    [TestMethod]
    public void Retry_IsOfferedOnlyForLatestKnownFailureToday()
    {
        var intent = Intent(10) with { LastAttemptSessionDate = Today };
        var failed = Placement("failed");

        Assert.IsTrue(PersistentOrderDecisions.CanRetryFailedToday(
            intent, failed, Now, Today, out _));
        Assert.IsFalse(PersistentOrderDecisions.CanRetryFailedToday(
            intent, failed with { State = "unknown" }, Now, Today, out _));
        Assert.IsFalse(PersistentOrderDecisions.CanRetryFailedToday(
            intent, failed, Now, Tomorrow, out _));
    }

    [TestMethod]
    public void Retry_BrokerCheckStopsForMatchingRestingOrderOrRecentFill()
    {
        var intent = Intent(10) with { LastAttemptSessionDate = Today };
        var failed = Placement("failed");
        var resting = Snapshot(openOrders: [new("O-1", "FFC", "BUY", 10, 550m)]);
        var fill = Snapshot() with
        {
            Fills = [new("O-2", "FFC", "BUY", 10, 550m, failed.CreatedUtc)]
        };
        var queued = Snapshot() with
        {
            OrderEvents = [new("O-4", "FFC", "BUY", "QUE", 10, 550m, failed.CreatedUtc)]
        };

        StringAssert.Contains(PersistentOrderDecisions.FindPossibleBrokerMatch(
            intent, failed, 10, resting), "O-1");
        StringAssert.Contains(PersistentOrderDecisions.FindPossibleBrokerMatch(
            intent, failed, 10, fill), "O-2");
        StringAssert.Contains(PersistentOrderDecisions.FindPossibleBrokerMatch(
            intent, failed, 10, queued), "O-4");
        Assert.IsNull(PersistentOrderDecisions.FindPossibleBrokerMatch(
            intent, failed, 10, queued with
            {
                OrderEvents =
                [
                    new("O-4", "FFC", "BUY", "QUE", 10, 550m, failed.CreatedUtc),
                    new("O-4", "FFC", "BUY", "REJ", 10, 550m, failed.CreatedUtc.AddSeconds(1))
                ]
            }));
        Assert.IsNull(PersistentOrderDecisions.FindPossibleBrokerMatch(
            intent, failed, 10, Snapshot(openOrders: [new("O-3", "FFC", "SEL", 10, 550m)])));
    }

    [TestMethod]
    public void PriceIntent_NeverMakesALimitWorse()
    {
        var buy = Signal("BUY", "LIMIT", 100m);
        Assert.IsNotNull(PriceIntentRule.Validate(buy, 101m, null));
        Assert.IsNull(PriceIntentRule.Validate(buy, 99m, null));

        var sell = Signal("SELL", "LIMIT", 100m);
        Assert.IsNotNull(PriceIntentRule.Validate(sell, 99m, null));
        Assert.IsNull(PriceIntentRule.Validate(sell, 101m, null));
    }

    [TestMethod]
    public void PriceIntent_StopCannotDriftAtAll()
    {
        var stop = Signal("SELL", "STOPLOSS", 100m);
        stop.LimitPrice = 99m;
        Assert.IsNull(PriceIntentRule.Validate(stop, 100m, 99m));
        Assert.IsNotNull(PriceIntentRule.Validate(stop, 100.01m, 99m));
        Assert.IsNotNull(PriceIntentRule.Validate(stop, 100m, 98.99m));
    }

    [TestMethod]
    public void AutoRetryBackoff_DoublesFromOneMinuteToAHalfHourCeiling()
    {
        Assert.AreEqual(TimeSpan.FromMinutes(1), PersistentOrderDecisions.AutoRetryDelayFor(0));
        Assert.AreEqual(TimeSpan.FromMinutes(1), PersistentOrderDecisions.AutoRetryDelayFor(1));
        Assert.AreEqual(TimeSpan.FromMinutes(2), PersistentOrderDecisions.AutoRetryDelayFor(2));
        Assert.AreEqual(TimeSpan.FromMinutes(4), PersistentOrderDecisions.AutoRetryDelayFor(3));
        Assert.AreEqual(TimeSpan.FromMinutes(8), PersistentOrderDecisions.AutoRetryDelayFor(4));
        Assert.AreEqual(TimeSpan.FromMinutes(16), PersistentOrderDecisions.AutoRetryDelayFor(5));
        Assert.AreEqual(TimeSpan.FromMinutes(30), PersistentOrderDecisions.AutoRetryDelayFor(6));
        Assert.AreEqual(TimeSpan.FromMinutes(30), PersistentOrderDecisions.AutoRetryDelayFor(400));
    }

    [TestMethod]
    public void AutoRetryBackoff_CountsOnlyTheTrailingRunOfFailuresOnTheSameDate()
    {
        // An accepted placement between two failures resets the backoff; yesterday's failures never
        // count towards today's.
        Assert.AreEqual(2, PersistentOrderDecisions.ConsecutiveFailedAttemptsOn(
            [Failed(1), Failed(2)], Today));
        Assert.AreEqual(1, PersistentOrderDecisions.ConsecutiveFailedAttemptsOn(
            [Failed(1), Placement("accepted") with { Attempt = 2 }, Failed(3)], Today));
        Assert.AreEqual(0, PersistentOrderDecisions.ConsecutiveFailedAttemptsOn(
            [Failed(1), Placement("accepted") with { Attempt = 2 }], Today));
        Assert.AreEqual(0, PersistentOrderDecisions.ConsecutiveFailedAttemptsOn(
            [Failed(1) with { SessionDate = Today.AddDays(-1) }], Today));
    }

    [TestMethod]
    public void AutoRetry_IsNotDueUntilTheBackoffHasElapsed()
    {
        // The live 2026-09-09 shape: one failure, then the poll cycle comes round 60s later.
        var failures = new[] { Failed(1) with { CreatedUtc = Now, Message = "Insufficient Exposure" } };

        Assert.IsFalse(PersistentOrderDecisions.AutoRetryIsDue(
            failures, Today, Now.AddSeconds(30), out var waiting));
        Assert.IsTrue(PersistentOrderDecisions.AutoRetryIsDue(
            failures, Today, Now.AddMinutes(1), out _));

        // The reason carries the broker's own words and the wait, because it is what the operator reads.
        StringAssert.Contains(waiting, "Insufficient Exposure");
        StringAssert.Contains(waiting, "1 attempt(s) have failed");

        // Four in a row and the wait is eight minutes, not one — the loop this exists to stop.
        var four = new[] { Failed(1), Failed(2), Failed(3), Failed(4) with { CreatedUtc = Now } };
        Assert.IsFalse(PersistentOrderDecisions.AutoRetryIsDue(
            four, Today, Now.AddMinutes(7), out _));
        Assert.IsTrue(PersistentOrderDecisions.AutoRetryIsDue(
            four, Today, Now.AddMinutes(8), out _));
    }

    [TestMethod]
    public void AutoRetry_IsDueWhenNothingHasFailedToday()
    {
        // No history at all, and a history whose last placement was accepted: neither is a backoff.
        Assert.IsTrue(PersistentOrderDecisions.AutoRetryIsDue([], Today, Now, out _));
        Assert.IsTrue(PersistentOrderDecisions.AutoRetryIsDue(
            [Placement("accepted")], Today, Now, out _));
    }

    // ── Friday's prayer break clears the book (reported 2026-12-11) ──────────────────────────────────
    private static readonly DateOnly Friday = new(2026, 12, 11);
    private static readonly IReadOnlyList<(TimeOnly Start, TimeOnly End)> FridaySittings =
        [(new TimeOnly(9, 17), new TimeOnly(12, 0)), (new TimeOnly(14, 32), new TimeOnly(16, 30))];

    /// <summary>A Friday PKT wall-clock time as UTC (PKT is UTC+5, no daylight saving).</summary>
    private static DateTime FridayUtc(int hour, int minute) =>
        new DateTime(2026, 12, 11, hour, minute, 0, DateTimeKind.Utc).AddHours(-5);

    private static DateTime FridayPkt(int hour, int minute) => new(2026, 12, 11, hour, minute, 0);

    private static PersistentOrderPlacement FridayPlacement(string state, int hour, int minute) =>
        Placement(state) with { SessionDate = Friday, CreatedUtc = FridayUtc(hour, minute) };

    [TestMethod]
    public void BreakClearance_AMorningOrderIsOwedAPlacementInTheAfternoonSitting()
    {
        var cleared = PersistentOrderDecisions.ClearedAtBreak(
            FridayPlacement("accepted", 10, 5), Friday, FridaySittings, FridayPkt(14, 33), FridayUtc(14, 32));

        Assert.IsNotNull(cleared);
        Assert.AreEqual(new TimeOnly(12, 0), cleared.BreakAt);
        Assert.AreEqual(new TimeOnly(14, 32), cleared.ResumesAt);
    }

    [TestMethod]
    public void BreakClearance_IsKnownDuringTheBreak_AndForAPreOpenOrder()
    {
        Assert.IsNotNull(PersistentOrderDecisions.ClearedAtBreak(
            FridayPlacement("accepted", 10, 5), Friday, FridaySittings, FridayPkt(13, 0), FridayUtc(12, 1)));
        Assert.IsNotNull(PersistentOrderDecisions.ClearedAtBreak(
            FridayPlacement("accepted", 8, 47), Friday, FridaySittings, FridayPkt(14, 40), FridayUtc(14, 33)));
    }

    [TestMethod]
    public void BreakClearance_StillAppliesToAPlacementThisRuleAlreadyLapsed()
    {
        // The lapse was written but the claim did not go through (approval, window): the next pass retries.
        Assert.IsNotNull(PersistentOrderDecisions.ClearedAtBreak(
            FridayPlacement("lapsed", 10, 5), Friday, FridaySittings, FridayPkt(14, 45), FridayUtc(14, 40)));
    }

    [TestMethod]
    public void BreakClearance_NeedsABrokerReadingTakenAfterTheBreakBegan()
    {
        // A reading from before the break, or before the order existed, cannot show it gone.
        Assert.IsNull(PersistentOrderDecisions.ClearedAtBreak(
            FridayPlacement("accepted", 10, 5), Friday, FridaySittings, FridayPkt(14, 33), FridayUtc(11, 50)));
        Assert.IsNull(PersistentOrderDecisions.ClearedAtBreak(
            FridayPlacement("accepted", 10, 5), Friday, FridaySittings, FridayPkt(14, 33), FridayUtc(10, 0)));
    }

    [TestMethod]
    public void BreakClearance_NeverAppliesToTheAfternoonsOwnOrder_OrAfterTheClose()
    {
        // The afternoon's placement was made after the break, so the break did not clear it.
        Assert.IsNull(PersistentOrderDecisions.ClearedAtBreak(
            FridayPlacement("accepted", 14, 33), Friday, FridaySittings, FridayPkt(15, 0), FridayUtc(14, 59)));
        // After the last sitting the close cleared it, and the next trading date places it as before.
        Assert.IsNull(PersistentOrderDecisions.ClearedAtBreak(
            FridayPlacement("accepted", 10, 5), Friday, FridaySittings, FridayPkt(16, 31), FridayUtc(16, 31)));
    }

    [TestMethod]
    public void BreakClearance_IgnoresFailuresOtherDatesAndSingleSittingDays()
    {
        Assert.IsNull(PersistentOrderDecisions.ClearedAtBreak(
            FridayPlacement("failed", 10, 5), Friday, FridaySittings, FridayPkt(14, 33), FridayUtc(14, 32)));
        Assert.IsNull(PersistentOrderDecisions.ClearedAtBreak(
            FridayPlacement("unknown", 10, 5), Friday, FridaySittings, FridayPkt(14, 33), FridayUtc(14, 32)));
        Assert.IsNull(PersistentOrderDecisions.ClearedAtBreak(
            FridayPlacement("accepted", 10, 5) with { SessionDate = Friday.AddDays(-1) },
            Friday, FridaySittings, FridayPkt(14, 33), FridayUtc(14, 32)));
        Assert.IsNull(PersistentOrderDecisions.ClearedAtBreak(
            FridayPlacement("accepted", 10, 5), Friday,
            [(new TimeOnly(9, 32), new TimeOnly(15, 30))], FridayPkt(14, 33), FridayUtc(14, 32)));
        Assert.IsNull(PersistentOrderDecisions.ClearedAtBreak(
            FridayPlacement("accepted", 10, 5), Friday, null, FridayPkt(14, 33), FridayUtc(14, 32)));
    }

    private static PersistentOrderPlacement Failed(int attempt) =>
        Placement("failed") with { Attempt = attempt, PlacementId = $"placement-{attempt}" };

    private static PersistentOrderIntent Intent(int quantity) => new()
    {
        IntentId = "intent-1",
        Symbol = "FFC",
        Action = "BUY",
        Quantity = quantity,
        OrderType = "LIMIT",
        Price = 550m,
        ExpiresUtc = Now.AddDays(30)
    };

    private static PersistentOrderPlacement Placement(string state) => new()
    {
        PlacementId = "placement-1",
        IntentId = "intent-1",
        SessionDate = Today,
        Attempt = 1,
        Quantity = 10,
        State = state,
        RequestedPrice = 550m,
        CreatedUtc = Now
    };

    private static TradingSignal Signal(string action, string type, decimal price) => new()
    {
        Action = action,
        Symbol = "FFC",
        Quantity = 10,
        OrderType = type,
        EntryPrice = price,
        PreservePriceIntent = true
    };

    private static BrokerReconciliationSnapshot Snapshot(
        IReadOnlyList<BrokerPosition>? positions = null,
        IReadOnlyList<BrokerWorkingOrder>? openOrders = null) =>
        new(true, true, "ok", Now)
        {
            Positions = positions ?? [],
            OpenOrders = openOrders ?? []
        };
}
