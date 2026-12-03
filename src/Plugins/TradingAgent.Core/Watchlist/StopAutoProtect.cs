using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using TradingAgent.Config;

namespace TradingAgent.Watchlist;

/// <summary>What auto-protect does for one holding this pass.</summary>
/// <param name="Kind"><see cref="StopAutoProtect.Create"/>, <see cref="StopAutoProtect.Resize"/> or <see cref="StopAutoProtect.Wait"/>.</param>
/// <param name="Quantity">Create: the shares the new stop covers. Resize: the stop's new size.</param>
/// <param name="Head">Resize: the stop being resized.</param>
public sealed record AutoProtectStep(string Kind, int Quantity, ProtectiveStop? Head = null);

/// <summary>
/// Protection that follows the holding (owner, 2026-12-02: "by default add/adjust protection on stock share changes"). Pure,
/// for tests: <see cref="ProtectionCoverageWatch"/> asks <see cref="Decide"/> on every pass while <c>AutoProtect</c> is on.
///
/// <list type="bullet">
/// <item>No stop: <b>Create</b> one at the level the watch suggests, on every share nothing else covers.</item>
/// <item>One stop a person set (or auto-protect set): <b>Resize</b> it to the holding at the same level — up after a buy
/// (owner: "grow the stop", one stop per stock), down after a sale. The resize goes through the same supersede path as a
/// raise, so the stop worker replaces it at the broker as it does then.</item>
/// <item>A stop still being replaced: <b>Wait</b>; one link at a time, as <see cref="StopAutoRaise"/>.</item>
/// <item>Several stops: only a shortfall is filled, with a new stop; they are never merged or shrunk, since how a person split
/// a holding across stops is theirs.</item>
/// <item>A strategy's stop is never touched: its exit plan sizes it.</item>
/// </list>
/// A stock whose plan says <see cref="PositionPlan.AutoProtect"/> false is left alone.
/// </summary>
public static class StopAutoProtect
{
    public const string Create = "create";
    public const string Resize = "resize";
    public const string Wait = "wait";

    /// <summary>The Settings key the Protection page's "Protect: All / None" writes.</summary>
    public const string SettingKey = "autoProtect";

    /// <summary>Whether auto-protect is on: the Settings value <c>autoProtect</c> first, then the option.</summary>
    public static bool IsOn(IServiceProvider services)
    {
        var runtime = services.GetService<AgentFox.Plugins.PluginConfigManager>()?.GetConfig("trading-agent");
        return runtime is not null && runtime.TryGetValue(SettingKey, out var raw) && bool.TryParse(raw?.ToString(), out var chosen)
            ? chosen
            : services.GetService<IOptions<TradingAgentOptions>>()?.Value.AutoProtect ?? false;
    }

    /// <param name="holding">The holding's coverage this pass.</param>
    /// <param name="open">Every OPEN protective stop (all states, all symbols).</param>
    /// <returns>Nothing to do, or the step.</returns>
    public static AutoProtectStep? Decide(HoldingCoverage holding, IReadOnlyList<ProtectiveStop> open, PositionPlan? plan)
    {
        if (plan?.AutoProtect == false || holding.Held <= 0) return null;
        var mine = open.Where(s => s.Symbol.Equals(holding.Symbol, StringComparison.OrdinalIgnoreCase)).ToList();
        var active = mine.Where(s => s.State == "active").ToList();
        // Shares an armed downside sell that is not a stop already covers: a stop sized over them would make the sells add
        // up to more than is held.
        var otherCover = holding.ArmedSells.Where(l => l.Label == "protective").Sum(l => Math.Max(0, l.Quantity));
        var target = Math.Max(0, holding.Held - otherCover);

        if (active.Count == 0)
        {
            // A stop waiting for its entry to fill, or one mid-replacement, is on its way: nothing to add yet.
            if (mine.Count > 0) return new AutoProtectStep(Wait, 0);
            var uncovered = holding.Held - holding.CoveredQuantity;
            return uncovered > 0 ? new AutoProtectStep(Create, uncovered) : null;
        }

        if (active.Count == 1)
        {
            var head = active[0];
            if (!head.OperatorOriginated) return null;
            var replacing = head.SupersedesStopId is { Length: > 0 } p && mine.Any(s => s.StopId == p);
            var replaced = mine.Any(s => s.SupersedesStopId == head.StopId);
            if (target == 0 || head.DesiredQuantity == target) return null;
            return replacing || replaced ? new AutoProtectStep(Wait, target) : new AutoProtectStep(Resize, target, head);
        }

        // Several stops: fill a shortfall with a new stop, nothing else; and only when a person set every one of them.
        if (!active.All(s => s.OperatorOriginated)) return null;
        var shortfall = target - active.Sum(s => Math.Max(0, s.DesiredQuantity));
        return shortfall > 0 && mine.Count == active.Count ? new AutoProtectStep(Create, shortfall) : null;
    }

