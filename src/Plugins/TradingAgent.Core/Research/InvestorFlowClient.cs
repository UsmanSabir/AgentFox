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
/// One day's flows. <see cref="State"/> says what the day is (<see cref="InvestorFlowDayState"/>; null for a day that is not
/// a trading day, a future day, or one before the source's history): figures only when <see cref="InvestorFlowDayState.Valid"/>.
/// A quarantined day carries its <see cref="Quarantine"/>; an absent day (the source published nothing for a day PSX traded)
/// and a pending one carry no rows. None of them is zero flow, and none is ever made up. The one exception is a SECOND source:
/// a quarantined or absent day the broker's research service had its own figures for is served from those, as valid, with
/// <see cref="FilledFrom"/> naming them (docs/investor-flows.md, "Filling a gap from the research service").
/// </summary>
public sealed record InvestorFlowDay(
    DateOnly Date,
    IReadOnlyList<SectorInvestorFlow> Sectors,
    IReadOnlyList<InvestorTypeFlow> Investors,
    InvestorFlowQuarantine? Quarantine = null,
    InvestorFlowDayState? State = null,
    string? FilledFrom = null)
{
    public bool Published => Quarantine is null && (Sectors.Count > 0 || Investors.Count > 0);
}

/// <summary>
/// A period's flows: each published day, and the same rows summed over the period. <see cref="NotPublished"/> lists the
/// trading days in the range with nothing yet (today before the release, or a day PSX's own data could not confirm).
/// <see cref="Quarantined"/> lists the days withheld because the source repeated an earlier day's figures, and
/// <see cref="Absent"/> the days PSX traded and the source published nothing for. Neither of those is in another list or in
/// any total. A day both sources left empty is a holiday and is in no list at all.
/// </summary>
public sealed record InvestorFlowPeriod(
    DateOnly From,
    DateOnly To,
    IReadOnlyList<InvestorFlowDay> Days,
    IReadOnlyList<DateOnly> NotPublished,
    IReadOnlyList<SectorInvestorFlow> SectorTotals,
    IReadOnlyList<InvestorTypeFlow> InvestorTotals,
    IReadOnlyList<InvestorFlowQuarantine> Quarantined,
    IReadOnlyList<DateOnly> Absent);

/// <summary>
/// The most recent published day (null when none in the lookback), and the withheld and absent days passed over on the way.
/// </summary>
public sealed record InvestorFlowLatest(InvestorFlowDay? Day, IReadOnlyList<InvestorFlowQuarantine> Quarantined, IReadOnlyList<DateOnly> Absent);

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
/// Days the calendar says were not traded, future days and days before <see cref="EarliestDay"/> are answered empty
/// without asking. At most <see cref="UpstreamConcurrency"/> requests are in flight per agent.
/// </para>
///
/// <para>
/// <b>Storage.</b> Every day read is kept in <see cref="IInvestorFlowStore"/> (the trading database): its three tables as
/// served, their fingerprints, when they were fetched and its verdict. A day is <b>settled</b> once the copy stored was
/// fetched <see cref="TradingAgentOptions.InvestorFlowsSettledAfterDays"/> days or more after the day: it is then immutable
/// and never fetched again. An unsettled day asked for directly is fetched again after <see cref="RecentDayTtl"/> (within
/// <see cref="RecentDays"/> of today) or <see cref="OlderDayTtl"/>, and once more as soon as it can be settled. A failure is
/// remembered <see cref="FailureTtl"/>, so a refusing site is asked once in that window, and a stored copy is served rather
/// than failing when a fresh one cannot be had.
/// </para>
///
/// <para>
/// <b>A day served twice.</b> The source has answered a trading day with an earlier day's figures (3 Dec 2026 came back
/// as 1 Dec). Every day is therefore compared with the <see cref="InvestorFlowIntegrity.LookbackTradingDays"/> trading
/// days before it, read from the store, and fetched only when one is not stored (or once more when it can be settled, so the
/// verdict can become final). A repeat is withheld as a
/// <see cref="InvestorFlowQuarantine"/>: no rows, in no sum, reported as a gap. An earlier day that cannot be read is
/// left out of the comparison rather than failing the day, and the verdict stays open until it can be.
/// </para>
///
/// <para>
/// <b>An empty day.</b> When the source publishes nothing for a past trading day, PSX's own market data for that date says
/// which it was: rows there make it <see cref="InvestorFlowDayState.Absent"/> (PSX traded; 1 Sep 2016 is one), none (asked
/// twice, since the portal has answered empty under load) make it <see cref="InvestorFlowDayState.Closed"/>, a holiday the
/// calendar did not know. An unreadable PSX leaves it <see cref="InvestorFlowDayState.Pending"/>. Today is pending until
/// its evening release.
/// </para>
/// </summary>
public sealed class InvestorFlowClient
{
    /// <summary>Shown beside every figure: whose numbers these are and who served them.</summary>
    public const string SourceName = "NCCPL FIPI/LIPI, as republished by SCS Trade (scstrade.com)";

