/**
 * The one extension seam the trading dashboard offers a plugin that manages symbols.
 *
 * WHY THIS EXISTS. An edition built on top of this dashboard — or any future plugin — needs to say
 * something per symbol: a status beside a watchlist row, a status beside a holding, and a fuller view
 * of what it intends for the selected symbol. The alternatives are all worse. Copying the panels
 * forks them. Adding edition-specific fields to `api.ts` teaches the community build about a product
 * it does not ship. Re-mapping routes is already forbidden on the server for the same reason.
 *
 * WHAT IT IS NOT. It carries no vocabulary from any edition: no strategies, no campaigns, no plans.
 * The dashboard renders whatever component it is handed, passes it a symbol, and knows nothing else.
 * A community build passes nothing and is byte-for-byte unchanged on screen.
 *
 * THE CONTRACT. Every component here receives a `symbol` prop. `plan` additionally receives
 * `companyName` and, in the docked workspace, `allowCollapse={false}`: the tab already owns visibility,
 * so components with a disclosure should keep their content open. The stacked layout leaves this
 * optional prop at the component's default. Components must render nothing when they have nothing
 * to say, because they sit inside layouts this repo owns and an empty box is a visual defect.
 */

/**
 * SIBLING CONTRACTS — for a host component that lives beside the chart and the order dialogs. Plain
 * TypeScript stores, not component slots, and a community build never calls any of them, so nothing
 * here changes what that build shows or does.
 *
 *  - `chartAnnotations.ts` — `setChartAnnotations(owner, symbol, { levels?, zones?, markers? } | null)`.
 *    Draws horizontal levels, translucent price zones and arrow/circle markers on the chart showing
 *    `symbol`. A marker is `above`/`below` its bar by default, or `atPrice` with a `price` to sit AT
 *    that price (a down arrow's tip touches it from above, an up arrow's from below); without a
 *    usable `price` it falls back to `above`. An `atPrice` marker draws no text on the chart: its label
 *    moves to the hover card (its `detail`, when it has one, wins). A zone label is drawn at the zone's right edge by default, or its left with `labelAlign: 'left'`,
 *    clear of the axis titles. Levels whose axis chips would collide share one chip
 *    whose text carries each name with its own price ("Target 685.33 · Safe 681.70"). The chart is
 *    redrawn instantly with no refetch. Always drawn (the Levels toggle does not hide
 *    it), outside autoscale, and coloured only by the same semantic `kind` tokens server overlays use.
 *    An owner's set is bound to the symbol it was written for: a symbol change does NOT clear it, it
 *    is only not drawn on another symbol's chart, so owners must clear (`null`) what they stop caring
 *    about. `annotationOffscreen` publishes, per owner, how many
 *    levels/zones sit above/below the visible price range, for a "2 below view" chip.
 *  - `orderRequests.ts` — `requestArmOrder(prefill)`, `requestNewOrder(prefill)` and
 *    `requestPriceAlert(symbol, target, direction)`.
 *    Ask the dashboard to OPEN its existing conditional-order dialog, New Order dialog or price-alert
 *    dialog, pre-filled (including an optional `quantity` of whole shares as the starting size). The
 *    dialog shows every field for the user to confirm and sends only on its own button; there is no request that submits. An unconsumed request expires after 15 seconds.
 *    `requestNewOrder` carries only what the order composer already models (`NewOrderPrefill`,
 *    `newOrderPrefill.ts`): `symbol`, `action`, optional `quantity`, and a `kind` — `limit` (an
 *    immediate limit at `price`), `priceTrigger` (wait until the price is at or `below`/`above`
 *    `triggerPrice`, then a limit at `price`) or `trailing` (a `triggerPercent` trail, optional
 *    `priceBound`) — plus optional `keepWorking` and `expiresInDays`. A bad number is dropped, not guessed.
 *  - the `order-detail` slot on the order dialog and docked ticket carries ten props: `symbol`,
 *    `action`, `orderType`, `quantity`, `price`, `value`, `conditional`, `triggerLevel`, `trailing`
 *    and `triggerPercent`. Every forwarder (OrderComposer, NewOrderDialog, TradingSurface, and
 *    TradingDashboard) passes all ten; add a prop to all of them or to none.
 *  - `orderTypeExtensions.ts` — `registerOrderTypeExtension({ id, label, triggerKind, editor, armedRowDetail })`.
 *    Adds an order-type tile to the composer whose editor takes over the composer's body (one dialog at a
 *    time; Back returns with the composer's values intact), and an Edit button plus an optional status
 *    line on each armed order of that `triggerKind`. The editor arms through `/trading/armed-orders`, so
 *    every server check applies. See that file for the editor's props and events.
 */

import type { Readable } from 'svelte/store';

/**
 * A Svelte component constructor.
 *
 * Deliberately loose. Pinning this to one Svelte component-type API would couple the extension
 * contract to a major version of Svelte, and the whole point of the seam is that the two editions can
 * be built and released independently.
 */
export type SymbolExtensionComponent = any;

/** One group an edition offers in the watchlist's Filter menu (`watchlistFilters`). */
export type WatchlistFilterGroup = { heading: string; name: string; symbols: ReadonlySet<string> };

export type SymbolExtension = {
  /** Compact per-symbol links beside the instrument name in every chart layout. */
  instrumentLinks?: SymbolExtensionComponent | null;

  /** Rendered inside each watchlist row, next to the existing tags. */
  rowStatus?: SymbolExtensionComponent | null;

  /**
   * An ICON-SIZED marker for a watchlist row too narrow for `rowStatus` (the compact rail, which hides
   * `rowStatus`). Rendered beside the symbol, only in that view. One small icon at most — a word or a
   * chip does not fit there — and nothing at all when there is nothing to say.
   */
  rowMarker?: SymbolExtensionComponent | null;

  /**
   * Extra groups for the watchlist's Filter menu, beside its sectors and the user's own lists: a
   * store of `{ heading, name, symbols }`. Each heading becomes a section; a group's count and the
   * filtered rows are its symbols that are on the watchlist. Emit `[]` to offer nothing. Not a
   * component: the menu owns how a group is shown and chosen, so every group reads alike.
   */
  watchlistFilters?: Readable<readonly WatchlistFilterGroup[]> | null;

  /** Rendered inside each portfolio holding row, under the instrument name. */
  holdingStatus?: SymbolExtensionComponent | null;

  /** Rendered in a docked tab on desktop or beneath the chart in the stacked workspace. */
  plan?: SymbolExtensionComponent | null;

  /**
   * Rendered inside the chart card, directly beneath the plot and above its own metrics row — every
   * layout, docked or stacked, because it belongs to the chart rather than to a workspace region.
   *
   * For a per-symbol reading that belongs WITH THE PRICE: a market-data detail the community build
   * has no source for. It is the smallest slot in this contract on purpose — the chart card is dense
   * already, and anything needing room of its own belongs in `plan`.
   */
  quoteDetail?: SymbolExtensionComponent | null;

  /**
   * REPLACES the Cancel control in each row of the portfolio's working-orders table. Unlike every
   * other slot here it is not additive: one order gets one cancel, and two buttons that route
   * differently would be worse than either. Absent, the community `WorkingOrderCancel` renders.
   *
   * Receives `symbol`, `orderNo`, `side`, `orderType`, `status`, `remainingQuantity`, `price`,
   * `currency` and `showValues` (hide quantities and prices while false), and dispatches `changed`
   * when the book may have moved, so the panel can re-read it.
   */
  orderAction?: SymbolExtensionComponent | null;
};
