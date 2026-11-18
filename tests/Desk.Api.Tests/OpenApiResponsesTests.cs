using Microsoft.AspNetCore.Mvc.Testing;
using System.Text.Json;
using Desk.Data.Auth;

namespace Desk.Api.Tests;

/// <summary>
/// ADR-0019 (#254, #307): every operation's response set is pinned exactly. An endpoint declares what its handler
/// returns; <c>PipelineResponses</c> adds the shared pipeline's statuses (binding 400, 401, 403, 415,
/// 429, maintenance 503) from the endpoint's metadata. A new or changed operation fails here until it's pinned.
/// </summary>
[Collection(ApiCollection.Name)]
public sealed class OpenApiResponsesTests(PostgresApiFactory api)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>"METHOD path" → the exact status set the document declares.</summary>
    private static readonly Dictionary<string, string> Pinned = new()
    {
        ["GET /health"] = "200",
        ["GET /health/db"] = "200,503",
        ["GET /api/health"] = "200",
        ["POST /api/auth/login"] = "200,400,401,415,429,503",
        ["POST /api/auth/refresh"] = "200,400,401,415,429,503",
        ["POST /api/auth/logout"] = "204,401,429,503",
        ["GET /api/me"] = "200,401,429,503",
        ["POST /api/analytics/ga"] = "204,400,401,415,429,503",
        ["GET /api/meta/as-of"] = "200,401,429,503",
        ["GET /api/meta/columns"] = "200,401,429,503",
        ["GET /api/meta/portfolios"] = "200,401,429,503",
        ["GET /api/presets/{page}"] = "200,401,404,429,503",
        ["PUT /api/presets/{page}"] = "204,400,401,404,409,415,429,503",
        ["DELETE /api/presets/{page}"] = "204,401,404,429,503",
        ["POST /api/positions/query"] = "200,304,400,401,415,429,503",
        ["POST /api/positions/export"] = "200,400,401,415,429,503",
        ["GET /api/funds/{fundId}/performance"] = "200,304,400,401,404,429,503",
        ["GET /api/insights/{source}"] = "200,304,400,401,404,429,503",
        ["GET /api/deals"] = "200,304,400,401,429,503",
        ["GET /api/deals/{dealId}"] = "200,304,400,401,404,429,503",
        ["GET /api/positions/{positionId}/history"] = "200,304,400,401,404,429,503",
        ["GET /api/marks/stream"] = "200,400,401,429,503",
        ["POST /api/marks/totals"] = "200,400,401,415,429,503",
        ["POST /api/admin/cache/clear"] = "204,401,403,429,503",
        ["GET /api/admin/usage"] = "200,400,401,403,429,503",
        ["POST /api/access-requests"] = "202,400,415,429,503",
        ["GET /api/access-requests"] = "204,429,503",
        ["GET /api/admin/access-requests"] = "200,400,401,403,429,503",
        ["GET /api/admin/access-requests/summary"] = "200,401,403,429,503",
        ["POST /api/admin/access-requests/{id}/approve"] = "200,401,403,404,409,429,503",
        ["POST /api/admin/access-requests/{id}/reject"] = "200,401,403,404,409,429,503",
        ["DELETE /api/admin/access-requests/{id}"] = "204,401,403,404,429,503",
        ["GET /api/admin/access-monitor"] = "200,400,401,403,429,503",
        ["GET /api/admin/access-monitor/summary"] = "200,401,403,429,503",
        ["POST /api/admin/access-monitor/alerts/{id}/acknowledge"] = "204,401,403,404,429,503",
        ["GET /api/admin/access-monitor/accounts"] = "200,401,403,409,429,503",
        ["POST /api/admin/access-monitor/lookup"] = "200,400,401,403,409,415,429,503",
    };

    /// <summary>
    /// Opt-in operations, mapped only when their feature flag is on (off in the shared fixture), so they are pinned
    /// against a host with the flag set: <c>GitHubAccess:Enabled</c> (ADR-0035).
    /// </summary>
    private static readonly Dictionary<string, string> PinnedWhenGitHubAccessEnabled = new()
    {
        ["GET /api/repo-access/github/start"] = "302,429,503",
        ["GET /api/repo-access/github/callback"] = "302,429,503",
    };

    public static TheoryData<string> PinnedOperations => [.. Pinned.Keys];

    private async Task<Dictionary<string, JsonElement>> OperationsAsync(WebApplicationFactory<Program>? host = null)
    {
        using var admin = PostgresApiFactory.NewClient(host ?? api);
        await PostgresApiFactory.LoginAsync(admin, (await api.CreateUserAsync(Roles.Admin)).Email!);
        using var doc = JsonDocument.Parse(await admin.GetStringAsync("/openapi/v1.json", Ct));
        return doc.RootElement.GetProperty("paths").EnumerateObject()
            .SelectMany(path => path.Value.EnumerateObject().Select(op => ($"{op.Name.ToUpperInvariant()} {path.Name}", op.Value.Clone())))
            .ToDictionary(op => op.Item1, op => op.Item2);
    }

    [Fact]
    public async Task Every_operation_in_the_document_is_pinned_and_every_pin_exists()
    {
        var operations = await OperationsAsync();
        Assert.Equal(Pinned.Keys.Order(), operations.Keys.Order());
    }

    [Theory]
    [MemberData(nameof(PinnedOperations))]
    public async Task Each_operation_declares_exactly_its_pinned_statuses(string operation)
    {
        var responses = (await OperationsAsync())[operation].GetProperty("responses");
        Assert.Equal(Pinned[operation].Split(',').Order(), responses.EnumerateObject().Select(r => r.Name).Order());
    }

    [Fact]
    public async Task GitHub_access_operations_appear_only_when_enabled_and_declare_exactly_their_pinned_statuses()
    {
        await using var enabled = api.WithSettings(
            ("GitHubAccess:Enabled", "true"),
            ("GitHubAccess:ClientId", "Iv1.test"),
            ("GitHubAccess:ClientSecret", "not-a-real-secret"),
            ("GitHubAccess:CallbackUrl", "https://api.example/api/repo-access/github/callback"),
            ("GitHubAccess:Repository", "labs/private-repo"),
            ("GitHubAccess:IntakeRepository", "me/intake"),
            ("GitHubAccess:ReturnUrls:0", "https://web.example/app/"));

        var operations = await OperationsAsync(enabled);

        Assert.Equal(
            Pinned.Keys.Concat(PinnedWhenGitHubAccessEnabled.Keys).Order(),
            operations.Keys.Order());
        foreach (var (operation, statuses) in PinnedWhenGitHubAccessEnabled)
        {
            var responses = operations[operation].GetProperty("responses");
            Assert.Equal(statuses.Split(',').Order(), responses.EnumerateObject().Select(r => r.Name).Order());
        }
    }

    [Fact]
    public async Task Every_error_response_is_problem_json_with_the_problem_details_schema()
    {
        var errors = (await OperationsAsync())
            .SelectMany(op => op.Value.GetProperty("responses").EnumerateObject().Select(r => (Op: op.Key, Status: r.Name, Response: r.Value)))
            .Where(r => r.Status[0] is '4' or '5')
            .ToList();

        Assert.NotEmpty(errors);
        Assert.All(errors, r =>
        {
            var content = r.Response.GetProperty("content").EnumerateObject().ToList();
            var media = Assert.Single(content);
            Assert.Equal("application/problem+json", media.Name);
            Assert.Equal("#/components/schemas/ProblemDetails", media.Value.GetProperty("schema").GetProperty("$ref").GetString());
        });
    }
}
