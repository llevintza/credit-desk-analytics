using Microsoft.Extensions.Time.Testing;
using Desk.Api.RepoAccess;

namespace Desk.Api.Tests;

/// <summary>ADR-0035: the visitor's state comes from GitHub, in the order collaborator → open request → granted → none.</summary>
public class RepoAccessServiceTests
{
    private static readonly GitHubAccessSettings Options = new() { Repository = "labs/private-repo", IntakeRepository = "me/intake" };
    private static readonly GitHubUser Ada = new("ada", 42);
    private static readonly DateTimeOffset Now = new(2026, 11, 16, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task A_refused_code_gives_no_verdict_and_asks_GitHub_nothing_else()
    {
        var gitHub = new FakeGitHubClient { Token = null };

        var verdict = await new RepoAccessService(gitHub, Options).CheckAsync("bad", "https://api/cb", CancellationToken.None);

        Assert.Null(verdict);
        Assert.Equal(["exchange:bad:https://api/cb"], gitHub.Calls);
    }

    [Fact]
    public async Task A_user_who_can_see_the_repo_is_a_collaborator_and_the_intake_is_not_read()
    {
        var gitHub = new FakeGitHubClient { CanSee = true };

        var verdict = await new RepoAccessService(gitHub, Options).CheckAsync("code", "cb", CancellationToken.None);

        Assert.Equal(new RepoAccessVerdict("ada", 42, RepoAccessState.Collaborator), verdict);
        Assert.Equal(["exchange:code:cb", "user:tok", "repo:tok:labs/private-repo", "revoke:tok"], gitHub.Calls);
    }

    [Fact]
    public async Task A_user_who_cannot_see_the_repo_is_classified_from_their_intake_issues()
    {
        var gitHub = new FakeGitHubClient { Requests = [new AccessRequestIssue(7, true, ["access-request"])] };

        var verdict = await new RepoAccessService(gitHub, Options).CheckAsync("code", "cb", CancellationToken.None);

        Assert.Equal(new RepoAccessVerdict("ada", 42, RepoAccessState.Requested, 7), verdict);
        Assert.Equal(["issues:tok:me/intake:ada", "revoke:tok"], gitHub.Calls[^2..]);
    }

    [Fact]
    public async Task The_user_and_repo_lookups_run_concurrently()
    {
        // /user answers only once the repo lookup has started: run one after the other, this would never finish.
        var repoStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gitHub = new FakeGitHubClient { CanSee = true, UserWaitsFor = repoStarted.Task, OnRepo = repoStarted.SetResult };

        var verdict = await new RepoAccessService(gitHub, Options)
            .CheckAsync("code", "cb", CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);

        Assert.Equal(RepoAccessState.Collaborator, verdict!.State);
    }

    [Fact]
    public async Task The_token_is_revoked_even_when_a_GitHub_call_fails()
    {
        var gitHub = new FakeGitHubClient { UserFailure = new GitHubException("boom") };

        await Assert.ThrowsAsync<GitHubException>(() =>
            new RepoAccessService(gitHub, Options).CheckAsync("code", "cb", CancellationToken.None));

        Assert.Equal("revoke:tok", gitHub.Calls[^1]);
    }

    [Fact]
    public async Task The_token_is_still_revoked_when_the_visitor_disconnects_mid_check()
    {
        using var request = new CancellationTokenSource();
        var gitHub = new FakeGitHubClient
        {
            // The visitor closes the tab while the intake issues are read: the request is aborted.
            OnIssues = ct =>
            {
                request.Cancel();
                ct.ThrowIfCancellationRequested();
            },
        };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            new RepoAccessService(gitHub, Options).CheckAsync("code", "cb", request.Token));

        Assert.Equal("revoke:tok", gitHub.Calls[^1]);
        Assert.False(gitHub.RevokeToken.IsCancellationRequested);
        Assert.True(gitHub.RevokeToken.CanBeCanceled); // bounded by its own timeout instead
    }

    [Theory]
    [MemberData(nameof(QuietRevokeFailures))]
    public async Task A_failed_revocation_does_not_change_the_answer(Exception revokeFailure)
    {
        var gitHub = new FakeGitHubClient { CanSee = true, RevokeFailure = revokeFailure };

        var verdict = await new RepoAccessService(gitHub, Options).CheckAsync("code", "cb", CancellationToken.None);

        Assert.Equal(RepoAccessState.Collaborator, verdict!.State);
    }

    public static TheoryData<Exception> QuietRevokeFailures =>
    [
        new HttpRequestException("down"),
        new GitHubException("revoke refused"),
        new OperationCanceledException("timed out"),
    ];

    [Fact]
    public void No_request_is_none() =>
        Assert.Equal(RepoAccessState.None, RepoAccessService.Classify(Ada, [], Now).State);

