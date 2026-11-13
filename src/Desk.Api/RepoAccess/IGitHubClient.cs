namespace Desk.Api.RepoAccess;

/// <summary>
/// The few GitHub calls the access check makes with the visitor's GitHub App user token (ADR-0035).
/// Every call throws <see cref="GitHubException"/> for an unexpected answer.
/// </summary>
public interface IGitHubClient
{
    /// <summary>Exchanges the OAuth code for a user token; null when GitHub refuses the code.</summary>
    Task<string?> ExchangeCodeAsync(string code, string redirectUri, CancellationToken cancellationToken);

    Task<GitHubUser> GetUserAsync(string userToken, CancellationToken cancellationToken);

    /// <summary>
    /// True when the user token can see the repo (200), false for GitHub's 404. A GitHub App user token sees only
    /// repos that both the user and the app can access, and the app is installed on the private repo alone.
    /// </summary>
    Task<bool> CanSeeRepositoryAsync(string userToken, string repository, CancellationToken cancellationToken);

    /// <summary>The user's <c>access-request</c> issues in the public intake repo, newest first, pull requests left out.</summary>
    Task<IReadOnlyList<AccessRequestIssue>> ListAccessRequestsAsync(
        string userToken, string intakeRepository, string login, CancellationToken cancellationToken);

    /// <summary>Revokes the user token at GitHub so it is dead as soon as the check is done.</summary>
    Task RevokeTokenAsync(string userToken, CancellationToken cancellationToken);
}
