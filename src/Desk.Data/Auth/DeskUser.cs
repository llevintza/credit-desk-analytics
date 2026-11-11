using Microsoft.AspNetCore.Identity;

namespace Desk.Data.Auth;

/// <summary>
/// An invite-only account (README §7.1). There is no registration path: accounts come from the UserAdmin CLI,
/// <c>DEMO_ACCOUNTS_JSON</c>, or an admin's approval of a demo access request (ADR-0029).
/// </summary>
public sealed class DeskUser : IdentityUser<Guid>
{
    /// <summary>Login is refused at or after this instant. Reviewer accounts get short expiries.</summary>
    public DateTimeOffset ExpiresAt { get; set; }

    /// <summary>Set by <c>UserAdmin disable</c>. Disabled accounts cannot log in, and live sessions end at the next security-stamp check.</summary>
    public bool IsDisabled { get; set; }

    /// <summary>
    /// Set only when an admin approves a demo access request (ADR-0029 §5, #540). The demo-account cap counts these and
    /// the purge (#542) keys on this flag, never on the role, so a viewer from the CLI or <c>DEMO_ACCOUNTS_JSON</c> is
    /// never purged. Defaults to <c>false</c> in the database, so rows written by an older app version stay non-demo.
    /// </summary>
    public bool IsDemo { get; set; }

    public bool IsActiveAt(DateTimeOffset now) => !IsDisabled && now < ExpiresAt;

    /// <summary>
    /// Identity's lockout rule, the one the API applies (<c>DeskUserManager.IsLockedOutAsync</c>, #294): locked while
    /// lockout is enabled and <paramref name="now"/> is at or before the lockout end. <c>UserAdmin list</c> shows the
    /// same (#313).
    /// </summary>
    public static bool IsLockedOutAt(bool lockoutEnabled, DateTimeOffset? lockoutEnd, DateTimeOffset now) =>
        lockoutEnabled && lockoutEnd >= now;
}
