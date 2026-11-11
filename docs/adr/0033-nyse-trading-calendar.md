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

`Desk.Data.Calendar.NyseCalendar` (option 1) is the seeder's trading calendar. The seeder's business days, prior day, month-end trade day and default `--as-of` (the last session before today's UTC date) all use it, and so do the generated calendar dates: a fund flow on a weekend or holiday moves to the next session, and a position's `last_trade_date` moves back to the session on or before it. An explicit `--as-of` on a weekend or NYSE holiday is refused (exit 1). `SeedVersion` goes to 1.1.0, so the next deploy reseeds production at the latest session. The book keeps two snapshot dates; no daily narrow history.

## Consequences

- The deploy after this merges reseeds production at the latest completed session (as-of and prior day), with every daily series through that date on NYSE sessions only.
- **The reseed needs the storage cap raised first.** A scale-1.0 `SeedVersion` bump on a full book estimates ~547–560 MB peak (current size + 271 MB), over the 512 MB default `SEED_CAP_MB`, so the deploy's seed step would refuse (exit 2, data unchanged) and Deploy would go red (README §10 runbook). Neon's Free plan caps storage at 1 GB per project (confirmed 2026-11-11), and each reseed also adds ~270 MB of change history, kept for 6 h. So Tech Coordinator sets `SEED_CAP_MB=700` before merge, not 1024: the worst case is 700 + 270 ≈ 970 MB, under 1 GB. Production reseeds stay at least 6 h apart.
- The data is frozen again at that session until the daily roll (#548) lands; reseeding by hand isn't the plan.
- Unscheduled closures aren't predictable: a new one must be added to `NyseCalendar.SpecialClosures` (or, later, come from the ingest's source). A new closure that falls inside the window already seeded in production changes the generator output, so it also needs a `SeedVersion` bump. Without one, production keeps rows on the newly closed day. Early-close days (1 pm) count as full sessions.
- The ingest (#546, #548) should reuse `NyseCalendar` for its roll dates, unless its sources publish on another calendar. For the public par-yield curve on an NYSE session with no bond-market observation (Columbus Day, Veterans Day), it either carries the last published curve forward, labelled as carried, or adds a bond-market calendar (option 3) beside this one. #548 decides; this ADR doesn't.
- **This default as-of is a stopgap until the ingest exists, and it doesn't amend ADR-0030 D12.** Once `app.ingest_run` holds a successful run, D12 holds: a version-bumped seed bootstraps at the latest ingested as-of date, not at the clock's last session, so the snapshot never runs ahead of the ingested curves. #545/#548 implement that switch.
- Revisit when the pipeline has a licensed exchange calendar source (option 4), when the ingest needs the bond-market calendar (option 3), or if the snapshot retention changes.
