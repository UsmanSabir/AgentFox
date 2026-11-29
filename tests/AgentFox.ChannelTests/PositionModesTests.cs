using TradingAgent.AhlAnalytics;
using TradingAgent.Config;
using TradingAgent.Research;
using TradingAgent.Watchlist;

namespace AgentFox.ChannelTests;

/// <summary>TRADE and INVESTMENT positions, volume climax, the weekly rule and pre-event timing (plan step 11).</summary>
[TestClass]
public sealed class PositionModesTests
{
    private static readonly DateOnly Monday = new(2026, 11, 30);
    private static readonly TradingAgentOptions Options = new();
    private static bool Weekday(DateOnly d) => d.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday);

    private static List<PsxEodClose> Sessions(IEnumerable<(decimal Close, long Volume)> bars)
    {
        var list = bars.ToList();
        var result = new List<PsxEodClose>();
        var d = Monday;
        for (var i = list.Count - 1; i >= 0; i--)
        {
            while (!Weekday(d)) d = d.AddDays(-1);
            result.Insert(0, new PsxEodClose(d, list[i].Close, list[i].Volume));
            d = d.AddDays(-1);
        }
        return result;
    }

    // ── which mode ───────────────────────────────────────────────────────────

    [TestMethod]
    public void AnUnmarkedPositionIsAnInvestmentAndAStrategysOwnIsATrade()
    {
        Assert.AreEqual(PositionModes.Investment, PositionModes.Effective(null), "existing holdings");
        Assert.AreEqual(PositionModes.Investment, PositionModes.Effective(new PositionPlan { Symbol = "PPL" }), "manual buys");
        Assert.AreEqual(PositionModes.Trade, PositionModes.Effective(new PositionPlan { Symbol = "PPL", Mode = "TRADE" }));
        Assert.IsTrue(PositionPlans.Validate(new PositionPlan { Symbol = "PPL" }).Count == 0, "an unset mode is valid");
    }

    [TestMethod]
    public void TheOwnersValuesAreTheDefaults()
    {
        var t = Options.TradeMode;
        Assert.AreEqual((2m, 1.5m, 2.5m), (t.InitialStopAtrMultiple, t.BreakEvenAtR, t.TrailAtrMultiple));
        Assert.IsTrue(t.RelativeStrengthExit && t.VolumeClimax);
        Assert.AreEqual((3m, 2m, 50m), (t.VolumeClimaxDropPct, t.VolumeClimaxAdvMultiple, t.VolumeClimaxExitPct));
        Assert.AreEqual(6, t.TimeStopWeeks, "owner: 6 weeks");
        Assert.AreEqual((15m, 40), (Options.InvestmentMode.CatastrophicBelowHighestWeeklyClosePct, Options.InvestmentMode.WeeklyAverageWeeks));
        Assert.AreEqual((2, 25m), (Options.PreEvent.TradingDaysBefore, Options.PreEvent.TradeTrimPct));
        Assert.AreEqual(1m, Options.PreEvent.TradeTightenStopAtrMultiple, "owner: 1 × ATR");
    }

    [TestMethod]
    public void TradeTurnsOnRelativeStrengthAndInvestmentTurnsOffTimeAndRelativeStrength()
    {
        var trade = PositionModes.Apply(new PositionPlan { Symbol = "PPL", Mode = "TRADE", TimeStopWeeks = 4 }, Options);
        Assert.IsTrue(trade.RelativeStrengthExit);
        Assert.AreEqual(4, trade.TimeStopWeeks, "a plan's own weeks win");
        Assert.AreEqual(6, PositionModes.Apply(new PositionPlan { Symbol = "PPL", Mode = "TRADE" }, Options).TimeStopWeeks,
            "otherwise the mode's 6 weeks");

        var investment = PositionModes.Apply(new PositionPlan
            { Symbol = "PPL", Mode = "INVESTMENT", RelativeStrengthExit = true, TimeStopWeeks = 6, TimeStopExits = true }, Options);
        Assert.IsFalse(investment.RelativeStrengthExit);
        Assert.IsNull(investment.TimeStopWeeks);
        Assert.IsFalse(investment.TimeStopExits);
    }

    // ── volume climax ────────────────────────────────────────────────────────

    private static List<PsxEodClose> Climax(decimal lastClose, long lastVolume) =>
        Sessions(Enumerable.Repeat((100m, 1_000L), 21).Append((lastClose, lastVolume)));

    [TestMethod]
    public void AFallOfMoreThanThreePercentOnMoreThanTwiceTheVolumeProposesHalf()
    {
        var exit = PositionModes.VolumeClimax("PPL", Climax(96m, 2_500), Options.TradeMode);
        Assert.IsNotNull(exit);
        Assert.AreEqual("volume-climax", exit.Rule);
        StringAssert.Contains(exit.Reason, "50%");
    }

    [TestMethod]
    public void TheClimaxNeedsBothTheFallAndTheVolume()
    {
        Assert.IsNull(PositionModes.VolumeClimax("PPL", Climax(97m, 2_500), Options.TradeMode), "exactly 3% is not more than 3%");
        Assert.IsNull(PositionModes.VolumeClimax("PPL", Climax(96m, 2_000), Options.TradeMode), "exactly 2× is not more than 2×");
        Assert.IsNull(PositionModes.VolumeClimax("PPL", Climax(96m, 0), Options.TradeMode), "an unknown volume decides nothing");
        Assert.IsNull(PositionModes.VolumeClimax("PPL", Climax(96m, 2_500).Skip(5).ToList(), Options.TradeMode), "too short a history");
    }

    // ── weekly rule and the INVESTMENT catastrophic level ────────────────────

    private static List<PsxEodClose> Weeks(params decimal[] fridays) =>
        fridays.Select((c, i) => new PsxEodClose(new DateOnly(2026, 11, 27).AddDays(7 * (i - fridays.Length + 1)), c)).ToList();

    [TestMethod]
    public void WeeksCompleteOnFridayOrWhenTheNextWeekBegins()
    {
        var daily = new List<PsxEodClose>
        {
            new(new DateOnly(2026, 11, 26), 99m), new(new DateOnly(2026, 11, 27), 100m),   // Thu, Fri
            new(Monday, 101m),                                                              // this week, forming
        };
        var weekly = PositionModes.WeeklyCloses(daily, Monday);
        Assert.AreEqual(1, weekly.Count);
        Assert.AreEqual(100m, weekly[0].Close, "the Friday close is the week's close");
    }

    [TestMethod]
    public void TheFirstWeeklyCloseBelowTheFortyWeekAverageProposesAnExitOnce()
    {
        var flat = Enumerable.Repeat(100m, 41).ToArray();
        Assert.IsNull(PositionModes.WeeklyCloseBelowAverage("PPL", Weeks(flat), 40), "at the average is not below it");

        var broke = Weeks([.. flat, 90m]);
        Assert.IsNotNull(PositionModes.WeeklyCloseBelowAverage("PPL", broke, 40));

        var stayedBelow = Weeks([.. flat, 90m, 89m]);
        Assert.IsNull(PositionModes.WeeklyCloseBelowAverage("PPL", stayedBelow, 40), "already below last week: proposed then");
        Assert.IsNull(PositionModes.WeeklyCloseBelowAverage("PPL", Weeks(90m, 80m), 40), "too few weeks decide nothing");
    }

    [TestMethod]
    public void TheInvestmentStopIsFifteenPercentBelowTheHighestWeeklyCloseSinceOpening()
    {
        var weekly = Weeks(250m, 200m, 180m, 190m);
        Assert.AreEqual(212.50m, PositionModes.InvestmentCatastrophicLevel(weekly, null, 15m), "all weeks read when the opening is unknown");
        Assert.AreEqual(170m, PositionModes.InvestmentCatastrophicLevel(weekly, weekly[1].Date, 15m), "the 250 week was before the position");
    }

    // ── stop advice ──────────────────────────────────────────────────────────

    [TestMethod]
    public void ATradeWithNoStopIsAdvisedTwoAtrBelowItsEntry()
    {
        var plan = new PositionPlan { Symbol = "PPL", Mode = "TRADE", EntryPrice = 100m };
        var a = PositionModes.AdviseStop(plan, currentTrigger: null, lastClose: 104m, atr14: 3m, highestClose: null, investmentLevel: null, Options);
        Assert.AreEqual(("initial", 94m), (a!.Kind, a.Level));
    }

    [TestMethod]
    public void ATradeIsAdvisedTheHigherOfBreakEvenAndTheTrailAndNeverLower()
    {
        var plan = new PositionPlan { Symbol = "PPL", Mode = "TRADE", EntryPrice = 100m, InitialStop = 94m };
        // +1.5R = 109; highest 110 → break-even 100; trail 110 − 2.5 × 2 = 105 → the trail wins.
        var a = PositionModes.AdviseStop(plan, 94m, 108m, 2m, 110m, null, Options);
        Assert.AreEqual(("trail", 105m), (a!.Kind, a.Level));

        // A wide ATR: trail 110 − 2.5 × 6 = 95, break-even 100 wins.
        Assert.AreEqual(("break-even", 100m), (PositionModes.AdviseStop(plan, 94m, 108m, 6m, 110m, null, Options)!.Kind, 100m));

        Assert.IsNull(PositionModes.AdviseStop(plan, 106m, 108m, 2m, 110m, null, Options), "never below the current stop");
        Assert.IsNull(PositionModes.AdviseStop(plan, 94m, 108m, null, 110m, null, Options), "no ATR, no TRADE advice");
    }

    [TestMethod]
    public void AnInvestmentIsAdvisedOnlyItsCatastrophicLevel()
    {
        var plan = new PositionPlan { Symbol = "PPL" };
        var a = PositionModes.AdviseStop(plan, 150m, 200m, 2m, 230m, investmentLevel: 170m, Options);
        Assert.AreEqual(("catastrophic", 170m), (a!.Kind, a.Level));
        Assert.IsNull(PositionModes.AdviseStop(plan, 180m, 200m, 2m, 230m, 170m, Options), "no ATR trail, and never lower");
    }

    // ── The fallback stop (owner, 2026-11-29): a stopless holding whose mode gives no level under the price ──────

    [TestMethod]
    [DataRow(100.0, 98.0, 4.0, "fallback-buy-rate", 90.0, DisplayName = "buy rate level 2.5 ATR under the close")]
    [DataRow(50.0, 51.0, 2.0, "fallback-buy-rate", 47.0, DisplayName = "buy rate level exactly 1.5 ATR under")]
    [DataRow(100.0, 104.0, 3.0, "fallback-close", 85.0, DisplayName = "buy rate level under 1 ATR away: too close")]
    [DataRow(100.0, 115.0, 3.0, "fallback-close", 85.0, DisplayName = "buy rate level above the price")]
    public void AStoplessHoldingWhoseModeGivesNoLevelStillGetsOne(double close, double buy, double atr, string kind, double level)
    {
        var a = PositionModes.FallbackStop("AAA", (decimal)close, (decimal)atr, (decimal)buy, Options.StopFallback);
        Assert.AreEqual((kind, (decimal)level), (a!.Kind, a.Level));
        Assert.IsTrue(a.Level < (decimal)close);
    }

    [TestMethod]
    public void WithoutABuyRateOrAtrTheFallbackIsBelowTheClose()
    {
        var noAtr = PositionModes.FallbackStop("AAA", 200m, null, 204m, Options.StopFallback);
        Assert.AreEqual(("fallback-close", 170m), (noAtr!.Kind, noAtr.Level));
        Assert.AreEqual(170m, PositionModes.FallbackStop("AAA", 200m, 4m, null, Options.StopFallback)!.Level);
        Assert.IsNull(PositionModes.FallbackStop("AAA", 0m, 4m, 204m, Options.StopFallback), "no close, nothing");
    }

    [TestMethod]
    public void TheFallbackOnlyStandsInWhenTheModeGivesNothing_AndNeverForAStopThatExists()
    {
        var plan = new PositionPlan { Symbol = "AAA" };
        // 15% below a one-year weekly high of 250 is 212.50, above the 200 close: the INVESTMENT rule gives nothing.
        // The buy-rate level 206 - 2 x 4 = 198 is half an ATR under the close: too close, so 15% below the close.
        var a = PositionModes.AdviseStop(plan, currentTrigger: null, 200m, 4m, null, investmentLevel: 212.50m, Options, buyRate: 206m);
        Assert.AreEqual(("fallback-close", 170m), (a!.Kind, a.Level));

        // Exactly 1 ATR under is far enough: 204 - 2 x 4 = 196.
        var edge = PositionModes.AdviseStop(plan, currentTrigger: null, 200m, 4m, null, investmentLevel: 212.50m, Options, buyRate: 204m);
        Assert.AreEqual(("fallback-buy-rate", 196m), (edge!.Kind, edge.Level));

        // The INVESTMENT rule works (180 under the 200 close), so it wins over any fallback.
        Assert.AreEqual("catastrophic", PositionModes.AdviseStop(plan, null, 200m, 4m, null, 180m, Options, 204m)!.Kind);

        // With a stop already standing, advice only ever raises it: no fallback.
        Assert.IsNull(PositionModes.AdviseStop(plan, currentTrigger: 150m, 200m, 4m, null, 212.50m, Options, 204m));
    }

    // ── pre-event ────────────────────────────────────────────────────────────

    [TestMethod]
    public void PreEventIsDueTwoTradingDaysAheadAndCaughtUpOneDayLate()
    {
        var thursday = new MarketEvent(Monday.AddDays(3), "SBP-MPS", "SBP monetary policy");
        Assert.IsFalse(PositionModes.PreEventDue(Monday, thursday, 2, Weekday), "3 trading days ahead");
        Assert.IsTrue(PositionModes.PreEventDue(Monday.AddDays(1), thursday, 2, Weekday), "Tuesday: 2 trading days ahead");
        Assert.IsTrue(PositionModes.PreEventDue(Monday.AddDays(2), thursday, 2, Weekday), "Wednesday: caught up");
        Assert.IsFalse(PositionModes.PreEventDue(Monday.AddDays(3), thursday, 2, Weekday), "never on the day itself");

        var nextMonday = new MarketEvent(Monday.AddDays(7), "BUDGET", "Budget");
        Assert.IsFalse(PositionModes.PreEventDue(Monday.AddDays(2), nextMonday, 2, Weekday), "Wednesday: Thu, Fri, Mon is 3");
        Assert.IsTrue(PositionModes.PreEventDue(Monday.AddDays(3), nextMonday, 2, Weekday), "Thursday: Fri and Mon — the weekend does not count");
    }

    [TestMethod]
    public void TheMacroCalendarIsReadFromASmallYamlList()
    {
        var problems = new List<string>();
        var events = PositionModes.ParseMacroEvents("""
            # SBP, budget and IMF dates
            events:
              - date: 2026-12-15   # Monday
                kind: sbp-mps
                title: "SBP monetary policy statement"
              - date: 2027-06-10
                kind: BUDGET
                title: Federal budget # comment
              - date: soon
                kind: IMF-REVIEW
            """, problems);
        Assert.AreEqual(2, events.Count);
        Assert.AreEqual(new MarketEvent(new DateOnly(2026, 12, 15), "SBP-MPS", "SBP monetary policy statement"), events[0]);
        Assert.AreEqual("Federal budget", events[1].Title);
        Assert.AreEqual(1, problems.Count, "the undated item is reported, not guessed");
    }

    [TestMethod]
    public void ResultsDatesComeFromHeldCompaniesBoardMeetings()
    {
        var meetings = new[]
        {
            new AhlAnnouncement { Symbol = "PPL", Details = "datetime=2026-12-03, 11:00 AM|location=Islamabad|agenda=Half Yearly" },
            new AhlAnnouncement { Symbol = "OGDC", Details = "datetime=2026-12-03, 11:00 AM|agenda=Annual" },
            new AhlAnnouncement { Symbol = "PPL", Details = "location=Karachi" },
        };
        var events = PositionModeWorker.ResultsEvents(meetings, ["ppl"]).ToList();
        Assert.AreEqual(1, events.Count, "only held companies, and only rows with a date");
        Assert.AreEqual(new MarketEvent(new DateOnly(2026, 12, 3), "RESULTS", "PPL results (Half Yearly)", "PPL"), events[0]);
    }

    [TestMethod]
    public void ThePreEventStopIsOnlyEverTighter()
    {
        Assert.AreEqual(96m, PositionModeWorker.TightenTo(100m, 2m, 90m, 2m));
        Assert.IsNull(PositionModeWorker.TightenTo(100m, 2m, 97m, 2m), "already tighter");
        Assert.IsNull(PositionModeWorker.TightenTo(100m, 2m, 90m, null), "no level configured: no number is proposed");
    }
}
