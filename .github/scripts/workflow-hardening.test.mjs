import { test } from "node:test";
import assert from "node:assert/strict";
import { existsSync, mkdirSync, mkdtempSync, readdirSync, readFileSync, writeFileSync } from "node:fs";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { spawnSync } from "node:child_process";

// Budgets and e2e job hardening (#137, #139, #155, #256 items 2-3, #257): the throwaway
// passwords stay out of build output, logs and artifacts; containers can't write the runner's
// file commands; the stack fails closed when it never comes up; k6 failures say why.
const dir = new URL("../workflows/", import.meta.url);
const WORKFLOWS = readdirSync(dir)
  .filter((f) => f.endsWith(".yml"))
  .map((f) => [f, readFileSync(new URL(f, dir), "utf8")]);
const CI = WORKFLOWS.find(([f]) => f === "ci.yml")[1];

const jobBlock = (yml, id) => {
  const m = new RegExp(`^  ${id}:\\n([\\s\\S]*?)(?=^  [a-z][\\w-]*:\\n|^\\S|(?![\\s\\S]))`, "m").exec(yml);
  assert.ok(m, `job ${id} not found`);
  return m[1];
};
const stepBlock = (job, name) => {
  const start = job.indexOf(`- name: ${name}`);
  assert.ok(start >= 0, `step "${name}" not found`);
  const rest = job.slice(start + 1);
  const end = rest.search(/\n {6}- /);
  return end < 0 ? job.slice(start) : job.slice(start, start + 1 + end);
};
const BUDGETS = jobBlock(CI, "budgets");
const E2E = jobBlock(CI, "e2e");

test("#257: no workflow mounts RUNNER_TEMP (or the runner's file commands) into a container", () => {
  for (const [f, yml] of WORKFLOWS) {
    assert.doesNotMatch(yml, /-v\s+"?(\$RUNNER_TEMP|\$\{RUNNER_TEMP\}|\$\{\{\s*runner\.temp\s*\}\})"?:/, f);
    assert.doesNotMatch(yml, /_runner_file_commands/, f);
  }
  // k6 gets its own results directory, and the summary reads from it.
  const k6 = stepBlock(BUDGETS, "API latency p95 (k6)");
  assert.match(k6, /mkdir -p "\$RUNNER_TEMP\/k6"/);
  assert.match(k6, /-v "\$RUNNER_TEMP\/k6":\/out /);
  assert.doesNotMatch(k6, /"\$RUNNER_TEMP\/k6\.json"/);
});

