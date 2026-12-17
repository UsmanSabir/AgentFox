<script lang="ts">
  import { tick, untrack } from 'svelte';
  import { Bell, BellOff, Pin, Lock, MoreHorizontal, X } from 'lucide-svelte';
  import type { WatchlistEntry, CandleArchiveStatus } from './api';
  import type { SymbolExtensionComponent } from './symbolExtensions';
  import LivePriceInline from './LivePriceInline.svelte';
  import { retainedWatchlistFocus, watchlistGridTarget, type WatchlistAction } from './watchlistNavigation';

  
  
  interface Props {
    // Presentation only: no requests, timers, order types or mutation logic live in this component.
    entries: WatchlistEntry[];
    selected: string | null;
    archive: CandleArchiveStatus | null;
    rowStatus?: SymbolExtensionComponent | null;
    /** Icon-sized marker beside the symbol, drawn only in the compact rail (which hides `rowStatus`). */
    rowMarker?: SymbolExtensionComponent | null;
    busy?: boolean;
    /** Narrow workspace rail: symbol, price and daily move; details remain in row actions. */
    compact?: boolean;
    canReorder?: boolean;
    onSelect: (symbol:string) => void;
    onAction: (action:WatchlistAction, symbol:string) => Promise<void>;
    onSearch: () => void;
    onSearchEscape: (event:KeyboardEvent) => void;
    onDragStart: (event:DragEvent, entry:WatchlistEntry) => void;
    onDragOver: (event:DragEvent, entry:WatchlistEntry) => void;
    onDrop: (event:DragEvent, entry:WatchlistEntry) => void;
    onDragEnd: () => void;
    dragOverSymbol?: string | null;
  }

  let {
    entries,
    selected,
    archive,
    rowStatus = null,
    rowMarker = null,
    busy = false,
    compact = false,
    canReorder = false,
    onSelect,
    onAction,
    onSearch,
    onSearchEscape,
    onDragStart,
    onDragOver,
    onDrop,
    onDragEnd,
    dragOverSymbol = null
  }: Props = $props();

  let grid: HTMLDivElement = $state()!;
  let menu: HTMLDialogElement = $state()!;
  let focused: string | null = $state<string | null>(null);
  let column = $state(0);
  let menuSymbol: string | null = $state<string | null>(null);
  let actionBusy = $state(false);
  let actionError = $state('');
  let returnColumn = 0;
  function reconcileFocus(next:WatchlistEntry[], picked:string | null) {
    const retained = retainedWatchlistFocus(next.map(e => e.symbol), focused, picked);
    if (retained !== focused) {
      const restore = typeof document !== 'undefined' && grid?.contains(document.activeElement);
      focused = retained;
      if (restore && focused) void focusCell(focused, column);
    }
  }

  async function focusCell(symbol:string, nextColumn:number) {
    focused = symbol; column = nextColumn;
    await tick();
    const row = Array.from(grid?.querySelectorAll<HTMLElement>('[data-symbol]') ?? []).find(e => e.dataset.symbol === symbol);
    const cell = row?.querySelector<HTMLElement>(`[data-col="${nextColumn}"]`);
    cell?.focus({preventScroll:true});
    cell?.scrollIntoView({block:'nearest',inline:'nearest'});
  }
  export function focusSymbol(symbol:string) {
    return focusCell(symbol, 0);
  }
  async function openActions(symbol:string, fromColumn = column) {
    menuSymbol = symbol; returnColumn = fromColumn; actionError = '';
    await tick();
    menu.showModal();
    menu.querySelector<HTMLButtonElement>('.action:not(:disabled)')?.focus();
  }
  function closeActions() {
    menu.close();
    if (!grid?.isConnected) { onSearch(); return; }
    const next = retainedWatchlistFocus(entries.map(e => e.symbol), menuSymbol, selected);
    if (next) void focusCell(next, returnColumn);
  }
  async function execute(action:WatchlistAction) {
    if (busy || actionBusy || !menuEntry || actions.find(a => a.id === action)?.reason) return;
    // Capture identity, never a row index that a quote/list refresh could retarget.
    const symbol = menuEntry.symbol;
    if (action === 'order' || action === 'lists') {
      // Return focus to the row before the next dialog opens.
      closeActions();
      await tick();
      await onAction(action, symbol);
      return;
    }
    actionBusy = true;
    try { await onAction(action, symbol); closeActions(); }
    catch (error) { actionError = error instanceof Error ? error.message : String(error); }
    finally { actionBusy = false; }
  }
  function gridKey(event:KeyboardEvent) {
    if (event.defaultPrevented || event.isComposing || event.altKey || !focused) return;
    const target = event.target as HTMLElement;
    if (target.closest('input,textarea,select,[contenteditable="true"]')) return;
    if (event.key === 'Escape' && !target.closest('dialog,[role="dialog"],[role="alertdialog"]')) {
      onSearchEscape(event);
      return;
    }
    if (event.key === '/' && !event.ctrlKey && !event.metaKey) { event.preventDefault(); onSearch(); return; }
    if ((event.key === 'F10' && event.shiftKey) || event.key === 'ContextMenu' || event.key === 'F2') {
      event.preventDefault(); if (!event.repeat) void openActions(focused); return;
    }
    // The native Actions button handles Enter itself. Other cells select the stock; the workspace may reveal its chart.
    if ((event.key === 'Enter' || event.key === ' ') && column !== 2 && !event.ctrlKey && !event.metaKey) {
      event.preventDefault(); if (!event.repeat) onSelect(focused); return;
    }
    const row = entries.findIndex(e => e.symbol === focused);
    const rowHeight = grid.querySelector<HTMLElement>('[data-symbol]')?.offsetHeight ?? 44;
    const next = watchlistGridTarget(event.key,row,column,entries.length,Math.floor(grid.clientHeight / rowHeight),event.ctrlKey || event.metaKey);
    if (next) { event.preventDefault(); void focusCell(entries[next.row].symbol,next.column); }
  }
  function menuKey(event:KeyboardEvent) {
    if (event.key === 'Enter' && event.repeat) { event.preventDefault(); return; }
    if (!['ArrowDown','ArrowUp','Home','End'].includes(event.key)) return;
    event.preventDefault();
    const buttons = Array.from(menu.querySelectorAll<HTMLButtonElement>('button:not(:disabled)'));
    const index = buttons.indexOf(document.activeElement as HTMLButtonElement);
    const next = event.key === 'Home' ? 0 : event.key === 'End' ? buttons.length - 1 : (index + (event.key === 'ArrowDown' ? 1 : -1) + buttons.length) % buttons.length;
    buttons[next]?.focus();
  }
  let gaps = $derived(new Map((archive?.symbolsShortOfWeekly ?? []).map(g => [g.symbol,g])));
  $effect.pre(() => {
    // Reads only what the old `$:` named; the call is untracked so its own bookkeeping cannot re-trigger it.
    const e = entries, s = selected;
    untrack(() => reconcileFocus(e, s));
  });
  let menuEntry = $derived(entries.find(e => e.symbol === menuSymbol));
  let detail = $derived(entries.find(e => e.symbol === focused));
  let menuIndex = $derived(entries.findIndex(e => e.symbol === menuSymbol));
  let actions = $derived(menuEntry ? [
    { id:'order' as const, label:'New Order…', reason:'' },
    { id:'lists' as const, label:'Add to lists…', reason:'' },
    { id:'pin' as const, label:menuEntry.pinned ? 'Unpin from top' : 'Pin to top', reason:'' },
    { id:'priceAlert' as const, label:'Set price alert', reason:'' },
    { id:'alerts' as const, label:menuEntry.alertsEnabled ? 'Mute alerts' : 'Enable alerts', reason:'' },
    ...(menuEntry.tradable ? [{ id:'automation' as const, label:menuEntry.autoTradeEnabled ? 'Set manual-only' : 'Allow automation', reason:menuEntry.manualOnlyLocked ? 'Locked by ManualOnlySymbols configuration' : '' }] : []),
    ...(!menuEntry.hasWeeklyHistory ? [{ id:'history' as const, label:'Fetch missing history', reason:gaps.get(menuEntry.symbol)?.noEarlierHistory ? 'New listing — no earlier sessions exist' : archive?.progress.isRunning ? 'Backfill already running' : '' }] : []),
    { id:'up' as const, label:'Move up', reason:!canReorder ? 'Clear filters to reorder' : menuIndex <= 0 || entries[menuIndex - 1]?.pinned !== menuEntry.pinned ? 'First symbol in this pin group' : '' },
    { id:'down' as const, label:'Move down', reason:!canReorder ? 'Clear filters to reorder' : menuIndex >= entries.length - 1 || entries[menuIndex + 1]?.pinned !== menuEntry.pinned ? 'Last symbol in this pin group' : '' },
    { id:'remove' as const, label:'Remove from watchlist…', reason:'' }
  ] : []);
