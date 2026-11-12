using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Desk.Api.Analytics;
using Desk.Api.Auth;
using Desk.Api.Retention;
using Desk.Data.App;
using Desk.Data.Auth;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Desk.Api.Tests;

/// <summary>
/// ADR-0034 §1, §2 and §4 (#648) end to end on the Testcontainers database: one sign-in event per outcome, keys only
/// (never a raw identifier), <c>analyticsKey</c> on <c>/api/me</c>, the <c>/health</c> analytics object, and the
/// <c>app.audit</c> raw-identifier fix. The shared host has a per-run <c>ANALYTICS_KEY_SECRET</c>.
/// </summary>
[Collection(ApiCollection.Name)]
public sealed class SignInTelemetryTests(PostgresApiFactory api)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private const string Chrome = "Mozilla/5.0 (Macintosh; Intel Mac OS X 10_15_7) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36";

    private AnalyticsKeys Keys => api.Services.GetRequiredService<AnalyticsKeys>();

    private HttpClient Client(WebApplicationFactory<Program>? host = null)
    {
        var client = PostgresApiFactory.NewClient(host ?? api);
        client.DefaultRequestHeaders.UserAgent.ParseAdd(Chrome);
        return client;
    }

    /// <summary>The writer is asynchronous: wait (bounded) for the events of one subject key.</summary>
    private async Task<List<SignInEvent>> EventsAsync(Func<SignInEvent, bool> match, int atLeast = 1)
    {
        for (var i = 0; i < 100; i++)
        {
            await using var db = api.NewContext();
            var rows = (await db.SignInEvents.AsNoTracking().ToListAsync(Ct)).Where(match).ToList();
            if (rows.Count >= atLeast) return rows;
            await Task.Delay(100, Ct);
        }
        Assert.Fail("Sign-in events did not appear in time.");
        return [];
    }

    private async Task<SignInEvent> OneEventAsync(long? subject)
    {
        var e = Assert.Single(await EventsAsync(x => x.SubjectKey == subject));
        Assert.Equal(PostgresApiFactory.Start, e.At);
        Assert.Equal("Chrome/macOS", e.UaFamily);
        Assert.Null(e.Country); // no GeoIP file in tests: unknown (#658 delivers it)
        Assert.Equal(Keys.Address(Limits.ClientAddress.Key(null)), e.AddressKey); // TestServer has no peer address
        return e;
    }

    [Fact]
    public async Task A_successful_sign_in_is_recorded_with_the_account_key()
    {
        var user = await api.CreateUserAsync();
        await PostgresApiFactory.LoginAsync(Client(), user.Email!);
        var e = await OneEventAsync(Keys.User(user.Id));
        Assert.Equal(SignInOutcome.Success, e.Outcome);
        Assert.True(e.Known);
    }

    [Fact]
    public async Task A_wrong_password_is_recorded_and_audited_under_the_account_name()
    {
        var user = await api.CreateUserAsync();
        var res = await PostgresApiFactory.PostLoginAsync(Client(), user.Email!, "wrong-password-123456");
        Assert.Equal(HttpStatusCode.Unauthorized, res.StatusCode);
        var e = await OneEventAsync(Keys.User(user.Id));
        Assert.Equal(SignInOutcome.WrongPassword, e.Outcome);
        Assert.True(e.Known);
        await api.WaitForAuditAsync(a => a.UserName == user.UserName && a.Kind == AuditKinds.LoginFailure);
    }

    [Fact]
    public async Task An_unknown_account_is_stored_only_as_the_key_of_its_normalised_identifier()
    {
        var email = $"Nobody-{Guid.NewGuid():N}@Example.com";
        var res = await PostgresApiFactory.PostLoginAsync(Client(), "  " + email + " ");
        Assert.Equal(HttpStatusCode.Unauthorized, res.StatusCode);
        Assert.Equal(AuthEndpoints.LoginFailedDetail, (await res.Content.ReadFromJsonAsync<Microsoft.AspNetCore.Mvc.ProblemDetails>(Ct))!.Detail);

        // Identity's normal form of the trimmed value (UpperInvariantLookupNormalizer), so case and spaces don't split one email in two.
        var e = await OneEventAsync(Keys.Identifier(email.ToUpperInvariant()));
        Assert.Equal(SignInOutcome.UnknownAccount, e.Outcome);
        Assert.False(e.Known);

        // The audit row has no user name, and the raw identifier is nowhere: not in app.audit, not in app.sign_in_event.
        await api.WaitForAuditAsync(a => a.Kind == AuditKinds.LoginFailure && a.UserName == null);
        await using var db = api.NewContext();
        var needle = email.ToLowerInvariant();
        Assert.False(await db.Audit.AnyAsync(a => a.UserName != null && a.UserName.ToLower().Contains(needle), Ct));
        var text = await db.Database.SqlQueryRaw<string>("SELECT t::text AS \"Value\" FROM app.sign_in_event t").ToListAsync(Ct);
        Assert.DoesNotContain(text, row => row.Contains(needle, StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task A_locked_account_is_recorded_as_locked_out()
    {
        var user = await api.CreateUserAsync();
        await using (var scope = api.Services.CreateAsyncScope())
        {
            var users = scope.ServiceProvider.GetRequiredService<UserManager<DeskUser>>();
            var tracked = (await users.FindByIdAsync(user.Id.ToString()))!;
            Assert.True((await users.SetLockoutEndDateAsync(tracked, api.Time.GetUtcNow().AddDays(1))).Succeeded);
        }
        Assert.Equal(HttpStatusCode.Unauthorized, (await PostgresApiFactory.PostLoginAsync(Client(), user.Email!)).StatusCode);
        var e = await OneEventAsync(Keys.User(user.Id));
        Assert.Equal(SignInOutcome.LockedOut, e.Outcome);
        Assert.True(e.Known);
    }

    [Fact]
    public async Task The_failure_that_locks_the_account_is_recorded_as_locked_out()
    {
        var user = await api.CreateUserAsync();
        var client = Client();
        for (var i = 0; i < 5; i++) // Identity's default: 5 failures lock the account
            await PostgresApiFactory.PostLoginAsync(client, user.Email!, "wrong-password-123456");
        var events = await EventsAsync(x => x.SubjectKey == Keys.User(user.Id), atLeast: 5);
        Assert.Equal(4, events.Count(e => e.Outcome == SignInOutcome.WrongPassword));
        Assert.Equal(SignInOutcome.LockedOut, events.MaxBy(e => e.Id)!.Outcome);
    }

    [Fact]
    public async Task A_disabled_account_is_recorded_as_not_allowed()
    {
        var user = await api.CreateUserAsync();
        await using (var db = api.NewContext())
            await db.Users.Where(u => u.Id == user.Id).ExecuteUpdateAsync(s => s.SetProperty(u => u.IsDisabled, true), Ct);
        Assert.Equal(HttpStatusCode.Unauthorized, (await PostgresApiFactory.PostLoginAsync(Client(), user.Email!)).StatusCode);
        Assert.Equal(SignInOutcome.NotAllowed, (await OneEventAsync(Keys.User(user.Id))).Outcome);
    }

    [Fact]
    public async Task An_account_without_a_role_is_recorded_as_not_allowed()
    {
        var user = await api.CreateUserAsync();
        await using (var db = api.NewContext())
            await db.UserRoles.Where(r => r.UserId == user.Id).ExecuteDeleteAsync(Ct);
        Assert.Equal(HttpStatusCode.Unauthorized, (await PostgresApiFactory.PostLoginAsync(Client(), user.Email!)).StatusCode);
        Assert.Equal(SignInOutcome.NotAllowed, (await OneEventAsync(Keys.User(user.Id))).Outcome);
    }

    [Fact]
    public async Task Rate_limited_attempts_are_sampled_once_per_address_per_minute_and_the_limit_is_unchanged()
    {
        // Its own host at the production login limit (5 a minute per address, README §7.2), so its sampling memory and
        // its limiter are fresh. The rejections carry no subject: the body is never read.
        // #671: every host in the collection writes to one database, and TestServer gives them all the same (null) peer
        // address, so a count over the whole table also counts other tests' 429 samples (LimitsTests and friends), and
        // which of those ran first depends on test order. A secret of its own gives this host an address key no other
        // host can produce, so its rows are exactly the rows under that key.
        var secret = Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));
        await using var host = api.WithSettings(("RATE_LIMIT_LOGIN_PER_IP_PER_MIN", "5"), (AnalyticsKeys.SecretKey, secret));
        var addressKey = host.Services.GetRequiredService<AnalyticsKeys>().Address(Limits.ClientAddress.Key(null))!.Value;
        Assert.NotEqual(Keys.Address(Limits.ClientAddress.Key(null)), addressKey);

        var client = Client(host);
        var statuses = new List<HttpStatusCode>();
        for (var i = 0; i < 8; i++)
            statuses.Add((await PostgresApiFactory.PostLoginAsync(client, $"spray-{i}-{Guid.NewGuid():N}@example.com")).StatusCode);
        Assert.Equal(5, statuses.Count(s => s == HttpStatusCode.Unauthorized));
        Assert.Equal(3, statuses.Count(s => s == HttpStatusCode.TooManyRequests));

        // A barrier instead of a fixed wait: every event is queued before its response returns, and the host's one
        // writer drains its queue in order, one SaveChanges per batch. So once a row queued after the 8th response is
        // in the database, every event before it is too, including any second sample that shouldn't exist.
        var sentinel = $"sentinel-{Guid.NewGuid():N}";
        host.Services.GetRequiredService<Audit.AuditQueue>()
            .Enqueue(AuditKinds.Request, sentinel, "barrier #671", 200, System.Diagnostics.Stopwatch.GetTimestamp(), api.Time);
        await api.WaitForAuditAsync(a => a.UserName == sentinel);

        await using var db = api.NewContext();
        var rows = await db.SignInEvents.AsNoTracking().Where(e => e.AddressKey == addressKey).ToListAsync(Ct);
        // The five that reached the handler, each recorded; the three refused, sampled to exactly one.
        Assert.Equal(5, rows.Count(e => e.Outcome == SignInOutcome.UnknownAccount));
        var limited = Assert.Single(rows, e => e.Outcome == SignInOutcome.RateLimited);
        Assert.Equal(6, rows.Count);
        Assert.Null(limited.SubjectKey);
        Assert.False(limited.Known);
        Assert.Equal("Chrome/macOS", limited.UaFamily);
    }

    [Fact]
    public async Task Me_returns_the_callers_own_analytics_key()
    {
        var (client, _, user) = await api.SignedInAsync();
        var me = (await client.GetFromJsonAsync<MeResponse>("/api/me", Ct))!;
        Assert.Matches("^[0-9a-f]{16}$", me.AnalyticsKey!);
        Assert.Equal(AnalyticsKeys.Hex(Keys.User(user.Id)!.Value), me.AnalyticsKey);
    }

    [Fact]
    public async Task Without_the_secret_nothing_is_recorded_and_me_has_no_key()
    {
        await using var host = api.WithSettings((AnalyticsKeys.SecretKey, ""));
        var user = await api.CreateUserAsync();
        var client = Client(host);
        await PostgresApiFactory.LoginAsync(client, user.Email!);
        var me = (await client.GetFromJsonAsync<MeResponse>("/api/me", Ct))!;
        Assert.Null(me.AnalyticsKey);
        Assert.Contains("\"analyticsKey\":null", await client.GetStringAsync("/api/me", Ct), StringComparison.Ordinal);

        await api.WaitForAuditAsync(a => a.UserName == user.Email && a.Kind == AuditKinds.LoginSuccess);
        await using var db = api.NewContext();
        Assert.False(await db.SignInEvents.AnyAsync(e => e.SubjectKey == Keys.User(user.Id), Ct));
    }

    [Fact]
    public void A_secret_shorter_than_32_bytes_stops_start_up()
    {
        using var host = api.WithSettings((AnalyticsKeys.SecretKey, Convert.ToBase64String(new byte[16])));
        var e = Assert.ThrowsAny<Exception>(() => host.CreateClient());
        Assert.Contains(AnalyticsKeys.SecretKey + " must be base64", e.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Health_serves_the_analytics_config_and_nothing_secret()
    {
        var off = await api.NewClient().GetStringAsync("/health", Ct);
        using (var doc = JsonDocument.Parse(off))
        {
            var analytics = doc.RootElement.GetProperty("analytics");
            Assert.Equal(JsonValueKind.Null, analytics.GetProperty("umamiWebsiteId").ValueKind);
            Assert.False(analytics.GetProperty("gaEnabled").GetBoolean());
        }

        await using var host = api.WithSettings(
            (AnalyticsOptions.UmamiWebsiteIdKey, "0A0B0C0D-1111-2222-3333-444455556666"),
            (AnalyticsOptions.GaMeasurementIdKey, "G-TEST12345"),
            (AnalyticsOptions.GaApiSecretKey, "relay-secret-value"));
        var on = await PostgresApiFactory.NewClient(host).GetStringAsync("/health", Ct);
        using (var doc = JsonDocument.Parse(on))
        {
            var analytics = doc.RootElement.GetProperty("analytics");
            Assert.Equal("0a0b0c0d-1111-2222-3333-444455556666", analytics.GetProperty("umamiWebsiteId").GetString());
            Assert.True(analytics.GetProperty("gaEnabled").GetBoolean());
        }
        Assert.DoesNotContain("G-TEST12345", on, StringComparison.Ordinal);
        Assert.DoesNotContain("relay-secret-value", on, StringComparison.Ordinal);
    }

    [Fact]
    public void The_sign_in_event_purge_is_one_more_slot_on_the_shared_idle_timer()
    {
        // R652-3: registered with AddRetentionSlot, the same instance the writer uses; no timer of its own.
        var slots = api.Services.GetServices<IRetentionSlot>().ToList();
        Assert.Contains(slots, s => ReferenceEquals(s, api.Services.GetRequiredService<SignInEventRetention>()));
        var timers = api.Services.GetServices<Microsoft.Extensions.Hosting.IHostedService>().OfType<RetentionPurgeTimer>().ToList();
        Assert.Contains(Assert.Single(timers).Slots, s => s is SignInEventRetention);
    }
}
