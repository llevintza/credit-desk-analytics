#!/usr/bin/env node
// ADR-0040: how many Dependabot PRs one dependency update cost us, and how many the proposed setup would cost.
// Reads a snapshot of Dependabot's PRs (no network; refresh it with the gh command in ADR-0040) and replays every
// PR under three configurations:
//   actual       what Dependabot really opened (one PR = one PR).
//   proposed     Central Package Management (one Directory.Packages.props, so one NuGet update is one edit and one
//                dependency entry) plus the family groups in .github/dependabot.yml (PROPOSED_GROUPS below) and its
//                ignore rules (PROPOSED_IGNORE_MAJORS). Updates of one family, or one package, in one ecosystem
//                directory in one weekly run become one PR.
//   + catch-all  proposed, plus one minor+patch catch-all group per ecosystem directory (option a+, not chosen).
// GitHub Actions and Docker PRs are counted as they are: nothing here changes them.
//
//   node perf/dependabot-pr-count.mjs perf/evidence/dependabot-prs-2026-12-03.json --since 2026-10-22
import { readFileSync } from 'node:fs';

// Mirrors .github/dependabot.yml after ADR-0040, in file order: the first matching group wins, as in Dependabot.
export const PROPOSED_GROUPS = {
  nuget: [
    ['dotnet-platform', ['Microsoft.AspNetCore.*', 'Microsoft.EntityFrameworkCore*', 'Microsoft.Extensions.*', 'System.*', 'dotnet-ef']],
    ['npgsql', ['Npgsql', 'Npgsql.*']],
    ['opentelemetry', ['OpenTelemetry', 'OpenTelemetry.*']],
    ['testcontainers', ['Testcontainers', 'Testcontainers.*']],
  ],
  'npm/web': [
    ['angular', ['@angular/*', '@angular-devkit/*', '@schematics/angular', 'angular-eslint', '@angular-eslint/*']],
    ['ag-grid', ['ag-grid-*']],
    ['vitest', ['vitest', '@vitest/*']],
  ],
};

// Majors that the proposed ignore list holds back (the existing rules plus Npgsql.OpenTelemetry).
export const PROPOSED_IGNORE_MAJORS = {
  nuget: ['Microsoft.AspNetCore.*', 'Microsoft.EntityFrameworkCore*', 'Microsoft.Extensions.*', 'System.*', 'dotnet-ef', 'Npgsql', 'Npgsql.EntityFrameworkCore.PostgreSQL', 'Npgsql.OpenTelemetry'],
  'npm/web': ['typescript'],
};

const glob = (pattern) => new RegExp(`^${pattern.replace(/[.+?^${}()|[\]\\]/g, '\\$&').replace(/\*/g, '.*')}$`);
const matches = (name, patterns) => patterns.some((p) => glob(p).test(name));

/** Monday (UTC) of the week the PR was opened: Dependabot runs weekly, so one run = one week. */
export const weekOf = (iso) => {
  const d = new Date(iso);
  d.setUTCDate(d.getUTCDate() - ((d.getUTCDay() + 6) % 7));
  return d.toISOString().slice(0, 10);
};

/** Semver bump between two versions; `digest` for image digests and other non-numeric versions. */
export const updateType = (from, to) => {
  const parts = (v) => v?.replace(/^v/, '').split(/[.-]/).map(Number);
  const [a, b] = [parts(from), parts(to)];
  if (!a || !b || Number.isNaN(a[0]) || Number.isNaN(b[0])) return 'digest';
  if (a[0] !== b[0]) return 'major';
  return a[1] !== b[1] ? 'minor' : 'patch';
};

/** Ecosystem directory (`nuget`, `npm/web`, ...) and the dependencies a PR updates, from its branch and title. */
export const parse = (pr) => {
  const [, eco, dir] = pr.headRefName.split('/');
  const scope = eco === 'npm_and_yarn' ? `npm/${dir}` : eco;
  const title = pr.title.replace(/^\[workflows\]\s*/, '').replace(/^[a-z-]+(\([^)]*\))?:\s*/i, '');
  const group = /^bump the (\S+) group/i.exec(title);
  if (group) return { scope, group: group[1], deps: [] };
  const single = /^bump (\S+) from (\S+) to (\S+)/i.exec(title);
  if (single) return { scope, deps: [{ name: single[1], type: updateType(single[2], single[3]) }] };
  const multi = /^bump (\S+) and (\S+)$/i.exec(title);
  if (multi) return { scope, deps: [multi[1], multi[2]].map((name) => ({ name, type: 'minor' })) };
  throw new Error(`#${pr.number}: unrecognised title "${pr.title}"`);
};

