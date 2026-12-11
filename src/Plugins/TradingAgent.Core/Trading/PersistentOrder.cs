namespace TradingAgent.Trading;

using TradingAgent.Reconciliation;

/// <summary>
/// A local good-until-expiry intent. The venue only accepts DAY orders, so one native order is
/// materialised per trading date until the requested quantity has filled or the intent expires.
/// </summary>
public sealed record PersistentOrderIntent
{
    public required string IntentId { get; init; }
    public required string Symbol { get; init; }
    public required string Action { get; init; }       // BUY | SELL
    public required int Quantity { get; init; }
    public required string OrderType { get; init; }    // LIMIT | STOPLOSS
    public decimal? Price { get; init; }
    public decimal? LimitPrice { get; init; }

    /// <summary>
    /// The inclusive lifetime of the local intent. Once reached, no new order may be submitted and
    /// any still-resting native order must be cancelled and verified before the intent is terminal.
    /// </summary>
    public required DateTime ExpiresUtc { get; init; }

    /// <summary>
    /// active | placing | resting | partial | expiring | cancelling | attention | fulfilled | expired | cancelled
    /// </summary>
    public string State { get; init; } = "active";

    /// <summary>Cumulative quantity filled by this intent's exact broker order numbers.</summary>
    public int FilledQuantity { get; init; }

    /// <summary>Trading date on which a placement was last claimed.</summary>
    public DateOnly? LastAttemptSessionDate { get; init; }

    public int AttemptCount { get; init; }
    public string? LastOrderNo { get; init; }
    public string? SourceArmedId { get; init; }
    public string? StateReason { get; init; }
    public string? Note { get; init; }
    public DateTime CreatedUtc { get; init; } = DateTime.UtcNow;
    public DateTime UpdatedUtc { get; init; } = DateTime.UtcNow;
    public DateTime? TerminalUtc { get; init; }

    /// <summary>
    /// A person created this standing instruction — a dashboard order kept working, or an armed order
    /// they armed themselves handing over at fire time — rather than a strategy creating it.
    ///
    /// <para>
    /// Only a manual-only symbol reads it: that flag stops a strategy or plan originating an order,
    /// and leaves the operator's own instructions working. Defaults to FALSE, so an intent that has
    /// not claimed origination is treated as automation. See
    /// <see cref="TradingAgent.Watchlist.ArmedOrder.OperatorOriginated"/>.
    /// </para>
    /// </summary>
    public bool OperatorOriginated { get; init; }

    public int RemainingQuantity => Math.Max(0, Quantity - FilledQuantity);
    public bool IsTerminal => State is "fulfilled" or "expired" or "cancelled";

    public TradingAgent.Models.TradingSignal ToSignal(int quantity) => new()
    {
        IsSignal = true,
        Action = Action,
        Symbol = Symbol,
        Quantity = quantity,
        OrderType = OrderType,
        EntryPrice = Price,
        LimitPrice = LimitPrice,
        Confidence = "HIGH",
        PreservePriceIntent = true,
        RawMessage = $"persistent-order:{IntentId}"
    };
}

/// <summary>One native DAY-order attempt made for a persistent intent.</summary>
public sealed record PersistentOrderPlacement
{
    public required string PlacementId { get; init; }
    public required string IntentId { get; init; }
    public required DateOnly SessionDate { get; init; }
    public required int Attempt { get; init; }
    public required int Quantity { get; init; }
    public string? BrokerOrderNo { get; init; }
    public string? ExecutionId { get; init; }
    public string State { get; init; } = "accepted"; // accepted | lapsed | failed | unknown
    public decimal? RequestedPrice { get; init; }
    public decimal? SubmittedPrice { get; init; }
    public string? Message { get; init; }
    public DateTime CreatedUtc { get; init; } = DateTime.UtcNow;
}

public readonly record struct PersistentOrderAttemptClaim(bool Acquired, int Attempt);

