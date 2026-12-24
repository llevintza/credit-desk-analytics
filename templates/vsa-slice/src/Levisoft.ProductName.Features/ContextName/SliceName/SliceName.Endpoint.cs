using Levisoft.ProductName.SharedKernel;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace Levisoft.ProductName.Features.ContextName.SliceName;

// ADR-0036: the endpoint is the only HTTP-aware type in the slice. It binds the request, gets the caller's
// PortfolioScope (ADR-0021, bound through IPortfolioEntitlements), calls the handler and maps the Result.
// OpenAPI metadata is mandatory (ADR-0019); pipeline statuses (401/403/429/503) come from the host's transformer.
internal static class SliceNameEndpoint
{
    public static RouteHandlerBuilder Map(IEndpointRouteBuilder app) =>
#if (isQuery)
        app.MapGet("/api/route-placeholder", async ([AsParameters] SliceNameQuery query, PortfolioScope scope, SliceNameHandler handler, CancellationToken ct) =>
                (await handler.HandleAsync(query, scope, ct)).ToHttpResult())
#else
        app.MapPost("/api/route-placeholder", async (SliceNameCommand command, PortfolioScope scope, SliceNameHandler handler, CancellationToken ct) =>
                (await handler.HandleAsync(command, scope, ct)).ToHttpResult())
#endif
            .WithName("SliceName")
            .WithSummary("TODO: one line for Swagger UI.")
            .WithTags("ContextName")
#if (isQuery)
            .Produces<SliceNameResponse[]>(StatusCodes.Status200OK)
#else
            .Produces<SliceNameResponse>(StatusCodes.Status200OK)
#endif
            .ProducesProblem(StatusCodes.Status400BadRequest);
}
