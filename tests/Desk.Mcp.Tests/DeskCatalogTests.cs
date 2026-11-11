using System.Net;
using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol;

namespace Desk.Mcp.Tests;

/// <summary><see cref="DeskCatalog"/> against a fake API: read once, the preset lookup, and the unknown-name error.</summary>
public sealed class DeskCatalogTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private const string Tokens = """{"tokenType":"Bearer","accessToken":"access-1","expiresIn":300,"refreshToken":"refresh-2"}""";

    private readonly ConfigHome _home = new();

    public void Dispose() => _home.Dispose();

    /// <summary>Answers by path and counts the requests to each.</summary>
    private sealed class FakeApi(string columns, string presets) : HttpMessageHandler
    {
        public Dictionary<string, int> Seen { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            Seen[path] = Seen.GetValueOrDefault(path) + 1;
            await Task.Yield();
            var body = path switch
            {
                "/api/auth/refresh" => Tokens,
                "/api/meta/columns" => columns,
                "/api/presets/positions" => presets,
                _ => throw new InvalidOperationException($"unexpected request {path}"),
            };
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        }
    }

    private DeskCatalog Catalog(FakeApi api)
    {
        var store = _home.Store();
        store.Write("refresh-1");
        var http = new HttpClient(api) { BaseAddress = new Uri(McpSession.Origin) };
        return new DeskCatalog(new DeskApiClient(http, store, new RequestGate(TimeProvider.System), TimeProvider.System, NullLogger<DeskApiClient>.Instance));
    }

    private const string Columns = """[{"name":"market_value","group":"Holding","kind":"Money","aggregation":"Sum"},{"name":"odd","kind":7}]""";

    [Fact]
    public async Task Concurrent_first_calls_share_one_read_and_missing_fields_read_as_empty()
    {
        var api = new FakeApi(Columns, "[]");
        var catalog = Catalog(api);
        var all = await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => catalog.ColumnsAsync(Ct)));
        Assert.All(all, c => Assert.Same(all[0], c));
        Assert.Equal(1, api.Seen["/api/meta/columns"]);
        Assert.Equal(new CatalogColumn("odd", "", "", ""), all[0]["odd"]);
        Assert.Equal("Sum", all[0]["market_value"].Aggregation);
    }

    [Fact]
    public async Task Only_built_in_presets_are_found_and_a_missing_one_is_a_tool_error()
    {
        const string presets = """
            [{"name":"Risk","builtIn":true,"state":{"columns":["market_value"]}},
             {"name":"Mine","builtIn":false,"state":{"columns":["odd"]}},
             {"name":"Old","state":{"columns":["odd"]}}]
            """;
        var api = new FakeApi(Columns, presets);
        var catalog = Catalog(api);
        Assert.Equal(["market_value"], await catalog.PresetAsync("Risk", Ct));
        var error = await Assert.ThrowsAsync<McpException>(() => catalog.PresetAsync("Mine", Ct));
        Assert.Contains("no built-in preset Mine", error.Message);
        await Assert.ThrowsAsync<McpException>(() => catalog.PresetAsync("Old", Ct));
        Assert.Equal(1, api.Seen["/api/presets/positions"]);
    }

    [Fact]
    public async Task Unknown_names_are_quoted_cut_at_64_characters_and_scrubbed()
    {
        var catalog = Catalog(new FakeApi(Columns, "[]"));
        await catalog.RequireKnownAsync(["market_value", "market_value"], "column", Ct);
        var longName = string.Concat(Enumerable.Repeat("ab ", 30)); // 90 characters; spaces keep it clear of the token scrubber
        var error = await Assert.ThrowsAsync<McpException>(() => catalog.RequireKnownAsync([longName, "x@example.com"], "column", Ct));
        Assert.Contains($"\"{longName[..64]}…\"", error.Message.Replace("\\u2026", "…"));
        Assert.DoesNotContain(longName[..65], error.Message);
        Assert.DoesNotContain("example.com", error.Message);
        Assert.StartsWith("Unknown columns:", error.Message);
    }
}
