namespace Desk.Api.RepoAccess;

/// <summary>Classifies a visitor's GitHub identity against the private repo and the intake issues (ADR-0035).</summary>
public sealed class RepoAccessService(IGitHubClient gitHub, RepoAccessOptions options) : IRepoAccessService
{
    public const string GrantedLabel = "status:granted";

    public async Task<RepoAccessVerdict?> CheckAsync(string code, string redirectUri, CancellationToken cancellationToken)
    {
        var token = await gitHub.ExchangeCodeAsync(code, redirectUri, cancellationToken);
        if (token is null)
            return null;

        try
        {
            var user = await gitHub.GetUserAsync(token, cancellationToken);
            if (await gitHub.CanSeeRepositoryAsync(token, options.Repository, cancellationToken))
                return new RepoAccessVerdict(user.Login, user.Id, RepoAccessState.Collaborator);

            var requests = await gitHub.ListAccessRequestsAsync(token, options.IntakeRepository, user.Login, cancellationToken);
            return Classify(user, requests);
        }
        finally
        {
            await RevokeQuietlyAsync(token, cancellationToken);
        }
    }

    /// <summary>
    /// Defense in depth: nothing stores or logs the token, and revoking it means it can't be used even if it leaked.
    /// Best effort: a failed revocation never changes the visitor's answer or hides the check's own error.
    /// </summary>
    private async Task RevokeQuietlyAsync(string token, CancellationToken cancellationToken)
    {
        try
        {
            await gitHub.RevokeTokenAsync(token, cancellationToken);
        }
        catch (Exception exception) when (exception is GitHubException or HttpRequestException or OperationCanceledException)
        {
            // The token expires on its own (8 hours for a GitHub App user token).
        }
    }

    /// <summary>Pure, so the mapping is tested without GitHub. <paramref name="requests"/> is newest first.</summary>
    public static RepoAccessVerdict Classify(GitHubUser user, IReadOnlyList<AccessRequestIssue> requests)
    {
        if (requests.FirstOrDefault(r => r.Open) is { } open)
            return new RepoAccessVerdict(user.Login, user.Id, RepoAccessState.Requested, open.Number);

        // Only the newest request counts: a decline after an old grant (and a revoke) means no access now.
        if (requests is [var newest, ..] && newest.Labels.Contains(GrantedLabel, StringComparer.OrdinalIgnoreCase))
            return new RepoAccessVerdict(user.Login, user.Id, RepoAccessState.Invited, newest.Number);

        return new RepoAccessVerdict(user.Login, user.Id, RepoAccessState.None);
    }
}
