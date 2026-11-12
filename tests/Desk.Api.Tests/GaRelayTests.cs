using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Desk.Api.Analytics;
using Desk.Api.Limits;
using Desk.Data.Auth;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Http;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

namespace Desk.Api.Tests;

/// <summary>
/// ADR-0034 §2 (A2), #648: <c>POST /api/analytics/ga</c> forwards a consented batch to the Measurement Protocol with the
/// key, the country and the device family; signed-in only; one bucket token per call before forwarding; best effort.
/// Google is never called: the relay's HTTP client goes to <see cref="FakeGoogle"/>.
/// </summary>
[Collection(ApiCollection.Name)]
public sealed class GaRelayTests(PostgresApiFactory api)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private const string Secret = "relay-api-secret-value";
    private const string Batch = """{"client_id":"1731400000.42","events":[{"name":"page_view","params":{"page_location":"/deals/:id","page_title":"Deals","session_id":1731400000,"engagement_time_msec":120}},{"name":"export_csv","params":{"session_id":1731400000,"engagement_time_msec":5}}]}""";

    /// <summary>Records each outbound request; answers <paramref name="status"/>, or throws.</summary>
    internal sealed class FakeGoogle(HttpStatusCode status = HttpStatusCode.NoContent, bool fail = false) : HttpMessageHandler
    {
        public List<(Uri Uri, string Body)> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var body = await request.Content!.ReadAsStringAsync(ct);
            lock (Requests) Requests.Add((request.RequestUri!, body));
            if (fail) throw new HttpRequestException("connection refused for " + request.RequestUri);
            return new HttpResponseMessage(status);
        }
    }

    private WebApplicationFactory<Program> Host(FakeGoogle google, bool ga = true, params (string Key, string Value)[] settings) =>
        api.WithWebHostBuilder(b =>
        {
            if (ga)
            {
                b.UseSetting(AnalyticsOptions.GaMeasurementIdKey, "G-TEST12345");
                b.UseSetting(AnalyticsOptions.GaApiSecretKey, Secret);
            }
            foreach (var (k, v) in settings) b.UseSetting(k, v);
            b.ConfigureTestServices(s => s.AddHttpClient(GaRelay.HttpClientName).ConfigurePrimaryHttpMessageHandler(() => google));
        });

    private async Task<(HttpClient Client, DeskUser User)> SignedInAsync(WebApplicationFactory<Program> host)
    {
        var user = await api.CreateUserAsync();
        var client = PostgresApiFactory.NewClient(host);
        client.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (X11; Linux x86_64; rv:133.0) Gecko/20100101 Firefox/133.0");
        await PostgresApiFactory.LoginAsync(client, user.Email!);
        return (client, user);
    }

    private static Task<HttpResponseMessage> PostAsync(HttpClient client, string json = Batch) =>
        client.PostAsync("/api/analytics/ga", new StringContent(json, Encoding.UTF8, "application/json"), Ct);

    [Fact]
    public async Task A_batch_is_forwarded_once_with_the_key_and_device_and_never_an_ip()
    {
        var google = new FakeGoogle();
        await using var host = Host(google);
        var (client, user) = await SignedInAsync(host);

        var res = await PostAsync(client);
        Assert.Equal(HttpStatusCode.NoContent, res.StatusCode);

        var (uri, body) = Assert.Single(google.Requests);
        Assert.Equal("https://www.google-analytics.com/mp/collect", uri.GetLeftPart(UriPartial.Path));
        Assert.Contains("measurement_id=G-TEST12345", uri.Query, StringComparison.Ordinal);
        Assert.Contains("api_secret=" + Secret, uri.Query, StringComparison.Ordinal);

        using var doc = JsonDocument.Parse(body);
        var root = doc.RootElement;
        Assert.Equal("1731400000.42", root.GetProperty("client_id").GetString());
        var keys = api.Services.GetRequiredService<AnalyticsKeys>();
        Assert.Equal(AnalyticsKeys.Hex(keys.User(user.Id)!.Value), root.GetProperty("user_id").GetString());
        Assert.Equal("Firefox", root.GetProperty("device").GetProperty("browser").GetString());
        Assert.Equal("Linux", root.GetProperty("device").GetProperty("operating_system").GetString());
        Assert.False(root.TryGetProperty("ip_override", out _));
        Assert.False(root.TryGetProperty("user_location", out _)); // no GeoIP file in tests
        var events = root.GetProperty("events");
        Assert.Equal(2, events.GetArrayLength());
        Assert.Equal("page_view", events[0].GetProperty("name").GetString());
        Assert.Equal("/deals/:id", events[0].GetProperty("params").GetProperty("page_location").GetString());
        Assert.Equal(120, events[0].GetProperty("params").GetProperty("engagement_time_msec").GetInt32());
        Assert.DoesNotContain(user.Email!, body, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Signed_out_callers_get_401_and_nothing_is_forwarded()
    {
        var google = new FakeGoogle();
        await using var host = Host(google);
        var res = await PostAsync(PostgresApiFactory.NewClient(host));
        Assert.Equal(HttpStatusCode.Unauthorized, res.StatusCode);
        Assert.Empty(google.Requests);
    }

    [Fact]
    public async Task An_invalid_batch_is_400_and_nothing_is_forwarded()
    {
        var google = new FakeGoogle();
        await using var host = Host(google);
        var (client, _) = await SignedInAsync(host);
        var res = await PostAsync(client, """{"client_id":"1","events":[{"name":"x","params":{"email":{"nested":"someone@example.com"}}}]}""");
        Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
        Assert.Equal("application/problem+json", res.Content.Headers.ContentType?.MediaType);
        Assert.Empty(google.Requests);
    }

    [Fact]
    public async Task With_ga_off_a_valid_batch_is_a_quiet_204()
    {
        var google = new FakeGoogle();
        await using var host = Host(google, ga: false);
        var (client, _) = await SignedInAsync(host);
        Assert.Equal(HttpStatusCode.NoContent, (await PostAsync(client)).StatusCode);
        Assert.Empty(google.Requests);
    }

    [Theory]
    [InlineData(HttpStatusCode.BadRequest, false)]
    [InlineData(HttpStatusCode.OK, true)]
    public async Task A_failing_google_is_still_204_for_the_caller(HttpStatusCode status, bool fail)
    {
        var google = new FakeGoogle(status, fail);
        await using var host = Host(google);
        var (client, _) = await SignedInAsync(host);
        Assert.Equal(HttpStatusCode.NoContent, (await PostAsync(client)).StatusCode);
        Assert.Single(google.Requests); // never retried
    }

    [Fact]
    public async Task Each_call_costs_a_bucket_token_before_anything_is_forwarded()
    {
        // ADR-0034 §2: one inbound call is at most one outbound call. With a burst of 2, the third call is refused by the
        // /api limiter before the handler, so Google sees two batches.
        var google = new FakeGoogle();
        await using var host = Host(google, settings: [("RATE_LIMIT_PER_USER_BURST", "3"), ("RATE_LIMIT_PER_USER_PER_MIN", "1")]);
        var (client, _) = await SignedInAsync(host); // /api/auth/login is anonymous: the address's bucket, not the user's
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/me", Ct)).StatusCode); // token 1
        Assert.Equal(HttpStatusCode.NoContent, (await PostAsync(client)).StatusCode); // token 2
        Assert.Equal(HttpStatusCode.NoContent, (await PostAsync(client)).StatusCode); // token 3
        Assert.Equal(HttpStatusCode.TooManyRequests, (await PostAsync(client)).StatusCode);
        Assert.Equal(2, google.Requests.Count);
    }

    [Fact]
    public void Only_the_routed_relay_and_login_carry_their_limiter_markers()
    {
        var unrouted = new DefaultHttpContext();
        unrouted.Request.Path = "/api/analytics/ga";
        Assert.False(RateLimiting.IsGaRelay(unrouted)); // no endpoint matched: the path alone exempts nothing
        Assert.False(RateLimiting.IsSignIn(unrouted));

        var endpoints = api.Services.GetRequiredService<Microsoft.AspNetCore.Routing.EndpointDataSource>().Endpoints
            .OfType<Microsoft.AspNetCore.Routing.RouteEndpoint>().ToList();
        string Marked<T>() where T : class =>
            Assert.Single(endpoints, e => e.Metadata.GetMetadata<T>() is not null).RoutePattern.RawText!;
        Assert.Equal("/api/analytics/ga", Marked<GaRelayEndpoint>());
        Assert.Equal("/api/auth/login", Marked<Desk.Api.Auth.SignInEndpoint>());

        var relay = new DefaultHttpContext();
        relay.SetEndpoint(new Endpoint(null, new EndpointMetadataCollection(GaRelayEndpoint.Instance), "ga"));
        Assert.True(RateLimiting.IsGaRelay(relay));
        Assert.False(RateLimiting.IsSignIn(relay));
    }

    // ---- GaForwarder on its own: the timeout and the logs ----

    private sealed class Clients(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    /// <summary>Waits for the request's token; the 2 s timeout ends it.</summary>
    private sealed class Hanging : HttpMessageHandler
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Started.TrySetResult();
            await Task.Delay(Timeout.Infinite, ct);
            return new HttpResponseMessage(HttpStatusCode.NoContent);
        }
    }

    private static (GaForwarder Forwarder, ListLogger<GaForwarder> Logs) Forwarder(HttpMessageHandler handler, TimeProvider time)
    {
        var config = AnalyticsUnitTests.Config((AnalyticsOptions.GaMeasurementIdKey, "G-TEST12345"), (AnalyticsOptions.GaApiSecretKey, Secret));
        var logs = new ListLogger<GaForwarder>();
        var forwarder = new GaForwarder(new Clients(handler), new AnalyticsOptions(config, NullLogger<AnalyticsOptions>.Instance),
            AnalyticsUnitTests.Keys(), new CountryLookup(config, NullLogger<CountryLookup>.Instance), new ClientAddress(false), time, logs);
        return (forwarder, logs);
    }

    private static GaBatchRequest Parsed => JsonSerializer.Deserialize<GaBatchRequest>(Batch)!;

    [Fact]
    public async Task The_forward_gives_up_after_two_seconds_and_logs_no_secret()
    {
        var time = new FakeTimeProvider(PostgresApiFactory.Start);
        var hanging = new Hanging();
        var (forwarder, logs) = Forwarder(hanging, time);
        var forward = forwarder.ForwardAsync(new DefaultHttpContext(), Parsed, Ct);
        await hanging.Started.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        time.Advance(GaRelay.Timeout);
        await forward.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        var line = Assert.Single(logs.Lines);
        Assert.Contains("timeout", line.Text, StringComparison.Ordinal);
        Assert.DoesNotContain(Secret, line.Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_failed_forward_logs_its_kind_only_never_the_uri()
    {
        var (forwarder, logs) = Forwarder(new FakeGoogle(fail: true), TimeProvider.System);
        await forwarder.ForwardAsync(new DefaultHttpContext(), Parsed, Ct);
        var line = Assert.Single(logs.Lines);
        Assert.Contains(nameof(HttpRequestException), line.Text, StringComparison.Ordinal);
        Assert.DoesNotContain(Secret, line.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("google", line.Text, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task A_caller_that_goes_away_ends_the_forward_quietly()
    {
        var hanging = new Hanging();
        var (forwarder, logs) = Forwarder(hanging, TimeProvider.System);
        using var gone = new CancellationTokenSource();
        var forward = forwarder.ForwardAsync(new DefaultHttpContext(), Parsed, gone.Token);
        await hanging.Started.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        await gone.CancelAsync();
        await forward.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        Assert.Empty(logs.Lines);
    }

    [Fact]
    public void The_body_adds_the_country_and_omits_user_id_and_params_it_does_not_have()
    {
        var dir = Directory.CreateTempSubdirectory("geoip-");
        try
        {
            var path = Path.Combine(dir.FullName, "country.mmdb");
            File.WriteAllBytes(path, TinyMmdb.Country([198, 51, 100, 0], 24, "de"));
            var config = AnalyticsUnitTests.Config((CountryLookup.PathKey, path));
            var forwarder = new GaForwarder(new Clients(new FakeGoogle()), new AnalyticsOptions(config, NullLogger<AnalyticsOptions>.Instance),
                AnalyticsUnitTests.Keys(), new CountryLookup(config, NullLogger<CountryLookup>.Instance), new ClientAddress(false),
                TimeProvider.System, new ListLogger<GaForwarder>());
            var http = new DefaultHttpContext(); // not signed in: no user_id (the endpoint itself never lets this through)
            http.Connection.RemoteIpAddress = IPAddress.Parse("198.51.100.7");
            var batch = JsonSerializer.Deserialize<GaBatchRequest>("""{"client_id":"1","events":[{"name":"login"}]}""")!;

            using var doc = JsonDocument.Parse(forwarder.Body(http, batch));
            var root = doc.RootElement;
            Assert.False(root.TryGetProperty("user_id", out _));
            Assert.Equal("DE", root.GetProperty("user_location").GetProperty("country_id").GetString());
            Assert.Equal("Other", root.GetProperty("device").GetProperty("browser").GetString());
            Assert.Empty(root.GetProperty("events")[0].GetProperty("params").EnumerateObject());
        }
        finally
        {
            dir.Delete(recursive: true);
        }
    }

    private static GaForwarder Forwarder()
    {
        var config = AnalyticsUnitTests.Config();
        return new GaForwarder(new Clients(new FakeGoogle()), new AnalyticsOptions(config, NullLogger<AnalyticsOptions>.Instance),
            AnalyticsUnitTests.Keys(), new CountryLookup(config, NullLogger<CountryLookup>.Instance), new ClientAddress(false),
            TimeProvider.System, new ListLogger<GaForwarder>());
    }

    [Fact]
    public void The_spa_param_set_is_forwarded_unchanged()
    {
        // R668-2 (#669): every name #647 sends passes, with its value as sent.
        const string json = """
            {"client_id":"1","events":[{"name":"page_view","params":{
              "page_location":"https://desk.example/deals/:id","page_title":"Deals","page_referrer":"https://news.example",
              "utm_source":"newsletter","utm_medium":"email","utm_campaign":"launch",
              "session_id":1731400000,"engagement_time_msec":120}}]}
            """;
        var batch = JsonSerializer.Deserialize<GaBatchRequest>(json)!;
        Assert.Null(GaRelay.Validate(batch));
        using var sent = JsonDocument.Parse(json);
        using var doc = JsonDocument.Parse(Forwarder().Body(new DefaultHttpContext(), batch));

        var expected = sent.RootElement.GetProperty("events")[0].GetProperty("params").EnumerateObject().Select(p => (p.Name, p.Value.GetRawText()));
        var actual = doc.RootElement.GetProperty("events")[0].GetProperty("params").EnumerateObject().Select(p => (p.Name, p.Value.GetRawText()));
        Assert.Equal(expected, actual);
        Assert.Equal(GaRelay.AllowedParams.Order(StringComparer.Ordinal), actual.Select(p => p.Name).Order(StringComparer.Ordinal));
    }

    [Theory]
    [InlineData("search_term", "\"deal 42\"")] // not a name the SPA sends
    [InlineData("user_email", "\"someone@example.com\"")]
    [InlineData("page_title", "\"someone@example.com\"")] // an allowed name with an email-like value
    [InlineData("page_location", "\"https://desk.example/deals?id=42\"")] // a URL with a query
    [InlineData("page_referrer", "\"/deals?owner=someone\"")]
    public void An_unknown_param_or_an_email_or_query_like_value_is_dropped_never_forwarded(string name, string value)
    {
        var batch = JsonSerializer.Deserialize<GaBatchRequest>(
            $$$"""{"client_id":"1","events":[{"name":"page_view","params":{"{{{name}}}":{{{value}}},"session_id":7}}]}""")!;
        Assert.Null(GaRelay.Validate(batch)); // well formed: dropped quietly, not a 400
        var body = Encoding.UTF8.GetString(Forwarder().Body(new DefaultHttpContext(), batch));

        using var doc = JsonDocument.Parse(body);
        var forwarded = doc.RootElement.GetProperty("events")[0].GetProperty("params");
        Assert.Equal(["session_id"], forwarded.EnumerateObject().Select(p => p.Name));
        Assert.DoesNotContain(name, body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_relay_drops_unknown_params_end_to_end_and_still_answers_204()
    {
        var google = new FakeGoogle();
        await using var host = Host(google);
        var (client, user) = await SignedInAsync(host);
        var res = await PostAsync(client,
            $$$"""{"client_id":"1","events":[{"name":"page_view","params":{"page_title":"Deals","note":"free text","contact":"{{{user.Email}}}","session_id":7}}]}""");
        Assert.Equal(HttpStatusCode.NoContent, res.StatusCode);

        var (_, body) = Assert.Single(google.Requests);
        using var doc = JsonDocument.Parse(body);
        var forwarded = doc.RootElement.GetProperty("events")[0].GetProperty("params");
        Assert.Equal(["page_title", "session_id"], forwarded.EnumerateObject().Select(p => p.Name));
        Assert.DoesNotContain("free text", body, StringComparison.Ordinal);
        Assert.DoesNotContain(user.Email!, body, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task The_relay_client_writes_no_log_line_that_could_carry_the_secret()
    {
        // IHttpClientFactory's default logging writes the request URI; the relay's client has it removed.
        var google = new FakeGoogle();
        var sink = new SinkProvider();
        await using var host = api.WithWebHostBuilder(b =>
        {
            b.UseSetting(AnalyticsOptions.GaMeasurementIdKey, "G-TEST12345");
            b.UseSetting(AnalyticsOptions.GaApiSecretKey, Secret);
            b.UseSetting("Logging:LogLevel:Default", "Trace");
            b.UseSetting("Logging:LogLevel:Microsoft", "Trace");
            b.UseSetting("Logging:LogLevel:Microsoft.AspNetCore", "Trace");
            b.UseSetting("Logging:LogLevel:System.Net.Http.HttpClient", "Trace");
            b.ConfigureTestServices(s =>
            {
                s.AddSingleton<Microsoft.Extensions.Logging.ILoggerProvider>(sink);
                s.AddHttpClient(GaRelay.HttpClientName).ConfigurePrimaryHttpMessageHandler(() => google);
            });
        });
        var (client, _) = await SignedInAsync(host);
        Assert.Equal(HttpStatusCode.NoContent, (await PostAsync(client)).StatusCode);
        Assert.Single(google.Requests);
        // The sink sees the host's request logging at this level, so a client logger would have shown up too.
        await host.DisposeAsync(); // stop the host: every line it will ever write, shutdown included, is in the sink
        var lines = sink.Lines;
        Assert.Contains(lines, l => l.Contains("/api/analytics/ga", StringComparison.Ordinal));
        Assert.DoesNotContain(lines, l => l.Contains(Secret, StringComparison.Ordinal));
        Assert.DoesNotContain(lines, l => l.Contains("mp/collect", StringComparison.Ordinal));
    }

    /// <summary>
    /// Collects every log line. The host keeps logging from other threads after the response (request-completion lines),
    /// so writes and reads share one lock and <see cref="Lines"/> is a snapshot, never the live list (#680).
    /// </summary>
    private sealed class SinkProvider : Microsoft.Extensions.Logging.ILoggerProvider
    {
        private readonly Lock _gate = new();
        private readonly List<string> _lines = [];

        public IReadOnlyList<string> Lines
        {
            get { lock (_gate) return [.. _lines]; }
        }

        private void Add(string line)
        {
            lock (_gate) _lines.Add(line);
        }

        public Microsoft.Extensions.Logging.ILogger CreateLogger(string categoryName) => new Sink(this, categoryName);
        public void Dispose() { }

        private sealed class Sink(SinkProvider owner, string category) : Microsoft.Extensions.Logging.ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;
            public void Log<TState>(Microsoft.Extensions.Logging.LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            {
                owner.Add($"{category}: {formatter(state, exception)} {exception}");
            }
        }
    }
}
