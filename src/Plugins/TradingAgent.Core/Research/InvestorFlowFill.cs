using System.Globalization;
using System.Text.Json;
using TradingAgent.AhlAnalytics;

namespace TradingAgent.Research;

/// <summary>
/// A day's figures from a second source, kept beside a day the main source could not give: one withheld as a repeat
/// (<see cref="InvestorFlowDayState.Quarantined"/>) or left empty though PSX traded (<see cref="InvestorFlowDayState.Absent"/>).
/// <see cref="RawJson"/> is the second source's answer as served, so the figures can be re-read and checked; the main
/// source's own tables for the day stay as they were, the evidence of why the day needed filling. docs/investor-flows.md,
/// "Filling a gap from the research service".
/// </summary>
public sealed record StoredFlowFill(DateOnly Date, string Source, DateTime FetchedUtc, string RawJson);

/// <summary>
/// Where a gap is filled from. Answers the day's raw rows as <c>{"foreign":…,"local":…}</c>, or null when the source cannot
/// answer (no sign-in, refused, nothing for the day): a null is "not filled", never an empty day.
/// </summary>
public interface IInvestorFlowFillSource
{
    /// <summary>Shown beside a filled day: whose figures these are and who served them.</summary>
    string Name { get; }

    Task<string?> GetRawDayAsync(DateOnly day, CancellationToken ct = default);
}

/// <summary>
/// The broker's research service (CapitalStake, the dashboard behind the chart's daily bars and the Dividends tab):
/// <c>POST /api/v3/portfolio-investments?type={foreign|local}&amp;date=</c>, under the agent's own research sign-in.
/// Measured on AHL 2026-12-15 against SCS (identical buy and sell figures; nets within a few rupees) and on 2026-12-23,
/// when it served 3 Dec 2026's own figures where SCS had repeated 1 Dec's; on AKD the same day, identical to AHL's to the
/// rupee. Not measured for JS or Foundation: where the endpoint does not answer, nothing is filled.
/// </summary>
public sealed class ResearchFlowFillSource(AhlAnalyticsClient research) : IInvestorFlowFillSource
{
    public string Name => "NCCPL FIPI/LIPI, as served by the broker's research service (CapitalStake)";

    public async Task<string?> GetRawDayAsync(DateOnly day, CancellationToken ct = default)
    {
        var foreign = await research.GetPortfolioInvestmentsRawAsync("foreign", day, ct);
        if (foreign is null) return null;
        var local = await research.GetPortfolioInvestmentsRawAsync("local", day, ct);
        if (local is null) return null;
        return $"{{\"foreign\":{foreign},\"local\":{local}}}";
    }
}

/// <summary>Turning a fill into the main source's rows, and checking it is not itself a repeat. Pure.</summary>
public static class InvestorFlowFill
{
    /// <summary>
    /// Two days' rupee nets per investor type agree within this much when they are the same figures served twice. The research
    /// service and SCS round differently, and agreed within ±7 PKR on every type of three days (2026-12-15).
    /// </summary>
    internal const decimal SameNetPkr = 100m;

