/**
 * The budgets job's k6 gate (#706, ADR-0039): main's image and the head's image on one runner,
 * one seeded database, k6 rounds in ABBA order (main, head, head, main). A slow runner slows both
 * arms, so the head is judged against main measured on the same machine at the same time.
 *
 * Only the head arm can fail the gate (A-722-1): main's own breaches are reported as "main is red" warnings,
 * which main's own push run already enforces, so a PR that fixes main forward can pass.
 * Blocking on every runner, head arm:
 *   - every head round completed (k6 exit 0 or 99) and wrote its summary, with every check passing;
 *   - per MISS scenario, the head's mean p95 <= main's mean p95 x RELATIVE.factor + RELATIVE.slackMs;
 *   - HIT p95 under its budget.
 * Blocking only on a fast-class runner (main arm's mean HIT p95 < FAST_HIT_P95_MS): the README §10 MISS
 * budgets on the head. On a slow-class runner they are reported as inconclusive (a warning).
 * When the main arm is unusable (a crashed round, failed checks, a missing p95), there is nothing to compare
 * with and no runner class: the head is judged by the absolute #87 budgets on every scenario, fail closed.
 *
 * Usage: node budgets-gate.mjs <dir>. The dir holds round-<n>-<arm>.json (perf/positions.js
 * handleSummary with SUMMARY_JSON) and round-<n>-<arm>.rc (k6's exit code) for arm main or head.
 * Prints the step-summary markdown and the ::error:: / ::warning:: lines on stdout.
 * Exit 0 pass, 1 a gate failed, 2 the input is unusable (missing dir, no rounds, one arm missing).
 *
 * The workflow runs this file from the main-side checkout (_main), never the head copy
 * (.github/AGENTS.md): a PR cannot rewrite the rule that judges it.
 */
import { readFileSync, readdirSync, realpathSync } from "node:fs";
import { join } from "node:path";
import { fileURLToPath } from "node:url";

/** README §10 budgets; perf/positions.js has the same thresholds (budgets-gate.test.mjs checks). */
export const SCENARIOS = Object.freeze([
  Object.freeze({ label: "MISS, Risk preset, whole book", key: "http_req_duration{scenario:miss}", budgetMs: 150, kind: "miss" }),
  Object.freeze({ label: "HIT, Risk preset", key: "http_req_duration{scenario:hit}", budgetMs: 15, kind: "hit" }),
  Object.freeze({ label: "MISS, All preset, whole book", key: "all_miss", budgetMs: 150, kind: "miss" }),
]);
/** The head may be at most 15% + 10 ms slower than main on the same runner (ADR-0039 evaluation). */
export const RELATIVE = Object.freeze({ factor: 1.15, slackMs: 10 });
/** Main arm's mean HIT p95 below this: a fast-class runner (passing CI runs ~1.5 ms, slow 2.2-3.1 ms). */
export const FAST_HIT_P95_MS = 2.0;
export const ARMS = Object.freeze(["main", "head"]);

const ROUND_FILE = /^round-(\d+)-(main|head)\.json$/;
const ms = (x) => (x == null || !Number.isFinite(x) ? "n/a" : String(Math.round(x * 10) / 10));
const mean = (xs) => xs.reduce((a, b) => a + b, 0) / xs.length;

/** The rounds in a directory, in round order: [{ n, arm, rc, summary, error }]. */
export function readRounds(dir) {
  const rounds = [];
  for (const f of readdirSync(dir)) {
    const m = ROUND_FILE.exec(f);
    if (!m) continue;
    const round = { n: Number(m[1]), arm: m[2], rc: null, summary: null, error: null };
    try {
      round.rc = Number(readFileSync(join(dir, `round-${m[1]}-${m[2]}.rc`), "utf8").trim());
      if (!Number.isInteger(round.rc)) throw new Error("not an integer");
    } catch (e) {
      round.error = `no usable exit code (${e.message})`;
    }
    try {
      round.summary = JSON.parse(readFileSync(join(dir, f), "utf8"));
    } catch (e) {
      round.error ??= `unreadable summary (${e.message})`;
    }
    rounds.push(round);
  }
  // A round whose k6 wrote no summary still left its .rc: report it, never drop it.
  for (const f of readdirSync(dir)) {
    const m = /^round-(\d+)-(main|head)\.rc$/.exec(f);
    if (!m || rounds.some((r) => r.n === Number(m[1]) && r.arm === m[2])) continue;
    const rc = Number(readFileSync(join(dir, f), "utf8").trim());
    rounds.push({ n: Number(m[1]), arm: m[2], rc, summary: null, error: "k6 produced no summary" });
  }
  return rounds.sort((a, b) => a.n - b.n);
}

/** p95 of one scenario in one round's summary, or null. */
export function p95(summary, key) {
  const v = summary?.metrics?.[key]?.values?.["p(95)"];
  return typeof v === "number" && Number.isFinite(v) ? v : null;
}

