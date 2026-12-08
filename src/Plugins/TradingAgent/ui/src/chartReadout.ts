/**
 * The chart readout's words about freshness and today's forming candle, as pure functions.
 * ChartPane lays them out; this owns the decisions, so they are tested without a component.
 *
 * The aim is a person deciding on live data: say whether the tiles are live or settled and how old,
 * compare today's volume fairly, and add the value at the last close ONLY when the forming candle
 * changes what a tile means. Anything else stays quiet.
 */
import { rsiZone } from './chartRsiTip.ts';

/** Tiles refresh every minute while the market is open; past this they are called stale. */
export const STALE_AFTER_MS = 150_000;

/** The plan is re-read early once the live price is this many ATRs from the price it used. */
export const PLAN_DRIFT_ATR = 0.25;

export type FreshnessTone = 'live' | 'stale' | 'settled';
export interface Freshness { tone: FreshnessTone; text: string; refresh: boolean }

export interface FreshnessInput {
  usesLiveBar: boolean;
  interval: string;
  marketOpen: boolean;
  retrievedAtUtc: string;
  nowMs: number;
  /** Last bar's session date, yyyy-MM-dd. */
  asOf: string;
  liveVolumeState?: string | null;
}

/** "Friday", from a yyyy-MM-dd session date, read as a calendar date (never shifted by time zone). */
export function weekdayOf(date: string): string {
  const d = new Date(`${date}T00:00:00Z`);
  return Number.isNaN(d.getTime()) ? date : d.toLocaleDateString('en-GB', { weekday: 'long', timeZone: 'UTC' });
}

function dayMonth(date: string): string {
  const d = new Date(`${date}T00:00:00Z`);
  return Number.isNaN(d.getTime()) ? date
    : d.toLocaleDateString('en-GB', { weekday: 'long', day: 'numeric', month: 'short', timeZone: 'UTC' });
}

function parseUtc(value: string): number {
  // A server timestamp without an offset is UTC; never let the browser read it as local time.
  return Date.parse(/[zZ]|[+-]\d\d:?\d\d$/.test(value) ? value : `${value}Z`);
}

function ago(ms: number): string {
  if (ms < 10_000) return 'just now';
  if (ms < 60_000) return `${Math.round(ms / 10_000) * 10} s ago`;
  return `${Math.floor(ms / 60_000)} min ago`;
}

/** The one line above the tiles: live or settled, and how old. */
export function freshness(i: FreshnessInput): Freshness {
  if (!i.usesLiveBar)
    return { tone: 'settled', text: `Settled · ${dayMonth(i.asOf)} close`, refresh: false };

  const daily = i.interval === '1D';
  if (!i.marketOpen) {
    if (daily && i.liveVolumeState === 'DayComplete')
      return { tone: 'settled', text: "Today's final figures · market closed", refresh: false };
    return { tone: 'settled', text: `Market closed for now · ${daily ? "today's" : 'the last'} candle is still forming`, refresh: false };
  }

  const retrieved = parseUtc(i.retrievedAtUtc);
  const age = Number.isNaN(retrieved) ? null : Math.max(0, i.nowMs - retrieved);
  if (age != null && age > STALE_AFTER_MS)
    return { tone: 'stale', text: `Live · not updated for ${Math.floor(age / 60_000)} min`, refresh: true };

  const forming = daily ? "today's candle is still forming" : 'the last candle is still forming';
  return { tone: 'live', text: age == null ? `Live · ${forming}` : `Live · ${forming} · updated ${ago(age)}`, refresh: false };
}

const compactFormat = new Intl.NumberFormat('en', { notation: 'compact', maximumSignificantDigits: 3 });
export const compact = (n: number) => compactFormat.format(n);

export interface LiveVolumeView {
  soFar: number;
  settledAverage: number | null;
  projected: number | null;
  ratio: number | null;
  state: string;
}

/** The volume tile while today's daily candle forms: what was traded, and the fair comparison. */
export function volumeTile(v: LiveVolumeView): { main: string; sub: string | null } {
  const average = v.settledAverage != null ? ` the ${compact(v.settledAverage)} average` : ' average';
  switch (v.state) {
    case 'DayComplete':
      return { main: v.soFar.toLocaleString('en'), sub: v.ratio != null ? `${v.ratio}×${average}` : null };
    case 'OnPace':
      return {
        main: `${v.soFar.toLocaleString('en')} so far`,
        sub: v.projected != null && v.ratio != null ? `on pace for ${compact(v.projected)} · ${v.ratio}×${average}` : null
      };
    case 'TooEarly':
      return { main: `${v.soFar.toLocaleString('en')} so far`, sub: 'too early to tell' };
    default:
      return { main: `${v.soFar.toLocaleString('en')} so far`, sub: null };
  }
}

