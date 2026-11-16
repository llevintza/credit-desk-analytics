using System.Net;
using Desk.Api.RepoAccess;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Desk.Api.Tests;

/// <summary>ADR-0035: start/callback with the flag on and GitHub replaced at the port.</summary>
[Collection(ApiCollection.Name)]
public sealed class RepoAccessEndpointTests(PostgresApiFactory api)
{
    private const string ReturnUrl = "https://web.example/app/";
    private const string CallbackUrl = "https://api.example/api/repo-access/github/callback";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Off_by_default_the_routes_are_404()
    {
        using var client = api.NewClient();
        using var start = await client.GetAsync($"{RepoAccessEndpoints.BasePath}/start?return={Uri.EscapeDataString(ReturnUrl)}", Ct);
        Assert.Equal(HttpStatusCode.NotFound, start.StatusCode);
    }

    [Fact]
    public async Task Start_sets_a_lax_HttpOnly_state_cookie_and_redirects_to_GitHub()
    {
        var gitHub = new FakeGitHub();
        await using var host = EnabledHost(gitHub);
        using var client = Client(host);

        using var response = await client.GetAsync(StartPath(ReturnUrl), Ct);

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        var location = response.Headers.Location!;
        Assert.Equal("https://github.com/login/oauth/authorize", location.GetLeftPart(UriPartial.Path));
        var query = QueryHelpers.ParseQuery(location.Query);
        Assert.Equal("Iv1.test", query["client_id"]);
        Assert.Equal(CallbackUrl, query["redirect_uri"]);
        Assert.False(query.ContainsKey("prompt")); // GitHub may re-approve the signed-in account silently

        var cookie = Assert.Single(response.Headers.GetValues("Set-Cookie"));
        Assert.StartsWith($"{RepoAccessEndpoints.StateCookie}={query["state"]}.0;", cookie);
        Assert.Contains("httponly", cookie, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("secure", cookie, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("samesite=lax", cookie, StringComparison.OrdinalIgnoreCase);
        Assert.Contains($"path={RepoAccessEndpoints.BasePath}", cookie, StringComparison.OrdinalIgnoreCase);
        // An hour, so a visitor who creates a GitHub account mid-flow (email check, 2FA) still gets back.
        Assert.Contains("max-age=3600", cookie, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("no-store", response.Headers.CacheControl?.ToString());
    }

    [Fact]
    public async Task Start_with_account_select_asks_GitHub_for_its_account_picker()
    {
        await using var host = EnabledHost(new FakeGitHub());
        using var client = Client(host);

        using var response = await client.GetAsync($"{StartPath(ReturnUrl)}&account=select", Ct);

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Equal("select_account", QueryHelpers.ParseQuery(response.Headers.Location!.Query)["prompt"]);
    }

    [Theory]
    [InlineData("https://evil.example/")]
    [InlineData("https://web.example/app")]
    [InlineData("")]
    public async Task Start_refuses_a_return_URL_outside_the_allowlist(string returnUrl)
    {
        await using var host = EnabledHost(new FakeGitHub());
        using var client = Client(host);

        using var response = await client.GetAsync(StartPath(returnUrl), Ct);

        AssertBackWith(response, "failed");
        Assert.False(response.Headers.Contains("Set-Cookie")); // no state: nothing was started
    }

    [Fact]
    public async Task Callback_without_the_state_cookie_is_refused()
    {
        await using var host = EnabledHost(new FakeGitHub());
        using var client = Client(host);

        using var response = await client.GetAsync($"{RepoAccessEndpoints.BasePath}/callback?code=c&state=s", Ct);

        AssertBackWith(response, "expired");
    }

    [Fact]
    public async Task Callback_with_a_state_that_does_not_match_the_cookie_is_refused()
    {
        var gitHub = new FakeGitHub();
        await using var host = EnabledHost(gitHub);
        using var client = Client(host);
        var (_, cookie) = await StartAsync(client);

        using var response = await CallbackAsync(client, cookie, "code=c&state=someone-else");

        AssertBackWith(response, "expired");
        Assert.Null(gitHub.LastRedirectUri); // the code was never exchanged
    }

    [Fact]
    public async Task Callback_for_a_collaborator_returns_to_the_front_end_with_the_verdict_and_clears_the_cookie()
    {
        var gitHub = new FakeGitHub { CanSee = true };
        await using var host = EnabledHost(gitHub);
        using var client = Client(host);
        var (state, cookie) = await StartAsync(client);

        using var response = await CallbackAsync(client, cookie, $"code=c&state={state}");

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Equal($"{ReturnUrl}#gh_access=collaborator&gh_login=ada", response.Headers.Location!.OriginalString);
        Assert.Equal(CallbackUrl, gitHub.LastRedirectUri);
        Assert.Contains(response.Headers.GetValues("Set-Cookie"), c => c.StartsWith($"{RepoAccessEndpoints.StateCookie}=;", StringComparison.Ordinal));
        Assert.Equal("no-referrer", response.Headers.GetValues("Referrer-Policy").Single());
    }

    [Fact]
    public async Task Callback_for_an_open_request_carries_the_issue_number()
    {
        var gitHub = new FakeGitHub { Requests = [new AccessRequestIssue(12, true, ["access-request"])] };
        await using var host = EnabledHost(gitHub);
        using var client = Client(host);
        var (state, cookie) = await StartAsync(client);

        using var response = await CallbackAsync(client, cookie, $"code=c&state={state}");

        Assert.EndsWith("#gh_access=requested&gh_login=ada&gh_issue=12", response.Headers.Location!.OriginalString);
    }

    [Fact]
    public async Task Callback_after_Cancel_on_GitHub_returns_denied()
    {
        await using var host = EnabledHost(new FakeGitHub());
        using var client = Client(host);
        var (state, cookie) = await StartAsync(client);

        using var response = await CallbackAsync(client, cookie, $"error=access_denied&state={state}");

        Assert.Equal($"{ReturnUrl}#gh_error=denied", response.Headers.Location!.OriginalString);
    }

    [Fact]
    public async Task Callback_returns_failed_when_GitHub_refuses_the_code()
    {
        var gitHub = new FakeGitHub { Token = null };
        await using var host = EnabledHost(gitHub);
        using var client = Client(host);
        var (state, cookie) = await StartAsync(client);

        using var response = await CallbackAsync(client, cookie, $"code=c&state={state}");

        Assert.Equal($"{ReturnUrl}#gh_error=failed", response.Headers.Location!.OriginalString);
    }

    [Fact]
    public async Task Callback_returns_failed_when_GitHub_errors()
    {
        var gitHub = new FakeGitHub { Failure = new GitHubException("boom") };
        await using var host = EnabledHost(gitHub);
        using var client = Client(host);
        var (state, cookie) = await StartAsync(client);

        using var response = await CallbackAsync(client, cookie, $"code=c&state={state}");

        Assert.Equal($"{ReturnUrl}#gh_error=failed", response.Headers.Location!.OriginalString);
    }

    [Theory]
    [InlineData("error=server_error", "failed")]
    [InlineData("", "failed")]
    public async Task Callback_maps_other_GitHub_errors_and_a_missing_code_to_failed(string query, string expected)
    {
        await using var host = EnabledHost(new FakeGitHub());
        using var client = Client(host);
        var (state, cookie) = await StartAsync(client);
        var suffix = string.IsNullOrEmpty(query) ? $"state={state}" : $"{query}&state={state}";

        using var response = await CallbackAsync(client, cookie, suffix);

        Assert.Equal($"{ReturnUrl}#gh_error={expected}", response.Headers.Location!.OriginalString);
    }

    [Fact]
    public async Task Callback_returns_failed_when_the_HTTP_client_cannot_reach_GitHub()
    {
        var gitHub = new FakeGitHub { Failure = new HttpRequestException("down") };
        await using var host = EnabledHost(gitHub);
        using var client = Client(host);
        var (state, cookie) = await StartAsync(client);

        using var response = await CallbackAsync(client, cookie, $"code=c&state={state}");

        Assert.Equal($"{ReturnUrl}#gh_error=failed", response.Headers.Location!.OriginalString);
    }

    [Fact]
    public async Task Callback_returns_failed_when_GitHub_times_out()
    {
        var gitHub = new FakeGitHub { Failure = new TaskCanceledException("timeout") };
        await using var host = EnabledHost(gitHub);
        using var client = Client(host);
        var (state, cookie) = await StartAsync(client);

        using var response = await CallbackAsync(client, cookie, $"code=c&state={state}");

        Assert.Equal($"{ReturnUrl}#gh_error=failed", response.Headers.Location!.OriginalString);
    }

    [Fact]
    public async Task Callback_for_an_invitation_carries_the_issue_number()
    {
        var gitHub = new FakeGitHub
        {
            Requests = [new AccessRequestIssue(3, false, ["access-request", "status:granted"], api.Services.GetRequiredService<TimeProvider>().GetUtcNow().AddDays(-1))],
        };
        await using var host = EnabledHost(gitHub);
        using var client = Client(host);
        var (state, cookie) = await StartAsync(client);

        using var response = await CallbackAsync(client, cookie, $"code=c&state={state}");

        Assert.EndsWith("#gh_access=invited&gh_login=ada&gh_issue=3", response.Headers.Location!.OriginalString);
    }

    [Theory]
    [InlineData("nonce-only")]
    [InlineData("nonce.not-a-number")]
    [InlineData("nonce.99")]
    [InlineData(".0")] // a cookie with an empty nonce
    public async Task Callback_with_a_corrupt_state_cookie_is_refused(string cookieValue)
    {
        await using var host = EnabledHost(new FakeGitHub());
        using var client = Client(host);

        using var response = await CallbackAsync(client, $"{RepoAccessEndpoints.StateCookie}={cookieValue}", "code=c&state=nonce");

        AssertBackWith(response, "expired");
    }

    [Fact]
    public async Task Callback_without_a_state_query_is_refused()
    {
        var gitHub = new FakeGitHub();
        await using var host = EnabledHost(gitHub);
        using var client = Client(host);
        var (_, cookie) = await StartAsync(client);

        using var response = await CallbackAsync(client, cookie, "code=c");

        AssertBackWith(response, "expired");
        Assert.Null(gitHub.LastRedirectUri);
    }

    [Fact]
    public async Task Callback_with_an_empty_state_query_is_refused()
    {
        await using var host = EnabledHost(new FakeGitHub());
        using var client = Client(host);
        var (_, cookie) = await StartAsync(client);

        using var response = await CallbackAsync(client, cookie, "code=c&state=");

        AssertBackWith(response, "expired");
    }

    [Fact]
    public async Task Callback_with_a_same_length_but_wrong_nonce_is_refused()
    {
        await using var host = EnabledHost(new FakeGitHub());
        using var client = Client(host);
        var (state, cookie) = await StartAsync(client);
        var wrong = new string('x', state.Length);

        using var response = await CallbackAsync(client, cookie, $"code=c&state={wrong}");

        AssertBackWith(response, "expired");
    }

    [Fact]
    public async Task Callback_for_none_omits_the_issue_fragment()
    {
        var gitHub = new FakeGitHub { Requests = [] };
        await using var host = EnabledHost(gitHub);
        using var client = Client(host);
        var (state, cookie) = await StartAsync(client);

        using var response = await CallbackAsync(client, cookie, $"code=c&state={state}");

        Assert.Equal($"{ReturnUrl}#gh_access=none&gh_login=ada", response.Headers.Location!.OriginalString);
        Assert.DoesNotContain("gh_issue", response.Headers.Location!.OriginalString, StringComparison.Ordinal);
    }

    [Fact]
    public void Half_configured_Enabled_fails_start_up()
    {
        var settings = new GitHubAccessSettings
        {
            Enabled = true,
            ClientId = "x",
            CallbackUrl = "https://api.example/api/repo-access/github/callback",
            Repository = "o/r",
            IntakeRepository = "o/i",
            ReturnUrls = ["https://web.example/"],
        };
        var error = Assert.Throws<InvalidOperationException>(settings.Validate);
        Assert.Contains("ClientSecret", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_access_service_is_resolved_per_use_so_it_never_captures_the_typed_HttpClient()
    {
        await using var host = api.WithWebHostBuilder(ApplyEnabledSettings);

        var first = host.Services.GetRequiredService<IRepoAccessService>();
        var second = host.Services.GetRequiredService<IRepoAccessService>();

        Assert.NotSame(first, second);
    }

    [Fact]
    public async Task A_check_waiting_on_GitHub_holds_no_database_permit()
    {
        // One database permit in total and no queue: if the callback held it while GitHub is slow, every other /api
        // request would get 429 until GitHub answered.
        var github = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gitHub = new FakeGitHub { CanSee = true, ExchangeWaitsFor = github.Task };
        await using var host = EnabledHost(gitHub, ("RATE_LIMIT_GLOBAL_CONCURRENCY", "1"), ("RATE_LIMIT_GLOBAL_QUEUE", "0"));
        using var visitor = Client(host);
        using var reader = PostgresApiFactory.NewClient(host);
        var user = await api.CreateUserAsync();
        await PostgresApiFactory.LoginAsync(reader, user.Email!);
        var (state, cookie) = await StartAsync(visitor);

        var callback = CallbackAsync(visitor, cookie, $"code=c&state={state}");
        await gitHub.Exchanging.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        HttpResponseMessage me;
        try
        {
            // Bounded, so a regression fails here instead of hanging the collection.
            me = await reader.GetAsync("/api/me", Ct).WaitAsync(TimeSpan.FromSeconds(15), Ct);
        }
        finally
        {
            github.SetResult();
        }

        using var done = await callback;
        using var _ = me;

        Assert.Equal(HttpStatusCode.OK, me.StatusCode);
        Assert.Equal($"{ReturnUrl}#gh_access=collaborator&gh_login=ada", done.Headers.Location!.OriginalString);
    }

    [Fact]
    public void Only_a_routed_endpoint_with_the_marker_skips_the_database_permit()
    {
        var unrouted = new DefaultHttpContext();
        unrouted.Request.Path = $"{RepoAccessEndpoints.BasePath}/callback";
        Assert.False(Desk.Api.Limits.RateLimiting.HoldsNoDatabasePermit(unrouted)); // the path alone exempts nothing

        var plain = new DefaultHttpContext();
        plain.SetEndpoint(new Endpoint(null, new EndpointMetadataCollection(), "plain"));
        Assert.False(Desk.Api.Limits.RateLimiting.HoldsNoDatabasePermit(plain));

        var marked = new DefaultHttpContext();
        marked.SetEndpoint(new Endpoint(null, new EndpointMetadataCollection(Desk.Api.Limits.NoDatabaseEndpoint.Instance), "marked"));
        Assert.True(Desk.Api.Limits.RateLimiting.HoldsNoDatabasePermit(marked));
    }

    [Fact]
    public async Task The_GA_relay_and_both_repo_access_routes_are_marked_as_holding_no_database_permit()
    {
        await using var host = EnabledHost(new FakeGitHub());
        var marked = host.Services.GetServices<Microsoft.AspNetCore.Routing.EndpointDataSource>()
            .SelectMany(source => source.Endpoints)
            .OfType<Microsoft.AspNetCore.Routing.RouteEndpoint>()
            .Where(e => e.Metadata.GetMetadata<Desk.Api.Limits.NoDatabaseEndpoint>() is not null)
            .Select(e => e.RoutePattern.RawText)
            .Order();

        Assert.Equal(
            ["/api/analytics/ga", $"{RepoAccessEndpoints.BasePath}/callback", $"{RepoAccessEndpoints.BasePath}/start"],
            marked);
    }

    private WebApplicationFactory<Program> EnabledHost(FakeGitHub gitHub, params (string Key, string Value)[] settings) =>
        api.WithWebHostBuilder(b =>
        {
            ApplyEnabledSettings(b);
            foreach (var (key, value) in settings) b.UseSetting(key, value);
            b.ConfigureTestServices(s =>
            {
                s.RemoveAll<IGitHubClient>();
                s.AddSingleton<IGitHubClient>(gitHub);
            });
        });

    private static void ApplyEnabledSettings(Microsoft.AspNetCore.Hosting.IWebHostBuilder b)
    {
        b.UseSetting("GitHubAccess:Enabled", "true");
        b.UseSetting("GitHubAccess:ClientId", "Iv1.test");
        b.UseSetting("GitHubAccess:ClientSecret", "not-a-real-secret");
        b.UseSetting("GitHubAccess:CallbackUrl", CallbackUrl);
        b.UseSetting("GitHubAccess:Repository", "labs/private-repo");
        b.UseSetting("GitHubAccess:IntakeRepository", "me/intake");
        b.UseSetting("GitHubAccess:ReturnUrls:0", ReturnUrl);
    }

    /// <summary>Browser navigations never end on a problem+json page: back to the first return URL with the error.</summary>
    private static void AssertBackWith(HttpResponseMessage response, string error)
    {
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Equal($"{ReturnUrl}#gh_error={error}", response.Headers.Location!.OriginalString);
    }

    private static HttpClient Client(WebApplicationFactory<Program> host) =>
        host.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://localhost"),
            AllowAutoRedirect = false,
            HandleCookies = false,
        });

    private static string StartPath(string returnUrl) =>
        $"{RepoAccessEndpoints.BasePath}/start?return={Uri.EscapeDataString(returnUrl)}";

    private static async Task<(string State, string Cookie)> StartAsync(HttpClient client)
    {
        using var response = await client.GetAsync(StartPath(ReturnUrl), Ct);
        var state = QueryHelpers.ParseQuery(response.Headers.Location!.Query)["state"].ToString();
        var cookie = response.Headers.GetValues("Set-Cookie").Single().Split(';')[0];
        return (state, cookie);
    }

    private static async Task<HttpResponseMessage> CallbackAsync(HttpClient client, string cookie, string query)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, $"{RepoAccessEndpoints.BasePath}/callback?{query}");
        request.Headers.Add("Cookie", cookie);
        return await client.SendAsync(request, Ct);
    }

    private sealed class FakeGitHub : IGitHubClient
    {
        public string? Token { get; set; } = "tok";
        public bool CanSee { get; set; }
        public IReadOnlyList<AccessRequestIssue> Requests { get; set; } = [];
        public Exception? Failure { get; set; }
        public string? LastRedirectUri { get; private set; }

        /// <summary>When set, the code exchange signals <see cref="Exchanging"/> and waits for this before answering.</summary>
        public Task? ExchangeWaitsFor { get; set; }
        public TaskCompletionSource Exchanging { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<string?> ExchangeCodeAsync(string code, string redirectUri, CancellationToken cancellationToken)
        {
            LastRedirectUri = redirectUri;
            Exchanging.TrySetResult();
            if (ExchangeWaitsFor is not null)
                await ExchangeWaitsFor.WaitAsync(cancellationToken);
            return Failure is null ? Token : throw Failure;
        }

        public Task<GitHubUser> GetUserAsync(string userToken, CancellationToken cancellationToken) =>
            Task.FromResult(new GitHubUser("ada", 42));

        public Task<bool> CanSeeRepositoryAsync(string userToken, string repository, CancellationToken cancellationToken) =>
            Task.FromResult(CanSee);

        public Task<IReadOnlyList<AccessRequestIssue>> ListAccessRequestsAsync(
            string userToken, string intakeRepository, string login, CancellationToken cancellationToken) =>
            Task.FromResult(Requests);

        public Task RevokeTokenAsync(string userToken, CancellationToken cancellationToken) => Task.CompletedTask;
    }
}
