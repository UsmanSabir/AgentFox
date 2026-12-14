using System.Globalization;
using System.Text.Json;
using AgentFox.Plugins;
using AgentFox.Plugins.Interfaces;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using TradingAgent.Config;
using TradingAgent.Market;
using TradingAgent.Persistence;
using TradingAgent.Reconciliation;
using TradingAgent.Research;

namespace TradingAgent.Watchlist;

/// <summary>
/// Runs the exit rules of plan step 10 for every HELD symbol that has a position plan opting in.
///
/// <list type="bullet">
/// <item>After a session settles: closing-price stop, time stop, relative strength — on the settled close.</item>
/// <item>Inside a session: the gap rule, once per symbol per session, on its first price.</item>
/// </list>
///
/// <para>
/// <b>Proposal-only by default</b> (<see cref="TradingAgentOptions.ExitRulesAction"/>, owner 2026-11-28): a rule that fires
/// writes a trade proposal and alerts; the sale happens when a person approves it. Opted in to Act, it arms a scheduled
/// SELL instead, which in ApprovalRequired still waits at the gate. Every output is keyed by rule, symbol and date, so a
/// restart or a second pass never proposes or arms the same exit twice.
/// </para>
/// </summary>
public sealed class ExitRuleWorker : BackgroundService
{
    private readonly IServiceScopeFactory _scopes;
    private readonly IMarketCalendar _calendar;
    private readonly TradingReconciliationState _reconciliation;
    private readonly PsxDataClient _psx;
    private readonly CompositeLiveQuoteSource _quotes;
    private readonly PluginConfigManager _configs;
    private readonly TradingPolicyProvider _policy;
    private readonly IOptions<TradingAgentOptions> _options;
    private readonly ILogger<ExitRuleWorker> _logger;
    private readonly IUserNotifier? _notifier;
    private readonly ProtectionFeatures? _features;
    private readonly HashSet<string> _done = [];
    private readonly IProtectionRequestObserver[] _requestObservers;

    /// <summary>The decision-log rule every exit outcome is written under (the Decision log's "Exit rule").</summary>
    internal const string LogRule = TradingTopics.ExitRule;
    /// <summary>Outcomes already proposed, armed or alerted, by key; read back from the decision log after a restart.</summary>
    private readonly HashSet<string> _reported = [];
    private DateOnly? _restoredFor;

