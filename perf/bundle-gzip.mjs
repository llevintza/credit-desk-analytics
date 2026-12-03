#!/usr/bin/env node
// #697 (ADR-0037 "Frontend"): gzip -9 sizes of a built SPA, the initial files index.html loads and each lazy chunk,
// next to web/scripts/bundle-budget.mjs's Brotli q1 measure. Reads files only; no server.
//   cd web && npm run build && node ../perf/bundle-gzip.mjs dist/web/browser
//   cd web && RUM_COLLECTOR_URL=http://localhost:4697/collect npm run build && node ../perf/bundle-gzip.mjs dist/web/browser
import { readFileSync, readdirSync } from 'node:fs';
import { join } from 'node:path';
import { gzipSync } from 'node:zlib';

const dir = process.argv[2] ?? 'web/dist/web/browser';
const html = readFileSync(join(dir, 'index.html'), 'utf8');
const initial = [...html.matchAll(/(?:src|href)="([^"]+\.(?:js|css))"/g)].map((m) => m[1]);
const gz = (f) => gzipSync(readFileSync(join(dir, f)), { level: 9 }).length;
const kb = (n) => `${(n / 1024).toFixed(1)} KB`;

let total = 0;
for (const f of initial) {
  const n = gz(f);
  total += n;
  console.log(`initial ${f} ${n}`);
}
console.log(`initial total gzip ${total} B (${kb(total)})`);
let lazy = 0;
for (const f of readdirSync(dir).filter((f) => f.endsWith('.js') && !initial.includes(f))) {
  const n = gz(f);
  lazy += n;
  console.log(`lazy ${f} ${n}`);
}
console.log(`lazy total gzip ${lazy} B (${kb(lazy)})`);
