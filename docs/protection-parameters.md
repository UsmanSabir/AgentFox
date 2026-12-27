# Protection parameters

Generated from `TradingAgent.Config.ProtectionParameters` — edit the catalog, not this file.
Each is set under `Plugins:TradingAgent` (appsettings or environment, e.g. `Plugins__TradingAgent__DailyLossLimitPct`).
Where a Settings key is listed, the value saved in Settings overrides the startup value without a restart.

## Rollout

| Parameter | Default | Unit | Settings key | Meaning |
|---|---|---|---|---|
| `ProtectionFeaturesEnabled` | `false` | true / false | `protectionFeatures` | The protection UI, alerts and proposals (coverage, exit rules, stop advice, pre-event, corporate actions, daily loss). Off by default, per account; the order safety fixes run either way. |

## Trading stop

| Parameter | Default | Unit | Settings key | Meaning |
|---|---|---|---|---|
| `TradingStop` | `Off` | Off / EntriesOff / FullStop | `tradingStop` | EntriesOff refuses buys and keeps every sell (stops, take-profits, exits) working; FullStop sends nothing. |
| `KillSwitch` | `false` | true / false | `killSwitch` | Legacy emergency stop: true is FullStop. |
| `DailyLossLimitPct` | `0` | % of start-of-day value | `dailyLossLimitPct` | The day's loss at which new buys switch off until the next session. 0 = off. |
| `DailyLossLimitPkr` | `0` | PKR | `dailyLossLimitPkr` | The same as an amount; the first limit reached applies. 0 = off. |

## Protective stops

| Parameter | Default | Unit | Settings key | Meaning |
|---|---|---|---|---|
| `ProtectiveStopAction` | `Place` | Place / Alert / Ask | `protectiveStopAction` | What a stop does at its trigger. Place rests it at the broker. Alert and Ask place nothing there and watch the price here: Alert tells you and sells nothing; Ask files a sell proposal for you to approve. Needs the protection features on. |
| `ProtectiveStopAskMinutes` | `15` | minutes | — | Ask: how long the sell proposal waits for approval before it lapses with nothing sold. |
| `ProtectiveStopPollMinutes` | `3` | minutes | — | Time between stop passes inside a session. |
| `ProtectiveStopLiveCoverage` | `Shadow` | Off / Shadow / On | — | Read coverage from the book order by order, re-placing a stop whose order left it mid-session. |
| `ProtectiveStopPropagationSeconds` | `60` | seconds | — | After a placement, how long an order may be missing from the book and still count as covering. |
| `ProtectiveStopAbsenceConfirmSeconds` | `60` | seconds | — | How long an order missing with no recorded reason must stay missing before it counts as gone. |
| `ProtectiveStopMissedGraceSeconds` | `120` | seconds | — | How long a triggered stop may rest unfilled before it is reported missed (and sold at market if opted in). |
| `ProtectiveStopRealertMinutes` | `15` | minutes | — | Repeat interval for 'stop refused' alerts while the stop stays unplaced. 0 = once a session. |
| `ExternalCancelHoldMinutes` | `15` | minutes | — | A stop cancelled outside Stockji (one order, mid-sitting, no halt or break) stays off this long, then comes back. |
| `ExternalCancelBurstSeconds` | `60` | seconds | — | Stop orders leaving within this window of each other are the venue's (a halt), never held. |
| `ProtectiveStopCatastrophicPercent` | `5` | % below the trigger | — | Default catastrophic level; a position plan may set its own. |
| `StopLimitOffsetPct` | `1` | % below the trigger | — | Default distance of a stop-limit's limit below its trigger; a position plan may set its own. |

## Exit rules

| Parameter | Default | Unit | Settings key | Meaning |
|---|---|---|---|---|
| `ExitRulesAction` | `Propose` | Off / Propose / Act | `exitRulesAction` | What a position plan's exit rules do when they fire: propose a sale you approve, or arm it. |
| `AutoRaiseStops` | `true` | true / false | `autoRaiseStops` | Raise the stops you set after each close to the level the position's mode gives, never lower. Off: the level is only suggested. The sale at the stop still follows ProtectiveStopAction. |
| `AutoProtect` | `true` | true / false | `autoProtect` | Give every holding a stop by itself and keep it sized to the holding as shares are bought and sold. Off: stops are only suggested on the Protection page, with no notification, and share changes leave them alone. |
| `CorporateActionStops` | `Propose` | Off / Propose / Act | — | On an ex-date, propose (or make) the stop adjustment for a dividend or bonus; rights are only flagged. |
| `LowerLockQueueEnabled` | `false` | true / false | — | Re-queue a stranded stop at the lower circuit when the stock locks there. Off until the broker confirms. |

## Position modes

