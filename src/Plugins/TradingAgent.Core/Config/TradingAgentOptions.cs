namespace TradingAgent.Config;

public enum TradingExecutionUniverseSource
{
    AllowedSymbols,
    Watchlist
}

public class TradingAgentOptions
{
    public const string SectionName = "TradingAgent";

    public bool AutoExecute { get; set; } = false;

    // HIGH, MEDIUM, or LOW
    public string MinConfidence { get; set; } = "HIGH";

    // Named model key (from the Models config section) the trading specialist runs on.
    // Leave commented/missing or empty to fall back to the default LLM chat client.
    public string ParserModelKey { get; set; } = "";

    /// <summary>
    /// Specialist memory mode: Shared uses AgentFox memory, Isolated uses a private persistent
    /// trading-agent store, and Disabled turns memory off for the specialist. Default: Shared.
    /// </summary>
    public string MemoryMode { get; set; } = "Shared";

    public int DuplicateWindowMinutes { get; set; } = 60;

    /// <summary>
    /// When a BUY tip also specifies a target ("buy at 50, sell at 55"), automatically place a
    /// take-profit SELL limit order at the target after the BUY succeeds (default true). The follow-up
    /// sell is only attempted when the BUY actually succeeded. Set false to place only the BUY.
    /// </summary>
    public bool AutoPlaceTargetSell { get; set; } = true;

    /// <summary>
    /// How to handle a BUY tip that names a stock with a clear buy intent but gives NO entry price
    /// (e.g. "accumulate on dips"). When true, the entry is resolved from the live market price less
    /// <c>Ahk.DipDiscountPercent</c> and the order is placed (budget-sized). When false (default) the tip
    /// is recognized and logged but NOT executed, so a human can place it manually. Because a
    /// dip-discounted limit rests below market and may not fill, no take-profit SELL is auto-paired for
    /// these orders even when a target is given.
    /// </summary>
    public bool AutoBuyWithoutEntryPrice { get; set; } = false;

    /// <summary>
    /// Refuse an order that supplies no <c>quantity</c>, instead of sizing it from
    /// <c>Ahk.PerStockBudgetPkr</c>. Default false, which keeps budget sizing — a tip naming a stock
    /// but no share count should still be actionable.
    /// </summary>
    /// <remarks>
    /// Turn this ON whenever the caller is expected to state sizes explicitly — live testing, or any
    /// setup driven by a small local model. Observed on 2026-08-18: a model told to place 10 shares
    /// omitted the argument entirely, and budget sizing produced 75 shares (48,750 PKR). Nothing was
    /// violated — that sat inside <c>MaxOrderValuePkr</c> — which is the point: when quantity is
    /// absent the effective ceiling is the BUDGET, not whatever the requester had in mind. With this
    /// enabled the order is refused and the sizing that would have happened is reported, so the
    /// omission surfaces as an error rather than as a much larger position.
    /// </remarks>
    public bool RequireExplicitQuantity { get; set; } = false;

    /// <summary>
    /// When a paired take-profit SELL can't be placed immediately (its BUY limit hasn't filled yet, so the
    /// account shows no shares — "insufficient exposure"), persist it and retry in the background until the
    /// broker accepts it. Default true. Only transient failures are queued; a permanent rejection is not.
    /// </summary>
    public bool RetryFailedTakeProfit { get; set; } = true;

    /// <summary>Minutes between take-profit retry attempts (only while the market is open). Default 10.</summary>
    public int TakeProfitRetryIntervalMinutes { get; set; } = 10;

    /// <summary>
    /// Minutes between protective-stop passes — confirming entry fills and re-placing native stops
    /// (only while the market is open, and only while a stop is open). Default 1, clamped to 1..60.
    ///
    /// <para>
    /// Each pass reads holdings and the outstanding book. On the browser-driven adapter those reads drive the
    /// real browser and serialise against order submission, so a slower cadence there trades confirmation
    /// speed for fewer page scrapes.
    /// </para>
    ///
    /// <para>
    /// Three minutes (owner, 2026-11-29: kept at three rather than the one minute tried on 2026-11-28). The pass is
    /// also what notices a stop that left the book mid-session — a halt cancels every resting order — but a cancel
    /// or rejection event already asks for a pass at once (premium OrderEventRouter), so the timer is the fallback.
    /// One pass is one account snapshot (five broker reads on TradeCast); it reads nothing at all when no stop is
    /// open, or outside a session.
    /// </para>
    /// </summary>
    public int ProtectiveStopPollMinutes { get; set; } = 3;

    /// <summary>
    /// Seconds after a placement during which a stop's order counts as covering even though the book does not
    /// list it yet — the book lags the activity log. Default 60.
    /// </summary>
    public int ProtectiveStopPropagationSeconds { get; set; } = 60;

    /// <summary>
    /// Whether a stop's coverage is read from the book order by order (and a stop whose order left the book
    /// mid-session — a halt, a cancel at the broker's own app — is re-placed the same session), or from the ledger's
    /// "placed today" as before. <see cref="RuleRollout.Shadow"/> by default: the old rule acts, the new one is
    /// evaluated beside it and every disagreement is logged, until the owner has reviewed several live sessions and
    /// switches it On (owner, 2026-11-28). See <see cref="RuleRollout"/>.
    /// </summary>
    public RuleRollout ProtectiveStopLiveCoverage { get; set; } = RuleRollout.Shadow;

    /// <summary>
    /// Whether a detected market-wide halt gates the order-sending workers: nothing is attempted while halted (so no
    /// refusal backoff is spent), stops are re-placed on the reopen where the price is still above them, and local
    /// backstops wait <see cref="ReopenBackstopHoldMinutes"/> unless the price is below the catastrophic level.
    /// <see cref="RuleRollout.Shadow"/> by default: halts are detected and logged, nothing is gated, nobody is
    /// alerted, until the owner has reviewed several live sessions (owner, 2026-11-28).
    /// </summary>
    public RuleRollout MarketHaltHandling { get; set; } = RuleRollout.Shadow;

    /// <summary>The index whose move starts a halt. PSX halts on the KSE-30 (owner, 2026-11-28). Default KSE30.</summary>
    public string HaltIndexSymbol { get; set; } = "KSE30";

    /// <summary>The move from yesterday's close, in percent either way, that starts a halt. Default 5.</summary>
    public decimal HaltIndexMovePercent { get; set; } = 5m;

    /// <summary>
    /// Minutes a halt may go unconfirmed-ended before the phase becomes Unknown and the workers act normally, with an
    /// alert. Default 90 (PSX resumes after about an hour, owner 2026-11-28).
    /// </summary>
    public int HaltMaxMinutes { get; set; } = 90;

    /// <summary>
    /// Minutes after a reopen during which local backstops hold fire unless the price is below the catastrophic
    /// level, and native stops already breached are not re-armed (owner Q2a). Default 10.
    /// </summary>
    public int ReopenBackstopHoldMinutes { get; set; } = 10;

    /// <summary>
    /// How far below a stop's trigger its catastrophic level sits, in percent: the price at which the reopen hold no
    /// longer applies. Default 5 — the owner's "trigger × 0.95" (2026-11-28). Per position once position plans exist.
    /// </summary>
    public decimal ProtectiveStopCatastrophicPercent { get; set; } = 5m;

