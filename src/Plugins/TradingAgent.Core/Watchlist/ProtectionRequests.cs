using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using TradingAgent.Market;

namespace TradingAgent.Watchlist;

/// <summary>
/// Something protection suggests that would PLACE an order, waiting for the owner (owner, 2026-12-01: "if anything suggests
/// placing an order, put it in the app"): a first stop on a holding nothing protects (<see cref="StopPlace"/>), or a sale an
/// exit rule proposes (<see cref="ExitSale"/>). Moving a stop up is not one of these: that happens by itself
/// (<see cref="StopAutoRaise"/>).
/// </summary>
/// <param name="ProposalId">The core proposal an exit sale is, or null for a stop to place (those live in
/// <see cref="ProtectionCoverageWatch.Proposals"/>).</param>
/// <param name="Price">The stop's trigger, or the sale's limit.</param>
/// <param name="Rule">The rule that asked: <c>coverage</c>, an exit rule's name, or <c>pre-event</c>.</param>
public sealed record ProtectionRequest(string Kind, string Symbol, int Quantity, decimal Price, DateTime CreatedUtc,
    DateTime DeadlineUtc, string? ProposalId, string Rule, string Reason)
{
    public const string StopPlace = "stop-place";
    public const string ExitSale = "exit-sale";
}

/// <summary>
/// Told when protection files a <see cref="ProtectionRequest"/> (an edition pushes it to the owner's phone). Synchronous and
/// must not block; a failure is logged and changes nothing.
/// </summary>
public interface IProtectionRequestObserver
{
    void OnRequested(ProtectionRequest request);
}

public static class ProtectionRequests
{
    /// <summary>Tells every registered observer, never throwing.</summary>
    public static void Tell(IServiceProvider services, ProtectionRequest request, ILogger logger) =>
        Tell(services.GetServices<IProtectionRequestObserver>(), request, logger);

    /// <summary>Tells each observer, never throwing.</summary>
    public static void Tell(IEnumerable<IProtectionRequestObserver> observers, ProtectionRequest request, ILogger logger)
    {
        foreach (var observer in observers)
        {
            try { observer.OnRequested(request); }
            catch (Exception ex) { logger.LogWarning(ex, "[Protection] A request observer failed for {Symbol}.", request.Symbol); }
        }
    }

    /// <summary>
    /// A suggested first stop answers for the PKT day it is shown on: it is worked out again from the next day's prices. Its
    /// deadline is the next PKT midnight.
    /// </summary>
    public static DateTime StopPlaceDeadline(DateTime nowUtc)
    {
        var pkt = PsxTime.Now(nowUtc);
        var midnight = DateTime.SpecifyKind(pkt.Date.AddDays(1), DateTimeKind.Unspecified);
        return TimeZoneInfo.ConvertTimeToUtc(midnight, PsxTime.Zone);
    }

    /// <summary>An exit proposal's deadline: its own <c>expires_utc</c>, else the proposal queue's TTL from its creation.</summary>
    public static DateTime ExitSaleDeadline(System.Text.Json.JsonElement proposal, DateTime createdUtc, int ttlHours) =>
        ProtectiveStopTriggerHandler.DeadlineOf(proposal) ?? createdUtc.AddHours(Math.Max(1, ttlHours));
}
