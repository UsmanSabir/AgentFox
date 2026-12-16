using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace TradingAgent.Research;

/// <summary>
/// A trading day held back because the source served another day's figures for it. Measured 2026-12-15: SCS Trade
/// answered 3 Dec 2026 with 1 Dec's rows on all three tables (two byte-identical, the third the same rows in another
/// order). Such a day is a known GAP, never zero flow: it carries no rows, it is left out of every sum, and a reader is
/// told it is missing. <see cref="RepeatOf"/> is the earliest earlier day it matched; <see cref="Evidence"/> names each
/// check that matched, table by table, in words; <see cref="Checks"/> names the same checks as codes,
/// <c>{table}:content-hash</c> and <c>{table}:net-by-type</c>, each once.
/// </summary>
public sealed record InvestorFlowQuarantine(DateOnly Date, DateOnly RepeatOf, IReadOnlyList<string> Evidence, IReadOnlyList<string>? Checks = null);

/// <summary>What one table's answer for one day looks like, for comparing days: a canonical hash and the net per investor type.</summary>
internal sealed record TableFingerprint(string Table, int Rows, string ContentHash, IReadOnlyDictionary<string, decimal> NetByType);

/// <summary>
/// Whether a day's answers repeat an earlier day's (docs/investor-flows.md, "A day served twice"). Pure: no I/O, no clock.
///
/// <para>
/// <b>Two independent checks, per table.</b> The CONTENT HASH parses the rows, writes each one with its fields in name
/// order and every number rounded to <see cref="Decimals"/> places, sorts the rows by that text and hashes the lot, so a
/// changed row order, field order or float tail cannot hide a repeat (the 3 Dec local table differed from 1 Dec's only in
/// row order). The NET BY TYPE check sums each investor type's net and matches when every type's total equals an earlier
/// day's; it would still catch a repeat whose rows had been re-cut. Either one matching on any table holds the whole day
/// back, because a day whose tables disagree about which day they describe has no consistent figures to show.
/// </para>
///
/// <para>
/// A day is compared only with EARLIER days: when two days carry the same figures it is the later one the source failed
/// to update, so the earlier one stays. Tables with no rows are never compared (an unpublished day is not a repeat), and a
/// net-by-type match needs at least one non-zero total.
/// </para>
/// </summary>
internal static class InvestorFlowIntegrity
{
    /// <summary>How many earlier trading days a day is compared with.</summary>
    internal const int LookbackTradingDays = 10;
    /// <summary>The calendar span searched for those trading days, so a long closure cannot make the search run away.</summary>
    internal const int LookbackCalendarDays = 40;
    /// <summary>Decimal places numbers are rounded to before comparing (the source publishes US$ M to 6 places).</summary>
    internal const int Decimals = 6;

    public static TableFingerprint Fingerprint(string table, IReadOnlyList<JsonElement> rows, string typeField, string netField) =>
        new(table, rows.Count, CanonicalHash(rows), NetByType(rows, typeField, netField));

    /// <summary>SHA-256 of the rows written canonically: fields in name order, numbers rounded, rows sorted by that text.</summary>
    public static string CanonicalHash(IReadOnlyList<JsonElement> rows)
    {
        var lines = rows.Select(CanonicalRow).OrderBy(l => l, StringComparer.Ordinal);
        var text = string.Join('\n', lines);
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
    }

    internal static string CanonicalRow(JsonElement row)
    {
        if (row.ValueKind != JsonValueKind.Object) return Value(row);
        return string.Join('\u001f', row.EnumerateObject()
            .OrderBy(p => p.Name, StringComparer.Ordinal)
            .Select(p => $"{p.Name}={Value(p.Value)}"));
    }

    private static string Value(JsonElement v) => v.ValueKind switch
    {
        JsonValueKind.Number => Number(v.TryGetDecimal(out var d) ? d : (decimal)v.GetDouble()),
        // A number the site happens to send as text compares equal to the same number sent bare.
        JsonValueKind.String => decimal.TryParse(v.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var s)
            ? Number(s) : v.GetString()!.Trim(),
        JsonValueKind.Null or JsonValueKind.Undefined => "null",
        JsonValueKind.True => "true",
        JsonValueKind.False => "false",
        _ => v.GetRawText()
    };

    private static string Number(decimal n)
    {
        var r = Math.Round(n, Decimals, MidpointRounding.ToEven);
        return r == 0 ? "0" : r.ToString("0.######", CultureInfo.InvariantCulture);
    }

    /// <summary>Each investor type's net, summed over the table's rows and rounded. A row without the type or net counts nowhere.</summary>
    public static IReadOnlyDictionary<string, decimal> NetByType(IReadOnlyList<JsonElement> rows, string typeField, string netField)
    {
        var sum = new Dictionary<string, decimal>(StringComparer.Ordinal);
        foreach (var r in rows)
        {
            if (!r.TryGetProperty(typeField, out var t) || t.ValueKind != JsonValueKind.String) continue;
            if (!r.TryGetProperty(netField, out var n)) continue;
            decimal value;
            if (n.ValueKind == JsonValueKind.Number) value = n.TryGetDecimal(out var d) ? d : (decimal)n.GetDouble();
            else if (n.ValueKind == JsonValueKind.String
                     && decimal.TryParse(n.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var s)) value = s;
            else continue;
            var key = t.GetString()!.Trim();
            sum[key] = sum.GetValueOrDefault(key) + value;
        }
        return sum.ToDictionary(e => e.Key, e => Math.Round(e.Value, Decimals, MidpointRounding.ToEven), StringComparer.Ordinal);
    }

    /// <summary>
    /// The quarantine for <paramref name="day"/> when any of its tables repeats the same table of an earlier day, or null.
    /// <paramref name="earlier"/> is the earlier days that were read (any order); a day that could not be read is simply absent.
    /// </summary>
    public static InvestorFlowQuarantine? Check(
        DateOnly day,
        IReadOnlyList<TableFingerprint> tables,
        IEnumerable<(DateOnly Date, IReadOnlyList<TableFingerprint> Tables)> earlier)
    {
        var evidence = new List<string>();
        var checks = new List<string>();
        DateOnly? repeatOf = null;
        foreach (var (date, theirs) in earlier.Where(e => e.Date < day).OrderByDescending(e => e.Date))
        {
            foreach (var mine in tables.Where(t => t.Rows > 0))
            {
                var other = theirs.FirstOrDefault(t => t.Table == mine.Table && t.Rows > 0);
                if (other is null) continue;
                var matched = false;
                if (mine.ContentHash == other.ContentHash)
                {
                    evidence.Add($"{mine.Table}: the same rows as {date:yyyy-MM-dd}");
                    checks.Add($"{mine.Table}:content-hash");
                    matched = true;
                }
                if (SameTotals(mine.NetByType, other.NetByType))
                {
                    evidence.Add($"{mine.Table}: the same net for every investor type as {date:yyyy-MM-dd}");
                    checks.Add($"{mine.Table}:net-by-type");
                    matched = true;
                }
                // The earliest match is the original: a later one may itself be a copy of it.
                if (matched) repeatOf = date;
            }
        }
        return repeatOf is { } original ? new InvestorFlowQuarantine(day, original, evidence, checks.Distinct().ToList()) : null;
    }

    internal static bool SameTotals(IReadOnlyDictionary<string, decimal> a, IReadOnlyDictionary<string, decimal> b) =>
        a.Count > 0 && a.Count == b.Count && a.Values.Any(v => v != 0)
        && a.All(e => b.TryGetValue(e.Key, out var v) && v == e.Value);
}
