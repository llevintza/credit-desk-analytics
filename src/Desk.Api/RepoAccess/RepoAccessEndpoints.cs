using System.Security.Cryptography;
using System.Text;
using Desk.Api.Audit;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Net.Http.Headers;

namespace Desk.Api.RepoAccess;

/// <summary>
/// The GitHub sign-in round trip behind the repo badge (ADR-0035). Both routes are reached by top-level navigation
/// from the front end, never by fetch, so they need no CORS. Mapped only when <c>GitHubAccess:Enabled=true</c>,
/// outside the auth-required <c>/api</c> group so visitors without an app account can use the login-page badge.
/// </summary>
public static class RepoAccessEndpoints
{
    public const string BasePath = "/api/repo-access/github";
    public const string StateCookie = "desk_gh_state";
    public static readonly TimeSpan StateLifetime = TimeSpan.FromMinutes(10);

