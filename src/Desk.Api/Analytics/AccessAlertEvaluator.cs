using System.Text.Json.Nodes;
using Desk.Data.App;
using Microsoft.EntityFrameworkCore;

namespace Desk.Api.Analytics;

/// <summary>
/// ADR-0034 §6 (#649): the breach heuristics, evaluated <b>on write</b>. The audit writer calls
/// <see cref="EvaluateAsync"/> right after it saves a batch of sign-in events, on the same context; there is no timer.
/// <list type="bullet">
/// <item><b>H1</b> account failures: <c>ACCESS_ALERT_ACCOUNT_FAILURES</c> failures of one subject key in
/// <c>ACCESS_ALERT_ACCOUNT_WINDOW_MINUTES</c>.</item>
/// <item><b>H2</b> address failures: <c>ACCESS_ALERT_ADDRESS_FAILURES</c> failures from one address in
/// <c>ACCESS_ALERT_ADDRESS_WINDOW_MINUTES</c>, or failures for <c>ACCESS_ALERT_ADDRESS_ACCOUNTS</c> distinct subjects.</item>
/// <item><b>H3</b> several places: one key's successful sign-ins in <c>ACCESS_ALERT_TRAVEL_HOURS</c> from more than one
/// country, or, among those with no country, from more than <c>ACCESS_ALERT_TRAVEL_ADDRESSES</c> addresses.</item>
/// <item><b>H4</b> new user agent: a successful sign-in with a family the key hasn't used before in the retention
/// window, never on the key's first sign-in (<c>ACCESS_ALERT_NEW_UA</c>).</item>
/// </list>
/// Each window ends at the newest event of that key, so a key carried to a later batch is judged on the same events.
/// <b>Bounded:</b> at most <c>ACCESS_ALERT_KEYS_PER_BATCH</c> distinct keys per call (≤ 3 indexed reads each), oldest
/// first; the rest wait for the next batch, and above <see cref="MaxPending"/> waiting keys new ones are dropped and
/// counted, so a spray from many addresses delays alerts but never backs up the audit queue or grows memory.
/// An alert is an upsert: a repeat raises the open alert's <c>hits</c>; after a new alert the table is trimmed to
/// <c>ACCESS_ALERT_MAX_ROWS</c> at once, so it never exceeds the cap. Not thread-safe: the single audit writer owns it.
/// </summary>
public sealed class AccessAlertEvaluator(AccessAlertOptions options, SignInEventRetention retention, ILogger<AccessAlertEvaluator> logger)
{
    /// <summary>Keys waiting beyond this many are dropped (counted in <see cref="DroppedKeys"/>).</summary>
    public const int MaxPending = 4_096;

    private readonly Dictionary<KeyRef, Pending> _pending = [];
    private readonly Queue<KeyRef> _order = new();
    private long _dropped;

    /// <summary>Keys carried to a later batch.</summary>
    public int PendingKeys => _pending.Count;

    /// <summary>Keys never evaluated because <see cref="MaxPending"/> were already waiting, since start.</summary>
    public long DroppedKeys => _dropped;

    /// <summary>
    /// Queues the keys of <paramref name="saved"/> (already inserted, so their ids are set), then evaluates up to
    /// <see cref="AccessAlertOptions.KeysPerBatch"/> of the waiting keys. Returns how many alerts were raised or repeated.
    /// </summary>
    public async Task<int> EvaluateAsync(AppDbContext db, IReadOnlyList<SignInEvent> saved, CancellationToken ct)
    {
        foreach (var e in saved)
        {
            if (e.SubjectKey is { } subject) Track(new KeyRef(false, subject), e);
            Track(new KeyRef(true, e.AddressKey), e);
        }

        var fired = 0;
        var created = false;
        for (var i = 0; i < options.KeysPerBatch && _order.TryDequeue(out var key); i++)
        {
            var p = _pending[key];
            _pending.Remove(key);
            foreach (var alert in key.Address ? await AddressAsync(db, key.Key, p, ct) : await SubjectAsync(db, key.Key, p, ct))
            {
                created |= await UpsertAsync(db, alert, p.LastAt, ct);
                fired++;
            }
        }
        if (created) await TrimAsync(db, retention.AlertMaxRows, ct);
        return fired;
    }

