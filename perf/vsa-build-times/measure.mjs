#!/usr/bin/env node
// ADR-0036 point 1 (#692): clean and incremental build times for three solution layouts of the same
// generated code, sized on today's src/Desk.Api + src/Desk.Data (71 + 85 .cs files, ~7.8k + ~16.8k lines,
// ~12k of them EF migrations). Throwaway prototype: the projects are generated under perf/out/ (gitignored),
// never added to CreditDesk.slnx, never built or measured by CI, and src/ is never touched.
//
//   node perf/vsa-build-times/measure.mjs [--runs 7] [--slices 7] [--keep] [--no-calibrate]
//
// Layouts (identical C# per slice; only the project boundaries and namespaces differ):
//   horizontal  today's shape: Api (endpoints) -> Data (handlers, domain, EF, Dapper, migrations)
//   features    ADR-0036: Api host -> Features (all contexts) -> Infrastructure (DbContext) -> SharedKernel,
//               plus Migrations -> Features + Infrastructure (migrations, design-time factory; referenced by nothing)
//   per-context the same with Features.<Context> x14 instead of one Features project
//
// Measured, each as the median of --runs, build servers warm, restore done once beforehand:
//   clean          dotnet build --no-restore --no-incremental            (every project recompiles)
//   no-op          dotnet build --no-restore                              (nothing changed)
//   body edit      one handler's method body changed, then build          (reference assembly unchanged)
//   contract edit  one public type of a context gains a member, then build (reference assembly changes)
// Uses the repo's global.json SDK and Directory.Build.props (net10.0, TreatWarningsAsErrors) and the
// package versions pinned in src/Desk.Data/Desk.Data.csproj.

import { execFileSync } from "node:child_process";
import { mkdirSync, rmSync, writeFileSync, readFileSync } from "node:fs";
import { join, dirname } from "node:path";
import { fileURLToPath } from "node:url";
import os from "node:os";

const here = dirname(fileURLToPath(import.meta.url));
const repo = join(here, "..", "..");
const outRoot = join(repo, "perf", "out", "vsa-build-times");

const args = Object.fromEntries(
  process.argv.slice(2).reduce((acc, a, i, all) => {
    if (a.startsWith("--")) acc.push([a.slice(2), all[i + 1] && !all[i + 1].startsWith("--") ? all[i + 1] : "true"]);
    return acc;
  }, []),
);
const RUNS = Number(args.runs ?? 7);
const SLICES = Number(args.slices ?? 7); // use cases per context (5 queries + 2 commands at the default)
const MIGRATIONS = 20; // x TABLES tables ~= 12k lines, as today's src/Desk.Data/App migrations
const TABLES = 16;

const CONTEXTS = [
  "AccessRequests", "Admin", "Analytics", "Audit", "Auth", "Deals", "Funds",
  "Insights", "Lab", "Limits", "Marks", "Positions", "RepoAccess", "Retention",
];
// A few published-contract edges, as cross-context reads would need (Positions reads Funds, ...).
const DEPENDS = { Positions: ["Funds"], Insights: ["Positions"], Deals: ["Funds"], Admin: ["Auth", "Audit"], Retention: ["Audit"] };

const PKG = {
  dapper: "2.1.89",
  efRelational: "10.0.15",
  npgsqlEf: "10.0.3",
};

// ---------------------------------------------------------------- C# templates

const sharedKernel = (ns) => ({
  "Result.cs": `namespace ${ns};

public sealed record Error(string Code, string Message);

public readonly record struct Result<T>
{
    private Result(T? value, Error? error) { Value = value; Error = error; }
    public T? Value { get; }
    public Error? Error { get; }
    public bool IsSuccess => Error is null;
    public static Result<T> Ok(T value) => new(value, null);
    public static Result<T> Fail(Error error) => new(default, error);
}
`,
  "Money.cs": `namespace ${ns};

public readonly record struct Money(decimal Amount, string Currency)
{
    public static Money Zero(string currency) => new(0m, currency);
    public Money Add(Money other) =>
        other.Currency == Currency ? this with { Amount = Amount + other.Amount } : throw new InvalidOperationException("currency mismatch");
    public static decimal? WeightedAverage(IReadOnlyList<(decimal Value, decimal Weight)> items)
    {
        decimal sum = 0m, weight = 0m;
        foreach (var (v, w) in items) { sum += v * w; weight += w; }
        return weight == 0m ? null : sum / weight;
    }
}
`,
  "Entity.cs": `namespace ${ns};

public interface IDomainEvent
{
    DateTimeOffset OccurredAt { get; }
}

public abstract class Entity
{
    public long Id { get; protected set; }
}

public abstract class AggregateRoot : Entity
{
    private readonly List<IDomainEvent> _events = [];
    public IReadOnlyList<IDomainEvent> DomainEvents => _events;
    protected void Raise(IDomainEvent e) => _events.Add(e);
    public void ClearDomainEvents() => _events.Clear();
}
`,
  "IPortfolioEntitlements.cs": `namespace ${ns};

public interface IPortfolioEntitlements
{
    IReadOnlyList<int> For(System.Security.Claims.ClaimsPrincipal user);
}
`,
});

