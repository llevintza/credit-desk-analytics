using MediatR;

namespace MediatorBenchmark.MediatROption;

// Option (d): MediatR (commercially licensed since v13). Reflection-based registration and dispatch;
// behaviours are open generics added with AddOpenBehavior.
public sealed record MrGetQuote(int PortfolioId, decimal Notional) : IRequest<Quote>;

public sealed class MrGetQuoteHandler : IRequestHandler<MrGetQuote, Quote>
{
    public Task<Quote> Handle(MrGetQuote request, CancellationToken cancellationToken) =>
        Task.FromResult(QuoteMath.Price(new GetQuote(request.PortfolioId, request.Notional)));
}

public sealed class MrValidationBehavior<TRequest, TResponse> : IPipelineBehavior<TRequest, TResponse>
    where TRequest : notnull
{
    public Task<TResponse> Handle(TRequest request, RequestHandlerDelegate<TResponse> next, CancellationToken cancellationToken)
    {
        if (request is MrGetQuote q) QuoteMath.Validate(new GetQuote(q.PortfolioId, q.Notional));
        return next(cancellationToken);
    }
}
