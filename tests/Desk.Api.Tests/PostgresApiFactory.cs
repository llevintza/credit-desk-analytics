using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Desk.Api.Auth;
using Desk.Data;
using Desk.Data.App;
using Desk.Data.Auth;
using Microsoft.AspNetCore.Authentication.BearerToken;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Time.Testing;
using Testcontainers.PostgreSql;

namespace Desk.Api.Tests;

[CollectionDefinition(Name)]
public sealed class ApiCollection : ICollectionFixture<PostgresApiFactory>
{
    public const string Name = "api-postgres";
}

/// <summary>
/// The API in Production mode on a migrated Testcontainers Postgres 17 (README §11), with a fake clock.
/// Shared by every API integration test class; each test uses its own accounts, so they don't interfere.
/// The shared clock never moves (#226): xUnit orders tests by UniqueID, which reshuffles whenever tests are added
/// or removed, so a shared clock that tests advance makes results and coverage depend on test order.
/// <see cref="FakeTimeProvider"/> cannot go back in time, so it can't be reset between tests either. Tests that
/// advance time get their own host and clock from <see cref="WithOwnClock"/>.
/// Limits are raised here so unrelated tests never trip them; the limit tests build their own host with
/// the real numbers via <see cref="WithSettings"/>.
/// </summary>
public sealed class PostgresApiFactory : WebApplicationFactory<Program>, IAsyncLifetime
{
    /// <summary>
    /// The test accounts' password: generated per run (the app's own generator, so it meets the Identity policy),
    /// never a literal in the repository (#118 N3).
    /// </summary>
    public static readonly string Password = PasswordGenerator.Generate();

