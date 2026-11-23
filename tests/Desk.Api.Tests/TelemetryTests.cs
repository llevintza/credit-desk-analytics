using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using Desk.Api.Admin;
using Desk.Api.Positions;
using Desk.Api.Telemetry;
using Desk.Data.App;
using Desk.Data.Auth;
using Desk.Data.Grid;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using OpenTelemetry;
using OpenTelemetry.Logs;
using OpenTelemetry.Metrics;
using OpenTelemetry.Trace;

namespace Desk.Api.Tests;

/// <summary>
/// ADR-0037 (#696): with <c>OTEL_EXPORTER_OTLP_ENDPOINT</c> set, the API exports server spans with route templates,
/// Npgsql spans, the <c>Levisoft.CreditDesk</c> counters and logs with trace ids, through the same pipeline as the
/// OTLP exporter (an in-memory exporter is added next to it; the OTLP endpoint is a closed local port). With it unset,
/// nothing is registered and nothing is exported.
/// </summary>
[Collection(ApiCollection.Name)]
public sealed class TelemetryTests(PostgresApiFactory api)
{
    /// <summary>A closed local port: the OTLP exporter is registered but every export fails fast and goes nowhere.</summary>
    private const string DeadEndpoint = "http://127.0.0.1:9";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed record Telemetry(
        WebApplicationFactory<Program> Host, SyncList<Activity> Spans, SyncList<MetricSnapshot> Metrics, SyncList<LogRecord> Logs)
    {
        /// <summary>Waits (bounded) for spans: a server span ends after the test client has its response.</summary>
        public async Task<Activity[]> SpansAsync(Func<Activity, bool> match, int atLeast = 1)
        {
            for (var i = 0; i < 100; i++)
            {
                var found = Spans.Snapshot().Where(match).ToArray();
                if (found.Length >= atLeast) return found;
                await Task.Delay(50, Ct);
            }
            Assert.Fail("The expected spans were not exported in time.");
            return [];
        }

        /// <summary>The latest exported (cumulative) value of a counter, summed over the points with these labels.</summary>
        public long Counter(string name, params (string Key, string Value)[] labels)
        {
            Host.Services.GetRequiredService<MeterProvider>().ForceFlush(10_000); // false: the OTLP reader's export to the closed port fails
            var latest = Metrics.Snapshot().LastOrDefault(m => m.Name == name);
            return latest is null ? 0 : latest.MetricPoints.Where(p => labels.All(l => Has(p, l.Key, l.Value))).Sum(p => p.GetSumLong());
        }

        private static bool Has(MetricPoint point, string key, string value)
        {
            foreach (var tag in point.Tags)
                if (tag.Key == key) return Equals(tag.Value, value);
            return false;
        }
    }

    private Telemetry WithTelemetry(params (string Key, string Value)[] settings) =>
        Capture(api.WithSettings([("OTEL_EXPORTER_OTLP_ENDPOINT", DeadEndpoint), ("DEMO_ACCOUNTS_MAX", "100"), .. settings]));

    private static Telemetry Capture(WebApplicationFactory<Program> host)
    {
        var spans = new SyncList<Activity>();
        var metrics = new SyncList<MetricSnapshot>();
        var logs = new SyncList<LogRecord>();
        var captured = host.WithWebHostBuilder(b => b.ConfigureTestServices(s =>
        {
            // Configure-only: these never create a provider, so they show exactly what the app itself registered.
            s.ConfigureOpenTelemetryTracerProvider(t => t.AddInMemoryExporter(spans));
            s.ConfigureOpenTelemetryMeterProvider(m => m.AddInMemoryExporter(metrics));
            s.ConfigureOpenTelemetryLoggerProvider(l => l.AddInMemoryExporter(logs));
        }));
        return new Telemetry(captured, spans, metrics, logs);
    }

    private async Task<HttpClient> SignedInAsync(WebApplicationFactory<Program> host, string role = Roles.Viewer)
    {
        var user = await api.CreateUserAsync(role);
        var client = PostgresApiFactory.NewClient(host);
        await PostgresApiFactory.LoginAsync(client, user.Email!);
        return client;
    }

    private static string? Tag(Activity span, string key) => span.GetTagItem(key)?.ToString();

    private static bool IsServer(Activity span, string path) => span.Kind == ActivityKind.Server && Tag(span, "url.path") == path;

    [Fact]
    public async Task A_request_produces_a_server_span_with_the_route_template_and_its_database_spans()
    {
        var t = WithTelemetry();
        await using var _ = t.Host;
        var client = await SignedInAsync(t.Host);

        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/presets/positions", Ct)).StatusCode);

        var server = (await t.SpansAsync(s => IsServer(s, "/api/presets/positions"))).Single();
        Assert.Equal("/api/presets/{page}", Tag(server, "http.route"));
        Assert.Equal("GET /api/presets/{page}", server.DisplayName);
        Assert.Equal("200", Tag(server, "http.response.status_code"));
        // The request's own queries are Npgsql client spans in its trace.
        var sql = await t.SpansAsync(s => s.Kind == ActivityKind.Client && s.Source.Name == "Npgsql" && s.TraceId == server.TraceId);
        Assert.All(sql, s => Assert.Equal(server.SpanId, FindRoot(t, s).SpanId));
    }

