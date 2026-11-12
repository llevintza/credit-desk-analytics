#!/usr/bin/env bash
# #648 (ADR-0034 §5, §C): what app.sign_in_event adds to the database at its peak, on the real migrated schema. On a
# throwaway local Postgres 17 container (trust auth, nothing persisted) it applies the EF migrations up to the one before
# SignInEvents, seeds scale 1.0 (SEED=42, as-of 2026-10-06), applies SignInEvents, then fills the table to its peak: the
# 20,000-row cap plus the 2,000-row early-purge trigger (22,000 rows over 90 days, 60 accounts, a 10% tail of unknown
# identifiers, 2,000 addresses, the measured mix of ADR-0034 §C). It reports pg_database_size at each step.
# Never Neon or production.
# Usage: perf/signin-event-cap.sh [port]   (default 55434)
set -euo pipefail

# The pinned image from deploy/ci-images/postgres/Dockerfile, the one copy Dependabot bumps (ADR-0032).
IMAGE=$(awk '/^FROM /{print $2; exit}' "$(dirname "$0")/../deploy/ci-images/postgres/Dockerfile")
NAME=signin-event-cap-bench
PORT=${1:-55434}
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
  round(pg_total_relation_size('app.sign_in_event') / 1048576.0, 2) AS sign_in_event_mb"

trap 'docker rm -f "$NAME" >/dev/null 2>&1' EXIT
cd "$ROOT"
dotnet tool restore >/dev/null
dotnet build -c Release src/Desk.Seeder >/dev/null
docker rm -f "$NAME" >/dev/null 2>&1 || true
docker run -d --name "$NAME" -p "127.0.0.1:$PORT:5432" -e POSTGRES_HOST_AUTH_METHOD=trust -e POSTGRES_DB=desk "$IMAGE" >/dev/null
wait_ready

# The migration just before SignInEvents: main's schema before #648.
PREVIOUS=$(ls src/Desk.Data/App/Migrations | grep -E '^[0-9]{14}_[A-Za-z]+\.cs$' | sort | grep -B1 '_SignInEvents\.cs$' | head -1 | sed 's/\.cs$//')
dotnet ef database update "$PREVIOUS" --project src/Desk.Data --startup-project src/Desk.Data >/dev/null

echo "===== seed scale 1.0, SEED=42, as-of 2026-10-06 (schema at $PREVIOUS, main before #648)"
dotnet run -c Release --no-build --project src/Desk.Seeder -- --if-changed --scale 1.0 --as-of 2026-10-06 \
  | grep -E 'SEED_PEAK_EST_MB|DB_SIZE_MB|ELAPSED_S'
sql "VACUUM (ANALYZE)"
sql "SELECT round(pg_database_size('desk') / 1048576.0, 2) AS db_mb_before"

dotnet ef database update --project src/Desk.Data --startup-project src/Desk.Data >/dev/null
echo "===== SignInEvents applied, table empty"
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
