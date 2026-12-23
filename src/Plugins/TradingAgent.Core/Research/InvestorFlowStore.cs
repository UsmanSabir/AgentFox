using System.Globalization;
using System.Text.Json.Serialization;
using TradingAgent.Market;

namespace TradingAgent.Research;

/// <summary>
/// What one weekday the calendar calls a trading day turned out to be, once its answer has been judged. The first three
/// are the states downstream must never confuse; the last two say why a day is in none of them.
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter<InvestorFlowDayState>))]
public enum InvestorFlowDayState
{
    /// <summary>The source published figures for the day, and they repeat no earlier day.</summary>
    Valid,
    /// <summary>The source answered with an earlier day's figures (<see cref="InvestorFlowQuarantine"/>): a gap, never zero.</summary>
    Quarantined,
    /// <summary>The source published nothing for a day PSX traded (PSX's own market data has rows for it): a gap, never zero.</summary>
    Absent,
    /// <summary>The source published nothing and PSX shows no trading either: a holiday the calendar did not know. Not a trading day.</summary>
    Closed,
    /// <summary>The source published nothing, and whether PSX traded is not known yet (today before the release, or PSX unreadable).</summary>
    Pending
}

/// <summary>One table of one day exactly as the source served it: the <c>d</c> list, and its fingerprint for the repeat check.</summary>
public sealed record StoredFlowTable(
    string Endpoint,
    string RowsJson,
    int Rows,
    string ContentHash,
    IReadOnlyDictionary<string, decimal> NetByType);

/// <summary>
/// The integrity verdict on one day. <see cref="Checks"/> names each check that fired as <c>{table}:content-hash</c> or
/// <c>{table}:net-by-type</c>; <see cref="Evidence"/> says the same in words with the matched date. <see cref="PsxTraded"/> is
/// what PSX's own market data said for a day the source left empty (null: not asked, or unreadable). A <see cref="Final"/>
/// verdict is never re-judged: the day and every day it was compared with are settled, and nothing it rested on was missing.
/// </summary>
public sealed record InvestorFlowVerdict(
    InvestorFlowDayState State,
    DateOnly? RepeatOf,
    IReadOnlyList<string> Evidence,
    IReadOnlyList<string> Checks,
    bool? PsxTraded,
    DateTime JudgedUtc,
    bool Final);

/// <summary>
/// One day as stored: its three tables, when they were fetched, whether the day is <see cref="Settled"/> (immutable, never
/// fetched again: docs/investor-flows.md, "Settled days"), its verdict once judged, and what PSX said about trading that day
/// when the source left it empty (<see cref="PsxTraded"/>, kept when the tables are fetched again: a past session's trading
/// does not change), and the day's figures from a second source when the first could not give them (<see cref="Fill"/>).
/// </summary>
public sealed record StoredFlowDay(
    DateOnly Date,
    DateTime FetchedUtc,
    bool Settled,
    IReadOnlyList<StoredFlowTable> Tables,
    InvestorFlowVerdict? Verdict,
    bool? PsxTraded = null,
    StoredFlowFill? Fill = null)
{
    public bool HasRows => Tables.Any(t => t.Rows > 0);
}

/// <summary>
/// Durable FIPI/LIPI history, one row per (date, table) plus one verdict per date. Implemented on the trading database
/// (<c>SqliteTradingRepository</c>), so it needs no dependency of its own.
/// </summary>
public interface IInvestorFlowStore
{
    /// <summary>Every stored day from <paramref name="from"/> to <paramref name="to"/>, inclusive; a day never stored is absent.</summary>
    Task<IReadOnlyDictionary<DateOnly, StoredFlowDay>> GetInvestorFlowDaysAsync(DateOnly from, DateOnly to, CancellationToken ct = default);

    /// <summary>The verdict of every judged day in the range, without its tables: what the backfill and the coverage report read.</summary>
    Task<IReadOnlyDictionary<DateOnly, InvestorFlowVerdict>> GetInvestorFlowVerdictsAsync(DateOnly from, DateOnly to, CancellationToken ct = default);

    /// <summary>
    /// Stores a day's tables as just fetched, replacing what was there and clearing its verdict. A day already stored as
    /// settled is left exactly as it is (false): a settled day is immutable however it is asked.
    /// </summary>
    Task<bool> SaveInvestorFlowTablesAsync(DateOnly date, DateTime fetchedUtc, bool settled, IReadOnlyList<StoredFlowTable> tables, CancellationToken ct = default);

