using System.Collections.Concurrent;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;

namespace TradingAgent.Research;

/// <summary>Official PSX index membership from the data portal's constituent tables.</summary>
public sealed partial class PsxDataClient
{
    private readonly ConcurrentDictionary<string, (DateTime RetrievedAtUtc, IReadOnlyList<string> Symbols,
            IReadOnlyDictionary<string, decimal>? Weights)>
        _indexConstituents = new(StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim _indexConstituentGate = new(1, 1);
    private static readonly TimeSpan IndexConstituentTtl = TimeSpan.FromMinutes(15);
    private static readonly Regex IndexConstituentTableRegex = new(
        @"INDEX\s+Constituents</h2>[\s\S]*?<table[^>]*>(?<table>[\s\S]*?)</table>",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex IndexCompanyLinkRegex = new(
        @"href\s*=\s*[""']/?company/(?<symbol>[A-Z0-9_-]+)[""']",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex IndexHeaderCellRegex = new(
        @"<th[^>]*>(?<text>[\s\S]*?)</th>", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex IndexRowRegex = new(
        @"<tr[^>]*>(?<row>[\s\S]*?)</tr>", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex IndexDataCellRegex = new(
        @"<td[^>]*>(?<cell>[\s\S]*?)</td>", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex IndexTagRegex = new(@"<[^>]+>", RegexOptions.Compiled);

    /// <summary>
    /// Official membership of one index, with each member's index weight (percent, the portal's
    /// <c>IDX WTG (%)</c> column) when the page carries it. The weights are held in the same
    /// 15-minute memory cache as the membership, one entry per index.
    /// </summary>
    public async Task<PsxIndexConstituents> GetIndexConstituentsAsync(
        string index, CancellationToken ct = default)
    {
        index = NormalizePortalSymbol(index, "index");
        var baseUrl = _options.Value.PsxDataBaseUrl.TrimEnd('/');
        var sourceUrl = $"{baseUrl}/indices/{index}";

        if (_indexConstituents.TryGetValue(index, out var cached)
            && DateTime.UtcNow - cached.RetrievedAtUtc < IndexConstituentTtl)
        {
            return new(index, cached.Symbols, cached.RetrievedAtUtc, sourceUrl, Weights: cached.Weights);
        }

        await _indexConstituentGate.WaitAsync(ct);
        try
        {
            if (_indexConstituents.TryGetValue(index, out cached)
                && DateTime.UtcNow - cached.RetrievedAtUtc < IndexConstituentTtl)
            {
                return new(index, cached.Symbols, cached.RetrievedAtUtc, sourceUrl, Weights: cached.Weights);
            }

            try
            {
                var html = await _http.GetStringAsync(sourceUrl, ct);
                var symbols = ParseIndexConstituentTable(html);
                if (symbols.Count == 0)
                    return new(index, [], DateTime.UtcNow, sourceUrl,
                        "The official PSX index page returned no recognizable constituents.");

                var weights = ParseIndexConstituentWeights(html);
                IReadOnlyDictionary<string, decimal>? known = weights.Count > 0 ? weights : null;
                var retrievedAtUtc = DateTime.UtcNow;
                _indexConstituents[index] = (retrievedAtUtc, symbols, known);
                return new(index, symbols, retrievedAtUtc, sourceUrl, Weights: known);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "[PsxData] Index constituents failed for {Index}.", index);
                return new(index, [], DateTime.UtcNow, sourceUrl,
                    $"The official PSX index page could not be read: {ex.Message}");
            }
        }
        finally
        {
            _indexConstituentGate.Release();
        }
    }

    /// <summary>
    /// Parses the portal table by its semantic <c>data-name="symbol"</c> header. Keeping this public
    /// makes a portal markup change independently testable without a live network request.
    /// </summary>
    public static IReadOnlyList<string> ParseIndexConstituentTable(string? html)
    {
        var semantic = ParseDataTable(html)
            .Select(row => row.GetValueOrDefault("symbol")?.Trim().ToUpperInvariant() ?? "")
            .Where(symbol => symbol.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(symbol => symbol, StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (semantic.Count > 0) return semantic;

        // Unlike market-watch, the current constituent table has visible headers only. Scope the
        // fallback to the table immediately following "INDEX Constituents" before reading its
        // official /company/{ticker} links, so unrelated company links elsewhere on the page cannot
        // leak into membership.
        if (string.IsNullOrWhiteSpace(html)
            || IndexConstituentTableRegex.Match(html) is not { Success: true } table)
            return [];

        return IndexCompanyLinkRegex.Matches(table.Groups["table"].Value)
            .Select(match => match.Groups["symbol"].Value.ToUpperInvariant())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(symbol => symbol, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>
    /// Each member's index weight in percent, read from the column headed <c>IDX WTG (%)</c> and the
    /// member's official <c>/company/{ticker}</c> link. Empty when the page has no such column; a row
    /// whose weight cannot be read is left out rather than counted as zero.
    /// </summary>
    public static IReadOnlyDictionary<string, decimal> ParseIndexConstituentWeights(string? html)
    {
        var weights = new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(html)) return weights;
        var table = IndexConstituentTableRegex.Match(html) is { Success: true } m ? m.Groups["table"].Value : html;

        var headers = IndexHeaderCellRegex.Matches(table)
            .Select(h => IndexTagRegex.Replace(h.Groups["text"].Value, "").Trim())
            .ToList();
        var column = headers.FindIndex(h => Regex.IsMatch(h, @"^IDX\s*WTG", RegexOptions.IgnoreCase));
        if (column < 0) return weights;

        foreach (Match row in IndexRowRegex.Matches(table))
        {
            var cells = IndexDataCellRegex.Matches(row.Groups["row"].Value).Select(c => c.Groups["cell"].Value).ToList();
            if (cells.Count <= column) continue;
            if (IndexCompanyLinkRegex.Match(cells[0]) is not { Success: true } link) continue;
            var text = IndexTagRegex.Replace(cells[column], "").Trim().TrimEnd('%').Replace(",", "").Trim();
            if (decimal.TryParse(text, System.Globalization.NumberStyles.Number,
                    System.Globalization.CultureInfo.InvariantCulture, out var weight) && weight >= 0)
                weights[link.Groups["symbol"].Value.ToUpperInvariant()] = weight;
        }
        return weights;
    }
}

/// <param name="Weights">Index weight per member in percent, or null when the page did not carry them.</param>
public sealed record PsxIndexConstituents(
    string Index,
    IReadOnlyList<string> Symbols,
    DateTime RetrievedAtUtc,
    string SourceUrl,
    string? Error = null,
    IReadOnlyDictionary<string, decimal>? Weights = null);
