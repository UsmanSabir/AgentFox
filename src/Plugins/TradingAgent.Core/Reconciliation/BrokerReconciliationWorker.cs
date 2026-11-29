using System.Diagnostics;
using AgentFox.Plugins.Observability;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using TradingAgent.Config;
using TradingAgent.Market;
using TradingAgent.Persistence;

namespace TradingAgent.Reconciliation;

/// <summary>
/// Maintains the reconciliation health gate. Unsupported broker read APIs remain unhealthy and
/// therefore block live execution when RequireReconciliationHealthy is enabled.
/// </summary>
public sealed class BrokerReconciliationWorker : BackgroundService, IMarketSessionOpenParticipant
{
    public string Name => "broker reconciliation";
    public int Order => 100;

    private readonly IBrokerStateReader _reader;
    private readonly TradingReconciliationState _state;
    private readonly ITradingRepository _repository;
    private readonly IMarketCalendar _calendar;
    private readonly IOptions<TradingAgentOptions> _options;
    private readonly ILogger<BrokerReconciliationWorker> _logger;
    private readonly SemaphoreSlim _runGate = new(1, 1);

    private readonly AgentFox.Plugins.Interfaces.IUserNotifier? _notifier;
    private readonly TradingPolicyProvider? _policy;
    private readonly DateTime _startedUtc = DateTime.UtcNow;
    private bool _notReadyAlerted;

    /// <summary>How long into a session an agent that has never read the account may go before the owner is told.</summary>
    internal static readonly TimeSpan NotReadyAlertAfter = TimeSpan.FromMinutes(5);

    public BrokerReconciliationWorker(
        IBrokerStateReader reader,
        TradingReconciliationState state,
        ITradingRepository repository,
        IMarketCalendar calendar,
        IOptions<TradingAgentOptions> options,
        ILogger<BrokerReconciliationWorker> logger,
        AgentFox.Plugins.Interfaces.IUserNotifier? notifier = null,
        TradingPolicyProvider? policy = null)
    {
        _notifier = notifier;
        _policy = policy;
        _reader = reader;
        _state = state;
        _repository = repository;
        _calendar = calendar;
        _options = options;
        _logger = logger;
    }

    /// <summary>
    /// The periodic pass, gated by the calendar since 2026-09-08. It used to read the account around the
    /// clock, so on the deployed 1260s interval roughly two thirds of ~340 daily SOAP calls asked a shut
    /// venue what had changed — and nothing can change while it is shut. What the gate KEEPS is the
    /// important half: every in-session pass, because that is the floor under the pushed order events
    /// and a push only arrives if the socket is up — and, since 2026-10-07, a FAILED read, which is
    /// retried while the venue is shut rather than left blocking execution until the next open.
    /// <see cref="ReconciliationSchedule"/> holds the rules and the reasoning.
    /// </summary>
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var delay = TimeSpan.FromSeconds(Math.Max(10, _options.Value.ReconciliationIntervalSeconds));
        var startup = true;
        DateOnly? postCloseDoneFor = null;

