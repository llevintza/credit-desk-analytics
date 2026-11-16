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

**Until `REPO_ACCESS_TOKEN` exists**, grants are manual:

0. **Before any grant on a personal-account target repo**, confirm there are no repository-level deploy secrets on `credit-desk-analytics` (they belong in the `production` environment), and that open PR branches are contained. A personal-account collaborator gets **push**; `main` still accepts changes only through reviewed PRs.
1. Check the requester.
2. Add them as a collaborator on the private repo: Settings → Collaborators → Add people.
3. Close their issue with `status:granted`. Until they accept GitHub's invitation, the site's button offers them **Accept GitHub invitation**.

To decline a request, add `status:declined`. The `decline` job comments and closes the issue, and it needs no token.

**Once the token exists**, add `status:approved`, then approve the waiting `grant` run under the intake repo's Actions (the `repo-access` environment). The job invites the author, comments, labels `status:granted` and closes the issue.

Either way, remove the collaborator when the review is over.

## How the workflow decides

`.github/workflows/access-request.yml`. Both jobs skip unless the label was added by the approver (`APPROVER_LOGIN`) to an open `access-request` issue. `grant` reads the requester's login from the event, never from the issue text, and calls `PUT /repos/{TARGET_REPO}/collaborators/{author}` with `permission=pull`. Before inviting, `grant` re-reads the issue. If the owner closed it or removed `status:approved` while the run waited, the request is stale, and the job stops with no grant and no comment. Any other failure, including an error while re-reading the issue, comments on the issue and leaves it open with `status:approved`, so the run can be repeated. Repeating it for someone who is already a collaborator changes nothing.

While the private repo belongs to a personal account, GitHub ignores `permission=pull` and gives every collaborator push access. The `main` ruleset still accepts changes only through reviewed PRs.

## Owner setup (intake)

Everything except the token is scripted, and the script never touches a secret:

