using Desk.Mcp.LocalDb;
using Microsoft.Extensions.Configuration;

namespace Desk.Mcp.Tests;

/// <summary>
/// #558: local-DB mode refuses every database host but a local one, before anything connects (ADR-0031 §3). The check
/// is string work only: these tests run with no database and no network, and the CLI tests prove the step that would
/// connect is never reached.
/// </summary>
public sealed class LocalHostsTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>A marker in the database name, built at run time: if any of the connection string leaked, this would.</summary>
    private static readonly string Secret = Guid.NewGuid().ToString("N");

    private static IConfiguration Config(params (string Key, string Value)[] pairs) => new ConfigurationBuilder()
        .AddInMemoryCollection(pairs.Select(p => new KeyValuePair<string, string?>(p.Key, p.Value)))
        .Build();

    private static string Cs(string host) => $"Host={host};Database={Secret};Username=desk";

    [Theory]
    [InlineData("localhost")]
    [InlineData("LOCALHOST")]
    [InlineData("127.0.0.1")]
    [InlineData("::1")]
    [InlineData("[::1]")]
    [InlineData("0:0:0:0:0:0:0:1")]
    [InlineData("[0:0:0:0:0:0:0:1]")]
    public void Local_hosts_are_allowed(string host) => Assert.True(LocalHosts.IsLocal(host));

    [Theory]
    [InlineData("localhost.evil.com")]
    [InlineData("evil.localhost")]
    [InlineData("localhost.")]
    [InlineData("127.0.0.1.nip.io")]
    [InlineData("127.0.0.2")]
    [InlineData("127.1")]
    [InlineData("0.0.0.0")]
    [InlineData("::")]
    [InlineData("::ffff:127.0.0.1")]
    [InlineData("[::ffff:127.0.0.1]")]
    [InlineData("::1%lo0")]
    [InlineData("[::1%25lo0]")]
    [InlineData("fe80::1")]
    [InlineData("[::2]")]
    [InlineData("[::1")]
    [InlineData("ep-quiet-sky-123456.us-east-2.aws.neon.tech")]
    [InlineData("ep-quiet-sky-123456-pooler.eu-central-1.aws.neon.tech")]
    [InlineData("desk.onrender.com")]
    [InlineData("/var/run/postgresql")]
    [InlineData("app")]
    [InlineData("postgres")]
    [InlineData("POSTGRES")]
    [InlineData("postgres.")]
    [InlineData("local host")]
    [InlineData("")]
    public void Anything_else_is_refused(string host) => Assert.False(LocalHosts.IsLocal(host));

    [Theory]
    [InlineData("localhost", "localhost")]
    [InlineData("localhost:5432", "localhost")]
    [InlineData("[::1]", "[::1]")]
    [InlineData("[::1]:5432", "[::1]")]
    [InlineData("[::1]evil.com", "[::1]evil.com")]
    [InlineData("[::1]:54x", "[::1]:54x")]
    [InlineData("::1", "::1")]
    [InlineData("evil.com:x", "evil.com:x")]
    public void HostOf_strips_only_a_numeric_port(string entry, string host) => Assert.Equal(host, LocalHosts.HostOf(entry));

    [Fact]
    public void All_sources_on_a_local_host_pass() =>
        Assert.Null(LocalHosts.Check(Config(("DATABASE_URL", Cs("localhost")))));

    [Fact]
    public void A_postgres_uri_on_a_local_host_passes() =>
        Assert.Null(LocalHosts.Check(Config(("DATABASE_URL", $"postgres://desk@[::1]:5432/{Secret}"))));

    [Theory]
    [InlineData("App")]
    [InlineData("Core")]
    [InlineData("Reference")]
    public void One_remote_source_is_enough_to_refuse_naming_the_host_only(string source)
    {
        var host = "ep-quiet-sky-123456.us-east-2.aws.neon.tech";
        var error = LocalHosts.Check(Config(("DATABASE_URL", Cs("localhost")), ($"ConnectionStrings:{source}", Cs(host))));
        Assert.NotNull(error);
        Assert.Contains($"the {source} database host '{host}' is not local", error);
        Assert.DoesNotContain(Secret, error);
        Assert.DoesNotContain("Username", error, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void A_neon_uri_is_refused_without_echoing_it()
    {
        var error = LocalHosts.Check(Config(("DATABASE_URL", $"postgresql://desk@ep-quiet-sky-123456.us-east-2.aws.neon.tech/{Secret}?sslmode=require")));
        Assert.Contains("'ep-quiet-sky-123456.us-east-2.aws.neon.tech' is not local", error);
        Assert.DoesNotContain(Secret, error);
    }

    [Theory]
    [InlineData("localhost,ep-quiet-sky-123456.us-east-2.aws.neon.tech", "ep-quiet-sky-123456.us-east-2.aws.neon.tech")]
    [InlineData("localhost:5432,evil.example:5432", "evil.example")]
    [InlineData("localhost.evil.com", "localhost.evil.com")]
    public void Every_host_of_a_multi_host_list_must_be_local(string hosts, string refused) =>
        Assert.Contains($"'{refused}' is not local", LocalHosts.Check(Config(("DATABASE_URL", Cs(hosts)))));

    /// <summary>
    /// #637: the compose service name resolves through DNS (a search domain could send it to a remote server), so it is
    /// refused like any other name, on every source and in a multi-host list, and the message names only loopback hosts.
    /// </summary>
    [Theory]
    [InlineData("postgres")]
    [InlineData("localhost:5432,postgres:5432")] // a leading quote before postgres:<digit> reads as an image literal to ci-image-pins
    [InlineData("localhost,postgres")]
    public void The_bare_compose_service_name_is_refused(string hosts)
    {
        var error = LocalHosts.Check(Config(("DATABASE_URL", Cs(hosts))));
        Assert.NotNull(error);
        Assert.Contains("'postgres' is not local", error);
        Assert.Contains("Only localhost, 127.0.0.1 and [::1] are allowed", error);
        Assert.DoesNotContain(Secret, error);
    }

    [Fact]
    public void Server_is_read_like_Host() =>
        Assert.Contains("'evil.example' is not local", LocalHosts.Check(Config(("DATABASE_URL", $"Server=evil.example;Database=desk"))));

    [Fact]
    public void A_connection_string_without_a_host_is_refused_so_PGHOST_cannot_pick_one() =>
        Assert.Contains("names no host", LocalHosts.Check(Config(("DATABASE_URL", "Database=desk;Username=desk"))));

    [Fact]
    public void No_connection_string_names_the_settings_to_set() =>
        Assert.Contains("set ConnectionStrings__Core or DATABASE_URL", LocalHosts.Check(Config()));

    [Theory]
    [InlineData("Host=localhost;NoSuchKeyword=1")]
    [InlineData("postgres://[bad")]
    public void An_unreadable_connection_string_is_refused_without_echoing_it(string raw)
    {
        var error = LocalHosts.Check(Config(("DATABASE_URL", raw)));
        Assert.Contains("can't be read", error);
        Assert.DoesNotContain(raw, error);
    }

    [Fact]
    public void A_refused_host_is_printed_on_one_line_and_capped()
    {
        var shown = LocalHosts.Printable("evil\u0007\n" + new string('a', 300) + ".example");
        Assert.DoesNotContain('\u0007', shown);
        Assert.DoesNotContain('\n', shown);
        Assert.Equal(121, shown.Length);
        Assert.EndsWith("…", shown);
        Assert.Equal("localhost.evil.com", LocalHosts.Printable("localhost.evil.com"));
    }

    // ---- the CLI: exit 2 and nothing connects ----

    /// <summary>The step that would connect, as a fake that fails the test if reached.</summary>
    private sealed class NeverConnect
    {
        public int Calls;

        public Task<LocalDesk> OpenAsync(IConfiguration config, string email, CancellationToken ct)
        {
            Interlocked.Increment(ref Calls);
            throw new InvalidOperationException("local-DB mode tried to connect");
        }
    }

    private static async Task<(int Code, string Stderr, int Connects)> RunAsync(Func<string, string?> env, params string[] args)
    {
        var stderr = new StringWriter();
        var never = new NeverConnect();
        var app = new DeskMcpApp(stderr, new FakePrompt("", ""), env, TimeProvider.System, openLocal: never.OpenAsync);
        var code = await app.RunAsync(args, Stream.Null, Stream.Null, Ct);
        return (code, stderr.ToString(), never.Calls);
    }

    [Theory]
    [InlineData("localhost.evil.com")]
    [InlineData("ep-quiet-sky-123456.us-east-2.aws.neon.tech")]
    [InlineData("[::ffff:127.0.0.1]")]
    [InlineData("10.0.0.5")]
    [InlineData("postgres")]
    public async Task Serve_db_refuses_a_remote_host_with_exit_2_before_any_connection(string host)
    {
        var (code, stderr, connects) = await RunAsync(McpSession.LocalEnv(Cs(host)), "serve", "--db", "--as", "viewer@desk.example");
        Assert.Equal(2, code);
        Assert.Equal(0, connects);
        Assert.Contains($"'{host}' is not local", stderr);
        Assert.DoesNotContain(Secret, stderr);
        Assert.DoesNotContain("viewer@desk.example", stderr);
    }

    [Fact]
    public async Task Serve_db_with_no_connection_string_is_exit_2_and_never_connects()
    {
        var (code, stderr, connects) = await RunAsync(_ => null, "serve", "--db", "--as", "viewer@desk.example");
        Assert.Equal(2, code);
        Assert.Equal(0, connects);
        Assert.Contains("No connection string", stderr);
    }

    [Fact]
    public async Task Serve_db_on_a_local_host_goes_on_to_connect()
    {
        // The fake connector throws InvalidOperationException, reported as a failed account read (exit 1).
        var (code, stderr, connects) = await RunAsync(McpSession.LocalEnv(Cs("localhost")), "serve", "--db", "--as", "viewer@desk.example");
        Assert.Equal(1, connects);
        Assert.Equal(1, code);
        Assert.Contains("Could not read the local account", stderr);
    }

    [Theory]
    [InlineData("serve", "--db")]
    [InlineData("serve", "--db", "--as")]
    [InlineData("serve", "--db", "--as", " ")]
    [InlineData("serve", "--as", "viewer@desk.example")]
    [InlineData("serve", "--db", "--as", "a@desk.example", "--api", "http://localhost")]
    [InlineData("serve", "--db", "--as", "a@desk.example", "--live")]
    [InlineData("serve", "--db", "--db", "--as", "a@desk.example")]
    [InlineData("serve", "--db", "--as", "a@desk.example", "--as", "b@desk.example")]
    [InlineData("serve", "--api", "http://localhost", "--as", "a@desk.example")]
    [InlineData("login", "--db", "--as", "a@desk.example")]
    [InlineData("logout", "--db", "--as", "a@desk.example")]
    public async Task Bad_db_arguments_print_the_usage_with_exit_2(params string[] args)
    {
        var (code, stderr, connects) = await RunAsync(McpSession.LocalEnv(Cs("localhost")), args);
        Assert.Equal(2, code);
        Assert.Equal(0, connects);
        Assert.Contains("desk-mcp serve  --db --as <email>", stderr);
    }

    [Fact]
    public void Local_db_mode_reads_only_its_named_settings()
    {
        var seen = new List<string>();
        var app = new DeskMcpApp(TextWriter.Null, new FakePrompt("", ""), name => { seen.Add(name); return name == "DATABASE_URL" ? Cs("localhost") : null; },
            TimeProvider.System);
        var config = app.LocalDbConfiguration();
        Assert.Equal(DeskMcpApp.LocalDbSettings, seen);
        Assert.Equal(Cs("localhost"), config["DATABASE_URL"]);
        Assert.Null(config["ConnectionStrings:App"]);
    }
}
