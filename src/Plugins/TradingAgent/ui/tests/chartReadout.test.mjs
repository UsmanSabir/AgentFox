import { test } from 'node:test';
import assert from 'node:assert/strict';
import {
  candleVolumeTile, closeNotes, dropInAtr, freshness, gapToAverage, planContext, planDrifted, priceChanges, signedPercent,
  trendRelation, trendWords, volumeHelp, volumeTile, weekdayOf
} from '../src/chartReadout.ts';

const NOW = Date.parse('2026-12-07T06:02:00Z');
const live = { usesLiveBar: true, interval: '1D', marketOpen: true, asOf: '2026-12-07', nowMs: NOW };

// ── Freshness ───────────────────────────────────────────────────────────────

test('live tiles say so, with their age', () => {
  const f = freshness({ ...live, retrievedAtUtc: '2026-12-07T06:01:20Z' });
  assert.equal(f.tone, 'live');
  assert.equal(f.text, "Live · today's candle is still forming · updated 40 s ago");
  assert.equal(f.refresh, false);
});

test('tiles older than two and a half minutes while open are called stale, with a refresh', () => {
  const f = freshness({ ...live, retrievedAtUtc: '2026-12-07T05:58:00Z' });
  assert.equal(f.tone, 'stale');
  assert.equal(f.text, 'Live · not updated for 4 min');
  assert.equal(f.refresh, true);
});

test('a timestamp without an offset is read as UTC, not local time', () => {
  assert.equal(freshness({ ...live, retrievedAtUtc: '2026-12-07T06:01:20' }).text,
    "Live · today's candle is still forming · updated 40 s ago");
});

test('a settled series names the close it is from', () => {
  const f = freshness({ ...live, usesLiveBar: false, marketOpen: false, asOf: '2026-12-04', retrievedAtUtc: '' });
  assert.equal(f.tone, 'settled');
  assert.equal(f.text, 'Settled · Friday 4 Dec close');
});

test('after the last close the forming bar is the final figure, and between sessions it is not', () => {
  const closed = { ...live, marketOpen: false, retrievedAtUtc: '2026-12-07T06:01:20Z' };
  assert.equal(freshness({ ...closed, liveVolumeState: 'DayComplete' }).text, "Today's final figures · market closed");
  assert.equal(freshness({ ...closed, liveVolumeState: 'OnPace' }).text,
    "Market closed for now · today's candle is still forming");
});

test('an intraday series talks about its last candle, not today\'s', () => {
  assert.match(freshness({ ...live, interval: '15m', retrievedAtUtc: '2026-12-07T06:01:55Z' }).text,
    /^Live · the last candle is still forming · updated just now$/);
});

// ── Volume ──────────────────────────────────────────────────────────────────

test('on pace: so far, the projection, and the fair ratio against the settled average', () => {
  assert.deepEqual(volumeTile({ soFar: 55_000, settledAverage: 200_000, projected: 220_000, ratio: 1.1, state: 'OnPace' }),
    { main: '55,000 so far', sub: 'on pace for 220K · 1.1× the 200K average' });
});

test('too early: no ratio, and it says so', () => {
  assert.deepEqual(volumeTile({ soFar: 30_000, settledAverage: 200_000, projected: null, ratio: null, state: 'TooEarly' }),
    { main: '30,000 so far', sub: 'too early to tell' });
});

test('day complete: the whole day against the average', () => {
  assert.deepEqual(volumeTile({ soFar: 340_000, settledAverage: 200_000, projected: 340_000, ratio: 1.7, state: 'DayComplete' }),
    { main: '340,000', sub: '1.7× the 200K average' });
});

test('unknown progress: the figure only, no ratio invented', () => {
  assert.deepEqual(volumeTile({ soFar: 90_000, settledAverage: 200_000, projected: null, ratio: null, state: 'Unknown' }),
    { main: '90,000 so far', sub: null });
});

// ── Close notes ─────────────────────────────────────────────────────────────

const thresholds = { rsiOversold: 35, rsiOverbought: 70 };
const close = { asOf: '2026-12-04', zone: 'AtSupport', trend: 'pulling back (price < SMA20, SMA20 > SMA50)', rsi14: 64.8 };

test('nothing is said when the forming candle has not changed any meaning', () => {
  assert.deepEqual(closeNotes({ thresholds, rsi: 66.1, zone: 'AtSupport',
    trend: 'pulling back (price < SMA20, SMA20 > SMA50)', atLastClose: close }), {});
});

test('an RSI that crossed a band today says where it was at the close', () => {
  assert.equal(closeNotes({ thresholds, rsi: 71.4, zone: 'AtSupport', trend: close.trend, atLastClose: close }).rsi,
    "was 64.80 at Friday's close · crossed 70 today");
  assert.equal(closeNotes({ thresholds, rsi: 50, zone: 'AtSupport', trend: close.trend,
    atLastClose: { ...close, rsi14: 72.3 } }).rsi, "was 72.30 at Friday's close · back under 70 today");
});

test('a changed trend or zone names the close reading in short words', () => {
  const notes = closeNotes({ thresholds, rsi: 60, zone: 'MidRange',
    trend: 'uptrend (price > SMA20 > SMA50)', atLastClose: close });
  assert.equal(notes.trend, "at Friday's close: pulling back");
  assert.equal(notes.zone, "at Friday's close: AtSupport");
});

test('no close reading, no notes', () => {
  assert.deepEqual(closeNotes({ thresholds, rsi: 71, zone: 'AtSupport', trend: null, atLastClose: null }), {});
});

// ── Plan drift and dates ────────────────────────────────────────────────────

