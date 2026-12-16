namespace MediatorBenchmark;

// One query shape shared by every option, so only the dispatch path differs. The handler work is deliberately
// trivial (a small record built from the request) to isolate the per-request overhead of each mediator.
public sealed record GetQuote(int PortfolioId, decimal Notional);

public sealed record Quote(int PortfolioId, decimal Notional, decimal Price);

public static class QuoteMath
{
    public static Quote Price(GetQuote q) => new(q.PortfolioId, q.Notional, q.Notional * 1.0025m);

    // The "validation" step every option runs once per request, as a pipeline behaviour or by hand.
    public static void Validate(GetQuote q)
    {
        if (q.PortfolioId <= 0) throw new ArgumentOutOfRangeException(nameof(q), "PortfolioId must be positive.");
    }
}
