namespace MediatorBenchmark.WolverineOption;

// Option (c): Wolverine used as an in-process mediator (IMessageBus.InvokeAsync). Handlers are found by naming
// convention and Wolverine generates the dispatch code at runtime (or ahead of time with its codegen command);
// middleware is a Before method applied by policy.
public sealed record WvGetQuote(int PortfolioId, decimal Notional);

public static class WvGetQuoteHandler
{
    public static Quote Handle(WvGetQuote request) => QuoteMath.Price(new GetQuote(request.PortfolioId, request.Notional));
}

public static class WvValidationMiddleware
{
    public static void Before(WvGetQuote request) => QuoteMath.Validate(new GetQuote(request.PortfolioId, request.Notional));
}