test('the plan is out of date once the live price is a quarter ATR from its price', () => {
  assert.equal(planDrifted(218.6, 217.5, 4), true);
  assert.equal(planDrifted(218.6, 219.7, 4), true);
  assert.equal(planDrifted(218.6, 217.7, 4), false);
  assert.equal(planDrifted(218.6, null, 4), false);
  assert.equal(planDrifted(218.6, 210, null), false);
});

test('a session date names its weekday without a time-zone shift', () => {
  assert.equal(weekdayOf('2026-12-04'), 'Friday');
});

// ── Context for the decision ────────────────────────────────────────────────

test('signed percentages use a real minus sign and no sign for zero', () => {
  assert.equal(signedPercent(1.6), '+1.6%');
  assert.equal(signedPercent(-4.24), '−4.2%');
  assert.equal(signedPercent(0.01), '0%');
});

test('trend words drop the bracketed SMA relation, which the tile shows as numbers', () => {
  assert.equal(trendWords('uptrend (price > SMA20 > SMA50)'), 'uptrend');
  assert.equal(trendWords('above SMA20'), 'above SMA20');
});

test('the trend bracket reads as one chain', () => {
  assert.equal(trendRelation('pulling back (price < SMA20, SMA20 > SMA50)'), 'price < SMA20 > SMA50');
  assert.equal(trendRelation('recovering (price > SMA20, SMA20 < SMA50)'), 'price > SMA20 < SMA50');
  assert.equal(trendRelation('uptrend (price > SMA20 > SMA50)'), 'price > SMA20 > SMA50');
  assert.equal(trendRelation('downtrend (price < SMA20 < SMA50)'), 'price < SMA20 < SMA50');
  assert.equal(trendRelation('above SMA20'), null);
});

test('distance from an average is measured against the average', () => {
  assert.equal(gapToAverage(102, 100), 2);
  assert.equal(gapToAverage(98, 100), -2);
  assert.equal(gapToAverage(100, null), null);
});

const closes = (n, isLiveLast) => Array.from({ length: n }, (_, i) => ({
  close: 100 + i, isLive: isLiveLast && i === n - 1
}));

test('changes over 1, 5 and 20 sessions run from the live price while today forms', () => {
  const c = priceChanges(closes(21, true), 121);
  assert.deepEqual(c.map(x => x.label), ['1D', '5D', '20D']);
  assert.deepEqual(c.map(x => x.percent), [1.7, 5.2, 21]);
});

test('a settled last candle is measured as it closed, whatever the quote says', () => {
  assert.equal(priceChanges(closes(21, false), 999)[0].percent, 0.8);
});

test('a lookback the history cannot reach is unknown, not shortened', () => {
  const c = priceChanges(closes(10, false), null);
  assert.equal(c[1].percent, 4.8);
  assert.equal(c[2].percent, null);
});

test('the plan names its stop rule', () => {
  const ctx = planContext({ entry: 200, stop: 196, target: 210, rewardRisk: 2.5, stopAtrMultiple: 1 });
  assert.equal(ctx.stopRule, '1 ATR below entry');
  assert.equal(ctx.rewardLow, false);
  assert.equal(ctx.twoToOne, null);
});

test('under 2:1 the plan says what 2:1 would need', () => {
  const ctx = planContext({ entry: 200, stop: 196, target: 206, rewardRisk: 1.5, stopAtrMultiple: 1 });
  assert.equal(ctx.rewardLow, true);
  assert.equal(ctx.twoToOne, 208);
});

test('no stop rule without a stop, or from a server that does not send one', () => {
  assert.equal(planContext({ entry: 200, stop: null, target: 206, rewardRisk: null, stopAtrMultiple: 1 }).stopRule, null);
  assert.equal(planContext({ entry: 200, stop: 196, target: 206, rewardRisk: 1.5 }).stopRule, null);
});

test('a drop is sized in daily ATRs', () => {
  assert.equal(dropInAtr(2, 220, 4.4), 1);
  assert.equal(dropInAtr(2, 200, 5), 0.8);
  assert.equal(dropInAtr(2, 200, null), null);
});

// ── Volume tooltip ──────────────────────────────────────────────────────────

test('an intraday tile names the candle, its average, and that a forming one is partial', () => {
  const text = volumeHelp({ interval: '60m', lastIsLive: true, live: null, averageVolume: 129000 });
  assert.match(text, /latest hour candle/);
  assert.match(text, /last 30 hour candles \(129K shares\)/);
  assert.match(text, /still trading/);
  assert.match(text, /so far/);
  assert.doesNotMatch(volumeHelp({ interval: '60m', lastIsLive: false, live: null, averageVolume: 129000 }), /still trading/);
});

test('a forming daily bar is explained as paced against whole sessions', () => {
  const text = volumeHelp({ interval: '1D', lastIsLive: true, live: { settledAverage: 2_500_000, state: 'OnPace' }, averageVolume: 2_400_000 });
  assert.match(text, /today so far/);
  assert.match(text, /30 whole sessions \(2\.5M shares\)/);
  assert.match(volumeHelp({ interval: '1D', lastIsLive: true, live: { settledAverage: null, state: 'TooEarly' }, averageVolume: null }), /too early/);
});

test('a settled daily bar reads as the last session against 30 sessions', () => {
  assert.match(volumeHelp({ interval: '1D', lastIsLive: false, live: null, averageVolume: 1000 }), /^Shares traded in the last session/);
});

test('a candle still trading shows its volume so far and no multiple', () => {
  assert.equal(candleVolumeTile(2580, 0.02, true), '2,580 so far');
  assert.equal(candleVolumeTile(2580, 0.8, false), '2,580 · 0.8×');
  assert.equal(candleVolumeTile(2580, null, false), '2,580');
});
