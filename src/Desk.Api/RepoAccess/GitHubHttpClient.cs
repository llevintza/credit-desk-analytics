using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Desk.Api.RepoAccess;

/// <summary>
/// <see cref="IGitHubClient"/> over GitHub's REST API (ADR-0035). Absolute URLs, because the code exchange lives on
/// github.com and the REST API on api.github.com.
/// </summary>
public sealed class GitHubHttpClient(HttpClient http, GitHubClientOptions options) : IGitHubClient
{
    public const string UserAgent = "credit-desk-analytics";
    public const string ApiVersion = "2022-11-28";