</script>

<div class="table-shell" class:compact>
  <div class="grid" role="grid" tabindex="-1" aria-label="Watched symbols" aria-colcount="3" aria-rowcount={entries.length + 1} aria-describedby="watchlist-key-help" bind:this={grid} onkeydown={gridKey}>
    <div class="grid-head" role="row" aria-rowindex="1">
      <span role="columnheader">{compact ? 'Stock' : 'Symbol / status'}</span><span role="columnheader">{compact ? 'Price / %' : 'Price / change'}</span><span role="columnheader" class="sr-only">Actions</span>
    </div>
    {#each entries as entry, index (entry.symbol)}
      <div class="grid-row" role="row" tabindex="-1" data-symbol={entry.symbol} aria-rowindex={index + 2} aria-selected={selected === entry.symbol}
        class:selected={selected === entry.symbol} class:drop-target={dragOverSymbol === entry.symbol}
        class:auto-trading={entry.tradable && entry.autoTradeEnabled}
        draggable={canReorder && !busy} ondragstart={e => onDragStart(e,entry)} ondragover={e => onDragOver(e,entry)} ondrop={e => onDrop(e,entry)} ondragend={onDragEnd}>
        <div role="gridcell" class="identity" data-col="0" tabindex={focused === entry.symbol && column === 0 ? 0 : -1}
          aria-describedby={rowStatus ? 'watchlist-status-' + entry.symbol : undefined}
          onfocus={() => {focused = entry.symbol; column = 0;}} onkeydown={gridKey}
          onclick={event => {if (!(event.target as HTMLElement).closest('button,a,input,select,textarea')) onSelect(entry.symbol);}}
          oncontextmenu={(event) => { event.preventDefault(); void openActions(entry.symbol,0); }}
          aria-label={`${entry.symbol}, ${entry.companyName ?? 'company name unavailable'}, ${!entry.tradable ? 'monitor only' : entry.manualOnly ? 'manual only' : 'automation allowed'}${entry.manualOnlyLocked ? ', configuration locked' : ''}, ${entry.openAlerts} alerts${!entry.alertsEnabled ? ', alerts muted' : ''}`}>
          <span class="symbol" title={`${entry.symbol} · ${entry.companyName ?? 'Name unavailable'} · ${!entry.tradable ? 'Monitor only' : entry.manualOnly ? 'Manual only' : 'Automation allowed'}`}>{#if entry.pinned}<Pin size={10}/>{/if}<span class="ticker">{entry.symbol}</span>{#if entry.manualOnlyLocked}<Lock size={10}/>{/if}{#if compact && rowMarker}{@const Marker = rowMarker}<span class="marker"><Marker symbol={entry.symbol}/></span>{/if}</span>
          <span class="company" title={entry.companyName ?? ''}>{entry.companyName ?? 'Name unavailable'}</span>
          <span class="tags"><span>{!entry.tradable ? 'Monitor' : entry.manualOnly ? 'Manual' : 'Auto'}</span>
            {#if entry.openAlerts > 0}<span class="alert-count"><Bell size={10}/>{entry.openAlerts}</span>{/if}
            {#if !entry.alertsEnabled}<BellOff size={10} aria-label="Alerts muted"/>{/if}
            {#if !entry.hasWeeklyHistory}<span class="history">{gaps.get(entry.symbol)?.noEarlierHistory ? 'New listing' : 'No weekly'}</span>{/if}
          </span>
          {#if rowStatus}{@const SvelteComponent = rowStatus}<span class="extension" id={'watchlist-status-' + entry.symbol}><SvelteComponent symbol={entry.symbol}/></span>{/if}
        </div>
        <div role="gridcell" class="quote" data-col="1" tabindex={focused === entry.symbol && column === 1 ? 0 : -1}
          onfocus={() => {focused = entry.symbol; column = 1;}} onkeydown={gridKey}
          onclick={() => onSelect(entry.symbol)}>
          <LivePriceInline symbol={entry.symbol} fallbackPrice={entry.lastPrice}
            fallbackChange={entry.dayChangePercent} showUnavailable/>
        </div>
        <button type="button" role="gridcell" class="actions-toggle" data-col="2" aria-label={`Actions for ${entry.symbol}`} aria-haspopup="dialog"
          tabindex={focused === entry.symbol && column === 2 ? 0 : -1} onfocus={() => {focused = entry.symbol; column = 2;}}
          onclick={() => openActions(entry.symbol,2)}><MoreHorizontal size={16}/></button>
      </div>
    {/each}
  </div>
  <div class="table-footer">
    <span>{entries.length} shown · {detail?.symbol ?? 'No focused row'}</span>
    <span id="watchlist-key-help">↑ ↓ navigate · Enter select · F2 / Shift F10 actions · / search</span>
  </div>
</div>

<dialog bind:this={menu} class="row-menu" aria-label={`Watchlist actions for ${menuSymbol ?? 'symbol'}`} onkeydown={menuKey}
  oncancel={(event) => { event.preventDefault(); closeActions(); }}>
  <header><div><strong>{menuSymbol}</strong><small>{menuEntry?.companyName ?? 'Symbol is no longer in this view'}</small></div>
    <button type="button" class="close" aria-label="Close watchlist actions" onclick={closeActions}><X size={16}/></button></header>
  {#if menuEntry}
    <p>{!menuEntry.tradable ? 'Monitor-only — not permitted by the execution universe.' : menuEntry.manualOnly ? 'Manual-only — your own orders still work; strategy entries and exits are disabled.' : 'Automation allowed, subject to all existing policy and risk controls.'}</p>
    {#if !menuEntry.hasWeeklyHistory}<p>{menuEntry.archivedBars} daily bars archived{archive ? ` / ${archive.dailyBarsForWeekly} needed for weekly levels` : ''}. {gaps.get(menuEntry.symbol)?.noEarlierHistory ? 'Earlier history does not exist for this new listing.' : `${gaps.get(menuEntry.symbol)?.missingSessions ?? 'Unknown'} sessions not yet requested.`}</p>{/if}
  {/if}
  {#if actionError}<p role="alert">{actionError}</p>{/if}
  {#each actions as action (action.id)}
    <button type="button" class="action" class:danger={action.id === 'remove'} disabled={busy || actionBusy || !!action.reason} onclick={() => execute(action.id)}>
      <span>{action.label}</span>{#if action.reason}<small>{action.reason}</small>{/if}
    </button>
  {/each}
  <small>↑ ↓ navigate · Enter choose · Esc return. Orders open the existing review form.</small>
</dialog>

<style>
  .table-shell { display:flex; flex-direction:column; flex:1 1 0; min-height:100px; min-width:0; }
  .grid { overflow:auto; flex:1 1 0; min-height:0; overscroll-behavior:contain; }
  .grid-head,.grid-row { display:grid; grid-template-columns:minmax(95px,1fr) minmax(68px,.75fr) 26px; align-items:stretch; }
  .grid-head { position:sticky; top:0; z-index:1; background:var(--surface-2); color:var(--text-3); padding:.4rem .15rem; font-size:.6rem; border-bottom:1px solid var(--border-md); }
  .grid-row { border-bottom:1px solid var(--border); color:var(--text); }
  .grid-row.auto-trading {
    background-image:linear-gradient(90deg,
      color-mix(in srgb, var(--success) 3%, transparent),
      color-mix(in srgb, var(--success) 14%, transparent) 50%,
      color-mix(in srgb, var(--success) 3%, transparent));
    background-size:180% 100%;
    box-shadow:inset 2px 0 color-mix(in srgb, var(--success) 65%, transparent);
    animation:watchlist-auto-row-pulse 3.2s ease-in-out infinite;
  }
  .grid-row:hover { background:var(--surface-2); }
  .grid-row.selected { background:var(--primary-dim); box-shadow:inset 2px 0 var(--primary); }
  .grid-row.drop-target { border-top:2px solid var(--primary); }
  [role='gridcell'] { min-width:0; padding:.35rem .3rem; outline-offset:-2px; }
  [role='gridcell']:focus-visible { outline:2px solid var(--primary); background:var(--surface-2); }
  .identity { display:flex; flex-direction:column; gap:.1rem; cursor:pointer; }
  .symbol { font-family:ui-monospace,monospace; font-size:.73rem; font-weight:700; display:flex; align-items:center; gap:.2rem; }
  .company { overflow:hidden; text-overflow:ellipsis; white-space:nowrap; font-size:.6rem; color:var(--text-2); }
  .tags { display:flex; align-items:center; flex-wrap:wrap; gap:.35rem; font-size:.56rem; color:var(--text-2); }
  .alert-count { display:inline-flex; align-items:center; gap:.1rem; color:var(--danger); }
  .history { color:var(--warning); }
  .extension { display:contents; }
  .extension :global(span) { white-space:normal; max-width:100%; }
  .quote { display:flex; align-items:center; justify-content:flex-end; flex-wrap:wrap; cursor:pointer; }
  .quote :global(.live-quote) { flex-wrap:wrap; justify-content:flex-end; }
  .table-shell:not(.compact) .quote :global(.live-quote > small) { flex-basis:100%; text-align:right; }
  .actions-toggle { align-self:center; height:30px; border:0; background:transparent; color:var(--text-2); cursor:pointer; }
  .actions-toggle:hover { color:var(--primary); }
  .table-footer { display:flex; flex-direction:column; gap:.15rem; flex:none; padding:.35rem .1rem 0; color:var(--text-3); font-size:.57rem; }
  .compact .grid-row { grid-template-columns:minmax(0,1fr) 20px; grid-template-areas:'stock actions' 'quote quote'; }
  .compact .grid-head { position:absolute; width:1px; height:1px; padding:0; border:0; overflow:hidden; clip-path:inset(50%); }
  .compact [role='gridcell'] { padding:.15rem .25rem; }
  .compact .identity { grid-area:stock; justify-content:center; padding-bottom:0; }
  .compact .quote { grid-area:quote; justify-content:flex-start; padding-top:0; }
  .compact .company,.compact .tags,.compact .extension,.compact .table-footer { display:none; }
  .compact .symbol { min-width:0; white-space:nowrap; font-size:.7rem; }
  .compact .ticker { min-width:0; overflow:hidden; text-overflow:ellipsis; }
  .compact .symbol :global(svg), .marker { flex:none; }
  .marker { display:inline-flex; align-items:center; }
  .marker:empty { display:none; }
  .compact .quote :global(.live-quote) { width:100%; gap:.2rem; justify-content:flex-start; }
  .compact .quote :global(small) { margin-left:auto; }
  .compact .quote :global(.change) { padding:.08rem .12rem; }
  .compact .actions-toggle { grid-area:actions; height:20px; padding:0; }
  .row-menu { width:min(340px,calc(100vw - 2rem)); max-height:80dvh; overflow:auto; padding:.85rem; color:var(--text); background:var(--surface); border:1px solid var(--border-high); border-radius:8px; }
  .row-menu::backdrop { background:#0007; }
  .row-menu header { display:flex; justify-content:space-between; gap:.5rem; margin-bottom:.5rem; }
  .row-menu header div { display:flex; flex-direction:column; gap:.2rem; }
  .row-menu p,.row-menu small { color:var(--text-2); font-size:.68rem; line-height:1.5; }
  .row-menu button { font:inherit; cursor:pointer; border:1px solid var(--border); color:var(--text); background:var(--surface-2); border-radius:4px; }
  .row-menu button:focus-visible { outline:2px solid var(--primary); outline-offset:1px; }
  .row-menu button:hover { border-color:var(--primary); }
  .row-menu .action { display:flex; flex-direction:column; width:100%; text-align:left; padding:.45rem .55rem; margin-bottom:.35rem; font-size:.75rem; }
  .row-menu .action.danger { color:var(--danger); }
  .row-menu button:disabled { cursor:default; color:var(--text-3); }
  .close { align-self:flex-start; padding:.3rem; }
  .sr-only { position:absolute; width:1px; height:1px; overflow:hidden; clip-path:inset(50%); }
  @keyframes watchlist-auto-row-pulse {
    0%,100% { background-position:100% 0; }
    50% { background-position:0 0; }
  }
  @media (prefers-reduced-motion: reduce) {
    .grid-row.auto-trading { animation:none; background-position:50% 0; }
  }
  @media (max-width:900px) {
    .table-shell { flex:none; height:clamp(220px,52vh,420px); min-height:0; }
  }
</style>
