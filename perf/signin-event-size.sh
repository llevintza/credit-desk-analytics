#!/usr/bin/env bash
# ADR-0034 (#646): measure app.sign_in_event bytes per 1,000 events in a throwaway local Postgres.
# Local only: starts the ADR-0032 pinned image with trust auth (no password), runs perf/signin-event-size.sql, removes it.
# Never point this at Neon or production.
set -euo pipefail
here="$(cd "$(dirname "$0")" && pwd)"
image="$(sed -n 's/^FROM //p' "$here/../deploy/ci-images/postgres/Dockerfile")"
name="signin-size-$$"
docker run -d --rm --name "$name" -e POSTGRES_HOST_AUTH_METHOD=trust "$image" >/dev/null
trap 'docker rm -f "$name" >/dev/null 2>&1 || true' EXIT
for _ in $(seq 1 60); do
  docker exec "$name" pg_isready -U postgres -q && break
  sleep 1
done
sleep 2
docker exec -i "$name" psql -U postgres -v ON_ERROR_STOP=1 -q -A -F ' ' -t < "$here/signin-event-size.sql"
