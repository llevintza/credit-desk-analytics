namespace Desk.Api.RepoAccess;

public interface IRepoAccessService
{
    /// <summary>
    /// Finishes the GitHub sign-in round trip and asks GitHub what the visitor can see. Null when GitHub refuses
    /// the code. The user token never leaves this call.
    /// </summary>
    Task<RepoAccessVerdict?> CheckAsync(string code, string redirectUri, CancellationToken cancellationToken);
}
