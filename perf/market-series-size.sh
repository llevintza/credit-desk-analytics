#!/usr/bin/env bash
# #545 (ADR-0030): measures what the market series schema adds to the database. On a throwaway local Postgres 17
# container (trust auth, nothing persisted) it applies the EF migrations up to the one before MarketSeriesSchema, then
# the rest, and reports pg_database_size and the three new tables' empty sizes; then seeds scale 1.0 (SEED_PEAK_EST_MB,
# DB_SIZE_MB), and fills the series tables with a synthetic two-year window (30 series x 504 sessions, 400 runs) to show
# their size at the ADR-0030 D9 retention. Never Neon or production.
# Usage: perf/market-series-size.sh [port]   (default 55433)
set -euo pipefail

# The pinned image from deploy/ci-images/postgres/Dockerfile, the one copy Dependabot bumps (ADR-0032).
IMAGE=$(awk '/^FROM /{print $2; exit}' "$(dirname "$0")/../deploy/ci-images/postgres/Dockerfile")
NAME=market-series-size-bench
PORT=${1:-55433}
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
  pg_total_relation_size('market.public_series') AS public_series_bytes,
  pg_total_relation_size('market.series_catalog') AS series_catalog_bytes,
  pg_total_relation_size('app.ingest_run') AS ingest_run_bytes"

trap 'docker rm -f "$NAME" >/dev/null 2>&1' EXIT
cd "$ROOT"
dotnet tool restore >/dev/null
dotnet build -c Release src/Desk.Seeder >/dev/null
docker rm -f "$NAME" >/dev/null 2>&1 || true
docker run -d --name "$NAME" -p "127.0.0.1:$PORT:5432" -e POSTGRES_HOST_AUTH_METHOD=trust -e POSTGRES_DB=desk "$IMAGE" >/dev/null
wait_ready

# The migration just before MarketSeriesSchema: main's schema before #545.
PREVIOUS=$(ls src/Desk.Data/App/Migrations | grep -E '^[0-9]{14}_[A-Za-z]+\.cs$' | sort | grep -B1 '_MarketSeriesSchema\.cs$' | head -1 | sed 's/\.cs$//')
dotnet ef database update "$PREVIOUS" --project src/Desk.Data --startup-project src/Desk.Data >/dev/null
echo "===== schema at $PREVIOUS (main before #545)"
sql "SELECT round(pg_database_size('desk') / 1048576.0, 2) AS db_mb"
dotnet ef database update --project src/Desk.Data --startup-project src/Desk.Data >/dev/null
echo "===== schema with MarketSeriesSchema, tables empty"
sql "$SIZES"

echo "===== seed scale 1.0, SEED=42, as-of 2026-10-06"
dotnet run -c Release --no-build --project src/Desk.Seeder -- --if-changed --scale 1.0 --as-of 2026-10-06 \
  | grep -E 'SEED_PEAK_EST_MB|DB_SIZE_MB|ELAPSED_S'

echo "===== 30 series x 504 sessions, 400 ingest runs (synthetic values, bench-only series ids)"
sql "INSERT INTO market.series_catalog (series_id, source, description, unit, attribution, licence, terms_url, terms_checked_on)
     SELECT 'bench-' || g, 'bench-source', 'a benchmark series', 'percent', 'Source: bench', 'bench', 'https://example.org/terms', '2026-11-11'
     FROM generate_series(1, 30) g;
     INSERT INTO market.public_series (series_id, as_of_date, value, source, fetched_at)
     SELECT 'bench-' || s, d::date, 4 + random(), 'bench-source', d + interval '1 day'
     FROM generate_series(1, 30) s,
          (SELECT d FROM generate_series('2024-11-11'::timestamptz, '2026-11-10', interval '1 day') d
           WHERE extract(isodow FROM d) < 6 ORDER BY d DESC LIMIT 504) days;
     INSERT INTO app.ingest_run (started_at, finished_at, as_of_date, status, rows_by_table, db_size_mb, git_sha)
     SELECT now() - g * interval '1 day', now() - g * interval '1 day' + interval '2 minutes', current_date - g, 'succeeded',
            '{\"market.public_series\": 30, \"core.position_snapshot\": 20001}', 330.0, repeat('a', 40)
     FROM generate_series(1, 400) g;"
sql "VACUUM (ANALYZE)"
sql "SELECT (SELECT count(*) FROM market.public_series) AS series_rows, (SELECT count(*) FROM app.ingest_run) AS runs"
sql "$SIZES"