/// <summary>Pure decisions shared by the worker and table tests.</summary>
/// <summary>
/// A broker order identified as an intent's own, and the row that would record it. See
/// <see cref="PersistentOrderDecisions.PlanAdoption"/>.
/// </summary>
public sealed record PersistentOrderAdoption(PersistentOrderPlacement Placement, string Reason);

/// <summary>A break that cleared today's order (<see cref="PersistentOrderDecisions.ClearedAtBreak"/>), and when trading resumes.</summary>
public sealed record BreakClearance(TimeOnly BreakAt, TimeOnly ResumesAt);

public static class PersistentOrderDecisions
{
    public static string? ValidateEligibility(string? orderType) =>
        (orderType ?? "").Trim().ToUpperInvariant() switch
        {
            "LIMIT" or "STOPLOSS" => null,
            "MARKET" => "Market orders are one-shot and cannot be re-placed automatically.",
            _ => "Only LIMIT and STOPLOSS orders can be kept working across trading days."
        };

    public static int QuantityToPlace(PersistentOrderIntent intent, int filled, int? availableToSell = null)
    {
        var remaining = Math.Max(0, intent.Quantity - Math.Max(0, filled));
        if (intent.Action.Equals("SELL", StringComparison.OrdinalIgnoreCase)
            && availableToSell is { } available)
            return Math.Min(remaining, Math.Max(0, available));
        return remaining;
    }

    public static bool MayAttempt(
        PersistentOrderIntent intent,
        DateTime nowUtc,
        DateOnly sessionDate,
        bool ownOrderIsResting,
        out string reason)
    {
        if (intent.IsTerminal)
        {
            reason = $"Intent is terminal ({intent.State}).";
            return false;
        }

        if (intent.State is "attention" or "expiring")
        {
            reason = $"Intent needs reconciliation ({intent.State}).";
            return false;
        }

        if (nowUtc >= intent.ExpiresUtc)
        {
            reason = $"Intent expired at {intent.ExpiresUtc:u}.";
            return false;
        }

        if (intent.RemainingQuantity <= 0)
        {
            reason = "The requested quantity is fully filled.";
            return false;
        }

        if (ownOrderIsResting)
        {
            reason = "A native order for this intent is still resting at the broker.";
            return false;
        }

        if (intent.LastAttemptSessionDate == sessionDate)
        {
            reason = $"A placement was already attempted for {sessionDate:yyyy-MM-dd}.";
            return false;
        }

        reason = $"{intent.RemainingQuantity} share(s) remain and no order is resting.";
        return true;
    }

    /// <summary>
    /// An accepted order from a prior date is not proof of non-fill merely because DAY orders are no
    /// longer visible. If the process missed that close, automatic replacement could duplicate a fill.
    /// </summary>
    public static bool PriorOutcomeWasNotObserved(
        PersistentOrderIntent intent,
        PersistentOrderPlacement? latestPlacement,
        DateOnly today) =>
        intent.LastAttemptSessionDate is { } priorDate
        && priorDate < today
        && latestPlacement?.State == "accepted";