    /// <summary>
    /// ADR-0034's <c>ANALYTICS_KEY_SECRET</c> for the run: 32 random bytes, generated per run like <see cref="Password"/>,
    /// so the shared host records sign-in events and serves analytics keys.
    /// </summary>
    public static readonly string AnalyticsSecret = Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));

    private readonly PostgreSqlContainer _pg =
        new PostgreSqlBuilder(Desk.TestSupport.PostgresImage.Ref).Build();

    /// <summary>The instant the shared clock reads for the whole run, and where every <see cref="WithOwnClock"/> clock starts.</summary>
    public static readonly DateTimeOffset Start = new(2026, 10, 7, 12, 0, 0, TimeSpan.Zero);

    private readonly TimeProvider _time = new FrozenClock(new FakeTimeProvider(Start));

    /// <summary>
    /// The shared host's clock, read-only on purpose: advance time on a <see cref="WithOwnClock"/> host instead.
    /// It's a <see cref="FrozenClock"/>, so casting it (or the host's <see cref="TimeProvider"/>) to
    /// <see cref="FakeTimeProvider"/> throws inside the test that tries (#262).
    /// </summary>
    public TimeProvider Time => _time;

    public string ConnectionString => _pg.GetConnectionString();

    /// <summary>README §11: the integration database is seeded at scale 0.1 with SEED=42 (2,000 positions per as-of).</summary>
    public static readonly DateOnly AsOf = new(2026, 10, 6);

    public async ValueTask InitializeAsync()
    {
        await _pg.StartAsync();
        await using (var db = NewContext())
            await db.Database.MigrateAsync();
        var output = new StringWriter();
        var code = await Desk.Seeder.SeedRunner.RunAsync(
            new Desk.Seeder.SeedOptions(Seed: 42, Scale: 0.1m, IfChanged: true, Force: false, SizeReportOnly: false, MaxMegabytes: 400, AsOf: AsOf),
            ConnectionString, output, output);
        if (code != 0) throw new InvalidOperationException($"seed failed ({code}): {output}");
    }

    public override ValueTask DisposeAsync() => TeardownAsync(_time, () => base.DisposeAsync(), _pg.DisposeAsync);

    /// <summary>
    /// Order-independent guard: whichever test moved the shared clock, the collection fails here (#226). The clock
    /// is read before anything is torn down, and every disposal still runs, so a teardown error can neither skip
    /// the check nor hide it: each failure is reported on its own (#262).
    /// </summary>
    internal static async ValueTask TeardownAsync(TimeProvider clock, params Func<ValueTask>[] disposals)
    {
        var now = clock.GetUtcNow();
        var errors = new List<Exception>();
        if (now != Start)
            errors.Add(new InvalidOperationException($"A test moved the shared api-postgres clock to {now:O}; advance time on api.WithOwnClock() instead (#226)."));
        foreach (var dispose in disposals)
        {
            try { await dispose(); }
            catch (Exception e) { errors.Add(e); }
        }
        if (errors.Count > 0) throw new AggregateException(errors);
    }

    /// <summary>
    /// Hides the shared <see cref="FakeTimeProvider"/> behind a plain <see cref="TimeProvider"/>, so no public path
    /// hands out the fake and nobody can cast their way to <c>Advance</c> (#262). Every virtual member forwards.
    /// </summary>
    private sealed class FrozenClock(TimeProvider inner) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => inner.GetUtcNow();
        public override long GetTimestamp() => inner.GetTimestamp();
        public override long TimestampFrequency => inner.TimestampFrequency;
        public override TimeZoneInfo LocalTimeZone => inner.LocalTimeZone;
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) =>
            inner.CreateTimer(callback, state, dueTime, period);
    }

    public AppDbContext NewContext() => new(new DbContextOptionsBuilder<AppDbContext>()
        .UseNpgsql(ConnectionString, n => n.MigrationsHistoryTable("__ef_migrations_history", AppDbContext.Schema))
        .Options);

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Production");
        // Every source (App, Core, …) resolves to the container; CI's own DATABASE_URL must never leak in.
        builder.UseSetting("DATABASE_URL", ConnectionString);
        builder.UseSetting("ConnectionStrings:App", ConnectionString);
        builder.UseSetting("SWAGGER_ENABLED", "true");
        builder.UseSetting("AUDIT_FLUSH_SECONDS", "0"); // write audit rows right away so tests can see them
        builder.UseSetting(Desk.Api.Analytics.AnalyticsKeys.SecretKey, AnalyticsSecret);
        builder.UseSetting("RATE_LIMIT_PER_USER_PER_MIN", "100000");
        builder.UseSetting("RATE_LIMIT_PER_USER_BURST", "100000");
        builder.UseSetting("RATE_LIMIT_LOGIN_PER_IP_PER_MIN", "100000");
        builder.UseSetting("RATE_LIMIT_ACCESS_REQUESTS_PER_IP_PER_HOUR", "100000");
        // On here so the classifier and OpenAPI tests see the endpoints; AccessRequestTests turns it off on its own host.
        builder.UseSetting("ACCESS_REQUESTS_ENABLED", "true");
        builder.ConfigureTestServices(s =>
        {
            s.RemoveAll<TimeProvider>();
            s.AddSingleton<TimeProvider>(_time);
            // The fake clock never advances by itself: without this every failed login would wait on it forever.
            // The floor's own tests put the production value back (LoginTimingTests).
            s.AddSingleton(new LoginFloorOptions(TimeSpan.Zero, TimeSpan.Zero));
        });
    }

    /// <summary>
    /// A separate host on the same database with its own fake clock, starting at <see cref="Start"/>. Tests that
    /// advance time use this, so the shared clock stays put whatever order the tests run in.
    /// </summary>
    public (WebApplicationFactory<Program> Host, ArmedClock Clock) WithOwnClock()
    {
        var clock = new ArmedClock(Start);
        var host = WithWebHostBuilder(b => b.ConfigureTestServices(s =>
        {
            s.RemoveAll<TimeProvider>();
            s.AddSingleton<TimeProvider>(clock);
        }));
        return (host, clock);
    }

    /// <summary>A separate host (own limiters, own counters) on the same database and clock.</summary>
    public WebApplicationFactory<Program> WithSettings(params (string Key, string Value)[] settings) =>
        WithWebHostBuilder(b =>
        {
            foreach (var (key, value) in settings) b.UseSetting(key, value);
        });

    public HttpClient NewClient() => NewClient(this);

    public static HttpClient NewClient(WebApplicationFactory<Program> factory) =>
        factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost"), AllowAutoRedirect = false });

    public async Task<DeskUser> CreateUserAsync(string role = Roles.Viewer, DateTimeOffset? expiresAt = null, string? password = null)
    {
        password ??= Password;
        await using var scope = Services.CreateAsyncScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<DeskUser>>();
        var email = $"{role}-{Guid.NewGuid():N}@example.com";
        var user = new DeskUser { UserName = email, Email = email, EmailConfirmed = true, ExpiresAt = expiresAt ?? Time.GetUtcNow().AddDays(30) };
        var created = await users.CreateAsync(user, password);
        Assert.True(created.Succeeded, string.Join(" ", created.Errors.Select(e => e.Description)));
        Assert.True((await users.AddToRoleAsync(user, role)).Succeeded);
        return user;
    }

    public static Task<HttpResponseMessage> PostLoginAsync(HttpClient client, string email, string? password = null) =>
        client.PostAsJsonAsync("/api/auth/login", new LoginRequest(email, password ?? Password), TestContext.Current.CancellationToken);

    /// <summary>Logs in, sends the access token on every later request from <paramref name="client"/>, and returns both tokens.</summary>
    public static async Task<AccessTokenResponse> LoginAsync(HttpClient client, string email, string? password = null)
    {
        var res = await PostLoginAsync(client, email, password);
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        var tokens = (await res.Content.ReadFromJsonAsync<AccessTokenResponse>(TestContext.Current.CancellationToken))!;
        UseToken(client, tokens.AccessToken);
        return tokens;
    }

    /// <summary>Sends <paramref name="accessToken"/> as the bearer token on every later request from <paramref name="client"/>.</summary>
    public static void UseToken(HttpClient client, string accessToken) =>
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);

    public static Task<HttpResponseMessage> PostRefreshAsync(HttpClient client, string? refreshToken) =>
        client.PostAsJsonAsync("/api/auth/refresh", new RefreshRequest(refreshToken), TestContext.Current.CancellationToken);

    public async Task<(HttpClient Client, AccessTokenResponse Tokens, DeskUser User)> SignedInAsync(string role = Roles.Viewer)
    {
        var user = await CreateUserAsync(role);
        var client = NewClient();
        return (client, await LoginAsync(client, user.Email!), user);
    }

    /// <summary>The audit writer is asynchronous: wait (bounded) for rows to show up.</summary>
    public async Task<List<AuditEntry>> WaitForAuditAsync(Func<AuditEntry, bool> match, int atLeast = 1)
    {
        for (var i = 0; i < 100; i++)
        {
            await using var db = NewContext();
            var rows = (await db.Audit.AsNoTracking().ToListAsync(TestContext.Current.CancellationToken)).Where(match).ToList();
            if (rows.Count >= atLeast) return rows;
            await Task.Delay(100, TestContext.Current.CancellationToken);
        }
        Assert.Fail("Audit rows did not appear in time.");
        return [];
    }

    public long ConnectionsOpened(WebApplicationFactory<Program> factory) =>
        factory.Services.GetRequiredService<DbConnectionCounter>().Opened;
}

