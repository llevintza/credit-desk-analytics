using Mediator;

namespace MediatorBenchmark.SourceGen;

// Option (b): the MIT source-generated mediator. Dispatch code is generated at compile time (no reflection),
// so it is trimming- and Native-AOT-friendly; behaviours are registered in MediatorOptions.
public sealed record SgGetQuote(int PortfolioId, decimal Notional) : IRequest<Quote>;

public sealed class SgGetQuoteHandler : IRequestHandler<SgGetQuote, Quote>
{
    public ValueTask<Quote> Handle(SgGetQuote request, CancellationToken cancellationToken) =>
        ValueTask.FromResult(QuoteMath.Price(new GetQuote(request.PortfolioId, request.Notional)));
}

public sealed class SgValidationBehavior<TMessage, TResponse> : IPipelineBehavior<TMessage, TResponse>
    where TMessage : notnull, IMessage
{
    public ValueTask<TResponse> Handle(TMessage message, MessageHandlerDelegate<TMessage, TResponse> next, CancellationToken cancellationToken)
    {
        if (message is SgGetQuote q) QuoteMath.Validate(new GetQuote(q.PortfolioId, q.Notional));
        return next(message, cancellationToken);
    }
}
