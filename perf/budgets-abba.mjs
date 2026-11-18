// #706 (ADR-0039): the budgets job's same-runner k6 A/B, on a local stack. Runs perf/positions.js in ABBA order
// (main, head, head, main) against two local apps that share one seeded database, CYCLES times, and judges each
// cycle with .github/scripts/budgets-gate.mjs exactly as CI does. Local stack only (root AGENTS.md): never Render,
// Neon or production, and only with a throwaway account created locally with Desk.UserAdmin.
//
//   MAIN_URL=http://localhost:8181 HEAD_URL=http://localhost:8180 DESK_EMAIL=… DESK_PASSWORD=… \
//     CYCLES=5 OUT=perf/out/abba node perf/budgets-abba.mjs
//
// Both apps need the per-user limit raised for the run (RATE_LIMIT_PER_USER_PER_MIN / _BURST), as in CI.
// Prints one line per cycle (per-arm mean p95s, head/main ratio, runner class, gate verdict) and a JSON summary.
// OUT must be a directory Docker can mount: with colima only the home directory is shared into the VM, so keep the
// default (perf/out/abba, gitignored); a /tmp path mounts as an empty directory and every round reads as "no summary".
import { spawnSync } from "node:child_process";
import { mkdirSync, openSync, readFileSync, writeFileSync } from "node:fs";
import { join, resolve } from "node:path";
import { evaluate, readRounds, render, SCENARIOS } from "../.github/scripts/budgets-gate.mjs";

const env = (k, d) => {
  const v = process.env[k] ?? d;
  if (v == null || v === "") throw new Error(`${k} is required`);
  return v;
};
const MAIN_URL = env("MAIN_URL");
const HEAD_URL = env("HEAD_URL");
const CYCLES = Number(env("CYCLES", "1"));
const OUT = resolve(env("OUT", "perf/out/abba"));
const ORDER = ["main", "head", "head", "main"];
const k6Image = /^FROM (\S+)/m.exec(readFileSync(new URL("../deploy/ci-images/k6/Dockerfile", import.meta.url), "utf8"))[1];
const script = new URL("./positions.js", import.meta.url).pathname;
// Inside the k6 container, localhost is the container: reach the host's ports through host.docker.internal.
const inContainer = (u) => u.replace("//localhost", "//host.docker.internal").replace("//127.0.0.1", "//host.docker.internal");

const results = [];
for (let c = 1; c <= CYCLES; c++) {
  const dir = join(OUT, `cycle-${c}`);
  mkdirSync(dir, { recursive: true });
  ORDER.forEach((arm, i) => {
    const n = i + 1;
    const url = arm === "main" ? MAIN_URL : HEAD_URL;
    const r = spawnSync("docker", [
      // As in CI: k6 writes the summary as this user, so the mounted directory needs no extra permissions.
      "run", "--rm", "-i", "--user", `${process.getuid()}:${process.getgid()}`,
      "--add-host=host.docker.internal:host-gateway", "-v", `${dir}:/out`,
      "-e", `BASE_URL=${inContainer(url)}`, "-e", "DESK_EMAIL", "-e", "DESK_PASSWORD",
      "-e", `SUMMARY_JSON=/out/round-${n}-${arm}.json`, k6Image, "run", "--quiet", "-",
    ], { stdio: [openSync(script, "r"), "pipe", "inherit"], encoding: "utf8" });
    writeFileSync(join(dir, `round-${n}-${arm}.rc`), `${r.status ?? 1}\n`);
    process.stderr.write(`cycle ${c} round ${n} ${arm}: exit ${r.status}\n${r.stdout ?? ""}`);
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
  console.log(`cycle ${c}: ${res.runner} ${res.ok ? "PASS" : "FAIL"} | ` + SCENARIOS.map((s) =>
    `${s.label}: main ${f(row.main[s.key])} head ${f(row.head[s.key])} (x${row.ratio[s.key]?.toFixed(3) ?? "n/a"})`).join(" | "));
}
writeFileSync(join(OUT, "summary.json"), JSON.stringify(results, null, 1));
console.log(JSON.stringify({ cycles: results.length, passed: results.filter((r) => r.ok).length }));
