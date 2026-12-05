using TradingAgent.Persistence;
using TradingAgent.Watchlist;

namespace AgentFox.ChannelTests.Simulation;

/// <summary>
/// A stop cancelled outside Stockji (owner, 2026-11-29). Live coverage re-places a stop whose order left the book, since a
/// halt or the Friday break (12:00, every pending order cancelled) leaves positions bare. But the owner cancelling it in
/// the broker's app, to sell by hand, got it straight back and the sale refused. The circumstances of the cancel decide;
/// anything uncertain is the venue's, and the stop goes back in at once as before.
/// </summary>
[TestClass]
public sealed class ExternalCancelTests
{
    private const string Symbol = "PPL";

    private static readonly DateTime SittingOpen = new(2026, 12, 4, 4, 17, 0, DateTimeKind.Utc);   // Fri 09:17 PKT

    private static OrderSighting Departed(DateTime lastSeenUtc, string reason = "today's activity log records it as CLX.",
        OrderPresence presence = OrderPresence.Cancelled) =>
        new(new ProtectiveStopOrder("s1", new DateOnly(2026, 12, 4), "123", 100, lastSeenUtc.AddMinutes(-5),
            LastSeenUtc: lastSeenUtc), presence, 0, $"Order 123 left the book: {reason}");

    // ── Who cancelled it (pure) ─────────────────────────────────────────────────

    [TestMethod]
    public void OneOrderCancelledDuringTheSittingIsTheOwners()
    {
        var call = ExternalCancels.Classify(Departed(SittingOpen.AddMinutes(30)), SittingOpen, false, 0);
        Assert.AreEqual(DepartureCause.Owner, call.Cause, call.Why);
    }

    [TestMethod]
    public void AnOrderLastSeenBeforeThisSittingWasClearedByTheBreak()
    {
        // Seen resting at 11:40 in the morning sitting; it is 14:40 in the afternoon one: the 12:00 break cleared it.
        var afternoon = new DateTime(2026, 12, 4, 9, 32, 0, DateTimeKind.Utc);
        var call = ExternalCancels.Classify(Departed(new DateTime(2026, 12, 4, 6, 40, 0, DateTimeKind.Utc)), afternoon, false, 0);
        Assert.AreEqual(DepartureCause.Venue, call.Cause);
        StringAssert.Contains(call.Why, "break");
    }

    [TestMethod]
    public void EveryOtherSignIsTheVenues()
    {
        var seen = SittingOpen.AddMinutes(30);
        Assert.AreEqual(DepartureCause.Venue, ExternalCancels.Classify(Departed(seen), SittingOpen, marketDisturbed: true, 0).Cause, "a halt");
        Assert.AreEqual(DepartureCause.Venue, ExternalCancels.Classify(Departed(seen), SittingOpen, false, othersInBurst: 1).Cause, "a burst");
        Assert.AreEqual(DepartureCause.Venue, ExternalCancels.Classify(Departed(seen), sittingStartUtc: null, false, 0).Cause, "between sittings");
        Assert.AreEqual(DepartureCause.Venue, ExternalCancels.Classify(Departed(seen, "today's activity log records it as REJ."), SittingOpen, false, 0).Cause, "rejected");
        Assert.AreEqual(DepartureCause.Venue, ExternalCancels.Classify(Departed(seen, "records it as EXP."), SittingOpen, false, 0).Cause, "expired");
        Assert.AreEqual(DepartureCause.Venue, ExternalCancels.Classify(Departed(seen, "missing", OrderPresence.Gone), SittingOpen, false, 0).Cause,
            "missing with no recorded reason");
    }

    [TestMethod]
    public void FridaysTwoSittingsAreFoundByTheClock()
    {
        IReadOnlyList<(TimeOnly, TimeOnly)> friday = [(new(9, 17), new(12, 0)), (new(14, 32), new(16, 30))];
        var day = new DateTime(2026, 12, 4);
        Assert.AreEqual(new DateTime(2026, 12, 4, 4, 17, 0, DateTimeKind.Utc), ExternalCancels.SittingStartUtc(friday, day.AddHours(11)));
        Assert.IsNull(ExternalCancels.SittingStartUtc(friday, day.AddHours(13)), "the break");
        Assert.AreEqual(new DateTime(2026, 12, 4, 9, 32, 0, DateTimeKind.Utc), ExternalCancels.SittingStartUtc(friday, day.AddHours(15)));
        Assert.IsNull(ExternalCancels.SittingStartUtc(null, day.AddHours(11)));
    }