function infrastructure(ns, kernelNs) {
  const files = {
    "DeskDbContext.cs": `using Microsoft.EntityFrameworkCore;

namespace ${ns};

public sealed class DeskDbContext(DbContextOptions<DeskDbContext> options, IEnumerable<IModelConfiguration> configurations) : DbContext(options)
{
    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        foreach (var c in configurations) c.Configure(modelBuilder);
    }
}

public interface IModelConfiguration
{
    void Configure(ModelBuilder modelBuilder);
}
`,
    "ColumnCatalog.cs": `using System.Collections.Frozen;

namespace ${ns};

public sealed record ColumnDef(string Key, string Sql, bool Sortable, bool Filterable);

public static class ColumnCatalog
{
    public static readonly FrozenDictionary<string, ColumnDef> Columns = new Dictionary<string, ColumnDef>
    {
${Array.from({ length: 60 }, (_, i) => `        ["col${i}"] = new("col${i}", "p.col_${i}", ${i % 2 === 0 ? "true" : "false"}, true),`).join("\n")}
    }.ToFrozenDictionary(StringComparer.Ordinal);
}
`,
    "GridSqlBuilder.cs": `using System.Text;

namespace ${ns};

public sealed record GridRequest(IReadOnlyList<string> Columns, string? SortKey, bool Descending, int Offset, int Take);

public static class GridSqlBuilder
{
    public static (string Sql, Dictionary<string, object?> Parameters) Build(GridRequest request, IReadOnlyList<int> portfolios)
    {
        var sql = new StringBuilder("select ");
        var first = true;
        foreach (var key in request.Columns)
        {
            if (!ColumnCatalog.Columns.TryGetValue(key, out var col)) throw new ArgumentException("unknown column", nameof(request));
            if (!first) sql.Append(", ");
            sql.Append(col.Sql).Append(" as ").Append(col.Key);
            first = false;
        }
        sql.Append(" from app.position_snapshot p where p.portfolio_id = ANY(@portfolios)");
        if (request.SortKey is { } sort && ColumnCatalog.Columns.TryGetValue(sort, out var sc) && sc.Sortable)
            sql.Append(" order by ").Append(sc.Sql).Append(request.Descending ? " desc" : " asc");
        sql.Append(" offset @offset limit @take");
        return (sql.ToString(), new() { ["portfolios"] = portfolios.ToArray(), ["offset"] = request.Offset, ["take"] = request.Take });
    }
}
`,
  };
  for (let m = 0; m < MIGRATIONS; m++) {
    const tables = [];
    for (let t = 0; t < TABLES; t++) {
      const cols = Array.from({ length: 12 }, (_, c) =>
        `                    c${c} = table.Column<${c % 3 === 0 ? "decimal" : c % 3 === 1 ? "string" : "long"}>(type: "${c % 3 === 0 ? "numeric(18,6)" : c % 3 === 1 ? "text" : "bigint"}", nullable: ${c % 2 === 0 ? "false" : "true"}),`,
      ).join("\n");
      tables.push(`            migrationBuilder.CreateTable(
                name: "t_${m}_${t}",
                schema: "app",
                columns: table => new
                {
                    id = table.Column<long>(type: "bigint", nullable: false),
${cols}
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_t_${m}_${t}", x => x.id);
                });
            migrationBuilder.CreateIndex(name: "ix_t_${m}_${t}_c2", schema: "app", table: "t_${m}_${t}", column: "c2");`);
    }
    files[`Migrations/M${String(m).padStart(3, "0")}.cs`] = `using Microsoft.EntityFrameworkCore.Migrations;

namespace ${ns}.Migrations;

public partial class M${String(m).padStart(3, "0")} : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
${tables.join("\n")}
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
${Array.from({ length: TABLES }, (_, t) => `        migrationBuilder.DropTable(name: "t_${m}_${t}", schema: "app");`).join("\n")}
    }
}
`;
  }
  void kernelNs;
  return files;
}

