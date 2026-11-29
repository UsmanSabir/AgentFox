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
}

/// <summary>One armed SELL, labelled by what it is for.</summary>
/// <param name="Label"><c>protective</c> (a downside trigger), <c>backstop</c> (the agent's copy of a native stop),
/// <c>take-profit</c> (a sell above the price) or <c>exit</c> (scheduled, event or rule).</param>
public sealed record ArmedSellLabel(string ArmedId, string Label, int Quantity, decimal? TriggerPrice, string TriggerKind,
    string? ProtectiveStopId, string? Note);

/// <param name="HoldKind">Set while the stop is kept off the book (ExternalCancels): <c>wait</c> until
/// <paramref name="HeldUntilUtc"/>, or <c>off-today</c>.</param>
public sealed record CoverageStop(string StopId, decimal Trigger, decimal Limit, int Quantity, bool PlacedToday,
    string? HoldKind = null, DateTime? HeldUntilUtc = null);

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
    IReadOnlyList<string> Warnings);

/// <summary>
/// Per-holding protection status, pure, for tests and for the dashboard (P0): what covers each holding against a fall,
/// how much of it, and what every armed sell is for — with a warning wherever sells of one kind add up to more shares
/// than are held (the second would be refused by the venue's custody rule, or would sell short if it were not).
/// </summary>
public static class ProtectionCoverage
{
    public static string LabelFor(ArmedOrder o) =>
        o.ProtectiveStopId is not null ? "backstop"
        : o.TriggerKind is ArmedTriggerKind.PriceBelow or ArmedTriggerKind.PercentDrop ? "protective"
        : o.TriggerKind is ArmedTriggerKind.PriceAbove or ArmedTriggerKind.PercentRise ? "take-profit"
        : "exit";

    /// <param name="activeStops">This symbol's protective stops in state <c>active</c>.</param>
    /// <param name="armedSells">This symbol's armed SELL orders still waiting.</param>
    /// <param name="nativeStops">Whether the broker rests stop orders; when it does not, a stop is the agent's own.</param>
    public static HoldingCoverage Classify(string symbol, int held, IReadOnlyList<ProtectiveStop> activeStops,
        IReadOnlyList<ArmedOrder> armedSells, bool nativeStops, DateOnly today)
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

        var warnings = new List<string>();
        if (stopQty + unlinkedProtective > cap && cap > 0)
            warnings.Add($"Protective sells add up to {stopQty + unlinkedProtective:N0} shares, more than the {cap:N0} held.");
        if (takeProfit > cap && cap > 0)
            warnings.Add($"Take-profit sells add up to {takeProfit:N0} shares, more than the {cap:N0} held.");
        if (exits > cap && cap > 0)
            warnings.Add($"Exit sells add up to {exits:N0} shares, more than the {cap:N0} held.");
        if (covered > 0 && covered < cap)
            warnings.Add($"Only {covered:N0} of {cap:N0} shares are covered against a fall.");

        return new HoldingCoverage(symbol, cap, status, covered, covered > 0 && covered < cap, native, agent, Math.Min(cap, takeProfit),
            activeStops.Select(s => new CoverageStop(s.StopId, s.StopTrigger, s.StopLimit, s.DesiredQuantity,
                s.LastPlacedSessionDate == today && s.PlacedQuantity > 0)).ToList(),
            labels, warnings);
    }

    /// <summary>Needs a person's attention: nothing acts on a fall, or only part of the shares are covered.</summary>
    public static bool NeedsStop(HoldingCoverage c) =>
        c.Held > 0 && (c.CoveredQuantity == 0 || c.Partial);
}
