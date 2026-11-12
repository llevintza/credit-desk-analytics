-- #661 (ADR-0033 Amendment 2): what each storage option costs for making every NYSE session of the trailing daily
-- window a first-class as-of date. Run on a throwaway database freshly seeded at scale 1.0 with the default 22-session
-- window (see ADR-0033 Amendment 1's commands); never Neon or production.
--   psql "$DATABASE_URL" -f perf/session-window-options.sql
-- Every candidate table is built from the seeded rows inside one transaction, measured with its primary key, and
-- rolled back, so the database is unchanged afterwards (run VACUUM FULL before re-running: rolled-back writes leave
-- the files grown). Sessions are the window's dates in core.position_history (one row per position per session).
-- The two latest sessions are already wide in core.position_snapshot, so a per-session cost is paid for the other
-- (sessions - 2). Wide options build ONE extra date and multiply, because 20 wide dates would not fit the disk budget
-- this script is meant to protect.
\set ON_ERROR_STOP on
\pset footer off
SELECT pg_database_size(current_database()) AS db0 \gset
BEGIN;

CREATE TEMP TABLE w AS
SELECT as_of_date AS d FROM core.position_history
WHERE as_of_date > (SELECT min(as_of_date) FROM core.position_snapshot) - 40
GROUP BY as_of_date HAVING count(*) = (SELECT count(*) FROM core.position_snapshot
                                       WHERE as_of_date = (SELECT max(as_of_date) FROM core.position_snapshot));
CREATE TEMP TABLE latest AS SELECT * FROM core.position_snapshot WHERE as_of_date = (SELECT max(as_of_date) FROM core.position_snapshot);

-- 0. The narrow window as #630 stores it (the reference for the narrow options), and the extra columns.
CREATE TABLE core.m_narrow AS SELECT h.* FROM core.position_history h JOIN w ON w.d = h.as_of_date;
ALTER TABLE core.m_narrow ADD PRIMARY KEY (position_id, as_of_date);
CREATE TABLE core.m_narrow_yield8 AS SELECT h.*, l.yield::float8 AS yield FROM core.position_history h JOIN w ON w.d = h.as_of_date JOIN latest l USING (position_id);
ALTER TABLE core.m_narrow_yield8 ADD PRIMARY KEY (position_id, as_of_date);
CREATE TABLE core.m_narrow_yield4 AS SELECT h.*, l.yield::float4 AS yield FROM core.position_history h JOIN w ON w.d = h.as_of_date JOIN latest l USING (position_id);
ALTER TABLE core.m_narrow_yield4 ADD PRIMARY KEY (position_id, as_of_date);
CREATE TABLE core.m_narrow_yac AS SELECT h.*, l.yield::float8 AS yield, l.accrued, l.oas_bp, l.z_spread_bp
FROM core.position_history h JOIN w ON w.d = h.as_of_date JOIN latest l USING (position_id);
ALTER TABLE core.m_narrow_yac ADD PRIMARY KEY (position_id, as_of_date);
-- A date index on the narrow window (a historical as-of reads one session: by date, not by position).
CREATE INDEX m_narrow_date ON core.m_narrow (as_of_date);
CREATE INDEX m_narrow_brin ON core.m_narrow USING brin (as_of_date);

-- 1. Per-bond market data (price, spread, yield) instead of per position: one row per held bond per session.
CREATE TABLE core.m_bond8 AS
SELECT w.d AS as_of_date, b.bond_id, b.price::float8 AS price, b.spread_bp::float8 AS spread_bp, b.yield::float8 AS yield
FROM w CROSS JOIN (SELECT DISTINCT ON (bond_id) bond_id, price, spread_bp, yield FROM latest ORDER BY bond_id) b;
ALTER TABLE core.m_bond8 ADD PRIMARY KEY (as_of_date, bond_id);
CREATE TABLE core.m_bond4 AS
SELECT w.d AS as_of_date, b.bond_id, b.price::float4 AS price, b.spread_bp::float4 AS spread_bp, b.yield::float4 AS yield
FROM w CROSS JOIN (SELECT DISTINCT ON (bond_id) bond_id, price, spread_bp, yield FROM latest ORDER BY bond_id) b;
ALTER TABLE core.m_bond4 ADD PRIMARY KEY (as_of_date, bond_id);

-- 2. A column-subset table: the Risk preset's numeric columns that vary by day, per position per session, double.
CREATE TABLE core.m_subset AS
SELECT w.d AS as_of_date, l.position_id, l.current_face, l.market_value, l.accrued, l.unrealized_pnl, l.price, l.price_chg_1d,
       l.yield, l.spread_bp, l.oas_bp, l.dm_bp, l.z_spread_bp, l.spread_chg_1d_bp, l.vendor_dispersion_bp, l.mod_duration,
       l.eff_duration, l.convexity, l.dv01, l.krd_2y, l.krd_5y, l.krd_10y, l.krd_20y, l.krd_30y, l.spread_duration, l.cs01,
       l.jtd, l.expected_loss_pct, l.wal, l.pnl_carry, l.pnl_rates, l.pnl_spread, l.pnl_total_mtd, l.worst_case_price, l.stress_loss_mv
FROM w CROSS JOIN latest l;
ALTER TABLE core.m_subset ADD PRIMARY KEY (as_of_date, position_id);

-- 3. The scenario grid (100 prices) stored as a float4[] per position per session, vs recomputing (0 bytes).
CREATE TABLE core.m_scn AS
SELECT w.d AS as_of_date, l.position_id,
       ARRAY[l.scn_rm200_sm100, l.scn_rm200_sm50, l.scn_rm200_sm25, l.scn_rm200_sp0, l.scn_rm200_sp25, l.scn_rm200_sp50, l.scn_rm200_sp100, l.scn_rm200_sp200, l.scn_rm200_sp300, l.scn_rm200_sp500,
             l.scn_rm100_sm100, l.scn_rm100_sm50, l.scn_rm100_sm25, l.scn_rm100_sp0, l.scn_rm100_sp25, l.scn_rm100_sp50, l.scn_rm100_sp100, l.scn_rm100_sp200, l.scn_rm100_sp300, l.scn_rm100_sp500,
             l.scn_rm50_sm100, l.scn_rm50_sm50, l.scn_rm50_sm25, l.scn_rm50_sp0, l.scn_rm50_sp25, l.scn_rm50_sp50, l.scn_rm50_sp100, l.scn_rm50_sp200, l.scn_rm50_sp300, l.scn_rm50_sp500,
             l.scn_rm25_sm100, l.scn_rm25_sm50, l.scn_rm25_sm25, l.scn_rm25_sp0, l.scn_rm25_sp25, l.scn_rm25_sp50, l.scn_rm25_sp100, l.scn_rm25_sp200, l.scn_rm25_sp300, l.scn_rm25_sp500,
             l.scn_rp0_sm100, l.scn_rp0_sm50, l.scn_rp0_sm25, l.scn_rp0_sp0, l.scn_rp0_sp25, l.scn_rp0_sp50, l.scn_rp0_sp100, l.scn_rp0_sp200, l.scn_rp0_sp300, l.scn_rp0_sp500,
             l.scn_rp25_sm100, l.scn_rp25_sm50, l.scn_rp25_sm25, l.scn_rp25_sp0, l.scn_rp25_sp25, l.scn_rp25_sp50, l.scn_rp25_sp100, l.scn_rp25_sp200, l.scn_rp25_sp300, l.scn_rp25_sp500,
             l.scn_rp50_sm100, l.scn_rp50_sm50, l.scn_rp50_sm25, l.scn_rp50_sp0, l.scn_rp50_sp25, l.scn_rp50_sp50, l.scn_rp50_sp100, l.scn_rp50_sp200, l.scn_rp50_sp300, l.scn_rp50_sp500,
             l.scn_rp100_sm100, l.scn_rp100_sm50, l.scn_rp100_sm25, l.scn_rp100_sp0, l.scn_rp100_sp25, l.scn_rp100_sp50, l.scn_rp100_sp100, l.scn_rp100_sp200, l.scn_rp100_sp300, l.scn_rp100_sp500,
             l.scn_rp200_sm100, l.scn_rp200_sm50, l.scn_rp200_sm25, l.scn_rp200_sp0, l.scn_rp200_sp25, l.scn_rp200_sp50, l.scn_rp200_sp100, l.scn_rp200_sp200, l.scn_rp200_sp300, l.scn_rp200_sp500,
             l.scn_rp300_sm100, l.scn_rp300_sm50, l.scn_rp300_sm25, l.scn_rp300_sp0, l.scn_rp300_sp25, l.scn_rp300_sp50, l.scn_rp300_sp100, l.scn_rp300_sp200, l.scn_rp300_sp300, l.scn_rp300_sp500]::float4[] AS scn
FROM w CROSS JOIN latest l;
ALTER TABLE core.m_scn ADD PRIMARY KEY (as_of_date, position_id);

-- 4. One extra WIDE date, double (as stored today) and with every double column as float4.
-- The double version is the snapshot itself: its two dates, with every index, halved.
-- One CREATE TABLE AS with every double column cast (an ALTER per column would rewrite the table each time).
DO $$
BEGIN
  EXECUTE (SELECT 'CREATE TABLE core.m_wide4 AS SELECT ' ||
                  string_agg(CASE WHEN data_type = 'double precision' THEN format('%I::real AS %I', column_name, column_name)
                                  ELSE format('%I', column_name) END, ', ' ORDER BY ordinal_position) ||
                  ' FROM core.position_snapshot WHERE as_of_date = (SELECT max(as_of_date) FROM core.position_snapshot)'
           FROM information_schema.columns WHERE table_schema = 'core' AND table_name = 'position_snapshot');
END $$;
ALTER TABLE core.m_wide4 ADD PRIMARY KEY (as_of_date, position_id);
CREATE INDEX ON core.m_wide4 (as_of_date, portfolio_id) INCLUDE (position_id);

ANALYZE;
CREATE TEMP TABLE sz AS
SELECT (SELECT count(*) FROM w) AS sessions,
       (SELECT count(*) FROM w) - 2 AS extra,
       :db0::bigint AS db_bytes;

\echo '== option sizes (MB) at scale 1.0; per-session = table / sessions; steady = DB + added; peak = steady + 274 + window'
WITH t(option, rel, added_expr) AS (VALUES
  ('narrow window as stored by #630 (reuse, chosen)', 'core.m_narrow', 'reuse'),
  ('narrow + yield double', 'core.m_narrow_yield8', 'delta'),
  ('narrow + yield float4', 'core.m_narrow_yield4', 'delta'),
  ('narrow + yield, accrued, OAS, Z-spread', 'core.m_narrow_yac', 'delta'),
  ('per-bond price/spread/yield, double', 'core.m_bond8', 'new'),
  ('per-bond price/spread/yield, float4', 'core.m_bond4', 'new'),
  ('column subset (Risk preset numerics), double', 'core.m_subset', 'new'),
  ('scenario grid as float4[100]', 'core.m_scn', 'new'),
  ('wide snapshot per extra session, double (snapshot / 2)', 'core.position_snapshot', 'wide2'),
  ('wide snapshot per extra session, float4', 'core.m_wide4', 'wide'))
SELECT t.option,
       round(pg_total_relation_size(t.rel::regclass) / 1048576.0, 1) AS table_mb,
       round(CASE t.added_expr
         WHEN 'reuse' THEN 0
         WHEN 'delta' THEN (pg_total_relation_size(t.rel::regclass) - pg_relation_size('core.m_narrow') - pg_relation_size('core.m_narrow_pkey')) / 1048576.0
         WHEN 'new' THEN pg_total_relation_size(t.rel::regclass) / 1048576.0
         WHEN 'wide2' THEN pg_total_relation_size(t.rel::regclass) / 2 * sz.extra / 1048576.0
         ELSE pg_total_relation_size(t.rel::regclass) * sz.extra / 1048576.0 END, 1) AS added_mb,
       round(sz.db_bytes / 1048576.0 + CASE t.added_expr
         WHEN 'reuse' THEN 0
         WHEN 'delta' THEN (pg_total_relation_size(t.rel::regclass) - pg_relation_size('core.m_narrow') - pg_relation_size('core.m_narrow_pkey')) / 1048576.0
         WHEN 'new' THEN pg_total_relation_size(t.rel::regclass) / 1048576.0
         WHEN 'wide2' THEN pg_total_relation_size(t.rel::regclass) / 2 * sz.extra / 1048576.0
         ELSE pg_total_relation_size(t.rel::regclass) * sz.extra / 1048576.0 END, 0) AS steady_db_mb
FROM t, sz;

\echo '== access path for one historical session (20,001 rows of the narrow window)'
SELECT 'btree (as_of_date)' AS index, round(pg_relation_size('core.m_narrow_date') / 1048576.0, 1) AS mb
UNION ALL SELECT 'brin (as_of_date)', round(pg_relation_size('core.m_narrow_brin') / 1048576.0, 3);
SELECT sessions, extra, round(db_bytes / 1048576.0) AS db_mb FROM sz;

ROLLBACK;