    /// <summary>
    /// How far below its trigger a protective stop's limit sits, in percent, when a position plan does not say. Default
    /// 1 — the 0.99 that was hard-coded before. Read by the stop-raising rules in step 10.
    /// </summary>
    public decimal StopLimitOffsetPct { get; set; } = 1m;

    /// <summary>
    /// What a position plan's exit rules (closing price, gap, time stop, relative strength) do when they fire: Off,
    /// Propose (a trade proposal a person approves) or Act (an armed SELL). Propose by default for every account (owner,
    /// 2026-11-28); the Settings value <c>exitRulesAction</c> opts a user in to Act.
    /// </summary>
    public TradingAgent.Watchlist.ExitRuleAction ExitRulesAction { get; set; } = TradingAgent.Watchlist.ExitRuleAction.Propose;

    /// <summary>
    /// Move protective stops up by themselves after each close (owner, 2026-12-01: "let things be managed without me"),
    /// to the level the position's mode gives — TRADE: break-even and a <see cref="TradeModeOptions.TrailAtrMultiple"/> ×
    /// ATR trail; INVESTMENT: a <see cref="InvestmentModeOptions.TrailAtrMultiple"/> × ATR trail — never down. Only stops
    /// a person set (a strategy's stops follow its own exit plan, and a self-trailing stop raises itself). This reverses
    /// the 2026-11-28 rule that stop advice was proposal-only; the SALE at a stop still follows
    /// <see cref="ProtectiveStopAction"/>, so with Ask nothing is sold without approval. Default on; Settings
    /// <c>autoRaiseStops</c> turns it off, and the advice is then only told, as before.
    /// </summary>
    public bool AutoRaiseStops { get; set; } = true;

    /// <summary>
    /// Give every holding a stop by itself, and keep it sized to the holding (owner, 2026-12-02: "by default add/adjust
    /// protection on stock share changes"). A holding nothing protects gets the stop the coverage watch would suggest; a
    /// buy grows that stop to cover the new shares, a sale shrinks it, at the same level. Off, nothing changes on a share
    /// change and a stop is only suggested, on the Protection page and with no notification (owner, 2026-12-27). This reverses the 2026-12-01 rule that a first stop waits for the
    /// owner's approval; what happens AT the stop still follows <see cref="ProtectiveStopAction"/>, so with Ask nothing is
    /// sold without approval. A stock whose plan says <see cref="TradingAgent.Watchlist.PositionPlan.AutoProtect"/> false is
    /// left alone. Default on; Settings <c>autoProtect</c> (the Protection page's "Protect: All / None") switches it.
    /// </summary>
    public bool AutoProtect { get; set; } = true;

    /// <summary>
    /// The protection work users see — its UI, alerts and proposals (<see cref="ProtectionFeatures"/>). Off by default
    /// (owner, 2026-11-29): switched on per account (Settings <c>protectionFeatures</c>) to evaluate on one hosted
    /// account before anyone else gets it. The order-pipeline safety fixes are not behind it.
    /// </summary>
    public bool ProtectionFeaturesEnabled { get; set; }

    /// <summary>
    /// What happens to a protective stop on its stock's ex-date (dividend, bonus): Off, Propose (an alert with the
    /// adjusted levels, applied when the owner confirms) or Act (the stop is moved, recorded as authorised by the
    /// corporate action). Propose by default for every account (owner, 2026-11-28). Rights issues are only flagged.
    /// </summary>
    public TradingAgent.Watchlist.ExitRuleAction CorporateActionStops { get; set; } = TradingAgent.Watchlist.ExitRuleAction.Propose;

    /// <summary>
    /// Re-queue a stranded stop as a sell AT the lower circuit when its stock locks there (position plans opt in per
    /// stock). OFF until the broker confirms such a sell is accepted and queued during a lock (owner, 2026-11-28); while
    /// off, an opted-in plan only writes what it would have done to the decision log.
    /// </summary>
    public bool LowerLockQueueEnabled { get; set; }

    /// <summary>Seconds between market-state evaluations inside a session. Default 15.</summary>
    public int MarketStatePollSeconds { get; set; } = 15;

    /// <summary>
    /// The day's mark-to-market loss, as a percent of the start-of-day value, at which new BUYS are switched off until
    /// the next session (DailyLossGuard). Stops and sells keep working. Default 0 (off). The
    /// Settings value <c>dailyLossLimitPct</c> overrides it.
    /// </summary>
    public decimal DailyLossLimitPct { get; set; } = 0m;

    /// <summary>The same in PKR; whichever limit is reached first trips. Default 0 = off.</summary>
    public decimal DailyLossLimitPkr { get; set; } = 0m;

    /// <summary>The dead-man's heartbeat to the fleet watchdog (plan step 7). Off unless a URL is set.</summary>
    public WatchdogOptions Watchdog { get; set; } = new();

    /// <summary>What a TRADE position's rules use (plan step 11; owner values 2026-11-28). Proposals and alerts only.</summary>
    public TradeModeOptions TradeMode { get; set; } = new();

    /// <summary>What an INVESTMENT position's rules use (plan step 11; owner values 2026-11-28). Proposals and alerts only.</summary>
    public InvestmentModeOptions InvestmentMode { get; set; } = new();

    /// <summary>The stop proposed for a holding with no stop when its mode's own rule gives no level below the price.</summary>
    public StopFallbackOptions StopFallback { get; set; } = new();

    /// <summary>Proposals and alerts ahead of macro events and results (plan step 11).</summary>
    public PreEventOptions PreEvent { get; set; } = new();

    /// <summary>
    /// Seconds between the first snapshot that misses a stop's order with no recorded reason (no cancel, no trade)
    /// and the later one that may conclude it is gone and re-place it. An order the activity log records as
    /// cancelled needs no wait. Default 60.
    /// </summary>
    public int ProtectiveStopAbsenceConfirmSeconds { get; set; } = 60;

    /// <summary>
    /// Minutes between repeat alerts while a protective stop the broker refused is still not placed. The first
    /// refusal alerts at once. Default 15. 0 means alert once per session, the behaviour before 2026-11-28.
    /// </summary>
    public int ProtectiveStopRealertMinutes { get; set; } = 15;

    /// <summary>
    /// What a protective stop does at its trigger, agent-wide (<see cref="ProtectiveStopAction"/>, owner 2026-11-30).
    /// Place (the default) rests it at the broker. Alert and Ask place nothing at the broker and watch the price here:
    /// Alert tells the owner, Ask files a sell proposal. Only with <see cref="ProtectionFeaturesEnabled"/>; Settings
    /// <c>protectiveStopAction</c> overrides it without a restart. A stop already resting at the broker when this is
    /// changed rests until it is cancelled or the session ends.
    /// </summary>
    public ProtectiveStopAction ProtectiveStopAction { get; set; } = ProtectiveStopAction.Place;

