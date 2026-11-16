# Runbook: repo access (intake repo, grants and the GitHub access check)

Owner notes for the public intake repo [`llevintza/credit-desk-analytics-access`](https://github.com/llevintza/credit-desk-analytics-access) and the GitHub access check behind the site's button ([ADR-0035](../adr/0035-github-verified-repo-access-button.md)). The public intake repo carries only what a requester needs; this runbook and `scripts/access-intake-setup.sh` stay in the private repo.

## What lives where

- `tools/access-intake/` is the exact content of the public intake repo: the requester README, the issue form and the workflow. Change it here through a PR, then mirror it to the intake repo and check every file is byte-identical. Never edit the intake repo directly.
- **Mirroring is a PR too.** After the PR here merges, copy `tools/access-intake/` onto a branch of the intake repo, open a PR there, and check its files are byte-identical with `main` here. Prefer squash so the history stays linear.
- `scripts/access-intake-setup.sh` configures the intake repo. It stays in this private repo.
- This runbook holds the owner steps.

## Create the intake repo (once)

```bash
gh repo create llevintza/credit-desk-analytics-access --public --description "Access requests for the private credit-desk-analytics repo"
# Copy tools/access-intake/ onto a branch, open a PR, merge.
GH_TOKEN="$(gh auth token --user llevintza)" scripts/access-intake-setup.sh
```

## Daily work: handling a request

A request is an issue in the intake repo with `access-request` and `status:pending`. The form assigns it to `llevintza`, so GitHub notifies you of each new request. Watching the repo (Watch → All Activity) also works, but isn't needed.

