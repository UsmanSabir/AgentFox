using System.Globalization;
using System.Text;

namespace TradingAgent.Config;

/// <summary>One protection parameter: where it is set, what it means, and its unit.</summary>
/// <param name="Path">The property path under <c>Plugins:TradingAgent</c> (e.g. <c>Watchdog.IntervalSeconds</c>).</param>
/// <param name="RuntimeKey">The Settings (runtime) key that overrides it, when one exists.</param>
public sealed record ProtectionParameter(string Group, string Path, string Unit, string Meaning, string? RuntimeKey = null);

/// <summary>
/// Every protection parameter in one place, with its meaning, unit and default (plan step 9, R6: "every parameter in one
/// config file with its meaning and units"). The parameters stay where the code reads them — moving them would change
/// every saved configuration — and this catalog is the single description of them. It generates
/// <c>docs/protection-parameters.md</c>, and a test fails when the document, a default or a property name drifts.
/// </summary>
public static class ProtectionParameters
{
    public static readonly IReadOnlyList<ProtectionParameter> All =
    [
        new("Rollout", "ProtectionFeaturesEnabled", "true / false",
            "The protection UI, alerts and proposals (coverage, exit rules, stop advice, pre-event, corporate actions, "
            + "daily loss). Off by default, per account; the order safety fixes run either way.",
            "protectionFeatures"),
        new("Trading stop", "TradingStop", "Off / EntriesOff / FullStop",
            "EntriesOff refuses buys and keeps every sell (stops, take-profits, exits) working; FullStop sends nothing.", "tradingStop"),
        new("Trading stop", "KillSwitch", "true / false", "Legacy emergency stop: true is FullStop.", "killSwitch"),
        new("Trading stop", "DailyLossLimitPct", "% of start-of-day value",
            "The day's loss at which new buys switch off until the next session. 0 = off.", "dailyLossLimitPct"),
        new("Trading stop", "DailyLossLimitPkr", "PKR", "The same as an amount; the first limit reached applies. 0 = off.", "dailyLossLimitPkr"),

        new("Protective stops", "ProtectiveStopAction", "Place / Alert / Ask",
            "What a stop does at its trigger. Place rests it at the broker. Alert and Ask place nothing there and watch the "
            + "price here: Alert tells you and sells nothing; Ask files a sell proposal for you to approve. Needs the "
            + "protection features on.", "protectiveStopAction"),
        new("Protective stops", "ProtectiveStopAskMinutes", "minutes",
            "Ask: how long the sell proposal waits for approval before it lapses with nothing sold."),
        new("Protective stops", "ProtectiveStopPollMinutes", "minutes", "Time between stop passes inside a session."),
        new("Protective stops", "ProtectiveStopLiveCoverage", "Off / Shadow / On",
            "Read coverage from the book order by order, re-placing a stop whose order left it mid-session."),
        new("Protective stops", "ProtectiveStopPropagationSeconds", "seconds",
            "After a placement, how long an order may be missing from the book and still count as covering."),
        new("Protective stops", "ProtectiveStopAbsenceConfirmSeconds", "seconds",
            "How long an order missing with no recorded reason must stay missing before it counts as gone."),
        new("Protective stops", "ProtectiveStopMissedGraceSeconds", "seconds",
            "How long a triggered stop may rest unfilled before it is reported missed (and sold at market if opted in)."),
        new("Protective stops", "ProtectiveStopRealertMinutes", "minutes",
            "Repeat interval for 'stop refused' alerts while the stop stays unplaced. 0 = once a session."),
        new("Protective stops", "ExternalCancelHoldMinutes", "minutes",
            "A stop cancelled outside Stockji (one order, mid-sitting, no halt or break) stays off this long, then comes back."),
        new("Protective stops", "ExternalCancelBurstSeconds", "seconds",
            "Stop orders leaving within this window of each other are the venue's (a halt), never held."),
        new("Protective stops", "ProtectiveStopCatastrophicPercent", "% below the trigger",
            "Default catastrophic level; a position plan may set its own."),
        new("Protective stops", "StopLimitOffsetPct", "% below the trigger",
            "Default distance of a stop-limit's limit below its trigger; a position plan may set its own."),

        new("Exit rules", "ExitRulesAction", "Off / Propose / Act",
            "What a position plan's exit rules do when they fire: propose a sale you approve, or arm it.", "exitRulesAction"),
        new("Exit rules", "AutoRaiseStops", "true / false",
            "Raise the stops you set after each close to the level the position's mode gives, never lower. Off: the level is "
            + "only suggested. The sale at the stop still follows ProtectiveStopAction.", "autoRaiseStops"),
        new("Exit rules", "AutoProtect", "true / false",
            "Give every holding a stop by itself and keep it sized to the holding as shares are bought and sold. Off: stops "
            + "are only suggested on the Protection page, with no notification, and share changes leave them alone.", "autoProtect"),

        new("Exit rules", "CorporateActionStops", "Off / Propose / Act",
            "On an ex-date, propose (or make) the stop adjustment for a dividend or bonus; rights are only flagged."),

        new("Exit rules", "LowerLockQueueEnabled", "true / false",
            "Re-queue a stranded stop at the lower circuit when the stock locks there. Off until the broker confirms."),

        new("Position modes", "TradeMode.InitialStopAtrMultiple", "× ATR14 below entry",
            "TRADE: the stop proposed when a position has none. In either mode, a plan's own Initial stop under the last close is proposed (and set by AutoProtect) instead."),
        new("Position modes", "TradeMode.BreakEvenAtR", "R", "TRADE: the stop is proposed at the entry once the highest close reaches this."),
        new("Position modes", "TradeMode.TrailAtrMultiple", "× ATR14 below the highest close",
            "TRADE: the trail, on settled closes, up-only (applied when AutoRaiseStops is on). A plan's Trail × ATR wins."),
        new("Position modes", "TradeMode.TimeStopWeeks", "weeks",
            "TRADE: no close at +1R within this many weeks is flagged; a plan's own wins. Empty = off."),
        new("Position modes", "TradeMode.RelativeStrengthExit", "true / false", "TRADE: the relative-strength exit against the KSE-100."),
        new("Position modes", "TradeMode.VolumeClimax", "true / false", "TRADE: the volume-climax exit."),
        new("Position modes", "TradeMode.VolumeClimaxDropPct", "% from the previous close", "Volume climax: the fall that can fire it."),
        new("Position modes", "TradeMode.VolumeClimaxAdvMultiple", "× 20-session average volume", "Volume climax: the volume that can fire it."),
        new("Position modes", "TradeMode.VolumeClimaxExitPct", "% of the position", "Volume climax: the share proposed for sale."),
        new("Position modes", "InvestmentMode.CatastrophicBelowHighestWeeklyClosePct", "% below the highest weekly close",
            "INVESTMENT: the first stop, unless the plan sets its own Initial stop (and every raise when InvestmentMode.TrailAtrMultiple is 0)."),
        new("Position modes", "InvestmentMode.TrailAtrMultiple", "× ATR14 below the highest close",
            "INVESTMENT: the trail for a holding that has a stop, up-only (applied when AutoRaiseStops is on). A plan's "
            + "Trail × ATR wins. 0 = the catastrophic level instead."),
        new("Position modes", "StopFallback.BuyRateAtrMultiple", "× ATR14",
            "Fallback proposal for a stopless holding whose mode gives no level under the price: this far below the average buy rate."),
        new("Position modes", "StopFallback.MinAtrBelowClose", "× ATR14",
            "The buy-rate fallback is used only at least this far under the last close; else the percent fallback."),
        new("Position modes", "StopFallback.BelowClosePct", "% below the last close",
            "The last-resort fallback proposal; INVESTMENT: below the lower of the buy rate and the last close."),
        new("Position modes", "StopFallback.MinAtrBelowPrice", "× ATR14",
            "A first stop proposed closer than this to the price (lower of last close and buy rate) is replaced by the fallback; a raise closer than this to the price (lower of last close and newest price) is not applied, and you are told. Also the room a stop worked again after a buy below it must leave. 0 = off."),
        new("Position modes", "InvestmentMode.WeeklyAverageWeeks", "weeks",
            "INVESTMENT: a weekly close below this average proposes an exit (first close below only)."),
        new("Position modes", "InvestmentMode.WeeklyAverageBufferPct", "% below the average",
            "INVESTMENT: how far below that average the weekly close must be to count. 0 = any close below."),

        new("Pre-event", "PreEvent.TradingDaysBefore", "trading days", "How far ahead of an event to propose or alert. 0 = off."),
        new("Pre-event", "PreEvent.TradeTrimPct", "% of the position", "TRADE: the share proposed for sale ahead of the event."),
        new("Pre-event", "PreEvent.TradeTightenStopAtrMultiple", "× ATR14 below the last close",
            "TRADE: the tightened stop proposed ahead of the event, up-only. Empty = the alert asks for it without a number."),
        new("Pre-event", "PreEvent.MacroEventsPath", "path", "The macro calendar (SBP MPS, budget, IMF review), relative to the workspace."),
        new("Pre-event", "PreEvent.IncludeResults", "true / false", "Include held companies' results dates."),

        new("Halts", "MarketHaltHandling", "Off / Shadow / On", "Gate the workers on a detected market halt and its reopen."),
        new("Halts", "HaltIndexSymbol", "index symbol", "The index whose move starts a halt."),
        new("Halts", "HaltIndexMovePercent", "% from previous close", "The index move, either way, that starts a halt."),
        new("Halts", "HaltMaxMinutes", "minutes", "How long a halt may go unconfirmed-ended before it is Unknown."),
        new("Halts", "ReopenBackstopHoldMinutes", "minutes",
            "After a reopen, how long backstops and breached stops wait unless the price is below the catastrophic level."),
        new("Halts", "MarketStatePollSeconds", "seconds", "Time between market-state evaluations inside a session."),

        new("Reconciliation", "RequireReconciliationHealthy", "true / false",
            "Entries need a healthy, recent account read; sells need only a fresh book read."),
        new("Reconciliation", "ReconciliationIntervalSeconds", "seconds", "Time between account reads."),
        new("Reconciliation", "ReconciliationMaxAgeSeconds", "seconds", "How old an account read may be for an entry."),
        new("Reconciliation", "ReduceOnlyBookMaxAgeSeconds", "seconds", "How old the book read behind a sell may be."),

        new("Audit", "LedgerRetentionDays", "days",
            "How long orders, their order events and broker answers, stop order rows and shadow decisions are kept. 0 = forever."),
        new("Audit", "ReconciliationRetentionDays", "days", "How long account snapshots are kept. 0 = forever."),

        new("Dead-man", "Watchdog.HeartbeatUrl", "URL", "Where heartbeats go. Empty = off."),
        new("Dead-man", "Watchdog.IntervalSeconds", "seconds", "Time between heartbeats inside a session."),
        new("Dead-man", "Watchdog.FeedSilentSeconds", "seconds", "No price from any source for this long counts as feed-silent."),
    ];