    /// <summary>Walks a span's parents up to the server span of its trace.</summary>
    private static Activity FindRoot(Telemetry t, Activity span)
    {
        var all = t.Spans.Snapshot().ToDictionary(s => s.SpanId);
        while (span.Kind != ActivityKind.Server && all.TryGetValue(span.ParentSpanId, out var parent))
            span = parent;
        return span;
    }

    [Fact]
    public async Task Health_static_files_and_the_spa_are_never_traced()
    {
        var t = WithTelemetry();
        await using var _ = t.Host;
        var client = PostgresApiFactory.NewClient(t.Host);

        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/health", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/positions", Ct)).StatusCode);
        await client.GetAsync("/api/health", Ct); // R705-1: whether or not #702 has mapped it yet
        // A traced request after them: once its span is out, theirs would be too.
        await client.GetAsync("/api/me", Ct);
        await t.SpansAsync(s => IsServer(s, "/api/me"));

        Assert.DoesNotContain(t.Spans.Snapshot(), s => Tag(s, "url.path") is "/health" or "/positions" or "/api/health");
    }

    [Fact]
    public async Task Query_strings_are_redacted_on_server_and_client_spans()
    {
        var t = WithTelemetry();
        await using var _ = t.Host;
        const string secret = "s3cret-value";

        await PostgresApiFactory.NewClient(t.Host).GetAsync($"/api/nope?token={secret}", Ct);
        var server = (await t.SpansAsync(s => IsServer(s, "/api/nope"))).Single();
        Assert.Null(Tag(server, "url.query")); // redacted by the instrumentation, then dropped (SpanScrubber)

        // An outbound call through the app's HttpClient factory, as the GA relay and the GitHub check make them.
        var http = t.Host.Services.GetRequiredService<IHttpClientFactory>().CreateClient();
        await Assert.ThrowsAnyAsync<HttpRequestException>(() => http.GetAsync($"{DeadEndpoint}/mp/collect?api_secret={secret}", Ct));
        var outbound = (await t.SpansAsync(s => s.Kind == ActivityKind.Client && Tag(s, "url.full")?.Contains("/mp/collect") == true)).Single();
        Assert.Equal($"{DeadEndpoint}/mp/collect", Tag(outbound, "url.full"));

        Assert.DoesNotContain(t.Spans.Snapshot(), s => s.TagObjects.Any(tag => tag.Value?.ToString()?.Contains(secret) == true));
    }

    [Fact]
    public async Task Spans_carry_no_client_address_user_agent_or_database_login()
    {
        var t = WithTelemetry();
        await using var _ = t.Host;
        const string agent = "VisitorBrowser/9.9 (scrub-check)";
        var client = await SignedInAsync(t.Host);
        client.DefaultRequestHeaders.UserAgent.ParseAdd(agent);

        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/presets/positions", Ct)).StatusCode);

        var server = (await t.SpansAsync(s => IsServer(s, "/api/presets/positions"))).Single();
        var sql = await t.SpansAsync(s => s.Source.Name == "Npgsql" && s.TraceId == server.TraceId);
        foreach (var span in t.Spans.Snapshot())
        {
            foreach (var key in new[] { "user_agent.original", "client.address", "network.peer.address", "url.query", "db.user", "db.connection_string" })
                Assert.Null(span.GetTagItem(key));
            Assert.DoesNotContain(span.TagObjects, tag => tag.Value?.ToString()?.Contains("scrub-check") == true);
        }
        Assert.All(sql, s =>
        {
            Assert.Null(s.GetTagItem("server.address"));
            Assert.Null(s.GetTagItem("server.port"));
        });
        // The SQL stays on the command spans (CONNECT has none): every client value is a parameter.
        Assert.Contains(sql, s => (s.GetTagItem("db.query.text") ?? s.GetTagItem("db.statement")) is not null);
        Assert.NotNull(server.GetTagItem("server.address")); // our own host on server spans is kept
    }

    [Fact]
    public async Task The_sampler_ratio_comes_from_config()
    {
        var t = WithTelemetry((TelemetrySetup.SampleRatioKey, "0"));
        await using var _ = t.Host;
        var client = PostgresApiFactory.NewClient(t.Host);

        await client.GetAsync("/api/me", Ct);
        await client.GetAsync("/api/me", Ct);

        // Ratio 0 drops every root trace, while the log pipeline still runs (its start-up line is there).
        Assert.Contains(t.Logs.Snapshot(), l => Template(l) == "OpenTelemetry export is {State}." && Attribute(l, "State") == "on");
        await Task.Delay(200, Ct);
        Assert.DoesNotContain(t.Spans.Snapshot(), s => s.Kind == ActivityKind.Server);
    }

    [Theory]
    [InlineData("1", "00", true)] // a caller asking not to be traced still is
    [InlineData("1", "01", true)]
    [InlineData("0", "01", false)] // a caller asking to be traced can't beat a lowered ratio
    [InlineData("0", "00", false)]
    public async Task An_inbound_sampled_flag_never_decides_what_is_recorded(string ratio, string flag, bool recorded)
    {
        var t = WithTelemetry((TelemetrySetup.SampleRatioKey, ratio));
        await using var _ = t.Host;
        var client = PostgresApiFactory.NewClient(t.Host);
        var traceId = ActivityTraceId.CreateRandom();
        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/me");
        request.Headers.Add("traceparent", $"00-{traceId.ToHexString()}-{ActivitySpanId.CreateRandom().ToHexString()}-{flag}");

        await client.SendAsync(request, Ct);
        // A request without the header after it: once its span (or none) is settled, this one's would be too.
        await client.GetAsync("/api/me?after", Ct);
        if (ratio == "1") await t.SpansAsync(s => IsServer(s, "/api/me") && s.TraceId != traceId);
        else await Task.Delay(300, Ct);

        var spans = t.Spans.Snapshot().Where(s => s.Kind == ActivityKind.Server && s.TraceId == traceId).ToList();
        Assert.Equal(recorded, spans.Count == 1);
        // The inbound trace id is kept when recorded, so a browser's trace joins the API's (#697).
        if (recorded) Assert.Equal(traceId, spans[0].TraceId);
    }

    [Fact]
    public async Task Third_party_clients_send_no_trace_or_baggage_headers()
    {
        // GitHub access on, so its typed client is registered (settings as the repo-access tests use them).
        var t = WithTelemetry(
            ("GitHubAccess:Enabled", "true"), ("GitHubAccess:ClientId", "Iv1.test"), ("GitHubAccess:ClientSecret", "not-a-real-secret"),
            ("GitHubAccess:CallbackUrl", "https://api.example/api/repo-access/github/callback"), ("GitHubAccess:Repository", "labs/private-repo"),
            ("GitHubAccess:IntakeRepository", "me/intake"), ("GitHubAccess:ReturnUrls:0", "https://web.example/app/"));
        await using var _ = t.Host;
        var clients = t.Host.Services.GetRequiredService<IHttpClientFactory>();
        using var activity = new Activity("visitor request").SetIdFormat(ActivityIdFormat.W3C).Start();
        activity.AddBaggage("visitor", "chosen-by-the-caller");

        var ga = await HeaderCapture.SendAsync(clients.CreateClient(Desk.Api.Analytics.GaRelay.HttpClientName), Ct);
        var gitHub = await HeaderCapture.SendAsync(clients.CreateClient(nameof(Desk.Api.RepoAccess.IGitHubClient)), Ct);
        var plain = await HeaderCapture.SendAsync(clients.CreateClient(), Ct); // the control: the runtime does inject them

        Assert.Contains("traceparent:", plain, StringComparison.OrdinalIgnoreCase);
        foreach (var headers in new[] { ga, gitHub })
        {
            Assert.DoesNotContain("traceparent:", headers, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("tracestate:", headers, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("baggage:", headers, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("chosen-by-the-caller", headers, StringComparison.Ordinal);
        }
        // The SDK's own propagator is trace context only, so an inbound baggage header is never extracted.
        Assert.IsType<OpenTelemetry.Context.Propagation.TraceContextPropagator>(OpenTelemetry.Context.Propagation.Propagators.DefaultTextMapPropagator);
    }

    [Fact]
    public async Task The_business_counters_increment_with_closed_label_values()
    {
        var t = WithTelemetry();
        await using var _ = t.Host;
        var anonymous = PostgresApiFactory.NewClient(t.Host);

        Assert.Equal(HttpStatusCode.Unauthorized,
            (await PostgresApiFactory.PostLoginAsync(anonymous, $"nobody-{Guid.NewGuid():N}@example.com")).StatusCode);
        var client = await SignedInAsync(t.Host);
        // A page size no other test asks for, so the first block is a cache miss and the second a hit.
        var query = new GridRequest(Columns: ["deal_name", "cs01"], EndRow: 200 + Random.Shared.Next(1, 999));
        Assert.Equal(HttpStatusCode.OK, (await client.PostAsJsonAsync("/api/positions/query", query, Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.PostAsJsonAsync("/api/positions/query", query, Ct)).StatusCode);
        var export = await client.PostAsJsonAsync("/api/positions/export", new GridRequest(Columns: ["deal_name"]), Ct);
        Assert.Equal(HttpStatusCode.OK, export.StatusCode);
        await export.Content.ReadAsStringAsync(Ct);
        Assert.Equal(HttpStatusCode.Accepted, (await anonymous.PostAsJsonAsync("/api/access-requests",
            new { email = "visitor@example.com", name = "A Visitor", purpose = "Evaluating", website = "bot", startedAt = DateTimeOffset.UnixEpoch }, Ct)).StatusCode);

        Assert.True(t.Counter(DeskMetrics.LoginsName, ("outcome", "unknown_account")) >= 1);
        Assert.True(t.Counter(DeskMetrics.LoginsName, ("outcome", "success")) >= 1);
        Assert.True(t.Counter(DeskMetrics.GridQueriesName, ("format", "json"), ("cache", "miss")) >= 1);
        Assert.True(t.Counter(DeskMetrics.GridQueriesName, ("format", "json"), ("cache", "hit")) >= 1);
        Assert.True(t.Counter(DeskMetrics.ExportsName, ("outcome", "completed")) >= 1);
        Assert.True(t.Counter(DeskMetrics.AccessRequestsName, ("action", "submit"), ("outcome", "honeypot")) >= 1);

        // Every label of every Levisoft.CreditDesk point is from a closed set: no email, id or free text.
        string[] allowed = ["outcome", "format", "cache", "action"];
        foreach (var metric in t.Metrics.Snapshot().Where(m => m.MeterName == DeskMetrics.MeterName))
            foreach (var point in metric.MetricPoints)
                foreach (var tag in point.Tags)
                {
                    Assert.Contains(tag.Key, allowed);
                    Assert.DoesNotContain("@", tag.Value?.ToString() ?? "");
                }
    }

    [Fact]
    public async Task Logs_carry_the_trace_and_span_ids_of_the_request()
    {
        var t = WithTelemetry();
        await using var _ = t.Host;
        var anonymous = PostgresApiFactory.NewClient(t.Host);

        Assert.Equal(HttpStatusCode.Accepted, (await anonymous.PostAsJsonAsync("/api/access-requests",
            new { email = "visitor@example.com", name = "A Visitor", purpose = "Evaluating", startedAt = api.Time.GetUtcNow() }, Ct)).StatusCode);

        var server = (await t.SpansAsync(s => IsServer(s, "/api/access-requests"))).Last();
        var log = t.Logs.Snapshot().Last(l => Template(l) == "Access request {Outcome}" && l.TraceId == server.TraceId);
        Assert.NotEqual(default, log.SpanId);
        Assert.Equal("too_fast", Attribute(log, "Outcome"));
        // The template goes out, never the formatted text.
        Assert.Null(log.FormattedMessage);
    }

    [Fact]
    public async Task An_approval_exports_neither_the_generated_password_nor_the_email()
    {
        var t = WithTelemetry();
        await using var _ = t.Host;
        var email = $"demo-{Guid.NewGuid():N}@example.com";
        var row = new AccessRequest
        {
            Email = email,
            DisplayName = "A Visitor",
            Purpose = "Evaluating",
            Status = AccessRequestStatus.Pending,
            CreatedAt = api.Time.GetUtcNow(),
        };
        await using (var db = api.NewContext())
        {
            db.AccessRequests.Add(row);
            await db.SaveChangesAsync(Ct);
        }
        var admin = await SignedInAsync(t.Host, Roles.Admin);

        var res = await admin.PostAsync($"/api/admin/access-requests/{row.Id}/approve", null, Ct);
        var text = await res.Content.ReadAsStringAsync(Ct);
        Assert.True(res.StatusCode == HttpStatusCode.OK, text);
        var issued = JsonDocument.Parse(text).RootElement.GetProperty("password").GetString();
        Assert.False(string.IsNullOrEmpty(issued));

        var server = (await t.SpansAsync(s => s.Kind == ActivityKind.Server && Tag(s, "http.route") == "/api/admin/access-requests/{id:long}/approve")).Single();
        Assert.True(t.Counter(DeskMetrics.AccessRequestsName, ("action", "approve"), ("outcome", "approved")) >= 1);
        Assert.Contains(t.Logs.Snapshot(), l => l.TraceId == server.TraceId && Attribute(l, "Outcome") == "approved");

        var exported = t.Spans.Snapshot().SelectMany(s => s.TagObjects.Select(tag => tag.Value?.ToString() ?? ""))
            .Concat(t.Logs.Snapshot().SelectMany(l => (l.Attributes ?? []).Select(a => a.Value?.ToString() ?? "")))
            .ToList();
        Assert.DoesNotContain(exported, v => v.Contains(issued!, StringComparison.Ordinal));
        Assert.DoesNotContain(exported, v => v.Contains(email, StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task An_invalid_ratio_keeps_the_default_and_warns_without_echoing_the_value()
    {
        var t = WithTelemetry((TelemetrySetup.SampleRatioKey, "1.5"));
        await using var _ = t.Host;

        await PostgresApiFactory.NewClient(t.Host).GetAsync("/api/me", Ct);

        await t.SpansAsync(s => IsServer(s, "/api/me")); // the default ratio (1) traced it
        var warning = t.Logs.Snapshot().Single(l => Template(l) == "{Key} must be a number from 0 to 1; keeping {Ratio}.");
        Assert.Equal(LogLevel.Warning, warning.LogLevel);
        Assert.DoesNotContain(warning.Attributes!, a => a.Value?.ToString() == "1.5");
    }

    [Fact]
    public async Task Nothing_is_registered_or_exported_when_the_endpoint_is_unset()
    {
        // The shared fixture has no OTEL_EXPORTER_OTLP_ENDPOINT, like local runs and CI.
        var t = Capture(api.WithSettings());
        await using var _ = t.Host;
        var client = await SignedInAsync(t.Host);

        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/presets/positions", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.PostAsJsonAsync("/api/positions/query", new GridRequest(Columns: ["deal_name"]), Ct)).StatusCode);

        Assert.Null(t.Host.Services.GetService<TracerProvider>());
        Assert.Null(t.Host.Services.GetService<MeterProvider>());
        Assert.Null(t.Host.Services.GetService<LoggerProvider>());
        Assert.False(t.Host.Services.GetRequiredService<TelemetrySettings>().Enabled);
        Assert.Empty(t.Spans.Snapshot());
        Assert.Empty(t.Metrics.Snapshot());
        Assert.Empty(t.Logs.Snapshot());
        // The counters are still there for the handlers; with no provider listening they record nothing.
        Assert.NotNull(t.Host.Services.GetRequiredService<DeskMetrics>());
    }

    [Fact]
    public async Task The_metric_series_fit_the_free_tier_budget()
    {
        // ADR-0037 §4: a pass over the API, then every exported point is counted the way the backend counts series:
        // one per counter or gauge point, bounds + 3 per histogram point (the buckets, +Inf, sum and count).
        var t = WithTelemetry();
        await using var _ = t.Host;
        var anonymous = PostgresApiFactory.NewClient(t.Host);
        var client = await SignedInAsync(t.Host);
        var admin = await SignedInAsync(t.Host, Roles.Admin);
        foreach (var path in new[] { "/api/me", "/api/meta/as-of", "/api/meta/columns", "/api/meta/portfolios", "/api/presets/positions", "/api/funds", "/api/deals" })
            await client.GetAsync(path, Ct);
        await client.PostAsJsonAsync("/api/positions/query", new GridRequest(Columns: ["deal_name"]), Ct);
        await admin.GetAsync("/api/admin/access-requests", Ct);
        await anonymous.GetAsync("/api/me", Ct);
        await anonymous.GetAsync("/health", Ct);

        t.Host.Services.GetRequiredService<MeterProvider>().ForceFlush(10_000);
        var latest = t.Metrics.Snapshot().GroupBy(m => (m.MeterName, m.Name)).Select(g => g.Last()).ToList();
        var series = latest.Sum(Series);
        var byMeter = latest.GroupBy(m => m.MeterName).OrderBy(g => g.Key).Select(g => $"{g.Key}={g.Sum(Series)}");
        TestContext.Current.TestOutputHelper?.WriteLine($"ADR-0037 series after the pass: {series} ({string.Join(", ", byMeter)})");

        Assert.Contains(latest, m => m.Name == "http.server.request.duration");
        Assert.Contains(latest, m => m.MeterName == "System.Runtime");
        // ADR-0037 §4 budgets the API at 4,000 of the free tier's 10,000 (worst case); this pass reaches a fraction of the routes.
        Assert.True(series is > 0 and <= 4_000, $"{series} series: {string.Join(", ", byMeter)}");
    }

    private static int Series(MetricSnapshot metric) =>
        metric.MetricType == MetricType.Histogram ? metric.MetricPoints.Sum(HistogramSeries) : metric.MetricPoints.Count;

    /// <summary>One series per bucket (the +Inf one included), plus sum and count.</summary>
    private static int HistogramSeries(MetricPoint point)
    {
        var buckets = 0;
        foreach (var _ in point.GetHistogramBuckets()) buckets++;
        return buckets + 2;
    }

    internal static string? Template(LogRecord log) => Attribute(log, "{OriginalFormat}");

    internal static string? Attribute(LogRecord log, string key) =>
        log.Attributes?.FirstOrDefault(a => a.Key == key).Value?.ToString();
}

/// <summary>The parts of ADR-0037 that need no host: settings, the trace scope, redaction and the counters' labels.</summary>
public sealed class TelemetryUnitTests
{
    private static IConfiguration Config(params (string Key, string? Value)[] values) =>
        new ConfigurationBuilder().AddInMemoryCollection(values.Select(v => new KeyValuePair<string, string?>(v.Key, v.Value))).Build();

    private sealed class Env(string name) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = name;
        public string ApplicationName { get; set; } = "Desk.Api";
        public string ContentRootPath { get; set; } = "";
        public Microsoft.Extensions.FileProviders.IFileProvider ContentRootFileProvider { get; set; } = null!;
    }

    [Fact]
    public void Settings_are_off_without_an_endpoint_and_on_with_one()
    {
        Assert.False(TelemetrySettings.From(Config(), new Env("Production")).Enabled);
        Assert.False(TelemetrySettings.From(Config((TelemetrySetup.EndpointKey, "  ")), new Env("Production")).Enabled);
        Assert.True(TelemetrySettings.From(Config((TelemetrySetup.EndpointKey, "https://otlp.example.net/otlp")), new Env("Production")).Enabled);
    }

    [Theory]
    [InlineData(null, 1.0, false)]
    [InlineData("", 1.0, false)]
    [InlineData("0.25", 0.25, false)]
    [InlineData("0", 0.0, false)]
    [InlineData("1", 1.0, false)]
    [InlineData("1.5", 1.0, true)]
    [InlineData("-0.1", 1.0, true)]
    [InlineData("half", 1.0, true)]
    public void The_ratio_is_read_from_the_spec_variable(string? raw, double ratio, bool invalid)
    {
        var settings = TelemetrySettings.From(Config((TelemetrySetup.SampleRatioKey, raw)), new Env("Production"));
        Assert.Equal(ratio, settings.SampleRatio);
        Assert.Equal(invalid, settings.InvalidRatio);
    }

    [Fact]
    public void The_resource_names_the_service_its_version_and_environment()
    {
        var resource = TelemetrySettings.From(Config(("APP_VERSION", "abc123")), new Env("Production"))
            .ResourceAttributes().ToDictionary(a => a.Key, a => a.Value);

        Assert.Equal("levisoft.creditdesk.api", resource["service.name"]);
        Assert.Equal("levisoft", resource["service.namespace"]);
        Assert.Equal("abc123", resource["service.version"]);
        Assert.Equal("production", resource["deployment.environment"]);
        Assert.Equal("production", resource["deployment.environment.name"]);
        // Per build, not per start (A-705-6): a deploy's old and new instance differ, a cold start of one build doesn't.
        Assert.Equal("levisoft.creditdesk.api-abc123", resource["service.instance.id"]);
        Assert.Equal("dev", TelemetrySettings.From(Config(), new Env("Development")).Version); // /health's own fallback
    }

    [Theory]
    [InlineData("/api/me", true)]
    [InlineData("/api/positions/query", true)]
    [InlineData("/health", false)]
    [InlineData("/healthz", false)]
    [InlineData("/api/health", false)] // R705-1: unthrottled, like /health
    [InlineData("/api/health/db", false)]
    [InlineData("/API/Health", false)]
    [InlineData("/api/healthz", true)] // a different segment is an ordinary /api path
    [InlineData("/", false)]
    [InlineData("/positions", false)]
    [InlineData("/main.js", false)]
    [InlineData("/apidocs", false)]
    public void Only_api_paths_are_traced(string path, bool traced)
    {
        using var activity = new Activity("t").Start();
        Assert.Equal(traced, TraceScope.ShouldRecord(new PathString(path), activity));
    }

    [Fact]
    public void Health_db_keeps_about_one_trace_in_a_hundred_decided_by_trace_id()
    {
        var kept = 0;
        for (var i = 0; i < 20_000; i++)
            if (TraceScope.KeepHealthDb(ActivityTraceId.CreateRandom())) kept++;
        Assert.InRange(kept, 100, 320); // 1% of 20,000 is 200

        var id = ActivityTraceId.CreateRandom();
        Assert.Equal(TraceScope.KeepHealthDb(id), TraceScope.KeepHealthDb(id));
        Assert.False(TraceScope.ShouldRecord(new PathString("/health/db"), null));

        using var activity = new Activity("t").SetIdFormat(ActivityIdFormat.W3C).Start();
        Assert.Equal(TraceScope.KeepHealthDb(activity.TraceId), TraceScope.ShouldRecord(new PathString("/health/db"), activity));
    }

    [Fact]
    public void Redaction_replaces_personal_attributes_and_anything_shaped_like_an_email()
    {
        var exported = new List<LogRecord>();
        using (var factory = LoggerFactory.Create(b => b.AddOpenTelemetry(o =>
               {
                   o.IncludeFormattedMessage = false;
                   o.AddProcessor(new LogRedaction());
                   o.AddInMemoryExporter(exported);
               })))
        {
            var log = factory.CreateLogger("t");
            log.LogInformation("Caches cleared by {User}.", "admin@example.com");
            log.LogWarning("Demo account {Email} could not be created: {Errors}.", "demo@example.com", "DuplicateUserName");
            log.LogWarning("Refresh reused. UserId={UserId}", Guid.NewGuid());
            log.LogInformation("Note {Text} and {Count}", "mail me at someone@example.com", 3);
            log.LogInformation("Nothing personal: {Outcome}", "stored");
            log.LogInformation("No attributes at all");
            log.LogInformation("{Admin} approved {Login}", "admin@example.com", "visitor-login");
        }

        string? A(int i, string key) => TelemetryTests.Attribute(exported[i], key);
        Assert.Equal(LogRedaction.Redacted, A(0, "User"));
        Assert.Equal("Caches cleared by {User}.", A(0, "{OriginalFormat}"));
        Assert.Equal(LogRedaction.Redacted, A(1, "Email"));
        Assert.Equal("DuplicateUserName", A(1, "Errors"));
        Assert.Equal(LogRedaction.Redacted, A(2, "UserId"));
        Assert.Equal(LogRedaction.Redacted, A(3, "Text"));
        Assert.Equal("3", A(3, "Count"));
        Assert.Equal("stored", A(4, "Outcome"));
        Assert.Equal("No attributes at all", A(5, "{OriginalFormat}"));
        Assert.Equal(LogRedaction.Redacted, A(6, "Admin"));
        Assert.Equal(LogRedaction.Redacted, A(6, "Login"));
        Assert.All(exported, l => Assert.Null(l.FormattedMessage));
    }

    [Fact]
    public void The_scrubber_drops_only_what_is_there_and_keeps_clean_urls()
    {
        using var npgsql = new ActivitySource("Npgsql");
        using var other = new ActivitySource("Other");
        using var listener = new ActivityListener
        {
            ShouldListenTo = s => s == npgsql || s == other,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
        };
        ActivitySource.AddActivityListener(listener);
        var scrubber = new SpanScrubber();

        // A database span with a host but no port, and no URL at all.
        using (var db = npgsql.StartActivity("SELECT")!)
        {
            db.SetTag("server.address", "db.internal").SetTag("db.user", "desk").SetTag("db.query.text", "SELECT 1");
            scrubber.OnEnd(db);
            Assert.Null(db.GetTagItem("server.address"));
            Assert.Null(db.GetTagItem("db.user"));
            Assert.Null(db.GetTagItem("url.full"));
            Assert.Equal("SELECT 1", db.GetTagItem("db.query.text"));
        }

        // A client span outside Npgsql: its server host stays, and a URL with no query is left exactly as it was.
        using var client = other.StartActivity("GET")!;
        client.SetTag("server.address", "api.github.com").SetTag("url.full", "https://api.github.com/app");
        scrubber.OnEnd(client);
        Assert.Equal("api.github.com", client.GetTagItem("server.address"));
        Assert.Equal("https://api.github.com/app", client.GetTagItem("url.full"));

        // One with a query loses it.
        using var withQuery = other.StartActivity("GET")!;
        withQuery.SetTag("url.full", "https://api.github.com/search?q=login");
        scrubber.OnEnd(withQuery);
        Assert.Equal("https://api.github.com/search", withQuery.GetTagItem("url.full"));
    }

    [Theory]
    [InlineData("https://api.github.com/repos/me/intake/issues?creator=x&state=all", "https://api.github.com/repos/me/intake/issues")]
    [InlineData("https://example.net/a#frag", "https://example.net/a")]
    [InlineData("https://example.net/a", null)]
    public void Outbound_urls_lose_their_query_and_fragment(string url, string? expected) =>
        Assert.Equal(expected, SpanScrubber.WithoutQuery(url));

    [Fact]
    public void Redaction_scrubs_exception_text_including_inner_exceptions()
    {
        var exported = new List<LogRecord>();
        var already = new RedactedException(new InvalidOperationException("x"));
        using (var factory = LoggerFactory.Create(b => b.AddOpenTelemetry(o =>
               {
                   o.AddProcessor(new LogRedaction());
                   o.AddInMemoryExporter(exported);
               })))
        {
            Exception thrown;
            try
            {
                throw new InvalidOperationException("Duplicate key (lower(email))=(visitor@example.com) already exists.",
                    new ArgumentException("user 'other.person@example.org' is locked"));
            }
            catch (Exception e) { thrown = e; }
            factory.CreateLogger("t").LogError(thrown, "Write failed for {Outcome}", "refused");
            factory.CreateLogger("t").LogError(already, "Already scrubbed");
        }

        Assert.Equal(2, exported.Count);
        Assert.Same(already, exported[1].Exception); // not wrapped twice
        var exception = Assert.IsType<RedactedException>(exported[0].Exception);
        Assert.Equal("System.InvalidOperationException: Duplicate key (lower(email))=([redacted]) already exists.", exception.Message);
        Assert.DoesNotContain("@", exception.ToString());
        Assert.Contains("ArgumentException", exception.ToString()); // inner exceptions stay, scrubbed
        Assert.Contains(nameof(Redaction_scrubs_exception_text_including_inner_exceptions), exception.StackTrace); // the frames stay
        Assert.Equal("refused", TelemetryTests.Attribute(exported[0], "Outcome"));
    }

    [Theory]
    [InlineData("mail visitor@example.com now", "mail [redacted] now")]
    [InlineData("<a.b+c@d.example>; x@y", "<[redacted]>; [redacted]")]
    [InlineData("no address here", "no address here")]
    public void Scrub_replaces_email_shaped_tokens(string text, string expected) =>
        Assert.Equal(expected, LogRedaction.Scrub(text));

    [Fact]
    public void Redaction_leaves_a_record_without_attributes_alone()
    {
        var exported = new List<LogRecord>();
        using (var factory = LoggerFactory.Create(b => b.AddOpenTelemetry(o =>
               {
                   o.AddProcessor(new LogRedaction());
                   o.AddInMemoryExporter(exported);
               })))
            factory.CreateLogger("t").Log(LogLevel.Information, default, "plain", null, (s, _) => s);

        Assert.Null(Assert.Single(exported).Attributes);
    }

    [Fact]
    public void Counters_use_only_their_closed_label_values()
    {
        var points = new List<(string Name, Dictionary<string, string> Tags)>();
        using var services = new ServiceCollection().AddMetrics().BuildServiceProvider();
        var factory = services.GetRequiredService<IMeterFactory>();
        var metrics = new DeskMetrics(factory);
        using var listener = new MeterListener();
        // Only this test's meter: other hosts in the process have their own Levisoft.CreditDesk meters.
        listener.InstrumentPublished = (i, l) => { if (i.Meter.Scope == factory) l.EnableMeasurementEvents(i); };
        listener.SetMeasurementEventCallback<long>((i, _, tags, _) =>
        {
            var d = new Dictionary<string, string>();
            foreach (var tag in tags) d[tag.Key] = (string)tag.Value!;
            lock (points) points.Add((i.Name, d));
        });
        listener.Start();

        foreach (var outcome in Enum.GetValues<SignInOutcome>()) metrics.Login(outcome);
        foreach (var format in Enum.GetValues<PositionsEndpoints.Representation>())
        {
            metrics.GridQuery(format, cacheHit: true);
            metrics.GridQuery(format, cacheHit: false);
        }
        foreach (var outcome in Enum.GetValues<ExportOutcome>()) metrics.Export(outcome);
        metrics.AccessRequest(AccessRequestAction.Submit, "stored");
        metrics.AccessRequest(AccessRequestAction.Approve, "someone@example.com");
        metrics.AccessRequest(AccessRequestAction.Reject, "rejected");

        string[] Values(string name, string key) => [.. points.Where(p => p.Name == name).Select(p => p.Tags[key]).Distinct().Order()];
        Assert.Equal([.. Enum.GetValues<SignInOutcome>().Select(AccessMonitorEndpoints.OutcomeName).Order()], Values(DeskMetrics.LoginsName, "outcome"));
        Assert.Equal(["json", "msgpack", "rowjson"], Values(DeskMetrics.GridQueriesName, "format"));
        Assert.Equal(["hit", "miss"], Values(DeskMetrics.GridQueriesName, "cache"));
        Assert.Equal(["completed", "full", "timed_out", "user_busy"], Values(DeskMetrics.ExportsName, "outcome"));
        Assert.Equal(["other", "rejected", "stored"], Values(DeskMetrics.AccessRequestsName, "outcome"));
        Assert.Equal(["approve", "reject", "submit"], Values(DeskMetrics.AccessRequestsName, "action"));
    }

    [Fact]
    public void Every_access_request_outcome_in_the_handlers_is_in_the_allow_list()
    {
        // A new outcome literal must join DeskMetrics.AccessRequestOutcomes, or it is counted as "other".
        var dir = Path.Combine(EntitlementArchitectureTests.RepoRoot(), "src", "Desk.Api", "AccessRequests");
        var admin = File.ReadAllText(Path.Combine(dir, "AccessRequestAdminEndpoints.cs"));
        var submit = File.ReadAllText(Path.Combine(dir, "AccessRequestEndpoints.cs"));
        var split = admin.IndexOf("RejectAsync(", StringComparison.Ordinal);
        var end = admin.IndexOf("DeleteAsync(", split, StringComparison.Ordinal); // delete is not counted

        static HashSet<string> Outcomes(string source) =>
        [
            .. Regex.Matches(source, @"(?:StatusCodes\.Status\d+\w*,\s*|outcome = |Accepted\(log, metrics, |AccessRequestAction\.\w+, |\{Outcome\}"", | \? | : )""([a-z_]+)""")
                .Select(m => m.Groups[1].Value),
        ];

        var found = Outcomes(submit);
        Assert.Superset(new HashSet<string> { "honeypot", "too_fast", "invalid", "stored", "duplicate", "pending_cap", "existing_account" }, found);
        Assert.Subset(DeskMetrics.AccessRequestOutcomes[AccessRequestAction.Submit], found);
        Assert.Subset(DeskMetrics.AccessRequestOutcomes[AccessRequestAction.Approve], Outcomes(admin[..split]));
        Assert.Subset(DeskMetrics.AccessRequestOutcomes[AccessRequestAction.Reject], Outcomes(admin[split..end]));
        Assert.Contains("email_taken", Outcomes(admin[..split]));
        Assert.Contains("already_rejected", Outcomes(admin[split..end]));
    }
}

/// <summary>A one-request HTTP/1.1 server on a loopback socket that returns the raw request head it received.</summary>
internal static class HeaderCapture
{
    public static async Task<string> SendAsync(HttpClient client, CancellationToken ct)
    {
        var listener = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            var serve = ServeAsync(listener, ct);
            using var response = await client.GetAsync($"http://127.0.0.1:{port}/capture?q=1", ct);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            return await serve;
        }
        finally
        {
            listener.Stop();
        }
    }

    private static async Task<string> ServeAsync(System.Net.Sockets.TcpListener listener, CancellationToken ct)
    {
        using var socket = await listener.AcceptTcpClientAsync(ct);
        var stream = socket.GetStream();
        var head = new System.Text.StringBuilder();
        var buffer = new byte[4096];
        while (!head.ToString().Contains("\r\n\r\n", StringComparison.Ordinal))
        {
            var read = await stream.ReadAsync(buffer, ct);
            if (read == 0) break;
            head.Append(System.Text.Encoding.ASCII.GetString(buffer, 0, read));
        }
        await stream.WriteAsync("HTTP/1.1 200 OK\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"u8.ToArray(), ct);
        return head.ToString();
    }
}

/// <summary>A collection the exporters can add to while a test reads a snapshot.</summary>
internal sealed class SyncList<T> : Collection<T>
{
    private readonly Lock _gate = new();

    protected override void InsertItem(int index, T item)
    {
        lock (_gate) base.InsertItem(index, item);
    }

    public T[] Snapshot()
    {
        lock (_gate) return [.. Items];
    }
}