    /// <summary>The first date the source answers with figures (measured 2026-12-15; every date probed before it is empty).</summary>
    public static readonly DateOnly EarliestDay = new(2016, 7, 18);

    internal const int MaxPeriodDays = 31;
    internal const int RecentDays = 3;
    internal const int UpstreamConcurrency = 2;
    internal const int LatestLookbackDays = 10;
    /// <summary>A bound on remembered failures, so a long outage during a backfill cannot grow the set without limit.</summary>
    internal const int MaxRememberedFailures = 400;
    internal static readonly TimeSpan RecentDayTtl = TimeSpan.FromMinutes(30);
    internal static readonly TimeSpan OlderDayTtl = TimeSpan.FromHours(12);
    internal static readonly TimeSpan FailureTtl = TimeSpan.FromMinutes(5);
    /// <summary>After asking the fill source for a day and getting nothing usable, how long before it is asked again.</summary>
    internal static readonly TimeSpan FillRetry = TimeSpan.FromHours(6);

    internal const string SectorMethod = "loadfipisector";
    internal const string ForeignMethod = "loadfipi";
    internal const string LocalMethod = "loadlipi";

    private readonly IOptions<TradingAgentOptions> _options;
    private readonly IMarketCalendar _calendar;
    private readonly ILogger<InvestorFlowClient> _logger;
    private readonly HttpClient _http;
    private readonly TimeProvider _clock;
    private readonly IInvestorFlowStore _store;
    private readonly Func<DateOnly, CancellationToken, Task<bool?>> _psxTraded;
    private readonly SemaphoreSlim _upstream = new(UpstreamConcurrency);
    private readonly ConcurrentDictionary<DateOnly, Lazy<Task<StoredFlowDay>>> _inFlight = new();
    private readonly ConcurrentDictionary<DateOnly, DateTime> _failedUntil = new();
    private readonly IInvestorFlowFillSource? _fill;
    // Days the fill source was asked for and gave nothing usable, until when not to ask again. Memory only, bounded like
    // _failedUntil; a restart forgets it and asks once more.
    private readonly ConcurrentDictionary<DateOnly, DateTime> _fillTriedUntil = new();

    public InvestorFlowClient(
        IOptions<TradingAgentOptions> options,
        IMarketCalendar calendar,
        ILogger<InvestorFlowClient> logger,
        IInvestorFlowStore store,
        PsxDataClient psx,
        IInvestorFlowFillSource? fill = null)
        : this(options, calendar, logger, HttpResilienceFactory.Create(TimeSpan.FromSeconds(25)), TimeProvider.System,
            store, (day, ct) => PsxTradedAsync(psx, day, ct), fill)
    {
    }

    internal InvestorFlowClient(
        IOptions<TradingAgentOptions> options,
        IMarketCalendar calendar,
        ILogger<InvestorFlowClient> logger,
        HttpClient http,
        TimeProvider clock,
        IInvestorFlowStore? store = null,
        Func<DateOnly, CancellationToken, Task<bool?>>? psxTraded = null,
        IInvestorFlowFillSource? fill = null)
    {
        _fill = fill;
        _options = options;
        _calendar = calendar;
        _logger = logger;
        _http = http;
        _clock = clock;
        _store = store ?? new InMemoryInvestorFlowStore();
        _psxTraded = psxTraded ?? ((_, _) => Task.FromResult<bool?>(null));
        // Same honest identity as the PSX portal client; some front ends refuse a request with no UA.
        if (_http.DefaultRequestHeaders.UserAgent.Count == 0)
            _http.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (compatible; AgentFox-TradingResearch/1.0)");
    }

