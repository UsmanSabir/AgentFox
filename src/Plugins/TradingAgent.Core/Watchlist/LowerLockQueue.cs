namespace TradingAgent.Watchlist;

/// <summary>
/// The lower-lock sell queue (plan step 10, R4). Pure, for tests.
///
/// <para>
/// On a day a stock locks at its lower circuit there may be no buyers at any price, and a stop that triggered rests as a
/// limit ABOVE the lock that nobody will take. Re-queueing that sell AT the lock price joins the queue there, which is
/// the only place a sale can happen that day, and earlier is better (time priority).
/// </para>
///
/// <para>
/// <b>Behind a flag that stays OFF until the broker confirms</b> (owner, 2026-11-28) that a sell priced at the lower cap
/// is accepted and queued during a lock — that is not measured. A plan opting in while the flag is off only writes what
/// the queue would have done to the decision log.
/// </para>
/// </summary>
public static class LowerLockQueue
{
    /// <summary>
    /// The price to re-queue a stranded stop at, or null: only when the stock trades AT (or, in a bad tick, below) its
    /// lower lock and the stranded limit sits above it. Unknown prices answer null.
    /// </summary>
    public static decimal? RequeueAt(decimal? strandedLimit, decimal? lastPrice, decimal? lowerLock) =>
        strandedLimit is { } limit && lastPrice is { } last && lowerLock is { } locked && locked > 0m
        && last <= locked && limit > locked
            ? locked
            : null;
}