// One bounded context: Domain/, one folder per use case, a public module (AddX/MapX) and a public contract.
function context(ctx, ns, opts) {
  const { kernelNs, infraNs, endpointsNs, deps } = opts; // endpointsNs !== ns only for the horizontal layout
  const lower = ctx.toLowerCase();
  const domain = {
    [`Domain/${ctx}Aggregate.cs`]: `using ${kernelNs};

namespace ${ns}.Domain;

public sealed class ${ctx}Aggregate : AggregateRoot
{
    private ${ctx}Aggregate() { }

    public int PortfolioId { get; private set; }
    public decimal Amount { get; private set; }
    public string Status { get; private set; } = "open";
    public DateTimeOffset UpdatedAt { get; private set; }

    public static ${ctx}Aggregate Open(int portfolioId, decimal amount, DateTimeOffset now)
    {
        if (amount < 0m) throw new ${ctx}DomainException("amount must not be negative");
        var a = new ${ctx}Aggregate { PortfolioId = portfolioId, Amount = amount, UpdatedAt = now };
        a.Raise(new ${ctx}Changed(portfolioId, amount, now));
        return a;
    }

    public void Adjust(decimal delta, DateTimeOffset now)
    {
        if (Status != "open") throw new ${ctx}DomainException("closed");
        if (Amount + delta < 0m) throw new ${ctx}DomainException("amount must not go negative");
        Amount += delta;
        UpdatedAt = now;
        Raise(new ${ctx}Changed(PortfolioId, Amount, now));
    }

    public void Close(DateTimeOffset now)
    {
        Status = "closed";
        UpdatedAt = now;
    }
}
`,
    [`Domain/${ctx}Changed.cs`]: `using ${kernelNs};

namespace ${ns}.Domain;

public sealed record ${ctx}Changed(int PortfolioId, decimal Amount, DateTimeOffset OccurredAt) : IDomainEvent;
`,
    [`Domain/${ctx}DomainException.cs`]: `namespace ${ns}.Domain;

public sealed class ${ctx}DomainException(string message) : Exception(message);
`,
    [`Persistence/${ctx}ModelConfiguration.cs`]: `using ${infraNs};
using ${ns}.Domain;
using Microsoft.EntityFrameworkCore;

namespace ${ns}.Persistence;

internal sealed class ${ctx}ModelConfiguration : IModelConfiguration
{
    public void Configure(ModelBuilder modelBuilder)
    {
        var e = modelBuilder.Entity<${ctx}Aggregate>();
        e.ToTable("${lower}", "app");
        e.HasKey(x => x.Id);
        e.Property(x => x.Amount).HasColumnType("numeric(18,6)");
        e.Property(x => x.Status).HasMaxLength(16);
        e.Ignore(x => x.DomainEvents);
    }
}
`,
    [`Contracts/${ctx}Summary.cs`]: `namespace ${ns}.Contracts;

/// <summary>Published contract other contexts may read.</summary>
public sealed record ${ctx}Summary(int PortfolioId, decimal Total, int Count);

public interface I${ctx}Reader
{
    Task<IReadOnlyList<${ctx}Summary>> SummariesAsync(IReadOnlyList<int> portfolios, CancellationToken ct);
}
`,
    [`Contracts/${ctx}Reader.cs`]: `using Dapper;
using Npgsql;

namespace ${ns}.Contracts;

internal sealed class ${ctx}Reader(NpgsqlDataSource db) : I${ctx}Reader
{
    public async Task<IReadOnlyList<${ctx}Summary>> SummariesAsync(IReadOnlyList<int> portfolios, CancellationToken ct)
    {
        await using var conn = await db.OpenConnectionAsync(ct);
        var rows = await conn.QueryAsync<${ctx}Summary>(new CommandDefinition(
            "select portfolio_id as PortfolioId, sum(amount) as Total, count(*)::int as Count from app.${lower} where portfolio_id = ANY(@portfolios) group by portfolio_id",
            new { portfolios = portfolios.ToArray() }, cancellationToken: ct));
        return rows.AsList();
    }
}
`,
  };
  const slices = {};
  const endpoints = {};
  const useCases = [];
  for (let s = 0; s < SLICES; s++) {
    const isCommand = s % 5 >= 3; // 3 queries : 2 commands
    const name = isCommand ? `Adjust${ctx}${s}` : `Get${ctx}View${s}`;
    useCases.push({ name, isCommand });
    const sns = `${ns}.${name}`;
    const ens = `${endpointsNs}.${name}`;
    const depUsings = deps.map((d) => `using ${opts.nsOf(d)}.Contracts;`).join("\n");
    const depParams = deps.map((d) => `, I${d}Reader ${d.toLowerCase()}`).join("");
    const depUse = deps
      .map((d) => `        var ${d.toLowerCase()}Rows = await ${d.toLowerCase()}.SummariesAsync(scope, ct);\n        total += ${d.toLowerCase()}Rows.Sum(r => r.Total);`)
      .join("\n");
    if (isCommand) {
      slices[`${name}/${name}.Command.cs`] = `namespace ${sns};

public sealed record ${name}Command(long Id, int PortfolioId, decimal Delta);
`;
      slices[`${name}/${name}.Validator.cs`] = `using ${kernelNs};

namespace ${sns};

internal static class ${name}Validator
{
    public static Error? Validate(${name}Command command)
    {
        if (command.PortfolioId <= 0) return new Error("${lower}.portfolio", "PortfolioId must be positive.");
        if (command.Delta == 0m) return new Error("${lower}.delta", "Delta must not be zero.");
        if (decimal.Abs(command.Delta) > 1_000_000_000m) return new Error("${lower}.delta", "Delta is out of range.");
        return null;
    }
}
`;
      slices[`${name}/${name}.Response.cs`] = `namespace ${sns};

public sealed record ${name}Response(long Id, decimal Amount, string Status, DateTimeOffset UpdatedAt);
`;
      slices[`${name}/${name}.Handler.cs`] = `using ${kernelNs};
using ${infraNs};
using ${ns}.Domain;
using Microsoft.EntityFrameworkCore;

namespace ${sns};

internal sealed class ${name}Handler(DeskDbContext db, TimeProvider clock)
{
    public async Task<Result<${name}Response>> HandleAsync(${name}Command command, IReadOnlyList<int> scope, CancellationToken ct)
    {
        if (${name}Validator.Validate(command) is { } error) return Result<${name}Response>.Fail(error);
        if (!scope.Contains(command.PortfolioId)) return Result<${name}Response>.Fail(new Error("${lower}.forbidden", "Not entitled."));
        var now = clock.GetUtcNow();
        var aggregate = await db.Set<${ctx}Aggregate>().FirstOrDefaultAsync(x => x.Id == command.Id && x.PortfolioId == command.PortfolioId, ct);
        if (aggregate is null)
        {
            aggregate = ${ctx}Aggregate.Open(command.PortfolioId, decimal.Max(command.Delta, 0m), now);
            db.Add(aggregate);
        }
        else
        {
            try { aggregate.Adjust(command.Delta, now); }
            catch (${ctx}DomainException ex) { return Result<${name}Response>.Fail(new Error("${lower}.invariant", ex.Message)); }
        }
        await db.SaveChangesAsync(ct);
        aggregate.ClearDomainEvents();
        return Result<${name}Response>.Ok(new ${name}Response(aggregate.Id, aggregate.Amount, aggregate.Status, aggregate.UpdatedAt));
    }
}
`;
      endpoints[`${name}/${name}.Endpoint.cs`] = `using ${kernelNs};
using ${sns};
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace ${ens};

internal static class ${name}Endpoint
{
    public static void Map(IEndpointRouteBuilder app) =>
        app.MapPost("/api/${lower}/${s}", async (${name}Command command, HttpContext http, IPortfolioEntitlements entitlements, ${name}Handler handler, CancellationToken ct) =>
            {
                var result = await handler.HandleAsync(command, entitlements.For(http.User), ct);
                return result.IsSuccess ? Results.Ok(result.Value) : Results.Problem(result.Error!.Message, statusCode: StatusCodes.Status400BadRequest);
            })
            .WithName("${name}")
            .WithTags("${ctx}")
            .WithSummary("Adjusts one ${lower} aggregate.")
            .Produces<${name}Response>(StatusCodes.Status200OK)
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .RequireAuthorization();
}
`;
    } else {
      slices[`${name}/${name}.Query.cs`] = `namespace ${sns};

public sealed record ${name}Query(int? PortfolioId, string? Sort, int Offset = 0, int Take = 100);
`;
      slices[`${name}/${name}.Validator.cs`] = `using ${kernelNs};

namespace ${sns};

internal static class ${name}Validator
{
    private static readonly HashSet<string> Sorts = new(StringComparer.Ordinal) { "amount", "updated_at", "status" };

    public static Error? Validate(${name}Query query)
    {
        if (query.Take is < 1 or > 500) return new Error("${lower}.take", "Take must be 1..500.");
        if (query.Offset < 0) return new Error("${lower}.offset", "Offset must not be negative.");
        if (query.Sort is { } s && !Sorts.Contains(s)) return new Error("${lower}.sort", "Unknown sort column.");
        return null;
    }
}
`;
      slices[`${name}/${name}.Response.cs`] = `namespace ${sns};

public sealed record ${name}Row(long Id, int PortfolioId, decimal Amount, string Status, DateTimeOffset UpdatedAt);

public sealed record ${name}Response(IReadOnlyList<${name}Row> Rows, decimal? WeightedAmount, decimal Total);
`;
      slices[`${name}/${name}.Handler.cs`] = `using Dapper;
using ${kernelNs};
${depUsings}
using Npgsql;

namespace ${sns};

internal sealed class ${name}Handler(NpgsqlDataSource db${depParams})
{
    public async Task<Result<${name}Response>> HandleAsync(${name}Query query, IReadOnlyList<int> scope, CancellationToken ct)
    {
        if (${name}Validator.Validate(query) is { } error) return Result<${name}Response>.Fail(error);
        if (query.PortfolioId is { } p) scope = scope.Contains(p) ? [p] : [];
        var orderBy = query.Sort switch { "amount" => "amount", "status" => "status", _ => "updated_at" };
        await using var conn = await db.OpenConnectionAsync(ct);
        var rows = (await conn.QueryAsync<${name}Row>(new CommandDefinition(
            "select id as Id, portfolio_id as PortfolioId, amount as Amount, status as Status, updated_at as UpdatedAt from app.${lower} where portfolio_id = ANY(@portfolios) order by " + orderBy + " offset @offset limit @take",
            new { portfolios = scope.ToArray(), offset = query.Offset, take = query.Take }, cancellationToken: ct))).AsList();
        var total = rows.Sum(r => r.Amount);
${depUse}
        var weighted = Money.WeightedAverage(rows.Select(r => (r.Amount, (decimal)r.PortfolioId)).ToList());
        return Result<${name}Response>.Ok(new ${name}Response(rows, weighted, total));
    }
}
`;
      endpoints[`${name}/${name}.Endpoint.cs`] = `using ${kernelNs};
using ${sns};
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace ${ens};

internal static class ${name}Endpoint
{
    public static void Map(IEndpointRouteBuilder app) =>
        app.MapGet("/api/${lower}/${s}", async ([AsParameters] ${name}Query query, HttpContext http, IPortfolioEntitlements entitlements, ${name}Handler handler, CancellationToken ct) =>
            {
                var result = await handler.HandleAsync(query, entitlements.For(http.User), ct);
                return result.IsSuccess ? Results.Ok(result.Value) : Results.Problem(result.Error!.Message, statusCode: StatusCodes.Status400BadRequest);
            })
            .WithName("${name}")
            .WithTags("${ctx}")
            .WithSummary("Reads the ${lower} view ${s}.")
            .Produces<${name}Response>(StatusCodes.Status200OK)
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .RequireAuthorization();
}
`;
    }
  }
  const module = `using ${infraNs};
using ${ns}.Contracts;
using ${ns}.Persistence;
using Microsoft.Extensions.DependencyInjection;
${useCases.map((u) => `using ${ns}.${u.name};`).join("\n")}

namespace ${ns};

public static class ${ctx}Module
{
    public static IServiceCollection Add${ctx}(this IServiceCollection services)
    {
        services.AddSingleton<IModelConfiguration, ${ctx}ModelConfiguration>();
        services.AddScoped<I${ctx}Reader, ${ctx}Reader>();
${useCases.map((u) => `        services.AddScoped<${u.name}Handler>();`).join("\n")}
        return services;
    }
}
`;
  const mapper = `using Microsoft.AspNetCore.Routing;

namespace ${endpointsNs};

public static class ${ctx}Endpoints
{
    public static IEndpointRouteBuilder Map${ctx}(this IEndpointRouteBuilder app)
    {
${useCases.map((u) => `        ${u.name}.${u.name}Endpoint.Map(app);`).join("\n")}
        return app;
    }
}
`;
  return { domain, slices, endpoints, module: { [`${ctx}Module.cs`]: module }, mapper: { [`${ctx}Endpoints.cs`]: mapper }, useCases };
}

