namespace TradingAgent.Reconciliation;

public sealed record BrokerReconciliationSnapshot(
    bool Supported,
    bool Healthy,
    string Reason,
    DateTime CheckedUtc,
    string DetailsJson = "{}")
{
    /// <summary>
    /// Fills the broker reports for today, structured rather than buried in <see cref="DetailsJson"/>.
    ///
    /// <para>
    /// They are lifted out because they are the one part of a snapshot worth keeping as ROWS: a fill is
    /// the event that changes a position, and answering "when did order X fill, and at what price" by
    /// scanning JSON blobs is the difference between an audit trail and a haystack. Empty when the log
    /// could not be read at all — which is not the same statement as "nothing filled today", so
    /// <see cref="Healthy"/> has to be read alongside it.
    /// </para>
    /// </summary>
    public IReadOnlyList<BrokerFill> Fills { get; init; } = [];

    /// <summary>Exact native orders currently resting at the broker.</summary>
    public IReadOnlyList<BrokerWorkingOrder> OpenOrders { get; init; } = [];

    /// <summary>
    /// Today's order lifecycle rows, including queued, accepted, rejected, and cancelled events.
    /// These close the short propagation gap where an accepted order is visible in activity before it
    /// appears in the outstanding book.
    /// </summary>
    public IReadOnlyList<BrokerOrderEvent> OrderEvents { get; init; } = [];

    /// <summary>
    /// Orders the broker has given a NEW number since this system was told the old one. Empty when the
    /// broker never renumbers, or the adapter cannot tell.
    ///
    /// <para>
    /// <b>Why it exists.</b> An order placed before the open is acknowledged under a temporary pending
    /// number, and once it reaches the exchange every later report (the book, the trade log, a cancel)
    /// uses the exchange's own id instead. MEASURED at AHL 2026-10-15: a keep-working SELL of 161 CNERGY
    /// was acknowledged pre-open as <c>5460</c>, filled at 10:31 as <c>0010TMX4O3000PRF</c>, and the
    /// intent — which joins fills on the number it recorded — reported "no fill" and would have sold
    /// the same 161 shares again at the next open. A cancel of <c>5460</c> was refused as invalid at the
    /// same time, so the same gap also lets a cancel "succeed" while the real order keeps resting.
    /// </para>
    ///
    /// <para>
    /// Only the adapter can know how its broker links the two numbers, so it states the conclusion
    /// here and core does nothing broker-specific with it: a caller holding <see cref="BrokerOrderRenumbering.From"/>
    /// moves to <see cref="BrokerOrderRenumbering.To"/>. An adapter must report one only when the link
    /// is unambiguous — a wrong one would attribute somebody else's fill to an order of ours.
    /// </para>
    /// </summary>
    public IReadOnlyList<BrokerOrderRenumbering> OrderRenumberings { get; init; } = [];

    /// <summary>Current custody positions used to keep recurring SELLs within available holdings.</summary>
    public IReadOnlyList<BrokerPosition> Positions { get; init; } = [];

    public decimal? AvailableCashPkr { get; init; }

    public static BrokerReconciliationSnapshot Unsupported(string reason) =>
        new(false, false, reason, DateTime.UtcNow);
}

/// <summary>
/// One executed quantity as the broker reports it. <paramref name="OrderNo"/> is the exchange's own
/// order number, which is what ties a fill back to the order that produced it.
/// </summary>
public sealed record BrokerFill(
    string OrderNo,
    string Symbol,
    string? Side,
    int Quantity,
    decimal Price,
    DateTime FilledUtc);

/// <param name="OrderType">
/// The order's CURRENT type in the vocabulary core uses — <c>LIMIT</c>, <c>STOPLOSS</c>, <c>MARKET</c> —
/// or null when the broker does not report one. It is what tells a stop that is still waiting apart
/// from one that has TRIGGERED: a triggered stop-limit is an ordinary resting limit, and an adapter
/// must report it as LIMIT whatever the venue's own token says. That is a contract, not a
/// translation: AHL's book keeps typing a triggered stop <c>SLO</c> and only its status changes
/// (measured 2026-09-23), so its adapter reads the status to say LIMIT. Null is not "LIMIT" — nothing
/// reading it may act on an absent value.
/// </param>
/// <param name="AlternateOrderNo">
/// A second identifier the broker reports for the same order, when it has one. At AHL a stop keeps
/// its short connection-scoped number and gains a long exchange id when it triggers — and MEASURED
/// 2026-09-22, the long id then takes <see cref="OrderNo"/> while the short number moves here. So a
/// caller matching one of OUR numbers must try both: use <see cref="Is"/>, never <c>OrderNo</c> alone.
/// </param>
public sealed record BrokerWorkingOrder(
    string OrderNo,
    string Symbol,
    string? Side,
    long? RemainingQuantity,
    decimal? Price,
    string? OrderType = null,
    string? AlternateOrderNo = null)
{
    /// <summary>
    /// Whether this row IS the order we recorded as <paramref name="orderNo"/>, under either identifier.
    /// A number recorded at placement is a stop's SHORT number, and once that stop triggers the row
    /// leads with the long exchange id instead — so a test on <see cref="OrderNo"/> alone stops
    /// recognising the order at exactly the moment it becomes an ordinary resting limit that can sell.
    /// The symbol is not checked here; callers filter by it, because short numbers repeat across symbols.
    /// </summary>
    public bool Is(string? orderNo) => OrderIdentity.Matches(OrderNo, AlternateOrderNo, orderNo);

    /// <summary>Whether this row is any of <paramref name="orderNumbers"/>, under either identifier.</summary>
    public bool IsAnyOf(IReadOnlySet<string>? orderNumbers) =>
        OrderIdentity.MatchesAny(OrderNo, AlternateOrderNo, orderNumbers);
}

