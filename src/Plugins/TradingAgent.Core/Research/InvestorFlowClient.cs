using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using AgentFox.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using TradingAgent.Config;
using TradingAgent.Market;

namespace TradingAgent.Research;

/// <summary>Which half of NCCPL's report a row comes from: FIPI (foreign investors) or LIPI (local investors).</summary>
[JsonConverter(typeof(JsonStringEnumConverter<InvestorSide>))]
public enum InvestorSide { Foreign, Local }

/// <summary>
/// One sector × investor type row of NCCPL's sector-wise FIPI/LIPI table, for one day or summed over a period.
/// Values are US$ millions and volumes millions of shares, as published. Sells are positive amounts here
/// (the source signs them negative); <see cref="NetUsdMillions"/> is buy minus sell. <see cref="InvestorType"/>
/// <c>FIPI</c> is every foreign investor together; the other types are local.
/// </summary>
public sealed record SectorInvestorFlow(
    string Sector,
    string InvestorType,
    decimal BuyVolumeMillions,
    decimal BuyUsdMillions,
    decimal SellVolumeMillions,
    decimal SellUsdMillions,
    decimal NetUsdMillions);

/// <summary>
/// One investor type × PSX market row of NCCPL's FIPI or LIPI table. PKR and shares. <see cref="Market"/> is
/// PSX's market code as published (<c>REG</c> regular, <c>FUT</c> futures, <c>GEM</c>, <c>NDM</c>, <c>BNB</c>, …);
/// sells are positive amounts and <see cref="NetPkr"/> is buy minus sell.
/// </summary>
public sealed record InvestorTypeFlow(
    InvestorSide Side,
    string InvestorType,
    string Market,
    long BuyShares,
    decimal BuyPkr,
    long SellShares,
    decimal SellPkr,
    decimal NetPkr);

/// <summary>
/// One trading day's flows. Empty lists mean NCCPL has published nothing for that day: a day not traded, or
/// today before the evening release. That is an answer, not a failure. A day with a <see cref="Quarantine"/> is
/// different: the source answered with another day's figures, so its rows are withheld and it is a known gap.
/// </summary>
public sealed record InvestorFlowDay(
    DateOnly Date,
    IReadOnlyList<SectorInvestorFlow> Sectors,
    IReadOnlyList<InvestorTypeFlow> Investors,
    InvestorFlowQuarantine? Quarantine = null)
{
    public bool Published => Quarantine is null && (Sectors.Count > 0 || Investors.Count > 0);
}

/// <summary>
/// A period's flows: each published day, and the same rows summed over the period. <see cref="NotPublished"/>
/// lists the trading days in the range that had nothing (today before the release, or an unannounced closure).
/// <see cref="Quarantined"/> lists the days withheld because the source repeated an earlier day's figures; they are
/// in neither of the other lists and in no total.
/// </summary>
public sealed record InvestorFlowPeriod(
    DateOnly From,
    DateOnly To,
    IReadOnlyList<InvestorFlowDay> Days,
    IReadOnlyList<DateOnly> NotPublished,
    IReadOnlyList<SectorInvestorFlow> SectorTotals,
    IReadOnlyList<InvestorTypeFlow> InvestorTotals,
    IReadOnlyList<InvestorFlowQuarantine> Quarantined);

/// <summary>The most recent published day (null when none in the lookback), and the withheld days passed over on the way to it.</summary>
public sealed record InvestorFlowLatest(InvestorFlowDay? Day, IReadOnlyList<InvestorFlowQuarantine> Quarantined);

