import { writable } from 'svelte/store';

/**
 * Which moving averages the chart reads: the Trend card's SMA | EMA switch, shared by every chart pane on the page.
 *
 * Retention: one browser record, `{kind, expiresAt}`, 180 days after choosing EMA. SMA is the default and stores nothing,
 * so choosing it removes the record. Every read removes an expired or invalid record.
 */
export type AverageKind = 'sma' | 'ema';

export const chartAveragesKey = 'trading.chart.averages.v1';
const retentionMs = 180 * 24 * 60 * 60 * 1000;

export function readAverageKind(storage: Storage | null, now = Date.now()): AverageKind {
  if (!storage) return 'sma';
  try {
    const raw = storage.getItem(chartAveragesKey);
    if (!raw) return 'sma';
    const record = raw.length <= 200 ? JSON.parse(raw) : null;
    if (record?.kind === 'ema' && Number.isFinite(record.expiresAt)
        && record.expiresAt > now && record.expiresAt <= now + retentionMs) return 'ema';
    storage.removeItem(chartAveragesKey);
  } catch {
    try { storage.removeItem(chartAveragesKey); } catch { /* storage refused: nothing kept */ }
  }
  return 'sma';
}

export function writeAverageKind(storage: Storage | null, kind: AverageKind, now = Date.now()): void {
  if (!storage) return;
  try {
    if (kind === 'ema') storage.setItem(chartAveragesKey, JSON.stringify({ kind, expiresAt: now + retentionMs }));
    else storage.removeItem(chartAveragesKey);
  } catch { /* storage refused: the choice lasts for this page */ }
}

function browserStorage(): Storage | null {
  try { return typeof localStorage === 'undefined' ? null : localStorage; } catch { return null; }
}

const store = writable<AverageKind>(readAverageKind(browserStorage()));

export const averageKind = {
  subscribe: store.subscribe,
  set(kind: AverageKind) {
    writeAverageKind(browserStorage(), kind);
    store.set(kind);
  }
};

export interface AveragesSnapshot {
  trend: string | null;
  sma20: number | null;
  sma50: number | null;
  ema20?: number | null;
  ema50?: number | null;
  emaTrend?: string | null;
}

/** What the Trend card shows for the chosen averages. EMA falls back to SMA when the server sent no EMA (too few bars). */
export function averagesView(s: AveragesSnapshot, chosen: AverageKind) {
  const kind: AverageKind = chosen === 'ema' && s.ema20 != null ? 'ema' : 'sma';
  return kind === 'ema'
    ? { kind, label: 'EMA', trend: s.emaTrend ?? null, fast: s.ema20 ?? null, slow: s.ema50 ?? null }
    : { kind, label: 'SMA', trend: s.trend, fast: s.sma20, slow: s.sma50 };
}
