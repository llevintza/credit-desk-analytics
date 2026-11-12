using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Json;
using Desk.Api.Deals;
using Desk.Api.Funds;
using Desk.Api.Insights;
using Desk.Api.Limits;
using Desk.Api.Positions;
using Desk.Data;
using Desk.Data.App;
using Desk.Data.Auth;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Desk.Mcp.LocalDb;

/// <summary>
/// The <c>--as</c> account's portfolios, fixed at start (ADR-0031 §3, ADR-0021): the API's own provider for
/// <c>ENTITLEMENTS_MODE</c>, always asked about the account loaded once at start and never about the request's user.
/// Synchronous with no I/O, like every provider: the account's role and grants are already claims.
/// </summary>
internal sealed class FixedEntitlements(IPortfolioEntitlements mode, ClaimsPrincipal account) : IPortfolioEntitlements
{
    public ClaimsPrincipal Account { get; } = account;

    public IReadOnlyCollection<int> For(ClaimsPrincipal user, MetaSnapshot meta) => mode.For(Account, meta);
}

/// <summary>Why <see cref="LocalDesk.OpenAsync"/> could not start.</summary>
internal sealed class LocalDeskException(string message) : Exception(message);

/// <summary>
/// Local-DB mode (ADR-0031 §3, #558): the API's read handlers (meta, positions, funds, insights, deals) on an in-memory
/// test server, over a local database whose hosts <see cref="LocalHosts"/> has already checked. There is no socket, no
/// port and no hosted service (no audit writer, no purge timer): only the read-side services
/// (<see cref="DeskReadServices"/>, the list Desk.Api registers), so the repositories, <c>GridSqlBuilder</c>, the
/// column whitelist, the 10 s command timeout and the response JSON are the API's own. Only GETs and
/// <c>POST /api/positions/query</c> pass; every request runs as the <c>--as</c> account.
/// </summary>
internal sealed class LocalDesk : IDeskReader, IAsyncDisposable
{
    public const string QueryPath = "/api/positions/query";

    private readonly WebApplication _app;
    private readonly HttpClient _http;
    private readonly SemaphoreSlim _one = new(1, 1);

    private LocalDesk(WebApplication app)
    {
        _app = app;
        _http = app.GetTestClient();
    }

    public IServiceProvider Services => _app.Services;

    /// <summary>
    /// Builds the in-memory host, reads the <paramref name="email"/> account's role and grants once (the API's
    /// <see cref="DeskClaimsFactory"/>: roles and <c>app.portfolio_grant</c>), fixes the entitlements and starts it.
    /// </summary>
    /// <exception cref="LocalDeskException">The account is unknown, disabled, expired or locked out.</exception>
    public static async Task<LocalDesk> OpenAsync(IConfiguration config, string email, TimeProvider time, ILoggerProvider logs,
        CancellationToken ct)
    {
        // Fails on an unknown mode before anything connects, as the API fails its start.
        var mode = EntitlementsMode.Create(config);

        var builder = WebApplication.CreateEmptyBuilder(new WebApplicationOptions { ApplicationName = typeof(LocalDesk).Assembly.GetName().Name });
        builder.WebHost.UseTestServer();
        builder.Logging.AddProvider(logs);
        builder.Logging.SetMinimumLevel(LogLevel.Warning);
        builder.Services.AddSingleton(time);
        builder.Services.AddSingleton(config);
        builder.Services.AddRouting();
        builder.Services.AddProblemDetails();
        builder.Services.AddDeskData(config);
        builder.Services.AddDeskReadServices(config);
        // The handlers' other parameters: limits at their defaults (no rate limiter runs here), no fault injection.
        var limits = LimitsOptions.From(new ConfigurationBuilder().Build());
        builder.Services.AddSingleton(limits);
        builder.Services.AddSingleton<ExportGate>();
        builder.Services.AddSingleton(_ => new DatabasePermits(limits));
        builder.Services.AddSingleton(new InsightsFaults(false));
        // Identity only to read the account: the API's claims factory adds the grants (ADR-0021).
        builder.Services.AddIdentityCore<DeskUser>(IdentityPolicy.Apply)
            .AddRoles<IdentityRole<Guid>>()
            .AddEntityFrameworkStores<AppDbContext>()
            .AddClaimsPrincipalFactory<DeskClaimsFactory>();
        var holder = new EntitlementsHolder();
        builder.Services.AddSingleton(holder);
        builder.Services.AddSingleton<IPortfolioEntitlements>(sp => sp.GetRequiredService<EntitlementsHolder>().Fixed
            ?? throw new InvalidOperationException("The local account is not loaded yet."));

        var app = builder.Build();
        app.UseExceptionHandler();
        app.UseStatusCodePages();
        app.Use((http, next) =>
        {
            if (!IsRead(http.Request))
            {
                http.Response.StatusCode = StatusCodes.Status405MethodNotAllowed;
                return Task.CompletedTask;
            }
            http.User = holder.Fixed!.Account; // the request's own user is never used
            return next(http);
        });
        var api = app.MapGroup("/api");
        api.MapMetaEndpoints();
        api.MapPositionsEndpoints();
        api.MapFundEndpoints();
        api.MapInsightsEndpoints();
        api.MapDealEndpoints();
        api.MapFallback(() => Results.NotFound());

        try
        {
            holder.Fixed = new FixedEntitlements(mode, await LoadAccountAsync(app.Services, email, time, ct));
            await app.StartAsync(ct);
            return new LocalDesk(app);
        }
        catch
        {
            await app.DisposeAsync();
            throw;
        }
    }

