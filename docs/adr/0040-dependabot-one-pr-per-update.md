# ADR-0040: One Dependabot PR per update: Central Package Management plus family groups

- **Status:** Proposed
- **Date:** 2026-12-03
- **Phase / PR:** [workflows] follow-up (#745): CPM migration (PR A) and `.github/dependabot.yml` groups (PR B)

## Context

Dependabot split single dependency updates into several PRs (#745):

- Testcontainers.PostgreSql 4.16.0 → 4.17.0 came as five PRs: #721 ("multi", all four test projects), then #725–#728 (one per project). 4.15.0 → 4.16.0 did the same in October (#388, then #389–#391).
- Npgsql 10.0.4 and the EF provider 10.0.4 came separately (#736, #737). #737 fails alone with NU1605, because Desk.Seeder still pins Npgsql 10.0.3. Npgsql.OpenTelemetry 11.0.0 (#738), a major, came too, because the ignore list holds back Npgsql majors but not this package.
- vitest and `@vitest/coverage-v8` are peer-locked, but each bump came as two PRs (5 pairs since October).
- Desk.Mcp drifted to 10.0.13 while every other project was on 10.0.15, and #621 caught it up a day after the group PR #616.

**Cause 1: N copies of one version.** There is no Central Package Management. Versions sit in 5 src csprojs, 4 test csprojs and `tests/Directory.Build.props`. On `directory: /`, Dependabot's NuGet updater reports one dependency entry per project file. #721's commit metadata lists `Testcontainers.PostgreSql` four times, which is why its branch is `…/multi-<hash>`.

**Cause 2: a multi PR does not survive a refresh.** Dependabot rebases open PRs when `main` moves under them ([managing PRs](https://docs.github.com/en/code-security/dependabot/working-with-dependabot/managing-pull-requests-for-dependency-updates)). In both incidents a NuGet PR merged (#387 at 17:34Z on 10-15; #718/#705 at 22:25Z/22:45Z on 11-20), the multi PR's refresh never finished (#721 still reads "Dependabot is rebasing this PR"), and Dependabot opened one PR per project file within minutes (#389–#391 at 17:37Z; #725–#728 at 22:49Z). Grouped NuGet PRs were never split this way: #387, #594 and #616 each updated 6–8 project files in one PR.

**Cause 3: related packages are ungrouped.** "Any outdated dependencies that do not match a rule are updated in individual pull requests" ([options reference, `groups`](https://docs.github.com/en/code-security/dependabot/working-with-dependabot/dependabot-options-reference#groups)).

`group-by: dependency-name` ([monorepo grouping](https://docs.github.com/en/code-security/dependabot/dependabot-version-updates/optimizing-pr-creation-version-updates#grouping-updates-across-directories-in-a-monorepo)) groups one dependency across the directories in `directories:`. It doesn't apply here: our split is across project files inside one `directory: /`, and listing every project directory would add jobs, not remove PRs.

## Options considered

1. **(a) More groups in `.github/dependabot.yml`:** `npgsql` (Npgsql, Npgsql.\*), `opentelemetry`, `testcontainers` (NuGet) and `vitest` (vitest, @vitest/\*, `/web`). Plus an ignore rule for Npgsql.OpenTelemetry majors.
2. **(a+) Option (a) plus a catch-all minor+patch group per ecosystem directory.** Only majors would come individually.
3. **(b) Central Package Management:** `Directory.Packages.props` at the root holds every `PackageVersion` once, and projects reference packages without a `Version`. Transitive pinning stays off.
4. **(c) Both (a) and (b).**

## Evaluation

The script `perf/dependabot-pr-count.mjs` replays every Dependabot PR. Under the proposed configuration, updates of one group or package, in one ecosystem directory, in one weekly run, become one PR, and updates a proposed ignore rule matches become none. The input snapshot is committed as `perf/evidence/dependabot-prs-2026-12-03.json`, from `gh pr list --repo llevintza/credit-desk-analytics --state all --author app/dependabot --limit 200 --json number,title,headRefName,createdAt,state,files`. The "proposed" column assumes (c): CPM makes a NuGet package one dependency entry, and the groups bundle the families. Each option alone would get:

| Last 6 weeks (since 2026-10-22) | actual | (a) groups only | (b) CPM only | (c) both | (a+) catch-all |
|---|---:|---:|---:|---:|---:|
| Testcontainers 4.17.0 | 5 | 1 if the group refresh holds (cause 2 is fixed only for grouped PRs) | 1 | 1 | 1 |
| Npgsql + EF provider 10.0.4 | 2 | 1 | 2 | 1 | 1 |
| Npgsql.OpenTelemetry 11 | 1 | 0 (ignore) | 0 (ignore) | 0 | 0 |
| vitest pairs (3 weeks) | 6 | 3 | 6 | 3 | 3 |
| dotnet-platform + Desk.Mcp drift (#616, #621) | 2 | 2 (drift remains) | 1 | 1 | 1 |
| **All Dependabot PRs** | **63** | | | **53** | **30** |
| Version drift between projects | possible | possible | impossible | impossible | impossible |
| Files touched | — | `dependabot.yml` | props + 9 csprojs + `tests/Directory.Build.props` + `deploy/Dockerfile` | both | both |

(a+) wins on raw count, but one bad patch would block every other update in that ecosystem for the week. The review gate would then review a week of unrelated changes as one diff, and a revert would take all of them back. We don't take it.

**How to reproduce** (Node 26, no network; the snapshot is in the repo):

```
$ node perf/dependabot-pr-count.mjs perf/evidence/dependabot-prs-2026-12-03.json --since 2026-10-22
Dependabot PRs opened since 2026-10-22: 63 (snapshot perf/evidence/dependabot-prs-2026-12-03.json)

Updates that cost more than one PR (week, ecosystem, group or package: actual PRs -> proposed):
  npm/web 2026-11-09 vitest                     2 -> 1   #613 #615
  npm/web 2026-11-23 vitest                     2 -> 1   #732 #733
  npm/web 2026-11-30 vitest                     2 -> 1   #741 #743
  nuget 2026-11-09 dotnet-platform              2 -> 1   #616 #621
  nuget 2026-11-16 testcontainers               5 -> 1   #721 #725 #726 #727 #728
  nuget 2026-11-23 npgsql                       2 -> 1   #736 #737

Held back by a proposed ignore rule (major): #738

Per ecosystem directory        actual  proposed  +catch-all
  docker                            6         6           6
  docker_compose                    1         1           1
  github_actions                    8         8           8
  npm/e2e                           3         3           3
  npm/web                          27        24           7
  nuget                            18        11           5
  total                            63        53          30
```

Over the full history (108 PRs since 2026-10-07; run without `--since`), the result is 108 → 83. That count includes the October angular and dotnet-platform splits, which #384's groups already fixed.

**The CPM migration changes no resolved version.** `dotnet list CreditDesk.slnx package --include-transitive --format json` is identical before (origin/main `0168297`) and after. So is every `project.assets.json`: 15 projects, 799 package and direct-reference entries in every target graph.

**Not run:** a Dependabot CLI dry run. The CLI isn't installed here, and the Docker daemon wasn't running. The replay is the evidence, and the first weekly run after both PRs merge is the live check.

## Decision

Option (c):

- Central Package Management: `Directory.Packages.props` holds every NuGet version once, with `ManagePackageVersionsCentrally` on and transitive pinning off. No `VersionOverride`.
- `.github/dependabot.yml` adds the `npgsql`, `opentelemetry` and `testcontainers` NuGet groups after `dotnet-platform` (first match wins) and a `vitest` group in `/web`.
- One new ignore rule: Npgsql.OpenTelemetry majors. Its major tracks Npgsql's, and Npgsql's tracks EF Core's.
- Every existing group, ignore rule and reason stays. Majors still come only through their own deliberate PRs: the platform and Npgsql majors are ignored, and any other major still arrives in its own family's PR.
- No catch-all group.

## Consequences

- One NuGet update is one line in `Directory.Packages.props` and one PR, and projects can't drift apart (no more #621-style catch-up PRs or NU1605 downgrades).
- Adding a package now means a `PackageVersion` in `Directory.Packages.props` plus a version-less `PackageReference`. A `Version` on a `PackageReference` fails restore (NU1008), so drift can't creep back in.
- `deploy/Dockerfile` copies `Directory.Packages.props` before `dotnet restore`. Any future Dockerfile that restores must too.
- After the CPM PR merges, open NuGet PRs (#720, #735, and any of the superseded ones still open) conflict. Dependabot recreates them against `Directory.Packages.props`.
- Risk: the docs don't name `Directory.Packages.props` explicitly; the NuGet updater supports CPM. If the first NuGet PR after the merge doesn't edit `Directory.Packages.props`, NuGet updates have stopped rather than split. Revisit then. The fallback is option (a) alone, which keeps the groups.
- Revisit the catch-all if weekly PR volume becomes the bottleneck rather than review isolation.
