namespace TradingAgent.Watchlist;

/// <summary>How a holding is protected (P0, owner 2026-11-28).</summary>
public static class CoverageStatus
{
    /// <summary>A native broker stop covers it (all of it, unless <see cref="HoldingCoverage.Partial"/>).</summary>
    public const string Protected = "Protected";

    /// <summary>Only the agent's own downside trigger covers it: it works only while the agent runs.</summary>
    public const string BackstopOnly = "BackstopOnly";

    /// <summary>Only sells ABOVE the price are armed: nothing acts on a fall.</summary>
    public const string TakeProfitOnly = "TakeProfitOnly";

    public const string Unprotected = "Unprotected";

    // A stop exists, but no order of it is resting at the broker (owner, 2026-11-30: "Protected" used to mean only that
    // a stop row existed). The holding is NOT a gap needing a stop (NeedsStop and the alerts are unchanged), but the
    // screen must not call it protected.

    /// <summary>A stop triggered and its order rests unfilled past the grace: it looks covered and is not.</summary>
    public const string Missed = "Missed";

    /// <summary>A stop kept off the book on purpose (an outside cancel, or by the owner), until it comes back.</summary>
    public const string HeldOff = "HeldOff";

    /// <summary>Stops are set to Alert me or Ask me: the price is watched here and nothing sells at the broker.</summary>
    public const string Watched = "Watched";

    /// <summary>A stop that will go to the broker but is not there now: before the open, or not yet placed today.</summary>
    public const string Pending = "Pending";
}

/// <summary>Where one stop's order is right now, as the stop worker knows it (the coverage display's input).</summary>
public static class StopPlacement
{
    public const string AtBroker = "AtBroker";
    /// <summary>Triggered, resting unfilled, still inside the missed-stop grace.</summary>
    public const string Triggered = "Triggered";
    public const string Missed = "Missed";
    public const string HeldOff = "HeldOff";
    public const string Watched = "Watched";
    public const string Pending = "Pending";
}

/// <summary>One stop's placement for <see cref="ProtectionCoverage.Classify"/>.</summary>
/// <param name="AtBrokerQuantity">Shares its order covers at the broker now (0 unless at the broker or triggered).</param>
/// <param name="MissedAtUtc">For a triggered stop: when the grace runs out and it counts as missed.</param>
public sealed record StopPlacementState(string State, int AtBrokerQuantity = 0, DateTime? TriggeredSinceUtc = null,
    DateTime? MissedAtUtc = null);

/// <summary>One armed SELL, labelled by what it is for.</summary>
/// <param name="Label"><c>protective</c> (a downside trigger), <c>backstop</c> (the agent's copy of a native stop),
/// <c>take-profit</c> (a sell above the price) or <c>exit</c> (scheduled, event or rule).</param>
public sealed record ArmedSellLabel(string ArmedId, string Label, int Quantity, decimal? TriggerPrice, string TriggerKind,
    string? ProtectiveStopId, string? Note);

/// <param name="HoldKind">Set while the stop is kept off the book (ExternalCancels): <c>wait</c> until
/// <paramref name="HeldUntilUtc"/>, or <c>off-today</c>.</param>
/// <param name="Placement">A <see cref="StopPlacement"/> value; null when the caller had no placement facts.</param>
public sealed record CoverageStop(string StopId, decimal Trigger, decimal Limit, int Quantity, bool PlacedToday,
    string? HoldKind = null, DateTime? HeldUntilUtc = null, string? Placement = null, bool SellAtMarketIfMissed = false,
    DateTime? TriggeredSinceUtc = null, DateTime? MissedAtUtc = null);

public sealed record HoldingCoverage(
    string Symbol,
    int Held,
    string Status,
    int CoveredQuantity,
    bool Partial,
    int NativeStopQuantity,
    int BackstopQuantity,
    int TakeProfitQuantity,
    IReadOnlyList<CoverageStop> Stops,
    IReadOnlyList<ArmedSellLabel> ArmedSells,
    IReadOnlyList<string> Warnings,
    int? AtBrokerQuantity = null);

