-- ADR-0033: which dates a seeded database covers, and that none of them is an NYSE closure.
-- Local stack only (compose or a throwaway container), never Neon or production:
--   psql "$DATABASE_URL" -f perf/seed-as-of-dates.sql
SELECT 'snapshot dates' AS check, string_agg(DISTINCT as_of_date::text, ', ') AS value FROM core.position_snapshot
UNION ALL SELECT 'rate_curve last (sessions)', max(as_of_date)::text || ' (' || count(DISTINCT as_of_date) || ')' FROM market.rate_curve
UNION ALL SELECT 'rate_curve sessions since 2026-10-06', count(DISTINCT as_of_date)::text FROM market.rate_curve WHERE as_of_date >= '2026-10-06'
UNION ALL SELECT 'vendor_mark range (sessions)', min(as_of_date) || ' .. ' || max(as_of_date) || ' (' || count(DISTINCT as_of_date) || ')' FROM pricing.vendor_mark
UNION ALL SELECT 'last trade (New York date)', max((trade_ts AT TIME ZONE 'America/New_York')::date)::text FROM core.trade
UNION ALL SELECT 'trades on 2025-11-27 or 2025-01-09 (want 0)', count(*)::text FROM core.trade
    WHERE (trade_ts AT TIME ZONE 'America/New_York')::date IN ('2025-11-27', '2025-01-09')
UNION ALL SELECT 'last fund flow', max(flow_date)::text FROM core.fund_flow
UNION ALL SELECT 'fund flows on a weekend (want 0)', count(*)::text FROM core.fund_flow WHERE extract(isodow FROM flow_date) IN (6, 7)
UNION ALL SELECT 'fund flows on 2025-11-27 or 2025-12-25 (want 0)', count(*)::text FROM core.fund_flow WHERE flow_date IN ('2025-11-27', '2025-12-25')
UNION ALL SELECT 'last_trade_date on a weekend (want 0)', count(*)::text FROM core.position_snapshot WHERE extract(isodow FROM last_trade_date) IN (6, 7);
-- Month-ends stay calendar month-ends on purpose: core.position_history, core.fund_performance and
-- surveillance.deal_remit are keyed by the calendar month-end (ADR-0033).
