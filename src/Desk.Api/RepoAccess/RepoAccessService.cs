namespace Desk.Api.RepoAccess;

public interface IRepoAccessService
{
    /// <summary>
    /// Finishes the GitHub sign-in round trip and asks GitHub what the visitor can see. Null when GitHub refuses
    /// the code. The user token never leaves this call.
    /// </summary>
    Task<RepoAccessVerdict?> CheckAsync(string code, string redirectUri, CancellationToken cancellationToken);
}

/// <summary>Classifies a visitor's GitHub identity against the private repo and the intake issues (ADR-0035).</summary>
public sealed class RepoAccessService(IGitHubClient gitHub, GitHubAccessSettings options, TimeProvider? time = null)
    : IRepoAccessService
{
    private readonly TimeProvider _time = time ?? TimeProvider.System;

    public const string GrantedLabel = "status:granted";

    public async Task<RepoAccessVerdict?> CheckAsync(string code, string redirectUri, CancellationToken cancellationToken)
    {
        var token = await gitHub.ExchangeCodeAsync(code, redirectUri, cancellationToken);
        if (token is null)
            return null;

        try
        {
            // Independent round trips, so they run together: one GitHub latency less on every check.
            var userTask = gitHub.GetUserAsync(token, cancellationToken);
            var canSeeTask = gitHub.CanSeeRepositoryAsync(token, options.Repository, cancellationToken);
            await Task.WhenAll(userTask, canSeeTask);
            var user = await userTask;
            if (await canSeeTask)
                return new RepoAccessVerdict(user.Login, user.Id, RepoAccessState.Collaborator);

            var requests = await gitHub.ListAccessRequestsAsync(token, options.IntakeRepository, user.Login, cancellationToken);
            return Classify(user, requests, _time.GetUtcNow());
        }
        finally
        {
            // Deliberately not the request's token: a visitor who closes the tab mid-check cancels the request, and
            // the revocation must still run, or the user token stays valid for up to 8 hours (ADR-0035).
            await RevokeQuietlyAsync(token);
        }
    }

    /// <summary>Bounds the revocation on its own, since it ignores the request's cancellation.</summary>
    public static readonly TimeSpan RevokeTimeout = TimeSpan.FromSeconds(10);

    /// <summary>
    /// Defense in depth: nothing stores or logs the token, and revoking it means it can't be used even if it leaked.
    /// Best effort: a failed revocation never changes the visitor's answer or hides the check's own error.
    /// </summary>
    private async Task RevokeQuietlyAsync(string token)
    {
        try
        {
            using var timeout = new CancellationTokenSource(RevokeTimeout);
            await gitHub.RevokeTokenAsync(token, timeout.Token);
        }
        catch (Exception exception) when (exception is GitHubException or HttpRequestException or OperationCanceledException)
        {
            // The token expires on its own (8 hours for a GitHub App user token).
        }
    }

    /// <summary>GitHub's repository invitations expire after 7 days.</summary>
    public static readonly TimeSpan InvitationLifetime = TimeSpan.FromDays(7);

    /// <summary>Pure, so the mapping is tested without GitHub. <paramref name="requests"/> is newest first.</summary>
    public static RepoAccessVerdict Classify(GitHubUser user, IReadOnlyList<AccessRequestIssue> requests, DateTimeOffset now)
    {
        if (requests.FirstOrDefault(r => r.Open) is { } open)
            return new RepoAccessVerdict(user.Login, user.Id, RepoAccessState.Requested, open.Number);

        // Only the newest request counts: a decline after an old grant (and a revoke) means no access now. A grant
        // with the repo still hidden is a pending invitation only while one can be: once it is older than GitHub's
        // invitation lifetime, the invitation expired or was declined, or the owner removed the collaborator when the
        // review ended. Then the visitor is None again and can file a new request.
        if (requests is [var newest, ..]
            && newest.Labels.Contains(GrantedLabel, StringComparer.OrdinalIgnoreCase)
            && newest.ClosedAt is { } granted
            && now - granted < InvitationLifetime)
        {
            return new RepoAccessVerdict(user.Login, user.Id, RepoAccessState.Invited, newest.Number);
        }

        return new RepoAccessVerdict(user.Login, user.Id, RepoAccessState.None);
    }
}