/// <summary>
/// NCCPL's daily investor flows (FIPI/LIPI): how much each investor type (foreign, individuals, companies, banks,
/// mutual funds, insurance, NBFCs, brokers' own book, other organisations) bought and sold, overall and by sector.
/// Never per stock: NCCPL publishes only these aggregates. End of day only, released the same evening.
///
/// <para>
/// <b>Source.</b> NCCPL computes these (it alone sees the investor type behind every trade, through each
/// investor's UIN) but its own site sits behind a browser challenge a server cannot pass. SCS Trade republishes
/// the same tables through page methods on <c>scstrade.com/FIPILIPI.aspx</c>, which is what this reads. That is
/// an unofficial source: the methods are the site's own plumbing, not a published API, and can change without
/// notice. A changed shape fails loudly (<see cref="InvestorFlowUnavailableException"/>), never as wrong numbers.
/// See docs/investor-flows.md.
/// </para>
///
/// <para>
/// <b>Requests.</b> Always ONE day at a time (three tables: sector-wise, FIPI, LIPI), so every agent behind a
/// hosting machine's shared cache asks the identical question and a period is the agent's own sum of its days.
/// Days the calendar says were not traded, and future days, are answered empty without asking. At most
/// <see cref="UpstreamConcurrency"/> requests are in flight per agent.
/// </para>
///
/// <para>
/// <b>A day served twice.</b> The source has answered a trading day with an earlier day's figures (3 Dec 2026 came back
/// as 1 Dec). Every day is therefore compared with the <see cref="InvestorFlowIntegrity.LookbackTradingDays"/> trading
/// days before it, which are read (and cached) for the purpose, and a repeat is withheld as a
/// <see cref="InvestorFlowQuarantine"/>: no rows, in no sum, reported as a gap. An earlier day that cannot be read is
/// left out of the comparison rather than failing the day; it is asked again after its failure expires.
/// </para>
///
/// <para>
/// <b>Retention.</b> Memory only, one entry per day, at most <see cref="MaxCachedDays"/>. A day within
/// <see cref="RecentDays"/> of today is kept <see cref="RecentDayTtl"/> (it may still be published or
/// corrected); an older day <see cref="SettledDayTtl"/>. A failure is remembered <see cref="FailureTtl"/>, so a
/// refusing site is asked once in that window. Expired entries are swept on every new entry and the oldest are
/// dropped past the cap; a restart drops all of it.
/// </para>
/// </summary>
public sealed class InvestorFlowClient
{
    /// <summary>Shown beside every figure: whose numbers these are and who served them.</summary>
    public const string SourceName = "NCCPL FIPI/LIPI, as republished by SCS Trade (scstrade.com)";

    internal const int MaxPeriodDays = 31;
    internal const int MaxCachedDays = 400;
    internal const int RecentDays = 3;
    internal const int UpstreamConcurrency = 2;
    internal const int LatestLookbackDays = 10;
    internal static readonly TimeSpan RecentDayTtl = TimeSpan.FromMinutes(30);
    internal static readonly TimeSpan SettledDayTtl = TimeSpan.FromHours(12);
    internal static readonly TimeSpan FailureTtl = TimeSpan.FromMinutes(5);

    internal const string SectorMethod = "loadfipisector";
    internal const string ForeignMethod = "loadfipi";
    internal const string LocalMethod = "loadlipi";

    private readonly IOptions<TradingAgentOptions> _options;
    private readonly IMarketCalendar _calendar;
    private readonly ILogger<InvestorFlowClient> _logger;
    private readonly HttpClient _http;
    private readonly TimeProvider _clock;
    private readonly SemaphoreSlim _upstream = new(UpstreamConcurrency);
    private readonly ConcurrentDictionary<DateOnly, DayEntry> _days = new();

    public InvestorFlowClient(
        IOptions<TradingAgentOptions> options,
        IMarketCalendar calendar,
        ILogger<InvestorFlowClient> logger)
        : this(options, calendar, logger, HttpResilienceFactory.Create(TimeSpan.FromSeconds(25)), TimeProvider.System)
    {
    }

    internal InvestorFlowClient(
        IOptions<TradingAgentOptions> options,
        IMarketCalendar calendar,
        ILogger<InvestorFlowClient> logger,
        HttpClient http,
        TimeProvider clock)
    {
        _options = options;
        _calendar = calendar;
        _logger = logger;
        _http = http;
        _clock = clock;
        // Same honest identity as the PSX portal client; some front ends refuse a request with no UA.
        if (_http.DefaultRequestHeaders.UserAgent.Count == 0)
            _http.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (compatible; AgentFox-TradingResearch/1.0)");
    }

    public bool Enabled => _options.Value.InvestorFlowsEnabled;

    /// <summary>The exchange's calendar date now.</summary>
    public DateOnly Today => PsxTime.Today(_clock.GetUtcNow().UtcDateTime);

