using System.Globalization;
using TradingAgent.Config;
using TradingAgent.Research;

namespace TradingAgent.Watchlist;

/// <summary>A stop level a rule would like, and why. Advice only: a person applies it through the stop-move endpoint.</summary>
/// <param name="Kind"><c>plan-initial</c> (the plan's own initial stop), <c>initial</c>, <c>break-even</c>, <c>trail</c>,
/// <c>catastrophic</c>, <c>pre-event</c>, or a <c>fallback-*</c> level.</param>
public sealed record StopAdvice(string Kind, string Symbol, decimal Level, string Reason);

/// <summary>A dated event that can move a held stock: a macro event (no symbol) or a company's results.</summary>
/// <param name="Kind"><c>SBP-MPS</c>, <c>BUDGET</c>, <c>IMF-REVIEW</c>, <c>RESULTS</c> or <c>OTHER</c>.</param>
public sealed record MarketEvent(DateOnly Date, string Kind, string Title, string? Symbol = null);

/// <summary>
/// TRADE and INVESTMENT positions (plan step 11; owner values 2026-11-28, trails 2026-12-01). Pure, for tests; it computes
/// levels and exits and places nothing. <see cref="PositionModeWorker"/> applies a stop level by itself when
/// <c>AutoRaiseStops</c> is on, and the exit rules propose or arm as <c>ExitRulesAction</c> says.
///
/// <list type="bullet">
/// <item><b>TRADE</b>: initial stop 2 × ATR, break-even at +1.5R, trail 3 × ATR below the highest settled close; time
/// stop, relative-strength exit and volume climax on.</item>
/// <item><b>INVESTMENT</b>: a first stop 15% below the highest weekly close, then a 3.5 × ATR trail below the highest
/// settled close; an exit proposal on a weekly close below the 40-week average, and thesis-break ALERTS only — no time
/// stop, no relative-strength exit.</item>
/// <item>A plan's own <see cref="PositionPlan.TrailAtrMultiple"/> replaces the mode's trail multiple, in either mode.</item>
/// </list>
///
/// <para>
/// <b>Which is which:</b> a plan's explicit mode wins; otherwise a position an agent strategy opened is TRADE (the
/// strategy writes that mark when its entry fills) and everything else — manual buys and existing holdings — is
/// INVESTMENT.
/// </para>
/// </summary>
public static class PositionModes
{
    public const string Trade = "TRADE";
    public const string Investment = "INVESTMENT";

    /// <summary>The mode a position is run under: the plan's own, else INVESTMENT (a strategy marks its own TRADE).</summary>
    public static string Effective(PositionPlan? plan) => plan?.Mode is { Length: > 0 } mode ? mode : Investment;

    /// <summary>
    /// The plan as the exit rules should read it under its mode: TRADE turns the relative-strength exit on and takes the
    /// mode's time stop when the plan sets none; INVESTMENT turns both off, whatever the plan says.
    /// </summary>
    public static PositionPlan Apply(PositionPlan plan, TradingAgentOptions options) =>
        Effective(plan) == Trade
            ? plan with
            {
                RelativeStrengthExit = plan.RelativeStrengthExit || options.TradeMode.RelativeStrengthExit,
                TimeStopWeeks = plan.TimeStopWeeks ?? options.TradeMode.TimeStopWeeks
            }
            : plan with { RelativeStrengthExit = false, TimeStopWeeks = null, TimeStopExits = false };

    // ── TRADE: volume climax ─────────────────────────────────────────────────

    /// <summary>
    /// Volume climax: the last settled session fell more than <c>dropPct</c> from the one before on more than
    /// <c>advMultiple</c> × its 20-session average volume (the 20 sessions BEFORE it). Proposes selling
    /// <c>exitPct</c> of the position. Unknown volumes (0) never fire.
    /// </summary>
    public static ExitCandidate? VolumeClimax(string symbol, IReadOnlyList<PsxEodClose> closes, TradeModeOptions trade)
    {
        if (!trade.VolumeClimax || closes.Count < 22) return null;
        var last = closes[^1];
        var previous = closes[^2];
        var window = closes.Skip(closes.Count - 21).Take(20).ToList();
        if (previous.Close <= 0 || last.Volume <= 0 || window.Any(c => c.Volume <= 0)) return null;

        var changePct = (last.Close / previous.Close - 1m) * 100m;
        var adv20 = (decimal)window.Average(c => c.Volume);
        if (changePct >= -trade.VolumeClimaxDropPct || last.Volume <= trade.VolumeClimaxAdvMultiple * adv20) return null;

        return new ExitCandidate("volume-climax", symbol,
            $"{symbol} fell {-changePct:0.#}% on {last.Date:yyyy-MM-dd} on {last.Volume:N0} shares, "
            + $"{last.Volume / adv20:0.#}× its 20-session average of {adv20:N0}: selling into a climax. "
            + $"Proposes selling {trade.VolumeClimaxExitPct:0.#}% of the position.", AtNextOpen: true);
    }

