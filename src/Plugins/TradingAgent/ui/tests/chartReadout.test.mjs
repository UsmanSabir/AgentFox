import { test } from 'node:test';
import assert from 'node:assert/strict';
import { closeNotes, freshness, planDrifted, volumeTile, weekdayOf } from '../src/chartReadout.ts';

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