    /// <summary>
    /// One day's flows. Empty (not published) for a day not traded, a future day, or today before the release; withheld
    /// (<see cref="InvestorFlowDay.Quarantine"/>) when the source repeated an earlier day's figures for it.
    /// </summary>
    public async Task<InvestorFlowDay> GetDayAsync(DateOnly day, CancellationToken ct = default)
    {
        EnsureEnabled();
        if (day > Today || !_calendar.IsTradingDay(day)) return Empty(day);
        var raws = await ReadWithLookbackAsync([day], ct);
        return Judge(day, raws);
    }

    /// <summary>
    /// The most recent published day, looking back at most <see cref="LatestLookbackDays"/> calendar days from
    /// today (null when none of them has anything), and any withheld day passed over on the way.
    /// </summary>
    public async Task<InvestorFlowLatest> GetLatestAsync(CancellationToken ct = default)
    {
        EnsureEnabled();
        var today = Today;
        var skipped = new List<InvestorFlowQuarantine>();
        for (var back = 0; back < LatestLookbackDays; back++)
        {
            var day = await GetDayAsync(today.AddDays(-back), ct);
            if (day.Published) return new InvestorFlowLatest(day, skipped);
            if (day.Quarantine is { } q) skipped.Add(q);
        }
        return new InvestorFlowLatest(null, skipped);
    }

    /// <summary>
    /// Every day from <paramref name="from"/> to <paramref name="to"/> (inclusive, at most <see cref="MaxPeriodDays"/>
    /// days; a range reaching past today stops at today), and their sum.
    /// </summary>
    public async Task<InvestorFlowPeriod> GetPeriodAsync(DateOnly from, DateOnly to, CancellationToken ct = default)
    {
        EnsureEnabled();
        if (to < from) throw new ArgumentException($"The period ends ({to:yyyy-MM-dd}) before it starts ({from:yyyy-MM-dd}).");
        if (to.DayNumber - from.DayNumber + 1 > MaxPeriodDays)
            throw new ArgumentException($"A period is at most {MaxPeriodDays} days.");

        var last = to > Today ? Today : to;
        var dates = new List<DateOnly>();
        for (var d = from; d <= last; d = d.AddDays(1))
            if (_calendar.IsTradingDay(d)) dates.Add(d);

        var raws = await ReadWithLookbackAsync(dates, ct);
        var days = dates.Select(d => Judge(d, raws)).ToList();
        var published = days.Where(d => d.Published).ToList();
        return new InvestorFlowPeriod(
            from, to,
            published,
            days.Where(d => !d.Published && d.Quarantine is null).Select(d => d.Date).ToList(),
            SumSectors(published),
            SumInvestors(published),
            days.Where(d => d.Quarantine is not null).Select(d => d.Quarantine!).ToList());
    }

    // ── a day served twice ──────────────────────────────────────────────────

    /// <summary>The trading days a day is compared with: up to <see cref="InvestorFlowIntegrity.LookbackTradingDays"/>, newest first.</summary>
    internal IReadOnlyList<DateOnly> EarlierTradingDays(DateOnly day)
    {
        var list = new List<DateOnly>();
        for (var d = day.AddDays(-1);
             list.Count < InvestorFlowIntegrity.LookbackTradingDays && d.DayNumber >= day.DayNumber - InvestorFlowIntegrity.LookbackCalendarDays;
             d = d.AddDays(-1))
            if (_calendar.IsTradingDay(d)) list.Add(d);
        return list;
    }

    /// <summary>
    /// The raw answers for <paramref name="days"/> (a failure there throws, as before) and for the earlier days they are
    /// compared with (a failure there leaves that day out: it weakens one comparison, it does not withhold figures).
    /// </summary>
    private async Task<Dictionary<DateOnly, RawDay?>> ReadWithLookbackAsync(IReadOnlyList<DateOnly> days, CancellationToken ct)
    {
        var wanted = days.ToHashSet();
        var lookback = days.SelectMany(EarlierTradingDays).Where(d => !wanted.Contains(d)).Distinct().ToList();

        var main = days.Select(async d => (d, raw: (RawDay?)await CachedRawAsync(d, ct))).ToList();
        var extra = lookback.Select(async d =>
        {
            try { return (d, raw: (RawDay?)await CachedRawAsync(d, ct)); }
            catch (InvestorFlowUnavailableException) { return (d, raw: (RawDay?)null); }
        }).ToList();

        var all = await Task.WhenAll(main.Concat(extra));
        return all.ToDictionary(x => x.d, x => x.raw);
    }

