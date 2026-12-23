# ADR-0039: The budgets k6 gate compares main and head on one runner (ABBA), with the absolute budget where the runner can measure it

- **Status:** Accepted. Policy B was chosen by Tech Coordinator on 2026-11-18 and accepted by Helms in the governance review of PR #722 at `8dda5aa0` (comment 6994551750), on Leo's behalf under the 2026-10-07 delegation. Helms required the H722-01 risks; head-only blocking (A-722-1) was added after Archie's review. Any change to the 2.0 ms line, the × 1.15 + 10 ms bound or the head-only rule needs an amendment to this ADR. Leo can take the decision back.
- **Date:** 2026-11-18
- **Phase / PR:** [workflows] follow-up (#706; data from #707)

## Context

`budgets` runs `perf/positions.js` (k6, 1 VU, 3 × 30 s: Risk MISS, HIT, All MISS) once against the head's compose stack seeded at scale 1.0, and since #87 a p95 over 150 / 15 ms fails it. k6 is the budget gate; the Performance Lab is a demo and a first look ([ADR-0028](0028-performance-lab-switches-and-measurement.md)). `budgets` is a required check on `main` (ruleset 25285930), so it gates both merging and deploying.

The hosted runner pool is **multi-modal**. The same code lands in distinct bands, and every scenario and every step moves together, including steps with no PR code in them. The table counts 123 CI runs from 2026-11-11 to 11-18 (`gh run list` and the k6 job logs, read-only):

| Runner band (main-arm HIT p95) | Runs | Risk MISS p95 ms | All MISS p95 ms | Seed step s |
|---|---:|---:|---:|---:|
| 1.0–1.3 ms | 11 | 32.1–39.3 | 70.0–84.9 | 13–17 |
| 1.4–1.9 ms | 46 | 33.7–75.8 | 76.7–140.1 | 12–20 |
| 2.0 ms | 36 | 47.0–77.1 | 107.3–150.1 | 15–26 |
| 2.1–2.3 ms | 16 | 49.0–100.7 | 115.2–197.4 | 18–26 |
| 2.8–3.1 ms | 14 | 111.1–141.7 | 190.5–282.1 | 21–26 |

From 2026-11-16, 23 of 31 runs were red on All MISS. That count includes main itself (c655dcb8, 266.9 ms, run 44193175726, so Deploy #338 was skipped), docs-only PRs (#704 at 265.9 and 194.6) and nine Dependabot bumps that cannot reach the request path (189.6–282.1). Only 6 of those 31 runs had HIT p95 under 2.0 ms, and all 6 passed. Re-running a red job usually lands it on another slow runner. Under the README §10 rule (one re-run, then a P1), two slow runners in a row on unchanged code wrongly trigger the P1 path.

Constraints: no budget value changes (README §10, ADR-0018 spirit), nothing loosened, a real regression must still fail (a deliberately slowed fixture proves it), job name `budgets` unchanged (ruleset), pinned actions, least privilege, no new secrets.

## Options considered

1. **Same-runner A/B (chosen).** Build main's image (`HEAD^1`) beside the head's on the same runner, against the same seeded database, and run k6 in ABBA order (main, head, head, main). Gate the head on a relative bound against main, which a slow runner slows equally.
2. **Runner calibration.** Run a CPU micro-benchmark at job start and normalise against it, or re-run k6 in-job on a slow runner. The micro-benchmark doesn't measure what slows k6 here: the seeder and `dotnet build` also slow down 1.5–2×, so the bottleneck is I/O and the host, not one CPU loop. A re-run in-job lands on the same slow runner.
3. **Median of N k6 runs** of the head alone. This narrows the noise inside one runner band but not the gap between bands (130 vs 265 ms is not noise). Considered as an add-on to option 1 (below).
4. **A larger or dedicated runner for `budgets`.** Larger hosted runners are a paid feature on a personal account; a self-hosted runner adds an always-on machine and a trust boundary. Rejected on cost and the free-tier rule.

Within option 1, three policies for the 150 ms absolute budget were put to Tech Coordinator:

- **A: absolute budget as a warning only.** It never blocks in CI, and the relative gate blocks everywhere. Rejected: a slow drift of main past 150 ms would never block on any runner, which loosens README §10 in effect.
- **B (chosen): absolute budget blocks only on a fast-class runner.** The 150 ms MISS budget blocks when main's mean HIT p95 is under 2.0 ms. On a slow-class runner it is reported as *inconclusive* with a `::warning::`. The relative bound, HIT < 15 ms and the checks block on every runner.
- **C: absolute budget blocks on main's arm everywhere.** Rejected with data: main itself measures up to 197 ms on the 2.1–2.3 ms band and 190–282 ms on the 2.8–3.1 ms band (30 of 123 runs, and most runs since 11-16), so C keeps PRs and main red exactly as today.

## Evaluation

### The gate (`.github/scripts/budgets-gate.mjs`, run from main's checkout)

Only the head arm can fail the gate (A-722-1, Archie's review). On a push to `main` the head is the new main, so main's own push run is what blocks on main's breaches.

| Check (head arm) | Blocks on |
|---|---|
| Every head round finished (k6 exit 0 or 99) with a summary, checks > 0 and 0 failed, every p95 present | every runner |
| Per MISS scenario: head p95 ≤ main p95 × 1.15 + 10 ms (means of each arm's two rounds) | every runner with a usable main arm |
| Head HIT p95 < 15 ms | every runner |
| Head MISS p95 < 150 ms | fast-class runner (main HIT p95 < 2.0 ms), or no usable main arm |
| Head MISS p95 < 150 ms | slow-class runner: `::warning::` "inconclusive", not a pass mark |
| Main arm: a MISS over 150 ms, a HIT over 15 ms, a failed check, a crash or a missing p95 | never: a `::warning::` that names main ("main is red, which main's own push run reports") |

Three rules keep it from being looser than #87:

- **The head arm meets 150 ms on a fast runner.** Without this, a PR could pass the relative bound at 159 ms against main's 130 ms, and main's own push run would then go red on the next fast runner.
- **The runner class comes from main's arm only,** so a head that slows HIT down cannot reclassify the runner as slow and escape the absolute check.
- **No usable main arm means no comparison and no class.** If any main round crashed, failed a check or lacks a p95, the head is judged by every absolute budget, as under #87. The head never passes without being judged.

**Why main's breaches don't block a PR (A-722-1).** If they did, then once main breached (say All MISS 160 ms on a fast runner), the PR that fixes it forward (120 ms on the same runner) would fail on main's 160 ms. `budgets` is required, so nothing short of a ruleset bypass would unblock main, and every unrelated PR on a fast runner would be red for main's state too. Main's push run already reports the breach on main's own commit, and README §10's fix-forward rule takes it from there.

**Why 2.0 ms.** Every one of the 57 CI runs with HIT p95 < 2.0 ms measured All MISS ≤ 140.1 ms; none breached. The 2.0 ms band itself is mixed (107–150 ms, one run at 150.1), and so is 2.1 ms (112–197 ms), so the line sits where the historical data shows no breach on unchanged code. The cost is that a 2.0 ms runner (about 30% of history) reports the budget instead of enforcing it. The relative bound still holds there.

**Why × 1.15 + 10 ms.** The bound has to clear the A/A noise of one runner and still catch a regression the old gate would have caught:

- On a fast runner, main at 130 ms All MISS gives a bound of 159.5 ms, but the 150 ms absolute check is tighter there and still applies. For Risk MISS, main at 75 ms gives a bound of 96.3 ms: a regression of about 21 ms or more fails.
- On the slowest band, main at 265 ms gives a bound of 314.8 ms. The head must be ≥ 19% slower than main to fail, against an A/A spread measured below.

### Local A/A and the slowed fixture (perf/budgets-abba.mjs)

**Machine:** Apple-silicon laptop, colima VM (4 vCPU, 8 GB) shared with other agents' stacks, compose project `abba706` seeded at scale 1.0 (342 MB, seed 41 s). The main arm is `origin/main` c655dcb8; the head arm runs the same app code (this PR changes only `.github/`, `perf/` and docs), so main vs head is an A/A test. The slowed fixture is a scratchpad-only copy of main with `await Task.Delay(30, ct)` on the positions MISS path (never committed). On a quiet VM main's HIT p95 is 1.4–1.8 ms (fast class); while other agents load it, 2.0–4.3 ms (slow class), so the local runs exercise both branches. k6 read its numbers from its own handleSummary text: with colima only the home directory is shared into the VM, so a summary directory under `/tmp` arrives empty (the script's default output directory is inside the repo for that reason).

**How to reproduce:**

```
docker compose -p abba706 --env-file <scratch>/abba.envfile -f docker-compose.yml -f <scratch>/abba-local.yml up -d --build --wait
#   abba-local.yml: postgres 55462, app (head) 8180, app_main 8181 and app_slow 8182, each extending `app`
#   with RATE_LIMIT_PER_USER_PER_MIN / _BURST raised, as in CI
dotnet ef database update --project src/Desk.Data --startup-project src/Desk.Data
dotnet run -c Release --project src/Desk.Seeder -- --force --scale 1.0 --cap-mb 1024
dotnet run -c Release --project src/Desk.UserAdmin -- add --email abba706@example.com --role viewer --expires 2099-12-31
MAIN_URL=http://localhost:8181 HEAD_URL=http://localhost:8180 DESK_EMAIL=… DESK_PASSWORD=… CYCLES=5 node perf/budgets-abba.mjs
MAIN_URL=http://localhost:8181 HEAD_URL=http://localhost:8182 DESK_EMAIL=… DESK_PASSWORD=… CYCLES=3 node perf/budgets-abba.mjs
```

p95 in ms; each arm's value is the mean of its two rounds in one ABBA cycle (4 × 92 s). "Ratio" is head / main.

**A/A, quiet VM (3 cycles, 2026-11-18 evening):** every cycle passes, and the ratios stay well inside the bound.

| Cycle | Class | Risk main | Risk head | Ratio | HIT main | HIT head | All main | All head | Ratio | Gate |
|---:|---|---:|---:|---:|---:|---:|---:|---:|---:|---|
| 1 | fast | 19.7 | 22.6 | 1.15 | 1.4 | 1.5 | 60.1 | 62.1 | 1.03 | pass |
| 2 | fast | 24.9 | 21.0 | 0.84 | 1.7 | 1.7 | 67.4 | 68.5 | 1.02 | pass |
| 3 | fast | 22.8 | 22.7 | 0.99 | 1.5 | 1.5 | 59.7 | 56.7 | 0.95 | pass |

**A/A, VM shared with another agent's k6 run (5 cycles, same afternoon):** 4 of 5 pass. In cycle 1 the other agent's k6 load hit the head rounds: All MISS 638 and 354 ms on identical code, HIT 15.7 and 29.9 ms. This is the one risk the method can't remove: load from outside the job that hits one arm's rounds more than the other's. A hosted runner is a dedicated VM, so the risk there is host-level bursts. The README §10 one-re-run rule covers a single such run.

| Cycle | Class | Risk main | Risk head | Ratio | HIT main | HIT head | All main | All head | Ratio | Gate |
|---:|---|---:|---:|---:|---:|---:|---:|---:|---:|---|
| 1 | slow | 50.3 | 67.5 | 1.34 | 4.3 | 22.8 | 113.2 | 496.1 | 4.38 | FAIL (external load) |
| 2 | slow | 34.4 | 28.7 | 0.84 | 3.3 | 5.0 | 90.9 | 95.3 | 1.05 | pass |
| 3 | slow | 27.8 | 24.1 | 0.87 | 3.4 | 1.7 | 116.4 | 72.9 | 0.63 | pass |
| 4 | slow | 31.3 | 22.0 | 0.70 | 2.1 | 1.5 | 68.1 | 60.2 | 0.88 | pass |
| 5 | slow | 25.9 | 23.1 | 0.89 | 2.0 | 1.7 | 81.1 | 56.9 | 0.70 | pass |

**Deliberately slowed fixture (+30 ms per MISS; 3 cycles):** fails 3 of 3, on the relative bound, on both a fast-class and a slow-class cycle. In cycle 3, a noisy main round (All MISS 96.5 vs about 60 ms in the other cycles) hid the All MISS difference, and Risk MISS still caught it.

| Cycle | Class | Risk main | Risk slowed | Bound | All main | All slowed | Bound | Gate |
|---:|---|---:|---:|---:|---:|---:|---:|---|
| 1 | fast | 25.8 | 51.0 | 39.7 | 58.2 | 86.3 | 76.9 | FAIL (both) |
| 2 | fast | 22.5 | 63.3 | 35.9 | 59.9 | 103.8 | 78.8 | FAIL (both) |
| 3 | slow | 21.3 | 54.8 | 34.5 | 96.5 | 90.1 | 121.0 | FAIL (Risk) |

The old gate, run on this machine, would have passed the slowed fixture in all three cycles: every slowed p95 here is under 150 ms. The new gate fails it on any runner.

### Before and after: the CI flake rate

| | Before (#87, one run vs 150 ms) | After (this ADR) |
|---|---|---|
| Unchanged code, slow-class runner | red whenever main itself is > 150 ms: 23 of 31 runs since 11-16 | the head is compared with main on the same runner: green unless head > main × 1.15 + 10 ms (see A/A) |
| Unchanged code, fast-class runner | green (57 of 57 historical runs ≤ 140.1 ms) | green; the same 150 ms check, on both arms |
| A 30 ms MISS regression | red only when the runner happens to push it over 150 ms | red on any runner (slowed fixture above) |
| Job time | 188–330 s over 123 runs (median 217 s; since 11-16 median 267 s; k6 step 94–111 s) | about 10 min estimated: + a second image built in parallel with the first (+15–60 s), + 3 k6 rounds of 92 s (+276 s), + one /health wait. The PR's own first run gives the measured number |
| Median of N (3 ABBA cycles, 12 rounds) | n/a | about 16 min estimated; left out: ABBA already averages two rounds per arm, and the slow-band gap is not noise that more samples remove |

The ≥ 10-run acceptance on a no-op PR (issue #706) needs CI runs that agents can't trigger. Leo or Tech Coordinator collects it after merge, with the gate's own step-summary tables as the record.

## Decision

`budgets` measures main (`HEAD^1`) and the head on one runner in ABBA order, and main's copy of `budgets-gate.mjs` judges the four rounds:

- **Only the head arm blocks;** main's breaches are warnings that name main.
- **On every runner:** the relative bound (× 1.15 + 10 ms) per MISS scenario, head HIT < 15 ms and every head k6 check.
- **On a fast-class runner** (main HIT p95 < 2.0 ms), or with no usable main arm: the 150 ms MISS budgets on the head.
- **On a slow-class runner:** those budgets are reported as inconclusive.

A push to `main` runs the same comparison against the previous main. A main side without the script fails closed to the #87 rule. No budget value changes.

## Consequences

- **Easier:** a docs-only or Dependabot PR no longer goes red because it drew a slow runner. Main deploys again without manual re-runs. A regression is named in the step summary ("REGRESSION", the bound and both arms' means) instead of looking like runner noise.
- **Harder, and the risks we accept:**
  - The job is about twice as long (about 10 min instead of 4.5).
  - The main arm runs on the head's migrated schema, which the §14.4 expand/contract guarantee requires main's code to accept. A contract migration that breaks main's code shows as a "main is red" warning on the PR, and its head is then judged by the absolute budgets. That warning is the only early signal, not a block: the migration rules in `src/Desk.Data/AGENTS.md` and review stay the control.
  - **The rollout takes one push more than it looks (A-722-2, Archie).** The installing PR's own run falls back to the #87 rule, because its `HEAD^1` (main) has no gate script. The first push to `main` after the merge falls back too, for the same reason: its `HEAD^1` is the main from before the merge. On today's mostly slow runners that push may go red and skip its deploy. The second push after the merge is the first that the gate judges. Open PRs get the gate when their merge ref is rebuilt against the new main, which takes a new push; a re-run of an old run reuses its old merge commit.
  - **Fix forward stays open:** a PR that repairs a main over budget passes `budgets` as long as the head itself is within the gate. Main's red push run, not every PR, carries main's breach.
  - **Both arms run main's copy of `perf/positions.js`** (H722-02, A-722-3), failing closed when main has none. The load, the checks and the `handleSummary` file the gate reads then come from the same trusted side as the gate itself; `perf/` isn't a governed path, so the head's copy can't be trusted to measure the head. A PR that changes `perf/positions.js` is measured with main's copy until it merges, and its own push run is the first to use the new script. An API change that the k6 script asserts (a header, a response shape) therefore goes in steps: the API keeps the old behaviour as well (expand), then the script changes, then the old behaviour goes (contract). Otherwise main's script fails the head's checks.
  - A burst of external load during the head's rounds can still fail the relative gate (local A/A cycle 1, above). The README §10 first-breach rule (one re-run by Leo or Tech Coordinator) still applies.
  - **The absolute budget's only blocking path is the fast class (H722-01, Helms).** Two risks follow, and we accept both knowingly:
    1. **The fast class can disappear silently.** The class is "main's mean HIT p95 < 2.0 ms", and code and data move that number as well as the runner does: a bigger first block, more columns, a heavier HIT path. A legitimate change that lifts main's HIT p95 to 2.0 ms or more on every runner makes every run slow-class. The 150 ms MISS budget would then never block again, and nothing would say so; the relative bound would still catch each regression against its parent, but not a slow drift.
    2. **A drift past 150 ms can sit on `main` for several runs.** On a slow-class runner the absolute budget isn't enforced, so it waits for the next fast-class run. Fast class was 6 of 31 runs from 2026-11-16 to 11-18, against 57 of 123 over the whole week. So a main that drifts past 150 ms is caught within a few runs, not on the merge that caused it. Because only the head arm blocks (A-722-1), the push run that lands on a fast runner is the one that goes red, and README §10's fix-forward follows.
  - **The tripwire (follow-up issue, filed by Tech Coordinator):** on push-to-`main` runs, record the runner class from the gate's output, and raise an `::error::` (or open an issue) when none of the last **N = 15** consecutive push runs was fast-class. At this week's slow-heavy rate (fast 19%), 15 slow pushes in a row happen by chance about 4% of the time (0.81^15); at the week's overall rate (46%), about 0.01%. A trip means either the pool has changed or the code has moved main's HIT. Either way `FAST_HIT_P95_MS` is re-validated against fresh CI data in an ADR amendment, never quietly raised. This PR doesn't add the tripwire: it needs state across runs, such as the run history or an artifact, which is a design of its own.
- **Revisit when:**
  - the runner pool changes shape (the bands move or the fast class disappears for a week);
  - the A/A spread on CI exceeds the bound (a false REGRESSION on a docs-only PR);
  - or larger runners become free.
