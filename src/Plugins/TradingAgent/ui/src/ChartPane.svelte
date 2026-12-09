<script lang="ts">
  import { onMount, onDestroy, tick, createEventDispatcher, untrack } from 'svelte';
  import {
    createChart,
    CandlestickSeries,
    HistogramSeries,
    LineSeries,
    createSeriesMarkers,
    type IChartApi,
    type ISeriesApi,
    type ISeriesMarkersPluginApi,
    type IPriceLine,
    type MouseEventParams,
    type SeriesMarker,
    type Time,
    type UTCTimestamp
  } from 'lightweight-charts';
  import {
    detailCardPosition, markerDetailsByTime, markerPlacement, markerShape, type MarkerDetailLine
  } from './chartOverlayMarkers';
  import { rsiTipPosition, rsiZone, type RsiZone } from './chartRsiTip';
  import { averageKind, averagesView } from './chartAverages';
  import {
    closeNotes, dropInAtr, freshness, gapToAverage, planContext, planDrifted, priceChanges, signedPercent,
    candleVolumeTile, trendRelation, trendWords, volumeHelp, volumeTile
  } from './chartReadout';
  import {
    trading, CHART_INTERVALS,
    type ArmOrderDialogContext, type CandleArchiveStatus, type ChartData, type ChartInterval,
    type StockAssessment
  } from './api';
  import {
    LineChart, AlertTriangle, Eye, RefreshCw, Brain, Maximize2, Minimize2,
    Activity, Bell, Crosshair, BarChart3, TrendingDown, CalendarClock, Download, ExternalLink
  } from 'lucide-svelte';
  import AssessmentCard from './AssessmentCard.svelte';
  import { chartTimeFormatters } from './chartTime';
  import { livePriceLabel, useLivePrices, type LivePrice } from './livePrices';
  import type { SymbolExtensionComponent } from './symbolExtensions';
  import {
    annotationsForSymbol, chartAnnotationOwners, countOffscreen, planLevelLabels,
    reportAnnotationOffscreen
  } from './chartAnnotations';
  import { ZonePrimitive } from './chartZonePrimitive';
  import { AnnotationLayer, type LayerMarker, type LayerSeries } from './chartAnnotationLayer';


  /** Raised when the user clicks a level to arm an order at it; the dashboard opens the dialog. */
  const dispatch = createEventDispatcher<{ arm: ArmOrderDialogContext; priceAlert: { symbol: string; target?: number; direction?: 'above' | 'below' } }>();

  
  

  

  

  

  

  const livePrices = useLivePrices();

  /**
   * How much level detail to draw. Six labelled price lines plus the axis chips is more than a small
   * pane can carry legibly, so this trades completeness for readability:
   *   all → the nearest three each side   key → weekly-confirmed only   off → clean price action
   * The full list is always in the legend below the chart, so nothing is actually hidden from view.
   */
  // Clean price action is the default: every horizontal line, an edition's own levels included, is
  // one click away and the levels are always listed below, but none covers the candles on first render.
  let levelMode: 'all' | 'key' | 'off' = $state<'all' | 'key' | 'off'>('off');

  interface Props {
    symbol?: string | null;
    companyName?: string | null;
    /** Full-width mode: the chart takes the row and the watchlist stacks beneath it. Bound by the parent. */
    expanded?: boolean;
    /** Dockview owns panel sizing on desktop, so the legacy full-width toggle is hidden there. */
    allowExpand?: boolean;
    /**
   * Incremented by the dashboard on its own timer. The parent owns the clock so there is ONE interval
   * for the page rather than one per component, and so the market-open flag driving it stays fresh.
   */
    refreshTick?: number;
    /** Archive progress from the dashboard's existing poll — no second status request from this pane. */
    archive?: CandleArchiveStatus | null;
    /** Advances whenever that poll returns, allowing a chart to grow while a backfill is running. */
    historyRefreshTick?: number;
    /** Whether the market is currently open — a closed market has nothing new to fetch. */
    marketOpen?: boolean;
    /**
   * An optional per-symbol detail from whoever is hosting this dashboard, rendered under the plot.
   * See `symbolExtensions.ts` for the contract; null in a community build, which then renders
   * nothing at all here.
   */
    quoteDetail?: SymbolExtensionComponent | null;
    instrumentLinks?: SymbolExtensionComponent | null;
  }

  let {
    symbol = null,
    companyName = null,
    expanded = $bindable(false),
    allowExpand = true,
    refreshTick = 0,
    archive = null,
    historyRefreshTick = 0,
    marketOpen = false,
    quoteDetail = null,
    instrumentLinks = null
  }: Props = $props();
  // After the props: a legacy `export let` was hoisted, `$props()` is not.
  let livePriceStore = $derived(livePrices.quote(symbol));

  /** RSI in its own pane costs ~90px of candles; worth reclaiming when the pane is small. */
  let showRsi = $state(true);
  let showVolume = $state(true);

  const LEVEL_MODES = ['all', 'key', 'off'] as const;

  /** On-demand verdict for the charted symbol. Cleared when the symbol or interval changes. */
  let assessment: StockAssessment | null = $state<StockAssessment | null>(null);
  let assessing = $state(false);
  let assessmentError: string | null = $state<string | null>(null);
  let assessmentGeneration = 0;

  /**
   * Asks the parent to open the arming dialog, pre-filled from the clicked level.
   *
   * The default is the conventional level trade: buy a pullback at support, sell a rally at resistance.
   * These are entries, not protective-stop shortcuts; stop protection belongs to the plan action below.
   * Both direction and trigger remain editable in the dialog.
   */
  function armAtLevel(level: ChartData['levels']['supports'][number], side: 'support' | 'resistance') {
    if (!symbol || !data) return;
    const isSupport = side === 'support';
    const last = displayedPrice ?? data.snapshot.close;
    dispatch('arm', {
      symbol,
      triggerKind: isSupport ? 'PriceBelow' : 'PriceAbove',
      triggerPrice: level.price,
      action: isSupport ? 'BUY' : 'SELL',
      orderType: 'LIMIT',
      price: level.price,
      currentPrice: last,
      context:
        `${symbol} last ${last} · ${side} ${level.price} `
        + `(${level.touches} touch${level.touches === 1 ? '' : 'es'}`
        + `${level.weeklyConfirmed ? ', weekly-confirmed' : ', no weekly confirmation'}) `
        + `· ${isSupport ? 'a BUY fires if price falls to support' : 'a SELL fires if price rises to resistance'}.`
    });
  }

  /**
   * Arms a trailing SELL on a fall of `percent` from the current price.
   *
   * This is the one-click path for "get me out if it starts dropping", which needs no level reading at
   * all: the reference is the price on screen, the trigger trails it upward, and the order goes in at
   * market so a large fall still fills. Everything remains editable in the dialog — what these buttons
   * remove is the need to know which number goes in which box, not the chance to change it.
   */
  function armPercentDrop(percent: number) {
    if (!symbol || !data) return;
    const last = displayedPrice ?? data.snapshot.close;

    dispatch('arm', {
      symbol,
      triggerKind: 'PercentDrop',
      triggerPercent: percent,
      referencePrice: last,
      currentPrice: last,
      trailing: true,
      action: 'SELL',
      // Market, deliberately. A limit does NOT trail with the trigger, so on a trailing stop it is
      // the one combination that can trigger correctly and then fail to fill.
      orderType: 'MARKET',
      context:
        `${symbol} last ${last} · sells if it falls ${percent}% from its highest point after arming `
        + `(right now that is ${(Math.round(last * (1 - percent / 100) * 100) / 100)}). `
        + 'The trigger follows the price up and never back down.'
    });
  }

  /**
   * Arms the deterministic plan as one order: the BUY at its entry, with its stop attached.
   *
   * The plan is buy-side by construction (it is anchored on the nearest support, with the stop an ATR
   * multiple below it and the target at resistance), so the side is not a guess. The trigger is always
   * "price falls to", because an entry resting AT a support is reached from above — and when price has
   * already passed the level the plan sets entry to the last close, where a falls-to trigger fires on
   * the next evaluation rather than waiting for a dip that already happened.
   *
   * What this saves is not typing. Entry and stop are one decision — the level that would prove the
   * idea wrong is what makes the entry worth taking — and arming them from two separate clicks is how
   * an entry ends up in the market with the stop still in someone's head.
   */
  function armPlan() {
    if (!symbol || !data?.plan.entry) return;
    const plan = data.plan;
    const last = displayedPrice ?? data.snapshot.close;

    dispatch('arm', {
      symbol,
      triggerKind: 'PriceBelow',
      triggerPrice: plan.entry,
      action: 'BUY',
      orderType: 'LIMIT',
      price: plan.entry,
      // Only when the plan actually produced one. Forcing the checkbox on with no level would put the
      // dialog's generic 2%-under guess where a computed stop appears to be.
      attachStop: plan.stop != null,
      stopTrigger: plan.stop,
      attachTakeProfit: plan.target != null,
      takeProfitPrice: plan.target,
      currentPrice: last,
      context:
        `${symbol} last ${last} · plan entry ${plan.entry}, stop ${plan.stop ?? '—'}, `
        + `target ${plan.target ?? '—'}`
        + (plan.rewardRisk ? ` (R:R ${plan.rewardRisk})` : '')
        + `. ${plan.entryWeeklyConfirmed ? 'The entry level is weekly-confirmed.' : 'The entry level has no weekly confirmation.'}`
        + ' The plan is level arithmetic, not a recommendation — check the read below it before sizing.'
    });
  }

  async function assess() {
    if (!symbol || assessing) return;
    const requestedSymbol = symbol;
    const requestedInterval = interval;
    const generation = ++assessmentGeneration;
    assessing = true;
    assessmentError = null;
    try {
      const result = await trading.assess.symbol(requestedSymbol, requestedInterval);
      if (generation === assessmentGeneration
          && symbol === requestedSymbol && interval === requestedInterval) {
        assessment = result.assessment;
      }
    } catch (e) {
      if (generation === assessmentGeneration)
        assessmentError = e instanceof Error ? e.message : String(e);
    } finally {
      if (generation === assessmentGeneration) assessing = false;
    }
  }

  let interval: ChartInterval = $state('1D');
  let data: ChartData | null = $state<ChartData | null>(null);
  let loading = $state(false);
  let chartError: string | null = $state<string | null>(null);
  let loadGeneration = 0;


  /** Starts the targeted backfill from here, so a chart sitting on a stalled history is not a dead end. */
  let fetchingHistory = $state(false);
  let fetchNotice: string | null = $state<string | null>(null);
  async function fetchHistory() {
    if (!symbol || fetchingHistory) return;
    fetchingHistory = true;
    fetchNotice = null;
    try {
      const result = await trading.startBackfill(undefined, [symbol]);
      fetchNotice = result.started
        ? 'Fetching the sessions this symbol was never requested for. The chart grows as they arrive.'
        : 'A backfill pass is already running; this symbol is fetched once it finishes.';
    } catch (e) {
      fetchNotice = e instanceof Error ? e.message : String(e);
    } finally {
      fetchingHistory = false;
    }
  }

  let container: HTMLDivElement | null = $state<HTMLDivElement | null>(null);
  let chart: IChartApi | null = $state<IChartApi | null>(null);
  let candleSeries: ISeriesApi<'Candlestick'> | null = null;
  let volumeSeries: ISeriesApi<'Histogram'> | null = null;
  let sma20Series: ISeriesApi<'Line'> | null = null;
  let sma50Series: ISeriesApi<'Line'> | null = null;
  let rsiSeries: ISeriesApi<'Line'> | null = null;
  let priceLines: IPriceLine[] = [];
  // Overlay artefacts are owned separately from the core ones so a render can replace them without
  // disturbing the support/resistance lines.
  let overlaySeries: ISeriesApi<'Line'>[] = [];
  let overlayPriceLines: IPriceLine[] = [];
  let overlayMarkers: ISeriesMarkersPluginApi<Time> | null = null;
  // The event strip: an invisible series pinned to the foot of the price pane, carrying the markers
  // an edition places at 'bottom' (an ex-dividend date, a results day). Created only when there are
  // some, so a chart without events keeps its layout exactly.
  let eventStrip: ISeriesApi<'Line'> | null = null;
  // Overlay markers that carry a line of detail (an ex-dividend's amount, a result's period), by bar
  // time, and the card showing them while the pointer is on such a bar. Markers on a canvas cannot
  // be hovered themselves, so the card follows the crosshair's BAR rather than the marker's pixels.
  let markerDetails = new Map<number, MarkerDetailLine[]>();
  let detailCard: { left: number; top: number; lines: MarkerDetailLine[] } | null = $state<{ left: number; top: number; lines: MarkerDetailLine[] } | null>(null);
  // The RSI pane's value readout. The crosshair's axis label reports where the POINTER is, not the
  // line's value at that bar, so without this the pane had no number to read on hover. Follows the
  // hovered bar, and the latest value otherwise; null while the pane is hidden or has no RSI yet.
  let rsiReadout: { top: number; value: number | null } | null = $state<{ top: number; value: number | null } | null>(null);
  let rsiLatest: number | null = null;
  // While the pointer is in the RSI pane the value moves beside the line at the hovered bar (the
  // library's crosshair marker is the dot on the line), and the corner readout steps aside for it.
  let rsiTip: { left: number; top: number; value: number; zone: RsiZone } | null = $state<{ left: number; top: number; value: number; zone: RsiZone } | null>(null);
  // Client-side annotations (see chartAnnotations.ts): a third artefact group, owned apart from server
  // overlays and level lines so each can be replaced without disturbing the others.
  // The layer owns every handle (price lines, the zone primitive, the markers plugin). It is idempotent
  // on redraw; only a real chart teardown calls annotationLayer.forget() (see chartAnnotationLayer.ts).
  const annotationLayer = new AnnotationLayer({
    attachZones: () => {
      const zones = new ZonePrimitive();
      candleSeries!.attachPrimitive(zones);
      return zones;
    },
    // autoScale off: the annotation markers must not widen the price range the server markers' own
    // autoscale margins already shaped.
    createMarkers: (_series, markers) => {
      const asSeries = (list: LayerMarker[]) => list as unknown as SeriesMarker<Time>[];
      const plugin = createSeriesMarkers(candleSeries!, asSeries(markers), { autoScale: false });
      return { setMarkers: list => plugin.setMarkers(asSeries(list)) };
    },
    colorOf: kind => overlayColor(kind)
  });
  let annotationFrame = 0;
  // Owners we have published an off-screen count for, so one that disappears is retracted.
  let reportedOwners = new Set<string>();
  let resizeObserver: ResizeObserver | null = null;
  // A docked tab can receive data before it has any width. Apply its range only after layout;
  // otherwise the chart clamps bar spacing to half a pixel and keeps that spacing when revealed.
  let pendingVisibleRange: { from: number; to: number } | null = null;

  // Set from the response before the chart is built, so the RSI bands drawn are the ones the backend
  // actually classified against. The defaults match TradingScanOptions.
  let rsiOversold = 35;
  let rsiOverbought = 70;

  const isIntraday = (value: ChartInterval | string) => value.endsWith('m');

  // Read the host theme's tokens rather than hardcoding colors, so the chart follows the app in both
  // light and dark. Falls back to the dark palette if a token is missing.
  function token(name: string, fallback: string): string {
    if (typeof getComputedStyle === 'undefined') return fallback;
    const value = getComputedStyle(document.documentElement).getPropertyValue(name).trim();
    return value || fallback;
  }

  function buildChart(el: HTMLDivElement) {
    const text = token('--text-3', '#5f6377');
    const grid = token('--border', 'rgba(255,255,255,0.06)');
    const timeFormatters = chartTimeFormatters(isIntraday(interval));

    chart = createChart(el, {
      layout: {
        background: { color: 'transparent' },
        textColor: text,
        fontSize: 11,
        attributionLogo: false,
        panes: { separatorColor: grid }
      },
      grid: { vertLines: { color: grid }, horzLines: { color: grid } },
      rightPriceScale: { borderColor: grid },
      localization: { timeFormatter: timeFormatters.timeFormatter },
      // Keep room to the right of the latest candle for projected overlay points.
      timeScale: {
        borderColor: grid, timeVisible: isIntraday(interval), secondsVisible: false, rightOffset: 6,
        lockVisibleTimeRangeOnResize: true,
        tickMarkFormatter: timeFormatters.tickMarkFormatter
      },
      crosshair: { mode: 0 },
      autoSize: false,
      height: el.clientHeight,
      width: el.clientWidth
    });
    // Released with the chart: remove() drops every subscription, so no teardown site needs it.
    chart.subscribeCrosshairMove(param => {
      showMarkerDetail(param);
      showRsiReadout(param);
    });
    chart.timeScale().subscribeVisibleLogicalRangeChange(scheduleAnnotationRefresh);

    candleSeries = chart.addSeries(CandlestickSeries, {
      upColor: token('--success', '#34d399'),
      downColor: token('--danger', '#f87171'),
      borderUpColor: token('--success', '#34d399'),
      borderDownColor: token('--danger', '#f87171'),
      wickUpColor: token('--success', '#34d399'),
      wickDownColor: token('--danger', '#f87171')
    });

    // Volume shares the price pane as an overlay pinned to the bottom 20% — a separate pane would
    // steal height from the candles, which are what the decision is actually made on.
    volumeSeries = chart.addSeries(HistogramSeries, {
      priceScaleId: 'volume',
      priceFormat: { type: 'volume' },
      color: token('--text-3', '#5f6377'),
      visible: showVolume
    });
    chart.priceScale('volume').applyOptions({ scaleMargins: { top: 0.8, bottom: 0 } });

    sma20Series = chart.addSeries(LineSeries, {
      color: token('--primary', '#818cf8'), lineWidth: 1,
      priceLineVisible: false, lastValueVisible: false, crosshairMarkerVisible: false
    });
    sma50Series = chart.addSeries(LineSeries, {
      color: token('--accent', '#a78bfa'), lineWidth: 1, lineStyle: 2,
      priceLineVisible: false, lastValueVisible: false, crosshairMarkerVisible: false
    });

    // RSI gets its own pane: plotted on the price scale it would be an invisible flat line. Omitted
    // entirely when hidden, so the candles get the height back rather than a collapsed empty pane.
    if (showRsi) {
      rsiSeries = chart.addSeries(LineSeries, {
        color: token('--info', '#60a5fa'), lineWidth: 1, priceLineVisible: false
      }, 1);
      chart.panes()[1]?.setHeight(expanded ? 120 : 90);

      // The oversold/overbought bands the analyzer actually classifies against (defaults 35/70), so a
      // reader can see why a snapshot called RSI extreme rather than guessing at the usual 30/70.
      for (const band of [{ price: rsiOverbought, label: 'overbought' }, { price: rsiOversold, label: 'oversold' }]) {
        rsiSeries.createPriceLine({
          price: band.price,
          color: token('--text-3', '#5f6377'),
          lineWidth: 1,
          lineStyle: 3,
          axisLabelVisible: true,
          title: band.label
        });
      }
    }

    resizeObserver = new ResizeObserver(() => {
      if (chart && el.clientWidth > 0) {
        chart.applyOptions({ width: el.clientWidth, height: el.clientHeight });
        applyPendingVisibleRange();
        // After a frame: the chart lays its panes out lazily, so reading pane heights now returns the
        // OLD size, and a shrunk chart left the readout below the plot, over the quote strip.
        requestAnimationFrame(() => showRsiReadout());
      }
    });
    resizeObserver.observe(el);
  }

  function applyPendingVisibleRange() {
    if (!chart || !pendingVisibleRange || !container || container.clientWidth <= 0) return;
    chart.timeScale().setVisibleLogicalRange(pendingVisibleRange);
    pendingVisibleRange = null;
  }

  // The two average lines follow the Trend card's SMA | EMA switch, in the same colours and styles, so its key names them.
  // Nulls are dropped rather than zeroed: a zero would draw the line down to the axis for the first bars and look like a crash.
  function drawAverages(d: ChartData) {
    if (!sma20Series || !sma50Series) return;
    const ema = averagesView(d.snapshot, $averageKind).kind === 'ema';
    const fast = (c: ChartData['candles'][number]) => ema ? c.ema20 : c.sma20;
    const slow = (c: ChartData['candles'][number]) => ema ? c.ema50 : c.sma50;
    sma20Series.setData(d.candles.filter(c => fast(c) != null)
      .map(c => ({ time: c.time as UTCTimestamp, value: fast(c)! })));
    sma50Series.setData(d.candles.filter(c => slow(c) != null)
      .map(c => ({ time: c.time as UTCTimestamp, value: slow(c)! })));
  }

  function render(d: ChartData) {
    if (!container) return;
    if (!chart) buildChart(container);
    if (!chart || !candleSeries || !volumeSeries || !sma20Series || !sma50Series) return;

    const timeFormatters = chartTimeFormatters(isIntraday(d.interval));
    chart.applyOptions({
      localization: { timeFormatter: timeFormatters.timeFormatter },
      timeScale: {
        timeVisible: isIntraday(d.interval), secondsVisible: false,
        tickMarkFormatter: timeFormatters.tickMarkFormatter
      }
    });

    const up = token('--success', '#34d399');
    const down = token('--danger', '#f87171');

    candleSeries.setData(d.candles.map(c => ({
      time: c.time as UTCTimestamp,
      open: c.open, high: c.high, low: c.low, close: c.close
    })));

    volumeSeries.setData(d.candles.map(c => ({
      time: c.time as UTCTimestamp,
      value: c.volume,
      // Tinted by the bar's own direction, so a volume spike reads as buying or selling at a glance.
      color: `${c.close >= c.open ? up : down}55`
    })));

    drawAverages(d);
    const rsiPoints = d.candles.filter(c => c.rsi14 != null)
      .map(c => ({ time: c.time as UTCTimestamp, value: c.rsi14! }));
    rsiSeries?.setData(rsiPoints);
    rsiLatest = rsiPoints.at(-1)?.value ?? null;
    // After a frame, so the pane heights the readout is positioned from have been laid out.
    requestAnimationFrame(() => showRsiReadout());

    drawLevels(d);
    const projectedBars = drawOverlays(d);
    redrawAnnotations();
    // Logical range ignores weekends and archive gaps, so the latest candles use the available width
    // instead of being compressed into the right half of the plot by calendar time.
    if (d.candles.length > 0) {
      const visibleBars = expanded ? 110 : 72;
      pendingVisibleRange = {
        from: Math.max(-1, d.candles.length - visibleBars),
        // Room for whatever projects past the last bar. Without this the projected tail renders
        // off-screen and the feature reads as broken rather than as absent.
        to: d.candles.length + Math.max(4, projectedBars + 2)
      };
      applyPendingVisibleRange();
    }
    applyLiveQuote(livePriceView.quote);
  }

  /**
   * AHL publishes session OHLC, so it can safely replace only the forming DAILY bar. Intraday candle
   * shape remains server-authored; using a session high as a five-minute high would fabricate data.
   */
  function applyLiveQuote(quote: LivePrice | null) {
    if (!quote || !data || !data.usesLiveBar || !candleSeries
        || data.interval !== '1D' || data.candles.length === 0) return;
    if (quote.symbol !== data.symbol.trim().toUpperCase() || quote.current == null) return;
    const last = data.candles[data.candles.length - 1];
    const open = quote.open ?? last.open;
    const high = Math.max(quote.high ?? last.high, quote.current, open);
    const low = Math.min(quote.low ?? last.low, quote.current, open);
    candleSeries.update({
      time: last.time as UTCTimestamp,
      open,
      high,
      low,
      close: quote.current
    });
    if (quote.volume != null) {
      const color = quote.current >= open ? token('--success', '#34d399') : token('--danger', '#f87171');
      volumeSeries?.update({ time: last.time as UTCTimestamp, value: quote.volume, color: `${color}55` });
    }
  }



  /**
   * Redraws every annotation: idempotent, so it removes what the last call attached before attaching
   * anew. It never forgets handles; that is for real teardown (rebuild, a chart-identity change in
   * load, destroy), where the chart the handles belong to is gone.
   */
  function redrawAnnotations() {
    const sets = annotationSets;
    if (!chart || !candleSeries || !data || sets.length === 0) {
      annotationLayer.clear();
      retractAnnotationCounts(new Set());
      return;
    }
    const first = data.candles.length ? data.candles[0].time : null;
    const last = data.candles.length ? data.candles[data.candles.length - 1].time : null;
    annotationLayer.draw({
      series: candleSeries as unknown as LayerSeries,
      levels: sets.flatMap(s => s.annotations.levels ?? []),
      zones: sets.flatMap(s => s.annotations.zones ?? []),
      markers: sets.flatMap(s => s.annotations.markers ?? []),
      firstTime: first,
      lastTime: last,
      light: typeof document !== 'undefined'
        && document.documentElement.getAttribute('data-theme') === 'light'
    });
    scheduleAnnotationRefresh();
  }

  /**
   * Re-plans label merging and the off-screen counts a frame later, once the price scale has laid
   * itself out for the new data or visible range. Cheap: it only re-applies options on existing lines.
   * A manual drag of the price axis fires no event, so counts and merges catch up on the next change.
   */
  function scheduleAnnotationRefresh() {
    // A community build has no annotations and has reported nothing: pan and zoom cost it nothing.
    if (annotationSets.length === 0 && annotationLayer.lines.length === 0 && reportedOwners.size === 0) return;
    if (annotationFrame || typeof requestAnimationFrame === 'undefined') return;
    annotationFrame = requestAnimationFrame(() => {
      annotationFrame = 0;
      refreshAnnotationLayout();
    });
  }

  function refreshAnnotationLayout() {
    if (!chart || !candleSeries) return;
    const yOf = (price: number) => candleSeries!.priceToCoordinate(price);
    const plans = planLevelLabels(annotationLayer.lines.map(e => e.level), yOf);
    annotationLayer.lines.forEach((entry, i) => {
      const plan = plans[i];
      if (plan.title === entry.title && plan.axisLabelVisible === entry.axisLabelVisible) return;
      (entry.line as IPriceLine).applyOptions({ title: plan.title, axisLabelVisible: plan.axisLabelVisible });
      entry.title = plan.title;
      entry.axisLabelVisible = plan.axisLabelVisible;
    });

    // The visible price range: the price at the top and bottom rows of the main pane.
    const height = chart.panes()[0]?.getHeight() ?? 0;
    const a = height > 0 ? candleSeries.coordinateToPrice(0) : null;
    const b = height > 0 ? candleSeries.coordinateToPrice(height) : null;
    const low = a != null && b != null ? Math.min(a, b) : null;
    const high = a != null && b != null ? Math.max(a, b) : null;
    const seen = new Set<string>();
    for (const set of annotationSets) {
      seen.add(set.owner);
      reportAnnotationOffscreen(set.owner,
        countOffscreen(set.annotations.levels ?? [], set.annotations.zones ?? [], low, high));
    }
    retractAnnotationCounts(seen);
    reportedOwners = seen;
  }

  /** Withdraws the off-screen count of every owner we reported before and that is not in `keep`. */
  function retractAnnotationCounts(keep: Set<string>) {
    for (const owner of reportedOwners) if (!keep.has(owner)) reportAnnotationOffscreen(owner, null);
    reportedOwners = new Set([...reportedOwners].filter(o => keep.has(o)));
  }

  /**
   * Drops the overlay handles without touching the chart. Called wherever the chart itself is
   * destroyed, so the next render starts from a clean slate rather than holding references into a
   * disposed chart.
   */
  function forgetOverlayArtifacts() {
    overlaySeries = [];
    overlayPriceLines = [];
    overlayMarkers = null;
    eventStrip = null;
    markerDetails = new Map();
    detailCard = null;
  }

  /** How much of the price pane, from the bottom, the event strip takes; volume sits above it. */
  const EVENT_STRIP_HEIGHT = 0.07;

  /**
   * Draws the 'bottom' markers on their own strip at the foot of the price pane, under the candles
   * and the volume and above the RSI pane, where a day's event stays readable instead of sitting in
   * the candles' wicks. The strip is an invisible line on a private price scale, with a point on
   * every bar so a marker can sit on any of them.
   */
  function drawEventStrip(d: ChartData, list: SeriesMarker<Time>[]) {
    chart!.priceScale('volume').applyOptions({
      scaleMargins: { top: 0.8, bottom: list.length ? EVENT_STRIP_HEIGHT : 0 }
    });
    if (list.length === 0 || d.candles.length === 0) return;

    eventStrip = chart!.addSeries(LineSeries, {
      priceScaleId: 'events',
      lineVisible: false,
      color: 'transparent',
      priceLineVisible: false,
      lastValueVisible: false,
      crosshairMarkerVisible: false
    });
    chart!.priceScale('events').applyOptions({
      scaleMargins: { top: 1 - EVENT_STRIP_HEIGHT + 0.01, bottom: 0.01 }
    });
    eventStrip.setData(d.candles.map(c => ({ time: c.time as UTCTimestamp, value: 0 })));
    // The markers belong to the strip's series and go when it is removed; no handle is kept.
    createSeriesMarkers(eventStrip, list);
  }

  /** The crosshair is on a bar: show that bar's marker detail, or nothing when it has none. */
  function showMarkerDetail(param: MouseEventParams<Time>) {
    const at = param.time as number | undefined;
    const lines = at != null
      ? [...(markerDetails.get(at) ?? []), ...(annotationLayer.markerDetails.get(at) ?? [])]
      : [];
    if (lines.length === 0 || !param.point || !container) {
      detailCard = null;
      return;
    }
    detailCard = {
      ...detailCardPosition(param.point, { width: container.clientWidth, height: container.clientHeight }),
      lines
    };
  }

  /**
   * The RSI value at the hovered bar, or the latest one when the pointer is off the chart. A hovered
   * bar with no RSI (the first 14 of a series) reads "—" rather than borrowing another bar's value.
   */
  function showRsiReadout(param?: MouseEventParams<Time>) {
    rsiTip = null;
    if (!chart || !rsiSeries) { rsiReadout = null; return; }
    const pricePane = chart.panes()[0];
    if (!pricePane) { rsiReadout = null; return; }
    const hovered = param?.time != null;
    const point = hovered ? param!.seriesData.get(rsiSeries) : undefined;
    const value: number | null = hovered
      ? (point && 'value' in point && typeof point.value === 'number' ? point.value : null)
      : rsiLatest;
    if (!hovered && value == null) { rsiReadout = null; return; }
    // The pane separator is 1px; the readout sits just inside the RSI pane's top-left corner.
    const paneTop = pricePane.getHeight() + 1;
    // A pane top past the plot is a stale layout, never a place to draw: hide rather than spill below it.
    if (container && paneTop >= container.clientHeight) { rsiReadout = null; return; }
    rsiReadout = { top: paneTop, value };
    if (hovered && param!.paneIndex === 1 && value != null) showRsiTip(param!, value, paneTop);
  }

  /** The tip beside the RSI line at the hovered bar; nothing when the bar or value has no coordinate. */
  function showRsiTip(param: MouseEventParams<Time>, value: number, paneTop: number) {
    const rsiPane = chart!.panes()[1];
    const x = chart!.timeScale().timeToCoordinate(param.time!) ?? param.point?.x ?? null;
    const y = rsiSeries!.priceToCoordinate(value);
    if (!rsiPane || x == null || y == null) return;
    rsiTip = {
      ...rsiTipPosition({ x, y: paneTop + y },
        { top: paneTop, height: rsiPane.getHeight(), width: chart!.timeScale().width() }),
      value,
      zone: rsiZone(value, rsiOversold, rsiOverbought)
    };
  }

  /**
   * Maps an overlay's semantic `kind` to a theme token. Overlays never carry colors: an edition that
   * sent its own would own this dashboard's palette and break one of the two themes. An unrecognised
   * kind lands on neutral rather than throwing, so a newer backend cannot break an older client.
   */
  function overlayColor(kind: string): string {
    switch (kind) {
      case 'projection':
      case 'prediction': return token('--accent', '#a78bfa');
      case 'target':     return token('--success', '#34d399');
      case 'stop':       return token('--danger', '#f87171');
      case 'entry':      return token('--primary', '#818cf8');
      case 'support':    return token('--success', '#34d399');
      case 'resistance': return token('--danger', '#f87171');
      // Corporate events sit under the candles, so neither borrows a candle's own green or red.
      case 'dividend':   return token('--info', '#60a5fa');
      case 'earnings':   return token('--warning', '#fbbf24');
      case 'circuit':    return token('--warning', '#fbbf24');
      default:           return token('--info', '#60a5fa');
    }
  }

  /**
   * Draws whatever the backend asked for: edition overlays — projections, predicted points, a next
   * target, a confidence band — on this same chart rather than on a second page.
   *
   * Empty in the community build, so this is a no-op there. Returns how many bars the overlays
   * project PAST the last candle, which the caller needs to leave room for.
   *
   * Everything here is presentation. Nothing drawn from an overlay is ever an execution input; the
   * order path reads the server-side model, never this response.
   */
  function drawOverlays(d: ChartData): number {
    // Tear down last render's artefacts first — overlays change per symbol and per interval, and a
    // stale projection left on the chart would be read as a current one.
    //
    // Guarded: if the chart was destroyed and rebuilt between renders these handles belong to a
    // chart that no longer exists, and lightweight-charts throws on them. An exception here would
    // abort the whole draw and take the overlay layer down silently, so a stale handle is simply
    // dropped instead. forgetOverlayArtifacts() at each teardown site is the primary fix; this is
    // the backstop for a teardown site added later that forgets to call it.
    try {
      for (const s of overlaySeries) chart!.removeSeries(s);
      for (const line of overlayPriceLines) candleSeries!.removePriceLine(line);
      overlayMarkers?.setMarkers([]);
      if (eventStrip) chart!.removeSeries(eventStrip);
    } catch {
      // handles from a disposed chart; nothing to clean up
    }
    forgetOverlayArtifacts();

    const o = d.overlays;
    if (!o) return 0;

    const lastBar = d.candles.length ? d.candles[d.candles.length - 1].time : 0;
    let furthest = lastBar;

    // An edition's horizontal levels are level lines like any other, so the Levels control hides them.
    for (const level of levelMode === 'off' ? [] : o.levels ?? []) {
      overlayPriceLines.push(candleSeries!.createPriceLine({
        price: level.price,
        color: overlayColor(level.kind),
        lineWidth: Math.min(3, Math.max(1, level.weight)) as 1 | 2 | 3,
        lineStyle: level.confirmed ? 0 : 2,
        axisLabelVisible: true,
        title: level.label
      }));
    }

    const addLine = (
      id: string, kind: string, dashed: boolean,
      points: { time: number; value: number }[], label = ''
    ) => {
      if (points.length === 0) return;
      // A circuit breaker is a fact about the session, not a forecast: thin, labelled on the price axis, and
      // EXCLUDED from autoscale — a cap 10% away must not squash the candles to make room for itself. Off-screen
      // it draws nothing, so the chart only changes when the price is actually near one.
      const circuit = kind === 'circuit';
      const series = chart!.addSeries(LineSeries, {
        color: overlayColor(kind),
        lineWidth: circuit ? 1 : 2,
        lineStyle: dashed ? 2 : 0,
        priceLineVisible: false,
        lastValueVisible: circuit,
        title: circuit ? label : '',
        crosshairMarkerVisible: false,
        ...(circuit ? { autoscaleInfoProvider: () => null } : {})
      });
      // Sorted and de-duplicated by time: lightweight-charts requires strictly ascending times and
      // throws on an out-of-order point, which would take down the whole chart for one bad overlay.
      const clean = [...points]
        .sort((a, b) => a.time - b.time)
        .filter((pt, i, all) => i === 0 || pt.time !== all[i - 1].time);
      series.setData(clean.map(pt => ({ time: pt.time as UTCTimestamp, value: pt.value })));
      overlaySeries.push(series);
      // A cap's stub past a single daily bar is not a projection, so it asks for no extra room on the right.
      if (circuit) return;
      const last = clean[clean.length - 1].time;
      if (last > furthest) furthest = last;
    };

    for (const series of o.series ?? [])
      addLine(series.id, series.kind, series.dashed, series.points ?? [], series.label ?? '');

    // A band is two lines. Drawn as an upper and a lower edge rather than a filled area because
    // lightweight-charts has no band primitive, and two dashed edges read correctly either way.
    for (const band of o.bands ?? []) {
      const pts = band.points ?? [];
      addLine(`${band.id}:upper`, band.kind, true, pts.map(pt => ({ time: pt.time, value: pt.upper })));
      addLine(`${band.id}:lower`, band.kind, true, pts.map(pt => ({ time: pt.time, value: pt.lower })));
    }

    const toMarker = (
      m: ChartData['overlays']['markers'][number], position: 'aboveBar' | 'belowBar' | 'inBar'
    ): SeriesMarker<Time> => ({
      time: m.time as UTCTimestamp,
      position,
      color: overlayColor(m.kind),
      shape: markerShape(m.shape),
      text: m.text
    });
    const byTime = (a: SeriesMarker<Time>, b: SeriesMarker<Time>) => (a.time as number) - (b.time as number);
    const markerList: SeriesMarker<Time>[] = [], stripList: SeriesMarker<Time>[] = [];
    for (const m of o.markers ?? []) {
      const placement = markerPlacement(m.position);
      if (placement === 'strip') stripList.push(toMarker(m, 'inBar'));
      else markerList.push(toMarker(m, placement));
    }
    markerList.sort(byTime);
    stripList.sort(byTime);
    markerDetails = markerDetailsByTime(o.markers ?? []);
    drawEventStrip(d, stripList);
    if (markerList.length > 0) {
      for (const m of markerList) if ((m.time as number) > furthest) furthest = m.time as number;
      if (overlayMarkers) overlayMarkers.setMarkers(markerList);
      else overlayMarkers = createSeriesMarkers(candleSeries!, markerList);
    }

    if (furthest <= lastBar || d.candles.length < 2) return 0;
    // Convert the projected span into BARS, using this series' own median bar spacing. Logical range
    // counts bars, not seconds, so a seconds-based figure would be meaningless to the time scale.
    const spacing = medianBarSpacing(d);
    return spacing > 0 ? Math.ceil((furthest - lastBar) / spacing) : 0;
  }

  /** Median gap between bars — robust to weekends and archive gaps in a way a mean is not. */
  function medianBarSpacing(d: ChartData): number {
    const gaps: number[] = [];
    for (let i = 1; i < d.candles.length; i++) {
      const gap = d.candles[i].time - d.candles[i - 1].time;
      if (gap > 0) gaps.push(gap);
    }
    if (gaps.length === 0) return 0;
    gaps.sort((a, b) => a - b);
    return gaps[Math.floor(gaps.length / 2)];
  }

  /**
   * Support and resistance as horizontal price lines. Line width encodes touch count and a solid line
   * means the weekly chart confirms the level — the two things that separate a level worth trading
   * from a line through one bar.
   */
  function drawLevels(d: ChartData) {
    if (!candleSeries) return;
    for (const line of priceLines) candleSeries.removePriceLine(line);
    priceLines = [];
    if (levelMode === 'off') return;

    const add = (level: ChartData['levels']['supports'][number], color: string, side: string) => {
      priceLines.push(candleSeries!.createPriceLine({
        price: level.price,
        color,
        lineWidth: Math.min(3, Math.max(1, level.touches)) as 1 | 2 | 3,
        lineStyle: level.weeklyConfirmed ? 0 : 2,
        axisLabelVisible: true,
        title: `${side} ${level.price}${level.weeklyConfirmed ? ' ✓W' : ''} ×${level.touches}`
      }));
    };

    // Only the nearest few each way: every cluster drawn at once is an unreadable grid. In 'key' mode
    // just the weekly-confirmed ones — the levels that are structure rather than a recent swing.
    for (const s of pickLevels(d.levels.supports)) add(s, token('--success', '#34d399'), 'S');
    for (const r of pickLevels(d.levels.resistances)) add(r, token('--danger', '#f87171'), 'R');
  }

  function pickLevels(levels: ChartData['levels']['supports']) {
    const nearest = levels.slice(0, 3);
    return levelMode === 'key' ? nearest.filter(l => l.weeklyConfirmed) : nearest;
  }

  /**
   * Tears the chart down and builds it again. Used for layout changes (pane count, size) rather than
   * mutating the existing chart: lightweight-charts has no clean way to add or drop a pane after the
   * fact, and a rebuild over a few hundred bars is imperceptible.
   */
  async function rebuild() {
    await tick(); // let the container take its new size first, so the canvas is measured correctly
    resizeObserver?.disconnect();
    resizeObserver = null;
    chart?.remove();
    chart = null;
    candleSeries = volumeSeries = sma20Series = sma50Series = rsiSeries = null; rsiReadout = rsiTip = null;
    priceLines = [];
    forgetOverlayArtifacts();
    annotationLayer.forget();
    if (data) render(data);
  }

  function cycleLevels() {
    levelMode = LEVEL_MODES[(LEVEL_MODES.indexOf(levelMode) + 1) % LEVEL_MODES.length];
    // Levels are price lines on an existing series, so this needs no rebuild. The edition's levels
    // follow the same control, and live with its other overlays.
    if (data) {
      drawLevels(data);
      drawOverlays(data);
    }
  }

  function toggleRsi() {
    showRsi = !showRsi;
    rebuild();
  }

  function toggleVolume() {
    showVolume = !showVolume;
    volumeSeries?.applyOptions({ visible: showVolume });
  }

  function toggleExpand() {
    expanded = !expanded;
    rebuild();
  }

  /**
   * @param keepAssessment true for an auto-refresh of the SAME symbol and interval — the verdict is
   * still about this chart, and discarding it every minute would make the button useless.
   */
  async function load(keepAssessment = false) {
    if (!symbol) { data = null; return; }
    const requestedSymbol = symbol;
    const requestedInterval = interval;
    const sameChart = data?.symbol === requestedSymbol && data.interval === requestedInterval;
    const generation = ++loadGeneration;
    lastHistoryReloadAt = Date.now();
    loading = true;
    chartError = null;
    // A verdict belongs to the symbol and interval it was produced for; carrying it across a change
    // would attach one stock's judgement to another's chart.
    if (!keepAssessment) {
      assessmentGeneration++;
      assessment = null;
      assessmentError = null;
      assessing = false;
    }
    // A stale refresh is useful for the same chart, but showing the previous ticker or timeframe
    // under a newly selected header is dangerous. Tear down only when the chart's identity changed.
    if (!sameChart) {
      resizeObserver?.disconnect();
      resizeObserver = null;
      chart?.remove();
      chart = null;
      candleSeries = volumeSeries = sma20Series = sma50Series = rsiSeries = null; rsiReadout = rsiTip = null;
      priceLines = [];
      forgetOverlayArtifacts();
      annotationLayer.forget();
      data = null;
    }
    try {
      const next = await trading.candles(requestedSymbol, requestedInterval);
      if (generation !== loadGeneration
          || symbol !== requestedSymbol || interval !== requestedInterval) return;
      data = next;
      rsiOversold = next.thresholds.rsiOversold;
      rsiOverbought = next.thresholds.rsiOverbought;
      render(next);
    } catch (e) {
      if (generation === loadGeneration)
        chartError = e instanceof Error ? e.message : String(e);
    } finally {
      if (generation === loadGeneration) loading = false;
    }
  }

  function pick(next: ChartInterval) {
    if (next === interval) return;
    interval = next;
    load();
  }

  // Reload whenever the watchlist selection changes. Guarded on `symbol` so the initial null does not
  // fire a request.
  let lastLoaded: string | null = $state<string | null>(null);
  /**
   * Follow the market while it is open.
   *
   * Skipped when the tab is hidden (a background tab does not need a live chart, and the request still
   * costs a portal round-trip), while a load is already in flight, and while the market is closed —
   * settled candles do not change, so polling them is pure waste.
   */
  let lastTick = $state(0);

  /**
   * Grow a newly-added symbol in place as its archive fills. The dashboard already polls progress
   * every four seconds; this pane deliberately refreshes at most every 12 seconds so a historical
   * download cannot turn into a chart-request storm. One final refresh runs when the pass ends.
   */
  const HISTORY_REFRESH_MS = 12_000;
  // svelte-ignore state_referenced_locally -- the starting tick, so the first render is not taken as a new one
  let lastHistoryTick = $state(historyRefreshTick);
  let lastHistoryReloadAt = $state(0);
  let historyWasRunning = $state(false);


  onMount(() => {
    // Most of the plugin follows CSS variables automatically. The canvas resolves those variables to
    // concrete colors when it is built, so rebuild it when the host changes theme.
    const handleThemeChange = () => rebuild();
    window.addEventListener('agentfox:themechange', handleThemeChange);
    // Keeps the freshness line's age honest between refreshes; it reads no data.
    const clock = setInterval(() => { nowMs = Date.now(); }, 5_000);
    return () => {
      window.removeEventListener('agentfox:themechange', handleThemeChange);
      clearInterval(clock);
    };
  });

  onDestroy(() => {
    resizeObserver?.disconnect();
    if (annotationFrame && typeof cancelAnimationFrame !== 'undefined') cancelAnimationFrame(annotationFrame);
    for (const owner of reportedOwners) reportAnnotationOffscreen(owner, null);
    reportedOwners = new Set();
    chart?.remove();
    chart = null;
    annotationLayer.forget();
  });

  const pct = (value: number | null | undefined) =>
    value == null ? '—' : `${value > 0 ? '+' : ''}${value}%`;
  let livePriceView = $derived($livePriceStore);
  let displayedPrice = $derived(livePriceView.quote?.current ?? data?.snapshot.close ?? null);
  let displayedChange = $derived(livePriceView.quote?.changePercent ?? data?.snapshot.dayChangePercent ?? null);
  // Session extremes come from the same quote as the headline price, regardless of chart interval.
  // A historical or intraday candle's range would answer a different question; absent quotes stay unknown.
  let dayHigh = $derived(livePriceView.quote?.high ?? null);
  let dayLow = $derived(livePriceView.quote?.low ?? null);

  // ── Live readout: freshness, fair volume, and what the forming candle changed ──
  let nowMs = $state(Date.now());
  let fresh = $derived(data ? freshness({
    usesLiveBar: data.usesLiveBar, interval: data.interval, marketOpen, retrievedAtUtc: data.retrievedAtUtc,
    nowMs, asOf: data.snapshot.asOf, liveVolumeState: data.liveVolume?.state ?? null
  }) : null);
  let liveVolumeTile = $derived(data?.liveVolume ? volumeTile(data.liveVolume) : null);
  let volumeTitle = $derived(data ? volumeHelp({
    interval: data.interval, lastIsLive: data.candles.at(-1)?.isLive ?? false,
    live: data.liveVolume ?? null, averageVolume: data.snapshot.averageVolume
  }) : undefined);
  let notes = $derived(data && data.usesLiveBar ? closeNotes({
    thresholds: data.thresholds, rsi: data.snapshot.rsi14, zone: data.snapshot.zone,
    trend: data.snapshot.trend, atLastClose: data.atLastClose
  }) : {});
  // The live price for THIS chart only: the store can briefly hold the previous symbol's quote.
  let liveForChart = $derived(data && livePriceView.quote
    && livePriceView.quote.symbol === data.symbol.trim().toUpperCase() ? livePriceView.quote.current ?? null : null);
  // The plan was worked out at snapshot.close; once the live price is well away from it, it is out of date.
  let planStale = $derived(!!data && data.usesLiveBar && marketOpen
    && planDrifted(data.snapshot.close, liveForChart, data.snapshot.atr14));

  // ── Context for the decision: what the labels are made of ──
  // Distances are from snapshot.close, the price the trend label itself was read at, so a sign
  // never disagrees with the words above it.
  let averages = $derived(data ? averagesView(data.snapshot, $averageKind) : null);
  // Never null where the card reads it (the card renders only with data); the empty view keeps the template simple.
  let avg = $derived(averages ?? averagesView({ trend: null, sma20: null, sma50: null }, 'sma'));
  let avgGaps = $derived(data && averages ? {
    fast: gapToAverage(data.snapshot.close, averages.fast),
    slow: gapToAverage(data.snapshot.close, averages.slow)
  } : null);
  // A switch only redraws the two lines; the rest of the chart is untouched.
  $effect(() => {
    const d = data, kind = averages?.kind;
    if (kind) untrack(() => { if (d && chart) drawAverages(d); });
  });
  // Sessions only mean something on the daily chart; an intraday bar count would not read as days.
  let changes = $derived(data?.interval === '1D' ? priceChanges(data.candles, liveForChart) : null);
  let planCtx = $derived(data ? planContext(data.plan) : null);
  // ATR is per bar, so only the daily chart's ATR is a day's move.
  let dailyAtr = $derived(data?.interval === '1D' ? data.snapshot.atr14 : null);
  // One early re-read per plan price. If the server's own price has not caught up, the minute tick
  // carries on as before rather than asking again every few seconds.
  let earlyRefreshFor = $state<string | null>(null);
  $effect.pre(() => {
    const stale = planStale, d = data, busy = loading;
    untrack(() => {
      if (!stale || !d || busy || typeof document === 'undefined' || document.hidden) return;
      const key = `${d.symbol}|${d.interval}|${d.snapshot.close}`;
      if (earlyRefreshFor === key || Date.now() - lastHistoryReloadAt < 15_000) return;
      earlyRefreshFor = key;
      load(true);
    });
  });
  let historyGap: CandleArchiveStatus['symbolsShortOfWeekly'][number] | null = $derived(symbol
    ? archive?.symbolsShortOfWeekly.find(gap => gap.symbol === symbol) ?? null
    : null);
  let historyCheckedSessions = $derived(historyGap && archive
    ? Math.max(0, archive.targetTradingDays - historyGap.missingSessions)
    : 0);
  let historyPercent = $derived(archive?.targetTradingDays
    ? Math.min(100, Math.round(historyCheckedSessions / archive.targetTradingDays * 100))
    : 0);
  /**
   * A ticker that listed last week is not waiting for a download — the sessions it is short of have
   * not happened yet. It gets a plain statement of that instead of a progress bar, which in this
   * state would tick along toward a completeness the symbol can never reach and read as stuck.
   */
  let newListing = $derived(historyGap?.noEarlierHistory ?? false);
  let sessionsUntilWeekly = $derived(historyGap && archive?.dailyBarsForWeekly
    ? Math.max(0, archive.dailyBarsForWeekly - historyGap.archivedBars)
    : 0);
  $effect.pre(() => {
    // Reads only what the old `$:` named; the work is untracked so its own bookkeeping cannot re-trigger it.
    const quote = livePriceView.quote;
    untrack(() => applyLiveQuote(quote));
  });
  // ── Client-side annotations ─────────────────────────────────────────────
  // What a sibling component wrote to chartAnnotations.ts for THIS symbol. Always drawn (the Levels
  // toggle does not hide it), never part of autoscale, redrawn here on every store change without
  // touching the candles. Presentation only: nothing drawn from it is an execution input.
  let annotationSets = $derived(annotationsForSymbol($chartAnnotationOwners, symbol));
  $effect.pre(() => {
    // Reads only what the old `$:` named; the work is untracked so its own bookkeeping cannot re-trigger it.
    void annotationSets;
    untrack(() => redrawAnnotations());
  });
  $effect.pre(() => {
    // Reads only what the old `$:` named; the work is untracked so its own bookkeeping cannot re-trigger it.
    const s = symbol, seen = lastLoaded;
    if (!s || s === seen) return;
    untrack(() => {
      lastLoaded = s;
      // The backfill notice is about the symbol it was raised for; carrying it to the next one would
      // report a fetch that was never started for it.
      fetchNotice = null;
      load();
    });
  });
  $effect.pre(() => {
    // Reads only what the old `$:` named; the work is untracked so its own bookkeeping cannot re-trigger it.
    const tickNow = refreshTick, seen = lastTick, s = symbol, open = marketOpen, busy = loading;
    untrack(() => {
      if (tickNow !== seen) {
        lastTick = tickNow;
        if (s && open && !busy && typeof document !== 'undefined' && !document.hidden) load(true);
      }
    });
  });
  $effect.pre(() => {
    // Acts only when the history clock ticks; everything it then reads is untracked, as in the old `$:`, which
    // re-ran on those reads but did nothing unless the tick had moved.
    const tickNow = historyRefreshTick, seen = lastHistoryTick;
    if (tickNow === seen) return;
    untrack(() => {
      lastHistoryTick = tickNow;
      const runningForSymbol = Boolean(symbol && historyGap && archive?.progress.isRunning);
      const justFinished = historyWasRunning && !runningForSymbol;
      historyWasRunning = runningForSymbol;
      const visible = typeof document === 'undefined' || !document.hidden;
      const refreshDue = Date.now() - lastHistoryReloadAt >= HISTORY_REFRESH_MS;
      if (symbol && !loading && visible && (justFinished || (runningForSymbol && refreshDue))) {
        load(true);
      }
    });
  });
  // The container only exists once a symbol is selected, so rendering waits for the element rather
  // than the fetch.
  $effect.pre(() => {
    // Reads only what the old `$:` named; the work is untracked so its own bookkeeping cannot re-trigger it.
    const host = container, d = data, existing = chart;
    untrack(() => { if (host && d && !existing) render(d); });
  });
