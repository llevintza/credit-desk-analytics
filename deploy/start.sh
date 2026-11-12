#!/usr/bin/env sh
# Starts the app only. Migrations and seeding run in GitHub Actions before the deploy
# (README §14.2), so a free-tier cold start never runs DDL.
set -e

# Fail with a message that names the variable, instead of a connection error at the first query.
if [ -z "${DATABASE_URL:-}" ] && [ -z "${ConnectionStrings__App:-}" ]; then
  echo "ERROR: DATABASE_URL is not set. Set it on the service before deploying." >&2
  exit 1
fi

# /health reports this; the deploy pipeline waits until it equals the merged commit.
if [ "${APP_VERSION:-dev}" = "dev" ] && [ -n "${RENDER_GIT_COMMIT:-}" ]; then
  export APP_VERSION="$RENDER_GIT_COMMIT"
fi

# The DB-IP country file is in the image only when it was built with GEOIP_COUNTRY_DB=dbip (#658). Point the app at it
# unless the variable is already set; without it, sign-in countries are null (ADR-0034 §7).
# The file sits next to this script (/app/geoip/ in the image).
geoip_db="$(cd "$(dirname "$0")" && pwd)/geoip/dbip-country-lite.mmdb"
if [ -z "${GEOIP_COUNTRY_DB_PATH:-}" ] && [ -f "$geoip_db" ]; then
  export GEOIP_COUNTRY_DB_PATH="$geoip_db"
fi

# Render assigns PORT; locally the image listens on 8080.
export ASPNETCORE_HTTP_PORTS="${PORT:-8080}"

exec dotnet Desk.Api.dll
