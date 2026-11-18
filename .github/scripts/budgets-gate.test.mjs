import { test } from "node:test";
import assert from "node:assert/strict";
import { mkdtempSync, readFileSync, symlinkSync, writeFileSync } from "node:fs";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { fileURLToPath, pathToFileURL } from "node:url";
import { spawnSync } from "node:child_process";
import { ARMS, FAST_HIT_P95_MS, RELATIVE, SCENARIOS, evaluate, isEntry, main, p95, readRounds, render } from "./budgets-gate.mjs";

// #706 (ADR-0039): the same-runner A/B gate. The fixture is a real handleSummary `metrics` object
// (k6-summary.test.mjs uses the same one); each round here sets the three p95s it needs.
const root = new URL("../../", import.meta.url);
const METRICS = JSON.parse(readFileSync(new URL(".github/scripts/fixtures/k6-handle-summary-metrics.json", root), "utf8"));
const POSITIONS = readFileSync(new URL("perf/positions.js", root), "utf8");
const SCRIPT = new URL("./budgets-gate.mjs", import.meta.url).pathname;

const [RISK, HIT, ALL] = SCENARIOS.map((s) => s.key);
/** One round's summary with the given p95s (ms) and check counts. */
function summary({ risk, hit, all }, checks = { passes: 1000, fails: 0 }) {
  const m = structuredClone(METRICS);
  m[RISK].values["p(95)"] = risk;
  m[HIT].values["p(95)"] = hit;
  m[ALL].values["p(95)"] = all;
  m.checks.values = { ...m.checks.values, ...checks };
  return { metrics: m };
}
const round = (n, arm, p, extra = {}) => ({ n, arm, rc: 0, summary: summary(p), error: null, ...extra });
/** ABBA rounds with the same numbers per arm. */
const abba = (mainP, headP) => [round(1, "main", mainP), round(2, "head", headP), round(3, "head", headP), round(4, "main", mainP)];

const FAST_MAIN = { risk: 60, hit: 1.5, all: 130 };
const SLOW_MAIN = { risk: 130, hit: 2.9, all: 265 };

test("the budgets agree with README §10 and perf/positions.js thresholds; nothing loosened", () => {
  assert.deepEqual(SCENARIOS.map((s) => [s.key, s.budgetMs]), [[RISK, 150], [HIT, 15], [ALL, 150]]);
  assert.match(POSITIONS, /'http_req_duration\{scenario:miss\}': \['p\(95\)<150'\]/);
  assert.match(POSITIONS, /'http_req_duration\{scenario:hit\}': \['p\(95\)<15'\]/);
  assert.match(POSITIONS, /all_miss: \['p\(95\)<150'\]/);
  assert.match(POSITIONS, /checks: \['rate==1\.0'\]/);
  assert.deepEqual({ ...RELATIVE }, { factor: 1.15, slackMs: 10 });
  assert.equal(FAST_HIT_P95_MS, 2.0);
  assert.deepEqual([...ARMS], ["main", "head"]);
  assert.ok(Object.isFrozen(SCENARIOS) && SCENARIOS.every(Object.isFrozen) && Object.isFrozen(RELATIVE));
});

test("p95 reads a finite number or null", () => {
  assert.equal(p95(summary(FAST_MAIN), ALL), 130);
  assert.equal(p95(null, ALL), null);
  assert.equal(p95({ metrics: {} }, ALL), null);
  assert.equal(p95({ metrics: { [ALL]: { values: { "p(95)": "130" } } } }, ALL), null);
  assert.equal(p95({ metrics: { [ALL]: { values: { "p(95)": NaN } } } }, ALL), null);
});

test("fast runner, unchanged code: passes with no warnings", () => {
  const r = evaluate(abba(FAST_MAIN, { risk: 62, hit: 1.6, all: 136 }));
  assert.equal(r.runner, "fast");
  assert.deepEqual(r.failures, []);
  assert.deepEqual(r.warnings, []);
  assert.equal(r.ok, true);
  assert.equal(r.arms.main[ALL], 130);
});

test("slow runner, unchanged code (#706 band, main itself over 150 ms): passes, budgets reported inconclusive", () => {
  const r = evaluate(abba(SLOW_MAIN, { risk: 128, hit: 3.0, all: 270 }));
  assert.equal(r.runner, "slow");
  assert.equal(r.ok, true, r.failures.join("\n"));
  // All MISS over 150 on both arms: one warning each; Risk MISS stays under budget.
  assert.deepEqual(r.warnings, [
    "MISS, All preset, whole book: head arm p95 270 ms is over the 150 ms budget, inconclusive on a slow-class runner (main HIT p95 2.9 ms, fast below 2 ms)",
    "MISS, All preset, whole book: main arm p95 265 ms is over the 150 ms budget, inconclusive on a slow-class runner",
  ]);
});

