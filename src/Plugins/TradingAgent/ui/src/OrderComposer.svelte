<script lang="ts">
  import { createEventDispatcher, onMount, onDestroy, tick, untrack } from 'svelte';
  import { psxDateInput, scheduleDateError } from './orderSchedule';
  import { trailBoundBlock } from './trailingBound';
  import { startingPriceDrift } from './startingPrice';
  import AmountInWords from './AmountInWords.svelte';
  import { uncertainOrderFailure, isOrderReviewKey } from './orderReview';
  import {
    trading, percentTriggerLevel, ApiError,
    type OrderIntentDefinition, type OrderIntentRegistryResponse, type WatchlistEntry,
    type TriggerKind, type ArmOrderRequest, type BrokerAccountSnapshot,
    type LiveEntryConflict, type ArmedOrder
  } from './api';
  import { orderTypeExtensions, extensionForTriggerKind, type OrderTypeExtension, type ExtensionPrefill } from './orderTypeExtensions';
  import {
    ShoppingCart, X, AlertTriangle, RefreshCw, Check, CheckCircle2, BriefcaseBusiness, Wallet
  } from 'lucide-svelte';
  import { livePriceLabel, useLivePrices } from './livePrices';
  import { announceAccountChanged } from './accountSignal';
  import { holdingValuation } from './holdingValuation';
  import { composerStateFor, type CleanNewOrderPrefill } from './newOrderPrefill';
  import { portal } from './portal';

  
  
  
  
  interface Props {
    selectedSymbol?: string | null;
    /**
   * Optional side requested by a nearby trading affordance, such as a portfolio-row Buy/Sell
   * button. The server-owned registry still decides which concrete instruction represents that
   * side; taking the first matching entry preserves its ordering as the source of truth.
   */
    selectedAction?: 'BUY' | 'SELL' | null;
    /**
   * A starting form handed in by a sibling (see `newOrderPrefill.ts`): the order shape, size and prices
   * a person would otherwise choose and type by hand. It fills the form and nothing more — the person
   * still reviews the summary and presses the button. Read once, when the composer opens.
   */
    prefill?: CleanNewOrderPrefill | null;
    docked?: boolean;
    /** Compact, shares-only limit ticket. Validation, confirmation and submission stay shared. */
    quick?: boolean;
    /**
   * Opens straight into the edition editor that owns this armed order's kind (orderTypeExtensions.ts),
   * to edit it. Back then closes rather than returning to a composer the person never opened.
   */
    editArmedOrder?: ArmedOrder | null;
  }

  let {
    selectedSymbol = null,
    selectedAction = null,
    prefill = null,
    docked = false,
    quick = false,
    editArmedOrder = null
  }: Props = $props();

  const dispatch = createEventDispatcher<{ close: void; changed: void; attention: void }>();
  let dialogElement: HTMLDivElement = $state()!;
  let reviewDialog: HTMLDialogElement = $state()!;
  let reviewText = $state('');
  let reviewTitle = $state('');
  let reviewAction = $state('');
  let reviewing = $state(false);
  let resolveReview: ((accepted:boolean) => void) | null = null;
  let reviewReturnFocus: HTMLElement | null = null;
  let mounted = true;

  export function focusComposer() {
    const target = dialogElement?.querySelector<HTMLElement>('.outcome, .error, input, select');
    (target ?? dialogElement)?.focus();
  }
  async function confirmAction(title:string, text:string, action:string): Promise<boolean> {
    if (!docked) return confirm(text);
    if (reviewing) return false;
    reviewTitle = title; reviewText = text; reviewAction = action;
    reviewReturnFocus = document.activeElement as HTMLElement;
    reviewing = true;
    const answer = new Promise<boolean>(resolve => resolveReview = resolve);
    await tick();
    if (!mounted) { finishReview(false); return false; }
    reviewDialog.showModal();
    // Default to going back; a held Enter key must never acknowledge a trading operation.
    reviewDialog.querySelector<HTMLButtonElement>('button')?.focus();
    return answer;
  }
  function finishReview(accepted:boolean) {
    reviewDialog?.close();
    reviewing = false;
    const resolve = resolveReview; resolveReview = null;
    resolve?.(accepted);
    void tick().then(() => { if (reviewReturnFocus?.isConnected) reviewReturnFocus.focus(); });
  }
  /**
   * An edition's order type (orderTypeExtensions.ts) has the composer's body while it is open: one dialog,
   * one set of controls. The composer's own fields keep their values underneath for Back.
   */
  let activeExtension: OrderTypeExtension | null = $state<OrderTypeExtension | null>(null);
  /**
   * What the extension's editor asked the header badge to say instead of "BUY ORDER" (its `badge` event), e.g. "RULE ALERT"
   * for an editor that can set something that is not an order. Null shows the side, as before; it resets whenever the
   * editor changes, so one editor's word never outlives it.
   */
  let extensionBadge: string | null = $state<string | null>(null);
  /** What a prefill handed the extension's editor (its condition document); pressing the tile yourself starts blank. */
  let extensionPrefill: ExtensionPrefill | null = $state<ExtensionPrefill | null>(null);
  function openExtension(extension: OrderTypeExtension) {
    if (busy || releasing || reviewing) return;
    error = null; blockedSell = null; duplicateEntry = null;
    extensionPrefill = null;
    extensionBadge = null;
    activeExtension = extension;
  }
  function leaveExtension() {
    if (editArmedOrder) { dispatch('close'); return; }
    extensionBadge = null;
    activeExtension = null;
    void tick().then(() => { if (mounted) focusComposer(); });
  }
  function extensionDone(event: CustomEvent<{ title?: string; detail?: string }>) {
    result = { ok: true, title: event.detail?.title ?? 'Saved', detail: event.detail?.detail ?? '' };
    extensionBadge = null;
    activeExtension = null;
    dispatch('changed');
  }
  async function closeComposer() {
    if (busy || releasing || reviewing) return;
    if (docked && !result && (choice || quantity != null || orderValue != null || activeExtension)
      && !await confirmAction('Discard order draft?', 'Discard this in-memory draft? No order will be submitted or cancelled.', 'Discard draft')) return;
    dispatch('close');
  }
  async function reviewOrder() {
    if (loading || reviewing || busy || releasing || result) return;
    await submit();
    if (error || result) {
      dispatch('attention');
      await tick();
      requestAnimationFrame(() => dialogElement?.querySelector<HTMLElement>('.outcome, .error')?.focus());
    }
  }
  function composerKey(event:KeyboardEvent) {
    if (!docked || event.defaultPrevented || !isOrderReviewKey(event)) return;
    event.preventDefault(); event.stopPropagation(); void reviewOrder();
  }
  function reviewKey(event:KeyboardEvent) {
    if (event.isComposing || (event.key === 'Enter' && (event.repeat || event.ctrlKey || event.metaKey))) event.preventDefault();
    event.stopPropagation();
  }
  onDestroy(() => { mounted = false; resolveReview?.(false); resolveReview = null; });
  let registry: OrderIntentRegistryResponse | null = $state<OrderIntentRegistryResponse | null>(null);
  let symbols: WatchlistEntry[] = $state([]);
  let choice: OrderIntentDefinition | null = $state<OrderIntentDefinition | null>(null);
  // svelte-ignore state_referenced_locally -- the form's starting value, from the props it opens with (as before)
  let symbol = $state(selectedSymbol ?? '');
  // svelte-ignore state_referenced_locally -- the form's starting value, from the props it opens with (as before)
  let draftTicker = symbol.trim().toUpperCase();
  let sizeMode: 'shares' | 'value' = $state<'shares' | 'value'>('shares');
  let quantity: number | null = $state<number | null>(null);
  let orderValue: number | null = $state<number | null>(null);
  let currentPrice: number | null = $state<number | null>(null);
  let triggerReferencePrice: number | null = $state<number | null>(null);
  /**
   * The symbol the price fields were last seeded from.
   *
   * `applySuggestedPrices` deliberately never chases the market once a person has typed a number, and
   * that is right for a re-quote of the SAME instrument. It was wrong across a symbol CHANGE: the
   * previous stock's price stayed in the limit field while the "Latest price" readout beside it updated,
   * so the two disagreed and the stale one was the one being submitted. Reported live 2026-09-01 —
   * a SELL limit of 104 left over from another symbol, against a SYS market around 124.
   */
  let pricedSymbol: string | null = null;
  let price: number | null = $state<number | null>(null);
  let triggerPrice: number | null = $state<number | null>(null);
  let limitPrice: number | null = $state<number | null>(null);
  let triggerPercent: number | null = $state<number | null>(null);
  let triggerWindowMinutes: number | null = $state<number | null>(null);
  let activeFromDate = $state('');
  let expiresInDays = $state(30);
  let persistentUntilFilled = $state(false);
  /** A trailing order's optional worst price: the maximum for a BUY, the minimum for a SELL. */
  let priceBound: number | null = $state<number | null>(null);
  let loading = $state(true);
  let quoteBusy = $state(false);
  let holdingBusy = $state(false);
  let holdingLoaded = $state(false);
  let account: BrokerAccountSnapshot | null = $state<BrokerAccountSnapshot | null>(null);
  let holdingError: string | null = $state<string | null>(null);
  let quantityWasEdited = $state(false);
  let attachStop = $state(false);
  let stopTrigger: number | null = $state<number | null>(null);
  let stopLimit: number | null = $state<number | null>(null);
  let stopRecurring = $state(true);
  let stopMarketIfMissed = $state(false);
  let busy = $state(false);
  let error: string | null = $state<string | null>(null);
  let result: { ok: boolean; title: string; detail: string; executionId?: string } | null = $state<{ ok: boolean; title: string; detail: string; executionId?: string } | null>(null);

  /**
   * Set when a SELL was refused because this system's OWN protective stop is holding the shares.
   *
   * The broker sizes every SELL against custody minus the quantity already committed to resting
   * SELLs, so a stop covering the whole holding refuses even a sell that only REDUCES the position.
   * The automated path has always stood its own stop down for such a sell; selling by hand had no
   * equivalent, so the operator met a refusal on shares they could see they owned and no way through
   * short of disarming the stop for good. `blockedSell` carries what is needed to offer the same
   * courtesy: stand the stop down, place the sell, and let the recurring pass put the stop back over
   * whatever remains.
   */
  let blockedSell: { symbol: string; quantity: number; stops: string[] } | null = $state<{ symbol: string; quantity: number; stops: string[] } | null>(null);
  let releasing = $state(false);

  /**
   * Set when the server found a keep-working instruction on this symbol and side that is still live.
   *
   * A keep-working order that meets a broker refusal does NOT stop — it backs off and retries on its
   * own, for minutes. That is deliberate and correct, and it is also invisible from this dialog, so
   * an operator reading a failure places a replacement and the account ends up with both. Measured
   * 2026-09-21 on MWMP: two entries 42 seconds apart, a position twice the intended size, and only
   * one of the two attached stops covering anything.
   *
   * It is a warning, never a gate — "Place both" sends the same request with the acknowledgement on.
   * A second entry on a name is an ordinary thing to want; the point is that a person saw this.
   */
  let duplicateEntry: { message: string; entries: LiveEntryConflict[] } | null = $state<{ message: string; entries: LiveEntryConflict[] } | null>(null);
  // One id per ORDER, not per ticket: the server deduplicates on it, so a retry of an unknown outcome is caught,
  // and a new id after every definite answer makes the next click a new order rather than a replay of this one.
  const freshRequestId = () => `${Date.now()}-${Math.random().toString(16).slice(2)}`;
  let clientRequestId = freshRequestId();

  const money = (value: number) => value.toLocaleString(undefined, { maximumFractionDigits: 2 });
  const when = (value: string) => new Date(value).toLocaleString();
  const livePrices = useLivePrices();
  let livePriceStore = $derived(livePrices.quote(symbol));
  type Side = OrderIntentDefinition['action'];
  const commonGroups = ['limit', 'market', 'trailing', 'price'];
  const groupLabels: Record<string, string> = {
    limit: 'At my price', market: 'At market', trailing: 'Trailing',
    price: 'Wait for a price', schedule: 'Schedule', recent: 'Recent % move'
  };
  // svelte-ignore state_referenced_locally -- the form's starting value, from the props it opens with (as before)
  let side: Side = $state(selectedAction ?? 'BUY');

  function intentGroup(intent: OrderIntentDefinition): string {
    if (intent.requiresActivationDate) return 'schedule';
    if (intent.trailing) return 'trailing';
    if (intent.defaultWindowMinutes != null) return 'recent';
    if (intent.priceField === 'trigger-and-limit') return 'price';
    if (intent.submission === 'immediate' && intent.orderType === 'LIMIT') return 'limit';
    if (intent.submission === 'immediate' && intent.orderType === 'MARKET') return 'market';
    return intent.id;
  }

  function chooseSide(next: Side) {
    if (next === side) return;
    side = next;
    choice = null;
    quantity = null;
    quantityWasEdited = false;
    sizeMode = 'shares';
    orderValue = null;
    persistentUntilFilled = false;
    blockedSell = null;
    duplicateEntry = null;
    error = null;
  }

  function chooseGroup(group: string) {
    if (selectedGroup === group) return;
    const intent = sideIntents.find(item => intentGroup(item) === group);
    if (intent) choose(intent);
  }

  function variantLabel(intent: OrderIntentDefinition): string {
    if (intentGroup(intent) !== 'price') return intent.label;
    return intent.triggerKind === 'PriceAbove' ? 'At or above' : 'At or below';
  }

  onMount(async () => {
    dialogElement.focus();
    if (editArmedOrder) {
      extensionBadge = null;
      activeExtension = extensionForTriggerKind($orderTypeExtensions, editArmedOrder.triggerKind);
      symbol = editArmedOrder.symbol;
      if (editArmedOrder.action === 'BUY' || editArmedOrder.action === 'SELL') side = editArmedOrder.action;
      if (!activeExtension) error = 'This order cannot be edited here: the editor for its kind is not installed.';
    }
    try {
      // Independent failure domains: the watchlist is a symbol-picker convenience, while the
      // order-intent registry is what actually renders the "choose what you want to happen" grid.
      // A slow/failed watchlist (e.g. a cold dashboard load contending for the same DB and an
      // uncached upstream quote fetch) must not block order placement entirely — only degrade the
      // symbol datalist to free-text entry.
      const [intentResult, watchlistResult] = await Promise.allSettled([
        trading.orderIntents(), trading.watchlist.list()
      ]);
      if (intentResult.status === 'rejected') throw intentResult.reason;
      registry = intentResult.value;
      if (prefill) applyPrefill(prefill, registry.intents);
      else if (selectedAction) {
        side = selectedAction;
        const initialIntent = registry.intents.find(item => item.action === selectedAction
          && (!quick || (item.submission === 'immediate' && item.orderType === 'LIMIT' && item.priceField === 'limit')));
        if (initialIntent) choose(initialIntent);
        else if (quick) throw new Error(`A quick ${selectedAction.toLowerCase()} limit order is unavailable. Use New Order to see the available choices.`);
      }
      if (watchlistResult.status === 'fulfilled') {
        symbols = watchlistResult.value.entries.filter(entry => entry.tradable);
        if (!symbol) symbol = symbols[0]?.symbol ?? '';
      } else {
        error = `Watchlist unavailable (symbol picker has no suggestions): ${
          watchlistResult.reason instanceof Error ? watchlistResult.reason.message : String(watchlistResult.reason)
        }`;
      }
      if (symbol) await refreshQuote();
    } catch (e) {
      error = e instanceof Error ? e.message : String(e);
    } finally {
      loading = false;
      if (docked && mounted) { await tick(); focusComposer(); }
    }
  });

  /**
   * Sets the form as a person would by hand: the side, then the order shape, then the numbers. A field
   * the request left out keeps the composer's own suggestion; a shape this server does not offer leaves
   * the side chosen and the shape grid for the person to pick from.
   */
  function applyPrefill(request: CleanNewOrderPrefill, intents: OrderIntentDefinition[]) {
    if (request.kind === 'extension') {
      // An edition's order type: its editor takes the body, as pressing its tile would, starting from the given document.
      side = request.action;
      const extension = extensionForTriggerKind($orderTypeExtensions, request.triggerKind);
      if (!extension) {
        error = 'This order needs an order type that is not available here, so it opened as an ordinary New Order.';
        return;
      }
      if (request.quantity != null) { quantity = request.quantity; quantityWasEdited = true; }
      if (request.price != null) price = request.price;
      extensionPrefill = {
        conditionSpec: request.conditionSpec ?? '',
        expiresInDays: request.expiresInDays ?? null,
        keepWorking: request.keepWorking === true
      };
      extensionBadge = null;
      activeExtension = extension;
      return;
    }
    const state = composerStateFor(request, intents);
    side = state.side;
    if (!state.intent) return;
    choose(state.intent);
    if (state.quantity != null) { sizeMode = 'shares'; quantity = state.quantity; quantityWasEdited = true; }
    if (state.price != null) price = state.price;
    if (state.triggerPrice != null) triggerPrice = state.triggerPrice;
    if (state.triggerPercent != null) triggerPercent = state.triggerPercent;
    if (state.priceBound != null) priceBound = state.priceBound;
    // Decided by the mapping from the intent itself: `persistable` is a reactive and still reads the
    // pre-`choose` value here.
    if (state.persistentUntilFilled) persistentUntilFilled = true;
    if (state.expiresInDays != null) expiresInDays = state.expiresInDays;
    if (state.protectiveStop) {
      // As a person would: tick the box, then fill the fields. A missing limit stays empty for them to enter.
      attachStop = true;
      stopTrigger = state.protectiveStop.trigger;
      stopLimit = state.protectiveStop.limit ?? null;
      if (state.protectiveStop.recurring != null) stopRecurring = state.protectiveStop.recurring;
      if (state.protectiveStop.sellAtMarketIfMissed) stopMarketIfMissed = true;
    }
  }

  async function refreshQuote() {
    if (!symbol.trim() || quoteBusy) return;
    quoteBusy = true;
    error = null;
    const requestedTicker = symbol.trim().toUpperCase();
    try {
      const chart = await trading.candles(requestedTicker, '1D');
      if (!mounted || symbol.trim().toUpperCase() !== requestedTicker) return;
      symbol = chart.symbol;
      currentPrice = chart.snapshot.close;
      // A different instrument makes every price field stale, whoever typed it: a number that was
      // deliberate for one stock is arbitrary for another, and on a SELL an arbitrarily low limit sells
      // below market. Re-seeding is the safe direction. The manual refresh button lands here too, but
      // with the same symbol, so a typed price is still left alone.
      const changed = pricedSymbol !== null && pricedSymbol !== chart.symbol.trim().toUpperCase();
      pricedSymbol = chart.symbol.trim().toUpperCase();
      if (changed) {
        // Size is instrument-specific too. Carrying 500 shares or a PKR amount from one ticker to the
        // next is just as stale as carrying its limit price, and can change exposure dramatically.
        quantity = null;
        orderValue = null;
        quantityWasEdited = false;
        triggerReferencePrice = null;
      }
      applySuggestedPrices(changed, chart.snapshot.close);
      defaultStopLossQuantity(account, chart.symbol.trim().toUpperCase());
    } catch (e) {
      if (!mounted || symbol.trim().toUpperCase() !== requestedTicker) return;
      currentPrice = null;
      error = `Latest price unavailable: ${e instanceof Error ? e.message : String(e)}`;
    } finally {
      quoteBusy = false;
      if (mounted && symbol.trim() && symbol.trim().toUpperCase() !== requestedTicker) void refreshQuote();
    }
  }

  function editSymbol(next:string) {
    if (!docked || next.trim().toUpperCase() === draftTicker) return;
    draftTicker = next.trim().toUpperCase();
    // Clear instrument-specific inputs immediately, including when the replacement quote fails.
    // Changing the chart outside this form does not run this handler or touch the draft.
    currentPrice = null; pricedSymbol = null; price = null; triggerPrice = null; limitPrice = null;
    triggerReferencePrice = null; stopTrigger = null; stopLimit = null;
    quantity = null; orderValue = null; quantityWasEdited = false; blockedSell = null;
    // Both refusals name a specific symbol and side, so neither survives a change of either.
    duplicateEntry = null;
  }

  function choose(intent: OrderIntentDefinition) {
    if (choice?.keepWorking && !intent.keepWorking) persistentUntilFilled = false;
    choice = intent;
    activeFromDate = '';
    blockedSell = null;
    duplicateEntry = null;
    price = null;
    triggerPrice = null;
    limitPrice = null;
    triggerPercent = intent.defaultPercent ?? null;
    triggerWindowMinutes = intent.defaultWindowMinutes ?? null;
    priceBound = null;
    result = null;
    error = null;
    attachStop = false;
    stopTrigger = null;
    stopLimit = null;
    clientRequestId = freshRequestId();
    triggerReferencePrice = latestPrice;
    applySuggestedPrices(true, latestPrice);
    // Account context is part of composing an order, not homework for the operator. In particular a
    // SELL stop-loss defaults to every uncommitted share as soon as this fresh snapshot arrives.
    if (intent.action === 'SELL' && intent.orderType === 'STOPLOSS') {
      sizeMode = 'shares';
      quantity = null;
      quantityWasEdited = false;
      defaultStopLossQuantity(account, symbol.trim().toUpperCase());
    }
    void loadHolding();
  }

  /**
   * Starting values only. Once a person edits a number this function never chases the market — EXCEPT
   * when `force` is set, which means the numbers on screen belong to a different order intent or a
   * different symbol and are therefore not that person's answer to the question now being asked.
   */
  function applySuggestedPrices(force: boolean, reference = latestPrice) {
    if (!choice || !reference || reference <= 0) return;
    if (choice.priceField === 'trigger-and-limit') {
      const factor = choice.triggerKind === 'PriceBelow' ? .98 : 1.02;
      if (force || triggerPrice == null) triggerPrice = Number((reference * factor).toFixed(2));
      if (force || price == null) price = triggerPrice;
    }
    if (choice.priceField === 'trigger' && (force || triggerPrice == null))
      triggerPrice = reference;
    if (choice.priceField === 'limit' && (force || price == null)) price = reference;
    if (choice.priceField === 'target' && (force || price == null))
      price = Number((reference * 1.05).toFixed(2));
    if (choice.priceField === 'stop' && (force || triggerPrice == null)) {
      triggerPrice = Number((reference * (choice.action === 'SELL' ? .98 : 1.02)).toFixed(2));
      limitPrice = Number((triggerPrice * (choice.action === 'SELL' ? .99 : 1.01)).toFixed(2));
    }
  }


  const sameSymbol = (candidate: string | null | undefined, ticker: string) =>
    candidate?.trim().toUpperCase() === ticker;

  async function loadHolding() {
    if (holdingBusy) return;
    holdingBusy = true;
    holdingError = null;
    try {
      account = await trading.account();
      holdingLoaded = true;
      defaultStopLossQuantity(account, symbol.trim().toUpperCase());
    } catch (e) {
      holdingError = e instanceof Error ? e.message : String(e);
    } finally {
      holdingBusy = false;
    }
  }

  async function scrollToOrderBottom() {
    // Let the chosen size and its summary render before measuring the dialog.
    await tick();
    if (!mounted || !dialogElement?.isConnected) return;
    const remaining = dialogElement.scrollHeight - dialogElement.clientHeight - dialogElement.scrollTop;
    if (remaining <= 1) return;
    dialogElement.scrollTo({
      top: dialogElement.scrollHeight,
      behavior: window.matchMedia('(prefers-reduced-motion: reduce)').matches ? 'instant' : 'smooth'
    });
  }

  function sellFraction(fraction: number) {
    if (availableSellQuantity == null || availableSellQuantity <= 0) return;
    const shares = fraction >= 1
      ? availableSellQuantity
      : Math.floor(availableSellQuantity * fraction);
    if (shares <= 0) return;
    sizeMode = 'shares';
    quantity = shares;
    quantityWasEdited = true;
    void scrollToOrderBottom();
  }

  function defaultStopLossQuantity(snapshot: BrokerAccountSnapshot | null, ticker: string) {
    if (!snapshot || choice?.action !== 'SELL' || choice.orderType !== 'STOPLOSS'
        || sizeMode !== 'shares' || quantityWasEdited) return;
    const holdings = snapshot.holdings.filter(
      holding => sameSymbol(holding.symbol ?? holding.instrumentId, ticker));
    const sellOrders = snapshot.orders.filter(order =>
      sameSymbol(order.symbol ?? order.instrumentId, ticker)
      && (order.side?.toUpperCase() === 'SELL' || order.side?.toUpperCase() === 'SEL'));
    if (!snapshot.holdingsAvailable || !snapshot.ordersAvailable
        || holdings.some(holding => holding.quantity == null)
        || sellOrders.some(order => order.remainingQuantity == null)) return;
    const held = holdings.reduce((sum, holding) => sum + Math.max(0, holding.quantity ?? 0), 0);
    const committed = sellOrders.reduce(
      (sum, order) => sum + Math.max(0, order.remainingQuantity ?? 0), 0);
    quantity = Math.floor(Math.max(0, held - committed)) || null;
  }

  function buyFraction(fraction: number) {
    if (buyingPower == null || buyingPower <= 0) return;
    const value = Math.floor(buyingPower * fraction);
    if (value <= 0) return;
    // Value mode rather than shares: buying power is money, and converting it to a share count here
    // would have to guess a price the order may not use.
    sizeMode = 'value';
    orderValue = value;
    void scrollToOrderBottom();
  }

  function useLiveStartingPrice() {
    if (startDrift) triggerReferencePrice = startDrift.live;
  }


  /**
   * @param alreadyConfirmed Suppresses the "submit this order now?" prompt because the caller has
   * ALREADY put the same decision, in the same words, in front of the operator. Only
   * `releaseStopAndRetry` passes it. Note the call sites use `() => submit()` rather than `submit`
   * directly: handing a click handler straight to this function would pass the MouseEvent as this
   * argument, and a truthy object here silently disables the confirmation on every ordinary click.
   * @param acknowledgeDuplicate Tells the server the operator has SEEN the live keep-working order it
   * refused on and wants this one as well. Only `placeDespiteDuplicate` passes it, and it is separate
   * from `alreadyConfirmed` deliberately: a released stop and a second entry are two different claims
   * about two different risks, and one flag waving through both is how the load-bearing half gets
   * deleted by someone tidying up.
   */
  async function submit(alreadyConfirmed = false, acknowledgeDuplicate = false) {
    if (!choice || busy || reviewing || result || quoteBusy) return;
    error = null;
    blockedSell = null;
    duplicateEntry = null;
    if (!symbol.trim()) { error = 'Choose a symbol.'; return; }
    if (sizeMode === 'value') {
      if (!orderValue || orderValue <= 0) { error = 'Enter a positive order value.'; return; }
      if (!estimatedPrice || estimatedPrice <= 0) {
        error = 'A current or order price is required to convert PKR value into shares.'; return;
      }
      if (!valueSizedQuantity || valueSizedQuantity <= 0) {
        error = `${money(orderValue)} PKR is too small for one share at ${money(estimatedPrice)} PKR.`; return;
      }
    } else if (!quantity || quantity <= 0 || !Number.isInteger(quantity)) {
      error = 'Enter a positive whole-share quantity.'; return;
    }
    const submittedQuantity = effectiveQuantity;
    if (!submittedQuantity || submittedQuantity <= 0) { error = 'Enter a valid order size.'; return; }
    if (marketDisabled) { error = 'Market orders are disabled in broker settings.'; return; }
    if (attachedStopError) { error = attachedStopError; return; }
    if (scheduled) {
      const dateError = scheduleDateError(activeFromDate);
      if (dateError) { error = dateError; return; }
    }
    if (dateOnlySchedule) {
      if (choice.orderType === 'LIMIT' && (!price || !Number.isFinite(price) || price <= 0)) {
        error = 'Enter a positive limit price.'; return;
      }
    } else if (exactPriceTrigger) {
      if (!triggerPrice || !Number.isFinite(triggerPrice) || triggerPrice <= 0) {
        error = 'Enter a positive trigger price.'; return;
      }
      if (choice.orderType === 'LIMIT' && (!price || !Number.isFinite(price) || price <= 0)) {
        error = 'Enter a positive limit price.'; return;
      }
    } else if (choice.submission === 'conditional') {
      if (!choice.triggerKind || !triggerPercent || triggerPercent <= 0 || triggerPercent > 50) {
        error = 'Enter a trigger move between 0 and 50%.'; return;
      }
      if (!triggerReferencePrice || !conditionalLevel) {
        error = 'A current price is required to arm a percentage trigger.'; return;
      }
      if (boundedTrail && priceBound != null && (!Number.isFinite(priceBound) || priceBound <= 0)) {
        error = `Enter a positive ${boundIsBuyMax ? 'maximum buy' : 'minimum sell'} price, or leave it blank.`;
        return;
      }
      if (windowed && (!Number.isInteger(triggerWindowMinutes)
          || triggerWindowMinutes! < 1 || triggerWindowMinutes! > 240)) {
        error = 'Enter a price window between 1 and 240 whole minutes.'; return;
      }
    } else if (choice.orderType === 'STOPLOSS') {
      if (!triggerPrice || triggerPrice <= 0 || !limitPrice || limitPrice <= 0) {
        error = 'Enter both the stop trigger and stop limit.'; return;
      }
      if (choice.action === 'SELL' && limitPrice > triggerPrice) {
        error = 'A sell stop limit must be at or below its trigger.'; return;
      }
      if (choice.action === 'BUY' && limitPrice < triggerPrice) {
        error = 'A buy stop limit must be at or above its trigger.'; return;
      }
    } else if (choice.orderType === 'LIMIT' && (!price || price <= 0)) {
      error = 'Enter a positive limit price.'; return;
    }

    if ((choice.submission === 'conditional' || persistentUntilFilled)
        && (!Number.isInteger(expiresInDays) || expiresInDays < 1 || expiresInDays > 365)) {
      error = 'Enter an expiry between 1 and 365 whole days.'; return;
    }

    const immediate = choice.submission === 'immediate';
    // Capture the exact reviewed request BEFORE yielding to a confirmation. Live ticks may update
    // value-sized estimates while the review is open, but can never change the submitted quantity.
    const immediateRequest = {
      orderIntentId: choice.id, symbol: symbol.trim().toUpperCase(), quantity: submittedQuantity,
      price, triggerPrice, limitPrice, clientRequestId, persistentUntilFilled, expiresInDays,
      attachStop: attachStop && stopTrigger
        ? {stopTrigger, stopLimit, recurring: stopRecurring, sellAtMarketIfMissed: stopMarketIfMissed} : null,
      acknowledgeDuplicate
    };
    const waitingRequest: ArmOrderRequest = {
      symbol: symbol.trim().toUpperCase(), action: choice.action, quantity: submittedQuantity,
      triggerKind: choice.triggerKind as TriggerKind,
      triggerPrice: exactPriceTrigger ? triggerPrice : null,
      triggerPercent: exactPriceTrigger || dateOnlySchedule ? null : triggerPercent,
      referencePrice: exactPriceTrigger || dateOnlySchedule ? null : triggerReferencePrice,
      activeFromDate: scheduled ? activeFromDate : null,
      trailing: choice.trailing, orderType: choice.orderType,
      priceBound: boundedTrail && priceBound != null && priceBound > 0 ? priceBound : null,
      triggerWindowMinutes: windowed ? triggerWindowMinutes : null,
      price: choice.orderType === 'MARKET' ? null : exactPriceTrigger || dateOnlySchedule ? price : conditionalLevel, expiresInDays, persistentUntilFilled,
      attachStop: attachStop && stopTrigger
        ? {stopTrigger, stopLimit, recurring: stopRecurring, sellAtMarketIfMissed: stopMarketIfMissed} : null,
      note: `New Order: ${choice.label}`
    };
    // `alreadyConfirmed` is set only by the release-and-retry path, whose own prompt already spelled
    // out this exact order AND the stop being stood down for it. Two modals back to back for one
    // decision the operator has just taken is a hurdle, not a safeguard — it trains people to click
    // through the second one, which is the opposite of what this gate is for.
    if ((immediate || docked || scheduled) && !alreadyConfirmed && !await confirmAction(
      immediate ? 'Review order' : scheduled ? 'Review scheduled order' : 'Review waiting order',
      `${summary}\n\n` + (immediate
        ? 'Submit this order now? Every policy and risk gate still applies, but if they pass this can place a REAL broker order.'
        : `Save this waiting order for up to ${expiresInDays} day(s)${scheduled ? ' from the activation date (PKT)' : ''}? When its condition is met, existing approval and risk controls determine whether it sends a REAL broker order.`)
      + (persistentUntilFilled
        ? `\n\nThe unfilled remainder will be submitted again once per PSX trading day for up to ${expiresInDays} day(s).`
        : '')
      + (attachStop && stopTrigger
        ? `\n\nAttach a ${stopRecurring ? 'recurring' : 'one-session'} protective stop: trigger ${stopTrigger}, worst price ${stopLimit}. It covers the shares that actually fill.`
          + (stopMarketIfMissed ? ' If the price falls straight through the worst price, the stop is cancelled and the shares are sold at market.' : '') : ''),
      immediate ? 'Confirm & submit order' : scheduled ? 'Confirm & schedule order' : 'Confirm & save waiting order'
    )) return;

    busy = true;
    try {
      if (immediate) {
        const placed = await trading.placeOrder(immediateRequest);
        announceAccountChanged('order placed');
        result = persistentUntilFilled && !placed.accepted && placed.persistentOrder != null
          && placed.persistentOrder.state !== 'attention' && !placed.reason.toLowerCase().includes('unknown')
          ? {
              ok: true,
              title: 'Keep-working order saved',
              detail: `${placed.reason} It remains active for the next eligible trading day.`,
              executionId: placed.executionId || undefined
            }
          : placed.accepted
          ? {
              // A stop that was requested and NOT created is the one case where an accepted order is
              // not simply good news, so it leads rather than being appended.
              ok: placed.attachedStop == null || placed.attachedStop.created,
              title: placed.attachedStop != null && !placed.attachedStop.created
                ? 'Order accepted — but the protective stop was NOT created'
                : 'Order accepted',
              detail: placed.attachedStop == null
                ? placed.reason
                : `${placed.reason} ${placed.attachedStop.message}`,
              executionId: placed.executionId
            }
          : {
              ok: false,
              title: placed.reason.toLowerCase().includes('unknown')
                ? 'Broker outcome unknown — do not retry yet'
                : 'Order was not placed',
              detail: placed.reason,
              executionId: placed.executionId || undefined
            };
        // The broker answered (or the order was saved to keep working): this request is finished. Placing the same
        // terms again from this ticket is a second order, and with the old id the server would replay this one's
        // result instead. An UNKNOWN outcome keeps the id, so a retry cannot place it twice.
        if (!placed.reason.toLowerCase().includes('unknown')) clientRequestId = freshRequestId();
      } else {
        const armed = await trading.armed.arm(waitingRequest);
        result = {
          ok: true,
          title: scheduled ? 'Scheduled order saved' : 'Waiting order saved',
          detail: `${scheduled ? `Active from ${activeFromDate} (PKT), expiring ${expiresInDays} day(s) later. Manage or cancel it in Persistent orders. ` : ''}${armed.note} ${armed.willFireUnattended ? 'It can fire unattended.' : 'It still needs approval before sending.'}`
            + (armed.attachedStop
              ? ` A ${armed.attachedStop.recurring ? 'recurring' : 'one-session'} protective stop at ${money(armed.attachedStop.stopTrigger)} `
                + `(limit ${money(armed.attachedStop.stopLimit)}) is attached and will cover the shares that actually fill.`
              : '')
        };
      }
      dispatch('changed');
    } catch (e) {
      error = e instanceof Error ? e.message : String(e);

      if (docked && uncertainOrderFailure(e instanceof ApiError ? e.status : null, e instanceof ApiError ? e.code : null)) {
        result = {ok:false, title:'Outcome unknown — do not retry yet',
          detail:`${error} Check ${immediate ? 'Decisions & ledger and the broker order book' : 'Persistent orders'} before creating another order. This ticket will not retry automatically.`};
        dispatch('changed');
      }

      // A refusal we can DO something about. The message already says a protective stop is holding
      // the shares; this is what turns that from a dead end into a next step.
      if (e instanceof ApiError && e.code === 'no_sellable_holding') {
        const stops = Array.isArray(e.detail?.blockingStops) ? e.detail.blockingStops : [];
        if (stops.length > 0) {
          blockedSell = {
            symbol: symbol.trim().toUpperCase(),
            quantity: submittedQuantity,
            stops: stops.map(s => String((s as { describe?: unknown }).describe ?? ''))
                        .filter(text => text.length > 0)
          };
        }
      }

      // Not a failure — a question. The server has found a standing instruction that will act on its
      // own, and is asking whether this order is meant to be a SECOND one or a replacement for it.
      if (e instanceof ApiError && e.code === 'duplicate_live_entry') {
        const entries = Array.isArray(e.detail?.liveEntries)
          ? (e.detail.liveEntries as LiveEntryConflict[])
          : [];
        duplicateEntry = { message: error, entries };
      }
    } finally {
      busy = false;
    }
  }

  /**
   * Places the order the duplicate warning stopped, with the acknowledgement on.
   *
   * ITS OWN CONFIRMATION, and it names the total the account may end up holding rather than just
   * this order's size — the number the operator got wrong in the incident this exists for was not
   * the quantity they typed, it was the one they were about to own. `submit` is told not to ask
   * again, for the same reason `releaseStopAndRetry` does: two modals for one decision trains people
   * to click through both.
   */
  async function placeDespiteDuplicate() {
    if (!duplicateEntry || busy || releasing) return;
    const live = duplicateEntry;
    const extra = live.entries.reduce((sum, entry) => sum + (entry.remainingQuantity ?? 0), 0);

    if (!await confirmAction('Place this as a SECOND order?',
      `${summary}\n\n`
      + `Already live and placing on its own:\n${live.entries.map(entry => entry.describe).join('\n')}\n\n`
      + `Place this one as well? If both go through the account ends up holding up to ${extra} `
      + `more share(s) than this order asks for. Cancel the repeating order in Persistent orders `
      + `instead if this is meant to replace it.`, 'Place both'
    )) return;

    duplicateEntry = null;
    await submit(true, true);
  }

  /**
   * Stands the blocking stop down and immediately tries the order again.
   *
   * TWO STEPS, NOT ONE, and the failure of either is shown. The release is a real broker cancellation
   * and can be refused — an unreadable order book, or shares held by an order this system did not
   * place, both come back "not released" with a reason. Only a confirmed release is worth retrying
   * on, so a refusal stops here rather than resubmitting into the same wall.
   *
   * What the operator gives up is coverage on the slice being sold, for as long as the sell rests.
   * That is the trade the broker forces: a stop over the whole holding and a sell of part of it
   * cannot both exist. The stop's INTENT survives, so the recurring pass re-places it over what
   * remains once the sell is through.
   */
  async function releaseStopAndRetry() {
    if (!blockedSell || releasing || busy) return;
    const target = blockedSell;

    // THE one confirmation for both halves, which is why it carries the order summary as well as the
    // stop. `submit` is then told not to ask again — see its `alreadyConfirmed` parameter.
    if (!await confirmAction('Release protective stop and sell?',
      `${summary}\n\n`
      + `Your own protective stop is holding these shares:\n${target.stops.join('\n')}\n\n`
      + `Stand it down and place this order? Its broker order is cancelled now and the stop goes back `
      + `over whatever remains once the sell is done. Until then, the shares being sold are not `
      + `covered by it. Every policy and risk gate still applies, but if they pass this can place a `
      + `REAL broker order.`, 'Confirm release & sell'
    )) return;

    releasing = true;
    error = null;
    // A value-sized sell may otherwise change size during the asynchronous release. Retry only
    // the number of shares the operator just confirmed releasing, never a newer quote's estimate.
    if (docked) { sizeMode = 'shares'; quantity = target.quantity; await tick(); }
    try {
      const released = await trading.stops.releaseForSell(target.symbol, target.quantity);
      if (!released.released) {
        error = `The stop was not stood down, so the sell was not retried. ${released.message}`;
        return;
      }
      blockedSell = null;
      await submit(true);
    } catch (e) {
      error = e instanceof Error ? e.message : String(e);
    } finally {
      releasing = false;
    }
  }
  let livePriceView = $derived($livePriceStore);
  let latestPrice = $derived(livePriceView.quote?.current ?? currentPrice);
  let latestPriceLabel = $derived(livePriceView.quote?.current != null
    ? livePriceLabel(livePriceView)
    : 'Latest available price');
  let sideIntents = $derived((registry?.intents ?? []).filter(item => item.action === side && item.id !== 'profit-book'));
  let groupKeys = $derived([...new Set(sideIntents.map(intentGroup))]);
  let selectedGroup = $derived(choice ? intentGroup(choice) : null);
  let variants = $derived(sideIntents.filter(item => intentGroup(item) === selectedGroup));
  // A live quote may arrive before the slower candle fallback. Seed only blank fields and freeze the
  // reference used by percentage triggers; subsequent ticks update the readout, never the draft.
  $effect.pre(() => {
    // Reads only what the old `$:` named; applySuggestedPrices writes the price fields, so it runs untracked.
    const chosen = choice, reference = triggerReferencePrice, latest = latestPrice;
    untrack(() => {
      if (chosen && reference == null && latest && latest > 0) {
        triggerReferencePrice = latest;
        applySuggestedPrices(false, latest);
      }
    });
  });
  // A date can be the whole trigger, or it can postpone when a price trigger starts being watched.
  // The registry says which intents need that date so the UI does not infer product semantics from an id.
  let scheduled = $derived(choice?.requiresActivationDate ?? choice?.triggerKind === 'Scheduled');
  let dateOnlySchedule = $derived(choice?.triggerKind === 'Scheduled');
  let activationError = $derived(scheduled && activeFromDate ? scheduleDateError(activeFromDate) : null);
  let exactPriceTrigger = $derived(choice?.submission === 'conditional'
    && (choice.triggerKind === 'PriceBelow' || choice.triggerKind === 'PriceAbove'));
  let windowed = $derived(choice?.defaultWindowMinutes != null);
  let conditionalLevel = $derived(exactPriceTrigger ? triggerPrice : choice?.submission === 'conditional' && choice.triggerKind
    ? percentTriggerLevel(choice.triggerKind, triggerReferencePrice, triggerPercent)
    : null);
  let marketDisabled = $derived(choice?.orderType === 'MARKET'
    && registry != null && !registry.capabilities.marketOrdersEnabled);
  let persistable = $derived(choice != null && choice.orderType !== 'MARKET');
  $effect.pre(() => {
    if (!persistable) persistentUntilFilled = false;
  });
  // A trailing buy or sell always keeps its remainder working: its limit is frozen at the price that
  // triggered it, inside the optional bound, and carried across sessions. So it is not a choice there.
  let keepWorking = $derived(choice?.keepWorking === true);
  $effect.pre(() => {
    if (keepWorking) persistentUntilFilled = true;
  });
  let boundedTrail = $derived(choice?.priceField === 'trail-bound');
  let boundIsBuyMax = $derived(choice?.action === 'BUY');
  // A bound on the wrong side of the trigger means no move can trade until the trail travels a long
  // way — shown as a warning, never a refusal, because it can be what the operator wants.
  let trailBlock = $derived(boundedTrail
    ? trailBoundBlock(choice?.action, conditionalLevel, priceBound, triggerPercent)
    : null);
  // The starting price is read once, when the order type is chosen. Compared only with a LIVE quote —
  // never with the `currentPrice` prop the ticket fell back to, which can be older than the start.
  let startDrift = $derived(choice?.submission === 'conditional' && !scheduled && !windowed && !exactPriceTrigger
    ? startingPriceDrift(choice.triggerKind, choice.trailing === true, triggerReferencePrice,
        livePriceView.quote?.current, triggerPercent, conditionalLevel)
    : null);
  let selectedTicker = $derived(symbol.trim().toUpperCase());
  let matchingHoldings = $derived(account?.holdings.filter(
    holding => sameSymbol(holding.symbol ?? holding.instrumentId, selectedTicker)) ?? []);
  let holdingValues = $derived(matchingHoldings.map(holding => holdingValuation(holding, livePriceView.quote?.current)));
  let holdingPnl = $derived(holdingValues.length && holdingValues.every(value => value.profitLoss != null && Number.isFinite(value.profitLoss))
    ? holdingValues.reduce((sum, value) => sum + (value.profitLoss ?? 0), 0)
    : null);
  let holdingPnlPercent = $derived(holdingValues.length === 1 ? holdingValues[0].profitLossPercent : null);
  let matchingSellOrders = $derived(account?.orders.filter(order =>
    sameSymbol(order.symbol ?? order.instrumentId, selectedTicker)
    && (order.side?.toUpperCase() === 'SELL' || order.side?.toUpperCase() === 'SEL')) ?? []);
  let heldQuantity = $derived(holdingLoaded && account?.holdingsAvailable
    && matchingHoldings.every(holding => holding.quantity != null)
      ? Math.floor(matchingHoldings.reduce((sum, holding) => sum + Math.max(0, holding.quantity ?? 0), 0))
      : null);
  let committedSellQuantity = $derived(holdingLoaded && account?.ordersAvailable
    && matchingSellOrders.every(order => order.remainingQuantity != null)
      ? Math.floor(matchingSellOrders.reduce(
          (sum, order) => sum + Math.max(0, order.remainingQuantity ?? 0), 0))
      : null);
  let availableSellQuantity = $derived(heldQuantity != null && committedSellQuantity != null
    ? Math.max(0, heldQuantity - committedSellQuantity)
    : null);
  // The BUY-side counterpart of availableSellQuantity. `available_cash` is the broker contract's
  // stable key for "what this account may commit right now" (see IBrokerAccountReader) — deliberately
  // not a cash balance, which can be a very different number when unsettled sale proceeds are spendable
  // or resting orders have already committed part of it.
  let buyingPowerBalance = $derived(holdingLoaded && account?.balancesAvailable
    ? account.balances.find(entry => entry.key === 'available_cash') ?? null
    : null);
  let buyingPower = $derived(buyingPowerBalance?.value ?? null);
  let estimatedPrice = $derived(choice?.orderType === 'MARKET' ? latestPrice
    : choice?.orderType === 'STOPLOSS' ? triggerPrice
    : exactPriceTrigger || scheduled ? price
    : choice?.submission === 'conditional' ? conditionalLevel : price);
  // FLOOR, not round. A value is a budget, and Math.round could buy one share MORE than it covers --
  // up to half a share's worth over, which on a 425 PKR share is over 200 PKR. Combined with "Use it
  // all" spending the whole reported buying power on traded value, that is a broker refusal waiting to
  // happen, and it happened (2026-09-09: an order sized to 100% of available balance was refused for
  // insufficient balance).
  let valueSizedQuantity = $derived(sizeMode === 'value' && orderValue && orderValue > 0 && estimatedPrice && estimatedPrice > 0
    ? Math.floor(orderValue / estimatedPrice)
    : null);
  let effectiveQuantity = $derived(sizeMode === 'value' ? valueSizedQuantity : quantity);
  let estimatedValue = $derived(effectiveQuantity && estimatedPrice ? effectiveQuantity * estimatedPrice : null);
  // Informational, never a block: the broker and the risk engine decide, and this snapshot can be
  // seconds stale. Telling the operator early is worth much more than refusing here would be.
  let buyExceedsBuyingPower = $derived(choice?.action === 'BUY' && buyingPower != null
    && estimatedValue != null && estimatedValue > buyingPower);
  // An order that FITS the buying power can still be refused, because the broker adds its own charges
  // on top of traded value and this figure is traded value alone. Core models no fee schedule at all
  // and must not invent one, so it says what the number excludes rather than guessing a headroom --
  // the exact charge is shown by whatever fills the order-detail slot, which reads the same cost
  // projection the rest of the system uses.
  //
  // 99% rather than 100%: below that there is room for any plausible charge and a warning would be
  // noise, which is the failure mode a caution about costs falls into fastest.
  let buyLeavesNoRoomForCharges = $derived(choice?.action === 'BUY' && buyingPower != null && buyingPower > 0
    && estimatedValue != null && !buyExceedsBuyingPower
    && estimatedValue > buyingPower * 0.99);
  let availableSellValue = $derived(availableSellQuantity != null && estimatedPrice && estimatedPrice > 0
    ? availableSellQuantity * estimatedPrice
    : null);
  let sellExceedsAvailable = $derived(choice?.action === 'SELL'
    && effectiveQuantity != null && availableSellQuantity != null
    && effectiveQuantity > availableSellQuantity);
  let sizingDifference = $derived(sizeMode === 'value' && orderValue && estimatedValue != null
    ? estimatedValue - orderValue
    : null);
  // Any BUY, waiting or immediate. It was 'conditional' only, which meant the three most-used ways to
  // buy -- "Buy at my price", "Buy now", "Buy if it rises to a price" -- offered no protection at all
  // and said nothing about it. The server validates both paths through one shared rule.
  // Not on a trailing buy: its entry price is unknown until it triggers, and it triggers after the low
  // has moved, usually well below the level shown now. A stop checked against (and defaulted from) that
  // level could sit above the real fill and sell as soon as it was placed. The server refuses it too.
  let canAttachStop = $derived(choice?.action === 'BUY' && !choice?.trailing);
  $effect.pre(() => {
    if (!canAttachStop) attachStop = false;
  });
  $effect.pre(() => {
    if (attachStop && stopTrigger == null && estimatedPrice && estimatedPrice > 0)
      stopTrigger = Number((estimatedPrice * .98).toFixed(2));
  });
  // Informational, never a block -- the same trade as buyExceedsBuyingPower just above. A market buy
  // has no committed price, so nothing can prove this stop is below the entry; saying so beats either
  // refusing on a number nobody has or staying silent about it.
  let marketEntryNote = $derived(!attachStop || choice?.orderType !== 'MARKET' ? null
    : stopTrigger != null && latestPrice != null && stopTrigger >= latestPrice
      ? `A market buy has no set entry price. This stop at ${money(stopTrigger)} is at or above the `
        + `last trade (${money(latestPrice)}), so it would very likely fire as soon as it activates.`
      : 'A market buy has no set entry price, so this stop cannot be checked against one. Choose a '
        + 'level you would still accept if the fill comes in worse than the last trade.');
  $effect.pre(() => {
    if (attachStop && stopTrigger != null && stopLimit == null)
      stopLimit = Number((stopTrigger * .99).toFixed(2));
  });
  let attachedStopRisk = $derived(attachStop && estimatedPrice && stopTrigger && effectiveQuantity
    ? (estimatedPrice - stopTrigger) * effectiveQuantity
    : null);
  // The price the entry actually COMMITS to, which a market order has none of: estimatedPrice falls
  // back to the last trade there, and that is not what the order will pay. The server makes the same
  // distinction (entryPrice is null for MARKET, so AttachedStopRule skips its entry check), and the two
  // must agree on what is refused -- a dialog stricter than the endpoint is a hurdle nobody chose.
  let committedEntryPrice = $derived(choice?.orderType === 'MARKET' ? null : estimatedPrice);
  let attachedStopError = $derived(!attachStop ? null
    : stopTrigger == null || stopTrigger <= 0 ? 'Enter a protective stop trigger.'
    : committedEntryPrice != null && stopTrigger >= committedEntryPrice
      ? `The protective stop must be below the expected entry price (${money(committedEntryPrice)}).`
    : stopLimit == null || stopLimit <= 0 ? 'Enter a protective stop limit.'
    : stopLimit > stopTrigger ? 'The protective stop limit must be at or below its trigger.'
    : null);
  let summary = $derived((() => {
    if (!choice || !symbol || !effectiveQuantity) return null;
    const side = choice.action === 'BUY' ? 'Buy' : 'Sell';
    if (scheduled && exactPriceTrigger && choice.orderType === 'MARKET') {
      const comparison = choice.triggerKind === 'PriceBelow' ? 'at or below' : 'at or above';
      return `Starting on ${activeFromDate || 'your chosen date'} (PKT), wait until ${symbol} is ${comparison} ${triggerPrice ?? '—'} PKR, then sell ${effectiveQuantity} shares at market. The trigger is not a price guarantee; the fill can be lower.`;
    }
    if (scheduled && choice.orderType === 'MARKET')
      return `On or after ${activeFromDate || 'your chosen date'} (PKT), sell ${effectiveQuantity} ${symbol} at the best available price, at the first eligible market-open check. The final proceeds can move.`;
    if (scheduled)
      return `On or after ${activeFromDate || 'your chosen date'} (PKT), submit a limit ${side.toLowerCase()} for ${effectiveQuantity} ${symbol} at ${price ?? '—'} PKR or better, at the first eligible market-open check. Filling is not guaranteed.`;
    if (exactPriceTrigger) {
      const comparison = choice.triggerKind === 'PriceBelow' ? 'at or below' : 'at or above';
      return choice.orderType === 'MARKET'
        ? `Wait until ${symbol} is ${comparison} ${triggerPrice ?? '—'} PKR, then submit a market ${side.toLowerCase()} for ${effectiveQuantity} shares. The fill price can move.`
        : `Wait until ${symbol} is ${comparison} ${triggerPrice ?? '—'} PKR, then submit a limit ${side.toLowerCase()} for ${effectiveQuantity} shares at ${price ?? '—'} PKR or better. Filling is not guaranteed.`;
    }
    if (boundedTrail && conditionalLevel != null) {
      const buy = choice.action === 'BUY';
      const extreme = buy ? 'lowest' : 'highest';
      const bound = priceBound != null && priceBound > 0 ? priceBound : null;
      // The level in brackets is the TRIGGER, and it must say so: "falls 3% from that high (75.36
      // now…)" was read as a high of 75.36 when the high was 77.69.
      const start = triggerReferencePrice != null && triggerReferencePrice > 0
        ? ` (${money(triggerReferencePrice)} now)` : '';
      return `Tracks the ${extreme} price of ${symbol} from now${start}. When it ${buy ? 'rises' : 'falls'} `
        + `${triggerPercent}% from that ${buy ? 'low' : 'high'} — the trigger, ${money(conditionalLevel)} now, `
        + `${buy ? 'falls with each new low' : 'rises with each new high'} — `
        + `AgentFox places a limit ${buy ? 'buy' : 'sell'} for ${effectiveQuantity} shares at the price `
        + `that triggered it`
        + (bound == null ? '. '
          : `, never ${buy ? 'above' : 'below'} ${money(bound)}. If it triggers ${buy ? 'above' : 'below'} `
            + `${money(bound)}, that move is skipped and it waits for a new ${buy ? 'low' : 'high'}. `)
        + `The unfilled remainder keeps working each trading day until filled, cancelled or `
        + `${expiresInDays} day(s) pass. AgentFox must be running to watch prices.`;
    }
    if (choice.submission === 'conditional' && conditionalLevel != null) {
      const move = choice.triggerKind === 'PercentDrop' ? 'falls' : 'rises';
      if (windowed) {
        const extreme = choice.triggerKind === 'PercentDrop' ? 'highest' : 'lowest';
        const how = choice.orderType === 'LIMIT'
          ? `place a limit ${side.toLowerCase()} for ${effectiveQuantity} ${symbol} at the level it reaches`
          : `${side.toLowerCase()} ${effectiveQuantity} ${symbol} at market`;
        return `When ${symbol} ${move} ${triggerPercent}% from its ${extreme} price of the last `
          + `${triggerWindowMinutes ?? '—'} trading minutes, ${how} (${money(conditionalLevel)} measured `
          + `from the price now; the level moves with that ${extreme} price, and counts across the close).`;
      }
      const trail = choice.trailing ? ' from the highest price seen after arming' : '';
      return `${side} ${effectiveQuantity} ${symbol} if it ${move} ${triggerPercent}%${trail} `
        + `(trigger ${money(conditionalLevel)} now).`;
    }
    if (choice.orderType === 'MARKET')
      return `${side} ${effectiveQuantity} ${symbol} now at the best available price.`;
    if (choice.orderType === 'STOPLOSS')
      return `${side} ${effectiveQuantity} ${symbol} when it reaches ${triggerPrice ?? '—'}; `
        + `once triggered, accept no worse than ${limitPrice ?? '—'}.`;
    return `${side} ${effectiveQuantity} ${symbol} at ${price ?? '—'} or better.`;
  })());