    // ── INVESTMENT: weekly closes ────────────────────────────────────────────

    /// <summary>
    /// The close of every COMPLETED week (Monday-based), oldest first. A week is complete once a later week has a close,
    /// or <paramref name="today"/> is past it, or its last close is a Friday on or before today.
    /// </summary>
    public static IReadOnlyList<PsxEodClose> WeeklyCloses(IReadOnlyList<PsxEodClose> daily, DateOnly today)
    {
        static DateOnly WeekStart(DateOnly d) => d.AddDays(-(((int)d.DayOfWeek + 6) % 7));
        var weeks = daily.OrderBy(c => c.Date).GroupBy(c => WeekStart(c.Date)).Select(g => (Start: g.Key, Last: g.Last())).ToList();
        var thisWeek = WeekStart(today);
        return weeks.Where((w, i) => i < weeks.Count - 1 || w.Start < thisWeek
                                      || (w.Last.Date.DayOfWeek == DayOfWeek.Friday && w.Last.Date <= today))
            .Select(w => w.Last).ToList();
    }

    /// <summary>
    /// The weekly-close rule: the last completed weekly close is below its <c>weeks</c>-week average and the week before
    /// was at or above its own — the first close below, so a stock that stays below is proposed once, not every week.
    /// Needs <c>weeks</c> + 1 completed weeks; fewer is unknown and never fires.
    ///
    /// <para>"Below" means more than <paramref name="bufferPct"/>% below (owner, 2026-12-14: magma's HUBC closed 210.97 against
    /// an average of 211.16, 0.09% under, and was proposed for sale on that). Both weeks are judged against the same
    /// buffered line, so a week that dipped under the average but not past the buffer does not use up the "first time":
    /// a close 0.5% under one week and 2% under the next proposes on the second.</para>
    /// </summary>
    public static ExitCandidate? WeeklyCloseBelowAverage(string symbol, IReadOnlyList<PsxEodClose> weekly, int weeks,
        decimal bufferPct = 0m)
    {
        if (weeks < 2 || weekly.Count < weeks + 1) return null;
        var factor = 1m - Math.Clamp(bufferPct, 0m, 50m) / 100m;
        decimal Line(int end) => weekly.Skip(end - weeks + 1).Take(weeks).Average(c => c.Close) * factor;
        var last = weekly.Count - 1;
        var line = Line(last);
        if (weekly[last].Close >= line || weekly[last - 1].Close < Line(last - 1)) return null;

        var average = line / factor;
        var under = (average - weekly[last].Close) / average * 100m;
        return new ExitCandidate("weekly-average", symbol,
            $"{symbol}'s weekly close {weekly[last].Close:0.##} (week of {weekly[last].Date:yyyy-MM-dd}) is {under:0.#}% below its "
            + $"{weeks}-week average {average:0.##} for the first time.", AtNextOpen: true);
    }

    /// <summary>
    /// The INVESTMENT catastrophic level: <c>pct</c>% below the highest completed weekly close since the position was
    /// opened. Null without a weekly close.
    ///
    /// <para>When the opening date is unknown, a high from BEFORE the purchase must not set the stop (owner, 2026-11-30):
    /// HUBC bought at 210.90 got 207.58, 15% below a weekly close of about 244 from months earlier, so a stop meant to sit
    /// 15% away sat 1.6% away. All the weeks read still count, but the high is taken no higher than
    /// <paramref name="unopenedPeakCap"/>: the higher of the average buy rate and the last close (<see cref="PeakCap"/>).
    /// A long-held winner then gets a lower (looser) level than its true high would give, the safe direction.</para>
    /// </summary>
    public static decimal? InvestmentCatastrophicLevel(IReadOnlyList<PsxEodClose> weekly, DateOnly? openedOn, decimal pct,
        decimal? unopenedPeakCap = null)
    {
        var since = openedOn is { } o ? weekly.Where(w => w.Date >= o.AddDays(-6)).ToList() : weekly.ToList();
        if (since.Count == 0 || pct is <= 0 or >= 100) return null;
        var peak = since.Max(w => w.Close);
        if (openedOn is null && unopenedPeakCap is { } cap && cap > 0 && cap < peak) peak = cap;
        return Math.Round(peak * (1m - pct / 100m), 2, MidpointRounding.AwayFromZero);
    }

