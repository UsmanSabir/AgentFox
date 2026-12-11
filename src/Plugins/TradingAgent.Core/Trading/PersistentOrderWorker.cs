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
using TradingAgent.Risk;

namespace TradingAgent.Trading;

public sealed record PersistentOrderSubmissionResult(
    bool Accepted,
    PersistentOrderIntent Intent,
    TradingExecutionResult? Execution,
    string Reason);

public sealed record PersistentOrderRetryResult(
    bool Found,
    bool Placed,
    string State,
    string Message,
    string? ExecutionId = null);

public sealed record PersistentOrderResolveResult(
    bool Found,
    bool Applied,
    string State,
    string Message);

/// <summary>
/// What the broker is resting for one intent's symbol, split by whether this ledger can name it.
/// </summary>
/// <param name="Ours">Resting orders a placement row already claims.</param>
/// <param name="Unclaimed">
/// Resting orders matching this intent that NO placement claims. A candidate, never a conclusion —
/// shape is not identity, so these are shown to a person rather than acted on.
/// </param>
public sealed record PersistentOrderBrokerView(
    bool Read,
    string State,
    IReadOnlyList<BrokerWorkingOrder> Ours,
    IReadOnlyList<BrokerWorkingOrder> Unclaimed,
    string Message);

/// <summary>
/// Re-materialises eligible DAY orders once per trading date until exact broker fills satisfy the
/// requested quantity. A failed read, unknown submission, or ambiguous order identity always stops
/// automation instead of risking a duplicate trade.
/// </summary>
public sealed class PersistentOrderWorker : BackgroundService, IMarketSessionOpenParticipant
{
    public string Name => "persistent DAY orders";
    public int Order => 300;

    private readonly ITradingRepository _repository;
    private readonly TradingAgent.Manager.TradingManager _manager;
    private readonly ApprovalGate _approvals;
    private readonly OrderWindow _orderWindow;
    private readonly IMarketCalendar _calendar;
    private readonly TradingReconciliationState _reconciliation;
    private readonly IBrokerStateReader _brokerStateReader;
    private readonly BrokerOrderCancellationService _cancellations;
    private readonly TradingPolicyProvider _policyProvider;
    private readonly ApprovalIntentRegistry _intentRegistry;
    private readonly IOptions<TradingAgentOptions> _options;
    private readonly TradingActivityLog? _activity;
    private readonly IReadOnlyList<IPersistentOrderObserver> _observers;
    private readonly ILogger<PersistentOrderWorker> _logger;
    private readonly SemaphoreSlim _runGate = new(1, 1);

    public PersistentOrderWorker(
        ITradingRepository repository,
        TradingAgent.Manager.TradingManager manager,
        ApprovalGate approvals,
        OrderWindow orderWindow,
        IMarketCalendar calendar,
        TradingReconciliationState reconciliation,
        IBrokerStateReader brokerStateReader,
        BrokerOrderCancellationService cancellations,
        TradingPolicyProvider policyProvider,
        ApprovalIntentRegistry intentRegistry,
        IOptions<TradingAgentOptions> options,
        ILogger<PersistentOrderWorker> logger,
        TradingActivityLog? activity = null,
        IEnumerable<IPersistentOrderObserver>? observers = null)
    {
        _repository = repository;
        _manager = manager;
        _approvals = approvals;
        _orderWindow = orderWindow;
        _calendar = calendar;
        _reconciliation = reconciliation;
        _brokerStateReader = brokerStateReader;
        _cancellations = cancellations;
        _policyProvider = policyProvider;
        _intentRegistry = intentRegistry;
        _options = options;
        _logger = logger;
        _activity = activity;
        _observers = observers?.ToArray() ?? [];
    }

    /// <summary>
    /// The reconciliation reason intents are currently paused for, or null when they are not paused.
    /// Held so the pause is logged when it CHANGES rather than on every poll — see the comment at the
    /// pause itself. Not thread-safety-sensitive: every read and write happens inside
    /// <see cref="RunNowAsync"/>, which is serialised by <c>_runGate</c>.
    /// </summary>
    private string? _pausedReason;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var interval = TimeSpan.FromSeconds(
            Math.Clamp(_options.Value.PersistentOrderPollSeconds, 15, 600));
        _logger.LogInformation(
            "[PersistentOrders] Worker started. Interval={Seconds}s.", interval.TotalSeconds);

