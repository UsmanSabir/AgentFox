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

export interface CloseNoteInput {
  thresholds: { rsiOversold: number; rsiOverbought: number };
  rsi: number | null;
  zone: string;
  trend: string | null;
  atLastClose: { asOf: string; zone: string; trend: string | null; rsi14: number | null } | null | undefined;
}

/** The words before a trend label's bracket: "pulling back (price < SMA20, …)" → "pulling back". */
const trendWords = (trend: string) => trend.split(' (')[0];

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
