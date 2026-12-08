using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using TradingAgent.AhlAnalytics;
using TradingAgent.Config;
using TradingAgent.Observability;
using TradingAgent.Market;
using TradingAgent.Persistence;
using TradingAgent.Watchlist;

namespace TradingAgent.Research;

/// <summary>
/// Serves daily and weekly candle history, preferring the local archive over the portal.
///
/// This is the layer that makes deep history practical. <see cref="PsxDataClient"/> can only reach the
/// exchange one date at a time, so reading two years from it costs ~500 requests every process start.
/// Reading the same history from <c>daily_bars</c> costs one query, leaving the portal to supply only
/// the dates the archive is missing — in steady state, today's session and nothing else.
///
/// The archive covers <see cref="MonitoredUniverse.ForArchiveAsync"/> — the watchlist plus the
/// tradable list — so a symbol outside it falls back entirely to the portal path and is therefore
/// limited to the configured lookback with no weekly structure. That fallback is reported in the
/// returned warnings rather than left to be inferred from a short series.
/// </summary>
public sealed class CandleHistoryProvider
{
    /// <summary>
    /// Archive depth at which a normal read no longer needs an interactive portal top-up. Kept in
    /// one place because the chart uses the same boundary to decide whether it is in its progressive
    /// warm-up path.
    /// </summary>
    public const int MinimumArchivedBarsBeforePortalFallbackStops = 20;

    private readonly PsxDataClient _dataClient;
    private readonly CompositeLiveQuoteSource _quotes;
    private readonly ITradingRepository _repository;
    private readonly MonitoredUniverse _universe;
    private readonly AhlCandleSource _ahl;
    private readonly TradingActivityLog _activity;
    private readonly IMarketCalendar _calendar;
    private readonly IOptions<TradingAgentOptions> _options;
    private readonly ILogger<CandleHistoryProvider> _logger;

    /// <summary>
    /// Last source set announced to the activity log. Request size is deliberately absent: a chart
    /// asks for one symbol while a strategy pass asks for the whole universe, and treating those
    /// counts as a source change made the two callers alternate candle announcements indefinitely.
    /// The operator needs to see a source transition, not the size of every request.
    /// </summary>
    private string? _lastAnnouncedSourceMix;

    public CandleHistoryProvider(
        PsxDataClient dataClient,
        CompositeLiveQuoteSource quotes,
        ITradingRepository repository,
        MonitoredUniverse universe,
        AhlCandleSource ahl,
        TradingActivityLog activity,
        IMarketCalendar calendar,
        IOptions<TradingAgentOptions> options,
        ILogger<CandleHistoryProvider> logger)
    {
        _dataClient = dataClient;
        _quotes = quotes;
        _repository = repository;
        _universe = universe;
        _ahl = ahl;
        _activity = activity;
        _calendar = calendar;
        _options = options;
        _logger = logger;
    }