/// <summary>
/// The ONE rule for "is this broker row the order we recorded", shared by <see cref="BrokerWorkingOrder"/>
/// and <c>RestingOrder</c> so the two views of the same book cannot disagree about it.
/// </summary>
public static class OrderIdentity
{
    public static bool Matches(string? primary, string? alternate, string? wanted)
    {
        if (wanted is not { Length: > 0 }) return false;
        var w = wanted.Trim();
        if (w.Length == 0) return false;
        return string.Equals(primary?.Trim(), w, StringComparison.OrdinalIgnoreCase)
            || string.Equals(alternate?.Trim(), w, StringComparison.OrdinalIgnoreCase);
    }

    public static bool MatchesAny(string? primary, string? alternate, IReadOnlySet<string>? wanted) =>
        wanted is { Count: > 0 }
        && ((primary is { } p && p.Trim() is { Length: > 0 } pt && wanted.Contains(pt))
         || (alternate is { } a && a.Trim() is { Length: > 0 } at && wanted.Contains(at)));
}

public sealed record BrokerOrderEvent(
    string OrderNo,
    string Symbol,
    string? Side,
    string? Action,
    int? Quantity,
    decimal? Price,
    DateTime ObservedUtc);

/// <summary>
/// The broker now reports the order this system recorded as <paramref name="From"/> under
/// <paramref name="To"/>. See <see cref="BrokerReconciliationSnapshot.OrderRenumberings"/>.
/// </summary>
public sealed record BrokerOrderRenumbering(string From, string To, string Symbol);

public sealed record BrokerPosition(string Symbol, decimal Quantity);

public interface IBrokerStateReader
{
    Task<BrokerReconciliationSnapshot> ReadSnapshotAsync(CancellationToken ct = default);
}

public sealed class TradingReconciliationState
{
    private readonly object _gate = new();
    private BrokerReconciliationSnapshot _current =
        BrokerReconciliationSnapshot.Unsupported("Broker reconciliation has not run.");

    public BrokerReconciliationSnapshot Current
    {
        get { lock (_gate) return _current; }
    }

    public void Update(BrokerReconciliationSnapshot snapshot)
    {
        lock (_gate)
        {
            _current = snapshot;
            if (snapshot.Supported && snapshot.Healthy) _hasBeenHealthy = true;
        }
    }

    private bool _hasBeenHealthy;

    /// <summary>
    /// Whether the broker has been read healthily at least once since this process started — the readiness gate
    /// (plan step 6, "reconcile first, act second"). Until then nothing that originates an order fires: an armed
    /// order judged before the account was ever read is acting on a position nobody has seen.
    /// </summary>
    public bool HasBeenHealthy
    {
        get { lock (_gate) return _hasBeenHealthy; }
    }

    private bool _hasBeenHealthy;

    /// <summary>
    /// Whether the broker has been read healthily at least once since this process started — the readiness gate
    /// (plan step 6, "reconcile first, act second"). Until then nothing that originates an order fires: an armed
    /// order judged before the account was ever read is acting on a position nobody has seen.
    /// </summary>
    public bool HasBeenHealthy
    {
        get { lock (_gate) return _hasBeenHealthy; }
    }

    /// <summary>
    /// Whether the readiness gate applies to an account trading in <paramref name="executionMode"/>: only the modes
    /// that send orders to the broker (ApprovalRequired, BoundedAuto). Paper and Shadow orders never reach the broker,
    /// so there is no position to reconcile before acting; gating them made every armed order of a Paper account with
    /// no broker session (or a lapsed one) wait for a read that never comes (review, 2026-11-29).
    /// </summary>
    public static bool ReadinessApplies(string? executionMode) =>
        executionMode?.Trim().ToUpperInvariant() is "APPROVALREQUIRED" or "BOUNDEDAUTO";
}
