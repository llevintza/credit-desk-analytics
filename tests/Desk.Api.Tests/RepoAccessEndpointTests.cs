using System.Net;
using System.Text.Json;
using Desk.Api.RepoAccess;
using Desk.Data.Auth;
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

