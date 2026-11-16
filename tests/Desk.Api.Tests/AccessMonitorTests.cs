using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Desk.Api.Admin;
using Desk.Api.Analytics;
using Desk.Data.App;
using Desk.Data.Auth;
using Microsoft.EntityFrameworkCore;

namespace Desk.Api.Tests;

/// <summary>
/// ADR-0034 §6 (#649): the admin Access monitor endpoints. Admin only (401 anonymous, 403 for every other role), read
/// live with <c>no-store</c>; the key → account mapping and the identifier lookup are audited without the identifier;
/// the heuristics run on the real audit writer when someone signs in.
/// </summary>
[Collection(ApiCollection.Name)]
public sealed class AccessMonitorTests(PostgresApiFactory api)
{
    private const string Base = "/api" + AccessMonitorEndpoints.Path;
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    private static readonly AnalyticsKeys Keys = AnalyticsUnitTests.Keys(PostgresApiFactory.AnalyticsSecret);

    [Fact]
    public void An_alert_view_is_scoped_to_its_subject_or_its_address()
    {
        var at = PostgresApiFactory.Start;
        var subject = AccessMonitorEndpoints.View(new AccessAlert
        {
            Id = 1,
            Kind = AccessAlertKind.AccountFailures,
            SubjectKey = 0x1234,
            At = at,
            LastAt = at,
            Hits = 2,
            Detail = """{"n":2}""",
        });
        var address = AccessMonitorEndpoints.View(new AccessAlert
        {
            Id = 2,
            Kind = AccessAlertKind.AddressFailures,
            AddressKey = 0x5678,
            At = at,
            LastAt = at,
            Hits = 3,
        });

        Assert.Equal("subject", subject.Scope);
        Assert.Equal(AnalyticsKeys.Label(0x1234), subject.Label);
        Assert.Equal(2, subject.Detail.GetProperty("n").GetInt32());
        Assert.Equal("address", address.Scope);
        Assert.Equal(AnalyticsKeys.Hex(0x5678), address.Key);
        Assert.Equal(AccessMonitorEndpoints.AddressLabel(0x5678), address.Label);
    }

    public static TheoryData<string, string> Endpoints => new()
    {
        { "GET", Base },
        { "GET", Base + "/summary" },
        { "POST", Base + "/alerts/1/acknowledge" },
        { "GET", Base + "/accounts" },
        { "POST", Base + "/lookup" },
    };

    private static Task<HttpResponseMessage> SendAsync(HttpClient client, string method, string url) =>
        method == "GET"
            ? client.GetAsync(url, Ct)
            : client.PostAsJsonAsync(url, new KeyLookupRequest("someone@example.com"), Ct);