/**
 * The volume tile when there is no paced daily reading: the last candle's volume and its multiple of the 30-candle
 * average. A candle still trading shows "so far" and no multiple, since a part candle against whole ones only looks quiet.
 */
export function candleVolumeTile(volume: number, ratio: number | null, lastIsLive: boolean): string {
  if (lastIsLive) return `${volume.toLocaleString('en')} so far`;
  return ratio ? `${volume.toLocaleString('en')} · ${ratio}×` : volume.toLocaleString('en');
}

export interface VolumeHelpInput {
  interval: string;
  /** Whether the last candle is still trading. */
  lastIsLive: boolean;
  /** The forming daily bar's paced reading, when there is one. */
  live: { settledAverage: number | null; state: string } | null;
  /** The snapshot's 30-bar average of the last candle's kind. */
  averageVolume: number | null;
}

const CANDLE_WORDS: Record<string, string> = { '60m': 'hour', '30m': '30-minute', '15m': '15-minute', '5m': '5-minute' };

/**
 * The Volume tile's tooltip: what its two figures are. On an intraday chart the tile reads the LATEST candle, so a
 * candle a minute old shows a tiny multiple that means nothing yet; the tooltip says so.
 */
export function volumeHelp(i: VolumeHelpInput): string {
  const avg = (n: number | null) => n != null ? ` (${compact(n)} shares)` : '';
  const scale = '1× is a normal amount; above 1 is busier, below 1 quieter.';
  if (i.live) {
    const base = `Shares traded today so far. The day is projected from the share of trading time gone and compared with the `
      + `average of the last 30 whole sessions${avg(i.live.settledAverage)}. ${scale}`;
    if (i.live.state === 'TooEarly') return `${base} It is too early in the session to project.`;
    if (i.live.state === 'DayComplete') return `Shares traded today, and that as a multiple of the average of the last 30 whole sessions${avg(i.live.settledAverage)}. ${scale}`;
    return base;
  }
  const candle = CANDLE_WORDS[i.interval];
  if (!candle)
    return `Shares traded in the last session, and that as a multiple of the average of the last 30 sessions${avg(i.averageVolume)}. ${scale}`;
  const base = `Shares traded in the latest ${candle} candle, and that as a multiple of the average of the last 30 ${candle} `
    + `candles${avg(i.averageVolume)}. ${scale}`;
  return i.lastIsLive
    ? `${base} This candle is still trading, so the tile shows what it has traded so far; the multiple appears once it closes.`
    : base;
}

export interface CloseNoteInput {
  thresholds: { rsiOversold: number; rsiOverbought: number };
  rsi: number | null;
  zone: string;
  trend: string | null;
  atLastClose: { asOf: string; zone: string; trend: string | null; rsi14: number | null } | null | undefined;
}

/** The words before a trend label's bracket: "pulling back (price < SMA20, …)" → "pulling back". */
export const trendWords = (trend: string) => trend.split(' (')[0];

/**
 * The bracket of a trend label as one chain, so the order of price and the two averages reads at a
 * glance: "pulling back (price < SMA20, SMA20 > SMA50)" → "price < SMA20 > SMA50". A label with no
 * bracket ("above SMA20") already says it in words, so it has none.
 */
export function trendRelation(trend: string): string | null {
  const open = trend.indexOf(' (');
  if (open < 0 || !trend.endsWith(')')) return null;
  return trend.slice(open + 2, -1).replace(/, SMA20 /, ' ');
}

/**
 * A note for each tile whose MEANING today's forming candle has changed since the last close, and
 * nothing for the rest. A number that moved within its band is not news; a band or label that
 * changed is, because it can still change back before the close.
 */