    /// <summary>
    /// The research rows as the main source's: per investor type and market (PKR and shares, sells positive), and per sector and
    /// type in US$ millions (volumes in millions of shares) with the three foreign types as one <c>FIPI</c> line, as SCS gives it.
    /// The research service gives US$ for the net only, so buy and sell US$ use the day's own rate, the rupee net over the US$ net
    /// across the day's rows (within about 0.001% of SCS, 2026-12-15). Empty when the day has no rows. Throws
    /// <see cref="InvalidDataException"/> on a shape it does not know, or rows with no US$ to take a rate from.
    /// </summary>
    public static (IReadOnlyList<SectorInvestorFlow> Sectors, IReadOnlyList<InvestorTypeFlow> Investors) Parse(string rawJson)
    {
        using var doc = JsonDocument.Parse(rawJson);
        var rows = new List<Row>();
        foreach (var side in new[] { "foreign", "local" })
        {
            if (!doc.RootElement.TryGetProperty(side, out var answer) || !answer.TryGetProperty("data", out var data))
                throw new InvalidDataException($"The research answer for {side} has no data list.");
            if (data.ValueKind == JsonValueKind.Null) continue;
            if (data.ValueKind != JsonValueKind.Array) throw new InvalidDataException($"The research answer for {side} is not a list.");
            foreach (var r in data.EnumerateArray()) rows.Add(Row.From(r));
        }
        if (rows.Count == 0) return ([], []);

        var usd = rows.Sum(r => Math.Abs(r.Usd));
        if (usd == 0m) throw new InvalidDataException("The research rows carry no US$ figure to take the day's rate from.");
        var rate = rows.Sum(r => Math.Abs(r.NetPkr)) / usd;

        var investors = rows
            .GroupBy(r => (r.Foreign, r.Client, r.Market))
            .Select(g => new InvestorTypeFlow(
                g.Key.Foreign ? InvestorSide.Foreign : InvestorSide.Local, g.Key.Client, g.Key.Market,
                (long)g.Sum(r => r.BuyShares), g.Sum(r => r.BuyPkr), (long)g.Sum(r => r.SellShares), g.Sum(r => r.SellPkr),
                g.Sum(r => r.NetPkr)))
            .ToList();
        var sectors = rows
            .GroupBy(r => (r.Sector, Type: r.Foreign ? "FIPI" : r.Client))
            .Select(g => new SectorInvestorFlow(
                g.Key.Sector, g.Key.Type,
                g.Sum(r => r.BuyShares) / 1e6m, Math.Round(g.Sum(r => r.BuyPkr) / rate / 1e6m, 6),
                g.Sum(r => r.SellShares) / 1e6m, Math.Round(g.Sum(r => r.SellPkr) / rate / 1e6m, 6),
                Math.Round(g.Sum(r => r.Usd) / 1e6m, 6)))
            .ToList();
        return (sectors, investors);
    }

    /// <summary>
    /// The earlier day a fill repeats, or null: one whose rupee net per investor type (all markets, as the main source's market
    /// tables' fingerprints carry them) agrees with the fill's within <see cref="SameNetPkr"/> on every type, with at least two
    /// types that moved (a real day moves eight or more; two is enough to tell a copy from a quiet day). The same check the main source's days get, so a second source repeating the same day fills nothing.
    /// </summary>
    public static DateOnly? RepeatsEarlier(IReadOnlyList<InvestorTypeFlow> fill, IEnumerable<(DateOnly Date, IReadOnlyDictionary<string, decimal> NetPkrByType)> earlier)
    {
        var mine = fill.GroupBy(r => r.InvestorType).ToDictionary(g => g.Key, g => g.Sum(r => r.NetPkr), StringComparer.Ordinal);
        if (mine.Count(kv => Math.Abs(kv.Value) > SameNetPkr) < 2) return null;
        foreach (var (date, theirs) in earlier)
        {
            var keys = mine.Keys.Union(theirs.Keys).ToList();
            if (keys.All(k => Math.Abs(mine.GetValueOrDefault(k) - theirs.GetValueOrDefault(k)) <= SameNetPkr)) return date;
        }
        return null;
    }

    private sealed record Row(bool Foreign, string Client, string Market, string Sector, decimal BuyShares, decimal BuyPkr,
        decimal SellShares, decimal SellPkr, decimal NetPkr, decimal Usd)
    {
        public static Row From(JsonElement r)
        {
            string Text(string name) => r.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()!.Trim()
                : r.TryGetProperty(name, out v) && v.ValueKind == JsonValueKind.Null ? ""
                : throw new InvalidDataException($"A research row has no {name}.");
            decimal Num(string name) => r.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDecimal()
                : r.TryGetProperty(name, out v) && v.ValueKind == JsonValueKind.String
                  && decimal.TryParse(v.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var d) ? d
                : throw new InvalidDataException($"A research row has no number for {name}.");
            var foreign = r.TryGetProperty("is_foreign", out var f) && f.ValueKind == JsonValueKind.True;
            var client = Text("client");
            if (client.Length == 0) throw new InvalidDataException("A research row names no investor type.");
            return new Row(foreign, client.ToUpperInvariant(), Text("market"), InvestorFlowClient.SectorName(Text("sector")),
                Math.Abs(Num("buy_vol")), Math.Abs(Num("buy_val")), Math.Abs(Num("sell_vol")), Math.Abs(Num("sell_val")),
                Num("net_val"), Num("usd"));
        }
    }
}
