# ADR-0032: One copy of each image pin, bumped by one grouped Dependabot PR

- **Status:** Proposed
- **Date:** 2026-11-09
- **Phase / PR:** [workflows] follow-up (#597, #590)

## Context

Dependabot PR #597 bumped `postgres:17-alpine` to a new digest in `docker-compose.yml` and failed `gate-tests`. The CI image-pin check (`ci-image-pins.test.mjs`, #255) found that the `api` job's `services:` image in `ci.yml` still had the old digest. Copilot's suggested fix, "update the workflow's pin to match", was right about the failing check but incomplete. The same digest was also hard-coded in six Testcontainers literals across four test files and three perf scripts, which no check covered. Those copies would have drifted silently. #590 (k6) failed the same way: Dependabot bumps `deploy/ci-images/k6/Dockerfile`, and the `docker run` literal in `ci.yml` stays put. The node bump in #589 had already left a stale node digest in `perf/ci-image-mirrors.sh`.

The cause is structural. Dependabot rewrites only the files of its own ecosystem: Dockerfile `FROM` lines (`docker`) and compose `image:` lines (`docker-compose`). It never edits a workflow `services:` image, a `docker run` argument, a C# string or a shell variable. Groups don't help either: a `groups:` entry only bundles one ecosystem's updates, and a cross-ecosystem bundle still edits only the files each ecosystem owns. So no Dependabot setting can produce a consistent PR while copies live in files Dependabot doesn't edit.

Every image digest on `main` @ `b6cf17c` (`git grep -cE '@sha256:[0-9a-f]{64}'`):

| Where | Copies |
|---|---:|
| Pin Dockerfiles (`deploy/Dockerfile`, `deploy/ci-images/*/Dockerfile`) | 7 |
| `docker-compose.yml` (postgres) | 1 |
| Workflows (`ci.yml` 6, `claude-review.yml` 1, `gitleaks.yml` 1) | 8 |
| Testcontainers literals in `tests/` | 6 |
| Perf scripts (`ci-image-mirrors.sh` 11, three retention/usage scripts 1 each) | 14 |
| Agent docs (`pr-ready` skill, security guideline) | 2 |
| **Total** | **39 in 19 files** |

## Options considered

1. **Hand-sync each Dependabot PR.** Keep the copies and extend the check to every one of them. Every image bump then fails until someone edits the other files on Dependabot's branch.
2. **Multi-ecosystem group (docker + docker-compose).** One PR a week, but it still edits only Dockerfiles and compose, so the workflow, test and script copies still fail. The docs also don't say whether a multi-ecosystem entry keeps its `ignore` rules, and the node and postgres major-version ignores depend on them.
3. **One copy per image, read everywhere else; one `docker` group.** Each digest lives only in a `FROM` line Dependabot bumps. Everything else reads that line at run time. Postgres gets its own `deploy/ci-images/postgres/Dockerfile`, so every image is in the `docker` ecosystem and one ordinary `groups:` entry bundles them.

## Evaluation

| Criterion | 1. Hand-sync | 2. Multi-ecosystem group | 3. Single source + one group |
|---|---|---|---|
| Digest copies in the repository | 39 in 19 files | 39 in 19 files | **8 in 6 files** (one per image; `deploy/Dockerfile` holds 3) |
| Dependabot PR green without a human edit | no | no | **yes** (simulated below) |
| PRs per week for images | up to 6 | 1 | 1 |
| Relies on documented, settled Dependabot features | yes | partly (no word on `ignore`) | yes |
| Drift caught by `gate-tests` | the copies the check knows about | same | **any** digest outside a pin file; any postgres image literal in code |

**How to reproduce:**

```
$ git grep -cE '@sha256:[0-9a-f]{64}' origin/main | wc -l     # files holding a digest on main
      19
$ git grep -cE '@sha256:[0-9a-f]{64}'                          # this branch
deploy/Dockerfile:3
deploy/ci-images/actionlint/Dockerfile:1
deploy/ci-images/gitleaks/Dockerfile:1
deploy/ci-images/k6/Dockerfile:1
deploy/ci-images/postgres/Dockerfile:1
deploy/ci-images/shellcheck/Dockerfile:1
```

A Dependabot-shaped bump (the postgres and k6 `FROM` digests changed, nothing else) passes `node --test .github/scripts/ci-image-pins.test.mjs` (12/12) and `workflow-hardening.test.mjs` (20/20). On `main`, the same change fails, as #597 and #590 did. `bash perf/ci-image-mirrors.sh` now reads every ref from the pin files, and all six resolve. The new postgres digest `266d3c25…` is on `mirror.gcr.io`.

## Decision

Option 3.

- **Pins:** `deploy/Dockerfile` and `deploy/ci-images/<name>/Dockerfile` (gitleaks, actionlint, shellcheck, k6, and the new postgres) hold the only digests.
- **Workflows:** each reads its image with `<name>_image=$(awk '/^FROM /{print $2; exit}' deploy/ci-images/<name>/Dockerfile)`. `claude-review.yml` reads the base checkout's copy, so a PR can't pick the scanner that checks its own output; with no base pin file, that step fails closed.
- **`api` job:** Postgres starts in a step after the `docker-hub-mirror` action, not as a `services:` container. That also brings its pull under the mirror (ADR-0025).
- **Compose and tests:** `docker-compose.yml` builds `deploy/ci-images/postgres`. The Testcontainers fixtures use `tests/Shared/PostgresImage.cs`, which `tests/Directory.Build.props` links into every test project. The perf scripts and agent docs read or build the pin file.
- **Dependabot:** one `docker` entry covers all six directories, with a single `container-images` group (`patterns: ["*"]`) and the node and postgres major-version ignores. The `docker-compose` ecosystem entry is gone, since compose holds no pin.
- **Check:** `ci-image-pins.test.mjs` fails on any of these:
  - a digest in any tracked file other than a pin Dockerfile
  - a postgres image literal in code
  - a compose `image:` line
  - a workflow image that is a literal, a `services:`/`container:` image, or a variable not read from a pin file
  - a pin without a digest
  - a ci-images directory without a Dependabot entry

## Consequences

- Each Dependabot image PR is complete on its own, and all images arrive in one PR a week. #597 and #590 are superseded: this PR carries #597's postgres digest, and the next grouped run carries #590's k6 digest.
- Local `docker compose up` builds the postgres image: a FROM-only build that adds a tag, no layers.
- A `services:` container can't read a file, so future jobs that need a database start it in a step (as `api` now does). The check enforces this.
- The dotnet/sdk + dotnet/aspnet pair still lands together, now inside the wider group. One broken image in the group blocks the others for that week; split the group if that happens often.
- Revisit if Dependabot learns to update workflow `services:` images or arbitrary text references.
