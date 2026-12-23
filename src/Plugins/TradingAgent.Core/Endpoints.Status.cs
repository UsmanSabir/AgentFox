using AgentFox.Plugins.Interfaces;
using AgentFox.Plugins.Research;
using AgentFox.Plugins;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using System.Globalization;
using System.Text.Json;
using TradingAgent.AhlAnalytics;
using TradingAgent.Analysis;
using TradingAgent.Broker;
using TradingAgent.Models;
using TradingAgent.Config;
using TradingAgent.Feed;
using TradingAgent.Manager;
using TradingAgent.Market;
using TradingAgent.Observability;
using TradingAgent.Persistence;
using TradingAgent.Research;
using TradingAgent.Risk;
using TradingAgent.Reconciliation;
using TradingAgent.Safety;
using TradingAgent.Tools;
using TradingAgent.Trading;
using TradingAgent.Watchlist;

namespace TradingAgent;

/// <summary>
/// <c>/trading</c> endpoints for policy posture, account, and the kill switch.
///
/// <para>
/// One area of the management API. These were a single 1,855-line MapEndpoints method; the
/// split is by area so a route change is reviewable and so an edition adding endpoints does
/// not collide with core edits. Registration order across areas does not matter — endpoint
/// routing matches on template precedence, not on the order routes were mapped.
/// </para>
///
/// <para>Routes here:</para>
/// <list type="bullet">
///   <item><description><c>/account</c></description></item>
///   <item><description><c>/kill-switch</c></description></item>
///   <item><description><c>/order-intents</c></description></item>
///   <item><description><c>/reconciliation/run</c></description></item>
///   <item><description><c>/status</c></description></item>
/// </list>
/// </summary>
public sealed partial class TradingCoreEndpoints
{
    private static void MapStatusEndpoints(RouteGroupBuilder trading)
    {
        trading.MapGet("/status", async (
            ITradingRepository repository,
            TradingPolicyProvider policyProvider,
            IMarketCalendar calendar,
            TradingReconciliationState reconciliation,
            IOptions<TradingAgentOptions> options,
            CancellationToken ct) =>
        {
            var ledger = await repository.GetStatusAsync(ct);
            var policy = policyProvider.Current();
            var market = calendar.GetStatus();
            var brokerState = reconciliation.Current;
            var configured = options.Value;
            var reconciliationFresh = DateTime.UtcNow - brokerState.CheckedUtc
                <= TimeSpan.FromSeconds(Math.Max(10, configured.ReconciliationMaxAgeSeconds));
            var liveMode = policy.ExecutionMode.Equals("ApprovalRequired", StringComparison.OrdinalIgnoreCase)
                || policy.ExecutionMode.Equals("BoundedAuto", StringComparison.OrdinalIgnoreCase);
            return Results.Ok(new
            {
                policy,
                ledger,
                market,
                reconciliation = brokerState,
                killSwitch = policy.KillSwitch,
                tradingStop = policy.TradingStop.ToWire(),
                entriesBlocked = policy.EntriesBlocked,
                reconciliationFresh,
                liveExecutionReady = liveMode
                    && policy.AutoExecute
                    && !policy.KillSwitch
                    && brokerState.Supported
                    && brokerState.Healthy
                    && reconciliationFresh,
                checkedUtc = DateTime.UtcNow
            });
        });

        trading.MapGet("/account", async (
            IBrokerAccountReader accountReader,
            CancellationToken ct) =>
            Results.Ok(await accountReader.ReadAccountAsync(ct)))
            .RequireAuthorization("TradingTrader");

        // Explicitly user-initiated: unlike the passive timer, this may request immediate session
        // establishment, but it still obeys the SAME global login cooldown/backoff as background
        // recovery. It can never create one login per click during a portal outage.
        trading.MapPost("/reconciliation/run", async (
            IActiveSessionEstablisher establisher,
            BrokerReconciliationWorker worker,
            CancellationToken ct) =>
        {
            var sessionEstablished = await establisher.EstablishSessionAsync(ct);
            var snapshot = await worker.RunNowAsync(ct);
            return Results.Ok(new { sessionEstablished, reconciliation = snapshot });
        }).RequireAuthorization("TradingTrader");

        // Move a protective stop (plan step 10; owner Q7): a raise needs nothing more; a LOWER needs `confirmLower` and is
        // recorded with who confirmed it — the only way a stop moves down besides an automated corporate action.
        // The repository's guard enforces both; this endpoint only supplies the authority a person gave.
        trading.MapPost("/protective-stops/{stopId}/move", async (
            string stopId, MoveStopRequest body, ITradingRepository repository, HttpContext http, CancellationToken ct) =>
        {
            var current = (await repository.GetProtectiveStopsAsync(openOnly: true, ct))
                .FirstOrDefault(s => s.StopId == stopId && s.State == "active");
            if (current is null)
                return Results.NotFound(new { error = "not_found", message = "No active protective stop has that id." });
            if (body.Trigger is not > 0 || body.Limit is not > 0 || body.Limit > body.Trigger)
                return Results.BadRequest(new { error = "invalid_levels", message = "The limit must be positive and at or below the trigger." });

            var lowering = body.Trigger < current.StopTrigger;
            if (lowering && body.ConfirmLower != true)
                return Results.BadRequest(new
                {
                    error = "confirm_lower",
                    message = $"{body.Trigger} is below the current {current.StopTrigger} stop. Lowering a stop needs an explicit confirmation."
                });

            var who = http.User.Identity?.Name ?? "owner";
            var successor = current with
            {
                StopId = Guid.NewGuid().ToString("N"),
                StopTrigger = body.Trigger.Value,
                StopLimit = body.Limit.Value,
                DesiredQuantity = body.DesiredQuantity is > 0 ? body.DesiredQuantity.Value : current.DesiredQuantity,
                SupersedesStopId = current.StopId,
                PlacedQuantity = 0, LastPlacedSessionDate = null, LastOrderNo = null, LocalBackstopArmedId = null,
                CreatedUtc = DateTime.UtcNow,
                Note = body.Reason ?? current.Note,
                LoweringAuthorizedBy = lowering ? $"{who}, confirmed{(body.Reason is { Length: > 0 } r ? $": {r}" : "")}" : null
            };
            try { await repository.SaveProtectiveStopAsync(successor, ct); }
            catch (Exception ex) when (ex is ProtectiveStopLoweringRefusedException or ProtectiveStopSupersedeConflictException)
            {
                return Results.Conflict(new { error = "refused", message = ex.Message });
            }
            var settled = await SettleMoveAsync(http.RequestServices.GetService<ProtectiveStopWorker>());
            var replacedOpen = settled
                && (await repository.GetProtectiveStopsAsync(openOnly: true, ct)).Any(s => s.StopId == current.StopId);
            return Results.Ok(new
            {
                stopId = successor.StopId, replaces = current.StopId, lowered = lowering,
                // False while the old stop is still open: its broker order is being cancelled, or the pass has not finished.
                replacedClosed = settled && !replacedOpen
            });
        }).RequireAuthorization("TradingRiskManager");

        // "Sell at market if missed" on an existing stop (gap review GAP 1, owner 2026-11-30). The row only: the order at the
        // broker is a stop-limit until it strands and is not touched, so nothing is cancelled or replaced. Recorded in the
        // decision log with who and why. Risk-manager, as a move is: it decides at what price a held position may be sold.
        trading.MapPost("/protective-stops/{stopId}/market-if-missed", async (
            string stopId, MarketIfMissedRequest body, ITradingRepository repository, HttpContext http, CancellationToken ct) =>
        {
            if (body.Enabled is not { } enabled)
                return Results.BadRequest(new { error = "invalid", message = "Say whether to turn it on or off." });
            var stop = (await repository.GetProtectiveStopsAsync(openOnly: true, ct))
                .FirstOrDefault(s => s.StopId == stopId && s.State == "active");
            if (stop is null || !await repository.SetProtectiveStopMarketIfMissedAsync(stopId, enabled, ct))
                return Results.NotFound(new { error = "not_found", message = "No active protective stop has that id." });

            var who = http.User.Identity?.Name ?? "owner";
            var reason = string.IsNullOrWhiteSpace(body.Reason) ? null : body.Reason.Trim()[..Math.Min(200, body.Reason.Trim().Length)];
            if (repository is IRuleShadowLog log)
            {
                try
                {
                    await log.RecordRuleShadowDecisionAsync(new RuleShadowDecision(DateTime.UtcNow, "operator.stop-option", stop.Symbol,
                        stopId, stop.SellAtMarketIfMissed ? "Market if missed: on" : "Market if missed: off",
                        enabled ? "Market if missed: on" : "Market if missed: off",
                        $"Changed by {who}{(reason is null ? "" : $": {reason}")}. Stop {stop.StopTrigger} / {stop.StopLimit}."), ct);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    http.RequestServices.GetService<ILogger<TradingCoreEndpoints>>()?.LogWarning(ex, "[ProtectiveStops] The change was made but not logged.");
                }
            }
            http.RequestServices.GetService<ILogger<TradingCoreEndpoints>>()?.LogWarning(
                "[ProtectiveStops] {StopId} ({Symbol}): sell at market if missed turned {State} by {Who}. {Reason}",
                stopId, stop.Symbol, enabled ? "ON" : "OFF", who, reason);
            var worker = http.RequestServices.GetService<ProtectiveStopWorker>();
            var marketOrders = worker?.MarketOrdersAllowed;
            return Results.Ok(new
            {
                stopId, symbol = stop.Symbol, sellAtMarketIfMissed = enabled, marketOrdersAllowed = marketOrders,
                message = !enabled ? "Off: if this stop triggers and does not fill, its order stays resting and you are told."
                    : marketOrders == false
                        ? "On, but market orders are off in the broker settings, so a missed stop still cannot be sold at market."
                        : "On: if this stop triggers and does not fill within the grace, it is sold at market, at any price."
            });
        }).RequireAuthorization("TradingRiskManager");

        // A stop kept off the book (owner, 2026-11-29; ExternalCancels): after its order was cancelled outside Stockji, or
        // to free the shares for a sale by hand. action: "wait" (off for `minutes`, default ExternalCancelHoldMinutes,
        // then put back over what is still held), "off-today" (not put back this session), "release" (put back now).
        // Keeping a stop off leaves the shares unprotected, hence the risk-manager authorisation, as for a move.
        trading.MapPost("/protective-stops/{stopId}/hold", async (
            string stopId, StopHoldRequest body, ITradingRepository repository, HttpContext http, CancellationToken ct) =>
        {
            var stop = (await repository.GetProtectiveStopsAsync(openOnly: true, ct))
                .FirstOrDefault(s => s.StopId == stopId && s.State == "active");
            if (stop is null)
                return Results.NotFound(new { error = "not_found", message = "No active protective stop has that id." });
            if (http.RequestServices.GetService<ProtectiveStopWorker>() is not { } worker)
                return Results.Problem("The protective-stop worker is not running.", statusCode: 503);

            var kind = (body.Action ?? "").Trim().ToLowerInvariant() switch
            {
                "wait" => ExternalCancelHold.Wait,
                "off-today" => ExternalCancelHold.OffToday,
                "release" => null,
                _ => "invalid"
            };
            if (kind == "invalid")
                return Results.BadRequest(new { error = "invalid_action", message = "action is wait, off-today or release." });

            var who = http.User.Identity?.Name ?? "owner";
            var hold = await worker.SetExternalHoldAsync(stop, kind,
                $"{who}: {body.Action}{(body.Reason is { Length: > 0 } r ? $" ({r})" : "")}", ct, body.Minutes);
            return Results.Ok(new
            {
                stopId, symbol = stop.Symbol, held = hold is not null, kind = hold?.Kind,
                untilUtc = hold is { Kind: ExternalCancelHold.Wait } ? hold.UntilUtc : (DateTime?)null
            });
        }).RequireAuthorization("TradingRiskManager");

        // Whether this account shows the protection UI and gets its alerts (ProtectionFeatures; off by default). The UI
        // reads it once per page; an older agent without this route is read as off.
        // stopAction is the EFFECTIVE value (Place whenever the features are off), so the page never shows a choice that
        // is not in force; stopActionSetting is the Settings key the page writes.
        trading.MapGet("/protection/features", (ProtectionFeatures features, ProtectiveStopActionSetting stopAction, HttpContext http) =>
            Results.Ok(new
            {
                enabled = features.Enabled, setting = ProtectionFeatures.SettingKey,
                stopAction = stopAction.Current.ToString(), stopActionSetting = ProtectiveStopActionSetting.SettingKey,
                autoProtect = StopAutoProtect.IsOn(http.RequestServices), autoProtectSetting = StopAutoProtect.SettingKey
            }));

        // "Protect: All / None" (owner, 2026-12-02), the Protection page's header. All turns auto-protect on, brings back every
        // stock a removed stop had left out of it, and runs a pass now, so every holding gets its stop at once. None turns it
        // off and removes every stop (confirm: true is required, since it leaves every holding unprotected); a stop being
        // replaced is left to the stop worker, which retires it once its successor is gone.
        trading.MapPost("/protection/auto-protect", async (AutoProtectRequest body, HttpContext http, PluginConfigManager configs,
            ITradingRepository repository, IMarketCalendar calendar, IBrokerOrderCanceller canceller,
            ILogger<TradingCoreEndpoints> logger, CancellationToken ct) =>
        {
            var mode = (body.Mode ?? "").Trim().ToLowerInvariant();
            if (mode is not ("all" or "none"))
                return Results.BadRequest(new { error = "invalid_mode", message = "mode is all or none." });
            var who = http.User.Identity?.Name ?? "owner";
            var watch = http.RequestServices.GetService<ProtectionCoverageWatch>();

            if (mode == "all")
            {
                await configs.MergeConfigAsync("trading-agent", new Dictionary<string, object?> { [StopAutoProtect.SettingKey] = true });
                var restored = new List<string>();
                if (repository is IPositionPlanStore store)
                    foreach (var plan in (await store.GetPositionPlansAsync(ct)).Where(p => p.AutoProtect == false))
                        if (await store.TrySavePositionPlanAsync(plan with { AutoProtect = null, UpdatedBy = who }, plan.Version, ct) is not null)
                            restored.Add(plan.Symbol);
                watch?.ForgetDeclines();
                var pass = watch is null ? null : await watch.RunPassAsync(ct);
                logger.LogWarning("[Protection] Protect: All by {Who}. Auto-protect on; {Restored} stock(s) back in it; {Done} stop(s) set or resized now.",
                    who, restored.Count, pass?.AutoProtected.Count ?? 0);
                return Results.Ok(new
                {
                    autoProtect = true, restored, changes = pass?.AutoProtected ?? [],
                    message = pass is null ? "Auto-protect is on."
                        : pass.AutoProtected.Count > 0 ? $"Auto-protect is on. {pass.AutoProtected.Count} stop(s) set or resized now."
                        : "Auto-protect is on. Every holding it can protect already has its stop."
                });
            }

            var stops = (await repository.GetProtectiveStopsAsync(openOnly: true, ct))
                .Where(s => s.State is "active" or "pending_fill").ToList();
            if (body.Confirm != true)
                return Results.BadRequest(new
                {
                    error = "confirm",
                    count = stops.Count,
                    message = $"This removes {stops.Count} stop(s) and turns auto-protect off: nothing will protect your holdings. Confirm to go ahead."
                });
            await configs.MergeConfigAsync("trading-agent", new Dictionary<string, object?> { [StopAutoProtect.SettingKey] = false });
            var stillResting = 0;
            foreach (var stop in stops)
            {
                var (resting, note) = await DisarmProtectiveStopAsync(stop, repository, calendar, canceller, logger, ct);
                if (resting && note?.Contains("confirmed cancelled", StringComparison.Ordinal) != true) stillResting++;
            }
            logger.LogWarning("[Protection] Protect: None by {Who}. Auto-protect off; {Count} stop(s) removed.", who, stops.Count);
            return Results.Ok(new
            {
                autoProtect = false, removed = stops.Count, stillResting,
                message = stillResting > 0
                    ? $"Auto-protect is off and {stops.Count} stop(s) were removed. {stillResting} order(s) could not be confirmed cancelled at the broker and may rest until the close."
                    : $"Auto-protect is off and {stops.Count} stop(s) were removed."
            });
        }).RequireAuthorization("TradingRiskManager");

        // Every protection parameter as it is NOW (gap review GAP 3, owner 2026-11-30): the catalog with each one's current
        // value, and whether Settings set it. Read only: switching a rule stays an owner decision, rule by rule.
        trading.MapGet("/protection/rules", (IOptions<TradingAgentOptions> options, PluginConfigManager configs) =>
        {
            var runtime = configs.GetConfig("trading-agent");
            return Results.Ok(new
            {
                rules = ProtectionParameters.All.Select(p =>
                {
                    var (value, fromSettings) = ProtectionParameters.CurrentOf(p, options.Value, runtime);
                    return new { group = p.Group, path = p.Path, unit = p.Unit, meaning = p.Meaning, settingsKey = p.RuntimeKey,
                        value, fromSettings, @default = ProtectionParameters.DefaultOf(p) };
                })
            });
        });

        // P0 coverage (owner, 2026-11-28): every holding's protection status, armed sells labelled, proposed stops.
        trading.MapGet("/protection/coverage", async (HttpContext http, CancellationToken ct) =>
            Results.Ok(await ProtectionCoverageWatch.ReadAsync(http.RequestServices, ct)));

        // Protect a holding (P0 "propose stop"): the owner's click on a proposed — or their own — stop. Sized against the
        // last healthy custody read less what active stops already cover; never above the price. Placed by the stop worker.
        trading.MapPost("/protective-stops", async (ProtectHoldingRequest body, HttpContext http, CancellationToken ct) =>
        {
            var outcome = await ProtectHoldingAsync(http.RequestServices, body, http.User.Identity?.Name ?? "owner", "the dashboard", ct);
            return Results.Json(outcome.Body, statusCode: outcome.HttpStatus);
        }).RequireAuthorization("TradingRiskManager");

        // Position plans (plan step 9): the owner's protection plan per held position. Writes name the version they read.
        trading.MapGet("/position-plans", async (ITradingRepository repository, CancellationToken ct) =>
            repository is IPositionPlanStore store
                ? Results.Ok(new { supported = true, plans = await store.GetPositionPlansAsync(ct) })
                : Results.Ok(new { supported = false, plans = Array.Empty<PositionPlan>() }));

        trading.MapPut("/position-plans/{symbol}", async (
            string symbol, PositionPlanRequest body, ITradingRepository repository, HttpContext http, CancellationToken ct) =>
        {
            if (repository is not IPositionPlanStore store)
                return Results.Json(new { error = "unsupported", message = "This agent keeps no position plans." }, statusCode: 501);
            var plan = body.Plan with
            {
                Symbol = symbol.Trim().ToUpperInvariant(),
                // Unset stays unset: the mode then follows the position's origin (PositionModes.Effective).
                Mode = string.IsNullOrWhiteSpace(body.Plan.Mode) ? null : body.Plan.Mode.Trim().ToUpperInvariant(),
                UpdatedBy = http.User.Identity?.Name ?? "trading-dashboard"
            };
            if (PositionPlans.Validate(plan) is { Count: > 0 } problems)
                return Results.BadRequest(new { error = "invalid_plan", message = string.Join(" ", problems), problems });
            if (await store.TrySavePositionPlanAsync(plan, body.ExpectedVersion, ct) is not { } saved)
                return Results.Conflict(new { error = "version_conflict", message = "The plan changed since it was read. Reload it and try again." });
            // The suggested first stop follows the plan (its initial stop, PositionModes.AdviseStop): worked out again now.
            if (http.RequestServices.GetService<ProtectionCoverageWatch>() is { } watch)
                await watch.PlanChangedAsync(saved.Symbol, TimeSpan.FromSeconds(10));
            return Results.Ok(saved);
        }).RequireAuthorization("TradingRiskManager");

        trading.MapDelete("/position-plans/{symbol}", async (string symbol, ITradingRepository repository, HttpContext http,
            CancellationToken ct) =>
        {
            if (repository is not IPositionPlanStore store || !await store.DeletePositionPlanAsync(symbol, ct)) return Results.NotFound();
            // A suggestion taken from the plan's initial stop goes with it.
            if (http.RequestServices.GetService<ProtectionCoverageWatch>() is { } watch)
                await watch.PlanChangedAsync(symbol.Trim().ToUpperInvariant(), TimeSpan.FromSeconds(10));
            return Results.NoContent();
        }).RequireAuthorization("TradingRiskManager");

        // The dead-man's report (plan step 7): alive, reading the broker, priced, stops placed. The same body the
        // heartbeat pushes to the fleet watchdog.
        trading.MapGet("/health", (TradingHealthReporter reporter) => Results.Ok(reporter.Report()));

        // Operator access (owner P0, 2026-11-28): every time the hosting operator read this account's data, and why.
        trading.MapGet("/operator-reads", (IOptions<TradingAgentOptions> options, IConfiguration configuration) =>
        {
            var path = OperatorReads.PathFor(options, configuration);
            return Results.Ok(new { hosted = File.Exists(path), reads = OperatorReads.Read(path) });
        });

        // Daily loss (plan step 8): the guard's last check, and the limit, which the owner may change (Settings overlay).
        trading.MapGet("/daily-loss", (HttpContext http) =>
            http.RequestServices.GetService<TradingAgent.Risk.DailyLossGuard>() is { } guard
                ? Results.Ok(guard.Status)
                : Results.Ok(new { state = "unsupported" }));

        trading.MapPut("/daily-loss", async (DailyLossLimitRequest body, PluginConfigManager configs, HttpContext http,
            ILogger<TradingCoreEndpoints> logger) =>
        {
            if (body.LimitPct is < 0 or > 50 || body.LimitPkr is < 0)
                return Results.BadRequest(new { error = "invalid_limit", message = "The percent must be between 0 and 50 (0 = off), the amount 0 or more." });
            var changes = new Dictionary<string, object?>();
            if (body.LimitPct is { } pct) changes["dailyLossLimitPct"] = pct;
            if (body.LimitPkr is { } pkr) changes["dailyLossLimitPkr"] = pkr;
            if (changes.Count == 0) return Results.BadRequest(new { error = "nothing", message = "Give a percent, an amount, or both." });
            await configs.MergeConfigAsync("trading-agent", changes);
            logger.LogWarning("[DailyLoss] Limit changed by {Who}: {Changes}.", http.User.Identity?.Name ?? "owner",
                string.Join(", ", changes.Select(c => $"{c.Key}={c.Value}")));
            var guard = http.RequestServices.GetService<TradingAgent.Risk.DailyLossGuard>();
            return Results.Ok(guard is null ? new { saved = true } : (object)await guard.CheckAndRecordAsync(http.RequestAborted));
        }).RequireAuthorization("TradingRiskManager");

        // How this account trades, and whether its owner has confirmed it (plan step 6, owner 2026-11-28). New hosted
        // tenants are provisioned in ApprovalRequired; nobody is switched silently — every account shows a notice until
        // its owner confirms a mode here, and keeping the current one is a valid confirmation.
        trading.MapGet("/mode", (TradingPolicyProvider policy, PluginConfigManager configs) =>
        {
            var current = policy.Current();
            var runtime = configs.GetConfig("trading-agent");
            var confirmedAt = runtime.TryGetValue("modeConfirmedAtUtc", out var at) ? at?.ToString() : null;
            return Results.Ok(new
            {
                executionMode = current.ExecutionMode,
                autoExecute = current.AutoExecute,
                confirmed = !string.IsNullOrWhiteSpace(confirmedAt),
                confirmedAtUtc = confirmedAt,
                recommended = "ApprovalRequired",
                choices = TradingModeChoices.All
            });
        });

        trading.MapPost("/mode", async (
            TradingModeRequest body,
            PluginConfigManager configs,
            IConfiguration configuration,
            ILogger<TradingCoreEndpoints> logger) =>
        {
            var choice = TradingModeChoices.All.FirstOrDefault(c =>
                string.Equals(c.Mode, body.Mode?.Trim(), StringComparison.OrdinalIgnoreCase));
            if (choice is null)
                return Results.BadRequest(new { error = "invalid_mode", message = "Choose ApprovalRequired, BoundedAuto or Paper." });

            // ApprovalRequired with no approval gate configured is refused at STARTUP (TradingSafetyStartupValidator), so
            // accepting it here would leave an agent that does not come back after its next restart.
            if (choice.Mode == "ApprovalRequired")
            {
                var watched = configuration.GetSection("Hitl:RequireApprovalForTools").Get<string[]>() ?? [];
                if (!configuration.GetValue<bool>("Hitl:Enabled")
                    || !new[] { "place_order", "place_orders" }.All(t => watched.Contains(t, StringComparer.OrdinalIgnoreCase)))
                    return Results.BadRequest(new
                    {
                        error = "approvals_not_configured",
                        message = "Approval for each order needs the approval gate switched on for place_order and "
                                  + "place_orders. Ask your administrator, or choose another mode."
                    });
            }

            var saved = await configs.MergeConfigAsync("trading-agent", new Dictionary<string, object?>
            {
                ["executionMode"] = choice.Mode,
                ["autoExecute"] = true,
                ["modeConfirmedAtUtc"] = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture)
            });
            if (!saved)
                return Results.Json(new { error = "not_saved", message = "The choice could not be saved. Try again." },
                    statusCode: StatusCodes.Status503ServiceUnavailable);

            logger.LogWarning("[TradingAgent] Trading mode confirmed as {Mode} via web API.", choice.Mode);
            return Results.Ok(new { executionMode = choice.Mode, confirmed = true });
        }).RequireAuthorization("TradingRiskManager");

