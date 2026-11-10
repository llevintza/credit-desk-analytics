-- ADR-0033, option 5 (rejected daily narrow history): what one narrow core.position_history row per position per NYSE session would cost.
-- Run on a throwaway database freshly seeded at scale 1.0 (see the ADR's commands); never Neon or production.
--   psql "$DATABASE_URL" -v from=2026-10-06 -f perf/seed-daily-history.sql
-- Sessions are the seeded rate-curve dates (already NYSE sessions) from :from through the snapshot as-of date.
-- Values are copied from the latest snapshot, so the rows have the generator's column widths. Everything is rolled
-- back; the sizes are read inside the transaction, after the insert.
\set ON_ERROR_STOP on
SELECT 'before' AS step, (SELECT count(*) FROM core.position_history) AS history_rows,
       pg_size_pretty(pg_total_relation_size('core.position_history')) AS history_total,
       pg_database_size(current_database()) / 1024 / 1024 AS db_mb;
BEGIN;
INSERT INTO core.position_history (as_of_date, position_id, market_value, face, price, spread_bp, dv01, cs01, wal, pnl_mtd)
SELECT c.d, s.position_id, s.market_value, s.current_face, s.price, s.spread_bp, s.dv01, s.cs01, s.wal, s.pnl_total_mtd
FROM (SELECT DISTINCT as_of_date AS d FROM market.rate_curve
      WHERE as_of_date BETWEEN :'from' AND (SELECT max(as_of_date) FROM core.position_snapshot)) c
CROSS JOIN core.position_snapshot s
WHERE s.as_of_date = (SELECT max(as_of_date) FROM core.position_snapshot)
ON CONFLICT (position_id, as_of_date) DO NOTHING;
SELECT 'with daily rows' AS step, (SELECT count(*) FROM core.position_history) AS history_rows,
       pg_size_pretty(pg_total_relation_size('core.position_history')) AS history_total,
       pg_database_size(current_database()) / 1024 / 1024 AS db_mb,
       (SELECT count(DISTINCT as_of_date) FROM market.rate_curve
        WHERE as_of_date BETWEEN :'from' AND (SELECT max(as_of_date) FROM core.position_snapshot)) AS sessions;
ROLLBACK;