const programCs = (usings, adds, maps, infraNs, kernelNs) => `using ${infraNs};
using ${kernelNs};
using Microsoft.EntityFrameworkCore;
using Npgsql;
${usings.join("\n")}

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton(_ => NpgsqlDataSource.Create(builder.Configuration.GetConnectionString("Desk") ?? "Host=localhost"));
builder.Services.AddDbContext<DeskDbContext>((sp, o) => o.UseNpgsql(sp.GetRequiredService<NpgsqlDataSource>()));
builder.Services.AddSingleton<IPortfolioEntitlements, AllPortfolios>();
builder.Services.AddAuthorization();
${adds.map((a) => `builder.Services.${a}();`).join("\n")}

var app = builder.Build();
app.UseAuthorization();
${maps.map((m) => `app.${m}();`).join("\n")}
app.Run();

internal sealed class AllPortfolios : IPortfolioEntitlements
{
    public IReadOnlyList<int> For(System.Security.Claims.ClaimsPrincipal user) => [1, 2, 3];
}
`;

// ---------------------------------------------------------------- project files

const csproj = ({ web = false, packages = [], refs = [], aspnet = false }) => `<Project Sdk="Microsoft.NET.Sdk${web ? ".Web" : ""}">
${aspnet ? `  <ItemGroup>
    <FrameworkReference Include="Microsoft.AspNetCore.App" />
  </ItemGroup>
