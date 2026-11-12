namespace Desk.Data.App;

/// <summary>
/// One audited event (README §7.2): an API request, or a login attempt. Feeds the admin Usage page.
/// Written in batches off the request path, so a slow or failing insert never delays a response.
/// </summary>
public sealed class AuditEntry
{
    public long Id { get; set; }
    public DateTimeOffset At { get; set; }
    public required string Kind { get; set; }
    public string? UserName { get; set; }
    public required string Endpoint { get; set; }
    public int Status { get; set; }
    public int? Rows { get; set; }
    public int Ms { get; set; }
    public string? Cache { get; set; }
}

public static class AuditKinds
{
    public const string Request = "request";
    public const string LoginSuccess = "login_success";
    public const string LoginFailure = "login_failure";
    /// <summary>An anonymous demo access request that reached the database (ADR-0029): no user name, never the email.</summary>
    public const string AccessRequest = "access_request";
    /// <summary>
    /// An admin's approve, reject or delete of a demo access request (ADR-0029 §4, #540): the action and the request id in
    /// the endpoint, the admin as the user; never the requester's email or a password.
    /// </summary>
    public const string AccessRequestDecision = "access_decision";
    /// <summary>
    /// An admin resolved pseudonymous keys to accounts on the Access monitor (ADR-0034 §6, #649): the key-to-account
    /// mapping or an identifier lookup. The endpoint and the admin as the user; never the looked-up identifier.
    /// </summary>
    public const string AccessKeyLookup = "access_lookup";
}
