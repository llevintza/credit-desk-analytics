#!/usr/bin/env bash
# #649 (ADR-0034 §5, §6, §C): what app.sign_in_event and app.access_alert add to the database with both at their peaks,
# on the real migrated schema. On a throwaway local Postgres 17 container (trust auth, nothing persisted) it applies
# every EF migration, seeds scale 1.0 (SEED=42, as-of 2026-10-06), measures with both tables empty, fills
# app.sign_in_event to its 22,000-row peak (the #648 mix), then app.access_alert to its hard cap ACCESS_ALERT_MAX_ROWS
# (2,000: the evaluator trims at once after each new alert, so the cap is also the peak), with the kind mix a spray
# makes (mostly address alerts) and detail objects of the sizes the evaluator writes. It reports pg_database_size and
# both tables' total size at each step. Never Neon or production.
# Usage: perf/access-alert-cap.sh [port]   (default 55435)
set -euo pipefail

# The pinned image from deploy/ci-images/postgres/Dockerfile, the one copy Dependabot bumps (ADR-0032).
IMAGE=$(awk '/^FROM /{print $2; exit}' "$(dirname "$0")/../deploy/ci-images/postgres/Dockerfile")
NAME=access-alert-cap-bench
PORT=${1:-55435}
ROOT=$(cd "$(dirname "$0")/.." && pwd)
export DATABASE_URL="Host=localhost;Port=$PORT;Username=postgres;Database=desk"

wait_ready() {
  # The image's first start runs a temporary server for initdb scripts; wait until that one is gone.
  for _ in $(seq 1 60); do
    if docker logs "$NAME" 2>&1 | grep -q "PostgreSQL init process complete" && docker exec "$NAME" pg_isready -U postgres -q; then
      return 0
    fi
    sleep 1
  done
  echo "postgres did not become ready" >&2
  return 1
}

sql() { docker exec "$NAME" psql -U postgres -d desk -X -q -P footer=off -c "$1"; }

SIZES="SELECT round(pg_database_size('desk') / 1048576.0, 2) AS db_mb,
  (SELECT count(*) FROM app.sign_in_event) AS sign_in_rows,
  round(pg_total_relation_size('app.sign_in_event') / 1048576.0, 2) AS sign_in_event_mb,
  (SELECT count(*) FROM app.access_alert) AS alert_rows,
  round(pg_total_relation_size('app.access_alert') / 1048576.0, 3) AS access_alert_mb,
  pg_total_relation_size('app.access_alert') AS access_alert_bytes"

trap 'docker rm -f "$NAME" >/dev/null 2>&1' EXIT
cd "$ROOT"
dotnet tool restore >/dev/null
dotnet build -c Release src/Desk.Seeder >/dev/null
docker rm -f "$NAME" >/dev/null 2>&1 || true
docker run -d --name "$NAME" -p "127.0.0.1:$PORT:5432" -e POSTGRES_HOST_AUTH_METHOD=trust -e POSTGRES_DB=desk "$IMAGE" >/dev/null
wait_ready

dotnet ef database update --project src/Desk.Data --startup-project src/Desk.Data >/dev/null

echo "===== seed scale 1.0, SEED=42, as-of 2026-10-06"
dotnet run -c Release --no-build --project src/Desk.Seeder -- --if-changed --scale 1.0 --as-of 2026-10-06 \
  | grep -E 'SEED_PEAK_EST_MB|DB_SIZE_MB|ELAPSED_S'
sql "VACUUM (ANALYZE)"
echo "===== seeded, both tables empty (what main plus these migrations hold before any sign-in)"
sql "$SIZES"

echo "===== app.sign_in_event at its peak: 22,000 rows (cap 20,000 + early-purge trigger 2,000)"
sql "INSERT INTO app.sign_in_event (at, subject_key, address_key, outcome, known, country, ua_family)
     SELECT now() - interval '90 days' + (g * interval '90 days' / 22000),
            CASE WHEN g % 10 = 0 THEN hashtextextended('unknown-' || (g % 5000), 1) ELSE hashtextextended('user-' || (g % 60), 1) END,
            hashtextextended('addr-' || (g % 2000), 2),
            (CASE WHEN g % 10 = 0 THEN 2 WHEN g % 7 = 0 THEN 1 WHEN g % 97 = 0 THEN 3 ELSE 0 END)::smallint,
            g % 10 <> 0,
            (ARRAY['US','GB','DE','FR','CA', NULL])[1 + g % 6],
            (ARRAY['Chrome/macOS','Chrome/Windows','Firefox/Linux','Safari/iOS','Edge/Windows','Other/Other'])[1 + g % 6]
     FROM generate_series(1, 22000) AS g"
sql "VACUUM (ANALYZE)"
sql "$SIZES"

echo "===== app.access_alert at its cap: 2,000 rows (70% address, 20% account, 5% places, 5% new browser; 1 in 3 acknowledged)"
sql "INSERT INTO app.access_alert (at, last_at, kind, subject_key, address_key, hits, detail, acknowledged_at)
     SELECT now() - interval '90 days' + (g * interval '90 days' / 2000),
            now() - interval '90 days' + (g * interval '90 days' / 2000) + interval '10 minutes',
            k,
            CASE WHEN k = 2 THEN NULL ELSE hashtextextended('subject-' || g, 3) END,
            CASE WHEN k = 2 THEN hashtextextended('addr-' || g, 4) ELSE NULL END,
            1 + g % 40,
            (CASE k
               WHEN 1 THEN '{\"failures\":12,\"windowMinutes\":15}'
               WHEN 2 THEN '{\"failures\":120,\"subjects\":14,\"windowMinutes\":60}'
               WHEN 3 THEN '{\"countries\":[\"DE\",\"GB\",\"US\"],\"addresses\":6,\"windowHours\":12}'
               ELSE '{\"new\":[\"Firefox/Linux\"],\"known\":2}' END)::jsonb,
            CASE WHEN g % 3 = 0 THEN now() ELSE NULL END
     FROM (SELECT g, (CASE WHEN g % 20 < 14 THEN 2 WHEN g % 20 < 18 THEN 1 WHEN g % 20 = 18 THEN 3 ELSE 4 END)::smallint AS k
           FROM generate_series(1, 2000) AS g) AS s"
sql "VACUUM (ANALYZE)"
sql "$SIZES"
