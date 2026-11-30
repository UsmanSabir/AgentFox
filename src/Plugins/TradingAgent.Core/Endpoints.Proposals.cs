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
/// <c>/trading</c> endpoints for specialist-authored proposals and their execution.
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
///   <item><description><c>/proposals</c></description></item>
///   <item><description><c>/proposals/{proposalId}/execute</c></description></item>
///   <item><description><c>/proposals/{proposalId}/reject</c></description></item>
/// </list>
/// </summary>
public sealed partial class TradingCoreEndpoints
{
    private static void MapProposalsEndpoints(RouteGroupBuilder trading)
    {
        // ── Proposals: the signal inbox ────────────────────────────────────────
        // A proposal is what the specialist produced from a signal that arrived while nobody was
        // watching (a WhatsApp tip overnight). It used to be write-only — created, listed, never
        // resolved — so the table only grew. It now has a lifecycle:
        //   proposed → executing → executed | rejected | expired

        trading.MapGet("/proposals", async (
            int? limit,
            bool? openOnly,
            ITradingRepository repository,
            CancellationToken ct) =>
            // Open-only by default: an empty inbox is the normal state, and a list dominated by
            // last month's resolved proposals is what made this feel like a log.
            Results.Ok(openOnly ?? true
                ? await repository.GetOpenProposalsAsync(ct)
                : await repository.GetProposalsAsync(limit ?? 100, ct)));

        trading.MapPost("/proposals/{proposalId}/execute", async (
            string proposalId,
            HttpContext http,
            ILogger<TradingCoreEndpoints> logger,
            CancellationToken ct) =>
        {
            // The whole execution lives in ExecuteProposalAsync, so the Breeze app's stop asks (premium) execute a
            // proposal exactly as this route does rather than through a copy of it.
            var outcome = await ExecuteProposalAsync(http.RequestServices, proposalId,
                http.User.Identity?.Name ?? "trading-dashboard", logger, ct);
            return outcome.HttpStatus == StatusCodes.Status502BadGateway
                ? Results.Problem(title: "execution_failed", detail: outcome.Message, statusCode: 502)
                : Results.Json(outcome.Body, statusCode: outcome.HttpStatus);
        }).RequireAuthorization("TradingTrader");

        trading.MapPost("/proposals/{proposalId}/reject", async (
            string proposalId,
            ProposalRejectRequest? body,
            ITradingRepository repository,
            ILogger<TradingCoreEndpoints> logger,
            CancellationToken ct) =>
        {
            var proposal = await repository.GetProposalAsync(proposalId, ct);
            if (proposal is null)
                return Results.NotFound(new { error = "unknown_proposal", proposalId });

            var moved = await repository.TrySetProposalStateAsync(
                proposalId, proposal.Status, "rejected",
                body?.Reason ?? "Rejected by the operator.", ct: ct);

            if (!moved)
                return Results.Conflict(new { error = "already_resolved", status = proposal.Status });

            logger.LogInformation("[Trading] Proposal {ProposalId} rejected: {Reason}",
                proposalId, body?.Reason ?? "(no reason given)");
            return Results.Ok(new { proposalId, status = "rejected" });
        }).RequireAuthorization("TradingAnalyst");

    }

    /// <summary>
    /// Reads the executable orders out of a stored proposal.
    ///
    /// <para>
    /// The proposal JSON is authored by the specialist, so this is deliberately forgiving about shape
    /// but strict about substance: anything without a symbol and a BUY/SELL action is skipped rather
    /// than guessed at. Nothing here bypasses validation — the risk engine still re-checks every field
    /// before an order reaches the broker.
    /// </para>
    /// </summary>
    /// <summary>
    /// What executing one proposal came to: the HTTP answer the execute route gives (<see cref="HttpStatus"/>, <see cref="Body"/>)
    /// and the same facts typed for another caller (the Breeze app's stop asks, premium).
    /// </summary>
    /// <param name="Code">The refusal's code (<c>unknown_proposal</c>, <c>already_resolved</c>, <c>already_claimed</c>,
    /// <c>no_orders</c>, <c>execution_failed</c>), or null when the proposal reached the execution boundary.</param>
    /// <param name="Status">The proposal's state afterwards: <c>executed</c>, back to <c>proposed</c> after a refusal, or the
    /// terminal state that refused it.</param>
    public sealed record ProposalExecutionOutcome(int HttpStatus, object Body, string? Code, string Status, bool Accepted,
        string Message, string? ExecutionId = null, bool IsReplay = false);