    /// <summary>
    /// When today's order was cleared by the venue at a BREAK between two sittings (Friday's 12:00 prayer
    /// break), the break that cleared it and when trading resumes; otherwise null. Pure.
    ///
    /// <para>
    /// <b>Why this exists.</b> Reported 2026-12-11: PSX cancels every pending order at Friday's 12:00 break,
    /// and a keep-working order then sat out the afternoon sitting. A placement is claimed once per trading
    /// DATE, so the morning's order used up Friday and the intent read "eligible on the next trading date"
    /// while the market traded again from 14:32. The venue's own clearing, not a fill, a refusal or the
    /// owner, ended that order, so the afternoon sitting is owed a placement exactly as the next day is.
    /// </para>
    ///
    /// <para>
    /// Three facts must all hold, and each closes a way to place twice. The placement is today's and
    /// <c>accepted</c> (or already <c>lapsed</c> by this same rule on an earlier pass whose new claim did not
    /// go through). A sitting that is NOT the day's last ended after it was placed and before now, so the
    /// order rested into a clearing. And the broker reading the caller judged it by was taken after that
    /// break began: a reading from before the placement would not list it, and absence from it would prove
    /// nothing. Nothing can rest, fill or be cleared during a break, so a reading from inside it is enough.
    /// </para>
    /// </summary>
    public static BreakClearance? ClearedAtBreak(
        PersistentOrderPlacement? latestPlacement,
        DateOnly today,
        IReadOnlyList<(TimeOnly Start, TimeOnly End)>? sittings,
        DateTime pktNow,
        DateTime snapshotCheckedUtc)
    {
        if (latestPlacement is null || latestPlacement.SessionDate != today) return null;
        if (latestPlacement.State is not ("accepted" or "lapsed")) return null;
        if (sittings is not { Count: >= 2 } || DateOnly.FromDateTime(pktNow) != today) return null;

        var placedPkt = Market.PsxTime.Now(latestPlacement.CreatedUtc);
        var readPkt = Market.PsxTime.Now(snapshotCheckedUtc);
        if (DateOnly.FromDateTime(placedPkt) != today || DateOnly.FromDateTime(readPkt) != today) return null;

        var now = TimeOnly.FromDateTime(pktNow);
        var placed = TimeOnly.FromDateTime(placedPkt);
        var read = TimeOnly.FromDateTime(readPkt);
        var ordered = sittings.OrderBy(s => s.Start).ToList();
        if (now >= ordered[^1].End) return null;

        // The LATEST qualifying break: an order placed before a first break and never re-placed is cleared
        // by the first, and any later one only says it is still gone.
        BreakClearance? found = null;
        for (var i = 0; i < ordered.Count - 1; i++)
        {
            var breakAt = ordered[i].End;
            if (placed < breakAt && breakAt <= now && read >= breakAt)
                found = new BreakClearance(breakAt, ordered[i + 1].Start);
        }
        return found;
    }

    /// <summary>
    /// How long the UNATTENDED retry waits after <paramref name="consecutiveFailures"/> attempts have
    /// failed in a row on one trading date. Doubling, from one poll cycle up to a half-hour ceiling:
    /// <c>1, 2, 4, 8, 16, 30, 30, …</c> minutes.
    ///
    /// <para>
    /// <b>Why this exists.</b> Measured live on 2026-09-09: a keep-working BUY of 35 LUCK at 424.98
    /// (PKR 14,874) was refused by the broker for <c>Insufficient Exposure ( Amount Remaining = 4902.00 )</c>
    /// and re-sent 32 times, once per <c>PersistentOrderPollSeconds</c>, from 09:32 until the log ended
    /// at 10:03 — every one refused identically. Nothing capped it: <see cref="CanRetryFailedToday"/>
    /// weighs state, expiry and remaining quantity, <c>attempt_count</c> is incremented and never
    /// compared to anything, and no caller consults <c>OrderResult.TransientRejection</c> outside
    /// <c>ProtectiveStopWorker</c>. The cost is not only noise: each attempt consumes one of the
    /// account's order sequence numbers, which this broker's numbering already makes a collision hazard.
    /// </para>
    ///
    /// <para>
    /// <b>Backoff rather than termination, and that is the product owner's decision (2026-09-09).</b>
    /// Funds genuinely do reappear intraday — a sale's proceeds count as buying power immediately, so
    /// an order refused at 09:32 can be affordable at 11:00 — and a standing instruction that gave up
    /// on the first refusal would be the §0.2 hurdle in its purest form: a feature that reduces what
    /// the system will do. So this never stops trying, it only stops trying every minute.
    /// </para>
    ///
    /// <para>
    /// <b>The first retry is deliberately unchanged at one minute.</b> A single refusal is usually a
    /// blip — a stale availability figure, a board mid-transition — and making the common case wait
    /// would trade a real fix for a new delay. The schedule only bites once a failure is clearly
    /// repeating, and the ceiling bounds the worst case at a 30-minute wait after funds appear.
    /// </para>
    /// </summary>
    public static TimeSpan AutoRetryDelayFor(int consecutiveFailures) => consecutiveFailures switch
    {
        <= 1 => TimeSpan.FromMinutes(1),
        2    => TimeSpan.FromMinutes(2),
        3    => TimeSpan.FromMinutes(4),
        4    => TimeSpan.FromMinutes(8),
        5    => TimeSpan.FromMinutes(16),
        _    => TimeSpan.FromMinutes(30)
    };

