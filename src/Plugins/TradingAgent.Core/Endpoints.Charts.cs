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
using TradingAgent.Chart;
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
/// <c>/trading</c> endpoints for the chart series, indicators, levels, and level-anchored plan.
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
///   <item><description><c>/candles</c></description></item>
/// </list>
/// </summary>
public sealed partial class TradingCoreEndpoints
{
    private static void MapChartsEndpoints(RouteGroupBuilder trading)
    {
        // ── Candles (chart data) ──────────────────────────────────────────────
        // Everything the chart needs in ONE request: the bars, the indicator lines, the levels with
        // their touch counts and weekly confirmation, and the level-anchored trade math. It is served
        // from CandleAnalysisService — the same code path analyze_candles uses — so the chart cannot
        // draw one set of levels while the agent quotes another.
        trading.MapGet("/candles", async (
            string symbol,
            string? interval,
            int? bars,
            bool? includeLive,
            CandleAnalysisService analysis,
            MonitoredUniverse universe,
            ITradingRepository repository,
            ChartOverlayCollector overlayCollector,
            IMarketCalendar calendar,
            IOptions<TradingAgentOptions> options,
            ILogger<TradingCoreEndpoints> logger,
            CancellationToken ct) =>
        {
            var minutes = PsxDataClient.ResolveInterval(interval);
            if (minutes is null)
                return Results.BadRequest(new
                {
                    error = "unsupported_interval",
                    message = $"Interval '{interval}' is not supported. Use "
                            + "1M, 1W, 1D, 60m, 30m, 15m, or 5m."
                });

            try
            {
                var normalizedSymbol = PsxDataClient.NormalizeStockSymbol(symbol);
                var archiveUniverse = await universe.ForArchiveAsync(ct);
                var archiveBacked = archiveUniverse.Contains(
                    normalizedSymbol, StringComparer.OrdinalIgnoreCase);
                var archivedBars = 0;
                if (archiveBacked)
                {
                    var counts = await repository.GetDailyBarCountsAsync([normalizedSymbol], ct);
                    archivedBars = counts.GetValueOrDefault(normalizedSymbol);
                }

                // A newly watched ticker often has only a handful of archived sessions while its
                // targeted backfill is running. Never put the visible chart behind the portal's
                // historical top-up in that state: return what is available now and let the UI grow it.
                //
                // Requires at least one archived bar. With none there is no "available now" to show,
                // and preferring it left a symbol added seconds ago with a permanently empty chart;
                // CandleHistoryProvider.ShouldTopUpArchiveFromPortal takes the portal path in that
                // case, and this flag says so rather than claiming a warm-up that is not happening.
                var preferAvailableHistory = archiveBacked
                    && archivedBars > 0
                    && archivedBars < CandleHistoryProvider.MinimumArchivedBarsBeforePortalFallbackStops;

                var result = await analysis.AnalyzeAsync(
                    normalizedSymbol, minutes.Value, bars, includeLive ?? true,
                    preferAvailableHistory, ct);

                var candles = result.Candles;
                var closes = IndicatorSeries.Closes(candles);
                var sma20 = IndicatorSeries.Sma(closes, 20);
                var sma50 = IndicatorSeries.Sma(closes, 50);
                // EMAs from the interval's whole series, as RSI below: an EMA remembers its seed, and the daily one is the value a
                // rule order reads. Shown when the Trend card is switched to EMA.
                var ema20 = IndicatorSeries.EmaWithHistory(result.History ?? candles, candles.Count, 20);
                var ema50 = IndicatorSeries.EmaWithHistory(result.History ?? candles, candles.Count, 50);
                decimal? lastEma20 = ema20.Length > 0 ? ema20[^1] : null;
                decimal? lastEma50 = ema50.Length > 0 ? ema50[^1] : null;
                // RSI from the interval's whole series, sliced to the bars shown: from the window alone its line starts 14 bars in
                // and stays a point or so off a value computed with history (a rule order's, TradingView's) for its first ~100 bars.
                // Traded bars only: a no-volume day is not a session (IndicatorSeries.RsiTraded), as a rule order counts them.
                var rsi14 = IndicatorSeries.RsiWithHistory(result.History ?? candles, candles.Count,
                    TechnicalOptions.From(options.Value.Scan).RsiPeriod);

                // Weekly-confirmed levels are the structural ones. Matching by price (within the
                // configured confluence tolerance) rather than by identity, because the weekly analysis
                // derives its own level objects from resampled bars.
                var tolerance = options.Value.Scan.ConfluenceTolerancePercent;
                bool ConfirmedWeekly(decimal price, IEnumerable<ConfluenceLevel> confirmed) =>
                    confirmed.Any(c => price > 0
                        && Math.Abs(c.Price - price) / price * 100m <= tolerance);

                var technical = TechnicalOptions.From(options.Value.Scan);
                var snapshot = result.Snapshot;

                // Today's forming DAILY bar, read two ways a person deciding mid-session needs.
                // Volume paced to the share of the day's trading time gone, against whole days only
                // (the snapshot's ratio divides a part day by whole ones). And the reading as it stood
                // at the last close, so the chart can say when the unfinished candle changes the
                // meaning of a tile. Neither touches the snapshot that alerts and strategies read.
                LiveVolumeReading? liveVolume = null;
                TechnicalSnapshot? atLastClose = null;
                var formingDaily = candles.Count > 1
                    && result.IntervalMinutes == PsxCandle.DailyIntervalMinutes
                    && candles[^1].IsLive;
                if (formingDaily)
                {
                    var status = calendar.GetStatus();
                    var today = DateOnly.FromDateTime(status.PktNow);
                    // A live bar dated other than today cannot be paced against today's sessions.
                    var progress = candles[^1].Date == today
                        ? LiveVolume.SessionProgress(calendar.SessionsOn(today), TimeOnly.FromDateTime(status.PktNow))
                        : null;
                    liveVolume = LiveVolume.Read(candles, progress);

                    // The same window length, ending at the last settled session.
                    var settledBars = (result.History ?? candles)
                        .Where(c => !c.IsLive)
                        .TakeLast(candles.Count)
                        .ToList();
                    if (settledBars.Count > 0)
                        atLastClose = TechnicalAnalyzer.Analyze(
                            result.Symbol, settledBars, technical,
                            result.Quote?.High52Week, result.Quote?.Low52Week);
                }

                // Edition overlays: projections, predicted points, a next target, a confidence band.
                // Always present and always the same shape, so the client has one code path; empty
                // for the community edition, which registers no provider. The collector owns the
                // failure boundary — a provider that throws or overruns its budget is dropped and the
                // chart still renders, because this is a read path a person is waiting on.
                var overlays = await overlayCollector.CollectAsync(
                    result.Symbol,
                    result.Interval,
                    candles.Select(c => new DateTimeOffset(
                        c.BucketStartUtc ?? c.Date.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc),
                        TimeSpan.Zero).ToUnixTimeSeconds()).ToList(),
                    snapshot.Close,
                    ct);

                return Results.Ok(new
                {
                    symbol = result.Symbol,
                    interval = result.Interval,
                    // The thresholds this analysis actually classified against, so the chart can draw
                    // the same bands rather than assuming the textbook 30/70.
                    thresholds = new
                    {
                        rsiOversold = technical.RsiOversold,
                        rsiOverbought = technical.RsiOverbought
                    },
                    tradable = await universe.IsTradableAsync(result.Symbol, ct),
                    barsAnalyzed = candles.Count,
                    sessionsAvailable = result.SessionsAvailable,
                    historyBuilding = preferAvailableHistory,
                    archivedBars,
                    // The last bar may still be forming; the chart labels it so a half-formed candle is
                    // never read as a settled close.
                    usesLiveBar = snapshot.UsesLiveBar,

                    candles = candles.Select((c, i) => new
                    {
                        // Seconds since epoch: what lightweight-charts expects, and unambiguous for an
                        // intraday series where several bars share one session date.
                        time = new DateTimeOffset(
                            c.BucketStartUtc ?? c.Date.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc),
                            TimeSpan.Zero).ToUnixTimeSeconds(),
                        date = c.Date.ToString("yyyy-MM-dd"),
                        open = c.Open,
                        high = c.High,
                        low = c.Low,
                        close = c.Close,
                        volume = c.Volume,
                        isLive = c.IsLive,
                        sma20 = sma20[i],
                        sma50 = sma50[i],
                        ema20 = ema20[i],
                        ema50 = ema50[i],
                        rsi14 = rsi14[i]
                    }),

                    levels = new
                    {
                        supports = snapshot.Supports.Select(l => new
                        {
                            price = l.Price,
                            touches = l.Touches,
                            origin = l.Origin,
                            weeklyConfirmed = ConfirmedWeekly(l.Price, result.Multi.ConfirmedSupports),
                            distancePercent = snapshot.Close > 0
                                ? Math.Round((snapshot.Close - l.Price) / snapshot.Close * 100m, 2)
                                : (decimal?)null
                        }),
                        resistances = snapshot.Resistances.Select(l => new
                        {
                            price = l.Price,
                            touches = l.Touches,
                            origin = l.Origin,
                            weeklyConfirmed = ConfirmedWeekly(l.Price, result.Multi.ConfirmedResistances),
                            distancePercent = snapshot.Close > 0
                                ? Math.Round((l.Price - snapshot.Close) / snapshot.Close * 100m, 2)
                                : (decimal?)null
                        })
                    },

                    overlays,

                    plan = new
                    {
                        entry = snapshot.SuggestedEntry,
                        stop = snapshot.SuggestedStop,
                        target = snapshot.SuggestedTarget,
                        rewardRisk = snapshot.RewardRiskRatio,
                        // The stop rule, so the readout can name it: the stop sits this many ATRs under
                        // the entry level (TechnicalAnalyzer).
                        stopAtrMultiple = technical.StopAtrMultiple,
                        // Confirmation of THIS plan's entry level. Deliberately not
                        // weekly.entryLevelConfirmed: that one is computed against the full archived
                        // history, whose nearest support can differ from the level shown for the
                        // requested window. Reporting the wrong one next to the plan would tell the
                        // user a displayed level has no weekly backing when it does.
                        entryWeeklyConfirmed = snapshot.SuggestedEntry is { } entry
                            && ConfirmedWeekly(entry, result.Multi.ConfirmedSupports)
                    },

                    snapshot = new
                    {
                        close = snapshot.Close,
                        asOf = snapshot.AsOf.ToString("yyyy-MM-dd"),
                        dayChangePercent = snapshot.DayChangePercent,
                        zone = snapshot.Zone.ToString(),
                        setup = snapshot.Setup.ToString(),
                        trend = snapshot.Trend,
                        // The line's own latest value, so the metrics row and the RSI pane never show two numbers.
                        rsi14 = rsi14.Length > 0 && rsi14[^1] is { } lastRsi ? lastRsi : snapshot.Rsi14,
                        atr14 = snapshot.Atr14,
                        atrPercent = snapshot.AtrPercent,
                        sma20 = snapshot.Sma20,
                        sma50 = snapshot.Sma50,
                        // The EMA lines' latest values and the trend read from them by the SMA trend's own rule.
                        ema20 = lastEma20,
                        ema50 = lastEma50,
                        emaTrend = TechnicalAnalyzer.TrendLabel(snapshot.Close, lastEma20, lastEma50, "EMA"),
                        volume = snapshot.Volume,
                        averageVolume = snapshot.AverageVolume,
                        volumeRatio = snapshot.VolumeRatio,
                        rangeLow = snapshot.RangeLow,
                        rangeHigh = snapshot.RangeHigh,
                        rangePosition = snapshot.RangePosition,
                        nearestSupport = snapshot.NearestSupport,
                        percentAboveSupport = snapshot.PercentAboveSupport,
                        nearestResistance = snapshot.NearestResistance,
                        percentBelowResistance = snapshot.PercentBelowResistance,
                        reasons = snapshot.Reasons
                    },

                    // Higher-timeframe read. Present for an intraday request too, where it is the
                    // structure an intraday entry must actually be traded against.
                    weekly = new
                    {
                        bars = result.Multi.WeeklyBars,
                        alignment = result.Multi.Alignment.ToString(),
                        breakdown = result.Multi.WeeklyBreakdown,
                        // About the FULL-history nearest support (what analyze_candles reports), which
                        // is not necessarily the level in `plan` — use plan.entryWeeklyConfirmed for that.
                        entryLevelConfirmed = result.Multi.EntryLevelConfirmedWeekly,
                        zone = result.Multi.Weekly?.Zone.ToString(),
                        setup = result.Multi.Weekly?.Setup.ToString(),
                        nearestSupport = result.Multi.Weekly?.NearestSupport,
                        nearestResistance = result.Multi.Weekly?.NearestResistance,
                        notes = result.Multi.Notes
                    },

                    // Present only while today's daily candle is forming; null otherwise.
                    liveVolume = liveVolume is null ? null : new
                    {
                        soFar = liveVolume.SoFar,
                        settledAverage = liveVolume.SettledAverage,
                        sessionProgress = liveVolume.SessionProgress,
                        projected = liveVolume.Projected,
                        ratio = liveVolume.Ratio,
                        state = liveVolume.State.ToString()
                    },
                    atLastClose = atLastClose is null ? null : new
                    {
                        asOf = atLastClose.AsOf.ToString("yyyy-MM-dd"),
                        close = atLastClose.Close,
                        zone = atLastClose.Zone.ToString(),
                        trend = atLastClose.Trend,
                        // The RSI line's own value at that bar, as snapshot.rsi14 takes the line's last.
                        rsi14 = rsi14.Length > 1 ? rsi14[^2] : atLastClose.Rsi14
                    },

                    retrievedAtUtc = result.RetrievedAtUtc,
                    warnings = result.Warnings.Concat(snapshot.Warnings).Distinct()
                });
            }
            catch (ArgumentException ex)
            {
                return Results.BadRequest(new { error = "invalid_symbol", message = ex.Message });
            }
            catch (CandleAnalysisException ex)
            {
                // Nothing to draw, and the message says why (bad ticker vs no trades today).
                return Results.NotFound(new { error = "no_candles", message = ex.Message });
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "[Trading] Chart data failed for {Symbol}.", symbol);
                return Results.Problem(
                    title: "candle_analysis_failed", detail: ex.Message, statusCode: 502);
            }
        });

    }
}