test("the deliberately slowed head fails on a slow runner (relative bound) and on a fast one", () => {
  // +40 ms per MISS request, the local slowed-fixture run in ADR-0039.
  const slow = evaluate(abba(SLOW_MAIN, { risk: 170, hit: 3.0, all: 305 }));
  assert.equal(slow.ok, false);
  assert.ok(slow.failures.some((f) => /MISS, Risk preset.*head p95 170 ms is over main 130 ms x 1\.15 \+ 10 = 159\.5 ms/.test(f)), slow.failures.join("\n"));
  assert.ok(slow.failures.some((f) => /MISS, All preset.*head p95 305 ms is over main 265 ms x 1\.15 \+ 10 = 314\.8 ms/.test(f)) === false);
  const fast = evaluate(abba(FAST_MAIN, { risk: 100, hit: 1.6, all: 170 }));
  assert.equal(fast.ok, false);
  assert.ok(fast.failures.some((f) => /MISS, Risk preset.*head p95 100 ms is over main 60 ms/.test(f)));
  assert.ok(fast.failures.some((f) => /MISS, All preset.*head p95 170 ms is over the 150 ms budget on a fast-class runner|head p95 170 ms is over main 130/.test(f)));
});

test("fast runner: within the relative bound but over 150 ms on the head arm still fails (old gate kept)", () => {
  const r = evaluate(abba({ risk: 60, hit: 1.5, all: 140 }, { risk: 60, hit: 1.5, all: 155 }));
  assert.equal(r.ok, false);
  assert.deepEqual(r.failures, ["MISS, All preset, whole book: head arm p95 155 ms is over the 150 ms budget on a fast-class runner"]);
});