/// <summary>
/// Per-holding protection status, pure, for tests and for the dashboard (P0): what covers each holding against a fall,
/// how much of it, and what every armed sell is for — with a warning wherever sells of one kind add up to more shares
/// than are held (the second would be refused by the venue's custody rule, or would sell short if it were not).
/// </summary>
public static class ProtectionCoverage
{
    // A falling trigger with a MINIMUM sell price (PriceBound) is a trailing take-profit, not protection: it never sells
    // under that price, so on a fall past it nothing acts. Measured 2026-12-02, magma: a LUCK trailing sell with a 455 floor,
    // armed while LUCK traded near 450, read "Backstop only" with LUCK at 418, and so no stop was ever suggested for it.
    public static string LabelFor(ArmedOrder o) =>
        o.ProtectiveStopId is not null ? "backstop"
        : o.TriggerKind is ArmedTriggerKind.PriceBelow or ArmedTriggerKind.PercentDrop
            ? o.PriceBound is > 0m ? "take-profit" : "protective"
        : o.TriggerKind is ArmedTriggerKind.PriceAbove or ArmedTriggerKind.PercentRise ? "take-profit"
        : "exit";

    /// <param name="activeStops">This symbol's protective stops in state <c>active</c>.</param>
    /// <param name="armedSells">This symbol's armed SELL orders still waiting.</param>
    /// <param name="nativeStops">Whether the broker rests stop orders; when it does not, a stop is the agent's own.</param>
    /// <param name="placements">Where each stop's order is now, by stop id (<see cref="StopPlacement"/>). With it, a native
    /// stop counts as Protected only for the shares its order covers AT THE BROKER, and a stop with no order there reads
    /// Missed / HeldOff / Watched / Pending instead. Without it (null), every active stop counts as before. The amount
    /// covered by instructions (<see cref="HoldingCoverage.CoveredQuantity"/>, and so <see cref="NeedsStop"/>) does not
    /// depend on it: a stop that is merely not at the broker this minute is not a holding without a stop.</param>
    public static HoldingCoverage Classify(string symbol, int held, IReadOnlyList<ProtectiveStop> activeStops,
        IReadOnlyList<ArmedOrder> armedSells, bool nativeStops, DateOnly today,
        IReadOnlyDictionary<string, StopPlacementState>? placements = null)
    {
        var labels = armedSells.Select(o => new ArmedSellLabel(o.ArmedId, LabelFor(o), o.Quantity,
            o.TriggerPrice, o.TriggerKind.ToString(), o.ProtectiveStopId, o.Note)).ToList();
        var stopQty = activeStops.Sum(s => Math.Max(0, s.DesiredQuantity));
        var unlinkedProtective = labels.Where(l => l.Label == "protective").Sum(l => l.Quantity);
        var linkedBackstops = labels.Where(l => l.Label == "backstop").Sum(l => l.Quantity);
        var takeProfit = labels.Where(l => l.Label == "take-profit").Sum(l => l.Quantity);
        var exits = labels.Where(l => l.Label == "exit").Sum(l => l.Quantity);

        var cap = Math.Max(0, held);
        var native = nativeStops ? Math.Min(cap, stopQty) : 0;
        // With native stops, a linked backstop is a second copy of the same shares' stop, not more cover.
        var agent = Math.Min(cap, unlinkedProtective + (nativeStops ? 0 : Math.Max(stopQty, linkedBackstops)));
        var covered = Math.Min(cap, native + agent);

        var status = cap == 0 ? CoverageStatus.Unprotected
            : native > 0 ? CoverageStatus.Protected
            : covered > 0 ? CoverageStatus.BackstopOnly
            : takeProfit > 0 ? CoverageStatus.TakeProfitOnly
            : CoverageStatus.Unprotected;

        // What is really at the broker, when the caller knows. Only a broker that rests stops has anything there.
        int? atBroker = null;
        if (placements is not null && nativeStops && cap > 0 && activeStops.Count > 0)
        {
            var states = activeStops
                .Select(s => placements.TryGetValue(s.StopId, out var p) ? p : new StopPlacementState(StopPlacement.Pending))
                .ToList();
            atBroker = Math.Min(cap, states
                .Where(p => p.State == StopPlacement.AtBroker || p.State == StopPlacement.Triggered)
                .Sum(p => Math.Max(0, p.AtBrokerQuantity)));
            var otherCover = Math.Min(cap, unlinkedProtective);
            status = states.Any(p => p.State == StopPlacement.Missed) ? CoverageStatus.Missed
                : atBroker > 0 ? CoverageStatus.Protected
                : states.Any(p => p.State == StopPlacement.HeldOff) ? CoverageStatus.HeldOff
                : states.Any(p => p.State == StopPlacement.Watched) ? CoverageStatus.Watched
                : otherCover > 0 ? CoverageStatus.BackstopOnly
                : CoverageStatus.Pending;
        }

        var warnings = new List<string>();
        if (stopQty + unlinkedProtective > cap && cap > 0)
            warnings.Add($"Protective sells add up to {stopQty + unlinkedProtective:N0} shares, more than the {cap:N0} held.");
        if (takeProfit > cap && cap > 0)
            warnings.Add($"Take-profit sells add up to {takeProfit:N0} shares, more than the {cap:N0} held.");
        if (exits > cap && cap > 0)
            warnings.Add($"Exit sells add up to {exits:N0} shares, more than the {cap:N0} held.");
        if (covered > 0 && covered < cap)
            warnings.Add($"Only {covered:N0} of {cap:N0} shares are covered against a fall.");
        if (atBroker is { } there && status == CoverageStatus.Protected && there < Math.Min(cap, stopQty))
            warnings.Add($"Only {there:N0} of {Math.Min(cap, stopQty):N0} shares under a stop have an order at the broker now.");

        return new HoldingCoverage(symbol, cap, status, covered, covered > 0 && covered < cap, native, agent, Math.Min(cap, takeProfit),
            activeStops.Select(s =>
            {
                var p = placements is not null && placements.TryGetValue(s.StopId, out var known) ? known : null;
                return new CoverageStop(s.StopId, s.StopTrigger, s.StopLimit, s.DesiredQuantity,
                    s.LastPlacedSessionDate == today && s.PlacedQuantity > 0,
                    Placement: placements is null ? null : p?.State ?? StopPlacement.Pending,
                    SellAtMarketIfMissed: s.SellAtMarketIfMissed,
                    TriggeredSinceUtc: p?.TriggeredSinceUtc, MissedAtUtc: p?.MissedAtUtc);
            }).ToList(),
            labels, warnings, atBroker);
    }