    /// <summary>The cap for <see cref="InvestmentCatastrophicLevel"/> with no opening date: the higher of the buy rate and the last close.</summary>
    public static decimal? PeakCap(decimal? buyRate, decimal lastClose)
    {
        var cap = Math.Max(buyRate is > 0 ? buyRate.Value : 0m, lastClose);
        return cap > 0 ? cap : null;
    }

    // ── Stop advice, both modes ──────────────────────────────────────────────

    /// <summary>
    /// The stop a position's mode would like, UP-ONLY: null unless it is above the current stop (or there is none) and
    /// still below the last close. TRADE: with no stop, entry − 2 × ATR; with one, the higher of break-even (once the
    /// highest close reached +1.5R) and highest close − 3 × ATR. INVESTMENT: with no stop, the catastrophic level; with
    /// one, highest close − 3.5 × ATR (the catastrophic level when that multiple is 0, or when no ATR can be read). A plan's
    /// <see cref="PositionPlan.TrailAtrMultiple"/> replaces either multiple.
    ///
    /// <para>With NO stop, when the mode's rule gives nothing below the price, the fallback (<see cref="FallbackStop"/>,
    /// owner 2026-11-29) still proposes a level, so every unprotected holding gets one.</para>
    ///
    /// <para>With NO stop, a mode's level closer to the price than <c>StopFallback.MinAtrBelowPrice</c> x ATR is not
    /// proposed either (owner, 2026-11-30): an ordinary day's move would sell it, which reads as "already at the stop" the
    /// moment a purchase lands. The price is the lower of the last close and the buy rate. The fallback takes its place.
    /// Unknown ATR applies no such check (nothing measured to check against). A RAISE of an existing stop is not checked:
    /// bringing a stop close is a trail's job.</para>
    ///
    /// <para>With NO stop, the plan's own <see cref="PositionPlan.InitialStop"/> comes first, in either mode, when it is under
    /// the last close (owner, 2026-12-23: magma typed 10.41 as CNERGY's initial stop, saved, and was still offered the mode's
    /// 9.72). It is the owner's own number, so no rule overrides it and no closeness check applies; one at or above the
    /// close would sell at once, and the mode's rule is used instead. With a stop, the initial stop still only defines R.</para>
    /// </summary>
    /// <param name="buyRate">The broker's average buy rate for the holding, for the fallback; null when unknown.</param>
    public static StopAdvice? AdviseStop(PositionPlan plan, decimal? currentTrigger, decimal lastClose, decimal? atr14,
        decimal? highestClose, decimal? investmentLevel, TradingAgentOptions options, decimal? buyRate = null)
    {
        if (lastClose <= 0) return null;
        if (currentTrigger is null && plan.InitialStop is { } own && own > 0 && own < lastClose)
            return new StopAdvice("plan-initial", plan.Symbol, Math.Round(own, 2, MidpointRounding.AwayFromZero),
                $"the initial stop {own:0.##} in your plan for {plan.Symbol}");
        var advice = ModeStop(plan, currentTrigger, lastClose, atr14, highestClose, investmentLevel, options);
        if (currentTrigger is not null) return advice;
        if (advice is not null && TooClose(advice.Level, lastClose, atr14, buyRate, options.StopFallback)) advice = null;
        return advice ?? FallbackStop(plan.Symbol, lastClose, atr14, buyRate, options.StopFallback, Effective(plan));
    }

    /// <summary>A first stop within <c>MinAtrBelowPrice</c> x ATR of the lower of the last close and the buy rate.</summary>
    public static bool TooClose(decimal level, decimal lastClose, decimal? atr14, decimal? buyRate, StopFallbackOptions o)
    {
        if (atr14 is not { } atr || atr <= 0 || o.MinAtrBelowPrice <= 0) return false;
        var price = buyRate is > 0 && buyRate.Value < lastClose ? buyRate.Value : lastClose;
        return price - level < o.MinAtrBelowPrice * atr;
    }

