using System.Data.Common;
using System.Net;
using System.Net.Http.Json;
using Desk.Api.AccessRequests;
using Desk.Data;
using Desk.Data.App;
using Desk.Data.Auth;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using Npgsql;

namespace Desk.Api.Tests;

/// <summary>
/// ADR-0029 §4, #542: the access-request retention purge on the ADR-0022 pattern. Due at most once a day per process;
/// run after an access-request insert or an admin decision, and by the idle timer, whose checks touch the database
/// only when a purge is due; never at start-up. A failure is logged, keeps committed batches, and is retried per the
/// ADR-0022 rules. The purge is table-wide, so every database test runs on its own migrated database in the shared
/// container (Testcontainers only; no real account is ever touched).
/// </summary>
[Collection(ApiCollection.Name)]
public sealed class AccessRequestRetentionTests(PostgresApiFactory api)
{
    private static readonly DateTimeOffset Now = PostgresApiFactory.Start;
    private static readonly TimeSpan Window = TimeSpan.FromDays(AccessRequestRetention.DefaultDays);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private async Task<string> IsolatedDatabaseAsync()
    {
        var cs = new NpgsqlConnectionStringBuilder(api.ConnectionString) { Database = $"retention_{Guid.NewGuid():N}" }.ConnectionString;
        await using (var conn = new NpgsqlConnection(api.ConnectionString))
        {
            await conn.OpenAsync(Ct);
            await using var cmd = new NpgsqlCommand($"CREATE DATABASE \"{new NpgsqlConnectionStringBuilder(cs).Database}\"", conn);
            await cmd.ExecuteNonQueryAsync(Ct);
        }
        await using var db = Context(cs);
        await db.Database.MigrateAsync(Ct);
        return cs;
    }

    private static AppDbContext Context(string cs, params IInterceptor[] interceptors) => new(new DbContextOptionsBuilder<AppDbContext>()
        .UseNpgsql(cs, n => n.MigrationsHistoryTable("__ef_migrations_history", AppDbContext.Schema))
        .AddInterceptors(interceptors).Options);