    /// <summary>
    /// Shares were bought below the stop: a resize that GROWS the stop while the newest price is at or under its trigger
    /// (averaging down past it). Growing it as it is would put the new shares under a stop that is already reached, so the
    /// whole holding would be asked to sell at once (owner, 2026-12-03: redo the first stop from the lowest buy instead).
    /// </summary>
    public static bool BoughtBelowStop(ProtectiveStop head, int target, decimal? price) =>
        target > head.DesiredQuantity && price is > 0m && price.Value <= head.StopTrigger;

    /// <summary>
    /// The first-stop rule, worked from the lowest buy (owner, 2026-12-03): the lower of the average buy rate and the newest
    /// price, since shares bought below the stop were bought at about the price. INVESTMENT: the catastrophic percent below
    /// it; TRADE: <c>InitialStopAtrMultiple</c> × ATR below it (the fallback percent without an ATR). Never within
    /// <c>StopFallback.MinAtrBelowPrice</c> × ATR of the price. Null when no level above zero results.
    /// </summary>
    public static (decimal Level, string Reason)? FromLowestBuy(string mode, decimal? buyRate, decimal price, decimal? atr,
        TradingAgentOptions options)
    {
        if (price <= 0m) return null;
        var lowest = buyRate is > 0m && buyRate.Value < price ? buyRate.Value : price;
        decimal level;
        string reason;
        if (mode == PositionModes.Trade && atr is > 0m)
        {
            var k = options.TradeMode.InitialStopAtrMultiple;
            level = lowest - k * atr.Value;
            reason = $"{k:0.#} × ATR ({atr:0.##}) below the lowest buy {lowest:0.##}";
        }
        else
        {
            var pct = mode == PositionModes.Trade ? options.StopFallback.BelowClosePct : options.InvestmentMode.CatastrophicBelowHighestWeeklyClosePct;
            if (pct is <= 0m or >= 100m) return null;
            level = lowest * (1m - pct / 100m);
            reason = $"{pct:0.#}% below the lowest buy {lowest:0.##}";
        }
        if (atr is > 0m && options.StopFallback.MinAtrBelowPrice > 0m && price - options.StopFallback.MinAtrBelowPrice * atr.Value is var room
            && level > room)
        {
            level = room;
            reason += $", held {options.StopFallback.MinAtrBelowPrice:0.#} × ATR under the price";
        }
        level = Math.Round(level, 2, MidpointRounding.AwayFromZero);
        return level > 0m ? (level, reason) : null;
    }

    /// <summary>The row that replaces <paramref name="head"/> sized to <paramref name="quantity"/>: only the size moves.</summary>
    public static ProtectiveStop Resized(ProtectiveStop head, int quantity, int held) => head with
    {
        StopId = Guid.NewGuid().ToString("N"),
        DesiredQuantity = quantity,
        SupersedesStopId = head.StopId,
        PlacedQuantity = 0,
        LastPlacedSessionDate = null,
        LastOrderNo = null,
        LocalBackstopArmedId = null,
        CreatedUtc = DateTime.UtcNow,
        ClosedUtc = null,
        LoweringAuthorizedBy = null,
        StateReason = $"Resized automatically from {head.DesiredQuantity:N0} to {quantity:N0} share(s): {held:N0} held.",
        Note = head.Note
    };
}
