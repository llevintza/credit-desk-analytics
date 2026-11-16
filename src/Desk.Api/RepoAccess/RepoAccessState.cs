namespace Desk.Api.RepoAccess;

/// <summary>
/// What GitHub says about one visitor and the private repo (ADR-0035). Only picks the badge's label and where its
/// click lands; GitHub itself enforces who can read the repo.
/// </summary>
public enum RepoAccessState
{
    /// <summary>No access, and no open or granted request in the intake repo.</summary>
    None,

    /// <summary>GitHub shows the repo to the visitor's user token: they can read it already.</summary>
    Collaborator,

    /// <summary>An open <c>access-request</c> issue by the visitor waits for the owner.</summary>
    Requested,

    /// <summary>
    /// The newest request was granted less than 7 days ago (GitHub's invitation lifetime), but the repo is still hidden:
    /// the invitation is waiting to be accepted. Older grants count as None.
    /// </summary>
    Invited,
}

/// <summary>Login and id come from GitHub's <c>/user</c>, never from the visitor. IssueNumber is set for Requested and Invited.</summary>
public sealed record RepoAccessVerdict(string Login, long Id, RepoAccessState State, int? IssueNumber = null);

public sealed record GitHubUser(string Login, long Id);

/// <summary>ClosedAt is GitHub's <c>closed_at</c>: when the owner granted (or declined) a closed request.</summary>
public sealed record AccessRequestIssue(int Number, bool Open, IReadOnlyList<string> Labels, DateTimeOffset? ClosedAt = null);

public sealed class GitHubException(string message) : Exception(message);
