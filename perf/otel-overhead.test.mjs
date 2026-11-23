// node --test perf/otel-overhead.test.mjs
import { test } from 'node:test';
import assert from 'node:assert/strict';
import { parseArgs, startSink, summarize } from './otel-overhead.mjs';

test('summarize: min, median and max, odd and even counts', () => {
  assert.deepEqual(summarize([30, 10, 20]), { min: 10, median: 20, max: 30, n: 3 });
  assert.deepEqual(summarize([40, 10, 20, 30]), { min: 10, median: 25, max: 40, n: 4 });
  assert.throws(() => summarize([]), /no samples/);
});

test('parseArgs: pairs, bare flags and a stray value', () => {
  assert.deepEqual(parseArgs(['startup', '--dll', 'a.dll', '--otlp', '--runs', '3']),
    { mode: 'startup', dll: 'a.dll', otlp: true, runs: '3' });
  assert.deepEqual(parseArgs(['sink']), { mode: 'sink' });
  assert.throws(() => parseArgs(['startup', 'a.dll']), /unexpected argument/);
});

test('sink: counts bytes and requests per signal path and serves the totals', async () => {
  const sink = await startSink();
  try {
    const base = `http://127.0.0.1:${sink.port}`;
    const posted = await fetch(`${base}/v1/traces`, { method: 'POST', body: new Uint8Array(100) });
    assert.equal(posted.status, 200);
    await fetch(`${base}/v1/traces`, { method: 'POST', body: new Uint8Array(20) });
    await fetch(`${base}/v1/logs`, { method: 'POST', body: new Uint8Array(7) });
    const stats = await (await fetch(`${base}/stats`)).json();
    assert.deepEqual(stats, { '/v1/traces': { requests: 2, bytes: 120 }, '/v1/logs': { requests: 1, bytes: 7 } });
    assert.deepEqual(sink.stats(), stats);
  } finally {
    await sink.close();
  }
});
