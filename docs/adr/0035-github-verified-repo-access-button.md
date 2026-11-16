# ADR-0035: One GitHub button, labelled from a GitHub App check of the visitor's repo access

- **Status:** Proposed
- **Date:** 2026-11-15
- **Phase / PR:** `llevintza/add_repo_access_button` (ad-hoc; not a §15 phase)

## Context

The source repo is private. A "View on GitHub" link on the public login page (and in the shell) 404s for anyone who is not a collaborator. Visitors who should review the code need a path to request collaborator access by opening a GitHub issue in a public intake repo. The forces:

- A third-party page can't read github.com's cookies, and GitHub denies framing its sign-in pages, so the first render can't know who is signed in to GitHub.
- An OAuth App would need the `repo` scope to see a private repo. A GitHub App with **Metadata: read**, installed only on the private repo, answers the same question with a user-to-server token and no `repo` scope.
- The front end may be on GitHub Pages while the API is on Render (ADR-0024), so the answer can't ride in a third-party cookie between them.
- This must not be confused with [ADR-0029](0029-demo-access-requests.md) demo **app** accounts ("Request a demo account" / admin Access requests).
- Local mode must need no App and no secret. Render's free API sleeps when idle.

This design ports [instrument-price-dashboard ADR 0026](https://github.com/llevintza/instrument-price-dashboard/blob/main/docs/adr/0026-github-verified-repo-access-button.md).

## Options considered

1. **Plain link always to the private repo.** Collaborators get the right place; everyone else gets GitHub's 404.
2. **Plain link always to the intake form.** Collaborators are told to request access they already have.
3. **App-side flag on `/api/me`.** Anonymous visitors on the login page have no flag; the flag drifts from GitHub.
4. **GitHub App OAuth check (this ADR).** One pill; label and destination come from a live Metadata-read check.

## Evaluation

| Criterion | Plain repo link | Plain intake link | `/me` flag | GitHub App check |
|---|---|---|---|---|
| Correct label for collaborators | yes | no | drifts | yes (after one consent) |
| Correct path for outsiders | no (404) | yes | no (anonymous) | yes |
| Privilege of the check | none | none | none | Metadata: read only |
| Local / secret-free default | yes | yes | yes | yes (flag off) |
| Confusion with ADR-0029 | low if labelled | high if "Request access" | high | low (every label says "GitHub") |

No payload or latency budget is affected: the check is top-level navigation on click, not a grid call. Cold-start cost on Render is accepted; the badge fires one `/health` warm-up per page load when the check is on.

## Decision

1. **A public GitHub App ("CDA repo access") with Metadata: read**, installed only on `llevintza/credit-desk-analytics`, answers whether the visitor can see the private repo via `GET /repos/{owner}/{repo}` (200 vs 404). The App must be **public** so non-owner accounts can see the consent screen.
2. **Two anonymous routes**, mapped only when `GitHubAccess:Enabled=true` (off by default): `GET /api/repo-access/github/start` and `/callback`. Top-level navigation only (no CORS). Allowlisted `return` URLs; HttpOnly Secure SameSite=Lax state cookie (`desk_gh_state`); answer in the URL fragment; user token revoked after the check.
3. **Four states** (`collaborator`, `requested`, `invited`, `none`) plus `unknown`. Labels always include "GitHub". Collaborators open the repo directly; every other click re-checks. The front end remembers the answer in `localStorage` for 7 days as a label hint only.
4. **Intake is a separate public repo** (`llevintza/credit-desk-analytics-access`), content mirrored from `tools/access-intake/`. The app never creates issues or invites collaborators. Grants are owner-approved (manual until `REPO_ACCESS_TOKEN` exists; then the intake workflow).
5. **SPA build defines:** `DESK_REPO_URL`, `DESK_REPO_ACCESS_REQUEST_URL`, `DESK_GITHUB_ACCESS_ENABLED` (with a non-empty request URL). Without both enable flags, the badge is a plain repo link.
6. **Placement:** login footer and shell topbar.

## Consequences

- Owner creates the App, the intake repo, and Render / Pages settings ([`docs/runbooks/access-intake.md`](../runbooks/access-intake.md)). Flags stay off in this PR.
- One new secret (`GitHubAccess__ClientSecret`) lives only in Render.
- Enabling the Pages check later needs a `[workflows]` change to pass the build defines (or equivalent), separate from this feature PR.
- `localStorage` holds the visitor's GitHub login; "Not @login?" clears it.
- ADR-0029 demo access is unchanged and remains the only in-app account request path.
- **Cost: a grant gives write, not read.** While the repo belongs to a personal account, GitHub ignores `permission=pull`, and every collaborator gets push. A reviewer can push a branch or open a same-repo PR with an edited workflow. A run there can use every environment secret whose deployment-branch policy allows that branch. The `main` ruleset guards merges, not those runs. So two settings are preconditions of the first grant, on both the manual and the workflow path ([runbook, Before any grant](../runbooks/access-intake.md#before-any-grant-both-paths)):
  - `production` deploys from `main` only, with a required reviewer.
  - Leo records an explicit decision on the spend-capped `claude-review` key: accept the capped exposure, require approval of each run, or remove the key for the review period.
  Agents can't read or change environment settings, so Leo makes this risk call and verifies these settings.
- Alternatives to that cost, not taken now: move the repo to an organization, where `pull` means read-only; or offer read-only review through a fork or an archive instead of collaborator access.
