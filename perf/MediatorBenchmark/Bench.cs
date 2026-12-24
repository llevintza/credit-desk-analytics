using BenchmarkDotNet.Attributes;
using BenchmarkDotNet.Running;
using MediatorBenchmark.MediatROption;
using MediatorBenchmark.SourceGen;
using MediatorBenchmark.WolverineOption;
using MediatR;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Wolverine;

namespace MediatorBenchmark;

// ADR-0036 point 3 (#692): per-request overhead and allocations of each mediator option for one query with one
// validation step, the way an endpoint calls it: a fresh DI scope per request (ASP.NET Core opens one per
// request), resolve, dispatch, await. "Direct" is option (a) and the baseline; the others add their dispatch.
// Local only, no database, not part of CreditDesk.slnx or any CI job.
//
//   dotnet run -c Release --project perf/MediatorBenchmark -- --filter '*'
[MemoryDiagnoser]
public class Bench
{
    private static readonly GetQuote Query = new(7, 1_000_000m);

    private IServiceProvider _direct = null!;
    private IServiceProvider _sourceGen = null!;
    private IServiceProvider _mediatR = null!;
    private IHost _wolverine = null!;

    [GlobalSetup]
    public async Task Setup()
    {
        _direct = new ServiceCollection()
            .AddScoped<GetQuoteHandler>()
            .AddScoped<ValidatingGetQuoteHandler>()
            .BuildServiceProvider();

        var sg = new ServiceCollection();
        sg.AddMediator((Mediator.MediatorOptions o) =>
        {
            o.ServiceLifetime = ServiceLifetime.Scoped;
            o.PipelineBehaviors = [typeof(SgValidationBehavior<,>)];
        });
        _sourceGen = sg.BuildServiceProvider();

        var mr = new ServiceCollection().AddLogging();
        mr.AddMediatR(cfg =>
        {
            cfg.RegisterServicesFromAssemblyContaining<MrGetQuoteHandler>();
            cfg.AddOpenBehavior(typeof(MrValidationBehavior<,>));
        });
        _mediatR = mr.BuildServiceProvider();

        _wolverine = Host.CreateDefaultBuilder()
            .ConfigureLogging(l => l.SetMinimumLevel(LogLevel.Warning))
            .UseWolverine(opts =>
            {
                opts.ApplicationAssembly = typeof(WvGetQuoteHandler).Assembly;
                opts.Durability.Mode = DurabilityMode.MediatorOnly;
                opts.Policies.AddMiddleware(typeof(WvValidationMiddleware), chain => chain.MessageType == typeof(WvGetQuote));
            })
            .Build();
        await _wolverine.StartAsync();
    }

    [GlobalCleanup]
    public async Task Cleanup()
    {
        await _wolverine.StopAsync();
        _wolverine.Dispose();
    }

    [Benchmark(Baseline = true, Description = "(a) direct handler, no validation")]
    public async Task<Quote> DirectBare()
    {
        await using var scope = _direct.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<GetQuoteHandler>().HandleAsync(Query, CancellationToken.None);
    }

    [Benchmark(Description = "(a) direct handler + hand-written validation")]
    public async Task<Quote> DirectValidated()
    {
        await using var scope = _direct.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<ValidatingGetQuoteHandler>().HandleAsync(Query, CancellationToken.None);
    }

    [Benchmark(Description = "(b) source-generated mediator + behaviour")]
    public async Task<Quote> SourceGenerated()
    {
        await using var scope = _sourceGen.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<Mediator.IMediator>()
            .Send(new SgGetQuote(Query.PortfolioId, Query.Notional), CancellationToken.None);
    }

    [Benchmark(Description = "(c) Wolverine InvokeAsync + middleware")]
    public async Task<Quote> WolverineInvoke()
    {
        await using var scope = _wolverine.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<IMessageBus>()
            .InvokeAsync<Quote>(new WvGetQuote(Query.PortfolioId, Query.Notional), CancellationToken.None);
    }

    [Benchmark(Description = "(d) MediatR + behaviour")]
    public async Task<Quote> MediatRSend()
    {
        await using var scope = _mediatR.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<IMediator>()
            .Send(new MrGetQuote(Query.PortfolioId, Query.Notional), CancellationToken.None);
    }

    public static void Main(string[] args) => BenchmarkSwitcher.FromAssembly(typeof(Bench).Assembly).Run(args);
}
