using System.Globalization;
using System.Text.Json;
using AgentFox.Plugins.Interfaces;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using TradingAgent.Config;
using TradingAgent.Market;
using TradingAgent.Observability;
using TradingAgent.Persistence;

namespace TradingAgent.Watchlist;

/// <summary>
/// What a protective stop does at its trigger when the owner chose Alert or Ask (<see cref="ProtectiveStopAction"/>):
/// the monitor hands it the stop's local backstop the moment that backstop would have sold, and this says so instead.
///
/// <para>
/// <b>Once per stop per session.</b> The backstop stays armed — the stop is still the owner's instruction — so its
/// trigger keeps holding while the price stays under it; the first one of the session speaks, the rest are quiet.
/// Memory only: a restart can say it once more, which costs a repeated message, never a sale.
/// </para>
///
/// <para>
/// <b>Ask files a proposal, never an order.</b> The sell waits in core's proposal queue with an <c>expires_utc</c>
/// <see cref="TradingAgentOptions.ProtectiveStopAskMinutes"/> ahead; the execute route refuses it after that, and
/// <see cref="SweepAsync"/> expires it on the monitor's passes and tells the owner nothing was sold (owner, 2026-11-30:
/// an unanswered ask lapses).
/// </para>
///
/// <para>
/// Retention (CLAUDE.md §0.1): the said-today set holds one date per stop and is replaced on a new PKT date; the asks
/// waiting for a deadline are at most one per stop and leave at their deadline. The proposal rows follow the proposal
/// queue's own retention.
/// </para>
/// </summary>
public sealed class ProtectiveStopTriggerHandler(
    ITradingRepository repository,
    TradingPolicyProvider policy,
    IOptions<TradingAgentOptions> options,
    ILogger<ProtectiveStopTriggerHandler> logger,
    IUserNotifier? notifier = null,
    TradingActivityLog? activity = null,
    IEnumerable<IProtectiveStopAskObserver>? observers = null)
{
    private readonly IProtectiveStopAskObserver[] _observers = observers?.ToArray() ?? [];

    private readonly object _gate = new();
    private readonly Dictionary<string, DateOnly> _saidOn = new(StringComparer.Ordinal);
    private readonly List<PendingAsk> _asks = [];

    private sealed record PendingAsk(string ProposalId, string Symbol, DateTime DeadlineUtc);

    /// <summary>The asks still waiting for their deadline, for tests and the status screen.</summary>
    public int PendingAsks { get { lock (_gate) return _asks.Count; } }

    /// <summary>
    /// Handles a protective stop's backstop at its trigger. True when the stop is in Alert or Ask, so the caller must
    /// NOT sell; false in Place, or for an armed order that is not a backstop.
    /// </summary>
    public async Task<bool> HandleAsync(ArmedOrder backstop, decimal? price, ProtectiveStopAction action,
        DateTime nowUtc, CancellationToken ct = default)
    {
        if (action == ProtectiveStopAction.Place || backstop.ProtectiveStopId is not { } stopId) return false;

        var today = PsxTime.Today(nowUtc);
        lock (_gate)
        {
            if (_saidOn.TryGetValue(stopId, out var said) && said == today) return true;
            foreach (var old in _saidOn.Where(p => p.Value != today).Select(p => p.Key).ToList()) _saidOn.Remove(old);
            _saidOn[stopId] = today;
        }

        var symbol = backstop.Symbol;
        var quantity = backstop.Quantity;
        var level = backstop.TriggerPrice;
        var priceText = price is { } p ? p.ToString("0.##", CultureInfo.InvariantCulture) : "unknown";
        var levelText = level is { } l ? l.ToString("0.##", CultureInfo.InvariantCulture) : "its level";

        if (action == ProtectiveStopAction.Alert)
        {
            logger.LogWarning("[ProtectiveStops] {StopId} ({Symbol}) reached its stop at {Price} (level {Level}); "
                + "stops are set to Alert, so nothing was sold.", stopId, symbol, priceText, levelText);
            activity?.Warn("Stops", $"{symbol}: stop level reached — nothing sold (Alert me)",
                $"Price {priceText}, stop {levelText}.", symbol: symbol);
            await NotifyAsync($"🔔 **Stop level reached — {symbol}**\n"
                + $"• Price {priceText} is at or below your stop of {levelText}\n"
                + $"• Nothing was sold: protective stops are set to Alert me\n"
                + "_Sell from the order ticket if you want out._", TradingTopics.Stop("alert"));
            return true;
        }

        // Ask: a sale the owner approves, priced as the stop would have been.
        var market = string.Equals(backstop.OrderType, "MARKET", StringComparison.OrdinalIgnoreCase);
        var limit = market ? null : backstop.LimitPrice ?? backstop.Price;
        var deadline = nowUtc.AddMinutes(Math.Clamp(options.Value.ProtectiveStopAskMinutes, 1, 240));
        var key = $"stop-ask:{stopId}:{today:yyyyMMdd}";
        var json = JsonSerializer.Serialize(new
        {
            orders = new[]
            {
                new { action = "SELL", symbol, quantity, price = limit, order_type = market ? "MARKET" : "LIMIT" }
            },
            source_message = key,
            rationale = $"{symbol} reached its protective stop ({levelText}); protective stops are set to Ask me.",
            expires_utc = deadline.ToString("O", CultureInfo.InvariantCulture)
        });

        string proposalId;
        try
        {
            proposalId = await repository.CreateProposalAsync(key, json, policy.Current().Version, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "[ProtectiveStops] {StopId} ({Symbol}) reached its stop, but the sell proposal could not "
                + "be saved; nothing was sold.", stopId, symbol);
            await NotifyAsync($"⚠️ **Stop level reached — {symbol}**\n"
                + $"• Price {priceText}, stop {levelText}\n"
                + "• The sale to approve could not be prepared, and nothing was sold\n"
                + "_Sell from the order ticket if you want out._", TradingTopics.Stop("ask"));
            return true;
        }

        lock (_gate)
        {
            _asks.RemoveAll(a => a.ProposalId == proposalId);
            _asks.Add(new PendingAsk(proposalId, symbol, deadline));
        }

        // Told to anyone listening (premium pushes it to the owner's phone, where it can be approved). Never waits on them
        // and never fails the ask: the proposal is filed, which is what the owner approves.
        var ask = new ProtectiveStopAsk(proposalId, stopId, symbol, quantity, limit, market, level, price, nowUtc, deadline);
        foreach (var observer in _observers)
        {
            try { observer.OnAsked(ask); }
            catch (Exception ex) { logger.LogWarning(ex, "[ProtectiveStops] A stop-ask observer failed; the proposal stands."); }
        }

        var what = market ? "at market" : $"at {limit?.ToString("0.##", CultureInfo.InvariantCulture)}";
        var until = PsxTime.Now(deadline).ToString("HH:mm", CultureInfo.InvariantCulture);
        logger.LogWarning("[ProtectiveStops] {StopId} ({Symbol}) reached its stop at {Price}; proposal {ProposalId} asks to "
            + "SELL {Qty} {What}, open until {Until} PKT.", stopId, symbol, priceText, proposalId, quantity, what, until);
        activity?.Warn("Stops", $"{symbol}: stop level reached — sale waits for your approval",
            $"SELL {quantity:N0} {what}, until {until} PKT.", symbol: symbol);
        await NotifyAsync($"🛡️ **Stop level reached — {symbol}: approve the sale?**\n"
            + $"• Price {priceText} is at or below your stop of {levelText}\n"
            + $"• Proposed: SELL {quantity:N0} {what}\n"
            + $"• Approve it under Proposals by {until} PKT; if you do not, nothing is sold", TradingTopics.Stop("ask"));
        return true;
    }

    /// <summary>
    /// Expires every ask past its deadline and tells the owner nothing was sold. An ask already executed or rejected is
    /// simply forgotten: the compare-and-set refuses to move it.
    /// </summary>
    public async Task SweepAsync(DateTime nowUtc, CancellationToken ct = default)
    {
        List<PendingAsk> due;
        lock (_gate)
        {
            due = _asks.Where(a => a.DeadlineUtc <= nowUtc).ToList();
            _asks.RemoveAll(a => a.DeadlineUtc <= nowUtc);
        }

        foreach (var ask in due)
        {
            bool expired;
            try
            {
                expired = await repository.TrySetProposalStateAsync(ask.ProposalId, "proposed", "expired",
                    "Not approved before its deadline; protective stops are set to Ask me, so nothing was sold.", ct: ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "[ProtectiveStops] Could not expire the {Symbol} sell proposal {ProposalId}.",
                    ask.Symbol, ask.ProposalId);
                continue;
            }
            if (!expired) continue;

            logger.LogWarning("[ProtectiveStops] The {Symbol} stop proposal {ProposalId} lapsed unapproved; nothing was sold.",
                ask.Symbol, ask.ProposalId);
            activity?.Info("Stops", $"{ask.Symbol}: the stop's sale was not approved in time — nothing sold", symbol: ask.Symbol);
            await NotifyAsync($"⏱️ **{ask.Symbol}: the stop's sale lapsed**\n"
                + "• It was not approved in time, so nothing was sold\n"
                + "_The stop is asked again at the next session if the price is still under it._", TradingTopics.Stop("ask"));
        }
    }

    /// <summary>A proposal's own deadline (<c>expires_utc</c>), or null when it has none.</summary>
    public static DateTime? DeadlineOf(JsonElement proposal) =>
        proposal.ValueKind == JsonValueKind.Object
        && proposal.TryGetProperty("expires_utc", out var raw) && raw.ValueKind == JsonValueKind.String
        && DateTime.TryParse(raw.GetString(), CultureInfo.InvariantCulture,
            DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var at)
            ? at
            : null;

    private async Task NotifyAsync(string message, string topic)
    {
        if (notifier is null) return;
        try { await notifier.NotifyAsync(message, topic); }
        catch (Exception ex) { logger.LogWarning(ex, "[ProtectiveStops] The trigger message could not be delivered."); }
    }
}

/// <summary>A stop set to Ask me reached its level and filed the sale to approve (<see cref="ProtectiveStopTriggerHandler"/>).</summary>
/// <param name="LimitPrice">The sale's limit, or null for a sale at market.</param>
public sealed record ProtectiveStopAsk(string ProposalId, string StopId, string Symbol, int Quantity, decimal? LimitPrice,
    bool AtMarket, decimal? TriggerPrice, decimal? ObservedPrice, DateTime CreatedUtc, DateTime DeadlineUtc);

/// <summary>
/// Told when a stop files an ask (an edition pushes it to the owner's phone). Synchronous and must not block: the trigger path
/// calls it inline. A failure is logged and changes nothing.
/// </summary>
public interface IProtectiveStopAskObserver
{
    void OnAsked(ProtectiveStopAsk ask);
}
