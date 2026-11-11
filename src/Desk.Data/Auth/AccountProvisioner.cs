using Desk.Data.App;
using Microsoft.AspNetCore.Identity;

namespace Desk.Data.Auth;

/// <summary>What a new account gets (README §7.1, ADR-0029 §5).</summary>
/// <param name="Email">Login email and user name.</param>
/// <param name="Role"><see cref="Roles.Viewer"/> or <see cref="Roles.Admin"/>.</param>
/// <param name="ExpiresAt">Login is refused from this instant.</param>
/// <param name="Portfolios">Portfolio grants (ADR-0021), saved with the role; none when null or empty.</param>
/// <param name="GrantedBy">The <c>granted_by</c> of those grants.</param>
/// <param name="IsDemo">Set by the access-request approval only (<see cref="DeskUser.IsDemo"/>).</param>
public sealed record NewAccount(
    string Email,
    string Role,
    DateTimeOffset ExpiresAt,
    IReadOnlyCollection<int>? Portfolios = null,
    string? GrantedBy = null,
    bool IsDemo = false);

public enum ProvisionOutcome
{
    /// <summary>The account exists with its role and grants; <see cref="ProvisionResult.Password"/> holds its password.</summary>
    Created,
    /// <summary>An account with this email already exists; nothing was written.</summary>
    EmailTaken,
    /// <summary>Identity refused the account (an invalid email, for one); nothing was written.</summary>
    Refused,
}

/// <summary>
/// The result of <see cref="AccountProvisioner.CreateAsync"/>. A class, not a record: a record's generated
/// <c>ToString</c> would print <see cref="Password"/> wherever the result is logged or formatted.
/// </summary>
public sealed class ProvisionResult
{
    private readonly string? _generated;

    private ProvisionResult(ProvisionOutcome outcome, DeskUser? user, string? generated, string? error)
    {
        Outcome = outcome;
        User = user;
        _generated = generated;
        Error = error;
    }

    public ProvisionOutcome Outcome { get; }

    /// <summary>The new account, when <see cref="ProvisionOutcome.Created"/>.</summary>
    public DeskUser? User { get; }

    /// <summary>
    /// The generated password, when <see cref="ProvisionOutcome.Created"/>. The caller shows it once (the CLI's stdout,
    /// the approval response) and never logs, stores or audits it; only its hash is in the database.
    /// </summary>
    public string? Password => _generated;

    /// <summary>Identity's reasons, when <see cref="ProvisionOutcome.Refused"/>.</summary>
    public string? Error { get; }

    internal static ProvisionResult Created(DeskUser user, string generated) => new(ProvisionOutcome.Created, user, generated, null);
    internal static readonly ProvisionResult EmailTaken = new(ProvisionOutcome.EmailTaken, null, null, null);
    internal static ProvisionResult Refused(string error) => new(ProvisionOutcome.Refused, null, null, error);

    /// <summary>The outcome only, never the password.</summary>
    public override string ToString() => Outcome.ToString();
}

/// <summary>
/// The generated-password create path (ADR-0029 §1), shared by <c>Desk.UserAdmin add</c> and the API's access-request
/// approval (#540). <c>DEMO_ACCOUNTS_JSON</c> accounts (<c>DemoAccounts</c>) are created separately, with the password
/// the entry gives. It sets: a <see cref="PasswordGenerator"/> password stored only as its hash, the role, the expiry and the grants.
/// It never logs. It opens no transaction of its own: Identity's create saves the account, then a second save writes
/// the role and the grants, so a caller that needs all or nothing (the approval) wraps it in one.
/// </summary>
public static class AccountProvisioner
{
    /// <param name="users">The user manager whose store saves through <paramref name="db"/>.</param>
    /// <param name="db">The context the grants are tracked on and saved with the role.</param>
    /// <param name="account">What to create.</param>
    /// <param name="now">The <c>granted_at</c> of the grants.</param>
    /// <param name="ct">Cancellation; <see cref="UserManager{TUser}"/> takes none, so it's checked before each write.</param>
    /// <exception cref="InvalidOperationException">The account was created but Identity refused its role.</exception>
    public static async Task<ProvisionResult> CreateAsync(
        UserManager<DeskUser> users, AppDbContext db, NewAccount account, DateTimeOffset now, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(users);
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(account);
        ct.ThrowIfCancellationRequested();
        if (await users.FindByEmailAsync(account.Email) is not null)
            return ProvisionResult.EmailTaken;

        ct.ThrowIfCancellationRequested();
        var generated = PasswordGenerator.Generate();
        var user = new DeskUser
        {
            UserName = account.Email,
            Email = account.Email,
            EmailConfirmed = true,
            ExpiresAt = account.ExpiresAt,
            IsDemo = account.IsDemo,
        };
        var created = await users.CreateAsync(user, generated);
        if (!created.Succeeded)
            return ProvisionResult.Refused(Describe(created));

        ct.ThrowIfCancellationRequested();
        // Tracked on the store's context, so the role's save writes them too (ADR-0021 E2: the role and the grants together).
        db.PortfolioGrants.AddRange((account.Portfolios ?? []).Distinct().Order()
            .Select(id => new PortfolioGrant { UserId = user.Id, PortfolioId = id, GrantedAt = now, GrantedBy = account.GrantedBy }));
        var role = await users.AddToRoleAsync(user, account.Role);
        if (!role.Succeeded)
            throw new InvalidOperationException(Describe(role));
        return ProvisionResult.Created(user, generated);
    }

    /// <summary>Identity's error descriptions, space-separated (the CLI's message format).</summary>
    public static string Describe(IdentityResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        return string.Join(" ", result.Errors.Select(e => e.Description));
    }
}