    /// <summary>
    /// With <see cref="ProtectiveStopAction"/> Ask: how long the sell proposal waits for approval before it lapses with
    /// nothing sold. Default 15 minutes (owner, 2026-11-30).
    /// </summary>
    public int ProtectiveStopAskMinutes { get; set; } = 15;

    /// <summary>
    /// Minutes a protective stop is kept off the book after its order was cancelled outside Stockji — one order, during
    /// the sitting, not in a halt, the Friday break or a burst (TradingAgent.Watchlist.ExternalCancels) — so the owner
    /// can sell by hand without the stop coming straight back and the broker refusing the sale. Then it is put back
    /// over whatever is still held. Default 15 (owner, 2026-11-29). Acts only with live coverage On.
    /// </summary>
    public int ExternalCancelHoldMinutes { get; set; } = 15;

    /// <summary>
    /// Stop orders leaving the book within this many seconds of one another are the venue clearing them (a halt), not
    /// the owner cancelling one: never held. Default 60.
    /// </summary>
    public int ExternalCancelBurstSeconds { get; set; } = 60;

    /// <summary>How often active good-until-expiry order intents reconcile their DAY orders.</summary>
    public int PersistentOrderPollSeconds { get; set; } = 60;

    /// <summary>
    /// How long a protective stop may sit TRIGGERED but unfilled before it is treated as missed — the
    /// price having fallen through its limit. Every stop is reported at that point; one with
    /// <c>SellAtMarketIfMissed</c> set is then cancelled and sold at market.
    ///
    /// <para>
    /// A grace rather than zero, because a triggered stop-limit can rest for a moment before a bid
    /// appears at its limit, and selling at market in that moment would give up the price the limit
    /// was there to protect. Two minutes is a prior, not a measurement. The stop worker only looks on
    /// its own passes, so in practice the wait is at least this and at most this plus one interval.
    /// </para>
    /// </summary>
    public int ProtectiveStopMissedGraceSeconds { get; set; } = 120;

    /// <summary>
    /// Seconds an approval intent stays valid between validation and broker submission
    /// (ApprovalRequired mode). Expired intents are rejected and need re-approval. Default 120,
    /// floored at 10.
    /// </summary>
    public int ApprovalIntentTtlSeconds { get; set; } = 120;

    /// <summary>
    /// Maximum take-profit retry attempts before giving up (logged). At the default 10-min interval, 36
    /// attempts ≈ one full trading session. Attempts accrue only while the market is open.
    /// </summary>
    public int TakeProfitRetryMaxAttempts { get; set; } = 36;

    /// <summary>
    /// Operational mode for the deterministic trading manager. Supported values are Disabled,
    /// Paper, Shadow, ApprovalRequired, and BoundedAuto. The legacy AutoExecute switch is still
    /// honoured as an additional hard off-switch; both controls must allow execution.
    /// </summary>
    public string ExecutionMode { get; set; } = "Disabled";

    /// <summary>SQLite database path used by the operational trading ledger.</summary>
    public string DatabasePath { get; set; } = "trading/trading.db";

    /// <summary>
    /// Explicit PSX holidays in yyyy-MM-dd form. The calendar fails closed for an invalid entry.
    /// Keep this list current until an authoritative calendar feed is configured.
    /// </summary>
    public List<string> MarketHolidays { get; set; } = [];

    /// <summary>
    /// Date-specific market overrides for holidays, Ramadan timings, and emergency schedule changes.
    /// </summary>
    public List<MarketSessionOverride> MarketSessionOverrides { get; set; } = [];

    /// <summary>
    /// Reject execution when calendar configuration contains an invalid date or time range.
    /// </summary>
    public bool FailClosedOnCalendarError { get; set; } = true;

    /// <summary>Require signed WhatsApp bridge webhooks by default.</summary>
    public bool RequireSignedWebhooks { get; set; } = true;

    /// <summary>
    /// Legacy emergency stop: true means <see cref="TradingStopMode.FullStop"/>. Kept so every saved
    /// configuration keeps its meaning; new code reads <see cref="TradingPolicySnapshot.TradingStop"/>.
    /// </summary>
    public bool KillSwitch { get; set; }

    /// <summary>
    /// The startup trading stop. <see cref="TradingStopMode.EntriesOff"/> refuses BUYs and keeps every
    /// position-reducing SELL — protective stops included — working. The runtime <c>tradingStop</c> key
    /// overrides it without a restart. See <see cref="TradingStopMode"/>.
    /// </summary>
    public TradingStopMode TradingStop { get; set; } = TradingStopMode.Off;

    /// <summary>Configured execution universe when <see cref="ExecutionUniverseSource"/> is AllowedSymbols.</summary>
    public List<string> AllowedSymbols { get; set; } = [];

    /// <summary>
    /// Selects the authoritative execution universe. AllowedSymbols preserves the configuration-only
    /// default; Watchlist makes the editable watchlist the set that may pass risk validation.
    /// </summary>
    public TradingExecutionUniverseSource ExecutionUniverseSource { get; set; } =
        TradingExecutionUniverseSource.AllowedSymbols;

    /// <summary>Fail closed when the selected execution universe is empty (recommended).</summary>
    public bool RequireConfiguredSymbols { get; set; } = true;

    /// <summary>
    /// Symbols you operate BY HAND: automation may not originate an order for them, and you still can.
    ///
    /// <para>
    /// This is the deny list <see cref="AllowedSymbols"/> cannot express. That list answers "may this
    /// order exist at all" and every path crosses it, so removing a symbol from it does not make the
    /// symbol manual — it makes it untradable, including from the dashboard. What is wanted for a name
    /// you intend to hand-manage is the orthogonal question: "may a ROBOT originate this order". So the
    /// check deliberately does NOT live in <see cref="Risk.TradingRiskEngine"/>; it lives at the
    /// automation boundary (<see cref="Manager.TradingManager"/> and <see cref="Manager.ApprovalGate"/>),
    /// which is the only place the two questions can have different answers.
    /// </para>
    ///
    /// <para>
    /// A manual-only symbol is still charted, scanned, alerted on, and archived exactly as before —
    /// muting it is what <c>alerts_enabled</c> is for. What it loses is AUTOMATED ORIGINATION: a
    /// strategy pass will not enter, exit, pyramid or raise a stop on it, and the agent's order tools
    /// decline it. Nothing decides to trade these names for you; that is the whole point of the flag,
    /// and is why it is not the default.
    /// </para>
    ///
    /// <para>
    /// <b>It does not disable the operator's own orders, including the ones that fire while nobody is
    /// watching.</b> An armed order the operator armed by hand, the protective stop they attached to
    /// it, and the persistent day-order lifecycle re-placing what they asked to keep working are all
    /// their instruction, written in advance — refusing those turned "I manage this name myself" into
    /// "I may not use armed orders on this name", which is a hurdle rather than a safeguard. The
    /// carrier of that distinction is <c>ExecutionAuthorization.OperatorOriginated</c>, claimed by the
    /// arming path and stored with the order; a caller that does not claim it is treated as automation
    /// and refused.
    /// </para>
    ///
    /// <para>
    /// The effective deny set is this list UNION every watchlist entry with automation switched off
    /// (see <see cref="Watchlist.MonitoredUniverse.ManualOnlyAsync"/>). Config is the durable floor —
    /// it cannot be edited away over the web API — while the per-symbol watchlist toggle is for
    /// day-to-day changes. Both only ever NARROW what automation may do, which is why a runtime-editable
    /// entry is safe here when one would not be for <see cref="AllowedSymbols"/>.
    /// </para>
    /// </summary>
    public List<string> ManualOnlySymbols { get; set; } = [];