    [Theory]
    [MemberData(nameof(Endpoints))]
    public async Task Every_endpoint_is_401_anonymous_and_403_for_a_viewer(string method, string url)
    {
        Assert.Equal(HttpStatusCode.Unauthorized, (await SendAsync(api.NewClient(), method, url)).StatusCode);
        var (viewer, _, _) = await api.SignedInAsync(Roles.Viewer);
        Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(viewer, method, url)).StatusCode);
    }

    [Theory]
    [InlineData("0")]
    [InlineData("91")]
    [InlineData("x")]
    public async Task Days_outside_1_to_the_retention_window_is_a_400(string days)
    {
        var (admin, _, _) = await api.SignedInAsync(Roles.Admin);
        var res = await admin.GetAsync($"{Base}?days={days}", Ct);
        Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
    }

    [Fact]
    public async Task The_report_lists_keys_alerts_and_events_uncached()
    {
        var (subject, address) = (Random.Shared.NextInt64(), Random.Shared.NextInt64());
        var at = PostgresApiFactory.Start.AddHours(1); // after every other test's rows, so it leads by last seen
        AccessAlert alert;
        await using (var db = api.NewContext())
        {
            db.SignInEvents.AddRange(
                new SignInEvent { At = at, SubjectKey = subject, AddressKey = address, Outcome = SignInOutcome.Success, Known = true, Country = "US", UaFamily = "Chrome/macOS" },
                new SignInEvent { At = at.AddMinutes(1), SubjectKey = subject, AddressKey = address + 1, Outcome = SignInOutcome.WrongPassword, Known = true, Country = "DE" },
                new SignInEvent { At = at.AddMinutes(2), SubjectKey = subject, AddressKey = address, Outcome = SignInOutcome.Success, Known = true, Country = "US" });
            alert = new AccessAlert { At = at, LastAt = at.AddMinutes(2), Kind = AccessAlertKind.SeveralPlaces, SubjectKey = subject, Hits = 2, Detail = """{"countries":["DE","US"]}""" };
            db.AccessAlerts.Add(alert);
            await db.SaveChangesAsync(Ct);
        }
        var (admin, _, _) = await api.SignedInAsync(Roles.Admin);

        var res = await admin.GetAsync($"{Base}?days=1", Ct);
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        Assert.Equal("no-store", res.Headers.CacheControl?.ToString());
        var report = (await res.Content.ReadFromJsonAsync<AccessMonitorReport>(Web, Ct))!;
        Assert.True(report.Enabled);
        Assert.Equal(1, report.Days);

        var hex = AnalyticsKeys.Hex(subject);
        var stats = Assert.Single(report.Keys, k => k.Key == hex);
        Assert.Equal(AnalyticsKeys.Label(subject), stats.Label);
        Assert.Equal((true, 2, 1, 2), (stats.Known, stats.SignIns, stats.Failures, stats.Addresses));
        Assert.Equal(["DE", "US"], stats.Countries);
        Assert.Equal(at.AddMinutes(2), stats.LastSeen);

        var shown = Assert.Single(report.Alerts, a => a.Id == alert.Id);
        Assert.Equal(("several_places", "subject", hex, 2), (shown.Kind, shown.Scope, shown.Key, shown.Hits));
        Assert.Equal(2, shown.Detail.GetProperty("countries").GetArrayLength());
        Assert.Null(shown.AcknowledgedAt);
        Assert.True(report.OpenAlerts >= 1);

        var events = report.Events.Where(e => e.Key == hex).ToList();
        Assert.Equal(3, events.Count);
        Assert.Equal("success", events[0].Outcome); // newest first
        Assert.Equal("wrong_password", events[1].Outcome);
        Assert.Equal(AccessMonitorEndpoints.AddressLabel(address), events[0].AddressLabel);
        Assert.StartsWith("a-", events[0].AddressLabel);
    }

    [Fact]
    public async Task Acknowledge_marks_the_alert_once_and_404s_for_an_unknown_id()
    {
        var alert = new AccessAlert
        {
            At = PostgresApiFactory.Start,
            LastAt = PostgresApiFactory.Start,
            Kind = AccessAlertKind.AddressFailures,
            AddressKey = Random.Shared.NextInt64(),
            Hits = 1,
        };
        await using (var db = api.NewContext())
        {
            db.AccessAlerts.Add(alert);
            await db.SaveChangesAsync(Ct);
        }
        var (admin, _, _) = await api.SignedInAsync(Roles.Admin);
        var before = (await admin.GetFromJsonAsync<AccessMonitorSummary>($"{Base}/summary", Web, Ct))!.Open;

        Assert.Equal(HttpStatusCode.NoContent, (await admin.PostAsync($"{Base}/alerts/{alert.Id}/acknowledge", null, Ct)).StatusCode);
        Assert.Equal(before - 1, (await admin.GetFromJsonAsync<AccessMonitorSummary>($"{Base}/summary", Web, Ct))!.Open);
        await using (var db = api.NewContext())
            Assert.Equal(PostgresApiFactory.Start, (await db.AccessAlerts.SingleAsync(a => a.Id == alert.Id, Ct)).AcknowledgedAt);

        Assert.Equal(HttpStatusCode.NoContent, (await admin.PostAsync($"{Base}/alerts/{alert.Id}/acknowledge", null, Ct)).StatusCode);
        var missing = await admin.PostAsync($"{Base}/alerts/{long.MaxValue}/acknowledge", null, Ct);
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
        Assert.Equal("application/problem+json", missing.Content.Headers.ContentType?.MediaType);
    }

    [Fact]
    public async Task The_account_map_holds_every_account_key_and_is_audited()
    {
        var other = await api.CreateUserAsync();
        var (admin, _, me) = await api.SignedInAsync(Roles.Admin);

        var res = await admin.GetAsync($"{Base}/accounts", Ct);
        Assert.Equal("no-store", res.Headers.CacheControl?.ToString());
        var map = (await res.Content.ReadFromJsonAsync<AccountKeyMap>(Web, Ct))!;
        Assert.Empty(map.Collisions);
        Assert.False(map.HasPrevious);
        var mine = Assert.Single(map.Accounts, a => a.Email == other.Email);
        Assert.Equal(AnalyticsKeys.Hex(Keys.User(other.Id)!.Value), mine.Key);
        Assert.Equal(AnalyticsKeys.Label(Keys.User(other.Id)!.Value), mine.Label);
        Assert.Null(mine.PreviousKey);

        var audit = await api.WaitForAuditAsync(a => a.Kind == AuditKinds.AccessKeyLookup && a.UserName == me.Email);
        var row = Assert.Single(audit);
        Assert.Equal($"GET {Base}/accounts", row.Endpoint);
        Assert.Equal(200, row.Status);
        Assert.Equal(map.Accounts.Count, row.Rows);
    }

    [Fact]
    public async Task The_map_resolves_keys_under_the_previous_secret()
    {
        var previous = Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));
        await using var host = api.WithSettings((AnalyticsKeys.PreviousSecretKey, previous));
        var admin = await api.CreateUserAsync(Roles.Admin);
        var client = PostgresApiFactory.NewClient(host);
        await PostgresApiFactory.LoginAsync(client, admin.Email!);

        var map = (await client.GetFromJsonAsync<AccountKeyMap>($"{Base}/accounts", Web, Ct))!;
        Assert.True(map.HasPrevious);
        var row = Assert.Single(map.Accounts, a => a.Email == admin.Email);
        var old = AnalyticsUnitTests.Keys(previous).User(admin.Id)!.Value;
        Assert.Equal(AnalyticsKeys.Hex(old), row.PreviousKey);
        Assert.Equal(AnalyticsKeys.Label(old), row.PreviousLabel);
    }

    [Fact]
    public async Task Lookup_gives_the_identifier_key_and_the_account_key_and_audits_without_the_identifier()
    {
        var known = await api.CreateUserAsync();
        var (admin, _, me) = await api.SignedInAsync(Roles.Admin);

        var unknown = $"  Nobody-{Guid.NewGuid():N}@Example.com ";
        var res = await admin.PostAsJsonAsync($"{Base}/lookup", new KeyLookupRequest(unknown), Ct);
        Assert.Equal("no-store", res.Headers.CacheControl?.ToString());
        var miss = (await res.Content.ReadFromJsonAsync<KeyLookupResult>(Web, Ct))!;
        var expected = Keys.Identifier(unknown.Trim().ToUpperInvariant())!.Value; // Identity's NormalizeEmail upper-cases
        Assert.Equal(AnalyticsKeys.Hex(expected), miss.IdentifierKey);
        Assert.Equal(AnalyticsKeys.Label(expected), miss.IdentifierLabel);
        Assert.Null(miss.Account);

        var hit = (await (await admin.PostAsJsonAsync($"{Base}/lookup", new KeyLookupRequest(known.Email), Ct)).Content.ReadFromJsonAsync<KeyLookupResult>(Web, Ct))!;
        Assert.Equal(AnalyticsKeys.Hex(Keys.User(known.Id)!.Value), hit.Account?.Key);
        Assert.Equal(known.Email, hit.Account?.Email);

        var bad = await admin.PostAsJsonAsync($"{Base}/lookup", new KeyLookupRequest("   "), Ct);
        Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);
        var tooLong = await admin.PostAsJsonAsync($"{Base}/lookup", new KeyLookupRequest(new string('a', 257)), Ct);
        Assert.Equal(HttpStatusCode.BadRequest, tooLong.StatusCode);
        var missing = await admin.PostAsJsonAsync($"{Base}/lookup", new KeyLookupRequest(null), Ct);
        Assert.Equal(HttpStatusCode.BadRequest, missing.StatusCode);

        var audit = await api.WaitForAuditAsync(a => a.Kind == AuditKinds.AccessKeyLookup && a.UserName == me.Email, atLeast: 5);
        Assert.All(audit, a => Assert.Equal($"POST {Base}/lookup", a.Endpoint));
        Assert.Equal([0, 1, null, null, null], audit.OrderBy(a => a.Id).Select(a => a.Rows));
        Assert.Equal([200, 200, 400, 400, 400], audit.OrderBy(a => a.Id).Select(a => a.Status));
        Assert.DoesNotContain(audit, a => a.Endpoint.Contains("nobody", StringComparison.OrdinalIgnoreCase) || a.Endpoint.Contains('@'));
        // The middleware's own request row is skipped: these are the only rows for the lookup.
        await using var db = api.NewContext();
        Assert.False(await db.Audit.AnyAsync(a => a.Kind == AuditKinds.Request && a.UserName == me.Email && a.Endpoint.Contains("/lookup"), Ct));
    }

    [Fact]
    public async Task With_the_key_secret_unset_the_page_says_so_and_resolving_is_a_409()
    {
        await using var host = api.WithSettings((AnalyticsKeys.SecretKey, ""));
        var admin = await api.CreateUserAsync(Roles.Admin);
        var client = PostgresApiFactory.NewClient(host);
        await PostgresApiFactory.LoginAsync(client, admin.Email!);

        var report = (await client.GetFromJsonAsync<AccessMonitorReport>(Base, Web, Ct))!;
        Assert.False(report.Enabled);
        Assert.Equal(AccessMonitorEndpoints.DefaultDays, report.Days);
        Assert.Equal(HttpStatusCode.Conflict, (await client.GetAsync($"{Base}/accounts", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await client.PostAsJsonAsync($"{Base}/lookup", new KeyLookupRequest("a@example.com"), Ct)).StatusCode);
        var audit = await api.WaitForAuditAsync(a => a.Kind == AuditKinds.AccessKeyLookup && a.UserName == admin.Email, atLeast: 2);
        Assert.All(audit, a => Assert.Equal(409, a.Status));
    }

    [Fact]
    public async Task Failed_logins_raise_an_account_alert_through_the_audit_writer()
    {
        // H1 end to end: five failed logins for one unknown identifier, written and evaluated by the shared host's writer.
        var email = $"guess-{Guid.NewGuid():N}@example.com";
        var client = api.NewClient();
        for (var i = 0; i < 5; i++)
            Assert.Equal(HttpStatusCode.Unauthorized, (await PostgresApiFactory.PostLoginAsync(client, email, "not-the-password")).StatusCode);

        var key = Keys.Identifier(email.ToUpperInvariant())!.Value;
        AccessAlert? alert = null;
        for (var i = 0; i < 100 && alert is null; i++)
        {
            await using var db = api.NewContext();
            alert = await db.AccessAlerts.AsNoTracking().SingleOrDefaultAsync(a => a.SubjectKey == key && a.Kind == AccessAlertKind.AccountFailures, Ct);
            if (alert is null) await Task.Delay(100, Ct);
        }
        Assert.NotNull(alert);
        Assert.Equal(5, JsonDocument.Parse(alert.Detail).RootElement.GetProperty("failures").GetInt32());
    }

    [Theory]
    [InlineData(AccessAlertKind.AccountFailures, "account_failures")]
    [InlineData(AccessAlertKind.AddressFailures, "address_failures")]
    [InlineData(AccessAlertKind.SeveralPlaces, "several_places")]
    [InlineData(AccessAlertKind.NewUserAgent, "new_user_agent")]
    [InlineData((AccessAlertKind)99, "unknown")]
    public void Kinds_have_stable_names(AccessAlertKind kind, string name) => Assert.Equal(name, AccessMonitorEndpoints.KindName(kind));

    [Theory]
    [InlineData(SignInOutcome.Success, "success")]
    [InlineData(SignInOutcome.WrongPassword, "wrong_password")]
    [InlineData(SignInOutcome.UnknownAccount, "unknown_account")]
    [InlineData(SignInOutcome.LockedOut, "locked_out")]
    [InlineData(SignInOutcome.NotAllowed, "not_allowed")]
    [InlineData(SignInOutcome.RateLimited, "rate_limited")]
    [InlineData((SignInOutcome)99, "unknown")]
    public void Outcomes_have_stable_names(SignInOutcome outcome, string name) => Assert.Equal(name, AccessMonitorEndpoints.OutcomeName(outcome));
}
