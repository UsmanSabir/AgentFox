/**
 * The page's last account reading: the most recent `/trading/account` answer ANY panel received, kept so another
 * component can reuse it instead of asking again.
 *
 * WHY THIS EXISTS. The Portfolio panel, the order ticket and the arm dialog each read the account for themselves, and
 * every answer carries the whole working-order book and every holding. A sibling that only wants to know, say, how many
 * orders rest on the charted stock can filter what the page already has, at no cost, rather than reading the broker
 * again on every stock change.
 *
 * WHAT IT IS NOT. It never reads anything itself and holds no timer: `trading.account()` writes it as a side effect of a
 * read somebody else asked for. It carries no age rule either; a reader decides how old is too old, from `receivedAtMs`.
 * Memory only, one value, replaced whole by the next reading; a reload drops it.
 */
import { writable, type Readable } from 'svelte/store';
import type { BrokerAccountSnapshot } from './api';

export interface AccountReading {
  snapshot: BrokerAccountSnapshot;
  /** When this page received it (ms since the epoch). The snapshot's own `retrievedAtUtc` is the broker read's time. */
  receivedAtMs: number;
}

const reading = writable<AccountReading | null>(null);

/** The latest reading, or null before any panel has read the account. */
export const lastAccountReading: Readable<AccountReading | null> = { subscribe: reading.subscribe };

/** Called by `trading.account()` with every answer. */
export function recordAccountReading(snapshot: BrokerAccountSnapshot, nowMs = Date.now()): void {
  reading.set({ snapshot, receivedAtMs: nowMs });
}