    [TestMethod]
    public void TodaysHoldsAreRebuiltFromTheDecisionLog_TheLatestRowWins()
    {
        var today = new DateOnly(2026, 12, 4);
        var now = new DateTime(2026, 12, 4, 6, 0, 0, DateTimeKind.Utc);
        RuleShadowDecision Row(int minute, string stop, string said) =>
            new(now.AddMinutes(minute - 60), ExternalCancels.Rule, Symbol, stop, "hold", said, "");

        var holds = ExternalCancels.Restore(
        [
            Row(1, "a", "off today"),
            Row(2, "b", $"wait until {now.AddMinutes(10):O}"),
            Row(3, "c", $"wait until {now.AddMinutes(-1):O}"),
            Row(4, "d", "off today"), Row(5, "d", "released"),
            Row(6, "e", "something else"),
        ], today, now);

        CollectionAssert.AreEquivalent(new[] { "a", "b" }, holds.Keys.ToList(), "c expired, d released, e unreadable");
        Assert.AreEqual(ExternalCancelHold.OffToday, holds["a"].Kind);
        Assert.AreEqual(now.AddMinutes(10), holds["b"].UntilUtc);
        Assert.IsFalse(holds["a"].Holds(now, today.AddDays(1)), "a hold never outlives its session");
    }

    [TestMethod]
    [DataRow(22, 35, DisplayName = "late evening: now + 2 h would cross midnight")]
    [DataRow(0, 20, DisplayName = "just after midnight: now − 60 min would fall on yesterday")]
    [DataRow(11, 0, DisplayName = "mid-morning")]
    public void TheSimulatedSittingIsInProgressAtAnyHour(int hour, int minute)
    {
        // The scenarios below run on the real clock; their sitting must be in progress whenever they run.
        var pktNow = new DateTime(2026, 12, 4, hour, minute, 0);
        var calendar = new SimCalendar();
        calendar.SittingFrom(minutesAgo: 60, pktNow);

        var start = ExternalCancels.SittingStartUtc(calendar.Sittings, pktNow);

        Assert.IsNotNull(start, $"no sitting in progress at {pktNow:HH:mm} PKT");
        Assert.IsTrue(start <= pktNow.AddHours(-5), "the sitting opened before now");
    }

    // ── Against the real worker and a simulated broker ──────────────────────────

    [TestMethod]
    public async Task CancelledInTheBrokersAppTheStopStaysOff_AndComesBackForWhatIsLeft()
    {
        using var h = new ProtectionHarness(0m, Symbol);
        h.Calendar.SittingFrom(minutesAgo: 60);
        await h.ProtectHoldingAsync(Symbol, 100, 230m, trigger: 220m, limit: 217.80m);
        await h.RunPassAsync();
        Assert.AreEqual(1, h.Broker.RestingSells(Symbol).Count);

        await h.Broker.CancelOrderAsync(h.Broker.RestingSells(Symbol).Single().OrderNo);
        h.Broker.SetHolding(Symbol, 40, 230m);   // sold 60 by hand
        await h.RunPassAsync();
        await h.RunPassAsync();

        Assert.AreEqual(0, h.Broker.RestingSells(Symbol).Count, "kept off: the owner is selling by hand");
        Assert.IsTrue(h.Notifier.Sent.Any(m => m.Message.Contains("cancelled outside Stockji")));
        var stop = (await h.Repository.GetProtectiveStopsAsync(openOnly: true)).Single(s => s.State == "active");
        Assert.AreEqual(ExternalCancelHold.Wait, h.Worker.ExternalHoldFor(stop.StopId, h.Today)?.Kind);

        await h.Worker.SetExternalHoldAsync(stop, null, "owner: release", default);   // "Put it back now"
        await h.RunPassAsync();
        await h.RunPassAsync();

        Assert.AreEqual(40, h.Broker.RestingSells(Symbol).Sum(o => o.Remaining), "back, for what is still held — never more");
    }