    public int MaxOrdersPerBatch { get; set; } = 10;
    public decimal MaxBatchValuePkr { get; set; } = 1_000_000m;

    /// <summary>Block ApprovalRequired and BoundedAuto unless broker reconciliation is healthy.</summary>
    public bool RequireReconciliationHealthy { get; set; } = true;

    public int ReconciliationIntervalSeconds { get; set; } = 60;
    public int ReconciliationMaxAgeSeconds { get; set; } = 180;

    /// <summary>
    /// With <see cref="RequireReconciliationHealthy"/> on, how old the broker book read behind a sell-only order may
    /// be. Sells are not held to the full reconciliation gate (owner Q4, 2026-11-28) — only to a fresh book. Default 60.
    /// </summary>
    public int ReduceOnlyBookMaxAgeSeconds { get; set; } = 60;

    // ── Ledger retention ──────────────────────────────────────────────────────
    // Until 2026-09-06 neither of these tables had a retention rule or anything that swept them.
    // trade_proposals and watchlist_alerts did; trading_executions, trading_order_events,
    // broker_orders, fills and reconciliation_runs grew without bound.

    /// <summary>
    /// Days to keep TERMINAL executions and everything hanging off them — order events, broker
    /// orders and fills. 0 disables the sweep.
    ///
    /// <para>
    /// Executions still <c>submitting</c> or <c>unknown</c> are never aged out whatever this says:
    /// an unresolved broker outcome is the row a human most needs, and deleting it on a timer would
    /// discard the evidence the ledger exists to hold.
    /// </para>
    ///
    /// <para>
    /// <b>An OPEN CAMPAIGN OUTRANKS this value; it is a floor on cleanup, not a cap on how long a
    /// campaign may run.</b> <c>PruneExecutionsAsync</c> pulls its own cutoff back to the earliest
    /// open campaign's start, so a campaign held for a year keeps every fill it will need at close
    /// however short this is set. Owner's decision, 2026-09-06: functionality is not compromised to
    /// hold a retention period.
    /// </para>
    ///
    /// <para>
    /// The reason it matters: premium's <c>ComputeRealisedAsync</c> reads fills back to
    /// <c>campaign.StartedUtc</c> with no bound of its own, so a missing opening fill does not
    /// error — it produces a realised figure computed from the surviving leg alone, which is then
    /// kept in <c>automation_outcome_daily</c> for 1095 days. The floor removes that failure rather
    /// than documenting it, and errs the safe way: retention takes longer to bite, never that data
    /// goes missing.
    /// </para>
    ///
    /// <para>
    /// 400 since 2026-11-28 (was 14; owner's R6: a full audit log of at least a year). The ledger and its order events are
    /// the durable record of every request, its reason and the broker's answer; they grow with trading, not with time,
    /// so a year of them is small. The protective-stop order rows and the shadow decision log follow this retention.
    /// </para>
    /// </summary>
    public int LedgerRetentionDays { get; set; } = 400;

    /// <summary>
    /// Days to keep reconciliation snapshots. 0 disables the sweep.
    ///
    /// <para>
    /// The only table here that grows independently of trading: one row per
    /// <see cref="ReconciliationIntervalSeconds"/>, so 1,440 a day at the default, of which only
    /// the newest is ever read. 30 since 2026-11-28 (was 14), so a month of "what did the broker show" survives an
    /// audit of a disputed day; it is the one table where a longer window costs real space.
    /// </para>
    /// </summary>
    public int ReconciliationRetentionDays { get; set; } = 30;

    /// <summary>
    /// Days to keep armed orders that have reached a terminal state — fired, cancelled, expired or
    /// failed. 0 disables the sweep.
    ///
    /// <para>
    /// ARMED rows are never swept at any age: an armed order is a standing instruction, and expiring
    /// one on a retention timer would silently cancel something the operator is relying on. That
    /// matters more since orders can carry an activation date and legitimately sit armed for months
    /// before they are due — see <c>ArmedOrder.ActiveFromUtc</c>. The lifecycle already ends an armed
    /// order by its own expiry, and a terminal row is history.
    /// </para>
    ///
    /// <para>
    /// Longer than the ledger default because this is the record of what the operator ASKED for,
    /// which is what a review of an unexpected fill starts from, and one row per instruction is a far
    /// smaller footprint than the ledger's per-event rows.
    /// </para>
    /// </summary>
    public int ArmedOrderRetentionDays { get; set; } = 90;

    // ── Execution alerts ──────────────────────────────────────────────────────

    /// <summary>
    /// Broadcast an alert to every connected messaging channel whenever an execution completes —
    /// accepted, failed, or unknown. Covers every path into the broker (manual tool calls, armed
    /// orders, take-profit retries, protective stops), because they all run through
    /// <c>TradingManager.ExecuteGroupsAsync</c>. Default true.
    /// </summary>
    public bool NotifyOnExecution { get; set; } = true;

    /// <summary>
    /// Include Paper/Shadow executions in those alerts. Default false: in those modes nothing
    /// reaches the broker, and alerting on every simulated fill trains you to ignore the channel.
    /// </summary>
    public bool NotifyOnSimulatedExecution { get; set; } = false;

    // ── Stock research (research_stock tool) ──────────────────────────────────

    /// <summary>Base URL of the official PSX data portal used for quotes and price history.</summary>
    public string PsxDataBaseUrl { get; set; } = "https://dps.psx.com.pk";

    // ── Investor flows (FIPI/LIPI) ────────────────────────────────────────────

    /// <summary>
    /// Read NCCPL's daily investor flows (FIPI/LIPI: who bought and sold, by investor type and by
    /// sector) through <see cref="InvestorFlowsBaseUrl"/>. Default true. Display only: nothing
    /// trades on it. See docs/investor-flows.md.
    /// </summary>
    public bool InvestorFlowsEnabled { get; set; } = true;

    /// <summary>
    /// Where the FIPI/LIPI tables are asked for: SCS Trade's page methods
    /// (<c>{base}/FIPILIPI.aspx/loadfipisector</c> and friends). A hosting machine points every agent
    /// at its shared cache instead, so the site sees one client however many agents run.
    /// </summary>
    public string InvestorFlowsBaseUrl { get; set; } = "https://scstrade.com";

    /// <summary>
    /// Days after its date that a stored FIPI/LIPI day's copy must have been fetched for the day to be SETTLED: immutable and
    /// never fetched again. Until then a day asked for is fetched again (every 30 minutes within three days of today, every
    /// 12 hours after) and once more as soon as it can settle, so the copy kept for good is always one taken after the revision
    /// window. Default 7: a day's figures come out the same evening, and the one repeat measured (3 Dec 2026) was still served
    /// twelve days later, so a longer window buys no corrections. See docs/investor-flows.md, "Settled days".
    /// </summary>
    public int InvestorFlowsSettledAfterDays { get; set; } = 7;

