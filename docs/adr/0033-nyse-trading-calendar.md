# ADR-0033: NYSE trading calendar for as-of dates, and seeding to the latest session

- **Status:** Proposed
- **Date:** 2026-11-10
- **Phase / PR:** cross-cutting, seed-to-date (before the daily roll, #548)

## Context

Production was seeded once, at as-of 2026-10-07 with prior day 2026-10-06. Deploy reseeds only when `SeedVersion` changes (README §14.2), so the book has stayed on those two dates. Every daily series (rate curves, spread indexes, vendor and internal marks, trades, fund flows) stops on 2026-10-07. The daily roll that will move the as-of date each session is the market data pipeline (#535, #548), a separate feature.

Until then we want the seeded data to reach the latest completed session. Leo's requirement is that its dates follow the New York Stock Exchange calendar, not plain weekdays. The seeder's "business day" was Monday to Friday, so a reseed after Thanksgiving would have put a snapshot, curves and trades on an exchange holiday. The ingest (#546, #548) will need the same calendar.

The wide snapshot keeps 2 as-of dates (README §5.2, ADR-0030 retention). Each extra date costs ~46–54 MB, so a full snapshot per session since 2026-10-06 (25 sessions, ~1.2 GB) is out of budget.

## Options considered

1. **Calendar: hand-written rules in `Desk.Data` (`NyseCalendar`).** The ten scheduled NYSE holidays from their rules (Rule 7.2 observance, New Year's Day on a Saturday not observed, Juneteenth from 2022, Good Friday from Easter), plus a short list of unscheduled closures since 2001. Pure, no I/O, no package.
2. **Calendar: a NuGet holiday package.** The common .NET holiday packages model federal or country public holidays. Those differ from the NYSE (Columbus Day and Veterans Day are federal holidays but NYSE trading days; Good Friday is an NYSE holiday but not a federal one). A dependency for ~80 lines that still needs the exchange-specific rules.
3. **Calendar: the US bond-market calendar (the bond-market trade association's recommended full closes).** Structured credit trades OTC on that calendar, and the public par-yield curve publishes on it. It closes on Columbus Day and Veterans Day, when the NYSE is open, and it has recommended early closes on days the NYSE trades in full. It would be the NYSE rules plus two more Mondays/fixed days and a published list of recommendation exceptions (it is a recommendation, not a rule, and it has varied on Good Friday).
4. **Calendar: a holiday table in the database, loaded by the ingest.** Correct by construction once a licensed source exists, but it needs the pipeline that doesn't exist yet. The seeder would read the database before generating, and the API tests would need the table.
5. **Data: keep two snapshot dates and roll them to the latest session (chosen),** vs **add daily narrow `position_history` rows for every session since 2026-10-06,** vs **a wide snapshot per session.**

## Evaluation

**Calendar.** Option 2 is wrong for an exchange calendar, as shown above. Option 4 needs the pipeline first. Between 1 and 3: the requirement names the NYSE, and the desk's equity-style "session" (the as-of selector, the overnight batch, the trades' New York time) follows it. The bond-market calendar would be the better fit for the rate inputs, and the two differ on about two days a year (Columbus Day and Veterans Day): 2026-10-12 is a seeded session with synthetic curves and marks, while a public par-yield curve has no observation for it. That gap matters only once real curves are ingested, so it is left to the ingest (Consequences).


Seeded locally at scale 1.0, seed 42, as-of 2026-11-09 (the last session before 2026-11-10), Postgres from `deploy/ci-images/postgres`, Apple Silicon:

| Data shape | `core.position_history` rows | `DB_SIZE_MB` | Seed `ELAPSED_S` | Within 350 MB budget |
|---|---|---|---|---|
| Two snapshot dates rolled to 2026-11-09 / 2026-11-06 (chosen) | 480,024 | **282** | 7.2 | yes |
| + daily narrow history, 25 sessions 2026-10-06 → 2026-11-09 (`perf/seed-daily-history.sql`) | 980,049 | **380** | — | **no** (+98 MB for 500,025 rows: ~4 MB per session, ~200 B per row with its PK entry) |
| Wide snapshot per session (25 dates) | — | ~1,500 (from §5.4's ~50 MB/date) | — | no |

The daily history also grows ~4 MB per session on every later reseed with a fixed start date, so it was dropped. Per-position daily history arrives with the daily roll and its retention (ADR-0030).

Calendar correctness: `NyseCalendarTests` checks every weekday holiday for 2024–2027 against the exchange's published schedules (including 2027's Saturday Juneteenth and Christmas and Sunday Independence Day). It checks the yearly session counts (2024: 252, 2025: 250 with the 2025-01-09 closure, 2026: 251), Easter for five years, New Year's Day on a Saturday (2022) and a Sunday (2023), and 25 sessions from 2026-10-06 through 2026-11-09.

**How to reproduce:**

```
docker build -t seedmeasure-pg deploy/ci-images/postgres
docker run -d --name seedmeasure-pg -e POSTGRES_HOST_AUTH_METHOD=trust -e POSTGRES_DB=desk -p 55432:5432 seedmeasure-pg
export DATABASE_URL='Host=localhost;Port=55432;Database=desk;Username=postgres'
dotnet ef database update --project src/Desk.Data --startup-project src/Desk.Data --connection "$DATABASE_URL"
dotnet run -c Release --project src/Desk.Seeder -- --force --scale 1.0 --as-of 2026-11-09 --cap-mb 1024
docker exec -i seedmeasure-pg psql -U postgres -d desk < perf/seed-as-of-dates.sql
docker exec -i seedmeasure-pg psql -U postgres -d desk -v from=2026-10-06 < perf/seed-daily-history.sql

Generating as of 2026-11-09 (prior business day 2026-11-06): 1500 deals, 9447 bonds, 20001 positions
SEED_ACTION=seeded (version 1.1.0, scale 1.0, seed 42, as of 2026-11-09, forced) in 6.8 s
DB_SIZE_MB=282
ELAPSED_S=7.2

 step            | history_rows | history_total | db_mb | sessions
 before          |       480024 | 67 MB         |   282 |
 with daily rows |       980049 | 165 MB        |   380 |       25
 (rolled back)
```

`perf/seed-daily-history.sql` adds the 25 sessions of narrow rows (values copied from the latest snapshot, so the column widths match the generator) inside a transaction, reads the sizes and rolls back. After the seed (`perf/seed-as-of-dates.sql`): snapshot dates 2026-11-06 and 2026-11-09; rate curves through 2026-11-09 (25 sessions since 2026-10-06); vendor marks 2026-10-09 → 2026-11-09 (22 sessions); last trade 2026-11-09 New York time; no trades on 2025-11-27 (Thanksgiving) or 2025-01-09.

## Decision

`Desk.Data.Calendar.NyseCalendar` (option 1) is the seeder's trading calendar. The seeder's business days, prior day, month-end trade day and default `--as-of` (the last session before today's UTC date) all use it, and so do the generated calendar dates: a fund flow on a weekend or holiday moves to the next session, and a position's `last_trade_date` moves back to the session on or before it. An explicit `--as-of` on a weekend or NYSE holiday is refused (exit 1). `SeedVersion` goes to 1.1.0, so the next deploy reseeds production at the latest session. The book keeps two snapshot dates; no daily narrow history. **Reversed by Amendment 1 (#629):** the narrow history now carries every NYSE session of a trailing 22-session window; the wide snapshot keeps its two dates. **Amendment 2 (#661):** every session of that window is a selectable as-of date, served from the narrow rows.

## Consequences

- The deploy after this merges reseeds production at the latest completed session (as-of and prior day), with every daily series through that date on NYSE sessions only.
- **The reseed needs the storage cap raised first.** A scale-1.0 `SeedVersion` bump on a full book estimates ~547–560 MB peak (current size + 271 MB), over the 512 MB default `SEED_CAP_MB`, so the deploy's seed step would refuse (exit 2, data unchanged) and Deploy would go red (README §10 runbook). Neon's Free plan caps storage at 1 GB per project (confirmed 2026-11-11), and each reseed also adds ~270 MB of change history, kept for 6 h. So Tech Coordinator sets `SEED_CAP_MB=700` before merge, not 1024: the worst case is 700 + 270 ≈ 970 MB, under 1 GB. Production reseeds stay at least 6 h apart.
- The data is frozen again at that session until the daily roll (#548) lands; reseeding by hand isn't the plan.
- Unscheduled closures aren't predictable: a new one must be added to `NyseCalendar.SpecialClosures` (or, later, come from the ingest's source). A new closure that falls inside the window already seeded in production changes the generator output, so it also needs a `SeedVersion` bump. Without one, production keeps rows on the newly closed day. Early-close days (1 pm) count as full sessions.
- The ingest (#546, #548) should reuse `NyseCalendar` for its roll dates, unless its sources publish on another calendar. For the public par-yield curve on an NYSE session with no bond-market observation (Columbus Day, Veterans Day), it either carries the last published curve forward, labelled as carried, or adds a bond-market calendar (option 3) beside this one. #548 decides; this ADR doesn't.
- **This default as-of is a stopgap until the ingest exists, and it doesn't amend ADR-0030 D12.** Once `app.ingest_run` holds a successful run, D12 holds: a version-bumped seed bootstraps at the latest ingested as-of date, not at the clock's last session, so the snapshot never runs ahead of the ingested curves. #545/#548 implement that switch.
- Revisit when the pipeline has a licensed exchange calendar source (option 4), when the ingest needs the bond-market calendar (option 3), or if the snapshot retention changes.

## Amendment 1 (2026-11-11, #629): daily narrow history over a trailing NYSE-session window

### Context

Option 5 was rejected above for size, but that wasn't what Leo meant: the book should show a continuous daily history over a recent window of NYSE sessions, not two dates. The target was two months (about 42 sessions) if it fits, else one week (5). The hard limits are Neon Free's 1 GB per project, `SEED_CAP_MB=700` for the reseed peak (current database + new data, because `TRUNCATE` keeps the old files until `COMMIT`), Neon's ~270 MB of change history for 6 h after a reseed (so peak + 270 < 1 GB), README §10's 350 MB database budget and the seeder's hard `--max-mb` 400.

### Options considered

1. **One week (5 sessions).**
2. **The largest window that fits every budget** (22 sessions measured; 23 and 24 measured too).
3. **Two months (42 sessions).**

The window is a seeder option (`--history-sessions`, 0 to 260) in every case; this decides the default.

### Evaluation

Seeded locally at scale 1.0, seed 42, as-of 2026-11-10, Postgres from `deploy/ci-images/postgres` (the compose image), Apple Silicon, a fresh database per window. The book without the window is 283 MB (production read 281 MB after the 2026-11-11 reseed). History is `core.position_history`'s growth over the month-end-only book. The next reseed's peak is the seeder's own rule: the database with the window + the book (274 MB) + the window (H).

| Window | Sessions | `history_rows` | History (H) | `DB_SIZE_MB` | Next reseed peak | Peak + 270 | Seed `ELAPSED_S` | Fits |
|---|---|---|---|---|---|---|---|---|
| None (ADR-0033 as first decided) | 0 | 480,024 | 0 | 283 | 557 | 827 | 9.4–13.3 | yes |
| One week (11-04 .. 11-10) | 5 | 580,029 | 25 MB | 308 | 607 | 877 | 7.0–8.4 | yes |
| **Largest within every budget, chosen (10-12 .. 11-10)** | **22** | **900,045** | **60 MB** | **343** | **677** | **947** | **7.6–8.3** | **yes** |
| 23 sessions (10-09 .. 11-10) | 23 | 920,046 | 63 MB | 346 | 683 | 953 | 6.7–8.0 | yes |
| 24 sessions (10-08 .. 11-10) | 24 | 940,047 | 65 MB | 348 | 687 | 957 | 8.1 | yes, 2 MB under 350 |
| Two months (09-14 .. 11-10) | 42 | 1,280,064 | 139 MB | 422 | 835 | 1,105 | 7.4–9.5 | **no**: over 700, over 1 GB, and over `--max-mb` 400 (the seed rolls back) |

`ELAPSED_S` is a range over the runs on a shared machine; all are far under the 90 s budget. Sizes moved by up to ±6 MB between runs of the same window (page fill and TOAST), so the 23- and 24-session rows are within noise of the 350 MB line. The first rollback measurement with `perf/seed-daily-history.sql` (values copied from the snapshot) read 22 sessions at 345 MB / peak 679 MB and 24 at 701 MB, which is why Leo picked 22 as the largest window that fits every budget.

**The arithmetic with the chosen default.** The deploy that ships this reseeds production from 281 MB: peak ≈ 281 + 274 + 60 = **615 MB** ≤ 700, and 615 + 270 = 885 MB < 1 GB. Production then holds ~343 MB, so the **next** reseed estimates 343 + 274 + 60 = **677 MB** ≤ 700 (23 MB of headroom), and 677 + 270 = **947 MB** < 1,024 MB (77 MB). The database is 7 MB under the 350 MB budget before `app.audit` grows.

**How to reproduce:**

```
docker build -t seedmeasure-pg deploy/ci-images/postgres
docker run -d --name seedmeasure-pg -e POSTGRES_HOST_AUTH_METHOD=trust -e POSTGRES_DB=desk -p 55432:5432 seedmeasure-pg
export DATABASE_URL='Host=localhost;Port=55432;Database=desk;Username=postgres'
# per window N: drop and recreate the database, then
dotnet ef database update --project src/Desk.Data --startup-project src/Desk.Data --connection "$DATABASE_URL"
dotnet run -c Release --project src/Desk.Seeder -- --force --scale 1.0 --as-of 2026-11-10 --cap-mb 4096 --max-mb 4096 --history-sessions N

== sessions=22 (empty migrated DB 9 MB)
Generating as of 2026-11-10 (prior business day 2026-11-09): 1500 deals, 9538 bonds, 20001 positions, daily history 22 sessions (2026-10-12 .. 2026-11-10)
  core.position_history           900,045 rows     1.6 s
SEED_ACTION=seeded (version 1.2.0, scale 1.0, seed 42, as of 2026-11-10, forced) in 8.0 s
DB_SIZE_MB=343
ELAPSED_S=8.3
history_rows=900045 history_total=127 MB          (67 MB without the window)
```

The rollback estimate for any window on a seeded book without one: `psql "$DATABASE_URL" -v sessions=N -f perf/seed-daily-history.sql` (prints `history_mb`, `db_mb`, `next_peak_mb` and `with_change_history_mb`; run `VACUUM FULL core.position_history` between windows, because a rolled-back insert leaves the files grown).

### Decision

Option 2: **the seeder writes one narrow `core.position_history` row per position for every NYSE session of a trailing 22-session window ending at the as-of date** (`--history-sessions`, default `Tables.DefaultHistorySessions = 22`). Sessions come from `NyseCalendar`.

- **Values.** The as-of and prior-day rows carry the wide snapshot's own values for those dates (market value, current face, price, spread, DV01, CS01, WAL, MTD P&L). Older sessions walk backwards from the prior day, deterministic from the seed (`history-daily` RNG stream):
  - a spread move, and the price move it implies through spread duration plus a little noise;
  - DV01/CS01 from the new market value;
  - WAL longer by the elapsed time;
  - MTD P&L unwound by each session's P&L (MV change + carry) within a month, and redrawn for the previous month's last session.

  Face stays at the current face over the window. Money is `decimal`, and there is no NaN.
- **Month-ends.** The window replaces the month-end series over its span. A month-end on a session keeps one row, the daily one. A calendar month-end on a weekend inside the span (2026-10-31) gets none, so the window is one unbroken run of sessions. Before the window, the 24 month-ends are unchanged.
- **The seeder's peak estimate** adds the window's measured size to the book's (`SeedRunner.HistoryMegabytesAtScale1`: linear between the measured windows above, +4.2 MB per session above 42), so the guard stays honest for any `--history-sessions`.
- **`SeedVersion` 1.2.0**, so the next deploy reseeds production.
- **Visible in the app:** `GET /api/positions/{id}/history` (entitlement-scoped in SQL, ADR-0021; `dailyFrom` marks where the run of consecutive sessions starts) and a per-position history panel under the positions grid. It opens on a double-click or Enter, and draws an inline-SVG line, so there is no chart dependency.

### Consequences

- **Little headroom.** The next production reseed's peak estimate is ~677 MB against the 700 MB cap, and the database is ~7 MB under 350 MB before `app.audit`. Any growth (a wider window, more rows elsewhere, a scale above 1.0) needs a re-measure first. A wider `--history-sessions` in production would also need the cap raised and so must stay under 1 GB with the change history. Production reseeds stay at least 6 h apart; the last was 2026-11-11 22:02 UTC.
- `--if-changed` compares version, seed and scale, not the window, so a different `--history-sessions` needs `--force` (or a `SeedVersion` bump) to take effect. Deploy uses the default.
- The window is seed-time only. It freezes with the as-of date until the daily roll (#548) appends a session and its retention (#549) trims the oldest. Those issues decide whether retention keeps 22 sessions.
- A new unscheduled closure inside the window changes the generator's output (one session fewer), so it needs a `SeedVersion` bump, as in the main Consequences above.

## Amendment 2 (2026-11-12, #661): every session of the window is an as-of date

### Context

Amendment 1 stored a 22-session daily window, but only the per-position history chart read it. Everywhere a user picks a date (the as-of selector, the positions grid, aggregates, insights, deals, MCP `get_as_of_dates`) the app still offered the 2 wide snapshot dates. Leo wants every NYSE session of the trailing window (two weeks at least, a month if it fits) to be a first-class as-of date, with records only on NYSE sessions, ready for the daily roll (#535, #548) to append a session and retire the oldest.

The budgets, as set by Archie for this change: steady database ≤ 350 MB counted from production's 343 MB plus ADR-0034's 5.5 MB reservation (its two capped tables), so at most **1.5 MB of growth**; the reseed peak (`pg_database_size` + new data) ≤ 700 MB (`SEED_CAP_MB`); peak + Neon's ~270 MB of change history < 1 GB. A wide snapshot date costs ~36 MB with its indexes (measured below), so 20 more wide dates were never in reach.

### Options considered

1. **Reuse the narrow window #630 already stores, and add nothing (chosen).** An older session is served from its `core.position_history` row (MV, face, price, spread, DV01, CS01, WAL, MTD P&L), plus what derives from those exactly, with identity and static attributes from the latest wide date. Everything else is NULL on that date and flagged in the catalog.
2. **Extend the narrow table** with more daily columns: yield in `double` or `float4`, or yield + accrued + OAS + Z-spread.
3. **Per-bond market data** (price, spread, yield per held bond per session) instead of per position, `double` or `float4`.
4. **A column-subset table:** the Risk preset's daily numeric columns per position per session.
5. **The scenario grid stored** as a `float4[100]` per position per session, vs recomputing it.
6. **A wide snapshot per session**, `double` as stored today, or with every `double` column as `float4`.

### Evaluation

Measured locally at scale 1.0, seed 42, as-of 2026-11-11 (the 22 sessions 2026-10-13 .. 2026-11-11), Postgres from `deploy/ci-images/postgres`, Apple Silicon. `perf/session-window-options.sql` builds each candidate from the seeded rows inside one transaction, with its primary key, reads its size and rolls back. The two latest sessions are already wide, so a per-session option pays for 20 more. A fresh seed reads `DB_SIZE_MB=343` (316 MB after `VACUUM FULL`, which the script's steady column starts from: the difference is the fresh load's free space, the same on both sides).

| Option | Its table | Added to the database | Steady (343 + added) | + ADR-0034 5.5 MB | Fits ≤ 350 |
|---|---|---|---|---|---|
| **1. Reuse the narrow window (chosen)** | 64.7 MB (already stored) | **0** | **343** | **348.5** | **yes** |
| 2. + yield, `double` | 65.3 MB | 3.5 MB | 346.5 | 352 | no |
| 2. + yield, `float4` | 64.8 MB | 3.0 MB | 346 | 351.5 | no |
| 2. + yield, accrued, OAS, Z-spread | 75.8 MB | 14.0 MB | 357 | 362.5 | no |
| 3. Per bond (8,821 held bonds), `double` | 15.7 MB | 15.7 MB | 358.7 | 364.2 | no |
| 3. Per bond, `float4` | 14.2 MB | 14.2 MB | 357.2 | 362.7 | no |
| 4. Column subset (32 Risk-preset numerics), `double` | 140.8 MB | 140.8 MB | 484 | 489 | no |
| 5. Scenario grid as `float4[100]` | 215.8 MB | 215.8 MB | 559 | 564 | no (recompute: 0 MB, but only with per-session inputs that option 1 doesn't keep) |
| 6. Wide per extra session, `double` | 35.8 MB × 20 | 715.7 MB | 1,059 | 1,064 | no |
| 6. Wide per extra session, `float4` | 21.2 MB × 20 | 424.8 MB | 768 | 773 | no |

Per-bond rows (3) also don't fit the stored data: the window's generator walks each position's price on its own stream, so two positions of one bond differ on an older session. Only option 1 fits Archie's line, so the window stays at the full **22 sessions** (the target; the 10-session floor was not needed) and the latest-only columns stay latest-only.

**Access path.** An older session reads the latest wide date's rows for the caller's portfolios through `ix_snapshot_portfolio` (the entitlement filter is pushed into it) and seeks `core.position_history`'s primary key `(position_id, as_of_date)` for that session and the previous one. Measured with `EXPLAIN ANALYZE` on the scale-1.0 database: the whole book, top 100 by MV, 333 ms cold and 73–136 ms warm; one portfolio (1,575 rows) 36 ms. A btree on `as_of_date` would cost 2.9 MB for the window alone (BRIN: 23 kB, useless while the seeder writes each position's dates together), so it was not added. The as-of list reads one position's history dates by primary key (about 46 rows), not the history table.

**Reseed arithmetic with the chosen option.** `SeedVersion` 1.3.0 (one seeded column added, `app.column_catalog.history`). Local reseeds at scale 1.0 printed:

```
SEED_PEAK_EST_MB=344 (current 9 MB + new data ~334 MB; old files stay until COMMIT; cap 512 MB)
SEED_ACTION=seeded (version 1.3.0, scale 1.0, seed 42, as of 2026-11-11) in 11.2 s
DB_SIZE_MB=343
ELAPSED_S=11.6
SEED_PEAK_EST_MB=678 (current 343 MB + new data ~334 MB; old files stay until COMMIT; cap 700 MB)
SEED_ACTION=seeded (version 1.3.0, scale 1.0, seed 42, as of 2026-11-11, forced) in 14.8 s
DB_SIZE_MB=344
ELAPSED_S=15.3
```

(At the 512 MB default cap the same reseed is refused before TRUNCATE, exit 2, as before.) From production's 342–343 MB the deploy's reseed peaks at ~677 MB ≤ 700, and 677 + 270 = 947 MB < 1,024. Production stays at ~343 MB: no growth over today, and 348.5 MB with ADR-0034's reservation.

**How to reproduce:**

```
docker run -d --name seedmeasure-pg -e POSTGRES_HOST_AUTH_METHOD=trust -e POSTGRES_DB=desk -p 55432:5432 seedmeasure-pg
export DATABASE_URL='Host=localhost;Port=55432;Database=desk;Username=postgres'
dotnet ef database update --project src/Desk.Data --startup-project src/Desk.Data --connection "$DATABASE_URL"
dotnet run -c Release --project src/Desk.Seeder -- --force --scale 1.0 --as-of 2026-11-11 --cap-mb 700
docker exec seedmeasure-pg psql -U postgres -d desk -c 'VACUUM FULL'
docker exec -i seedmeasure-pg psql -U postgres -d desk < perf/session-window-options.sql
```

### Decision

Option 1: **every NYSE session of the trailing daily window is an as-of date, served from the rows #630 stores, with no new storage.**

- **The as-of list** (`GET /api/meta/as-of`, so the web selector and MCP `get_as_of_dates`) is the wide snapshot's dates plus the run of consecutive NYSE sessions in `core.position_history` that ends at the latest one (`SessionHistory.WindowSessions`), newest first. A month-end row before the window is not the previous session, so it ends the run and is never listed. The response also names the wide dates. Any other date gets 400, as an unknown date did before.
- **An older session** reads `SessionHistory.Relation`, a parenthesised SELECT with every catalog column, named like the snapshot, so the grid builder (filters, sort, quick filter, totals, export), the insights and the deal reads run unchanged on it, with ADR-0021's `portfolio_id = ANY(@portfolios)` applied to it:
  - **Daily** (16 columns): `market_value`, `current_face`, `price`, `spread_bp`, `dv01`, `cs01`, `wal`, `pnl_total_mtd` as stored; `mod_duration` = DV01 × 10,000 / MV and `spread_duration` = CS01 × 10,000 / MV (exact by the generator's construction, to the cent of DV01/CS01); `price_chg_1d` and `spread_chg_1d_bp` against the previous NYSE session's row (NULL when that session isn't stored, as for the oldest); `book_value` from the held face and the fixed cost basis, `unrealized_pnl` = MV − book value; `pct_of_portfolio_mv` over the portfolio's rows that session.
  - **Static** (25): keys, CUSIP, deal, class, sector, sub-sector, vintage, ratings, currency, original face, factor, book price, attachment and detachment, and the desk flags (watchlist, restricted, comments, analyst), from the latest wide date.
  - **Latest only** (161): everything else (yield, accrued, OAS/DM/Z-spread, vendor dispersion, the 1-week and 1-month changes, convexity and key-rate DV01s, JTD and expected loss, collateral, deal tests, P&L attribution, the 100 scenario prices, stress) is NULL on an older session and flagged `Latest` in the new `app.column_catalog.history` column (expand-only migration, default `Latest`, written by the seeder). The web shows such a cell as "n/a" with a tooltip, never as another date's number, and a note above the grid says what an older session holds.
- **Caching.** An older session's data doesn't change until the base wide date does, so its responses are cached until the size-limited cache evicts them, with the base wide date in their cache keys and ETags; a reseed changes the data version as before. Wide dates still expire at the 06:30 ET batch. `FreeTierGuardrailTests` is unchanged and green.
- **The position history** (#630) answers for an older session too: the position and its entitlement are read on the latest wide date, and the points stop at the selected session.
- **`SeedVersion` 1.3.0.** The window stays `--history-sessions` 22 by default.

### Consequences

- The app gains 20 selectable dates at no storage cost, and production's size stays ~343 MB (348.5 MB with ADR-0034).
- On an older session most columns are unavailable. Adding one back means storing it per session: yield alone costs 3.5 MB, which needs Leo to move the 350 MB line or something else to shrink first. Re-measure with `perf/session-window-options.sql`.
- Static columns are today's on an older session: a rating or flag that changed since then shows its current value. The catalog flag, the note above the grid and each Static column's header tooltip (#667) say so.
- **Positions stay in the book across the window (#667).** An older session joins its history rows to the latest wide snapshot, and the as-of list's `min(position_id)` probe (`MetaRepository.AsOfSql`) reads one position's history, so both assume every live position has a row on every window session. A position sold mid-window would vanish from its earlier sessions, and a position added mid-window would have none of them. That holds today because the seeder keeps the position set fixed; `SeedIntegrationTests.Every_position_stays_in_the_book_across_the_whole_window` enforces it. The daily roll (#548), real trading or the market data plan (#546) must either keep it or change both reads first.
- An older session's full-book first view reads ~20,000 primary-key seeks or a scan of the history table (73–333 ms measured); after that it is cached. If the window grows, an `as_of_date` index (2.9 MB per 22 sessions) is the first thing to measure.
- **The daily roll (#548) appends whole sessions** (one row per position, so the as-of list's one-position probe stays right) and the retention (#549) trims the oldest session's narrow rows; when the roll moves the latest wide date, the previous wide date's narrow row must already exist (Amendment 1 writes it). ADR-0030's retention note below records the 22-session window.