/**
 * Judge the rounds. Returns { ok, usable, runner, failures[], warnings[], arms, rounds }.
 * `usable` is false when the input cannot be judged at all (no rounds, or an arm with none).
 */
export function evaluate(rounds) {
  const failures = [];
  const warnings = [];
  for (const arm of ARMS) {
    if (!rounds.some((r) => r.arm === arm)) failures.push(`no k6 round for the ${arm} arm`);
  }
  if (failures.length) return { ok: false, usable: false, runner: null, failures, warnings, arms: {}, rounds };

  // Round problems: the head's fail the gate; main's are "main is red" warnings and make main unusable (A-722-1).
  const mainIsRed = "main is red, which main's own push run reports; this PR is not blamed";
  let mainUsable = true;
  for (const r of rounds) {
    const where = `round ${r.n} (${r.arm})`;
    const problems = [];
    if (r.error) problems.push(`${where}: ${r.error}${r.rc != null && Number.isFinite(r.rc) ? `, k6 exit ${r.rc}` : ""}`);
    else if (r.rc !== 0 && r.rc !== 99) problems.push(`${where}: k6 did not complete (exit ${r.rc}: 104 config, 107 script exception, 108 abort)`);
    if (r.summary) {
      const c = r.summary.metrics?.checks?.values;
      if (!c || !(c.passes > 0)) problems.push(`${where}: no k6 checks ran`);
      else if (c.fails !== 0) problems.push(`${where}: ${c.fails} k6 check(s) failed (HIT/MISS header, whole book, book size or HTTP 200)`);
      for (const s of SCENARIOS) if (p95(r.summary, s.key) == null) problems.push(`${where}: no p95 for ${s.label}`);
    }
    if (r.arm === "head") failures.push(...problems);
    else if (problems.length) {
      mainUsable = false;
      warnings.push(...problems.map((p) => `${p} (${mainIsRed})`));
    }
  }

  // Per arm, per scenario: the mean of the rounds' p95s (ABBA cancels a linear drift across the job).
  const arms = {};
  for (const arm of ARMS) {
    arms[arm] = {};
    for (const s of SCENARIOS) {
      const xs = rounds.filter((r) => r.arm === arm).map((r) => p95(r.summary, s.key));
      arms[arm][s.key] = xs.every((x) => x != null) ? mean(xs) : null;
    }
  }
  const mainHit = arms.main[SCENARIOS[1].key];
  // No usable main arm: no runner class and nothing to compare with, so the head meets every absolute budget.
  const runner = !mainUsable || mainHit == null ? "unknown" : mainHit < FAST_HIT_P95_MS ? "fast" : "slow";
  if (runner === "unknown") {
    warnings.push("the main arm is unusable, so the head is judged by the absolute budgets on every scenario (the #87 rule, fail closed)");
  }

  const verdicts = {};
  for (const s of SCENARIOS) {
    const main = runner === "unknown" ? null : arms.main[s.key];
    const head = arms.head[s.key];
    if (head == null) {
      verdicts[s.key] = "no data"; // already a failure above
      continue;
    }
    const over = !(head < s.budgetMs);
    if (s.kind === "hit") {
      if (over) failures.push(`${s.label}: head arm p95 ${ms(head)} ms is over the ${s.budgetMs} ms budget`);
      if (main != null && !(main < s.budgetMs)) warnings.push(`${s.label}: main arm p95 ${ms(main)} ms is over the ${s.budgetMs} ms budget (${mainIsRed})`);
      verdicts[s.key] = over ? "OVER" : main != null && !(main < s.budgetMs) ? "ok (main OVER)" : "ok";
      continue;
    }
    const bound = main == null ? null : main * RELATIVE.factor + RELATIVE.slackMs;
    const regression = bound != null && !(head <= bound);
    if (regression) {
      failures.push(`${s.label}: head p95 ${ms(head)} ms is over main ${ms(main)} ms x ${RELATIVE.factor} + ${RELATIVE.slackMs} = ${ms(bound)} ms (a regression on the same runner)`);
    }
    // The absolute budget on the head: blocking on a fast-class runner and when there is no usable main arm.
    if (over && runner !== "slow") {
      failures.push(`${s.label}: head arm p95 ${ms(head)} ms is over the ${s.budgetMs} ms budget on a${runner === "fast" ? " fast-class runner" : "n unclassified runner (no usable main arm)"}`);
    } else if (over) {
      warnings.push(`${s.label}: head arm p95 ${ms(head)} ms is over the ${s.budgetMs} ms budget, inconclusive on a slow-class runner (main HIT p95 ${ms(mainHit)} ms, fast below ${FAST_HIT_P95_MS} ms)`);
    }
    const mainOver = main != null && !(main < s.budgetMs);
    if (mainOver) {
      warnings.push(runner === "fast"
        ? `${s.label}: main arm p95 ${ms(main)} ms is over the ${s.budgetMs} ms budget on a fast-class runner (${mainIsRed}; fix forward per README §10)`
        : `${s.label}: main arm p95 ${ms(main)} ms is over the ${s.budgetMs} ms budget, inconclusive on a slow-class runner`);
    }
    verdicts[s.key] = regression ? "REGRESSION"
      : over ? (runner === "slow" ? "inconclusive (slow runner)" : "OVER")
        : mainOver ? (runner === "fast" ? "ok (main OVER)" : "ok (main inconclusive)")
          : "ok";
  }
  return { ok: failures.length === 0, usable: true, runner, failures, warnings, arms, verdicts, rounds };
}