    /// <summary>
    /// Executes one proposal a person approved, through the deterministic manager (policy, calendar, risk engine, kill switch,
    /// idempotency and audit all apply). The body of <c>POST /proposals/{id}/execute</c>, moved here unchanged so a second
    /// caller cannot drift from it. <paramref name="actor"/> is the person who approved.
    /// </summary>
    public static async Task<ProposalExecutionOutcome> ExecuteProposalAsync(IServiceProvider services, string proposalId,
        string actor, ILogger logger, CancellationToken ct)
    {
        var repository = services.GetRequiredService<ITradingRepository>();
        var manager = services.GetRequiredService<TradingAgent.Manager.TradingManager>();
        static ProposalExecutionOutcome Refused(int status, string code, string state, string message, object body) =>
            new(status, body, code, state, false, message);

        var proposal = await repository.GetProposalAsync(proposalId, ct);
        if (proposal is null)
            return Refused(404, "unknown_proposal", "unknown", "No proposal has that id.", new { error = "unknown_proposal", proposalId });

        if (proposal.Status is "executed" or "rejected" or "expired")
        {
            var message = $"This proposal is already {proposal.Status}" + (proposal.StateReason is { } r ? $": {r}" : ".");
            return Refused(409, "already_resolved", proposal.Status, message,
                new { error = "already_resolved", proposalId, status = proposal.Status, message });
        }

        // A proposal with its own deadline (a stop set to Ask me) is not executable past it, whatever the queue's
        // 24-hour TTL says: the owner was asked about THAT moment's price.
        if (TradingAgent.Watchlist.ProtectiveStopTriggerHandler.DeadlineOf(proposal.Proposal) is { } deadline
            && DateTime.UtcNow > deadline)
        {
            await repository.TrySetProposalStateAsync(proposalId, proposal.Status, "expired",
                "Not approved before its deadline.", ct: ct);
            var message = $"This proposal lapsed at {TradingAgent.Market.PsxTime.Now(deadline):HH:mm} PKT; nothing was sold.";
            return Refused(409, "already_resolved", "expired", message,
                new { error = "already_resolved", proposalId, status = "expired", message });
        }

        // Claim it before touching the broker. The compare-and-set is what stops a double click
        // from submitting the same orders twice — whoever loses the race gets the conflict below
        // rather than a second live order.
        if (!await repository.TrySetProposalStateAsync(proposalId, proposal.Status, "executing", ct: ct))
            return Refused(409, "already_claimed", "executing", "Another request is already executing this proposal.",
                new { error = "already_claimed", proposalId, message = "Another request is already executing this proposal." });

        var orders = ParseProposalOrders(proposal.Proposal);
        if (orders.Count == 0)
        {
            await repository.TrySetProposalStateAsync(proposalId, "executing", "rejected",
                "The proposal contains no executable orders.", ct: ct);
            return Refused(400, "no_orders", "rejected", "The proposal contains no orders that could be executed.",
                new { error = "no_orders", message = "The proposal contains no orders that could be executed." });
        }

        try
        {
            // Straight through the deterministic manager: policy, calendar, risk engine, kill
            // switch, idempotency and audit all still apply. This adds no execution path,
            // it only supplies the orders a human approved.
            // Each order as its own group: they are independent, so one failing must not skip the
            // rest (grouping means "stop at the first failure", which is for a buy→sell pair).
            var groups = orders.Select(o => (IReadOnlyList<TradingSignal>)[o]).ToList();

            // A protective stop holding the shares would size an approved SELL to nothing (the broker sizes every
            // sell against custody minus resting sells). Stand it down first, as an armed take-profit does; it is
            // re-placed over what remains (plan step 10, found when exit rules began proposing sales).
            var releaser = services.GetService<IProtectiveStopReleaser>();
            var released = false;
            if (releaser is not null)
                foreach (var sell in orders.Where(o => o.Action == "SELL" && o.Quantity is > 0))
                    released |= (await releaser.ReleaseForSellAsync(sell.Symbol, sell.Quantity!.Value, ct)).Released;

            // The person approving these exact orders IS an approval. Until 2026-11-28 this passed only
            // Attendant, which ApprovalRequired refuses, so no proposal could ever execute in the mode new accounts
            // start in. In ApprovalRequired it now gets the same single-use intent the host's approval prompt mints;
            // in every other mode nothing changes.
            var approvalRequired = services.GetRequiredService<TradingPolicyProvider>().Current()
                .ExecutionMode.Trim().Equals("ApprovalRequired", StringComparison.OrdinalIgnoreCase);
            var authorization = approvalRequired
                ? services.GetRequiredService<ApprovalGate>().AuthorizeAttended(groups, $"proposal:{proposalId}", actor)
                : ExecutionAuthorization.Attendant(actor);

            var result = await manager.ExecuteGroupsAsync(groups, $"proposal:{proposalId}", authorization, ct);
            if (released && !result.Executed) releaser!.RestoreSoon();

            await repository.TrySetProposalStateAsync(
                proposalId, "executing",
                result.Executed ? "executed" : "proposed",
                result.Executed ? null : $"Execution refused: {result.Reason}",
                string.IsNullOrWhiteSpace(result.ExecutionId) ? null : result.ExecutionId, ct);

            logger.LogInformation(
                "[Trading] Proposal {ProposalId} execution {Outcome} (execution {ExecutionId}).",
                proposalId, result.Executed ? "accepted" : "refused", result.ExecutionId);

            // Refused returns to 'proposed' deliberately: the reason is usually transient
            // (market closed, reconciliation stale, approval required), so the proposal stays
            // actionable rather than being burned by a failed attempt.
            var status = result.Executed ? "executed" : "proposed";
            return new ProposalExecutionOutcome(200, new
            {
                proposalId,
                status,
                accepted = result.Executed,
                isReplay = result.IsReplay,
                executionId = result.ExecutionId,
                reason = result.Reason
            }, null, status, result.Executed, result.Reason, result.ExecutionId, result.IsReplay);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            await repository.TrySetProposalStateAsync(
                proposalId, "executing", "proposed", $"Execution failed: {ex.Message}", ct: ct);
            logger.LogError(ex, "[Trading] Proposal {ProposalId} execution failed.", proposalId);
            return new ProposalExecutionOutcome(502, new { title = "execution_failed", detail = ex.Message },
                "execution_failed", "proposed", false, ex.Message);
        }
    }

