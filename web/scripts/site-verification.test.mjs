// node:test for site-verification.mjs (#683): the build output carries the Search Console file only when public/
// has it, unchanged; and index.html's canonical link (#684), which a crawler without script reads as-is.
import { mkdirSync, mkdtempSync, readFileSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { spawnSync } from 'node:child_process';
import { after, test } from 'node:test';
import assert from 'node:assert/strict';
import { VERIFICATION_NAME, checkVerification, expectedContent, verificationFiles } from './site-verification.mjs';

const script = join(import.meta.dirname, 'site-verification.mjs');
const dirs = [];
after(() => dirs.forEach((d) => rmSync(d, { recursive: true, force: true })));

// A made-up token for the tests only; Leo's real one comes from Search Console.
const NAME = 'google0123456789abcdef.html';
const LINE = `google-site-verification: ${NAME}\n`;

/** A temp workspace: public/ and out/ with the given files ({} = an empty dir, null = no dir at all). */
function workspace(pub, out) {
  const root = mkdtempSync(join(tmpdir(), 'site-verification-'));
  dirs.push(root);
  for (const [dir, files] of [['public', pub], ['out', out]]) {
    if (files === null) continue;
    mkdirSync(join(root, dir));
    for (const [name, content] of Object.entries(files)) writeFileSync(join(root, dir, name), content);
  }
  return { pub: join(root, 'public'), out: join(root, 'out') };
}

const run = (ws) => spawnSync(process.execPath, [script, ws.pub, ws.out], { encoding: 'utf8' });

test('no input: nothing published, the build passes', () => {
  const ws = workspace({ 'favicon.ico': 'x' }, { 'index.html': '<html></html>', 'favicon.ico': 'x' });
  assert.deepEqual(checkVerification(ws.pub, ws.out), []);
  const r = run(ws);
  assert.equal(r.status, 0, r.stderr);
  assert.match(r.stdout, /no Search Console file/);
});

test('input set: the build output carries the same file', () => {
  const ws = workspace({ [NAME]: LINE }, { 'index.html': '<html></html>', [NAME]: LINE });
  assert.deepEqual(checkVerification(ws.pub, ws.out), []);
  const r = run(ws);
  assert.equal(r.status, 0, r.stderr);
  assert.match(r.stdout, new RegExp(`publishing ${NAME}`));
});

test('input set but missing from the build output fails', () => {
  const ws = workspace({ [NAME]: LINE }, { 'index.html': '<html></html>' });
  const r = run(ws);
  assert.equal(r.status, 1);
  assert.match(r.stderr, /missing from the build output/);
});

test('a build output that changed the file fails', () => {
  const ws = workspace({ [NAME]: LINE }, { [NAME]: `${LINE}<script></script>` });
  assert.deepEqual(checkVerification(ws.pub, ws.out), [`${NAME}: the build output differs from public/`]);
});

test('a verification file in the output that public/ lacks fails (and so does a missing output dir)', () => {
  const stray = workspace({}, { [NAME]: LINE });
  assert.deepEqual(checkVerification(stray.pub, stray.out), [`${NAME}: in the build output but not in public/`]);
  const noOut = workspace({ [NAME]: LINE }, null);
  assert.deepEqual(checkVerification(noOut.pub, noOut.out), [`${NAME}: in public/ but missing from the build output`]);
});

test('a file whose content is not the line Search Console offers fails', () => {
  const ws = workspace({ [NAME]: 'google-site-verification: google-other.html' }, { [NAME]: 'google-site-verification: google-other.html' });
  const findings = checkVerification(ws.pub, ws.out);
  assert.equal(findings.length, 1);
  assert.match(findings[0], /expected the single line "google-site-verification: google0123456789abcdef\.html"/);
});

test('only top-level google<token>.html files count', () => {
  const ws = workspace({ [NAME]: LINE, 'google.html': 'x', 'notgoogle1.html': 'x', 'google1.htm': 'x', 'googleA1.html': 'x' }, {});
  mkdirSync(join(ws.pub, 'google99.html'));
  assert.deepEqual(verificationFiles(ws.pub), [NAME]);
  assert.deepEqual(verificationFiles(join(ws.pub, 'nope')), []);
  assert.ok(VERIFICATION_NAME.test(NAME));
  assert.equal(expectedContent(NAME), LINE.trim());
});

test('the repo as committed passes: public/ and a fresh copy of it agree', () => {
  const pub = join(import.meta.dirname, '..', 'public');
  assert.deepEqual(checkVerification(pub, pub), []);
});

test('index.html names the Pages root as canonical (#684)', () => {
  const html = readFileSync(join(import.meta.dirname, '..', 'src', 'index.html'), 'utf8');
  const links = html.match(/<link\b[^>]*rel="canonical"[^>]*>/g) ?? [];
  assert.deepEqual(links, ['<link rel="canonical" href="https://llevintza.github.io/credit-desk-analytics/">']);
});
