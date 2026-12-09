<script lang="ts">
  import { describePsxDate } from './orderSchedule';
  import { onMount, createEventDispatcher, untrack } from 'svelte';
  import { onAccountChanged } from './accountSignal';
  import { trading, type ArmedOrdersResponse, type ArmedOrder, type ProtectiveStop } from './api';
  import {
    Crosshair, Trash2, RefreshCw, Zap, ShieldAlert, Shield, ShieldOff, ListChecks, Pencil
  } from 'lucide-svelte';
  import { orderTypeExtensions, extensionForTriggerKind } from './orderTypeExtensions';
  import NewOrderDialog from './NewOrderDialog.svelte';
  import LivePriceInline from './LivePriceInline.svelte';
  import OrderActionReview from './OrderActionReview.svelte';
  import ApprovalStrip from './ApprovalStrip.svelte';
  import { orderListNavigation, focusOrderControls, isPointerClick, matchesSide, type OrderSideFilter } from './orderListNavigation';

  
  
  
  
  interface Props {
    refreshTick?: number;
    keyboardMode?: boolean;
    /**
   * Inside Persistent orders (AutoOrdersPanel): the host owns the header, approval strip, search box, history toggle and the
   * empty state, and `show` picks which of this panel's two lists the selected chip asks for.
   */
    embedded?: boolean;
    show?: 'all' | 'triggers' | 'stops' | 'repeat';
    query?: string;
    /** Buy / Sell view filter (Persistent orders). Like `query`, it changes what is SHOWN and counted, never what is selected. */
    side?: OrderSideFilter;
    showHistory?: boolean;
    /** Fired triggers already shown as their keep-working order, so one order is one row. */
    hideArmedIds?: ReadonlySet<string>;
    // Read back by the host (bind:) for its strip, chip counts and single empty state.
    approval?: ArmedOrdersResponse['approval'] | null;
    triggerCount?: number;
    stopCount?: number;
    loaded?: boolean;
    between?: import('svelte').Snippet;
  }

  let {
    refreshTick = 0,
    keyboardMode = false,
    embedded = false,
    show = 'all',
    query = $bindable(''),
    side = 'all',
    showHistory = $bindable(false),
    hideArmedIds = new Set(),
    approval = $bindable(null),
    triggerCount = $bindable(0),
    stopCount = $bindable(0),
    loaded = $bindable(false),
    between
  }: Props = $props();
  /** `select` names a stock the person clicked, so the page can select it as the watchlist does. */
  const dispatch = createEventDispatcher<{ select: string }>();
  function symbolClick(event: MouseEvent, symbol: string) {
    if (keyboardMode && !isPointerClick(event)) focusOrderControls(event);
    else dispatch('select', symbol);
  }
  let review: OrderActionReview = $state()!;
  let reviewing = $state(false);
  let feedback: HTMLParagraphElement = $state()!;
  async function confirmAction(message: string) {
    if (!keyboardMode) return confirm(message);
    reviewing = true;
    try { return await review.ask(message); } finally { reviewing = false; }
  }

  let data: ArmedOrdersResponse | null = $state<ArmedOrdersResponse | null>(null);
  let loading = $state(true);
  let busy = $state(false);
  let error: string | null = $state<string | null>(null);
  let notice: string | null = $state<string | null>(null);
  let selectedOrderIds = $state(new Set<string>());

  export async function load() {
    try {
      data = await trading.armed.list(showHistory);
      approval = data.approval;
      loaded = true;
      const waiting = new Set(data.orders.filter(o => o.state === 'armed' && !o.protectiveStopId).map(o => o.armedId));
      selectedOrderIds = new Set([...selectedOrderIds].filter(id => waiting.has(id)));
      error = null;
    } catch (e) {
      error = e instanceof Error ? e.message : String(e);
    } finally {
      loading = false;
    }
  }

  async function disarm(order: ArmedOrder) {
    if (busy || reviewing) return;
    const armedId = order.armedId;
    if (!await confirmAction(
      `Cancel waiting order ${armedId}?\n\n${order.action} ${order.quantity} ${order.symbol} ${describeFill(order)} ` +
      `(${describeValue(order) ?? 'value unknown'}) on ${describeTrigger(order)}.\n\n` +
      `The order is not placed and the trigger stops being watched.`
    )) return;

    busy = true;
    try {
      const result = await trading.armed.disarm(armedId);
      notice = `Trigger ${result.armedId}: ${result.state}.`;
      await load();
    } catch (e) {
      error = e instanceof Error ? e.message : String(e);
    } finally {
      busy = false;
      feedback?.focus();
    }
  }

  function toggleSelected(armedId: string) {
    const next = new Set(selectedOrderIds);
    if (next.has(armedId)) next.delete(armedId); else next.add(armedId);
    selectedOrderIds = next;
  }

  function toggleSelectAll() {
    const armed = visibleEntries.filter(order => order.state === 'armed');
    selectedOrderIds = armed.length && armed.every(order => selectedOrderIds.has(order.armedId))
      ? new Set()
      : new Set(armed.map(order => order.armedId));
  }

  async function disarmSelected() {
    if (busy || reviewing || !selectedOrderIds.size) return;
    const selected = entries.filter(order => order.state === 'armed' && selectedOrderIds.has(order.armedId)).map(order => ({armedId:order.armedId,symbol:order.symbol,action:order.action,quantity:order.quantity}));
    if (!selected.length) return;
    if (!await confirmAction(
      `Cancel ${selected.length} selected waiting order(s)?\n\n` +
      selected.map(order => `${order.action} ${order.quantity} ${order.symbol} · ${order.armedId}`).join('\n') + '\n\n' +
      'No broker order is cancelled; these waiting local triggers simply stop being watched.'
    )) return;

    busy = true;
    error = null;
    try {
      const results = await Promise.allSettled(selected.map(order => trading.armed.disarm(order.armedId)));
      const confirmed = results.filter(result => result.status === 'fulfilled' && result.value.state === 'cancelled').length;
      notice = `${confirmed} of ${selected.length} waiting trigger(s) confirmed cancelled.`;
      const failed = results.find(result => result.status === 'rejected');
      if (failed?.status === 'rejected') error = `Some outcomes were not confirmed. Refresh and check before retrying. ${failed.reason instanceof Error ? failed.reason.message : String(failed.reason)}`;
      selectedOrderIds = new Set();
      const failure = error;
      await load();
      if (failure) error = failure;
    } catch (e) {
      error = e instanceof Error ? e.message : String(e);
      await load();
    } finally {
      busy = false;
      feedback?.focus();
    }
  }

  const num = (v: number, digits = 2) =>
    v.toLocaleString(undefined, { maximumFractionDigits: digits });

  /**
   * What the trigger is waiting for.
   *
   * A percent trigger reports the level AND the move behind it, because the level alone is not the
   * thing that was armed — it is a projection of a percentage off a reference, and for a trailing
   * order that reference has since moved. Showing only the number would make a trailing stop
   * indistinguishable from a fixed one on the row that is supposed to explain it.
   */
  const describeTrigger = (o: ArmedOrder) => {
    if (o.triggerKind === 'Scheduled')
      return o.activeFromUtc
        ? describePsxDate(o.activeFromUtc)
        : 'a date that was not recorded';

    if (o.triggerKind === 'Event')
      return (o.triggerAlertKind ?? '').replace(/([a-z])([A-Z])/g, '$1 $2');

    const drop = o.triggerKind === 'PercentDrop';
    const comparator = drop || o.triggerKind === 'PriceBelow' ? '≤' : '≥';
    const level = o.triggerPrice != null ? num(o.triggerPrice) : '—';

    if (o.triggerKind !== 'PercentDrop' && o.triggerKind !== 'PercentRise')
      return `${comparator} ${level}`;

    const basis = o.triggerWindowMinutes
      ? ` ${drop ? 'below the high' : 'above the low'} of the last ${o.triggerWindowMinutes} min`
        + (o.windowReference != null ? ` (${num(o.windowReference)})` : ' (waiting for prices)')
      : o.referencePrice != null
        // A trailing reference is the highest price seen since arming for a drop and the LOWEST for a
        // rise. It read "peak" for both, which called a trailing buy's tracked low a peak.
        ? ` ${drop ? 'below' : 'above'} ${o.trailing ? (drop ? 'the high ' : 'the low ') : ''}${num(o.referencePrice)}`
        : '';
    return `${comparator} ${level} — ${o.triggerPercent}%${basis}`;
  };

  /**
   * An order that is armed but not yet WATCHING. Worth its own state on the row: "armed" and "armed
   * but dormant until the 22nd" behave identically to every control on this panel and differently to
   * the market, and an operator scanning for what is live has no other way to tell them apart.
   */
  const notYetActive = (o: ArmedOrder) =>
    o.activeFromUtc != null && new Date(o.activeFromUtc).getTime() > Date.now();

  const describeActivation = (o: ArmedOrder) =>
    o.activeFromUtc ? describePsxDate(o.activeFromUtc) : '';

  /**
   * The price the ORDER goes in at — which is not the trigger, and was previously not shown at all.
   * A limit with no price is called out rather than papered over with the trigger level: the two are
   * separate numbers, and an armed limit that never had a price set will not go in as intended.
   */
  /**
   * A trailing LIMIT is priced when it TRIGGERS, at the price that met the trigger inside its bound —
   * its stored price is only the level as it stood at arming, which the trail has since moved away from.
   */
  const pricedAtTrigger = (o: ArmedOrder) =>
    o.trailing && o.orderType === 'LIMIT'
    && (o.triggerKind === 'PercentDrop' || o.triggerKind === 'PercentRise');

  /**
   * An order whose kind an edition owns (orderTypeExtensions.ts): it can be edited there, and the edition
   * may add a status line under it. Null for every ordinary order and in a community build.
   */
  let extensionFor = $derived((o: ArmedOrder) => extensionForTriggerKind($orderTypeExtensions, o.triggerKind));
  /** The armed order being edited, in the composer opened straight into its edition's editor. */
  let editing: ArmedOrder | null = $state<ArmedOrder | null>(null);

  const describeFill = (o: ArmedOrder) =>
    o.orderType === 'MARKET' ? 'at market'
      : o.triggerKind === 'Rule' && o.price == null ? 'limit set from the price when the rule is met'
      : pricedAtTrigger(o) && o.state === 'armed' ? 'limit at the trigger price'
      : o.price != null ? `@ ${num(o.price)}`
      : 'no price set';

  /** What the order actually commits, which is the number the size is really chosen against. */
  const describeValue = (o: ArmedOrder) => {
    const basis = pricedAtTrigger(o) && o.state === 'armed' ? o.triggerPrice : o.price;
    return basis != null && basis > 0 ? `${num(o.quantity * basis, 0)} PKR` : null;
  };

  /** The optional price rule on a trailing order: a buy's maximum, a sell's minimum. */
  const describeBound = (o: ArmedOrder) =>
    o.priceBound == null ? null
      : o.action === 'BUY' ? `buys only at or below ${num(o.priceBound)}`
      : `sells only at or above ${num(o.priceBound)}`;

  /** A move that triggered outside the price rule, and what unlocks the order again. */
  const describeSkip = (o: ArmedOrder) =>
    o.skippedReference == null ? null
      : o.triggerKind === 'PercentRise'
        ? `Waiting for a new low below ${num(o.skippedReference)} after a skip`
        : `Waiting for a new high above ${num(o.skippedReference)} after a skip`;

  const when = (iso: string | null) => iso ? new Date(iso).toLocaleString() : '—';

  // ── Protective stops ─────────────────────────────────────────────────────

  /**
   * Stops get their own section rather than nesting under their entry. Once an entry fills it is no
   * longer `armed`, so the default view filters it out — nesting would hide precisely the stops that
   * matter, the live ones.
   */
  // Embedded, the host's one search box covers stops too; standalone, protection is always shown.
  let stops = $derived((data?.protectiveStops ?? []).filter(s => matchesSide('SELL', side) && (!embedded || !keyboardMode
    || `${s.symbol} stop sell ${s.state} ${s.stopId}`.toLowerCase().includes(query.trim().toLowerCase()))));

  /** The local backstops are shown as part of their stop, not as loose triggers in the main list. */
  let entries = $derived((data?.orders ?? []).filter(o => !o.protectiveStopId && !hideArmedIds.has(o.armedId)));
  let sideEntries = $derived(entries.filter(o => matchesSide(o.action, side)));
  // Writes the bound prop, so it stays an effect rather than a derived value.
  $effect.pre(() => {
    triggerCount = sideEntries.length;
  });
  $effect.pre(() => {
    stopCount = stops.length;
  });
  let showTriggers = $derived(show === 'all' || show === 'triggers');
  let showStops = $derived(show === 'all' || show === 'stops');
  let visibleEntries = $derived(sideEntries.filter(o => !keyboardMode || `${o.symbol} ${o.action} ${o.state} ${o.armedId}`.toLowerCase().includes(query.trim().toLowerCase())));
  let selectableEntries = $derived(entries.filter(order => order.state === 'armed'));
  let selectedCount = $derived(selectableEntries.filter(order => selectedOrderIds.has(order.armedId)).length);
  let allSelected = $derived(visibleEntries.some(o => o.state === 'armed') && visibleEntries.filter(o => o.state === 'armed').every(o => selectedOrderIds.has(o.armedId)));

  /**
   * Where the protection actually IS, which is the only thing worth reading on this row. "Armed" is
   * not an answer: a stop resting at the broker survives this process dying, and one that is merely
   * intended does not.
   */
  const describeCover = (s: ProtectiveStop) =>
    s.state === 'closed' ? { text: 'closed', tone: 'off' as const }
      : s.state === 'pending_fill'
        ? s.baselineQuantity == null
          ? { text: 'cannot confirm the fill — needs you', tone: 'warn' as const }
          : { text: 'waiting for the entry to fill', tone: 'idle' as const }
      : s.restingToday
        ? { text: `resting at the broker · ${s.placedQuantity} sh`, tone: 'on' as const }
        : { text: 'not at the broker yet — local backstop only', tone: 'warn' as const };

  async function disarmStop(stop: ProtectiveStop) {
    if (busy || reviewing) return;
    const stopId = stop.stopId;
    if (!await confirmAction(
      `Stop managing protective stop ${stopId}?\n\n` +
      `SELL ${stop.desiredQuantity || '—'} ${stop.symbol} at ${stop.stopTrigger}.\n\n` +
      (stop.restingToday
        ? `A native stop is ALREADY RESTING at the broker for today and cannot be cancelled from ` +
          `here — you must cancel it in the portal yourself.`
        : `No native stop is resting at the broker for this session.`)
    )) return;

    busy = true;
    try {
      const result = await trading.stops.disarm(stopId);
      notice = result.message;
      await load();
    } catch (e) {
      error = e instanceof Error ? e.message : String(e);
    } finally {
      busy = false;
    }
  }

  let lastTick = $state(0);
  $effect.pre(() => {
    // Reads only what the old `$:` named; the call is untracked so its own bookkeeping cannot re-trigger it.
    const tick = refreshTick, seen = lastTick, busy = loading;
    untrack(() => { if (tick !== seen) { lastTick = tick; if (!busy) load(); } });
  });

  // A fired order, a filled entry or a cancelled stop changes this list too: re-read with the portfolio.
  onMount(() => { load(); return onAccountChanged(load); });
