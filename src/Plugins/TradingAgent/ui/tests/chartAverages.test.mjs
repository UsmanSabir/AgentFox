import { test } from 'node:test';
import assert from 'node:assert/strict';
import { averagesView, chartAveragesKey, readAverageKind, writeAverageKind } from '../src/chartAverages.ts';

const DAY = 24 * 60 * 60 * 1000;
const NOW = Date.parse('2026-12-08T07:00:00Z');

function memoryStorage() {
  const map = new Map();
  return {
    getItem: k => map.has(k) ? map.get(k) : null,
    setItem: (k, v) => map.set(k, String(v)),
    removeItem: k => map.delete(k),
    has: k => map.has(k)
  };
}

test('EMA is remembered for 180 days and SMA stores nothing', () => {
  const s = memoryStorage();
  assert.equal(readAverageKind(s, NOW), 'sma');
  writeAverageKind(s, 'ema', NOW);
  assert.equal(readAverageKind(s, NOW + 179 * DAY), 'ema');
  assert.equal(readAverageKind(s, NOW + 181 * DAY), 'sma');
  assert.equal(s.has(chartAveragesKey), false, 'an expired record is removed on read');

  writeAverageKind(s, 'ema', NOW);
  writeAverageKind(s, 'sma', NOW);
  assert.equal(s.has(chartAveragesKey), false, 'choosing the default removes the record');
});

test('an invalid or far-future record is removed', () => {
  for (const raw of ['not json', '{"kind":"wma","expiresAt":1}', JSON.stringify({ kind: 'ema', expiresAt: NOW + 400 * DAY })]) {
    const s = memoryStorage();
    s.setItem(chartAveragesKey, raw);
    assert.equal(readAverageKind(s, NOW), 'sma');
    assert.equal(s.has(chartAveragesKey), false);
  }
  assert.equal(readAverageKind(null, NOW), 'sma');
});

test('the card shows the chosen averages, falling back to SMA without EMAs', () => {
  const snap = {
    trend: 'pulling back (price < SMA20, SMA20 > SMA50)', sma20: 15.23, sma50: 15.2,
    ema20: 15.21, ema50: 15.26, emaTrend: 'downtrend (price < EMA20 < EMA50)'
  };
  assert.deepEqual(averagesView(snap, 'ema'),
    { kind: 'ema', label: 'EMA', trend: 'downtrend (price < EMA20 < EMA50)', fast: 15.21, slow: 15.26 });
  assert.equal(averagesView(snap, 'sma').trend, snap.trend);
  assert.equal(averagesView({ ...snap, ema20: null }, 'ema').kind, 'sma');
  assert.equal(averagesView({ trend: null, sma20: 1, sma50: 2 }, 'ema').label, 'SMA', 'an older server sends no EMA');
});