` : ""}  <ItemGroup>
${packages.map(([id, v]) => `    <PackageReference Include="${id}" Version="${v}" />`).join("\n")}
${refs.map((r) => `    <ProjectReference Include="${r}" />`).join("\n")}
  </ItemGroup>
</Project>
`;

const EF = [
  ["Dapper", PKG.dapper],
  ["Microsoft.EntityFrameworkCore.Relational", PKG.efRelational],
  ["Npgsql.EntityFrameworkCore.PostgreSQL", PKG.npgsqlEf],
];

function writeTree(root, files) {
  for (const [rel, text] of Object.entries(files)) {
    const p = join(root, rel);
    mkdirSync(dirname(p), { recursive: true });
    // The horizontal layout folds kernel and infrastructure into one namespace: drop repeated usings.
    const seen = new Set();
    const deduped = text
      .split("\n")
      .filter((line) => !/^using [\w.]+;$/.test(line) || (!seen.has(line) && seen.add(line)))
      .join("\n");
    writeFileSync(p, deduped);
  }
}

const prefix = (pre, files) => Object.fromEntries(Object.entries(files).map(([k, v]) => [`${pre}/${k}`, v]));

function generate(layout) {
  const root = join(outRoot, layout);
  rmSync(root, { recursive: true, force: true });
  const P = "Levisoft.CreditDesk";
  const kernelNs = `${P}.SharedKernel`;
  const files = {};
  const projects = [];
  const add = (dir, proj, content) => {
    files[`${dir}/${proj}.csproj`] = content;
    projects.push(`${dir}/${proj}.csproj`);
  };
  let edit; // { body: path, contract: path }

  if (layout === "horizontal") {
    // Today: Desk.Api holds endpoints, Desk.Data everything else (kernel, infra, domain, handlers, migrations).
    const dataNs = "Desk.Data";
    const apiNs = "Desk.Api";
    Object.assign(files, prefix("src/Desk.Data/Common", sharedKernel(dataNs)));
    Object.assign(files, prefix("src/Desk.Data/App", infrastructure(dataNs, dataNs)));
    const adds = [], maps = [];
    for (const ctx of CONTEXTS) {
      const c = context(ctx, `${dataNs}.${ctx}`, {
        kernelNs: dataNs, infraNs: dataNs, endpointsNs: `${apiNs}.${ctx}`,
        deps: DEPENDS[ctx] ?? [], nsOf: (d) => `${dataNs}.${d}`,
      });
      Object.assign(files, prefix(`src/Desk.Data/${ctx}`, { ...c.domain, ...c.slices, ...c.module }));
      Object.assign(files, prefix(`src/Desk.Api/${ctx}`, { ...c.endpoints, ...c.mapper }));
      adds.push(`Add${ctx}`);
      maps.push(`Map${ctx}`);
      if (ctx === "Positions") {
        edit = {
          body: `src/Desk.Data/Positions/${c.useCases[0].name}/${c.useCases[0].name}.Handler.cs`,
          contract: `src/Desk.Data/Positions/Contracts/PositionsSummary.cs`,
        };
      }
    }
    files["src/Desk.Api/Program.cs"] = programCs(
      [...CONTEXTS.map((c) => `using ${dataNs}.${c};`), ...CONTEXTS.map((c) => `using ${apiNs}.${c};`)],
      adds, maps, dataNs, dataNs,
    );
    files["src/Desk.Data/AssemblyInfo.cs"] = `[assembly: System.Runtime.CompilerServices.InternalsVisibleTo("Desk.Api")]\n`;
    add("src/Desk.Data", "Desk.Data", csproj({ packages: EF, aspnet: true }));
    add("src/Desk.Api", "Desk.Api", csproj({ web: true, refs: ["../Desk.Data/Desk.Data.csproj"] }));
  } else {
    const infraNs = `${P}.Infrastructure`;
    Object.assign(files, prefix(`src/${kernelNs}`, sharedKernel(kernelNs)));
    add(`src/${kernelNs}`, kernelNs, csproj({}));
    Object.assign(files, prefix(`src/${infraNs}`, infrastructure(infraNs, kernelNs)));
    add(`src/${infraNs}`, infraNs, csproj({ packages: EF, refs: [`../${kernelNs}/${kernelNs}.csproj`] }));
    const usings = [], adds = [], maps = [], hostRefs = [`../${infraNs}/${infraNs}.csproj`];
    const single = layout === "features";
    const featNs = `${P}.Features`;
    const nsOf = (ctx) => (single ? `${featNs}.${ctx}` : `${P}.Features.${ctx}`);
    for (const ctx of CONTEXTS) {
      const ns = nsOf(ctx);
      const deps = DEPENDS[ctx] ?? [];
      const c = context(ctx, ns, { kernelNs, infraNs, endpointsNs: ns, deps, nsOf });
      const dir = single ? `src/${featNs}/${ctx}` : `src/${ns}`;
      Object.assign(files, prefix(dir, { ...c.domain, ...c.slices, ...c.endpoints, ...c.module, ...c.mapper }));
      if (!single) {
        add(dir, ns, csproj({
          aspnet: true,
          refs: [`../${infraNs}/${infraNs}.csproj`, ...deps.map((d) => `../${nsOf(d)}/${nsOf(d)}.csproj`)],
        }));
        hostRefs.push(`../${ns}/${ns}.csproj`);
      }
      usings.push(`using ${ns};`);
      adds.push(`Add${ctx}`);
      maps.push(`Map${ctx}`);
      if (ctx === "Positions") {
        edit = {
          body: `${dir}/${c.useCases[0].name}/${c.useCases[0].name}.Handler.cs`,
          contract: `${dir}/Contracts/PositionsSummary.cs`,
        };
      }
    }
    if (single) {
      add(`src/${featNs}`, featNs, csproj({ aspnet: true, refs: [`../${infraNs}/${infraNs}.csproj`] }));
      hostRefs.push(`../${featNs}/${featNs}.csproj`);
    }
    // ADR-0036 A-704-1: the migrations need the whole model (Infrastructure's DbContext + every context's
    // configuration), so they live in their own project that references Infrastructure and Features. Nothing
    // references it; the EF bundle is built from it. Infrastructure keeps the DbContext, never the migrations.
    const migNs = `${P}.Migrations`;
    for (const k of Object.keys(files)) {
      const m = k.match(new RegExp(`^src/${infraNs.replaceAll(".", "\\.")}/Migrations/(.+)$`));
      if (m) {
        files[`src/${migNs}/${m[1]}`] = files[k];
        delete files[k];
      }
    }
    files[`src/${migNs}/DesignTimeFactory.cs`] = `using ${infraNs};
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;
using Microsoft.Extensions.DependencyInjection;
${[...new Set(usings)].join("\n")}

namespace ${migNs};

public sealed class DesignTimeFactory : IDesignTimeDbContextFactory<DeskDbContext>
{
    public DeskDbContext CreateDbContext(string[] args)
    {
        var services = new ServiceCollection();
${adds.map((a) => `        services.${a}();`).join("\n")}
        using var sp = services.BuildServiceProvider();
        var options = new DbContextOptionsBuilder<DeskDbContext>()
            .UseNpgsql("Host=localhost", o => o.MigrationsAssembly(typeof(DesignTimeFactory).Assembly.GetName().Name))
            .Options;
        return new DeskDbContext(options, sp.GetServices<IModelConfiguration>().ToList());
    }
}
`;
    add(`src/${migNs}`, migNs, csproj({ aspnet: true, refs: hostRefs }));
    const hostNs = `${P}.Api`;
    files[`src/${hostNs}/Program.cs`] = programCs([...new Set(usings)], adds, maps, infraNs, kernelNs);
    add(`src/${hostNs}`, hostNs, csproj({ web: true, refs: hostRefs }));
  }
  const sln = `<Solution>\n${projects.map((p) => `  <Project Path="${p}" />`).join("\n")}\n</Solution>\n`;
  files["Prototype.slnx"] = sln;
  writeTree(root, files);
  const stats = Object.entries(files).filter(([k]) => k.endsWith(".cs"));
  return {
    root,
    edit,
    projects: projects.length,
    csFiles: stats.length,
    csLines: stats.reduce((n, [, v]) => n + v.split("\n").length, 0),
  };
}

