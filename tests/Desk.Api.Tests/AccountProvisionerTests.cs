using Desk.Data.App;
using Desk.Data.Auth;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Desk.Api.Tests;

/// <summary>
/// The create path shared by <c>Desk.UserAdmin add</c> and the access-request approval (ADR-0029, #540), on the API's
/// own Identity registration and the Testcontainers database.
/// </summary>
[Collection(ApiCollection.Name)]
public sealed class AccountProvisionerTests(PostgresApiFactory api)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string Email() => $"provision-{Guid.NewGuid():N}@example.com";

    private async Task<ProvisionResult> CreateAsync(NewAccount account)
    {
        await using var scope = api.Services.CreateAsyncScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<DeskUser>>();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        return await AccountProvisioner.CreateAsync(users, db, account, api.Time.GetUtcNow(), Ct);
    }

    [Fact]
    public async Task Creates_the_account_with_its_role_expiry_grants_and_demo_flag_and_stores_only_the_hash()
    {
        var email = Email();
        var expires = api.Time.GetUtcNow().AddDays(14);

        var result = await CreateAsync(new NewAccount(email, Roles.Viewer, expires, [3, 1, 3], "test", IsDemo: true));

        Assert.Equal(ProvisionOutcome.Created, result.Outcome);
        Assert.Equal(PasswordGenerator.DefaultLength, result.Password!.Length);
        Assert.Equal("Created", result.ToString());
        await using var db = api.NewContext();
        var user = await db.Users.AsNoTracking().SingleAsync(u => u.Email == email, Ct);
        Assert.Equal((result.User!.Id, expires, true, true), (user.Id, user.ExpiresAt, user.IsDemo, user.EmailConfirmed));
        Assert.DoesNotContain(result.Password, user.PasswordHash!, StringComparison.Ordinal);
        Assert.Equal([Roles.ViewerId], await db.UserRoles.Where(r => r.UserId == user.Id).Select(r => r.RoleId).ToListAsync(Ct));
        var grants = await db.PortfolioGrants.AsNoTracking().Where(g => g.UserId == user.Id).OrderBy(g => g.PortfolioId).ToListAsync(Ct);
        Assert.Equal([1, 3], grants.Select(g => g.PortfolioId));
        Assert.All(grants, g => Assert.Equal(("test", api.Time.GetUtcNow()), (g.GrantedBy, g.GrantedAt)));

        await PostgresApiFactory.LoginAsync(api.NewClient(), email, result.Password);
    }

    [Fact]
    public async Task An_existing_email_writes_nothing()
    {
        var existing = await api.CreateUserAsync();

        var result = await CreateAsync(new NewAccount(existing.Email!.ToUpperInvariant(), Roles.Admin, api.Time.GetUtcNow().AddDays(1), [1], IsDemo: true));

        Assert.Equal((ProvisionOutcome.EmailTaken, null, null), (result.Outcome, result.User, result.Password));
        await using var db = api.NewContext();
        var user = await db.Users.AsNoTracking().SingleAsync(u => u.Id == existing.Id, Ct);
        Assert.False(user.IsDemo);
        Assert.Empty(await db.PortfolioGrants.Where(g => g.UserId == existing.Id).ToListAsync(Ct));
        Assert.Equal([Roles.ViewerId], await db.UserRoles.Where(r => r.UserId == existing.Id).Select(r => r.RoleId).ToListAsync(Ct));
    }

    [Fact]
    public async Task An_email_identity_refuses_returns_its_reason_and_no_password()
    {
        var result = await CreateAsync(new NewAccount("not-an-email", Roles.Viewer, api.Time.GetUtcNow().AddDays(1)));

        Assert.Equal(ProvisionOutcome.Refused, result.Outcome);
        Assert.Null(result.Password);
        Assert.Contains("invalid", result.Error, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("Refused", result.ToString());
    }

    [Fact]
    public async Task An_unknown_role_throws()
    {
        await Assert.ThrowsAsync<InvalidOperationException>(() => CreateAsync(new NewAccount(Email(), "owner", api.Time.GetUtcNow().AddDays(1))));
    }

    [Fact]
    public async Task A_cancelled_token_writes_nothing()
    {
        var email = Email();
        await using var scope = api.Services.CreateAsyncScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<DeskUser>>();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            AccountProvisioner.CreateAsync(users, db, new NewAccount(email, Roles.Viewer, api.Time.GetUtcNow().AddDays(1)), api.Time.GetUtcNow(), new CancellationToken(true)));

        await using var check = api.NewContext();
        Assert.False(await check.Users.AnyAsync(u => u.Email == email, Ct));
    }

    [Fact]
    public void Describe_joins_identity_errors()
    {
        Assert.Equal("first second", AccountProvisioner.Describe(
            IdentityResult.Failed(new IdentityError { Description = "first" }, new IdentityError { Description = "second" })));
    }
}