    /// <summary>One day as served: its rows, or nothing, or withheld when it repeats one of the days before it.</summary>
    private InvestorFlowDay Judge(DateOnly day, IReadOnlyDictionary<DateOnly, RawDay?> raws)
    {
        if (raws[day] is not { } raw || !raw.HasRows) return Empty(day);
        var earlier = EarlierTradingDays(day)
            .Select(d => raws.TryGetValue(d, out var r) ? r : null)
            .Where(r => r is { HasRows: true })
            .Select(r => (r!.Date, r.Tables));
        var quarantine = InvestorFlowIntegrity.Check(day, raw.Tables, earlier);
        if (quarantine is null) return new InvestorFlowDay(day, raw.Sectors, raw.Investors);

        // Once per cached answer: every read re-judges the day, and the log should not repeat itself on each one.
        if (_days.TryGetValue(day, out var entry) && Interlocked.Exchange(ref entry.Warned, 1) == 0)
            _logger.LogWarning("[InvestorFlows] {Day:yyyy-MM-dd} withheld: the source served {RepeatOf:yyyy-MM-dd}'s figures for it ({Evidence}).",
                day, quarantine.RepeatOf, string.Join("; ", quarantine.Evidence));
        return new InvestorFlowDay(day, [], [], quarantine);
    }

    // ── sums ────────────────────────────────────────────────────────────────

    internal static IReadOnlyList<SectorInvestorFlow> SumSectors(IEnumerable<InvestorFlowDay> days) =>
        days.SelectMany(d => d.Sectors)
            .GroupBy(r => (r.Sector, r.InvestorType))
            .Select(g => new SectorInvestorFlow(
                g.Key.Sector, g.Key.InvestorType,
                g.Sum(r => r.BuyVolumeMillions), g.Sum(r => r.BuyUsdMillions),
                g.Sum(r => r.SellVolumeMillions), g.Sum(r => r.SellUsdMillions),
                g.Sum(r => r.NetUsdMillions)))
            .ToList();

    internal static IReadOnlyList<InvestorTypeFlow> SumInvestors(IEnumerable<InvestorFlowDay> days) =>
        days.SelectMany(d => d.Investors)
            .GroupBy(r => (r.Side, r.InvestorType, r.Market))
            .Select(g => new InvestorTypeFlow(
                g.Key.Side, g.Key.InvestorType, g.Key.Market,
                g.Sum(r => r.BuyShares), g.Sum(r => r.BuyPkr),
                g.Sum(r => r.SellShares), g.Sum(r => r.SellPkr),
                g.Sum(r => r.NetPkr)))
            .ToList();

    // ── cache ───────────────────────────────────────────────────────────────

    /// <summary>One day exactly as the source answered it: parsed rows and each table's fingerprint, not yet judged.</summary>
    internal sealed record RawDay(
        DateOnly Date,
        IReadOnlyList<SectorInvestorFlow> Sectors,
        IReadOnlyList<InvestorTypeFlow> Investors,
        IReadOnlyList<TableFingerprint> Tables)
    {
        public bool HasRows => Sectors.Count > 0 || Investors.Count > 0;
    }

    private sealed class DayEntry(DateTime createdUtc)
    {
        public DateTime CreatedUtc { get; } = createdUtc;
        /// <summary>Unset (max) while the request is in flight, so concurrent callers share it.</summary>
        public DateTime ExpiresUtc = DateTime.MaxValue;
        public Lazy<Task<RawDay>> Fetch = null!;
        /// <summary>1 once this answer's quarantine has been logged.</summary>
        public int Warned;
    }

