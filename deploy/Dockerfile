# syntax=docker/dockerfile:1.7
# Multi-stage: Angular build -> .NET publish (SPA copied into wwwroot) -> slim runtime (README §13.2).

FROM node:22-alpine@sha256:0e1754758c2df4cfa3e68d59e2e1b7374bb7fd9ea6328eaaacf15cc934af8202 AS web
WORKDIR /web
COPY web/package.json web/package-lock.json ./
RUN npm ci --no-audit --no-fund
COPY web/ ./
RUN npm run build

FROM mcr.microsoft.com/dotnet/sdk:10.0@sha256:fe0fd4e93bd2fbb47c883b7a6369e5c8d3db8bf01cdc5981f6ee35fbdf3ff4fb AS api
WORKDIR /src
COPY global.json Directory.Build.props CreditDesk.slnx ./
COPY src/Desk.Api/Desk.Api.csproj src/Desk.Api/
COPY src/Desk.Data/Desk.Data.csproj src/Desk.Data/
RUN dotnet restore src/Desk.Api/Desk.Api.csproj
COPY src/ src/
RUN dotnet publish src/Desk.Api/Desk.Api.csproj -c Release -o /out --no-restore \
 && rm -rf /out/wwwroot
COPY --from=web /web/dist/web/browser /out/wwwroot

FROM mcr.microsoft.com/dotnet/aspnet:10.0@sha256:bfd912c83295ce66d4b706ebb8541b9f14259b0e76fbb88b2751f58ce2399d2e AS runtime
WORKDIR /app
COPY --from=api /out ./
COPY deploy/start.sh ./start.sh
# Local builds can stamp a version; on Render, start.sh falls back to RENDER_GIT_COMMIT.
ARG APP_VERSION=dev
ENV APP_VERSION=${APP_VERSION} \
    DOTNET_CLI_TELEMETRY_OPTOUT=1 \
    ASPNETCORE_ENVIRONMENT=Production
USER $APP_UID
EXPOSE 8080
ENTRYPOINT ["sh", "./start.sh"]