    /// <summary>
    /// Also pull recent company and market headlines (Google News RSS, keyless) into the research
    /// evidence. Disable to research from PSX price data only (e.g. no outbound internet policy).
    /// </summary>
    public bool ResearchNewsEnabled { get; set; } = true;

    /// <summary>Maximum headlines per news query fed to the research assessment. Default 8.</summary>
    public int ResearchHeadlineCount { get; set; } = 8;

    /// <summary>Expose the configured provider-backed read-only web research tool to the specialist.</summary>
    public bool ResearchWebEnabled { get; set; } = true;

    /// <summary>Maximum provider results returned by the specialist web research tool.</summary>
    public int ResearchWebMaxResults { get; set; } = 5;

    /// <summary>Provider search depth. Supported values are basic and advanced.</summary>
    public string ResearchWebSearchDepth { get; set; } = "basic";

    /// <summary>Maximum characters retained from each external result snippet.</summary>
    public int ResearchWebMaxContentCharacters { get; set; } = 4000;

    /// <summary>
    /// Wall-clock budget for a single trading-agent turn (specialist lane timeout). A turn can chain
    /// AHK browser automation (get_portfolio) with PSX/news fetches and an LLM verdict across several
    /// tool-call iterations, which routinely exceeds the platform's 300s specialist default. Default 600.
    /// </summary>
    public int SpecialistTimeoutSeconds { get; set; } = 600;

    /// <summary>
    /// Candle-based technical scanning (scan_watchlist / analyze_candles) and the support/resistance
    /// thresholds that turn a candle series into a buy-at-support or sell-at-resistance setup.
    /// </summary>
    public TradingScanOptions Scan { get; set; } = new();

    /// <summary>
    /// The user-editable monitoring universe. Every value here has a working default, so the watchlist
    /// needs no configuration to function.
    /// </summary>
    public TradingWatchlistOptions Watchlist { get; set; } = new();

    /// <summary>
    /// Continuous trend/level monitoring of the watchlist. Ready to run as configured — the defaults
    /// are chosen to alert on real transitions without flooding, and nothing here can place an order.
    /// </summary>
    public TradingMonitorOptions Monitor { get; set; } = new();

    /// <summary>Lifecycle of persisted trade proposals — the signal inbox.</summary>
    public TradingProposalOptions Proposals { get; set; } = new();

    /// <summary>
    /// When an order needs a human confirmation, and when it may be pre-authorised. Defaults to
    /// <c>Always</c>, so nothing changes for an existing install until this is deliberately relaxed.
    /// </summary>
    public TradingApprovalOptions Approval { get; set; } = new();
}

/// <summary>
/// Approval policy for order submission.
///
/// <para>
/// This layer decides only whether a HUMAN CONFIRMATION is required. It can never bypass the risk
/// engine: the kill switch, selected execution universe, the market calendar,
/// reconciliation health and the value caps apply to a pre-approved order exactly as they do to a
/// confirmed one. Every auto-redeemed approval records WHICH rule redeemed it, so a bypassed order is
/// as traceable as one someone clicked.
/// </para>
/// </summary>
public sealed class TradingApprovalOptions
{
    /// <summary>
    /// <c>Always</c> (default) — every order needs a fresh confirmation.
    /// <c>Auto</c> — orders matching every cap in <see cref="Auto"/> proceed without a prompt;
    /// anything outside them still prompts.
    /// <c>Window</c> — prompting is suspended for a bounded, explicitly opened window (see
    /// <see cref="Window"/>).
    ///
    /// <para>
    /// Note this is only consulted when <see cref="TradingAgentOptions.ExecutionMode"/> is
    /// <c>ApprovalRequired</c>. <c>BoundedAuto</c> already authorises unattended execution by
    /// definition, so approval mode does not gate it — the risk engine's limits do.
    /// </para>
    ///
    /// <para>
    /// The value was originally <c>Armed</c>, which collided badly with an "armed order" (an order
    /// waiting on a trigger) and led to exactly the question you would expect: does armed mean
    /// auto-execute? They are orthogonal — a trigger says WHEN, this says WHETHER a human must confirm —
    /// so the window mode is named for what it is.
    /// </para>
    /// </summary>
    public string Mode { get; set; } = "Always";

    public AutoApprovalOptions Auto { get; set; } = new();

    /// <summary>The time-boxed window used by <c>Window</c> mode.</summary>
    public ApprovalWindowOptions Window { get; set; } = new();
}

/// <summary>Caps that define a pre-approved order. ALL of them must hold, or the order still prompts.</summary>
public sealed class AutoApprovalOptions
{
    /// <summary>Largest order value that may skip confirmation.</summary>
    public decimal MaxOrderValuePkr { get; set; } = 25_000m;

    /// <summary>Cap on auto-approved orders per session, so a bad day cannot compound silently.</summary>
    public int MaxOrdersPerSession { get; set; } = 5;

    /// <summary>
    /// Sides eligible for auto-approval. Includes BUY as well as SELL by operator decision — worth
    /// knowing that an auto-approved entry OPENS risk while an auto-approved exit only closes it, so
    /// <see cref="MaxOrderValuePkr"/> and <see cref="MaxOrdersPerSession"/> are the real guardrails
    /// here rather than the side filter. Narrow to ["SELL"] for exits-only.
    /// </summary>
    public List<string> Sides { get; set; } = ["BUY", "SELL"];

    /// <summary>Symbols eligible; empty means any TRADABLE symbol (AllowedSymbols still applies).</summary>
    public List<string> Symbols { get; set; } = [];

    /// <summary>
    /// Only auto-approve an order originating from an alert of at least this severity. Blank allows
    /// ad-hoc orders too. Requiring an alert means a pre-approved order always has a recorded,
    /// deterministic reason behind it.
    /// </summary>
    public string MinAlertSeverity { get; set; } = "High";

    /// <summary>Never auto-approve while the market is closed.</summary>
    public bool RequireMarketOpen { get; set; } = true;
}

/// <summary>A sudo-style window during which confirmation is not requested.</summary>
public sealed class ApprovalWindowOptions
{
    /// <summary>Minutes granted when no explicit duration is asked for.</summary>
    public int DefaultMinutes { get; set; } = 30;

    /// <summary>Upper bound on any single arming request.</summary>
    public int MaxMinutes { get; set; } = 120;

    /// <summary>
    /// Disarm as soon as the market closes, on top of the window expiring. Combined with the automatic
    /// disarm on kill-switch activation and on restart, an armed window cannot outlive the session it
    /// was granted for.
    /// </summary>
    public bool DisarmAtMarketClose { get; set; } = true;
}

/// <summary>
/// Ageing rules for the proposal queue. A proposal is a plan priced at a moment; these settle how long
/// that plan stays actionable, so the queue cannot grow without bound and cannot offer a stale price as
/// though it were current.
/// </summary>
public sealed class TradingProposalOptions
{
    /// <summary>
    /// Hours a proposal stays actionable before it is expired. Default 24 — a tip parsed overnight is
    /// reasonable to act on in the morning, but not days later.
    /// </summary>
    public int TtlHours { get; set; } = 24;