    /// <summary>
    /// Daily candles for <paramref name="symbols"/> over the most recent <paramref name="sessions"/>
    /// trading days, oldest first, topped up with the live forming bar when requested.
    /// </summary>
    public async Task<CandleHistory> GetDailyAsync(
        IReadOnlyList<string> symbols,
        int sessions,
        bool includeLive = true,
        bool allowPortalFallback = true,
        CancellationToken ct = default)
    {
        sessions = Math.Clamp(sessions, 5, 5000);
        var warnings = new List<string>();
        var archived = new Dictionary<string, IReadOnlyList<PsxCandle>>(StringComparer.OrdinalIgnoreCase);

        // The archived universe, NOT the tradable one: a watchlist symbol needs the same deep history
        // as a tradable one or its weekly levels cannot be computed.
        var allowed = (await _universe.ForArchiveAsync(ct))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        // Which source actually served each symbol, reported back on CandleHistory and summarised to
        // the activity log. Not cosmetic: AHL bars are corporate-action ADJUSTED and PSX bars are raw,
        // so a consumer comparing a level against a fill has to know which it is holding.
        var sources = new Dictionary<string, CandleSource>(StringComparer.OrdinalIgnoreCase);

        // ── AHL analytics first, when it is already usable ────────────────────
        // Gated on ReadyWithoutHandshake, NOT merely on Enabled: the SSO handshake runs against the
        // broker session and restoring a dead one can launch a browser and log in. A candle read
        // happens on every scan, so it must never be what triggers a login — it quietly uses PSX
        // instead until an agent- or user-initiated call has obtained a token.
        var fromAhl = new Dictionary<string, IReadOnlyList<PsxCandle>>(StringComparer.OrdinalIgnoreCase);
        if (_ahl.ReadyWithoutHandshake)
        {
            foreach (var symbol in symbols.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                var bars = await _ahl.GetDailyAsync(symbol, sessions, ct);
                // Require a usable depth before displacing the PSX path, so a symbol the portal
                // barely covers does not end up with a shorter series than PSX would have given.
                if (bars.Count >= Math.Min(sessions, MinimumArchivedBarsBeforePortalFallbackStops))
                {
                    fromAhl[symbol] = allowed.Contains(symbol)
                        ? await CatchUpFromArchiveAsync(symbol, bars, ct)
                        : bars;
                    sources[symbol] = CandleSource.AhlAnalytics;
                }
            }
        }

        var fromArchive = new List<string>();
        var fromPortal = new List<string>();
        foreach (var symbol in symbols)
        {
            // Symbols AHL already covered need neither the archive read nor a portal fetch.
            if (fromAhl.ContainsKey(symbol)) continue;
            (allowed.Contains(symbol) ? fromArchive : fromPortal).Add(symbol);
        }

        // ── Archive-backed symbols ────────────────────────────────────────────
        foreach (var symbol in fromArchive)
        {
            try
            {
                var bars = await _repository.GetDailyBarsAsync(symbol, sessions, ct);
                if (bars.Count > 0) archived[symbol] = bars;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "[CandleHistory] Archive read failed for {Symbol}.", symbol);
                warnings.Add($"{symbol}: archived history could not be read ({ex.Message}); using the portal.");
            }
        }

        // A normal analytical read tops up a shallow archive from the portal. An interactive chart may
        // explicitly choose the progressive path instead: render the archive/live data already on hand
        // while the background backfill grows it, rather than holding the whole chart behind dozens of
        // historical HTTP requests.
        foreach (var symbol in fromArchive)
        {
            var archivedBars = archived.GetValueOrDefault(symbol)?.Count ?? 0;
            if (ShouldTopUpArchiveFromPortal(archivedBars, sessions, allowPortalFallback))
            {
                fromPortal.Add(symbol);
            }
            else if (archivedBars < Math.Min(sessions, MinimumArchivedBarsBeforePortalFallbackStops))
            {
                warnings.Add(
                    $"{symbol}: historical candles are still building; showing {archivedBars} " +
                    "archived bar(s) plus the live forming bar when available.");
            }
        }

        // A market-watch row has no session date. Outside an open exchange session it can be Friday's
        // stale quote on Sunday, so it must never be promoted into a synthetic "today" candle. The
        // settled archive/portal remains authoritative while closed.
        var market = _calendar.GetStatus();
        var includeFormingBar = includeLive && market.IsOpen;

        // ── Portal top-up ─────────────────────────────────────────────────────
        CandleHistory? portal = null;
        if (fromPortal.Count > 0)
        {
            portal = await _dataClient.GetCandleHistoryAsync(
                fromPortal.Distinct(StringComparer.OrdinalIgnoreCase).ToList(),
                Math.Min(sessions, _options.Value.Scan.LookbackDays),
                includeFormingBar,
                ct);
            warnings.AddRange(portal.Warnings);

            // Everything just fetched is settled market data, so archive whatever belongs to the
            // configured universe — that is how the first scan after a fresh install starts filling
            // the archive without waiting for the backfill to reach that date.
            await ArchiveFetchedAsync(portal, allowed, ct);
        }

        // ── Live bar ──────────────────────────────────────────────────────────
        // Deliberately NOT portal?.Live: that field only ever holds the PSX market watch, so
        // preferring it whenever a portal fetch happened would silently bypass the broker feed on
        // the common path. The composite is asked every time — its PSX source reads the same cached
        // snapshot the portal fetch already populated, so this costs no additional request.
        var live = includeFormingBar
            ? await GetLiveSafeAsync(warnings, ct)
            : new Dictionary<string, PsxLiveQuote>();

        var today = DateOnly.FromDateTime(market.PktNow);
        var series = new Dictionary<string, IReadOnlyList<PsxCandle>>(StringComparer.OrdinalIgnoreCase);