    /// <summary>
    /// How many attempts have failed IN A ROW at the end of <paramref name="sessionDate"/>'s placement
    /// history. Walks backwards from the newest, stopping at the first placement that is not a failure
    /// on that date, so an accepted placement between two failures resets the backoff rather than
    /// letting an old cluster of failures keep punishing a new attempt.
    /// </summary>
    /// <remarks>
    /// ASSUMES the repository's <c>ORDER BY session_date, attempt</c> ordering — newest last.
    /// </remarks>
    public static int ConsecutiveFailedAttemptsOn(
        IReadOnlyList<PersistentOrderPlacement> placements, DateOnly sessionDate)
    {
        var failures = 0;
        for (var i = placements.Count - 1; i >= 0; i--)
        {
            if (placements[i].SessionDate != sessionDate) break;
            if (!string.Equals(placements[i].State, "failed", StringComparison.OrdinalIgnoreCase)) break;
            failures++;
        }
        return failures;
    }

    /// <summary>
    /// Whether the UNATTENDED retry of today's failed placement is due yet, per
    /// <see cref="AutoRetryDelayFor"/>. <paramref name="reason"/> is written either way and is what the
    /// operator reads on the intent, so it carries the failure count, the broker's own last words and
    /// the wait remaining — "waiting" with no explanation is the state this loop was already in.
    ///
    /// <para>
    /// <b>Only the unattended path may consult this.</b> An operator pressing Retry has chosen to try
    /// now and must not be told to come back in sixteen minutes — the same asymmetry as
    /// <c>PersistentOrderWorker.MayPlaceUnattendedOn</c>, for the same reason: the hazard is a
    /// background timer repeating itself, not a person deciding.
    /// </para>
    /// </summary>
    public static bool AutoRetryIsDue(
        IReadOnlyList<PersistentOrderPlacement> placements,
        DateOnly today,
        DateTime nowUtc,
        out string reason)
    {
        var failures = ConsecutiveFailedAttemptsOn(placements, today);
        if (failures == 0 || placements.Count == 0)
        {
            reason = "No attempt has failed today, so no retry backoff applies.";
            return true;
        }

        var latest = placements[^1];
        var delay = AutoRetryDelayFor(failures);
        var due = latest.CreatedUtc + delay;

        if (nowUtc >= due)
        {
            reason = $"{failures} attempt(s) have failed today; the {Minutes(delay)} wait after the "
                   + "last one has elapsed, so another is due.";
            return true;
        }

        reason = $"{failures} attempt(s) have failed today. The broker's last answer was: "
               + $"{Clip(latest.Message) ?? "(not recorded)"} Retrying every minute cannot change it, "
               + $"so the next unattended attempt waits {Minutes(due - nowUtc)} "
               + $"({Minutes(delay)} after the last failure). Retry now from the dashboard to override.";
        return false;
    }

    /// <summary>A duration in the operator's words, never "00:16:00".</summary>
    private static string Minutes(TimeSpan span) =>
        span.TotalSeconds < 60
            ? $"{span.TotalSeconds:0}s"
            : $"{span.TotalMinutes:0.#} minute{(span.TotalMinutes >= 1.95 ? "s" : "")}";