</script>

<section class="chart-card">
  <div class="chart-viewport">
  <header>
    <div class="title">
      <LineChart size={16} />
      <div class="instrument-summary">
        <div class="instrument">
          <b>{symbol ?? 'Chart'}</b>
          {#if companyName}<strong>{companyName}</strong>{/if}
          {#if symbol?.trim()}
            <a class="company-link" href={`https://dps.psx.com.pk/company/${encodeURIComponent(symbol.trim().toUpperCase())}`}
               target="_blank" rel="noopener noreferrer"
               aria-label={`${symbol} on PSX (opens in a new tab)`}>
              PSX <ExternalLink size={12} aria-hidden="true" />
            </a>
            {#if instrumentLinks}{@const SvelteComponent = instrumentLinks}<SvelteComponent {symbol} />{/if}
          {/if}
        </div>
        {#if data}
          <div class="quote-line">
            <span class="price-readout">
              <small>{livePriceView.quote ? livePriceLabel(livePriceView) : data.usesLiveBar ? 'Current price' : 'Last close'}</small>
              <strong>{displayedPrice ?? '—'}</strong>
            </span>
            <span class:positive={(displayedChange ?? 0) > 0}
              class:negative={(displayedChange ?? 0) < 0}>
              {pct(displayedChange)}
            </span>
            <span class="day-range" title={livePriceView.quote ? `${livePriceLabel(livePriceView)} · session high and low` : 'Session high and low unavailable'}>
              <span title="Day low">L <strong>{dayLow?.toFixed(2) ?? '—'}</strong></span>
              <span title="Day high">H <strong>{dayHigh?.toFixed(2) ?? '—'}</strong></span>
            </span>
          </div>
        {:else}
          <span>Candles, support/resistance, and indicators</span>
        {/if}
      </div>
    </div>

    <div class="head-actions">
      {#if data && !data.tradable}
        <span class="chip monitor" title="Not in AllowedSymbols — an order would be rejected by the risk engine">
          <Eye size={11} /> monitor-only
        </span>
      {/if}
      <div class="intervals">
        {#each CHART_INTERVALS as option}
          <button class:active={interval === option} onclick={() => pick(option)} disabled={loading || !symbol}>
            {option}
          </button>
        {/each}
      </div>

      <!-- Declutter controls. The full level list stays in the legend below, so turning lines off
           hides drawing, never information. -->
      <div class="view-controls">
        <button
          class:muted={levelMode === 'off'}
          onclick={cycleLevels}
          disabled={!symbol}
          title={levelMode === 'all' ? 'Showing the nearest 3 levels each side — click for weekly-confirmed only'
               : levelMode === 'key' ? 'Showing weekly-confirmed levels only — click to hide all lines'
               : 'Level lines hidden — click to show all'}
        >Levels: {levelMode}</button>
        <button class:muted={!showRsi} onclick={toggleRsi} disabled={!symbol}
          title={showRsi ? 'Hide the RSI pane and give the height back to the candles' : 'Show the RSI pane'}>
          <Activity size={11} /> RSI
        </button>
        <button class:muted={!showVolume} onclick={toggleVolume} disabled={!symbol}
          title={showVolume ? 'Hide volume bars for a cleaner price chart' : 'Show volume bars'}>
          <BarChart3 size={11} /> Volume
        </button>
      </div>

      <button
        class="btn btn-ghost assess-btn"
        title="Ask the model how much confidence the evidence supports (one model call)"
        onclick={assess}
        disabled={assessing || loading || !symbol}
      ><Brain size={13} /> {assessing ? 'Assessing…' : 'Assess'}</button>
      <button class="icon" title="Set price alert" aria-label="Set price alert" disabled={!symbol}
        onclick={() => { if (symbol) dispatch('priceAlert', { symbol }); }}><Bell size={15}/></button>
      <button class="icon" title="Refresh" onclick={() => load()} disabled={loading || !symbol}>
        <RefreshCw size={13} />
      </button>
      {#if allowExpand}
        <button
          class="icon"
          title={expanded ? 'Collapse — put the watchlist back beside the chart' : 'Expand — full width, taller, watchlist moves below'}
          onclick={toggleExpand}
          disabled={!symbol}
        >
          {#if expanded}<Minimize2 size={13} />{:else}<Maximize2 size={13} />{/if}
        </button>
      {/if}
      {#if data}
        <span class="chart-context">
          <span>{data.snapshot.setup} · {data.barsAnalyzed} bars · as of {data.snapshot.asOf}</span>
          {#if data.usesLiveBar}
            <em title="The exchange is open and this candle is still forming">live candle</em>
          {/if}
        </span>
      {/if}
    </div>
  </header>

  {#if symbol && historyGap}
    <div class="history-status" class:new-listing={newListing} role="status" aria-live="polite">
      <div class="history-copy">
        {#if newListing}
          <CalendarClock size={14} aria-hidden="true" />
        {:else}
          <RefreshCw size={14} class={archive?.progress.isRunning ? 'spinning' : ''} aria-hidden="true" />
        {/if}
        <div>
          <b>
            {#if newListing}
              {symbol} has only {historyGap.archivedBars} session{historyGap.archivedBars === 1 ? '' : 's'} of history
            {:else if archive?.progress.isRunning}
              Building {symbol} history
            {:else}
              {symbol} history is still limited
            {/if}
          </b>
          <span>
            {#if newListing}
              {#if historyGap.firstBarDate}First traded {historyGap.firstBarDate} · {/if}
              {historyGap.sessionsWithoutTrade} earlier session{historyGap.sessionsWithoutTrade === 1 ? '' : 's'}
              checked, no trading
            {:else}
              {historyGap.archivedBars} daily bar{historyGap.archivedBars === 1 ? '' : 's'} available
              {#if archive?.targetTradingDays}
                · {historyCheckedSessions} of {archive.targetTradingDays} sessions checked
              {/if}
            {/if}
          </span>
        </div>
      </div>
      <!-- No progress bar for a new listing: there is nothing left to download, so a bar could only
           promise history that does not exist. -->
      {#if !newListing && archive?.targetTradingDays}
        <div class="history-progress">
          <progress max={archive.targetTradingDays} value={historyCheckedSessions}
            aria-label={`${symbol} history backfill progress`}></progress>
          <strong>{historyPercent}%</strong>
          {#if !archive.progress.isRunning}
            <!-- The bar stops moving when no pass is running, which is indistinguishable from stuck.
                 Offer the thing that would move it rather than leaving it to be watched. -->
            <button class="fetch" type="button" onclick={fetchHistory} disabled={fetchingHistory}>
              <Download size={12} aria-hidden="true" /> Fetch history
            </button>
          {/if}
        </div>
      {/if}
      <small>
        {#if newListing}
          There is no earlier history to download — this ticker had not started trading. Weekly levels
          need {archive?.dailyBarsForWeekly ?? 0} sessions and become available after about
          {sessionsUntilWeekly} more trading day{sessionsUntilWeekly === 1 ? '' : 's'}. Daily levels
          and the plan below are drawn from what it has.
        {:else if fetchNotice}
          {fetchNotice}
        {:else if archive?.progress.isRunning}
          Showing available candles now; this chart updates automatically as more history arrives.
        {:else}
          The chart is usable, but weekly levels remain provisional until more history is archived.
        {/if}
      </small>
    </div>
  {/if}

  {#if !symbol}
    <p class="msg">Select a symbol from the watchlist.</p>
  {:else if loading && !data}
    <div class="plot loading-state" role="status" aria-live="polite">
      <RefreshCw size={18} class="spinning" aria-hidden="true" />
      <span>Loading available candles…</span>
    </div>
  {:else if chartError && !data}
    <p class:danger={!historyGap} class="msg">
      {#if newListing}
        This ticker has no settled session on record yet. Its first candle appears after its first
        full trading day.
      {:else if historyGap}
        The first chart point is not available yet. History is continuing in the background.
      {:else}
        {chartError}
      {/if}
      <button class="retry" onclick={() => load()}>Retry</button>
    </p>
  {:else}
    <div class="plot-frame">
      <div class="plot" class:loading class:tall={expanded} bind:this={container}></div>
      {#if rsiReadout && !rsiTip}
        <div class="rsi-readout" style="top:{rsiReadout.top + 4}px" aria-live="off">
          RSI(14) <b>{rsiReadout.value != null ? rsiReadout.value.toFixed(2) : '—'}</b>
        </div>
      {/if}
      {#if rsiTip}
        <div class="rsi-tip" role="tooltip" style="left:{rsiTip.left}px; top:{rsiTip.top}px">
          RSI(14) <b>{rsiTip.value.toFixed(2)}</b>{#if rsiTip.zone}<span class="rsi-tip-zone"
            class:overbought={rsiTip.zone === 'overbought'}>{rsiTip.zone}</span>{/if}
        </div>
      {/if}
      {#if detailCard}
        <div class="marker-detail" role="tooltip" style="left:{detailCard.left}px; top:{detailCard.top}px">
          {#each detailCard.lines as line}
            <div class="marker-detail-line">
              <span class="marker-detail-dot" style="background:{overlayColor(line.kind)}"></span>{line.text}
            </div>
          {/each}
        </div>
      {/if}
    </div>

  {/if}
  <!-- Keep live quote detail with the plot so a bounded workspace can reserve its actual height
       before sizing the canvas. Supporting metrics remain below this first viewport. -->
  {#if data && quoteDetail && symbol}
    {@const SvelteComponent_1 = quoteDetail}
    <div class="quote-detail"><SvelteComponent_1 {symbol} /></div>
  {/if}
  </div>

    {#if symbol && data}
      <div class="readout">
        {#if chartError}
          <p class="inline-error">Chart refresh failed; showing the last successful data. {chartError}
            <button class="retry" onclick={() => load(true)}>Retry</button>
          </p>
        {/if}
        {#if assessmentError}
          <p class="inline-error">Assessment failed: {assessmentError}
            <button class="retry" onclick={assess}>Retry</button>
          </p>
        {/if}
        {#if assessment}
          <AssessmentCard {assessment} />
        {/if}

        {#if fresh}
          <div class="fresh {fresh.tone}">
            <i class="fresh-dot" aria-hidden="true"></i>{fresh.text}
            {#if fresh.refresh}<button class="fresh-refresh" onclick={() => load(true)} disabled={loading}>Refresh</button>{/if}
          </div>
        {/if}
        <div class="metrics">
          <div><span>Zone</span><b>{data.snapshot.zone}</b>{#if notes.zone}<small class="close-note">{notes.zone}</small>{/if}</div>
          <div><span>RSI(14)</span><b>{data.snapshot.rsi14 ?? '—'}</b>{#if notes.rsi}<small class="close-note">{notes.rsi}</small>{/if}</div>
          <div><span>ATR(14)</span><b>{data.snapshot.atr14 ?? '—'}{#if data.snapshot.atrPercent}{` (${data.snapshot.atrPercent}%)`}{/if}</b></div>
          <div class="wide" title={avg.trend ?? undefined}>
            <span class="trend-head">Trend
              <!-- Only when the server sent EMAs; the lines on the chart follow this switch. -->
              {#if data.snapshot.ema20 != null}
                <span class="avg-switch" role="group" aria-label="Moving averages">
                  <button type="button" class:on={avg.kind === 'sma'} aria-pressed={avg.kind === 'sma'}
                    onclick={() => averageKind.set('sma')}>SMA</button>
                  <button type="button" class:on={avg.kind === 'ema'} aria-pressed={avg.kind === 'ema'}
                    onclick={() => averageKind.set('ema')}>EMA</button>
                </span>
              {/if}
            </span>
            <b>{avg.trend ? trendWords(avg.trend) : '—'}{#if avg.trend && trendRelation(avg.trend)}<em class="relation">{trendRelation(avg.trend)}</em>{/if}</b>
            <!-- The key matches the two lines on the chart, so it also says which line is which. -->
            {#if avg.fast != null}
              <small class="sma" title="20-bar average · price is {avgGaps?.fast != null ? signedPercent(avgGaps.fast) : '—'} from it">
                <i class="key sma20" aria-hidden="true"></i>{avg.label}20 {avg.fast}{#if avgGaps?.fast != null}{` · ${signedPercent(avgGaps.fast)}`}{/if}
              </small>
            {/if}
            {#if avg.slow != null}
              <small class="sma" title="50-bar average · price is {avgGaps?.slow != null ? signedPercent(avgGaps.slow) : '—'} from it">
                <i class="key sma50" aria-hidden="true"></i>{avg.label}50 {avg.slow}{#if avgGaps?.slow != null}{` · ${signedPercent(avgGaps.slow)}`}{/if}
              </small>
            {/if}
            <!-- The note compares with the SMA trend at the last close, so it belongs to the SMA view only. -->
            {#if notes.trend && avg.kind === 'sma'}<small class="close-note">{notes.trend}</small>{/if}
          </div>
          {#if changes}
            <div title="Price change over the last 1, 5 and 20 sessions">
              <span>Change</span>
              <b class="changes">
                {#each changes as c}
                  <em class="period">{c.label}</em>
                  <em class:up={c.percent != null && c.percent > 0} class:down={c.percent != null && c.percent < 0}
                    >{c.percent == null ? '—' : signedPercent(c.percent)}</em>
                {/each}
              </b>
            </div>
          {/if}
          {#if liveVolumeTile}
            <div title={volumeTitle}><span>Volume</span><b>{liveVolumeTile.main}</b>{#if liveVolumeTile.sub}<small>{liveVolumeTile.sub}</small>{/if}</div>
          {:else}
            <div title={volumeTitle}><span>Volume</span><b>{candleVolumeTile(data.snapshot.volume, data.snapshot.volumeRatio, data.candles.at(-1)?.isLive ?? false)}</b></div>
          {/if}
          <div>
            <span>Weekly</span>
            <b class:danger={data.weekly.breakdown}>
              {data.weekly.breakdown ? 'breakdown' : data.weekly.alignment}
            </b>
          </div>
        </div>

        {#if data.plan.entry != null}
          <div class="plan">
            <b>Plan</b>
            <span>entry {data.plan.entry}</span>
            <span>stop {data.plan.stop ?? '—'}{#if planCtx?.stopRule}<em class="plan-rule">{` · ${planCtx.stopRule}`}</em>{/if}</span>
            <span>target {data.plan.target ?? '—'}{#if data.plan.target != null}<em class="plan-rule">{' · resistance'}</em>{/if}</span>
            {#if data.plan.rewardRisk}
              <span class="rr" class:low={planCtx?.rewardLow}
                title={planCtx?.rewardLow ? 'Under 2:1 — the target pays less than twice what the stop risks' : 'Reward per unit of risk at the target'}
              >R:R {data.plan.rewardRisk}</span>
            {/if}
            {#if planCtx?.twoToOne != null}
              <span class="plan-basis">2:1 needs {planCtx.twoToOne}, past resistance</span>
            {/if}
            {#if planStale}
              <span class="plan-basis" title="The plan was worked out at this price; the live price has moved away from it">
                at {data.snapshot.close}{loading ? ' · updating' : ''}
              </span>
            {/if}
            <!-- plan.entryWeeklyConfirmed, not weekly.entryLevelConfirmed: the latter describes the
                 full-history nearest support, which may not be the level shown here. -->
            {#if data.plan.entryWeeklyConfirmed}
              <span class="chip ok">weekly-confirmed level</span>
            {:else}
              <span class="chip warn">no weekly confirmation</span>
            {/if}
            <button
              class="arm-plan"
              onclick={armPlan}
              title="Arm the entry{data.plan.stop != null ? `, stop at ${data.plan.stop}` : ''}{data.plan.target != null
                ? `, and take-profit at ${data.plan.target}`
                : ''}"
            >
              <Crosshair size={12} />
              create entry order
            </button>
          </div>
        {/if}

        <!-- The no-chart-reading path. A support/resistance click needs you to have decided which
             level matters; this only needs the size of fall you are unwilling to sit through, which
             is a question anyone holding the stock can already answer. -->
        <div class="drop-guard">
          <b><TrendingDown size={12} /> Sell if it drops</b>
          {#each [2, 3, 5, 10] as percent}
            {@const atrs = dropInAtr(percent, displayedPrice ?? data.snapshot.close, dailyAtr)}
            <button
              class="drop-btn"
              onclick={() => armPercentDrop(percent)}
              title="Arm a trailing SELL that fires if {symbol} falls {percent}% from its highest point — at market, so it fills{atrs != null
                ? ` · ${atrs} ATR${atrs < 1 ? ', less than an ordinary day’s move, so noise can trigger it' : ''}`
                : ''}"
            >
              −{percent}%
              <em>{(Math.round((displayedPrice ?? data.snapshot.close) * (1 - percent / 100) * 100) / 100)}</em>
              {#if atrs != null}<small class="atrs" class:noise={atrs < 1}>{atrs} ATR</small>{/if}
            </button>
          {/each}
          <span class="drop-hint">trailing · follows the price up</span>
        </div>

        <!-- Defaults follow the ordinary level trade: sell at resistance, buy at support. -->
        <div class="levels">
          <div>
            <b>Resistance <em class="hint">click to create order</em></b>
            {#each data.levels.resistances.slice(0, 3) as level}
              <div class="level-row">
              <button
                class="level armable"
                title="Arm a SELL when price rises to resistance at {level.price}"
                onclick={() => armAtLevel(level, 'resistance')}
              >
                <span class="action sell">SELL</span> {level.price}
                <em>{pct(level.distancePercent)} · ×{level.touches}{level.weeklyConfirmed ? ' · weekly ✓' : ''}</em>
              </button>
              <button class="level-alert" aria-label={`Set alert at ${level.price}`} title={`Set alert at ${level.price}`}
                onclick={() => { if (symbol) dispatch('priceAlert', { symbol, target: level.price, direction: 'above' }); }}><Bell size={13}/></button>
              </div>
            {:else}<span class="level muted">none above price</span>{/each}
          </div>
          <div>
            <b>Support <em class="hint">click to create order</em></b>
            {#each data.levels.supports.slice(0, 3) as level}
              <div class="level-row">
              <button
                class="level armable"
                title="Arm a BUY when price falls to support at {level.price}"
                onclick={() => armAtLevel(level, 'support')}
              >
                <span class="action buy">BUY</span> {level.price}
                <em>−{level.distancePercent ?? '—'}% · ×{level.touches}{level.weeklyConfirmed ? ' · weekly ✓' : ''}</em>
              </button>
              <button class="level-alert" aria-label={`Set alert at ${level.price}`} title={`Set alert at ${level.price}`}
                onclick={() => { if (symbol) dispatch('priceAlert', { symbol, target: level.price, direction: 'below' }); }}><Bell size={13}/></button>
              </div>
            {:else}<span class="level muted">none below price</span>{/each}
          </div>
        </div>

        {#if data.snapshot.reasons.length}
          <ul class="reasons">
            {#each data.snapshot.reasons as reason}<li>{reason}</li>{/each}
          </ul>
        {/if}

        {#if data.warnings.length}
          <div class="warnings">
            {#each data.warnings as warning}
              <p><AlertTriangle size={12} /> {warning}</p>
            {/each}
          </div>
        {/if}
      </div>
    {/if}
</section>

<style>
  .company-link { display:inline-flex; align-items:center; gap:.25rem; color:var(--text-2); font-size:.75rem; white-space:nowrap; }
  .company-link:hover { color:var(--text); }
  .company-link:focus-visible { outline:2px solid var(--primary); outline-offset:3px; }
  .chart-card {
    background: var(--surface); border: 1px solid var(--border); border-radius: var(--radius);
    padding: 1rem; display: flex; flex-direction: column; gap: .75rem; min-width: 0;
  }
  .chart-viewport { display:flex; flex-direction:column; gap:.4rem; min-width:0; }
  .quote-detail:empty { display:none; }
  header { display:flex; flex-direction:column; gap:.4rem; }
  .title { display:flex; gap:.6rem; align-items:flex-start; color:var(--primary); min-width:0; width:100%; }
  .title div { display:flex; flex-direction:column; gap:.2rem; min-width:0; }
  .title .instrument-summary { flex-direction:row; align-items:center; flex-wrap:wrap; gap:.3rem .8rem; }
  .title .instrument { flex-direction:row; align-items:baseline; gap:.45rem; flex-wrap:wrap; }
  .title b { color:var(--text); font-size:.9rem; font-family:ui-monospace, monospace; }
  .title .instrument strong { color:var(--text-2); font-size:.72rem; font-weight:500; }
  .title span { color:var(--text-3); font-size:.72rem; }
  .title .quote-line {
    display:flex; flex-direction:row; align-items:center; gap:.42rem; flex-wrap:wrap;
    font-variant-numeric:tabular-nums;
  }
  .price-readout {
    display:inline-flex; align-items:baseline; gap:.28rem; padding:.12rem .42rem;
    border-radius:6px; background:var(--surface-2); border:1px solid var(--border-md);
  }
  .price-readout small { color:var(--text-3); font-size:.6rem; text-transform:uppercase; letter-spacing:.035em; }
  .title .price-readout strong { color:var(--text); font-size:1rem; font-weight:750; line-height:1; }
  .quote-line .positive { color:var(--success); font-weight:700; }
  .quote-line .negative { color:var(--danger); font-weight:700; }
  .day-range { display:inline-flex; gap:.55rem; white-space:nowrap; }
  .title .day-range strong { color:var(--text); font-size:.72rem; font-weight:650; }

  .head-actions { display:flex; align-items:center; gap:.4rem; flex-wrap:wrap; width:100%; }
  .chart-context { display:flex; align-items:center; gap:.45rem; flex-wrap:wrap; margin-left:auto;
    color:var(--text-3); font-size:.65rem; }
  .chart-context em { color:var(--warning); font-style:normal; }
  .intervals { display:flex; padding:2px; border:1px solid var(--border-md); border-radius:8px; background:var(--surface-2); }
  .intervals button {
    border:0; border-radius:5px; padding:.25rem .5rem; background:transparent;
    color:var(--text-3); font:inherit; font-size:.7rem; cursor:pointer;
  }
  .intervals button.active { background:var(--surface-3); color:var(--text); }
  .intervals button:disabled { opacity:.5; cursor:default; }
  .icon {
    background:none; border:0; cursor:pointer; color:var(--text-3);
    padding:.3rem; border-radius:var(--radius-sm); display:flex;
  }
  .icon:hover { background:var(--surface-2); color:var(--text); }
  .assess-btn { display:flex; align-items:center; gap:.35rem; }

  /* The price action, volume, and RSI share this canvas. Give them enough vertical separation for
     level labels and recent candles to remain legible on ordinary desktop screens. */
  .plot-frame { position:relative; width:100%; min-width:0; flex-shrink:0; }
  .plot { width:100%; height:580px; min-width:0; flex-shrink:0; }
  /* 240px matches detailCardPosition's assumed width, so the flip keeps it inside the plot. */
  .marker-detail { position:absolute; z-index:3; max-width:240px; pointer-events:none;
    padding:6px 8px; border-radius:6px; background:var(--surface-2); border:1px solid var(--border-high);
    color:var(--text); font-size:11px; line-height:1.4; box-shadow:0 4px 14px rgba(0,0,0,.25); }
  /* Above the canvas but never in the pointer's way, so hovering through it still drives the crosshair. */
  .rsi-readout { position:absolute; left:8px; z-index:2; pointer-events:none; font-size:11px;
    color:var(--text-2); font-variant-numeric:tabular-nums; }
  .rsi-readout b { color:var(--info); font-weight:600; margin-left:4px; }
  /* 24px tall to match rsiTipPosition's default; never in the pointer's way. */
  .rsi-tip { position:absolute; z-index:3; height:24px; box-sizing:border-box; display:flex; align-items:center;
    gap:6px; padding:0 8px; border-radius:6px; pointer-events:none; white-space:nowrap;
    background:var(--surface-2); border:1px solid var(--border-high); box-shadow:0 4px 14px rgba(0,0,0,.25);
    color:var(--text-2); font-size:11px; font-variant-numeric:tabular-nums; }
  .rsi-tip b { color:var(--info); font-size:13px; font-weight:700; }
  .rsi-tip-zone { font-size:10px; color:var(--info); }
  .rsi-tip-zone.overbought { color:var(--warning, #f59e0b); }
  .marker-detail-line { display:flex; align-items:baseline; gap:6px; }
  .marker-detail-dot { width:7px; height:7px; border-radius:50%; flex-shrink:0; }
  /* A fixed height rather than a vh clamp: this renders inside an iframe whose viewport is shorter
     than the browser window, so a vh-based value collapsed back to its minimum and the expand button
     gained width but almost no height. The page scrolls, so a definite 680px is the honest choice. */
  .plot.tall { height:740px; }
  .plot.loading { opacity:.5; }
  .loading-state {
    display:flex; align-items:center; justify-content:center; gap:.5rem;
    color:var(--text-3); font-size:.75rem; background:var(--surface-2); border-radius:var(--radius-sm);
  }

  .history-status {
    display:grid; grid-template-columns:minmax(0,1fr) minmax(150px,240px); align-items:center;
    gap:.35rem .8rem; padding:.55rem .65rem; border-radius:var(--radius-sm);
    border:1px solid color-mix(in srgb, var(--primary) 28%, var(--border));
    background:color-mix(in srgb, var(--primary) 7%, var(--surface-2));
    color:var(--text-2); font-size:.7rem;
  }
  .history-copy { display:flex; align-items:center; gap:.5rem; min-width:0; color:var(--primary); }
  .history-copy > div { display:flex; flex-direction:column; gap:.1rem; min-width:0; }
  .history-copy b { color:var(--text); font-size:.73rem; }
  .history-copy span, .history-status small { color:var(--text-3); line-height:1.4; }
  .history-status small { grid-column:1 / -1; }
  .history-progress { display:flex; align-items:center; gap:.45rem; }
  .history-progress progress { width:100%; height:.42rem; accent-color:var(--primary); }
  .history-progress strong { color:var(--text-2); font-size:.68rem; font-variant-numeric:tabular-nums; }
  .history-progress .fetch {
    display:inline-flex; align-items:center; gap:.25rem; white-space:nowrap;
    border:1px solid var(--border-md); background:var(--surface-2); color:var(--text-2);
    border-radius:var(--radius-sm); padding:.2rem .45rem; font:inherit; font-size:.66rem; cursor:pointer;
  }
  .history-progress .fetch:hover:not(:disabled) {
    color:var(--primary); border-color:color-mix(in srgb, var(--primary) 45%, var(--border));
  }
  .history-progress .fetch:disabled { opacity:.5; cursor:wait; }
  /* Not a warm-up in progress, so it does not borrow the primary colour that means "working on it". */
  .history-status.new-listing { border-color:var(--border-md); background:var(--surface-2); }
  .history-status.new-listing .history-copy { color:var(--text-3); }
  :global(.spinning) { animation:history-spin 1s linear infinite; }
  @keyframes history-spin { to { transform:rotate(360deg); } }

  .view-controls { display:flex; gap:.25rem; }
  .view-controls button {
    display:inline-flex; align-items:center; gap:.25rem;
    border:1px solid var(--border-md); background:var(--surface-2); color:var(--text-2);
    border-radius:999px; padding:.2rem .5rem; font:inherit; font-size:.66rem; cursor:pointer;
    text-transform:lowercase; white-space:nowrap;
  }
  .view-controls button:hover { color:var(--text); border-color:var(--border-high); }
  .view-controls button.muted { color:var(--text-3); opacity:.7; }
  .view-controls button:disabled { opacity:.4; cursor:default; }

  .msg { color:var(--text-3); font-size:.78rem; margin:0; padding:1.5rem 0; text-align:center; }
  .msg.danger { color:var(--danger); }
  .inline-error {
    margin:0; padding:.4rem .55rem; border:1px solid color-mix(in srgb, var(--danger) 30%, transparent);
    border-radius:var(--radius-sm); background:color-mix(in srgb, var(--danger) 7%, transparent);
    color:var(--danger); font-size:.7rem;
  }
  .retry {
    border:0; background:none; color:inherit; font:inherit; font-weight:600;
    text-decoration:underline; cursor:pointer; padding:.1rem .2rem;
  }

  .readout { display:flex; flex-direction:column; gap:.6rem; }
  .metrics { display:grid; grid-template-columns:repeat(auto-fit,minmax(110px,1fr)); gap:.4rem; }
  .metrics div { background:var(--surface-2); border-radius:var(--radius-sm); padding:.4rem .55rem; display:flex; flex-direction:column; gap:.15rem; }
  .metrics span { color:var(--text-3); font-size:.65rem; }
  .metrics b { color:var(--text); font-size:.75rem; overflow-wrap:anywhere; }
  .metrics b.danger { color:var(--danger); }
  .metrics small { color:var(--text-2); font-size:.64rem; overflow-wrap:anywhere; }
  .metrics small.close-note { color:var(--warning); }
  .fresh { display:flex; align-items:center; gap:.35rem; font-size:.66rem; color:var(--text-3); }
  .fresh-dot { width:6px; height:6px; border-radius:50%; flex:none; background:var(--text-3); }
  .fresh.live .fresh-dot { background:var(--success); }
  .fresh.stale { color:var(--warning); }
  .fresh.stale .fresh-dot { background:var(--warning); }
  .fresh-refresh { font:inherit; color:inherit; background:none; border:0; padding:0; text-decoration:underline; cursor:pointer; }
  .fresh-refresh:disabled { opacity:.6; cursor:default; }
  .plan .plan-basis { color:var(--text-3); }
  .plan .plan-rule { color:var(--text-3); font-style:normal; }
  .plan .rr.low { color:var(--warning); }
  .metrics small.sma { display:flex; align-items:center; gap:.3rem; }
  .metrics span.trend-head { display:flex; align-items:center; justify-content:space-between; gap:.4rem; }
  .avg-switch { display:inline-flex; border:1px solid var(--border-md); border-radius:999px; overflow:hidden; }
  .avg-switch button {
    font:inherit; font-size:.6rem; line-height:1; padding:.15rem .45rem; border:0; cursor:pointer;
    background:none; color:var(--text-3);
  }
  .avg-switch button.on { background:color-mix(in srgb, var(--primary) 22%, transparent); color:var(--text); }
  .avg-switch button:focus-visible { outline:2px solid var(--primary); outline-offset:-2px; }
  .metrics b em.relation { font-style:normal; font-weight:400; font-size:.64rem; color:var(--text-3); margin-left:.4rem; white-space:nowrap; }
  /* Drawn like the chart's own lines: SMA20 solid, SMA50 dashed. */
  .key { width:12px; flex:none; border-top:2px solid var(--primary); }
  .key.sma50 { border-top:2px dashed var(--accent); }
  .metrics div.wide { grid-column:span 2; }
  .metrics b.changes { display:grid; grid-template-columns:auto 1fr; column-gap:.4rem; }
  .changes em { font-style:normal; font-variant-numeric:tabular-nums; }
  .changes em.period { color:var(--text-3); font-weight:400; font-size:.64rem; align-self:center; }
  .changes em.up { color:var(--success); }
  .changes em.down { color:var(--danger); }
  .drop-btn small.atrs { color:var(--text-3); font-weight:400; font-size:.6rem; }
  .drop-btn small.atrs.noise { color:var(--warning); }

  .plan { display:flex; align-items:center; gap:.5rem; flex-wrap:wrap; font-size:.72rem; color:var(--text-2); }
  .plan b { color:var(--text); }
  .plan .rr { color:var(--primary); font-weight:600; }
  .arm-plan {
    display:inline-flex; align-items:center; gap:.25rem;
    background:none; border:1px solid color-mix(in srgb, var(--primary) 40%, transparent);
    border-radius:999px; color:var(--primary); cursor:pointer;
    font:inherit; font-size:.68rem; padding:.1rem .45rem;
  }
  .arm-plan:hover { background:color-mix(in srgb, var(--primary) 15%, transparent); }

  .chip { display:inline-flex; align-items:center; gap:.2rem; font-size:.63rem; padding:.1rem .4rem; border-radius:999px; border:1px solid var(--border-md); color:var(--text-3); }
  .chip.ok { color:var(--success); border-color:color-mix(in srgb, var(--success) 35%, transparent); }
  .chip.warn { color:var(--warning); border-color:color-mix(in srgb, var(--warning) 35%, transparent); }
  .chip.monitor { color:var(--info); border-color:color-mix(in srgb, var(--info) 35%, transparent); }

  .drop-guard { display:flex; align-items:center; gap:.35rem; flex-wrap:wrap; }
  .drop-guard b {
    color:var(--text-3); font-size:.65rem; text-transform:uppercase; letter-spacing:.04em;
    display:inline-flex; align-items:center; gap:.25rem; margin-right:.15rem;
  }
  .drop-btn {
    background:var(--surface-2); border:1px solid var(--border-md); border-radius:var(--radius-sm);
    color:var(--danger); font:inherit; font-size:.72rem; font-weight:600; cursor:pointer;
    padding:.22rem .45rem; display:inline-flex; align-items:baseline; gap:.3rem;
    font-variant-numeric:tabular-nums;
  }
  .drop-btn:hover { border-color:var(--danger); background:var(--surface-3); }
  .drop-btn em { color:var(--text-3); font-style:normal; font-weight:400; font-size:.66rem;
                 font-family:ui-monospace, monospace; }
  .drop-hint { color:var(--text-3); font-size:.62rem; }

  .levels { display:grid; grid-template-columns:1fr 1fr; gap:.5rem; }
  .level-row { display:flex; align-items:center; flex-wrap:wrap; gap:.25rem; }
  .level-alert { display:grid; place-items:center; color:var(--text-2); background:transparent; border:0; border-radius:var(--radius-sm); cursor:pointer; min-width:24px; min-height:24px; }
  .level-alert:hover { background:var(--surface-3); color:var(--primary); }
  @media (pointer:coarse) { .level-alert { min-width:44px; min-height:44px; } }
  .levels > div { display:flex; flex-direction:column; gap:.2rem; }
  .levels b { color:var(--text-3); font-size:.65rem; text-transform:uppercase; letter-spacing:.04em; }
  .level { font-size:.72rem; color:var(--text); font-family:ui-monospace, monospace; }
  .hint { color:var(--text-3); font-size:.6rem; font-style:normal; text-transform:none; letter-spacing:0; margin-left:.3rem; }
  button.level.armable {
    background:none; border:0; padding:.1rem .25rem; margin-left:-.25rem; text-align:left;
    cursor:pointer; border-radius:var(--radius-sm); font:inherit; font-size:.72rem;
    font-family:ui-monospace, monospace; color:var(--text); width:fit-content;
  }
  button.level.armable:hover { background:var(--surface-3); color:var(--primary); }
  .action { display:inline-flex; min-width:2.1rem; font-size:.58rem; font-weight:700; letter-spacing:.04em; }
  .action.buy { color:var(--success); }
  .action.sell { color:var(--danger); }
  .level em { color:var(--text-3); font-style:normal; font-size:.66rem; font-family:inherit; }
  .level.muted { color:var(--text-3); }

  .reasons { margin:0; padding-left:1.1rem; color:var(--text-2); font-size:.71rem; line-height:1.6; }
  .warnings p { margin:0; color:var(--warning); font-size:.69rem; display:flex; gap:.3rem; align-items:flex-start; line-height:1.5; }

  @media (max-width: 640px) {
    .chart-card { padding:.75rem; }
    header { gap:.65rem; }
    .head-actions { width:100%; gap:.35rem; }
    .intervals { max-width:100%; overflow-x:auto; }
    .intervals button { padding-inline:.42rem; }
    .plot, .plot.tall { height:clamp(300px, 88vw, 420px); }
    .metrics { grid-template-columns:repeat(auto-fit,minmax(90px,1fr)); }
    .levels { grid-template-columns:minmax(0,1fr); }
    .history-status { grid-template-columns:minmax(0,1fr); }
    .history-status small { grid-column:auto; }
  }

  @media (prefers-reduced-motion: reduce) {
    :global(.spinning) { animation:none; }
  }
</style>
