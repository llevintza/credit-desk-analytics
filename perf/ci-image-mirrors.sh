#!/usr/bin/env bash
# ADR-0025 (#332): check that each CI image digest resolves on the registry CI pulls it from instead
# of Docker Hub, and print the per-platform manifests behind a tag so two registries can be compared.
# Reads manifests only (`docker manifest inspect`); pulls nothing. Run from a workstation:
#   bash perf/ci-image-mirrors.sh
set -uo pipefail

# Every digest comes from the pin files Dependabot bumps (ADR-0032), never a copy in this script.
root=$(cd "$(dirname "$0")/.." && pwd)
pin() { awk '/^FROM /{print $2; exit}' "$root/$1"; }
digest() { local r; r=$(pin "$1"); echo "${r#*@}"; }
tag() { local r; r=$(pin "$1"); echo "${r%@*}"; }

gitleaks=$(digest deploy/ci-images/gitleaks/Dockerfile)
k6=$(digest deploy/ci-images/k6/Dockerfile)
postgres=$(digest deploy/ci-images/postgres/Dockerfile)
refs=(
  "ghcr.io/gitleaks/gitleaks@$gitleaks"
  "ghcr.io/grafana/k6@$k6"
  "mirror.gcr.io/rhysd/actionlint@$(digest deploy/ci-images/actionlint/Dockerfile)"
  "mirror.gcr.io/koalaman/shellcheck@$(digest deploy/ci-images/shellcheck/Dockerfile)"
  "mirror.gcr.io/library/postgres@$postgres"
  "mirror.gcr.io/library/node@$(digest deploy/Dockerfile)"
)
# Candidates ADR-0025 rejected because they lack these digests: expected MISS, reported, never fail.
rejected=(
  "ghcr.io/rhysd/actionlint@$(digest deploy/ci-images/actionlint/Dockerfile)"
  "ghcr.io/koalaman/shellcheck@$(digest deploy/ci-images/shellcheck/Dockerfile)"
  "public.ecr.aws/docker/library/postgres@$postgres"
)
tags=(
  "$(tag deploy/ci-images/gitleaks/Dockerfile)"
  "zricethezav/gitleaks@$gitleaks"
  "$(tag deploy/ci-images/k6/Dockerfile)"
  "grafana/k6@$k6"
)

rc=0
for r in "${refs[@]}"; do
  if docker manifest inspect "$r" >/dev/null 2>&1; then echo "OK   $r"; else echo "MISS $r"; rc=1; fi
done
echo
for r in "${rejected[@]}"; do
  if docker manifest inspect "$r" >/dev/null 2>&1; then echo "now OK (rejected candidate) $r"; else echo "MISS $r (rejected candidate)"; fi
done
echo
for t in "${tags[@]}"; do
  printf '%s\n  ' "$t"
  docker manifest inspect -v "$t" 2>/dev/null | grep -o '"Ref": "[^"]*@sha256:[0-9a-f]*' | sed 's/.*@sha256://' | cut -c1-8 | sort | tr '\n' ' '
  echo
done
exit "$rc"
