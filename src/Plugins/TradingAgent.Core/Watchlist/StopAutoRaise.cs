using System.Globalization;

namespace TradingAgent.Watchlist;

/// <summary>
/// Moving a stop up by itself (owner, 2026-12-01: "let things be managed without me"). Pure, for tests:
/// <see cref="PositionModeWorker"/> asks <see cref="PositionModes.AdviseStop"/> for the level, and this says which stops
/// take it and what the replacing row is. Up only, never down; the row goes through the same supersede path as a person's
/// move (<c>POST /protective-stops/{id}/move</c>), so the stop worker cancels and replaces it at the broker as it does then.
///
/// <para><b>Only stops a person set</b> (<see cref="ProtectiveStop.OperatorOriginated"/>): a strategy's stop follows its own
/// exit plan, and moving it here would fight that plan. A self-trailing stop (<see cref="ProtectiveStop.TrailAtrMultiple"/>,
/// an AI agent's) raises itself. One link at a time: a stop already being replaced, or still replacing one, waits.</para>
/// </summary>
public static class StopAutoRaise
{
    /// <summary>The open stops this rule may raise.</summary>
    public static IReadOnlyList<ProtectiveStop> Raisable(IReadOnlyList<ProtectiveStop> open)
    {
        var openIds = open.Select(s => s.StopId).ToHashSet(StringComparer.Ordinal);
        var replaced = open.Where(s => s.SupersedesStopId is { Length: > 0 }).Select(s => s.SupersedesStopId!)
            .ToHashSet(StringComparer.Ordinal);
        return open.Where(s => s is { State: "active", OperatorOriginated: true }
                               && s.TrailAtrMultiple is not > 0m
                               && !replaced.Contains(s.StopId)
                               && !(s.SupersedesStopId is { Length: > 0 } p && openIds.Contains(p)))
            .ToList();
    }

    /// <summary>
    /// Whether a stop a person set on <paramref name="symbol"/> would take <paramref name="level"/> but is mid-replacement
    /// (it, or the stop it replaces, is still being retired), so <see cref="Raisable"/> left it out. Such a stop is raised
    /// on a later pass once the link finishes; it must not be reported as "advice only". Measured 2026-12-02, magma.
    /// </summary>
    public static bool WaitingOnReplacement(IReadOnlyList<ProtectiveStop> open, string symbol, decimal level)
    {
        var raisable = Raisable(open).Select(s => s.StopId).ToHashSet(StringComparer.Ordinal);
        return open.Any(s => s is { State: "active", OperatorOriginated: true }
                             && s.TrailAtrMultiple is not > 0m
                             && s.Symbol.Equals(symbol, StringComparison.OrdinalIgnoreCase)
                             && s.StopTrigger < level
                             && !raisable.Contains(s.StopId));
    }

    /// <summary>
    /// Whether <paramref name="level"/> is at or above the stock's newest price, so a stop there would sell at once. The
    /// level is worked out from SETTLED closes, and the newest one is archived only the next morning, so a pass after the
    /// close checks it against yesterday's. Measured 2026-12-02, magma: LUCK's trail (418.81) passed against the Dec 1
    /// close 421.05 and was raised, with LUCK at 417. Owner, the same day: such a stock keeps its stop and is reported as
    /// below its trailing level instead. An unknown price is not a reason to hold back (the settled check still applies).
    /// </summary>
    public static bool AtOrAbovePrice(decimal level, decimal? price) => price is > 0m && level >= price.Value;

    /// <summary>
    /// The row that replaces <paramref name="head"/> at <paramref name="trigger"/>: only the level moves, everything else
    /// is carried. "Sell at market if missed" is turned ON unless the stock's plan says off (owner, 2026-12-01: a moved stop
    /// is a trailing stop, and a trailing stop that strands on a gap protects nothing); a stop already on keeps it.
    /// </summary>
    public static ProtectiveStop Raised(ProtectiveStop head, decimal trigger, decimal limit, string reason, PositionPlan? plan) => head with
    {
        StopId = Guid.NewGuid().ToString("N"),
        StopTrigger = trigger,
        StopLimit = limit,
        SupersedesStopId = head.StopId,
        PlacedQuantity = 0,
        LastPlacedSessionDate = null,
        LastOrderNo = null,
        LocalBackstopArmedId = null,
        CreatedUtc = DateTime.UtcNow,
        ClosedUtc = null,
        LoweringAuthorizedBy = null,
        SellAtMarketIfMissed = head.SellAtMarketIfMissed || (plan?.SellAtMarketIfMissed ?? true),
        Note = string.Create(CultureInfo.InvariantCulture, $"Raised automatically {head.StopTrigger:0.##} → {trigger:0.##}: {reason}.")
    };
}
