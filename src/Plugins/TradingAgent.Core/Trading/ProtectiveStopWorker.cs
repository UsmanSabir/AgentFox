using System.Collections.Concurrent;
using AgentFox.Plugins;
using AgentFox.Plugins.Interfaces;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using TradingAgent.Broker;
using TradingAgent.Config;
using TradingAgent.Manager;
using TradingAgent.Market;
using TradingAgent.Models;
using TradingAgent.Observability;
using TradingAgent.Persistence;
using TradingAgent.Reconciliation;
using TradingAgent.Research;
using TradingAgent.Watchlist;

namespace TradingAgent.Trading;

/// <summary>
/// Keeps protective stops honest: confirms the entry actually filled, places the native stop,
/// re-places it every session for as long as the position exists, and — when a newer stop supersedes
/// this one (a break-even lift, an ATR trail) — retires its native order at the broker once, and only
/// once, the replacement is confirmed resting.
///
/// <para>
/// <b>Why a separate worker rather than the monitor pass.</b> Reads and placements go through
/// <see cref="IBrokerStateReader"/>/<see cref="TradingManager"/> rather than this class talking to a
/// broker directly, so the cost here depends on which adapter is active — a browser-driven one pays
/// for a page scrape, an API/socket-driven one does not. Either way this runs on its own slower clock
/// rather than the monitor's 30-second cadence, and does nothing at all when no stop is open — see
/// <see cref="TriggerSoon"/> for the on-demand path that shortens the wait after a stop is raised
/// without changing that cadence for everything else.
/// </para>
///
/// <para>
/// <b>The bias throughout is inaction.</b> Every unreadable value is treated as unknown rather than
/// as zero, and every ambiguity resolves to "do not place". The two mistakes are not symmetric: a
/// stop that failed to go in is visible in the panel and can be placed by hand, whereas a duplicate
/// stop sells the position twice. Where a broker DOES expose a verified cancel
/// (<see cref="IBrokerOrderCanceller"/>), a superseded stop's old order is retired through it — but
/// only after its replacement is confirmed live, and only ever forward: a cancel that fails or cannot
/// be confirmed leaves the old order resting and the row retried next pass, never the reverse.
/// </para>
/// </summary>
public sealed class ProtectiveStopWorker
    : BackgroundService, IMarketSessionOpenParticipant, IProtectiveStopReleaser
{
    public string Name => "protective stops";
    public int Order => 200;

    private readonly IServiceScopeFactory _scopes;
    private readonly IBrokerStateReader _stateReader;
    private readonly IBrokerOrderCanceller _canceller;
    private readonly TradingManager _manager;
    private readonly ApprovalGate _approvals;
    private readonly IMarketCalendar _calendar;
    private readonly OrderWindow _orderWindow;
    private readonly TradingPolicyProvider _policy;
    private readonly IOptions<TradingAgentOptions> _options;
    private readonly ILogger<ProtectiveStopWorker> _logger;
    private readonly IUserNotifier? _notifier;
    private readonly ProtectiveStopActionSetting? _stopAction;
    private readonly IReadOnlyList<IStopReplacementObserver> _replacementObservers;
    private readonly TradingActivityLog? _activity;

    /// <summary>
    /// Alerts already sent, keyed by stop and reason, so a condition that persists across passes is
    /// reported once rather than every few minutes. A stop that cannot be placed stays unplaceable
    /// all session; re-sending that every 3 minutes is how a channel becomes noise the user mutes,
    /// which would cost them the one alert that mattered.
    /// </summary>
    private readonly HashSet<string> _alerted = [];
    private DateOnly _alertedFor;

    /// <summary>
    /// Set when the broker refuses on TIMING rather than on the order — most often because the venue's
    /// board is shut, see <see cref="OrderResult.TransientRejection"/>. Account-wide, because that is how
    /// the broker states it, and growing, because a shut board stays shut for a while and each retry
    /// only reproduces the same refusal. Reset by any successful placement.
    /// </summary>
    /// <summary>
    /// When each stop was first seen TRIGGERED and still resting unfilled, keyed on the stop id, with
    /// the order number it was seen under. Memory only: a restart forgets it and the grace simply
    /// starts again, which delays a market sale by one grace period and never causes one. Bounded by
    /// the open stops — entries for stops no longer open are dropped at the start of every pass.
    /// </summary>
    private readonly ConcurrentDictionary<string, (string OrderNo, DateTime SinceUtc)> _strandedSince =
        new(StringComparer.Ordinal);

    private readonly IRuntimePluginOptions<AhkConfig>? _brokerConfig;
    private readonly IMarketPhase? _marketPhase;

    // External cancels (owner, 2026-11-29): stops kept off the book after the owner cancelled their order outside
    // Stockji, by stop id; restored from the decision log once a day so a restart keeps them. And the recent
    // departures of every stop, so a burst (a halt) is never mistaken for one person's cancel.
    private readonly ConcurrentDictionary<string, ExternalCancelHold> _externalHolds = new(StringComparer.Ordinal);
    private readonly List<(DateTime Utc, string StopId)> _recentDepartures = [];
    private DateOnly? _holdsRestoredFor;
    private readonly CompositeLiveQuoteSource? _quotes;
    private readonly TradingAgent.AhlAnalytics.AhlAnalyticsClient? _analytics;

    /// <summary>The halt a "skipped while halted" line was last written for, so a long halt logs it once.</summary>
    private DateTime? _haltSkipLoggedFor;

    /// <summary>
    /// On the reopen after a halt: forget every backoff the halt caused and ask for a pass at once (plan step 5).
    ///
    /// <para>
    /// Every refusal during the halt was the venue's, not the order's, so a backoff earned then says nothing about an
    /// order placed now — keeping it is exactly what held a re-placement back after trading resumed (the KnownGap the
    /// step-1 harness pinned). The pass reads a fresh account snapshot, which is the reconcile; live coverage then sees
    /// which stop orders the halt cancelled and re-places them. In Shadow nothing is cleared; the decision log says it
    /// would have been.
    /// </para>
    /// </summary>
    private void OnMarketPhaseChanged(MarketPhaseReading previous, MarketPhaseReading next)
    {
        if (next.Phase != MarketPhase.ReopenSettling || previous.Phase != MarketPhase.Halted) return;
        if (_marketPhase?.Rollout != RuleRollout.On) return;

        // Raised on the market-state service's thread, so it only sets a flag; the pass clears the backoffs under its
        // own gate, where every other access to them happens.
        Interlocked.Exchange(ref _clearBackoffsOnNextPass, 1);
        _logger.LogWarning("[ProtectiveStops] Market reopened after a halt: clearing refusal backoffs and reconciling now.");
        TriggerSoon();
    }

    private int _clearBackoffsOnNextPass;

    // ── What the dead-man reports (plan step 7) ──────────────────────────────

    private DateTime? _lastPassUtc;
    private int _openStops;

    /// <summary>
    /// Stops this worker KNOWS are not protected at the broker right now, with since when and why: a refusal, a missing
    /// authorisation, a backoff, a reopen hold. Cleared as soon as the stop is placed or found covered. Memory only — a
    /// restart forgets it and the next pass rebuilds it, which can under-report for one pass and never over-report.
    /// </summary>
    private readonly ConcurrentDictionary<string, (string Symbol, DateTime SinceUtc, string Why)> _unprotected =
        new(StringComparer.Ordinal);

    public sealed record UnprotectedStop(string StopId, string Symbol, DateTime SinceUtc, string Why);

    /// <param name="LastPassUtc">When a pass last ran inside a session; null if none has since start.</param>
    public sealed record ProtectionHealth(DateTime? LastPassUtc, int OpenStops, IReadOnlyList<UnprotectedStop> Unprotected);

    public ProtectionHealth Health => new(_lastPassUtc, Volatile.Read(ref _openStops),
        _unprotected.Select(kv => new UnprotectedStop(kv.Key, kv.Value.Symbol, kv.Value.SinceUtc, kv.Value.Why))
            .OrderBy(u => u.SinceUtc).ToList());

    private void MarkUnprotected(ProtectiveStop stop, string why) =>
        _unprotected.AddOrUpdate(stop.StopId, _ => (stop.Symbol, DateTime.UtcNow, why), (_, prior) => prior with { Why = why });

    private void MarkProtected(ProtectiveStop stop) => _unprotected.TryRemove(stop.StopId, out _);

    private DateTime _placementsBlockedUntilUtc = DateTime.MinValue;
    private TimeSpan _transientBackoff = TimeSpan.Zero;

    /// <summary>
    /// Per-stop backoff after a refusal the broker did NOT mark transient — a rejection about THIS
    /// order rather than about the venue.
    ///
    /// <para>
    /// <b>Why this is separate from <see cref="_placementsBlockedUntilUtc"/>, and must stay separate.</b>
    /// The transient one is account-wide because a shut board refuses everything. A permanent refusal
    /// is a statement about one order on one symbol, so blocking the account on it would stop every
    /// OTHER position's stop from being placed — turning one symbol's problem into a portfolio-wide
    /// protection gap, which is far worse than the wasted orders this exists to prevent.
    /// </para>
    ///
    /// <para>
    /// <b>It backs off; it never gives up.</b> A protective stop is the position's protection, so
    /// "stop trying" is not an outcome this worker may choose — the same conclusion the owner reached
    /// for keep-working orders on 2026-09-09, and with more force here. The delay doubles 1 → 2 → 4 →
    /// 8 → 16 → 30 minutes and stays there, so a condition that clears intraday still gets picked up
    /// within half an hour.
    /// </para>
    ///
    /// <para>
    /// MEASURED 2026-09-10, ATRL. A stop was refused `Order Rejected! Chances of Wash Trade against
    /// this Order`, classified PERMANENT, and re-sent on every 3-minute pass — six identical orders in
    /// fifteen minutes, six of the account's order sequence numbers spent (§6a documents those as a
    /// collision hazard), six ERROR lines and six activity rows, and the position was covered only by
    /// the local backstop throughout. Nothing capped it, because the block at
    /// <c>if (order is { TransientRejection: true })</c> was the ONLY thing that ever set a delay.
    /// </para>
    ///
    /// <para>
    /// Keyed on the stop AND the order it would place, so changing the trigger, the limit or the
    /// quantity retries at once: that is a different order and the broker's refusal said nothing about
    /// it. Cleared outright by any successful placement.
    /// </para>
    /// </summary>
    private readonly Dictionary<string, (DateTime UntilUtc, TimeSpan Delay)> _rejectedStopBackoff =
        new(StringComparer.Ordinal);

    /// <summary>
    /// Names the exact order a placement would submit, so a backoff cannot outlive the order it was
    /// recorded against. See <see cref="_rejectedStopBackoff"/>.
    /// </summary>
    private static string PlacementKey(ProtectiveStop stop, int quantity) =>
        $"{stop.StopId}|{quantity}|{stop.StopTrigger}|{stop.StopLimit}";

    /// <summary>Serialises ad-hoc baseline captures and guards the shared snapshot below.</summary>
    private readonly SemaphoreSlim _baselineGate = new(1, 1);
    private readonly SemaphoreSlim _runGate = new(1, 1);

    /// <summary>
    /// The last account snapshot read, reused for a few seconds so that arming several stops in a row
    /// costs one broker read rather than one each. Holdings cannot change between two reads that close
    /// together without an order of ours in between, and an order of ours would move the baseline
    /// out of scope anyway.
    /// </summary>
    private BrokerReconciliationSnapshot? _recentSnapshot;
    private DateTime _recentSnapshotUtc = DateTime.MinValue;

    private static readonly TimeSpan HoldingsReuseWindow = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Guards the pair above. They are read and written from two different gates — the pass gate and the
    /// baseline gate — so neither one alone makes the snapshot and its timestamp move together.
    /// </summary>
    private readonly Lock _snapshotCacheGate = new();

    /// <summary>The cached snapshot if it is still inside <see cref="HoldingsReuseWindow"/>, else null.</summary>
    private BrokerReconciliationSnapshot? RecentSnapshot()
    {
        lock (_snapshotCacheGate)
            return _recentSnapshot is not null
                   && DateTime.UtcNow - _recentSnapshotUtc < HoldingsReuseWindow
                ? _recentSnapshot
                : null;
    }

    private void PublishSnapshot(BrokerReconciliationSnapshot snapshot)
    {
        lock (_snapshotCacheGate)
        {
            _recentSnapshot = snapshot;
            _recentSnapshotUtc = DateTime.UtcNow;
        }
    }

    public ProtectiveStopWorker(
        IServiceScopeFactory scopes,
        IBrokerStateReader stateReader,
        IBrokerOrderCanceller canceller,
        TradingManager manager,
        ApprovalGate approvals,
        IMarketCalendar calendar,
        OrderWindow orderWindow,
        TradingPolicyProvider policy,
        IOptions<TradingAgentOptions> options,
        ILogger<ProtectiveStopWorker> logger,
        TradingActivityLog? activity = null,
        IUserNotifier? notifier = null,
        IEnumerable<IStopReplacementObserver>? replacementObservers = null,
        IRuntimePluginOptions<AhkConfig>? brokerConfig = null,
        IMarketPhase? marketPhase = null,
        CompositeLiveQuoteSource? quotes = null,
        TradingAgent.AhlAnalytics.AhlAnalyticsClient? analytics = null,
        ProtectiveStopActionSetting? stopAction = null)
    {
        _stopAction = stopAction;
        _analytics = analytics;
        _marketPhase = marketPhase;
        _quotes = quotes;
        if (marketPhase is not null) marketPhase.Changed += OnMarketPhaseChanged;
        _brokerConfig = brokerConfig;
        _activity    = activity;
        _notifier    = notifier;
        _replacementObservers = replacementObservers?.ToArray() ?? [];
        _scopes      = scopes;
        _stateReader = stateReader;
        _canceller   = canceller;
        _manager     = manager;
        _approvals   = approvals;
        _calendar    = calendar;
        _orderWindow = orderWindow;
        _policy      = policy;
        _options     = options;
        _logger      = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var interval = TimeSpan.FromMinutes(
            Math.Clamp(_options.Value.ProtectiveStopPollMinutes, 1, 60));

        _logger.LogInformation("[ProtectiveStops] Worker started. Interval={Minutes}min.", interval.TotalMinutes);

        while (!stoppingToken.IsCancellationRequested)
        {
            try { await Task.Delay(interval, stoppingToken); }
            catch (OperationCanceledException) { break; }

            try { await RunNowAsync(stoppingToken); }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogError(ex, "[ProtectiveStops] Pass failed.");
            }
        }

        _logger.LogInformation("[ProtectiveStops] Worker stopped.");
    }

    // ── Immediate baseline capture ────────────────────────────────────────────

    /// <summary>
    /// Records the pre-entry holding for a freshly armed stop, in the background.
    ///
    /// <para>
    /// <b>Why this is not simply left to the periodic pass.</b> A fill is proved by holdings rising,
    /// which needs the number from before the entry went in. The pass refreshes that number every few
    /// minutes, so an entry armed at a level the price is already touching can trigger before any
    /// reading was taken — and a stop with no baseline cannot confirm its fill and stays dormant.
    /// Kicking a read here shrinks that window from minutes to seconds.
    /// </para>
    ///
    /// <para>
    /// Deliberately fire-and-forget: this is called from the arm request, and blocking it on a page
    /// scrape would freeze the dialog for seconds on every arm to close a window most orders never
    /// enter. Failure is not fatal — the periodic pass is still the durable path.
    /// </para>
    /// </summary>
    public void CaptureBaselineSoon(string stopId) =>
        _ = Task.Run(async () =>
        {
            try { await CaptureBaselineAsync(stopId); }
            catch (Exception ex)
            {
                _logger.LogWarning(ex,
                    "[ProtectiveStops] Immediate baseline capture failed for {StopId}; the periodic "
                    + "pass will try again.", stopId);
            }
        });

    private async Task CaptureBaselineAsync(string stopId)
    {
        await _baselineGate.WaitAsync();
        try
        {
            using var scope = _scopes.CreateScope();
            var repository = scope.ServiceProvider.GetRequiredService<ITradingRepository>();

            var stop = (await repository.GetProtectiveStopsAsync(openOnly: true))
                .FirstOrDefault(s => s.StopId == stopId);
            if (stop is null || stop.State != "pending_fill") return;

            // The load-bearing check. By the time this read completes the entry may already have
            // fired and filled — recording holdings NOW would enshrine the post-fill number as the
            // "before" figure, making the delta zero and the fill look like it never happened. Only
            // an entry that has still not gone in can supply a baseline.
            var parent = stop.ParentArmedId is null
                ? null
                : (await repository.GetArmedOrdersAsync(armedOnly: false))
                    .FirstOrDefault(o => o.ArmedId == stop.ParentArmedId);

            if (parent is null || parent.State is not ("armed" or "firing"))
            {
                _logger.LogInformation(
                    "[ProtectiveStops] {StopId}: the entry had already left the armed state before a "
                    + "baseline could be taken; leaving it to the fill watch.", stopId);
                return;
            }

            var snapshot = await SnapshotForBaselineAsync();
            if (snapshot is not { Healthy: true }) return;

            var held = TryHeld(HoldingsFrom(snapshot), stop.Symbol);
            if (held is not { } quantity) return;

            if (await repository.RecordProtectiveStopBaselineAsync(stopId, (int)Math.Floor(quantity)))
            {
                _logger.LogInformation(
                    "[ProtectiveStops] {StopId} ({Symbol}): baseline holding recorded as {Qty}.",
                    stopId, stop.Symbol, (int)Math.Floor(quantity));
                _activity?.Info("Stops",
                    $"{stop.Symbol}: pre-entry holding recorded as {(int)Math.Floor(quantity)}",
                    "This is what the fill will be measured against.", symbol: stop.Symbol);
            }
        }
        finally
        {
            _baselineGate.Release();
        }
    }

    /// <summary>Reads the account snapshot, reusing a very recent read.</summary>
    private async Task<BrokerReconciliationSnapshot?> SnapshotForBaselineAsync()
    {
        if (RecentSnapshot() is { } cached) return cached;

        var snapshot = await ReadAccountSnapshotAsync();
        if (snapshot is { Healthy: true }) PublishSnapshot(snapshot);
        return snapshot;
    }

    /// <param name="allowRecentSnapshotReuse">
    /// Whether this pass may decide from an account snapshot up to <see cref="HoldingsReuseWindow"/>
    /// old instead of reading one.
    ///
    /// <para>
    /// <b>Defaults to false, and the default is the important half.</b> A snapshot is five SOAP calls on
    /// the account's single session, so reuse is worth having — but only where the caller knows the
    /// snapshot is not the thing that changed. A price tick reaching a level is such a caller: what
    /// changed is the PRICE, which arrives on the live feed, and custody does not move in thirty
    /// seconds without an order behind it.
    /// </para>
    ///
    /// <para>
    /// <see cref="TriggerSoon"/> must NOT pass true, and that is the whole reason this is a parameter
    /// rather than a constant. It is called the instant the venue pushes a fill, where custody and the
    /// resting book are exactly what changed; a pass reusing a snapshot taken before that fill would
    /// see the old position, conclude nothing had happened, and turn the event-driven path back into
    /// the two-minute custody poll it was built to replace.
    /// </para>
    ///
    /// <para>
    /// The residual, accepted knowingly: a reusing pass can act on custody up to thirty seconds old, so
    /// it may try to protect shares that have just been sold. The broker refuses that out loud
    /// (CLAUDE.md §6a) and the ledger's <c>last_placed_date</c> remains the primary guard against a
    /// duplicate placement, so the cost is a wasted attempt rather than a wrong position.
    /// </para>
    /// </param>
    public async Task RunNowAsync(
        CancellationToken ct = default, bool allowRecentSnapshotReuse = false)
    {
        await _runGate.WaitAsync(ct);
        try { await RunPassCoreAsync(ct, allowRecentSnapshotReuse); }
        finally { _runGate.Release(); }
    }

    /// <summary>
    /// Fire-and-forget on-demand pass, for a caller that just wrote a stop (raised or newly armed) and
    /// wants it acted on sooner than the periodic clock — mirroring <see cref="CaptureBaselineSoon"/>'s
    /// reasoning. Not awaited by design: the caller (e.g. a strategy's exit evaluation) must not be
    /// blocked on a broker round trip, and the periodic pass remains the durable fallback if this one
    /// is skipped, races another, or fails outright.
    ///
    /// <para>
    /// <b>Coalesced.</b> A halt cancels every resting order at once and the venue pushes one event per order, so
    /// eighteen positions would ask for eighteen back-to-back passes — eighteen account snapshots describing the
    /// same account. Requests inside <see cref="TriggerBurstWindow"/> of each other share one pass, which starts
    /// after the burst settles and therefore reads the account as the burst left it.
    /// </para>
    /// </summary>
    public void TriggerSoon()
    {
        if (Interlocked.Exchange(ref _triggerPending, 1) == 1) return;

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(TriggerBurstWindow);
                Interlocked.Exchange(ref _triggerPending, 0);
                await RunNowAsync();
            }
            catch (Exception ex)
            {
                Interlocked.Exchange(ref _triggerPending, 0);
                _logger.LogWarning(ex,
                    "[ProtectiveStops] On-demand pass failed; the periodic pass will try again.");
            }
        });
    }

    /// <summary>How long a triggered pass waits for a burst of requests to settle. See <see cref="TriggerSoon"/>.</summary>
    internal static readonly TimeSpan TriggerBurstWindow = TimeSpan.FromSeconds(2);

    private int _triggerPending;

    /// <inheritdoc cref="IProtectiveStopReleaser.RestoreSoon"/>
    public void RestoreSoon() => TriggerSoon();

    public Task RunAtMarketOpenAsync(MarketSessionOpenContext context, CancellationToken ct) =>
        RunNowAsync(ct);

    private async Task RunPassCoreAsync(CancellationToken ct, bool allowRecentSnapshotReuse = false)
    {
        if (Interlocked.Exchange(ref _clearBackoffsOnNextPass, 0) == 1)
        {
            _placementsBlockedUntilUtc = DateTime.MinValue;
            _transientBackoff = TimeSpan.Zero;
            _rejectedStopBackoff.Clear();
        }

        using var scope = _scopes.CreateScope();
        var repository = scope.ServiceProvider.GetRequiredService<ITradingRepository>();

        var stops = await repository.GetProtectiveStopsAsync(openOnly: true, ct);

        // Forget stranded-order sightings for stops that are no longer open (§0.1: every piece of
        // state has something that removes it).
        foreach (var key in _strandedSince.Keys)
            if (!stops.Any(s => s.StopId == key))
                _strandedSince.TryRemove(key, out _);
        foreach (var key in _unprotected.Keys)
            if (!stops.Any(s => s.StopId == key && s.State == "active"))
                _unprotected.TryRemove(key, out _);
        Volatile.Write(ref _openStops, stops.Count(s => s.State == "active"));

        if (stops.Count == 0) return;

        // Deliberately the CALENDAR here, not OrderWindow — unlike order placement and the take-profit
        // retry, which now also run during the pre-open OHO state.
        //
        // Two reasons this worker must not follow them. First, the LOCAL BACKSTOP armed order it
        // writes (see ArmBackstopAsync) is judged against live prices by WatchlistMonitorWorker, and
        // pre-open there are none: the feed republishes reference data, so a backstop armed now would
        // be judged against a stale number and could fire spuriously or fail to fire. Second, it does
        // not need to: OHO accepts orders but performs no matching, so no position can be filled
        // before the open and therefore none can need protecting during it. The first pass after the
        // bell — within the normal interval — is soon enough.
        //
        // This comment used to say that THIS worker evaluates triggers against live prices. It does
        // not, and never did: it takes no quote source, no PsxDataClient and no candle provider, and
        // every decision it makes is driven by quantities and the resting order book. The gate is
        // still right; the reason was pointing at the wrong file, which is worse than no reason for
        // anyone trying to find where a stop's trigger is actually judged.
        var market = _calendar.GetStatus();
        if (!market.IsOpen)
        {
            // The one thing a shut-market pass does: close a replaced stop that never reached the broker. It has no
            // order to cancel, so nothing about it waits for the venue — but left open until the bell, it blocked the
            // next automatic raise of its successor all night ("one link at a time", StopAutoRaise). Measured
            // 2026-12-02, magma: fifteen stops raised after the close were still mid-replacement at 09:18, and the
            // morning's raise was sent as advice instead.
            var closed = await RetireUnplacedSupersededAsync(repository, stops, ct);
            if (closed > 0)
                _logger.LogInformation("[ProtectiveStops] Market shut: closed {Count} replaced stop(s) that never reached the broker.", closed);
            return;
        }
        _lastPassUtc = DateTime.UtcNow;

        // A halt is inside the calendar's session, so the calendar alone kept this worker trying: every attempt was
        // refused and every refusal started a backoff that outlived the halt. With halt handling On, nothing is
        // attempted until the reopen; in Shadow the pass runs as before and the decision log notes it would not have.
        if (_marketPhase?.Current is { Phase: MarketPhase.Halted } halt)
        {
            var first = _haltSkipLoggedFor != halt.SinceUtc;
            _haltSkipLoggedFor = halt.SinceUtc;
            if (_marketPhase.Rollout == RuleRollout.On)
            {
                if (first)
                    _logger.LogWarning("[ProtectiveStops] Market halted ({Reason}); no stop is placed until it reopens.",
                        halt.Reason);
                return;
            }
            if (first)
                await RecordShadowAsync(repository, MarketStateService.Rule, null, null, "Run the pass",
                    "Skip passes until the reopen", $"Market halted: {halt.Reason}", ct);
        }

        _activity?.Info("Stops", $"Checking {stops.Count} protective stop(s)");

        // One account read serves every stop in the pass. Reading per-stop would multiply the most
        // expensive thing this worker does by the number of positions held. Cost here depends on the
        // active IBrokerStateReader implementation — a browser-driven adapter pays for a page scrape,
        // an API/socket-driven one does not; this worker no longer knows or cares which.
        //
        // The resting-book read is also what makes overnight correctness work, and the reason is not
        // obvious: PSX orders are DAY orders, and the broker cancels every resting order at the close —
        // confirmed live on 2026-08-19, where a protective sell that had rested since 10:00 was gone
        // minutes after the bell along with the whole book. So a stop this worker placed yesterday does
        // not exist today, whatever the ledger remembers about placing it. Nothing here needs to
        // special-case that as long as the decision is driven by what is ACTUALLY resting rather than by
        // what was recorded: the first pass after the open sees an unprotected position and places the
        // stop again. Anything that starts trusting the stored state instead would leave positions
        // unprotected every morning while reporting them protected.
        // Reuse only when the caller has said the snapshot is not what changed — see RunNowAsync's
        // parameter. Everything else, including every fill-driven pass, reads.
        var reused = allowRecentSnapshotReuse ? RecentSnapshot() : null;
        var snapshot = reused ?? await ReadAccountSnapshotAsync();

        // Publish this read so the baseline path reuses it instead of taking its own.
        //
        // One snapshot is FIVE SOAP calls on the account's single session (GetOutstandingLog,
        // GetDailyActivityLog, GetTradeLog, GetPortfolioSummary, GetExposureDynamic). This pass has
        // just paid for one, and SnapshotForBaselineAsync kept a separate cache that this read never
        // filled — so a pass that went on to arm or raise a stop immediately bought a SECOND identical
        // snapshot, five more calls, seconds after the first.
        //
        // This is not the same as deciding on stale data. The baseline path already accepts a reading
        // up to HoldingsReuseWindow old; what it gets here is younger than that and is the very
        // snapshot this pass is deciding from, so the two can no longer disagree with each other.
        if (reused is null && snapshot is { Healthy: true }) PublishSnapshot(snapshot);

        // Unknown is never zero: a snapshot that is not fully healthy could mean holdings specifically
        // failed to read, and an empty Positions list from THAT would look identical to "you hold
        // nothing" — which would close a stop still protecting a real position. So an unhealthy snapshot
        // is treated as holdings AND resting-book unknown together, not per-field, even though a failure
        // may really have been narrower than that. Coarser than the old per-field reads, but never wrong
        // in the dangerous direction.
        var holdings = snapshot is { Healthy: true } ? HoldingsFrom(snapshot) : null;
        var resting  = snapshot is { Healthy: true } ? RestingFrom(snapshot) : null;
        var today    = DateOnly.FromDateTime(market.PktNow);

        if (snapshot is not { Healthy: true })
            _logger.LogWarning(
                "[ProtectiveStops] Account snapshot unhealthy this pass ({Reason}); holdings and the " +
                "resting book are treated as unknown, so nothing will be placed or cancelled.",
                snapshot?.Reason ?? "no snapshot");

        // Share this read with any baseline capture that lands in the next few seconds, so arming a
        // stop just after a pass does not re-read the account twice.
        if (snapshot is { Healthy: true })
        {
            _recentSnapshot = snapshot;
            _recentSnapshotUtc = DateTime.UtcNow;
        }

        // Superseded rows first: a stop here has already lost its place to a newer one, so retiring its
        // broker order is retried before anything else this pass — including a fresh supersede that
        // MaintainAsync below may itself create and immediately retire in the same pass.
        foreach (var stop in stops.Where(s => s.State == "superseded_pending_cancel"))
        {
            ct.ThrowIfCancellationRequested();
            try { await RetireSupersededAsync(repository, stop, resting, ct); }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogError(ex, "[ProtectiveStops] {StopId} ({Symbol}) failed to retire this pass.",
                    stop.StopId, stop.Symbol);
            }
        }

        // Each stop's own orders, read once per pass, so coverage is judged against the book order by order
        // (ProtectiveStopDecisions.LiveCoverage) rather than from the ledger's running total. Absent when the
        // repository keeps no order history or the snapshot is not healthy; each stop then falls back to the
        // ledger total exactly as before.
        var coverage = await ReadCoverageInputsAsync(repository, snapshot, today, ct);
        await RestoreExternalHoldsAsync(repository, today, ct);

        // A predecessor superseded mid-loop (see the hook in PlaceNativeStopAsync) is transitioned in
        // the DATABASE immediately, but the in-memory `stops` snapshot taken at the top of this pass
        // still shows it "active" — the newest-first ordering means the new stop it lost its place to
        // is visited BEFORE it. Without this set, reaching its stale entry later in this same loop
        // would call MaintainAsync on a row already headed for retirement. Empty in the ordinary case;
        // populated only when a supersede actually happens during this pass.
        var retiredThisPass = new HashSet<string>();

        foreach (var stop in stops.Where(s => s.State is "pending_fill" or "active"
                                            && !retiredThisPass.Contains(s.StopId)))
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                if (stop.State == "pending_fill")
                    await WatchForFillAsync(repository, stop, holdings, resting, ct);
                else
                    await MaintainAsync(repository, stop, holdings, resting, today, stops, retiredThisPass, ct, coverage);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogError(ex, "[ProtectiveStops] {StopId} ({Symbol}) failed this pass.",
                    stop.StopId, stop.Symbol);
            }
        }
    }

    // ── Fill confirmation ─────────────────────────────────────────────────────

    /// <summary>
    /// Whether the trading session that could have filled an immediate entry is OVER — the only thing
    /// that licenses reading "no fill recorded" as "the DAY order lapsed".
    ///
    /// <para>
    /// <b>Static and internal because the worker has no test harness, and this rule cost a real
    /// protection gap.</b> See <see cref="WatchForImmediateEntryFillAsync"/> for the 2026-09-09 THCCL
    /// incident: an instantly-filled order is absent from the outstanding book for exactly the same
    /// reason a lapsed one is, so the book cannot tell them apart and the difference has to come from
    /// the clock.
    /// </para>
    ///
    /// <para>
    /// The same-day discriminator is <c>PersistentOrderWorker</c>'s: a next opening on a LATER date
    /// means this session has ended, where a same-day one is Friday's prayer break. The venue clears its
    /// book at that break too, so a DAY entry cannot fill after it; counting the break as "not over" only
    /// keeps an already-dead stop waiting until the close, which is the cautious side and costs nothing.
    /// A closed market with no next opening at all counts as over — an unreadable forward schedule must
    /// not keep a dead stop alive for ever.
    /// </para>
    /// </summary>
    internal static bool EntrySessionIsOver(MarketStatus market, DateTime createdUtc)
    {
        var todayPkt = DateOnly.FromDateTime(market.PktNow);

        // PKT is UTC+5 with no daylight saving, so the offset is a constant rather than a lookup.
        if (DateOnly.FromDateTime(createdUtc.AddHours(5)) < todayPkt) return true;

        return !market.IsOpen
            && (market.NextOpenPkt is null
                || DateOnly.FromDateTime(market.NextOpenPkt.Value) > todayPkt);
    }

    /// <summary>
    /// Activates — or closes — a stop attached to an IMMEDIATE dashboard entry, which has no armed
    /// order to watch. Sized from what that entry's own orders actually filled.
    ///
    /// <para>
    /// <b>Three outcomes, and the middle one is the whole reason this is not a one-liner.</b> Fills
    /// recorded: activate on exactly that quantity, raised as more land. Nothing filled but the entry
    /// is still live: wait, and say nothing. Nothing filled and the entry is gone: close, because the
    /// DAY order lapsed and there is nothing to protect. Getting the third confused with the second is
    /// how a stop waits silently for ever on shares that were never bought.
    /// </para>
    ///
    /// <para>
    /// <b>An unreadable order book WAITS rather than closing.</b> <paramref name="resting"/> is null
    /// when the book could not be read, and absence of evidence is not evidence the entry lapsed —
    /// closing on it would retire real protection because of a broker hiccup. The keep-working case
    /// needs no book at all: its intent says whether it is still alive.
    /// </para>
    /// </summary>
    private async Task WatchForImmediateEntryFillAsync(
        ITradingRepository repository,
        ProtectiveStop stop,
        IReadOnlyList<RestingOrder>? resting,
        CancellationToken ct)
    {
        var intent = stop.ParentPersistentIntentId is { } intentId
            ? (await repository.GetPersistentOrdersAsync(openOnly: false, ct))
                .FirstOrDefault(i => i.IntentId == intentId)
            : null;

        if (stop.ParentPersistentIntentId is not null && intent is null)
        {
            await CloseAsync(repository, stop,
                "The keep-working entry this stop was attached to no longer exists.", ct);
            return;
        }

        // The intent's own filled quantity already sums its placements' fills across every session it
        // has run for, which one execution cannot. Otherwise: this execution's own fills.
        var filled = intent is not null
            ? intent.FilledQuantity
            : await repository.GetFilledQuantityForExecutionAsync(
                stop.ParentExecutionId!, stop.Symbol, ct);

        if (filled > 0)
        {
            if (filled <= stop.DesiredQuantity) return;   // already protecting at least this much

            var reason = intent is not null
                ? $"The keep-working entry reports {filled} filled share(s)."
                : $"The entry order reports {filled} filled share(s).";
            await repository.RecordProtectiveStopFillAsync(stop.StopId, filled, reason, ct);
            _logger.LogWarning(
                "[ProtectiveStops] {StopId} ({Symbol}) ACTIVE on an immediate entry's confirmed fill "
                + "of {Qty}. {Why}", stop.StopId, stop.Symbol, filled, reason);
            _activity?.Info("Stops",
                $"{stop.Symbol}: entry filled ({filled}) — the stop is now active", reason, symbol: stop.Symbol);
            await ArmBackstopAsync(repository, stop with
            {
                State = "active",
                DesiredQuantity = Math.Max(stop.DesiredQuantity, filled)
            }, filled, ct);
            await EnsureTakeProfitAsync(repository, stop with
            {
                State = "active",
                DesiredQuantity = Math.Max(stop.DesiredQuantity, filled)
            }, filled, ct);
            return;
        }

        // Nothing filled yet. Is the entry still capable of filling?
        if (intent is not null)
        {
            if (!intent.IsTerminal) return;
            await CloseAsync(repository, stop,
                $"The keep-working entry ended as '{intent.State}' without filling, so there is "
                + "nothing to protect.", ct);
            return;
        }

        if (resting is null) return;   // unreadable book: wait, never close on silence

        if (resting.Any(r => r.Symbol.Equals(stop.Symbol, StringComparison.OrdinalIgnoreCase))) return;

        // ABSENCE FROM THE BOOK IS NOT EVIDENCE OF A LAPSE, and treating it as such opened a real
        // protection gap on the day this shipped — 2026-09-09, THCCL. An operator bought 57 shares
        // immediately at 84.60 with a stop attached at 82.91; the order FILLED IN 70 MILLISECONDS
        // (ORDER_EXE ... Bought ... 57 THCCL ... filled at 84.49 - Remaining 00), so it never rested,
        // and no fill had reached the ledger yet. Eighty seconds later this branch read "not resting,
        // no fill" and closed the stop as never filled. An instantly-filled order and a lapsed one are
        // INDISTINGUISHABLE by the outstanding book, because neither is in it.
        //
        // That is invariant 4 -- unknown is never zero -- and it ran in the unprotected direction: the
        // shares were real, the stop was gone, and only a second stop from an unrelated armed entry
        // happened to cover the position (at a level 7.5% wider than the operator asked for). Without
        // that coincidence the position would have been bare.
        //
        // What actually licenses "the DAY order lapsed" is the SESSION ENDING. Until then, no fill
        // recorded is ignorance, and the answer to ignorance is to wait.
        if (!EntrySessionIsOver(_calendar.GetStatus(), stop.CreatedUtc)) return;

        await CloseAsync(repository, stop,
            "The entry order is no longer outstanding and recorded no fill by the end of its trading "
            + "session, so there is nothing to protect. A DAY order that did not fill is cleared at "
            + "the close.", ct);
    }

    /// <summary>
    /// Decides whether the entry behind a dormant stop has actually executed.
    ///
    /// <para>
    /// While the entry is still armed the holdings reading is not a fill test at all — it is the
    /// baseline, and it is refreshed each pass so the number the fill is later measured against is
    /// the one immediately before the entry went in.
    /// </para>
    /// </summary>
    private async Task WatchForFillAsync(
        ITradingRepository repository,
        ProtectiveStop stop,
        IReadOnlyDictionary<string, decimal?>? holdings,
        IReadOnlyList<RestingOrder>? resting,
        CancellationToken ct)
    {
        // An IMMEDIATE entry has no armed parent to consult, so it is settled first and separately.
        // See ProtectiveStop.ParentExecutionId for why it is measured from its own fills rather than
        // from a holdings baseline.
        if (stop.ParentArmedId is null
            && (stop.ParentExecutionId is not null || stop.ParentPersistentIntentId is not null))
        {
            await WatchForImmediateEntryFillAsync(repository, stop, resting, ct);
            return;
        }

        var parent = stop.ParentArmedId is null
            ? null
            : (await repository.GetArmedOrdersAsync(armedOnly: false, ct))
                .FirstOrDefault(o => o.ArmedId == stop.ParentArmedId);

        if (parent is null)
        {
            await CloseAsync(repository, stop,
                "The entry this stop was attached to no longer exists.", ct);
            return;
        }

        // Still waiting on the trigger: keep the baseline current instead of testing for a fill.
        if (parent.State is "armed" or "firing")
        {
            if (holdings is not null && TryHeld(holdings, stop.Symbol) is { } held)
                await repository.RecordProtectiveStopBaselineAsync(
                    stop.StopId, (int)Math.Floor(held), ct);
            return;
        }

        if (parent.State is "cancelled" or "expired" or "failed")
        {
            await CloseAsync(repository, stop,
                $"The entry ended as '{parent.State}' without filling, so there is nothing to protect.", ct);
            return;
        }

        // A recurring entry can be legitimately between native DAY orders when this pass runs. Its
        // durable child intent, not the momentary absence of an outstanding row, owns whether the
        // entry is still alive; otherwise the attached protection would close every night before the
        // entry got its next placement.
        PersistentOrderIntent? persistentEntry = null;
        if (parent.PersistentUntilFilled)
        {
            persistentEntry = (await repository.GetPersistentOrdersAsync(openOnly: false, ct))
                .FirstOrDefault(i => i.SourceArmedId == parent.ArmedId);
        }

        if (persistentEntry is { FilledQuantity: > 0 } exactFill)
        {
            var confirmed = Math.Min(parent.Quantity, exactFill.FilledQuantity);
            var reason = $"Persistent entry broker orders report {confirmed} exact filled share(s).";
            await repository.RecordProtectiveStopFillAsync(stop.StopId, confirmed, reason, ct);
            await ArmBackstopAsync(repository, stop with
            {
                State = "active",
                DesiredQuantity = Math.Max(stop.DesiredQuantity, confirmed)
            }, confirmed, ct);
            await EnsureTakeProfitAsync(repository, stop with
            {
                State = "active",
                DesiredQuantity = Math.Max(stop.DesiredQuantity, confirmed)
            }, confirmed, ct);
            _activity?.Info("Stops",
                $"{stop.Symbol}: exact entry fill activated protection ({confirmed})", reason, symbol: stop.Symbol);
            return;
        }

        var entryStillResting = persistentEntry is { IsTerminal: false }
            || resting is null
            || resting.Any(r => r.Symbol.Equals(stop.Symbol, StringComparison.OrdinalIgnoreCase));

        // The watch ends with the entry itself: past that, a holdings change is somebody else's trade.
        var deadlinePassed = parent.ExpiresUtc is { } expiry && DateTime.UtcNow >= expiry;

        var verdict = ProtectiveStopDecisions.EvaluateFill(
            stop, holdings is null ? null : TryHeld(holdings, stop.Symbol), entryStillResting, deadlinePassed);

        switch (verdict.Outcome)
        {
            case FillOutcome.Filled:
                await repository.RecordProtectiveStopFillAsync(
                    stop.StopId, verdict.Quantity, verdict.Reason, ct);
                _logger.LogWarning(
                    "[ProtectiveStops] {StopId} ({Symbol}) ACTIVE on a confirmed fill of {Qty}. {Why}",
                    stop.StopId, stop.Symbol, verdict.Quantity, verdict.Reason);
                _activity?.Info("Stops",
                    $"{stop.Symbol}: entry filled ({verdict.Quantity}) — the stop is now active",
                    verdict.Reason, symbol: stop.Symbol);
                await ArmBackstopAsync(repository, stop with
                {
                    State = "active",
                    DesiredQuantity = Math.Max(stop.DesiredQuantity, verdict.Quantity)
                }, verdict.Quantity, ct);
                await EnsureTakeProfitAsync(repository, stop with
                {
                    State = "active",
                    DesiredQuantity = Math.Max(stop.DesiredQuantity, verdict.Quantity)
                }, verdict.Quantity, ct);
                break;

            case FillOutcome.NeverFilled:
            case FillOutcome.TimedOut:
                await CloseAsync(repository, stop, verdict.Reason, ct);
                break;

            case FillOutcome.NoBaseline:
                // Loud, and left for a person. Activating on a guess would size a real sell order
                // against a number nobody measured.
                _logger.LogError(
                    "[ProtectiveStops] {StopId} ({Symbol}) cannot be confirmed: {Why}",
                    stop.StopId, stop.Symbol, verdict.Reason);
                await AlertOnceAsync(stop, "no-baseline", DateOnly.FromDateTime(_calendar.GetStatus().PktNow),
                    $"🛡️ **Stop needs you — {stop.Symbol}**\n"
                    + $"• The entry fired, but your holding before it was never recorded, so the fill "
                    + "cannot be confirmed\n"
                    + $"• The stop at {stop.StopTrigger:0.##} will NOT be placed automatically\n"
                    + "_Place it manually, or disarm it from the trading UI._");
                break;

            default:
                _logger.LogDebug("[ProtectiveStops] {StopId} ({Symbol}): {Why}",
                    stop.StopId, stop.Symbol, verdict.Reason);
                break;
        }
    }

    // ── Placement and session recurrence ──────────────────────────────────────

    private async Task MaintainAsync(
        ITradingRepository repository,
        ProtectiveStop stop,
        IReadOnlyDictionary<string, decimal?>? holdings,
        IReadOnlyList<RestingOrder>? resting,
        DateOnly today,
        IReadOnlyList<ProtectiveStop> allStops,
        HashSet<string> retiredThisPass,
        CancellationToken ct,
        CoverageInputs? coverage = null)
    {
        if (stop.ParentArmedId is { } parentId)
        {
            var entry = (await repository.GetPersistentOrdersAsync(openOnly: false, ct))
                .FirstOrDefault(i => i.SourceArmedId == parentId);
            if (entry is { FilledQuantity: > 0 } && entry.FilledQuantity > stop.DesiredQuantity)
            {
                var confirmed = entry.FilledQuantity;
                await repository.RecordProtectiveStopFillAsync(stop.StopId, confirmed,
                    $"Persistent entry cumulative fill rose to {confirmed} share(s).", ct);
                if (stop.LocalBackstopArmedId is { } backstopId)
                    await repository.TrySetArmedOrderQuantityAsync(backstopId, confirmed, ct);
                stop = stop with { DesiredQuantity = confirmed };
            }
        }

        await EnsureTakeProfitAsync(repository, stop, stop.DesiredQuantity, ct);

        // A stop that has already had its session and is not recurring has done its job; it is not
        // re-placed, but it is also not closed, because the position may still be held.
        if (!stop.Recurring && stop.LastPlacedSessionDate is { } placed && placed != today)
        {
            await CloseAsync(repository, stop,
                $"Single-session stop; it was placed for {placed:yyyy-MM-dd} and is not set to recur. "
                + "The position is no longer protected by this system.", ct);
            return;
        }

        var held = holdings is null ? null : TryHeld(holdings, stop.Symbol);

        // A stop that triggered and whose limit was never reached is stranded above the market, and
        // the position is unprotected while it sits there. Handled before anything else here, because
        // every decision below reads that order as "a stop is resting" — which is true of the order and
        // false of the protection.
        if (await HandleStrandedAsync(repository, stop, held, resting, today, ct))
            return;

        // ── Orders that belong to a DIFFERENT stop on this symbol ────────────────────────────────
        // Two entries on one symbol produce two stop rows, and the across-session fallback in
        // FindOwnResting is the PRICE — which two stops on the same name are routinely within. Without
        // this, the second row reads the first row's order as "already protected here", skips every
        // pass at LogDebug, and never places anything, while still reading `active` in the panel. It is
        // computed once here and handed to every decision below that asks "is my own order resting",
        // because they must all answer it the same way.
        var siblings = ProtectiveStopDecisions.OrdersOwnedBySiblings(stop, allStops, today);

        // ── The resting stop no longer matches what is actually held ─────────────────────────────
        // A manual sell at the broker's own client, a partial exit executed outside this system —
        // held has shrunk below what this stop already has resting. Corrected the same way a
        // break-even or ATR raise is corrected: a same-price successor sized to what remains,
        // pointed at this row via SupersedesStopId. The successor is picked up on a LATER pass by the
        // ordinary supersede block below (via ITS OWN MaintainAsync call), which cancels this order
        // before placing the smaller one — never by touching the resting order directly here. The
        // `allStops` check stops a second successor being minted every pass while the first is still
        // working its way through that sequencing.
        // "This row supersedes something" is not the same as "that something is still open" — the field
        // is set by every raise and never cleared, so only an OPEN predecessor means a supersede is
        // genuinely in flight.
        var supersedeInFlight = stop.SupersedesStopId is { Length: > 0 } pendingPredecessorId
                             && allStops.Any(s => s.StopId == pendingPredecessorId);

        // Live coverage is read before the shrink, so an order that already left the book is not shrunk in two passes
        // when it can be re-placed in one. In Shadow it is still read here but never handed to a decision.
        var rollout = _options.Value.ProtectiveStopLiveCoverage;
        var liveCovered = rollout == RuleRollout.Off
            ? null
            : await ReadLiveCoverageAsync(stop, resting, today, coverage, acting: rollout == RuleRollout.On, ct);
        var actingCoverage = rollout == RuleRollout.On ? liveCovered : null;

        if (held is { } heldForShrink
            && ProtectiveStopDecisions.ShrinkTo(
                   stop, heldForShrink, resting, supersedeInFlight, today, siblings, actingCoverage) is { } ceiling
            && !allStops.Any(s => s.SupersedesStopId == stop.StopId))
        {
            var successor = new ProtectiveStop
            {
                StopId            = Guid.NewGuid().ToString("N"),
                Symbol            = stop.Symbol,
                ParentArmedId     = stop.ParentArmedId,
                StopTrigger       = stop.StopTrigger,
                StopLimit         = stop.StopLimit,
                DesiredQuantity   = ceiling,
                Recurring         = stop.Recurring,
                State             = "active",
                SupersedesStopId  = stop.StopId,
                BaselineQuantity  = stop.BaselineQuantity,
                OperatorOriginated = stop.OperatorOriginated,
                SellAtMarketIfMissed = stop.SellAtMarketIfMissed,
                // Resizing is not a reason to stop trailing.
                TrailAtrMultiple = stop.TrailAtrMultiple,
                Note = $"Auto-shrunk from {stop.StopId}: holding is {heldForShrink:0.##}, less than "
                     + $"the {stop.PlacedQuantity} share(s) already resting under it."
            };
            await repository.SaveProtectiveStopAsync(successor, ct);

            _logger.LogWarning(
                "[ProtectiveStops] {StopId} ({Symbol}): resting stop covers {Placed} but only {Held} "
                + "is held — created {SuccessorId} to shrink coverage to {Ceiling}.",
                stop.StopId, stop.Symbol, stop.PlacedQuantity, heldForShrink, successor.StopId, ceiling);
            await AlertOnceAsync(stop, "shrink-needed", today,
                $"🛡️ **Stop resized down — {stop.Symbol}**\n"
                + $"• The resting stop was covering {stop.PlacedQuantity} share(s), but only "
                + $"{heldForShrink:0.##} is now held\n"
                + $"• A replacement for {ceiling} share(s) will take its place once the venue allows\n"
                + "_The old order stays resting until the replacement is confirmed. What the venue does "
                + "with an oversized stop when it triggers has never been observed here — it may fill "
                + "what is held, or refuse the order outright._");
            return;
        }

        // ── A raise has to settle its predecessor before it can be placed at all ─────────────────
        // The broker sizes every SELL against custody MINUS quantity already committed to resting
        // SELLs, so a predecessor holding the whole position makes the replacement unplaceable — the
        // "make" of make-before-break cannot succeed until the "break" has happened. Deciding that
        // here, rather than discovering it as a placement failure, is what stops a raise retrying
        // forever while the operator is told it succeeded.
        // Seeded with the siblings, then added to by the supersede block below. A predecessor that is
        // ALSO a sibling by this reckoning changes nothing: the Wait case returns before the exclusions
        // are used, RetirePredecessorFirst only runs when its order has already left the book, and the
        // other two add that very number themselves.
        var excluded = new HashSet<string>(siblings, StringComparer.OrdinalIgnoreCase);

        // Orders this pass has CONFIRMED cancelled, which the snapshot above still lists. A separate
        // set from `excluded` because they answer different questions: `excluded` says "not mine", and
        // a sibling's order is not mine yet still commits its shares at the venue; this one says "gone",
        // and only those shares are genuinely free again. Sizing against the wrong one sends orders the
        // broker refuses.
        var cancelled = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (stop.SupersedesStopId is { Length: > 0 } predecessorId)
        {
            var predecessor = allStops.FirstOrDefault(s => s.StopId == predecessorId);

            // Cancelling the old order is only worth the gap it opens if a replacement can actually go
            // out afterwards. If the window is shut, waiting is not merely safer — it is CORRECT: the
            // venue clears the book at the close, so the raise is placed clean next session with
            // nothing cancelled and no gap at all.
            var window = _orderWindow.Evaluate();
            var supersede = ProtectiveStopDecisions.DecideSupersede(
                stop, predecessor, held, resting, replacementWindowAllowed: window.Allowed);

            switch (supersede.Action)
            {
                case SupersedeAction.CancelPredecessorThenPlace when predecessor is not null:
                    if (!await OpenReplacementWindowAsync(
                            repository, stop, predecessor, held, supersede.Reason,
                            retiredThisPass, resting, today, ct))
                        return;
                    // The cancel is CONFIRMED gone, but `resting` is this pass's snapshot and still
                    // lists it. Without excluding it, a raise inside the price-match tolerance would
                    // be skipped as "already protected" by an order that no longer exists — and the
                    // placement below would size against a book that has moved on.
                    if (predecessor.LastOrderNo is { Length: > 0 } gone)
                    {
                        excluded.Add(gone.Trim());
                        cancelled.Add(gone.Trim());
                    }
                    break;

                case SupersedeAction.Wait:
                    // Visible, not LogDebug: "the raise you asked for has not reached the broker" is
                    // precisely the state this whole change exists to stop hiding. Once per stop per
                    // day, because it persists all session by design and re-reporting it every pass is
                    // how a channel becomes noise.
                    _logger.LogInformation(
                        "[ProtectiveStops] {StopId} ({Symbol}): raise to {Trigger} is PENDING — {Why}",
                        stop.StopId, stop.Symbol, stop.StopTrigger, supersede.Reason);
                    if (MarkAlerted(stop, "supersede-pending", today))
                        _activity?.Warn("Stops",
                            $"{stop.Symbol}: the stop raise to {stop.StopTrigger:0.##} has NOT reached "
                            + "the broker yet", supersede.Reason, symbol: stop.Symbol);
                    return;

                case SupersedeAction.RetirePredecessorFirst when predecessor is not null:
                    // Its order is already gone, so there is nothing to cancel and nothing to lose by
                    // retiring it now — and retiring it BEFORE placing is what keeps both rows from
                    // placing an order each next session.
                    if (await repository.TrySetProtectiveStopStateAsync(
                            predecessor.StopId, predecessor.State, "superseded_pending_cancel",
                            $"Superseded by {stop.StopId}; its own order is no longer resting.", ct))
                    {
                        retiredThisPass.Add(predecessor.StopId);
                        await RetireSupersededAsync(
                            repository, predecessor with { State = "superseded_pending_cancel" },
                            resting, ct);
                        _logger.LogInformation(
                            "[ProtectiveStops] {StopId} ({Symbol}): retired predecessor {Predecessor} " +
                            "before placing — {Why}",
                            stop.StopId, stop.Symbol, predecessor.StopId, supersede.Reason);
                    }
                    break;

                case SupersedeAction.Proceed when predecessor?.LastOrderNo is { Length: > 0 } resting1:
                    // Room for both. Exclude the predecessor's order so a small raise is not mistaken
                    // for "already protected at this level" by the price match below.
                    excluded.Add(resting1.Trim());
                    break;
            }
        }

        // Live coverage acts only when On. In Shadow it is still read — against the real book, every pass — and any
        // pass where it would have decided differently is written to the decision log, alerting nobody.
        var decision = ProtectiveStopDecisions.DecidePlacement(
            stop, held, today, resting ?? [], excluded, cancelled,
            rollout == RuleRollout.On ? liveCovered : null);

        if (rollout == RuleRollout.Shadow && liveCovered is not null)
            await LogShadowDisagreementAsync(repository, stop, decision,
                ProtectiveStopDecisions.DecidePlacement(
                    stop, held, today, resting ?? [], excluded, cancelled, liveCovered), ct);

        switch (decision.Action)
        {
            case PlacementAction.Close:
                if (stop.TakeProfitPrice is > 0m)
                {
                    var targetId = stop.TakeProfitArmedId ?? $"{stop.StopId}-tp";
                    await repository.TrySetArmedOrderStateAsync(
                        targetId, "armed", "cancelled",
                        $"The position is gone, so its attached take-profit is no longer actionable: {decision.Reason}",
                        ct: ct);
                }
                await CloseAsync(repository, stop, decision.Reason, ct);
                MarkProtected(stop);   // nothing left to protect
                // The position going to zero usually means the stop fired — an exit the operator did
                // not initiate, and the single most important thing on this worker to hear about.
                await AlertOnceAsync(stop, "closed", today,
                    $"🛡️ **Protection ended — {stop.Symbol}**\n"
                    + $"• {decision.Reason}\n"
                    + $"• The stop at {stop.StopTrigger:0.##} is no longer being managed\n"
                    + "_If the stop executed, the sale itself was reported separately._");
                return;

            case PlacementAction.Skip:
                _logger.LogDebug("[ProtectiveStops] {StopId} ({Symbol}): {Why}",
                    stop.StopId, stop.Symbol, decision.Reason);
                // Covered (by this stop's own order, or one resting at its level) clears an earlier "unprotected";
                // a skip for any other reason — unreadable, ambiguous, no free shares — leaves it as it was.
                if (decision.Reason.StartsWith("Already placed", StringComparison.Ordinal)
                    || decision.Reason.StartsWith($"A stop for {stop.Symbol} is already resting", StringComparison.Ordinal))
                    MarkProtected(stop);
                return;
        }

        // Just after a reopen (owner Q2a): a native stop whose trigger the price has already fallen to or through would
        // trigger the instant it rests — a sale in the first minutes, which the owner does not want unless the fall
        // reaches the catastrophic level. So it waits out the settling minutes; one still above the price goes in now.
        if (await HoldBreachedStopAfterReopenAsync(repository, stop, ct))
        {
            MarkUnprotected(stop, "held after the reopen: the price is at or below the trigger");
            return;
        }

        // Cancelled outside Stockji by the owner (ExternalCancels), or kept off today at their request: not put back
        // until the hold ends. An expired wait is released here, so the stop goes in on this very pass.
        if (ExternalHoldFor(stop.StopId, today) is { } externalHold)
        {
            MarkUnprotected(stop, externalHold.Kind == ExternalCancelHold.OffToday
                ? "kept off today at the owner's request"
                : $"cancelled outside Stockji; put back after {PsxTime.Now(externalHold.UntilUtc):HH:mm} PKT");
            return;
        }

        // Only an ACTING live reading may replace the ledger total; in Off and Shadow the total moves exactly as it did.
        var coveredBefore = stop.LastPlacedSessionDate != today ? 0
            : rollout == RuleRollout.On ? liveCovered ?? stop.PlacedQuantity
            : stop.PlacedQuantity;
        await PlaceNativeStopAsync(repository, stop, decision, today, allStops, resting, retiredThisPass, ct,
            coveredBefore, coverage?.Ledger);
    }

    /// <summary>
    /// True when this stop's native placement must wait out the reopen's settling minutes: the price is at or below its
    /// trigger but not below the catastrophic level, or the price is unknown (the rule re-arms at once only where it is
    /// PROVEN the stop is still above the market). Acts only with halt handling On; in Shadow it records what it would
    /// have held and lets the placement proceed.
    /// </summary>
    private async Task<bool> HoldBreachedStopAfterReopenAsync(
        ITradingRepository repository, ProtectiveStop stop, CancellationToken ct)
    {
        if (_marketPhase?.Current is not { Phase: MarketPhase.ReopenSettling } settling) return false;

        decimal? price = null;
        if (_quotes is not null)
        {
            try
            {
                var quotes = await _quotes.GetQuotesAsync(ct);
                price = quotes.Quotes.TryGetValue(stop.Symbol, out var q) ? q.Current : null;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogDebug(ex, "[ProtectiveStops] Live prices unavailable for the reopen check.");
            }
        }

        // The position's own catastrophic level when its plan sets one (step 9), else trigger × (1 − default %).
        PositionPlan? plan = null;
        if (repository is IPositionPlanStore plans)
        {
            try { plan = await plans.GetPositionPlanAsync(stop.Symbol, ct); }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogDebug(ex, "[ProtectiveStops] The position plan for {Symbol} could not be read.", stop.Symbol);
            }
        }
        var catastrophic = PositionPlans.CatastrophicFor(stop.StopTrigger, plan, _options.Value.ProtectiveStopCatastrophicPercent);
        if (price is { } p && (p > stop.StopTrigger || p < catastrophic)) return false;

        var why = price is { } known
            ? $"{stop.Symbol} trades at {known:0.##}, at or below the {stop.StopTrigger:0.##} trigger but above the "
              + $"{catastrophic:0.##} catastrophic level; a stop placed now would trigger at once, so it waits for the "
              + "settling minutes after the reopen."
            : $"{stop.Symbol}'s price is not known, so it cannot be shown to be above the stop; it waits for the "
              + "settling minutes after the reopen.";

        var firstForThisReopen = MarkAlerted(stop, $"reopen-hold:{settling.SinceUtc:O}",
            DateOnly.FromDateTime(_calendar.GetStatus().PktNow));

        if (_marketPhase.Rollout != RuleRollout.On)
        {
            if (firstForThisReopen)
                await RecordShadowAsync(repository, MarketStateService.Rule, stop.Symbol, stop.StopId,
                    "Place the native stop", "Hold it until the reopen settles", why, ct);
            return false;
        }

        if (firstForThisReopen) _logger.LogWarning("[ProtectiveStops] {StopId}: {Why}", stop.StopId, why);
        return true;
    }

    /// <summary>
    /// The lower-lock queue (plan step 10): a stranded stop on a stock locked at its lower circuit is re-queued AT the
    /// lock, for time priority. Only for a position whose plan opts in; behind <c>LowerLockQueueEnabled</c>, which stays
    /// off until the broker confirms such a sell is accepted during a lock — while off, it writes what it would have done
    /// to the decision log (once per stop per day) and returns false. True when it acted (or is mid-way through acting).
    /// </summary>
    private async Task<bool> QueueAtLowerLockAsync(ITradingRepository repository, ProtectiveStop stop, string orderNo,
        decimal limit, int? remaining, decimal? held, DateOnly today, CancellationToken ct)
    {
        if (repository is not IPositionPlanStore plans || _analytics is null) return false;
        PositionPlan? plan;
        try { plan = await plans.GetPositionPlanAsync(stop.Symbol, ct); }
        catch (Exception ex) when (ex is not OperationCanceledException) { _logger.LogDebug(ex, "[ProtectiveStops] No plan read."); return false; }
        if (plan is not { LowerLockQueue: true }) return false;

        decimal? lowerLock = null, last = null;
        try
        {
            var snapshot = await _analytics.GetMarketSnapshotAsync(forceRefresh: false, allowHandshake: false, ct: ct);
            if (snapshot?.Equities is { } equities && equities.TryGetValue(stop.Symbol.ToUpperInvariant(), out var equity))
                lowerLock = equity.LowerLock;
            if (_quotes is not null && (await _quotes.GetQuotesAsync(ct)).Quotes.TryGetValue(stop.Symbol, out var q)) last = q.Current;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug(ex, "[ProtectiveStops] The lower lock for {Symbol} could not be read.", stop.Symbol);
            return false;
        }

        if (LowerLockQueue.RequeueAt(limit, last, lowerLock) is not { } lockPrice) return false;
        var why = $"{stop.Symbol} is locked at its lower circuit {lockPrice:0.##}; the stop's limit {limit:0.##} rests above it "
                  + "where nobody is buying. Re-queueing the sell at the lock joins the only queue that can trade today.";

        if (!_options.Value.LowerLockQueueEnabled)
        {
            if (MarkAlerted(stop, "lower-lock-shadow", today))
                await RecordShadowAsync(repository, "lower-lock-queue", stop.Symbol, stop.StopId,
                    $"Leave the limit at {limit:0.##}", $"Re-queue at {lockPrice:0.##}", why, ct);
            return false;
        }

        if (held is not { } holding || holding <= 0m) return true;
        var cancelled = await _canceller.CancelOrderAsync(orderNo, ct);
        if (!cancelled.Gone || cancelled.GoneUncancelled) return true;   // unconfirmed, or it traded: the next pass reads it
        await MarkOwnCancelAsync(repository, stop.StopId, orderNo, "stranded", ct);

        var quantity = (int)Math.Min(holding, remaining is > 0 ? remaining.Value : holding);
        var signal = new TradingSignal
        {
            IsSignal = true, Action = "SELL", Symbol = stop.Symbol, Quantity = quantity, OrderType = "LIMIT",
            EntryPrice = lockPrice, Confidence = "HIGH", RawMessage = $"protective-stop-lower-lock:{stop.StopId}"
        };
        var groups = new[] { (IReadOnlyList<TradingSignal>)[signal] };
        var key = $"protective-stop-lower-lock:{stop.StopId}:{today:yyyyMMdd}:{orderNo}";
        var approval = _approvals.Decide(groups, key, new ApprovalContext(null, ApprovalGate.ProtectionSource, stop.OperatorOriginated));
        var result = approval.MayProceed ? await _manager.ExecuteGroupsAsync(groups, key, approval.Authorization, ct) : null;
        var placed = result is { Executed: true } && result.Groups.FirstOrDefault()?.FirstOrDefault() is { Success: true };

        _logger.LogWarning("[ProtectiveStops] {StopId} ({Symbol}): lower-lock re-queue at {Price} {Outcome}.",
            stop.StopId, stop.Symbol, lockPrice, placed ? "placed" : "FAILED: " + (result?.Reason ?? approval.Reason));
        await AlertOnceAsync(stop, placed ? "lower-lock-queued" : "lower-lock-failed", today, placed
            ? $"🔒 **Locked at the lower circuit — {stop.Symbol}**\n• {why}\n• SELL {quantity:N0} queued at {lockPrice:0.##}"
            : $"⚠️ **Lower-lock re-queue failed — {stop.Symbol} is not protected**\n• {result?.Reason ?? approval.Reason}\n_Sell by hand._");
        return true;
    }

    /// <summary>One decision-log row for a rule running in Shadow; failures are logged and never block a pass.</summary>
    private async Task RecordShadowAsync(ITradingRepository repository, string rule, string? symbol, string? subject,
        string current, string shadow, string detail, CancellationToken ct)
    {
        _logger.LogWarning("[ProtectiveStops][Shadow] {Rule}: would {Shadow} where the current rule does {Current}. {Detail}",
            rule, shadow, current, detail);
        if (repository is not IRuleShadowLog log) return;
        try
        {
            await log.RecordRuleShadowDecisionAsync(
                new RuleShadowDecision(DateTime.UtcNow, rule, symbol, subject, current, shadow, detail), ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "[ProtectiveStops][Shadow] The decision log could not be written.");
        }
    }

    /// <summary>
    /// Records that THIS system cancelled one of a stop's orders, so live coverage does not mistake it for an order
    /// that left the book on its own. <c>released</c>: stood down for a reducing sale, and re-placed over what
    /// remains. <c>stranded</c>: cancelled after the price fell through its limit; it keeps counting for the rest
    /// of the session, because re-placing at a trigger the market is already below would trigger, strand and be
    /// cancelled again on every pass — the operator has been told to act instead.
    /// </summary>
    private async Task MarkOwnCancelAsync(
        ITradingRepository repository, string stopId, string? orderNo, string state, CancellationToken ct)
    {
        if (repository is not IProtectiveStopOrderLedger ledger || orderNo is not { Length: > 0 } number) return;
        try
        {
            var today = DateOnly.FromDateTime(_calendar.GetStatus().PktNow);
            var ours = (await ledger.GetProtectiveStopOrdersAsync(today, ct))
                .Where(o => o.StopId == stopId && o.IsOpen
                         && TradingAgent.Reconciliation.OrderIdentity.Matches(o.OrderNo, null, number))
                .Select(o => o with { State = state })
                .ToList();
            await ledger.UpdateProtectiveStopOrdersAsync(ours, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "[ProtectiveStops] {StopId}: could not record cancelling order {OrderNo}.", stopId, number);
        }
    }

    /// <summary>
    /// What one pass needs to judge every stop's orders against the book. Null when there is no order history to
    /// read (a repository without the ledger) or nothing trustworthy to read it against (an unhealthy snapshot).
    /// </summary>
    internal sealed record CoverageInputs(
        IProtectiveStopOrderLedger Ledger,
        IReadOnlyList<ProtectiveStopOrder> Orders,
        IReadOnlyList<BrokerOrderEvent> Events,
        IReadOnlyDictionary<string, string> Renumbered,
        DateTime SnapshotUtc);

    private async Task<CoverageInputs?> ReadCoverageInputsAsync(
        ITradingRepository repository, BrokerReconciliationSnapshot? snapshot, DateOnly today, CancellationToken ct)
    {
        if (repository is not IProtectiveStopOrderLedger ledger || snapshot is not { Healthy: true }) return null;
        try
        {
            var orders = await ledger.GetProtectiveStopOrdersAsync(today, ct);
            var renumbered = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var r in snapshot.OrderRenumberings)
                if (!string.IsNullOrWhiteSpace(r.From) && !string.IsNullOrWhiteSpace(r.To))
                    renumbered[r.From.Trim()] = r.To.Trim();
            return new CoverageInputs(ledger, orders, snapshot.OrderEvents, renumbered, snapshot.CheckedUtc);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Not fatal: every stop falls back to the ledger total, which is what ran before this existed.
            _logger.LogWarning(ex, "[ProtectiveStops] The stop order ledger could not be read; using placed totals.");
            return null;
        }
    }

    /// <summary>
    /// This stop's live coverage for today, or null to keep the ledger's running total — when there is nothing to
    /// read, or when the stop placed today before the order ledger existed (no rows for it), where counting zero
    /// would re-place a stop that may well still be resting.
    /// </summary>
    /// <summary>The rule name the decision log files live-coverage disagreements under.</summary>
    internal const string LiveCoverageRule = "protective-stop.live-coverage";

    /// <summary>
    /// Writes one decision-log row when live coverage (in Shadow) would have decided differently from the rule that
    /// acted. Agreement is not logged: the log is read to find the passes where switching the rule On changes
    /// something, and every quiet pass would bury them.
    /// </summary>
    private async Task LogShadowDisagreementAsync(
        ITradingRepository repository, ProtectiveStop stop, PlacementDecision acted, PlacementDecision shadow,
        CancellationToken ct)
    {
        if (acted.Action == shadow.Action && acted.Quantity == shadow.Quantity) return;

        static string Words(PlacementDecision d) => d.Action == PlacementAction.Place ? $"Place {d.Quantity}" : d.Action.ToString();

        _logger.LogWarning(
            "[ProtectiveStops][Shadow] {StopId} ({Symbol}): live coverage would {Shadow} where the current rule decided "
            + "{Acted}. {Why}", stop.StopId, stop.Symbol, Words(shadow), Words(acted), shadow.Reason);

        if (repository is not IRuleShadowLog log) return;
        try
        {
            await log.RecordRuleShadowDecisionAsync(new RuleShadowDecision(
                DateTime.UtcNow, LiveCoverageRule, stop.Symbol, stop.StopId, Words(acted), Words(shadow),
                $"Live coverage: {shadow.Reason} Current rule: {acted.Reason}"), ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "[ProtectiveStops][Shadow] The decision log could not be written.");
        }
    }

    // ── External cancels (owner, 2026-11-29) ─────────────────────────────────────────────────────

    /// <summary>The hold keeping this stop off the book now, or null. An expired one is dropped.</summary>
    public ExternalCancelHold? ExternalHoldFor(string stopId, DateOnly today)
    {
        if (!_externalHolds.TryGetValue(stopId, out var hold)) return null;
        if (hold.Holds(DateTime.UtcNow, today)) return hold;
        _externalHolds.TryRemove(stopId, out _);
        return null;
    }

    /// <summary>Every hold in force, for the coverage report.</summary>
    /// <summary>
    /// Stops whose order has TRIGGERED and rests unfilled (the stranded detector), with when that was first seen and when
    /// the grace (<see cref="TradingAgentOptions.ProtectiveStopMissedGraceSeconds"/>) runs out and it counts as missed.
    /// Memory only, as the detector's own state is; for the coverage display.
    /// </summary>
    public IReadOnlyDictionary<string, (DateTime SinceUtc, DateTime MissedAtUtc)> Stranded
    {
        get
        {
            var grace = TimeSpan.FromSeconds(Math.Max(0, _options.Value.ProtectiveStopMissedGraceSeconds));
            return _strandedSince.ToDictionary(p => p.Key, p => (p.Value.SinceUtc, p.Value.SinceUtc + grace), StringComparer.Ordinal);
        }
    }

    /// <summary>Whether a missed stop set to sell at market can actually be sold at market (the broker's setting).</summary>
    public bool MarketOrdersAllowed => _brokerConfig?.Current.AllowMarketOrders == true;

    public IReadOnlyDictionary<string, ExternalCancelHold> ExternalHolds
    {
        get
        {
            var today = DateOnly.FromDateTime(_calendar.GetStatus().PktNow);
            return _externalHolds.Values.Where(h => h.Holds(DateTime.UtcNow, today))
                .ToDictionary(h => h.StopId, StringComparer.Ordinal);
        }
    }

    /// <summary>
    /// Sets, or with <paramref name="kind"/> null releases, a stop's hold, and writes it to the decision log (its
    /// durable record). A release asks for a pass now, so the stop goes back in at once.
    /// </summary>
    public async Task<ExternalCancelHold?> SetExternalHoldAsync(ProtectiveStop stop, string? kind, string why,
        CancellationToken ct, int? minutes = null)
    {
        var now = DateTime.UtcNow;
        var today = DateOnly.FromDateTime(_calendar.GetStatus().PktNow);
        ExternalCancelHold? hold = kind switch
        {
            ExternalCancelHold.OffToday => new(stop.StopId, stop.Symbol, kind, DateTime.MaxValue, today, now, why),
            ExternalCancelHold.Wait => new(stop.StopId, stop.Symbol, kind,
                now.AddMinutes(Math.Clamp(minutes ?? _options.Value.ExternalCancelHoldMinutes, 1, 24 * 60)), today, now, why),
            _ => null
        };
        if (hold is null) _externalHolds.TryRemove(stop.StopId, out _);
        else _externalHolds[stop.StopId] = hold;

        await RecordExternalAsync(stop, "hold", ExternalCancels.Describe(hold), why, ct);
        if (hold is null) TriggerSoon();
        return hold;
    }

    /// <summary>
    /// Who took this order off the book (ExternalCancels.Classify): the current sitting's start from the calendar, the
    /// market phase, and the other stop orders that left within the burst window. A burst also releases the waits it
    /// overtook, since the first order of a halt is read as a single cancel until the second arrives.
    /// </summary>
    private DepartureCall ClassifyDeparture(ProtectiveStop stop, OrderSighting departed)
    {
        var now = DateTime.UtcNow;
        var window = TimeSpan.FromSeconds(Math.Max(1, _options.Value.ExternalCancelBurstSeconds));
        int others;
        List<string> overtaken;
        lock (_recentDepartures)
        {
            _recentDepartures.RemoveAll(d => now - d.Utc > window);
            others = _recentDepartures.Count(d => d.StopId != stop.StopId);
            overtaken = _recentDepartures.Where(d => d.StopId != stop.StopId).Select(d => d.StopId).ToList();
            _recentDepartures.Add((now, stop.StopId));
        }

        var status = _calendar.GetStatus();
        var sittingStart = ExternalCancels.SittingStartUtc(
            _calendar.SessionsOn(DateOnly.FromDateTime(status.PktNow)), status.PktNow);
        var disturbed = _marketPhase?.Current is { Phase: MarketPhase.Halted or MarketPhase.ReopenSettling };
        var call = ExternalCancels.Classify(departed, sittingStart, disturbed, others);

        if (others > 0)
            foreach (var id in overtaken)
                if (_externalHolds.TryGetValue(id, out var held) && held.Kind == ExternalCancelHold.Wait
                    && now - held.SetUtc <= window && _externalHolds.TryRemove(id, out _))
                {
                    _logger.LogWarning("[ProtectiveStops] {StopId}: its hold is released — {Why}", id, call.Why);
                    TriggerSoon();
                }
        return call;
    }

    /// <summary>Today's holds from the decision log, once a day (and after a restart).</summary>
    private async Task RestoreExternalHoldsAsync(ITradingRepository repository, DateOnly today, CancellationToken ct)
    {
        if (_holdsRestoredFor == today || repository is not IRuleShadowLog log) return;
        try
        {
            var since = TimeZoneInfo.ConvertTimeToUtc(today.ToDateTime(TimeOnly.MinValue), PsxTime.Zone);
            var restored = ExternalCancels.Restore(await log.GetRuleShadowDecisionsAsync(since, ExternalCancels.Rule, ct),
                today, DateTime.UtcNow);
            _externalHolds.Clear();
            foreach (var (id, hold) in restored) _externalHolds[id] = hold;
            _holdsRestoredFor = today;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "[ProtectiveStops] External-cancel holds could not be restored; none are in force.");
        }
    }

    private async Task RecordExternalAsync(ProtectiveStop stop, string current, string decided, string detail,
        CancellationToken ct)
    {
        try
        {
            using var scope = _scopes.CreateScope();
            if (scope.ServiceProvider.GetRequiredService<ITradingRepository>() is IRuleShadowLog log)
                await log.RecordRuleShadowDecisionAsync(new RuleShadowDecision(DateTime.UtcNow, ExternalCancels.Rule,
                    stop.Symbol, stop.StopId, current, decided, detail), ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "[ProtectiveStops] The external-cancel decision could not be logged.");
        }
    }

    /// <param name="acting">False in Shadow: the reading is computed and its order sightings kept (the two-snapshot
    /// rule needs them), but nobody is alerted and the activity feed is not told a stop is being re-placed — it is
    /// not.</param>
    private async Task<int?> ReadLiveCoverageAsync(
        ProtectiveStop stop, IReadOnlyList<RestingOrder>? resting, DateOnly today,
        CoverageInputs? coverage, bool acting, CancellationToken ct)
    {
        if (coverage is null || resting is null || stop.LastPlacedSessionDate != today) return null;
        var mine = coverage.Orders.Where(o => o.StopId == stop.StopId && o.SessionDate == today).ToList();
        if (mine.Count == 0) return null;

        var options = _options.Value;
        var reading = ProtectiveStopDecisions.LiveCoverage(
            stop, mine, resting, coverage.Events, coverage.SnapshotUtc, today,
            TimeSpan.FromSeconds(Math.Max(0, options.ProtectiveStopPropagationSeconds)),
            TimeSpan.FromSeconds(Math.Max(0, options.ProtectiveStopAbsenceConfirmSeconds)),
            coverage.Renumbered);

        // Write back only what changed: an order first missed, seen again, or now known gone.
        var changed = new List<ProtectiveStopOrder>();
        foreach (var s in reading.Sightings)
        {
            // A row already settled (released, cancelled, gone) keeps its state unless the book shows it again.
            if (!s.Order.IsOpen && s.Presence != OrderPresence.Resting) continue;
            var updated = s.Presence switch
            {
                OrderPresence.Resting => s.Order with { State = "resting", FirstAbsentUtc = null, LastSeenUtc = coverage.SnapshotUtc },
                OrderPresence.AbsentOnce => s.Order with { FirstAbsentUtc = s.Order.FirstAbsentUtc ?? coverage.SnapshotUtc },
                OrderPresence.Cancelled => s.Order with { State = "cancelled" },
                OrderPresence.Filled => s.Order with { State = "filled" },
                OrderPresence.Gone => s.Order with { State = "gone" },
                _ => s.Order
            };
            if (updated != s.Order) changed.Add(updated);
        }

        foreach (var departed in reading.Departed)
        {
            var call = ClassifyDeparture(stop, departed);
            if (!acting)
            {
                _logger.LogWarning(
                    "[ProtectiveStops][Shadow] {StopId} ({Symbol}): its order {OrderNo} left the book — {Why}",
                    stop.StopId, stop.Symbol, departed.Order.OrderNo, departed.Reason);
                // What the external-cancel rule would have done, for the trial's decision log.
                await RecordExternalAsync(stop, "re-place now (live coverage in Shadow)",
                    call.Cause == DepartureCause.Owner ? $"hold {_options.Value.ExternalCancelHoldMinutes} min" : "re-place now",
                    $"{(call.Cause == DepartureCause.Owner ? "The owner's cancel" : "The venue's")}: {call.Why}. {departed.Reason}", ct);
                continue;
            }

            if (call.Cause == DepartureCause.Owner)
            {
                var hold = await SetExternalHoldAsync(stop, ExternalCancelHold.Wait, $"{call.Why}. {departed.Reason}", ct);
                var back = PsxTime.Now(hold!.UntilUtc);
                _logger.LogWarning(
                    "[ProtectiveStops] {StopId} ({Symbol}): its order {OrderNo} was cancelled OUTSIDE Stockji — {Why} "
                    + "Kept off until {Back:HH:mm} PKT so a sale by hand can go through.",
                    stop.StopId, stop.Symbol, departed.Order.OrderNo, call.Why, back);
                _activity?.Warn("Stops",
                    $"{stop.Symbol}: the stop was cancelled outside Stockji — back at {back:HH:mm}",
                    departed.Reason, symbol: stop.Symbol);
                await AlertOnceAsync(stop, $"external-cancel:{departed.Order.OrderNo}", today,
                    $"🛡️ **Stop cancelled outside Stockji — {stop.Symbol}**\n"
                    + $"• Order {departed.Order.OrderNo} for {departed.Order.Quantity:N0} share(s) at {stop.StopTrigger:0.##} "
                    + "was cancelled, not by Stockji, a halt or the break\n"
                    + $"• It comes back at about {back:HH:mm} PKT for what you still hold\n"
                    + "_Under the holding's Stops: Put it back now, Keep it off today, or Disarm._");
                continue;
            }

            _logger.LogWarning(
                "[ProtectiveStops] {StopId} ({Symbol}): its order {OrderNo} for {Qty} share(s) LEFT THE BOOK mid-session "
                + "— {Why} It no longer protects anything, so the stop is re-placed for what it covered.",
                stop.StopId, stop.Symbol, departed.Order.OrderNo, departed.Order.Quantity, departed.Reason);
            _activity?.Warn("Stops",
                $"{stop.Symbol}: the stop order {departed.Order.OrderNo} left the book — re-placing it",
                departed.Reason, symbol: stop.Symbol);
            await AlertOnceAsync(stop, "left-book", today,
                $"🛡️ **Stop order gone — {stop.Symbol}**\n"
                + $"• Order {departed.Order.OrderNo} for {departed.Order.Quantity:N0} share(s) at "
                + $"{stop.StopTrigger:0.##} is no longer at the broker\n"
                + $"• {departed.Reason}\n"
                + $"• Not your cancel: {call.Why}\n"
                + "_It is being placed again; you will hear if that fails._");
        }

        try { await coverage.Ledger.UpdateProtectiveStopOrdersAsync(changed, ct); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // The reading is still right for this pass; only the "first missed" time is lost, which can delay a
            // re-place by one confirmation period and never cause one.
            _logger.LogWarning(ex, "[ProtectiveStops] {StopId}: order sightings could not be saved.", stop.StopId);
        }

        return reading.Covered;
    }

    /// <summary>
    /// Wires <see cref="StopReplacement"/> to this worker's real repository, canceller and retirement
    /// path, and reports whatever it concluded. The sequencing rules, and the reasons for them, live in
    /// that class so they can be tested without standing up a <see cref="TradingManager"/>.
    /// </summary>
    /// <returns>True when the caller should go on to place the replacement this pass.</returns>
    private async Task<bool> OpenReplacementWindowAsync(
        ITradingRepository repository,
        ProtectiveStop successor,
        ProtectiveStop predecessor,
        decimal? held,
        string why,
        HashSet<string> retiredThisPass,
        IReadOnlyList<RestingOrder>? resting,
        DateOnly today,
        CancellationToken ct)
    {
        if (predecessor.LastOrderNo is { Length: > 0 } about)
            _logger.LogWarning(
                "[ProtectiveStops] {StopId} ({Symbol}): cancelling predecessor order {OrderNo} to make "
                + "room for the raise to {Trigger}. {Why}",
                successor.StopId, successor.Symbol, about, successor.StopTrigger, why);

        var ports = new StopReplacementPorts(
            ArmCoverAsync: (stop, quantity, token) => ArmBackstopAsync(repository, stop, quantity, token),

            ReloadStopAsync: async (stopId, token) =>
                (await repository.GetProtectiveStopsAsync(openOnly: true, token))
                    .FirstOrDefault(s => s.StopId == stopId),

            CancelOrderAsync: (orderNo, token) => _canceller.CancelOrderAsync(orderNo, token),

            RetirePredecessorAsync: async (stop, reason, token) =>
            {
                if (!await repository.TrySetProtectiveStopStateAsync(
                        stop.StopId, stop.State, "superseded_pending_cancel", reason, token))
                    return false;

                retiredThisPass.Add(stop.StopId);

                // `resting` is this pass's snapshot, taken BEFORE the cancel, so it still lists the
                // order we have just PROVEN gone. Handing it over unfiltered makes RetireSupersededAsync
                // miss its "already absent from the book" shortcut and cancel the same order a second
                // time — which fails, because it no longer exists, leaving the row stuck in
                // superseded_pending_cancel and warning that a cancel could not be confirmed on an
                // operation that in fact succeeded. Found by the live host run, 2026-08-28.
                var bookWithoutIt = resting
                    ?.Where(r => !r.Is(stop.LastOrderNo))
                    .ToList();

                await RetireSupersededAsync(
                    repository, stop with { State = "superseded_pending_cancel" }, bookWithoutIt, token);
                return true;
            },

            // Both sides are named so the outgoing order can be found in a broker terminal by its own
            // number. StopReplacement decides WHEN these fire — before anything is cancelled, and
            // exactly once more with the outcome — because that ordering is the guarantee, and keeping
            // it inside the sequence is what lets it be tested without a broker.
            AnnounceAsync: async (planned, result, token) =>
            {
                var plan = new StopReplacementPlan(
                    successor.Symbol,
                    Outgoing: new(predecessor.StopTrigger, predecessor.StopLimit,
                        predecessor.DesiredQuantity, predecessor.LastOrderNo),
                    Incoming: new(successor.StopTrigger, successor.StopLimit,
                        successor.DesiredQuantity, null),
                    Reason: why);

                if (planned)
                    await NotifyReplacementAsync(
                        o => o.ReplacementPlannedAsync(plan, token), successor, "planned");
                else
                    await NotifyReplacementAsync(
                        o => o.ReplacementResolvedAsync(
                            plan,
                            result!.Outcome == StopReplacementOutcome.PlaceReplacement,
                            result.Reason, token),
                        successor, "resolved");
            });

        var result = await StopReplacement.OpenWindowAsync(
            successor, predecessor, held, why, ports, ct);

        if (result.Outcome == StopReplacementOutcome.PlaceReplacement)
        {
            _activity?.Info("Stops",
                $"{successor.Symbol}: room made for the stop raise to {successor.StopTrigger:0.##}",
                result.Reason, symbol: successor.Symbol);
            return true;
        }

        // Held. The old order is still resting, so the position is no less protected than before — but
        // the operator asked for a raise that has not happened, and that must be visible.
        _logger.LogWarning(
            "[ProtectiveStops] {StopId} ({Symbol}): the raise to {Trigger} did NOT proceed — {Why}",
            successor.StopId, successor.Symbol, successor.StopTrigger, result.Reason);

        var key = result.CancelAttempted ? "replacement-cancel-unverified" : "replacement-no-cover";
        if (MarkAlerted(successor, key, today))
            _activity?.Warn("Stops",
                $"{successor.Symbol}: the stop raise to {successor.StopTrigger:0.##} has not reached the "
                + "broker", result.Reason, symbol: successor.Symbol);

        return false;
    }

    /// <summary>
    /// Runs one notification across every registered observer, and refuses to let any of them affect
    /// the replacement.
    ///
    /// <para>
    /// A stop raise must not be delayed, let alone prevented, because a channel is slow or an edition's
    /// formatter threw. Each observer gets a bounded slice of time and its own try/catch; a failure is
    /// logged and the sequence continues. Observers are told in registration order and are not run
    /// concurrently, so a single edition's messages arrive in the order they were generated.
    /// </para>
    /// </summary>
    private async Task NotifyReplacementAsync(
        Func<IStopReplacementObserver, Task> notify, ProtectiveStop stop, string stage)
    {
        if (_replacementObservers.Count == 0) return;

        foreach (var observer in _replacementObservers)
        {
            try
            {
                await notify(observer).WaitAsync(IStopReplacementObserver.Budget);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex,
                    "[ProtectiveStops] {StopId} ({Symbol}): the {Stage} replacement notification failed "
                    + "in {Observer}; the replacement itself is unaffected.",
                    stop.StopId, stop.Symbol, stage, observer.GetType().Name);
            }
        }
    }

    /// <summary>
    /// Sends the native Stop Loss SELL.
    ///
    /// <para>
    /// It goes through <see cref="ApprovalGate"/> like any other unattended submission. A hosted
    /// worker placing real orders must not be the one path that quietly bypasses
    /// <c>ApprovalRequired</c>, and a refusal here leaves the stop active so the next session can try
    /// again rather than consuming the intent.
    /// </para>
    /// </summary>
    private async Task PlaceNativeStopAsync(
        ITradingRepository repository,
        ProtectiveStop stop,
        PlacementDecision decision,
        DateOnly today,
        IReadOnlyList<ProtectiveStop> allStops,
        IReadOnlyList<RestingOrder>? resting,
        HashSet<string> retiredThisPass,
        CancellationToken ct,
        int coveredBefore = 0,
        IProtectiveStopOrderLedger? ledger = null)
    {
        // Protective stops set to Alert or Ask (owner, 2026-11-30): nothing goes to the broker. The local backstop is
        // the watcher, and the monitor tells the owner, or asks, at its trigger instead of selling
        // (ProtectiveStopTriggerHandler). Reported as unprotected, because at the broker it is.
        if (ProtectiveStopActionSetting.Of(_stopAction) is not ProtectiveStopAction.Place and var watchOnly)
        {
            await ArmBackstopAsync(repository, stop, decision.Quantity, ct);
            var how = watchOnly == ProtectiveStopAction.Alert ? "Alert me" : "Ask me";
            MarkUnprotected(stop, $"protective stops are set to {how}: watched here, nothing at the broker");
            if (MarkAlerted(stop, "watch-only", today))
            {
                _logger.LogWarning(
                    "[ProtectiveStops] {StopId} ({Symbol}): stops are set to {How}, so nothing is placed at the broker; "
                    + "the price is watched here at {Trigger} for {Qty} share(s).",
                    stop.StopId, stop.Symbol, how, stop.StopTrigger, decision.Quantity);
                _activity?.Info("Stops",
                    $"{stop.Symbol}: watched at {stop.StopTrigger:0.##}, nothing at the broker ({how})",
                    "At the stop you are told, or asked, instead of the shares being sold. This works only while the "
                    + "agent runs.", symbol: stop.Symbol);
            }
            return;
        }

        // The broker last refused on TIMING — typically a board that is not accepting orders — so
        // attempting now would collect the identical refusal. The stop's intent is untouched and the
        // position is no less covered than it was a second ago; this only stops the worker from arguing
        // with a broker that has already said "not yet".
        if (DateTime.UtcNow < _placementsBlockedUntilUtc)
        {
            MarkUnprotected(stop, "waiting out the broker's refusal on timing");
            var waitFor = _placementsBlockedUntilUtc - DateTime.UtcNow;
            _logger.LogInformation(
                "[ProtectiveStops] {StopId} ({Symbol}): holding off — the broker refused the last "
                + "placement on timing, and will refuse the next one the same way. {Wait:mm\\:ss} to go.",
                stop.StopId, stop.Symbol, waitFor);

            if (MarkAlerted(stop, "transient-backoff", today))
                _activity?.Warn("Stops",
                    $"{stop.Symbol}: waiting {waitFor.TotalMinutes:0} min before retrying the stop",
                    "The broker refused the last placement on timing rather than on the order itself — "
                    + "usually a board that is not accepting orders. Retrying now would collect the same "
                    + "refusal, so the worker backs off. The position is covered by the local backstop "
                    + "meanwhile.", symbol: stop.Symbol);
            return;
        }

        // The broker last refused THIS order on its own merits, not on timing. Re-sending the identical
        // order on the next 3-minute pass collects the identical refusal and spends another of the
        // account's order sequence numbers doing it. See _rejectedStopBackoff for the live incident.
        //
        // Scoped to this stop and this exact order: every other position's stop is unaffected, and a
        // changed trigger, limit or quantity is a different order that retries immediately.
        var placementKey = PlacementKey(stop, decision.Quantity);
        if (_rejectedStopBackoff.TryGetValue(placementKey, out var rejected)
            && DateTime.UtcNow < rejected.UntilUtc)
        {
            MarkUnprotected(stop, "waiting out the broker's refusal of this stop");
            var waitFor = rejected.UntilUtc - DateTime.UtcNow;
            _logger.LogInformation(
                "[ProtectiveStops] {StopId} ({Symbol}): holding off — the broker refused this exact "
                + "stop and the refusal was not about timing. {Wait:mm\\:ss} to go; the position is on "
                + "the local backstop meanwhile.",
                stop.StopId, stop.Symbol, waitFor);
            return;
        }

        var signal = new TradingSignal
        {
            IsSignal   = true,
            Action     = "SELL",
            Symbol     = stop.Symbol,
            Quantity   = decision.Quantity,
            OrderType  = "STOPLOSS",
            EntryPrice = stop.StopTrigger,
            LimitPrice = stop.StopLimit,
            Confidence = "HIGH",
            RawMessage = $"protective-stop:{stop.StopId}"
        };

        var groups = new[] { (IReadOnlyList<TradingSignal>)[signal] };
        var key    = PlacementSourceKey(stop, today, decision.Quantity);

        var approval = _approvals.Decide(
            groups, key, new ApprovalContext(null, "protective-stop", stop.OperatorOriginated));
        if (!approval.MayProceed)
        {
            MarkUnprotected(stop, "not authorised: " + approval.Reason);
            _logger.LogWarning(
                "[ProtectiveStops] {StopId} ({Symbol}) needs a stop placed but was NOT authorised: "
                + "{Reason}. The position is UNPROTECTED at the broker.",
                stop.StopId, stop.Symbol, approval.Reason);
            _activity?.Error("Stops",
                $"{stop.Symbol}: stop not authorised, so nothing is resting at the broker",
                approval.Reason, symbol: stop.Symbol);

            await AlertOnceAsync(stop, "unauthorised", today,
                $"🛡️ **Stop NOT placed — {stop.Symbol} is unprotected**\n"
                + $"• SELL {decision.Quantity:N0} {stop.Symbol} at {stop.StopTrigger:0.##} was not authorised\n"
                + $"• {approval.Reason}\n"
                + "_Nothing is resting at the broker. Place it manually, or fix the approval mode._");
            return;
        }

        // Timed because the gap between the VENUE's timestamp on an order and this method's own "PLACED"
        // line has been measured at ~78s twice (2026-09-01: QTECH accepted 09:30:43 logged 09:32:02,
        // PAEL accepted 11:10:20 logged 11:11:38) and nobody could say where it went. It is NOT clock
        // skew — the agent host is within a second of the venue, verified against the order socket's own
        // heartbeat. The broker call itself is bounded well below that, so the remainder is in this
        // pipeline: risk engine, order window, idempotency, reconciliation, ledger and audit. Reported
        // rather than guessed at.
        var submissionClock = System.Diagnostics.Stopwatch.StartNew();
        var result = await _manager.ExecuteGroupsAsync(groups, key, approval.Authorization, ct);

        // A replay of an order that has since left the book is history, not this placement (StaleReplayOrderNo).
        // Bounded: each round names the order it follows, so a stop stood down twice in a day takes two.
        for (var round = 0; round < 5 && StaleReplayOrderNo(result, stop.Symbol, resting) is { } gone; round++)
        {
            _logger.LogWarning(
                "[ProtectiveStops] {StopId} ({Symbol}): the placement was answered with order {Gone} from earlier today, "
                + "which is no longer in the book (the stop was stood down since). Placing a new order.",
                stop.StopId, stop.Symbol, gone);
            key = $"{key}:after:{gone}";
            var again = _approvals.Decide(
                groups, key, new ApprovalContext(null, "protective-stop", stop.OperatorOriginated));
            if (!again.MayProceed)
            {
                result = result with
                {
                    Executed = false, IsReplay = false, Groups = [],
                    Reason = $"The re-placement after order {gone} left the book was not authorised: {again.Reason}"
                };
                break;
            }
            result = await _manager.ExecuteGroupsAsync(groups, key, again.Authorization, ct);
        }
        submissionClock.Stop();
        var order  = result.Groups.FirstOrDefault()?.FirstOrDefault();

        if (result.Executed && order is { Success: true })
        {
            // Something got through, so whatever the broker was holding has cleared.
            _placementsBlockedUntilUtc = DateTime.MinValue;
            _transientBackoff = TimeSpan.Zero;
            _rejectedStopBackoff.Remove(PlacementKey(stop, decision.Quantity));

            // What was SUBMITTED, not what was asked for. Core sizes a SELL down to the free quantity
            // at the execution boundary, so recording the requested figure would credit the stop with
            // coverage that never reached the broker — and DecidePlacement would then see no shortfall
            // and never top it up. Matters most right after a release, where the free quantity is
            // deliberately smaller than the intent.
            var actuallyPlaced = order.Quantity is > 0 ? order.Quantity.Value : decision.Quantity;
            if (actuallyPlaced != decision.Quantity)
                _logger.LogWarning(
                    "[ProtectiveStops] {StopId} ({Symbol}): asked for {Asked} share(s) but only {Placed} "
                    + "were submitted — the rest of the position is not covered by this order.",
                    stop.StopId, stop.Symbol, decision.Quantity, actuallyPlaced);

            // With the order ledger, coverage becomes what still covered before this order plus what it placed —
            // never the old running total plus it, which would count an order that already left the book (the
            // reason for this placement) alongside the one replacing it. Without the ledger, as before.
            if (ledger is not null)
                await ledger.RecordProtectiveStopOrderAsync(
                    new ProtectiveStopOrder(stop.StopId, today,
                        string.IsNullOrWhiteSpace(order.OrderId) ? null : order.OrderId.Trim(),
                        actuallyPlaced, DateTime.UtcNow),
                    coveredBefore + actuallyPlaced, ct);
            else
                await repository.RecordProtectiveStopPlacementAsync(
                    stop.StopId, today, actuallyPlaced, order.OrderId, ct);
            _realerted.Remove(stop.StopId);
            MarkProtected(stop);
            // The ORDER NUMBER belongs in this line. At AHL a stop is assigned a short
            // connection-scoped number whose whole uniqueness is a sequence read at login, and a
            // sequence read pre-open is not the account's — so a reused number is a real event, and
            // the ledger qualifies one as {orderNo}#{clientOrderId} rather than throwing. Without the
            // number here, the log cannot tell you which order a stop became, and a collision is
            // invisible in the one place an operator looks first.
            //
            // And ACTUALLY-PLACED, not requested: core sizes a SELL down to the free quantity at the
            // execution boundary, so printing the requested figure claims coverage that never reached
            // the broker — the same trap the comment above guards the DB write against.
            _logger.LogWarning(
                "[ProtectiveStops] {StopId}: native stop PLACED — SELL {Qty} {Symbol} "
                + "trigger {Trigger} limit {Limit} as order {OrderNo}, submission took {ElapsedMs}ms. "
                + "{Why}",
                stop.StopId, actuallyPlaced, stop.Symbol, stop.StopTrigger, stop.StopLimit,
                string.IsNullOrWhiteSpace(order.OrderId) ? "(no number returned)" : order.OrderId,
                submissionClock.ElapsedMilliseconds, decision.Reason);
            _activity?.Info("Stops",
                $"{stop.Symbol}: stop placed at the broker — SELL {actuallyPlaced:N0} "
                + $"trigger {stop.StopTrigger:0.##} limit {stop.StopLimit:0.##}", symbol: stop.Symbol);

            // This row supersedes an earlier stop (a break-even lift, an ATR trail) — and this is the
            // exact moment its replacement was confirmed live. Only NOW does the predecessor move
            // toward retirement; see ProtectiveStop.SupersedesStopId and RetireSupersededAsync for why
            // this ordering — never the reverse — is what guarantees the position is never briefly
            // covered by zero stops.
            if (stop.SupersedesStopId is { Length: > 0 } supersededId)
            {
                var predecessor = allStops.FirstOrDefault(s => s.StopId == supersededId);
                if (predecessor is not null)
                {
                    var transitioned = await repository.TrySetProtectiveStopStateAsync(
                        predecessor.StopId, "active", "superseded_pending_cancel",
                        $"Superseded by {stop.StopId} (new trigger {stop.StopTrigger}), now confirmed " +
                        "resting at the broker.", ct);
                    if (transitioned)
                    {
                        // The predecessor's entry in this pass's `stops` snapshot is now stale (still
                        // shows "active" in memory) — mark it so the main loop's later pass over that
                        // snapshot skips it instead of re-running MaintainAsync on a row already headed
                        // for retirement.
                        retiredThisPass.Add(predecessor.StopId);
                        await RetireSupersededAsync(
                            repository, predecessor with { State = "superseded_pending_cancel" },
                            resting, ct);
                    }
                }
            }
            return;
        }

        // A rejection about TIMING will be repeated identically until whatever caused it clears —
        // CONFIRMED 2026-08-28 from a capture of AHL's own desktop client, whose orders were refused the
        // same way while the venue had just announced the REG board was in Break. So back off, doubling,
        // rather than re-asking a closed venue every 60 seconds and alerting each time. Account-wide
        // rather than per stop, because the broker states it account-wide.
        //
        // (An earlier version of this comment claimed each attempt RE-ARMED the condition and that the
        // retry loop was holding itself out. The timings fitted; the capture disproved it. The back-off
        // is unchanged — it was right for the wrong reason.)
        if (order is { TransientRejection: true })
        {
            _transientBackoff = _transientBackoff == TimeSpan.Zero
                ? TimeSpan.FromMinutes(5)
                : TimeSpan.FromTicks(Math.Min(_transientBackoff.Ticks * 2, TimeSpan.FromMinutes(30).Ticks));
            _placementsBlockedUntilUtc = DateTime.UtcNow + _transientBackoff;

            // Local time, because every other line in this log is local and an operator reading a
            // stop-placement failure should not have to convert timezones to work out when it retries.
            _logger.LogWarning(
                "[ProtectiveStops] {StopId} ({Symbol}): the broker refused on TIMING — {Reason} "
                + "Pausing placements for {Backoff} (until {Until:HH:mm:ss} local); retrying sooner is "
                + "what keeps this condition alive.",
                stop.StopId, stop.Symbol, order.Message, _transientBackoff,
                _placementsBlockedUntilUtc.ToLocalTime());
        }
        else
        {
            // A refusal about THIS order rather than about the venue. Back off on this stop alone —
            // see _rejectedStopBackoff for why it must not be account-wide, and for the ATRL incident
            // that ran six identical refused orders through the broker in fifteen minutes.
            //
            // This is the else of the transient branch rather than a test of its own, deliberately:
            // every refusal now carries a delay, so a wording nobody has classified costs a slower
            // retry instead of an unbounded loop. Nothing is abandoned either way.
            var delay = _rejectedStopBackoff.TryGetValue(placementKey, out var previous)
                ? TimeSpan.FromTicks(Math.Min(previous.Delay.Ticks * 2, TimeSpan.FromMinutes(30).Ticks))
                : TimeSpan.FromMinutes(1);
            _rejectedStopBackoff[placementKey] = (DateTime.UtcNow + delay, delay);

            _logger.LogWarning(
                "[ProtectiveStops] {StopId} ({Symbol}): the broker refused this stop on the ORDER, not "
                + "on timing — {Reason} Next attempt in {Backoff} (at {Until:HH:mm:ss} local). Other "
                + "symbols' stops are unaffected.",
                stop.StopId, stop.Symbol, order?.Message ?? result.Reason, delay,
                (DateTime.UtcNow + delay).ToLocalTime());
        }

        // Not placed. The intent stays active so a later pass retries; the position is meanwhile
        // covered only by the local backstop, and only while this process is running.
        //
        // ONCE PER STOP PER DAY, not once per pass. This is an ERROR and an activity row saying the
        // position is unprotected at the broker, and the ATRL incident emitted six of each for one
        // stop — the loudest line in the log repeating itself is how the rest of it stops being read.
        // The backoff above already logs each individual refusal at Warn with its retry time, so
        // nothing is lost; MarkAlerted is the same once-a-day gate AlertOnceAsync uses just below.
        if (MarkAlerted(stop, "placement-failed-detail", today))
        {
            _logger.LogError(
                "[ProtectiveStops] {StopId} ({Symbol}): the native stop was NOT placed — {Reason}. "
                + "The position is protected only by the local backstop until this succeeds.",
                stop.StopId, stop.Symbol, order?.Message ?? result.Reason);
            _activity?.Error("Stops",
                $"{stop.Symbol}: the stop was NOT placed — the position is unprotected at the broker",
                order?.Message ?? result.Reason, symbol: stop.Symbol);
        }

        MarkUnprotected(stop, "refused by the broker: " + (order?.Message ?? result.Reason));
        await AlertWhileUnprotectedAsync(stop, "placement-failed", today,
            $"🛡️ **Stop rejected by the broker — {stop.Symbol}**\n"
            + $"• SELL {decision.Quantity:N0} {stop.Symbol} at {stop.StopTrigger:0.##} was refused\n"
            + $"• {order?.Message ?? result.Reason}\n"
            + "_Retrying on a widening delay. Until it succeeds the position is covered only by the "
            + "local backstop, which needs AgentFox running._");
    }

    /// <summary>
    /// The execution boundary's source key for one native placement.
    ///
    /// <para>
    /// <b>It names the order this one follows.</b> The boundary deduplicates on source + request, so a key
    /// of stop, session and quantity alone would treat a second placement of the same size on the same day
    /// as the first one asked again, and replay it. That second placement is real whenever the first left
    /// the book mid-session — a halt that cancels everything is the case it exists for. Naming the last
    /// order placed TODAY makes each successive placement its own instruction, while the same pass asked
    /// twice (nothing new placed in between) still produces the same key and is still deduplicated. A
    /// refusal needs no part in this: the boundary retries a refused key as a numbered attempt.
    /// </para>
    /// </summary>
    internal static string PlacementSourceKey(ProtectiveStop stop, DateOnly today, int quantity) =>
        $"protective-stop:{stop.StopId}:{today:yyyyMMdd}:{quantity}:"
        + (stop.LastPlacedSessionDate == today && stop.LastOrderNo is { Length: > 0 } previous
            ? $"after:{previous.Trim()}"
            : "first");

    /// <summary>
    /// The order number a placement REPLAYED when that order is no longer in the book, or null.
    ///
    /// <para>
    /// <b>Why a replay can be stale.</b> <see cref="PlacementSourceKey"/> names the last order placed today, and
    /// that record is cleared whenever the stop's order is cancelled on purpose — a release for a sell is the
    /// common case. A stop re-placed afterwards for the same quantity therefore asks the same key as this morning's
    /// placement, and the boundary answers with that placement's result: an order that was cancelled. Measured by
    /// <c>AStopStoodDownForASellThatNeverHappenedIsPlacedAgainTheSameDay</c>: the worker logged "PLACED as order
    /// 0411XK1" for the cancelled order and the position stayed bare.
    /// </para>
    ///
    /// <para>
    /// <b>Why a replay is not simply refused.</b> It is also the crash case the key exists for: the broker took the
    /// order and the process died before the stop recorded it. Then the replayed order IS resting, and placing again
    /// would put two stops over one holding. So the book decides: resting means the replay is the truth; absent
    /// means it is history. An unreadable book decides nothing, so the replay stands — the safe side, since it can
    /// only leave a stop unplaced for a pass, never place a second one.
    /// </para>
    /// </summary>
    internal static string? StaleReplayOrderNo(
        TradingExecutionResult result, string symbol, IReadOnlyList<RestingOrder>? resting)
    {
        if (!result.IsReplay || resting is null) return null;
        if (result.Groups.FirstOrDefault()?.FirstOrDefault() is not { Success: true, OrderId: { Length: > 0 } orderNo })
            return null;
        return resting.Any(r => r.Symbol.Equals(symbol, StringComparison.OrdinalIgnoreCase) && r.Is(orderNo))
            ? null
            : orderNo.Trim();
    }

    // ── Supersession ────────────────────────────────────────────────────────────

    /// <summary>
    /// Retires a stop that has already lost its place to a newer one — cancels its native order at the
    /// broker if it still has one resting, then closes the row. Never the other way around.
    ///
    /// <para>
    /// <b>Reached from two paths, deliberately.</b> <see cref="PlaceNativeStopAsync"/> calls this the
    /// moment a replacement is confirmed live, for low latency. The per-pass sweep in
    /// <see cref="RunPassCoreAsync"/> calls it for every row still in this state, which is what makes a
    /// failed or unconfirmed cancel — a network error, a crash mid-call, anything — self-heal: the row
    /// stays <c>superseded_pending_cancel</c> in the durable ledger rather than in memory, so the very
    /// next pass (periodic, or the next <see cref="TriggerSoon"/>) picks up exactly where it left off.
    /// </para>
    ///
    /// <para>
    /// <b>The failure mode this exists to avoid is zero stops resting, never two.</b> If the cancel
    /// cannot be verified, the row is left exactly as it is — <c>superseded_pending_cancel</c>, its
    /// native order (if any) still resting — so the position stays covered by BOTH the old and the new
    /// stop until the cancel actually succeeds. That is the same "briefly covered twice" state this
    /// codebase already accepts for a locally-superseded stop; core sizes every sell against custody
    /// minus resting sells, so two resting stops cannot oversell the position between them.
    /// </para>
    /// </summary>
    private async Task RetireSupersededAsync(
        ITradingRepository repository,
        ProtectiveStop stop,
        IReadOnlyList<RestingOrder>? resting,
        CancellationToken ct)
    {
        if (stop.LastOrderNo is not { Length: > 0 } orderNo)
        {
            // No native order was ever placed for this row — there is nothing at the broker to cancel.
            await CloseSupersededAsync(repository, stop,
                "Superseded before any native order was placed for it; nothing to cancel.", ct);
            return;
        }

        // Already gone from the book — fired, expired, or cancelled some other way. A resting-book read
        // that itself failed this pass (resting == null) is NOT evidence of anything, so it falls
        // through to attempting the cancel below rather than assuming the order is already gone.
        //
        // The symbol is part of the test, and that is not defensive coding. CONFIRMED live 2026-08-28:
        // this broker's order numbers are unique only within a connection ({connection}11XK{seq}, the
        // sequence restarting on each new connection), so one number names different orders on
        // different symbols — a real capture had `0411XK1` as both a MARI BUY and a PAEL stop the same
        // day. Without the symbol this would read an unrelated live order as this stop's own, refuse to
        // close a row whose order really had gone, and then CANCEL THAT UNRELATED ORDER below.
        // Either identifier: a stop that has TRIGGERED keeps its short number in the book's second
        // column and shows the long exchange id in the first. Matching the first alone would read the
        // triggered order as "already gone", close this row without cancelling anything, and leave a
        // live sell resting over the position. See RestingOrder.Is.
        var stillResting = resting?.FirstOrDefault(r =>
            r.Symbol.Equals(stop.Symbol, StringComparison.OrdinalIgnoreCase) && r.Is(orderNo));

        if (resting is not null && stillResting is null)
        {
            await CloseSupersededAsync(repository, stop,
                $"Order {orderNo} is no longer in {stop.Symbol}'s outstanding book; nothing left to cancel.", ct);
            return;
        }

        BrokerCancellationResult result;
        try
        {
            result = await _canceller.CancelOrderAsync(orderNo, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            _logger.LogWarning(ex,
                "[ProtectiveStops] {StopId} ({Symbol}): cancel of superseded order {OrderNo} threw; " +
                "left resting, retried next pass.", stop.StopId, stop.Symbol, orderNo);
            return;
        }

        if (result.Gone)
        {
            await CloseSupersededAsync(repository, stop,
                $"Superseded order {orderNo} confirmed cancelled: {result.Message}", ct);
            _logger.LogInformation(
                "[ProtectiveStops] {StopId} ({Symbol}): superseded order {OrderNo} cancelled and " +
                "confirmed gone.", stop.StopId, stop.Symbol, orderNo);
            _activity?.Info("Stops", $"{stop.Symbol}: superseded stop {orderNo} cancelled", result.Message, symbol: stop.Symbol);
            return;
        }

        // Not verified gone. The row stays superseded_pending_cancel — retried next pass — and the old
        // order stays resting, so the position remains covered rather than briefly protected by nothing.
        _logger.LogWarning(
            "[ProtectiveStops] {StopId} ({Symbol}): cancel NOT verified for superseded order {OrderNo}: " +
            "{Message}. Left resting; the position is covered by both the old and new stop meanwhile.",
            stop.StopId, stop.Symbol, orderNo, result.Message);
        _activity?.Warn("Stops",
            $"{stop.Symbol}: could not confirm cancellation of superseded stop {orderNo}", result.Message, symbol: stop.Symbol);

        await AlertOnceAsync(stop, "cancel-unconfirmed", DateOnly.FromDateTime(_calendar.GetStatus().PktNow),
            $"⚠️ **Superseded stop could not be cancelled — {stop.Symbol}**\n"
            + $"• Old order #{orderNo} is still resting at the broker after a newer stop replaced it\n"
            + $"• {result.Message}\n"
            + "_The position is protected by both stops meanwhile — retrying automatically. If this "
            + "persists, cancel the old order manually._");
    }

    /// <summary>
    /// Closes every replaced stop that never had an order at the broker (no <see cref="ProtectiveStop.LastOrderNo"/>),
    /// with the same reason <see cref="RetireSupersededAsync"/> gives one. Safe with the market shut because no broker
    /// call is involved; a row that DID place an order still waits for an open pass, which reads the book and cancels.
    /// Returns how many it closed.
    /// </summary>
    internal static async Task<int> RetireUnplacedSupersededAsync(
        ITradingRepository repository, IReadOnlyList<ProtectiveStop> stops, CancellationToken ct)
    {
        var closed = 0;
        foreach (var stop in stops.Where(s => s.State == "superseded_pending_cancel" && s.LastOrderNo is not { Length: > 0 }))
        {
            ct.ThrowIfCancellationRequested();
            if (await CloseSupersededAsync(repository, stop,
                    "Superseded before any native order was placed for it; nothing to cancel.", ct))
                closed++;
        }

        // A replaced stop still ACTIVE: it only moves toward retirement in an open pass (its successor confirmed at the
        // broker, or its own order gone), which never comes after hours, and never at all for a stop that is watched here
        // (Ask me / Alert me). Measured 2026-12-02, magma: raises after the close left PRL and MEBL with two active stops
        // each overnight, both watched over the whole holding, so a fall at the open could ask to sell it twice. One that
        // never had an order at the broker has nothing to cancel, and its successor already covers the shares.
        var byId = stops.ToDictionary(s => s.StopId, StringComparer.Ordinal);
        foreach (var successor in stops.Where(s => s.State == "active"))
        {
            ct.ThrowIfCancellationRequested();
            if (successor.SupersedesStopId is not { Length: > 0 } id || !byId.TryGetValue(id, out var predecessor)
                || predecessor.State != "active" || predecessor.LastOrderNo is { Length: > 0 })
                continue;
            if (!await repository.TrySetProtectiveStopStateAsync(predecessor.StopId, "active", "superseded_pending_cancel",
                    $"Superseded by {successor.StopId} (new trigger {successor.StopTrigger}) with the market shut.", ct))
                continue;
            if (await CloseSupersededAsync(repository, predecessor with { State = "superseded_pending_cancel" },
                    "Superseded before any native order was placed for it; nothing to cancel.", ct))
                closed++;
        }
        return closed;
    }

    /// <summary>
    /// Closes a superseded row AND the local backstop it owned. The two go together for the same reason
    /// they do in <see cref="CloseAsync"/>: a backstop outliving its stop is an armed SELL that nothing
    /// will ever fire or retire. <see cref="WatchlistMonitorWorker"/> stands it down every time its
    /// trigger is met (the stop is closed), so it repeated "local backstop stood down" on every pass
    /// for up to ten days, long after the position was sold. Measured 2026-09-25, THCCL, x41.
    ///
    /// <para>
    /// Safe to cancel unconditionally: a successor is always built with its OWN backstop (see
    /// <see cref="StopReplacement"/>), never the predecessor's, so this cannot remove the new stop's
    /// cover. Only when this call closed the row, so a row some other path moved on is left to it.
    /// </para>
    /// </summary>
    public static async Task<bool> CloseSupersededAsync(
        ITradingRepository repository, ProtectiveStop stop, string reason, CancellationToken ct)
    {
        if (!await repository.TrySetProtectiveStopStateAsync(
                stop.StopId, "superseded_pending_cancel", "closed", reason, ct))
            return false;

        if (stop.LocalBackstopArmedId is { } backstopId)
            await repository.TrySetArmedOrderStateAsync(
                backstopId, "armed", "cancelled",
                $"The protective stop it backed was superseded and closed: {reason}", ct: ct);

        return true;
    }

    // ── Releasing shares for a reducing SELL ──────────────────────────────────

    /// <summary>
    /// Stands a protective stop down so a SELL that only REDUCES the position can get through — see
    /// <see cref="IProtectiveStopReleaser"/>.
    ///
    /// <para>
    /// <b>The stop's intent survives.</b> Only the native order is cancelled, and this session's
    /// placement record is cleared so the recurring pass re-places it over whatever remains once the
    /// sell is through. What the operator loses is coverage on the slice being sold, for as long as
    /// that sell rests — which is the trade the broker forces, since a stop over 100% of a holding and
    /// a take-profit on part of it cannot both exist.
    /// </para>
    ///
    /// <para>
    /// <b>Nothing is cancelled on a guess.</b> The stop is matched by the order number this system
    /// recorded when it placed it; an unreadable book, an unreadable quantity, or shares held by an
    /// order from somewhere else all return "not released" with the reason, and the caller leaves its
    /// sell armed rather than forcing anything.
    /// </para>
    /// </summary>
    public async Task<StopReleaseResult> ReleaseForSellAsync(
        string symbol, int quantityNeeded, CancellationToken ct = default)
    {
        using var scope = _scopes.CreateScope();
        var repository = scope.ServiceProvider.GetRequiredService<ITradingRepository>();

        var snapshot = await ReadAccountSnapshotAsync();
        var holdings = snapshot is { Healthy: true } ? HoldingsFrom(snapshot) : null;
        var resting  = snapshot is { Healthy: true } ? RestingFrom(snapshot) : null;
        var stops    = await repository.GetProtectiveStopsAsync(openOnly: true, ct);

        var decision = ProtectiveStopDecisions.DecideRelease(
            symbol, quantityNeeded,
            holdings is null ? null : TryHeld(holdings, symbol),
            resting, stops);

        if (decision.Action != StopReleaseAction.ReleaseStop)
        {
            _logger.LogInformation(
                "[ProtectiveStops] Release for a {Symbol} SELL of {Qty}: {Action} — {Why}",
                symbol, quantityNeeded, decision.Action, decision.Reason);
            return new(decision.Action == StopReleaseAction.NotNeeded, decision.Reason);
        }

        var orderNo = decision.OrderNo!;
        _logger.LogWarning(
            "[ProtectiveStops] Standing down {Symbol} stop order {OrderNo} so a SELL of {Qty} can go "
            + "through. {Why}", symbol, orderNo, quantityNeeded, decision.Reason);

        BrokerCancellationResult cancellation;
        try
        {
            cancellation = await _canceller.CancelOrderAsync(orderNo, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex,
                "[ProtectiveStops] The cancel of {Symbol} stop order {OrderNo} threw; nothing was "
                + "released.", symbol, orderNo);
            return new(false, $"The stop's order could not be cancelled ({ex.Message}); nothing was released.");
        }

        if (!cancellation.Gone)
        {
            _logger.LogWarning(
                "[ProtectiveStops] {Symbol} stop order {OrderNo} is not confirmed cancelled ({Message}); "
                + "nothing was released.", symbol, orderNo, cancellation.Message);
            return new(false,
                $"The stop's order is not confirmed cancelled ({cancellation.Message}); the shares are "
                + "still committed and the position is still protected.");
        }

        // The order is gone, so the record of it must go too — otherwise the recurring pass believes
        // the position is still covered this session and never re-places.
        await repository.ClearProtectiveStopPlacementAsync(decision.StopId!, ct);
        await MarkOwnCancelAsync(repository, decision.StopId!, orderNo, "released", ct);

        _activity?.Warn("Stops",
            $"{symbol}: protective stop stood down so a reducing SELL could go through",
            $"Order {orderNo} cancelled. The stop is re-placed over what remains once the sell is "
            + "through; until then that slice is covered only by the local backstop.", symbol: symbol);

        return new(true,
            $"Stop order {orderNo} is confirmed cancelled, freeing shares for the sell. The stop is "
            + "re-placed over the remaining position on the next pass.");
    }

    // ── Local backstop ────────────────────────────────────────────────────────

    /// <summary>
    /// Arms the local SELL that covers the window the native stop cannot — between the fill
    /// confirming and the next placement, and between sessions.
    ///
    /// <para>
    /// It is a gap-filler, never a second stop: before it fires, the monitor re-reads the outstanding
    /// book and stands down if a native stop is resting (see
    /// <see cref="ProtectiveStopDecisions.BackstopShouldStandDown"/>). Without that check, "native
    /// plus a backstop" would be two orders that both sell the same position.
    /// </para>
    /// </summary>
    private async Task ArmBackstopAsync(
        ITradingRepository repository,
        ProtectiveStop stop,
        int quantity,
        CancellationToken ct)
    {
        if (stop.LocalBackstopArmedId is not null) return;

        var backstop = new ArmedOrder
        {
            ArmedId       = Guid.NewGuid().ToString("N"),
            Symbol        = stop.Symbol,
            TriggerKind   = ArmedTriggerKind.PriceBelow,
            TriggerPrice  = stop.StopTrigger,
            Action        = "SELL",
            Quantity      = quantity,
            // A stop set to sell at market if missed gets a market backstop too. The backstop is this
            // stop expressed locally, and a stop-limit here would strand in exactly the way the
            // operator asked not to be stranded: it fires only when the price is ALREADY at or below
            // the trigger, which is the moment a limit is most likely to be left behind.
            OrderType     = stop.SellAtMarketIfMissed ? "MARKET" : "STOPLOSS",
            Price         = stop.SellAtMarketIfMissed ? null : stop.StopTrigger,
            LimitPrice    = stop.SellAtMarketIfMissed ? null : stop.StopLimit,
            ExpiresUtc    = null,   // it lives as long as the intent does
            Note          = $"Local backstop for protective stop {stop.StopId}. Stands down while a "
                          + "native stop is resting at the broker.",
            ProtectiveStopId = stop.StopId,
            // A backstop is the stop it covers, expressed locally. It inherits the stop's origination
            // so a hand-placed stop keeps working on a manual-only symbol in the gap where the native
            // order is not resting, and a strategy's stop still does not.
            OperatorOriginated = stop.OperatorOriginated
        };

        await repository.SaveArmedOrderAsync(backstop, ct);
        await repository.SetProtectiveStopBackstopAsync(stop.StopId, backstop.ArmedId, ct);

        _logger.LogInformation(
            "[ProtectiveStops] {StopId} ({Symbol}): local backstop armed at {Trigger} for {Qty}.",
            stop.StopId, stop.Symbol, stop.StopTrigger, quantity);
    }

    /// <summary>
    /// Materialises the upside half of an attached entry plan only after the same fill confirmation
    /// that activates the stop. The target is a normal durable armed SELL from this point onward, so
    /// it inherits the monitor's broker-confirmed availability check, stop-release coordination,
    /// persistent remainder handling and operator-originated/manual-only semantics.
    /// </summary>
    private async Task EnsureTakeProfitAsync(
        ITradingRepository repository,
        ProtectiveStop stop,
        int quantity,
        CancellationToken ct)
    {
        if (stop.TakeProfitPrice is not > 0m || quantity <= 0) return;

        var targetId = stop.TakeProfitArmedId ?? $"{stop.StopId}-tp";
        var orders = await repository.GetArmedOrdersAsync(armedOnly: false, ct);
        var existing = orders.FirstOrDefault(order => order.ArmedId == targetId);

        if (existing is null)
        {
            var parent = stop.ParentArmedId is null
                ? null
                : orders.FirstOrDefault(order => order.ArmedId == stop.ParentArmedId);
            var target = CreateTakeProfitOrder(stop, quantity, parent);

            await repository.SaveArmedOrderAsync(target, ct);
            existing = target;
            _logger.LogWarning(
                "[ProtectiveStops] {StopId} ({Symbol}): take-profit {ArmedId} armed at {Price} for {Qty}.",
                stop.StopId, stop.Symbol, targetId, stop.TakeProfitPrice, quantity);
            _activity?.Info("Stops",
                $"{stop.Symbol}: take-profit armed at {stop.TakeProfitPrice} for {quantity}",
                "It was created only after the entry fill was confirmed and will stand the protective "
                + "stop down if it needs the same shares when it fires.", symbol: stop.Symbol);
        }
        else if (existing.State == "armed" && quantity > existing.Quantity)
        {
            await repository.TrySetArmedOrderQuantityAsync(targetId, quantity, ct);
        }

        if (stop.TakeProfitArmedId is null)
            await repository.SetProtectiveStopTakeProfitAsync(stop.StopId, targetId, ct);
    }

    internal static ArmedOrder CreateTakeProfitOrder(
        ProtectiveStop stop, int quantity, ArmedOrder? parent) => new()
    {
        ArmedId = stop.TakeProfitArmedId ?? $"{stop.StopId}-tp",
        Symbol = stop.Symbol,
        TriggerKind = ArmedTriggerKind.PriceAbove,
        TriggerPrice = stop.TakeProfitPrice,
        Action = "SELL",
        Quantity = quantity,
        OrderType = "LIMIT",
        Price = stop.TakeProfitPrice,
        PersistentUntilFilled = true,
        ExpiresUtc = parent?.ExpiresUtc,
        Note = $"Take-profit attached to entry {stop.ParentArmedId ?? stop.StopId}; activated "
             + $"after {quantity} filled share(s) were confirmed.",
        OperatorOriginated = stop.OperatorOriginated
    };

    // ── Shared ────────────────────────────────────────────────────────────────

    private async Task CloseAsync(
        ITradingRepository repository, ProtectiveStop stop, string reason, CancellationToken ct)
    {
        await repository.TrySetProtectiveStopStateAsync(stop.StopId, stop.State, "closed", reason, ct);

        if (stop.LocalBackstopArmedId is { } backstopId)
            await repository.TrySetArmedOrderStateAsync(
                backstopId, "armed", "cancelled",
                $"The protective stop it backed was closed: {reason}", ct: ct);

        _logger.LogWarning("[ProtectiveStops] {StopId} ({Symbol}) closed: {Reason}",
            stop.StopId, stop.Symbol, reason);
        _activity?.Warn("Stops", $"{stop.Symbol}: protection ended", reason, symbol: stop.Symbol);
    }

    /// <summary>
    /// The account snapshot behind this worker's holdings and resting-book reads — whichever
    /// <see cref="IBrokerStateReader"/> is active for this edition/broker. Null only when the read
    /// itself threw; an unhealthy-but-present snapshot is handled by the caller (see the "Unknown is
    /// never zero" note in <see cref="RunPassCoreAsync"/>), not here.
    /// </summary>
    private async Task<BrokerReconciliationSnapshot?> ReadAccountSnapshotAsync()
    {
        try { return await _stateReader.ReadSnapshotAsync(); }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[ProtectiveStops] The account snapshot could not be read this pass.");
            _activity?.Warn("Stops", "The account snapshot could not be read this pass", ex.Message);
            return null;
        }
    }

    private static IReadOnlyDictionary<string, decimal?> HoldingsFrom(BrokerReconciliationSnapshot snapshot) =>
        snapshot.Positions.ToDictionary(
            p => p.Symbol, p => (decimal?)p.Quantity, StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Maps the broker-neutral working-order shape onto the RestingOrder shape
    /// <see cref="ProtectiveStopDecisions"/> was written against. OrderType IS carried and IS read:
    /// <see cref="ProtectiveStopDecisions.FindStrandedLimit"/> recognises a triggered stop by it, so an
    /// adapter reporting the venue's raw token instead of LIMIT disables that detector silently. The raw
    /// row text has no equivalent in <see cref="BrokerWorkingOrder"/> and is left empty.
    /// </summary>
    private static IReadOnlyList<RestingOrder> RestingFrom(BrokerReconciliationSnapshot snapshot) =>
        snapshot.OpenOrders.Select(o => new RestingOrder(
            o.Symbol, o.Side, o.OrderType, o.RemainingQuantity is { } q ? (int)q : null, o.Price,
            o.OrderNo, "", o.AlternateOrderNo))
            .ToList();

    // ── A stop that triggered and was never filled ────────────────────────────

    /// <summary>
    /// Deals with this stop's order being stranded — triggered, turned into an ordinary limit, and left
    /// unfilled above a market that fell through it. Returns true when it acted, or is in the middle of
    /// acting, so the caller does nothing else with this stop this pass.
    ///
    /// <para>
    /// <b>Every stop is REPORTED; only an opted-in one is SOLD.</b> A stranded stop is the most
    /// dangerous state a position can be in while looking protected — an order is resting, so every
    /// screen says "covered". Telling the operator costs nothing and is right for every stop. Selling at
    /// market is a trade of price for certainty, and that is theirs to make per stock
    /// (<see cref="ProtectiveStop.SellAtMarketIfMissed"/>).
    /// </para>
    ///
    /// <para>
    /// <b>Cancel, CONFIRM, then sell — never the reverse.</b> Selling first would put two sells over one
    /// holding: the broker would refuse the second for want of free shares, or worse, fill both if the
    /// price came back. A cancel that is not confirmed gone does nothing further this pass. A cancel
    /// that finds the order already gone WITHOUT cancelling it is the case where it filled in the
    /// meantime — see <see cref="BrokerCancellationResult.GoneUncancelled"/> — and selling then would sell
    /// shares the stop has just sold, so nothing is sent and the next pass reads the holding.
    /// </para>
    /// </summary>
    private async Task<bool> HandleStrandedAsync(
        ITradingRepository repository,
        ProtectiveStop stop,
        decimal? held,
        IReadOnlyList<RestingOrder>? resting,
        DateOnly today,
        CancellationToken ct)
    {
        var stranded = ProtectiveStopDecisions.FindStrandedLimit(stop, resting, today);
        if (stranded is null)
        {
            _strandedSince.TryRemove(stop.StopId, out _);
            return false;
        }

        var orderNo = stop.LastOrderNo!.Trim();
        var now = DateTime.UtcNow;
        var seen = _strandedSince.AddOrUpdate(stop.StopId,
            _ => (orderNo, now),
            (_, prior) => prior.OrderNo == orderNo ? prior : (orderNo, now));

        var grace = TimeSpan.FromSeconds(Math.Max(0, _options.Value.ProtectiveStopMissedGraceSeconds));
        var strandedFor = now - seen.SinceUtc;
        if (strandedFor < grace)
        {
            // Warning, not Information: the deployed host logs at Warning, and this is the only line
            // that shows detection WORKING before the grace runs out. The stop worker's first live
            // strand is how the unmeasured order-book column gets settled, and at Information that
            // evidence would be below the log floor — the 2026-09-17 lesson. At most one line a pass,
            // for a grace of a few minutes.
            _logger.LogWarning(
                "[ProtectiveStops] {StopId} ({Symbol}): order {OrderNo} has TRIGGERED and is resting "
                + "unfilled at {Limit}; treated as missed if it is still there in {Remaining:mm\\:ss}.",
                stop.StopId, stop.Symbol, orderNo, stranded.Price ?? stop.StopLimit, grace - strandedFor);
            // Nothing else happens to this stop meanwhile: its order is resting, and every decision
            // below would read that as protection and do nothing anyway.
            return true;
        }

        var limit = stranded.Price ?? stop.StopLimit;
        var remaining = stranded.Quantity;

        if (await QueueAtLowerLockAsync(repository, stop, orderNo, limit, remaining, held, today, ct)) return true;

        if (!stop.SellAtMarketIfMissed)
        {
            _logger.LogWarning(
                "[ProtectiveStops] {StopId} ({Symbol}): stop MISSED — order {OrderNo} triggered and has "
                + "rested unfilled at {Limit} for {Minutes:0} minute(s); the price is below its limit. "
                + "Not set to sell at market, so it is left resting.",
                stop.StopId, stop.Symbol, orderNo, limit, strandedFor.TotalMinutes);
            await AlertOnceAsync(stop, "stranded", today,
                $"⚠️ **Stop missed — {stop.Symbol} is not protected**\n"
                + $"• The stop triggered, but its sell limit at {limit:0.##} has not filled for "
                + $"{strandedFor.TotalMinutes:0} minute(s): the price fell through it\n"
                + "• The order is still resting, so the position LOOKS covered and is not\n"
                + "_Sell by hand, or turn on \"sell at market if missed\" for this stop next time._");
            _activity?.Error("Stops",
                $"{stop.Symbol}: stop triggered but did NOT fill — its limit {limit:0.##} is above the market",
                "The position is unprotected while that order rests. Sell by hand if you want out.", symbol: stop.Symbol);
            return true;
        }

        if (_brokerConfig?.Current.AllowMarketOrders != true)
        {
            // Known up front rather than learned from a refusal: the risk engine refuses a MARKET order
            // when these are disabled, and the reason would then arrive as a generic rejection.
            await AlertOnceAsync(stop, "stranded-market-disabled", today,
                $"⚠️ **Stop missed — {stop.Symbol} is not protected**\n"
                + $"• The stop triggered and its limit at {limit:0.##} has not filled\n"
                + "• It is set to sell at market if missed, but market orders are DISABLED in the broker "
                + "settings, so nothing was sent\n"
                + "_Sell by hand, or enable market orders._");
            _activity?.Error("Stops",
                $"{stop.Symbol}: stop missed, and market orders are disabled — nothing was sold",
                $"The limit at {limit:0.##} is still resting above the market.", symbol: stop.Symbol);
            return true;
        }

        if (held is not { } holding || holding <= 0m)
        {
            // Unknown is never zero, and a market sale is the last thing to size on a guess.
            _logger.LogWarning(
                "[ProtectiveStops] {StopId} ({Symbol}): stop missed, but the holding could not be read "
                + "this pass; nothing is cancelled or sold until it can.", stop.StopId, stop.Symbol);
            return true;
        }

        BrokerCancellationResult cancelled;
        try
        {
            cancelled = await _canceller.CancelOrderAsync(orderNo, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            _logger.LogWarning(ex,
                "[ProtectiveStops] {StopId} ({Symbol}): cancel of stranded order {OrderNo} threw; "
                + "nothing sold, retried next pass.", stop.StopId, stop.Symbol, orderNo);
            return true;
        }

        if (!cancelled.Gone)
        {
            _logger.LogWarning(
                "[ProtectiveStops] {StopId} ({Symbol}): stranded order {OrderNo} could NOT be confirmed "
                + "cancelled ({Message}); nothing sold, so two sells never rest over one holding. "
                + "Retried next pass.", stop.StopId, stop.Symbol, orderNo, cancelled.Message);
            return true;
        }

        if (cancelled.GoneUncancelled)
        {
            _logger.LogWarning(
                "[ProtectiveStops] {StopId} ({Symbol}): stranded order {OrderNo} was already gone when "
                + "cancelled — it most likely filled in the meantime. Nothing sold; the next pass reads "
                + "the holding.", stop.StopId, stop.Symbol, orderNo);
            _strandedSince.TryRemove(stop.StopId, out _);
            return true;
        }

        // Ours, and deliberate: recorded so live coverage neither reports it as a stop that "left the book" nor
        // re-places a stop over a price it has already fallen through. See ProtectiveStopOrder.State "stranded".
        await MarkOwnCancelAsync(repository, stop.StopId, orderNo, "stranded", ct);

        // What the stranded order still had to sell, never more than is held: a part-filled stop has
        // already sold some, and the book reports what REMAINS.
        var quantity = (int)Math.Min(holding, remaining is > 0 ? remaining.Value : holding);
        if (quantity <= 0) return true;

        var signal = new TradingSignal
        {
            IsSignal   = true,
            Action     = "SELL",
            Symbol     = stop.Symbol,
            Quantity   = quantity,
            OrderType  = "MARKET",
            Confidence = "HIGH",
            RawMessage = $"protective-stop-missed:{stop.StopId}"
        };
        var groups = new[] { (IReadOnlyList<TradingSignal>)[signal] };
        var key    = $"protective-stop-missed:{stop.StopId}:{today:yyyyMMdd}:{orderNo}";

        var approval = _approvals.Decide(
            groups, key, new ApprovalContext(null, "protective-stop", stop.OperatorOriginated));
        if (!approval.MayProceed)
        {
            await AlertOnceAsync(stop, "stranded-unauthorised", today,
                $"⚠️ **Stop missed — {stop.Symbol} is not protected**\n"
                + $"• The stranded limit at {limit:0.##} was CANCELLED, but the market sale of "
                + $"{quantity:N0} share(s) was not authorised\n"
                + $"• {approval.Reason}\n"
                + "_Nothing is resting now. Sell by hand._");
            _activity?.Error("Stops",
                $"{stop.Symbol}: stop missed and cancelled, but the market sale was not authorised",
                approval.Reason, symbol: stop.Symbol);
            return true;
        }

        var result = await _manager.ExecuteGroupsAsync(groups, key, approval.Authorization, ct);
        var order  = result.Groups.FirstOrDefault()?.FirstOrDefault();
        _strandedSince.TryRemove(stop.StopId, out _);

        if (result.Executed && order is { Success: true })
        {
            _logger.LogWarning(
                "[ProtectiveStops] {StopId} ({Symbol}): stop MISSED at {Limit}; stranded order {OrderNo} "
                + "cancelled and {Qty} share(s) sold AT MARKET as order {MarketOrder}.",
                stop.StopId, stop.Symbol, limit, orderNo, quantity, order.OrderId ?? "(no number)");
            _activity?.Warn("Stops",
                $"{stop.Symbol}: stop missed — sold {quantity:N0} at market",
                $"Its limit at {limit:0.##} was above the market, so it was cancelled and replaced "
                + "with a market sale, as this stop was set to do.", symbol: stop.Symbol);
            await AlertOnceAsync(stop, "stranded-sold", today,
                $"🛡️ **Stop missed, sold at market — {stop.Symbol}**\n"
                + $"• The stop triggered but its limit at {limit:0.##} was never reached\n"
                + $"• The stranded order was cancelled and {quantity:N0} share(s) sold at market\n"
                + "_The fill price is whatever the market paid; the sale itself is reported separately._");
            return true;
        }

        var why = order?.Message ?? result.Reason ?? "no reason given";
        _logger.LogError(
            "[ProtectiveStops] {StopId} ({Symbol}): stop missed and its order cancelled, but the market "
            + "sale FAILED: {Why}. Nothing is resting now.", stop.StopId, stop.Symbol, why);
        _activity?.Error("Stops",
            $"{stop.Symbol}: stop missed and cancelled, but the market sale failed — nothing is resting",
            why, symbol: stop.Symbol);
        await AlertOnceAsync(stop, "stranded-sale-failed", today,
            $"⚠️ **Stop missed, market sale FAILED — {stop.Symbol} is not protected**\n"
            + $"• The stranded limit at {limit:0.##} was cancelled\n"
            + $"• The market sale of {quantity:N0} share(s) was refused: {why}\n"
            + "_Nothing is resting now. Sell by hand. The stop is re-placed on its next pass._");
        return true;
    }

    // ── Alerts ────────────────────────────────────────────────────────────────

    /// <summary>
    /// Tells the user, once per stop per session, that a position is not protected.
    ///
    /// <para>
    /// A successful placement needs no alert here — it goes to the broker through
    /// <c>TradingManager</c>, which already broadcasts every execution. What that path cannot report
    /// is the <b>absence</b> of an order: nothing was executed, so nothing is announced, and the
    /// operator is left believing a stop exists. This covers exactly that hole.
    /// </para>
    /// </summary>
    /// <summary>
    /// Claims the once-per-session slot for one (stop, reason) pair, so a condition that persists all
    /// session is reported once rather than every few minutes. Returns false when it has already been
    /// reported today. Shared by the notifier path and by activity-log lines that need the same
    /// restraint for the same reason.
    /// </summary>
    private bool MarkAlerted(ProtectiveStop stop, string reasonKey, DateOnly today)
    {
        if (_alertedFor != today)
        {
            // A new session is a new chance for the same condition to matter, and a stop that failed
            // to go in yesterday failing again today is news.
            _alerted.Clear();
            _alertedFor = today;
        }

        return _alerted.Add($"{stop.StopId}:{reasonKey}");
    }

    /// <summary>When each stop was last told "still not placed", for <see cref="AlertWhileUnprotectedAsync"/>.</summary>
    private readonly Dictionary<string, DateTime> _realerted = new(StringComparer.Ordinal);

    /// <summary>
    /// An alert that repeats while the condition lasts: at once, then every
    /// <see cref="TradingAgentOptions.ProtectiveStopRealertMinutes"/> until the stop is placed (which clears it).
    ///
    /// <para>
    /// Once a session was the rule for every stop alert, so that a channel does not become noise. For "the broker
    /// refused this stop" that was the wrong trade: one message at 09:40 and silence for six hours reads as "it
    /// sorted itself out", while the position stayed bare. A refusal that persists is news again, at a pace a
    /// person can act on. 0 restores once a session.
    /// </para>
    /// </summary>
    private async Task AlertWhileUnprotectedAsync(ProtectiveStop stop, string reasonKey, DateOnly today, string message)
    {
        var minutes = _options.Value.ProtectiveStopRealertMinutes;
        if (minutes <= 0 || _notifier is null)
        {
            await AlertOnceAsync(stop, reasonKey, today, message);
            return;
        }

        var now = DateTime.UtcNow;
        if (_realerted.TryGetValue(stop.StopId, out var last) && now - last < TimeSpan.FromMinutes(minutes)) return;
        _realerted[stop.StopId] = now;
        MarkAlerted(stop, reasonKey, today);

        try { await _notifier.NotifyAsync(message, TradingTopics.Stop(reasonKey)); }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[ProtectiveStops] Could not deliver the alert for {StopId}.", stop.StopId);
        }
    }

    private async Task AlertOnceAsync(ProtectiveStop stop, string reasonKey, DateOnly today, string message)
    {
        if (_notifier is null) return;
        if (!MarkAlerted(stop, reasonKey, today)) return;

        try { await _notifier.NotifyAsync(message, TradingTopics.Stop(reasonKey)); }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[ProtectiveStops] Could not deliver the alert for {StopId}.", stop.StopId);
        }
    }

    private static decimal? TryHeld(IReadOnlyDictionary<string, decimal?> holdings, string symbol) =>
        // A symbol absent from a grid that WAS read is genuinely zero held; a symbol present with a
        // null quantity is a column that could not be parsed, and stays unknown.
        holdings.TryGetValue(symbol, out var quantity) ? quantity : 0m;
}
