<script lang="ts">
  import { onMount, onDestroy, tick } from 'svelte';
  import { newOrderMenuItems } from './newOrderMenuExtensions';
  import {
    trading,
    type ArmOrderDialogContext, type TradingStatus, type TradeProposal, type TradingExecution,
    type TradingEvent, type ReconciliationRun, type CandleArchiveStatus
  } from './api';
  import {
    RefreshCw, ShieldAlert, Activity, FileText, ListChecks, Scale, History, Power,
    Database, Download, Play, XCircle, ChevronDown, ChevronRight, LayoutDashboard,
    BellRing, ShoppingCart, AlertTriangle, BriefcaseBusiness, TrendingUp, ChartCandlestick
  } from 'lucide-svelte';
  import MarketWorkspace from './MarketWorkspace.svelte';
  import WorkspacePanel from './WorkspacePanel.svelte';
  import type { WorkspaceComposition } from './workspaceComposition';
  import WatchlistPanel from './WatchlistPanel.svelte';
  import ChartPane from './ChartPane.svelte';
  let selectedCompany: string | null = $state<string | null>(null);
  let workspaceWatchlist: WatchlistPanel | null = $state<WatchlistPanel | null>(null);
  import AlertsPanel from './AlertsPanel.svelte';
  import PriceAlertsPanel from './PriceAlertsPanel.svelte';
  let showPriceAlerts = $state(false);
  let priceAlerts: PriceAlertsPanel = $state()!;
  export async function openPriceAlert(symbol: string, target = 0, direction: 'above' | 'below' = 'above') {
    if (priceAlertsHost) return priceAlertsHost.open(symbol, target, direction);
    workspace?.focusPanel('alerts');
    showPriceAlerts = true;
    await tick();
    await priceAlerts?.open(symbol, target, undefined, direction);
  }
  import AutoOrdersPanel from './AutoOrdersPanel.svelte';
  import ArmOrderDialog from './ArmOrderDialog.svelte';
  import { orderRequests, takeOrderRequest } from './orderRequests';
  import type { CleanNewOrderPrefill } from './newOrderPrefill';
  import ActivityPanel from './ActivityPanel.svelte';
  import MoversPanel from './MoversPanel.svelte';
  import NewOrderDialog from './NewOrderDialog.svelte';
  import OrderComposer from './OrderComposer.svelte';
  import PortfolioPanel from './PortfolioPanel.svelte';
  import SideNavigation from './SideNavigation.svelte';
  import type { SectionNavigationItem } from './sectionNavigation';
  import type { SymbolExtension } from './symbolExtensions';

  
  

  /**
   * The community page owns the default destinations. A composing edition may hide this rail and
   * render the same neutral SideNavigation around a larger page that also has edition-owned panels.
   */
  const defaultNavigationItems: SectionNavigationItem[] = [
    { id: 'trading-overview', label: 'Overview', icon: LayoutDashboard },
    { id: 'trading-portfolio', label: 'Portfolio', icon: BriefcaseBusiness },
    { id: 'trading-market', label: 'Market workspace', icon: ChartCandlestick },
    { id: 'trading-activity', label: 'Activity', icon: Activity },
    { id: 'trading-movers', label: 'Market movers', icon: TrendingUp },
    { id: 'trading-automation', label: 'Orders & signals', icon: BellRing },
    { id: 'trading-ledger', label: 'Decisions & ledger', icon: History }
  ];

  const archiveNavigationItem: SectionNavigationItem = {
    id: 'trading-candle-archive', label: 'Candle archive', icon: Database
  };

  function navigationWithArchive(items: SectionNavigationItem[], available: boolean) {
    const withoutArchive = items.filter(item => item.id !== archiveNavigationItem.id);
    if (!available) return withoutArchive;

    const ledgerIndex = withoutArchive.findIndex(item => item.id === 'trading-ledger');
    if (ledgerIndex < 0) return [...withoutArchive, archiveNavigationItem];
    return [
      ...withoutArchive.slice(0, ledgerIndex),
      archiveNavigationItem,
      ...withoutArchive.slice(ledgerIndex)
    ];
  }


  /**
   * Non-null while the arming dialog is open. Both entry points — a chart level and an alert — raise the
   * same event with pre-filled context, so there is one dialog rather than one per origin.
   */
  let armContext: ArmOrderDialogContext | null = $state<ArmOrderDialogContext | null>(null);
  let autoOrdersPanel: AutoOrdersPanel | null = $state<AutoOrdersPanel | null>(null);
  let marketWorkspace: MarketWorkspace | null = $state<MarketWorkspace | null>(null);
  // The workstation deliberately keeps both community-owned presentations. "New Order" is the
  // quick modal flow; the Order ticket panel remains available for traders who prefer a docked draft.
  // Separate state prevents the toolbar action from silently moving focus or replacing a panel draft.
  let newOrderDialogOpen = $state(false);
  let selectedOrderAction: 'BUY' | 'SELL' | null = $state<'BUY' | 'SELL' | null>(null);
  let quickOrder = $state(false);
  /** Set by a `requestNewOrder`; the dialog is keyed on it, so a second request remounts it fresh. */
  let newOrderPrefill: CleanNewOrderPrefill | null = $state<CleanNewOrderPrefill | null>(null);
  let quickMenuOpen = $state(false);
  let quickMenu: HTMLDetailsElement = $state()!;
  let quickMenuToggle: HTMLElement = $state()!;
  let ticketDraftOpen = $state(false);
  let ticket: OrderComposer = $state()!;
  let orderDialogReturnFocus: HTMLElement | null = null;
  let ticketReturnFocus: HTMLElement | null = null;

  
  interface Props {
    workspace?: WorkspaceComposition | null;
    compactToolbar?: boolean;
    /**
   * Optional per-symbol contributions from whatever is composing this dashboard. Null in a community
   * build, which is why nothing below assumes any of the three components exists. See
   * `symbolExtensions.ts` for the contract and the reasoning behind it.
   */
    symbolExtension?: SymbolExtension | null;
    /** Optional account-level card in Portfolio; absent in the community edition. */
    portfolioExtraBalance?: any | null;
    portfolioHeaderAction?: any | null;
    /** Optional component in the Persistent orders panel's header, beside Refresh; absent in the community edition. */
    autoOrdersHeaderAction?: any | null;
    /**
     * Optional: price alerts are shown somewhere else (an edition's own panel), absent in the community edition. When
     * set, the Alerts panel shows technical signals only, and every "Set alert" path (chart, watchlist, alerts) calls
     * `open` instead of this surface's own price-alert form.
     */
    priceAlertsHost?: { open: (symbol: string, target: number, direction: 'above' | 'below') => void | Promise<void> } | null;
    showSideNavigation?: boolean;
    /** The workstation can place Movers in an edition-owned panel. */
    showMovers?: boolean;
    navigationItems?: SectionNavigationItem[];
    archiveAvailable?: boolean;
    /** Selected stock; drives the chart pane. */
    selectedSymbol?: string | null;
  }

  let {
    workspace = null,
    compactToolbar = false,
    symbolExtension = null,
    portfolioExtraBalance = null,
    portfolioHeaderAction = null,
    autoOrdersHeaderAction = null,
    priceAlertsHost = null,
    showSideNavigation = true,
    showMovers = true,
    navigationItems = defaultNavigationItems,
    archiveAvailable = $bindable(false),
    selectedSymbol = $bindable(null)
  }: Props = $props();

  function selectChartSymbol(event: CustomEvent<string>) {
    selectedSymbol = event.detail;
    workspace?.focusPanel('chart');
  }

  /** Brings a workspace panel forward (opening it if the layout lacks it), for an edition's toolbar controls. */
  export function focusPanel(id: string) { workspace?.focusPanel(id); }

  /** Filters the watchlist to the first watched sector `match` accepts and brings it forward, for an edition's panels. False when no
   *  watched stock is in such a sector: the filter stays as it was (a closed watchlist has been opened to ask). */
  export async function showWatchlistSector(match: (sectorName: string) => boolean): Promise<boolean> {
    if (!workspaceWatchlist) { workspace?.focusPanel('watchlist'); await tick(); }
    const shown = workspaceWatchlist?.showSector(match) ?? false;
    if (shown) workspace?.focusPanel('watchlist');
    return shown;
  }

  /** Proposal inbox: open-only by default, since a decision queue should read as empty when it is. */
  let showResolvedProposals = $state(false);
  let proposalBusy: string | null = $state<string | null>(null);
  let reconciliationBusy = $state(false);
  let resolvingExecution: string | null = $state<string | null>(null);

  async function loadProposals() {
    try {
      proposals = await trading.proposals(!showResolvedProposals);
    } catch (e) {
      error = e instanceof Error ? e.message : String(e);
    }
  }

  async function executeProposal(item: TradeProposal) {
    if (proposalBusy) return;
    const orders = item.proposal.orders?.length ?? 0;
    if (!confirm(
      `Execute this proposal?\n\n` +
      `${orders} order(s) will be handed to the trading manager. Every safety gate still applies ` +
      `(execution mode, risk limits, market hours, kill switch), so it may still be refused — but if ` +
      `they pass, this places REAL orders.`
    )) return;

    proposalBusy = item.proposalId;
    error = null;
    try {
      const result = await trading.executeProposal(item.proposalId);
      // A refusal is not a failure of the click: it usually means a gate said no (market closed,
      // reconciliation stale), and the proposal stays actionable. Say which happened.
      if (!result.accepted) error = `Not executed: ${result.reason}`;
      await Promise.all([loadProposals(), load()]);
    } catch (e) {
      error = e instanceof Error ? e.message : String(e);
    } finally {
      proposalBusy = null;
    }
  }

  async function rejectProposal(item: TradeProposal) {
    if (proposalBusy) return;
    const reason = prompt('Reject this proposal — why? (recorded on the audit trail)');
    if (reason === null) return;

    proposalBusy = item.proposalId;
    try {
      await trading.rejectProposal(item.proposalId, reason || undefined);
      await Promise.all([loadProposals(), load()]);
    } catch (e) {
      error = e instanceof Error ? e.message : String(e);
    } finally {
      proposalBusy = null;
    }
  }

  let loading = $state(true);
  let killSwitchBusy = $state(false);
  let backfillBusy = $state(false);
  let error: string | null = $state<string | null>(null);
  let status: TradingStatus | null = $state<TradingStatus | null>(null);
  let archive: CandleArchiveStatus | null = $state<CandleArchiveStatus | null>(null);
  let proposals: TradeProposal[] = $state([]);
  let executions: TradingExecution[] = $state([]);
  let events: TradingEvent[] = $state([]);
  let reconciliation: ReconciliationRun[] = $state([]);
  let tab: 'proposals' | 'executions' | 'reconciliation' | 'events' = $state<'proposals' | 'executions' | 'reconciliation' | 'events'>('proposals');
  let archivePoll: ReturnType<typeof setInterval> | null = null;
  /** Advances only when the archive poll returns fresh progress; the chart uses it to grow in place. */
  let archiveTick = $state(0);


  // Keep the decision surfaces open and tuck away dense operational detail. Every collapsed header
  // still carries its important state, so closing a panel never hides a warning or waiting work.
  // svelte-ignore state_referenced_locally -- a starting value from the workspace prop, which is fixed for the page (as before)
  let statusOpen = $state(workspace !== null);
  // svelte-ignore state_referenced_locally -- a starting value from the workspace prop, which is fixed for the page (as before)
  let archiveOpen = $state(workspace !== null);
  let ledgerOpen = $state(true);

  async function load() {
    loading = true;
    error = null;
    try {
      [status, archive, proposals, executions, reconciliation, events] = await Promise.all([
        trading.status(), trading.candleArchive(), trading.proposals(!showResolvedProposals),
        trading.executions(), trading.reconciliation(), trading.events()
      ]);
      syncArchivePolling();
    } catch (e) {
      error = e instanceof Error ? e.message : String(e);
    } finally {
      loading = false;
    }
  }

  // A backfill runs for many minutes, so the card refreshes itself while one is in flight and stops
  // polling once it finishes — no reason to keep hitting the API for a static archive.
  function syncArchivePolling() {
    const running = archive?.progress.isRunning ?? false;
    if (running && !archivePoll) {
      archivePoll = setInterval(async () => {
        try {
          archive = await trading.candleArchive();
          archiveTick += 1;
          if (!archive.progress.isRunning) syncArchivePolling();
        } catch { /* transient: the next tick retries */ }
      }, 4000);
    } else if (!running && archivePoll) {
      clearInterval(archivePoll);
      archivePoll = null;
    }
  }

  async function startBackfill() {
    if (backfillBusy || archive?.progress.isRunning) return;
    const days = archive?.missingTradingDays ?? 0;
    const minutes = Math.max(1, Math.round(days * 2.1 / 60));
    if (!confirm(
      `Backfill ${days} missing trading days of daily candles?\n\n` +
      `This runs in the background for roughly ${minutes} minute(s), paced to avoid being ` +
      `throttled by the PSX portal. It is resumable, so you can leave this page.`
    )) return;

    backfillBusy = true;
    try {
      const result = await trading.startBackfill();
      archive = result.status;
      archiveTick += 1;
      syncArchivePolling();
      if (!result.started) error = 'A backfill pass is already running.';
    } catch (e) {
      error = e instanceof Error ? e.message : String(e);
    } finally {
      backfillBusy = false;
    }
  }

  /**
   * The page's single clock. One interval here rather than one per component: it refreshes the cheap
   * status (which carries the market-open flag that live refreshes are gated on) and ticks a counter
   * the chart, watchlist, and order panels watch. The status call is what keeps that flag current, so
   * a market that opens while the page is left open is noticed within a minute instead of never.
   */
  const MARKET_TICK_MS = 60_000;
  let marketTick = $state(0);
  let marketTimer: ReturnType<typeof setInterval> | null = null;

  function startMarketClock() {
    marketTimer ??= setInterval(async () => {
      if (typeof document !== 'undefined' && document.hidden) return; // a hidden tab needs nothing
      try {
        status = await trading.status();
      } catch {
        /* transient — the next tick retries, and the chart simply does not refresh this round */
      }
      marketTick += 1;
    }, MARKET_TICK_MS);
  }

  onDestroy(() => {
    if (archivePoll) clearInterval(archivePoll);
    if (marketTimer) clearInterval(marketTimer);
  });

  const date = (value?: string) => value ? new Date(value).toLocaleString() : '—';
  const json = (value: unknown) => JSON.stringify(value, null, 2);

  const reconciliationLabel = (value: TradingStatus) => {
    if (!value.reconciliation.supported) return 'Not supported';
    const reason = value.reconciliation.reason.toLowerCase();
    if (reason.includes('session') && (reason.includes('no direct') || reason.includes('not established')))
      return 'Waiting for broker';
    if (!value.reconciliation.healthy) return 'Needs attention';
    if (!value.reconciliationFresh) return 'Stale';
    return 'Healthy';
  };

  const liveBlockReason = (value: TradingStatus) => {
    if (value.killSwitch) return 'The kill switch is active.';
    if (!value.policy.autoExecute) return 'Automatic execution is disabled by policy.';
    if (value.policy.executionMode.toLowerCase() === 'disabled') return 'Trading execution mode is disabled.';
    if (!value.reconciliation.healthy || !value.reconciliationFresh) return value.reconciliation.reason;
    return 'One or more live safety gates are not ready.';
  };

  const executionReason = (item: TradingExecution) => {
    const result = item.result as { reason?: string } | null | undefined;
    return result?.reason ?? null;
  };
  const isCancellation = (item: TradingExecution) => !!item.request && typeof item.request === 'object'
    && 'operationKind' in item.request && item.request.operationKind === 'cancel';


  async function reconcileNow() {
    if (reconciliationBusy) return;
    reconciliationBusy = true;
    error = null;
    try {
      const result = await trading.reconcileNow();
      await load();
      if (!result.reconciliation.healthy)
        error = `Broker check is still blocked: ${result.reconciliation.reason}`;
    } catch (e) {
      error = e instanceof Error ? e.message : String(e);
    } finally {
      reconciliationBusy = false;
    }
  }

  async function resolveUnknown(item: TradingExecution, resolution: 'placed' | 'not_placed' | 'cancelled' | 'not_cancelled' | 'filled') {
    if (resolvingExecution) return;
    const outcome = { placed: 'the broker shows this order or fill', not_placed: 'the broker confirms no order was placed',
      cancelled: 'the broker confirms cancellation of the original order', not_cancelled: 'the broker confirms the cancellation did not occur',
      filled: 'the broker confirms the original order filled' }[resolution];
    if (!confirm(
      `Resolve ${item.executionId}?\n\nChoose this only after checking the broker’s own activity ` +
      `and order book and confirming that ${outcome}. This does not place or retry an order.`
    )) return;
    const note = prompt('What did you verify at the broker? This note is required and is saved to the audit trail.');
    if (note === null) return;
    if (!note.trim()) {
      error = 'A broker-check note is required before an unknown outcome can be resolved.';
      return;
    }

    resolvingExecution = item.executionId;
    error = null;
    try {
      await trading.resolveUnknownExecution(item.executionId, resolution, note.trim());
      await load();
    } catch (e) {
      error = e instanceof Error ? e.message : String(e);
    } finally {
      resolvingExecution = null;
    }
  }

  async function toggleKillSwitch() {
    if (!status || killSwitchBusy) return;
    const next = !status.killSwitch;
    if (next && !confirm('Activate the kill switch? This blocks ALL trading orders immediately.')) return;
    killSwitchBusy = true;
    try {
      await trading.setKillSwitch(next);
      await load();
    } catch (e) {
      error = e instanceof Error ? e.message : String(e);
    } finally {
      killSwitchBusy = false;
    }
  }

  function openNewOrderDialog() {
    if (!newOrderDialogOpen) orderDialogReturnFocus = document.activeElement as HTMLElement;
    quickMenuOpen = false;
    quickOrder = false;
    selectedOrderAction = null;
    newOrderDialogOpen = true;
  }
  function openQuickOrder(action: 'BUY' | 'SELL') {
    if (!selectedSymbol?.trim() || newOrderDialogOpen) return;
    quickMenuOpen = false;
    orderDialogReturnFocus = quickMenuToggle;
    quickOrder = true;
    selectedOrderAction = action;
    newOrderDialogOpen = true;
  }
  function closeQuickMenu(event: MouseEvent) {
    if (quickMenuOpen && event.target instanceof Node && !quickMenu?.contains(event.target)) quickMenuOpen = false;
  }
  function quickMenuKey(event: KeyboardEvent) {
    if (event.key !== 'Escape' || !quickMenuOpen) return;
    event.preventDefault();
    event.stopPropagation();
    quickMenuOpen = false;
    quickMenuToggle?.focus();
  }
  function closeNewOrderDialog() {
    newOrderDialogOpen = false;
    newOrderPrefill = null;
    requestAnimationFrame(() => {
      if (orderDialogReturnFocus?.isConnected && orderDialogReturnFocus.getClientRects().length) orderDialogReturnFocus.focus();
      else workspace?.focusPanel('watchlist');
    });
  }
  function openOrderTicket() {
    if (!ticketDraftOpen) ticketReturnFocus = document.activeElement as HTMLElement;
    ticketDraftOpen = true;
    workspace?.focusPanel('ticket');
    requestAnimationFrame(() => ticket?.focusComposer());
  }
  function closeOrderTicket() {
    ticketDraftOpen = false;
    requestAnimationFrame(() => {
      if (ticketReturnFocus?.isConnected && ticketReturnFocus.getClientRects().length) ticketReturnFocus.focus();
      else workspace?.focusPanel('ticket');
    });
  }
  export function beginOrder(symbol:string, action: 'BUY' | 'SELL' | null = null) {
    if (!newOrderDialogOpen) {
      quickOrder = false;
      selectedSymbol = symbol;
      selectedOrderAction = action;
      orderDialogReturnFocus = document.activeElement as HTMLElement;
    }
    newOrderDialogOpen = true;
  }
  function refreshWatchlist() { if (workspace) void workspaceWatchlist?.refresh(); else void marketWorkspace?.refresh(); }

  /**
   * Opens the New Order dialog filled from a request. Already open: it is remounted on the new prefill
   * (the same as the conditional-order dialog), keeping the focus to return to; nothing is submitted.
   */
  function openNewOrderWithPrefill(prefill: CleanNewOrderPrefill) {
    if (!newOrderDialogOpen) orderDialogReturnFocus = document.activeElement as HTMLElement;
    quickMenuOpen = false;
    quickOrder = false;
    selectedSymbol = prefill.symbol;
    selectedOrderAction = prefill.action;
    newOrderPrefill = prefill;
    newOrderDialogOpen = true;
  }

  /**
   * A sibling component asked (orderRequests.ts) for one of this surface's own dialogs, pre-filled.
   * It opens the SAME dialog a chart click opens — nothing is sent until the user presses that dialog's
   * button. In a community build nothing writes the store, so this never runs.
   */
  function handleOrderRequest(pendingRequest: unknown) {
    if (!pendingRequest) return;
    const request = takeOrderRequest();
    if (!request) return;
    if (request.kind === 'arm') armContext = request.prefill;
    else if (request.kind === 'newOrder') openNewOrderWithPrefill(request.prefill);
    else void openPriceAlert(request.symbol, request.target, request.direction);
  }

  onMount(() => {
    load(); startMarketClock();
    const stopOrderRequests = orderRequests.subscribe(handleOrderRequest);
    const unregister = [
      workspace?.registerCommand({ id:'order.new', label:'New Order — open dialog', run:openNewOrderDialog }),
      workspace?.registerCommand({ id:'watchlist.search', label:'Search watched symbols', run:() => {
        workspace?.focusPanel('watchlist');
        requestAnimationFrame(() => workspaceWatchlist?.focusSearch());
      } }),
      workspace?.registerCommand({ id:'trading.refresh', label:'Refresh trading state', run:load }),
      workspace?.registerCommand({ id:'broker.check', label:'Check broker now', run:reconcileNow })
    ];
    return () => { stopOrderRequests(); unregister.forEach(dispose => dispose?.()); };
  });
  // Keep the navigation contract as narrow as possible: composers only need to know whether the
  // conditional panel exists, not receive or understand the community-owned archive payload.
  // Writes the bound prop, so it stays an effect rather than a derived value.
  $effect.pre(() => {
    archiveAvailable = archive != null;
  });
  let resolvedNavigationItems = $derived(navigationWithArchive(navigationItems, archiveAvailable));
  let unknownExecutions = $derived(executions.filter(item => item.state === 'unknown'));