    [TestMethod]
    public async Task AnOrderTheBreakClearedIsPutBackForTheNextSitting()
    {
        using var h = new ProtectionHarness(0m, Symbol);
        h.Calendar.SittingFrom(minutesAgo: 60);
        await h.ProtectHoldingAsync(Symbol, 100, 230m, trigger: 220m, limit: 217.80m);
        await h.RunPassAsync();

        // The morning sitting ends; its pending orders are cleared; the afternoon sitting opens after the order was seen.
        await h.Broker.CancelOrderAsync(h.Broker.RestingSells(Symbol).Single().OrderNo);
        await Task.Delay(1100);
        h.Calendar.SittingFrom(minutesAgo: 0);
        await h.RunPassAsync();

        Assert.AreEqual(100, h.Broker.RestingSells(Symbol).Sum(o => o.Remaining), "the venue's cancel: re-placed at once");
        Assert.IsFalse(h.Notifier.Sent.Any(m => m.Message.Contains("cancelled outside Stockji")));
    }

    [TestMethod]
    public async Task TwoStopOrdersLeavingAtOnceAreAHalt_NotACancel()
    {
        using var h = new ProtectionHarness(0m, Symbol, "OGDC");
        h.Calendar.SittingFrom(minutesAgo: 60);
        await h.ProtectHoldingAsync(Symbol, 100, 230m, trigger: 220m, limit: 217.80m);
        await h.ProtectHoldingAsync("OGDC", 50, 200m, trigger: 190m, limit: 188.10m);
        await h.RunPassAsync();
        Assert.AreEqual(2, h.Broker.RestingSells(Symbol).Count + h.Broker.RestingSells("OGDC").Count);

        foreach (var order in h.Broker.RestingSells(Symbol).Concat(h.Broker.RestingSells("OGDC")).ToList())
            await h.Broker.CancelOrderAsync(order.OrderNo);
        await h.RunPassAsync();
        await h.RunPassAsync();   // the first was read as one cancel until the second arrived; its hold is released

        Assert.AreEqual(100, h.Broker.RestingSells(Symbol).Sum(o => o.Remaining));
        Assert.AreEqual(50, h.Broker.RestingSells("OGDC").Sum(o => o.Remaining));
    }

    [TestMethod]
    public async Task KeptOffTodaySurvivesARestart_AndTheNextSessionPlacesItAgain()
    {
        using var h = new ProtectionHarness(0m, Symbol);
        h.Calendar.SittingFrom(minutesAgo: 60);
        var stop = await h.ProtectHoldingAsync(Symbol, 100, 230m, trigger: 220m, limit: 217.80m);
        await h.RunPassAsync();
        await h.Broker.CancelOrderAsync(h.Broker.RestingSells(Symbol).Single().OrderNo);
        await h.RunPassAsync();

        await h.Worker.SetExternalHoldAsync(stop, ExternalCancelHold.OffToday, "owner: off-today", default);
        h.Restart();
        await h.RunPassAsync();
        Assert.AreEqual(0, h.Broker.RestingSells(Symbol).Count, "the decision log keeps the choice across the restart");

        h.RollToNextSession();
        h.Calendar.SittingFrom(minutesAgo: 60);
        await h.RunPassAsync();
        Assert.AreEqual(100, h.Broker.RestingSells(Symbol).Sum(o => o.Remaining), "today only");
    }

    [TestMethod]
    public void AHeldStopIsShownAsOff_NotAsProtection()
    {
        var h = new HoldingCoverage(Symbol, 100, CoverageStatus.Protected, 100, false, 100, 0, 0,
            [new CoverageStop("s1", 220m, 217.8m, 100, true)], [], []);
        var until = new DateTime(2026, 12, 4, 6, 0, 0, DateTimeKind.Utc);
        var holds = new Dictionary<string, ExternalCancelHold>
        {
            ["s1"] = new("s1", Symbol, ExternalCancelHold.Wait, until, new DateOnly(2026, 12, 4), until.AddMinutes(-15), "")
        };

        var shown = ProtectionCoverageWatch.WithHolds(h, holds);
        Assert.AreEqual(ExternalCancelHold.Wait, shown.Stops.Single().HoldKind);
        Assert.AreEqual(until, shown.Stops.Single().HeldUntilUtc);
        Assert.IsTrue(shown.Warnings.Single().Contains("cancelled outside Stockji"));
        Assert.AreSame(h, ProtectionCoverageWatch.WithHolds(h, new Dictionary<string, ExternalCancelHold>()), "nothing held: unchanged");
    }
}