    /// <summary>
    /// The broker's message, bounded. A rejection can carry a whole wire frame, and this string is
    /// rewritten onto the intent on every poll — an unbounded copy of it is a row that grows.
    /// </summary>
    private static string? Clip(string? message)
    {
        var text = message?.Trim();
        if (string.IsNullOrEmpty(text)) return null;
        text = text.Length <= 200 ? text : text[..200] + "…";
        return text.EndsWith('.') || text.EndsWith('…') ? text : text + ".";
    }

    public static bool CanRetryFailedToday(
        PersistentOrderIntent intent,
        PersistentOrderPlacement? latestPlacement,
        DateTime nowUtc,
        DateOnly today,
        out string reason)
    {
        if (intent.IsTerminal || intent.State is not ("active" or "partial"))
        {
            reason = $"The intent is {intent.State}, so it cannot be retried.";
            return false;
        }

        if (nowUtc >= intent.ExpiresUtc || intent.RemainingQuantity <= 0)
        {
            reason = nowUtc >= intent.ExpiresUtc
                ? "The intent has expired."
                : "The requested quantity is already filled.";
            return false;
        }

        if (intent.LastAttemptSessionDate != today
            || latestPlacement?.SessionDate != today
            || !string.Equals(latestPlacement.State, "failed", StringComparison.OrdinalIgnoreCase))
        {
            reason = "Only the latest definitively failed attempt from today can be retried.";
            return false;
        }

        reason = "The latest attempt definitively failed and is eligible for a broker check and retry.";
        return true;
    }

    /// <summary>
    /// Returns conservative evidence that the supposedly failed order may already exist at the broker.
    /// The caller must stop rather than duplicate it. Fills are restricted to the failed attempt's time
    /// window so an unrelated earlier trade in the same symbol does not block a retry all day.
    /// </summary>
    public static string? FindPossibleBrokerMatch(
        PersistentOrderIntent intent,
        PersistentOrderPlacement latestPlacement,
        int quantity,
        BrokerReconciliationSnapshot snapshot)
    {
        var open = snapshot.OpenOrders.FirstOrDefault(order =>
            SameSymbolAndSide(intent, order.Symbol, order.Side)
            && CompatiblePrice(intent, latestPlacement, order.Price)
            && CompatibleQuantity(order.RemainingQuantity, quantity));
        if (open is not null)
            return $"Today's outstanding book contains possibly matching broker order #{open.OrderNo}.";

        var notBeforeUtc = latestPlacement.CreatedUtc.AddMinutes(-1);
        var activeEvent = snapshot.OrderEvents
            .Where(row => row.ObservedUtc >= notBeforeUtc
                       && SameSymbolAndSide(intent, row.Symbol, row.Side)
                       && CompatiblePrice(intent, latestPlacement, row.Price)
                       && CompatibleQuantity(row.Quantity, quantity))
            .GroupBy(row => row.OrderNo, StringComparer.OrdinalIgnoreCase)
            .Select(group => group.OrderBy(row => row.ObservedUtc).Last())
            .FirstOrDefault(row => !IsDeadAction(row.Action));
        if (activeEvent is not null)
            return $"Today's broker activity contains possibly matching order #{activeEvent.OrderNo} "
                 + $"in state {activeEvent.Action ?? "unknown"}.";

        var fill = snapshot.Fills.FirstOrDefault(row =>
            row.FilledUtc >= notBeforeUtc
            && SameSymbolAndSide(intent, row.Symbol, row.Side)
            && CompatiblePrice(intent, latestPlacement, row.Price)
            && row.Quantity > 0
            && row.Quantity <= quantity);
        return fill is null
            ? null
            : $"Today's broker activity contains a possibly matching fill for order #{fill.OrderNo}.";
    }