    /// <summary>Only reads leave the server: GETs, and the positions query (a POST because its filter model is a body).</summary>
    internal static bool IsRead(HttpRequest request) =>
        HttpMethods.IsGet(request.Method)
        || (HttpMethods.IsPost(request.Method) && string.Equals(request.Path.Value, QueryPath, StringComparison.Ordinal));

    /// <summary>The account as a principal, read once: the API's claims (id, email, roles, expiry, one per granted portfolio).</summary>
    private static async Task<ClaimsPrincipal> LoadAccountAsync(IServiceProvider services, string email, TimeProvider time, CancellationToken ct)
    {
        await using var scope = services.CreateAsyncScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<DeskUser>>();
        ct.ThrowIfCancellationRequested();
        var user = await users.FindByEmailAsync(email.Trim());
        var now = time.GetUtcNow();
        // The message never repeats the email (ADR-0031 §1: no emails in logs).
        if (user is null || !user.IsActiveAt(now) || DeskUser.IsLockedOutAt(user.LockoutEnabled, user.LockoutEnd, now))
            throw new LocalDeskException("No usable local account for --as: it doesn't exist, or it is disabled, expired or locked out. "
                + "Create one with Desk.UserAdmin against the local database.");
        var factory = scope.ServiceProvider.GetRequiredService<IUserClaimsPrincipalFactory<DeskUser>>();
        return await factory.CreateAsync(user);
    }

    public Task<JsonElement> GetJsonAsync(string path, CancellationToken ct) => SendAsync(new HttpRequestMessage(HttpMethod.Get, path), ct);

    public Task<JsonElement> PostJsonAsync(string path, object body, CancellationToken ct) =>
        SendAsync(new HttpRequestMessage(HttpMethod.Post, path) { Content = JsonContent.Create(body, body.GetType(), options: DeskApiClient.Json) }, ct);

    /// <summary>One read at a time against the local database; a failure becomes the same tool error as in API mode.</summary>
    private async Task<JsonElement> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        using var _ = request;
        await _one.WaitAsync(ct);
        try
        {
            using var res = await _http.SendAsync(request, ct);
            if (!res.IsSuccessStatusCode) throw await DeskApiClient.ProblemAsync(res, ct);
            return await res.Content.ReadFromJsonAsync<JsonElement>(DeskApiClient.Json, ct);
        }
        finally
        {
            _one.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        _http.Dispose();
        await _app.StopAsync(CancellationToken.None);
        await _app.DisposeAsync();
        _one.Dispose();
    }

    /// <summary>Set once, after the account is read and before the server starts; read by DI and by the request middleware.</summary>
    internal sealed class EntitlementsHolder
    {
        public FixedEntitlements? Fixed { get; set; }
    }

    /// <summary>The server the host runs on: the in-memory test server, never a socket (asserted by the tests).</summary>
    public IServer Server => _app.Services.GetRequiredService<IServer>();
}