    /// <summary>
    /// Expire a proposal once the live price has moved more than this percent from its stated entry.
    /// Default 3. A stale price is not a tradable plan, and offering one invites acting on a level that
    /// no longer exists. Set 0 to disable drift-based expiry and rely on the TTL alone.
    /// </summary>
    public decimal InvalidateOnDriftPercent { get; set; } = 3m;

    /// <summary>
    /// Days a TERMINAL proposal is retained before pruning. Open proposals are never pruned. Default 90.
    /// </summary>
    public int RetentionDays { get; set; } = 90;
}

/// <summary>
/// Settings for the background watchlist monitor. It only ever raises alerts: execution stays behind
/// <see cref="TradingAgentOptions.ExecutionMode"/>, the risk engine, and the kill switch.
/// </summary>
public sealed class TradingMonitorOptions
{
    /// <summary>Run the monitor at all. On by default; the watchlist is not much use unwatched.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>
    /// Seconds between passes while the market is open (clamped 30–3600). A pass costs ONE market-wide
    /// request regardless of how many symbols are watched, so running at the clamp floor is cheap; the
    /// limit on going faster is the portal's patience, not ours. The one per-symbol cost in a pass —
    /// AHL's daily candles — is cached for <see cref="AhlAnalyticsConfig.DailyCandleCacheMinutes"/>
    /// (hours, not seconds), so quadrupling the pass rate does not quadruple that traffic either.
    /// </summary>
    public int IntervalSeconds { get; set; } = 30;

    /// <summary>
    /// How long a condition must hold before it becomes an alert, expressed as passes: the requirement
    /// is <c>(this - 1) x <see cref="IntervalSeconds"/></c> of continuous persistence. On the defaults
    /// that is 30 seconds. 1 fires immediately and will flicker when price sits on a level; 2 is the
    /// smallest value that filters that.
    ///
    /// <para>
    /// It is converted to a DURATION rather than counted in passes, because passes stopped being evenly
    /// spaced once a live price tick could ask for one immediately. Counting them meant two rapid passes
    /// confirmed an alert on seconds of evidence instead of the interval it was configured for — see
    /// <c>SymbolMonitorState.HeldSince</c>. Raising the interval therefore still lengthens the
    /// confirmation window, exactly as it did before.
    ///
    /// <para>
    /// <b>Nothing in THIS repository asks for a pass early.</b> Core is purely interval-polled: the
    /// quote book raises no arrival event and nothing subscribes to one, so on a core-only deployment
    /// passes are exactly <see cref="IntervalSeconds"/> apart and pass-counting would have been safe.
    /// The uneven spacing comes from an edition that supplies the missing half — a tick watcher calling
    /// <c>RunPassAsync</c>. Measuring the hold in time is what makes core correct under BOTH, rather
    /// than correct only while nobody nudges it.
    /// </para>
    /// </para>
    /// </summary>
    public int ConfirmPasses { get; set; } = 2;

    /// <summary>
    /// How far past a level a close must be to count as breaking it, in percent. A wick through a
    /// level is noise, and reporting it as a break is how an alert feed loses its reader.
    /// </summary>
    public decimal BreakBufferPercent { get; set; } = 0.5m;

    /// <summary>
    /// Volume (as a multiple of the 30-bar average) required before a break is called confirmed. A
    /// break on thin volume is frequently retraced. Set 0 to accept any volume.
    /// </summary>
    public decimal VolumeConfirmRatio { get; set; } = 1.3m;

    /// <summary>
    /// Minutes before the same symbol + kind + level may alert again. 0 means "the rest of the
    /// session", which is the usual intent: one situation, one alert.
    /// </summary>
    public int CooldownMinutes { get; set; } = 0;

    /// <summary>
    /// Upper bound on alerts raised in a single pass. A circuit breaker for a market-wide move, where
    /// every symbol would otherwise fire at once; the excess is logged, naming each alert it dropped,
    /// rather than reported as a bare count nobody can act on.
    ///
    /// <para>
    /// <b>Raised from 25 to 100 on 2026-09-11.</b> 25 was below an ordinary market-open pass, not
    /// above it: MEASURED that morning at 09:17:09, the open pass detected 45 alerts and 20 of them —
    /// nearly half — were dropped. A circuit breaker that trips on the busiest normal pass of the day
    /// is not protecting against a storm, it is censoring the open. 100 leaves real headroom on a
    /// watchlist of this size while still bounding a genuinely market-wide move.
    /// </para>
    /// </summary>
    public int MaxAlertsPerPass { get; set; } = 100;

    /// <summary>
    /// Run one settle pass after the close, on top of the in-session cadence, so the day's final bars
    /// are analyzed once they are settled rather than only mid-session.
    /// </summary>
    public bool RunAfterClose { get; set; } = true;

    /// <summary>
    /// Days of alert history retained. Older rows are pruned so the table has a ceiling; the ledger's
    /// own audit trail is unaffected.
    /// </summary>
    public int RetentionDays { get; set; } = 90;
}

/// <summary>
/// Settings for the editable watchlist. It is always monitored and may also be the execution universe
/// when <see cref="TradingAgentOptions.ExecutionUniverseSource"/> selects it.
/// </summary>
public sealed class TradingWatchlistOptions
{
    /// <summary>
    /// Prefill the watchlist from <see cref="TradingAgentOptions.AllowedSymbols"/> the first time it is
    /// used, so a new install starts with the configured universe rather than an empty page. Applies
    /// once; afterwards the watchlist is the user's, and a changed allow-list is reported rather than
    /// merged in. Set false to start empty.
    /// </summary>
    public bool SeedFromAllowedSymbols { get; set; } = true;

    /// <summary>
    /// Upper bound on watched symbols. The monitor's per-pass cost is one market-wide request
    /// regardless of count, but each symbol still costs analysis time and archive rows.
    /// </summary>
    public int MaxSymbols { get; set; } = 150;

    /// <summary>
    /// Archive daily history for watchlist symbols too, not just the tradable ones. On by default
    /// because weekly support/resistance needs roughly two years of daily bars, and a watched symbol
    /// without them reports unknown timeframe alignment. Costs no additional portal requests — a
    /// session fetch already covers every symbol in the market — only database rows.
    /// </summary>
    public bool ArchiveWatchlistSymbols { get; set; } = true;

    /// <summary>
    /// Check an added symbol against the live PSX market watch before accepting it, so a typo is
    /// rejected at the point of entry rather than becoming a silently empty chart. When the portal is
    /// unreachable the symbol is accepted with a warning — an outage should not block editing.
    /// </summary>
    public bool ValidateAgainstMarketWatch { get; set; } = true;
}

/// <summary>
/// Settings for the deterministic candle scanner. Nothing here can place an order: the scanner
/// only ranks candidates, and execution stays behind <see cref="TradingAgentOptions.ExecutionMode"/>
/// and the risk engine.
/// </summary>
public sealed class TradingScanOptions
{
    /// <summary>
    /// Settled trading sessions of OHLC history loaded per scan (clamped to 5–250). Support and
    /// resistance are only as meaningful as the window they are drawn from; 60 sessions ≈ 3 months.
    /// Each session costs ONE market-wide portal request regardless of how many symbols are scanned,
    /// and settled sessions are cached, so only a new trading day is ever fetched again.
    /// </summary>
    public int LookbackDays { get; set; } = 60;