    private static bool SameSymbolAndSide(PersistentOrderIntent intent, string? symbol, string? side)
    {
        if (!string.Equals(intent.Symbol.Trim(), symbol?.Trim(), StringComparison.OrdinalIgnoreCase))
            return false;

        var brokerSide = side?.Trim().ToUpperInvariant();
        return intent.Action.Equals("BUY", StringComparison.OrdinalIgnoreCase)
            ? brokerSide == "BUY"
            : brokerSide is "SEL" or "SELL";
    }

    /// <summary>
    /// Resting broker orders that look like this intent's and that NO placement row claims.
    ///
    /// <para>
    /// <b>The failure this exists for — an orphan.</b> Cancel, expiry and reconciliation all work from
    /// the order numbers written into placement rows. If the process dies between the broker accepting an
    /// order and that row being written, the order exists at the venue and NOTHING points at it. Measured
    /// 2026-09-01: a persistent SELL of 50 SYS rested as <c>0411XK63</c> from 10:30:58 while the only
    /// number on record, from an earlier attempt, named an order that no longer existed. The operator's
    /// cancel was refused (<c>Invalid Order[...] to cancel</c>), and the live order went on committing
    /// the whole holding so every further sell was refused.
    /// </para>
    ///
    /// <para>
    /// <b>Shape is not identity, so this NEVER concludes ownership on its own.</b> It answers "what is
    /// resting that we have not accounted for", and the caller supplies the second half of the argument:
    /// that an order of ours is known to be unaccounted for (a claim whose outcome was never recorded).
    /// One candidate plus one unexplained submission is evidence; a candidate alone is not, and two
    /// candidates are never resolved by guessing — the same rule as <c>BrokerChargeKey.Resolve</c>.
    /// </para>
    /// </summary>
    public static IReadOnlyList<BrokerWorkingOrder> FindUnclaimedBrokerOrders(
        PersistentOrderIntent intent,
        IReadOnlyList<PersistentOrderPlacement> placements,
        BrokerReconciliationSnapshot snapshot)
    {
        var claimed = placements
            .Select(placement => placement.BrokerOrderNo?.Trim())
            .Where(number => !string.IsNullOrWhiteSpace(number))
            .Select(number => number!)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        // The latest placement is the best available price/quantity reference; without one, the intent's
        // own figures are used. A missing placement is the orphan case itself, so it must not exclude.
        var reference = placements.LastOrDefault() ?? new PersistentOrderPlacement
        {
            PlacementId = "",
            IntentId = intent.IntentId,
            SessionDate = intent.LastAttemptSessionDate ?? DateOnly.FromDateTime(DateTime.UtcNow),
            Attempt = 0,
            Quantity = intent.Quantity,
            State = "unknown",
            RequestedPrice = intent.Price
        };

        return snapshot.OpenOrders
            // Either identifier: a kept-working STOPLOSS recorded its short number, and once it
            // triggers the book leads with the long exchange id. Matching that alone would offer our
            // own triggered stop as an unclaimed order of unknown ownership.
            .Where(order => !order.IsAnyOf(claimed)
                            && SameSymbolAndSide(intent, order.Symbol, order.Side)
                            && CompatiblePrice(intent, reference, order.Price)
                            && CompatibleQuantity(order.RemainingQuantity, intent.Quantity))
            .ToList();
    }