    /// <summary>
    /// The fallback proposal for a stopless holding (owner, 2026-11-29): <c>k</c> × ATR below the average buy rate when
    /// that is at least <c>m</c> × ATR under the last close — closer, an ordinary day's move would trigger it — else
    /// <c>p</c>% below the last close, which is always under it. Null only without a close.
    ///
    /// <para>An INVESTMENT holding skips the ATR level, which is a trade's distance (owner, 2026-11-30): it gets <c>p</c>%
    /// below the LOWER of the buy rate and the last close, so the stop is the 15% the mode means.</para>
    /// </summary>
    public static StopAdvice? FallbackStop(string symbol, decimal lastClose, decimal? atr14, decimal? buyRate, StopFallbackOptions o,
        string mode = Trade)
    {
        if (lastClose <= 0) return null;
        if (mode == Investment)
        {
            if (o.BelowClosePct is <= 0 or >= 100) return null;
            var fromBuy = buyRate is > 0 && buyRate.Value < lastClose;
            var basis = fromBuy ? buyRate!.Value : lastClose;
            var invest = Math.Round(basis * (1m - o.BelowClosePct / 100m), 2, MidpointRounding.AwayFromZero);
            return invest > 0
                ? new StopAdvice("fallback-investment", symbol, invest,
                    $"{o.BelowClosePct:0.#}% below {(fromBuy ? $"your average buy rate {basis:0.##}" : $"the last close {basis:0.##}")}")
                : null;
        }
        if (atr14 is { } atr && atr > 0 && buyRate is { } buy && buy > 0)
        {
            var level = Math.Round(buy - o.BuyRateAtrMultiple * atr, 2, MidpointRounding.AwayFromZero);
            if (level > 0 && lastClose - level >= o.MinAtrBelowClose * atr)
                return new StopAdvice("fallback-buy-rate", symbol, level,
                    $"{o.BuyRateAtrMultiple:0.#} × ATR ({atr:0.##}) below your average buy rate {buy:0.##}");
        }
        if (o.BelowClosePct is <= 0 or >= 100) return null;
        var pct = Math.Round(lastClose * (1m - o.BelowClosePct / 100m), 2, MidpointRounding.AwayFromZero);
        return pct > 0 && pct < lastClose
            ? new StopAdvice("fallback-close", symbol, pct,
                $"{o.BelowClosePct:0.#}% below the last close {lastClose:0.##}"
                + (buyRate is > 0 && atr14 is > 0 ? $" ({o.BuyRateAtrMultiple:0.#} × ATR below your buy rate {buyRate:0.##} would sit too close to, or above, the price)" : ""))
            : null;
    }

    private static StopAdvice? ModeStop(PositionPlan plan, decimal? currentTrigger, decimal lastClose, decimal? atr14,
        decimal? highestClose, decimal? investmentLevel, TradingAgentOptions options)
    {
        var symbol = plan.Symbol;
        StopAdvice? best = null;
        void Consider(string kind, decimal level, string reason)
        {
            level = Math.Round(level, 2, MidpointRounding.AwayFromZero);
            if (level <= 0 || level >= lastClose) return;
            if (currentTrigger is { } t && level <= t) return;
            if (best is null || level > best.Level) best = new StopAdvice(kind, symbol, level, reason);
        }

        var high = Math.Max(highestClose ?? lastClose, lastClose);
        void Trail(decimal multiple, decimal atrValue) =>
            Consider("trail", high - multiple * atrValue,
                $"{multiple:0.##} × ATR ({atrValue:0.##}) below {symbol}'s highest close {high:0.##}"
                + (plan.TrailAtrMultiple is > 0 ? " (this stock's plan)" : ""));

        if (Effective(plan) == Investment)
        {
            // An existing stop trails (owner, 2026-12-01); the first stop, an unreadable ATR, or a trail switched off (0)
            // keep the catastrophic level.
            var investmentTrail = plan.TrailAtrMultiple is > 0 ? plan.TrailAtrMultiple.Value : options.InvestmentMode.TrailAtrMultiple;
            if (currentTrigger is not null && investmentTrail > 0 && atr14 is { } ia && ia > 0)
            {
                Trail(investmentTrail, ia);
                return best;
            }
            if (investmentLevel is { } level)
                Consider("catastrophic", level, $"{options.InvestmentMode.CatastrophicBelowHighestWeeklyClosePct:0.#}% below "
                    + (plan.OpenedOn is { } o
                        ? $"{symbol}'s highest weekly close since {o:yyyy-MM-dd}"
                        : $"{symbol}'s highest weekly close, counted no higher than your buy rate or the last close (the purchase date is unknown)"));
            return best;
        }

        var trade = options.TradeMode;
        if (atr14 is not { } atr || atr <= 0) return null;
        if (currentTrigger is null)
        {
            var basis = plan.EntryPrice ?? lastClose;
            Consider("initial", basis - trade.InitialStopAtrMultiple * atr,
                $"no stop protects {symbol}: {trade.InitialStopAtrMultiple:0.#} × ATR ({atr:0.##}) below "
                + (plan.EntryPrice is null ? $"the last close {lastClose:0.##}" : $"the entry {basis:0.##}"));
            return best;
        }

        if (plan is { EntryPrice: { } entry, InitialStop: { } initial } && initial < entry
            && high >= entry + trade.BreakEvenAtR * (entry - initial))
            Consider("break-even", entry, $"{symbol}'s highest close {high:0.##} reached +{trade.BreakEvenAtR:0.#}R; the stop moves to the entry");
        Trail(plan.TrailAtrMultiple is > 0 ? plan.TrailAtrMultiple.Value : trade.TrailAtrMultiple, atr);
        return best;
    }

    // ── Pre-event ────────────────────────────────────────────────────────────

    /// <summary>Trading days strictly after <paramref name="today"/> up to and including <paramref name="date"/>.</summary>
    public static int TradingDaysUntil(DateOnly today, DateOnly date, Func<DateOnly, bool> isTradingDay)
    {
        var n = 0;
        for (var d = today.AddDays(1); d <= date && n < 60; d = d.AddDays(1))
            if (isTradingDay(d)) n++;
        return date <= today ? 0 : n;
    }

    /// <summary>
    /// Due: the event is 1 to <c>daysBefore</c> trading days ahead (the owner's "2 trading days before", caught up a day
    /// late if the agent was down; never on the day itself, when the move has already happened).
    /// </summary>
    public static bool PreEventDue(DateOnly today, MarketEvent e, int daysBefore, Func<DateOnly, bool> isTradingDay) =>
        TradingDaysUntil(today, e.Date, isTradingDay) is var n && n >= 1 && n <= daysBefore;

    /// <summary>
    /// Reads <c>macro-events.yaml</c>: a list under <c>events:</c>, each item with <c>date</c> (yyyy-MM-dd), <c>kind</c>
    /// and <c>title</c>. A deliberately small subset of YAML (no library); an item without a valid date is skipped and
    /// reported in <paramref name="problems"/>.
    /// </summary>
    public static IReadOnlyList<MarketEvent> ParseMacroEvents(string text, List<string>? problems = null)
    {
        var events = new List<MarketEvent>();
        Dictionary<string, string>? item = null;
        void Flush()
        {
            if (item is null) return;
            var date = item.GetValueOrDefault("date");
            if (DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d))
                events.Add(new MarketEvent(d, (item.GetValueOrDefault("kind") ?? "OTHER").ToUpperInvariant(),
                    item.GetValueOrDefault("title") ?? item.GetValueOrDefault("kind") ?? "Macro event"));
            else problems?.Add($"An event without a valid date (yyyy-MM-dd) was skipped: '{date}'.");
            item = null;
        }

        foreach (var raw in text.Replace("\r\n", "\n").Split('\n'))
        {
            var line = StripComment(raw).TrimEnd();
            if (line.Trim().Length == 0 || line.Trim() == "events:") continue;
            var trimmed = line.TrimStart();
            if (trimmed.StartsWith("- ", StringComparison.Ordinal) || trimmed == "-")
            {
                Flush();
                item = new(StringComparer.OrdinalIgnoreCase);
                trimmed = trimmed.Length > 1 ? trimmed[2..] : "";
                if (trimmed.Length == 0) continue;
            }
            if (item is null) continue;
            var colon = trimmed.IndexOf(':');
            if (colon <= 0) continue;
            item[trimmed[..colon].Trim()] = trimmed[(colon + 1)..].Trim().Trim('"', '\'');
        }
        Flush();
        return events.OrderBy(e => e.Date).ToList();
    }

    private static string StripComment(string line)
    {
        var quote = '\0';
        for (var i = 0; i < line.Length; i++)
        {
            var c = line[i];
            if (quote != '\0') { if (c == quote) quote = '\0'; continue; }
            if (c is '"' or '\'') quote = c;
            else if (c == '#' && (i == 0 || char.IsWhiteSpace(line[i - 1]))) return line[..i];
        }
        return line;
    }
}
