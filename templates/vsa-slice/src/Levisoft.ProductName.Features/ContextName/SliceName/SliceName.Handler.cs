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
// ADR-0021 / ADR-0036 §2: ContextNameAggregate implements IPortfolioOwned, so it is loaded only through
// db.Owned<T>(scope) (rule A10 forbids db.Set<T>() for it). The scope is part of the load
// (WHERE id = @id AND portfolio_id = ANY(@portfolios)), so an aggregate in a portfolio outside the caller's scope is
// never loaded and answers NotFound, exactly like a missing id (no 403 that would confirm it exists). The portfolio
// comes from the stored row, never from the request.
internal sealed class SliceNameHandler(DeskDbContext db, TimeProvider clock)
{
    public async Task<Result<SliceNameResponse>> HandleAsync(SliceNameCommand command, PortfolioScope scope, CancellationToken ct)
    {
        if (SliceNameValidator.Validate(command) is { } error) return error;
        var aggregate = await db.Owned<ContextNameAggregate>(scope)
            .SingleOrDefaultAsync(x => x.Id == command.Id, ct);
        if (aggregate is null) return Error.NotFound("id", "No such item.");
        var changed = aggregate.Change(command.Amount, clock.GetUtcNow());
        if (changed.Error is { } invariant) return invariant;
        await db.SaveChangesAsync(ct);
        return new SliceNameResponse(aggregate.Id, aggregate.Amount);
    }
}
#endif
