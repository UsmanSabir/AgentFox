/**
 * "The account changed" — a page-wide signal that an order was placed, filled, cancelled or refused, so anything
 * showing holdings or working orders re-reads them instead of waiting for a manual Refresh.
 *
 * A HINT, NOT THE STATE: it carries no figures. A listener re-reads `/trading/account`, so a missed or duplicated
 * signal costs a stale screen or one extra read, never a wrong number. Any edition may send it — this one after
 * its own order and cancel screens, an edition with a live broker feed on every pushed order event — through this
 * one name, so neither has to know the other.
 */
export const ACCOUNT_CHANGED = 'agentfox:trading-account-changed';

export function announceAccountChanged(reason: string): void {
  if (typeof window === 'undefined') return;
  window.dispatchEvent(new CustomEvent(ACCOUNT_CHANGED, { detail: { reason } }));
}

/**
 * Calls `handler` once per burst: signals arriving within `settleMs` of each other become one call, so a login
 * replaying a backlog of fills, or a fill reported on two channels, costs one account read. Returns the unsubscribe.
 */
export function onAccountChanged(handler: () => void, settleMs = 1500): () => void {
  if (typeof window === 'undefined') return () => {};
  let timer: ReturnType<typeof setTimeout> | undefined;
  const listener = () => {
    clearTimeout(timer);
    timer = setTimeout(() => { try { handler(); } catch { /* the listener's own problem */ } }, settleMs);
  };
  window.addEventListener(ACCOUNT_CHANGED, listener);
  return () => { clearTimeout(timer); window.removeEventListener(ACCOUNT_CHANGED, listener); };
}

/**
 * "The waiting orders changed": an order was armed, edited or disarmed, or a keep-working order was stopped — the
 * agent's OWN list, which no broker event reports. Like the account signal it is a hint with no figures: a listener
 * re-reads `/trading/armed-orders` (and the keep-working list), which are local reads with no broker call. `trading.armed`
 * and `trading.persistentOrders.cancel` send it after a success, so a caller need not remember to.
 */
export const WAITING_ORDERS_CHANGED = 'agentfox:trading-waiting-orders-changed';

export function announceWaitingOrdersChanged(reason: string): void {
  if (typeof window === 'undefined') return;
  window.dispatchEvent(new CustomEvent(WAITING_ORDERS_CHANGED, { detail: { reason } }));
}

/** As `onAccountChanged`: one call per burst, `settleMs` apart. Returns the unsubscribe. */
export function onWaitingOrdersChanged(handler: () => void, settleMs = 500): () => void {
  if (typeof window === 'undefined') return () => {};
  let timer: ReturnType<typeof setTimeout> | undefined;
  const listener = () => {
    clearTimeout(timer);
    timer = setTimeout(() => { try { handler(); } catch { /* the listener's own problem */ } }, settleMs);
  };
  window.addEventListener(WAITING_ORDERS_CHANGED, listener);
  return () => { clearTimeout(timer); window.removeEventListener(WAITING_ORDERS_CHANGED, listener); };
}
