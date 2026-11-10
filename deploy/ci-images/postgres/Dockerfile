# The one Postgres pin (ADR-0032). Dependabot's `docker` ecosystem bumps this FROM line; nothing else holds
# the digest. docker-compose.yml builds from this directory, the CI `api` job and perf scripts read this line,
# and the Testcontainers fixtures read it through tests/Shared/PostgresImage.cs. `ci-image-pins.test.mjs`
# fails on a second copy anywhere in the repository.
FROM postgres:17-alpine@sha256:3540c0362c809df084ffac0ae69fe794515f9de92692f02178bcdce0ef0302ac