/** The step-summary markdown for a result. */
export function render(result) {
  const out = [];
  out.push("### API latency p95 (k6: scale 1.0, 1 VU, 30 s per scenario; main vs head on one runner, ABBA)");
  out.push("");
  if (result.rounds.length) {
    out.push(`Rounds: ${result.rounds.map((r) => `${r.n} ${r.arm}`).join(", ")}.`);
    out.push("");
    out.push("| Round | Arm | k6 exit | " + SCENARIOS.map((s) => `${s.label} p95 ms`).join(" | ") + " | Checks |");
    out.push("|---:|---|---:|" + SCENARIOS.map(() => "---:").join("|") + "|---|");
    for (const r of result.rounds) {
      const c = r.summary?.metrics?.checks?.values;
      const checks = c ? `${c.passes} passed, ${c.fails} failed` : "no summary";
      out.push(`| ${r.n} | ${r.arm} | ${r.rc ?? "n/a"} | ${SCENARIOS.map((s) => ms(p95(r.summary, s.key))).join(" | ")} | ${checks} |`);
    }
    out.push("");
  }
  if (result.usable) {
    out.push(`Runner class: **${result.runner}** (main arm mean HIT p95 ${ms(result.arms.main[SCENARIOS[1].key])} ms; fast below ${FAST_HIT_P95_MS} ms${result.runner === "unknown" ? "; main arm unusable" : ""}).`);
    out.push("");
    out.push("| Scenario | main p95 ms (mean) | head p95 ms (mean) | Head bound ms | Budget p95 ms | Result |");
    out.push("|---|---:|---:|---:|---:|---|");
    for (const s of SCENARIOS) {
      const main = result.arms.main[s.key];
      const head = result.arms.head[s.key];
      const bound = s.kind === "hit" || main == null || result.runner === "unknown" ? null : main * RELATIVE.factor + RELATIVE.slackMs;
      out.push(`| ${s.label} | ${ms(main)} | ${ms(head)} | ${ms(bound)} | ${s.budgetMs} | ${result.verdicts[s.key]} |`);
    }
    out.push("");
    out.push(`Gate (head arm only; main's breaches are warnings): head <= main x ${RELATIVE.factor} + ${RELATIVE.slackMs} ms per MISS scenario and HIT under budget, on every runner; the MISS budgets block on a fast-class runner, or with no usable main arm, and are a warning on a slow one (ADR-0039).`);
    out.push("");
  }
  out.push(result.ok ? "k6 gate: passed." : `k6 gate: FAILED (${result.failures.length}).`);
  // The reasons in the summary as well as in the annotations below (the workflow drops the :: lines from the summary).
  if (result.failures.length || result.warnings.length) out.push("");
  for (const f of result.failures) out.push(`- **failed:** ${f}`);
  for (const w of result.warnings) out.push(`- warning: ${w}`);
  for (const f of result.failures) out.push(`::error::k6 budgets gate: ${f}`);
  for (const w of result.warnings) out.push(`::warning::k6 budgets gate: ${w}`);
  return `${out.join("\n")}\n`;
}

/** CLI: returns the exit code, writing the report through `write`. */
export function main(argv, write = (s) => process.stdout.write(s)) {
  const dir = argv[0];
  if (!dir) {
    write("::error::usage: budgets-gate.mjs <dir with round-<n>-<main|head>.json and .rc files>\n");
    return 2;
  }
  let rounds;
  try {
    rounds = readRounds(dir);
  } catch (e) {
    write(`::error::k6 budgets gate: cannot read ${dir} (${e.message})\n`);
    return 2;
  }
  const result = evaluate(rounds);
  write(render(result));
  if (!result.usable) return 2;
  return result.ok ? 0 : 1;
}

/** True when this module is the process's entry script (symlinked paths included: a missed match would exit 0). */
export function isEntry(argv1, moduleUrl = import.meta.url) {
  if (!argv1) return false;
  try {
    return realpathSync(fileURLToPath(moduleUrl)) === realpathSync(argv1);
  } catch {
    return false;
  }
}

if (isEntry(process.argv[1])) process.exitCode = main(process.argv.slice(2));