    /// <summary>
    /// Records a stored day's verdict (and its <see cref="InvestorFlowVerdict.PsxTraded"/> on the day). A day never stored is
    /// ignored, and a final verdict is never replaced.
    /// </summary>
    Task SaveInvestorFlowVerdictAsync(DateOnly date, InvestorFlowVerdict verdict, CancellationToken ct = default);
    /// <summary>
    /// Keeps a day's figures from a second source (<see cref="StoredFlowFill"/>) beside its own tables, which stay as they were.
    /// The first fill kept for a day is kept for good, and a day never stored is ignored.
    /// </summary>
    Task SaveInvestorFlowFillAsync(StoredFlowFill fill, CancellationToken ct = default);
}

/// <summary>When a stored day stops being fetched again. Pure.</summary>
public static class InvestorFlowSettlement
{
    /// <summary>
    /// A day is settled when the copy stored was fetched at least <paramref name="settledAfterDays"/> PSX calendar days after
    /// the day itself, so the immutable copy is always one taken after the revision window, never the evening's first answer.
    /// </summary>
    public static bool IsSettled(DateOnly day, DateTime fetchedUtc, int settledAfterDays) =>
        PsxTime.Today(fetchedUtc).DayNumber - day.DayNumber >= Math.Max(0, settledAfterDays);
}

/// <summary>One year's share of a <see cref="InvestorFlowCoverage"/>.</summary>
public sealed record InvestorFlowYearCoverage(
    int Year,
    int TradingDays,
    int Valid,
    int Quarantined,
    int Absent,
    int Pending,
    int Unread,
    decimal? QuarantineRatePercent);

