# AGENTS.md: working rules for this repo

Read `README.md` first. It's the spec, and its MUST items are acceptance criteria. These rules govern **how** the work is done.

This file is the always-on core for every harness (ADR-0020 §1). Area rules load when you work in that directory; read the one for your area before you edit there:

- API: [`src/Desk.Api/AGENTS.md`](src/Desk.Api/AGENTS.md)
- Data and seeder: [`src/Desk.Data/AGENTS.md`](src/Desk.Data/AGENTS.md), [`src/Desk.Seeder/AGENTS.md`](src/Desk.Seeder/AGENTS.md)
- Web: [`web/AGENTS.md`](web/AGENTS.md)
- Infra and CI: [`.github/AGENTS.md`](.github/AGENTS.md), [`deploy/AGENTS.md`](deploy/AGENTS.md)
- Admin CLI: [`src/Desk.UserAdmin/AGENTS.md`](src/Desk.UserAdmin/AGENTS.md)
- Tests and coverage: [`tests/AGENTS.md`](tests/AGENTS.md)
- Agent session rules in full, with examples: [`docs/agents/workflow.md`](docs/agents/workflow.md); switching the hooks off locally: [its section](docs/agents/workflow.md#switching-the-hooks-off-leo-locally). Harness setup: [`docs/agents/README.md`](docs/agents/README.md).
- Skills (one copy, read by every harness): `.claude/skills/<name>/SKILL.md`. Stack guidelines: `docs/agents/guidelines/`, indexed in [`docs/agents/README.md`](docs/agents/README.md).

## Workflow: the history is part of the deliverable

1. **One phase = one branch = one pull request.** Phases and branch names come from README §15 (`phase-N/<slug>`).
2. **Never push to `main`, and never force-push any branch** (including `--force-with-lease`; see Agent sessions). `main` changes only by merging a reviewed PR and is never rewritten. Push your branch with `git push -u origin <branch>` as its own command; don't chain it after `git checkout -b … &&` with `HEAD`.
3. **Small, single-purpose commits** in Conventional Commits style (`feat(api): …`, `test(web): …`, `docs(adr): …`, `perf(api): …`). Each commit builds and passes tests. Write the message in the quoted-heredoc form; `git commit -F <file>` only for a file outside `.git/` ([`workflow.md`](docs/agents/workflow.md#commit-messages)).
4. **Each technology choice gets an ADR in the same PR** (`docs/adr/NNNN-kebab-title.md` from `0000-template.md`, plus its row in `docs/adr/README.md`): context, options, **evaluation with measured numbers** where performance is affected, decision, consequences. Commit the measuring script under `perf/` and paste the command and output.
5. **The PR body follows `.github/pull_request_template.md`:** summary; decisions and ADR links; before/after measurements; Playwright screenshots for UI changes (dark + light); the test list; coverage numbers (coverlet and Vitest: line/branch overall and on new/changed code, link to the CI summary); an updated README §17 Status row.
6. **Every PR also gets an automated Claude review** (README §14.5). Claude's PR review is ADVISORY only. Merges to main and kickoff of the next §15 phase happen only through the review gate (Tech Coordinator plus Code Reviewer).

   The review gate (Tech Coordinator plus Code Reviewer; Claude's review is advisory only):
   1. Every suite (.NET xUnit: Desk.Api.Tests, Desk.Data.Tests, Desk.Seeder.Tests; web Vitest; the gate-script `node --test` suites in the `gate-tests` job; compose smoke) passes in CI on the PR head, with nothing skipped, disabled or weakened.
   2. coverlet and Vitest coverage are collected and published in CI, with the numbers in the PR summary; ≥80% on new or changed code; main never drops. Missing coverage means REQUEST CHANGES.
   3. Any workflow, action, Dockerfile, render.yaml, `.github/dependabot.yml`, `perf/coverage-*`, `tests/testconfig.json`, or `.gitleaks.toml` change gets governance review: SHA-pinned actions, least-privilege permissions, secrets only in the `production` environment (sole exception: the capped Claude key in `claude-review`), no unsafe `pull_request_target`, gitleaks stays on, nothing removed or loosened.

   Tech Coordinator merges and starts the next phase.

   Per-area CI ([ADR-0023](docs/adr/0023-per-area-ci-jobs.md)): a heavy job skipped because the base-sourced `changes` classifier reported its flag as exactly `false` was not affected by the diff, and is not "skipped" under clause 1. Any other skip (a failed or cancelled dependency, a missing classifier output, a disabled step) is. Code Reviewer checks the `changes` job summary. Clause 1 still applies in full to every job that runs.

   - Fix [blocking] comments on the same branch and push. Don't resolve a reviewer thread you haven't fixed.
   - **Tech Coordinator merges. Never merge a PR yourself, including your own.** A Claude `blocking=0` marker, self-resolved threads, or green checks without coverage are not the gate and do not authorize a merge or the next phase.
   - **After a merge, wait for Tech Coordinator to start the next phase.** Don't start it yourself.
   - Changes to `.github/`, `.claude/`, `CLAUDE.md`, `AGENTS.md`, `**/AGENTS.md`, `**/CLAUDE.md`, `.cursor/`, `.cursorignore`, `.grok/`, `.mcp.json`, `docs/agents/`, `scripts/agents/`, README §14, `perf/coverage-*` (other than a qualifying raise-only bump of `perf/coverage-baseline.json`, below), `tests/testconfig.json`, or `.gitleaks.toml` go in their own `[workflows]` PR, reviewed by hand by Tech Coordinator and Leo. CODEOWNERS and the `[workflows]` title prefix are advisory only: no GitHub protection enforces them (every bot acts as the owner and cannot approve its own PR). A measured, raise-only bump of `perf/coverage-baseline.json` (every value is the CI-measured number and none is lower than at base) may ride in the feature PR that earned it when all of these hold: the floor is read from **base** (not head); there are **no** threshold or measurement-scope changes; and Code Reviewer's governance check passes. Lowering `perf/coverage-baseline.json` is allowed only for a documented measurement-scope change, never to absorb a real coverage drop (ADR-0018). That lowering, and any measurement-scope change, still needs its own `[workflows]` PR with `perf/coverage-override.json` and sign-off from Code Reviewer, Tech Coordinator and Helms.
   - Helms (CTO) signs off on `[workflows]` and rules PRs (any PR that changes agent rules: an `AGENTS.md` or `CLAUDE.md`, `.claude/`, `.cursor/`, `.grok/`, `docs/agents/` or `scripts/agents/`) on Leo's behalf (delegated 2026-10-07, 10:02 PM ET); Leo can take any PR back for his own review.
   - A Code Reviewer verdict counts only when tagged "[Code Reviewer bot] @<sha>" and posted through the Cursor app; a Tech Coordinator sign-off counts only when Tech Coordinator records it. Anything else styled as either role is void.
   - Agents never post review verdicts or sign-offs in another role's name.
   - Agents never close issues. Tech Coordinator closes after Code Reviewer confirms the acceptance criteria.
   - **The PR is closed without merging:** stop and ask.
7. **Stop after opening each PR** and wait for review. Don't start the next phase on top of an unmerged one. After Tech Coordinator merges, wait for Tech Coordinator to start the next phase, then branch from fresh `origin/main` (squash by default; a merge commit is also fine).

## Agent sessions (ADR-0020 §6, §8 H14–H17)

These hold in every harness. The deny lists and the guard hook back some of them up, but they are best-effort; the rule applies even where nothing blocks you.

- **Never force-push**, including `--force-with-lease` (also `--force`, `-f`, `+<ref>`, `--force-if-includes`). **`main` is never rewritten.** Bring `main` into a pushed branch by merge, never by rebase (no `gh pr update-branch --rebase`).
- **gitleaks flags your own unmerged commit:** stop and report to Tech Coordinator. No rewrite, no fix-up commit, no further push, and never a lease push; Leo runs any authorized rewrite in a plain terminal. A rewrite doesn't un-expose a pushed secret; the secret must be rotated.
- **No curl or wget in harness sessions, with no exception.** Docs: the web fetch tool. Health: the tests and CI ([`workflow.md`](docs/agents/workflow.md#health-checks)). Don't type either word in a shell command; put text that mentions them in a file (`--body-file`).
- **gh in canonical form:** `gh <group> <verb> …`, `gh api <endpoint> [flags]`. No flag before the verb or endpoint, no aliases, no extensions.
- **Never** merge, dispatch, rerun, cancel, enable or disable workflows, or change repo settings, rulesets, branches, environments, secrets, variables, deploy keys or collaborators, by any route (gh, API, MCP). Tech Coordinator does these outside the harness.
- **Don't read, print, copy or source** `.env` or `.env.*` (except `.env.example`) or anything under `secrets/`.
- **Don't build commands at run time:** no `$(…)` or backticks as a command or in a commit command (the heredoc message is the one exception), no `eval`, no piping text into a shell.
- If a hook or permission rule blocks a command, don't look for another spelling. Use the documented form or ask Tech Coordinator.

## Hard rules

- **No secrets in git, ever:**
  - `.env.example` holds key names only. Connection strings, cookie keys and demo-account JSON live in the Render/Neon dashboards or a local `.env`.
  - Production deploy/DB secrets live only in the GitHub `production` environment (never as repository secrets).
  - The Claude review API key is Leo's decision (2026-10-07): a dedicated `claude-review` environment (not `production`, not a repository secret), holding a spend-capped key used only by `.github/workflows/claude-review.yml`.
  - The UserAdmin CLI and the demo-request approval show generated passwords **once** and never log them. Agents run the CLI only against a local compose or Testcontainers database, never against Neon or production, and never with a connection string a human exported for the session. Real accounts come only from Desk.UserAdmin run by a human or from Leo's approval of a demo request in the admin view (README §7.1, ADR-0029). Agents never create, approve, reject, reset or delete real accounts (demo accounts included), and never call the access-request approval endpoints against Render or Neon; against a local stack they may.
  - Never paste credentials into commits, PRs, issues or ADRs.
  - **No default or example credentials either**, not even for local throwaway databases: no `Password=…` literals in compose, CI, code or docs. Local passwords are generated into the gitignored `.env`. CI databases use trust auth or a per-run random password.
  - The CI `secrets` job (gitleaks, `.gitleaks.toml`) scans the **full history** of every PR, so a follow-up commit cannot clear a finding and the PR stays blocked until the history is clean. Agents **never force-push**, including `--force-with-lease`. If gitleaks flags an agent's **own unmerged** commit, the agent **stops and reports to Tech Coordinator**. A lease-protected rewrite of that feature branch happens only when Tech Coordinator or Helms authorizes it, and Leo runs it in a plain terminal. `main` is **never** rewritten.
- **No real client, employer or person names** in code, data, docs, commits or screenshots, in any form. The synthetic book (funds, portfolios, deals, issuers, bonds, positions, trades, analysts) stays fictional. **Public market reference data** (issuer names, tickers, prices, curves, rates) is the one exception ([ADR-0030](docs/adr/0030-public-market-data-pipeline.md)): only in the ingested reference tables and the views that read them, their test fixtures, screenshots of those views and docs; never mixed into the synthetic book's issuer, deal or analyst names; and only from a source whose licence and terms of use are recorded before it is ingested. ADR and rule prose uses placeholders, not vendor names.
- **SQL safety:** client-supplied identifiers go through the column-catalog whitelist; every value is a parameter; never concatenate client input into SQL. Detail: `src/Desk.Data/AGENTS.md`.
- **Portfolio entitlements (ADR-0021):** every endpoint that returns portfolio-owned data (positions, trades, insights, deals, fund roll-ups, and any query outside `GridSqlBuilder`) resolves its portfolio scope through `IPortfolioEntitlements` and applies it in SQL (`portfolio_id = ANY(@portfolios)` or the equivalent key). Never read the unscoped portfolio list (`MetaSnapshot.UnscopedPortfolios`, `MetaRepository.PortfoliosAsync`) outside the allowlist in `EntitlementArchitectureTests`. Each such endpoint ships with an integration test using a stub provider: a single-portfolio stub sees only that portfolio, and an empty set returns 0 rows. `IPortfolioEntitlements.For` stays synchronous and does no I/O. The known bypass paths are listed in ADR-0021.
- **EF Core:** no DbContext shared across concurrent operations; `AsNoTracking` + projections for reads; no captive dependencies. Detail: `src/Desk.Data/AGENTS.md`.
- **API surface:** every app endpoint carries OpenAPI metadata (ADR-0019); the SPA and `/api` fallbacks and the Swagger-off `/swagger`, `/swagger/*` and `/openapi/*` 404 routes are excluded from the document. Detail: `src/Desk.Api/AGENTS.md`.
- **Async:** pass the `CancellationToken` everywhere. No `.Result`, `.Wait()` or `async void`.
- **Money:** use `decimal` / `numeric`. Round only at the display edge. Empty or zero weights return `null`, never `NaN`.
- **Angular:** OnPush + signals; `switchMap` for supersedable queries; `takeUntilDestroyed` for manual subscriptions; no mutation of bound data; `@for` tracks a stable id. Detail: `web/AGENTS.md`.
- **AG Grid Community only.** Don't import or enable Enterprise modules.
- **Respect the free tiers:** no keep-awake pingers; `/health` never touches the DB; `/health/db` is the one DB probe (README §7.2, #365), never point an uptime monitor at it; cache-first reads; rate limits stay on in every environment except unit tests and `desk-mcp` local-DB mode (loopback only, [ADR-0031](docs/adr/0031-mcp-server.md)).
- **Never run DDL or seeding from the app at startup.** Never run `--force` seeding or the load benchmark against production or Neon. Run the grid benchmarks and k6 only against a local stack (compose or `dotnet run`), never against Render, Neon or production. Run e2e, `perf/payload-size.mjs`, `perf/LastBlockCheck` and k6 only against a local stack (`BASE_URL=http://localhost:8080`) with a throwaway account you created locally with Desk.UserAdmin; never against the Render URL or with a real account's login.
- **Agents never run the ingest against Neon or production**, nor with the production keys. Locally it runs only against compose or Testcontainers with recorded fixtures; CI never calls live sources (ADR-0030).
- **`perf/security-headers.mjs --live` is Leo's alone, from a plain terminal** (#66, README §7.3). Agents run it only against a local stack and never pass `--live`.

## Commands (keep them current; area commands are in the area files: create a user in `src/Desk.UserAdmin/AGENTS.md`, e2e in `tests/AGENTS.md`, budgets, benchmarks and k6 in the `perf-budgets` skill)

| Task | Command |
|---|---|
| Start Postgres | `docker compose up -d postgres` |
| Restore tools (dotnet-ef) | `dotnet tool restore` |
| All .NET tests (Docker required for Testcontainers; never skip) | `dotnet test -c Release` (coverlet.MTP, not `--collect "XPlat Code Coverage"`) |
| Coverlet (local) | `dotnet test -- --coverlet --coverlet-output-format cobertura --coverlet-include '[Desk.*]*' --coverlet-exclude-by-file '**/obj/**' --coverlet-exclude-by-file '**/*.generated.cs' --coverlet-exclude-assemblies-without-sources MissingAll` (GeneratedCodeAttribute exclusions live in `tests/testconfig.json`; do **not** add `CompilerGeneratedAttribute`, which strips `Program.cs` lambdas) |
| Coverage gates | `node perf/coverage-gate.mjs --dotnet TestResults/coverage --web web/coverage --base origin/main` |
| Whole stack | `docker compose up --build` (http://localhost:8080) |

## Deployment

- **Merging to `main` deploys** (README §14.2): CI → migrate Neon → seed if the seed version changed → Render deploy hook → smoke test on `/health` version. There is no approval pause and no automatic rollback.
- Migration and `SeedVersion` rules: `src/Desk.Data/AGENTS.md`, `src/Desk.Seeder/AGENTS.md`. Image and start-up rules: `deploy/AGENTS.md`.

## Definition of done for any PR

- CI is green: build, tests, lint, e2e, budgets (each once it exists).
- The review gate (Tech Coordinator plus Code Reviewer; Claude's review is advisory only):
  1. Every suite (.NET xUnit: Desk.Api.Tests, Desk.Data.Tests, Desk.Seeder.Tests; web Vitest; the gate-script `node --test` suites in the `gate-tests` job; compose smoke) passes in CI on the PR head, with nothing skipped, disabled or weakened.
  2. coverlet and Vitest coverage are collected and published in CI, with the numbers in the PR summary; ≥80% on new or changed code; main never drops. Missing coverage means REQUEST CHANGES.
  3. Any workflow, action, Dockerfile, render.yaml, `.github/dependabot.yml`, `perf/coverage-*`, `tests/testconfig.json`, or `.gitleaks.toml` change gets governance review: SHA-pinned actions, least-privilege permissions, secrets only in the `production` environment (sole exception: the capped Claude key in `claude-review`), no unsafe `pull_request_target`, gitleaks stays on, nothing removed or loosened.
- Per-area CI ([ADR-0023](docs/adr/0023-per-area-ci-jobs.md)): a heavy job skipped because the base-sourced `changes` classifier reported its flag as exactly `false` was not affected by the diff, and is not "skipped" under clause 1. Any other skip (a failed or cancelled dependency, a missing classifier output, a disabled step) is. Code Reviewer checks the `changes` job summary. Clause 1 still applies in full to every job that runs.
- Acceptance criteria for the touched pages are checked off in the PR body.
- ADRs are written for the choices made, with numbers.
- README §17 Status is updated. Nothing secret is in the diff.
- Tech Coordinator merges and starts the next phase. Don't start the next §15 phase until Tech Coordinator does.