    public bool Enabled => _options.Value.InvestorFlowsEnabled;

    /// <summary>The exchange's calendar date now.</summary>
    public DateOnly Today => PsxTime.Today(_clock.GetUtcNow().UtcDateTime);

    /// <summary>Days a stored copy must have been fetched after its date to be settled (immutable).</summary>
    public int SettledAfterDays => Math.Max(1, _options.Value.InvestorFlowsSettledAfterDays);

    /// <summary>Whether the calendar counts <paramref name="day"/> and the source can have figures for it.</summary>
    public bool IsSourceTradingDay(DateOnly day) => day >= EarliestDay && day <= Today && _calendar.IsTradingDay(day);

    /// <summary>
    /// One day's flows. Empty for a day not traded, a future day or one before <see cref="EarliestDay"/>; otherwise judged:
    /// valid, withheld (<see cref="InvestorFlowDay.Quarantine"/>), absent or pending, as <see cref="InvestorFlowDay.State"/> says.
    /// </summary>
    public async Task<InvestorFlowDay> GetDayAsync(DateOnly day, CancellationToken ct = default)
    {
        EnsureEnabled();
        if (!IsSourceTradingDay(day)) return Empty(day);
        var read = await ReadAsync([day], ct);
        return read.Days[day];
    }

    /// <summary>
    /// The most recent published day, looking back at most <see cref="LatestLookbackDays"/> calendar days from
    /// today (null when none of them has anything), and any withheld or absent day passed over on the way.
    /// </summary>
    public async Task<InvestorFlowLatest> GetLatestAsync(CancellationToken ct = default)
    {
        EnsureEnabled();
        var today = Today;
        var skipped = new List<InvestorFlowQuarantine>();
        var absent = new List<DateOnly>();
        for (var back = 0; back < LatestLookbackDays; back++)
        {
            var day = await GetDayAsync(today.AddDays(-back), ct);
            if (day.Published) return new InvestorFlowLatest(day, skipped, absent);
            if (day.Quarantine is { } q) skipped.Add(q);
            if (day.State == InvestorFlowDayState.Absent) absent.Add(day.Date);
        }
        return new InvestorFlowLatest(null, skipped, absent);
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

        var dates = new List<DateOnly>();
        for (var d = from; d <= to; d = d.AddDays(1))
            if (IsSourceTradingDay(d)) dates.Add(d);

        var read = await ReadAsync(dates, ct);
        var days = dates.Select(d => read.Days[d]).ToList();
        var published = days.Where(d => d.Published).ToList();
        return new InvestorFlowPeriod(
            from, to,
            published,
            days.Where(d => d.State == InvestorFlowDayState.Pending).Select(d => d.Date).ToList(),
            SumSectors(published),
            SumInvestors(published),
            days.Where(d => d.Quarantine is not null).Select(d => d.Quarantine!).ToList(),
            days.Where(d => d.State == InvestorFlowDayState.Absent).Select(d => d.Date).ToList());
    }

    /// <summary>
    /// One step of the backfill (<see cref="InvestorFlowBackfillRunner"/>): reads and judges <paramref name="day"/> exactly as a
    /// reader would, fetching only what the store does not hold settled. Says what it is now and whether anything was fetched.
    /// </summary>
    public async Task<(InvestorFlowDayState? State, int Fetched)> BackfillDayAsync(DateOnly day, CancellationToken ct = default)
    {
        EnsureEnabled();
        if (!IsSourceTradingDay(day)) return (null, 0);
        var read = await ReadAsync([day], ct);
        return (read.Days[day].State, read.Fetched);
    }

