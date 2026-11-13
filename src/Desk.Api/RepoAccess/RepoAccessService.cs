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

