using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace TradingAgent.Research;

/// <summary>Live progress of the FIPI/LIPI backfill, or the outcome of the last pass. <see cref="Coverage"/> is its headline.</summary>
public sealed record InvestorFlowBackfillProgress
{
    public bool IsRunning { get; init; }
    public DateTime? StartedUtc { get; init; }
    public DateTime? CompletedUtc { get; init; }
    public DateOnly? From { get; init; }
    public DateOnly? To { get; init; }

    /// <summary>Trading days in the range not yet verified when the pass began: what it set out to read.</summary>
    public int DaysTargeted { get; init; }
    /// <summary>Trading days in the range already stored settled with a final verdict, skipped without a request.</summary>
    public int DaysAlreadyVerified { get; init; }
    public int DaysDone { get; init; }
    /// <summary>Days that needed at least one request (the day itself or an earlier day it is compared with).</summary>
    public int DaysFetched { get; init; }
    public int DaysFailed { get; init; }
    public DateOnly? CurrentDay { get; init; }

    /// <summary>True when the pass stopped after <see cref="InvestorFlowBackfillRunner.MaxFailuresInARow"/> failures in a row.</summary>
    public bool StoppedForFailures { get; init; }

    public string? Message { get; init; }

    /// <summary>What the store holds for the range once the pass ended.</summary>
    public InvestorFlowCoverage? Coverage { get; init; }
}

/// <summary>
/// Walks <see cref="InvestorFlowClient.EarliestDay"/> (or a given start) to today, oldest first, so each day's earlier days are
/// already stored when it is judged. Every day goes through <see cref="InvestorFlowClient.BackfillDayAsync"/>, the same read
/// and judgement a reader gets, so the backfill cannot store anything a reader would not.
///
/// <para>
/// <b>Resumable.</b> Each day is written in its own transaction, and a day stored settled with a final verdict is skipped
/// without a request, so stopping (a restart, a shutdown, a failure) loses nothing and the next pass carries on. <b>Rate
/// limited.</b> <see cref="BetweenFetchedDays"/> after each day that needed a request (three, at most two at a time), nothing
/// after a skipped one; <see cref="AfterFailure"/> after a failure; <see cref="MaxFailuresInARow"/> in a row stops the pass.
/// One pass at a time; started by hand (<c>POST /trading/investor-flows/backfill</c>), never on a timer, because ten years
/// is about 7,800 requests to an unofficial source and every agent running it would multiply that.
/// </para>
/// </summary>
public sealed class InvestorFlowBackfillRunner
{
    internal static readonly TimeSpan BetweenFetchedDays = TimeSpan.FromSeconds(1);
    internal static readonly TimeSpan AfterFailure = TimeSpan.FromSeconds(15);
    internal const int MaxFailuresInARow = 6;

    private readonly InvestorFlowClient _client;
    private readonly IInvestorFlowStore _store;
    private readonly IHostApplicationLifetime _lifetime;
    private readonly ILogger<InvestorFlowBackfillRunner> _logger;
    private readonly TimeSpan _pause;
    private readonly TimeSpan _pauseAfterFailure;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly object _progressLock = new();
    private InvestorFlowBackfillProgress _progress = new() { Message = "No backfill pass has run yet." };

    public InvestorFlowBackfillRunner(
        InvestorFlowClient client,
        IInvestorFlowStore store,
        IHostApplicationLifetime lifetime,
        ILogger<InvestorFlowBackfillRunner> logger)
        : this(client, store, lifetime, logger, BetweenFetchedDays, AfterFailure)
    {
    }

    internal InvestorFlowBackfillRunner(
        InvestorFlowClient client,
        IInvestorFlowStore store,
        IHostApplicationLifetime lifetime,
        ILogger<InvestorFlowBackfillRunner> logger,
        TimeSpan pause,
        TimeSpan pauseAfterFailure)
    {
        _client = client;
        _store = store;
        _lifetime = lifetime;
        _logger = logger;
        _pause = pause;
        _pauseAfterFailure = pauseAfterFailure;
    }

    public InvestorFlowBackfillProgress Progress
    {
        get { lock (_progressLock) return _progress; }
    }

    /// <summary>
    /// Starts a pass in the background and returns whether it started (false: one is already running). Bound to the
    /// application's lifetime, not the caller's request: progress is polled, not awaited.
    /// </summary>
    public bool TryStart(DateOnly? from = null, DateOnly? to = null)
    {
        if (!_gate.Wait(0)) return false;
        _ = Task.Run(async () =>
        {
            try { await RunCoreAsync(from, to, _lifetime.ApplicationStopping); }
            finally { _gate.Release(); }
        });
        return true;
    }

