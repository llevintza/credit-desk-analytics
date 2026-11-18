import { test } from "node:test";
import assert from "node:assert/strict";
import { spawnSync } from "node:child_process";
import { mkdtempSync, readFileSync, writeFileSync } from "node:fs";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { fileURLToPath } from "node:url";
import { LOCAL_HOSTS, config, inContainer, k6Image, localUrl, main, run } from "./budgets-abba.mjs";

// H722-03 (#706): perf/budgets-abba.mjs runs k6 only against a local stack. A non-local MAIN_URL or HEAD_URL is
// refused before docker or k6 starts; there is no switch that allows one.
const SCRIPT = fileURLToPath(new URL("./budgets-abba.mjs", import.meta.url));
const LOCAL = { MAIN_URL: "http://localhost:8181", HEAD_URL: "http://127.0.0.1:8180" };

test("local hosts are accepted; the set is exactly the local ones", () => {
  assert.deepEqual([...LOCAL_HOSTS].sort(), ["127.0.0.1", "[::1]", "host.docker.internal", "localhost"]);
  for (const u of ["http://localhost:8080", "https://127.0.0.1:8443/", "http://[::1]:8080", "http://host.docker.internal:8181"]) {
    assert.equal(localUrl("MAIN_URL", u).href.startsWith(u.replace(/\/$/, "")), true, u);
  }
});

test("any other host, scheme or non-URL is refused", () => {
  for (const u of [
    "https://example.onrender.com",
    "http://localhost.example.com:8080",
    "http://10.0.0.5:8080",
    "http://postgres:5432",
    "file:///etc/passwd",
    "ftp://localhost/",
  ]) {
    assert.throws(() => localUrl("HEAD_URL", u), /refusing HEAD_URL=.*local stacks only/, u);
  }
  assert.throws(() => localUrl("MAIN_URL", "not a url"), /MAIN_URL is not a URL: 'not a url'/);
});

test("config: both URLs required and local, CYCLES a whole number >= 1, OUT defaults inside the repo", () => {
  const c = config({ ...LOCAL, CYCLES: "3" });
  assert.equal(c.mainUrl, "http://localhost:8181/");
  assert.equal(c.headUrl, "http://127.0.0.1:8180/");
  assert.equal(c.cycles, 3);
  assert.match(c.out, /perf\/out\/abba$/);
  assert.equal(config({ ...LOCAL }).cycles, 1);
  assert.equal(config({ ...LOCAL, OUT: "x/y" }).out.endsWith("x/y"), true);
  assert.throws(() => config({ HEAD_URL: LOCAL.HEAD_URL }), /MAIN_URL is required/);
  assert.throws(() => config({ MAIN_URL: LOCAL.MAIN_URL }), /HEAD_URL is required/);
  assert.throws(() => config({ ...LOCAL, HEAD_URL: "https://prod.example.com" }), /refusing HEAD_URL/);
  for (const bad of ["0", "-1", "1.5", "abc"]) assert.throws(() => config({ ...LOCAL, CYCLES: bad }), /CYCLES must be a whole number/);
});

test("inContainer: local hosts become host.docker.internal; the port and path stay", () => {
  assert.equal(inContainer("http://localhost:8181/"), "http://host.docker.internal:8181");
  assert.equal(inContainer("http://127.0.0.1:8180/api"), "http://host.docker.internal:8180/api");
  assert.equal(inContainer("http://[::1]:8080/"), "http://host.docker.internal:8080");
  assert.equal(inContainer("http://host.docker.internal:8181/"), "http://host.docker.internal:8181");
});

test("main(): a non-local target exits 2 and never starts the runner; a local one runs", () => {
  let ran = null;
  let err = "";
  assert.equal(main({ ...LOCAL, MAIN_URL: "https://example.onrender.com" }, (c) => { ran = c; }, (s) => { err += s; }), 2);
  assert.equal(ran, null);
  assert.match(err, /^budgets-abba: refusing MAIN_URL=https:\/\/example\.onrender\.com: local stacks only/);
  assert.equal(main({ ...LOCAL, CYCLES: "2" }, (c) => { ran = c; }), 0);
  assert.equal(ran.cycles, 2);
});

test("run(): ABBA rounds per cycle through the pinned k6 image, judged by the gate, with a summary file", () => {
  const out = mkdtempSync(join(tmpdir(), "budgets-abba-"));
  const metrics = JSON.parse(readFileSync(new URL("../.github/scripts/fixtures/k6-handle-summary-metrics.json", import.meta.url), "utf8"));
  const calls = [];
  // A fake docker: writes the round's summary into the mounted directory, exits 0 (or 107 with no summary for one round).
  const spawn = (cmd, args) => {
    calls.push([cmd, args]);
    const dir = args[args.indexOf("-v") + 1].replace(/:\/out$/, "");
    const file = args.find((a) => a.startsWith("SUMMARY_JSON=/out/")).slice("SUMMARY_JSON=/out/".length);
    if (calls.length === 6) return { status: 107, stdout: "" }; // cycle 2, round 2 (head) crashes
    writeFileSync(join(dir, file), JSON.stringify({ metrics }));
    return { status: 0, stdout: "k6 text summary\n" };
  };
  const logs = [];
  let errs = "";
  run({ mainUrl: "http://localhost:8181/", headUrl: "http://localhost:8180/", cycles: 2, out }, { spawn, log: (s) => logs.push(s), err: (s) => { errs += s; } });
  assert.equal(calls.length, 8);
  const [M, H] = ["http://host.docker.internal:8181", "http://host.docker.internal:8180"];
  assert.deepEqual(calls.map(([, a]) => a.find((x) => x.startsWith("BASE_URL=")).slice(9)), [M, H, H, M, M, H, H, M]);
  for (const [cmd, a] of calls) {
    assert.equal(cmd, "docker");
    assert.ok(a.includes(k6Image()), "the pinned k6 image");
    assert.deepEqual(a.slice(-3), ["run", "--quiet", "-"]);
    assert.ok(a.includes("--user"));
  }
  assert.match(logs[0], /^cycle 1: (fast|slow) PASS \| MISS, Risk preset, whole book: main [\d.]+ head [\d.]+ \(x1\.000\)/);
  // A crashed round leaves that arm without a mean: n/a, and the cycle fails.
  assert.match(logs[1], /^cycle 2: \w+ FAIL \| .*HIT, Risk preset: main [\d.]+ head n\/a \(xn\/a\)/);
  assert.deepEqual(JSON.parse(logs[2]), { cycles: 2, passed: 1 });
  assert.match(errs, /cycle 2 round 2 head: exit 107/);
  const summary = JSON.parse(readFileSync(join(out, "summary.json"), "utf8"));
  assert.equal(summary.length, 2);
  assert.match(summary[1].failures.join("\n"), /round 2 \(head\): k6 produced no summary, k6 exit 107/);
  assert.match(readFileSync(join(out, "cycle-1", "gate.md"), "utf8"), /k6 gate: passed\./);
  assert.equal(readFileSync(join(out, "cycle-2", "round-2-head.rc"), "utf8"), "107\n");
});

test("the CLI refuses a non-local URL before docker runs (exit 2, nothing on stdout)", () => {
  const r = spawnSync(process.execPath, [SCRIPT], {
    env: { PATH: "", MAIN_URL: "https://example.onrender.com", HEAD_URL: "http://localhost:8180" },
    encoding: "utf8",
  });
  assert.equal(r.status, 2, r.stderr);
  assert.equal(r.stdout, "");
  assert.match(r.stderr, /refusing MAIN_URL=https:\/\/example\.onrender\.com/);
});
