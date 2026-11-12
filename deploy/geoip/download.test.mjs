// Tests for the build-time DB-IP download (#658): stubbed fetch only, never DB-IP itself.
// Run: node --test --experimental-test-coverage deploy/geoip/download.test.mjs
import assert from 'node:assert/strict';
import { mkdtemp, readFile, rm, stat } from 'node:fs/promises';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { after, before, test } from 'node:test';
import { download, main, TIMEOUT_MS } from './download.mjs';

let dir;
before(async () => { dir = await mkdtemp(join(tmpdir(), 'geoip-dl-')); });
after(async () => { await rm(dir, { recursive: true, force: true }); });

const URL_ = 'https://download.example/free/dbip-country-lite-2026-11.mmdb.gz';
const ok = (body) => async () => new Response(body, { status: 200 });
const exists = (p) => stat(p).then(() => true, () => false);

test('writes the body and resolves true on 200', async () => {
  const out = join(dir, 'ok.gz');
  const logs = [];
  let seen;
  const fetchImpl = async (url, init) => { seen = { url, init }; return new Response(new Uint8Array([1, 2, 3]), { status: 200 }); };
  assert.equal(await download(URL_, out, { fetchImpl, log: (m) => logs.push(m) }), true);
  assert.deepEqual([...await readFile(out)], [1, 2, 3]);
  assert.equal(seen.url, URL_);
  assert.ok(seen.init.signal instanceof AbortSignal, 'the request has a timeout signal');
  assert.deepEqual(logs, []);
});

test('a 404 (a rotted pin) writes nothing, logs the status and resolves false', async () => {
  const out = join(dir, 'gone.gz');
  const logs = [];
  const fetchImpl = async () => new Response('Not Found', { status: 404 });
  assert.equal(await download(URL_, out, { fetchImpl, log: (m) => logs.push(m) }), false);
  assert.equal(await exists(out), false);
  assert.match(logs.join('\n'), /HTTP 404/);
});

test('a network error or timeout writes nothing and resolves false', async () => {
  for (const err of [new TypeError('fetch failed'), new DOMException('timed out', 'TimeoutError')]) {
    const out = join(dir, `err-${err.name}.gz`);
    const logs = [];
    const fetchImpl = async () => { throw err; };
    assert.equal(await download(URL_, out, { fetchImpl, log: (m) => logs.push(m) }), false);
    assert.equal(await exists(out), false);
    assert.match(logs[0], new RegExp(err.name));
  }
});

test('a thrown non-Error value is still reported, not rethrown', async () => {
  const logs = [];
  const fetchImpl = async () => { throw 'boom'; }; // eslint-disable-line no-throw-literal
  assert.equal(await download(URL_, join(dir, 'odd.gz'), { fetchImpl, log: (m) => logs.push(m) }), false);
  assert.match(logs[0], /Error: boom/);
});

test('an empty 200 body counts as unavailable', async () => {
  const out = join(dir, 'empty.gz');
  const logs = [];
  assert.equal(await download(URL_, out, { fetchImpl: ok(new Uint8Array()), log: (m) => logs.push(m) }), false);
  assert.equal(await exists(out), false);
  assert.match(logs[0], /empty body/);
});

test('a local write failure is a build error: it rejects and leaves no file', async () => {
  const out = join(dir, 'no-such-dir', 'x.gz');
  await assert.rejects(download(URL_, out, { fetchImpl: ok(new Uint8Array([9])), log: () => {} }), { code: 'ENOENT' });
  assert.equal(await exists(out), false);
});

test('main: usage error without both arguments, 0 otherwise (also when unavailable)', async () => {
  const logs = [];
  assert.equal(await main([URL_], { log: (m) => logs.push(m) }), 64);
  assert.match(logs[0], /usage/);
  const fetchImpl = async () => new Response('', { status: 404 });
  assert.equal(await main([URL_, join(dir, 'm.gz')], { fetchImpl, log: () => {} }), 0);
  assert.equal(await main([URL_, join(dir, 'm2.gz')], { fetchImpl: ok(new Uint8Array([7])), log: () => {} }), 0);
  assert.equal(await exists(join(dir, 'm2.gz')), true);
});

test('the default timeout is two minutes', () => {
  assert.equal(TIMEOUT_MS, 120_000);
});