| Parameter | Default | Unit | Settings key | Meaning |
|---|---|---|---|---|
| `TradeMode.InitialStopAtrMultiple` | `2` | × ATR14 below entry | — | TRADE: the stop proposed when a position has none. In either mode, a plan's own Initial stop under the last close is proposed (and set by AutoProtect) instead. |
| `TradeMode.BreakEvenAtR` | `1.5` | R | — | TRADE: the stop is proposed at the entry once the highest close reaches this. |
| `TradeMode.TrailAtrMultiple` | `3` | × ATR14 below the highest close | — | TRADE: the trail, on settled closes, up-only (applied when AutoRaiseStops is on). A plan's Trail × ATR wins. |
| `TradeMode.TimeStopWeeks` | `6` | weeks | — | TRADE: no close at +1R within this many weeks is flagged; a plan's own wins. Empty = off. |
| `TradeMode.RelativeStrengthExit` | `true` | true / false | — | TRADE: the relative-strength exit against the KSE-100. |
| `TradeMode.VolumeClimax` | `true` | true / false | — | TRADE: the volume-climax exit. |
| `TradeMode.VolumeClimaxDropPct` | `3` | % from the previous close | — | Volume climax: the fall that can fire it. |
| `TradeMode.VolumeClimaxAdvMultiple` | `2` | × 20-session average volume | — | Volume climax: the volume that can fire it. |
| `TradeMode.VolumeClimaxExitPct` | `50` | % of the position | — | Volume climax: the share proposed for sale. |
| `InvestmentMode.CatastrophicBelowHighestWeeklyClosePct` | `15` | % below the highest weekly close | — | INVESTMENT: the first stop, unless the plan sets its own Initial stop (and every raise when InvestmentMode.TrailAtrMultiple is 0). |
| `InvestmentMode.TrailAtrMultiple` | `3.5` | × ATR14 below the highest close | — | INVESTMENT: the trail for a holding that has a stop, up-only (applied when AutoRaiseStops is on). A plan's Trail × ATR wins. 0 = the catastrophic level instead. |
| `StopFallback.BuyRateAtrMultiple` | `2` | × ATR14 | — | Fallback proposal for a stopless holding whose mode gives no level under the price: this far below the average buy rate. |
| `StopFallback.MinAtrBelowClose` | `1` | × ATR14 | — | The buy-rate fallback is used only at least this far under the last close; else the percent fallback. |
| `StopFallback.BelowClosePct` | `15` | % below the last close | — | The last-resort fallback proposal; INVESTMENT: below the lower of the buy rate and the last close. |
| `StopFallback.MinAtrBelowPrice` | `2` | × ATR14 | — | A first stop proposed closer than this to the price (lower of last close and buy rate) is replaced by the fallback; a raise closer than this to the price (lower of last close and newest price) is not applied, and you are told. Also the room a stop worked again after a buy below it must leave. 0 = off. |
| `InvestmentMode.WeeklyAverageWeeks` | `40` | weeks | — | INVESTMENT: a weekly close below this average proposes an exit (first close below only). |
| `InvestmentMode.WeeklyAverageBufferPct` | `1` | % below the average | — | INVESTMENT: how far below that average the weekly close must be to count. 0 = any close below. |

## Pre-event

| Parameter | Default | Unit | Settings key | Meaning |
|---|---|---|---|---|
| `PreEvent.TradingDaysBefore` | `2` | trading days | — | How far ahead of an event to propose or alert. 0 = off. |
| `PreEvent.TradeTrimPct` | `25` | % of the position | — | TRADE: the share proposed for sale ahead of the event. |
| `PreEvent.TradeTightenStopAtrMultiple` | `1` | × ATR14 below the last close | — | TRADE: the tightened stop proposed ahead of the event, up-only. Empty = the alert asks for it without a number. |
| `PreEvent.MacroEventsPath` | `trading/macro-events.yaml` | path | — | The macro calendar (SBP MPS, budget, IMF review), relative to the workspace. |
| `PreEvent.IncludeResults` | `true` | true / false | — | Include held companies' results dates. |

## Halts

| Parameter | Default | Unit | Settings key | Meaning |
|---|---|---|---|---|
| `MarketHaltHandling` | `Shadow` | Off / Shadow / On | — | Gate the workers on a detected market halt and its reopen. |
| `HaltIndexSymbol` | `KSE30` | index symbol | — | The index whose move starts a halt. |
| `HaltIndexMovePercent` | `5` | % from previous close | — | The index move, either way, that starts a halt. |
| `HaltMaxMinutes` | `90` | minutes | — | How long a halt may go unconfirmed-ended before it is Unknown. |
| `ReopenBackstopHoldMinutes` | `10` | minutes | — | After a reopen, how long backstops and breached stops wait unless the price is below the catastrophic level. |
| `MarketStatePollSeconds` | `15` | seconds | — | Time between market-state evaluations inside a session. |

## Reconciliation

| Parameter | Default | Unit | Settings key | Meaning |
|---|---|---|---|---|
| `RequireReconciliationHealthy` | `true` | true / false | — | Entries need a healthy, recent account read; sells need only a fresh book read. |
| `ReconciliationIntervalSeconds` | `60` | seconds | — | Time between account reads. |
| `ReconciliationMaxAgeSeconds` | `180` | seconds | — | How old an account read may be for an entry. |
| `ReduceOnlyBookMaxAgeSeconds` | `60` | seconds | — | How old the book read behind a sell may be. |

## Audit

| Parameter | Default | Unit | Settings key | Meaning |
|---|---|---|---|---|
| `LedgerRetentionDays` | `400` | days | — | How long orders, their order events and broker answers, stop order rows and shadow decisions are kept. 0 = forever. |
| `ReconciliationRetentionDays` | `30` | days | — | How long account snapshots are kept. 0 = forever. |

## Dead-man

| Parameter | Default | Unit | Settings key | Meaning |
|---|---|---|---|---|
| `Watchdog.HeartbeatUrl` | `(empty)` | URL | — | Where heartbeats go. Empty = off. |
| `Watchdog.IntervalSeconds` | `60` | seconds | — | Time between heartbeats inside a session. |
| `Watchdog.FeedSilentSeconds` | `120` | seconds | — | No price from any source for this long counts as feed-silent. |