    /// <summary>How much of the range the store holds, and what (<see cref="InvestorFlowCoverage"/>). Reads only the store.</summary>
    public async Task<InvestorFlowCoverage> GetCoverageAsync(DateOnly from, DateOnly to, CancellationToken ct = default)
    {
        var last = to > Today ? Today : to;
        var first = from < EarliestDay ? EarliestDay : from;
        var days = new List<DateOnly>();
        for (var d = first; d <= last; d = d.AddDays(1))
            if (_calendar.IsTradingDay(d)) days.Add(d);
        var verdicts = days.Count == 0
            ? new Dictionary<DateOnly, InvestorFlowVerdict>()
            : await _store.GetInvestorFlowVerdictsAsync(first, last, ct);
        return InvestorFlowCoverage.Count(first, last, days, verdicts);
    }

    // ── reading through the store ───────────────────────────────────────────

    private sealed record ReadResult(IReadOnlyDictionary<DateOnly, InvestorFlowDay> Days, int Fetched);

    /// <summary>The trading days a day is compared with: up to <see cref="InvestorFlowIntegrity.LookbackTradingDays"/>, newest first.</summary>
    internal IReadOnlyList<DateOnly> EarlierTradingDays(DateOnly day)
    {
        var list = new List<DateOnly>();
        for (var d = day.AddDays(-1);
             list.Count < InvestorFlowIntegrity.LookbackTradingDays
             && d.DayNumber >= day.DayNumber - InvestorFlowIntegrity.LookbackCalendarDays
             && d >= EarliestDay;
             d = d.AddDays(-1))
            if (_calendar.IsTradingDay(d)) list.Add(d);
        return list;
    }

    /// <summary>
    /// Reads <paramref name="days"/> and the earlier days they are compared with: from the store, fetching a day asked for when
    /// it is missing or due again (a failure there throws unless a stored copy can be served), and an earlier day only when it
    /// is missing or can now be settled (a failure there leaves it as it was). Then judges each day asked for and records its
    /// verdict.
    /// </summary>
    private async Task<ReadResult> ReadAsync(IReadOnlyList<DateOnly> days, CancellationToken ct)
    {
        if (days.Count == 0) return new ReadResult(new Dictionary<DateOnly, InvestorFlowDay>(), 0);
        var wanted = days.ToHashSet();
        var lookback = days.SelectMany(EarlierTradingDays).Where(d => !wanted.Contains(d)).Distinct().ToList();
        var span = days.Concat(lookback).ToList();
        var stored = new Dictionary<DateOnly, StoredFlowDay>(await _store.GetInvestorFlowDaysAsync(span.Min(), span.Max(), ct));
        var now = _clock.GetUtcNow().UtcDateTime;

        var main = days.Where(d => IsDue(d, stored.GetValueOrDefault(d), now)).Select(async d =>
        {
            try { return (d, day: (StoredFlowDay?)await FetchAsync(d, ct)); }
            catch (InvestorFlowUnavailableException) when (stored.ContainsKey(d)) { return (d, day: (StoredFlowDay?)null); }
        }).ToList();
        // An earlier day is fetched only when it is missing, or stored unsettled and now settleable: the comparison does not need
        // a fresh copy, but a verdict can only become final against settled ones.
        var extra = lookback.Where(d => stored.GetValueOrDefault(d) is not { } e
                                        || (!e.Settled && InvestorFlowSettlement.IsSettled(d, now, SettledAfterDays))).Select(async d =>
        {
            try { return (d, day: (StoredFlowDay?)await FetchAsync(d, ct)); }
            catch (InvestorFlowUnavailableException) { return (d, day: (StoredFlowDay?)null); }
        }).ToList();

        var fetched = 0;
        // A lookback day that was stored and could not be refreshed keeps its stored copy (day is null and nothing is replaced).
        foreach (var (d, day) in await Task.WhenAll(main.Concat(extra)))
        {
            if (day is null) continue;
            stored[d] = day;
            fetched++;
        }

        var judged = new Dictionary<DateOnly, InvestorFlowDay>();
        foreach (var d in days.OrderBy(d => d))
            judged[d] = await JudgeAsync(d, stored, ct);
        return new ReadResult(judged, fetched);
    }

