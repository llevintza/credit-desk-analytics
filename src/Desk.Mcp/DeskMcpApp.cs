using System.Reflection;
using Desk.Mcp.LocalDb;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;

namespace Desk.Mcp;

/// <summary>
/// <c>desk-mcp login | logout | serve --api &lt;origin&gt; [--live]</c>, or <c>serve --db --as &lt;email&gt;</c> (ADR-0031).
/// Exit codes: 0 ok, 1 sign-in refused or failed (or no usable local account), 2 bad arguments, a refused origin or a
/// non-local database host, 130 cancelled. Everything but the protocol goes to <paramref name="stderr"/>.
/// <paramref name="openLocal"/> is the one step of local-DB mode that connects; tests swap it to prove a refused host
/// never gets that far.
/// </summary>
internal sealed class DeskMcpApp(TextWriter stderr, ICredentialPrompt prompt, Func<string, string?> env, TimeProvider time,
    Func<HttpMessageHandler>? handler = null, Func<IConfiguration, string, CancellationToken, Task<LocalDesk>>? openLocal = null)
{
    /// <summary>
    /// The settings local-DB mode reads from the environment, as the API names them: one connection string per source
    /// and the <c>DATABASE_URL</c> fallback, the pool size, the entitlement mode and the cache size. Nothing else, and
    /// never a <c>.env</c> file: compose or the shell puts them in the environment.
    /// </summary>
    internal static readonly IReadOnlyList<string> LocalDbSettings =
    [
        .. LocalHosts.Sources.Select(s => $"ConnectionStrings__{s}"),
        "DATABASE_URL", "DB_MAX_POOL_SIZE", "ENTITLEMENTS_MODE", "POSITIONS_CACHE_MB",
    ];

    public const string Usage = """
        Usage:
          desk-mcp login  --api <origin> [--live]   sign in (prompts for email and password) and save the refresh token
          desk-mcp logout --api <origin> [--live]   end the saved sign-in and delete its token file
          desk-mcp serve  --api <origin> [--live]   run the MCP server on stdin/stdout
          desk-mcp serve  --db --as <email>         run it over a local database as that local account (no API)
        http:// is allowed only for localhost; any host but localhost, 127.0.0.1 and [::1] also needs --live (ADR-0031 D17).
        --db reads ConnectionStrings__* (or DATABASE_URL) from the environment and refuses any database host but
        localhost, 127.0.0.1 and [::1] (compose publishes its database on localhost:5432).
        """;

    public static string Version { get; } =
        typeof(DeskMcpApp).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0] ?? "0.0.0";

    public async Task<int> RunAsync(string[] args, Stream stdin, Stream stdout, CancellationToken ct)
    {
        if (!TryParse(args, out var command, out var api, out var live, out var asEmail))
        {
            await stderr.WriteLineAsync(Usage);
            return 2;
        }
        if (asEmail is not null)
            return await ServeLocalAsync(asEmail, stdin, stdout, ct);
        if (ApiOrigin.TryParse(api, live, out var error) is not { } origin)
        {
            await stderr.WriteLineAsync(error);
            return 2;
        }
        if (TokenStore.ConfigDirectory(env) is not { } dir)
        {
            await stderr.WriteLineAsync("No user config directory: set HOME or XDG_CONFIG_HOME.");
            return 2;
        }
        var store = new TokenStore(dir, origin);
        try
        {
            return command switch
            {
                "login" => await LoginAsync(store, ct),
                "logout" => await LogoutAsync(store, ct),
                _ => await ServeAsync(store, stdin, stdout, ct),
            };
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return 130;
        }
        catch (McpException e)
        {
            await stderr.WriteLineAsync(Redact.Text(e.Message));
            return 1;
        }
    }

    private static bool TryParse(string[] args, out string command, out string? api, out bool live, out string? asEmail)
    {
        command = args.Length > 0 ? args[0] : "";
        api = null;
        live = false;
        asEmail = null;
        var db = false;
        if (command is not ("login" or "logout" or "serve")) return false;
        for (var i = 1; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--api" when i + 1 < args.Length && api is null:
                    api = args[++i];
                    break;
                case "--live":
                    live = true;
                    break;
                case "--db" when command == "serve" && !db:
                    db = true;
                    break;
                case "--as" when i + 1 < args.Length && asEmail is null:
                    asEmail = args[++i];
                    break;
                default:
                    return false;
            }
        }
        // --db goes with --as and nothing else; without --db it's API mode, which needs --api.
        return db
            ? api is null && !live && !string.IsNullOrWhiteSpace(asEmail)
            : api is not null && asEmail is null;
    }

    private HttpClient NewHttpClient(ApiOrigin origin)
    {
        var http = new HttpClient(handler?.Invoke() ?? new SocketsHttpHandler { AllowAutoRedirect = false })
        {
            BaseAddress = origin.Uri,
            Timeout = TimeSpan.FromSeconds(30),
        };
        http.DefaultRequestHeaders.UserAgent.ParseAdd($"desk-mcp/{Version}");
        return http;
    }

    private DeskApiClient NewApiClient(TokenStore store, HttpClient http, ILoggerFactory logs) =>
        new(http, store, new RequestGate(time), time, logs.CreateLogger<DeskApiClient>());

    private async Task<int> LoginAsync(TokenStore store, CancellationToken ct)
    {
        if (!prompt.Interactive)
        {
            await stderr.WriteLineAsync("desk-mcp login needs a terminal: it prompts for the email and the password.");
            return 2;
        }
        var email = prompt.ReadLine("Email: ").Trim();
        var password = prompt.ReadSecret("Password: ");
        using var logs = LoggerFactory.Create(b => b.AddProvider(new StderrLoggerProvider(stderr)));
        using var http = NewHttpClient(store.Origin);
        var tokens = await NewApiClient(store, http, logs).LoginAsync(email, password, ct);
        if (tokens is null)
        {
            await stderr.WriteLineAsync("Login failed: invalid email or password, or the account is locked, disabled or expired.");
            return 1;
        }
        store.Write(tokens.RefreshToken);
        await stderr.WriteLineAsync($"Signed in to {store.Origin}. The refresh token is in {store.FilePath} (0600).");
        return 0;
    }

    private async Task<int> LogoutAsync(TokenStore store, CancellationToken ct)
    {
        using var logs = LoggerFactory.Create(b => b.AddProvider(new StderrLoggerProvider(stderr)));
        using var http = NewHttpClient(store.Origin);
        var ended = await NewApiClient(store, http, logs).LogoutAsync(ct);
        await stderr.WriteLineAsync(ended ? $"Signed out of {store.Origin}." : $"Not signed in to {store.Origin}.");
        return 0;
    }

    private async Task<int> ServeAsync(TokenStore store, Stream stdin, Stream stdout, CancellationToken ct)
    {
        var builder = NewServerBuilder(stdin, stdout);
        builder.Services.AddSingleton(store);
        builder.Services.AddSingleton(_ => NewHttpClient(store.Origin));
        builder.Services.AddSingleton(_ => new RequestGate(time));
        builder.Services.AddSingleton<DeskApiClient>();
        builder.Services.AddSingleton<IDeskReader>(sp => sp.GetRequiredService<DeskApiClient>());
        using var host = builder.Build();
        var log = host.Services.GetRequiredService<ILoggerFactory>().CreateLogger("Desk.Mcp.Serve");
        if (store.Read() is null)
            log.LogWarning("Not signed in to {Origin}: tools will ask for `desk-mcp login --api {Origin}`", store.Origin.Value, store.Origin.Value);
        log.LogInformation("desk-mcp {Version} serving {Origin} on stdio", Version, store.Origin.Value);
        await host.RunAsync(ct);
        return 0;
    }

    /// <summary>
    /// <c>serve --db --as &lt;email&gt;</c> (ADR-0031 §3, #558): the host check first, with no connection and no DNS
    /// lookup; then the in-process read handlers over the local database, as the local account.
    /// </summary>
    private async Task<int> ServeLocalAsync(string email, Stream stdin, Stream stdout, CancellationToken ct)
    {
        var config = LocalDbConfiguration();
        if (LocalHosts.Check(config) is { } refused)
        {
            await stderr.WriteLineAsync(refused);
            return 2;
        }
        LocalDesk desk;
        try
        {
            desk = await (openLocal ?? OpenLocalAsync)(config, email, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return 130;
        }
        catch (InvalidOperationException e) when (e.Message.StartsWith(Desk.Api.Positions.EntitlementsMode.ConfigKey, StringComparison.Ordinal))
        {
            await stderr.WriteLineAsync(e.Message);
            return 2;
        }
        catch (LocalDeskException e)
        {
            await stderr.WriteLineAsync(e.Message);
            return 1;
        }
        catch (Exception e) when (e is Npgsql.NpgsqlException or TimeoutException or InvalidOperationException)
        {
            // Type and message only: Npgsql names the host but never the password (as Desk.UserAdmin reports it).
            await stderr.WriteLineAsync(Redact.Text($"Could not read the local account from the database: {e.GetType().Name}: {e.Message}"));
            return 1;
        }
        await using (desk)
        {
            var builder = NewServerBuilder(stdin, stdout);
            builder.Services.AddSingleton<IDeskReader>(desk);
            using var host = builder.Build();
            host.Services.GetRequiredService<ILoggerFactory>().CreateLogger("Desk.Mcp.Serve")
                .LogInformation("desk-mcp {Version} serving the local database on stdio (local-DB mode)", Version);
            try
            {
                await host.RunAsync(ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return 130;
            }
        }
        return 0;
    }

    private Task<LocalDesk> OpenLocalAsync(IConfiguration config, string email, CancellationToken ct) =>
        LocalDesk.OpenAsync(config, email, time, new StderrLoggerProvider(stderr), ct);

    /// <summary>Only <see cref="LocalDbSettings"/>, read through <c>env</c> (the process environment in production).</summary>
    internal IConfiguration LocalDbConfiguration() => new ConfigurationBuilder()
        .AddInMemoryCollection(LocalDbSettings
            .Select(k => new KeyValuePair<string, string?>(k.Replace("__", ":", StringComparison.Ordinal), env(k)))
            .Where(p => !string.IsNullOrEmpty(p.Value)))
        .Build();

    /// <summary>The MCP server (stdio, the tools, the catalog) without its reader: each mode adds its own <see cref="IDeskReader"/>.</summary>
    private HostApplicationBuilder NewServerBuilder(Stream stdin, Stream stdout)
    {
        var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings { DisableDefaults = true });
        builder.Logging.ClearProviders();
        builder.Logging.AddProvider(new StderrLoggerProvider(stderr));
        builder.Services.AddSingleton(time);
        builder.Services.AddSingleton<DeskCatalog>();
        builder.Services
            .AddMcpServer(o => o.ServerInfo = new Implementation { Name = "desk", Title = "Credit desk (read-only)", Version = Version })
            .WithStreamServerTransport(stdin, stdout)
            .WithTools<DeskTools>()
            .WithTools<PositionTools>()
            .WithTools<FundTools>()
            .WithTools<InsightTools>()
            .WithTools<DealTools>();
        return builder;
    }
}
