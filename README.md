# Credit Desk Analytics

Front-office analytics for a **structured-credit trading desk**. Very large position grids (large in rows **and** columns), fund performance over user-chosen ranges, multi-source "insight boards" of many small grids, and deal exploration. Built end to end on **.NET 10 + Postgres + Angular**, and tuned at every layer for data loading and rendering.

> **This README is the implementation spec.** A coding agent (or a person) must be able to build the whole system from this file plus [`AGENTS.md`](AGENTS.md) (working rules) and [`docs/adr/`](docs/adr/) (decision records written as the work proceeds). Where this spec says **MUST**, it's an acceptance criterion; **SHOULD** is a strong default that may be overridden by an ADR with measurements.

---

## Contents

1. [Purpose and context](#1-purpose-and-context)
2. [Architecture](#2-architecture)
3. [Tech stack](#3-tech-stack)
4. [Repository layout](#4-repository-layout)
5. [Data model and seed data](#5-data-model-and-seed-data)
6. [Pages and scenarios](#6-pages-and-scenarios)
7. [Security, accounts and resource protection](#7-security-accounts-and-resource-protection)
8. [Backend requirements](#8-backend-requirements)
9. [Frontend requirements and trade-desk UI](#9-frontend-requirements-and-trade-desk-ui)
10. [Performance budgets and how they're measured](#10-performance-budgets-and-how-theyre-measured)
11. [Testing](#11-testing)
12. [Local development](#12-local-development)
13. [Deployment: Render + Neon](#13-deployment-render--neon)
14. [CI](#14-ci)
15. [Delivery plan: one PR per phase](#15-delivery-plan-one-pr-per-phase)
16. [Out of scope / later](#16-out-of-scope--later)
17. [Status](#17-status)

---

## 1. Purpose and context

### The users and their day

- **About 60 internal users:** portfolio managers, traders and analysts on one structured-credit desk (CLO, RMBS, CMBS, ABS, CRT). It isn't public-facing, and there are no external investors.
- **Overnight batch:**
  - Pricing and risk jobs run overnight and finish at about **06:30 ET**.
  - From then until the next batch the data is **static**: no intraday ticks, except the optional stretch overlay in P6.
  - Users arrive at about 07:30 and open their start-of-day screens.
- **They live in Excel, and they want the app to behave like Excel:**
  - Every row, every column, scroll anywhere.
  - Sort, filter, totals that always reflect the current filter.
  - Copy and paste, export.
- **Priorities:**
  1. **Correct numbers.** Silent errors are the worst kind.
  2. **Speed.**
  3. Look and feel. Dashboards and interactivity matter more and more, but they come third.
- **Delivery cadence:** weekly, sometimes twice a week. Every feature ships as a small, reviewable PR.

### What "fast" means here (the targets behind §10)

| Moment | Target (warm instance) |
|---|---|
| Open the start-of-day grid (20,000 × 200) and see the first rows | **< 1.0 s** |
| Scroll anywhere (vertical and horizontal) | 60 fps, no blank rows longer than 150 ms |
| Change sort or filter | New first block **< 400 ms**, and the summary row updates in the same response |
| Switch fund-performance range | **< 300 ms** |
| Insight board (20 grids, 5 sources) | The first tile paints < 500 ms, all tiles < 1.5 s, and one slow source never blocks the others |

### The engineering story this repo tells

Every layer is a deliberate, **measured** decision, recorded as an ADR in the PR that made it:

- **Database:** a wide snapshot for "today", narrow history for trends, the right indexes, and a correct aggregation grain.
- **Data access:** **Dapper** where the result shape is dynamic (the grid), and **EF Core** where the model is stable (presets, accounts, config). DbContext lifetime, tracking and concurrency are handled correctly.
- **API and DTOs:** send only what the screen needs (the visible row block × the displayed columns), in a columnar shape. Totals over **all** filtered rows ride in the same response. Overnight data is cached until the next batch.
- **Angular:** AG Grid Community **Infinite Row Model** + column virtualization; signals + OnPush; `switchMap` so stale responses never win; progressive rendering for multi-source pages.

---

## 2. Architecture

```mermaid
flowchart LR
  subgraph Browser
    UI["Angular 22 SPA<br/>AG Grid Community<br/>signals + OnPush"]
  end
  PAGES["GitHub Pages<br/>(the same SPA, ADR-0024)"]
  subgraph Render["Render: one Docker web service"]
    direction TB
    STATIC["Static files<br/>(built SPA in wwwroot)"]
    API["ASP.NET Core 10 minimal APIs<br/>/api/*"]
    CACHE[("IMemoryCache<br/>keyed by as-of date")]
    API --- CACHE
  end
  subgraph Neon["Neon Postgres"]
    CORE[(core)]
    MKT[(market)]
    SURV[(surveillance)]
    PRC[(pricing)]
    REF[(reference)]
    AUTH[(auth)]
  end
  UI -- "static shell (CDN)" --> PAGES
  UI -- "or same origin" --> STATIC
  UI -- "fetch /api, Authorization: Bearer (CORS from Pages; gzip/br, ETag)" --> API
  API -- "Dapper (dynamic grid SQL)" --> CORE
  API -- "EF Core (presets, accounts)" --> AUTH
  API -- "per-source queries in parallel" --> MKT & SURV & PRC & REF
```

Rendered diagrams, for sharing outside GitHub: [service architecture](docs/architecture/service-architecture.png) and [deployment and CI/CD](docs/architecture/deployment.png). The SVG sources sit alongside in `docs/architecture/`; re-render the PNGs after editing one with `node docs/architecture/render.mjs` (Playwright Chromium from `e2e/`, 2×).

**Key decisions (each one gets an ADR, see §15):**

- **One Render web service** serves the built SPA **and** the API from the same origin, and **GitHub Pages** serves the same SPA at `https://llevintza.github.io/credit-desk-analytics/` (ADR-0024, 2026-10-11).
  - **Why Pages too:** front-end deploys without a Docker build, a public URL that stays up while the free API sleeps, and a login page that paints at once during a Render cold start.
  - **Auth:** ASP.NET Core Identity **bearer tokens** (5-minute access token, 8 h refresh token, 24 h absolute). The original same-origin `SameSite=Strict` cookie (ADR-0005) would be a blocked third-party cookie from `github.io`. CORS allows exactly the configured origins, without credentials.
  - **Rejected:** a Render static site plus a separate API service (a second instance for nothing), and a `SameSite=None` cookie (blocked or partitioned as third-party).
- **Neon Postgres** in production and **Postgres 17 in Docker** locally: one SQL dialect everywhere.
- **Five logical data sources** (`core`, `market`, `surveillance`, `pricing`, `reference`), each with **its own connection-string setting**.
  - They live in one Neon database today, as separate schemas.
  - Any of them can move to another database without code changes, which makes the "several data sources on one page" scenario real.
- **Cache-first reads:** the data changes once a day, so every grid/aggregate response is cached in-process until the next as-of date and served with an `ETag`. This protects the free-tier database as much as it speeds up the UI.

---

## 3. Tech stack

Pinned majors. Minors and patches are kept current.

| Layer | Choice | Notes |
|---|---|---|
| Runtime | **.NET 10** (LTS) | ASP.NET Core **minimal APIs** |
| Data access, dynamic | **Dapper** 2.x + **Npgsql** | Grid queries whose column set, sort and filter are chosen per user at runtime |
| Data access, stable model | **EF Core 10 + Npgsql provider** | Accounts (ASP.NET Core Identity), presets, audit, seed metadata, **migrations** |
| Database | **Postgres 17** (Neon in production) | Schemas per data source; `COPY` for bulk load |
| Frontend | **Angular 22** | Standalone components, **signals**, **OnPush**, zoneless change detection, new control flow (`@if`/`@for`) |
| Reactive | **RxJS 7.8** | `switchMap`/`debounceTime` for query streams; bridged to signals with `toSignal` |
| Grid | **AG Grid Community 36** | **Infinite Row Model**, column virtualization, pinned rows and columns. **No Enterprise features** (no SSRM, server pivot UI, or Excel export) |
| Serialization | System.Text.Json (columnar DTO); **MessagePack** as an optional `Accept` variant | Chosen by measurement (ADR-0007) |
| Tests | **xUnit** + **Testcontainers** (Postgres), **Vitest** (Angular), **Playwright** (e2e + screenshots) | |
| Load/perf | **k6** (API), Playwright traces + the Performance API (UI), a Node payload-size script | |
| Local | **Docker Compose** | `postgres`, `app` |
| Hosting | **Render** (Docker web service) + **Neon** (Postgres) | Free tier first; upgrade paths documented |

---

## 4. Repository layout

```
credit-desk-analytics/
├─ README.md                 ← this spec (+ §17 Status table, updated by every PR)
├─ AGENTS.md                 ← working rules for the implementing agent
├─ CLAUDE.md                 ← pointer to AGENTS.md
├─ docs/
│  ├─ adr/                   ← architecture decision records (template + index)
│  └─ screenshots/           ← Playwright screenshots referenced from PRs
├─ src/
│  ├─ Desk.Api/              ← ASP.NET Core 10: endpoints, auth, rate limiting, caching, serves SPA from wwwroot
│  ├─ Desk.Data/             ← EF Core DbContexts + migrations; Dapper query builders; source registry
│  ├─ Desk.Seeder/           ← deterministic synthetic data generator (console), bulk COPY
│  └─ Desk.UserAdmin/        ← CLI: add/list/disable/reset accounts (prints a generated password once)
├─ tests/
│  ├─ Desk.Api.Tests/        ← integration tests on Testcontainers Postgres
│  ├─ Desk.Data.Tests/       ← query-builder and whitelist unit tests (phase 3)
│  └─ Desk.Seeder.Tests/     ← generator unit tests + Testcontainers seeding tests
├─ web/                      ← Angular 22 workspace (app + Vitest unit tests)
├─ e2e/                      ← Playwright tests + screenshot specs
├─ perf/                     ← LoadBenchmark (ADR-0004), k6 scripts, payload-size script
├─ deploy/
│  ├─ Dockerfile             ← multi-stage: node build web → dotnet publish → runtime image
│  └─ start.sh               ← env check → exec app (no migrations at boot)
├─ render.yaml               ← Render Blueprint (one service, autoDeploy off)
├─ docker-compose.yml
├─ .env.example              ← key names only, never values
└─ .github/
   ├─ workflows/             ← ci.yml (api, web, e2e, budgets), deploy.yml (migrate → seed → deploy → smoke), db-ops.yml
   └─ pull_request_template.md
```

---

## 5. Data model and seed data

The book (funds, portfolios, deals, issuers, bonds, positions, trades, analysts) is **synthetic** and generated **deterministically** (`SEED=42` by default, so the same seed always gives the same database). It must look and behave like real structured-credit desk data: realistic names, distributions, correlations, NULLs where real data has NULLs, and a few deliberate edge cases.

Beside it, the market data pipeline (epic #535, [ADR-0030](docs/adr/0030-public-market-data-pipeline.md)) ingests **public market reference data** (curves, rates, FX, and later issuer names, tickers and prices) from sources whose licence allows storage and display, recorded per source. Each business day it rolls the synthetic book forward to a new as-of date, repriced from the day's public moves. Real public names stay in the ingested reference tables and the views that read them, never in the synthetic book's names; client, employer and person names are never stored.

### 5.1 Schemas (= data sources)

| Schema / source | Contents | Connection setting |
|---|---|---|
| `core` | deals, bonds (tranches), portfolios, funds, positions (wide snapshot + narrow history), trades, fund performance | `ConnectionStrings__Core` |
| `market` | rates curves (UST/SOFR swap), credit-spread indices by sector × rating, daily marks history | `ConnectionStrings__Market` |
| `surveillance` | monthly remittance / loan-tape **aggregates** per deal: delinquency buckets, CPR/CDR/severity, WAC, WALA, LTV/FICO bands, OC/IC test results | `ConnectionStrings__Surveillance` |
| `pricing` | vendor marks (three synthetic vendors) vs internal marks per bond per day; challenge flags | `ConnectionStrings__Pricing` |
| `reference` | issuers, servicers, trustees, rating scales, sector taxonomy, holiday calendar | `ConnectionStrings__Reference` |
| `auth` / `app` | Identity tables, user presets, audit log, seed metadata | `ConnectionStrings__App` |

In production all six settings point at the same Neon database (`DATABASE_URL`) unless overridden. The code **MUST** resolve a connection per source through a single `IDataSourceRegistry` (one `NpgsqlDataSource` per distinct connection string).

### 5.2 Core tables

| Table | Rows (seed) | Shape |
|---|---|---|
| `core.fund` | 4 | id, name, inception_date, strategy |
| `core.portfolio` | 12 | id, fund_id, name, manager, benchmark |
| `core.deal` | ~1,500 | deal_id, name (e.g. `CLO 2024-3`), sector (CLO/RMBS/CMBS/ABS/CRT), sub_sector, issuer_id, servicer_id, trustee_id, vintage (year), closing_date, collateral_type, original_balance `numeric(18,2)`, currency, status |
| `core.bond` | ~9,000 | bond_id, deal_id, cusip (synthetic, valid check digit), class (A1/A2/B/C/D/E/…), seniority_rank, original_balance, current_balance, factor, coupon_type (FIXED/FLOAT), coupon_or_margin, index (SOFR/none), rating_sp/moodys/fitch, legal_final, expected_maturity |
| `core.position_snapshot` | **20,000 per as-of date**, **2 wide as-of dates** (today and the prior business day) | **wide, about 200 columns**, see 5.3 |
| `core.position_history` | about 24 month-ends × 20,000, plus **every NYSE session of a trailing 22-session window** × 20,000 (#629, ADR-0033 Amendment 1) | **narrow**: as_of_date, position_id, market_value, face, price, spread, dv01, cs01, wal, pnl_mtd. **Every session of the window is a selectable as-of date** (#661, ADR-0033 Amendment 2): an older session serves these values, what derives from them exactly (durations, 1-day changes, unrealized P&L, % of portfolio MV), identity and terms from the latest wide date, and NULL for the columns `app.column_catalog.history` flags `Latest` |
| `core.trade` | ~150,000 over 2 years | trade_id, bond_id, portfolio_id, trade_ts `timestamptz` (realistic intraday times), side, face, price, counterparty_id, trader |
| `core.fund_performance` | about 40–70 months per fund (from each fund's inception through the month before as-of) | fund_id, as_of_month (month-end `date`), nav `numeric(18,2)`, balance, irr_itd, irr_ytd, net_flows |

**Deliberate edge cases the seed MUST include** (tests depend on them):
- at least **3 deals with zero bonds** (newly announced, pricing pending)
- deals with exactly 1 bond
- bonds with **NULL coupon** (residual/equity tranches)
- positions with **zero face** (fully paid down)
- trades at **23:59:59.xxx** on month-ends
- a fund whose inception is mid-month
- duplicate dates in a cash-flow series (for window-frame tests)

### 5.3 The wide position snapshot (about 200 columns)

One row per (as_of_date, position_id). Column groups, all `double precision` except money (`numeric(18,2)`) and identifiers or text:

| Group | Columns (count) |
|---|---|
| Keys and identity | as_of_date, position_id, portfolio_id, fund_id, bond_id, deal_id, cusip, deal_name, class, sector, sub_sector, vintage, rating_composite, currency (14) |
| Holding | face, current_face, factor, book_price, book_value, market_value, accrued, unrealized_pnl, pct_of_portfolio_mv (9) |
| Pricing | price, price_chg_1d, yield, spread_bp, oas_bp, dm_bp, z_spread_bp, price_source, vendor_dispersion_bp (9) |
| Rate risk | mod_duration, eff_duration, convexity, dv01, key_rate_dv01 at 2y/5y/10y/20y/30y (9) |
| Credit risk | spread_duration, cs01, jtd (jump-to-default), expected_loss_pct, attachment_pct, detachment_pct, credit_enhancement_pct (7) |
| Cash flow | wal, window_start, window_end, next_pay_date, coupon_current, coupon_next (6) |
| Collateral performance | cpr_1m/3m/12m, cdr_1m/3m/12m, severity_3m/12m, dq_30, dq_60, dq_90plus, foreclosure_pct, reo_pct, wac, wala, ltv_wavg, fico_wavg (18) |
| Deal tests | oc_test_cushion, ic_test_cushion, warf, diversity_score, ccc_bucket_pct (5) |
| P&L attribution (MTD) | carry, roll_down, rates_pnl, spread_pnl, idiosyncratic_pnl, fx_pnl, residual_pnl (7) |
| **Scenario grid** | `scn_r{-200,-100,-50,-25,0,+25,+50,+100,+200,+300}_s{-100,-50,-25,0,+25,+50,+100,+200,+300,+500}` → **price under rate × spread shock, 10 × 10 = 100 columns** |
| Stress summaries | worst_case_price, best_case_price, scenario_range, stress_loss_mv (4) |
| Flags and text | watchlist_flag, restricted_flag, comment_count, last_trade_date, analyst (5) |

That's about **193 columns.** Pad with additional, clearly named analytics to reach ≥ 200 if needed. The **column catalog** (name, group, type, display format, aggregation: sum / wavg-by-market-value / none) **MUST** be data (`app.column_catalog`), seeded alongside the table. The API whitelist and the UI column definitions are both generated from it.

### 5.4 Size budget (Neon free tier: 0.5 GB storage per project at the time of writing; check the current limits)

| Object | Arithmetic | Estimate |
|---|---|---|
| position_snapshot | 2 dates × 20,000 rows × ~1.9 KB/row | ~76 MB (+ PK and 2 indexes ≈ 10 MB) |
| position_history | (~23 month-ends + 22 daily sessions) × 20,000 rows | measured 127 MB with its PK (67 MB without the daily window, #629) |
| trade | 150,000 × ~100 B | ~15 MB (+ indexes ≈ 8 MB) |
| surveillance / pricing / market | ~60 MB total | ~60 MB |
| deal, bond, reference, app | small | < 10 MB |
| app.audit (90 days, `AUDIT_RETENTION_DAYS`) | 90 × audit rows/day × ~193 B (heap + PK + `IX_audit_at`) | ~17 MB per 1,000 rows/day; break-even with the 350 MB budget at ~4,500 rows/day (ADR-0022) |
| app.sign_in_event (ADR-0034 §5, #648; 90 days, `SIGNIN_EVENT_MAX_ROWS` 20,000) | ≤ 22,000 rows (cap + the 2,000-write early purge) × ~221 B | measured 4.70 MB at 22,000 rows, 0.03 MB empty (`perf/signin-event-cap.sh`, #648) |
| app.access_alert (ADR-0034 §6, #649; `ACCESS_ALERT_MAX_ROWS` 2,000, a hard cap: trimmed as each new alert opens) | ≤ 2,000 × ~270 B | measured 0.52 MB at 2,000 rows, 0.02 MB empty (`perf/access-alert-cap.sh`, #649) |
| **Total (seed, excluding app.audit)** | | **≈ 250 MB; with app.audit it MUST stay < 350 MB** |

The seeder **MUST** print the final size (`pg_database_size`) and **fail** above 400 MB **before commit**, then roll back so the previous data and `app.seed_metadata` stay untouched. A later `--if-changed` skip must not fail the deploy just because a previous over-budget row is still in the database.

**Steady state with the daily roll (epic #535, ADR-0030).** Retention keeps the snapshot at 2 as-of dates and marks at 22 business days (batched DELETE + plain `VACUUM (ANALYZE)`), public series and prices 730 days, `app.ingest_run` 400 days. Measured on a local stack over 10 simulated days (`perf/snapshot-retention.sh`):

| Object | Steady low | Steady peak |
|---|---|---|
| `core.position_snapshot` (2 dates) | 84.9 MB | 116.2 MB (31 MB of reusable dead space; flat over the 10 days) |
| `pricing` marks (22 days) | 94.9 MB (day 1) | 96.3 MB |
| New ingest tables (public series, prices, `app.ingest_run`, longer curve history) | ~10 MB (estimate) | ~10 MB (estimate); measured for #545: the three tables are 64 KiB empty, and 2.3 MB with 30 series × 504 sessions plus 400 runs (`perf/market-series-size.sh`) |
| **Database** (fresh seed 280.0 MB locally on today's main) | 296.6 MB + ~10 MB | **330.3 MB + ~10 MB ≈ 340 MB**; from Leo's ~150 MB production figure, ≤ ~210 MB |

From a 270–280 MB start that leaves 10–20 MB under the 350 MB budget, so the ingest checks the projected size and fails **before** writing when it would exceed it (#549). A production `size-report` confirms the starting size before ADR-0030 is accepted. Without retention the roll adds ~46–54 MB per business day. Neon's point-in-time history also counts the ~54 MB of WAL a day.

**Later reseeds peak at about 2×.** `TRUNCATE` inside a transaction keeps the old relfilenodes until `COMMIT`, so a `--force` (or SeedVersion bump) at scale 1.0 temporarily needs ~old + new. The seeder prints `SEED_PEAK_EST_MB` (current size + new data) and, on a run that would TRUNCATE, **refuses (exit 2) before TRUNCATE when it exceeds `--cap-mb`** (default 512 MB), leaving data and `app.seed_metadata` untouched (#109; §10). The TRUNCATE list is explicit and pinned (`Loader.SeededTables`, #545); the ingested tables (`market.public_series`, `market.series_catalog`, `app.ingest_run`) are never truncated, so they count in the current size, not the new data. Neon Free has been documented as both 0.5 GB (this spec's planning number) and 1 GB; confirm the project's cap before a production reseed.

**With the daily history window (#629, ADR-0033 Amendment 1, scale 1.0, as-of 2026-11-10):** `DB_SIZE_MB=343` (283 without the window), `ELAPSED_S` 7.6–8.3; the next reseed estimates 343 + 274 + 60 = **677 MB** against the 700 MB `SEED_CAP_MB`, and 947 MB with Neon's ~270 MB of change history. That is 23 MB of peak headroom and 7 MB under the 350 MB budget, so any growth needs a re-measure first. Two months (42 sessions) measured 422 MB and a 835 MB peak: over.

**Every session of the window as an as-of date (#661, ADR-0033 Amendment 2, scale 1.0, as-of 2026-11-11):** no new storage. `DB_SIZE_MB=343`, `SEED_PEAK_EST_MB=678` (≤ 700; 947 MB with the change history); with ADR-0034's 5.5 MB reservation the database plans at 348.5 MB. Every alternative measured over the line (`perf/session-window-options.sql`): yield per session +3.5 MB, per-bond market data +14–16 MB, a Risk-preset column subset +141 MB, the scenario grid as `float4[100]` +216 MB, a wide date per session +425 MB (`float4`) to +716 MB (`double`).

**Measured (phase 1, scale 1.0, SEED=42, Postgres 17, linux-x64):**
- **1,563,791 rows** across 20 tables.
- First `--if-changed` on an empty migrated DB: `DB_SIZE_MB=270`, `ELAPSED_S=11.1` (generate+load 10.5 s).
- Forced reseed: `DB_SIZE_MB=271`, `ELAPSED_S=11.5`; peak `pg_database_size` during the transaction **533.8 MB**.
- The snapshot is **202 columns**.
- The total book is about $6.9B market value across 20,001 positions.

See ADR-0003 and ADR-0004.

### 5.5 Seeder requirements

- A .NET console app (`src/Desk.Seeder`). Options:
  - `--seed` (default 42)
  - `--as-of yyyy-MM-dd` (default: the last NYSE session before today's UTC date; a weekend or NYSE holiday is refused, ADR-0033). The default uses the UTC date, so between the 16:00 New York close and midnight UTC it still picks the previous session. That's deliberate: it never picks a session that is still trading.
  - `--scale` (0.1 for tests, 1.0 default)
  - `--history-sessions` (default 22, 0 to 260): the trailing NYSE sessions, ending at the as-of date, that get a narrow `core.position_history` row per position (#629). `--if-changed` doesn't compare it, so a different window needs `--force`.
  - **exactly one mode is required** (no mode exits 1, because a reseed truncates every seeded table):
    - `--if-changed`: skip when the version, seed and scale match `app.seed_metadata` (what the deploy pipeline uses)
    - `--force`: always reseed (`db-ops` reseed)
    - `--size-report`
  - `--max-mb` (default 400): budget for the **committed** size, checked just before COMMIT; over it the load rolls back (exit 2).
  - `--cap-mb` (default 512, must be > 0): storage cap for the reseed **peak**, checked **before TRUNCATE** on runs that would reseed (version, seed or scale change, or `--force`). Over it, or when the current size can't be read, the seeder refuses with exit 2 and changes nothing. An `--if-changed` skip never checks it. See §10.
  - Both `--max-mb` and `--cap-mb` (and the seeder's `MB` output: `SEED_PEAK_EST_MB`, `DB_SIZE_MB`) are MiB (1024² bytes); the peak estimate rounds up.
- Exit codes: 0 seeded or skipped, 1 bad arguments or pending migrations, 2 over `--max-mb` or `--cap-mb` (nothing committed), 3 unexpected error (SQLSTATE 53100 disk full gets its own message), 130 cancelled (before or after COMMIT; the message says which).
- The prior business day is generated as the snapshot's second as-of date. "Business day" means an NYSE trading session everywhere in the seeder (snapshot and prior day, curves, spread indexes, marks, trades, fund flow dates and `last_trade_date`): weekends, the scheduled exchange holidays and unscheduled closures are skipped. Month-end series (`position_history`, `fund_performance`, `deal_remit`) stay keyed by the calendar month-end on purpose (`Desk.Data.Calendar.NyseCalendar`, ADR-0033). `position_history` also has a row per position for every session of the trailing `--history-sessions` window; over the window's span those replace the month-end rows, so the window is one unbroken run of sessions, and its as-of and prior-day rows equal the snapshot's values (#629, ADR-0033 Amendment 1).
- **Cancellation (Ctrl+C or a CI timeout) before COMMIT rolls back the single seeding transaction,** leaving the previous data intact. Exit code 130. A cancellation **after COMMIT** (during `ANALYZE` or the final size report) keeps the new data and its `app.seed_metadata` row, so the next `--if-changed` run skips; it prints `ERROR: cancelled after the seed was committed (version …, scale …); ANALYZE/size report skipped.` and also exits 130 (#285). A cancellation during the final size read of an `--if-changed` skip or of `--size-report` (neither writes anything) prints `ERROR: cancelled; nothing was changed (seed skipped / size report only).` and exits 130, whether it surfaces as a cancellation or as a database error (#324).
- **Each table draws from its own RNG stream** (xoshiro256**, pinned by a test), so adding rows to one table never shifts another table's values.
- **Bulk load via Npgsql binary `COPY`** (`BeginBinaryImport`). EF `AddRange` is only for small tables. ADR-0004 **MUST** include the measured comparison of the two for the snapshot table.
- **Idempotent:** writes a row to `app.seed_metadata` (seed, scale, version, completed_at). If that row matches, skip.
- **Realism:**
  - Correlated draws: spread ~ rating × sector × vintage; price ~ spread × duration; delinquencies ~ vintage × sector.
  - Positions are drawn from bonds with a realistic concentration (some portfolios hold 3,000+ lines).
  - Scenario prices are generated from duration, convexity and spread duration, so they're internally consistent.
  - Names are plausible but fictional. **No real issuer, servicer or company names.**
- **Runs in < 90 s** at scale 1.0 against local Postgres, and < 5 min against Neon.

---

## 6. Pages and scenarios

Every page lists: **user story**, **API contract**, **SQL approach**, **front-end approach**, **acceptance criteria**, **budget**. All endpoints require authentication (§7) and live under `/api`.

### P1. Start-of-day Positions (20,000 rows × ~200 columns)

**User story:** *"At 07:30 I open my portfolio and see every position with every measure, like a spreadsheet. I scroll anywhere, sort and filter instantly, and the totals at the bottom always reflect what's filtered."*

**Front end:**
- AG Grid Community, `rowModelType: 'infinite'`, `cacheBlockSize: 200`, `maxBlocksInCache: 50`, `blockLoadDebounceMillis: 100`.
- **Column virtualization on** (the default; never disable it).
- `getRowId` = position_id.
- Pinned left: deal_name, class, cusip. A pinned **bottom summary row**, labelled `Total · face/|MV|-wtd`: its SUM cells are net (signed) and its averages are gross. Prices are weighted by \|current face\| (the par-weighted price), and every other average by \|market value\| (§8, #459). Each Total cell's tooltip and each column header's tooltip name the aggregation (#191). The label follows the served catalog: while it still weighs prices by \|MV\| (before #459's catalog update reaches a database), it reads `Total · avgs |MV|-wtd`. Per-leg (long/short, gross/net MV) totals are out of scope (Leo, 2026-10-16).
- **Column presets:** per-user saved column state (order, width, visibility, pinned, sort, filters), loaded before the first request. Several named presets per user ("Risk", "Surveillance", "Scenarios", "All").
- **Only the displayed columns are requested.** When the displayed column set changes (show/hide or preset switch), purge the infinite cache and re-request. For horizontal scrolling inside the displayed set, no request is needed.
- **Quick filter box:** debounced at 300 ms, with `distinctUntilChanged` + `switchMap`, so a stale request is cancelled and can never overwrite a newer one.
- **CSV export** (Community) of the current filter and displayed columns, streamed from the API, not the browser cache.
- A status bar showing visible/total rows, last request ms, and cache HIT/MISS.

**API:**

```http
POST /api/positions/query
Content-Type: application/json
Accept: application/json            (or application/x-msgpack, see ADR-0007)

{
  "asOf": "2026-10-07",
  "portfolioIds": [3, 7],
  "startRow": 0,
  "endRow": 200,
  "columns": ["deal_name","class","cusip","market_value","dv01","spread_bp", "..."],
  "sortModel": [{ "colId": "market_value", "sort": "desc" }],
  "filterModel": {
    "sector":     { "filterType": "set",    "values": ["CLO","RMBS"] },
    "spread_bp":  { "filterType": "number", "type": "greaterThan", "filter": 250 },
    "deal_name":  { "filterType": "text",   "type": "contains",    "filter": "2024" }
  },
  "quickFilter": "clo 2024"
}
```

```jsonc
// 200 OK, ETag: "w/as-of-2026-10-07:sha1(query)", Server-Timing: db;dur=38, ser;dur=6, X-Cache: HIT|MISS
{
  "columns": ["position_id","deal_name","class","cusip","market_value","dv01","spread_bp"],
  "data": [[1,2,3,…],["CLO 2024-3",…],["A1",…],["…"],[1250000.00,…],[512.3,…],[145,…]], // data[col][row]
  "rowCount": 18342,                          // total rows matching the filter (drives the scrollbar)
  "summary": { "market_value": 8.12e9, "dv01": 3.4e6, "spread_bp": 212.4 }, // over ALL filtered rows
  "asOf": "2026-10-07",
  "generatedAt": "2026-10-07T11:02:13Z"
}
```

**Server rules:**
- **Whitelist:** column ids, sort ids and filter ids are resolved through the column catalog. Unknown ids are **dropped**, never concatenated into SQL. Every value is a parameter.
- `position_id` is always included (the row id) and always appended to `ORDER BY` as a **deterministic tie-breaker** (otherwise offset paging duplicates or skips rows).
- Block size is clamped to ≤ 500 rows, and displayed columns to ≤ 250.
- **One round trip:** the page query and the totals query (`COUNT(*)` + per-column aggregates from the catalog: SUM, a |current face|-weighted average for prices, or a |market value|-weighted average) are sent together (`QueryMultipleAsync` or a single batch).
- **Weighting rule:** prices weigh by `ABS(current_face)`, every other average by `ABS(market_value)`; see §8 (#131, #459).
- **Paging:** `OFFSET … FETCH` by default. ADR-0008 evaluates keyset paging, which the Infinite Row Model's random-access jumps make harder, and records the measured trade-off at deep offsets.
- **Caching:** the key is (as-of, canonicalized query JSON, user's portfolio entitlements). Entries live until the next as-of date. Support `If-None-Match` → **304**.
- The `CancellationToken` flows to Npgsql, so scrolling past a block cancels its query. The command timeout is 10 s.
- **Indexes:** `(as_of_date, portfolio_id)` + `INCLUDE` of the common key columns; plus partial or btree indexes for the top sort columns, chosen by `EXPLAIN (ANALYZE, BUFFERS)` evidence recorded in the PR.

**Acceptance criteria:**
- [ ] With 18k+ rows matching, scrolling to the last row shows correct data, and the summary row equals a `SUM` computed independently in SQL (test).
- [ ] An injection attempt in `sortModel.colId`, `filterModel` keys or `columns` is dropped (test), with no 500.
- [ ] Changing the displayed columns re-requests with the new `columns` and nothing else.
- [ ] A second identical request returns `X-Cache: HIT`, and `If-None-Match` returns 304.
- [ ] Rapid typing in the quick filter results in **one** completed request (others cancelled), proven by a Playwright network assertion.

**Budget:**
- First block (200 rows × the "Risk" preset of about 40 columns) ≤ **60 KB** compressed.
- "All" preset (200 × 200) ≤ **250 KB** compressed.
- API p95 ≤ 150 ms warm (cache MISS) and ≤ 15 ms (HIT).
- First rows painted < 1.0 s warm.

### P2. Fund Performance (2 rows × N months)

**User story:** *"Show me my fund's balance and IRR month by month for QTD, YTD, last 12 months, since inception, or a custom range."*

**API:**

```http
GET /api/funds/{fundId}/performance?range=YTD            (QTD | YTD | 1Y | ITD | CUSTOM&from=2025-01-31&to=2026-09-30)
```

```jsonc
{
  "fundId": 2,
  "months": ["2026-01-31","2026-02-28","2026-03-31","…"],
  "rows": [
    { "label": "Balance", "format": "money0", "values": [100000000.00, 104000000.00, …] },
    { "label": "IRR",     "format": "pct2",   "values": [0.0500, 0.0620, …] }
  ]
}
```

- **SQL:** long format (`SELECT as_of_month, balance, irr_itd FROM core.fund_performance WHERE fund_id=@f AND as_of_month BETWEEN @from AND @to ORDER BY as_of_month`). The **pivot to columns happens at the edge** (C# or client). There's no dynamic SQL `PIVOT`; ADR-0011 records the measured or argued trade-off.
- **Server validation:** every `values` array has `months.length` entries, otherwise 500 with a logged invariant violation. A range with no data returns empty arrays, not an error.
- **Front end:**
  - Column defs are **built from `months`** in a `computed()`. The row label column is pinned. Month headers read `Jan 26`.
  - Range buttons, plus a date-range picker for CUSTOM.
  - `switchMap` cancels the in-flight request when the range changes.
  - A sparkline per row is optional.
- **Acceptance:**
  - [ ] QTD, YTD, 1Y and ITD give the right month counts on fixed seed data (test).
  - [ ] A fund with mid-month inception starts at its first month-end.
  - [ ] Flipping ranges quickly never shows a stale range.
- **Budget:** < 300 ms; payload < 5 KB.

### P3. Insights Board (20 small grids from 5 data sources)

**User story:** *"Give me one page that slices the book 20 ways (by sector, vintage, rating, servicer, delinquency bucket, vendor-price dispersion…) so I can spot patterns, the way I'd pivot raw data in Excel."*

**Grids, about 5 × 5 each, grouped by source:**

| Source | Grids (examples) |
|---|---|
| `core` (6) | MV by sector × rating; DV01 by sector × duration bucket; P&L attribution by portfolio; top 5 issuers by MV; concentration by vintage; watchlist by sector |
| `market` (3) | spread change 1W/1M by sector × rating; curve moves; spread percentile vs 2Y |
| `surveillance` (5) | 60+ DQ by sector × vintage; CPR/CDR by servicer; OC cushion buckets; WARF by CLO vintage; LTV/FICO bands |
| `pricing` (3) | vendor dispersion buckets; internal vs vendor by sector; challenged marks count |
| `reference` (3) | servicer exposure; trustee exposure; rating-agency split |

**API:** **one endpoint per source**, not per grid and not one per page:

```http
GET /api/insights/{source}?asOf=2026-10-07&portfolioIds=3,7
→ { "source": "surveillance", "grids": [ { "id": "dq60_sector_vintage", "title": "...", "columns": [...], "rows": [[...]], "format": {...} }, ... ] }
```

- Inside an endpoint, the source's group-by queries run **in parallel**, each with **its own connection / DbContext** (`IDbContextFactory<T>` or `NpgsqlDataSource.OpenConnectionAsync` per task). **Never share a DbContext across concurrent tasks.** A test **MUST** prove the shared-context version throws and the per-task version passes.
- Fan-out is capped by a `SemaphoreSlim` (configurable; default 4 per request) **and** the global DB concurrency limiter (§7).
- Results are cached per (source, as-of, portfolios).
- **Correct aggregation grain:** never sum a parent-level field after joining to children. Aggregate the child first. A test covers deal original balance by sector (the classic fan-out double count).

**Front end:**
- **Five independent streams**, one per source (`toObservable(inputs) → debounceTime → switchMap(http) → startWith(loading) → catchError(error tile)` → `toSignal`), so tiles render **progressively**.
- A slow source shows skeleton tiles while the others are already painted. A failing source shows an error tile with retry, and the rest of the page is unaffected.
- Tiles are lightweight tables (or minimal AG Grid instances; ADR to decide by measurement), laid out in a CSS grid: `repeat(auto-fill, minmax(320px, 1fr))`.
- A **"naive mode" toggle** (dev or admin only) fires 20 separate requests, for the Performance Lab comparison.

**Acceptance:**
- [ ] With an artificial 2 s delay injected into one source (a dev-only header), the other four render first (Playwright).
- [ ] One source returning 500 shows exactly that source's error tiles.
- [ ] Changing the as-of date cancels in-flight calls.

**Budget:** first tile < 500 ms; all < 1.5 s warm.

### P4. Deal Explorer

**User story:** *"Show me all deals, each with one representative bond, then drill into a deal's full capital structure."*

- **Every deal appears even with zero bonds.** Postgres equivalent of SQL Server `OUTER APPLY`:

  ```sql
  SELECT d.deal_id, d.name, d.sector, b.class, b.current_balance
  FROM core.deal d
  LEFT JOIN LATERAL (
      SELECT b.class, b.current_balance
      FROM core.bond b
      WHERE b.deal_id = d.deal_id
      ORDER BY b.seniority_rank, b.bond_id   -- "representative" = most senior, deterministic
      LIMIT 1) b ON true;
  ```

- ADR-0013 compares `LATERAL … LIMIT 1` with `ROW_NUMBER() … = 1` + `LEFT JOIN` using `EXPLAIN (ANALYZE, BUFFERS)`, with an index on `bond(deal_id, seniority_rank, bond_id)`.
- **Master/detail:** selecting a deal loads its tranches (capital structure stack chart + grid), its surveillance trend (12 months), and its positions across portfolios.
- **Acceptance:**
  - [ ] The seed's zero-bond deals appear with blank bond columns (test).
  - [ ] Deal-level totals don't double count (test).

### P5. Performance Lab (the demo page)

**User story:** *"Show, with live numbers, why the grid is built the way it is."*

**Toggles for the P1 query:**
- payload format: row-object JSON / columnar JSON / MessagePack
- block size: 100 / 200 / 500
- columns: displayed-only / all 200
- cache: on / off (admin only)
- compression: br / gzip / none (dev only)
- P3: naive 20 calls vs 5 per-source calls

**It displays, per run:**
- bytes on the wire (`PerformanceResourceTiming.encodedBodySize`) and decoded size
- TTFB, download time, `JSON.parse` / decode time, grid render time (a `performance.mark` around `setRowData`/block success)
- server `Server-Timing` breakdown (db, serialize), cache status

A results table keeps the last 20 runs, with a "copy as markdown" button so the numbers can go straight into a PR or ADR.

**Acceptance:** all toggles work, and the numbers come from real requests, not hard-coded.

### P6 (stretch). Intraday overlay

An SSE stream (`/api/marks/stream`) of simulated mark changes for a subset of bonds, merged onto the overnight snapshot in P1:
- Each event carries `(bond_id, seq, event_ts)`.
- The client ignores events whose `seq` is ≤ the last applied one, so a reconnect or restart never applies stale data.
- Changed cells flash, and totals refresh from the server periodically.

How it's built (ADR-0015, #71/#72):
- **Stream.** `GET /api/marks/stream` sends Server-Sent Events: `hello`, then a `mark` per changed bond (`bondId`, `seq`, `eventTs`, `price`, `spreadBp`; the SSE `id` is `seq`), then `bye`.
  - The marks are simulated (`MarkSimulator`): a pure function of the bond and a 1 s tick, so `seq` (the tick of the bond's last change) only grows, on any instance and across restarts.
  - On connect the stream sends each bond's current mark newer than `Last-Event-ID` (or `?lastEventId=`). A reconnect gets only what it missed.
- **Scope.** The marked bonds are every 4th bond the caller's portfolios hold on the latest as-of date, in position order, at most `MARKS_MAX_BONDS` (100). They are scoped by ADR-0021 and cached until the batch, and the default view's first screen always has some.
- **Auth.** The SPA reads the stream with `fetch` (`HttpClient`), not `EventSource`, so it sends the bearer token like any call (ADR-0024).
- **Client.** The **Live marks** toggle (latest as-of only) adds `bond_id` to the block requests. It puts each new mark on its bond's loaded rows and flashes the `price` and `spread_bp` cells.
- **Totals.** The pinned totals for those two columns come from `POST /api/marks/totals` every 30 s. The server computes them with the marks applied, weighted like the Total row (price by |current face|, spread by |market value|), once per 15 s window per view, and caches them.
- **What it overlays.** Quotes (price, spread), not valuations: market value, P&L and risk stay at the overnight batch, and filters and sorts run on the overnight values.
- **Free tier (§7.2).** The server ends each stream after at most 5 minutes. The client reconnects only while its tab is visible and its user was active in the last 5 minutes, otherwise it pauses until the next input. The stream reads the database only when it opens.

---

## 7. Security, accounts and resource protection

The **website is public** (anyone can reach the login page). The **data is not**: everything under `/api` except `/api/auth/login`, `/api/auth/refresh`, when switched on `/api/access-requests` (§7.1), and when switched on `/api/repo-access/github/*` (§7.1a) requires a bearer access token (`/health` is outside `/api` and public; `/api/health`, the SPA's copy of it, is public too, #689).

### 7.1 Accounts (invite-only, or a demo request Leo approves)

- **ASP.NET Core Identity** on EF Core (Postgres, `auth` schema). **There is no self sign-up.** An account exists only when a human creates it with the UserAdmin CLI, when Leo sets it in `DEMO_ACCOUNTS_JSON`, or when Leo approves a demo request (below). Agents never create, approve, reject, reset or delete real accounts (AGENTS.md).
- **Demo-request queue (ADR-0029, #534):** a visitor asks for access; Leo decides.
  - **Request:** "Request a demo account" on the login page sends email (required), name and purpose (optional, each at most 500 characters) to the anonymous `POST /api/access-requests`, with the privacy notice from ADR-0029. It stores a `pending` row in `app.access_request` and **always** answers the same `202`, for a new request, a duplicate or an email that already has an account, so it can't be used to find accounts. The form checks `GET /api/access-requests` (204 on, 404 off; never touches the database) to decide whether to show the link.
  - **Abuse controls:** 3 requests per hour per client address (`ClientAddress`), then 429; a hidden honeypot field and a 3 s minimum fill time, both answered with the same 202 and nothing stored; all three, and maintenance mode, are checked before any database call. At `ACCESS_REQUESTS_MAX_PENDING` (200) pending requests the endpoint returns 503 with `Retry-After`. No third-party challenge widget.
  - **Approval:** Leo opens the admin **Access requests** page and approves, rejects or deletes (`/api/admin/access-requests`, admin only). Approval creates a `viewer` through the same provisioning code as `Desk.UserAdmin add`, expiring after `DEMO_ACCOUNT_DAYS` (14), with `DEMO_PORTFOLIOS` as its grants and marked as a demo account. The response shows the generated password **once** (`Cache-Control: no-store`, never stored, logged or audited); Leo shares it out of band, as with the CLI. Approval is refused (409) at `DEMO_ACCOUNTS_MAX` (25) active demo accounts, for an email that already has an account, and under `ENTITLEMENTS_MODE=grants` with `DEMO_PORTFOLIOS` empty. After that the account is managed with the CLI like any other.
  - **Retention:** `ACCESS_REQUEST_RETENTION_DAYS` (30): pending and rejected requests are deleted 30 days after they were made or decided, approved ones 30 days after the account expires, and demo accounts 30 days after they expire (with their sessions, grants and presets; CLI-created accounts are never purged). The purge follows ADR-0022: after a request is stored or an admin approves, rejects or deletes one, plus an idle check every `AUDIT_PURGE_CHECK_MINUTES` (60) that touches the database only when a purge is due; at most once a day per process, in batches that each commit, never at start-up. Deletion keys on the demo marker set at approval, never on the role. A failed purge is logged and retried per ADR-0022. Leo deletes a request on request with the admin page.
  - **Personal data:** emails and names never go into logs, `app.audit` or OpenAPI examples; the request's audit row has the endpoint, status and ms only.
  - **Off by default:** `ACCESS_REQUESTS_ENABLED` must be exactly `true`; otherwise the endpoint returns 404 and is left out of the OpenAPI document. It stays off in production until the retention purge (#542) has merged.

### 7.1a GitHub repo access (optional verified button)

- **Not** the demo-account queue above. This path asks for **GitHub collaborator** access to the private source repo ([ADR-0035](docs/adr/0035-github-verified-repo-access-button.md)).
- **UI:** one pill on the login footer and in the shell topbar. Labels always say "GitHub" (`View on GitHub`, `Request GitHub repo access`, `GitHub access request pending`, `Accept GitHub invitation`).
- **Default (local / until configured):** plain link to `https://github.com/llevintza/credit-desk-analytics` (`DESK_REPO_URL`).
- **When on:** `GitHubAccess__Enabled=true` on Render (with ClientId, ClientSecret, CallbackUrl, Repository, IntakeRepository, ReturnUrls) and `DESK_GITHUB_ACCESS_ENABLED=true` plus a non-empty `DESK_REPO_ACCESS_REQUEST_URL` in the SPA build. A click (except a remembered collaborator) runs `GET /api/repo-access/github/start` → GitHub App consent → `/callback`, which classifies the visitor and returns the answer in the URL fragment. The app never creates issues or invites collaborators.
- **Intake:** public repo `llevintza/credit-desk-analytics-access`, content mirrored from `tools/access-intake/`. Owner steps: [`docs/runbooks/access-intake.md`](docs/runbooks/access-intake.md).
- **Off by default** in `render.yaml` and `angular.json`. Turn on only after the App and intake form exist.

- **Roles:** `viewer` (all pages, read-only) and `admin` (plus the usage page, cache controls, naive-mode toggles).
- **Each account has an `ExpiresAt`;** login is refused after it. Reviewer accounts get short expiries.
- **Lockout:** 5 failed attempts gives a 15-minute lockout. Password policy is Identity defaults with a minimum length of 14.
- **Session (ADR-0024, replacing ADR-0005's cookie):**
  - `POST /api/auth/login` returns Identity bearer tokens: an access token for **5 minutes**, sent as `Authorization: Bearer`, and a refresh token for **8 hours**, renewed by each `POST /api/auth/refresh` (sliding). Neither can outlive **24 h** from sign-in (absolute). No cookies.
  - Each refresh token works **once**: presenting one that was already swapped ends that sign-in for whoever holds its tokens (reuse detection, #353, ADR-0024). The one exception is the token swapped last, for **30 s** after the swap (`AUTH_REFRESH_REUSE_GRACE_SECONDS`, at most 120): it gets the current token pair back without a new swap, so a page reload that aborts a refresh doesn't sign the user out.
  - A refresh re-reads the account: a disable or password reset (`Desk.UserAdmin`, which rotates the security stamp), or an expiry, ends the session at the next refresh, within 5 minutes. Account expiry is also checked on every request.
  - `POST /api/auth/logout` ends that sign-in: its refresh token on every instance and after a restart (stored in `auth.sessions` with the refresh rotation, read only at login, refresh and logout, #354), and its access token at once on the instance that handled the logout. Elsewhere a copied access token works until it expires (at most 5 minutes) or that instance refuses its refresh. `disable`/`reset` end every session for good.
  - The SPA keeps the access token in memory and the refresh token in the tab's `sessionStorage`, so closing the tab ends the session. Script on the page can read both: the XSS trade-off is in ADR-0024.
  - No antiforgery: the browser never attaches a header token by itself, so CSRF doesn't apply.
  - **CORS:** `CORS_ALLOWED_ORIGINS` (comma or space separated `https://` origins, `http://` only in Development; unset = none) allows a cross-site front end. Production sets `https://llevintza.github.io` (`render.yaml`). No credentials; preflights are answered before maintenance mode and the rate limiter.
  - The data-protection keys are persisted to the database, so tokens survive restarts.
- **User admin CLI** (`src/Desk.UserAdmin`):

  ```bash
  dotnet run --project src/Desk.UserAdmin -- add    --email reviewer@example.com --role viewer --expires 2026-11-30
  dotnet run --project src/Desk.UserAdmin -- list
  dotnet run --project src/Desk.UserAdmin -- disable --email reviewer@example.com
  dotnet run --project src/Desk.UserAdmin -- reset   --email reviewer@example.com
  dotnet run --project src/Desk.UserAdmin -- grant   --email reviewer@example.com --portfolio 3,7
  dotnet run --project src/Desk.UserAdmin -- revoke  --email reviewer@example.com --portfolio 7
  ```

  It generates a strong random password, **prints it once** to stdout, stores only the hash, and **never logs it**. `grant` and `revoke` change the account's portfolio grants without rotating the security stamp (nobody is signed out); `list` shows each account's grants (`none`, the ids, or `all (admin)`). Against production it runs locally with `ConnectionStrings__App` pointed at Neon. Credentials are shared out of band and are **never** committed or put in issues or PRs.
- **Portfolio entitlements (ADR-0021, model B):** `ENTITLEMENTS_MODE` picks who sees which portfolios.
  - `all` (the default): every account sees every portfolio.
  - `grants`: an admin sees every portfolio; anyone else sees only the portfolios granted to them in `app.portfolio_grant` (`Desk.UserAdmin grant`). **No grants means no portfolios** (fail closed). A request for portfolios outside the grant silently returns the granted subset or 0 rows, never 403. Grants for portfolios that a reseed removed drop out.
  - Any other value fails startup. Rollback is setting it back to `all`; no migration is needed.
  - Grants are read into the sign-in claims at login and at every refresh, never per request: a grant or revoke applies at the user's next refresh, within 5 minutes, and doesn't sign them out (the accepted lag, ADR-0021 E5).
  - Every endpoint that returns portfolio-owned data (positions, export, `/api/meta/portfolios`, fund performance, insights, deal holdings) resolves its scope through `IPortfolioEntitlements` and applies it in SQL; cache keys and ETags carry the portfolio set. A test fails for any `/api` path that isn't classified as scoped or exempt.
  - Rollout (ADR-0021): deploy with `all`, load viewer grants with the CLI and the demo `portfolios`, check them with `list` and a single-portfolio test account, then set `ENTITLEMENTS_MODE=grants` in the Render environment.
- **Optional seeded demo accounts:** read from the `DEMO_ACCOUNTS_JSON` env var (secret, set in the Render dashboard). Absent means none.
  - An entry is applied **only when its account is first created**, on that email's first login attempt. Changing an entry's password, role, expiry or portfolios later does not touch the existing account; manage that account with the UserAdmin CLI (`reset` for a new password, `disable` to stop it, `grant`/`revoke` for portfolios).
  - An optional `portfolios` array (portfolio ids) becomes the account's grants, saved with its role; an entry without it gets none, so in `grants` mode it sees no portfolios.
  - An account that can't be given its role is removed again and the login is refused, so the next attempt retries the creation. An account without a role is never signed in; if its removal fails, the error codes (never the password) are logged as an error; disable that account with the UserAdmin CLI.
  - When two first logins race, the one that loses is refused until the winner's account has its role; its retry signs in.

### 7.2 Protecting the free tiers (Render instance hours, Neon compute and storage)

- **Rate limiting** (`AddRateLimiter`):
  - per user: token bucket, 60 requests/min, burst 60 (`RATE_LIMIT_PER_USER_PER_MIN` / `RATE_LIMIT_PER_USER_BURST`; a fast click through all four pages spends 38–42 tokens, sign-in included, ADR-0014)
  - per IP on `/api/auth/login`: 5/min
  - per signed-in user concurrency: 1 request in flight, queue 8, then 429 (`RATE_LIMIT_PER_USER_CONCURRENCY` / `RATE_LIMIT_PER_USER_QUEUE`); exports are capped separately (below)
  - per signed-in user, insights source reads (`GET /api/insights/{source}`) in their own partition: 5 in flight, queue 15, then 429 (`RATE_LIMIT_PER_USER_INSIGHTS_CONCURRENCY` / `RATE_LIMIT_PER_USER_INSIGHTS_QUEUE`), so the P3 board's five sources load in parallel (ADR-0005, #357)
  - **global concurrency limiter** on DB-bound endpoints: 8 concurrent, queue 32, then 429 with `Retry-After`
  - per signed-in user, intraday mark streams (`GET /api/marks/stream`, P6) in their own partition: `MARKS_STREAMS_PER_USER` (2) open at once, no queue, then 429. In the shared slot a stream counts against `MARKS_STREAMS_GLOBAL` (16) open streams instead of a database permit. Its one start-up read takes a database permit and returns it before the first event. Each stream lasts at most `MARKS_STREAM_SECONDS` (300) and costs one token (ADR-0015)
  - **permits vs the pool (#211):** the permits must fit the Npgsql pool, or the pool limits first and requests time out instead of getting a 429. Each permit holds one connection, except an insights read, which holds up to `INSIGHTS_PARALLELISM` (4), all of them together at most `INSIGHTS_MAX_CONNECTIONS` (10). A positions first view that reads its page and totals on two connections (#241) takes a second permit for the second one, without waiting: only while nobody is queued and another permit stays free, else it reads both in one batch on one connection. The worst split of the 8 permits holds 15 connections; with 5 for background work (meta load, audit, DataProtection, `/health/db`) that is the default `DB_MAX_POOL_SIZE` of 20 exactly. At start the API logs a warning naming the four settings when `RATE_LIMIT_GLOBAL_CONCURRENCY`, `INSIGHTS_MAX_CONNECTIONS` or `INSIGHTS_PARALLELISM` is raised, or `DB_MAX_POOL_SIZE` lowered, past that (§13.1)
- **Query guards:** command timeout 10 s; block ≤ 500 rows; ≤ 250 columns; CSV export ≤ 25,000 rows (`EXPORT_MAX_ROWS` may lower it, never raise it; over the cap, see §8 `X-Export-Truncated`).
- **Exports:** 1 at a time per user and `EXPORT_GLOBAL_SLOTS` (2) in total, without waiting: 429 with `Retry-After`. Deadline `EXPORT_TIMEOUT_SECONDS` (60) on the whole stream: 503 before any output; mid-stream the connection is aborted, so a truncated download fails.
- **Cache-first:** grid, aggregate, performance, insights and deal responses are cached until the next as-of date (an older session of the daily window, #661, never changes, so its responses stay until the size-limited cache evicts them, keyed with the latest wide date), and each user's preset list until they save or delete one (or 30 idle minutes). A healthy demo session hits Neon only on first views: measured, its second pass of every page reads nothing from the database, and `FreeTierGuardrailTests` keeps it that way (ADR-0014). During a session Postgres still sees token refreshes (every 5 minutes) and the audit batches (every 30 s).
- **Response cache size:** `POSITIONS_CACHE_MB`, default 64, at most 96 (a larger value is clamped). On the 512 MiB instance a full 64 MB cache under k6 load peaked at 338 MiB; 96 MB at 389 MiB; 128 MB at 422 MiB (ADR-0014).
- **Kill switch:** `MAINTENANCE_MODE=true` makes every `/api` call return 503 with a friendly message **without touching the database**. The login page shows a banner.
- **Audit:** `app.audit` records (user, endpoint, rows returned, ms, cache status, timestamp) and logins (success and failure). Admin page **Usage** shows requests per user per day, cache hit ratio and slowest queries (`GET /api/admin/usage`: the slowest 20 per UTC day, the last 7 days by default, up to 31 and never past the retention window; read live, never cached; ADR-0027).
- **Audit retention:** audit rows are kept for `AUDIT_RETENTION_DAYS` days (default **90**; whole days, 1 to 36,500; any other value keeps 90 and logs a warning). Older rows are deleted at most once every 24 h per process (each start re-arms it), in batches of about 50,000 (each its own statement and commit): right after an audit insert when one is due (the first insert after each start, then every 24 h), and, so idle periods drain while the instance stays up (on Render free it sleeps after about 15 min idle, before a 60-minute check), by a timer that checks every `AUDIT_PURGE_CHECK_MINUTES` minutes (default **60**; whole minutes, 1 to 1,440; any other value keeps 60 and logs a warning). A check only reads the clock; the timer touches the database only when a purge is due, never at start, so a cold start doesn't wake Neon. A failed timer purge is logged and retried at the next check, at most twice in a row, then the next day (ADR-0022).
- **Health:** `/health` is static (never touches the DB, so platform probes don't wake Neon). `/health/db` does a real check and, like `/health`, is anonymous and outside `/api`. It answers only up (200, `{"status":"up"}`) or down (a 503 problem, no detail), checks the database at most once per 10 s however often it is called, and is down without a check in maintenance mode. It has no rate limit; the 10 s shared check stands in for one (Helms's ruling on #113). An externally polled `/health/db` keeps Neon awake: Leo accepted that trade-off on 2026-10-15 (option (a) on #365), so don't point an uptime monitor at it unless you mean to pay for that compute.

### 7.3 Hardening

- Security headers:
  - **CSP:** `default-src 'self'`; no inline scripts; `style-src 'self' 'unsafe-inline'` only if AG Grid requires it, documented.
  - HSTS (one year, `max-age=31536000`), `X-Content-Type-Options: nosniff`, `Referrer-Policy: same-origin`, `Permissions-Policy` minimal.
  - The GitHub Pages copy can't send headers (ADR-0024). It carries a meta CSP and `<meta name="referrer" content="same-origin">`, and since a meta CSP ignores `frame-ancestors`, the app refuses to start inside a frame (#66).
  - Check a deployment with `node perf/security-headers.mjs --api <origin> [--pages <url>]`: exit 1 on a missing or loosened header.
  - The check runs against a local stack only: it refuses any host but the loopback names `localhost`, `127.0.0.1` and `[::1]` (exit 2); a bare compose service name such as `app` resolves through DNS, so it is refused too, the same rule as the MCP server's `--db` hosts (#642, #643). The live-site check is Leo's, run from a plain terminal with the explicit opt-in `--live` (`node perf/security-headers.mjs --live --api <Render origin> --pages <Pages URL>`); agents never pass `--live` (#66).
- **Errors:** ProblemDetails everywhere, with no stack traces outside Development.
- **Logs:** structured, with no secrets and no full connection strings.
- Dependabot for NuGet, npm, GitHub Actions and Docker. It covers every manifest: npm `/web`, `/perf` and `/e2e` (#197); NuGet `/`, including the dotnet-ef tool manifest at `.config/dotnet-tools.json`, the path the NuGet updater discovers (#197); Docker `deploy/` and `deploy/ci-images/*`; and compose. A `perf-deps` CI job installs `perf/` and round-trips `@msgpack/msgpack`, so a `/perf` bump is exercised (#198).

---

## 8. Backend requirements

- **Endpoints** (minimal APIs, grouped, OpenAPI-documented):

  | Method | Path | Purpose |
  |---|---|---|
  | POST | `/api/auth/login`, `/api/auth/logout` | Session |
  | GET | `/api/me` | Current user, roles, expiry |
  | GET | `/api/meta/as-of`, `/api/meta/columns`, `/api/meta/portfolios` | As-of dates, column catalog (drives the UI), the portfolios the user is entitled to (ADR-0021) |
  | GET/PUT/DELETE | `/api/presets/{page}` | User column presets (EF) |
  | POST | `/api/positions/query` | P1 block + summary |
  | POST | `/api/positions/export` | P1 CSV stream |
  | GET | `/api/positions/{id}/history` | P1 one position's daily-session and month-end history (#629, entitlement-scoped) |
  | GET | `/api/funds/{id}/performance` | P2 |
  | GET | `/api/insights/{source}` | P3 |
  | GET | `/api/deals`, `/api/deals/{id}` | P4 |
  | GET | `/api/marks/stream` | P6 intraday marks (Server-Sent Events) |
  | POST | `/api/marks/totals` | P6 overlay totals (price, spread with the marks applied) |
  | GET | `/api/admin/usage`, POST `/api/admin/cache/clear` | Admin |
  | GET | `/api/admin/access-requests?status=`, POST `…/{id}/approve`, POST `…/{id}/reject`, DELETE `…/{id}` | Admin: demo access requests (§7.1, ADR-0029; mapped only when `ACCESS_REQUESTS_ENABLED`) |
  | GET | `/health`, `/health/db` | Probes |
  | GET | `/api/health` | The SPA's startup probe: `/health`'s body on an `/api` path content blockers let through (#689, ADR-0024 amendment); anonymous, no DB, no rate limit, answers in maintenance mode |

- **Data access rules:**
  - **Dapper for dynamic-shape reads** (P1, P3, P4 lists), built by a `GridQueryBuilder` that only emits whitelisted identifiers and parameters. Unit-tested on its SQL output.
  - **EF Core for the stable model:**
    - `AddPooledDbContextFactory`.
    - `AsNoTracking()` + `Select` projections into DTOs for every read. Entities never leave the data layer.
    - `AsSplitQuery()` wherever more than one collection is included.
    - `ExecuteUpdateAsync` / `ExecuteDeleteAsync` for set-based writes.
    - Scoped lifetime per request; a factory for anything parallel or singleton-owned (no captive dependencies).
  - **Every async call takes the request's `CancellationToken`.** No `.Result`, `.Wait()` or `async void`.
  - **Money is `decimal`** (`numeric` in SQL). Rounding happens only at the display edge. Weighted averages weigh each row by the position's size, so shorts can't cancel longs (#131): `ABS(market_value)` for every average except prices, and `ABS(current_face)` for prices (`Aggregation.WeightedByCurrentFace`: `price`, `book_price`, the `price_chg_*` changes, the 100 `scn_*` scenario prices, `worst_case_price`, `best_case_price` and `scenario_range`, #459). An \|MV\|-weighted price is Σp²f / Σpf; the face-weighted one is the par-weighted price desks quote. Both weights are stored generated `float8` columns (`weight_f8`, `face_weight_f8`), so the summary stays a plain parallel aggregate (ADR-0006). The same rules apply to both: rows where the measure is `NULL` don't count toward the weight, a `NULL` or zero weight counts for nothing, and zero or no weight returns `null`, never `NaN`. The API reads each column's aggregation from `app.column_catalog`; a name the running build doesn't know falls back to the \|MV\|-weighted average with a warning, so a catalog change that lands before the new app version can't fail `/api/meta`. A database seeded before #459 kept `WeightedByMarketValue` for its prices until the data migration `CatalogFaceWeightedPrices` (#459 step 2) set exactly the code catalog's face-weighted rows, a guarded `UPDATE` with no DDL and no reseed; `MigrationTests` pins its frozen list to `ColumnCatalog`. The running app picks the change up within its 10-minute meta revalidation, and the summary cache, block cache and ETags move to new keys (each column is keyed by name and aggregation), so no cache clear is needed. `NaN` can't reach the summary: `market_value` and every column the summary sums or weights reject `'NaN'` at write time (CHECK constraints `ck_snapshot_<column>_not_nan` on the `numeric` columns, #192), the `float8` ones reject `'NaN'` and `±'Infinity'` (`ck_snapshot_<column>_finite`, #304), and a test fails if a new summed or weighted catalog column isn't guarded. SUM columns (`market_value`, `dv01`, `cs01`, `pnl_*`, …) stay signed (net). So the summary row mixes net sums with gross averages, and the grid labels it that way (§6 P1, #191).
- **Serialization:**
  - Columnar DTOs (`columns` + `data[c][r]`).
  - `System.Text.Json` source generation for hot DTOs.
  - MessagePack variant on `Accept: application/x-msgpack` (ADR-0007 decides whether it stays on by default).
- **API docs and testing:** the OpenAPI document is at **`/openapi/v1.json`** (built-in `AddOpenApi`), with **Swagger UI at `/swagger`** for trying every endpoint. Every endpoint has a name, summary and tag.
  - It's on in **Development**. Elsewhere it's off unless `SWAGGER_ENABLED=true`, which you can set in the Render dashboard to try the deployed API.
  - Phase 2 put it behind the admin login, since the site is public (#94). Since bearer tokens (ADR-0024), the OpenAPI document stays admin-only, while the Swagger UI shell (the stock bundle, no API data) loads without a session and signs its calls with the session of the tab it is opened in.
  - The choice is recorded in ADR-0019.
  - The phase-2 CSP must allow Swagger UI's assets on `/swagger` only.
- **Response compression:** Brotli and gzip, on HTTPS too.
- **Caching:** `IMemoryCache` with a size limit, keyed per the P1 rules, expiring at the next batch time (06:30 America/New_York), plus `ETag` / `If-None-Match`.
- **Observability:**
  - A `Server-Timing` header (db, serialize, total) on every data endpoint, and `X-Cache: HIT|MISS`. On the CSV export both are set before the first byte: `db` is the time to the first row, `ser` is 0 (rows are written as they stream), and `X-Cache` is always `MISS`.
  - Structured logs with request id.
  - The slowest 20 queries per day are visible on the admin page.
- **CSV export truncation:** the export counts the matching rows up to one past its cap (`LIMIT cap + 1`, no sort) in the same round trip as the rows. When more rows match than the cap, it writes the cap's rows and sends `X-Export-Truncated: true` before the first byte; otherwise the header is absent.
- **Static SPA:** `UseStaticFiles` + `MapFallbackToFile("index.html")`. Long-cache hashed assets, and `no-cache` for `index.html`.
- **Same origin, so no CORS** is configured in production. In development the Angular dev server proxies `/api` to the API.

### 8.1 MCP server (#554, #555, #556, #558 built; #557 planned; [ADR-0031](docs/adr/0031-mcp-server.md))

`src/Desk.Mcp` (`desk-mcp`) is a local **stdio** MCP server: read-only, with no listener and no port. By default it is a typed client of `/api` (API mode), so entitlements (ADR-0021), rate limits, caching, audit and maintenance mode apply unchanged. Local-DB mode (`serve --db --as <local account>`, #558) reads a **local** database only, through the API's own read handlers on an in-memory server (no port), scoped to that account's grants read once at start. Before connecting it refuses any host but `localhost`, `127.0.0.1` and `[::1]` (exit 2, naming the host only; the compose service name `postgres` is refused because it resolves through DNS, so use the published `localhost:5432`), and it never connects to Neon. Connection strings come from the environment (`ConnectionStrings__*` or `DATABASE_URL`); the server never reads `.env` files.

- **Tools** (each one call to the endpoint shown):

  | Tool | Endpoint |
  |---|---|
  | `get_as_of_dates` | `GET /api/meta/as-of` |
  | `list_columns` | `GET /api/meta/columns` |
  | `list_portfolios` | `GET /api/meta/portfolios` (entitled set only) |
  | `query_positions` | `POST /api/positions/query` (whitelisted columns, filters and sort; default 100 rows, max 500; totals over all filtered rows) |
  | `get_positions_summary` | `POST /api/positions/query` (totals only) |
  | `get_fund_performance` | `GET /api/funds/{id}/performance` |
  | `list_insight_sources` | none (the five fixed sources) |
  | `get_insight` | `GET /api/insights/{source}` |
  | `list_deals` | `GET /api/deals` |
  | `get_deal` | `GET /api/deals/{id}` |

- **No writes.** There are no admin, preset, export or stream tools, and no emails or other personal data in any output.
- **Caps:** 100 rows by default and 500 at most; 64 KB per tool result, as a `columns` header plus row arrays. A cut result says `truncated: true` and which cap cut it.
- **Limits:** 30 requests/min on the client (half the per-account 60/min, shared with the SPA), 1 request in flight, and 429 `Retry-After` honoured up to 60 s.
- **Sign-in (API mode):**
  1. Create a local account with `Desk.UserAdmin` (§7.1) against the local stack.
  2. Run `desk-mcp login --api http://localhost:8080`. It prompts for the email and password on the terminal (never as arguments or environment variables) and stores only the refresh token, in a 0600 file under your user config directory (`~/.config/desk-mcp/`), never in the repo.
  3. Register the server in your **user-level** MCP config, for example `claude mcp add --scope user desk -- desk-mcp serve --api http://localhost:8080`. The project `.mcp.json` stays empty until #557.
  4. Run `desk-mcp logout --api http://localhost:8080` to end the sign-in. After 24 h (or 8 h idle) the tools ask you to sign in again.
- **Production:** only Leo, with his own account and the explicit `--live` opt-in. Agents use a local stack with a locally created account, as for e2e and k6. Each production call can wake Render and Neon, so no scheduled or looping use (§7.2).
- **Install `desk-mcp`** (#554; a `dotnet tool` packed from this checkout, never published to a feed). It is framework-dependent and needs both the .NET 10 runtime (`Microsoft.NETCore.App`) **and** the ASP.NET Core 10 runtime (`Microsoft.AspNetCore.App`), in API mode too, because it carries `Desk.Api.dll` for local-DB mode (#558); the .NET 10 SDK includes both, and `dotnet --list-runtimes` shows them:

  ```sh
  dotnet pack src/Desk.Mcp -c Release -o ~/.local/share/desk-mcp/packages
  dotnet tool install --global --add-source ~/.local/share/desk-mcp/packages Desk.Mcp   # `update` instead of `install` for a newer build
  desk-mcp login --api http://localhost:8080
  ```

  `desk-mcp login | logout | serve --api <origin> [--live]` exits 0 on success, 1 when the sign-in is refused or fails, and 2 for bad arguments or a refused origin. `serve --db --as <email>` (#558) exits 2 for a non-local database host or an unknown `ENTITLEMENTS_MODE`, and 1 when the local account doesn't exist or is disabled, expired or locked out. `serve` writes only the protocol to stdout and logs to stderr, with no tokens, emails or passwords. #554 ships `get_as_of_dates`, `list_columns` and `list_portfolios`; #555 adds `query_positions` and `get_positions_summary` (unknown column, sort or filter names are a tool error with no request sent; defaults: the latest as-of, the Risk preset, 100 rows; `totals` plus `totals_aggregation`, because totals mix net sums and gross \|MV\|- or face-weighted averages); #556 adds `get_fund_performance` (one row per month-end for the whole fund; all-or-nothing per ADR-0021, so a partly entitled fund is "No such fund"), `list_insight_sources` (no request: every grid with its aggregation grain), `get_insight` (a source's grids, each capped at `limit` rows, the whole at 64 KB), `list_deals` (`sector`, `status` and `held_only` filters applied by the server) and `get_deal` (terms, tranches, 12 months of surveillance and the caller's positions). Every tool description states the grain of its data.

---

## 9. Frontend requirements and trade-desk UI

### 9.1 Look and feel: a tool for people who read numbers all day

- **Dark-first** theme (with a persisted light toggle). AG Grid **Quartz** theme customized through CSS variables, in **compact density**: row height about 24 px, header about 28 px.
- **Typography:** self-hosted **Inter** for UI text (no external font CDN; CSP is `self`). Numbers use **`font-variant-numeric: tabular-nums`** and are **right-aligned**.
- **Number formats** come from the column catalog:

  | Kind | Format |
  |---|---|
  | money | `#,##0`, or `#,##0.00` for prices |
  | price | 3 dp |
  | spread | bp, 0 dp |
  | percentage | 2 dp |
  | duration | 2 dp |

  Negatives show in **red** with a minus sign or parentheses (a user setting).
- **A colorblind-safe palette option** for up/down (blue/orange instead of green/red).
- **The scenario grid (100 columns)** gets a **heat-map** cell style: a diverging scale centered on the base price.
- Subtle zebra striping; a frozen header; pinned identifier columns; a hover tooltip with full precision; column group headers by catalog group.
- **No decoration for its own sake:** dense, calm, readable at 1440p and on 4K.

### 9.2 Application shell

- **Top bar:**
  - app name
  - **as-of date** selector (today / prior day)
  - a **freshness chip** ("Data as of 06:30 ET · overnight batch")
  - fund and portfolio multi-select
  - theme toggle
  - user menu (shows account expiry for reviewer accounts)
- **Left nav:** Positions, Fund Performance, Insights, Deals, Performance Lab, Usage (admin).
- **Status bar** (bottom): visible/total rows, last request ms, `X-Cache` HIT/MISS, payload size, API state (Ready / Waking / Maintenance).
- **Login page:** minimal and branded. While the free-tier instance cold-starts, it shows "Waking the server…" with progress and polls `/api/health` (#689: Brave Shields blocks a cross-site `…/health`). When the browser or an extension refuses the probe (three fast status-0 failures, about 4 s) it says so instead of running the bar.

### 9.3 Keyboard

| Key | Action |
|---|---|
| `/` | Focus the quick filter |
| `Alt+1…7` | Switch pages (6 and 7 are admin-only) |
| `Ctrl+Shift+E` | Export CSV |
| `Ctrl+Shift+P` | Switch column preset |
| Arrows, PgUp/PgDn, Home/End | Grid navigation (AG Grid native) |
| `Ctrl+C` | Copy the selected cells (Community range-less copy of the focused cell or row; document the limit) |

### 9.4 Engineering rules

- **Components:** standalone only, **`ChangeDetectionStrategy.OnPush` everywhere**, zoneless.
- **State and streams:** **signals** for state, **RxJS** for streams over time; bridge with `toSignal`/`toObservable`.
- **Subscriptions:** no manual `subscribe` without `takeUntilDestroyed`. Prefer `toSignal` or the async pipe.
- **Query streams:** **`switchMap`** for any query that can be superseded; `debounceTime` + `distinctUntilChanged` for typed input.
- **Never mutate arrays or objects bound to the view;** set new references.
- **No function calls in templates** that do work; use `computed()`.
- **`@for` always tracks a stable id.**
- **Formatters:** cached `Intl.NumberFormat` instances. Never construct one per cell.
- **API client:** a typed client (hand-written or generated from OpenAPI) in one `data-access` folder. Components never build URLs.
- **Columnar → row conversion** happens only for the block being handed to the grid (`toRows(block)`), and is unit-tested.
- **Error handling:** skeleton loaders and error tiles. One failure never blanks a page.
- **Accessibility:** focus-visible styles, ARIA labels on controls, contrast AA in both themes.

---

## 10. Performance budgets and how they're measured

**Units:** a payload KB is 1024 compressed bytes as sent on the wire (`br` preferred, `gzip` fallback), and a value at the limit passes (`≤`). So the Risk budget is 61,440 B (#139).

| Budget | Value | Measured by | Enforced |
|---|---|---|---|
| P1 first block, "Risk" preset | ≤ 60 KB compressed | `perf/payload-size.mjs` against a running API | **CI fails** above budget |
| P1 first block, "All" (200 cols) | ≤ 250 KB compressed | same | CI warns |
| P1 API p95, cache MISS / HIT | ≤ 150 ms / ≤ 15 ms (local, warm); MISS for both the Risk and All presets | k6 `perf/positions.js`: the whole book's uncached first view (#129), HIT with `X-Cache: HIT` asserted | CI enforces it (`budgets` job step summary, scale 1.0), measured since #706 as main vs head on one runner in ABBA order ([ADR-0039](docs/adr/0039-budgets-same-runner-ab.md); see below): a regression against main, a HIT over 15 ms, a failed check, or a MISS p95 over 150 ms on a fast-class runner fails `budgets`, a required check on `main` (#87). **All preset (#241):** within budget locally (p95 51–53 ms with the first view's page and totals on two connections, 61–83 ms after the stored weight column, 112–154 ms before) and on the hosted CI runner in three runs on #470 (p95 134.9, 101.7 and 101.1 ms; was 155.5 ms after #460, ≈ 249 ms before; hosted runs vary by about ±20 ms), with no budget or threshold changed (ADR-0006 addenda). **#459** (prices' second stored weight, `face_weight_f8`): the All summary keeps its parallel plan, +0.3 ms at p50 in interleaved EXPLAIN rounds (29.9 → 30.2 ms), and k6 MISS stays within the run-to-run noise (ADR-0006 #459 addendum) |
| P1 first rows painted | < 1.0 s warm | Playwright trace + `performance.mark` | Reported in the PR |
| P2 response | < 300 ms, < 5 KB | k6 + payload script | Reported |
| P3 first tile / all tiles | < 500 ms / < 1.5 s | Playwright | Reported |
| Failed-login floor (#230) | every login 401 ≥ 500 ms (+0–50 ms jitter), success not padded; unknown email vs wrong password within noise | `perf/login-floor.mjs` on the local compose stack (#306): 401 p50 532 ms / p95 552–557 ms for both paths, success p50 48–49 ms / p95 52–53 ms (ADR-0005) | `LoginTimingTests` (CI); the timing is reported |
| Demo session, second views (#67) | 0 database reads; 0 refused requests at the production limits | `FreeTierGuardrailTests` (connections opened); `DEMO_SESSION=1` e2e run + `perf/demo-session-report.mjs` (ADR-0014) | **CI fails** on a second-view database read; the session run is reported |
| Seeder runtime | < 90 s local at scale 1.0 | the seeder's own timer | Reported |
| DB size | < 350 MB | the seeder (`pg_database_size`) | **Seeder fails** above 400 MB |
| Reseed peak (old + new data until COMMIT) | ≤ `--cap-mb` (default 512 MB) | the seeder (`SEED_PEAK_EST_MB`) | **Seeder refuses** before TRUNCATE (exit 2) |
| JS bundle (initial) | < 500 KB compressed | `web/scripts/bundle-budget.mjs` after `ng build`: Brotli q1 in the API's 16 KB writes (#252) | **CI fails** above budget |

Every PR that touches a measured path **MUST** paste before/after numbers in its body (the PR template has the table).

**How CI measures the k6 p95 (#706, [ADR-0039](docs/adr/0039-budgets-same-runner-ab.md)).** The hosted runner pool is multi-modal: on unchanged code the All MISS p95 lands near 75, 105, 138, 190 or 265 ms depending on the runner, so a single run against a fixed 150 ms said more about the runner than the code (23 of 31 runs red from 2026-11-16 to 11-18, main included). The `budgets` job therefore builds main (`HEAD^1`: the merge's first parent on a PR, the previous main on a push) beside the head, on the same runner and the same seeded database, and runs main's copy of `perf/positions.js` four times: main, head, head, main. Main's copy of `.github/scripts/budgets-gate.mjs` judges the rounds, so a PR can't rewrite its own gate or the measurement it reads:
- **Only the head arm can fail the gate.** On a push to `main` the head is the new main, so main's own push run is what blocks on main's breaches. In a PR run, main's breaches (a MISS over 150 ms on a fast runner, a HIT over 15 ms, a failed check or a crashed round) are `::warning::` lines naming main, so the PR that fixes main forward can pass.
- **Blocking on every runner:** every head round completes with every check passing; per MISS scenario (Risk, All), the head's p95 ≤ main's p95 × 1.15 + 10 ms (each the mean of its two rounds); head HIT p95 < 15 ms.
- **Blocking on a fast-class runner** (main's mean HIT p95 < 2.0 ms; every one of 57 such CI runs measured All MISS ≤ 140.1 ms): the 150 ms MISS budgets on the head.
- **With no usable main arm** (main's round crashed, failed checks or has no p95): the head meets every absolute budget, fail closed.
- **On a slow-class runner** the 150 ms MISS budgets are reported as *inconclusive* with a `::warning::`: the runner can't measure them, and the relative bound still catches a regression. The budget values themselves are unchanged and stay the local, warm budgets above.
- **Changing what `perf/positions.js` asserts:** a PR is measured with main's copy of the script, so an API change that k6 checks lands in steps: expand (the API keeps the old behaviour too), then the script, then contract.- A main side without the gate script (a base older than #706) fails closed to the #87 rule: every head round must pass k6's absolute thresholds.
- **Rollout (A-722-2):** the PR that installs the gate is judged by that fallback. So is the **first push to `main` after it merges**, because that push's `HEAD^1` is the main from before the merge; on a slow runner it can still go red and skip that deploy. The second push after the merge is the first judged by the gate. An open PR picks the gate up only when its merge ref is rebuilt against the new main, which needs a new push to the PR; re-running an old run reuses the old merge commit.
- The job takes about 10 minutes instead of about 4.5 (a second image built in parallel, three more 92 s k6 rounds). A median of more rounds (about 16 minutes) was left out (ADR-0039).

**A k6 gate failure in CI (#87).** The k6 step in `budgets` is blocking. Before #706 the hosted runner varied by about ±20 ms between runs within one runner class (the first blocking run on `main`, run 38995009120 @`cc16727`, measured an All MISS p95 of 139 ms against 150 ms, 11 ms of headroom), and the same-runner gate still has run-to-run noise. So one red run is not yet a regression:
- **First breach:** Leo or the Tech Coordinator re-runs the `budgets` job once, on the same sha. Agents never re-run workflows; they report the breach (the step summary's p50/p95/max) to the Tech Coordinator and wait.
- **Second consecutive breach on the same sha:** it is a real regression. Open a P1 issue with both runs' p50/p95/max per scenario (Risk MISS, All MISS, HIT) and links to both runs, then fix forward.
- **Never** loosen the 150 / 15 ms budgets, the k6 thresholds, the relative bound (× 1.15 + 10 ms) or the fast-class line (2.0 ms), add `continue-on-error`, or otherwise make the step non-blocking without an ADR change that Helms signs.

**Reseed peak and the storage cap (#109).**
- **Why a reseed peaks:** `TRUNCATE` inside the seed transaction keeps the old relfilenodes until `COMMIT`, so a reseed temporarily needs about old + new data. A local `--force` at scale 1.0 peaked at **533.8 MB** (`SEED_PEAK_EST_MB=542`, phase 1), over the 0.5 GB planning cap. Today a full book commits at 276–280 MB, so a full-book reseed estimates **~547–550 MB**. On a 512 MiB data directory the same run failed mid-COPY with SQLSTATE 53100 (data intact).
- **The guard:** before any destructive statement, a run that would TRUNCATE computes `SEED_PEAK_EST_MB` = current `pg_database_size` + the measured scale-1.0 size × scale (the 274 MB book plus the daily history window's measured size, 60 MB at the default 22 sessions, #629). Above `--cap-mb` (default **512 MB**), or if the size can't be read (fail closed), it exits 2 and changes nothing. `--max-mb` stays the separate committed-size budget, checked before COMMIT.
- **At the 512 MB default, a full scale-1.0 reseed is refused on purpose.** A first seed into an empty database (~280 MB peak) passes; reseeding a full book doesn't. Neon announced 1 GB per Free project on 2026-10-02, but the default stays 512 MB until Leo confirms the project's real cap. Production passes it through the `production` environment variable `SEED_CAP_MB` (deploy, default 512) or the db-ops `cap_mb` input (reseed, default 512), §14.2/§14.3 (#224).
- **Runbook: before a `SeedVersion` or `SEED_SCALE` bump, or a db-ops reseed.**
  - **Estimate first.** Peak ≈ production's last `DB_SIZE_MB` (the deploy log's seed step, or `app.seed_metadata.database_size_bytes`) + (274 MB + the history window, 60 MB at 22 sessions) × scale. With production at 343 MB after the #629 reseed, a `SeedVersion` bump at scale 1.0 estimates ~677 MB: under `SEED_CAP_MB=700`, and ~947 MB with Neon's ~270 MB of change history, under 1 GB. Reseeds stay at least 6 h apart.
  - **What a refusal looks like.** The seed step prints `SEED_PEAK_EST_MB=…` and `ERROR: reseed peak estimate is … MB …, over the 512 MB storage cap. Refused before TRUNCATE`, then exits 2. In **deploy** this happens *after* "Migrate Neon", so the Render deploy hook and the smoke test don't run and the deploy goes red. The previous data stays and the migrated schema stays backward compatible (§14.4). In **db-ops `reseed`**, the job fails with the same message and nothing changes. At the default cap, a db-ops reseed of a full book at scale 1.0 is always refused.
  - **Raise the cap first, when the estimate is over it:** Leo confirms the Neon cap, then Tech Coordinator sets the `production` environment variable `SEED_CAP_MB` (deploy) or dispatches db-ops `reseed` with a matching `cap_mb`. A seeder PR that raises `SeedOptions.DefaultCapMegabytes` also works. The wiring is #224 (Helms ruling on PR #217).
  - **If a bump was already refused:** set or raise `SEED_CAP_MB` (or revert the bump), then re-run Deploy from `main` via `workflow_dispatch` (Tech Coordinator, §14.2).
- **Stale local data:** dev databases seeded at `1.0.0` by earlier PR heads report the same version, so `--if-changed` skips and keeps the stale rows. Reseed them locally with `--force` (add `--cap-mb 1024` at scale 1.0). Never `--force` against Neon or production.

---

## 11. Testing

- **API integration tests** (`tests/Desk.Api.Tests`, xUnit + **Testcontainers Postgres 17**, seeded at `--scale 0.1` with `SEED=42`):
  - The grid whitelist drops unknown and malicious identifiers. Values are parameterized (inspect the generated SQL).
  - **Paging stability:** concatenating all blocks gives every id exactly once, under any sort.
  - **Summary row = independent SQL aggregate** over the same filter.
  - The LATERAL query keeps zero-bond deals. The aggregation grain is correct (no fan-out double counting).
  - **Shared DbContext across `Task.WhenAll` throws** (`InvalidOperationException`), and the per-task factory version passes.
  - Fund performance month counts per range. Mid-month inception.
  - **Auth:**
    - no session gives 401
    - an expired account is refused
    - lockout after 5 failures
    - the rate limiter returns 429 with `Retry-After`
    - maintenance mode returns 503 without opening a DB connection (assert on the connection counter)
  - Cache: HIT on repeat; 304 with `If-None-Match`.
- **Unit tests:** `GridQueryBuilder` SQL snapshots; column catalog to format mapping; weighted-average edge cases (zero/NULL weights give `null`).
- **Web unit tests (Vitest):** `toRows` columnar mapping; P2 column-def builder; number formatting (negatives, precision, colorblind palette); the debounced, `switchMap` query service (fake timers).
- **E2E (Playwright, against `docker compose`):**
  - log in
  - P1: scroll to the last row, then check the summary row; preset switch triggers a re-request with the new columns; quick filter fires exactly one completed request
  - P2: range switch
  - P3: progressive render with one delayed source; error isolation
  - P4: zero-bond deals visible
  - **Screenshots of every page in dark and light themes** saved to `docs/screenshots/` and attached to the PR.

---

## 12. Local development

**Prerequisites:** .NET 10 SDK, Node 22 LTS, Docker.

```bash
cp .env.example .env                       # .env is gitignored; never commit it
sed -i.bak "s/^POSTGRES_PASSWORD=$/POSTGRES_PASSWORD=$(openssl rand -hex 16)/" .env && rm .env.bak
set -a; . ./.env; set +a                   # load POSTGRES_PASSWORD / DATABASE_URL into this shell
docker compose up -d postgres              # Postgres 17 on localhost:5432 (db creditdesk, password from .env)
dotnet tool restore
dotnet ef database update --project src/Desk.Data --startup-project src/Desk.Data   # apply migrations
dotnet run --project src/Desk.Seeder -- --if-changed --scale 1.0                    # seed (skips if current)
dotnet run --project src/Desk.Api          # http://localhost:5180 (/health, /api)
cd web && npm ci && npm start              # http://localhost:4200 (proxies /api and /health to :5180)
```

The tools read `DATABASE_URL` (or `ConnectionStrings__<Source>`) from the environment. There's deliberately **no built-in default connection string**: credentials only ever come from `.env` locally, from CI configuration, or from the production secret. Both Npgsql keyword strings and `postgres://` URIs work. Creating accounts (`Desk.UserAdmin`) arrives in phase 2.

- **Agent sessions and credentials:** never export a Neon or production connection string in a shell that runs an agent session (Claude Code, Cursor, Grok). The human exports only local compose values for a session; tests use Testcontainers (ADR-0020 OQ-12).

Or the whole stack in containers: `docker compose up --build` gives the app on http://localhost:8080. Migrate and seed from the host as above; the app never migrates at startup.

**`.env.example`** (key names only):

```dotenv
DATABASE_URL=
ConnectionStrings__Core=
ConnectionStrings__Market=
ConnectionStrings__Surveillance=
ConnectionStrings__Pricing=
ConnectionStrings__Reference=
ConnectionStrings__App=
SEED=42
SEED_SCALE=1.0
MAINTENANCE_MODE=false
RATE_LIMIT_PER_USER_PER_MIN=60
RATE_LIMIT_GLOBAL_CONCURRENCY=8
DEMO_ACCOUNTS_JSON=
ASPNETCORE_ENVIRONMENT=Development
```

---

## 13. Deployment: Render + Neon

### 13.1 Neon

- One project, one database, Postgres 17.
- Use the **direct** connection endpoint, not `-pooler`, for the app. The API keeps its own Npgsql pool, and migrations need session features.
- The pool is capped explicitly: `Maximum Pool Size` = `DB_MAX_POOL_SIZE` (1–100, default 20; anything else falls back to 20, so a typo can't lift the cap), set on every connection string `IDataSourceRegistry` resolves (§5.1). Npgsql's own default of 100 is above what a small Neon compute accepts (`max_connections` scales with compute size). 20 covers the §7.2 request path (8 concurrent DB permits, up to 15 connections with the insights fan-out; start-up warns when it doesn't fit) plus background users (audit writer, DataProtection key reads), and two instances overlapping during a deploy (2 × 20) still leave room for migrations and manual sessions. It replaces any `Maximum Pool Size` (`MaxPoolSize`) already in a connection string, like `Command Timeout`; a `Minimum Pool Size` above the cap fails the first query. Rationale: ADR-0002, *Connection budget*.
- Connection string format: `Host=…;Database=…;Username=…;Password=…;SSL Mode=Require;Trust Server Certificate=false`. It's stored **only** in the Render dashboard as `DATABASE_URL` (`sync: false`).
- **Expect autosuspend:** the first query after idle may take about 0.5–1 s extra. Cache-first reads keep this rare.
- **Planner setting for the app role: `random_page_cost = 1.1`** (Helms, 2026-10-16; ADR-0008, #326). It keeps deep grid blocks (OFFSET ≥ ~10,000) on the sort indexes instead of a seq scan plus an on-disk sort. No migration sets it, because roles aren't migration-managed: Neon creates `neondb_owner`, and both the app (`DATABASE_URL`) and deploy (`NEON_DATABASE_URL`) connect as that role. Leo applies it by hand, once per Neon project or branch. Agents never connect to Neon.
  1. **Before:** from a checkout, `psql "<Neon direct connection string>" -q -v target=neon -f perf/explain-random-page-cost.sql > before.txt 2>&1` (the plans and summary print as NOTICE lines on stderr). The session is read-only; the header records Neon's `random_page_cost` and its source, and the summary covers the grid blocks plus two insights grids (`top_issuers_mv`, `spread_change_1m`).
  2. **Apply** (psql or the Neon SQL editor, as `neondb_owner`; idempotent, changes no data):

     ```sql
     ALTER ROLE neondb_owner IN DATABASE neondb SET random_page_cost = 1.1;
     ```

  3. **After:** reconnect and run step 1's command again into `after.txt`. The header must show `random_page_cost | 1.1 | database user`, and `role_settings` must show `{random_page_cost=1.1}`. Paste both files' headers and summaries on #326.
  4. The setting applies to **new** connections only. Restart the Render service from its dashboard so the API's pool reconnects; the deploy steps that follow (migrate, seed) pick it up on their next run.
  - **Roll back:** `ALTER ROLE neondb_owner IN DATABASE neondb RESET random_page_cost;`, then restart the service.
  - **Rotating or renaming the role** (Neon → Roles) loses the setting on a new role. Rerun step 2 for it.

### 13.2 Render (one Docker web service)

`render.yaml`:

```yaml
services:
  - type: web
    name: credit-desk-analytics
    runtime: docker
    dockerfilePath: ./deploy/Dockerfile
    plan: free            # bump to "starter" for always-on during a demo window
    region: virginia
    healthCheckPath: /health
    autoDeploy: false     # deploys are triggered by GitHub Actions (deploy hook) after migrations, see §14.2
    envVars:
      - key: DATABASE_URL
        sync: false
      - key: ASPNETCORE_ENVIRONMENT
        value: Production
      - key: ASPNETCORE_FORWARDEDHEADERS_ENABLED   # X-Forwarded-Proto + behind-proxy client address (below)
        value: "true"
      - key: MAINTENANCE_MODE
        value: "false"
      - key: CORS_ALLOWED_ORIGINS   # the GitHub Pages front end (ADR-0024); unset = no cross-origin access
        value: https://llevintza.github.io
      - key: RATE_LIMIT_PER_USER_PER_MIN     # §7.2; the code default matches
        value: "60"
      - key: RATE_LIMIT_GLOBAL_CONCURRENCY   # §7.2; the code default matches
        value: "8"
      - key: DEMO_ACCOUNTS_JSON
        sync: false
      - key: GEOIP_COUNTRY_DB   # build arg: bake the pinned DB-IP country file (#658, ADR-0034 Amendment 1)
        value: dbip
```

- **Demo-request queue keys** (ADR-0029, §7.1). Names and defaults only; set them in the Render dashboard (or `render.yaml` once the stories land). Whole numbers in the stated range; any other value keeps the default and logs a warning.

  | Key | Default | Range | Meaning |
  |---|---|---|---|
  | `ACCESS_REQUESTS_ENABLED` | `false` | exactly `true` turns it on | the request form, `POST /api/access-requests` and the admin `/api/admin/access-requests` endpoints; off is 404 |
  | `ACCESS_REQUESTS_MAX_PENDING` | 200 | 1–1,000 | pending requests before 503 |
  | `RATE_LIMIT_ACCESS_REQUESTS_PER_IP_PER_HOUR` | 3 | a positive whole number; never raise it in production (the #143 guard) | access requests per client address per hour before 429 |
  | `DEMO_ACCOUNT_DAYS` | 14 | 1–90 | days an approved demo account lasts |
  | `DEMO_ACCOUNTS_MAX` | 25 | 1–100 | active demo accounts before approval returns 409 |
  | `DEMO_PORTFOLIOS` | empty | portfolio ids, comma separated | grants for approved accounts; set a 3-portfolio demo set before `ENTITLEMENTS_MODE=grants` |
  | `ACCESS_REQUEST_RETENTION_DAYS` | 30 | 1–365 | days before pending, rejected and (after expiry) approved requests and expired demo accounts are purged |

  There are no email keys: the password is handed off by Leo (ADR-0029 §8 defers email).

- **Analytics and sign-in telemetry keys** (ADR-0034, #648). Names only; Leo sets the values in the Render dashboard (`sync: false`, #650), never in git, CI or the `production` environment. With none set, everything here is inert.

  | Key | Default | Range | Meaning |
  |---|---|---|---|
  | `ANALYTICS_KEY_SECRET` | unset (off) | base64 of at least 32 random bytes; shorter or not base64 stops start-up | the HMAC secret of the pseudonymous keys (`analyticsKey` on `/api/me`, GA `user_id`, sign-in events); unset turns the key and the sign-in telemetry off with one warning |
  | `ANALYTICS_KEY_SECRET_PREVIOUS` | unset | as above | the secret before a rotation, so #649's admin view resolves old keys; remove after 90 days |
  | `ANALYTICS_UMAMI_WEBSITE_ID` | unset | a UUID; anything else counts as unset, with a warning | served on `/health` as `analytics.umamiWebsiteId`. Set it on Render only after the Pages CSP allows `https://gateway.umami.is` (#657, R664-1) |
  | `ANALYTICS_GA_MEASUREMENT_ID`, `ANALYTICS_GA_API_SECRET` | unset | `G-…` and the stream's Measurement Protocol secret; both or GA stays off | `POST /api/analytics/ga` forwards to the app's own GA4 stream; `/health` says only `gaEnabled` |
  | `GEOIP_COUNTRY_DB_PATH` | unset; `start.sh` sets it to `/app/geoip/dbip-country-lite.mmdb` when the image has that file | a DB-IP country MMDB file | sign-in countries; unset or unreadable records `null`. The image has the file only when built with `GEOIP_COUNTRY_DB=dbip` (`render.yaml`; default `skip`, so CI and compose have none) |
  | `SIGNIN_EVENT_RETENTION_DAYS` | 90 | 1–365 | days `app.sign_in_event` rows are kept |
  | `SIGNIN_EVENT_MAX_ROWS` | 20,000 | 1,000–40,000 | the newest rows kept; raising it past the default needs the §5.4 budget re-check (and ADR-0034 §C) first |
  | `ACCESS_ALERT_MAX_ROWS` | 2,000 | 100–5,000 | the `app.access_alert` rows kept: acknowledged ones go first, then cheap open ones (address, unknown identifier), and alerts on real accounts last (#649); raising it past the default needs the §5.4 budget re-check (and ADR-0034 §C) first |
  | `ACCESS_ALERT_ACCOUNT_FAILURES`, `ACCESS_ALERT_ACCOUNT_WINDOW_MINUTES` | 5, 15 | 2–100, 1–1,440 | H1: that many failed sign-ins of one key in the window |
  | `ACCESS_ALERT_ADDRESS_FAILURES`, `ACCESS_ALERT_ADDRESS_WINDOW_MINUTES`, `ACCESS_ALERT_ADDRESS_ACCOUNTS` | 10, 60, 3 | 2–1,000, 1–1,440, 2–100 | H2: that many failures from one address in the window, or failures for that many keys |
  | `ACCESS_ALERT_TRAVEL_HOURS`, `ACCESS_ALERT_TRAVEL_ADDRESSES` | 12, 3 | 1–168, 1–100 | H3: one key's sign-ins from more than one country in the window, or, without a country, from more addresses than this |
  | `ACCESS_ALERT_NEW_UA` | `true` | `true`/`false` | H4: a sign-in with a browser/OS family the key hasn't used before |
  | `ACCESS_ALERT_KEYS_PER_BATCH` | 32 | 1–256 | keys checked per audit batch; the rest wait for the next batch |

- **OpenTelemetry keys** ([ADR-0037](docs/adr/0037-observability-otel-backend.md), #696). The standard OTel SDK variables, names only; Leo sets the values in the Render dashboard, never in git or `render.yaml` (a Blueprint sync keeps dashboard vars the file omits). Unset endpoint means telemetry off: no provider or exporter is registered, as in local runs, CI and tests.

  | Key | Default | Range | Meaning |
  |---|---|---|---|
  | `OTEL_EXPORTER_OTLP_ENDPOINT` | unset (off) | the backend's OTLP/HTTP base URL; the SDK appends `/v1/traces`, `/v1/metrics`, `/v1/logs` | turns traces, metrics and logs on |
  | `OTEL_EXPORTER_OTLP_HEADERS` | unset | `Authorization=Basic <token>` as the backend's setup page gives it | the OTLP token; a secret |
  | `OTEL_EXPORTER_OTLP_PROTOCOL` | `grpc` (SDK) | `http/protobuf` for the managed gateway | wire protocol |
  | `OTEL_TRACES_SAMPLER_ARG` | 1 | 0–1; anything else keeps 1 and logs a warning | share of root traces kept (parent-based ratio sampler); `/health/db` keeps 1% of its own, `/health` and static files none |

- **DB-IP country file: monthly refresh** (#658, #650, ADR-0034 Amendment 1). The pin is one line, `deploy/geoip/dbip-country-lite.sha256` (the `.gz`'s SHA-256 and `dbip-country-lite-YYYY-MM.mmdb.gz`). DB-IP publishes on the 1st and serves only the current and previous month.
  - **Each month** (Leo's #650 step asks for it): a small `[workflows]` PR changes that line to the new month. Change the file name to the new month and build locally with `docker build -f deploy/Dockerfile --build-arg GEOIP_COUNTRY_DB=dbip .`: the old checksum fails on purpose and the error prints the downloaded file's SHA-256. Put that in the pin, build again, and paste the `GeoIP: DB-IP YYYY-MM verified` build line in the PR.
  - **If it's missed** past the end of the following month, the pinned file 404s: builds still pass, but the image ships **without** the file and the Render build log shows `WARNING: GeoIP: the pinned DB-IP release YYYY-MM is not available`. Countries are `null` until the bump deploys. A checksum mismatch, by contrast, fails the build.
  - **To build without it on Render**, set `GEOIP_COUNTRY_DB` to `skip` in `render.yaml` (a Blueprint sync writes it back).
  - **A one-off download failure gets cached.** A timeout, network error or 5xx also builds without the file (the same fail-soft path; the coordinator's decision on #658), and the build cache keeps that layer until the pin file changes. If a Render build log shows the `WARNING: GeoIP` line for a month that is still current, Leo or Tech Coordinator runs Render's "Clear build cache & deploy" once, or the next monthly bump fixes it.
  - The licence is CC BY 4.0: `/app/geoip/NOTICE` beside the file, the `/privacy` line and the Access monitor link carry the attribution. Never commit an `.mmdb` (`.gitignore`).
- **Blueprint sync wins over the dashboard.** A sync writes every `value:` key back, `MAINTENANCE_MODE` and the rate limits included, so a dashboard-only change lasts until the next sync. Change those in `render.yaml`. `sync: false` keys (`DATABASE_URL`, `DEMO_ACCOUNTS_JSON`) are set in the dashboard and never overwritten, and a var set in the dashboard that the file omits is kept.
- **Client address behind the proxy** (`ClientAddress`, ADR-0005, #116, #165). `ASPNETCORE_FORWARDEDHEADERS_ENABLED=true` turns on the host's `X-Forwarded-Proto` handling (the app strips `X-Forwarded-For` from it, so the remote address stays the socket peer) and puts the resolver into behind-proxy mode. That key feeds the per-IP login window and the anonymous token bucket.
  - Headers are believed only when the socket peer is a private address (Render's network) or is in `CLIENT_ADDRESS_TRUSTED_HOPS`.
  - Trailing `X-Forwarded-For` hops that are private or trusted are skipped. A Cloudflare hop always ends the skip.
  - If the hop Render saw is a Cloudflare range, the client is `CF-Connecting-IP`. Without that header the key is the edge, which every client behind it shares (fail closed). If the hop isn't Cloudflare, that hop is the client. `True-Client-IP` and the rest of `X-Forwarded-For` are never used.
  - Unset (local, compose, CI), the socket peer is the client.
- **`CLIENT_ADDRESS_TRUSTED_HOPS`** (optional, dashboard only, not in `render.yaml`; default empty, so nothing extra is trusted). It lists public proxy CIDRs between Cloudflare and the app, comma or space separated. A peer in a listed range is believed, and a trailing hop in one is skipped like a private hop. It exists to fix, without a release, a shared login key that the `Client address fell back to a shared key (DirectHop)` log line traces to an unlisted hop. The start-up line `Client address resolver: … TrustedHops=…` shows what was parsed. **Never list a range clients connect from:** every client in it would be skipped or believed.
  - **Start-up fails** (#418) on an entry wider than **IPv4 /8 or IPv6 /32**, which rules out `0.0.0.0/0` and `::/0`. A /8 is the widest private block (`10.0.0.0/8`, already trusted) and wider than any proxy range (Cloudflare's widest is a /13); a /32 is a whole RIR allocation to one network. Anything wider spans networks clients connect from.
  - **Start-up also fails** on an entry that isn't a CIDR: a typo, a bare address (write `/32` or `/128`), bits set past the prefix (`198.51.100.1/24`), or an IPv4-mapped IPv6 range (`::ffff:0:0/96`; the resolver compares those addresses as IPv4, so it would never match: use the IPv4 form). The error names the offending entry and nothing else from configuration, e.g. `CLIENT_ADDRESS_TRUSTED_HOPS: '0.0.0.0/0' is wider than /8, the widest trusted hop allowed`.
  - The variable is read at start-up, so a bad value set in the dashboard stops the next deploy or restart. Fix the value and redeploy.

- **`deploy/Dockerfile`**, multi-stage:
  1. `node:22` builds `web/` (`npm ci && npm run build`).
  2. `mcr.microsoft.com/dotnet/sdk:10.0` publishes `Desk.Api` and copies the SPA into `wwwroot`. The **EF migrations bundle** is built in GitHub Actions (`deploy.yml` / `db-ops.yml`), not in this image (ADR-0016).
  3. `mcr.microsoft.com/dotnet/aspnet:10.0` is the runtime, as a non-root user. `ASPNETCORE_HTTP_PORTS=${PORT:-8080}` via `start.sh`.
- **`deploy/start.sh`** only starts the app: it fails fast with a clear message if `DATABASE_URL` is missing, then runs `exec dotnet Desk.Api.dll`.
  - **Migrations and seeding are not done at boot.** GitHub Actions runs them before triggering the deploy (§14.2).
  - That way a cold start on the free tier never runs DDL, and a failed migration never reaches a running container.
- **Free-tier realities:**
  - The instance spins down after about 15 min idle, and the next request takes about 30–60 s. The login page's "Waking the server…" state covers it.
  - Monthly free instance hours are limited, so **no keep-awake pinger.**
  - For a scheduled demo or review window, switch `plan` to `starter` temporarily.
- **`/health` alerting threshold** (Helms, 2026-10-16, #303): an **incident is 3 consecutive `/health` timeouts**. A single 10 s timeout followed by a normal 200 is accepted on the free tier: note it, don't escalate. Two in a row: keep watching. Where it applies:
  - **Deploy smoke** (§14.2): its `/health` poll already tolerates single misses. Each poll (60 s per request) that times out or errors is retried 15 s later, and the poll loop fails only when `/health` hasn't reported the merged SHA within 15 minutes. The follow-up `GET /` and `GET /api/me` checks are single-shot (10 s, no retry), so a timeout there fails the step too. A failed smoke is a deploy failure, not a timeout count.
  - **Manual or ad-hoc checks** (runbook: [`docs/deployment-setup.md`](docs/deployment-setup.md#troubleshooting)): apply the 3-in-a-row rule to consecutive requests from one watcher. Watch `/health` only, never `/health/db` (§7.2), and don't leave a watcher running: a standing poller is a keep-awake pinger.
- **`/health` returns the build's git SHA** (`{"status":"ok","version":"<sha>"}`, baked in with a Docker build arg), so the pipeline can confirm the new build is live.

### 13.3 One-time setup (done by hand by the repo owner)

**Detailed, click-by-click guide: [`docs/deployment-setup.md`](docs/deployment-setup.md)** (Neon, Render, GitHub protections, then production secrets, the Claude review environment, the first deploy, rotation and troubleshooting). The summary:

1. **Neon:**
   - Create project `credit-desk-analytics` (Postgres 17, region close to Render's).
   - Copy the **direct** connection string.
2. **Render:**
   - New → Blueprint → this repo (`render.yaml`).
   - Set `DATABASE_URL` in the dashboard.
   - Copy the service's **Deploy Hook URL** (Settings → Deploy Hook).
3. **GitHub protections first** (before any production secret):
   - Environment **`production`:** deployment branch `main` only. **No required reviewers** — none exists that could approve, and merges to `main` auto-deploy. Controls are the pre-merge review gate, required status checks (once the main ruleset is active), `deploy.yml` migrate/smoke, and README §14.4.
   - Ruleset on `main` (once active): required status checks: every CI job except `review` (`secrets`, `api`, `web`, `coverage`, `compose-smoke`, `workflows`, `db-tools`, `gate-tests`). No required approving review (every bot acts as `llevintza` and cannot self-approve). No force-push or deletion of `main`.
4. **Then** add the `production` environment secrets (not `APP_URL` yet):

   | Kind | Name | Value |
   |---|---|---|
   | secret | `NEON_DATABASE_URL` | Neon direct connection string (Npgsql format) |
   | secret | `RENDER_DEPLOY_HOOK_URL` | Render deploy hook URL |
   | variable | `SEED_SCALE` | `1.0` |
   | variable | `SEED_CAP_MB` (optional) | reseed peak cap in MB; unset means 512 (§10, #224). Set it only after Leo confirms the Neon cap |
   | secret | `ECON_DATA_API_KEY` (later, optional) | the public economic-data API key, only once a licence-checked series is enabled (ADR-0030; injected on the ingest fetch step only). The first three sources need no key |
   | variable | `INGEST_MAX_MB` (optional) | the ingest's pre-write size budget in MB; unset means 350 (§5.4, #549) |

5. **Claude review (Leo's decision, 2026-10-07):** environment **`claude-review`** (no branch restriction, no required reviewers) holding spend-capped `ANTHROPIC_API_KEY`. Never `production`, never a repository secret. Same-repo PRs use this key; forks and Dependabot skip. The `review` check stays non-required.
6. **Last:** after Tech Coordinator's go-ahead, set `production` environment variable `APP_URL` to the service URL (no trailing slash). That variable turns deploys on.
7. **Merge to `main`.** The deploy workflow migrates, seeds, deploys and smoke-tests.
8. **Create reviewer accounts** with the UserAdmin CLI locally, pointed at Neon (§7.1), or approve demo requests in the admin view once `ACCESS_REQUESTS_ENABLED` is on (ADR-0029). Share credentials out of band.

---

## 14. CI/CD

### 14.1 CI: `.github/workflows/ci.yml`, on every PR and on `main`

1. **api:**
   - `dotnet build -warnaserror`
   - `dotnet test` with **coverlet.MTP** Cobertura (Testcontainers needs Docker, available on the `ubuntu-24.04` runner). Generated OpenAPI / `obj` sources are excluded (`GeneratedCodeAttribute`, `**/obj/**`, `**/*.generated.cs` in `tests/testconfig.json` and the same `--coverlet-exclude-by-file` flags). Do **not** exclude `CompilerGeneratedAttribute` (that drops `Program.cs` lambdas). Do not use `dotnet test --collect "XPlat Code Coverage"` (VSTest collector; this repo is MTP).
   - `dotnet ef migrations has-pending-model-changes` must be false
2. **web:**
   - `npm ci && npm run lint && npm test -- --watch=false --coverage && npm run build`
   - Vitest coverage via `@vitest/coverage-v8` (lcov + text-summary)
   - `npm test` first runs `test:tooling`: `node --test` with `--experimental-test-coverage` over `web/scripts` and `web/eslint-rules` at **≥80% line and branch** (#317); the report prints in the web job log
   - the README §10 bundle budget is enforced by `web/scripts/bundle-budget.mjs`, run by `npm run build` after `ng build`: the Brotli size (q1, in the API's 16 KB writes, #252) of the initial JS + CSS that `index.html` loads, plus every file those reach through a static `import`/`export … from` or CSS `@import`, followed transitively (#204, #259); exit 1 above 500 KB, and it fails closed when it can't measure (#145). The raw-size `angular.json` budgets remain a second guard
3. **coverage:** job summary of line/branch % per project, with covered/total counts in each cell, plus a **slack** line per suite (#227): how many covered lines or branches can be lost before the no-drop check fails, and how many more make a baseline bump due; informational, no rule change. It also shows the coverlet scope (exclusions); **diff coverage ≥ 80%** vs the merge-base with the PR base; **overall % must not drop** vs `perf/coverage-baseline.json` at BASE_SHA. **Precision and tolerance (#318):** the no-drop check compares the measured percentage at full precision (covered/total, unrounded) with the 1-decimal floor, and allows a dip of at most `baselineMatchTolerancePercent` (0.1pp; the gate rejects any value above 0.1) **in the drop direction only**: with a 98.8% floor, 98.74% passes and 98.6% fails. The committed baseline may never sit below the floor (no tolerance there). It must match measured within the same tolerance in either direction, compared at measured precision, so run-to-run jitter neither fails the gate nor forces a baseline edit, while a real improvement of more than 0.1pp (e.g. 98.92% vs a committed 98.8) still has to be committed. The tolerance applies to line and branch for both suites. The summary prints covered/total counts per suite. CI checks out BASE_SHA into `_base` (`fetch-depth: 0`, `persist-credentials: false`) and **always** runs **`_base/perf/coverage-gate.mjs`**. There is no HEAD fallback and no `_default` checkout. A BASE_SHA without the gate (retarget, stale base, deleted gate, rewound main) **fails closed** before `node` — bootstrap is closed after #5 (`741b19eb`); rebase onto main. The push that rewinds main runs the rewound commit's own `ci.yml` (pre-#5: no coverage job); only the main ruleset (no force-push) prevents that. Thresholds, tolerance, and the floor are read from BASE_SHA (`git show $BASE_SHA:…`), never from the PR head or the pushed commit. Exact JSON schema; NaN-safe comparisons (`!(actual >= floor)`); schema failures are written to the log and step summary. A PR that lowers a min, turns off `overallMustNotDrop`, or widens the tolerance fails. PRs whose base is not the default branch fail closed. `pull_request` `edited` re-runs the gate (retarget). Empty / zero / unknown `github.event.before` **fails closed**. On `push` to main, BASE_SHA is `github.event.before`; the gate runs from `_base` with `--base-dir _base --default-sha "$BASE_SHA"` (`--default-sha` is the floor SHA, since `--base` is the #213 diff base; without it the floor is `--base`, never the default-branch tip, #110); empty `--base-ref` is empty (not `"true"`); the retarget check runs only on `pull_request`. A baseline may be lowered **ONLY for a documented change in measurement scope**, never to absorb a real coverage drop. Any lowering must be its own `[workflows]` PR with `perf/coverage-override.json` `{from, to, reason}` (applied only when that file differs from BASE_SHA; checked against the BASE_SHA floor and measured numbers) and sign-off from Code Reviewer, Tech Coordinator and Helms. A PR may raise the committed baseline to match measured coverage. A missing base SHA, merge-base, or `git show`/`git diff` error **fails closed**. Changed `src/` or `web/src` files with no coverage data count as 0% toward the diff gate (never skipped). Thresholds live in `perf/coverage-thresholds.json`.
4. **compose-smoke:** `docker compose up -d --build` and the same `/health` + `/` + `/api/me` checks the deploy smoke test runs
5. **secrets:** gitleaks over the branch history (`--log-opts=HEAD`)
6. **workflows:** actionlint + shellcheck
7. **db-tools:** `.github/actions/build-db-tools` on a clean checkout (no prior `dotnet restore`/`dotnet build`, no secrets, no production environment, no DB). Asserts `dbtools/efbundle` and `dbtools/seeder/Desk.Seeder`. The `api` job also uses this action, but only after `dotnet build`, which does not catch a missing restore on deploy/db-ops.
8. **gate-tests:** `node --test --experimental-test-coverage` on `perf/coverage-gate.mjs` at **≥80% line and branch**. It also runs `.github/scripts/concurrency-wiring.test.mjs`, which asserts the CI and Deploy concurrency wiring below (#207) and that every workflow job runs on `ubuntu-24.04` (#321). `.github/scripts/ci-image-pins.test.mjs` (#255) checks every container image a workflow runs (`docker run`, `image:`, `uses: docker://`). Each must be pinned by digest and match the tag and digest of its Dependabot-tracked pin, `deploy/ci-images/<name>/Dockerfile` or, for the `api` job's postgres service, `docker-compose.yml`, after stripping the `mirror.gcr.io`/`docker.io`/`library/` prefixes (ADR-0025). Each ci-images Dockerfile also needs its Dependabot `directories:` entry. A bump on one side only fails `gate-tests`.
9. **budgets:** the compose stack migrated and seeded at scale 1.0, with a throwaway account (generated password, masked). `node perf/payload-size.mjs` fails above the Risk first-block budget and warns above All (README §10), and fails when the largest P2 response (fund 1 ITD, `GET /api/funds/1/performance?range=ITD`) is 5 KB or more on the wire (README §6). It fails closed (exit 2, #136): every call must be a 200 whose body decodes (br/gzip) and parses, and each P1 block must carry the requested columns + `id` with 200 rows in every column and `rowCount` ≥ 200, so a short or empty 200 can't print `ok`. Its tests (`perf/payload-size.test.mjs`, a stub API) run in `gate-tests`. Then `perf/bundle-wire-bytes.mjs` (#348) on the SPA copied out of the app container (`docker compose cp app:/app/wwwroot`): for every root `.js`/`.css`, the bytes the API sends with `Accept-Encoding: br` must not exceed `bundle-budget.mjs`'s Brotli-q1, 16 KB-slice estimate (#252), and an empty directory fails. Then `perf/LastBlockCheck` (#43 AC4): with ≥ 18,000 rows, the final 500 ids of the Risk view sorted by `market_value` desc and every summary SUM must equal independent SQL. Any mismatch exits 1 and fails the job. Then k6 (`perf/positions.js`, `grafana/k6` pinned by digest, #135) on the same stack, with the per-user rate limit raised for that run's app only (a compose override in the job; never `render.yaml` or the production defaults): p50/p95/max (from the script's own `handleSummary()`, #271: `SUMMARY_JSON` names the file, and only `metrics` are written, never `setup_data`) for the worst-case MISS (Risk and All presets, the whole book under a never-asked filter) and the HIT (`X-Cache: HIT` asserted). Since #706 ([ADR-0039](docs/adr/0039-budgets-same-runner-ab.md)), main (`HEAD^1`) runs beside the head as a second app on port 8081 against the same database, and main's copy of `perf/positions.js` runs four rounds in ABBA order. Main's copy of `.github/scripts/budgets-gate.mjs` judges the head arm against main and against 150 / 15 ms (the 150 ms MISS budget blocks on a fast-class runner; README §10 has the rules) and writes both arms' numbers to the step summary. Main's own breaches are warnings. The step is blocking (#87): a regression, a head breach or a failed head check fails the step and the job, and `budgets` is a required check on `main`. A single over-budget run is re-run once by Leo or the Tech Coordinator (never by an agent); a second consecutive breach on the same sha is a regression that gets a P1 issue and a fix forward, never a looser budget or `continue-on-error` without a Helms-signed ADR change (README §10).
10. **e2e:** the compose stack (with `e2e/docker-compose.e2e.yml`: higher per-user limits for one automated user) migrated and seeded at scale 0.2, a throwaway viewer (generated, masked password), then Playwright: log in, the P1 acceptance flows, no console or CSP errors, and dark/light screenshots of every page. The HTML report and screenshots are uploaded as the `e2e-report` artifact, kept 3 days. The repo is public, so the artifact is world-readable: the raw `e2e/test-results` stay out. The login setup enters the throwaway password through `locator.evaluate`, whose step title carries no value (a `fill` step would print it in the report), and the `secret-guard` reporter fails any run whose report contains the password (#155, #452).

**Budgets and e2e hardening (#137, #139, #256, #257):** `Desk.UserAdmin` is built in its own step, so its build output and errors stay visible. The password capture then runs `--no-build`, `unset`s the captured output, and fails with `::error::Desk.UserAdmin printed no password line` if the format changes. Every `::add-mask::` escapes `%` as `%25`. The `/health` waits fail with `::error::app /health never came up` instead of falling through; compose already waits for Postgres's healthcheck. Containers get only what they need: k6 mounts `$RUNNER_TEMP/k6`, never all of `$RUNNER_TEMP`, which holds the runner's file commands. Workspace mounts (gitleaks, actionlint, shellcheck) are read-only, and `.github/scripts/workflow-hardening.test.mjs` asserts both. k6 exit 99 reports a crossed threshold or failed check. Any other non-zero exit reports that k6 did not complete (104 config, 107 script exception, 108 abort) and prints the compose logs.

**Per-area runs (#169, [ADR-0023](docs/adr/0023-per-area-ci-jobs.md)):** on `pull_request`, a `changes` job runs `.github/scripts/ci-changes.mjs` **from the BASE_SHA checkout** over `git diff --name-only --no-renames BASE...HEAD` and sets one flag per area. Docs (`*.md` anywhere except under `src/` and `web/src/`, where only `AGENTS.md`/`CLAUDE.md` count; `docs/**`; `.claude/skills/**`) set none. Shared triggers (`.github/**` other than Markdown, `Directory.*.props`, `global.json`, `dotnet-tools.json`, `*.sln`/`*.slnx`, lockfiles, Docker/compose files, `perf/coverage-*`, `tests/testconfig.json`, `.gitleaks.toml`), any path that matches no area, and an empty diff set every flag.

| Area | Paths | Jobs it runs |
|---|---|---|
| `api` | `src/Desk.Api/**`, `src/Desk.Data/**`, `src/Desk.UserAdmin/**`, `tests/Desk.Api.Tests/**`, `perf/*/**` (the .NET benchmark projects in `CreditDesk.slnx`), `deploy/start.sh` (linked into `Desk.Api.Tests`) | `api`, `coverage` (.NET) |
| `web` | `web/**` | `web`, `coverage` (web) |
| `db` | `src/Desk.Data/**`, `src/Desk.Seeder/**`, `tests/Desk.Data.Tests/**`, `tests/Desk.Seeder.Tests/**` | `api` (all .NET suites, migrate, seed), `db-tools`, `coverage` (.NET) |
| `app` | `deploy/**`, `e2e/**`, `render.yaml`, plus any `api`, `web` or `db` change | `compose-smoke`, `e2e`, `budgets` |
| `perf` | `perf/**` | `budgets` |

`secrets`, `workflows`, `gate-tests` and `perf-deps` (#198: `npm ci` in `perf/`, `node --check parse-bench.mjs`, a msgpack round-trip; no DB, no secrets) always run. Jobs are skipped by a job-level `if:` (never a workflow-level `paths` filter), so a skipped job keeps its exact name and still reports. A job skips only when its flag is exactly `false`: on `push` to `main`, on a base without the classifier, or when `changes` fails, the flags are empty and **every job runs**. Such a skip is not a "skipped" suite under gate clause 1; any other skip is (Code Reviewer checks the `changes` job summary). Clause 1 still applies in full to every job that runs. `coverage` passes `--suites` with the suites that ran; a suite that did not run is skipped by the gate, not passed on stale data, and a suite that ran without coverage data, or a skipped suite whose sources changed, fails closed.

**Image pulls (#332, [ADR-0025](docs/adr/0025-ci-image-pulls-without-docker-hub-limits.md)):** CI makes no anonymous Docker Hub pull on a normal run, and every image stays pinned to the same digest. gitleaks and k6 come from their publishers' ghcr.io images. Jobs that pull other Docker Hub images (`workflows`, `api`, `compose-smoke`, `budgets`, `e2e`) first run `.github/actions/docker-hub-mirror`, which adds `mirror.gcr.io` as the runner's registry mirror, with Docker Hub as the fallback. The `api` job's postgres service starts before any step, so it references `mirror.gcr.io/library/postgres` at the same digest directly. No registry credentials are used.

**Runner image (#321):** every job in every workflow (CI, Deploy, db-ops, gitleaks, Pages, Claude review) runs on the pinned `ubuntu-24.04` image, never the moving `ubuntu-latest` label, which GitHub moves to Ubuntu 26 from 2026-10-19. A runner never changes under a job without a change in this repository. Moving to Ubuntu 26 (`ubuntu-26.04`) is a deliberate `[workflows]` PR, made only after a verification run of the full CI on that image (.NET, Node, the Postgres service container, Playwright e2e, k6, gitleaks and the db-tools build all green, with no coverage change) recorded in the PR. Re-evaluate by 2027-04-01, or sooner if GitHub announces a retirement date for `ubuntu-24.04`. `gate-tests` fails on any job that is not on `ubuntu-24.04`.

**Concurrency (#207):** each `push` run has its own group (`ci-push-<sha>`) and is never cancelled, so every commit that lands on `main` gets a full CI run even when merges land back to back. `pull_request` runs share one group per PR number (`ci-pr-<number>`, never the ref) with `cancel-in-progress`, so a new push to a PR cancels the superseded run. A merged PR's `edited` event resolves to `refs/heads/main`; keyed by PR number, it can't touch a `main` run. A shared group per ref is not safe on `main`: GitHub keeps only one pending run per group, and a newer pending run cancels the older one before any job starts.

Nothing deploys from PR branches. `deploy.yml` additionally refuses a `workflow_run` unless the triggering CI run was a **`push` to `main` on this repository**, and refuses `workflow_dispatch` unless the ref is exactly `refs/heads/main` (case-sensitive bash; GitHub `==` is not). A PR whose head branch is named `main` is not a deploy. The SHA being deployed **MUST** equal the current tip of `main`, so re-running an old CI or deploy run cannot roll production back.

### 14.2 CD: `.github/workflows/deploy.yml`, on push to `main` (after CI passes)

Triggered by `workflow_run` of CI on `main` with `conclusion == success`, or by `workflow_dispatch`. The `workflow_run` `branches: [main]` filter matches the triggering run's **head branch**, so jobs that use the `production` environment (and `DATABASE_URL`) also require:

- **`workflow_run`:** `event == push` **and** `head_branch == main` **and** `head_repository.full_name == github.repository` **and** `conclusion == success`
- **`workflow_dispatch`:** ref is exactly `refs/heads/main` (case-sensitive bash in the no-secrets `gate` job; GitHub's expression `==` is case-insensitive)
- **SHA:** `workflow_run.head_sha` or `github.sha` equals the current tip of `main` (re-runs of old successful CI/deploy runs are refused)

`DATABASE_URL` is injected only on the migrate and seed steps. A failing migrate/seed command fails the step (`defaults.run.shell: bash` enables `pipefail`, so `cmd | tee` does not swallow the command's exit code). Deploy's `release` job and db-ops' `run` job, the two jobs that reach Neon, share `concurrency: group: production` with `cancel-in-progress: false`. An **in-progress** job is never cancelled. GitHub keeps a single pending job in the group, so a **newer pending one cancels the older pending one**. The group therefore sits on those two jobs only, never on a workflow and never on Deploy's `gate` or `preflight` (#207, #242), and each run enters it **once**, after its own checks:
- **Deploy vs Deploy:** a Deploy for a SHA that is no longer the tip ends at the gate and never enters the group. Only a tip's `release` can be pending. A newer tip's `release` can replace it, and then the newer tip deploys. preflight (which only checks that three values are set) is outside the group, so a run's own `release` can't replace the tip's pending preflight.
- **db-ops vs Deploy:** db-ops' `gate`, outside the group, refuses with an error, and nothing runs, while any Deploy run isn't `completed` (queued, waiting, pending or in progress). It reads the run list with `actions: read` and fails closed if the list can't be read. A db-ops dispatch therefore never becomes the pending job that replaces the tip's `release`. The residual is a narrow race: a Deploy that starts in the seconds between db-ops' check and its `run` job queueing. A Deploy that queues while db-ops is pending replaces db-ops, never the reverse, so the tip still deploys. Dispatch db-ops again afterwards.
- GitHub's `concurrency.queue: max` (a FIFO of up to 100 pending) would remove even that window, but the pinned actionlint 1.7.12 rejects the key. Adopting it is a later `[workflows]` change once actionlint supports it.

A SHA that is no longer the tip of `main` is skipped, not failed. The run still concludes success, so the gate writes a `::warning::` and a **"Deploy skipped: <sha> is not the tip of main"** job summary saying nothing was migrated, seeded or released. `release` re-checks the tip as its first step: if main moved while it waited in the group, it writes the same `::warning::` and summary, and every later step is gated on that check. `concurrency-wiring.test.mjs` asserts all of this, including the exact CI trigger set and the absence of job-level groups in CI (#243).

| Job | Steps |
|---|---|
| **1. db-tools** | `.github/actions/build-db-tools`: NuGet restore for `linux-x64`, then the **EF Core migrations bundle** (`dotnet ef migrations bundle --self-contained -r linux-x64`) and the **seeder** (`dotnet publish src/Desk.Seeder -c Release -r linux-x64 --self-contained`). `dotnet tool restore` is not a package restore. A password-less design-time `DATABASE_URL` is set only while bundling; production `DATABASE_URL` stays on the migrate/seed steps. |
| **2. migrate** | Run the bundle against `NEON_DATABASE_URL`. A no-op when current. A failure **stops the deploy**: the running app keeps serving the old schema. A migration that adds a `STORED` generated column (#460's `weight_f8`, #459's `face_weight_f8`) rewrites `core.position_snapshot` under an `ACCESS EXCLUSIVE` lock, so the running app's grid reads queue for the rewrite (seconds at ~77 MB on Neon; ADR-0006). |
| **3. seed** | Run `Desk.Seeder --if-changed --scale $SEED_SCALE --cap-mb $SEED_CAP_MB`. It compares the seed **version** (a constant in the seeder, bumped whenever the generator or schema changes), the scale and the generator seed number (`--seed`, default 42) with `app.seed_metadata`, and does nothing when all three match and the seeded tables hold data (`SEED_ACTION=skipped`). When they differ, it truncates and reloads all seeded tables in one transaction; the metadata row is written in the same transaction after a pre-commit size guard. The step prints the DB size and fails over budget (§5.4). **Before it truncates, a reseed is refused (exit 2, nothing changed) when `SEED_PEAK_EST_MB` exceeds `--cap-mb`.** The cap is the `production` variable `SEED_CAP_MB` (default 512; the step fails before the seeder if it isn't a whole number 1–999999). A skip never checks the cap. A refusal comes after migrate, so deploy and smoke don't run. **Operator path:** before a `SeedVersion` or `SEED_SCALE` bump, estimate the peak (§10 runbook) and confirm the Neon cap; if the estimate is over the cap, set `SEED_CAP_MB` (or raise `SeedOptions.DefaultCapMegabytes`) first. If a deploy was refused, set or raise it (or revert the bump), then Tech Coordinator re-runs Deploy via `workflow_dispatch`. |
| **4. deploy** | `curl -fsS -X POST "$RENDER_DEPLOY_HOOK_URL"` triggers Render to build the Dockerfile at this commit. `.github/scripts/render-deploy.mjs` reads the deploy id from the hook's response, logs it and adds it to the job summary; a response without one is a warning, not a failure (#302). |
| **5. smoke** | Poll `$APP_URL/health` (up to 15 min, every 15 s; the free tier builds slowly and cold-starts) until `version` equals `github.sha`. Then `GET /` returns 200 HTML, and `GET /api/me` returns 401 (auth enforced). Anonymous `GET /swagger` and `GET /openapi/v1.json` (no redirect followed) must not return 2xx: 404 when Swagger is off, a 301 to the public UI shell and a 401 for the document when it's on (§8, #94/#105); a 2xx or no answer fails the deploy (#110). If `/health` never reports the commit, the step reads Render's status for that deploy id with the optional `production` secret `RENDER_API_KEY` and logs it, so a failed build (`build_failed`), a failed start (`update_failed`), a cancel and a slow start (still in progress) read differently. Without the key it logs "Render deploy status could not be read (no API key)". The smoke fails the same way either way, and the key and hook URL are never printed (#302). The workflow summary shows URL, version, migration list, seed action (`SEED_ACTION=skipped` / `seeded`) and DB size. |

### 14.3 Manual database operations: `.github/workflows/db-ops.yml` (`workflow_dispatch` only, `production` environment)

Inputs:
- `operation`: `migrate` | `reseed` | `size-report`
- `scale`: default `1.0`
- `cap_mb`: reseed peak cap in MB, default `512`. The Guard step fails unless it's a whole number 1–999999, before any database step; it reaches the seeder only through `env` (`--cap-mb "$CAP_MB"`)
- `confirm`: must equal `RESEED-PRODUCTION` for `reseed`; otherwise the job fails before touching the database

Dispatch is refused unless the run is from exact `refs/heads/main` (case-sensitive) at the current tip of `main`. `DATABASE_URL` is injected only on the step that talks to Neon. It is also refused while a Deploy run is in flight (#242, §14.2), so a dispatch can't cancel a pending deploy; dispatch again when it finishes.

`reseed` drops and reloads the synthetic data (never the `auth` schema or user accounts) and writes the `app.seed_metadata` row in the same transaction, after the pre-commit size guard. **A reseed is refused (exit 2) before TRUNCATE when `SEED_PEAK_EST_MB` exceeds `cap_mb`**, and nothing changes. At the 512 default a full book at scale 1.0 (~547 MB estimated) is always refused. Operator path: confirm the Neon cap, then dispatch with a `cap_mb` at or below it that covers the estimate (§10 runbook).

### 14.4 Migration rules (because migrations run *before* the new app version starts)

- **Every migration MUST be backward compatible with the currently running app** (expand → deploy → contract):
  - Add columns as nullable or with defaults.
  - Never rename or drop in the same release that stops using a column; drop in a later PR.
- **Migrations are generated, reviewed and committed** in the PR that needs them. CI fails on pending model changes.
- **Seed data is never written by migrations,** only by the seeder. There are two exceptions:
  - the column catalog, which is reference data; the seeder owns it too;
  - the `viewer` and `admin` role rows, seeded once by the `AuthAndAudit` migration ([ADR-0005 addendum](docs/adr/0005-auth-same-origin-cookie-vs-jwt.md#addendum-2026-10-07-115-the-viewer-and-admin-roles-are-seeded-by-a-migration)). They have fixed ids, come from one `InsertData` that runs once, and are never updated or deleted. Any further seeded reference rows need their own ADR.

### 14.5 Code review: `.github/workflows/claude-review.yml`, on every PR push

- Claude reviews the diff against AGENTS.md and this spec, and posts inline **[blocking]** / **[suggestion]** comments.
- It ends with a summary comment whose first line is `<!-- claude-review sha=<head sha> blocking=<n> -->`. That marker is the model's own count. Any workflow running as `github-actions[bot]` can post it.
- Before the action runs, the job removes planted `.review-base` / `.review-pr` / `.review-context` dirs, then runs the ADR-0020 restore ([`docs/agents/review-restore.md`](docs/agents/review-restore.md) §A, between the `# agents-drift:restore-step` markers): it purges every symlink outside `.git`/`.review-base`, stashes the PR's steering files as flat `.review-pr/*.pr.txt` data, purges every memory/config-shaped path (`AGENTS.md`, `CLAUDE.md`, `.claude`, `.cursor`, `.grok`, `.mcp.json`, … at any depth, case-insensitive), restores the base-tracked set, `.claude/`, `docs/agents/`, `scripts/agents/` and `README.md`, and verifies the result (fail closed). Hooks are off (`--settings '{"disableAllHooks": true}'`), with a hook-canary step after the action; `Skill`, `Agent` and `Task` are denied. `review-restore-matrix` (`agents.yml`) tests the real block. Checkout credentials are not persisted; `Read` of `.git/**` and `.review-base/.git/**` is denied, and Claude Code applies it to Grep/Glob (the action still writes its own job token into `.git/config`). The job is **advisory and must not be a required check**. It skips with a notice when the key is missing. `cursor[bot]` (agent pushes) is allowed via `allowed_bots`; forks, Dependabot and other bots skip.
- **Failure artifact (#461):** when the `Claude review` step fails, the job uploads the action's execution log (`claude-execution-output.json`: the SDK messages, i.e. prompt, PR content and tool output) as the artifact `claude-review-output-<pr>-<run attempt>`, kept for **7 days**. The repo is public, so artifacts are public: the file is uploaded only if it contains neither the API key nor the job token (exact match) and the pinned gitleaks image, with the base commit's `.gitleaks.toml`, finds nothing in it. Otherwise the step fails and nothing is uploaded. A passing or skipped review uploads nothing.
- **Paused since 2026-10-16 (#463):** the `claude-review` key is out of credit ("Credit balance is too low") until 2026-11-01. The job's `if:` also requires the repository variable `CLAUDE_REVIEW_ENABLED == 'true'`; unset (or any other value), the job is skipped (grey, not red). To resume, Leo sets the repository variable `CLAUDE_REVIEW_ENABLED=true` (Settings → Secrets and variables → Actions → Variables); no PR is needed. While it is paused, the Orca `pr-reviewer` advisory is the review of record.
- **Leo's decision (2026-10-07):** `ANTHROPIC_API_KEY` lives in a dedicated GitHub environment **`claude-review`** (spend-capped key; no branch restriction; no required reviewers). Never the `production` environment, never a repository secret. Same-repo PRs use this key; forks and Dependabot skip. It is unknown whether the Claude GitHub App is installed; the workflow does not need it (it passes `github_token`).

**The Claude review is advisory.** Its `blocking=<n>` is the model's own count, and any workflow running as `github-actions[bot]` can post the marker, so it never decides a merge.

The review gate (Tech Coordinator plus Code Reviewer; Claude's review is advisory only):
1. Every suite (.NET xUnit: Desk.Api.Tests, Desk.Data.Tests, Desk.Seeder.Tests; web Vitest; the gate-script `node --test` suites in the `gate-tests` job; compose smoke) passes in CI on the PR head, with nothing skipped, disabled or weakened.
2. coverlet and Vitest coverage are collected and published in CI, with the numbers in the PR summary; ≥80% on new or changed code; main never drops. Missing coverage means REQUEST CHANGES.
3. Any workflow, action, Dockerfile, render.yaml, `.github/dependabot.yml`, `perf/coverage-*`, `tests/testconfig.json`, or `.gitleaks.toml` change gets governance review: SHA-pinned actions, least-privilege permissions, secrets only in the `production` environment (sole exception: the capped Claude key in `claude-review`), no unsafe `pull_request_target`, gitleaks stays on, nothing removed or loosened.

Tech Coordinator merges and starts the next phase.

Per-area CI ([ADR-0023](docs/adr/0023-per-area-ci-jobs.md)): a heavy job skipped because the base-sourced `changes` classifier reported its flag as exactly `false` was not affected by the diff, and is not "skipped" under clause 1. Any other skip (a failed or cancelled dependency, a missing classifier output, a disabled step) is. Code Reviewer checks the `changes` job summary. Clause 1 still applies in full to every job that runs.

**Known limit:** every bot acts as `llevintza`, so GitHub can't require an approving review and CODEOWNERS is advisory only. The `[workflows]` title prefix is also advisory only: no protection enforces it. The control is process: only Tech Coordinator (or Leo) merges. Same-repo PRs can edit `claude-review.yml` and use the `claude-review` key; accepted because the review is advisory and the key is dedicated and spend-capped. Forks and Dependabot skip. `cursor[bot]` (agent pushes) is allowed via `allowed_bots`; other bots skip.

### 14.6 Front end on GitHub Pages: `.github/workflows/pages.yml`, after CI passes on `main` (or `workflow_dispatch`)

The same SPA that Render serves from `wwwroot` is also published to `https://llevintza.github.io/credit-desk-analytics/` and calls the Render API cross-origin with bearer tokens (ADR-0024). It is gated on CI like the Render deploy (§14.2): `workflow_run` of CI with `conclusion == success`, for a `push` to `main` in this repository. A `gate` job (no environment, no secrets) then checks that the commit is still the tip of `main`, and `build` checks out exactly that commit. A green run for an older commit is skipped with a summary, because the tip's own run publishes. A dispatch is allowed from `refs/heads/main` only. It republishes after every green `main` push, not only `web/` changes; that is cheap and idempotent. It doesn't wait for the Render deploy: the static shell is independent of the API version, and the API keeps accepting the previous shell's calls.

| Job | Steps |
|---|---|
| **gate** (`contents: read`) | Event, branch, repository and exact-tip checks, as in `deploy.yml`. |
| **build** (`contents: read`, no environment, no secrets) | Checks out the gated commit. Checks the repository variable `APP_URL`: an `https://` origin with no path, or the run fails. Then `npm ci`, and `ng build --base-href /credit-desk-analytics/ --define DESK_API_BASE_URL="<APP_URL>"`. Adds a `<meta http-equiv="Content-Security-Policy">`, because Pages can't send headers: the app's CSP with `APP_URL` in `connect-src`. Copies `index.html` to `404.html`, so deep links open the router. Then `actions/upload-pages-artifact`. |
| **deploy** (`pages: write`, `id-token: write`, environment `github-pages`) | `actions/deploy-pages`. Nothing else runs with these permissions. |

- **Concurrency:** `group: pages`, `cancel-in-progress: false`. A deployment is never cut off, and the newest pending run wins.
- **Set by hand** (agents can't change settings): Settings → Pages → Source = **GitHub Actions**; a **repository** variable `APP_URL` (not a secret). The `production` environment's `APP_URL` can't be read by a job outside that environment, and this workflow stays outside it. On Render, `CORS_ALLOWED_ORIGINS` must include `https://llevintza.github.io` (README §7.1, `render.yaml`).
- **One origin for the whole account** (accepted by Leo, 2026-10-11, ADR-0024): every Pages site under `https://llevintza.github.io` (today also `/energlens`) shares this app's origin. That means each one passes the API's CORS check and can read the tab's `sessionStorage`, refresh token included. Rule: **no Pages site on the account loads untrusted third-party scripts.** For this app it is enforced in CI (#355): `pages.yml` and the PR web job run `.github/scripts/pages-script-check.mjs`, which fails on any script that isn't one of the site's own files, an inline script outside its (empty) allowlist, a CSP `script-src` other than `'self'`, or a missing meta CSP in `index.html` or `404.html` (the deep-link entry point, #278). The PR web job runs the base commit's copy of the script, like the classifier, so a PR can't relax its own check (#278). The account's other Pages repos stay a manual check.
- **Limits on Pages:** no response headers, so no HSTS from us, no `frame-ancestors` (a meta CSP ignores it) and no `Permissions-Policy`. A deep link's document is served with HTTP 404 (the `404.html` fallback), and the app then routes normally.

### 14.7 Scheduled: `.github/workflows/cloudflare-ips.yml`, weekly (Monday 06:41 UTC) or `workflow_dispatch`

- Compares `ClientAddress.Cloudflare` (`src/Desk.Api/Limits/ClientAddress.cs`) with the ranges Cloudflare publishes (#161, ADR-0005). A range Cloudflare adds that the app doesn't know keys every client behind it on the edge, the shared login bucket of #116. The run fails on drift and prints the added and removed ranges; the fix is an app PR that updates the list.
- Read-only: `contents: read`, no secrets, no environment, no writes, no issue creation. `concurrency: cloudflare-ips` with `cancel-in-progress: false`: a dispatch during the scheduled run waits for it, and a running check is never cut off. The comparison is tested with a fixture in `gate-tests` (`.github/scripts/cloudflare-ips.test.mjs`); agents never run the live fetch.
- **Who watches it:** a failed scheduled run notifies only through GitHub's default Actions notification to the account that last edited the workflow (every bot acts as `llevintza`), so Leo watches the Actions emails for it.

### 14.8 Agent harness: live settings, hooks and checks ([ADR-0020](docs/adr/0020-harness-neutral-agent-setup.md), #171)

- **Settings (live):** `.claude/settings.json` and the generated Cursor adapters are live on main (#516); see [`docs/agents/adapters.md`](docs/agents/adapters.md) for the deny floor. `.claude/settings.json` holds the deny, ask and allow lists for agent sessions: push, merge and admin denies, curl/wget, `.env` and `secrets/` reads, and asks on the steering paths. `scripts/agents/generate.mjs` renders the Cursor copies from it (`.cursor/cli.json`, `.cursorignore`, `.cursor/hooks.json`) plus the guard's secret patterns, all recorded in `scripts/agents/generated.lock.json`. Never edit the generated files by hand. Run `node scripts/agents/generate.mjs`, and `--check` in CI.
- **Hooks (live):** `scripts/agents/hooks/guard.mjs` runs before every Bash, Read, Edit, Write and MCP call, and exit 2 blocks. It fails closed if it can't start, crashes or times out (`onFailure: "block"`; `failClosed` in Cursor), and the commands are anchored on `${CLAUDE_PROJECT_DIR:-.}` so they work from any directory. `format.mjs` runs after edits and `quick-test.mjs` at Stop. Both are advisory and never block. Under CI every hook only writes a canary, and `claude-review` runs with hooks off (§14.5). The guard is best-effort defense in depth; the `main` ruleset is the control. The hooks fire only on agent tool calls; to switch them off locally, see [`docs/agents/workflow.md`](docs/agents/workflow.md#switching-the-hooks-off-leo-locally).
- **Roles:** `.claude/agents/*.md` (implementer, reviewer, architect, test-writer, ef-migration, perf), with the skills in `.claude/skills/`.
- **Checks:** `agents.yml` runs `agents-tests`, `agents-generate` and `review-restore-matrix`. `agents-governance.yml` runs `agents-drift (base)`, `governance-paths (base)` and `ci-wiring (base)` with main's scripts on the PR's data. Any change to these paths is a `[workflows]` PR. Detail: [`docs/agents/`](docs/agents/README.md).

---

## 15. Delivery plan: one PR per phase

**The commit and PR history is part of the deliverable.** It shows the reasoning and the measured evaluation behind each technology choice, especially the front end, EF/DbContext, Dapper, DTO shaping, SQL and large-grid loading.

| PR | Branch | Scope | ADRs (in `docs/adr/`) | Definition of done |
|---|---|---|---|---|
| 1 | `docs/spec` | This README, AGENTS.md, ADR + PR templates | n/a | Reviewed and merged |
| 2 | `phase-0/scaffold` | Solution + projects, Angular workspace, compose, `.env.example`, **Dockerfile, render.yaml, CI + deploy + db-ops workflows**, initial migration (`app.seed_metadata`), seeder `--if-changed` skeleton | **0001** stack; **0002** hosting (single Render service + Neon vs static site + API vs GitHub Pages); **0016** CD: Actions-driven migrate → seed → deploy hook → smoke | `docker compose up` serves a placeholder page and `/health`; CI green; **after the §13.3 setup, merging deploys a live placeholder whose `/health` reports the merged SHA** |
| 3 | `phase-1/data` | Schemas, EF migrations, column catalog, deterministic seeder, size check | **0003** wide snapshot + narrow history; **0004** COPY vs EF `AddRange` (**measured**) | Seed < 90 s; DB < 350 MB; edge cases present (tests) |
| 4 | `phase-2/auth-and-limits` | Identity, login, UserAdmin CLI, rate limiting, maintenance mode, audit, security headers | **0005** same-origin cookie vs JWT | All auth tests in §11 pass |
| 5 | `phase-3/positions-api` | Grid query builder, P1 endpoints, cache/ETag, export | **0006** Dapper vs EF for the dynamic grid (**measured**: ms, allocations); **0007** row JSON vs columnar vs MessagePack (**measured**: bytes, parse ms); **0008** offset vs keyset paging | P1 API tests pass; payload budget met |
| 6 | `phase-4/shell-and-positions-ui` | App shell, theme, login, P1 grid, presets, status bar, keyboard | **0009** Infinite Row Model + displayed-columns requests vs client-side model (**measured**: first paint, memory); **0010** signals + OnPush + zoneless | P1 e2e + screenshots; first-paint budget |
| 7 | `phase-5/fund-performance` | P2 API + UI | **0011** long format + edge pivot vs SQL pivot | P2 tests + screenshots |
| 8 | `phase-6/insights-board` | P3 per-source endpoints, parallel per-task contexts, progressive UI | **0012** per-source endpoints + per-task DbContext vs 20 calls vs one call (**measured**) | Progressive-render and isolation e2e |
| 9 | `phase-7/deal-explorer` | P4 | **0013** LATERAL vs ROW_NUMBER (`EXPLAIN ANALYZE`) | Zero-bond and grain tests |
| 10 | `phase-8/performance-lab` | P5 | **0028** lab switches on the real endpoints + Resource Timing measurement (**measured**: bytes, TTFB, decode, render per format/block/columns/cache/encoding, P3 5 vs 20 calls) | Real measurements shown, copyable |
| 11 | `phase-9/hardening` | Production hardening: security headers review, rate-limit tuning, cache sizing, cold-start UX, budgets measured on the live site | **0014** free-tier guardrails | Budgets checked on the live site; reviewer accounts issued |
| 12 | `phase-10/intraday-overlay` (stretch) | P6 | **0015** SSE vs polling vs WebSockets | Stale-event test |

**Every PR:**
- small, single-purpose commits (Conventional Commits)
- tests
- an ADR where a choice was made
- before/after numbers for measured paths
- Playwright screenshots for UI changes
- an updated [§17 Status](#17-status) row

The implementing agent **stops after opening each PR** and waits for review.

The review gate (Tech Coordinator plus Code Reviewer; Claude's review is advisory only):
1. Every suite (.NET xUnit: Desk.Api.Tests, Desk.Data.Tests, Desk.Seeder.Tests; web Vitest; the gate-script `node --test` suites in the `gate-tests` job; compose smoke) passes in CI on the PR head, with nothing skipped, disabled or weakened.
2. coverlet and Vitest coverage are collected and published in CI, with the numbers in the PR summary; ≥80% on new or changed code; main never drops. Missing coverage means REQUEST CHANGES.
3. Any workflow, action, Dockerfile, render.yaml, `.github/dependabot.yml`, `perf/coverage-*`, `tests/testconfig.json`, or `.gitleaks.toml` change gets governance review: SHA-pinned actions, least-privilege permissions, secrets only in the `production` environment (sole exception: the capped Claude key in `claude-review`), no unsafe `pull_request_target`, gitleaks stays on, nothing removed or loosened.

Tech Coordinator merges and starts the next phase. Don't start the next phase yourself.

Per-area CI ([ADR-0023](docs/adr/0023-per-area-ci-jobs.md)): a heavy job skipped because the base-sourced `changes` classifier reported its flag as exactly `false` was not affected by the diff, and is not "skipped" under clause 1. Any other skip (a failed or cancelled dependency, a missing classifier output, a disabled step) is. Code Reviewer checks the `changes` job summary. Clause 1 still applies in full to every job that runs.

---

## 16. Out of scope / later

- SSO (Microsoft Entra ID) instead of local accounts.
- AG Grid **Enterprise** (Server-Side Row Model, pivot mode, Excel export, range selection), behind a license-key flag. The Community implementation stays the default.
- SQL Server provider parity. Dapper SQL is kept close to ANSI, and dialect differences are noted in ADRs (`LATERAL` ↔ `OUTER APPLY`, `LIMIT` ↔ `TOP`/`FETCH`).
- Real streaming market data (Kafka). P6 simulates the pattern with SSE.
- Write-back workflows (trade entry, mark challenges).

---

## 17. Status

| Phase | PR | State |
|---|---|---|
| Spec | #1 | Merged |
| 0 Scaffold | #2 | Merged; follow-up #242/#243: only Deploy `release` and db-ops `run` hold the production group, db-ops refuses during a Deploy, wiring-test gaps closed (`[workflows]`, merged as #430, `153130f`); follow-up #4: deploy-path safety (pipefail, main-only release, step-scoped DATABASE_URL); follow-up #91: restore linux-x64 + design-time DATABASE_URL before EF bundle/seeder publish; follow-up #5: coverage gates + CI hardening; follow-up #104: coverage gate reads from base on push; follow-up #99: gitleaks v8.30.1 image + CI pins; follow-up #169: CI runs only the jobs a change touches (merged as #173, `e5e26dd`); follow-up #207: every main push gets its own CI run, only the tip deploys (merged as #234, `66d4c22`); follow-up #321: every workflow job pinned to `ubuntu-24.04` before `ubuntu-latest` moves to Ubuntu 26 (merged as #400, `46f69be`); follow-up #270/#398: budgets runs k6 2.3.0 by digest, both pins in lockstep (`[workflows]`, merged as #424, `cdffff2`); follow-up #318: coverage no-drop at measured precision with a 0.1pp drop-only tolerance (`[workflows]`, merged as #356, `9fff991`); follow-up #332: CI images pulled from ghcr.io and mirror.gcr.io at the same digests, without the Docker Hub anonymous limit (`[workflows]`, merged as #360, `abe9e86`); follow-up #213: the classifier and the coverage gate diff from one base pinned by the `changes` job (`[workflows]`, merged as #447, `33a4fbe`); follow-up #278: post-merge nits of #441/#444/#447/#449/#450/#452/#455: a `::warning::` when the coverage gate falls back to the event base, the CSP required in `404.html`, the PR-time Pages script check run from the base (`[workflows]`, merged as #467, `be7e438`); follow-up #278 follow-ups 2: the security-headers check in CI, an admin e2e account and the Usage spec, trusted-hops and §14.2 notes (`[workflows]`, merged as #482, `0e6970a`; supersedes #478, closed); follow-up #451: ADR-0026, the protected-ref check for the CI wiring tests (merged as #469, `31ae71d`); follow-up #302 AC1: Deploy logs the Render deploy id and reads its status when the `/health` smoke fails (`[workflows]`, merged as #489, `4c866bd`; supersedes #487), and the hook helper is warn-guarded with `RENDER_API_KEY` scoped to the status step (`[workflows]`, merged as #492, `5b1611b`); follow-up #87: the k6 p95 step in `budgets` is blocking, so a breach fails a required check on `main` (ruleset 25285930) (`[workflows]`, merged as #496, `cc16727`; closes #43), and the single over-budget run procedure: one re-run by Leo or the Tech Coordinator, then a P1 issue and a fix forward (`[workflows]`, merged as #499, `34b8082`); follow-up #110 item 4: the coverage gate drops `--default-dir` and the default-branch tip lookup (`[workflows]`, merged as #497, `f4fb21a`) |
| API docs (Swagger UI) | #93 | Merged; follow-up #95: relative OpenAPI servers, fail-safe `SWAGGER_ENABLED`, `/swagger` 404 when off |
| GitHub Pages deploy (`[workflows]`) | #350 | Merged (`599d5d1`): `pages.yml` builds the SPA for `/credit-desk-analytics/` against `vars.APP_URL` and deploys to Pages (ADR-0024) |
| Seed to the latest NYSE session (ADR-0033) | #618 | In review: `NyseCalendar` for every seeded date, default `--as-of` the last session, `SeedVersion` 1.1.0 reseeds production at the latest session (282 MB at scale 1.0); needs `SEED_CAP_MB=700` before merge. The daily roll stays #548 |
| Daily position history (#629, ADR-0033 Amendment 1) | this PR | In review: narrow `core.position_history` for every NYSE session of a trailing 22-session window (`--history-sessions`), as-of and prior day equal to the snapshot; `SeedVersion` 1.2.0 reseeds production (343 MB at scale 1.0; next reseed peak 677 MB ≤ 700); `GET /api/positions/{id}/history` (entitlement-scoped) and a history panel under the positions grid (double-click or Enter) |
| Every NYSE session as an as-of date (#661, ADR-0033 Amendment 2) | this PR | In review: `/api/meta/as-of`, the as-of selector and MCP `get_as_of_dates` list all 22 sessions of the daily window; grid, aggregates, insights, deals and the position history answer for each from the #630 narrow rows (no new storage, 343 MB; reseed peak 678 MB ≤ 700); `app.column_catalog.history` (expand-only) flags 161 latest-only columns, shown as n/a on an older session; `SeedVersion` 1.3.0 |
| Daily history follow-ups (#640, #667) | this PR | In review: Enter opens a position's history only from a grid cell, not a filter popup; the seeder prints a `::warning::` when the reseed peak is within 5% of `--cap-mb` (production: 677 of 700 MB); `SessionHistory.Rewrite` keeps an `AS` alias, one snapshot reference per query; every position has every window session (test + ADR-0033 Amendment 2); Static columns say "current value" on an older session; no `SeedVersion` change |
| Demo access: request queue (ADR-0029) | #562 | Merged (#537, `7e6d114`): ADR-0029 and the account-rule amendment (`[workflows]`): anonymous request queue approved by Leo in an admin view, password shown once, 14-day `viewer`, cap 25, 30-day retention; implementation #538 to #542, form off in production until #542 merges. #538 (S1): `app.access_request` (expand-only, partial unique pending-email index) and the anonymous `POST /api/access-requests` (one identical 202 behind the login floor, honeypot, 3 s fill time, 3/hour per address, pending cap 503, `ACCESS_REQUESTS_ENABLED` off by default) and its `GET` probe: in review (#583). #540 (S3): admin list, approve (a 14-day demo `viewer` with `DEMO_PORTFOLIOS` grants and the `is_demo` marker, through the provisioning shared with `Desk.UserAdmin add`; password shown once, `no-store`), reject and delete, with 409 at the cap or for an existing email: in review |
| Demo access: retention purge (#542, ADR-0029 §4) | this PR | In review: pending and rejected requests go `ACCESS_REQUEST_RETENTION_DAYS` (30) after they were made or decided, approved ones 30 days after the account expires, and `is_demo` accounts 30 days after expiry with their sessions, grants and presets in one transaction (CLI accounts never); ADR-0022 purge-on-write after an insert or an admin decision plus the idle check, at most once a day, never at start-up. Also `GET /api/admin/access-requests/summary` (`{active, max}`) for the #541 header counter |
| Demo access: request form (#539, ADR-0029) | this PR | In review: a "Request a demo account" link on the login page, shown only when `GET /api/access-requests` answers 204; email, optional name and purpose (500-character counter), the ADR-0029 §4 privacy notice and a hidden honeypot; one submit, one neutral confirmation; 429/503 retry copy from `Retry-After`, the maintenance banner on a maintenance 503. The e2e stack sets `ACCESS_REQUESTS_ENABLED=true` |
| Demo access: admin page (#541, ADR-0029) | this PR | In review: admin-only `/admin/access-requests` next to Usage (Alt+7): status filter, Approve / Reject / Delete each confirmed in an in-page dialog, 409/403 reasons from the API, a one-time password panel with Copy that is cleared on close (never stored or logged), and a hint to remove the account with `Desk.UserAdmin` when an approved request is deleted. The demo-account counter reads `GET /api/admin/access-requests/summary` from #542 and stays hidden until it exists |
| Demo access follow-ups (#639, ADR-0029, ADR-0022) | this PR | In review: one idle purge timer for the audit and access-request purges (clock-only checks, both slots claimed in one wake, at most one database wake a day on an idle instance; `AuditPurgeTimer` removed); the anonymous submit nudges that timer instead of purging inline; ADR-0029 notes the session sweep covers every expired session; the login page re-probes demo availability once `/health` is ready after a cold start |
| Neutral retention purge timer (#654, ADR-0022, ADR-0029) | this PR | In review: `AccessRequestPurgeTimer` becomes `Desk.Api.Retention.RetentionPurgeTimer` over a list of `IRetentionSlot`s (audit, access requests; one `AddRetentionSlot<T>()` line each, so #648 adds its slot as a registration); unchanged clock-only checks and at most one database wake a day; `RetentionClaim` adds an in-flight guard, so a forced claim never starts a second purge beside a running one (R652-1); nudge moved to the neutral `RetentionNudge` |
| Claude PR review | #3 | Merged; follow-up #7: advisory-only review + claude-review.yml hardening; follow-up #461: a failed review uploads the Claude execution output (`[workflows]`, merged as #462, `cb56e6e`); follow-up #463: the review job is suspended until the key credit restores, opt-in `CLAUDE_REVIEW_ENABLED` (`[workflows]`, merged as #464, `3d55669`) |
| Agent harness build (`[workflows]`) | #171 | Stage A merged: A1 #498, A5a #500, A2 #501, A3 #502, A4 #504, A5b #506, nits #507. Stage B merged: B7 #508, B1a #509/#513, B2 #510/#514, B3 #515, B1b #516, B4 #517, B5 #520, B5b #523, B6a #524, arming preconditions #526/#527, **B6b #528 (`12e0cae`): guard, format and quick-test hooks live**, B6c #529 (exact hook entries, fail-closed guard, off-switch). B8 #530 (`031361e`): six `.claude/agents` roles, [ADR-0020](docs/adr/0020-harness-neutral-agent-setup.md) rev 14 accepted, the last planned marker removed, §14.8. Follow-up #579: under Cursor's `failClosed` the guard replies `{"permission":"allow"}` on a Cursor-native allow, so cloud-agent shell calls are no longer blocked (in review). Still open: the U-items and DEP-R2 ([`docs/agents/README.md`](docs/agents/README.md)) |
| CI image pin agreement (`[workflows]`) | #425 | Merged (#255, `b86df9a`): `gate-tests` fails when a workflow image isn't digest-pinned, has no tracked Dockerfile (or compose image), or disagrees with it in tag or digest |
| Budgets k6 measured on one runner (`[workflows]`, ADR-0039) | this PR | In review (#706): `budgets` builds main (`HEAD^1`) beside the head and runs k6 ABBA on one runner and one database; main's `budgets-gate.mjs` blocks on head ≤ main × 1.15 + 10 ms per MISS scenario, HIT < 15 ms, every check, and the 150 ms budgets on a fast-class runner (main HIT p95 < 2.0 ms), a warning on a slow one; job name unchanged, no budget value changed; Helms sign-off needed |
| 1 Data | #6 | Merged; follow-up #224: deploy and db-ops reseed pass the seeder's `--cap-mb` (`SEED_CAP_MB` / `cap_mb`, default 512, validated) (`[workflows]`, merged as #403, `8fb537a`); follow-up: the README §12 `.env` and §13.2 `render.yaml` excerpts drop `SEED_DEMO` (merged as #458, `00ac2cf`) |
| 2 Auth and limits | #105 | Merged; follow-up #198/#348/#265/#197: `perf-deps` CI job, wire-bytes check in budgets, temp-repo cleanup retry, Dependabot `/e2e` and `.config/dotnet-tools.json` (`[workflows]`, merged as #428, `a69c862`); follow-up #106: Render forwarded headers; follow-up #119: shell label, deterministic coverage; follow-up #160: client IP behind Cloudflare (#116); follow-up #161: weekly `cloudflare-ips.yml` check that the app's Cloudflare ranges match Cloudflare's (README §14.7; `[workflows]`, merged as #444, `de96ca0`); follow-up #175: client-address diagnostics (#165 step a, merged as `57c7cc9`); follow-up #367: per-client login key behind Render's private hops (#165 step b, merged as `a856d45`); follow-up #114: audit retention (90-day default, `AUDIT_RETENTION_DAYS`, ADR-0022), merged as #172 (`825315c`); follow-up #193: idle-period audit purge on a timer (`AUDIT_PURGE_CHECK_MINUTES`, ADR-0022), merged as #292 (`7b8557c`); follow-up #118: one password hash per failed login, `__Host-` antiforgery cookie behind the proxy, demo-account fixes (merged as #218, `7c43da4`); follow-up #230: 401 response-time floor (merged as #279, `09a5b01`); follow-up #306: the floor measured on the compose stack (merged as #340, `c01c678`); follow-up #361: rate-limit partitions and the export gate keyed on the account id (#185, merged as `69450fb`); follow-up #396: a session without an account id is refused with 401, never keyed on the client address (merged as `dc2762a`); follow-up #362: sign-in refused for an account with no role (#275, merged as `cde36d4`); follow-up #366: single-use refresh tokens, a replayed one ends the session (#353, merged as `5458c4d`); follow-up #113: the database probe at `/health/db`, anonymous, up or down only (merged as #365, `0573e10`); follow-up #184: a request queued for a database permit spends one token (merged as #358, `d0a5874`); follow-up #164: IPv6 clients keyed on their /64, IPv4-mapped on the IPv4 address (merged as #359, `ff08ded`); follow-up #143: guard that production config never carries the e2e rate-limit override (`[workflows]`, merged as #406, `77449cf`; `EXPORT_MAX_ROWS` clamp case merged as #420, `70a1c9d`); follow-up #313: UserAdmin lists lockout as the API decides it, on the injected clock (merged as #414, `dc1ad08`); follow-up #211: start-up warning when the DB permits don't fit the pool (merged as #412, `1d35b0a`); follow-up #245: LimitsTests waits for the limiter queue, not a fixed 100 ms (merged as #415, `133ef79`); follow-up #399 item 2: a session without an account id is not live (merged as #416, `9e47406`); follow-up #354: logouts and the refresh rotation persisted in Postgres (merged as #423, `0fa0da2`); follow-up #338 review nits: `AccessFailedAsync` calls the base and keeps Identity's update metric, ADR-0005 fund row, guard comment (merged as #456, `9fc562b`); follow-up #418: start-up refuses an over-wide (wider than IPv4 /8 or IPv6 /32) or malformed `CLIENT_ADDRESS_TRUSTED_HOPS` entry (merged as #466, `5efad09`) |
| Portfolio entitlements (per-user grants) | #417 | Merged (#122, `7fcb3f5`): `app.portfolio_grant`, `desk:portfolio` claims re-read at every refresh, `GrantedPortfolios` behind `ENTITLEMENTS_MODE=all\|grants` (default `all`), demo-account portfolios, UserAdmin `grant`/`revoke`, scoped/exempt guard on every `/api` path (#122, ADR-0021) |
| GitHub Pages front end + bearer auth | #349 | Merged (`f8db7c2`): Identity bearer tokens, refresh, CORS, build-time API origin (ADR-0024); the Pages deploy workflow is #350 |
| 3 Positions API | #121 | Merged; follow-up #125: CI budgets job; follow-up #136: `payload-size.mjs` fails closed on a short, empty or mis-shaped block (`[workflows]`, merged as #410, `7effd90`); follow-up #152: ADR-0009, block queries and meta GETs are server-cache-only (merged as #404, `c4721b5`); follow-up #277: export truncation signal and `Server-Timing` (merged as #408, `c6408fc`; dispose-and-rethrow coverage merged as #431, `4587021`); follow-up #181: `perf/LastBlockCheck` comparison extracted to `LastBlockComparison` and unit-tested in Desk.Data.Tests (merged as #455, `fe3dd1e`); follow-up #326: `random_page_cost` 1.1 for the Neon app role, a runbook step (README §13.1, ADR-0008 addendum, `perf/explain-random-page-cost.sql`; merged as #453, `e13df39`; the script's local run is `BEGIN READ ONLY` and its before/after adds two insights grids: merged as #468, `10e7042`; the script notes the two insight queries it mirrors: merged as #494, `681f519`; Neon apply and live EXPLAIN are Leo's); follow-up #459: face-weighted Total-row prices (`Aggregation.WeightedByCurrentFace` over a stored `face_weight_f8`, ADR-0006 addendum), expand step merged as #473, `ec48776`; step 2, the data migration `CatalogFaceWeightedPrices` that flips production's `app.column_catalog` prices to face-weighted (no DDL, no reseed): merged as #479, `67ffe4b` |
| 4 Shell + Positions UI | #140 | Merged; follow-up #141: CI e2e job; follow-up #137/#139/#155/#256/#257: budgets and e2e job hardening (`[workflows]`, merged as #413, `d0ef57c`); follow-up #252: the bundle budget measures Brotli as the API streams it (merged as #347, `5a2c3c8`); follow-up #337: the bundle budget keeps `<!--` inside `<title>`/`<textarea>` as text (merged as #401, `b1aee25`); follow-up #191: the summary row labels its averages as gross \|MV\|-weighted (merged as #457, `001221e`); follow-up #155: the login password kept out of the Playwright report, with a guard (merged as #452, `1dddff4`) that fails closed on an empty or short `DESK_PASSWORD` (merged as #465, `1d6f030`); follow-up #480: the e2e session helper sends the app's refresh itself and saves the renewed token before the page gets it, so a reload no longer loses it (main failed 17 of 20 local runs; 30 of 30 pass), merged as #490, `81e2ddb` |
| 5 Fund Performance | #144 | Merged; follow-up #271: k6 `handleSummary()` replaces `--summary-export` in `perf/positions.js` and the budgets jq (`[workflows]`, merged as #427, `91a8d7e`) |
| 6 Insights Board | #339 | Merged; follow-up #227: the coverage summary shows covered/total counts and slack (`[workflows]`, merged as #429, `1033bc1`); follow-up #357: insights source reads get their own per-user limiter partition (5 in flight, queue 15) so the P3 e2e is green under #174's cap (merged as #382, `929dcea`; supersedes #364) |
| 7 Deal Explorer | #363 | Merged (`09b8344`): `GET /api/deals` (LATERAL representative bond, zero-bond deals kept, per-deal totals, scoped holdings) and `GET /api/deals/{id}`; master/detail page (ADR-0013) |
| 8 Performance Lab | #474 | Merged (`a3bac1c`): `/lab` runs P1 (row JSON / columnar JSON / MessagePack, 100/200/500 rows, displayed/all columns) and P3 (5 per-source vs 20 naive calls) with cache off (admin) and forced br/gzip/none (dev knobs); per run wire/decoded bytes, TTFB, download, decode, render, Server-Timing and cache from real requests; last 20 runs, copy as markdown (#64, #65, ADR-0028). MessagePack responses are now compressed (were sent raw). |
| 9 Hardening | #471, #472, #477 | Merged (follow-ups #470, #476, #481, #483): #66, security headers and CSP review (one-year HSTS, Pages frame guard and meta referrer, `perf/security-headers.mjs`; ADR-0024 amendment), merged as #472, `6336aa0`; the header check refuses any non-local host, `--live` is Leo's opt-in (merged as #483, `6a18895`); #643, that exemption is loopback-only: bare compose names (`app`, `postgres`) need `--live` too, the #642 rule (PR pending); the framed-page notice gets `role="alert"` and token styling (#472 nit N3, merged as #495, `b25214a`); #241, the All-preset whole-book MISS p95 (stored weight column, parallel summary; ADR-0006 addendum): local 61–83 ms, hosted CI 155.5 ms (was ≈ 249), merged as #460, `ef2efff`; a first view's page and totals on two connections with a spare database permit (ADR-0006 addendum): hosted CI All MISS p95 134.9 / 101.7 / 101.1 ms in three runs (< 150), merged as #470, `8e19774`; #241 closed by Tech Coordinator on 2026-10-16; the peak-of-2 tests hold both connections open together, so they are deterministic (merged as #476, `89bdfbd`); #70, the admin Usage page (`GET /api/admin/usage`: requests per user per day, cache hit ratio, slowest 20 per day; LATERAL top-N, 98–182 ms for 30 days of a busy audit log; ADR-0027), merged as #471, `5cdef26`; #67, free-tier guardrails (ADR-0014): per-user burst 60 (a fast four-page click-through needs 38–42 tokens), response cache 64 MB capped at 96 (full cache under k6: 338 MiB of the 512 MiB instance), preset lists cached per user, so a demo session's second views read no database (measured on a local 512 MiB stack, pinned by `FreeTierGuardrailTests`), merged as #477, `078adaf`; follow-ups #67/#70: bounded preset versions, no `X-Cache` on a 404, burst and Usage pins (merged as #481, `4227d09`); #115, the ADR-0005 addendum for the viewer/admin role seed, merged as #485, `16c01e9`; #488, README §14.4 names that role seed as a second migration-seed exception (`[workflows]`, merged as #491, `6de16ed`). Left from the definition of done, Leo's: the live-site header and budget checks, and reviewer accounts (#89) |
| MCP server (epic #536) | #553, #554, #555, #556, #558 | [ADR-0031](docs/adr/0031-mcp-server.md) merged (#553: local stdio, read-only, entitlement-scoped; `desk-mcp login`, 100/500 rows and 64 KB, user-level config first) and README §8.1. #554 merged (#586): `src/Desk.Mcp` on ModelContextProtocol (2.4.0 since #622), `desk-mcp login`/`logout`/`serve` (0600 token file, refresh on demand and once on a 401, reuse signs out per #353), the three meta tools, a 30/min bucket with 1 in flight and 429 waits capped at 60 s; `tests/Desk.Mcp.Tests` joins CI with its `[workflows]` wiring PR. #555 merged (#626): `query_positions` and `get_positions_summary` over `POST /api/positions/query` (catalog pre-check with no request on an unknown name, columns + rows with totals after, row and 64 KB flags; stub-entitlement, injection and summary-equality tests). #556 merged (#633, `85d5330`): `get_fund_performance`, `list_insight_sources`, `get_insight`, `list_deals` and `get_deal` as thin clients of the fund, insights and deal endpoints, grain stated per tool, a per-table row cap under one 64 KB cap, stub tests (fund all-or-nothing, scoped holdings, empty set) and one request in flight; plus R626-1 (at most 5 sort keys) and R626-2 (sort-direction error cut and redacted). #558 merged (#636, `fb90785`): `desk-mcp serve --db --as <email>` runs the API's read handlers in-process (TestHost, no socket, no hosted service; GETs and the positions query only) over a local database, with `FixedEntitlements` from the account's grants read once at start; a string-only host check refuses every non-local host for every source (exit 2); read-side DI moved to `AddDeskReadServices` in `Program.cs`, so the allowlist doesn't grow; equality tests against API mode (ADR-0031 amendment). #637 in review (follow-ups from #622, #633, #636): `--db` refuses the bare compose name `postgres` and `--api https://app` needs `--live` (bare names resolve through DNS; loopback only), a pack test proves no web root ships in the tool, §8.1 names the ASP.NET Core runtime, an unknown insight grid says to update `desk-mcp`, and ADR-0031 is re-pinned (SDK 2.4.0, the §4 table pinned by a test, the local-mode rate-limit exemption). Next: #557 |
| 10 Intraday overlay (stretch) | #475 | Merged (`341a7d0`; #71, #72): SSE mark stream `/api/marks/stream` read with `fetch` and the bearer token, scoped and rate-limited in its own partition, at most 5 minutes per stream; stale marks dropped by `seq`; Live marks toggle on P1 with flashing cells and server overlay totals (ADR-0015, measured) |
| Market data pipeline (E2, #535) | #544 | In review (`[workflows]`, Helms signs off): ADR-0030 (public reference data allowed, client/employer/person names still banned, licensing per source, daily roll on an Actions schedule, retention by batched DELETE + VACUUM, 31 MB steady snapshot bloat measured by `perf/snapshot-retention.sh`); the AGENTS.md amendment. Waits on a production `size-report` (Tech Coordinator). Stories #545–#552 follow |
| Market series schema (#545, E2-S1, ADR-0030) | this PR | In review: expand-only `market.public_series`, `market.series_catalog` (licence, terms, attribution, publication lag) and `app.ingest_run`; the seeder's explicit TRUNCATE list is pinned, every table is classified (seeded, ingested, untouched), a `--force` reseed keeps the ingested rows; a defaulted `--as-of` bootstraps at the latest ingested session (D12). No `SeedVersion` bump: SEED=42 scale 0.1 is byte-identical to main. New tables 64 KiB empty; `SEED_PEAK_EST_MB` unchanged (production next reseed ~677 MB ≤ 700) |
| Image pins, one copy each (`[workflows]`, #597/#590 follow-up) | this PR | In review: [ADR-0032](docs/adr/0032-single-source-image-pins.md). Each image digest lives only in a Dependabot-bumped `FROM` line (postgres moves to `deploy/ci-images/postgres`); workflows, compose, Testcontainers and perf scripts read it; one grouped `docker` PR a week; the pin check fails on any second copy (39 copies in 19 files → 8 in 6). Supersedes #597 and #590 |
| e2e Playwright install retry (`[workflows]`, #580) | this PR | In review: the `e2e` job's `Install Playwright` step gets `timeout-minutes: 8`, and the browser + apt deps install runs at most twice, 180 s per attempt with a 15 s pause, so a runner apt-mirror stall or exit 100 retries once instead of eating the job's 30 minutes |
| Marks lifetime stream flake (#625) | this PR | In review: the SSE lifetime and ticks tests wait until the server has armed its timer on the fake clock before advancing it (`ArmedClock`); 3/200 → 0/200 failures under CPU stress; a test-only race, no server change |
| CI/test reliability follow-ups (`[workflows]`, #641) | this PR | In review (Helms signs off): the `e2e` job's Playwright install retry runs `sudo dpkg --configure -a \|\| true` before attempt 2, so a timeout mid-unpack can't fail it at once (R623-2); `ArmedClock.TimerDueAsync` releases only for one pending one-shot timer at that instant, each claimed by one wait, never a fired, disposed, moved or periodic one (R635-1), with `ArmedClockTests` that fail on the old match |
| Order-independent demo-cap summary test (#659) | this PR | In review: `AccessRequestAdminTests.Summary_counts_active_demo_accounts_against_the_cap_live` sets the cap to the active demo count + 1, read just before its host is built, instead of a fixed 7, so it passes however many demo accounts earlier tests in `api-postgres` left behind; every assertion kept, plus `max` = cap, `active` = cap - 1 before and = cap after the approval. Tests only |
| governance-paths label route (`[workflows]`, #574) | this PR | In review (Helms signs off): a governance-path PR without a `[workflows]` title (Dependabot) passes `governance-paths (base)` when Leo applies the `workflows-approved` label, checked through the API (latest `labeled` event by the repository owner; fail closed). No auto-pass, trigger list unchanged; Leo re-runs the job after labelling. Unblocks #563 and #564 |
| workflows-approved label guard (`[workflows]`, #638) | this PR | In review (Helms signs off): the agents guard blocks every agent route that adds or removes Leo's `workflows-approved` label (`gh pr\|issue edit\|create` label flags, `gh api` label writes incl. set-replacing PUT/DELETE/PATCH, GraphQL label mutations, MCP label tools); other label edits unchanged. Docs: the label route covers any PR, the Cursor allow reply, an AGENTS.md pointer to ADR-0031's local-DB rate-limit exemption (A-642-2). `issues: read` left open until the live run shows "unverified" |
| Analytics and access monitoring ADR (#646, epic #645) | this PR | In review: [ADR-0034](docs/adr/0034-analytics-and-access-monitoring.md). Pseudonymous 64-bit HMAC key; Umami by an own sender and GA4 by the server-side Measurement Protocol after consent, so no third-party script on the Pages origin and ADR-0024's rule stands (only `connect-src` + `https://gateway.umami.is`); Umami shares the blog's website (tag `cda`) and GA4 has its own property (Leo, 2026-11-12); server-side sign-in telemetry in `app.sign_in_event` (221 KB per 1,000 events, measured; 20,000-row cap, 5.5 MB with alerts, fits the post-#630 margin), DB-IP Lite country, heuristics on write. Built by #647–#650 and a `[workflows]` story |
| Web analytics and GA consent (#647, epic #645) | this PR | In review: ADR-0034 §2 client side. Own Umami sender (no script; tag `cda`, `cda-` events, only from the Render host or Pages under `/credit-desk-analytics/`, route patterns only, page view per pattern change); GA4 consent banner (Allow/Decline, `desk.analytics-consent`) gating batched events to `POST /api/analytics/ga` (≤ 25 per call, 30 s or page hide; the endpoint is #648's); DNT/GPC turn both off; pseudonymous `analyticsKey` only; `/privacy` page; `AppCsp` `connect-src` + `https://gateway.umami.is` (the Pages CSP is #657). With no ids configured nothing is sent. Initial bundle 122.5 → 125.9 KB br |
| Sign-in telemetry and analytics relay (#648, epic #645, ADR-0034) | this PR | In review: pseudonymous 64-bit HMAC keys (`ANALYTICS_KEY_SECRET`, off when unset, start-up fails when too short); `analyticsKey` on `GET /api/me`; `/health` `analytics` (`umamiWebsiteId`, `gaEnabled`); `app.sign_in_event` (expand-only) for every login outcome, through the audit writer, keys only (an unknown identifier as the key of its normalised form), UA family, DB-IP country when `GEOIP_COUNTRY_DB_PATH` is set (null until #658); `app.audit` failed logins no longer store the raw identifier; retention 90 days / 20,000 rows as one more `RetentionPurgeTimer` slot; `POST /api/analytics/ga` Measurement Protocol relay (2 s, best effort, one bucket token per call, no DB permit); R662-1 claim fix. Login rate limits unchanged |
| Access monitor and breach heuristics (#649, epic #645, ADR-0034 §6) | this PR | In review: `app.access_alert` (expand-only, one open alert per kind and key, hard cap 2,000, purged with the sign-in event slot); H1–H4 evaluated in the audit writer on write, ≤ 32 keys per batch with the rest carried over; admin Access monitor page next to Usage (Alt+8): per-key counts, alerts with acknowledge, newest attempts, DB-IP attribution, open-alert badge; key → account map and email lookup, admin only and audited (never the email). Steady DB at both caps ≈ 347.2 MB of 350 (342 MB measured in production + 4.70 + 0.52 measured at the caps) |
| GA Decline clears the GA session (#665, epic #645, ADR-0034 §2) | this PR | In review: Decline (`ConsentStore.set('denied')`) removes `desk.ga-session` from `sessionStorage` as well as the `desk.ga-client` id, so no `desk.ga-*` key survives; both removals are guarded, so blocked storage never stops the choice landing. Vitest cases for Decline after Allow and for throwing storage; the e2e consent flow asserts no `desk.ga-*` key after a privacy-page Decline |
| Sign-in rate-limit sampling test determinism (#671) | this PR | In review: `SignInTelemetryTests`' rate-limit sampling test counted every `RateLimited` row in the shared collection database, so the 429 samples that `LimitsTests` and friends write first (no UA, `Other/Other`) failed it in the local class order. Its host now has its own `ANALYTICS_KEY_SECRET`, so its address key is its own; the fixed 300 ms wait is replaced by a FIFO barrier on the host's audit queue; it asserts exactly 5 handler events and 1 sample. Test-only; no rate-limit change |
| CI and test nits from #651, #655 and #674 (`[workflows]`, #653, #660) | this PR | In review (Helms signs off): `perf/signin-event-size.sh` joins the CI `shellcheck` list; the e2e Playwright retry's `dpkg --configure -a` is bounded at 60 s; `ArmedClock` drops a cancelled or timed-out wait and a disposed timer's `Change` arms nothing, each with an `ArmedClockTests` case that fails on the old code; the demo-cap summary test asserts its cap is within `DemoAccountOptions.MaxMax`. Nothing loosened |
| DB-IP country file in the image (`[workflows]`, #658, epic #645, ADR-0034 Amendment 1) | this PR | In review (Helms signs off): `deploy/Dockerfile` `geoip` stage bakes the pinned DB-IP Lite 2026-11 MMDB (8.5 MB, +4.24 MB stored) with a `NOTICE` only when built with `GEOIP_COUNTRY_DB=dbip` (`render.yaml`); default `skip`, so CI and compose never contact DB-IP; checksum mismatch fails the build, an unavailable month (DB-IP keeps two) builds without it with a warning; `start.sh` sets `GEOIP_COUNTRY_DB_PATH` when the file is there; monthly one-line bump (README §13.2, #650) |
| e2e analytics key pass-through (`[workflows]`, #676, epic #645) | this PR | In review (Helms signs off): `e2e/docker-compose.e2e.yml` passes `ANALYTICS_KEY_SECRET` from the caller's environment (no value in the repo; restores the hunk dropped from #673 in `98fe11d`). CI leaves it unset, so the Access monitor spec asserts the telemetry-off state and logs why; a local run with a generated key sees its own sign-ins |
| Sign-in telemetry hardening (#669, epic #645, ADR-0034; fixes #680) | this PR | In review: the 429 sampling map is hard-capped at 10,000 addresses, pruned at most once per minute, with new addresses past a full map counted and not sampled (R668-1, A-668-2); the GA relay forwards only the param names the SPA sends (`page_location`, `page_title`, `page_referrer`, `utm_source/medium/campaign`, `session_id`, `engagement_time_msec`) and drops string values with `@` or `?` (R668-2); `AuditWriter` requires `SignInEventRetention` and `AccessAlertEvaluator`, so a host missing either fails at start-up (R668-4); the GA secret-log test stops the host before reading its log sink (#680) |
| Search Console verification and canonical link (#683, #684, epic #645) | this PR | In review: the Search Console HTML file goes in `web/public/` unchanged (`docs/deployment-setup.md`), and `npm run build` checks the output carries exactly that file, well-formed, or none; `<link rel="canonical">` names the Pages URL of each route (no query string), so the Render copy isn't indexed separately |
| Pages CSP allows the Umami gateway (`[workflows]`, #657, epic #645, ADR-0034 §3) | this PR | In review (Helms signs off): the Pages meta CSP that `pages.yml` writes into `index.html` and `404.html` gains one exact host, `connect-src 'self' <API origin> https://gateway.umami.is`, so the SPA's own Umami sender works on Pages; `script-src` stays `'self'`, no script host, the #355 allowlist unchanged; `pages-good` fixtures and `perf/security-headers.mjs --pages` expect the same policy. After it is live, `ANALYTICS_UMAMI_WEBSITE_ID` may be set on Render (R664-1) |
| GitHub-verified repo access button (ADR-0035) | this PR | In review: one pill on login + shell; opt-in GitHub App Metadata check (`/api/repo-access/github/start|callback`); public intake scaffolding in `tools/access-intake/`; flags off until owner runbook (`docs/runbooks/access-intake.md`); distinct from ADR-0029 demo accounts |
| Brave blocks the login probe (#689, epic #645, ADR-0024/ADR-0034 amendments) | this PR | In review: `GET /api/health` serves `/health`'s body for the SPA (anonymous, no DB, no rate limit, no audit, answers in maintenance mode; `/health` and `/health/db` unchanged for platform probes and the deploy smoke); `HealthService` polls it without a bearer and stops as `blocked` after three status-0 failures under 500 ms each (~4 s), with "Your browser or an extension blocked the connection to the API. Allow it for this site and reload." on the login page and "API Blocked" in the status bar. Brave check pending (Leo) |
| Backend OpenTelemetry (ADR-0037, #696, epic #691) | this PR | In review: [ADR-0037](docs/adr/0037-observability-otel-backend.md) picks Grafana Cloud Free over OTLP push (no collector). The API exports traces (ASP.NET Core `/api` only, HttpClient, Npgsql; parent-based ratio from `OTEL_TRACES_SAMPLER_ARG`, `/health/db` 1%, `/health` never), metrics (standard meters + `Levisoft.CreditDesk` counters with closed labels; budget 4,000 of 10k series, pinned by a test) and redacted logs with trace ids, only when `OTEL_EXPORTER_OTLP_ENDPOINT` is set (off in local, CI and tests). Owner step: Leo creates the stack and token and sets the three variables in Render |
