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
/// <c>/trading</c> endpoints for alert list, monitor status, broker feed, depth, movers.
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
///   <item><description><c>/activity</c></description></item>
///   <item><description><c>/alerts</c></description></item>
///   <item><description><c>/feed/depth</c></description></item>
///   <item><description><c>/feed/depth/focus</c></description></item>
///   <item><description><c>/feed/status</c></description></item>
///   <item><description><c>/investor-flows</c></description></item>
///   <item><description><c>/monitor/status</c></description></item>
///   <item><description><c>/movers</c></description></item>
///   <item><description><c>/movers/sectors</c></description></item>
/// </list>
/// </summary>
public sealed partial class TradingCoreEndpoints
{
    private static void MapMarketEndpoints(RouteGroupBuilder trading)
    {
        // ── Alerts ────────────────────────────────────────────────────────────
        // What the monitor noticed. Read-only for viewers; acknowledging or dismissing is an analyst
        // action because it changes what the next person sees.

        trading.MapGet("/alerts", async (
            string? symbol,
            string? state,
            int? limit,
            ITradingRepository repository,
            CancellationToken ct) =>
            Results.Ok(await repository.GetAlertsAsync(symbol, state, limit ?? 100, ct)));

        trading.MapGet("/monitor/status", (
            WatchlistMonitorWorker monitor,
            AlertBroadcaster broadcaster) => Results.Ok(new
            {
                monitor.Status.Enabled,
                monitor.Status.MarketOpen,
                monitor.Status.LastPassUtc,
                monitor.Status.LastPassMs,
                monitor.Status.SymbolsCovered,
                monitor.Status.AlertsRaised,
                monitor.Status.AlertsSuppressed,
                // The effective settings it is running with, so "why did it not alert" is answerable
                // from the UI instead of by reading JSON on disk.
                monitor.Status.IntervalSeconds,
                monitor.Status.ConfirmPasses,
                monitor.Status.Trigger,
                monitor.Status.Warnings,
                monitor.Status.Message,
                liveSubscribers = broadcaster.SubscriberCount
            }));

        // Live broker-feed health. Every failure mode of the feed is silent — a lost subscription, a
        // dead session and a quiet market all look like "no quotes" — so this is the surface that
        // tells them apart without reading Debug logs. Premium contributes its AHL status through the
        // provider seam; community retains the established AHK payload unchanged.
        trading.MapGet("/feed/status", (
            AhkFeedWorker ahkFeed,
            IEnumerable<ILiveFeedStatusProvider> feedProviders) =>
        {
            var status = ResolveLiveFeedStatus(ahkFeed, feedProviders);
            return Results.Ok(status.Details);
        });

        // Depth for the currently followed symbol. GET never changes the subscription. The explicit
        // POST below delegates to the same get_market_depth tool used by chat, which keeps one
        // subscription/action path and gives operators a deterministic diagnostic surface.
        trading.MapGet("/feed/depth", (AhkDepthBook depth, AhkFeedWorker feed, string? symbol) =>
        {
            var target = (symbol ?? depth.SubscribedSymbol)?.Trim().ToUpperInvariant();
            if (target is null) return Results.Ok(new { subscribed = (string?)null, rows = 0 });

            var entry = depth.Get("REG", target);
            return Results.Ok(new
            {
                symbol = target,
                subscribed = depth.SubscribedSymbol,
                marketStatus = feed.MarketStatus,
                bestBid = entry?.BestBid,
                bestAsk = entry?.BestAsk,
                spread = entry?.Spread,
                totalBidVolume = entry?.TotalBidVolume,
                totalAskVolume = entry?.TotalAskVolume,
                imbalance = entry?.Imbalance,
                levels = entry?.Levels,
                orders = entry?.Orders,
                levelsAtUtc = entry?.LevelsAtUtc,
                ordersAtUtc = entry?.OrdersAtUtc,
                totalRowsEverSeen = depth.RowsSeen
            });
        });

        trading.MapPost("/feed/depth/focus", async (
            MarketDepthTool tool,
            string symbol,
            int? waitSeconds) =>
        {
            var result = await tool.ExecuteAsync(new Dictionary<string, object?>
            {
                ["symbol"] = symbol,
                ["wait_seconds"] = waitSeconds ?? 6
            });

            return result.Success
                ? Results.Content(result.Output, "application/json")
                : Results.BadRequest(new { error = result.Error ?? result.Output });
        }).RequireAuthorization("TradingAnalyst");

        // ── Market movers (AHL analytics) ──────────────────────────────────────
        // One snapshot fetch backs every screen, so the dashboard can poll a few of these without
        // multiplying upstream traffic — AhlAnalyticsClient caches the snapshot for its configured TTL.
        trading.MapGet("/movers", async (
            AhlAnalyticsClient analytics,
            IAnalyticsSsoUrlProvider ssoProvider,
            string? screen,
            string? index,
            string? sectorCode,
            int? limit,
            decimal? minTurnover,
            decimal? minPrice,
            CancellationToken ct) =>
        {
            if (!analytics.Enabled)
                return Results.Ok(new { enabled = false, rows = Array.Empty<object>() });

            var parsed = AhlMovers.ParseScreen(screen ?? "gainers");
            if (parsed is null)
                return Results.BadRequest(new { error = $"Unknown screen '{screen}'.", valid = AhlMovers.ScreenNames });

            // A passive dashboard must never CREATE a broker session. Once AhkFeed already has one,
            // however, the SSO hop is just an authenticated GET and cannot cost another login. This
            // closes the gap where the screen claimed "no portal session" beside a healthy live feed.
            var snapshot = await analytics.GetMarketSnapshotAsync(
                allowHandshake: ssoProvider.CanHandshakeSafely, ct: ct);
            if (snapshot is null)
            {
                // Report WHY. "Could not be reached" covers no-session, a throttle and a rejected
                // POST, and those need different responses from the operator — hasToken alone
                // distinguishes the first from the rest.
                return Results.Ok(new
                {
                    enabled = true,
                    available = false,
                    hasToken = analytics.HasToken,
                    brokerSessionAvailable = ssoProvider.CanHandshakeSafely,
                    handshakeCoolingDown = analytics.HandshakeInCooldown,
                    error = analytics.LastError,
                    rows = Array.Empty<object>()
                });
            }

            var filter = new AhlMovers.Filter(index, sectorCode, minTurnover, null, minPrice);
            return Results.Ok(new
            {
                enabled = true,
                available = true,
                screen = parsed.Value.ToString(),
                marketState = snapshot.MarketState,
                asOf = snapshot.LastUpdate,
                breadth = AhlMovers.MarketBreadth(snapshot),
                rows = AhlMovers.Run(snapshot, parsed.Value, limit ?? 15, filter)
            });
        });

        // Sector rotation for the same session, from the same cached snapshot.
        trading.MapGet("/movers/sectors", async (
            AhlAnalyticsClient analytics,
            IAnalyticsSsoUrlProvider ssoProvider,
            string? index,
            CancellationToken ct) =>
        {
            if (!analytics.Enabled)
                return Results.Ok(new { enabled = false, sectors = Array.Empty<object>() });

            var snapshot = await analytics.GetMarketSnapshotAsync(
                allowHandshake: ssoProvider.CanHandshakeSafely, ct: ct);
            if (snapshot is null)
                return Results.Ok(new
                {
                    enabled = true,
                    available = false,
                    hasToken = analytics.HasToken,
                    brokerSessionAvailable = ssoProvider.CanHandshakeSafely,
                    handshakeCoolingDown = analytics.HandshakeInCooldown,
                    error = analytics.LastError,
                    sectors = Array.Empty<object>()
                });

            return Results.Ok(new
            {
                enabled = true,
                available = true,
                marketState = snapshot.MarketState,
                asOf = snapshot.LastUpdate,
                sectors = AhlMovers.SectorRotation(snapshot, new AhlMovers.Filter(index))
            });
        });

        // NCCPL's daily investor flows (FIPI/LIPI): who bought and sold, by investor type and by sector.
        // No dates: the latest published day. `from`/`to` (yyyy-MM-dd, at most 31 days): that period's sum,
        // with each day's rows too when `daily=true`. Both list `quarantined` days, withheld because the source
        // served another day's figures for them, and `absent` days, which PSX traded and the source published
        // nothing for. Both are gaps, never zero flow, unless the broker's research service had the day: then it is a published
        // day like any other, named under `filled` with whose figures they are. End of day only; see docs/investor-flows.md.
        static IEnumerable<object> Filled(IEnumerable<InvestorFlowDay> days) =>
            days.Where(d => d.FilledFrom is not null).Select(d => new { date = d.Date, source = d.FilledFrom }).ToList();

        trading.MapGet("/investor-flows", async (
            InvestorFlowClient flows,
            string? from,
            string? to,
            bool? daily,
            CancellationToken ct) =>
        {
            if (!flows.Enabled)
                return Results.Ok(new { enabled = false, source = InvestorFlowClient.SourceName });

            static DateOnly? ParseDay(string? s) =>
                DateOnly.TryParseExact(s, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d) ? d : null;

            var fromDay = ParseDay(from);
            var toDay = ParseDay(to);
            if ((from is not null && fromDay is null) || (to is not null && toDay is null))
                return Results.BadRequest(new { error = "Dates are yyyy-MM-dd." });

            try
            {
                if (fromDay is null && toDay is null)
                {
                    var latest = await flows.GetLatestAsync(ct);
                    return Results.Ok(new
                    {
                        enabled = true,
                        available = latest.Day is not null,
                        source = InvestorFlowClient.SourceName,
                        today = flows.Today,
                        latest = latest.Day,
                        // Days passed over because the source repeated an earlier day's figures, or published nothing for
                        // a day PSX traded: gaps, never zero flow.
                        quarantined = latest.Quarantined,
                        absent = latest.Absent,
                        filled = Filled(latest.Day is { } d ? [d] : []),
                        retrievedAtUtc = DateTime.UtcNow
                    });
                }

                var period = await flows.GetPeriodAsync(fromDay ?? toDay!.Value, toDay ?? fromDay!.Value, ct);
                return Results.Ok(new
                {
                    enabled = true,
                    available = period.Days.Count > 0,
                    source = InvestorFlowClient.SourceName,
                    today = flows.Today,
                    period.From,
                    period.To,
                    publishedDays = period.Days.Select(d => d.Date),
                    period.NotPublished,
                    // Withheld days (the source repeated an earlier day's figures) and absent ones (PSX traded, the source
                    // published nothing): in no total and in no list above.
                    period.Quarantined,
                    period.Absent,
                    // Days the source repeated or left empty, served from the broker's research service instead: in every total.
                    filled = Filled(period.Days),
                    period.SectorTotals,
                    period.InvestorTotals,
                    days = daily == true ? period.Days : null,
                    retrievedAtUtc = DateTime.UtcNow
                });
            }
            catch (ArgumentException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
            catch (InvestorFlowUnavailableException ex)
            {
                return Results.Ok(new
                {
                    enabled = true,
                    available = false,
                    source = InvestorFlowClient.SourceName,
                    error = ex.Message,
                    retryAfterUtc = ex.RetryAfterUtc
                });
            }
        });

        // What the stored FIPI/LIPI history holds: trading days in the range (default 18 Jul 2016 to today), how many are
        // valid, quarantined, absent, pending or unread, and the quarantine rate by year; with the backfill's progress.
        // Reads only the database. docs/investor-flows.md, "Coverage".
        trading.MapGet("/investor-flows/coverage", async (
            InvestorFlowClient flows,
            InvestorFlowBackfillRunner backfill,
            string? from,
            string? to,
            CancellationToken ct) =>
        {
            if (!flows.Enabled)
                return Results.Ok(new { enabled = false });
            if (!TryRange(from, to, out var first, out var last))
                return Results.BadRequest(new { error = "Dates are yyyy-MM-dd." });
            var coverage = await flows.GetCoverageAsync(first ?? InvestorFlowClient.EarliestDay, last ?? flows.Today, ct);
            return Results.Ok(new { enabled = true, coverage, backfill = backfill.Progress });
        });

        // Starts the FIPI/LIPI backfill (by hand only: about 7,800 requests for the whole history, rate limited, resumable).
        // Returns at once; progress and the coverage it ends with are on GET /investor-flows/coverage.
        trading.MapPost("/investor-flows/backfill", (
            InvestorFlowClient flows,
            InvestorFlowBackfillRunner backfill,
            string? from,
            string? to) =>
        {
            if (!flows.Enabled)
                return Results.Ok(new { enabled = false, started = false });
            if (!TryRange(from, to, out var first, out var last))
                return Results.BadRequest(new { error = "Dates are yyyy-MM-dd." });
            var started = backfill.TryStart(first, last);
            return Results.Ok(new { enabled = true, started, backfill = backfill.Progress });
        });

        static bool TryRange(string? from, string? to, out DateOnly? first, out DateOnly? last)
        {
            first = last = null;
            if (from is not null)
            {
                if (!DateOnly.TryParseExact(from, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var f)) return false;
                first = f;
            }
            if (to is not null)
            {
                if (!DateOnly.TryParseExact(to, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var t)) return false;
                last = t;
            }
            return true;
        }

        // A stock's PSX sector, for a view that shows how that sector traded: NCCPL publishes flows by
        // sector, never by stock. Read from the shared market watch, which is cached briefly, so asking
        // costs no extra upstream read. Which NCCPL sector the stock falls under (NCCPL names about ten
        // sectors and groups the rest as "All other Sectors") is left to the caller, which holds the
        // sector names of the reading it shows.
        trading.MapGet("/investor-flows/sector", async (
            InvestorFlowClient flows,
            PsxDataClient psx,
            string? symbol,
            CancellationToken ct) =>
        {
            if (!flows.Enabled)
                return Results.Ok(new { enabled = false });

            var s = symbol?.Trim().ToUpperInvariant();
            if (string.IsNullOrEmpty(s) || s.Length > 24)
                return Results.BadRequest(new { error = "A symbol is required." });

            try
            {
                var watch = await psx.GetMarketWatchAsync(ct);
                var code = watch.GetValueOrDefault(s)?.Sector?.Trim();
                return string.IsNullOrEmpty(code)
                    ? Results.Ok(new { enabled = true, available = false, symbol = s })
                    : Results.Ok(new
                    {
                        enabled = true,
                        available = true,
                        symbol = s,
                        sectorCode = code,
                        sectorName = AhlSectors.Name(code) ?? code
                    });
            }
            catch (HttpRequestException)
            {
                return Results.Ok(new { enabled = true, available = false, symbol = s });
            }
        });

        // What the agent is doing right now, and what it just did.
        //
        // The status endpoints above each answer for ONE subsystem and answer in state ("healthy",
        // "12 symbols"). This answers in events, across all of them, in order — which is the only
        // form that says whether the thing that just happened on screen (a browser window opening,
        // an order not appearing) was this system's doing and why.
        //
        // The counts always describe the whole day regardless of `limit`, so a collapsed panel can show
        // an issue badge while asking for a single entry. A live view sends `afterVersion`: a repeat
        // changes an entry in place and bumps its version, so merging by `seq` stays exact.
        trading.MapGet("/activity", (
            TradingActivityLog activity,
            AhkBroker broker,
            AhkFeedWorker ahkFeed,
            IEnumerable<ILiveFeedStatusProvider> feedProviders,
            WatchlistMonitorWorker monitor,
            IMarketCalendar calendar,
            long? afterSeq,
            long? afterVersion,
            int? limit) =>
        {
            var (warnings, errors) = activity.IssueCounts();
            var market = calendar.GetStatus();
            var feed = ResolveLiveFeedStatus(ahkFeed, feedProviders).Health;

            return Results.Ok(new
            {
                lastSeq = activity.LastSeq,
                // A reader that sends `afterVersion` gets only what was added or repeated since, then merges by `seq`
                // and drops anything older than `oldestSeq` (capacity, or a new PKT day).
                version = activity.Version,
                oldestSeq = activity.OldestSeq,
                keptSinceUtc = activity.KeptSinceUtc,
                capacity = TradingActivityLog.Capacity,
                warnings,
                errors,
                now = new
                {
                    // The single most useful "right now" fact: whether a browser window on screen is
                    // this system driving the portal.
                    browserBusy  = broker.BrowserHoldsTradingScreen,
                    marketOpen   = market.IsOpen,
                    marketReason = market.Reason,
                    feedHealthy  = feed.Healthy,
                    feedDegraded = feed.Degraded,
                    feedProvider = feed.Provider,
                    feedState    = feed.State,
                    feedReason   = feed.Reason,
                    monitorLastPassUtc = monitor.Status.LastPassUtc
                },
                activities = activity.Snapshot(afterSeq ?? 0, limit ?? TradingActivityLog.Capacity, afterVersion ?? 0)
            });
        });

    }

    /// <summary>
    /// Prefer an enabled edition feed, but retain AHK as the community/default status source. A
    /// deliberately disabled feed is not degraded: the quote pipeline is designed to fall through
    /// to its next source in that case.
    /// </summary>
    private static LiveFeedStatusSnapshot ResolveLiveFeedStatus(
        AhkFeedWorker ahkFeed,
        IEnumerable<ILiveFeedStatusProvider> feedProviders)
    {
        var extensions = feedProviders
            .Select(provider => (provider.Priority, Status: provider.GetStatus()))
            .OrderByDescending(item => item.Priority)
            .ToList();

        var enabledExtension = extensions.FirstOrDefault(item => item.Status.Health.Enabled).Status;
        if (enabledExtension is not null)
            return enabledExtension;

        var ahk = ahkFeed.GetStatus();
        if (ahk.Enabled || extensions.Count == 0)
        {
            var health = new LiveFeedHealth(
                "ahk",
                ahk.Enabled,
                ahk.Healthy,
                ahk.Enabled && !ahk.Healthy,
                !ahk.Enabled ? "disabled" : ahk.Healthy ? "healthy" : "degraded",
                !ahk.Enabled
                    ? "The AHK broker feed is disabled; PSX market watch supplies quotes."
                    : ahk.Healthy
                        ? "The AHK broker feed is operating normally."
                        : "The AHK broker feed is unhealthy; PSX market watch is filling quote gaps.");
            return new LiveFeedStatusSnapshot(health, ahk);
        }

        return extensions[0].Status;
    }
}