    /// <summary>Whether a day asked for must be fetched now: never stored, or unsettled and either stale or now settleable.</summary>
    private bool IsDue(DateOnly day, StoredFlowDay? stored, DateTime now)
    {
        if (stored is null) return true;
        if (stored.Settled) return false;
        if (InvestorFlowSettlement.IsSettled(day, now, SettledAfterDays)) return true;
        var ttl = day.DayNumber >= Today.DayNumber - RecentDays ? RecentDayTtl : OlderDayTtl;
        return now - stored.FetchedUtc >= ttl;
    }

    /// <summary>
    /// What a stored day is, from its tables and the earlier days': a final verdict as recorded, otherwise judged now and
    /// recorded when it changed.
    /// </summary>
    private async Task<InvestorFlowDay> JudgeAsync(DateOnly day, IReadOnlyDictionary<DateOnly, StoredFlowDay> stored, CancellationToken ct)
    {
        var s = stored[day];
        if (s.Verdict is { Final: true } final) return ToDay(await WithFillAsync(s, final, stored, ct), final);

        InvestorFlowVerdict verdict;
        var now = _clock.GetUtcNow().UtcDateTime;
        if (!s.HasRows)
        {
            // Today's figures come out this evening: an empty answer today says nothing yet about whether it will have any.
            var psx = day >= Today ? null : s.PsxTraded ?? await _psxTraded(day, ct);
            var state = psx switch
            {
                true => InvestorFlowDayState.Absent,
                false => InvestorFlowDayState.Closed,
                null => InvestorFlowDayState.Pending
            };
            verdict = new InvestorFlowVerdict(state, null, [], [], psx, now, s.Settled && psx is not null);
        }
        else
        {
            var earlierDays = EarlierTradingDays(day);
            var earlier = earlierDays
                .Select(d => stored.GetValueOrDefault(d))
                .Where(e => e is { HasRows: true })
                .Select(e => (e!.Date, (IReadOnlyList<TableFingerprint>)Fingerprints(e)));
            var quarantine = InvestorFlowIntegrity.Check(day, Fingerprints(s), earlier);
            // Final only when nothing the comparison rested on can still change or was missing.
            var complete = s.Settled && earlierDays.All(d => stored.TryGetValue(d, out var e) && e.Settled);
            verdict = quarantine is null
                ? new InvestorFlowVerdict(InvestorFlowDayState.Valid, null, [], [], null, now, complete)
                : new InvestorFlowVerdict(InvestorFlowDayState.Quarantined, quarantine.RepeatOf, quarantine.Evidence,
                    quarantine.Checks ?? [], null, now, complete);
        }

        if (!SameVerdict(s.Verdict, verdict))
        {
            await _store.SaveInvestorFlowVerdictAsync(day, verdict, ct);
            // Logged on the change, not on every read that re-judges an open verdict.
            if (verdict.State == InvestorFlowDayState.Quarantined && s.Verdict?.State != InvestorFlowDayState.Quarantined)
                _logger.LogWarning("[InvestorFlows] {Day:yyyy-MM-dd} withheld: the source served {RepeatOf:yyyy-MM-dd}'s figures for it ({Evidence}).",
                    day, verdict.RepeatOf, string.Join("; ", verdict.Evidence));
        }
        return ToDay(await WithFillAsync(s, verdict, stored, ct), verdict);
    }

    /// <summary>
    /// A gap day (withheld as a repeat, or empty though PSX traded) with its fill: the one stored, or one asked of the fill source
    /// now and kept, provided it is not itself a repeat of an earlier day. Anything else leaves the day as it was. A past day only,
    /// and a source that gave nothing usable is not asked again for <see cref="FillRetry"/>.
    /// </summary>
    private async Task<StoredFlowDay> WithFillAsync(StoredFlowDay s, InvestorFlowVerdict verdict,
        IReadOnlyDictionary<DateOnly, StoredFlowDay> stored, CancellationToken ct)
    {
        if (_fill is null || s.Fill is not null || s.Date >= Today) return s;
        if (verdict.State is not (InvestorFlowDayState.Quarantined or InvestorFlowDayState.Absent)) return s;
        var now = _clock.GetUtcNow().UtcDateTime;
        if (_fillTriedUntil.TryGetValue(s.Date, out var until) && until > now) return s;
        RememberFillTried(s.Date, now + FillRetry, now);

        string? raw;
        try { raw = await _fill.GetRawDayAsync(s.Date, ct); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "[InvestorFlows] {Day:yyyy-MM-dd} could not be filled from {Source}.", s.Date, _fill.Name);
            return s;
        }
        if (raw is null) return s;