        // The decision log for rules running in Shadow (RuleRollout): every pass where a shadow rule would have
        // decided differently from the acting one. Read-only; this is what the owner reviews before switching a
        // rule On.
        trading.MapGet("/shadow-decisions", async (
            ITradingRepository repository, int? days, string? rule, CancellationToken ct) =>
        {
            if (repository is not IRuleShadowLog log)
                return Results.Ok(new { supported = false, decisions = Array.Empty<RuleShadowDecision>() });
            var since = DateTime.UtcNow.AddDays(-Math.Clamp(days ?? 7, 1, 90));
            var decisions = await log.GetRuleShadowDecisionsAsync(since, string.IsNullOrWhiteSpace(rule) ? null : rule, ct);
            return Results.Ok(new { supported = true, sinceUtc = since, count = decisions.Count, decisions });
        });

        // Dedicated, no-restart kill switch: flips the runtime policy overlay (same store the
        // generic /plugin-config/trading-agent editor writes to) so TradingRiskEngine picks it up
        // on the very next order via TradingPolicyProvider — nothing to restart.
        trading.MapPost("/kill-switch", async (
            KillSwitchRequest body,
            PluginConfigManager configManager,
            ILogger<TradingCoreEndpoints> logger,
            CancellationToken ct) =>
        {
            TradingStopMode mode;
            if (body.Mode is { Length: > 0 } requested)
            {
                if (TradingStopModes.Parse(requested) is not { } parsed)
                    return Results.BadRequest(new
                    {
                        error = "invalid_mode",
                        message = "Mode must be Off, EntriesOff or FullStop."
                    });
                mode = parsed;
            }
            else
            {
                // An older caller that knows only the switch keeps exactly the behaviour it always had.
                mode = body.Active ? TradingStopMode.FullStop : TradingStopMode.Off;
            }

            // Both keys, always together: tradingStop is authoritative, and killSwitch is kept equal to
            // "FullStop" so anything that still reads the legacy key reads the same stop.
            await configManager.MergeConfigAsync("trading-agent", new Dictionary<string, object?>
            {
                ["tradingStop"] = mode.ToWire(),
                ["killSwitch"] = mode == TradingStopMode.FullStop
            });
            logger.LogWarning("[TradingAgent] Trading stop set to {Mode} via web API. Reason: {Reason}",
                mode.ToWire(), body.Reason ?? "(none given)");
            return Results.Ok(new
            {
                killSwitch = mode == TradingStopMode.FullStop,
                tradingStop = mode.ToWire()
            });
        }).RequireAuthorization("ManagementAdministrator");

