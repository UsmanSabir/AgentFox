using System.Text.RegularExpressions;
using TradingAgent.Market;

namespace TradingAgent.Watchlist;

/// <summary>Who took a protective stop's order off the book.</summary>
public enum DepartureCause
{
    /// <summary>The venue or the broker: a halt, the Friday break, the close, a rejection or expiry — or unknown.</summary>
    Venue,

    /// <summary>The account owner, outside Stockji (the broker's own app): one order, cancelled during the sitting.</summary>
    Owner
}

public sealed record DepartureCall(DepartureCause Cause, string Why);

/// <summary>
/// A protective stop kept off the book after its order was cancelled outside Stockji, or by the owner's choice.
/// </summary>
/// <param name="Kind"><see cref="Wait"/>: put back at <paramref name="UntilUtc"/>. <see cref="OffToday"/>: not put back
/// this session; the next session places it as usual.</param>
/// <param name="Day">The PKT session day the hold belongs to; a hold never outlives it.</param>
public sealed record ExternalCancelHold(string StopId, string Symbol, string Kind, DateTime UntilUtc, DateOnly Day,
    DateTime SetUtc, string Why)
{
    public const string Wait = "wait";
    public const string OffToday = "off-today";

    public bool Holds(DateTime nowUtc, DateOnly today) => Day == today && (Kind == OffToday || nowUtc < UntilUtc);
}

/// <summary>
/// Telling the owner's own cancel from the venue's (owner, 2026-11-29). Live coverage re-places a stop whose order left
/// the book, because a halt — or the Friday break, which cancels every pending order at 12:00 — leaves positions bare.
/// But a stop the owner cancelled in the broker's app, to sell by hand or free the shares, came straight back and the
/// broker refused their sale. The broker reports both the same way, so the cancel's circumstances decide. Pure.
/// </summary>
public static class ExternalCancels
{
    /// <summary>The decision-log rule every external-cancel decision is written under; also the hold's durable record.</summary>
    public const string Rule = "protective-stop.external-cancel";

    private static readonly Regex RefusedOrExpired =
        new(@"\b(REJ|REJECTED|EXP|EXPIRED)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>
    /// The owner's cancel only when EVERY sign points to it; anything else is the venue's, and the stop is re-placed as
    /// before (the safe side: an unwanted stop costs a re-cancel, a missing one can cost the position).
    /// </summary>
    /// <param name="sittingStartUtc">When the sitting now in progress opened; null between sittings.</param>
    /// <param name="marketDisturbed">A halt, or the settling minutes after a reopen.</param>
    /// <param name="othersInBurst">Other stop orders that left the book within the burst window.</param>
    public static DepartureCall Classify(OrderSighting departed, DateTime? sittingStartUtc, bool marketDisturbed,
        int othersInBurst)
    {
        if (departed.Presence != OrderPresence.Cancelled)
            return new(DepartureCause.Venue, "it left the book with no recorded reason");
        if (RefusedOrExpired.IsMatch(departed.Reason))
            return new(DepartureCause.Venue, "the broker rejected or expired it");
        if (marketDisturbed)
            return new(DepartureCause.Venue, "the market is halted or has just reopened");
        if (sittingStartUtc is not { } start)
            return new(DepartureCause.Venue, "the market is between sittings");
        // The Friday break (12:00) and the close cancel every pending order: an order last seen resting in an EARLIER
        // sitting and gone now was cleared by the venue, whoever might also have wanted it gone.
        var seen = departed.Order.LastSeenUtc ?? departed.Order.PlacedUtc;
        if (seen < start)
            return new(DepartureCause.Venue, "it was last seen resting before this sitting opened: the break or the close cleared it");
        if (othersInBurst > 0)
            return new(DepartureCause.Venue, $"{othersInBurst + 1} stop orders left the book at once, as a halt clears them");
        return new(DepartureCause.Owner, "it was cancelled on its own during the sitting, not by Stockji, a halt or the break");
    }

    /// <summary>When the sitting containing <paramref name="pktNow"/> opened, in UTC; null between sittings.</summary>
    public static DateTime? SittingStartUtc(IReadOnlyList<(TimeOnly Start, TimeOnly End)>? sittings, DateTime pktNow)
    {
        if (sittings is null) return null;
        var time = TimeOnly.FromDateTime(pktNow);
        foreach (var (start, end) in sittings)
            if (time >= start && time < end)
                return TimeZoneInfo.ConvertTimeToUtc(DateTime.SpecifyKind(pktNow.Date + start.ToTimeSpan(), DateTimeKind.Unspecified),
                    PsxTime.Zone);
        return null;
    }

    /// <summary>The words a hold is stored and shown with: "wait until 2026-12-04T07:15:00Z", "off today", "released".</summary>
    public static string Describe(ExternalCancelHold? hold) =>
        hold is null ? "released"
        : hold.Kind == ExternalCancelHold.OffToday ? "off today"
        : $"wait until {hold.UntilUtc:O}";

    /// <summary>
    /// Rebuilds today's holds from the decision log (the latest row per stop wins), so a restart keeps "off today" and a
    /// pending wait. Rows not in <see cref="Describe"/>'s words are ignored.
    /// </summary>
    public static Dictionary<string, ExternalCancelHold> Restore(IEnumerable<TradingAgent.Persistence.RuleShadowDecision> rows,
        DateOnly today, DateTime nowUtc)
    {
        var holds = new Dictionary<string, ExternalCancelHold>(StringComparer.Ordinal);
        foreach (var row in rows.Where(r => r.Rule == Rule && r.SubjectId is { Length: > 0 }).OrderBy(r => r.RecordedUtc))
        {
            var id = row.SubjectId!;
            var said = row.ShadowDecision;
            if (said == "released") { holds.Remove(id); continue; }
            ExternalCancelHold? hold = said == "off today"
                ? new(id, row.Symbol ?? "", ExternalCancelHold.OffToday, DateTime.MaxValue, today, row.RecordedUtc, row.Detail)
                : said.StartsWith("wait until ", StringComparison.Ordinal)
                  && DateTime.TryParse(said["wait until ".Length..], null, System.Globalization.DateTimeStyles.RoundtripKind, out var until)
                    ? new(id, row.Symbol ?? "", ExternalCancelHold.Wait, until.ToUniversalTime(), today, row.RecordedUtc, row.Detail)
                    : null;
            if (hold is not null) holds[id] = hold;
        }
        foreach (var gone in holds.Where(h => !h.Value.Holds(nowUtc, today)).Select(h => h.Key).ToList()) holds.Remove(gone);
        return holds;
    }
}