    [Fact]
    public void An_open_request_anywhere_in_the_list_is_requested_with_its_number()
    {
        var verdict = RepoAccessService.Classify(Ada,
        [
            new AccessRequestIssue(9, false, ["status:declined"]),
            new AccessRequestIssue(5, true, ["status:pending"]),
        ], Now);

        Assert.Equal(new RepoAccessVerdict("ada", 42, RepoAccessState.Requested, 5), verdict);
    }

    [Fact]
    public void A_granted_newest_request_with_the_repo_still_hidden_is_invited()
    {
        var verdict = RepoAccessService.Classify(Ada,
            [new AccessRequestIssue(3, false, ["access-request", "Status:Granted"], Now.AddDays(-6))], Now);

        Assert.Equal(new RepoAccessVerdict("ada", 42, RepoAccessState.Invited, 3), verdict);
    }

    [Theory]
    [InlineData(7)]   // the invitation expired unaccepted, or was declined
    [InlineData(90)]  // the owner removed the collaborator when the review ended
    public void A_grant_older_than_the_invitation_lifetime_is_none_so_the_visitor_can_ask_again(int daysAgo)
    {
        var verdict = RepoAccessService.Classify(Ada,
            [new AccessRequestIssue(3, false, ["status:granted"], Now.AddDays(-daysAgo))], Now);

        Assert.Equal(RepoAccessState.None, verdict.State);
        Assert.Null(verdict.IssueNumber);
    }

    [Fact]
    public void A_grant_without_a_closed_at_is_none()
    {
        var verdict = RepoAccessService.Classify(Ada, [new AccessRequestIssue(3, false, ["status:granted"])], Now);

        Assert.Equal(RepoAccessState.None, verdict.State);
    }

    [Fact]
    public async Task The_check_classifies_against_the_injected_clock()
    {
        var gitHub = new FakeGitHubClient { Requests = [new AccessRequestIssue(3, false, ["status:granted"], Now.AddDays(-8))] };

        var stale = await new RepoAccessService(gitHub, Options, new FakeTimeProvider(Now)).CheckAsync("c", "cb", CancellationToken.None);
        var fresh = await new RepoAccessService(gitHub, Options, new FakeTimeProvider(Now.AddDays(-2))).CheckAsync("c", "cb", CancellationToken.None);

        Assert.Equal(RepoAccessState.None, stale!.State);
        Assert.Equal(RepoAccessState.Invited, fresh!.State);
    }

    [Fact]
    public void A_decline_after_an_older_grant_is_none()
    {
        var verdict = RepoAccessService.Classify(Ada,
        [
            new AccessRequestIssue(8, false, ["status:declined"], Now.AddDays(-1)),
            new AccessRequestIssue(2, false, ["status:granted"], Now.AddDays(-2)),
        ], Now);

        Assert.Equal(RepoAccessState.None, verdict.State);
        Assert.Null(verdict.IssueNumber);
    }

    private sealed class FakeGitHubClient : IGitHubClient
    {
        public string? Token { get; init; } = "tok";
        public bool CanSee { get; init; }
        public IReadOnlyList<AccessRequestIssue> Requests { get; init; } = [];
        public Exception? UserFailure { get; init; }
        public Exception? RevokeFailure { get; init; }
        public Action<CancellationToken>? OnIssues { get; init; }
        public CancellationToken RevokeToken { get; private set; }
        public List<string> Calls { get; } = [];

        public Task<string?> ExchangeCodeAsync(string code, string redirectUri, CancellationToken cancellationToken)
        {
            Calls.Add($"exchange:{code}:{redirectUri}");
            return Task.FromResult(Token);
        }

        public Task? UserWaitsFor { get; init; }
        public Action? OnRepo { get; init; }

        public async Task<GitHubUser> GetUserAsync(string userToken, CancellationToken cancellationToken)
        {
            Calls.Add($"user:{userToken}");
            if (UserWaitsFor is not null)
                await UserWaitsFor;
            return UserFailure is null ? Ada : throw UserFailure;
        }

        public Task<bool> CanSeeRepositoryAsync(string userToken, string repository, CancellationToken cancellationToken)
        {
            Calls.Add($"repo:{userToken}:{repository}");
            OnRepo?.Invoke();
            return Task.FromResult(CanSee);
        }

        public Task<IReadOnlyList<AccessRequestIssue>> ListAccessRequestsAsync(
            string userToken, string intakeRepository, string login, CancellationToken cancellationToken)
        {
            Calls.Add($"issues:{userToken}:{intakeRepository}:{login}");
            OnIssues?.Invoke(cancellationToken);
            return Task.FromResult(Requests);
        }

        public Task RevokeTokenAsync(string userToken, CancellationToken cancellationToken)
        {
            Calls.Add($"revoke:{userToken}");
            RevokeToken = cancellationToken;
            return RevokeFailure is null ? Task.CompletedTask : Task.FromException(RevokeFailure);
        }
    }
}