/// <summary>
/// How much of a range the store holds, and what it holds. <see cref="TradingDays"/> is the calendar's trading days less the
/// <see cref="Closed"/> ones; the quarantine rate is quarantined ÷ (valid + quarantined), the share of the days the source
/// answered with figures that were repeats. <see cref="Unread"/> is a trading day not stored or not judged yet.
/// </summary>
public sealed record InvestorFlowCoverage(
    DateOnly From,
    DateOnly To,
    int CalendarTradingDays,
    int Closed,
    int TradingDays,
    int Valid,
    int Quarantined,
    int Absent,
    int Pending,
    int Unread,
    decimal? QuarantineRatePercent,
    IReadOnlyList<InvestorFlowYearCoverage> Years,
    IReadOnlyList<InvestorFlowQuarantine> QuarantinedDays,
    IReadOnlyList<DateOnly> AbsentDays,
    string Headline)
{
    /// <summary>Counts what the store holds for <paramref name="calendarTradingDays"/>. Pure.</summary>
    public static InvestorFlowCoverage Count(
        DateOnly from, DateOnly to, IReadOnlyList<DateOnly> calendarTradingDays, IReadOnlyDictionary<DateOnly, InvestorFlowVerdict> verdicts)
    {
        InvestorFlowDayState? StateOf(DateOnly d) => verdicts.TryGetValue(d, out var v) ? v.State : null;

        var years = calendarTradingDays.GroupBy(d => d.Year).OrderBy(g => g.Key).Select(g =>
        {
            var states = g.Select(StateOf).ToList();
            var closed = states.Count(s => s == InvestorFlowDayState.Closed);
            var valid = states.Count(s => s == InvestorFlowDayState.Valid);
            var quarantined = states.Count(s => s == InvestorFlowDayState.Quarantined);
            return new InvestorFlowYearCoverage(
                g.Key, states.Count - closed, valid, quarantined,
                states.Count(s => s == InvestorFlowDayState.Absent),
                states.Count(s => s == InvestorFlowDayState.Pending),
                states.Count(s => s is null),
                Rate(quarantined, valid));
        }).ToList();

        var all = calendarTradingDays.Select(StateOf).ToList();
        var closedAll = all.Count(s => s == InvestorFlowDayState.Closed);
        var validAll = all.Count(s => s == InvestorFlowDayState.Valid);
        var quarantinedAll = all.Count(s => s == InvestorFlowDayState.Quarantined);
        var absentAll = all.Count(s => s == InvestorFlowDayState.Absent);
        var pendingAll = all.Count(s => s == InvestorFlowDayState.Pending);
        var unreadAll = all.Count(s => s is null);
        var rate = Rate(quarantinedAll, validAll);

        var quarantinedDays = calendarTradingDays
            .Where(d => StateOf(d) == InvestorFlowDayState.Quarantined)
            .Select(d =>
            {
                var v = verdicts[d];
                return new InvestorFlowQuarantine(d, v.RepeatOf ?? d, v.Evidence, v.Checks);
            })
            .ToList();

        var c = CultureInfo.InvariantCulture;
        var headline =
            $"{from:yyyy-MM-dd} to {to:yyyy-MM-dd}: {(all.Count - closedAll).ToString("N0", c)} trading days. " +
            $"{validAll.ToString("N0", c)} valid, {quarantinedAll.ToString("N0", c)} quarantined" +
            (rate is { } r ? $" ({r.ToString("0.##", c)}% of the days with figures)" : "") +
            $", {absentAll.ToString("N0", c)} absent, {pendingAll.ToString("N0", c)} pending, {unreadAll.ToString("N0", c)} unread" +
            (closedAll switch
            {
                0 => ".",
                1 => "; 1 more weekday was a holiday.",
                _ => $"; {closedAll.ToString("N0", c)} more weekdays were holidays."
            });

        return new InvestorFlowCoverage(
            from, to, all.Count, closedAll, all.Count - closedAll, validAll, quarantinedAll, absentAll, pendingAll, unreadAll, rate,
            years, quarantinedDays,
            calendarTradingDays.Where(d => StateOf(d) == InvestorFlowDayState.Absent).ToList(),
            headline);
    }

    private static decimal? Rate(int quarantined, int valid) =>
        quarantined + valid == 0 ? null : Math.Round(100m * quarantined / (quarantined + valid), 2);
}

/// <summary>The store kept in memory: for tests, and the same contract the database keeps.</summary>
internal sealed class InMemoryInvestorFlowStore : IInvestorFlowStore
{
    private readonly object _lock = new();
    private readonly SortedDictionary<DateOnly, StoredFlowDay> _days = new();

    public Task<IReadOnlyDictionary<DateOnly, StoredFlowDay>> GetInvestorFlowDaysAsync(DateOnly from, DateOnly to, CancellationToken ct = default)
    {
        lock (_lock)
            return Task.FromResult<IReadOnlyDictionary<DateOnly, StoredFlowDay>>(
                _days.Where(e => e.Key >= from && e.Key <= to).ToDictionary(e => e.Key, e => e.Value));
    }

    public Task<IReadOnlyDictionary<DateOnly, InvestorFlowVerdict>> GetInvestorFlowVerdictsAsync(DateOnly from, DateOnly to, CancellationToken ct = default)
    {
        lock (_lock)
            return Task.FromResult<IReadOnlyDictionary<DateOnly, InvestorFlowVerdict>>(
                _days.Where(e => e.Key >= from && e.Key <= to && e.Value.Verdict is not null).ToDictionary(e => e.Key, e => e.Value.Verdict!));
    }

    public Task<bool> SaveInvestorFlowTablesAsync(DateOnly date, DateTime fetchedUtc, bool settled, IReadOnlyList<StoredFlowTable> tables, CancellationToken ct = default)
    {
        lock (_lock)
        {
            _days.TryGetValue(date, out var old);
            if (old is { Settled: true }) return Task.FromResult(false);
            // A fill stays with its day, as the database keeps it in a table of its own.
            _days[date] = new StoredFlowDay(date, fetchedUtc, settled, tables, null, old?.PsxTraded, old?.Fill);
            return Task.FromResult(true);
        }
    }

    public Task SaveInvestorFlowVerdictAsync(DateOnly date, InvestorFlowVerdict verdict, CancellationToken ct = default)
    {
        lock (_lock)
            if (_days.TryGetValue(date, out var old) && old.Verdict is not { Final: true })
                _days[date] = old with { Verdict = verdict, PsxTraded = verdict.PsxTraded ?? old.PsxTraded };
        return Task.CompletedTask;
    }

    public Task SaveInvestorFlowFillAsync(StoredFlowFill fill, CancellationToken ct = default)
    {
        lock (_lock)
            if (_days.TryGetValue(fill.Date, out var old) && old.Fill is null)
                _days[fill.Date] = old with { Fill = fill };
        return Task.CompletedTask;
    }
}
