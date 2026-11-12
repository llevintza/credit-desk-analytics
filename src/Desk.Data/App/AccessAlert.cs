namespace Desk.Data.App;

/// <summary>
/// One breach-heuristic alert (ADR-0034 §6, #649): the kind, the pseudonymous key it is about (a subject or a client
/// address, never both), when it first and last fired, how often, a small <c>detail</c> jsonb of counts, and when an
/// admin acknowledged it. At most one open (unacknowledged) alert per kind and key: a repeat updates
/// <see cref="Hits"/> and <see cref="LastAt"/>. Same retention as <see cref="SignInEvent"/>, and a hard cap,
/// <c>ACCESS_ALERT_MAX_ROWS</c> (2,000).
/// </summary>
public sealed class AccessAlert
{
    /// <summary>The detail is a few counts and at most a handful of short codes; anything larger is a bug.</summary>
    public const int DetailMaxLength = 512;

    public long Id { get; set; }
    /// <summary>When it first fired.</summary>
    public DateTimeOffset At { get; set; }
    /// <summary>When it last fired; retention ages an alert by this.</summary>
    public DateTimeOffset LastAt { get; set; }
    public AccessAlertKind Kind { get; set; }
    /// <summary>Set for <see cref="AccessAlertKind.AccountFailures"/>, <see cref="AccessAlertKind.SeveralPlaces"/> and <see cref="AccessAlertKind.NewUserAgent"/>.</summary>
    public long? SubjectKey { get; set; }
    /// <summary>Set for <see cref="AccessAlertKind.AddressFailures"/>.</summary>
    public long? AddressKey { get; set; }
    public int Hits { get; set; }
    /// <summary>A JSON object of counts, countries or user agent families: never an email, a name or an address.</summary>
    public string Detail { get; set; } = "{}";
    public DateTimeOffset? AcknowledgedAt { get; set; }
}

/// <summary>Stored as <c>smallint</c>; the numbers never change meaning (append only).</summary>
public enum AccessAlertKind : short
{
    /// <summary>H1: failures for one subject key in a short window.</summary>
    AccountFailures = 1,
    /// <summary>H2: failures, or several subjects, from one address.</summary>
    AddressFailures = 2,
    /// <summary>H3: one key's successful sign-ins from more than one country, or several addresses.</summary>
    SeveralPlaces = 3,
    /// <summary>H4: a successful sign-in with a user agent family the key hasn't used before.</summary>
    NewUserAgent = 4,
}