    private async Task<RawDay> CachedRawAsync(DateOnly day, CancellationToken ct)
    {
        var now = _clock.GetUtcNow().UtcDateTime;
        var created = false;
        var entry = _days.AddOrUpdate(day,
            _ => { created = true; return NewEntry(day, now); },
            (_, old) =>
            {
                if (old.ExpiresUtc > now) return old;
                created = true;
                return NewEntry(day, now);
            });
        if (created) Trim(now);

        // A remembered failure rethrows the same InvestorFlowUnavailableException, logged once by its owner.
        return await entry.Fetch.Value.WaitAsync(ct);
    }

    private DayEntry NewEntry(DateOnly day, DateTime now)
    {
        var entry = new DayEntry(now);
        entry.Fetch = new Lazy<Task<RawDay>>(() => FetchAndStampAsync(entry, day));
        return entry;
    }

    private async Task<RawDay> FetchAndStampAsync(DayEntry entry, DateOnly day)
    {
        try
        {
            // Not the caller's token: other callers share this request, and one leaving must not cancel theirs.
            var result = await FetchDayAsync(day, CancellationToken.None);
            var ttl = day.DayNumber >= Today.DayNumber - RecentDays ? RecentDayTtl : SettledDayTtl;
            entry.ExpiresUtc = _clock.GetUtcNow().UtcDateTime + ttl;
            return result;
        }
        catch (Exception ex)
        {
            entry.ExpiresUtc = _clock.GetUtcNow().UtcDateTime + FailureTtl;
            _logger.LogWarning("[InvestorFlows] {Day:yyyy-MM-dd} could not be read from {Base}: {Error}",
                day, _options.Value.InvestorFlowsBaseUrl, ex.Message);
            throw new InvestorFlowUnavailableException(day, entry.ExpiresUtc, ex);
        }
    }

    private void Trim(DateTime now)
    {
        foreach (var (key, value) in _days)
            if (value.ExpiresUtc <= now) _days.TryRemove(new KeyValuePair<DateOnly, DayEntry>(key, value));
        var excess = _days.Count - MaxCachedDays;
        if (excess <= 0) return;
        foreach (var (key, value) in _days.OrderBy(e => e.Value.CreatedUtc).Take(excess).ToList())
            _days.TryRemove(new KeyValuePair<DateOnly, DayEntry>(key, value));
    }

    // ── fetch and parse ─────────────────────────────────────────────────────

    private async Task<RawDay> FetchDayAsync(DateOnly day, CancellationToken ct)
    {
        var sectorTask = PostAsync(SectorMethod, day, ct);
        var foreignTask = PostAsync(ForeignMethod, day, ct);
        var localTask = PostAsync(LocalMethod, day, ct);
        await Task.WhenAll(sectorTask, foreignTask, localTask);
        return ParseDay(day, sectorTask.Result, foreignTask.Result, localTask.Result);
    }

    /// <summary>The three answers for one day, parsed and fingerprinted. Throws on a changed site, as each parser does.</summary>
    internal static RawDay ParseDay(DateOnly day, string sectorJson, string foreignJson, string localJson)
    {
        var sector = Rows(sectorJson);
        var foreign = Rows(foreignJson);
        var local = Rows(localJson);
        var investors = ParseInvestorRows(foreign, InvestorSide.Foreign)
            .Concat(ParseInvestorRows(local, InvestorSide.Local))
            .ToList();
        return new RawDay(day, ParseSectorRows(sector), investors,
        [
            InvestorFlowIntegrity.Fingerprint(SectorMethod, sector, "FLTypeNew", "FLNetValueUSD"),
            InvestorFlowIntegrity.Fingerprint(ForeignMethod, foreign, "FLType", "NetValue"),
            InvestorFlowIntegrity.Fingerprint(LocalMethod, local, "FLType", "NetValue")
        ]);
    }

    private async Task<string> PostAsync(string method, DateOnly day, CancellationToken ct)
    {
        var date = day.ToString("MM/dd/yyyy", CultureInfo.InvariantCulture);
        var url = $"{_options.Value.InvestorFlowsBaseUrl.TrimEnd('/')}/FIPILIPI.aspx/{method}";
        var body = JsonSerializer.Serialize(new Dictionary<string, string> { ["date1"] = date, ["date2"] = date });

        await _upstream.WaitAsync(ct);
        try
        {
            using var content = new StringContent(body, Encoding.UTF8, "application/json");
            using var response = await _http.PostAsync(url, content, ct);
            response.EnsureSuccessStatusCode();
            return await response.Content.ReadAsStringAsync(ct);
        }
        finally
        {
            _upstream.Release();
        }
    }