    private void Track(KeyRef key, SignInEvent e)
    {
        var success = e.Outcome == SignInOutcome.Success;
        if (_pending.TryGetValue(key, out var p))
        {
            _pending[key] = new Pending(Math.Min(p.SinceId, e.Id), e.At > p.LastAt ? e.At : p.LastAt, p.Success || success);
            return;
        }
        if (_pending.Count >= MaxPending)
        {
            if (_dropped++ % 1_000 == 0)
                logger.LogWarning("Access alert evaluation is behind: {Pending} keys are waiting; dropped {Dropped} since start.", _pending.Count, _dropped);
            return;
        }
        _pending[key] = new Pending(e.Id, e.At, success);
        _order.Enqueue(key);
    }

    // H1, and H3/H4 when the key signed in successfully since it was last evaluated: at most 3 indexed reads.
    private async Task<List<Raised>> SubjectAsync(AppDbContext db, long key, Pending p, CancellationToken ct)
    {
        var raised = new List<Raised>();
        var events = db.SignInEvents.AsNoTracking().Where(e => e.SubjectKey == key);

        var from = p.LastAt - options.AccountWindow;
        var failures = await events.CountAsync(e => e.At > from && e.At <= p.LastAt && e.Outcome != SignInOutcome.Success, ct);
        if (failures >= options.AccountFailures)
            raised.Add(new Raised(AccessAlertKind.AccountFailures, key, null,
                new JsonObject { ["failures"] = failures, ["windowMinutes"] = (int)options.AccountWindow.TotalMinutes }));

        if (!p.Success) return raised;

        var travelFrom = p.LastAt - options.TravelWindow;
        var places = await events.Where(e => e.At > travelFrom && e.At <= p.LastAt && e.Outcome == SignInOutcome.Success)
            .Select(e => new { e.Country, e.AddressKey }).Distinct().ToListAsync(ct);
        var countries = places.Where(x => x.Country is not null).Select(x => x.Country!).Distinct().Order(StringComparer.Ordinal).ToList();
        var unplaced = places.Where(x => x.Country is null).Select(x => x.AddressKey).Distinct().Count();
        if (countries.Count > 1 || unplaced > options.TravelAddresses)
            raised.Add(new Raised(AccessAlertKind.SeveralPlaces, key, null, new JsonObject
            {
                ["countries"] = new JsonArray([.. countries.Select(c => (JsonNode)c)]),
                ["addresses"] = places.Select(x => x.AddressKey).Distinct().Count(),
                ["windowHours"] = (int)options.TravelWindow.TotalHours,
            }));

        if (!options.NewUserAgent) return raised;
        var families = await events.Where(e => e.Outcome == SignInOutcome.Success && e.UaFamily != null)
            .GroupBy(e => e.UaFamily!).Select(g => new { Family = g.Key, First = g.Min(e => e.Id) }).ToListAsync(ct);
        if (families.Count > 1)
        {
            var earliest = families.Min(f => f.First);
            var fresh = families.Where(f => f.First >= p.SinceId && f.First > earliest).Select(f => f.Family).Order(StringComparer.Ordinal).ToList();
            if (fresh.Count > 0)
                raised.Add(new Raised(AccessAlertKind.NewUserAgent, key, null, new JsonObject
                {
                    ["new"] = new JsonArray([.. fresh.Select(f => (JsonNode)f)]),
                    ["known"] = families.Count - fresh.Count,
                }));
        }
        return raised;
    }