        IReadOnlyList<InvestorTypeFlow> investors;
        try { (_, investors) = InvestorFlowFill.Parse(raw); }
        catch (Exception ex) when (ex is InvalidDataException or JsonException)
        {
            _logger.LogWarning("[InvestorFlows] {Day:yyyy-MM-dd}: {Source} answered in a shape this client does not read ({Error}).",
                s.Date, _fill.Name, ex.Message);
            return s;
        }
        if (investors.Count == 0) return s;

        // The fill gets the check every day gets: a second source repeating the same earlier day fills nothing.
        var earlier = EarlierTradingDays(s.Date).Select(d => stored.GetValueOrDefault(d)).Where(e => e is { HasRows: true })
            .Select(e => (e!.Date, NetPkrByType(e)));
        if (s.HasRows) earlier = earlier.Append((s.Date, NetPkrByType(s)));
        if (InvestorFlowFill.RepeatsEarlier(investors, earlier.ToList()) is { } repeat)
        {
            _logger.LogWarning("[InvestorFlows] {Day:yyyy-MM-dd} not filled: {Source} served {RepeatOf:yyyy-MM-dd}'s figures for it too.",
                s.Date, _fill.Name, repeat);
            return s;
        }

        var fill = new StoredFlowFill(s.Date, _fill.Name, now, raw);
        await _store.SaveInvestorFlowFillAsync(fill, ct);
        _fillTriedUntil.TryRemove(s.Date, out _);
        _logger.LogInformation("[InvestorFlows] {Day:yyyy-MM-dd} ({State}) filled from {Source}.", s.Date, verdict.State, _fill.Name);
        return s with { Fill = fill };
    }

    private void RememberFillTried(DateOnly day, DateTime until, DateTime now)
    {
        _fillTriedUntil[day] = until;
        if (_fillTriedUntil.Count <= MaxRememberedFailures) return;
        foreach (var (d, u) in _fillTriedUntil)
            if (u <= now) _fillTriedUntil.TryRemove(new KeyValuePair<DateOnly, DateTime>(d, u));
        foreach (var (d, u) in _fillTriedUntil.OrderBy(e => e.Value).Take(Math.Max(0, _fillTriedUntil.Count - MaxRememberedFailures)).ToList())
            _fillTriedUntil.TryRemove(new KeyValuePair<DateOnly, DateTime>(d, u));
    }

    /// <summary>A stored day's rupee net per investor type, from its two market tables' fingerprints (all markets).</summary>
    private static IReadOnlyDictionary<string, decimal> NetPkrByType(StoredFlowDay day)
    {
        var net = new Dictionary<string, decimal>(StringComparer.Ordinal);
        foreach (var t in day.Tables.Where(t => t.Endpoint is ForeignMethod or LocalMethod))
            foreach (var (type, v) in t.NetByType) net[type] = net.GetValueOrDefault(type) + v;
        return net;
    }

    private static bool SameVerdict(InvestorFlowVerdict? a, InvestorFlowVerdict b) =>
        a is not null && a.State == b.State && a.RepeatOf == b.RepeatOf && a.Final == b.Final && a.PsxTraded == b.PsxTraded
        && a.Checks.SequenceEqual(b.Checks);

    /// <summary>A judged day as readers see it: rows only when valid, and never a filled-in zero.</summary>
    private static InvestorFlowDay ToDay(StoredFlowDay s, InvestorFlowVerdict v)
    {
        // A gap day with a fill kept beside it is served from the fill, valid and named. A fill that no longer reads stays a gap.
        if (v.State is InvestorFlowDayState.Quarantined or InvestorFlowDayState.Absent && s.Fill is { } fill)
        {
            try
            {
                var (filledSectors, filledInvestors) = InvestorFlowFill.Parse(fill.RawJson);
                if (filledInvestors.Count > 0)
                    return new InvestorFlowDay(s.Date, filledSectors, filledInvestors, null, InvestorFlowDayState.Valid, fill.Source);
            }
            catch (Exception ex) when (ex is InvalidDataException or JsonException) { }
        }
        if (v.State != InvestorFlowDayState.Valid)
        {
            var q = v.State == InvestorFlowDayState.Quarantined
                ? new InvestorFlowQuarantine(s.Date, v.RepeatOf ?? s.Date, v.Evidence, v.Checks)
                : null;
            return new InvestorFlowDay(s.Date, [], [], q, v.State);
        }
        var tables = s.Tables.ToDictionary(t => t.Endpoint);
        var sectors = tables.TryGetValue(SectorMethod, out var sec) ? ParseSectorRows(ListOf(sec.RowsJson)) : [];
        var investors = (tables.TryGetValue(ForeignMethod, out var f) ? ParseInvestorRows(ListOf(f.RowsJson), InvestorSide.Foreign) : [])
            .Concat(tables.TryGetValue(LocalMethod, out var l) ? ParseInvestorRows(ListOf(l.RowsJson), InvestorSide.Local) : [])
            .ToList();
        return new InvestorFlowDay(s.Date, sectors, investors, null, v.State);
    }

    private static List<TableFingerprint> Fingerprints(StoredFlowDay day) =>
        day.Tables.Select(t => new TableFingerprint(t.Endpoint, t.Rows, t.ContentHash, t.NetByType)).ToList();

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

    // ── fetching ────────────────────────────────────────────────────────────

    /// <summary>
    /// Fetches one day and stores it. Concurrent callers share one request; a failure is remembered <see cref="FailureTtl"/>
    /// and rethrown to everyone asking in that window.
    /// </summary>
    private async Task<StoredFlowDay> FetchAsync(DateOnly day, CancellationToken ct)
    {
        var now = _clock.GetUtcNow().UtcDateTime;
        if (_failedUntil.TryGetValue(day, out var until))
        {
            if (until > now) throw new InvestorFlowUnavailableException(day, until, new InvalidOperationException("The last attempt failed."));
            _failedUntil.TryRemove(new KeyValuePair<DateOnly, DateTime>(day, until));
        }

        var lazy = _inFlight.GetOrAdd(day, d => new Lazy<Task<StoredFlowDay>>(() => FetchAndStoreAsync(d)));
        return await lazy.Value.WaitAsync(ct);
    }

    /// <summary>The shared request for one day; it leaves the in-flight set itself, whoever stopped waiting for it.</summary>
    private async Task<StoredFlowDay> FetchAndStoreAsync(DateOnly day)
    {
        try
        {
            return await FetchAndStoreCoreAsync(day);
        }
        finally
        {
            _inFlight.TryRemove(day, out _);
        }
    }

    private async Task<StoredFlowDay> FetchAndStoreCoreAsync(DateOnly day)
    {
        await Task.Yield(); // never complete inside GetOrAdd's caller before the entry is visible to the next one
        IReadOnlyList<StoredFlowTable> tables;
        try
        {
            // Not the caller's token: other callers share this request, and one leaving must not cancel theirs.
            tables = await FetchTablesAsync(day, CancellationToken.None);
        }
        catch (Exception ex)
        {
            var until = _clock.GetUtcNow().UtcDateTime + FailureTtl;
            RememberFailure(day, until);
            _logger.LogWarning("[InvestorFlows] {Day:yyyy-MM-dd} could not be read from {Base}: {Error}",
                day, _options.Value.InvestorFlowsBaseUrl, ex.Message);
            throw new InvestorFlowUnavailableException(day, until, ex);
        }

        var fetchedUtc = _clock.GetUtcNow().UtcDateTime;
        var settled = InvestorFlowSettlement.IsSettled(day, fetchedUtc, SettledAfterDays);
        if (await _store.SaveInvestorFlowTablesAsync(day, fetchedUtc, settled, tables))
        {
            var kept = await _store.GetInvestorFlowDaysAsync(day, day);
            return kept.TryGetValue(day, out var saved) ? saved : new StoredFlowDay(day, fetchedUtc, settled, tables, null);
        }
        // Settled meanwhile (another reader stored it): the stored copy is the one that counts.
        return (await _store.GetInvestorFlowDaysAsync(day, day))[day];
    }

    private void RememberFailure(DateOnly day, DateTime until)
    {
        _failedUntil[day] = until;
        if (_failedUntil.Count <= MaxRememberedFailures) return;
        var now = _clock.GetUtcNow().UtcDateTime;
        foreach (var (d, u) in _failedUntil)
            if (u <= now) _failedUntil.TryRemove(new KeyValuePair<DateOnly, DateTime>(d, u));
        foreach (var (d, u) in _failedUntil.OrderBy(e => e.Value).Take(Math.Max(0, _failedUntil.Count - MaxRememberedFailures)).ToList())
            _failedUntil.TryRemove(new KeyValuePair<DateOnly, DateTime>(d, u));
    }

    private async Task<IReadOnlyList<StoredFlowTable>> FetchTablesAsync(DateOnly day, CancellationToken ct)
    {
        var sectorTask = PostAsync(SectorMethod, day, ct);
        var foreignTask = PostAsync(ForeignMethod, day, ct);
        var localTask = PostAsync(LocalMethod, day, ct);
        await Task.WhenAll(sectorTask, foreignTask, localTask);
        return TablesOf(sectorTask.Result, foreignTask.Result, localTask.Result);
    }

    /// <summary>
    /// The three answers for one day as stored tables: each <c>d</c> list as served, with its fingerprint. Every row is parsed
    /// first, so a changed site throws here, before anything is stored.
    /// </summary>
    internal static IReadOnlyList<StoredFlowTable> TablesOf(string sectorJson, string foreignJson, string localJson)
    {
        var sector = Rows(sectorJson);
        var foreign = Rows(foreignJson);
        var local = Rows(localJson);
        _ = ParseSectorRows(sector);
        _ = ParseInvestorRows(foreign, InvestorSide.Foreign);
        _ = ParseInvestorRows(local, InvestorSide.Local);
        return
        [
            Table(SectorMethod, sector, "FLTypeNew", "FLNetValueUSD"),
            Table(ForeignMethod, foreign, "FLType", "NetValue"),
            Table(LocalMethod, local, "FLType", "NetValue")
        ];
    }

    private static StoredFlowTable Table(string endpoint, List<JsonElement> rows, string typeField, string netField)
    {
        var print = InvestorFlowIntegrity.Fingerprint(endpoint, rows, typeField, netField);
        var json = JsonSerializer.Serialize(rows);
        return new StoredFlowTable(endpoint, json, print.Rows, print.ContentHash, print.NetByType);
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

    /// <summary>
    /// Whether PSX traded on <paramref name="day"/>, from its own settled market data: true with rows, false when it answers
    /// empty twice (the portal has answered empty under load, so one empty answer is not trusted), null when unreadable.
    /// </summary>
    private static async Task<bool?> PsxTradedAsync(PsxDataClient psx, DateOnly day, CancellationToken ct)
    {
        try
        {
            if ((await psx.FetchMarketDayUncachedAsync(day, ct)).Count > 0) return true;
            await Task.Delay(TimeSpan.FromSeconds(2), ct);
            return (await psx.FetchMarketDayUncachedAsync(day, ct)).Count > 0;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return null;
        }
    }

    // ── parsing ─────────────────────────────────────────────────────────────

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

    /// <summary>A stored <c>d</c> list back into rows.</summary>
    private static List<JsonElement> ListOf(string rowsJson)
    {
        using var doc = JsonDocument.Parse(rowsJson);
        return doc.RootElement.EnumerateArray().Select(e => e.Clone()).ToList();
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
