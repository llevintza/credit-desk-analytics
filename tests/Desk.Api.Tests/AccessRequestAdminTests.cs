using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using Desk.Api.AccessRequests;
using Desk.Api.Positions;
using Desk.Data.App;
using Desk.Data.Auth;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;

namespace Desk.Api.Tests;

/// <summary>
/// ADR-0029 §1, §5, §6, #540: the admin access-request endpoints. Admin only; approval provisions exactly one demo
/// viewer through the shared create path, returns its password once and nowhere else; the cap, an existing email and
/// an empty demo set in grants mode refuse with 409 and no side effects. Testcontainers only: no real account.
/// </summary>
[Collection(ApiCollection.Name)]
public sealed class AccessRequestAdminTests(PostgresApiFactory api)
{
    private const string Base = "/api/admin/access-requests";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string NewEmail() => $"demo-{Guid.NewGuid():N}@example.com";

    private async Task<AccessRequest> PendingAsync(string? email = null, string status = AccessRequestStatus.Pending, int ageMinutes = 0)
    {
        await using var db = api.NewContext();
        var row = new AccessRequest
        {
            Email = email ?? NewEmail(),
            DisplayName = "A Visitor",
            Purpose = "Evaluating",
            Status = status,
            CreatedAt = api.Time.GetUtcNow().AddMinutes(-ageMinutes),
        };
        db.AccessRequests.Add(row);
        await db.SaveChangesAsync(Ct);
        return row;
    }

    private async Task<AccessRequest?> RowAsync(long id)
    {
        await using var db = api.NewContext();
        return await db.AccessRequests.AsNoTracking().SingleOrDefaultAsync(r => r.Id == id, Ct);
    }

    private async Task<(HttpClient Client, DeskUser Admin)> AdminAsync(WebApplicationFactory<Program>? host = null)
    {
        var admin = await api.CreateUserAsync(Roles.Admin);
        var client = PostgresApiFactory.NewClient(host ?? api);
        await PostgresApiFactory.LoginAsync(client, admin.Email!);
        return (client, admin);
    }

    private static Task<HttpResponseMessage> ApproveAsync(HttpClient client, long id) => client.PostAsync($"{Base}/{id}/approve", null, Ct);

    private static async Task<JsonElement> JsonAsync(HttpResponseMessage res, HttpStatusCode expected = HttpStatusCode.OK)
    {
        var text = await res.Content.ReadAsStringAsync(Ct);
        Assert.True(expected == res.StatusCode, $"{(int)res.StatusCode}: {text}");
        return JsonDocument.Parse(text).RootElement.Clone();
    }

    private static string? Issued(JsonElement approval) =>
        approval.GetProperty("password").ValueKind == JsonValueKind.Null ? null : approval.GetProperty("password").GetString();

    private async Task<int> AccountsAsync(string email)
    {
        await using var db = api.NewContext();
        return await db.Users.CountAsync(u => u.Email == email, Ct);
    }

    private async Task<int> ActiveDemoAccountsAsync()
    {
        var now = api.Time.GetUtcNow();
        await using var db = api.NewContext();
        return await db.Users.CountAsync(u => u.IsDemo && !u.IsDisabled && u.ExpiresAt > now, Ct);
    }

    public static TheoryData<string, string> Endpoints => new()
    {
        { "GET", Base },
        { "GET", $"{Base}?status=pending" },
        { "GET", $"{Base}/summary" },
        { "POST", $"{Base}/1/approve" },
        { "POST", $"{Base}/1/reject" },
        { "DELETE", $"{Base}/1" },
    };

