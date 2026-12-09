# Levisoft vertical slice template (ADR-0036)

A `dotnet new` item template that scaffolds one use case and its test file, following [ADR-0036](../../docs/adr/0036-vertical-slice-ddd-cqrs.md) §6. It targets the post-#693 layout (`src/Levisoft.<Product>.Features/<Context>/<UseCase>/`). The SharedKernel types it names (`Result<T>`, `Error`, `PortfolioScope`, `ToHttpResult`) and the Infrastructure types (`DeskDbContext`, `IDbConnectionFactory`) arrive with the #694 pilot. Until then the generated code does not compile.

Run it from the repo root:

```sh
dotnet new install ./templates/vsa-slice
dotnet new levisoft-slice -n GetPositionsGrid --context Positions --kind query --route /api/positions/grid
dotnet new levisoft-slice -n SubmitAccessRequest --context AccessRequests --kind command --route /api/access-requests
dotnet new uninstall ./templates/vsa-slice   # when done
```

| Option | Default | Meaning |
|---|---|---|
| `-n` | (required) | Use-case name, verb first: `GetX`, `ListX`, `SubmitX`, `ApproveX` |
| `--context` | (required) | Bounded-context folder |
| `--kind` | `query` | `query` (read side, Dapper/`AsNoTracking`) or `command` (write side, EF aggregate) |
| `--route` | `/api/todo` | Route the endpoint maps |
| `--product` | `CreditDesk` | `Levisoft.<Product>` segment |

It writes:

```
src/Levisoft.CreditDesk.Features/<Context>/<UseCase>/
  <UseCase>.Endpoint.cs   Minimal API mapping + OpenAPI metadata (ADR-0019)
  <UseCase>.Query.cs | <UseCase>.Command.cs
  <UseCase>.Handler.cs    no HttpContext; PortfolioScope applied in SQL (ADR-0021)
  <UseCase>.Validator.cs
  <UseCase>.Response.cs
tests/Levisoft.CreditDesk.Features.Tests/<Context>/<UseCase>/<UseCase>Tests.cs
```

Then add the handler to the context's `<Context>Module.Add<Context>()`, add the endpoint to `Map<Context>()`, and pin its statuses in `OpenApiResponsesTests`. The generated handler test fails on purpose until you write it. Never mark it `Skip`.

Nothing in this folder is part of `CreditDesk.slnx`. From #694, `SliceTemplateTests` (ADR-0036 §6) generates both kinds and builds them in CI, so the template cannot drift from the conventions.