    internal static AccessRequestRetention Retention(TimeProvider time, string? days = null, ILogger<AccessRequestRetention>? logger = null, int batchSize = 500) =>
        new(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { [AccessRequestRetention.DaysConfigKey] = days }).Build(),
            time, logger ?? new CapturingLogger<AccessRequestRetention>())
        { BatchSize = batchSize };

    private static async Task<long> PendingAsync(string cs, DateTimeOffset createdAt)
    {
        await using var db = Context(cs);
        var row = new AccessRequest { Email = $"r-{Guid.NewGuid():N}@example.com", Status = AccessRequestStatus.Pending, CreatedAt = createdAt };
        db.AccessRequests.Add(row);
        await db.SaveChangesAsync(Ct);
        return row.Id;
    }

    private static async Task<Guid> AccountAsync(string cs, DateTimeOffset expiresAt, bool demo)
    {
        var id = Guid.NewGuid();
        var email = $"u-{id:N}@example.com";
        await using var db = Context(cs);
        db.Users.Add(new DeskUser
        {
            Id = id,
            UserName = email,
            NormalizedUserName = email.ToUpperInvariant(),
            Email = email,
            NormalizedEmail = email.ToUpperInvariant(),
            SecurityStamp = Guid.NewGuid().ToString("N"),
            ExpiresAt = expiresAt,
            IsDemo = demo,
        });
        db.UserRoles.Add(new IdentityUserRole<Guid> { UserId = id, RoleId = Roles.ViewerId });
        await db.SaveChangesAsync(Ct);
        return id;
    }

    private static async Task<int> RequestCountAsync(string cs)
    {
        await using var db = Context(cs);
        return await db.AccessRequests.CountAsync(Ct);
    }

    private static async Task<bool> AccountExistsAsync(string cs, Guid id)
    {
        await using var db = Context(cs);
        return await db.Users.AnyAsync(u => u.Id == id, Ct);
    }

    [Theory]
    [InlineData(null, 30, false)]
    [InlineData("", 30, false)]
    [InlineData("1", 1, false)]
    [InlineData("7", 7, false)]
    [InlineData("365", 365, false)]
    [InlineData("0", 30, true)]
    [InlineData("-3", 30, true)]
    [InlineData("366", 30, true)]
    [InlineData("1.5", 30, true)]
    [InlineData("a month", 30, true)]
    public void The_window_is_whole_days_from_1_to_365_and_anything_else_keeps_30_with_a_warning(string? value, int days, bool warned)
    {
        var logger = new CapturingLogger<AccessRequestRetention>();
        var retention = Retention(TimeProvider.System, value, logger);

        Assert.Equal(TimeSpan.FromDays(days), retention.Window);
        Assert.Equal(warned, logger.Lines.Any(l => l.Level == LogLevel.Warning && l.Text.Contains(AccessRequestRetention.DaysConfigKey)));
    }

    [Fact]
    public async Task A_purge_is_due_once_a_day_and_a_check_that_is_not_due_never_opens_a_connection()
    {
        var cs = await IsolatedDatabaseAsync();
        var time = new FakeTimeProvider(Now);
        var retention = Retention(time);
        await PendingAsync(cs, Now - Window - TimeSpan.FromSeconds(1));
        await PendingAsync(cs, Now - Window); // exactly the window old: kept
        var connections = new DbConnectionCounter();

        await using (var db = Context(cs, connections))
            Assert.Equal(new AccessRequestPurgeResult(1, 0), await retention.PurgeIfDueAsync(db, AccessRequestRetention.PurgeBudget, false, Ct));
        var opened = connections.Opened;

        await PendingAsync(cs, Now - Window - TimeSpan.FromDays(1));
        time.Advance(TimeSpan.FromHours(23) + TimeSpan.FromMinutes(59));
        await using (var db = Context(cs, connections))
            Assert.Null(await retention.PurgeIfDueAsync(db, AccessRequestRetention.PurgeBudget, false, Ct));
        Assert.Equal(opened, connections.Opened);
        Assert.Equal(2, await RequestCountAsync(cs));

        time.Advance(TimeSpan.FromMinutes(1)); // 24 h after the last purge: the row that was exactly the window old goes too
        await using (var db = Context(cs, connections))
            Assert.Equal(new AccessRequestPurgeResult(2, 0), await retention.PurgeIfDueAsync(db, AccessRequestRetention.PurgeBudget, false, Ct));
        Assert.Equal(0, await RequestCountAsync(cs));
    }

    [Fact]
    public async Task Out_of_budget_the_slot_is_released_so_the_next_write_carries_on()
    {
        var cs = await IsolatedDatabaseAsync();
        var time = new FakeTimeProvider(Now);
        var retention = Retention(time, batchSize: 1);
        for (var i = 0; i < 3; i++) await PendingAsync(cs, Now - Window - TimeSpan.FromDays(1 + i));
        var slow = new OnDelete(_ => time.Advance(TimeSpan.FromSeconds(6))); // each DELETE eats the whole 5 s budget

        await using var db = Context(cs, slow);
        Assert.Equal(1, (await retention.PurgeIfDueAsync(db, AccessRequestRetention.PurgeBudget, false, Ct))!.Requests);
        Assert.Equal(1, (await retention.PurgeIfDueAsync(db, AccessRequestRetention.PurgeBudget, false, Ct))!.Requests); // right away
        Assert.Equal(1, (await retention.PurgeIfDueAsync(db, AccessRequestRetention.PurgeBudget, false, Ct))!.Requests);
        // The third batch was full, so one more short pass confirms nothing is left, then the slot is kept.
        Assert.Equal(0, (await retention.PurgeIfDueAsync(db, AccessRequestRetention.PurgeBudget, false, Ct))!.Requests);
        Assert.Null(await retention.PurgeIfDueAsync(db, AccessRequestRetention.PurgeBudget, false, Ct));
        Assert.Equal(0, await RequestCountAsync(cs));
    }

    [Fact]
    public async Task A_failed_write_purge_is_logged_keeps_its_committed_batches_and_waits_for_the_next_interval()
    {
        var cs = await IsolatedDatabaseAsync();
        var time = new FakeTimeProvider(Now);
        var retention = Retention(time, batchSize: 1);
        for (var i = 0; i < 3; i++) await PendingAsync(cs, Now - Window - TimeSpan.FromDays(1 + i));
        var deletes = 0;
        var failing = new OnDelete(_ =>
        {
            if (++deletes == 2) throw new InvalidOperationException("simulated failure in the second batch");
        });
        var loggers = new CapturingLoggerFactory();

        await using (var db = Context(cs, failing))
            await retention.PurgeAfterWriteAsync(db, loggers, Ct); // never throws into the caller

        Assert.Equal(2, await RequestCountAsync(cs)); // the first batch committed on its own
        Assert.Contains(loggers.Lines, l => l.Level == LogLevel.Warning && l.Text.Contains("purge failed"));
        await using (var db = Context(cs))
            Assert.Null(await retention.PurgeIfDueAsync(db, AccessRequestRetention.PurgeBudget, false, Ct)); // slot kept: no retry on every write
        time.Advance(AccessRequestRetention.PurgeInterval);
        await using (var db = Context(cs))
            Assert.Equal(2, (await retention.PurgeIfDueAsync(db, AccessRequestRetention.PurgeBudget, false, Ct))!.Requests);
    }

    [Fact]
    public async Task A_cancelled_write_purge_is_quiet()
    {
        var cs = await IsolatedDatabaseAsync();
        var retention = Retention(new FakeTimeProvider(Now));
        await PendingAsync(cs, Now - Window - TimeSpan.FromDays(1));
        var loggers = new CapturingLoggerFactory();
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();

        await using (var db = Context(cs))
            await retention.PurgeAfterWriteAsync(db, loggers, cancelled.Token);

        Assert.Empty(loggers.Lines);
        Assert.Equal(1, await RequestCountAsync(cs));
    }

    private static ServiceProvider Services(string cs, params IInterceptor[] interceptors)
    {
        var services = new ServiceCollection();
        services.AddPooledDbContextFactory<AppDbContext>(o => o
            .UseNpgsql(cs, n => n.MigrationsHistoryTable("__ef_migrations_history", AppDbContext.Schema))
            .AddInterceptors(interceptors));
        return services.BuildServiceProvider();
    }

    private static AccessRequestPurgeTimer Timer(IServiceProvider services, AccessRequestRetention retention, TimeProvider time,
        ILogger<AccessRequestPurgeTimer> logger, string? checkMinutes = null) => new(services,
        new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { [AccessRequestPurgeTimer.CheckConfigKey] = checkMinutes }).Build(),
        retention, time, logger);

    [Theory]
    [InlineData(null, 60)]
    [InlineData("0", 60)]
    [InlineData("1441", 60)]
    [InlineData("soon", 60)]
    [InlineData("1", 1)]
    [InlineData("1440", 1440)]
    public void The_timer_checks_on_the_audit_check_interval(string? value, int minutes)
    {
        using var timer = Timer(new ServiceCollection().BuildServiceProvider(), Retention(TimeProvider.System), TimeProvider.System,
            new CapturingLogger<AccessRequestPurgeTimer>(), value);
        Assert.Equal(TimeSpan.FromMinutes(minutes), timer.CheckEvery);
    }

    [Fact]
    public async Task The_timer_never_touches_the_database_at_start_and_purges_once_a_day_while_nobody_writes()
    {
        var cs = await IsolatedDatabaseAsync();
        var time = new FakeTimeProvider(Now);
        var expiredDemo = await AccountAsync(cs, Now - Window - TimeSpan.FromSeconds(1), demo: true);
        var cliViewer = await AccountAsync(cs, Now - TimeSpan.FromDays(400), demo: false);
        await PendingAsync(cs, Now - Window - TimeSpan.FromDays(2));
        var connections = new DbConnectionCounter();
        await using var sp = Services(cs, connections);
        var logger = new CapturingLogger<AccessRequestPurgeTimer>();
        using var timer = Timer(sp, Retention(time), time, logger);

        await timer.StartAsync(Ct);
        Assert.Equal(0, connections.Opened); // a cold start never wakes the database
        time.Advance(timer.CheckEvery);
        await AuditPurgeTimerTests.WaitForAsync(() => timer.Checks == 1, logger);
        Assert.Contains(logger.Lines, l => l.Text.StartsWith("Purged 1 access requests and 1 demo accounts"));
        Assert.False(await AccountExistsAsync(cs, expiredDemo));
        Assert.True(await AccountExistsAsync(cs, cliViewer)); // created by the CLI: never purged

        var opened = connections.Opened;
        for (var check = 2; check <= 24; check++)
        {
            time.Advance(timer.CheckEvery);
            await AuditPurgeTimerTests.WaitForAsync(() => timer.Checks == check, logger);
        }
        Assert.Equal(opened, connections.Opened); // 23 hourly checks, none due, no connection
        time.Advance(timer.CheckEvery);
        await AuditPurgeTimerTests.WaitForAsync(() => timer.Checks == 25, logger);
        Assert.True(connections.Opened > opened); // 24 h later: due again
        await timer.StopAsync(Ct);
    }

    [Fact]
    public async Task A_failed_timer_purge_is_retried_at_the_next_check_at_most_twice_then_the_next_day()
    {
        var services = new ServiceCollection();
        services.AddPooledDbContextFactory<AppDbContext>(o => o.UseNpgsql("Host=127.0.0.1;Port=1;Database=none;Username=none;Timeout=1"));
        await using var sp = services.BuildServiceProvider();
        var time = new FakeTimeProvider(Now);
        var logger = new CapturingLogger<AccessRequestPurgeTimer>();
        using var timer = Timer(sp, Retention(time), time, logger);

        await timer.StartAsync(Ct);
        for (var check = 1; check <= 3; check++)
        {
            time.Advance(timer.CheckEvery);
            await AuditPurgeTimerTests.WaitForAsync(() => timer.Checks == check, logger);
        }
        Assert.Equal(3, logger.Lines.Count(l => l.Text.Contains("purge failed")));
        for (var check = 4; check <= 26; check++) // the third failure kept the slot: no attempt for 24 h
        {
            time.Advance(timer.CheckEvery);
            await AuditPurgeTimerTests.WaitForAsync(() => timer.Checks == check, logger);
        }
        Assert.Equal(3, logger.Lines.Count(l => l.Text.Contains("purge failed")));
        time.Advance(timer.CheckEvery);
        await AuditPurgeTimerTests.WaitForAsync(() => timer.Checks == 27, logger);
        Assert.Equal(4, logger.Lines.Count(l => l.Text.Contains("purge failed")));
        await timer.StopAsync(Ct);
    }

    [Fact]
    public void The_app_registers_the_retention_and_its_timer_with_the_defaults()
    {
        Assert.Equal(Window, api.Services.GetRequiredService<AccessRequestRetention>().Window);
        Assert.Single(api.Services.GetServices<IHostedService>().OfType<AccessRequestPurgeTimer>());
    }

    /// <summary>A host on <paramref name="cs"/> with its own fake clock: the end-to-end purge can't touch other tests' rows.</summary>
    private (WebApplicationFactory<Program> Host, FakeTimeProvider Clock) IsolatedHost(string cs)
    {
        var clock = new FakeTimeProvider(Now);
        var host = api.WithWebHostBuilder(b =>
        {
            b.UseSetting("DATABASE_URL", cs);
            b.UseSetting("ConnectionStrings:App", cs);
            b.ConfigureTestServices(s =>
            {
                s.RemoveAll<TimeProvider>();
                s.AddSingleton<TimeProvider>(clock);
            });
        });
        return (host, clock);
    }

    [Fact]
    public async Task The_app_purges_after_an_access_request_and_after_an_admin_decision_but_never_at_start()
    {
        var cs = await IsolatedDatabaseAsync();
        var (host, clock) = IsolatedHost(cs);
        await using var owned = host;
        var oldPending = await PendingAsync(cs, Now - Window - TimeSpan.FromDays(1));
        var expiredDemo = await AccountAsync(cs, Now - Window - TimeSpan.FromDays(1), demo: true);
        var cliViewer = await AccountAsync(cs, Now - TimeSpan.FromDays(400), demo: false);

        var client = PostgresApiFactory.NewClient(host); // starts the host
        Assert.Equal(0, api.ConnectionsOpened(host)); // nothing at start-up, the purge included
        var res = await client.PostAsJsonAsync("/api/access-requests",
            new AccessRequestBody($"new-{Guid.NewGuid():N}@example.com", null, null, null, Now.AddSeconds(-10)), Ct);
        Assert.Equal(HttpStatusCode.Accepted, res.StatusCode);

        Assert.Equal(1, await RequestCountAsync(cs)); // the new one; the old pending row is gone
        Assert.False(await AccountExistsAsync(cs, expiredDemo));
        Assert.True(await AccountExistsAsync(cs, cliViewer));
        await using (var db = Context(cs))
            Assert.False(await db.AccessRequests.AnyAsync(r => r.Id == oldPending, Ct));

        // A day later, the next admin decision runs the next purge.
        clock.Advance(AccessRequestRetention.PurgeInterval);
        await PendingAsync(cs, clock.GetUtcNow() - Window - TimeSpan.FromDays(1));
        var toReject = await PendingAsync(cs, clock.GetUtcNow());
        var adminEmail = $"admin-{Guid.NewGuid():N}@example.com";
        await using (var scope = host.Services.CreateAsyncScope())
        {
            var users = scope.ServiceProvider.GetRequiredService<UserManager<DeskUser>>();
            var admin = new DeskUser { UserName = adminEmail, Email = adminEmail, EmailConfirmed = true, ExpiresAt = clock.GetUtcNow().AddDays(1) };
            Assert.True((await users.CreateAsync(admin, PostgresApiFactory.Password)).Succeeded);
            Assert.True((await users.AddToRoleAsync(admin, Roles.Admin)).Succeeded);
        }
        var adminClient = PostgresApiFactory.NewClient(host);
        await PostgresApiFactory.LoginAsync(adminClient, adminEmail);
        Assert.Equal(HttpStatusCode.OK, (await adminClient.PostAsync($"/api/admin/access-requests/{toReject}/reject", null, Ct)).StatusCode);

        Assert.Equal(2, await RequestCountAsync(cs)); // the first request and the rejected one; the old pending row is gone
    }

    private sealed class OnDelete(Action<DbCommand> action) : DbCommandInterceptor
    {
        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command, CommandEventData eventData,
            InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (command.CommandText.TrimStart().StartsWith("DELETE", StringComparison.OrdinalIgnoreCase))
                action(command);
            return base.NonQueryExecutingAsync(command, eventData, result, cancellationToken);
        }
    }

    internal sealed class CapturingLogger<T> : ILogger<T>
    {
        private readonly List<(LogLevel Level, string Text)> _lines = [];

        public IReadOnlyList<(LogLevel Level, string Text)> Lines { get { lock (_lines) return [.. _lines]; } }

        public override string ToString() { lock (_lines) return string.Join(" | ", _lines); }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            lock (_lines) _lines.Add((logLevel, formatter(state, exception)));
        }
    }

    private sealed class CapturingLoggerFactory : ILoggerFactory
    {
        private readonly CapturingLogger<object> _logger = new();
        public IReadOnlyList<(LogLevel Level, string Text)> Lines => _logger.Lines;
        public ILogger CreateLogger(string categoryName) => _logger;
        public void AddProvider(ILoggerProvider provider) { }
        public void Dispose() { }
    }
}