    private static List<TradingSignal> ParseProposalOrders(JsonElement proposal)
    {
        var orders = new List<TradingSignal>();
        if (!proposal.TryGetProperty("orders", out var array) || array.ValueKind != JsonValueKind.Array)
            return orders;

        foreach (var item in array.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object) continue;

            string? Text(params string[] names)
            {
                foreach (var n in names)
                {
                    if (item.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.String)
                        return v.GetString();
                }
                return null;
            }

            decimal? Number(params string[] names)
            {
                foreach (var n in names)
                {
                    if (!item.TryGetProperty(n, out var v)) continue;
                    if (v.ValueKind == JsonValueKind.Number && v.TryGetDecimal(out var d)) return d;
                    if (v.ValueKind == JsonValueKind.String
                        && decimal.TryParse(v.GetString(), NumberStyles.Any,
                            CultureInfo.InvariantCulture, out var parsed)) return parsed;
                }
                return null;
            }

            var action = Text("action", "side")?.Trim().ToUpperInvariant();
            var symbol = Text("symbol", "scrip")?.Trim().ToUpperInvariant();
            if (action is not ("BUY" or "SELL") || string.IsNullOrWhiteSpace(symbol)) continue;

            orders.Add(new TradingSignal
            {
                IsSignal   = true,
                Action     = action,
                Symbol     = symbol,
                Quantity   = (int?)Number("quantity", "qty", "volume"),
                EntryPrice = Number("entry_price", "entryPrice", "price", "trigger"),
                LimitPrice = Number("limit_price", "limitPrice"),
                Target     = Number("target", "take_profit"),
                StopLoss   = Number("stop_loss", "stopLoss", "stop"),
                OrderType  = (Text("order_type", "orderType") ?? "LIMIT").Trim().ToUpperInvariant()
            });
        }

        return orders;
    }
}