</script>

{#if editing}
  {#key editing.armedId}
    <NewOrderDialog editArmedOrder={editing} on:close={() => editing = null} on:changed={load} />
  {/key}
{/if}

<section class="armed-panel" class:embedded use:orderListNavigation={keyboardMode}>
  {#if !embedded}
  <header>
    <div class="head-copy">
      <Crosshair size={15} />
      <div>
        <b>Waiting orders {#if data?.orders.length}<span class="count">{data.orders.filter(o => o.state === 'armed').length}</span>{/if}</b>
        <span>Scheduled orders and orders waiting for a price or event</span>
      </div>
    </div>
    <div class="head-actions">
      <label class="toggle">
        <input type="checkbox" bind:checked={showHistory} onchange={load} /> show history
      </label>
      <button class="btn btn-ghost" onclick={load} disabled={busy}><RefreshCw size={13} /> Refresh</button>
    </div>
  </header>

  {#if data}
    <!-- Approval state sits with the triggers because an armed order that cannot be approved will not
         fire, and that pairing is the first thing to check when one does not. -->
    <ApprovalStrip approval={data.approval} on:changed={load}/>
  {/if}
  {/if}

  <p class="line" class:danger={!!error} role="status" tabindex="-1" bind:this={feedback}>{error ?? notice ?? ''}</p>
  {#if keyboardMode && !embedded}
    <label class="order-filter">Find trigger <input type="search" bind:value={query} aria-label="Find waiting order" placeholder="Symbol, state or trigger ID"/></label>
    <p class="line">↑ ↓ / Home / End navigate rows · Enter focuses row controls · Tab reaches actions. Selection can include filtered-out rows; review lists every target.</p>
  {/if}

  {#if showTriggers && !loading && selectableEntries.length}
    <div class="bulk-actions">
      <label>
        <input type="checkbox" checked={allSelected} onchange={toggleSelectAll} />
        <ListChecks size={12} /> {allSelected ? 'Clear selection' : keyboardMode ? 'Select visible waiting' : 'Select all waiting'}
      </label>
      <span>{selectedCount} selected</span>
      <button class="btn btn-danger" onclick={disarmSelected} disabled={!selectedCount || busy}>
        <Trash2 size={13} /> Cancel selected
      </button>
    </div>
  {/if}

  {#if loading}
    {#if !embedded}<p class="line">Loading…</p>{/if}
  {:else if !entries.length && !stops.length}
    {#if !embedded}
    <p class="empty">
      No waiting orders. Use New Order to schedule a buy or sell for a date.
      For a price condition, choose a chart level or "sell if it drops"; alerts can create event conditions.
    </p>
    {/if}
  {:else if showTriggers && sideEntries.length}
    {#if embedded && show === 'all'}<h3 class="group"><Crosshair size={13}/> On a trigger</h3>{/if}
    <ul class="list">
      {#each visibleEntries as order (order.armedId)}
        <li class="row {order.state}" data-order-row>
          {#if order.state === 'armed'}
            <label class="row-select" title="Select waiting trigger">
              <input
                type="checkbox"
                checked={selectedOrderIds.has(order.armedId)}
                onchange={() => toggleSelected(order.armedId)}
                aria-label="Select {order.symbol} trigger"
              />
            </label>
          {/if}
          <div class="body">
            <!-- The ORDER first (size, price, what it commits), the trigger second. The trigger is
                 when it goes in; this line is what goes in, and reading the card without it meant
                 sizing was invisible. -->
            <div class="row-1">
              <button class="symbol row-focus" data-order-focus={keyboardMode ? '' : undefined} title={`Show ${order.symbol} on the chart`}
                aria-label={keyboardMode ? `Controls for ${order.symbol} ${order.action} trigger ${order.armedId}, ${order.state}` : `Show ${order.symbol} on the chart`}
                onclick={e => symbolClick(e, order.symbol)}>{order.symbol}</button>
              <LivePriceInline symbol={order.symbol} fallbackChange={null} />
              <span class="side {order.action.toLowerCase()}">{order.action}</span>
              <span class="qty">{order.quantity}</span>
              <span class="at" class:missing={order.price == null && order.orderType !== 'MARKET'}>
                {describeFill(order)}
              </span>
              <span class="type">{order.orderType}</span>
              {#if describeValue(order)}<span class="value">≈ {describeValue(order)}</span>{/if}
              {#if order.state !== 'armed'}<span class="chip">{order.state}</span>{/if}
            </div>
            <div class="row-2">
              {#if order.triggerKind === 'Rule'}
                fires when {order.conditionSummary ?? 'its rule is met'}
              {:else if order.triggerKind === 'Scheduled'}
                eligible from {describeTrigger(order)}, at the first market-open check before expiry
              {:else}
                fires when {order.triggerKind === 'Event' ? 'event' : 'price'} {describeTrigger(order)}
                {#if order.activeFromUtc} · not before {describeActivation(order)}{/if}
              {/if}
              {#if order.notOnWatchlist && order.state === 'armed'}
                <span class="chip off-list" title="{order.symbol} is not on your watchlist, so this order is kept but will not fire. Add {order.symbol} to the watchlist to make it active again.">not on watchlist · won't fire</span>
              {/if}
              {#if notYetActive(order) && order.state === 'armed'}
                <span class="chip scheduled">waiting for {describeActivation(order)}</span>
              {/if}
              {#if order.trailing}<span class="chip trail">trailing</span>{/if}
              {#if order.triggerWindowMinutes}<span class="chip trail">recent {order.triggerWindowMinutes}-min window</span>{/if}
              {#if order.persistentUntilFilled}<span class="chip">keep working after trigger</span>{/if}
              {#if describeBound(order)} · {describeBound(order)}{/if}
              {#if order.state === 'armed' && describeSkip(order)}
                <span class="chip scheduled" title="The trail triggered outside your price range, so that move was skipped. It submits only after a strictly new {order.triggerKind === 'PercentRise' ? 'low' : 'high'} and a fresh move from it.">{describeSkip(order)}</span>
              {/if}
              {#if order.pullbackPrice != null}
                · pulls back below {num(order.pullbackPrice)}
                <span class="chip" title="Fires ahead of its limit for a place in the queue. If the price falls to this level while the sell rests, it is cancelled, the protective stop is put back over the whole holding, and the order re-arms.">early fire{order.pullbackCount ? ` · pulled back ${order.pullbackCount}×` : ''}</span>
              {/if}
              {#if order.orderType === 'STOPLOSS' && order.limitPrice != null}
                · stop limit {num(order.limitPrice)}
              {/if}
            </div>
            <div class="meta">
              saved {when(order.armedUtc)}
              {#if order.expiresUtc} · expires {new Date(order.expiresUtc).toLocaleDateString()}{/if}
              {#if order.executionId} · execution {order.executionId}{/if}
            </div>
            {#if order.note}<p class="note">{order.note}</p>{/if}
            {#if order.state === 'armed' && extensionFor(order)?.armedRowDetail}
              {@const SvelteComponent = extensionFor(order)?.armedRowDetail}
              <SvelteComponent {order} />
            {/if}
            {#if order.stateReason}<p class="reason">{order.stateReason}</p>{/if}
          </div>
          {#if order.state === 'armed' && extensionFor(order)}
            <button class="icon" title="Edit this order" aria-label={`Edit ${order.symbol} waiting order ${order.armedId}`} onclick={() => editing = order} disabled={busy || reviewing}>
              <Pencil size={13} />
            </button>
          {/if}
          {#if order.state === 'armed'}
            <button class="icon danger" title="Cancel waiting order" aria-label={`Cancel ${order.symbol} waiting order ${order.armedId}`} onclick={() => disarm(order)} disabled={busy || reviewing}>
              <Trash2 size={13} />
            </button>
          {/if}
        </li>
      {/each}
    </ul>
    {#if sideEntries.length && !visibleEntries.length}<p class="line">No triggers match this filter.{#if side !== 'BUY'} Protection below is always shown.{/if}</p>{/if}
  {/if}

  <!-- Persistent orders puts its "Repeat until filled" list here, between the triggers that feed it and the
       stop-loss that protects what it buys. -->
  {@render between?.()}

  {#if showStops && stops.length}
    <div class="stops">
      {#if !embedded || show === 'all'}<h3><Shield size={13} /> {embedded ? 'Stop-loss' : 'Protection'}</h3>{/if}
      <ul class="list">
        {#each stops as stop (stop.stopId)}
          {@const cover = describeCover(stop)}
          <li class="row stop {cover.tone}" data-order-row>
            <div class="body">
              <div class="row-1">
                <button class="symbol row-focus" data-order-focus={keyboardMode ? '' : undefined} title={`Show ${stop.symbol} on the chart`}
                  aria-label={keyboardMode ? `Controls for ${stop.symbol} protective stop ${stop.stopId}` : `Show ${stop.symbol} on the chart`}
                  onclick={e => symbolClick(e, stop.symbol)}>{stop.symbol}</button>
                <LivePriceInline symbol={stop.symbol} fallbackChange={null} />
                <span class="side sell">STOP</span>
                {#if stop.desiredQuantity}<span class="qty">{stop.desiredQuantity}</span>{/if}
                <span class="at">@ {num(stop.stopTrigger)}</span>
                <span class="type">limit {num(stop.stopLimit)}</span>
                {#if !stop.recurring}<span class="chip">one session</span>{/if}
                {#if stop.sellAtMarketIfMissed}<span class="chip">market if missed</span>{/if}
              </div>
              <!-- Where the protection actually is. "Armed" would not distinguish an order resting
                   at the exchange from an intention held in this process. -->
              <div class="row-2 cover {cover.tone}">
                {#if cover.tone === 'on'}<Shield size={11} />{:else}<ShieldOff size={11} />{/if}
                {cover.text}
              </div>
              <div class="meta">
                {#if stop.lastPlacedSessionDate}last placed {stop.lastPlacedSessionDate} · {/if}
                {stop.recurring ? 're-placed each session' : 'not re-placed'}
                {#if stop.lastOrderNo} · order no {stop.lastOrderNo}{/if}
              </div>
              {#if stop.stateReason}<p class="reason">{stop.stateReason}</p>{/if}
            </div>
            {#if stop.state !== 'closed'}
              <button class="icon danger" title="Disarm this stop" aria-label={`Disarm ${stop.symbol} protective stop ${stop.stopId}`}
                      onclick={() => disarmStop(stop)} disabled={busy}>
                <Trash2 size={13} />
              </button>
            {/if}
          </li>
        {/each}
      </ul>
      <p class="caveat">
        <ShieldAlert size={12} />
        A stop resting at the broker fires on its own. One that is not yet placed depends on AgentFox
        running — and nothing here can cancel an order already resting at the broker.
      </p>
    </div>
  {/if}

  {#if data && showTriggers && (!embedded || entries.length)}<p class="caveat"><Zap size={12} /> {data.caveat}</p>{/if}
</section>
{#if keyboardMode}<OrderActionReview bind:this={review}/>{/if}

<style>
  .row-focus { background:none; border:0; padding:0; cursor:pointer; font-size:inherit; }
  .row-focus:hover { color:var(--primary); text-decoration:underline; }
  [data-order-row]:focus-visible, button:focus-visible, input:focus-visible { outline:2px solid var(--primary); outline-offset:-2px; }
  .order-filter { display:flex; align-items:center; gap:.5rem; font-size:.75rem; color:var(--text-2); }
  .order-filter input { min-width:0; padding:.35rem; border:1px solid var(--border-md); border-radius:4px; background:var(--surface-2); color:var(--text); }
  .armed-panel {
    background: var(--surface); border: 1px solid var(--border); border-radius: var(--radius);
    padding: 1rem; display: flex; flex-direction: column; gap: .7rem; margin-bottom: 1.25rem;
  }
  .armed-panel.embedded { background:none; border:0; border-radius:0; padding:0; margin:0; }
  .group { margin:0; display:flex; align-items:center; gap:.35rem; font-size:.74rem; font-weight:600; color:var(--text-2); }
  .armed-panel.embedded .line:empty { display:none; }
  /* The host panel scrolls; a second scroll box inside it hid rows in the merged view. */
  .armed-panel.embedded .list { max-height:none; overflow:visible; }
  header { display: flex; justify-content: space-between; align-items: flex-start; gap: 1rem; flex-wrap: wrap; }
  .head-copy { display: flex; gap: .55rem; align-items: flex-start; color: var(--primary); }
  .head-copy div { display: flex; flex-direction: column; gap: .2rem; }
  .head-copy b { color: var(--text); font-size: .9rem; display: flex; align-items: center; gap: .4rem; }
  .head-copy span { color: var(--text-3); font-size: .72rem; }
  .count { background: var(--warning); color: #0c0d10; border-radius: 999px; font-size: .65rem;
           padding: .05rem .35rem; font-weight: 700; }
  .head-actions { display: flex; align-items: center; gap: .6rem; flex-wrap: wrap; }
  .head-actions .btn { display: flex; align-items: center; gap: .35rem; }
  .toggle { display: flex; align-items: center; gap: .3rem; color: var(--text-3); font-size: .7rem; cursor: pointer; }


  .line { margin: 0; color: var(--text-3); font-size: .73rem; }
  .line.danger { color: var(--danger); }
  .bulk-actions { display:flex; align-items:center; gap:.5rem; flex-wrap:wrap; padding:.4rem .5rem;
                  background:var(--surface-2); border:1px solid var(--border); border-radius:var(--radius-sm);
                  color:var(--text-3); font-size:.68rem; }
  .bulk-actions label { display:flex; align-items:center; gap:.3rem; color:var(--text-2); cursor:pointer; }
  .bulk-actions .btn { margin-left:auto; display:flex; align-items:center; gap:.3rem; padding:.32rem .5rem; }
  .empty { margin: 0; color: var(--text-3); font-size: .74rem; padding: .9rem 0; text-align: center; line-height: 1.6; }

  .list { list-style: none; margin: 0; padding: 0; display: flex; flex-direction: column; gap: .3rem;
          max-height: 300px; overflow-y: auto; }
  .row { display: flex; gap: .4rem; align-items: flex-start; background: var(--surface-2);
         border-radius: var(--radius-sm); border-left: 3px solid var(--warning); padding: .1rem; }
  .row.fired { border-left-color: var(--success); opacity: .7; }
  .row.cancelled, .row.expired { border-left-color: var(--text-3); opacity: .55; }
  .row.failed { border-left-color: var(--danger); }
  .row-select { padding:.65rem 0 0 .4rem; display:flex; cursor:pointer; }

  .body { flex: 1; padding: .45rem .55rem; display: flex; flex-direction: column; gap: .2rem; min-width: 0; }
  .row-1 { display: flex; align-items: center; gap: .4rem; flex-wrap: wrap; font-size: .76rem; }
  .symbol { font-family: ui-monospace, monospace; font-weight: 600; color: var(--text); }
  .side.sell { color: var(--danger); font-weight: 600; }
  .side.buy { color: var(--success); font-weight: 600; }
  .qty { color: var(--text); font-weight: 600; }
  .at { color: var(--text); font-family: ui-monospace, monospace; }
  .at.missing { color: var(--danger); font-family: inherit; font-size: .7rem; }
  .type { color: var(--text-3); font-size: .7rem; }
  .value { color: var(--text-2); font-size: .7rem; margin-left: auto; }
  .row-2 { color: var(--text-2); font-size: .71rem; }
  .chip { font-size: .6rem; padding: .05rem .35rem; border-radius: 999px;
          border: 1px solid var(--border-md); color: var(--text-3); }
  .chip.trail { color: var(--primary); border-color: color-mix(in srgb, var(--primary) 40%, transparent); }
  /* Dormant, not live. Deliberately cooler than .trail: a scheduled order is the one row on this
     panel that is doing nothing yet, and it should not compete with the ones that are. */
  .chip.scheduled { color: var(--text-2); border-style: dashed; }
  .chip.off-list { color: var(--warning); border-color: color-mix(in srgb, var(--warning) 45%, transparent); }
  .meta { color: var(--text-3); font-size: .65rem; }
  .note { margin: 0; color: var(--text-2); font-size: .71rem; }
  .reason { margin: 0; color: var(--warning); font-size: .69rem; line-height: 1.45; }

  .stops { display: flex; flex-direction: column; gap: .4rem; }
  .stops h3 { margin: 0; font-size: .74rem; color: var(--text-2); font-weight: 600;
              display: flex; align-items: center; gap: .35rem; }
  .row.stop { border-left-color: var(--text-3); }
  .row.stop.on { border-left-color: var(--success); }
  .row.stop.warn { border-left-color: var(--warning); }
  .row.stop.off { border-left-color: var(--text-3); opacity: .55; }
  .cover { display: flex; align-items: center; gap: .3rem; }
  .cover.on { color: var(--success); }
  .cover.warn { color: var(--warning); }
  .cover.idle, .cover.off { color: var(--text-3); }

  .icon { background: none; border: 0; cursor: pointer; color: var(--text-3);
          padding: .4rem; border-radius: var(--radius-sm); display: flex; }
  .icon:hover { background: var(--surface-3); }
  .icon.danger:hover { color: var(--danger); }

  .caveat { margin: 0; color: var(--text-3); font-size: .67rem; display: flex; gap: .3rem;
            align-items: flex-start; line-height: 1.5; }
</style>