test("A-722-1: on a fast runner a main arm over 150 ms is main's breach (a warning); the head over it still fails", () => {
  const both = evaluate(abba({ risk: 60, hit: 1.9, all: 151 }, { risk: 60, hit: 1.9, all: 151 }));
  assert.equal(both.runner, "fast");
  assert.equal(both.ok, false);
  assert.deepEqual(both.failures, ["MISS, All preset, whole book: head arm p95 151 ms is over the 150 ms budget on a fast-class runner"]);
  assert.match(both.warnings.join("\n"), /main arm p95 151 ms is over the 150 ms budget on a fast-class runner \(main is red, which main's own push run reports; this PR is not blamed; fix forward per README §10\)/);
});

test("A-722-1: the fix-forward PR passes while main is over budget on a fast runner", () => {
  // Main All MISS 160 ms (red on its own push run); the fix measures 120 ms on the same runner.
  const r = evaluate(abba({ risk: 60, hit: 1.5, all: 160 }, { risk: 60, hit: 1.5, all: 120 }));
  assert.equal(r.ok, true, r.failures.join("\n"));
  assert.equal(r.verdicts[ALL], "ok (main OVER)");
  assert.match(render(r), /\| MISS, All preset, whole book \| 160 \| 120 \| 194 \| 150 \| ok \(main OVER\) \|/);
  assert.match(render(r), /::warning::k6 budgets gate: MISS, All preset, whole book: main arm p95 160 ms/);
  // The same on a slow runner: main's breach is inconclusive, not blamed on the PR.
  const slow = evaluate(abba({ ...SLOW_MAIN }, { risk: 120, hit: 2.9, all: 140 }));
  assert.equal(slow.ok, true);
  assert.equal(slow.verdicts[ALL], "ok (main inconclusive)");
});

test("the runner class comes from main's HIT only: exactly 2.0 ms is slow; a slow head HIT can't flip it", () => {
  assert.equal(evaluate(abba({ ...FAST_MAIN, hit: 2.0 }, FAST_MAIN)).runner, "slow");
  assert.equal(evaluate(abba({ ...FAST_MAIN, hit: 1.99 }, { ...FAST_MAIN, hit: 9 })).runner, "fast");
});

test("HIT over 15 ms on the head fails on any runner; main's HIT over 15 ms is a warning", () => {
  const head = evaluate(abba(SLOW_MAIN, { ...SLOW_MAIN, hit: 15 }));
  assert.deepEqual(head.failures, ["HIT, Risk preset: head arm p95 15 ms is over the 15 ms budget"]);
  assert.equal(head.verdicts[HIT], "OVER");
  const both = evaluate(abba({ ...SLOW_MAIN, hit: 16 }, { ...SLOW_MAIN, hit: 16 }));
  assert.deepEqual(both.failures, ["HIT, Risk preset: head arm p95 16 ms is over the 15 ms budget"]);
  const mainOnly = evaluate(abba({ ...SLOW_MAIN, hit: 16 }, SLOW_MAIN));
  assert.equal(mainOnly.ok, true, mainOnly.failures.join("\n"));
  assert.equal(mainOnly.verdicts[HIT], "ok (main OVER)");
  assert.match(mainOnly.warnings.join("\n"), /HIT, Risk preset: main arm p95 16 ms is over the 15 ms budget \(main is red/);
});

test("the bound is inclusive and uses the ABBA means", () => {
  // main 100 and 120 -> mean 110 -> bound 136.5; head 130 and 143 -> mean 136.5 passes.
  const rounds = [
    round(1, "main", { risk: 50, hit: 1, all: 100 }),
    round(2, "head", { risk: 50, hit: 1, all: 130 }),
    round(3, "head", { risk: 50, hit: 1, all: 143 }),
    round(4, "main", { risk: 50, hit: 1, all: 120 }),
  ];
  const r = evaluate(rounds);
  assert.equal(r.arms.main[ALL], 110);
  assert.equal(r.arms.head[ALL], 136.5);
  assert.equal(r.ok, true, r.failures.join("\n"));
  rounds[2].summary.metrics[ALL].values["p(95)"] = 143.1;
  assert.equal(evaluate(rounds).ok, false);
});

test("on the head arm, a failed check, a missing summary, a crashed round or a missing p95 fails", () => {
  const rounds = abba(FAST_MAIN, FAST_MAIN);
  rounds[1] = { ...rounds[1], summary: summary(FAST_MAIN, { passes: 10, fails: 2 }), rc: 99 };
  rounds[2] = { ...rounds[2], rc: 107 };
  const r = evaluate(rounds);
  assert.equal(r.ok, false);
  assert.match(r.failures.join("\n"), /round 2 \(head\): 2 k6 check\(s\) failed/);
  assert.match(r.failures.join("\n"), /round 3 \(head\): k6 did not complete \(exit 107/);

  const nochecks = abba(FAST_MAIN, FAST_MAIN);
  delete nochecks[1].summary.metrics.checks;
  assert.match(evaluate(nochecks).failures.join("\n"), /round 2 \(head\): no k6 checks ran/);
  nochecks[2].summary.metrics.checks.values = { passes: 0, fails: 0 };
  assert.match(evaluate(nochecks).failures.join("\n"), /round 3 \(head\): no k6 checks ran/);

  const nop95 = abba(FAST_MAIN, FAST_MAIN);
  delete nop95[2].summary.metrics[HIT];
  const r2 = evaluate(nop95);
  assert.match(r2.failures.join("\n"), /round 3 \(head\): no p95 for HIT, Risk preset/);
  assert.match(render(r2), /\| HIT, Risk preset \| 1\.5 \| n\/a \| n\/a \| 15 \| no data \|/);
});

test("A-722-1: a broken main arm is main's problem; the head is then judged by the absolute budgets (fail closed)", () => {
  // Main's checks fail (e.g. main broke a k6 assertion), main crashes, or main has no summary: warnings only.
  const rounds = abba(FAST_MAIN, FAST_MAIN);
  rounds[0] = { ...rounds[0], summary: summary(FAST_MAIN, { passes: 10, fails: 2 }), rc: 99 };
  rounds[3] = { ...rounds[3], summary: null, rc: 108, error: "k6 produced no summary" };
  const r = evaluate(rounds);
  assert.equal(r.ok, true, r.failures.join("\n"));
  assert.equal(r.runner, "unknown");
  assert.match(r.warnings.join("\n"), /round 1 \(main\): 2 k6 check\(s\) failed .*\(main is red, which main's own push run reports; this PR is not blamed\)/);
  assert.match(r.warnings.join("\n"), /round 4 \(main\): k6 produced no summary, k6 exit 108 \(main is red/);
  assert.match(r.warnings.join("\n"), /the main arm is unusable, so the head is judged by the absolute budgets on every scenario/);
  assert.match(render(r), /Runner class: \*\*unknown\*\* \(main arm mean HIT p95 n\/a ms; fast below 2 ms; main arm unusable\)/);
  assert.match(render(r), /\| MISS, Risk preset, whole book \| n\/a \| 60 \| n\/a \| 150 \| ok \|/);
  // With no usable main arm, a head over 150 ms fails on any runner (no "slow runner" escape).
  const noMain = abba(SLOW_MAIN, SLOW_MAIN);
  noMain[0].summary.metrics.checks.values = { passes: 0, fails: 0 };
  const r2 = evaluate(noMain);
  assert.equal(r2.ok, false);
  assert.deepEqual(r2.failures, ["MISS, All preset, whole book: head arm p95 265 ms is over the 150 ms budget on an unclassified runner (no usable main arm)"]);
  assert.equal(r2.verdicts[ALL], "OVER");
  // A main arm with a usable check count but a missing p95 is unusable too.
  const nop95 = abba(FAST_MAIN, FAST_MAIN);
  delete nop95[0].summary.metrics[ALL];
  const r3 = evaluate(nop95);
  assert.equal(r3.runner, "unknown");
  assert.equal(r3.ok, true);
  assert.match(r3.warnings.join("\n"), /round 1 \(main\): no p95 for MISS, All preset/);
});

test("rc 99 alone (the absolute thresholds crossed on a slow runner) does not fail the gate", () => {
  const rounds = abba(SLOW_MAIN, SLOW_MAIN).map((r) => ({ ...r, rc: 99 }));
  assert.equal(evaluate(rounds).ok, true);
});

test("an arm with no rounds is unusable", () => {
  const r = evaluate([round(1, "head", FAST_MAIN)]);
  assert.equal(r.usable, false);
  assert.deepEqual(r.failures, ["no k6 round for the main arm"]);
  assert.equal(evaluate([]).failures.length, 2);
  assert.match(render(evaluate([])), /k6 gate: FAILED \(2\)\.\n\n- \*\*failed:\*\* no k6 round for the main arm\n- \*\*failed:\*\* no k6 round for the head arm\n::error::k6 budgets gate: no k6 round for the main arm\n/);
});

test("render: the round table, the arm table and the verdicts", () => {
  const out = render(evaluate(abba(SLOW_MAIN, { risk: 128, hit: 3.0, all: 270 })));
  assert.match(out, /^### API latency p95 \(k6: scale 1\.0, 1 VU, 30 s per scenario; main vs head on one runner, ABBA\)\n/);
  assert.match(out, /Rounds: 1 main, 2 head, 3 head, 4 main\./);
  assert.match(out, /\| 1 \| main \| 0 \| 130 \| 2\.9 \| 265 \| 1000 passed, 0 failed \|/);
  assert.match(out, /Runner class: \*\*slow\*\* \(main arm mean HIT p95 2\.9 ms; fast below 2 ms\)\./);
  assert.match(out, /\| MISS, Risk preset, whole book \| 130 \| 128 \| 159\.5 \| 150 \| ok \|/);
  assert.match(out, /\| HIT, Risk preset \| 2\.9 \| 3 \| n\/a \| 15 \| ok \|/);
  assert.match(out, /\| MISS, All preset, whole book \| 265 \| 270 \| 314\.8 \| 150 \| inconclusive \(slow runner\) \|/);
  assert.match(out, /k6 gate: passed\.\n\n- warning: MISS, All preset[^\n]*\n- warning: MISS, All preset[^\n]*\n::warning::k6 budgets gate: MISS, All preset/);
  assert.doesNotMatch(out, /::error::/);

  const reg = render(evaluate(abba(FAST_MAIN, { risk: 100, hit: 16, all: 120 })));
  assert.match(reg, /\| MISS, Risk preset, whole book \| 60 \| 100 \| 79 \| 150 \| REGRESSION \|/);
  assert.match(reg, /\| HIT, Risk preset \| 1\.5 \| 16 \| n\/a \| 15 \| OVER \|/);
  const over = render(evaluate(abba({ ...FAST_MAIN, all: 151 }, { ...FAST_MAIN, all: 151 })));
  assert.match(over, /\| MISS, All preset, whole book \| 151 \| 151 \| 183\.6 \| 150 \| OVER \|/);
  const noSummary = render(evaluate([{ n: 1, arm: "main", rc: null, summary: null, error: "x" }, round(2, "head", FAST_MAIN)]));
  assert.match(noSummary, /\| 1 \| main \| n\/a \| n\/a \| n\/a \| n\/a \| no summary \|/);
  assert.match(noSummary, /Runner class: \*\*unknown\*\*/);
});

/** A directory of round files: [n, arm, rc | null, summary | string | null]. */
function dir(files) {
  const d = mkdtempSync(join(tmpdir(), "budgets-gate-"));
  for (const [n, arm, rc, s] of files) {
    if (rc != null) writeFileSync(join(d, `round-${n}-${arm}.rc`), `${rc}\n`);
    if (s != null) writeFileSync(join(d, `round-${n}-${arm}.json`), typeof s === "string" ? s : JSON.stringify(s));
  }
  writeFileSync(join(d, "unrelated.txt"), "ignored");
  return d;
}

test("readRounds: round order, a missing summary, a missing or bad exit code, bad JSON", () => {
  const d = dir([
    [4, "main", 0, summary(FAST_MAIN)],
    [1, "main", 0, summary(FAST_MAIN)],
    [2, "head", 108, null],
    [3, "head", null, summary(FAST_MAIN)],
    [5, "head", "abc", "{not json"],
  ]);
  const rounds = readRounds(d);
  assert.deepEqual(rounds.map((r) => [r.n, r.arm]), [[1, "main"], [2, "head"], [3, "head"], [4, "main"], [5, "head"]]);
  assert.equal(rounds[0].error, null);
  assert.equal(rounds[0].rc, 0);
  assert.deepEqual([rounds[1].rc, rounds[1].error], [108, "k6 produced no summary"]);
  assert.match(rounds[2].error, /^no usable exit code/);
  assert.match(rounds[4].error, /^no usable exit code/);
  assert.equal(rounds[4].summary, null);
  const r = evaluate(rounds);
  assert.match(r.failures.join("\n"), /round 3 \(head\): no usable exit code \([^)]*\)$/m);
});

test("main(): exit 0 pass, 1 regression, 2 unusable, with the report written", () => {
  let out = "";
  const write = (s) => { out += s; };
  assert.equal(main([dir([[1, "main", 0, summary(FAST_MAIN)], [2, "head", 0, summary(FAST_MAIN)]])], write), 0);
  assert.match(out, /k6 gate: passed\./);
  out = "";
  assert.equal(main([dir([[1, "main", 0, summary(FAST_MAIN)], [2, "head", 0, summary({ ...FAST_MAIN, risk: 200 })]])], write), 1);
  assert.match(out, /::error::k6 budgets gate: MISS, Risk preset/);
  out = "";
  assert.equal(main([dir([[1, "head", 0, summary(FAST_MAIN)]])], write), 2);
  assert.match(out, /no k6 round for the main arm/);
  out = "";
  assert.equal(main([], write), 2);
  assert.match(out, /^::error::usage: budgets-gate\.mjs/);
  out = "";
  assert.equal(main([join(tmpdir(), "budgets-gate-does-not-exist")], write), 2);
  assert.match(out, /::error::k6 budgets gate: cannot read .*budgets-gate-does-not-exist/);
});

test("isEntry: matches through a symlinked path; a missing or other path is not the entry", () => {
  const d = mkdtempSync(join(tmpdir(), "budgets-gate-entry-"));
  const link = join(d, "gate.mjs");
  symlinkSync(SCRIPT, link);
  assert.equal(isEntry(link, pathToFileURL(SCRIPT).href), true);
  assert.equal(isEntry(SCRIPT, pathToFileURL(SCRIPT).href), true);
  assert.equal(isEntry(join(d, "missing.mjs"), pathToFileURL(SCRIPT).href), false);
  assert.equal(isEntry(undefined), false);
  assert.equal(isEntry(fileURLToPath(import.meta.url), pathToFileURL(SCRIPT).href), false);
  // Run through the symlink (the macOS /var -> /private/var case): it must judge, not exit 0 silently.
  const r = spawnSync(process.execPath, [link, dir([[1, "head", 0, summary(FAST_MAIN)]])], { encoding: "utf8" });
  assert.equal(r.status, 2);
  assert.match(r.stdout, /no k6 round for the main arm/);
});

test("the CLI sets the exit code and prints the report", () => {
  const d = dir([[1, "main", 0, summary(SLOW_MAIN)], [2, "head", 0, summary({ ...SLOW_MAIN, all: 400 })]]);
  const r = spawnSync(process.execPath, [SCRIPT, d], { encoding: "utf8" });
  assert.equal(r.status, 1, r.stderr);
  assert.match(r.stdout, /REGRESSION/);
  const ok = spawnSync(process.execPath, [SCRIPT, dir([[1, "main", 0, summary(SLOW_MAIN)], [2, "head", 0, summary(SLOW_MAIN)]])], { encoding: "utf8" });
  assert.equal(ok.status, 0, ok.stdout);
});
