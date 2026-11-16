# ADR-0036: Target architecture: Vertical Slice + DDD + CQRS, plain DI handlers (no mediator), ArchUnitNET enforcement

- **Status:** Proposed
- **Date:** 2026-11-16
- **Phase / PR:** epic #691, story #692 (`docs/692-adr-0036-vsa-ddd-cqrs`)

## Context

Today a feature is split by layer. `src/Desk.Api/<Area>` holds the endpoints (71 `.cs` files, 7.8k lines) and `src/Desk.Data/<Area>` holds the SQL, EF and repositories (85 files, 16.8k lines, about 12k of them migrations). To follow one use case, for example "submit an access request", you open `Desk.Api/AccessRequests`, `Desk.Data/App`, `Desk.Data/Auth` and `Program.cs`. Leo (2026-11-15, epic #691) wants Vertical Slice Architecture with DDD and CQRS as the standing pattern for this and every future .NET product, under the `Levisoft.<Product>.<Component>` root namespace.

Constraints this ADR must respect:

- **Behaviour does not move with the files.** Every rule in epic #691's "Rules that do not change" list survives: the SQL whitelist, ADR-0021 entitlements and `EntitlementArchitectureTests`, OpenAPI metadata (ADR-0019), `CancellationToken`, `decimal` money, no DDL at start-up, rate limits, cache-first reads, the free tiers, the review gate and coverage.
- **Free tiers.** One Render free instance and one Neon Free project (1 GB, seed cap ~700 MB). There is no second database or broker.
- **Other callers of the read handlers.** `Desk.Mcp` local-DB mode runs the API's own read endpoints in-process on the TestHost (ADR-0031 amendment, #558), so it goes through the HTTP pipeline. Hosted services (audit and retention purges, access alerts) call data code directly.
- **The coverlet filter is `[Desk.*]*`** (root `AGENTS.md`, `ci.yml`), so a `Levisoft.*` assembly would silently drop out of coverage. The rename has to widen the filter first.

This ADR decides points 1–7 of #692. It is docs plus two measurements. Nothing under `src/` changes here.

## Decision table

| # | Question | Decision | Section |
|---|---|---|---|
| 1 | Solution layout | Baseline with **one `Levisoft.CreditDesk.Features` project** (bounded contexts are folders), plus a `Levisoft.CreditDesk.Migrations` project that nothing references, so references point one way. One project per context was measured and rejected: clean build +54%, no-op +66%, an incremental gain of 0.16–0.34 s within run-to-run noise | [§1](#1-solution-layout) |
| 2 | CQRS split | Commands: one EF Core aggregate, one `SaveChanges`, domain events dispatched in-process after the save. Queries: Dapper or `AsNoTracking` projections to DTOs; `GridSqlBuilder` stays the read side. **No separate read database or tables** | [§2](#2-cqrs-split) |
| 3 | Mediator | **(a) none: plain handler classes from DI, called by the endpoint.** Cross-cutting concerns become endpoint filters, a parameter binder and the DbContext. (b) the MIT source-generated mediator is the named fallback. (c) Wolverine and (d) MediatR are rejected | [§3](#3-mediator) |
| 4 | Enforcement | **ArchUnitNET** (`TngTech.ArchUnitNET.xUnitV3`), in a new `Levisoft.CreditDesk.Architecture.Tests` project. `EntitlementArchitectureTests` and its allowlist are kept and extended | [§4](#4-enforcement) |
| 5 | Carried-over rules | Each rule has a named home and a test or review check | [§5](#5-where-each-carried-over-rule-lives) |
| 6 | Conventions and scaffold | Naming, one public type per file, `internal` by default, plus the `levisoft-slice` `dotnet new` item template (in this PR under `templates/vsa-slice/`) | [§6](#6-conventions-and-scaffold) |
| 7 | Migration plan | `[workflows]` coverage-filter widening PR → #693 rename → `[workflows]` rules PR → #694 AccessRequests pilot plus the architecture tests → #695 one PR per context. Each step lists the governed files it touches | [§7](#7-migration-plan) |

---

## 1. Solution layout

### Options considered

1. **Horizontal (today):** `Desk.Api` (endpoints) → `Desk.Data` (everything else). The control.
2. **Baseline from #692, one Features project:**
   ```
   src/
     Levisoft.CreditDesk.Api/             host only: Program.cs, composition, middleware, auth wiring, health, limits
     Levisoft.CreditDesk.Features/        the slices; one folder per bounded context
       <Context>/
         Domain/                          aggregates, value objects, domain events, invariants (no EF/Dapper/ASP.NET/Npgsql)
         Contracts/                       the context's published read interfaces and DTOs (the only cross-context surface)
         Persistence/                     IEntityTypeConfiguration<T> for this context's aggregates
         <UseCase>/                       <UseCase>.Endpoint.cs / .Command.cs | .Query.cs / .Handler.cs / .Validator.cs / .Response.cs
         <Context>Module.cs               Add<Context>(IServiceCollection), Map<Context>(IEndpointRouteBuilder)
     Levisoft.CreditDesk.SharedKernel/    Result<T>/Error, Money, Entity/AggregateRoot, IDomainEvent, PortfolioScope, policy names
     Levisoft.CreditDesk.Infrastructure/  DeskDbContext (no DbSet of a context aggregate; see "EF model and migrations"),
                                          the system-table entities (Identity, data-protection keys, seed metadata, column catalog,
                                          ingest runs), Dapper connection factory, GridSqlBuilder + column catalog,
                                          entitlement providers + MetaCache, domain-event dispatcher, OpenTelemetry setup (ADR-0037)
     Levisoft.CreditDesk.Migrations/      the migrations, the model snapshot and the IDesignTimeDbContextFactory; built only into
                                          the EF bundle, referenced by no project
     Levisoft.CreditDesk.Seeder/ .UserAdmin/ .Mcp/
   tests/  mirror the slice paths (Levisoft.CreditDesk.Features.Tests/<Context>/<UseCase>/…), plus Architecture.Tests
   ```
3. **One project per bounded context:** `Levisoft.CreditDesk.Features.<Context>` × 14, each referencing Infrastructure and the contexts whose `Contracts/` it reads. The compiler then enforces the context boundary.

Changes to the #692 baseline, with reasons:

- **`Contracts/` and `Persistence/` folders per context.** Cross-context reads need a published surface (point 4, rule A1). EF mapping can't sit in `Domain/` (rule A2) or in Infrastructure, because Infrastructure must not reference Features.
- **Entitlement providers and `MetaCache` go to Infrastructure, and `PortfolioScope` goes to SharedKernel.** They are cross-cutting. The slice sees only the value it is handed (§3, §5).
- **Pipeline code stays out of Features.** Each of today's `src/Desk.Api/<Area>` folders is either a bounded context or a pipeline concern, and only contexts become slices:

  | Today | Becomes | Why |
  |---|---|---|
  | `Positions` (grid, meta, presets, history), `Funds`, `Insights`, `Deals`, `Marks` | **context** (portfolio-owned, A5) | use cases over portfolio data |
  | `AccessRequests`, `Admin` (usage, access monitor), `Auth` (login, refresh, logout, me), `Analytics` (sign-in telemetry, GA relay, access alerts), `RepoAccess` | **context** | use cases with their own endpoints and tables |
  | `Limits`, `Hardening`, `HealthEndpoints.cs`, `Lab` (header switches) | **host** | middleware, filters, limiter and transformer setup; no use case of their own |
  | `Audit` | **host** (`AuditMiddleware`) + **Infrastructure** (`AuditQueue`, `AuditWriter`, `AuditRetention`) | written by the pipeline for every request; reads are an `Admin` use case |
  | `Retention` | **Infrastructure** (`RetentionPurgeTimer`, `IRetentionSlot`, claim/nudge) | the shared purge scheduler. Each context registers its own slot from its folder (`AccessRequests/Retention/`, `Analytics/Retention/`), and the audit slot sits with the writer |
  | `Auth` wiring (`AuthSetup`, `DeskSignInManager`, `DeskUserManager`, `SessionLimits`, `LoginFloor`, `TimingGuard`) | **host** (Identity and session wiring) | the `Auth` context keeps only the endpoints and their handlers |
- **A separate `Migrations` project** (A-704-1, below). Migrations need the whole model, and the whole model spans Infrastructure and Features.

#### EF model and migrations: references point one way

Today there is one `AppDbContext` (an `IdentityDbContext`, also the data-protection key store), with its design-time factory and every migration in `Desk.Data/App`. Four places need the EF model, so it has to be built from both sides without a cycle:

- the command handlers (`db.Set<TAggregate>()`);
- `dotnet ef migrations add` and the EF bundle, which need the **whole** model or the next migration drops a context's tables;
- the Seeder;
- UserAdmin.

```
SharedKernel  <-  Infrastructure  <-  Features  <-  Api (host)  <-  Mcp
                        ^    ^            ^  ^
                        |    |            |  +----  Seeder, UserAdmin
                        |    +------------+-------  Migrations  (referenced by nothing; source of the EF bundle)
                        +-------------------------  Seeder, UserAdmin
```

- **`DeskDbContext` lives in Infrastructure** and declares only the system tables it owns: Identity, data-protection keys, seed metadata, the column catalog and ingest runs. It takes one more option, the `Assembly` that holds the context configurations. In `OnModelCreating` it calls `modelBuilder.ApplyConfigurationsFromAssembly(thatAssembly)`. Infrastructure never names a Features type.
- **Each context's aggregates are mapped in `Features/<Context>/Persistence/` by `IEntityTypeConfiguration<T>`.** Command handlers reach their aggregate through `db.Set<TAggregate>()`, not a `DbSet` property.
- **Every process that builds a `DeskDbContext` passes the same Features assembly**, through `Features.AssemblyMarker`: the host, Mcp (through the host), Seeder, UserAdmin and the design-time factory. So there is one model per process and never a partial one. EF caches the model per context type, and the input never differs.
- **The migrations, the model snapshot and the `IDesignTimeDbContextFactory` move to `Levisoft.CreditDesk.Migrations`**, which references Infrastructure and Features. `UseNpgsql(..., o => o.MigrationsAssembly("Levisoft.CreditDesk.Migrations"))` is set wherever the context is configured. The migration ids in `__EFMigrationsHistory` don't change, because they are the class attribute ids, not assembly names.
  - **No project references Migrations.** `dotnet ef migrations bundle` and `has-pending-model-changes` run with `--project src/Levisoft.CreditDesk.Migrations`.
  - So the host can't apply migrations at start-up even by mistake (A8, §5).
- **CI keeps the model complete.** The existing `has-pending-model-changes` step (ci.yml) fails if the model the design-time factory builds and the snapshot disagree. #694 adds a test that the host's `DeskDbContext.Model` and the design-time factory's model have the same entity types.

The prototype measured below uses this shape, so its numbers include the cost of the extra `Migrations` project.

### Evaluation

The same generated C# goes into all three layouts. That is 14 contexts × 7 use cases (5 queries and 2 commands, each with Endpoint, Query or Command, Handler, Validator and Response), plus `Domain/`, `Contracts/`, `Persistence/`, a module per context, a 60-column catalog, `GridSqlBuilder` and 20 migrations of 16 tables. The Features and per-context layouts put the migrations and a design-time factory in their own `Migrations` project that references Features (the EF shape above). The total is 631 `.cs` files and 18.1k lines, against today's 156 files and 24.6k lines (the migrations are denser today). Only the project boundaries change.

The package versions match `src/Desk.Data/Desk.Data.csproj` (EF Core Relational 10.0.15, Npgsql EF 10.0.3, Dapper 2.1.89), and the repo's `global.json` and `Directory.Build.props` apply (net10.0, `TreatWarningsAsErrors`). The projects are generated under `perf/out/` (gitignored), never added to `CreditDesk.slnx` and never built by CI.

| Criterion (median of 7, Debug, warm build servers) | Horizontal (2 projects) | **Features (5)** | Per-context (18) |
|---|---:|---:|---:|
| Clean build (`--no-incremental`) | 1.45 s | **1.69 s** | 2.60 s (+54% vs Features) |
| No-op build (every `dotnet test`/`run` pays it) | 0.73 s | **0.74 s** | 1.23 s (+66%) |
| Body edit in one handler | 1.25 s | **1.40 s** | 1.24 s (−0.16 s) |
| Contract edit (new public member on `PositionsSummary`) | 1.63 s | **1.80 s** | 1.46 s (−0.34 s) |
| Boundary enforced by | review | ArchUnitNET (§4) | compiler + ArchUnitNET |
| Projects to keep in sync (csproj, slnx, `InternalsVisibleTo`, CI classifier prefixes, coverage) | 2 | 5 | 18, plus one per new context |

Calibration: the real `src/Desk.Api` + `Desk.Data` takes 2.37 s clean and 0.73 s no-op in the same session, so the prototype is the right order of magnitude.

Per-context projects do win the edit loop slightly: a contract edit rebuilds only Positions, its dependent Insights, Migrations and the host, not the whole Features project.

- **What that is worth:** 0.16 s on a body edit and 0.34 s on a contract edit. Both are smaller than the run-to-run spread on this machine. The first run of this script, before the Migrations project existed, showed no incremental difference at all (body 0.97 s vs 0.98 s).
- **What it costs:** about 0.9 s on every clean build and 0.5 s on every no-op build (every `dotnet test` and every CI job), plus 13 more csproj and slnx entries to keep in step with `ci-changes.mjs`, the coverage filters and `InternalsVisibleTo`.
- **What it adds:** the compiler would enforce the context boundary. The ArchUnitNET slice rule (§4, A1) enforces it as well, at test time instead.

Revisit if the Features project grows past roughly 3× today's size (the incremental gap grows with it), or if a context needs its own deployable.

**How to reproduce** (Apple M5, 10 cores, 32 GB, macOS 27.2, .NET SDK 10.0.401). Other agents were sharing the machine, so the raw runs vary by up to 3×, which is why the table reports medians:

```
$ node perf/vsa-build-times/measure.mjs
# vsa-build-times: Apple M5, 10 cores, 32 GB, darwin 27.2.0, .NET SDK 10.0.401
# 14 contexts x 7 slices, 20 migrations, median of 7 runs, Debug, warm build servers

| Layout | Projects | .cs files | .cs lines | Clean | No-op | Body edit (1 handler) | Contract edit (Positions) |
|---|---:|---:|---:|---:|---:|---:|---:|
| horizontal | 2 | 631 | 18098 | 1.45 s | 0.73 s | 1.25 s | 1.63 s |
| features | 5 | 631 | 18130 | 1.69 s | 0.74 s | 1.40 s | 1.80 s |
| per-context | 18 | 631 | 18130 | 2.60 s | 1.23 s | 1.24 s | 1.46 s |
| calibration: real src/Desk.Api + Desk.Data | 2 | 156 | 24629 | 2.37 s | 0.73 s | n/a | n/a |
```

The script writes the raw runs to stderr. For example, per-context clean: `[6.66, 3.71, 2.60, 1.94, 1.91, 2.17, 3.33]`; Features clean: `[4.59, 1.97, 1.86, 1.69, 1.62, 1.43, 1.69]`.

### Decision

The #692 baseline with **one `Levisoft.CreditDesk.Features` project** and bounded contexts as folders, plus the `Contracts/` and `Persistence/` folders and the separate `Levisoft.CreditDesk.Migrations` project described above (references point one way: SharedKernel ← Infrastructure ← Features ← host; Migrations references Infrastructure and Features and is referenced by nothing).

---

## 2. CQRS split

### Options considered

1. **One model for both sides** (today's mix of EF entities and Dapper repositories, chosen per call).
2. **Logical CQRS on one database:** commands go through EF Core aggregates and queries through projections. Same schema, same connection string.
3. **Physical CQRS:** a separate read store (a second database, or denormalised read tables kept up to date from domain events).

### Evaluation

| Criterion | 1. One model | **2. Logical CQRS** | 3. Separate read store |
|---|---|---|---|
| Neon storage | as today | as today | wide snapshot reads (the bulk of the 343 MB, ADR-0033) would need a second copy; the 700 MB seed cap has no room for one |
| Consistency | immediate | immediate | eventual; needs an outbox or a projector, and a hosted worker on a free instance that sleeps |
| Grid read path (ADR-0006, -0013, -0027) | Dapper + `GridSqlBuilder` | **unchanged**: already a read model | rewritten |
| Where invariants live | scattered across endpoints | aggregate methods | aggregate methods |

The seeded snapshot tables (ADR-0003) are already a read model: written in bulk by the seeder and only read by the app. Most writes are small and transactional (access requests, grants, presets, audit). Option 2 gives each side the right tool and costs no storage.

### Decision

**Logical CQRS on the one Neon database.**

- **Command:** the handler loads one aggregate through the context's `DbContext` (tracked), calls aggregate methods that enforce invariants and raise domain events, and calls `SaveChangesAsync` once. The DbContext is the unit of work. A command that needs two aggregates is redesigned, or it uses an explicit transaction stated in its handler, never an implicit pipeline transaction.
  - **The entitlement scope is part of the aggregate load** (ADR-0021, review R704-1, A-704-10). A portfolio-owned aggregate implements `IPortfolioOwned { long PortfolioId }` (SharedKernel). A command loads it only through the Infrastructure accessor `db.Owned<T>(scope)`, which returns `Set<T>().Where(x => scope.Ids.Contains(x.PortfolioId))`. So `db.Owned<T>(scope).SingleOrDefaultAsync(x => x.Id == command.Id, ct)` translates to `WHERE id = @id AND portfolio_id = ANY(@portfolios)`.
  - A10 (§4) forbids `Set<T>()`/`DbSet<T>` for an `IPortfolioOwned` `T` anywhere in Features. So the scoped load is the only path the compiler and the architecture test allow, not a convention a hand-written handler can forget.
  - **Guard options for writes (A-704-10).**
    - **(1) A scoped accessor plus A10: chosen.**
      - The scope is explicit at the call site.
      - There is no ambient state.
      - It follows A5's pattern of one named path plus an allowlisted bypass.
      - It is a signature-level check, so it holds in Release.
    - **(2) An EF global query filter** on every `IPortfolioOwned` entity, reading the ids from a scoped `IPortfolioScopeAccessor` set when the endpoint binds `PortfolioScope`. Rejected because:
      - It is stronger for EF only. It doesn't cover Dapper, which most queries use (they already apply `= ANY(@portfolios)`, under A5 and `EntitlementArchitectureTests`).
      - It adds per-request mutable state to the DbContext. A context used before binding, by the Seeder or UserAdmin, or by an event handler silently sees the wrong scope.
      - `IgnoreQueryFilters()` becomes a second bypass to scan for.
  - **Bypass.** A command that must act across all portfolios uses `db.Owned<T>(PortfolioScope.Unscoped(reason))`. That puts it on the ADR-0021 allowlist through A5(iii), with no raw `Set<T>` call.
  - An aggregate outside the scope is never loaded, so it can't be changed. It answers **NotFound**, exactly like a missing id, with no 403 that would confirm the row exists.
  - **The command carries no `PortfolioId`.** The portfolio is the stored row's, never the client's. A handler that checked `scope.Contains(command.PortfolioId)` and then loaded by `Id` alone could change a row in another portfolio. For example, a caller entitled to 7 sends an `Id` whose row is in 9: that must return NotFound and change nothing.
  - A command that creates an aggregate takes its portfolio from the request only after checking it against the scope, and that check is the slice's first line after validation.
  - A command that **moves an aggregate to another portfolio** checks both sides. It loads the row through `db.Owned<T>(scope)`, so the current portfolio must be in scope. The target portfolio must also be in scope (`scope.Contains(target)`), or the command returns NotFound.
  - **Tests.** In #694 and #695, each portfolio-owned command's integration test covers three cases:
    - a single-portfolio stub, which changes only its own row;
    - an empty scope, which changes nothing;
    - an `Id` in another portfolio, which returns NotFound and writes nothing.
  - The `levisoft-slice` template generates this shape, and `templates/vsa-slice/template.test.mjs` checks it (§6).
- **Domain events** are collected from tracked `AggregateRoot`s by `SaveChangesAsync`, then dispatched **after** the commit to `IDomainEventHandler<T>` instances in the same DI scope. This is a ~40-line dispatcher in Infrastructure, not a mediator. Delivery is at most once and in process. A handler that must not be lost (an audit row) writes in the same `SaveChanges` instead of reacting to an event. There is no outbox, because there is no out-of-process consumer.
  - **An event handler's writes are a second, separate commit.** It runs after the command's transaction has committed, so anything it writes needs its own `SaveChangesAsync`. That save never joins the command's transaction. If the handler fails, the command's changes stay committed and the handler's are lost: there is no rollback across the two and no retry.
  - The dispatcher logs and rethrows a handler failure, so the request still reports it, but the command's state is already saved.
  - So event handlers are for derived, rebuildable effects (cache eviction, a notification, a counter). A rule that must hold atomically with the command stays inside the aggregate and its single `SaveChanges`.
  - The dispatcher runs handlers sequentially on the same scoped DbContext, never in parallel (the root EF rule).
- **Query:** Dapper or EF `AsNoTracking().Select(...)` into the slice's Response DTO. A query never loads an aggregate and never calls `SaveChanges`. Grid queries keep going through `GridSqlBuilder` and the column catalog. The portfolio scope is applied in SQL (`portfolio_id = ANY(@portfolios)`).
- **A separate read database or projected read tables are out of scope** while the free tiers hold. Revisit only if a §10 latency budget can't be met from the existing tables and an index (ADR-0027 style) doesn't fix it.

---

## 3. Mediator

### Options considered

- **(a) No mediator.** `internal sealed class <UseCase>Handler` is registered in DI by the context module, injected into the Minimal API endpoint delegate and called directly. Cross-cutting concerns are endpoint filters, a parameter binder, and the DbContext.
- **(b) Source-generated mediator (MIT):** `Mediator.SourceGenerator` / `Mediator.Abstractions` 3.0.2. `IRequest<T>`/`IRequestHandler<,>`, with dispatch generated at compile time and pipeline behaviours registered in `MediatorOptions`.
- **(c) Wolverine** (`WolverineFx` 6.64.2, MIT) used as an in-process bus (`IMessageBus.InvokeAsync<T>`). Handlers are found by convention, with runtime or pre-generated code and middleware by policy.
- **(d) MediatR** 15.0.0 under its community licence.

### Evaluation

#### Licence and maintenance (read 2026-11-16 on each project's own GitHub page; nuget.org and the vendor sites did not resolve from this machine that day)

| | (a) none | (b) source-gen Mediator | (c) Wolverine | (d) MediatR |
|---|---|---|---|---|
| Licence | n/a | MIT (repo `LICENSE`) | MIT (repo `LICENSE`); JasperFx sells support and consulting, with no paid feature tier named | Dual: "governed by the Reciprocal Public License 1.5 (RPL1.5)" or the Lucky Penny Software commercial "License Agreement" (`LICENSE.md`). v13 release notes: "Requiring license key", "Moving from Apache license to dual commercial/OSS license". The README says a key is read from code or `MEDIATR_LICENSE_KEY`/`LUCKYPENNY_LICENSE_KEY`, and that a missing or expired key logs a warning. The community-licence eligibility terms are on luckypennysoftware.com, which was unreachable, so they are **not verified here** |
| Latest stable (GitHub releases) | n/a | v3.0.2 (22 Mar 2026); v3.1.0-rc.1 the same day | 6.64.2 (16 Nov 2026); 7.0.0-alpha.2 (13 Nov) | v15.0.0 (Nov 2026); v14.3.0 (5 Nov) |
| Native AOT / trimming | no reflection in our code | "Full Native AOT support without reflection or runtime code generation"; behaviours must be registered on `MediatorOptions` for AOT | `docs/guide/aot.md`: "**Status: in progress.**" AOT needs pre-generated code (`codegen write` as a build step), and its default STJ serializer "reads message types by reflection" | assembly scanning and open-generic resolution by reflection; the README makes no AOT claim |
| Pipeline behaviours | endpoint filters (`IEndpointFilter`) on a route group; decorators for non-HTTP callers | `IPipelineBehavior<,>`, plus pre/post/exception | middleware by policy (`Before`/`After`), codegen-woven | `IPipelineBehavior<,>` open generics |
| Navigation (F12 from endpoint to handler) | direct | via `ISender.Send`: indirect | by convention: indirect | via `ISender.Send`: indirect |
| New dependencies | 0 | 2 packages (+ a source generator in the build) | WolverineFx + JasperFx runtime, host integration, and either `WolverineFx.RuntimeCompilation` (Roslyn at run time) or a `codegen write` build step; 6.64 core refuses to start without one (found while benchmarking) | 1 package + a licence key in every environment |

RPL-1.5 is a reciprocal licence. Using MediatR without a commercial key would put the obligation to publish the source of software built with it on the table. That is a legal question this project does not need to take on, and it matches Leo's standing rule: "no MediatR by default (commercial)".

#### Overhead (BenchmarkDotNet, `perf/MediatorBenchmark`)

One query with one validation step, run the way an endpoint runs it: a fresh DI scope per request, resolve, dispatch, await. Each option's dispatch and validation is set up as its documentation describes:

- (a) a hand-written validating wrapper;
- (b) `AddMediator` with `ServiceLifetime.Scoped` (our handlers take a scoped DbContext) and `PipelineBehaviors` on `MediatorOptions`;
- (c) `UseWolverine` in `DurabilityMode.MediatorOnly` with a `Before` middleware;
- (d) `AddMediatR` with `AddOpenBehavior`, run without a licence key, for evaluation only.

The run is the committed project as it stands at this commit. Getting (c) to start at all took one more package. Wolverine 6.64's core no longer ships the Roslyn runtime compiler, and the host fails with "no IAssemblyGenerator (Roslyn) is registered" until `WolverineFx.RuntimeCompilation` is added or code is pre-generated with `codegen write`. That cost is part of (c), recorded in the csproj.

```
$ dotnet run -c Release --project perf/MediatorBenchmark -- --filter '*'
BenchmarkDotNet v0.15.8, macOS 27.2 (26B123) [Darwin 27.2.0]
Apple M5, 1 CPU, 10 logical and 10 physical cores
.NET SDK 10.0.401
  [Host]     : .NET 10.0.12 (10.0.12, 10.0.1226.42308), Arm64 RyuJIT armv8.0-a
  DefaultJob : .NET 10.0.12 (10.0.12, 10.0.1226.42308), Arm64 RyuJIT armv8.0-a

| Method                                         | Mean      | Error     | StdDev   | Median    | Ratio | RatioSD | Gen0   | Gen1   | Allocated | Alloc Ratio |
|----------------------------------------------- |----------:|----------:|---------:|----------:|------:|--------:|-------:|-------:|----------:|------------:|
| '(a) direct handler, no validation'            |  98.22 ns | 10.506 ns | 29.46 ns |  85.97 ns |  1.07 |    0.42 | 0.0554 |      - |     464 B |        1.00 |
| '(a) direct handler + hand-written validation' | 129.14 ns | 10.362 ns | 30.55 ns | 128.36 ns |  1.41 |    0.48 | 0.0582 |      - |     488 B |        1.05 |
| '(b) source-generated mediator + behaviour'    | 230.23 ns | 17.470 ns | 50.13 ns | 212.16 ns |  2.52 |    0.82 | 0.1385 | 0.0002 |    1160 B |        2.50 |
| '(c) Wolverine InvokeAsync + middleware'       | 635.43 ns | 23.170 ns | 64.97 ns | 611.96 ns |  6.95 |    1.82 | 0.1249 |      - |    1048 B |        2.26 |
| '(d) MediatR + behaviour'                      | 139.46 ns |  4.056 ns | 11.44 ns | 137.02 ns |  1.53 |    0.39 | 0.1013 |      - |     848 B |        1.83 |

// * Warnings *
MultimodalDistribution
  Bench.'(a) direct handler + hand-written validation': Default -> It seems that the distribution is bimodal (mValue = 3.68)
```

| Option (one behaviour or validation step) | Median | Over (a) with validation | Allocated | Over (a) with validation |
|---|---:|---:|---:|---:|
| (a) direct + hand-written validation | 128 ns | n/a | 488 B | n/a |
| (b) source-generated mediator, scoped | 212 ns | +84 ns | 1,160 B | +672 B |
| (c) Wolverine | 612 ns | +484 ns | 1,048 B | +560 B |
| (d) MediatR | 137 ns | +9 ns | 848 B | +360 B |

Reading the numbers:

- **Every option costs well under a microsecond per request.** The cheapest real request here, a positions cache HIT, has a 15 ms p95 budget (README §10), and a MISS goes to Postgres. So overhead can't decide between them: (c) costs 0.5 µs, (d) is within noise of (a).
- **(b) is slower than (d) as configured.** It uses the scoped lifetime that a DbContext-taking handler forces, so the generated `Mediator` and its handler wrappers are resolved in every scope. Its README advertises its speed with the default singleton lifetime, which our handlers can't use. Either way the difference is under 0.1 µs.
- **Allocations:** (a) adds 24 B for the validation. Every mediator roughly doubles the per-request allocation of the dispatch path (+360 B to +672 B). That is small next to a grid response, but it is pure overhead.
- **The machine was shared with other agents** (StdDev ~25–35% of the mean on four rows, one bimodal warning), so read the medians and the ordering, not the third digit.

The decision rests on navigability, dependencies, licence and AOT. The benchmark shows that choosing (a) gives up no speed, and that no option is a performance risk.

#### How the cross-cutting concerns map without a mediator

| Concern | Where it runs in (a) |
|---|---|
| Validation | `<UseCase>Validator.Validate` is the handler's first line, returning `Result.Fail`. Explicit, and it runs for HTTP, MCP and hosted-service callers alike |
| Entitlements (ADR-0021) | `PortfolioScope` is a parameter on the endpoint delegate, bound per request by `PortfolioScope.BindAsync(HttpContext)`, which calls the synchronous `IPortfolioEntitlements.For(user, meta)`. The handler receives the scope and applies it in SQL. It never sees `HttpContext` (rule A3) |
| Logging and OTel spans (ADR-0037, #696) | ASP.NET Core and Npgsql instrumentation give the HTTP and SQL spans. One `UseCaseSpanFilter : IEndpointFilter` on each context's route group adds a `usecase` span and tag from the endpoint name |
| Transactions | the DbContext unit of work in the command handler (§2). There is no ambient transaction behaviour |
| Rate limits, maintenance mode, export gate | existing endpoint metadata and filters (`RequireRateLimiting`, `MaintenanceMode`, `ExportGate`), unchanged |
| Non-HTTP callers (purge timers, alert evaluator) | call the handler class directly. Desk.Mcp local-DB mode already goes through the in-memory HTTP pipeline (ADR-0031), so it gets the filters |

### Decision

**(a) No mediator.** Endpoints call `internal` handler classes resolved from DI. Cross-cutting concerns are the endpoint filters, the `PortfolioScope` binder and the DbContext listed above. This keeps the main navigability goal of #691 (F12 from route to SQL), adds no dependency, and stays trimming- and AOT-clean.

**Fallback:** if hosted services or other non-HTTP entry points grow to need the same behaviour chain as HTTP, switch to **(b)**. It is MIT and AOT-safe, and its handler shape (`ValueTask<T> Handle(TRequest, CancellationToken)`) is one rename away from ours. **(c)** is rejected for a request/response API: its AOT support is in progress, it adds codegen as a build step, and it brings a bus model we don't need. **(d)** is rejected on licence (RPL-1.5 or commercial key), Leo's standing rule, and reflection-based AOT behaviour.

---

## 4. Enforcement

### Options considered

1. **NetArchTest.Rules** (MIT): fluent `Types.InAssembly(...).That()...Should()`.
2. **ArchUnitNET** (`TngTech.ArchUnitNET` + `TngTech.ArchUnitNET.xUnitV3`, Apache-2.0): a port of Java's ArchUnit, with `Slices().Matching(...)`.
3. **Hand-written reflection and source scans** (today's `EntitlementArchitectureTests` style).

### Evaluation

| Criterion | NetArchTest | **ArchUnitNET** | Hand-written |
|---|---|---|---|
| Maintenance (GitHub releases, read 2026-11-16) | latest v1.3.2 (23 May; the page shows no year and nothing newer); before it v1.3.1 (16 May) and v1.3.0 (29 Oct) | 0.13.5 (26 Oct 2026), 0.13.4 (19 Aug 2026), steady releases | ours |
| xUnit v3 integration (repo uses xunit.v3 4.0.1 + MTP) | plain asserts | `TngTech.ArchUnitNET.xUnitV3` package (README) | plain asserts |
| Slice rule (A1: contexts don't reach into each other) | namespace-pair rules written per context | `Slices().Matching("Levisoft.CreditDesk.Features.(*)..")` in one rule | possible, verbose |
| Member-level rules (A3, A5: handler parameters) | custom `ICustomRule` | built-in method and parameter predicates | reflection |
| Release builds | reads IL | the README says to run in Debug; CI runs `-c Release` | n/a |

ArchUnitNET wins on maintenance, slice rules and member predicates. The Debug caveat matters because CI tests in Release: optimisation can remove a dependency that exists only in a method body (an inlined const, for example). The mitigation is that every rule below is phrased on **types, signatures and fields**, never on method bodies, and #694 adds a seeded-violation test (a fixture assembly that breaks each rule) proving each one fails in Release. Today's source scan (`EntitlementArchitectureTests`) stays a source scan, because it matches text in any file, generated or not.

### Decision

**ArchUnitNET** in a new `tests/Levisoft.CreditDesk.Architecture.Tests` project (added in #694, inside the coverage filter widened in step 0 of §7). The rules:

| Id | Rule | How |
|---|---|---|
| A1 | A context never references another context's internals. Cross-context use goes only through `<Context>.Contracts` or domain events | `Slices().Matching("Levisoft.CreditDesk.Features.(*)..")` should not depend on each other, except on types in `*.Contracts` namespaces or implementing `IDomainEvent` |
| A2 | `*.Domain` has no reference to EF Core, Dapper, ASP.NET Core, Npgsql or Infrastructure | types in `Levisoft.CreditDesk.Features.*.Domain` should not depend on `Microsoft.EntityFrameworkCore*`, `Dapper`, `Microsoft.AspNetCore*`, `Npgsql*`, `Levisoft.CreditDesk.Infrastructure*` |
| A3 | Handlers never take `HttpContext`, `HttpRequest`, `ClaimsPrincipal` or `IHttpContextAccessor` | classes named `*Handler` have no constructor parameter, field or method parameter of those types |
| A4 | Every endpoint has OpenAPI metadata | runtime, not ArchUnitNET (metadata is attached at run time). The existing `OpenApiResponsesTests` completeness check (every operation in the document has a `Pinned` row keyed by its `WithName`, and declares exactly its statuses) stays. #694 adds one assertion beside it: every operation has a non-empty `summary` and at least one tag |
| A5 | Every portfolio-owned query resolves `IPortfolioEntitlements`: its handler's `HandleAsync` takes a `PortfolioScope`, and **a slice can't make an unscoped one** | (i) handlers in the portfolio-owned contexts (Positions, Funds, Insights, Deals, Marks, and any context added to the list) have a `PortfolioScope` parameter on `HandleAsync`. (ii) `PortfolioScope`'s constructor is `private`: a scope comes only from `BindAsync` (through `IPortfolioEntitlements`), from `PortfolioScope.Unscoped(string reason)` (all portfolios, for ADR-0021's named bypasses such as the fund all-or-nothing gate and the global purges), or from `PortfolioScope.ForTests(...)` (`[EditorBrowsable(Never)]`, visible only to test assemblies through `InternalsVisibleTo`). (iii) `EntitlementArchitectureTests` gains `\bPortfolioScope\.Unscoped\(` in its scan regex, so every call site of the bypass factory sits on the same allowlist as `UnscopedPortfolios` today. Its source scan and allowlist move to the new paths in #693/#694. The only new entry is `PortfolioScope.cs` itself (the definition), and each moved bypass keeps its existing ADR-0021 reason |
| A6 | Every `HandleAsync` takes a `CancellationToken` as its last parameter | method predicate on `*Handler` |
| A7 | **Money is `decimal`**: a member typed `Money`, or named for a money amount (`Face`, `MarketValue`, `Balance`, `OriginalBalance`, `CurrentBalance`, `Notional`, `Amount`, `Pnl*`, `Dv01`, `Cs01`, `Accrued*`), is `decimal`/`decimal?`. **`double`/`float` appear only in the allowlisted non-money families** (table below), and that allowlist only shrinks. Adding a family needs an ADR-0036 amendment stating why it isn't money | (i) name rule on fields, properties and parameters in `Features`/`SharedKernel`/`Infrastructure`; (ii) type-dependency rule on `System.Double`/`System.Single`, restricted to the allowlisted types; (iii) the existing catalog rule that a `ColumnKind.Money` column reads as `decimal` |
| A8 | References point one way (graph in §1): Infrastructure references neither Features, Migrations nor the host; Features references only SharedKernel and Infrastructure; only the host, Seeder, UserAdmin and Migrations reference Features; **no project references Migrations** | assembly-dependency rules on every `Levisoft.CreditDesk.*` assembly |
| A9 | Handlers and validators are `internal` and `sealed` (handler) or `static` (validator) | visibility predicates |
| A10 | **A portfolio-owned aggregate is loaded only through its scope** (§2, A-704-10). No type in `Levisoft.CreditDesk.Features` calls `DbContext.Set<T>()` or uses `DbSet<T>` for a `T : IPortfolioOwned`. The one route is `db.Owned<T>(scope)` in Infrastructure, which applies `scope.Ids.Contains(x.PortfolioId)` | (i) a method-call dependency rule: Features types must not call `DbContext.Set<T>` (the generic method instantiated with an `IPortfolioOwned` type) or depend on `DbSet<T>` of one. (ii) Every class in `*.Domain` with a `PortfolioId` property implements `IPortfolioOwned`, so an aggregate can't opt out by leaving the marker off. (iii) A seeded-violation fixture (a handler calling `db.Set<OwnedFixture>()`) must fail the rule |

**A7 allowlist: the non-money floating-point families on `origin/main` (2026-11-16).** The source is `git grep -n -w -E "double|float|Double|Single" origin/main -- 'src/*.cs'`, minus the migrations, the Seeder generator and `Desk.Mcp`, which are out of A7's scope. The paths are today's. #693/#694 rewrite each entry to its new type name, and #695 PRs remove entries whose types disappear. The list never grows without an amendment.

| Family | Why not money | Types today |
|---|---|---|
| Market measures from the column catalog: `Price` (per 100 face), `Bp` (spreads), `Pct`, `Ratio` (durations, convexity, WAL, factors) | Quotes and analytics are `double precision` in Postgres. Money columns (`ColumnKind.Money`) stay `decimal` | `Desk.Data/Catalog/ColumnCatalog.cs`, `Grid/GridColumns.cs` (`DoubleColumn`, `SummaryValue`), `Grid/GridQuery.cs`, `Grid/GridQueryNormalizer.cs`, `Grid/GridSqlBuilder.cs` (mark prices and spreads), `Desk.Api/Positions/ColumnarSerializer.cs`, `Insights/InsightGrid.cs`, `History/PositionHistoryRepository.cs` (`Price`, `SpreadBp`, `Wal`) |
| Intraday marks | simulated prices and spreads | `Desk.Data/Marks/MarkSimulator.cs`, `Desk.Api/Marks/MarksEndpoints.cs` (`MarkTotalsResponse.Summary`) |
| Deal and tranche analytics: coupon/margin, factor, DQ/CPR/CDR/severity, OC/IC cushions, representative price | rates and ratios, not amounts. Balances in the same records are `decimal` | `Desk.Data/Deals/DealRepository.cs` |
| Fund IRR as read from SQL | a rate. `FundPivot.ToDecimal` converts it to `decimal` before it leaves the API | `Desk.Data/Funds/FundRepository.cs` (`FundMonth.IrrItd`), `Funds/FundPivot.cs` |
| Timings | milliseconds for `Server-Timing` and logs | `Desk.Api/Positions/CachedResponse.cs`, `PositionsEndpoints.cs`, `MetaEndpoints.cs`, `MetaCache.cs`, `Desk.Data/Grid/GridColumns.cs` (`GridBlock.DbMs`), `Grid/GridExport.cs` |
| Configuration seconds | timeouts and lifetimes | `Desk.Api/Limits/LimitsOptions.cs`, `Marks/MarksOptions.cs`, `Auth/SessionLimits.cs` |
| Usage ratios | cache hit ratio | `Desk.Data/App/UsageRepository.cs` |
| JSON number validation | finiteness check of an inbound JSON number | `Desk.Api/Analytics/GaRelay.cs`, `DeskJsonContext.cs` (`typeof(double)`) |

---

## 5. Where each carried-over rule lives

| Rule | Today | In the new layout | Check |
|---|---|---|---|
| SQL whitelist (column catalog) | `Desk.Data/Catalog/ColumnCatalog.cs`, `Desk.Data/Grid/GridSqlBuilder.cs` | `Infrastructure/Grid/` (code unchanged, moved). Slices call `GridSqlBuilder`; other slice SQL is a constant string with parameters only | existing `GridQueryTests` (moved); `src/Desk.Data/AGENTS.md` rule moves to the Infrastructure and Features area files |
| ADR-0021 entitlements | `IPortfolioEntitlements` + providers in `Desk.Api/Positions/PortfolioEntitlements.cs`, `MetaCache` | `IPortfolioEntitlements`, providers and `MetaCache` in `Infrastructure/Entitlements/`. `PortfolioScope` (value, private constructor, `BindAsync`, the allowlisted `Unscoped(reason)` factory) in SharedKernel. `For` stays synchronous with no I/O | `EntitlementArchitectureTests` (allowlist paths renamed; scan extended to `PortfolioScope.Unscoped(`) + A5 + the per-endpoint stub-provider integration tests (moved with their slice) |
| OpenAPI metadata (ADR-0019) | each `*Endpoints.cs` | `<UseCase>.Endpoint.cs`; `PipelineResponses` stays in the host | A4 (existing `OpenApiResponsesTests` + the summary/tags assertion) |
| `CancellationToken` everywhere | convention | handler signature convention + template | A6 |
| `decimal` money, `null` not `NaN` | convention, `WeightedAverageTests` | `SharedKernel.Money`, the aggregates and DTOs; non-money measures stay `double` only in the A7 allowlist families | A7 (money-name rule + shrinking `double` allowlist) + existing weighted-average tests |
| No DDL or seeding at start-up | `Program.cs`, `deploy/start.sh` | host `Program.cs` unchanged; migrations move to `Levisoft.CreditDesk.Migrations`, which no project references, and run only from the EF bundle in the deploy job | A8 (nothing references Migrations, so the host has no migrations to apply) + existing start-up tests + `has-pending-model-changes` |
| Rate limits on in every environment | `Desk.Api/Limits/RateLimiting.cs` | host `Limits/` (pipeline); policy-name constants move to SharedKernel so endpoints can name them | existing `LimitsTests`, `ProductionLimitsGuardTests` |
| Cache-first reads, `/health` never touches the DB | `PositionsCache`, `MetaCache`, `PresetListCache`, `HealthEndpoints.cs` | slice-owned caches in their context (`Features/Positions/Caching/`), `MetaCache` in Infrastructure, health in the host | existing `FreeTierGuardrailTests`, `SmokeTests` |
| EF: no shared DbContext across concurrency, `AsNoTracking` for reads, no captive dependencies | `src/Desk.Data/AGENTS.md` | same rules, in the Features/Infrastructure area files; the query/command split in §2 makes `AsNoTracking` the read default | review + existing tests |

---

## 6. Conventions and scaffold

- **Namespaces = folders:** `Levisoft.CreditDesk.Features.<Context>.<UseCase>`, `…<Context>.Domain`, `…<Context>.Contracts`.
- **Use-case names start with a verb:** `Get…`/`List…`/`Search…` for queries; `Submit…`/`Approve…`/`Update…`/`Delete…` for commands. The folder, the file prefix and the endpoint `WithName` are the same string.
- **Files:** `<UseCase>.Endpoint.cs`, `.Query.cs` or `.Command.cs`, `.Handler.cs`, `.Validator.cs`, `.Response.cs`. **One public type per file.** A private nested type or a file-local `record` row type is fine.
- **Visibility:** `internal` by default. `public` only for the request and response records (binding and JSON source generation), `Contracts/`, `Domain/` types that other contexts' events carry, and `<Context>Module`. Tests reach internals through `InternalsVisibleTo` on the Features project.
- **Handlers** are `internal sealed class <UseCase>Handler` with one `Task<Result<TResponse>> HandleAsync(TRequest, [PortfolioScope,] CancellationToken)`.
- **Tests** mirror the path: `tests/Levisoft.CreditDesk.Features.Tests/<Context>/<UseCase>/<UseCase>Tests.cs`.
- **Scaffold:** the `levisoft-slice` item template in [`templates/vsa-slice/`](../../templates/vsa-slice/README.md) (this PR) generates the five slice files and the test file for `--kind query|command`:

  ```
  $ dotnet new install ./templates/vsa-slice
  $ dotnet new levisoft-slice -n GetPositionsGrid --context Positions --kind query --route /api/positions/grid
  The template "Levisoft vertical slice (ADR-0036)" was created successfully.
  ```

  Generation was checked for both kinds with `--debug:custom-hive` (paths and conditional files above). The generated code names SharedKernel and Infrastructure types that arrive with #694, so it compiles from then on. The generated handler test fails until it is written, because a skip would fail the review gate.

  **Template check (this PR).** `node --test templates/vsa-slice/template.test.mjs` installs the template into a throwaway `--debug:custom-hive`, generates a query and a command slice, and asserts on the generated code (6 tests):
  - the file set;
  - the command has no `PortfolioId`, and nothing reads `command.PortfolioId`;
  - the command handler loads the aggregate through `db.Owned<T>(scope)` with no raw `Set<T>()` (A10), no `Error.Forbidden`, and NotFound when null;
  - the generated test names the cross-portfolio case;
  - the query handler applies `portfolio_id = ANY(@portfolios)` from `scope.Ids`;
  - no `HttpContext` in handlers, OpenAPI metadata on endpoints, and no leftover template directives.

  I confirmed it fails when the old load-by-Id-only line is put back. It runs locally today. Running it in CI is a `[workflows]` change (the `gate-tests` job), listed as a follow-up. #694's `SliceTemplateTests` then builds the generated code.

  **Drift check (added in #694).** `SliceTemplateTests` in `Levisoft.CreditDesk.Architecture.Tests` stops the template drifting from the conventions:
  - It installs `templates/vsa-slice` into a temporary `--debug:custom-hive`.
  - It generates one `--kind query` and one `--kind command` slice into a temporary copy of the Features and Features.Tests projects.
  - It runs `dotnet build` on both, without running the generated tests, and fails on any compiler error.
  - It then runs the A1–A10 rules over the built assembly, so a generated slice must pass the same rules as a hand-written one.

  It runs in the api job and needs no `ci.yml` change. The #694 `[workflows]` companion adds `templates/` to the classifier's `api` prefixes, so a template change runs that job instead of every job.

---

## 7. Migration plan

Each step is its own PR. Behaviour never changes in a structure PR, and every suite stays green and unweakened.

| Step | PR | Content | Governed files touched (→ needs `[workflows]` review / Helms) |
|---|---|---|---|
| 0 | `[workflows]` coverage widen (before #693) | Coverlet include `[Desk.*]*` → `[Desk.*]*,[Levisoft.*]*` so both names are measured during the rename; the gate diff gets an explicit `-M` (rename detection); no threshold or baseline change | `.github/workflows/ci.yml` (coverlet `--coverlet-include '[Desk.*]*'`), `tests/testconfig.json` (`"include": "[Desk.*]*"`), root `AGENTS.md` (Coverlet command), `perf/coverage-gate.mjs` (`isDotnetSource`: `/src/Desk.` → also `/src/Levisoft.`; `changedLines`: `-M`) with its tests, `docs/agents/guidelines/tests-and-coverage.md` |
| 1 | #693 rename | Projects, assemblies, root namespaces and folders `Desk.*` → `Levisoft.CreditDesk.*`; same files, no slice moves; `EntitlementArchitectureTests` allowlist paths renamed | Code PR: `CreditDesk.slnx`, `deploy/Dockerfile` (the `COPY`/`restore`/`publish` project paths), `deploy/start.sh` (`exec dotnet Desk.Api.dll`); `render.yaml` names no project or dll and is untouched. Paired `[workflows]` PR merged first or together: `.github/workflows/{ci,deploy,db-ops}.yml` (project paths), `.github/actions/build-db-tools/action.yml`, `.github/scripts/ci-changes.mjs` `AREA_PREFIXES` + `ci-changes.test.mjs`, `.github/CODEOWNERS`, `.github/scripts/{seed-cap-wiring,ci-image-pins,workflow-hardening}.test.mjs` |
| 2 | `[workflows]` rules PR (with or right after #693) | Area rule files follow the new paths: `src/Desk.Api/AGENTS.md` → `src/Levisoft.CreditDesk.Api/AGENTS.md` (host rules) and a new `src/Levisoft.CreditDesk.Features/AGENTS.md` (slice rules from this ADR); `src/Desk.Data/AGENTS.md` → `src/Levisoft.CreditDesk.Infrastructure/AGENTS.md`; Seeder/UserAdmin area files renamed | every `AGENTS.md`/`CLAUDE.md` under `src/`, root `AGENTS.md` (area links, commands), `tests/AGENTS.md`, `deploy/AGENTS.md`, `.claude/skills/{add-endpoint,ef-migration-safety,perf-budgets,seeding}/SKILL.md`, `.claude/agents/{ef-migration,perf}.md`, `docs/agents/**` (README, workflow, governance, guidelines/*), `scripts/agents/test/*` fixtures that name `Desk.*` paths. Helms signs off |
| 3 | #694 pilot: AccessRequests | SharedKernel; Infrastructure (`DeskDbContext` with the assembly-scan model, `GridSqlBuilder`, entitlements, the `Owned<T>(scope)` accessor and `IPortfolioOwned`, event dispatcher); the `Migrations` project (existing migrations moved, same ids, `MigrationsAssembly` set, design-time factory); the Features project with AccessRequests as slices; `Levisoft.CreditDesk.Architecture.Tests` (A1–A10 with the seeded-violation fixtures, and `SliceTemplateTests`, §6); `Levisoft.CreditDesk.Features.Tests` | `CreditDesk.slnx`. `[workflows]` companion: `.github/actions/build-db-tools/action.yml` and `ci.yml` `has-pending-model-changes` (`--project` → `src/Levisoft.CreditDesk.Migrations`), and `.github/scripts/ci-changes.mjs` prefixes for the new projects and `templates/` (api). The ArchUnitNET package is a new dependency (`.github/dependabot.yml` already covers nuget, so no change is expected) |
| 4 | #695 × 10 | One PR per remaining **context** from the §1 classification (Positions, Funds, Insights, Deals, Marks, Admin, Auth, Analytics, RepoAccess), plus one **pipeline** PR that moves `Audit` and `Retention` to the host and Infrastructure as classified (no slices). Limits, Hardening, health and Lab stay in the host and are not migrated. Each PR moves the endpoints and data code into slices, moves their tests to the mirrored paths, and changes no behaviour | none expected; if a test file moves across projects, the `changes` classifier prefixes may need a `[workflows]` companion |

#### What the #693 rename touches beyond file paths

1. **EF migrations assembly.**
   - Today EF's default migrations assembly is the DbContext's assembly, `Desk.Data`. After the rename it would silently become `Levisoft.CreditDesk.Infrastructure`.
   - #693 sets `MigrationsAssembly` explicitly. It names the new project in `build-db-tools/action.yml` (`dotnet ef migrations bundle --project/--startup-project`) and in `ci.yml` (`has-pending-model-changes`), and changes `deploy/start.sh` to `exec dotnet Levisoft.CreditDesk.Api.dll`.
   - `__EFMigrationsHistory` stores only `MigrationId` and `ProductVersion`, so the history is unchanged.
   - #693 adds a test that runs the renamed bundle against a database migrated by `main`'s bundle and asserts zero migrations are applied (the history is unchanged). The existing double `efbundle` run only proves idempotence on a fresh database.
   - #694 moves the migrations once more, into `Levisoft.CreditDesk.Migrations` (§1), with the same check.
2. **Data protection and sessions are unaffected.** `AuthSetup` sets `SetApplicationName("credit-desk-analytics")` explicitly, so the key ring's discriminator doesn't move with the assembly name, and existing cookies and refresh tokens stay valid. No `appsettings*.json` log category names a `Desk.*` namespace.
3. **Coverage of renamed files.**
   - **"≥80% on new or changed code":** the gate's `changedLines` runs `git diff -U0 base HEAD -- src web/src` without `--no-renames`, so git's default rename detection (`diff.renames=true` since git 2.9) reports a moved file by its changed lines only. Namespace and `using` lines have no sequence points, so they aren't coverable lines. Step 0 adds an explicit `-M` to that call, so this doesn't depend on the runner's git config, with a gate-test case for a renamed file.
   - **"Main never drops":** `perf/coverage-baseline.json` holds overall numbers (`{"dotnet": {"line", "branch"}}`), not per assembly. With step 0's `[Desk.*]*,[Levisoft.*]*` include in place first, the same code is measured before and after. So the rename is **not** a measurement-scope change and needs no `perf/coverage-override.json`. If step 0 were skipped, it would be one, and the drop would be real.

The `src/Desk.Api/AGENTS.md` and `src/Desk.Data/AGENTS.md` changes this ADR implies (step 2) are **not** made in this PR. They are listed as a follow-up `[workflows]` PR in its body.

## Consequences

- **Easier:** one folder per use case (endpoint to SQL in one place), one `dotnet new` command per new use case, invariants in aggregates instead of endpoints, and boundaries checked by tests instead of review alone. No mediator licence or codegen in the build.
- **Harder:** a one-time move of ~150 files across about 16 PRs (§7: 1 widen, the rename and its companion, 1 rules PR, the pilot and its companion, 10 under #695), with path churn in governed files (§7). Cross-cutting behaviour for non-HTTP callers is explicit code (a direct call plus a decorator), not a free pipeline. ArchUnitNET rules must stay signature-level to hold in Release.
- **Risks accepted:** domain events are at most once and in process (§2). The single Features project relies on A1 rather than the compiler for context boundaries.
- **Revisit when:** the Features project passes ~3× today's size or a context needs its own deployable (then per-context projects, §1); non-HTTP entry points need the full behaviour chain (then (b), §3); a §10 budget can't be met from the current tables (then a read model, §2).
