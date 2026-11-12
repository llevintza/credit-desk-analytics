using System.Diagnostics;
using Desk.Api.Analytics;
using Desk.Api.Audit;
using Desk.Data.App;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Desk.Api.Tests;

/// <summary>
/// ADR-0034 §6 (#649, R651-4): a password spray from many addresses, each at the login limit of 5 attempts a minute,
/// against the audit queue's capacity. Full 500-event batches (the writer's <see cref="AuditWriter.MaxBatch"/>, what it
/// takes without waiting once the queue holds that many) go through the writer's real path: insert, then the bounded
/// evaluation. Every batch carries 500 new addresses and 500 new identifiers, so the waiting keys hit
/// <see cref="AccessAlertEvaluator.MaxPending"/> and the evaluation stays at 32 keys per batch. The timings go to the
/// test output; the assertions are the bound and a ceiling far above them, so a slow CI runner can't flake it.
/// </summary>
[Collection(ApiCollection.Name)]
public sealed class AccessAlertSprayTests(PostgresApiFactory api)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    public const int Batches = 12;

    [Fact]
    public async Task A_many_address_spray_is_written_and_evaluated_in_bounded_time_per_batch()
    {
        var options = AccessAlertEvaluatorTests.Options();
        var evaluator = new AccessAlertEvaluator(options, AccessAlertEvaluatorTests.Retention(), NullLogger<AccessAlertEvaluator>.Instance);
        var at = PostgresApiFactory.Start.AddYears(-1);
        // The writer purges as in production: 6,000 writes trigger the early purge, which keeps rows from `at`.
        var writer = new AuditWriter(new AuditQueue(), api.Services, AnalyticsUnitTests.Config(), api.Services.GetRequiredService<AuditRetention>(),
            NullLogger<AuditWriter>.Instance, await AccessAlertEvaluatorTests.SpentRetentionAsync(api, at), evaluator);

        var timings = new List<double>();
        for (var b = 0; b < Batches; b++)
        {
            var batch = Enumerable.Range(0, AuditWriter.MaxBatch).Select(i => new SignInEvent
            {
                At = at.AddSeconds(b * 12 + i / 50.0),
                SubjectKey = Random.Shared.NextInt64(),
                AddressKey = Random.Shared.NextInt64(),
                Outcome = SignInOutcome.UnknownAccount,
                Known = false,
                UaFamily = "Other/Other",
            }).ToList();
            var started = Stopwatch.GetTimestamp();
            await writer.WriteAsync([], batch, Ct);
            timings.Add(Stopwatch.GetElapsedTime(started).TotalMilliseconds);
        }

        // 1,000 new keys a batch, 32 evaluated: the backlog fills to the bound each batch, then that batch evaluates 32.
        Assert.Equal(AccessAlertEvaluator.MaxPending - options.KeysPerBatch, evaluator.PendingKeys);
        Assert.True(evaluator.DroppedKeys > 0);
        timings.Sort();
        var (median, worst) = (timings[timings.Count / 2], timings[^1]);
        var perSecond = AuditWriter.MaxBatch / (median / 1000);
        TestContext.Current.TestOutputHelper?.WriteLine(
            $"spray: {Batches} batches of {AuditWriter.MaxBatch} events, {options.KeysPerBatch} keys evaluated per batch; "
            + $"insert + evaluate median {median:F0} ms, worst {worst:F0} ms; writer drains ~{perSecond:F0} events/s "
            + $"= {perSecond * 12:F0} addresses at 5 attempts/min each; queue capacity {AuditQueue.Capacity}.");
        // The ceiling: a batch must finish well inside the 30 s flush interval it replaces.
        Assert.True(worst < 10_000, $"a spray batch took {worst:F0} ms");
    }
}
