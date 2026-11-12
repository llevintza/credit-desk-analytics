-- #629 (amends ADR-0033 option 5): what one narrow core.position_history row per position per NYSE session costs,
-- for a trailing window of :sessions sessions ending at the snapshot as-of date, and the next reseed's peak with it.
-- Run on a throwaway database freshly seeded at scale 1.0 (see ADR-0033's commands); never Neon or production.
--   psql "$DATABASE_URL" -v sessions=5 -f perf/seed-daily-history.sql
-- Run it on a database seeded WITHOUT the daily window (the measurement adds it). Sessions are the seeded rate-curve
-- dates (already NYSE sessions, ADR-0033), newest :sessions up to the snapshot as-of date. Values are copied from the
-- latest snapshot, so the rows have the generator's column widths; a session that is also a seeded month-end keeps its
-- month-end row (ON CONFLICT DO NOTHING), as the generator does. Everything is rolled back; the sizes are read inside
-- the transaction, after the insert.
-- next_peak_mb is the seeder's own reseed-peak rule (SeedRunner.PeakEstimateMegabytes): the current database plus the
-- new dataset, here 271 MB (the measured scale-1.0 book without the window) + the window's history_mb.
-- with_change_history_mb adds Neon's ~270 MB of change history kept for 6 h after a reseed (ADR-0033).
\set ON_ERROR_STOP on
SELECT 'before' AS step, (SELECT count(*) FROM core.position_history) AS history_rows,
       pg_size_pretty(pg_total_relation_size('core.position_history')) AS history_total,
       pg_database_size(current_database()) / 1024 / 1024 AS db_mb;
CREATE TEMP TABLE before_size AS
SELECT pg_total_relation_size('core.position_history') AS hist_bytes, pg_database_size(current_database()) AS db_bytes;
BEGIN;
INSERT INTO core.position_history (as_of_date, position_id, market_value, face, price, spread_bp, dv01, cs01, wal, pnl_mtd)
SELECT c.d, s.position_id, s.market_value, s.current_face, s.price, s.spread_bp, s.dv01, s.cs01, s.wal, s.pnl_total_mtd
FROM (SELECT DISTINCT as_of_date AS d FROM market.rate_curve
      WHERE as_of_date <= (SELECT max(as_of_date) FROM core.position_snapshot)
      ORDER BY 1 DESC LIMIT :sessions) c
CROSS JOIN core.position_snapshot s
WHERE s.as_of_date = (SELECT max(as_of_date) FROM core.position_snapshot)
ON CONFLICT (position_id, as_of_date) DO NOTHING;
WITH w AS (SELECT min(d) AS first_session, max(d) AS last_session, count(*) AS sessions
           FROM (SELECT DISTINCT as_of_date AS d FROM market.rate_curve
                 WHERE as_of_date <= (SELECT max(as_of_date) FROM core.position_snapshot)
                 ORDER BY 1 DESC LIMIT :sessions) x),
     m AS (SELECT (SELECT count(*) FROM core.position_history) AS history_rows,
                  pg_total_relation_size('core.position_history') AS hist_bytes,
                  pg_database_size(current_database()) AS db_bytes)
SELECT 'with daily rows' AS step, w.sessions, w.first_session, w.last_session, m.history_rows,
       pg_size_pretty(m.hist_bytes) AS history_total,
       (m.hist_bytes - b.hist_bytes) / 1024 / 1024 AS history_mb,
       m.db_bytes / 1024 / 1024 AS db_mb,
       m.db_bytes / 1024 / 1024 + 271 + (m.hist_bytes - b.hist_bytes) / 1024 / 1024 AS next_peak_mb,
       m.db_bytes / 1024 / 1024 + 271 + (m.hist_bytes - b.hist_bytes) / 1024 / 1024 + 270 AS with_change_history_mb
FROM w, m, before_size b;
ROLLBACK;
