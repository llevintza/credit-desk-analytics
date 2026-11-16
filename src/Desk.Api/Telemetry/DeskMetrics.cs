using System.Diagnostics.Metrics;
using Desk.Api.Admin;
using Desk.Api.Positions;
using Desk.Data.App;

namespace Desk.Api.Telemetry;

/// <summary>
/// The <c>Levisoft.CreditDesk</c> business counters (ADR-0037 §4). Every label value comes from a closed set in code:
/// an enum or a fixed outcome name, never a user, portfolio, email or request value, so the series count is fixed
/// (ADR-0037 §4 counts it).
/// </summary>
public sealed class DeskMetrics
{
    public const string MeterName = "Levisoft.CreditDesk";

    public const string LoginsName = "creditdesk.logins";
    public const string GridQueriesName = "creditdesk.grid.queries";
    public const string ExportsName = "creditdesk.exports";
    public const string AccessRequestsName = "creditdesk.access_requests";

    /// <summary>
    /// Every outcome name the access-request handlers log (ADR-0029), by action. Anything else is counted as
    /// <c>other</c>, so a new outcome can't add series unseen.
    /// </summary>
    internal static readonly IReadOnlyDictionary<AccessRequestAction, HashSet<string>> AccessRequestOutcomes =
        new Dictionary<AccessRequestAction, HashSet<string>>
        {
            [AccessRequestAction.Submit] = ["honeypot", "too_fast", "invalid", "pending_cap", "existing_account", "stored", "duplicate"],
            [AccessRequestAction.Approve] =
                ["approved", "not_found", "already_approved", "rejected", "no_demo_portfolios", "unknown_portfolios", "cap", "role_failed", "email_taken", "refused"],
            [AccessRequestAction.Reject] = ["rejected", "already_rejected", "approved", "not_found"],
        };

    private readonly Counter<long> _logins;
    private readonly Counter<long> _gridQueries;
    private readonly Counter<long> _exports;
    private readonly Counter<long> _accessRequests;

    public DeskMetrics(IMeterFactory meters)
    {
        var meter = meters.Create(MeterName);
        _logins = meter.CreateCounter<long>(LoginsName, "{attempt}", "Sign-in attempts by outcome.");
        _gridQueries = meter.CreateCounter<long>(GridQueriesName, "{query}", "Positions grid blocks served, by wire format and response cache.");
        _exports = meter.CreateCounter<long>(ExportsName, "{export}", "Positions CSV exports by outcome.");
        _accessRequests = meter.CreateCounter<long>(AccessRequestsName, "{request}", "Demo access request submissions and decisions, by outcome.");
    }

    public void Login(SignInOutcome outcome) =>
        _logins.Add(1, new KeyValuePair<string, object?>("outcome", AccessMonitorEndpoints.OutcomeName(outcome)));

    internal void GridQuery(PositionsEndpoints.Representation format, bool cacheHit) =>
        _gridQueries.Add(1,
            new KeyValuePair<string, object?>("format", FormatName(format)),
            new KeyValuePair<string, object?>("cache", cacheHit ? "hit" : "miss"));

    public void Export(ExportOutcome outcome) =>
        _exports.Add(1, new KeyValuePair<string, object?>("outcome", ExportOutcomeName(outcome)));

    public void AccessRequest(AccessRequestAction action, string outcome) =>
        _accessRequests.Add(1,
            new KeyValuePair<string, object?>("action", action.ToString().ToLowerInvariant()),
            new KeyValuePair<string, object?>("outcome", AccessRequestOutcomes[action].Contains(outcome) ? outcome : "other"));

    internal static string FormatName(PositionsEndpoints.Representation format) => format switch
    {
        PositionsEndpoints.Representation.MsgPack => "msgpack",
        PositionsEndpoints.Representation.RowJson => "rowjson",
        _ => "json",
    };

    internal static string ExportOutcomeName(ExportOutcome outcome) => outcome switch
    {
        ExportOutcome.Completed => "completed",
        ExportOutcome.UserBusy => "user_busy",
        ExportOutcome.Full => "full",
        _ => "timed_out",
    };
}

public enum ExportOutcome { Completed, UserBusy, Full, TimedOut }

public enum AccessRequestAction { Submit, Approve, Reject }