        // The dashboard speaks in outcomes ("book profit", "sell if it drops") rather than leaking
        // broker vocabulary into every button. This registry is the single contract for those choices.
        trading.MapGet("/order-intents", (IRuntimePluginOptions<AhkConfig> brokerConfig, HttpContext http) =>
            Results.Ok(new
            {
                intents = OrderIntentRegistry.All,
                capabilities = new
                {
                    marketOrdersEnabled = brokerConfig.Current.AllowMarketOrders,
                    brokerOrderTypes = new[] { "LIMIT", "MARKET", "STOPLOSS" },
                    // Rule is listed only where something can evaluate one; elsewhere it is refused at arm.
                    conditionalTriggerTypes = Enum.GetNames<ArmedTriggerKind>()
                        .Where(kind => kind != nameof(ArmedTriggerKind.Rule)
                                       || http.RequestServices.GetService<IArmedOrderConditionEvaluator>() is not null)
                        .ToArray()
                }
            }));

    }

    /// <summary>What protecting a holding did: the HTTP status and body the route returns, and whether a stop was set.</summary>
    public sealed record ProtectHoldingOutcome(int HttpStatus, object Body, bool Accepted, string? StopId, string Message);

    /// <summary>
    /// Sets a protective stop on a held stock (P0): the route <c>POST /protective-stops</c>, and the owner approving a
    /// suggested stop from the phone (premium, 2026-12-01). Quantity defaults to every share no active stop covers; the limit to
    /// the position plan's offset. Refuses an unread account, a fully covered holding, and a trigger at or above the price.
    /// </summary>
    /// <param name="from">Where it was set from, for the stop's reason ("the dashboard", "the phone").</param>
    public static async Task<ProtectHoldingOutcome> ProtectHoldingAsync(IServiceProvider services, ProtectHoldingRequest body,
        string who, string from, CancellationToken ct)
    {
        static ProtectHoldingOutcome No(int status, string error, string message) =>
            new(status, new { error, message }, false, null, message);

        var repository = services.GetRequiredService<ITradingRepository>();
        var reconciliation = services.GetRequiredService<TradingReconciliationState>();
        var options = services.GetRequiredService<IOptions<TradingAgentOptions>>();
        var symbol = (body.Symbol ?? "").Trim().ToUpperInvariant();
        if (symbol.Length == 0 || body.Trigger is not > 0)
            return No(400, "invalid", "A symbol and a positive trigger are required.");
        var snapshot = reconciliation.Current;
        if (!snapshot.Supported || !snapshot.Healthy)
            return No(409, "account_unread", "The account could not be read just now, so nothing was set. Try again shortly.");
        var held = (int)Math.Floor(snapshot.Positions.Where(p => p.Symbol.Equals(symbol, StringComparison.OrdinalIgnoreCase)).Sum(p => p.Quantity));
        var stops = (await repository.GetProtectiveStopsAsync(openOnly: true, ct))
            .Where(s => s.State == "active" && s.Symbol.Equals(symbol, StringComparison.OrdinalIgnoreCase)).ToList();
        var free = held - stops.Sum(s => s.DesiredQuantity);
        if (free <= 0)
            return No(409, "covered", held <= 0 ? $"{symbol} is not held." : $"Every {symbol} share already has a stop.");
        var quantity = body.Quantity is > 0 ? Math.Min(body.Quantity.Value, free) : free;

        var plan = repository is IPositionPlanStore store ? await store.GetPositionPlanAsync(symbol, ct) : null;
        var limit = body.Limit is > 0 ? body.Limit.Value : PositionPlans.LimitFor(body.Trigger.Value, plan, options.Value.StopLimitOffsetPct);
        if (limit > body.Trigger)
            return No(400, "invalid_levels", "The limit must be at or below the trigger.");
        var last = services.GetService<CompositeLiveQuoteSource>() is { } quotes
                   && (await quotes.GetQuotesAsync(ct)).Quotes.TryGetValue(symbol, out var q) ? q.Current : null;
        if (last is > 0 && body.Trigger >= last)
            return No(400, "above_price", $"A stop at {body.Trigger} is at or above the price {last}: it would sell at once.");

        var now = DateTime.UtcNow;
        var stop = new ProtectiveStop
        {
            StopId = Guid.NewGuid().ToString("N"),
            Symbol = symbol,
            StopTrigger = body.Trigger.Value,
            StopLimit = limit,
            DesiredQuantity = quantity,
            Recurring = true,
            State = "active",
            StateReason = $"Set from {from} by {who} on {quantity} held share(s).",
            OperatorOriginated = true,
            // The request's own choice, else the stock's plan default (GAP 2), else off.
            SellAtMarketIfMissed = PositionPlans.MarketIfMissed(body.SellAtMarketIfMissed, plan),
            CreatedUtc = now,
            FillConfirmedUtc = now,
            Note = body.Reason
        };
        await repository.SaveProtectiveStopAsync(stop, ct);
        services.GetService<ProtectiveStopWorker>()?.TriggerSoon();
        return new(200, new { stopId = stop.StopId, symbol, quantity, trigger = stop.StopTrigger, limit }, true, stop.StopId,
            $"A stop at {stop.StopTrigger} protects {quantity:N0} {symbol}.");
    }

    /// <summary>
    /// Disarms one stop (the route <c>DELETE /protective-stops/{id}</c>, and "Protect: None"): its order is cancelled best
    /// effort, the row closes whatever the broker says, and its local backstop goes with it. Returns whether an order was
    /// resting today, and what the cancel said (null when there was nothing to cancel).
    /// </summary>
    public static async Task<(bool RestingToday, string? CancelNote)> DisarmProtectiveStopAsync(ProtectiveStop stop,
        ITradingRepository repository, IMarketCalendar calendar, IBrokerOrderCanceller canceller, ILogger logger, CancellationToken ct)
    {
        var restingToday = stop.State == "active"
                           && stop.LastPlacedSessionDate == DateOnly.FromDateTime(calendar.GetStatus().PktNow)
                           && stop.PlacedQuantity > 0;

        // Best-effort broker-side cancel before closing the row. Unlike an automated supersede, this never blocks on the
        // result: the operator asked to disarm, and refusing that because a cancel could not be confirmed would trap them
        // with a stop they explicitly want gone.
        string? cancelNote = null;
        if (restingToday && stop.LastOrderNo is { Length: > 0 } orderNo)
        {
            try
            {
                var result = await canceller.CancelOrderAsync(orderNo, ct);
                cancelNote = result.Gone
                    ? $"Broker order {orderNo} confirmed cancelled."
                    : $"Broker order {orderNo} could NOT be confirmed cancelled: {result.Message} " +
                      "It may still be resting until the exchange clears it at the close.";
                if (!result.Gone)
                    logger.LogWarning(
                        "[ProtectiveStops] {StopId} ({Symbol}) disarmed but broker order {OrderNo} was not confirmed cancelled: {Message}",
                        stop.StopId, stop.Symbol, orderNo, result.Message);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                cancelNote = $"Broker order {orderNo} cancel attempt failed: {ex.Message} " +
                             "It may still be resting until the exchange clears it at the close.";
                logger.LogWarning(ex, "[ProtectiveStops] {StopId} ({Symbol}) disarmed but cancelling broker order {OrderNo} threw.",
                    stop.StopId, stop.Symbol, orderNo);
            }
        }

        await repository.TrySetProtectiveStopStateAsync(stop.StopId, stop.State, "closed", "Disarmed by the operator.", ct);
        if (stop.LocalBackstopArmedId is { } backstopId)
            await repository.TrySetArmedOrderStateAsync(backstopId, "armed", "cancelled",
                "The protective stop it backed was disarmed by the operator.", ct: ct);

        logger.LogWarning("[ProtectiveStops] {StopId} ({Symbol}) disarmed. Native order resting today: {Resting}.",
            stop.StopId, stop.Symbol, restingToday);
        return (restingToday, cancelNote);
    }

    /// <summary>How long a stop move waits for the stop worker's pass before it answers anyway.</summary>
    internal static readonly TimeSpan MoveSettleWait = TimeSpan.FromSeconds(15);

    /// <summary>
    /// After a stop move: one stop-worker pass, awaited up to <see cref="MoveSettleWait"/>, so the answer comes back with the
    /// replaced stop already retired where it can be. Measured 2026-12-23, magma: a move of a watched CNERGY stop (Ask me,
    /// nothing at the broker) answered at once, the page re-read the stops, and showed the old 9.72 and the new 10.41 side
    /// by side, with "Sells &gt; holding", because the pass that closed 9.72 ran three seconds later. A replaced stop with no
    /// broker order is closed by that pass (open market or shut); one with an order is cancelled first, which can take longer
    /// and is then reported as still open.
    ///
    /// <para>The pass may reuse a recent account snapshot: a move changes no custody (the contract on
    /// <see cref="ProtectiveStopWorker.RunNowAsync"/>). It is never cancelled once started, by the wait or by the request
    /// going away, because a pass may be placing or cancelling an order; past the wait it simply finishes on its own.
    /// True when the pass finished inside the wait.</para>
    /// </summary>
    internal static Task<bool> SettleMoveAsync(ProtectiveStopWorker? worker) =>
        worker is null
            ? Task.FromResult(false)
            : AwaitPassAsync(() => worker.RunNowAsync(CancellationToken.None, allowRecentSnapshotReuse: true), MoveSettleWait);

    /// <summary>Runs <paramref name="runPass"/> and waits for it up to <paramref name="wait"/>, never cancelling it. True when it finished, and did not fail, inside the wait.</summary>
    internal static async Task<bool> AwaitPassAsync(Func<Task> runPass, TimeSpan? wait = null)
    {
        var pass = Task.Run(runPass);
        // A pass that fails after the wait is the periodic pass's to repeat; observed here so it is not left unobserved.
        _ = pass.ContinueWith(t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
        if (await Task.WhenAny(pass, Task.Delay(wait ?? MoveSettleWait)) != pass) return false;
        try { await pass; return true; }
        catch (Exception) { return false; }
    }

    /// <summary>
    /// After a person removed a stop: when auto-protect is on and <paramref name="symbol"/> has no open stop left, its plan is
    /// marked <see cref="PositionPlan.AutoProtect"/> false so the next pass does not put the stop straight back. True when it
    /// was marked.
    /// </summary>
    public static async Task<bool> LeaveOutOfAutoProtectAsync(IServiceProvider services, ITradingRepository repository, string symbol,
        CancellationToken ct)
    {
        if (!StopAutoProtect.IsOn(services) || repository is not IPositionPlanStore store) return false;
        if ((await repository.GetProtectiveStopsAsync(openOnly: true, ct)).Any(s =>
                s.State != "superseded_pending_cancel" && s.Symbol.Equals(symbol, StringComparison.OrdinalIgnoreCase)))
            return false;
        var key = symbol.Trim().ToUpperInvariant();
        for (var attempt = 0; attempt < 3; attempt++)
        {
            var plan = await store.GetPositionPlanAsync(key, ct);
            if (plan?.AutoProtect == false) return true;
            var next = (plan ?? new PositionPlan { Symbol = key }) with { AutoProtect = false, UpdatedBy = "auto-protect" };
            if (await store.TrySavePositionPlanAsync(next, plan?.Version ?? 0, ct) is not null) return true;
        }
        return false;
    }
}