/** The PRs one Dependabot PR becomes under a configuration: a list of keys, empty when an ignore rule holds it back. */
export const keysFor = (pr, { catchAll = false } = {}) => {
  if (!/^dependabot\/(nuget|npm_and_yarn)\//.test(pr.headRefName)) return [`#${pr.number}`];
  const { scope, group, deps } = parse(pr);
  const week = weekOf(pr.createdAt);
  const groups = PROPOSED_GROUPS[scope];
  if (group) return [`${scope} ${week} ${catchAll ? 'catch-all' : group}`];
  const keys = deps
    .filter((d) => !(d.type === 'major' && matches(d.name, PROPOSED_IGNORE_MAJORS[scope] ?? [])))
    .map((d) => {
      if (catchAll && d.type !== 'major') return `${scope} ${week} catch-all`;
      const hit = (groups ?? []).find(([, patterns]) => matches(d.name, patterns));
      return `${scope} ${week} ${hit ? hit[0] : d.name}`;
    });
  return [...new Set(keys)];
};

/** Replays the PRs: per update (key) the actual PR numbers, and totals per configuration. */
export const replay = (prs) => {
  const updates = new Map();
  const held = [];
  for (const pr of prs) {
    const keys = keysFor(pr);
    if (keys.length === 0) held.push(pr.number);
    for (const key of keys) updates.set(key, [...(updates.get(key) ?? []), pr.number]);
  }
  const catchAll = new Set(prs.flatMap((pr) => keysFor(pr, { catchAll: true })));
  return { updates, held, totals: { actual: prs.length, proposed: updates.size, catchAll: catchAll.size } };
};

if (import.meta.url === `file://${process.argv[1]}`) {
  const file = process.argv[2];
  const at = process.argv.indexOf('--since');
  const since = at > 0 ? process.argv[at + 1] : '0000';
  if (!file) throw new Error('usage: node perf/dependabot-pr-count.mjs <snapshot.json> [--since YYYY-MM-DD]');
  const prs = JSON.parse(readFileSync(file, 'utf8')).filter((pr) => pr.createdAt >= since);
  const { updates, held, totals } = replay(prs);
  const byScope = {};
  for (const pr of prs) {
    const [, eco, dir] = pr.headRefName.split('/');
    const s = (byScope[eco === 'npm_and_yarn' ? `npm/${dir}` : eco] ??= { actual: 0, proposed: new Set(), catchAll: new Set() });
    s.actual += 1;
    keysFor(pr).forEach((k) => s.proposed.add(k));
    keysFor(pr, { catchAll: true }).forEach((k) => s.catchAll.add(k));
  }
  console.log(`Dependabot PRs opened since ${since}: ${prs.length} (snapshot ${file})\n`);
  console.log('Updates that cost more than one PR (week, ecosystem, group or package: actual PRs -> proposed):');
  for (const [key, numbers] of [...updates].sort(([a], [b]) => a.localeCompare(b))) {
    if (numbers.length > 1) console.log(`  ${key.padEnd(44)} ${String(numbers.length).padStart(2)} -> 1   #${numbers.join(' #')}`);
  }
  console.log(`\nHeld back by a proposed ignore rule (major): ${held.length ? `#${held.join(' #')}` : 'none'}`);
  console.log('\nPer ecosystem directory        actual  proposed  +catch-all');
  for (const [scope, s] of Object.entries(byScope).sort()) {
    console.log(`  ${scope.padEnd(28)} ${String(s.actual).padStart(6)}  ${String(s.proposed.size).padStart(8)}  ${String(s.catchAll.size).padStart(10)}`);
  }
  console.log(`  ${'total'.padEnd(28)} ${String(totals.actual).padStart(6)}  ${String(totals.proposed).padStart(8)}  ${String(totals.catchAll).padStart(10)}`);
}
