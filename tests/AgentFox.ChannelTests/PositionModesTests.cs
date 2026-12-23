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
        Assert.AreEqual((2m, 1.5m, 3m), (t.InitialStopAtrMultiple, t.BreakEvenAtR, t.TrailAtrMultiple), "owner 2026-12-01: 3 x ATR");
        Assert.AreEqual(3.5m, Options.InvestmentMode.TrailAtrMultiple, "owner 2026-12-01: 3.5 x ATR");
        Assert.IsTrue(Options.AutoRaiseStops, "owner 2026-12-01: stops move up by themselves");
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
    public void TheWeeklyCloseMustBeMoreThanTheBufferBelowTheAverage()
    {
        Assert.AreEqual(1m, Options.InvestmentMode.WeeklyAverageBufferPct, "owner 2026-12-14: 1%");
        var flat = Enumerable.Repeat(100m, 41).ToArray();
        // magma, 2026-12-14: HUBC closed 0.09% under its average and was proposed for sale.
        Assert.IsNull(PositionModes.WeeklyCloseBelowAverage("HUBC", Weeks([.. flat, 99.91m]), 40, 1m), "0.09% under is noise");
        Assert.IsNull(PositionModes.WeeklyCloseBelowAverage("HUBC", Weeks([.. flat, 99.5m]), 40, 1m), "inside the buffer");

        var broke = PositionModes.WeeklyCloseBelowAverage("HUBC", Weeks([.. flat, 98m]), 40, 1m);
        Assert.IsNotNull(broke, "2% under is past a 1% buffer");
        StringAssert.Contains(broke!.Reason, "is 2% below its 40-week average 99.95");   // the average includes the week itself

        var dippedThenBroke = PositionModes.WeeklyCloseBelowAverage("HUBC", Weeks([.. flat, 99.5m, 97m]), 40, 1m);
        Assert.IsNotNull(dippedThenBroke, "a week inside the buffer does not use up the first time");
        Assert.IsNull(PositionModes.WeeklyCloseBelowAverage("HUBC", Weeks([.. flat, 97m, 96m]), 40, 1m),
            "already past the buffer last week: proposed then");
    }

    [TestMethod]
    public void TheInvestmentStopIsFifteenPercentBelowTheHighestWeeklyCloseSinceOpening()
    {
        var weekly = Weeks(250m, 200m, 180m, 190m);
        Assert.AreEqual(212.50m, PositionModes.InvestmentCatastrophicLevel(weekly, null, 15m), "all weeks read when the opening is unknown");
        Assert.AreEqual(170m, PositionModes.InvestmentCatastrophicLevel(weekly, weekly[1].Date, 15m), "the 250 week was before the position");
        Assert.AreEqual(170m, PositionModes.InvestmentCatastrophicLevel(weekly, null, 15m, unopenedPeakCap: 200m),
            "no opening date: the high counts no higher than the cap");
        Assert.AreEqual(170m, PositionModes.InvestmentCatastrophicLevel(weekly, weekly[1].Date, 15m, unopenedPeakCap: 150m),
            "a known opening date ignores the cap");
        Assert.AreEqual(212.50m, PositionModes.InvestmentCatastrophicLevel(weekly, null, 15m, unopenedPeakCap: 300m),
            "a cap above the high changes nothing");
    }

    [TestMethod]
    public void AFreshBuyBelowAnOldHighIsNotAdvisedAStopJustUnderThePrice()
    {
        // HUBC, magma, 2026-11-30: 1 share bought at 210.90, last settled close 212.01, ATR 3.55, no plan and no opening
        // date, and a weekly close of about 244 months earlier. The old rule proposed 15% below 244 = 207.58, 1.6% under
        // the buy; the high now counts no higher than the higher of the buy rate and the close.
        var weekly = Weeks(244.21m, 230m, 215m, 212.01m);
        Assert.AreEqual(207.58m, PositionModes.InvestmentCatastrophicLevel(weekly, null, 15m), "the defect, uncapped");

        var level = PositionModes.InvestmentCatastrophicLevel(weekly, null, 15m, PositionModes.PeakCap(210.90m, 212.01m));
        Assert.AreEqual(180.21m, level);
        var a = PositionModes.AdviseStop(new PositionPlan { Symbol = "HUBC" }, null, 212.01m, 3.55m, null, level, Options, 210.90m);
        Assert.AreEqual(("catastrophic", 180.21m), (a!.Kind, a.Level));
        StringAssert.Contains(a.Reason, "purchase date is unknown");

        // Even the uncapped level would not be proposed now: under 2 ATR from the 210.90 buy, so the fallback stands in.
        var old = PositionModes.AdviseStop(new PositionPlan { Symbol = "HUBC" }, null, 212.01m, 3.55m, null, 207.58m, Options, 210.90m);
        Assert.AreEqual(("fallback-investment", 179.27m), (old!.Kind, old.Level));
    }

    [TestMethod]
    public void PeakCapIsTheHigherOfTheBuyRateAndTheClose()
    {
        Assert.AreEqual(212.01m, PositionModes.PeakCap(210.90m, 212.01m));
        Assert.AreEqual(250m, PositionModes.PeakCap(250m, 200m));
        Assert.AreEqual(200m, PositionModes.PeakCap(null, 200m));
        Assert.IsNull(PositionModes.PeakCap(null, 0m));
    }

    [TestMethod]
    public void AFirstStopWithinTwoAtrOfThePriceGivesWayToTheFallback()
    {
        var investment = new PositionPlan { Symbol = "AAA" };
        // 195 is 5 under the 200 close, 1.25 ATR: too close. The fallback: 15% below the close.
        var a = PositionModes.AdviseStop(investment, null, 200m, 4m, null, investmentLevel: 195m, Options);
        Assert.AreEqual(("fallback-investment", 170m), (a!.Kind, a.Level));

        // The distance is from the LOWER of the close and the buy rate: 192 is 8 under 200 but 4 under a 196 buy.
        Assert.AreEqual("catastrophic", PositionModes.AdviseStop(investment, null, 200m, 4m, null, 192m, Options)!.Kind);
        var fromBuy = PositionModes.AdviseStop(investment, null, 200m, 4m, null, 192m, Options, buyRate: 196m);
        Assert.AreEqual(("fallback-investment", 166.6m), (fromBuy!.Kind, fromBuy.Level));
        StringAssert.Contains(fromBuy.Reason, "your average buy rate 196");

        // A TRADE initial stop just inside the minimum also gives way (entry 101, 101 - 2 x 3 = 95 is 1.67 ATR under 100).
        var trade = new PositionPlan { Symbol = "AAA", Mode = "TRADE", EntryPrice = 101m };
        Assert.AreNotEqual("initial", PositionModes.AdviseStop(trade, null, 100m, 3m, null, null, Options)!.Kind);

        // No ATR: nothing measured to check against, so the mode's level stands. 0 switches the check off.
        Assert.AreEqual("catastrophic", PositionModes.AdviseStop(investment, null, 200m, null, null, 195m, Options)!.Kind);
        var off = new TradingAgentOptions { StopFallback = new StopFallbackOptions { MinAtrBelowPrice = 0m } };
        Assert.AreEqual("catastrophic", PositionModes.AdviseStop(investment, null, 200m, 4m, null, 195m, off)!.Kind);

        // A raise of an existing stop is never held back by it (the catastrophic level, with the INVESTMENT trail off).
        var noTrail = new TradingAgentOptions { InvestmentMode = new InvestmentModeOptions { TrailAtrMultiple = 0m } };
        Assert.AreEqual(195m, PositionModes.AdviseStop(investment, 150m, 200m, 4m, null, 195m, noTrail)!.Level);
    }

    [TestMethod]
    public void WithNoStopThePlansOwnInitialStopIsTheFirstStop()
    {
        // magma, 2026-12-23: CNERGY's plan said initial stop 10.41 (entry 11.43), and the page still offered the mode's 9.72,
        // 15% below the weekly high. Close 10.78, ATR 0.35: 10.41 is ~1 ATR under the price, which the closeness check would
        // refuse for a rule's level; it is the owner's own number, so it stands.
        var plan = new PositionPlan { Symbol = "CNERGY", EntryPrice = 11.43m, InitialStop = 10.41m };
        var a = PositionModes.AdviseStop(plan, null, 10.78m, 0.35m, null, investmentLevel: 9.72m, Options, buyRate: 11.43m);
        Assert.AreEqual(("plan-initial", 10.41m), (a!.Kind, a.Level));
        StringAssert.Contains(a.Reason, "your plan");

        // Either mode.
        Assert.AreEqual("plan-initial", PositionModes.AdviseStop(plan with { Mode = "TRADE" }, null, 10.78m, 0.35m, null, null, Options)!.Kind);

        // At or above the close it would sell at once: the mode's rule instead.
        Assert.AreEqual(9.72m, PositionModes.AdviseStop(plan with { InitialStop = 10.78m }, null, 10.78m, null, null, 9.72m, Options)!.Level);
        Assert.AreEqual(9.72m, PositionModes.AdviseStop(plan with { InitialStop = 11m }, null, 10.78m, null, null, 9.72m, Options)!.Level);

        // With a stop already set, the initial stop only defines R: never advised as a level to move to (no raise from 10.5).
        Assert.AreNotEqual("plan-initial", PositionModes.AdviseStop(plan, 10.30m, 10.78m, 0.35m, 11m, 9.72m, Options)?.Kind);
        Assert.IsNull(PositionModes.AdviseStop(plan with { InitialStop = 10.6m }, 10.5m, 10.78m, null, null, null, Options));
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
        // +1.5R = 109; highest 110 → break-even 100; trail 110 − 3 × 2 = 104 → the trail wins.
        var a = PositionModes.AdviseStop(plan, 94m, 108m, 2m, 110m, null, Options);
        Assert.AreEqual(("trail", 104m), (a!.Kind, a.Level));

        // A wide ATR: trail 110 − 3 × 6 = 92, break-even 100 wins.
        Assert.AreEqual(("break-even", 100m), (PositionModes.AdviseStop(plan, 94m, 108m, 6m, 110m, null, Options)!.Kind, 100m));

        Assert.IsNull(PositionModes.AdviseStop(plan, 106m, 108m, 2m, 110m, null, Options), "never below the current stop");
        Assert.IsNull(PositionModes.AdviseStop(plan, 94m, 108m, null, 110m, null, Options), "no ATR, no TRADE advice");
    }

    [TestMethod]
    public void AnInvestmentStopTrailsThreeAndAHalfAtrBelowTheHighestClose()
    {
        // Owner, 2026-12-01: an existing INVESTMENT stop trails 3.5 x ATR below the highest close (230 - 35 = 195), where it
        // used to follow the catastrophic level (170).
        var plan = new PositionPlan { Symbol = "PPL" };
        var a = PositionModes.AdviseStop(plan, 150m, 200m, 10m, 230m, investmentLevel: 170m, Options);
        Assert.AreEqual(("trail", 195m), (a!.Kind, a.Level));
        Assert.IsNull(PositionModes.AdviseStop(plan, 196m, 200m, 10m, 230m, 170m, Options), "never lower");
        Assert.IsNull(PositionModes.AdviseStop(plan, 150m, 200m, 8m, 230m, 170m, Options), "230 - 28 = 202 is above the close: nothing");

        // No ATR, or the trail switched off (0): the catastrophic level, as before.
        Assert.AreEqual(("catastrophic", 170m), (PositionModes.AdviseStop(plan, 150m, 200m, null, 230m, 170m, Options)!.Kind, 170m));
        var off = new TradingAgentOptions { InvestmentMode = new InvestmentModeOptions { TrailAtrMultiple = 0m } };
        Assert.AreEqual(("catastrophic", 170m), (PositionModes.AdviseStop(plan, 150m, 200m, 10m, 230m, 170m, off)!.Kind, 170m));

        // The first stop is still the catastrophic level, never the trail.
        Assert.AreEqual("catastrophic", PositionModes.AdviseStop(plan, null, 200m, 10m, 230m, 170m, Options)!.Kind);
    }

    [TestMethod]
    public void APlansOwnTrailMultipleReplacesTheModesInEitherMode()
    {
        var investment = new PositionPlan { Symbol = "PPL", TrailAtrMultiple = 2m };
        var a = PositionModes.AdviseStop(investment, 150m, 220m, 10m, 230m, 170m, Options);
        Assert.AreEqual(("trail", 210m), (a!.Kind, a.Level), "230 - 2 x 10");
        StringAssert.Contains(a.Reason, "this stock's plan");

        var trade = new PositionPlan { Symbol = "PPL", Mode = "TRADE", TrailAtrMultiple = 5m };
        Assert.AreEqual(180m, PositionModes.AdviseStop(trade, 150m, 200m, 10m, 230m, null, Options)!.Level, "230 - 5 x 10");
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
        // An INVESTMENT fallback is 15% below the lower of the buy rate and the close (2026-11-30), never an ATR distance.
        var a = PositionModes.AdviseStop(plan, currentTrigger: null, 200m, 4m, null, investmentLevel: 212.50m, Options, buyRate: 206m);
        Assert.AreEqual(("fallback-investment", 170m), (a!.Kind, a.Level));

        // A TRADE holding whose entry stop is above the price: the buy-rate level 206 - 2 x 4 = 198 is half an ATR under the
        // close, too close, so 15% below the close; exactly 1 ATR under is far enough: 204 - 2 x 4 = 196.
        var trade = new PositionPlan { Symbol = "AAA", Mode = "TRADE", EntryPrice = 230m };
        var t = PositionModes.AdviseStop(trade, currentTrigger: null, 200m, 4m, null, null, Options, buyRate: 206m);
        Assert.AreEqual(("fallback-close", 170m), (t!.Kind, t.Level));
        var edge = PositionModes.AdviseStop(trade, currentTrigger: null, 200m, 4m, null, null, Options, buyRate: 204m);
        Assert.AreEqual(("fallback-buy-rate", 196m), (edge!.Kind, edge.Level));

        // The INVESTMENT rule works (180 under the 200 close), so it wins over any fallback.
        Assert.AreEqual("catastrophic", PositionModes.AdviseStop(plan, null, 200m, 4m, null, 180m, Options, 204m)!.Kind);

        // With a stop already standing, advice only ever raises it: no fallback (the 3.5 x ATR trail, 186, is under it).
        Assert.IsNull(PositionModes.AdviseStop(plan, currentTrigger: 190m, 200m, 4m, null, 212.50m, Options, 204m));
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
