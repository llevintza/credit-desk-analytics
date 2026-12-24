namespace MediatorBenchmark;

// Option (a): no mediator. The endpoint resolves the handler from DI and calls it; validation, logging and
// spans are an endpoint filter or a decorator written by hand.
public sealed class GetQuoteHandler
{
    public ValueTask<Quote> HandleAsync(GetQuote query, CancellationToken ct) => ValueTask.FromResult(QuoteMath.Price(query));
}

// The hand-written equivalent of one pipeline behaviour: validate, then call the handler.
public sealed class ValidatingGetQuoteHandler(GetQuoteHandler inner)
{
    public ValueTask<Quote> HandleAsync(GetQuote query, CancellationToken ct)
    {
        QuoteMath.Validate(query);
        return inner.HandleAsync(query, ct);
    }
}