    // H2: one indexed read.
    private async Task<List<Raised>> AddressAsync(AppDbContext db, long key, Pending p, CancellationToken ct)
    {
        var from = p.LastAt - options.AddressWindow;
        var failed = await db.SignInEvents.AsNoTracking()
            .Where(e => e.AddressKey == key && e.At > from && e.At <= p.LastAt && e.Outcome != SignInOutcome.Success)
            .Select(e => e.SubjectKey).ToListAsync(ct);
        var subjects = failed.Where(s => s is not null).Distinct().Count();
        if (failed.Count < options.AddressFailures && subjects < options.AddressAccounts) return [];
        return [new Raised(AccessAlertKind.AddressFailures, null, key, new JsonObject
        {
            ["failures"] = failed.Count,
            ["subjects"] = subjects,
            ["windowMinutes"] = (int)options.AddressWindow.TotalMinutes,
        })];
    }

    /// <summary>Raises the open alert's hits, or opens one. True when a row was added.</summary>
    private static async Task<bool> UpsertAsync(AppDbContext db, Raised r, DateTimeOffset at, CancellationToken ct)
    {
        var detail = r.Detail.ToJsonString();
        var updated = await db.AccessAlerts
            .Where(a => a.Kind == r.Kind && a.SubjectKey == r.Subject && a.AddressKey == r.Address && a.AcknowledgedAt == null)
            .ExecuteUpdateAsync(s => s.SetProperty(a => a.Hits, a => a.Hits + 1).SetProperty(a => a.LastAt, at).SetProperty(a => a.Detail, detail), ct);
        if (updated > 0) return false;
        db.AccessAlerts.Add(new AccessAlert { At = at, LastAt = at, Kind = r.Kind, SubjectKey = r.Subject, AddressKey = r.Address, Hits = 1, Detail = detail });
        await db.SaveChangesAsync(ct);
        return true;
    }

    /// <summary>
    /// Keeps <paramref name="maxRows"/> alerts (ADR-0034 §6, R673-1). The oldest acknowledged ones go first. Then open ones
    /// go in tiers, so a flood of cheap alerts can't push out the one on a real account:
    /// <list type="number">
    /// <item>address alerts (H2), and H1 on an identifier that never matched an account;</item>
    /// <item>H1 on a real account (one of its events is <see cref="SignInEvent.Known"/>);</item>
    /// <item>H3 and H4, which need a successful sign-in, so are always on a real account.</item>
    /// </list>
    /// Within a tier, the oldest goes first. The table is at most a few thousand rows, so one count and one delete each;
    /// the account check is an index probe on <c>ix_sign_in_event_subject_at</c>, for H1 rows only.
    /// </summary>
    internal static async Task<int> TrimAsync(AppDbContext db, int maxRows, CancellationToken ct)
    {
        var excess = await db.AccessAlerts.CountAsync(ct) - maxRows;
        if (excess <= 0) return 0;
        var acknowledged = db.AccessAlerts.Where(a => a.AcknowledgedAt != null).OrderBy(a => a.Id).Take(excess).Select(a => a.Id);
        var deleted = await db.AccessAlerts.Where(a => acknowledged.Contains(a.Id)).ExecuteDeleteAsync(ct);
        excess -= deleted;
        if (excess <= 0) return deleted;
        var open = db.AccessAlerts
            .Where(a => a.AcknowledgedAt == null)
            .OrderBy(a => a.Kind == AccessAlertKind.SeveralPlaces || a.Kind == AccessAlertKind.NewUserAgent ? 2
                : a.Kind == AccessAlertKind.AccountFailures && db.SignInEvents.Any(e => e.SubjectKey == a.SubjectKey && e.Known) ? 1
                : 0)
            .ThenBy(a => a.Id)
            .Take(excess)
            .Select(a => a.Id);
        return deleted + await db.AccessAlerts.Where(a => open.Contains(a.Id)).ExecuteDeleteAsync(ct);
    }

    private readonly record struct KeyRef(bool Address, long Key);

    /// <param name="SinceId">The oldest event id of this key not yet evaluated.</param>
    /// <param name="LastAt">The newest event's time: every window ends here.</param>
    /// <param name="Success">A successful sign-in is among them (H3, H4 need one).</param>
    private readonly record struct Pending(long SinceId, DateTimeOffset LastAt, bool Success);

    private sealed record Raised(AccessAlertKind Kind, long? Subject, long? Address, JsonObject Detail);
}