    public ExitRuleWorker(IServiceScopeFactory scopes, IMarketCalendar calendar, TradingReconciliationState reconciliation,
        PsxDataClient psx, CompositeLiveQuoteSource quotes, PluginConfigManager configs, TradingPolicyProvider policy,
        IOptions<TradingAgentOptions> options, ILogger<ExitRuleWorker> logger, IUserNotifier? notifier = null,
        ProtectionFeatures? features = null, IEnumerable<IProtectionRequestObserver>? requestObservers = null)
    {
        _features = features;
        _requestObservers = requestObservers?.ToArray() ?? [];
        _scopes = scopes; _calendar = calendar; _reconciliation = reconciliation; _psx = psx; _quotes = quotes;
        _configs = configs; _policy = policy; _options = options; _logger = logger; _notifier = notifier;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try { await RunOnceAsync(stoppingToken); }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception ex) { _logger.LogWarning(ex, "[ExitRules] Pass failed; trying again next minute."); }
            try { await Task.Delay(TimeSpan.FromSeconds(60), stoppingToken); }
            catch (OperationCanceledException) { break; }
        }
    }

    /// <summary>The configured action, Settings first.</summary>
    internal ExitRuleAction Action()
    {
        var runtime = _configs.GetConfig("trading-agent");
        return runtime.TryGetValue("exitRulesAction", out var raw)
               && Enum.TryParse<ExitRuleAction>(raw?.ToString(), ignoreCase: true, out var chosen)
            ? chosen
            : _options.Value.ExitRulesAction;
    }

    /// <summary>One pass. Internal for tests; returns the exits it proposed or armed.</summary>
    internal async Task<IReadOnlyList<ExitCandidate>> RunOnceAsync(CancellationToken ct = default)
    {
        var action = Action();
        if (action == ExitRuleAction.Off || !ProtectionFeatures.IsOn(_features)) return [];

        var snapshot = _reconciliation.Current;
        if (!snapshot.Supported || !snapshot.Healthy) return [];
        var held = snapshot.Positions.Where(p => p.Quantity > 0)
            .ToDictionary(p => p.Symbol, p => (int)Math.Floor(p.Quantity), StringComparer.OrdinalIgnoreCase);
        if (held.Count == 0) return [];

        using var scope = _scopes.CreateScope();
        var repository = scope.ServiceProvider.GetRequiredService<ITradingRepository>();
        if (repository is not IPositionPlanStore store) return [];

        // Every holding is evaluated (plan step 11): one without a plan is INVESTMENT, the owner's default for manual buys
        // and existing holdings. Each plan is read under its mode (PositionModes.Apply).
        var options = _options.Value;
        var saved = (await store.GetPositionPlansAsync(ct)).ToDictionary(p => p.Symbol, StringComparer.OrdinalIgnoreCase);
        var plans = held.Keys
            .Select(symbol => PositionModes.Apply(saved.GetValueOrDefault(symbol) ?? new PositionPlan { Symbol = symbol }, options))
            .ToList();

        var status = _calendar.GetStatus();
        var today = DateOnly.FromDateTime(status.PktNow);
        await RestoreAsync(repository, today, ct);
        var fired = new List<(ExitCandidate Candidate, decimal Reference, string Key, decimal Fraction)>();

        if (status.IsOpen)
        {
            var stops = await repository.GetProtectiveStopsAsync(openOnly: true, ct);
            var live = (await _quotes.GetQuotesAsync(ct)).Quotes;
            foreach (var plan in plans.Where(p => p.GapExit))
            {
                var key = $"gap:{plan.Symbol}:{today:yyyyMMdd}";
                if (_done.Contains(key)) continue;
                if (!live.TryGetValue(plan.Symbol, out var q) || q.Current is not > 0) continue;
                _done.Add(key);   // the session's first price decides; later prices do not re-open the question
                var trigger = stops.Where(s => s.State == "active" && s.Symbol.Equals(plan.Symbol, StringComparison.OrdinalIgnoreCase))
                    .Select(s => (decimal?)s.StopTrigger).Max();
                if (trigger is { } t && ExitRules.Gap(plan, t, q.Current!.Value) is { } gap)
                {
                    if (PositionModes.Effective(plan) == PositionModes.Investment) await ThesisAlertAsync(repository, plan, gap, key, ct);
                    else fired.Add((gap, q.Current.Value, key, 1m));
                }
            }
        }
        else
        {
            var index = plans.Any(p => p.RelativeStrengthExit) ? await _psx.GetEodClosesAsync("KSE100", 45, ct) : [];
            foreach (var plan in plans)
            {
                var closes = await _psx.GetEodClosesAsync(plan.Symbol, 260, ct);
                if (closes.Count == 0) continue;
                var settled = closes[^1];
                var key = $"{plan.Symbol}:{settled.Date:yyyyMMdd}";
                if (!_done.Add(key)) continue;
                var investment = PositionModes.Effective(plan) == PositionModes.Investment;

                if (ExitRules.ClosingPrice(plan, settled) is { } closing)
                {
                    if (investment) await ThesisAlertAsync(repository, plan, closing, key, ct);
                    else fired.Add((closing, settled.Close, "closing:" + key, 1m));
                }
                if (ExitRules.RelativeStrength(plan, closes, index) is { } rs) fired.Add((rs, settled.Close, "rs:" + key, 1m));
                if (ExitRules.TimeStop(plan, settled.Date, closes) is { } time)
                {
                    if (time.Exit) fired.Add((time.Candidate, settled.Close, "time:" + key, 1m));
                    else if (!_reported.Contains("time-flag:" + key))
                    {
                        await NotifyAsync($"⏳ **Time stop — {plan.Symbol}**\n• {time.Candidate.Reason}\n"
                            + "_Flag only: nothing is proposed. Set the time stop to exit in the position plan to have one proposed._");
                        await ReportedAsync(repository, "time-flag:" + key, plan.Symbol, "Hold", "Time stop flagged", time.Candidate.Reason, ct);
                    }
                }

                if (investment)
                {
                    var weekly = PositionModes.WeeklyCloses(closes, today);
                    if (weekly.Count > 0
                        && PositionModes.WeeklyCloseBelowAverage(plan.Symbol, weekly, options.InvestmentMode.WeeklyAverageWeeks,
                            options.InvestmentMode.WeeklyAverageBufferPct) is { } week
                        && _done.Add($"weekly:{plan.Symbol}:{weekly[^1].Date:yyyyMMdd}"))
                        fired.Add((week, settled.Close, $"weekly:{plan.Symbol}:{weekly[^1].Date:yyyyMMdd}", 1m));
                }
                else if (PositionModes.VolumeClimax(plan.Symbol, closes, options.TradeMode) is { } climax)
                {
                    fired.Add((climax, settled.Close, "climax:" + key, options.TradeMode.VolumeClimaxExitPct / 100m));
                }
            }
        }

        foreach (var (candidate, reference, key, fraction) in fired)
        {
            var all = held[candidate.Symbol];
            var quantity = fraction >= 1m ? all : Math.Max(1, (int)Math.Floor(all * fraction));
            var plan = plans.First(p => p.Symbol.Equals(candidate.Symbol, StringComparison.OrdinalIgnoreCase));
            await ApplyAsync(repository, candidate, Math.Min(all, quantity), reference, key, action,
                saved.ContainsKey(candidate.Symbol), PositionModes.Effective(plan), ct);
        }
        return fired.Select(f => f.Candidate).ToList();
    }

    /// <summary>INVESTMENT: a rule firing is a reason to re-read the thesis, not a sale (owner: thesis-break alerts only).</summary>
    private async Task ThesisAlertAsync(ITradingRepository repository, PositionPlan plan, ExitCandidate exit, string key, CancellationToken ct)
    {
        var reported = $"thesis:{exit.Rule}:{key}";
        if (_reported.Contains(reported)) return;
        _logger.LogInformation("[ExitRules] Thesis check for {Symbol} ({Rule}): {Why}", plan.Symbol, exit.Rule, exit.Reason);
        await NotifyAsync($"🧭 **Thesis check — {plan.Symbol}**\n• {exit.Reason}\n"
            + (string.IsNullOrWhiteSpace(plan.Thesis) ? "" : $"• Your thesis: {plan.Thesis}\n")
            + "_An INVESTMENT position: nothing is proposed. Re-read the thesis; sell by hand if it no longer holds._");
        await ReportedAsync(repository, reported, plan.Symbol, "Hold (investment)", "Re-read the thesis", exit.Reason, ct);
    }

    /// <summary>
    /// What was already proposed, armed or alerted, read back from the decision log (owner, 2026-11-29: a restart re-sent
    /// the alerts, because this lived in memory). Keys carry the settled date, so three weeks back covers every one a pass
    /// can produce. Once per PKT day; a failed read is tried again on the next pass.
    /// </summary>
    private async Task RestoreAsync(ITradingRepository repository, DateOnly today, CancellationToken ct)
    {
        if (_restoredFor == today || repository is not IRuleShadowLog log) return;
        try
        {
            foreach (var row in await log.GetRuleShadowDecisionsAsync(DateTime.UtcNow.AddDays(-21), LogRule, ct))
                if (row.SubjectId is { Length: > 0 } key) _reported.Add(key);
            _restoredFor = today;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "[ExitRules] Earlier exits could not be read back; trying again next pass.");
        }
    }

    /// <summary>Marks an outcome said, and writes its decision-log row with the key as the subject.</summary>
    private async Task ReportedAsync(ITradingRepository repository, string key, string symbol, string current, string suggested,
        string detail, CancellationToken ct)
    {
        _reported.Add(key);
        if (repository is not IRuleShadowLog log) return;
        try { await log.RecordRuleShadowDecisionAsync(new RuleShadowDecision(DateTime.UtcNow, LogRule, symbol, key, current, suggested, detail), ct); }
        catch (Exception ex) when (ex is not OperationCanceledException) { _logger.LogWarning(ex, "[ExitRules] Decision-log row not written."); }
    }

    /// <param name="planSaved">Whether the holding has a saved position plan; false means its mode's default rules fired
    /// (owner, 2026-12-14: "an exit rule in your position plan" read as something the person had set up).</param>
    private async Task ApplyAsync(ITradingRepository repository, ExitCandidate exit, int quantity, decimal reference,
        string key, ExitRuleAction action, bool planSaved, string mode, CancellationToken ct)
    {
        if (_reported.Contains(key)) return;
        var limit = Math.Round(reference * (1m - _options.Value.StopLimitOffsetPct / 100m), 2, MidpointRounding.AwayFromZero);
        if (action == ExitRuleAction.Propose)
        {
            var json = JsonSerializer.Serialize(new
            {
                orders = new[] { new { action = "SELL", symbol = exit.Symbol, quantity, price = limit, order_type = "LIMIT" } },
                source_message = $"exit-rule:{key}",
                rationale = $"{exit.Rule}: {exit.Reason}",
                plan_saved = planSaved,
                position_mode = mode
            });
            var id = await repository.CreateProposalAsync($"exit-rule:{key}", json, _policy.Current().Version, ct);
            var created = DateTime.UtcNow;
            ProtectionRequests.Tell(_requestObservers, new ProtectionRequest(ProtectionRequest.ExitSale, exit.Symbol, quantity,
                limit, created, created.AddHours(Math.Max(1, _options.Value.Proposals.TtlHours)), id, exit.Rule, exit.Reason), _logger);
            _logger.LogWarning("[ExitRules] Proposed selling {Qty} {Symbol} ({Rule}) as {Proposal}: {Why}",
                quantity, exit.Symbol, exit.Rule, id, exit.Reason);
            await NotifyAsync($"📤 **Exit proposed — {exit.Symbol}**\n• {exit.Reason}\n"
                + $"• SELL {quantity:N0} at {limit:0.##}{(exit.AtNextOpen ? " at the next open" : "")}\n"
                + "_Nothing is sold until you approve the proposal._");
            await ReportedAsync(repository, key, exit.Symbol, "Hold", $"Proposed: SELL {quantity:N0} at {limit:0.##}", $"{exit.Rule}: {exit.Reason}", ct);
            return;
        }

        var armedId = $"exit-{key.Replace(':', '-')}";
        if ((await repository.GetArmedOrdersAsync(armedOnly: false, ct)).Any(o => o.ArmedId == armedId)) { _reported.Add(key); return; }
        await repository.SaveArmedOrderAsync(new ArmedOrder
        {
            ArmedId = armedId,
            Symbol = exit.Symbol,
            TriggerKind = ArmedTriggerKind.Scheduled,
            // Scheduled for now: the monitor holds it while the market is closed and fires it at the open.
            ActiveFromUtc = DateTime.UtcNow,
            Action = "SELL",
            Quantity = quantity,
            OrderType = "LIMIT",
            Price = limit,
            Note = $"Exit rule {exit.Rule}: {exit.Reason}"
        }, ct);
        _logger.LogWarning("[ExitRules] Armed SELL {Qty} {Symbol} at {Limit} ({Rule}): {Why}",
            quantity, exit.Symbol, limit, exit.Rule, exit.Reason);
        await NotifyAsync($"📤 **Exit armed — {exit.Symbol}**\n• {exit.Reason}\n• SELL {quantity:N0} at {limit:0.##}");
        await ReportedAsync(repository, key, exit.Symbol, "Hold", $"Armed: SELL {quantity:N0} at {limit:0.##}", $"{exit.Rule}: {exit.Reason}", ct);
    }

    private async Task NotifyAsync(string message)
    {
        if (_notifier is null) return;
        try { await _notifier.NotifyAsync(message, TradingTopics.ExitRule); }
        catch (Exception ex) { _logger.LogWarning(ex, "[ExitRules] Could not deliver the alert."); }
    }
}