        while (!stoppingToken.IsCancellationRequested)
        {
            ReconciliationTrigger trigger;
            try
            {
                var status = _calendar.GetStatus();
                trigger = ReconciliationSchedule.Decide(
                    startup, status, _calendar.IsTradingDay(DateOnly.FromDateTime(status.PktNow)),
                    postCloseDoneFor, lastReadHealthy: _state.Current.Healthy);

                if (trigger == ReconciliationTrigger.PostClose)
                    postCloseDoneFor = DateOnly.FromDateTime(status.PktNow);
            }
            catch (Exception ex)
            {
                // An unreadable calendar must not silence reconciliation: this gate exists to save
                // pointless calls, never to decide whether the account may be read at all.
                _logger.LogWarning(ex,
                    "[Reconciliation] Could not read the market calendar; taking the pass anyway.");
                trigger = ReconciliationTrigger.InSession;
            }

            startup = false;

            if (trigger != ReconciliationTrigger.None)
            {
                _logger.LogDebug("[Reconciliation] Periodic pass: {Why}.",
                    ReconciliationSchedule.Describe(trigger));

                try { await RunNowAsync(stoppingToken); }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            }

            try { await Task.Delay(delay, stoppingToken); }
            catch (OperationCanceledException) { break; }
        }
    }

    /// <summary>
    /// Runs one single-flight pass. The dashboard uses this after a user-initiated broker-session
    /// handshake, so an already open browser session can be harvested immediately instead of waiting
    /// for both the feed and the next timer tick.
    /// </summary>
    public async Task<BrokerReconciliationSnapshot> RunNowAsync(CancellationToken ct = default)
    {
        // Begin(), not Ensure(): a reconciliation pass is its own unit of work even when a caller
        // upstream had a correlation — an on-demand run triggered from a turn should not have its
        // rows filed under that turn, because the pass reads the WHOLE account, not that turn's
        // orders. The one place in this change where a fresh id is the honest answer.
        using var correlation = CorrelationContext.Begin();

        using var span = AgentTelemetry.Start(
            AgentTelemetry.Trading, "trading.reconcile", ActivityKind.Client);

        await _runGate.WaitAsync(ct);
        try
        {
            BrokerReconciliationSnapshot snapshot;
            try
            {
                snapshot = await _reader.ReadSnapshotAsync(ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                snapshot = new(false, false, ex.Message, DateTime.UtcNow);
                _logger.LogError(ex, "[Reconciliation] Broker state read failed.");
            }

            _state.Update(snapshot);
            await _repository.RecordReconciliationAsync(snapshot, ct);

            if (snapshot.Fills.Count > 0)
            {
                var stored = await _repository.RecordFillsAsync(snapshot.Fills, ct);
                if (stored > 0)
                    _logger.LogInformation(
                        "[BrokerReconciliation] Recorded {Stored} new fill(s) of {Seen} reported.",
                        stored, snapshot.Fills.Count);
            }
            if (!snapshot.Healthy)
                _logger.LogWarning("[Reconciliation] Unhealthy: {Reason}", snapshot.Reason);

            await AlertIfNeverReadyAsync(snapshot);

            span?.SetTag("agentfox.reconciliation.healthy", snapshot.Healthy);
            span?.SetTag("agentfox.reconciliation.fill_count", snapshot.Fills.Count);
            // An unhealthy snapshot is a refusal, not an exception: the read failed and was
            // recorded as such rather than throwing. That distinction matters because an unhealthy
            // reconciliation is what pauses order submission — it needs to be findable in a trace,
            // and it never surfaces as an error anywhere else.
            AgentTelemetry.SetOutcome(span, snapshot.Healthy, snapshot.Healthy ? null : snapshot.Reason);
            return snapshot;
        }
        finally
        {
            _runGate.Release();
        }
    }

    public async Task RunAtMarketOpenAsync(MarketSessionOpenContext context, CancellationToken ct) =>
        await RunNowAsync(ct);

    /// <summary>
    /// "If state is unclear, alert and do nothing" (plan step 6). Order-originating workers hold until the account has
    /// been read once (<see cref="TradingReconciliationState.HasBeenHealthy"/>); this tells the owner, once per process,
    /// when that has not happened five minutes into a session — the moment silence stops meaning "starting up".
    /// </summary>
    private async Task AlertIfNeverReadyAsync(BrokerReconciliationSnapshot latest)
    {
        if (_notReadyAlerted || _state.HasBeenHealthy || _notifier is null) return;
        // Paper and Shadow are not held by the gate (TradingReconciliationState.ReadinessApplies), so nothing waits.
        if (_policy is not null && !TradingReconciliationState.ReadinessApplies(_policy.Current().ExecutionMode)) return;
        var status = _calendar.GetStatus();
        if (!status.IsOpen || DateTime.UtcNow - _startedUtc < NotReadyAlertAfter) return;
        if (status.SessionOpenPkt is { } opened && status.PktNow - opened < NotReadyAlertAfter) return;

        _notReadyAlerted = true;
        try
        {
            await _notifier.NotifyAsync(
                "⚠️ **Trading is waiting on the broker**\n"
                + "• The broker account has not been read successfully since the agent started, so nothing is placed: "
                + "no armed order fires and no new stop goes in\n"
                + $"• Last attempt: {latest.Reason}\n"
                + "_Check the broker connection. Orders already resting at the broker are unaffected._",
                TradingTopics.Readiness);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[Reconciliation] Could not deliver the not-ready alert.");
        }
    }

    /// <summary>
    /// How long a refresh request waits for a burst to settle before reading the account.
    ///
    /// <para>
    /// One order's life pushes several events within seconds — accepted, then one event per fill — and
    /// every one of them describes the SAME account, so reading once per event would pay five SOAP calls
    /// for each restatement of the same fact. A login replaying a backlog of stored messages is the
    /// extreme case of that.
    /// </para>
    ///
    /// <para>
    /// Two seconds is chosen against the thing this exists to fix: an operator who cancels an order
    /// elsewhere and immediately tries to sell. Their round trip is tens of seconds, so two is invisible
    /// to them while still collapsing a burst. It is deliberately NOT configurable — a delay nobody will
    /// tune is not configuration, it is a constant with a settings page (§0.2).
    /// </para>
    /// </summary>
    private static readonly TimeSpan RefreshBurstWindow = TimeSpan.FromSeconds(2);

    private CoalescingRefresh? _eventRefresh;

    public void RefreshSoon(string reason)
    {
        // Built on first use rather than in the constructor: the delegate closes over RunNowAsync, and a
        // worker that is never asked for an event-driven refresh should not carry the machinery.
        _eventRefresh ??= new CoalescingRefresh(
            why =>
            {
                _logger.LogInformation(
                    "[Reconciliation] Reading the account now rather than at the next tick: {Why}", why);
                return RunNowAsync();
            },
            RefreshBurstWindow,
            _logger,
            "Reconciliation");

        _eventRefresh.Request(reason);
    }
}