        foreach (var symbol in symbols.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var bars = new List<PsxCandle>();

            if (fromAhl.TryGetValue(symbol, out var ahlBars))
            {
                // Used WHOLE and never combined with archived PSX bars. The two are on different price
                // scales either side of any corporate action, so a merged series would carry a
                // silent scale change at whatever date the join happened to fall on. The one
                // exception is AFTER its last bar: sessions the broker has not published yet
                // (CatchUpFromArchiveAsync), where both are raw.
                bars.AddRange(ahlBars);
            }
            else
            {
                // Prefer whichever source gave the deeper history; the portal path is capped at the
                // configured lookback, the archive is not.
                var fromDb = archived.GetValueOrDefault(symbol) ?? [];
                var fromWeb = portal?.Series.GetValueOrDefault(symbol) ?? [];
                bars.AddRange(fromDb.Count >= fromWeb.Count ? fromDb : fromWeb);
                if (bars.Count > 0)
                {
                    sources[symbol] = fromDb.Count >= fromWeb.Count
                        ? CandleSource.LocalArchive
                        : CandleSource.PsxPortal;
                }
            }

            if (live.TryGetValue(symbol, out var quote) && quote.ToCandle(today) is { } forming)
            {
                if (bars.Count == 0) bars.Add(forming);
                else if (bars[^1].Date == forming.Date) bars[^1] = forming;
                else if (bars[^1].Date < forming.Date) bars.Add(forming);
            }

            if (bars.Count == 0)
            {
                if (!warnings.Any(w => w.StartsWith($"{symbol}:", StringComparison.OrdinalIgnoreCase)))
                    warnings.Add($"{symbol}: no daily candles are available from the archive or the portal.");
                continue;
            }

            series[symbol] = bars.OrderBy(b => b.SortKeyUtc).TakeLast(sessions).ToList();
        }

        var covered = series.Values
            .SelectMany(s => s.Select(b => b.Date))
            .Distinct()
            .OrderBy(d => d)
            .ToList();

        AnnounceSources(sources, live);