    /// <summary>Runs one pass to its end and returns how it ended. For a caller that wants to wait (a console run, a test).</summary>
    public async Task<InvestorFlowBackfillProgress> RunAsync(DateOnly? from = null, DateOnly? to = null, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try { return await RunCoreAsync(from, to, ct); }
        finally { _gate.Release(); }
    }

    private async Task<InvestorFlowBackfillProgress> RunCoreAsync(DateOnly? from, DateOnly? to, CancellationToken ct)
    {
        var first = from is { } f && f > InvestorFlowClient.EarliestDay ? f : InvestorFlowClient.EarliestDay;
        var last = to is { } t && t < _client.Today ? t : _client.Today;
        try
        {
            var days = new List<DateOnly>();
            for (var d = first; d <= last; d = d.AddDays(1))
                if (_client.IsSourceTradingDay(d)) days.Add(d);

            var verdicts = days.Count == 0
                ? new Dictionary<DateOnly, InvestorFlowVerdict>()
                : await _store.GetInvestorFlowVerdictsAsync(first, last, ct);
            var todo = days.Where(d => verdicts.GetValueOrDefault(d) is not { Final: true }).ToList();
            Set(_ => new InvestorFlowBackfillProgress
            {
                IsRunning = true,
                StartedUtc = DateTime.UtcNow,
                From = first,
                To = last,
                DaysTargeted = todo.Count,
                DaysAlreadyVerified = days.Count - todo.Count,
                Message = $"Reading {todo.Count:N0} trading days from {first:yyyy-MM-dd} to {last:yyyy-MM-dd}."
            });

            var failuresInARow = 0;
            foreach (var day in todo)
            {
                ct.ThrowIfCancellationRequested();
                Set(p => p with { CurrentDay = day });
                try
                {
                    var (_, fetched) = await _client.BackfillDayAsync(day, ct);
                    failuresInARow = 0;
                    Set(p => p with { DaysDone = p.DaysDone + 1, DaysFetched = p.DaysFetched + (fetched > 0 ? 1 : 0) });
                    if (fetched > 0 && _pause > TimeSpan.Zero) await Task.Delay(_pause, ct);
                }
                catch (InvestorFlowUnavailableException ex)
                {
                    failuresInARow++;
                    Set(p => p with { DaysDone = p.DaysDone + 1, DaysFailed = p.DaysFailed + 1 });
                    if (failuresInARow >= MaxFailuresInARow)
                    {
                        _logger.LogWarning("[InvestorFlows] Backfill stopped at {Day:yyyy-MM-dd} after {Count} failures in a row: {Error}",
                            day, failuresInARow, ex.Message);
                        return await FinishAsync(first, last, stoppedForFailures: true,
                            $"Stopped at {day:yyyy-MM-dd} after {failuresInARow} failures in a row ({ex.InnerException?.Message ?? ex.Message}). " +
                            "Start it again to carry on from there.", ct);
                    }
                    if (_pauseAfterFailure > TimeSpan.Zero) await Task.Delay(_pauseAfterFailure, ct);
                }
            }
            return await FinishAsync(first, last, stoppedForFailures: false, null, ct);
        }
        catch (OperationCanceledException)
        {
            Set(p => p with
            {
                IsRunning = false,
                CompletedUtc = DateTime.UtcNow,
                CurrentDay = null,
                Message = "Stopped before the end. Every day read so far is kept; starting again carries on from there."
            });
            return Progress;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[InvestorFlows] Backfill failed.");
            Set(p => p with { IsRunning = false, CompletedUtc = DateTime.UtcNow, CurrentDay = null, Message = $"Backfill failed: {ex.Message}" });
            return Progress;
        }
    }

    private async Task<InvestorFlowBackfillProgress> FinishAsync(DateOnly first, DateOnly last, bool stoppedForFailures, string? why, CancellationToken ct)
    {
        var coverage = await _client.GetCoverageAsync(first, last, ct);
        // The headline at Warning, where a deployed host logs: it decides whether the yardstick needs rebuilding.
        _logger.LogWarning("[InvestorFlows] Backfill {Outcome}. {Headline}", stoppedForFailures ? "stopped" : "complete", coverage.Headline);
        Set(p => p with
        {
            IsRunning = false,
            CompletedUtc = DateTime.UtcNow,
            CurrentDay = null,
            StoppedForFailures = stoppedForFailures,
            Coverage = coverage,
            Message = why is null ? coverage.Headline : $"{why} {coverage.Headline}"
        });
        return Progress;
    }

    private void Set(Func<InvestorFlowBackfillProgress, InvestorFlowBackfillProgress> change)
    {
        lock (_progressLock) _progress = change(_progress);
    }
}
