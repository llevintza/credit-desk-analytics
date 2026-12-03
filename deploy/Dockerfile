# syntax=docker/dockerfile:1.7
# Multi-stage: Angular build -> .NET publish (SPA copied into wwwroot) -> slim runtime (README §13.2).

# The node pin, once (ADR-0032): the web build and the geoip download both start from it.
FROM node:22-alpine@sha256:0e1754758c2df4cfa3e68d59e2e1b7374bb7fd9ea6328eaaacf15cc934af8202 AS node-base

FROM node-base AS web
WORKDIR /web
COPY web/package.json web/package-lock.json ./
RUN npm ci --no-audit --no-fund
COPY web/ ./
RUN npm run build

FROM mcr.microsoft.com/dotnet/sdk:10.0@sha256:fe0fd4e93bd2fbb47c883b7a6369e5c8d3db8bf01cdc5981f6ee35fbdf3ff4fb AS api
WORKDIR /src
# Directory.Packages.props holds every NuGet version (Central Package Management, ADR-0040): restore needs it.
COPY global.json Directory.Build.props Directory.Packages.props CreditDesk.slnx ./
COPY src/Desk.Api/Desk.Api.csproj src/Desk.Api/
COPY src/Desk.Data/Desk.Data.csproj src/Desk.Data/
RUN dotnet restore src/Desk.Api/Desk.Api.csproj
COPY src/ src/
RUN dotnet publish src/Desk.Api/Desk.Api.csproj -c Release -o /out --no-restore \
 && rm -rf /out/wwwroot
COPY --from=web /web/dist/web/browser /out/wwwroot

# DB-IP "IP to Country Lite" (CC BY 4.0) for sign-in countries (ADR-0034 §7, #658). Off unless the build arg
# GEOIP_COUNTRY_DB=dbip: render.yaml sets it (Render passes service env vars as build args), so CI, compose and local
# builds never contact DB-IP. The pin (month and SHA-256 of the .gz) is deploy/geoip/dbip-country-lite.sha256.
# Availability is fail-soft: DB-IP keeps only the current and previous month, so a pin left too long 404s and the
# image builds WITHOUT the file, with a warning (the app then records null countries). Integrity is fail-closed: a
# checksum mismatch fails the build. sha256sum runs here, not ADD --checksum, because the classic builder ignores that
# flag. Nothing from this stage but /geoip reaches the runtime image.
FROM node-base AS geoip
ARG GEOIP_COUNTRY_DB=skip
WORKDIR /pin
COPY deploy/geoip/download.mjs deploy/geoip/dbip-country-lite.sha256 deploy/geoip/NOTICE.in ./
RUN set -eu; mkdir -p /geoip; \
    if [ "$GEOIP_COUNTRY_DB" != "dbip" ]; then \
      echo "GeoIP: skipped (GEOIP_COUNTRY_DB=$GEOIP_COUNTRY_DB); the image has no country file."; exit 0; \
    fi; \
    file=$(awk 'NR == 1 { print $2 }' dbip-country-lite.sha256); \
    month=$(echo "$file" | sed -n 's/^dbip-country-lite-\([0-9]\{4\}-[0-9]\{2\}\)\.mmdb\.gz$/\1/p'); \
    if [ -z "$month" ]; then echo "GeoIP: dbip-country-lite.sha256 does not name a dbip-country-lite-YYYY-MM.mmdb.gz file." >&2; exit 1; fi; \
    node download.mjs "https://download.db-ip.com/free/$file" "$file"; \
    if [ ! -f "$file" ]; then \
      echo "WARNING: GeoIP: the pinned DB-IP release $month is not available; building WITHOUT the country file (countries stay null). Bump deploy/geoip/dbip-country-lite.sha256 to the current month (README §13.2, #650)." >&2; \
      exit 0; \
    fi; \
    if ! sha256sum -c dbip-country-lite.sha256; then \
      echo "GeoIP: checksum mismatch, build stopped. The downloaded file is: $(sha256sum "$file")" >&2; exit 1; \
    fi; \
    gunzip -c "$file" > /geoip/dbip-country-lite.mmdb; \
    sed "s/@MONTH@/$month/g" NOTICE.in > /geoip/NOTICE; \
    chmod 0644 /geoip/dbip-country-lite.mmdb /geoip/NOTICE; \
    echo "GeoIP: DB-IP $month verified and unpacked ($(wc -c < /geoip/dbip-country-lite.mmdb) bytes)."

FROM mcr.microsoft.com/dotnet/aspnet:10.0@sha256:bfd912c83295ce66d4b706ebb8541b9f14259b0e76fbb88b2751f58ce2399d2e AS runtime
WORKDIR /app
COPY --from=api /out ./
# Empty unless built with GEOIP_COUNTRY_DB=dbip; start.sh sets GEOIP_COUNTRY_DB_PATH only when the file is here.
COPY --from=geoip /geoip/ ./geoip/
COPY deploy/start.sh ./start.sh
# Local builds can stamp a version; on Render, start.sh falls back to RENDER_GIT_COMMIT.
ARG APP_VERSION=dev
ENV APP_VERSION=${APP_VERSION} \
    DOTNET_CLI_TELEMETRY_OPTOUT=1 \
    ASPNETCORE_ENVIRONMENT=Production
USER $APP_UID
EXPOSE 8080
ENTRYPOINT ["sh", "./start.sh"]