// ---------------------------------------------------------------- measuring

function dotnet(cwd, argv) {
  const t0 = process.hrtime.bigint();
  try {
    execFileSync("dotnet", argv, { cwd, stdio: ["ignore", "pipe", "pipe"], encoding: "utf8", maxBuffer: 64 * 1024 * 1024 });
  } catch (e) {
    process.stderr.write(e.stdout ?? "");
    process.stderr.write(e.stderr ?? "");
    throw new Error(`dotnet ${argv.join(" ")} failed in ${cwd}`);
  }
  return Number(process.hrtime.bigint() - t0) / 1e9;
}

const median = (xs) => {
  const s = [...xs].sort((a, b) => a - b);
  return s.length % 2 ? s[(s.length - 1) / 2] : (s[s.length / 2 - 1] + s[s.length / 2]) / 2;
};

function measure(layout) {
  const g = generate(layout);
  const build = ["build", "Prototype.slnx", "-c", "Debug", "--no-restore", "-nologo", "-v:q", "-clp:ErrorsOnly"];
  // Restore is not timed. NuGetAudit off: the vulnerability feed is irrelevant to a throwaway prototype and
  // makes an offline restore from the global package cache fail (NU1900 as error).
  dotnet(g.root, ["restore", "Prototype.slnx", "-nologo", "-v:q", "-p:NuGetAudit=false"]);
  dotnet(g.root, [...build, "--no-incremental"]); // warm-up (JIT, build servers), not counted
  const clean = [], noop = [], body = [], contract = [];
  const bodyPath = join(g.root, g.edit.body);
  const contractPath = join(g.root, g.edit.contract);
  const bodyOrig = readFileSync(bodyPath, "utf8");
  const contractOrig = readFileSync(contractPath, "utf8");
  for (let i = 0; i < RUNS; i++) {
    clean.push(dotnet(g.root, [...build, "--no-incremental"]));
    noop.push(dotnet(g.root, build));
    // Body edit: a different literal inside a method; the public surface is unchanged.
    writeFileSync(bodyPath, bodyOrig.replace("var total = rows.Sum(r => r.Amount);", `var total = rows.Sum(r => r.Amount) + ${i + 1}m;`));
    body.push(dotnet(g.root, build));
    // Contract edit: a new public member on a published contract; the reference assembly changes.
    writeFileSync(contractPath, contractOrig.replace("public sealed record PositionsSummary(int PortfolioId, decimal Total, int Count);",
      `public sealed record PositionsSummary(int PortfolioId, decimal Total, int Count)\n{\n    public int Revision${i} => ${i};\n}`));
    contract.push(dotnet(g.root, build));
    writeFileSync(bodyPath, bodyOrig);
    writeFileSync(contractPath, contractOrig);
    dotnet(g.root, build); // settle back to the original sources before the next clean run
  }
  if (!args.keep) dotnet(g.root, ["build-server", "shutdown"]);
  return { layout, ...g, clean: median(clean), noop: median(noop), body: median(body), contract: median(contract), raw: { clean, noop, body, contract } };
}

