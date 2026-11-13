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