    /// <summary>Settled sessions kept in the in-memory cache (each holds a row per traded symbol).</summary>
    public int MaxCachedMarketDays { get; set; } = 120;

    /// <summary>Concurrent portal requests while warming a cold candle cache (clamped to 1–8).</summary>
    public int MarketDayFetchConcurrency { get; set; } = 4;

    /// <summary>Seconds a live market-watch snapshot is reused before refetching (clamped to 5–900).</summary>
    public int MarketWatchCacheSeconds { get; set; } = 60;

    /// <summary>
    /// Years of daily OHLC history the background backfill archives into the trading ledger, for the
    /// configured AllowedSymbols. The exchange serves settled candles one date at a time (each request
    /// covering every symbol), so a year is ~250 requests — paced and resumable, and done once rather
    /// than on every process start. Weekly levels need roughly two years to be meaningful. Set 0 to
    /// disable the backfill entirely and rely on the shallower on-demand window.
    /// </summary>
    public int BackfillYears { get; set; } = 2;

    /// <summary>
    /// Weekly bars requested when computing higher-timeframe structure. 104 ≈ two years.
    /// </summary>
    public int WeeklyLookbackWeeks { get; set; } = 104;

    /// <summary>
    /// PKT time of day after which the current session's candles are treated as settled and may be
    /// archived. Default 17:30 — an hour after the latest scheduled close (Friday's 16:30) — so the
    /// exchange has published its final table. Archiving earlier stores a partial bar that the
    /// coverage marker would stop us from ever correcting.
    /// </summary>
    public string ArchiveSettleAfterPkt { get; set; } = "17:30";

    /// <summary>
    /// How close a weekly level must sit to a daily level to count as confirming it. Wider means more
    /// levels read as "confirmed" on weaker evidence.
    /// </summary>
    public decimal ConfluenceTolerancePercent { get; set; } = 2.0m;

    /// <summary>
    /// Archive completed intraday bars to the trading ledger. PSX serves intraday data for the CURRENT
    /// session only, so this is the only way multi-session intraday history can exist — it accumulates
    /// from the day it is switched on. Default true.
    /// </summary>
    public bool ArchiveIntradayBars { get; set; } = true;

    /// <summary>
    /// Archived intraday bars loaded per analysis, in addition to the current session rebuilt from
    /// ticks.
    ///
    /// <para>
    /// <b>Count sessions, not bars, when changing this.</b> A PSX session runs about six hours, so it
    /// yields roughly 24 fifteen-minute buckets — the previous default of 120 was five sessions
    /// exactly, not "a week and a half" as this comment used to claim. Bars are fetched newest-first,
    /// so a window sized at exactly N sessions truncates the OLDEST one at its start and leaves the
    /// morning slots a sample short. Any consumer matching on time of day therefore needs headroom
    /// over the sessions it requires, not parity with them; 250 gives about ten sessions at 15m.
    /// </para>
    /// </summary>
    public int IntradayLookbackBars { get; set; } = 250;

    /// <summary>Within this percent of a support level counts as "at support" (buy zone).</summary>
    public decimal SupportProximityPercent { get; set; } = 2.5m;

    /// <summary>Within this percent of a resistance level counts as "at resistance" (sell zone).</summary>
    public decimal ResistanceProximityPercent { get; set; } = 2.5m;

    /// <summary>
    /// Minimum (target − entry) / (entry − stop) for a buy-at-support candidate to be reported.
    /// Candidates below the floor are still analyzed; they are simply not offered as setups.
    /// </summary>
    public decimal MinRewardRisk { get; set; } = 1.5m;

    /// <summary>
    /// Minimum 30-session average volume for a scan candidate. Thinly traded symbols produce
    /// support/resistance levels that cannot actually be traded at the quoted price.
    /// </summary>
    public long MinAverageVolume { get; set; } = 25_000;

    /// <summary>Maximum candidates returned per side by scan_watchlist.</summary>
    public int MaxResults { get; set; } = 10;

    /// <summary>Sessions used for the range-position and new-low/new-high comparisons.</summary>
    public int RangeWindow { get; set; } = 20;

    /// <summary>Bars either side of a bar for it to count as a swing pivot high/low.</summary>
    public int PivotWindow { get; set; } = 3;

    /// <summary>Levels within this percent of each other are merged into one level (touch count).</summary>
    public decimal LevelClusterPercent { get; set; } = 1.5m;

    /// <summary>ATR multiple placed below the entry when suggesting a protective stop.</summary>
    public decimal StopAtrMultiple { get; set; } = 1.0m;

    /// <summary>RSI(14) at or below this reads as oversold (supports a bounce case).</summary>
    public decimal RsiOversold { get; set; } = 35m;

    /// <summary>RSI(14) at or above this reads as overbought (supports taking profit).</summary>
    public decimal RsiOverbought { get; set; } = 70m;

    /// <summary>
    /// Consecutive down sessions that, combined with a fresh range low, mark a breakdown rather
    /// than a support test — the "falling knife" guard that keeps a collapsing stock out of the
    /// buy list even though its price is at the bottom of its range.
    /// </summary>
    public int BreakdownDownDays { get; set; } = 3;
}

public sealed class MarketSessionOverride
{
    public string Date { get; set; } = "";
    public bool Closed { get; set; }
    public List<string> Sessions { get; set; } = [];
}

/// <summary>
/// Where this agent sends its heartbeat (<see cref="TradingAgent.Observability.TradingHeartbeatSender"/>), and what it
/// calls itself there. Hosted agents get these from provisioning; a self-hosted agent leaves them empty and sends nothing.
/// </summary>
public sealed class WatchdogOptions
{
    /// <summary>The watchdog's heartbeat endpoint. Empty = heartbeats off (the default).</summary>
    public string? HeartbeatUrl { get; set; }

    /// <summary>Sent as a bearer token, so the watchdog can tell one tenant's heartbeat from a forged one.</summary>
    public string? Token { get; set; }

    /// <summary>The tenant name the watchdog files this agent under.</summary>
    public string? Tenant { get; set; }

    /// <summary>Seconds between heartbeats inside a session. Default 60; the watchdog alerts after two minutes of silence.</summary>
    public int IntervalSeconds { get; set; } = 60;

    /// <summary>Seconds without any price from any source, inside a session, before the feed counts as silent. Default 120.</summary>
    public int FeedSilentSeconds { get; set; } = 120;
}

/// <summary>
/// TRADE positions (plan step 11; owner, 2026-11-28): an agent strategy's own positions. The stop levels here move a
/// stop up by themselves when <see cref="TradingAgentOptions.AutoRaiseStops"/> is on (owner, 2026-12-01); the exit
/// rules still only propose or arm, as <see cref="TradingAgentOptions.ExitRulesAction"/> says.
/// </summary>
public sealed class TradeModeOptions
{
    /// <summary>Initial stop, in ATR14 below the entry, proposed when a TRADE position has no stop. Default 2.</summary>
    public decimal InitialStopAtrMultiple { get; set; } = 2m;

