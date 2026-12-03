using System.Globalization;
using System.Text.Json;
using AgentFox.Plugins.Interfaces;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using TradingAgent.AhlAnalytics;
using TradingAgent.Analysis;
using TradingAgent.Config;
using TradingAgent.Market;
using TradingAgent.Persistence;
using TradingAgent.Reconciliation;
using TradingAgent.Research;
using TradingAgent.Trading;

namespace TradingAgent.Watchlist;

/// <summary>
/// The TRADE / INVESTMENT advice of plan step 11, once per settled session while the market is shut:
///
/// <list type="bullet">
/// <item><b>Stop raises</b> (<see cref="PositionModes.AdviseStop"/>): the level the position's mode would like, up-only.
/// With <c>AutoRaiseStops</c> on (the default, owner 2026-12-01) every stop a person set is RAISED to it by itself
/// (<see cref="StopAutoRaise"/>), written to the decision log and told in one message per pass. One still being replaced
/// by an earlier raise is retried on later passes of the day, silently, until that replacement finishes. A strategy's stop, or
/// every stop with the setting off, is only advised: logged and alerted, applied by a person with the stop-move endpoint.</item>
/// <item><b>Pre-event</b>: <see cref="PreEventOptions.TradingDaysBefore"/> trading days before an SBP MPS, a budget, an
/// IMF review (from <c>macro-events.yaml</c>) or a held company's results (board meetings from the analytics feed).
/// TRADE: a trade PROPOSAL to sell <see cref="PreEventOptions.TradeTrimPct"/>% and the stop tightening in words.
/// INVESTMENT: an alert only.</item>
/// </list>
///
/// <para>
/// Never places or cancels an order. The one thing it changes by itself is a stop's LEVEL, upward, through the same
/// supersede path a person's move takes (owner, 2026-12-01, reversing step 11's proposal-only rule of 2026-11-28 for stop
/// levels). Everything else is a proposal a person approves, an alert, or a decision-log row. With <c>ExitRulesAction</c>
/// Off no proposal is written; alerts and decision-log rows still are.
/// </para>
/// </summary>
public sealed class PositionModeWorker(IServiceProvider services, ILogger<PositionModeWorker> logger) : BackgroundService
{
    internal const string StopRule = "position-mode-stop";
    internal const string PreEventRule = "pre-event";