    /// <summary>The default of one parameter, read from a fresh options object, as text.</summary>
    public static string DefaultOf(ProtectionParameter p) => Text(Read(new TradingAgentOptions(), p.Path));

    /// <summary>
    /// What one parameter is NOW (gap review GAP 3, owner 2026-11-30): the Settings value when its key is set and readable,
    /// else the configured one. <c>FromSettings</c> says which. Display only: every consumer keeps reading its own source.
    /// </summary>
    public static (string Value, bool FromSettings) CurrentOf(ProtectionParameter p, TradingAgentOptions options,
        IReadOnlyDictionary<string, object?>? runtime)
    {
        if (p.RuntimeKey is { } key && runtime is not null && runtime.TryGetValue(key, out var raw)
            && raw is not null && raw.ToString() is { Length: > 0 } set)
            return (raw is bool b ? (b ? "true" : "false") : set, true);
        return (Text(Read(options, p.Path)), false);
    }

    private static object? Read(object root, string path)
    {
        object? value = root;
        foreach (var part in path.Split('.'))
        {
            var property = value?.GetType().GetProperty(part)
                ?? throw new InvalidOperationException($"TradingAgentOptions has no '{path}'.");
            value = property.GetValue(value);
        }
        return value;
    }

    private static string Text(object? value) => value switch
    {
        null => "(empty)",
        string s when s.Length == 0 => "(empty)",
        bool b => b ? "true" : "false",
        IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
        _ => value.ToString() ?? ""
    };

    /// <summary>The generated document.</summary>
    public static string Markdown()
    {
        var md = new StringBuilder();
        md.AppendLine("# Protection parameters");
        md.AppendLine();
        md.AppendLine("Generated from `TradingAgent.Config.ProtectionParameters` — edit the catalog, not this file.");
        md.AppendLine("Each is set under `Plugins:TradingAgent` (appsettings or environment, e.g. `Plugins__TradingAgent__DailyLossLimitPct`).");
        md.AppendLine("Where a Settings key is listed, the value saved in Settings overrides the startup value without a restart.");
        foreach (var group in All.GroupBy(p => p.Group))
        {
            md.AppendLine();
            md.AppendLine($"## {group.Key}");
            md.AppendLine();
            md.AppendLine("| Parameter | Default | Unit | Settings key | Meaning |");
            md.AppendLine("|---|---|---|---|---|");
            foreach (var p in group)
                md.AppendLine($"| `{p.Path}` | `{DefaultOf(p)}` | {p.Unit} | {(p.RuntimeKey is null ? "—" : $"`{p.RuntimeKey}`")} | {p.Meaning} |");
        }
        return md.ToString().Replace("\r\n", "\n");
    }
}