/// <summary>
/// A <see cref="FakeTimeProvider"/> that tells a test when the app has armed a timer (#625). <c>Advance</c> fires only
/// timers that already exist, so a test that advances before the app's <c>Task.Delay</c> has created its timer moves
/// the clock past a wait that is then armed relative to the new time and never fires. Await
/// <see cref="TimerDueAsync"/> first, then advance.
/// </summary>
/// <remarks>
/// A wait matches exactly one timer (#641): a one-shot timer (a <c>Task.Delay</c>; never a <c>PeriodicTimer</c>) that is
/// still pending at that instant. A timer that has fired, been disposed or been moved by <c>Change</c> no longer
/// counts, and each pending timer releases at most one wait, so an earlier or unrelated timer at the same instant
/// can't release it early.
/// </remarks>
public sealed class ArmedClock(DateTimeOffset start) : FakeTimeProvider(start)
{
    private readonly Lock _gate = new();
    private readonly List<ArmedTimer> _pending = []; // pending one-shot timers no wait has claimed yet
    private readonly List<(DateTimeOffset Due, TaskCompletionSource Armed)> _waiters = [];

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        ArgumentNullException.ThrowIfNull(callback);
        var timer = new ArmedTimer(this);
        // Created idle, so it can't fire before the wrapper is wired; Change arms it.
        timer.Inner = base.CreateTimer(s => { timer.Fired(); callback(s); }, state, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        timer.Change(dueTime, period);
        return timer;
    }