</script>

<!-- Order intent must not disappear because of a stray backdrop click or Escape press. The visible
     Close, Cancel and Done controls are the only dismissal paths.
     As a pop-up the backdrop is moved to <body> (portal.ts): opened from a docked panel (Edit on an armed
     order), it would otherwise be clipped to that panel and lose its header and footer. The host stays the
     component's root, because Svelte must never be handed a moved root node to remove. -->
<div class="composer-host">
<div class="backdrop" class:embedded={docked} role="presentation" use:portal={!docked}>
  <div class="dialog" class:sell={side === 'SELL'} class:quick bind:this={dialogElement} role={docked ? 'region' : 'dialog'} aria-modal={docked ? undefined : true} aria-label={quick ? `Quick ${side.toLowerCase()}` : docked ? 'Order ticket draft' : 'New order'}
       tabindex="-1" onkeydown={composerKey}>
    <header>
      <div class="title"><ShoppingCart size={17} /><div><b>{quick ? `Quick ${side === 'BUY' ? 'Buy' : 'Sell'}` : activeExtension && editArmedOrder ? `Edit ${activeExtension.label.toLowerCase()} order` : docked ? `Order ticket · ${symbol || 'new'}` : 'New Order'}</b>{#if !quick}<span>{activeExtension ? `${activeExtension.label} · checked by the server when saved` : docked ? 'Ctrl Enter reviews · never submits directly' : 'Choose what you want to happen'}</span>{/if}</div></div>
      <div class="header-actions">
        {#if !quick}<span class="side-badge">{activeExtension && extensionBadge ? extensionBadge : `${side} ORDER`}</span>{/if}
        <button class="icon" onclick={closeComposer} aria-label={docked ? 'Close order draft' : 'Close'} disabled={busy || releasing || reviewing}><X size={15} /></button>
      </div>
    </header>

    {#if loading}
      <p class="loading">Loading order choices…</p>
    {:else if result}
      <div class="outcome" class:ok={result.ok} role="status" tabindex="-1">
        {#if result.ok}<CheckCircle2 size={22} />{:else}<AlertTriangle size={22} />{/if}
        <div><b>{result.title}</b><p>{result.detail}</p>{#if result.executionId}<small>Execution {result.executionId}</small>{/if}</div>
      </div>
      <div class="footer"><button class="btn btn-primary" onclick={() => dispatch('close')}>Done</button></div>
    {:else if activeExtension}
      <!-- An edition's order type: its editor has the body; Back returns here with the fields above intact. -->
      <activeExtension.editor
        symbol={(symbol ?? '').trim().toUpperCase()} action={side} {quantity} {price} {docked}
        armedOrder={editArmedOrder} prefill={extensionPrefill}
        on:back={leaveExtension} on:done={extensionDone} on:changed={() => dispatch('changed')}
        on:side={(event: CustomEvent<'BUY' | 'SELL'>) => chooseSide(event.detail)}
        on:badge={(event: CustomEvent<string | null>) => { extensionBadge = typeof event.detail === 'string' && event.detail.trim() ? event.detail.trim().slice(0, 24).toUpperCase() : null; }} />
    {:else if editArmedOrder}
      {#if error}<p class="error" role="alert">{error}</p>{/if}
      <div class="footer"><button class="btn btn-primary" onclick={() => dispatch('close')}>Close</button></div>
    {:else}
      {#if docked}<p class="draft-note">Draft for <b>{symbol || 'a new symbol'}</b>. Chart selection does not change this ticket. Hiding it preserves the draft; reload does not.</p>{/if}
      <fieldset class="draft-fields" disabled={busy || releasing || reviewing} oninput={() => { blockedSell = null; duplicateEntry = null; }}>
      {#if quick}
        <div class="quick-fields">
          <div class="quick-stock"><span class="field-label">Stock</span><div><b>{symbol.trim().toUpperCase() || 'No stock selected'}</b><small>LIMIT ORDER</small></div></div>
          <label><span>Number of shares</span>
            <div class="input-with-unit"><input type="number" min="1" step="1" bind:value={quantity} oninput={() => quantityWasEdited = true} /><span aria-hidden="true">shares</span></div>
          </label>
          <label><span>Limit price per share (PKR)</span>
            <div class="input-with-unit"><input type="number" min="0.01" step="0.01" bind:value={price} /><span aria-hidden="true">PKR / share</span></div>
            <AmountInWords value={price} />
          </label>
          {#if estimatedValue != null && estimatedValue > 0}
            <div class="quick-total"><div class="size-result"><span>Order amount before charges</span><b>{money(estimatedValue)} PKR</b></div><AmountInWords value={estimatedValue} /></div>
          {/if}
        </div>
      {:else}
      <div class="side-control">
        <span class="field-label">Order side</span>
        <div class="side-picker" role="group" aria-label="Order side">
          <button type="button" class:active={side === 'BUY'} aria-pressed={side === 'BUY'} onclick={() => chooseSide('BUY')}>
            <span class="selection-mark" aria-hidden="true">{#if side === 'BUY'}<Check size={18} />{/if}</span>Buy
          </button>
          <button type="button" class:active={side === 'SELL'} aria-pressed={side === 'SELL'} onclick={() => chooseSide('SELL')}>
            <span class="selection-mark" aria-hidden="true">{#if side === 'SELL'}<Check size={18} />{/if}</span>Sell
          </button>
        </div>
      </div>
      <div class="symbol-row">
        <label><span>Symbol</span><input list="new-order-symbols" bind:value={symbol} oninput={event => editSymbol(event.currentTarget.value)} onchange={event => {symbol = event.currentTarget.value; void refreshQuote();}} /></label>
        <datalist id="new-order-symbols">{#each symbols as entry}<option value={entry.symbol}>{entry.companyName ?? ''}</option>{/each}</datalist>
        <div class="quote">
          <span>{latestPriceLabel}</span><b>{latestPrice != null ? money(latestPrice) : '—'}</b>
          <button class="icon" onclick={refreshQuote} disabled={quoteBusy} title="Refresh latest price"><RefreshCw size={13} /></button>
        </div>
      </div>

      <div class="choices">
        <h3>Order type</h3>
        <div class="choice-grid">
          {#each commonGroups.filter(group => groupKeys.includes(group)) as group}
            <button type="button" class="choice" class:selected={selectedGroup === group}
              aria-pressed={selectedGroup === group} onclick={() => chooseGroup(group)}>{groupLabels[group]}</button>
          {/each}
          {#each $orderTypeExtensions as extension (extension.id)}
            <button type="button" class="choice extension" aria-label={`${extension.label}: opens its own editor`}
              onclick={() => openExtension(extension)}>{extension.label} <span aria-hidden="true">↗</span></button>
          {/each}
        </div>
        {#if groupKeys.some(group => !commonGroups.includes(group))}
          <details class="more-types">
            <summary>More order types</summary>
            <div class="choice-grid">
              {#each groupKeys.filter(group => !commonGroups.includes(group)) as group}
                <button type="button" class="choice" class:selected={selectedGroup === group}
                  aria-pressed={selectedGroup === group} onclick={() => chooseGroup(group)}>
                  {groupLabels[group] ?? sideIntents.find(item => item.id === group)?.label}
                </button>
              {/each}
            </div>
          </details>
        {/if}
      </div>

      {#if choice}
        <div class="form-card">
          <div class="form-head"><div><b>{choice.label}</b><span>{choice.action} · {choice.orderType}</span></div>
            {#if !boundedTrail}
              <details class="intent-help"><summary aria-label="Help for this order type">?</summary><p>{choice.description}</p></details>
            {/if}
          </div>
          {#if variants.length > 1}
            <label class="intent-variant">
              <span>{selectedGroup === 'price' ? 'Trigger when the price is' : 'Order instruction'}</span>
              <select value={choice.id} onchange={event => {
                const intent = variants.find(item => item.id === event.currentTarget.value);
                if (intent) choose(intent);
              }}>
                {#each variants as intent}<option value={intent.id}>{variantLabel(intent)}</option>{/each}
              </select>
            </label>
          {/if}
          <details class="account-context" class:docked open={!docked}>
            <summary hidden={!docked}>{choice.action === 'BUY'
              ? `Buying power: ${buyingPower == null ? 'unknown' : money(buyingPower) + ' PKR'}`
              : `Available to sell: ${availableSellQuantity == null ? 'unknown' : money(availableSellQuantity) + ' shares'}`} · quick sizes & details</summary>
          {#if choice.action === 'BUY'}
            <section class="holding-card" aria-live="polite">
              <div class="holding-head">
                <div class="holding-title">
                  <Wallet size={15} />
                  <span>
                    <b>What you can spend</b>
                    <small>{holdingLoaded && account ? `Updated ${when(account.retrievedAtUtc)}` : 'Read buying power from the broker'}</small>
                  </span>
                </div>
                <button type="button" class="holding-refresh" onclick={loadHolding} disabled={holdingBusy}>
                  <span class:spin={holdingBusy}><RefreshCw size={13} /></span>
                  {holdingBusy ? 'Checking…' : holdingLoaded ? 'Refresh' : 'Check buying power'}
                </button>
              </div>

              {#if holdingError}
                <p class="holding-warning"><AlertTriangle size={13} /> {holdingError}</p>
              {/if}
              {#if holdingBusy && !account}
                <p class="holding-empty">Reading buying power from the broker…</p>
              {:else if !holdingLoaded}
                <p class="holding-empty">Check the broker to see what this account can commit right now.</p>
              {:else if account && !account.balancesAvailable}
                <p class="holding-warning"><AlertTriangle size={13} /> Balances are unavailable, so this is not being treated as an empty account.</p>
              {:else if buyingPower == null}
                <p class="holding-warning"><AlertTriangle size={13} /> The broker did not report a usable buying-power figure, so no limit is shown here. The order is still checked on submission.</p>
              {:else}
                <div class="holding-stats">
                  <div><span>{buyingPowerBalance?.label ?? 'Buying power'}</span><b>{money(buyingPower)} PKR</b></div>
                  {#each (account?.balances ?? []).filter(entry => entry.key !== 'available_cash' && entry.value != null) as entry}
                    <div><span>{entry.label}</span><b>{money(entry.value ?? 0)} PKR</b></div>
                  {/each}
                </div>
                <div class="holding-actions" aria-label="Quick order sizes">
                  <button type="button" onclick={() => buyFraction(.25)} disabled={Math.floor(buyingPower * .25) < 1}>25%</button>
                  <button type="button" onclick={() => buyFraction(.5)} disabled={Math.floor(buyingPower * .5) < 1}>50%</button>
                  <button type="button" onclick={() => buyFraction(1)} disabled={buyingPower < 1}>Use it all</button>
                </div>
                <p class="holding-note">
                  Buying power already accounts for what is committed to working orders. It is checked
                  again when the order reaches the broker.
                </p>
              {/if}
            </section>
          {/if}
          {#if choice.action === 'SELL'}
            <section class="holding-card" aria-live="polite">
              <div class="holding-head">
                <div class="holding-title">
                  <BriefcaseBusiness size={15} />
                  <span>
                    <b>Your {symbol.trim().toUpperCase() || 'selected'} holding</b>
                    <small>{holdingLoaded && account ? `Updated ${when(account.retrievedAtUtc)}` : 'Read holdings and working orders from the broker'}</small>
                  </span>
                </div>
                <button type="button" class="holding-refresh" onclick={loadHolding} disabled={holdingBusy}>
                  <span class:spin={holdingBusy}><RefreshCw size={13} /></span>
                  {holdingBusy ? 'Checking…' : holdingLoaded ? 'Refresh' : 'Check holding'}
                </button>
              </div>

              {#if holdingError}
                <p class="holding-warning"><AlertTriangle size={13} /> {holdingError}</p>
              {/if}
              {#if holdingBusy && !account}
                <p class="holding-empty">Reading current holdings and working orders…</p>
              {:else if !holdingLoaded}
                <p class="holding-empty">Check the broker to see what is owned, already committed, and available to sell.</p>
              {:else if account && !account.holdingsAvailable}
                <p class="holding-warning"><AlertTriangle size={13} /> Holdings are unavailable, so this is not being treated as an empty position.</p>
              {:else if account}
                <div class="holding-stats">
                  <div><span>Owned</span><b>{heldQuantity == null ? 'Unknown' : `${money(heldQuantity)} shares`}</b></div>
                  <div><span>In working SELLs</span><b>{committedSellQuantity == null ? 'Unknown' : `${money(committedSellQuantity)} shares`}</b></div>
                  <div><span>Available now</span><b>{availableSellQuantity == null ? 'Unknown' : `${money(availableSellQuantity)} shares`}</b></div>
                  {#if matchingHoldings.length}
                    <div><span>Unrealized P/L (broker basis)</span><b class:gain={holdingPnl != null && holdingPnl > 0} class:loss={holdingPnl != null && holdingPnl < 0}>
                      {holdingPnl == null ? 'Unavailable' : `${holdingPnl > 0 ? '+' : ''}${money(holdingPnl)} PKR`}
                      {#if holdingPnl != null && holdingPnlPercent != null && Number.isFinite(holdingPnlPercent)}
                        · {holdingPnlPercent > 0 ? '+' : ''}{holdingPnlPercent.toFixed(2)}%
                      {/if}
                    </b></div>
                  {/if}
                </div>

                {#if !account.ordersAvailable}
                  <p class="holding-warning"><AlertTriangle size={13} /> The working-order book is unavailable. Sell-all shortcuts stay disabled rather than assuming no shares are committed.</p>
                {:else if matchingSellOrders.some(order => order.remainingQuantity == null)}
                  <p class="holding-warning"><AlertTriangle size={13} /> A working SELL has an unknown remaining quantity, so available shares cannot be calculated safely.</p>
                {:else if availableSellQuantity != null}
                  <div class="holding-actions" aria-label="Quick sell quantities">
                    <button type="button" onclick={() => sellFraction(.25)} disabled={Math.floor(availableSellQuantity * .25) < 1}>25%</button>
                    <button type="button" onclick={() => sellFraction(.5)} disabled={Math.floor(availableSellQuantity * .5) < 1}>50%</button>
                    <button type="button" class="sell-all" onclick={() => sellFraction(1)} disabled={availableSellQuantity < 1}>Sell all available</button>
                  </div>
                  <p class="holding-note">
                    {#if availableSellValue != null}Available value at this order price is about <b>{money(availableSellValue)} PKR</b>. {/if}
                    Availability is checked again when the order reaches the broker.
                  </p>
                {/if}
              {/if}
            </section>
          {/if}
          </details>
          <div class="size-control">
              <span class="field-label">Size order by</span>
              <div class="size-tabs" role="group" aria-label="Size order by">
                <button type="button" class:active={sizeMode === 'shares'} aria-pressed={sizeMode === 'shares'}
                        onclick={() => sizeMode = 'shares'}>
                  <span class="selection-mark" aria-hidden="true">{#if sizeMode === 'shares'}<Check size={15} />{/if}</span>Number of shares
                </button>
                <button type="button" class:active={sizeMode === 'value'} aria-pressed={sizeMode === 'value'}
                        onclick={() => sizeMode = 'value'}>
                  <span class="selection-mark" aria-hidden="true">{#if sizeMode === 'value'}<Check size={15} />{/if}</span>Total amount (PKR)
                </button>
              </div>
            <div class="grid">
              {#if sizeMode === 'shares'}
                <label><span>Quantity to {side.toLowerCase()} (shares)</span>
                  <div class="input-with-unit"><input type="number" min="1" step="1" bind:value={quantity}
                       oninput={() => quantityWasEdited = true} /><span aria-hidden="true">shares</span></div>
                </label>
              {:else}
                <label><span>Amount to {side.toLowerCase()} (PKR)</span>
                  <div class="input-with-unit"><input type="number" min="1" step="1" bind:value={orderValue} /><span aria-hidden="true">PKR</span></div>
                  <AmountInWords value={orderValue} />
                </label>
              {/if}
            {#if choice.priceField === 'limit' || choice.priceField === 'target' || exactPriceTrigger}
              <label><span>{choice.priceField === 'target' ? 'Target sell price' : 'Limit price'} per share (PKR)</span>
                <div class="input-with-unit per-share"><input type="number" min="0.01" step="0.01" bind:value={price} /><span aria-hidden="true">PKR / share</span></div>
                <AmountInWords value={price} />
              </label>
            {/if}
            {#if choice.priceField === 'stop'}
              <label><span>Trigger price per share (PKR)</span><input type="number" min="0.01" step="0.01" bind:value={triggerPrice} /><AmountInWords value={triggerPrice} /></label>
              <label><span>Worst acceptable price after trigger (PKR / share)</span><input type="number" min="0.01" step="0.01" bind:value={limitPrice} /><AmountInWords value={limitPrice} /></label>
            {/if}
            {#if exactPriceTrigger}
              <label><span>{scheduled && choice.orderType === 'MARKET'
                ? 'Minimum price before market sell (PKR / share)'
                : `Trigger price (${choice.triggerKind === 'PriceBelow' ? 'at or below' : 'at or above'}, PKR / share)`}</span><input type="number" min="0.01" step="0.01" bind:value={triggerPrice} /><AmountInWords value={triggerPrice} /></label>
            {:else if choice.submission === 'conditional' && !scheduled}
              {#if windowed}
                <label><span>{choice.triggerKind === 'PercentDrop' ? 'Fall from the recent high' : 'Rise from the recent low'} (%)</span><input type="number" min="0.1" max="50" step="0.1" bind:value={triggerPercent} /></label>
                <label><span>Recent window (trading minutes)</span><input type="number" min="1" max="240" step="1" bind:value={triggerWindowMinutes} /></label>
              {:else if boundedTrail}
                <label><span>Trail (%)</span><input type="number" min="0.1" max="50" step="0.1" bind:value={triggerPercent} /></label>
                <label><span>{boundIsBuyMax ? 'Maximum buy price' : 'Minimum sell price'} (PKR / share, optional)</span><input type="number" min="0.01" step="0.01" bind:value={priceBound} placeholder="No limit" /><AmountInWords value={priceBound} /></label>
              {:else}
                <label><span>Move from {triggerReferencePrice ?? 'latest price'} (%)</span><input type="number" min="0.1" max="50" step="0.1" bind:value={triggerPercent} /></label>
              {/if}
            {/if}
            {#if scheduled}
              <label><span>Activation date (PKT)</span><input type="date" min={psxDateInput()} bind:value={activeFromDate} aria-invalid={activationError ? 'true' : undefined} aria-describedby="schedule-help" /></label>
            {/if}
            {#if choice.submission === 'conditional' || persistentUntilFilled}
              <label><span>{scheduled ? 'Expires after activation (days)' : 'Expires in (days)'}</span><input type="number" min="1" max="365" bind:value={expiresInDays} /></label>
            {/if}
            </div>
            {#if sizeMode === 'shares' && estimatedValue != null && estimatedValue > 0}
              <div class="size-result"><span>Order amount before charges</span><b>{money(estimatedValue)} PKR</b></div>
            {:else if sizeMode === 'value' && valueSizedQuantity != null && valueSizedQuantity > 0}
              <div class="size-result"><span>Estimated quantity</span><b>{money(valueSizedQuantity)} shares</b></div>
            {/if}
          </div>

          {#if scheduled}
            <p class="estimate" id="schedule-help">
              AgentFox must be running with monitoring active. Monitoring starts on this date at the
              first eligible market-open check, including after weekends or holidays, and continues
              until expiry. This is a date, not an exact execution time. Approval and risk checks still apply.
            </p>
            {#if exactPriceTrigger && choice.orderType === 'MARKET'}
              <p class="warning"><AlertTriangle size={13} />
                The minimum price controls when AgentFox submits the market order. It does not guarantee
                the fill price; a fast move or thin order book can fill lower.
              </p>
            {/if}
            {#if activationError}<p class="warning" role="alert">{activationError}</p>{/if}
          {/if}
          {#if canAttachStop}
            <section class="attach-stop" class:on={attachStop}>
              <label class="attach-check">
                <input type="checkbox" bind:checked={attachStop} />
                <span>
                  <b>Protect this BUY with a stop after it fills</b>
                  <em>The stop automatically covers all shares from this order that actually fill.</em>
                </span>
              </label>
              {#if attachStop}
                <div class="grid stop-grid">
                  <label><span>Protective stop trigger (PKR / share)</span><input type="number" min="0.01" step="0.01" bind:value={stopTrigger} /><AmountInWords value={stopTrigger} /></label>
                  <label><span>Worst acceptable price (PKR / share)</span><input type="number" min="0.01" step="0.01" bind:value={stopLimit} /><AmountInWords value={stopLimit} /></label>
                </div>
                <label class="attach-check recurring">
                  <input type="checkbox" bind:checked={stopRecurring} />
                  <span>
                    <b>Re-place every trading session</b>
                    <em>Broker stop orders expire at the close; recurring keeps the position protected.</em>
                  </span>
                </label>
                <label class="attach-check recurring">
                  <input type="checkbox" bind:checked={stopMarketIfMissed} />
                  <span>
                    <b>Sell at market if the stop is missed</b>
                    <em>If the price falls straight through your worst price, the stop is left unfilled.
                      With this on, it is cancelled and the shares are sold at market — certain to sell,
                      at whatever price buyers pay.</em>
                  </span>
                </label>
                {#if attachedStopRisk != null && attachedStopRisk > 0}
                  <p class="estimate">Risk if the stop fills: <b>{money(attachedStopRisk)} PKR</b></p>
                {/if}
                {#if marketEntryNote}
                  <p class:warning={stopTrigger != null && latestPrice != null && stopTrigger >= latestPrice}
                     class:estimate={!(stopTrigger != null && latestPrice != null && stopTrigger >= latestPrice)}>
                    {marketEntryNote}
                  </p>
                {/if}
                {#if attachedStopError}<p class="warning"><AlertTriangle size={13} /> {attachedStopError}</p>{/if}
              {/if}
            </section>
          {/if}

          {#if persistable && !keepWorking}
            <label class="persist-check">
              <input type="checkbox" bind:checked={persistentUntilFilled} />
              <span>
                <b>Keep the unfilled remainder working</b>
                <em>Re-place it once per PSX trading day until fully filled or expired.</em>
              </span>
            </label>
            {#if persistentUntilFilled}
              <p class="warning">
                Each day is a new real broker order and must pass the current approval, holdings,
                reconciliation, kill-switch, and risk limits. The price you entered will not be
                changed to a worse price merely to fit that day&#39;s trading band.
              </p>
            {/if}
          {/if}

          {#if marketDisabled}
            <p class="warning"><AlertTriangle size={13} /> Market orders are disabled in broker settings. Choose a limit-price option or enable them deliberately.</p>
          {/if}
          {#if sizeMode === 'value' && valueSizedQuantity && estimatedPrice && estimatedValue != null && sizingDifference != null}
            <p class="sizing-note">
              Largest whole-share quantity that fits: <b>{valueSizedQuantity} shares</b> at {money(estimatedPrice)} PKR
              = {money(estimatedValue)} PKR
              ({sizingDifference === 0 ? 'exactly your value' : `${money(Math.abs(sizingDifference))} PKR ${sizingDifference > 0 ? 'above' : 'below'} your value`}).
            </p>
          {/if}
          {#if buyExceedsBuyingPower && estimatedValue != null && buyingPower != null}
            <p class="warning"><AlertTriangle size={13} /> This order is about {money(estimatedValue)} PKR, above the {money(buyingPower)} PKR the broker currently reports as available. It is not blocked here — the broker decides — but it may be refused or reduced.</p>
          {:else if buyLeavesNoRoomForCharges && estimatedValue != null && buyingPower != null}
            <p class="warning"><AlertTriangle size={13} /> This order is about {money(estimatedValue)} PKR and uses almost all of the {money(buyingPower)} PKR available. Buying power covers traded value only — the broker's charges are added on top, so an order this close to the limit is often refused for insufficient balance. Leave a little room, or check the cost shown for this order.</p>
          {/if}
          {#if sellExceedsAvailable && effectiveQuantity != null && availableSellQuantity != null}
            <p class="warning"><AlertTriangle size={13} /> You entered {money(effectiveQuantity)} shares, but the broker snapshot shows only {money(availableSellQuantity)} available now. Use “Sell all available” or reduce the size; final availability is checked again on submission.</p>
          {/if}
          {#if exactPriceTrigger}
            <p class="estimate">AgentFox waits locally and submits only after observing the trigger while running with monitoring active and the market open. Approval and risk checks still apply. A price already beyond the trigger can activate on the next check.</p>
          {/if}
          {#if startDrift}
            <p class="warning" role="alert"><AlertTriangle size={13} />
              <span>
                {startDrift.triggersNow
                  ? `This order starts from ${money(startDrift.reference)}, but ${selectedTicker} now trades at ${money(startDrift.live)}, which already meets its trigger ${conditionalLevel != null ? money(conditionalLevel) : '—'}. Armed like this, it fires on the next check.`
                  : `This order starts from ${money(startDrift.reference)}, the price when this ticket opened; ${selectedTicker} now trades at ${money(startDrift.live)}, so its trigger ${conditionalLevel != null ? money(conditionalLevel) : '—'} is not where you would set it now.`}
                <button type="button" class="start-from-live" onclick={useLiveStartingPrice}>Start from {money(startDrift.live)}</button>
              </span>
            </p>
          {/if}
          {#if trailBlock}
            <p class="warning" role="alert"><AlertTriangle size={13} />
              {boundIsBuyMax
                ? `Your maximum ${money(trailBlock.bound)} is below the trigger ${money(trailBlock.trigger)}, so nothing buys until ${selectedTicker} makes a low of ${money(trailBlock.neededExtreme)} or less; every rise before that is skipped. Leave it empty, or set it at or above ${money(trailBlock.trigger)}, to buy on the next rise.`
                : `Your minimum ${money(trailBlock.bound)} is above the trigger ${money(trailBlock.trigger)}, so nothing sells until ${selectedTicker} makes a high of ${money(trailBlock.neededExtreme)} or more; every drop before that is skipped. Leave it empty, or set it at or below ${money(trailBlock.trigger)}, to sell on the next fall.`}
            </p>
          {/if}
          {#if summary}<p class="summary" class:trail-summary={boundedTrail}>{summary}</p>{/if}
          {#if estimatedValue}<p class="estimate">Estimated value: <b>{money(estimatedValue)} PKR</b>{choice.orderType === 'MARKET' ? ' at the latest price; actual value can move.' : ''}</p>{/if}
          {#if sizeMode === 'shares' && estimatedValue}<AmountInWords value={estimatedValue} />{/if}
          <!--
            Extension point for whoever is hosting this dialog. Deliberately generic: it passes the
            order being composed and takes no view on what, if anything, is rendered — this repo models
            no fee schedule, and a host that does (a broker integration, an edition with a cost model)
            can show one here without this component learning about it. Renders nothing when unfilled.

            `conditional` says nothing is sent to the broker now: the order waits for a trigger (or a
            date), and `triggerLevel` is that trigger's level when it has one. `trailing` says the trigger follows the price, and
            `triggerPercent` is the move's size when the trigger is a percentage (null for an exact price or a date). Without these a host can
            only judge `price` as if the order were placed now — which told a waiting trailing sell it
            "should fill now" at its trigger.
          -->
          <!-- `order-detail` stays a slot: its name is the editions' contract (a snippet name cannot contain a hyphen).
               migrate() refuses a file with it, so it was converted with the slot hidden and restored. -->
          <!-- svelte-ignore slot_element_deprecated -->
          <slot name="order-detail"
                symbol={selectedTicker}
                action={choice.action}
                orderType={choice.orderType}
                quantity={effectiveQuantity}
                price={estimatedPrice}
                value={estimatedValue}
                conditional={choice.submission === 'conditional' || scheduled}
                triggerLevel={conditionalLevel}
                trailing={choice?.trailing === true}
                triggerPercent={choice?.submission === 'conditional' && !exactPriceTrigger && !dateOnlySchedule ? triggerPercent : null} />
        </div>
      {/if}

      {/if}
      </fieldset>
      {#if error}<p class="error" role="alert" tabindex="-1"><AlertTriangle size={13} /> {error}</p>{/if}

      <!--
        The one refusal in this dialog with a remedy attached. Offered rather than done automatically:
        standing a stop down uncovers the shares being sold for as long as the sell rests, and that is
        the operator's call, not this dialog's.
      -->
      {#if blockedSell}
        <div class="blocked-sell">
          <p>
            Your own protective stop is holding these shares. It can stand down for this sell and go
            back over whatever remains once the sell is done.
          </p>
          <button class="btn btn-primary" onclick={releaseStopAndRetry} disabled={releasing || busy}>
            {releasing ? 'Standing the stop down…' : 'Stand the stop down and place this sell'}
          </button>
        </div>
      {/if}

      <!--
        A warning, not a refusal. The server has already said what is live in `error`; this adds the
        one thing that dialog cannot show — that the instruction keeps placing by itself — and the
        two ways forward. "Place both" is deliberately not the primary action.
      -->
      {#if duplicateEntry}
        <div class="duplicate-entry">
          <p>
            A keep-working order on this symbol is still live and will keep placing on its own, so
            this one would be a <strong>second</strong> entry.
          </p>
          {#if duplicateEntry.entries.length}
            <ul>
              {#each duplicateEntry.entries as entry}<li>{entry.describe}</li>{/each}
            </ul>
          {/if}
          <button class="btn btn-ghost" onclick={placeDespiteDuplicate} disabled={busy || releasing}>
            Place this as well
          </button>
        </div>
      {/if}

      <div class="footer">
        <button class="btn btn-ghost" onclick={closeComposer} disabled={busy || releasing || reviewing}>{docked ? 'Discard draft' : 'Cancel'}</button>
        <button class="btn btn-primary" onclick={reviewOrder} disabled={!choice || busy || releasing || reviewing || quoteBusy || marketDisabled}>
          {busy ? 'Submitting…' : side}
        </button>
      </div>
    {/if}
  </div>
</div>

{#if docked}
  <dialog class="review-dialog" class:sell={side === 'SELL'} bind:this={reviewDialog} aria-label={reviewTitle} oncancel={(event) => { event.preventDefault(); finishReview(false); }} onkeydown={reviewKey}>
    <h2>{reviewTitle}</h2><p>{reviewText}</p>
    <div class="footer"><button class="btn btn-ghost" onclick={() => finishReview(false)}>Back to ticket</button><button class="btn btn-primary" onclick={() => finishReview(true)}>{reviewAction}</button></div>
  </dialog>
{/if}
</div>

<style>
  .composer-host { display:contents; }
  .draft-fields { border:0; padding:0; margin:0; min-width:0; }
  .dialog.quick { width:min(460px,96vw); }
  .quick-fields { display:flex; flex-direction:column; gap:1rem; padding:1.1rem; }
  .quick-fields label { color:var(--text-2); font-size:.8rem; }
  .quick-fields input { font-size:1rem; padding:.7rem; }
  .quick-stock { display:flex; flex-direction:column; gap:.4rem; }
  .quick-stock > div { display:flex; justify-content:space-between; align-items:center; gap:.5rem; padding:.7rem;
                       border:1px solid var(--border-md); border-radius:var(--radius-sm); background:var(--surface-2); }
  .quick-stock b { font-size:1rem; }
  .quick-stock small { font-size:.65rem; color:var(--text-2); }
  .quick-total { display:flex; flex-direction:column; gap:.4rem; border-top:1px solid var(--border); padding-top:.85rem; }
  .backdrop.embedded { position:static; display:block; padding:0; background:none; }
  .embedded .dialog { width:100%; max-height:none; border:0; border-radius:0; box-shadow:none; overflow:visible; }
  .embedded header { padding:.7rem; }
  .account-context { display:contents; }
  .account-context.docked { display:block; margin:.6rem 0; }
  .account-context summary { cursor:pointer; font-size:.72rem; color:var(--text-2); line-height:1.5; padding:.4rem 0; }
  .account-context summary:focus-visible { outline:2px solid var(--primary); outline-offset:2px; }
  .draft-note { margin:.6rem .7rem; color:var(--text-2); font-size:.7rem; line-height:1.45; }
  .intent-variant select { width:100%; min-width:0; color:var(--text); background:var(--surface-2); border:1px solid var(--border-md); border-radius:var(--radius-sm); padding:.5rem; }
  .embedded input { min-width:0; width:100%; box-sizing:border-box; }
  .embedded input[type=checkbox] { width:auto; }
  .embedded .symbol-row { padding:.7rem; gap:.5rem; }
  .embedded .symbol-row label { flex:1; }
  .embedded .grid,.embedded .holding-stats { grid-template-columns:repeat(auto-fit,minmax(min(100%,125px),1fr)); }
  .embedded .form-card { margin:0 .7rem .7rem; padding:.6rem; }
  .embedded .holding-head,.embedded .form-head div { flex-wrap:wrap; }
  .embedded .footer { position:sticky; bottom:0; background:var(--surface); z-index:2; padding:.7rem; flex-wrap:wrap; }
  .review-dialog { width:min(550px,calc(100vw - 2rem)); max-height:85dvh; overflow:auto; background:var(--surface); color:var(--text); border:1px solid var(--border-md); border-radius:var(--radius); padding:1rem; }
  .review-dialog::backdrop { background:#0009; }
  .review-dialog h2 { margin:0 0 .8rem; font-size:1rem; }
  .review-dialog p { white-space:pre-wrap; font-size:.85rem; line-height:1.6; }
  .review-dialog .footer { padding:.8rem 0 0; flex-wrap:wrap; }
  .review-dialog button:focus-visible,.embedded button:focus-visible,.embedded select:focus-visible { outline:2px solid var(--primary); outline-offset:2px; }
  @media (prefers-reduced-motion:reduce) { .spin { animation:none !important; } }
  .backdrop { position:fixed; inset:0; z-index:1000; background:rgba(0,0,0,.68); display:flex;
              align-items:center; justify-content:center; padding:1rem; }
  .dialog { width:min(920px, 96vw); max-height:92vh; overflow:auto; background:var(--surface);
            border:1px solid var(--border-md); border-radius:var(--radius); box-shadow:0 20px 70px rgba(0,0,0,.5); }
  header { position:sticky; top:0; z-index:2; display:flex; justify-content:space-between; align-items:center;
           padding:.6rem 1rem; background:var(--surface); border-bottom:1px solid var(--border); }
  .title { display:flex; align-items:center; gap:.55rem; color:var(--primary); }
  .title div { display:flex; flex-direction:column; gap:.12rem; }.title b { color:var(--text); font-size:.96rem; }
  .title span { color:var(--text-3); font-size:.68rem; }
  .header-actions { display:flex; align-items:center; gap:.7rem; }
  .side-badge { color:var(--side-color); background:var(--side-tint); border:1px solid var(--side-color);
                border-radius:var(--radius-sm); padding:.3rem .5rem; font-size:.65rem; font-weight:700; white-space:nowrap; }
  .icon { border:0; background:none; color:var(--text-3); cursor:pointer; padding:.3rem; display:flex; border-radius:var(--radius-sm); }
  .icon:hover { background:var(--surface-3); color:var(--text); }.icon:disabled { opacity:.5; cursor:wait; }
  .icon:focus-visible,.choice:focus-visible,input:focus-visible,.persist-check:focus-within,
  .attach-check:focus-within { outline:2px solid var(--primary); outline-offset:2px; }
  .loading { padding:2rem; color:var(--text-3); text-align:center; }
  .symbol-row { display:flex; align-items:end; gap:1rem; padding:.65rem 1rem; border-bottom:1px solid var(--border); flex-wrap:wrap; }
  label { display:flex; flex-direction:column; gap:.3rem; color:var(--text-3); font-size:.68rem; }
  .persist-check { margin-top:.8rem; flex-direction:row; align-items:flex-start; gap:.55rem;
                   padding:.7rem; border:1px solid var(--border); border-radius:var(--radius-sm);
                   background:var(--surface-2); }
  .persist-check input { min-width:auto; margin-top:.15rem; }
  .persist-check span { display:flex; flex-direction:column; gap:.15rem; }
  .persist-check b { color:var(--text); font-size:.75rem; }
  .persist-check em { color:var(--text-3); font-style:normal; }
  .attach-stop { margin-top:.8rem; padding:.7rem; border:1px solid var(--border);
                 border-radius:var(--radius-sm); background:var(--surface); }
  .attach-stop.on { border-left:3px solid var(--success); }
  .attach-check { flex-direction:row; align-items:flex-start; gap:.55rem; cursor:pointer; }
  .attach-check input { min-width:auto; margin-top:.15rem; }
  .attach-check span { display:flex; flex-direction:column; gap:.15rem; }
  .attach-check b { color:var(--text); font-size:.75rem; }
  .attach-check em { color:var(--text-3); font-style:normal; line-height:1.4; }
  .attach-check.recurring { margin-top:.65rem; }
  .stop-grid { margin-top:.65rem; }
  input { background:var(--surface-2); border:1px solid var(--border-md); border-radius:var(--radius-sm);
          color:var(--text); padding:.5rem .6rem; font:inherit; min-width:150px; }
  .quote { display:grid; grid-template-columns:auto auto auto; align-items:center; gap:.45rem; color:var(--text-3); font-size:.68rem; }
  .quote b { color:var(--text); font-size:.85rem; }
  .dialog,.review-dialog { --side-color:var(--success); --side-tint:color-mix(in srgb,var(--side-color) 14%,var(--surface-2)); }
  .sell { --side-color:var(--danger); }
  :global(html[data-theme='light']) .dialog,
  :global(html[data-theme='light']) .review-dialog { --side-color:color-mix(in srgb,var(--success) 80%,var(--text)); }
  :global(html[data-theme='light']) .sell { --side-color:color-mix(in srgb,var(--danger) 80%,var(--text)); }
  .dialog header { border-top:3px solid var(--side-color); }
  .dialog .btn-primary,.review-dialog .btn-primary { background:var(--side-color); color:var(--bg); }
  .dialog .footer > .btn-primary { justify-content:center; font-weight:700; }
  .choices { padding:.5rem 1rem .6rem; }
  .side-control { display:flex; flex-direction:column; gap:.3rem; padding:.65rem 1rem 0; }
  .embedded .side-control { padding:.7rem .7rem 0; }
  .side-picker { display:flex; width:100%; gap:.3rem; padding:.25rem;
                 background:var(--surface-2); border:1px solid var(--border-md); border-radius:var(--radius); }
  .side-picker button { flex:1; display:flex; align-items:center; justify-content:center; gap:.5rem;
                        min-height:32px; padding:.3rem .55rem; border:1px solid transparent;
                        background:transparent; color:var(--text-2); border-radius:var(--radius-sm); cursor:pointer; font:inherit; font-weight:700; }
  .side-picker .active { border-color:var(--side-color); background:var(--side-color); color:var(--bg); }
  .selection-mark { display:inline-flex; align-items:center; justify-content:center; width:18px; height:18px; flex:none; }
  h3 { margin:0 0 .4rem; color:var(--text-2); font-size:.7rem; }
  .choice-grid { display:grid; grid-template-columns:repeat(4,minmax(0,1fr)); gap:.45rem; }
  .choice { min-height:32px; text-align:left; border:1px solid var(--border-md); font-size:.78rem; font-weight:600;
            background:var(--surface-2); color:var(--text); border-radius:var(--radius-sm); padding:.3rem .55rem; cursor:pointer; }
  .choice:hover { background:var(--surface-3); }
  .choice.selected { border-color:var(--side-color); background:var(--side-tint); }
  .side-picker button:focus-visible, .more-types summary:focus-visible, .intent-help summary:focus-visible {
    outline:2px solid var(--primary); outline-offset:2px;
  }
  .more-types summary { width:fit-content; padding:.4rem 0; color:var(--primary); cursor:pointer; font-size:.78rem; }
  .intent-variant { margin:.6rem 0; }
  .intent-help { position:relative; }
  .intent-help summary { cursor:pointer; list-style:none; text-align:center; width:1.4rem; color:var(--text); border:1px solid var(--border-md); border-radius:50%; }
  .intent-help p { position:absolute; right:0; z-index:1; width:min(16rem,60vw); padding:.55rem;
                   background:var(--surface); border:1px solid var(--border-md); border-radius:var(--radius-sm); color:var(--text); font-size:.75rem; }
  .embedded .choice-grid { grid-template-columns:repeat(2,minmax(0,1fr)); }
  .form-card { scroll-margin-top:.75rem; margin:0 1rem 1rem; padding:.8rem; background:var(--surface-2); border:1px solid var(--border-md); border-radius:var(--radius-sm); }
  .form-head { display:flex; justify-content:space-between; margin-bottom:.65rem; }.form-head div { display:flex; align-items:center; gap:.5rem; }
  .form-head b { font-size:.82rem; }.form-head span { color:var(--text-3); font-size:.65rem; }
  .holding-card { margin-bottom:.75rem; padding:.7rem; border:1px solid var(--border); border-radius:var(--radius-sm);
                  background:var(--surface); }
  .holding-head { display:flex; align-items:center; justify-content:space-between; gap:.7rem; }
  .holding-title { display:flex; align-items:center; gap:.45rem; color:var(--primary); min-width:0; }
  .holding-title span { display:flex; flex-direction:column; gap:.12rem; min-width:0; }
  .holding-title b { color:var(--text); font-size:.75rem; }
  .holding-title small { color:var(--text-3); font-size:.62rem; white-space:nowrap; overflow:hidden; text-overflow:ellipsis; }
  .holding-refresh { display:flex; align-items:center; gap:.3rem; flex:none; border:1px solid var(--border-md);
                     border-radius:var(--radius-sm); padding:.35rem .5rem; background:var(--surface-2);
                     color:var(--text-2); font:inherit; font-size:.65rem; cursor:pointer; }
  .holding-refresh:hover { color:var(--text); border-color:var(--border-hover); }
  .holding-refresh:disabled { opacity:.6; cursor:wait; }
  .spin { display:flex; animation:spin 1s linear infinite; }
  @keyframes spin { to { transform:rotate(360deg); } }
  .holding-empty { margin:.6rem 0 0; color:var(--text-3); font-size:.67rem; line-height:1.45; }
  .holding-warning { margin:.6rem 0 0; display:flex; align-items:flex-start; gap:.35rem; color:var(--warning);
                     font-size:.67rem; line-height:1.45; }
  .holding-warning :global(svg) { flex:none; margin-top:.1rem; }
  .holding-stats { display:grid; grid-template-columns:repeat(3,minmax(0,1fr)); gap:.45rem; margin-top:.65rem; }
  .holding-stats div { display:flex; flex-direction:column; gap:.18rem; padding:.5rem .55rem;
                       border:1px solid var(--border); border-radius:var(--radius-sm); background:var(--surface-2); }
  .holding-stats span { color:var(--text-3); font-size:.61rem; }
  .holding-stats b { color:var(--text); font-size:.72rem; }
  .holding-stats .gain { color:var(--success); }
  .holding-stats .loss { color:var(--danger); }
  .holding-actions { display:flex; flex-wrap:wrap; gap:.35rem; margin-top:.6rem; }
  .holding-actions button { border:1px solid var(--border-md); border-radius:var(--radius-sm); padding:.35rem .55rem;
                            background:var(--surface-2); color:var(--text-2); font:inherit; font-size:.65rem; cursor:pointer; }
  .holding-actions button:hover:not(:disabled) { color:var(--text); border-color:var(--primary); }
  .holding-actions button:focus-visible,.holding-refresh:focus-visible { outline:2px solid var(--primary); outline-offset:2px; }
  .holding-actions button:disabled { opacity:.45; cursor:not-allowed; }
  .holding-actions .sell-all { color:var(--danger); border-color:color-mix(in srgb,var(--danger) 40%,var(--border)); }
  .holding-note { margin:.45rem 0 0; color:var(--text-3); font-size:.63rem; line-height:1.45; }
  .holding-note b { color:var(--text-2); }
  .grid { display:grid; grid-template-columns:repeat(2,minmax(0,1fr)); gap:.6rem; }.grid input { width:100%; box-sizing:border-box; }
  .size-control { display:flex; flex-direction:column; gap:.65rem; padding:.75rem;
                  border:1px solid var(--border-md); border-radius:var(--radius-sm); background:var(--surface); }
  .field-label { color:var(--text-2); font-size:.75rem; font-weight:600; }
  .size-tabs { display:flex; gap:.25rem; padding:.25rem; border:1px solid var(--border-md);
               border-radius:var(--radius-sm); background:var(--surface-2); }
  .size-tabs button { flex:1; display:flex; align-items:center; justify-content:center; gap:.4rem;
                      border:1px solid transparent; border-radius:calc(var(--radius-sm) - 2px); min-height:32px; padding:.25rem .45rem;
                      background:transparent; color:var(--text-2); font:inherit; font-size:.75rem; cursor:pointer; }
  .size-tabs button:hover { color:var(--text); background:var(--surface-3); }
  .size-tabs button.active { color:var(--text); background:var(--side-tint); border-color:var(--side-color); font-weight:600; }
  .size-tabs button:focus-visible { outline:2px solid var(--primary); outline-offset:2px; }
  .size-control label { color:var(--text-2); font-size:.75rem; min-width:0; }
  .size-control .grid { align-items:start; }
  .input-with-unit { display:flex; align-items:center; background:var(--surface-2); border:1px solid var(--border-md);
                     border-radius:var(--radius-sm); min-width:0; }
  .input-with-unit input { min-width:0; flex:1; width:0; border:0; background:transparent; }
  .input-with-unit > span { flex:none; padding-right:.6rem; font-size:.68rem; color:var(--text-2); white-space:nowrap; }
  .input-with-unit:focus-within { outline:2px solid var(--primary); outline-offset:2px; }
  .input-with-unit input:focus-visible { outline:none; }
  .size-result { display:flex; flex-wrap:wrap; justify-content:space-between; align-items:center; gap:.4rem;
                 font-size:.75rem; color:var(--text-2); }
  .size-result b { color:var(--text); }
  .sizing-note { margin:.7rem 0 0; padding:.5rem .6rem; border-left:2px solid var(--primary);
                 background:color-mix(in srgb,var(--primary) 7%,transparent); color:var(--text-2);
                 font-size:.7rem; line-height:1.45; }
  .sizing-note b { color:var(--text); }
  .trail-summary { border-left:3px solid var(--side-color); background:var(--side-tint); padding:.55rem; border-radius:var(--radius-sm); }
  .summary { margin:.7rem 0 0; color:var(--text); font-size:.75rem; line-height:1.5; font-weight:600; }
  .estimate { margin:.3rem 0 0; color:var(--text-3); font-size:.68rem; }.estimate b { color:var(--text-2); }
  .blocked-sell {
    margin:0 1rem .65rem; padding:.6rem .7rem; border-radius:var(--radius-sm);
    background:color-mix(in srgb,var(--warning,#c88) 8%,transparent);
    display:flex; flex-direction:column; gap:.5rem; align-items:flex-start;
  }
  .blocked-sell p { margin:0; font-size:.8rem; line-height:1.5; }
  .duplicate-entry {
    margin:0 1rem .65rem; padding:.6rem .7rem; border-radius:var(--radius-sm);
    background:color-mix(in srgb,var(--warning,#c88) 8%,transparent);
    display:flex; flex-direction:column; gap:.5rem; align-items:flex-start;
  }
  .duplicate-entry p { margin:0; font-size:.8rem; line-height:1.5; }
  .duplicate-entry ul { margin:0; padding-left:1.1rem; font-size:.75rem; line-height:1.5; color:var(--text-2); }
  .warning,.error { margin:.65rem 1rem; padding:.55rem .65rem; border-radius:var(--radius-sm); display:flex; gap:.35rem;
                    align-items:flex-start; color:var(--warning); background:color-mix(in srgb,var(--warning) 8%,transparent); font-size:.7rem; line-height:1.4; }
  .start-from-live { margin-left:.35rem; border:1px solid currentColor; border-radius:var(--radius-sm);
                     padding:.15rem .45rem; background:transparent; color:inherit; font:inherit; cursor:pointer; }
  .start-from-live:hover { background:color-mix(in srgb,var(--warning) 14%,transparent); }
  .start-from-live:focus-visible { outline:2px solid var(--primary); outline-offset:2px; }
  .form-card .warning { margin:.65rem 0 0; }.error { color:var(--danger); background:color-mix(in srgb,var(--danger) 8%,transparent); }
  .footer { display:flex; justify-content:flex-end; gap:.5rem; padding:.8rem 1rem; border-top:1px solid var(--border); }
  .dialog > .footer { position:sticky; bottom:0; z-index:2; background:var(--surface); }
  .outcome { margin:1rem; padding:1rem; display:flex; gap:.7rem; border:1px solid color-mix(in srgb,var(--danger) 35%,transparent);
             background:color-mix(in srgb,var(--danger) 7%,transparent); color:var(--danger); border-radius:var(--radius-sm); }
  .outcome.ok { color:var(--success); border-color:color-mix(in srgb,var(--success) 35%,transparent); background:color-mix(in srgb,var(--success) 7%,transparent); }
  .outcome div { display:flex; flex-direction:column; gap:.3rem; }.outcome p { margin:0; color:var(--text-2); font-size:.75rem; line-height:1.5; }.outcome small { color:var(--text-3); }
  @media(max-width:760px) { .choice-grid { grid-template-columns:repeat(2,minmax(0,1fr)); } }
  @media(max-width:480px) {
    .choice-grid,.grid,.holding-stats { grid-template-columns:1fr; }
    .holding-head { align-items:flex-start; }
    .holding-refresh { padding:.35rem; }
    .size-tabs { flex-direction:column; }
    .title span { max-width:10rem; }
    .side-badge { font-size:.6rem; padding:.25rem; }
  }
</style>
