import { test } from "node:test";
import assert from "node:assert/strict";
import { readFileSync } from "node:fs";
import { SCENARIOS, evaluate, p95, render } from "./budgets-gate.mjs";

// #271: perf/positions.js writes its own summary with handleSummary() (k6 v2 discourages
// --summary-export), and the budgets job's gate (budgets-gate.mjs, #706) reads that shape. The fixture is the `metrics` part of a
// real handleSummary `data` object from a local k6 run of perf/positions.js (scale 1.0, trimmed to the
// metrics the step reads; the setup_data and state parts are left out on purpose).
const root = new URL("../../", import.meta.url);
const read = (p) => readFileSync(new URL(p, root), "utf8");
const POSITIONS = read("perf/positions.js");
const CI = read(".github/workflows/ci.yml");
const METRICS = JSON.parse(read(".github/scripts/fixtures/k6-handle-summary-metrics.json"));

/** handleSummary from the script itself, run outside k6 with the given __ENV. */
function handleSummary(env) {
  const m = /^export function handleSummary\(data\) \{\n[\s\S]*?\n\}\n/m.exec(POSITIONS);
  assert.ok(m, "perf/positions.js exports handleSummary(data)");
  // eslint-disable-next-line no-new-func
  return new Function("__ENV", `${m[0].replace(/^export /, "")}\nreturn handleSummary;`)(env);
}

// The k6 step's script, dedented.
const k6Step = () => {
  const start = CI.indexOf("- name: API latency p95 (k6)");
  const rest = CI.slice(start + 1);
  const step = CI.slice(start, start + 1 + rest.search(/\n {6}- /));
  return /\n {8}run: \|\n((?: {10}.*\n?|\s*\n)+)/.exec(step)[1].split("\n").map((l) => l.slice(10)).join("\n");
};
// Each jq program the step runs over the summary file, in order.
const jqPrograms = (script) => [...script.matchAll(/jq -r '((?:[^']|'\\'')*)'/g)].map((m) => m[1]);

const DATA = { metrics: METRICS, setup_data: { authorization: "Bearer secret-token", run: 1, book: 20000 }, state: { testRunDurationMs: 92000 } };

test("handleSummary writes only the metrics to SUMMARY_JSON (never setup_data) and a text summary", () => {
  const out = handleSummary({ SUMMARY_JSON: "/out/k6.json" })(DATA);
  assert.deepEqual(Object.keys(out).sort(), ["/out/k6.json", "stdout"]);
  const file = JSON.parse(out["/out/k6.json"]);
  assert.deepEqual(Object.keys(file), ["metrics"]);
  assert.doesNotMatch(out["/out/k6.json"], /secret-token|setup_data|authorization/);
  assert.match(out.stdout, /MISS, Risk preset, whole book: p50 [\d.]+ ms, p95 [\d.]+ ms, max [\d.]+ ms/);
  assert.match(out.stdout, /HIT, Risk preset: p50 [\d.]+ ms/);
  assert.match(out.stdout, /MISS, All preset, whole book: p50 [\d.]+ ms/);
  assert.match(out.stdout, /checks: \d+ passed, \d+ failed/);
  assert.doesNotMatch(out.stdout, /secret-token/);
});

test("handleSummary without SUMMARY_JSON writes the text summary only; missing metrics print n/a", () => {
  const out = handleSummary({})({ metrics: {} });
  assert.deepEqual(Object.keys(out), ["stdout"]);
  assert.match(out.stdout, /MISS, Risk preset, whole book: p50 n\/a, p95 n\/a, max n\/a/);
  assert.match(out.stdout, /checks: 0 passed, 0 failed/);
});

test("handleSummary lists each crossed threshold, or says all passed", () => {
  // The fixture run passed every threshold; CI's All MISS usually crosses p(95)<150 (#241).
  assert.match(handleSummary({})(DATA).stdout, /thresholds: all passed/);
  const metrics = structuredClone(METRICS);
  metrics.all_miss.thresholds["p(95)<150"].ok = false;
  metrics.checks.thresholds["rate==1.0"].ok = false;
  const out = handleSummary({})({ ...DATA, metrics }).stdout;
  assert.match(out, /threshold crossed: all_miss p\(95\)<150/);
  assert.match(out, /threshold crossed: checks rate==1\.0/);
  assert.doesNotMatch(out, /all passed/);
});

test("ci.yml: the k6 step uses handleSummary's file per round, not --summary-export (#706)", () => {
  const script = k6Step();
  assert.doesNotMatch(CI, /--summary-export/);
  assert.match(script, /-e SUMMARY_JSON="\/out\/round-\$n-\$arm\.json"/);
  // Main's copy of the script for both arms (H722-02), never the head's perf/positions.js.
  assert.match(script, /k6_script="\$RUNNER_TEMP\/main\/perf\/positions\.js"\n/);
  assert.match(script, /run --quiet - < "\$k6_script"/);
  assert.doesNotMatch(script, /< perf\/positions\.js/);
  // The summary is judged by the gate script now, not by jq in the step.
  assert.equal(jqPrograms(script).length, 0);
});

test("ci.yml: the gate reads the handleSummary shape (fixture): every p95 and the checks, in ABBA rounds", () => {
  const file = JSON.parse(handleSummary({ SUMMARY_JSON: "/out/round-1-main.json" })(DATA)["/out/round-1-main.json"]);
  for (const s of SCENARIOS) assert.equal(p95(file, s.key), METRICS[s.key].values["p(95)"], s.label);
  const rounds = ["main", "head", "head", "main"].map((arm, i) => ({ n: i + 1, arm, rc: 0, summary: file, error: null }));
  const r = evaluate(rounds);
  assert.deepEqual(r.failures, []);
  assert.equal(r.runner, METRICS["http_req_duration{scenario:hit}"].values["p(95)"] < 2 ? "fast" : "slow");
  const out = render(r);
  for (const s of SCENARIOS) assert.match(out, new RegExp(`\\| ${s.label} \\| [\\d.]+ \\| [\\d.]+ \\| (?:[\\d.]+|n/a) \\| ${s.budgetMs} \\| ok \\|`), s.label);
  assert.doesNotMatch(out, /no data/);
  const c = METRICS.checks.values;
  assert.match(out, new RegExp(`\\| 1 \\| main \\| 0 \\| [\\d.]+ \\| [\\d.]+ \\| [\\d.]+ \\| ${c.passes} passed, ${c.fails} failed \\|`));
});