    /// <summary>Once the highest settled close reaches entry + this many R, the stop is proposed at the entry. Default 1.5.</summary>
    public decimal BreakEvenAtR { get; set; } = 1.5m;

    /// <summary>
    /// Trail, in ATR14 below the highest settled close (closes, not intraday highs). Default 3 (owner, 2026-12-01: 2.5
    /// until then). A replay of the KSE-100 over Oct 2025 – Nov 2026 found 3 the best balance: it beat holding by the
    /// most and cut the worst 5% of positions from −29% to −13%, where 2.5 sold on more ordinary dips. A plan's own
    /// <see cref="TradingAgent.Watchlist.PositionPlan.TrailAtrMultiple"/> wins.
    /// </summary>
    public decimal TrailAtrMultiple { get; set; } = 3m;

    /// <summary>
    /// Time stop for TRADE positions: no settled close at +1R within this many weeks → flagged. Default 6 (owner,
    /// 2026-11-28); a plan's own <c>TimeStopWeeks</c> wins. Empty = off for TRADE positions without one.
    /// </summary>
    public int? TimeStopWeeks { get; set; } = 6;

    /// <summary>Relative-strength exit against the KSE-100 for TRADE positions. Default on (owner).</summary>
    public bool RelativeStrengthExit { get; set; } = true;

    /// <summary>Volume-climax exit for TRADE positions. Default on (owner).</summary>
    public bool VolumeClimax { get; set; } = true;

    /// <summary>The settled session's fall, percent from the previous close, beyond which a climax can fire. Default 3.</summary>
    public decimal VolumeClimaxDropPct { get; set; } = 3m;

    /// <summary>The session's volume, as a multiple of the 20-session average before it, beyond which a climax can fire. Default 2.</summary>
    public decimal VolumeClimaxAdvMultiple { get; set; } = 2m;

    /// <summary>The share of the position a climax proposes selling, percent. Default 50.</summary>
    public decimal VolumeClimaxExitPct { get; set; } = 50m;
}

/// <summary>
/// INVESTMENT positions (plan step 11; owner, 2026-11-28): manual buys and existing holdings. No time stop and no
/// relative-strength exit; other rule firings arrive as thesis-break alerts. Since 2026-12-01 an existing stop trails
/// <see cref="TrailAtrMultiple"/> × ATR below the highest close, where it used to follow the catastrophic level.
/// </summary>
public sealed class InvestmentModeOptions
{
    /// <summary>
    /// The catastrophic stop, percent below the highest completed weekly close since the position opened. Default 15.
    /// Since 2026-12-01 it sets an INVESTMENT holding's FIRST stop only (and every raise when
    /// <see cref="TrailAtrMultiple"/> is 0).
    /// </summary>
    public decimal CatastrophicBelowHighestWeeklyClosePct { get; set; } = 15m;

    /// <summary>
    /// The INVESTMENT trail, in ATR14 below the highest settled close, for a holding that already has a stop. Default 3.5
    /// (owner, 2026-12-01). It replaced the catastrophic level as the raise: in a replay of the KSE-100 over Oct 2025 –
    /// Nov 2026 that level sold about 16% under the peak, near the bottom of corrections, and did worse than holding,
    /// where a 3.5 × ATR trail beat holding and sold on fewer dips than a tighter one. A plan's own
    /// <see cref="TradingAgent.Watchlist.PositionPlan.TrailAtrMultiple"/> wins. 0 = the catastrophic level, as before.
    /// </summary>
    public decimal TrailAtrMultiple { get; set; } = 3.5m;

    /// <summary>A completed weekly close below this many weeks' average proposes an exit. Default 40.</summary>
    public int WeeklyAverageWeeks { get; set; } = 40;

    /// <summary>
    /// How far, percent, the weekly close must fall below that average before it counts. Default 1 (owner, 2026-12-14:
    /// a close 0.09% under proposed a sale). 0 = any close below.
    /// </summary>
    public decimal WeeklyAverageBufferPct { get; set; } = 1m;
}

/// <summary>
/// The fallback stop (owner, 2026-11-29). A holding with no stop whose mode's rule lands at or above the price — an
/// INVESTMENT holding already more than 15% below its one-year weekly high, a TRADE one already below entry − 2 × ATR —
/// still gets a proposed level: <see cref="BuyRateAtrMultiple"/> × ATR below the broker's average buy rate when that is at
/// least <see cref="MinAtrBelowClose"/> × ATR under the last close, else <see cref="BelowClosePct"/>% below the close.
/// So does one whose mode's first stop lands within <see cref="MinAtrBelowPrice"/> × ATR of the price (2026-11-30).
/// </summary>
public sealed class StopFallbackOptions
{
    /// <summary>ATR multiples below the average buy rate. Default 2.</summary>
    public decimal BuyRateAtrMultiple { get; set; } = 2m;

    /// <summary>The buy-rate level is used only this many ATRs or more under the last close; closer, an ordinary day's
    /// move would trigger it. Default 1.</summary>
    public decimal MinAtrBelowClose { get; set; } = 1m;

    /// <summary>The last resort, percent below the last settled close (an INVESTMENT holding: below the lower of the buy
    /// rate and the close). Default 15.</summary>
    public decimal BelowClosePct { get; set; } = 15m;

    /// <summary>
    /// A first stop the mode proposes for a stopless holding must sit at least this many ATRs under the price (the lower
    /// of the last close and the buy rate); closer, the fallback is proposed instead (owner, 2026-11-30). Default 2. 0 = off.
    /// The same room applies to a RAISE (owner, 2026-12-03): closer to the price than this, the stop is not moved and the
    /// owner is told; and to a stop worked again after shares are bought below it.
    /// </summary>
    public decimal MinAtrBelowPrice { get; set; } = 2m;
}

/// <summary>Ahead of an SBP monetary policy statement, the budget, an IMF review or a held company's results.</summary>
public sealed class PreEventOptions
{
    /// <summary>How many trading days before the event to act. Default 2 (owner). 0 = off.</summary>
    public int TradingDaysBefore { get; set; } = 2;

    /// <summary>For a TRADE position: the share proposed for sale ahead of the event, percent. Default 25 (owner).</summary>
    public decimal TradeTrimPct { get; set; } = 25m;

    /// <summary>
    /// For a TRADE position: the tightened stop proposed ahead of the event, in ATR14 below the last close (never below
    /// the current stop). Default 1 (owner, 2026-11-28). Empty = the alert asks for the stop to be tightened and proposes
    /// no number.
    /// </summary>
    public decimal? TradeTightenStopAtrMultiple { get; set; } = 1m;

    /// <summary>The macro calendar (SBP MPS, budget, IMF review), relative to the workspace. Missing = no macro events.</summary>
    public string MacroEventsPath { get; set; } = "trading/macro-events.yaml";

    /// <summary>Include held companies' results dates (board meetings from the analytics feed). Default on.</summary>
    public bool IncludeResults { get; set; } = true;
}