const sdk = execFileSync("dotnet", ["--version"], { cwd: repo, encoding: "utf8" }).trim();
console.log(`# vsa-build-times: ${os.cpus()[0].model}, ${os.cpus().length} cores, ${Math.round(os.totalmem() / 2 ** 30)} GB, ${os.platform()} ${os.release()}, .NET SDK ${sdk}`);
console.log(`# ${CONTEXTS.length} contexts x ${SLICES} slices, ${MIGRATIONS} migrations, median of ${RUNS} runs, Debug, warm build servers\n`);
const results = [];
for (const layout of ["horizontal", "features", "per-context"]) {
  const r = measure(layout);
  results.push(r);
  console.error(`${layout}: ${JSON.stringify(r.raw)}`);
}
const f = (s) => `${s.toFixed(2)} s`;
console.log("| Layout | Projects | .cs files | .cs lines | Clean | No-op | Body edit (1 handler) | Contract edit (Positions) |");
console.log("|---|---:|---:|---:|---:|---:|---:|---:|");
for (const r of results) {
  console.log(`| ${r.layout} | ${r.projects} | ${r.csFiles} | ${r.csLines} | ${f(r.clean)} | ${f(r.noop)} | ${f(r.body)} | ${f(r.contract)} |`);
}

// Calibration: the real src/Desk.Api (+ Desk.Data), clean and no-op only. Builds into the usual gitignored
// bin/obj; no source file is edited. Skip with --no-calibrate.
if (args["no-calibrate"] !== "true") {
  const api = ["build", "src/Desk.Api/Desk.Api.csproj", "-c", "Debug", "--no-restore", "-nologo", "-v:q", "-clp:ErrorsOnly"];
  dotnet(repo, ["restore", "src/Desk.Api/Desk.Api.csproj", "-nologo", "-v:q", "-p:NuGetAudit=false"]);
  dotnet(repo, [...api, "--no-incremental"]);
  const clean = [], noop = [];
  for (let i = 0; i < RUNS; i++) {
    clean.push(dotnet(repo, [...api, "--no-incremental"]));
    noop.push(dotnet(repo, api));
  }
  console.error(`calibration: ${JSON.stringify({ clean, noop })}`);
  console.log(`| calibration: real src/Desk.Api + Desk.Data | 2 | 156 | 24629 | ${f(median(clean))} | ${f(median(noop))} | n/a | n/a |`);
}