        return new CandleHistory
        {
            Series         = series,
            Live           = live,
            Sessions       = covered,
            Sources        = sources,
            RetrievedAtUtc = DateTime.UtcNow,
            Warnings       = warnings
        };
    }

    /// <summary>
    /// The broker's series with the archive's settled sessions that it has not published yet appended after its
    /// last settled bar, up to the last completed session. Unchanged when it is already current.
    ///
    /// <para>
    /// MEASURED 2026-12-08: the portal publishes a session's daily bar the next morning, later than an agent
    /// starting at 08:45 first reads it, while the archive already holds that session from the PSX pass. Without
    /// this, Monday was missing from every chart on Tuesday: a gap beside the live bar while the market was open,
    /// and "Settled · Friday close" after it.
    /// </para>
    ///
    /// <para>
    /// Only bars AFTER the broker's last one are taken, never spliced into its history, so this is not the scale
    /// break the "used whole" rule exists to prevent: the broker's newest bars are raw as traded (adjustment only
    /// reaches bars before an action), and so are the archive's. It is the same reasoning that makes appending
    /// today's forming bar safe.
    /// </para>
    /// </summary>
    private async Task<IReadOnlyList<PsxCandle>> CatchUpFromArchiveAsync(
        string symbol, IReadOnlyList<PsxCandle> broker, CancellationToken ct)
    {
        var today = DateOnly.FromDateTime(_calendar.GetStatus().PktNow);
        if (AhlCandleSource.LastSessionBefore(_calendar, today) is not { } expected) return broker;

        var settled = broker.Where(b => !b.IsLive).ToList();
        var lastSettled = settled.Count > 0 ? settled[^1].Date : (DateOnly?)null;
        var daysBehind = DaysBehind(lastSettled, expected);
        if (daysBehind <= 0) return broker;

        IReadOnlyList<PsxCandle> archived;
        try
        {
            // Calendar days bound the sessions missed from above; the archive returns its newest bars.
            archived = await _repository.GetDailyBarsAsync(symbol, daysBehind + 5, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "[CandleHistory] Archive read failed for {Symbol}; its broker series stays as served.", symbol);
            return broker;
        }

        return AppendNewerSettled(broker, archived, expected);
    }

    /// <summary>How many calendar days the broker's last settled bar is behind the expected session; 0 when current.</summary>
    private static int DaysBehind(DateOnly? lastSettled, DateOnly expected) =>
        lastSettled is { } last ? Math.Max(0, expected.DayNumber - last.DayNumber) : 0;

    /// <summary>
    /// <paramref name="broker"/> with every settled <paramref name="archived"/> bar dated after its last settled bar
    /// and no later than <paramref name="through"/> inserted after it, ahead of any live bar. Pure.
    /// </summary>
    internal static IReadOnlyList<PsxCandle> AppendNewerSettled(
        IReadOnlyList<PsxCandle> broker, IReadOnlyList<PsxCandle> archived, DateOnly through)
    {
        var settled = broker.Where(b => !b.IsLive).ToList();
        if (settled.Count == 0) return broker;
        var last = settled[^1].Date;

        var extra = archived
            .Where(b => !b.IsLive && !b.IsIntraday && b.Date > last && b.Date <= through)
            .GroupBy(b => b.Date)
            .Select(g => g.First())
            .OrderBy(b => b.Date)
            .ToList();
        if (extra.Count == 0) return broker;

        return [.. settled, .. extra, .. broker.Where(b => b.IsLive && b.Date > extra[^1].Date)];
    }

    /// <summary>
    /// Pure policy seam for the archive warm-up path; pinned independently of portal I/O.
    ///
    /// <para>
    /// The progressive path (<paramref name="allowPortalFallback"/> false) exists so an interactive
    /// chart renders the bars already on hand instead of waiting on dozens of historical requests. It
    /// has one degenerate case: an archive holding NOTHING for the symbol has nothing to render
    /// progressively, so the trade it makes — a shallow chart now over a deep chart later — collapses
    /// into no chart at all, for as long as it takes a background backfill to reach that ticker. A
    /// symbol just added to the watchlist is exactly that case, so zero archived bars overrides the
    /// preference and takes the portal top-up once. Settled dates are cached market-wide for the
    /// process lifetime, so in steady state this is served from memory rather than re-fetched.
    /// </para>
    /// </summary>
    internal static bool ShouldTopUpArchiveFromPortal(
        int archivedBars, int requestedSessions, bool allowPortalFallback) =>
        (allowPortalFallback || archivedBars == 0)
        && archivedBars < Math.Min(requestedSessions, MinimumArchivedBarsBeforePortalFallbackStops);

    /// <summary>
    /// Posts the source mix to the activity log, once per change.
    ///
    /// <para>
    /// Which source served the candles is an operational fact worth surfacing rather than inferring:
    /// AHL bars are corporate-action adjusted and PSX bars are raw, so the answer changes how a level
    /// or an indicator should be read. It also makes the fallback visible — if the analytics portal
    /// stops being reachable, the line changes to PSX and says so, instead of the system quietly
    /// serving a different kind of price.
    /// </para>
    /// </summary>
    private void AnnounceSources(
        Dictionary<string, CandleSource> sources,
        IReadOnlyDictionary<string, PsxLiveQuote> live)
    {
        if (sources.Count == 0) return;

        var mix = DescribeHistorySourceSet(sources.Values);
        var liveMix = DescribeLiveSourceSet(live.Values.Select(q => q.Source));
        var announcementKey = $"history:{mix}|live:{liveMix}";
        if (announcementKey == _lastAnnouncedSourceMix) return;
        _lastAnnouncedSourceMix = announcementKey;

        var historyDetail = sources.Values.Contains(CandleSource.AhlAnalytics)
            ? "AHL bars are corporate-action ADJUSTED — correct for indicators and levels, but they " +
              "do not reconcile against fill prices. PSX remains the source of record for money."
            : _ahl.Enabled
                ? "Settled history currently comes from PSX (raw, as-traded prices) because the " +
                  "separate AHL analytics session is not ready."
                : "Settled history comes from PSX (raw, as-traded prices); AHL analytics is disabled.";

        var liveDetail = live.Count == 0
            ? "No fresh live quote was available to top up the forming bar."
            : $"The forming bar is topped up separately from {liveMix}; AHK is preferred and PSX " +
              "fills only symbols the broker feed does not cover.";

        _activity.Info("Candles", $"Daily historical candle source: {mix}",
            $"{historyDetail} {liveDetail}");
        _logger.LogInformation("[CandleHistory] Historical source: {History}; live top-up: {Live}",
            mix, liveMix);
    }

    /// <summary>
    /// Stable source description for activity de-duplication. Counts are request shape, not source
    /// state, and ordering is canonical so the same set cannot look changed because proportions did.
    /// </summary>
    internal static string DescribeHistorySourceSet(IEnumerable<CandleSource> sources) =>
        string.Join(", ", sources.Distinct().OrderBy(v => v).Select(Describe));

    internal static string DescribeLiveSourceSet(IEnumerable<string> sources)
    {
        var set = sources
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(s => s, StringComparer.OrdinalIgnoreCase)
            .Select(DescribeLive)
            .ToList();
        return set.Count == 0 ? "none" : string.Join(", ", set);
    }

    private static string Describe(CandleSource source) => source switch
    {
        CandleSource.AhlAnalytics => "AHL analytics",
        CandleSource.LocalArchive => "local archive (PSX)",
        CandleSource.PsxPortal    => "PSX portal",
        _                          => "unknown"
    };

    private static string DescribeLive(string source) => source.ToLowerInvariant() switch
    {
        "ahk" => "AHK live feed",
        "psx" => "PSX market watch",
        _     => source
    };

    /// <summary>
    /// Weekly candles for one symbol, resampled from its daily history. Exact rather than
    /// approximated, because the daily bars carry true highs and lows.
    /// </summary>
    public async Task<IReadOnlyList<PsxCandle>> GetWeeklyAsync(
        string symbol, int weeks, CancellationToken ct = default)
    {
        // Ask for enough sessions to form the requested weeks with room for holidays.
        var sessions = Math.Clamp(weeks * 6, 30, 5000);
        var history = await GetDailyAsync([symbol], sessions, includeLive: true, ct: ct);

        return history.Series.TryGetValue(symbol, out var daily)
            ? CandleResampler.ToWeekly(daily).TakeLast(weeks).ToList()
            : [];
    }

    private async Task ArchiveFetchedAsync(
        CandleHistory fetched, IReadOnlySet<string> allowed, CancellationToken ct)
    {
        if (allowed.Count == 0) return;

        var bySession = fetched.Series.Values
            .SelectMany(bars => bars)
            .Where(b => !b.IsLive && !b.IsIntraday && allowed.Contains(b.Symbol))
            .GroupBy(b => b.Date);

        foreach (var session in bySession)
        {
            try
            {
                // Coverage is claimed only for the symbols this session actually yielded a bar for.
                // Unlike the backfill, which fetches the whole market for a date and can honestly speak
                // for every symbol in it, this path fetched a per-symbol series: a symbol with no bar
                // here may simply not have been asked about, and claiming it would freeze a gap the
                // backfill could never revisit. Under-claiming costs at most one refetch later.
                var bars = session.ToList();
                await _repository.SaveDailySessionAsync(
                    session.Key, bars, [.. bars.Select(b => b.Symbol).Distinct()], ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                // The host is shutting down mid-write, which is not a failure and has nothing to
                // diagnose. It used to fall into the catch below and print a Warning with a full
                // SqliteTradingRepository stack, so every restart that happened to interrupt an
                // archive looked like a lost session — OBSERVED 2026-09-11, 41 seconds before a
                // deliberate restart. Not rethrown, for the same reason the general catch does not:
                // archiving is an optimisation and must never fail the analysis that triggered it.
                // The session is simply re-archived on the next run.
                _logger.LogDebug(
                    "[CandleHistory] Archiving session {Date} stopped: the host is shutting down. "
                    + "It is re-archived on the next run.", session.Key);
                return;
            }
            catch (Exception ex)
            {
                // Archiving is an optimisation; failing to write must never fail an analysis.
                _logger.LogWarning(ex, "[CandleHistory] Archiving session {Date} failed.", session.Key);
                return;
            }
        }
    }

    private async Task<IReadOnlyDictionary<string, PsxLiveQuote>> GetLiveSafeAsync(
        List<string> warnings, CancellationToken ct)
    {
        try
        {
            // Goes through the composite rather than PsxDataClient directly, so the broker's live
            // feed tops up the forming candle when it is running and the PSX market watch covers the
            // rest. The snapshot's own warnings are surfaced: a forming bar built from a degraded
            // source is still usable, but the caller has to be able to say so.
            var snapshot = await _quotes.GetQuotesAsync(ct);
            warnings.AddRange(snapshot.Warnings);
            return snapshot.Quotes;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "[CandleHistory] Live quotes unavailable.");
            warnings.Add($"Live quotes unavailable ({ex.Message}); analysis uses settled closes only.");
            return new Dictionary<string, PsxLiveQuote>();
        }
    }
}
