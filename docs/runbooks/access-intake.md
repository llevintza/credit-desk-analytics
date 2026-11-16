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

### Before any grant (both paths)

This check is a precondition for the manual path and for the workflow's `grant` run alike. While `credit-desk-analytics` belongs to a personal account, GitHub ignores `permission=pull`, and **every collaborator gets push**. With push, a collaborator can push a branch, or open a same-repo PR, carrying a workflow they edited. A run on that branch can use every environment secret whose deployment-branch policy allows that branch. The `main` ruleset doesn't stop this: it guards merges, not runs.

Agents can't read the environment settings (the API read is denied to them), so Leo checks these by hand in **Settings → Environments** and **Settings → Secrets and variables → Actions**. Do it before the first grant, and again after any change to environments or secrets:

1. **No repository-level secrets.** The Repository secrets list is empty. Deploy and database secrets live only in the `production` environment, and the Claude key lives only in `claude-review`.
2. **`production` is unreachable from other branches.** Deployment branches and tags: *Selected branches and tags*, with `main` only. Required reviewers: you. A workflow on a collaborator's branch that names `environment: production` then fails before it gets a secret.
3. **`claude-review` is a decision, not a default.** `claude-review.yml` uses it on PR branches by design, so limiting it to `main` would also stop the normal review. A collaborator's PR could edit that workflow and spend the key up to its cap. Pick one before granting, and note it in the request issue:
   - accept the capped exposure for the review period;
   - add yourself as a required reviewer on `claude-review`, which means approving every review run while a collaborator has access;
   - remove or rotate the key until the review ends.

   If none of these is acceptable, don't grant.
4. **Write down the check.** Comment on the request issue with the date and the result (no secret values) before you grant or approve the `grant` run.

If any item fails, fix the setting first, or decline. Never grant and fix later.

### Granting

**Until `REPO_ACCESS_TOKEN` exists**, grants are manual:

1. Do the check above.
2. Check the requester.
3. Add them as a collaborator on the private repo: Settings → Collaborators → Add people.
4. Close their issue with `status:granted`. Until they accept GitHub's invitation, and for at most 7 days after the issue closed (GitHub's invitation lifetime), the site's button offers them **Accept GitHub invitation**. After that an unaccepted, declined or expired invitation, or a collaborator you removed, reads as no access, and the button sends them to the request form again. A collaborator you remove within those 7 days still sees **Accept GitHub invitation** until the window ends: with only their token, the API can't tell a pending invitation from a removed collaborator.

To decline a request, add `status:declined`. The `decline` job comments and closes the issue, and it needs no token.

**Once the token exists**, do the check above first, then add `status:approved` and approve the waiting `grant` run under the intake repo's Actions (the `repo-access` environment). The job invites the author, comments, labels `status:granted` and closes the issue.

Either way, remove the collaborator when the review is over.

## How the workflow decides

`.github/workflows/access-request.yml`. Both jobs skip unless the label was added by the approver (`APPROVER_LOGIN`) to an open `access-request` issue. `grant` reads the requester's login from the event, never from the issue text, and calls `PUT /repos/{TARGET_REPO}/collaborators/{author}` with `permission=pull`. Before inviting, `grant` re-reads the issue. If the owner closed it or removed `status:approved` while the run waited, the request is stale, and the job stops with no grant and no comment. Any other failure, including an error while re-reading the issue, comments on the issue and leaves it open with `status:approved`, so the run can be repeated. Repeating it for someone who is already a collaborator changes nothing.

While the private repo belongs to a personal account, GitHub ignores `permission=pull` and gives every collaborator push access. The `main` ruleset still accepts changes only through reviewed PRs.

## Owner setup (intake)

Everything except the token is scripted, and the script never touches a secret:

```bash
GH_TOKEN="$(gh auth token --user llevintza)" scripts/access-intake-setup.sh
```

Then, by hand:

1. **Create the token.** GitHub → Settings → Developer settings → Fine-grained tokens → Generate.
   - Resource owner: the owner of `TARGET_REPO`.
   - Repository access: only `TARGET_REPO`.
   - Permissions: **Administration: read and write** (Metadata: read comes with it), and nothing else.
   - Set an expiry, and rotate the token.
2. **Store it** as the environment secret, from a prompt so it stays out of shell history: `gh secret set REPO_ACCESS_TOKEN --env repo-access -R llevintza/credit-desk-analytics-access`. Never store it as a repository secret.
3. **Check the environment** (Settings → Environments → `repo-access`): you are the required reviewer, and only `main` can deploy.

## Dry run

1. From a test GitHub account, open the form and submit it. The issue gets `access-request` and `status:pending`.
2. As the owner, add `status:approved`. The `grant` run waits for review; approve it under Actions.
3. Check the result: invitation email, issue comment + `status:granted` + closed, run log shows no token.
4. Revoke: `gh api -X DELETE repos/llevintza/credit-desk-analytics/collaborators/<login>`, or cancel a pending invitation in Settings → Collaborators.
5. Open a second request and add `status:declined`. It's commented on and closed, and no environment approval is asked for.

## The GitHub access check (ADR-0035)

Turn the flags on only after the intake form works (manual grants are enough at first).

- **The App:** "CDA repo access" (`cda-repo-access`), owned by `llevintza`.
  - Repository permission: **Metadata: read** only. No webhook.
  - Installed only on `llevintza/credit-desk-analytics`.
  - Callback: `https://<Render APP_URL origin>/api/repo-access/github/callback` (exact match with `GitHubAccess__CallbackUrl`).
  - **The App must be public.** A private App's authorize page is visible only to the App's owner; everyone else gets a 404 that looks like the private repo's.
  - The App's private key isn't used. Delete the downloaded `.pem` right away.
- **Render** (dashboard; secret only in Render):
  - `GitHubAccess__Enabled=true`
  - `GitHubAccess__ClientId`
  - `GitHubAccess__ClientSecret` (Leo enters it; lives only in Render)
  - `GitHubAccess__CallbackUrl`
  - `GitHubAccess__Repository=llevintza/credit-desk-analytics`
  - `GitHubAccess__IntakeRepository=llevintza/credit-desk-analytics-access`
  - `GitHubAccess__ReturnUrls__0=https://llevintza.github.io/credit-desk-analytics/`
  - `GitHubAccess__ReturnUrls__1=<Render SPA origin with trailing slash, if used>`
- **Pages / SPA build defines** (after changing either, redeploy Pages):
  - `DESK_GITHUB_ACCESS_ENABLED=true`
  - `DESK_REPO_ACCESS_REQUEST_URL` = the intake form URL
  - `DESK_REPO_URL=https://github.com/llevintza/credit-desk-analytics`

To check it works, use an incognito window signed in to a GitHub account that isn't a collaborator. Clicking **View on GitHub** should show the "CDA repo access" consent screen, then the request form. On the site, the button should now say **Request GitHub repo access**.

**Not** the in-app "Request a demo account" flow ([ADR-0029](../adr/0029-demo-access-requests.md)): that creates a time-limited app login. This flow only asks for GitHub collaborator access to the source repo.