    private readonly Dictionary<string, decimal> _lastAdvised = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _done = [];
    private DateOnly? _advisedFor;
    /// <summary>The PKT day whose earlier advice and pre-event alerts were read back from the decision log.</summary>
    private DateOnly? _restoredFor;
    /// <summary>Stocks whose raise waited on an earlier one still being replaced; retried each pass of the same day.</summary>
    private HashSet<string> _waiting = new(StringComparer.OrdinalIgnoreCase);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try { await Task.Delay(TimeSpan.FromMinutes(3), stoppingToken); }
        catch (OperationCanceledException) { return; }
        while (!stoppingToken.IsCancellationRequested)
        {
            try { await RunOnceAsync(stoppingToken); }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
            catch (Exception ex) { logger.LogWarning(ex, "[PositionModes] Pass failed; trying again later."); }
            try { await Task.Delay(TimeSpan.FromMinutes(15), stoppingToken); }
            catch (OperationCanceledException) { return; }
        }
    }

    /// <summary>One pass: nothing while the market is open or the account read is unhealthy. Internal for tests.</summary>
    internal async Task<(IReadOnlyList<StopAdvice> Advice, IReadOnlyList<string> PreEvent)> RunOnceAsync(CancellationToken ct)
    {
        var calendar = services.GetRequiredService<IMarketCalendar>();
        var status = calendar.GetStatus();
        if (status.IsOpen || !ProtectionFeatures.IsOn(services.GetService<ProtectionFeatures>())) return ([], []);
        var snapshot = services.GetRequiredService<TradingReconciliationState>().Current;
        if (!snapshot.Supported || !snapshot.Healthy) return ([], []);
        var held = snapshot.Positions.Where(p => p.Quantity > 0)
            .ToDictionary(p => p.Symbol, p => (int)Math.Floor(p.Quantity), StringComparer.OrdinalIgnoreCase);
        if (held.Count == 0) return ([], []);

        var options = services.GetRequiredService<IOptions<TradingAgentOptions>>().Value;
        var today = DateOnly.FromDateTime(status.PktNow);
        using var scope = services.CreateScope();
        var repository = scope.ServiceProvider.GetRequiredService<ITradingRepository>();
        var saved = repository is IPositionPlanStore store
            ? (await store.GetPositionPlansAsync(ct)).ToDictionary(p => p.Symbol, StringComparer.OrdinalIgnoreCase)
            : new Dictionary<string, PositionPlan>(StringComparer.OrdinalIgnoreCase);
        var open = await repository.GetProtectiveStopsAsync(openOnly: true, ct);
        var stops = open.Where(s => s.State == "active").ToList();
        var autoRaise = AutoRaise(options);
        var raisable = autoRaise ? StopAutoRaise.Raisable(open) : [];
        var raisedLines = new List<string>();
        await RestoreAsync(repository, today, ct);

        var readings = new Dictionary<string, Reading>(StringComparer.OrdinalIgnoreCase);
        async Task<Reading> ReadAsync(string symbol)
        {
            if (readings.TryGetValue(symbol, out var known)) return known;
            return readings[symbol] = await ReadSettledAsync(services, symbol, logger, ct);
        }

        var advice = new List<StopAdvice>();
        IReadOnlyDictionary<string, decimal>? prices = null;   // the newest prices, read once and only when advice is due
        IReadOnlyDictionary<string, decimal>? buyRates = null; // the broker's average buy rates, read once per pass
        var settledDay = today;
        // Every holding once per settled day; after that only the stocks whose raise waited on an earlier one.
        var symbols = _advisedFor != settledDay ? held.Keys.ToList() : _waiting.Where(held.ContainsKey).ToList();
        if (symbols.Count == 0) _waiting.Clear();
        else
        {
            var waiting = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var symbol in symbols)
            {
                var plan = saved.GetValueOrDefault(symbol) ?? new PositionPlan { Symbol = symbol };
                var reading = await ReadAsync(symbol);
                if (reading.Closes.Count == 0) continue;
                var trigger = stops.Where(s => s.Symbol.Equals(symbol, StringComparison.OrdinalIgnoreCase))
                    .Select(s => (decimal?)s.StopTrigger).Max();
                // A holding with no stop is the coverage watch's (ProtectionCoverageWatch): it proposes the first stop,
                // in the session, the moment a fill leaves shares uncovered. Advising it here too would say it twice.
                if (trigger is null) continue;
                var last = reading.Closes[^1].Close;
                // The trail's high counts no higher than the buy rate or the last close, whichever is higher (owner,
                // 2026-12-03): a peak from before the shares were bought is not one this position rode. Stops ratchet up
                // every evening, so a peak reached while they were held was already trailed from on the day it closed.
                // Measured 2026-12-02, magma: LUCK, opened Sep 8 and added to near 420, trailed from the Sep peak 451.11
                // and was raised to 14 paisa under the price. An unread buy rate caps at the last close (the lower level).
                buyRates ??= services.GetService<ProtectionCoverageWatch>() is { } watch
                    ? await watch.CachedBuyRatesAsync(ct)
                    : new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase);
                decimal? buy = buyRates.TryGetValue(symbol, out var rate) ? rate : null;
                var highest = StopAutoRaise.TrailHigh(plan.OpenedOn is { } opened
                    ? reading.Closes.Where(c => c.Date >= opened).Select(c => (decimal?)c.Close).Max()
                    : plan.HighestClose, buy, last);
                var weekly = PositionModes.WeeklyCloses(reading.Closes, today);
                var investmentLevel = PositionModes.InvestmentCatastrophicLevel(
                    weekly, plan.OpenedOn, options.InvestmentMode.CatastrophicBelowHighestWeeklyClosePct, PositionModes.PeakCap(buy, last));

                if (PositionModes.AdviseStop(plan, trigger, last, reading.Atr, highest, investmentLevel, options) is not { } a) continue;

                // Too close to the price to raise (owner, 2026-12-03: the same 2 × ATR room a first stop must leave): the
                // stop is not moved, and the owner is told instead, once per level. Measured 2026-12-03, magma: LUCK's
                // trail 417.44 sat 0.14 under the price, was raised, and the first dip asked to sell it.
                prices ??= await ProtectionCoverageWatch.PricesAsync(services, held.Keys, ct);
                decimal? now = prices.TryGetValue(symbol, out var newest) ? newest : null;
                if (StopAutoRaise.TooCloseToRaise(a.Level, last, now, reading.Atr, options.StopFallback.MinAtrBelowPrice) is { } room)
                {
                    if (_lastAdvised.TryGetValue(symbol, out var told) && told == a.Level) continue;
                    _lastAdvised[symbol] = a.Level;
                    var price = now is { } n && n < last ? n : last;
                    var why = a.Level >= price
                        ? $"the price {price:0.##} is already under it"
                        : $"it is within {options.StopFallback.MinAtrBelowPrice:0.#} × ATR ({room:0.##}) of the price {price:0.##}";
                    logger.LogWarning("[PositionModes] {Symbol}: trailing level {Level} not applied ({Why}); the stop stays at {Stop}.",
                        symbol, a.Level, why, trigger);
                    await RecordAsync(repository, StopRule, symbol, $"Stop at {trigger:0.##}", $"Trailing level {a.Level:0.##} not applied",
                        $"{PositionModes.Effective(plan)}: {a.Reason}; {why}, so the stop was not moved.", ct, AdviceSubject(symbol, a.Level));
                    await NotifyAsync($"🛡️ **Close to its trailing level — {symbol}** ({PositionModes.Effective(plan)})\n"
                        + $"• Its trailing level is {a.Level:0.##} ({a.Reason}), and {why}.\n"
                        + $"• The stop stays at {trigger:0.##}: raised that close, an ordinary day's move would sell it.\n"
                        + "_Nothing was changed. Sell it yourself if you want out, or leave the stop where it is._");
                    continue;
                }

                // Applied by itself (owner, 2026-12-01) to the stops a person set; a strategy's stop is left to its plan
                // and still only advised below.
                var mine = raisable.Where(s => s.Symbol.Equals(symbol, StringComparison.OrdinalIgnoreCase) && s.StopTrigger < a.Level).ToList();
                if (mine.Count > 0)
                {
                    var limit = PositionPlans.LimitFor(a.Level, saved.GetValueOrDefault(symbol), options.StopLimitOffsetPct);
                    var from = mine.Max(s => s.StopTrigger);
                    var done = 0;
                    foreach (var head in mine)
                    {
                        try
                        {
                            await repository.SaveProtectiveStopAsync(
                                StopAutoRaise.Raised(head, a.Level, limit, a.Reason, saved.GetValueOrDefault(symbol)), ct);
                            done++;
                        }
                        catch (Exception ex) when (ex is ProtectiveStopLoweringRefusedException or ProtectiveStopSupersedeConflictException)
                        {
                            // Another raise got there first (a person, or a strategy); this one waits for the next pass.
                            logger.LogWarning("[PositionModes] {Symbol}: stop {StopId} not raised to {Level}: {Why}", symbol, head.StopId, a.Level, ex.Message);
                        }
                    }
                    if (done > 0)
                    {
                        _lastAdvised[symbol] = a.Level;
                        advice.Add(a);
                        logger.LogWarning("[PositionModes] {Symbol}: raised {Count} stop(s) {From} -> {To} ({Why}).", symbol, done, from, a.Level, a.Reason);
                        await RecordAsync(repository, StopRule, symbol, $"Stop at {from:0.##}", $"Raised to {a.Level:0.##}",
                            $"{PositionModes.Effective(plan)}: {a.Reason}. Raised automatically.", ct, AdviceSubject(symbol, a.Level));
                        raisedLines.Add($"• {symbol}: {from:0.##} → {a.Level:0.##} — {a.Reason}");
                        continue;
                    }
                }

                // A stop a person set that is still being replaced by an earlier raise is raised on a later pass, once
                // that link finishes; telling it as "advice only, nothing was changed" was wrong (magma, 2026-12-02).
                if (autoRaise && (mine.Count > 0 || StopAutoRaise.WaitingOnReplacement(open, symbol, a.Level)))
                {
                    if (!_waiting.Contains(symbol))
                        logger.LogWarning("[PositionModes] {Symbol}: raise to {Level} waits for the stop's previous replacement to finish; tried again next pass.",
                            symbol, a.Level);
                    waiting.Add(symbol);
                    continue;
                }

                if (_lastAdvised.TryGetValue(symbol, out var before) && before == a.Level) continue;   // said already
                _lastAdvised[symbol] = a.Level;
                advice.Add(a);
                await RecordAsync(repository, StopRule, symbol, trigger is { } t ? $"Stop at {t:0.##}" : "No stop",
                    trigger is not null ? $"Raise it to {a.Level:0.##}" : $"Place a stop at {a.Level:0.##}",
                    $"{PositionModes.Effective(plan)}: {a.Reason}.", ct, AdviceSubject(symbol, a.Level));
                await NotifyAsync($"🛡️ **Stop advice — {symbol}** ({PositionModes.Effective(plan)})\n"
                    + $"• {(trigger is { } tt ? $"Raise the stop from {tt:0.##} to {a.Level:0.##}" : $"Place a stop at {a.Level:0.##}")}: {a.Reason}.\n"
                    + "_Advice only: nothing was changed. Apply it from the stop, or leave the stop where it is._");
            }
            _advisedFor = settledDay;
            _waiting = waiting;
            // The stop worker retires the replaced rows (with the market shut, those that never reached the broker),
            // which is what lets a waiting raise through on the next pass.
            if (raisedLines.Count > 0 || waiting.Count > 0)
                services.GetService<ProtectiveStopWorker>()?.TriggerSoon();
            if (raisedLines.Count > 0)
            {
                var atStop = ProtectiveStopActionSetting.Of(services.GetService<ProtectiveStopActionSetting>()) switch
                {
                    ProtectiveStopAction.Ask => "you are asked to approve the sale",
                    ProtectiveStopAction.Alert => "you are told; nothing is sold",
                    _ => "the broker sells"
                };
                await NotifyAsync($"🛡️ **Stops raised** ({raisedLines.Count})\n{string.Join("\n", raisedLines)}\n"
                    + $"_Raised after the close, never lowered. At a stop {atStop}._");
            }
        }

        var preEvent = await PreEventAsync(repository, calendar, options, held, saved, stops, ReadAsync, today, ct);
        return (advice, preEvent);
    }

    internal sealed record Reading(IReadOnlyList<PsxEodClose> Closes, decimal? Atr);

    /// <summary>A stock's settled closes (up to 260 sessions) and settled ATR14; unknown parts are empty or null, never zero.</summary>
    internal static async Task<Reading> ReadSettledAsync(IServiceProvider services, string symbol, ILogger logger, CancellationToken ct)
    {
        var closes = services.GetService<PsxDataClient>() is { } psx ? await psx.GetEodClosesAsync(symbol, 260, ct) : [];
        decimal? atr = null;
        if (services.GetService<CandleAnalysisService>() is { } analysis)
        {
            try
            {
                var read = await analysis.AnalyzeAsync(symbol, PsxCandle.DailyIntervalMinutes, includeLive: false, ct: ct);
                atr = read.Snapshot.Atr14 is > 0m ? read.Snapshot.Atr14 : null;
            }
            catch (Exception ex) when (ex is not OperationCanceledException) { logger.LogDebug(ex, "[PositionModes] No ATR for {Symbol}.", symbol); }
        }
        return new Reading(closes, atr);
    }

    private async Task<IReadOnlyList<string>> PreEventAsync(ITradingRepository repository, IMarketCalendar calendar,
        TradingAgentOptions options, Dictionary<string, int> held, Dictionary<string, PositionPlan> saved,
        List<ProtectiveStop> stops, Func<string, Task<Reading>> readAsync, DateOnly today, CancellationToken ct)
    {
        var pre = options.PreEvent;
        if (pre.TradingDaysBefore <= 0) return [];

        var events = new List<MarketEvent>(ReadMacroEvents(pre.MacroEventsPath));
        if (pre.IncludeResults && services.GetService<AhlAnalyticsClient>() is { } ahl)
        {
            try { events.AddRange(ResultsEvents(await ahl.GetBoardMeetingsAsync(ct), held.Keys)); }
            catch (Exception ex) when (ex is not OperationCanceledException) { logger.LogDebug(ex, "[PositionModes] No board meetings read."); }
        }

        var proposeAllowed = ExitRulesAction(options) != ExitRuleAction.Off;
        var handled = new List<string>();
        foreach (var e in events.Where(e => PositionModes.PreEventDue(today, e, pre.TradingDaysBefore, calendar.IsTradingDay)))
        {
            foreach (var symbol in e.Symbol is { } only ? held.Keys.Where(k => k.Equals(only, StringComparison.OrdinalIgnoreCase)) : held.Keys)
            {
                var key = $"{PreEventRule}:{symbol}:{e.Kind}:{e.Date:yyyyMMdd}";
                if (!_done.Add(key)) continue;
                handled.Add(key);
                var plan = saved.GetValueOrDefault(symbol) ?? new PositionPlan { Symbol = symbol };
                var mode = PositionModes.Effective(plan);
                var what = $"{e.Title} on {e.Date:ddd d MMM}";

                if (mode == PositionModes.Investment)
                {
                    await RecordAsync(repository, PreEventRule, symbol, "hold", "alert", $"INVESTMENT: {what}.", ct, key);
                    await NotifyAsync($"📅 **{e.Title} ahead — {symbol}**\n• {what}. An INVESTMENT position: nothing is proposed."
                        + (string.IsNullOrWhiteSpace(plan.Thesis) ? "" : $"\n• Your thesis: {plan.Thesis}"));
                    continue;
                }

                var reading = await readAsync(symbol);
                var last = reading.Closes.Count > 0 ? reading.Closes[^1].Close : (decimal?)null;
                var trim = Math.Max(1, (int)Math.Floor(held[symbol] * pre.TradeTrimPct / 100m));
                var trigger = stops.Where(s => s.Symbol.Equals(symbol, StringComparison.OrdinalIgnoreCase)).Select(s => (decimal?)s.StopTrigger).Max();
                var tighten = TightenTo(last, reading.Atr, trigger, pre.TradeTightenStopAtrMultiple);
                var tightenText = tighten is { } level ? $"tighten the stop to {level:0.##}"
                    : pre.TradeTightenStopAtrMultiple is null ? "tighten the stop (no level is configured: PreEvent.TradeTightenStopAtrMultiple)"
                    : "the stop is already at least as tight as the configured level";

                string proposal = "not proposed (exit rules are Off)";
                if (proposeAllowed && last is > 0)
                {
                    var limit = Math.Round(last.Value * (1m - options.StopLimitOffsetPct / 100m), 2, MidpointRounding.AwayFromZero);
                    var json = JsonSerializer.Serialize(new
                    {
                        orders = new[] { new { action = "SELL", symbol, quantity = trim, price = limit, order_type = "LIMIT" } },
                        source_message = key,
                        rationale = $"pre-event: {what}; trim {pre.TradeTrimPct:0.#}% and {tightenText}."
                    });
                    var policy = services.GetService<TradingPolicyProvider>()?.Current().Version ?? "";
                    proposal = await repository.CreateProposalAsync(key, json, policy, ct);
                    var created = DateTime.UtcNow;
                    ProtectionRequests.Tell(services, new ProtectionRequest(ProtectionRequest.ExitSale, symbol, trim, limit, created,
                        created.AddHours(Math.Max(1, options.Proposals.TtlHours)), proposal, PreEventRule, $"{what}; trim {pre.TradeTrimPct:0.#}%"), logger);
                }
                await RecordAsync(repository, PreEventRule, symbol, "hold", $"trim {trim} · {tightenText}", $"TRADE: {what}; proposal {proposal}.", ct, key);
                await NotifyAsync($"📅 **{e.Title} ahead — {symbol}**\n• {what}.\n• Proposed: SELL {trim:N0} ({pre.TradeTrimPct:0.#}%), and {tightenText}.\n"
                    + "_Nothing is sold until you approve the proposal._");
            }
        }
        return handled;
    }

    /// <summary>The pre-event stop: last close − k × ATR, up-only against the current stop. Null without k, ATR or a close.</summary>
    internal static decimal? TightenTo(decimal? lastClose, decimal? atr, decimal? currentTrigger, decimal? k)
    {
        if (k is not { } multiple || multiple <= 0 || atr is not { } a || a <= 0 || lastClose is not { } last || last <= 0) return null;
        var level = Math.Round(last - multiple * a, 2, MidpointRounding.AwayFromZero);
        return level > 0 && level < last && (currentTrigger is not { } t || level > t) ? level : null;
    }

    /// <summary>Results dates of held companies from the analytics feed's upcoming board meetings. Unparseable rows are skipped.</summary>
    internal static IEnumerable<MarketEvent> ResultsEvents(IEnumerable<AhlAnnouncement> meetings, IEnumerable<string> held)
    {
        var symbols = new HashSet<string>(held, StringComparer.OrdinalIgnoreCase);
        foreach (var m in meetings)
        {
            if (m.Symbol is not { Length: > 0 } symbol || !symbols.Contains(symbol)) continue;
            var details = AhlAnnouncementDetails.Parse(m.Details);
            var raw = details.GetValueOrDefault("datetime") ?? m.Date;
            if (raw is null || raw.Length < 10
                || !DateOnly.TryParseExact(raw[..10], "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
                continue;
            var agenda = details.GetValueOrDefault("agenda");
            yield return new MarketEvent(date, "RESULTS",
                $"{symbol} results{(string.IsNullOrWhiteSpace(agenda) ? "" : $" ({agenda})")}", symbol.ToUpperInvariant());
        }
    }

    private IReadOnlyList<MarketEvent> ReadMacroEvents(string configured)
    {
        try
        {
            var root = services.GetService<IConfiguration>()?.GetSection("Workspaces").Get<string[]>()
                ?.FirstOrDefault(w => !string.IsNullOrWhiteSpace(w));
            var path = Path.IsPathRooted(configured) ? configured
                : Path.Combine(string.IsNullOrWhiteSpace(root) ? AppContext.BaseDirectory : Path.GetFullPath(root), configured);
            if (!File.Exists(path)) return [];
            var problems = new List<string>();
            var events = PositionModes.ParseMacroEvents(File.ReadAllText(path), problems);
            foreach (var p in problems) logger.LogWarning("[PositionModes] {Path}: {Problem}", path, p);
            return events;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "[PositionModes] The macro calendar could not be read; no macro events this pass.");
            return [];
        }
    }

    /// <summary>Whether stops are raised by themselves: the Settings value <c>autoRaiseStops</c> first, then the option.</summary>
    private bool AutoRaise(TradingAgentOptions options)
    {
        var runtime = services.GetService<AgentFox.Plugins.PluginConfigManager>()?.GetConfig("trading-agent");
        return runtime is not null && runtime.TryGetValue("autoRaiseStops", out var raw)
               && bool.TryParse(raw?.ToString(), out var chosen)
            ? chosen
            : options.AutoRaiseStops;
    }

    private ExitRuleAction ExitRulesAction(TradingAgentOptions options)
    {
        var runtime = services.GetService<AgentFox.Plugins.PluginConfigManager>()?.GetConfig("trading-agent");
        return runtime is not null && runtime.TryGetValue("exitRulesAction", out var raw)
               && Enum.TryParse<ExitRuleAction>(raw?.ToString(), ignoreCase: true, out var chosen)
            ? chosen
            : options.ExitRulesAction;
    }

    /// <summary>The subject a stop-advice row carries: the symbol and the level advised, so a restart knows it was said.</summary>
    internal static string AdviceSubject(string symbol, decimal level) =>
        $"{symbol.ToUpperInvariant()}:{level.ToString(CultureInfo.InvariantCulture)}";

    /// <summary>
    /// What was already said, read back from the decision log (owner, 2026-11-29: a restart re-sent every alert, because
    /// this lived in memory): the last stop level advised per stock, and every pre-event key handled. Once per PKT day; a
    /// failed read is tried again on the next pass.
    /// </summary>
    private async Task RestoreAsync(ITradingRepository repository, DateOnly today, CancellationToken ct)
    {
        if (_restoredFor == today || repository is not IRuleShadowLog log) return;
        try
        {
            var since = DateTime.UtcNow.AddDays(-30);
            foreach (var row in (await log.GetRuleShadowDecisionsAsync(since, StopRule, ct)).OrderBy(r => r.RecordedUtc))
            {
                var cut = row.SubjectId?.LastIndexOf(':') ?? -1;
                if (cut > 0 && decimal.TryParse(row.SubjectId![(cut + 1)..], NumberStyles.Number, CultureInfo.InvariantCulture, out var level))
                    _lastAdvised[row.SubjectId[..cut]] = level;
            }
            foreach (var row in await log.GetRuleShadowDecisionsAsync(since, PreEventRule, ct))
                if (row.SubjectId is { Length: > 0 } key) _done.Add(key);
            _restoredFor = today;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "[PositionModes] Earlier advice could not be read back; trying again next pass.");
        }
    }

    private async Task RecordAsync(ITradingRepository repository, string rule, string symbol, string current, string proposed,
        string detail, CancellationToken ct, string? subject = null)
    {
        if (repository is not IRuleShadowLog log) return;
        try { await log.RecordRuleShadowDecisionAsync(new RuleShadowDecision(DateTime.UtcNow, rule, symbol, subject, current, proposed, detail), ct); }
        catch (Exception ex) when (ex is not OperationCanceledException) { logger.LogWarning(ex, "[PositionModes] Decision-log row not written."); }
    }

    private async Task NotifyAsync(string message)
    {
        if (services.GetService<IUserNotifier>() is not { } notifier) return;
        try { await notifier.NotifyAsync(message, TradingTopics.ExitRule); }
        catch (Exception ex) { logger.LogWarning(ex, "[PositionModes] Could not deliver the alert."); }
    }
}