        while (!stoppingToken.IsCancellationRequested)
        {
            try { await Task.Delay(interval, stoppingToken); }
            catch (OperationCanceledException) { break; }

            try { await RunNowAsync(stoppingToken); }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogError(ex, "[PersistentOrders] Lifecycle pass failed.");
            }
        }
    }

    /// <summary>Creates an intent and makes its explicitly-authorised first placement immediately.</summary>
    public async Task<PersistentOrderSubmissionResult> CreateAndSubmitAsync(
        PersistentOrderIntent intent,
        ExecutionAuthorization? authorization,
        CancellationToken ct = default)
    {
        if (PersistentOrderDecisions.ValidateEligibility(intent.OrderType) is { } problem)
            return new(false, intent, null, problem);

        await _runGate.WaitAsync(ct);
        try
        {
            await _repository.SavePersistentOrderAsync(intent, ct);
            var date = DateOnly.FromDateTime(_calendar.GetStatus().PktNow);
            var result = await PlaceAsync(intent, date, authorization, ct);
            var saved = await _repository.GetPersistentOrderAsync(intent.IntentId, ct) ?? intent;
            return result with { Intent = saved };
        }
        finally
        {
            _runGate.Release();
        }
    }

    public async Task RunNowAsync(CancellationToken ct = default)
    {
        await _runGate.WaitAsync(ct);
        try
        {
            var intents = await _repository.GetPersistentOrdersAsync(openOnly: true, ct);
            if (intents.Count == 0) return;

            var snapshot = _reconciliation.Current;
            var maxAge = TimeSpan.FromSeconds(
                Math.Max(10, _options.Value.ReconciliationMaxAgeSeconds));
            if (!snapshot.Supported || !snapshot.Healthy || DateTime.UtcNow - snapshot.CheckedUtc > maxAge)
            {
                // Once per change of reason, not once per poll. This worker wakes on a 15-600s timer
                // and the reason is usually a broker that will be down for as long as it is down, so
                // the unconditional version turned one after-hours outage into 21 identical lines
                // carrying a five-clause reason each (2026-09-01, 19:39-19:59). The pause is not new
                // information every minute; it is one fact with a start and an end, and both of those
                // are worth a line.
                if (!string.Equals(_pausedReason, snapshot.Reason, StringComparison.Ordinal))
                {
                    _pausedReason = snapshot.Reason;
                    _logger.LogWarning(
                        "[PersistentOrders] {Count} intent(s) paused: reconciliation is not "
                        + "healthy/fresh: {Reason}", intents.Count, snapshot.Reason);
                }
                return;
            }

            if (_pausedReason is not null)
            {
                _logger.LogWarning(
                    "[PersistentOrders] Reconciliation is healthy again; {Count} intent(s) resume. The "
                    + "pause was: {Reason}", intents.Count, _pausedReason);
                _pausedReason = null;
            }

            var market = _calendar.GetStatus();
            var today = DateOnly.FromDateTime(market.PktNow);
            foreach (var original in intents)
            {
                ct.ThrowIfCancellationRequested();
                try { await MaintainAsync(original, snapshot, today, ct); }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _logger.LogError(ex,
                        "[PersistentOrders] {IntentId} ({Symbol}) failed its lifecycle pass.",
                        original.IntentId, original.Symbol);
                }
            }
        }
        finally
        {
            _runGate.Release();
        }
    }

    public Task RunAtMarketOpenAsync(MarketSessionOpenContext context, CancellationToken ct) =>
        RunNowAsync(ct);

    /// <summary>Today's PSX trading date — the date a placement's <c>SessionDate</c> is written in.</summary>
    private DateOnly Today() => DateOnly.FromDateTime(_calendar.GetStatus().PktNow);

    /// <param name="requestedBy">
    /// Who asked, in the words the intent's reason should carry. Null is the operator — every caller
    /// before pull-backs existed. A pulled-back take-profit is not the operator's doing, and recording
    /// it as theirs would make its timeline say something that did not happen.
    /// </param>
    public async Task<(bool Completed, string State, string Message)> CancelAsync(
        string intentId, CancellationToken ct = default, string? requestedBy = null)
    {
        var who = requestedBy ?? "the operator";
        await _runGate.WaitAsync(ct);
        try
        {
            var intent = await _repository.GetPersistentOrderAsync(intentId, ct);
            if (intent is null) return (false, "missing", "Persistent order was not found.");
            if (intent.IsTerminal) return (true, intent.State, $"Intent is already {intent.State}.");

            await _repository.TrySetPersistentOrderStateAsync(
                intentId,
                ["active", "placing", "resting", "partial", "attention", "expiring"],
                "cancelling", $"Cancellation requested by {who}.", ct);

            var placements = await _repository.GetPersistentOrderPlacementsAsync(intentId, ct);

            // Cancel the number the broker uses NOW. After the open a pre-open order's pending number is
            // refused as invalid — read as "gone" — while the order itself rests under its exchange id.
            // The last reconciliation is enough to know the link; it is a fact, and age does not undo it.
            // SettleVanishedOnCancelAsync repeats this on a fresh read for a link this one predates.
            // Best effort: it improves which number is cancelled, so its absence must never stop a cancel.
            if (_reconciliation?.Current is { Supported: true } known && _calendar is not null
                && (await AdoptRenumberingsAsync(intent, placements, known, Today(), ct)).Count > 0)
                placements = await _repository.GetPersistentOrderPlacementsAsync(intentId, ct);

            // Orders that stopped resting WITHOUT this system taking them off. An order can leave the
            // book by filling, so these are not evidence of a cancellation and must be settled against
            // the broker before this intent is written terminal — see the check below.
            var vanished = new List<string>();
            foreach (var orderNo in placements
                         .Select(p => p.BrokerOrderNo)
                         .Where(n => !string.IsNullOrWhiteSpace(n))
                         .Distinct(StringComparer.OrdinalIgnoreCase))
            {
                var cancelled = await _cancellations.CancelExactAsync(orderNo!, ct);
                if (!cancelled.Gone)
                {
                    await _repository.SetPersistentOrderProgressAsync(
                        intentId, intent.FilledQuantity, "cancelling", cancelled.Message, ct);
                    return (false, "cancelling", cancelled.Message);
                }

                if (cancelled.GoneUncancelled) vanished.Add(orderNo!);
            }

            // ── An order that vanished may have FILLED, and "cancelled" would say it did not ──────
            //
            // MEASURED 2026-09-21 on MWMP: a BUY filled at 11:54:29 and a cancel of that exact number
            // 27 seconds later came back "Invalid Order[...] to cancel". Gone is true and correct —
            // it is not resting — but the shares were bought. Writing a terminal `cancelled` with the
            // filled quantity read BEFORE the cancel closes the intent claiming nothing happened,
            // which is how a real position ends up with no record and no attached stop.
            //
            // A read rather than a rule about timing, because the 2026-09-09 case this behaviour was
            // built for — an order number from a previous trading day, cleared at that day's close —
            // is the common and benign one, and landing every such cancel in `attention` would be a
            // hurdle protecting nothing (§0.2). The broker can simply be asked which of the two it is.
            if (vanished.Count > 0)
            {
                var settled = await SettleVanishedOnCancelAsync(intent, vanished, ct);
                if (settled is { } outcome) return outcome;
            }

            // Re-read: the settle step above may have recorded fills this projection folds in, and the
            // pre-cancel figure would understate what the intent actually bought.
            var finalFilled = (await _repository.GetPersistentOrderAsync(intentId, ct))?.FilledQuantity
                              ?? intent.FilledQuantity;

            await _repository.SetPersistentOrderProgressAsync(
                intentId, finalFilled, "cancelled",
                $"Cancelled by {who}; no broker order remains outstanding.", ct);
            return (true, "cancelled", "Persistent order cancelled and outstanding placements verified gone.");
        }
        finally
        {
            _runGate.Release();
        }
    }

    /// <summary>
    /// Asks the broker what became of the order numbers that stopped resting without this system
    /// cancelling them, and returns a non-null outcome when the intent must NOT be written
    /// <c>cancelled</c>.
    ///
    /// <para>
    /// Three answers, and the middle one is the whole reason this exists:
    /// </para>
    ///
    /// <list type="bullet">
    ///   <item>The book cannot be read — <c>attention</c>. Ignorance about whether real shares moved
    ///   is not a cancellation, and this is the one place where invariant 4 has to run toward a
    ///   person rather than toward letting the order through.</item>
    ///   <item>The read shows the intent has filled more than it had — the order was taken off the
    ///   book by the market, not by us. Terminal state is <c>fulfilled</c> when the whole quantity
    ///   is accounted for and <c>attention</c> when only part is, because a partially filled intent
    ///   the operator asked to cancel has a residue somebody has to decide about.</item>
    ///   <item>Nothing filled — the order really is just gone, which is the ordinary stale-number
    ///   case from 2026-09-09. Null, and the caller writes <c>cancelled</c> as before.</item>
    /// </list>
    /// </summary>
    private async Task<(bool Completed, string State, string Message)?> SettleVanishedOnCancelAsync(
        PersistentOrderIntent intent, IReadOnlyList<string> vanished, CancellationToken ct)
    {
        var numbers = string.Join(", ", vanished.Select(n => "#" + n));

        BrokerReconciliationSnapshot snapshot;
        try
        {
            snapshot = await _brokerStateReader.ReadSnapshotAsync(ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            snapshot = BrokerReconciliationSnapshot.Unsupported(ex.Message);
        }

        if (!snapshot.Supported || !snapshot.Healthy)
        {
            var why =
                $"The broker reports no order {numbers}, but this system did not cancel it and the "
                + $"order book could not be read to find out whether it FILLED instead: {snapshot.Reason} "
                + "The intent is held for review rather than recorded as cancelled — check the broker's "
                + "own activity log before placing a replacement.";
            await _repository.SetPersistentOrderProgressAsync(
                intent.IntentId, intent.FilledQuantity, "attention", why, ct);
            _logger.LogWarning("[PersistentOrders] {IntentId} ({Symbol}): {Why}",
                intent.IntentId, intent.Symbol, why);
            return (false, "attention", why);
        }

        _reconciliation.Update(snapshot);
        if (snapshot.Fills.Count > 0) await _repository.RecordFillsAsync(snapshot.Fills, ct);

        // A vanished number may only have been RENUMBERED: the venue refuses a pre-open pending number
        // once the order has reached the exchange, and the order may still be resting there. Move to the
        // new number and cancel that before anything is written terminal — "cancelled" over a live
        // order is a sell or buy nothing tracks.
        var placements = await _repository.GetPersistentOrderPlacementsAsync(intent.IntentId, ct);
        var renumbered = _calendar is null
            ? []
            : await AdoptRenumberingsAsync(intent, placements, snapshot, Today(), ct);
        foreach (var (from, to) in renumbered)
        {
            if (!vanished.Contains(from, StringComparer.OrdinalIgnoreCase)) continue;
            if (!snapshot.OpenOrders.Any(o => o.Is(to)
                    && string.Equals(o.Symbol?.Trim(), intent.Symbol.Trim(), StringComparison.OrdinalIgnoreCase)))
                continue;

            var cancelled = await _cancellations.CancelExactAsync(to, ct);
            if (!cancelled.Gone)
            {
                await _repository.SetPersistentOrderProgressAsync(
                    intent.IntentId, intent.FilledQuantity, "cancelling", cancelled.Message, ct);
                return (false, "cancelling", cancelled.Message);
            }
        }

        // The projection folds the fills just recorded into FilledQuantity, which is what makes this a
        // measurement rather than a guess about what the vanished order did.
        var settled = await _repository.GetPersistentOrderAsync(intent.IntentId, ct) ?? intent;
        if (settled.FilledQuantity <= intent.FilledQuantity) return null;

        var complete = settled.FilledQuantity >= settled.Quantity;
        var state = complete ? "fulfilled" : "attention";
        var message = complete
            ? $"Not cancelled: order {numbers} had already FILLED. "
              + $"{settled.FilledQuantity:N0}/{settled.Quantity:N0} share(s) were bought, so the "
              + "intent is fulfilled rather than cancelled."
            : $"Not cancelled: order {numbers} had already filled in part. "
              + $"{settled.FilledQuantity:N0}/{settled.Quantity:N0} share(s) were bought and "
              + $"{settled.RemainingQuantity:N0} remain(s) unplaced. Held for review — decide whether "
              + "the position now held needs protecting before this intent is closed.";

        await _repository.SetPersistentOrderProgressAsync(
            intent.IntentId, settled.FilledQuantity, state, message, ct);
        _logger.LogWarning("[PersistentOrders] {IntentId} ({Symbol}): {Message}",
            intent.IntentId, intent.Symbol, message);
        _activity?.Warn("Orders", $"{intent.Symbol}: cancel found a fill, not a resting order", message, symbol: intent.Symbol);

        return (true, state, message);
    }

    /// <summary>
    /// Explicit operator recovery for a definitively failed attempt. A fresh, complete broker snapshot
    /// is mandatory and is searched for a matching resting order or fill before a second claim is made.
    /// Unknown/ambiguous outcomes never enter this path.
    /// </summary>
    public async Task<PersistentOrderRetryResult> RetryFailedTodayAsync(
        string intentId, string approvedBy, CancellationToken ct = default)
    {
        await _runGate.WaitAsync(ct);
        try
        {
            var intent = await _repository.GetPersistentOrderAsync(intentId, ct);
            if (intent is null)
                return new(false, false, "missing", "Persistent order was not found.");

            var today = DateOnly.FromDateTime(_calendar.GetStatus().PktNow);
            var placements = await _repository.GetPersistentOrderPlacementsAsync(intentId, ct);
            var latest = placements.LastOrDefault();
            if (!PersistentOrderDecisions.CanRetryFailedToday(
                    intent, latest, DateTime.UtcNow, today, out var eligibilityReason))
                return new(true, false, intent.State, eligibilityReason);

            var snapshot = await _brokerStateReader.ReadSnapshotAsync(ct);
            _reconciliation.Update(snapshot);
            if (!snapshot.Supported || !snapshot.Healthy)
            {
                return new(true, false, intent.State,
                    "The broker check was incomplete, so nothing was retried: " + snapshot.Reason);
            }

            intent = await _repository.GetPersistentOrderAsync(intentId, ct) ?? intent;
            if (intent.RemainingQuantity <= 0)
            {
                await _repository.SetPersistentOrderProgressAsync(
                    intentId, intent.FilledQuantity, "fulfilled",
                    $"Broker recheck confirmed the full {intent.Quantity} share(s) filled; no retry was sent.", ct);
                return new(true, false, "fulfilled", "The broker already reports the requested quantity filled.");
            }

            var prep = await PrepareRetryAsync(intent, placements, latest!, snapshot, ct);
            if (!prep.Ready)
            {
                if (!prep.RequiresAttention)
                    return new(true, false, intent.State, prep.Reason!);

                await _repository.SetPersistentOrderProgressAsync(
                    intentId, intent.FilledQuantity, "attention", prep.Reason!, ct);
                _activity?.Warn("Orders", $"{intent.Symbol}: retry stopped by broker evidence", prep.Reason!, symbol: intent.Symbol);
                return new(true, false, "attention", prep.Reason!);
            }

            var claim = await _repository.TryClaimPersistentOrderRetryAsync(intentId, today, ct);
            if (!claim.Acquired)
                return new(true, false, intent.State,
                    "The failed attempt changed while the broker was being checked; refresh before retrying.");

            var signal = intent.ToSignal(prep.Quantity);
            IReadOnlyList<IReadOnlyList<TradingSignal>> groups = [[signal]];
            var source = BuildSource(intent.IntentId, today, claim.Attempt);
            var policy = _policyProvider.Current();
            var approvalIntent = ApprovalIntent.Create(
                groups, source, policy.Version,
                TimeSpan.FromSeconds(Math.Max(10, _options.Value.ApprovalIntentTtlSeconds)));
            _intentRegistry.Register(approvalIntent);
            var authorization = ExecutionAuthorization.HostToolGate(approvedBy, approvalIntent);

            var result = await ExecuteClaimedAsync(
                intent, today, claim, authorization, ct, prep.Quantity);
            var saved = await _repository.GetPersistentOrderAsync(intentId, ct) ?? intent;
            return new(true, result.Accepted, saved.State, result.Reason, result.Execution?.ExecutionId);
        }
        finally
        {
            _runGate.Release();
        }
    }

    /// <summary>
    /// Explicit, attended resolution for an intent stuck in "attention" over a broker outcome from a
    /// PRIOR trading date. The broker's own activity API only reports the CURRENT trading day (see
    /// <c>AhkPortalClient.GetActivityLogAsync</c>), so once the day has turned over there is no
    /// evidence left for AgentFox to check itself — a live recheck of "today's" book proves nothing
    /// about what happened yesterday. Only a human who has checked the broker's own order
    /// history/statement outside the app can say what actually happened, so this method never
    /// infers an outcome; it only records what the operator attests to having verified.
    /// </summary>
    public async Task<PersistentOrderResolveResult> ResolveAttentionAsync(
        string intentId, string? resolution, int? filledQuantity, string note, string approvedBy,
        CancellationToken ct = default)
    {
        await _runGate.WaitAsync(ct);
        try
        {
            var intent = await _repository.GetPersistentOrderAsync(intentId, ct);
            if (intent is null)
                return new(false, false, "missing", "Persistent order was not found.");
            if (intent.State != "attention")
                return new(true, false, intent.State,
                    $"Only an intent in 'attention' can be resolved this way; this one is '{intent.State}'.");

            int confirmed;
            string newState;
            switch (resolution)
            {
                case "not_filled":
                    confirmed = intent.FilledQuantity;
                    newState = "active";
                    break;
                case "filled":
                    confirmed = intent.Quantity;
                    newState = "fulfilled";
                    break;
                case "partial":
                    if (filledQuantity is not { } q || q <= 0 || q >= intent.Quantity)
                        return new(true, false, intent.State,
                            $"A partial resolution needs a filled quantity between 1 and {intent.Quantity - 1}.");
                    confirmed = q;
                    newState = "partial";
                    break;
                default:
                    return new(true, false, intent.State,
                        "Resolution must be one of: not_filled, partial, filled.");
            }

            var reason = $"Operator {approvedBy} resolved the unobserved "
                + $"{intent.LastAttemptSessionDate:yyyy-MM-dd} outcome from a broker check outside the "
                + $"app: {resolution} ({confirmed}/{intent.Quantity} share(s)). Note: {note}";

            var applied = await _repository.SetPersistentOrderProgressAsync(
                intentId, confirmed, newState, reason, ct);
            if (!applied)
                return new(true, false, intent.State,
                    "The intent changed while resolving; refresh and retry.");

            var placements = await _repository.GetPersistentOrderPlacementsAsync(intentId, ct);
            await SettleUnobservedPlacementAsync(placements.LastOrDefault(),
                $"Outcome resolved by {approvedBy} from a broker check: {resolution}.", ct);

            _activity?.Info("Orders",
                $"{intent.Symbol}: attention resolved by {approvedBy} ({resolution})", reason, symbol: intent.Symbol);
            return new(true, true, newState, reason);
        }
        finally
        {
            _runGate.Release();
        }
    }

    /// <summary>
    /// Settles a persistent order's "attention" state left over from a PRIOR trading date using the
    /// account's own custody position as ground truth. Returns false (leaving the intent in
    /// "attention") only when no reconciliation snapshot exists from before the ambiguous placement —
    /// there is then genuinely no evidence to reason from, and only an operator who checks the
    /// broker's own history can resolve it (<see cref="ResolveAttentionAsync"/>).
    /// </summary>
    private async Task<bool> TryResolveAttentionFromHoldingsAsync(
        PersistentOrderIntent intent,
        PersistentOrderPlacement latestPlacement,
        BrokerReconciliationSnapshot snapshot,
        CancellationToken ct)
    {
        var baseline = await _repository.FindHoldingQuantityBeforeAsync(
            intent.Symbol, latestPlacement.CreatedUtc, ct);
        if (baseline is null) return false;

        var current = snapshot.Positions
            .FirstOrDefault(p => string.Equals(p.Symbol, intent.Symbol, StringComparison.OrdinalIgnoreCase))
            ?.Quantity ?? 0m;

        // BUY should only ever raise the position, SELL only ever lower it. A move the wrong way (an
        // unrelated trade in between) is treated the same as no move — it is not evidence THIS order
        // filled, and the conservative reading is "not filled".
        var delta = intent.Action.Equals("BUY", StringComparison.OrdinalIgnoreCase)
            ? current - baseline.Value
            : baseline.Value - current;

        if (delta <= 0)
        {
            var unchanged = $"Holdings for {intent.Symbol} are unchanged since before the "
                + $"{latestPlacement.SessionDate:yyyy-MM-dd} placement ({baseline.Value:0.##} -> "
                + $"{current:0.##} share(s)); treating that attempt as not filled and resuming daily retries.";
            if (await _repository.SetPersistentOrderProgressAsync(
                    intent.IntentId, intent.FilledQuantity, "active", unchanged, ct))
                await SettleUnobservedPlacementAsync(latestPlacement, unchanged, ct);
            _activity?.Info("Orders", $"{intent.Symbol}: attention auto-resolved (holdings unchanged)", unchanged, symbol: intent.Symbol);
            return true;
        }

        var filled = (int)Math.Min(delta, intent.RemainingQuantity);
        var newFilled = intent.FilledQuantity + filled;
        var newState = newFilled >= intent.Quantity ? "fulfilled" : "partial";
        var moved = $"Holdings for {intent.Symbol} moved from {baseline.Value:0.##} to {current:0.##} "
            + $"share(s) since the {latestPlacement.SessionDate:yyyy-MM-dd} placement — consistent with "
            + $"{filled} share(s) filling.";
        if (await _repository.SetPersistentOrderProgressAsync(intent.IntentId, newFilled, newState, moved, ct))
            await SettleUnobservedPlacementAsync(latestPlacement, moved, ct);
        _activity?.Warn("Orders",
            $"{intent.Symbol}: attention auto-resolved from holdings evidence ({filled} filled)", moved, symbol: intent.Symbol);
        return true;
    }

    /// <summary>
    /// Retires the ambiguous prior-date placement once its outcome has been settled, by an operator or
    /// from custody. Settling only the INTENT is not enough: <see
    /// cref="PersistentOrderDecisions.PriorOutcomeWasNotObserved"/> keys on this placement still reading
    /// <c>accepted</c>, so leaving it there flips the intent straight back to <c>attention</c> on the next
    /// pass and nothing is ever placed again (MLCF, 2026-09-28: resolved twice, never re-placed).
    /// <c>lapsed</c> is the state the end-of-day path writes for exactly this row had it been observed —
    /// a DAY order whose unfilled remainder, if any, lapsed at the close.
    /// </summary>
    private async Task SettleUnobservedPlacementAsync(
        PersistentOrderPlacement? placement, string message, CancellationToken ct)
    {
        if (placement is null
            || !string.Equals(placement.State, "accepted", StringComparison.OrdinalIgnoreCase))
            return;
        await _repository.SetPersistentOrderPlacementStateAsync(placement.PlacementId, "lapsed", message, ct);
    }

    /// <summary>
    /// Moves today's placements onto the number the broker now uses for their order, and returns what
    /// moved.
    ///
    /// <para>
    /// <b>The incident.</b> 2026-10-15, AHL, CNERGY: a keep-working SELL of 161 placed at 08:47, before
    /// the open, was acknowledged as pending order <c>5460</c>. At the open the exchange gave it
    /// <c>0010TMX4O3000PRF</c>, and it filled at 10:31 under that id — the only one the trade log ever
    /// reports. The placement still said <c>5460</c>, so the fill join found nothing, the card read
    /// "recorded no fill", the duplicate-entry warning fired on every new sell, and at the next open the
    /// intent would have sold the same 161 shares again. Every keep-working order from its SECOND day is
    /// placed pre-open, so this was every multi-day instruction that ever filled, not a corner. The same
    /// stale number also made Stop &amp; cancel ask the venue to cancel <c>5460</c>, which it refused as
    /// invalid — "gone" — while the real order could still be resting.
    /// </para>
    ///
    /// <para>
    /// Announced once per placement: the move is a compare-and-set on the old number, so the next pass
    /// finds nothing to move.
    /// </para>
    /// </summary>
    private async Task<IReadOnlyList<(string From, string To)>> AdoptRenumberingsAsync(
        PersistentOrderIntent intent,
        IReadOnlyList<PersistentOrderPlacement> placements,
        BrokerReconciliationSnapshot snapshot,
        DateOnly today,
        CancellationToken ct)
    {
        var moved = new List<(string, string)>();
        foreach (var (placement, to) in PersistentOrderDecisions.FindRenumberings(intent, placements, snapshot, today))
        {
            var from = placement.BrokerOrderNo!.Trim();
            if (!await _repository.RenumberPersistentOrderPlacementAsync(placement.PlacementId, from, to, ct))
                continue;

            moved.Add((from, to));
            var detail = $"The broker now reports order #{from} as #{to} (it was placed before the open, "
                + "and the exchange numbered it on arrival). Fills, the outstanding book and cancels are "
                + "matched on the new number from now on.";
            _logger.LogWarning("[PersistentOrders] {IntentId} ({Symbol}): {Detail}",
                intent.IntentId, intent.Symbol, detail);
            _activity?.Info("Orders", $"{intent.Symbol}: keep-working order #{from} is now #{to}", detail, symbol: intent.Symbol);
        }
        return moved;
    }

    /// <summary>
    /// The end-of-day backstop for a placement whose fill this ledger could not link. Returns true when
    /// the intent was held in <c>attention</c> instead of being lapsed.
    ///
    /// <para>
    /// <see cref="AdoptRenumberingsAsync"/> is the fix; this is for the day it does not apply — an
    /// adapter that cannot see the link, or a broker that renumbers some new way. Lapsing an unlinked
    /// fill is not a display bug: the next open places the whole quantity AGAIN. So a fill today on a
    /// number no order of this system owns, matching this placement's symbol, side, size and limit, holds
    /// the intent for a person. Nothing is credited — shape is not identity — and the existing next-day
    /// path settles an <c>attention</c> intent from custody, as it already does for any unobserved outcome.
    /// </para>
    /// </summary>
    private async Task<bool> HoldForUnlinkedFillAsync(
        PersistentOrderIntent intent,
        PersistentOrderPlacement placement,
        IReadOnlySet<string> ownNumbers,
        BrokerReconciliationSnapshot snapshot,
        CancellationToken ct)
    {
        var candidates = PersistentOrderDecisions.FindUnlinkedMatchingFills(intent, placement, ownNumbers, snapshot);
        if (candidates.Count == 0) return false;

        // A fill on another order THIS system placed (a dashboard order on the same stock) is not a
        // candidate; only the ledger can say which numbers those are.
        var ours = await _repository.FindOwnBrokerOrderNumbersAsync(
            candidates.Select(f => f.OrderNo).ToList(), ct);
        var unlinked = candidates.Where(f => !ours.Contains(f.OrderNo.Trim())).ToList();
        if (unlinked.Count == 0) return false;

        var described = string.Join("; ", unlinked.Select(f =>
            $"{f.Quantity:N0} at {f.Price:0.####} on order #{f.OrderNo}"));
        var reason =
            $"Not re-placed: today's order #{placement.BrokerOrderNo ?? "unknown"} is linked to no fill, but "
            + $"the broker reported {intent.Action.ToUpperInvariant()} {intent.Symbol} fill(s) that no order of "
            + $"this system placed and that match this one's side, size and limit ({described}). If that was "
            + $"this order, placing it again tomorrow would {intent.Action.ToLowerInvariant()} the same "
            + "shares twice, so it is held for review. It is settled from holdings on the next trading day, "
            + "or resolve it now.";
        await _repository.SetPersistentOrderProgressAsync(
            intent.IntentId, intent.FilledQuantity, "attention", reason, ct);
        _logger.LogWarning("[PersistentOrders] {IntentId} ({Symbol}): {Reason}",
            intent.IntentId, intent.Symbol, reason);
        _activity?.Warn("Orders", $"{intent.Symbol}: keep-working order held — a fill could not be linked", reason, symbol: intent.Symbol);
        return true;
    }

    private readonly record struct RetryPreparation(
        bool Ready, bool RequiresAttention, string? Reason, int Quantity);

    /// <summary>
    /// The safety checks a retry of today's failed attempt must pass before it may claim a new attempt:
    /// current SELL availability, no broker-side evidence the order already exists (duplicate guard),
    /// and the order window still accepting orders. Shared by the operator-triggered
    /// <see cref="RetryFailedTodayAsync"/> and the unattended <see cref="TryAutoRetryFailedTodayAsync"/>
    /// so the two paths can never drift on what counts as safe to retry.
    /// </summary>
    private async Task<RetryPreparation> PrepareRetryAsync(
        PersistentOrderIntent intent,
        IReadOnlyList<PersistentOrderPlacement> placements,
        PersistentOrderPlacement latestPlacement,
        BrokerReconciliationSnapshot snapshot,
        CancellationToken ct)
    {
        var quantity = intent.RemainingQuantity;
        if (intent.Action.Equals("SELL", StringComparison.OrdinalIgnoreCase))
        {
            var ownNumbers = placements
                .Select(p => p.BrokerOrderNo?.Trim())
                .Where(number => !string.IsNullOrWhiteSpace(number))
                .Select(number => number!)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            var availability = SellQuantityRule.Available(
                snapshot,
                intent.Symbol,
                DateTime.UtcNow,
                TimeSpan.FromSeconds(Math.Max(10, _options.Value.ReconciliationMaxAgeSeconds)),
                ownNumbers);
            if (!availability.Known)
                return new(false, false, availability.Reason + " Nothing was retried.", 0);
            quantity = PersistentOrderDecisions.QuantityToPlace(
                intent, intent.FilledQuantity, availability.AvailableQuantity);
            if (quantity <= 0)
                return new(false, false,
                    $"The broker check found no uncommitted {intent.Symbol} holding available to sell.", 0);
        }

        if (PersistentOrderDecisions.FindPossibleBrokerMatch(
                intent, latestPlacement, quantity, snapshot) is { } brokerEvidence)
        {
            return new(false, true,
                brokerEvidence + " The retry was stopped to avoid a duplicate order.", 0);
        }

        var window = _orderWindow.Evaluate();
        if (!window.Allowed)
            return new(false, false, "Nothing was retried: " + window.Reason, 0);

        return new(true, false, null, quantity);
    }

    /// <summary>
    /// Whether an UNATTENDED submission may go out on <paramref name="today"/> at all.
    ///
    /// <para>
    /// <b>This is deliberately NOT part of <see cref="OrderWindow"/>, and the asymmetry is the whole
    /// point.</b> The order window answers "will the venue take this", and on a non-trading day the
    /// answer is genuinely yes: AHL reports <c>OHO</c> on a Sunday (measured 2026-09-06), that state is
    /// in the accepting list, and an order submitted then is QUEUED BY THE VENUE AND SENT TO MARKET AT
    /// THE NEXT OPEN — confirmed by the account owner, not rejected as this code once assumed. An
    /// operator who places an order on a Sunday is choosing that, and must keep being allowed to: the
    /// standing product rule is that if the venue will take the order, send it rather than refusing on
    /// the venue's behalf.
    /// </para>
    ///
    /// <para>
    /// An unattended loop is the one caller that cannot choose it. Nobody is present, the decision was
    /// made on a previous session's information, and the result is a live order at Monday's open placed
    /// by a background timer over a weekend. So this worker requires a trading DAY of its own, and the
    /// operator paths — <see cref="RetryFailedTodayAsync"/> from the retry endpoint, and every manual
    /// order through <c>TradingManager</c> — are untouched and still gated by the venue alone.
    /// </para>
    ///
    /// <para>
    /// A trading DAY, not an open session: <see cref="IMarketCalendar.IsTradingDay"/> honours holidays
    /// and session overrides, and allows a Monday pre-open placement. Requiring <c>IsOpen</c> would
    /// forfeit exactly the queue priority at the open that accepting <c>OHO</c> exists to protect.
    /// </para>
    /// </summary>
    /// <remarks>
    /// Static and internal so the rule can be tested without standing up the whole worker, which has no
    /// test harness — the instance overload is the one the worker calls.
    /// </remarks>
    internal static bool MayPlaceUnattendedOn(IMarketCalendar calendar, DateOnly today) =>
        calendar.IsTradingDay(today);

    private bool MayPlaceUnattendedOn(DateOnly today) => MayPlaceUnattendedOn(_calendar, today);

    /// <summary>
    /// Unattended counterpart to <see cref="RetryFailedTodayAsync"/>, called once per poll cycle from
    /// <see cref="MaintainAsync"/> for a persistent order whose latest attempt today definitively
    /// failed. Retries ONLY when the policy ladder already authorises unattended execution for this
    /// order — the same <see cref="ApprovalGate.Decide"/> check a fresh attempt goes through. In any
    /// other mode this declines without acting, exactly as if nobody had asked, and the order is left
    /// for a human to retry by hand or for the next trading date — an unattended background loop must
    /// never grant itself the authority a human-clicked retry claims via HostToolGate.
    /// Returns true when it recorded a terminal-for-this-pass outcome (a retry attempt, or an
    /// "attention" state from duplicate broker evidence) so the caller must not overwrite it with the
    /// generic "waits for next date" message.
    /// </summary>
    private async Task<bool> TryAutoRetryFailedTodayAsync(
        PersistentOrderIntent intent,
        IReadOnlyList<PersistentOrderPlacement> placements,
        PersistentOrderPlacement latestPlacement,
        BrokerReconciliationSnapshot snapshot,
        DateOnly today,
        CancellationToken ct)
    {
        // An unattended retry is a submission like any other — see MayPlaceUnattendedOn. Returning
        // false leaves the caller's "waits for the next trading date" message, which is exactly true.
        if (!MayPlaceUnattendedOn(today)) return false;

        if (!PersistentOrderDecisions.CanRetryFailedToday(
                intent, latestPlacement, DateTime.UtcNow, today, out _))
            return false;

        // WHY the broker refused decides whether waiting can help at all — see OrderRejectionOutlook.
        // Checked before the backoff, because a refusal that can never clear should not be scheduled
        // for later; it should stop and say so.
        var outlook = OrderRejectionOutlook.Classify(latestPlacement.Message);
        if (outlook is not RejectionOutlook.RetryToday)
        {
            var explanation = OrderRejectionOutlook.Explain(outlook, latestPlacement.Message)!;

            // Never -> attention, which MayAttempt and CanRetryFailedToday both refuse, so nothing
            // automatic touches this intent again until a person resolves it. Tomorrow -> left active:
            // LastAttemptSessionDate already makes it ineligible for the rest of today and eligible on
            // the next trading date, so the "wait a day" case needs no new durable state at all.
            var state = outlook is RejectionOutlook.Never
                ? "attention"
                : intent.FilledQuantity > 0 ? "partial" : "active";

            // ANNOUNCE THE DECISION ONCE, NOT ONCE PER POLL CYCLE. This branch is reached on EVERY
            // pass for the rest of the day — MaintainAsync calls it every PersistentOrderPollSeconds
            // (60) and the outlook does not change — so writing and logging unconditionally produced
            // ~360 identical rows a day per stopped intent. MEASURED 2026-09-10: one BUXL intent
            // refused Over_Price_Limit at 09:34 emitted the same Warn 27 times in the 26 minutes the
            // log covers, burying an unrelated protective-stop failure that was live at the time.
            //
            // The damage is not merely noise. This same Warn goes to the ACTIVITY LOG, which is the
            // one surface an operator reads to find out why nothing happened — the reason it was put
            // there in the first place. A single repeating row crowds out everything else on it, so
            // the change that made a stopped retry visible was also making the rest invisible.
            //
            // The intent's own row is the idempotency record: re-announce only when what we would
            // write differs from what is already stored. A genuinely new refusal carries different
            // broker text and so still speaks up.
            var alreadyRecorded =
                string.Equals(intent.State, state, StringComparison.Ordinal)
                && string.Equals(intent.StateReason, explanation, StringComparison.Ordinal);

            if (!alreadyRecorded)
            {
                await _repository.SetPersistentOrderProgressAsync(
                    intent.IntentId, intent.FilledQuantity, state, explanation, ct);

                // The activity log is where an operator looks to find out why nothing happened, and a
                // stopped retry is precisely the case where silence reads as the system still working
                // on it. Warn rather than Info: this needs a decision from somebody.
                _activity?.Warn("Orders",
                    $"{intent.Symbol}: {OrderRejectionOutlook.Label(outlook)}", explanation, symbol: intent.Symbol);
                _logger.LogWarning(
                    "[PersistentOrders] {Symbol} ({IntentId}): {Label}. Broker said: {Reason}",
                    intent.Symbol, intent.IntentId, OrderRejectionOutlook.Label(outlook),
                    latestPlacement.Message);
            }

            // TRUE either way. The pass is still claimed: the decision stands whether or not this
            // call is the one that announced it, and returning false would let the caller overwrite
            // the stored reason with its generic "waits for the next trading date" message.
            return true;
        }

        // Repeated failures back off — see PersistentOrderDecisions.AutoRetryDelayFor for the schedule
        // and the live incident that produced it. Returning TRUE claims the pass: the caller's
        // fall-through would otherwise overwrite this reason with "eligible on the next trading date",
        // which is exactly wrong while a retry is still due later today.
        if (!PersistentOrderDecisions.AutoRetryIsDue(
                placements, today, DateTime.UtcNow, out var backoffReason))
        {
            await _repository.SetPersistentOrderProgressAsync(
                intent.IntentId, intent.FilledQuantity,
                intent.FilledQuantity > 0 ? "partial" : "active", backoffReason, ct);
            return true;
        }

        var prep = await PrepareRetryAsync(intent, placements, latestPlacement, snapshot, ct);
        if (!prep.Ready)
        {
            if (!prep.RequiresAttention) return false;

            await _repository.SetPersistentOrderProgressAsync(
                intent.IntentId, intent.FilledQuantity, "attention", prep.Reason!, ct);
            _activity?.Warn("Orders", $"{intent.Symbol}: retry stopped by broker evidence", prep.Reason!, symbol: intent.Symbol);
            return true;
        }

        var signal = intent.ToSignal(prep.Quantity);
        IReadOnlyList<IReadOnlyList<TradingSignal>> groups = [[signal]];
        var source = BuildSource(intent.IntentId, today, intent.AttemptCount + 1);
        var approval = _approvals.Decide(
            groups, source,
            new ApprovalContext(null, "persistent-order-retry", intent.OperatorOriginated));
        if (!approval.MayProceed) return false;

        var claim = await _repository.TryClaimPersistentOrderRetryAsync(intent.IntentId, today, ct);
        if (!claim.Acquired) return false;

        await ExecuteClaimedAsync(intent, today, claim, approval.Authorization, ct, prep.Quantity);
        return true;
    }

    /// <summary>
    /// Writes an intent <c>expired</c> and says so — in the activity log, and to every
    /// <see cref="IPersistentOrderObserver"/>.
    ///
    /// <para>
    /// The one place an intent expires, because there used to be three and none of them told anybody.
    /// A fulfilled intent wrote an activity row; an expired one wrote only its own state, so a standing
    /// instruction could end with shares unbought and the only record was a row on a screen nobody was
    /// looking at. Expiry is the one terminal outcome no broker event reports.
    /// </para>
    ///
    /// <para>
    /// Observers are told after the write and never before it, so an announcement cannot describe an
    /// intent that then failed to be marked. Each gets a bounded slice of time and its own try/catch: a
    /// slow channel must not hold the run gate, and a formatter that throws must not abort the pass for
    /// every intent after this one.
    /// </para>
    /// </summary>
    private async Task MarkExpiredAsync(PersistentOrderIntent intent, string reason, CancellationToken ct)
    {
        await _repository.SetPersistentOrderProgressAsync(intent.IntentId,
            intent.FilledQuantity, "expired", reason, ct);

        // Re-read: the projection folds in every recorded fill, which is the figure worth reporting.
        var expired = await _repository.GetPersistentOrderAsync(intent.IntentId, ct)
                      ?? intent with { State = "expired", StateReason = reason };

        _activity?.Warn("Orders", $"{expired.Symbol}: persistent order expired",
            $"{expired.Action} {expired.FilledQuantity:N0}/{expired.Quantity:N0} share(s) filled; "
            + $"{expired.RemainingQuantity:N0} unfilled. {reason}", symbol: expired.Symbol);

        foreach (var observer in _observers)
        {
            try
            {
                await observer.ExpiredAsync(expired, reason, ct).WaitAsync(IPersistentOrderObserver.Budget, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                _logger.LogWarning(ex,
                    "[PersistentOrders] {IntentId} ({Symbol}): the expiry notification failed in "
                    + "{Observer}; the intent is expired regardless.",
                    expired.IntentId, expired.Symbol, observer.GetType().Name);
            }
        }
    }

    private async Task MaintainAsync(
        PersistentOrderIntent original,
        BrokerReconciliationSnapshot snapshot,
        DateOnly today,
        CancellationToken ct)
    {
        // Re-read because repository projection folds newly-recorded fills into FilledQuantity.
        var intent = await _repository.GetPersistentOrderAsync(original.IntentId, ct) ?? original;
        var placements = await _repository.GetPersistentOrderPlacementsAsync(intent.IntentId, ct);

        // FIRST, before anything reads a placement's number: a number the broker has since replaced
        // matches no fill, no resting order and no cancel, so every decision below would be taken
        // about an order that, as far as this ledger can see, has vanished. See AdoptRenumberingsAsync.
        if ((await AdoptRenumberingsAsync(intent, placements, snapshot, today, ct)).Count > 0)
        {
            intent = await _repository.GetPersistentOrderAsync(original.IntentId, ct) ?? intent;
            placements = await _repository.GetPersistentOrderPlacementsAsync(intent.IntentId, ct);
        }

        var ownNumbers = placements
            .Select(p => p.BrokerOrderNo?.Trim())
            .Where(n => !string.IsNullOrWhiteSpace(n))
            .Select(n => n!)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        // Either identifier — a triggered kept-working STOPLOSS leads with the long exchange id while
        // the number we recorded moves to the second column. See BrokerWorkingOrder.Is.
        var ownOpen = snapshot.OpenOrders
            .Where(o => o.IsAnyOf(ownNumbers))
            .ToList();

        if (intent.FilledQuantity >= intent.Quantity)
        {
            if (ownOpen.Count > 0)
            {
                foreach (var open in ownOpen)
                {
                    var cancelled = await _cancellations.CancelExactAsync(open.OrderNo, ct);
                    if (!cancelled.Gone)
                    {
                        await _repository.SetPersistentOrderProgressAsync(intent.IntentId,
                            intent.FilledQuantity, "attention",
                            "The requested quantity is filled but a broker order may still be resting. "
                            + cancelled.Message, ct);
                        return;
                    }
                }
            }

            await _repository.SetPersistentOrderProgressAsync(intent.IntentId,
                intent.FilledQuantity, "fulfilled",
                $"Fully filled: {intent.FilledQuantity}/{intent.Quantity} share(s).", ct);
            _activity?.Info("Orders", $"{intent.Symbol}: persistent order fulfilled",
                $"{intent.FilledQuantity:N0}/{intent.Quantity:N0} share(s) filled.", symbol: intent.Symbol);
            return;
        }

        if (intent.State == "placing")
        {
            // The order may well have reached the broker — this state means we stopped before learning.
            // Try to find it before falling back to "a human must check", because the fallback used to
            // be permanent: nothing else in this worker ever looks for an order it cannot name.
            if (await TryAdoptOrphanAsync(intent, placements, snapshot, ct)) return;

            await _repository.SetPersistentOrderProgressAsync(intent.IntentId,
                intent.FilledQuantity, "attention",
                "A placement was claimed but no result was recorded, usually because the process "
                + "stopped during submission. "
                + DescribeOrphanSearch(intent, placements, snapshot, submissionUnaccountedFor: true), ct);
            return;
        }

        if (intent.State is "expiring" or "cancelling")
        {
            if (ownOpen.Count == 0)
            {
                // "No order remains" is a claim about the BROKER, and ownOpen only knows the numbers this
                // ledger managed to write down. Measured 2026-09-01: a cancel was refused because the one
                // recorded number was stale, and this branch then reported the intent "cancelled; no
                // native order remains outstanding" while a 50-share SELL went on resting at the venue
                // and blocking every further sell. An unrecorded order is not an absent order — the
                // unknown-is-never-zero rule, applied to our own bookkeeping.
                if (await TryAdoptOrphanAsync(intent, placements, snapshot, ct)) return;

                var unclaimed = PersistentOrderDecisions.FindUnclaimedBrokerOrders(
                    intent, placements, snapshot);
                if (unclaimed.Count > 0)
                {
                    await _repository.SetPersistentOrderProgressAsync(intent.IntentId,
                        intent.FilledQuantity, "attention",
                        $"Not marked {(intent.State == "cancelling" ? "cancelled" : "expired")}: no "
                        + "order of ours could be named, but the broker is still resting "
                        + $"{DescribeCandidates(unclaimed)} on {intent.Symbol}. Cancel the right one by "
                        + "its number, or confirm it is not this order's.", ct);
                    return;
                }

                if (intent.State == "cancelling")
                    await _repository.SetPersistentOrderProgressAsync(intent.IntentId,
                        intent.FilledQuantity, "cancelled",
                        "Intent cancelled; no native order remains outstanding.", ct);
                else
                    await MarkExpiredAsync(intent,
                        $"Expired with {intent.RemainingQuantity} share(s) unfilled; no native order "
                        + "remains outstanding.", ct);
            }
            return;
        }

        if (DateTime.UtcNow >= intent.ExpiresUtc)
        {
            if (ownOpen.Count == 0)
            {
                await MarkExpiredAsync(intent,
                    $"Expired with {intent.RemainingQuantity} share(s) unfilled.", ct);
                return;
            }

            await _repository.TrySetPersistentOrderStateAsync(intent.IntentId,
                ["active", "resting", "partial", "attention"], "expiring",
                "Expiry reached; cancelling the still-resting native order.", ct);
            foreach (var open in ownOpen)
            {
                var cancelled = await _cancellations.CancelExactAsync(open.OrderNo, ct);
                if (!cancelled.Gone)
                {
                    await _repository.SetPersistentOrderProgressAsync(intent.IntentId,
                        intent.FilledQuantity, "expiring", cancelled.Message, ct);
                    return;
                }
            }
            await MarkExpiredAsync(intent,
                $"Expired with {intent.RemainingQuantity} share(s) unfilled; resting order cancelled.", ct);
            return;
        }

        if (intent.State == "attention")
        {
            // Exact evidence can safely settle an earlier unknown outcome; absence cannot.
            if (ownOpen.Count > 0)
            {
                await _repository.SetPersistentOrderProgressAsync(intent.IntentId,
                    intent.FilledQuantity, intent.FilledQuantity > 0 ? "partial" : "resting",
                    "The previously unknown placement is now visible in the outstanding book.", ct);
                return;
            }

            // The broker's own activity log only ever reports TODAY (see
            // AhkPortalClient.GetActivityLogAsync), so once the ambiguous trading date has passed there
            // is nothing left there to check. Custody holdings are a different, independent signal that
            // does not expire overnight: comparing what the account holds now against what it held right
            // before the ambiguous placement is ground truth about whether that order actually moved a
            // position, without guessing from silence. This is what keeps a persistent order genuinely
            // unattended day to day — ResolveAttentionAsync (an explicit operator action) remains the
            // fallback for the rare case where no reconciliation snapshot exists that far back at all.
            if (intent.LastAttemptSessionDate is { } priorDate && priorDate < today
                && placements.LastOrDefault(p => p.SessionDate == priorDate) is { } attentionPlacement)
            {
                await TryResolveAttentionFromHoldingsAsync(intent, attentionPlacement, snapshot, ct);
            }
            return;
        }

        if (ownOpen.Count > 0)
        {
            await _repository.SetPersistentOrderProgressAsync(intent.IntentId,
                intent.FilledQuantity, intent.FilledQuantity > 0 ? "partial" : "resting",
                $"Broker order #{ownOpen[0].OrderNo} is resting; "
                + $"{intent.RemainingQuantity} share(s) remain in the overall intent.", ct);
            return;
        }

        var latestPlacement = placements.LastOrDefault();
        if (PersistentOrderDecisions.PriorOutcomeWasNotObserved(intent, latestPlacement, today))
        {
            var priorDate = intent.LastAttemptSessionDate!.Value;
            await _repository.SetPersistentOrderProgressAsync(intent.IntentId,
                intent.FilledQuantity, "attention",
                $"Order #{latestPlacement!.BrokerOrderNo ?? "unknown"} was accepted on "
                + $"{priorDate:yyyy-MM-dd}, but its end-of-day outcome was not observed. "
                + "Automation stopped rather than risk duplicating a fill that occurred while "
                + "reconciliation was offline.", ct);
            return;
        }

        if (intent.LastAttemptSessionDate == today)
        {
            var marketNow = _calendar.GetStatus();
            // NextOpenPkt now projects across weekends and holidays. Today's session has ended when
            // the next opening belongs to a later trading date; a same-day opening is Friday's prayer
            // break, which is not the end of the trading date.
            var dayEnded = !marketNow.IsOpen
                && (marketNow.NextOpenPkt is null
                    || DateOnly.FromDateTime(marketNow.NextOpenPkt.Value) > today);

            // The break CLEARS the venue's book (every pending order is cancelled at 12:00), so the
            // morning's order is gone for a reason that is neither a fill nor a refusal, and the
            // afternoon sitting is owed a placement. Until 2026-12-11 it fell through to "eligible on the
            // next trading date" and sat the afternoon out. See PersistentOrderDecisions.ClearedAtBreak.
            if (!dayEnded
                && PersistentOrderDecisions.ClearedAtBreak(latestPlacement, today,
                       _calendar.SessionsOn(today), marketNow.PktNow, snapshot.CheckedUtc) is { } cleared)
            {
                await PlaceAgainAfterBreakAsync(
                    intent, latestPlacement!, cleared, marketNow.IsOpen, ownNumbers, snapshot, today, ct);
                return;
            }

            if (latestPlacement?.State == "accepted" && dayEnded)
            {
                // Lapsing is what makes tomorrow place the whole quantity again, so it must not happen
                // on the strength of a fill this ledger merely failed to link. See HoldForUnlinkedFillAsync.
                if (await HoldForUnlinkedFillAsync(intent, latestPlacement, ownNumbers, snapshot, ct))
                    return;

                await _repository.SetPersistentOrderPlacementStateAsync(
                    latestPlacement.PlacementId, "lapsed",
                    "The trading date ended with no native order outstanding; its unfilled remainder lapsed.", ct);
            }
            else if (string.Equals(latestPlacement?.State, "failed", StringComparison.OrdinalIgnoreCase)
                     && !dayEnded
                     && await TryAutoRetryFailedTodayAsync(intent, placements, latestPlacement!, snapshot, today, ct))
            {
                return;
            }

            await _repository.SetPersistentOrderProgressAsync(intent.IntentId,
                intent.FilledQuantity,
                intent.FilledQuantity > 0 ? "partial" : "active",
                intent.FilledQuantity > 0
                    ? $"Partially filled ({intent.FilledQuantity}/{intent.Quantity}); the native order "
                      + "is no longer outstanding. The remainder waits for the next trading date."
                    : "Today's native order is no longer outstanding and recorded no fill. The next "
                      + "placement is eligible on the next trading date.", ct);
            return;
        }

        // The trading-day check comes FIRST and is this worker's own; the order window is the venue's
        // answer and cannot stand in for it. See MayPlaceUnattendedOn.
        if (!MayPlaceUnattendedOn(today)) return;

        if (!_orderWindow.Evaluate().Allowed) return;

        if (!PersistentOrderDecisions.MayAttempt(
                intent, DateTime.UtcNow, today, ownOrderIsResting: false, out _))
            return;

        if (await PrepareUnattendedPlacementAsync(intent, ownNumbers, snapshot, today, ct) is not { } ready)
            return;

        await PlaceAsync(intent, today, ready.Authorization, ct, ready.Quantity);
    }

    /// <summary>
    /// The checks every UNATTENDED placement passes before it claims an attempt: what a SELL may still
    /// sell, the quantity left to place, and the approval ladder. Each refusal is written onto the intent
    /// and answered null. Shared by the day's first placement and the one after a break
    /// (<see cref="PlaceAgainAfterBreakAsync"/>), so the two cannot drift on what is safe to send.
    /// </summary>
    private async Task<(int Quantity, ExecutionAuthorization? Authorization)?> PrepareUnattendedPlacementAsync(
        PersistentOrderIntent intent,
        IReadOnlySet<string> ownNumbers,
        BrokerReconciliationSnapshot snapshot,
        DateOnly today,
        CancellationToken ct)
    {
        int? availableToSell = null;
        if (intent.Action.Equals("SELL", StringComparison.OrdinalIgnoreCase))
        {
            var availability = SellQuantityRule.Available(
                snapshot,
                intent.Symbol,
                DateTime.UtcNow,
                TimeSpan.FromSeconds(Math.Max(
                    10, _options.Value.ReconciliationMaxAgeSeconds)),
                ownNumbers);
            if (!availability.Known)
            {
                await _repository.SetPersistentOrderProgressAsync(intent.IntentId,
                    intent.FilledQuantity, intent.FilledQuantity > 0 ? "partial" : "active",
                    availability.Reason + " No recurring order was placed.", ct);
                return null;
            }
            availableToSell = availability.AvailableQuantity;
        }

        var quantity = PersistentOrderDecisions.QuantityToPlace(
            intent, intent.FilledQuantity, availableToSell);
        if (quantity <= 0)
        {
            await _repository.SetPersistentOrderProgressAsync(intent.IntentId,
                intent.FilledQuantity, intent.FilledQuantity > 0 ? "partial" : "active",
                "No uncommitted holding is currently available for this recurring SELL; no order was placed.", ct);
            return null;
        }

        var signal = intent.ToSignal(quantity);
        IReadOnlyList<IReadOnlyList<TradingSignal>> groups = [[signal]];
        var source = BuildSource(intent.IntentId, today, intent.AttemptCount + 1);
        var approval = _approvals.Decide(groups, source,
            new ApprovalContext(null, "persistent-order", intent.OperatorOriginated));
        if (!approval.MayProceed)
        {
            await _repository.SetPersistentOrderProgressAsync(intent.IntentId,
                intent.FilledQuantity, intent.FilledQuantity > 0 ? "partial" : "active",
                $"Ready to place, but unattended execution is not authorised: {approval.Reason}", ct);
            return null;
        }

        return (quantity, approval.Authorization);
    }

    /// <summary>
    /// Today's order was cleared by the venue at a break (<see cref="PersistentOrderDecisions.ClearedAtBreak"/>):
    /// closes that placement as lapsed and, once the next sitting is open, places the remainder again.
    ///
    /// <para>
    /// The lapse goes through <see cref="HoldForUnlinkedFillAsync"/> first, exactly as the close's does: a
    /// fill this ledger failed to link would otherwise be bought or sold a second time this afternoon. The
    /// new attempt is claimed by <c>TryClaimPersistentOrderAfterBreakAsync</c>, which only succeeds while
    /// today's latest attempt is that lapsed one, so two passes cannot both place. It is unattended, so it
    /// takes the same trading-day, order-window and approval checks as the day's first placement.
    /// </para>
    /// </summary>
    private async Task PlaceAgainAfterBreakAsync(
        PersistentOrderIntent intent,
        PersistentOrderPlacement latestPlacement,
        BreakClearance cleared,
        bool marketIsOpen,
        IReadOnlySet<string> ownNumbers,
        BrokerReconciliationSnapshot snapshot,
        DateOnly today,
        CancellationToken ct)
    {
        if (latestPlacement.State == "accepted")
        {
            if (await HoldForUnlinkedFillAsync(intent, latestPlacement, ownNumbers, snapshot, ct))
                return;

            await _repository.SetPersistentOrderPlacementStateAsync(latestPlacement.PlacementId, "lapsed",
                $"The venue cleared its book at the {cleared.BreakAt:HH:mm} break with this order still resting.", ct);
            _logger.LogWarning(
                "[PersistentOrders] {Symbol} ({IntentId}): order #{OrderNo} was cleared by the venue at the "
                + "{BreakAt:HH:mm} break; {Remaining} share(s) are placed again from {ResumesAt:HH:mm}.",
                intent.Symbol, intent.IntentId, latestPlacement.BrokerOrderNo ?? "unknown", cleared.BreakAt,
                intent.RemainingQuantity, cleared.ResumesAt);
            _activity?.Info("Orders", $"{intent.Symbol}: keep-working order cleared at the break",
                $"The exchange cancelled every pending order at {cleared.BreakAt:HH:mm}. "
                + $"{intent.RemainingQuantity:N0} share(s) are placed again when trading resumes at {cleared.ResumesAt:HH:mm}.",
                symbol: intent.Symbol);
        }

        var state = intent.FilledQuantity > 0 ? "partial" : "active";
        var waiting = $"The exchange cleared today's order at the {cleared.BreakAt:HH:mm} break. "
            + $"{intent.RemainingQuantity} share(s) are placed again when trading resumes at {cleared.ResumesAt:HH:mm}.";
        if (!string.Equals(intent.State, state, StringComparison.Ordinal)
            || !string.Equals(intent.StateReason, waiting, StringComparison.Ordinal))
            await _repository.SetPersistentOrderProgressAsync(intent.IntentId, intent.FilledQuantity, state, waiting, ct);

        if (!marketIsOpen || !MayPlaceUnattendedOn(today)) return;
        if (!_orderWindow.Evaluate().Allowed) return;
        if (DateTime.UtcNow >= intent.ExpiresUtc || intent.RemainingQuantity <= 0) return;

        if (await PrepareUnattendedPlacementAsync(intent, ownNumbers, snapshot, today, ct) is not { } ready)
            return;

        var claim = await _repository.TryClaimPersistentOrderAfterBreakAsync(intent.IntentId, today, ct);
        if (!claim.Acquired) return;

        await ExecuteClaimedAsync(intent, today, claim, ready.Authorization, ct, ready.Quantity);
    }

    private async Task<PersistentOrderSubmissionResult> PlaceAsync(
        PersistentOrderIntent intent,
        DateOnly sessionDate,
        ExecutionAuthorization? authorization,
        CancellationToken ct,
        int? quantityOverride = null)
    {
        var quantity = quantityOverride ?? intent.RemainingQuantity;
        if (quantity <= 0)
            return new(true, intent, null, "The order is already fully filled.");

        var claim = await _repository.TryClaimPersistentOrderAttemptAsync(
            intent.IntentId, sessionDate, ct);
        if (!claim.Acquired)
            return new(false, intent, null,
                $"A placement was already claimed for {sessionDate:yyyy-MM-dd}.");

        return await ExecuteClaimedAsync(
            intent, sessionDate, claim, authorization, ct, quantity);
    }

    private async Task<PersistentOrderSubmissionResult> ExecuteClaimedAsync(
        PersistentOrderIntent intent,
        DateOnly sessionDate,
        PersistentOrderAttemptClaim claim,
        ExecutionAuthorization? authorization,
        CancellationToken ct,
        int quantity)
    {

        var signal = intent.ToSignal(quantity);
        IReadOnlyList<IReadOnlyList<TradingSignal>> groups = [[signal]];
        var source = BuildSource(intent.IntentId, sessionDate, claim.Attempt);
        TradingExecutionResult execution;
        try
        {
            execution = await _manager.ExecuteGroupsAsync(groups, source, authorization, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            var unknown = new PersistentOrderPlacement
            {
                PlacementId = Guid.NewGuid().ToString("N"),
                IntentId = intent.IntentId,
                SessionDate = sessionDate,
                Attempt = claim.Attempt,
                Quantity = quantity,
                State = "unknown",
                RequestedPrice = intent.Price,
                Message = ex.Message
            };
            await _repository.RecordPersistentOrderPlacementAsync(unknown, "attention",
                $"Submission threw and may have reached the broker: {ex.Message}", ct);
            return new(false, intent, null, unknown.Message!);
        }

        var result = execution.Groups.SelectMany(g => g).FirstOrDefault();
        var message = result?.Message ?? execution.Reason;
        var isUnknown = (!execution.Executed
                         && execution.Reason.Contains("unknown", StringComparison.OrdinalIgnoreCase))
                        || message.Contains("unknown", StringComparison.OrdinalIgnoreCase)
                        || message.Contains("unconfirmed", StringComparison.OrdinalIgnoreCase);
        var accepted = execution.Executed && result is { Success: true };
        var submittedQuantity = result?.Quantity ?? quantity;
        var placement = new PersistentOrderPlacement
        {
            PlacementId = Guid.NewGuid().ToString("N"),
            IntentId = intent.IntentId,
            SessionDate = sessionDate,
            Attempt = claim.Attempt,
            Quantity = submittedQuantity,
            BrokerOrderNo = result?.OrderId,
            ExecutionId = execution.ExecutionId,
            State = accepted ? "accepted" : isUnknown ? "unknown" : "failed",
            RequestedPrice = result?.RequestedPrice ?? intent.Price,
            SubmittedPrice = result?.SubmittedPrice,
            Message = message
        };
        var nextState = accepted ? "resting" : isUnknown ? "attention" : "active";
        var reason = accepted
            ? $"Broker accepted order #{result!.OrderId ?? "unknown"} for {submittedQuantity} share(s)."
            : isUnknown
                ? $"Broker outcome is unknown; automation stopped: {message}"
                : $"No order was placed for this trading date: {message}";
        await _repository.RecordPersistentOrderPlacementAsync(
            placement, nextState, reason, ct);

        _activity?.Record(accepted ? ActivityLevel.Info : ActivityLevel.Warn, "Orders",
            accepted
                ? $"{intent.Symbol}: persistent {intent.Action} placed ({quantity:N0})"
                : $"{intent.Symbol}: persistent order not placed",
            reason);
        return new(accepted, intent, execution, reason);
    }

    /// <summary>
    /// Writes an unaccounted-for broker order onto this intent when the evidence identifies exactly one.
    ///
    /// <para>
    /// The argument has two halves and BOTH are required. First, this intent is known to have sent
    /// something whose outcome was never recorded
    /// (<see cref="PersistentOrderDecisions.HasUnaccountedSubmission"/>) — so an order of ours is missing,
    /// not merely imaginable. Second, exactly one resting order matches its shape and is claimed by no
    /// placement row. One unexplained submission and one unexplained order is an identification; either
    /// alone is a guess.
    /// </para>
    ///
    /// <para>
    /// <b>Two candidates are never resolved by picking one.</b> The caller reports them and stops. This
    /// is the same refusal as <c>BrokerChargeKey.Resolve</c> and <c>ProtectiveStopDecisions</c>'
    /// ambiguity handling, for the same reason: acting on the wrong order number cancels somebody else's
    /// order, and that is not recoverable by retrying.
    /// </para>
    ///
    /// <para>
    /// What it writes is a placement row in the ordinary shape, so cancel, expiry and reconciliation all
    /// start working on this intent again with no special cases. The row's message records that the
    /// number was matched by shape rather than reported by the broker, because that distinction is the
    /// difference between a measurement and an inference and must survive into the audit trail.
    /// </para>
    /// </summary>
    private async Task<bool> TryAdoptOrphanAsync(
        PersistentOrderIntent intent,
        IReadOnlyList<PersistentOrderPlacement> placements,
        BrokerReconciliationSnapshot snapshot,
        CancellationToken ct)
    {
        var today = DateOnly.FromDateTime(_calendar.GetStatus().PktNow);
        if (PersistentOrderDecisions.PlanAdoption(intent, placements, snapshot, today)
            is not { } adoption)
            return false;

        // Recorded through the ordinary path so the intent's own state moves with it. The write requires
        // the intent to be in a claimable state, so a concurrent change simply leaves the intent as it
        // was and another pass tries again — the safe outcome.
        await _repository.RecordPersistentOrderPlacementAsync(
            adoption.Placement, "resting", adoption.Reason, ct);

        _activity?.Warn("Orders", $"{intent.Symbol}: adopted unrecorded broker order", adoption.Reason, symbol: intent.Symbol);
        return true;
    }

    private static string DescribeCandidates(IReadOnlyList<BrokerWorkingOrder> candidates) =>
        string.Join(", ", candidates.Select(order =>
            $"#{order.OrderNo} ({order.Side} {order.RemainingQuantity?.ToString() ?? "?"}"
            + $"{(order.Price is { } price ? $" @ {price}" : "")})"));

    /// <summary>
    /// Describes the search for an order this intent cannot name.
    ///
    /// <para>
    /// <b>Only meaningful when something IS unaccounted for.</b> The zero-candidate wording says the
    /// submission never arrived, which is a real and useful conclusion for an intent stuck in
    /// <c>placing</c> — and nonsense for a healthy one, where finding no ORPHAN is the normal, good
    /// answer. Reported 2026-09-01: a resting, fully recorded SYS order was told "the submission most
    /// likely never arrived" directly above the line naming the order that was resting. So the caller
    /// states which question it is asking rather than letting this guess.
    /// </para>
    /// </summary>
    private static string DescribeOrphanSearch(
        PersistentOrderIntent intent,
        IReadOnlyList<PersistentOrderPlacement> placements,
        BrokerReconciliationSnapshot snapshot,
        bool submissionUnaccountedFor)
    {
        var unclaimed = PersistentOrderDecisions.FindUnclaimedBrokerOrders(
            intent, placements, snapshot);
        return unclaimed.Count switch
        {
            0 when submissionUnaccountedFor =>
                $"No unaccounted-for {intent.Symbol} order is resting at the broker, so the submission "
                + "most likely never arrived. Verify the broker before resuming.",
            0 => $"Nothing unexpected: every {intent.Symbol} order at the broker is accounted for by this "
                 + "order's own records.",
            1 when submissionUnaccountedFor =>
                $"One possible match is resting ({DescribeCandidates(unclaimed)}) but it could not be "
                + "adopted automatically. Check it and cancel by number if it is this order's.",
            1 => $"One {intent.Symbol} order is resting that this order's records do not mention "
                 + $"({DescribeCandidates(unclaimed)}). It may belong to something else entirely — check "
                 + "the broker before cancelling it.",
            _ => $"More than one {intent.Symbol} order matches ({DescribeCandidates(unclaimed)}), so "
                 + "which one belongs to this intent cannot be decided here. Cancel the right one by its "
                 + "number."
        };
    }

    /// <summary>
    /// What the broker is actually resting for this intent's symbol, split into what the ledger can name
    /// and what it cannot. Read-only, and the operator-facing half of the orphan problem: where the
    /// evidence cannot identify an order, the honest move is to show it and let a person decide rather
    /// than cancel something we cannot prove is ours.
    /// </summary>
    public async Task<PersistentOrderBrokerView> InspectBrokerOrdersAsync(
        string intentId, CancellationToken ct = default)
    {
        var intent = await _repository.GetPersistentOrderAsync(intentId, ct);
        if (intent is null)
            return new(false, "missing", [], [], "Persistent order was not found.");

        var snapshot = await _brokerStateReader.ReadSnapshotAsync(ct);
        _reconciliation.Update(snapshot);
        if (!snapshot.Supported || !snapshot.Healthy)
            return new(false, intent.State, [], [],
                "The broker's order book could not be read, so nothing is being reported as absent: "
                + snapshot.Reason);

        var placements = await _repository.GetPersistentOrderPlacementsAsync(intentId, ct);
        var claimed = placements
            .Select(placement => placement.BrokerOrderNo?.Trim())
            .Where(number => !string.IsNullOrWhiteSpace(number))
            .Select(number => number!)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var ours = snapshot.OpenOrders
            .Where(order => order.IsAnyOf(claimed))
            .ToList();
        var unclaimed = PersistentOrderDecisions.FindUnclaimedBrokerOrders(intent, placements, snapshot);

        return new(true, intent.State, ours, unclaimed,
            ours.Count == 0 && unclaimed.Count == 0
                ? $"Nothing is resting at the broker for {intent.Symbol}."
                : DescribeOrphanSearch(intent, placements, snapshot,
                    PersistentOrderDecisions.HasUnaccountedSubmission(intent, placements)));
    }

    /// <summary>
    /// Cancels ONE broker order by number on the operator's instruction, then records it against this
    /// intent so the two stop disagreeing.
    ///
    /// <para>
    /// The number comes from a person who has looked at the broker's own book, which is the one source
    /// this system cannot second-guess. It is still checked against that book first: an order that is not
    /// resting, or is for a different symbol or side, is refused rather than sent — a mistyped number
    /// must not cancel an unrelated position (CLAUDE.md §6a: never match by number alone).
    /// </para>
    /// </summary>
    public async Task<(bool Applied, string State, string Message)> CancelBrokerOrderAsync(
        string intentId, string orderNo, string approvedBy, CancellationToken ct = default)
    {
        orderNo = (orderNo ?? "").Trim();
        if (orderNo.Length == 0) return (false, "invalid", "No broker order number was supplied.");

        await _runGate.WaitAsync(ct);
        try
        {
            var intent = await _repository.GetPersistentOrderAsync(intentId, ct);
            if (intent is null) return (false, "missing", "Persistent order was not found.");

            var snapshot = await _brokerStateReader.ReadSnapshotAsync(ct);
            _reconciliation.Update(snapshot);
            if (!snapshot.Supported || !snapshot.Healthy)
                return (false, intent.State,
                    "The broker's order book could not be read, so the order was not cancelled: "
                    + snapshot.Reason);

            // Either identifier: the operator may hold the number recorded at placement, which for a
            // triggered stop is no longer the one the book leads with. See BrokerWorkingOrder.Is.
            var target = snapshot.OpenOrders.FirstOrDefault(order => order.Is(orderNo));
            if (target is null)
                return (false, intent.State,
                    $"No order #{orderNo} is resting at the broker, so nothing was cancelled. Refresh "
                    + "the broker view — it may already be gone.");

            if (!string.Equals(target.Symbol.Trim(), intent.Symbol.Trim(),
                    StringComparison.OrdinalIgnoreCase))
                return (false, intent.State,
                    $"Order #{orderNo} is for {target.Symbol}, but this intent is for {intent.Symbol}. "
                    + "Refusing to cancel an order on a different symbol.");

            var cancelled = await _cancellations.CancelExactAsync(orderNo, ct);
            if (!cancelled.Gone)
                return (false, intent.State,
                    $"The broker did not confirm order #{orderNo} as gone: {cancelled.Message}");

            var reason =
                $"Operator {approvedBy} cancelled broker order #{orderNo} ({target.Side} "
                + $"{target.RemainingQuantity?.ToString() ?? "?"} {target.Symbol}) by number, after "
                + "checking the broker's own book. Confirmed gone.";

            var placements = await _repository.GetPersistentOrderPlacementsAsync(intentId, ct);
            // Known under EITHER of the order's ids — otherwise cancelling a triggered stop by its long
            // id would record a second placement row for an order this intent already names.
            var alreadyKnown = placements.Any(placement => target.Is(placement.BrokerOrderNo));
            if (!alreadyKnown)
            {
                // Record it even though it is now cancelled: the audit trail should show that this order
                // belonged to this intent, and the number must never be searched for again as an orphan.
                await _repository.RecordPersistentOrderPlacementAsync(
                    new PersistentOrderPlacement
                    {
                        PlacementId = Guid.NewGuid().ToString("N"),
                        IntentId = intentId,
                        SessionDate = intent.LastAttemptSessionDate
                                      ?? DateOnly.FromDateTime(_calendar.GetStatus().PktNow),
                        Attempt = Math.Max(1, intent.AttemptCount),
                        Quantity = target.RemainingQuantity is { } remaining && remaining > 0
                            ? (int)Math.Min(remaining, intent.Quantity)
                            : intent.RemainingQuantity,
                        BrokerOrderNo = orderNo,
                        State = "cancelled",
                        RequestedPrice = intent.Price,
                        SubmittedPrice = target.Price,
                        Message = reason
                    },
                    intent.State, reason, ct);
            }

            _activity?.Info("Orders", $"{intent.Symbol}: broker order #{orderNo} cancelled by operator",
                reason, symbol: intent.Symbol);
            var saved = await _repository.GetPersistentOrderAsync(intentId, ct) ?? intent;
            return (true, saved.State, reason);
        }
        finally
        {
            _runGate.Release();
        }
    }

    public static string BuildSource(string intentId, DateOnly sessionDate, int attempt) =>
        $"persistent-order:{intentId}:{sessionDate:yyyyMMdd}:attempt:{attempt}";
}