test("#257: every workspace mount into a container is read-only", () => {
  for (const [f, yml] of WORKFLOWS) {
    for (const m of yml.matchAll(/-v\s+("[^"]+"|\S+):(\S+)/g)) {
      if (/\$PWD|GITHUB_WORKSPACE|github\.workspace/.test(m[1])) assert.match(m[2], /:ro$/, `${f}: ${m[0]}`);
    }
  }
});

test("#256 item 3: every ::add-mask:: escapes % (the runner unescapes %25 in mask data)", () => {
  let n = 0;
  for (const [f, yml] of WORKFLOWS) {
    for (const m of yml.matchAll(/::add-mask::(\S*?)"/g)) {
      n++;
      assert.match(m[1], /^\$\{(\w+)\/\/%\/%25\}$/, `${f}: ${m[0]}`);
    }
  }
  assert.ok(n >= 5, `expected the 5 add-mask lines, found ${n}`);
  // The escape itself, run through bash: % becomes %25, the rest is unchanged.
  const r = spawnSync("bash", ["-c", 'v="a%25b%c"; printf %s "${v//%/%25}"'], { encoding: "utf8" });
  assert.equal(r.stdout, "a%2525b%25c");
});

test("#137: UserAdmin is built in its own step and never inside the password capture", () => {
  for (const [label, job] of [["budgets", BUDGETS], ["e2e", E2E]]) {
    const build = job.indexOf("dotnet build -c Release src/Desk.UserAdmin --nologo");
    const capture = job.indexOf("out=$(dotnet run -c Release --no-build --project src/Desk.UserAdmin -- add");
    assert.ok(build >= 0, `${label}: separate UserAdmin build step`);
    assert.ok(capture > build, `${label}: the capture runs --no-build after the build`);
    assert.doesNotMatch(job, /out=\$\(dotnet run(?![^)]*--no-build)/, `${label}: a capture without --no-build`);
    // Every capture (e2e has two since #278): unset right after the sed; an explicit error (not `test -n`) before the mask.
    const captures = job.split("out=$(dotnet run -c Release --no-build --project src/Desk.UserAdmin -- add").slice(1);
    assert.ok(captures.length >= 1, label);
    for (const after of captures)
      assert.match(after, /^[^\n]*\n\s+\w+=\$\(printf '%s\\n' "\$out" \| sed -n 's\/\^Password \(shown once, share it out of band\): \/\/p'\)\n\s+unset out\n\s+if \[ -z "\$\w+" \]; then echo "::error::Desk\.UserAdmin printed no (admin )?password line"; exit 1; fi\n\s+echo "::add-mask::/, label);
    assert.doesNotMatch(job, /echo "?\$out|printf '%s\\n' "\$out" \|(?! sed)/, `${label}: $out is never echoed`);
    assert.doesNotMatch(job, /test -n "\$(DESK_PASSWORD|pw)"/, label);
  }
});

test("#137: budgets sets the .NET telemetry and logo opt-outs at job level", () => {
  assert.match(BUDGETS, /^ {4}env:\n {6}DOTNET_CLI_TELEMETRY_OPTOUT: 1\n {6}DOTNET_NOLOGO: 1\n/m);
});

test("#139: /health waits fail closed and the redundant pg_isready loops are gone", () => {
  assert.doesNotMatch(CI, /pg_isready -U desk -d creditdesk && break/);
  for (const [label, job] of [["budgets", BUDGETS], ["e2e", E2E]]) {
    const waits = [...job.matchAll(/for _ in \$\(seq 1 60\); do curl[^\n]*\/health[^\n]*done(.*)/g)];
    assert.ok(waits.length >= 1, `${label}: a /health wait`);
    for (const w of waits) assert.match(w[1], /; \[ -n "\$ok" \] \|\| \{ echo "::error::app \/health never came up"; exit 1; \}/, label);
  }
  // The loop as written: 0 when /health answers, 1 with the error when it never does.
  const wait = /(ok=; for _ in \$\(seq 1 60\)[^\n]*)/.exec(BUDGETS)[1];
  const stub = (rc) => `curl() { return ${rc}; }; sleep() { :; }; ${wait}`;
  assert.equal(spawnSync("bash", ["-c", stub(0)]).status, 0);
  const down = spawnSync("bash", ["-c", stub(7)], { encoding: "utf8" });
  assert.equal(down.status, 1);
  assert.match(down.stdout, /::error::app \/health never came up/);
});

test("#155: the e2e artifact leaves out test-results (traces) and expires within 7 days", () => {
  const upload = E2E.slice(E2E.indexOf("uses: actions/upload-artifact@"));
  const withBlock = /with:\n((?: {10}.*\n)+)/.exec(upload)[1];
  assert.doesNotMatch(withBlock, /test-results/);
  assert.match(withBlock, /e2e\/playwright-report/);
  assert.match(withBlock, /docs\/screenshots/);
  const days = Number(/retention-days: (\d+)/.exec(withBlock)?.[1]);
  assert.ok(days >= 1 && days <= 7, `retention-days ${days}`);
});

test("#155: the login setup project never records a trace (the fill carries the password)", () => {
  const cfg = readFileSync(new URL("../../e2e/playwright.config.ts", import.meta.url), "utf8");
  assert.match(cfg, /\{ name: 'setup', testMatch: \/auth\\\.setup\\\.ts\/, use: \{ trace: 'off'(, screenshot: 'off')?(, video: 'off')? \} \}/);
  // #278: the admin's login setup, the same way.
  assert.match(cfg, /\{ name: 'admin-setup', testMatch: \/admin\\\.setup\\\.ts\/, use: \{ trace: 'off'(, screenshot: 'off')?(, video: 'off')? \} \}/);
});

test("#278: e2e creates a throwaway admin on its own database, masked, and hands Playwright only the env", () => {
  const step = stepBlock(E2E, "Migrate, seed (scale 0.2) and create a throwaway viewer and admin");
  const url = step.indexOf('export DATABASE_URL="Host=localhost;Port=5432;Database=creditdesk;Username=desk;Password=$POSTGRES_PASSWORD"');
  const admin = step.indexOf("out=$(dotnet run -c Release --no-build --project src/Desk.UserAdmin -- add --email e2e-admin@example.com --role admin --expires ");
  assert.ok(url >= 0 && admin > url, "the admin is created after DATABASE_URL points at the job's own compose Postgres");
  const after = step.slice(admin);
  assert.match(after, /echo "::add-mask::\$\{pw\/\/%\/%25\}"\n\s+echo "DESK_ADMIN_PASSWORD=\$pw" >> "\$GITHUB_ENV"/);
  // The job's only database is the compose stack: no secrets, no environment, no other connection string.
  assert.doesNotMatch(E2E, /\$\{\{\s*secrets\.|^ {4}environment:|neon|render\.com/im);
  assert.doesNotMatch(E2E, /DESK_ADMIN_PASSWORD:|Password=[^$]/);
  const playwright = stepBlock(E2E, "Playwright");
  assert.match(playwright, /^ {10}DESK_EMAIL: e2e@example\.com\n {10}DESK_ADMIN_EMAIL: e2e-admin@example\.com\n/m);
  assert.match(E2E, /^ {6}contents: read\n/m);
});

test("#278: gate-tests runs the security-headers tests, and each #67 script against the bar on its own", () => {
  const GATE = jobBlock(CI, "gate-tests");
  const headers = stepBlock(GATE, "Security headers check tests (#66, ≥80% line/branch)");
  assert.match(headers, /--test-coverage-lines=80 --test-coverage-branches=80/);
  assert.match(headers, /--test-coverage-include=perf\/security-headers\.mjs \\\n\s+perf\/security-headers\.test\.mjs/);
  const each = stepBlock(GATE, "Demo-session report and cache-memory fill tests, each script ≥80% line/branch (#67)");
  assert.match(each, /for script in perf\/demo-session-report\.mjs perf\/cache-memory\.mjs; do/);
  assert.match(each, /--test-coverage-lines=80 --test-coverage-branches=80/);
  assert.match(each, /--test-coverage-include="\$script" \\\n\s+perf\/demo-session-report\.test\.mjs/);
  assert.doesNotMatch(GATE + headers + each, /continue-on-error|\|\| true/);
});

test("#256 item 2, #706: k6 errors are rc-specific and the compose logs of both arms follow a k6 failure", () => {
  const k6 = stepBlock(BUDGETS, "API latency p95 (k6)");
  assert.match(k6, /^ {8}id: k6$/m);
  // The same-runner gate (#706) and its fail-closed fallback (the #87 messages).
  assert.match(k6, /if \[ "\$rc" -eq 1 \]; then\n\s+echo "::error::k6 p95 budgets: the same-runner gate failed/);
  assert.match(k6, /echo "::error::k6 budgets gate could not judge the rounds \(exit \$rc\)/);
  assert.match(k6, /if \[ "\$rc" -eq 99 \]; then\n\s+echo "::error::k6 p95 budgets: a threshold was crossed or a check failed \(exit 99\)/);
  assert.match(k6, /echo "::error::k6 did not complete \(exit \$rc: config, script or setup error\)/);
  assert.doesNotMatch(k6, /echo "k6 exit code: \$rc \(non-zero/);
  assert.match(BUDGETS, /- if: failure\(\) \|\| steps\.k6\.outcome == 'failure'\n {8}run: docker compose -f docker-compose\.yml -f "\$RUNNER_TEMP\/budgets-limits\.yml" -f "\$RUNNER_TEMP\/budgets-main-arm\.yml" logs\n/);
});

test("#706: the main arm is HEAD^1, built beside the head on this runner, and judged by main's gate script", () => {
  // HEAD and its parents only; HEAD^1 checked out under RUNNER_TEMP (outside the head's build context), fail closed.
  assert.match(BUDGETS, /persist-credentials: false\n {10}# HEAD and its parents: HEAD\^1 is the main arm \(#706\)\.\n {10}fetch-depth: 2\n/);
  const arm = stepBlock(BUDGETS, "Check out the main arm (HEAD^1)");
  assert.match(arm, /main_sha=\$\(git rev-parse --verify --quiet 'HEAD\^1\^\{commit\}'\) \|\| \{ echo "::error::HEAD has no first parent[^"]*"; exit 1; \}/);
  assert.match(arm, /git worktree add --detach "\$RUNNER_TEMP\/main" "\$main_sha"/);
  assert.match(arm, /echo "MAIN_SHA=\$main_sha" >> "\$GITHUB_ENV"/);
  // The main app extends the head's app service (no second connection string), on 8081, same raised limits.
  const svc = stepBlock(BUDGETS, "Main arm service on port 8081 (CI env only)");
  assert.match(svc, /extends:\n\s+file: "\$GITHUB_WORKSPACE\/docker-compose\.yml"\n\s+service: app\n/);
  assert.match(svc, /context: "\$RUNNER_TEMP\/main"\n\s+dockerfile: deploy\/Dockerfile\n\s+args:\n\s+APP_VERSION: "\$MAIN_SHA"/);
  assert.match(svc, /RATE_LIMIT_PER_USER_PER_MIN: "100000"\n\s+RATE_LIMIT_PER_USER_BURST: "100000"\n\s+ports: !override \["8081:8080"\]/);
  assert.doesNotMatch(svc, /Password|POSTGRES_PASSWORD|DATABASE_URL/);
  assert.match(BUDGETS, /run: docker compose -f docker-compose\.yml -f "\$RUNNER_TEMP\/budgets-limits\.yml" -f "\$RUNNER_TEMP\/budgets-main-arm\.yml" up -d --build\n/);
  // Order: main arm checked out, then the service file, then the one compose up.
  const at = (s) => BUDGETS.indexOf(s);
  assert.ok(at("- name: Check out the main arm") < at("- name: Main arm service") && at("- name: Main arm service") < at("up -d --build"));
  // ABBA, each round on its own summary file and exit code; the gate from the main side, never the head copy.
  const k6 = stepBlock(BUDGETS, "API latency p95 (k6)");
  assert.match(k6, /for arm in main head head main; do/);
  assert.match(k6, /if \[ "\$arm" = main \]; then port=8081; else port=8080; fi/);
  assert.match(k6, /-e SUMMARY_JSON="\/out\/round-\$n-\$arm\.json"/);
  assert.match(k6, /echo "\$round_rc" > "\$RUNNER_TEMP\/k6\/round-\$n-\$arm\.rc"/);
  assert.match(k6, /gate="\$RUNNER_TEMP\/main\/\.github\/scripts\/budgets-gate\.mjs"/);
  assert.doesNotMatch(k6, /node \.github\/scripts\/budgets-gate|node "?\.\/?\.github/);
});

/** The k6 step's script, dedented, with docker, curl and sleep stubbed: each round copies <arm>.json and exits <arm>.rc. */
function runK6Step({ gate, main, head, healthRc = 0, mainScript = true }) {
  const k6 = stepBlock(BUDGETS, "API latency p95 (k6)");
  const body = /\n {8}run: \|\n((?: {10}.*\n?|\s*\n)+)/.exec(k6)[1].split("\n").map((l) => l.slice(10)).join("\n");
  const tmp = mkdtempSync(join(tmpdir(), "k6-step-"));
  const fix = join(tmp, "fixtures");
  mkdirSync(fix);
  for (const [arm, r] of [["main", main], ["head", head]]) {
    writeFileSync(join(fix, `${arm}.rc`), String(r.rc));
    if (r.summary) writeFileSync(join(fix, `${arm}.json`), JSON.stringify(r.summary));
  }
  // Main's copy of the k6 script (H722-02): a marker the docker stub records from stdin.
  if (mainScript) {
    mkdirSync(join(tmp, "main/perf"), { recursive: true });
    writeFileSync(join(tmp, "main/perf/positions.js"), "// main-side k6 script\n");
  }
  if (gate) {
    mkdirSync(join(tmp, "main/.github/scripts"), { recursive: true });
    writeFileSync(join(tmp, "main/.github/scripts/budgets-gate.mjs"), readFileSync(new URL("./budgets-gate.mjs", import.meta.url)));
  }
  const stubs = [
    `docker() { case " $* " in *" version "*) echo "k6 stub"; return 0;; esac`,
    `  local f=""; for a in "$@"; do case "$a" in SUMMARY_JSON=/out/*) f="\${a#SUMMARY_JSON=/out/}";; esac; done`,
    `  local arm="\${f%.json}"; arm="\${arm##*-}"; cat >> "$FIX/stdin"`,
    `  if [ -f "$FIX/$arm.json" ]; then cp "$FIX/$arm.json" "$RUNNER_TEMP/k6/$f"; fi`,
    `  return "$(cat "$FIX/$arm.rc")"; }`,
    `curl() { return ${healthRc}; }; sleep() { :; }`,
  ].join("\n");
  const summary = join(tmp, "summary");
  writeFileSync(summary, "");
  const r = spawnSync("bash", ["--noprofile", "--norc", "-eo", "pipefail", "-c", `${stubs}\n${body}`], {
    cwd: new URL("../../", import.meta.url).pathname,
    env: { PATH: process.env.PATH, RUNNER_TEMP: tmp, GITHUB_STEP_SUMMARY: summary, FIX: fix, MAIN_SHA: "abc123" },
    encoding: "utf8",
  });
  const stdin = existsSync(join(fix, "stdin")) ? readFileSync(join(fix, "stdin"), "utf8") : "";
  const rounds = existsSync(join(tmp, "k6")) ? readdirSync(join(tmp, "k6")).sort() : [];
  return { status: r.status, out: r.stdout + r.stderr, summary: readFileSync(summary, "utf8"), rounds, stdin };
}
const K6_METRICS = JSON.parse(readFileSync(new URL("./fixtures/k6-handle-summary-metrics.json", import.meta.url), "utf8"));
const k6Summary = (risk, hit, all, fails = 0) => {
  const m = structuredClone(K6_METRICS);
  m["http_req_duration{scenario:miss}"].values["p(95)"] = risk;
  m["http_req_duration{scenario:hit}"].values["p(95)"] = hit;
  m.all_miss.values["p(95)"] = all;
  m.checks.values.fails = fails;
  return { metrics: m };
};

test("#706: the k6 step runs ABBA and passes unchanged code on a fast runner and on a slow one", () => {
  const fast = runK6Step({ gate: true, main: { rc: 0, summary: k6Summary(60, 1.5, 130) }, head: { rc: 0, summary: k6Summary(61, 1.5, 132) } });
  assert.equal(fast.status, 0, fast.out);
  assert.deepEqual(fast.rounds, ["round-1-main.json", "round-1-main.rc", "round-2-head.json", "round-2-head.rc", "round-3-head.json", "round-3-head.rc", "round-4-main.json", "round-4-main.rc"]);
  assert.match(fast.summary, /Rounds: 1 main, 2 head, 3 head, 4 main\./);
  assert.match(fast.summary, /Runner class: \*\*fast\*\*/);
  assert.match(fast.summary, /k6 gate: passed\./);
  assert.doesNotMatch(fast.summary, /^::/m);
  assert.doesNotMatch(fast.out, /::error::/);
  assert.match(fast.out, /::group::k6 round 1: main arm \(localhost:8081\)/);
  assert.match(fast.out, /::group::k6 round 2: head arm \(localhost:8080\)/);
  // The #706 slow band: main itself over 150 ms, k6 exit 99 from the absolute thresholds. Passes, with warnings.
  const slow = runK6Step({ gate: true, main: { rc: 99, summary: k6Summary(130, 2.9, 265) }, head: { rc: 99, summary: k6Summary(131, 2.9, 268) } });
  assert.equal(slow.status, 0, slow.out);
  assert.match(slow.summary, /inconclusive \(slow runner\)/);
  assert.match(slow.out, /^::warning::k6 budgets gate: MISS, All preset/m);
  assert.doesNotMatch(slow.out, /::error::/);
});

test("#706: the k6 step fails a regression, a fast-runner breach, a failed check and a crashed round", () => {
  const regression = runK6Step({ gate: true, main: { rc: 99, summary: k6Summary(130, 2.9, 265) }, head: { rc: 99, summary: k6Summary(175, 2.9, 268) } });
  assert.equal(regression.status, 1);
  assert.match(regression.summary, /\| MISS, Risk preset, whole book \| 130 \| 175 \| 159\.5 \| 150 \| REGRESSION \|/);
  assert.match(regression.out, /^::error::k6 budgets gate: MISS, Risk preset/m);
  assert.match(regression.out, /::error::k6 p95 budgets: the same-runner gate failed/);
  const breach = runK6Step({ gate: true, main: { rc: 0, summary: k6Summary(60, 1.5, 140) }, head: { rc: 99, summary: k6Summary(60, 1.5, 155) } });
  assert.equal(breach.status, 1);
  assert.match(breach.out, /head arm p95 155 ms is over the 150 ms budget on a fast-class runner/);
  const check = runK6Step({ gate: true, main: { rc: 0, summary: k6Summary(60, 1.5, 130) }, head: { rc: 99, summary: k6Summary(60, 1.5, 130, 3) } });
  assert.equal(check.status, 1);
  assert.match(check.out, /round 2 \(head\): 3 k6 check\(s\) failed/);
  const crash = runK6Step({ gate: true, main: { rc: 0, summary: k6Summary(60, 1.5, 130) }, head: { rc: 107 } });
  assert.equal(crash.status, 1);
  assert.match(crash.out, /round 2 \(head\): k6 produced no summary, k6 exit 107/);
});

test("#706: no gate on the main side fails closed to the #87 rule on every head round (exit 0, 99, 107)", () => {
  const ok = runK6Step({ gate: false, main: { rc: 99, summary: k6Summary(130, 2.9, 265) }, head: { rc: 0, summary: k6Summary(60, 1.5, 130) } });
  assert.equal(ok.status, 0, ok.out);
  assert.match(ok.summary, /has no \.github\/scripts\/budgets-gate\.mjs, so the same-runner gate can't run\. Fail closed/);
  assert.match(ok.summary, /\| round-1-main \| 99 \|\n\| round-2-head \| 0 \|\n\| round-3-head \| 0 \|\n\| round-4-main \| 99 \|/);
  assert.doesNotMatch(ok.out, /::error::/);
  const breach = runK6Step({ gate: false, main: { rc: 0, summary: k6Summary(60, 1.5, 130) }, head: { rc: 99, summary: k6Summary(60, 1.5, 155) } });
  assert.equal(breach.status, 99);
  assert.match(breach.out, /::error::k6 p95 budgets: a threshold was crossed or a check failed \(exit 99\)/);
  assert.doesNotMatch(breach.out, /did not complete/);
  const crash = runK6Step({ gate: false, main: { rc: 0, summary: k6Summary(60, 1.5, 130) }, head: { rc: 107 } });
  assert.equal(crash.status, 107);
  assert.match(crash.out, /::error::k6 did not complete \(exit 107: config, script or setup error\)/);
  assert.doesNotMatch(crash.out, /threshold was crossed/);
});

test("#706 H722-02: every round feeds k6 main's copy of perf/positions.js; none on the main side fails closed", () => {
  const ok = runK6Step({ gate: true, main: { rc: 0, summary: k6Summary(60, 1.5, 130) }, head: { rc: 0, summary: k6Summary(60, 1.5, 130) } });
  assert.equal(ok.status, 0, ok.out);
  assert.equal(ok.stdin, "// main-side k6 script\n".repeat(4));
  const none = runK6Step({ gate: true, mainScript: false, main: { rc: 0, summary: k6Summary(60, 1.5, 130) }, head: { rc: 0, summary: k6Summary(60, 1.5, 130) } });
  assert.equal(none.status, 1);
  assert.match(none.out, /::error::the main arm \(abc123\) has no perf\/positions\.js to measure with/);
  assert.equal(none.stdin, "");
  assert.deepEqual(none.rounds, []);
});

test("#706: the main arm's /health wait fails closed before any k6 round", () => {
  const down = runK6Step({ gate: true, healthRc: 7, main: { rc: 0, summary: k6Summary(60, 1.5, 130) }, head: { rc: 0, summary: k6Summary(60, 1.5, 130) } });
  assert.equal(down.status, 1);
  assert.match(down.out, /::error::app \/health never came up/);
  assert.deepEqual(down.rounds, []);
});

test("#87: the k6 step is blocking: no continue-on-error, so a p95 breach fails budgets", () => {
  const k6 = stepBlock(BUDGETS, "API latency p95 (k6)");
  assert.doesNotMatch(k6, /continue-on-error/);
  // k6's own exit code is the step's: nothing swallows a breach (exit 99) or a failed run.
  assert.doesNotMatch(k6, /\|\| true|^\s+exit 0$/m);
  assert.match(k6, /\n {10}exit "\$rc"\n/);
  assert.doesNotMatch(BUDGETS, /non-blocking|until #87/i);
});

const REVIEW = jobBlock(WORKFLOWS.find(([f]) => f === "claude-review.yml")[1], "review");
const UPLOAD_PIN = /uses: actions\/upload-artifact@([0-9a-f]{40}) # (v[\d.]+)/;

test("#463: the claude-review job is opt-in via CLAUDE_REVIEW_ENABLED and keeps its guards", () => {
  const cond = /^ {4}if: >-\n((?: {6}.*\n)+)/m.exec(REVIEW);
  assert.ok(cond, "review job has no folded if: block");
  const terms = cond[1].split("\n").map((l) => l.trim().replace(/ &&$/, "")).filter(Boolean);
  for (const t of [
    "vars.CLAUDE_REVIEW_ENABLED == 'true'",
    "github.event.pull_request.draft == false",
    "github.event.pull_request.head.repo.full_name == github.repository",
    "github.event.pull_request.user.login != 'dependabot[bot]'",
    "(github.actor == 'cursor[bot]' || !endsWith(github.actor, '[bot]'))",
  ]) assert.ok(terms.includes(t), `review if: is missing ${t}`);
  // Every term is AND-ed: an || at the top level would let the job run with the switch off.
  assert.equal(cond[1].trim().split("&&").length, terms.length);
  assert.match(REVIEW, /#463/);
});

test("#461: the review job uploads the execution output only after the review step failed and the scan was clean", () => {
  assert.match(stepBlock(REVIEW, "Claude review"), /^ {8}id: review$/m);
  const scan = stepBlock(REVIEW, "Scan the Claude execution output for secrets");
  assert.match(scan, /^ {8}id: scan$/m);
  assert.match(scan, /^ {8}if: failure\(\) && steps\.key\.outputs\.present == 'true' && steps\.review\.outcome == 'failure'$/m);
  assert.match(scan, /EXECUTION_FILE: \$\{\{ steps\.review\.outputs\.execution_file \}\}/);
  // The base commit's gitleaks config, read-only, and the same image pin as the ci.yml secrets job.
  assert.match(scan, /-v "\$PWD\/\.review-base\/\.gitleaks\.toml":\/config\/gitleaks\.toml:ro/);
  // ADR-0032: the image is the FROM line of the base copy of the gitleaks pin file (the PR can't pick its scanner),
  // the same file the ci.yml secrets job reads; no image literal in either workflow.
  assert.match(scan, /gitleaks_image=\$\(awk '\/\^FROM \/\{print \$2; exit\}' \.review-base\/deploy\/ci-images\/gitleaks\/Dockerfile\)/);
  assert.match(scan, /^ {14}"\$gitleaks_image" \\$/m);
  assert.match(stepBlock(CI, "gitleaks (full history of this SHA)"), /awk '\/\^FROM \/\{print \$2; exit\}' deploy\/ci-images\/gitleaks\/Dockerfile/);
  assert.doesNotMatch(scan + CI, /gitleaks\/gitleaks:\S+@sha256:/);
  const upload = stepBlock(REVIEW, "Upload the Claude execution output");
  assert.match(upload, /^ {8}if: failure\(\) && steps\.key\.outputs\.present == 'true' && steps\.review\.outcome == 'failure' && steps\.scan\.outputs\.clean == 'true'$/m);
  // Pinned to the same SHA and version as ci.yml's uploads.
  assert.deepEqual(UPLOAD_PIN.exec(upload).slice(1), UPLOAD_PIN.exec(CI).slice(1));
  assert.match(upload, /name: claude-review-output-\$\{\{ github\.event\.pull_request\.number \}\}-\$\{\{ github\.run_attempt \}\}/);
  assert.match(upload, /path: \$\{\{ runner\.temp \}\}\/claude-review-output\/claude-execution-output\.json$/m);
  assert.match(upload, /if-no-files-found: warn/);
  const days = Number(/retention-days: (\d+)/.exec(upload)?.[1]);
  assert.ok(days >= 1 && days <= 7, `retention-days ${days}`);
  // The job's permissions stay as they were: uploading needs none.
  assert.match(REVIEW, /permissions:\n {6}contents: read\n {6}pull-requests: write\n {4}steps:/);
});

test("#461: the scan step, run with a stub docker: clean, a job secret, a gitleaks finding, no file", () => {
  const scan = stepBlock(REVIEW, "Scan the Claude execution output for secrets");
  const body = /\n {8}run: \|\n((?: {10}.*\n?|\s*\n)+)/.exec(scan)[1].split("\n").map((l) => l.slice(10)).join("\n");
  const run = (content, dockerRc, basePin = true) => {
    const tmp = mkdtempSync(join(tmpdir(), "review-scan-"));
    const bin = join(tmp, "bin");
    mkdirSync(bin);
    if (basePin) {
      mkdirSync(join(tmp, ".review-base", "deploy", "ci-images", "gitleaks"), { recursive: true });
      writeFileSync(join(tmp, ".review-base", "deploy", "ci-images", "gitleaks", "Dockerfile"), `FROM ghcr.io/gitleaks/gitleaks:v1@sha256:${"0".repeat(64)}\n`);
    }
    writeFileSync(join(bin, "docker"), `#!/bin/sh\nexit ${dockerRc}\n`, { mode: 0o755 });
    if (content !== null) writeFileSync(join(tmp, "claude-execution-output.json"), content);
    const output = join(tmp, "output");
    writeFileSync(output, "");
    const r = spawnSync("bash", ["--noprofile", "--norc", "-eo", "pipefail", "-c", body], {
      cwd: tmp,
      env: { PATH: `${bin}:${process.env.PATH}`, RUNNER_TEMP: tmp, GITHUB_OUTPUT: output, KEY: "sk-test-key", TOKEN: "ghs_test" },
      encoding: "utf8",
    });
    const staged = join(tmp, "claude-review-output", "claude-execution-output.json");
    return { status: r.status, out: r.stdout, output: readFileSync(output, "utf8"), staged: existsSync(staged) };
  };
  const clean = run('[{"type":"result","is_error":true}]', 0);
  assert.equal(clean.status, 0);
  assert.equal(clean.output, "clean=true\n");
  assert.ok(clean.staged);
  for (const leak of ['"sk-test-key"', '"ghs_test"']) {
    const r = run(`[${leak}]`, 0);
    assert.equal(r.status, 1);
    assert.match(r.out, /::error::The Claude execution output contains a job secret; not uploaded\./);
    assert.equal(r.output, "");
    assert.ok(!r.staged);
  }
  const flagged = run("[]", 1);
  assert.equal(flagged.status, 1);
  assert.match(flagged.out, /::error::gitleaks flagged the Claude execution output; not uploaded\./);
  assert.equal(flagged.output, "");
  assert.ok(!flagged.staged);
  const missing = run(null, 0);
  assert.equal(missing.status, 0);
  assert.match(missing.out, /::warning::No Claude execution output at /);
  assert.equal(missing.output, "");
  // ADR-0032: no base pin file means no scanner image; the step fails closed and never reports clean.
  const noPin = run('[{"type":"result","is_error":true}]', 0, false);
  assert.notEqual(noPin.status, 0);
  assert.equal(noPin.output, "");
});

// #171 B7 (ADR-0020, docs/agents/review-restore.md): the restore steps are the page's blocks byte for byte,
// hooks are off with a canary around the action, and Skill/Agent/Task are denied.
test("#171: claude-review.yml carries §A and the scripts step verbatim, the hook canary and the new claude_args", () => {
  const runBody = (step) => /\n {8}run: \|\n((?: {10}.*\n?|\s*\n)+)/.exec(step)[1].split("\n").map((l) => l.slice(10)).join("\n").trimEnd();
  const page = readFileSync(new URL("../../docs/agents/review-restore.md", import.meta.url), "utf8");
  const [secA, scripts] = [...page.matchAll(/^```bash\n([\s\S]*?)\n```$/gm)].map((m) => m[1]);
  const marked = /^ {6}# agents-drift:restore-step:begin\n([\s\S]*?)^ {6}# agents-drift:restore-step:end$/m.exec(REVIEW)?.[1];
  assert.ok(marked, "restore markers missing");
  for (const [name, want] of [["Replace PR-controlled agent config with the base copies", secA], ["Restore scripts/agents from base", scripts]]) {
    const step = stepBlock(marked, name);
    assert.equal(runBody(step), want, `${name} differs from review-restore.md`);
    assert.match(step, /^ {8}shell: bash --noprofile --norc -euo pipefail \{0\}$/m);
    assert.match(step, /^ {8}if: steps\.key\.outputs\.present == 'true'$/m);
  }
  assert.match(stepBlock(marked, "Replace PR-controlled"), /^ {10}BASE_SHA: \$\{\{ github\.event\.pull_request\.base\.sha \}\}$/m);
  const order = ["Remove planted review directories", "Checkout trusted rules from the base commit", "Replace PR-controlled", "Restore scripts/agents", "Clear the hook canary", "Claude review\n", "Check the hook canary"];
  const at = order.map((n) => REVIEW.indexOf(`- name: ${n}`));
  assert.deepEqual([...at].sort((a, b) => a - b), at, `step order: ${order.join(" < ")}`);
  assert.ok(!at.includes(-1), "a restore or canary step is missing");
  assert.match(stepBlock(REVIEW, "Clear the hook canary"), /rm -f -- "\$RUNNER_TEMP\/agents-hooks-ran" "\$\{TMPDIR:-\/tmp\}\/agents-hooks-ran"/);
  const post = stepBlock(REVIEW, "Check the hook canary");
  assert.match(post, /^ {8}if: always\(\)$/m);
  for (const f of ["$RUNNER_TEMP", "${TMPDIR:-/tmp}"]) assert.ok(post.includes(`if [ -e "${f}/agents-hooks-ran" ]; then echo "::error::disableAllHooks not honoured`), f);
  const args = /^ {10}# agents-drift:claude-args\n {10}claude_args: \|\n((?: {12}.*\n)+)/m.exec(REVIEW)?.[1];
  assert.ok(args, "claude-args marker must sit directly above claude_args");
  assert.match(args, /^ {12}--settings '\{"disableAllHooks": true\}'$/m);
  assert.match(args, /^ {12}--permission-mode default$/m, "claude-code-action >= 1.0.273 defaults to auto mode; default keeps --allowedTools strict (H709-01)");
  assert.match(args, /^ {12}--disallowedTools "Read\(\.\/\.git\/\*\*\),Grep\(\.\/\.git\/\*\*\),Glob\(\.\/\.git\/\*\*\),Read\(\.\/\.review-base\/\.git\/\*\*\),Grep\(\.\/\.review-base\/\.git\/\*\*\),Glob\(\.\/\.review-base\/\.git\/\*\*\),Skill,Agent,Task"$/m);
  assert.doesNotMatch(/--allowedTools "([^"]*)"/.exec(args)[1], /\b(Skill|Agent|Task)\b/);
});

// The ci-jobs.mjs ban list: any import, or a process, worker, vm or eval route (#500 review, #505).
const CI_JOBS_BANNED = /^\s*import\b|\bimport\s*\(|\brequire\s*\(|child_process|worker_threads|node:vm|eval\(|Function\(|process\./m;

// ADR-0026 parse-only invariant: ci-wiring (base) runs the base copy of this file against a
// PR's ci.yml, so it may only parse. The protected job repeats this grep on the base copy.
test("#451: ci-wiring.test.mjs imports only node:test, node:assert/strict, node:fs and ./ci-jobs.mjs, and never spawns", () => {
  const src = readFileSync(new URL("./ci-wiring.test.mjs", import.meta.url), "utf8");
  assert.doesNotMatch(src, /child_process|worker_threads|node:vm|import\(|eval\(|Function\(/);
  const imports = src.split("\n").filter((l) => /^import /.test(l));
  assert.ok(imports.length >= 4);
  for (const l of imports) assert.match(l, /from "(node:test|node:assert\/strict|node:fs|\.\/ci-jobs\.mjs)";$/, l);
  assert.doesNotMatch(src, /\brequire\s*\(|process\.binding|createRequire/);
  // Its one local import has no imports of its own, so nothing it loads can spawn (#500 review).
  const jobs = readFileSync(new URL("./ci-jobs.mjs", import.meta.url), "utf8");
  assert.doesNotMatch(jobs, CI_JOBS_BANNED);
});

// #505 (a): the fixtures for the ban list above.
test("#505: the ci-jobs.mjs ban list rejects any import or process route (fixtures)", () => {
  const ok = readFileSync(new URL("./ci-jobs.mjs", import.meta.url), "utf8");
  assert.doesNotMatch(ok, CI_JOBS_BANNED);
  for (const bad of [
    'import { execFileSync } from "node:child_process";',
    'import { readFileSync } from "node:fs";',
    '  import * as cp from "child_process";',
    'export const JOBS = await import("node:child_process");',
    'const cp = require("child_process");',
    'import { Worker } from "node:worker_threads";',
    'import vm from "node:vm";',
    'export const JOBS = eval("{}");',
    'export const JOBS = Function("return 1")();',
    'export const JOBS = process.env.JOBS;',
  ]) assert.match(`${ok}\n${bad}\n`, CI_JOBS_BANNED, bad);
});

// #451: `ci-wiring (base)` is a required base-run check name; a head job with the same name
// could satisfy it (ADR-0026 residual, U18). Only agents-governance.yml may use it.
test("#451: no workflow but agents-governance.yml has a job id or name containing ci-wiring", () => {
  for (const [f, yml] of WORKFLOWS) {
    if (f === "agents-governance.yml") continue;
    // Any indent, quoted or not, block or flow (#504 review): no key and no name: value that
    // contains ci-wiring. Comment lines are skipped; run: text such as the test file path is not a key.
    const code = yml.split("\n").filter((l) => !/^\s*#/.test(l)).join("\n");
    assert.doesNotMatch(code, /^\s*(-\s+)?["']?[\w.-]*ci-wiring[\w.-]*["']?\s*:/im, `${f}: a key containing ci-wiring`);
    assert.doesNotMatch(code, /["']?\bname["']?\s*:[^\n]*ci-wiring/i, `${f}: a name containing ci-wiring`);
  }
  // The rule's own fixtures: the forms a 2-space, unquoted match would miss.
  const re = /["']?\bname["']?\s*:[^\n]*ci-wiring/i;
  for (const spoof of ['    "name": ci-wiring (base)', "      name: ci-wiring (base)", "  x: {name: ci-wiring (base)}"]) assert.match(spoof, re);
  assert.match('    "ci-wiring":', /^\s*(-\s+)?["']?[\w.-]*ci-wiring[\w.-]*["']?\s*:/im);
});
