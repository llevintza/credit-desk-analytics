# The one Postgres pin (ADR-0032). Dependabot's `docker` ecosystem bumps this FROM line; nothing else holds
# the digest. docker-compose.yml builds from this directory, the CI `api` job and perf scripts read this line,
# and the Testcontainers fixtures read it through tests/Shared/PostgresImage.cs. `ci-image-pins.test.mjs`
# fails on a second copy anywhere in the repository.
FROM postgres:17-alpine@sha256:f9cf3e1f0066f0eb0c48707d864f0ac5941e9ff454a072077d97a4d278d07d73