export function closeNotes(i: CloseNoteInput): { rsi?: string; zone?: string; trend?: string } {
  const close = i.atLastClose;
  if (!close) return {};
  const when = `${weekdayOf(close.asOf)}'s close`;
  const notes: { rsi?: string; zone?: string; trend?: string } = {};
  const { rsiOversold: lo, rsiOverbought: hi } = i.thresholds;

  if (i.rsi != null && close.rsi14 != null) {
    const now = rsiZone(i.rsi, lo, hi), then = rsiZone(close.rsi14, lo, hi);
    if (now !== then) {
      const crossed = now === 'overbought' ? `crossed ${hi} today`
        : now === 'oversold' ? `fell to ${lo} or below today`
        : then === 'overbought' ? `back under ${hi} today`
        : `back above ${lo} today`;
      notes.rsi = `was ${close.rsi14.toFixed(2)} at ${when} · ${crossed}`;
    }
  }
  if (close.zone !== i.zone) notes.zone = `at ${when}: ${close.zone}`;
  if (i.trend && close.trend && trendWords(i.trend) !== trendWords(close.trend))
    notes.trend = `at ${when}: ${trendWords(close.trend)}`;
  return notes;
}

/** Whether the live price has moved far enough from the plan's price that the plan is out of date. */
export function planDrifted(planPrice: number, livePrice: number | null, atr: number | null): boolean {
  if (livePrice == null || atr == null || !(atr > 0)) return false;
  return Math.abs(livePrice - planPrice) >= PLAN_DRIFT_ATR * atr;
}

// ── Context for the decision: what the tiles' labels are made of ───────────────

const round = (n: number, places: number) => Math.round(n * 10 ** places) / 10 ** places;

/** A signed percentage, with a real minus sign: "+1.6%", "−4.2%", "0%". */
export function signedPercent(n: number, places = 1): string {
  const r = round(n, places);
  if (r === 0) return '0%';
  return `${r > 0 ? '+' : '−'}${Math.abs(r).toFixed(places)}%`;
}

/** How far price is from a moving average, as a percentage of the average. Null without one. */
export function gapToAverage(price: number, average: number | null): number | null {
  return average != null && average > 0 ? round((price - average) / average * 100, 1) : null;
}

export interface PriceChange { label: string; percent: number | null }

/** Change over the last 1, 5 and 20 sessions. */
export const CHANGE_LOOKBACKS = [1, 5, 20] as const;

/**
 * Daily change over 1, 5 and 20 sessions, measured from the latest close. While today's candle is
 * forming its close is replaced by the live price, so the 1D figure agrees with the header. A
 * lookback the history cannot reach is null rather than measured from a shorter base.
 */
export function priceChanges(
  candles: readonly { close: number; isLive: boolean }[],
  livePrice: number | null
): PriceChange[] {
  const n = candles.length;
  const last = candles[n - 1];
  const current = last?.isLive && livePrice != null ? livePrice : last?.close;
  return CHANGE_LOOKBACKS.map(k => {
    const base = n - 1 - k >= 0 ? candles[n - 1 - k].close : null;
    return {
      label: `${k}D`,
      percent: current != null && base != null && base > 0 ? round((current - base) / base * 100, 1) : null
    };
  });
}

export interface PlanView {
  entry: number | null;
  stop: number | null;
  target: number | null;
  rewardRisk: number | null;
  stopAtrMultiple?: number;
}

export interface PlanContext {
  /** "1 ATR below entry", or null when the plan has no stop or the server did not say. */
  stopRule: string | null;
  /** Reward under twice the risk: the trade pays less than 2:1 if it reaches the target. */
  rewardLow: boolean;
  /** The price the trade would need for 2:1. Only when reward is low, so always past the target. */
  twoToOne: number | null;
}

/** Below this the R:R is shown in amber: the common floor for a trade worth taking. */
export const MIN_REWARD_RISK = 2;

/** What the plan's numbers are made of: the stop rule, and what 2:1 would take when it falls short. */
export function planContext(plan: PlanView): PlanContext {
  const { entry, stop, rewardRisk } = plan;
  const k = plan.stopAtrMultiple;
  const stopRule = stop != null && k != null && k > 0 ? `${round(k, 2)} ATR below entry` : null;
  const rewardLow = rewardRisk != null && rewardRisk < MIN_REWARD_RISK;
  const twoToOne = rewardLow && entry != null && stop != null && entry > stop
    ? round(entry + MIN_REWARD_RISK * (entry - stop), 2)
    : null;
  return { stopRule, rewardLow, twoToOne };
}

/**
 * A drop of `percent` from `price`, in daily ATRs. Under one ATR the stock moves that much on an
 * ordinary day, so a trailing sell that close is likely to be hit by noise.
 */
export function dropInAtr(percent: number, price: number, atr: number | null): number | null {
  if (atr == null || !(atr > 0) || !(price > 0)) return null;
  return round(price * percent / 100 / atr, 1);
}