    /// <summary>
    /// Completes once a pending one-shot timer due exactly at <paramref name="due"/> exists (created before or after
    /// this call), and claims it, so a second wait for the same instant needs a second timer.
    /// </summary>
    public Task TimerDueAsync(DateTimeOffset due, CancellationToken ct)
    {
        lock (_gate)
        {
            var match = _pending.Find(t => t.Due == due);
            if (match is not null) { Claim(match); return Task.CompletedTask; }
            var waiter = (due, new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
            _waiters.Add(waiter);
            return AwaitArmedAsync(waiter, ct);
        }
    }

    private async Task AwaitArmedAsync((DateTimeOffset Due, TaskCompletionSource Armed) waiter, CancellationToken ct)
    {
        try
        {
            await waiter.Armed.Task.WaitAsync(TimeSpan.FromSeconds(20), ct); // same bound as a stream read: a missing timer fails, not hangs
        }
        catch (Exception e) when (e is OperationCanceledException or TimeoutException)
        {
            lock (_gate)
            {
                // Ended without a release: drop the wait, so a later timer at that instant stays pending instead of
                // going to a wait nobody is on (R655-1). If a release won the race, the wait got its timer after all.
                if (!waiter.Armed.Task.IsCompleted)
                {
                    _waiters.Remove(waiter);
                    throw;
                }
            }
        }
    }

    // Callers hold _gate.
    private void Claim(ArmedTimer timer)
    {
        _pending.Remove(timer);
        timer.Due = null;
    }

    private sealed class ArmedTimer(ArmedClock clock) : ITimer
    {
        private long _generation; // bumped by every Change and Dispose; a fire or an arm from an older one is stale
        private long _firedGeneration = -1;
        public ITimer Inner { get; set; } = null!;
        public DateTimeOffset? Due { get; set; } // set while pending and unclaimed

        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            long generation;
            DateTimeOffset due;
            lock (clock._gate)
            {
                generation = ++_generation;
                clock._pending.Remove(this);
                Due = null;
                due = clock.GetUtcNow() + (dueTime == Timeout.InfiniteTimeSpan ? TimeSpan.Zero : dueTime);
            }
            var changed = Inner.Change(dueTime, period); // registered before anyone hears of it
            var oneShot = dueTime != Timeout.InfiniteTimeSpan && period == Timeout.InfiniteTimeSpan;
            lock (clock._gate)
            {
                // A disposed inner timer refuses the change (R655-2): then this one is not pending either.
                if (!changed || !oneShot || generation != _generation || _firedGeneration == generation) return changed;
                var waiter = clock._waiters.FindIndex(w => w.Due == due);
                if (waiter >= 0)
                {
                    clock._waiters[waiter].Armed.TrySetResult();
                    clock._waiters.RemoveAt(waiter); // this timer is claimed by that wait
                }
                else
                {
                    Due = due;
                    clock._pending.Add(this);
                }
            }
            return changed;
        }

        public void Fired()
        {
            lock (clock._gate)
            {
                _firedGeneration = _generation;
                clock._pending.Remove(this);
                Due = null;
            }
        }

        public void Dispose()
        {
            Retire();
            Inner.Dispose();
        }

        public ValueTask DisposeAsync()
        {
            Retire();
            return Inner.DisposeAsync();
        }

        private void Retire()
        {
            lock (clock._gate)
            {
                _generation++;
                clock._pending.Remove(this);
                Due = null;
            }
        }
    }
}
