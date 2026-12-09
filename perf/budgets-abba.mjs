// #706 (ADR-0039): the budgets job's same-runner k6 A/B, on a local stack. Runs perf/positions.js in ABBA order
// (main, head, head, main) against two local apps that share one seeded database, CYCLES times, and judges each
// cycle with .github/scripts/budgets-gate.mjs exactly as CI does. Local stack only (root AGENTS.md): never Render,
// Neon or production, and only with a throwaway account created locally with Desk.UserAdmin. MAIN_URL and HEAD_URL
// must be http(s) on localhost, 127.0.0.1, [::1] or host.docker.internal; anything else is refused before k6 runs
// (H722-03; there is no --live switch).
//
//   MAIN_URL=http://localhost:8181 HEAD_URL=http://localhost:8180 DESK_EMAIL=… DESK_PASSWORD=… \
//     CYCLES=5 OUT=perf/out/abba node perf/budgets-abba.mjs
//
// Both apps need the per-user limit raised for the run (RATE_LIMIT_PER_USER_PER_MIN / _BURST), as in CI.
// Prints one line per cycle (per-arm mean p95s, head/main ratio, runner class, gate verdict) and a JSON summary.
// OUT must be a directory Docker can mount: with colima only the home directory is shared into the VM, so keep the
// default (perf/out/abba, gitignored); a /tmp path mounts as an empty directory and every round reads as "no summary".
import { spawnSync } from "node:child_process";
import { mkdirSync, openSync, readFileSync, realpathSync, writeFileSync } from "node:fs";
import { join, resolve } from "node:path";
import { fileURLToPath } from "node:url";
import { evaluate, readRounds, render, SCENARIOS } from "../.github/scripts/budgets-gate.mjs";

/** Hosts a local stack answers on; host.docker.internal is the host seen from the k6 container. */
export const LOCAL_HOSTS = new Set(["localhost", "127.0.0.1", "[::1]", "host.docker.internal"]);

/** The URL, parsed, when it is an http(s) URL on a local host; otherwise throws (H722-03). */
export function localUrl(name, value) {
  let url;
  try {
    url = new URL(value);
  } catch {
    throw new Error(`${name} is not a URL: '${value}'`);
  }
  if (!/^https?:$/.test(url.protocol) || !LOCAL_HOSTS.has(url.hostname)) {
    throw new Error(`refusing ${name}=${url.origin}: local stacks only (localhost, 127.0.0.1, [::1] or host.docker.internal)`);
  }
  return url;
}

/** Inside the k6 container, localhost is the container: reach the host's ports through host.docker.internal. */
export const inContainer = (u) => {
  const url = new URL(u);
  if (["localhost", "127.0.0.1", "[::1]"].includes(url.hostname)) url.hostname = "host.docker.internal";
  return url.href.replace(/\/$/, "");
};

/** The run's settings from the environment; throws on a missing or non-local URL before anything starts. */
export function config(env) {
  const need = (k) => {
    if (!env[k]) throw new Error(`${k} is required`);
    return env[k];
  };
  const cycles = Number(env.CYCLES ?? "1");
  if (!Number.isInteger(cycles) || cycles < 1) throw new Error(`CYCLES must be a whole number >= 1, got '${env.CYCLES}'`);
  return {
    mainUrl: localUrl("MAIN_URL", need("MAIN_URL")).href,
    headUrl: localUrl("HEAD_URL", need("HEAD_URL")).href,
    cycles,
    out: resolve(env.OUT || "perf/out/abba"),
  };
}

const ORDER = ["main", "head", "head", "main"];

/** The k6 image pinned in deploy/ci-images/k6/Dockerfile (ADR-0032), as CI uses it. */
export const k6Image = () =>
  /^FROM (\S+)/m.exec(readFileSync(new URL("../deploy/ci-images/k6/Dockerfile", import.meta.url), "utf8"))[1];

/** ABBA rounds, CYCLES times, each cycle judged by the gate; `spawn` runs docker (stubbed in tests). */
export function run({ mainUrl, headUrl, cycles, out }, { spawn = spawnSync, log = console.log, err = (s) => process.stderr.write(s) } = {}) {
  const image = k6Image();
  const script = fileURLToPath(new URL("./positions.js", import.meta.url));
  const results = [];
  for (let c = 1; c <= cycles; c++) {
    const dir = join(out, `cycle-${c}`);
    mkdirSync(dir, { recursive: true });
    ORDER.forEach((arm, i) => {
      const n = i + 1;
      const url = arm === "main" ? mainUrl : headUrl;
      // As in CI: k6 writes the summary as this user, so the mounted directory needs no extra permissions.
      const r = spawn("docker", [
        "run", "--rm", "-i", "--user", `${process.getuid()}:${process.getgid()}`,
        "--add-host=host.docker.internal:host-gateway", "-v", `${dir}:/out`,
        "-e", `BASE_URL=${inContainer(url)}`, "-e", "DESK_EMAIL", "-e", "DESK_PASSWORD",
        "-e", `SUMMARY_JSON=/out/round-${n}-${arm}.json`, image, "run", "--quiet", "-",
      ], { stdio: [openSync(script, "r"), "pipe", "inherit"], encoding: "utf8" });
      writeFileSync(join(dir, `round-${n}-${arm}.rc`), `${r.status ?? 1}\n`);
      err(`cycle ${c} round ${n} ${arm}: exit ${r.status}\n${r.stdout ?? ""}`);
    });
    const res = evaluate(readRounds(dir));
    writeFileSync(join(dir, "gate.md"), render(res));
    const ratio = (k) => (res.arms.head?.[k] != null ? res.arms.head[k] / res.arms.main[k] : null);
    const row = {
      cycle: c,
      runner: res.runner,
      ok: res.ok,
      main: Object.fromEntries(SCENARIOS.map((s) => [s.key, res.arms.main?.[s.key]])),
      head: Object.fromEntries(SCENARIOS.map((s) => [s.key, res.arms.head?.[s.key]])),
      ratio: Object.fromEntries(SCENARIOS.map((s) => [s.key, ratio(s.key)])),
      failures: res.failures,
    };
    results.push(row);
    const f = (x) => (x == null ? "n/a" : x.toFixed(1));
    log(`cycle ${c}: ${res.runner} ${res.ok ? "PASS" : "FAIL"} | ` + SCENARIOS.map((s) =>
      `${s.label}: main ${f(row.main[s.key])} head ${f(row.head[s.key])} (x${row.ratio[s.key]?.toFixed(3) ?? "n/a"})`).join(" | "));
  }
  writeFileSync(join(out, "summary.json"), JSON.stringify(results, null, 1));
  log(JSON.stringify({ cycles: results.length, passed: results.filter((r) => r.ok).length }));
}

/** CLI: refuse a non-local target before docker or k6 starts. Returns the exit code. */
export function main(env, runner = run, error = (s) => process.stderr.write(s)) {
  let cfg;
  try {
    cfg = config(env);
  } catch (e) {
    error(`budgets-abba: ${e.message}\n`);
    return 2;
  }
  runner(cfg);
  return 0;
}

const entry = (() => {
  try {
    return realpathSync(fileURLToPath(import.meta.url)) === realpathSync(process.argv[1] ?? "");
  } catch {
    return false;
  }
})();
if (entry) process.exitCode = main(process.env);