    /// <summary>Rows of an ASP.NET page method's answer, <c>{"d":[…]}</c>. Anything else is a changed site.</summary>
    private static List<JsonElement> Rows(string json)
    {
        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.ValueKind != JsonValueKind.Object
            || !doc.RootElement.TryGetProperty("d", out var d)
            || d.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException("The answer is not the expected {\"d\":[...]} list.");
        return d.EnumerateArray().Select(e => e.Clone()).ToList();
    }

    internal static IReadOnlyList<SectorInvestorFlow> ParseSectorRows(string json) => ParseSectorRows(Rows(json));

    internal static IReadOnlyList<InvestorTypeFlow> ParseInvestorRows(string json, InvestorSide side) => ParseInvestorRows(Rows(json), side);

    private static IReadOnlyList<SectorInvestorFlow> ParseSectorRows(IReadOnlyList<JsonElement> rows) =>
        rows.Select(r => new SectorInvestorFlow(
                SectorName(Text(r, "FLSectorName")),
                Text(r, "FLTypeNew"),
                Number(r, "FLBuyVolume"),
                Number(r, "FLBuyValue"),
                Math.Abs(Number(r, "FLSellVolume")),
                Math.Abs(Number(r, "FLSellValue")),
                Number(r, "FLNetValueUSD")))
            .ToList();

    private static IReadOnlyList<InvestorTypeFlow> ParseInvestorRows(IReadOnlyList<JsonElement> rows, InvestorSide side) =>
        rows.Select(r => new InvestorTypeFlow(
                side,
                Text(r, "FLType"),
                Text(r, "FLMarket"),
                (long)Math.Round(Number(r, "FLBuyVolume")),
                Number(r, "FLBuyValue"),
                (long)Math.Round(Math.Abs(Number(r, "FLSellVolume"))),
                Math.Abs(Number(r, "FLSellValue")),
                Number(r, "NetValue")))
            .ToList();

    /// <summary>"Cement (mn$)" → "Cement": the unit belongs on the column, not in every sector's name.</summary>
    internal static string SectorName(string raw)
    {
        var name = raw.Trim();
        const string unit = "(mn$)";
        if (name.EndsWith(unit, StringComparison.OrdinalIgnoreCase))
            name = name[..^unit.Length].TrimEnd();
        return name;
    }

    private static string Text(JsonElement row, string name) =>
        row.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(v.GetString())
            ? v.GetString()!.Trim()
            : throw new InvalidDataException($"A row has no '{name}'.");

    private static decimal Number(JsonElement row, string name)
    {
        if (row.TryGetProperty(name, out var v))
        {
            if (v.ValueKind == JsonValueKind.Number && v.TryGetDecimal(out var n)) return n;
            if (v.ValueKind == JsonValueKind.Number) return (decimal)v.GetDouble();
            if (v.ValueKind == JsonValueKind.String
                && decimal.TryParse(v.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var s)) return s;
        }
        throw new InvalidDataException($"A row has no number '{name}'.");
    }

    private static InvestorFlowDay Empty(DateOnly day) => new(day, [], []);

    private void EnsureEnabled()
    {
        if (!Enabled) throw new InvalidOperationException("Investor flows are switched off (InvestorFlowsEnabled).");
    }
}

/// <summary>
/// A day's investor flows could not be read (the site refused, timed out, or answered in a shape this client does
/// not know). It is asked again after <see cref="RetryAfterUtc"/>. Carries the original failure.
/// </summary>
public sealed class InvestorFlowUnavailableException(DateOnly day, DateTime retryAfterUtc, Exception inner)
    : Exception($"Investor flows for {day:yyyy-MM-dd} could not be read; asked again after {retryAfterUtc:HH:mm} UTC. ({inner.Message})", inner)
{
    public DateOnly Day { get; } = day;
    public DateTime RetryAfterUtc { get; } = retryAfterUtc;
}