</script>

<svelte:window onclick={closeQuickMenu} onkeydown={quickMenuKey} />

<WorkspacePanel {workspace} id="core-dialogs">
{#if armContext}
  <!-- Keyed on the context: a second request arriving while the dialog is open remounts it, so the
       new pre-fill is read from scratch rather than leaving the dialog's own state behind. -->
  {#key armContext}
    <ArmOrderDialog
      {...armContext}
      on:armed={() => autoOrdersPanel?.load()}
      on:close={() => armContext = null}
    />
  {/key}
{/if}

{#if newOrderDialogOpen}
  {#key newOrderPrefill}
  <NewOrderDialog
    {selectedSymbol}
    selectedAction={selectedOrderAction}
    quick={quickOrder}
    prefill={newOrderPrefill}
    on:changed={() => { load(); autoOrdersPanel?.load(); }}
    on:close={closeNewOrderDialog}
  >
    <!-- Every prop the composer offers, not the three that happened to be needed first. A
         half-forwarded slot is indistinguishable from a host that does not want the rest, so the
         next detail to need the symbol would look like a slot that cannot supply one. -->
    <!-- `order-detail` stays a slot (the editions' contract; a snippet name cannot contain a hyphen). It is filled
         from the composer's own `order-detail` slot here and re-exposed to the edition. -->
  <svelte:fragment slot="order-detail" let:symbol let:action let:orderType let:quantity let:price let:value let:conditional let:triggerLevel let:trailing let:triggerPercent>
      <!-- svelte-ignore slot_element_deprecated -->
      <slot name="order-detail" {symbol} {action} {orderType} {quantity} {price} {value} {conditional} {triggerLevel} {trailing} {triggerPercent}/>
    </svelte:fragment>
  </NewOrderDialog>
  {/key}
{/if}
</WorkspacePanel>

{#if workspace}
  <WorkspacePanel {workspace} id="ticket">
    {#if ticketDraftOpen}
      <OrderComposer docked bind:this={ticket} {selectedSymbol}
        on:changed={() => { load(); autoOrdersPanel?.load(); }}
        on:attention={() => workspace?.focusPanel('ticket')} on:close={closeOrderTicket}>
        <!-- `order-detail` stays a slot (the editions' contract; a snippet name cannot contain a hyphen). It is filled
             from the composer's own `order-detail` slot here and re-exposed to the edition. -->
  <svelte:fragment slot="order-detail" let:symbol let:action let:orderType let:quantity let:price let:value let:conditional let:triggerLevel let:trailing let:triggerPercent>
          <!-- svelte-ignore slot_element_deprecated -->
          <slot name="order-detail" {symbol} {action} {orderType} {quantity} {price} {value} {conditional} {triggerLevel} {trailing} {triggerPercent}/>
        </svelte:fragment>
      </OrderComposer>
    {:else}
      <div class="ticket-empty"><h2>Order ticket</h2><p>Keep a draft beside the market for {selectedSymbol ?? 'a symbol'}, or use New Order in the toolbar for the modal flow. Nothing is sent until you review and confirm.</p>
        <button class="btn btn-primary" onclick={openOrderTicket}>Start docked draft</button>
        <p>Ctrl+Shift+4 focuses this panel. Ctrl+Enter inside a docked draft opens review. Closing a panel preserves the draft; reload clears it.</p>
      </div>
    {/if}
  </WorkspacePanel>
{/if}

<div class="dashboard-shell" class:hosted={workspace !== null} class:without-navigation={!showSideNavigation}>
  {#if showSideNavigation}
    <aside class="side-navigation-slot">
      <SideNavigation items={resolvedNavigationItems} label="Trading Manager sections" />
    </aside>
  {/if}

<div class="page-wrap fade-in">
  <WorkspacePanel {workspace} id="core-toolbar">
  <div class:hosted-toolbar={workspace !== null} class:compact-toolbar={compactToolbar && workspace !== null}>
  <div class="page-header-row" id="trading-overview">
    <div><h1 class="page-title">Trading Manager</h1><p class="page-sub">Monitor PSX signals, prepare conditional orders, and review execution history</p></div>
    <div class="header-actions">
      <div class="new-order-split">
        <button class="btn btn-primary new-order-btn" onclick={openNewOrderDialog}>
          <ShoppingCart size={14} /> New Order
        </button>
        <details class="quick-order-menu" bind:open={quickMenuOpen} bind:this={quickMenu}>
          <summary class="btn btn-primary" bind:this={quickMenuToggle} aria-label="Quick order actions" aria-expanded={quickMenuOpen}><ChevronDown size={14} aria-hidden="true" /></summary>
          <div class="quick-order-options" role="group" aria-label="Quick limit orders">
            <button type="button" class="quick-buy" onclick={() => openQuickOrder('BUY')} disabled={!selectedSymbol?.trim()} title={selectedSymbol ? undefined : 'Select a stock first'}>Quick Buy <span>{selectedSymbol ?? 'Select a stock'}</span></button>
            <button type="button" class="quick-sell" onclick={() => openQuickOrder('SELL')} disabled={!selectedSymbol?.trim()} title={selectedSymbol ? undefined : 'Select a stock first'}>Quick Sell <span>{selectedSymbol ?? 'Select a stock'}</span></button>
            <!-- An edition's own order windows (newOrderMenuExtensions.ts); none in a community build. -->
            {#each $newOrderMenuItems as item (item.id)}
              <button type="button" class="menu-extension" title={item.title ?? undefined}
                onclick={() => { quickMenuOpen = false; item.run({ selectedSymbol: selectedSymbol?.trim() || null }); }}>
                {item.label}{#if item.detail}<span>{item.detail}</span>{/if}
              </button>
            {/each}
          </div>
        </details>
      </div>
      {#if status}
        <button
          class="btn kill-switch-btn"
          class:active={status.killSwitch}
          onclick={toggleKillSwitch}
          disabled={killSwitchBusy}
        ><Power size={14} /> {status.killSwitch ? 'Kill switch: ACTIVE — click to clear' : 'Kill switch: clear — click to stop trading'}</button>
      {/if}
      <button class="btn btn-ghost" onclick={load} disabled={loading}><RefreshCw size={14} /> Refresh</button>
    </div>
  </div>

  {#if error}<div class="error-banner">{error}</div>{/if}
  {#if loading && !status}<div class="loading-state">Loading trading state…</div>{/if}
  {#if status}
    <div class="runtime-cluster">
    {#if workspace}<div class="workspace-status-line">
      <span>{status.policy.executionMode}</span>
      <span>{status.market.isOpen ? 'Market open' : 'Market closed'}</span>
      <span>Broker: {reconciliationLabel(status)}</span>
      <span>{status.ledger.pendingProposals} proposals · {status.ledger.unknownExecutions} unknown outcomes</span>
    </div>{/if}
    <div class:blocked={!status.liveExecutionReady} class="safety-banner">
      <ShieldAlert size={19} />
      <div><b>{status.liveExecutionReady ? 'Live safety gates ready' : 'Live execution blocked'}</b>
        {#if compactToolbar && workspace}
          <button type="button" class="safety-reason-scroll"
            title={status.liveExecutionReady ? 'All reported live prerequisites are healthy.' : liveBlockReason(status)}
            onclick={(event) => { const element = event.currentTarget; element.scrollLeft = element.scrollLeft + element.clientWidth >= element.scrollWidth - 2 ? 0 : element.scrollLeft + element.clientWidth * .8; }}
            onkeydown={(event) => { if (event.key !== 'ArrowLeft' && event.key !== 'ArrowRight') return; event.preventDefault(); event.currentTarget.scrollLeft += event.key === 'ArrowRight' ? 80 : -80; }}
          >{status.liveExecutionReady ? 'All reported live prerequisites are healthy.' : liveBlockReason(status)}</button>
        {:else}<span>{status.liveExecutionReady ? 'All reported live prerequisites are healthy.' : liveBlockReason(status)}</span>{/if}
      </div>
    </div>
    </div>
  {/if}
  </div>
  </WorkspacePanel>

  {#if status}
    <WorkspacePanel {workspace} id="system">
    <section class="disclosure-card status-card" class:open={statusOpen}>
      <button
        class="disclosure-toggle"
        onclick={() => statusOpen = !statusOpen}
        aria-expanded={statusOpen}
        aria-controls="system-status-content"
      >
        <span class="disclosure-title">
          {#if statusOpen}<ChevronDown size={15} />{:else}<ChevronRight size={15} />{/if}
          <LayoutDashboard size={16} />
          <span><b>System status</b><small>Execution policy, market, and ledger health</small></span>
        </span>
        <span class="summary-chips">
          <span class="summary-chip">{status.policy.executionMode}</span>
          <span class="summary-chip" class:good={status.market.isOpen}>{status.market.isOpen ? 'Market open' : 'Market closed'}</span>
          <span class="summary-chip" class:warn={!status.reconciliation.healthy || !status.reconciliationFresh}>{status.reconciliation.healthy && status.reconciliationFresh ? 'Reconciled' : reconciliationLabel(status)}</span>
          {#if status.ledger.pendingProposals > 0}<span class="summary-chip primary">{status.ledger.pendingProposals} pending</span>{/if}
          {#if status.ledger.unknownExecutions > 0}<span class="summary-chip danger">{status.ledger.unknownExecutions} unknown</span>{/if}
        </span>
      </button>

      {#if statusOpen}
        <div class="status-grid" id="system-status-content">
          <div class="metric"><span>Mode</span><b>{status.policy.executionMode}</b><small>Auto execute: {status.policy.autoExecute ? 'on' : 'off'} · kill switch: {status.killSwitch ? 'active' : 'clear'}</small></div>
          <div class="metric"><span>Market</span><b class:good={status.market.isOpen}>{status.market.isOpen ? 'Open' : 'Closed'}</b><small>{status.market.reason}</small></div>
          <div class="metric"><span>Reconciliation</span><b class:good={status.reconciliation.healthy && status.reconciliationFresh}>{reconciliationLabel(status)}</b><small>{status.reconciliation.reason} · checked {date(status.reconciliation.checkedUtc)}</small><button class="metric-action" onclick={reconcileNow} disabled={reconciliationBusy}>{reconciliationBusy ? 'Checking broker…' : 'Check broker now'}</button></div>
          <div class="metric"><span>Pending proposals</span><b>{status.ledger.pendingProposals}</b><small>Policy {status.policy.version}</small></div>
          <div class="metric"><span>Accepted executions</span><b>{status.ledger.acceptedExecutions}</b><small>{status.ledger.submittingExecutions} submitting</small></div>
          <div class="metric"><span>Unknown broker outcomes</span><b class:danger={status.ledger.unknownExecutions > 0}>{status.ledger.unknownExecutions}</b><small>{status.ledger.unknownExecutions > 0 ? 'The broker handoff started, but its reply was lost. Check Executions before retrying.' : 'No unresolved broker handoffs.'}</small></div>
        </div>
      {/if}
    </section>

    </WorkspacePanel>
    <WorkspacePanel {workspace} id="portfolio" >
    {#snippet children({ visible })}
                <div id="trading-portfolio" class="section-anchor">
        <PortfolioPanel holdingStatus={symbolExtension?.holdingStatus ?? null} extraBalance={portfolioExtraBalance} headerAction={portfolioHeaderAction}
          orderAction={symbolExtension?.orderAction ?? null} keyboardMode={!!workspace} embedded={!!workspace} active={visible}
          on:order={event => beginOrder(event.detail.symbol, event.detail.action)}/>
      </div>

                    {/snippet}
            </WorkspacePanel>

    {#if !workspace}
    <div class="section-heading section-anchor" id="trading-market">
      <div><span class="eyebrow">Workspace</span><h2>Market overview</h2></div>
      <p>Choose a symbol, inspect its levels, and arm a plan from the chart.</p>
    </div>

    <!-- The public dashboard owns this generic workspace and its persistence. Premium inherits it
         through composition; neither edition duplicates the watchlist or chart lifecycle. -->
    <MarketWorkspace
      bind:this={marketWorkspace}
      bind:selectedSymbol
      refreshTick={marketTick}
      historyRefreshTick={archiveTick}
      {archive}
      marketOpen={status.market.isOpen}
      {symbolExtension}
      on:priceAlert={event => openPriceAlert(event.detail.symbol, event.detail.target, event.detail.direction)}
      on:arm={(event) => armContext = event.detail}
    />
    {:else}
      <WorkspacePanel {workspace} id="watchlist">
        <WatchlistPanel bind:this={workspaceWatchlist} bind:selected={selectedSymbol} bind:selectedCompany
          allowCompact={!!workspace.setPanelWidth} dense refreshTick={marketTick} marketOpen={status.market.isOpen}
          on:select={selectChartSymbol}
          on:compactChange={event => workspace?.setPanelWidth?.('watchlist', event.detail ? 180 : null)}
          on:newOrder={event => {selectedSymbol = event.detail.symbol; openNewOrderDialog();}}
          on:priceAlert={event => openPriceAlert(event.detail.symbol)}
          rowStatus={symbolExtension?.rowStatus ?? null} rowMarker={symbolExtension?.rowMarker ?? null}
          watchlistFilters={symbolExtension?.watchlistFilters ?? null}/>
      </WorkspacePanel>
      <WorkspacePanel {workspace} id="chart">
        <ChartPane symbol={selectedSymbol} companyName={selectedCompany} allowExpand={false}
          quoteDetail={symbolExtension?.quoteDetail ?? null}
          instrumentLinks={symbolExtension?.instrumentLinks ?? null}
          refreshTick={marketTick} historyRefreshTick={archiveTick} {archive}
          marketOpen={status.market.isOpen} on:priceAlert={event => openPriceAlert(event.detail.symbol, event.detail.target, event.detail.direction)} on:arm={(event) => armContext = event.detail}/>
      </WorkspacePanel>
      {#if symbolExtension?.plan}
        <WorkspacePanel {workspace} id="plan">
          {#if selectedSymbol}
            <symbolExtension.plan symbol={selectedSymbol}
              companyName={selectedCompany} allowCollapse={false}/>
          {:else}<p class="empty">Select a symbol in Watchlist or Movers to inspect its plan.</p>{/if}
        </WorkspacePanel>
      {/if}
    {/if}

    <!-- Classic keeps the compact disclosure; workspace tabs already control visibility. -->
    <WorkspacePanel {workspace} id="activity" >
    {#snippet children({ visible })}
                <div id="trading-activity" class="section-anchor">
        <ActivityPanel embedded={!!workspace} active={visible} onSelect={(symbol: string) => selectChartSymbol(new CustomEvent('select', { detail: symbol }))}/>
      </div>

                    {/snippet}
            </WorkspacePanel>
    {#if showMovers}
      <WorkspacePanel {workspace} id="movers">
        <div class="section-heading compact section-anchor" id="trading-movers">
          <div><span class="eyebrow">Market</span><h2>Today&#39;s movers</h2></div>
          <p>Whole-market screens from the AHL analytics snapshot. Click a row to chart it.</p>
        </div>
        <MoversPanel bind:selected={selectedSymbol} />
      </WorkspacePanel>
    {/if}
    {#if !workspace}
    <div class="section-heading compact section-anchor" id="trading-automation">
      <div><span class="eyebrow">Automation</span><h2>Orders &amp; signals</h2></div>
      <p>Review waiting triggers and new market alerts.</p>
    </div>

    {/if}
    <div class="alerts-row">
      <!-- One panel for every order the app places on the person's behalf: triggers, repeat-until-filled
           and stop-loss. It replaced the separate Waiting orders and Persistent orders panels. -->
      <WorkspacePanel {workspace} id="persistent">
      <AutoOrdersPanel bind:this={autoOrdersPanel} refreshTick={marketTick} keyboardMode={!!workspace} headerAction={autoOrdersHeaderAction}
        on:select={selectChartSymbol}/>
      </WorkspacePanel>
      <WorkspacePanel {workspace} id="alerts">
      {#if !priceAlertsHost}
      <div class="price-alert-tabs">
        <button class="btn" aria-pressed={!showPriceAlerts} onclick={() => showPriceAlerts = false}>Technical signals</button>
        <button class="btn" aria-pressed={showPriceAlerts} onclick={() => showPriceAlerts = true}>Price alerts</button>
      </div>
      {/if}
      {#if showPriceAlerts && !priceAlertsHost}
        <PriceAlertsPanel bind:this={priceAlerts}/>
      {:else}
      <AlertsPanel
        on:select={selectChartSymbol}
        on:arm={(e) => armContext = e.detail}
        on:alertsChanged={refreshWatchlist}
      />
      {/if}
      </WorkspacePanel>
    </div>

    {#if archive}
      <WorkspacePanel {workspace} id="archive">
      <section
        class="disclosure-card archive-card section-anchor"
        class:open={archiveOpen}
        id="trading-candle-archive"
      >
        <div class="archive-head">
          <button
            class="disclosure-toggle archive-toggle"
            onclick={() => archiveOpen = !archiveOpen}
            aria-expanded={archiveOpen}
            aria-controls="archive-content"
          >
            <span class="disclosure-title">
              {#if archiveOpen}<ChevronDown size={15} />{:else}<ChevronRight size={15} />{/if}
              <Database size={16} />
              <span><b>Candle archive</b><small>History used for support, resistance, and weekly levels</small></span>
            </span>
            <span class="summary-chips">
              <span class="summary-chip">{archive.archive.bars.toLocaleString()} bars</span>
              <span class="summary-chip">{archive.archive.symbols}/{archive.configuredSymbols} symbols</span>
              {#if archive.progress.isRunning}<span class="summary-chip primary">{archive.progress.percentComplete ?? 0}% running</span>
              {:else if archive.missingTradingDays > 0}<span class="summary-chip warn">{archive.missingTradingDays} days missing</span>
              {:else}<span class="summary-chip good">Complete</span>{/if}
            </span>
          </button>
          {#if archive.backfillEnabled}
            <button
              class="btn btn-ghost"
              onclick={startBackfill}
              disabled={backfillBusy || archive.progress.isRunning || archive.missingTradingDays === 0}
            ><Download size={14} />
              {#if archive.progress.isRunning}Backfilling…
              {:else if archive.missingTradingDays === 0}Archive complete
              {:else}Backfill {archive.missingTradingDays} days{/if}
            </button>
          {/if}
        </div>

        {#if archiveOpen}
          <div class="archive-content" id="archive-content">
            <div class="archive-stats">
              <div><span>Stored bars</span><b>{archive.archive.bars.toLocaleString()}</b></div>
              <div><span>Symbols</span><b>{archive.archive.symbols} / {archive.configuredSymbols}</b></div>
              <div><span>Coverage</span><b>{archive.archive.earliestSession ?? '—'} → {archive.archive.latestSession ?? '—'}</b></div>
              <div>
                <span>Missing days</span>
                <b class:danger={archive.missingTradingDays > 0} class:good={archive.missingTradingDays === 0}>
                  {archive.missingTradingDays}{#if archive.targetTradingDays > 0} / {archive.targetTradingDays}{/if}
                </b>
              </div>
            </div>

            {#if archive.progress.isRunning}
              <div class="progress-wrap">
                <div class="progress-bar"><div style="width:{archive.progress.percentComplete ?? 0}%"></div></div>
                <small>
                  {archive.progress.datesCompleted} / {archive.progress.datesTargeted} days
                  ({archive.progress.percentComplete ?? 0}%) ·
                  {archive.progress.sessionsStored} stored ·
                  {archive.progress.emptyDates} non-trading
                  {#if archive.progress.currentDate} · at {archive.progress.currentDate}{/if}
                </small>
              </div>
            {/if}

            {#if archive.progress.message}
              <p class="archive-note" class:warn={archive.progress.abortedForThrottling}>{archive.progress.message}</p>
            {/if}

            {#if archive.symbolsShortOfWeekly.length}
              <p class="archive-note warn">
                {archive.symbolsShortOfWeekly.length} symbol(s) cannot produce weekly levels yet:
                {#each archive.symbolsShortOfWeekly as gap, i}{i > 0 ? ', ' : ''}<b>{gap.symbol}</b>
                  ({gap.archivedBars}/{archive.dailyBarsForWeekly} bars{#if gap.missingSessions}, {gap.missingSessions} sessions never requested{/if}){/each}.
                Coverage is tracked per symbol and date, so a symbol added after the deep history was
                archived is missing those dates even when every date is on record. Use the download action
                on its watchlist row to fetch just what it needs.
              </p>
            {/if}

            {#if !archive.backfillEnabled}
              <p class="archive-note">Backfill is disabled (<code>Scan.BackfillYears = 0</code>). Weekly levels
                need roughly two years of daily history; without it the analysis reports unknown alignment.</p>
            {:else if archive.configuredSymbols === 0}
              <p class="archive-note warn">No AllowedSymbols are configured, so there is nothing to archive.
                History is stored for the configured trading universe only.</p>
            {/if}
          </div>
        {/if}
      </section>
      </WorkspacePanel>
    {/if}

    <WorkspacePanel {workspace} id="ledger">
    <section class="disclosure-card ledger-card section-anchor" class:open={ledgerOpen} id="trading-ledger">
      <button
        class="disclosure-toggle"
        onclick={() => ledgerOpen = !ledgerOpen}
        aria-expanded={ledgerOpen}
        aria-controls="ledger-content"
      >
        <span class="disclosure-title">
          {#if ledgerOpen}<ChevronDown size={15} />{:else}<ChevronRight size={15} />{/if}
          <BellRing size={16} />
          <span><b>Decisions &amp; ledger</b><small>Proposal inbox, executions, reconciliation, and audit trail</small></span>
        </span>
        <span class="summary-chips">
          <span class="summary-chip" class:primary={status.ledger.pendingProposals > 0}>{status.ledger.pendingProposals} pending</span>
          <span class="summary-chip">{executions.length} executions</span>
          {#if status.ledger.unknownExecutions > 0}<span class="summary-chip danger">{status.ledger.unknownExecutions} unknown</span>{/if}
        </span>
      </button>

      {#if ledgerOpen}
        <div id="ledger-content" class="ledger-content">
          <div class="tabs">
            <button class:active={tab === 'proposals'} onclick={() => tab = 'proposals'}><FileText size={14}/> Proposals ({proposals.length})</button>
            <button class:active={tab === 'executions'} onclick={() => tab = 'executions'}><ListChecks size={14}/> Executions ({executions.length})</button>
            <button class:active={tab === 'reconciliation'} onclick={() => tab = 'reconciliation'}><Scale size={14}/> Reconciliation ({reconciliation.length})</button>
            <button class:active={tab === 'events'} onclick={() => tab = 'events'}><History size={14}/> Audit ({events.length})</button>
          </div>

          {#if tab === 'proposals'}
            <div class="records">
        <div class="inbox-head">
          <p>
            Proposals the specialist produced from signals that arrived while nobody was watching.
            Executing one hands its orders to the deterministic manager — policy, risk engine, market
            calendar and kill switch all still apply.
          </p>
          <label class="toggle">
            <input type="checkbox" bind:checked={showResolvedProposals} onchange={loadProposals} />
            show resolved
          </label>
        </div>

        {#each proposals as item (item.proposalId)}
          <article class="record" class:resolved={item.status !== 'proposed'}>
            <header>
              <b>{item.proposalId}</b>
              <span class="state">{item.status}</span>
            </header>
            <div class="meta">
              {date(item.createdUtc)} · policy {item.policyVersion}
              {#if item.executionId} · execution {item.executionId}{/if}
            </div>
            {#if item.proposal.rationale}<p>{item.proposal.rationale}</p>{/if}
            {#if item.stateReason}<p class="reason">{item.stateReason}</p>{/if}
            <details class="record-details" open={item.status === 'proposed'}>
              <summary>{item.proposal.orders?.length ?? 0} proposed order(s)</summary>
              <pre>{json(item.proposal.orders ?? [])}</pre>
            </details>

            {#if item.status === 'proposed'}
              <div class="record-actions">
                <button class="btn btn-primary" onclick={() => executeProposal(item)} disabled={proposalBusy !== null}>
                  <Play size={13} /> {proposalBusy === item.proposalId ? 'Executing…' : 'Execute'}
                </button>
                <button class="btn btn-danger" onclick={() => rejectProposal(item)} disabled={proposalBusy !== null}>
                  <XCircle size={13} /> Reject
                </button>
              </div>
            {/if}
          </article>
        {:else}
          <div class="empty">
            <Activity size={26}/>
            {showResolvedProposals ? 'No proposals recorded' : 'Inbox empty — nothing waiting on a decision'}
          </div>
        {/each}
            </div>
          {:else if tab === 'executions'}
            <div class="records">
              {#if unknownExecutions.length}
                <div class="unknown-help"><AlertTriangle size={14} /><span><b>{unknownExecutions.length} outcome(s) need checking.</b> “Unknown” means submission began but no reliable broker reply came back. Do not repeat the order until the broker activity/order book confirms whether it exists.</span></div>
              {/if}
              {#each executions as item}<article class="record" class:unknown={item.state === 'unknown'}><header><b>{item.executionId}</b><span class="state">{item.state.replaceAll('_', ' ')}</span></header><div class="meta">{date(item.createdUtc)} · policy {item.policyVersion}</div>{#if executionReason(item)}<p class="reason">{executionReason(item)}</p>{/if}<details class="record-details" open={item.state === 'unknown'}><summary>View execution data</summary><pre>{json(item.result ?? item.request)}</pre></details>{#if item.state === 'unknown'}<div class="record-actions">{#if isCancellation(item)}<button class="btn btn-primary" onclick={() => resolveUnknown(item, 'cancelled')} disabled={resolvingExecution !== null}>Broker confirms cancellation</button><button class="btn btn-ghost" onclick={() => resolveUnknown(item, 'not_cancelled')} disabled={resolvingExecution !== null}>Broker confirms not cancelled</button><button class="btn btn-ghost" onclick={() => resolveUnknown(item, 'filled')} disabled={resolvingExecution !== null}>Broker confirms order filled</button>{:else}<button class="btn btn-primary" onclick={() => resolveUnknown(item, 'placed')} disabled={resolvingExecution !== null}>Broker shows order/fill</button><button class="btn btn-ghost" onclick={() => resolveUnknown(item, 'not_placed')} disabled={resolvingExecution !== null}>Broker confirms not placed</button>{/if}</div>{/if}</article>{:else}<div class="empty">No executions recorded</div>{/each}
            </div>
          {:else if tab === 'reconciliation'}
            <div class="records">
              {#each reconciliation as item}<article class="record"><header><b>{item.reconciliationId}</b><span class="state">{item.state}</span></header><div class="meta">{date(item.startedUtc)}</div><details class="record-details"><summary>View reconciliation details</summary><pre>{json(item.details)}</pre></details></article>{:else}<div class="empty">No reconciliation runs recorded</div>{/each}
            </div>
          {:else}
            <div class="records">
              {#each events as item}<article class="record"><header><b>{item.eventType}</b><span class="meta">#{item.eventId}</span></header><div class="meta">Execution {item.executionId} · {date(item.createdUtc)}</div><details class="record-details"><summary>View event payload</summary><pre>{json(item.payload)}</pre></details></article>{:else}<div class="empty">No audit events recorded</div>{/each}
            </div>
          {/if}
        </div>
      {/if}
    </section>
    </WorkspacePanel>
  {/if}
</div>
</div>

<style>
  .price-alert-tabs { display:flex; gap:.4rem; padding:.5rem .75rem; }
  .price-alert-tabs [aria-pressed="true"] { border-color:var(--primary); }
  .ticket-empty { padding:1rem; color:var(--text-2); font-size:.8rem; line-height:1.6; }
  .ticket-empty h2 { font-size:1rem; color:var(--text); }
  .hosted { display:contents; }
  .hosted-toolbar { display:grid; grid-template-columns:max-content minmax(0,1fr) max-content; align-items:center; gap:.35rem .75rem; padding:.28rem .55rem; background:var(--surface); }
  .hosted-toolbar .page-header-row { display:contents; margin:0; }
  .hosted-toolbar .page-header-row > div:first-child { grid-column:1; grid-row:1; }
  .hosted-toolbar .header-actions { grid-column:3; grid-row:1; }
  .hosted-toolbar .page-title { font-size:.9rem; margin:0; }
  .hosted-toolbar .page-sub { display:none; }
  .hosted-toolbar .runtime-cluster { grid-column:2; grid-row:1; min-width:0; display:flex; align-items:center; gap:.65rem; }
  .hosted-toolbar .safety-banner, .hosted-toolbar .error-banner { margin:0; padding:.25rem .45rem; font-size:.68rem; border-radius:4px; }
  .hosted-toolbar > .error-banner { grid-column:1 / -1; }
  .hosted-toolbar .safety-banner div { flex-direction:row; gap:.5rem; flex-wrap:wrap; }
  .hosted-toolbar .kill-switch-btn { padding:.3rem .5rem; font-size:.65rem; }
  .hosted-toolbar .workspace-status-line { flex:0 1 auto; flex-wrap:wrap; gap:.6rem; margin:0; }
  .hosted-toolbar .safety-banner { flex:0 1 auto; min-width:0; }
  .compact-toolbar { gap:.2rem .5rem; padding:.15rem .45rem; }
  .compact-toolbar .runtime-cluster { gap:.45rem; }
  .compact-toolbar .workspace-status-line { flex-wrap:nowrap; gap:.4rem; white-space:nowrap; }
  .compact-toolbar .safety-banner { padding:.2rem .4rem; max-width:100%; box-sizing:border-box; }
  .compact-toolbar .safety-banner div { min-width:0; flex-wrap:nowrap; }
  .compact-toolbar .safety-banner b { flex:none; }
  .compact-toolbar .safety-reason-scroll { flex:1 1 18rem; min-width:0; padding:0; border:0; background:none; color:var(--text-2); font:inherit; font-size:.75rem; text-align:left; overflow-x:auto; overflow-y:hidden; white-space:nowrap; scrollbar-width:thin; cursor:e-resize; }
  .compact-toolbar .safety-reason-scroll:focus-visible { outline:2px solid var(--primary); outline-offset:-2px; }
  .runtime-cluster { display:contents; }
  .workspace-status-line { display:flex; flex-wrap:wrap; gap:1rem; margin-top:.3rem; font-size:.65rem; color:var(--text-2); }

  .dashboard-shell { display:grid; grid-template-columns:minmax(0,1fr) 4.2rem; align-items:stretch; }
  .dashboard-shell.without-navigation { display:block; }
  .side-navigation-slot {
    grid-column:2; grid-row:1; min-width:0;
    display:flex; align-items:flex-start; justify-content:flex-end;
    padding:.75rem .75rem .75rem 0;
  }
  .page-wrap { grid-column:1; grid-row:1; }
  .section-anchor, #trading-overview { scroll-margin-top:1rem; }
  .page-header-row { display:flex; justify-content:space-between; align-items:flex-start; gap:1rem; margin-bottom:1.25rem; }
  .header-actions { display:flex; gap:.6rem; align-items:center; }
  .new-order-btn { display:flex; align-items:center; gap:.4rem; white-space:nowrap; font-weight:700; }
  .new-order-split { position:relative; display:flex; align-items:stretch; }
  .new-order-split .new-order-btn { border-radius:var(--radius-sm) 0 0 var(--radius-sm); }
  .quick-order-menu { position:static; }
  .quick-order-menu > summary { display:flex; align-items:center; justify-content:center; list-style:none;
                                height:100%; min-width:2rem; padding:.4rem .5rem; border-left:1px solid var(--bg); border-radius:0 var(--radius-sm) var(--radius-sm) 0; }
  .quick-order-menu > summary::-webkit-details-marker { display:none; }
  .quick-order-options { position:absolute; top:calc(100% + .4rem); left:0; z-index:20; min-width:210px; padding:.35rem;
                         border:1px solid var(--border-md); border-radius:var(--radius-sm); background:var(--surface); box-shadow:0 10px 30px #0005; }
  .quick-order-options button { display:flex; align-items:center; justify-content:space-between; gap:1rem; width:100%; min-height:44px;
                               padding:.6rem; border:0; border-radius:var(--radius-sm); background:transparent; font:inherit; font-size:.8rem; font-weight:600; text-align:left; cursor:pointer; }
  .quick-order-options button:hover:not(:disabled) { background:var(--surface-2); }
  .quick-order-options button:disabled { opacity:.5; cursor:default; }
  .quick-buy { color:var(--success); }.quick-sell { color:var(--danger); }
  .menu-extension { color:var(--text); border-top:1px solid var(--border) !important; }
  .quick-order-options button span { color:var(--text-2); font-size:.7rem; font-weight:400; }
  .new-order-split button:focus-visible,.quick-order-menu > summary:focus-visible { outline:2px solid var(--primary); outline-offset:2px; }
  .kill-switch-btn { display:flex; align-items:center; gap:.4rem; border:1px solid rgba(52,211,153,.35); background:rgba(52,211,153,.08); color:var(--success); border-radius:var(--radius); padding:.55rem .9rem; font-size:.78rem; font-weight:600; cursor:pointer; }
  .kill-switch-btn.active { border-color:rgba(248,113,113,.45); background:rgba(248,113,113,.15); color:var(--danger); }
  .kill-switch-btn:disabled { opacity:.6; cursor:wait; }
  .error-banner,.safety-banner { border:1px solid rgba(52,211,153,.25); background:rgba(52,211,153,.08); padding:.9rem 1rem; border-radius:var(--radius); margin-bottom:1rem; display:flex; gap:.75rem; align-items:center; color:var(--success); }
  .error-banner,.safety-banner.blocked { border-color:rgba(248,113,113,.3); background:rgba(248,113,113,.08); color:var(--danger); }
  .safety-banner div { display:flex; flex-direction:column; gap:.2rem; }.safety-banner span { font-size:.75rem; color:var(--text-2); }
  .loading-state,.empty { color:var(--text-3); padding:2rem; text-align:center; }

  /* Dense supporting information is exposed through consistent, state-rich disclosure headers. */
  .disclosure-card {
    background:var(--surface); border:1px solid var(--border); border-radius:var(--radius);
    margin-bottom:1.25rem; overflow:hidden; transition:border-color .15s ease;
  }
  .disclosure-card.open { border-color:var(--border-md); }
  .disclosure-toggle {
    width:100%; min-width:0; display:flex; justify-content:space-between; align-items:center; gap:1rem;
    padding:.8rem 1rem; border:0; background:transparent; color:var(--text); font:inherit;
    text-align:left; cursor:pointer;
  }
  .disclosure-toggle:hover { background:var(--surface-2); }
  .disclosure-toggle:focus-visible { outline:2px solid var(--primary); outline-offset:-2px; }
  .disclosure-title { display:flex; align-items:center; gap:.5rem; min-width:0; color:var(--primary); }
  .disclosure-title > span { display:flex; flex-direction:column; gap:.12rem; min-width:0; }
  .disclosure-title b { color:var(--text); font-size:.86rem; }
  .disclosure-title small { color:var(--text-3); font-size:.69rem; font-weight:400; white-space:nowrap; overflow:hidden; text-overflow:ellipsis; }
  .summary-chips { display:flex; justify-content:flex-end; align-items:center; gap:.35rem; flex-wrap:wrap; }
  .summary-chip {
    display:inline-flex; align-items:center; white-space:nowrap; border:1px solid var(--border-md);
    border-radius:999px; padding:.13rem .45rem; color:var(--text-3); font-size:.62rem;
  }
  .summary-chip.good { color:var(--success); border-color:color-mix(in srgb, var(--success) 35%, transparent); }
  .summary-chip.warn { color:var(--warning); border-color:color-mix(in srgb, var(--warning) 35%, transparent); }
  .summary-chip.danger { color:var(--danger); border-color:color-mix(in srgb, var(--danger) 35%, transparent); }
  .summary-chip.primary { color:var(--primary); border-color:color-mix(in srgb, var(--primary) 35%, transparent); }

  .status-grid { display:grid; grid-template-columns:repeat(auto-fit,minmax(180px,1fr)); gap:.65rem; padding:0 1rem 1rem; }
  .metric { background:var(--surface-2); border:1px solid var(--border); border-radius:var(--radius-sm); padding:.8rem; display:flex; flex-direction:column; gap:.35rem; }
  .metric span,.metric small { color:var(--text-3); font-size:.7rem; }.metric b { color:var(--text); font-size:1.05rem; }.metric b.good { color:var(--success); }.metric b.danger { color:var(--danger); }
  .metric-action { align-self:flex-start; margin-top:.15rem; border:0; padding:0; background:none; color:var(--primary); font:inherit; font-size:.7rem; font-weight:650; cursor:pointer; }
  .metric-action:hover { text-decoration:underline; }.metric-action:disabled { opacity:.55; cursor:wait; }
  .section-heading { display:flex; justify-content:space-between; align-items:flex-end; gap:1rem; margin:1.55rem 0 .75rem; }
  .section-heading.compact { margin-top:1.4rem; }
  .section-heading h2 { margin:.12rem 0 0; color:var(--text); font-size:.98rem; font-weight:600; }
  .section-heading p { margin:0; color:var(--text-3); font-size:.7rem; text-align:right; }
  .eyebrow { color:var(--primary); font-size:.6rem; font-weight:700; letter-spacing:.09em; text-transform:uppercase; }
  .alerts-row { display:grid; grid-template-columns:repeat(2,minmax(0,1fr)); gap:.75rem; margin-bottom:1.25rem; align-items:start; }
  @media (max-width: 900px) {
    .alerts-row { grid-template-columns:minmax(0,1fr); }
  }

  @media (min-width: 901px) and (max-width: 1300px) {
    .hosted-toolbar { grid-template-columns:max-content minmax(0,1fr); }
    .hosted-toolbar .header-actions { grid-column:2; }
    .hosted-toolbar .runtime-cluster { grid-column:1 / -1; grid-row:2; }
  }
  @media (max-width: 900px) {
    .hosted-toolbar { display:flex; flex-wrap:wrap; }
    .hosted-toolbar .page-header-row { display:flex; flex:1 1 100%; align-items:center; }
    .hosted-toolbar .runtime-cluster { display:flex; flex:1 1 100%; flex-wrap:wrap; }
    .compact-toolbar .workspace-status-line,
    .compact-toolbar .safety-banner div { flex-wrap:wrap; white-space:normal; }
    .hosted-toolbar .header-actions { flex-wrap:wrap; }
  }
  .archive-head { display:flex; justify-content:space-between; align-items:stretch; gap:.5rem; }
  .archive-toggle { flex:1 1 auto; width:auto; }
  .archive-head .btn { display:flex; align-items:center; gap:.4rem; white-space:nowrap; margin:.55rem .65rem .55rem 0; }
  .archive-content { display:flex; flex-direction:column; gap:.85rem; padding:0 1rem 1rem; }
  .archive-stats { display:grid; grid-template-columns:repeat(auto-fit,minmax(150px,1fr)); gap:.6rem; }
  .archive-stats div { display:flex; flex-direction:column; gap:.25rem; background:var(--surface-2); border-radius:var(--radius-sm); padding:.6rem .7rem; }
  .archive-stats span { color:var(--text-3); font-size:.68rem; }
  .archive-stats b { color:var(--text); font-size:.82rem; overflow-wrap:anywhere; }
  .archive-stats b.good { color:var(--success); } .archive-stats b.danger { color:var(--warning, #fbbf24); }
  .progress-wrap { display:flex; flex-direction:column; gap:.35rem; }
  .progress-bar { height:6px; background:var(--surface-2); border-radius:999px; overflow:hidden; }
  .progress-bar div { height:100%; background:var(--primary); transition:width .4s ease; }
  .progress-wrap small { color:var(--text-3); font-size:.68rem; }
  .archive-note { color:var(--text-2); font-size:.72rem; margin:0; }
  .archive-note.warn { color:var(--warning, #fbbf24); }
  .archive-note code { background:var(--surface-2); padding:.1rem .3rem; border-radius:3px; font-size:.68rem; }
  .ledger-content { padding:0 1rem 1rem; }
  .tabs { display:flex; flex-wrap:wrap; gap:.4rem; border-bottom:1px solid var(--border); margin-bottom:1rem; }
  .tabs button { display:flex; gap:.4rem; align-items:center; border:0; border-bottom:2px solid transparent; background:none; color:var(--text-2); padding:.7rem .8rem; cursor:pointer; }.tabs button.active { color:var(--primary); border-bottom-color:var(--primary); }
  .inbox-head { display:flex; justify-content:space-between; align-items:flex-start; gap:1rem; flex-wrap:wrap; }
  .inbox-head p { margin:0; color:var(--text-3); font-size:.72rem; line-height:1.55; max-width:70ch; }
  .inbox-head .toggle { display:flex; align-items:center; gap:.3rem; color:var(--text-3); font-size:.7rem; cursor:pointer; white-space:nowrap; }
  .record.resolved { opacity:.6; }
  .record.unknown { border-color:color-mix(in srgb,var(--danger) 45%,var(--border)); }
  .record .reason { color:var(--warning); font-size:.73rem; }
  .unknown-help { display:flex; gap:.5rem; align-items:flex-start; padding:.7rem .8rem; color:var(--danger);
                  background:color-mix(in srgb,var(--danger) 8%,transparent); border:1px solid color-mix(in srgb,var(--danger) 30%,transparent);
                  border-radius:var(--radius-sm); font-size:.72rem; line-height:1.5; }
  .unknown-help span { color:var(--text-2); }.unknown-help b { color:var(--danger); }
  .record-actions { display:flex; gap:.5rem; margin-top:.6rem; }
  .record-actions .btn { display:flex; align-items:center; gap:.35rem; }
  .records { display:flex; flex-direction:column; gap:.7rem; }.record { background:var(--surface); border:1px solid var(--border); border-radius:var(--radius); padding:1rem; }.record header { display:flex; justify-content:space-between; gap:1rem; color:var(--text); }.record header b { font-family:monospace; font-size:.8rem; overflow-wrap:anywhere; }.state { color:var(--primary); text-transform:uppercase; font-size:.68rem; }.meta { color:var(--text-3); font-size:.68rem; margin-top:.35rem; }.record p { color:var(--text-2); font-size:.8rem; }.record pre { background:var(--surface-2); border-radius:var(--radius-sm); padding:.7rem; max-height:240px; overflow:auto; color:var(--text-2); font-size:.7rem; white-space:pre-wrap; }
  .record-details { margin-top:.65rem; }
  .record-details summary { color:var(--text-3); font-size:.7rem; cursor:pointer; user-select:none; }
  .record-details summary:hover { color:var(--text-2); }
  .record-details pre { margin:.5rem 0 0; }

  @media (max-width: 640px) {
    .hosted-toolbar { display:flex; flex-wrap:wrap; }
    .hosted-toolbar .page-header-row { display:flex; flex:1 1 100%; }
    .hosted-toolbar .runtime-cluster { flex:1 1 100%; flex-wrap:wrap; }
    .page-header-row { flex-direction:column; align-items:stretch; margin-bottom:1rem; }
    .header-actions { flex-wrap:wrap; }
    .kill-switch-btn { flex:1 1 230px; white-space:normal; justify-content:center; }
    .safety-banner { align-items:flex-start; }
    .status-grid { grid-template-columns:repeat(auto-fit,minmax(145px,1fr)); gap:.5rem; }
    .metric { padding:.75rem; }
    .disclosure-toggle { align-items:flex-start; flex-direction:column; gap:.55rem; }
    .summary-chips { justify-content:flex-start; padding-left:2.95rem; }
    .archive-head { flex-direction:column; }
    .archive-head .btn { margin:0 .75rem .75rem; align-self:flex-start; }
    .archive-toggle { width:100%; }
    .section-heading { align-items:flex-start; }
    .section-heading p { display:none; }
    .archive-stats { grid-template-columns:repeat(auto-fit,minmax(125px,1fr)); }
    .tabs { flex-wrap:nowrap; overflow-x:auto; }
    .tabs button { flex:0 0 auto; padding-inline:.6rem; }
  }

  @media (max-width: 980px) {
    .dashboard-shell { display:block; }
    .side-navigation-slot {
      position:sticky; top:0; z-index:40;
      display:block;
      padding:.5rem .75rem 0;
      background:linear-gradient(var(--bg) 72%, transparent);
    }
    .section-anchor, #trading-overview { scroll-margin-top:4.75rem; }
  }

  @media (max-width: 420px) {
    .status-grid, .archive-stats { grid-template-columns:minmax(0,1fr); }
    .summary-chips { padding-left:0; }
  }
</style>