    /// <summary>
    /// Whether this intent has an order of its own that the ledger cannot name — the precondition that
    /// turns a shape match into evidence rather than a coincidence.
    ///
    /// <para>
    /// True when a placement was claimed and its outcome never recorded (<c>placing</c>), or the latest
    /// placement reached the broker with an unknown outcome and no order number. In both cases we know a
    /// submission left this process and do not know what became of it.
    /// </para>
    /// </summary>
    public static bool HasUnaccountedSubmission(
        PersistentOrderIntent intent, IReadOnlyList<PersistentOrderPlacement> placements)
    {
        if (string.Equals(intent.State, "placing", StringComparison.OrdinalIgnoreCase)) return true;

        var latest = placements.LastOrDefault();
        return latest is not null
               && string.IsNullOrWhiteSpace(latest.BrokerOrderNo)
               && string.Equals(latest.State, "unknown", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// The whole adoption decision, as a pure function: whether an unaccounted-for broker order can be
    /// identified as this intent's, and the exact placement row that would record it.
    ///
    /// <para>
    /// <b>Pure so that it is testable at all.</b> This lived inside the worker, where exercising it needs
    /// a repository, a broker snapshot reader, a calendar and an activity log — so the one branch that
    /// decides whether to claim a live broker order had no test, only its ingredients did. It fires only
    /// when a specific fault has already happened, which means production is the worst possible place to
    /// discover it is wrong. Same reasoning as CLAUDE.md invariant 3 for the strategy gates.
    /// </para>
    ///
    /// <para>
    /// Returns null unless BOTH halves of the argument hold: this intent is known to have submitted
    /// something whose outcome was never recorded, and exactly one resting order matches it that no
    /// placement claims. Ambiguity is never resolved by picking one.
    /// </para>
    /// </summary>
    public static PersistentOrderAdoption? PlanAdoption(
        PersistentOrderIntent intent,
        IReadOnlyList<PersistentOrderPlacement> placements,
        BrokerReconciliationSnapshot snapshot,
        DateOnly today)
    {
        if (!snapshot.Supported || !snapshot.Healthy) return null;
        if (!HasUnaccountedSubmission(intent, placements)) return null;

        var unclaimed = FindUnclaimedBrokerOrders(intent, placements, snapshot);
        if (unclaimed.Count != 1) return null;

        var adopted = unclaimed[0];
        var orderNo = adopted.OrderNo.Trim();
        if (orderNo.Length == 0) return null;

        var quantity = adopted.RemainingQuantity is { } remaining && remaining > 0
            ? (int)Math.Min(remaining, intent.Quantity)
            : intent.RemainingQuantity;
        var reason =
            $"Adopted broker order #{orderNo} for {intent.Symbol}: this intent submitted an order whose "
            + "outcome was never recorded, and exactly one resting order matches it that no placement "
            + "claims. Matched by symbol, side, price and quantity — NOT reported by the broker as ours "
            + "— so it is an inference, and the order can now be cancelled or reconciled by number.";

        return new PersistentOrderAdoption(
            new PersistentOrderPlacement
            {
                PlacementId = Guid.NewGuid().ToString("N"),
                IntentId = intent.IntentId,
                SessionDate = intent.LastAttemptSessionDate ?? today,
                Attempt = Math.Max(1, intent.AttemptCount),
                Quantity = quantity,
                BrokerOrderNo = orderNo,
                State = "accepted",
                RequestedPrice = intent.Price,
                SubmittedPrice = adopted.Price,
                Message = reason
            },
            reason);
    }

    /// <summary>
    /// Today's placements whose recorded order number the broker has since replaced, and the number it
    /// uses now. See <see cref="BrokerReconciliationSnapshot.OrderRenumberings"/> for the incident.
    ///
    /// <para>
    /// <b>Today only.</b> A renumbering is read from the broker's own day — at AHL a pending number is
    /// a server sequence and the link is today's activity log — so a number recorded on an earlier
    /// date is never matched against today's, however equal the strings.
    /// </para>
    ///
    /// <para>
    /// <b>Ambiguity is refused, never resolved.</b> Two renumberings of one number to different
    /// targets means the adapter could not tell which order is ours; following either would attribute
    /// somebody else's fill to this intent. The adapter is already required to report only an
    /// unambiguous link; this is the second half of the same rule.
    /// </para>
    /// </summary>
    public static IReadOnlyList<(PersistentOrderPlacement Placement, string To)> FindRenumberings(
        PersistentOrderIntent intent,
        IReadOnlyList<PersistentOrderPlacement> placements,
        BrokerReconciliationSnapshot snapshot,
        DateOnly today)
    {
        if (snapshot.OrderRenumberings.Count == 0) return [];

        var found = new List<(PersistentOrderPlacement, string)>();
        foreach (var placement in placements)
        {
            if (placement.SessionDate != today) continue;
            var recorded = placement.BrokerOrderNo?.Trim();
            if (string.IsNullOrEmpty(recorded)) continue;

            var targets = snapshot.OrderRenumberings
                .Where(r => string.Equals(r.From?.Trim(), recorded, StringComparison.OrdinalIgnoreCase)
                            && string.Equals(r.Symbol?.Trim(), intent.Symbol.Trim(), StringComparison.OrdinalIgnoreCase))
                .Select(r => r.To?.Trim())
                .Where(to => !string.IsNullOrEmpty(to)
                             && !string.Equals(to, recorded, StringComparison.OrdinalIgnoreCase))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            if (targets.Count == 1) found.Add((placement, targets[0]!));
        }
        return found;
    }

    /// <summary>
    /// Today's fills that could be <paramref name="placement"/>'s although no recorded number links
    /// them: same symbol and side, after the placement, no larger than it, at or better than its
    /// limit, and on an order number this intent never recorded. The caller removes the numbers some
    /// OTHER order of this system owns — only the ledger knows that.
    ///
    /// <para>
    /// This is the backstop for the day the link fails. A placement whose fill is never linked reads
    /// as "no fill", and the end-of-day path would then lapse it and place the whole quantity again
    /// at the next open — buying or selling the same shares twice. A candidate here is not proof the
    /// fill was ours (shape is not identity), so it holds the intent for a person rather than
    /// crediting anything.
    /// </para>
    /// </summary>
    public static IReadOnlyList<BrokerFill> FindUnlinkedMatchingFills(
        PersistentOrderIntent intent,
        PersistentOrderPlacement placement,
        IReadOnlySet<string> ownNumbers,
        BrokerReconciliationSnapshot snapshot)
    {
        var limit = placement.SubmittedPrice ?? placement.RequestedPrice ?? intent.Price ?? intent.LimitPrice;
        var isBuy = intent.Action.Equals("BUY", StringComparison.OrdinalIgnoreCase);

        return snapshot.Fills
            .Where(fill => fill.FilledUtc >= placement.CreatedUtc.AddMinutes(-1)
                           && SameSymbolAndSide(intent, fill.Symbol, fill.Side)
                           && fill.Quantity > 0
                           && fill.Quantity <= placement.Quantity
                           && !ownNumbers.Contains(fill.OrderNo.Trim())
                           && (limit is not > 0m
                               || (isBuy ? fill.Price <= limit.Value + 0.01m : fill.Price >= limit.Value - 0.01m)))
            .ToList();
    }

    private static bool CompatiblePrice(
        PersistentOrderIntent intent,
        PersistentOrderPlacement placement,
        decimal? brokerPrice)
    {
        if (brokerPrice is null) return true; // unknown cannot safely prove a mismatch

        return new[] { placement.SubmittedPrice, placement.RequestedPrice, intent.Price, intent.LimitPrice }
            .Where(price => price is > 0m)
            .Any(price => Math.Abs(price!.Value - brokerPrice.Value) <= 0.01m);
    }

    private static bool CompatibleQuantity(long? brokerRemaining, int intendedQuantity) =>
        brokerRemaining is null || brokerRemaining is > 0 && brokerRemaining <= intendedQuantity;

    private static bool CompatibleQuantity(int? brokerQuantity, int intendedQuantity) =>
        brokerQuantity is null || brokerQuantity is > 0 && brokerQuantity <= intendedQuantity;

    private static bool IsDeadAction(string? action) =>
        string.Equals(action, "REJ", StringComparison.OrdinalIgnoreCase)
        || string.Equals(action, "CLX", StringComparison.OrdinalIgnoreCase);
}