    /// <summary>
    /// Where one stop's order is now, from facts the stop worker holds. Pure, for tests. Precedence: a stop set to
    /// Alert/Ask is watched here; a stop held off is held off; a triggered order is triggered (missed once its grace has
    /// run out); a stop placed today is at the broker for what was placed; anything else is pending.
    /// </summary>
    public static StopPlacementState PlacementOf(ProtectiveStop stop, DateOnly today, DateTime nowUtc, bool watchedHere,
        bool heldOff, (DateTime SinceUtc, DateTime MissedAtUtc)? stranded)
    {
        if (watchedHere) return new StopPlacementState(StopPlacement.Watched);
        if (heldOff) return new StopPlacementState(StopPlacement.HeldOff);
        var placed = stop.LastPlacedSessionDate == today ? Math.Max(0, stop.PlacedQuantity) : 0;
        if (stranded is { } s)
            return nowUtc >= s.MissedAtUtc
                ? new StopPlacementState(StopPlacement.Missed, 0, s.SinceUtc, s.MissedAtUtc)
                : new StopPlacementState(StopPlacement.Triggered, placed, s.SinceUtc, s.MissedAtUtc);
        return placed > 0
            ? new StopPlacementState(StopPlacement.AtBroker, Math.Min(placed, Math.Max(0, stop.DesiredQuantity)))
            : new StopPlacementState(StopPlacement.Pending);
    }

    /// <summary>Needs a person's attention: nothing acts on a fall, or only part of the shares are covered.</summary>
    public static bool NeedsStop(HoldingCoverage c) =>
        c.Held > 0 && (c.CoveredQuantity == 0 || c.Partial);
}
