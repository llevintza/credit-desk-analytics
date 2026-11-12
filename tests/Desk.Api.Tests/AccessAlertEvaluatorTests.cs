using System.Text.Json;
using Desk.Api.Analytics;
using Desk.Api.Audit;
using Desk.Data.App;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

namespace Desk.Api.Tests;

/// <summary>
/// ADR-0034 §6 (#649): heuristics H1–H4 on write, the per-batch bound, the upsert and the hard cap. Each test uses its
/// own random keys on the shared database, at a time far from every other test's rows, and calls the evaluator directly
/// on rows it inserted, as the audit writer does right after its save.
/// </summary>
[Collection(ApiCollection.Name)]
public sealed class AccessAlertEvaluatorTests(PostgresApiFactory api)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private static readonly DateTimeOffset T0 = PostgresApiFactory.Start.AddYears(-2).AddDays(Random.Shared.Next(0, 300));

    internal static AccessAlertOptions Options(params (string Key, string? Value)[] settings) =>
        new(AnalyticsUnitTests.Config(settings), NullLogger<AccessAlertOptions>.Instance);

    internal static SignInEventRetention Retention(params (string Key, string? Value)[] settings) =>
        new(AnalyticsUnitTests.Config(settings), new FakeTimeProvider(PostgresApiFactory.Start), NullLogger<SignInEventRetention>.Instance);

    /// <summary>
    /// A sign-in retention for a writer under test, its clock at <paramref name="at"/> and its first, always-due purge
    /// already spent, so a later purge only drops rows older than <paramref name="at"/> minus the window: never the
    /// events the test writes at <paramref name="at"/>.
    /// </summary>
    internal static async Task<SignInEventRetention> SpentRetentionAsync(PostgresApiFactory api, DateTimeOffset at)
    {
        var retention = new SignInEventRetention(AnalyticsUnitTests.Config(), new FakeTimeProvider(at), NullLogger<SignInEventRetention>.Instance);
        await using var db = api.NewContext();
        Assert.NotNull(await retention.PurgeAfterWriteAsync(db, TestContext.Current.CancellationToken));
        return retention;
    }

    private static AccessAlertEvaluator Evaluator(AccessAlertOptions? options = null, SignInEventRetention? retention = null) =>
        new(options ?? Options(), retention ?? Retention(), NullLogger<AccessAlertEvaluator>.Instance);

    private static long NewKey() => Random.Shared.NextInt64(long.MinValue, long.MaxValue);

    private static SignInEvent Ev(DateTimeOffset at, long? subject, long address, SignInOutcome outcome = SignInOutcome.WrongPassword,
        string? country = null, string? ua = "Chrome/macOS", bool? known = null) =>
        new() { At = at, SubjectKey = subject, AddressKey = address, Outcome = outcome, Known = known ?? subject is not null, Country = country, UaFamily = ua };

    /// <summary>Inserts and evaluates, as the writer does: save, then evaluate the saved rows on the same context.</summary>
    private async Task<int> WriteAsync(AccessAlertEvaluator evaluator, params SignInEvent[] events)
    {
        await using var db = api.NewContext();
        db.SignInEvents.AddRange(events);
        await db.SaveChangesAsync(Ct);
        return await evaluator.EvaluateAsync(db, events, Ct);
    }

    private async Task<List<AccessAlert>> AlertsAsync(long key)
    {
        await using var db = api.NewContext();
        return await db.AccessAlerts.AsNoTracking().Where(a => a.SubjectKey == key || a.AddressKey == key).OrderBy(a => a.Id).ToListAsync(Ct);
    }

    private static int Int(AccessAlert a, string name) => JsonDocument.Parse(a.Detail).RootElement.GetProperty(name).GetInt32();

    // ---- H1 ----

    [Fact]
    public async Task H1_fires_at_five_failures_in_fifteen_minutes_and_a_repeat_raises_hits()
    {
        var (subject, address) = (NewKey(), NewKey());
        var e = Evaluator();
        await WriteAsync(e, [.. Enumerable.Range(0, 4).Select(i => Ev(T0.AddMinutes(i), subject, address))]);
        Assert.Empty(await AlertsAsync(subject));

        await WriteAsync(e, Ev(T0.AddMinutes(10), subject, address, SignInOutcome.LockedOut));
        var alert = Assert.Single(await AlertsAsync(subject));
        Assert.Equal(AccessAlertKind.AccountFailures, alert.Kind);
        Assert.Null(alert.AddressKey);
        Assert.Equal(1, alert.Hits);
        Assert.Equal(5, Int(alert, "failures"));
        Assert.Equal(T0.AddMinutes(10), alert.At);

        await WriteAsync(e, Ev(T0.AddMinutes(12), subject, address));
        alert = Assert.Single(await AlertsAsync(subject));
        Assert.Equal(2, alert.Hits);
        Assert.Equal(6, Int(alert, "failures"));
        Assert.Equal(T0.AddMinutes(12), alert.LastAt);
        Assert.Equal(T0.AddMinutes(10), alert.At);
    }

    [Fact]
    public async Task A_batch_out_of_time_order_is_judged_up_to_its_newest_event()
    {
        // The writer saves in queue order, which isn't always time order: the window still ends at the newest event.
        var (subject, address) = (NewKey(), NewKey());
        await WriteAsync(Evaluator(), [.. Enumerable.Range(0, 5).Select(i => Ev(T0.AddMinutes(10 - i), subject, address))]);
        var alert = Assert.Single(await AlertsAsync(subject));
        Assert.Equal(T0.AddMinutes(10), alert.LastAt);
        Assert.Equal(5, Int(alert, "failures"));
    }

    [Fact]
    public async Task The_writer_evaluates_carried_keys_on_a_batch_without_sign_in_events()
    {
        // KeysPerBatch 1: the second subject waits; a later batch of request-audit rows only still evaluates it.
        var e = Evaluator(Options((AccessAlertOptions.KeysPerBatchKey, "1"), (AccessAlertOptions.AccountFailuresKey, "2"), (AccessAlertOptions.AddressFailuresKey, "1000"), (AccessAlertOptions.AddressAccountsKey, "100")));
        var writer = new AuditWriter(new AuditQueue(), api.Services, AnalyticsUnitTests.Config(), api.Services.GetRequiredService<AuditRetention>(),
            NullLogger<AuditWriter>.Instance, await SpentRetentionAsync(api, T0), e);
        var (first, second, address) = (NewKey(), NewKey(), NewKey());
        await writer.WriteAsync([], [Ev(T0, first, address), Ev(T0.AddMinutes(1), first, address), Ev(T0, second, address), Ev(T0.AddMinutes(1), second, address)], Ct);
        Assert.Equal(2, e.PendingKeys); // the address and the second subject
        Assert.Empty(await AlertsAsync(second));

        await writer.WriteAsync([new AuditEntry { At = T0, Kind = AuditKinds.Request, Endpoint = "GET /api/me", Status = 200 }], Ct);
        await writer.WriteAsync([new AuditEntry { At = T0, Kind = AuditKinds.Request, Endpoint = "GET /api/me", Status = 200 }], Ct);
        Assert.Equal(0, e.PendingKeys);
        Assert.Single(await AlertsAsync(second));
    }

    [Fact]
    public async Task H1_ignores_failures_outside_the_window_and_successes()
    {
        var (subject, address) = (NewKey(), NewKey());
        var e = Evaluator();
        await WriteAsync(e, [.. Enumerable.Range(0, 5).Select(i => Ev(T0.AddMinutes(i * 10), subject, address))]); // 40 minutes apart end to end
        await WriteAsync(e, [.. Enumerable.Range(0, 5).Select(i => Ev(T0.AddHours(3).AddMinutes(i), subject, address, SignInOutcome.Success))]);
        Assert.DoesNotContain(await AlertsAsync(subject), a => a.Kind == AccessAlertKind.AccountFailures);
    }

    [Fact]
    public async Task An_acknowledged_alert_is_not_reopened_a_repeat_opens_a_new_one()
    {
        var (subject, address) = (NewKey(), NewKey());
        var e = Evaluator(Options((AccessAlertOptions.AccountFailuresKey, "2")));
        await WriteAsync(e, Ev(T0, subject, address), Ev(T0.AddMinutes(1), subject, address));
        await using (var db = api.NewContext())
            await db.AccessAlerts.Where(a => a.SubjectKey == subject).ExecuteUpdateAsync(s => s.SetProperty(a => a.AcknowledgedAt, T0), Ct);

        await WriteAsync(e, Ev(T0.AddMinutes(2), subject, address));
        var alerts = await AlertsAsync(subject);
        Assert.Equal(2, alerts.Count);
        Assert.Equal(1, alerts[0].Hits);
        Assert.NotNull(alerts[0].AcknowledgedAt);
        Assert.Null(alerts[1].AcknowledgedAt);
    }

    // ---- H2 ----

    [Fact]
    public async Task H2_fires_at_ten_failures_from_one_address_in_an_hour()
    {
        var address = NewKey();
        var e = Evaluator();
        // Rate-limited samples have no subject but count as failures from the address.
        await WriteAsync(e, [.. Enumerable.Range(0, 9).Select(i => Ev(T0.AddMinutes(i * 5), null, address, SignInOutcome.RateLimited))]);
        Assert.Empty(await AlertsAsync(address));
        await WriteAsync(e, Ev(T0.AddMinutes(50), null, address, SignInOutcome.RateLimited));
        var alert = Assert.Single(await AlertsAsync(address));
        Assert.Equal(AccessAlertKind.AddressFailures, alert.Kind);
        Assert.Null(alert.SubjectKey);
        Assert.Equal(10, Int(alert, "failures"));
        Assert.Equal(0, Int(alert, "subjects"));
    }

    [Fact]
    public async Task H2_fires_on_failures_for_three_subjects_from_one_address()
    {
        var address = NewKey();
        var e = Evaluator();
        await WriteAsync(e, Ev(T0, NewKey(), address), Ev(T0.AddMinutes(1), NewKey(), address));
        Assert.Empty(await AlertsAsync(address));
        await WriteAsync(e, Ev(T0.AddMinutes(2), NewKey(), address, SignInOutcome.UnknownAccount));
        var alert = Assert.Single(await AlertsAsync(address));
        Assert.Equal(3, Int(alert, "subjects"));
    }

    // ---- H3 ----

    [Fact]
    public async Task H3_fires_on_two_countries_in_twelve_hours_but_not_further_apart()
    {
        var (subject, other) = (NewKey(), NewKey());
        var e = Evaluator();
        await WriteAsync(e, Ev(T0, subject, NewKey(), SignInOutcome.Success, "US"));
        await WriteAsync(e, Ev(T0.AddHours(11), subject, NewKey(), SignInOutcome.Success, "DE"));
        var alert = Assert.Single(await AlertsAsync(subject));
        Assert.Equal(AccessAlertKind.SeveralPlaces, alert.Kind);
        Assert.Equal(["DE", "US"], JsonDocument.Parse(alert.Detail).RootElement.GetProperty("countries").EnumerateArray().Select(x => x.GetString()));

        await WriteAsync(e, Ev(T0, other, NewKey(), SignInOutcome.Success, "US"));
        await WriteAsync(e, Ev(T0.AddHours(13), other, NewKey(), SignInOutcome.Success, "DE"));
        Assert.Empty(await AlertsAsync(other));
    }

    [Fact]
    public async Task H3_without_a_country_fires_above_three_addresses()
    {
        var subject = NewKey();
        var e = Evaluator();
        await WriteAsync(e, [.. Enumerable.Range(0, 3).Select(i => Ev(T0.AddHours(i), subject, NewKey(), SignInOutcome.Success))]);
        Assert.Empty(await AlertsAsync(subject));
        await WriteAsync(e, Ev(T0.AddHours(4), subject, NewKey(), SignInOutcome.Success));
        var alert = Assert.Single(await AlertsAsync(subject));
        Assert.Equal(AccessAlertKind.SeveralPlaces, alert.Kind);
        Assert.Equal(4, Int(alert, "addresses"));
    }

    // ---- H4 ----

    [Fact]
    public async Task H4_fires_on_a_new_family_but_never_on_the_first_sign_in()
    {
        var (subject, address) = (NewKey(), NewKey());
        var e = Evaluator();
        await WriteAsync(e, Ev(T0, subject, address, SignInOutcome.Success, ua: "Chrome/macOS"));
        await WriteAsync(e, Ev(T0.AddDays(1), subject, address, SignInOutcome.Success, ua: "Chrome/macOS"));
        await WriteAsync(e, Ev(T0.AddDays(2), subject, address, SignInOutcome.WrongPassword, ua: "Firefox/Linux")); // a failure never counts
        Assert.Empty(await AlertsAsync(subject));

        await WriteAsync(e, Ev(T0.AddDays(3), subject, address, SignInOutcome.Success, ua: "Firefox/Linux"));
        var alert = Assert.Single(await AlertsAsync(subject));
        Assert.Equal(AccessAlertKind.NewUserAgent, alert.Kind);
        Assert.Equal("Firefox/Linux", JsonDocument.Parse(alert.Detail).RootElement.GetProperty("new")[0].GetString());

        await WriteAsync(e, Ev(T0.AddDays(4), subject, address, SignInOutcome.Success, ua: "Firefox/Linux")); // known now
        Assert.Equal(1, Assert.Single(await AlertsAsync(subject)).Hits);
    }

    [Fact]
    public async Task H4_counts_two_families_in_the_first_batch_and_can_be_switched_off()
    {
        var (subject, address) = (NewKey(), NewKey());
        await WriteAsync(Evaluator(), Ev(T0, subject, address, SignInOutcome.Success, ua: "Chrome/macOS"),
            Ev(T0.AddMinutes(1), subject, address, SignInOutcome.Success, ua: "Safari/iOS"));
        Assert.Equal(AccessAlertKind.NewUserAgent, Assert.Single(await AlertsAsync(subject)).Kind);

        var off = NewKey();
        var e = Evaluator(Options((AccessAlertOptions.NewUaKey, "false")));
        await WriteAsync(e, Ev(T0, off, address, SignInOutcome.Success, ua: "Chrome/macOS"));
        await WriteAsync(e, Ev(T0.AddMinutes(1), off, address, SignInOutcome.Success, ua: "Safari/iOS"));
        Assert.Empty(await AlertsAsync(off));
    }

    // ---- Bound and cap ----

    [Fact]
    public async Task At_most_keys_per_batch_are_evaluated_and_the_rest_carry_to_the_next_batch()
    {
        var subjects = Enumerable.Range(0, 3).Select(_ => NewKey()).ToArray();
        var address = NewKey();
        var e = Evaluator(Options((AccessAlertOptions.KeysPerBatchKey, "2"), (AccessAlertOptions.AccountFailuresKey, "2"), (AccessAlertOptions.AddressAccountsKey, "100"), (AccessAlertOptions.AddressFailuresKey, "1000")));
        // 3 subjects + 1 address = 4 keys; two per call.
        await WriteAsync(e, [.. subjects.SelectMany(s => new[] { Ev(T0, s, address), Ev(T0.AddMinutes(1), s, address) })]);
        Assert.Equal(2, e.PendingKeys);
        // In arrival order: the first subject, then the shared address, so the other two subjects wait.
        Assert.Single(await AlertsAsync(subjects[0]));
        Assert.Empty(await AlertsAsync(subjects[1]));
        Assert.Empty(await AlertsAsync(subjects[2]));

        // The next batch (here an empty one, as when only request-audit rows came) evaluates the carried keys on their own window.
        await using var db = api.NewContext();
        await e.EvaluateAsync(db, [], Ct);
        Assert.Equal(0, e.PendingKeys);
        Assert.Single(await AlertsAsync(subjects[1]));
        Assert.Single(await AlertsAsync(subjects[2]));
    }

    [Fact]
    public async Task Above_max_pending_new_keys_are_dropped_and_counted()
    {
        var e = Evaluator(Options((AccessAlertOptions.KeysPerBatchKey, "1")));
        // Not inserted: the one evaluated key reads nothing, so no alert; only the bookkeeping is under test.
        var events = Enumerable.Range(0, AccessAlertEvaluator.MaxPending + 50)
            .Select(i => new SignInEvent { Id = -1 - i, At = T0, SubjectKey = null, AddressKey = NewKey(), Outcome = SignInOutcome.RateLimited }).ToArray();
        await using var db = api.NewContext();
        Assert.Equal(0, await e.EvaluateAsync(db, events, Ct));
        Assert.Equal(AccessAlertEvaluator.MaxPending - 1, e.PendingKeys);
        Assert.Equal(50, e.DroppedKeys);
    }

    [Fact]
    public async Task Trim_drops_the_oldest_acknowledged_alerts_first_then_the_oldest_cheap_open_ones()
    {
        await using var db = api.NewContext();
        var mine = Enumerable.Range(0, 6).Select(i => new AccessAlert
        {
            At = T0, LastAt = T0, Kind = AccessAlertKind.AddressFailures, AddressKey = NewKey(), Hits = 1,
            AcknowledgedAt = i is 1 or 3 ? T0 : null,
        }).ToList();
        db.AccessAlerts.AddRange(mine);
        await db.SaveChangesAsync(Ct);
        var total = await db.AccessAlerts.CountAsync(Ct);
        var acknowledged = await db.AccessAlerts.CountAsync(a => a.AcknowledgedAt != null, Ct);
        // The first open tier: address alerts, and H1 on an identifier that never matched an account (mine are address alerts).
        var oldestOpen = await db.AccessAlerts
            .Where(a => a.AcknowledgedAt == null && (a.Kind == AccessAlertKind.AddressFailures
                || (a.Kind == AccessAlertKind.AccountFailures && !db.SignInEvents.Any(e => e.SubjectKey == a.SubjectKey && e.Known))))
            .OrderBy(a => a.Id).Select(a => a.Id).FirstAsync(Ct);

        // One more than every acknowledged row: all of those go (mine at 1 and 3 among them), then the oldest cheap open one.
        var cap = total - acknowledged - 1;
        Assert.Equal(acknowledged + 1, await AccessAlertEvaluator.TrimAsync(db, cap, Ct));
        Assert.Equal(cap, await db.AccessAlerts.CountAsync(Ct));
        Assert.False(await db.AccessAlerts.AnyAsync(a => a.AcknowledgedAt != null || a.Id == oldestOpen, Ct));
        Assert.Equal(oldestOpen == mine[0].Id ? 3 : 4, await db.AccessAlerts.CountAsync(a => mine.Select(m => m.Id).Contains(a.Id), Ct));
        Assert.Equal(0, await AccessAlertEvaluator.TrimAsync(db, cap, Ct));
    }

    [Fact]
    public async Task A_new_alert_trims_the_table_to_the_cap_at_once()
    {
        // At the lowest cap the table holds no more than 100 rows after an alert opens, however many other tests left.
        var e = Evaluator(Options((AccessAlertOptions.AccountFailuresKey, "2")), Retention((SignInEventRetention.AlertMaxRowsConfigKey, "100")));
        await using (var db = api.NewContext())
        {
            db.AccessAlerts.AddRange(Enumerable.Range(0, 120).Select(_ => new AccessAlert
            { At = T0, LastAt = T0, Kind = AccessAlertKind.AddressFailures, AddressKey = NewKey(), Hits = 1, AcknowledgedAt = T0 }));
            await db.SaveChangesAsync(Ct);
        }
        var subject = NewKey();
        await WriteAsync(e, Ev(T0, subject, NewKey()), Ev(T0.AddMinutes(1), subject, NewKey()));
        await using var check = api.NewContext();
        Assert.True(await check.AccessAlerts.CountAsync(Ct) <= 100);
        Assert.Single(await AlertsAsync(subject)); // the newest, open alert stays
    }

    [Fact]
    public async Task A_flood_of_cheap_alerts_at_the_cap_never_evicts_an_alert_on_a_real_account()
    {
        // R673-1: a spray opens a cap's worth of address alerts and H1 alerts on identifiers that match no account. The
        // older H3 and H1 on real accounts must survive; under oldest-first trimming both went first.
        var cap = Retention((SignInEventRetention.AlertMaxRowsConfigKey, "100"));
        var accounts = Evaluator(Options((AccessAlertOptions.AccountFailuresKey, "2"), (AccessAlertOptions.AddressFailuresKey, "1000"),
            (AccessAlertOptions.AddressAccountsKey, "100"), (AccessAlertOptions.KeysPerBatchKey, "256")), cap);
        var (travelled, failing) = (NewKey(), NewKey());
        await WriteAsync(accounts, Ev(T0, travelled, NewKey(), SignInOutcome.Success, "US"));
        await WriteAsync(accounts, Ev(T0.AddHours(1), travelled, NewKey(), SignInOutcome.Success, "DE"));
        await WriteAsync(accounts, Ev(T0.AddHours(2), failing, NewKey()), Ev(T0.AddHours(2).AddMinutes(1), failing, NewKey()));
        var h3 = Assert.Single(await AlertsAsync(travelled));
        Assert.Equal(AccessAlertKind.SeveralPlaces, h3.Kind);
        var h1 = Assert.Single(await AlertsAsync(failing));
        Assert.Equal(AccessAlertKind.AccountFailures, h1.Kind);

        // 60 address alerts (H2), then 60 H1 alerts on unknown identifiers: 120 new rows against a cap of 100.
        var addresses = Enumerable.Range(0, 60).Select(_ => NewKey()).ToArray();
        var spray = Evaluator(Options((AccessAlertOptions.AddressFailuresKey, "2"), (AccessAlertOptions.KeysPerBatchKey, "256")), cap);
        await WriteAsync(spray, [.. addresses.SelectMany(a => new[] { Ev(T0.AddHours(3), null, a), Ev(T0.AddHours(3).AddMinutes(1), null, a) })]);
        var unknown = Enumerable.Range(0, 60).Select(_ => NewKey()).ToArray();
        await WriteAsync(accounts, [.. unknown.SelectMany(u => new[]
            { Ev(T0.AddHours(4), u, NewKey(), known: false), Ev(T0.AddHours(4).AddMinutes(1), u, NewKey(), known: false) })]);

        await using var db = api.NewContext();
        Assert.Equal(100, await db.AccessAlerts.CountAsync(Ct));
        Assert.True(await db.AccessAlerts.AnyAsync(a => a.Id == h3.Id, Ct));
        Assert.True(await db.AccessAlerts.AnyAsync(a => a.Id == h1.Id, Ct));
        // Within the cheap tier the oldest go first: the newest unknown-identifier alert stays.
        Assert.Single(await AlertsAsync(unknown[^1]));
    }

    // ---- Settings ----

    [Theory]
    [InlineData(null, null, null, 5, 15, true, 32)]
    [InlineData("7", "30", "false", 7, 30, false, 32)]
    [InlineData("1", "0", "maybe", 5, 15, true, 32)]
    [InlineData("101", "1441", "TRUE", 5, 15, true, 32)]
    public void Invalid_settings_keep_the_defaults(string? failures, string? window, string? newUa, int f, int w, bool ua, int keys)
    {
        var o = Options((AccessAlertOptions.AccountFailuresKey, failures), (AccessAlertOptions.AccountWindowKey, window), (AccessAlertOptions.NewUaKey, newUa),
            (AccessAlertOptions.KeysPerBatchKey, "x"));
        Assert.Equal(f, o.AccountFailures);
        Assert.Equal(TimeSpan.FromMinutes(w), o.AccountWindow);
        Assert.Equal(ua, o.NewUserAgent);
        Assert.Equal(keys, o.KeysPerBatch);
        Assert.Equal(10, o.AddressFailures);
        Assert.Equal(TimeSpan.FromMinutes(60), o.AddressWindow);
        Assert.Equal(3, o.AddressAccounts);
        Assert.Equal(TimeSpan.FromHours(12), o.TravelWindow);
        Assert.Equal(3, o.TravelAddresses);
    }

    [Theory]
    [InlineData(null, 2_000)]
    [InlineData("100", 100)]
    [InlineData("5000", 5_000)]
    [InlineData("99", 2_000)]
    [InlineData("5001", 2_000)]
    public void The_alert_cap_keeps_its_default_outside_100_to_5000(string? value, int expected) =>
        Assert.Equal(expected, Retention((SignInEventRetention.AlertMaxRowsConfigKey, value)).AlertMaxRows);
}
