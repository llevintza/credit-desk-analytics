using Desk.Api.Analytics;
using Desk.Api.Audit;
using Desk.Api.Retention;
using Desk.Data.App;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

namespace Desk.Api.Tests;

/// <summary>README §7.2: audit writes never block or fail the request path.</summary>
public sealed class AuditTests
{
    private static IConfiguration Flush(int? seconds) => new ConfigurationBuilder()
        .AddInMemoryCollection(new Dictionary<string, string?> { [AuditWriter.FlushConfigKey] = seconds?.ToString() })
        .Build();

    /// <summary>The writer's sign-in retention; these tests write no sign-in events, so it never purges here.</summary>
    internal static SignInEventRetention SignIns() =>
        new(AnalyticsUnitTests.Config(), new FakeTimeProvider(PostgresApiFactory.Start), NullLogger<SignInEventRetention>.Instance);

    /// <summary>The writer's alert evaluator; with no sign-in events and nothing pending it never runs.</summary>
    internal static AccessAlertEvaluator Alerts() =>
        new(AccessAlertEvaluatorTests.Options(), SignIns(), NullLogger<AccessAlertEvaluator>.Instance);

    internal static AuditRetention Retention(string? days = null, TimeProvider? time = null) => new(
        new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { [AuditRetention.DaysConfigKey] = days }).Build(),
        time ?? TimeProvider.System, NullLogger<AuditRetention>.Instance);

    /// <summary>A pooled factory pointed at a closed port: every query fails fast.</summary>
    private static ServiceProvider DeadDatabase()
    {
        var services = new ServiceCollection();
        services.AddPooledDbContextFactory<AppDbContext>(o => o.UseNpgsql("Host=127.0.0.1;Port=1;Database=none;Username=none;Timeout=1"));
        return services.BuildServiceProvider();
    }

    [Theory]
    [InlineData(null, 90)]
    [InlineData("", 90)]
    [InlineData("0", 90)]
    [InlineData("-7", 90)]
    [InlineData("ninety", 90)]
    [InlineData("36501", 90)]
    [InlineData("1", 1)]
    [InlineData("30", 30)]
    [InlineData("36500", 36500)]
    public void Retention_window_defaults_to_90_days(string? value, int expectedDays)
    {
        Assert.Equal(TimeSpan.FromDays(expectedDays), Retention(value).Window);
    }

    [Fact]
    public async Task A_failed_purge_is_retried_next_interval_not_on_every_write()
    {
        await using var sp = DeadDatabase();
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 10, 8, 12, 0, 0, TimeSpan.Zero));
        var retention = Retention(time: time);
        await using var db = await sp.GetRequiredService<IDbContextFactory<AppDbContext>>().CreateDbContextAsync(TestContext.Current.CancellationToken);

        // The first call after start purges (and fails here); the next calls don't touch the database.
        await Assert.ThrowsAnyAsync<Exception>(() => retention.PurgeIfDueAsync(db, TestContext.Current.CancellationToken));
        Assert.Null(await retention.PurgeIfDueAsync(db, TestContext.Current.CancellationToken));

        time.Advance(AuditRetention.PurgeInterval - TimeSpan.FromSeconds(1));
        Assert.Null(await retention.PurgeIfDueAsync(db, TestContext.Current.CancellationToken));
        time.Advance(TimeSpan.FromSeconds(1));
        await Assert.ThrowsAnyAsync<Exception>(() => retention.PurgeIfDueAsync(db, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Concurrent_callers_claim_one_purge_per_interval()
    {
        await using var sp = DeadDatabase();
        var retention = Retention();
        var contexts = sp.GetRequiredService<IDbContextFactory<AppDbContext>>();

        var calls = Enumerable.Range(0, 16).Select(_ => Task.Run(async () =>
        {
            await using var db = await contexts.CreateDbContextAsync(TestContext.Current.CancellationToken);
            try { return await retention.PurgeIfDueAsync(db, TestContext.Current.CancellationToken) is null ? "skipped" : "purged"; }
            catch (Exception ex) when (ex is not OperationCanceledException) { return "purged"; } // reached the (dead) database
        }, TestContext.Current.CancellationToken));

        var outcomes = await Task.WhenAll(calls);
        Assert.Single(outcomes, o => o == "purged");
    }

    [Fact]
    public async Task The_writer_logs_a_failed_or_cancelled_purge_instead_of_throwing()
    {
        await using var sp = DeadDatabase();
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 10, 8, 12, 0, 0, TimeSpan.Zero));
        var writer = new AuditWriter(new AuditQueue(), sp, Flush(0), Retention(time: time), NullLogger<AuditWriter>.Instance, SignIns(), Alerts());
        await using var db = await sp.GetRequiredService<IDbContextFactory<AppDbContext>>().CreateDbContextAsync(TestContext.Current.CancellationToken);

        await writer.PurgeAsync(db, TestContext.Current.CancellationToken); // connection refused: logged
        time.Advance(AuditRetention.PurgeInterval);
        await writer.PurgeAsync(db, new CancellationToken(canceled: true)); // shutting down: quiet
        await writer.PurgeAsync(db, TestContext.Current.CancellationToken); // not due: no-op
    }

    [Theory]
    [InlineData(null, 30)]
    [InlineData("-1", 30)]
    [InlineData("soon", 30)]
    [InlineData("0", 0)]
    [InlineData("5", 5)]
    public void Flush_interval_defaults_to_30_seconds(string? value, int expected)
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { [AuditWriter.FlushConfigKey] = value }).Build();
        var writer = new AuditWriter(new AuditQueue(), new ServiceCollection().BuildServiceProvider(), config, Retention(), NullLogger<AuditWriter>.Instance, SignIns(), Alerts());
        Assert.Equal(TimeSpan.FromSeconds(expected), writer.FlushInterval);
    }

    [Fact]
    public async Task A_full_batch_is_written_without_waiting_for_the_interval()
    {
        var services = new ServiceCollection();
        services.AddPooledDbContextFactory<AppDbContext>(o => o.UseNpgsql("Host=127.0.0.1;Port=1;Database=none;Username=none;Timeout=1"));
        await using var sp = services.BuildServiceProvider();
        var queue = new AuditQueue();
        for (var i = 0; i < AuditWriter.MaxBatch; i++) queue.Enqueue(Entry());
        var writer = new AuditWriter(queue, sp, Flush(3600), Retention(), NullLogger<AuditWriter>.Instance, SignIns(), Alerts());

        await writer.StartAsync(TestContext.Current.CancellationToken);
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (queue.Reader.Count > 0 && DateTime.UtcNow < deadline) await Task.Delay(10, TestContext.Current.CancellationToken);
        Assert.Equal(0, queue.Reader.Count); // drained long before the 1 h interval
        await writer.StopAsync(TestContext.Current.CancellationToken);
    }

    private static AuditEntry Entry(string kind = AuditKinds.Request) =>
        new() { At = DateTimeOffset.UnixEpoch, Kind = kind, Endpoint = "GET /api/me", Status = 200 };

    [Fact]
    public void A_full_queue_drops_and_counts_instead_of_blocking()
    {
        var queue = new AuditQueue(capacity: 2);
        for (var i = 0; i < 5; i++) queue.Enqueue(Entry());
        Assert.Equal(3, queue.Dropped);
    }

    [Fact]
    public void Enqueue_truncates_long_values_and_measures_ms()
    {
        var queue = new AuditQueue();
        queue.Enqueue(AuditKinds.LoginFailure, new string('u', 300), new string('e', 300), 401,
            System.Diagnostics.Stopwatch.GetTimestamp(), TimeProvider.System, rows: 3, cache: "HIT");
        Assert.True(queue.Reader.TryRead(out var item));
        var e = item.Audit;
        Assert.Equal(256, e!.UserName!.Length);
        Assert.Equal(256, e.Endpoint.Length);
        Assert.Equal(3, e.Rows);
        Assert.Equal("HIT", e.Cache);
        Assert.InRange(e.Ms, 0, 1000);
    }

    [Fact]
    public async Task A_failed_write_is_logged_and_dropped_not_thrown()
    {
        var services = new ServiceCollection();
        services.AddPooledDbContextFactory<AppDbContext>(o => o.UseNpgsql("Host=127.0.0.1;Port=1;Database=none;Username=none;Timeout=1"));
        await using var sp = services.BuildServiceProvider();
        var writer = new AuditWriter(new AuditQueue(), sp, Flush(0), Retention(), NullLogger<AuditWriter>.Instance, SignIns(), Alerts());

        var batch = new List<AuditEntry> { Entry(), Entry() };
        await writer.WriteAsync(batch, TestContext.Current.CancellationToken);
        Assert.Empty(batch);
    }

    [Fact]
    public async Task A_cancelled_write_is_dropped_quietly()
    {
        var services = new ServiceCollection();
        services.AddPooledDbContextFactory<AppDbContext>(o => o.UseNpgsql("Host=127.0.0.1;Port=1;Database=none;Username=none"));
        await using var sp = services.BuildServiceProvider();
        var writer = new AuditWriter(new AuditQueue(), sp, Flush(0), Retention(), NullLogger<AuditWriter>.Instance, SignIns(), Alerts());

        var batch = new List<AuditEntry> { Entry() };
        await writer.WriteAsync(batch, new CancellationToken(canceled: true));
        Assert.Empty(batch);
        await writer.WriteAsync([], TestContext.Current.CancellationToken); // empty batch is a no-op
    }

    [Fact]
    public async Task The_writer_survives_failed_writes_and_stops_cleanly()
    {
        var services = new ServiceCollection();
        services.AddPooledDbContextFactory<AppDbContext>(o => o.UseNpgsql("Host=127.0.0.1;Port=1;Database=none;Username=none;Timeout=1"));
        await using var sp = services.BuildServiceProvider();
        var queue = new AuditQueue();
        var writer = new AuditWriter(queue, sp, Flush(0), Retention(), NullLogger<AuditWriter>.Instance, SignIns(), Alerts());

        await writer.StartAsync(TestContext.Current.CancellationToken);
        queue.Enqueue(Entry());
        while (queue.Reader.Count > 0) await Task.Delay(10, TestContext.Current.CancellationToken);
        await writer.StopAsync(TestContext.Current.CancellationToken);
        Assert.True(writer.ExecuteTask!.IsCompletedSuccessfully);
    }
    [Theory]
    [InlineData(false, true, nameof(SignInEventRetention))]
    [InlineData(true, false, nameof(AccessAlertEvaluator))]
    public void A_host_without_the_sign_in_retention_or_the_alert_evaluator_fails_to_start(bool signIns, bool alerts, string missing)
    {
        // R668-4 (#669): both used to be optional, so a host that forgot either built fine and never purged sign-in
        // events or never ran the breach heuristics. Now resolving the writer fails, and the host fails at start-up.
        using var sp = WriterHost(signIns, alerts).BuildServiceProvider();
        var ex = Assert.Throws<InvalidOperationException>(() => sp.GetServices<Microsoft.Extensions.Hosting.IHostedService>().ToList());
        Assert.Contains(missing, ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_host_with_both_registrations_resolves_the_writer()
    {
        using var sp = WriterHost(signIns: true, alerts: true).BuildServiceProvider(new ServiceProviderOptions { ValidateOnBuild = true });
        Assert.IsType<AuditWriter>(Assert.Single(sp.GetServices<Microsoft.Extensions.Hosting.IHostedService>()));
    }

    /// <summary>The writer's registrations as Program.cs makes them, with either dependency left out.</summary>
    private static ServiceCollection WriterHost(bool signIns, bool alerts)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(Flush(0));
        services.AddSingleton<TimeProvider>(new FakeTimeProvider(PostgresApiFactory.Start));
        services.AddSingleton<AuditQueue>();
        services.AddSingleton<AuditRetention>();
        services.AddSingleton<AccessAlertOptions>();
        if (signIns) services.AddRetentionSlot<SignInEventRetention>();
        if (alerts) services.AddSingleton(sp => new AccessAlertEvaluator(sp.GetRequiredService<AccessAlertOptions>(),
            sp.GetService<SignInEventRetention>() ?? SignIns(), sp.GetRequiredService<ILogger<AccessAlertEvaluator>>()));
        services.AddHostedService<AuditWriter>();
        return services;
    }
}
