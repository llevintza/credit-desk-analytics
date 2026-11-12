namespace Desk.Data.App;

/// <summary>
/// One sign-in attempt (ADR-0034 §4, #648): when, the outcome, and pseudonymous keys for the account and the client
/// address, never the raw identifier, email or address. Written in batches off the request path through the audit
/// writer; kept <c>SIGNIN_EVENT_RETENTION_DAYS</c> (90) and capped at <c>SIGNIN_EVENT_MAX_ROWS</c> (20,000).
/// </summary>
public sealed class SignInEvent
{
    /// <summary>ISO 3166-1 alpha-2.</summary>
    public const int CountryLength = 2;
    public const int UaFamilyMaxLength = 32;

    public long Id { get; set; }
    public DateTimeOffset At { get; set; }
    /// <summary>
    /// The first 64 bits of the account's HMAC key, or of the normalised identifier's when it matched no account
    /// (<see cref="Known"/> false); null for <see cref="SignInOutcome.RateLimited"/>, whose body is never read.
    /// </summary>
    public long? SubjectKey { get; set; }
    /// <summary>The first 64 bits of the client address's HMAC key.</summary>
    public long AddressKey { get; set; }
    public SignInOutcome Outcome { get; set; }
    /// <summary>The identifier matched an account.</summary>
    public bool Known { get; set; }
    /// <summary>Null when the GeoIP file is absent or the address isn't in it.</summary>
    public string? Country { get; set; }
    /// <summary>Browser and OS family only, e.g. <c>Chrome/macOS</c>; never the full user agent or a version.</summary>
    public string? UaFamily { get; set; }
}

/// <summary>Stored as <c>smallint</c>; the numbers never change meaning (append only).</summary>
public enum SignInOutcome : short
{
    Success = 0,
    WrongPassword = 1,
    UnknownAccount = 2,
    /// <summary>The account was locked, or this failure locked it.</summary>
    LockedOut = 3,
    /// <summary>Disabled, expired or role-less.</summary>
    NotAllowed = 4,
    /// <summary>The login limiter's 429, sampled at one event per address per minute.</summary>
    RateLimited = 5,
}
