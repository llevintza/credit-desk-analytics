-- ADR-0034 (#646): bytes per 1,000 sign-in events for the proposed app.sign_in_event table.
-- Run by perf/signin-event-size.sh against a throwaway local Postgres (never Neon or production).
-- 100,000 synthetic events over 90 days: 60 accounts, a tail of unknown identifiers, 2,000 client addresses.
CREATE SCHEMA IF NOT EXISTS app;
DROP TABLE IF EXISTS app.sign_in_event;
CREATE TABLE app.sign_in_event (
    id           bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    at           timestamptz NOT NULL,
    subject_key  bigint      NOT NULL,  -- 64-bit truncated HMAC of the user id, or of the normalised identifier
    address_key  bigint      NOT NULL,  -- 64-bit truncated HMAC of the resolved client address
    outcome      smallint    NOT NULL,  -- success, wrong_password, unknown_account, locked_out, rate_limited
    known        boolean     NOT NULL,  -- the identifier matched an account
    country      char(2),               -- ISO 3166-1 alpha-2, null when unknown
    ua_family    varchar(32)            -- e.g. 'Chrome/macOS'
);
CREATE INDEX ix_sign_in_event_subject_at ON app.sign_in_event (subject_key, at);
CREATE INDEX ix_sign_in_event_address_at ON app.sign_in_event (address_key, at);
CREATE INDEX ix_sign_in_event_at ON app.sign_in_event (at);

INSERT INTO app.sign_in_event (at, subject_key, address_key, outcome, known, country, ua_family)
SELECT now() - interval '90 days' + (g * interval '90 days' / 100000),
       CASE WHEN g % 10 = 0 THEN (hashtextextended('unknown-' || (g % 5000), 1))
            ELSE hashtextextended('user-' || (g % 60), 1) END,
       hashtextextended('addr-' || (g % 2000), 2),
       (CASE WHEN g % 10 = 0 THEN 2 WHEN g % 7 = 0 THEN 1 WHEN g % 97 = 0 THEN 3 ELSE 0 END)::smallint,
       g % 10 <> 0,
       (ARRAY['US','GB','DE','FR','CA', NULL])[1 + g % 6],
       (ARRAY['Chrome/macOS','Chrome/Windows','Firefox/Linux','Safari/iOS','Edge/Windows','Other/Other'])[1 + g % 6]
FROM generate_series(1, 100000) AS g;
VACUUM ANALYZE app.sign_in_event;

SELECT 'rows' AS what, count(*)::text AS value FROM app.sign_in_event
UNION ALL SELECT 'heap_bytes', pg_relation_size('app.sign_in_event')::text
UNION ALL SELECT 'indexes_bytes', pg_indexes_size('app.sign_in_event')::text
UNION ALL SELECT 'total_bytes', pg_total_relation_size('app.sign_in_event')::text
UNION ALL SELECT 'bytes_per_1000_events', (pg_total_relation_size('app.sign_in_event') / 100)::text
UNION ALL SELECT 'avg_tuple_bytes', avg(pg_column_size(t.*))::numeric(6,1)::text FROM app.sign_in_event t;

SELECT indexrelid::regclass AS index, pg_relation_size(indexrelid) AS bytes
FROM pg_index WHERE indrelid = 'app.sign_in_event'::regclass ORDER BY 1;

-- app.access_alert (ADR-0034 Decision 6), bounded by ACCESS_ALERT_MAX_ROWS: 2,000 alerts, a mix of subject and address keys.
DROP TABLE IF EXISTS app.access_alert;
CREATE TABLE app.access_alert (
    id               bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    at               timestamptz NOT NULL,   -- first seen
    last_at          timestamptz NOT NULL,   -- last repeat inside the window
    kind             smallint    NOT NULL,   -- H1..H4
    subject_key      bigint,
    address_key      bigint,
    hits             integer     NOT NULL,
    detail           jsonb       NOT NULL,   -- counts and countries only
    acknowledged_at  timestamptz
);
CREATE INDEX ix_access_alert_open ON app.access_alert (kind, subject_key, address_key) WHERE acknowledged_at IS NULL;
CREATE INDEX ix_access_alert_at ON app.access_alert (at);

INSERT INTO app.access_alert (at, last_at, kind, subject_key, address_key, hits, detail, acknowledged_at)
SELECT now() - (g * interval '1 hour'), now() - (g * interval '1 hour') + interval '10 minutes',
       (1 + g % 4)::smallint,
       CASE WHEN g % 4 = 1 THEN NULL ELSE hashtextextended('user-' || g, 1) END,
       CASE WHEN g % 4 = 1 THEN hashtextextended('addr-' || g, 2) END,
       5 + g % 20,
       jsonb_build_object('failures', 5 + g % 20, 'accounts', 1 + g % 3, 'countries', jsonb_build_array('US', 'DE')),
       CASE WHEN g % 3 = 0 THEN now() END
FROM generate_series(1, 2000) AS g;
VACUUM ANALYZE app.access_alert;

SELECT 'alert_rows' AS what, count(*)::text AS value FROM app.access_alert
UNION ALL SELECT 'alert_total_bytes', pg_total_relation_size('app.access_alert')::text
UNION ALL SELECT 'alert_bytes_per_row', (pg_total_relation_size('app.access_alert') / 2000)::text;