    [Theory]
    [MemberData(nameof(Endpoints))]
    public async Task Anonymous_gets_401_and_a_viewer_403_on_every_endpoint(string method, string path)
    {
        var request = await PendingAsync();
        path = path.Replace("/1", $"/{request.Id}", StringComparison.Ordinal);

        var anonymous = await api.NewClient().SendAsync(new HttpRequestMessage(new HttpMethod(method), path), Ct);
        var (viewer, _, _) = await api.SignedInAsync(Roles.Viewer);
        var forbidden = await viewer.SendAsync(new HttpRequestMessage(new HttpMethod(method), path), Ct);

        Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, forbidden.StatusCode);
        var row = await RowAsync(request.Id);
        Assert.Equal((AccessRequestStatus.Pending, null), (row!.Status, row.AccountId));
        Assert.Equal(0, await AccountsAsync(request.Email));
    }

    [Fact]
    public async Task Summary_counts_active_demo_accounts_against_the_cap_live()
    {
        // Earlier tests in the shared collection leave active demo accounts behind, and how many depends on the run
        // order (#659): put the cap one above the current count, so exactly one more approval fits.
        var cap = await ActiveDemoAccountsAsync() + 1;
        // Above MaxMax the option falls back to the default with a warning, and max == cap would fail unexplained (R674-1).
        Assert.True(cap <= DemoAccountOptions.MaxMax,
            $"{cap - 1} active demo accounts left by earlier tests; the cap can't go above {DemoAccountOptions.MaxMax}");
        await using var host = api.WithSettings((DemoAccountOptions.MaxConfigKey, cap.ToString(System.Globalization.CultureInfo.InvariantCulture)));
        var (client, _) = await AdminAsync(host);

        var before = await client.GetAsync($"{Base}/summary", Ct);
        var summary = await JsonAsync(before);
        Assert.Equal("no-store", before.Headers.CacheControl?.ToString());
        Assert.Equal(["active", "max"], summary.EnumerateObject().Select(p => p.Name));
        Assert.Equal(cap, summary.GetProperty("max").GetInt32());
        Assert.Equal(await ActiveDemoAccountsAsync(), summary.GetProperty("active").GetInt32());
        Assert.Equal(cap - 1, summary.GetProperty("active").GetInt32());

        // A CLI viewer never counts; an approval does, and the very next read shows it (never cached).
        await api.CreateUserAsync(Roles.Viewer);
        var request = await PendingAsync();
        await JsonAsync(await ApproveAsync(client, request.Id));
        var after = await JsonAsync(await client.GetAsync($"{Base}/summary", Ct));
        Assert.Equal(await ActiveDemoAccountsAsync(), after.GetProperty("active").GetInt32());
        Assert.Equal(summary.GetProperty("active").GetInt32() + 1, after.GetProperty("active").GetInt32());
        Assert.Equal(cap, after.GetProperty("active").GetInt32());
    }

    [Fact]
    public async Task Approve_creates_one_demo_viewer_with_expiry_and_grants_whose_password_signs_in_once_shown()
    {
        await using var host = api.WithSettings((DemoAccountOptions.PortfoliosConfigKey, "2, 1"), (DemoAccountOptions.DaysConfigKey, "10"));
        var (client, admin) = await AdminAsync(host);
        var request = await PendingAsync();
        var now = api.Time.GetUtcNow();

        var res = await ApproveAsync(client, request.Id);
        var body = await JsonAsync(res);
        var again = await JsonAsync(await ApproveAsync(client, request.Id));

        Assert.Equal("no-store", res.Headers.CacheControl!.ToString());
        var issued = Issued(body)!;
        Assert.Equal(PasswordGenerator.DefaultLength, issued.Length);
        Assert.Equal(now.AddDays(10), body.GetProperty("expiresAt").GetDateTimeOffset());
        Assert.Equal([1, 2], body.GetProperty("portfolios").EnumerateArray().Select(e => e.GetInt32()));
        var view = body.GetProperty("request");
        Assert.Equal((request.Id, "approved", admin.Email), (view.GetProperty("id").GetInt64(), view.GetProperty("status").GetString(), view.GetProperty("decidedBy").GetString()));

        await using (var db = api.NewContext())
        {
            var user = await db.Users.AsNoTracking().SingleAsync(u => u.Email == request.Email, Ct);
            Assert.Equal((true, false, now.AddDays(10)), (user.IsDemo, user.IsDisabled, user.ExpiresAt));
            Assert.Equal([Roles.ViewerId], await db.UserRoles.Where(r => r.UserId == user.Id).Select(r => r.RoleId).ToListAsync(Ct));
            Assert.Equal([1, 2], await db.PortfolioGrants.Where(g => g.UserId == user.Id).OrderBy(g => g.PortfolioId).Select(g => g.PortfolioId).ToListAsync(Ct));
            var row = await db.AccessRequests.AsNoTracking().SingleAsync(r => r.Id == request.Id, Ct);
            Assert.Equal((AccessRequestStatus.Approved, user.Id, now, admin.Email), (row.Status, row.AccountId, row.DecidedAt, row.DecidedBy));
            Assert.Equal(user.Id, view.GetProperty("accountId").GetGuid());
        }

        // The repeat is idempotent: the same account, no new password.
        Assert.Null(Issued(again));
        Assert.Equal("approved", again.GetProperty("request").GetProperty("status").GetString());
        Assert.Equal(now.AddDays(10), again.GetProperty("expiresAt").GetDateTimeOffset());
        Assert.Equal([1, 2], again.GetProperty("portfolios").EnumerateArray().Select(e => e.GetInt32()));
        Assert.Equal(1, await AccountsAsync(request.Email));

        // The shown password signs in, as a viewer that expires when it should.
        var visitor = PostgresApiFactory.NewClient(host);
        await PostgresApiFactory.LoginAsync(visitor, request.Email, issued);
        var me = await JsonAsync(await visitor.GetAsync("/api/me", Ct));
        Assert.Equal([Roles.Viewer], me.GetProperty("roles").EnumerateArray().Select(e => e.GetString()));
    }

    [Fact]
    public async Task Concurrent_approvals_create_one_account_and_show_one_password()
    {
        var (client, _) = await AdminAsync();
        var request = await PendingAsync();

        var responses = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => ApproveAsync(client, request.Id)));

        var bodies = await Task.WhenAll(responses.Select(r => JsonAsync(r)));
        Assert.Single(bodies, b => Issued(b) is not null);
        Assert.Equal(1, await AccountsAsync(request.Email));
    }

    [Fact]
    public async Task The_password_is_in_no_log_audit_row_table_or_openapi_document()
    {
        var logs = new CapturingLoggerProvider();
        await using var host = api.WithWebHostBuilder(b => b.ConfigureTestServices(s => s.AddSingleton<ILoggerProvider>(logs)));
        var (client, admin) = await AdminAsync(host);
        var request = await PendingAsync();

        var issued = Issued(await JsonAsync(await ApproveAsync(client, request.Id)))!;
        await ApproveAsync(client, request.Id);
        var openapi = await client.GetStringAsync("/openapi/v1.json", Ct);

        var audit = await api.WaitForAuditAsync(a => a.Kind == AuditKinds.AccessRequestDecision && a.Endpoint == $"POST {Base}/{request.Id}/approve", atLeast: 2);
        Assert.All(audit, a => Assert.Equal(admin.Email, a.UserName));
        Assert.Equal([200, 200], audit.Select(a => a.Status));
        Assert.DoesNotContain(logs.Lines, l => l.Text.Contains(issued, StringComparison.Ordinal));
        Assert.DoesNotContain(logs.Lines, l => l.Text.Contains(request.Email, StringComparison.OrdinalIgnoreCase));
        Assert.Contains(logs.Lines, l => l.Category == AccessRequestAdminEndpoints.LogCategory && l.Text == $"Access request {request.Id} approve: approved");
        Assert.DoesNotContain(issued, openapi, StringComparison.Ordinal);
        Assert.DoesNotContain("\"example\"", openapi, StringComparison.Ordinal);

        // Every text column of every table: the password is nowhere, and its hash isn't it.
        await using var conn = new NpgsqlConnection(api.ConnectionString);
        await conn.OpenAsync(Ct);
        await using var cmd = new NpgsqlCommand("""
            SELECT count(*) FROM (
              SELECT row_to_json(t)::text AS j FROM auth.users t
              UNION ALL SELECT row_to_json(t)::text FROM app.audit t
              UNION ALL SELECT row_to_json(t)::text FROM app.access_request t
              UNION ALL SELECT row_to_json(t)::text FROM app.portfolio_grant t
              UNION ALL SELECT row_to_json(t)::text FROM auth.sessions t
              UNION ALL SELECT row_to_json(t)::text FROM auth.user_tokens t
              UNION ALL SELECT row_to_json(t)::text FROM auth.user_claims t
            ) x WHERE strpos(j, @p) > 0
            """, conn);
        cmd.Parameters.AddWithValue("p", issued);
        Assert.Equal(0L, await cmd.ExecuteScalarAsync(Ct));
    }

    [Fact]
    public async Task The_cap_refuses_with_409_and_no_side_effects()
    {
        // Other tests leave active demo accounts behind: put the cap at the current count (at least one).
        var (client, _) = await AdminAsync();
        if (await ActiveDemoAccountsAsync() == 0)
            await JsonAsync(await ApproveAsync(client, (await PendingAsync()).Id));
        var active = await ActiveDemoAccountsAsync();
        await using var host = api.WithSettings((DemoAccountOptions.MaxConfigKey, active.ToString(System.Globalization.CultureInfo.InvariantCulture)));
        var (capped, _) = await AdminAsync(host);
        var request = await PendingAsync();

        var res = await ApproveAsync(capped, request.Id);

        var problem = await JsonAsync(res, HttpStatusCode.Conflict);
        Assert.Equal("Too many demo accounts", problem.GetProperty("title").GetString());
        Assert.Equal(0, await AccountsAsync(request.Email));
        var row = await RowAsync(request.Id);
        Assert.Equal((AccessRequestStatus.Pending, null, null), (row!.Status, row.AccountId, row.DecidedAt));
        Assert.Equal(active, await ActiveDemoAccountsAsync());
    }

    [Fact]
    public async Task An_email_with_an_account_gets_409_and_the_account_is_unchanged()
    {
        var existing = await api.CreateUserAsync(expiresAt: api.Time.GetUtcNow().AddDays(3));
        var (client, _) = await AdminAsync();
        var request = await PendingAsync(existing.Email!.ToUpperInvariant());

        var problem = await JsonAsync(await ApproveAsync(client, request.Id), HttpStatusCode.Conflict);

        Assert.Equal("Account exists", problem.GetProperty("title").GetString());
        await using var db = api.NewContext();
        var user = await db.Users.AsNoTracking().SingleAsync(u => u.Id == existing.Id, Ct);
        Assert.Equal((existing.PasswordHash, existing.SecurityStamp, existing.ExpiresAt, false), (user.PasswordHash, user.SecurityStamp, user.ExpiresAt, user.IsDemo));
        Assert.Empty(await db.PortfolioGrants.Where(g => g.UserId == existing.Id).ToListAsync(Ct));
        Assert.Equal(AccessRequestStatus.Pending, (await RowAsync(request.Id))!.Status);
        // The original password still works.
        await PostgresApiFactory.LoginAsync(api.NewClient(), existing.Email!);
    }

    [Fact]
    public async Task Grants_mode_with_no_demo_portfolios_refuses_with_409()
    {
        await using var host = api.WithSettings((EntitlementsMode.ConfigKey, "grants"), (DemoAccountOptions.PortfoliosConfigKey, ""));
        var (client, _) = await AdminAsync(host);
        var request = await PendingAsync();

        var problem = await JsonAsync(await ApproveAsync(client, request.Id), HttpStatusCode.Conflict);

        Assert.Equal("No demo portfolios", problem.GetProperty("title").GetString());
        Assert.Equal(0, await AccountsAsync(request.Email));
        Assert.Equal(AccessRequestStatus.Pending, (await RowAsync(request.Id))!.Status);
    }

    [Fact]
    public async Task Unknown_demo_portfolio_ids_refuse_with_409_and_grant_nothing()
    {
        await using var host = api.WithSettings((DemoAccountOptions.PortfoliosConfigKey, $"1,{int.MaxValue - 1},{int.MaxValue}"));
        var (client, _) = await AdminAsync(host);
        var request = await PendingAsync();

        var problem = await JsonAsync(await ApproveAsync(client, request.Id), HttpStatusCode.Conflict);

        Assert.Equal("Unknown demo portfolios", problem.GetProperty("title").GetString());
        // Only the missing ids are named; portfolio 1 exists.
        Assert.Contains($"don't exist: {int.MaxValue - 1}, {int.MaxValue}.", problem.GetProperty("detail").GetString(), StringComparison.Ordinal);
        Assert.Equal(0, await AccountsAsync(request.Email));
        Assert.Equal(AccessRequestStatus.Pending, (await RowAsync(request.Id))!.Status);
    }

    [Fact]
    public async Task Under_grants_mode_the_new_account_sees_only_the_demo_portfolios()
    {
        await using var host = api.WithSettings((EntitlementsMode.ConfigKey, "grants"), (DemoAccountOptions.PortfoliosConfigKey, "2,1"));
        var (client, _) = await AdminAsync(host);
        var all = (await JsonAsync(await client.GetAsync("/api/meta/portfolios", Ct))).EnumerateArray().Select(p => p.GetProperty("portfolioId").GetInt32()).ToList();
        Assert.True(all.Count > 2);
        var request = await PendingAsync();
        var issued = Issued(await JsonAsync(await ApproveAsync(client, request.Id)))!;

        var visitor = PostgresApiFactory.NewClient(host);
        await PostgresApiFactory.LoginAsync(visitor, request.Email, issued);
        var seen = (await JsonAsync(await visitor.GetAsync("/api/meta/portfolios", Ct))).EnumerateArray().Select(p => p.GetProperty("portfolioId").GetInt32());

        Assert.Equal([1, 2], seen.Order());
    }

    [Fact]
    public async Task Reject_sets_rejected_once_and_neither_side_can_be_undone()
    {
        var (client, admin) = await AdminAsync();
        var request = await PendingAsync();

        var first = await client.PostAsync($"{Base}/{request.Id}/reject", null, Ct);
        var view = await JsonAsync(first);
        var again = await JsonAsync(await client.PostAsync($"{Base}/{request.Id}/reject", null, Ct));
        var approve = await JsonAsync(await ApproveAsync(client, request.Id), HttpStatusCode.Conflict);

        Assert.Equal("no-store", first.Headers.CacheControl!.ToString());
        Assert.Equal(("rejected", admin.Email), (view.GetProperty("status").GetString(), view.GetProperty("decidedBy").GetString()));
        Assert.Equal(view.GetProperty("decidedAt").GetDateTimeOffset(), again.GetProperty("decidedAt").GetDateTimeOffset());
        Assert.Equal("Already rejected", approve.GetProperty("title").GetString());
        Assert.Equal(0, await AccountsAsync(request.Email));

        var approved = await PendingAsync();
        await JsonAsync(await ApproveAsync(client, approved.Id));
        var reject = await JsonAsync(await client.PostAsync($"{Base}/{approved.Id}/reject", null, Ct), HttpStatusCode.Conflict);
        Assert.Equal("Already approved", reject.GetProperty("title").GetString());
        Assert.Equal(AccessRequestStatus.Approved, (await RowAsync(approved.Id))!.Status);
    }

    [Fact]
    public async Task Delete_erases_the_request_and_keeps_an_approved_account()
    {
        var (client, admin) = await AdminAsync();
        var request = await PendingAsync();
        await JsonAsync(await ApproveAsync(client, request.Id));

        var deleted = await client.DeleteAsync($"{Base}/{request.Id}", Ct);
        var gone = await client.DeleteAsync($"{Base}/{request.Id}", Ct);

        Assert.Equal(HttpStatusCode.NoContent, deleted.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, gone.StatusCode);
        Assert.Null(await RowAsync(request.Id));
        Assert.Equal(1, await AccountsAsync(request.Email));
        var audit = await api.WaitForAuditAsync(a => a.Kind == AuditKinds.AccessRequestDecision && a.Endpoint == $"DELETE {Base}/{request.Id}", atLeast: 2);
        Assert.Equal([204, 404], audit.Select(a => a.Status).Order());
        Assert.All(audit, a => Assert.Equal(admin.Email, a.UserName));
    }

    [Fact]
    public async Task An_email_identity_refuses_gets_409_and_stays_pending()
    {
        var (client, _) = await AdminAsync();
        // Stored before the form's validation existed, or by hand: Identity refuses an address ending in "@".
        var request = await PendingAsync($"refused-{Guid.NewGuid():N}@");

        var problem = await JsonAsync(await ApproveAsync(client, request.Id), HttpStatusCode.Conflict);

        Assert.Equal("Account not created", problem.GetProperty("title").GetString());
        Assert.Equal(0, await AccountsAsync(request.Email));
        Assert.Equal(AccessRequestStatus.Pending, (await RowAsync(request.Id))!.Status);
    }

    [Fact]
    public async Task A_role_failure_after_the_create_rolls_the_whole_approval_back()
    {
        await using var host = api.WithWebHostBuilder(b => b.ConfigureTestServices(s =>
            s.AddScoped<IUserValidator<DeskUser>, FailsOnUpdate>()));
        var (client, _) = await AdminAsync(host);
        var request = await PendingAsync($"{FailsOnUpdate.Prefix}{Guid.NewGuid():N}@example.com");

        var res = await ApproveAsync(client, request.Id);

        Assert.Equal(HttpStatusCode.InternalServerError, res.StatusCode);
        Assert.Equal(0, await AccountsAsync(request.Email));
        var row = await RowAsync(request.Id);
        Assert.Equal((AccessRequestStatus.Pending, null), (row!.Status, row.AccountId));
        // The failed attempt is still audited (R627-2): the route skips the middleware's row.
        var audit = await api.WaitForAuditAsync(a => a.Kind == AuditKinds.AccessRequestDecision && a.Endpoint == $"POST {Base}/{request.Id}/approve");
        Assert.Equal(500, Assert.Single(audit).Status);
    }

    /// <summary>Accepts the create of a <see cref="Prefix"/> account, then refuses the update that adds its role.</summary>
    private sealed class FailsOnUpdate : IUserValidator<DeskUser>
    {
        public const string Prefix = "rolefail-";
        private readonly HashSet<string> _created = [];

        public Task<IdentityResult> ValidateAsync(UserManager<DeskUser> manager, DeskUser user) =>
            Task.FromResult(user.Email?.StartsWith(Prefix, StringComparison.Ordinal) == true && !_created.Add(user.Email)
                ? IdentityResult.Failed(new IdentityError { Code = "Test", Description = "refused for the test" })
                : IdentityResult.Success);
    }

    [Theory]
    [InlineData("approve")]
    [InlineData("reject")]
    public async Task An_unknown_request_is_404(string action)
    {
        var (client, _) = await AdminAsync();

        var problem = await JsonAsync(await client.PostAsync($"{Base}/{long.MaxValue}/{action}", null, Ct), HttpStatusCode.NotFound);

        Assert.Equal("No such request", problem.GetProperty("title").GetString());
    }

    [Fact]
    public async Task An_approved_request_whose_account_was_deleted_repeats_without_an_expiry()
    {
        var (client, _) = await AdminAsync();
        var request = await PendingAsync();
        await JsonAsync(await ApproveAsync(client, request.Id));
        await using (var db = api.NewContext())
            await db.Users.Where(u => u.Email == request.Email).ExecuteDeleteAsync(Ct);

        var again = await JsonAsync(await ApproveAsync(client, request.Id));

        Assert.Null(Issued(again));
        Assert.Equal(JsonValueKind.Null, again.GetProperty("expiresAt").ValueKind);
        Assert.Empty(again.GetProperty("portfolios").EnumerateArray());
        Assert.Equal(0, await AccountsAsync(request.Email));
    }

    [Fact]
    public async Task List_filters_by_status_newest_first_and_is_never_cached()
    {
        var (client, _) = await AdminAsync();
        var older = await PendingAsync(ageMinutes: 10);
        var newer = await PendingAsync(ageMinutes: 5);
        var rejected = await PendingAsync(status: AccessRequestStatus.Rejected);

        var res = await client.GetAsync($"{Base}?status=pending", Ct);
        var pending = (await JsonAsync(res)).EnumerateArray().ToList();
        var everything = (await JsonAsync(await client.GetAsync(Base, Ct))).EnumerateArray().Select(e => e.GetProperty("id").GetInt64()).ToList();

        Assert.Equal("no-store", res.Headers.CacheControl!.ToString());
        Assert.All(pending, r => Assert.Equal("pending", r.GetProperty("status").GetString()));
        var ids = pending.Select(r => r.GetProperty("id").GetInt64()).ToList();
        Assert.True(ids.IndexOf(newer.Id) < ids.IndexOf(older.Id));
        Assert.DoesNotContain(rejected.Id, ids);
        Assert.Contains(rejected.Id, everything);
        var row = pending.Single(r => r.GetProperty("id").GetInt64() == older.Id);
        Assert.Equal((older.Email, "A Visitor", "Evaluating"), (row.GetProperty("email").GetString(), row.GetProperty("name").GetString(), row.GetProperty("purpose").GetString()));
    }

    [Fact]
    public async Task List_refuses_an_unknown_status()
    {
        var (client, _) = await AdminAsync();

        var problem = await JsonAsync(await client.GetAsync($"{Base}?status=closed", Ct), HttpStatusCode.BadRequest);

        Assert.Equal("Invalid status", problem.GetProperty("title").GetString());
    }

    [Fact]
    public async Task Switched_off_the_admin_endpoints_are_404_and_change_nothing()
    {
        await using var host = api.WithSettings((AccessRequestOptions.EnabledConfigKey, "false"));
        var (client, _) = await AdminAsync(host);
        var request = await PendingAsync();

        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync(Base, Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await ApproveAsync(client, request.Id)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.PostAsync($"{Base}/{request.Id}/reject", null, Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.DeleteAsync($"{Base}/{request.Id}", Ct)).StatusCode);
        Assert.Equal(AccessRequestStatus.Pending, (await RowAsync(request.Id))!.Status);
        Assert.Equal(0, await AccountsAsync(request.Email));
    }

    public static TheoryData<string?, string?, string?, string?, int, int, int[], bool> Settings => new()
    {
        { null, null, null, null, 14, 25, [], false },
        { "7", "50", "3, 1,3", "grants", 7, 50, [1, 3], true },
        { "90", "100", "", "all", 90, 100, [], false },
        { "0", "101", "1,x", " Grants ", 14, 25, [], true },
        { "91", "0", "-1", null, 14, 25, [], false },
        { "seven", " ", "0", null, 14, 25, [], false },
    };

    [Theory]
    [MemberData(nameof(Settings))]
    public void Options_read_the_d4_settings_and_keep_the_defaults_for_bad_values(
        string? days, string? max, string? portfolios, string? mode, int expectedDays, int expectedMax, int[] expectedPortfolios, bool grants)
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            [DemoAccountOptions.DaysConfigKey] = days,
            [DemoAccountOptions.MaxConfigKey] = max,
            [DemoAccountOptions.PortfoliosConfigKey] = portfolios,
            [EntitlementsMode.ConfigKey] = mode,
        }).Build();

        var options = new DemoAccountOptions(config, NullLogger<DemoAccountOptions>.Instance);

        Assert.Equal((expectedDays, expectedMax, grants), (options.Days, options.MaxActive, options.GrantsMode));
        Assert.Equal(expectedPortfolios, options.Portfolios);
    }

    [Fact]
    public void Granted_by_names_the_admin_within_the_column()
    {
        Assert.Equal("access-request approval by admin@example.com", AccessRequestAdminEndpoints.GrantedBy("admin@example.com"));
        Assert.Equal(256, AccessRequestAdminEndpoints.GrantedBy(new string('a', 300)).Length);
    }

    [Fact]
    public void The_approval_prints_no_password()
    {
        var view = new AccessRequestView(7, "a@example.com", null, null, "approved", default, null, null, null);
        Assert.Equal("AccessRequestApproval 7", new AccessRequestApproval(view, null, [], "not-shown-here").ToString());
    }

    private sealed class CapturingLoggerProvider : ILoggerProvider
    {
        public ConcurrentQueue<(string Category, string Text)> Lines { get; } = new();

        public ILogger CreateLogger(string categoryName) => new Logger(this, categoryName);

        public void Dispose() { }

        private sealed class Logger(CapturingLoggerProvider owner, string category) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(LogLevel logLevel) => true;
            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
                owner.Lines.Enqueue((category, formatter(state, exception) + (exception is null ? "" : " " + exception)));
        }
    }
}
