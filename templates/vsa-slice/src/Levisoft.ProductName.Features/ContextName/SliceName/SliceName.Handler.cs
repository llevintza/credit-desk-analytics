#if (isQuery)
using Dapper;
using Levisoft.ProductName.Infrastructure.Data;
#else
using Levisoft.ProductName.Features.ContextName.Domain;
using Levisoft.ProductName.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
#endif
using Levisoft.ProductName.SharedKernel;

namespace Levisoft.ProductName.Features.ContextName.SliceName;

// ADR-0036: no HttpContext here (architecture test). The portfolio scope arrives as a parameter and is applied in SQL.
#if (isQuery)
// Read side: a projection to the response DTO; never loads an aggregate. Values are parameters only.
internal sealed class SliceNameHandler(IDbConnectionFactory db)
{
    public async Task<Result<SliceNameResponse[]>> HandleAsync(SliceNameQuery query, PortfolioScope scope, CancellationToken ct)
    {
        if (SliceNameValidator.Validate(query) is { } error) return error;
        await using var conn = await db.OpenAsync(ct);
        var rows = await conn.QueryAsync<SliceNameResponse>(new CommandDefinition(
            "select id as Id, amount as Amount from app.todo where portfolio_id = ANY(@portfolios) order by id offset @offset limit @take",
            new { portfolios = scope.Ids, offset = query.Offset, take = query.Take },
            cancellationToken: ct));
        return rows.ToArray();
    }
}
#else
// Write side: one aggregate, one unit of work; domain events are dispatched after SaveChanges by the DbContext.
internal sealed class SliceNameHandler(DeskDbContext db, TimeProvider clock)
{
    public async Task<Result<SliceNameResponse>> HandleAsync(SliceNameCommand command, PortfolioScope scope, CancellationToken ct)
    {
        if (SliceNameValidator.Validate(command) is { } error) return error;
        if (!scope.Contains(command.PortfolioId)) return Error.Forbidden("portfolio", "Not entitled to this portfolio.");
        var aggregate = await db.Set<ContextNameAggregate>().SingleOrDefaultAsync(x => x.Id == command.Id, ct);
        if (aggregate is null) return Error.NotFound("id", "No such item.");
        var changed = aggregate.Change(command.Amount, clock.GetUtcNow());
        if (changed.Error is { } invariant) return invariant;
        await db.SaveChangesAsync(ct);
        return new SliceNameResponse(aggregate.Id, aggregate.Amount);
    }
}
#endif
